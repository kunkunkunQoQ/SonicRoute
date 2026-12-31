using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;
#if SONICROUTE_HOLIDAYS
using SonicRoute.Native.Ui.Holidays;
#endif

namespace SonicRoute.Native.Product.Views;

internal sealed class ExperimentalPageView(IViewHostActions actions) : IViewPage
{
    private const float CardPadX = 18f;
    private const float CardPadY = 16f;
    private const float CardGap = 14f;
#if SONICROUTE_HOLIDAYS
    private const float PillHeight = 28f;
    private const float PillGapX = 7f;
    private const float PillGapY = 7f;
#endif

    private readonly UiScrollState _scroll = new();
    private readonly Dictionary<string, Action> _clicks = new(StringComparer.Ordinal);
    private UiRect _contentRect;
    private bool _clearingHistory;
    private bool _configBusy;
    private bool _disposed;

    public void OnActivated() { }

    public void OnDeactivated()
    {
        _scroll.EndDrag();
        actions.CloseInlineEdit(commit: true);
    }

    private async Task ApplyHistoryLimitAsync(ExecutionHistoryStore store, int limit)
    {
        try
        {
            await store.SetLimitAsync(limit).ConfigureAwait(false);
            if (store.LastError == null) return;
        }
        catch (Exception error) { ExceptionDiagnostics.Record("Native.HistoryLimit", error); }

        actions.Host.TryPost(() =>
        {
            if (!_disposed && actions.Config.ExecutionHistoryLimitMb == limit && actions.OwnerWindow.IsVisible)
                actions.ShowNotice(L10n.T("History.ReadError"));
        });
    }

    public void OnCaptureLost() => _scroll.EndDrag();

    public void RefreshData() => actions.Invalidate();

    public void OnFilesDropped(string[] paths, string? targetId)
    {
        if (targetId != "exp.cfg.import" || paths.Length == 0 || _configBusy) return;
        string? jsonPath = paths.FirstOrDefault(p =>
            !string.IsNullOrWhiteSpace(p) &&
            (p.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                p.EndsWith("." + ConfigurationTransfer.Extension, StringComparison.OrdinalIgnoreCase)) &&
            File.Exists(p));
        if (jsonPath != null) ImportConfigFromPath(jsonPath);
    }

#if SONICROUTE_HOLIDAYS
    private readonly record struct HolidayPillLayout(string Key, string Label, HolidayId Id, UiColor DotColor, UiRect RelRect);
#endif

    private readonly record struct PageLayout(
        float PageHintH,
        float EndpointLoopbackRowH,
        float PollRowH,
        float HistoryRowH,
        float LimitHintH,
        bool HistBtnsWrap,
        float HistSubPanelH,
        float RuntimeCardH,
#if SONICROUTE_HOLIDAYS
        bool HolTogglesTwoCol,
        float HolToggle1H,
        float HolToggle2H,
        float HolPillsH,
        List<HolidayPillLayout> HolPills,
        float HolidayCardH,
#endif
        bool CfgTwoCol,
        float CfgLeftW,
        float CfgRightW,
        float CfgTransferH,
        float CfgClearH,
        float ConfigCardH,
        float TotalH);

#if SONICROUTE_HOLIDAYS
    private static float MeasureToggleTextHeight(float textW, string hint)
    {
        float hintH = UiPrimitives.MeasureWrappedTextHeight(hint, 11.5f, MathF.Max(60f, textW));
        return 20f + 3f + MathF.Max(16f, hintH);
    }

    private static (List<HolidayPillLayout> Pills, float Height) LayoutHolidayPills(float maxWidth, UiThemePalette t)
    {
        var items = new List<HolidayPillLayout>(HolidayCatalog.All.Length + 1);
        float cx = 0f, cy = 0f;

        void AddPill(string key, string label, HolidayId id, UiColor dot)
        {
            float textW = MathF.Ceiling(D2dSharedContext.Instance.MeasureText(label, UiMetrics.FontFamily, 12f, 500, maxWidth, PillHeight, false).Width);
            float w = MathF.Min(maxWidth, MathF.Max(62f, textW + 30f));
            if (cx > 0f && cx + w > maxWidth)
            {
                cx = 0f;
                cy += PillHeight + PillGapY;
            }
            items.Add(new HolidayPillLayout(key, label, id, dot, new UiRect(cx, cy, w, PillHeight)));
            cx += w + PillGapX;
        }

        AddPill("auto", L10n.T("Hol.Auto"), HolidayId.None, t.Accent);
        foreach (var h in HolidayCatalog.All)
            AddPill(h.Key, L10n.T(h.NameKey), h.Id, t.IsDark ? h.DarkAccent : h.LightAccent);

        return (items, cy + PillHeight);
    }
#endif

