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
    private Action exportDiagnostics;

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

        var titleLabel = new Label
        {
            AutoSize = true,
            Font = new Font(SystemFonts.MessageBoxFont, FontStyle.Bold),
            Location = new Point(12, 12),
            Text = UiLanguage.Text("Diagnostic Log"),
        };

        var descriptionLabel = new Label
        {
            AutoSize = false,
            Location = new Point(12, 38),
            Size = new Size(676, 38),
            Text = UiLanguage.Text("Review before sharing: this report can include computer names, IP addresses, and local paths. The security key is redacted."),
        };

        logTextBox = new TextBox
        {
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            Font = new Font(FontFamily.GenericMonospace, 9F),
            Location = new Point(12, 82),
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            ShortcutsEnabled = true,
            Size = new Size(676, 428),
            Text = miniLog ?? string.Empty,
            WordWrap = false,
        };

        var copyButton = new Button
        {
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
            Location = new Point(608, 526),
            Size = new Size(80, 27),
            Text = UiLanguage.Text("Copy &all"),
            UseVisualStyleBackColor = true,
        };
        copyButton.Click += CopyButton_Click;

        var exportButton = new Button
        {
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
            Location = new Point(448, 526),
            Size = new Size(150, 27),
            Text = UiLanguage.Text("Export diagnostics…"),
            UseVisualStyleBackColor = true,
        };
        exportButton.Click += (_, _) => exportDiagnostics?.Invoke();

        Controls.Add(titleLabel);
        Controls.Add(descriptionLabel);
        Controls.Add(logTextBox);
        Controls.Add(copyButton);
        Controls.Add(exportButton);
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
