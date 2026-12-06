using System;
using System.Collections.Generic;
using System.Globalization;
using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class ThemePageView : IViewPage, IViewAnimationPatch
{
    private readonly IViewHostActions _actions;
    private readonly UiScrollState _scroll = new();
    private readonly Dictionary<string, Action> _clicks = new(StringComparer.Ordinal);

    private UiRect _viewportRect;
    private UiRect _opacitySliderRect;
    private UiRect _osdWidthSliderRect;
    private UiRect _osdFontSliderRect;
    private UiRect _osdFadeInSliderRect;
    private UiRect _osdFadeOutSliderRect;
    private UiRect _panelHeightSliderRect;

    private UiRect _hexBoxRect;
    private string? _draggingSlider;
    private double _initialSliderValue;
    private bool _osdMoreExpanded;
    private ColorPickerWindow? _pickerWindow;

    internal ThemePageView(IViewHostActions actions)
    {
        _actions = actions;
    }

    public void OnActivated() { }

    public void OnDeactivated()
    {
        FinishSliderDrag(preview: false);
        ClearBackgroundPress();
        FinishAnimationPatches();
        _previewTabsHit = null;
        CloseEditorWindows();
        if (_previewShared) UpdateSharedPreviewVisibility(false);
    }

    public void OnCaptureLost()
    {
        FinishSliderDrag(preview: false);
        ClearBackgroundPress();
        _scroll.EndDrag();
        _actions.Invalidate();
    }

    public void OnFocusLost()
    {
        if (ClearBackgroundPress()) _actions.Invalidate();
    }

    public void RefreshData() => _actions.Invalidate();

    public void Render(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect contentRect)
    {
        _clicks.Clear();
        _previewTabsBounds = default;
        _viewportRect = contentRect;
        var cfg = _actions.Config;

        string pageHint = L10n.T("Th.PageHint");
        float hintH = D2dSharedContext.Instance.MeasureText(pageHint, UiMetrics.FontFamily, 11.5f, 400, contentRect.Width, 60f, wrap: true).Height;

        float accentWidth = contentRect.Width - UiMetrics.ScrollBarWidth - 4f - 2f * AccentCardInset;
        var accent = MeasureAccentCard(accentWidth);
        float card1H = accent.Height + 2f * AccentCardVerticalInset;
        float card2H = 148f;
        float headerWidth = contentRect.Width - UiMetrics.ScrollBarWidth - 44f;
        var osdHeader = MeasureActionHeader(headerWidth, "Theme.OsdAppearanceSettings", "Th.OsdHint",
            _actions.Host.IsOsdAdjusting ? "Exp.OsdAdjustCancel" : "Exp.OsdAdjust", "Exp.OsdReset");
        var panelHeader = MeasureActionHeader(headerWidth, "Exp.PanelPosSection", "Th.PanelHint",
            _actions.Host.IsPanelAdjusting ? "Exp.PanelPosAdjustCancel" : "Exp.PanelPosAdjust", "Exp.PanelPosReset");
        float card3H = 266f + osdHeader.ExtraHeight + (_osdMoreExpanded ? 164f : 0f);
        float card4H = 308f + panelHeader.ExtraHeight;
        float totalH = 33f + hintH + 20f + card1H + 14f + card2H + 14f + card3H + 14f + card4H + 16f;

        _scroll.ViewportHeight = contentRect.Height;
        _scroll.ContentHeight = totalH;
        _scroll.Clamp();

        float w = _scroll.MaxOffset > 0.5f ? contentRect.Width - UiMetrics.ScrollBarWidth - 4f : contentRect.Width;

        g.PushClip(contentRect);
        hit.PushClip(contentRect);
        float y = contentRect.Y - _scroll.Offset;

        g.DrawText(L10n.T("Nav.Theme"), new UiRect(contentRect.X, y, w, 28f), t.TextPrimary, 22f, 600);
        y += 33f;
        g.DrawText(pageHint, new UiRect(contentRect.X, y, w, hintH + 2f), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: false);
        y += hintH + 20f;

        var card1 = new UiRect(contentRect.X, y, w, card1H);
        bool accentVisible = card1.Bottom > contentRect.Y && card1.Y < contentRect.Bottom;
        if (_previewShared) UpdateSharedPreviewVisibility(accentVisible);
        if (accentVisible)
        {
            UiPrimitives.DrawCard(g, t, card1, UiMetrics.CardCornerRadius);
            RenderAccentCard(g, t, hit, card1.Deflate(AccentCardInset, AccentCardVerticalInset), accent);
        }
        y += card1H + 14f;

        var card2 = new UiRect(contentRect.X, y, w, card2H);
        UiPrimitives.DrawCard(g, t, card2, UiMetrics.CardCornerRadius);
        RenderOpacityCard(g, t, hit, card2.Deflate(18f), cfg);
        y += card2H + 14f;

        var card3 = new UiRect(contentRect.X, y, w, card3H);
        UiPrimitives.DrawCard(g, t, card3, 16f);
        RenderOsdCard(g, t, hit, card3.Deflate(20f), cfg, osdHeader);
        y += card3H + 14f;

        var card4 = new UiRect(contentRect.X, y, w, card4H);
        UiPrimitives.DrawCard(g, t, card4, 16f);
        RenderPanelCard(g, t, hit, card4.Deflate(20f), cfg, panelHeader);

        hit.PopClip();
        g.PopClip();
        _scroll.Draw(g, t, hit, "th.scroll", contentRect);
    }

    private const float AccentCardInset = 30f;
    private const float AccentCardVerticalInset = 22f;
    private const float AccentControlGap = 10f;
    private const float AccentPreviewGap = 18f;
    private const float AccentPreviewHeight = 184f;
    private const float AccentControlsTop = 58f;
    private const float AccentButtonHeight = 38f;
    private const float AccentButtonFont = 13.5f;
    private const float AccentRowGap = 12f;
    private readonly record struct AccentSizing(string PickLabel, string MainLabel, string QuickLabel,
        PreviewTabsSizing PreviewTabs, float HexColumnWidth, float PickerColumnWidth, float PreviewWidth,
        bool PreviewBelow, float Height);

    private static AccentSizing MeasureAccentCard(float width)
    {
        string pick = L10n.T("Th.ChooseColor");
        string main = L10n.T(MainBackgroundLabel);
        string quick = L10n.T(QuickBackgroundLabel);
        float hexMinWidth = MathF.Ceiling(D2dSharedContext.Instance.MeasureText("#FFFFFF", UiMetrics.MonoFontFamily,
            AccentButtonFont, 400, width, AccentButtonHeight, false).Width) + 52f;
        float hexColumnWidth = MathF.Max(MeasureButton(main), hexMinWidth);
        float pickerColumnWidth = MathF.Max(MeasureButton(pick), MeasureButton(quick));
        float controlsWidth = hexColumnWidth + AccentControlGap + pickerColumnWidth;
        var tabs = MeasurePreviewTabs(width);
        float minPreviewWidth = MathF.Max(200f, tabs.RequiredWidth);
        float roomForPreview = width - AccentPreviewGap - controlsWidth;
        bool previewBelow = roomForPreview < minPreviewWidth;
        float previewWidth = previewBelow ? width
            : Math.Clamp(width * .40f, minPreviewWidth, roomForPreview);
        float controlsHeight = AccentControlsTop + 2f * AccentButtonHeight + AccentRowGap;
        float height = previewBelow ? controlsHeight + AccentPreviewGap + AccentPreviewHeight
            : MathF.Max(controlsHeight, AccentPreviewHeight);
        return new(pick, main, quick, tabs, hexColumnWidth, pickerColumnWidth, previewWidth, previewBelow, height);

        float MeasureButton(string label)
        {
            float textWidth = D2dSharedContext.Instance.MeasureText(label, UiMetrics.FontFamily,
                AccentButtonFont, 400, width, AccentButtonHeight, false).Width;
            return MathF.Max(104f, MathF.Ceiling(textWidth) + 42f);
        }
    }

    private void RenderAccentCard(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect inner, AccentSizing sizing)
    {
        float leftWidth = sizing.PreviewBelow ? inner.Width : inner.Width - sizing.PreviewWidth - AccentPreviewGap;
        g.DrawText(L10n.T("Th.CustomTitle"), new UiRect(inner.X, inner.Y, leftWidth, 24f), t.TextPrimary, 16f, 600);
        g.DrawText(L10n.T("Th.CustomHint"), new UiRect(inner.X, inner.Y + 27f, leftWidth, 20f), t.TextSecondary, 12.5f, 400);

        float columnSpace = MathF.Max(0f, leftWidth - AccentControlGap);
        float columnScale = MathF.Min(1f, columnSpace / (sizing.HexColumnWidth + sizing.PickerColumnWidth));
        float rowY = inner.Y + AccentControlsTop;

        _hexBoxRect = new UiRect(inner.X, rowY, sizing.HexColumnWidth * columnScale, AccentButtonHeight);
        UiPrimitives.DrawTextBox(g, t, hit, "th.hex", _hexBoxRect, t.Accent.ToHexRgb(), "#2F80ED",
            _actions.ActiveInlineEditTag == "th.hex", mono: true, fontSize: AccentButtonFont, swatch: t.Accent);
        _clicks["th.hex"] = () =>
        {
            _actions.StartInlineEdit("th.hex", _hexBoxRect, t.Accent.ToHexRgb(), null, (val, _) => CommitHex(val), mono: true);
        };

        var pickBtn = new UiRect(_hexBoxRect.Right + AccentControlGap, rowY,
            sizing.PickerColumnWidth * columnScale, AccentButtonHeight);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "th.chooseColor", pickBtn, sizing.PickLabel, fontSize: AccentButtonFont, icon: UiIcon.Theme);
        _clicks["th.chooseColor"] = OpenColorPicker;

        float pictureY = rowY + AccentButtonHeight + AccentRowGap;
        var mainBtn = _hexBoxRect with { Y = pictureY };
        var quickBtn = pickBtn with { Y = pictureY };
        RenderBackgroundButton(g, t, hit, mainBtn, sizing.MainLabel, shared: false);
        RenderBackgroundButton(g, t, hit, quickBtn, sizing.QuickLabel, shared: true);

        var prevRect = sizing.PreviewBelow
            ? new UiRect(inner.X, inner.Bottom - AccentPreviewHeight, inner.Width, AccentPreviewHeight)
            : new UiRect(inner.Right - sizing.PreviewWidth, inner.Y, sizing.PreviewWidth, AccentPreviewHeight);
        RenderThemePreview(g, t, hit, prevRect, sizing.PreviewTabs);
    }

    private void RenderThemePreview(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect rect, PreviewTabsSizing tabs)
    {
        g.FillRoundedRect(rect, 11f, t.SurfaceAlt);
        var inner = rect.Deflate(PreviewInset);
        RenderBackgroundPreviewTabs(g, t, hit, inner, tabs);

        var canvas = inner.Deflate(0f, PreviewSwitchHeight + 8f, 0f, 0f);
        var layout = GetPreviewLayout(_previewShared);
        var image = layout.HasValue && HasBackgroundImage(_previewShared) ? _actions.Host.Backgrounds.Get(_previewShared,
            canvas.Width * _actions.OwnerWindow.DpiScale, canvas.Height * _actions.OwnerWindow.DpiScale) : null;
        UiPrimitives.DrawGhostIconButton(g, t, hit, EditBackground, new UiRect(inner.Right - 26f, inner.Y, 26f, 26f),
            UiIcon.Edit, enabled: image != null, tooltip: L10n.T("Th.BgEditCrop"));
        if (image != null) _clicks[EditBackground] = OpenBackgroundCrop;
        if (layout is { } ready)
            BackgroundCropCanvas.Draw(g, t, hit, canvas, ready, _previewShared, image, BackgroundCrops.From(_actions.Config));
        else
        {
            g.FillRoundedRect(canvas, 8f, t.WindowBg);
            g.DrawRoundedRect(canvas, 8f, t.Border);
            g.DrawText(L10n.T("Tray.Loading"), canvas, t.TextSecondary, 11.5f, 400, UiTextAlign.Center, UiVertAlign.Center);
        }
    }

    internal static void DrawMainPreviewControls(D2dTarget g, UiThemePalette t, UiRect frame)
    {
        if (frame.Width < 50f || frame.Height < 42f) return;
        var bIn = frame.Deflate(5f);

        g.PushClip(bIn);
        float navW = MathF.Min(54f, bIn.Width * 0.36f);
        g.FillRoundedRect(new UiRect(bIn.X + 4f, bIn.Y + 6f, navW - 12f, 5f), 2.5f, t.SliderBg);
        var activePill = new UiRect(bIn.X, bIn.Y + 18f, navW - 4f, 16f);
        g.FillRoundedRect(activePill, 4f, t.NavSelected);
        g.FillRoundedRect(activePill.Deflate(5f, 5.5f), 2.5f, t.Accent);
        g.FillRoundedRect(new UiRect(bIn.X + 4f, bIn.Y + 42f, navW - 16f, 5f), 2.5f, t.SliderBg);

        float rx = bIn.X + navW + 4f;
        float rw = MathF.Max(30f, bIn.Right - rx);
        g.FillRoundedRect(new UiRect(rx, bIn.Y + 4f, MathF.Min(55f, rw * 0.65f), 5f), 2.5f, t.SliderBg);
        g.FillEllipse(bIn.Right - 6f, bIn.Y + 6.5f, 5.5f, 5.5f, t.Accent);

        var miniCard = new UiRect(rx, bIn.Y + 18f, rw, MathF.Max(28f, bIn.Height - 20f));
        g.DrawRoundedRect(miniCard, 5f, t.Border, 1f);
        var mcIn = miniCard.Deflate(6f);
        g.FillRoundedRect(new UiRect(mcIn.X, mcIn.Y, 22f, 22f), 4f, t.NavSelected);
        g.FillRoundedRect(new UiRect(mcIn.X + 28f, mcIn.Y + 4f, MathF.Max(10f, mcIn.Width - 30f), 5f), 2.5f, t.SliderBg);
        g.FillRoundedRect(new UiRect(mcIn.X + 28f, mcIn.Y + 13f, MathF.Min(35f, MathF.Max(8f, mcIn.Width - 30f)), 4f), 2f, t.Border);
        g.PopClip();
    }

    private void RenderOpacityCard(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect inner, AppConfig cfg)
    {
        DrawSectionBadgeHeader(g, t, new UiRect(inner.X, inner.Y, inner.Width, 38f), UiIcon.Transparency, L10n.T("St.Opacity"), L10n.T("Th.OpacityHint"));

        float rowY = inner.Y + 50f;
        var badgeRect = new UiRect(inner.Right - 58f, rowY, 58f, 34f);
        g.FillRoundedRect(badgeRect, 12f, t.SurfaceAlt);
        g.DrawText($"{cfg.BackgroundOpacity}%", badgeRect, t.TextPrimary, 14f, 600, UiTextAlign.Center, UiVertAlign.Center);

        _opacitySliderRect = new UiRect(inner.X + 36f, rowY + 2f, MathF.Max(60f, badgeRect.X - inner.X - 50f), 30f);
        UiPrimitives.DrawValueSlider(g, t, hit, "th.opacity", _opacitySliderRect, cfg.BackgroundOpacity / 100f);

        g.DrawText(L10n.T("St.OpacityHint"), new UiRect(inner.X + 36f, rowY + 40f, inner.Width - 36f, 20f), t.TextSecondary, 11.5f, 400);
    }

    private readonly record struct ActionHeader(string Title, string Hint, string Adjust, string Reset,
        float AdjustWidth, float ResetWidth, float ExtraHeight);

    private static float MeasureActionButton(string label, float width) =>
        MathF.Max(92f, MathF.Ceiling(D2dSharedContext.Instance.MeasureText(label, UiMetrics.FontFamily,
            12f, 400, width, 36f, false).Width) + 42f);

    private static ActionHeader MeasureActionHeader(float width, string titleKey, string hintKey, string adjustKey, string resetKey)
    {
        string title = L10n.T(titleKey), hint = L10n.T(hintKey);
        string adjust = L10n.T(adjustKey), reset = L10n.T(resetKey);
        float adjustWidth = MeasureActionButton(adjust, width), resetWidth = MeasureActionButton(reset, width);
        var ctx = D2dSharedContext.Instance;
        float titleWidth = ctx.MeasureText(title, UiMetrics.FontFamily, 16f, 600, width, 22f, false).Width;
        float hintWidth = ctx.MeasureText(hint, UiMetrics.FontFamily, 11.5f, 400, width, 18f, false).Width;
        float textWidth = 52f + MathF.Max(titleWidth, hintWidth);
        float buttons = adjustWidth + resetWidth + 8f;
        float extra = buttons > width ? 84f : textWidth + buttons + 10f > width ? 44f : 0f;
        return new(title, hint, adjust, reset, MathF.Min(width, adjustWidth), MathF.Min(width, resetWidth), extra);
    }

    private static (UiRect Adjust, UiRect Reset) DrawActionHeader(D2dTarget g, UiThemePalette t, UiRect inner,
        UiIcon icon, ActionHeader header)
    {
        float top = inner.Y + (header.ExtraHeight > 0f ? 46f : 2f);
        bool separateRows = header.ExtraHeight > 44f;
        float resetX = inner.Right - header.ResetWidth;
        float adjustX = separateRows ? inner.Right - header.AdjustWidth : resetX - 8f - header.AdjustWidth;
        var adjust = new UiRect(adjustX, top, header.AdjustWidth, 36f);
        var reset = new UiRect(resetX, separateRows ? top + 40f : top, header.ResetWidth, 36f);
        float textWidth = header.ExtraHeight > 0f ? inner.Width : adjust.X - inner.X - 10f;
        DrawThemeCardHeader(g, t, new UiRect(inner.X, inner.Y, textWidth, 42f), icon, header.Title, header.Hint);
        return (adjust, reset);
    }

    private void RenderOsdCard(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect inner, AppConfig cfg, ActionHeader header)
    {
        float y = inner.Y;

        var (adjBtn, rstBtn) = DrawActionHeader(g, t, inner, UiIcon.Monitor, header);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "th.osd.adjust", adjBtn, header.Adjust, fontSize: 12f, icon: UiIcon.Position, tooltip: L10n.T("Exp.OsdAdjustHint"));
        UiPrimitives.DrawSecondaryButton(g, t, hit, "th.osd.reset", rstBtn, header.Reset, fontSize: 12f, icon: UiIcon.Reset, tooltip: L10n.T("Exp.OsdResetHint"));
        _clicks["th.osd.adjust"] = () =>
        {
            if (_actions.Host.IsOsdAdjusting) _actions.Host.CancelOsdAdjust();
            else _actions.Host.BeginOsdAdjust();
        };
        _clicks["th.osd.reset"] = ResetOsdSettings;

        y += 56f + header.ExtraHeight;

        g.DrawLine(inner.X, y, inner.Right, y, t.Border, 1f, roundCaps: false);
        y += 12f;

        DrawToggleRow(g, t, hit, "th.osd.volvisual", new UiRect(inner.X, y, inner.Width, 38f),
            L10n.T("Theme.OsdVolumeVisual"), L10n.T("Theme.OsdVolumeVisualHint"), cfg.OsdVolumeVisualEnabled,
            () => { cfg.OsdVolumeVisualEnabled = !cfg.OsdVolumeVisualEnabled; _actions.CommitSettings(notify: true); });
        y += 44f;

        DrawToggleRow(g, t, hit, "th.osd.micpersist", new UiRect(inner.X, y, inner.Width, 28f),
            L10n.T("Theme.MicMuteOsdPersist"), null, cfg.MicMuteOsdPersistent,
            () => { cfg.MicMuteOsdPersistent = !cfg.MicMuteOsdPersistent; _actions.CommitSettings(notify: true); });
        y += 34f;

        DrawToggleRow(g, t, hit, "th.osd.mictrack", new UiRect(inner.X, y, inner.Width, 28f),
            L10n.T("Theme.MicMuteTrackInput"), null, cfg.MicMuteOsdDefaultInputPersistent,
            () => { cfg.MicMuteOsdDefaultInputPersistent = !cfg.MicMuteOsdDefaultInputPersistent; _actions.CommitSettings(notify: true); });
        y += 36f;

        g.DrawLine(inner.X, y, inner.Right, y, t.Border, 1f, roundCaps: false);
        y += 12f;

        var moreBtn = new UiRect(inner.Right - 96f, y - 2f, 96f, 26f);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "th.osd.more", moreBtn, L10n.T("Exp.MoreOptions"), fontSize: 11.5f, active: _osdMoreExpanded);
        _clicks["th.osd.more"] = () => { _osdMoreExpanded = !_osdMoreExpanded; _actions.Invalidate(); };
        g.DrawText(L10n.T("Theme.OsdStyle"), new UiRect(inner.X, y, inner.Width - 108f, 24f), t.TextPrimary, 14.5f, 600);
        y += 34f;

        if (_osdMoreExpanded)
        {
            _osdWidthSliderRect = DrawLabeledSlider(g, t, hit, "th.osd.w", new UiRect(inner.X, y, inner.Width, 38f),
                L10n.T("Exp.OsdWidthLabel"), $"{cfg.OsdWidth}px", (cfg.OsdWidth - 180f) / (600f - 180f));
            y += 40f;

            double fontScale = Math.Clamp(cfg.OsdFontScale, 0.7, 2.0);
            _osdFontSliderRect = DrawLabeledSlider(g, t, hit, "th.osd.font", new UiRect(inner.X, y, inner.Width, 38f),
                L10n.T("Exp.OsdFontLabel"), $"{(int)Math.Round(fontScale * 100)}%", (float)((fontScale - 0.7) / (2.0 - 0.7)));
            y += 40f;

            _osdFadeInSliderRect = DrawLabeledSlider(g, t, hit, "th.osd.fin", new UiRect(inner.X, y, inner.Width, 38f),
                L10n.T("Exp.OsdFadeInLabel"), $"{cfg.OsdFadeInMs}ms", cfg.OsdFadeInMs / 500f);
            y += 40f;

            _osdFadeOutSliderRect = DrawLabeledSlider(g, t, hit, "th.osd.fout", new UiRect(inner.X, y, inner.Width, 38f),
                L10n.T("Exp.OsdFadeOutLabel"), $"{cfg.OsdFadeOutMs}ms", cfg.OsdFadeOutMs / 1000f);
        }
    }

    private void RenderPanelCard(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect inner, AppConfig cfg, ActionHeader header)
    {
        float y = inner.Y;

        var (adjBtn, rstBtn) = DrawActionHeader(g, t, inner, UiIcon.Application, header);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "th.panel.adjust", adjBtn, header.Adjust, fontSize: 12f, icon: UiIcon.Position);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "th.panel.reset", rstBtn, header.Reset, fontSize: 12f, icon: UiIcon.Reset);
        _clicks["th.panel.adjust"] = () =>
        {
            if (_actions.Host.IsPanelAdjusting) _actions.Host.CancelPanelAdjust();
            else _actions.Host.BeginQuickPanelAdjust();
        };
        _clicks["th.panel.reset"] = () =>
        {
            _actions.Host.CancelPanelAdjust();
            cfg.QuickPanelPosMode = "default";
            cfg.QuickPanelCustomX = -1;
            cfg.QuickPanelCustomY = -1;
            if (!_actions.CommitSettings(notify: true)) return;
            _actions.ShowNotice(L10n.T("Exp.PanelPosResetDone"));
        };

        y += 56f + header.ExtraHeight;

        g.DrawLine(inner.X, y, inner.Right, y, t.Border, 1f, roundCaps: false);
        y += 12f;

        string positionHint = L10n.T("Exp.PanelPosHint2");
        float hintHeight = D2dSharedContext.Instance.MeasureText(positionHint, UiMetrics.FontFamily, 11.5f, 400, inner.Width, 100f, true).Height;
        g.DrawText(positionHint, new UiRect(inner.X, y, inner.Width, hintHeight), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true);
        y += hintHeight + 12f;

        int pHeight = Math.Clamp(cfg.QuickPanelHeight, 350, 850);
        _panelHeightSliderRect = DrawLabeledSlider(g, t, hit, "th.panel.h", new UiRect(inner.X, y, inner.Width, 38f),
            L10n.T("Exp.PanelHeight"), $"{pHeight} px", (pHeight - 350f) / (850f - 350f));
        y += 44f;

        DrawToggleRow(g, t, hit, "th.panel.peak", new UiRect(inner.X, y, inner.Width, 30f),
            L10n.T("Theme.AppPeakMeter"), null, cfg.ShowAppPeakMeter,
            () => { cfg.ShowAppPeakMeter = !cfg.ShowAppPeakMeter; _actions.CommitSettings(notify: true); });
        y += 38f;

        DrawToggleRow(g, t, hit, "th.panel.legacy", new UiRect(inner.X, y, inner.Width, 38f),
            L10n.T("Theme.PanelLegacyRows"), L10n.T("Theme.PanelLegacyRowsHint"), cfg.QuickPanelUseLegacyAppRows,
            () => { cfg.QuickPanelUseLegacyAppRows = !cfg.QuickPanelUseLegacyAppRows; _actions.CommitSettings(notify: true); });
        y += 46f;

        if (cfg.QuickPanelUseLegacyAppRows)
        {
            DrawToggleRow(g, t, hit, "th.panel.compactOut", new UiRect(inner.X + 20f, y, inner.Width - 20f, 36f),
                L10n.T("Theme.PanelCompactOutputName"), L10n.T("Theme.PanelCompactOutputNameHint"), cfg.QuickPanelCompactShowOutputName,
                () => { cfg.QuickPanelCompactShowOutputName = !cfg.QuickPanelCompactShowOutputName; _actions.CommitSettings(notify: true); });
        }
        else
        {
            DrawToggleRow(g, t, hit, "th.panel.fullOut", new UiRect(inner.X, y, inner.Width, 36f),
                L10n.T("Theme.PanelOutputName"), L10n.T("Theme.PanelOutputNameHint"), cfg.QuickPanelShowOutputName,
                () => { cfg.QuickPanelShowOutputName = !cfg.QuickPanelShowOutputName; _actions.CommitSettings(notify: true); });
        }
    }

    private static void DrawSectionBadgeHeader(D2dTarget g, UiThemePalette t, UiRect rect, UiIcon icon, string title, string hint)
    {
        var iconBg = new UiRect(rect.X, rect.Y + 2f, 32f, 32f);
        g.FillRoundedRect(iconBg, 16f, t.NavSelected);
        g.DrawIcon(icon, iconBg.Deflate(8f), t.Accent, 1.8f);
        g.DrawText(title, new UiRect(rect.X + 42f, rect.Y, rect.Width - 42f, 20f), t.TextPrimary, 14.5f, 600);
        g.DrawText(hint, new UiRect(rect.X + 42f, rect.Y + 21f, rect.Width - 42f, 18f), t.TextSecondary, 11.5f, 400);
    }

    private static void DrawThemeCardHeader(D2dTarget g, UiThemePalette t, UiRect rect, UiIcon icon, string title, string hint)
    {
        var iconBg = new UiRect(rect.X, rect.Y + 1f, 40f, 40f);
        g.FillRoundedRect(iconBg, 14f, t.NavSelected);
        g.DrawIcon(icon, new UiRect(iconBg.CenterX - 10.5f, iconBg.CenterY - 10.5f, 21f, 21f), t.Accent, 1.8f);
        g.DrawText(title, new UiRect(rect.X + 52f, rect.Y, rect.Width - 52f, 22f), t.TextPrimary, 16f, 600);
        g.DrawText(hint, new UiRect(rect.X + 52f, rect.Y + 24f, rect.Width - 52f, 18f), t.TextSecondary, 11.5f, 400);
    }

    private void DrawToggleRow(
        D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiRect rect,
        string label, string? hint, bool isChecked, Action onToggle)
    {
        hit.Add(id, rect, UiCursorKind.Hand);
        _clicks[id] = onToggle;
        float textW = MathF.Max(60f, rect.Width - 50f);
        if (string.IsNullOrEmpty(hint))
        {
            g.DrawText(label, new UiRect(rect.X, rect.Y, textW, rect.Height), t.TextPrimary, 13.5f, 400);
        }
        else
        {
            g.DrawText(label, new UiRect(rect.X, rect.Y, textW, 20f), t.TextPrimary, 13.5f, 400);
            g.DrawText(hint, new UiRect(rect.X, rect.Y + 20f, textW, 18f), t.TextSecondary, 11.5f, 400);
        }
        UiPrimitives.DrawSwitch(g, t, hit, id, new UiRect(rect.Right - 36f, rect.CenterY - 12f, 34f, 24f), isChecked);
    }

    private static UiRect DrawLabeledSlider(D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiRect rect, string label, string valText, float norm01)
    {
        g.DrawText(label, new UiRect(rect.X, rect.Y, 110f, rect.Height), t.TextPrimary, 12.5f, 400);
        var valRect = new UiRect(rect.Right - 62f, rect.Y, 62f, rect.Height);
        g.DrawText(valText, valRect, t.TextSecondary, 12.5f, 400, UiTextAlign.Trailing, UiVertAlign.Center);
        var sliderRect = new UiRect(rect.X + 118f, rect.Y, MathF.Max(60f, valRect.X - rect.X - 134f), rect.Height);
        UiPrimitives.DrawValueSlider(g, t, hit, id, sliderRect, Math.Clamp(norm01, 0f, 1f));
        return sliderRect;
    }

    public bool OnPointerMove(float x, float y, bool leftDown)
    {
        if (_backgroundPressId != null && !_backgroundKeyboardPress)
        {
            var bounds = _backgroundPressId == SharedImageButton ? _sharedImageButtonBounds : _mainImageButtonBounds;
            if (!leftDown) return ClearBackgroundPress();
            return (!bounds.Contains(x, y) || !_viewportRect.Contains(x, y)) && CancelBackgroundHold();
        }
        if (leftDown && _draggingSlider != null)
        {
            ApplySliderDrag(_draggingSlider, x);
            return true;
        }
        return leftDown && _scroll.DragMove(y);
    }

    public bool OnPointerDown(UiPointerEventArgs e, string? targetId)
    {
        if (e.Button != UiMouseButton.Left) return false;
        ClearBackgroundPress();
        if (BeginBackgroundHold(targetId, keyboard: false)) return true;
        if (targetId == "th.scroll" && _scroll.BeginDrag(e.Y)) return true;

        _draggingSlider = targetId switch
        {
            "th.opacity" => "opacity",
            "th.osd.w" => "osdW",
            "th.osd.font" => "osdFont",
            "th.osd.fin" => "osdFin",
            "th.osd.fout" => "osdFout",
            "th.panel.h" => "panelH",
            _ => null,
        };
        if (_draggingSlider == null) return false;
        _initialSliderValue = SliderValue(_draggingSlider);
        ApplySliderDrag(_draggingSlider, e.X);
        return true;
    }

    public bool OnPointerUp(UiPointerEventArgs e, string? clickId)
    {
        if (e.Button != UiMouseButton.Left) return false;
        if (FinishBackgroundPress(clickId, keyboard: false)) return true;
        if (_draggingSlider != null)
        {
            FinishSliderDrag(preview: true);
            return true;
        }
        if (_scroll.Dragging)
        {
            _scroll.EndDrag();
            return true;
        }
        if (clickId == null || !_clicks.TryGetValue(clickId, out var click)) return false;
        click();
        return true;
    }

    public bool OnMouseWheel(float x, float y, float delta, bool horizontal)
    {
        if (_viewportRect.Contains(x, y))
        {
            CancelBackgroundHold();
            _scroll.OnWheel(delta);
            _actions.CloseInlineEdit(commit: true);
            return true;
        }
        return false;
    }

    public bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        if (vk == 27) return CancelBackgroundHold(); // Escape
        if (_backgroundKeyboardPress && (vk != 32 || ctrl || alt) && CancelBackgroundHold())
            _actions.Invalidate();
        return false;
    }

    public bool OnFocusedKeyUp(string? id, int vk) => vk == 32 && FinishBackgroundPress(id, keyboard: true);

    public bool OnFocusedKey(string id, int vk)
    {
        if (vk == 32 && BeginBackgroundHold(id, keyboard: true)) return true; // Space
        var cfg = _actions.Config;
        (double current, double min, double max, double small, double large) = id switch
        {
            "th.opacity" => (cfg.BackgroundOpacity, 0, 100, 1, 10),
            "th.osd.w" => (cfg.OsdWidth, 180, 600, 1, 10),
            "th.osd.font" => (cfg.OsdFontScale, 0.7, 2.0, 0.05, 0.1),
            "th.osd.fin" => (cfg.OsdFadeInMs, 0, 500, 10, 50),
            "th.osd.fout" => (cfg.OsdFadeOutMs, 0, 1000, 50, 100),
            "th.panel.h" => (cfg.QuickPanelHeight, 350, 850, 10, 10),
            _ => (0, 0, 0, 0, 0)
        };
        if (max == 0 || !ViewSliderKeys.TryChange(vk, current, min, max, small, large, out double value)) return false;
        if (value == current) return true;
        void SetValue(double v)
        {
            switch (id)
            {
                case "th.opacity": cfg.BackgroundOpacity = (int)v; break;
                case "th.osd.w": cfg.OsdWidth = (int)v; break;
                case "th.osd.font": cfg.OsdFontScale = Math.Round(v, 2); break;
                case "th.osd.fin": cfg.OsdFadeInMs = (int)v; break;
                case "th.osd.fout": cfg.OsdFadeOutMs = (int)v; break;
                case "th.panel.h": cfg.QuickPanelHeight = (int)v; break;
            }
        }
        SetValue(value);
        if (!_actions.CommitSettings()) return true;
        if (id == "th.opacity") _actions.NotifyThemeChanged();
        if (id == "th.panel.h") _actions.Host.PanelGeometryChanged();
        if (id is "th.osd.w" or "th.osd.font") _actions.Host.PreviewOsd();
        _actions.Invalidate();
        return true;
    }

    private double SliderValue(string id) => id switch
    {
        "opacity" => _actions.Config.BackgroundOpacity,
        "osdW" => _actions.Config.OsdWidth,
        "osdFont" => _actions.Config.OsdFontScale,
        "osdFin" => _actions.Config.OsdFadeInMs,
        "osdFout" => _actions.Config.OsdFadeOutMs,
        _ => _actions.Config.QuickPanelHeight
    };

    private void FinishSliderDrag(bool preview)
    {
        if (_draggingSlider is not string id) return;
        _draggingSlider = null;
        if (SliderValue(id) == _initialSliderValue) return;
        if (!_actions.CommitSettings())
        {
            if (id == "opacity") _actions.NotifyThemeChanged();
            return;
        }
        if (preview && id is ("osdW" or "osdFont")) _actions.Host.PreviewOsd();
        if (id == "panelH") _actions.Host.PanelGeometryChanged();
    }

    private void ApplySliderDrag(string name, float x)
    {
        var cfg = _actions.Config;
        switch (name)
        {
            case "opacity":
            {
                int v = UiPrimitives.ValueSliderValueFromX(_opacitySliderRect, x);
                if (cfg.BackgroundOpacity != v)
                {
                    cfg.BackgroundOpacity = v;
                    _actions.NotifyThemeChanged();
                }
                break;
            }
            case "osdW":
            {
                float t = UiPrimitives.ValueSliderValueFromX(_osdWidthSliderRect, x) / 100f;
                int v = Math.Clamp((int)MathF.Round(180f + t * (600f - 180f)), 180, 600);
                if (cfg.OsdWidth != v)
                {
                    cfg.OsdWidth = v;
                    _actions.Invalidate();
                }
                break;
            }
            case "osdFont":
            {
                float t = UiPrimitives.ValueSliderValueFromX(_osdFontSliderRect, x) / 100f;
                double v = Math.Round(0.7 + t * (2.0 - 0.7), 2);
                if (Math.Abs(cfg.OsdFontScale - v) > 0.005)
                {
                    cfg.OsdFontScale = v;
                    _actions.Invalidate();
                }
                break;
            }
            case "osdFin":
            {
                float t = UiPrimitives.ValueSliderValueFromX(_osdFadeInSliderRect, x) / 100f;
                int v = Math.Clamp((int)MathF.Round(t * 50f) * 10, 0, 500);
                if (cfg.OsdFadeInMs != v)
                {
                    cfg.OsdFadeInMs = v;
                    _actions.Invalidate();
                }
                break;
            }
            case "osdFout":
            {
                float t = UiPrimitives.ValueSliderValueFromX(_osdFadeOutSliderRect, x) / 100f;
                int v = Math.Clamp((int)MathF.Round(t * 20f) * 50, 0, 1000);
                if (cfg.OsdFadeOutMs != v)
                {
                    cfg.OsdFadeOutMs = v;
                    _actions.Invalidate();
                }
                break;
            }
            case "panelH":
            {
                float t = UiPrimitives.ValueSliderValueFromX(_panelHeightSliderRect, x) / 100f;
                int v = Math.Clamp(350 + (int)MathF.Round(t * 50f) * 10, 350, 850);
                if (cfg.QuickPanelHeight != v)
                {
                    cfg.QuickPanelHeight = v;
                    _actions.Invalidate();
                }
                break;
            }
        }
    }

    private void CommitHex(string text)
    {
        var hex = text.AsSpan().Trim();
        if (hex.StartsWith("#")) hex = hex[1..];
        if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint rgb))
        {
            var color = UiColor.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            if (color != _actions.Theme.Accent) ApplyAccent(color.ToHexRgb());
        }
        else
        {
            _actions.ShowNotice(L10n.T("Th.InvalidHex"));
        }
    }

    private void OpenColorPicker()
    {
        if (_pickerWindow is { IsVisible: true })
        {
            _pickerWindow.RequestFocus();
            return;
        }

        _pickerWindow = ColorPickerWindow.Open(
            _actions.OwnerWindow,
            _actions.Theme,
            _actions.Theme.Accent,
            chosen => ApplyAccent(chosen.ToHexRgb()));
    }

    private void ResetOsdSettings()
    {
        var cfg = _actions.Config;
        _actions.Host.CancelOsdAdjust();
        cfg.OsdPosition = "TR";
        cfg.OsdOffsetX = 0;
        cfg.OsdOffsetY = 0;
        cfg.OsdCustomX = -1;
        cfg.OsdCustomY = -1;
        cfg.OsdCustomPhysicalX = null;
        cfg.OsdCustomPhysicalY = null;
        cfg.OsdWidth = 240;
        cfg.OsdFontScale = 1.0;
        cfg.OsdFadeInMs = 100;
        cfg.OsdFadeOutMs = 200;
        if (!_actions.CommitSettings(notify: true)) return;
        _actions.Host.PreviewOsd();
        _actions.ShowNotice(L10n.T("Exp.OsdResetDone"));
    }

    private void ApplyAccent(string value)
    {
        var cfg = _actions.Config;
        string previous = cfg.Accent;
        if (string.Equals(previous, value, StringComparison.OrdinalIgnoreCase)) return;
        cfg.Accent = value;
        if (_actions.CommitSettings()) _actions.NotifyThemeChanged();
    }

    public void Dispose() => CloseEditorWindows();
}
