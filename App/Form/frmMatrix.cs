// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

using Microsoft.PowerToys.Telemetry;

// <summary>
//     Matrix/Settings form.
// </summary>
// <history>
//     2008 created by Truong Do (ductdo).
//     2009-... modified by Truong Do (TruongDo).
//     2023- Included in PowerToys.
// </history>
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;

using Clipboard = MouseWithoutBorders.Core.Clipboard;
using Timer = System.Windows.Forms.Timer;

[module: SuppressMessage("Microsoft.Globalization", "CA1300:SpecifyMessageBoxOptions", Scope = "member", Target = "MouseWithoutBorders.frmMatrix.#buttonOK_Click(System.Object,System.EventArgs)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.frmMatrix.#buttonSendHello_Click(System.Object,System.EventArgs)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Globalization", "CA1304:SpecifyCultureInfo", Scope = "member", Target = "MouseWithoutBorders.frmMatrix.#frmMatrix_Load(System.Object,System.EventArgs)", MessageId = "System.String.ToLower", Justification = "Dotnet port with style preservation")]

// [module: SuppressMessage("Microsoft.Mobility", "CA1601:DoNotUseTimersThatPreventPowerStateChanges", Scope = "member", Target = "MouseWithoutBorders.frmMatrix.#ChangeUI2OneRow(System.Boolean)")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.frmMatrix.#logoTimer_Tick(System.Object,System.EventArgs)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Usage", "CA2213:DisposableFieldsShouldBeDisposed", Scope = "member", Target = "MouseWithoutBorders.frmMatrix.#Dispose(System.Boolean)", MessageId = "logoBitmap", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Mobility", "CA1601:DoNotUseTimersThatPreventPowerStateChanges", Scope = "member", Target = "MouseWithoutBorders.frmMatrix.#frmMatrix_Shown(System.Object,System.EventArgs)", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Scope = "member", Target = "MouseWithoutBorders.frmMatrix.#PaintMyLogo()", Justification = "Dotnet port with style preservation")]
[module: SuppressMessage("Style", "IDE1006:Naming Styles", Scope = "member", Target = "~M:MouseWithoutBorders.FrmMatrix.M_EnabledChanged(System.Object,System.EventArgs)", Justification = "Dotnet port with style preservation")]

namespace MouseWithoutBorders
{
    internal partial class FrmMatrix : System.Windows.Forms.Form, IDisposable
    {
#pragma warning disable CA2213 // Disposing is done by ComponentResourceManager
        private Timer helperTimer;
#pragma warning restore CA2213
        private bool formShown;
        private int formOrgHeight;
        private bool matrixOneRow;

        internal FrmMatrix()
        {
            InitializeComponent();

            textBoxEnc.Font = new System.Drawing.Font(Control.DefaultFont.Name, 12F, System.Drawing.FontStyle.Bold, System.Drawing.GraphicsUnit.Point, 0);

            Text = Application.ProductName + " " + Application.ProductVersion + " - Settings";
            toolTip.ToolTipTitle = Application.ProductName;
            Deactivate += (_, _) =>
            {
                HideDisabledTip();
                toolTip.Active = false;
            };
            Activated += (_, _) => toolTip.Active = true;
            labelExitMM.Text = "Exit the application, Ctrl+Alt+Shift+:";
            textBoxMachineName2IP.Text = Setting.Values.Name2IP;
            ipMappingsSnapshot = textBoxMachineName2IP.Text;
            FormClosing += FrmMatrix_FormClosing;
            ConfigureKeyCopyAndPairingSteps();
            RefreshAccessibleNames();
            // Accessible names are not covered by UiLanguage.Apply, so
            // refresh them here when the language switches; the static
            // event must not keep a closed settings window alive.
            UiLanguage.Changed += UiLanguage_ChangedForAccessibleNames;
            Disposed += (_, _) =>
            {
                UiLanguage.Changed -= UiLanguage_ChangedForAccessibleNames;
                DisposeCopyKeyFeedbackTimer();
            };
        }

        // The key box and its neighbours live in the Designer; the copy
        // button and first-pairing steps are added here so they do not
        // need Designer changes. The key box shrinks to make room.
        private Button copyKeyButton;
        private Timer copyKeyFeedbackTimer;

        private void ConfigureKeyCopyAndPairingSteps()
        {
            textBoxEnc.Width = Math.Max(160, textBoxEnc.Width - 80);
            copyKeyButton = new Button
            {
                Name = "buttonCopyKey",
                Text = "Copy key",
                AccessibleName = UiLanguage.Text("Copy security key"),
                Location = new Point(textBoxEnc.Right + 6, textBoxEnc.Top - 1),
                Size = new Size(74, 23),
                TabIndex = checkBoxShowKey.TabIndex + 1,
                UseVisualStyleBackColor = true,
            };
            toolTip.SetToolTip(copyKeyButton, "Copy the security key so you can paste it on the other PC.");
            copyKeyButton.Click += (_, _) =>
            {
                string key = Regex.Replace(textBoxEnc.Text, @"\s+", string.Empty);
                if (key.Length == 0)
                {
                    return;
                }

                try
                {
                    System.Windows.Forms.Clipboard.SetText(key);
                }
                catch (Exception error)
                {
                    Logger.Log(error);
                    return;
                }

                copyKeyButton.Text = UiLanguage.Text("Copied!");
                DisposeCopyKeyFeedbackTimer();
                // Capture this timer instance: the field may already
                // point at a newer timer (or null after the form closes)
                // by the time Tick runs.
                var feedbackTimer = new Timer { Interval = 2000 };
                copyKeyFeedbackTimer = feedbackTimer;
                feedbackTimer.Tick += (_, _) =>
                {
                    feedbackTimer.Stop();
                    feedbackTimer.Dispose();
                    if (ReferenceEquals(copyKeyFeedbackTimer, feedbackTimer))
                    {
                        copyKeyFeedbackTimer = null;
                    }

                    if (!IsDisposed && !copyKeyButton.IsDisposed)
                    {
                        copyKeyButton.Text = UiLanguage.Text("Copy key");
                    }
                };
                feedbackTimer.Start();
            };
            groupBoxKeySetup.Controls.Add(copyKeyButton);

            if (Setting.Values.FirstRun)
            {
                // Numbered steps where the key is entered, only until the
                // first successful Apply (which clears FirstRun). The
                // one-line pairing guide sits below this label.
                int stepsHeight = Font.Height * 2 + 4;
                groupBoxKeySetup.Height += stepsHeight;
                var steps = new Label
                {
                    Name = "pairingSteps",
                    AutoSize = false,
                    AutoEllipsis = true,
                    ForeColor = SystemInformation.HighContrast ? SystemColors.ControlText : SystemColors.GrayText,
                    Location = new Point(7, groupBoxKeySetup.Height - stepsHeight - Font.Height - 6),
                    Size = new Size(Math.Max(1, groupBoxKeySetup.ClientSize.Width - 14), stepsHeight),
                    Text = "First pairing: 1) On one PC, click New Key (or keep the generated key) and copy it. 2) On every other PC, enter exactly the same key. 3) Check the computer names below match each PC, then click Apply on every PC.",
                };
                groupBoxKeySetup.Controls.Add(steps);
                // Bounds are owned by the standalone layout (D group):
                // it measures the wrapped height after the token font is
                // applied and hides the one-line guide while steps show.
            }
        }

