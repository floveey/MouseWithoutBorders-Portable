// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if PORTABLE_SINGLE_FILE

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

using Microsoft.PowerToys.Settings.UI.Library;

using MouseWithoutBorders.Class;
using MouseWithoutBorders.Core;

namespace MouseWithoutBorders;

internal partial class FrmMatrix
{
    private const int WmSetRedraw = 0x000B;

    private CheckBox checkBoxEnableKeyboardShortcuts;
    private CheckBox checkBoxMouseEdgeSwitching;
    private ComboBox languageSelector;
    private Panel languagePanel;
    private bool refreshingLanguage;
    private bool ensuringOtherOptionsFit;
    private bool portableMachineTilesConfigured;
    private bool layingOutMatrix;
    private Action arrangeFileTransfersButton;
    private bool syncingEasyMouseControls;
    private Panel settingsFooter;
    private Label matrixGuide;
    private Font tokenFont;
    private bool arrangingFooter;
    private bool placingPairingGuide;
    private Action placePairingGuide;
    private bool arrangingKeyRow;
    private int hoveredTabIndex = -1;
    private bool clampingToWorkingArea;

    // Settings theme state. currentSettingsPalette is the palette the
    // tree was last painted with, so a WM_SETTINGCHANGE that does not
    // actually flip light/dark/high-contrast is a no-op. The hook sets
    // hold controls this form owns for its whole lifetime; entries are
    // removed on each control's Disposed, so nothing outlives the form
    // and no static event keeps a closed Settings window alive.
    private TransferTheme currentSettingsPalette;
    private bool settingsPaletteApplied;
    private bool applyingSettingsTheme;
    private readonly HashSet<Control> nativeThemeHooked = new();
    private readonly HashSet<Control> disabledTextHooked = new();
    private readonly HashSet<GroupBox> groupBoxBorderHooked = new();
    private readonly HashSet<Label> headingLabels = new();
    private readonly HashSet<Label> secondaryLabels = new();

    // Effective background behind each disabled-caption control.
    // Captions themselves are transparent (so card borders paint
    // through their containers), so the disabled repaint needs the
    // card/canvas color recorded here to cover the native caption.
    private readonly Dictionary<Control, Color> disabledFillBack = new();

    // Pure working-area clamp: shrink (never grow) to fit, then pull the
    // origin inside so every edge - in particular the docked footer at
    // the bottom - stays on screen at 200% / large text scaling.
    internal static Rectangle ClampBoundsToWorkingArea(Rectangle bounds, Rectangle workingArea)
    {
        int width = Math.Max(1, Math.Min(bounds.Width, workingArea.Width));
        int height = Math.Max(1, Math.Min(bounds.Height, workingArea.Height));
        int left = Math.Clamp(bounds.Left, workingArea.Left,
            Math.Max(workingArea.Left, workingArea.Right - width));
        int top = Math.Clamp(bounds.Top, workingArea.Top,
            Math.Max(workingArea.Top, workingArea.Bottom - height));
        return new Rectangle(left, top, width, height);
    }

    // How much of a desired growth still fits under the working-area
    // ceiling; the remainder is handled by scrolling the tab page
    // instead of pushing the footer off screen.
    internal static int CappedGrowth(int desired, int currentSize, int maxSize) =>
        Math.Clamp(Math.Min(desired, maxSize - currentSize), 0, Math.Max(0, desired));

    private Rectangle SettingsWorkingArea =>
        (IsHandleCreated ? Screen.FromControl(this) : Screen.PrimaryScreen)?.WorkingArea
        ?? new Rectangle(0, 0, int.MaxValue, int.MaxValue);

    // True once the window already spans the working-area height: any
    // further content growth must scroll inside the tab page rather
    // than grow the form (and its footer) past the screen edge.
    private bool SettingsHeightAtWorkingAreaLimit =>
        Height >= SettingsWorkingArea.Height - 1;

    private void ClampSettingsToWorkingArea()
    {
        if (clampingToWorkingArea || IsDisposed
            || WindowState != FormWindowState.Normal)
        {
            return;
        }

        var work = SettingsWorkingArea;
        var clamped = ClampBoundsToWorkingArea(Bounds, work);
        if (clamped == Bounds)
        {
            return;
        }

        clampingToWorkingArea = true;
        try
        {
            Bounds = clamped;
            if (formOrgHeight > Height)
            {
                // The two-row toggle restores formOrgHeight; keep it
                // inside the working area too.
                formOrgHeight = Height;
            }
        }
        finally { clampingToWorkingArea = false; }

        ArrangeSettingsFooter();
    }

