// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.
#if PORTABLE_SINGLE_FILE
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Forms.VisualStyles;
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders;

internal partial class FrmMatrix
{
    private MatrixSurface matrixSurface;

    private string RefreshMatrixConnections()
    {
        var client = new SocketStatus[machines.Length];
        var server = new SocketStatus[machines.Length];
        Array.Fill(client, SocketStatus.NA); Array.Fill(server, SocketStatus.NA);
        string mismatched = string.Empty;
        var sockets = Common.Sk;
        if (sockets != null)
        {
            lock (sockets.TcpSocketsLock)
            {
                if (sockets.TcpSockets != null)
                foreach (var socket in sockets.TcpSockets)
                {
                    if (socket.Status == SocketStatus.InvalidKey) mismatched += $"[{socket.MachineName}]";
                    for (int i = 0; i < machines.Length; i++)
                    {
                        if (!machines[i].MachineEnabled || !machines[i].MachineName.Equals(socket.MachineName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (socket.IsClient) { if (socket.Status > client[i]) client[i] = socket.Status; }
                        else if (socket.Status > server[i]) server[i] = socket.Status;
                    }
                }
            }
        }
        bool changed = false;
        for (int i = 0; i < machines.Length; i++)
        {
            changed |= machines[i].StatusClient != client[i] || machines[i].StatusServer != server[i];
            machines[i].SetConnectionStatus(client[i], server[i]);
        }
        if (changed) matrixSurface?.Invalidate();
        return mismatched;
    }

    // The surface owns painting and pointer capture. Native name editors and
    // checkboxes remain children for keyboard navigation and accessibility.
    internal sealed class MatrixSurface : Control
    {
        private readonly FrmMatrix owner;
        private Machine[] order;
        private Rectangle[] slots = Array.Empty<Rectangle>();
        private Machine held;
        private Point start, offset, pointer;
        private bool dragging, finishing;
        private bool toolTipWasActive;
        private int focusedSlot;
        internal bool IsDragging => dragging;
        internal Rectangle[] Slots => (Rectangle[])slots.Clone();
        internal Machine[] Order => (Machine[])order.Clone();

        internal MatrixSurface(FrmMatrix owner)
        {
            this.owner = owner;
            order = (Machine[])owner.machines.Clone();
            Name = "computerMatrixSurface";
            AccessibleName = UiLanguage.Text("Computer layout");
            AccessibleDescription = UiLanguage.Text("Drag tiles to arrange computers. Use arrow keys to select a tile and Control plus arrow keys to move it. Escape cancels a drag.");
            TabStop = true;
            // The legacy GroupBox is transparent. Resolve the actual background
            // instead of making the buffered surface repaint its ancestors.
            Control background = owner.groupBoxMachineMatrix;
            while (background.BackColor.A != 255 && background.Parent != null) background = background.Parent;
            BackColor = background.BackColor.A == 255 ? background.BackColor : TransferTheme.SettingsPalette.Canvas;
            Font = owner.groupBoxMachineMatrix.Font;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            foreach (var machine in order)
            {
                machine.NameEditor.Dock = DockStyle.None;
                Controls.Add(machine.NameEditor);
                Controls.Add(machine.EnabledBox);
                // Do not overwrite the editors' accessible names with
                // generic ones here: Machine already names them with
                // the machine and its status ("Computer name (…)",
                // "Enable <name>"), and RefreshLanguage rebuilds those
                // specific names after a language switch. Overwriting
                // in this constructor made the specific names depend
                // on RefreshLanguage running after surface creation.
                machine.NameEditor.TextChanged += (_, _) => Invalidate();
                machine.EnabledBox.CheckedChanged += (_, _) => Invalidate();
            }
            owner.Deactivate += OwnerDeactivate;
            owner.toolTip.SetToolTip(this, AccessibleDescription);
        }

        private void OwnerDeactivate(object sender, EventArgs e) => FinishDrag(false);

        // Accessible names, the hover tooltip and the painted status lines
        // are generated text, so regenerate them in the new language. While
        // dragging, the tooltip stays suppressed; FinishDrag restores it
        // from the already-updated AccessibleDescription.
        internal void RefreshLanguage()
        {
            AccessibleName = UiLanguage.Text("Computer layout");
            AccessibleDescription = UiLanguage.Text("Drag tiles to arrange computers. Use arrow keys to select a tile and Control plus arrow keys to move it. Escape cancels a drag.");
            foreach (var machine in order)
            {
                machine.RefreshLanguage();
            }

            if (!dragging)
            {
                owner.toolTip.SetToolTip(this, AccessibleDescription);
            }

            Invalidate();
        }

        // Theme refresh for the surface and the native editors inside
        // it. The settings theme walk stops at MatrixSurface (the
        // tiles paint themselves), so without this the name editors
        // and checkboxes would keep the previous theme's native
        // uxtheme class and colors after a system theme switch. The
        // painted tiles read SettingsPalette fresh on every paint;
        // this only recolors the native children and repaints.
        internal void RefreshTheme(TransferTheme palette)
        {
            BackColor = palette.Canvas;
            ForeColor = palette.Text;
            foreach (var machine in order)
            {
                machine.RefreshTileTheme(palette);
            }

            Invalidate(true);
        }

        internal void Arrange(Rectangle bounds)
        {
            FinishDrag(false);
            Bounds = bounds;
            order = (Machine[])owner.machines.Clone();
            slots = order.Select(m => new Rectangle(m.Left - Left, m.Top - Top, m.Width, m.Height)).ToArray();
            PlaceEditors();
            Invalidate();
        }

        private Rectangle NameBounds(Rectangle tile, Machine machine) => new(tile.Left,
            tile.Bottom - Font.Height - machine.NameEditor.PreferredHeight - 4,
            tile.Width, machine.NameEditor.PreferredHeight);
        private Rectangle CheckBounds(Rectangle tile, Machine machine)
        {
            var name = NameBounds(tile, machine);
            // The checkbox is AutoSize with no text: its current Size is
            // whatever the last layout pass left behind (design-time size
            // before the first layout at a scaled font, the preferred size
            // after). Deriving the location from that stale size lets the
            // native checkbox grow rightward/downward past the tile edge
            // at 150% text scaling when layout catches up, and the part
            // outside the tile can survive as stale pixels when the editors
            // hide for a drag. Always use the preferred size,
            // which is what layout will give it anyway.
            var size = machine.EnabledBox.PreferredSize;
            if (size.Width <= 0) size.Width = machine.EnabledBox.Width;
            if (size.Height <= 0) size.Height = machine.EnabledBox.Height;
            return new Rectangle(tile.Right - size.Width, name.Top - size.Height - 2,
                size.Width, size.Height);
        }

        private void PlaceEditors()
        {
            for (int i = 0; i < slots.Length; i++)
            {
                var m = order[i];
                m.NameEditor.Bounds = NameBounds(slots[i], m);
                m.EnabledBox.Bounds = CheckBounds(slots[i], m);
                m.NameEditor.TabIndex = i * 2;
                m.EnabledBox.TabIndex = i * 2 + 1;
                m.NameEditor.Visible = m.EnabledBox.Visible = !dragging;
            }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();

        // Update() paints synchronously into the window, but the desktop
        // compositor presents that frame asynchronously. A screen read (or
        // the user's eye) can therefore still see the pre-drag frame --
        // native editors that just hid, the pre-swap tile order -- after
        // the model has moved on. Flush so the presented frame matches.
        private void Present()
        {
            Update();
            try { _ = DwmFlush(); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            // Fresh palette per paint, so any repaint after a system
            // theme switch (the walk's Invalidate, a drag, a status
            // change) paints the new canvas even if BackColor still
            // holds the previous theme's value.
            var palette = TransferTheme.SettingsPalette;
            e.Graphics.Clear(palette.Canvas);
            for (int i = 0; i < slots.Length; i++)
            {
                if (dragging && order[i] == held)
                {
                    // Palette blue on the canvas; high contrast keeps
                    // the system Highlight, which the palette's
                    // WindowText blue would not distinguish from text.
                    using var pen = new Pen(palette.Contrast ? SystemColors.Highlight : palette.Blue, 2) { DashStyle = DashStyle.Dash };
                    var target = slots[i]; target.Inflate(-2, -2);
                    e.Graphics.DrawRectangle(pen, target);
                    continue;
                }
                DrawTile(e.Graphics, order[i], slots[i], dragging);
            }
            if (dragging)
            {
                var rect = slots[Array.IndexOf(order, held)];
                rect.Location = new Point(pointer.X - offset.X, pointer.Y - offset.Y);
                using var background = new SolidBrush(palette.Canvas);
                e.Graphics.FillRectangle(background, rect);
                DrawTile(e.Graphics, held, rect, true);
            }
            else if (Focused && slots.Length > 0)
                ControlPaint.DrawFocusRectangle(e.Graphics, slots[focusedSlot], palette.Text, palette.Canvas);
        }

        private void DrawTile(Graphics g, Machine m, Rectangle tile, bool drawEditors)
        {
            var name = NameBounds(tile, m);
            var artBox = new Rectangle(tile.Left, tile.Top, tile.Width, Math.Max(1, name.Top - tile.Top - 2));
            if (m.Artwork != null)
            {
                float scale = Math.Min((float)artBox.Width / m.Artwork.Width, (float)artBox.Height / m.Artwork.Height);
                int width = Math.Max(1, (int)(m.Artwork.Width * scale));
                int height = Math.Max(1, (int)(m.Artwork.Height * scale));
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(m.Artwork, new Rectangle(artBox.Left + (artBox.Width - width) / 2,
                    artBox.Top + (artBox.Height - height) / 2, width, height));
            }
            TextRenderer.DrawText(g, m.DisplayStatus, Font,
                new Rectangle(tile.Left, name.Bottom + 2, tile.Width, Font.Height + 2), m.DisplayStatusColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (!drawEditors) return;
            // Painted stand-ins for the hidden native editors, from
            // the same palette the real controls get in
            // Machine.RefreshTileTheme, so the drag preview matches
            // the resting tile in light, dark and high contrast
            // (where the palette fields are the system colors).
            var palette = TransferTheme.SettingsPalette;
            // Read-only is the non-editable state now (Enabled stays
            // true so the palette paints); the preview must not call
            // a read-only editor enabled.
            bool editorEnabled = m.NameEditor.Enabled && !m.NameEditor.ReadOnly;
            using (var brush = new SolidBrush(editorEnabled ? palette.ControlBack : palette.DisabledBack))
            {
                if (palette.Contrast)
                {
                    g.FillRectangle(brush, name);
                    ControlPaint.DrawBorder(g, name, palette.InputBorder, ButtonBorderStyle.Solid);
                }
                else
                {
                    int radius = Math.Max(1, LogicalToDeviceUnits(UiTokens.BoxRadius));
                    using var path = UiTokens.RoundedPath(name, radius);
                    var smoothing = g.SmoothingMode;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    try
                    {
                        g.FillPath(brush, path);
                        using var border = new Pen(palette.InputBorder);
                        g.DrawPath(border, path);
                    }
                    finally
                    {
                        g.SmoothingMode = smoothing;
                    }
                }
            }

            TextRenderer.DrawText(g, m.MachineName, m.NameEditor.Font, name,
                editorEnabled ? palette.Text : palette.DisabledText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            DrawCheckBoxPreview(g, CheckBounds(tile, m), m, palette);
        }

        // Flat checkbox glyph for the drag preview. CheckBoxRenderer
        // always paints the light visual style, which would strand a
        // white box on the dark canvas; high contrast keeps the
        // native renderer and its system colors.
        private void DrawCheckBoxPreview(Graphics g, Rectangle bounds, Machine m, TransferTheme palette)
        {
            if (palette.Contrast)
            {
                var state = m.EnabledBox.Enabled
                    ? (m.MachineEnabled ? CheckBoxState.CheckedNormal : CheckBoxState.UncheckedNormal)
                    : (m.MachineEnabled ? CheckBoxState.CheckedDisabled : CheckBoxState.UncheckedDisabled);
                CheckBoxRenderer.DrawCheckBox(g, bounds.Location, state);
                return;
            }

            bool enabled = m.EnabledBox.Enabled;
            int side = Math.Max(1, Math.Min(bounds.Width, bounds.Height));
            var box = new Rectangle(bounds.Left, bounds.Top, side, side);
            int radius = Math.Max(1, LogicalToDeviceUnits(UiTokens.BoxRadius) / 2);
            var smoothing = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            try
            {
                using var path = UiTokens.RoundedPath(box, radius);
                using (var fill = new SolidBrush(enabled ? palette.ControlBack : palette.DisabledBack))
                {
                    g.FillPath(fill, path);
                }

                using (var border = new Pen(enabled ? palette.InputBorder : palette.DisabledText))
                {
                    g.DrawPath(border, path);
                }

                if (m.MachineEnabled)
                {
                    using var check = new Pen(enabled ? palette.Text : palette.DisabledText,
                        Math.Max(1.5f, side / 7f))
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round,
                        LineJoin = LineJoin.Round,
                    };
                    g.DrawLines(check,
                    [
                        new PointF(box.Left + (side * 0.24f), box.Top + (side * 0.52f)),
                        new PointF(box.Left + (side * 0.42f), box.Top + (side * 0.70f)),
                        new PointF(box.Left + (side * 0.76f), box.Top + (side * 0.30f)),
                    ]);
                }
            }
            finally
            {
                g.SmoothingMode = smoothing;
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right) { FinishDrag(false); return; }
            if (e.Button != MouseButtons.Left || held != null) return;
            for (int i = 0; i < slots.Length; i++)
            {
                if (!slots[i].Contains(e.Location) || e.Y >= NameBounds(slots[i], order[i]).Top) continue;
                Focus(); focusedSlot = i; held = order[i]; start = pointer = e.Location;
                offset = new Point(e.X - slots[i].X, e.Y - slots[i].Y);
                Capture = true;
                Invalidate();
                break;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (held == null) return;
            pointer = e.Location;
            var threshold = new Rectangle(start.X - SystemInformation.DragSize.Width / 2,
                start.Y - SystemInformation.DragSize.Height / 2, SystemInformation.DragSize.Width, SystemInformation.DragSize.Height);
            if (!dragging && threshold.Contains(pointer)) return;
            if (!dragging)
            {
                dragging = true;
                // A hover tooltip floating over the surface mid-drag leaves
                // stale pixels behind when it moves or hides. Suppress
                // tooltips form-wide, hide the native editors, and present
                // the result synchronously once, at the transition only.
                // The pointer stays visible: it is the drag handle.
                toolTipWasActive = owner.toolTip.Active;
                owner.toolTip.Active = false;
                owner.toolTip.Hide(this);
                owner.toolTip.SetToolTip(this, null);
                PlaceEditors();
                Invalidate(true);
                Present();
            }
            // A target must be entered decisively, avoiding flip-flop at its boundary.
            bool swapped = false;
            for (int i = 0; i < slots.Length; i++)
            {
                var target = slots[i]; target.Inflate(-Math.Max(4, target.Width / 8), -Math.Max(4, target.Height / 8));
                if (order[i] != held && target.Contains(pointer))
                {
                    int from = Array.IndexOf(order, held);
                    (order[from], order[i]) = (order[i], order[from]);
                    focusedSlot = i;
                    swapped = true;
                    break;
                }
            }
            Invalidate(); // Let Windows combine pending paints; never force a repaint per mouse event.
            if (swapped)
            {
                // A swap is a discrete state change, not pointer motion: paint
                // and present it now so the dashed target outline and tile
                // order on screen never lag the model behind a pending
                // WM_PAINT or an unpresented compositor frame.
                Present();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left) FinishDrag(ClientRectangle.Contains(e.Location));
        }
        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture && !finishing) FinishDrag(false);
        }
        protected override bool IsInputKey(Keys keyData) =>
            (keyData & Keys.KeyCode) is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(keyData);
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (held != null && (keyData & Keys.KeyCode) == Keys.Escape) { FinishDrag(false); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (held != null || slots.Length == 0) return;
            int columns = owner.matrixOneRow ? 4 : 2;
            int next = e.KeyCode switch { Keys.Left => focusedSlot % columns > 0 ? focusedSlot - 1 : focusedSlot,
                Keys.Right => focusedSlot % columns < columns - 1 ? focusedSlot + 1 : focusedSlot,
                Keys.Up => focusedSlot - columns, Keys.Down => focusedSlot + columns, _ => focusedSlot };
            if (next < 0 || next >= slots.Length) next = focusedSlot;
            if (e.Control && next != focusedSlot)
            {
                (order[focusedSlot], order[next]) = (order[next], order[focusedSlot]);
                CommitOrder(); PlaceEditors();
            }
            focusedSlot = next; Invalidate();
            e.Handled = e.KeyCode is Keys.Left or Keys.Right or Keys.Up or Keys.Down;
        }
        private void CommitOrder()
        {
            Array.Copy(order, owner.machines, order.Length);
            for (int i = 0; i < order.Length; i++)
                order[i].Location = new Point(slots[i].Left + Left, slots[i].Top + Top);
        }
        internal void FinishDrag(bool commit)
        {
            if (held == null || finishing) return;
            finishing = true;
            try
            {
                if (commit && dragging) CommitOrder();
                else
                {
                    order = (Machine[])owner.machines.Clone();
                    focusedSlot = Array.IndexOf(order, held);
                }
                bool wasDragging = dragging;
                held = null; dragging = false; Capture = false;
                owner.toolTip.SetToolTip(this, AccessibleDescription);
                if (wasDragging)
                {
                    // The form's Deactivate handler owns tooltip activation
                    // while inactive; only restore it for a focused form.
                    owner.toolTip.Active = toolTipWasActive && owner.ContainsFocus;
                }
                PlaceEditors(); Invalidate(true); Present();
            }
            finally { finishing = false; }
        }
        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible) FinishDrag(false);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                FinishDrag(false);
                owner.Deactivate -= OwnerDeactivate;
            }
            base.Dispose(disposing);
        }
    }
}
#endif