        private void DisposeCopyKeyFeedbackTimer()
        {
            copyKeyFeedbackTimer?.Stop();
            copyKeyFeedbackTimer?.Dispose();
            copyKeyFeedbackTimer = null;
        }

        // Screen-reader names for the controls created in this file, in
        // the current language. Kept as one list so the constructor and
        // the language-switch handler can never drift apart.
        internal static string[] AccessibleNames() => new[]
        {
            UiLanguage.Text("Security key"),
            UiLanguage.Text("Machine name to IP address mappings"),
            UiLanguage.Text("Copy security key"),
        };

        private void RefreshAccessibleNames()
        {
            string[] names = AccessibleNames();
            textBoxEnc.AccessibleName = names[0];
            textBoxMachineName2IP.AccessibleName = names[1];
            if (copyKeyButton != null)
            {
                copyKeyButton.AccessibleName = names[2];
            }
        }

        private void UiLanguage_ChangedForAccessibleNames(object sender, EventArgs e)
        {
            if (!IsDisposed)
            {
                RefreshAccessibleNames();
            }
        }

        // ---- Unsaved-changes tracking (key, layout, row mode, IP mappings) ----
        // Other pages save instantly; the main page only applies on the
        // Apply button, so edits there need a dirty marker and a close
        // confirmation. The baseline is the UI state after load/Apply,
        // which also absorbs the local tile auto-added on load.
        private string appliedStateSnapshot;

        private string CurrentEditableState()
        {
            var state = new System.Text.StringBuilder();
            state.Append(Regex.Replace(textBoxEnc.Text, @"\s+", string.Empty));
            state.Append('|').Append(checkBoxTwoRow.Checked ? '2' : '1');
            foreach (Machine machine in machines)
            {
                state.Append('|');
                if (machine != null && machine.MachineEnabled)
                {
                    state.Append(machine.MachineName.Trim());
                }
            }

            return state.ToString();
        }

        // The IP editor text as loaded from settings (or last saved).
        // Comparing the editor against this snapshot - not against the
        // current setting - is what tells a local edit apart from a
        // remote/settings change that arrived while the window was open:
        // a stale editor must never overwrite the newer setting on close.
        private string ipMappingsSnapshot;

        internal static bool IpMappingsEdited(string loadedSnapshot, string editorText, bool editorEnabled) =>
            editorEnabled &&
            !string.Equals(loadedSnapshot ?? string.Empty, editorText ?? string.Empty, StringComparison.Ordinal);

        private bool HasUnsavedIpMappings =>
            IpMappingsEdited(ipMappingsSnapshot, textBoxMachineName2IP.Text, textBoxMachineName2IP.Enabled);

        // Matrix/key/row-mode edits only, deliberately excluding IP
        // mappings: the two are protected independently when a remote
        // settings change arrives (see HelperTimer_Tick). Folding IP
        // mappings in here made an IP-only edit look like a layout/key
        // edit, so the remote layout/key was "preserved" from the stale
        // local UI and Apply later overwrote the newer remote values.
        internal static bool MatrixOrKeyEdited(string appliedSnapshot, string currentState) =>
            appliedSnapshot != null &&
            !string.Equals(appliedSnapshot, currentState, StringComparison.Ordinal);

        internal static bool PreserveLocalMatrixEdits(
            bool formShown, string appliedSnapshot, string currentState) =>
            formShown && MatrixOrKeyEdited(appliedSnapshot, currentState);

        // Everything the close confirmation and dirty marker care
        // about, IP mappings included.
        internal static bool AnyUnsavedEdits(
            bool formShown, string appliedSnapshot, string currentState, bool ipMappingsEdited) =>
            formShown && (MatrixOrKeyEdited(appliedSnapshot, currentState) || ipMappingsEdited);

        private bool HasUnsavedMatrixOrKeyChanges =>
            PreserveLocalMatrixEdits(formShown, appliedStateSnapshot, CurrentEditableState());

        private bool HasUnsavedChanges =>
            AnyUnsavedEdits(
                formShown, appliedStateSnapshot, CurrentEditableState(), HasUnsavedIpMappings);

        private void CaptureAppliedState() => appliedStateSnapshot = CurrentEditableState();

        // One closing path, in this order: a user close with unsaved
        // edits asks first (Yes applies, No discards - including IP
        // mapping edits, which must not be saved before the question),
        // and only a close that is not discarding edits saves the IP
        // mappings (for example when the app itself is exiting).
        private void FrmMatrix_FormClosing(object sender, FormClosingEventArgs args)
        {
            if (args.Cancel)
            {
                return;
            }

            if (args.CloseReason == CloseReason.UserClosing && HasUnsavedChanges)
            {
                DialogResult choice = MessageBox.Show(
                    this,
                    UiLanguage.Text("You have unsaved changes to the security key, computer layout or IP address mappings.\r\n\r\nYes: apply them now.\r\nNo: discard them and close.\r\nCancel: keep editing."),
                    UiLanguage.Text("Unsaved changes"),
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button3);
                if (choice == DialogResult.Cancel)
                {
                    args.Cancel = true;
                }
                else if (choice == DialogResult.Yes)
                {
                    ButtonOK_Click(buttonOK, EventArgs.Empty);
                    // Validation or a save failure leaves the form dirty;
                    // keep it open so the user can fix the problem.
                    if (HasUnsavedChanges)
                    {
                        args.Cancel = true;
                    }
                }

                return;
            }

            if (formShown && !SaveIpMappings())
            {
                args.Cancel = true;
            }
        }

        // Title suffixes are stripped by exact match, never by searching
        // for " (": the Chinese suffix uses full-width parentheses, so a
        // search for the English opener finds nothing and slicing at -1
        // threw once a second while preferences could not be saved.
        internal const string UnsavedPreferencesSuffix = " (preferences could not be saved)";

        // The zh-CN rendering of the suffix above (see UiTranslations.json),
        // spelled with escapes so the source encoding cannot corrupt it.
        // Stripping must know both languages: after a zh->en switch the
        // current localized suffix is English, but the title still carries
        // the Chinese one, and vice versa.
        internal const string ChineseUnsavedPreferencesSuffix =
            "\uFF08\u504F\u597D\u8BBE\u7F6E\u65E0\u6CD5\u4FDD\u5B58\uFF09";
        internal const string DirtyMarker = " *";

        internal static string StripTitleSuffixes(string title, string localizedSuffix)
        {
            string result = title ?? string.Empty;
            bool stripped = true;
            while (stripped)
            {
                stripped = false;
                foreach (string suffix in new[] { localizedSuffix, UnsavedPreferencesSuffix, ChineseUnsavedPreferencesSuffix, DirtyMarker })
                {
                    if (!string.IsNullOrEmpty(suffix) && result.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        result = result[..^suffix.Length];
                        stripped = true;
                    }
                }
            }

            return result;
        }

        internal static string ComposeTitle(string title, string localizedSuffix, bool saveFailed, bool dirty)
        {
            string result = StripTitleSuffixes(title, localizedSuffix);
            if (dirty)
            {
                result += DirtyMarker;
            }

            if (saveFailed)
            {
                result += string.IsNullOrEmpty(localizedSuffix) ? UnsavedPreferencesSuffix : localizedSuffix;
            }

            return result;
        }

