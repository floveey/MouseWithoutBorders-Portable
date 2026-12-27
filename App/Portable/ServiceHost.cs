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
    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_DELETE = 0x10000;
    private const uint WRITE_DAC = 0x00040000;

    private const uint DACL_SECURITY_INFORMATION = 0x00000004;
    private const uint SERVICE_CONFIG_DESCRIPTION = 1;
    private const uint SERVICE_CONFIG_FAILURE_ACTIONS = 2;
    private const uint SERVICE_CONFIG_FAILURE_ACTIONS_FLAG = 4;
    private const uint ErrorServiceSpecificError = 1066;

    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorServiceMarkedForDelete = 1072;
    private const int ErrorFailedServiceControllerConnect = 1063;

    private static string _prefsPath;
    private static IntPtr _statusHandle;
    private static volatile int _serviceExitCode;

    // Desktop instances this monitor launched (PID -> process start time ticks, so
    // a recycled PID is never mistaken for our child). Terminated when the monitor
    // stops for any reason, so no SYSTEM instance outlives the service.
    private static readonly Dictionary<int, long> LaunchedChildren = new();
    private static readonly object LaunchedChildrenLock = new();
    private static readonly ManualResetEventSlim StopEvent = new(false);
    private static readonly ManualResetEventSlim CheckNowEvent = new(false);
    private static readonly Dictionary<string, List<DateTime>> LaunchAttempts = new(StringComparer.OrdinalIgnoreCase);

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
            if (ServiceMode.TryGetArgumentValue(args, ServiceMode.UserSidArgument, out string userSid)
                && !ServiceMode.IsValidUserSid(userSid))
            {
                Log("Refusing to install the service: the --user-sid value is not a valid user SID.");
                return 1;
            }

            return Install(_prefsPath, userSid);
        }

        if (ServiceMode.HasArgument(args, ServiceMode.UninstallArgument))
        {
            // Removal must always be possible: an invalid --prefs only narrows the
            // orphan sweep to this executable instead of blocking the uninstall.
            _prefsPath = prefsValid ? validatedPrefs : null;
            return Uninstall(_prefsPath);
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

        var worker = new System.Threading.Thread(() => MonitorLoop(desktopArg))
        {
            IsBackground = true,
            Name = "MouseWithoutBorders service monitor",
        };
        worker.Start();

        ReportStatus(SERVICE_RUNNING);
        Log($"Service started. Executable={Environment.ProcessPath} Prefs={_prefsPath}");

        worker.Join();
        ReportStatus(SERVICE_STOPPED, exitCode: _serviceExitCode);
        Log("Service stopped.");
    }

    private static uint HandlerEx(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case SERVICE_CONTROL_STOP:
            case SERVICE_CONTROL_SHUTDOWN:
                ReportStatus(SERVICE_STOP_PENDING, waitHint: 10_000);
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

    private static void ReportStatus(uint state, uint waitHint = 0, int exitCode = 0)
    {
        if (_statusHandle == IntPtr.Zero)
        {
            return;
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
            dwCheckPoint = 0,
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

    private static void MonitorLoop(string desktopArg)
    {
        int unavailablePolls = 0;
        try
        {
            while (!StopEvent.IsSet)
            {
                if (GPOWrapper.GetConfiguredMwbAllowServiceModeValue() == GpoRuleConfigured.Disabled)
                {
                    Log("Service mode is disabled by policy; stopping the service.");
                    return;
                }

                switch (DecideMonitorAction(ReadUseServiceState(_prefsPath)))
                {
                    case MonitorDecision.StopService:
                        Log("Service mode is turned off in the preferences; stopping the service.");
                        return;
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

                // Wake immediately on session change, otherwise poll. The poll also
                // covers a desktop instance that exited without a session event.
                CheckNowEvent.Wait(TimeSpan.FromSeconds(5));
                CheckNowEvent.Reset();
            }
        }
        catch (Exception e)
        {
            // Nonzero exit so the SCM failure actions restart the service.
            _serviceExitCode = 1;
            Log("Service monitor failed: " + e);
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
    /// Reads the UseService flag, distinguishing an explicit off from a file that
    /// cannot be read right now (missing, locked by a writer, partially written or
    /// corrupt). The file is opened with full sharing so a preferences replace in
    /// progress does not fail the read.
    /// </summary>
    internal static UseServiceState ReadUseServiceState(string prefsPath)
    {
        try
        {
            using var stream = new FileStream(
                prefsPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("properties", out var properties)
                || properties.ValueKind != JsonValueKind.Object
                || !properties.TryGetProperty("UseService", out var useService))
            {
                return UseServiceState.Disabled;
            }

            if (useService.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                return useService.GetBoolean() ? UseServiceState.Enabled : UseServiceState.Disabled;
            }

            return useService.ValueKind == JsonValueKind.Object
                && useService.TryGetProperty("value", out var value)
                && value.ValueKind == JsonValueKind.True
                    ? UseServiceState.Enabled
                    : UseServiceState.Disabled;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or PathTooLongException
            or InvalidOperationException)
        {
            return UseServiceState.Unavailable;
        }
    }

    private static void EnsureDesktopInstances(string desktopArg)
    {
        uint sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == 0xFFFFFFFF)
        {
            return;
        }

        PruneLaunchedChildren();

        bool userSignedIn = IsUserSignedIn(sessionId);
        var wanted = new List<string>();
        if (!string.IsNullOrWhiteSpace(desktopArg)
            && !desktopArg.Equals("winlogon", StringComparison.OrdinalIgnoreCase)
            && !desktopArg.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            // A specific desktop was requested (screen-saver and similar).
            wanted.Add(desktopArg);
        }
        else
        {
            wanted.Add("winlogon");
            if (userSignedIn)
            {
                wanted.Add("default");
            }
        }

        foreach (string desktop in wanted)
        {
            if (StopEvent.IsSet || IsDesktopInstanceRunning(sessionId, desktop))
            {
                continue;
            }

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
                RecordLaunchedChild(childProcessId);
            }
            Log(launched
                ? $"Instance on desktop '{desktop}' launched."
                : $"Failed to launch instance on desktop '{desktop}'.");
            if (desktop.Equals("winlogon", StringComparison.OrdinalIgnoreCase))
            {
                // Upstream pauses between the two launches on slow machines.
                Thread.Sleep(1000);
            }
        }
    }

    /// <summary>Crash-loop guard: at most 5 launches per desktop in 5 minutes.</summary>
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
            if (attempts.Count >= 5)
            {
                return false;
            }

            if (attempts.Count > 0 && now - attempts[^1] < TimeSpan.FromSeconds(10))
            {
                return false;
            }

            attempts.Add(now);
            return true;
        }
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

                    if (ServiceMode.CommandLineDesktopEquals(commandLine, desktop))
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

    private static void RecordLaunchedChild(int processId)
    {
        long startTicks = 0;
        try
        {
            using var process = Process.GetProcessById(processId);
            startTicks = process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Already gone or not inspectable; the PID alone still identifies it
            // for the immediate cleanup path, and pruning drops it once exited.
        }

        lock (LaunchedChildrenLock)
        {
            LaunchedChildren[processId] = startTicks;
        }
    }

    private static void PruneLaunchedChildren()
    {
        List<int> exited = null;
        lock (LaunchedChildrenLock)
        {
            foreach (int processId in LaunchedChildren.Keys)
            {
                if (!IsProcessAlive(processId))
                {
                    (exited ??= new List<int>()).Add(processId);
                }
            }

            if (exited != null)
            {
                foreach (int processId in exited)
                {
                    LaunchedChildren.Remove(processId);
                }
            }
        }
    }

    private static bool IsProcessAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Terminates every desktop instance this monitor launched. Runs when the
    /// monitor stops for any reason (stop request, policy, UseService turned off,
    /// failure) so a SYSTEM instance never outlives its service.
    /// </summary>
    private static void TerminateLaunchedChildren()
    {
        Dictionary<int, long> children;
        lock (LaunchedChildrenLock)
        {
            children = new Dictionary<int, long>(LaunchedChildren);
            LaunchedChildren.Clear();
        }

        foreach (var child in children)
        {
            TerminateChildProcess(child.Key, child.Value);
        }
    }

    /// <summary>
    /// Terminates desktop instances of this executable that the service launched
    /// earlier but no running monitor owns any more (service stopped or deleted
    /// while they kept running). Only processes whose command line positively
    /// matches a service child are touched; the interactive copy and unknown
    /// command lines are left alone.
    /// </summary>
    private static void TerminateOrphanedServiceChildren(string prefsPath)
    {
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
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
            {
                return;
            }

            if (expectedStartTicks != 0
                && process.StartTime.ToUniversalTime().Ticks != expectedStartTicks)
            {
                // The PID was recycled; this is not the instance we launched.
                return;
            }

            Log($"Terminating desktop instance {processId}.");
            process.Kill();
            _ = process.WaitForExit(3000);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException
            or Win32Exception or NotSupportedException)
        {
            // Already exited, or cannot be terminated; the child's own periodic
            // UseService/policy check is the backstop.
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

    internal static int Install(string prefsPath, string userSid)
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
                | WRITE_DAC);
            if (service != IntPtr.Zero)
            {
                try
                {
                    // Stop a running monitor first so it cannot keep launching instances
                    // from the old preferences path while the registration changes.
                    StopServiceAndWait(service);
                    TerminateOrphanedServiceChildren(null);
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

                    ApplyServiceConfiguration(service, userSid);
                    Log($"Service registration updated: \"{binaryPath}\"");
                }
                finally
                {
                    CloseServiceHandle(service);
                }
            }
            else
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

                try
                {
                    ApplyServiceConfiguration(service, userSid);
                    Log($"Service installed: \"{binaryPath}\"");
                }
                finally
                {
                    CloseServiceHandle(service);
                }
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }

        WriteRegistryMirror(executablePath, prefsPath);
        GrantPrefsAccess(prefsPath, userSid);
        return 0;
    }

    internal static int Uninstall(string prefsPath)
    {
        if (!IsElevated())
        {
            Log("Service uninstall needs administrator approval; run it from Settings so Windows can ask once.");
            return 1;
        }

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == IntPtr.Zero)
        {
            Log($"Cannot open the service control manager: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            return 1;
        }

        try
        {
            IntPtr service = OpenServiceW(scm, ServiceMode.ServiceName,
                SERVICE_STOP | SERVICE_DELETE | SERVICE_QUERY_STATUS);
            if (service == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                if (error == ErrorServiceDoesNotExist)
                {
                    Log("The service is not installed.");
                    TerminateOrphanedServiceChildren(null);
                    RemoveRegistryMirror();
                    return 0;
                }

                Log($"Cannot open the service: {new Win32Exception(error).Message}");
                return 1;
            }

            try
            {
                StopServiceAndWait(service);
                // The stopping monitor terminates the instances it launched; sweep
                // any orphaned SYSTEM instance of this executable it no longer
                // owned as well, whatever preferences path it was launched with.
                TerminateOrphanedServiceChildren(null);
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

        RemoveRegistryMirror();
        return 0;
    }

    private static void ApplyServiceConfiguration(IntPtr service, string userSid)
    {
        // Description shown in services.msc.
        IntPtr description = Marshal.StringToHGlobalUni(ServiceMode.ServiceDescription);
        try
        {
            var info = new SERVICE_DESCRIPTION { lpDescription = description };
            IntPtr buffer = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_DESCRIPTION>());
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                _ = ChangeServiceConfig2W(service, SERVICE_CONFIG_DESCRIPTION, buffer);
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
                _ = ChangeServiceConfig2W(service, SERVICE_CONFIG_FAILURE_ACTIONS, buffer);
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
            _ = ChangeServiceConfig2W(service, SERVICE_CONFIG_FAILURE_ACTIONS_FLAG, flagBuffer);
        }
        finally
        {
            Marshal.FreeHGlobal(flagBuffer);
        }

        ApplyServiceSecurity(service, userSid);
    }

    private static void ApplyServiceSecurity(IntPtr service, string userSid)
    {
        // An invalid supplied SID is dropped, never spliced into the descriptor
        // and never silently replaced with the elevated account's SID.
        string sid = ServiceMode.IsValidUserSid(userSid)
            ? userSid.Trim()
            : string.IsNullOrWhiteSpace(userSid)
                ? WindowsIdentity.GetCurrent().User?.Value
                : null;
        string sddl = ServiceMode.BuildSecurityDescriptor(sid);
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out IntPtr descriptor, out _))
        {
            Log($"Cannot create the service security descriptor: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            return;
        }

        try
        {
            if (!SetServiceObjectSecurity(service, DACL_SECURITY_INFORMATION, descriptor))
            {
                Log($"Cannot set the service security: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            }
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    private static void StopServiceAndWait(IntPtr service)
    {
        if (!ControlService(service, SERVICE_CONTROL_STOP, out SERVICE_STATUS status))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != 1062 /* ERROR_SERVICE_NOT_ACTIVE */)
            {
                Log($"Cannot stop the service: {new Win32Exception(error).Message}");
            }

            return;
        }

        for (int i = 0; i < 20; i++)
        {
            if (!QueryServiceStatus(service, out status) || status.dwCurrentState == SERVICE_STOPPED)
            {
                return;
            }

            Thread.Sleep(500);
        }

        Log("The service did not stop within 10 seconds.");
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

    /// <summary>
    /// The SYSTEM instances must replace the prefs file (temp file + File.Replace) in the
    /// same folder the interactive copy uses, which may live under a user profile or a
    /// portable folder with restrictive ACLs. Grant SYSTEM and the installing user
    /// Modify on the folder (inheriting to files) and on the prefs/backup files.
    /// SYSTEM can already reach most local paths; this makes the portable-folder case
    /// deterministic instead of depending on inherited ACLs.
    /// </summary>
    private static void GrantPrefsAccess(string prefsPath, string userSid)
    {
        try
        {
            var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            SecurityIdentifier user = null;
            if (ServiceMode.IsValidUserSid(userSid))
            {
                try
                {
                    user = new SecurityIdentifier(userSid.Trim());
                }
                catch (ArgumentException)
                {
                    user = null;
                }
            }

            string directory = Path.GetDirectoryName(Path.GetFullPath(prefsPath));
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                var directoryInfo = new DirectoryInfo(directory);
                DirectorySecurity security = directoryInfo.GetAccessControl();
                security.AddAccessRule(new FileSystemAccessRule(systemSid, FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None, AccessControlType.Allow));
                if (user != null)
                {
                    security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.Modify,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                        PropagationFlags.None, AccessControlType.Allow));
                }

                directoryInfo.SetAccessControl(security);
            }

            foreach (string file in new[] { prefsPath, prefsPath + ".bak" })
            {
                if (!File.Exists(file))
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

            Log("Granted SYSTEM and the installing user Modify access to the preferences folder.");
        }
        catch (Exception e)
        {
            // Not fatal: SYSTEM usually already has access. The service log will show
            // prefs read/write failures if this actually mattered.
            Log("Cannot adjust preferences folder ACL (continuing): " + e.Message);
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
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    if (File.Exists(path) && new FileInfo(path).Length >= 1024 * 1024)
                    {
                        File.Move(path, path + ".previous", overwrite: true);
                    }

                    File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
                    return;
                }
                catch (Exception)
                {
                    // Try the next candidate; logging must never take the service down.
                }
            }
        }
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

            if (winlogonPid == 0)
            {
                Thread.Sleep(1000);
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

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass,
        IntPtr processInformation, int processInformationLength, out int returnLength);
}

#endif
