// Licensed under the MIT license.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;
using MouseWithoutBorders.Class;

namespace MouseWithoutBorders;

// Read the per-user Windows app theme on window creation and setting changes,
// never on the progress timer. Respect high contrast throughout the window.
internal readonly record struct TransferTheme(bool Dark, bool Contrast)
{
    internal static TransferTheme Windows()
    {
        if (SystemInformation.HighContrast) return new(false, true);
        try
        {
            return new(Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0, false);
        }
        catch (Exception) { return new(false, false); }
    }

    private Color Pick(Color system, int light, int dark) => Contrast ? system : Color.FromArgb((Dark ? dark : light) | unchecked((int)0xff000000));
    internal Color Canvas => Pick(SystemColors.Window, 0xffffff, 0x20272e);
    internal Color Text => Pick(SystemColors.WindowText, 0x1c2932, 0xf0f6fa);
    internal Color Secondary => Pick(SystemColors.WindowText, 0x506371, 0xc1cdd7);
    internal Color Border => Pick(SystemColors.WindowText, 0xd6e1e7, 0x43515b);
    // Section dividers must read as a line against the page, not as a
    // border tint: Border on Canvas is only ~0.13 brightness apart and
    // effectively invisible, so dividers get a mid-tone of their own.
    internal Color Divider => Pick(SystemColors.WindowText, 0x86a0b0, 0x5b7180);
    internal Color Surface => Pick(SystemColors.Window, 0xf4f7f9, 0x28333d);
    internal Color Green => Pick(SystemColors.WindowText, 0x00785a, 0x74e6bc);
    internal Color Blue => Pick(SystemColors.WindowText, 0x2458ba, 0xa9ceff);
    internal Color Amber => Pick(SystemColors.WindowText, 0x9b5200, 0xffc57a);
    internal Color Error => Pick(SystemColors.WindowText, 0xb93326, 0xffada6);
    internal Color Tint(bool sending) => sending ? Pick(SystemColors.Window, 0xeaf2ff, 0x243b55) : Pick(SystemColors.Window, 0xe6f6ef, 0x193e38);
    // In high contrast the fill must differ from both the Window track and
    // its WindowText border, so use Highlight instead of WindowText.
    internal Color Fill => Pick(SystemColors.Highlight, 0x00a571, 0x47d6a8);
    internal void Style(Button button, bool outline = true)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = outline ? 1 : 0;
        // InputBorder, not the decorative Border tint: a button outline
        // is the control boundary, so it keeps the ~3:1 non-text floor
        // against both Canvas and Surface in either theme.
        button.FlatAppearance.BorderColor = InputBorder;
        button.FlatAppearance.MouseOverBackColor = Contrast ? SystemColors.Window : Tint(true);
        button.FlatAppearance.MouseDownBackColor = Contrast ? SystemColors.Window : Tint(false);
        button.BackColor = outline ? Canvas : Color.Empty;
        button.ForeColor = Text;
        button.UseVisualStyleBackColor = false;
    }

    // Settings follows the Windows app theme, exactly like the transfer
    // window: Windows() already gives high contrast priority over the
    // light/dark choice, so SettingsPalette is that same palette and
    // every consumer (pages, cards, machine tiles) reads one semantic
    // set of colors. The field meanings are stable across themes:
    // Canvas is the page, Surface/CardBack a raised card or chrome bar,
    // ControlBack an input/button face (Canvas, so it inverts against
    // a card), Text/Secondary body and muted text, Green/Blue/Amber/
    // Error status text, Border a decorative hairline, Divider a
    // visible separator, InputBorder a control boundary.
    internal static TransferTheme SettingsPalette => Windows();

    // Shared filter for the system theme broadcasts, so every window
    // (Settings, first launch, diagnostic log, transfer center) reacts
    // to exactly the same messages. WM_SETTINGCHANGE fires for many
    // unrelated settings (wallpaper, mouse, accessibility...); only a
    // null section (broadcast to all) or "ImmersiveColorSet" (the app
    // light/dark choice) can change the palette, and filtering here
    // keeps unrelated changes from re-reading the registry in every
    // open window. WM_SYSCOLORCHANGE (high contrast / system colors)
    // and WM_THEMECHANGED (visual styles) always count.
    internal static bool IsThemeChangeMessage(in Message m)
    {
        if (m.Msg is 0x0015 or 0x031A) return true; // WM_SYSCOLORCHANGE / WM_THEMECHANGED
        if (m.Msg != 0x001A) return false;          // WM_SETTINGCHANGE
        if (m.LParam == IntPtr.Zero) return true;
        return string.Equals(
            Marshal.PtrToStringAuto(m.LParam),
            "ImmersiveColorSet",
            StringComparison.OrdinalIgnoreCase);
    }

    // Raised section card / chrome bar background.
    internal Color CardBack => Surface;

    // Text/combo/button face. Canvas on purpose: inputs sit on cards
    // (Surface) and on chrome bars (Surface), so the face reads as a
    // step down from its container in both themes, with InputBorder
    // carrying the boundary where the face meets the page itself.
    internal Color ControlBack => Canvas;

    // Control boundary (input and button outlines): at the 3:1
    // non-text floor against Canvas and Surface in both themes
    // (light 3.13/2.91:1, dark 4.74/4.04:1), unlike Border, which is
    // a decorative tint. High contrast uses WindowText.
    internal Color InputBorder => Pick(SystemColors.WindowText, 0x7c95a6, 0x7d93a5);

    // Disabled caption text. Native WinForms paints disabled text in
    // SystemColors.GrayText, which is only 3.82:1 on the dark canvas
    // and 3.26:1 on a dark card; this tone stays readable (dark
    // 6.76:1 on Canvas, 5.77:1 on Surface; light 4.99/4.64:1) while
    // still reading as muted next to Text. High contrast keeps the
    // system GrayText/Control pair.
    internal Color DisabledText => Pick(SystemColors.GrayText, 0x5f7280, 0x9fb0bc);
    internal Color DisabledBack => Pick(SystemColors.Control, 0xf4f7f9, 0x28333d);

    // Pointer-over fill for flat controls and unselected tabs; Text on
    // it is 13.2:1 light and 10.52:1 dark.
    internal Color HoverBack => Tint(true);

    // Primary action (Apply): accent fill, canvas text. Hover/pressed
    // darken the fill instead of lightening it to Fill: white text on
    // Fill (#00a571) is only 3.17:1, below the 4.5:1 floor for button
    // captions, while the darker steps stay above it in both themes
    // (light: 5.48/6.98/8.03:1 against white; dark: canvas text on the
    // mint steps is 8:1 or better). In high contrast the system
    // Highlight pair keeps the button distinguishable.
    internal Color PrimaryBack => Pick(SystemColors.Highlight, 0x00785a, 0x74e6bc);
    internal Color PrimaryHover => Pick(SystemColors.Highlight, 0x00664d, 0x5fd3a5);
    internal Color PrimaryDown => Pick(SystemColors.Highlight, 0x005c44, 0x47d6a8);
    internal Color PrimaryText => Pick(SystemColors.HighlightText, 0xffffff, 0x20272e);

    internal void StylePrimary(Button button)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.BorderColor = Contrast ? SystemColors.Highlight : PrimaryBack;
        button.FlatAppearance.MouseOverBackColor = PrimaryHover;
        button.FlatAppearance.MouseDownBackColor = PrimaryDown;
        button.BackColor = PrimaryBack;
        button.ForeColor = PrimaryText;
        button.UseVisualStyleBackColor = false;
    }

    // Settings tab strip: the hovered unselected tab lifts to the blue
    // tint with full-strength text (Secondary on the tint is 5.54:1,
    // Text 13.2:1), so hover is visible without dropping below 4.5:1.
    internal Color TabHoverBack => Tint(true);
    internal Color TabHoverText => Text;

    // WCAG contrast ratio, exposed so layout tests can pin the 4.5:1
    // floor for primary-button and tab-hover text in both themes.
    internal static double ContrastRatio(Color first, Color second)
    {
        static double Luminance(Color color)
        {
            static double Channel(int value)
            {
                double scaled = value / 255.0;
                return scaled <= 0.03928 ? scaled / 12.92 : Math.Pow((scaled + 0.055) / 1.055, 2.4);
            }

            return (0.2126 * Channel(color.R)) + (0.7152 * Channel(color.G)) + (0.0722 * Channel(color.B));
        }

        double a = Luminance(first);
        double b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int enabled, int size);

    // Immersive dark title bar. Attribute 20 is the documented
    // DWMWA_USE_IMMERSIVE_DARK_MODE from Windows 10 build 18985;
    // builds 17763-18984 only accept the undocumented 19. Any failure
    // (old Windows, no DWM) is silent: the title bar simply keeps the
    // system color, which high contrast also prefers (Dark is false
    // there, so this actively clears a stale dark title).
    internal void ApplyTitle(Control window)
    {
        if (!window.IsHandleCreated || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;
        int dark = Dark ? 1 : 0;
        try
        {
            int attribute = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18985) ? 20 : 19;
            if (DwmSetWindowAttribute(window.Handle, attribute, ref dark, sizeof(int)) != 0 && attribute == 20)
            {
                DwmSetWindowAttribute(window.Handle, 19, ref dark, sizeof(int));
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string subAppName, string subIdList);

    // The uxtheme class that makes a native control paint its own
    // parts (combo dropdown button and list, edit border and
    // scrollbar, check/radio glyph, tab body, scrollbars) for this
    // palette, or null for controls WinForms paints itself. Windows
    // has no supported WinForms dark mode; the DarkMode_* classes are
    // what Explorer itself uses, and every failure below is silent so
    // an unknown class degrades to the light native look, never to a
    // broken control. High contrast disables theming for the control
    // ("", ""), which is exactly the classic rendering HC expects.
    internal string NativeThemeClass(Control control) => control switch
    {
        ComboBox or TextBox => Contrast ? string.Empty : Dark ? "DarkMode_CFD" : "CFD",
        CheckBox or RadioButton or TabControl or TabPage or GroupBox or Panel =>
            Contrast ? string.Empty : Dark ? "DarkMode_Explorer" : "Explorer",
        _ => null,
    };

    // Controls themed before their HWND exists (every ApplyTheme call
    // from a form constructor) used to no-op here, leaving native
    // scrollbars/dropdowns light on first open in dark mode. Hook
    // HandleCreated once per control -- the same ConditionalWeakTable
    // pattern as UiTokens.ApplyRoundedCorners -- so first creation and
    // DPI-driven recreation reapply the then-current palette (the hook
    // reads SettingsPalette at fire time, so theme switches and the
    // high-contrast classic path stay correct without re-subscribing).
    private static readonly ConditionalWeakTable<Control, object> NativeThemeHooked = new();

    internal void ApplyNativeTheme(Control control)
    {
        if (control == null || NativeThemeClass(control) == null || !OperatingSystem.IsWindows()) return;
        if (!NativeThemeHooked.TryGetValue(control, out _))
        {
            NativeThemeHooked.Add(control, new object());
            control.HandleCreated += (_, _) =>
            {
                if (!control.IsDisposed) SettingsPalette.ApplyNativeTheme(control);
            };
        }

        if (!control.IsHandleCreated) return;
        string themeClass = NativeThemeClass(control);
        try
        {
            SetWindowTheme(control.Handle, themeClass, themeClass.Length == 0 ? string.Empty : null);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }
}

// Shared design tokens for the Settings window (and, by reuse, the
// transfer windows): one spacing scale, one page margin, one radius per
// control kind and one button height, so pages stop drifting apart.
// Colors live on TransferTheme; these are the geometry/type tokens.
internal static class UiTokens
{
    internal const int Space4 = 4;
    internal const int Space8 = 8;
    internal const int Space12 = 12;
    internal const int Space16 = 16;
    internal const int PageMargin = Space12;
    internal const int CardRadius = 8;
    internal const int ButtonRadius = 6;
    internal const int BoxRadius = 4;
    internal const int ButtonHeight = 30;
    internal const int SmallButtonHeight = 28;

    // Segoe UI 9 for Latin text, Microsoft YaHei UI 9 when the UI is in
    // Chinese (Segoe UI has no CJK glyphs and would fall back through
    // font linking anyway; naming YaHei UI keeps metrics predictable).
    // A larger size already on the control (text scaling in tests, a
    // bigger system font) is preserved, never shrunk back to 9.
    internal static Font DefaultFont(bool chinese, float minimumSize = 9f)
    {
        float size = Math.Max(9f, minimumSize);
        string preferred = chinese ? "Microsoft YaHei UI" : "Segoe UI";
        string fallback = chinese ? "Segoe UI" : "Microsoft YaHei UI";
        foreach (string name in new[] { preferred, fallback })
        {
            if (FontFamily.Families.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                return new Font(name, size);
            }
        }

        return new Font(SystemFonts.MessageBoxFont.FontFamily, size);
    }

    internal static GraphicsPath RoundedPath(Rectangle bounds, int radius)
    {
        int diameter = Math.Max(1, Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height)));
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    // WinForms has no corner-radius property; clipping the control
    // region is the smallest honest implementation. Cards (8) and
    // buttons (6) clip cleanly. Inputs (4) clip too: the native
    // border's straight runs survive and only the extreme corner
    // pixels go, which reads as the rounded corner against the card
    // behind it; the caret and text inset are never inside the cut.
    // High contrast keeps square native corners (a clipped focus or
    // border corner is a real loss there), so the region is cleared
    // instead. The region follows the control size, including DPI
    // rescaling, and the previous region is disposed on every swap
    // so resizes do not leak GDI objects.
    //
    // Idempotent per control: theme re-application walks every
    // control again, and stacking another SizeChanged handler each
    // time would multiply the region churn. The weak table also
    // forgets disposed controls without a subscription to clean up.
    private sealed class RoundedState
    {
        internal int Radius;
    }

    private static readonly ConditionalWeakTable<Control, RoundedState> RoundedControls = new();

    internal static void ApplyRoundedCorners(Control control, int radius)
    {
        if (RoundedControls.TryGetValue(control, out var existing))
        {
            existing.Radius = radius;
            ApplyRoundedRegion(control, existing);
            return;
        }

        var state = new RoundedState { Radius = radius };
        RoundedControls.Add(control, state);
        control.SizeChanged += (_, _) => ApplyRoundedRegion(control, state);
        control.HandleCreated += (_, _) => ApplyRoundedRegion(control, state);
        ApplyRoundedRegion(control, state);
    }

    private static void ApplyRoundedRegion(Control control, RoundedState state)
    {
        if (control.IsDisposed)
        {
            return;
        }

        if (SystemInformation.HighContrast)
        {
            var previous = control.Region;
            if (previous != null)
            {
                control.Region = null;
                previous.Dispose();
            }

            return;
        }

        if (control.Width <= 0 || control.Height <= 0)
        {
            return;
        }

        int scaled = Math.Max(1, control.LogicalToDeviceUnits(state.Radius));
        using var path = RoundedPath(new Rectangle(0, 0, control.Width, control.Height), scaled);
        var old = control.Region;
        control.Region = new Region(path);
        old?.Dispose();
    }

    // Rounded card border for containers that paint their own edge
    // (section stacks, group boxes): the region clip alone would cut
    // the corner without drawing the arc, so the arc is stroked here.
    // Bounds are the border rectangle; the stroke is one device pixel
    // at every scale, like the divider lines.
    internal static void DrawRoundedBorder(
        Control control, Graphics graphics, Rectangle bounds, int radius, Color color)
    {
        if (bounds.Width <= 1 || bounds.Height <= 1)
        {
            return;
        }

        int scaled = Math.Max(1, control.LogicalToDeviceUnits(radius));
        var stroke = new Rectangle(bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
        using var path = RoundedPath(stroke, scaled);
        using var pen = new Pen(color);
        var previous = graphics.SmoothingMode;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        try
        {
            graphics.DrawPath(pen, path);
        }
        finally
        {
            graphics.SmoothingMode = previous;
        }
    }
}

internal sealed class ClearTransfersDialog : System.Windows.Forms.Form
{
    private readonly Label title;
    private readonly Label message;
    private readonly FlowLayoutPanel buttons;

    internal ClearTransfersDialog()
    {
        Text = UiLanguage.Text("File Transfers");
        Font = UiTokens.DefaultFont(UiLanguage.Language == UiLanguage.Chinese, Font.SizeInPoints);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = ShowIcon = MinimizeBox = MaximizeBox = false;
        var palette = TransferTheme.Windows();
        BackColor = palette.Canvas;
        ForeColor = palette.Text;
        HandleCreated += (_, _) => palette.ApplyTitle(this);
        // Center every row explicitly in OnLayout. A TableLayoutPanel here
        // sized itself to its widest row and anchored that block at the
        // left edge, so when font/DPI scaling widened the dialog the
        // title sat at x=2 instead of the middle of the client area.
        var titleFont = new Font(Font, FontStyle.Bold);
        title = new Label
        {
            Text = UiLanguage.Text("Clear finished transfers?"), AutoSize = true,
            Font = titleFont, Margin = Padding.Empty
        };
        title.Disposed += (_, _) => titleFont.Dispose();
        message = new Label
        {
            Text = UiLanguage.Text("This removes finished transfers from the list.\nYour files and active transfers stay in place."),
            ForeColor = palette.Secondary, TextAlign = ContentAlignment.MiddleCenter, AutoSize = true,
            Margin = Padding.Empty
        };
        buttons = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = Padding.Empty, WrapContents = false
        };
        Button Add(string text, DialogResult result)
        {
            var button = new Button { Text = UiLanguage.Text(text), AutoSize = true, DialogResult = result, Padding = new Padding(12, 4, 12, 4), Margin = new Padding(5, 0, 5, 0) };
            palette.Style(button);
            buttons.Controls.Add(button);
            return button;
        }
        Disposed += (_, _) => Font.Dispose();
        var cancel = Add("Cancel", DialogResult.Cancel);
        var clear = Add("Clear finished", DialogResult.OK);
        clear.ForeColor = palette.Blue;
        CancelButton = cancel;
        ActiveControl = null;
        Controls.Add(title);
        Controls.Add(message);
        Controls.Add(buttons);
        int contentWidth = Math.Max(title.PreferredWidth,
            Math.Max(message.PreferredWidth, buttons.PreferredSize.Width));
        int contentHeight = title.PreferredHeight + 14 + message.PreferredHeight + 18
            + buttons.PreferredSize.Height;
        ClientSize = new Size(contentWidth + 48, contentHeight + 34);
        PerformLayout();
        Shown += (_, _) => cancel.Focus();
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        // Layout also runs while the constructor is still setting the
        // form's own properties, before these fields are assigned.
        if (title == null || message == null || buttons == null)
        {
            return;
        }

        int y = 17;
        int titleWidth = Math.Max(title.Width, title.PreferredWidth);
        title.Location = new Point(Math.Max(0, (ClientSize.Width - titleWidth) / 2), y);
        y += title.Height + 14;
        int messageWidth = Math.Max(message.Width, message.PreferredWidth);
        message.Location = new Point(Math.Max(0, (ClientSize.Width - messageWidth) / 2), y);
        y += message.Height + 18;
        int buttonsWidth = Math.Max(buttons.Width, buttons.PreferredSize.Width);
        buttons.Location = new Point(Math.Max(0, (ClientSize.Width - buttonsWidth) / 2), y);
    }
}

// The direction line is decoration. Its full text is also exposed to readers.
internal sealed class TransferRoute : Control
{
    private string from, to, caption;
    private TransferTheme theme;
    private Color accent;
    internal TransferRoute()
    {
        DoubleBuffered = true;
        TabStop = false;
        AccessibleRole = AccessibleRole.StaticText;
        SetStyle(ControlStyles.ResizeRedraw, true);
    }

    internal void Display(string peer, bool sending, string counts, TransferTheme palette)
    {
        var next = UiLanguage.Text(sending ? "Outgoing" : "Incoming") + "  ·  " + counts + "  →";
        string a = sending ? UiLanguage.Text("This PC") : peer, b = sending ? peer : UiLanguage.Text("This PC");
        if (caption == next && from == a && to == b && theme == palette) return;
        from = a; to = b; caption = next; theme = palette;
        accent = sending ? palette.Blue : palette.Green;
        AccessibleName = UiLanguage.Format("{0} to {1}, {2}", from, to, caption);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (caption == null) return;
        var g = e.Graphics;
        int U(int units) => LogicalToDeviceUnits(units);
        using var bold = new Font(Font, FontStyle.Bold);
        var flags = TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        int gap = U(7), mid = Height / 2;
        int cap = Math.Min(Width / 2, TextRenderer.MeasureText(caption, Font).Width);
        int room = Math.Max(0, (Width - cap) / 2 - 2 * gap);
        using var divider = new Pen(theme.Border);
        using var line = new Pen(theme.Text, Math.Max(1, U(1)));
        void Device(string text, bool right)
        {
            int icon = U(17);
            int w = Math.Min(room, icon + gap + TextRenderer.MeasureText(text, bold).Width);
            int x = right ? Width - w : 0;
            g.DrawRectangle(line, x + 1, mid - U(7), icon - 2, U(11));
            g.DrawLine(line, x + icon / 2, mid + U(4), x + icon / 2, mid + U(7));
            g.DrawLine(line, x + icon / 4, mid + U(7), x + icon * 3 / 4, mid + U(7));
            TextRenderer.DrawText(g, text, bold, new Rectangle(x + icon + gap, 0, Math.Max(0, w - icon - gap), Height), theme.Text, flags);
            int edge = (Width - cap) / 2 - gap;
            if (right) g.DrawLine(divider, Width - edge, mid, x - gap, mid);
            else g.DrawLine(divider, w + gap, mid, edge, mid);
        }
        Device(from, false);
        Device(to, true);
        TextRenderer.DrawText(g, caption, Font, new Rectangle((Width - cap) / 2, 0, cap, Height), accent, flags | TextFormatFlags.HorizontalCenter);
    }
}

internal sealed class TransferMeter : ProgressBar
{
    private Color fill, track, border;
    internal TransferMeter()
    {
        Maximum = 1000;
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
    }
    protected override CreateParams CreateParams
    {
        get
        {
            var style = base.CreateParams;
            // The native progress control reserves a sunken border. Keep
            // all rows of pixels available for the flat progress rail.
            style.Style &= ~0x00800000; // WS_BORDER
            style.ExStyle &= ~(0x200 | 0x20000); // WS_EX_CLIENTEDGE | WS_EX_STATICEDGE
            return style;
        }
    }

    internal void PaintValue(int value, Color color, TransferTheme palette)
    {
        // High contrast: a Window track outlined in WindowText, so the
        // Highlight fill and the remaining track are both visible. Other
        // themes keep the flat border-colored rail.
        Color nextTrack = palette.Contrast ? SystemColors.Window : palette.Border;
        Color nextBorder = palette.Contrast ? SystemColors.WindowText : Color.Empty;
        if (fill == color && track == nextTrack && border == nextBorder && Value == value) return;
        fill = color; track = nextTrack; border = nextBorder;
        Value = value;
        Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(track);
        int inset = border.IsEmpty ? 0 : 1;
        using var brush = new SolidBrush(fill);
        e.Graphics.FillRectangle(brush, inset, inset,
            Math.Max(0, (Width - inset * 2) * Value / Maximum), Math.Max(0, Height - inset * 2));
        if (!border.IsEmpty && Width > 1 && Height > 1)
        {
            using var pen = new Pen(border);
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        }
    }
}
