// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.

using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Class;

namespace MouseWithoutBorders.UnitTests.Core;

/// <summary>
/// Usability/i18n fixes: settings-title suffix handling in both
/// languages, dirty marker composition, and translation coverage for
/// the strings this group added (about block, pairing steps, dynamic
/// transfer errors).
/// </summary>
[TestClass]
public sealed class UiGroupCTests
{
    private const string EnglishSuffix = " (preferences could not be saved)";
    private const string ChineseSuffix = "\uFF08\u504F\u597D\u8BBE\u7F6E\u65E0\u6CD5\u4FDD\u5B58\uFF09";
    private const string BaseTitle = "Mouse Without Borders 1.3.3 - Settings";

    [TestCleanup]
    public void RestoreEnglish() => UiLanguage.SetLanguage(UiLanguage.English);

    [TestMethod]
    public void ChineseUnsavedSuffixIsStrippedByExactMatch()
    {
        // Regression: stripping searched for " (" and sliced at -1 for
        // the full-width Chinese suffix, throwing once a second.
        string title = BaseTitle + ChineseSuffix;
        Assert.AreEqual(BaseTitle, FrmMatrix.StripTitleSuffixes(title, ChineseSuffix));
        Assert.AreEqual(BaseTitle, FrmMatrix.ComposeTitle(title, ChineseSuffix, saveFailed: false, dirty: false));
        Assert.AreEqual(title, FrmMatrix.ComposeTitle(title, ChineseSuffix, saveFailed: true, dirty: false));
    }

    [TestMethod]
    public void EnglishSuffixAndLanguageSwitchAreHandled()
    {
        string english = BaseTitle + EnglishSuffix;
        Assert.AreEqual(BaseTitle, FrmMatrix.StripTitleSuffixes(english, ChineseSuffix));
        // Switching language while the save failure persists swaps the
        // suffix instead of stacking both.
        Assert.AreEqual(BaseTitle + ChineseSuffix,
            FrmMatrix.ComposeTitle(english, ChineseSuffix, saveFailed: true, dirty: false));
        Assert.AreEqual(BaseTitle + EnglishSuffix,
            FrmMatrix.ComposeTitle(BaseTitle + ChineseSuffix, EnglishSuffix, saveFailed: true, dirty: false));
    }

    [TestMethod]
    public void DirtyMarkerComposesBeforeUnsavedSuffix()
    {
        Assert.AreEqual(BaseTitle + " *",
            FrmMatrix.ComposeTitle(BaseTitle, ChineseSuffix, saveFailed: false, dirty: true));
        Assert.AreEqual(BaseTitle + " *" + ChineseSuffix,
            FrmMatrix.ComposeTitle(BaseTitle, ChineseSuffix, saveFailed: true, dirty: true));
        // Idempotent: recomposing an already-composed title is stable.
        string composed = BaseTitle + " *" + ChineseSuffix;
        Assert.AreEqual(composed, FrmMatrix.ComposeTitle(composed, ChineseSuffix, saveFailed: true, dirty: true));
        Assert.AreEqual(BaseTitle, FrmMatrix.ComposeTitle(composed, ChineseSuffix, saveFailed: false, dirty: false));
    }

    [TestMethod]
    public void TitleWithoutSuffixIsUnchanged()
    {
        Assert.AreEqual(BaseTitle, FrmMatrix.StripTitleSuffixes(BaseTitle, ChineseSuffix));
        Assert.AreEqual(string.Empty, FrmMatrix.StripTitleSuffixes(null, ChineseSuffix));
        Assert.AreEqual(BaseTitle, FrmMatrix.ComposeTitle(BaseTitle, null, saveFailed: false, dirty: false));
    }

    [TestMethod]
    public void AddedStringsAreTranslated()
    {
        UiLanguage.SetLanguage(UiLanguage.Chinese);
        foreach (string key in new[]
        {
            "This copy is running as SYSTEM for the sign-in screen, so it will not open transferred files. Open the file from Mouse Without Borders on the normal desktop instead.\n\n",
            "Mouse Without Borders hit an unexpected error and will keep running. Details were written to the log.",
            "ABOUT THIS PORTABLE EDITION\r\n\r\n",
            "WHAT THIS EDITION CHANGES\r\n\r\n",
            "PROJECT ORIGINS AND CONTINUING WORK\r\n\r\n",
            "Copy key",
            "Unsaved changes",
            "\u25CF This computer",
            "\u25CF Not configured",
            "\u25CF Connecting\u2026",
            "\u25CF Disconnected",
            "\u25CF Waiting\u2026",
            "The peer no longer has this transfer.",
            "Checksum mismatch. Retry will verify and replace the incomplete data.",
            "This transfer record has expired. Check received files before dragging again.",
        })
        {
            string translated = UiLanguage.Text(key);
            Assert.AreNotEqual(key, translated, key);
            Assert.IsFalse(string.IsNullOrWhiteSpace(translated), key);
        }

        Assert.AreEqual("\u542F\u7528 PC1", UiLanguage.Format("Enable {0}", "PC1"));
        Assert.AreEqual("PC1\uFF1A\u5DF2\u8FDE\u63A5", UiLanguage.Format("{0}: {1}", "PC1", "\u5DF2\u8FDE\u63A5"));
    }
}
