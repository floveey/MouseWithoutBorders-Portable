// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.

using System.Linq;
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

    // Item 9: a cancelled close (user picks "keep editing") must leave
    // the close button usable and must not unregister the still-open
    // settings window, or the next tray click opens a second one.
    [TestMethod]
    public void CancelledCloseReenablesButtonAndKeepsRegistration()
    {
        Assert.IsTrue(FrmMatrix.CloseWasCancelled(formDisposed: false));
        Assert.IsFalse(FrmMatrix.CloseWasCancelled(formDisposed: true));

        var registered = new object();
        Assert.IsTrue(FrmMatrix.ShouldClearMatrixForm(registered, registered));
        Assert.IsFalse(FrmMatrix.ShouldClearMatrixForm(registered, new object()));
        Assert.IsFalse(FrmMatrix.ShouldClearMatrixForm(null, registered));
    }

    // Item 10: the key-mismatch warning repeats while the mismatch
    // persists (no one-shot latch) and re-arms once it clears.
    [TestMethod]
    public void KeyMismatchReminderRepeatsAndRearms()
    {
        var reminder = new FrmScreen.KeyMismatchReminder();
        Assert.IsFalse(reminder.ShouldNotify(keyMismatch: false, nowMilliseconds: 0));
        Assert.IsTrue(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: 0));
        Assert.IsFalse(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: 60_000));
        Assert.IsTrue(reminder.ShouldNotify(
            keyMismatch: true,
            nowMilliseconds: FrmScreen.KeyMismatchReminder.RepeatIntervalMilliseconds));
        Assert.IsFalse(reminder.ShouldNotify(keyMismatch: false, nowMilliseconds: 400_000));
        Assert.IsTrue(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: 400_001));
    }

    [TestMethod]
    public void TrayTextDistinguishesKeyMismatchWithinShellLimit()
    {
        UiLanguage.SetLanguage(UiLanguage.Chinese);
        string marked = FrmScreen.TrayTextWithKeyMismatch("Mouse Without Borders", keyMismatch: true);
        StringAssert.EndsWith(marked, "\u25CF \u5BC6\u94A5\u4E0D\u5339\u914D");
        // Idempotent, and switching language replaces the marker.
        Assert.AreEqual(marked, FrmScreen.TrayTextWithKeyMismatch(marked, keyMismatch: true));
        UiLanguage.SetLanguage(UiLanguage.English);
        StringAssert.EndsWith(
            FrmScreen.TrayTextWithKeyMismatch(marked, keyMismatch: true), "\u25CF Key mismatch");
        Assert.AreEqual("Mouse Without Borders",
            FrmScreen.TrayTextWithKeyMismatch(marked, keyMismatch: false));

        string longText = new('W', 200);
        Assert.IsTrue(FrmScreen.TrayTextWithKeyMismatch(longText, keyMismatch: true).Length <= 127);
    }

    [TestMethod]
    public void ForcedNotificationsKeepTheirDisplayTime()
    {
        Assert.AreEqual(20000, FrmScreen.ClampNotificationTimeout(forceShow: true, 20000));
        Assert.AreEqual(30000, FrmScreen.ClampNotificationTimeout(forceShow: true, 60000));
        Assert.AreEqual(5000, FrmScreen.ClampNotificationTimeout(forceShow: false, 20000));
        Assert.AreEqual(1000, FrmScreen.ClampNotificationTimeout(forceShow: true, 10));
    }

    // G-P3: one attribution everywhere - floveey maintains, aeae1 is
    // credited for the portable fork it builds on.
    [TestMethod]
    public void AboutCreditNamesFloveeyMaintainer()
    {
        UiLanguage.SetLanguage(UiLanguage.English);
        string english = FrmAbout.PortableForkCredit();
        StringAssert.Contains(english, "maintained by floveey");
        StringAssert.Contains(english, "portable fork by aeae1");
        Assert.IsFalse(english.Contains("maintained by aeae1"));

        UiLanguage.SetLanguage(UiLanguage.Chinese);
        string chinese = FrmAbout.PortableForkCredit();
        StringAssert.Contains(chinese, "floveey");
        StringAssert.Contains(chinese, "aeae1");
        Assert.AreNotEqual(english, chinese);
    }

    // IP mappings: only a local edit counts as dirty; a stale editor
    // (setting changed remotely, editor untouched) is not an edit and
    // must not be saved back over the newer setting.
    [TestMethod]
    public void IpMappingsDirtyOnlyForLocalEdits()
    {
        Assert.IsFalse(FrmMatrix.IpMappingsEdited("PC1 10.0.0.2", "PC1 10.0.0.2", editorEnabled: true));
        Assert.IsTrue(FrmMatrix.IpMappingsEdited("PC1 10.0.0.2", "PC1 10.0.0.3", editorEnabled: true));
        Assert.IsFalse(FrmMatrix.IpMappingsEdited("PC1 10.0.0.2", "PC1 10.0.0.3", editorEnabled: false));
        Assert.IsFalse(FrmMatrix.IpMappingsEdited(null, null, editorEnabled: true));
        Assert.IsTrue(FrmMatrix.IpMappingsEdited(null, "PC1 10.0.0.2", editorEnabled: true));
    }

    // A remote layout change must not overwrite unapplied local edits.
    [TestMethod]
    public void RemoteTilesDoNotOverwriteUnsavedEdits()
    {
        var local = new[] { (true, "LOCAL-PC", true), (true, "OFFICE", false) };
        var remote = new[] { (true, "OFFICE", false), (false, string.Empty, false) };
        CollectionAssert.AreEqual(local,
            FrmMatrix.MergeRemoteTiles(local, remote, preserveLocalEdits: true));
        CollectionAssert.AreEqual(remote,
            FrmMatrix.MergeRemoteTiles(local, remote, preserveLocalEdits: false));
        CollectionAssert.AreEqual(remote,
            FrmMatrix.MergeRemoteTiles(null, remote, preserveLocalEdits: true));
    }

    // Screen-reader names follow the selected language.
    [TestMethod]
    public void AccessibleNamesFollowLanguage()
    {
        UiLanguage.SetLanguage(UiLanguage.Chinese);
        string[] chinese = FrmMatrix.AccessibleNames();
        Assert.IsTrue(chinese.All(name => !string.IsNullOrWhiteSpace(name)));
        Assert.AreEqual("\u5B89\u5168\u5BC6\u94A5", chinese[0]);

        UiLanguage.SetLanguage(UiLanguage.English);
        CollectionAssert.AreEqual(
            new[] { "Security key", "Machine name to IP address mappings", "Copy security key" },
            FrmMatrix.AccessibleNames());
    }

    // Translation entry points: whole-path and prefix concatenations
    // became Format templates, so they translate with their argument.
    [TestMethod]
    public void FormattedMessagesTranslateWithTheirArguments()
    {
        UiLanguage.SetLanguage(UiLanguage.Chinese);
        StringAssert.Contains(
            UiLanguage.Format("Dump file created: {0} and placed in the Clipboard.", @"C:\logs\MagicMouse.log"),
            @"C:\logs\MagicMouse.log");
        Assert.AreNotEqual(
            "Dump file created: C:\\logs\\MagicMouse.log and placed in the Clipboard.",
            UiLanguage.Format("Dump file created: {0} and placed in the Clipboard.", @"C:\logs\MagicMouse.log"));
        foreach (string template in new[]
        {
            "MWB could not finish cleanup. {0}",
            "Transfer recovery could not be loaded: {0}",
            "The new key could not be saved. The previous key remains active.\r\n\r\n{0}",
            "The dump file could not be created. Details were written to the log.\r\n\r\n{0}",
            "You have unsaved changes to the security key, computer layout or IP address mappings.\r\n\r\nYes: apply them now.\r\nNo: discard them and close.\r\nCancel: keep editing.",
        })
        {
            Assert.AreNotEqual(template, UiLanguage.Text(template), template);
        }

        // Service status: enabled-but-not-running says so in Chinese
        // instead of only describing when it would start. This is the
        // exact string RefreshServiceSection shows; the previous
        // wording ("Service mode is on. The service starts...") is no
        // longer produced anywhere and has no translation entry.
        StringAssert.Contains(
            UiLanguage.Text("Service mode is on, but the service is not running. It starts with Windows and when this app starts; if it still does not run, check Settings > Installation."),
            "\u672A\u8FD0\u884C");
    }
}
