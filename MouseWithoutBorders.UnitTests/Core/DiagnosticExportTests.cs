// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.

using System.Text;

using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders.UnitTests.Core;

// One test mutates Encryption.MyKey, so do not run this class in parallel.
[TestClass, DoNotParallelize]
public sealed class DiagnosticExportTests
{
    private const string Secret = "s3cr3t-pairing-key";

    [TestMethod]
    public void RedactTextRemovesKnownSecretsAndSecretFields()
    {
        string text = "key is " + Secret + " and {\"SecurityKey\":{\"value\":\"" + Secret
            + "\"},\"Other\":\"keep\"} checksum abc123";
        string redacted = DiagnosticExport.RedactText(text, new[] { Secret, "abc123" });

        StringAssert.Contains(redacted, DiagnosticExport.Redacted);
        StringAssert.Contains(redacted, "\"Other\":\"keep\"");
        Assert.IsFalse(redacted.Contains(Secret, StringComparison.Ordinal));
        Assert.IsFalse(redacted.Contains("abc123", StringComparison.Ordinal));
    }

    [TestMethod]
    public void RedactPreferencesRemovesKeyMaterialButKeepsSettings()
    {
        string json = """
            {
              "properties": {
                "SecurityKey": { "value": "s3cr3t-pairing-key" },
                "Language": "zh-CN",
                "UseService": true,
                "Nested": { "ApiToken": "tok", "Note": "contains s3cr3t-pairing-key inside" }
              }
            }
            """;

        string redacted = DiagnosticExport.RedactPreferencesJson(json, new[] { Secret });

        Assert.IsFalse(redacted.Contains(Secret, StringComparison.Ordinal));
        Assert.IsFalse(redacted.Contains("tok", StringComparison.Ordinal));
        StringAssert.Contains(redacted, "\"Language\": \"zh-CN\"");
        StringAssert.Contains(redacted, "\"UseService\": true");
        StringAssert.Contains(redacted, DiagnosticExport.Redacted);
    }

    [TestMethod]
    public void RedactPreferencesRemovesSecretsInsideArrays()
    {
        string json = """
            {
              "Notes": ["contains s3cr3t-pairing-key inside", "keep-me"],
              "ApiToken": ["tok-one-aaa", "tok-two-bbb"],
              "Nested": [["deep s3cr3t-pairing-key"], { "Note": "also s3cr3t-pairing-key" }],
              "Language": "zh-CN"
            }
            """;

        string redacted = DiagnosticExport.RedactPreferencesJson(json, new[] { Secret });

        Assert.IsFalse(redacted.Contains(Secret, StringComparison.Ordinal));
        Assert.IsFalse(redacted.Contains("tok-one-aaa", StringComparison.Ordinal));
        Assert.IsFalse(redacted.Contains("tok-two-bbb", StringComparison.Ordinal));
        StringAssert.Contains(redacted, "\"keep-me\"");
        StringAssert.Contains(redacted, "\"Language\": \"zh-CN\"");
        StringAssert.Contains(redacted, DiagnosticExport.Redacted);
    }

    [TestMethod]
    public void RedactTextRemovesWholeArrayAndNestedSecretValues()
    {
        string text = "{\"ApiToken\":[\"tok-one-aaa\",\"tok-two-bbb\"],"
            + "\"Credentials\":{\"user\":\"someone\",\"pass\":\"hunter2\"},"
            + "\"security_key\":\"value-one\",\"api-key\":\"value-two\","
            + "\"passphrase\":\"value-three\",\"Other\":\"keep\"}";

        string redacted = DiagnosticExport.RedactText(text, Array.Empty<string>());

        foreach (string leaked in new[]
            { "tok-one-aaa", "tok-two-bbb", "someone", "hunter2", "value-one", "value-two", "value-three" })
        {
            Assert.IsFalse(redacted.Contains(leaked, StringComparison.Ordinal), leaked);
        }

        StringAssert.Contains(redacted, "\"Other\":\"keep\"");
    }

