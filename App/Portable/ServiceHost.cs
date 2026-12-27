// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if PORTABLE_SINGLE_FILE

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

using Microsoft.Win32;
using PowerToys.GPOWrapper;

namespace MouseWithoutBorders.Core;

/// <summary>
/// Result of reading the UseService flag. <see cref="Unavailable"/> (missing file,
/// sharing violation, partially written or corrupt JSON) is deliberately distinct
/// from an explicit <see cref="Disabled"/>: a transient read failure must never be
/// mistaken for the user turning service mode off.
/// </summary>
internal enum UseServiceState
{
    Enabled,
    Disabled,
    Unavailable,
}

/// <summary>What the service monitor should do for a <see cref="UseServiceState"/>.</summary>
internal enum MonitorDecision
{
    LaunchInstances,
    WaitAndRetry,
    StopService,
}

/// <summary>
/// Steps an install rollback must take to undo a partially applied
/// install, decided purely from what the install had already changed
/// (see <c>ServiceHost.PlanInstallRollback</c>).
/// </summary>
[Flags]
internal enum InstallRollbackSteps
{
    None = 0,
    StopService = 1,
    DeleteService = 2,
    RestoreRegistration = 4,
    RestoreDacl = 8,
    RestoreRegistryMirror = 16,
    RestoreUseServiceFlag = 32,
    RevokePrefsGrant = 64,
    RestartService = 128,
}

/// <summary>
/// Whether an install moves the service to a different preferences
/// file than the prior registration used. <see cref="Unknown"/> (the
/// prior binary path does not parse as a service registration this
/// product wrote) is deliberately distinct from
/// <see cref="Changed"/>: rollback treats unknown as same, because
/// revoking the preferences grant or clearing the UseService flag on
/// a guess could break the prior service rollback is about to restart.
/// </summary>
internal enum PrefsPathChange
{
    Same,
    Changed,
    Unknown,
}

/// <summary>How a recorded child's identity can be verified for hung-child recovery.</summary>
internal enum HungChildIdentity
{
    /// <summary>Recorded start ticks can be checked against the PID's owner.</summary>
    VerifiedByStartTicks,

    /// <summary>
    /// Start ticks are unknown, but a retained handle (launcher or
    /// Process) still identifies the original process object.
    /// </summary>
    VerifiedByRetainedHandle,

    /// <summary>
    /// Neither ticks nor a retained handle: the PID's current owner
    /// cannot be proven to be our child, so hung recovery must not
    /// judge or terminate it (fail closed).
    /// </summary>
    Unverifiable,
}

/// <summary>Next termination route when a stronger one fails.</summary>
internal enum KillFallback
{
    None,
    ProcessHandle,
    ProcessId,
}

/// <summary>
/// The Windows service entry point and its elevated maintenance commands, hosted in the
/// same single-file executable as the application.
/// </summary>
/// <remarks>
/// <c>--service --prefs "&lt;path&gt;"</c> is what the service control manager starts
/// (LocalSystem, auto-start so the sign-in screen works after a cold boot). The service
/// stays resident as a small monitor: it launches this executable as SYSTEM on the
/// <c>winlogon</c> desktop of the active console session (sign-in / lock / UAC) and,
/// once a user is signed in, on the <c>default</c> desktop, then relaunches either
/// instance if it disappears (desktop switch, logoff/logon, crash). Both instances get
/// the same <c>--prefs</c> path, so they share the interactive copy's configuration and
/// security key. If the preferences say service mode is off, the service stops itself
/// instead of launching anything.
///
/// This differs from the upstream/PowerToys one-shot launcher service, which is demand
/// started by the already signed-in application and therefore cannot cover the first
/// sign-in after boot. The desktop-bridging mechanism itself (duplicate the winlogon
/// process token, <c>CreateProcessAsUser</c> with <c>winsta0\&lt;desktop&gt;</c>) is the
/// upstream one.
///
/// <c>--install-service</c> / <c>--uninstall-service</c> are the elevated maintenance
/// commands the settings UI runs through UAC; <c>--start-service</c>,
/// <c>--stop-service</c> and <c>--service-status</c> need no elevation.
/// </remarks>
internal static class ServiceHost
{
    private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    private const uint SERVICE_AUTO_START = 0x00000002;
    private const uint SERVICE_ERROR_NORMAL = 0x00000001;
    private const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;

    private const uint SERVICE_STOPPED = 0x00000001;
    private const uint SERVICE_START_PENDING = 0x00000002;
    private const uint SERVICE_STOP_PENDING = 0x00000003;
    private const uint SERVICE_RUNNING = 0x00000004;

    private const uint SERVICE_ACCEPT_STOP = 0x00000001;
    private const uint SERVICE_ACCEPT_SHUTDOWN = 0x00000004;
    private const uint SERVICE_ACCEPT_SESSIONCHANGE = 0x00000080;

    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const uint SERVICE_CONTROL_SHUTDOWN = 0x00000005;
    private const uint SERVICE_CONTROL_SESSIONCHANGE = 0x0000000E;

    private const uint SC_MANAGER_ALL_ACCESS = 0xF003F;
    private const uint SERVICE_ALL_ACCESS = 0xF01FF;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_QUERY_CONFIG = 0x0001;
    private const uint SERVICE_CHANGE_CONFIG = 0x0002;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_DELETE = 0x10000;
    private const uint WRITE_DAC = 0x00040000;
    private const uint READ_CONTROL = 0x00020000;

    private const uint DACL_SECURITY_INFORMATION = 0x00000004;
    private const uint SERVICE_CONFIG_DESCRIPTION = 1;
    private const uint SERVICE_CONFIG_FAILURE_ACTIONS = 2;
    private const uint SERVICE_CONFIG_FAILURE_ACTIONS_FLAG = 4;
    private const uint ErrorServiceSpecificError = 1066;

    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorServiceMarkedForDelete = 1072;
    private const int ErrorFailedServiceControllerConnect = 1063;
    private const int ErrorServiceAlreadyRunning = 1056;
    private const int ErrorServiceNotActive = 1062;

    private static string _prefsPath;
    private static IntPtr _statusHandle;

    // Desktop instances this monitor launched or adopted (PID -> identity, so a
    // recycled PID is never mistaken for our child). Terminated when the monitor
    // stops for any reason, so no SYSTEM instance outlives the service.
    private sealed class ChildInfo
    {
        public long StartTicks;
        public int SessionId = -1;
        public string Desktop;
        public DateTime LaunchedAtUtc;
        public DateTime UnresponsiveSinceUtc;
        public int UnresponsivePolls;

        // The fail-closed hung-recovery skip (unknown start ticks and
        // no retained handle) is logged once per record, not per poll.
        public bool HungRecoverySkipLogged;

        // Retained process handle, opened while the child was alive. It
        // keeps the process object (and its real ExitTime) queryable after
        // the child exits and even after its PID is recycled, so quota
        // refunds are judged on when the child actually exited, not on
        // when a later poll happened to notice. Disposed when the child is
        // pruned, recycled, terminated or the monitor stops.
        public Process Handle;

        // The PROCESS_INFORMATION.hProcess handle handed over by the
        // launcher for a child this monitor created (IntPtr.Zero for an
        // adopted child). This is the one identity that cannot be
        // confused with a recycled PID: a child that exits before it can
        // be re-opened by PID still has its creation/exit times and its
        // exited state readable through this handle, and termination
        // through it can only ever hit the process we launched. Owned
        // by this record; closed exactly once by DisposeChildHandles
        // when the child is pruned, replaced, terminated or the monitor
        // stops (closing it never terminates the child, so a spared
        // maintenance caller survives).
        public IntPtr NativeHandle;
    }

    private const uint WaitObject0 = 0x00000000;
    private const uint WaitTimeout = 0x00000102;

    // How long the SCM should wait for a stop before considering the service
    // hung. It must cover the whole stop path: waking the monitor (a winlogon
    // lookup in progress aborts immediately on StopEvent) plus terminating
    // the desktop instances (killed in parallel, ~3 s worst case). The
    // maintenance/TryStopService waits (40 s) outlast this hint.
    internal const uint StopWaitHintMilliseconds = 30_000;

    // Consecutive monitor poll failures (~5 s apart) after which the monitor
    // gives up and exits nonzero so the SCM failure actions restart it,
    // instead of limping forever with desktop instances it cannot manage.
    internal const int MaxConsecutiveMonitorFailures = 12;

    // Monitor watchdog: a poll that hangs (a stuck process/WTS/token call)
    // never increments the failure counter above, so the service would sit
    // RUNNING with uncovered desktops and the SCM would never restart it.
    // The monitor stamps a monotonic heartbeat every poll; if it goes stale
    // for this long while no stop is in progress, the watchdog exits the
    // service process nonzero so the SCM failure actions restart it (the
    // desktop instances are then adopted by the new monitor). The bound is
    // far above the slowest legitimate poll (a missing winlogon costs a
    // 30 s lookup per desktop) so a slow poll is never mistaken for a hang.
    internal const long MonitorHeartbeatTimeoutMilliseconds = 180_000;
    private static long _monitorHeartbeatTickMilliseconds;

    private static readonly Dictionary<int, ChildInfo> LaunchedChildren = new();
    private static readonly object LaunchedChildrenLock = new();
    private static readonly ManualResetEventSlim StopEvent = new(false);
    private static readonly ManualResetEventSlim CheckNowEvent = new(false);
    // Crash-loop quota: timestamps of launches that actually produced a
    // process, per desktop. A launch that never produced a process
    // (transient CreateProcess/winlogon failure) or that was skipped
    // because an established interactive copy already covers the desktop
    // (coexistence) never lands here, so neither can exhaust the quota.
    private static readonly Dictionary<string, List<DateTime>> LaunchAttempts = new(StringComparer.OrdinalIgnoreCase);

    // Last launch attempt per desktop (successful or not), for the minimum
    // spacing between attempts so a transient failure is not retried on
    // every 5-second poll.
    private static readonly Dictionary<string, DateTime> LastLaunchAttemptUtc = new(StringComparer.OrdinalIgnoreCase);

    // Consecutive launch failures / short-lived exits per desktop, driving
    // the relaunch backoff (see RelaunchBackoff). Reset by a child that
    // lived healthily; guarded by the LaunchAttempts lock.
    private static readonly Dictionary<string, int> LaunchFailureStreaks = new(StringComparer.OrdinalIgnoreCase);

    // Desktops currently covered by an established interactive copy, so the
    // coexistence is logged once per transition instead of every poll.
    private static readonly HashSet<string> CoexistenceLogged = new(StringComparer.OrdinalIgnoreCase);

    // Desktops where a retained, still-live child record is blocking a
    // relaunch (its termination was not confirmed); logged once per
    // transition, like CoexistenceLogged.
    private static readonly HashSet<string> RetainedLiveChildLogged = new(StringComparer.OrdinalIgnoreCase);

    // Custom desktops (screen-saver and similar) requested while the monitor
    // was already running; covered in addition to winlogon/default for the
    // rest of the monitor's lifetime.
    private static readonly HashSet<string> RequestedDesktops = new(StringComparer.OrdinalIgnoreCase);

    // The delegates must stay rooted for the lifetime of the dispatcher.
    private static ServiceMainDelegate _serviceMain;
    private static HandlerExDelegate _handler;

    internal static int Run(string[] args)
    {
        bool hasPrefs = ServiceMode.TryGetArgumentValue(args, ServiceMode.PrefsArgument, out string prefsPath);
        string windowsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string validatedPrefs = null;
        bool prefsValid = hasPrefs
            && ServiceMode.TryValidatePrefsPath(prefsPath, windowsDirectory, out validatedPrefs);

        if (ServiceMode.HasArgument(args, ServiceMode.InstallArgument))
        {
            // The elevated install registers this path with the service and grants
            // ACLs on its folder, so an unvalidated path must never reach it.
            if (!prefsValid)
            {
                _prefsPath = null;
                Log("Refusing to install the service: the --prefs path is missing or invalid.");
                return 1;
            }

            _prefsPath = validatedPrefs;
            ServiceMode.TryGetArgumentValue(args, ServiceMode.UserSidArgument, out string userSid);
            if (!string.IsNullOrEmpty(userSid) && !ServiceMode.IsValidUserSid(userSid))
            {
                // The settings window may itself be the SYSTEM
                // default-desktop instance, which can only name S-1-5-18.
                // That must not fail the repair/install: drop the value and
                // let Install resolve the interactive user (existing DACL
                // entry first, then the session user). The strict SID shape
                // check still applies to whatever is finally spliced into
                // the DACL/ACLs.
                Log("Ignoring the --user-sid value: it is not a valid user SID "
                    + "(SYSTEM settings window?); resolving the interactive user instead.");
                userSid = null;
            }

            ParseCallerIdentity(args, out int callerPid, out long callerStartTicks);
            return Install(_prefsPath, userSid, callerPid, callerStartTicks);
        }

        if (ServiceMode.HasArgument(args, ServiceMode.UninstallArgument))
        {
            // Removal must always be possible: an invalid --prefs only narrows the
            // orphan sweep to this executable instead of blocking the uninstall.
            _prefsPath = prefsValid ? validatedPrefs : null;
            ServiceMode.TryGetArgumentValue(args, ServiceMode.UserSidArgument, out string uninstallUserSid);
            ParseCallerIdentity(args, out int callerPid, out long callerStartTicks);
            return Uninstall(_prefsPath, uninstallUserSid, callerPid, callerStartTicks);
        }

        _prefsPath = ResolvePrefsPath(prefsValid ? validatedPrefs : null);

        if (ServiceMode.HasArgument(args, ServiceMode.StartArgument))
        {
            return ServiceMode.TryStartService() ? 0 : 1;
        }

        if (ServiceMode.HasArgument(args, ServiceMode.StopArgument))
        {
            return ServiceMode.TryStopService() ? 0 : 1;
        }

        if (ServiceMode.HasArgument(args, ServiceMode.StatusArgument))
        {
            return PrintStatus();
        }

        if (ServiceMode.HasArgument(args, ServiceMode.ServiceArgument))
        {
            return RunServiceDispatcher();
        }

        return 1;
    }

    private static void ParseCallerIdentity(string[] args, out int callerPid, out long callerStartTicks)
    {
        callerPid = 0;
        callerStartTicks = 0;
        if (ServiceMode.TryGetArgumentValue(args, ServiceMode.CallerPidArgument, out string pidText))
        {
            _ = int.TryParse(pidText, NumberStyles.None, CultureInfo.InvariantCulture, out callerPid);
        }

        if (ServiceMode.TryGetArgumentValue(args, ServiceMode.CallerStartTicksArgument, out string ticksText))
        {
            _ = long.TryParse(ticksText, NumberStyles.None, CultureInfo.InvariantCulture, out callerStartTicks);
        }
    }

    /// <summary>
    /// Validates the caller identity handed to an elevated maintenance command.
    /// The caller is only honoured (excluded from the orphan sweep) when it is a
    /// live process running this executable whose start time matches the ticks
    /// supplied, so a recycled or invented PID cannot shield an orphan. An
    /// invalid caller never blocks install/uninstall; it just loses the
    /// exclusion.
    /// </summary>
    private static int ValidateCallerProcessId(int callerPid, long callerStartTicks)
    {
        if (callerPid <= 0 || callerPid == Environment.ProcessId)
        {
            return 0;
        }

        try
        {
            using var caller = Process.GetProcessById(callerPid);
            if (caller.HasExited)
            {
                return 0;
            }

            if (callerStartTicks != 0
                && caller.StartTime.ToUniversalTime().Ticks != callerStartTicks)
            {
                Log($"Ignoring caller PID {callerPid}: start time does not match (recycled PID?).");
                return 0;
            }

            string commandLine = TryGetProcessCommandLine(callerPid);
            if (commandLine != null
                && ServiceMode.TryParseCommandLineArguments(commandLine, out var arguments)
                && !ServiceMode.PathsEqual(arguments[0], Environment.ProcessPath))
            {
                Log($"Ignoring caller PID {callerPid}: it is not this executable.");
                return 0;
            }

            return callerPid;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException
            or Win32Exception or NotSupportedException)
        {
            return 0;
        }
    }

    /// <summary>Ancestor PIDs of a process (parent, grandparent, ...), cycle-safe.</summary>
    internal static List<int> GetAncestorProcessIds(int processId)
    {
        var ancestors = new List<int>();
        var seen = new HashSet<int> { processId };
        int current = processId;
        for (int depth = 0; depth < 32; depth++)
        {
            int parent = GetParentProcessId(current);
            if (parent <= 0 || !seen.Add(parent))
            {
                break;
            }

            ancestors.Add(parent);
            current = parent;
        }

        return ancestors;
    }

