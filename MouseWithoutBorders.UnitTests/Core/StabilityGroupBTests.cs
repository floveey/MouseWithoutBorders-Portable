// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MouseWithoutBorders.Core;
using Clipboard = MouseWithoutBorders.Core.Clipboard;

namespace MouseWithoutBorders.UnitTests.Core;

[TestClass]
[DoNotParallelize]
public sealed class StabilityGroupBTests
{
    // S2: inline clipboard receive bounds.
    [TestMethod]
    public void InlineReceiveTimeoutUsesIdleBoundWithinTotalBudget()
    {
        long deadline = 1_000_000 + Clipboard.InlineClipboardTotalTimeoutMilliseconds;
        Assert.AreEqual(
            Clipboard.InlineClipboardIdleTimeoutMilliseconds,
            Clipboard.InlineReceiveTimeoutMilliseconds(deadline, 1_000_000));
        // Near the deadline only the remaining budget is left.
        Assert.AreEqual(250, Clipboard.InlineReceiveTimeoutMilliseconds(deadline, deadline - 250));
        // Exhausted budget must not arm a blocking read at all.
        Assert.IsTrue(Clipboard.InlineReceiveTimeoutMilliseconds(deadline, deadline) <= 0);
        Assert.IsTrue(Clipboard.InlineReceiveTimeoutMilliseconds(deadline, deadline + 1) <= 0);
    }

    [TestMethod]
    public void InlineClipboardSizeIsCappedAtInstantSendLimit()
    {
        Assert.IsFalse(Clipboard.InlineClipboardTooLarge(Clipboard.MaxInlineClipboardBytes));
        Assert.IsTrue(Clipboard.InlineClipboardTooLarge(Clipboard.MaxInlineClipboardBytes + 1));
    }

    // S3: fatal vs recoverable, and the global dialog gate.
    [TestMethod]
    public void CorruptionExceptionsExitOrdinaryOnesContinue()
    {
        Assert.AreEqual(
            PortableApplication.ExceptionDisposition.Exit,
            PortableApplication.DispositionFor(new OutOfMemoryException()));
        Assert.AreEqual(
            PortableApplication.ExceptionDisposition.Exit,
            PortableApplication.DispositionFor(
                new InvalidOperationException("wrap", new BadImageFormatException())));
        Assert.AreEqual(
            PortableApplication.ExceptionDisposition.Exit,
            PortableApplication.DispositionFor(
                new AggregateException(new Exception("x"), new TypeLoadException())));
        Assert.AreEqual(
            PortableApplication.ExceptionDisposition.Continue,
            PortableApplication.DispositionFor(new InvalidOperationException("timer tick")));
        Assert.AreEqual(
            PortableApplication.ExceptionDisposition.Continue,
            PortableApplication.DispositionFor(new IOException("pipe closed")));
        Assert.AreEqual(
            PortableApplication.ExceptionDisposition.Continue,
            PortableApplication.DispositionFor(null));
    }

    [TestMethod]
    public void ExceptionDialogsShareAGlobalCooldownAndCap()
    {
        PortableApplication.ResetExceptionReportStateForTests();
        long start = 50_000_000;
        Assert.IsTrue(PortableApplication.ShouldShowExceptionDialog(start));
        // A different signature a second later still cannot stack a dialog.
        Assert.IsFalse(PortableApplication.ShouldShowExceptionDialog(start + 1000));
        long cooldown = PortableApplication.ExceptionReportCooldownMilliseconds;
        Assert.IsTrue(PortableApplication.ShouldShowExceptionDialog(start + cooldown));
        Assert.IsTrue(PortableApplication.ShouldShowExceptionDialog(start + (2 * cooldown)));
        // Cap reached for the window even after another cooldown.
        Assert.IsFalse(PortableApplication.ShouldShowExceptionDialog(start + (3 * cooldown)));
        // After the window slides past, dialogs are allowed again.
        Assert.IsTrue(PortableApplication.ShouldShowExceptionDialog(
            start + PortableApplication.ExceptionDialogWindowMilliseconds + (3 * cooldown)));
        PortableApplication.ResetExceptionReportStateForTests();
    }

    [TestMethod]
    public void BackgroundGuardSwallowsOrdinaryFaults()
    {
        bool ran = false;
        PortableApplication.Guard("test", () => ran = true);
        Assert.IsTrue(ran);
        // Must not throw back into a hook/input thread.
        PortableApplication.Guard("test", () => throw new InvalidOperationException("boom"));
        Assert.IsTrue(PortableApplication.ReportBackgroundException(
            "test", new InvalidOperationException("boom")));
    }

    // S4: single-instance decision helpers and restart arguments.
    [TestMethod]
    public void ServiceHandoverPollProbesButDesktopInstancesClaim()
    {
        Assert.IsTrue(MachineStuff.IsProbeOnlyInstanceCheck(sendMessage: false, hasDesktopArgument: false));
        Assert.IsFalse(MachineStuff.IsProbeOnlyInstanceCheck(sendMessage: false, hasDesktopArgument: true));
        Assert.IsFalse(MachineStuff.IsProbeOnlyInstanceCheck(sendMessage: true, hasDesktopArgument: false));
        Assert.IsFalse(MachineStuff.IsProbeOnlyInstanceCheck(sendMessage: true, hasDesktopArgument: true));

        Assert.IsTrue(MachineStuff.HasDesktopArgument(new[] { "MouseWithoutBorders.exe", "winlogon" }));
        Assert.IsFalse(MachineStuff.HasDesktopArgument(
            new[] { "MouseWithoutBorders.exe", "--prefs", @"C:\prefs.json" }));
        Assert.IsFalse(MachineStuff.HasDesktopArgument(new[] { "MouseWithoutBorders.exe" }));
    }

