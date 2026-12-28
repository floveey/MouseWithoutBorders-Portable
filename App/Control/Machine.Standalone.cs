// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if PORTABLE_SINGLE_FILE

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MouseWithoutBorders;

internal partial class Machine
{
    internal TextBox NameEditor => textBoxName;
    internal CheckBox EnabledBox => checkBoxEnabled;
    internal string DisplayStatus => labelStatusClient.Text;

    // Read from the live palette on every paint, not cached at the last
    // status change, so a system theme switch recolors the status line
    // as soon as the matrix surface repaints.
    internal Color DisplayStatusColor => StatusColorFor(tileStatus);

    private bool tileThemeHooked;

    // Recolor the tile's native controls for a palette. The settings
    // theme walk stops at MatrixSurface, so the name editor and
    // enable checkbox reparented into the surface are never visited;
    // MatrixSurface.RefreshTheme calls this for every tile instead
    // (initial theme pass and every system theme switch). Mirrors
    // the walk's TextBox/CheckBox treatment: ControlBack face, Text
    // ink, BoxRadius corners, native uxtheme class for the glyph and
    // edit border. Accessible names are untouched except through
    // UpdateStatusPresentation, which rebuilds the specific
    // machine-and-status names and the status label colors.
    internal void RefreshTileTheme(TransferTheme palette)
    {
        if (!tileThemeHooked)
        {
            tileThemeHooked = true;
            // A recreated handle (reparenting into the surface, DPI
            // or visual-style change) loses the uxtheme class;
            // re-apply from the then-current palette.
            foreach (var control in new Control[] { textBoxName, checkBoxEnabled })
            {
                control.HandleCreated += (_, _) =>
                {
                    if (!control.IsDisposed)
                    {
                        TransferTheme.SettingsPalette.ApplyNativeTheme(control);
                    }
                };
            }
        }

        ApplyNameEditorPalette(palette);
        if (textBoxName.BorderStyle != BorderStyle.FixedSingle)
        {
            textBoxName.BorderStyle = BorderStyle.FixedSingle;
        }

        UiTokens.ApplyRoundedCorners(textBoxName, UiTokens.BoxRadius);
        checkBoxEnabled.UseVisualStyleBackColor = false;
        checkBoxEnabled.BackColor = Color.Transparent;
        checkBoxEnabled.ForeColor = palette.Text;
        palette.ApplyNativeTheme(textBoxName);
        palette.ApplyNativeTheme(checkBoxEnabled);
        UpdateStatusPresentation();
        Invalidate(invalidateChildren: true);
    }

    // Name-editor colors for its editable/read-only state. The
    // read-only state (local machine, connected peer) must not use
    // Enabled=false: WinForms then forces the system light-gray face
    // whatever BackColor says, a bright patch on the dark tile. A
    // read-only box honors these colors, so the muted disabled pair
    // is painted explicitly. DisabledText on DisabledBack keeps the
    // 4.5:1 floor in both themes (see TransferTheme); high contrast
    // gets the system GrayText/Control pair. Called from Editable
    // (state change) and RefreshTileTheme (palette change), so the
    // two never disagree.
    partial void ApplyNameEditorPalette() =>
        ApplyNameEditorPalette(TransferTheme.SettingsPalette);

    internal void ApplyNameEditorPalette(TransferTheme palette)
    {
        bool editable = textBoxName.Enabled && !textBoxName.ReadOnly;
        textBoxName.BackColor = editable ? palette.ControlBack : palette.DisabledBack;
        textBoxName.ForeColor = editable ? palette.Text : palette.DisabledText;
    }

    // Flat tile artwork for the matrix surface and its drag preview.
    // The bitmap is a cached rendering of DrawTileArtwork; the cache
    // key carries the status kind, the palette variant and the tile
    // size, so a theme switch or a DPI/font resize regenerates it on
    // the next paint instead of stranding stale colors or pixels.
    private Bitmap flatArtwork;
    private (TileStatusKind Kind, bool Dark, bool Contrast, int Width, int Height) flatArtworkKey;

