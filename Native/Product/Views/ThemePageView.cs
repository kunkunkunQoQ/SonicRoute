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
    private readonly UiSegmentedSwitchMotion _switches = new();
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
    private bool _behaviorPanelTab;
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
        _switches.Clear();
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
        _switches.BeginRender();
        _previewTabsBounds = default;
        _viewportRect = contentRect;
        var cfg = _actions.Config;

        string pageHint = L10n.T("Th.PageHint");
        float hintH = D2dSharedContext.Instance.MeasureText(pageHint, UiMetrics.FontFamily, 11.5f, 400, contentRect.Width, 60f, wrap: true).Height;

        float cardWidthWithScrollbar = contentRect.Width - UiMetrics.ScrollBarWidth - 4f;
        string? acrylicStatus = ResolveAcrylicStatusText(cfg, t);
        var accent = MeasureAccentCard(cardWidthWithScrollbar - 2f * AccentCardInset, acrylicStatus);
        float card1H = accent.Height + 2f * AccentCardVerticalInset;
        var behavior = MeasureBehaviorCard(cardWidthWithScrollbar - 2f * AccentCardInset);
        float card2H = behavior.Height + 2f * AccentCardVerticalInset;
        float totalH = 35f + hintH + 16f + card1H + 14f + card2H + 16f;

        _scroll.ViewportHeight = contentRect.Height;
        _scroll.ContentHeight = totalH;
        _scroll.Clamp();

        float w = _scroll.MaxOffset > 0.5f ? cardWidthWithScrollbar : contentRect.Width;
        if (_scroll.MaxOffset <= 0.5f)
        {
            accent = MeasureAccentCard(w - 2f * AccentCardInset, acrylicStatus);
            card1H = accent.Height + 2f * AccentCardVerticalInset;
            behavior = MeasureBehaviorCard(w - 2f * AccentCardInset);
            card2H = behavior.Height + 2f * AccentCardVerticalInset;
        }

        g.PushClip(contentRect);
        hit.PushClip(contentRect);
        float y = contentRect.Y - _scroll.Offset;

        g.DrawText(L10n.T("Nav.Theme"), new UiRect(contentRect.X, y, w, 30f), t.TextPrimary, 22f, 600);
        y += 35f;
        g.DrawText(pageHint, new UiRect(contentRect.X, y, w, hintH + 2f), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: false);
        y += hintH + 16f;

        var card1 = new UiRect(contentRect.X, y, w, card1H);
        bool accentVisible = card1.Bottom > contentRect.Y && card1.Y < contentRect.Bottom;
        if (_previewShared) UpdateSharedPreviewVisibility(accentVisible);
        if (accentVisible)
        {
            UiPrimitives.DrawCard(g, t, card1, UiMetrics.CardCornerRadius);
            RenderAccentCard(g, t, hit, card1.Deflate(AccentCardInset, AccentCardVerticalInset), accent, cfg);
        }
        y += card1H + 14f;

        var card2 = new UiRect(contentRect.X, y, w, card2H);
        UiPrimitives.DrawCard(g, t, card2, UiMetrics.CardCornerRadius);
        RenderBehaviorCard(g, t, hit, card2.Deflate(AccentCardInset, AccentCardVerticalInset), behavior, cfg);

        hit.PopClip();
        g.PopClip();
        _scroll.Draw(g, t, hit, "th.scroll", contentRect);
    }

    private const float AccentCardInset = 18f;
    private const float AccentCardVerticalInset = 16f;
    private const float AccentControlGap = 8f;
    private const float AccentPreviewGap = 18f;
    private const float AccentButtonHeight = 34f;
    private const float AccentButtonFont = 12.5f;
    private const float AcrylicRowHeight = 36f;
    private const float AcrylicStatusExtraHeight = 10f;
    private const float AccentLeftHeight = 180f + AcrylicRowHeight;
    private const float AccentPreviewBelowHeight = 172f;

    private static string? ResolveAcrylicStatusText(AppConfig cfg, UiThemePalette t) =>
        LayeredWindow.GetAcrylicInactiveReason(cfg, t) switch
        {
            AcrylicUnavailableReason.UnsupportedOs => L10n.T("Th.AcrylicStatusWin11"),
            AcrylicUnavailableReason.TransparencyOff => L10n.T("Th.AcrylicStatusTransparencyOff"),
            AcrylicUnavailableReason.BatterySaver => L10n.T("Th.AcrylicStatusBatterySaver"),
            AcrylicUnavailableReason.RemoteSession => L10n.T("Th.AcrylicStatusRemote"),
            AcrylicUnavailableReason.HighContrast => L10n.T("Th.AcrylicStatusHighContrast"),
            AcrylicUnavailableReason.OpaqueOpacity => L10n.T("Th.AcrylicStatusOpaque"),
            _ => null,
        };

    private static readonly (string Id, UiColor Color, string Hex)[] QuickAccentSwatches =
    [
        ("th.accent.0", UiColor.FromRgb(0x00, 0xFF, 0xFF), "#00FFFF"),
        ("th.accent.1", UiColor.FromRgb(0x00, 0xCB, 0xE9), "#00CBE9"),
        ("th.accent.2", UiColor.FromRgb(0x3B, 0x82, 0xF6), "#3B82F6"),
        ("th.accent.3", UiColor.FromRgb(0xA8, 0x55, 0xF7), "#A855F7"),
        ("th.accent.4", UiColor.FromRgb(0xF4, 0x72, 0xB6), "#F472B6"),
        ("th.accent.5", UiColor.FromRgb(0x22, 0xC5, 0x5E), "#22C55E"),
        ("th.accent.6", UiColor.FromRgb(0xF5, 0x9E, 0x0B), "#F59E0B"),
    ];

    private readonly record struct AccentSizing(string PickLabel, string MainLabel, string QuickLabel,
        PreviewTabsSizing PreviewTabs, float PickerWidth, float PreviewWidth, bool PreviewBelow,
        float LeftHeight, float Height, string? AcrylicStatus);

    private static AccentSizing MeasureAccentCard(float width, string? acrylicStatus)
    {
        string pick = L10n.T("Th.ChooseColor");
        string main = L10n.T("Th.PreviewMain");
        string quick = L10n.T("Th.PreviewQuick");
        float pickerWidth = UiPrimitives.MeasureSecondaryButtonWidth(pick, AccentButtonFont, hasIcon: true, minWidth: 92f);
        float hexMinWidth = MathF.Ceiling(D2dSharedContext.Instance.MeasureText("#FFFFFF", UiMetrics.MonoFontFamily,
            AccentButtonFont, 400, width, AccentButtonHeight, false).Width) + 52f;
        float slotMinW = MathF.Max(MeasureThemeText(main, AccentButtonFont, 500), MeasureThemeText(quick, AccentButtonFont, 500)) + 58f;
        float minLeftWidth = MathF.Max(280f, MathF.Max(hexMinWidth + AccentControlGap + pickerWidth, slotMinW * 2f + AccentControlGap));

        var tabs = MeasurePreviewTabs(width);
        float minPreviewWidth = MathF.Max(220f, tabs.RequiredWidth);
        float roomForPreview = width - AccentPreviewGap - minLeftWidth;
        bool previewBelow = roomForPreview < minPreviewWidth;
        float previewWidth = previewBelow ? width
            : Math.Clamp(width * 0.39f, minPreviewWidth, MathF.Min(304f, roomForPreview));
        float leftHeight = AccentLeftHeight + (string.IsNullOrEmpty(acrylicStatus) ? 0f : AcrylicStatusExtraHeight);
        float height = previewBelow ? leftHeight + AccentPreviewGap + AccentPreviewBelowHeight : leftHeight;
        return new(pick, main, quick, tabs, pickerWidth, previewWidth, previewBelow, leftHeight, height, acrylicStatus);
    }

    private void RenderAccentCard(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect inner, AccentSizing sizing, AppConfig cfg)
    {
        float leftWidth = sizing.PreviewBelow ? inner.Width : MathF.Max(1f, inner.Width - sizing.PreviewWidth - AccentPreviewGap);
        float y = inner.Y;

        // --- Row 1: Accent Color (Label + Quick Swatches + Paired Hex / Picker Bar) ---
        string accentLabel = L10n.T("Th.AccentColor");
        float accentLabelW = MathF.Ceiling(D2dSharedContext.Instance.MeasureText(accentLabel, UiMetrics.FontFamily,
            12f, 600, leftWidth, 20f, false).Width);
        g.DrawText(accentLabel, new UiRect(inner.X, y, MathF.Min(accentLabelW, leftWidth), 20f),
            t.TextSecondary, 12f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        const float dotSize = 18f, dotGap = 6f;
        float swatchAreaLeft = inner.X + accentLabelW + 10f;
        float swatchAreaW = inner.X + leftWidth - swatchAreaLeft;
        int maxDots = swatchAreaW >= dotSize
            ? Math.Min(QuickAccentSwatches.Length, (int)((swatchAreaW + dotGap) / (dotSize + dotGap)))
            : 0;
        if (maxDots > 0)
        {
            float dotsTotalW = maxDots * dotSize + (maxDots - 1) * dotGap;
            float sx = inner.X + leftWidth - dotsTotalW;
            float cy = y + 10f;
            for (int i = 0; i < maxDots; i++)
            {
                var sw = QuickAccentSwatches[i];
                var dotRect = new UiRect(sx, cy - dotSize * 0.5f, dotSize, dotSize);
                hit.Add(sw.Id, dotRect, UiCursorKind.Hand, sw.Hex);
                bool active = t.Accent == sw.Color;
                bool hot = hit.IsHover(sw.Id) || hit.IsActive(sw.Id);
                bool focused = hit.ShowFocus && hit.FocusId == sw.Id;
                hit.DescribeControl(sw.Id, dotRect, $"{accentLabel} {sw.Hex}", UiAccessibleRole.Button, active ? true : null, true);

                float r = hot ? 8.5f : 7.5f;
                g.FillEllipse(dotRect.CenterX, dotRect.CenterY, r, r, sw.Color);
                if (active || focused)
                    g.DrawEllipse(dotRect.CenterX, dotRect.CenterY, 9.5f, 9.5f, t.TextPrimary, 1.5f);
                else if (hot)
                    g.DrawEllipse(dotRect.CenterX, dotRect.CenterY, 9.5f, 9.5f, t.Border, 1.2f);
                string hexValue = sw.Hex;
                _clicks[sw.Id] = () => ApplyAccent(hexValue);
                sx += dotSize + dotGap;
            }
        }

        float colorRowY = y + 27f;
        float pickW = MathF.Min(sizing.PickerWidth, MathF.Max(leftWidth * 0.45f, leftWidth - 116f - AccentControlGap));
        float hexW = MathF.Max(80f, leftWidth - pickW - AccentControlGap);
        _hexBoxRect = new UiRect(inner.X, colorRowY, hexW, AccentButtonHeight);
        UiPrimitives.DrawTextBox(g, t, hit, "th.hex", _hexBoxRect, t.Accent.ToHexRgb(), "#00CBE9",
            _actions.ActiveInlineEditTag == "th.hex", mono: true, fontSize: AccentButtonFont, swatch: t.Accent);
        _clicks["th.hex"] = () =>
        {
            _actions.StartInlineEdit("th.hex", _hexBoxRect, t.Accent.ToHexRgb(), null, (val, _) => CommitHex(val), mono: true);
        };

        var pickBtn = new UiRect(_hexBoxRect.Right + AccentControlGap, colorRowY, pickW, AccentButtonHeight);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "th.chooseColor", pickBtn, sizing.PickLabel, fontSize: AccentButtonFont, icon: UiIcon.Theme, tooltip: sizing.PickLabel);
        _clicks["th.chooseColor"] = OpenColorPicker;

        // --- Row 2: Window Backgrounds (Main / Quick Status Slots + Explicit Clear ×) ---
        float bgHeaderY = colorRowY + AccentButtonHeight + 12f;
        string bgLabel = L10n.T("Th.WindowBackground");
        float bgLabelW = MathF.Ceiling(D2dSharedContext.Instance.MeasureText(bgLabel, UiMetrics.FontFamily,
            12f, 600, leftWidth, 18f, false).Width);
        g.DrawText(bgLabel, new UiRect(inner.X, bgHeaderY, MathF.Min(bgLabelW, leftWidth), 18f),
            t.TextSecondary, 12f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        string bgHint = L10n.T("Th.BgHintShort");
        float hintSpace = leftWidth - bgLabelW - 10f;
        if (hintSpace >= 80f)
        {
            g.DrawText(bgHint, new UiRect(inner.X + bgLabelW + 10f, bgHeaderY, hintSpace, 18f),
                t.TextSecondary.WithAlphaFraction(0.74f), 11f, 400, UiTextAlign.Trailing, UiVertAlign.Center);
        }

        float bgRowY = bgHeaderY + 24f;
        float slotW = MathF.Max(80f, (leftWidth - AccentControlGap) * 0.5f);
        var mainSlot = new UiRect(inner.X, bgRowY, slotW, AccentButtonHeight);
        var quickSlot = new UiRect(mainSlot.Right + AccentControlGap, bgRowY, leftWidth - slotW - AccentControlGap, AccentButtonHeight);
        RenderBackgroundButton(g, t, hit, mainSlot, sizing.MainLabel, shared: false);
        RenderBackgroundButton(g, t, hit, quickSlot, sizing.QuickLabel, shared: true);

        float glassRowH = AcrylicRowHeight + (string.IsNullOrEmpty(sizing.AcrylicStatus) ? 0f : AcrylicStatusExtraHeight);
        var glassRow = new UiRect(inner.X, bgRowY + AccentButtonHeight + 6f, leftWidth, glassRowH);
        string glassLabel = L10n.T("Th.Acrylic");
        string glassTooltip = string.IsNullOrEmpty(sizing.AcrylicStatus)
            ? L10n.T("Th.AcrylicHint")
            : L10n.T("Th.AcrylicHint") + "\n" + sizing.AcrylicStatus;
        DrawToggleRow(g, t, hit, "th.acrylic", glassRow, glassLabel, sizing.AcrylicStatus, cfg.AcrylicEnabled,
            ToggleAcrylic, glassTooltip, UiIcon.Acrylic, mutedIcon: !string.IsNullOrEmpty(sizing.AcrylicStatus));
        string glassAccessible = string.IsNullOrEmpty(sizing.AcrylicStatus)
            ? glassLabel : $"{glassLabel} · {sizing.AcrylicStatus}";
        hit.DescribeControl("th.acrylic", glassRow, glassAccessible, UiAccessibleRole.CheckBox, cfg.AcrylicEnabled, true);

        float sepY = glassRow.Bottom + 4f;
        g.DrawLine(inner.X, sepY, inner.X + leftWidth, sepY, t.Border, 1f, roundCaps: false);

        float opRowY = sepY + 9f;
        const float opRowH = 30f;
        string opLabel = L10n.T("St.Opacity");
        string opTooltip = L10n.T("Th.OpacityHint") + "\n" + L10n.T("St.OpacityHint");
        float opLabelTextW = MathF.Min(leftWidth * 0.42f, MathF.Ceiling(D2dSharedContext.Instance.MeasureText(opLabel, UiMetrics.FontFamily,
            12f, 600, leftWidth, opRowH, false).Width));
        float opLabelTotalW = 14f + 6f + opLabelTextW;
        var opLabelRect = new UiRect(inner.X, opRowY, opLabelTotalW, opRowH);
        hit.Add("th.opacity.label", opLabelRect, UiCursorKind.Arrow, opTooltip);
        g.DrawIcon(UiIcon.Transparency, new UiRect(inner.X, opLabelRect.CenterY - 7f, 14f, 14f), t.Accent, 1.7f);
        g.DrawText(opLabel, opLabelRect.Deflate(20f, 0f, 0f, 0f), t.TextSecondary, 12f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        var badgeRect = new UiRect(inner.X + leftWidth - 48f, opRowY + 2f, 48f, 26f);
        g.FillRoundedRect(badgeRect, 7f, t.SurfaceAlt);
        g.DrawRoundedRect(badgeRect, 7f, t.Border, 1f);
        g.DrawText($"{cfg.BackgroundOpacity}%", badgeRect, t.TextPrimary, 12f, 600, UiTextAlign.Center, UiVertAlign.Center);

        float sliderX = opLabelRect.Right + 10f;
        float sliderW = MathF.Max(60f, badgeRect.X - sliderX - 10f);
        _opacitySliderRect = new UiRect(sliderX, opRowY, sliderW, opRowH);
        UiPrimitives.DrawValueSlider(g, t, hit, "th.opacity", _opacitySliderRect, cfg.BackgroundOpacity / 100f);

        // --- Right Column (or Below): Live Theme Preview ---
        var prevRect = sizing.PreviewBelow
            ? new UiRect(inner.X, inner.Bottom - AccentPreviewBelowHeight, inner.Width, AccentPreviewBelowHeight)
            : new UiRect(inner.Right - sizing.PreviewWidth, inner.Y, sizing.PreviewWidth, sizing.LeftHeight);
        RenderThemePreview(g, t, hit, prevRect, sizing.PreviewTabs);
    }

    private void RenderThemePreview(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect rect, PreviewTabsSizing tabs)
    {
        g.FillRoundedRect(rect, 11f, t.SurfaceAlt);
        g.DrawRoundedRect(rect, 11f, t.Border, 1f);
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
            BackgroundCropCanvas.Draw(g, t, hit, canvas, ready, _previewShared, image, BackgroundCrops.From(_actions.Config),
                sidebarCollapsed: _actions.Config.MainSidebarCollapsed);
        else
        {
            g.FillRoundedRect(canvas, 8f, t.WindowBg);
            g.DrawRoundedRect(canvas, 8f, t.Border);
            g.DrawText(L10n.T("Tray.Loading"), canvas, t.TextSecondary, 11.5f, 400, UiTextAlign.Center, UiVertAlign.Center);
        }
    }

    internal static void DrawMainPreviewControls(D2dTarget g, UiThemePalette t, UiRect frame, bool sidebarCollapsed = true)
    {
        if (frame.Width < 50f || frame.Height < 42f) return;
        var clip = frame.Deflate(2f);
        float s = MathF.Max(0.55f, MathF.Min(frame.Width / 160f, frame.Height / 108f));

        g.PushClip(clip);

        // 1. Slim top titlebar (app title on left, subtle — □ × caption controls on right)
        float titleH = MathF.Max(8.5f, frame.Height * 0.095f);
        float titleY = frame.Y + titleH * 0.5f;
        var titleInk = t.TextSecondary.WithAlphaFraction(0.52f);
        g.FillRoundedRect(new UiRect(frame.X + 6f * s, titleY - 1.2f * s, MathF.Min(26f * s, frame.Width * 0.18f), 2.4f * s), 1.2f * s, titleInk);

        float capSize = 3.2f * s;
        float capStep = 7.5f * s;
        float capRight = frame.Right - 6f * s;
        float capStroke = MathF.Max(0.8f, 0.9f * s);
        // Close ×
        float xCx = capRight - capSize * 0.5f;
        g.DrawLine(xCx - capSize * 0.45f, titleY - capSize * 0.45f, xCx + capSize * 0.45f, titleY + capSize * 0.45f, titleInk, capStroke);
        g.DrawLine(xCx + capSize * 0.45f, titleY - capSize * 0.45f, xCx - capSize * 0.45f, titleY + capSize * 0.45f, titleInk, capStroke);
        // Maximize □
        float maxCx = xCx - capStep;
        g.DrawRoundedRect(new UiRect(maxCx - capSize * 0.45f, titleY - capSize * 0.45f, capSize * 0.9f, capSize * 0.9f), 0.7f * s, titleInk, capStroke);
        // Minimize —
        float minCx = maxCx - capStep;
        g.DrawLine(minCx - capSize * 0.45f, titleY, minCx + capSize * 0.45f, titleY, titleInk, capStroke);

        // 2. Real-proportioned Left Navigation Rail (slim collapsed ~8.5% or expanded ~20.5%)
        float bodyTop = frame.Y + titleH + 1f * s;
        float bodyBottom = frame.Bottom - 4f * s;
        float bodyH = MathF.Max(20f, bodyBottom - bodyTop);
        float navW = sidebarCollapsed
            ? Math.Clamp(frame.Width * 0.088f, 11f, 34f)
            : Math.Clamp(frame.Width * 0.205f, 26f, 82f);

        float navRight = frame.X + navW;
        g.DrawLine(navRight, bodyTop, navRight, bodyBottom, t.Border.WithAlphaFraction(0.35f), MathF.Max(0.75f, 0.8f * s), roundCaps: false);

        float switcherH = sidebarCollapsed ? MathF.Min(18f * s, bodyH * 0.25f) : MathF.Min(8.5f * s, bodyH * 0.13f);
        float navItemsAvail = MathF.Max(14f, bodyH - switcherH - 7f * s);
        const int navCount = 5;
        const int activeNav = 3; // Theme tab
        float itemStep = MathF.Min(10.5f * s, navItemsAvail / navCount);
        float itemH = MathF.Max(5.5f, itemStep - 1.6f * s);

        for (int i = 0; i < navCount; i++)
        {
            float iy = bodyTop + 2f * s + i * itemStep;
            bool isActive = i == activeNav;
            if (sidebarCollapsed)
            {
                float pillW = MathF.Max(7f, navW - 3.6f * s);
                var pill = new UiRect(frame.X + (navW - pillW) * 0.5f, iy, pillW, itemH);
                if (isActive)
                {
                    g.FillRoundedRect(pill, 2.2f * s, t.NavSelected);
                    g.DrawRoundedRect(pill, 2.2f * s, t.Accent.WithAlphaFraction(0.45f), MathF.Max(0.75f, 0.75f * s));
                }
                float dotSide = MathF.Min(4.2f * s, MathF.Min(pill.Width, pill.Height) * 0.52f);
                g.FillRoundedRect(new UiRect(pill.CenterX - dotSide * 0.5f, pill.CenterY - dotSide * 0.5f, dotSide, dotSide),
                    1.1f * s, isActive ? t.Accent : t.TextSecondary.WithAlphaFraction(0.45f));
            }
            else
            {
                var pill = new UiRect(frame.X + 3f * s, iy, MathF.Max(12f, navW - 6f * s), itemH);
                if (isActive)
                {
                    g.FillRoundedRect(pill, 2.2f * s, t.NavSelected);
                    g.DrawRoundedRect(pill, 2.2f * s, t.Accent.WithAlphaFraction(0.45f), MathF.Max(0.75f, 0.75f * s));
                }
                float iconSide = MathF.Min(3.8f * s, itemH * 0.56f);
                float iconX = pill.X + 2.8f * s;
                var ink = isActive ? t.Accent : t.TextSecondary.WithAlphaFraction(0.48f);
                g.FillRoundedRect(new UiRect(iconX, pill.CenterY - iconSide * 0.5f, iconSide, iconSide), 1f * s, ink);
                float labelX = iconX + iconSide + 2.4f * s;
                float labelW = MathF.Max(4f, (pill.Right - 3f * s - labelX) * (i % 2 == 0 ? 0.82f : 0.65f));
                g.FillRoundedRect(new UiRect(labelX, pill.CenterY - 1.1f * s, labelW, 2.2f * s), 1.1f * s, ink);
            }
        }

        // Bottom theme-mode switcher capsule (vertical when collapsed, horizontal when expanded)
        if (sidebarCollapsed)
        {
            float swW = MathF.Min(navW - 4.4f * s, 7.6f * s);
            var swRect = new UiRect(frame.X + (navW - swW) * 0.5f, bodyBottom - switcherH, swW, switcherH);
            g.FillRoundedRect(swRect, 2.5f * s, t.SurfaceAlt.WithAlphaFraction(0.75f));
            g.DrawRoundedRect(swRect, 2.5f * s, t.Border.WithAlphaFraction(0.60f), MathF.Max(0.7f, 0.7f * s));
            float dotR = MathF.Min(1.25f * s, swW * 0.22f);
            int activeDot = t.IsDark ? 2 : 1;
            for (int d = 0; d < 3; d++)
            {
                float dy = swRect.Y + switcherH * (0.22f + d * 0.28f);
                g.FillEllipse(swRect.CenterX, dy, dotR, dotR, d == activeDot ? t.Accent : t.TextSecondary.WithAlphaFraction(0.42f));
            }
        }
        else
        {
            var swRect = new UiRect(frame.X + 3.5f * s, bodyBottom - switcherH, MathF.Max(14f, navW - 7f * s), switcherH);
            g.FillRoundedRect(swRect, 2.5f * s, t.SurfaceAlt.WithAlphaFraction(0.75f));
            g.DrawRoundedRect(swRect, 2.5f * s, t.Border.WithAlphaFraction(0.60f), MathF.Max(0.7f, 0.7f * s));
            float dotR = MathF.Min(1.3f * s, switcherH * 0.22f);
            int activeDot = t.IsDark ? 2 : 1;
            for (int d = 0; d < 3; d++)
            {
                float dx = swRect.X + swRect.Width * (0.22f + d * 0.28f);
                g.FillEllipse(dx, swRect.CenterY, dotR, dotR, d == activeDot ? t.Accent : t.TextSecondary.WithAlphaFraction(0.42f));
            }
        }

        // 3. Main Content Area (clean translucent page header + 2 stacked wireframe cards)
        float cx = navRight + 6f * s;
        float cw = MathF.Max(26f, frame.Right - cx - 6f * s);
        float cy = bodyTop + 1.5f * s;

        // Page title & subtitle
        g.FillRoundedRect(new UiRect(cx, cy, MathF.Min(22f * s, cw * 0.26f), 3.6f * s), 1.6f * s, t.TextPrimary.WithAlphaFraction(0.72f));
        cy += 5.4f * s;
        g.FillRoundedRect(new UiRect(cx, cy, MathF.Min(54f * s, cw * 0.56f), 2f * s), 1f * s, t.TextSecondary.WithAlphaFraction(0.42f));
        cy += 5.5f * s;

        float remH = MathF.Max(22f, bodyBottom - cy);
        float cardGap = 4f * s;
        float card1H = MathF.Max(16f, (remH - cardGap) * 0.50f);
        float card2H = MathF.Max(12f, remH - cardGap - card1H);
        var cardWash = t.SurfaceBg.WithAlphaFraction(0.16f);
        var cardEdge = t.Border.WithAlphaFraction(0.62f);
        float cardRadius = 3.5f * s;
        float edgeStroke = MathF.Max(0.8f, 0.85f * s);

        // Card 1: Theme/Control card silhouette (swatch + bar + accent slider)
        var card1 = new UiRect(cx, cy, cw, card1H);
        g.FillRoundedRect(card1, cardRadius, cardWash);
        g.DrawRoundedRect(card1, cardRadius, cardEdge, edgeStroke);
        var c1 = card1.Deflate(4.5f * s, 4f * s);
        if (c1.Height >= 10f && c1.Width >= 20f)
        {
            float swSize = MathF.Min(5.5f * s, c1.Height * 0.34f);
            g.FillRoundedRect(new UiRect(c1.X, c1.Y, swSize, swSize), 1.5f * s, t.Accent);
            g.FillRoundedRect(new UiRect(c1.X + swSize + 3.5f * s, c1.Y + swSize * 0.25f, MathF.Min(36f * s, c1.Width * 0.42f), 2.4f * s),
                1.2f * s, t.TextSecondary.WithAlphaFraction(0.50f));

            // Subtle accent slider bar at bottom of Card 1
            float trackY = c1.Bottom - 2.4f * s;
            float trackW = MathF.Max(14f, c1.Width * 0.68f);
            var track = new UiRect(c1.X, trackY, trackW, 2.2f * s);
            g.FillRoundedRect(track, 1.1f * s, t.SliderBg.WithAlphaFraction(0.75f));
            g.FillRoundedRect(new UiRect(track.X, track.Y, trackW * 0.72f, track.Height), 1.1f * s, t.Accent);
            g.FillEllipse(track.X + trackW * 0.72f, track.CenterY, 2.2f * s, 2.2f * s, t.Accent);
        }

        // Card 2: Lower control card silhouette (mini segmented tab + toggle rows)
        if (card2H >= 14f)
        {
            var card2 = new UiRect(cx, card1.Bottom + cardGap, cw, card2H);
            g.FillRoundedRect(card2, cardRadius, cardWash);
            g.DrawRoundedRect(card2, cardRadius, cardEdge, edgeStroke);
            var c2 = card2.Deflate(4.5f * s, 3.8f * s);
            if (c2.Height >= 8f && c2.Width >= 20f)
            {
                // Mini segmented tab on top-left
                float segW = MathF.Min(32f * s, c2.Width * 0.38f);
                float segH = MathF.Min(6.5f * s, c2.Height * 0.36f);
                var seg = new UiRect(c2.X, c2.Y, segW, segH);
                g.FillRoundedRect(seg, 1.8f * s, t.SurfaceAlt.WithAlphaFraction(0.7f));
                g.FillRoundedRect(new UiRect(seg.X + 1f * s, seg.Y + 1f * s, segW * 0.48f, MathF.Max(2f, segH - 2f * s)), 1.3f * s, t.NavSelected);

                // Bottom mini switch row
                float rowY = c2.Bottom - 4f * s;
                if (rowY > seg.Bottom + 2f * s)
                {
                    g.FillRoundedRect(new UiRect(c2.X, rowY + 0.8f * s, MathF.Min(38f * s, c2.Width * 0.45f), 2.2f * s), 1.1f * s, t.TextSecondary.WithAlphaFraction(0.42f));
                    float miniSwW = 8.5f * s, miniSwH = 4.4f * s;
                    var miniSw = new UiRect(c2.Right - miniSwW, rowY, miniSwW, miniSwH);
                    g.FillRoundedRect(miniSw, miniSwH * 0.5f, t.Accent);
                    g.FillEllipse(miniSw.Right - miniSwH * 0.5f, miniSw.CenterY, miniSwH * 0.34f, miniSwH * 0.34f, t.OnAccent);
                }
            }
        }

        g.PopClip();
    }

    private const float BehaviorCtrlHeight = 28f;
    private const float BehaviorSchematicGap = 16f;
    private const float BehaviorSchematicBelowHeight = 134f;

    private readonly record struct BehaviorSizing(
        float TabsWidth, float AdjustWidth, float ResetWidth, bool HeaderWrapped,
        float BannerHeight, bool SideBySide, float SchematicWidth, bool TwoColSliders,
        bool OsdMicStacked, bool PanelLayoutStacked,
        float LeftHeight, float Height);

    private static float MeasureThemeText(string text, float size, int weight = 400) =>
        MathF.Ceiling(D2dSharedContext.Instance.MeasureText(text, UiMetrics.FontFamily, size, weight, 800f, 40f, false).Width);

    private static float MeasureCompactButton(string label, float maxWidth) =>
        MathF.Min(maxWidth, UiPrimitives.MeasureSecondaryButtonWidth(label, 12f, hasIcon: true, bold: true, minWidth: 68f));

    private BehaviorSizing MeasureBehaviorCard(float width)
    {
        bool isPanel = _behaviorPanelTab;
        bool adjusting = isPanel ? _actions.Host.IsPanelAdjusting : _actions.Host.IsOsdAdjusting;
        ReadOnlySpan<UiTextSegment> tabs =
        [
            new("th.beh.tab.osd", L10n.T("Th.OsdTab")),
            new("th.beh.tab.panel", L10n.T("Th.QuickPanelTab")),
        ];
        Span<float> tabW = stackalloc float[2];
        float tabsWidth = MathF.Min(width, UiSegmentedSwitch.MeasureTextSegments(tabs, tabW, 11.5f, 18f, 64f));

        string adjustLabel = L10n.T(adjusting ? (isPanel ? "Exp.PanelPosAdjustCancel" : "Exp.OsdAdjustCancel") : "Exp.PanelPosAdjust");
        string resetLabel = L10n.T("Th.ResetShort");
        float adjustWidth = MeasureCompactButton(adjustLabel, width * 0.6f);
        float resetWidth = MeasureCompactButton(resetLabel, width * 0.35f);
        float buttonsWidth = adjustWidth + 8f + resetWidth;
        bool headerWrapped = tabsWidth + 12f + buttonsWidth > width;
        float headerH = headerWrapped ? BehaviorCtrlHeight * 2f + 8f : BehaviorCtrlHeight;

        float bannerHeight = 0f;
        if (adjusting)
        {
            string hint = L10n.T(isPanel ? "Exp.PanelPosHint2" : "Exp.OsdAdjustHint");
            float h = D2dSharedContext.Instance.MeasureText(hint, UiMetrics.FontFamily, 11.5f, 400, MathF.Max(60f, width - 20f), 80f, wrap: true).Height;
            bannerHeight = MathF.Max(28f, MathF.Ceiling(h) + 12f);
        }

        bool sideBySide = width >= 580f;
        float schematicWidth = sideBySide ? Math.Clamp(width * 0.34f, 198f, 238f) : width;
        float leftWidth = sideBySide ? MathF.Max(1f, width - schematicWidth - BehaviorSchematicGap) : width;

        bool twoColSliders = leftWidth >= 400f;
        bool osdMicStacked = false, panelLayoutStacked = false;
        float leftHeight;

        if (!isPanel)
        {
            ReadOnlySpan<UiTextSegment> micSegs = [new("a", L10n.T("Th.MicMuteOff")), new("b", L10n.T("Th.MicMuteAll")), new("c", L10n.T("Th.MicMuteDefault"))];
            Span<float> micW = stackalloc float[3];
            float micBarW = UiSegmentedSwitch.MeasureTextSegments(micSegs, micW, 11.5f, 14f, 40f);
            osdMicStacked = MeasureThemeText(L10n.T("Th.MicMutePersist"), 12.5f, 500) + 12f + micBarW > leftWidth;

            float micRowH = osdMicStacked ? 20f + 4f + BehaviorCtrlHeight : BehaviorCtrlHeight;
            float slidersH = twoColSliders ? 28f * 2f + 6f : 28f * 4f + 6f * 3f;
            leftHeight = micRowH + 19f + slidersH;
        }
        else
        {
            ReadOnlySpan<UiTextSegment> laySegs = [new("a", L10n.T("Th.LayoutTwoRow")), new("b", L10n.T("Th.LayoutCompact"))];
            Span<float> layW = stackalloc float[2];
            float layBarW = UiSegmentedSwitch.MeasureTextSegments(laySegs, layW, 11.5f, 16f, 56f);
            panelLayoutStacked = MeasureThemeText(L10n.T("Th.AppRowLayout"), 12.5f, 500) + 12f + layBarW > leftWidth;

            float layoutRowH = panelLayoutStacked ? 20f + 4f + BehaviorCtrlHeight : BehaviorCtrlHeight;
            leftHeight = 30f + 10f + layoutRowH + 18f + 28f + 6f + 28f;
        }

        float bodyHeight = sideBySide ? MathF.Max(leftHeight, 146f) : leftHeight + 14f + BehaviorSchematicBelowHeight;
        float total = headerH + 20f + (bannerHeight > 0f ? bannerHeight + 10f : 0f) + bodyHeight;
        return new(tabsWidth, adjustWidth, resetWidth, headerWrapped, bannerHeight, sideBySide, schematicWidth,
            twoColSliders, osdMicStacked, panelLayoutStacked, leftHeight, total);
    }

    private void RenderBehaviorCard(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect inner, BehaviorSizing sizing, AppConfig cfg)
    {
        bool isPanel = _behaviorPanelTab;
        bool adjusting = isPanel ? _actions.Host.IsPanelAdjusting : _actions.Host.IsOsdAdjusting;
        float y = inner.Y;

        // --- Unified Header: [ Screen OSD | Quick Panel ] + Contextual [ Adjust ] [ Reset ] ---
        ReadOnlySpan<UiTextSegment> tabs =
        [
            new("th.beh.tab.osd", L10n.T("Th.OsdTab")),
            new("th.beh.tab.panel", L10n.T("Th.QuickPanelTab")),
        ];
        Span<float> tabW = stackalloc float[2];
        UiSegmentedSwitch.MeasureTextSegments(tabs, tabW, 11.5f, 18f, 64f);
        var tabRect = new UiRect(inner.X, y, sizing.TabsWidth, BehaviorCtrlHeight);
        UiSegmentedSwitch.DrawTextSegments(g, t, hit, tabRect, tabs, tabW, isPanel ? 1 : 0, true, 11.5f, _switches);
        _clicks["th.beh.tab.osd"] = () => SwitchBehaviorTab(panel: false);
        _clicks["th.beh.tab.panel"] = () => SwitchBehaviorTab(panel: true);

        float btnY = sizing.HeaderWrapped ? y + BehaviorCtrlHeight + 8f : y;
        var rstRect = new UiRect(inner.Right - sizing.ResetWidth, btnY, sizing.ResetWidth, BehaviorCtrlHeight);
        var adjRect = new UiRect(rstRect.X - 8f - sizing.AdjustWidth, btnY, sizing.AdjustWidth, BehaviorCtrlHeight);
        string adjustLabel = L10n.T(adjusting ? (isPanel ? "Exp.PanelPosAdjustCancel" : "Exp.OsdAdjustCancel") : "Exp.PanelPosAdjust");
        string adjustId = isPanel ? "th.panel.adjust" : "th.osd.adjust";
        string resetId = isPanel ? "th.panel.reset" : "th.osd.reset";

        UiPrimitives.DrawSecondaryButton(g, t, hit, adjustId, adjRect, adjustLabel, fontSize: 12f, icon: UiIcon.Position,
            active: adjusting, tooltip: L10n.T(isPanel ? "Exp.PanelPosHint2" : "Exp.OsdAdjustHint"));
        UiPrimitives.DrawSecondaryButton(g, t, hit, resetId, rstRect, L10n.T("Th.ResetShort"), fontSize: 12f, icon: UiIcon.Reset,
            tooltip: L10n.T(isPanel ? "Exp.PanelPosReset" : "Exp.OsdResetHint"));

        if (isPanel)
        {
            _clicks[adjustId] = () =>
            {
                if (_actions.Host.IsPanelAdjusting) _actions.Host.CancelPanelAdjust();
                else _actions.Host.BeginQuickPanelAdjust();
            };
            _clicks[resetId] = () =>
            {
                _actions.Host.CancelPanelAdjust();
                cfg.QuickPanelPosMode = "default";
                cfg.QuickPanelCustomX = -1;
                cfg.QuickPanelCustomY = -1;
                if (!_actions.CommitSettings(notify: true)) return;
                _actions.ShowNotice(L10n.T("Exp.PanelPosResetDone"));
            };
        }
        else
        {
            _clicks[adjustId] = () =>
            {
                if (_actions.Host.IsOsdAdjusting) _actions.Host.CancelOsdAdjust();
                else _actions.Host.BeginOsdAdjust();
            };
            _clicks[resetId] = ResetOsdSettings;
        }

        y = btnY + BehaviorCtrlHeight + 10f;
        g.DrawLine(inner.X, y, inner.Right, y, t.Border, 1f, roundCaps: false);
        y += 10f;

        // --- Conditional Drag Guide Banner (only while actively adjusting position) ---
        if (sizing.BannerHeight > 0f)
        {
            var banner = new UiRect(inner.X, y, inner.Width, sizing.BannerHeight);
            g.FillRoundedRect(banner, 7f, t.Accent.WithAlphaFraction(t.IsDark ? 0.14f : 0.10f));
            g.DrawRoundedRect(banner, 7f, t.Accent.WithAlphaFraction(0.42f), 1f);
            g.DrawText(L10n.T(isPanel ? "Exp.PanelPosHint2" : "Exp.OsdAdjustHint"), banner.Deflate(10f, 5f),
                t.TextPrimary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center, wrap: true);
            y += sizing.BannerHeight + 10f;
        }

        float bodyHeight = MathF.Max(1f, inner.Bottom - y);
        float leftWidth = sizing.SideBySide ? MathF.Max(1f, inner.Width - sizing.SchematicWidth - BehaviorSchematicGap) : inner.Width;
        var leftArea = new UiRect(inner.X, y, leftWidth, sizing.SideBySide ? bodyHeight : sizing.LeftHeight);
        var schematicArea = sizing.SideBySide
            ? new UiRect(inner.Right - sizing.SchematicWidth, y, sizing.SchematicWidth, bodyHeight)
            : new UiRect(inner.X, leftArea.Bottom + 14f, inner.Width, BehaviorSchematicBelowHeight);

        if (!isPanel)
        {
            _panelHeightSliderRect = default;
            RenderOsdTabControls(g, t, hit, leftArea, sizing, cfg);
            DrawOsdSchematic(g, t, schematicArea, cfg, _actions.Host.IsOsdAdjusting);
        }
        else
        {
            _osdWidthSliderRect = _osdFontSliderRect = _osdFadeInSliderRect = _osdFadeOutSliderRect = default;
            RenderPanelTabControls(g, t, hit, leftArea, sizing, cfg);
            DrawPanelSchematic(g, t, schematicArea, cfg);
        }
    }

    private void SwitchBehaviorTab(bool panel)
    {
        if (_behaviorPanelTab == panel) return;
        FinishSliderDrag(preview: false);
        _behaviorPanelTab = panel;
        _actions.Invalidate();
    }

    private void RenderOsdTabControls(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect area, BehaviorSizing sizing, AppConfig cfg)
    {
        float y = area.Y;

        // Row 1: Mic Mute Persistence [ Off | All muted | Default mic ]
        ReadOnlySpan<UiTextSegment> micSegs =
        [
            new("th.osd.mic.off", L10n.T("Th.MicMuteOff")),
            new("th.osd.mic.all", L10n.T("Th.MicMuteAll"), Tooltip: L10n.T("Theme.MicMuteOsdPersist")),
            new("th.osd.mic.default", L10n.T("Th.MicMuteDefault"), Tooltip: L10n.T("Theme.MicMuteTrackInput")),
        ];
        Span<float> micW = stackalloc float[3];
        float micBarW = MathF.Min(area.Width, UiSegmentedSwitch.MeasureTextSegments(micSegs, micW, 11.5f, 14f, 40f));
        int micSelected = cfg.MicMuteOsdDefaultInputPersistent ? 2 : cfg.MicMuteOsdPersistent ? 1 : 0;
        y += DrawSegmentedSettingRow(g, t, hit, area.X, y, area.Width, L10n.T("Th.MicMutePersist"), null,
            micSegs, micW, micBarW, micSelected, sizing.OsdMicStacked);
        _clicks["th.osd.mic.off"] = () => SetMicMuteMode(0);
        _clicks["th.osd.mic.all"] = () => SetMicMuteMode(1);
        _clicks["th.osd.mic.default"] = () => SetMicMuteMode(2);

        // Divider + 2x2 Compact Size & Animation Sliders
        y += 10f;
        g.DrawLine(area.X, y, area.Right, y, t.Border, 1f, roundCaps: false);
        y += 9f;

        double fontScale = Math.Clamp(cfg.OsdFontScale, 0.7, 2.0);
        if (sizing.TwoColSliders)
        {
            const float colGap = 14f;
            float colW = (area.Width - colGap) * 0.5f;
            float rx = area.X + colW + colGap;

            _osdWidthSliderRect = DrawCompactSlider(g, t, hit, "th.osd.w", new UiRect(area.X, y, colW, 28f),
                L10n.T("Th.OsdWidthShort"), $"{cfg.OsdWidth}px", (cfg.OsdWidth - 180f) / (600f - 180f), L10n.T("Exp.OsdWidthLabel"));
            _osdFontSliderRect = DrawCompactSlider(g, t, hit, "th.osd.font", new UiRect(rx, y, colW, 28f),
                L10n.T("Th.OsdFontShort"), $"{(int)Math.Round(fontScale * 100)}%", (float)((fontScale - 0.7) / (2.0 - 0.7)), L10n.T("Exp.OsdFontLabel"));
            y += 34f;
            _osdFadeInSliderRect = DrawCompactSlider(g, t, hit, "th.osd.fin", new UiRect(area.X, y, colW, 28f),
                L10n.T("Th.OsdFadeInShort"), $"{cfg.OsdFadeInMs}ms", cfg.OsdFadeInMs / 500f, L10n.T("Exp.OsdFadeInLabel"));
            _osdFadeOutSliderRect = DrawCompactSlider(g, t, hit, "th.osd.fout", new UiRect(rx, y, colW, 28f),
                L10n.T("Th.OsdFadeOutShort"), $"{cfg.OsdFadeOutMs}ms", cfg.OsdFadeOutMs / 1000f, L10n.T("Exp.OsdFadeOutLabel"));
        }
        else
        {
            _osdWidthSliderRect = DrawCompactSlider(g, t, hit, "th.osd.w", new UiRect(area.X, y, area.Width, 28f),
                L10n.T("Th.OsdWidthShort"), $"{cfg.OsdWidth}px", (cfg.OsdWidth - 180f) / (600f - 180f), L10n.T("Exp.OsdWidthLabel"));
            y += 34f;
            _osdFontSliderRect = DrawCompactSlider(g, t, hit, "th.osd.font", new UiRect(area.X, y, area.Width, 28f),
                L10n.T("Th.OsdFontShort"), $"{(int)Math.Round(fontScale * 100)}%", (float)((fontScale - 0.7) / (2.0 - 0.7)), L10n.T("Exp.OsdFontLabel"));
            y += 34f;
            _osdFadeInSliderRect = DrawCompactSlider(g, t, hit, "th.osd.fin", new UiRect(area.X, y, area.Width, 28f),
                L10n.T("Th.OsdFadeInShort"), $"{cfg.OsdFadeInMs}ms", cfg.OsdFadeInMs / 500f, L10n.T("Exp.OsdFadeInLabel"));
            y += 34f;
            _osdFadeOutSliderRect = DrawCompactSlider(g, t, hit, "th.osd.fout", new UiRect(area.X, y, area.Width, 28f),
                L10n.T("Th.OsdFadeOutShort"), $"{cfg.OsdFadeOutMs}ms", cfg.OsdFadeOutMs / 1000f, L10n.T("Exp.OsdFadeOutLabel"));
        }
    }

    private void RenderPanelTabControls(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect area, BehaviorSizing sizing, AppConfig cfg)
    {
        float y = area.Y;

        // Row 1: Panel Height Slider
        int pHeight = Math.Clamp(cfg.QuickPanelHeight, 350, 850);
        string hLabel = L10n.T("Th.PanelHeightShort");
        float hLabelW = MathF.Min(area.Width * 0.36f, MeasureThemeText(hLabel, 12.5f, 500));
        var hLabelRect = new UiRect(area.X, y, hLabelW, 30f);
        hit.Add("th.panel.h.label", hLabelRect, UiCursorKind.Arrow, L10n.T("Exp.PanelHeightHint"));
        g.DrawText(hLabel, hLabelRect, t.TextPrimary, 12.5f, 500, UiTextAlign.Leading, UiVertAlign.Center);

        var hBadge = new UiRect(area.Right - 54f, y + 3f, 54f, 24f);
        g.FillRoundedRect(hBadge, 6f, t.SurfaceAlt);
        g.DrawRoundedRect(hBadge, 6f, t.Border, 1f);
        g.DrawText($"{pHeight} px", hBadge, t.TextPrimary, 11.5f, 600, UiTextAlign.Center, UiVertAlign.Center);

        float sliderX = hLabelRect.Right + 10f;
        _panelHeightSliderRect = new UiRect(sliderX, y, MathF.Max(60f, hBadge.X - sliderX - 10f), 30f);
        UiPrimitives.DrawValueSlider(g, t, hit, "th.panel.h", _panelHeightSliderRect, (pHeight - 350f) / (850f - 350f));
        y += 40f;

        // Row 2: App Row Layout [ Standard | Compact ]
        ReadOnlySpan<UiTextSegment> laySegs =
        [
            new("th.panel.layout.std", L10n.T("Th.LayoutTwoRow")),
            new("th.panel.layout.compact", L10n.T("Th.LayoutCompact")),
        ];
        Span<float> layW = stackalloc float[2];
        float layBarW = MathF.Min(area.Width, UiSegmentedSwitch.MeasureTextSegments(laySegs, layW, 11.5f, 16f, 56f));
        y += DrawSegmentedSettingRow(g, t, hit, area.X, y, area.Width, L10n.T("Th.AppRowLayout"), L10n.T("Theme.PanelLegacyRowsHint"),
            laySegs, layW, layBarW, cfg.QuickPanelUseLegacyAppRows ? 1 : 0, sizing.PanelLayoutStacked);
        _clicks["th.panel.layout.std"] = () => SetPanelLegacyRows(false);
        _clicks["th.panel.layout.compact"] = () => SetPanelLegacyRows(true);

        // Divider + 2 Concise Toggles
        y += 10f;
        g.DrawLine(area.X, y, area.Right, y, t.Border, 1f, roundCaps: false);
        y += 8f;

        DrawToggleRow(g, t, hit, "th.panel.peak", new UiRect(area.X, y, area.Width, 28f),
            L10n.T("Th.AppPeakShort"), null, cfg.ShowAppPeakMeter,
            () => { cfg.ShowAppPeakMeter = !cfg.ShowAppPeakMeter; _actions.CommitSettings(notify: true); },
            tooltip: L10n.T("Theme.AppPeakMeter"));
        y += 34f;

        if (cfg.QuickPanelUseLegacyAppRows)
        {
            DrawToggleRow(g, t, hit, "th.panel.compactOut", new UiRect(area.X, y, area.Width, 28f),
                L10n.T("Theme.PanelCompactOutputName"), null, cfg.QuickPanelCompactShowOutputName,
                () => { cfg.QuickPanelCompactShowOutputName = !cfg.QuickPanelCompactShowOutputName; _actions.CommitSettings(notify: true); },
                tooltip: L10n.T("Theme.PanelCompactOutputNameHint"));
        }
        else
        {
            DrawToggleRow(g, t, hit, "th.panel.fullOut", new UiRect(area.X, y, area.Width, 28f),
                L10n.T("Theme.PanelCompactOutputName"), null, cfg.QuickPanelShowOutputName,
                () => { cfg.QuickPanelShowOutputName = !cfg.QuickPanelShowOutputName; _actions.CommitSettings(notify: true); },
                tooltip: L10n.T("Theme.PanelOutputNameHint"));
        }
    }

    private float DrawSegmentedSettingRow(
        D2dTarget g, UiThemePalette t, UiHitMap hit, float x, float y, float width,
        string label, string? tooltip, ReadOnlySpan<UiTextSegment> segments, ReadOnlySpan<float> weights,
        float barWidth, int selected, bool stacked)
    {
        if (!stacked)
        {
            var labelRect = new UiRect(x, y, MathF.Max(1f, width - barWidth - 10f), BehaviorCtrlHeight);
            if (!string.IsNullOrEmpty(tooltip)) hit.Add($"th.lbl.{segments[0].Id}", labelRect, UiCursorKind.Arrow, tooltip);
            g.DrawText(label, labelRect, t.TextPrimary, 12.5f, 500, UiTextAlign.Leading, UiVertAlign.Center);
            UiSegmentedSwitch.DrawTextSegments(g, t, hit, new UiRect(x + width - barWidth, y, barWidth, BehaviorCtrlHeight),
                segments, weights, selected, true, 11.5f, _switches);
            return BehaviorCtrlHeight;
        }

        var topLabel = new UiRect(x, y, width, 20f);
        if (!string.IsNullOrEmpty(tooltip)) hit.Add($"th.lbl.{segments[0].Id}", topLabel, UiCursorKind.Arrow, tooltip);
        g.DrawText(label, topLabel, t.TextPrimary, 12.5f, 500, UiTextAlign.Leading, UiVertAlign.Center);
        UiSegmentedSwitch.DrawTextSegments(g, t, hit, new UiRect(x, y + 24f, MathF.Min(width, MathF.Max(barWidth, width)), BehaviorCtrlHeight),
            segments, weights, selected, true, 11.5f, _switches);
        return 24f + BehaviorCtrlHeight;
    }

    private static UiRect DrawCompactSlider(D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiRect rect,
        string label, string valText, float norm01, string? tooltip = null)
    {
        float labelW = MathF.Min(rect.Width * 0.34f, MathF.Max(34f, MeasureThemeText(label, 11.5f, 400) + 2f));
        var labelRect = new UiRect(rect.X, rect.Y, labelW, rect.Height);
        if (!string.IsNullOrEmpty(tooltip)) hit.Add($"{id}.lbl", labelRect, UiCursorKind.Arrow, tooltip);
        g.DrawText(label, labelRect, t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);

        const float valW = 44f;
        var valRect = new UiRect(rect.Right - valW, rect.Y, valW, rect.Height);
        g.DrawText(valText, valRect, t.TextPrimary, 11.5f, 500, UiTextAlign.Trailing, UiVertAlign.Center,
            fontFamily: UiMetrics.MonoFontFamily);

        float sliderX = labelRect.Right + 6f;
        var sliderRect = new UiRect(sliderX, rect.Y, MathF.Max(42f, valRect.X - sliderX - 6f), rect.Height);
        UiPrimitives.DrawValueSlider(g, t, hit, id, sliderRect, Math.Clamp(norm01, 0f, 1f));
        return sliderRect;
    }

    private static void DrawOsdSchematic(D2dTarget g, UiThemePalette t, UiRect rect, AppConfig cfg, bool adjusting)
    {
        g.FillRoundedRect(rect, 10f, t.SurfaceAlt);
        g.DrawRoundedRect(rect, 10f, t.Border, 1f);
        var inner = rect.Deflate(10f);

        g.DrawText(L10n.T("Th.OsdSchematicTitle"), new UiRect(inner.X, inner.Y, inner.Width - 46f, 18f),
            t.TextSecondary, 11.5f, 500, UiTextAlign.Leading, UiVertAlign.Center);
        g.DrawText($"{cfg.OsdWidth}px", new UiRect(inner.Right - 46f, inner.Y, 46f, 18f),
            t.TextSecondary.WithAlphaFraction(0.75f), 11f, 400, UiTextAlign.Trailing, UiVertAlign.Center,
            fontFamily: UiMetrics.MonoFontFamily);

        // Mirrors OsdWindow.OnRender verbatim in miniature:
        // Title (OsdTitleText) -> Speaker icon + big Accent % + full-width OsdAccent track
        float contentTop = inner.Y + 22f;
        float badgeSpace = 24f;
        float availableH = MathF.Max(40f, inner.Bottom - contentTop - badgeSpace);

        float widthRatio = Math.Clamp((cfg.OsdWidth - 180f) / (600f - 180f), 0f, 1f);
        float cardW = inner.Width * (0.60f + widthRatio * 0.38f);
        float rawFontScale = (float)Math.Clamp(cfg.OsdFontScale, 0.7, 2.0);
        float s = Math.Clamp(0.62f * rawFontScale, 0.46f, 0.96f);

        void ComputeOsdMetrics(float scale, out float padX, out float padY, out float titleH, out float rowGap, out float valueRowH, out float trackGap, out float trackH, out float totalH)
        {
            padX = MathF.Max(8f, 14f * scale);
            padY = MathF.Max(5f, 8f * scale);
            titleH = MathF.Max(12f, 16f * scale);
            rowGap = MathF.Max(1.5f, 2.5f * scale);
            valueRowH = MathF.Max(15f, 24f * scale);
            trackGap = MathF.Max(3.5f, 6f * scale);
            trackH = MathF.Max(2.5f, 4f * scale);
            totalH = padY * 2f + titleH + rowGap + valueRowH + trackGap + trackH;
        }

        ComputeOsdMetrics(s, out float padX, out float padY, out float titleH, out float rowGap, out float valueRowH, out float trackGap, out float trackH, out float desiredH);
        if (desiredH > availableH)
        {
            s = MathF.Max(0.36f, s * (availableH / desiredH));
            ComputeOsdMetrics(s, out padX, out padY, out titleH, out rowGap, out valueRowH, out trackGap, out trackH, out desiredH);
        }
        float cardH = MathF.Min(availableH, desiredH);
        float cardY = contentTop + MathF.Max(0f, (availableH - cardH) * 0.5f);
        var card = new UiRect(inner.CenterX - cardW * 0.5f, cardY, cardW, cardH);

        float radius = MathF.Min(10f * s, cardH * 0.35f);
        g.FillRoundedRect(card, radius, t.SurfaceBgAlpha);
        g.DrawRoundedRect(card, radius, adjusting ? t.Accent : t.Border, adjusting ? 1.5f : 1f);

        g.PushClip(card.Deflate(1f));
        float contentW = MathF.Max(10f, card.Width - padX * 2f);
        var titleRect = new UiRect(card.X + padX, card.Y + padY, contentW, titleH);
        g.DrawText(L10n.T("Th.SchematicSpeaker"), titleRect, t.OsdTitleText,
            MathF.Max(8.5f, 12f * s), 400, UiTextAlign.Leading, UiVertAlign.Center);

        float volTop = titleRect.Bottom + rowGap;
        float iconColW = MathF.Min(26f * s, contentW * 0.26f);
        float iconSize = MathF.Min(17f * s, iconColW / 1.25f);
        var iconBox = new UiRect(card.X + padX, volTop + (valueRowH - iconSize) * 0.5f, iconSize, iconSize);
        g.DrawIcon(UiIcon.Speaker, iconBox, t.Accent, 1.6f);

        float numSize = MathF.Min(18f * s, MathF.Max(10f, (contentW - iconColW) / 3.4f));
        var pctRect = new UiRect(card.X + padX + iconColW, volTop, MathF.Max(10f, contentW - iconColW), valueRowH);
        g.DrawText("74%", pctRect, t.Accent, numSize, 600, UiTextAlign.Leading, UiVertAlign.Center);

        float trackY = MathF.Min(card.Bottom - padY - trackH, volTop + valueRowH + trackGap);
        float trackR = trackH * 0.5f;
        var trackRect = new UiRect(card.X + padX, trackY, contentW, trackH);
        g.FillRoundedRect(trackRect, trackR, t.SliderBg);
        g.FillRoundedRect(trackRect with { Width = contentW * 0.74f }, trackR, t.OsdAccent);
        g.PopClip();

        // Mic-mute persistence indicator below the OSD preview
        int micMode = cfg.MicMuteOsdDefaultInputPersistent ? 2 : cfg.MicMuteOsdPersistent ? 1 : 0;
        string modeShort = micMode switch
        {
            1 => L10n.T("Th.MicMuteAll"),
            2 => L10n.T("Th.MicMuteDefault"),
            _ => L10n.T("Th.MicMuteOff")
        };
        string fullMicLabel = $"{L10n.T("Th.MicMutePersist")}: {modeShort}";
        bool micActive = micMode != 0;
        float iconPad = micActive ? 14f : 0f;
        string micLabel = MeasureThemeText(fullMicLabel, 10.5f, 500) + 16f + iconPad <= inner.Width ? fullMicLabel : modeShort;
        float badgeW = MathF.Min(inner.Width, MeasureThemeText(micLabel, 10.5f, 500) + 16f + iconPad);
        var micBadge = new UiRect(inner.CenterX - badgeW * 0.5f, inner.Bottom - 20f, badgeW, 20f);
        g.FillRoundedRect(micBadge, 10f, micActive ? t.Accent.WithAlphaFraction(t.IsDark ? 0.16f : 0.11f) : t.SurfaceBg.WithAlphaFraction(0.55f));
        g.DrawRoundedRect(micBadge, 10f, micActive ? t.Accent.WithAlphaFraction(0.42f) : t.Border, 1f);
        if (micActive)
        {
            g.DrawIcon(UiIcon.MicMuted, new UiRect(micBadge.X + 7f, micBadge.CenterY - 5.5f, 11f, 11f), t.Accent, 1.6f);
            g.DrawText(micLabel, micBadge.Deflate(20f, 0f, 7f, 0f), t.TextPrimary, 10.5f, 500, UiTextAlign.Leading, UiVertAlign.Center);
        }
        else
        {
            g.DrawText(micLabel, micBadge.Deflate(8f, 0f), t.TextSecondary, 10.5f, 400, UiTextAlign.Center, UiVertAlign.Center);
        }
    }

    private static void DrawPanelSchematic(D2dTarget g, UiThemePalette t, UiRect rect, AppConfig cfg)
    {
        g.FillRoundedRect(rect, 10f, t.SurfaceAlt);
        g.DrawRoundedRect(rect, 10f, t.Border, 1f);
        var inner = rect.Deflate(10f);

        int pHeight = Math.Clamp(cfg.QuickPanelHeight, 350, 850);
        g.DrawText(L10n.T("Th.PanelSchematicTitle"), new UiRect(inner.X, inner.Y, inner.Width - 46f, 18f),
            t.TextSecondary, 11.5f, 500, UiTextAlign.Leading, UiVertAlign.Center);
        g.DrawText($"{pHeight}px", new UiRect(inner.Right - 46f, inner.Y, 46f, 18f),
            t.TextSecondary.WithAlphaFraction(0.75f), 11f, 400, UiTextAlign.Trailing, UiVertAlign.Center,
            fontFamily: UiMetrics.MonoFontFamily);

        // Mirrors QuickPanelWindow.RenderAppRow + UiPrimitives.DrawVolumeSlider(compact: true) verbatim:
        // Left: 30x30 icon button | Middle: compact single slider OR (AppName [· OutputName] + slider) | Right: expand chevron [or OutputName + chevron]
        // Peak meter renders INSIDE the slider track using t.AccentPeak, with solid circular Accent thumb.
        bool legacyLayout = cfg.QuickPanelUseLegacyAppRows;
        float contentTop = inner.Y + 22f;
        float contentH = MathF.Max(40f, inner.Bottom - contentTop);

        var panelBox = new UiRect(inner.X, contentTop + MathF.Max(0f, (contentH - (legacyLayout ? 46f : 62f)) * 0.5f),
            inner.Width, legacyLayout ? 46f : 62f);
        g.FillRoundedRect(panelBox, 9f, t.SurfaceBgAlpha);
        g.DrawRoundedRect(panelBox, 9f, t.Border, 1f);

        var headerRect = panelBox.Deflate(5f, 5f);
        g.FillRoundedRect(headerRect, 7f, t.Overlay);
        g.FillRoundedRect(new UiRect(headerRect.X + 1f, headerRect.Y + 5f, 2.5f, MathF.Max(8f, headerRect.Height - 10f)), 1.25f, t.Accent);

        // Left app icon button
        var iconBtn = new UiRect(headerRect.X + 4f, headerRect.CenterY - 13f, 26f, 26f);
        var iconBox = new UiRect(iconBtn.CenterX - 8f, iconBtn.CenterY - 8f, 16f, 16f);
        g.DrawText("♪", iconBox, t.TextPrimary, 13f, 600, UiTextAlign.Center, UiVertAlign.Center);

        // Right expand button (matching QuickPanelWindow lines 1292-1319)
        bool showCompactOutName = legacyLayout && cfg.QuickPanelCompactShowOutputName;
        string outName = L10n.T("Th.SchematicHeadphones");
        float expandW = showCompactOutName
            ? MathF.Min(headerRect.Width * 0.34f, MathF.Max(44f, MeasureThemeText(outName, 10.5f, 400) + 18f))
            : 26f;
        float expandH = legacyLayout ? (showCompactOutName ? 22f : 20f) : 28f;
        var expandRect = new UiRect(headerRect.Right - expandW - 2f, headerRect.CenterY - expandH * 0.5f, expandW, expandH);

        if (showCompactOutName)
        {
            var outRect = new UiRect(expandRect.X + 3f, expandRect.Y, MathF.Max(8f, expandRect.Width - 15f), expandRect.Height);
            float outFont = MeasureThemeText(outName, 10.5f, 400) > outRect.Width ? 9.5f : 10.5f;
            g.DrawText(outName, outRect, t.TextSecondary, outFont, 400, UiTextAlign.Leading, UiVertAlign.Center);
            g.DrawIcon(UiIcon.ChevronDown, new UiRect(expandRect.Right - 12f, expandRect.CenterY - 4.5f, 9f, 9f),
                t.TextSecondary, 1.8f);
        }
        else
        {
            g.DrawIcon(UiIcon.ChevronDown, new UiRect(expandRect.CenterX - 5f, expandRect.CenterY - 5f, 10f, 10f),
                t.TextSecondary, 1.8f);
        }

        float midX = iconBtn.Right + 2f;
        float midW = MathF.Max(36f, expandRect.X - 4f - midX);
        if (legacyLayout)
        {
            DrawPreviewVolumeSlider(g, t, new UiRect(midX, headerRect.CenterY - 12f, midW, 24f), 0.78f, 0.68f, cfg.ShowAppPeakMeter);
        }
        else
        {
            string title = L10n.T("Th.SchematicMusicApp");
            if (cfg.QuickPanelShowOutputName) title += $" · {outName}";
            var nameRect = new UiRect(midX + 6f, headerRect.Y + 3f, MathF.Max(16f, midW - 10f), 16f);
            float titleFont = MeasureThemeText(title, 11.5f, 600) > nameRect.Width ? 10f : 11.5f;
            g.DrawText(title, nameRect, t.TextPrimary, titleFont, 600, UiTextAlign.Leading, UiVertAlign.Center);

            DrawPreviewVolumeSlider(g, t, new UiRect(midX, headerRect.Y + 21f, midW, 26f), 0.78f, 0.68f, cfg.ShowAppPeakMeter);
        }
    }

    private static void DrawPreviewVolumeSlider(D2dTarget g, UiThemePalette t, UiRect rect, float value01, float peak01, bool showPeak)
    {
        const float inset = 7f;
        var track = new UiRect(rect.X + inset, rect.CenterY - 2f, MathF.Max(1f, rect.Width - inset * 2f), 4f);
        g.FillRoundedRect(track, 2f, t.SliderBg);

        float fillW = track.Width * Math.Clamp(value01, 0f, 1f);
        if (fillW > 0.5f)
            g.FillRoundedRect(track with { Width = fillW }, 2f, t.Accent);

        if (showPeak && fillW > 0.5f)
            g.FillRoundedRect(track with { Width = fillW * Math.Clamp(peak01, 0f, 1f) }, 2f, t.AccentPeak);

        g.FillEllipse(track.X + fillW, rect.CenterY, 6.5f, 6.5f, t.Accent);
    }

    private void SetMicMuteMode(int mode)
    {
        var cfg = _actions.Config;
        bool all = mode == 1;
        bool def = mode == 2;
        if (cfg.MicMuteOsdPersistent == all && cfg.MicMuteOsdDefaultInputPersistent == def) return;
        cfg.MicMuteOsdPersistent = all;
        cfg.MicMuteOsdDefaultInputPersistent = def;
        _actions.CommitSettings(notify: true);
    }

    private void SetPanelLegacyRows(bool legacy)
    {
        var cfg = _actions.Config;
        if (cfg.QuickPanelUseLegacyAppRows == legacy) return;
        cfg.QuickPanelUseLegacyAppRows = legacy;
        _actions.CommitSettings(notify: true);
    }

    private void ToggleAcrylic()
    {
        var cfg = _actions.Config;
        cfg.AcrylicEnabled = !cfg.AcrylicEnabled;
        if (!_actions.CommitSettings()) return;
        if (cfg.AcrylicEnabled) LayeredWindow.ResetAcrylicAvailability();
        _actions.NotifyThemeChanged();
    }

    private void DrawToggleRow(
        D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiRect rect,
        string label, string? hint, bool isChecked, Action onToggle, string? tooltip = null, UiIcon? icon = null, bool mutedIcon = false)
    {
        hit.Add(id, rect, UiCursorKind.Hand, tooltip);
        _clicks[id] = onToggle;
        if (icon is { } glyph)
        {
            g.DrawIcon(glyph, new UiRect(rect.X, rect.CenterY - 7f, 14f, 14f), mutedIcon ? t.TextSecondary : t.Accent, 1.7f);
            rect = rect.Deflate(20f, 0f, 0f, 0f);
        }
        float textW = MathF.Max(60f, rect.Width - 46f);
        if (string.IsNullOrEmpty(hint))
        {
            g.DrawText(label, new UiRect(rect.X, rect.Y, textW, rect.Height), t.TextPrimary, 12.5f, 400,
                UiTextAlign.Leading, UiVertAlign.Center);
        }
        else
        {
            float blockTop = rect.Y + MathF.Max(0f, (rect.Height - 38f) * 0.5f);
            g.DrawText(label, new UiRect(rect.X, blockTop, textW, 20f), t.TextPrimary, 12.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            g.DrawText(hint, new UiRect(rect.X, blockTop + 20f, textW, 18f), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        }
        UiPrimitives.DrawSwitch(g, t, hit, id, new UiRect(rect.Right - 36f, rect.CenterY - 12f, 34f, 24f), isChecked, tooltip: tooltip);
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
