// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if PORTABLE_SINGLE_FILE

using System;
using System.Drawing;
using System.Diagnostics;
using System.Threading;
using System.Windows.Forms;
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders;

internal partial class FrmAbout
{
    private void ApplyPortableAboutContent()
    {
        Opacity = 1D;
        Text = UiLanguage.Text("About Mouse Without Borders — Portable");
        labelProductName.Text = $"Mouse Without Borders — Portable {Application.ProductVersion}";
        labelCompanyName.Text = UiLanguage.Text("Original creator: Truong Do (Đỗ Đức Trường)");
        groupBoxContributors.Text = UiLanguage.Text(" Portable edition and project credits ");

        StandaloneBranding.Apply(this);
        logoPictureBox.Image = StandaloneBranding.CreateProductIconBitmap(new Size(128, 128));
        logoPictureBox.SizeMode = System.Windows.Forms.PictureBoxSizeMode.Zoom;

        var check = new Button { Text = UiLanguage.Text("Check for updates"), Location = new Point(9, 532), Size = new Size(140, 27), Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
        var result = new LinkLabel { Location = new Point(155, 537), Size = new Size(242, 24), Anchor = AnchorStyles.Bottom | AnchorStyles.Left, AutoEllipsis = true };
        BindUpdateCheck(this, check, result);
        Controls.Add(check); Controls.Add(result);

        var originalCredits = textBoxContributors.Text.TrimStart();
        // Each paragraph is translated as a whole; contributor names in
        // originalCredits stay as written.
        textBoxContributors.Text =
            UiLanguage.Text("ABOUT THIS PORTABLE EDITION\r\n\r\n") +
            UiLanguage.Text("This is an unofficial Windows-focused edition of Mouse Without Borders. It keeps the familiar MWB connection, input, clipboard, file-transfer, and machine-layout engine while packaging it as one self-contained EXE with its preferences beside it. PowerToys is not required.\r\n\r\n") +
            UiLanguage.Text("WHAT THIS EDITION CHANGES\r\n\r\n") +
            UiLanguage.Text("- Runs portably or installs a personal copy without a separate installer.\r\n") +
            UiLanguage.Text("- Stores MouseWithoutBorders.prefs.json beside the active EXE.\r\n") +
            UiLanguage.Text("- Removes PowerToys runtime dependencies and telemetry from this build.\r\n") +
            UiLanguage.Text("- Uses rounded pine and lime arrows for the app and a separate tray icon for connection status.\r\n") +
            UiLanguage.Text("- Avoids recurring key-expiration prompts and keeps local logs bounded.\r\n\r\n") +
            UiLanguage.Text("PROJECT ORIGINS AND CONTINUING WORK\r\n\r\n") +
            UiLanguage.Text("Mouse Without Borders was created by Truong Do and developed with help from the Microsoft Garage community. It was later incorporated into Microsoft PowerToys, where Microsoft engineers and open-source contributors continued maintaining and improving it.\r\n\r\n") +
            PortableForkCredit() +
            originalCredits;
    }

    // One attribution everywhere (About window, Settings > About,
    // README): floveey maintains this edition, building on the
    // portable fork by aeae1.
    internal static string PortableForkCredit() =>
        UiLanguage.Text("This portable fork is maintained by floveey, building on the portable fork by aeae1, and developed through user-directed, ChatGPT-assisted work. It builds on\u2014and does not replace\u2014the work of the original developers and later contributors listed below.\r\n\r\n");

    internal static void BindUpdateCheck(System.Windows.Forms.Form owner, Button check, LinkLabel result)
    {
        // No network activity until the button is clicked.
        string releaseUrl = ManualUpdates.Releases;
        var cancelCheck = new CancellationTokenSource();
        owner.FormClosed += (_, _) => { cancelCheck.Cancel(); cancelCheck.Dispose(); };
        result.LinkClicked += (_, _) => Process.Start(new ProcessStartInfo(releaseUrl) { UseShellExecute = true });
        check.Click += async (_, _) =>
        {
            check.Enabled = false; result.Text = UiLanguage.Text("Checking GitHub…"); result.Links.Clear();
            try
            {
                string tag = await ManualUpdates.Check(Application.ProductVersion, cancelCheck.Token);
                if (owner.IsDisposed) return;
                result.Text = tag == null ? UiLanguage.Text("You're up to date") : UiLanguage.Format("{0} available on GitHub", tag.Replace("mwb-v", ""));
                releaseUrl = tag == null ? ManualUpdates.Releases : ManualUpdates.Releases + "/tag/" + Uri.EscapeDataString(tag);
                if (tag != null) result.Links.Add(0, result.Text.Length);
            }
            catch (OperationCanceledException) { if (!owner.IsDisposed) { result.Text = UiLanguage.Text("Check timed out. Open GitHub"); result.Links.Add(0, result.Text.Length); } }
            catch (Exception error) { Logger.Log("Update check: " + error.Message); if (!owner.IsDisposed) { result.Text = UiLanguage.Text("Couldn't check for updates. Open GitHub"); result.Links.Add(0, result.Text.Length); } }
            finally { if (!owner.IsDisposed) check.Enabled = true; }
        };
    }
}

#endif
