// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.

using System.Drawing;
using System.Windows.Forms;

using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders.UnitTests.Core;

/// <summary>
/// UI/ease-of-use fixes: service-install pre-flight, language-bar-anchored
/// File Transfers button layout, first-launch working-area clamp and the
/// bilingual diagnostics README.
/// </summary>
[TestClass]
public sealed class UiGroupDTests
{
    private const string Windows = @"C:\Windows";

    [TestMethod]
    public void ServicePrefsPreflightRejectsDriveRootAndWindowsFolder()
    {
        string root = FrmMatrix.ServicePrefsPathProblem(
            @"C:\MouseWithoutBorders.prefs.json", Windows);
        StringAssert.Contains(root, "root of a drive");
        StringAssert.Contains(root, "no administrator approval was requested");

        string windows = FrmMatrix.ServicePrefsPathProblem(
            @"C:\Windows\System32\MouseWithoutBorders.prefs.json", Windows);
        StringAssert.Contains(windows, "inside the Windows folder");

        // Traversal into the Windows folder is caught by the shared
        // validator even though the literal prefix looks harmless.
        Assert.IsNotNull(FrmMatrix.ServicePrefsPathProblem(
            @"C:\Users\x\..\..\Windows\MouseWithoutBorders.prefs.json", Windows));

        Assert.IsNull(FrmMatrix.ServicePrefsPathProblem(
            @"C:\Users\x\Documents\MouseWithoutBorders.prefs.json", Windows));
        Assert.IsNull(FrmMatrix.ServicePrefsPathProblem(
            @"D:\Portable Apps\MouseWithoutBorders.prefs.json", Windows));
    }

    [TestMethod]
    public void FileTransfersButtonFollowsLanguageBarAndNeverOverlapsSelector()
    {
        var bar = new Rectangle(0, 0, 640, 36);
        var bounds = FrmMatrix.FileTransfersButtonBounds(
            clientWidth: 640, bar, selectorRight: 260, selectorHeight: 24,
            textSize: new Size(90, 15), gap: 6);

        // Height matches the language selector and it is centered in the bar.
        Assert.AreEqual(24, bounds.Height);
        Assert.AreEqual((bar.Height - bounds.Height) / 2, bounds.Top);
        // Right-aligned inside the client area, clear of the selector.
        Assert.AreEqual(640 - 6, bounds.Right);
        Assert.IsTrue(bounds.Left > 260);

        // A narrow window caps the width instead of overlapping the
        // selector or stretching the window.
        var narrow = FrmMatrix.FileTransfersButtonBounds(
            clientWidth: 340, bar, selectorRight: 260, selectorHeight: 24,
            textSize: new Size(90, 15), gap: 6);
        Assert.IsTrue(narrow.Left >= 260 + 6, narrow.ToString());
        Assert.AreEqual(340 - 6, narrow.Right);
        Assert.IsTrue(narrow.Width < bounds.Width);
    }

    [TestMethod]
    public void FirstLaunchClientSizeClampsToWorkingArea()
    {
        var desired = new Size(1280, 1150); // 640x575 at 200% DPI
        var clamped = FirstLaunchForm.ClampClientSize(
            desired, new Size(1024, 720), new Size(16, 39));
        Assert.AreEqual(new Size(1008, 681), clamped);

        // A roomy working area leaves the size untouched.
        Assert.AreEqual(desired, FirstLaunchForm.ClampClientSize(
            desired, new Size(2560, 1400), new Size(16, 39)));
    }

    [TestMethod]
    public void PairingGuideSitsBelowKeyRowWithBottomClearance()
    {
        // Below whichever of the key box / New Key button ends lower,
        // never pinned to the group bottom where large text overlaps it.
        Assert.AreEqual(46, FrmMatrix.PairingGuideTop(textBoxBottom: 39, buttonBottom: 42));
        Assert.AreEqual(64, FrmMatrix.PairingGuideTop(textBoxBottom: 60, buttonBottom: 42));
        // Required group height leaves exactly 6px under the guide.
        Assert.AreEqual(69, FrmMatrix.PairingGuideRequiredHeight(guideTop: 46, guideHeight: 17));
    }

