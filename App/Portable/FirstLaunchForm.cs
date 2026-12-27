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
        // System colors keep the dialog readable in high contrast, where a
        // hard-coded white background would hide the light system text.
        BackColor = SystemColors.Window;
        ForeColor = SystemColors.WindowText;

        try
        {
            StandaloneBranding.Apply(this);
        }
        catch
        {
            // The dialog still works if Windows cannot read the executable icon.
        }

        var languageLabel = new Label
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

        var titleLabel = new Label
        {
            AutoSize = true,
            Font = OwnFont(new Font(SystemFonts.MessageBoxFont.FontFamily, 14F, FontStyle.Bold)),
            ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(34, 107, 62),
            Location = new Point(28, 22),
            Text = installingExistingPreferences ? "Install this portable copy" : "How would you like to run it?",
        };

        var descriptionLabel = new Label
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

        var pairingStepsLabel = new Label
        {
            AutoSize = true,
            Font = SystemFonts.MessageBoxFont,
            ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(34, 107, 62),
            Location = new Point(30, 134),
            MaximumSize = new Size(580, 0),
            Text = installingExistingPreferences
                ? "Your security key and computer layout move with the installed copy, so pairing keeps working."
                : "Pairing steps: 1) Finish this setup on the first PC and copy its security key from Settings. 2) Install or run Mouse Without Borders on every other PC and enter exactly the same key. 3) Arrange the computer tiles to match your desk, then click Apply on every PC.",
        };

        var installOptionsGroup = new GroupBox
        {
            Font = OwnFont(new Font(SystemFonts.MessageBoxFont, FontStyle.Bold)),
            Location = new Point(30, 204),
            Size = new Size(580, 166),
            Text = "Install options (used only with Install for me)",
        };

        var locationLabel = new Label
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

        var browseButton = new Button
        {
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(477, 52),
            Size = new Size(87, 29),
            Text = "Browse…",
            UseVisualStyleBackColor = true,
        };
        browseButton.Click += BrowseButton_Click;

        startWithWindowsCheckBox = new CheckBox
        {
            AutoSize = true,
            Checked = false,
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(16, 92),
            Text = "Start Mouse Without Borders when I sign in to Windows",
            UseVisualStyleBackColor = true,
        };

        createDesktopShortcutCheckBox = new CheckBox
        {
            AutoSize = true,
            Checked = true,
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(16, 121),
            Text = "Create a desktop shortcut",
            UseVisualStyleBackColor = true,
        };

        var preferencesHeadingLabel = new Label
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
            ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(45, 45, 45),
            Location = new Point(33, 415),
            Size = new Size(575, 48),
        };

        var preferencesExplanationLabel = new Label
        {
            AutoSize = true,
            Font = SystemFonts.MessageBoxFont,
            ForeColor = SystemInformation.HighContrast ? SystemColors.GrayText : Color.DimGray,
            Location = new Point(33, 470),
            MaximumSize = new Size(575, 0),
            Text = installingExistingPreferences
                ? "The current JSON preferences will be moved after MWB closes, so the installed copy keeps your security key, computer layout, and options."
                : "This JSON file stores your shared security key, computer layout, and options. Keep it private. Deleting it resets first-run setup.",
        };

        var privacyLabel = new Label
        {
            AutoSize = true,
            ForeColor = SystemInformation.HighContrast ? SystemColors.GrayText : Color.DimGray,
            Font = SystemFonts.MessageBoxFont,
            Location = new Point(33, 539),
            MaximumSize = new Size(575, 0),
            Text = "No service is installed by default. An optional system service for the sign-in, lock and UAC screens can be enabled later in Settings > Installation.",
        };

        var installButton = new Button
        {
            BackColor = SystemInformation.HighContrast ? SystemColors.Highlight : Color.FromArgb(34, 139, 72),
            FlatStyle = FlatStyle.Flat,
            Font = OwnFont(new Font(SystemFonts.MessageBoxFont, FontStyle.Bold)),
            ForeColor = SystemInformation.HighContrast ? SystemColors.HighlightText : Color.White,
            Location = new Point(435, 589),
            Size = new Size(175, 36),
            Text = "Install for me",
            UseVisualStyleBackColor = false,
        };
        installButton.FlatAppearance.BorderSize = SystemInformation.HighContrast ? 1 : 0;
        installButton.FlatAppearance.BorderColor = SystemColors.WindowText;
        installButton.Click += InstallButton_Click;

        var portableButton = new Button
        {
            Location = new Point(245, 589),
            Size = new Size(180, 36),
            Text = "Run portable here",
            UseVisualStyleBackColor = true,
            Visible = !installingExistingPreferences,
        };
        portableButton.Click += PortableButton_Click;

        var cancelButton = new Button
        {
            DialogResult = DialogResult.Cancel,
            Location = new Point(30, 589),
            Size = new Size(92, 36),
            Text = "Cancel",
            UseVisualStyleBackColor = true,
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

        AcceptButton = installButton;
        CancelButton = cancelButton;
        ActiveControl = installButton;
        UpdatePreferencesPathText();
        installDirectoryTextBox.TextChanged += (_, _) => RefreshInstallChoices();
        RefreshInstallChoices();
        RefreshLanguage();
    }

    // Pure clamp used on load and DPI changes: never larger than the
    // working area once window chrome is accounted for.
    internal static Size ClampClientSize(Size desired, Size workingArea, Size frame)
    {
        return new Size(
            Math.Max(1, Math.Min(desired.Width, workingArea.Width - frame.Width)),
            Math.Max(1, Math.Min(desired.Height, workingArea.Height - frame.Height)));
    }

    private void ClampToWorkingArea()
    {
        var screen = IsHandleCreated ? Screen.FromControl(this) : Screen.PrimaryScreen;
        if (screen == null)
        {
            return;
        }

        var work = screen.WorkingArea;
        var frame = new Size(Width - ClientSize.Width, Height - ClientSize.Height);
        ClientSize = ClampClientSize(ClientSize, work.Size, frame);
        if (WindowState == FormWindowState.Normal)
        {
            Location = new Point(
                Math.Clamp(Left, work.Left, Math.Max(work.Left, work.Right - Width)),
                Math.Clamp(Top, work.Top, Math.Max(work.Top, work.Bottom - Height)));
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        ClampToWorkingArea();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ClampToWorkingArea();
    }

    private void RefreshLanguage()
    {
        computerNameLabel.Text = UiLanguage.Format("This computer: {0}", Environment.MachineName);
        installDirectoryTextBox.AccessibleName = UiLanguage.Text("Install location");
        UpdatePreferencesPathText();
        UiLanguage.Apply(this);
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