    internal Image Artwork
    {
        get
        {
            var palette = TransferTheme.SettingsPalette;
            // Render at twice the device size: the surface scales the
            // bitmap into the artwork box, and the extra resolution
            // keeps the card edge and dot crisp at 150/200% scaling.
            int width = Math.Clamp(Math.Max(48, Width) * 2, 96, 1024);
            int artHeight = Math.Max(32, Height - NameEditor.PreferredHeight - Font.Height - 6);
            int height = Math.Clamp(artHeight * 2, 64, 1024);
            var key = (tileStatus, palette.Dark, palette.Contrast, width, height);
            if (flatArtwork == null || flatArtworkKey != key)
            {
                var next = new Bitmap(width, height);
                using (var graphics = Graphics.FromImage(next))
                {
                    // Bounds are the artwork box at 2x; one logical unit
                    // is 2 * (device DPI / 96) bitmap pixels, matching
                    // the radius the surface would paint directly.
                    float unit = 2f * LogicalToDeviceUnits(100) / 100f;
                    DrawTileArtwork(graphics, new Rectangle(0, 0, width, height), unit);
                }

                flatArtwork?.Dispose();
                flatArtwork = next;
                flatArtworkKey = key;
            }

            return flatArtwork;
        }
    }

    partial void InitializeFlatTile()
    {
        Disposed += (_, _) =>
        {
            flatArtwork?.Dispose();
            flatArtwork = null;
        };
        // Keyboard focus must stay visible on the tile card in the
        // fallback layout where this control paints itself; the matrix
        // surface draws its own focus rectangle around the slot.
        textBoxName.GotFocus += (_, _) => pictureBoxLogo.Invalidate();
        textBoxName.LostFocus += (_, _) => pictureBoxLogo.Invalidate();
        checkBoxEnabled.GotFocus += (_, _) => pictureBoxLogo.Invalidate();
        checkBoxEnabled.LostFocus += (_, _) => pictureBoxLogo.Invalidate();
    }

    partial void OnTilePresentationChanged()
    {
        // The Artwork cache key already covers kind and palette; this
        // only schedules the repaint of the self-painted fallback.
        pictureBoxLogo.Invalidate();
    }

    partial void PaintFlatArtwork(Graphics graphics, Rectangle bounds)
    {
        float unit = LogicalToDeviceUnits(100) / 100f;
        DrawTileArtwork(graphics, bounds, unit);
        if (ContainsFocus && bounds.Width > 4 && bounds.Height > 4)
        {
            var focus = bounds;
            focus.Inflate(-2, -2);
            ControlPaint.DrawFocusRectangle(graphics, focus);
        }
    }

    // Flat machine tile: an 8-unit-radius card, a flat monitor glyph
    // and a status dot. No gloss, no bitmap resource. States differ by
    // dot shape and border weight/dash as well as color, and the status
    // text line under the card is always present, so no state is
    // carried by color alone:
    //   Local         double-ring filled dot, 3-unit green border,
    //                 green-tint card, filled screen
    //   Connected     filled dot, 2-unit green border, surface card
    //   Connecting    ring with center dot, 1.5-unit blue border,
    //                 blue-tint card
    //   Error         filled dot with a cross, 2-unit red border
    //   Waiting       hollow ring dot, 1-unit divider border
    //   NotConfigured hollow ring dot, 1-unit dashed divider border,
    //                 canvas card, muted glyph
    // Colors come from TransferTheme.SettingsPalette (system-following,
    // high contrast maps to Window/WindowText). Status colors meet
    // 4.5:1 on the card fill in both palettes: light Green/Tint 4.90,
    // Blue/Tint 5.86, Error/Surface 5.48, Secondary/Surface 5.80 and
    // Secondary/Canvas 6.24; dark 7.71, 7.07, 7.22, 7.96 and 9.33.
    // The matrix surface may call this directly instead of drawing the
    // Artwork bitmap; bounds is the artwork box above the name editor.
    internal void DrawTileArtwork(Graphics graphics, Rectangle bounds, float unit)
    {
        if (bounds.Width < 8 || bounds.Height < 8)
        {
            return;
        }

        var palette = TransferTheme.SettingsPalette;
        Color status = StatusColorFor(tileStatus);
        Color cardFill = tileStatus switch
        {
            TileStatusKind.Local => palette.Tint(false),
            TileStatusKind.Connecting => palette.Tint(true),
            TileStatusKind.NotConfigured => palette.Canvas,
            _ => palette.Surface,
        };
        Color borderColor = tileStatus is TileStatusKind.Waiting or TileStatusKind.NotConfigured
            ? palette.Divider
            : status;
        float borderWidth = tileStatus switch
        {
            TileStatusKind.Local => 3f,
            TileStatusKind.Connected or TileStatusKind.Error => 2f,
            TileStatusKind.Connecting => 1.5f,
            _ => 1f,
        } * unit;

        var smoothing = graphics.SmoothingMode;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        try
        {
            // Inset by half the border plus a pixel so the stroke and
            // the rounded corners are never clipped by the bitmap or
            // the artwork box edge.
            float inset = (borderWidth / 2f) + 1f;
            var card = new RectangleF(
                bounds.X + inset, bounds.Y + inset,
                bounds.Width - (inset * 2f), bounds.Height - (inset * 2f));
            int radius = Math.Max(1, (int)Math.Round(UiTokens.CardRadius * unit));
            using (var path = UiTokens.RoundedPath(Rectangle.Round(card), radius))
            {
                using var fill = new SolidBrush(cardFill);
                graphics.FillPath(fill, path);
                using var border = new Pen(borderColor, borderWidth);
                if (tileStatus == TileStatusKind.NotConfigured)
                {
                    border.DashStyle = DashStyle.Dash;
                }

                graphics.DrawPath(border, path);
            }

            DrawMonitorGlyph(graphics, card, unit, palette, status);
            DrawStatusDot(graphics, card, unit, palette, status);
        }
        finally
        {
            graphics.SmoothingMode = smoothing;
        }
    }

