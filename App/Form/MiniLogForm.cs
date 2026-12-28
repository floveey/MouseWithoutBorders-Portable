// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using MouseWithoutBorders.Class;

namespace MouseWithoutBorders;

/// <summary>
/// Displays the small diagnostic report without changing the clipboard unless
/// the user explicitly asks to copy it.
/// </summary>
internal sealed class MiniLogForm : System.Windows.Forms.Form
{
    private static MiniLogForm activeForm;
    private readonly TextBox logTextBox;
    private readonly Label titleLabel;
    private readonly Label descriptionLabel;
    private readonly Button copyButton;
    private readonly Button exportButton;
    private readonly Font titleFont;
    private readonly Font logFont;
    private Action exportDiagnostics;
    private TransferTheme currentTheme;
    private bool themeApplied;

    internal static void ShowOrActivate(IWin32Window owner, string miniLog, Action exportDiagnostics = null)
    {
        if (activeForm is null || activeForm.IsDisposed)
        {
            activeForm = new MiniLogForm(miniLog, exportDiagnostics);
            activeForm.FormClosed += ActiveForm_FormClosed;
            activeForm.Show(owner);
            return;
        }

        activeForm.logTextBox.Text = miniLog ?? string.Empty;
        activeForm.exportDiagnostics = exportDiagnostics;
        activeForm.exportButton.Visible = exportDiagnostics != null;
        activeForm.RefreshLanguage();
        if (activeForm.WindowState == FormWindowState.Minimized)
        {
            activeForm.WindowState = FormWindowState.Normal;
        }

        activeForm.BringToFront();
        activeForm.Activate();
    }

    internal MiniLogForm(string miniLog, Action exportDiagnostics = null)
    {
        this.exportDiagnostics = exportDiagnostics;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(700, 561);
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = true;
        MinimizeBox = true;
        MinimumSize = new Size(500, 350);
        Opacity = 1D;
        Padding = new Padding(12);
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        Text = UiLanguage.Text("Mouse Without Borders — Diagnostic Log");

        StandaloneBranding.Apply(this);

        titleFont = new Font(SystemFonts.MessageBoxFont, FontStyle.Bold);
        titleLabel = new Label
        {
            AutoSize = true,
            Font = titleFont,
            Location = new Point(12, 12),
            Text = UiLanguage.Text("Diagnostic Log"),
        };

        descriptionLabel = new Label
        {
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            AutoSize = false,
            Location = new Point(12, 38),
            Size = new Size(676, 38),
            Text = UiLanguage.Text("Review before sharing: this report can include computer names, IP addresses, and local paths. The security key is redacted."),
        };

        logFont = new Font(FontFamily.GenericMonospace, 9F);
        logTextBox = new TextBox
        {
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            Font = logFont,
            Location = new Point(12, 82),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            ShortcutsEnabled = true,
            Size = new Size(676, 428),
            Text = miniLog ?? string.Empty,
            WordWrap = false,
        };

        copyButton = new Button
        {
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
            Location = new Point(608, 526),
            Size = new Size(80, 27),
            Text = UiLanguage.Text("Copy &all"),
        };
        copyButton.Click += CopyButton_Click;

        exportButton = new Button
        {
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
            Location = new Point(448, 526),
            Size = new Size(150, 27),
            Text = UiLanguage.Text("Export diagnostics…"),
            Visible = exportDiagnostics != null,
        };
        exportButton.Click += (_, _) => exportDiagnostics?.Invoke();

        Controls.Add(titleLabel);
        Controls.Add(descriptionLabel);
        Controls.Add(logTextBox);
        Controls.Add(copyButton);
        Controls.Add(exportButton);

        ApplyTheme();
        HandleCreated += (_, _) => TransferTheme.SettingsPalette.ApplyTitle(this);
        UiLanguage.Changed += OnLanguageChanged;
    }

    // System light/dark theme, high contrast first, from the shared
    // palette. Colors only, never geometry. The log box is read-only
    // (not disabled), so its BackColor/ForeColor are honored; the
    // native theme class darkens its scrollbars in dark mode.
    internal void ApplyTheme()
    {
        var palette = TransferTheme.SettingsPalette;
        currentTheme = palette;
        themeApplied = true;
        BackColor = palette.Canvas;
        ForeColor = palette.Text;
        palette.ApplyTitle(this);

        titleLabel.BackColor = Color.Transparent;
        titleLabel.ForeColor = palette.Green;
        descriptionLabel.BackColor = Color.Transparent;
        descriptionLabel.ForeColor = palette.Secondary;

        logTextBox.BackColor = palette.CardBack;
        logTextBox.ForeColor = palette.Text;
        logTextBox.BorderStyle = BorderStyle.FixedSingle;
        palette.ApplyNativeTheme(logTextBox);
        UiTokens.ApplyRoundedCorners(logTextBox, UiTokens.BoxRadius);

        palette.Style(copyButton);
        palette.Style(exportButton);
        UiTokens.ApplyRoundedCorners(copyButton, UiTokens.ButtonRadius);
        UiTokens.ApplyRoundedCorners(exportButton, UiTokens.ButtonRadius);

        Invalidate(invalidateChildren: true);
    }

    // Hot theme switch while the log is open: shared filter plus
    // palette comparison, so unrelated setting changes never repaint.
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

    private void OnLanguageChanged(object sender, EventArgs e)
    {
        if (!IsDisposed)
        {
            RefreshLanguage();
        }
    }

    // Captions are regenerated in the current language; they were created
    // already translated, so UiLanguage.Apply would remember the wrong
    // originals.
    private void RefreshLanguage()
    {
        Text = UiLanguage.Text("Mouse Without Borders — Diagnostic Log");
        titleLabel.Text = UiLanguage.Text("Diagnostic Log");
        descriptionLabel.Text = UiLanguage.Text("Review before sharing: this report can include computer names, IP addresses, and local paths. The security key is redacted.");
        copyButton.Text = UiLanguage.Text("Copy &all");
        exportButton.Text = UiLanguage.Text("Export diagnostics…");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            UiLanguage.Changed -= OnLanguageChanged;
        }

        base.Dispose(disposing);
        if (disposing)
        {
            titleFont.Dispose();
            logFont.Dispose();
        }
    }

    private void CopyButton_Click(object sender, EventArgs e)
    {
        try
        {
            Clipboard.SetText(logTextBox.Text);
        }
        catch (ExternalException ex)
        {
            _ = MessageBox.Show(
                this,
                UiLanguage.Text("The mini log could not be copied to the clipboard.\r\n\r\n") + ex.Message,
                UiLanguage.Text("Copy failed"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private static void ActiveForm_FormClosed(object sender, FormClosedEventArgs e)
    {
        activeForm = null;
    }
}