    private PageLayout MeasurePage(float width, UiThemePalette t, AppConfig cfg)
    {
        float innerW = MathF.Max(120f, width - CardPadX * 2f);
        float pageHintH = UiPrimitives.MeasureWrappedTextHeight(L10n.T("Exp.PageHint"), 11.5f, width);

        // Card 1: Runtime & Diagnostics (grouped 3-row card)
        bool histActive = cfg.ExperimentalMode && cfg.ExecutionHistoryEnabled;
        float endpointLoopbackRowH = UiPrimitives.MeasureSettingsSwitchHeight(L10n.T("St.EndpointLoopback"), L10n.T("St.EndpointLoopbackHint"), innerW);
        float pollRowH = UiPrimitives.MeasureSettingsSwitchHeight(L10n.T("Exp.BackgroundPolling"), L10n.T("Exp.BackgroundPollingHint"), innerW);
        float historyRowH = UiPrimitives.MeasureSettingsSwitchHeight(L10n.T("History.Title"), L10n.T("History.Hint"), innerW);
        float limitHintH = 0f;
        bool histWrap = false;
        float histSubPanelH = 0f;
        if (histActive)
        {
            float subInnerW = MathF.Max(100f, innerW - 24f);
            limitHintH = UiPrimitives.MeasureWrappedTextHeight(L10n.T("History.LimitHint"), 11.5f, subInnerW);
            float viewW = UiPrimitives.MeasureSecondaryButtonWidth(L10n.T("History.View"), 12.5f, hasIcon: true, minWidth: 90f);
            float clrW = UiPrimitives.MeasureSecondaryButtonWidth(L10n.T("History.Clear"), 12.5f, hasIcon: true, minWidth: 90f);
            histWrap = viewW + 8f + clrW > subInnerW;
            float btnsH = histWrap ? 32f * 2f + 8f : 32f;
            histSubPanelH = 12f + 30f + 6f + limitHintH + 12f + btnsH + 12f;
        }
        float runtimeCardH = CardPadY * 2f + 24f + 10f + 1f + 10f
            + endpointLoopbackRowH + 12f + 1f + 12f
            + pollRowH + 12f + 1f + 12f
            + historyRowH + (histActive ? 10f + histSubPanelH : 0f);

#if SONICROUTE_HOLIDAYS
        // Card 2: Holiday Easter Eggs Switcher
        bool holTwoCol = innerW >= 540f;
        float holColW = holTwoCol ? (innerW - 20f) * 0.5f : innerW;
        float holT1H = MeasureToggleTextHeight(holColW - 46f, L10n.T("Th.HolidayEnableHint"));
        float holT2H = MeasureToggleTextHeight(holColW - 46f, L10n.T("Th.HolidayAutoAccentHint"));
        float holTogglesH = holTwoCol ? MathF.Max(holT1H, holT2H) : holT1H + 10f + holT2H;
        var (pills, pillsH) = LayoutHolidayPills(innerW, t);
        float holidayCardH = CardPadY * 2f + 28f + 10f + 1f + 12f + holTogglesH + 12f + 1f + 12f + 18f + 8f + pillsH;
#endif

        // Card 3: Configuration Management (balanced 2-column or clean stacked)
        string transferHint = L10n.T("Exp.PortableConfigHint");
        string clearHint = L10n.T("Exp.ClearConfigHint");
        float expBtnW = UiPrimitives.MeasureSecondaryButtonWidth(L10n.T("Exp.ExportConfig"), 12.5f, hasIcon: false, minWidth: 88f);
        float impBtnW = UiPrimitives.MeasureSecondaryButtonWidth(L10n.T("Exp.ImportConfig"), 12.5f, hasIcon: false, minWidth: 88f);
        float rstBtnW = UiPrimitives.MeasureSecondaryButtonWidth(L10n.T("Exp.ClearConfig"), 12.5f, hasIcon: true, minWidth: 96f);
        const float colGap = 20f;
        float cfgLeftW = MathF.Round((innerW - colGap * 2f - 1f) * 0.58f);
        float cfgRightW = MathF.Max(100f, innerW - cfgLeftW - colGap * 2f - 1f);
        bool cfgTwoCol = innerW >= 520f && expBtnW + 8f + impBtnW <= cfgLeftW && rstBtnW <= cfgRightW;

        float cfgTransferH = UiPrimitives.MeasureWrappedTextHeight(transferHint, 11.5f, cfgTwoCol ? cfgLeftW : innerW);
        float cfgClearH = UiPrimitives.MeasureWrappedTextHeight(clearHint, 11.5f, cfgTwoCol ? cfgRightW : innerW);
        float cfgBodyH = cfgTwoCol
            ? 20f + 6f + MathF.Max(cfgTransferH, cfgClearH) + 12f + 32f
            : (20f + 6f + cfgTransferH + 12f + 32f) + 14f + 1f + 14f + (20f + 6f + cfgClearH + 12f + 32f);
        float configCardH = CardPadY * 2f + 24f + 10f + 1f + 12f + cfgBodyH;

#if SONICROUTE_HOLIDAYS
        float totalH = 35f + pageHintH + 16f + runtimeCardH + CardGap + holidayCardH + CardGap + configCardH + 16f;
        return new PageLayout(pageHintH, endpointLoopbackRowH, pollRowH, historyRowH, limitHintH, histWrap, histSubPanelH, runtimeCardH,
            holTwoCol, holT1H, holT2H, pillsH, pills, holidayCardH,
            cfgTwoCol, cfgLeftW, cfgRightW, cfgTransferH, cfgClearH, configCardH, totalH);
#else
        float totalH = 35f + pageHintH + 16f + runtimeCardH + CardGap + configCardH + 16f;
        return new PageLayout(pageHintH, endpointLoopbackRowH, pollRowH, historyRowH, limitHintH, histWrap, histSubPanelH, runtimeCardH,
            cfgTwoCol, cfgLeftW, cfgRightW, cfgTransferH, cfgClearH, configCardH, totalH);
#endif
    }