    [TestMethod]
    public void UiTokensAreTheSharedScale()
    {
        Assert.AreEqual(12, UiTokens.PageMargin);
        Assert.AreEqual(8, UiTokens.CardRadius);
        Assert.AreEqual(6, UiTokens.ButtonRadius);
        Assert.AreEqual(4, UiTokens.BoxRadius);
        Assert.IsTrue(UiTokens.ButtonHeight is >= 28 and <= 32);
        Assert.IsTrue(UiTokens.SmallButtonHeight is >= 28 and <= 32);

        using var english = UiTokens.DefaultFont(chinese: false);
        Assert.IsTrue(english.SizeInPoints >= 9f);
        // A larger size (text scaling) is preserved, never shrunk to 9.
        using var scaled = UiTokens.DefaultFont(chinese: true, minimumSize: 18f);
        Assert.AreEqual(18f, scaled.SizeInPoints, 0.01f);

        using var path = UiTokens.RoundedPath(new Rectangle(0, 0, 88, 30), UiTokens.ButtonRadius);
        // GDI+ arc bounds carry float error (~1e-6); compare with tolerance.
        var pathBounds = path.GetBounds();
        Assert.AreEqual(0f, pathBounds.X, 0.01f);
        Assert.AreEqual(0f, pathBounds.Y, 0.01f);
        Assert.AreEqual(88f, pathBounds.Width, 0.01f);
        Assert.AreEqual(30f, pathBounds.Height, 0.01f);
    }

    [TestMethod]
    public void FileTransfersButtonRightEdgeUsesPageMargin()
    {
        var bar = new Rectangle(0, 0, 640, 36);
        var bounds = FrmMatrix.FileTransfersButtonBounds(
            clientWidth: 640, bar, selectorRight: 152, selectorHeight: 28,
            textSize: new Size(90, 15), gap: UiTokens.PageMargin);
        Assert.AreEqual(640 - UiTokens.PageMargin, bounds.Right);
        Assert.AreEqual(28, bounds.Height);
        Assert.IsTrue(bounds.Left > 152);

        // At 200% the six tabs nearly reach the right margin (tab
        // strip right edge ~831 in this geometry), but the button is
        // in the language bar row above the tab strip, so the rows are
        // vertically disjoint and the tab edge must not squeeze it:
        // full caption width, left edge left of the last tab is fine.
        var at200 = FrmMatrix.FileTransfersButtonBounds(
            clientWidth: 1028, bar, selectorRight: 292, selectorHeight: 40,
            textSize: new Size(152, 29), gap: UiTokens.PageMargin);
        Assert.AreEqual(152 + (UiTokens.PageMargin * 3), at200.Width, at200.ToString());
        Assert.AreEqual(1028 - UiTokens.PageMargin, at200.Right);
        Assert.IsTrue(at200.Top >= bar.Top && at200.Bottom <= bar.Bottom,
            "button stays inside the language bar row: " + at200);
    }

    [TestMethod]
    public void DiagnosticsReadmeIsBilingual()
    {
        string manifest = DiagnosticExport.BuildManifest();
        StringAssert.Contains(manifest, "diagnostics bundle");
        StringAssert.Contains(manifest, "诊断包");
        StringAssert.Contains(manifest, "Removed before export");
        StringAssert.Contains(manifest, "导出前已移除");
        StringAssert.Contains(manifest, "preferences-redacted.json");
    }

    // 100% / 150% / 200% layout regression: every pure layout decision
    // is exercised at the three scales with scaled inputs, asserting
    // non-overlap, order and on-screen bounds instead of exact pixels.
    private static readonly double[] Scales = { 1.0, 1.5, 2.0 };

    private static int S(double scale, int logical) =>
        (int)System.Math.Round(logical * scale);

