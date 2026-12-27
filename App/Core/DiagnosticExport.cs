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

    // Matches a JSON-style field name and the colon after it. The value that
    // follows is consumed by ScanJsonValueEnd, because a single regex cannot
    // balance nested objects/arrays (e.g. {"ApiToken":["a","b"]} would leak
    // every array element after the first comma).
    private static readonly Regex FieldNamePattern = new(
        "\"(?<name>(?:\\\\.|[^\"\\\\])*)\"\\s*:\\s*",
        RegexOptions.CultureInvariant);

    // Compared against the field name with separators removed and case folded,
    // so security_key, SecurityKey and security-key all match "securitykey".
    private static readonly string[] SecretFieldNameParts =
    [
        "securitykey",
        "pairingkey",
        "privatekey",
        "apikey",
        "accesskey",
        "authkey",
        "encryptionkey",
        "sharedkey",
        "masterkey",
        "sessionkey",
        "secret",
        "password",
        "passwd",
        "passphrase",
        "credential",
        "token",
        "authorization",
    ];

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
        // Bilingual on purpose: the bundle is read by the user who exported
        // it and by whoever they send it to, who may not share a language.
        var text = new StringBuilder();
        text.AppendLine("Mouse Without Borders diagnostics bundle / Mouse Without Borders 诊断包");
        text.AppendLine("=======================================");
        text.AppendLine();
        text.AppendLine("Contents / 内容：");
        string[] contentsZh =
        [
            "README.txt — 本诊断包包含什么、移除了什么",
            "diagnostic-report.txt — 应用版本、系统信息、连接状态、网络延迟读数和最近的程序事件",
            "preferences-redacted.json — 已移除安全密钥和其他密钥材料的偏好设置",
            "service-log.txt — 服务模式运行过时的最近服务日志",
        ];
        for (int i = 0; i < ContentsDescription.Length; i++)
        {
            text.AppendLine("- " + ContentsDescription[i]);
            if (i < contentsZh.Length)
            {
                text.AppendLine("  " + contentsZh[i]);
            }
        }

        text.AppendLine();
        text.AppendLine("Removed before export: the pairing/security key, any other key");
        text.AppendLine("material stored in the preferences, and clipboard contents");
        text.AppendLine("(clipboard contents are never collected).");
        text.AppendLine("Still included: computer names, IP addresses and local paths,");
        text.AppendLine("because they are usually needed to diagnose connection problems.");
        text.AppendLine("Review the files before sharing this bundle.");
        text.AppendLine();
        text.AppendLine("导出前已移除：配对/安全密钥、偏好设置中存储的其他密钥材料，");
        text.AppendLine("以及剪贴板内容（剪贴板内容从不收集）。");
        text.AppendLine("仍包含：计算机名、IP 地址和本地路径，因为排查连接问题通常需要它们。");
        text.AppendLine("分享此诊断包前请先检查其中的文件。");
        return text.ToString();
    }

    internal static string[] KnownSecrets()
    {
        // Only the key itself is scrubbed. Its checksum is deliberately kept:
        // it is an 8-bit sum (0-255) that Logger already writes to the log in
        // place of the key so two machines can compare keys without revealing
        // them, and scrubbing a 1-3 digit number globally would also rewrite
        // every matching date, IP octet and port in the report.
        return string.IsNullOrEmpty(Encryption.MyKey)
            ? Array.Empty<string>()
            : [Encryption.MyKey];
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

        return RedactSecretFields(result);
    }

    /// <summary>
    /// Replaces the value of every JSON-style field whose name looks like key
    /// material, consuming the whole value (string, number, object or array,
    /// however deeply nested) so no element of it can leak.
    /// </summary>
    private static string RedactSecretFields(string text)
    {
        StringBuilder builder = null;
        int copied = 0;
        foreach (Match match in FieldNamePattern.Matches(text))
        {
            // Skip field names inside a value that was already redacted whole.
            if (match.Index < copied || !IsSecretFieldName(match.Groups["name"].Value))
            {
                continue;
            }

            int valueStart = match.Index + match.Length;
            int valueEnd = ScanJsonValueEnd(text, valueStart);
            if (valueEnd <= valueStart)
            {
                continue;
            }

            builder ??= new StringBuilder(text.Length);
            _ = builder.Append(text, copied, match.Index - copied);
            _ = builder.Append('"').Append(match.Groups["name"].Value)
                .Append("\": \"").Append(Redacted).Append('"');
            copied = valueEnd;
        }

        if (builder == null)
        {
            return text;
        }

        _ = builder.Append(text, copied, text.Length - copied);
        return builder.ToString();
    }

    /// <summary>Returns the index just past the JSON value at <paramref name="start"/>.</summary>
    private static int ScanJsonValueEnd(string text, int start)
    {
        if (start >= text.Length)
        {
            return start;
        }

        char first = text[start];
        if (first == '"')
        {
            return ScanJsonStringEnd(text, start);
        }

        if (first is '{' or '[')
        {
            int depth = 0;
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '"')
                {
                    i = ScanJsonStringEnd(text, i) - 1;
                }
                else if (c is '{' or '[')
                {
                    depth++;
                }
                else if (c is '}' or ']')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return i + 1;
                    }
                }
            }

            // Unterminated value (e.g. a truncated log line): redact through
            // the end rather than risk leaking the tail of the secret.
            return text.Length;
        }

        int end = start;
        while (end < text.Length && text[end] is not (',' or '}' or ']' or '\r' or '\n'))
        {
            end++;
        }

        while (end > start && char.IsWhiteSpace(text[end - 1]))
        {
            end--;
        }

        return end;
    }

    private static int ScanJsonStringEnd(string text, int start)
    {
        for (int i = start + 1; i < text.Length; i++)
        {
            if (text[i] == '\\')
            {
                i++;
            }
            else if (text[i] == '"')
            {
                return i + 1;
            }
        }

        return text.Length;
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
            JsonNode node = RedactNode(JsonNode.Parse(json), secrets ?? KnownSecrets());
            return node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
                ?? "{ \"note\": \"Preferences were empty.\" }";
        }
        catch (JsonException)
        {
            return "{ \"note\": \"Preferences could not be parsed, so they were not included.\" }";
        }
    }

    /// <summary>
    /// Redacts a node in place where possible and returns the node to keep:
    /// a string value that contained a secret is replaced by a new node, so
    /// the caller must assign the result back into the parent object/array
    /// (the old parent-search only handled JsonObject parents and silently
    /// skipped sensitive strings inside arrays).
    /// </summary>
    private static JsonNode RedactNode(JsonNode node, IEnumerable<string> secrets)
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
                        JsonNode redacted = RedactNode(obj[name], secrets);
                        if (!ReferenceEquals(redacted, obj[name]))
                        {
                            obj[name] = redacted;
                        }
                    }
                }

                return obj;
            case JsonArray array:
                for (int i = 0; i < array.Count; i++)
                {
                    JsonNode redacted = RedactNode(array[i], secrets);
                    if (!ReferenceEquals(redacted, array[i]))
                    {
                        array[i] = redacted;
                    }
                }

                return array;
            case JsonValue value when value.TryGetValue(out string text):
                string redactedText = RedactText(text, secrets);
                return string.Equals(redactedText, text, StringComparison.Ordinal)
                    ? node
                    : JsonValue.Create(redactedText);
            default:
                return node;
        }
    }

    internal static bool IsSecretFieldName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        // Fold case and drop separators so security_key / api-key /
        // PassPhrase match the same parts as SecurityKey / ApiKey.
        var normalized = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (char.IsLetterOrDigit(c))
            {
                _ = normalized.Append(char.ToLowerInvariant(c));
            }
        }

        string lower = normalized.ToString();
        return lower == "key" || SecretFieldNameParts.Any(lower.Contains);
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

                // Read the length once. Reading it again for the buffer size
                // raced with log rotation/truncation: a shrunken file made
                // the size negative and threw OverflowException outside the
                // catch below. If the file shrinks after this point, Read
                // simply returns fewer bytes.
                long length = stream.Length;
                long start = Math.Max(0, length - LogTailByteLimit);
                var buffer = new byte[(int)(length - start)];
                _ = stream.Seek(start, SeekOrigin.Begin);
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

                return DecodeLogTail(buffer, total, start > 0);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A missing service log is normal when service mode never ran.
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Decodes a log tail that may start mid-file: leading UTF-8 continuation
    /// bytes of a character split by the byte limit are skipped instead of
    /// decoding as replacement characters, and the partial first line is
    /// dropped. A tail with no complete line yields an empty string.
    /// </summary>
    internal static string DecodeLogTail(byte[] buffer, int count, bool truncatedStart)
    {
        int offset = 0;
        if (truncatedStart)
        {
            while (offset < count && (buffer[offset] & 0xC0) == 0x80)
            {
                offset++;
            }
        }

        string text = Encoding.UTF8.GetString(buffer, offset, count - offset);
        if (!truncatedStart)
        {
            return text;
        }

        int firstNewline = text.IndexOf('\n');
        return firstNewline < 0 ? string.Empty : text[(firstNewline + 1)..];
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content ?? string.Empty);
    }
}
#endif
