// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.

using System;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;

using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders.UnitTests.Core;

/// <summary>
/// Review 1.3.5 group C (UI/usability): bounded key-mismatch balloons,
/// the Alt+1 tab/radio mnemonic conflict, IP-mapping-only edits versus
/// remote matrix/key changes, and first-launch layout after scrolling.
/// </summary>
[TestClass]
public sealed class Review135GroupCTests
{
    private const long Minute = 60_000;
    private const long Hour = 60 * Minute;

    [TestCleanup]
    public void RestoreEnglish() => UiLanguage.SetLanguage(UiLanguage.English);

    // Item 1: first balloon is forced, repeats back off, and the total
    // is capped - a mismatch nobody can fix yet must not balloon every
    // five minutes forever (288/day). After the cap only the tray
    // marker remains, until the rolling window slides.
    [TestMethod]
    public void KeyMismatchBalloonsAreCappedWithBackoff()
    {
        var reminder = new FrmScreen.KeyMismatchReminder();
        long t0 = 1_000_000;
        Assert.IsTrue(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: t0));
        Assert.IsFalse(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: t0 + Minute));
        long second = t0 + FrmScreen.KeyMismatchReminder.RepeatIntervalMilliseconds;
        Assert.IsTrue(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: second));

        long thirdDue = second +
            FrmScreen.KeyMismatchReminder.SecondRepeatIntervalMilliseconds +
            FrmScreen.KeyMismatchReminder.JitterMilliseconds(t0, 2);
        Assert.IsFalse(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: thirdDue - 1));
        Assert.IsTrue(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: thirdDue));

        // Cap reached: no more balloons inside the rolling window,
        // however long the mismatch persists.
        Assert.IsFalse(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: thirdDue + Hour));
        Assert.IsFalse(reminder.ShouldNotify(
            keyMismatch: true,
            nowMilliseconds: t0 + FrmScreen.KeyMismatchReminder.NotificationWindowMilliseconds - 1));
        // Once the first balloon leaves the window, one more is allowed:
        // bounded, not permanently silent.
        Assert.IsTrue(reminder.ShouldNotify(
            keyMismatch: true,
            nowMilliseconds: t0 + FrmScreen.KeyMismatchReminder.NotificationWindowMilliseconds));
    }

    [TestMethod]
    public void KeyMismatchBalloonsStayBoundedOverADay()
    {
        var reminder = new FrmScreen.KeyMismatchReminder();
        int balloons = 0;
        for (long now = 0; now < 24 * Hour; now += Minute)
        {
            if (reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: now))
            {
                balloons++;
            }
        }

        Assert.IsTrue(balloons >= FrmScreen.KeyMismatchReminder.MaxNotifications, balloons.ToString());
        Assert.IsTrue(balloons <= 12, balloons.ToString());
    }

    // Item 1: clicking the balloon acknowledges it and pauses repeats,
    // even if the flag flaps as a good peer reconnects in between.
    [TestMethod]
    public void ClickingKeyMismatchBalloonPausesReminders()
    {
        var reminder = new FrmScreen.KeyMismatchReminder();
        long t0 = 2_000_000;
        Assert.IsTrue(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: t0));
        reminder.Acknowledge(t0 + 1000);
        Assert.IsFalse(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: t0 + 5 * Minute));
        Assert.IsFalse(reminder.ShouldNotify(keyMismatch: false, nowMilliseconds: t0 + 10 * Minute));
        Assert.IsFalse(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: t0 + Hour));
        long pauseEnds = t0 + 1000 + FrmScreen.KeyMismatchReminder.AcknowledgePauseMilliseconds;
        Assert.IsFalse(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: pauseEnds - 1));
        Assert.IsTrue(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: pauseEnds));
    }

    // Item 1: while Settings is open the user is already fixing the
    // key, so no balloon and no budget spent; closing Settings with
    // the mismatch still present produces the first balloon then. A
    // minimized Settings window does not mute the warning.
    [TestMethod]
    public void OpenSettingsSuppressesKeyMismatchBalloonWithoutSpendingBudget()
    {
        Assert.IsTrue(FrmScreen.SettingsSuppressesKeyMismatchBalloon(
            settingsExists: true, settingsVisible: true, settingsMinimized: false));
        Assert.IsFalse(FrmScreen.SettingsSuppressesKeyMismatchBalloon(
            settingsExists: true, settingsVisible: true, settingsMinimized: true));
        Assert.IsFalse(FrmScreen.SettingsSuppressesKeyMismatchBalloon(
            settingsExists: true, settingsVisible: false, settingsMinimized: false));
        Assert.IsFalse(FrmScreen.SettingsSuppressesKeyMismatchBalloon(
            settingsExists: false, settingsVisible: false, settingsMinimized: false));

        var reminder = new FrmScreen.KeyMismatchReminder();
        long t0 = 3_000_000;
        for (long now = t0; now < t0 + Hour; now += Minute)
        {
            Assert.IsFalse(reminder.ShouldNotify(
                keyMismatch: true, nowMilliseconds: now, settingsVisible: true));
        }

        Assert.IsTrue(reminder.ShouldNotify(
            keyMismatch: true, nowMilliseconds: t0 + Hour, settingsVisible: false));
    }

    // Item 1: flag flapping (good peer clears, bad attempt re-sets)
    // cannot produce balloons closer than the minimum interval, and
    // cannot reset the rolling cap.
    [TestMethod]
    public void KeyMismatchFlappingRespectsMinimumIntervalAndCap()
    {
        var reminder = new FrmScreen.KeyMismatchReminder();
        long t0 = 4_000_000;
        Assert.IsTrue(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: t0));
        Assert.IsFalse(reminder.ShouldNotify(keyMismatch: false, nowMilliseconds: t0 + 10_000));
        Assert.IsFalse(reminder.ShouldNotify(
            keyMismatch: true,
            nowMilliseconds: t0 + FrmScreen.KeyMismatchReminder.MinIntervalMilliseconds - 1));
        Assert.IsTrue(reminder.ShouldNotify(
            keyMismatch: true,
            nowMilliseconds: t0 + FrmScreen.KeyMismatchReminder.MinIntervalMilliseconds));

        // Third flap inside the window is the last balloon allowed.
        long third = t0 + 2 * FrmScreen.KeyMismatchReminder.MinIntervalMilliseconds;
        Assert.IsFalse(reminder.ShouldNotify(keyMismatch: false, nowMilliseconds: third - 1000));
        Assert.IsTrue(reminder.ShouldNotify(keyMismatch: true, nowMilliseconds: third));
        Assert.IsFalse(reminder.ShouldNotify(keyMismatch: false, nowMilliseconds: third + 1000));
        Assert.IsFalse(reminder.ShouldNotify(
            keyMismatch: true, nowMilliseconds: third + Hour));
    }

    // Item 1: the mismatch flag expires when its evidence is stale
    // (peer shut down / stopped trying), but fresh invalid attempts -
    // or a socket young enough to be an unjudged handshake - keep it.
    [TestMethod]
    public void StaleKeyMismatchEvidenceExpires()
    {
        long t0 = 5_000_000;
        long stale = FrmScreen.KeyMismatchReminder.StaleEvidenceMilliseconds;
        Assert.IsFalse(FrmScreen.KeyMismatchReminder.IsStaleEvidence(t0, t0, t0, t0 + stale - 1));
        Assert.IsTrue(FrmScreen.KeyMismatchReminder.IsStaleEvidence(t0, t0, t0, t0 + stale));
        Assert.IsTrue(FrmScreen.KeyMismatchReminder.IsStaleEvidence(t0, null, null, t0 + stale));
        // A peer still retrying refreshes the invalid-key evidence.
        Assert.IsFalse(FrmScreen.KeyMismatchReminder.IsStaleEvidence(
            t0, t0 + stale - Hour, t0 + stale - Hour, t0 + stale));
        // A just-born socket may not have been judged yet.
        Assert.IsFalse(FrmScreen.KeyMismatchReminder.IsStaleEvidence(
            t0, t0, t0 + stale - Minute, t0 + stale));

        var reminder = new FrmScreen.KeyMismatchReminder();
        Assert.IsTrue(reminder.Observe(keyMismatch: true, t0, t0, t0));
        Assert.IsTrue(reminder.Observe(keyMismatch: true, t0 + stale - 1, t0, t0));
        Assert.IsFalse(reminder.Observe(keyMismatch: true, t0 + stale, t0, t0));
    }

    // 1.3.6 P1: InvalidKey sockets are pruned after ~60s, so socket
    // evidence alone expires the flag while a peer is still retrying.
    // The last noted invalid-key tick must be folded in.
    [TestMethod]
    public void LastInvalidKeyTickKeepsMismatchEvidenceYoung()
    {
        Assert.IsNull(FrmScreen.CombineNewestInvalidKeyTick(null, 0));
        Assert.IsNull(FrmScreen.CombineNewestInvalidKeyTick(null, -1));
        Assert.AreEqual(10L, FrmScreen.CombineNewestInvalidKeyTick(10, 0));
        Assert.AreEqual(20L, FrmScreen.CombineNewestInvalidKeyTick(null, 20));
        Assert.AreEqual(20L, FrmScreen.CombineNewestInvalidKeyTick(10, 20));
        Assert.AreEqual(30L, FrmScreen.CombineNewestInvalidKeyTick(30, 20));

        // Episode first seen at 0; by 4h01m the socket is long pruned
        // (null) but the peer retried at 3h58m, so no expiry.
        var reminder = new FrmScreen.KeyMismatchReminder();
        Assert.IsTrue(reminder.Observe(keyMismatch: true, 0, 0, 0));
        long? evidence = FrmScreen.CombineNewestInvalidKeyTick(
            socketInvalidTick: null,
            lastInvalidKeyTick: 3 * Hour + 58 * Minute);
        Assert.IsTrue(reminder.Observe(
            keyMismatch: true, 4 * Hour + Minute, evidence, null));

        // Contrast: without the noted tick the same moment expires.
        var pruned = new FrmScreen.KeyMismatchReminder();
        Assert.IsTrue(pruned.Observe(keyMismatch: true, 0, 0, 0));
        Assert.IsFalse(pruned.Observe(
            keyMismatch: true, 4 * Hour + Minute, null, null));
    }

    // 1.3.6 P3b: tray truncation stays within 127 chars, reserves the
    // ellipsis, never splits a surrogate pair, never stacks markers.
    [TestMethod]
    public void TrayTextTruncationBoundaries()
    {
        Assert.AreEqual("PC", FrmScreen.TrayTextWithKeyMismatch("PC", false));
        string marked = FrmScreen.TrayTextWithKeyMismatch("PC", true);
        Assert.AreEqual(marked, FrmScreen.TrayTextWithKeyMismatch(marked, true));

        string longName = new string('a', 300);
        string truncated = FrmScreen.TrayTextWithKeyMismatch(longName, true);
        Assert.IsTrue(truncated.Length <= 127, truncated.Length.ToString());
        Assert.IsTrue(truncated.Contains("\u2026"));

        // High surrogate exactly at the cut point backs off by one.
        string marker = "\n\u25CF Key mismatch";
        int keep = 127 - marker.Length - 1;
        string emojiName = new string('a', keep - 1) + "\U0001F600"
            + new string('b', 50);
        string emojiCut = FrmScreen.TrayTextWithKeyMismatch(emojiName, true);
        Assert.IsTrue(emojiCut.Length <= 127, emojiCut.Length.ToString());
        Assert.IsFalse(char.IsHighSurrogate(emojiCut[keep - 2]));
        Assert.AreEqual('\u2026', emojiCut[keep - 1]);

        Assert.IsTrue(
            FrmScreen.TrayTextWithKeyMismatch(null, true).Length <= 127);
        Assert.IsTrue(FrmScreen.TrayTextWithKeyMismatch(
            new string('a', 127), true).Length <= 127);
    }

    [TestMethod]
    public void KeyMismatchJitterIsBoundedAndDeterministic()
    {
        foreach (long seed in new long[] { 0, 1, 123_456_789, long.MaxValue / 4 })
        {
            long jitter = FrmScreen.KeyMismatchReminder.JitterMilliseconds(seed, 2);
            Assert.IsTrue(jitter >= 0, jitter.ToString());
            Assert.IsTrue(
                jitter <= FrmScreen.KeyMismatchReminder.JitterMaxMilliseconds, jitter.ToString());
            Assert.AreEqual(jitter, FrmScreen.KeyMismatchReminder.JitterMilliseconds(seed, 2));
        }
    }

    // Item 9: Alt+1..Alt+9 are the tab mnemonics, so the number-switch
    // radio must not claim a digit. Its mnemonic is D in both
    // languages, and no Other Options mnemonic collides with a tab.
    [TestMethod]
    public void NumberSwitchMnemonicDoesNotCollideWithTabs()
    {
        Assert.AreEqual('D', FrmMatrix.MnemonicChar(FrmMatrix.NumberSwitchCaption));
        Assert.AreEqual('F', FrmMatrix.MnemonicChar("&F1-F4"));
        Assert.AreEqual('N', FrmMatrix.MnemonicChar("&None"));
        Assert.AreEqual('N', FrmMatrix.MnemonicChar("\u65E0(&N)"));
        Assert.AreEqual('\0', FrmMatrix.MnemonicChar("Fish && Chips"));
        Assert.AreEqual('\0', FrmMatrix.MnemonicChar(null));
        Assert.AreEqual('\0', FrmMatrix.MnemonicChar(string.Empty));

        char[] otherPageMnemonics = { 'W', 'H', 'B', 'S', 'T', 'F', 'D', 'N' };
        for (int tab = 0; tab < 9; tab++)
        {
            Assert.IsFalse(
                FrmMatrix.TabMnemonicYieldsToControl(tab, otherPageMnemonics), tab.ToString());
        }

        // The guard itself: a page control claiming the digit wins.
        Assert.IsTrue(FrmMatrix.TabMnemonicYieldsToControl(0, new[] { '1' }));
        Assert.IsFalse(FrmMatrix.TabMnemonicYieldsToControl(1, new[] { '1' }));
        Assert.IsFalse(FrmMatrix.TabMnemonicYieldsToControl(0, null));
        Assert.IsFalse(FrmMatrix.TabMnemonicYieldsToControl(-1, new[] { '1' }));

        UiLanguage.SetLanguage(UiLanguage.Chinese);
        Assert.AreEqual(
            'D', FrmMatrix.MnemonicChar(UiLanguage.Text(FrmMatrix.NumberSwitchCaption)));
        Assert.AreEqual('D', FrmMatrix.MnemonicChar(UiLanguage.Text("1, 2, 3, 4 (&D)")));
    }

    // G2: an IP-mapping-only edit must not preserve the stale local
    // matrix/key against a remote change, but must still count as
    // unsaved for the close confirmation and dirty marker.
    [TestMethod]
    public void IpMappingOnlyEditDoesNotBlockRemoteMatrixOrKey()
    {
        const string applied = "key|1|PC1|PC2";
        // IP-only edit: matrix/key state unchanged.
        Assert.IsFalse(FrmMatrix.PreserveLocalMatrixEdits(
            formShown: true, applied, applied));
        Assert.IsTrue(FrmMatrix.AnyUnsavedEdits(
            formShown: true, applied, applied, ipMappingsEdited: true));

        // Matrix/key edit: preserved against the remote change.
        Assert.IsTrue(FrmMatrix.PreserveLocalMatrixEdits(
            formShown: true, applied, "otherkey|1|PC1|PC2"));
        Assert.IsTrue(FrmMatrix.AnyUnsavedEdits(
            formShown: true, applied, "otherkey|2|PC1|PC2", ipMappingsEdited: false));

        // Nothing edited.
        Assert.IsFalse(FrmMatrix.AnyUnsavedEdits(
            formShown: true, applied, applied, ipMappingsEdited: false));

        // No baseline yet (form not loaded/applied): nothing to preserve,
        // but an IP edit is still unsaved.
        Assert.IsFalse(FrmMatrix.PreserveLocalMatrixEdits(
            formShown: true, appliedSnapshot: null, applied));
        Assert.IsTrue(FrmMatrix.AnyUnsavedEdits(
            formShown: true, appliedSnapshot: null, applied, ipMappingsEdited: true));

        // Before the form is shown, neither counts.
        Assert.IsFalse(FrmMatrix.PreserveLocalMatrixEdits(
            formShown: false, applied, "otherkey|1|PC1|PC2"));
        Assert.IsFalse(FrmMatrix.AnyUnsavedEdits(
            formShown: false, applied, "otherkey|1|PC1|PC2", ipMappingsEdited: true));
    }

    // G4: layout always starts from the unscrolled origin.
    [TestMethod]
    public void FirstLaunchLayoutResetsScrollPosition()
    {
        Assert.AreEqual(Point.Empty, FirstLaunchForm.ScrollPositionForLayout(new Point(0, -300)));
        Assert.AreEqual(Point.Empty, FirstLaunchForm.ScrollPositionForLayout(new Point(-50, -1200)));
        Assert.AreEqual(Point.Empty, FirstLaunchForm.ScrollPositionForLayout(Point.Empty));
    }

    // G4 regression: scroll the wizard down, then relayout (what a
    // language switch or DPI change does). Controls must land at their
    // unscrolled coordinates, not shifted up by the scroll offset.
    [TestMethod]
    public void FirstLaunchRelayoutAfterScrollingDoesNotDrift()
    {
        UiLanguage.SetLanguage(UiLanguage.English);
        using var form = new FirstLaunchForm(
            @"C:\Users\Sam\AppData\Local\Programs\Mouse Without Borders");
        form.Show();
        Application.DoEvents();
        try
        {
            form.ClientSize = new Size(form.ClientSize.Width, 300);
            form.AutoScrollMinSize = new Size(0, 2000);
            form.AutoScrollPosition = new Point(0, 250);
            Application.DoEvents();
            Assert.IsTrue(form.AutoScrollPosition.Y < 0, form.AutoScrollPosition.ToString());

            typeof(FirstLaunchForm)
                .GetMethod("LayoutContent", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(form, null);

            // Assert synchronously: a later layout/focus pass scrolling
            // the active button into view is framework behavior, not
            // the coordinate drift under test.
            Assert.AreEqual(Point.Empty, form.AutoScrollPosition);
            int minTop = form.Controls.Cast<Control>().Min(control => control.Top);
            Assert.IsTrue(minTop >= 0, minTop.ToString());
        }
        finally
        {
            form.Close();
        }
    }

    // Review fix (medium-low 1): the switch-PC tooltip spells out the
    // exact key ranges, so its translation key must carry them too -
    // the pre-range wording must not linger as an orphan key, and the
    // composed "Default: None." suffix still translates around it.
    [TestMethod]
    public void SwitchPcTooltipHasCurrentTranslationKey()
    {
        const string english =
            "Hold Ctrl+Alt and the chosen function key (F1-F4) or number (1-4) to switch directly to a PC.";
        const string chinese =
            "\u6309\u4F4F Ctrl+Alt \u548C\u6240\u9009\u529F\u80FD\u952E\uFF08F1-F4\uFF09\u6216\u6570\u5B57\u952E\uFF081-4\uFF09\uFF0C\u76F4\u63A5\u5207\u6362\u5230\u5BF9\u5E94\u7535\u8111\u3002";
        Assert.IsFalse(UiLanguage.TranslationTable.ContainsKey(
            "Hold Ctrl+Alt and the chosen function key or number to switch directly to a PC."));

        UiLanguage.SetLanguage(UiLanguage.Chinese);
        Assert.AreEqual(chinese, UiLanguage.Text(english));
        Assert.AreEqual(
            chinese + "\n\n\u9ED8\u8BA4\u503C\uFF1A\u65E0\u3002",
            UiLanguage.Text(english + "\n\nDefault: None."));
    }

    // Review fix (low 2): truncating the tray text to fit the marker
    // must show an ellipsis instead of cutting a peer name in half
    // silently, and must never split a surrogate pair.
    [TestMethod]
    public void TrayTextTruncationAddsEllipsisWithoutSplittingSurrogates()
    {
        UiLanguage.SetLanguage(UiLanguage.English);
        string truncated = FrmScreen.TrayTextWithKeyMismatch(
            new string('W', 200), keyMismatch: true);
        Assert.AreEqual(
            new string('W', 111) + "\u2026\n\u25CF Key mismatch", truncated);
        Assert.AreEqual(127, truncated.Length);
        // Re-applying (every refresh tick) is idempotent.
        Assert.AreEqual(
            truncated, FrmScreen.TrayTextWithKeyMismatch(truncated, keyMismatch: true));

        // The cut would land between the halves of the emoji: the
        // whole pair is dropped rather than leaving a lone surrogate.
        string emojiCut = FrmScreen.TrayTextWithKeyMismatch(
            new string('A', 110) + "\U0001F600" + new string('B', 50),
            keyMismatch: true);
        Assert.AreEqual(
            new string('A', 110) + "\u2026\n\u25CF Key mismatch", emojiCut);
        Assert.IsFalse(emojiCut.Any(char.IsSurrogate), emojiCut);

        // Text that already fits is untouched apart from the marker.
        Assert.AreEqual(
            "PC-1\n\u25CF Key mismatch",
            FrmScreen.TrayTextWithKeyMismatch("PC-1", keyMismatch: true));

        UiLanguage.SetLanguage(UiLanguage.Chinese);
        string chinese = FrmScreen.TrayTextWithKeyMismatch(
            new string('W', 200), keyMismatch: true);
        Assert.AreEqual(
            new string('W', 118) + "\u2026\n\u25CF \u5BC6\u94A5\u4E0D\u5339\u914D",
            chinese);
        Assert.AreEqual(127, chinese.Length);
    }
}
