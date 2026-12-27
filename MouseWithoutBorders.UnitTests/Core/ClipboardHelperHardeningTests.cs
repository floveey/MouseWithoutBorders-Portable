// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders.UnitTests.Core;

[TestClass]
public sealed class ClipboardHelperHardeningTests
{
    [TestMethod]
    public void HelperWindowMustBelongToLaunchedChild()
    {
        Assert.IsTrue(PortableClipboardProcess.IsHelperWindow(42, 42, Helper.HELPER_FORM_TEXT));
        // Same caption from another instance or a squatter is not our helper.
        Assert.IsFalse(PortableClipboardProcess.IsHelperWindow(43, 42, Helper.HELPER_FORM_TEXT));
        Assert.IsFalse(PortableClipboardProcess.IsHelperWindow(42, 42, "Mouse without Borders Helper "));
        Assert.IsFalse(PortableClipboardProcess.IsHelperWindow(42, 42, null));
        Assert.IsFalse(PortableClipboardProcess.IsHelperWindow(0, 0, Helper.HELPER_FORM_TEXT));
    }

    [TestMethod]
    public void ReusedPidIsNotTheSameProcessInstance()
    {
        long start = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc).Ticks;
        Assert.IsTrue(PortableClipboardProcess.IsSameProcessInstance(start, start));
        Assert.IsTrue(PortableClipboardProcess.IsSameProcessInstance(start, start + 500_000));
        Assert.IsFalse(PortableClipboardProcess.IsSameProcessInstance(start, start + TimeSpan.TicksPerSecond));
        Assert.IsFalse(PortableClipboardProcess.IsSameProcessInstance(0, start));
        Assert.IsFalse(PortableClipboardProcess.IsSameProcessInstance(start, 0));
    }

    [TestMethod]
    public void ClipboardPipeNameIsSessionScoped()
    {
        Assert.AreEqual("MouseWithoutBorders/session-1/ClipboardHelper", IpcHelper.PipeName(1));
        Assert.AreNotEqual(IpcHelper.PipeName(1), IpcHelper.PipeName(2));
    }

    [TestMethod]
    public void PipeClientSidMustBeOwnOrInteractiveUser()
    {
        const string own = "S-1-5-18";
        const string interactive = "S-1-5-21-1000";
        Assert.IsTrue(IpcChannel<object>.IsAllowedClientSid(interactive, own, interactive));
        Assert.IsTrue(IpcChannel<object>.IsAllowedClientSid(own, own, interactive));
        Assert.IsTrue(IpcChannel<object>.IsAllowedClientSid(interactive.ToLowerInvariant(), own, interactive));
        Assert.IsFalse(IpcChannel<object>.IsAllowedClientSid("S-1-5-21-2000", own, interactive));
        Assert.IsFalse(IpcChannel<object>.IsAllowedClientSid(null, own, interactive));
        Assert.IsFalse(IpcChannel<object>.IsAllowedClientSid(interactive, own, null));
    }

    [TestMethod]
    public void RepeatedTimerExceptionIsReportedOncePerCooldown()
    {
        string signature = "test|" + Guid.NewGuid().ToString("N");
        Assert.IsTrue(PortableApplication.ShouldReportException(signature, 1_000_000));
        Assert.IsFalse(PortableApplication.ShouldReportException(signature, 1_001_000));
        Assert.IsFalse(PortableApplication.ShouldReportException(
            signature, 1_000_000 + PortableApplication.ExceptionReportCooldownMilliseconds - 1));
        Assert.IsTrue(PortableApplication.ShouldReportException(
            signature, 1_000_000 + PortableApplication.ExceptionReportCooldownMilliseconds));
        // A different exception is not suppressed by the first one's cooldown.
        Assert.IsTrue(PortableApplication.ShouldReportException(signature + "|other", 1_001_000));
    }

    [TestMethod]
    public void ParentWatchdogRejectsReusedParentPid()
    {
        long start = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc).Ticks;
        Assert.IsTrue(FormHelper.IsParentInstanceAlive(42, start, 42, start));
        Assert.IsFalse(FormHelper.IsParentInstanceAlive(42, start, 42, start + TimeSpan.TicksPerMinute));
        Assert.IsFalse(FormHelper.IsParentInstanceAlive(42, start, 43, start));
        // Unreadable start time (SYSTEM parent) falls back to PID existence.
        Assert.IsTrue(FormHelper.IsParentInstanceAlive(42, 0, 42, 0));
        Assert.IsFalse(FormHelper.IsParentInstanceAlive(0, 0, 0, 0));
    }

    [TestMethod]
    public void DefaultReceiveFolderPrefersInteractiveDesktopOverSystemProfile()
    {
        const string userDesktop = @"C:\Users\alice\Desktop";
        const string systemDesktop = @"C:\Windows\system32\config\systemprofile\Desktop";
        Assert.AreEqual(userDesktop,
            TransferReceivePreferences.ChooseDesktopDirectory(userDesktop, systemDesktop));
        Assert.AreEqual(systemDesktop,
            TransferReceivePreferences.ChooseDesktopDirectory(null, systemDesktop));
        Assert.AreEqual(userDesktop,
            TransferReceivePreferences.ChooseDesktopDirectory(systemDesktop, userDesktop));
        Assert.IsTrue(TransferReceivePreferences.IsSystemProfilePath(systemDesktop));
        Assert.IsFalse(TransferReceivePreferences.IsSystemProfilePath(userDesktop));
    }
}