    public void Render(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect contentRect)
    {
        _contentRect = contentRect;
        _clicks.Clear();

        var cfg = actions.Config;
        var viewport = contentRect;
        _scroll.ViewportHeight = viewport.Height;

        float w = MathF.Max(260f, viewport.Width - UiMetrics.ScrollBarWidth - 4f);
        var layout = MeasurePage(w, t, cfg);
        if (layout.TotalH <= viewport.Height)
        {
            w = MathF.Max(260f, viewport.Width);
            layout = MeasurePage(w, t, cfg);
        }

        _scroll.ContentHeight = layout.TotalH;
        _scroll.Clamp();

        void Register(string id, UiRect r, Action onClick, UiCursorKind cursor = UiCursorKind.Hand, string? tip = null)
        {
            _clicks[id] = onClick;
            if (r.Bottom > viewport.Y && r.Y < viewport.Bottom)
            {
                var clipped = UiHitMap.Intersect(r, viewport);
                if (!clipped.IsEmpty) hit.Add(id, clipped, cursor, tip);
            }
        }

        g.PushClip(viewport);
        hit.PushClip(viewport);

        float x = viewport.X;
        float y = viewport.Y - _scroll.Offset;

        // Page Header (matching Theme / Settings / Automation)
        g.DrawText(L10n.T("Nav.Experimental"), new UiRect(x, y, w, 30f), t.TextPrimary, 22f, 600);
        y += 35f;
        g.DrawText(L10n.T("Exp.PageHint"), new UiRect(x, y, w, layout.PageHintH + 2f), t.TextSecondary, 11.5f, 400,
            UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: false);
        y += layout.PageHintH + 16f;

        // ==================== Card 1: Runtime & Diagnostics ====================
        var card1 = new UiRect(x, y, w, layout.RuntimeCardH);
        if (card1.Bottom > viewport.Y && card1.Y < viewport.Bottom)
        {
            UiPrimitives.DrawCard(g, t, card1, UiMetrics.CardCornerRadius);
            RenderRuntimeCard(g, t, hit, card1.Deflate(CardPadX, CardPadY), layout, cfg, Register);
        }
        y += layout.RuntimeCardH + CardGap;

#if SONICROUTE_HOLIDAYS
        // ==================== Card 2: Holiday Easter Eggs Switcher ====================
        var card2 = new UiRect(x, y, w, layout.HolidayCardH);
        if (card2.Bottom > viewport.Y && card2.Y < viewport.Bottom)
        {
            UiPrimitives.DrawCard(g, t, card2, UiMetrics.CardCornerRadius);
            RenderHolidayCard(g, t, hit, card2.Deflate(CardPadX, CardPadY), layout, cfg, Register);
        }
        y += layout.HolidayCardH + CardGap;
#endif

        // ==================== Card 3: Configuration Management ====================
        var card3 = new UiRect(x, y, w, layout.ConfigCardH);
        if (card3.Bottom > viewport.Y && card3.Y < viewport.Bottom)
        {
            UiPrimitives.DrawCard(g, t, card3, UiMetrics.CardCornerRadius);
            RenderConfigCard(g, t, hit, card3.Deflate(CardPadX, CardPadY), layout, Register);
        }

        hit.PopClip();
        g.PopClip();
        _scroll.Draw(g, t, hit, "exp.scroll", viewport);
    }

