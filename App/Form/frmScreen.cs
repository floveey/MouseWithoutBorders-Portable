// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;

using Microsoft.PowerToys.Telemetry;

// <summary>
//     Startup/main form + helper methods.
// </summary>
// <history>
//     2008 created by Truong Do (ductdo).
//     2009-... modified by Truong Do (TruongDo).
//     2023- Included in PowerToys.
// </history>
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;
using MouseWithoutBorders.Properties;

using Clipboard = MouseWithoutBorders.Core.Clipboard;
using Timer = System.Windows.Forms.Timer;

[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#ShowMouseWithoutBordersUiOnWinLogonDesktop(System.Boolean)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#ChangeIcon(System.Int32)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#UpdateMenu(MouseWithoutBorders.MachineInf[])", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#frmScreen_Load(System.Object,System.EventArgs)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#MenuNewVersion(System.Object,System.EventArgs)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#.ctor()", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#helperTimer_Tick(System.Object,System.EventArgs)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#LoadPlugins()", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#menuPersonalizeLogonScrPluginClick(System.Object,System.EventArgs)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Globalization", "CA1304:SpecifyCultureInfo", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#helperTimer_Tick(System.Object,System.EventArgs)", MessageId = "System.String.ToLower", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Maintainability", "CA1502:AvoidExcessiveComplexity", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#helperTimer_Tick(System.Object,System.EventArgs)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Performance", "CA1814:PreferJaggedArraysOverMultidimensional", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#LogonLogo", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Performance", "CA1814:PreferJaggedArraysOverMultidimensional", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#frmScreen_Load(System.Object,System.EventArgs)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Performance", "CA1800:DoNotCastUnnecessarily", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#LoadNewLogonBackground()", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Performance", "CA1800:DoNotCastUnnecessarily", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#UncheckAllMenus()", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Usage", "CA1806:DoNotIgnoreMethodResults", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#WndProc(System.Windows.Forms.Message&)", MessageId = "MouseWithoutBorders.NativeMethods.SendMessage(System.IntPtr,System.Int32,System.IntPtr,System.IntPtr)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Usage", "CA1806:DoNotIgnoreMethodResults", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#Destroy()", MessageId = "MouseWithoutBorders.NativeMethods.SendMessage(System.IntPtr,System.Int32,System.IntPtr,System.IntPtr)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Usage", "CA1806:DoNotIgnoreMethodResults", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#helperTimer_Tick(System.Object,System.EventArgs)", MessageId = "MouseWithoutBorders.NativeMethods.SendMessage(System.IntPtr,System.Int32,System.IntPtr,System.IntPtr)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Globalization", "CA1300:SpecifyMessageBoxOptions", Scope = "member", Target = "MouseWithoutBorders.frmScreen.#menuPersonalizeLogonScrPluginClick(System.Object,System.EventArgs)", Justification = "Dotnet port with style preservation")]

namespace MouseWithoutBorders
{
    internal partial class FrmScreen : System.Windows.Forms.Form
    {
#pragma warning disable CA2213 // Disposing is done by ComponentResourceManager
        private Cursor dotCur;
        private Cursor dropCur;
        private int[,] logonLogo;
        private Timer helperTimer;
#pragma warning restore CA2213

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal int CurIcon { get; set; }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal NotifyIcon NotifyIcon { get; set; }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal System.Windows.Forms.ToolStripMenuItem MenuAllPC { get; set; }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal System.Windows.Forms.ContextMenuStrip MainMenu { get; set; }

        internal FrmScreen()
        {
            InitializeComponent();
            Text = Setting.Values.MyID;
            NotifyIcon.BalloonTipText = Application.ProductName;
            NotifyIcon.BalloonTipTitle = Application.ProductName;
            menuGenDumpFile.Visible = true;

#if PORTABLE_SINGLE_FILE
            InitializePortableMenu();
            Disposed += (_, _) => statusIcon?.Dispose();
#endif
            // A forced balloon (key mismatch, service failure) is an
            // action prompt: clicking it opens Settings, where the
            // problem can be fixed. Closing it ends that prompt and
            // restores a temporarily shown tray icon right away.
            NotifyIcon.BalloonTipClicked += NotifyIcon_BalloonTipClicked;
            NotifyIcon.BalloonTipClosed += NotifyIcon_BalloonTipClosed;
            Disposed += (_, _) => DisposeForcedNotificationRestoreTimer();

            Helper.WndProcCounter++;

            try
            {
                menuWindowsPhone.Visible = false; // No longer supported.
            }
            catch (Exception e)
            {
                Logger.Log(e);
            }
        }

        private void FrmScreen_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (e.CloseReason != CloseReason.WindowsShutDown)
            {
                if (Tag == null)
                {
                    e.Cancel = true;
                }
            }
            else
            {
                Service.StartServiceAndSendLogoffSignal();
                Quit(true, true);
            }
        }

        internal void Destroy()
        {
            DisposeForcedNotificationRestoreTimer();
            pendingBalloonOpensSettings = false;
            if (helperTimer != null)
            {
                helperTimer.Stop();
                helperTimer.Dispose();
                helperTimer = null;
            }

            NotifyIcon.Visible = false;
            NotifyIcon.Dispose();
            if (!Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop)
            {
                Helper.RunDDHelper(true);
            }

            // Common.UnhookClipboard();
            Tag = "myself";
            Close();
        }

        internal void Quit(bool cleanup, bool isFormClosing, Action afterPreflight = null)
        {
            Tag = "Quitting...";

            try
            {
                var flush = System.Threading.Tasks.Task.Run(() =>
                {
                    Setting.Values.SwitchCount += Common.SwitchCount;
                    Common.SwitchCount = 0;
                    Setting.Values.SaveSettingsSynchronously();
                });
                if (!flush.Wait(TimeSpan.FromSeconds(2)))
                    throw new TimeoutException("Saving preferences took too long.");
            }
            catch (Exception ex)
            {
                Logger.Log("Final preferences save failed: " + ex.Message);
                if (!isFormClosing)
                {
                    Tag = null;
                    TransferDialogs.Alert(UiLanguage.Text("Preferences could not be saved. The app will stay open so you can fix the preferences file or folder and try Exit again."),
                        Application.ProductName);
                    return;
                }
            }
            try { DurableTransfers.Stop(); }
            catch (Exception error)
            {
                Logger.Log(error);
                if (!isFormClosing) { DurableTransfers.ResumeService(); Tag = null; TransferDialogs.Alert(UiLanguage.Text("Transfer recovery information could not be saved. Please check available disk space and try Exit again."), Application.ProductName); return; }
            }
            if (!FileTransferRegistry.StopAndWait(TimeSpan.FromSeconds(2)) && !isFormClosing)
            {
                FileTransferRegistry.ResumeAccepting();
                DurableTransfers.ResumeService();
                Tag = null;
                TransferDialogs.Alert(UiLanguage.Text("A file transfer is still finishing its cleanup. Please try Exit again in a moment."),
                    Application.ProductName, MessageBoxIcon.Information);
                return;
            }
            try { afterPreflight?.Invoke(); }
            catch
            {
                FileTransferRegistry.ResumeAccepting();
                DurableTransfers.ResumeService();
                Tag = null;
                throw;
            }

            Process me = Process.GetCurrentProcess();
            Helper.WndProcCounter++;

            try
            {
                if (cleanup)
                {
                    InitAndCleanup.Cleanup();
                }

                Helper.WndProcCounter++;
                if (!Common.RunOnScrSaverDesktop)
                {
                    InitAndCleanup.ReleaseAllKeys();
                }

                Helper.RunDDHelper(true);
            }
            catch (Exception e)
            {
                Logger.Log(e);
                TransferDialogs.Alert(UiLanguage.Format("MWB could not finish cleanup. {0}", e.Message), Application.ProductName);
            }

            Common.MMSleep(1);

            Application.Exit();
            me.KillProcess();
        }

        private void MenuExit_Click(object sender, EventArgs e)
        {
            PowerToysTelemetry.Log.WriteEvent(new MouseWithoutBorders.Telemetry.MouseWithoutBordersOldUIQuitEvent());

            Quit(true, false);
        }

        internal void MenuOnClick(object sender, EventArgs e)
        {
            string name = (sender as ToolStripMenuItem).Text;
            MachineStuff.SwitchToMachine(name);
        }

        internal void UpdateMenu()
        {
            try
            {
                ChangeIcon(-1);
                while (MainMenu.Items[MainMenu.Items.Count - 1].Tag != null &&
                    ((string)MainMenu.Items[MainMenu.Items.Count - 1].Tag).StartsWith("MACHINE: ", StringComparison.CurrentCultureIgnoreCase))
                {
                    MainMenu.Items.Remove(MainMenu.Items[MainMenu.Items.Count - 1]);
                }

                while (!menuSendScreenCapture.DropDown.Items[
                    menuSendScreenCapture.DropDown.Items.Count - 1].Text.Equals("Myself", StringComparison.OrdinalIgnoreCase))
                {
                    menuSendScreenCapture.DropDown.Items.Remove(menuSendScreenCapture.DropDown.Items[
                        menuSendScreenCapture.DropDown.Items.Count - 1]);
                }

                while (!menuGetScreenCapture.DropDown.Items[
                    menuGetScreenCapture.DropDown.Items.Count - 1].Text.Equals("All", StringComparison.OrdinalIgnoreCase))
                {
                    menuGetScreenCapture.DropDown.Items.Remove(menuGetScreenCapture.DropDown.Items[
                        menuGetScreenCapture.DropDown.Items.Count - 1]);
                }

                for (int i = 0; i < MachineStuff.MAX_MACHINE; i++)
                {
                    string newMachine = MachineStuff.MachineMatrix[i].Trim();

                    if (MachineStuff.MachinePool.TryFindMachineByName(newMachine, out MachineInf inf) && MachinePool.IsAlive(inf))
                    {
                        ToolStripMenuItem newItem = new(
                            newMachine,
                            null,
                            new EventHandler(MenuOnClick));
                        newItem.Tag = "MACHINE: " + inf.Name;
                        newItem.ToolTipText = "Switch Mouse/keyboard to " + newMachine;
                        newItem.Visible = true;
                        _ = MainMenu.Items.Add(newItem);

                        if (!newMachine.Equals(Common.MachineName.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            ToolStripMenuItem newItem2 = new(
                                inf.Name.Trim(),
                                null,
                                new EventHandler(MenuSendScreenCaptureClick));
                            newItem2.Visible = true;
                            _ = menuSendScreenCapture.DropDown.Items.Add(newItem2);

                            ToolStripMenuItem newItem3 = new(
                                inf.Name.Trim(),
                                null,
                                new EventHandler(MenuGetScreenCaptureClick));
                            newItem3.Visible = true;
                            _ = menuGetScreenCapture.DropDown.Items.Add(newItem3);
                        }
                    }
                }

                menuGetScreenCapture.DropDown.Items[0].Enabled = menuGetScreenCapture.DropDown.Items.Count > 1;
            }
            catch (Exception e)
            {
                Logger.Log(e);
            }
        }

        // We dont do something heavy in our timer
        private void FrmScreen_Load(object sender, EventArgs e)
        {
            try
            {
                // Common.UpdateMenu();
                // Common.HookClipboard();
                CurIcon = Common.ICON_ONE;
                ChangeIcon(-1);
                dotCur = CustomCursor.CreateDotCursor();
                Cursor = dotCur;
                dropCur = CustomCursor.CreateCursor(Icon.ToBitmap(), 0, 0);
                BackColor = Color.White;
                Opacity = 0.15;
                UpdateNotifyIcon();

                if (picLogonLogo.Image != null)
                {
                    Bitmap b = new(picLogonLogo.Image);
                    logonLogo = new int[b.Width, b.Height];

                    for (int i = 0; i < b.Width; i++)
                    {
                        for (int j = 0; j < b.Height; j++)
                        {
                            Color c = b.GetPixel(i, j);
                            logonLogo[i, j] = !(c.G == 255 && c.R == 0 && c.B == 0) ? (c.B << 16) | (c.G << 8) | c.R : -1;
                        }
                    }

                    b.Dispose();
                }
            }
            catch (Exception ex)
            {
                BackColor = Color.White;
                Opacity = 0.15;
                Logger.Log(ex);
            }

            helperTimer = new System.Windows.Forms.Timer();
            helperTimer.Interval = 100;
            helperTimer.Tick += new EventHandler(HelperTimer_Tick);
            helperTimer.Start();
            Helper.WndProcCounter++;

            if (Environment.OSVersion.Version.Major > 6 ||
                   (Environment.OSVersion.Version.Major == 6 && Environment.OSVersion.Version.Minor >= 1))
            {
                // Win7 up
                _ = NativeMethods.ChangeWindowMessageFilterEx(Handle, NativeMethods.WM_SHOW_SETTINGS_FORM, 1, IntPtr.Zero);
            }
        }

        private long count = 21;

        // private bool checkForNewVersion;
#if USING_FORM
        private static frmLogon fLogon = null;
#endif
        private bool busy;
        private bool shownSetupFormOneTime;
        private bool myDesktopNotActive;

        private void HelperTimer_Tick(object sender, EventArgs e)
        {
            Helper.WndProcCounter++;

            if (busy)
            {
                return;
            }

            busy = true;

            try
            {
                RefreshTray();
                CheckKeyMismatchNotification();
                if (!WinAPI.IsMyDesktopActive() || Common.CurrentProcess.SessionId != NativeMethods.WTSGetActiveConsoleSessionId())
                {
                    myDesktopNotActive = true;

                    SocketStuff sk = Common.Sk;

                    // We are not on application desktop
                    if (sk != null)
                    {
                        turnedOff = true;
                        Common.SecondOpenSocketTry = false;
                        sk.Close(false);
                        Common.Sk = null;
                        count = 21;
#if USING_FORM
                        if (fLogon != null) fLogon.Hide();
#endif

                        if (Common.MainFormVisible)
                        {
                            Helper.MainFormDot();
                        }

                        InputSimulation.ResetSystemKeyFlags();

                        Common.DoSomethingInTheInputCallbackThread(() =>
                        {
                            Common.Hook?.ResetLastSwitchKeys();
                        });

                        WinAPI.CheckForDesktopSwitchEvent(true);
                    }
                }
                else
                {
                    if (Common.Sk == null)
                    {
                        if (!Common.SecondOpenSocketTry)
                        {
                            if (!Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop && !Helper.GetUserName())
                            {
                                // While Windows 8 is hybrid-shutting down, user name would be empty (as returned from the .Net API), we should not do anything in this case.
                                Logger.LogDebug("No active user.");
                                Thread.Sleep(1000);
                                busy = false;
                                return;
                            }

                            if (myDesktopNotActive)
                            {
                                myDesktopNotActive = false;
                                Encryption.MyKey = Setting.Values.MyKey;
                            }

                            MachineStuff.UpdateMachinePoolStringSetting();

                            if (!Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop && (Setting.Values.FirstRun || Encryption.KeyCorrupted))
                            {
                                if (!shownSetupFormOneTime)
                                {
                                    shownSetupFormOneTime = true;
                                    MachineStuff.ShowMachineMatrix();

                                    if (Encryption.KeyCorrupted && !Setting.Values.FirstRun)
                                    {
                                        Encryption.KeyCorrupted = false;
                                        TransferDialogs.Alert(UiLanguage.Text("The security key is corrupted for some reason, please re-setup."), Application.ProductName, MessageBoxIcon.Warning);
                                    }
                                }
                            }
                        }

                        Common.ReopenSockets(false);
                        Common.SecondOpenSocketTry = true;

                        if (Common.Sk != null)
                        {
                            Common.SendHello();
                            Common.SendHeartBeat();

                            if (!Common.RunOnScrSaverDesktop && !Common.RunOnLogonDesktop)
                            {
                                NotifyIcon.Visible = Setting.Values.ShowOriginalUI;

                                // Common.ReHookClipboard();
                            }

                            Helper.RunDDHelper();
                        }

                        count = 0;

                        InitAndCleanup.InitDone = true;
#if SHOW_ON_WINLOGON
                        if (Common.RunOnLogonDesktop)
                        {
                            ShowMouseWithoutBordersUiOnWinLogonDesktop(true);
                        }
#endif
                    }

                    if ((count % 2) == 0)
                    {
                        if (InitAndCleanup.PleaseReopenSocket == 10 || (InitAndCleanup.PleaseReopenSocket > 0 && count > 0 && count % 300 == 0))
                        {
                            if (!Common.AtLeastOneSocketEstablished() || InitAndCleanup.PleaseReopenSocket == 10)
                            {
                                Thread.Sleep(1000);
                                if (InitAndCleanup.PleaseReopenSocket > 0)
                                {
                                    InitAndCleanup.PleaseReopenSocket--;
                                }

                                // Double check.
                                if (!Common.AtLeastOneSocketEstablished())
                                {
                                    Common.GetMachineName();
                                    Logger.LogDebug("Common.pleaseReopenSocket: " + InitAndCleanup.PleaseReopenSocket.ToString(CultureInfo.InvariantCulture));
                                    Common.ReopenSockets(false);
                                    MachineStuff.NewDesMachineID = Common.DesMachineID = Common.MachineID;
                                }
                            }
                            else
                            {
                                InitAndCleanup.PleaseReopenSocket = 0;
                            }
                        }

                        if (InitAndCleanup.PleaseReopenSocket == InitAndCleanup.REOPEN_WHEN_HOTKEY)
                        {
                            InitAndCleanup.PleaseReopenSocket = 0;
                            Common.ReopenSockets(true);
                        }
                        else if (InitAndCleanup.PleaseReopenSocket == InitAndCleanup.REOPEN_WHEN_WSAECONNRESET)
                        {
                            InitAndCleanup.PleaseReopenSocket = 0;
                            Thread.Sleep(1000);
                            MachineStuff.UpdateClientSockets("REOPEN_WHEN_WSAECONNRESET");
                        }

                        if (Common.RunOnLogonDesktop)
                        {
                            PaintMyNameOnDesktop();
                        }

                        /*
                        if (checkClipboard)
                        {
                            Common.CtrlC = -1;
                            checkClipboard = false;
                            Common.CheckClipboard();
                        }
                        else if (--Common.CtrlC == 0)//Giving some timeout from the time Ctrl+C
                        {
                            if ((Common.GetTick() - Common.LastClipboardEventTime > 5000) && Common.CheckClipboard())
                            {
                                Common.ReHookClipboard();
                            }
                        }
                         * */
                    }

                    // Check for an unexpected helper exit even after a long session.
#if PORTABLE_SINGLE_FILE
                    if (count > 0 && count % 20 == 0 && Tag == null && PortableClipboardProcess.NeedsLaunch)
#else
                    if (count == 600 || count == 1800)
#endif
                    {
                        Helper.RunDDHelper();
                    }

#if !STANDALONE
                    if (count == 600)
                    {
                        if (!Encryption.GeneratedKey)
                        {
                            Encryption.MyKey = Setting.Values.MyKey;

                            if (!Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop)
                            {
                                MachineStuff.ShowMachineMatrix();

                                Common.MatrixForm?.UpdateKeyTextBox();

                                Common.Sk?.Close(false);

                                Common.ShowToolTip("The security key must be auto generated in one of the machines.", 10000);
                            }
                        }
                        else if (!Encryption.KeyCorrupted && !Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop && !Setting.Values.FirstRun && Common.AtLeastOneSocketConnected())
                        {
                            int myKeyDaysToExpire = Setting.Values.MyKeyDaysToExpire;

                            if (myKeyDaysToExpire <= 0)
                            {
                                MachineStuff.ShowMachineMatrix();

                                Common.Sk?.Close(false);

                                string msg = "The security key has expired, please generate a new key.";
                                Common.ShowToolTip(msg, 10000);
                            }
                            else if (myKeyDaysToExpire <= 15)
                            {
                                Common.ShowToolTip(UiLanguage.Format("The security key will expire in {0} days! Please regenerate a new key.", myKeyDaysToExpire), 10000);
                            }
                        }
                    }
#endif
                }

                if (count == 20)
                {
#if SHOW_ON_WINLOGON
                    // if (Common.RunOnLogonDesktop) ShowMouseWithoutBordersUiOnWinLogonDesktop(false);
#endif
                    WinAPI.CheckForDesktopSwitchEvent(true);
                    MachineStuff.UpdateClientSockets("helperTimer_Tick"); // Sockets may be closed by the remote host when both machines switch desktop at the same time.
                }

                count++;
                if (count % 10 == 0) Common.Sk?.RetryLostPeers();
                if (count % 5 == 0)
                {
                    if (Common.RunOnLogonDesktop)
                    {
                        ShowMessageOnLogonDesktop(Common.DesMachineID != ID.ALL);
                    }

                    if (Common.ToggleIcons != null)
                    {
                        Helper.ToggleIcon();
                    }

                    if (count % 20 == 0)
                    {
                        Logger.LogStatistics();

                        // Need to review this code on why it is needed (moved from MoveToMyNeighbourIfNeeded(...))
                        for (int i = 0; i < MachineStuff.MachineMatrix.Length; i++)
                        {
                            if (string.IsNullOrEmpty(MachineStuff.MachineMatrix[i]) && !MachineStuff.InMachineMatrix(Common.MachineName))
                            {
                                MachineStuff.MachineMatrix[i] = Common.MachineName;
                            }
                        }

                        if (count % 600 == 0 && Common.Sk != null)
                        {
                            // Send out Heartbeat every 1 or 5 mins
                            if (Setting.Values.BlockScreenSaver || count % 3000 == 0)
                            {
                                Common.SendAwakeBeat();
                                MachineStuff.RemoveDeadMachines();

                                // GC.Collect();
                                // GC.WaitForPendingFinalizers();
                            }

                            Common.CloseAnUnusedSocket();
                        }
                    }
                    else if ((count % 36005) == 0)
                    {// One hour
                        Event.SaveSwitchCount();

                        int rv = 0;

                        if (!Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop && WinAPI.IsMyDesktopActive() && (rv = Helper.SendMessageToHelper(0x400, IntPtr.Zero, IntPtr.Zero)) <= 0)
                        {
                            Logger.TelemetryLogTrace($"{Helper.HELPER_FORM_TEXT} not found: {rv}", SeverityLevel.Warning);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Log(ex);
            }
            finally
            {
                busy = false;
            }
        }

        private void MenuMachineMatrix_Click(object sender, EventArgs e)
        {
            MachineStuff.ShowMachineMatrix();
        }

        private void FrmScreen_MouseMove(object sender, MouseEventArgs e)
        {
            if (!Core.DragDrop.IsDropping)
            {
                if (Cursor != dotCur)
                {
                    Cursor = dotCur;
                    Refresh();

                    // Application.DoEvents();
                }
            }
        }

        internal void ChangeIcon(int iconCode)
        {
#if PORTABLE_SINGLE_FILE
            // Only live connections affect the portable tray, never clipboard activity.
            return;
#else
            try
            {
                Graphics g;
                Pen p;
#if PORTABLE_SINGLE_FILE
                // Keep the standalone tray icon in sync with the icon embedded in the
                // EXE. Connection/clipboard status overlays are drawn below as before.
                Bitmap bm = StandaloneBranding.CreateProductIconBitmap();
#else
                Bitmap bm = Images.notify_default;
#endif

                /*
                if (curIcon == Common.ICON_ONE)
                {
                    string[] x = Common.MachineMatrix;
                    Graphics g = Graphics.FromImage(bm);
                    if (x != null)
                    {
                        for (int i = 0; i < Common.MAX_MACHINE; i++)
                        {
                            if (x[i].Trim().Length > 0) g.FillEllipse(
                                #if DEBUG
                                Brushes.White,
                                #else
                                Brushes.Salmon,
                                #endif
                                3 + (i % 2) * 16, 3 + (i / 2) * 16, 10, 10);
                        }
                    }
                    g.Dispose();
                }
                */

                if (CurIcon != Common.ICON_ONE)
                {
                    p = new Pen(Color.Red, 2);
                    g = Graphics.FromImage(bm);
                    g.DrawRectangle(p, 1, 1, bm.Width - 2, bm.Height - 2);
                    g.Dispose();
                }

                if (iconCode == Common.ICON_SMALL_CLIPBOARD)
                {
                    g = Graphics.FromImage(bm);
                    g.FillEllipse(Brushes.Blue, 8, 8, 16, 16);
                    g.Dispose();
                }
                else if (iconCode == Common.ICON_BIG_CLIPBOARD)
                {
                    g = Graphics.FromImage(bm);
                    g.FillEllipse(Brushes.Yellow, 8, 8, 16, 16);
                    g.Dispose();
                }
                else if (iconCode == Common.ICON_ERROR)
                {
                    g = Graphics.FromImage(bm);
                    g.FillEllipse(Brushes.Red, 8, 8, 16, 16);
                    g.Dispose();
                }

#if DEBUG
                p = new Pen(Color.White, 4);
                g = Graphics.FromImage(bm);
                g.DrawRectangle(p, 6, 6, bm.Width - 12, bm.Height - 12);
                g.Dispose();
                p.Dispose();
#endif

                Logger.LogDebug($"Changing icon to {iconCode}.");

                if (NotifyIcon.Icon != null)
                {
                    NativeMethods.DestroyIcon(NotifyIcon.Icon.Handle);
                }

                NotifyIcon.Icon = Icon.FromHandle(bm.GetHicon());
                bm.Dispose();
            }
            catch (Exception e)
            {
                Logger.Log(e);
            }
#endif
        }

        internal void MenuAllPC_Click(object sender, EventArgs e)
        {
            Logger.LogDebug("menuAllPC_Click");
            MachineStuff.SwitchToMultipleMode(MenuAllPC.Checked, true);
            CurIcon = MenuAllPC.Checked ? Common.ICON_ALL : Common.ICON_ONE;
            ChangeIcon(CurIcon);
        }

        internal void UpdateMultipleModeIconAndMenu()
        {
            Common.DoSomethingInUIThread(() =>
            {
                MenuAllPC.Checked = MachineStuff.NewDesMachineID == ID.ALL;
                CurIcon = MenuAllPC.Checked ? Common.ICON_ALL : Common.ICON_ONE;
                ChangeIcon(CurIcon);
            });
        }

        // private bool checkClipboard = false;
        protected override void WndProc(ref Message m)
        {
            const int WM_ENDSESSION = 0x0016;
            const int WM_QUERYENDSESSION = 0x0011;

            // const int WM_DRAWCLIPBOARD = 0x0308;
            // const int WM_CHANGECBCHAIN = 0x030D;
            switch (m.Msg)
            {
                case 0x001A: // WM_SETTINGCHANGE
                case 0x007E: // WM_DISPLAYCHANGE
                case 0x02E0: // WM_DPICHANGED
                case 0x031A: // WM_THEMECHANGED
                    trayStyleChanged = true;
                    break;
                /*
                case WM_DRAWCLIPBOARD:
                    if (Common.NextClipboardViewer != IntPtr.Zero && Common.NextClipboardViewer != this.Handle)
                    {
                        int rv = NativeMethods.SendMessage(Common.NextClipboardViewer, m.Msg, m.WParam, m.LParam);
                        Common.Log("SendMessage returned " + rv.ToString(CultureInfo.CurrentCulture));
                    }

                    if (Common.GetTick() - Common.LastClipboardEventTime < 1000)
                    {
                        Common.Log("GetTick() - lastClipboardEventTime < 1000");
                        Common.LastClipboardEventTime = Common.GetTick();
                        return;
                    }
                    Common.LastClipboardEventTime = Common.GetTick();

                    checkClipboard = true;//Do the task in a next message loop.
                    break;

                case WM_CHANGECBCHAIN:
                    if (m.WParam == Common.NextClipboardViewer)
                        Common.NextClipboardViewer = m.LParam;
                    else
                        if (Common.NextClipboardViewer != IntPtr.Zero && Common.NextClipboardViewer != this.Handle)
                        {
                            int rv = NativeMethods.SendMessage(Common.NextClipboardViewer, m.Msg, m.WParam, m.LParam);
                            Common.Log("SendMessage returned " + rv.ToString(CultureInfo.CurrentCulture));
                        }
                    break;
                */

                case NativeMethods.WM_SHOW_DRAG_DROP:
                    TransferDragVisual.MoveImage();
                    break;

                case NativeMethods.WM_HIDE_DRAG_DROP:
                    TransferDragVisual.HideImage();
                    Helper.MainFormDot();

                    /*
                    this.Width = 1;
                    this.Height = 1;
                    this.Left = 0;
                    this.Top = 0;
                    //this.Hide();
                    //Common.MainFormVisible = false;
                     * */

                    if (Cursor != dotCur)
                    {
                        Cursor = dotCur;
                    }

                    break;

                case NativeMethods.WM_HIDE_DD_HELPER:
                    Helper.MainForm3Pixels();
                    Common.MMSleep(0.2);
                    if (m.WParam.ToInt32() == 1)
                    {
                        InputSimulation.MouseUp(); // A file is being dragged
                    }

                    IntPtr h = Helper.HelperWindow;

                    if (h.ToInt32() > 0)
                    {
                        Logger.LogDebug("Hide Mouse Without Borders Helper.");

                        // Common.ShowWindow(h, 1);
                        _ = NativeMethods.ShowWindow(h, 0);

                        // Common.SetWindowPos(h, Common.HWND_NOTOPMOST, 10, 10, 50, 50, 0);
                        // Common.SetWindowPos(h, Common.HWND_TOPMOST, 0, 0, 800, 60, 0);// For debug
                    }

                    break;

                case NativeMethods.WM_CHECK_EXPLORER_DRAG_DROP:
                    Logger.LogDebug("Got WM_CHECK_EXPLORER_DRAG_DROP!");
                    Core.DragDrop.DragDropStep04();
                    break;

                case NativeMethods.WM_QUIT:
                    // Quit(true);
                    break;

                case NativeMethods.WM_SWITCH:
                    break;

                case WM_QUERYENDSESSION:
                    Logger.LogDebug("WM_QUERYENDSESSION...");
                    Service.StartServiceAndSendLogoffSignal();
                    break;

                case WM_ENDSESSION:
                    Quit(true, true);
                    break;

                case NativeMethods.WM_SHOW_SETTINGS_FORM:
                    if (!Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop)
                    {
                        MachineStuff.ShowMachineMatrix();
                    }

                    break;

                default:
                    base.WndProc(ref m);
                    break;
            }
        }

        private void NotifyIcon_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                MachineStuff.ShowMachineMatrix();
            }
        }

        internal void SetTrayIconText(string value)
        {
            if (IsDisposed || Disposing) return;
            if (InvokeRequired) { Common.DoSomethingInUIThread(() => SetTrayIconText(value)); return; }
            if (NotifyIcon.Text != value) NotifyIcon.Text = value;
        }

        private readonly NotificationGate notificationGate = new();
        private Timer forcedNotificationRestoreTimer;
        private bool pendingBalloonOpensSettings;
        private bool pendingBalloonIsKeyMismatch;
        private readonly KeyMismatchReminder keyMismatchReminder = new();
        private bool trayShowsKeyMismatch;

        // Bounded forced warning for a key mismatch. The first balloon
        // is always forced (pairing is blocked and must not fail
        // silently), but a mismatch that nobody can fix right now - the
        // peer is off, pairing is deliberately deferred, or a stray LAN
        // machine keeps trying a wrong key - must not balloon every
        // five minutes forever (288 a day). Policy:
        //   * at most MaxNotifications balloons in any rolling
        //     NotificationWindow, however often the flag flaps as a
        //     good peer reconnects and clears it between bad attempts;
        //     after that only the tray marker remains;
        //   * repeats back off (5 min, then 15 min + jitter) and never
        //     come closer than MinInterval, even across episodes;
        //   * clicking the balloon acknowledges it and pauses balloons
        //     for AcknowledgePause (the tray marker stays);
        //   * while Settings is open the user is already where the key
        //     is fixed, so no balloon and no budget is spent - closing
        //     Settings with the mismatch still present notifies then;
        //   * an episode whose newest invalid-key evidence is
        //     StaleEvidence old (peer shut down / stopped trying) is
        //     expired by the caller, clearing the flag and the marker.
        internal sealed class KeyMismatchReminder
        {
            internal const long RepeatIntervalMilliseconds = 5 * 60 * 1000;
            internal const long SecondRepeatIntervalMilliseconds = 15 * 60 * 1000;
            internal const long MinIntervalMilliseconds = 60 * 1000;
            internal const long JitterMaxMilliseconds = 60 * 1000;
            internal const int MaxNotifications = 3;
            internal const long NotificationWindowMilliseconds = 6 * 60 * 60 * 1000;
            internal const long AcknowledgePauseMilliseconds = 4 * 60 * 60 * 1000;
            internal const long StaleEvidenceMilliseconds = 4 * 60 * 60 * 1000;
            // A socket born this recently may be a handshake that has
            // not been judged invalid yet; never expire under it.
            internal const long RecentSocketGraceMilliseconds = 2 * 60 * 1000;

            private readonly System.Collections.Generic.List<long> notifiedAt = new();
            private long? episodeFirstSeenAt;
            private long nextDueAt;
            private long acknowledgedUntil;

            // Deterministic jitter (same episode, same schedule on
            // every tick) so a fleet of machines that mismatched at
            // once does not re-balloon in lockstep.
            internal static long JitterMilliseconds(long episodeFirstSeenAt, int notificationIndex)
            {
                long hash = episodeFirstSeenAt * 31 + notificationIndex * 2654435761L;
                hash ^= hash >> 16;
                return (hash & long.MaxValue) % (JitterMaxMilliseconds + 1);
            }

            // Whether the mismatch flag is stale: first seen long ago,
            // no invalid-key socket that young, and no socket at all
            // young enough to be an unjudged handshake. Fresh attempts
            // (a peer still retrying) keep the evidence young and the
            // flag - and tray marker - truthful; the balloon cap, not
            // expiry, is what silences those.
            internal static bool IsStaleEvidence(
                long episodeFirstSeenAt,
                long? newestInvalidKeySocketAt,
                long? newestSocketAt,
                long nowMilliseconds) =>
                nowMilliseconds - episodeFirstSeenAt >= StaleEvidenceMilliseconds &&
                (!newestInvalidKeySocketAt.HasValue ||
                    nowMilliseconds - newestInvalidKeySocketAt.Value >= StaleEvidenceMilliseconds) &&
                (!newestSocketAt.HasValue ||
                    nowMilliseconds - newestSocketAt.Value >= RecentSocketGraceMilliseconds);

            // Records the episode start (also while Settings suppresses
            // the balloon) and reports whether the flag has expired.
            // Returns the effective mismatch: false when expired, so
            // the caller can clear the global flag and tray marker.
            internal bool Observe(
                bool keyMismatch,
                long nowMilliseconds,
                long? newestInvalidKeySocketAt,
                long? newestSocketAt)
            {
                if (!keyMismatch)
                {
                    episodeFirstSeenAt = null;
                    nextDueAt = 0;
                    return false;
                }

                episodeFirstSeenAt ??= nowMilliseconds;
                if (!IsStaleEvidence(
                        episodeFirstSeenAt.Value,
                        newestInvalidKeySocketAt,
                        newestSocketAt,
                        nowMilliseconds))
                {
                    return true;
                }

                episodeFirstSeenAt = null;
                nextDueAt = 0;
                return false;
            }

            internal void Acknowledge(long nowMilliseconds) =>
                acknowledgedUntil = Math.Max(
                    acknowledgedUntil, nowMilliseconds + AcknowledgePauseMilliseconds);

            internal bool ShouldNotify(bool keyMismatch, long nowMilliseconds) =>
                ShouldNotify(keyMismatch, nowMilliseconds, settingsVisible: false);

            internal bool ShouldNotify(
                bool keyMismatch, long nowMilliseconds, bool settingsVisible)
            {
                if (!keyMismatch)
                {
                    episodeFirstSeenAt = null;
                    nextDueAt = 0;
                    return false;
                }

                episodeFirstSeenAt ??= nowMilliseconds;
                PruneWindow(nowMilliseconds);
                if (settingsVisible ||
                    nowMilliseconds < acknowledgedUntil ||
                    notifiedAt.Count >= MaxNotifications)
                {
                    return false;
                }

                if (notifiedAt.Count > 0)
                {
                    long last = notifiedAt[^1];
                    if (nowMilliseconds - last < MinIntervalMilliseconds ||
                        nowMilliseconds < nextDueAt)
                    {
                        return false;
                    }
                }

                notifiedAt.Add(nowMilliseconds);
                // First repeat after the plain interval (a missed first
                // balloon is retried promptly); the last one backs off
                // further and is jittered.
                nextDueAt = nowMilliseconds + (notifiedAt.Count <= 1
                    ? RepeatIntervalMilliseconds
                    : SecondRepeatIntervalMilliseconds +
                        JitterMilliseconds(episodeFirstSeenAt.Value, notifiedAt.Count));
                return true;
            }

            private void PruneWindow(long nowMilliseconds) =>
                notifiedAt.RemoveAll(
                    at => nowMilliseconds - at >= NotificationWindowMilliseconds);
        }

        // Settings counts as visible only when the user can actually
        // see and use it; a minimized window must not mute the warning.
        internal static bool SettingsSuppressesKeyMismatchBalloon(
            bool settingsExists, bool settingsVisible, bool settingsMinimized) =>
            settingsExists && settingsVisible && !settingsMinimized;

        // The tray hover text distinguishes a key mismatch from a plain
        // disconnect, within the shell's 127-character limit and without
        // stacking the marker on repeated refreshes.
        internal static string TrayTextWithKeyMismatch(string baseText, bool keyMismatch)
        {
            string marker = "\n" + UiLanguage.Text("\u25CF Key mismatch");
            string text = baseText ?? string.Empty;
            // Strip a marker in either language before deciding, so a
            // language switch cannot leave the old one behind.
            foreach (string known in new[] { "\n\u25CF Key mismatch", "\n\u25CF \u5BC6\u94A5\u4E0D\u5339\u914D" })
            {
                if (text.EndsWith(known, StringComparison.Ordinal))
                {
                    text = text[..^known.Length];
                }
            }

            if (!keyMismatch)
            {
                return text;
            }

            if (text.Length + marker.Length > 127)
            {
                // Defensive bounds: the marker alone can fill (or
                // overfill) the shell limit if a translation grows,
                // leaving no room for any base text. Never index or
                // slice with a non-positive keep, and never split a
                // surrogate pair (a lone half renders as a
                // replacement glyph).
                if (marker.Length >= 127)
                {
                    int markerKeep = 127;
                    if (char.IsHighSurrogate(marker[markerKeep - 1]))
                    {
                        markerKeep--;
                    }

                    return marker[..markerKeep];
                }

                // Reserve one character for the ellipsis so a cut peer
                // name reads as truncated.
                int keep = 127 - marker.Length - 1;
                if (keep <= 0)
                {
                    return marker;
                }

                if (char.IsHighSurrogate(text[keep - 1]))
                {
                    keep--;
                }

                text = text[..keep] + "\u2026";
            }

            return text + marker;
        }

        internal static int ClampNotificationTimeout(bool forceShow, int timeOutInMilliseconds) =>
            forceShow
                ? Math.Clamp(timeOutInMilliseconds, 1000, 30000)
                : Math.Clamp(timeOutInMilliseconds, 1000, 5000);

        // Owned here, not by the settings window, so the warning works
        // after Settings is closed. Runs on the UI thread from the
        // helper timer.
        private void CheckKeyMismatchNotification()
        {
            long now = Environment.TickCount64;
            bool keyMismatch = SocketStuff.InvalidKeyFound &&
                !Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop;
            if (keyMismatch)
            {
                // Expire a flag nobody has refreshed for hours (peer
                // shut down, pairing deferred, one stray attempt):
                // without this the tray marker - and, before the cap,
                // the balloon - outlived the cause indefinitely. A
                // trusted reconnect or applying a new key clears the
                // flag immediately, long before this timeout. Sample
                // the invalid-key generation before the evidence: a
                // fresh NoteInvalidKey landing after the evidence was
                // read bumps the generation, so the compare-and-clear
                // below fails instead of wiping the new episode's flag
                // (and its tray marker) on stale evidence.
                long invalidKeyGeneration = SocketStuff.InvalidKeyGeneration;
                (long? newestInvalid, long? newestAny) = KeyMismatchEvidence();
                if (!keyMismatchReminder.Observe(keyMismatch, now, newestInvalid, newestAny) &&
                    SocketStuff.TryClearInvalidKeyFound(invalidKeyGeneration))
                {
                    keyMismatch = false;
                }

                // If the clear lost the race, keyMismatch stays true:
                // the tray marker is kept and the next tick re-evaluates
                // against the fresh evidence.
            }
            else
            {
                keyMismatchReminder.Observe(false, now, null, null);
            }

            if (keyMismatch != trayShowsKeyMismatch)
            {
                trayShowsKeyMismatch = keyMismatch;
                if (keyMismatch)
                {
                    SetTrayIconText(TrayTextWithKeyMismatch(NotifyIcon.Text, keyMismatch: true));
                }
                else
                {
                    RefreshTray(force: true);
                }
            }
            else if (keyMismatch)
            {
                // RefreshTray may have rewritten the hover text.
                SetTrayIconText(TrayTextWithKeyMismatch(NotifyIcon.Text, keyMismatch: true));
            }

            FrmMatrix settings = Common.MatrixForm;
            bool settingsVisible = SettingsSuppressesKeyMismatchBalloon(
                settings != null && !settings.IsDisposed,
                settings?.Visible ?? false,
                settings?.WindowState == FormWindowState.Minimized);
            if (!keyMismatchReminder.ShouldNotify(keyMismatch, now, settingsVisible))
            {
                return;
            }

            // A key mismatch blocks pairing entirely, so it is shown
            // even when background notifications are off (their
            // default); otherwise first pairing fails silently apart
            // from the tray/tile status. Clicking the balloon opens
            // Settings and pauses further balloons (see
            // NotifyIcon_BalloonTipClicked). Called directly, not via
            // Common.ShowToolTip, so the click can be told apart from
            // other forced balloons; this already runs on the UI thread.
            ShowToolTip(
                UiLanguage.Format("Security Keys not matched.\r\nVerify that you entered the same key in all machines.\r\nAnd make sure you run the same version of {0} in all machines.\r\n{1}\r\nThis version: {2}",
                    Application.ProductName, KeyNotMatchedMachines(), FrmAbout.AssemblyVersion),
                20000,
                ToolTipIcon.Warning,
                forceShow: true,
                isKeyMismatch: true);
        }

        // Newest invalid-key evidence from the sockets still tracked
        // and the last invalid-key note (pure for tests). InvalidKey
        // sockets are pruned after about a minute, so socket evidence
        // alone would look stale hours before the reminder's expiry
        // window even though a peer kept retrying; the noted tick
        // survives pruning. A non-positive noted tick means none was
        // recorded.
        internal static long? CombineNewestInvalidKeyTick(
            long? socketInvalidTick, long lastInvalidKeyTick)
        {
            if (lastInvalidKeyTick <= 0)
            {
                return socketInvalidTick;
            }

            return !socketInvalidTick.HasValue
                || lastInvalidKeyTick > socketInvalidTick.Value
                    ? lastInvalidKeyTick
                    : socketInvalidTick;
        }

        // Newest socket birth times (TickCount64) as mismatch evidence:
        // the newest invalid-key socket, and the newest socket of any
        // kind (a just-born one may be an unjudged handshake). The
        // invalid side also folds in SocketStuff.LastInvalidKeyTick:
        // the caller sampled the invalid-key generation before this
        // read, so a fresh note landing during it bumps the generation
        // and the compare-and-clear fails instead of wiping the new
        // episode on stale evidence.
        private static (long? NewestInvalid, long? NewestAny) KeyMismatchEvidence()
        {
            long? newestInvalid = null;
            long? newestAny = null;
            SocketStuff sk = Common.Sk;
            if (sk != null)
            {
                lock (sk.TcpSocketsLock)
                {
                    if (sk.TcpSockets != null)
                    {
                        foreach (TcpSk t in sk.TcpSockets)
                        {
                            if (t == null)
                            {
                                continue;
                            }

                            if (!newestAny.HasValue || t.BirthTime > newestAny.Value)
                            {
                                newestAny = t.BirthTime;
                            }

                            if (t.Status == SocketStatus.InvalidKey &&
                                (!newestInvalid.HasValue || t.BirthTime > newestInvalid.Value))
                            {
                                newestInvalid = t.BirthTime;
                            }
                        }
                    }
                }
            }

            newestInvalid = CombineNewestInvalidKeyTick(
                newestInvalid, SocketStuff.LastInvalidKeyTick);
            return (newestInvalid, newestAny);
        }

        private static string KeyNotMatchedMachines()
        {
            var names = new System.Collections.Generic.List<string>();
            SocketStuff sk = Common.Sk;
            if (sk != null)
            {
                lock (sk.TcpSocketsLock)
                {
                    if (sk.TcpSockets != null)
                    {
                        foreach (TcpSk t in sk.TcpSockets)
                        {
                            if (t.Status == SocketStatus.InvalidKey &&
                                !names.Contains(t.MachineName))
                            {
                                names.Add(t.MachineName);
                            }
                        }
                    }
                }
            }

            return string.Join(" ", names.ConvertAll(name => "[" + name + "]"));
        }

        private void NotifyIcon_BalloonTipClicked(object sender, EventArgs e)
        {
            if (!pendingBalloonOpensSettings)
            {
                return;
            }

            pendingBalloonOpensSettings = false;
            if (pendingBalloonIsKeyMismatch)
            {
                // The user has seen it and is opening Settings to fix
                // it (or to defer pairing): pause repeat balloons.
                // The tray marker remains until the cause clears.
                pendingBalloonIsKeyMismatch = false;
                keyMismatchReminder.Acknowledge(Environment.TickCount64);
            }
            if (!Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop)
            {
                MachineStuff.ShowMachineMatrix();
            }
        }

        private void NotifyIcon_BalloonTipClosed(object sender, EventArgs e)
        {
            pendingBalloonOpensSettings = false;
            pendingBalloonIsKeyMismatch = false;
            // The balloon is gone; a tray icon shown only to anchor it
            // does not need to linger for the rest of the timeout.
            RestoreForcedNotificationTrayIcon();
        }

        private void DisposeForcedNotificationRestoreTimer()
        {
            forcedNotificationRestoreTimer?.Stop();
            forcedNotificationRestoreTimer?.Dispose();
            forcedNotificationRestoreTimer = null;
        }

        private void RestoreForcedNotificationTrayIcon()
        {
            if (forcedNotificationRestoreTimer == null)
            {
                return;
            }

            DisposeForcedNotificationRestoreTimer();
            if (!IsDisposed && !Disposing)
            {
                NotifyIcon.Visible = Setting.Values.ShowOriginalUI;
            }
        }

        // forceShow is for failures the user must see even with background
        // notifications off (the default): a security-key mismatch or a
        // service that failed to start. It bypasses the notification
        // switch and the gate's 5-second rate clamp, and keeps the
        // requested display time instead of clamping it to 5 seconds.
        // Callers reach this through Common.ShowToolTip(..., forceShow),
        // which must forward the flag here.
        internal void ShowToolTip(string txt, int timeOutInMilliseconds, ToolTipIcon icon, bool forceShow = false, bool isKeyMismatch = false)
        {
            if (Disposing || IsDisposed || Common.RunOnLogonDesktop || Common.RunOnScrSaverDesktop)
                return;
            if (!forceShow &&
                (!NotifyIcon.Visible || !notificationGate.Allow(Setting.Values.ShowClipNetStatus, txt, Environment.TickCount64)))
                return;

            int timeout = ClampNotificationTimeout(forceShow, timeOutInMilliseconds);
            pendingBalloonOpensSettings = forceShow;
            // Any new balloon supersedes the previous prompt, so a
            // click is never attributed to the wrong warning.
            pendingBalloonIsKeyMismatch = forceShow && isKeyMismatch;
            if (forceShow && (!NotifyIcon.Visible || forcedNotificationRestoreTimer != null))
            {
                // A forced warning still needs a tray icon to anchor to.
                // Show it only for the balloon, then restore the user's
                // tray visibility choice. A second forced balloon while
                // the icon is temporarily shown resets the restore
                // timer, so the icon cannot vanish mid-balloon.
                NotifyIcon.Visible = true;
                DisposeForcedNotificationRestoreTimer();
                var restoreTimer = new Timer { Interval = timeout };
                forcedNotificationRestoreTimer = restoreTimer;
                restoreTimer.Tick += (_, _) =>
                {
                    restoreTimer.Stop();
                    restoreTimer.Dispose();
                    if (ReferenceEquals(forcedNotificationRestoreTimer, restoreTimer))
                    {
                        forcedNotificationRestoreTimer = null;
                        if (!IsDisposed && !Disposing)
                        {
                            NotifyIcon.Visible = Setting.Values.ShowOriginalUI;
                        }
                    }
                };
                restoreTimer.Start();
            }

            NotifyIcon.ShowBalloonTip(timeout, Application.ProductName, txt, icon);
        }

        private void MenuSendScreenCaptureClick(object sender, EventArgs e)
        {
            string menuCaption = (sender as ToolStripMenuItem).Text;
            string captureFile = Common.CaptureScreen();

            if (captureFile != null && File.Exists(captureFile))
            {
                if (menuCaption.Equals("Myself", StringComparison.OrdinalIgnoreCase))
                {
                    Common.OpenImage(captureFile);
                }
                else
                {
                    Common.SendImage(menuCaption, captureFile);
                }
            }
        }

        private void MenuGetScreenCaptureClick(object sender, EventArgs e)
        {
            string menuCaption = (sender as ToolStripMenuItem).Text;

            // Send CaptureScreenCommand
            ID des = menuCaption.Equals("All", StringComparison.OrdinalIgnoreCase) ? ID.ALL : MachineStuff.IdFromName(menuCaption);
            Common.SendPackage(des, PackageType.CaptureScreenCommand);
        }

        private void FrmScreen_Shown(object sender, EventArgs e)
        {
            MachineStuff.AssertOneInstancePerDesktopSession();

            Common.MainForm = this;
            Hide();
            if (!Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop)
            {
                try { DurableTransfers.Initialize(); }
                catch (Exception error) { Logger.Log(error); TransferDialogs.Alert(UiLanguage.Format("Transfer recovery could not be loaded: {0}", error.Message), Application.ProductName); }
            }
            if (!Common.RunOnLogonDesktop && !Common.RunOnScrSaverDesktop)
            {
                NotifyIcon.Visible = Setting.Values.ShowOriginalUI;
            }

            if (Program.ShowServiceModeErrorTooltip)
            {
                Common.ShowToolTip("Couldn't start the service, so this copy is running without service mode. Check Settings > Installation.", 10000, forceShow: true);
            }
        }

        private void MenuAbout_Click(object sender, EventArgs e)
        {
            if (Common.AboutForm == null)
            {
                _ = (Common.AboutForm = new FrmAbout()).ShowDialog();
            }
            else
            {
                Common.AboutForm.Activate();
            }
        }

#if SHOW_ON_WINLOGON
        private void ShowMouseWithoutBordersUiOnWinLogonDesktop(bool initMenuState)
        {
            Common.PaintCount = 0;
            try
            {
                if (initMenuState)
                {
                    HideMenuWhenRunOnLogonDesktop();
                }

#if !USING_FORM
                PaintMyNameOnDesktop();
#else
                if (fLogon == null) fLogon = new frmLogon();
                fLogon.Show();
                fLogon.LabelDesktop.ContextMenuStrip = fLogon.ContextMenuStrip = MainMenu;
#endif
            }
            catch (Exception e)
            {
                Logger.Log(e);
            }
        }

        internal void HideMenuWhenRunOnLogonDesktop()
        {
            menuHelp.Visible = false;
            menuGetScreenCapture.Visible = false;
            menuSendScreenCapture.Visible = false;
            toolStripSeparator1.Visible = false;
            toolStripSeparator2.Visible = false;
            menuAbout.Visible = false;
            menuMachineMatrix.Visible = false;
            menuReinstallKeyboardAndMouseHook.Visible = false;
            toolStripMenuItem1.Visible = false;
            toolStripMenuItem2.Visible = false;
            menuExit.Visible = false;
        }
#endif

        private void MainMenu_MouseLeave(object sender, EventArgs e)
        {
#if SHOW_ON_WINLOGON
            if (Common.RunOnLogonDesktop)
            {
                MainMenu.Hide();
                Thread.Sleep(50);
                PaintMyNameOnDesktop();
            }
#endif
        }

        private int colorB = 240;
        private int colorBlueDelta = 5;
        private bool turnedOff = true;

        internal void ShowMessageOnLogonDesktop(bool turnOff)
        {
            if (turnOff && turnedOff)
            {
                colorB = 240;
                colorBlueDelta = 5;
                return;
            }

            turnedOff = false;
            IntPtr hDesktop = NativeMethods.GetDesktopWindow();
            IntPtr hdc = NativeMethods.GetWindowDC(hDesktop);
            int textLengthInPixels;

            if (hdc != IntPtr.Zero)
            {
                NativeMethods.RECT r;
                string machineMatrix = Application.ProductName + " is in multiple mode, keyboard may repeat in all machines: ";
                r.Top = 0;
                r.Left = Common.ScreenWidth / 5;
                r.Right = Common.ScreenWidth - (Common.ScreenWidth / 5);
                r.Bottom = 20;

                for (int i = 0; i < MachineStuff.MAX_MACHINE; i++)
                {
                    string newMachine = MachineStuff.MachineMatrix[i].Trim();

                    if (MachineStuff.MachinePool.TryFindMachineByName(newMachine, out MachineInf inf) && MachinePool.IsAlive(inf))
                    {
                        machineMatrix += "[" + inf.Name.Trim() + "]";
                    }
                }

                if (turnOff)
                {
                    turnedOff = true;
                    colorBlueDelta = -40;
                    colorB = 0;
                }
                else
                {
                    colorBlueDelta = colorB == 255 ? -colorBlueDelta : colorB == 240 ? colorBlueDelta > 0 ? 5 : -40 : colorB == 0 ? -colorBlueDelta : colorBlueDelta;
                    colorB += colorBlueDelta;
                }

                _ = NativeMethods.SetBkColor(hdc, 0);
                _ = NativeMethods.SetTextColor(hdc, colorB << 8);
                _ = NativeMethods.DrawText(hdc, machineMatrix, machineMatrix.Length, ref r, 0x1 | 0x4 | 0x100 | 0x400);
                textLengthInPixels = r.Right - r.Left;
                r.Left = (Common.ScreenWidth - textLengthInPixels) / 2;
                r.Right = r.Left + textLengthInPixels;
                _ = NativeMethods.DrawText(hdc, machineMatrix, machineMatrix.Length, ref r, 0x1 | 0x4 | 0x100);
                _ = NativeMethods.ReleaseDC(hDesktop, hdc);
            }
        }

#if SHOW_ON_WINLOGON
        private const byte MIN_COLOR = 185;
        private const byte MAX_COLOR = 255;
        private const byte MIN_COLOR_DOWN = 10;
        private byte paintColorR = MIN_COLOR;
        private byte paintColorG = MIN_COLOR;
        private byte paintColorB = MIN_COLOR;
        private bool paintColorDown;

        internal void PaintMyNameOnDesktop()
        {
            if (Setting.Values.HideLogonLogo)
            {
                return;
            }

            if (Common.PaintCount > 1500)
            {
                return; // running for 5 mins only
            }

            Common.PaintCount++;
            IntPtr hDesktop = NativeMethods.GetDesktopWindow();
            IntPtr hdc = NativeMethods.GetWindowDC(hDesktop);
            if (hdc != IntPtr.Zero)
            {
                int c;

                // int rv = NativeMethods.DrawText(hdc, Common.BinaryName, 10, ref r, 0);
                for (int i = 0; i < logonLogo.GetUpperBound(0); i++)
                {
                    for (int j = 0; j < logonLogo.GetUpperBound(1); j++)
                    {
                        if (logonLogo[i, j] != -1)
                        {
                            c = logonLogo[i, j];
                            if (c == 0xFFFFFF)
                            {
                                c = (paintColorB << 16) | (paintColorG << 8) | paintColorR;
                            }

                            int rv = (int)NativeMethods.SetPixel(hdc, i, j, (uint)c);
                        }
                    }
                }

                // Common.Log("PaintMyNameOnDesktop: last rv = " + rv.ToString(CultureInfo.CurrentCulture));
                _ = NativeMethods.ReleaseDC(hDesktop, hdc);
            }

            if (!paintColorDown)
            {
                if (paintColorR < MAX_COLOR)
                {
                    paintColorR += MIN_COLOR_DOWN;
                }
                else
                {
                    if (paintColorG < MAX_COLOR)
                    {
                        paintColorG += MIN_COLOR_DOWN;
                    }
                    else
                    {
                        if (paintColorB < MAX_COLOR)
                        {
                            paintColorB += MIN_COLOR_DOWN;
                        }
                        else
                        {
                            paintColorDown = true;
                        }
                    }
                }
            }
            else
            {
                if (paintColorB > MIN_COLOR)
                {
                    paintColorB -= MIN_COLOR_DOWN;
                }
                else
                {
                    if (paintColorR > MIN_COLOR)
                    {
                        paintColorR -= MIN_COLOR_DOWN;
                    }
                    else
                    {
                        if (paintColorG > MIN_COLOR)
                        {
                            paintColorG -= MIN_COLOR_DOWN;
                        }
                        else
                        {
                            paintColorDown = false;
                        }
                    }
                }
            }
        }
#endif

        private void MenuHelp_Click(object sender, EventArgs e)
        {
        }

        internal void MenuReinstallKeyboardAndMouseHook_Click(object sender, EventArgs e)
        {
            Common.DoSomethingInTheInputCallbackThread(() =>
            {
                if (Common.Hook != null)
                {
                    Common.Hook.Stop();
                    Common.Hook = null;
                }

                Common.InputCallbackForm.Close();
                Common.InputCallbackForm = null;
                Program.StartInputCallbackThread();
            });
        }

        private void MenuGenDumpFile_Click(object sender, EventArgs e)
        {
            int l = Setting.Values.DumpObjectsLevel;
            if (l is > 0 and < 10)
            {
                try
                {
                    string logFile = Path.Combine(Common.RunWithNoAdminRight ? Path.GetTempPath() : Path.GetDirectoryName(Application.ExecutablePath), "MagicMouse.log");
                    var log = Logger.DumpObjects(l);
                    File.WriteAllText(logFile, log);
                    if (Common.RunOnLogonDesktop || Common.RunOnScrSaverDesktop)
                    {
                        _ = MessageBox.Show(UiLanguage.Format("Dump file created: {0}", logFile), Application.ProductName);
                    }
                    else
                    {
                        Common.ShowToolTip(UiLanguage.Format("Dump file created: {0} and placed in the Clipboard.", logFile), 10000);
                        Clipboard.SetText(logFile);
                    }
                }
                catch (Exception ex)
                {
                    // The stack trace goes to the log, not to the user.
                    Logger.Log(ex);
                    _ = MessageBox.Show(
                        UiLanguage.Format("The dump file could not be created. Details were written to the log.\r\n\r\n{0}", ex.Message),
                        Application.ProductName);
                }
            }
        }

        private void MainMenu_Opening(object sender, CancelEventArgs e)
        {
#if PORTABLE_SINGLE_FILE
            RefreshPortableMenu();
#else
            UpdateMenu();
#endif
        }
    }
}