    // Scroll fallback for the Machine Setup page: when the form is
    // clamped to the working area, the key/matrix groups keep their
    // measured heights and the page scrolls to them; the footer stays
    // docked and visible. No-op (no scrollbars) while content fits.
    private void UpdateMainPageScrollFallback()
    {
        if (tabPageMain == null || IsDisposed)
        {
            return;
        }

        int margin = LogicalToDeviceUnits(UiTokens.Space8);
        // Child bounds are reported in scrolled coordinates; convert
        // back to content coordinates so an active scroll position
        // does not shrink the scroll range out from under the user.
        int offsetX = -tabPageMain.AutoScrollPosition.X;
        int offsetY = -tabPageMain.AutoScrollPosition.Y;
        int contentRight = Math.Max(groupBoxKeySetup.Right, groupBoxMachineMatrix.Right) + offsetX;
        int contentBottom = groupBoxMachineMatrix.Bottom + offsetY;
        tabPageMain.AutoScroll = true;
        // Only engage scrolling when content truly exceeds the page;
        // a margin-sized overflow at 100% must not summon scrollbars.
        var minSize = new Size(
            contentRight > tabPageMain.ClientSize.Width ? contentRight + margin : 0,
            contentBottom > tabPageMain.ClientSize.Height ? contentBottom + margin : 0);
        if (tabPageMain.AutoScrollMinSize != minSize)
        {
            tabPageMain.AutoScrollMinSize = minSize;
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        // Keep Settings in the normal window order even when a transfer opens from the tray.
        TopMost = false;
        // Token font before any measurement below, so the pairing guide,
        // language bar and footer are laid out in the final typeface.
        ApplyTokenFont();
        Disposed += (_, _) => tokenFont?.Dispose();
        base.OnLoad(e);

        toolTip.SetToolTip(
            textBoxEnc,
            UiLanguage.Format("Use the same key on every machine. You can type your own key ({0}+ characters) or click New Key for an easy-to-type {1}-character key. Short custom keys are less secure.",
                Core.Encryption.MinimumKeyLength, Core.Encryption.GeneratedKeyLength));

        ConfigurePairingGuide();
        ConfigureMatrixGuide();
        ConfigureTabStrip();
        // No high-contrast special case here any more: ApplySettingsTheme
        // walks every page and control with the system palette, which
        // in high contrast is the system colors throughout (the
        // Designer's fixed light page beige included).

        ConfigurePortableOtherOptions();
        ConfigurePortableShortcutControls();
        LayoutPortableSettingsPages();
        AddNetworkTab();
        AddPortableSettingsTab();
        AddAboutTab();
        InitializeLanguageSelector();
        AddFileTransfersButton();
        AddSettingsFooter();
        ApplySettingsTheme();
        // A recreated handle (DPI change, visual-style toggle) needs
        // the immersive title re-applied; the palette is read fresh.
        HandleCreated += (_, _) => TransferTheme.SettingsPalette.ApplyTitle(this);
        EnsureOtherOptionsFits();
        // At load time the hidden Other Options page may not have its final
        // size or layout yet, so the measurement above can miss the deficit
        // at large text scaling. Re-check once the window is shown and laid
        // out, and again the first time the page is actually selected.
        tabControlSetting.SelectedIndexChanged += (_, _) =>
        {
            if (tabControlSetting.SelectedTab == tabPageOther)
            {
                EnsureOtherOptionsFits(finalCheck: true);
            }
        };
        if (IsHandleCreated)
        {
            BeginInvoke(new Action(() => EnsureOtherOptionsFits()));
        }
        InitAll();
        ConfigurePortableMachineTiles();
        // Apply only after every English caption rewrite above, so the remembered
        // originals are the final English texts.
        RefreshLanguage();
        // Second theme pass for controls created after the first one
        // (the machine-tile surface above all): idempotent, paint
        // only, and it leaves the whole tree on one palette.
        ApplySettingsTheme();
        UiLanguage.Changed += UiLanguage_Changed;
        Disposed += (_, _) => UiLanguage.Changed -= UiLanguage_Changed;
        // Every growth above (language bar, footer, pairing steps,
        // tiles, Other Options fit) is unbounded on its own; at 200% /
        // large text the sum can exceed the working area and push the
        // docked footer off screen. Clamp last, and again whenever DPI
        // scaling re-grows the window; the tab pages scroll instead.
        DpiChanged += (_, _) => ClampSettingsToWorkingArea();
        // CenterScreen centers on the screen, not the working area, so
        // a clamped-to-work-height window can still land half a taskbar
        // too low; re-clamp once the shown position is final.
        Shown += (_, _) =>
        {
            // First display is the first moment the pairing steps/guide
            // have their real visibility, font and width: re-place them
            // before clamping, so a first-run window grows for the steps
            // instead of showing them overlapped or truncated.
            placePairingGuide?.Invoke();
            ClampSettingsToWorkingArea();
            UpdateMainPageScrollFallback();
        };
        ClampSettingsToWorkingArea();
        UpdateMainPageScrollFallback();
    }

    private void UiLanguage_Changed(object sender, EventArgs e)
    {
        if (!IsDisposed)
        {
            RefreshLanguage();
            EnsureOtherOptionsFits(finalCheck: tabControlSetting.SelectedTab == tabPageOther);
        }
    }

    // First-pairing guidance where the key is entered, not only in a
    // tooltip: the same key on every PC is the step new users miss.
    // Pure placement for the pairing guide: below whichever of the key
    // box / New Key button ends lower, with 6px of clear space under it.
    // Anchoring to the group box bottom (the old layout) overlapped the
    // key row at large text scaling, when the row grows but the guide
    // was still pinned to the bottom edge.
    // gap/bottomClearance are device pixels. A fixed 4px gap is too
    // small at 150%/200% scaling, where the key row's bottom edge has
    // already grown past it. LogicalToDeviceUnits alone is not enough:
    // it only reflects the real DPI, so under manual Scale()/font-size
    // scaling (the layout tests, large-text accessibility) it returns
    // the unscaled value while the key row has already grown. Place()
    // therefore also derives the spacing from the guide's font height.
    internal static int PairingGuideTop(int textBoxBottom, int buttonBottom, int gap = UiTokens.Space4) =>
        Math.Max(textBoxBottom, buttonBottom) + gap;

    internal static int PairingGuideRequiredHeight(int guideTop, int guideHeight, int bottomClearance = 6) =>
        guideTop + guideHeight + bottomClearance;

    // One layout decision for the text under the key row. On first run
    // the numbered steps (created in frmMatrix.cs, found here by name)
    // replace the one-line guide: they are a superset of it, and the
    // old arrangement pinned the steps to the group bottom at exactly
    // the guide's top, so the two overlapped and the steps truncated
    // to a fixed two lines. Whichever label shows is measured wrapped
    // at the real width/font and the group grows to fit it.
    internal readonly record struct PairingTextLayout(
        bool ShowGuide, int TextTop, int TextHeight, int RequiredGroupHeight);

    // Whether the first-pairing steps replace the one-line guide.
    // Existence + FirstRun, never Control.Visible: before the form is
    // first shown every child reports Visible == false (visibility is
    // inherited from the hidden parent), so the old Visible check
    // measured and placed the guide on first run and left the steps --
    // which then appeared on Shown -- overlapped and truncated.
    internal static bool ShouldShowPairingSteps(bool stepsExist, bool firstRun) =>
        stepsExist && firstRun;

    internal static PairingTextLayout PairingTextLayoutFor(
        int keyRowBottom, int? stepsMeasuredHeight, int guideMeasuredHeight,
        int gap, int bottomClearance)
    {
        int top = keyRowBottom + gap;
        if (stepsMeasuredHeight is > 0)
        {
            return new PairingTextLayout(
                ShowGuide: false, top, stepsMeasuredHeight.Value,
                top + stepsMeasuredHeight.Value + bottomClearance);
        }

        int height = Math.Max(1, guideMeasuredHeight);
        return new PairingTextLayout(
            ShowGuide: true, top, height, top + height + bottomClearance);
    }

    private void ConfigurePairingGuide()
    {
        var guide = new Label
        {
            Name = "pairingGuide",
            AutoSize = false,
            // Height is measured wrapped in Place(), so no ellipsis:
            // truncating the one line that explains pairing is the bug.
            AutoEllipsis = false,
            UseMnemonic = false,
            ForeColor = TransferTheme.SettingsPalette.Secondary,
            Text = "Pairing: use the same security key on every PC, then click Apply.",
        };
        toolTip.SetToolTip(guide,
            "Generate the key on one PC with New Key, type exactly the same key on every other PC, then click Apply on each PC. If the keys differ, the other PC shows as Key mismatch and will not connect.");
        void Place()
        {
            if (placingPairingGuide)
            {
                return;
            }

            placingPairingGuide = true;
            try
            {
                // Spacing scaled by whichever signal is larger: real DPI
                // (LogicalToDeviceUnits) or font height. The token font's
                // line height is ~16px at 100%, so Font.Height/16 is the
                // effective text scale even when DeviceDpi never changed.
                int Spacing(int logical) => Math.Max(
                    LogicalToDeviceUnits(logical),
                    (int)Math.Ceiling(logical * guide.Font.Height / 16.0));
                int inset = Spacing(UiTokens.Space8);
                int width = Math.Max(1, groupBoxKeySetup.ClientSize.Width - (inset * 2));
                int buttonBottom = Math.Max(buttonNewKey.Bottom, checkBoxShowKey.Bottom);
                if (copyKeyButton != null)
                {
                    buttonBottom = Math.Max(buttonBottom, copyKeyButton.Bottom);
                }

                int keyRowBottom = Math.Max(textBoxEnc.Bottom, buttonBottom);
                // Interface with frmMatrix.cs (group C): the first-run
                // steps label is created there as Name="pairingSteps"
                // inside groupBoxKeySetup; this side owns its placement.
                // Its constructor-side SizeChanged handler re-pins it to
                // the group bottom whenever the group resizes, so the
                // bounds are re-applied after any group growth below.
                var steps = groupBoxKeySetup.Controls["pairingSteps"] as Label;
                bool showSteps = ShouldShowPairingSteps(
                    steps != null, Setting.Values.FirstRun);
                if (steps != null)
                {
                    // Keep the label's own flag in step with the layout
                    // decision (e.g. FirstRun cleared by Apply), rather
                    // than reading it back as the decision.
                    steps.Visible = showSteps;
                }
                int? stepsHeight = null;
                if (showSteps)
                {
                    steps.AutoEllipsis = false;
                    steps.UseMnemonic = false;
                    steps.ForeColor = TransferTheme.SettingsPalette.Secondary;
                    // Measure after ApplyTokenFont / translation: the
                    // real wrapped height at the final width and font,
                    // not the constructor's fixed two lines.
                    stepsHeight = TextRenderer.MeasureText(
                        steps.Text, steps.Font, new Size(width, int.MaxValue),
                        TextFormatFlags.WordBreak | TextFormatFlags.NoPadding).Height;
                }

                int guideHeight = TextRenderer.MeasureText(
                    guide.Text, guide.Font, new Size(width, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPadding).Height;
                var layout = PairingTextLayoutFor(
                    keyRowBottom, stepsHeight, guideHeight,
                    Spacing(UiTokens.Space4), Spacing(6));
                guide.Visible = layout.ShowGuide;
                void ApplyBounds()
                {
                    if (showSteps)
                    {
                        steps.SetBounds(inset, layout.TextTop, width, layout.TextHeight);
                    }
                    else
                    {
                        guide.SetBounds(inset, layout.TextTop, width, layout.TextHeight);
                    }
                }

                ApplyBounds();
                int deficit = layout.RequiredGroupHeight
                    - groupBoxKeySetup.ClientSize.Height;
                if (deficit > 0)
                {
                    // Grow the key group and push the matrix down instead
                    // of letting the text overlap the key row or clip
                    // against the group border. Form growth is capped at
                    // the working area; past that the page scrolls and
                    // the footer stays on screen.
                    groupBoxKeySetup.Height += deficit;
                    groupBoxMachineMatrix.Top = groupBoxKeySetup.Bottom
                        + Spacing(UiTokens.Space8);
                    int growForm = CappedGrowth(
                        deficit, Height, SettingsWorkingArea.Height);
                    Height += growForm;
                    if (formOrgHeight > 0)
                    {
                        formOrgHeight += growForm;
                    }

                    // Group resize fired the constructor-side handler,
                    // which re-pinned the steps to the group bottom.
                    ApplyBounds();
                    UpdateMainPageScrollFallback();
                }
            }
            finally { placingPairingGuide = false; }
        }

        groupBoxKeySetup.Controls.Add(guide);
        groupBoxKeySetup.SizeChanged += (_, _) => Place();
        // LocationChanged matters as much as SizeChanged: ArrangeKeyRow
        // runs after ConfigurePairingGuide and first sets buttonNewKey.Height
        // (SizeChanged -> Place sees the old Top), then re-centers it by
        // setting Top alone. Without LocationChanged the guide stayed at
        // the pre-centering position and the button's final Bottom ended
        // up only 2px/1px above it at 150%/200% instead of a scaled 4px.
        textBoxEnc.SizeChanged += (_, _) => Place();
        textBoxEnc.LocationChanged += (_, _) => Place();
        buttonNewKey.SizeChanged += (_, _) => Place();
        buttonNewKey.LocationChanged += (_, _) => Place();
        if (copyKeyButton != null)
        {
            copyKeyButton.SizeChanged += (_, _) => Place();
            copyKeyButton.LocationChanged += (_, _) => Place();
        }

        guide.FontChanged += (_, _) => Place();
        guide.TextChanged += (_, _) => Place();
        if (groupBoxKeySetup.Controls["pairingSteps"] is Label stepsLabel)
        {
            // Translated steps wrap to a different height; re-measure.
            stepsLabel.FontChanged += (_, _) => Place();
            stepsLabel.TextChanged += (_, _) => Place();
        }

        placePairingGuide = Place;
        Place();
    }

    // The matrix explanation used to be the GroupBox title, where it
    // wrapped inside the border and pushed the tiles down unpredictably
    // at large text. The title is now just "Computer Matrix" (Designer)
    // and the explanation is a wrapping label above the tiles, measured
    // in LayoutPortableMachineTiles.
    private void ConfigureMatrixGuide()
    {
        matrixGuide = new Label
        {
            Name = "matrixGuide",
            AutoSize = false,
            UseMnemonic = false,
            ForeColor = TransferTheme.SettingsPalette.Secondary,
            Text = "Drag tiles to match the physical layout. Check an empty tile, then enter that computer's Windows name.",
        };
        groupBoxMachineMatrix.Controls.Add(matrixGuide);
    }

    // Large-text scaling (font grown without a matching DPI/window
    // growth, e.g. Windows text-size accessibility or the layout
    // tests' 200% font on a 1024x768 desktop): the window is clamped
    // to the working area, so chrome padding is trimmed to give the
    // tab pages the height instead. Real DPI scaling grows the font
    // and LogicalToDeviceUnits together, so it never trips this.
    private bool LargeTextChrome =>
        Font.Height > LogicalToDeviceUnits(20);

    // Selector width from its longest caption, the same formula the
    // first-launch window uses: a 100-unit floor, otherwise the wider
    // of the two language names plus room for the dropdown button.
    // ScaledSpacing keeps it honest under large-text scaling, where
    // the font grows but LogicalToDeviceUnits does not. The old fixed
    // 140 units left a wide empty tail inside the selector itself.
    private int LanguageSelectorWidth()
    {
        var font = languageSelector?.Font ?? Font;
        int text = Math.Max(
            TextRenderer.MeasureText("简体中文", font).Width,
            TextRenderer.MeasureText("English", font).Width);
        return Math.Max(ScaledSpacing(100), text + ScaledSpacing(32));
    }

    private void InitializeLanguageSelector()
    {
        var palette = TransferTheme.SettingsPalette;
        int selectorHeight = TokenButtonHeight(UiTokens.SmallButtonHeight);
        // A plain panel, laid out by hand in AddFileTransfersButton:
        // the selector and the File Transfers button form one compact
        // right-aligned group (selector, one gap, button flush to the
        // page margin), so no flow layout is left to fight the manual
        // bounds or strand the selector at the opposite edge with a
        // blank middle between the two controls.
        var panel = languagePanel = new Panel
        {
            Name = "languagePanel",
            Dock = DockStyle.Top,
            Height = selectorHeight + (LargeTextChrome ? 2 : LogicalToDeviceUnits(UiTokens.Space4)),
            BackColor = palette.Surface,
        };
        panel.Paint += (_, e) =>
        {
            // Fresh palette: the captured one would keep painting the
            // old theme's divider after a system theme switch.
            using var divider = new Pen(TransferTheme.SettingsPalette.Divider);
            e.Graphics.DrawLine(divider, 0, panel.ClientSize.Height - 1,
                panel.ClientSize.Width, panel.ClientSize.Height - 1);
        };
        // No visible "语言 / Language" label: the selector shows the
        // language names themselves. The name stays for screen readers.
        languageSelector = new ComboBox
        {
            Name = "languageSelector",
            AccessibleName = "语言 / Language",
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = LanguageSelectorWidth(),
            Height = selectorHeight,
            Margin = Padding.Empty,
            BackColor = palette.ControlBack,
            ForeColor = palette.Text,
        };
        languageSelector.Items.AddRange(new object[] { "简体中文", "English" });
        languageSelector.SelectedIndex = UiLanguage.Language == UiLanguage.English ? 1 : 0;
        languageSelector.SelectedIndexChanged += (_, _) =>
        {
            if (refreshingLanguage)
            {
                return;
            }

            string language = languageSelector.SelectedIndex == 1 ? UiLanguage.English : UiLanguage.Chinese;
            try
            {
                Setting.Values.SetLanguage(language);
            }
            catch (Exception error)
            {
                refreshingLanguage = true;
                try { languageSelector.SelectedIndex = UiLanguage.Language == UiLanguage.English ? 1 : 0; }
                finally { refreshingLanguage = false; }
                SettingsError(error);
                return;
            }

            // Raises Changed, which refreshes this window, the tray menu and any
            // open transfer window without rebuilding them.
            UiLanguage.SetLanguage(language);
        };
        panel.Controls.Add(languageSelector);
        panel.SizeChanged += (_, _) => arrangeFileTransfersButton?.Invoke();
        Controls.Add(panel);
        panel.SendToBack();
        FitLanguageBarToSelector(growForm: false);
        Height += panel.Height;
    }

    // A ComboBox does not honour an arbitrary Height: WinForms sizes
    // it to its font (PreferredHeight), which at 150% text scaling is
    // taller than the SmallButtonHeight token the bar was sized from
    // (selector 33px vs a 30px bar once LargeTextChrome trims the bar
    // padding). The File Transfers button then clamped to the bar
    // height instead of following the selector. Grow the bar to the
    // selector's actual height so the button can match it and still
    // end above the tab strip.
    private void FitLanguageBarToSelector(bool growForm)
    {
        if (languagePanel == null || languageSelector == null)
        {
            return;
        }

        int chrome = LargeTextChrome ? 2 : LogicalToDeviceUnits(UiTokens.Space4);
        int selectorHeight = Math.Max(languageSelector.Height, languageSelector.PreferredHeight);
        int needed = selectorHeight + chrome;
        if (languagePanel.Height >= needed)
        {
            return;
        }

        int delta = needed - languagePanel.Height;
        languagePanel.Height = needed;
        if (growForm)
        {
            // Keep the tab area its current height; the working-area
            // clamp still caps the form afterwards at large scaling.
            Height += delta;
        }
    }

    // At large text scaling the Other Options sections wrap taller than the
    // tab page. Grow the window until the page fits without a scrollbar at
    // its original size, matching how the machine tiles already grow the
    // window for larger text. At normal scaling the content fits and this
    // is a no-op.
    //
    // This must not be a one-shot latch: the window size can be reset after
    // a successful grow (the two-row toggle restores formOrgHeight, tests
    // restore ClientSize between widths), and a latched check then leaves
    // the page scrolling again. The form is FixedDialog, so re-checking on
    // every selection of the page cannot fight a manual resize. Height
    // growth alone can also be clamped by the working area at 200%
    // scaling; widening then unwraps the two option columns and brings
    // the content height down instead.
    private void EnsureOtherOptionsFits(bool finalCheck = false)
    {
        _ = finalCheck;
        if (ensuringOtherOptionsFit || IsDisposed)
        {
            return;
        }

        var content = tabPageOther.Controls.OfType<SettingsStack>().FirstOrDefault();
        if (content == null || tabPageOther.ClientSize.Height <= 0)
        {
            return;
        }

        ensuringOtherOptionsFit = true;
        var sizeBeforeFit = Size;
        try
        {
            var work = (IsHandleCreated ? Screen.FromControl(this) : Screen.PrimaryScreen)?.WorkingArea
                ?? new Rectangle(0, 0, int.MaxValue, int.MaxValue);
            for (int attempt = 0; attempt < 6; attempt++)
            {
                // Force the page to lay out at its real width before
                // measuring; a deferred layout reports stale, smaller
                // heights, especially while the page is still hidden.
                tabPageOther.PerformLayout();
                content.PerformLayout();
                int width = Math.Max(1, tabPageOther.ClientSize.Width - tabPageOther.Padding.Horizontal);
                int needed = Math.Max(
                    Math.Max(content.Height, content.Bottom + tabPageOther.Padding.Bottom),
                    content.GetPreferredSize(new Size(width, 0)).Height + tabPageOther.Padding.Vertical);
                int deficit = needed - tabPageOther.ClientSize.Height;
                if (deficit <= 0)
                {
                    return;
                }

                int beforeHeight = Height;
                Height = Math.Min(work.Height, Height + deficit);
                if (formOrgHeight > 0)
                {
                    // Keep the recorded original height in step so the
                    // two-row toggle does not shrink the window back
                    // below the fit.
                    formOrgHeight += Height - beforeHeight;
                }

                PerformLayout();
                tabPageOther.PerformLayout();
                content.PerformLayout();
                width = Math.Max(1, tabPageOther.ClientSize.Width - tabPageOther.Padding.Horizontal);
                needed = Math.Max(
                    Math.Max(content.Height, content.Bottom + tabPageOther.Padding.Bottom),
                    content.GetPreferredSize(new Size(width, 0)).Height + tabPageOther.Padding.Vertical);
                deficit = needed - tabPageOther.ClientSize.Height;
                if (deficit <= 0 || Width >= work.Width)
                {
                    return;
                }

                // Height was clamped (or not enough on its own): widen so
                // the option columns unwrap and the content gets shorter.
                Width = Math.Min(work.Width, Width + Math.Max(80, deficit));
            }
        }
        finally
        {
            ensuringOtherOptionsFit = false;
            // Growing to fit must not push the window past the working area:
            // pull it back so the grown edge stays on screen.
            if (Size != sizeBeforeFit && WindowState == FormWindowState.Normal)
            {
                var work = (IsHandleCreated ? Screen.FromControl(this) : Screen.PrimaryScreen)?.WorkingArea;
                if (work.HasValue)
                {
                    int left = Math.Clamp(Left, work.Value.Left, Math.Max(work.Value.Left, work.Value.Right - Width));
                    int top = Math.Clamp(Top, work.Value.Top, Math.Max(work.Value.Top, work.Value.Bottom - Height));
                    if (left != Left || top != Top)
                    {
                        Location = new Point(left, top);
                    }
                }
            }
        }
    }

    internal void RefreshLanguage()
    {
        if (IsDisposed || refreshingLanguage)
        {
            return;
        }

        refreshingLanguage = true;
        SuspendLayout();
        try
        {
            // Chinese uses YaHei UI, English Segoe UI (see UiTokens).
            ApplyTokenFont();
            // Dynamic captions are regenerated in English first, then translated.
            toolTip.SetToolTip(
                textBoxEnc,
                UiLanguage.Format("Use the same key on every machine. You can type your own key ({0}+ characters) or click New Key for an easy-to-type {1}-character key. Short custom keys are less secure.",
                    Core.Encryption.MinimumKeyLength, Core.Encryption.GeneratedKeyLength));
            UiLanguage.ForgetOriginal(textBoxEnc);
            UpdatePortableTransferFileText();
            UiLanguage.ForgetOriginal(checkBoxTransferFile);
            UpdatePortableShortcutControlState();
            if (checkBoxEnableKeyboardShortcuts != null)
            {
                UiLanguage.ForgetOriginal(checkBoxEnableKeyboardShortcuts);
            }

            // The About version line is formatted with values, so regenerate
            // it in the new language instead of translating the old caption.
            if (aboutVersionLabel != null)
            {
                aboutVersionLabel.Text = AboutVersionText();
            }

            UiLanguage.ForgetOriginal(this);
            UiLanguage.Apply(this, toolTip);
            // The title embeds the version, so it has no translation-table
            // entry; regenerate it (after Apply, which would restore the
            // remembered English caption) and keep any unsaved suffix.
            // One wording everywhere: UnsavedPreferencesSuffix is the
            // translation-table key, so the English title, the Chinese
            // title and the per-second RefreshTitleSuffixes all agree.
            string unsavedSuffix = UiLanguage.Text(UnsavedPreferencesSuffix);
            string core = Text;
            bool unsaved = core.EndsWith(unsavedSuffix, StringComparison.Ordinal)
                || core.EndsWith(UnsavedPreferencesSuffix, StringComparison.Ordinal);
            if (unsaved)
            {
                core = core[..^(core.EndsWith(unsavedSuffix, StringComparison.Ordinal)
                    ? unsavedSuffix.Length
                    : UnsavedPreferencesSuffix.Length)];
            }

            bool dirty = core.EndsWith(DirtyMarker, StringComparison.Ordinal);
            Text = ComposeTitle(
                Application.ProductName + " " + Application.ProductVersion + " - " + UiLanguage.Text("Settings"),
                unsavedSuffix, unsaved, dirty);
            RebuildLanguageComboItems();
            matrixSurface?.RefreshLanguage();
            RefreshServiceSection();
            if (languageSelector != null)
            {
                languageSelector.SelectedIndex = UiLanguage.Language == UiLanguage.English ? 1 : 0;
            }
        }
        finally
        {
            ResumeLayout(true);
            refreshingLanguage = false;
        }

        // The translated caption can be wider than the old one; re-measure
        // and reposition the File Transfers button for the new language.
        arrangeFileTransfersButton?.Invoke();
        // Translated key-row captions have different widths; re-run the
        // whole LabelEnc -> textBoxEnc -> copy -> show -> New Key chain
        // before placing the guide/steps under it.
        ArrangeKeyRow();
        // Final settle: token font / translated captions above may have
        // moved the key row after ConfigurePairingGuide first placed it.
        placePairingGuide?.Invoke();
        ArrangeSettingsFooter();
        tabControlSetting.Invalidate();
        EnsureOtherOptionsFits();
        ClampSettingsToWorkingArea();
        UpdateMainPageScrollFallback();
    }

    private void ApplyTokenFont()
    {
        var next = UiTokens.DefaultFont(
            UiLanguage.Language == UiLanguage.Chinese, Font.SizeInPoints);
        if (tokenFont != null
            && string.Equals(tokenFont.FontFamily.Name, next.FontFamily.Name, StringComparison.OrdinalIgnoreCase)
            && Math.Abs(tokenFont.SizeInPoints - next.SizeInPoints) < 0.01f)
        {
            next.Dispose();
            return;
        }

        var previous = tokenFont;
        tokenFont = next;
        Font = next;
        previous?.Dispose();
    }

    // Button height token, grown with the font so large text scaling
    // keeps the 28-32px-at-100% proportions instead of clipping.
    // Font.Height already includes line leading, so +4 (2px above and
    // below the text) is enough once the font outgrows the token;
    // the old +8 only inflated the language bar, footer and key row
    // in exactly the large-text case where the clamped window can
    // least afford it. At 100% and under real DPI scaling the token
    // term dominates, so those heights are unchanged.
    private int TokenButtonHeight(int token) =>
        Math.Max(LogicalToDeviceUnits(token), Font.Height + LogicalToDeviceUnits(4));

    // Paint the whole Settings tree from SettingsPalette: page canvas,
    // card sections and group boxes, chrome bars, inputs, buttons,
    // check/radio captions, links and section headings, in light,
    // dark and high contrast alike. One walk is what makes a system
    // theme switch a repaint instead of a rebuild: every control's
    // colors are re-derived from its role, never from the previous
    // theme's values, and paint-only handlers (tab strip, card and
    // group-box borders, bar dividers) read the palette fresh.
    // Geometry is not touched, so the 100/150/200% and large-text
    // layout arithmetic cannot move when the theme flips.
    private void ApplySettingsTheme()
    {
        if (IsDisposed || applyingSettingsTheme)
        {
            return;
        }

        applyingSettingsTheme = true;
        try
        {
            var palette = TransferTheme.SettingsPalette;
            currentSettingsPalette = palette;
            settingsPaletteApplied = true;
            SetControlColors(this, palette.Canvas, palette.Text);
            palette.ApplyTitle(this);
            foreach (Control child in Controls)
            {
                VisitSettingsControl(child, palette, palette.Canvas);
            }

            ArrangeKeyRow();
            // Owner-drawn surfaces (tabs, cards, tiles) hold no color
            // properties to update; a full repaint is the update.
            Invalidate(true);
        }
        finally
        {
            applyingSettingsTheme = false;
        }
    }

    // System theme switch: Windows broadcasts WM_SETTINGCHANGE with
    // "ImmersiveColorSet" for the app light/dark choice,
    // WM_SYSCOLORCHANGE for high-contrast and system colors, and
    // WM_THEMECHANGED when visual styles flip. Listening on the form
    // itself needs no static subscription to leak or unsubscribe, and
    // a disposed/closing form never repaints. The palette comparison
    // makes unrelated setting changes (and any message our own
    // re-theming provokes) a no-op.
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (!TransferTheme.IsThemeChangeMessage(m)
            || IsDisposed || Disposing || !settingsPaletteApplied)
        {
            return;
        }

        if (TransferTheme.SettingsPalette != currentSettingsPalette)
        {
            ApplySettingsTheme();
        }
    }

    private static void SetControlColors(Control control, Color back, Color fore)
    {
        if (control.BackColor != back)
        {
            control.BackColor = back;
        }

        if (control.ForeColor != fore)
        {
            control.ForeColor = fore;
        }
    }

    private void VisitSettingsControl(Control control, TransferTheme palette, Color inheritedBack)
    {
        if (control.IsDisposed)
        {
            return;
        }

        // The machine-tile surface paints its own tiles from
        // SettingsPalette; RefreshTheme gives it the page canvas and
        // recolors the native name editors/checkboxes inside it,
        // which this walk would otherwise never reach.
        if (control is MatrixSurface surface)
        {
            surface.RefreshTheme(palette);
            return;
        }

        // Network peer rows and the latency plot paint themselves
        // from SettingsPalette, read fresh on every paint. Styling
        // them here (PeerRow is a Button) would add a border and
        // rounded clip, so a repaint is the whole update.
        if (control is PeerRow or LatencyPlot)
        {
            control.Invalidate();
            return;
        }

        Color back = inheritedBack;
        switch (control)
        {
            case TabControl:
                back = palette.Surface;
                break;
            case TabPage:
                back = palette.Canvas;
                break;
            case SettingsStack stack:
                // Section stacks are cards; a stack that is a page's
                // only content with no section stacks inside it (the
                // About page) is one card too. Container stacks stay
                // on the canvas so the cards inside them read as
                // raised. The flag latches, so later walks agree.
                stack.IsCard = stack.IsCard
                    || (stack.Parent is TabPage
                        && !stack.Controls.Cast<Control>().Any(child => child is SettingsStack));
                back = stack.IsCard ? palette.CardBack : inheritedBack;
                if (stack.IsCard)
                {
                    UiTokens.ApplyRoundedCorners(stack, UiTokens.CardRadius);
                }

                break;
            case GroupBox group:
                back = palette.CardBack;
                // No region clip on the group box itself: clipping the
                // whole client rectangle rounds the title strip's top
                // corners while the card border starts half a title
                // lower, so the two arcs never meet. PaintGroupBoxBorder
                // erases the native square border and redraws the card
                // (fill, rounded arc, title) in one pass instead.
                HookGroupBoxBorder(group);
                break;
            case Panel panel when panel.Name == "keyboardShortcutDivider":
                back = palette.Divider;
                break;
            case Panel panel when ReferenceEquals(panel, languagePanel)
                || ReferenceEquals(panel, settingsFooter):
                back = palette.Surface;
                break;
        }

        switch (control)
        {
            case Button button:
                if (ReferenceEquals(button, buttonOK))
                {
                    palette.StylePrimary(button);
                }
                else
                {
                    palette.Style(button);
                }

                UiTokens.ApplyRoundedCorners(button, UiTokens.ButtonRadius);
                HookDisabledText(button);
                back = button.BackColor;
                break;
            case TextBox textBox:
                back = palette.ControlBack;
                SetControlColors(textBox, back, palette.Text);
                if (textBox.BorderStyle != BorderStyle.FixedSingle)
                {
                    textBox.BorderStyle = BorderStyle.FixedSingle;
                }

                UiTokens.ApplyRoundedCorners(textBox, UiTokens.BoxRadius);
                break;
            case ComboBox comboBox:
                back = palette.ControlBack;
                SetControlColors(comboBox, back, palette.Text);
                UiTokens.ApplyRoundedCorners(comboBox, UiTokens.BoxRadius);
                break;
            case ButtonBase buttonBase:
                // CheckBox/RadioButton: the glyph stays native (the
                // uxtheme class below darkens it in dark mode), but a
                // visual-style background would paint a light patch
                // behind the caption on a dark card. Transparent, like
                // the Designer labels, so the card and its border
                // paint through instead of being covered in segments
                // by every caption's background rectangle.
                buttonBase.UseVisualStyleBackColor = false;
                SetControlColors(buttonBase, Color.Transparent, palette.Text);
                disabledFillBack[buttonBase] = back;
                HookDisabledText(buttonBase);
                break;
            case LinkLabel link:
                SetControlColors(link, Color.Transparent, palette.Text);
                link.LinkColor = palette.Blue;
                link.VisitedLinkColor = palette.Blue;
                link.ActiveLinkColor = palette.Green;
                link.DisabledLinkColor = palette.DisabledText;
                break;
            case Label label:
                SetControlColors(label, Color.Transparent, SettingsLabelColor(label, palette));
                disabledFillBack[label] = back;
                HookDisabledText(label);
                break;
            case Panel:
                // Containers (action rows, layout panels, the network
                // view, non-card stacks) paint nothing of their own;
                // the card/canvas behind them is the background. The
                // special panels above (language bar, footer, divider,
                // cards) keep their explicit fill.
                bool special = control is TabPage
                    || ReferenceEquals(control, languagePanel)
                    || ReferenceEquals(control, settingsFooter)
                    || control.Name == "keyboardShortcutDivider"
                    || control is SettingsStack { IsCard: true };
                SetControlColors(
                    control, special ? back : Color.Transparent, palette.Text);
                break;
            case PictureBox:
                SetControlColors(control, Color.Transparent, palette.Text);
                break;
            default:
                SetControlColors(control, back, palette.Text);
                break;
        }

        palette.ApplyNativeTheme(control);
        HookNativeTheme(control, palette);
        foreach (Control child in control.Controls)
        {
            VisitSettingsControl(child, palette, back);
        }
    }

    // A label's semantic color, re-derived for the new palette.
    // Names tag the roles this side creates; legacy headings and
    // muted labels are recognized by their current color (either
    // theme's value, or the pre-token DarkGreen/GrayText/DimGray)
    // and then remembered, so a trip through high contrast - where
    // every role collapses to WindowText - cannot lose the role.
    private Color SettingsLabelColor(Label label, TransferTheme palette)
    {
        if (headingLabels.Contains(label))
        {
            return palette.Green;
        }

        if (secondaryLabels.Contains(label))
        {
            return palette.Secondary;
        }

        var light = new TransferTheme(Dark: false, Contrast: false);
        var dark = new TransferTheme(Dark: true, Contrast: false);
        Color fore = label.ForeColor;
        if (label.Name is "sectionHeading" or "networkHeading"
            || fore == Color.DarkGreen || fore == light.Green || fore == dark.Green)
        {
            headingLabels.Add(label);
            return palette.Green;
        }

        if (label.Name is "explanation" or "pairingGuide" or "matrixGuide"
                or "pairingSteps" or "receivingFolderPath" or "serviceStatus"
            || fore == SystemColors.GrayText || fore == Color.DimGray
            || fore == light.Secondary || fore == dark.Secondary)
        {
            secondaryLabels.Add(label);
            return palette.Secondary;
        }

        if (fore == light.Error || fore == dark.Error || fore == Color.DarkRed)
        {
            return palette.Error;
        }

        if (fore == light.Amber || fore == dark.Amber)
        {
            return palette.Amber;
        }

        if (fore == light.Blue || fore == dark.Blue)
        {
            return palette.Blue;
        }

        return palette.Text;
    }

    // Native parts (combo dropdown, edit border/scrollbar, check
    // glyph, scrollbars) follow the palette through the uxtheme
    // class; re-apply when a handle is recreated under the control.
    private void HookNativeTheme(Control control, TransferTheme palette)
    {
        if (palette.NativeThemeClass(control) == null || !nativeThemeHooked.Add(control))
        {
            return;
        }

        control.HandleCreated += (_, _) =>
        {
            if (!control.IsDisposed)
            {
                TransferTheme.SettingsPalette.ApplyNativeTheme(control);
            }
        };
        control.Disposed += (_, _) => nativeThemeHooked.Remove(control);
    }

    // GroupBox as a rounded card. The native control paints a square
    // border whose top edge cuts through the title, on a client area
    // filled with the card color - including the strip above the
    // border and the square corners outside the arc, which read as a
    // light/dark block against the page. Stroking a rounded arc over
    // that (the previous approach) left both borders visible.
    // Replacing the group boxes with SettingsStack cards would be
    // cleaner still, but SettingsStack lays its children out itself
    // and these groups hold absolutely positioned controls (key row,
    // matrix surface), so repainting is the low-risk route: erase
    // the whole client area with the parent's background, fill and
    // stroke the rounded card, punch the title notch back out, and
    // redraw the title. Children are separate windows and paint
    // after this, so the fill cannot cover them; transparent
    // captions still composite over the card color. High contrast
    // keeps the native border and title untouched.
    private void HookGroupBoxBorder(GroupBox group)
    {
        if (!groupBoxBorderHooked.Add(group))
        {
            return;
        }

        group.Paint += PaintGroupBoxBorder;
        group.Disposed += (_, _) => groupBoxBorderHooked.Remove(group);
    }

    // Pure card geometry: the border rectangle starts half a title
    // below the top (where the native border sits) and the title
    // notch spans the measured caption plus its padding. Extracted
    // so the 100/150/200% relationships are testable without a
    // painted window.
    internal readonly record struct GroupBoxCardLayout(Rectangle Border, Rectangle Title);

    internal static GroupBoxCardLayout GroupBoxCardGeometry(
        Size clientSize, int titleHeight, int titleWidth, int titleLeft, int titlePadding)
    {
        int borderTop = Math.Max(0, titleHeight / 2);
        var border = new Rectangle(
            0, borderTop,
            Math.Max(1, clientSize.Width),
            Math.Max(1, clientSize.Height - borderTop));
        var title = titleWidth > 0
            ? new Rectangle(
                Math.Max(0, titleLeft), 0,
                Math.Min(Math.Max(1, clientSize.Width - titleLeft), titleWidth + Math.Max(0, titlePadding)),
                Math.Max(1, titleHeight))
            : Rectangle.Empty;
        return new GroupBoxCardLayout(border, title);
    }

    private void PaintGroupBoxBorder(object sender, PaintEventArgs e)
    {
        if (sender is not GroupBox group || group.IsDisposed)
        {
            return;
        }

        var palette = TransferTheme.SettingsPalette;
        if (palette.Contrast)
        {
            return;
        }

        // Effective page color behind the group: nearest opaque
        // ancestor, else the canvas every settings page sits on.
        Color parentBack = palette.Canvas;
        for (Control parent = group.Parent; parent != null; parent = parent.Parent)
        {
            if (parent.BackColor.A == 255)
            {
                parentBack = parent.BackColor;
                break;
            }
        }

        string title = group.Text.Replace("&", string.Empty);
        int titleWidth = string.IsNullOrWhiteSpace(title)
            ? 0
            : TextRenderer.MeasureText(title, group.Font).Width;
        var layout = GroupBoxCardGeometry(
            group.ClientSize, group.Font.Height, titleWidth,
            group.LogicalToDeviceUnits(6), group.LogicalToDeviceUnits(8));

        var graphics = e.Graphics;
        // Erase the native square border, its title and the card
        // color the native paint filled the title strip and square
        // corners with.
        using (var erase = new SolidBrush(parentBack))
        {
            graphics.FillRectangle(erase, group.ClientRectangle);
        }

        int radius = Math.Max(1, group.LogicalToDeviceUnits(UiTokens.CardRadius));
        var smoothing = graphics.SmoothingMode;
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        try
        {
            using var path = UiTokens.RoundedPath(layout.Border, radius);
            using (var fill = new SolidBrush(palette.CardBack))
            {
                graphics.FillPath(fill, path);
            }
        }
        finally
        {
            graphics.SmoothingMode = smoothing;
        }

        UiTokens.DrawRoundedBorder(
            group, graphics, layout.Border, UiTokens.CardRadius, palette.Divider);

        if (!layout.Title.IsEmpty)
        {
            // Title notch: page color over the border line, then the
            // caption itself (mnemonic stripped; the access key still
            // works, it just is not underlined, matching the native
            // look until Alt is pressed).
            using (var notch = new SolidBrush(parentBack))
            {
                graphics.FillRectangle(notch, layout.Title);
            }

            var textRect = new Rectangle(
                layout.Title.X + group.LogicalToDeviceUnits(2), layout.Title.Y,
                Math.Max(1, layout.Title.Width - group.LogicalToDeviceUnits(4)),
                layout.Title.Height);
            TextRenderer.DrawText(
                graphics, title, group.Font, textRect, palette.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter
                    | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix
                    | TextFormatFlags.EndEllipsis);
        }
    }

    // Disabled captions: WinForms paints them in SystemColors.GrayText
    // whatever ForeColor says, which is 3.82:1 on the dark canvas and
    // 3.26:1 on a dark card. Repaint just the caption in DisabledText
    // (6.76/5.77:1 dark, 4.99/4.64:1 light) over the native one.
    // Enabled controls, high contrast (system pair is correct there)
    // and the check/radio glyph are never touched; keyboard focus
    // cannot land on a disabled control, so no focus cue is covered.
    private void HookDisabledText(Control control)
    {
        if (!disabledTextHooked.Add(control))
        {
            return;
        }

        control.Paint += PaintDisabledText;
        control.Disposed += (_, _) =>
        {
            disabledTextHooked.Remove(control);
            disabledFillBack.Remove(control);
        };
    }

    private void PaintDisabledText(object sender, PaintEventArgs e)
    {
        if (sender is not Control control || control.Enabled || control.IsDisposed
            || string.IsNullOrEmpty(control.Text))
        {
            return;
        }

        var palette = TransferTheme.SettingsPalette;
        if (palette.Contrast)
        {
            return;
        }

        var alignment = control switch
        {
            ButtonBase buttonBase => buttonBase.TextAlign,
            Label label => label.TextAlign,
            _ => ContentAlignment.MiddleCenter,
        };
        bool useMnemonic = control switch
        {
            ButtonBase buttonBase => buttonBase.UseMnemonic,
            Label label => label.UseMnemonic,
            _ => true,
        };
        var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPadding
            | (useMnemonic ? default : TextFormatFlags.NoPrefix);
        flags |= alignment switch
        {
            ContentAlignment.TopLeft or ContentAlignment.MiddleLeft
                or ContentAlignment.BottomLeft => TextFormatFlags.Left,
            ContentAlignment.TopRight or ContentAlignment.MiddleRight
                or ContentAlignment.BottomRight => TextFormatFlags.Right,
            _ => TextFormatFlags.HorizontalCenter,
        };
        flags |= alignment switch
        {
            ContentAlignment.TopLeft or ContentAlignment.TopCenter
                or ContentAlignment.TopRight => TextFormatFlags.Top,
            ContentAlignment.BottomLeft or ContentAlignment.BottomCenter
                or ContentAlignment.BottomRight => TextFormatFlags.Bottom,
            _ => TextFormatFlags.VerticalCenter,
        };

        Rectangle textRect = control.ClientRectangle;
        // Buttons carry their face color; transparent captions use
        // the effective card/canvas color the theme walk recorded.
        Color fill = control.BackColor.A == 255
            ? control.BackColor
            : disabledFillBack.TryGetValue(control, out var recorded)
                ? recorded
                : Color.Empty;
        if (fill.IsEmpty)
        {
            return;
        }

        Color fore = palette.DisabledText;
        switch (control)
        {
            case Button button:
                // Inside the flat border; the primary action also
                // drops its accent fill so disabled reads as disabled.
                textRect.Inflate(-1, -1);
                if (ReferenceEquals(button, buttonOK))
                {
                    fill = palette.DisabledBack;
                }

                if (button.AutoEllipsis)
                {
                    flags |= TextFormatFlags.EndEllipsis;
                }

                break;
            case CheckBox or RadioButton:
                // Caption only, glyph untouched. Non-left alignments
                // keep the native caption rather than risk covering
                // the glyph.
                if ((flags & TextFormatFlags.Left) == 0)
                {
                    return;
                }

                int glyph = control is CheckBox
                    ? CheckBoxRenderer.GetGlyphSize(e.Graphics, System.Windows.Forms.VisualStyles.CheckBoxState.UncheckedNormal).Width
                    : RadioButtonRenderer.GetGlyphSize(e.Graphics, System.Windows.Forms.VisualStyles.RadioButtonState.UncheckedNormal).Width;
                // The glyph-to-caption gap is a logical 2 units; at
                // 150/200% a hard-coded 2 device pixels crowds the
                // repainted caption against the glyph.
                int left = control.Padding.Left + glyph + control.LogicalToDeviceUnits(2);
                textRect = new Rectangle(
                    left, 0, Math.Max(0, control.ClientSize.Width - left), control.ClientSize.Height);
                break;
            case Label label when label.AutoEllipsis:
                flags |= TextFormatFlags.EndEllipsis;
                break;
        }

        if (textRect.Width <= 0 || textRect.Height <= 0)
        {
            return;
        }

        using (var brush = new SolidBrush(fill))
        {
            e.Graphics.FillRectangle(brush, textRect);
        }

        TextRenderer.DrawText(e.Graphics, control.Text, control.Font, textRect, fore, flags);
    }

    // Spacing scaled by whichever signal is larger: real DPI or font
    // height (large-text scaling without a DPI change). Same rule the
    // pairing guide uses, shared by the key row.
    private int ScaledSpacing(int logical) => Math.Max(
        LogicalToDeviceUnits(logical),
        (int)Math.Ceiling(logical * Font.Height / 16.0));

    internal static int KeyRowButtonWidth(int textWidth, int padding, int minimum) =>
        Math.Max(minimum, textWidth + padding);

    // Pure chain layout for the key row, left to right:
    // LabelEnc -> textBoxEnc -> copyKeyButton -> checkBoxShowKey ->
    // buttonNewKey, one scaled gap between neighbours, New Key flush
    // to the right inset. The text box takes the slack; RequiredWidth
    // is the group width at which it still gets its minimum, so the
    // caller can grow the window instead of overlapping neighbours
    // (the old code placed Show text without accounting for the copy
    // button at all, and the two overlapped).
    internal readonly record struct KeyRowLayoutResult(
        int LabelLeft, int TextBoxLeft, int TextBoxWidth,
        int CopyLeft, int ShowLeft, int NewKeyLeft, int RequiredWidth);

    internal static KeyRowLayoutResult KeyRowLayout(
        int clientWidth, int inset, int gap, int labelWidth,
        int copyWidth, int showWidth, int newKeyWidth, int minTextBoxWidth)
    {
        int required = inset + labelWidth + gap + minTextBoxWidth + gap
            + copyWidth + gap + showWidth + gap + newKeyWidth + inset;
        int newKeyLeft = clientWidth - inset - newKeyWidth;
        int showLeft = newKeyLeft - gap - showWidth;
        int copyLeft = showLeft - gap - copyWidth;
        int textBoxLeft = inset + labelWidth + gap;
        int textBoxWidth = Math.Max(1, copyLeft - gap - textBoxLeft);
        return new KeyRowLayoutResult(
            inset, textBoxLeft, textBoxWidth, copyLeft, showLeft,
            newKeyLeft, required);
    }

    // Token styling + chain placement for the whole key row, including
    // copyKeyButton (created in frmMatrix.cs with visual-style defaults
    // that ignored the palette, radius and button-height tokens).
    // Re-run on language change (translated captions change widths)
    // and on theme change: styling is re-applied every time, never
    // latched to the palette that happened to be current first.
    private void ArrangeKeyRow()
    {
        if (arrangingKeyRow || IsDisposed)
        {
            return;
        }

        arrangingKeyRow = true;
        try
        {
            var palette = TransferTheme.SettingsPalette;
            palette.Style(buttonNewKey);
            UiTokens.ApplyRoundedCorners(buttonNewKey, UiTokens.ButtonRadius);
            if (copyKeyButton != null)
            {
                palette.Style(copyKeyButton);
                UiTokens.ApplyRoundedCorners(copyKeyButton, UiTokens.ButtonRadius);
            }

            int buttonHeight = TokenButtonHeight(UiTokens.SmallButtonHeight);
            int buttonTop = Math.Max(0,
                textBoxEnc.Top + ((textBoxEnc.Height - buttonHeight) / 2));
            int padding = ScaledSpacing(24);
            int MeasureButton(string text, Font font) => TextRenderer.MeasureText(
                text, font, Size.Empty, TextFormatFlags.NoPrefix).Width;
            int newKeyWidth = KeyRowButtonWidth(
                MeasureButton(buttonNewKey.Text, buttonNewKey.Font),
                padding, ScaledSpacing(84));
            int copyWidth = 0;
            if (copyKeyButton != null)
            {
                // Size for the wider of the two captions so the
                // "Copied!" feedback never clips or shifts the row.
                int copyText = Math.Max(
                    MeasureButton(UiLanguage.Text("Copy key"), copyKeyButton.Font),
                    MeasureButton(UiLanguage.Text("Copied!"), copyKeyButton.Font));
                copyWidth = KeyRowButtonWidth(copyText, padding, ScaledSpacing(74));
            }

            int inset = ScaledSpacing(UiTokens.Space8);
            int gap = ScaledSpacing(UiTokens.Space8);
            int minTextBoxWidth = ScaledSpacing(140);
            var layout = KeyRowLayout(
                groupBoxKeySetup.ClientSize.Width, inset, gap, LabelEnc.Width,
                copyWidth, checkBoxShowKey.Width, newKeyWidth, minTextBoxWidth);
            if (layout.RequiredWidth > groupBoxKeySetup.ClientSize.Width)
            {
                // Grow the groups (and the form, capped at the working
                // area) rather than squeeze the key box or overlap the
                // chain; past the cap the page scrolls horizontally.
                int delta = layout.RequiredWidth - groupBoxKeySetup.ClientSize.Width;
                groupBoxKeySetup.Width += delta;
                groupBoxMachineMatrix.Width += delta;
                Width += CappedGrowth(delta, Width, SettingsWorkingArea.Width);
                layout = KeyRowLayout(
                    groupBoxKeySetup.ClientSize.Width, inset, gap, LabelEnc.Width,
                    copyWidth, checkBoxShowKey.Width, newKeyWidth, minTextBoxWidth);
                UpdateMainPageScrollFallback();
            }

            LabelEnc.Left = layout.LabelLeft;
            LabelEnc.Top = textBoxEnc.Top
                + Math.Max(0, (textBoxEnc.Height - LabelEnc.Height) / 2);
            textBoxEnc.Left = layout.TextBoxLeft;
            textBoxEnc.Width = layout.TextBoxWidth;
            if (copyKeyButton != null)
            {
                copyKeyButton.SetBounds(layout.CopyLeft, buttonTop, copyWidth, buttonHeight);
                // Tab order follows the visual chain.
                copyKeyButton.TabIndex = textBoxEnc.TabIndex + 1;
                checkBoxShowKey.TabIndex = copyKeyButton.TabIndex + 1;
            }

            checkBoxShowKey.Left = layout.ShowLeft;
            checkBoxShowKey.Top = textBoxEnc.Top
                + Math.Max(0, (textBoxEnc.Height - checkBoxShowKey.Height) / 2);
            buttonNewKey.SetBounds(layout.NewKeyLeft, buttonTop, newKeyWidth, buttonHeight);
        }
        finally { arrangingKeyRow = false; }
    }

    // Selected tab gets an accent underline instead of the flat-button
    // pressed look; the hovered tab lifts to the tint. OwnerDrawFixed
    // only: tab rectangles and arrow-key navigation stay native.
    // TabControl has no native tab mnemonics (an & in TabPage.Text is
    // inert and would break translation lookup), so Alt+1..Alt+9
    // selects a tab directly and the digit hint is drawn, underlined,
    // while keyboard cues are shown - the same moment Windows reveals
    // every other mnemonic underline.
    internal static int TabIndexForMnemonicKey(Keys keyData, int tabCount)
    {
        if ((keyData & Keys.Alt) == 0 || (keyData & (Keys.Control | Keys.Shift)) != 0)
        {
            return -1;
        }

        int code = (int)(keyData & Keys.KeyCode);
        int digit = code switch
        {
            >= (int)Keys.D1 and <= (int)Keys.D9 => code - (int)Keys.D1,
            >= (int)Keys.NumPad1 and <= (int)Keys.NumPad9 => code - (int)Keys.NumPad1,
            _ => -1,
        };
        return digit >= 0 && digit < tabCount ? digit : -1;
    }

    // The access key in a caption: the character after a single &,
    // upper-cased, or '\0' when there is none ("&&" is a literal &).
    internal static char MnemonicChar(string caption)
    {
        if (string.IsNullOrEmpty(caption))
        {
            return '\0';
        }

        for (int i = 0; i + 1 < caption.Length; i++)
        {
            if (caption[i] != '&')
            {
                continue;
            }

            if (caption[i + 1] == '&')
            {
                i++;
                continue;
            }

            return char.ToUpperInvariant(caption[i + 1]);
        }

        return '\0';
    }

    // Alt+<digit> belongs to the tabs, but a visible, enabled control
    // on the current page claiming the same digit as its mnemonic
    // wins: the tab handler must yield and let mnemonic processing
    // run. (The number-switch radio used to claim &1 and was eaten;
    // its mnemonic is D now, and this keeps any future caption from
    // silently losing to the tabs again.)
    internal static bool TabMnemonicYieldsToControl(
        int tabIndex, System.Collections.Generic.IEnumerable<char> pageMnemonics)
    {
        if (tabIndex < 0 || tabIndex > 8 || pageMnemonics == null)
        {
            return false;
        }

        char digit = (char)('1' + tabIndex);
        foreach (char mnemonic in pageMnemonics)
        {
            if (char.ToUpperInvariant(mnemonic) == digit)
            {
                return true;
            }
        }

        return false;
    }

    // Mnemonics a user could actually invoke on the selected page:
    // visible through every ancestor up to the page, and enabled.
    // Hidden legacy group boxes still hold captioned controls, and
    // those must not block tab switching.
    private System.Collections.Generic.List<char> SelectedPageMnemonics()
    {
        var mnemonics = new System.Collections.Generic.List<char>();
        TabPage page = tabControlSetting.SelectedTab;
        if (page == null)
        {
            return mnemonics;
        }

        void Walk(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                if (!child.Visible || !child.Enabled)
                {
                    continue;
                }

                bool useMnemonic = child switch
                {
                    ButtonBase button => button.UseMnemonic,
                    Label label => label.UseMnemonic,
                    _ => false,
                };
                if (useMnemonic)
                {
                    char mnemonic = MnemonicChar(child.Text);
                    if (mnemonic != '\0')
                    {
                        mnemonics.Add(mnemonic);
                    }
                }

                Walk(child);
            }
        }

        Walk(page);
        return mnemonics;
    }