    private void RenderRuntimeCard(
        D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect inner, PageLayout layout, AppConfig cfg,
        Action<string, UiRect, Action, UiCursorKind, string?> register)
    {
        float y = inner.Y;
        DrawSectionHeader(g, t, new UiRect(inner.X, y, inner.Width, 24f), UiIcon.Experiment, L10n.T("Exp.SectionRuntime"));
        y += 24f + 10f;
        g.DrawLine(inner.X, y, inner.Right, y, t.Rule(g), 1f, roundCaps: false);
        y += 11f;

        UiPrimitives.DrawSettingsSwitchWithHint(g, t, hit, "exp.endpointloopback", new UiRect(inner.X, y, inner.Width, layout.EndpointLoopbackRowH),
            UiIcon.Link, L10n.T("St.EndpointLoopback"), L10n.T("St.EndpointLoopbackHint"),
            cfg.ExperimentalEndpointLoopback, false, () =>
            {
                cfg.ExperimentalEndpointLoopback = !cfg.ExperimentalEndpointLoopback;
                actions.CommitSettings(notify: true);
            }, (id, r, click, cursor, tip) => register(id, r, click, cursor, tip));

        y += layout.EndpointLoopbackRowH + 12f;
        g.DrawLine(inner.X, y, inner.Right, y, t.Rule(g).WithAlphaFraction(0.75f), 1f, roundCaps: false);
        y += 13f;

        UiPrimitives.DrawSettingsSwitchWithHint(g, t, hit, "exp.polling", new UiRect(inner.X, y, inner.Width, layout.PollRowH),
            UiIcon.Clock, L10n.T("Exp.BackgroundPolling"), L10n.T("Exp.BackgroundPollingHint"),
            cfg.BackgroundPollingFallbackEnabled, false, () =>
            {
                cfg.BackgroundPollingFallbackEnabled = !cfg.BackgroundPollingFallbackEnabled;
                actions.CommitSettings(notify: true);
            }, (id, r, click, cursor, tip) => register(id, r, click, cursor, tip));

        y += layout.PollRowH + 12f;
        g.DrawLine(inner.X, y, inner.Right, y, t.Rule(g).WithAlphaFraction(0.75f), 1f, roundCaps: false);
        y += 13f;

        bool histActive = cfg.ExperimentalMode && cfg.ExecutionHistoryEnabled;
        UiPrimitives.DrawSettingsSwitchWithHint(g, t, hit, "exp.history", new UiRect(inner.X, y, inner.Width, layout.HistoryRowH),
            UiIcon.History, L10n.T("History.Title"), L10n.T("History.Hint"),
            cfg.ExecutionHistoryEnabled, false, () =>
            {
                bool previous = cfg.ExecutionHistoryEnabled;
                cfg.ExecutionHistoryEnabled = !previous;
                if (!ConfigService.TryCommit(cfg))
                {
                    cfg.ExecutionHistoryEnabled = previous;
                    actions.ShowNotice(L10n.T("Tray.SaveFailed"));
                    return;
                }
                if (!cfg.ExecutionHistoryEnabled) AutoRuleService.StopExecutionHistory();
                actions.NotifySettingsChanged();
            }, (id, r, click, cursor, tip) => register(id, r, click, cursor, tip));

        if (!histActive) return;

        y += layout.HistoryRowH + 10f;
        var subRect = new UiRect(inner.X, y, inner.Width, layout.HistSubPanelH);
        g.FillRoundedRect(subRect, 8f, t.Inset(g).WithAlphaFraction(0.65f));
        g.DrawRoundedRect(subRect, 8f, t.Edge(g).WithAlphaFraction(0.8f), 1f);

        float sx = subRect.X + 12f;
        float sy = subRect.Y + 12f;
        float subInnerW = subRect.Width - 24f;

        string limitLbl = L10n.T("History.Limit");
        float labelW = UiPrimitives.MeasureTextWidth(limitLbl, 12.5f) + 2f;
        g.DrawText(limitLbl, new UiRect(sx, sy, labelW, 30f), t.TextPrimary, 12.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        var limRect = new UiRect(sx + labelW + 10f, sy, 68f, 30f);
        UiPrimitives.DrawTextBox(g, t, hit, "exp.hist.limit", limRect,
            Math.Clamp(cfg.ExecutionHistoryLimitMb, 1, 64).ToString(CultureInfo.InvariantCulture),
            focused: actions.ActiveInlineEditTag == "exp.hist.limit");
        register("exp.hist.limit", limRect, () =>
        {
            actions.StartInlineEdit("exp.hist.limit", limRect,
                Math.Clamp(cfg.ExecutionHistoryLimitMb, 1, 64).ToString(CultureInfo.InvariantCulture), null, (txt, viaEnter) =>
                {
                    if (int.TryParse(txt.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v >= 1 && v <= 64)
                    {
                        int previous = cfg.ExecutionHistoryLimitMb;
                        if (previous == v) return;
                        cfg.ExecutionHistoryLimitMb = v;
                        if (!ConfigService.TryCommit(cfg))
                        {
                            cfg.ExecutionHistoryLimitMb = previous;
                            actions.ShowNotice(L10n.T("Tray.SaveFailed"));
                            return;
                        }
                        actions.NotifySettingsChanged();
                        if (AutoRuleService.GetHistoryStore() is { } store) _ = ApplyHistoryLimitAsync(store, v);
                    }
                    else actions.ShowNotice(L10n.T("History.InvalidLimit"));
                }, maxLength: 2);
        }, UiCursorKind.IBeam, null);

        sy = limRect.Bottom + 6f;
        g.DrawText(L10n.T("History.LimitHint"), new UiRect(sx, sy, subInnerW, layout.LimitHintH), t.TextSecondary, 11.5f, 400,
            UiTextAlign.Leading, UiVertAlign.Top, wrap: true);
        sy += layout.LimitHintH + 12f;

        float viewW = MathF.Min(subInnerW, UiPrimitives.MeasureSecondaryButtonWidth(L10n.T("History.View"), 12.5f, hasIcon: true, minWidth: 90f));
        float clrW = MathF.Min(subInnerW, UiPrimitives.MeasureSecondaryButtonWidth(L10n.T("History.Clear"), 12.5f, hasIcon: true, minWidth: 90f));
        var viewRect = new UiRect(sx, sy, viewW, 32f);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "exp.hist.view", viewRect, L10n.T("History.View"), fontSize: 12.5f, icon: UiIcon.History);
        register("exp.hist.view", viewRect, actions.OpenHistory, UiCursorKind.Hand, L10n.T("History.View"));

        var clrRect = layout.HistBtnsWrap
            ? new UiRect(sx, viewRect.Bottom + 8f, clrW, 32f)
            : new UiRect(viewRect.Right + 8f, viewRect.Y, clrW, 32f);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "exp.hist.clear", clrRect, L10n.T("History.Clear"),
            enabled: !_clearingHistory, fontSize: 12.5f, icon: UiIcon.Delete);
        if (!_clearingHistory)
        {
            register("exp.hist.clear", clrRect, () =>
            {
                var store = AutoRuleService.GetHistoryStore();
                if (store == null || _clearingHistory) return;
                _clearingHistory = true;
                actions.Invalidate();
                _ = Task.Run(async () =>
                {
                    bool ok = await store.ClearAsync().ConfigureAwait(false);
                    actions.Host.TryPost(() =>
                    {
                        _clearingHistory = false;
                        if (_disposed) return;
                        actions.Invalidate();
                        actions.ShowNotice(L10n.T(ok ? "History.Cleared" : "History.ReadError"));
                        if (ok) actions.RefreshHistoryIfOpen();
                    });
                });
            }, UiCursorKind.Hand, L10n.T("History.Clear"));
        }
    }

#if SONICROUTE_HOLIDAYS
    private void RenderHolidayCard(
        D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect inner, PageLayout layout, AppConfig cfg,
        Action<string, UiRect, Action, UiCursorKind, string?> register)
    {
        HolidayId activeId = HolidayCalendar.Resolve(cfg);
        HolidayId todayId = HolidayCalendar.ResolveToday();
        bool previewing = HolidayCalendar.IsPreviewActive(cfg);
        HolidaySpec spec = HolidayCatalog.Get(activeId);
        UiColor badgeInk = activeId != HolidayId.None ? (t.IsDark ? spec.DarkAccent : spec.LightAccent) : t.Accent;

        float y = inner.Y;
        var iconBox = new UiRect(inner.X, y + 6f, 16f, 16f);
        if (activeId != HolidayId.None)
            g.DrawPath("hol.badge." + spec.Key, spec.BadgePath, iconBox, badgeInk, strokeWidth: 1.85f);
        else
            g.DrawIcon(UiIcon.Palette, iconBox, t.Accent, 1.85f);

        // Right-aligned live status badge (clean header, no click-burst trigger button)
        string statusText = !cfg.HolidayEasterEggsEnabled ? L10n.T("Th.HolidayStatusOff")
            : previewing ? string.Format(L10n.T("Th.HolidayStatusPreview"), L10n.T(spec.NameKey))
            : todayId != HolidayId.None ? string.Format(L10n.T("Th.HolidayStatusToday"), L10n.T(spec.NameKey))
            : L10n.T("Th.HolidayStatusAuto");
        float statusW = MathF.Min(inner.Width * 0.55f, UiPrimitives.MeasureTextWidth(statusText, 11f, 600) + 16f);
        float titleRight = inner.Right;
        if (statusW >= 46f)
        {
            var statusRect = new UiRect(inner.Right - statusW, y + 3f, statusW, 22f);
            UiColor statusBg = activeId != HolidayId.None ? badgeInk.WithAlpha(t.IsDark ? (byte)40 : (byte)30) : t.Inset(g);
            UiColor statusFg = activeId != HolidayId.None ? badgeInk : t.TextSecondary;
            UiPrimitives.DrawBadge(g, t, statusRect, statusText, statusBg, statusFg, fontSize: 11f);
            titleRight = statusRect.X - 8f;
        }

        g.DrawText(L10n.T("Th.HolidayTitle"), new UiRect(iconBox.Right + 8f, y, MathF.Max(40f, titleRight - (iconBox.Right + 8f)), 28f),
            t.TextPrimary, 13.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        y += 28f + 10f;
        g.DrawLine(inner.X, y, inner.Right, y, t.Rule(g), 1f, roundCaps: false);
        y += 13f;

        // Compact Toggle Rows (2 columns on wide window, stacked on narrow)
        if (layout.HolTogglesTwoCol)
        {
            float colW = (inner.Width - 20f) * 0.5f;
            float rowH = MathF.Max(layout.HolToggle1H, layout.HolToggle2H);
            DrawCompactToggle(g, t, hit, "exp.holiday.enable", new UiRect(inner.X, y, colW, rowH),
                L10n.T("Th.HolidayEnable"), L10n.T("Th.HolidayEnableHint"), cfg.HolidayEasterEggsEnabled, true, () =>
                {
                    cfg.HolidayEasterEggsEnabled = !cfg.HolidayEasterEggsEnabled;
                    if (actions.CommitSettings()) actions.NotifyThemeChanged();
                }, register);

            g.DrawLine(inner.X + colW + 10f, y + 2f, inner.X + colW + 10f, y + rowH - 2f, t.Rule(g).WithAlphaFraction(0.75f), 1f, roundCaps: false);

            DrawCompactToggle(g, t, hit, "exp.holiday.accent", new UiRect(inner.X + colW + 20f, y, colW, rowH),
                L10n.T("Th.HolidayAutoAccent"), L10n.T("Th.HolidayAutoAccentHint"), cfg.HolidayAutoAccent, cfg.HolidayEasterEggsEnabled, () =>
                {
                    if (!cfg.HolidayEasterEggsEnabled) return;
                    cfg.HolidayAutoAccent = !cfg.HolidayAutoAccent;
                    if (actions.CommitSettings()) actions.NotifyThemeChanged();
                }, register);
            y += rowH;
        }
        else
        {
            DrawCompactToggle(g, t, hit, "exp.holiday.enable", new UiRect(inner.X, y, inner.Width, layout.HolToggle1H),
                L10n.T("Th.HolidayEnable"), L10n.T("Th.HolidayEnableHint"), cfg.HolidayEasterEggsEnabled, true, () =>
                {
                    cfg.HolidayEasterEggsEnabled = !cfg.HolidayEasterEggsEnabled;
                    if (actions.CommitSettings()) actions.NotifyThemeChanged();
                }, register);
            y += layout.HolToggle1H + 10f;
            DrawCompactToggle(g, t, hit, "exp.holiday.accent", new UiRect(inner.X, y, inner.Width, layout.HolToggle2H),
                L10n.T("Th.HolidayAutoAccent"), L10n.T("Th.HolidayAutoAccentHint"), cfg.HolidayAutoAccent, cfg.HolidayEasterEggsEnabled, () =>
                {
                    if (!cfg.HolidayEasterEggsEnabled) return;
                    cfg.HolidayAutoAccent = !cfg.HolidayAutoAccent;
                    if (actions.CommitSettings()) actions.NotifyThemeChanged();
                }, register);
            y += layout.HolToggle2H;
        }

        y += 12f;
        g.DrawLine(inner.X, y, inner.Right, y, t.Rule(g).WithAlphaFraction(0.75f), 1f, roundCaps: false);
        y += 13f;

        // One-Click Holiday Pill Grid
        g.DrawText(L10n.T("Th.HolidayPreview"), new UiRect(inner.X, y, inner.Width, 18f),
            cfg.HolidayEasterEggsEnabled ? t.TextSecondary : t.TextSecondary.WithAlphaFraction(0.55f),
            12f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        y += 18f + 8f;

        string currentKey = previewing ? spec.Key : "auto";
        bool pillsEnabled = cfg.HolidayEasterEggsEnabled;
        foreach (var pill in layout.HolPills)
        {
            var r = pill.RelRect.Offset(inner.X, y);
            string pid = "exp.hol.pick." + pill.Key;
            bool selected = string.Equals(currentKey, pill.Key, StringComparison.OrdinalIgnoreCase);
            bool hot = pillsEnabled && hit.IsHover(pid);

            UiColor fill = !pillsEnabled ? t.Field(g).WithAlphaFraction(0.45f)
                : selected ? pill.DotColor.WithAlpha(t.IsDark ? (byte)48 : (byte)32)
                : hot ? t.NavHover : t.Field(g);
            UiColor border = !pillsEnabled ? t.Edge(g).WithAlphaFraction(0.5f)
                : selected ? pill.DotColor
                : hot ? pill.DotColor.WithAlpha(165) : t.Edge(g);
            UiColor ink = !pillsEnabled ? t.TextSecondary.WithAlphaFraction(0.5f)
                : selected ? pill.DotColor : t.TextPrimary;

            g.FillRoundedRect(r, PillHeight * 0.5f, fill);
            g.DrawRoundedRect(r, PillHeight * 0.5f, border, selected ? 1.3f : 1f);
            g.FillEllipse(r.X + 11f, r.CenterY, 3.6f, 3.6f, pillsEnabled ? pill.DotColor : pill.DotColor.WithAlphaFraction(0.4f));
            g.DrawText(pill.Label, new UiRect(r.X + 19f, r.Y, MathF.Max(10f, r.Width - 26f), r.Height),
                ink, 12f, selected ? 600 : 400, UiTextAlign.Leading, UiVertAlign.Center);

            hit.DescribeControl(pid, r, pill.Label, UiAccessibleRole.RadioButton, selected, pillsEnabled);
            if (pillsEnabled)
            {
                string keyCapture = pill.Key;
                register(pid, r, () =>
                {
                    string? next = keyCapture == "auto" ? null : keyCapture;
                    if (string.Equals(cfg.HolidayPreviewId, next, StringComparison.OrdinalIgnoreCase)) return;
                    cfg.HolidayPreviewId = next;
                    if (!actions.CommitSettings()) return;
                    actions.NotifyThemeChanged();
                }, UiCursorKind.Hand, pill.Label);
            }
        }
    }
#endif

    private void RenderConfigCard(
        D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect inner, PageLayout layout,
        Action<string, UiRect, Action, UiCursorKind, string?> register)
    {
        float y = inner.Y;
        DrawSectionHeader(g, t, new UiRect(inner.X, y, inner.Width, 24f), UiIcon.File, L10n.T("Exp.ConfigFiles"));
        y += 24f + 10f;
        g.DrawLine(inner.X, y, inner.Right, y, t.Rule(g), 1f, roundCaps: false);
        y += 13f;

        string transferHint = L10n.T("Exp.PortableConfigHint");
        string clearHint = L10n.T("Exp.ClearConfigHint");
        float BtnW(string key, bool hasIcon) => UiPrimitives.MeasureSecondaryButtonWidth(L10n.T(key), 12.5f, hasIcon: hasIcon, minWidth: hasIcon ? 96f : 88f);

        UiRect expBtn, impBtn, rstBtn;
        if (layout.CfgTwoCol)
        {
            const float colGap = 20f;
            float leftW = layout.CfgLeftW;
            float rightW = layout.CfgRightW;
            float divX = inner.X + leftW + colGap;
            float rightX = divX + colGap + 1f;
            float hintH = MathF.Max(layout.CfgTransferH, layout.CfgClearH);

            g.DrawText(L10n.T("Exp.BackupSubhead"), new UiRect(inner.X, y, leftW, 20f), t.TextPrimary, 12.5f, 600);
            g.DrawText(L10n.T("Exp.ResetSubhead"), new UiRect(rightX, y, rightW, 20f), t.Fail, 12.5f, 600);

            float hy = y + 26f;
            g.DrawText(transferHint, new UiRect(inner.X, hy, leftW, layout.CfgTransferH), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true);
            g.DrawText(clearHint, new UiRect(rightX, hy, rightW, layout.CfgClearH), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true);

            float btnY = hy + hintH + 12f;
            float expW = MathF.Min(BtnW("Exp.ExportConfig", false), (leftW - 8f) * 0.5f);
            float impW = MathF.Min(BtnW("Exp.ImportConfig", false), (leftW - 8f) * 0.5f);
            expBtn = new UiRect(inner.X, btnY, expW, 32f);
            impBtn = new UiRect(expBtn.Right + 8f, btnY, impW, 32f);
            rstBtn = new UiRect(rightX, btnY, MathF.Min(BtnW("Exp.ClearConfig", true), rightW), 32f);

            g.DrawLine(divX, y + 2f, divX, btnY + 32f, t.Rule(g).WithAlphaFraction(0.75f), 1f, roundCaps: false);
        }
        else
        {
            g.DrawText(L10n.T("Exp.BackupSubhead"), new UiRect(inner.X, y, inner.Width, 20f), t.TextPrimary, 12.5f, 600);
            float hy = y + 26f;
            g.DrawText(transferHint, new UiRect(inner.X, hy, inner.Width, layout.CfgTransferH), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true);
            float expW = MathF.Min(BtnW("Exp.ExportConfig", false), (inner.Width - 8f) * 0.5f);
            float impW = MathF.Min(BtnW("Exp.ImportConfig", false), (inner.Width - 8f) * 0.5f);
            expBtn = new UiRect(inner.X, hy + layout.CfgTransferH + 12f, expW, 32f);
            impBtn = new UiRect(expBtn.Right + 8f, expBtn.Y, impW, 32f);

            float divY = expBtn.Bottom + 14f;
            g.DrawLine(inner.X, divY, inner.Right, divY, t.Rule(g).WithAlphaFraction(0.75f), 1f, roundCaps: false);
            float ry = divY + 15f;
            g.DrawText(L10n.T("Exp.ResetSubhead"), new UiRect(inner.X, ry, inner.Width, 20f), t.Fail, 12.5f, 600);
            g.DrawText(clearHint, new UiRect(inner.X, ry + 26f, inner.Width, layout.CfgClearH), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true);
            rstBtn = new UiRect(inner.X, ry + 26f + layout.CfgClearH + 12f, MathF.Min(BtnW("Exp.ClearConfig", true), inner.Width), 32f);
        }

        UiPrimitives.DrawSecondaryButton(g, t, hit, "exp.cfg.export", expBtn, L10n.T("Exp.ExportConfig"), enabled: !_configBusy, fontSize: 12.5f);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "exp.cfg.import", impBtn, L10n.T("Exp.ImportConfig"), enabled: !_configBusy, fontSize: 12.5f);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "exp.cfg.clear", rstBtn, L10n.T("Exp.ClearConfig"), enabled: !_configBusy, fontSize: 12.5f, icon: UiIcon.Reset, danger: true);
        if (!_configBusy)
        {
            register("exp.cfg.export", expBtn, ExportConfig, UiCursorKind.Hand, L10n.T("Exp.ExportConfig"));
            register("exp.cfg.import", impBtn, ImportConfig, UiCursorKind.Hand, L10n.T("Exp.ImportConfig"));
            register("exp.cfg.clear", rstBtn, ResetConfig, UiCursorKind.Hand, L10n.T("Exp.ClearConfigHint"));
        }
    }

