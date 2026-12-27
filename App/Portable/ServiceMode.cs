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
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;

using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders.Core;

internal enum ServiceInstallState
{
    /// <summary>No service with our name is registered.</summary>
    NotInstalled,

    /// <summary>The registered service runs this copy of the executable.</summary>
    InstalledForThisPath,

    /// <summary>Another copy of the program registered the service.</summary>
    InstalledForAnotherPath,

    /// <summary>The query failed; the caller must not draw conclusions from it.</summary>
    Unknown,
}

internal enum ServiceInstallResult
{
    Succeeded,
    Cancelled,
    Failed,
    NotAvailable,
}

/// <summary>
/// Optional Windows service mode for the portable build.
/// </summary>
/// <remarks>
/// The service is the same single-file executable started with <c>--service</c>; there is
/// no separate service binary. Registration needs administrator rights, so installing and
/// uninstalling re-run this executable elevated (<c>--install-service</c> /
/// <c>--uninstall-service</c>, see <see cref="ServiceHost"/>) through UAC. This type only
/// queries the current registration (readable without elevation), starts the already
/// registered service, and builds the command lines both sides share.
///
/// The preferences path is part of the registered service command line
/// (<c>--prefs "&lt;path&gt;"</c>) and is mirrored under
/// <c>HKLM\SOFTWARE\MouseWithoutBordersPortable</c>, so the LocalSystem service and the
/// instances it launches on the winlogon/default desktops read and write exactly the
/// same <c>MouseWithoutBorders.prefs.json</c> as the interactive copy, wherever the
/// portable folder lives. The service name is deliberately distinct from the PowerToys
/// <c>PowerToys.MWB.Service</c> so installing this mode never re-points a PowerToys or
/// standalone installation.
/// </remarks>
internal static class ServiceMode
{
    internal const string ServiceName = "MouseWithoutBorders.Portable.Service";
    internal const string ServiceDisplayName = "Mouse Without Borders (Portable)";
    internal const string ServiceDescription =
        "Optional Mouse Without Borders service: keeps mouse and keyboard sharing working on the Windows sign-in, lock and UAC screens. Installed only when the user enables service mode in Settings.";

    internal const string ServiceArgument = "--service";
    internal const string InstallArgument = "--install-service";
    internal const string UninstallArgument = "--uninstall-service";
    internal const string StartArgument = "--start-service";
    internal const string StopArgument = "--stop-service";
    internal const string StatusArgument = "--service-status";
    internal const string PrefsArgument = "--prefs";
    internal const string UserSidArgument = "--user-sid";

    internal const string RegistryKeyPath = @"SOFTWARE\MouseWithoutBordersPortable";
    internal const string RegistryPrefsValue = "PrefsPath";
    internal const string RegistryExeValue = "ExecutablePath";

    private const int ErrorCancelled = 1223;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorServiceAlreadyRunning = 1056;
    private const int InstallTimeoutMilliseconds = 120_000;

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_CONFIG = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_STOPPED = 0x00000001;

    internal static bool IsServiceInvocation(string[] args) => HasArgument(args, ServiceArgument);

    internal static bool IsMaintenanceInvocation(string[] args) =>
        HasArgument(args, InstallArgument) || HasArgument(args, UninstallArgument)
        || HasArgument(args, StartArgument) || HasArgument(args, StopArgument)
        || HasArgument(args, StatusArgument);

