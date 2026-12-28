// Licensed under the MIT license.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders;

internal partial class FrmMatrix
{
    // One stable hue per peer slot. The light set is 5.0-6.2:1 on the
    // light canvas but only 2.4-3.0:1 on the dark one, so dark mode
    // gets brighter steps of the same hues (6.3-8.5:1 on the dark
    // canvas). High contrast drops hue entirely: traces and dots use
    // WindowText and stay separable by dash style / row position.
    private static readonly Color[] PeerColors = [Color.FromArgb(0, 127, 86), Color.FromArgb(0, 95, 193), Color.FromArgb(143, 60, 170)];
    private static readonly Color[] PeerColorsDark = [Color.FromArgb(61, 220, 151), Color.FromArgb(108, 178, 245), Color.FromArgb(199, 146, 234)];

    internal static Color PeerColor(int index, TransferTheme palette) =>
        palette.Contrast ? SystemColors.WindowText
        : (palette.Dark ? PeerColorsDark : PeerColors)[Math.Clamp(index, 0, PeerColors.Length - 1)];

    // Native button behavior gives each connected row keyboard focus, Space
    // and Enter. Paint its six cells together so live counters never reflow.
    internal sealed class PeerRow : Button
    {
        private static readonly string[] Headers = ["Computer", "Status", "Pointer", "Ping", "Jitter", "UDP loss"];
        private static readonly int[] Edges = [0, 26, 44, 58, 72, 84, 100];
        internal int Index { get; init; } = -1;
        internal Reading Data { get; private set; }
        private string[] cells;
        private bool selected;
        internal PeerRow()
        {
            DoubleBuffered = true;
            FlatStyle = FlatStyle.Flat;
            TabStop = false;
            AccessibleRole = AccessibleRole.ColumnHeader;
            AccessibleName = string.Join(", ", Headers.Select(h => UiLanguage.Text(h)));
        }

        internal void Bind(Reading value)
        {
            Data = value;
            TabStop = value?.HasSamples == true;
            Cursor = TabStop ? Cursors.Hand : Cursors.Default;
            AccessibleRole = TabStop ? AccessibleRole.PushButton : AccessibleRole.StaticText;
            cells = value?.Cells;
            AccessibleName = cells == null ? "" : string.Join(", ", Headers.Zip(cells, (key, text) => UiLanguage.Text(key) + " " + UiLanguage.Text(text)));
            AccessibleDescription = TabStop ? UiLanguage.Text("Select to highlight this computer. Select again to show all lines equally.") : "";
            Invalidate();
        }

