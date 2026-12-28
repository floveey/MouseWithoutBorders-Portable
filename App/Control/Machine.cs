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

namespace MouseWithoutBorders
{
    internal partial class Machine : UserControl
    {
        // private int ip;
        // private Point mouseDownPos;
        private SocketStatus statusClient;

        private SocketStatus statusServer;
        private bool localhost;

        // Flat-tile status kind. The standalone partial paints the tile
        // from this kind plus TransferTheme.SettingsPalette, so the tile
        // follows the system theme (dark palette, high contrast first)
        // instead of hard-coding light colors. Shape and border weight
        // differ per kind as well as color, so states stay separable
        // without color vision; the status text line is always kept.
        internal enum TileStatusKind
        {
            Local,
            NotConfigured,
            Connected,
            Connecting,
            Error,
            Waiting,
        }

        private TileStatusKind tileStatus = TileStatusKind.NotConfigured;

        // Implemented by the standalone partial (flat artwork); a no-op
        // in a non-portable build, where the legacy bitmap stays.
        partial void InitializeFlatTile();
        partial void OnTilePresentationChanged();
        partial void PaintFlatArtwork(Graphics graphics, Rectangle bounds);

        // Implemented by the standalone partial: recolors the name
        // editor for its editable/read-only state. A no-op in a
        // non-portable build, where Enabled carries the state.
        partial void ApplyNameEditorPalette();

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
            // Long status lines ellipsize inside the tile instead of
            // spilling over neighbours at large text sizes; the full
            // text stays in the accessible name. The name editor is a
            // native text box, so a long machine name scrolls there and
            // ellipsizes only in the painted drag preview.
            labelStatusClient.AutoEllipsis = labelStatusServer.AutoEllipsis = true;
            labelStatusClient.UseMnemonic = labelStatusServer.UseMnemonic = false;
            InitializeFlatTile();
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
#if !PORTABLE_SINGLE_FILE
                pictureBoxLogo.Image = value ? MouseWithoutBorders.Properties.Images.MachineEnabled
                    : (System.Drawing.Image)MouseWithoutBorders.Properties.Images.MachineDisabled;
#endif
                UpdateStatusPresentation();
                OnEnabledChanged(EventArgs.Empty); // Borrow this event since we do not use it for any other purpose:) (we can create one but l...:))
            }
        }

        // Whether the machine name can be edited right now. In the
        // portable build this is ReadOnly, not Enabled: a disabled
        // TextBox ignores BackColor/ForeColor and paints the system
        // light-gray face, which stranded a bright patch on every
        // dark-mode tile that could not be edited (local machine,
        // connected peer). A read-only box honors the palette, so
        // ApplyNameEditorPalette paints the muted disabled colors
        // itself; TabStop follows so keyboard focus skips it exactly
        // as it skipped the disabled box. The text stays selectable
        // and copyable, which the disabled box never allowed.
        internal bool IsEditable =>
#if PORTABLE_SINGLE_FILE
            textBoxName.Enabled && !textBoxName.ReadOnly;
#else
            textBoxName.Enabled;
#endif

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        internal bool Editable
        {
            set
            {
#if PORTABLE_SINGLE_FILE
                textBoxName.ReadOnly = !value;
                textBoxName.TabStop = value;
                textBoxName.Enabled = true;
                ApplyNameEditorPalette();
#else
                textBoxName.Enabled = value;
#endif
            }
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

        // Status colors come from the settings palette, which follows
        // the system theme: every kind meets 4.5:1 on the card surface
        // and on the page canvas in both the light and dark palettes
        // (light worst case Green on Surface 5.09:1; dark worst case
        // Error on Surface 7.22:1). In high contrast the palette maps
        // every status color to SystemColors.WindowText on Window, and
        // the kinds stay separable by dot shape, border weight/dash and
        // the status text itself.
        private Color StatusColorFor(TileStatusKind kind) =>
            StatusColorFor(kind, TransferTheme.SettingsPalette);

        // Static and palette-taking so tests can pin every kind to its
        // palette color in both themes (and to WindowText in high
        // contrast) without constructing a tile or flipping the
        // system theme.
        internal static Color StatusColorFor(TileStatusKind kind, TransferTheme palette) =>
            kind switch
            {
                TileStatusKind.Local or TileStatusKind.Connected => palette.Green,
                TileStatusKind.Connecting => palette.Blue,
                TileStatusKind.Error => palette.Error,
                _ => palette.Secondary,
            };

        private void SetStatusPresentation(string firstLine, string secondLine, TileStatusKind kind)
        {
            tileStatus = kind;
            string status = Class.UiLanguage.Text(firstLine);
            labelStatusClient.Text = status;
            labelStatusServer.Text = Class.UiLanguage.Text(secondLine);
            Color color = StatusColorFor(kind);
            labelStatusClient.ForeColor = color;
            labelStatusServer.ForeColor = color;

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
            OnTilePresentationChanged();
        }

        private void UpdateStatusPresentation()
        {
            if (localhost)
            {
                SetStatusPresentation("● This computer", string.Empty, TileStatusKind.Local);
                return;
            }

            if (!MachineEnabled || string.IsNullOrWhiteSpace(MachineName))
            {
                SetStatusPresentation("● Not configured", string.Empty, TileStatusKind.NotConfigured);
                return;
            }

            if (statusClient == SocketStatus.InvalidKey || statusServer == SocketStatus.InvalidKey)
            {
                SetStatusPresentation("● Key mismatch", string.Empty, TileStatusKind.Error);
                return;
            }

            if (statusClient == SocketStatus.Connected || statusServer == SocketStatus.Connected)
            {
                SetStatusPresentation("● Connected", string.Empty, TileStatusKind.Connected);
                return;
            }

            if (statusClient is SocketStatus.Resolving or SocketStatus.Connecting or SocketStatus.Handshaking ||
                statusServer is SocketStatus.Resolving or SocketStatus.Connecting or SocketStatus.Handshaking)
            {
                SetStatusPresentation("● Connecting…", string.Empty, TileStatusKind.Connecting);
                return;
            }

            if (statusClient == SocketStatus.Timeout || statusServer == SocketStatus.Timeout)
            {
                SetStatusPresentation("● Timed out", string.Empty, TileStatusKind.Error);
                return;
            }

            if (statusClient is SocketStatus.Error or SocketStatus.SendError ||
                statusServer is SocketStatus.Error or SocketStatus.SendError)
            {
                SetStatusPresentation("● Connection error", string.Empty, TileStatusKind.Error);
                return;
            }

            if (statusClient == SocketStatus.ForceClosed || statusServer == SocketStatus.ForceClosed)
            {
                SetStatusPresentation("● Disconnected", string.Empty, TileStatusKind.Waiting);
                return;
            }

            // One phrase, not two fragments: fragment translation produced
            // "等待 连接" and never matched the combined-status shortening.
            SetStatusPresentation("● Waiting…", string.Empty, TileStatusKind.Waiting);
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
            // Portable builds paint the flat tile card here (and into
            // the cached Artwork bitmap the matrix surface and drag
            // preview draw); other builds keep the legacy bitmap.
            PaintFlatArtwork(e.Graphics, pictureBoxLogo.ClientRectangle);
        }
    }
}