    internal static bool HasArgument(string[] args, string argument)
    {
        if (args == null)
        {
            return false;
        }

        for (int i = 1; i < args.Length; i++)
        {
            if (string.Equals(args[i]?.Trim(), argument, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Reads <c>--prefs "&lt;path&gt;"</c> (or <c>--prefs=&lt;path&gt;</c>) from a command line.</summary>
    internal static bool TryGetArgumentValue(string[] args, string argument, out string value)
    {
        value = null;
        if (args == null)
        {
            return false;
        }

        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i]?.Trim();
            if (string.IsNullOrEmpty(arg))
            {
                continue;
            }

            if (string.Equals(arg, argument, StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    value = args[i + 1].Trim().Trim('"');
                    return value.Length > 0;
                }

                return false;
            }

            string prefix = argument + "=";
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                value = arg[prefix.Length..].Trim().Trim('"');
                return value.Length > 0;
            }
        }

        return false;
    }

    /// <summary>Quotes one argument using the standard Windows command-line rules.</summary>
    internal static string QuoteArgument(string value)
    {
        value ??= string.Empty;
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        int backslashes = 0;
        foreach (char c in value)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            if (c == '"')
            {
                builder.Append('\\', backslashes * 2 + 1);
                builder.Append('"');
            }
            else
            {
                builder.Append('\\', backslashes);
                builder.Append(c);
            }

            backslashes = 0;
        }

        builder.Append('\\', backslashes * 2);
        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>The command line registered with the service control manager.</summary>
    internal static string BuildServiceBinaryPath(string executablePath, string prefsPath) =>
        QuoteArgument(executablePath) + " " + ServiceArgument + " " + PrefsArgument + " " + QuoteArgument(prefsPath);

    /// <summary>
    /// The command line the service uses for the instance it launches on a desktop.
    /// The desktop name stays the first argument, matching the upstream convention the
    /// application entry point already understands (<c>winlogon</c> / <c>default</c>).
    /// </summary>
    internal static string BuildChildCommandLine(string executablePath, string desktop, string prefsPath) =>
        QuoteArgument(executablePath) + " " + QuoteArgument(desktop) + " " + PrefsArgument + " " + QuoteArgument(prefsPath);

    /// <summary>
    /// Whitelist for a desktop name that may travel through a service start argument
    /// into a SYSTEM child's command line and its <c>winsta0\&lt;desktop&gt;</c> string.
    /// Anything that could break out of one argument (quotes, backslashes, option-like
    /// leading dashes, control characters) is rejected; ordinary desktop names such as
    /// <c>winlogon</c>, <c>default</c> and <c>Screen-saver</c> pass unchanged.
    /// </summary>
    internal static bool TryNormalizeDesktopName(string desktop, out string normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(desktop))
        {
            return false;
        }

        string candidate = desktop.Trim();
        if (candidate.Length > 64 || candidate[0] == '-' || candidate[0] == '.')
        {
            return false;
        }

        foreach (char c in candidate)
        {
            if (!char.IsLetterOrDigit(c) && c != ' ' && c != '-' && c != '_' && c != '.')
            {
                return false;
            }
        }

        normalized = candidate;
        return true;
    }

    /// <summary>
    /// Splits a Windows command line into arguments (quotes and backslash escapes
    /// follow the usual rules). Returns false for an unterminated quote, in which
    /// case callers must treat the command line as unknown.
    /// </summary>
    internal static bool TryParseCommandLineArguments(string commandLine, out List<string> arguments)
    {
        arguments = new List<string>();
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return false;
        }

        var current = new StringBuilder();
        bool inQuotes = false;
        bool hasToken = false;
        int i = 0;
        while (i < commandLine.Length)
        {
            char c = commandLine[i];
            if (c == '\\')
            {
                int run = 0;
                while (i < commandLine.Length && commandLine[i] == '\\')
                {
                    run++;
                    i++;
                }

                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    current.Append('\\', run / 2);
                    if (run % 2 == 1)
                    {
                        current.Append('"');
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }

                    i++;
                }
                else
                {
                    current.Append('\\', run);
                }

                hasToken = true;
                continue;
            }

            if (c == '"')
            {
                inQuotes = !inQuotes;
                hasToken = true;
                i++;
                continue;
            }

            if ((c == ' ' || c == '\t') && !inQuotes)
            {
                if (hasToken)
                {
                    arguments.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }

                i++;
                continue;
            }