    private static void DrawSectionHeader(D2dTarget g, UiThemePalette t, UiRect rect, UiIcon icon, string title)
    {
        var iconBox = new UiRect(rect.X, rect.CenterY - 8f, 16f, 16f);
        g.DrawIcon(icon, iconBox, t.Accent, 1.8f);
        g.DrawText(title, new UiRect(iconBox.Right + 8f, rect.Y, MathF.Max(20f, rect.Width - 24f), rect.Height),
            t.TextPrimary, 13.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);
    }

#if SONICROUTE_HOLIDAYS
    private static void DrawCompactToggle(
        D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiRect rect,
        string label, string hint, bool isChecked, bool enabled, Action onToggle,
        Action<string, UiRect, Action, UiCursorKind, string?> register)
    {
        if (enabled) register(id, rect, onToggle, UiCursorKind.Hand, null);
        hit.DescribeControl(id, rect, label, UiAccessibleRole.CheckBox, isChecked, enabled);
        float textW = MathF.Max(60f, rect.Width - 46f);
        UiColor titleInk = enabled ? t.TextPrimary : t.TextSecondary.WithAlphaFraction(0.6f);
        UiColor hintInk = enabled ? t.TextSecondary : t.TextSecondary.WithAlphaFraction(0.5f);
        g.DrawText(label, new UiRect(rect.X, rect.Y, textW, 20f), titleInk, 12.5f, 500, UiTextAlign.Leading, UiVertAlign.Center);
        g.DrawText(hint, new UiRect(rect.X, rect.Y + 23f, textW, MathF.Max(16f, rect.Height - 23f)), hintInk, 11.5f, 400,
            UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: false);
        UiPrimitives.DrawSwitch(g, t, hit, id, new UiRect(rect.Right - 36f, rect.CenterY - 12f, 34f, 24f), isChecked, enabled: enabled);
    }
#endif

