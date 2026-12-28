// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.

#if PORTABLE_SINGLE_FILE

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

using MouseWithoutBorders.Class;

namespace MouseWithoutBorders.Core;

internal enum FirstLaunchChoice
{
    Cancel,
    Portable,
    Install,
}

internal sealed class FirstLaunchForm : System.Windows.Forms.Form
{
    private readonly TextBox installDirectoryTextBox;
    private readonly CheckBox startWithWindowsCheckBox;
    private readonly CheckBox createDesktopShortcutCheckBox;
    private readonly Label preferencesPathLabel;
    private readonly ComboBox languageSelector;
    private readonly Label computerNameLabel;
    private Label languageLabel;
    private Label titleLabel;
    private Label descriptionLabel;
    private Label pairingStepsLabel;
    private GroupBox installOptionsGroup;
    private Label locationLabel;
    private Button browseButton;
    private Label preferencesHeadingLabel;
    private Label preferencesExplanationLabel;
    private Label privacyLabel;
    private Button installButton;
    private Button portableButton;
    private Button cancelButton;
    private bool layingOutContent;
    private TransferTheme currentTheme;
    private bool themeApplied;
    private readonly bool installingExistingPreferences;
    private readonly List<Font> ownedFonts = new();

    // Fonts created for this dialog are owned by it; SystemFonts are shared
    // and must not be disposed.
    private Font OwnFont(Font font)
    {
        ownedFonts.Add(font);
        return font;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            foreach (var font in ownedFonts)
            {
                font.Dispose();
            }

            ownedFonts.Clear();
        }
    }

    internal string SelectedLanguage => languageSelector.SelectedIndex == 1 ? UiLanguage.English : UiLanguage.Chinese;

    internal FirstLaunchForm(string defaultInstallDirectory, bool installingExistingPreferences = false)
    {
        this.installingExistingPreferences = installingExistingPreferences;

        Text = installingExistingPreferences ? "Install Mouse Without Borders" : "Welcome to Mouse Without Borders";
        StartPosition = installingExistingPreferences ? FormStartPosition.CenterParent : FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = !installingExistingPreferences;
        TopMost = installingExistingPreferences;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(640, 639);
        // At high DPI on a small screen the scaled dialog can exceed the
        // working area; clamp it (OnLoad/DpiChanged) and scroll instead of
        // pushing the Install/Cancel buttons off screen.
        AutoScroll = true;
        // Colors come from ApplyTheme (system light/dark palette,
        // high contrast first); nothing is hard-coded here, so the
        // dialog cannot strand light text on a white background in
        // dark mode or hide system text in high contrast.

        try
        {
            StandaloneBranding.Apply(this);
        }
        catch
        {
            // The dialog still works if Windows cannot read the executable icon.
        }

        languageLabel = new Label
        {
            AutoSize = true,
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(408, 26),
            Text = "语言 / Language",
        };

        languageSelector = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(512, 22),
            Size = new Size(100, 25),
        };
        languageSelector.AccessibleName = "语言 / Language";
        languageSelector.Items.AddRange(new object[] { "简体中文", "English" });
        languageSelector.SelectedIndex = UiLanguage.Language == UiLanguage.English ? 1 : 0;
        languageSelector.SelectedIndexChanged += (_, _) =>
        {
            UiLanguage.SetLanguage(SelectedLanguage);
            if (installingExistingPreferences)
            {
                // The install path moves the existing preferences file, so
                // persist the choice there now; otherwise the installed
                // copy starts in the previously saved language. (First
                // launch passes SelectedLanguage to the initial save.)
                try { Setting.Values.SetLanguage(SelectedLanguage); }
                catch (Exception) { /* Installation re-saves preferences; keep the dialog usable. */ }
            }

            RefreshLanguage();
        };

        titleLabel = new Label
        {
            AutoSize = true,
            Font = OwnFont(new Font(SystemFonts.MessageBoxFont.FontFamily, 14F, FontStyle.Bold)),
            Location = new Point(28, 22),
            Text = installingExistingPreferences ? "Install this portable copy" : "How would you like to run it?",
        };

        descriptionLabel = new Label
        {
            AutoSize = true,
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(30, 58),
            MaximumSize = new Size(580, 0),
            Text = installingExistingPreferences
                ? "Choose where to keep the installed copy. Your existing security key, computer layout, and options will move with it."
                : "Install a personal copy for everyday use, or run this EXE portably from its current folder. Either way, all settings stay beside the EXE.",
        };

        computerNameLabel = new Label
        {
            Tag = "UserData",
            AutoSize = false,
            Font = OwnFont(new Font(SystemFonts.MessageBoxFont, FontStyle.Bold)),
            Location = new Point(30, 108),
            Size = new Size(578, 22),
            Text = UiLanguage.Format("This computer: {0}", Environment.MachineName),
        };

        pairingStepsLabel = new Label
        {
            AutoSize = true,
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(30, 134),
            MaximumSize = new Size(580, 0),
            Text = installingExistingPreferences
                ? "Your security key and computer layout move with the installed copy, so pairing keeps working."
                : "Pairing steps: 1) Finish this setup on the first PC and copy its security key from Settings. 2) Install or run Mouse Without Borders on every other PC and enter exactly the same key. 3) Arrange the computer tiles to match your desk, then click Apply on every PC.",
        };

        installOptionsGroup = new GroupBox
        {
            Font = OwnFont(new Font(SystemFonts.MessageBoxFont, FontStyle.Bold)),
            Location = new Point(30, 204),
            Size = new Size(580, 166),
            Text = "Install options (used only with Install for me)",
        };

        locationLabel = new Label
        {
            AutoSize = true,
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(16, 30),
            Text = "Install location",
        };

        installDirectoryTextBox = new TextBox
        {
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(16, 54),
            Size = new Size(452, 25),
            Text = defaultInstallDirectory,
            AccessibleName = "Install location",
        };

        browseButton = new Button
        {
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(477, 52),
            Size = new Size(87, 29),
            Text = "Browse…",
        };
        browseButton.Click += BrowseButton_Click;

        startWithWindowsCheckBox = new CheckBox
        {
            AutoSize = true,
            Checked = false,
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(16, 92),
            Text = "Start Mouse Without Borders when I sign in to Windows",
        };

        createDesktopShortcutCheckBox = new CheckBox
        {
            AutoSize = true,
            Checked = true,
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(16, 121),
            Text = "Create a desktop shortcut",
        };

        preferencesHeadingLabel = new Label
        {
            AutoSize = true,
            Font = OwnFont(new Font(SystemFonts.MessageBoxFont, FontStyle.Bold)),
            Location = new Point(30, 389),
            Text = "Preferences file: " + PortableApplication.SettingsFileName,
        };

        preferencesPathLabel = new Label
        {
            Tag = "UserData",
            AutoSize = false,
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(33, 415),
            Size = new Size(575, 48),
        };

        preferencesExplanationLabel = new Label
        {
            AutoSize = true,
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(33, 470),
            MaximumSize = new Size(575, 0),
            Text = installingExistingPreferences
                ? "The current JSON preferences will be moved after MWB closes, so the installed copy keeps your security key, computer layout, and options."
                : "This JSON file stores your shared security key, computer layout, and options. Keep it private. Deleting it resets first-run setup.",
        };

        privacyLabel = new Label
        {
            AutoSize = true,
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(33, 539),
            MaximumSize = new Size(575, 0),
            Text = "No service is installed by default. An optional system service for the sign-in, lock and UAC screens can be enabled later in Settings > Installation.",
        };

        installButton = new Button
        {
            Font = OwnFont(new Font(SystemFonts.MessageBoxFont, FontStyle.Bold)),
            Location = new Point(435, 589),
            Size = new Size(175, 36),
            Text = "Install for me",
        };
        installButton.Click += InstallButton_Click;

        portableButton = new Button
        {
            Location = new Point(245, 589),
            Size = new Size(180, 36),
            Text = "Run portable here",
            Visible = !installingExistingPreferences,
        };
        portableButton.Click += PortableButton_Click;

        cancelButton = new Button
        {
            DialogResult = DialogResult.Cancel,
            Location = new Point(30, 589),
            Size = new Size(92, 36),
            Text = "Cancel",
        };
        cancelButton.Click += (_, _) => Choice = FirstLaunchChoice.Cancel;

        Controls.Add(languageLabel);
        Controls.Add(languageSelector);
        Controls.Add(titleLabel);
        Controls.Add(descriptionLabel);
        Controls.Add(computerNameLabel);
        Controls.Add(pairingStepsLabel);
        installOptionsGroup.Controls.Add(locationLabel);
        installOptionsGroup.Controls.Add(installDirectoryTextBox);
        installOptionsGroup.Controls.Add(browseButton);
        installOptionsGroup.Controls.Add(startWithWindowsCheckBox);
        installOptionsGroup.Controls.Add(createDesktopShortcutCheckBox);
        Controls.Add(installOptionsGroup);
        Controls.Add(preferencesHeadingLabel);
        Controls.Add(preferencesPathLabel);
        Controls.Add(preferencesExplanationLabel);
        Controls.Add(privacyLabel);
        Controls.Add(cancelButton);
        Controls.Add(portableButton);
        Controls.Add(installButton);

        ApplyTheme();
        HandleCreated += (_, _) => TransferTheme.SettingsPalette.ApplyTitle(this);
        AcceptButton = installButton;
        CancelButton = cancelButton;
        ActiveControl = installButton;
        UpdatePreferencesPathText();
        installDirectoryTextBox.TextChanged += (_, _) => RefreshInstallChoices();
        RefreshInstallChoices();
        RefreshLanguage();
    }

    // System light/dark theme, high contrast first, from the same
    // palette Settings and the transfer window use. Only colors are
    // touched, never geometry, so the measured stack layout and its
    // 100/150/200% arithmetic cannot move when the theme flips.
    // Labels paint transparent so the canvas/card behind them shows
    // through instead of a caption-shaped patch.
    internal void ApplyTheme()
    {
        var palette = TransferTheme.SettingsPalette;
        currentTheme = palette;
        themeApplied = true;
        BackColor = palette.Canvas;
        ForeColor = palette.Text;
        palette.ApplyTitle(this);

        foreach (var label in new[]
        {
            languageLabel, descriptionLabel, locationLabel,
            preferencesHeadingLabel,
        })
        {
            label.BackColor = Color.Transparent;
            label.ForeColor = palette.Text;
        }

        foreach (var label in new[] { titleLabel, computerNameLabel, pairingStepsLabel })
        {
            label.BackColor = Color.Transparent;
            label.ForeColor = palette.Green;
        }

        foreach (var label in new[]
        {
            preferencesPathLabel, preferencesExplanationLabel, privacyLabel,
        })
        {
            label.BackColor = Color.Transparent;
            label.ForeColor = palette.Secondary;
        }

        // Canvas, not CardBack: a native GroupBox fills its whole
        // client area, including the strip above its border and the
        // square corners, so a card fill would strand a raised-color
        // block against the page (the homepage group boxes repaint
        // their card instead; this one keeps the native border).
        installOptionsGroup.BackColor = palette.Canvas;
        installOptionsGroup.ForeColor = palette.Text;
        palette.ApplyNativeTheme(installOptionsGroup);

        installDirectoryTextBox.BackColor = palette.ControlBack;
        installDirectoryTextBox.ForeColor = palette.Text;
        installDirectoryTextBox.BorderStyle = BorderStyle.FixedSingle;
        languageSelector.BackColor = palette.ControlBack;
        languageSelector.ForeColor = palette.Text;
        palette.ApplyNativeTheme(installDirectoryTextBox);
        palette.ApplyNativeTheme(languageSelector);
        UiTokens.ApplyRoundedCorners(installDirectoryTextBox, UiTokens.BoxRadius);
        UiTokens.ApplyRoundedCorners(languageSelector, UiTokens.BoxRadius);

        foreach (var checkBox in new[] { startWithWindowsCheckBox, createDesktopShortcutCheckBox })
        {
            checkBox.UseVisualStyleBackColor = false;
            checkBox.BackColor = Color.Transparent;
            checkBox.ForeColor = palette.Text;
            palette.ApplyNativeTheme(checkBox);
        }

        palette.StylePrimary(installButton);
        palette.Style(portableButton);
        palette.Style(browseButton);
        palette.Style(cancelButton);
        foreach (var button in new[] { installButton, portableButton, browseButton, cancelButton })
        {
            UiTokens.ApplyRoundedCorners(button, UiTokens.ButtonRadius);
        }

        Invalidate(invalidateChildren: true);
    }

    // Hot theme switch while the wizard is open (it can sit on screen
    // while the user reads it): shared filter plus palette comparison,
    // so unrelated setting changes never repaint.
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (!TransferTheme.IsThemeChangeMessage(m)
            || IsDisposed || Disposing || !themeApplied)
        {
            return;
        }

        if (TransferTheme.SettingsPalette != currentTheme)
        {
            ApplyTheme();
        }
    }

    // Pure clamp used on load and DPI changes: never larger than the
    // working area once window chrome is accounted for.
    internal static Size ClampClientSize(Size desired, Size workingArea, Size frame)
    {
        return new Size(
            Math.Max(1, Math.Min(desired.Width, workingArea.Width - frame.Width)),
            Math.Max(1, Math.Min(desired.Height, workingArea.Height - frame.Height)));
    }

    // Pure vertical stack: top of each block given the start, the gap
    // between blocks and each block's measured height. The wizard used
    // fixed designer tops, so at large text every wrapped label grew
    // into the next control; stacking measured heights cannot overlap
    // at any scale.
    internal static int[] StackTops(
        int start, IReadOnlyList<int> heights, IReadOnlyList<int> gapsAfter)
    {
        var tops = new int[heights.Count];
        int y = start;
        for (int i = 0; i < heights.Count; i++)
        {
            tops[i] = y;
            y += Math.Max(1, heights[i]) + Math.Max(0, gapsAfter[i]);
        }

        return tops;
    }

    // Whether Cancel / Run portable / Install still share one row at
    // the given content width (portableWidth 0 when that choice is
    // hidden); otherwise they wrap to a second row instead of
    // overlapping or running off the edge.
    internal static bool ButtonRowWraps(
        int contentWidth, int cancelWidth, int portableWidth, int installWidth, int gap)
    {
        int needed = cancelWidth + installWidth + gap
            + (portableWidth > 0 ? portableWidth + gap : 0);
        return needed > contentWidth;
    }

    private int Scaled(int logical)
    {
        int fontHeight = languageSelector?.Font.Height ?? 16;
        return Math.Max(
            LogicalToDeviceUnits(logical),
            (int)Math.Ceiling(logical * fontHeight / 16.0));
    }

    private static int WrappedHeight(Control control, int width) =>
        TextRenderer.MeasureText(
            control.Text, control.Font, new Size(Math.Max(1, width), int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPadding).Height;

    private static int SingleLineWidth(Control control) =>
        TextRenderer.MeasureText(
            control.Text, control.Font, Size.Empty,
            TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding).Width;

    // Layout coordinates below are unscrolled content coordinates.
    // Child bounds in a scrolled container are offset by the scroll
    // position, so laying out while the user had scrolled down (then
    // switched language, or DPI changed) shifted every control by
    // that offset - the stack drifted, overlapped the top, or left a
    // blank band. Layout always starts from the top; the caller
    // re-derives AutoScrollMinSize afterwards, so whether the
    // scrollbar appears is unchanged, only the scroll offset resets
    // (the language selector the user just used is at the top).
    internal static Point ScrollPositionForLayout(Point currentScrollPosition) =>
        Point.Empty;

    // Sequential layout of the whole wizard from measured text heights.
    // Returns the content height (including the bottom margin) so the
    // caller can size the dialog to it, clamped to the working area,
    // with AutoScroll as the fallback when it still does not fit.
    private int LayoutContent()
    {
        if (layingOutContent || titleLabel == null || ClientSize.Width <= 0)
        {
            return ClientSize.Height;
        }

        layingOutContent = true;
        SuspendLayout();
        try
        {
            if (AutoScrollPosition != ScrollPositionForLayout(AutoScrollPosition))
            {
                AutoScrollPosition = ScrollPositionForLayout(AutoScrollPosition);
            }

            int margin = Scaled(30);
            int contentWidth = Math.Max(Scaled(240), ClientSize.Width - (margin * 2));
            int x = margin;
            int y = Scaled(22);

            // Title + language row: share the row only while both fit.
            int titleWidth = SingleLineWidth(titleLabel);
            int titleHeight = Math.Max(titleLabel.Font.Height, WrappedHeight(titleLabel, contentWidth));
            int languageLabelWidth = SingleLineWidth(languageLabel);
            int selectorWidth = Math.Max(Scaled(100),
                Math.Max(
                    TextRenderer.MeasureText("简体中文", languageSelector.Font).Width,
                    TextRenderer.MeasureText("English", languageSelector.Font).Width)
                + Scaled(32));
            int selectorHeight = Math.Max(Scaled(25), languageSelector.Font.Height + Scaled(8));
            int languageWidth = languageLabelWidth + Scaled(8) + selectorWidth;
            titleLabel.AutoSize = false;
            if (titleWidth + Scaled(16) + languageWidth <= contentWidth)
            {
                titleLabel.SetBounds(x, y, Math.Min(titleWidth, contentWidth), titleHeight);
                languageLabel.AutoSize = false;
                languageLabel.SetBounds(
                    x + contentWidth - languageWidth,
                    y + Math.Max(0, (selectorHeight - languageLabel.Font.Height) / 2),
                    languageLabelWidth, languageLabel.Font.Height);
                languageSelector.SetBounds(
                    x + contentWidth - selectorWidth, y, selectorWidth, selectorHeight);
                y += Math.Max(titleHeight, selectorHeight) + Scaled(14);
            }
            else
            {
                titleLabel.SetBounds(x, y, contentWidth, titleHeight);
                y += titleHeight + Scaled(8);
                languageLabel.AutoSize = false;
                languageLabel.SetBounds(
                    x + contentWidth - languageWidth,
                    y + Math.Max(0, (selectorHeight - languageLabel.Font.Height) / 2),
                    languageLabelWidth, languageLabel.Font.Height);
                languageSelector.SetBounds(
                    x + contentWidth - selectorWidth, y, selectorWidth, selectorHeight);
                y += selectorHeight + Scaled(14);
            }

            void StackGroup(params (Label Label, int GapAfter)[] items)
            {
                var heights = new int[items.Length];
                var gaps = new int[items.Length];
                for (int i = 0; i < items.Length; i++)
                {
                    items[i].Label.AutoSize = false;
                    heights[i] = WrappedHeight(items[i].Label, contentWidth);
                    gaps[i] = Scaled(items[i].GapAfter);
                }

                int[] tops = StackTops(y, heights, gaps);
                for (int i = 0; i < items.Length; i++)
                {
                    items[i].Label.SetBounds(x, tops[i], contentWidth, heights[i]);
                }

                y = tops[^1] + heights[^1] + gaps[^1];
            }

            computerNameLabel.AutoEllipsis = true;
            StackGroup((descriptionLabel, 12), (computerNameLabel, 6), (pairingStepsLabel, 16));

            // Install options group, sized from its own stacked rows.
            int innerMargin = Scaled(16);
            int innerWidth = Math.Max(1, contentWidth - (innerMargin * 2));
            int innerY = Scaled(30);
            locationLabel.AutoSize = false;
            int locationHeight = WrappedHeight(locationLabel, innerWidth);
            locationLabel.SetBounds(innerMargin, innerY, innerWidth, locationHeight);
            innerY += locationHeight + Scaled(6);
            int browseWidth = Math.Max(Scaled(87),
                SingleLineWidth(browseButton) + Scaled(24));
            int rowHeight = Math.Max(Scaled(29), browseButton.Font.Height + Scaled(10));
            installDirectoryTextBox.SetBounds(
                innerMargin, innerY,
                Math.Max(Scaled(80), innerWidth - browseWidth - Scaled(8)),
                Math.Max(Scaled(25), installDirectoryTextBox.Font.Height + Scaled(8)));
            browseButton.SetBounds(
                innerMargin + innerWidth - browseWidth, innerY, browseWidth, rowHeight);
            innerY += rowHeight + Scaled(12);
            foreach (var checkBox in new[] { startWithWindowsCheckBox, createDesktopShortcutCheckBox })
            {
                checkBox.AutoSize = false;
                int height = WrappedHeight(checkBox, innerWidth - Scaled(20)) + Scaled(4);
                checkBox.SetBounds(innerMargin, innerY, innerWidth, height);
                innerY += height + Scaled(8);
            }

            int groupHeight = innerY + Scaled(8);
            installOptionsGroup.SetBounds(x, y, contentWidth, groupHeight);
            y += groupHeight + Scaled(18);

            StackGroup(
                (preferencesHeadingLabel, 6), (preferencesPathLabel, 6),
                (preferencesExplanationLabel, 12), (privacyLabel, 16));

            int buttonHeight = Math.Max(Scaled(36), installButton.Font.Height + Scaled(16));
            int ButtonWidth(Button button, int minimum) => Math.Max(
                Scaled(minimum), SingleLineWidth(button) + Scaled(32));
            int cancelWidth = ButtonWidth(cancelButton, 92);
            int portableWidth = portableButton.Visible ? ButtonWidth(portableButton, 150) : 0;
            int installWidth = ButtonWidth(installButton, 150);
            int gap = Scaled(12);
            if (!ButtonRowWraps(contentWidth, cancelWidth, portableWidth, installWidth, gap))
            {
                cancelButton.SetBounds(x, y, cancelWidth, buttonHeight);
                installButton.SetBounds(
                    x + contentWidth - installWidth, y, installWidth, buttonHeight);
                if (portableButton.Visible)
                {
                    portableButton.SetBounds(
                        x + contentWidth - installWidth - gap - portableWidth,
                        y, portableWidth, buttonHeight);
                }

                y += buttonHeight;
            }
            else
            {
                // Wrap: primary choices on the first row, Cancel below.
                installButton.SetBounds(
                    x + contentWidth - Math.Min(installWidth, contentWidth),
                    y, Math.Min(installWidth, contentWidth), buttonHeight);
                if (portableButton.Visible)
                {
                    int portableTop = installWidth + gap + portableWidth <= contentWidth
                        ? y
                        : y + buttonHeight + gap;
                    portableButton.SetBounds(
                        portableTop == y
                            ? x + contentWidth - installWidth - gap - portableWidth
                            : x + contentWidth - Math.Min(portableWidth, contentWidth),
                        portableTop, Math.Min(portableWidth, contentWidth), buttonHeight);
                    y = portableTop + buttonHeight + gap;
                }
                else
                {
                    y += buttonHeight + gap;
                }

                cancelButton.SetBounds(x, y, Math.Min(cancelWidth, contentWidth), buttonHeight);
                y += buttonHeight;
            }

            return y + Scaled(14);
        }
        finally
        {
            layingOutContent = false;
            // No forced layout pass: FitToContentAndWorkingArea sets
            // ClientSize/AutoScrollMinSize right after this returns,
            // and those drive the scrollbar/layout update. Forcing one
            // here could re-scroll before the new minimum size is in.
            ResumeLayout(performLayout: false);
        }
    }

    // Size to the measured content, clamped to the working area; when
    // the content is still taller (200% on a small screen) the dialog
    // scrolls instead of pushing the buttons off screen.
    private void FitToContentAndWorkingArea()
    {
        var screen = IsHandleCreated ? Screen.FromControl(this) : Screen.PrimaryScreen;
        if (screen == null)
        {
            LayoutContent();
            return;
        }

        var work = screen.WorkingArea;
        var frame = new Size(Width - ClientSize.Width, Height - ClientSize.Height);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int contentHeight = LayoutContent();
            var desired = new Size(ClientSize.Width, contentHeight);
            var clamped = ClampClientSize(desired, work.Size, frame);
            bool widthChanged = clamped.Width != ClientSize.Width;
            if (clamped != ClientSize)
            {
                ClientSize = clamped;
            }

            AutoScrollMinSize = contentHeight > ClientSize.Height
                ? new Size(0, contentHeight)
                : Size.Empty;
            if (!widthChanged)
            {
                break;
            }
        }

        if (WindowState == FormWindowState.Normal && IsHandleCreated)
        {
            Location = new Point(
                Math.Clamp(Left, work.Left, Math.Max(work.Left, work.Right - Width)),
                Math.Clamp(Top, work.Top, Math.Max(work.Top, work.Bottom - Height)));
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        FitToContentAndWorkingArea();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        FitToContentAndWorkingArea();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        // CenterScreen centers on the screen, not the working area.
        FitToContentAndWorkingArea();
    }

    private void RefreshLanguage()
    {
        computerNameLabel.Text = UiLanguage.Format("This computer: {0}", Environment.MachineName);
        installDirectoryTextBox.AccessibleName = UiLanguage.Text("Install location");
        UpdatePreferencesPathText();
        UiLanguage.Apply(this);
        // Translated captions wrap to different heights; restack.
        if (titleLabel != null)
        {
            FitToContentAndWorkingArea();
        }
    }

    private void RefreshInstallChoices()
    {
        try
        {
            var choices = PortableApplication.InstallChoices(InstallDirectory);
            startWithWindowsCheckBox.Checked = choices.Startup;
            createDesktopShortcutCheckBox.Checked = choices.Desktop;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException
            or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            // The user may still be entering a path. Installation validates it again.
        }
    }

    internal FirstLaunchChoice Choice { get; private set; }

    internal string InstallDirectory => installDirectoryTextBox.Text.Trim();

    internal bool StartWithWindows => startWithWindowsCheckBox.Checked;

    internal bool CreateDesktopShortcut => createDesktopShortcutCheckBox.Checked;

    private void UpdatePreferencesPathText()
    {
        preferencesPathLabel.Text = UiLanguage.Text(installingExistingPreferences
            ? "Current copy: beside this portable EXE.\r\nAfter installation: moved into the install folder shown above."
            : "Install for me: saved in the install folder shown above.\r\nRun portable here: saved beside this EXE in its current folder.");
    }

    private void BrowseButton_Click(object sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = UiLanguage.Text("Choose a writable folder for Mouse Without Borders"),
            ShowNewFolderButton = true,
            UseDescriptionForTitle = true,
        };

        var selectedPath = installDirectoryTextBox.Text.Trim();
        if (Directory.Exists(selectedPath))
        {
            dialog.SelectedPath = selectedPath;
        }

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            installDirectoryTextBox.Text = dialog.SelectedPath;
        }
    }

    private void PortableButton_Click(object sender, EventArgs e)
    {
        Choice = FirstLaunchChoice.Portable;
        DialogResult = DialogResult.OK;
        Close();
    }

    private void InstallButton_Click(object sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(InstallDirectory))
        {
            _ = MessageBox.Show(
                this,
                UiLanguage.Text("Choose an install folder first."),
                "Mouse Without Borders",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        Choice = FirstLaunchChoice.Install;
        DialogResult = DialogResult.OK;
        Close();
    }
}

#endif
