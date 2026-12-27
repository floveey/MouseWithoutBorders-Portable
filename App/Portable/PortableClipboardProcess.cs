// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.
#if PORTABLE_SINGLE_FILE
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using MouseWithoutBorders.Class;

namespace MouseWithoutBorders.Core;

// The desktop timer owns launch and shutdown. Other threads may send messages
// to the child, but never wait under the process lock for a window to respond.
internal static class PortableClipboardProcess
{
    private static readonly object Sync = new();
    private static Process child;
    private static long childStartTicks;
    private static IntPtr job;
    private static long nextLaunch;
    private static long started;
    private static int failures;

    internal static ProcessStartInfo StartInfo(string executable) =>
        new(executable, PortableApplication.ClipboardHelperArgument)
        {
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
        };

    internal static int RetrySeconds(int attempts) => 1 << Math.Clamp(attempts - 1, 0, 5);

    // A live helper whose pipe never connected, or disconnected and stayed
    // disconnected, cannot sync the clipboard. Give a fresh helper time to
    // start and connect (its connect timeout alone is 10s), and a dropped
    // pipe a shorter window to reconnect on its own, then restart it
    // instead of leaving sync silently dead for the session.
    internal const long PipeConnectGraceMilliseconds = 20000;
    internal const long PipeReconnectGraceMilliseconds = 10000;

    // The helper heartbeats from its UI thread every few seconds; a
    // connected pipe whose heartbeat is older than this is a hung helper,
    // not a healthy one.
    internal const long PipeHeartbeatTimeoutMilliseconds = 20000;

    internal static bool IsPipeStale(
        bool childAlive,
        long childStartedTick,
        bool pipeConnected,
        long pipeDisconnectedTick,
        long nowTick) =>
        // No heartbeat information: treat it as fresh so this overload
        // keeps its original connected/disconnected semantics.
        IsPipeStale(
            childAlive, childStartedTick, pipeConnected,
            pipeDisconnectedTick, pipeHeartbeatTick: nowTick, nowTick);

    internal static bool IsPipeStale(
        bool childAlive,
        long childStartedTick,
        bool pipeConnected,
        long pipeDisconnectedTick,
        long pipeHeartbeatTick,
        long nowTick)
    {
        if (!childAlive)
        {
            return false;
        }

        if (pipeConnected)
        {
            // Only a heartbeat stamped by this child counts. One left over
            // from a previous child (before this launch) must not make the
            // new child look hung; without a heartbeat from this child yet,
            // the connect grace from launch applies.
            if (pipeHeartbeatTick > 0 && pipeHeartbeatTick >= childStartedTick)
            {
                return nowTick - pipeHeartbeatTick >= PipeHeartbeatTimeoutMilliseconds;
            }

            return childStartedTick > 0
                && nowTick - childStartedTick >= PipeConnectGraceMilliseconds;
        }

        // The reconnect grace only applies to a disconnect that happened
        // during this child's lifetime. A disconnect tick from before this
        // child was launched (the previous helper's death) must not kill
        // the fresh child immediately -- that was a restart loop: kill at
        // T+10s, relaunch, instantly stale again from the same old tick.
        if (pipeDisconnectedTick > 0 && pipeDisconnectedTick >= childStartedTick)
        {
            return nowTick - pipeDisconnectedTick >= PipeReconnectGraceMilliseconds;
        }

        return childStartedTick > 0
            && nowTick - childStartedTick >= PipeConnectGraceMilliseconds;
    }

    private static bool PipeStaleLocked(long now) =>
        child != null && !child.HasExited && IsPipeStale(
            childAlive: true,
            childStartedTick: started,
            pipeConnected: IpcHelper.PipeConnected,
            pipeDisconnectedTick: IpcHelper.PipeDisconnectedTick,
            pipeHeartbeatTick: IpcHelper.PipeHeartbeatTick,
            nowTick: now);

    // The stale-helper balloon is throttled: restarts already back off,
    // and a helper that keeps dying must not pop a balloon every cycle.
    internal const long StaleTooltipThrottleMilliseconds = 5 * 60_000;
    private static long lastStaleTooltipTick;