        internal void Emphasize(string name)
        {
            selected = name != null && Data?.Name == name;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            // Read the palette fresh on every paint: the settings theme
            // walk only invalidates peer rows (styling them as buttons
            // would add a border and rounded clip), so this repaint is
            // what recolors the row after a system theme switch.
            var palette = TransferTheme.SettingsPalette;
            bool header = Index < 0;
            // Selection is the blue tint with full-strength text; in
            // high contrast the tint collapses to Window, so selection
            // keeps the system Highlight pair there.
            Color back = header ? palette.Surface
                : selected ? (palette.Contrast ? SystemColors.Highlight : palette.Tint(true))
                : palette.Canvas;
            Color ink = header ? palette.Secondary
                : selected && palette.Contrast ? SystemColors.HighlightText
                : Data?.Online == true || selected ? palette.Text : palette.Secondary;
            g.Clear(back);
            string[] values = header ? Headers.Select(h => UiLanguage.Text(h)).ToArray() : cells?.Select(c => UiLanguage.Text(c)).ToArray();
            if (values == null) return;
            int pad = Math.Max(2, Font.Height / 3);
            int dot = Font.Height / 2;
            if (!header)
            {
                using var brush = new SolidBrush(Data.Online ? PeerColor(Index, palette) : ink);
                if (selected)
                {
                    using var ring = new SolidBrush(ink);
                    g.FillEllipse(ring, pad - 1, (Height - dot) / 2 - 1, dot + 2, dot + 2);
                }
                g.FillEllipse(brush, pad, (Height - dot) / 2, dot, dot);
            }
            for (int i = 0; i < values.Length; ++i)
            {
                int x = Width * Edges[i] / 100 + pad + (i == 0 ? dot + pad : 0);
                int right = Width * Edges[i + 1] / 100 - pad;
                var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding |
                    TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;
                if (i >= 3) flags |= TextFormatFlags.Right;
                if (right > x) TextRenderer.DrawText(g, values[i], Font, new Rectangle(x, 0, right - x, Height), ink, flags);
            }
            if (!selected)
            {
                using var divider = new Pen(palette.Divider);
                g.DrawLine(divider, 0, Height - 1, Width, Height - 1);
            }
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, ClientRectangle, ink, back);
        }
    }

    internal sealed class LatencyPlot : Control
    {
        private Reading[] data = [];
        private string highlighted;
        internal LatencyPlot()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            BackColor = TransferTheme.SettingsPalette.Canvas;
            AccessibleName = UiLanguage.Text("TCP round-trip latency, last minute");
            AccessibleRole = AccessibleRole.Graphic;
        }

        internal void UpdateHistory(Reading[] readings, string highlight)
        {
            data = readings;
            highlighted = highlight;
            AccessibleName = UiLanguage.Text("TCP round-trip latency, last minute");
            AccessibleDescription = string.Join(Environment.NewLine, data.Select(row =>
                row.Name + " " + (row.HasSamples ? Summary(row.Timing) : UiLanguage.Text(row.Status))));
            Invalidate();
        }

        internal static double Ceiling(double peak)
        {
            // Round up in small steps so a 101 ms spike doesn't require 200 ms of space.
            double step = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(1, peak)))) / 2;
            if (peak <= 4 * step) step /= 2;
            return Math.Max(5, Math.Ceiling(peak / step) * step);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            // Fresh palette per paint, like PeerRow: the theme walk
            // invalidates the plot but never recolors it, and the
            // BackColor captured at construction would strand the old
            // theme's canvas after a switch.
            var palette = TransferTheme.SettingsPalette;
            g.Clear(palette.Canvas);
            int h = Font.Height;
            if (!data.Any(row => row.HasSamples))
            {
                string message = UiLanguage.Text(data.Any(row => row.Online) ? "No timing data from connected PCs yet." :
                    "The graph will appear when a PC connects.");
                TextRenderer.DrawText(g, message, Font, ClientRectangle, palette.Secondary,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
                return;
            }
            double peak = data.Where(r => r.HasSamples).Max(r => r.Timing.Samples.Max(p => p.Elapsed));
            double ceiling = Ceiling(peak);
            int left = TextRenderer.MeasureText($"{ceiling:0.#} ms", Font).Width + h / 2;
            int right = Width - h, top = h, bottom = Height - 2 * h;
            if (bottom <= top || right <= left) return;
            for (int i = 0; i < 3; i++)
            {
                int y = top + (bottom - top) * i / 2;
                using var grid = new Pen(palette.Border);
                g.DrawLine(grid, left, y, right, y);
                TextRenderer.DrawText(g, $"{ceiling * (2 - i) / 2:0.#} ms", Font, new Rectangle(0, y - h, left, 2*h),
                    palette.Secondary, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
            }
            var flags = TextFormatFlags.VerticalCenter;
            TextRenderer.DrawText(g, UiLanguage.Text("60 s ago"), Font, new Rectangle(left, bottom, right - left, 2*h), palette.Secondary, flags);
            TextRenderer.DrawText(g, UiLanguage.Text("Now"), Font, new Rectangle(left, bottom, right - left, 2*h), palette.Secondary, flags | TextFormatFlags.Right);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Draw the selected line last so a similar trace cannot obscure it.
            for (int i = 0; i < data.Length; i++)
                if (data[i].Name != highlighted) DrawTrace(i, highlighted != null);
            int focus = Array.FindIndex(data, row => row.Name == highlighted);
            if (focus >= 0) DrawTrace(focus, false);

            void DrawTrace(int index, bool dim)
            {
                var row = data[index];
                if (!row.HasSamples) return;
                Color ink = PeerColor(index, palette);
                using var pen = new Pen(Color.FromArgb(dim ? 60 : 255, ink), Math.Max(1.5f, h / 8f));
                if (palette.Contrast) pen.DashStyle = (DashStyle)index;
                using var dot = new SolidBrush(pen.Color);
                PointF? previous = null;
                double stamp = 0;
                foreach (var point in row.Timing.Samples)
                {
                    float x = right - (float)((row.Timing.Time - point.Sent) / ProbeHistory.Window * (right - left));
                    float y = bottom - (float)(point.Elapsed / ceiling * (bottom - top));
                    var current = new PointF(x, y);
                    if (previous.HasValue && point.Sent - stamp <= 800) g.DrawLine(pen, previous.Value, current);
                    else g.FillEllipse(dot, x - pen.Width, y - pen.Width, 2 * pen.Width, 2 * pen.Width);
                    previous = current;
                    stamp = point.Sent;
                }
            }
        }
    }
}
