// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if PORTABLE_SINGLE_FILE

using System;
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
    private FlowLayoutPanel languagePanel;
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
        if (SystemInformation.HighContrast)
        {
            // The Designer paints tab pages a fixed light beige, which hides
            // light high-contrast text; use system colors instead.
            foreach (TabPage page in tabControlSetting.TabPages)
            {
                page.BackColor = SystemColors.Control;
                page.ForeColor = SystemColors.ControlText;
            }
        }

        ConfigurePortableOtherOptions();
        ConfigurePortableShortcutControls();
        LayoutPortableSettingsPages();
        AddNetworkTab();
        AddPortableSettingsTab();
        AddAboutTab();
        InitializeLanguageSelector();
        AddFileTransfersButton();
        AddSettingsFooter();
        ApplyTokenColors();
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
        UiLanguage.Changed += UiLanguage_Changed;
        Disposed += (_, _) => UiLanguage.Changed -= UiLanguage_Changed;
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

    private void ConfigurePairingGuide()
    {
        var guide = new Label
        {
            Name = "pairingGuide",
            AutoSize = false,
            AutoEllipsis = true,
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
                int height = guide.Font.Height + 2;
                int buttonBottom = buttonNewKey.Bottom;
                if (copyKeyButton != null)
                {
                    buttonBottom = Math.Max(buttonBottom, copyKeyButton.Bottom);
                }

                int top = PairingGuideTop(textBoxEnc.Bottom, buttonBottom, Spacing(UiTokens.Space4));
                guide.SetBounds(inset, top, width, height);
                int deficit = PairingGuideRequiredHeight(top, height, Spacing(6))
                    - groupBoxKeySetup.ClientSize.Height;
                if (deficit > 0)
                {
                    // Grow the key group and push the matrix down instead
                    // of letting the guide overlap the key row or clip
                    // against the group border.
                    groupBoxKeySetup.Height += deficit;
                    groupBoxMachineMatrix.Top = groupBoxKeySetup.Bottom
                        + Spacing(UiTokens.Space8);
                    Height += deficit;
                    if (formOrgHeight > 0)
                    {
                        formOrgHeight += deficit;
                    }
                }
            }
            finally { placingPairingGuide = false; }
        }

        groupBoxKeySetup.Controls.Add(guide);
        groupBoxKeySetup.SizeChanged += (_, _) => Place();
        // LocationChanged matters as much as SizeChanged: ApplyTokenColors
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

    private void InitializeLanguageSelector()
    {
        var palette = TransferTheme.SettingsPalette;
        int selectorHeight = TokenButtonHeight(UiTokens.SmallButtonHeight);
        var panel = languagePanel = new FlowLayoutPanel
        {
            Name = "languagePanel",
            Dock = DockStyle.Top,
            Height = selectorHeight + LogicalToDeviceUnits(UiTokens.Space4),
            Padding = new Padding(
                LogicalToDeviceUnits(UiTokens.PageMargin),
                LogicalToDeviceUnits(2),
                LogicalToDeviceUnits(UiTokens.PageMargin),
                LogicalToDeviceUnits(2)),
            WrapContents = false,
            BackColor = palette.Surface,
        };
        panel.Paint += (_, e) =>
        {
            using var divider = new Pen(palette.Divider);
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
            Width = LogicalToDeviceUnits(140),
            Height = selectorHeight,
            Margin = Padding.Empty,
            BackColor = palette.Canvas,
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
        Height += panel.Height;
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
        // Final settle: token font / translated captions above may have
        // moved the key row after ConfigurePairingGuide first placed it.
        placePairingGuide?.Invoke();
        ArrangeSettingsFooter();
        tabControlSetting.Invalidate();
        EnsureOtherOptionsFits();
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
    private int TokenButtonHeight(int token) =>
        Math.Max(LogicalToDeviceUnits(token), Font.Height + LogicalToDeviceUnits(8));

    private void ApplyTokenColors()
    {
        var palette = TransferTheme.SettingsPalette;
        BackColor = palette.Canvas;
        ForeColor = palette.Text;
        tabControlSetting.BackColor = palette.Surface;
        foreach (TabPage page in tabControlSetting.TabPages)
        {
            page.BackColor = palette.Canvas;
            page.ForeColor = palette.Text;
        }

        groupBoxKeySetup.ForeColor = palette.Text;
        groupBoxMachineMatrix.ForeColor = palette.Text;
        textBoxEnc.BackColor = palette.Canvas;
        textBoxEnc.ForeColor = palette.Text;
        textBoxEnc.BorderStyle = BorderStyle.FixedSingle;
        palette.Style(buttonNewKey);
        buttonNewKey.Height = TokenButtonHeight(UiTokens.SmallButtonHeight);
        buttonNewKey.Top = Math.Max(0,
            textBoxEnc.Top + ((textBoxEnc.Height - buttonNewKey.Height) / 2));
        UiTokens.ApplyRoundedCorners(buttonNewKey, UiTokens.ButtonRadius);
        // The 9pt token font widens the auto-sized key-row labels; keep
        // them clear of the key box and the New Key button.
        int labelClearance = LogicalToDeviceUnits(UiTokens.Space8);
        if (LabelEnc.Right + labelClearance > textBoxEnc.Left)
        {
            int shift = LabelEnc.Right + labelClearance - textBoxEnc.Left;
            textBoxEnc.Left += shift;
            textBoxEnc.Width = Math.Max(1, textBoxEnc.Width - shift);
        }

        checkBoxShowKey.Left = Math.Max(textBoxEnc.Right + labelClearance,
            buttonNewKey.Left - checkBoxShowKey.Width - labelClearance);
        checkBoxShowKey.Top = textBoxEnc.Top
            + Math.Max(0, (textBoxEnc.Height - checkBoxShowKey.Height) / 2);
    }

    // Selected tab gets an accent underline instead of the flat-button
    // pressed look. OwnerDrawFixed only: tab rectangles, keyboard
    // navigation and mnemonics stay with the native control.
    private void ConfigureTabStrip()
    {
        tabControlSetting.DrawMode = TabDrawMode.OwnerDrawFixed;
        tabControlSetting.DrawItem += DrawSettingsTab;
        tabControlSetting.SelectedIndexChanged += (_, _) => tabControlSetting.Invalidate();
    }

    private void DrawSettingsTab(object sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= tabControlSetting.TabPages.Count)
        {
            return;
        }

        var palette = TransferTheme.SettingsPalette;
        bool selected = e.Index == tabControlSetting.SelectedIndex;
        using (var background = new SolidBrush(selected ? palette.Canvas : palette.Surface))
        {
            e.Graphics.FillRectangle(background, e.Bounds);
        }

        TextRenderer.DrawText(
            e.Graphics,
            tabControlSetting.TabPages[e.Index].Text,
            tabControlSetting.Font,
            e.Bounds,
            selected ? palette.Text : palette.Secondary,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter
                | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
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
            ControlPaint.DrawFocusRectangle(e.Graphics,
                Rectangle.Inflate(e.Bounds, -2, -2));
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
            Height = TokenButtonHeight(UiTokens.ButtonHeight) + LogicalToDeviceUnits(UiTokens.Space8),
            BackColor = palette.Surface,
        };
        settingsFooter.Paint += (_, e) =>
        {
            using var divider = new Pen(palette.Divider);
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
                if (groupBoxMachineMatrix.Bottom > maxBottom)
                {
                    groupBoxMachineMatrix.Height = Math.Max(1,
                        maxBottom - groupBoxMachineMatrix.Top);
                }

                checkBoxTwoRow.Top = Math.Max(0, groupBoxMachineMatrix.Height
                    - checkBoxTwoRow.Height - LogicalToDeviceUnits(UiTokens.Space8));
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
        int clientWidth, Rectangle languageBar, int selectorRight, int selectorHeight, Size textSize, int gap,
        int minLeft = 0)
    {
        int height = Math.Max(1, Math.Min(selectorHeight, languageBar.Height));
        int top = languageBar.Top + Math.Max(0, (languageBar.Height - height) / 2);
        int desiredWidth = textSize.Width + gap * 3;
        // minLeft is the tab strip's right edge (+ clearance): at 200%
        // text scaling the six tabs reach almost to the right margin,
        // and a full-width button would touch the last tab. Capping the
        // width moves the left edge right instead of overlapping.
        int available = clientWidth - gap - Math.Max(selectorRight + gap, minLeft);
        int width = Math.Max(1, Math.Min(desiredWidth, available));
        return new Rectangle(clientWidth - gap - width, top, width, height);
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
                // Page margin, so the button's right edge lines up with
                // the footer buttons and the language selector's left.
                int gap = LogicalToDeviceUnits(UiTokens.PageMargin);
                var text = TextRenderer.MeasureText(transfers.Text, transfers.Font);
                // Selector bounds are panel-relative; convert to form space.
                int selectorRight = languagePanel.Left + languageSelector.Right;
                int tabStripRight = 0;
                if (tabs.IsHandleCreated)
                {
                    for (int i = 0; i < tabs.TabCount; i++)
                    {
                        tabStripRight = Math.Max(tabStripRight, tabs.Left + tabs.GetTabRect(i).Right);
                    }
                }

                transfers.Bounds = FileTransfersButtonBounds(
                    ClientSize.Width, languagePanel.Bounds, selectorRight, languageSelector.Height, text, gap,
                    minLeft: tabStripRight + 2);
            }
            finally { arranging = false; }
        }
        arrangeFileTransfersButton = Arrange;
        tabs.Padding = new Point(4, 3);
        Controls.Add(transfers);
        transfers.BringToFront();
        SizeChanged += (_, _) => Arrange();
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
            Height = matrixOneRow ? formOrgHeight : formOrgHeight + 60;
            LayoutPortableMachineTiles();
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
                Height += requiredHeight - availableHeight;
                contentBottom = checkBoxTwoRow.Top - rowGap;
                availableHeight = Math.Max(1, contentBottom - contentTop);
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