    internal static bool ShouldShowStaleTooltip(long nowTick, long lastShownTick) =>
        lastShownTick == 0
        || nowTick - lastShownTick >= StaleTooltipThrottleMilliseconds;

    internal static bool NeedsLaunch
    {
        get
        {
            lock (Sync)
            {
                long now = Environment.TickCount64;
                return ((child == null || child.HasExited) || PipeStaleLocked(now))
                    && now >= nextLaunch;
            }
        }
    }

    internal static bool StartIfNeeded()
    {
        lock (Sync)
        {
            long now = Environment.TickCount64;
            if (child != null && !child.HasExited && PipeStaleLocked(now))
            {
                // Alive but unreachable over the pipe: terminate and let
                // the backoff below schedule a fresh helper. Verify the
                // PID still belongs to the child we launched first.
                Logger.Log("Clipboard helper is running but its pipe is disconnected or its heartbeat is stale; restarting it.");
                if (ShouldShowStaleTooltip(now, lastStaleTooltipTick))
                {
                    lastStaleTooltipTick = now;
                    Common.ShowToolTip(
                        UiLanguage.Text("Clipboard sharing could not start. Mouse Without Borders will retry."),
                        5000, System.Windows.Forms.ToolTipIcon.Error);
                }
                long expectedStartTicks = childStartTicks;
                long actualStartTicks = TryGetStartTicks(child);
                if (expectedStartTicks <= 0 || actualStartTicks <= 0
                    || IsSameProcessInstance(expectedStartTicks, actualStartTicks))
                {
                    try { child.Kill(); }
                    catch (Exception e) when (e is InvalidOperationException
                        or System.ComponentModel.Win32Exception)
                    {
                        Logger.Log("Stale clipboard helper could not be terminated: " + e.Message);
                    }
                }
                else
                {
                    Logger.Log("Clipboard helper PID was reused; not terminating the unrelated process.");
                }

                child.Dispose();
                child = null;
                childStartTicks = 0;
                if (now - started >= 30000) failures = 0;
                nextLaunch = now + RetrySeconds(++failures) * 1000;
                return false;
            }

            if (child != null)
            {
                if (!child.HasExited) return false;
                child.Dispose();
                child = null;
                childStartTicks = 0;
                if (now - started >= 30000) failures = 0;
                nextLaunch = now + RetrySeconds(++failures) * 1000;
                Logger.Log("Clipboard helper exited. Retrying shortly.");
            }

            if (now < nextLaunch) return false;

            // Clear the previous child's pipe-health stamps before the new
            // child exists, so an old disconnect/heartbeat tick cannot be
            // attributed to it (see IsPipeStale).
            IpcHelper.ResetPipeHealthForNewChild();
            try
            {
                if (Common.RunWithNoAdminRight)
                {
                    // Keep the process returned by CreateProcess. A later PID lookup
                    // could refer to an unrelated application after an unexpected exit.
                    child = Process.Start(StartInfo(PortableApplication.CurrentExecutablePath))
                        ?? throw new InvalidOperationException("The clipboard helper could not start.");
                }
                else
                {
                    // Service mode: this instance runs as SYSTEM, but the clipboard
                    // belongs to the interactive user. Launch the helper with the
                    // logged-on user's token on the default desktop instead of
                    // inheriting SYSTEM.
                    if (!Launch.TryCreateProcessInInputDesktopSession(
                        "\"" + PortableApplication.CurrentExecutablePath + "\"",
                        PortableApplication.ClipboardHelperArgument, "default", 0,
                        out int pid, out long expectedStartTicks) || pid <= 0)
                    {
                        throw new InvalidOperationException("The clipboard helper could not start as the logged-on user.");
                    }

                    child = Process.GetProcessById(pid);
                    long actualStartTicks = TryGetStartTicks(child);
                    if (expectedStartTicks > 0 && actualStartTicks > 0
                        && !IsSameProcessInstance(expectedStartTicks, actualStartTicks))
                    {
                        // The helper exited instantly and its PID was already
                        // reused. Never adopt (or later kill) that process.
                        child.Dispose();
                        child = null;
                        throw new InvalidOperationException("The clipboard helper exited before it could be verified.");
                    }

                    childStartTicks = expectedStartTicks > 0 ? expectedStartTicks : actualStartTicks;
                }
                if (childStartTicks == 0) childStartTicks = TryGetStartTicks(child);
                AssignToJob(child);
                started = now;
                return true;
            }
            catch
            {
                nextLaunch = now + RetrySeconds(++failures) * 1000;
                throw;
            }
        }
    }

