// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.

#if PORTABLE_SINGLE_FILE
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace MouseWithoutBorders.Core;

/// <summary>
/// One-click diagnostics bundle for support feedback.
/// </summary>
/// <remarks>
/// The zip contains a manifest, the existing diagnostic report (app version,
/// system information, connection state, network latency readings and recent
/// program events), the tail of the service log when present, and a redacted
/// copy of the preferences. The pairing/security key, any other key material
/// in the preferences, and clipboard contents are never included: known secret
/// values are scrubbed from every text entry, and preference fields whose names
/// look like key material are replaced before writing.
/// </remarks>
internal static class DiagnosticExport
{
    internal const string Redacted = "[redacted]";
    private const int LogTailByteLimit = 96 * 1024;

    private static readonly Regex SecretFieldPattern = new(
        "\"(?<name>[^\"]*(?:securitykey|secret|password|token|privatekey|pairingkey)[^\"]*)\"\\s*:\\s*(?:\\{[^}]*\\}|\"(?:\\\\.|[^\"\\\\])*\"|[^,}\\]]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string[] ContentsDescription =>
    [
        "README.txt — what is in this bundle and what was removed",
        "diagnostic-report.txt — app version, system information, connection state, network latency readings and recent program events",
        "preferences-redacted.json — preferences with the security key and other key material removed",
        "service-log.txt — recent service-mode log lines, when service mode has run",
    ];

    internal static void CreateZip(string path, IEnumerable<Control.ControlCollection> optionControls)
    {
        string report = RedactText(DiagnosticLog.Create(optionControls), KnownSecrets());
        string preferences = RedactPreferencesJson(ReadPreferences());
        string serviceLog = ReadServiceLogTail();

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        WriteEntry(archive, "README.txt", BuildManifest());
        WriteEntry(archive, "diagnostic-report.txt", report);
        WriteEntry(archive, "preferences-redacted.json", preferences);
        if (!string.IsNullOrEmpty(serviceLog))
        {
            WriteEntry(archive, "service-log.txt", RedactText(serviceLog, KnownSecrets()));
        }
    }

    internal static string BuildManifest()
    {
        var text = new StringBuilder();
        text.AppendLine("Mouse Without Borders diagnostics bundle");
        text.AppendLine("=======================================");
        text.AppendLine();
        text.AppendLine("Contents:");
        foreach (string line in ContentsDescription)
        {
            text.AppendLine("- " + line);
        }

        text.AppendLine();
        text.AppendLine("Removed before export: the pairing/security key, any other key");
        text.AppendLine("material stored in the preferences, and clipboard contents");
        text.AppendLine("(clipboard contents are never collected).");
        text.AppendLine("Still included: computer names, IP addresses and local paths,");
        text.AppendLine("because they are usually needed to diagnose connection problems.");
        text.AppendLine("Review the files before sharing this bundle.");
        return text.ToString();
    }

    private static string[] KnownSecrets()
    {
        var secrets = new List<string>();
        if (!string.IsNullOrEmpty(Encryption.MyKey))
        {
            secrets.Add(Encryption.MyKey);
            secrets.Add(Logger.GetChecksum(Encryption.MyKey));
        }

        return secrets.ToArray();
    }

    /// <summary>Scrubs known secret values and JSON secret fields from text.</summary>
    internal static string RedactText(string text, IEnumerable<string> secrets)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        string result = text;
        foreach (string secret in secrets ?? Array.Empty<string>())
        {
            if (!string.IsNullOrEmpty(secret))
            {
                result = result.Replace(secret, Redacted, StringComparison.Ordinal);
            }
        }

        return SecretFieldPattern.Replace(result, match =>
            "\"" + match.Groups["name"].Value + "\": \"" + Redacted + "\"");
    }

    /// <summary>
    /// Redacts a preferences document: fields whose names look like key material
    /// are replaced wholesale, and any remaining string containing a known secret
    /// is scrubbed. Invalid JSON yields a placeholder instead of the raw text.
    /// </summary>
    internal static string RedactPreferencesJson(string json, IEnumerable<string> secrets = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return "{ \"note\": \"No preferences file was available.\" }";
        }

        try
        {
            JsonNode node = JsonNode.Parse(json);
            RedactNode(node, secrets ?? KnownSecrets());
            return node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
                ?? "{ \"note\": \"Preferences were empty.\" }";
        }
        catch (JsonException)
        {
            return "{ \"note\": \"Preferences could not be parsed, so they were not included.\" }";
        }
    }

    private static void RedactNode(JsonNode node, IEnumerable<string> secrets)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (string name in new List<string>(obj.Select(pair => pair.Key)))
                {
                    if (IsSecretFieldName(name))
                    {
                        obj[name] = Redacted;
                    }
                    else
                    {
                        RedactNode(obj[name], secrets);
                    }
                }

                break;
            case JsonArray array:
                foreach (JsonNode item in array)
                {
                    RedactNode(item, secrets);
                }

                break;
            case JsonValue value when value.TryGetValue(out string text):
                string redacted = RedactText(text, secrets);
                if (!string.Equals(redacted, text, StringComparison.Ordinal)
                    && value.Parent is JsonObject parent)
                {
                    // JsonValue replacement needs the parent; find the property.
                    foreach (var pair in parent)
                    {
                        if (ReferenceEquals(pair.Value, value))
                        {
                            parent[pair.Key] = redacted;
                            break;
                        }
                    }
                }

                break;
        }
    }

    internal static bool IsSecretFieldName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        string lower = name.ToLowerInvariant();
        return lower.Contains("securitykey")
            || lower.Contains("secret")
            || lower.Contains("password")
            || lower.Contains("token")
            || lower.Contains("privatekey")
            || lower.Contains("pairingkey")
            || lower == "key";
    }

    private static string ReadPreferences()
    {
        try
        {
            return File.Exists(PortableApplication.CurrentSettingsPath)
                ? File.ReadAllText(PortableApplication.CurrentSettingsPath)
                : string.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static string ReadServiceLogTail()
    {
        string[] candidates =
        [
            Path.Combine(Path.GetDirectoryName(PortableApplication.CurrentSettingsPath) ?? string.Empty,
                "MouseWithoutBorders.service.log"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "MouseWithoutBorders", "MouseWithoutBorders.service.log"),
        ];

        foreach (string candidate in candidates)
        {
            try
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }

                using var stream = new FileStream(candidate, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                long start = Math.Max(0, stream.Length - LogTailByteLimit);
                _ = stream.Seek(start, SeekOrigin.Begin);
                var buffer = new byte[checked((int)(stream.Length - start))];
                int total = 0;
                while (total < buffer.Length)
                {
                    int read = stream.Read(buffer, total, buffer.Length - total);
                    if (read == 0)
                    {
                        break;
                    }

                    total += read;
                }

                return Encoding.UTF8.GetString(buffer, 0, total);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A missing service log is normal when service mode never ran.
            }
        }

        return string.Empty;
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content ?? string.Empty);
    }
}
#endif