    [TestMethod]
    public void ChecksumIsKeptAndUnrelatedNumbersAreNotRewritten()
    {
        string previousKey = Encryption.MyKey;
        try
        {
            Encryption.MyKey = "checksum-test-key";
            string checksum = Logger.GetChecksum(Encryption.MyKey);
            string text = "2026-12-27 peer 192.168.1." + checksum
                + " port 5" + checksum + " checksum " + checksum
                + " key checksum-test-key";

            string redacted = DiagnosticExport.RedactText(text, DiagnosticExport.KnownSecrets());

            Assert.IsFalse(redacted.Contains("checksum-test-key", StringComparison.Ordinal));
            StringAssert.Contains(redacted, "2026-12-27");
            StringAssert.Contains(redacted, "192.168.1." + checksum);
            StringAssert.Contains(redacted, "port 5" + checksum);
            StringAssert.Contains(redacted, "checksum " + checksum);
        }
        finally
        {
            Encryption.MyKey = previousKey;
        }
    }

    [TestMethod]
    public void DecodeLogTailDropsPartialFirstLineAndSplitUtf8()
    {
        byte[] full = Encoding.UTF8.GetBytes("第一行残片\n第二行中文\n第三行\n");

        // Start inside the second character (3 bytes each) of the first line.
        byte[] tail = full[4..];
        string decoded = DiagnosticExport.DecodeLogTail(tail, tail.Length, truncatedStart: true);

        Assert.AreEqual("第二行中文\n第三行\n", decoded);
        Assert.IsFalse(decoded.Contains('�', StringComparison.Ordinal));
        Assert.AreEqual(
            "第一行残片\n第二行中文\n第三行\n",
            DiagnosticExport.DecodeLogTail(full, full.Length, truncatedStart: false));
        Assert.AreEqual(
            string.Empty,
            DiagnosticExport.DecodeLogTail(tail, 5, truncatedStart: true));
    }

    [TestMethod]
    public void RedactPreferencesNeverEchoesUnparseableInput()
    {
        string redacted = DiagnosticExport.RedactPreferencesJson("not json " + Secret, new[] { Secret });

        Assert.IsFalse(redacted.Contains(Secret, StringComparison.Ordinal));
        StringAssert.Contains(redacted, "not included");
    }

    [TestMethod]
    public void SecretFieldNamesAreRecognized()
    {
        Assert.IsTrue(DiagnosticExport.IsSecretFieldName("SecurityKey"));
        Assert.IsTrue(DiagnosticExport.IsSecretFieldName("pairingKey"));
        Assert.IsTrue(DiagnosticExport.IsSecretFieldName("ApiToken"));
        Assert.IsTrue(DiagnosticExport.IsSecretFieldName("security_key"));
        Assert.IsTrue(DiagnosticExport.IsSecretFieldName("api_key"));
        Assert.IsTrue(DiagnosticExport.IsSecretFieldName("Api-Key"));
        Assert.IsTrue(DiagnosticExport.IsSecretFieldName("passphrase"));
        Assert.IsTrue(DiagnosticExport.IsSecretFieldName("PassPhrase"));
        Assert.IsTrue(DiagnosticExport.IsSecretFieldName("credential"));
        Assert.IsTrue(DiagnosticExport.IsSecretFieldName("Credentials"));
        Assert.IsTrue(DiagnosticExport.IsSecretFieldName("encryption_key"));
        Assert.IsTrue(DiagnosticExport.IsSecretFieldName("Key"));
        Assert.IsFalse(DiagnosticExport.IsSecretFieldName("Language"));
        Assert.IsFalse(DiagnosticExport.IsSecretFieldName("MachinePool"));
        Assert.IsFalse(DiagnosticExport.IsSecretFieldName("KeyboardLayout"));
        Assert.IsFalse(DiagnosticExport.IsSecretFieldName("HotKey"));
    }

    [TestMethod]
    public void ManifestListsContentsAndRedaction()
    {
        string manifest = DiagnosticExport.BuildManifest();

        foreach (string line in DiagnosticExport.ContentsDescription)
        {
            StringAssert.Contains(manifest, line);
        }

        StringAssert.Contains(manifest, "clipboard contents");
        StringAssert.Contains(manifest, "security key");
    }
}