    private async void ExportConfig()
    {
        if (_configBusy) return;
        string? path = NativeDialogs.Save(actions.OwnerWindow.Handle, ConfigurationTransfer.Filter,
            ConfigurationTransfer.Extension, L10n.T("Exp.ExportConfig"));
        if (path == null) return;
        actions.CloseInlineEdit(commit: true);
        SetConfigBusy(true);
        string result = "Exp.ExportDone";
        bool include = Directory.Exists(Path.Combine(ApplicationHost.PluginPath, "packages")) &&
            NativeDialogs.Confirm(actions.OwnerWindow.Handle, L10n.T("Plugin.Title"), L10n.T("Plugin.Export"));
        try { await actions.Host.ExportConfigurationAsync(path, include).ConfigureAwait(false); }
        catch (Exception error)
        {
            ExceptionDiagnostics.Record("Config.Transfer.Export", error);
            result = "Exp.ExportFailed";
        }
        actions.Host.PostContinuation(() => FinishConfigOperation(result));
    }

    private void ImportConfig()
    {
        if (_configBusy) return;
        string? path = NativeDialogs.Open(actions.OwnerWindow.Handle, ConfigurationTransfer.Filter, L10n.T("Exp.ImportConfig"));
        if (path != null) ImportConfigFromPath(path);
    }