        private void RefreshTitleSuffixes()
        {
            string suffix = UiLanguage.Text(UnsavedPreferencesSuffix);
            string composed = ComposeTitle(Text, suffix, Setting.Values.SaveFailed, HasUnsavedChanges);
            if (!string.Equals(Text, composed, StringComparison.Ordinal))
            {
                Text = composed;
            }
        }

        // After Close() returns, a disposed form really closed; a live
        // form means FormClosing cancelled the close (the user chose
        // "keep editing", or saving failed).
        internal static bool CloseWasCancelled(bool formDisposed) => !formDisposed;

        // Only the window that is still registered may clear the
        // registration; clearing it for a cancelled close (or from an
        // older window) made the next tray click open a second
        // settings window next to the one still on screen.
        internal static bool ShouldClearMatrixForm(object registered, object closing) =>
            ReferenceEquals(registered, closing);

        private void ButtonCancel_Click(object sender, EventArgs e)
        {
            buttonCancel.Enabled = false;
            Close();
            if (CloseWasCancelled(IsDisposed))
            {
                // The close was cancelled: the button must work again,
                // and Common.MatrixForm still points at this window
                // (FormClosed clears it when the window really closes).
                buttonCancel.Enabled = true;
            }
        }

        // Apply order, pure for tests: every validation runs before
        // anything is persisted, so a rejected key (or machine name)
        // cannot leave the IP mappings half-applied behind it.
        internal static bool TryApplyInOrder(
            Func<bool> validateMachineNames,
            Func<bool> validateKey,
            Func<bool> saveIpMappings,
            Func<bool> updateKey) =>
            validateMachineNames()
            && validateKey()
            && saveIpMappings()
            && updateKey();

        private void ButtonOK_Click(object sender, EventArgs e)
        {
            buttonOK.Enabled = false;

            string newKey = Regex.Replace(textBoxEnc.Text, @"\s+", string.Empty);
            if (!TryApplyInOrder(
                    ValidateMachineNames,
                    () => ValidateKey(newKey),
                    SaveIpMappings,
                    () => UpdateKey(newKey)))
            {
                buttonOK.Enabled = true;
                return;
            }

            string[] st = new string[MachineStuff.MAX_MACHINE];
            for (int i = 0; i < MachineStuff.MAX_MACHINE; i++)
            {
                if (machines[i].MachineEnabled)
                {
                    st[i] = machines[i].MachineName.Trim();
                }
                else
                {
                    st[i] = string.Empty;
                }
            }

            MachineStuff.MachineMatrix = st;
            Setting.Values.MatrixOneRow = matrixOneRow = !checkBoxTwoRow.Checked;

            if (Process.GetCurrentProcess().SessionId != NativeMethods.WTSGetActiveConsoleSessionId())
            {
                Program.StartService();
                Common.ShowToolTip("New settings applied on the physical console session!", 3000, ToolTipIcon.Warning, false);
            }
            else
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

            buttonOK.Enabled = true;
            // Pairing is set up once the user has applied it; until then
            // FirstRun stays set so reopening Settings still shows the
            // first-pairing steps and the generated key.
            Setting.Values.FirstRun = false;
            Setting.Values.IsMyKeyRandom = false;
            CaptureAppliedState();
            RefreshTitleSuffixes();
        }

        private bool ValidateMachineNames()
        {
            var configuredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Machine machine in machines)
            {
                if (!machine.MachineEnabled)
                {
                    continue;
                }

                string machineName = machine.MachineName.Trim();
                if (string.IsNullOrEmpty(machineName))
                {
                    ShowMachineNameError(machine, UiLanguage.Text("Enter a computer name or clear its checkbox before applying the layout."));
                    return false;
                }

                if (!MachineStuff.ValidTileName(machineName))
                {
                    ShowMachineNameError(machine, UiLanguage.Text("Computer names cannot contain commas or control characters. Enter the Windows device name."));
                    return false;
                }

                if (!configuredNames.Add(machineName))
                {
                    string message = machineName.Equals(Common.MachineName, StringComparison.OrdinalIgnoreCase)
                        ? UiLanguage.Text("This computer can appear only once in the layout.")
                        : UiLanguage.Format("The computer name '{0}' appears more than once.", machineName);
                    ShowMachineNameError(machine, message);
                    return false;
                }
            }

            return true;
        }

        private bool SaveIpMappings()
        {
            // Only a local edit is saved. If the setting changed while
            // this window was open and the editor was not touched, the
            // editor is stale and saving it would undo that change.
            if (!HasUnsavedIpMappings) return true;
            var old = Setting.Values.Name2IP;
            try
            {
                Setting.Values.Name2IP = textBoxMachineName2IP.Text;
                Setting.Values.SaveSettingsSynchronously();
                ipMappingsSnapshot = textBoxMachineName2IP.Text;
                return true;
            }
            catch (Exception error)
            {
                Setting.Values.Name2IP = old;
                SettingsError(error);
                return false;
            }
        }

