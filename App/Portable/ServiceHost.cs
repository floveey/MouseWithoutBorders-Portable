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
    }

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

    // Desktops currently covered by an established interactive copy, so the
    // coexistence is logged once per transition instead of every poll.
    private static readonly HashSet<string> CoexistenceLogged = new(StringComparer.OrdinalIgnoreCase);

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
        worker.Start();

        ReportStatus(SERVICE_RUNNING);
        Log($"Service started. Executable={Environment.ProcessPath} Prefs={_prefsPath}");

        worker.Join();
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
                ReportStatus(SERVICE_STOP_PENDING, waitHint: StopWaitHintMilliseconds);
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

                    if (consecutiveFailures >= MaxConsecutiveMonitorFailures)
                    {
                        Log($"Service monitor failed {consecutiveFailures} polls in a row; "
                            + "exiting nonzero so the SCM restarts the service.");
                        return 1;
                    }
                }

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
    /// the settings side: case-insensitive names, last duplicate wins,
    /// plain/wrapped boolean or stringified "true"/"false" accepted, and
    /// anything else (including a missing field) is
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
                    string valueKey = null;
                    foreach (var pair in wrapped)
                    {
                        if (pair.Key.Equals("value", StringComparison.OrdinalIgnoreCase))
                        {
                            valueKey = pair.Key;
                        }
                    }

                    wrapped[valueKey ?? "value"] = enabled;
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
                    commandLine, desktop, (int)sessionId, workingDirectory, out int childProcessId);
                if (launched && childProcessId > 0)
                {
                    // Only a launch that actually produced a process counts
                    // against the crash-loop quota; a transient failure
                    // (winlogon not up yet, token race) is spaced by
                    // MayLaunch but never exhausts the quota.
                    RecordCountedLaunch(desktop, DateTime.UtcNow);
                    RecordLaunchedChild(childProcessId, (int)sessionId, desktop);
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
    /// counted as covering their desktop instead of being duplicated.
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
                        || !ServiceMode.IsServiceChildCommandLine(
                            commandLine, Environment.ProcessPath, _prefsPath)
                        || !ServiceMode.TryParseCommandLineArguments(commandLine, out var arguments))
                    {
                        continue;
                    }

                    Log($"Adopting existing desktop instance {process.Id} on desktop '{arguments[1]}'.");
                    RecordLaunchedChild(process.Id, process.SessionId, arguments[1]);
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
    /// positively identified service children of this executable/preferences
    /// are touched.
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
                        || !ServiceMode.IsServiceChildCommandLine(
                            commandLine, Environment.ProcessPath, _prefsPath))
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
                        // TerminateChildProcess re-checks identity when ticks are known.
                    }

                    TerminateChildProcess(process.Id, ticks);
                    lock (LaunchedChildrenLock)
                    {
                        LaunchedChildren.Remove(process.Id);
                    }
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
    /// A desktop instance whose message loop has been unresponsive across
    /// several polls for over a minute is hung, not busy: terminate it so
    /// the next poll relaunches a working one (the per-desktop crash-loop
    /// guard still applies). Instances without a main window cannot be
    /// judged this way and are left alone.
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
            try
            {
                using var process = Process.GetProcessById(child.Key);
                if (process.HasExited || process.MainWindowHandle == IntPtr.Zero)
                {
                    child.Value.UnresponsiveSinceUtc = default;
                    child.Value.UnresponsivePolls = 0;
                    continue;
                }

                if (child.Value.StartTicks != 0
                    && process.StartTime.ToUniversalTime().Ticks != child.Value.StartTicks)
                {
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
                    TerminateChildProcess(child.Key, child.Value.StartTicks);
                    lock (LaunchedChildrenLock)
                    {
                        LaunchedChildren.Remove(child.Key);
                    }
                }
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException
                or Win32Exception or NotSupportedException)
            {
                // Already exited or not inspectable.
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
    /// Crash-loop guard decision (pure for tests): at most 5 counted
    /// launches per desktop in 5 minutes, at least 10 s between attempts.
    /// The winlogon desktop is never refused indefinitely: once the quota
    /// is exhausted it still allows one launch per minute, so the
    /// sign-in/lock screen cannot be left uncovered for the whole quota
    /// window because of earlier coexistence or transient failures.
    /// </summary>
    internal static bool ShouldAllowLaunch(
        IReadOnlyList<DateTime> countedLaunches, DateTime lastAttemptUtc,
        DateTime nowUtc, string desktop)
    {
        if (lastAttemptUtc != default && nowUtc - lastAttemptUtc < TimeSpan.FromSeconds(10))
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
            if (!ShouldAllowLaunch(attempts, lastAttempt, now, desktop))
            {
                return false;
            }

            LastLaunchAttemptUtc[desktop] = now;
            return true;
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

    /// <summary>
    /// Pure refund rule for an exited child: healthy lifetime, or an
    /// established interactive copy coexisting on its desktop.
    /// </summary>
    internal static bool ShouldRefundLaunch(
        DateTime launchedAtUtc, DateTime exitedAtUtc, bool interactiveCopyCoexists)
    {
        if (interactiveCopyCoexists)
        {
            return true;
        }

        return launchedAtUtc != default
            && exitedAtUtc - launchedAtUtc >= TimeSpan.FromSeconds(60);
    }

    /// <summary>
    /// True when an established interactive copy (this executable, same
    /// session/preferences, no desktop argument, main window up) already
    /// covers the default desktop. A copy still starting or handing over
    /// to the service has no main window yet and does not count.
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
                        && ServiceMode.IsInteractiveCopyCommandLine(
                            commandLine, Environment.ProcessPath, _prefsPath))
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
    /// For the interactive copy's explicit handover: is a service-launched
    /// instance for this desktop/preferences actually present in this
    /// session (rather than any window with a matching title)?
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
                        && ServiceMode.IsServiceChildCommandLine(
                            commandLine, Environment.ProcessPath, prefsPath)
                        && ServiceMode.CommandLineDesktopEquals(commandLine, desktop))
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
                    if (commandLine == null)
                    {
                        // Cannot inspect it; assume an instance in the session is ours
                        // rather than spawning duplicates every poll.
                        return true;
                    }

                    // Same name is not enough: it must be this executable
                    // serving this desktop (another portable copy in the
                    // session must not suppress our instance).
                    if (ServiceMode.CommandLineDesktopEquals(commandLine, desktop)
                        && ServiceMode.TryParseCommandLineArguments(commandLine, out var arguments)
                        && ServiceMode.PathsEqual(arguments[0], Environment.ProcessPath))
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

    private static void RecordLaunchedChild(int processId, int sessionId = -1, string desktop = null)
    {
        long startTicks = 0;
        DateTime launchedAtUtc = DateTime.UtcNow;
        try
        {
            using var process = Process.GetProcessById(processId);
            DateTime startUtc = process.StartTime.ToUniversalTime();
            startTicks = startUtc.Ticks;
            // For an adopted child the process start is its real launch
            // time; for a fresh launch it is within a second of now.
            launchedAtUtc = startUtc;
            if (sessionId < 0)
            {
                sessionId = process.SessionId;
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Already gone or not inspectable; the PID alone still identifies it
            // for the immediate cleanup path, and pruning drops it once exited.
        }

        lock (LaunchedChildrenLock)
        {
            LaunchedChildren[processId] = new ChildInfo
            {
                StartTicks = startTicks,
                SessionId = sessionId,
                Desktop = desktop,
                LaunchedAtUtc = launchedAtUtc,
            };
        }
    }

    private static void PruneLaunchedChildren(uint sessionId)
    {
        List<KeyValuePair<int, ChildInfo>> exited = null;
        lock (LaunchedChildrenLock)
        {
            foreach (var child in LaunchedChildren)
            {
                if (!IsProcessAlive(child.Key, child.Value.StartTicks))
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

        DateTime now = DateTime.UtcNow;
        bool? interactiveCoexists = null;
        foreach (var child in exited)
        {
            // A child that lived healthily, or that exited because an
            // established interactive copy already covers the default
            // desktop (second-instance exit during coexistence), is not a
            // crash loop: refund its quota charge so a later genuine
            // relaunch (interactive copy exits, lock screen) is not refused.
            bool coexists = false;
            if (child.Value.Desktop != null
                && child.Value.Desktop.Equals("default", StringComparison.OrdinalIgnoreCase))
            {
                interactiveCoexists ??= IsEstablishedInteractiveInstanceRunning(sessionId);
                coexists = interactiveCoexists.Value;
            }

            if (ShouldRefundLaunch(child.Value.LaunchedAtUtc, now, coexists))
            {
                RefundCountedLaunch(child.Value.Desktop, child.Value.LaunchedAtUtc);
            }
        }
    }

    private static bool IsProcessAlive(int processId, long expectedStartTicks = 0)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                return false;
            }

            // A recycled PID is not our child, however alive it looks.
            return expectedStartTicks == 0
                || process.StartTime.ToUniversalTime().Ticks == expectedStartTicks;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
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
    /// re-validated here exactly as in the orphan sweep. The spared
    /// instance is then adopted by the repaired service's monitor, or
    /// exits via its own UseService watchdog after an uninstall.
    /// </summary>
    private static HashSet<int> CollectMaintenanceCallerExclusions()
    {
        var excluded = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName(OwnProcessName))
        {
            using (process)
            {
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
                            out int callerPid, out long callerStartTicks))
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
    /// however many desktops were covered.
    /// </summary>
    private static void TerminateLaunchedChildren()
    {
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

        HashSet<int> excluded = CollectMaintenanceCallerExclusions();
        var killed = new List<Process>();
        try
        {
            foreach (var child in children)
            {
                if (ServiceMode.IsExcludedFromSweep(child.Key, excluded))
                {
                    Log($"Sparing desktop instance {child.Key} on '{child.Value.Desktop}': "
                        + "it initiated the service maintenance that is stopping the monitor.");
                    continue;
                }

                Process process = KillChildProcess(child.Key, child.Value.StartTicks);
                if (process != null)
                {
                    killed.Add(process);
                }
            }

            foreach (Process process in killed)
            {
                try
                {
                    _ = process.WaitForExit(3000);
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception
                    or NotSupportedException)
                {
                    // Already exited.
                }
            }
        }
        finally
        {
            foreach (Process process in killed)
            {
                process.Dispose();
            }
        }
    }

    /// <summary>
    /// Terminates desktop instances of this executable that the service launched
    /// earlier but no running monitor owns any more (service stopped or deleted
    /// while they kept running). Only processes whose command line positively
    /// matches a service child are touched; the interactive copy and unknown
    /// command lines are left alone.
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
                        || !ServiceMode.IsServiceChildCommandLine(
                            commandLine, Environment.ProcessPath, prefsPath))
                    {
                        continue;
                    }

                    Log($"Terminating orphaned desktop instance {process.Id}: {commandLine}");
                    process.Kill();
                    _ = process.WaitForExit(3000);
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception
                    or NotSupportedException)
                {
                    // Process exited while inspecting, or cannot be terminated.
                }
            }
        }
    }

    private static void TerminateChildProcess(int processId, long expectedStartTicks)
    {
        using Process process = KillChildProcess(processId, expectedStartTicks);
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
    /// Kills a child after re-checking its identity, returning the process
    /// handle for the caller to wait on (null when there is nothing to
    /// wait for). Splitting kill from wait lets the stop path terminate
    /// every desktop instance in parallel.
    /// </summary>
    private static Process KillChildProcess(int processId, long expectedStartTicks)
    {
        Process process = null;
        try
        {
            process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                process.Dispose();
                return null;
            }

            if (expectedStartTicks != 0
                && process.StartTime.ToUniversalTime().Ticks != expectedStartTicks)
            {
                // The PID was recycled; this is not the instance we launched.
                process.Dispose();
                return null;
            }

            Log($"Terminating desktop instance {processId}.");
            process.Kill();
            return process;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException
            or Win32Exception or NotSupportedException)
        {
            // Already exited, or cannot be terminated; the child's own periodic
            // UseService/policy check is the backstop.
            process?.Dispose();
            return null;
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
            IntPtr service = OpenServiceW(scm, ServiceMode.ServiceName,
                SERVICE_QUERY_STATUS | SERVICE_QUERY_CONFIG | SERVICE_CHANGE_CONFIG | SERVICE_STOP
                | SERVICE_START | WRITE_DAC);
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
                // A SYSTEM settings window cannot name the interactive
                // user; preserve the existing DACL's user entry (repair)
                // or resolve the session user (fresh install) instead of
                // failing or dropping the user's start/stop rights.
                userSid = ResolveEffectiveUserSid(userSid, created ? IntPtr.Zero : service);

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
                        return 1;
                    }
                }

                if (!ApplyServiceConfiguration(service, userSid))
                {
                    Log("The service registration was written but its configuration "
                        + "(description, failure actions or security) could not be applied; "
                        + "not starting it.");
                    return 1;
                }

                Log(created
                    ? $"Service installed: \"{binaryPath}\""
                    : $"Service registration updated: \"{binaryPath}\"");

                GrantPrefsAccess(prefsPath, userSid);
                WriteRegistryMirror(executablePath, prefsPath);

                // Persist UseService=true here, in the elevated process, before
                // starting: the monitor stops itself if the flag is off, and
                // the settings window may no longer exist to save it.
                if (!WriteUseServiceFlag(prefsPath, enabled: true))
                {
                    Log("The service is registered but the service mode flag could not be "
                        + "written to the preferences; not starting it.");
                    return 1;
                }

                // Start it now instead of depending on a later interactive
                // launch or reboot to bring service mode up.
                if (!StartServiceAndWait(service))
                {
                    Log("The service is registered and enabled but could not be started.");
                    return 1;
                }

                return 0;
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
    /// Resolves the interactive user SID a maintenance command should grant
    /// (install) or revoke (uninstall) access for. A valid supplied SID
    /// wins; otherwise -- the SYSTEM settings window case -- the existing
    /// service DACL's user entry is preserved, then the active session's
    /// user. Returns null when no user can be determined; the DACL then
    /// simply has no per-user entry (interactive users can still query and
    /// start via the IU ACE) instead of the operation failing.
    /// </summary>
    private static string ResolveEffectiveUserSid(string userSid, IntPtr existingService)
    {
        if (ServiceMode.IsValidUserSid(userSid))
        {
            return userSid.Trim();
        }

        if (existingService != IntPtr.Zero)
        {
            string existing = TryGetExistingServiceUserSid(existingService);
            if (existing != null)
            {
                Log("Preserving the existing service DACL user entry for the "
                    + "maintenance operation.");
                return existing;
            }
        }

        string session = TryGetInteractiveSessionUserSid();
        if (session != null)
        {
            Log("Using the interactive session user's SID for the maintenance operation.");
            return session;
        }

        Log("Could not determine the interactive user's SID; continuing without "
            + "a per-user service DACL entry.");
        return null;
    }

    private static string TryGetExistingServiceUserSid(IntPtr service)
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
                string sddl = Marshal.PtrToStringUni(sddlPointer);
                return ServiceMode.ExtractUserSidFromSecurityDescriptor(sddl);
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

    private static string TryGetProcessUserSid(int processId)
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

    private static bool ApplyServiceSecurity(IntPtr service, string userSid)
    {
        // An invalid supplied SID is dropped, never spliced into the
        // descriptor. Install normally resolves the effective user first
        // (existing DACL / session user); as a last resort use the session
        // user, then this process's user only when that is a real user SID
        // (never SYSTEM, and never silently the elevated admin account
        // when a session user exists).
        string sid = ServiceMode.IsValidUserSid(userSid)
            ? userSid.Trim()
            : TryGetInteractiveSessionUserSid()
                ?? (ServiceMode.IsValidUserSid(WindowsIdentity.GetCurrent().User?.Value)
                    ? WindowsIdentity.GetCurrent().User.Value
                    : null);
        string sddl = ServiceMode.BuildSecurityDescriptor(sid);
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
    /// </summary>
    private static bool CreateProcessAsSystemOnDesktop(
        string commandLine, string desktop, int sessionId, string workingDirectory, out int childProcessId)
    {
        childProcessId = 0;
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
            CloseHandle(processInfo.hProcess);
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