    internal static int TabHoverIndex(Rectangle[] tabRects, Point location)
    {
        for (int i = 0; i < tabRects.Length; i++)
        {
            if (tabRects[i].Contains(location))
            {
                return i;
            }
        }

        return -1;
    }

    private void ConfigureTabStrip()
    {
        tabControlSetting.DrawMode = TabDrawMode.OwnerDrawFixed;
        tabControlSetting.DrawItem += DrawSettingsTab;
        tabControlSetting.SelectedIndexChanged += (_, _) => tabControlSetting.Invalidate();
        tabControlSetting.MouseMove += (_, e) =>
        {
            if (!tabControlSetting.IsHandleCreated)
            {
                return;
            }

            var rects = new Rectangle[tabControlSetting.TabCount];
            for (int i = 0; i < rects.Length; i++)
            {
                rects[i] = tabControlSetting.GetTabRect(i);
            }

            int hovered = TabHoverIndex(rects, e.Location);
            if (hovered != hoveredTabIndex)
            {
                hoveredTabIndex = hovered;
                tabControlSetting.Invalidate();
            }
        };
        tabControlSetting.MouseLeave += (_, _) =>
        {
            if (hoveredTabIndex != -1)
            {
                hoveredTabIndex = -1;
                tabControlSetting.Invalidate();
            }
        };
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            int index = TabIndexForMnemonicKey(e.KeyData, tabControlSetting.TabCount);
            if (index >= 0 && TabMnemonicYieldsToControl(index, SelectedPageMnemonics()))
            {
                // Leave the key unhandled so WinForms mnemonic
                // processing reaches the control claiming this digit.
                return;
            }

            if (index >= 0)
            {
                tabControlSetting.SelectedIndex = index;
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        };
        // Alt reveals keyboard cues; repaint so the digit hints appear
        // and disappear with the other mnemonic underlines.
        ChangeUICues += (_, _) => tabControlSetting.Invalidate();
    }

