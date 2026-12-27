// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

// <summary>
//     User control, used in the Matrix form.
// </summary>
// <history>
//     2008 created by Truong Do (ductdo).
//     2009-... modified by Truong Do (TruongDo).
//     2023- Included in PowerToys.
// </history>
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Properties;

namespace MouseWithoutBorders
{
    internal partial class Machine : UserControl
    {
        // private int ip;
        // private Point mouseDownPos;
        private SocketStatus statusClient;

        private SocketStatus statusServer;
        private bool localhost;

        internal Machine()
        {
            InitializeComponent();
            textBoxName.TextChanged += (_, _) => UpdateStatusPresentation();
            // Keyboard feedback in the name editor: Enter confirms and
            // moves to the enable checkbox, Escape restores the name as
            // it was when the editor gained focus.
            string nameOnFocus = null;
            textBoxName.GotFocus += (_, _) => nameOnFocus = textBoxName.Text;
            textBoxName.KeyDown += (_, args) =>
            {
                if (args.KeyCode == Keys.Enter)
                {
                    args.Handled = args.SuppressKeyPress = true;
                    nameOnFocus = textBoxName.Text;
                    _ = checkBoxEnabled.Focus();
                }
                else if (args.KeyCode == Keys.Escape && nameOnFocus != null)
                {
                    args.Handled = args.SuppressKeyPress = true;
                    textBoxName.Text = nameOnFocus;
                    textBoxName.SelectAll();
                }
            };
            textBoxName.AccessibleDescription = Class.UiLanguage.Text("Enter the Windows name of this computer. Press Enter to confirm, Escape to undo typing.");
            Visible = false;
            MachineEnabled = false;
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal string MachineName
        {
            get => textBoxName.Text;
            set => textBoxName.Text = value;
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal bool MachineEnabled
        {
            get => checkBoxEnabled.Checked;
            set
            {
                checkBoxEnabled.Checked = value;
                Editable = value;
                pictureBoxLogo.Image = value ? Images.MachineEnabled : (System.Drawing.Image)Images.MachineDisabled;
                UpdateStatusPresentation();
                OnEnabledChanged(EventArgs.Empty); // Borrow this event since we do not use it for any other purpose:) (we can create one but l...:))
            }
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        internal bool Editable
        {
            set => textBoxName.Enabled = value;

            // get { return textBoxName.Enabled;  }
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        internal bool CheckAble
        {
            set
            {
                if (!value)
                {
                    checkBoxEnabled.Checked = true;
                    Editable = false;
                }

                checkBoxEnabled.Enabled = value;
            }
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        internal bool LocalHost
        {
            get => localhost;
            set
            {
                localhost = value;
                if (localhost)
                {
                    CheckAble = false;
                }
                else
                {
                    CheckAble = true;
                }

                UpdateStatusPresentation();
            }
        }

        internal void FocusNameEditor()
        {
            _ = textBoxName.Focus();
            textBoxName.SelectAll();
        }

        private void PictureBoxLogo_MouseDown(object sender, MouseEventArgs e)
        {
            // mouseDownPos = e.Location;
            OnMouseDown(e);
        }

        /*
        internal Point MouseDownPos
        {
            get { return mouseDownPos; }
        }
        */

        private void CheckBoxEnabled_CheckedChanged(object sender, EventArgs e)
        {
            MachineEnabled = checkBoxEnabled.Checked;
        }

        internal void RefreshLanguage()
        {
            // Status lines are generated from the current socket state, so they are
            // rebuilt (and retranslated) rather than remembered as originals.
            UpdateStatusPresentation();
            UiLanguage.Apply(checkBoxEnabled);
            toolTipHelp.SetToolTip(pictureBoxLogo,
                Class.UiLanguage.Text("Drag to match machine physical layout. Check the checkbox to enter machine name."));
            // Accessible names include the machine and its status; they
            // are rebuilt with the status presentation below.
            textBoxName.AccessibleDescription = Class.UiLanguage.Text("Enter the Windows name of this computer. Press Enter to confirm, Escape to undo typing.");
            Invalidate(invalidateChildren: true);
        }

        // Status colors meet 4.5:1 on the light tile background (the
        // previous green, 34/139/72, was about 4.0:1). In high contrast
        // the system text color wins over every hard-coded color.
        private static Color StatusColor(Color normal) =>
            SystemInformation.HighContrast ? SystemColors.WindowText : normal;

        private void SetStatusPresentation(string firstLine, string secondLine, Color color)
        {
            string status = Class.UiLanguage.Text(firstLine);
            labelStatusClient.Text = status;
            labelStatusServer.Text = Class.UiLanguage.Text(secondLine);
            labelStatusClient.ForeColor = StatusColor(color);
            labelStatusServer.ForeColor = StatusColor(color);

            // Screen readers get the machine and its state, not just a
            // generic "Computer name" shared by all four tiles. The
            // status dot is visual only, so it is not read out.
            string spokenStatus = status.StartsWith("● ", StringComparison.Ordinal) ? status[2..] : status;
            string name = MachineName.Trim();
            AccessibleName = Class.UiLanguage.Format("{0}: {1}",
                name.Length == 0 ? Class.UiLanguage.Text("Empty computer slot") : name, spokenStatus);
            AccessibleDescription = spokenStatus;
            labelStatusClient.AccessibleName = spokenStatus;
            textBoxName.AccessibleName = Class.UiLanguage.Format("Computer name ({0})", spokenStatus);
            checkBoxEnabled.AccessibleName = name.Length == 0
                ? Class.UiLanguage.Text("Enable computer")
                : Class.UiLanguage.Format("Enable {0}", name);
        }

        private void UpdateStatusPresentation()
        {
            if (localhost)
            {
                SetStatusPresentation("● This computer", string.Empty, Color.FromArgb(34, 107, 62));
                return;
            }

            if (!MachineEnabled || string.IsNullOrWhiteSpace(MachineName))
            {
                SetStatusPresentation("● Not configured", string.Empty, Color.DimGray);
                return;
            }

            if (statusClient == SocketStatus.InvalidKey || statusServer == SocketStatus.InvalidKey)
            {
                SetStatusPresentation("● Key mismatch", string.Empty, Color.Firebrick);
                return;
            }

            if (statusClient == SocketStatus.Connected || statusServer == SocketStatus.Connected)
            {
                SetStatusPresentation("● Connected", string.Empty, Color.FromArgb(34, 107, 62));
                return;
            }

            if (statusClient is SocketStatus.Resolving or SocketStatus.Connecting or SocketStatus.Handshaking ||
                statusServer is SocketStatus.Resolving or SocketStatus.Connecting or SocketStatus.Handshaking)
            {
                SetStatusPresentation("● Connecting…", string.Empty, Color.FromArgb(0, 102, 180));
                return;
            }

            if (statusClient == SocketStatus.Timeout || statusServer == SocketStatus.Timeout)
            {
                SetStatusPresentation("● Timed out", string.Empty, Color.Firebrick);
                return;
            }

            if (statusClient is SocketStatus.Error or SocketStatus.SendError ||
                statusServer is SocketStatus.Error or SocketStatus.SendError)
            {
                SetStatusPresentation("● Connection error", string.Empty, Color.Firebrick);
                return;
            }

            if (statusClient == SocketStatus.ForceClosed || statusServer == SocketStatus.ForceClosed)
            {
                SetStatusPresentation("● Disconnected", string.Empty, Color.DimGray);
                return;
            }

            // One phrase, not two fragments: fragment translation produced
            // "等待 连接" and never matched the combined-status shortening.
            SetStatusPresentation("● Waiting…", string.Empty, Color.DimGray);
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal SocketStatus StatusClient
        {
            get => statusClient;

            set
            {
                statusClient = value;
                if (statusClient is SocketStatus.Connected or
                    SocketStatus.Handshaking)
                {
                    Editable = false;
                }

                UpdateStatusPresentation();
            }
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        internal SocketStatus StatusServer
        {
            get => statusServer;

            set
            {
                statusServer = value;
                if (statusServer is SocketStatus.Connected or
                    SocketStatus.Handshaking)
                {
                    Editable = false;
                }

                UpdateStatusPresentation();
            }
        }

        private void PictureBoxLogo_Paint(object sender, PaintEventArgs e)
        {
            // e.Graphics.DrawString("(Draggable)", this.Font, Brushes.WhiteSmoke, 20, 15);
        }
    }
}