    [TestMethod]
    public void PairingStepsReplaceGuideAndNeverOverlapKeyRowAtAnyScale()
    {
        foreach (double scale in Scales)
        {
            int keyRowBottom = S(scale, 44);
            int gap = S(scale, UiTokens.Space4);
            int clearance = S(scale, 6);

            // First run: steps measured wrapped (3 lines at 100%,
            // taller when scaled) replace the guide entirely.
            int stepsHeight = S(scale, 51);
            var steps = FrmMatrix.PairingTextLayoutFor(
                keyRowBottom, stepsHeight, S(scale, 17), gap, clearance);
            Assert.IsFalse(steps.ShowGuide, $"scale {scale}");
            Assert.AreEqual(keyRowBottom + gap, steps.TextTop, $"scale {scale}");
            Assert.AreEqual(stepsHeight, steps.TextHeight, $"scale {scale}");
            Assert.AreEqual(
                steps.TextTop + stepsHeight + clearance,
                steps.RequiredGroupHeight, $"scale {scale}");

            // Later runs: the guide shows, wrapped to its measured
            // height (2 lines when narrow/large), below the key row.
            int guideHeight = S(scale, 34);
            var guide = FrmMatrix.PairingTextLayoutFor(
                keyRowBottom, null, guideHeight, gap, clearance);
            Assert.IsTrue(guide.ShowGuide, $"scale {scale}");
            Assert.IsTrue(guide.TextTop > keyRowBottom, $"scale {scale}");
            Assert.AreEqual(
                guide.TextTop + guideHeight + clearance,
                guide.RequiredGroupHeight, $"scale {scale}");
        }
    }

    [TestMethod]
    public void KeyRowChainNeverOverlapsAtAnyScale()
    {
        foreach (double scale in Scales)
        {
            int inset = S(scale, UiTokens.Space8);
            int gap = S(scale, UiTokens.Space8);
            int label = S(scale, 76);
            int copy = FrmMatrix.KeyRowButtonWidth(S(scale, 52), S(scale, 24), S(scale, 74));
            int show = S(scale, 82);
            int newKey = FrmMatrix.KeyRowButtonWidth(S(scale, 48), S(scale, 24), S(scale, 84));
            int minText = S(scale, 140);
            // Group client width scales with DPI; required width must
            // fit it at every scale with the key box at/above minimum.
            int clientWidth = S(scale, 556);
            var row = FrmMatrix.KeyRowLayout(
                clientWidth, inset, gap, label, copy, show, newKey, minText);

            Assert.IsTrue(row.RequiredWidth <= clientWidth,
                $"scale {scale}: required {row.RequiredWidth} > {clientWidth}");
            Assert.IsTrue(row.TextBoxWidth >= minText, $"scale {scale}");
            // Strict left-to-right chain with one gap between neighbours.
            Assert.AreEqual(row.LabelLeft + label + gap, row.TextBoxLeft, $"scale {scale}");
            Assert.AreEqual(row.TextBoxLeft + row.TextBoxWidth + gap, row.CopyLeft, $"scale {scale}");
            Assert.AreEqual(row.CopyLeft + copy + gap, row.ShowLeft, $"scale {scale}");
            Assert.AreEqual(row.ShowLeft + show + gap, row.NewKeyLeft, $"scale {scale}");
            Assert.AreEqual(clientWidth - inset, row.NewKeyLeft + newKey, $"scale {scale}");
        }
    }

    [TestMethod]
    public void SettingsClampKeepsFooterOnScreenAtAnyScale()
    {
        var work = new Rectangle(0, 0, 1366, 728); // small laptop, taskbar
        foreach (double scale in Scales)
        {
            // Designer size plus language bar and footer, scaled; at
            // 200% this is far taller than the working area.
            var desired = new Rectangle(
                -40, -20, S(scale, 571), S(scale, 461));
            var clamped = FrmMatrix.ClampBoundsToWorkingArea(desired, work);
            Assert.IsTrue(work.Contains(clamped),
                $"scale {scale}: {clamped} escapes {work}");
            Assert.IsTrue(clamped.Width <= desired.Width, $"scale {scale}");
            Assert.IsTrue(clamped.Height <= desired.Height, $"scale {scale}");
            // Growth past the ceiling is capped, remainder scrolls.
            Assert.AreEqual(
                System.Math.Max(0, work.Height - clamped.Height),
                FrmMatrix.CappedGrowth(500, clamped.Height, work.Height),
                $"scale {scale}");
        }

        // A window that already fits is untouched.
        var fits = new Rectangle(100, 50, 571, 461);
        Assert.AreEqual(fits, FrmMatrix.ClampBoundsToWorkingArea(fits, work));
    }