    private void DrawSettingsTab(object sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= tabControlSetting.TabPages.Count)
        {
            return;
        }

        var palette = TransferTheme.SettingsPalette;
        bool selected = e.Index == tabControlSetting.SelectedIndex;
        bool hovered = e.Index == hoveredTabIndex;
        Color back = selected ? palette.Canvas
            : hovered ? palette.TabHoverBack : palette.Surface;
        Color fore = selected || hovered ? palette.TabHoverText : palette.Secondary;
        if (palette.Contrast)
        {
            back = selected || hovered ? SystemColors.Highlight : SystemColors.Window;
            fore = selected || hovered ? SystemColors.HighlightText : SystemColors.WindowText;
        }

        using (var background = new SolidBrush(back))
        {
            e.Graphics.FillRectangle(background, e.Bounds);
        }

        string text = tabControlSetting.TabPages[e.Index].Text;
        // Mnemonic hint only while keyboard cues show, and only when it
        // fits beside the caption without ellipsizing either.
        string hint = ShowKeyboardCues && e.Index < 9 ? " &" + (e.Index + 1) : null;
        if (hint != null)
        {
            int needed = TextRenderer.MeasureText(
                text + hint.Replace("&", string.Empty), tabControlSetting.Font).Width
                + LogicalToDeviceUnits(UiTokens.Space8);
            if (needed > e.Bounds.Width)
            {
                hint = null;
            }
        }