    private static int GetParentProcessId(int processId)
    {
        IntPtr process = OpenProcess(0x0400 /* PROCESS_QUERY_INFORMATION */, false, (uint)processId);
        if (process == IntPtr.Zero)
        {
            return 0;
        }

        try
        {
            // PROCESS_BASIC_INFORMATION (class 0); InheritedFromUniqueProcessId
            // is the sixth pointer-sized field.
            int size = IntPtr.Size * 6;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (NtQueryInformationProcess(process, 0, buffer, size, out _) != 0)
                {
                    return 0;
                }

                long parent = Marshal.ReadIntPtr(buffer, IntPtr.Size * 5).ToInt64();
                return parent is > 0 and <= int.MaxValue ? (int)parent : 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    /// <summary>
    /// PIDs the orphan sweep must never terminate for this maintenance command:
    /// this process, the validated settings window that asked for it, and the
    /// ancestors of both (the settings window may itself be the SYSTEM
    /// default-desktop instance, which otherwise looks exactly like an orphan).
    /// </summary>
    private static HashSet<int> SweepExclusions(int callerPid, long callerStartTicks)
    {
        int validatedCaller = ValidateCallerProcessId(callerPid, callerStartTicks);
        var ancestors = GetAncestorProcessIds(Environment.ProcessId);
        if (validatedCaller > 0)
        {
            ancestors.AddRange(GetAncestorProcessIds(validatedCaller));
        }

        return ServiceMode.BuildSweepExclusionSet(
            Environment.ProcessId, validatedCaller, ancestors);
    }

    private static string ResolvePrefsPath(string prefsPath)
    {
        if (!string.IsNullOrWhiteSpace(prefsPath))
        {
            try
            {
                return Path.GetFullPath(prefsPath);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Fall through to the registry / executable folder.
            }
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ServiceMode.RegistryKeyPath, writable: false);
            if (key?.GetValue(ServiceMode.RegistryPrefsValue) is string registered
                && ServiceMode.TryValidatePrefsPath(
                    registered,
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    out string validated))
            {
                return validated;
            }
        }
        catch (Exception)
        {
            // Registry mirror is a fallback only.
        }

        return Path.Combine(AppContext.BaseDirectory, PortableApplication.SettingsFileName);
    }

    private static int PrintStatus()
    {
        var state = ServiceMode.Query(out string binaryPath, out bool running);
        Console.WriteLine("state=" + state);
        Console.WriteLine("running=" + running);
        Console.WriteLine("service=" + ServiceMode.ServiceName);
        if (!string.IsNullOrEmpty(binaryPath))
        {
            Console.WriteLine("binaryPath=" + binaryPath);
            Console.WriteLine("prefs=" + (ServiceMode.GetPrefsFromCommandLine(binaryPath) ?? string.Empty));
        }

        return state == ServiceInstallState.Unknown ? 1 : 0;
    }

    // ------------------------------------------------------------------ service

    private delegate void ServiceMainDelegate(int argc, IntPtr argv);
    private delegate uint HandlerExDelegate(uint control, uint eventType, IntPtr eventData, IntPtr context);

    private static int RunServiceDispatcher()
    {
        _serviceMain = ServiceMain;
        var entry = new SERVICE_TABLE_ENTRY
        {
            lpServiceName = ServiceMode.ServiceName,
            lpServiceProc = Marshal.GetFunctionPointerForDelegate(_serviceMain),
        };
        var terminator = new SERVICE_TABLE_ENTRY { lpServiceName = null, lpServiceProc = IntPtr.Zero };

        int entrySize = Marshal.SizeOf<SERVICE_TABLE_ENTRY>();
        IntPtr table = Marshal.AllocHGlobal(entrySize * 2);
        try
        {
            Marshal.StructureToPtr(entry, table, false);
            Marshal.StructureToPtr(terminator, table + entrySize, false);
            if (!StartServiceCtrlDispatcherW(table))
            {
                int error = Marshal.GetLastWin32Error();
                Log(error == ErrorFailedServiceControllerConnect
                    ? "Service host was not started by the service control manager; exiting."
                    : $"StartServiceCtrlDispatcher failed: {new Win32Exception(error).Message}");
                return 1;
            }

            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(table);
        }
    }

    private static void ServiceMain(int argc, IntPtr argv)
    {
        _handler = HandlerEx;
        _statusHandle = RegisterServiceCtrlHandlerExW(ServiceMode.ServiceName, _handler, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            Log($"RegisterServiceCtrlHandlerEx failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            return;
        }

        ReportStatus(SERVICE_START_PENDING, waitHint: 10_000);

        string desktopArg = null;
        if (argc > 1 && argv != IntPtr.Zero)
        {
            IntPtr second = Marshal.ReadIntPtr(argv, IntPtr.Size);
            desktopArg = Marshal.PtrToStringUni(second);
        }

        if (!string.IsNullOrWhiteSpace(desktopArg)
            && !ServiceMode.TryNormalizeDesktopName(desktopArg, out desktopArg))
        {
            // A service start argument is reachable by any interactive user (the
            // DACL grants SERVICE_START); never let it inject extra arguments into
            // the SYSTEM child's command line.
            Log("Ignoring an invalid desktop name in the service start arguments.");
            desktopArg = null;
        }

        int monitorExitCode = 0;
        var worker = new System.Threading.Thread(() =>
        {
            try
            {
                monitorExitCode = MonitorLoop(desktopArg);
            }
            catch (Exception e)
            {
                // An abnormal monitor exit must be nonzero so the SCM
                // failure actions (restart on non-crash failures, set at
                // install) bring service mode back instead of leaving the
                // sign-in/lock screens silently uncovered.
                monitorExitCode = 1;
                Log("Service monitor terminated abnormally: " + e);
            }
        })
        {
            IsBackground = true,
            Name = "MouseWithoutBorders service monitor",
        };
        StampMonitorHeartbeat();
        worker.Start();

        ReportStatus(SERVICE_RUNNING);
        Log($"Service started. Executable={Environment.ProcessPath} Prefs={_prefsPath}");

        // Watchdog: a monitor poll that hangs never reaches the
        // consecutive-failure exit in MonitorLoop, so without this the
        // service would report RUNNING forever with no coverage and the
        // SCM would never restart it. Exit the process nonzero instead;
        // the SCM failure actions restart the service and the new monitor
        // adopts the (SYSTEM-verified) desktop instances this one leaves
        // behind. Never fire while a stop is in progress: an intentional
        // stop that is merely slow must not be turned into a restart.
        while (!worker.Join(TimeSpan.FromSeconds(5)))
        {
            if (ShouldWatchdogExit(
                    Interlocked.Read(ref _monitorHeartbeatTickMilliseconds),
                    Environment.TickCount64,
                    StopEvent.IsSet))
            {
                Log("Service monitor heartbeat is stale; the monitor appears "
                    + "hung. Exiting nonzero so the SCM restarts the service.");
                Environment.Exit(1);
            }
        }

        ReportStatus(SERVICE_STOPPED, exitCode: monitorExitCode);
        Log(monitorExitCode == 0
            ? "Service stopped."
            : $"Service stopped with failure exit code {monitorExitCode}; the SCM should restart it.");
    }

    private static uint HandlerEx(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case SERVICE_CONTROL_STOP:
            case SERVICE_CONTROL_SHUTDOWN:
                AdvanceStopPendingCheckpoint(force: true);
                StopEvent.Set();
                CheckNowEvent.Set();
                return 0;
            case SERVICE_CONTROL_SESSIONCHANGE:
                // Logon/logoff/lock/unlock: re-check which desktop instances should exist.
                CheckNowEvent.Set();
                return 0;
            default:
                return 120; // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    private static uint _statusCheckPoint;

    private static void ReportStatus(uint state, uint waitHint = 0, int exitCode = 0)
    {
        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }

        // Pending states must advance the checkpoint (and carry a waitHint
        // covering the work) or the SCM may declare the service hung and
        // kill it mid-stop; terminal states reset it to zero.
        uint checkPoint = state is SERVICE_START_PENDING or SERVICE_STOP_PENDING
            ? Interlocked.Increment(ref _statusCheckPoint)
            : 0;
        if (checkPoint == 0)
        {
            Interlocked.Exchange(ref _statusCheckPoint, 0);
        }

        var status = new SERVICE_STATUS
        {
            dwServiceType = SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = state,
            dwControlsAccepted = state == SERVICE_RUNNING
                ? SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN | SERVICE_ACCEPT_SESSIONCHANGE
                : 0,
            // A nonzero exit code (with failure-actions-on-non-crash-failures set at
            // install time) makes the SCM restart the service instead of leaving
            // service mode silently dead after an unexpected monitor failure.
            dwWin32ExitCode = exitCode == 0 ? 0 : ErrorServiceSpecificError,
            dwServiceSpecificExitCode = (uint)exitCode,
            dwCheckPoint = checkPoint,
            dwWaitHint = waitHint,
        };
        _ = SetServiceStatus(_statusHandle, ref status);
    }

    private static long _lastStopCheckpointTickMilliseconds;

    /// <summary>
    /// Stop-checkpoint cadence (pure for tests): while a stop is in
    /// progress the checkpoint must keep advancing well inside the
    /// waitHint, or the SCM may declare the service hung and kill it
    /// mid-stop -- in particular on the long stop path (maintenance
    /// exclusion collection over every same-named process, then
    /// terminating the desktop instances).
    /// </summary>
    internal static bool ShouldAdvanceStopCheckpoint(
        long lastCheckpointTickMilliseconds, long nowTickMilliseconds) =>
        lastCheckpointTickMilliseconds <= 0
        || nowTickMilliseconds - lastCheckpointTickMilliseconds >= 2_000;

    /// <summary>
    /// Remaining stop budget in milliseconds, clamped at zero (pure
    /// for tests). The child-termination deadline is taken at the
    /// entry of TerminateLaunchedChildren and shared by exclusion
    /// collection, the kills and the waits, so a slow collection
    /// cannot push the whole stop past its budget unnoticed.
    /// </summary>
    internal static long RemainingStopWaitMilliseconds(
        long deadlineTickMilliseconds, long nowTickMilliseconds) =>
        Math.Max(0, deadlineTickMilliseconds - nowTickMilliseconds);

    // Reports STOP_PENDING with an advanced checkpoint when due (or
    // forced at the start of a stop). Only stop paths may call this:
    // reporting STOP_PENDING from a running monitor would leave the
    // SCM state stuck there. Without a status handle (maintenance
    // commands) ReportStatus no-ops.
    private static void AdvanceStopPendingCheckpoint(bool force = false)
    {
        long now = Environment.TickCount64;
        if (!force && !ShouldAdvanceStopCheckpoint(
                Interlocked.Read(ref _lastStopCheckpointTickMilliseconds), now))
        {
            return;
        }

        Interlocked.Exchange(ref _lastStopCheckpointTickMilliseconds, now);
        ReportStatus(SERVICE_STOP_PENDING, waitHint: StopWaitHintMilliseconds);
    }

    /// <summary>
    /// Only an explicit <see cref="UseServiceState.Disabled"/> stops the service.
    /// A transient read failure keeps the monitor (and the already running desktop
    /// instances) alive and retries on the next poll instead of stopping with a
    /// success exit code the SCM would never restart.
    /// </summary>
    internal static MonitorDecision DecideMonitorAction(UseServiceState state) => state switch
    {
        UseServiceState.Enabled => MonitorDecision.LaunchInstances,
        UseServiceState.Disabled => MonitorDecision.StopService,
        _ => MonitorDecision.WaitAndRetry,
    };

    /// <summary>
    /// Watchdog decision (pure for tests, monotonic tick milliseconds so a
    /// wall-clock change cannot trigger or suppress it): exit nonzero only
    /// when the monitor heartbeat is older than
    /// <see cref="MonitorHeartbeatTimeoutMilliseconds"/> and no stop is in
    /// progress. A heartbeat in the future (tick source anomaly) never
    /// fires.
    /// </summary>
    internal static bool ShouldWatchdogExit(
        long lastHeartbeatTickMilliseconds, long nowTickMilliseconds, bool stopRequested) =>
        !stopRequested
        && lastHeartbeatTickMilliseconds > 0
        && nowTickMilliseconds - lastHeartbeatTickMilliseconds
            > MonitorHeartbeatTimeoutMilliseconds;

    /// <summary>
    /// Sustained poll failures exit nonzero (pure for tests) so the SCM
    /// failure actions restart the service; a single bad poll never does.
    /// </summary>
    internal static bool ShouldExitMonitorAfterFailures(int consecutiveFailures) =>
        consecutiveFailures >= MaxConsecutiveMonitorFailures;

    private static void StampMonitorHeartbeat() =>
        Interlocked.Exchange(
            ref _monitorHeartbeatTickMilliseconds, Environment.TickCount64);

    /// <summary>
    /// The monitor loop. Returns 0 only for an explicit stop, policy
    /// disable or UseService turned off; a sustained run of poll failures
    /// returns nonzero so the SCM failure actions restart the service
    /// instead of leaving a broken monitor (and uncovered desktops) in
    /// place indefinitely.
    /// </summary>
    private static int MonitorLoop(string desktopArg)
    {
        int unavailablePolls = 0;
        int consecutiveFailures = 0;
        try
        {
            while (!StopEvent.IsSet)
            {
                StampMonitorHeartbeat();
                try
                {
                    if (GPOWrapper.GetConfiguredMwbAllowServiceModeValue() == GpoRuleConfigured.Disabled)
                    {
                        Log("Service mode is disabled by policy; stopping the service.");
                        return 0;
                    }

                    switch (DecideMonitorAction(ReadUseServiceState(_prefsPath)))
                    {
                        case MonitorDecision.StopService:
                            Log("Service mode is turned off in the preferences; stopping the service.");
                            return 0;
                        case MonitorDecision.WaitAndRetry:
                            unavailablePolls++;
                            if (unavailablePolls == 1 || unavailablePolls % 12 == 0)
                            {
                                Log($"Cannot read the service mode flag from {_prefsPath} "
                                    + $"(attempt {unavailablePolls}); keeping the service running and retrying.");
                            }

                            break;
                        default:
                            if (unavailablePolls > 0)
                            {
                                Log("Preferences are readable again; resuming desktop instance checks.");
                                unavailablePolls = 0;
                            }

                            EnsureDesktopInstances(desktopArg);
                            break;
                    }

                    consecutiveFailures = 0;
                }
                catch (Exception e)
                {
                    // One bad poll (a desktop launch, a process inspection, a
                    // policy read) must not kill the monitor and every desktop
                    // instance with it. Log, back off briefly and keep going.
                    // But a sustained run of failures means the monitor can
                    // no longer manage the desktop instances at all: exit
                    // nonzero so the SCM restarts the service (the finally
                    // below still terminates the children, and the new
                    // monitor relaunches/adopts coverage) rather than
                    // limping forever.
                    consecutiveFailures++;
                    if (consecutiveFailures == 1 || consecutiveFailures % 12 == 0)
                    {
                        Log($"Service monitor poll failed (attempt {consecutiveFailures}); "
                            + "keeping desktop instances running and retrying: " + e);
                    }

                    if (ShouldExitMonitorAfterFailures(consecutiveFailures))
                    {
                        Log($"Service monitor failed {consecutiveFailures} polls in a row; "
                            + "exiting nonzero so the SCM restarts the service.");
                        return 1;
                    }
                }

                StampMonitorHeartbeat();

                // Wake immediately on session change, otherwise poll. The poll also
                // covers a desktop instance that exited without a session event.
                CheckNowEvent.Wait(TimeSpan.FromSeconds(5));
                CheckNowEvent.Reset();
            }

            return 0;
        }
        finally
        {
            TerminateLaunchedChildren();
        }
    }

    /// <summary>Reads only the UseService flag; never creates or rewrites preferences.</summary>
    internal static bool ReadUseService(string prefsPath) =>
        ReadUseServiceState(prefsPath) == UseServiceState.Enabled;

    /// <summary>
    /// Reads the UseService flag, distinguishing an explicit off from a file
    /// that cannot be read right now (missing, locked by a writer, partially
    /// written or corrupt) and from a document where the field is missing.
    /// The interpretation itself lives in exactly one place,
    /// <see cref="PortableSettingsStore.TryReadUseService"/>, shared with
    /// the settings side, mirroring the main deserializer exactly:
    /// case-insensitive <c>properties</c>/<c>UseService</c> names, exact
    /// lowercase wrapper <c>"value"</c>, plain or wrapped boolean only
    /// (a stringified "true" is rejected by the main converter and is
    /// unavailable here), last duplicate wins with every occurrence
    /// validated, and anything else (including a missing field) is
    /// <see cref="UseServiceState.Unavailable"/> so the monitor keeps
    /// running instead of stopping.
    /// </summary>
    internal static UseServiceState ReadUseServiceState(string prefsPath) =>
        PortableSettingsStore.TryReadUseService(prefsPath) switch
        {
            true => UseServiceState.Enabled,
            false => UseServiceState.Disabled,
            _ => UseServiceState.Unavailable,
        };

    /// <summary>
    /// Persists the UseService flag from inside the elevated maintenance
    /// command, so the on-disk state is correct even if the settings window
    /// that asked for the operation closes (or is the SYSTEM instance being
    /// swept) before it can save. Every other preference is preserved; the
    /// replace is atomic (temp file in the same folder + File.Replace).
    /// The read-modify-replace holds the same cross-process
    /// <c>&lt;prefs&gt;.lock</c> every other preferences writer holds
    /// (<see cref="PortableSettingsStore.AcquireCrossProcessLock"/>), so it
    /// cannot resurrect stale values over a concurrent save, and it refuses
    /// to follow a reparse point planted at the preferences or lock path
    /// (this process is elevated; the prefs folder is user-writable).
    /// </summary>
    internal static bool WriteUseServiceFlag(string prefsPath, bool enabled)
    {
        string fullPrefsPath;
        try
        {
            fullPrefsPath = Path.GetFullPath(prefsPath);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException
            or PathTooLongException)
        {
            Log("Cannot write the service mode flag: invalid preferences path: " + e.Message);
            return false;
        }

        for (int attempt = 0; attempt < 5; attempt++)
        {
            string tempPath = null;
            try
            {
                if (IsReparsePoint(fullPrefsPath)
                    || IsReparsePoint(PortableSettingsStore.GetLockPath(fullPrefsPath)))
                {
                    Log("Cannot write the service mode flag: the preferences file or its "
                        + ".lock is a reparse point; refusing to follow it from an elevated process.");
                    return false;
                }

                using var crossProcessLock =
                    PortableSettingsStore.AcquireCrossProcessLock(fullPrefsPath);

                // Re-check under the lock: the check above only narrows the
                // window, this one is inside the writers' critical section.
                if (IsReparsePoint(fullPrefsPath))
                {
                    Log("Cannot write the service mode flag: the preferences file "
                        + "became a reparse point; refusing to follow it.");
                    return false;
                }

                string json = File.ReadAllText(fullPrefsPath);
                if (JsonNode.Parse(json) is not JsonObject root)
                {
                    Log($"Cannot update the service mode flag: {fullPrefsPath} is not a JSON object.");
                    return false;
                }

                JsonObject properties = null;
                string propertiesKey = null;
                foreach (var pair in root)
                {
                    if (pair.Key.Equals("properties", StringComparison.OrdinalIgnoreCase))
                    {
                        propertiesKey = pair.Key;
                        properties = pair.Value as JsonObject;
                    }
                }

                if (properties == null)
                {
                    properties = new JsonObject();
                    root[propertiesKey ?? "properties"] = properties;
                }

                string useServiceKey = null;
                foreach (var pair in properties)
                {
                    if (pair.Key.Equals("UseService", StringComparison.OrdinalIgnoreCase))
                    {
                        useServiceKey = pair.Key;
                    }
                }

                if (useServiceKey != null && properties[useServiceKey] is JsonObject wrapped)
                {
                    // Canonicalise the wrapper key to exact lowercase
                    // "value": that is the only spelling the main
                    // deserializer's converter reads, so writing the flag
                    // into a hand-edited {"VALUE": ...} wrapper would
                    // report success while leaving a document both the
                    // main program and the monitor reject. Case-variant
                    // keys are removed, not left to shadow the real one.
                    var variantKeys = new List<string>();
                    foreach (var pair in wrapped)
                    {
                        if (!pair.Key.Equals("value", StringComparison.Ordinal)
                            && pair.Key.Equals("value", StringComparison.OrdinalIgnoreCase))
                        {
                            variantKeys.Add(pair.Key);
                        }
                    }

                    foreach (string variantKey in variantKeys)
                    {
                        wrapped.Remove(variantKey);
                    }

                    wrapped["value"] = enabled;
                }
                else
                {
                    properties[useServiceKey ?? "UseService"] = enabled;
                }

                string directory = Path.GetDirectoryName(fullPrefsPath);
                tempPath = Path.Combine(
                    directory, ".MouseWithoutBorders.prefs." + Guid.NewGuid().ToString("N") + ".tmp");
                File.WriteAllText(tempPath, root.ToJsonString(), new UTF8Encoding(false));

                // A planted .bak symlink must not redirect the backup (a
                // copy of the security key) elsewhere; remove the link
                // itself so File.Replace creates a real backup file.
                if (IsReparsePoint(fullPrefsPath + ".bak"))
                {
                    File.Delete(fullPrefsPath + ".bak");
                }

                if (IsReparsePoint(fullPrefsPath))
                {
                    Log("Cannot write the service mode flag: the preferences file "
                        + "became a reparse point; refusing to follow it.");
                    return false;
                }

                File.Replace(tempPath, fullPrefsPath, fullPrefsPath + ".bak", ignoreMetadataErrors: true);
                tempPath = null;
                Log($"Service mode flag written to preferences: UseService={enabled}.");
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException
                or JsonException or ArgumentException or NotSupportedException
                or InvalidOperationException)
            {
                if (attempt == 4)
                {
                    Log("Cannot write the service mode flag to the preferences: " + e.Message);
                    return false;
                }

                Thread.Sleep(200);
            }
            finally
            {
                if (tempPath != null)
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch (Exception)
                    {
                        // Best effort cleanup of our own temp file.
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Files beside the preferences that service mode grants/revokes ACLs
    /// on: the prefs file, its backup and the cross-process lock. The lock
    /// must be included: a <c>.lock</c> created by SYSTEM (or by the user)
    /// without the other side's grant makes every later save stall on the
    /// lock deadline. Pure so the list is unit-testable.
    /// </summary>
    internal static string[] PrefsAccessFiles(string prefsPath) => new[]
    {
        prefsPath,
        prefsPath + ".bak",
        PortableSettingsStore.GetLockPath(prefsPath),
    };

    /// <summary>
    /// Relaunch block for a retained child record (pure for tests): a
    /// child whose termination was not confirmed stays recorded, and
    /// while that record's process is still alive no replacement is
    /// launched on the same desktop -- the duplicate would only die
    /// as a second instance (the retained child still holds the
    /// single-instance guard) and burn the crash-loop quota. A dead
    /// retained record does not block; pruning removes it.
    /// </summary>
    internal static bool ShouldBlockRelaunchForRetainedChild(
        IEnumerable<(string Desktop, bool IsAlive)> retainedChildren, string desktop)
    {
        if (retainedChildren == null || string.IsNullOrWhiteSpace(desktop))
        {
            return false;
        }

        foreach (var child in retainedChildren)
        {
            if (child.IsAlive
                && child.Desktop != null
                && child.Desktop.Equals(desktop, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasRetainedLiveChildOnDesktop(string desktop)
    {
        List<KeyValuePair<int, ChildInfo>> children;
        lock (LaunchedChildrenLock)
        {
            children = new List<KeyValuePair<int, ChildInfo>>(LaunchedChildren);
        }

        var retained = new List<(string Desktop, bool IsAlive)>(children.Count);
        foreach (var child in children)
        {
            retained.Add((child.Value.Desktop, IsChildAlive(child.Key, child.Value)));
        }

        return ShouldBlockRelaunchForRetainedChild(retained, desktop);
    }

    private static void EnsureDesktopInstances(string desktopArg)
    {
        uint sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == 0xFFFFFFFF)
        {
            return;
        }

        PruneLaunchedChildren(sessionId);
        AdoptOrphanedServiceChildren(sessionId);
        RecycleStaleSessionChildren(sessionId);
        RecoverHungChildren();

        // A requested custom desktop (screen-saver and similar) is added to,
        // never substituted for, the winlogon/default coverage.
        ConsumeDesktopRequest();
        var wanted = ServiceMode.DesiredDesktops(desktopArg, IsUserSignedIn(sessionId));
        foreach (string requested in RequestedDesktops)
        {
            if (!wanted.Exists(d => d.Equals(requested, StringComparison.OrdinalIgnoreCase)))
            {
                wanted.Add(requested);
            }
        }

        foreach (string desktop in wanted)
        {
            try
            {
                if (StopEvent.IsSet || IsDesktopInstanceRunning(sessionId, desktop))
                {
                    continue;
                }

                // A retained child record whose process is still alive
                // (its hung-child termination was not confirmed) blocks
                // a relaunch on this desktop even when the coverage
                // scan above could not verify it just now: launching a
                // duplicate would die as a second instance and burn
                // the quota. The record is pruned once it exits, and
                // hung recovery retries the termination meanwhile.
                if (HasRetainedLiveChildOnDesktop(desktop))
                {
                    if (RetainedLiveChildLogged.Add(desktop))
                    {
                        Log($"A retained desktop instance on '{desktop}' is still "
                            + "alive (its termination was not confirmed); not "
                            + "launching a duplicate on that desktop.");
                    }

                    continue;
                }

                RetainedLiveChildLogged.Remove(desktop);

                // Coexistence/handover: an established interactive copy
                // (main window up) already covers the default desktop. A
                // SYSTEM duplicate would only die as a second instance,
                // repeatedly, and burn the crash-loop quota until even a
                // genuine relaunch is refused. Leave the interactive copy
                // serving default (winlogon is still covered above); when
                // it exits, the next poll launches the SYSTEM instance.
                // An interactive copy still starting/handing over has no
                // main window yet, so the explicit handover in Program
                // (launch SYSTEM, interactive sees it and exits) is not
                // blocked by this check.
                if (desktop.Equals("default", StringComparison.OrdinalIgnoreCase)
                    && IsEstablishedInteractiveInstanceRunning(sessionId))
                {
                    if (CoexistenceLogged.Add(desktop))
                    {
                        Log("An interactive copy already covers the default desktop; "
                            + "not launching a SYSTEM duplicate (it would exit as a "
                            + "second instance). The SYSTEM instance will be launched "
                            + "when the interactive copy exits.");
                    }

                    continue;
                }

                CoexistenceLogged.Remove(desktop);

                if (!MayLaunch(desktop))
                {
                    continue;
                }

                string commandLine = ServiceMode.BuildChildCommandLine(Environment.ProcessPath, desktop, _prefsPath);
                string workingDirectory = Path.GetDirectoryName(_prefsPath) ?? AppContext.BaseDirectory;
                Log($"Launching instance on desktop '{desktop}' in session {sessionId}: {commandLine}");
                bool launched = CreateProcessAsSystemOnDesktop(
                    commandLine, desktop, (int)sessionId, workingDirectory,
                    out int childProcessId, out IntPtr childProcessHandle);
                if (launched && childProcessId > 0)
                {
                    // Only a launch that actually produced a process counts
                    // against the crash-loop quota; a transient failure
                    // (winlogon not up yet, token race) is spaced by the
                    // relaunch backoff but never exhausts the quota. The
                    // counted timestamp is the child's real start time, so
                    // a later refund matches this exact launch.
                    // RecordLaunchedChild takes ownership of the launcher
                    // handle (also when it declines to record), so it is
                    // closed exactly once through the child record.
                    DateTime launchedAtUtc = RecordLaunchedChild(
                        childProcessId, (int)sessionId, desktop,
                        nativeHandle: childProcessHandle);
                    RecordCountedLaunch(
                        desktop,
                        launchedAtUtc == default ? DateTime.UtcNow : launchedAtUtc);
                }
                else
                {
                    // No process was produced, so no handle should exist;
                    // close defensively rather than leak one if the
                    // launcher ever hands one back on a failure path.
                    if (childProcessHandle != IntPtr.Zero)
                    {
                        CloseHandle(childProcessHandle);
                    }
                    // No process was produced: feed the relaunch backoff so
                    // a persistently failing winlogon launch is retried at
                    // a growing (capped) interval instead of every poll
                    // spacing forever.
                    RecordLaunchFailure(desktop);
                }

                Log(launched
                    ? $"Instance on desktop '{desktop}' launched."
                    : $"Failed to launch instance on desktop '{desktop}'.");
                if (desktop.Equals("winlogon", StringComparison.OrdinalIgnoreCase))
                {
                    // Upstream pauses between the two launches on slow
                    // machines, but never delays a stop.
                    StopEvent.Wait(TimeSpan.FromSeconds(1));
                }
            }
            catch (Exception e)
            {
                // One desktop failing must not starve the others.
                Log($"Ensuring the instance on desktop '{desktop}' failed: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Adopts desktop instances a previous monitor launched (service restarted
    /// while they kept running) so they are terminated with this monitor and
    /// counted as covering their desktop instead of being duplicated. Only a
    /// verified service child is adopted (exact child command line for this
    /// executable/preferences <em>and</em> a LocalSystem token): a forged
    /// command line from an interactive user must not be adopted, or the
    /// monitor would later terminate that user's process as its own child
    /// and count it as desktop coverage. An unreadable command line/token
    /// is not adopted (fail closed).
    /// </summary>
    private static void AdoptOrphanedServiceChildren(uint sessionId)
    {
        foreach (var process in Process.GetProcessesByName(OwnProcessName))
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId
                        || (uint)process.SessionId != sessionId)
                    {
                        continue;
                    }

                    lock (LaunchedChildrenLock)
                    {
                        if (LaunchedChildren.ContainsKey(process.Id))
                        {
                            continue;
                        }
                    }

                    string commandLine = TryGetProcessCommandLine(process.Id);
                    if (commandLine == null
                        || !ServiceMode.IsVerifiedServiceChild(
                            commandLine, Environment.ProcessPath, _prefsPath,
                            TryGetProcessUserSid(process.Id))
                        || !ServiceMode.TryParseCommandLineArguments(commandLine, out var arguments))
                    {
                        continue;
                    }

                    long startTicks = 0;
                    try
                    {
                        startTicks = process.StartTime.ToUniversalTime().Ticks;
                    }
                    catch (Exception e) when (e is InvalidOperationException or Win32Exception)
                    {
                        // RecordLaunchedChild still opens the handle; the
                        // verified token/command line above are the gate.
                    }

                    Log($"Adopting existing desktop instance {process.Id} on desktop '{arguments[1]}'.");
                    RecordLaunchedChild(process.Id, process.SessionId, arguments[1], startTicks);
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception
                    or NotSupportedException)
                {
                    // Process exited while inspecting.
                }
            }
        }
    }

    /// <summary>
    /// Fast user switching / session change: desktop instances left in a
    /// session that is no longer the active console session hold the sockets
    /// and named objects the new session needs, so they are terminated. Only
    /// verified service children (exact child command line for this
    /// executable/preferences and a LocalSystem token) are touched; a
    /// forged command line or an unreadable token leaves the process alone.
    /// </summary>
    private static void RecycleStaleSessionChildren(uint activeSessionId)
    {
        foreach (var process in Process.GetProcessesByName(OwnProcessName))
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId
                        || (uint)process.SessionId == activeSessionId
                        || process.SessionId == 0)
                    {
                        continue;
                    }

                    string commandLine = TryGetProcessCommandLine(process.Id);
                    if (commandLine == null
                        || !ServiceMode.IsVerifiedServiceChild(
                            commandLine, Environment.ProcessPath, _prefsPath,
                            TryGetProcessUserSid(process.Id)))
                    {
                        continue;
                    }

                    Log($"Terminating desktop instance {process.Id} left in session "
                        + $"{process.SessionId} (active console session is {activeSessionId}).");
                    long ticks = 0;
                    try
                    {
                        ticks = process.StartTime.ToUniversalTime().Ticks;
                    }
                    catch (Exception e) when (e is InvalidOperationException or Win32Exception)
                    {
                        // Unknown ticks refuse the kill (fail closed); the
                        // next poll retries the verified stale child.
                    }

                    TerminateChildProcess(process.Id, ticks);
                    RemoveLaunchedChild(process.Id);
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception
                    or NotSupportedException)
                {
                    // Process exited while inspecting.
                }
            }
        }
    }

    /// <summary>
    /// Hung-child decision (pure for tests). A single unresponsive
    /// observation never kills: the child must be seen unresponsive on at
    /// least 3 consecutive polls spanning over 60 seconds, and a child in
    /// its first 90 seconds (startup, first-launch work, slow sign-in) is
    /// never judged hung. The poll count also protects against a stale
    /// timestamp after sleep/resume or a long monitor pause, where one
    /// observation could otherwise look like a minute of unresponsiveness.
    /// </summary>
    internal static bool ShouldTerminateHungChild(
        DateTime launchedAtUtc, DateTime unresponsiveSinceUtc,
        int unresponsivePolls, DateTime nowUtc)
    {
        if (unresponsiveSinceUtc == default || unresponsivePolls < 3)
        {
            return false;
        }

        if (launchedAtUtc != default && nowUtc - launchedAtUtc < TimeSpan.FromSeconds(90))
        {
            return false;
        }

        return nowUtc - unresponsiveSinceUtc > TimeSpan.FromSeconds(60);
    }

    /// <summary>
    /// Hung-recovery identity rule (pure for tests): known start ticks
    /// verify the PID's owner; unknown ticks (0) are verified only by
    /// a retained handle, which can only ever refer to the original
    /// process object. With neither, the PID may have been recycled
    /// and hung recovery must not judge -- let alone terminate -- its
    /// current owner (fail closed). Previously ticks=0 skipped the
    /// identity check entirely and the recycled PID's window was
    /// judged as our hung child.
    /// </summary>
    internal static HungChildIdentity ClassifyHungChildIdentity(
        long startTicks, bool hasNativeHandle, bool hasProcessHandle) =>
        startTicks != 0
            ? HungChildIdentity.VerifiedByStartTicks
            : hasNativeHandle || hasProcessHandle
                ? HungChildIdentity.VerifiedByRetainedHandle
                : HungChildIdentity.Unverifiable;

    /// <summary>
    /// Record retention after a hung-child termination attempt (pure
    /// for tests): only a confirmed exit removes the record. An
    /// unconfirmed kill keeps it, so the desktop is not relaunched
    /// over a still-live instance and the termination is retried.
    /// </summary>
    internal static bool ShouldRetainChildAfterKillAttempt(bool exitConfirmed) =>
        !exitConfirmed;

    /// <summary>
    /// A desktop instance whose message loop has been unresponsive across
    /// several polls for over a minute is hung, not busy: terminate it so
    /// the next poll relaunches a working one (the per-desktop crash-loop
    /// guard still applies). Instances without a main window cannot be
    /// judged this way and are left alone. Identity is verified before
    /// judging (see <see cref="ClassifyHungChildIdentity"/>): with
    /// unknown start ticks the retained handle proves liveness, and the
    /// window is read through the retained Process handle when there is
    /// one (a live launcher handle likewise proves the PID still
    /// belongs to our child, so opening it by PID cannot reach a
    /// recycled process); with no handle at all the child is skipped,
    /// fail closed, and the skip is logged.
    /// </summary>
    private static void RecoverHungChildren()
    {
        List<KeyValuePair<int, ChildInfo>> children;
        lock (LaunchedChildrenLock)
        {
            children = new List<KeyValuePair<int, ChildInfo>>(LaunchedChildren);
        }

        foreach (var child in children)
        {
            Process opened = null;
            try
            {
                var identity = ClassifyHungChildIdentity(
                    child.Value.StartTicks,
                    child.Value.NativeHandle != IntPtr.Zero,
                    child.Value.Handle != null);
                if (identity == HungChildIdentity.Unverifiable)
                {
                    if (!child.Value.HungRecoverySkipLogged)
                    {
                        child.Value.HungRecoverySkipLogged = true;
                        Log($"Skipping hung-child recovery for desktop instance "
                            + $"{child.Key} on '{child.Value.Desktop}': its recorded "
                            + "start time is unknown and no process handle is "
                            + "retained, so the PID's current owner cannot be "
                            + "proven to be our child (fail closed).");
                    }

                    child.Value.UnresponsiveSinceUtc = default;
                    child.Value.UnresponsivePolls = 0;
                    continue;
                }

                if (child.Value.NativeHandle != IntPtr.Zero
                    && child.Value.StartTicks == 0)
                {
                    uint wait = WaitForSingleObject(child.Value.NativeHandle, 0);
                    if (wait == WaitObject0)
                    {
                        // Our child exited; pruning removes the record.
                        child.Value.UnresponsiveSinceUtc = default;
                        child.Value.UnresponsivePolls = 0;
                        continue;
                    }

                    if (wait != WaitTimeout)
                    {
                        if (!child.Value.HungRecoverySkipLogged)
                        {
                            child.Value.HungRecoverySkipLogged = true;
                            Log($"Skipping hung-child recovery for desktop instance "
                                + $"{child.Key} on '{child.Value.Desktop}': the "
                                + "retained handle cannot report liveness "
                                + "(fail closed).");
                        }

                        continue;
                    }
                }

                // The retained Process handle is the identity when the
                // ticks are unknown; with known ticks a fresh open plus
                // the tick check is used as before (and avoids any
                // cached window handle on the retained object).
                Process process = child.Value.StartTicks == 0
                    ? child.Value.Handle
                    : null;
                if (process != null)
                {
                    process.Refresh();
                }
                else
                {
                    opened = Process.GetProcessById(child.Key);
                    process = opened;
                    if (child.Value.StartTicks != 0
                        && !process.HasExited
                        && process.StartTime.ToUniversalTime().Ticks
                            != child.Value.StartTicks)
                    {
                        // Recycled PID: not our child, never judged.
                        continue;
                    }
                }

                if (process.HasExited || process.MainWindowHandle == IntPtr.Zero)
                {
                    child.Value.UnresponsiveSinceUtc = default;
                    child.Value.UnresponsivePolls = 0;
                    continue;
                }

                if (process.Responding)
                {
                    child.Value.UnresponsiveSinceUtc = default;
                    child.Value.UnresponsivePolls = 0;
                    continue;
                }

                DateTime now = DateTime.UtcNow;
                if (child.Value.UnresponsiveSinceUtc == default)
                {
                    child.Value.UnresponsiveSinceUtc = now;
                    child.Value.UnresponsivePolls = 1;
                    continue;
                }

                child.Value.UnresponsivePolls++;
                if (ShouldTerminateHungChild(
                        child.Value.LaunchedAtUtc, child.Value.UnresponsiveSinceUtc,
                        child.Value.UnresponsivePolls, now))
                {
                    Log($"Desktop instance {child.Key} on '{child.Value.Desktop}' has been "
                        + $"unresponsive for over 60 seconds across "
                        + $"{child.Value.UnresponsivePolls} polls; terminating it for relaunch.");
                    bool exitConfirmed = TerminateRecordedChild(child.Key, child.Value);
                    if (ShouldRetainChildAfterKillAttempt(exitConfirmed))
                    {
                        // Not confirmed exited: keep the record (it
                        // blocks a relaunch on this desktop) and
                        // re-judge from scratch instead of retrying
                        // the kill on every poll.
                        Log($"Desktop instance {child.Key} on '{child.Value.Desktop}' "
                            + "did not confirm exit after termination; retaining "
                            + "its record and not relaunching that desktop.");
                        child.Value.UnresponsiveSinceUtc = now;
                        child.Value.UnresponsivePolls = 0;
                    }
                    else
                    {
                        RemoveLaunchedChild(child.Key);
                    }
                }
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException
                or Win32Exception or NotSupportedException)
            {
                // Already exited or not inspectable.
            }
            finally
            {
                opened?.Dispose();
            }
        }
    }

    private static void ConsumeDesktopRequest()
    {
        try
        {
            string directory = Path.GetDirectoryName(_prefsPath);
            if (string.IsNullOrEmpty(directory))
            {
                return;
            }

            string path = Path.Combine(directory, ServiceMode.DesktopRequestFileName);
            if (!File.Exists(path) || IsReparsePoint(path)
                || new FileInfo(path).Length > 4096)
            {
                return;
            }

            string json = File.ReadAllText(path);
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A later poll retries; the request is idempotent.
            }

            if (ServiceMode.TryParseDesktopRequest(json, out string desktop)
                && RequestedDesktops.Add(desktop))
            {
                Log($"Desktop '{desktop}' requested; covering it in addition to winlogon/default.");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            // A bad request file must not disturb the monitor poll.
        }
    }

    /// <summary>
    /// Relaunch backoff after consecutive failures (pure for tests): a
    /// launch that produced no process, or a child that exited short-lived,
    /// grows the minimum spacing between attempts on that desktop --
    /// 10 s, 20 s, 40 s, then capped at 60 s. The cap is the winlogon
    /// guarantee: however badly the sign-in instance is crash-looping, a
    /// fresh attempt is still made at least once a minute, so the lock
    /// screen is never left uncovered indefinitely, while a persistent
    /// failure no longer retries (and logs, and burns a 30 s winlogon
    /// lookup) at the flat minimum spacing forever. A child that lived
    /// healthily resets the streak (see PruneLaunchedChildren).
    /// </summary>
    internal static TimeSpan RelaunchBackoff(int consecutiveFailures) =>
        consecutiveFailures switch
        {
            <= 1 => TimeSpan.FromSeconds(10),
            2 => TimeSpan.FromSeconds(20),
            3 => TimeSpan.FromSeconds(40),
            _ => TimeSpan.FromSeconds(60),
        };

    /// <summary>
    /// Crash-loop guard decision (pure for tests): at most 5 counted
    /// launches per desktop in 5 minutes, attempts spaced by
    /// <see cref="RelaunchBackoff"/> for the current failure streak. The
    /// winlogon desktop is never refused indefinitely: once the quota is
    /// exhausted it still allows one launch per minute, so the
    /// sign-in/lock screen cannot be left uncovered for the whole quota
    /// window because of earlier coexistence or transient failures.
    /// </summary>
    internal static bool ShouldAllowLaunch(
        IReadOnlyList<DateTime> countedLaunches, DateTime lastAttemptUtc,
        DateTime nowUtc, string desktop, int consecutiveFailures = 0)
    {
        if (lastAttemptUtc != default
            && nowUtc - lastAttemptUtc < RelaunchBackoff(consecutiveFailures))
        {
            return false;
        }

        int recent = 0;
        DateTime lastCounted = default;
        if (countedLaunches != null)
        {
            foreach (DateTime at in countedLaunches)
            {
                if (nowUtc - at <= TimeSpan.FromMinutes(5))
                {
                    recent++;
                    if (at > lastCounted)
                    {
                        lastCounted = at;
                    }
                }
            }
        }

        if (recent < 5)
        {
            return true;
        }

        return desktop != null
            && desktop.Equals("winlogon", StringComparison.OrdinalIgnoreCase)
            && lastCounted != default
            && nowUtc - lastCounted >= TimeSpan.FromSeconds(60);
    }

    /// <summary>
    /// Whether a launch attempt may proceed now. Records the attempt time
    /// for spacing; the quota itself is only charged by
    /// <see cref="RecordCountedLaunch"/> once a process exists.
    /// </summary>
    private static bool MayLaunch(string desktop)
    {
        lock (LaunchAttempts)
        {
            if (!LaunchAttempts.TryGetValue(desktop, out var attempts))
            {
                attempts = new List<DateTime>();
                LaunchAttempts[desktop] = attempts;
            }

            DateTime now = DateTime.UtcNow;
            attempts.RemoveAll(at => now - at > TimeSpan.FromMinutes(5));
            LastLaunchAttemptUtc.TryGetValue(desktop, out DateTime lastAttempt);
            LaunchFailureStreaks.TryGetValue(desktop, out int streak);
            if (!ShouldAllowLaunch(attempts, lastAttempt, now, desktop, streak))
            {
                return false;
            }

            LastLaunchAttemptUtc[desktop] = now;
            return true;
        }
    }

    private static void RecordLaunchFailure(string desktop)
    {
        if (string.IsNullOrEmpty(desktop))
        {
            return;
        }

        lock (LaunchAttempts)
        {
            LaunchFailureStreaks.TryGetValue(desktop, out int streak);
            LaunchFailureStreaks[desktop] = streak + 1;
        }
    }

    private static void ResetLaunchFailureStreak(string desktop)
    {
        if (string.IsNullOrEmpty(desktop))
        {
            return;
        }

        lock (LaunchAttempts)
        {
            LaunchFailureStreaks.Remove(desktop);
        }
    }

    private static void RecordCountedLaunch(string desktop, DateTime nowUtc)
    {
        lock (LaunchAttempts)
        {
            if (!LaunchAttempts.TryGetValue(desktop, out var attempts))
            {
                attempts = new List<DateTime>();
                LaunchAttempts[desktop] = attempts;
            }

            attempts.Add(nowUtc);
        }
    }

    /// <summary>
    /// Refunds one counted launch: a child that ran healthily for a while
    /// before exiting (desktop switch, logoff, user closing the interactive
    /// copy it handed over to) or that exited because an established
    /// interactive copy already covered its desktop is not a crash loop.
    /// </summary>
    private static void RefundCountedLaunch(string desktop, DateTime launchedAtUtc)
    {
        if (string.IsNullOrEmpty(desktop) || launchedAtUtc == default)
        {
            return;
        }

        lock (LaunchAttempts)
        {
            if (!LaunchAttempts.TryGetValue(desktop, out var attempts)
                || attempts.Count == 0)
            {
                return;
            }

            int nearest = 0;
            TimeSpan best = TimeSpan.MaxValue;
            for (int i = 0; i < attempts.Count; i++)
            {
                TimeSpan delta = (attempts[i] - launchedAtUtc).Duration();
                if (delta < best)
                {
                    best = delta;
                    nearest = i;
                }
            }

            // Only refund a launch this monitor plausibly charged (adopted
            // children from a previous monitor have no entry to refund).
            if (best <= TimeSpan.FromSeconds(30))
            {
                attempts.RemoveAt(nearest);
            }
        }
    }

    /// <summary>How an exited desktop instance is accounted (quota + backoff).</summary>
    internal enum ChildExitKind
    {
        /// <summary>Lived at least 60 s: refund the quota charge, reset backoff.</summary>
        Healthy,

        /// <summary>
        /// Exited short-lived while an established interactive copy covered
        /// its desktop (second-instance handover), noticed promptly:
        /// refund, reset backoff.
        /// </summary>
        Coexistence,

        /// <summary>Short-lived exit: no refund, feeds the relaunch backoff.</summary>
        ShortLived,

        /// <summary>
        /// Real exit time unknown: no refund (a crash noticed late must
        /// not look healthy), feeds the capped backoff.
        /// </summary>
        UnknownExitTime,
    }

    /// <summary>
    /// Pure exit classification, judged on the child's <em>real</em> exit
    /// time (<paramref name="exitedAtUtc"/>, from the retained process
    /// handle), never on when a poll noticed the exit: a child that
    /// crashed after 10 s but was only noticed 10 minutes later
    /// (sleep/resume, unavailable preferences, a long poll) is a crash,
    /// not a healthy lifetime, and must not be refunded or the quota
    /// could never exhaust. The coexistence kind additionally requires
    /// the exit to have been noticed promptly
    /// (<paramref name="detectedAtUtc"/> within 30 s of the real exit,
    /// allowing a few seconds of clock skew): whether an interactive
    /// copy coexists <em>now</em> says nothing about why a child exited
    /// long ago.
    /// </summary>
    internal static ChildExitKind ClassifyChildExit(
        DateTime launchedAtUtc, DateTime exitedAtUtc,
        bool interactiveCopyCoexists, DateTime detectedAtUtc)
    {
        if (exitedAtUtc == default)
        {
            return ChildExitKind.UnknownExitTime;
        }

        if (launchedAtUtc != default
            && exitedAtUtc - launchedAtUtc >= TimeSpan.FromSeconds(60))
        {
            return ChildExitKind.Healthy;
        }

        if (interactiveCopyCoexists
            && detectedAtUtc != default
            && detectedAtUtc - exitedAtUtc <= TimeSpan.FromSeconds(30)
            && exitedAtUtc - detectedAtUtc <= TimeSpan.FromSeconds(5))
        {
            return ChildExitKind.Coexistence;
        }

        return ChildExitKind.ShortLived;
    }

    /// <summary>Pure refund rule: healthy or coexistence exits are refunded.</summary>
    internal static bool ShouldRefundLaunch(
        DateTime launchedAtUtc, DateTime exitedAtUtc,
        bool interactiveCopyCoexists, DateTime detectedAtUtc) =>
        ClassifyChildExit(
            launchedAtUtc, exitedAtUtc, interactiveCopyCoexists, detectedAtUtc)
            is ChildExitKind.Healthy or ChildExitKind.Coexistence;

    /// <summary>Compatibility overload: detection at the exit instant.</summary>
    internal static bool ShouldRefundLaunch(
        DateTime launchedAtUtc, DateTime exitedAtUtc, bool interactiveCopyCoexists) =>
        ShouldRefundLaunch(
            launchedAtUtc, exitedAtUtc, interactiveCopyCoexists, exitedAtUtc);

    /// <summary>
    /// True when an established interactive copy (this executable, same
    /// session/preferences, no desktop argument, main window up, readable
    /// interactive-user token) already covers the default desktop. A copy still
    /// starting or handing over to the service has no main window yet and
    /// does not count; neither does a SYSTEM process with an
    /// interactive-looking command line or a process whose token cannot
    /// be read (fail open: launch the SYSTEM default instance).
    /// </summary>
    private static bool IsEstablishedInteractiveInstanceRunning(uint sessionId)
    {
        foreach (var process in Process.GetProcessesByName(OwnProcessName))
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId
                        || (uint)process.SessionId != sessionId
                        || process.MainWindowHandle == IntPtr.Zero)
                    {
                        continue;
                    }

                    string commandLine = TryGetProcessCommandLine(process.Id);
                    if (commandLine != null
                        && ServiceMode.IsVerifiedInteractiveCopy(
                            commandLine, Environment.ProcessPath, _prefsPath,
                            TryGetProcessUserSid(process.Id)))
                    {
                        return true;
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception
                    or NotSupportedException)
                {
                    // Process exited while inspecting.
                }
            }
        }

        return false;
    }

    /// <summary>
    /// For the interactive copy's explicit handover: is a verified
    /// service-launched instance (exact child command line for this
    /// executable/preferences/desktop and a LocalSystem token) actually
    /// present in this session? A forged command line from another user
    /// process must not make the interactive copy exit and leave the
    /// desktop uncovered, and an unreadable command line/token proves
    /// nothing, so the interactive copy stays (fail closed for the
    /// handover; the monitor's coexistence rule then leaves it serving
    /// the default desktop).
    /// </summary>
    internal static bool IsServiceChildRunningOnDesktop(string desktop, string prefsPath)
    {
        int sessionId;
        try
        {
            using var self = Process.GetCurrentProcess();
            sessionId = self.SessionId;
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception
            or NotSupportedException)
        {
            return false;
        }

        foreach (var process in Process.GetProcessesByName(OwnProcessName))
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId
                        || process.SessionId != sessionId)
                    {
                        continue;
                    }

                    string commandLine = TryGetProcessCommandLine(process.Id);
                    if (commandLine != null
                        && ServiceMode.IsVerifiedServiceChild(
                            commandLine, Environment.ProcessPath, prefsPath,
                            desktop, TryGetProcessUserSid(process.Id)))
                    {
                        return true;
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception
                    or NotSupportedException)
                {
                    // Process exited while inspecting.
                }
            }
        }

