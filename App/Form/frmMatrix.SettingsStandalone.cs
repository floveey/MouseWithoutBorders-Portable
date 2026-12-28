// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.
#if PORTABLE_SINGLE_FILE
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders;

internal partial class FrmMatrix
{
    // Alt+D, never Alt+1: digits belong to the tab mnemonics.
    internal const string NumberSwitchCaption = "1-4 (&D)";

    private Label receivingFolderPath;
    private CheckBox automaticTransferClose;
    private CheckBox installationStartup;
    private Label serviceStatusLabel;
    private Button serviceInstallButton;
    private Button serviceUninstallButton;
    private bool serviceBusy;
    private bool refreshingInstallation;
    private bool refreshingTransferPreference;

    // Keep options directly in each section. Nested, autosizing tables for every
    // option multiply preferred-size passes when a hidden tab becomes visible.
    internal sealed class SettingsStack : Panel
    {
        private bool updatingWidths, arranging;
        private int constrainedWidth = -1;
        private readonly bool sideBySide;
        private readonly bool compact;
        private readonly int rowMargin;

        // A section stack is a card: CardBack fill (set by the theme
        // walk), CardRadius region clip and a stroked rounded border
        // in OnPaint. Container stacks (the two-column row, the page
        // content stack) are not cards and stay on the page canvas.
        // Geometry is untouched either way: the card look is paint
        // only, so the 200% / large-text fit arithmetic cannot move.
        internal bool IsCard { get; set; }

        internal SettingsStack(bool sideBySide = false, bool compact = false)
        {
            this.sideBySide = sideBySide;
            this.compact = compact;
            // The card border must repaint on resize (the region clip
            // follows size through UiTokens.ApplyRoundedCorners).
            SetStyle(ControlStyles.ResizeRedraw, true);
            // Compact stacks (Other Options) carry no per-row margin
            // and no vertical padding, and half the horizontal inset:
            // at 200% text scaling the window is clamped to the
            // working area (1024x768 runner: Other page client height
            // 541 against 601 of content), and a pixel of margin on
            // each side of ~15 rows, plus the wraps the wider inset
            // forces in the two columns, is the difference between
            // fitting and scrolling. At 100% the same trims only make
            // the compact page a few pixels shorter; row heights are
            // still font-driven, never below the text.
            rowMargin = compact ? 0 : 2;
            AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Dock = DockStyle.Top; Margin = new Padding(0);
            int inset = compact ? UiTokens.Space4 / 2 : UiTokens.Space4;
            Padding = new Padding(inset, compact ? 0 : UiTokens.Space4 / 2, inset, compact ? 0 : UiTokens.Space4 / 2);
        }
        internal void Add(Control control)
        {
            control.Dock = DockStyle.None; control.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            int inset = compact ? UiTokens.Space4 / 2 : UiTokens.Space4;
            control.Margin = new Padding(inset, rowMargin, inset, rowMargin);
            Controls.Add(control);
        }
        private int ColumnWidth(int width) => Math.Max(1, (width - Padding.Horizontal) /
            (sideBySide ? Math.Max(1, Controls.Count) : 1));
        private int ChildWidth(Control child, int width) => Math.Max(40, ColumnWidth(width) - child.Margin.Horizontal);
        private int Measure(Control child, int width) => child.AutoSize ? child.GetPreferredSize(
            new Size(ChildWidth(child, width), 0)).Height : child.Height;
        public override Size GetPreferredSize(Size proposedSize)
        {
            int width = proposedSize.Width > 0 && proposedSize.Width < int.MaxValue ? proposedSize.Width : Width;
            int height = 0;
            foreach (Control child in Controls)
            {
                int rowHeight = Measure(child, width) + child.Margin.Vertical;
                height = sideBySide ? Math.Max(height, rowHeight) : height + rowHeight;
            }
            return new Size(width, height + Padding.Vertical);
        }
        protected override void OnLayout(LayoutEventArgs e)
        {
            if (arranging) return;
            arranging = true;
            try
            {
                int y = Padding.Top, x = Padding.Left, bottom = Padding.Top;
                foreach (Control child in Controls)
                {
                    // Resolve wrapping at the new width before measuring height.
                    // SetBounds can relayout a nested section; using its old height
                    // afterwards leaves empty rows and an inflated scroll range.
                    child.Width = ChildWidth(child, ClientSize.Width);
                    int height = Measure(child, ClientSize.Width);
                    child.SetBounds(x + child.Margin.Left, y + child.Margin.Top,
                        ChildWidth(child, ClientSize.Width), height);
                    bottom = Math.Max(bottom, child.Bottom + child.Margin.Bottom);
                    if (sideBySide) x += ColumnWidth(ClientSize.Width);
                    else y = bottom;
                }
                int needed = bottom + Padding.Bottom;
                if (Height != needed) Height = needed;
            }
            finally { arranging = false; }
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            // Read the palette fresh: a system theme switch repaints
            // without rebuilding the page. High contrast keeps the
            // square, system-colored rendering (no card border).
            var palette = TransferTheme.SettingsPalette;
            if (!IsCard || palette.Contrast)
            {
                return;
            }

            UiTokens.DrawRoundedBorder(
                this, e.Graphics, ClientRectangle, UiTokens.CardRadius, palette.Divider);
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateChildWidths();
        }
        protected override void OnControlAdded(ControlEventArgs e)
        {
            base.OnControlAdded(e);
            UpdateChildWidths(force: true);
        }
        private void UpdateChildWidths(bool force = false)
        {
            // Changing height alone must not invalidate every child's measurement.
            if (updatingWidths || (!force && constrainedWidth == ClientSize.Width)) return;
            updatingWidths = true; constrainedWidth = ClientSize.Width;
            SuspendLayout();
            try
            {
                foreach (Control child in Controls)
                    if (child is Label or CheckBox or FlowLayoutPanel)
                    {
                        var maximum = new Size(ChildWidth(child, ClientSize.Width), 0);
                        if (child.MaximumSize != maximum) child.MaximumSize = maximum;
                    }
            }
            finally { ResumeLayout(true); updatingWidths = false; }
        }
    }

