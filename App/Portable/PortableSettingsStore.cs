// Copyright (c) Microsoft Corporation
// Licensed under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Microsoft.PowerToys.Settings.UI.Library;

namespace MouseWithoutBorders.Core;

/// <summary>
/// Validates complete documents before replacing any live preferences, and
/// serializes writers across processes (the interactive copy and the
/// SYSTEM service-launched instances share one prefs file).
///
/// Cross-process exclusion uses a sibling lock file (<c>&lt;prefs&gt;.lock</c>,
/// opened with <see cref="FileShare.None"/>) rather than a named mutex: a
/// <c>Global\</c> mutex needs SeCreateGlobalPrivilege, which a standard user
/// does not hold, while the lock file inherits the prefs folder ACL that both
/// the user and SYSTEM can already write. The lock file is empty, holds no
/// secrets, and is deliberately never deleted (deleting it while another
/// process waits to open it would break the exclusion).
/// </summary>
internal static class PortableSettingsStore
{
    // Fields where a stale in-memory snapshot must never resurrect an old
    // value over a newer on-disk one. On a both-sides-changed conflict the
    // disk value wins unless this process explicitly modified the field
    // (see Settings.MarkExplicitField). Names are JSON property names,
    // matched case-insensitively, at both the document and properties level.
    private static readonly HashSet<string> DiskWinsOnConflict = new(StringComparer.OrdinalIgnoreCase)
    {
        "UseService",
        "Language",
        "SecurityKey",
        "MachineMatrixString",
        "appMode",
        "liteInstall",
    };

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        // Match the case-insensitive deserializer, including its last-value behavior.
        bool found = false;
        value = default;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                found = true;
            }
        }
        return found;
    }

    /// <summary>
    /// The single shared interpretation of the UseService flag, used by the
    /// settings side and by the service monitor
    /// (<c>ServiceHost.ReadUseServiceState</c> delegates here). It mirrors
    /// the main deserializer exactly (<c>SettingsUtils.SerializerOptions</c>
    /// with <c>PropertyNameCaseInsensitive</c>, plus
    /// <c>BoolPropertyJsonConverter</c>), so a hand-edited file can never
    /// mean "on" to the monitor while the main program rejects the whole
    /// document (or vice versa):
    /// <list type="bullet">
    /// <item><c>properties</c> and <c>UseService</c> names are
    /// case-insensitive; the wrapper key is not: only exact lowercase
    /// <c>"value"</c> counts, because the converter looks it up with a
    /// case-sensitive <c>TryGetProperty("value")</c>.</item>
    /// <item>The value is a plain boolean or a <c>{"value": bool}</c>
    /// wrapper (extra wrapper fields are ignored, as the converter ignores
    /// them). A stringified <c>"true"</c>, a wrapped string, a nested
    /// wrapper, a number or null are all rejected by the converter, so
    /// they are unavailable here too.</item>
    /// <item>Duplicate keys: the deserializer processes every occurrence
    /// in order and the last one wins, but an invalid earlier occurrence
    /// still throws. Every <c>properties</c>/<c>UseService</c> occurrence
    /// is therefore validated, and the last valid one decides. Inside a
    /// wrapper, only the last exact <c>"value"</c> is read by the
    /// converter, so only that one is validated.</item>
    /// </list>
    /// The one deliberate divergence from the deserializer is a missing
    /// <c>properties</c> object or missing <c>UseService</c> field: the
    /// deserializer defaults it to false, but here it returns null
    /// (unavailable), exactly like invalid JSON, so a partially written or
    /// older preferences file can never stop the service monitor or be
    /// mistaken for the user turning service mode off. Callers must treat
    /// null as "unavailable / keep current state".
    /// </summary>
    internal static bool? TryParseUseService(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return TryReadUseService(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>File variant of <see cref="TryParseUseService"/>; null also covers a missing/locked file.</summary>
    internal static bool? TryReadUseService(string path)
    {
        try
        {
            return TryParseUseService(ReadAllTextShared(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool? TryReadUseService(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        bool? result = null;
        bool sawProperties = false;
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, "properties", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            sawProperties = true;
            JsonElement properties = property.Value;
            if (properties.ValueKind == JsonValueKind.Null)
            {
                // The deserializer assigns null Properties (which Parse
                // then rejects); a later duplicate may still replace it.
                result = null;
                continue;
            }

            if (properties.ValueKind != JsonValueKind.Object)
            {
                // The deserializer throws converting this to the
                // properties type, even if a later duplicate is valid.
                return null;
            }

            // A fresh properties object replaces the previous one whole:
            // a UseService from an earlier duplicate does not carry over.
            result = null;
            foreach (var field in properties.EnumerateObject())
            {
                if (!string.Equals(field.Name, "UseService", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                bool? value = TryReadUseServiceValue(field.Value);
                if (value == null)
                {
                    // The converter throws on this occurrence even when a
                    // later duplicate would have overwritten it.
                    return null;
                }

                result = value;
            }
        }

        // Missing properties/field: unavailable, never an explicit off.
        return sawProperties ? result : null;
    }

    // Exactly BoolPropertyJsonConverter.Read: a plain boolean, or an object
    // whose last exact-lowercase "value" is a boolean. Nothing else.
    private static bool? TryReadUseServiceValue(JsonElement useService)
    {
        switch (useService.ValueKind)
        {
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Object:
                bool found = false;
                JsonElement value = default;
                foreach (var field in useService.EnumerateObject())
                {
                    if (field.NameEquals("value"))
                    {
                        value = field.Value;
                        found = true;
                    }
                }

                if (!found)
                {
                    return null;
                }

                return value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    _ => null,
                };
            default:
                return null;
        }
    }

    internal static MouseWithoutBordersSettings Read(string path) => Parse(ReadAllTextShared(path));

    // Open with full sharing so a concurrent atomic replace (or an editor
    // holding the file) does not fail the read.
    private static string ReadAllTextShared(string path)
    {
        using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    internal static MouseWithoutBordersSettings Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !TryGetProperty(document.RootElement, "properties", out var rootProperties)
                || rootProperties.ValueKind != JsonValueKind.Object
                || !TryGetProperty(rootProperties, "SecurityKey", out var key)
                || key.ValueKind != JsonValueKind.Object
                || !TryGetProperty(key, "value", out var keyValue)
                || keyValue.ValueKind != JsonValueKind.String
                || !TryGetProperty(rootProperties, "MachineMatrixString", out var matrix)
                || matrix.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("Preferences are missing their security key or machine layout. They have not been reset.");
            }

            var settings = JsonSerializer.Deserialize<MouseWithoutBordersSettings>(json, SettingsUtils.SerializerOptions);
            if (settings?.Properties == null)
            {
                throw new InvalidDataException("Preferences must contain a properties object.");
            }

            var properties = settings.Properties;
            // A hand-edited or unsupported language value must not condemn the whole
            // document; normalize it to the default instead of rejecting the file.
            properties.Language = MouseWithoutBorders.Class.UiLanguage.Normalize(properties.Language);
            // Missing optional fields use constructor defaults for older preferences. Explicit nulls
            // cannot be used by the imported settings accessors; reject them before adoption.
            foreach (var property in typeof(MouseWithoutBordersProperties).GetProperties())
            {
                if (property.GetMethod?.IsStatic == true || Attribute.IsDefined(property, typeof(ObsoleteAttribute)))
                {
                    continue;
                }

                object value = property.GetValue(properties);
                if (value == null || (value is StringProperty text && text.Value == null))
                {
                    throw new InvalidDataException($"Preferences contain an invalid {property.Name} value.");
                }
            }

            if (properties.MachineMatrixString.Count > 4 || properties.MachineMatrixString.Any(name => name == null)
                || properties.EasyMouseFullscreenSwitchBlockExcludedApps.Value == null
                || properties.EasyMouseFullscreenSwitchBlockExcludedApps.Value.Any(name => name == null)
                || properties.TCPPort.Value is < 1 or > 65534
                || properties.EasyMouse.Value is < 0 or > 3
                || !(string.Equals(settings.AppMode, "Portable", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(settings.AppMode, "Installed", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException("Preferences contain an invalid layout, port, activation mode, or application mode.");
            }

            return settings;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The preferences file is not valid JSON. It has not been reset.", ex);
        }
    }

    private static string Canonicalize(string json) =>
        JsonSerializer.Serialize(Parse(json), SettingsUtils.SerializerOptions);

    /// <summary>
    /// Three-way, field-level merge of a preferences document.
    /// <paramref name="baseJson"/> is the last document this process knows was
    /// on disk, <paramref name="oursJson"/> the snapshot being saved, and
    /// <paramref name="diskJson"/> the document currently on disk (possibly
    /// written by another instance or a hand edit). Per field, at the document
    /// level and inside <c>properties</c>:
    /// unchanged by us -&gt; disk value; unchanged on disk -&gt; our value;
    /// changed by both to the same value -&gt; that value; changed by both
    /// differently -&gt; our value, except the disk-wins fields (UseService,
    /// Language, SecurityKey, MachineMatrixString, appMode, liteInstall),
    /// where the disk value wins unless the field is listed in
    /// <paramref name="explicitFields"/> (this process deliberately set it
    /// since the base document). A null base means this process has no known
    /// disk state: our document wins except disk-wins fields, which still
    /// come from disk unless explicit. All inputs are parsed and
    /// re-serialized first, so casing, plain-vs-wrapped booleans, missing
    /// fields (constructor defaults) and formatting never look like changes.
    /// Returns the canonical merged document.
    /// </summary>
    internal static string MergeDocuments(
        string baseJson, string oursJson, string diskJson, IReadOnlyCollection<string> explicitFields)
    {
        var ours = JsonNode.Parse(Canonicalize(oursJson))!.AsObject();
        var disk = JsonNode.Parse(Canonicalize(diskJson))!.AsObject();
        var baseline = baseJson == null ? null : JsonNode.Parse(Canonicalize(baseJson))!.AsObject();
        var explicitSet = new HashSet<string>(
            explicitFields ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

        var merged = MergeObject(baseline, ours, disk, explicitSet, isProperties: false);
        return Canonicalize(merged.ToJsonString());
    }

    private static JsonObject MergeObject(
        JsonObject baseline, JsonObject ours, JsonObject disk,
        HashSet<string> explicitSet, bool isProperties)
    {
        var result = new JsonObject();
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in new[] { disk, ours, baseline })
        {
            if (source == null)
            {
                continue;
            }

            foreach (var pair in source)
            {
                if (seen.Add(pair.Key))
                {
                    keys.Add(pair.Key);
                }
            }
        }

        foreach (string key in keys)
        {
            JsonNode baseValue = GetNode(baseline, key);
            JsonNode ourValue = GetNode(ours, key);
            JsonNode diskValue = GetNode(disk, key);

            // The properties object merges one level deeper, field by field.
            if (!isProperties
                && string.Equals(key, "properties", StringComparison.OrdinalIgnoreCase)
                && ourValue is JsonObject ourProperties
                && diskValue is JsonObject diskProperties)
            {
                result[key] = MergeObject(
                    baseValue as JsonObject, ourProperties, diskProperties, explicitSet, isProperties: true);
                continue;
            }

            JsonNode chosen;
            if (explicitSet.Contains(key))
            {
                // An explicit set wins even when it reaffirms the base value:
                // toggling UseService off in this process must beat another
                // instance turning it on, although our value equals baseline.
                chosen = ourValue ?? diskValue;
            }
            else if (baseline == null)
            {
                // No known disk state: ours wins, except disk-wins fields.
                chosen = DiskWinsOnConflict.Contains(key) && !explicitSet.Contains(key)
                    ? diskValue ?? ourValue
                    : ourValue ?? diskValue;
            }
            else if (NodesEqual(ourValue, baseValue))
            {
                chosen = diskValue;
            }
            else if (NodesEqual(diskValue, baseValue) || NodesEqual(ourValue, diskValue))
            {
                chosen = ourValue;
            }
            else
            {
                // Both sides changed the field to different values.
                chosen = DiskWinsOnConflict.Contains(key) && !explicitSet.Contains(key)
                    ? diskValue
                    : ourValue;
            }

            if (chosen != null)
            {
                result[key] = chosen.DeepClone();
            }
        }

        return result;
    }

    private static JsonNode GetNode(JsonObject source, string key)
    {
        if (source == null)
        {
            return null;
        }

        foreach (var pair in source)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static bool NodesEqual(JsonNode left, JsonNode right) =>
        left == null ? right == null : right != null && JsonNode.DeepEquals(left, right);

    /// <summary>
    /// Unconditional overwrite (install/first-launch flows that already read
    /// and decided the whole document), still cross-process locked and still
    /// self-healing over a corrupt existing file. Returns the canonical
    /// document actually written.
    /// </summary>
    internal static string Write(string path, string json) =>
        WriteCore(path, baseJson: null, oursJson: json, explicitFields: null, merge: false);

    /// <summary>
    /// Save <paramref name="oursJson"/> merged against whatever is on disk
    /// now (see <see cref="MergeDocuments"/>), under the cross-process lock,
    /// so an older snapshot from this process cannot resurrect stale values
    /// over another instance's newer edit. If the existing file is corrupt,
    /// it is preserved as the single <c>.corrupt-*</c> backup (older corrupt
    /// backups, which are extra copies of the security key, are pruned) and
    /// the new document is written anyway: a damaged file must never make
    /// saving — including turning service mode off — permanently impossible.
    /// Returns the canonical document actually written, which the caller
    /// should adopt as its new base/in-memory state.
    /// </summary>
    internal static string WriteMerged(
        string path, string baseJson, string oursJson, IReadOnlyCollection<string> explicitFields) =>
        WriteCore(path, baseJson, oursJson, explicitFields, merge: true);

    private static string WriteCore(
        string path, string baseJson, string oursJson,
        IReadOnlyCollection<string> explicitFields, bool merge)
    {
        // Validate (and canonicalize) our document before touching the disk.
        string ours = Canonicalize(oursJson);
        using var crossProcessLock = CrossProcessLock.Acquire(path);

        string finalDocument = ours;
        bool replaceExisting = false;
        if (File.Exists(path))
        {
            string diskJson = TryReadValidDocument(path);
            if (diskJson == null)
            {
                // Corrupt existing file: preserve it as the one .corrupt
                // backup and heal by writing the new document. The previous
                // .bak (last known good) is left untouched. The file may also
                // have been deleted since the Exists check; then there is
                // simply nothing to preserve.
                if (File.Exists(path))
                {
                    string corruptPath = path + ".corrupt-" + Guid.NewGuid().ToString("N");
                    File.Move(path, corruptPath);
                    PruneCorruptBackups(path, keep: corruptPath);
                }
            }
            else
            {
                replaceExisting = true;
                if (merge)
                {
                    finalDocument = MergeDocuments(baseJson, ours, diskJson, explicitFields);
                }
            }
        }

        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, finalDocument);
            if (replaceExisting)
            {
                // The replaced (valid) disk document becomes the .bak.
                File.Replace(temporaryPath, path, path + ".bak");
            }
            else
            {
                File.Move(temporaryPath, path);
            }
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }

        return finalDocument;
    }

    // Returns the raw document if it parses as valid preferences, else null.
    // Retries briefly first: an external editor may be mid-write, and its
    // finished edit must not be mistaken for corruption and moved aside.
    private static string TryReadValidDocument(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                string json = ReadAllTextShared(path);
                _ = Parse(json);
                return json;
            }
            catch (InvalidDataException)
            {
                if (attempt >= 2)
                {
                    return null;
                }

                Thread.Sleep(100);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
        }
    }

    // Keep only the newest .corrupt-* backup; older ones are stale extra
    // copies of the security key. Best effort: a locked leftover is pruned
    // on the next heal/restore instead of failing the save.
    private static void PruneCorruptBackups(string path, string keep)
    {
        try
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            string pattern = Path.GetFileName(path) + ".corrupt-*";
            foreach (string candidate in Directory.GetFiles(directory, pattern))
            {
                if (!string.Equals(candidate, keep, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        File.Delete(candidate);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static void RestoreBackup(string path)
    {
        using var crossProcessLock = CrossProcessLock.Acquire(path);
        string json = ReadAllTextShared(path + ".bak");
        _ = Parse(json);
        string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string corruptPath = null;
        try
        {
            File.WriteAllText(temporaryPath, json);
            if (File.Exists(path))
            {
                corruptPath = path + ".corrupt-" + Guid.NewGuid().ToString("N");
                File.Replace(temporaryPath, path, corruptPath);
            }
            else
            {
                File.Move(temporaryPath, path);
            }
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }

        if (corruptPath != null)
        {
            PruneCorruptBackups(path, keep: corruptPath);
        }
    }

    /// <summary>The sibling cross-process lock file for a preferences path.</summary>
    internal static string GetLockPath(string prefsPath) =>
        Path.GetFullPath(prefsPath) + ".lock";

    /// <summary>
    /// Acquires the same cross-process lock every preferences writer uses.
    /// Writers outside this class (the elevated service maintenance command
    /// flipping UseService) must hold it for their read-modify-replace too,
    /// or they can resurrect stale values over a concurrent save.
    /// </summary>
    internal static IDisposable AcquireCrossProcessLock(string prefsPath) =>
        CrossProcessLock.Acquire(prefsPath);

    /// <summary>
    /// Advisory cross-process lock on a sibling <c>.lock</c> file. Held only
    /// for the read-merge-replace critical section. Acquisition retries for
    /// up to ~10 seconds (a writer's critical section is milliseconds; the
    /// corrupt-retry pause is the longest hold), then fails the save loudly
    /// instead of writing unlocked.
    /// </summary>
    private sealed class CrossProcessLock : IDisposable
    {
        private readonly FileStream _stream;

        private CrossProcessLock(FileStream stream) => _stream = stream;

        internal static CrossProcessLock Acquire(string prefsPath)
        {
            string fullPath = Path.GetFullPath(prefsPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            string lockPath = GetLockPath(fullPath);
            // Never follow a planted reparse point at the lock path: the
            // SYSTEM instances write preferences too, and a symlink there
            // would redirect their lock (and its ACL expectations) onto an
            // arbitrary file. Fail fast instead of retrying.
            try
            {
                if ((File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidOperationException(
                        "The preferences lock file is a reparse point; refusing to follow it: "
                        + lockPath);
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException
                or DirectoryNotFoundException)
            {
                // Missing is fine; it is created below.
            }

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                try
                {
                    return new CrossProcessLock(new FileStream(
                        lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
                }
                catch (IOException) when (DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(50);
                }
                catch (UnauthorizedAccessException) when (DateTime.UtcNow < deadline)
                {
                    // Another instance (e.g. SYSTEM) may have just created the
                    // lock file; its ACL settles with the folder inheritance.
                    // A genuinely unwritable folder still fails after the deadline.
                    Thread.Sleep(50);
                }
            }
        }

        public void Dispose() => _stream.Dispose();
    }
}