    [TestMethod]
    public void PrimaryButtonAndTabHoverContrastAtLeastFourPointFive()
    {
        foreach (bool dark in new[] { false, true })
        {
            var palette = new TransferTheme(Dark: dark, Contrast: false);
            foreach (var back in new[]
                     { palette.PrimaryBack, palette.PrimaryHover, palette.PrimaryDown })
            {
                Assert.IsTrue(
                    TransferTheme.ContrastRatio(palette.PrimaryText, back) >= 4.5,
                    $"dark={dark} back={back} ratio=" +
                    TransferTheme.ContrastRatio(palette.PrimaryText, back));
            }

            Assert.IsTrue(
                TransferTheme.ContrastRatio(palette.TabHoverText, palette.TabHoverBack) >= 4.5,
                $"dark={dark} tab hover");
            Assert.IsTrue(
                TransferTheme.ContrastRatio(palette.Secondary, palette.Surface) >= 4.5,
                $"dark={dark} unselected tab");
        }
    }

    [TestMethod]
    public void TabMnemonicAndHoverHitTesting()
    {
        Assert.AreEqual(0, FrmMatrix.TabIndexForMnemonicKey(Keys.Alt | Keys.D1, 6));
        Assert.AreEqual(5, FrmMatrix.TabIndexForMnemonicKey(Keys.Alt | Keys.D6, 6));
        Assert.AreEqual(2, FrmMatrix.TabIndexForMnemonicKey(Keys.Alt | Keys.NumPad3, 6));
        // Out of range, no Alt, or extra modifiers: not a tab mnemonic.
        Assert.AreEqual(-1, FrmMatrix.TabIndexForMnemonicKey(Keys.Alt | Keys.D7, 6));
        Assert.AreEqual(-1, FrmMatrix.TabIndexForMnemonicKey(Keys.D1, 6));
        Assert.AreEqual(-1, FrmMatrix.TabIndexForMnemonicKey(
            Keys.Alt | Keys.Control | Keys.D1, 6));

        var rects = new[]
        {
            new Rectangle(0, 0, 100, 24), new Rectangle(100, 0, 100, 24),
            new Rectangle(200, 0, 100, 24),
        };
        Assert.AreEqual(1, FrmMatrix.TabHoverIndex(rects, new Point(150, 12)));
        Assert.AreEqual(-1, FrmMatrix.TabHoverIndex(rects, new Point(150, 40)));
    }

    [TestMethod]
    public void FirstLaunchStackAndButtonWrapAtAnyScale()
    {
        foreach (double scale in Scales)
        {
            // Wrapped label heights grow with scale; stacked tops must
            // stay strictly below the previous block at every scale.
            int[] heights = { S(scale, 34), S(scale, 17), S(scale, 51), S(scale, 34) };
            int[] gaps = { S(scale, 12), S(scale, 6), S(scale, 16), S(scale, 14) };
            int[] tops = FirstLaunchForm.StackTops(S(scale, 22), heights, gaps);
            for (int i = 1; i < tops.Length; i++)
            {
                Assert.AreEqual(
                    tops[i - 1] + heights[i - 1] + gaps[i - 1], tops[i],
                    $"scale {scale} block {i}");
            }

            int contentWidth = S(scale, 580);
            Assert.IsFalse(FirstLaunchForm.ButtonRowWraps(
                contentWidth, S(scale, 92), S(scale, 180), S(scale, 175), S(scale, 12)),
                $"scale {scale}: design row fits");
            // Large-text captions in a clamped (unscaled) width wrap.
            Assert.IsTrue(FirstLaunchForm.ButtonRowWraps(
                580, S(scale, 92) + (scale > 1 ? 60 : 0),
                S(scale, 180), S(scale, 175), S(scale, 12)) || scale == 1.0,
                $"scale {scale}: oversized row wraps");
        }
    }
}