            current.Append(c);
            hasToken = true;
            i++;
        }

        if (hasToken)
        {
            arguments.Add(current.ToString());
        }

        return !inQuotes && arguments.Count > 0;
    }

    /// <summary>
    /// Decides whether a same-named process may be terminated to restart the desktop
    /// instances. Fail-closed: the current process, an unknown/unparseable command
    /// line, the <c>--service</c> host itself, any maintenance/clipboard-helper
    /// invocation and the winlogon-desktop instance are never terminated.
    /// </summary>
    internal static bool ShouldTerminateOnServiceRestart(int processId, int currentProcessId, string commandLine)
    {
        if (processId <= 0 || processId == currentProcessId)
        {
            return false;
        }

        if (!TryParseCommandLineArguments(commandLine, out var arguments))
        {
            return false;
        }

        for (int i = 1; i < arguments.Count; i++)
        {
            string arg = arguments[i];
            if (arg.Equals(ServiceArgument, StringComparison.OrdinalIgnoreCase)
                || arg.Equals(InstallArgument, StringComparison.OrdinalIgnoreCase)
                || arg.Equals(UninstallArgument, StringComparison.OrdinalIgnoreCase)
                || arg.Equals(StartArgument, StringComparison.OrdinalIgnoreCase)
                || arg.Equals(StopArgument, StringComparison.OrdinalIgnoreCase)
                || arg.Equals(StatusArgument, StringComparison.OrdinalIgnoreCase)
                || arg.Equals(PortableApplication.ClipboardHelperArgument, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // The desktop name is positional: only the first argument can be winlogon.
        return arguments.Count < 2
            || !arguments[1].Equals("winlogon", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when the command line's positional desktop argument matches.</summary>
    internal static bool CommandLineDesktopEquals(string commandLine, string desktop) =>
        TryParseCommandLineArguments(commandLine, out var arguments)
        && arguments.Count > 1
        && arguments[1].Equals(desktop, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when a command line is a desktop instance the service launched:
    /// this executable, a winlogon/default desktop argument and a <c>--prefs</c>
    /// value (matching <paramref name="prefsPath"/> when one is given). Used to
    /// clean up orphaned SYSTEM instances without touching the interactive copy,
    /// which has no desktop argument.
    /// </summary>
    internal static bool IsServiceChildCommandLine(string commandLine, string executablePath, string prefsPath)
    {
        if (!TryParseCommandLineArguments(commandLine, out var arguments) || arguments.Count < 2)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(executablePath) && !PathsEqual(arguments[0], executablePath))
        {
            return false;
        }

        if (!arguments[1].Equals("winlogon", StringComparison.OrdinalIgnoreCase)
            && !arguments[1].Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (int i = 2; i < arguments.Count; i++)
        {
            string value = null;
            if (arguments[i].Equals(PrefsArgument, StringComparison.OrdinalIgnoreCase)
                && i + 1 < arguments.Count)
            {
                value = arguments[i + 1];
            }
            else if (arguments[i].StartsWith(PrefsArgument + "=", StringComparison.OrdinalIgnoreCase))
            {
                value = arguments[i][(PrefsArgument.Length + 1)..];
            }

            if (value != null)
            {
                return string.IsNullOrEmpty(prefsPath) || PathsEqual(value, prefsPath);
            }
        }

        return false;
    }

    /// <summary>
    /// Strict shape check for an interactive user's SID before it is spliced into a
    /// security descriptor or an ACL. Only local/domain users
    /// (<c>S-1-5-21-...-RID</c>) and Microsoft Entra users (<c>S-1-12-1-...</c>)
    /// qualify, so well-known privileged or broad SIDs (SYSTEM, Administrators,
    /// Everyone, ...) and any SDDL injection attempt are rejected.
    /// </summary>
    internal static bool IsValidUserSid(string sid)
    {
        if (string.IsNullOrWhiteSpace(sid) || sid.Length > 184 || sid.Trim() != sid)
        {
            return false;
        }

        string[] parts = sid.Split('-');
        if (parts.Length < 8
            || !parts[0].Equals("S", StringComparison.OrdinalIgnoreCase)
            || parts[1] != "1")
        {
            return false;
        }

        bool domainUser = parts[2] == "5" && parts[3] == "21";
        bool entraUser = parts[2] == "12" && parts[3] == "1";
        if (!domainUser && !entraUser)
        {
            return false;
        }

        for (int i = 4; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.Length == 0 || part.Length > 10)
            {
                return false;
            }

            foreach (char c in part)
            {
                if (c < '0' || c > '9')
                {
                    return false;
                }
            }

            if (!uint.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out uint value)
                || (i == parts.Length - 1 && value == 0))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Validates a <c>--prefs</c> path handed to an elevated maintenance command.
    /// The elevated side registers it with the service and grants ACLs on its
    /// folder, so it must be an absolute local path to the preferences file
    /// itself: no UNC/device paths, no drive-root folder (the ACL grant would
    /// cover the whole drive) and nothing under the Windows directory.
    /// </summary>
    internal static bool TryValidatePrefsPath(string prefsPath, string windowsDirectory, out string normalized)
    {
        normalized = null;
        if (!TryNormalizeWindowsPath(prefsPath, out string candidate))
        {
            return false;
        }

        string[] segments = candidate.Split('\\');
        if (segments.Length < 3
            || !segments[^1].Equals(PortableApplication.SettingsFileName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(windowsDirectory)
            && TryNormalizeWindowsPath(windowsDirectory, out string windows)
            && (candidate.Equals(windows, StringComparison.OrdinalIgnoreCase)
                || candidate.StartsWith(windows + "\\", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        normalized = candidate;
        return true;
    }

    private static bool TryNormalizeWindowsPath(string path, out string normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string candidate = path.Trim();
        if (candidate.Length < 3
            || !char.IsAsciiLetter(candidate[0])
            || candidate[1] != ':'
            || (candidate[2] != '\\' && candidate[2] != '/'))
        {
            return false;
        }

        var segments = new List<string> { candidate[..2] };
        foreach (string segment in candidate[3..].Replace('/', '\\').Split('\\'))
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count > 1)
                {
                    segments.RemoveAt(segments.Count - 1);
                }

                continue;
            }

            if (segment.EndsWith('.') || segment.EndsWith(' '))
            {
                return false;
            }

            foreach (char c in segment)
            {
                if (c < ' ' || c == '<' || c == '>' || c == ':' || c == '"' || c == '|' || c == '?' || c == '*')
                {
                    return false;
                }
            }

            segments.Add(segment);
        }

        if (segments.Count < 2)
        {
            return false;
        }

        normalized = string.Join("\\", segments);
        return true;
    }

    /// <summary>Extracts the executable from a service command line.</summary>
    internal static string GetExecutableFromCommandLine(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        string command = commandLine.Trim();
        if (command[0] == '"')
        {
            int closing = command.IndexOf('"', 1);
            return closing > 1 ? command.Substring(1, closing - 1) : null;
        }

        // Unquoted paths cannot contain spaces, so the first space ends the executable.
        int space = command.IndexOf(' ', StringComparison.Ordinal);
        return space > 0 ? command[..space] : command;
    }

    /// <summary>Extracts the <c>--prefs</c> value from a registered service command line.</summary>
    internal static string GetPrefsFromCommandLine(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        int index = commandLine.IndexOf(PrefsArgument, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return null;
        }

        string rest = commandLine[(index + PrefsArgument.Length)..].TrimStart(' ', '\t', '=');
        if (rest.StartsWith('"'))
        {
            int closing = rest.IndexOf('"', 1);
            return closing > 1 ? rest.Substring(1, closing - 1) : null;
        }

        int space = rest.IndexOf(' ', StringComparison.Ordinal);
        string value = space > 0 ? rest[..space] : rest;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    internal static bool PathsEqual(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    internal static bool IsThisInstallation(string registeredBinaryPath, string executablePath) =>
        PathsEqual(GetExecutableFromCommandLine(registeredBinaryPath), executablePath);

    /// <summary>
    /// The service DACL upstream applies, with the installing user's SID so that user can
    /// start and stop the service without elevation (the logon desktop cannot elevate).
    /// Interactive/service users may query and start; only SYSTEM and administrators
    /// get full control.
    /// </summary>
    internal static string BuildSecurityDescriptor(string userSid)
    {
        string descriptor = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)(A;;CR;;;AU)(A;;CCLCSWRPWPDTLOCRRC;;;PU)";
        if (IsValidUserSid(userSid))
        {
            descriptor += "(A;;RPWPDTLO;;;" + userSid.Trim() + ")";
        }

        return descriptor + "S:(AU;FA;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;WD)";
    }

    /// <summary>
    /// Reads the registration without elevation. The service security descriptor grants
    /// interactive users SERVICE_QUERY_CONFIG and SERVICE_QUERY_STATUS for exactly this.
    /// </summary>
    internal static ServiceInstallState Query(out string registeredBinaryPath, out bool running)
    {
        registeredBinaryPath = null;
        running = false;

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
        {
            Logger.Log($"Cannot open the service control manager: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            return ServiceInstallState.Unknown;
        }

        try
        {
            IntPtr service = OpenServiceW(scm, ServiceName, SERVICE_QUERY_CONFIG | SERVICE_QUERY_STATUS);
            if (service == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                if (error == ErrorServiceDoesNotExist)
                {
                    return ServiceInstallState.NotInstalled;
                }

                Logger.Log($"Cannot open the service: {new Win32Exception(error).Message}");
                return ServiceInstallState.Unknown;
            }

            try
            {
                running = QueryRunning(service);
                if (!QueryBinaryPath(service, out registeredBinaryPath))
                {
                    return ServiceInstallState.Unknown;
                }

                return IsThisInstallation(registeredBinaryPath, PortableApplication.CurrentExecutablePath)
                    ? ServiceInstallState.InstalledForThisPath
                    : ServiceInstallState.InstalledForAnotherPath;
            }
            finally
            {
                _ = CloseServiceHandle(service);
            }
        }
        finally
        {
            _ = CloseServiceHandle(scm);
        }
    }

    /// <summary>
    /// Starts the registered service. No elevation is needed: the service DACL grants
    /// interactive users and the installing user SERVICE_START. An already running
    /// service is success, because its monitor relaunches missing desktop instances.
    /// </summary>
    internal static bool TryStartService(string desktop = null)
    {
        if (!string.IsNullOrWhiteSpace(desktop)
            && !TryNormalizeDesktopName(desktop, out desktop))
        {
            // Never forward an unvalidated desktop name into the service, where it
            // would end up in a SYSTEM child's command line. Start without it so
            // the winlogon/default instances are still ensured.
            Logger.Log("Ignoring an invalid desktop name for the service start request.");
            desktop = null;
        }

        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
        {
            Logger.Log($"Cannot open the service control manager: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            return false;
        }

        try
        {
            IntPtr service = OpenServiceW(scm, ServiceName, SERVICE_START | SERVICE_QUERY_STATUS);
            if (service == IntPtr.Zero)
            {
                Logger.Log($"Cannot open the service to start it: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                return false;
            }

            try
            {
                string[] startArgs = string.IsNullOrWhiteSpace(desktop) ? null : new[] { desktop };
                if (StartServiceW(service, startArgs?.Length ?? 0, startArgs))
                {
                    Logger.Log("Service mode: service start requested" + (desktop == null ? "." : $" for desktop {desktop}."));
                    return true;
                }

                int error = Marshal.GetLastWin32Error();
                if (error == ErrorServiceAlreadyRunning)
                {
                    return true;
                }

                Logger.Log($"Cannot start the service: {new Win32Exception(error).Message}");
                return false;
            }
            finally
            {
                _ = CloseServiceHandle(service);
            }
        }
        finally
        {
            _ = CloseServiceHandle(scm);
        }
    }

    /// <summary>Stops the registered service without elevation (DACL grants the user SERVICE_STOP).</summary>
    internal static bool TryStopService()
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            IntPtr service = OpenServiceW(scm, ServiceName, SERVICE_STOP | SERVICE_QUERY_STATUS);
            if (service == IntPtr.Zero)
            {
                return Marshal.GetLastWin32Error() == ErrorServiceDoesNotExist;
            }

            try
            {
                if (ControlService(service, 0x00000001 /* SERVICE_CONTROL_STOP */, out _))
                {
                    return true;
                }

                int error = Marshal.GetLastWin32Error();
                return error == 1062 /* ERROR_SERVICE_NOT_ACTIVE */;
            }
            finally
            {
                _ = CloseServiceHandle(service);
            }
        }
        finally
        {
            _ = CloseServiceHandle(scm);
        }
    }

    internal static void Install(Action<ServiceInstallResult> onCompleted) =>
        MaintenanceCommandBlocking(InstallArgument, onCompleted);

    internal static void Uninstall(Action<ServiceInstallResult> onCompleted) =>
        MaintenanceCommandBlocking(UninstallArgument, onCompleted);

    /// <summary>
    /// Runs this executable elevated with a maintenance argument and waits for it.
    /// Never call this on the UI thread; UAC is shown while it blocks.
    /// </summary>
    private static ServiceInstallResult RunMaintenanceCommand(string argument)
    {
        string executablePath = PortableApplication.CurrentExecutablePath;
        if (!File.Exists(executablePath))
        {
            Logger.Log($"Cannot run the service '{argument}' command: {executablePath} was not found.");
            return ServiceInstallResult.NotAvailable;
        }

        string userSid = WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
        var startInfo = new ProcessStartInfo(
            executablePath,
            argument + " " + PrefsArgument + " " + QuoteArgument(PortableApplication.CurrentSettingsPath)
                + " " + UserSidArgument + " " + QuoteArgument(userSid))
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? string.Empty,
        };

        try
        {
            using var process = Process.Start(startInfo);
            if (process == null)
            {
                Logger.Log($"The service '{argument}' command did not start.");
                return ServiceInstallResult.Failed;
            }

            if (!process.WaitForExit(InstallTimeoutMilliseconds))
            {
                Logger.Log($"The service '{argument}' command timed out.");
                return ServiceInstallResult.Failed;
            }

            if (process.ExitCode == 0)
            {
                return ServiceInstallResult.Succeeded;
            }

            Logger.Log($"The service '{argument}' command failed with exit code {process.ExitCode}.");
            return ServiceInstallResult.Failed;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == ErrorCancelled)
        {
            Logger.Log($"The service '{argument}' command was cancelled at the elevation prompt.");
            return ServiceInstallResult.Cancelled;
        }
        catch (Exception e)
        {
            Logger.Log(e);
            return ServiceInstallResult.Failed;
        }
    }

    private static void MaintenanceCommandBlocking(string argument, Action<ServiceInstallResult> onCompleted)
    {
        var thread = new System.Threading.Thread(() =>
        {
            ServiceInstallResult result = RunMaintenanceCommand(argument);
            Common.DoSomethingInUIThread(() => onCompleted?.Invoke(result));
        })
        {
            IsBackground = true,
            Name = "Service " + argument,
        };

        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
    }

    internal static string DescribeFailure(ServiceInstallResult result, string action)
    {
        bool uninstall = action == "uninstalled";
        switch (result)
        {
            case ServiceInstallResult.Cancelled:
                return UiLanguage.Text(uninstall
                    ? "Administrator approval was cancelled, so the service was not uninstalled."
                    : "Administrator approval was cancelled, so the service was not installed.");
            case ServiceInstallResult.NotAvailable:
                return UiLanguage.Format(uninstall
                    ? "The service executable was not found next to {0}, so the service was not uninstalled."
                    : "The service executable was not found next to {0}, so the service was not installed.",
                    Application.ProductName);
            default:
                return UiLanguage.Format(uninstall
                    ? "The service could not be uninstalled. See the {0} log for details."
                    : "The service could not be installed. See the {0} log for details.",
                    Application.ProductName);
        }
    }

    private static bool QueryRunning(IntPtr service)
    {
        if (!QueryServiceStatus(service, out SERVICE_STATUS status))
        {
            return false;
        }

        return status.dwCurrentState != SERVICE_STOPPED;
    }

    private static bool QueryBinaryPath(IntPtr service, out string binaryPath)
    {
        binaryPath = null;

        _ = QueryServiceConfigW(service, IntPtr.Zero, 0, out uint needed);
        if (needed == 0)
        {
            return false;
        }

        IntPtr buffer = Marshal.AllocHGlobal((int)needed);

        try
        {
            if (!QueryServiceConfigW(service, buffer, needed, out _))
            {
                return false;
            }

            var config = Marshal.PtrToStructure<QUERY_SERVICE_CONFIGW>(buffer);
            binaryPath = Marshal.PtrToStringUni(config.lpBinaryPathName);
            return !string.IsNullOrEmpty(binaryPath);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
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

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string machineName, string databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryServiceConfigW(IntPtr service, IntPtr config, uint bufferSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceW(IntPtr service, int numServiceArgs, string[] serviceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, uint control, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}

#endif