    private void DrawMonitorGlyph(Graphics graphics, RectangleF card, float unit, TransferTheme palette, Color status)
    {
        bool muted = tileStatus == TileStatusKind.NotConfigured;
        Color glyph = muted ? palette.Secondary : palette.Text;
        float screenWidth = Math.Min(card.Width * 0.52f, card.Height * 0.86f);
        float screenHeight = screenWidth * 0.62f;
        // Sit slightly above center: the enable checkbox overlays the
        // artwork box's bottom-right corner.
        float centerX = card.X + (card.Width / 2f);
        float screenTop = card.Y + ((card.Height - screenHeight) / 2f) - (4f * unit);
        var screen = new RectangleF(centerX - (screenWidth / 2f), screenTop, screenWidth, screenHeight);
        int radius = Math.Max(1, (int)Math.Round(3f * unit));
        using (var path = UiTokens.RoundedPath(Rectangle.Round(screen), radius))
        {
            // The local machine's screen is filled with the status tint
            // and every other configured machine's with the page canvas,
            // one more non-color cue for "this computer".
            Color screenFill = tileStatus == TileStatusKind.Local ? palette.Tint(false) : palette.Canvas;
            using var fill = new SolidBrush(screenFill);
            graphics.FillPath(fill, path);
            using var pen = new Pen(glyph, Math.Max(1f, 2f * unit));
            graphics.DrawPath(pen, path);
        }

        float standTop = screen.Bottom;
        float standBottom = standTop + (6f * unit);
        using var stand = new Pen(glyph, Math.Max(1f, 2f * unit));
        graphics.DrawLine(stand, centerX, standTop, centerX, standBottom);
        graphics.DrawLine(stand, centerX - (screenWidth * 0.18f), standBottom, centerX + (screenWidth * 0.18f), standBottom);
    }