        // Callers pass an already-translated message (Text/Format at
        // the call site, where any placeholders are known); translating
        // again here could only match by accident.
        private void ShowMachineNameError(Machine machine, string message)
        {
            buttonOK.Enabled = true;
            _ = MessageBox.Show(
                this,
                message,
                UiLanguage.Text("Check computer names"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            machine.FocusNameEditor();
        }

        internal void UpdateKeyTextBox()
        {
            _ = Helper.GetUserName();
            textBoxEnc.Text = Encryption.MyKey;
        }

        private void InitAll()
        {
#if PORTABLE_SINGLE_FILE
            if (machines[0] != null) return;
#endif
            formOrgHeight = Height;
            matrixOneRow = Setting.Values.MatrixOneRow;
            CreateMachines();
            LoadSettingsToUI();
            UpdateKeyTextBox();
        }

        private void LoadMachines()
        {
            bool meAdded = false;
            string machineName;

            if (MachineStuff.MachineMatrix != null && MachineStuff.MachineMatrix.Length == MachineStuff.MAX_MACHINE)
            {
                Logger.LogDebug("LoadMachines: Machine Matrix: " + Setting.Values.MachineMatrixString);

                for (int i = 0; i < MachineStuff.MAX_MACHINE; i++)
                {
                    machineName = MachineStuff.MachineMatrix[i].Trim();
                    machines[i].MachineName = machineName;

                    if (string.IsNullOrEmpty(machineName))
                    {
                        machines[i].CheckAble = true;
                    }
                    else
                    {
                        machines[i].MachineEnabled = true;
                    }

                    bool found = MachineStuff.MachinePool.TryFindMachineByName(machineName, out MachineInf machineInfo);
                    if (found)
                    {
                        if (machineInfo.Id == Common.MachineID)
                        {
                            machines[i].LocalHost = true;
                            meAdded = true;
                        }
                    }
                }
            }

            if (!meAdded)
            {
                foreach (Machine m in machines)
                {
                    if (string.IsNullOrEmpty(m.MachineName))
                    {
                        m.MachineName = Common.MachineName.Trim();
                        m.LocalHost = true;
                        meAdded = true;
                        break;
                    }
                }
            }
        }

        private void CheckBoxShowKey_CheckedChanged(object sender, EventArgs e)
        {
            textBoxEnc.PasswordChar = checkBoxShowKey.Checked ? (char)0 : '*';
        }

        private void FrmMatrix_Shown(object sender, EventArgs e)
        {
            bool wasFirstRun = Setting.Values.FirstRun;
            if (wasFirstRun)
            {
                // Do not clear FirstRun here: closing Settings without
                // applying must not lose the first-pairing guidance.
                // ButtonOK_Click clears it after a successful Apply.
                Common.ReopenSockets(false);

                /*
                string fireWallLog = Path.GetDirectoryName(Application.ExecutablePath) + "\\FirewallError.log";

                if (File.Exists(fireWallLog))
                {
                    //@"http://bing.com/search?q=Allow+a+program+through+Windows+Firewall"

                    MessageBox.Show(UiLanguage.Format("{0} was unable to add itself to the Firewall exception list.\r\nThe following application needs to be added to the Firewall exception list:\r\n\r\n{1}\r\n\r\nYou can go to bing.com and do a search on\r\n'Allow a program through Windows Firewall' to know how.",
                        Application.ProductName, Application.ExecutablePath),
                        Application.ProductName,
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                }

                linkLabelHelp_LinkClicked(null, null);
                 * */
            }

            InitAll();

            if (wasFirstRun || Setting.Values.IsMyKeyRandom)
            {
                checkBoxShowKey.Checked = true;
            }

            if (helperTimer == null)
            {
                helperTimer = new Timer();
                helperTimer.Interval = 200;
                helperTimer.Tick += new EventHandler(HelperTimer_Tick);
                helperTimer.Start();
            }

            formShown = true;
            CaptureAppliedState();
        }

        private void FrmMatrix_FormClosed(object sender, FormClosedEventArgs e)
        {
            /*
            if (logoTimer != null)
            {
                logoTimer.Stop();
                logoTimer.Dispose();
                logoTimer = null;
            }
             * */

            if (helperTimer != null)
            {
                helperTimer.Stop();
                helperTimer.Dispose();
                helperTimer = null;
            }

            DisposeCopyKeyFeedbackTimer();

            // if (logoBitmap != null) logoBitmap.Dispose();
            if (ShouldClearMatrixForm(Common.MatrixForm, this))
            {
                Common.MatrixForm = null;
            }
        }

        private int pivot;
        private Bitmap logoBitmap;

        private void PaintMyLogo()
        {
            if (!Visible || tabControlSetting.SelectedTab != tabPageAdvancedSettings || !pictureBoxMouseWithoutBorders.Visible)
            {
                return;
            }

            uint rv = 0;
            try
            {
                Color c;
                uint cl;
                double dC;
                logoBitmap ??= new Bitmap(pictureBoxMouseWithoutBorders0.BackgroundImage);
                int bWidth = logoBitmap.Width;
                int bHeight = logoBitmap.Height;
                double dx = (double)pictureBoxMouseWithoutBorders.Width / bWidth;
                double dy = (double)pictureBoxMouseWithoutBorders.Height / bHeight;

                IntPtr hdc = NativeMethods.GetWindowDC(pictureBoxMouseWithoutBorders.Handle);
                for (int i = 0; i < bWidth; i++)
                {
                    for (int j = 0; j < bHeight; j++)
                    {
                        c = logoBitmap.GetPixel(i, j);

                        // c.G > 245
                        if (c.R < 240 && c.B < 240)
                        {
                            dC = Math.Abs(pivot - i);
                            if (bWidth - pivot + i < dC)
                            {
                                dC = bWidth - pivot + i;
                            }

                            if (bWidth - i + pivot < dC)
                            {
                                dC = bWidth - i + pivot;
                            }

                            dC /= bWidth;

                            // c = Color.FromArgb(80, (int)(255 - 255 * dC), 80);
                            cl = (160 << 16) | ((uint)(255 - (255 * dC)) << 8) | 160;

                            // Using GDI SetPixel so we dont have to assign the image later on
                            // b.SetPixel(i, j, c);
                            rv = NativeMethods.SetPixel(hdc, (int)(i * dx), (int)(j * dy), cl);
                        }
                    }
                }

                // Image im = pictureBoxMouseWithoutBorders.BackgroundImage;
                // pictureBoxMouseWithoutBorders.BackgroundImage = b;
                // if (im != null) im.Dispose();
                rv = (uint)NativeMethods.ReleaseDC(pictureBoxMouseWithoutBorders.Handle, hdc);
                pivot = (pivot + 5) % bWidth;
            }
            catch (Exception ee)
            {
                Logger.Log(ee);
                Logger.Log(rv.ToString(CultureInfo.CurrentCulture));
            }
        }

        private void AddNewMachine()
        {
            string newMachine;
            Machine unUsedMachine;

            foreach (MachineInf inf in MachineStuff.MachinePool.ListAllMachines())
            {
                bool found = false;
                unUsedMachine = null;
                newMachine = inf.Name.Trim();
                foreach (Machine m in machines)
                {
                    if (m.MachineName.Equals(
                        newMachine,
                        StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                    }
                    else if (unUsedMachine == null && string.IsNullOrEmpty(m.MachineName.Trim()))
                    {
                        unUsedMachine = m;
                    }
                }

                if (!found && unUsedMachine != null)
                {
                    unUsedMachine.MachineName = newMachine;
                }
            }
        }

        private int helperTimerCounter;

        // A settings change from another PC (or a preferences reload)
        // must not silently overwrite edits the user has not applied
        // yet. With unsaved edits the local tiles win and the dirty
        // baseline stays put; without them the remote layout is shown.
        internal static (bool Enabled, string Name, bool LocalHost)[] MergeRemoteTiles(
            (bool Enabled, string Name, bool LocalHost)[] localTiles,
            (bool Enabled, string Name, bool LocalHost)[] remoteTiles,
            bool preserveLocalEdits) =>
            preserveLocalEdits && localTiles != null ? localTiles : remoteTiles;

        private (bool Enabled, string Name, bool LocalHost)[] CaptureTiles() =>
            machines.Select(machine => machine == null
                ? (false, string.Empty, false)
                : (machine.MachineEnabled, machine.MachineName, machine.LocalHost)).ToArray();

        private void RestoreTiles((bool Enabled, string Name, bool LocalHost)[] tiles)
        {
            for (int i = 0; i < machines.Length && i < tiles.Length; i++)
            {
                if (machines[i] == null)
                {
                    continue;
                }

                machines[i].MachineName = tiles[i].Name;
                machines[i].MachineEnabled = tiles[i].Enabled;
                machines[i].LocalHost = tiles[i].LocalHost;
            }
        }

        private void HelperTimer_Tick(object sender, EventArgs e)
        {
            string keyNotMatchedMachines = string.Empty;

            if (Setting.Values.Changed)
            {
                Setting.Values.Changed = false;
                // Only unapplied matrix/key/row-mode edits are preserved
                // against the remote change; an IP-mapping edit alone
                // must not block the remote layout/key (the IP editor
                // is protected separately below).
                bool preserveLocalEdits = HasUnsavedMatrixOrKeyChanges;
                var localTiles = preserveLocalEdits ? CaptureTiles() : null;
                bool localTwoRow = checkBoxTwoRow.Checked;
                matrixOneRow = Setting.Values.MatrixOneRow;
                LoadSettingsToUI();
                if (preserveLocalEdits)
                {
                    // Keep the user's unapplied layout, row mode and key;
                    // only the instant-save options above were refreshed.
                    // The baseline is not recaptured, so the dirty marker
                    // and the close confirmation still see the edits.
                    RestoreTiles(MergeRemoteTiles(localTiles, CaptureTiles(), preserveLocalEdits: true));
                    checkBoxTwoRow.Checked = localTwoRow;
                    matrixOneRow = !localTwoRow;
                }
                else
                {
                    // No local edits to protect: follow the new key too,
                    // so Apply cannot resurrect the previous one.
                    UpdateKeyTextBox();
                    if (formShown)
                    {
                        CaptureAppliedState();
                    }
                }

                if (!HasUnsavedIpMappings)
                {
                    // Untouched editor follows the setting; an edited
                    // one keeps the user's text (and stays dirty).
                    textBoxMachineName2IP.Text = Setting.Values.Name2IP;
                    ipMappingsSnapshot = textBoxMachineName2IP.Text;
                }

                /*
                if (!Common.InMachineMatrix(Common.MachineName))
                {
                    foreach (Machine m in machines)
                    {
                        if (!m.LocalHost)
                        {
                            m.MachineEnabled = false;
                        }
                    }
                }
                 * */
            }

            helperTimerCounter++;
            if (formShown)
            {
                RefreshTitleSuffixes();
            }

            // 1 sec
            if (helperTimerCounter % 5 == 0)
            {
                RefreshTitleSuffixes();
#if PORTABLE_SINGLE_FILE
                RefreshPortableEasyMouseControls();
#else
                comboBoxEasyMouseOption.Text = ((EasyMouseOption)Setting.Values.EasyMouse).ToString();
#endif

                // 2 times
                if (helperTimerCounter < 15)
                {
                    Common.SendHello();
                }

                AddNewMachine();
            }

#if PORTABLE_SINGLE_FILE
            keyNotMatchedMachines = RefreshMatrixConnections();
#else
            // NOTE(@yuyoyuppe): this option is deprecated
            // checkBoxVKMap.Checked = Setting.Values.UseVKMap;
            foreach (Machine m in machines)
            {
                if (m.StatusClient != SocketStatus.NA)
                {
                    m.StatusClient = SocketStatus.NA;
                }

                if (m.StatusServer != SocketStatus.NA)
                {
                    m.StatusServer = SocketStatus.NA;
                }
            }

            SocketStuff sk = Common.Sk;

            if (sk != null)
            {
                lock (sk.TcpSocketsLock)
                {
                    if (sk.TcpSockets != null)
                    {
                        foreach (TcpSk t in sk.TcpSockets)
                        {
                            if (t.Status == SocketStatus.InvalidKey)
                            {
                                keyNotMatchedMachines += string.Format(CultureInfo.CurrentCulture, "[{0}]", t.MachineName);
                            }

                            foreach (Machine m in machines)
                            {
                                if (m.MachineEnabled)
                                {
                                    if (m.MachineName.Equals(t.MachineName, StringComparison.OrdinalIgnoreCase))
                                    {
                                        if (t.IsClient)
                                        {
                                            if (t.Status > m.StatusClient)
                                            {
                                                m.StatusClient = t.Status;
                                            }
                                        }
                                        else
                                        {
                                            if (t.Status > m.StatusServer)
                                            {
                                                m.StatusServer = t.Status;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

#endif

            // The key-mismatch balloon is owned by FrmScreen, which is
            // always running: owning it here meant closing Settings
            // silenced the warning, and the one-shot latch meant a
            // missed balloon never came back while the mismatch lasted.
            _ = keyNotMatchedMachines;

            PaintMyLogo();
        }

        private void ShowKeyErrorMsg(string msg)
        {
            // msg arrives already translated (Encryption.IsKeyValid
            // formats it); only the caption is translated here.
            MessageBox.Show(this, msg, UiLanguage.Text("Check the security key"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            _ = textBoxEnc.Focus();
            textBoxEnc.SelectAll();
        }

        // Key validation on its own, so Apply can run it before
        // persisting anything else (see TryApplyInOrder).
        private bool ValidateKey(string newKey)
        {
            if (!Encryption.IsKeyValid(newKey, out string rv))
            {
                ShowKeyErrorMsg(rv);
                return false;
            }

            return true;
        }

        private bool UpdateKey(string newKey)
        {
            if (!ValidateKey(newKey))
            {
                return false;
            }

            if (!newKey.Equals(Encryption.MyKey, StringComparison.Ordinal))
            {
                try
                {
                    Setting.Values.SaveKeySynchronously(newKey);
                }
                catch (Exception ex) when (ex is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException)
                {
                    _ = MessageBox.Show(this,
                        UiLanguage.Format("The new key could not be saved. The previous key remains active.\r\n\r\n{0}", ex.Message),
                        UiLanguage.Text("Preferences could not be saved"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return false;
                }
                Encryption.MyKey = newKey;
                Encryption.GeneratedKey = false;
            }

            Encryption.MagicNumber = Encryption.Get24BitHash(Encryption.MyKey);
            return true;
        }

        private readonly Machine[] machines = new Machine[MachineStuff.MAX_MACHINE];
        private Machine dragDropMachine;
        private Machine desMachine;
        private Machine desMachineX;
        private Machine desMachineY;
        private Machine oldDesMachine;
        private Point desMachinePos;
        private Point oldDesMachinePos;

        private void CreateMachines()
        {
            for (int i = 0; i < MachineStuff.MAX_MACHINE; i++)
            {
                Machine m = new();
                m.MouseDown += Machine_MouseDown;
                m.Parent = groupBoxMachineMatrix;
                m.MachineEnabled = false;
                machines[i] = m;
            }

            FrmMatrix_Resize(this, EventArgs.Empty);
            ArrangeMachines();
        }

        private void ArrangeMachines()
        {
            Height = matrixOneRow ? formOrgHeight : formOrgHeight + 60;
            int dx = (groupBoxMachineMatrix.Width - 40) / 4;
            int yOffset = groupBoxMachineMatrix.Height / 3;

            for (int i = 0; i < MachineStuff.MAX_MACHINE; i++)
            {
                machines[i].Left = matrixOneRow ? 22 + (i * dx) : 22 + dx + ((i % 2) * dx);
                machines[i].Top = matrixOneRow ? yOffset : (yOffset / 2) + (i / 2 * (machines[i].Width + 2));
                machines[i].Visible = true;
            }
        }

        private void Machine_MouseDown(object sender, MouseEventArgs e)
        {
            oldDesMachine = desMachine = dragDropMachine = sender as Machine;
            desMachinePos.X = desMachine.Left;
            desMachinePos.Y = desMachine.Top;
            oldDesMachinePos.X = oldDesMachine.Left;
            oldDesMachinePos.Y = oldDesMachine.Top;

            dragDropMachineOrgX = dragDropMachine.Left;
            dragDropMachineOrgY = dragDropMachine.Top;
            dragDropMachine.BringToFront();
            #if PORTABLE_SINGLE_FILE
            return; // Portable matrix uses its own captured drawing surface.
#else
            _ = DoDragDrop(dragDropMachine, DragDropEffects.Move);
#endif
        }

        private int startX;
        private int startY;
        private int dragDropMachineOrgX;
        private int dragDropMachineOrgY;

        private void Form_DragEnter(object sender, DragEventArgs e)
        {
            startX = e.X;
            startY = e.Y;
            e.Effect = DragDropEffects.Move;
        }

        private bool IsOnSameRow(Machine m1, Machine m2)
        {
            return matrixOneRow || (m1 == dragDropMachine ? desMachinePos.Y : m1.Top) == m2.Top;
        }

        private bool IsOnSameCol(Machine m1, Machine m2)
        {
            return !matrixOneRow && (m1 == dragDropMachine ? desMachinePos.X : m1.Left) == m2.Left;
        }

        private long lastMove;

        private void Form_DragOver(object sender, DragEventArgs e)
        {
            if (dragDropMachine == null)
            {
                return;
            }

            e.Effect = DragDropEffects.Move;

            dragDropMachine.Left = dragDropMachineOrgX + (e.X - startX);
            dragDropMachine.Top = dragDropMachineOrgY + (e.Y - startY);


            /*
            dragDropMachine.Left = e.X - dragDropMachine.MouseDownPos.X - Left - 3
                - groupBoxMachineMatrix.Left - tabControlSetting.Left;
            dragDropMachine.Top = e.Y - dragDropMachine.MouseDownPos.Y - Top - 25
                - groupBoxMachineMatrix.Top - tabControlSetting.Top;
             * */

            if (!matrixOneRow && Common.GetTick() - lastMove < 500)
            {
                return;
            }

            int minX = Math.Abs(dragDropMachine.Left - desMachinePos.X);
            int minY = Math.Abs(dragDropMachine.Top - desMachinePos.Y);

            desMachineX = desMachineY = desMachine;

            for (int i = 0; i < MachineStuff.MAX_MACHINE; i++)
            {
                if (machines[i] == dragDropMachine)
                {
                    continue;
                }

                if (IsOnSameRow(oldDesMachine, machines[i]))
                {
                    if (minX > Math.Abs(dragDropMachine.Left - machines[i].Left))
                    {
                        minX = Math.Abs(dragDropMachine.Left - machines[i].Left);
                        desMachineX = machines[i];
                    }
                }

                if (IsOnSameCol(oldDesMachine, machines[i]))
                {
                    if (minY > Math.Abs(dragDropMachine.Top - machines[i].Top))
                    {
                        minY = Math.Abs(dragDropMachine.Top - machines[i].Top);
                        desMachineY = machines[i];
                    }
                }
            }

            oldDesMachine = desMachine;
            desMachine = desMachineY == oldDesMachine ? desMachineX : desMachineX == oldDesMachine ? desMachineY : minX < minY ? desMachineX : desMachineY;

            if (desMachine != oldDesMachine)
            {
                oldDesMachinePos.X = desMachinePos.X;
                desMachinePos.X = desMachine.Left;

                oldDesMachinePos.Y = desMachinePos.Y;
                desMachinePos.Y = desMachine.Top;

                desMachine.Left = oldDesMachinePos.X;
                desMachine.Top = oldDesMachinePos.Y;

                desMachine = dragDropMachine;

                lastMove = Common.GetTick();
            }
        }

        private void Form_DragDrop(object sender, DragEventArgs e)
        {
            if (desMachine != null)
            {
                dragDropMachine.Left = desMachinePos.X;
                dragDropMachine.Top = desMachinePos.Y;

                Machine tmp;
                for (int i = 0; i < MachineStuff.MAX_MACHINE - 1; i++)
                {
                    for (int j = 0; j < MachineStuff.MAX_MACHINE - 1 - i; j++)
                    {
                        if (machines[j + 1].Top < machines[j].Top || (machines[j + 1].Top == machines[j].Top && machines[j + 1].Left < machines[j].Left))
                        {
                            tmp = machines[j];
                            machines[j] = machines[j + 1];
                            machines[j + 1] = tmp;
                        }
                    }
                }
            }
        }

        private void FrmMatrix_DragLeave(object sender, EventArgs e)
        {
            Form_DragDrop(sender, null);
            InputSimulation.MouseUp();
        }

        private void LoadSettingsToUI()
        {
#if PORTABLE_SINGLE_FILE
            matrixSurface?.FinishDrag(false);
#endif
            checkBoxCircle.Checked = Setting.Values.MatrixCircle;
            checkBoxTwoRow.Checked = !matrixOneRow;
            checkBoxBlockMouseAtCorners.Checked = Setting.Values.BlockMouseAtCorners;
            checkBoxDrawMouse.Checked = Setting.Values.DrawMouse;
            checkBoxReverseLookup.Checked = Setting.Values.ReverseLookup;
            checkBoxSameSubNet.Checked = Setting.Values.SameSubNetOnly;

            // NOTE(@yuyoyuppe): this option is deprecated
            // checkBoxVKMap.Checked = Setting.Values.UseVKMap;
            foreach (Machine m in machines)
            {
                m.MachineName = string.Empty;
                m.MachineEnabled = false;
                m.LocalHost = false;
            }

            LoadMachines();
        }

        private void LinkLabelHelp_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            linkLabelHelp.LinkVisited = true;
            StandaloneProduct.OpenProjectPage(this);
        }

        private void CheckBoxShareClipboard_CheckedChanged(object sender, EventArgs e)
        {
            Setting.Values.ShareClipboard = checkBoxShareClipboard.Checked;

#if PORTABLE_SINGLE_FILE
            if (!formShown) return;
            checkBoxTransferFile.Enabled = Setting.Values.ShareClipboard && !Setting.Values.TransferFileIsGpoConfigured;
#else
            checkBoxTransferFile.Enabled = checkBoxTransferFile.Checked = Setting.Values.ShareClipboard;
#endif

            ShowUpdateMessage();
        }

        private void CheckBoxTransferFile_CheckedChanged(object sender, EventArgs e)
        {
            Setting.Values.TransferFile = checkBoxTransferFile.Checked;

            ShowUpdateMessage();

            Clipboard.HasSwitchedMachineSinceLastCopy = true;
        }

        private void CheckBoxDisableCAD_CheckedChanged(object sender, EventArgs e)
        {
            if (!Common.RunWithNoAdminRight)
            {
                Helper.ApplyCADSetting();
                ShowUpdateMessage();
            }
        }

        private void FrmMatrix_Load(object sender, EventArgs e)
        {
            if (Common.RunWithNoAdminRight)
            {
                checkBoxDisableCAD.Enabled = false;
                checkBoxHideLogo.Enabled = false;
            }

            // Note(@htcfreek): Disable checkboxes of settings that we don't support in the PowerToys implementation
            checkBoxDisableCAD.Enabled = false;
            checkBoxDisableCAD.Text = checkBoxDisableCAD.Text + " [Unsupported!]";
            checkBoxHideLogo.Enabled = false;
            checkBoxHideLogo.Text = checkBoxHideLogo.Text + " [Unsupported!]";
            checkBoxSendLog.Enabled = false;
            checkBoxSendLog.Text = checkBoxSendLog.Text + " [Unsupported!]";

            checkBoxShareClipboard.Checked = Setting.Values.ShareClipboard;

#if PORTABLE_SINGLE_FILE
            checkBoxTransferFile.Checked = Setting.Values.TransferFile;
            checkBoxTransferFile.Enabled = Setting.Values.ShareClipboard && !Setting.Values.TransferFileIsGpoConfigured;
#else
            if (!Setting.Values.ShareClipboard)
            {
                checkBoxTransferFile.Enabled = checkBoxTransferFile.Checked = false;
            }
            else
            {
                checkBoxTransferFile.Checked = Setting.Values.TransferFile;
            }
#endif

            checkBoxDisableCAD.Checked = Setting.Values.DisableCAD;
            checkBoxHideLogo.Checked = Setting.Values.HideLogonLogo;
            checkBoxHideMouse.Checked = Setting.Values.HideMouse;
            checkBoxBlockScreenSaver.Checked = Setting.Values.BlockScreenSaver;
            checkBoxMouseMoveRelatively.Checked = Setting.Values.MoveMouseRelatively;
            if (backgroundNotifications != null) backgroundNotifications.Checked = Setting.Values.ShowClipNetStatus;
            checkBoxSendLog.Checked = Setting.Values.SendErrorLogV2;

            if (Setting.Values.HotKeySwitchMachine == (int)VK.F1)
            {
                radioButtonF1.Checked = true;
            }
            else if (Setting.Values.HotKeySwitchMachine == '1')
            {
                radioButtonNum.Checked = true;
            }
            else
            {
                radioButtonDisable.Checked = true;
            }

            comboBoxShowSettings.Text = "Disable";

            comboBoxExitMM.Text = Setting.Values.HotKeyExitMM == 0 ? "Disable" : new string(new char[] { (char)Setting.Values.HotKeyExitMM });
#if OBSOLETE_SHORTCUTS
            comboBoxLockMachine.Text = Setting.Values.HotKeyLockMachine == 0 ? "Disable" : new string(new char[] { (char)Setting.Values.HotKeyLockMachine });

            comboBoxReconnect.Text = Setting.Values.HotKeyReconnect == 0 ? "Disable" : new string(new char[] { (char)Setting.Values.HotKeyReconnect });

            comboBoxSwitchToAllPC.Text = Setting.Values.HotKeySwitch2AllPC == 1
                ? "Ctrl*3"
                : Setting.Values.HotKeySwitch2AllPC == 0 ? "Disable" : new string(new char[] { (char)Setting.Values.HotKeySwitch2AllPC });

            comboBoxEasyMouseOption.Text = ((EasyMouseOption)Setting.Values.EasyMouse).ToString();

            comboBoxEasyMouse.Text = Setting.Values.HotKeyToggleEasyMouse == 0 ? "Disable" : new string(new char[] { (char)Setting.Values.HotKeyToggleEasyMouse });
#endif

            // Apply policy configuration on UI elements
            // Has to be the last action
            if (Setting.Values.ShareClipboardIsGpoConfigured)
            {
                checkBoxShareClipboard.Enabled = false;
                checkBoxShareClipboard.Text += " [Managed]";

                // transfer file setting depends on clipboard sharing
                checkBoxTransferFile.Enabled = false;
            }

            if (Setting.Values.TransferFileIsGpoConfigured)
            {
                checkBoxTransferFile.Enabled = false;
                checkBoxTransferFile.Text += " [Managed]";
            }

            if (Setting.Values.BlockScreenSaverIsGpoConfigured)
            {
                checkBoxBlockScreenSaver.Enabled = false;
                checkBoxBlockScreenSaver.Text += " [Managed]";
            }

            if (Setting.Values.SameSubNetOnlyIsGpoConfigured)
            {
                checkBoxSameSubNet.Enabled = false;
                checkBoxSameSubNet.Text += " [Managed]";
            }

            if (Setting.Values.ReverseLookupIsGpoConfigured)
            {
                checkBoxReverseLookup.Enabled = false;
                checkBoxReverseLookup.Text += " [Managed]";
            }

            if (Setting.Values.Name2IpIsGpoConfigured)
            {
                textBoxMachineName2IP.Enabled = false;
                groupBoxDNS.ForeColor = SystemInformation.HighContrast ? SystemColors.GrayText : Color.DimGray;
                groupBoxDNS.Text += " [Managed]";
            }

            if (Setting.Values.Name2IpPolicyListIsGpoConfigured)
            {
                pictureBoxMouseWithoutBorders.Visible = false;
                groupBoxName2IPPolicyList.Visible = true;
                textBoxMachineName2IPPolicyList.Visible = true;
                textBoxMachineName2IPPolicyList.Text = Setting.Values.Name2IpPolicyList;
            }
        }

        private void RadioButton_CheckedChanged(object sender, EventArgs e)
        {
            RadioButton r = sender as RadioButton;

            if (formShown && r.Checked)
            {
                Setting.Values.HotKeySwitchMachine = sender.Equals(radioButtonF1) ? (int)VK.F1 : sender.Equals(radioButtonNum) ? '1' : 0;

                ShowUpdateMessage();
            }
        }

        private void ComboBoxShowSettings_TextChanged(object sender, EventArgs e)
        {
            ShowUpdateMessage();
        }

        private void ComboBoxExitMM_TextChanged(object sender, EventArgs e)
        {
            ShowUpdateMessage();
        }

        private void ComboBoxLockMachine_TextChanged(object sender, EventArgs e)
        {
#if PORTABLE_SINGLE_FILE
            if (!formShown)
            {
                return;
            }

            Setting.Values.HotKeyLockMachine = PortableCtrlAltHotkey(comboBoxLockMachine.Text);
            ShowUpdateMessage();
#endif
        }

        private void ComboBoxSwitchToAllPC_TextChanged(object sender, EventArgs e)
        {
#if PORTABLE_SINGLE_FILE
            if (!formShown)
            {
                return;
            }

            Setting.Values.HotKeySwitch2AllPC = PortableCtrlAltHotkey(comboBoxSwitchToAllPC.Text);
            ShowUpdateMessage();
#endif
        }

        private void CheckBoxHideLogo_CheckedChanged(object sender, EventArgs e)
        {
            ShowUpdateMessage();
        }

        private void ShowUpdateMessage()
        {
            if (!formShown)
            {
                return;
            }

            Setting.Values.SaveSettings();
#if PORTABLE_SINGLE_FILE
            // Saving is asynchronous. Do not flash/disable the whole page or pump nested input.
            UpdatePortableShortcutControlState();
            return;
#else
            foreach (Control c in tabPageOther.Controls)
            {
                if (c != groupBoxShortcuts)
                {
                    c.Enabled = false;
                }
            }

            foreach (Control c in groupBoxShortcuts.Controls)
            {
                if (c != pictureBoxMouseWithoutBorders)
                {
                    c.Enabled = false;
                }
            }

            for (int i = 0; i < 3; i++)
            {
                Application.DoEvents();
                Thread.Sleep(20);
            }

            foreach (Control c in tabPageOther.Controls)
            {
                if (c != groupBoxShortcuts)
                {
                    c.Enabled = true;
                }
            }

            foreach (Control c in groupBoxShortcuts.Controls)
            {
                if (c != pictureBoxMouseWithoutBorders && c != comboBoxExitMM && c != comboBoxShowSettings && c != comboBoxScreenCapture)
                {
                    c.Enabled = true;
                }
            }

#endif
        }

        private void CheckBoxBlockScreenSaver_CheckedChanged(object sender, EventArgs e)
        {
            Setting.Values.BlockScreenSaver = checkBoxBlockScreenSaver.Checked;
            ShowUpdateMessage();
        }

        private void ComboBoxReconnect_TextChanged(object sender, EventArgs e)
        {
#if PORTABLE_SINGLE_FILE
            if (!formShown)
            {
                return;
            }

            Setting.Values.HotKeyReconnect = PortableCtrlAltHotkey(comboBoxReconnect.Text);
            ShowUpdateMessage();
#endif
        }

        private void CheckBoxCircle_CheckedChanged(object sender, EventArgs e)
        {
            if (Setting.Values.MatrixCircle != checkBoxCircle.Checked)
            {
                Setting.Values.MatrixCircle = checkBoxCircle.Checked;
                ShowUpdateMessage();
                MachineStuff.SendMachineMatrix();
            }
        }

        private void CheckBoxBlockMouseAtCorners_CheckedChanged(object sender, EventArgs e)
        {
            Setting.Values.BlockMouseAtCorners = checkBoxBlockMouseAtCorners.Checked;
            ShowUpdateMessage();
        }

        private void CheckBoxHideMouse_CheckedChanged(object sender, EventArgs e)
        {
            Setting.Values.HideMouse = checkBoxHideMouse.Checked;
            ShowUpdateMessage();
        }

        private void ComboBoxEasyMouseOption_TextChanged(object sender, EventArgs e)
        {
            if (!formShown)
            {
                return;
            }

            string selectedOption = comboBoxEasyMouseOption.Text;
            int oldEasyMouseOption = Setting.Values.EasyMouse;

            Setting.Values.EasyMouse = Enum.TryParse<EasyMouseOption>(selectedOption, out EasyMouseOption easyMouseOption) ? (int)easyMouseOption : (int)EasyMouseOption.Enable;

            if (oldEasyMouseOption != Setting.Values.EasyMouse)
            {
                ShowUpdateMessage();
            }
        }

        private void ComboBoxEasyMouse_TextChanged(object sender, EventArgs e)
        {
#if PORTABLE_SINGLE_FILE
            if (!formShown)
            {
                return;
            }

            Setting.Values.HotKeyToggleEasyMouse = PortableCtrlAltHotkey(comboBoxEasyMouse.Text);
            ShowUpdateMessage();
#endif
        }

        private void CheckBoxMouseMoveRelatively_CheckedChanged(object sender, EventArgs e)
        {
            Setting.Values.MoveMouseRelatively = checkBoxMouseMoveRelatively.Checked;
            ShowUpdateMessage();
        }

        private void CheckBoxDrawMouse_CheckedChanged(object sender, EventArgs e)
        {
            if (!(Setting.Values.DrawMouse = checkBoxDrawMouse.Checked))
            {
                CustomCursor.ShowFakeMouseCursor(int.MinValue, int.MinValue);
            }

            ShowUpdateMessage();
        }

        private void CheckBoxTwoRow_CheckedChanged(object sender, EventArgs e)
        {
            matrixOneRow = !checkBoxTwoRow.Checked;
            ArrangeMachines();
        }

        private void ButtonNewKey_Click(object sender, EventArgs e)
        {
            // No SaveIpMappings here: cancelling the confirmation must
            // not persist the IP edits. ButtonOK_Click below saves them
            // as part of the apply, after key validation.
            if (!ValidateMachineNames()) return;
            string message = UiLanguage.Text("Do you really want to generate a new key?\r\n(You would need to enter this key in all other machines to re-establish the connections)");

            if (MessageBox.Show(this, message, Application.ProductName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
            {
                if (!UpdateKey(Encryption.CreateRandomKey())) return;
                textBoxEnc.Text = Encryption.MyKey;
                checkBoxShowKey.Checked = true;
                Encryption.GeneratedKey = true;
                ButtonOK_Click(null, null);
            }
        }

        private void CheckBoxSendLog_CheckedChanged(object sender, EventArgs e)
        {
            ShowUpdateMessage();
        }

        private void FrmMatrix_Resize(object sender, EventArgs e)
        {
            if (WindowState != FormWindowState.Minimized)
            {
                groupBoxMachineMatrix.Top = groupBoxKeySetup.Top + groupBoxKeySetup.Height + 10;
                groupBoxMachineMatrix.Height = ClientSize.Height - groupBoxKeySetup.Height - (int)(buttonOK.Height * 3.5);
                checkBoxTwoRow.Top = groupBoxMachineMatrix.Height - (int)(checkBoxTwoRow.Height * 1.4);
                buttonOK.Top = groupBoxMachineMatrix.Bottom + (int)(buttonOK.Height * 0.3);
                buttonCancel.Top = groupBoxMachineMatrix.Bottom + (int)(buttonCancel.Height * 0.3);
#if !PORTABLE_SINGLE_FILE
                groupBoxShortcuts.Height = ClientSize.Height - groupBoxOtherOptions.Bottom - 40;
                groupBoxDNS.Height = ClientSize.Height - pictureBoxMouseWithoutBorders.Height - textBoxDNS.Height - 70;
#endif
            }
        }

        private void CheckBoxReverseLookup_CheckedChanged(object sender, EventArgs e)
        {
            Setting.Values.ReverseLookup = checkBoxReverseLookup.Checked;
            ShowUpdateMessage();
        }

        private void CheckBoxVKMap_CheckedChanged(object sender, EventArgs e)
        {
            // NOTE(@yuyoyuppe): this option is deprecated
            // Setting.Values.UseVKMap = checkBoxVKMap.Checked;
            ShowUpdateMessage();
        }

        private void LinkLabelMiniLog_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
#if PORTABLE_SINGLE_FILE
            string miniLog = DiagnosticLog.Create(PortableDiagnosticControls());
#else
            string miniLog = DiagnosticLog.Create(new[] { groupBoxOtherOptions.Controls, groupBoxShortcuts.Controls });
#endif
            #if PORTABLE_SINGLE_FILE
            MiniLogForm.ShowOrActivate(this, miniLog, ExportDiagnostics);
#else
            MiniLogForm.ShowOrActivate(this, miniLog);
#endif
        }

        private void ComboBoxScreenCapture_TextChanged(object sender, EventArgs e)
        {
            ShowUpdateMessage();
        }

        private void CheckBoxSameSubNet_CheckedChanged(object sender, EventArgs e)
        {
            Setting.Values.SameSubNetOnly = checkBoxSameSubNet.Checked;
            ShowUpdateMessage();
        }

#if USE_TO_CREATE_LOGO_BITMAP
        private void PaintMyLogo()
        {
            Graphics g = Graphics.FromHwnd(this.Handle);
            Font font = new Font("Chiller", 40);
            g.DrawString(Common.BinaryName, font, Brushes.Lime, comboBoxIPs.Right + 50, comboBoxIPs.Bottom - 5);

            Bitmap b = new Bitmap(220, 100);
            Graphics g2 = Graphics.FromImage(b);
            g2.FillRectangle(Brushes.WhiteSmoke, 0, 0, 220, 100);
            g2.DrawString(Common.BinaryName, font, Brushes.Lime, 0, 0);
            b.Save("c:\\zzz.bmp");
            string p = "";
            Color c;
            int l = 0;
            for (int i = 0; i < b.Width; i++)
            {
                for (int j = 0; j < b.Height; j++)
                {
                    c = b.GetPixel(i, j);
                    if (c.G > 0)
                    {
                        p += "{" + i + "," + j + "},";
                        l++;
                    }
                }
                p += "\r\n";
            }
            //File.WriteAllText("c:\\zzz.txt", l + ":" + p, Encoding.Unicode);
            b.Dispose();
            g2.Dispose();
        }
#endif
    }
}