        return false;
    }

    private static string OwnProcessName =>
        Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? "MouseWithoutBorders";

    /// <summary>
    /// True only when a verified service child (exact child command line
    /// for this executable, this desktop and these preferences, and a
    /// LocalSystem token) is already covering the desktop. A command line
    /// alone is forgeable: an interactive user running
    /// <c>"exe" winlogon --prefs ...</c> on the default desktop must not
    /// suppress the real SYSTEM winlogon instance and leave the sign-in /
    /// lock screen uncovered. Anything that cannot be verified -- an
    /// unreadable command line (previously assumed to be ours), an
    /// unreadable token, a non-SYSTEM token, another portable copy's
    /// preferences -- fails open: the monitor launches its instance
    /// anyway, and the single-instance machinery plus the quota/backoff
    /// bound any duplicate that turns out to be unnecessary.
    /// </summary>
    private static bool IsDesktopInstanceRunning(uint sessionId, string desktop)
    {
        foreach (var process in Process.GetProcessesByName(OwnProcessName))
        {
            using (process)
            {
                try
                {
                    if (process.Id == Environment.ProcessId || (uint)process.SessionId != sessionId)
                    {
                        continue;
                    }

                    string commandLine = TryGetProcessCommandLine(process.Id);
                    if (commandLine != null
                        && ServiceMode.IsVerifiedServiceChild(
                            commandLine, Environment.ProcessPath, _prefsPath,
                            desktop, TryGetProcessUserSid(process.Id)))
                    {
                        return true;
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Process exited while inspecting.
                }
            }
        }

        return false;
    }

    private static bool IsUserSignedIn(uint sessionId)
    {
        if (WTSQuerySessionInformationW(IntPtr.Zero, sessionId, 5 /* WTSUserName */, out IntPtr buffer, out _)
            && buffer != IntPtr.Zero)
        {
            try
            {
                return !string.IsNullOrWhiteSpace(Marshal.PtrToStringUni(buffer));
            }
            finally
            {
                WTSFreeMemory(buffer);
            }
        }

        return false;
    }

    // ------------------------------------------------------- child cleanup

    // Records a launched/adopted child, retaining its process handles so
    // the real exit time stays queryable (see ChildInfo.Handle and
    // ChildInfo.NativeHandle). Returns the child's real start time (now,
    // when it cannot be read). Takes ownership of
    // <paramref name="nativeHandle"/> in every outcome -- recorded,
    // declined as a recycled PID, or failed -- so the launcher handle is
    // closed exactly once and never leaked.
    private static DateTime RecordLaunchedChild(
        int processId, int sessionId = -1, string desktop = null,
        long expectedStartTicks = 0, IntPtr nativeHandle = default)
    {
        // Identity known before re-opening by PID: the verified start
        // ticks of an adopted child, or the creation time read through
        // the launcher handle. The latter stays readable even when the
        // child already exited -- exactly the fast-exit case that used
        // to be recorded with StartTicks 0, after which a recycled PID
        // looked like our child and could be terminated as SYSTEM.
        long startTicks = expectedStartTicks;
        long nativeStartTicks = 0;
        DateTime launchedAtUtc = DateTime.UtcNow;
        if (nativeHandle != IntPtr.Zero
            && TryGetProcessTimesUtc(nativeHandle, out DateTime createdUtc, out _))
        {
            nativeStartTicks = createdUtc.Ticks;
            startTicks = nativeStartTicks;
            launchedAtUtc = createdUtc;
        }
        else if (expectedStartTicks != 0)
        {
            launchedAtUtc = new DateTime(expectedStartTicks, DateTimeKind.Utc);
        }

        Process handle = null;
        bool recorded = false;
        try
        {
            try
            {
                handle = Process.GetProcessById(processId);
                DateTime startUtc = handle.StartTime.ToUniversalTime();
                if (expectedStartTicks != 0 && startUtc.Ticks != expectedStartTicks)
                {
                    // The PID was recycled between verification and
                    // recording: this process is not the verified child,
                    // so do not adopt it (the monitor would otherwise
                    // terminate it on stop).
                    Log($"Not recording desktop instance {processId}: "
                        + "its start time changed (recycled PID).");
                    return default;
                }

                if (nativeStartTicks != 0 && startUtc.Ticks != nativeStartTicks)
                {
                    // The child exited and its PID was already recycled
                    // before the re-open: this handle is a different
                    // process and must not be retained (it would be a
                    // termination target). The launcher handle remains
                    // the identity; losing the redundant Process handle
                    // costs nothing. (A tick-conversion difference can
                    // also land here; same safe outcome.)
                    handle.Dispose();
                    handle = null;
                }
                else
                {
                    // Prefer the Process-read ticks: later PID identity
                    // checks read StartTime the same way, so the
                    // comparison is apples-to-apples.
                    startTicks = startUtc.Ticks;
                    // For an adopted child the process start is its real
                    // launch time; for a fresh launch it is within a
                    // second of now.
                    launchedAtUtc = startUtc;
                    if (sessionId < 0)
                    {
                        sessionId = handle.SessionId;
                    }
                }
            }
            catch (Exception e) when (e is ArgumentException
                or InvalidOperationException or Win32Exception)
            {
                // Already gone or not inspectable by PID. That no longer
                // leaves a PID-only ghost record: the launcher handle
                // (fresh launch) still proves identity/exit, and an
                // adopted child keeps its verified start ticks, so
                // pruning and termination can tell a recycled PID from
                // our child. The re-opened handle is dropped -- its
                // identity was never verified, so it must not be used
                // to terminate anything.
                handle?.Dispose();
                handle = null;
            }

            lock (LaunchedChildrenLock)
            {
                if (LaunchedChildren.TryGetValue(processId, out var replaced))
                {
                    DisposeChildHandles(replaced);
                }

                LaunchedChildren[processId] = new ChildInfo
                {
                    StartTicks = startTicks,
                    SessionId = sessionId,
                    Desktop = desktop,
                    LaunchedAtUtc = launchedAtUtc,
                    Handle = handle,
                    NativeHandle = nativeHandle,
                };
                recorded = true;
                handle = null;
            }

            return launchedAtUtc;
        }
        finally
        {
            if (!recorded)
            {
                handle?.Dispose();
                if (nativeHandle != IntPtr.Zero)
                {
                    CloseHandle(nativeHandle);
                }
            }
        }
    }

    // Creation/exit times of a process through a retained native handle,
    // in UTC. Works after the process exited, as long as the handle is
    // open. Exit is default while the process is still running.
    private static bool TryGetProcessTimesUtc(
        IntPtr processHandle, out DateTime createdUtc, out DateTime exitedUtc)
    {
        createdUtc = default;
        exitedUtc = default;
        try
        {
            if (!GetProcessTimes(
                    processHandle, out long creation, out long exit, out _, out _)
                || creation <= 0)
            {
                return false;
            }

            createdUtc = DateTime.FromFileTimeUtc(creation);
            if (exit > 0)
            {
                exitedUtc = DateTime.FromFileTimeUtc(exit);
            }

            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            createdUtc = default;
            exitedUtc = default;
            return false;
        }
    }

    // Closes a child record's retained handles exactly once. The fields
    // are swapped out under the lock first, so a concurrent dispose of
    // the same record cannot double-close the native handle (whose
    // value could since have been reused for an unrelated object).
    // Closing a handle never terminates the child.
    private static void DisposeChildHandles(ChildInfo child)
    {
        if (child == null)
        {
            return;
        }

        Process handle;
        IntPtr nativeHandle;
        lock (LaunchedChildrenLock)
        {
            handle = child.Handle;
            child.Handle = null;
            nativeHandle = child.NativeHandle;
            child.NativeHandle = IntPtr.Zero;
        }

        handle?.Dispose();
        if (nativeHandle != IntPtr.Zero)
        {
            CloseHandle(nativeHandle);
        }
    }

    // Removes a child and disposes its retained handle. Callers that need
    // the exit time read it before removing.
    private static void RemoveLaunchedChild(int processId)
    {
        ChildInfo removed = null;
        lock (LaunchedChildrenLock)
        {
            if (LaunchedChildren.TryGetValue(processId, out removed))
            {
                LaunchedChildren.Remove(processId);
            }
        }

        DisposeChildHandles(removed);
    }

    // The child's real exit time from its retained handles, or default
    // when it cannot be known (no handle, or the handle cannot report
    // it). The launcher handle is tried first: it is the identity that
    // survives a fast exit before the child could be re-opened by PID.
    private static DateTime TryGetChildExitTimeUtc(ChildInfo child)
    {
        if (child.NativeHandle != IntPtr.Zero
            && TryGetProcessTimesUtc(child.NativeHandle, out _, out DateTime exitedUtc)
            && exitedUtc != default)
        {
            return exitedUtc;
        }

        try
        {
            return child.Handle != null && child.Handle.HasExited
                ? child.Handle.ExitTime.ToUniversalTime()
                : default;
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception
            or NotSupportedException)
        {
            return default;
        }
    }

    private static void PruneLaunchedChildren(uint sessionId)
    {
        List<KeyValuePair<int, ChildInfo>> exited = null;
        lock (LaunchedChildrenLock)
        {
            foreach (var child in LaunchedChildren)
            {
                if (!IsChildAlive(child.Key, child.Value))
                {
                    (exited ??= new List<KeyValuePair<int, ChildInfo>>()).Add(child);
                }
            }

            if (exited != null)
            {
                foreach (var child in exited)
                {
                    LaunchedChildren.Remove(child.Key);
                }
            }
        }

        if (exited == null)
        {
            return;
        }

        DateTime detectedAtUtc = DateTime.UtcNow;
        bool? interactiveCoexists = null;
        foreach (var child in exited)
        {
            try
            {
                // Judge the exit on its real exit time, not the detection
                // time: a crash noticed after sleep/resume or a long
                // unavailable-preferences stretch must not look like a
                // healthy lifetime and earn a quota refund.
                DateTime exitedAtUtc = TryGetChildExitTimeUtc(child.Value);
                bool coexists = false;
                if (child.Value.Desktop != null
                    && child.Value.Desktop.Equals("default", StringComparison.OrdinalIgnoreCase))
                {
                    interactiveCoexists ??= IsEstablishedInteractiveInstanceRunning(sessionId);
                    coexists = interactiveCoexists.Value;
                }

                switch (ClassifyChildExit(
                    child.Value.LaunchedAtUtc, exitedAtUtc, coexists, detectedAtUtc))
                {
                    case ChildExitKind.Healthy:
                    case ChildExitKind.Coexistence:
                        // Not a crash loop: refund its quota charge so a
                        // later genuine relaunch (interactive copy exits,
                        // lock screen) is not refused, and reset backoff.
                        RefundCountedLaunch(child.Value.Desktop, child.Value.LaunchedAtUtc);
                        ResetLaunchFailureStreak(child.Value.Desktop);
                        break;
                    default:
                        RecordLaunchFailure(child.Value.Desktop);
                        break;
                }
            }
            finally
            {
                DisposeChildHandles(child.Value);
            }
        }
    }

    private static bool IsChildAlive(int processId, ChildInfo child)
    {
        // A retained handle refers to the original process object, so a
        // recycled PID can never look alive through it. The launcher
        // handle is authoritative for a child we created, including one
        // that exited before it could be re-opened by PID.
        if (child.NativeHandle != IntPtr.Zero)
        {
            uint wait = WaitForSingleObject(child.NativeHandle, 0);
            if (wait == WaitTimeout)
            {
                return true;
            }

            if (wait == WaitObject0)
            {
                return false;
            }

            // WAIT_FAILED (handle raced with disposal): fall through to
            // the PID + start-ticks identity check below.
        }

        if (child.Handle != null)
        {
            try
            {
                return !child.Handle.HasExited;
            }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception
                or NotSupportedException)
            {
                return false;
            }
        }

        return IsProcessAlive(processId, child.StartTicks);
    }

    private static bool IsProcessAlive(int processId, long expectedStartTicks = 0)
    {
        // Without start ticks there is no identity to check a PID
        // against: whatever now owns the PID cannot be proven to be our
        // child, so it does not count as alive (the ghost record is
        // pruned instead of shadowing a recycled PID forever).
        if (expectedStartTicks == 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                return false;
            }

            // A recycled PID is not our child, however alive it looks.
            return process.StartTime.ToUniversalTime().Ticks == expectedStartTicks;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// PID-based termination identity rule (pure for tests): a process
    /// may be terminated by PID only when the recorded start ticks are
    /// known (non-zero) and exactly match the process now owning the
    /// PID. Unknown ticks (0) refuse the kill outright -- that was the
    /// fast-exit ghost record whose recycled PID could be terminated
    /// as SYSTEM. Termination through a retained handle needs no such
    /// check: the handle itself is the identity.
    /// </summary>
    internal static bool MayKillChildByPid(
        long expectedStartTicks, long actualStartTicks) =>
        expectedStartTicks != 0 && actualStartTicks == expectedStartTicks;

    /// <summary>
    /// Exclusion-collection failure rule: collecting the maintenance
    /// caller exclusions must never abort terminating the launched
    /// children. If collection itself throws, the stop proceeds with
    /// an empty exclusion set (and logs why): a SYSTEM desktop
    /// instance outliving its service is the worse failure, and the
    /// spared-caller rule is a courtesy to the settings window, not a
    /// safety boundary. Internal for tests.
    /// </summary>
    internal static HashSet<int> ResolveMaintenanceExclusions(
        Func<HashSet<int>> collect, Action<string> logFailure)
    {
        try
        {
            return collect?.Invoke() ?? new HashSet<int>();
        }
        catch (Exception e)
        {
            logFailure?.Invoke(
                "Collecting maintenance caller exclusions failed; "
                + "terminating launched children without exclusions: "
                + e.Message);
            return new HashSet<int>();
        }
    }

    /// <summary>
    /// PIDs the stopping monitor must spare: the caller chain of any
    /// elevated maintenance command currently running. When the SYSTEM
    /// settings window asks for a repair/uninstall, the maintenance
    /// process stops this service first; without this exclusion the
    /// monitor would terminate that very settings window (it is one of
    /// the launched children) before it could show the result. The
    /// maintenance process is still running while it waits for the stop,
    /// and its command line carries the caller PID/start ticks, which are
    /// re-validated here exactly as in the orphan sweep. The maintenance
    /// process itself must also carry an elevated token: its command line
    /// alone is forgeable, and an unelevated copy naming a launched child
    /// as its "caller" must not shield that child from termination when
    /// the monitor stops. The spared instance is then adopted by the
    /// repaired service's monitor, or exits via its own UseService
    /// watchdog after an uninstall.
    /// </summary>
    private static HashSet<int> CollectMaintenanceCallerExclusions(
        long deadlineTickMilliseconds)
    {
        var excluded = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName(OwnProcessName))
        {
            using (process)
            {
                // The stop deadline is shared with the kills/waits and
                // the checkpoint keeps advancing on this long path, so
                // a slow scan neither overruns the stop budget nor
                // looks hung to the SCM. Exclusions collected so far
                // are kept; the rest of the stop proceeds regardless.
                AdvanceStopPendingCheckpoint();
                if (RemainingStopWaitMilliseconds(
                        deadlineTickMilliseconds, Environment.TickCount64) <= 0)
                {
                    Log("Maintenance caller exclusion collection exceeded "
                        + "the stop deadline; proceeding to terminate "
                        + "launched children with the exclusions collected "
                        + "so far.");
                    return excluded;
                }

                try
                {
                    if (process.Id == Environment.ProcessId)
                    {
                        continue;
                    }

                    string commandLine = TryGetProcessCommandLine(process.Id);
                    if (commandLine == null
                        || !ServiceMode.TryParseMaintenanceCaller(
                            commandLine, Environment.ProcessPath,
                            out int callerPid, out long callerStartTicks)
                        || !TryIsProcessElevated(process.Id))
                    {
                        continue;
                    }

                    excluded.Add(process.Id);
                    excluded.UnionWith(GetAncestorProcessIds(process.Id));
                    int validatedCaller = ValidateCallerProcessId(callerPid, callerStartTicks);
                    if (validatedCaller > 0)
                    {
                        excluded.Add(validatedCaller);
                        excluded.UnionWith(GetAncestorProcessIds(validatedCaller));
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception
                    or NotSupportedException)
                {
                    // Process exited while inspecting.
                }
            }
        }

        return excluded;
    }

    /// <summary>
    /// Terminates every desktop instance this monitor launched. Runs when
    /// the monitor stops for any reason (stop request, policy, UseService
    /// turned off, failure) so a SYSTEM instance never outlives its
    /// service -- except the caller chain of a maintenance command that
    /// initiated this stop (see
    /// <see cref="CollectMaintenanceCallerExclusions"/>), which must
    /// survive to report the result. Children are killed in parallel
    /// (kill all, then wait) so the stop stays well inside the waitHint
    /// however many desktops were covered. One deadline taken at entry
    /// covers exclusion collection, the kills and the waits, and the
    /// STOP_PENDING checkpoint advances throughout, so a slow
    /// collection cannot silently overrun the stop budget or look
    /// hung to the SCM. A collection failure falls back to an empty
    /// exclusion set and the children are still terminated (see
    /// <see cref="ResolveMaintenanceExclusions"/>).
    /// </summary>
    private static void TerminateLaunchedChildren()
    {
        long deadline = Environment.TickCount64 + 3000;
        AdvanceStopPendingCheckpoint(force: true);

        Dictionary<int, ChildInfo> children;
        lock (LaunchedChildrenLock)
        {
            children = new Dictionary<int, ChildInfo>(LaunchedChildren);
            LaunchedChildren.Clear();
        }

        if (children.Count == 0)
        {
            return;
        }

        HashSet<int> excluded = ResolveMaintenanceExclusions(
            () => CollectMaintenanceCallerExclusions(deadline), Log);
        var waits = new List<(int ProcessId, IntPtr NativeWait, Process ProcessWait, bool ExitConfirmed)>();
        var ownedKilled = new List<Process>();
        try
        {
            foreach (var child in children)
            {
                AdvanceStopPendingCheckpoint();
                if (ServiceMode.IsExcludedFromSweep(child.Key, excluded))
                {
                    Log($"Sparing desktop instance {child.Key} on '{child.Value.Desktop}': "
                        + "it initiated the service maintenance that is stopping the monitor.");
                    continue;
                }

                bool exitConfirmed = KillRecordedChild(
                    child.Key, child.Value,
                    out IntPtr nativeWait, out Process processWait,
                    out bool processWaitOwned);
                waits.Add((child.Key, nativeWait, processWait, exitConfirmed));
                if (processWait != null && processWaitOwned)
                {
                    ownedKilled.Add(processWait);
                }
            }

            // Kill-all-then-wait inside the entry deadline. Waits are
            // sliced so the checkpoint keeps advancing even while a
            // child takes the whole remaining budget to exit.
            for (int i = 0; i < waits.Count; i++)
            {
                var wait = waits[i];
                if (wait.ExitConfirmed)
                {
                    continue;
                }

                bool confirmed =
                    (wait.NativeWait != IntPtr.Zero
                        && WaitForNativeExit(wait.NativeWait, deadline, advanceStopCheckpoint: true))
                    || (wait.ProcessWait != null
                        && WaitForProcessExit(wait.ProcessWait, deadline, advanceStopCheckpoint: true))
                    || (wait.NativeWait != IntPtr.Zero
                        && WaitForSingleObject(wait.NativeWait, 0) == WaitObject0);
                waits[i] = (wait.ProcessId, wait.NativeWait, wait.ProcessWait, confirmed);
            }

            foreach (var wait in waits)
            {
                if (!wait.ExitConfirmed)
                {
                    Log($"Desktop instance {wait.ProcessId} did not confirm "
                        + "exit within the stop deadline; its own periodic "
                        + "UseService/policy check is the backstop.");
                }
            }
        }
        finally
        {
            // Only the handles KillChildProcess opened for this stop are
            // disposed here; retained record handles are disposed with
            // their records (exactly once, via DisposeChildHandles).
            foreach (Process process in ownedKilled)
            {
                process.Dispose();
            }

            foreach (var child in children)
            {
                DisposeChildHandles(child.Value);
            }
        }
    }

    // Bounded wait on a retained native handle, in slices. On the
    // stop path (<paramref name="advanceStopCheckpoint"/>) the slices
    // keep the STOP_PENDING checkpoint advancing; on the hung-child
    // path they must not, or a running service would report
    // STOP_PENDING mid-operation. True only when the exit is
    // confirmed inside the deadline.
    private static bool WaitForNativeExit(
        IntPtr nativeHandle, long deadline, bool advanceStopCheckpoint = false)
    {
        while (true)
        {
            uint wait = WaitForSingleObject(nativeHandle, 0);
            if (wait == WaitObject0)
            {
                return true;
            }

            long remaining = RemainingStopWaitMilliseconds(
                deadline, Environment.TickCount64);
            if (wait != WaitTimeout || remaining <= 0)
            {
                return false;
            }

            if (advanceStopCheckpoint)
            {
                AdvanceStopPendingCheckpoint();
            }

            _ = WaitForSingleObject(
                nativeHandle, (uint)Math.Min(remaining, 500));
        }
    }

    // Bounded wait on a Process handle, sliced like WaitForNativeExit.
    private static bool WaitForProcessExit(
        Process process, long deadline, bool advanceStopCheckpoint = false)
    {
        while (true)
        {
            try
            {
                if (process.HasExited)
                {
                    return true;
                }
            }
            catch (Exception e) when (e is InvalidOperationException
                or Win32Exception or NotSupportedException)
            {
                return false;
            }

            long remaining = RemainingStopWaitMilliseconds(
                deadline, Environment.TickCount64);
            if (remaining <= 0)
            {
                return false;
            }

            if (advanceStopCheckpoint)
            {
                AdvanceStopPendingCheckpoint();
            }

            try
            {
                if (process.WaitForExit((int)Math.Min(remaining, 500)))
                {
                    return true;
                }
            }
            catch (Exception e) when (e is InvalidOperationException
                or Win32Exception or NotSupportedException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Terminates desktop instances of this executable that the service launched
    /// earlier but no running monitor owns any more (service stopped or deleted
    /// while they kept running). Only a verified service child is touched:
    /// the exact child command line for this executable (and for
    /// <paramref name="prefsPath"/> when one is given; maintenance passes
    /// null because the orphan may carry the previous registration's
    /// preferences path) <em>and</em> a LocalSystem token. A forged command
    /// line from an interactive user is therefore never terminated by the
    /// elevated sweep, and an unreadable command line/token is left alone
    /// (fail closed). Identity (PID + start ticks) is re-checked at kill
    /// time so a recycled PID is not terminated.
    /// </summary>
    private static void TerminateOrphanedServiceChildren(string prefsPath, HashSet<int> excluded = null)
    {
        foreach (var process in Process.GetProcessesByName(OwnProcessName))
        {
            using (process)
            {
                try
                {
                    if (ServiceMode.IsExcludedFromSweep(process.Id, excluded)
                        || process.Id == Environment.ProcessId)
                    {
                        continue;
                    }

                    string commandLine = TryGetProcessCommandLine(process.Id);
                    if (commandLine == null
                        || !ServiceMode.IsVerifiedServiceChild(
                            commandLine, Environment.ProcessPath, prefsPath,
                            TryGetProcessUserSid(process.Id)))
                    {
                        continue;
                    }

                    long ticks = 0;
                    try
                    {
                        ticks = process.StartTime.ToUniversalTime().Ticks;
                    }
                    catch (Exception e) when (e is InvalidOperationException or Win32Exception)
                    {
                        // Unknown ticks refuse the kill (fail closed).
                    }

                    Log($"Terminating orphaned desktop instance {process.Id}: {commandLine}");
                    TerminateChildProcess(process.Id, ticks);
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception
                    or NotSupportedException)
                {
                    // Process exited while inspecting, or cannot be terminated.
                }
            }
        }
    }

    /// <summary>
    /// Kill fallback order (pure for tests): when terminating through
    /// the retained launcher handle fails, fall back to the retained
    /// Process handle when there is one, else to PID+start-ticks when
    /// the ticks are known, else to nothing -- an unverifiable PID is
    /// never terminated. A native kill that succeeded needs no
    /// fallback; the caller waits on the handle instead.
    /// </summary>
    internal static KillFallback NextKillFallback(
        bool nativeKillFailed, bool hasProcessHandle, bool hasStartTicks) =>
        !nativeKillFailed
            ? KillFallback.None
            : hasProcessHandle
                ? KillFallback.ProcessHandle
                : hasStartTicks
                    ? KillFallback.ProcessId
                    : KillFallback.None;

    private static bool SafeHasExited(Process process)
    {
        try
        {
            return process != null && process.HasExited;
        }
        catch (Exception e) when (e is InvalidOperationException
            or Win32Exception or NotSupportedException)
        {
            return false;
        }
    }

    // Terminates through a retained Process handle. True when the
    // child is dealt with (already exited, or Kill was issued);
    // <paramref name="exitConfirmed"/> only when the exit is already
    // observable. False means Kill itself failed and the caller may
    // fall back to PID+start-ticks.
    private static bool TryTerminateViaProcessHandle(
        int processId, Process process, out bool exitConfirmed)
    {
        exitConfirmed = SafeHasExited(process);
        if (exitConfirmed)
        {
            return true;
        }

        try
        {
            Log($"Terminating desktop instance {processId}.");
            process.Kill();
            exitConfirmed = SafeHasExited(process);
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException
            or Win32Exception or NotSupportedException)
        {
            exitConfirmed = SafeHasExited(process);
            if (!exitConfirmed)
            {
                Log($"Cannot terminate desktop instance {processId} through "
                    + $"its retained handle: {e.Message}");
            }

            return exitConfirmed;
        }
    }

    /// <summary>
    /// Terminates a recorded child through the strongest identity it
    /// has: the retained launcher handle first (it can only ever refer
    /// to the process we created, even if its PID was recycled), then
    /// the retained Process handle (identity verified when recorded),
    /// and only then by PID with the start-ticks check -- which refuses
    /// outright when the ticks are unknown (see
    /// <see cref="MayKillChildByPid"/>). A failed native termination
    /// falls back to the Process handle / PID routes instead of giving
    /// up (see <see cref="NextKillFallback"/>). The return value is
    /// whether the exit is already confirmed; false means the caller
    /// must wait on the returned handles and must not treat the child
    /// as gone (no record removal, no relaunch) until a wait confirms
    /// it. The wait handles are a native handle borrowed from the
    /// record (closed by DisposeChildHandles, never by the caller)
    /// and/or a Process that is either borrowed from the record or
    /// newly opened and owned by the caller
    /// (<paramref name="processWaitOwned"/>).
    /// </summary>
    private static bool KillRecordedChild(
        int processId, ChildInfo child,
        out IntPtr nativeWaitHandle, out Process processWait,
        out bool processWaitOwned)
    {
        nativeWaitHandle = IntPtr.Zero;
        processWait = null;
        processWaitOwned = false;

        if (child.NativeHandle != IntPtr.Zero)
        {
            nativeWaitHandle = child.NativeHandle;
            uint wait = WaitForSingleObject(child.NativeHandle, 0);
            if (wait == WaitObject0)
            {
                return true;
            }

            bool nativeKillFailed = wait != WaitTimeout;
            if (wait == WaitTimeout)
            {
                Log($"Terminating desktop instance {processId}.");
                if (TerminateProcess(child.NativeHandle, 1))
                {
                    return WaitForSingleObject(child.NativeHandle, 0)
                        == WaitObject0;
                }

                nativeKillFailed = true;
                Log($"Cannot terminate desktop instance {processId} through "
                    + "its launcher handle: "
                    + new Win32Exception(Marshal.GetLastWin32Error()).Message
                    + "; falling back.");
            }

            switch (NextKillFallback(
                nativeKillFailed, child.Handle != null, child.StartTicks != 0))
            {
                case KillFallback.ProcessHandle:
                    processWait = child.Handle;
                    if (TryTerminateViaProcessHandle(
                            processId, child.Handle, out bool handleConfirmed))
                    {
                        return handleConfirmed;
                    }

                    if (child.StartTicks == 0)
                    {
                        return false;
                    }

                    break;
                case KillFallback.ProcessId:
                    break;
                default:
                    return false;
            }

            processWait = KillChildProcess(
                processId, child.StartTicks, out bool pidConfirmed);
            processWaitOwned = processWait != null;
            return pidConfirmed;
        }

        if (child.Handle != null)
        {
            processWait = child.Handle;
            if (TryTerminateViaProcessHandle(
                    processId, child.Handle, out bool exitConfirmed))
            {
                return exitConfirmed;
            }

            if (child.StartTicks == 0)
            {
                return false;
            }

            processWait = KillChildProcess(
                processId, child.StartTicks, out bool pidConfirmed);
            processWaitOwned = processWait != null;
            return pidConfirmed;
        }

        processWait = KillChildProcess(
            processId, child.StartTicks, out bool confirmed);
        processWaitOwned = processWait != null;
        return confirmed;
    }

    // KillRecordedChild plus a bounded wait, for single-child paths
    // (hung-child recovery). Returns whether the exit was confirmed
    // inside the wait; the caller removes the record only then and
    // retains it (blocking relaunch) otherwise.
    private static bool TerminateRecordedChild(int processId, ChildInfo child)
    {
        bool exitConfirmed = KillRecordedChild(
            processId, child,
            out IntPtr nativeWait, out Process processWait,
            out bool processWaitOwned);
        try
        {
            if (exitConfirmed)
            {
                return true;
            }

            long deadline = Environment.TickCount64 + 3000;
            return (nativeWait != IntPtr.Zero
                    && WaitForNativeExit(nativeWait, deadline))
                || (processWait != null
                    && WaitForProcessExit(processWait, deadline))
                || (nativeWait != IntPtr.Zero
                    && WaitForSingleObject(nativeWait, 0) == WaitObject0);
        }
        finally
        {
            if (processWaitOwned)
            {
                processWait.Dispose();
            }
        }
    }

    private static void TerminateChildProcess(int processId, long expectedStartTicks)
    {
        using Process process = KillChildProcess(
            processId, expectedStartTicks, out _);
        if (process == null)
        {
            return;
        }

        try
        {
            _ = process.WaitForExit(3000);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception
            or NotSupportedException)
        {
            // Already exited; the child's own periodic UseService/policy
            // check is the backstop.
        }
    }

    /// <summary>
    /// Kills a child by PID after re-checking its identity, returning
    /// the process handle for the caller to wait on (null when there is
    /// nothing to wait for). Unknown start ticks (0) refuse the kill:
    /// with no identity to check, the PID's current owner cannot be
    /// proven to be our child, and terminating it as SYSTEM is exactly
    /// the recycled-PID failure this guards against. Splitting kill
    /// from wait lets the stop path terminate every desktop instance
    /// in parallel. <paramref name="exitConfirmed"/> is true only
    /// when our child is known gone: the PID no longer exists, the
    /// process already exited, or the PID was recycled (so the
    /// original exited); a refused or failed kill confirms nothing.
    /// </summary>
    private static Process KillChildProcess(
        int processId, long expectedStartTicks, out bool exitConfirmed)
    {
        exitConfirmed = false;
        if (expectedStartTicks == 0)
        {
            Log($"Not terminating process {processId}: its recorded start "
                + "time is unknown, so its identity cannot be verified.");
            return null;
        }

        Process process = null;
        try
        {
            process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                exitConfirmed = true;
                process.Dispose();
                return null;
            }

            if (!MayKillChildByPid(
                    expectedStartTicks,
                    process.StartTime.ToUniversalTime().Ticks))
            {
                // The PID was recycled; the instance we launched is
                // gone and this process is not ours to terminate.
                exitConfirmed = true;
                process.Dispose();
                return null;
            }

            Log($"Terminating desktop instance {processId}.");
            process.Kill();
            exitConfirmed = SafeHasExited(process);
            return process;
        }
        catch (ArgumentException)
        {
            // No process owns the PID any more: our child exited.
            exitConfirmed = true;
            process?.Dispose();
            return null;
        }
        catch (Exception e) when (e is InvalidOperationException
            or Win32Exception or NotSupportedException)
        {
            // Already exited, or cannot be terminated; the child's own periodic
            // UseService/policy check is the backstop.
            exitConfirmed = SafeHasExited(process);
            if (exitConfirmed)
            {
                process?.Dispose();
                return null;
            }

            Log($"Cannot terminate desktop instance {processId} by PID: {e.Message}");
            return process;
        }
    }

    internal static string TryGetProcessCommandLine(int processId)
    {
        IntPtr process = OpenProcess(0x0400 /* PROCESS_QUERY_INFORMATION */ | 0x0010 /* PROCESS_VM_READ */, false, (uint)processId);
        if (process == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            // ProcessCommandLineInformation (60), Windows 8.1+.
            _ = NtQueryInformationProcess(process, 60, IntPtr.Zero, 0, out int needed);
            if (needed <= 0)
            {
                return null;
            }

            IntPtr buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (NtQueryInformationProcess(process, 60, buffer, needed, out _) != 0)
                {
                    return null;
                }

                // UNICODE_STRING { USHORT Length; USHORT MaximumLength; PWSTR Buffer; }
                ushort length = (ushort)Marshal.ReadInt16(buffer);
                IntPtr text = Marshal.ReadIntPtr(buffer, IntPtr.Size);
                return length == 0 || text == IntPtr.Zero
                    ? string.Empty
                    : Marshal.PtrToStringUni(text, length / 2);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    // ------------------------------------------------------------- maintenance

    private static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>
    /// Install rollback plan (pure for tests). A fresh install that fails
    /// part-way is removed whole (stop + delete, undo the registry mirror,
    /// the UseService flag and the preferences ACL grant), so no
    /// auto-start service the user was told failed to install springs to
    /// life at the next boot. A repair/reinstall that fails part-way
    /// restores the prior registration and DACL and, if the service had
    /// been running, restarts it, so a failed repair does not strand the
    /// sign-in/lock screens with a stopped or half-reconfigured service.
    /// The preferences grant is only revoked when it is new (fresh
    /// install, or the preferences path provably changed): revoking a
    /// grant the restored prior service still needs would break it,
    /// so an unknown prior preferences path
    /// (<see cref="PrefsPathChange.Unknown"/>) is treated as same,
    /// never as changed. Restart is only planned when the prior
    /// registration is known to be restored (or was never changed).
    /// </summary>
    internal static InstallRollbackSteps PlanInstallRollback(
        bool created, bool configChanged, bool registryWritten, bool flagWritten,
        bool prefsGranted, bool prefsPathChanged, bool wasRunning,
        bool hasPriorBinaryPath, bool hasPriorDacl) =>
        PlanInstallRollback(
            created, configChanged, registryWritten, flagWritten,
            prefsGranted,
            prefsPathChanged ? PrefsPathChange.Changed : PrefsPathChange.Same,
            wasRunning, hasPriorBinaryPath, hasPriorDacl);

    internal static InstallRollbackSteps PlanInstallRollback(
        bool created, bool configChanged, bool registryWritten, bool flagWritten,
        bool prefsGranted, PrefsPathChange prefsPathChange, bool wasRunning,
        bool hasPriorBinaryPath, bool hasPriorDacl)
    {
        var steps = InstallRollbackSteps.None;
        if (created)
        {
            steps |= InstallRollbackSteps.StopService
                | InstallRollbackSteps.DeleteService;
            if (prefsGranted)
            {
                steps |= InstallRollbackSteps.RevokePrefsGrant;
            }
        }
        else
        {
            if (configChanged || flagWritten)
            {
                steps |= InstallRollbackSteps.StopService;
            }

            if (configChanged && hasPriorBinaryPath)
            {
                steps |= InstallRollbackSteps.RestoreRegistration;
            }

            if (configChanged && hasPriorDacl)
            {
                steps |= InstallRollbackSteps.RestoreDacl;
            }

            if (prefsGranted && prefsPathChange == PrefsPathChange.Changed)
            {
                steps |= InstallRollbackSteps.RevokePrefsGrant;
            }

            if (wasRunning && (!configChanged || hasPriorBinaryPath))
            {
                steps |= InstallRollbackSteps.RestartService;
            }
        }

        if (registryWritten)
        {
            steps |= InstallRollbackSteps.RestoreRegistryMirror;
        }

        if (flagWritten)
        {
            steps |= InstallRollbackSteps.RestoreUseServiceFlag;
        }

        return steps;
    }

    /// <summary>
    /// Parses a captured prior service binary path as a registration
    /// this product wrote: a rooted executable path, exactly one
    /// <c>--service</c>, exactly one <c>--prefs</c> naming a rooted
    /// preferences file, and nothing else (pure for tests). Anything
    /// else -- an unquoted path with spaces that splits into fragments,
    /// a missing/duplicated <c>--prefs</c>, extra arguments, a relative
    /// path -- does not parse, so capture validation and the
    /// preferences-change classification fail closed instead of
    /// guessing from a substring search.
    /// </summary>
    internal static bool TryParsePriorServiceBinaryPath(
        string binaryPath, out string executablePath, out string prefsPath)
    {
        executablePath = null;
        prefsPath = null;
        if (!ServiceMode.TryParseCommandLineArguments(binaryPath, out var arguments)
            || arguments.Count is < 3 or > 4
            || !IsRootedWindowsPath(arguments[0])
            || !arguments[0].EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool sawService = false;
        string prefs = null;
        for (int i = 1; i < arguments.Count; i++)
        {
            string argument = arguments[i];
            if (argument.Equals(
                    ServiceMode.ServiceArgument, StringComparison.OrdinalIgnoreCase))
            {
                if (sawService)
                {
                    return false;
                }

                sawService = true;
            }
            else if (argument.Equals(
                    ServiceMode.PrefsArgument, StringComparison.OrdinalIgnoreCase))
            {
                if (prefs != null || i + 1 >= arguments.Count)
                {
                    return false;
                }

                prefs = arguments[++i];
            }
            else if (argument.StartsWith(
                    ServiceMode.PrefsArgument + "=", StringComparison.OrdinalIgnoreCase))
            {
                if (prefs != null)
                {
                    return false;
                }

                prefs = argument[(ServiceMode.PrefsArgument.Length + 1)..];
            }
            else
            {
                return false;
            }
        }

        if (!sawService || !IsRootedWindowsPath(prefs)
            || !Path.GetFileName(prefs).Equals(
                PortableApplication.SettingsFileName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        executablePath = arguments[0];
        prefsPath = prefs;
        return true;
    }

    private static bool IsRootedWindowsPath(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && path.Length >= 3
        && char.IsAsciiLetter(path[0])
        && path[1] == ':'
        && (path[2] == '\\' || path[2] == '/');

    /// <summary>
    /// Three-state preferences-change classification (pure for
    /// tests): <see cref="PrefsPathChange.Same"/> /
    /// <see cref="PrefsPathChange.Changed"/> only when the prior
    /// registration parses (see
    /// <see cref="TryParsePriorServiceBinaryPath"/>); anything else is
    /// <see cref="PrefsPathChange.Unknown"/>, which rollback treats
    /// as same. Previously a missing/unparseable prior --prefs was
    /// classified as changed, so rollback revoked the grant and
    /// cleared the flag the restarted prior service still needed.
    /// </summary>
    internal static PrefsPathChange ClassifyPrefsPathChange(
        string priorBinaryPath, string newPrefsPath)
    {
        if (string.IsNullOrWhiteSpace(newPrefsPath)
            || !TryParsePriorServiceBinaryPath(
                priorBinaryPath, out _, out string priorPrefsPath))
        {
            return PrefsPathChange.Unknown;
        }

        return ServiceMode.PathsEqual(priorPrefsPath, newPrefsPath)
            ? PrefsPathChange.Same
            : PrefsPathChange.Changed;
    }

    // A captured DACL is restorable only when it has a DACL section
    // and Windows can convert the SDDL back into a security
    // descriptor; a non-empty garbage string captured from a failed
    // query must not count as a complete capture that rollback then
    // cannot apply.
    private static bool IsRestorableDaclSddl(string sddl)
    {
        if (!ServiceMode.HasDaclSection(sddl))
        {
            return false;
        }

        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                sddl, 1 /* SDDL_REVISION_1 */, out IntPtr descriptor, out _)
            || descriptor == IntPtr.Zero)
        {
            return false;
        }

        LocalFree(descriptor);
        return true;
    }

    /// <summary>
    /// Whether the prior install state was captured completely enough
    /// to change anything. A repair/reinstall must capture both the
    /// prior registration (binary path) and the prior DACL before it
    /// stops or reconfigures the service: without them a later
    /// failure cannot be rolled back, the DACL overwrite would
    /// silently drop the installing user's entry, and the install
    /// could still report success over a half-changed registration.
    /// The captures must also be parseable/restorable -- the binary
    /// path as a service registration with executable and preferences
    /// (see <see cref="TryParsePriorServiceBinaryPath"/>) and the
    /// DACL SDDL convertible back into a descriptor -- or rollback
    /// would restore garbage. A capture failure therefore aborts the
    /// install before any change. A fresh install has no prior state
    /// to capture.
    /// </summary>
    internal static bool HasCompletePriorInstallCapture(
        bool created, string priorBinaryPath, string priorDaclSddl) =>
        ClassifyPriorInstallCapture(created, priorBinaryPath, priorDaclSddl)
            == PriorInstallCaptureStatus.Complete;

    /// <summary>
    /// Why a prior-install capture is (in)complete, distinguishing a
    /// transient SCM/security query failure (nothing captured; a
    /// retry may succeed) from a registration or DACL that was read
    /// but is malformed or not in a form this product wrote (retrying
    /// the repair can never succeed; the service must be uninstalled
    /// and installed again). Pure for tests apart from the DACL
    /// restorability conversion.
    /// </summary>
    internal enum PriorInstallCaptureStatus
    {
        Complete,
        RegistrationUnreadable,
        RegistrationMalformed,
        SecurityDescriptorUnreadable,
        SecurityDescriptorMalformed,
    }

    internal static PriorInstallCaptureStatus ClassifyPriorInstallCapture(
        bool created, string priorBinaryPath, string priorDaclSddl)
    {
        if (created)
        {
            return PriorInstallCaptureStatus.Complete;
        }

        if (string.IsNullOrWhiteSpace(priorBinaryPath))
        {
            return PriorInstallCaptureStatus.RegistrationUnreadable;
        }

        if (!TryParsePriorServiceBinaryPath(priorBinaryPath, out _, out _))
        {
            return PriorInstallCaptureStatus.RegistrationMalformed;
        }

        if (string.IsNullOrWhiteSpace(priorDaclSddl))
        {
            return PriorInstallCaptureStatus.SecurityDescriptorUnreadable;
        }

        return IsRestorableDaclSddl(priorDaclSddl)
            ? PriorInstallCaptureStatus.Complete
            : PriorInstallCaptureStatus.SecurityDescriptorMalformed;
    }

    /// <summary>
    /// The UseService value an install rollback must write back, or
    /// null to leave the flag this install wrote (true) in place (pure
    /// for tests). A known prior value is restored exactly. An unknown
    /// prior value (missing/corrupt/locked preferences at capture
    /// time) is normally undone to false, so a failed install does not
    /// leave service mode enabled -- except when the prior service was
    /// running on the same preferences file: rollback restarts that
    /// service, and writing false would make the restarted monitor
    /// stop itself and leave the lock screen uncovered, so the true
    /// this install wrote is kept to match the restart. An unknown
    /// preferences change is treated as same for the same reason.
    /// </summary>
    internal static bool? RollbackUseServiceValue(
        bool? priorUseService, bool wasRunning, bool prefsPathChanged) =>
        RollbackUseServiceValue(
            priorUseService, wasRunning,
            prefsPathChanged ? PrefsPathChange.Changed : PrefsPathChange.Same);

    internal static bool? RollbackUseServiceValue(
        bool? priorUseService, bool wasRunning, PrefsPathChange prefsPathChange)
    {
        if (priorUseService.HasValue)
        {
            return priorUseService.Value;
        }

        return wasRunning && prefsPathChange != PrefsPathChange.Changed
            ? null
            : false;
    }

    private static string QueryServiceBinaryPath(IntPtr service)
    {
        _ = QueryServiceConfigW(service, IntPtr.Zero, 0, out uint needed);
        if (needed == 0)
        {
            return null;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!QueryServiceConfigW(service, buffer, needed, out _))
            {
                return null;
            }

            var config = Marshal.PtrToStructure<QUERY_SERVICE_CONFIGW>(buffer);
            return Marshal.PtrToStringUni(config.lpBinaryPathName);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static bool IsServiceRunning(IntPtr service) =>
        QueryServiceStatus(service, out SERVICE_STATUS status)
        && status.dwCurrentState != SERVICE_STOPPED;

    internal static int Install(
        string prefsPath, string userSid, int callerPid = 0, long callerStartTicks = 0)
    {
        if (!ServiceMode.TryValidatePrefsPath(
                prefsPath,
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                out string validatedPrefs))
        {
            Log("Refusing to install the service: the preferences path is invalid.");
            return 1;
        }

        prefsPath = validatedPrefs;
        if (!string.IsNullOrEmpty(userSid) && !ServiceMode.IsValidUserSid(userSid))
        {
            Log("Refusing to install the service: the user SID is invalid.");
            return 1;
        }

        if (!IsElevated())
        {
            Log("Service install needs administrator approval; run it from Settings so Windows can ask once.");
            return 1;
        }

        if (GPOWrapper.GetConfiguredMwbAllowServiceModeValue() == GpoRuleConfigured.Disabled)
        {
            Log("Refusing to install the service: service mode is disabled by policy.");
            return 1;
        }

        string executablePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executablePath) || !File.Exists(executablePath))
        {
            Log("Cannot determine the service executable path.");
            return 1;
        }

        if (!File.Exists(prefsPath))
        {
            Log($"Cannot install the service: preferences file not found: {prefsPath}");
            return 1;
        }

        string binaryPath = ServiceMode.BuildServiceBinaryPath(executablePath, prefsPath);
        var sweepExclusions = SweepExclusions(callerPid, callerStartTicks);

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == IntPtr.Zero)
        {
            Log($"Cannot open the service control manager: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            return 1;
        }

        try
        {
            // WRITE_DAC is required for SetServiceObjectSecurity when updating an
            // already installed service; without it the DACL update is denied.
            // READ_CONTROL is required to read the existing DACL back (to
            // preserve its user entry and to roll back to it); without it
            // that query is denied and preservation silently never happens.
            IntPtr service = OpenServiceW(scm, ServiceMode.ServiceName,
                SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG | SERVICE_CHANGE_CONFIG | SERVICE_STOP
                | SERVICE_START | WRITE_DAC | READ_CONTROL);
            bool created = false;
            if (service == IntPtr.Zero)
            {
                int openError = Marshal.GetLastWin32Error();
                if (openError != ErrorServiceDoesNotExist)
                {
                    Log($"Cannot open the existing service: {new Win32Exception(openError).Message}");
                    return 1;
                }

                service = CreateServiceW(scm, ServiceMode.ServiceName, ServiceMode.ServiceDisplayName,
                    SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS, SERVICE_AUTO_START, SERVICE_ERROR_NORMAL,
                    binaryPath, null, IntPtr.Zero, null, null, null);
                if (service == IntPtr.Zero)
                {
                    Log($"Cannot create the service: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                    return 1;
                }

                created = true;
            }

            try
            {
                // Capture the prior state before changing anything, so a
                // failure part-way can be rolled back (see
                // PlanInstallRollback) instead of leaving a half-installed
                // auto-start service, a reconfigured-but-stopped repair,
                // or a UseService flag that disagrees with the result the
                // user was shown. The existing DACL is captured once and
                // the preserved user SID is extracted from that capture:
                // the SID is resolved exactly once for the whole install.
                string priorBinaryPath = created ? null : QueryServiceBinaryPath(service);
                string priorDaclSddl = created
                    ? null
                    : TryGetExistingServiceSecurityDescriptor(service);
                bool wasRunning = !created && IsServiceRunning(service);
                ReadRegistryMirror(out string priorRegistryExe, out string priorRegistryPrefs);
                bool? priorUseService = PortableSettingsStore.TryReadUseService(prefsPath);
                // Three-state: an unparseable prior registration is
                // Unknown, not Changed, and rollback treats it as same
                // (no grant revoke, no flag clear on a guess). In
                // practice the capture check below aborts a repair
                // whose prior registration does not parse, so Unknown
                // here is the fresh-install case.
                PrefsPathChange prefsPathChange =
                    ClassifyPrefsPathChange(priorBinaryPath, prefsPath);
                if (!created && prefsPathChange == PrefsPathChange.Unknown)
                {
                    Log("The prior service registration does not parse as a "
                        + "registration this product wrote; treating the "
                        + "preferences path as unchanged for rollback.");
                }

                PriorInstallCaptureStatus captureStatus =
                    ClassifyPriorInstallCapture(
                        created, priorBinaryPath, priorDaclSddl);
                if (captureStatus != PriorInstallCaptureStatus.Complete)
                {
                    // Repair/reinstall without a restorable prior
                    // registration or DACL: nothing has been changed
                    // yet (the service was not even stopped), and
                    // proceeding would overwrite state that a later
                    // failure could not roll back -- or silently drop
                    // the installing user's DACL entry while reporting
                    // success. Abort before any change instead. The
                    // guidance differs by cause: a transient query
                    // failure may clear on retry, but a malformed
                    // registration/descriptor will fail every repair
                    // identically, so only uninstall + install helps.
                    // (Service log text is English-only, like the rest
                    // of this file; no translation keys.)
                    bool malformed = captureStatus
                        is PriorInstallCaptureStatus.RegistrationMalformed
                        or PriorInstallCaptureStatus.SecurityDescriptorMalformed;
                    string subject = captureStatus
                        is PriorInstallCaptureStatus.SecurityDescriptorUnreadable
                        or PriorInstallCaptureStatus.SecurityDescriptorMalformed
                            ? "security descriptor"
                            : "registration";
                    Log(malformed
                        ? "The existing service " + subject
                            + " is malformed or not in a form this product "
                            + "wrote, so it cannot be captured for rollback; "
                            + "leaving it unchanged and aborting the install. "
                            + "Retrying the repair will not help: uninstall "
                            + "the service, then install it again."
                        : "Cannot capture a restorable prior service "
                            + subject
                            + "; leaving it unchanged and aborting the install "
                            + "so it can be rolled back safely. Retry the repair, "
                            + "or uninstall and install again.");
                    return 1;
                }

                bool configChanged = created;
                bool registryWritten = false;
                bool flagWritten = false;
                bool prefsGranted = false;

                int RollbackInstall(string reason)
                {
                    var steps = PlanInstallRollback(
                        created, configChanged, registryWritten, flagWritten,
                        prefsGranted, prefsPathChange, wasRunning,
                        priorBinaryPath != null, priorDaclSddl != null);
                    Log($"Service install failed ({reason}); rolling back: {steps}.");
                    try
                    {
                        if (steps.HasFlag(InstallRollbackSteps.StopService)
                            && !StopServiceAndWait(service))
                        {
                            Log("Rollback: the service did not stop; continuing best-effort.");
                        }

                        if (steps.HasFlag(InstallRollbackSteps.DeleteService)
                            && !DeleteService(service))
                        {
                            Log("Rollback: cannot delete the partially installed service: "
                                + new Win32Exception(Marshal.GetLastWin32Error()).Message);
                        }

                        if (steps.HasFlag(InstallRollbackSteps.RestoreRegistration)
                            && !ChangeServiceConfigW(service, SERVICE_WIN32_OWN_PROCESS,
                                SERVICE_AUTO_START, SERVICE_ERROR_NORMAL, priorBinaryPath,
                                null, IntPtr.Zero, null, null, null,
                                ServiceMode.ServiceDisplayName))
                        {
                            Log("Rollback: cannot restore the prior service registration: "
                                + new Win32Exception(Marshal.GetLastWin32Error()).Message);
                        }

                        if (steps.HasFlag(InstallRollbackSteps.RestoreDacl)
                            && !ApplySecurityDescriptor(service, priorDaclSddl))
                        {
                            Log("Rollback: cannot restore the prior service DACL.");
                        }

                        if (steps.HasFlag(InstallRollbackSteps.RestoreRegistryMirror))
                        {
                            // Only undo our own mirror write: if a
                            // concurrent install has since written its
                            // own values, restoring over them would break
                            // that install instead.
                            ReadRegistryMirror(
                                out string currentRegistryExe, out string currentRegistryPrefs);
                            if (string.Equals(currentRegistryExe, executablePath,
                                    StringComparison.OrdinalIgnoreCase)
                                && string.Equals(currentRegistryPrefs, prefsPath,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                RestoreRegistryMirror(priorRegistryExe, priorRegistryPrefs);
                            }
                            else
                            {
                                Log("Rollback: registry mirror changed since install; leaving it.");
                            }
                        }

                        if (steps.HasFlag(InstallRollbackSteps.RestoreUseServiceFlag))
                        {
                            // Likewise, only undo the flag value we wrote
                            // (true): a value changed since is someone
                            // else's explicit choice, not ours to revert.
                            // An unknown prior value is not blindly
                            // restored to false either: when the prior
                            // service was running on this preferences
                            // file, rollback restarts it below, and a
                            // false flag would make the restarted monitor
                            // stop itself (see RollbackUseServiceValue).
                            bool? rollbackFlag = RollbackUseServiceValue(
                                priorUseService, wasRunning, prefsPathChange);
                            if (rollbackFlag.HasValue
                                && PortableSettingsStore.TryReadUseService(prefsPath) == true
                                && !WriteUseServiceFlag(prefsPath, rollbackFlag.Value))
                            {
                                Log("Rollback: cannot restore the prior service mode flag.");
                            }
                        }

                        if (steps.HasFlag(InstallRollbackSteps.RevokePrefsGrant))
                        {
                            RevokePrefsAccess(prefsPath, userSid);
                        }

                        if (steps.HasFlag(InstallRollbackSteps.RestartService)
                            && !StartServiceAndWait(service))
                        {
                            Log("Rollback: the prior service could not be restarted; "
                                + "service mode needs a manual start or repair.");
                        }
                    }
                    catch (Exception e)
                    {
                        // Rollback is best-effort and must never mask the
                        // original failure with an exception of its own.
                        Log("Rollback failed: " + e.Message);
                    }

                    return 1;
                }

                try
                {
                    // A SYSTEM settings window cannot name the interactive
                    // user; preserve the existing DACL's user entry (repair)
                    // or resolve the session user (fresh install) instead of
                    // failing or dropping the user's start/stop rights.
                    // Resolved once here; every later step (DACL, prefs
                    // ACLs, rollback revoke) uses this same SID.
                    userSid = ResolveEffectiveUserSid(
                        userSid, priorDaclSddl,
                        existingDaclKnown: created || priorDaclSddl != null);

                    if (!created)
                    {
                        // Stop a running monitor first so it cannot keep launching
                        // instances from the old preferences path while the
                        // registration changes. If it will not stop, change
                        // nothing and report the failure instead of a false success.
                        if (!StopServiceAndWait(service))
                        {
                            Log("The running service did not stop; its registration was left unchanged.");
                            return 1;
                        }

                        TerminateOrphanedServiceChildren(null, sweepExclusions);
                        if (!ChangeServiceConfigW(service, SERVICE_WIN32_OWN_PROCESS, SERVICE_AUTO_START,
                            SERVICE_ERROR_NORMAL, binaryPath, null, IntPtr.Zero, null, null, null,
                            ServiceMode.ServiceDisplayName))
                        {
                            int error = Marshal.GetLastWin32Error();
                            Log(error == ErrorServiceMarkedForDelete
                                ? "The previous service is still being deleted. Restart the computer and install again."
                                : $"Cannot update the service registration: {new Win32Exception(error).Message}");
                            // The registration is unchanged but the service
                            // was stopped for the attempt: restart it if it
                            // had been running.
                            return RollbackInstall("registration update failed");
                        }

                        configChanged = true;
                    }

                    if (!ApplyServiceConfiguration(service, userSid))
                    {
                        Log("The service registration was written but its configuration "
                            + "(description, failure actions or security) could not be applied; "
                            + "not starting it.");
                        return RollbackInstall("service configuration failed");
                    }

                    Log(created
                        ? $"Service installed: \"{binaryPath}\""
                        : $"Service registration updated: \"{binaryPath}\"");

                    GrantPrefsAccess(prefsPath, userSid);
                    prefsGranted = true;
                    WriteRegistryMirror(executablePath, prefsPath);
                    registryWritten = true;

                    // Persist UseService=true here, in the elevated process, before
                    // starting: the monitor stops itself if the flag is off, and
                    // the settings window may no longer exist to save it.
                    if (!WriteUseServiceFlag(prefsPath, enabled: true))
                    {
                        Log("The service is registered but the service mode flag could not be "
                            + "written to the preferences; not starting it.");
                        return RollbackInstall("service mode flag write failed");
                    }

                    flagWritten = true;

                    // Start it now instead of depending on a later interactive
                    // launch or reboot to bring service mode up.
                    if (!StartServiceAndWait(service))
                    {
                        Log("The service is registered and enabled but could not be started.");
                        return RollbackInstall("service start failed");
                    }

                    return 0;
                }
                catch (Exception e)
                {
                    Log("Service install failed unexpectedly: " + e);
                    return RollbackInstall("unexpected failure");
                }
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    internal static int Uninstall(
        string prefsPath, string userSid = null, int callerPid = 0, long callerStartTicks = 0)
    {
        if (!IsElevated())
        {
            Log("Service uninstall needs administrator approval; run it from Settings so Windows can ask once.");
            return 1;
        }

        var sweepExclusions = SweepExclusions(callerPid, callerStartTicks);

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == IntPtr.Zero)
        {
            Log($"Cannot open the service control manager: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            return 1;
        }

        try
        {
            IntPtr service = OpenServiceW(scm, ServiceMode.ServiceName,
                SERVICE_STOP | SERVICE_DELETE | SERVICE_QUERY_STATUS | READ_CONTROL);
            if (service == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                if (error == ErrorServiceDoesNotExist)
                {
                    Log("The service is not installed.");
                    TerminateOrphanedServiceChildren(null, sweepExclusions);
                    return FinishUninstall(
                        prefsPath, ResolveEffectiveUserSid(userSid, IntPtr.Zero));
                }

                Log($"Cannot open the service: {new Win32Exception(error).Message}");
                return 1;
            }

            // Capture the user whose prefs ACL grants must be revoked
            // before the registration (and its DACL) is deleted; a SYSTEM
            // settings window cannot name that user itself.
            userSid = ResolveEffectiveUserSid(userSid, service);

            try
            {
                // If the monitor will not stop, do not delete the registration
                // under it and do not report a false success.
                if (!StopServiceAndWait(service))
                {
                    Log("The service did not stop; it was not removed.");
                    return 1;
                }

                // The stopping monitor terminates the instances it launched;
                // sweep any orphaned SYSTEM instance of this executable it no
                // longer owned as well, whatever preferences path it was
                // launched with -- but never the settings window that asked
                // for the uninstall or its ancestors.
                TerminateOrphanedServiceChildren(null, sweepExclusions);
                if (!DeleteService(service))
                {
                    Log($"Cannot delete the service: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                    return 1;
                }

                Log("The service was removed. Preferences and logs were kept.");
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }

        return FinishUninstall(prefsPath, userSid);
    }

    private static int FinishUninstall(string prefsPath, string userSid)
    {
        RemoveRegistryMirror();
        if (!string.IsNullOrEmpty(prefsPath))
        {
            // Persist UseService=false here too: the settings window that
            // asked may already be gone, and a stale true would make the next
            // interactive launch chase a service that no longer exists.
            // Write before revoking ACLs: the write uses (and may create)
            // the .lock file, which the revoke must then include.
            bool flagCleared = !File.Exists(prefsPath)
                || WriteUseServiceFlag(prefsPath, enabled: false);
            RevokePrefsAccess(prefsPath, userSid);
            if (!flagCleared)
            {
                Log("The service was removed but the service mode flag could not be "
                    + "cleared in the preferences.");
                return 1;
            }
        }

        return 0;
    }

    /// <summary>
    /// Resolves the user SID a maintenance command should grant (install)
    /// or revoke (uninstall) access for, under the evidence rule in
    /// <see cref="ServiceMode.ResolveEffectiveUserSid"/>: a valid supplied
    /// SID (the settings window's own user) wins; otherwise the existing
    /// DACL's exact entry is preserved; the interactive session user is
    /// only a fallback when the DACL has no per-user entry or already
    /// carries an allow ACE for them. Ambiguous exact entries or a DACL
    /// modified for another user must not hand access to whoever happens
    /// to be signed in now, and an unreadable DACL proves nothing, so
    /// both yield null (no per-user entry) instead of guessing.
    /// </summary>
    private static string ResolveEffectiveUserSid(string userSid, IntPtr existingService)
    {
        if (existingService == IntPtr.Zero)
        {
            // No existing service: no DACL entries to preserve or clash.
            return ResolveEffectiveUserSid(userSid, null, existingDaclKnown: true);
        }

        string existingDaclSddl =
            TryGetExistingServiceSecurityDescriptor(existingService);
        return ResolveEffectiveUserSid(
            userSid, existingDaclSddl,
            existingDaclKnown: existingDaclSddl != null);
    }

    // Single-resolution variant: the caller captured the existing DACL
    // once (install also needs it for rollback) and the SID is resolved
    // from that capture, rather than querying the service again.
    private static string ResolveEffectiveUserSid(
        string userSid, string existingDaclSddl, bool existingDaclKnown)
    {
        if (ServiceMode.IsValidUserSid(userSid))
        {
            return userSid.Trim();
        }

        // Only look the session user up when the evidence rule could
        // actually use them: no exact DACL entry to preserve and a
        // readable DACL to judge entries from.
        string existing = existingDaclKnown
            ? ServiceMode.ExtractUserSidFromSecurityDescriptor(existingDaclSddl)
            : null;
        string session = existing == null && existingDaclKnown
            ? TryGetInteractiveSessionUserSid()
            : null;
        string resolved = ServiceMode.ResolveEffectiveUserSid(
            userSid, existingDaclSddl, session, existingDaclKnown);
        if (resolved == null)
        {
            Log("Could not determine a user SID that may safely be granted "
                + "service access (existing DACL entry ambiguous, denied, "
                + "empty, modified for another user, or unreadable); "
                + "continuing without a per-user service DACL entry.");
        }
        else if (existing != null)
        {
            Log("Preserving the existing service DACL user entry for the "
                + "maintenance operation.");
        }
        else
        {
            Log("Using the interactive session user's SID for the maintenance operation.");
        }

        return resolved;
    }

    // The existing service DACL in SDDL form, or null. The handle must
    // carry READ_CONTROL or the query is denied.
    private static string TryGetExistingServiceSecurityDescriptor(IntPtr service)
    {
        _ = QueryServiceObjectSecurity(
            service, DACL_SECURITY_INFORMATION, IntPtr.Zero, 0, out uint needed);
        if (needed == 0)
        {
            return null;
        }

        IntPtr descriptor = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!QueryServiceObjectSecurity(
                    service, DACL_SECURITY_INFORMATION, descriptor, needed, out _))
            {
                return null;
            }

            if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(
                    descriptor, 1 /* SDDL_REVISION_1 */, DACL_SECURITY_INFORMATION,
                    out IntPtr sddlPointer, out _))
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUni(sddlPointer);
            }
            finally
            {
                LocalFree(sddlPointer);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(descriptor);
        }
    }

    /// <summary>
    /// The user signed in to the active console session, or null. Tries
    /// <c>WTSQueryUserToken</c> first (works when this process is SYSTEM),
    /// then the session's explorer.exe token owner (works from the
    /// elevated maintenance process, which is an admin token and cannot
    /// use WTSQueryUserToken).
    /// </summary>
    private static string TryGetInteractiveSessionUserSid()
    {
        uint sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == 0xFFFFFFFF)
        {
            return null;
        }

        IntPtr token = IntPtr.Zero;
        try
        {
            if (WTSQueryUserToken(sessionId, out token) && token != IntPtr.Zero)
            {
                using var identity = new WindowsIdentity(token);
                string sid = identity.User?.Value;
                if (ServiceMode.IsValidUserSid(sid))
                {
                    return sid;
                }
            }
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception
            or NotSupportedException or System.Security.SecurityException
            or ArgumentException)
        {
            // Fall through to the explorer token.
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }
        }

        foreach (var process in Process.GetProcessesByName("explorer"))
        {
            using (process)
            {
                try
                {
                    if ((uint)process.SessionId != sessionId)
                    {
                        continue;
                    }

                    string sid = TryGetProcessUserSid(process.Id);
                    if (ServiceMode.IsValidUserSid(sid))
                    {
                        return sid;
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception
                    or NotSupportedException)
                {
                    // Process exited while inspecting.
                }
            }
        }

        return null;
    }

    internal static string TryGetProcessUserSid(int processId)
    {
        IntPtr process = OpenProcess(0x0400 /* PROCESS_QUERY_INFORMATION */, false, (uint)processId);
        if (process == IntPtr.Zero)
        {
            return null;
        }

        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(process, 0x0008 /* TOKEN_QUERY */, ref token)
                || token == IntPtr.Zero)
            {
                return null;
            }

            _ = GetTokenInformation(token, 1 /* TokenUser */, IntPtr.Zero, 0, out int needed);
            if (needed <= 0)
            {
                return null;
            }

            IntPtr buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (!GetTokenInformation(token, 1, buffer, needed, out _))
                {
                    return null;
                }

                // TOKEN_USER { SID_AND_ATTRIBUTES { PSID Sid; DWORD Attributes; } }
                IntPtr sidPointer = Marshal.ReadIntPtr(buffer);
                return sidPointer == IntPtr.Zero
                    ? null
                    : new SecurityIdentifier(sidPointer).Value;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException
            or Win32Exception or NotSupportedException)
        {
            return null;
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }

            CloseHandle(process);
        }
    }

    /// <summary>
    /// True only when the process token is elevated (TokenElevation). An
    /// unreadable token is not elevated: callers that spare processes on
    /// the word of a maintenance command line must fail closed.
    /// </summary>
    private static bool TryIsProcessElevated(int processId)
    {
        IntPtr process = OpenProcess(0x0400 /* PROCESS_QUERY_INFORMATION */, false, (uint)processId);
        if (process == IntPtr.Zero)
        {
            return false;
        }

        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(process, 0x0008 /* TOKEN_QUERY */, ref token)
                || token == IntPtr.Zero)
            {
                return false;
            }

            // TOKEN_ELEVATION { DWORD TokenIsElevated; } (class 20).
            IntPtr buffer = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                return GetTokenInformation(token, 20, buffer, sizeof(int), out _)
                    && Marshal.ReadInt32(buffer) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException
            or Win32Exception or NotSupportedException)
        {
            return false;
        }
        finally
        {
            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }

            CloseHandle(process);
        }
    }

    /// <summary>
    /// Applies description, failure actions and the service DACL. Returns false
    /// (and logs which part) when any of it fails, so install never reports a
    /// false success for a half-configured service.
    /// </summary>
    private static bool ApplyServiceConfiguration(IntPtr service, string userSid)
    {
        bool ok = true;
        // Description shown in services.msc.
        IntPtr description = Marshal.StringToHGlobalUni(ServiceMode.ServiceDescription);
        try
        {
            var info = new SERVICE_DESCRIPTION { lpDescription = description };
            IntPtr buffer = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_DESCRIPTION>());
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                if (!ChangeServiceConfig2W(service, SERVICE_CONFIG_DESCRIPTION, buffer))
                {
                    Log($"Cannot set the service description: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                    ok = false;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(description);
        }

        // Restart twice on failure, then leave it stopped; reset the counter daily.
        var actions = new[]
        {
            new SC_ACTION { Type = 1 /* SC_ACTION_RESTART */, Delay = 60_000 },
            new SC_ACTION { Type = 1, Delay = 60_000 },
            new SC_ACTION { Type = 0 /* SC_ACTION_NONE */, Delay = 0 },
        };
        int actionsSize = Marshal.SizeOf<SC_ACTION>() * actions.Length;
        IntPtr actionsBuffer = Marshal.AllocHGlobal(actionsSize);
        try
        {
            for (int i = 0; i < actions.Length; i++)
            {
                Marshal.StructureToPtr(actions[i], actionsBuffer + i * Marshal.SizeOf<SC_ACTION>(), false);
            }

            var failure = new SERVICE_FAILURE_ACTIONS
            {
                dwResetPeriod = 86_400,
                lpRebootMsg = null,
                lpCommand = null,
                cActions = (uint)actions.Length,
                lpsaActions = actionsBuffer,
            };
            IntPtr buffer = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_FAILURE_ACTIONS>());
            try
            {
                Marshal.StructureToPtr(failure, buffer, false);
                if (!ChangeServiceConfig2W(service, SERVICE_CONFIG_FAILURE_ACTIONS, buffer))
                {
                    Log($"Cannot set the service failure actions: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                    ok = false;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(actionsBuffer);
        }

        // Also run the failure actions when the service reports SERVICE_STOPPED
        // with a nonzero exit code (an unexpected monitor failure), not only on
        // a hard crash.
        var failureFlag = new SERVICE_FAILURE_ACTIONS_FLAG { fFailureActionsOnNonCrashFailures = true };
        IntPtr flagBuffer = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_FAILURE_ACTIONS_FLAG>());
        try
        {
            Marshal.StructureToPtr(failureFlag, flagBuffer, false);
            if (!ChangeServiceConfig2W(service, SERVICE_CONFIG_FAILURE_ACTIONS_FLAG, flagBuffer))
            {
                Log($"Cannot set the service failure-actions flag: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                ok = false;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(flagBuffer);
        }

        return ApplyServiceSecurity(service, userSid) && ok;
    }

    /// <summary>
    /// The SID that may be spliced into the service DACL (pure for tests):
    /// exactly the SID the maintenance command resolved once
    /// (<see cref="ResolveEffectiveUserSid"/> -- supplied user, preserved
    /// DACL entry, or interactive session user), trimmed, or null when it
    /// is not a valid user SID. There is no second, implicit resolution
    /// here: re-resolving at DACL time could silently substitute a
    /// different subject (the session user found by a second scan, or the
    /// elevated administrator account running this process) for the user
    /// the operation was authorised for, granting that account start/stop
    /// rights and preferences ACLs instead. A null result simply means
    /// the DACL has no per-user entry.
    /// </summary>
    internal static string ResolveServiceSecuritySid(string userSid)
    {
        string trimmed = userSid?.Trim();
        return ServiceMode.IsValidUserSid(trimmed) ? trimmed : null;
    }

    private static bool ApplyServiceSecurity(IntPtr service, string userSid) =>
        ApplySecurityDescriptor(
            service,
            ServiceMode.BuildSecurityDescriptor(ResolveServiceSecuritySid(userSid)));

    private static bool ApplySecurityDescriptor(IntPtr service, string sddl)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out IntPtr descriptor, out _))
        {
            Log($"Cannot create the service security descriptor: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            return false;
        }

        try
        {
            if (!SetServiceObjectSecurity(service, DACL_SECURITY_INFORMATION, descriptor))
            {
                Log($"Cannot set the service security: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                return false;
            }

            return true;
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    private static bool StopServiceAndWait(IntPtr service)
    {
        if (!ControlService(service, SERVICE_CONTROL_STOP, out SERVICE_STATUS status))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == ErrorServiceNotActive)
            {
                return true;
            }

            Log($"Cannot stop the service: {new Win32Exception(error).Message}");
            return false;
        }

        // Outlast the monitor's stop waitHint (30 s) so a slow but healthy
        // stop is not reported as a failure.
        for (int i = 0; i < 80; i++)
        {
            if (!QueryServiceStatus(service, out status))
            {
                Log($"Cannot query the service state: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                return false;
            }

            if (status.dwCurrentState == SERVICE_STOPPED)
            {
                return true;
            }

            Thread.Sleep(500);
        }

        Log("The service did not stop within 40 seconds.");
        return false;
    }

    private static bool StartServiceAndWait(IntPtr service)
    {
        if (!StartServiceW(service, 0, null))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != ErrorServiceAlreadyRunning)
            {
                Log($"Cannot start the service: {new Win32Exception(error).Message}");
                return false;
            }
        }

        for (int i = 0; i < 60; i++)
        {
            if (!QueryServiceStatus(service, out SERVICE_STATUS status))
            {
                Log($"Cannot query the service state: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                return false;
            }

            if (status.dwCurrentState == SERVICE_RUNNING)
            {
                Log("Service started.");
                return true;
            }

            if (status.dwCurrentState == SERVICE_STOPPED)
            {
                Log("The service stopped again immediately after starting "
                    + $"(exit code {status.dwServiceSpecificExitCode}).");
                return false;
            }

            Thread.Sleep(500);
        }

        Log("The service did not reach the running state within 30 seconds.");
        return false;
    }

    private static void WriteRegistryMirror(string executablePath, string prefsPath)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(ServiceMode.RegistryKeyPath, writable: true);
            key?.SetValue(ServiceMode.RegistryExeValue, executablePath, RegistryValueKind.String);
            key?.SetValue(ServiceMode.RegistryPrefsValue, prefsPath, RegistryValueKind.String);
        }
        catch (Exception e)
        {
            Log("Cannot write the service registry mirror: " + e.Message);
        }
    }

    private static void ReadRegistryMirror(out string executablePath, out string prefsPath)
    {
        executablePath = null;
        prefsPath = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                ServiceMode.RegistryKeyPath, writable: false);
            executablePath = key?.GetValue(ServiceMode.RegistryExeValue) as string;
            prefsPath = key?.GetValue(ServiceMode.RegistryPrefsValue) as string;
        }
        catch (Exception e)
        {
            Log("Cannot read the service registry mirror: " + e.Message);
        }
    }

    // Restores the registry mirror captured before an install, deleting
    // values (or the whole key) that did not exist before it.
    private static void RestoreRegistryMirror(string executablePath, string prefsPath)
    {
        try
        {
            if (executablePath == null && prefsPath == null)
            {
                RemoveRegistryMirror();
                return;
            }

            using var key = Registry.LocalMachine.CreateSubKey(
                ServiceMode.RegistryKeyPath, writable: true);
            if (key == null)
            {
                return;
            }

            if (executablePath == null)
            {
                key.DeleteValue(ServiceMode.RegistryExeValue, throwOnMissingValue: false);
            }
            else
            {
                key.SetValue(
                    ServiceMode.RegistryExeValue, executablePath, RegistryValueKind.String);
            }

            if (prefsPath == null)
            {
                key.DeleteValue(ServiceMode.RegistryPrefsValue, throwOnMissingValue: false);
            }
            else
            {
                key.SetValue(
                    ServiceMode.RegistryPrefsValue, prefsPath, RegistryValueKind.String);
            }
        }
        catch (Exception e)
        {
            Log("Cannot restore the service registry mirror: " + e.Message);
        }
    }

    private static void RemoveRegistryMirror()
    {
        try
        {
            Registry.LocalMachine.DeleteSubKeyTree(ServiceMode.RegistryKeyPath, throwOnMissingSubKey: false);
        }
        catch (Exception e)
        {
            Log("Cannot remove the service registry mirror: " + e.Message);
        }
    }

    // Rights SYSTEM needs on the preferences *folder itself* to atomically
    // replace the prefs file (create temp, replace, delete temp/backup).
    // Deliberately not Modify and not inheriting: the old grant gave SYSTEM
    // and the installing user Modify over the whole portable folder including
    // the executable, which a compromised SYSTEM instance could then replace.
    private const FileSystemRights PrefsDirectoryRights =
        FileSystemRights.CreateFiles | FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes
        | FileSystemRights.Traverse | FileSystemRights.Synchronize;

    /// <summary>
    /// The SYSTEM instances must replace the prefs file (temp file + File.Replace) in the
    /// same folder the interactive copy uses, which may live under a user profile or a
    /// portable folder with restrictive ACLs. Grant the minimum: SYSTEM gets
    /// replace-capable rights on the folder itself (no inheritance, so the
    /// executable and other existing files are untouched), an inherit-only
    /// Modify for files created later (the temp/prefs/backup files a save
    /// produces), and Modify on the prefs/backup files themselves. The
    /// installing user only gets Modify on the prefs/backup files, so a prefs
    /// file created by SYSTEM stays editable interactively.
    /// </summary>
    private static void GrantPrefsAccess(string prefsPath, string userSid)
    {
        try
        {
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            SecurityIdentifier user = ParseUserSid(userSid);

            string directory = Path.GetDirectoryName(Path.GetFullPath(prefsPath));
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                var directoryInfo = new DirectoryInfo(directory);
                DirectorySecurity security = directoryInfo.GetAccessControl();
                // Drop the legacy whole-folder Modify grant if an earlier
                // version left one, so repairing an install also narrows it.
                RemoveLegacyFolderGrant(security, systemSid);
                RemoveLegacyFolderGrant(security, user);
                security.AddAccessRule(new FileSystemAccessRule(systemSid, PrefsDirectoryRights,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.Modify,
                    InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly,
                    AccessControlType.Allow));
                directoryInfo.SetAccessControl(security);
            }

            // Includes the .lock: a lock file created by SYSTEM without a
            // user grant (or vice versa) stalls every later save. Create it
            // now if needed so it receives the grants even on first install
            // (the flag write below would otherwise create it afterwards,
            // owned by the elevated account). Reparse points are skipped:
            // never ACL the target of a planted link from an elevated
            // process.
            string lockPath = PortableSettingsStore.GetLockPath(prefsPath);
            if (!File.Exists(lockPath))
            {
                try
                {
                    using var created = new FileStream(
                        lockPath, FileMode.CreateNew, FileAccess.ReadWrite,
                        FileShare.ReadWrite | FileShare.Delete);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Raced with another writer creating it, or the folder
                    // is not writable; the loop below still ACLs it if it
                    // exists by then.
                }
            }

            foreach (string file in PrefsAccessFiles(prefsPath))
            {
                if (!File.Exists(file) || IsReparsePoint(file))
                {
                    continue;
                }

                var fileInfo = new FileInfo(file);
                FileSecurity security = fileInfo.GetAccessControl();
                security.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.Modify,
                    AccessControlType.Allow));
                if (user != null)
                {
                    security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.Modify,
                        AccessControlType.Allow));
                }

                fileInfo.SetAccessControl(security);
            }

            Log("Granted SYSTEM minimal access to the preferences folder and file.");
        }
        catch (Exception e)
        {
            // Not fatal: SYSTEM usually already has access. The service log will show
            // prefs read/write failures if this actually mattered.
            Log("Cannot adjust preferences folder ACL (continuing): " + e.Message);
        }
    }

    /// <summary>
    /// Removes the ACLs <see cref="GrantPrefsAccess"/> (and the legacy
    /// whole-folder grant) added, so uninstalling leaves no SYSTEM access
    /// behind in the portable folder. Best effort: inherited rights and rules
    /// that do not match ours exactly are left alone.
    /// </summary>
    private static void RevokePrefsAccess(string prefsPath, string userSid)
    {
        try
        {
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            SecurityIdentifier user = ParseUserSid(userSid);

            string directory = Path.GetDirectoryName(Path.GetFullPath(prefsPath));
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                var directoryInfo = new DirectoryInfo(directory);
                DirectorySecurity security = directoryInfo.GetAccessControl();
                RemoveLegacyFolderGrant(security, systemSid);
                RemoveLegacyFolderGrant(security, user);
                security.RemoveAccessRuleSpecific(new FileSystemAccessRule(
                    systemSid, PrefsDirectoryRights, InheritanceFlags.None,
                    PropagationFlags.None, AccessControlType.Allow));
                security.RemoveAccessRuleSpecific(new FileSystemAccessRule(
                    systemSid, FileSystemRights.Modify, InheritanceFlags.ObjectInherit,
                    PropagationFlags.InheritOnly, AccessControlType.Allow));
                directoryInfo.SetAccessControl(security);
            }

            foreach (string file in PrefsAccessFiles(prefsPath))
            {
                if (!File.Exists(file) || IsReparsePoint(file))
                {
                    continue;
                }

                var fileInfo = new FileInfo(file);
                FileSecurity security = fileInfo.GetAccessControl();
                security.RemoveAccessRuleSpecific(new FileSystemAccessRule(
                    systemSid, FileSystemRights.Modify, AccessControlType.Allow));
                if (user != null)
                {
                    security.RemoveAccessRuleSpecific(new FileSystemAccessRule(
                        user, FileSystemRights.Modify, AccessControlType.Allow));
                }

                fileInfo.SetAccessControl(security);
            }

            Log("Removed the service preferences ACL grants.");
        }
        catch (Exception e)
        {
            Log("Cannot remove the preferences ACL grants (continuing): " + e.Message);
        }
    }

    private static void RemoveLegacyFolderGrant(DirectorySecurity security, SecurityIdentifier sid)
    {
        if (sid == null)
        {
            return;
        }

        security.RemoveAccessRuleSpecific(new FileSystemAccessRule(
            sid, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
    }

    private static SecurityIdentifier ParseUserSid(string userSid)
    {
        if (!ServiceMode.IsValidUserSid(userSid))
        {
            return null;
        }

        try
        {
            return new SecurityIdentifier(userSid.Trim());
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ logging

    private static readonly object LogLock = new();

    internal static void Log(string message)
    {
        string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
            + " [" + Environment.ProcessId + "] " + message;
        Debug.WriteLine(line);
        lock (LogLock)
        {
            foreach (string path in LogCandidates())
            {
                try
                {
                    if (TryAppendLogLine(path, line))
                    {
                        return;
                    }
                }
                catch (Exception)
                {
                    // Try the next candidate; logging must never take the service down.
                }
            }
        }
    }

    /// <summary>
    /// Appends one log line without following a planted symlink/reparse point:
    /// the service runs as SYSTEM and the first candidate lives in the
    /// (user-writable) preferences folder, so a junction/symlink there must not
    /// redirect SYSTEM appends (or the rotation move) onto another file. The
    /// opened handle's final path is verified before writing, closing the
    /// check-then-open race as far as the filesystem allows.
    /// </summary>
    private static bool TryAppendLogLine(string path, string line)
    {
        string directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
        {
            return false;
        }

        Directory.CreateDirectory(directory);
        if (IsReparsePoint(directory) || IsReparsePoint(path))
        {
            return false;
        }

        if (File.Exists(path) && new FileInfo(path).Length >= 1024 * 1024)
        {
            string previous = path + ".previous";
            if (IsReparsePoint(previous))
            {
                File.Delete(previous);
            }

            File.Move(path, previous, overwrite: true);
        }

        using var stream = new FileStream(
            path, FileMode.Append, FileAccess.Write, FileShare.Read);
        if (!FinalPathEquals(stream, path))
        {
            return false;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
        stream.Write(bytes, 0, bytes.Length);
        return true;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            // Missing is fine (it will be created); anything else is treated
            // as unsafe by the caller's fallback to the next candidate only
            // when the path exists, which GetAttributes would have reported.
            return false;
        }
    }

    private static bool FinalPathEquals(FileStream stream, string expectedPath)
    {
        var builder = new StringBuilder(4096);
        uint length = GetFinalPathNameByHandleW(
            stream.SafeFileHandle.DangerousGetHandle(), builder, (uint)builder.Capacity, 0);
        if (length == 0 || length >= builder.Capacity)
        {
            // Cannot verify: refuse rather than write blind as SYSTEM. The
            // ProgramData candidate gets the same check; if both fail the
            // line still went to Debug output.
            return false;
        }

        string finalPath = builder.ToString();
        if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            finalPath = finalPath[4..];
        }

        return ServiceMode.PathsEqual(finalPath, Path.GetFullPath(expectedPath));
    }

    private static IEnumerable<string> LogCandidates()
    {
        if (!string.IsNullOrEmpty(_prefsPath))
        {
            string directory = Path.GetDirectoryName(_prefsPath);
            if (!string.IsNullOrEmpty(directory))
            {
                yield return Path.Combine(directory, "MouseWithoutBorders.service.log");
            }
        }

        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "MouseWithoutBorders", "MouseWithoutBorders.service.log");
    }

    // ------------------------------------------------------- desktop bridging

    /// <summary>
    /// Launches a command as SYSTEM in the given session on a specific desktop by
    /// duplicating the winlogon process token (upstream mechanism). Unicode APIs are
    /// used throughout so portable folders with non-ASCII paths keep working.
    /// On success <paramref name="childProcessHandle"/> receives the
    /// PROCESS_INFORMATION.hProcess handle and ownership passes to the
    /// caller: it is the child's unforgeable identity (creation/exit
    /// times and termination stay bound to this process object even if
    /// it exits immediately and its PID is recycled), so it must be
    /// retained in the child record, not closed here. On failure the
    /// handle is IntPtr.Zero.
    /// </summary>
    private static bool CreateProcessAsSystemOnDesktop(
        string commandLine, string desktop, int sessionId, string workingDirectory,
        out int childProcessId, out IntPtr childProcessHandle)
    {
        childProcessId = 0;
        childProcessHandle = IntPtr.Zero;
        if (!ServiceMode.TryNormalizeDesktopName(desktop, out desktop))
        {
            Log("Refusing to launch an instance for an invalid desktop name.");
            return false;
        }

        int winlogonPid = 0;
        for (int attempt = 0; attempt < 30 && winlogonPid == 0; attempt++)
        {
            // A stop request must not wait out this lookup: previously a
            // missing winlogon blocked monitor shutdown for the full 30 s,
            // past the SCM waitHint.
            if (StopEvent.IsSet)
            {
                Log("Service is stopping; abandoning the desktop instance launch.");
                return false;
            }

            foreach (var process in Process.GetProcessesByName("winlogon"))
            {
                using (process)
                {
                    if (process.SessionId == sessionId)
                    {
                        winlogonPid = process.Id;
                        break;
                    }
                }
            }

            if (winlogonPid == 0 && StopEvent.Wait(TimeSpan.FromSeconds(1)))
            {
                Log("Service is stopping; abandoning the desktop instance launch.");
                return false;
            }
        }

        if (winlogonPid == 0)
        {
            Log($"winlogon was not found in session {sessionId}.");
            return false;
        }

        IntPtr hProcess = IntPtr.Zero, hToken = IntPtr.Zero, hTokenDup = IntPtr.Zero, environment = IntPtr.Zero;
        try
        {
            hProcess = OpenProcess(0x02000000 /* MAXIMUM_ALLOWED */, false, (uint)winlogonPid);
            if (hProcess == IntPtr.Zero
                || !OpenProcessToken(hProcess,
                    0x0020 /* TOKEN_ADJUST_PRIVILEGES */ | 0x0008 /* TOKEN_QUERY */
                    | 0x0002 /* TOKEN_DUPLICATE */ | 0x0001 /* TOKEN_ASSIGN_PRIMARY */
                    | 0x0100 /* TOKEN_ADJUST_SESSIONID */,
                    ref hToken))
            {
                Log($"Cannot open the winlogon token: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                return false;
            }

            var securityAttributes = new SECURITY_ATTRIBUTES { Length = Marshal.SizeOf<SECURITY_ATTRIBUTES>() };
            if (!DuplicateTokenEx(hToken, 0x02000000 /* MAXIMUM_ALLOWED */, ref securityAttributes,
                2 /* SecurityImpersonation */, 1 /* TokenPrimary */, ref hTokenDup))
            {
                Log($"Cannot duplicate the winlogon token: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                return false;
            }

            uint creationFlags = 0x00000020 /* NORMAL_PRIORITY_CLASS */ | 0x00000010 /* CREATE_NEW_CONSOLE */;
            if (CreateEnvironmentBlock(ref environment, hTokenDup, true))
            {
                creationFlags |= 0x00000400 /* CREATE_UNICODE_ENVIRONMENT */;
            }
            else
            {
                environment = IntPtr.Zero;
            }

            var startupInfo = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = "winsta0\\" + desktop,
            };
            var command = new StringBuilder(commandLine);
            bool created = CreateProcessAsUserW(hTokenDup, null, command, ref securityAttributes,
                ref securityAttributes, false, creationFlags, environment, workingDirectory,
                ref startupInfo, out PROCESS_INFORMATION processInfo);
            if (!created)
            {
                Log($"CreateProcessAsUser on desktop '{desktop}' failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                return false;
            }

            childProcessId = (int)processInfo.dwProcessId;
            // Hand hProcess to the caller (see the summary): closing it
            // here was the fast-exit identity loss -- a child that died
            // before being re-opened by PID was recorded with unknown
            // start ticks, and its recycled PID could later be
            // terminated as if it were our child.
            childProcessHandle = processInfo.hProcess;
            CloseHandle(processInfo.hThread);
            return true;
        }
        catch (Exception e)
        {
            Log($"Launching on desktop '{desktop}' failed: {e.Message}");
            return false;
        }
        finally
        {
            if (environment != IntPtr.Zero)
            {
                DestroyEnvironmentBlock(environment);
            }

            if (hTokenDup != IntPtr.Zero)
            {
                CloseHandle(hTokenDup);
            }

            if (hToken != IntPtr.Zero)
            {
                CloseHandle(hToken);
            }

            if (hProcess != IntPtr.Zero)
            {
                CloseHandle(hProcess);
            }
        }
    }

    // ------------------------------------------------------------------ native

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SERVICE_TABLE_ENTRY
    {
        public string lpServiceName;
        public IntPtr lpServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QUERY_SERVICE_CONFIGW
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public IntPtr lpBinaryPathName;
        public IntPtr lpLoadOrderGroup;
        public uint dwTagId;
        public IntPtr lpDependencies;
        public IntPtr lpServiceStartName;
        public IntPtr lpDisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_DESCRIPTION
    {
        public IntPtr lpDescription;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SC_ACTION
    {
        public uint Type;
        public uint Delay;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_FAILURE_ACTIONS_FLAG
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fFailureActionsOnNonCrashFailures;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SERVICE_FAILURE_ACTIONS
    {
        public uint dwResetPeriod;
        public string lpRebootMsg;
        public string lpCommand;
        public uint cActions;
        public IntPtr lpsaActions;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int Length;
        public IntPtr lpSecurityDescriptor;
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceCtrlDispatcherW(IntPtr serviceTable);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(string serviceName, HandlerExDelegate handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr statusHandle, ref SERVICE_STATUS status);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string machineName, string databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateServiceW(IntPtr scManager, string serviceName, string displayName,
        uint desiredAccess, uint serviceType, uint startType, uint errorControl, string binaryPathName,
        string loadOrderGroup, IntPtr tagId, string dependencies, string serviceStartName, string password);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryServiceConfigW(IntPtr service, IntPtr config, uint bufferSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ChangeServiceConfigW(IntPtr service, uint serviceType, uint startType,
        uint errorControl, string binaryPathName, string loadOrderGroup, IntPtr tagId, string dependencies,
        string serviceStartName, string password, string displayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ChangeServiceConfig2W(IntPtr service, uint infoLevel, IntPtr info);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceW(IntPtr service, int numServiceArgs, string[] serviceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, uint control, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceObjectSecurity(IntPtr service, uint securityInformation, IntPtr descriptor);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor, uint stringSecurityDescriptorLength,
        out IntPtr securityDescriptor, out uint securityDescriptorSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceObjectSecurity(
        IntPtr service, uint securityInformation, IntPtr securityDescriptor,
        uint bufferSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(
        IntPtr securityDescriptor, uint requestedStringSDRevision,
        uint securityInformation, out IntPtr stringSecurityDescriptor,
        out uint stringSecurityDescriptorLength);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation,
        int tokenInformationLength, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    // FILETIME values ride in longs, as in Launch.cs. Retained child
    // handles (ChildInfo.NativeHandle) are queried/waited on/terminated
    // through these so identity never depends on a recyclable PID.
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(
        IntPtr process, out long creationTime, out long exitTime,
        out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass,
        out IntPtr buffer, out uint bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, ref IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess,
        ref SECURITY_ATTRIBUTES threadAttributes, int impersonationLevel, int tokenType, ref IntPtr newToken);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string applicationName, StringBuilder commandLine,
        ref SECURITY_ATTRIBUTES processAttributes, ref SECURITY_ATTRIBUTES threadAttributes, bool inheritHandles,
        uint creationFlags, IntPtr environment, string currentDirectory, ref STARTUPINFO startupInfo,
        out PROCESS_INFORMATION processInformation);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(ref IntPtr environment, IntPtr token, bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(
        IntPtr file, StringBuilder filePath, uint filePathLength, uint flags);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass,
        IntPtr processInformation, int processInformationLength, out int returnLength);
}

#endif
