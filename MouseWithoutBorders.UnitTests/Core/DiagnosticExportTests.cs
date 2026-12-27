// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.

using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders.UnitTests.Core;

[TestClass]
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
        Assert.IsFalse(DiagnosticExport.IsSecretFieldName("Language"));
        Assert.IsFalse(DiagnosticExport.IsSecretFieldName("MachinePool"));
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
