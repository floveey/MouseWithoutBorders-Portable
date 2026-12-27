// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.

using System.Drawing;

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

        // At 200% the tab strip nearly reaches the right margin: the
        // button narrows so its left edge clears the last tab instead
        // of touching it, while keeping the caption readable.
        var capped = FrmMatrix.FileTransfersButtonBounds(
            clientWidth: 1028, bar, selectorRight: 292, selectorHeight: 40,
            textSize: new Size(152, 29), gap: UiTokens.PageMargin, minLeft: 831);
        Assert.IsTrue(capped.Left >= 831, capped.ToString());
        Assert.AreEqual(1028 - UiTokens.PageMargin, capped.Right);
        Assert.IsTrue(capped.Width >= 152 + 4, capped.ToString());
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
}