        // NoPrefix for the caption itself (translated tab names carry
        // no mnemonic marker); the hint is drawn with its prefix so
        // the digit is underlined like a real access key.
        TextRenderer.DrawText(
            e.Graphics,
            hint == null ? text : text + hint,
            tabControlSetting.Font,
            e.Bounds,
            fore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                | (hint == null ? TextFormatFlags.NoPrefix : default)
                | TextFormatFlags.EndEllipsis);
        if (selected)
        {
            int thickness = Math.Max(2, LogicalToDeviceUnits(2));
            int inset = LogicalToDeviceUnits(UiTokens.Space8);
            using var accent = new SolidBrush(
                palette.Contrast ? SystemColors.Highlight : palette.Green);
            e.Graphics.FillRectangle(accent,
                e.Bounds.X + inset, e.Bounds.Bottom - thickness,
                Math.Max(1, e.Bounds.Width - (inset * 2)), thickness);
        }

        if ((e.State & DrawItemState.Focus) != 0)
        {
            // Explicit colors: the parameterless focus rectangle is
            // drawn for a light background and can vanish on the dark
            // selected tab.
            ControlPaint.DrawFocusRectangle(e.Graphics,
                Rectangle.Inflate(e.Bounds, -2, -2), fore, back);
        }
    }

    // Apply/Close live in a footer under every tab, not only on Machine
    // Setup: key, matrix and IP-mapping edits can be applied from the
    // page where they were made. The window grows by the footer height
    // so the tab pages keep their size.
    private void AddSettingsFooter()
    {
        var palette = TransferTheme.SettingsPalette;
        settingsFooter = new Panel
        {
            Name = "settingsFooter",
            Dock = DockStyle.Bottom,
            // Large text: 2px above/below the buttons instead of 4px,
            // returning the height to the tab pages (see
            // LargeTextChrome). Buttons stay centered either way.
            Height = TokenButtonHeight(UiTokens.ButtonHeight)
                + (LargeTextChrome ? LogicalToDeviceUnits(UiTokens.Space4) : LogicalToDeviceUnits(UiTokens.Space8)),
            BackColor = palette.Surface,
        };
        settingsFooter.Paint += (_, e) =>
        {
            // Fresh palette, not the creation-time capture, so the
            // divider follows a system theme switch.
            using var divider = new Pen(TransferTheme.SettingsPalette.Divider);
            e.Graphics.DrawLine(divider, 0, 0, settingsFooter.ClientSize.Width, 0);
        };
        palette.StylePrimary(buttonOK);
        palette.Style(buttonCancel);
        UiTokens.ApplyRoundedCorners(buttonOK, UiTokens.ButtonRadius);
        UiTokens.ApplyRoundedCorners(buttonCancel, UiTokens.ButtonRadius);
        settingsFooter.Controls.Add(buttonOK);
        settingsFooter.Controls.Add(buttonCancel);
        Controls.Add(settingsFooter);
        settingsFooter.SendToBack();
        Height += settingsFooter.Height;
        SizeChanged += (_, _) => ArrangeSettingsFooter();
        DpiChanged += (_, _) => ArrangeSettingsFooter();
        ArrangeSettingsFooter();
    }

    private void ArrangeSettingsFooter()
    {
        if (settingsFooter == null || IsDisposed || arrangingFooter
            || WindowState == FormWindowState.Minimized)
        {
            return;
        }

        arrangingFooter = true;
        try
        {
            int margin = LogicalToDeviceUnits(UiTokens.PageMargin);
            int gap = LogicalToDeviceUnits(UiTokens.Space8);
            int height = TokenButtonHeight(UiTokens.ButtonHeight);
            int y = Math.Max(0, (settingsFooter.ClientSize.Height - height) / 2);
            int WidthFor(Button button) => Math.Max(
                LogicalToDeviceUnits(88),
                TextRenderer.MeasureText(button.Text, button.Font).Width
                    + LogicalToDeviceUnits(32));
            int closeWidth = WidthFor(buttonCancel);
            int applyWidth = WidthFor(buttonOK);
            int closeLeft = settingsFooter.ClientSize.Width - margin - closeWidth;
            // Right edges line up with the File Transfers button above.
            buttonCancel.SetBounds(closeLeft, y, closeWidth, height);
            buttonOK.SetBounds(closeLeft - gap - applyWidth, y, applyWidth, height);

            // The legacy Resize handler (frmMatrix.cs) still positions
            // Apply/Close under the matrix and sizes the matrix from the
            // full client height; this runs after it (SizeChanged follows
            // Resize) and keeps the matrix inside its tab page, above the
            // footer, with the Two rows check clear of the page edge.
            if (tabPageMain.ClientSize.Height > 0)
            {
                int maxBottom = tabPageMain.ClientSize.Height
                    - LogicalToDeviceUnits(UiTokens.Space8);
                if (groupBoxMachineMatrix.Bottom > maxBottom
                    && !SettingsHeightAtWorkingAreaLimit)
                {
                    groupBoxMachineMatrix.Height = Math.Max(1,
                        maxBottom - groupBoxMachineMatrix.Top);
                }

                // At the working-area limit the matrix keeps its
                // measured height and the page scrolls to it instead of
                // squeezing the tiles; the footer itself is docked, so
                // clamping the form already keeps it on screen.
                checkBoxTwoRow.Top = Math.Max(0, groupBoxMachineMatrix.Height
                    - checkBoxTwoRow.Height - LogicalToDeviceUnits(UiTokens.Space8));
                UpdateMainPageScrollFallback();
            }
        }
        finally { arrangingFooter = false; }
    }

    private void RebuildLanguageComboItems()
    {
        // ComboBox items are not covered by UiLanguage.Apply; rebuild them from the
        // persisted values so selection survives the switch.
        EasyMouseOption easyMouseOption = (EasyMouseOption)Setting.Values.EasyMouse;
        comboBoxEasyMouseOption.Items.Clear();
        comboBoxEasyMouseOption.Items.AddRange(new object[]
        {
            UiLanguage.Text("Always"), UiLanguage.Text("Hold Ctrl"), UiLanguage.Text("Hold Shift"),
        });
        // Select by index, never by caption: the captions are translated,
        // so matching English text would clear the selection in Chinese.
        comboBoxEasyMouseOption.SelectedIndex = PortableEasyMouseActivationIndex(easyMouseOption);

        foreach (var (comboBox, hotkey) in new[]
        {
            (comboBoxLockMachine, Setting.Values.HotKeyLockMachine),
            (comboBoxReconnect, Setting.Values.HotKeyReconnect),
            (comboBoxSwitchToAllPC, Setting.Values.HotKeySwitch2AllPC),
            (comboBoxEasyMouse, Setting.Values.HotKeyToggleEasyMouse),
        })
        {
            comboBox.Items.Remove("None");
            comboBox.Items.Remove(UiLanguage.Text("None"));
            if (!comboBox.Items.Contains(UiLanguage.Text("None")))
            {
                comboBox.Items.Add(UiLanguage.Text("None"));
            }

            comboBox.Text = UiLanguage.Text(PortableHotkeyText(hotkey));
        }
    }

    // Pure layout for the File Transfers button, anchored to the language
    // bar: same height as the language selector, vertically centered in
    // the bar, right-aligned, and never wider than the space right of the
    // selector (so it cannot overlap the selector or stretch the window).
    internal static Rectangle FileTransfersButtonBounds(
        int clientWidth, Rectangle languageBar, int selectorRight, int selectorHeight, Size textSize, int gap)
    {
        int height = Math.Max(1, Math.Min(selectorHeight, languageBar.Height));
        int top = languageBar.Top + Math.Max(0, (languageBar.Height - height) / 2);
        int desiredWidth = textSize.Width + gap * 3;
        // No tab-strip constraint: the button lives in the language bar
        // (Dock Top) and the tab strip is the next row down inside the
        // Dock Fill tab control, so the two are vertically disjoint at
        // every scale. The old minLeft = tabStripRight + 2 cap squeezed
        // the button at 200% - where the six tabs nearly reach the
        // right margin - even though it could never touch a tab.
        int available = clientWidth - gap - (selectorRight + gap);
        int width = Math.Max(1, Math.Min(desiredWidth, available));
        return new Rectangle(clientWidth - gap - width, top, width, height);
    }

    internal readonly record struct LanguageBarLayout(Rectangle Selector, Rectangle Transfers);

    // Pure layout for the whole language bar: the selector and the
    // File Transfers button are one compact group - selector, one
    // Space8 gap, button - right-aligned so the button's right edge
    // keeps the page margin (and its line with the footer buttons),
    // instead of the selector stranded at the left edge with a blank
    // middle between the two controls. Both share the selector's
    // height, centered in the bar, so the button still ends above
    // the tab strip. At a narrow width the button (AutoEllipsis)
    // shrinks first and the selector caption stays whole; only when
    // even that cannot fit does the selector shrink, and the group
    // still starts at the left page margin without overlapping.
    internal static LanguageBarLayout LanguageBarBounds(
        int clientWidth, Rectangle languageBar, int selectorWidth, int selectorHeight,
        Size transfersTextSize, int pageMargin, int gap)
    {
        int height = Math.Max(1, Math.Min(selectorHeight, languageBar.Height));
        int top = languageBar.Top + Math.Max(0, (languageBar.Height - height) / 2);
        int selector = Math.Max(1, selectorWidth);
        int transfers = transfersTextSize.Width + (pageMargin * 3);
        int available = Math.Max(1, clientWidth - (pageMargin * 2) - gap);
        if (selector + transfers > available)
        {
            transfers = Math.Max(1, available - selector);
            if (selector + transfers > available)
            {
                selector = Math.Max(1, available - transfers);
            }
        }

        int transfersLeft = clientWidth - pageMargin - transfers;
        int selectorLeft = transfersLeft - gap - selector;
        return new LanguageBarLayout(
            new Rectangle(selectorLeft, top, selector, height),
            new Rectangle(transfersLeft, top, transfers, height));
    }

    private void AddFileTransfersButton()
    {
        var tabs = tabControlSetting;
        var transfers = new Button
        {
            Name = "showFileTransfers", Text = "File Transfers",
            Anchor = AnchorStyles.Top | AnchorStyles.Right, TabIndex = tabs.TabIndex + 1,
            AutoEllipsis = true,
        };
        TransferTheme.SettingsPalette.Style(transfers);
        UiTokens.ApplyRoundedCorners(transfers, UiTokens.ButtonRadius);
        toolTip.SetToolTip(transfers, "Show or restore the transfer window.");
        transfers.Click += (_, _) => TransferCenter.Review();

        bool arranging = false;
        void Arrange()
        {
            if (arranging || languagePanel == null || languageSelector == null
                || !languagePanel.IsHandleCreated || WindowState == FormWindowState.Minimized) return;
            arranging = true;
            try
            {
                // The selector's real height is only known once its
                // handle exists; re-fit the bar here so the button
                // height below follows it instead of the bar clamp.
                // Panel/form resizes re-enter Arrange, which the
                // arranging guard turns into no-ops.
                FitLanguageBarToSelector(growForm: true);
                // Page margin on the group's right edge, so the
                // button lines up with the footer buttons below; one
                // scaled Space8 between selector and button. The
                // selector width is re-measured every arrange, so a
                // language/font/DPI change re-compacts the group and
                // the dropdown list always fits its captions even if
                // a narrow window shrank the selector itself.
                int pageMargin = LogicalToDeviceUnits(UiTokens.PageMargin);
                int gap = ScaledSpacing(UiTokens.Space8);
                int selectorWidth = LanguageSelectorWidth();
                var text = TextRenderer.MeasureText(transfers.Text, transfers.Font);
                var layout = LanguageBarBounds(
                    ClientSize.Width, languagePanel.Bounds, selectorWidth,
                    languageSelector.Height, text, pageMargin, gap);
                languageSelector.DropDownWidth = selectorWidth;
                // Selector bounds are panel-relative; the layout is in
                // form space, like the button's.
                languageSelector.SetBounds(
                    layout.Selector.Left - languagePanel.Left,
                    layout.Selector.Top - languagePanel.Top,
                    layout.Selector.Width, layout.Selector.Height);
                transfers.Bounds = layout.Transfers;
            }
            finally { arranging = false; }
        }
        arrangeFileTransfersButton = Arrange;
        // Large text trims the tab strip's vertical padding (captions
        // are owner-drawn vertically centered, so 1px still clears
        // the text and the selected-tab underline); 100% and real
        // DPI scaling keep the roomier strip.
        tabs.Padding = new Point(4, LargeTextChrome ? 1 : 3);
        Controls.Add(transfers);
        transfers.BringToFront();
        SizeChanged += (_, _) => Arrange();
        languageSelector.FontChanged += (_, _) => Arrange();
        transfers.FontChanged += (_, _) => Arrange();
        tabs.FontChanged += (_, _) => Arrange();
        tabs.SizeChanged += (_, _) => Arrange();
        DpiChanged += (_, _) => Arrange();
        Shown += (_, _) => Arrange();
        Arrange();
    }

    private void ConfigurePortableMachineTiles()
    {
        if (portableMachineTilesConfigured)
        {
            return;
        }

        foreach (Machine machine in machines)
        {
            machine.ConfigurePortableArtwork();
        }

        portableMachineTilesConfigured = true;
        AllowDrop = false; // Tile movement is local pointer capture, not an OLE drop target.
        matrixSurface = new MatrixSurface(this);
        groupBoxMachineMatrix.Controls.Add(matrixSurface);
        DoubleBuffered = true;
        groupBoxMachineMatrix.SizeChanged += PortableMachineMatrix_SizeChanged;
        checkBoxTwoRow.CheckedChanged -= CheckBoxTwoRow_CheckedChanged;
        checkBoxTwoRow.CheckedChanged += CheckBoxTwoRow_PortableCheckedChanged;
        checkBoxTwoRow.LocationChanged += PortableMachineMatrix_SizeChanged;
        LayoutPortableMachineTiles();
        RefreshMatrixConnections();
    }

    private void CheckBoxTwoRow_PortableCheckedChanged(object sender, EventArgs e)
    {
        matrixSurface?.FinishDrag(false);
        // Changing row modes resizes the form and every machine tile. Prevent
        // WinForms from painting those intermediate bounds one control at a time.
        _ = NativeMethods.SendMessage(Handle, WmSetRedraw, IntPtr.Zero, IntPtr.Zero);

        SuspendLayout();
        tabPageMain.SuspendLayout();
        groupBoxMachineMatrix.SuspendLayout();

        try
        {
            matrixOneRow = !checkBoxTwoRow.Checked;
            Height = matrixOneRow ? formOrgHeight : formOrgHeight + ScaledSpacing(60);
            // Two rows at 200% can exceed the working area; clamp and
            // let the page scroll instead of losing the footer.
            ClampSettingsToWorkingArea();
            LayoutPortableMachineTiles();
            UpdateMainPageScrollFallback();
        }
        finally
        {
            groupBoxMachineMatrix.ResumeLayout(performLayout: true);
            tabPageMain.ResumeLayout(performLayout: true);
            ResumeLayout(performLayout: true);

            _ = NativeMethods.SendMessage(Handle, WmSetRedraw, new IntPtr(1), IntPtr.Zero);
            Invalidate(invalidateChildren: true);
            Update();
        }
    }

    private void PortableMachineMatrix_SizeChanged(object sender, EventArgs e)
    {
        LayoutPortableMachineTiles();
    }

    private void LayoutPortableMachineTiles()
    {
        if (!portableMachineTilesConfigured || machines[0] == null || layingOutMatrix)
        {
            return;
        }

        layingOutMatrix = true;
        try
        {
            matrixSurface?.FinishDrag(false);
            int rows = matrixOneRow ? 1 : 2;
            int columns = matrixOneRow ? 4 : 2;
            int sidePadding = Math.Max(12, groupBoxMachineMatrix.Font.Height);
            int rowGap = Math.Max(8, groupBoxMachineMatrix.Font.Height / 2);
            int titleWidth = Math.Max(1, groupBoxMachineMatrix.ClientSize.Width - (sidePadding * 2));
            int titleHeight = TextRenderer.MeasureText(
                groupBoxMachineMatrix.Text,
                groupBoxMachineMatrix.Font,
                new Size(titleWidth, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPadding).Height;
            int contentTop = titleHeight + rowGap;
            if (matrixGuide != null)
            {
                int guideWidth = Math.Max(1,
                    groupBoxMachineMatrix.ClientSize.Width - (sidePadding * 2));
                int guideHeight = TextRenderer.MeasureText(
                    matrixGuide.Text, matrixGuide.Font,
                    new Size(guideWidth, int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPadding).Height;
                matrixGuide.SetBounds(sidePadding, contentTop, guideWidth, guideHeight);
                contentTop = matrixGuide.Bottom + rowGap;
            }
            int contentBottom = checkBoxTwoRow.Top - rowGap;
            int availableHeight = Math.Max(1, contentBottom - contentTop);
            int availableWidth = Math.Max(1, groupBoxMachineMatrix.ClientSize.Width - (sidePadding * 2));
            int slotWidth = availableWidth / columns;
            // New controls are created after the form has scaled. Derive tile
            // width from the scaled matrix instead of their design-time width.
            int tileWidth = Math.Max(1, availableWidth / 4 - rowGap);
            foreach (var machine in machines) machine.Width = tileWidth;

            // Keep room for both native editing controls and usable monitor artwork
            // when text is larger without enlarging ordinary one-row windows.
            int minimumTileHeight = machines[0].NameEditor.PreferredHeight + (groupBoxMachineMatrix.Font.Height * 4) + 4;
            int requiredHeight = minimumTileHeight * rows + rowGap * (rows - 1);
            if (availableHeight < requiredHeight)
            {
                int deficit = requiredHeight - availableHeight;
                // Grow the form only up to the working area; any
                // remainder extends the matrix group and the tab page
                // scrolls to it, keeping the footer on screen.
                int growForm = CappedGrowth(deficit, Height, SettingsWorkingArea.Height);
                if (growForm > 0)
                {
                    Height += growForm;
                    if (formOrgHeight > 0)
                    {
                        formOrgHeight += growForm;
                    }
                }

                contentBottom = checkBoxTwoRow.Top - rowGap;
                availableHeight = Math.Max(1, contentBottom - contentTop);
                if (availableHeight < requiredHeight)
                {
                    int extend = requiredHeight - availableHeight;
                    groupBoxMachineMatrix.Height += extend;
                    checkBoxTwoRow.Top += extend;
                    contentBottom = checkBoxTwoRow.Top - rowGap;
                    availableHeight = Math.Max(1, contentBottom - contentTop);
                    UpdateMainPageScrollFallback();
                }
            }
            int maximumTileHeight = rows == 1
                ? availableHeight
                : Math.Max(1, (availableHeight - rowGap) / 2);
            int tileHeight = Math.Min(machines[0].PreferredPortableHeight, maximumTileHeight);
            int usedHeight = (tileHeight * rows) + (rowGap * (rows - 1));
            int startTop = contentTop + Math.Max(0, (availableHeight - usedHeight) / 2);


            for (int i = 0; i < machines.Length; i++)
            {
                int column = matrixOneRow ? i : i % 2;
                int row = matrixOneRow ? 0 : i / 2;

                machines[i].Height = tileHeight;
                machines[i].Left = sidePadding + (column * slotWidth) + Math.Max(0, (slotWidth - tileWidth) / 2);
                machines[i].Top = startTop + (row * (tileHeight + rowGap));
                machines[i].Visible = matrixSurface == null;
            }
            matrixSurface?.Arrange(new Rectangle(2, contentTop, Math.Max(1, groupBoxMachineMatrix.ClientSize.Width - 4), availableHeight));
        }
        finally { layingOutMatrix = false; }
    }

    private void ConfigurePortableOtherOptions()
    {
        // Remove unsupported settings. The settings layout supplies hover help
        // through enabled parents when an option is temporarily disabled.
        checkBoxDisableCAD.Visible = checkBoxHideLogo.Visible = false;
        checkBoxSameSubNet.Visible = checkBoxClipNetStatus.Visible = false;
        int mouseEdgeSwitchingTop = checkBoxClipNetStatus.Top;
        int activationTop = checkBoxSendLog.Top;

        checkBoxVKMap.Visible = false;
        checkBoxClipNetStatus.Top = checkBoxVKMap.Top;

        checkBoxShareClipboard.CheckedChanged += CheckBoxShareClipboard_PortableTextChanged;
        UpdatePortableTransferFileText();

        EasyMouseOption easyMouseOption = (EasyMouseOption)Setting.Values.EasyMouse;
        checkBoxMouseEdgeSwitching = new CheckBox
        {
            AutoSize = true,
            Checked = easyMouseOption != EasyMouseOption.Disable,
            Font = groupBoxOtherOptions.Font,
            Location = new Point(checkBoxVKMap.Left, mouseEdgeSwitchingTop),
            Name = "checkBoxMouseEdgeSwitching",
            TabIndex = checkBoxClipNetStatus.TabIndex + 1,
            Text = "Switch computers at screen edge",
            UseVisualStyleBackColor = true,
        };
        toolTip.SetToolTip(checkBoxMouseEdgeSwitching, "Move the pointer through a configured screen edge to switch computers.");
        checkBoxMouseEdgeSwitching.CheckedChanged += CheckBoxMouseEdgeSwitching_CheckedChanged;
        groupBoxOtherOptions.Controls.Add(checkBoxMouseEdgeSwitching);

        int activationRight = comboBoxEasyMouseOption.Right;
        comboBoxEasyMouseOption.TextChanged -= ComboBoxEasyMouseOption_TextChanged;
        comboBoxEasyMouseOption.Items.Clear();
        comboBoxEasyMouseOption.Items.AddRange(new object[] { "Always", "Hold Ctrl", "Hold Shift" });
        comboBoxEasyMouseOption.DropDownStyle = ComboBoxStyle.DropDownList;
        comboBoxEasyMouseOption.Width = Math.Max(
            comboBoxEasyMouseOption.Width,
            TextRenderer.MeasureText("Hold Shift", comboBoxEasyMouseOption.Font).Width + SystemInformation.VerticalScrollBarWidth + 10);
        comboBoxEasyMouseOption.Left = activationRight - comboBoxEasyMouseOption.Width;
        comboBoxEasyMouseOption.SelectedIndex = PortableEasyMouseActivationIndex(easyMouseOption);
        comboBoxEasyMouseOption.Enabled = checkBoxMouseEdgeSwitching.Checked;
        comboBoxEasyMouseOption.TabIndex = checkBoxTransferFile.TabIndex + 1;
        comboBoxEasyMouseOption.Top = activationTop;
        comboBoxEasyMouseOption.SelectedIndexChanged += ComboBoxEasyMouseActivation_SelectedIndexChanged;
        groupBoxOtherOptions.Controls.Add(comboBoxEasyMouseOption);

        labelEasyMouse.Text = "Activation:";
        labelEasyMouse.Left = checkBoxVKMap.Left;
        labelEasyMouse.Top = activationTop + ((comboBoxEasyMouseOption.Height - labelEasyMouse.Height) / 2);
        groupBoxOtherOptions.Controls.Add(labelEasyMouse);
    }

    // The activation combo is identified by index (Always / Hold Ctrl /
    // Hold Shift), never by its translated caption text.
    internal static int PortableEasyMouseActivationIndex(EasyMouseOption option)
    {
        return option switch
        {
            EasyMouseOption.Ctrl => 1,
            EasyMouseOption.Shift => 2,
            _ => 0,
        };
    }

    internal static EasyMouseOption PortableEasyMouseOptionAt(int index)
    {
        return index switch
        {
            1 => EasyMouseOption.Ctrl,
            2 => EasyMouseOption.Shift,
            _ => EasyMouseOption.Enable,
        };
    }

    private void CheckBoxMouseEdgeSwitching_CheckedChanged(object sender, EventArgs e)
    {
        comboBoxEasyMouseOption.Enabled = checkBoxMouseEdgeSwitching.Checked;
        if (syncingEasyMouseControls)
        {
            return;
        }

        Setting.Values.EasyMouse = checkBoxMouseEdgeSwitching.Checked
            ? (int)PortableEasyMouseOptionAt(comboBoxEasyMouseOption.SelectedIndex)
            : (int)EasyMouseOption.Disable;
    }

    private void ComboBoxEasyMouseActivation_SelectedIndexChanged(object sender, EventArgs e)
    {
        // Rebuilding the translated items clears and restores the index;
        // that must not write preferences.
        if (refreshingLanguage || syncingEasyMouseControls || comboBoxEasyMouseOption.SelectedIndex < 0)
        {
            return;
        }

        if (checkBoxMouseEdgeSwitching.Checked)
        {
            Setting.Values.EasyMouse = (int)PortableEasyMouseOptionAt(comboBoxEasyMouseOption.SelectedIndex);
        }
    }

    private void RefreshPortableEasyMouseControls()
    {
        if (checkBoxMouseEdgeSwitching == null)
        {
            return;
        }

        EasyMouseOption option = (EasyMouseOption)Setting.Values.EasyMouse;
        // Compare indexes only. Comparing the translated caption against
        // the English activation name mismatched every timer tick in
        // Chinese, cleared the selection and rewrote preferences.
        int activationIndex = PortableEasyMouseActivationIndex(option);
        bool enabled = option != EasyMouseOption.Disable;
        if (comboBoxEasyMouseOption.SelectedIndex == activationIndex
            && checkBoxMouseEdgeSwitching.Checked == enabled)
        {
            return;
        }

        // Syncing from the persisted value is not a user edit: suppress the
        // change handlers so the per-second refresh never writes prefs.
        syncingEasyMouseControls = true;
        try
        {
            comboBoxEasyMouseOption.SelectedIndex = activationIndex;
            checkBoxMouseEdgeSwitching.Checked = enabled;
            comboBoxEasyMouseOption.Enabled = enabled;
        }
        finally
        {
            syncingEasyMouseControls = false;
        }
    }

    private void CheckBoxShareClipboard_PortableTextChanged(object sender, EventArgs e)
    {
        UpdatePortableTransferFileText();
    }

    private void UpdatePortableTransferFileText()
    {
        checkBoxTransferFile.Text = "Allow file transfers" + (Setting.Values.TransferFileIsGpoConfigured ? " [Managed]" : "");
        toolTip.SetToolTip(checkBoxShareClipboard,
            "Share copied text and images between PCs. Files and folders stay local until you drag them to another PC.");
        toolTip.SetToolTip(checkBoxTransferFile,
            "Drag files and folders between PCs. Requires Share Clipboard to be enabled.\n\nDefault: On.");
    }

    private void ConfigurePortableShortcutControls()
    {
        // These legacy rows have no active backing behavior in the current MWB engine.
        // Hiding them is clearer than showing disabled controls left over from PowerToys.
        labelShowSettings.Visible = comboBoxShowSettings.Visible = false;
        labelExitMM.Visible = comboBoxExitMM.Visible = false;
        labelScreenCapture.Visible = comboBoxScreenCapture.Visible = false;

        comboBoxSwitchToAllPC.Items.Remove("Ctrl*3");
        ConfigurePortableNoneChoice(comboBoxLockMachine);
        ConfigurePortableNoneChoice(comboBoxReconnect);
        ConfigurePortableNoneChoice(comboBoxSwitchToAllPC);
        ConfigurePortableNoneChoice(comboBoxEasyMouse);
        radioButtonDisable.Text = "&None";

        checkBoxEnableKeyboardShortcuts = new CheckBox
        {
            AutoSize = true,
            Checked = Setting.Values.KeyboardShortcutsEnabled,
            Font = groupBoxShortcuts.Font,
            Location = new Point(labelSwitchBetweenMachine.Left, labelSwitchBetweenMachine.Top),
            Name = "checkBoxEnableKeyboardShortcuts",
            TabIndex = radioButtonF1.TabIndex - 1,
            UseVisualStyleBackColor = true,
        };
        toolTip.SetToolTip(checkBoxEnableKeyboardShortcuts, "Master switch for every keyboard shortcut listed below. Assignments are preserved while off.");
        checkBoxEnableKeyboardShortcuts.CheckedChanged += CheckBoxEnableKeyboardShortcuts_CheckedChanged;
        groupBoxShortcuts.Controls.Add(checkBoxEnableKeyboardShortcuts);

        groupBoxShortcuts.SizeChanged += GroupBoxShortcuts_SizeChanged;
        LayoutPortableShortcutControls();

        comboBoxLockMachine.Text = PortableHotkeyText(Setting.Values.HotKeyLockMachine);
        comboBoxReconnect.Text = PortableHotkeyText(Setting.Values.HotKeyReconnect);
        comboBoxSwitchToAllPC.Text = PortableHotkeyText(Setting.Values.HotKeySwitch2AllPC);
        comboBoxEasyMouse.Text = PortableHotkeyText(Setting.Values.HotKeyToggleEasyMouse);
        UpdatePortableShortcutControlState();
    }

    private static void ConfigurePortableNoneChoice(ComboBox comboBox)
    {
        comboBox.Items.Remove("Disable");
        if (!comboBox.Items.Contains("None"))
        {
            comboBox.Items.Add("None");
        }
    }

    private void CheckBoxEnableKeyboardShortcuts_CheckedChanged(object sender, EventArgs e)
    {
        Setting.Values.KeyboardShortcutsEnabled = checkBoxEnableKeyboardShortcuts.Checked;
        UpdatePortableShortcutControlState();
    }

    private void UpdatePortableShortcutControlState()
    {
        bool enabled = checkBoxEnableKeyboardShortcuts.Checked;
        checkBoxEnableKeyboardShortcuts.Text = UiLanguage.Text("Enable keyboard shortcuts");

        foreach (Control control in new Control[]
        {
            labelSwitchBetweenMachine,
            radioButtonF1,
            radioButtonNum,
            radioButtonDisable,
            labelLockMachine,
            comboBoxLockMachine,
            labelSwitch2AllPCMode,
            comboBoxSwitchToAllPC,
            labelReconnect,
            comboBoxReconnect,
            LabelToggleEasyMouse,
            comboBoxEasyMouse,
        })
        {
            control.Enabled = enabled;
        }
    }

    private void GroupBoxShortcuts_SizeChanged(object sender, EventArgs e)
    {
        LayoutPortableShortcutControls();
    }

    private void LayoutPortableShortcutControls()
    {
        // The shortcut group grows with the Settings window. Keep the master switch
        // and three assignment rows centered and evenly separated.
        int groupHeight = groupBoxShortcuts.ClientSize.Height;
        int rowGap = Math.Clamp((groupHeight - 48) / 3, 24, 58);
        int contentHeight = rowGap * 3;
        int firstRowCenter = Math.Max(14, (groupHeight - contentHeight) / 2);

        if (firstRowCenter + contentHeight > groupHeight - 14)
        {
            firstRowCenter = Math.Max(14, groupHeight - 14 - contentHeight);
        }

        CenterControlsVertically(
            firstRowCenter,
            checkBoxEnableKeyboardShortcuts);
        CenterControlsVertically(
            firstRowCenter + rowGap,
            labelSwitchBetweenMachine,
            radioButtonF1,
            radioButtonNum,
            radioButtonDisable);
        CenterControlsVertically(
            firstRowCenter + (rowGap * 2),
            labelLockMachine,
            comboBoxLockMachine,
            labelSwitch2AllPCMode,
            comboBoxSwitchToAllPC);
        CenterControlsVertically(
            firstRowCenter + (rowGap * 3),
            labelReconnect,
            comboBoxReconnect,
            LabelToggleEasyMouse,
            comboBoxEasyMouse);
    }

    private static void CenterControlsVertically(int centerY, params Control[] controls)
    {
        foreach (Control control in controls)
        {
            control.Top = centerY - (control.Height / 2);
        }
    }

    private static string PortableHotkeyText(HotkeySettings hotkey)
    {
        return hotkey == null || hotkey.IsEmpty() || hotkey.Code < 'A' || hotkey.Code > 'Z'
            ? "None"
            : ((char)hotkey.Code).ToString();
    }

    private static HotkeySettings PortableCtrlAltHotkey(string selection)
    {
        if (string.IsNullOrWhiteSpace(selection)
            || selection.Contains("Disable", StringComparison.OrdinalIgnoreCase)
            || selection.Contains("None", StringComparison.OrdinalIgnoreCase))
        {
            return new HotkeySettings();
        }

        char key = char.ToUpperInvariant(selection[0]);
        return key is >= 'A' and <= 'Z'
            ? new HotkeySettings(false, true, true, false, key)
            : new HotkeySettings();
    }

    private void InstallPortableCopyButton_Click(object sender, EventArgs e)
    {
        if (!PortableApplication.PromptToInstallCurrentPortableCopy(this))
        {
            Hide();
            Common.MainForm?.Quit(cleanup: true, isFormClosing: false);
        }
    }
}

#endif