    private async void ImportConfigFromPath(string path)
    {
        if (_configBusy) return;
        actions.CloseInlineEdit(commit: true);
        SetConfigBusy(true);
        try
        {
            var preview = await Task.Run(() =>
            {
                var prepared = ConfigurationTransfer.Read(path);
                var devices = ProductAudio.Devices(Flow.Render).Concat(ProductAudio.Devices(Flow.Capture))
                    .Select(device => device.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var config = prepared.Settings;
                var assignments = config.DeviceNames.Keys.Concat(config.HiddenOutputDevices).Concat(config.HiddenInputDevices)
                    .Concat(prepared.Playback?.Values.SelectMany(selection => selection.Outputs) ?? [])
                    .Concat(config.CaptureForwardGains?.Values.SelectMany(gains => gains.Keys) ?? [])
                    .Concat(prepared.Rules?.SelectMany(rule => rule.CloneSteps())
                        .Where(step => step.Action != SonicRoute.Core.Models.AutoRuleAction.Plugin).Select(step => step.TargetDeviceId) ?? []);
                int missing = assignments.Where(id => !string.IsNullOrWhiteSpace(id) && !AudioService.IsSystemDefault(id) && !PluginHost.IsSink(id))
                    .Select(AudioPolicyConfig.UnpackDeviceId).Distinct(StringComparer.OrdinalIgnoreCase).Count(id => !devices.Contains(id));
                return (Prepared: prepared, MissingDevices: missing);
            }).ConfigureAwait(false);
            actions.Host.PostContinuation(() => ConfirmImport(preview.Prepared, preview.MissingDevices));
        }
        catch (Exception error)
        {
            ExceptionDiagnostics.Record("Config.Transfer.Read", error);
            string result = error is ConfigurationFormatException ? "Exp.ImportIncompatible" : "Exp.ImportInvalid";
            actions.Host.PostContinuation(() => FinishConfigOperation(result));
        }
    }

    private async void ConfirmImport(ConfigurationTransfer.Prepared prepared, int missingDevices)
    {
        if (_disposed) return;
        string title = L10n.T("Exp.ImportConfig");
        string message = string.Format(L10n.T("Exp.ImportConfirm"), prepared.Rules?.Count ?? 0, missingDevices);
        if (prepared.HasUnsupportedSection) message += "\n\n" + L10n.T("Exp.ImportEdition");
        if (!NativeDialogs.ConfirmImport(actions.OwnerWindow.Handle, title, message))
        {
            SetConfigBusy(false);
            return;
        }

        if (prepared.Plugins != null && !NativeDialogs.Confirm(actions.OwnerWindow.Handle, L10n.T("Plugin.Title"), L10n.T("Plugin.Restore")))
            prepared = prepared with { Plugins = null };
        bool allowScripts = prepared.ScriptRules > 0 && NativeDialogs.Confirm(actions.OwnerWindow.Handle, title,
            string.Format(L10n.T("Exp.ImportScripts"), prepared.ScriptRules));
        string? error = await actions.Host.RestoreConfigurationAsync(prepared, allowScripts).ConfigureAwait(false);
        if (error != null) actions.Host.PostContinuation(() => FinishConfigOperation(error));
    }

    private void SetConfigBusy(bool value)
    {
        _configBusy = value;
        if (!_disposed) actions.Invalidate();
    }

    private void FinishConfigOperation(string result)
    {
        SetConfigBusy(false);
        if (!_disposed) actions.ShowNotice(L10n.T(result));
    }

    private async void ResetConfig()
    {
        if (_configBusy ||
            !NativeDialogs.Confirm(actions.OwnerWindow.Handle, L10n.T("Exp.ClearConfig"), L10n.T("Exp.ClearConfigHint")))
            return;
        actions.CloseInlineEdit(commit: true);
        SetConfigBusy(true);
        string? error = await actions.Host.ResetConfigurationAsync().ConfigureAwait(false);
        if (error != null) actions.Host.PostContinuation(() => FinishConfigOperation(error));
    }

    public bool OnPointerMove(float x, float y, bool leftDown) => leftDown && _scroll.DragMove(y);

    public bool OnPointerDown(UiPointerEventArgs e, string? targetId)
    {
        if (e.Button != UiMouseButton.Left) return false;
        return targetId == "exp.scroll" && _scroll.BeginDrag(e.Y);
    }

    public bool OnPointerUp(UiPointerEventArgs e, string? clickId)
    {
        if (e.Button != UiMouseButton.Left) return false;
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
        if (horizontal || !_contentRect.Contains(x, y)) return false;
        _scroll.OnWheel(delta);
        return true;
    }

    public bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt) => false;

    public void Dispose() => _disposed = true;
}
