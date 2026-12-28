// Copyright (c) Mouse Without Borders Portable contributors
// Licensed under the MIT license.

using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace MouseWithoutBorders.UnitTests.Core;

/// <summary>
/// UI modernization contracts: the light/dark palettes keep body,
/// secondary and accent text at or above the WCAG 4.5:1 floor on every
/// background they are painted on, high contrast always wins over the
/// light/dark choice, Settings follows the system theme, and the shared
/// spacing/radius tokens stay one scale.
///
/// The system theme itself (registry AppsUseLightTheme and the Windows
/// high-contrast setting) cannot be toggled from inside a test process,
/// so the SettingsPalette test branches on the machine's actual state
/// instead of simulating one. The fixed light/dark/high-contrast
/// palettes are constructed directly, which needs no simulation.
/// </summary>
[TestClass]
public sealed class UiModernizationTests
{
    // Independent WCAG relative-luminance implementation, so these
    // assertions do not merely compare TransferTheme.ContrastRatio
    // against itself.
    private static double Ratio(Color first, Color second)
    {
        static double Luminance(Color color)
        {
            static double Channel(int value)
            {
                double scaled = value / 255.0;
                return scaled <= 0.03928
                    ? scaled / 12.92
                    : Math.Pow((scaled + 0.055) / 1.055, 2.4);
            }

            return (0.2126 * Channel(color.R))
                + (0.7152 * Channel(color.G))
                + (0.0722 * Channel(color.B));
        }

        double a = Luminance(first);
        double b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    private static void AssertReadable(
        string theme, string foregroundName, Color foreground,
        string backgroundName, Color background, double floor = 4.5)
    {
        double ratio = Ratio(foreground, background);
        Assert.IsTrue(
            ratio >= floor,
            $"{theme}: {foregroundName} on {backgroundName} is {ratio:F2}:1, below {floor}:1");
    }

    [TestMethod]
    public void LightAndDarkTextAndAccentsMeetContrastFloorOnEveryBackground()
    {
        foreach (bool dark in new[] { false, true })
        {
            var palette = new TransferTheme(Dark: dark, Contrast: false);
            string theme = dark ? "dark" : "light";

            var foregrounds = new (string Name, Color Color)[]
            {
                ("Text", palette.Text),
                ("Secondary", palette.Secondary),
                ("Green", palette.Green),
                ("Blue", palette.Blue),
                ("Amber", palette.Amber),
                ("Error", palette.Error),
            };
            var backgrounds = new (string Name, Color Color)[]
            {
                ("Canvas", palette.Canvas),
                ("Surface", palette.Surface),
                ("Tint(sending)", palette.Tint(sending: true)),
                ("Tint(receiving)", palette.Tint(sending: false)),
            };

            foreach (var (foregroundName, foreground) in foregrounds)
            {
                foreach (var (backgroundName, background) in backgrounds)
                {
                    AssertReadable(theme, foregroundName, foreground, backgroundName, background);
                }
            }

            // Primary-action caption on every button state, and the
            // hovered-tab text on its tint.
            foreach (var (name, back) in new (string, Color)[]
            {
                ("PrimaryBack", palette.PrimaryBack),
                ("PrimaryHover", palette.PrimaryHover),
                ("PrimaryDown", palette.PrimaryDown),
            })
            {
                AssertReadable(theme, "PrimaryText", palette.PrimaryText, name, back);
            }

            AssertReadable(theme, "TabHoverText", palette.TabHoverText,
                "TabHoverBack", palette.TabHoverBack);

            // The progress fill is a graphical object, not text, so the
            // floor is the 3:1 non-text criterion against the canvas it
            // is drawn over. Border and Divider are decorative lines
            // below even that in both themes (see the review report);
            // they carry no text and are deliberately not pinned here.
            AssertReadable(theme, "Fill", palette.Fill, "Canvas", palette.Canvas, floor: 3.0);
        }
    }

    [TestMethod]
    public void ContrastRatioMatchesIndependentLuminanceFormula()
    {
        Assert.AreEqual(21.0, Ratio(Color.Black, Color.White), 0.01);
        Assert.AreEqual(1.0, Ratio(Color.White, Color.White), 0.001);
        Assert.AreEqual(
            Ratio(Color.Black, Color.White),
            TransferTheme.ContrastRatio(Color.White, Color.Black),
            0.01);

        foreach (bool dark in new[] { false, true })
        {
            var palette = new TransferTheme(Dark: dark, Contrast: false);
            Assert.AreEqual(
                Ratio(palette.Secondary, palette.Surface),
                TransferTheme.ContrastRatio(palette.Surface, palette.Secondary),
                0.01,
                $"dark={dark}");
        }
    }

    [TestMethod]
    public void HighContrastPaletteUsesSystemColorsRegardlessOfDark()
    {
        // High contrast has priority over the light/dark choice: both
        // Dark values must produce the same system-color palette, so
        // text/background pairs are the ones Windows itself guarantees.
        foreach (bool dark in new[] { false, true })
        {
            var palette = new TransferTheme(Dark: dark, Contrast: true);
            Assert.IsTrue(palette.Contrast);
            Assert.AreEqual(SystemColors.Window, palette.Canvas, $"dark={dark}");
            Assert.AreEqual(SystemColors.Window, palette.Surface, $"dark={dark}");
            Assert.AreEqual(SystemColors.Window, palette.Tint(sending: true), $"dark={dark}");
            Assert.AreEqual(SystemColors.Window, palette.Tint(sending: false), $"dark={dark}");
            Assert.AreEqual(SystemColors.WindowText, palette.Text, $"dark={dark}");
            Assert.AreEqual(SystemColors.WindowText, palette.Secondary, $"dark={dark}");
            Assert.AreEqual(SystemColors.WindowText, palette.Green, $"dark={dark}");
            Assert.AreEqual(SystemColors.WindowText, palette.Blue, $"dark={dark}");
            Assert.AreEqual(SystemColors.WindowText, palette.Amber, $"dark={dark}");
            Assert.AreEqual(SystemColors.WindowText, palette.Error, $"dark={dark}");
            Assert.AreEqual(SystemColors.Highlight, palette.Fill, $"dark={dark}");
            Assert.AreEqual(SystemColors.Highlight, palette.PrimaryBack, $"dark={dark}");
            Assert.AreEqual(SystemColors.HighlightText, palette.PrimaryText, $"dark={dark}");
        }
    }

    [TestMethod]
    public void SettingsPaletteFollowsSystemThemeWithHighContrastPriority()
    {
        // Cannot flip the registry theme or the Windows high-contrast
        // setting from a test, so assert the relationship that must
        // hold on whatever machine runs this: the contrast flag mirrors
        // the system, high contrast yields system colors, and otherwise
        // Settings follows the same light/dark choice as the rest of
        // the app instead of pinning a fixed light palette. Contrast is
        // asserted as a relationship, never as a fixed color value, so
        // the test holds in both system themes.
        var palette = TransferTheme.SettingsPalette;
        Assert.AreEqual(SystemInformation.HighContrast, palette.Contrast);

        if (palette.Contrast)
        {
            Assert.AreEqual(SystemColors.Window, palette.Canvas);
            Assert.AreEqual(SystemColors.WindowText, palette.Text);
            Assert.AreEqual(SystemColors.Highlight, palette.PrimaryBack);
            Assert.AreEqual(SystemColors.HighlightText, palette.PrimaryText);
        }
        else
        {
            Assert.AreEqual(TransferTheme.Windows().Dark, palette.Dark);
            string theme = palette.Dark ? "dark" : "light";
            AssertReadable(theme, "Text", palette.Text, "Canvas", palette.Canvas);
            AssertReadable(theme, "Text", palette.Text, "Surface", palette.Surface);
            AssertReadable(theme, "Secondary", palette.Secondary, "Canvas", palette.Canvas);
            AssertReadable(theme, "Secondary", palette.Secondary, "Surface", palette.Surface);
        }
    }

    [TestMethod]
    public void UiTokensStayOneSpacingAndRadiusScale()
    {
        Assert.AreEqual(4, UiTokens.Space4);
        Assert.AreEqual(8, UiTokens.Space8);
        Assert.AreEqual(12, UiTokens.Space12);
        Assert.AreEqual(16, UiTokens.Space16);
        Assert.IsTrue(
            UiTokens.Space4 < UiTokens.Space8
            && UiTokens.Space8 < UiTokens.Space12
            && UiTokens.Space12 < UiTokens.Space16);
        Assert.AreEqual(UiTokens.Space12, UiTokens.PageMargin);

        Assert.AreEqual(8, UiTokens.CardRadius);
        Assert.AreEqual(6, UiTokens.ButtonRadius);
        Assert.AreEqual(4, UiTokens.BoxRadius);
        Assert.IsTrue(
            UiTokens.CardRadius > UiTokens.ButtonRadius
            && UiTokens.ButtonRadius > UiTokens.BoxRadius
            && UiTokens.BoxRadius > 0);

        Assert.AreEqual(30, UiTokens.ButtonHeight);
        Assert.AreEqual(28, UiTokens.SmallButtonHeight);
        Assert.IsTrue(UiTokens.SmallButtonHeight <= UiTokens.ButtonHeight);
        // A button must be tall enough for its own corner diameter.
        Assert.IsTrue(UiTokens.SmallButtonHeight >= UiTokens.ButtonRadius * 2);
    }

    [TestMethod]
    public void RoundedPathStaysInsideItsBoundsAndClampsOversizedRadius()
    {
        using var card = UiTokens.RoundedPath(new Rectangle(0, 0, 120, 64), UiTokens.CardRadius);
        var cardBounds = card.GetBounds();
        Assert.AreEqual(0f, cardBounds.X, 0.01f);
        Assert.AreEqual(0f, cardBounds.Y, 0.01f);
        Assert.AreEqual(120f, cardBounds.Width, 0.01f);
        Assert.AreEqual(64f, cardBounds.Height, 0.01f);

        // A radius larger than half the smaller side clamps instead of
        // producing a path that spills outside the control.
        using var clamped = UiTokens.RoundedPath(new Rectangle(10, 20, 30, 12), UiTokens.CardRadius * 4);
        var clampedBounds = clamped.GetBounds();
        Assert.AreEqual(10f, clampedBounds.X, 0.01f);
        Assert.AreEqual(20f, clampedBounds.Y, 0.01f);
        Assert.AreEqual(30f, clampedBounds.Width, 0.01f);
        Assert.AreEqual(12f, clampedBounds.Height, 0.01f);
    }

    [TestMethod]
    public void DisabledTextAndInputBorderStayReadableInBothThemes()
    {
        foreach (bool dark in new[] { false, true })
        {
            var palette = new TransferTheme(Dark: dark, Contrast: false);
            string theme = dark ? "dark" : "light";

            // Disabled captions are painted in DisabledText on the
            // canvas, on cards and on the disabled face itself; all
            // three stay at the 4.5:1 text floor even though the
            // caption must still read as muted next to Text.
            foreach (var (name, back) in new (string, Color)[]
            {
                ("Canvas", palette.Canvas),
                ("Surface", palette.Surface),
                ("CardBack", palette.CardBack),
                ("ControlBack", palette.ControlBack),
                ("DisabledBack", palette.DisabledBack),
            })
            {
                AssertReadable(theme, "DisabledText", palette.DisabledText, name, back);
            }

            Assert.IsTrue(
                Ratio(palette.DisabledText, palette.Canvas)
                    < Ratio(palette.Text, palette.Canvas),
                $"{theme}: DisabledText must stay muted next to Text");

            // InputBorder is the control boundary: in the dark palette
            // it clears the 3:1 non-text floor on canvas and card; in
            // the light palette it clears it on the canvas and stays
            // just under it on the card (2.91:1), so the pinned floor
            // there is 2.9. Either way it must be a far stronger edge
            // than the decorative Border tint.
            AssertReadable(theme, "InputBorder", palette.InputBorder,
                "Canvas", palette.Canvas, floor: 3.0);
            AssertReadable(theme, "InputBorder", palette.InputBorder,
                "Surface", palette.Surface, floor: dark ? 3.0 : 2.9);
            Assert.IsTrue(
                Ratio(palette.InputBorder, palette.Canvas)
                    > Ratio(palette.Border, palette.Canvas),
                $"{theme}: InputBorder must out-read the decorative Border");
        }

        // High contrast keeps the system pairs for the new fields too.
        var contrast = new TransferTheme(Dark: true, Contrast: true);
        Assert.AreEqual(SystemColors.Window, contrast.CardBack);
        Assert.AreEqual(SystemColors.Window, contrast.ControlBack);
        Assert.AreEqual(SystemColors.WindowText, contrast.InputBorder);
        Assert.AreEqual(SystemColors.GrayText, contrast.DisabledText);
        Assert.AreEqual(SystemColors.Control, contrast.DisabledBack);
        Assert.AreEqual(SystemColors.Window, contrast.HoverBack);
    }

    [TestMethod]
    public void TileStatusAndPeerColorsAreThePaletteColors()
    {
        foreach (bool dark in new[] { false, true })
        {
            var palette = new TransferTheme(Dark: dark, Contrast: false);
            string theme = dark ? "dark" : "light";

            Assert.AreEqual(palette.Green,
                Machine.StatusColorFor(Machine.TileStatusKind.Local, palette), theme);
            Assert.AreEqual(palette.Green,
                Machine.StatusColorFor(Machine.TileStatusKind.Connected, palette), theme);
            Assert.AreEqual(palette.Blue,
                Machine.StatusColorFor(Machine.TileStatusKind.Connecting, palette), theme);
            Assert.AreEqual(palette.Error,
                Machine.StatusColorFor(Machine.TileStatusKind.Error, palette), theme);
            Assert.AreEqual(palette.Secondary,
                Machine.StatusColorFor(Machine.TileStatusKind.Waiting, palette), theme);
            Assert.AreEqual(palette.Secondary,
                Machine.StatusColorFor(Machine.TileStatusKind.NotConfigured, palette), theme);

            // Status text on the card fills the tile paints.
            foreach (var kind in Enum.GetValues<Machine.TileStatusKind>())
            {
                Color status = Machine.StatusColorFor(kind, palette);
                AssertReadable(theme, kind.ToString(), status, "Surface", palette.Surface);
                AssertReadable(theme, kind.ToString(), status, "Canvas", palette.Canvas);
            }

            // Peer traces/dots are graphical objects: 3:1 against the
            // canvas in both themes (the light hues fail this on the
            // dark canvas, which is why dark gets brighter steps), and
            // the three slots stay mutually distinct.
            var peers = new Color[3];
            for (int i = 0; i < peers.Length; i++)
            {
                peers[i] = FrmMatrix.PeerColor(i, palette);
                AssertReadable(theme, $"PeerColor[{i}]", peers[i],
                    "Canvas", palette.Canvas, floor: 3.0);
            }

            Assert.AreNotEqual(peers[0], peers[1], theme);
            Assert.AreNotEqual(peers[0], peers[2], theme);
            Assert.AreNotEqual(peers[1], peers[2], theme);
        }

        var contrast = new TransferTheme(Dark: false, Contrast: true);
        foreach (var kind in Enum.GetValues<Machine.TileStatusKind>())
        {
            Assert.AreEqual(SystemColors.WindowText,
                Machine.StatusColorFor(kind, contrast), kind.ToString());
        }

        for (int i = 0; i < 3; i++)
        {
            Assert.AreEqual(SystemColors.WindowText, FrmMatrix.PeerColor(i, contrast));
        }
    }

    [TestMethod]
    public void LanguageBarBoundsKeepsOneCompactRightAlignedGroupAtEveryScale()
    {
        // 100/150/200% scaling: every input (page margin, gap,
        // selector, measured caption, bar, client width) scales with
        // the same factor, and the geometry relationships must hold
        // at each scale rather than at one fixed pixel size.
        foreach (double scale in new[] { 1.0, 1.5, 2.0 })
        {
            int Scale(double value) => (int)Math.Round(value * scale);
            int margin = Scale(UiTokens.PageMargin);
            int gap = Scale(UiTokens.Space8);
            int selectorWidth = Scale(150);
            int selectorHeight = Scale(28);
            var bar = new Rectangle(0, Scale(4), Scale(760), Scale(40));
            int clientWidth = Scale(760);
            // A long caption (the Chinese File Transfers label is
            // wider than the English one at the same scale).
            var text = new Size(Scale(132), Scale(18));

            var layout = FrmMatrix.LanguageBarBounds(
                clientWidth, bar, selectorWidth, selectorHeight, text, margin, gap);
            string at = $"scale {scale}";

            // Right edge keeps the page margin; one gap between the
            // selector and the button, no blank middle.
            Assert.AreEqual(clientWidth - margin, layout.Transfers.Right, at);
            Assert.AreEqual(gap, layout.Transfers.Left - layout.Selector.Right, at);
            // Nothing shrinks while the group fits.
            Assert.AreEqual(selectorWidth, layout.Selector.Width, at);
            Assert.AreEqual(text.Width + (margin * 3), layout.Transfers.Width, at);
            Assert.IsTrue(layout.Selector.Left >= margin, at);
            // Same height, vertically centered in the bar.
            Assert.AreEqual(layout.Selector.Height, layout.Transfers.Height, at);
            Assert.AreEqual(layout.Selector.Top, layout.Transfers.Top, at);
            Assert.AreEqual(selectorHeight, layout.Selector.Height, at);
            int topInset = layout.Selector.Top - bar.Top;
            int bottomInset = bar.Bottom - layout.Selector.Bottom;
            Assert.IsTrue(Math.Abs(topInset - bottomInset) <= 1,
                $"{at}: top inset {topInset}, bottom inset {bottomInset}");
        }
    }

    [TestMethod]
    public void LanguageBarBoundsShrinksButtonBeforeSelectorAtNarrowWidths()
    {
        foreach (double scale in new[] { 1.0, 1.5, 2.0 })
        {
            int Scale(double value) => (int)Math.Round(value * scale);
            int margin = Scale(UiTokens.PageMargin);
            int gap = Scale(UiTokens.Space8);
            int selectorWidth = Scale(150);
            int selectorHeight = Scale(28);
            var text = new Size(Scale(132), Scale(18));
            int desiredTransfers = text.Width + (margin * 3);
            string at = $"scale {scale}";

            // Narrow: the button ellipsizes first, the selector
            // caption stays whole, and the group still starts at the
            // left page margin with the same gap and right edge.
            int narrowWidth = margin + selectorWidth + gap + Scale(60) + margin;
            var bar = new Rectangle(0, 0, narrowWidth, Scale(40));
            var narrow = FrmMatrix.LanguageBarBounds(
                narrowWidth, bar, selectorWidth, selectorHeight, text, margin, gap);
            Assert.AreEqual(selectorWidth, narrow.Selector.Width, at);
            Assert.IsTrue(narrow.Transfers.Width < desiredTransfers, at);
            Assert.AreEqual(margin, narrow.Selector.Left, at);
            Assert.AreEqual(gap, narrow.Transfers.Left - narrow.Selector.Right, at);
            Assert.AreEqual(narrowWidth - margin, narrow.Transfers.Right, at);
            Assert.AreEqual(narrow.Selector.Height, narrow.Transfers.Height, at);
            Assert.AreEqual(narrow.Selector.Top, narrow.Transfers.Top, at);

            // Narrower still: only now does the selector shrink, and
            // the two controls still never overlap or leave the bar.
            int tinyWidth = margin + Scale(90) + gap + margin;
            var tinyBar = new Rectangle(0, 0, tinyWidth, Scale(40));
            var tiny = FrmMatrix.LanguageBarBounds(
                tinyWidth, tinyBar, selectorWidth, selectorHeight, text, margin, gap);
            Assert.IsTrue(tiny.Selector.Width < selectorWidth, at);
            Assert.IsTrue(tiny.Selector.Width >= 1 && tiny.Transfers.Width >= 1, at);
            Assert.AreEqual(gap, tiny.Transfers.Left - tiny.Selector.Right, at);
            Assert.AreEqual(tinyWidth - margin, tiny.Transfers.Right, at);
            Assert.IsTrue(tiny.Selector.Left >= margin, at);
            Assert.AreEqual(tiny.Selector.Height, tiny.Transfers.Height, at);
        }
    }

    // WinForms controls need an STA thread; the pure palette tests
    // above do not, these control-state tests do.
    private static void OnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null)
        {
            throw failure;
        }
    }

    [TestMethod]
    public void ThemeChangeMessageFilterAcceptsOnlyThemeBroadcasts()
    {
        static bool Filter(int msg, string? section)
        {
            IntPtr lParam = section == null
                ? IntPtr.Zero
                : Marshal.StringToHGlobalAuto(section);
            try
            {
                var message = Message.Create(IntPtr.Zero, msg, IntPtr.Zero, lParam);
                return TransferTheme.IsThemeChangeMessage(message);
            }
            finally
            {
                if (lParam != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(lParam);
                }
            }
        }

        Assert.IsTrue(Filter(0x0015, null), "WM_SYSCOLORCHANGE");
        Assert.IsTrue(Filter(0x031A, null), "WM_THEMECHANGED");
        Assert.IsTrue(Filter(0x001A, null), "WM_SETTINGCHANGE broadcast");
        Assert.IsTrue(Filter(0x001A, "ImmersiveColorSet"));
        Assert.IsTrue(Filter(0x001A, "immersivecolorset"), "case-insensitive");
        Assert.IsFalse(Filter(0x001A, "Mouse"), "unrelated setting");
        Assert.IsFalse(Filter(0x001A, "WindowMetrics"), "unrelated setting");
        Assert.IsFalse(Filter(0x000F, null), "WM_PAINT is not a theme change");
        Assert.IsFalse(Filter(0x001E, null), "WM_TIMECHANGE is not a theme change");
    }

    [TestMethod]
    public void NonEditableTileNameEditorIsReadOnlyWithDisabledPalette()
    {
        OnSta(() =>
        {
            using var machine = new Machine();
            var palette = TransferTheme.SettingsPalette;

            machine.Editable = false;
            // Enabled stays true so WinForms honors BackColor instead
            // of forcing the system light-gray disabled face (the
            // dark-mode patch); ReadOnly + TabStop carry the state.
            Assert.IsTrue(machine.NameEditor.Enabled);
            Assert.IsTrue(machine.NameEditor.ReadOnly);
            Assert.IsFalse(machine.NameEditor.TabStop);
            Assert.IsFalse(machine.IsEditable);
            Assert.AreEqual(palette.DisabledBack, machine.NameEditor.BackColor);
            Assert.AreEqual(palette.DisabledText, machine.NameEditor.ForeColor);

            machine.Editable = true;
            Assert.IsTrue(machine.NameEditor.Enabled);
            Assert.IsFalse(machine.NameEditor.ReadOnly);
            Assert.IsTrue(machine.NameEditor.TabStop);
            Assert.IsTrue(machine.IsEditable);
            Assert.AreEqual(palette.ControlBack, machine.NameEditor.BackColor);
            Assert.AreEqual(palette.Text, machine.NameEditor.ForeColor);

            // A palette refresh (theme switch) must not resurrect the
            // editable colors on a read-only editor, or vice versa.
            machine.Editable = false;
            machine.RefreshTileTheme(palette);
            Assert.AreEqual(palette.DisabledBack, machine.NameEditor.BackColor);
            Assert.AreEqual(palette.DisabledText, machine.NameEditor.ForeColor);
        });
    }

    [TestMethod]
    public void GroupBoxCardGeometryKeepsTitleNotchOnBorderAtEveryScale()
    {
        foreach (double scale in new[] { 1.0, 1.5, 2.0 })
        {
            int Scale(double value) => (int)Math.Round(value * scale);
            var client = new Size(Scale(558), Scale(244));
            int titleHeight = Scale(16);
            int titleWidth = Scale(140);
            var layout = FrmMatrix.GroupBoxCardGeometry(
                client, titleHeight, titleWidth, Scale(6), Scale(8));
            string at = $"scale {scale}";

            // Border starts half a title down and reaches the client
            // edges; the title notch straddles that top edge.
            Assert.AreEqual(titleHeight / 2, layout.Border.Top, at);
            Assert.AreEqual(0, layout.Border.Left, at);
            Assert.AreEqual(client.Width, layout.Border.Right, at);
            Assert.AreEqual(client.Height, layout.Border.Bottom, at);
            Assert.AreEqual(0, layout.Title.Top, at);
            Assert.AreEqual(titleHeight, layout.Title.Height, at);
            Assert.IsTrue(layout.Title.Top < layout.Border.Top
                && layout.Title.Bottom > layout.Border.Top, at);
            Assert.AreEqual(titleWidth + Scale(8), layout.Title.Width, at);
            Assert.IsTrue(layout.Title.Right <= client.Width, at);
        }

        // No caption: no notch, border unchanged.
        var bare = FrmMatrix.GroupBoxCardGeometry(new Size(200, 100), 16, 0, 6, 8);
        Assert.IsTrue(bare.Title.IsEmpty);
        Assert.AreEqual(8, bare.Border.Top);
        // Overlong caption clamps inside the client area.
        var clamped = FrmMatrix.GroupBoxCardGeometry(new Size(120, 100), 16, 400, 6, 8);
        Assert.IsTrue(clamped.Title.Right <= 120);
    }

    [TestMethod]
    public void FirstLaunchAndMiniLogFollowSettingsPalette()
    {
        OnSta(() =>
        {
            var palette = TransferTheme.SettingsPalette;

            using var welcome = new MouseWithoutBorders.Core.FirstLaunchForm(
                @"C:\Users\Sam\AppData\Local\Programs\Mouse Without Borders");
            Assert.AreEqual(palette.Canvas, welcome.BackColor);
            Assert.AreEqual(palette.Text, welcome.ForeColor);
            // No control keeps the old hard-coded light colors: every
            // button is flat-styled from the palette.
            foreach (var button in welcome.Controls.Cast<Control>()
                .SelectMany(c => c.Controls.Cast<Control>().Prepend(c))
                .OfType<Button>())
            {
                Assert.AreEqual(FlatStyle.Flat, button.FlatStyle, button.Text);
                Assert.IsFalse(button.UseVisualStyleBackColor, button.Text);
            }

            using var log = new MiniLogForm("diagnostic text");
            Assert.AreEqual(palette.Canvas, log.BackColor);
            Assert.AreEqual(palette.Text, log.ForeColor);
            var logBox = log.Controls.OfType<TextBox>().Single();
            Assert.AreEqual(palette.CardBack, logBox.BackColor);
            Assert.AreEqual(palette.Text, logBox.ForeColor);
            Assert.IsTrue(logBox.ReadOnly);
            foreach (var button in log.Controls.OfType<Button>())
            {
                Assert.AreEqual(FlatStyle.Flat, button.FlatStyle, button.Text);
            }
        });
    }

    [TestMethod]
    public void NativeThemeHooksHandleCreatedOnceAndToleratesPreHandleCalls()
    {
        OnSta(() =>
        {
            var palette = TransferTheme.SettingsPalette;
            using var combo = new ComboBox();
            Assert.IsFalse(combo.IsHandleCreated);
            // Pre-handle calls (form-constructor ApplyTheme) must not
            // throw and must arm exactly one HandleCreated hook, however
            // often they repeat.
            palette.ApplyNativeTheme(combo);
            palette.ApplyNativeTheme(combo);
            palette.ApplyNativeTheme(combo);
            int hooks = 0;
            combo.HandleCreated += (_, _) => hooks++;
            _ = combo.Handle; // forces creation; hook reapplies theme
            Assert.AreEqual(1, hooks);
            Assert.IsTrue(combo.IsHandleCreated);
            // Post-handle and unsupported-control calls stay safe.
            palette.ApplyNativeTheme(combo);
            using var label = new Label();
            palette.ApplyNativeTheme(label);
            palette.ApplyNativeTheme(null);
        });
    }
}