    private void DrawStatusDot(Graphics graphics, RectangleF card, float unit, TransferTheme palette, Color status)
    {
        float diameter = Math.Max(6f, 10f * unit);
        float margin = 8f * unit;
        var dot = new RectangleF(card.X + margin, card.Y + margin, diameter, diameter);
        switch (tileStatus)
        {
            case TileStatusKind.Local:
                // Filled dot inside an outer ring: the double ring is
                // the local machine's shape cue.
                using (var ring = new Pen(status, Math.Max(1f, 1.5f * unit)))
                {
                    graphics.DrawEllipse(ring, dot);
                }

                dot.Inflate(-diameter * 0.22f, -diameter * 0.22f);
                using (var fill = new SolidBrush(status))
                {
                    graphics.FillEllipse(fill, dot);
                }

                break;
            case TileStatusKind.Connected:
                using (var fill = new SolidBrush(status))
                {
                    graphics.FillEllipse(fill, dot);
                }

                break;
            case TileStatusKind.Connecting:
                using (var ring = new Pen(status, Math.Max(1f, 1.5f * unit)))
                {
                    graphics.DrawEllipse(ring, dot);
                }

                dot.Inflate(-diameter * 0.3f, -diameter * 0.3f);
                using (var fill = new SolidBrush(status))
                {
                    graphics.FillEllipse(fill, dot);
                }

                break;
            case TileStatusKind.Error:
                using (var fill = new SolidBrush(status))
                {
                    graphics.FillEllipse(fill, dot);
                }

                // Cross in the card's canvas color (Window in high
                // contrast, where the dot itself is WindowText).
                float pad = diameter * 0.28f;
                using (var cross = new Pen(palette.Canvas, Math.Max(1f, 1.8f * unit)))
                {
                    graphics.DrawLine(cross, dot.X + pad, dot.Y + pad, dot.Right - pad, dot.Bottom - pad);
                    graphics.DrawLine(cross, dot.Right - pad, dot.Y + pad, dot.X + pad, dot.Bottom - pad);
                }

                break;
            default:
                // Waiting / NotConfigured: hollow ring only.
                using (var hollow = new Pen(status, Math.Max(1f, 1.5f * unit)))
                {
                    graphics.DrawEllipse(hollow, dot);
                }

                break;
        }
    }

    internal void SetConnectionStatus(Class.SocketStatus client, Class.SocketStatus server)
    {
        if (statusClient == client && statusServer == server) return;
        statusClient = client; statusServer = server;
        if (client is Class.SocketStatus.Connected or Class.SocketStatus.Handshaking ||
            server is Class.SocketStatus.Connected or Class.SocketStatus.Handshaking) Editable = false;
        else Editable = MachineEnabled && !LocalHost;
        UpdateStatusPresentation();
    }

    private bool combiningPortableStatus;
    private int portableFooterHeight;

    internal int PreferredPortableHeight => portableFooterHeight + (int)Math.Ceiling(Width * 0.8);

    internal void ConfigurePortableArtwork()
    {
        // The flat card is painted, not an image: clear any legacy
        // bitmap so PictureBoxLogo_Paint owns the whole artwork box.
        pictureBoxLogo.Image = null;
        pictureBoxLogo.SizeMode = PictureBoxSizeMode.Zoom;
        pictureBoxLogo.BackColor = Color.Transparent;
        labelStatusServer.TextChanged += LabelStatusServer_PortableTextChanged;
        CombinePortableStatusLines();
        labelStatusServer.Visible = false;
        PerformLayout();
        portableFooterHeight = Height - pictureBoxLogo.Height;

        SizeChanged += MachinePortable_SizeChanged;
        LayoutPortableEnabledCheckBox();
    }

    private void LabelStatusServer_PortableTextChanged(object sender, EventArgs e)
    {
        CombinePortableStatusLines();
    }

    private void CombinePortableStatusLines()
    {
        if (combiningPortableStatus || string.IsNullOrWhiteSpace(labelStatusServer.Text))
        {
            return;
        }

        combiningPortableStatus = true;
        string status = $"{labelStatusClient.Text} {labelStatusServer.Text}".Trim();
        labelStatusClient.Text = string.Equals(status, "Waiting for connection", StringComparison.Ordinal)
            ? "Waiting…"
            : status;
        labelStatusServer.Text = string.Empty;
        combiningPortableStatus = false;
    }

    private void MachinePortable_SizeChanged(object sender, EventArgs e)
    {
        LayoutPortableEnabledCheckBox();
        // Tile size is part of the Artwork cache key, so the next paint
        // regenerates at the new size; this only repaints the fallback.
        pictureBoxLogo.Invalidate();
    }

    private void LayoutPortableEnabledCheckBox()
    {
        if (checkBoxEnabled.Parent != this) return;
        checkBoxEnabled.Left = Math.Max(0, ClientSize.Width - checkBoxEnabled.Width);
        checkBoxEnabled.Top = Math.Max(0, pictureBoxLogo.Bottom - checkBoxEnabled.Height);
        checkBoxEnabled.BringToFront();
    }
}

#endif