    [TestMethod]
    public void AuxiliaryInvocationsAreNotDesktopInstances()
    {
        Assert.IsTrue(MachineStuff.IsAuxiliaryInvocation(
            new[] { "MouseWithoutBorders.exe", "--mwb-clipboard-helper" }));
        Assert.IsTrue(MachineStuff.IsAuxiliaryInvocation(
            new[] { "MouseWithoutBorders.exe", "--service", "--prefs", @"C:\p.json" }));
        Assert.IsFalse(MachineStuff.IsAuxiliaryInvocation(
            new[] { "MouseWithoutBorders.exe", "default", "--prefs", @"C:\p.json" }));
        Assert.IsFalse(MachineStuff.IsAuxiliaryInvocation(new[] { "MouseWithoutBorders.exe" }));
    }

    [TestMethod]
    public void OneInstanceMutexNameIsDesktopAndSessionScoped()
    {
        string name = MachineStuff.OneInstanceMutexName("winlogon", 1);
        StringAssert.Contains(name, "winlogon");
        StringAssert.Contains(name, "-1-");
        Assert.AreNotEqual(name, MachineStuff.OneInstanceMutexName("Default", 1));
        Assert.AreNotEqual(name, MachineStuff.OneInstanceMutexName("winlogon", 2));
        StringAssert.Contains(MachineStuff.OneInstanceMutexName("", 1), "default");
    }

    [TestMethod]
    public void RestartArgumentsPreservePrefsOverride()
    {
        Assert.AreEqual(
            @"default --prefs ""C:\My Prefs\prefs.json""",
            PortableApplication.RestartArguments("default", @"C:\My Prefs\prefs.json"));
        Assert.AreEqual(
            @"--prefs C:\prefs.json",
            PortableApplication.RestartArguments("", @"C:\prefs.json"));
        Assert.AreEqual("winlogon", PortableApplication.RestartArguments("winlogon", null));
        Assert.AreEqual(string.Empty, PortableApplication.RestartArguments(null, null));
        // Trailing backslash before the closing quote must be doubled.
        Assert.AreEqual(
            @"""C:\My Prefs\\""",
            PortableApplication.QuoteArgument(@"C:\My Prefs\"));
    }

    [TestMethod]
    public void SocketMutexTimeoutIsNotRecordedAsOwnership()
    {
        Mutex previous = Common.SocketMutex;
        using var mutex = new Mutex(initiallyOwned: false);
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new System.Threading.Thread(() =>
        {
            mutex.WaitOne();
            held.Set();
            release.Wait();
            mutex.ReleaseMutex();
        });
        holder.Start();
        try
        {
            Assert.IsTrue(held.Wait(5000));
            Common.SocketMutex = mutex;
            Assert.IsFalse(Common.AcquireSocketMutex(100));
            Assert.IsFalse(Common.SocketMutexHeld);
            // Releasing after a timeout must be a harmless no-op.
            Common.ReleaseSocketMutex();
            Assert.IsFalse(Common.SocketMutexHeld);

            release.Set();
            Assert.IsTrue(holder.Join(5000));
            Assert.IsTrue(Common.AcquireSocketMutex(5000));
            Assert.IsTrue(Common.SocketMutexHeld);
            Common.ReleaseSocketMutex();
            Assert.IsFalse(Common.SocketMutexHeld);
        }
        finally
        {
            release.Set();
            Common.SocketMutex = previous;
        }
    }

    // S6: helper pipe health decision.
    [TestMethod]
    public void HelperPipeStalenessNeedsGracePeriods()
    {
        long started = 1_000_000;
        // Connected pipe is never stale.
        Assert.IsFalse(PortableClipboardProcess.IsPipeStale(
            true, started, pipeConnected: true, 0, started + 10_000_000));
        // Dead child is handled by the exit path, not the pipe check.
        Assert.IsFalse(PortableClipboardProcess.IsPipeStale(
            false, started, pipeConnected: false, 0, started + 10_000_000));
        // Never connected: grace from launch.
        Assert.IsFalse(PortableClipboardProcess.IsPipeStale(
            true, started, pipeConnected: false, 0,
            started + PortableClipboardProcess.PipeConnectGraceMilliseconds - 1));
        Assert.IsTrue(PortableClipboardProcess.IsPipeStale(
            true, started, pipeConnected: false, 0,
            started + PortableClipboardProcess.PipeConnectGraceMilliseconds));
        // Disconnected after connecting: shorter reconnect grace.
        long disconnected = started + 100_000;
        Assert.IsFalse(PortableClipboardProcess.IsPipeStale(
            true, started, pipeConnected: false, disconnected,
            disconnected + PortableClipboardProcess.PipeReconnectGraceMilliseconds - 1));
        Assert.IsTrue(PortableClipboardProcess.IsPipeStale(
            true, started, pipeConnected: false, disconnected,
            disconnected + PortableClipboardProcess.PipeReconnectGraceMilliseconds));
    }
}
