// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

// <summary>
//     Application entry and pre-process/initialization.
// </summary>
// <history>
//     2008 created by Truong Do (ductdo).
//     2009-... modified by Truong Do (TruongDo).
//     2023- Included in PowerToys.
// </history>
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing.Printing;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Authentication.ExtendedProtection;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Linq;

using ManagedCommon;
using Microsoft.PowerToys.Settings.UI.Library.Utilities;
using Microsoft.PowerToys.Telemetry;
using MouseWithoutBorders.Core;
using Newtonsoft.Json;
using StreamJsonRpc;

using Logger = MouseWithoutBorders.Core.Logger;
using SettingsHelper = Microsoft.PowerToys.Settings.UI.Library.Utilities.Helper;
using Thread = MouseWithoutBorders.Core.Thread;

[module: SuppressMessage("Microsoft.MSInternal", "CA904:DeclareTypesInMicrosoftOrSystemNamespace", Scope = "namespace", Target = "MouseWithoutBorders", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1014:MarkAssembliesWithClsCompliant", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Globalization", "CA1304:SpecifyCultureInfo", Scope = "member", Target = "MouseWithoutBorders.Program.#Main()", MessageId = "System.String.ToLower", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Globalization", "CA1300:SpecifyMessageBoxOptions", Scope = "member", Target = "MouseWithoutBorders.Program.#Main()", Justification = "Dotnet port with style preservation")]

namespace MouseWithoutBorders.Class
{
    internal static class Program
    {
        public static bool ShowServiceModeErrorTooltip;

        [STAThread]
        private static int Main()
        {
#if PORTABLE_SINGLE_FILE
            string[] startupArgs = Environment.GetCommandLineArgs();
            if (PortableApplication.IsClipboardHelperInvocation(startupArgs))
            {
                global::MouseWithoutBorders.HelperHost.Program.Run();
                return 0;
            }

            // Optional service mode: the same executable is the service host and its
            // elevated maintenance commands. These run before any UI or first-launch
            // setup so the service can always be removed.
            if (ServiceMode.IsServiceInvocation(startupArgs) || ServiceMode.IsMaintenanceInvocation(startupArgs))
            {
                return ServiceHost.Run(startupArgs);
            }

            if (ServiceMode.TryGetArgumentValue(startupArgs, ServiceMode.PrefsArgument, out string prefsOverride))
            {
                PortableApplication.SetSettingsPathOverride(prefsOverride);
            }

            PortableApplication.InstallGlobalExceptionHandlers(
                allowDialogs: !(startupArgs.Length > 1 && startupArgs[1] != null
                    && !startupArgs[1].Trim().StartsWith("--", StringComparison.Ordinal)));
            string desktopArgument = startupArgs.Length > 1 && startupArgs[1] != null
                && !startupArgs[1].Trim().StartsWith("--", StringComparison.Ordinal)
                ? startupArgs[1].Trim()
                : string.Empty;
            PortableApplication.IsServiceLaunchedInstance = desktopArgument.Length > 0;

            Application.EnableVisualStyles();
            _ = Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.SetCompatibleTextRenderingDefault(false);

            if (PortableInstallLifecycle.RunLaunchHelper(startupArgs)) return 0;

            if (!PortableApplication.PrepareFirstLaunch())
            {
                return 0;
            }

            // Do not touch Setting.Values until the first-launch choice has created
            // (or located) the adjacent preferences file. Initializing it earlier
            // creates default preferences and leaves the first process hidden.
            StandaloneBootstrap.InitializeAfterFirstLaunch();
            UiLanguage.SetLanguage(Setting.Values.Language);
#endif

            ManagedCommon.Logger.InitializeLogger("\\MouseWithoutBorders\\Logs");
            Logger.Log(Application.ProductName + " Started!");

            ETWTrace etwTrace = new ETWTrace();

            if (PowerToys.GPOWrapper.GPOWrapper.GetConfiguredMouseWithoutBordersEnabledValue() == PowerToys.GPOWrapper.GpoRuleConfigured.Disabled)
            {
                Logger.Log("Tried to start with a GPO policy setting the utility to always be disabled. Please contact your systems administrator.");
                return 0;
            }

            Thread.CurrentThread.Name = Application.ProductName + " main thread";
            Common.BinaryName = Path.GetFileNameWithoutExtension(Application.ExecutablePath);

            WindowsIdentity currentUser = WindowsIdentity.GetCurrent();
            SecurityIdentifier currentUserSID = currentUser.User;
            SecurityIdentifier localSystemSID = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

            bool runningAsSystem = currentUserSID.Equals(localSystemSID);
            Common.RunWithNoAdminRight = !runningAsSystem;
            try
            {
                string[] args = Environment.GetCommandLineArgs();

                // The first argument is a desktop name only when the service launched
                // this instance; options such as --prefs are not desktop names.
                string firstArg = string.Empty;
                if (args.Length > 1 && args[1] != null
                    && !args[1].Trim().StartsWith("--", StringComparison.Ordinal))
                {
                    firstArg = args[1].Trim();
                }

                User = WindowsIdentity.GetCurrent().Name;
                Logger.LogDebug("*** Started as " + User);

                Logger.Log(Environment.CommandLine);

#if PORTABLE_SINGLE_FILE
                if (runningAsSystem && firstArg.Length == 0)
                {
                    // A SYSTEM copy without a desktop argument has no desktop to serve;
                    // the service monitor launches the winlogon/default instances.
                    Logger.Log("Started as SYSTEM without a desktop argument, exiting.");
                    return 0;
                }

                if (!runningAsSystem && firstArg.Length == 0 && Setting.Values.UseService)
                {
                    // Service mode: hand over to the service, which launches the
                    // winlogon/default instances as SYSTEM with the same prefs file.
                    // If that fails, keep running as a normal desktop copy instead of
                    // silently turning the user's setting off.
                    var serviceState = ServiceMode.Query(out _, out _);
                    if (serviceState == ServiceInstallState.InstalledForThisPath
                        && ServiceMode.TryStartService())
                    {
                        // Explicit handover: exit only once the monitor's
                        // SYSTEM default-desktop instance for these
                        // preferences is actually present in this session.
                        // A window-title match could be another copy, and
                        // exiting for it would leave the desktop uncovered;
                        // conversely the monitor leaves an established
                        // interactive copy serving default instead of
                        // launching a duplicate that dies as a second
                        // instance and burns its crash-loop quota. This
                        // copy has no main window yet, so it is not
                        // "established" and the monitor will launch.
                        for (int waited = 0; waited < 60; waited++)
                        {
                            if (ServiceHost.IsServiceChildRunningOnDesktop(
                                    "default", PortableApplication.CurrentSettingsPath))
                            {
                                Logger.Log("Service instance is running, exiting the interactive copy.");
                                return 0;
                            }

                            System.Threading.Thread.Sleep(500);
                        }

                        Logger.Log("The service started but no desktop instance appeared; continuing as a normal copy.");
                    }
                    else
                    {
                        Logger.Log($"Service mode is on but the service is not usable (state={serviceState}); continuing as a normal copy.");
                    }

                    ShowServiceModeErrorTooltip = true;
                }
#else
                if (runningAsSystem) return 0;
#endif

                ShutdownWithPowerToys.WaitForPowerToysRunner(etwTrace);

                if (firstArg != string.Empty)
                {
                    if (MachineStuff.CheckSecondInstance(Common.RunWithNoAdminRight))
                    {
                        Logger.Log("*** Second instance, exiting...");
                        return 0;
                    }

                    string myDesktop = WinAPI.GetMyDesktop();

                    if (firstArg.Equals("winlogon", StringComparison.OrdinalIgnoreCase))
                    {
                        // Executed by service, running on logon desktop
                        Logger.Log("*** Running on " + firstArg + " desktop");
                        Common.RunOnLogonDesktop = true;
                    }
                    else if (args[1].Trim().Equals("default", StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Log("*** Running on " + firstArg + " desktop");
                    }
                    else if (args[1].Equals(myDesktop, StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Log("*** Running on " + myDesktop);
                        if (myDesktop.Equals("Screen-saver", StringComparison.OrdinalIgnoreCase))
                        {
                            Common.RunOnScrSaverDesktop = true;
                            Setting.Values.LastX = Common.JUST_GOT_BACK_FROM_SCREEN_SAVER;
                        }
                    }
                }
                else
                {
                    if (MachineStuff.CheckSecondInstance(true))
                    {
                        Logger.Log("*** Second instance, exiting...");
                        return 0;
                    }
                }

                PowerToysTelemetry.Log.WriteEvent(new MouseWithoutBorders.Telemetry.MouseWithoutBordersStartedEvent());

                try
                {
                    Common.CurrentProcess = Process.GetCurrentProcess();
                    Common.CurrentProcess.PriorityClass = ProcessPriorityClass.Normal;
                }
                catch (Exception e)
                {
                    Logger.Log(e);
                }

                Logger.Log(Environment.OSVersion.ToString());

                // Environment.OSVersion is unreliable from 6.2 and up, so just forcefully call the APIs and log the exception unsupported by Windows:
                int setProcessDpiAwarenessResult = -1;

                try
                {
                    setProcessDpiAwarenessResult = NativeMethods.SetProcessDpiAwareness(2);
                    Logger.Log(string.Format(CultureInfo.InvariantCulture, "SetProcessDpiAwareness: {0}.", setProcessDpiAwarenessResult));
                }
                catch (DllNotFoundException)
                {
                    Logger.Log("SetProcessDpiAwareness is unsupported in Windows 7 and lower.");
                }
                catch (EntryPointNotFoundException)
                {
                    Logger.Log("SetProcessDpiAwareness is unsupported in Windows 7 and lower.");
                }
                catch (Exception e)
                {
                    Logger.Log(e);
                }

                try
                {
                    if (setProcessDpiAwarenessResult != 0)
                    {
                        Logger.Log(string.Format(CultureInfo.InvariantCulture, "SetProcessDPIAware: {0}.", NativeMethods.SetProcessDPIAware()));
                    }
                }
                catch (Exception e)
                {
                    Logger.Log(e);
                }

                System.Threading.Thread mainUIThread = Thread.CurrentThread;
                Common.UIThreadID = mainUIThread.ManagedThreadId;
                Thread.UpdateThreads(mainUIThread);

                StartInputCallbackThread();
                if (!Common.RunOnLogonDesktop)
                {
                    StartSettingSyncThread();
                    CommandEventHandler.StartListening();
                }

#if PORTABLE_SINGLE_FILE
                if (runningAsSystem
                    && (firstArg.Equals("winlogon", StringComparison.OrdinalIgnoreCase)
                        || firstArg.Equals("default", StringComparison.OrdinalIgnoreCase)))
                {
                    StartServiceChildWatchdog();
                }
#endif

#if !PORTABLE_SINGLE_FILE
                Application.EnableVisualStyles();
                _ = Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.SetCompatibleTextRenderingDefault(false);
#endif

                InitAndCleanup.Init();
                Core.Helper.WndProcCounter++;

                var formScreen = new FrmScreen();

                Application.Run(formScreen);

                etwTrace?.Dispose();
            }
            catch (Exception e)
            {
                Logger.Log(e);
            }

            return 0;
        }

        internal static string SettingsSyncPipeName() =>
            $"MouseWithoutBorders/session-{Process.GetCurrentProcess().SessionId}/SettingsSync";

        private interface ISettingsSyncHelper
        {
            [JsonObject(MemberSerialization.OptIn)]
            public struct MachineSocketState
            {
                // Disable false-positive warning due to IPC
#pragma warning disable CS0649
                [JsonProperty]
                public string Name;

                [JsonProperty]
                public SocketStatus Status;
#pragma warning restore CS0649
            }

            void Shutdown();

            void Reconnect();

            void GenerateNewKey();

            void ConnectToMachine(string machineName, string securityKey);

            Task<MachineSocketState[]> RequestMachineSocketStateAsync();
        }

        private sealed class SettingsSyncHelper : ISettingsSyncHelper
        {
            public Task<ISettingsSyncHelper.MachineSocketState[]> RequestMachineSocketStateAsync()
            {
                var machineStates = new Dictionary<string, SocketStatus>();
                if (Common.Sk == null || Common.Sk.TcpSockets == null)
                {
                    return Task.FromResult(Array.Empty<ISettingsSyncHelper.MachineSocketState>());
                }

                foreach (var client in Common.Sk.TcpSockets
                    .Where(t => t != null && t.IsClient && !string.IsNullOrEmpty(t.MachineName)))
                {
                    var exists = machineStates.TryGetValue(client.MachineName, out var existingStatus);
                    if (!exists || existingStatus == SocketStatus.NA)
                    {
                        machineStates[client.MachineName] = client.Status;
                    }
                }

                return Task.FromResult(machineStates.Select((state) => new ISettingsSyncHelper.MachineSocketState { Name = state.Key, Status = state.Value }).ToArray());
            }

            public void ConnectToMachine(string pcName, string securityKey)
            {
                if (string.IsNullOrWhiteSpace(pcName) || !MachineStuff.ValidTileName(pcName))
                    throw new ArgumentException("Enter a computer name without commas or control characters.", nameof(pcName));
                if (!Encryption.IsKeyValid(securityKey, out string error)) throw new ArgumentException(error, nameof(securityKey));
                Setting.Values.SaveKeySynchronously(securityKey);
                bool wasPaused = Setting.Values.PauseInstantSaving;
                Setting.Values.PauseInstantSaving = true;
                try
                {
                    MachineStuff.ClearComputerMatrix();
                    Setting.Values.MyKey = securityKey;
                    Encryption.MyKey = securityKey;
                    Encryption.MagicNumber = Encryption.Get24BitHash(Encryption.MyKey);
                    MachineStuff.MachineMatrix = new string[MachineStuff.MAX_MACHINE] { pcName.Trim().ToUpper(CultureInfo.CurrentCulture), Common.MachineName.Trim(), string.Empty, string.Empty };

                    string[] machines = MachineStuff.MachineMatrix;
                    MachineStuff.MachinePool.Initialize(machines);
                    MachineStuff.UpdateMachinePoolStringSetting();

                    SocketStuff.InvalidKeyFound = false;
                    InitAndCleanup.ReopenSocketDueToReadError = true;
                    Common.ReopenSockets(true);
                    MachineStuff.SendMachineMatrix();
                }
                finally
                {
                    Setting.Values.PauseInstantSaving = wasPaused;
                }
                Setting.Values.SaveSettings();
            }

            public void GenerateNewKey()
            {
                string newKey = Encryption.CreateRandomKey();
                Setting.Values.SaveKeySynchronously(newKey);
                bool wasPaused = Setting.Values.PauseInstantSaving;
                Setting.Values.PauseInstantSaving = true;
                try
                {
                    Setting.Values.EasyMouse = (int)EasyMouseOption.Enable;
                    MachineStuff.ClearComputerMatrix();
                    Encryption.MyKey = newKey;
                    Encryption.MagicNumber = Encryption.Get24BitHash(newKey);
                    Encryption.GeneratedKey = true;
                }
                finally
                {
                    Setting.Values.PauseInstantSaving = wasPaused;
                }
                Setting.Values.SaveSettings();

                Reconnect();
            }

            public void Reconnect()
            {
                SocketStuff.InvalidKeyFound = false;
                InitAndCleanup.ReopenSocketDueToReadError = true;
                Common.ReopenSockets(true);

                for (int i = 0; i < 10; i++)
                {
                    if (Common.AtLeastOneSocketConnected())
                    {
                        Common.MMSleep(0.5);
                        break;
                    }

                    Common.MMSleep(0.2);
                }

                MachineStuff.SendMachineMatrix();
            }

            public void Shutdown()
            {
                Common.DoSomethingInUIThread(() => Common.MainForm?.Quit(true, false));
            }
        }

        internal static void StartSettingSyncThread()
        {
            var serverTaskCancellationSource = new CancellationTokenSource();
            CancellationToken cancellationToken = serverTaskCancellationSource.Token;

            IpcChannel<SettingsSyncHelper>.StartIpcServer(SettingsSyncPipeName(), cancellationToken);
        }

        internal static void StartInputCallbackThread()
        {
            Thread inputCallback = new(new ThreadStart(InputCallbackThread), "InputCallback Thread");
            inputCallback.SetApartmentState(ApartmentState.STA);
            inputCallback.Priority = ThreadPriority.Highest;
            inputCallback.Start();
        }

        private static void InputCallbackThread()
        {
            // SuppressFlow fixes an issue on service mode, where the helper process can't get enough permissions to be started again.
            // More details can be found on: https://github.com/microsoft/PowerToys/pull/36892
            using var asyncFlowControl = ExecutionContext.SuppressFlow();

            Common.InputCallbackThreadID = Thread.CurrentThread.ManagedThreadId;
            while (!InitAndCleanup.InitDone)
            {
                Thread.Sleep(100);
            }

            Application.Run(new FrmInputCallback());
        }

#if PORTABLE_SINGLE_FILE
        /// <summary>
        /// Backstop for a service-launched SYSTEM instance whose monitor is gone
        /// (service stopped or uninstalled while this instance kept running): exit
        /// once service mode is explicitly off in the preferences or disabled by
        /// policy. A transient preferences read failure never exits the instance,
        /// and the exit deliberately bypasses the normal quit path so stale
        /// in-memory settings cannot be saved back over the user's change and no
        /// dialog can appear on the sign-in desktop.
        /// </summary>
        private static void StartServiceChildWatchdog()
        {
            var watchdog = new System.Threading.Thread(() =>
            {
                int disabledPolls = 0;
                while (true)
                {
                    System.Threading.Thread.Sleep(15_000);
                    try
                    {
                        bool policyDisabled =
                            PowerToys.GPOWrapper.GPOWrapper.GetConfiguredMwbAllowServiceModeValue()
                                == PowerToys.GPOWrapper.GpoRuleConfigured.Disabled;
                        bool turnedOff = ServiceHost.ReadUseServiceState(
                            PortableApplication.CurrentSettingsPath) == UseServiceState.Disabled;
                        if (policyDisabled || turnedOff)
                        {
                            if (++disabledPolls >= 2)
                            {
                                Logger.Log("Service mode is off or disabled by policy; "
                                    + "the service-launched instance is exiting.");
                                PortableApplication.StopClipboardHelperForExit();
                                Environment.Exit(0);
                            }
                        }
                        else
                        {
                            disabledPolls = 0;
                        }
                    }
                    catch (Exception e)
                    {
                        Logger.Log(e);
                    }
                }
            })
            {
                IsBackground = true,
                Name = "Service child watchdog",
            };
            watchdog.Start();
        }
#endif

        internal static void StartService()
        {
#if PORTABLE_SINGLE_FILE
            // The service host and the winlogon instance are this same executable,
            // so killing by process name would kill the service itself. Only a
            // SYSTEM instance may terminate stale desktop instances, and only ones
            // whose command line positively identifies them as neither the service
            // nor the winlogon instance; an interactive copy just notifies the
            // service, whose monitor relaunches whatever is missing.
            if (PowerToys.GPOWrapper.GPOWrapper.GetConfiguredMwbAllowServiceModeValue()
                == PowerToys.GPOWrapper.GpoRuleConfigured.Disabled)
            {
                // Same policy rule as the settings getter, the monitor and the
                // service start path.
                Logger.Log("Service mode is disabled by policy; not restarting desktop instances.");
                return;
            }

            if (!Common.RunWithNoAdminRight && !string.IsNullOrEmpty(Common.BinaryName))
            {
                try
                {
                    using Process me = Process.GetCurrentProcess();
                    // Never terminate ourselves or an ancestor (the service
                    // monitor that launched this instance is our parent).
                    var excluded = ServiceMode.BuildSweepExclusionSet(
                        me.Id, 0, ServiceHost.GetAncestorProcessIds(me.Id));
                    foreach (Process pp in Process.GetProcessesByName(Common.BinaryName))
                    {
                        using (pp)
                        {
                            if (ServiceMode.IsExcludedFromSweep(pp.Id, excluded))
                            {
                                continue;
                            }

                            string commandLine = ServiceHost.TryGetProcessCommandLine(pp.Id);
                            int peerSessionId;
                            try
                            {
                                peerSessionId = pp.SessionId;
                            }
                            catch (Exception e) when (e is InvalidOperationException or Win32Exception)
                            {
                                continue;
                            }

                            // Same session, this executable, same preferences:
                            // a same-named copy in another session (fast user
                            // switching/RDP) or another portable folder is not
                            // ours to terminate.
                            if (!ServiceMode.ShouldTerminateOnServiceRestart(
                                    pp.Id, me.Id, commandLine,
                                    peerSessionId, me.SessionId,
                                    Application.ExecutablePath,
                                    PortableApplication.CurrentSettingsPath,
                                    ServiceHost.TryGetProcessUserSid(pp.Id)))
                            {
                                Logger.LogDebug(
                                    $"Not terminating process {pp.Id}: service, winlogon, other session/path/preferences or unknown command line.");
                                continue;
                            }

                            Logger.Log(string.Format(
                                CultureInfo.InvariantCulture, "Killing process {0}.", pp.Id));
                            try
                            {
                                pp.Kill();
                            }
                            catch (Exception e) when (e is Win32Exception or InvalidOperationException
                                or NotSupportedException)
                            {
                                Logger.Log($"Cannot terminate process {pp.Id}: {e.Message}");
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    Logger.Log(e);
                }
            }
#else
            if (Common.RunWithNoAdminRight)
            {
                return;
            }

            try
            {
                // Kill all but me
                Process me = Process.GetCurrentProcess();
                Process[] ps = Process.GetProcessesByName(Common.BinaryName);
                foreach (Process pp in ps)
                {
                    if (pp.Id != me.Id)
                    {
                        Logger.Log(string.Format(CultureInfo.InvariantCulture, "Killing process {0}.", pp.Id));
                        pp.KillProcess();
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Log(e);
            }
#endif

            Service.StartMouseWithoutBordersService();
        }

        internal static string User { get; set; }
    }
}
