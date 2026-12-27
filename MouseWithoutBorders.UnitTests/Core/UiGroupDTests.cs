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