    // The name is the semantic tag the theme walk recolors by, so a
    // system theme switch can tell muted explanation text from body
    // text without guessing from the previous theme's color value.
    private static Label Explanation(string text) => new()
    {
        Name = "explanation",
        Text = text, AutoSize = true, UseMnemonic = false,
        ForeColor = TransferTheme.SettingsPalette.Secondary,
    };

    private SettingsStack Section(string title, bool compact = false)
    {
        var stack = new SettingsStack(compact: compact) { IsCard = true };
        // Large-text scaling only (font points grown, DPI unchanged):
        // headings step down 10% so the two Other Options columns and
        // the Installation sections keep fitting the clamped window.
        // Bold + accent color still carry the hierarchy, and at 100%
        // or under real DPI scaling the heading matches the body font.
        float headingSize = Font.SizeInPoints > 11
            ? Font.SizeInPoints * 0.9f
            : Font.SizeInPoints;
        var headingFont = new Font(Font.FontFamily, headingSize, FontStyle.Bold);
        var heading = new Label
        {
            Name = "sectionHeading",
            Text = title, AutoSize = true, UseMnemonic = false, Font = headingFont,
            ForeColor = TransferTheme.SettingsPalette.Green,
        };
        heading.Disposed += (_, _) => headingFont.Dispose();
        stack.Add(heading);
        return stack;
    }
    private void SetOptionTip(Control option, string defaults, string explanation)
    {
        string text = explanation ?? toolTip.GetToolTip(option);
        if (defaults != null) text = (string.IsNullOrWhiteSpace(text) ? "" : text + "\n\n") + "Default: " + defaults + ".";
        toolTip.SetToolTip(option, text);
    }
    private void AddOption(SettingsStack parent, CheckBox option, string defaults, string explanation = null)
    {
        option.AutoSize = true; option.ResetFont();
        SetOptionTip(option, defaults, explanation);
        parent.Add(option);
    }
    private static Button SettingsButton(string text, EventHandler click = null)
    {
        var button = new Button
        {
            Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            // No vertical padding: MinimumSize already gives the 28px
            // token height at 100%, and at large text the font height
            // alone sets a taller button; extra padding only pushes
            // the Other Options columns past the clamped page height.
            Padding = new Padding(UiTokens.Space12, 0, UiTokens.Space12, 0),
            MinimumSize = new Size(0, UiTokens.SmallButtonHeight),
        };
        TransferTheme.SettingsPalette.Style(button);
        UiTokens.ApplyRoundedCorners(button, UiTokens.ButtonRadius);
        if (click != null) button.Click += click;
        return button;
    }
    private static FlowLayoutPanel Actions(params Control[] controls)
    {
        var flow = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = new Padding(0) };
        foreach (var control in controls)
        {
            control.Dock = DockStyle.None; control.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            // No vertical margin: the tallest control in the row (combo
            // box / button) already carries its own internal padding,
            // and the Other Options page stacks three of these rows in
            // the shortcuts section alone.
            control.Margin = new Padding(0, 0, UiTokens.Space8, 0);
            flow.Controls.Add(control);
        }
        return flow;
    }
    private void HostStack(TabPage tab, Control content)
    {
        tab.AutoScroll = true;
        // Large-text scaling narrows the page margin so the Other
        // Options columns get the width back (fewer wrapped rows in
        // the clamped window); normal scaling keeps PageMargin.
        int margin = Font.SizeInPoints > 11 ? UiTokens.Space8 : UiTokens.PageMargin;
        tab.Padding = new Padding(margin, 1, margin, 1);
        tab.Controls.Add(content); content.Dock = DockStyle.Top;
        RegisterDisabledOptionTips(content);
    }

    private CheckBox backgroundNotifications;
    private Control disabledOptionTipTarget;
    private ToolTip disabledOptionTip;
    private System.Windows.Forms.Timer disabledTipTimer;

    private void HideDisabledTip()
    {
        disabledTipTimer?.Stop();
        if (disabledOptionTipTarget?.Parent is { IsDisposed: false } host)
            disabledOptionTip?.Hide(host);
        disabledOptionTipTarget = null;
    }

    private void ShowDisabledTip(object sender, EventArgs e)
    {
        disabledTipTimer.Stop();
        var child = disabledOptionTipTarget;
        if (child is not { IsDisposed: false, Enabled: false, Visible: true, Parent: { } host } ||
            !ContainsFocus || Control.MouseButtons != MouseButtons.None ||
            host.GetChildAtPoint(host.PointToClient(Control.MousePosition), GetChildAtPointSkip.Invisible) != child)
        {
            HideDisabledTip();
            return;
        }
        disabledOptionTip ??= new ToolTip(components);
        disabledOptionTip.Show(toolTip.GetToolTip(child), host, child.Left, child.Bottom + 4, toolTip.AutoPopDelay);
    }

    private void RegisterDisabledOptionTips(Control host)
    {
        // Disabled controls receive no hover events. Wait on their enabled
        // parent, then check the hit target again after the delay.
        if (disabledTipTimer == null)
        {
            disabledTipTimer = new System.Windows.Forms.Timer(components);
            disabledTipTimer.Tick += ShowDisabledTip;
            tabControlSetting.SelectedIndexChanged += (_, _) => HideDisabledTip();
        }
        host.MouseMove += (_, e) =>
        {
            var child = host.GetChildAtPoint(e.Location, GetChildAtPointSkip.Invisible);
            if (child == disabledOptionTipTarget && child?.Enabled == false) return;
            bool reshow = disabledOptionTipTarget != null;
            HideDisabledTip();
            if (child?.Enabled != false || string.IsNullOrEmpty(toolTip.GetToolTip(child))) return;
            disabledOptionTipTarget = child;
            disabledTipTimer.Interval = reshow ? toolTip.ReshowDelay : toolTip.InitialDelay;
            disabledTipTimer.Start();
        };
        host.MouseLeave += (_, _) =>
        {
            if (disabledOptionTipTarget?.Parent == host) HideDisabledTip();
        };
        foreach (Control child in host.Controls)
            if (child.HasChildren) RegisterDisabledOptionTips(child);
    }

    private void LayoutPortableSettingsPages()
    {
        SuspendLayout();
        groupBoxShortcuts.SizeChanged -= GroupBoxShortcuts_SizeChanged;
        try
        {
            var mouse = Section("Mouse and screen switching", compact: true);
            AddOption(mouse, checkBoxMouseEdgeSwitching, "On");
            labelEasyMouse.Text = "Activation:"; labelEasyMouse.AutoSize = true;
            comboBoxEasyMouseOption.ResetFont();
            SetOptionTip(comboBoxEasyMouseOption, "Always", "Switch at a screen edge immediately, or only while holding Ctrl or Shift.");
            toolTip.SetToolTip(labelEasyMouse, toolTip.GetToolTip(comboBoxEasyMouseOption));
            mouse.Add(Actions(labelEasyMouse, comboBoxEasyMouseOption));
            AddOption(mouse, checkBoxCircle, "Off", "Wrap across the outside edges of your computer layout.");
            AddOption(mouse, checkBoxHideMouse, "On", "Hide the pointer on this PC while controlling another.");
            checkBoxDrawMouse.Text = "Show a fallback cursor";
            AddOption(mouse, checkBoxDrawMouse, "On", "Draw a replacement pointer when Windows reports that its cursor is invisible. Turn off if it conflicts with intentional cursor hiding.");
            checkBoxMouseMoveRelatively.Text = "Use relative mouse movement";
            AddOption(mouse, checkBoxMouseMoveRelatively, "Off", "Try this if pointer movement feels uneven between different screens.");

            var automaticUdp = new CheckBox
            {
                Name = "automaticUdp", Text = "Automatically use UDP for movement",
                Checked = Setting.Values.LiteUdp,
            };
            AddOption(mouse, automaticUdp, "On",
                "Use UDP for absolute pointer movement when both PCs support it. MWB falls back to TCP if UDP stops responding.\n\n" +
                "Clicks, drags, typing, scrolling and relative movement always use TCP. Turn this off to use TCP for all movement.");
            automaticUdp.CheckedChanged += (_, _) =>
            {
                if (automaticUdp.Checked == Setting.Values.LiteUdp) return;
                try { Setting.Values.SetLiteUdp(automaticUdp.Checked); }
                catch (Exception error) { automaticUdp.Checked = Setting.Values.LiteUdp; SettingsError(error); }
            };

            checkBoxBlockMouseAtCorners.Text = "Block switching at screen corners";
            AddOption(mouse, checkBoxBlockMouseAtCorners, "Off", "Reduce accidental switches near a corner.");
            AddOption(mouse, checkBoxBlockScreenSaver, "On", "Keep other PCs' screen savers from starting while you are actively using MWB.");

            var returnHome = new CheckBox
            {
                Name = "emergencyReturn", Text = "Return to this PC (Ctrl+Alt+Home)",
                Checked = Setting.Values.EmergencyReturnEnabled,
            };
            AddOption(mouse, returnHome, "Off",
                "If you’re controlling another PC, press Ctrl+Alt+Home on this keyboard to bring the mouse and keyboard back to this PC.\n\n" +
                "This works even when the other keyboard shortcuts are off.");
            returnHome.CheckedChanged += (_, _) =>
            {
                if (returnHome.Checked == Setting.Values.EmergencyReturnEnabled) return;
                try { Setting.Values.SetEmergencyReturnEnabled(returnHome.Checked); }
                catch (Exception error) { returnHome.Checked = Setting.Values.EmergencyReturnEnabled; SettingsError(error); }
            };

            var sharing = Section("Clipboard and file transfers", compact: true);
            AddOption(sharing, checkBoxShareClipboard, "On", "Share copied text and images between PCs.");
            AddOption(sharing, checkBoxTransferFile, "On");
            UpdatePortableTransferFileText();
            var receivingLabel = new Label { Text = "Receiving folder on this PC", AutoSize = true };
            sharing.Add(receivingLabel);
            receivingFolderPath = Explanation(ReceivingFolderText());
            receivingFolderPath.Name = "receivingFolderPath";
            // A filesystem path is user data: without this, UiLanguage.Apply
            // remembers the first path as the label's original caption and a
            // language switch restores it over a newly chosen folder.
            receivingFolderPath.Tag = "UserData";
            sharing.Add(receivingFolderPath);
            const string receivingHelp = "Used for new drag/drop transfers when you aren't dropping into an Explorer folder. Existing transfers keep their destination.\n\nDefault: Desktop \\ MouseWithoutBorders.";
            toolTip.SetToolTip(receivingLabel, receivingHelp);
            toolTip.SetToolTip(receivingFolderPath, receivingHelp);
            sharing.Add(Actions(SettingsButton("Choose folder…", ChooseReceivingFolder), SettingsButton("Use default", ResetReceivingFolder)));
            automaticTransferClose = new CheckBox { Name = "automaticTransferClose", Text = "Automatically close finished transfers", Checked = Setting.Values.AutoCloseTransferWindow };
            AddOption(sharing, automaticTransferClose, "On", "Close this window 10 seconds after transfers and cleanup finish. Click anywhere in it to keep it open. Errors stay visible.");
            automaticTransferClose.CheckedChanged += (_, _) =>
            {
                if (refreshingTransferPreference) return;
                try { Setting.Values.SetAutoCloseTransferWindow(automaticTransferClose.Checked); }
                catch (Exception error)
                {
                    refreshingTransferPreference = true;
                    try { automaticTransferClose.Checked = Setting.Values.AutoCloseTransferWindow; }
                    finally { refreshingTransferPreference = false; }
                    SettingsError(error);
                }
            };

            var openReceived = new CheckBox { Name = "openReceivedFolder", Text = "Open folder after receiving files", Checked = Setting.Values.OpenReceivedFolder };
            AddOption(sharing, openReceived, "On", "When a transfer finishes successfully, open its folder in File Explorer on this PC. If the folder is already open, bring it forward. You can always use Open folder in the transfer window.");
            openReceived.CheckedChanged += (_, _) =>
            {
                if (openReceived.Checked == Setting.Values.OpenReceivedFolder) return;
                try { Setting.Values.SetOpenReceivedFolder(openReceived.Checked); }
                catch (Exception error) { openReceived.Checked = Setting.Values.OpenReceivedFolder; SettingsError(error); }
            };

            backgroundNotifications = new CheckBox
            {
                Name = "backgroundNotifications", Text = "Show background notifications",
                Checked = Setting.Values.ShowClipNetStatus,
            };
            AddOption(sharing, backgroundNotifications, "Off",
                "Show occasional Windows notifications for network, clipboard and shortcut activity. See the Network tab for connection history.");
            backgroundNotifications.CheckedChanged += (_, _) =>
            {
                if (backgroundNotifications.Checked == Setting.Values.ShowClipNetStatus) return;
                try { Setting.Values.SetBackgroundNotifications(backgroundNotifications.Checked); }
                catch (Exception error) { backgroundNotifications.Checked = Setting.Values.ShowClipNetStatus; SettingsError(error); }
            };

            var columns = new SettingsStack(sideBySide: true, compact: true) { Padding = Padding.Empty };
            columns.Add(mouse); columns.Add(sharing);

            var shortcuts = new SettingsStack(compact: true);
            labelSwitchBetweenMachine.Text = "Switch PCs, Ctrl+Alt:"; labelSwitchBetweenMachine.AutoSize = true; labelSwitchBetweenMachine.ResetFont();
            // Short range captions instead of "&F1, F2, F3, F4" /
            // "1, 2, 3, 4 (&D)": with the long forms the master switch
            // and the switch-PC row cannot share one line at 200% text
            // scaling, and the extra row is what pushed Other Options
            // past the working-area-clamped page height. The tooltip
            // still spells out the exact keys. The number radio's
            // mnemonic is D (for digits), not 1: Alt+1..Alt+9 are the
            // tab mnemonics, and the tab handler ate Alt+1 before the
            // radio ever saw it.
            radioButtonF1.Text = "&F1-F4";
            radioButtonNum.Text = NumberSwitchCaption;
            foreach (var control in new Control[] { labelSwitchBetweenMachine, radioButtonF1, radioButtonNum, radioButtonDisable })
            {
                control.ResetFont();
                SetOptionTip(control, "None", "Hold Ctrl+Alt and the chosen function key (F1-F4) or number (1-4) to switch directly to a PC.");
            }
            // Master switch shares the switch-PC row: one row instead
            // of two at every scale (the flow still wraps gracefully
            // if a translation ever outgrows the page width).
            checkBoxEnableKeyboardShortcuts.AutoSize = true;
            checkBoxEnableKeyboardShortcuts.ResetFont();
            SetOptionTip(checkBoxEnableKeyboardShortcuts, "Off", "Assignments below are preserved while shortcuts are disabled.");
            shortcuts.Add(Actions(checkBoxEnableKeyboardShortcuts, labelSwitchBetweenMachine, radioButtonF1, radioButtonNum, radioButtonDisable));
            ConfigureShortcut(labelLockMachine, "Lock PCs", comboBoxLockMachine);
            ConfigureShortcut(labelSwitch2AllPCMode, "All PCs", comboBoxSwitchToAllPC);
            ConfigureShortcut(labelReconnect, "Reconnect", comboBoxReconnect);
            ConfigureShortcut(LabelToggleEasyMouse, "Toggle edge switching", comboBoxEasyMouse);
            shortcuts.Add(Actions(labelLockMachine, comboBoxLockMachine, labelSwitch2AllPCMode, comboBoxSwitchToAllPC));
            shortcuts.Add(Actions(labelReconnect, comboBoxReconnect, LabelToggleEasyMouse, comboBoxEasyMouse));
            groupBoxOtherOptions.Visible = groupBoxShortcuts.Visible = false;
            // Avoid stacking outer margins on top of the two sections' own padding.
            var content = new SettingsStack(compact: true) { Padding = new Padding(UiTokens.Space4 / 2, 0, UiTokens.Space4 / 2, 0) };
            content.Add(columns);
            content.Add(new Panel
            {
                // 2px in the Divider tone: a 1px Border-tinted panel is
                // invisible against the page (and reads as transparent
                // when rendered off-screen at large scaling).
                Name = "keyboardShortcutDivider", Height = 2,
                BackColor = TransferTheme.SettingsPalette.Divider,
            });
            content.Add(shortcuts);
            HostStack(tabPageOther, content);

            ConfigureIpMappings();
            checkBoxTwoRow.Text = "Two rows";
            toolTip.SetToolTip(checkBoxTwoRow, "Arrange the computers in two rows to match screens above and below each other.");
            UpdatePortableShortcutControlState();
        }
        finally { ResumeLayout(true); }
    }

    private void ConfigureShortcut(Label label, string title, ComboBox choice)
    {
        label.Text = title + ", Ctrl+Alt:"; label.AutoSize = true; label.ResetFont(); choice.ResetFont();
        choice.Width = Math.Max(60, TextRenderer.MeasureText("None", choice.Font).Width + 32);
        SetOptionTip(choice, "None", toolTip.GetToolTip(choice));
        toolTip.SetToolTip(label, toolTip.GetToolTip(choice));
    }
    private string ReceivingFolderText() => string.IsNullOrEmpty(Setting.Values.DefaultReceivingFolder)
        ? TransferReceivePreferences.DesktopFolder : Setting.Values.DefaultReceivingFolder;
    private void ChooseReceivingFolder(object sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog { Description = UiLanguage.Text("Receiving folder on this PC"), UseDescriptionForTitle = true, SelectedPath = ReceivingFolderText() };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            string folder = TransferReceivePreferences.NormalizeFolder(dialog.SelectedPath);
            TransferReceivePreferences.ValidateWritable(folder);
            Setting.Values.SetDefaultReceivingFolder(folder); UpdateReceivingFolderText();
        }
        catch (Exception error) { SettingsError(error); }
    }
    private void ResetReceivingFolder(object sender, EventArgs e)
    {
        try { Setting.Values.SetDefaultReceivingFolder(""); UpdateReceivingFolderText(); }
        catch (Exception error) { SettingsError(error); }
    }
    private void UpdateReceivingFolderText()
    {
        receivingFolderPath.Text = ReceivingFolderText();
        UiLanguage.ForgetOriginal(receivingFolderPath);
    }
    private void SettingsError(Exception error)
    {
        Logger.Log("Settings: " + error.Message);
        MessageBox.Show(IsDisposed ? null : this,
            UiLanguage.Text("The setting could not be saved. Your previous value is unchanged.") + "\r\n\r\n"
                + UiLanguage.Text("Details:") + " " + error.Message,
            UiLanguage.Text("Could not change setting"), MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private void AddPortableSettingsTab()
    {
        var tab = new TabPage { Text = "Installation", Name = "installationTab", BackColor = TransferTheme.SettingsPalette.Canvas };
        var content = Section(PortableApplication.IsInstalledCopy ? "Installed for your Windows account" : "Running as a portable copy");
        content.Add(Explanation(PortableApplication.IsInstalledCopy
            ? "Choose whether MWB starts when you sign in, or uninstall this copy."
            : "Run MWB from this folder, or install it for your Windows account and keep your current settings."));
        content.Add(new Label { Text = "Application location", AutoSize = true });
        var executablePathLabel = Explanation(PortableApplication.CurrentExecutablePath);
        executablePathLabel.Tag = "UserData";
        content.Add(executablePathLabel);
        content.Add(new Label { Text = "Preferences", AutoSize = true });
        var settingsPathLabel = Explanation(PortableApplication.CurrentSettingsPath);
        settingsPathLabel.Tag = "UserData";
        content.Add(settingsPathLabel);
        content.Add(SettingsButton("Open folder", (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(Path.GetDirectoryName(PortableApplication.CurrentExecutablePath)) { UseShellExecute = true }); }
            catch (Exception error) { SettingsError(error); }
        }));
        if (PortableApplication.IsInstalledCopy)
        {
            installationStartup = new CheckBox { Text = "Start with Windows", Name = "installationStartup" };
            AddOption(content, installationStartup, null, "Start this installed copy when you sign in to Windows.");
            installationStartup.CheckedChanged += (_, _) =>
            {
                if (refreshingInstallation) return;
                try { PortableApplication.SetStartWithWindows(installationStartup.Checked); }
                catch (Exception error) { RefreshInstallationStartup(); SettingsError(error); }
            };
            RefreshInstallationStartup();
            tab.Enter += (_, _) => RefreshInstallationStartup();
            content.Add(SettingsButton("Uninstall…", UninstallInstalledCopy));
        }
        else content.Add(SettingsButton("Install for me…", InstallPortableCopyButton_Click));
        content.Add(Explanation("Your settings are saved beside MouseWithoutBorders.exe. Updates are downloaded manually."));

        var service = Section("System service mode (optional)");
        service.Add(Explanation(
            "Normal mode needs no service and cannot control the Windows sign-in, lock or UAC screens. " +
            "Service mode installs a Windows service (administrator approval required) that keeps mouse and keyboard " +
            "sharing working on those screens, using the same preferences file shown above. " +
            "Keep this folder in a fixed local location while service mode is on; moving or deleting it breaks the service."));
        serviceStatusLabel = Explanation(string.Empty);
        serviceStatusLabel.Name = "serviceStatus";
        service.Add(serviceStatusLabel);
        serviceInstallButton = SettingsButton("Install and enable service…", ServiceInstallButton_Click);
        serviceInstallButton.Name = "serviceInstall";
        serviceUninstallButton = SettingsButton("Uninstall service…", ServiceUninstallButton_Click);
        serviceUninstallButton.Name = "serviceUninstall";
        service.Add(Actions(serviceInstallButton, serviceUninstallButton));
        content.Add(service);
        tab.Enter += (_, _) => RefreshServiceSection();
        RefreshServiceSection();

        HostStack(tab, content); tabControlSetting.TabPages.Add(tab);
    }

    private void RefreshServiceSection()
    {
        if (IsDisposed || serviceStatusLabel == null || serviceStatusLabel.IsDisposed)
        {
            return;
        }

        var state = ServiceMode.Query(out string registeredPath, out bool running);
        string registeredPrefs = ServiceMode.GetPrefsFromCommandLine(registeredPath);
        bool prefsMatch = ServiceMode.PathsEqual(registeredPrefs, PortableApplication.CurrentSettingsPath);
        bool useService = Setting.Values.UseService;

        string status = state switch
        {
            ServiceInstallState.NotInstalled => UiLanguage.Text("Service mode is off. No service is installed."),
            ServiceInstallState.InstalledForThisPath when !prefsMatch => UiLanguage.Format(
                "The service is installed for this copy but points at another preferences file:\r\n{0}\r\nRepair it to use the preferences above.", registeredPrefs ?? string.Empty),
            ServiceInstallState.InstalledForThisPath => UiLanguage.Format(
                useService
                    ? (running ? "Service mode is on and the service is running." : "Service mode is on, but the service is not running. It starts with Windows and when this app starts; if it still does not run, check Settings > Installation.")
                    : "The service is installed for this copy but service mode is off."),
            ServiceInstallState.InstalledForAnotherPath => UiLanguage.Format(
                "A Mouse Without Borders service is installed for another copy:\r\n{0}", registeredPath ?? string.Empty),
            _ => UiLanguage.Text("The service state could not be read."),
        };
        serviceStatusLabel.Text = status;

        serviceInstallButton.Text = UiLanguage.Text(state switch
        {
            ServiceInstallState.InstalledForThisPath when prefsMatch && !useService => "Enable service mode",
            ServiceInstallState.InstalledForThisPath when prefsMatch => "Repair service registration…",
            ServiceInstallState.InstalledForAnotherPath => "Point the service at this copy…",
            ServiceInstallState.Unknown => "Check service state again",
            _ => "Install and enable service…",
        });
        bool policyDisabled = Setting.Values.AllowServiceModeIsGpoConfigured;
        if (policyDisabled && !serviceBusy)
        {
            serviceStatusLabel.Text = UiLanguage.Text("Service mode is disabled by administrator policy.");
        }

        if (serviceBusy)
        {
            serviceStatusLabel.Text = UiLanguage.Text("Working on the service… Windows may ask for administrator approval. Please wait.");
        }
        else if (state == ServiceInstallState.Unknown && !policyDisabled)
        {
            serviceStatusLabel.Text = UiLanguage.Text("The service state could not be read. Choose Check service state again; if it keeps failing, restart Mouse Without Borders or uninstall the service from Windows Services (MouseWithoutBorders.Portable.Service).");
        }

        // Repair stays available while the service is running: a running
        // service can still have a stale registration, preferences path or
        // DACL, and disabling the button left no way to fix it short of
        // uninstalling. Unknown keeps a retry path instead of a dead end,
        // and a service registered for another copy can still be removed.
        serviceInstallButton.Enabled = !policyDisabled && !serviceBusy;
        serviceUninstallButton.Enabled = !serviceBusy
            && state is ServiceInstallState.InstalledForThisPath or ServiceInstallState.InstalledForAnotherPath;
    }

    // Persists UseService durably before any restart is offered: the restarted
    // copy and the service host read the flag from disk, so the coalesced async
    // writer must not still be holding the old value. Safe to call after this
    // window is disposed (the service operation already happened); only the
    // error dialog is skipped then.
    private bool TrySetUseService(bool value)
    {
        try
        {
            Setting.Values.UseService = value;
            Setting.Values.SaveSettingsSynchronously();
            return true;
        }
        catch (Exception error)
        {
            if (IsDisposed)
            {
                Logger.Log("Settings: " + error.Message);
            }
            else
            {
                RefreshServiceSection();
                SettingsError(error);
            }

            return false;
        }
    }

    // Why a preferences path cannot host the service, as an English source
    // string for UiLanguage; null when the path is acceptable. Pure and
    // testable: the elevated side would grant ACLs on the preferences
    // folder, so a drive root or the Windows directory must be rejected
    // here, before the confirmation dialog and the UAC prompt.
    internal static string ServicePrefsPathProblem(string prefsPath, string windowsDirectory)
    {
        if (ServiceMode.TryValidatePrefsPath(prefsPath, windowsDirectory, out _))
        {
            return null;
        }

        string folder = null;
        try { folder = Path.GetDirectoryName(prefsPath); } catch (ArgumentException) { }
        if (!string.IsNullOrEmpty(folder))
        {
            string root = Path.GetPathRoot(folder);
            if (!string.IsNullOrEmpty(root)
                && folder.TrimEnd('\\', '/').Equals(root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                return "Mouse Without Borders is running from the root of a drive ({0}). The system service cannot be installed from there, because Windows would have to grant the service access to the whole drive.\r\n\r\nMove this folder somewhere like Documents or Desktop, start Mouse Without Borders from the new location, then install the service again. Nothing was changed and no administrator approval was requested.";
            }

            if (!string.IsNullOrWhiteSpace(windowsDirectory)
                && (folder.Equals(windowsDirectory.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
                    || folder.StartsWith(windowsDirectory.TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase)))
            {
                return "Mouse Without Borders is running from inside the Windows folder ({0}). The system service cannot be installed from there.\r\n\r\nMove this folder somewhere like Documents or Desktop, start Mouse Without Borders from the new location, then install the service again. Nothing was changed and no administrator approval was requested.";
            }
        }

        return "The preferences file location ({0}) cannot be used by the system service. Move this folder somewhere like Documents or Desktop, start Mouse Without Borders from the new location, then install the service again. Nothing was changed and no administrator approval was requested.";
    }

    private void SetServiceBusy(bool busy)
    {
        serviceBusy = busy;
        if (!IsDisposed)
        {
            UseWaitCursor = busy;
        }

        RefreshServiceSection();
    }

    private void ServiceInstallButton_Click(object sender, EventArgs e)
    {
        if (serviceBusy)
        {
            return;
        }

        var state = ServiceMode.Query(out string registeredPath, out _);
        if (state == ServiceInstallState.Unknown)
        {
            // Retry path for an unreadable state instead of a dead end.
            RefreshServiceSection();
            return;
        }

        string registeredPrefs = ServiceMode.GetPrefsFromCommandLine(registeredPath);
        bool prefsMatch = ServiceMode.PathsEqual(registeredPrefs, PortableApplication.CurrentSettingsPath);

        if (state == ServiceInstallState.InstalledForThisPath && prefsMatch && !Setting.Values.UseService)
        {
            // "Enable service mode": the registration already matches, so
            // nothing is rewritten; just persist and restart. The matched
            // and already-enabled cases are "Repair service registration…"
            // (including while the service is running) and fall through to
            // Install below so the registration, preferences path and DACL
            // are rewritten and the service is started.
            if (!TrySetUseService(true))
            {
                return;
            }

            RefreshServiceSection();
            OfferRestartForServiceMode();
            return;
        }

        // Pre-flight before the confirmation and any UAC prompt: running
        // from a drive root or the Windows folder can never host the
        // service, and the user should learn that here, not from an
        // elevated failure after approving.
        string problem = ServicePrefsPathProblem(
            PortableApplication.CurrentSettingsPath,
            Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (problem != null)
        {
            MessageBox.Show(this,
                UiLanguage.Format(problem, Path.GetDirectoryName(PortableApplication.CurrentSettingsPath) ?? PortableApplication.CurrentSettingsPath),
                UiLanguage.Text("System service mode"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        string message = state == ServiceInstallState.InstalledForAnotherPath
            ? UiLanguage.Format("A Mouse Without Borders service is installed for another copy:\r\n\r\n{0}\r\n\r\nPoint it at this copy and use it? Installing needs administrator approval; Windows will ask once.", registeredPath ?? string.Empty)
            : UiLanguage.Text("Install the Mouse Without Borders service and enable service mode?\r\n\r\nThe service keeps the mouse and keyboard shared on the sign-in, lock and UAC screens. Installing needs administrator approval; Windows will ask once.\r\n\r\nYou can uninstall it later in Settings > Installation.");
        if (MessageBox.Show(this, message, UiLanguage.Text("System service mode"),
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            return;
        }

        SetServiceBusy(true);
        ServiceMode.Install(result =>
        {
            SetServiceBusy(false);
            if (result == ServiceInstallResult.Succeeded)
            {
                // Persist even if the window closed during the UAC prompt,
                // otherwise the installed service would read UseService=false
                // from disk and exit. Only the UI part needs the window.
                bool persisted = TrySetUseService(true);
                if (IsDisposed || !persisted)
                {
                    return;
                }

                RefreshServiceSection();
                OfferRestartForServiceMode();
                return;
            }

            if (IsDisposed)
            {
                return;
            }

            RefreshServiceSection();
            MessageBox.Show(IsDisposed ? null : this, ServiceMode.DescribeFailure(result, "installed"),
                UiLanguage.Text("System service mode"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
        });
    }

    private void ServiceUninstallButton_Click(object sender, EventArgs e)
    {
        if (serviceBusy)
        {
            return;
        }

        if (MessageBox.Show(this,
            UiLanguage.Text("Uninstall the Mouse Without Borders service and turn service mode off?\r\n\r\nThe sign-in, lock and UAC screens will no longer be shared. Your preferences are kept. Administrator approval is required."),
            UiLanguage.Text("System service mode"),
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        SetServiceBusy(true);
        ServiceMode.Uninstall(result =>
        {
            SetServiceBusy(false);
            if (result == ServiceInstallResult.Succeeded)
            {
                // Persist even if the window closed during the UAC prompt, so a
                // later start does not try to use the removed service.
                bool persisted = TrySetUseService(false);
                if (IsDisposed || !persisted)
                {
                    return;
                }

                RefreshServiceSection();
                MessageBox.Show(IsDisposed ? null : this,
                    Common.RunWithNoAdminRight
                        ? UiLanguage.Text("The service was removed and service mode is off.")
                        : UiLanguage.Text("The service was removed and service mode is off. This copy is still running as SYSTEM; exit it and start Mouse Without Borders normally."),
                    UiLanguage.Text("System service mode"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (IsDisposed)
            {
                return;
            }

            RefreshServiceSection();
            MessageBox.Show(IsDisposed ? null : this, ServiceMode.DescribeFailure(result, "uninstalled"),
                UiLanguage.Text("System service mode"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
        });
    }

    private void OfferRestartForServiceMode()
    {
        if (IsDisposed || !Common.RunWithNoAdminRight)
        {
            // Already the SYSTEM instance the service launched, or the window
            // closed while the service operation was in flight.
            return;
        }

        if (MessageBox.Show(IsDisposed ? null : this,
            UiLanguage.Format("The service is ready. Restart {0} now to use it?\r\n\r\nUntil you restart, this window keeps running as before.", Application.ProductName),
            UiLanguage.Text("System service mode"),
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            return;
        }

        RestartApplicationForServiceMode();
    }

    private void RestartApplicationForServiceMode()
    {
        if (Common.MainForm == null)
        {
            return;
        }

        // Let the replacement start before this instance is found by window title,
        // and free the per-desktop single-instance event for the service instance.
        Common.MainForm.Text = Setting.Values.MyIdEx;
        MachineStuff.ReleaseOneInstanceGuard();
        try
        {
            _ = Process.Start(new ProcessStartInfo(PortableApplication.CurrentExecutablePath, PortableApplication.RestartArguments(null)) { UseShellExecute = false });
        }
        catch (Exception error)
        {
            Common.MainForm.Text = Setting.Values.MyID;
            MachineStuff.AssertOneInstancePerDesktopSession();
            MessageBox.Show(IsDisposed ? null : this, UiLanguage.Format("Cannot restart {0}: {1}", Application.ProductName, error.Message),
                Application.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        Common.MainForm.Quit(cleanup: true, isFormClosing: false);
    }
    private void RefreshInstallationStartup()
    {
        refreshingInstallation = true;
        try { installationStartup.Checked = PortableApplication.IsStartWithWindowsEnabled(); }
        catch (Exception error) { SettingsError(error); }
        finally { refreshingInstallation = false; }
    }
    private void UninstallInstalledCopy(object sender, EventArgs e)
    {
        if (MessageBox.Show(this, UiLanguage.Text("Uninstall this copy of Mouse Without Borders?"), UiLanguage.Text("Uninstall Mouse Without Borders"),
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        if (ServiceMode.Query(out _, out _) == ServiceInstallState.InstalledForThisPath
            && MessageBox.Show(this,
                UiLanguage.Text("The system service for this copy is still installed. Uninstall the service first from Settings > Installation, then uninstall this copy, so Windows does not keep trying to start a deleted program."),
                UiLanguage.Text("System service mode"), MessageBoxButtons.OK, MessageBoxIcon.Warning) == DialogResult.OK)
        {
            return;
        }

        var choice = MessageBox.Show(this, UiLanguage.Text("Delete MouseWithoutBorders.prefs.json too?\n\nChoose No to keep your computer layout, security key, and preferences for a later reinstall."),
            UiLanguage.Text("Delete preferences?"), MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (choice == DialogResult.Cancel) return;
        try
        {
            if (!SaveIpMappings()) return;
            Common.MainForm?.Quit(cleanup: true, isFormClosing: false,
                afterPreflight: () => PortableApplication.BeginUninstall(choice == DialogResult.Yes));
        }
        catch (Exception error) { SettingsError(error); }
    }

    internal void ExportDiagnostics()
    {
        string contents = string.Join("\r\n", DiagnosticExport.ContentsDescription.Select(line => "- " + UiLanguage.Text(line)));
        string message = UiLanguage.Format(
            "Export a diagnostics bundle (zip) for feedback?\r\n\r\nIt contains:\r\n{0}\r\n\r\nThe pairing/security key, other key material in the preferences, and clipboard contents are never included. Computer names, IP addresses and local paths are included; review the bundle before sharing it.",
            contents);
        if (MessageBox.Show(this, message, UiLanguage.Text("Export diagnostics"),
                MessageBoxButtons.YesNo, MessageBoxIcon.Information, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        using var dialog = new SaveFileDialog
        {
            Title = UiLanguage.Text("Export diagnostics"),
            Filter = UiLanguage.Text("Zip archive (*.zip)|*.zip"),
            FileName = "MouseWithoutBorders-diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip",
            AddExtension = true,
            DefaultExt = "zip",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            DiagnosticExport.CreateZip(dialog.FileName, PortableDiagnosticControls());
            MessageBox.Show(this,
                UiLanguage.Format("Diagnostics bundle saved to:\r\n{0}", dialog.FileName),
                UiLanguage.Text("Export diagnostics"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception error)
        {
            Logger.Log(error);
            MessageBox.Show(this,
                UiLanguage.Text("The diagnostics bundle could not be saved.\r\n\r\n") + error.Message,
                UiLanguage.Text("Export diagnostics"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private IEnumerable<Control.ControlCollection> PortableDiagnosticControls()
    {
        // About can follow Installation. Collect settings by page identity, independent of tab order.
        foreach (TabPage tab in tabControlSetting.TabPages)
        {
            if (tab == tabPageOther || tab == tabPageAdvancedSettings || tab.Name is "networkTab" or "installationTab")
                foreach (var collection in VisibleCollections(tab)) yield return collection;
        }
    }
    private static IEnumerable<Control.ControlCollection> VisibleCollections(Control parent)
    {
        yield return parent.Controls;
        foreach (Control child in parent.Controls)
            if (child is not GroupBox && child.HasChildren)
                foreach (var collection in VisibleCollections(child)) yield return collection;
    }
}
#endif