    // A window belongs to our helper only when its owning process is the exact
    // child we launched and its caption matches. FindWindow by caption alone
    // can return another instance's (or a squatter's) window first.
    internal static bool IsHelperWindow(uint ownerProcessId, int childProcessId, string title) =>
        childProcessId > 0 && ownerProcessId == (uint)childProcessId
        && string.Equals(title, Helper.HELPER_FORM_TEXT, StringComparison.Ordinal);

    // Process start times come from the same creation timestamp, so an exact
    // match is expected; allow a small tolerance for clock rounding only. A
    // reused PID starts seconds or more later and is rejected.
    internal static bool IsSameProcessInstance(long expectedStartTicks, long actualStartTicks) =>
        expectedStartTicks > 0 && actualStartTicks > 0
        && Math.Abs(expectedStartTicks - actualStartTicks) <= 1_000_000;

    private static long TryGetStartTicks(Process process)
    {
        try { return process.StartTime.ToUniversalTime().Ticks; }
        catch (Exception e) when (e is InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException) { return 0; }
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lparam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lparam);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);

    internal static IntPtr Window
    {
        get
        {
            lock (Sync)
            {
                if (child == null || child.HasExited) return IntPtr.Zero;
                int childId = child.Id;
                IntPtr found = IntPtr.Zero;
                var title = new StringBuilder(256);
                EnumWindows((hwnd, lparam) =>
                {
                    _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint owner);
                    if (owner != (uint)childId) return true;
                    title.Clear();
                    _ = GetWindowText(hwnd, title, title.Capacity);
                    if (!IsHelperWindow(owner, childId, title.ToString())) return true;
                    found = hwnd;
                    return false;
                }, IntPtr.Zero);
                return found != IntPtr.Zero && !child.HasExited ? found : IntPtr.Zero;
            }
        }
    }

    // Kill-on-job-close: if this process exits for any reason (watchdog
    // Environment.Exit, crash, service stop) the job handle closes and Windows
    // terminates the helper instead of leaving an orphan holding the clipboard.
    // The helper also polls its parent as a fallback if assignment fails.
    private static void AssignToJob(Process process)
    {
        try
        {
            if (job == IntPtr.Zero)
            {
                IntPtr created = CreateJobObject(IntPtr.Zero, null);
                if (created == IntPtr.Zero)
                {
                    Logger.Log("Clipboard helper job object could not be created: "
                        + Marshal.GetLastWin32Error());
                    return;
                }

                var limits = new JobObjectExtendedLimitInformation
                {
                    BasicLimitInformation = new JobObjectBasicLimitInformation
                    {
                        LimitFlags = JobObjectLimitKillOnJobClose,
                    },
                };
                if (!SetInformationJobObject(created, JobObjectExtendedLimitInformationClass,
                    ref limits, (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
                {
                    Logger.Log("Clipboard helper job limits could not be set: "
                        + Marshal.GetLastWin32Error());
                    _ = CloseHandle(created);
                    return;
                }

                job = created;
            }

            if (!AssignProcessToJobObject(job, process.Handle))
            {
                Logger.Log("Clipboard helper could not be assigned to the job object: "
                    + Marshal.GetLastWin32Error());
            }
        }
        catch (Exception e) when (e is InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            Logger.Log("Clipboard helper job assignment failed: " + e.Message);
        }
    }

    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        internal long PerProcessUserTimeLimit;
        internal long PerJobUserTimeLimit;
        internal uint LimitFlags;
        internal UIntPtr MinimumWorkingSetSize;
        internal UIntPtr MaximumWorkingSetSize;
        internal uint ActiveProcessLimit;
        internal UIntPtr Affinity;
        internal uint PriorityClass;
        internal uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        internal ulong ReadOperationCount;
        internal ulong WriteOperationCount;
        internal ulong OtherOperationCount;
        internal ulong ReadTransferCount;
        internal ulong WriteTransferCount;
        internal ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        internal JobObjectBasicLimitInformation BasicLimitInformation;
        internal IoCounters IoInfo;
        internal UIntPtr ProcessMemoryLimit;
        internal UIntPtr JobMemoryLimit;
        internal UIntPtr PeakProcessMemoryUsed;
        internal UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr securityAttributes, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass,
        ref JobObjectExtendedLimitInformation info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", ExactSpelling = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, int message, IntPtr wparam, IntPtr lparam,
        uint flags, uint timeoutMilliseconds, out IntPtr result);

    internal static int Send(int message, IntPtr wparam, IntPtr lparam, bool wait)
    {
        var hwnd = Window;
        if (hwnd == IntPtr.Zero) return -1;
        if (!wait) return NativeMethods.PostMessage(hwnd, message, wparam, lparam) ? 1 : 0;
        return SendBounded(hwnd, message, wparam, lparam);
    }

    internal static int SendBounded(IntPtr hwnd, int message, IntPtr wparam, IntPtr lparam)
    {
        const uint abortIfHung = 0x0002, errorOnExit = 0x0020;
        return SendMessageTimeout(hwnd, message, wparam, lparam, abortIfHung | errorOnExit, 250, out var result) == IntPtr.Zero
            ? -1 : unchecked((int)result.ToInt64());
    }

    internal static void Stop()
    {
        lock (Sync)
        {
            using var process = child;
            if (process == null) return;
            var hwnd = Window;
            long expectedStartTicks = childStartTicks;
            child = null;
            childStartTicks = 0;
            nextLaunch = 0;
            failures = 0;
            if (process.HasExited) return;
            if (hwnd != IntPtr.Zero) NativeMethods.PostMessage(hwnd, SharedConst.QUIT_CMD, IntPtr.Zero, IntPtr.Zero);
            if (!process.WaitForExit(1500))
            {
                long actualStartTicks = TryGetStartTicks(process);
                if (expectedStartTicks > 0 && actualStartTicks > 0
                    && !IsSameProcessInstance(expectedStartTicks, actualStartTicks))
                {
                    Logger.Log("Clipboard helper PID was reused; not terminating the unrelated process.");
                    return;
                }

                try
                {
                    process.Kill();
                    process.WaitForExit(500);
                }
                catch (Exception e) when (e is InvalidOperationException
                    or System.ComponentModel.Win32Exception)
                {
                    // The helper exited on its own between the timeout and
                    // Kill (InvalidOperationException), or the OS refused to
                    // terminate it (Win32Exception, e.g. it runs as another
                    // user). Shutdown must not fail either way.
                    Logger.Log("Clipboard helper could not be terminated: " + e.Message);
                }
            }
        }
    }

    // Never-throwing exit-path entry point. The service-child watchdog in
    // Program.cs (and any other Environment.Exit path) must call this first;
    // the job object above is the backstop when it does not.
    internal static void StopForProcessExit()
    {
        try { Stop(); }
        catch (Exception e)
        {
            try { Logger.Log("Clipboard helper shutdown failed: " + e.Message); }
            catch { /* The process is exiting; nothing else can be done. */ }
        }
    }

    internal static string Resources()
    {
        lock (Sync)
        {
            if (child == null || child.HasExited) return "Clipboard helper unavailable";
            try
            {
                child.Refresh();
                long heartbeat = IpcHelper.PipeHeartbeatTick;
                string heartbeatAge = heartbeat > 0
                    ? $", heartbeat {Math.Max(0, Environment.TickCount64 - heartbeat) / 1000}s ago"
                    : string.Empty;
                return $"Clipboard helper: {child.PrivateMemorySize64 / 1024 / 1024:N0} MB private, {child.HandleCount} handles, CPU {child.TotalProcessorTime}, pipe {(IpcHelper.PipeConnected ? "connected" : "disconnected")}{heartbeatAge}";
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return "Clipboard helper statistics unavailable";
            }
        }
    }
}
#endif
