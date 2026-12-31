using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;
using SonicRoute.StoreInterop;
using SonicRoute.Updates;
#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
#endif

namespace SonicRoute.Native.Product.Views;

internal sealed class SettingsPageView(IViewHostActions actions) : IViewPage, IViewAnimationPatch
{
    private readonly UiScrollState _scroll = new();
    private readonly ReleaseNotesView _releaseNotes = new();
    private readonly AliasEditor _aliasEditor = new(actions);
    private readonly UiSegmentedSwitchMotion _switches = new();
    private readonly Dictionary<string, Action> _clicks = new(StringComparer.Ordinal);

    private Endpoint[] _outputs = [];
    private Endpoint[] _inputs = [];
#if SONICROUTE_PHONE
    private AudioDeviceInfo[] _phoneOutputs = [];
    private readonly List<AudioDeviceInfo> _airPlaySenders = [];
#endif
    private AudioAppInfo[] _apps = [];
    private bool _loadingDevices;
    private bool _devicesLoaded;
    private bool _devicesExpanded;
    private bool _devicesShowInput;
    private bool _langMoreExpanded;
    private (string Code, string NativeName)[]? _languageChoices;
    private (string Code, string NativeName)[] _customLanguages = [];
    private readonly Dictionary<string, string> _languageEdits = new(StringComparer.OrdinalIgnoreCase);
    private bool _autoStartBusy;
    private bool _languageFilesBusy;
    private int _autoStartSyncVersion;
    private bool _scrollToUpdates;
    private UiRect _contentRect;
    private int _authorClicks;
    private string _updateNotes = "";
    private bool _subscribedUpdates;
    private bool _disposed;

    internal void ScrollToUpdates()
    {
        _scrollToUpdates = true;
        actions.Invalidate();
    }

    public void OnActivated()
    {
        _devicesExpanded = !actions.Config.CollapseDeviceSections;
        if (!_subscribedUpdates)
        {
            actions.Host.Updates.Changed += OnUpdatesChanged;
            _subscribedUpdates = true;
        }
        if (string.IsNullOrEmpty(_updateNotes) && actions.Host.Updates.Release is { Notes.Length: > 0 } rel)
            _updateNotes = rel.Notes;
        if (actions.Host.EnvironmentInfo.IsPackaged)
            _ = SyncStoreAutoStartAsync(++_autoStartSyncVersion);
        RefreshData();
    }

    public void OnDeactivated()
    {
        OnCaptureLost();
        OnFocusLost();
        _switches.Clear();
        if (_subscribedUpdates)
        {
            actions.Host.Updates.Changed -= OnUpdatesChanged;
            _subscribedUpdates = false;
        }
        actions.CloseInlineEdit(commit: true);
    }

    public bool NeedsAnimationPatch => _switches.Running;
    public void FinishAnimationPatches() => _switches.Finish();
    public int AdvanceAnimationPatches(long now, Span<UiRect> patches) => _switches.Advance(now) ? -1 : 0;
    public void RenderAnimationPatch(D2dTarget g, UiThemePalette theme, UiRect patch) { }

    public void OnCaptureLost()
    {
        _scroll.EndDrag();
        _releaseNotes.EndDrag();
    }

    public void OnFocusLost() => _releaseNotes.ClearSelection();

    internal void ReleaseIdleResources() => _releaseNotes.ReleaseLayout();

    public void OnFilesDropped(string[] paths, string? targetId)
    {
        if (targetId == "st.lang.import") ImportLanguages(paths);
    }

    public void RefreshData()
    {
        if (_disposed) return;
#if SONICROUTE_PHONE
        var bridge = actions.Host.Audio.ExternalAudio;
        _phoneOutputs = bridge?.GetPhoneOutputs(includeCurrent: true)
            .Select(endpoint => new AudioDeviceInfo
            {
                Id = endpoint.PreferenceId, DisplayName = endpoint.Name, Flow = EDataFlow.eRender
            }).ToArray() ?? [];
        _airPlaySenders.Clear();
        if (bridge != null) _airPlaySenders.AddRange(bridge.AirPlaySenders());
#endif
        if (_loadingDevices) return;
        _loadingDevices = true;
        _ = Task.Run(() =>
        {
            Endpoint[] render = [];
            Endpoint[] capture = [];
            AudioAppInfo[] apps = [];
            try
            {
                render = ProductAudio.Devices(Flow.Render);
                capture = ProductAudio.Devices(Flow.Capture);
                apps = actions.Host.Audio.Apps().Where(app => !AudioService.IsInternalApplication(app.ProcessId, app.ProcessName)).ToArray();
            }
            catch { }

            actions.Host.TryPost(() =>
            {
                _loadingDevices = false;
                if (_disposed) return;
                _outputs = render;
                _inputs = capture;
                _apps = apps;
                _devicesLoaded = true;
                actions.Invalidate();
            });
        });
    }

    public void Render(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect contentRect)
    {
        _contentRect = contentRect;
        _clicks.Clear();
        _switches.BeginRender();

        var cfg = actions.Config;
        var viewport = contentRect;
        _scroll.ViewportHeight = viewport.Height;

        float padR = _scroll.MaxOffset > 0.5f ? UiMetrics.ScrollBarWidth : 0f;
        float x = viewport.X;
        float w = MathF.Max(240f, viewport.Width - padR);
        float renderedOffset = _scroll.Offset;
        float y = viewport.Y - renderedOffset;
        float startY = y;

        void RegisterClick(string id, UiRect r, Action onClick, UiCursorKind cursor = UiCursorKind.Hand, string? tooltip = null)
        {
            _clicks[id] = onClick;
            if (r.Bottom > viewport.Y && r.Y < viewport.Bottom)
            {
                var clipped = UiHitMap.Intersect(r, viewport);
                if (!clipped.IsEmpty) hit.Add(id, clipped, cursor, tooltip);
            }
        }

        g.PushClip(viewport);
        hit.PushClip(viewport);

        // Page Header
        g.DrawText(L10n.T("St.Settings"), new UiRect(x, y, w, 30f), t.TextPrimary, 22f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        y += 33f;
        string pageHint = L10n.T("Settings.PageHint");
        float pageHintH = MathF.Ceiling(D2dSharedContext.Instance.MeasureText(pageHint, UiMetrics.FontFamily, 11.5f, 400, w, 2048f, true).Height);
        g.DrawText(pageHint, new UiRect(x, y, w, pageHintH), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true);
        y += pageHintH + 14f;

        y = RenderUnifiedDevicesCard(g, t, hit, x, y, w, cfg, RegisterClick) + 12f;
        y = RenderControlsCard(g, t, hit, x, y, w, cfg, RegisterClick) + 12f;
        y = RenderStartupAndLanguageCard(g, t, hit, x, y, w, cfg, RegisterClick) + 12f;
        float updatesOffset = y - startY;
        y = RenderUpdatesAndAboutCard(g, t, hit, viewport, x, y, w, cfg, RegisterClick) + 14f;

        hit.PopClip();
        g.PopClip();

        _scroll.ContentHeight = MathF.Max(0f, y - startY);
        if (_scrollToUpdates)
        {
            _scrollToUpdates = false;
            _scroll.Offset = updatesOffset;
        }
        _scroll.Clamp();
        if (_scroll.Offset != renderedOffset || padR != (_scroll.MaxOffset > .5f ? UiMetrics.ScrollBarWidth : 0f))
            actions.Invalidate();
        _scroll.Draw(g, t, hit, "st.scroll", viewport);
    }

    private const float CardPadX = 16f;
    private const float CardPadY = 14f;
    private const float CtrlH = 28f;

    private static float MeasureTextW(string text, float size, int weight = 400) =>
        MathF.Ceiling(D2dSharedContext.Instance.MeasureText(text, UiMetrics.FontFamily, size, weight, 1200f, 40f, false).Width);

    private static float MeasureWrappedH(string text, float width, float size = 11.5f, int weight = 400) =>
        MathF.Ceiling(D2dSharedContext.Instance.MeasureText(text, UiMetrics.FontFamily, size, weight, MathF.Max(1f, width), 2048f, wrap: true).Height);

    private static string StripLeadingFlask(string text)
    {
        if (text.StartsWith("🧪", StringComparison.Ordinal))
            return text[2..].TrimStart();
        return text;
    }

    private void DrawCompactSwitchTile(
        D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiRect rect,
        UiIcon icon, string label, string? tooltip, bool isChecked, Action onClick,
        Action<string, UiRect, Action, UiCursorKind, string?> register, bool accentBorder = false)
    {
        float textX = rect.X + 31f;
        float textW = MathF.Max(16f, rect.Right - 46f - textX);
        string? tip = !string.IsNullOrWhiteSpace(tooltip) ? tooltip
            : MeasureTextW(label, 12f) > textW ? label : null;
        register(id, rect, onClick, UiCursorKind.Hand, tip);
        bool hot = hit.IsHover(id) || hit.IsActive(id);
        var bg = hot ? t.NavHover : t.Inset(g).WithAlphaFraction(0.55f);
        var border = hot ? t.Accent : accentBorder ? t.Accent.WithAlphaFraction(0.45f) : t.Edge(g);
        g.FillRoundedRect(rect, 8f, bg);
        g.DrawRoundedRect(rect, 8f, border, 1f);
        g.DrawIcon(icon, new UiRect(rect.X + 10f, rect.CenterY - 7.5f, 15f, 15f),
            isChecked ? t.Accent : t.TextSecondary, 1.7f);
        g.DrawText(label, new UiRect(textX, rect.Y, textW, rect.Height), t.TextPrimary, 12f, 400,
            UiTextAlign.Leading, UiVertAlign.Center);
        UiPrimitives.DrawSwitch(g, t, hit, id, new UiRect(rect.Right - 42f, rect.CenterY - 12f, 34f, 24f), isChecked, tooltip: tip);
    }

    // =========================================================================
    // Card 1: Unified Audio Devices (Visibility + Aliases in one table)
    // =========================================================================
    private float RenderUnifiedDevicesCard(
        D2dTarget g, UiThemePalette t, UiHitMap hit,
        float x, float y, float w, AppConfig cfg,
        Action<string, UiRect, Action, UiCursorKind, string?> register)
    {
        float innerW = w - 2f * CardPadX;
        var outDevices = BuildDeviceList(_outputs, Flow.Render, includeSystemDefault: true);
        int localOutCount = outDevices.Count;
#if SONICROUTE_PHONE
        outDevices.AddRange(_phoneOutputs);
#endif
        var inDevices = cfg.ExperimentalMic ? BuildDeviceList(_inputs, Flow.Capture, includeSystemDefault: true) : [];
        if (!cfg.ExperimentalMic) _devicesShowInput = false;

        int shownOut = outDevices.Count(d => cfg.IsDeviceShown(d.Flow, d.Id));
        int renamed = 0;
        for (int i = 0; i < localOutCount; i++)
            if (cfg.DeviceNames.TryGetValue(outDevices[i].Id, out var a) && !string.IsNullOrWhiteSpace(a)) renamed++;
        foreach (var d in inDevices)
            if (cfg.DeviceNames.TryGetValue(d.Id, out var a) && !string.IsNullOrWhiteSpace(a)) renamed++;

        string summary = string.Format(L10n.T("Settings.DevicesShownCount"), shownOut, outDevices.Count);
        if (renamed > 0)
            summary += " · " + string.Format(L10n.T("Settings.DevicesRenamedCount"), renamed);

        const float headerH = 30f, rowH = 42f, rowGap = 6f;
        bool showInputs = cfg.ExperimentalMic && _devicesShowInput;
        var activeList = showInputs ? inDevices : outDevices;
        int activeLocalCount = showInputs ? inDevices.Count : localOutCount;
        string keepHint = L10n.T("Settings.KeepHint");

        float bodyH = 0f;
        float hintH = 0f;
        if (_devicesExpanded)
        {
            bodyH += 14f; // divider + spacing
            bodyH += 28f + 8f; // toolbar row
            bodyH += Math.Max(1, activeList.Count) * (rowH + rowGap);
#if SONICROUTE_PHONE
            if (!showInputs && _airPlaySenders.Count != 0)
                bodyH += 8f + 22f + _airPlaySenders.Count * (36f + rowGap);
#endif
            hintH = MeasureWrappedH(keepHint, innerW, 11f);
            bodyH += 4f + hintH;
        }

        float vertPad = _devicesExpanded ? CardPadY : 11f;
        float cardH = vertPad * 2f + headerH + bodyH;
        var card = new UiRect(x, y, w, cardH);
        UiPrimitives.DrawCard(g, t, card, UiMetrics.CardCornerRadius);

        float cx = x + CardPadX;
        float cy = y + vertPad;

        // Clickable Header Row
        var headerRect = new UiRect(cx, cy, innerW, headerH);
        register("st.devices.toggle", headerRect, () => { _devicesExpanded = !_devicesExpanded; actions.Invalidate(); },
            UiCursorKind.Hand, L10n.T("Settings.KeepHint"));
        if (hit.IsHover("st.devices.toggle"))
            g.FillRoundedRect(headerRect.Deflate(-4f, -2f), 7f, t.NavHover);

        string title = L10n.T("Settings.DevicesTitle");
        string toggleLabel = L10n.T(_devicesExpanded ? "Phone.StreamCollapse" : "Settings.DevicesManage");
        float toggleW = MeasureTextW(toggleLabel, 12f, 500) + 18f;
        float titleW = MeasureTextW(title, 14f, 600);

        g.DrawIcon(UiIcon.Monitor, new UiRect(cx, cy + 7.5f, 15f, 15f), t.Accent, 1.7f);
        g.DrawText(title, new UiRect(cx + 22f, cy, MathF.Min(titleW, MathF.Max(1f, innerW - toggleW - 28f)), headerH),
            t.TextPrimary, 14f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        float pillX = cx + 22f + titleW + 10f;
        float maxPillW = cx + innerW - toggleW - 8f - pillX;
        if (maxPillW >= 72f)
        {
            float pillW = MathF.Min(maxPillW, MeasureTextW(summary, 11.5f, 400) + 18f);
            var pill = new UiRect(pillX, cy + 4f, pillW, 22f);
            g.FillRoundedRect(pill, 11f, t.Inset(g));
            g.DrawRoundedRect(pill, 11f, t.Edge(g), 1f);
            g.DrawText(summary, pill.Deflate(9f, 0f), t.TextSecondary, 11.5f, 400, UiTextAlign.Center, UiVertAlign.Center);
        }

        g.DrawText(toggleLabel, new UiRect(cx + innerW - toggleW, cy, toggleW - 14f, headerH),
            t.Accent, 12f, 500, UiTextAlign.Trailing, UiVertAlign.Center);
        g.DrawIcon(UiIcon.ChevronDown, new UiRect(cx + innerW - 11f, cy + 9.5f, 11f, 11f),
            t.Accent, 1.8f, _devicesExpanded ? 180f : 0f);

        if (!_devicesExpanded) return card.Bottom;

        cy += headerH + 7f;
        g.DrawLine(cx, cy, cx + innerW, cy, t.Rule(g), 1f, roundCaps: false);
        cy += 7f;

        // Toolbar: Output/Input Segmented Filter + Select All / Clear
        bool allVisible = activeList.Count > 0 && activeList.All(d => cfg.IsDeviceShown(d.Flow, d.Id));
        string selAllLabel = L10n.T(allVisible ? "St.ClearAll" : "St.SelectAll");
        float selAllW = MathF.Max(74f, MeasureTextW(selAllLabel, 11.5f, 500) + 22f);
        var selAllRect = new UiRect(cx + innerW - selAllW, cy + 1f, selAllW, 26f);

        if (cfg.ExperimentalMic)
        {
            ReadOnlySpan<UiTextSegment> flowTabs =
            [
                new("st.devices.tab.out", L10n.T("St.Output")),
                new("st.devices.tab.in", L10n.T("St.Input")),
            ];
            Span<float> fw = stackalloc float[2];
            float tabW = MathF.Min(MathF.Max(120f, innerW - selAllW - 10f), UiSegmentedSwitch.MeasureTextSegments(flowTabs, fw, 11.5f, 16f, 68f));
            UiSegmentedSwitch.DrawTextSegments(g, t, hit, new UiRect(cx, cy, tabW, CtrlH), flowTabs, fw, showInputs ? 1 : 0, true, 11.5f, _switches);
            _clicks["st.devices.tab.out"] = () => { _devicesShowInput = false; actions.Invalidate(); };
            _clicks["st.devices.tab.in"] = () => { _devicesShowInput = true; actions.Invalidate(); };
        }
        else
        {
            g.DrawText(L10n.T("St.Output"), new UiRect(cx, cy, MathF.Max(1f, innerW - selAllW - 10f), CtrlH),
                t.TextSecondary, 12f, 500, UiTextAlign.Leading, UiVertAlign.Center);
        }

        string selId = showInputs ? "st.keep.in.all" : "st.keep.out.all";
        UiPrimitives.DrawSecondaryButton(g, t, hit, selId, selAllRect, selAllLabel, fontSize: 11.5f, enabled: activeList.Count > 0);
        if (activeList.Count > 0)
        {
            register(selId, selAllRect, () =>
            {
                foreach (var d in activeList) cfg.SetDeviceShown(d.Flow, d.Id, !allVisible);
                actions.CommitSettings(notify: true);
            }, UiCursorKind.Hand, null);
        }
        cy += 36f;

        // Unified Device Rows (Checkbox + Name + Inline Alias TextBox)
        string prefix = showInputs ? "in" : "out";
        string aliasPlaceholder = L10n.T("Settings.AliasPlaceholder");
        if (activeList.Count == 0)
        {
            g.DrawText(_devicesLoaded ? L10n.T("Ov.NoDevice") : L10n.T("Tray.Loading"),
                new UiRect(cx, cy, innerW, rowH), t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            cy += rowH + rowGap;
        }
        else
        {
            float aliasW = Math.Clamp(innerW * 0.36f, 120f, 210f);
            for (int i = 0; i < activeList.Count; i++)
            {
                var dev = activeList[i];
                var rowRect = new UiRect(cx, cy, innerW, rowH);
                bool canAlias = i < activeLocalCount;
                bool isChecked = cfg.IsDeviceShown(dev.Flow, dev.Id);
                string chkId = $"st.devchk.{prefix}.{dev.Id}";

                g.FillRoundedRect(rowRect, 8f, t.Inset(g).WithAlphaFraction(0.55f));
                bool chkHot = hit.IsHover(chkId);
                g.DrawRoundedRect(rowRect, 8f, chkHot ? t.Accent : t.Edge(g), 1f);

                float leftAreaW = canAlias ? MathF.Max(80f, innerW - aliasW - 14f) : innerW;
                var chkHitRect = new UiRect(rowRect.X, rowRect.Y, leftAreaW, rowH);
                register(chkId, chkHitRect, () =>
                {
                    cfg.SetDeviceShown(dev.Flow, dev.Id, !cfg.IsDeviceShown(dev.Flow, dev.Id));
                    actions.CommitSettings(notify: true);
                }, UiCursorKind.Hand, null);

                // Checkbox
                var box = new UiRect(rowRect.X + 10f, rowRect.CenterY - 7.5f, 15f, 15f);
                if (isChecked)
                {
                    g.FillRoundedRect(box, 3.5f, t.Accent);
                    g.DrawLine(box.X + 3.2f, box.Y + 7.5f, box.X + 6.2f, box.Y + 10.6f, t.OnAccent, 1.6f);
                    g.DrawLine(box.X + 6.2f, box.Y + 10.6f, box.X + 11.6f, box.Y + 4.2f, t.OnAccent, 1.6f);
                }
                else
                {
                    g.FillRoundedRect(box, 3.5f, t.SurfaceBg);
                    g.DrawRoundedRect(box, 3.5f, chkHot ? t.Accent : t.Border, 1f);
                }

                // Icon + Name / Detail
                g.DrawIcon(DeviceIcon(dev), new UiRect(rowRect.X + 32f, rowRect.CenterY - 8f, 16f, 16f),
                    isChecked ? t.TextSecondary : t.TextSecondary.WithAlphaFraction(0.5f), 1.7f);
                (string devTitle, string detail) = SplitDeviceName(dev);
                string shownTitle = GetDeviceTitle(dev, devTitle);
                float txtX = rowRect.X + 54f;
                float txtW = MathF.Max(20f, leftAreaW - 58f);
                var titleColor = isChecked ? t.TextPrimary : t.TextSecondary;
                if (detail.Length > 0)
                {
                    g.DrawText(shownTitle, new UiRect(txtX, rowRect.Y + 5f, txtW, 17f), titleColor, 12f, 500, UiTextAlign.Leading, UiVertAlign.Center);
                    g.DrawText(detail, new UiRect(txtX, rowRect.Y + 22f, txtW, 14f), t.TextSecondary.WithAlphaFraction(0.8f), 10.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                }
                else
                {
                    g.DrawText(shownTitle, new UiRect(txtX, rowRect.Y, txtW, rowH), titleColor, 12f, 500, UiTextAlign.Leading, UiVertAlign.Center);
                }

                // Inline Alias TextBox (Windows endpoints only)
                if (canAlias)
                {
                    string boxId = $"st.devname.{prefix}.{dev.Id}";
                    var aliasRect = new UiRect(rowRect.Right - 8f - aliasW, rowRect.CenterY - 14f, aliasW, 28f);
                    string alias = cfg.DeviceNames.TryGetValue(dev.Id, out var saved) ? saved : "";
                    UiPrimitives.DrawTextBox(g, t, hit, boxId, aliasRect, alias, aliasPlaceholder,
                        focused: actions.ActiveInlineEditTag == boxId, fontSize: 12f);
                    register(boxId, aliasRect, () => _aliasEditor.Open(boxId, aliasRect, dev.Id, device: true), UiCursorKind.IBeam, null);
                }

                cy += rowH + rowGap;
            }
        }

#if SONICROUTE_PHONE
        if (!showInputs && _airPlaySenders.Count != 0)
        {
            cy += 8f;
            g.DrawText(L10n.T("Phone.AirPlayReceive"), new UiRect(cx, cy, innerW, 20f), t.TextSecondary, 11.5f, 500, UiTextAlign.Leading, UiVertAlign.Center);
            cy += 22f;
            foreach (var sender in _airPlaySenders)
            {
                var rowRect = new UiRect(cx, cy, innerW, 36f);
                bool isChecked = cfg.IsDeviceShown(sender.Flow, sender.Id);
                string chkId = $"st.devchk.airplay.{sender.Id}";
                bool chkHot = hit.IsHover(chkId);
                g.FillRoundedRect(rowRect, 8f, t.Inset(g).WithAlphaFraction(0.55f));
                g.DrawRoundedRect(rowRect, 8f, chkHot ? t.Accent : t.Edge(g), 1f);
                register(chkId, rowRect, () =>
                {
                    cfg.SetDeviceShown(sender.Flow, sender.Id, !cfg.IsDeviceShown(sender.Flow, sender.Id));
                    actions.CommitSettings(notify: true);
                }, UiCursorKind.Hand, null);

                var box = new UiRect(rowRect.X + 10f, rowRect.CenterY - 7.5f, 15f, 15f);
                if (isChecked)
                {
                    g.FillRoundedRect(box, 3.5f, t.Accent);
                    g.DrawLine(box.X + 3.2f, box.Y + 7.5f, box.X + 6.2f, box.Y + 10.6f, t.OnAccent, 1.6f);
                    g.DrawLine(box.X + 6.2f, box.Y + 10.6f, box.X + 11.6f, box.Y + 4.2f, t.OnAccent, 1.6f);
                }
                else
                {
                    g.FillRoundedRect(box, 3.5f, t.SurfaceBg);
                    g.DrawRoundedRect(box, 3.5f, chkHot ? t.Accent : t.Border, 1f);
                }
                g.DrawIcon(UiIcon.AirPlay, new UiRect(rowRect.X + 32f, rowRect.CenterY - 8f, 16f, 16f), t.TextSecondary, 1.7f);
                g.DrawText(sender.DisplayName ?? L10n.T("Dev.Unknown"), new UiRect(rowRect.X + 54f, rowRect.Y, MathF.Max(20f, innerW - 62f), 36f),
                    isChecked ? t.TextPrimary : t.TextSecondary, 12f, 500, UiTextAlign.Leading, UiVertAlign.Center);
                cy += 36f + rowGap;
            }
        }
#endif

        cy += 4f;
        g.DrawText(keepHint, new UiRect(cx, cy, innerW, hintH), t.TextSecondary.WithAlphaFraction(0.82f), 11f, 400,
            UiTextAlign.Leading, UiVertAlign.Top, wrap: true);
        return card.Bottom;
    }

    // =========================================================================
    // Card 2: App & Audio Controls (Default App + Volume Step + Switch Grid)
    // =========================================================================
    private float RenderControlsCard(
        D2dTarget g, UiThemePalette t, UiHitMap hit,
        float x, float y, float w, AppConfig cfg,
        Action<string, UiRect, Action, UiCursorKind, string?> register)
    {
        float innerW = w - 2f * CardPadX;
        string mode = cfg.DefaultAppMode ?? "recent";
        bool isFixed = string.Equals(mode, "fixed", StringComparison.OrdinalIgnoreCase);
        int selectedMode = isFixed ? 2 : string.Equals(mode, "last", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

        ReadOnlySpan<UiTextSegment> appModes =
        [
            new("st.appmode.recent", L10n.T("Settings.AppRecentShort"), Tooltip: L10n.T("Settings.RecentHint")),
            new("st.appmode.last", L10n.T("Settings.AppLastShort"), Tooltip: L10n.T("Settings.LastHint")),
            new("st.appmode.fixed", L10n.T("Settings.AppFixedShort"), Tooltip: L10n.T("Settings.FixedHint")),
        ];
        Span<float> modeW = stackalloc float[3];
        float modeBarW = MathF.Min(innerW, UiSegmentedSwitch.MeasureTextSegments(appModes, modeW, 11.5f, 16f, 54f));
        string appTitle = L10n.T("St.DefaultApp");
        float appTitleW = 22f + MeasureTextW(appTitle, 13.5f, 600);
        bool modeStacked = appTitleW + 12f + modeBarW > innerW;
        float appHeaderH = modeStacked ? 20f + 6f + CtrlH : CtrlH;

        string modeHint = L10n.T(selectedMode switch { 2 => "Settings.FixedHint", 1 => "Settings.LastHint", _ => "Settings.RecentHint" });
        float modeHintH = MeasureWrappedH(modeHint, innerW, 11.5f);
        float fixedComboH = isFixed ? 8f + 34f : 0f;

        // Volume Step row measurement
        string volTitle = L10n.T("St.VolumeStep");
        float volTitleW = 22f + MeasureTextW(volTitle, 12.5f, 500);
        ReadOnlySpan<UiTextSegment> stepPresets =
        [
            new("st.volstep.1", "1%"),
            new("st.volstep.2", "2%"),
            new("st.volstep.5", "5%"),
            new("st.volstep.10", "10%"),
        ];
        Span<float> stepW = stackalloc float[4];
        float stepPresetsW = UiSegmentedSwitch.MeasureTextSegments(stepPresets, stepW, 11f, 12f, 34f);
        const float stepperW = 98f;
        float volControlsW = stepPresetsW + 8f + stepperW;
        bool volStacked = volTitleW + 12f + volControlsW > innerW;
        float volRowH = volStacked ? 20f + 6f + CtrlH : CtrlH;

        // Multi-output adaptive cluster sync window row measurement
        string syncTitle = L10n.T("St.MirrorSyncSpread");
        float syncTitleW = 22f + MeasureTextW(syncTitle, 12.5f, 500);
        ReadOnlySpan<UiTextSegment> syncPresets =
        [
            new("st.mirrorsync.0", L10n.T("Th.MicMuteOff")),
            new("st.mirrorsync.25", "25ms"),
            new("st.mirrorsync.45", "45ms"),
            new("st.mirrorsync.80", "80ms"),
        ];
        Span<float> syncW = stackalloc float[4];
        float syncPresetsW = UiSegmentedSwitch.MeasureTextSegments(syncPresets, syncW, 11f, 12f, 38f);
        const float syncStepperW = 110f;
        float syncControlsW = syncPresetsW + 8f + syncStepperW;
        bool syncStacked = syncTitleW + 12f + syncControlsW > innerW;
        float syncRowH = syncStacked ? 20f + 6f + CtrlH : CtrlH;

        // Switch grid measurement (adaptive 2-col vs 1-col based on actual localized label widths)
        const float tileH = 36f, tileGap = 8f;
        string expModeLabel = StripLeadingFlask(L10n.T("St.ExperimentalMode"));
        float maxSwitchLabelW = MathF.Max(
            MathF.Max(MeasureTextW(L10n.T("St.TrayWheelEverywhere"), 12f), MeasureTextW(L10n.T("St.PanelOutputVolumesRetainedOnly"), 12f)),
            MeasureTextW(L10n.T("St.ExperimentalMic"), 12f));
        if (cfg.ExperimentalMic) maxSwitchLabelW = MathF.Max(maxSwitchLabelW, MeasureTextW(L10n.T("Exp.MicPanel"), 12f));
        if (cfg.ExperimentalUnlocked) maxSwitchLabelW = MathF.Max(maxSwitchLabelW, MeasureTextW(expModeLabel, 12f));
        int tileCount = 3 + (cfg.ExperimentalMic ? 1 : 0) + (cfg.ExperimentalUnlocked ? 1 : 0);
        bool twoCols = innerW >= 480f && maxSwitchLabelW + 79f <= (innerW - tileGap) * 0.5f;
        int tileRows = twoCols ? (tileCount + 1) / 2 : tileCount;
        float gridH = tileRows * tileH + Math.Max(0, tileRows - 1) * tileGap;

        float cardH = CardPadY * 2f + appHeaderH + 5f + modeHintH + fixedComboH + 18f + volRowH + 18f + syncRowH + 18f + gridH;
        var card = new UiRect(x, y, w, cardH);
        UiPrimitives.DrawCard(g, t, card, UiMetrics.CardCornerRadius);

        float cx = x + CardPadX;
        float cy = y + CardPadY;

        // Section A: Default App Mode
        g.DrawIcon(UiIcon.Apps, new UiRect(cx, cy + (modeStacked ? 2.5f : 6.5f), 15f, 15f), t.Accent, 1.7f);
        var appTitleRect = new UiRect(cx + 22f, cy, modeStacked ? innerW - 22f : innerW - modeBarW - 30f, modeStacked ? 20f : CtrlH);
        hit.Add("st.appmode.lbl", appTitleRect, UiCursorKind.Arrow, L10n.T("St.DefaultAppHint"));
        g.DrawText(appTitle, appTitleRect, t.TextPrimary, 13.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        var modeBarRect = modeStacked
            ? new UiRect(cx, cy + 26f, innerW, CtrlH)
            : new UiRect(cx + innerW - modeBarW, cy, modeBarW, CtrlH);
        UiSegmentedSwitch.DrawTextSegments(g, t, hit, modeBarRect, appModes, modeW, selectedMode, true, 11.5f, _switches);
        _clicks["st.appmode.recent"] = () => { cfg.DefaultAppMode = "recent"; actions.CommitSettings(notify: true); };
        _clicks["st.appmode.last"] = () => { cfg.DefaultAppMode = "last"; actions.CommitSettings(notify: true); };
        _clicks["st.appmode.fixed"] = () => { cfg.DefaultAppMode = "fixed"; actions.CommitSettings(notify: true); };
        cy += appHeaderH + 5f;

        g.DrawText(modeHint, new UiRect(cx, cy, innerW, modeHintH), t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true);
        cy += modeHintH;

        if (isFixed)
        {
            cy += 8f;
            var fixedComboRect = new UiRect(cx, cy, innerW, 34f);
            var selectedApp = _apps.FirstOrDefault(app => !string.IsNullOrWhiteSpace(cfg.FixedAppName) &&
                string.Equals(app.ProcessName, cfg.FixedAppName, StringComparison.OrdinalIgnoreCase));
            string fixedDisplay = selectedApp == null ? cfg.FixedAppName : FixedAppLabel(selectedApp);
            ComboAppIcon? fixedIcon = selectedApp != null ? ComboAppIcon.ForApp(selectedApp, cfg)
                : string.IsNullOrWhiteSpace(fixedDisplay) ? null : new ComboAppIcon(UiIcon.Application);
            UiPrimitives.DrawComboBox(g, t, hit, "st.fixedapp.combo", fixedComboRect, fixedDisplay,
                fontSize: 12.5f, enabled: true, tooltip: L10n.T("St.FixedAppHint"),
                appIcon: fixedIcon, onAppIconLoaded: OnAppPickerIconLoaded);
            register("st.fixedapp.combo", fixedComboRect, () => OpenFixedAppCombo(fixedComboRect), UiCursorKind.Hand, L10n.T("St.FixedAppHint"));
            cy += 34f;
        }

        // Divider -> Section B: Volume Stepper
        cy += 9f;
        g.DrawLine(cx, cy, cx + innerW, cy, t.Rule(g), 1f, roundCaps: false);
        cy += 9f;

        g.DrawIcon(UiIcon.Speaker, new UiRect(cx, cy + (volStacked ? 2.5f : 6.5f), 15f, 15f), t.Accent, 1.7f);
        var volTitleRect = new UiRect(cx + 22f, cy, volStacked ? innerW - 22f : MathF.Max(1f, innerW - volControlsW - 30f), volStacked ? 20f : CtrlH);
        hit.Add("st.volstep.lbl", volTitleRect, UiCursorKind.Arrow, L10n.T("St.VolumeStepHint"));
        g.DrawText(volTitle, volTitleRect, t.TextPrimary, 12.5f, 500, UiTextAlign.Leading, UiVertAlign.Center);

        float ctrlY = volStacked ? cy + 26f : cy;
        float rightEnd = cx + innerW;
        int clampedStep = Math.Clamp(cfg.VolumeStep, 1, 20);
        int presetIdx = clampedStep switch { 1 => 0, 2 => 1, 5 => 2, 10 => 3, _ => -1 };

        // Stepper [- | value | +] on far right
        float stepperX = rightEnd - stepperW;
        var decRect = new UiRect(stepperX, ctrlY, 26f, CtrlH);
        var boxRect = new UiRect(decRect.Right + 2f, ctrlY, 42f, CtrlH);
        var incRect = new UiRect(boxRect.Right + 2f, ctrlY, 26f, CtrlH);

        UiPrimitives.DrawSecondaryButton(g, t, hit, "st.volstep.dec", decRect, "−", fontSize: 13f, enabled: clampedStep > 1);
        if (clampedStep > 1) register("st.volstep.dec", decRect, () => SetVolumeStep(clampedStep - 1), UiCursorKind.Hand, null);

        UiPrimitives.DrawTextBox(g, t, hit, "st.volstep.box", boxRect, clampedStep.ToString(CultureInfo.InvariantCulture),
            focused: actions.ActiveInlineEditTag == "st.volstep.box", fontSize: 12f, centered: true);
        register("st.volstep.box", boxRect, () =>
        {
            actions.StartInlineEdit("st.volstep.box", boxRect, clampedStep.ToString(CultureInfo.InvariantCulture), null, (text, _) =>
            {
                if (int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                    SetVolumeStep(value);
            }, centered: true);
        }, UiCursorKind.IBeam, L10n.T("St.VolumeStepHint"));

        UiPrimitives.DrawSecondaryButton(g, t, hit, "st.volstep.inc", incRect, "+", fontSize: 13f, enabled: clampedStep < 20);
        if (clampedStep < 20) register("st.volstep.inc", incRect, () => SetVolumeStep(clampedStep + 1), UiCursorKind.Hand, null);

        // Quick preset pills left of stepper
        float availPresetsW = MathF.Min(stepPresetsW, MathF.Max(0f, stepperX - 8f - cx));
        if (availPresetsW >= 112f)
        {
            var presetsRect = new UiRect(stepperX - 8f - availPresetsW, ctrlY, availPresetsW, CtrlH);
            UiSegmentedSwitch.DrawTextSegments(g, t, hit, presetsRect, stepPresets, stepW, presetIdx, true, 11f, _switches);
            _clicks["st.volstep.1"] = () => SetVolumeStep(1);
            _clicks["st.volstep.2"] = () => SetVolumeStep(2);
            _clicks["st.volstep.5"] = () => SetVolumeStep(5);
            _clicks["st.volstep.10"] = () => SetVolumeStep(10);
        }
        cy += volRowH;

        // Divider -> Section B2: Multi-Output Adaptive Cluster Sync Window
        cy += 9f;
        g.DrawLine(cx, cy, cx + innerW, cy, t.Rule(g), 1f, roundCaps: false);
        cy += 9f;

        string syncHint = L10n.T("St.MirrorSyncSpreadHint");
        g.DrawIcon(UiIcon.Link, new UiRect(cx, cy + (syncStacked ? 2.5f : 6.5f), 15f, 15f), t.Accent, 1.7f);
        var syncTitleRect = new UiRect(cx + 22f, cy, syncStacked ? innerW - 22f : MathF.Max(1f, innerW - syncControlsW - 30f), syncStacked ? 20f : CtrlH);
        hit.Add("st.mirrorsync.lbl", syncTitleRect, UiCursorKind.Arrow, syncHint);
        g.DrawText(syncTitle, syncTitleRect, t.TextPrimary, 12.5f, 500, UiTextAlign.Leading, UiVertAlign.Center);

        float syncCtrlY = syncStacked ? cy + 26f : cy;
        int clampedSync = Math.Clamp(cfg.MirrorSyncClusterSpreadMs, 0, 80);
        int syncPresetIdx = clampedSync switch { 0 => 0, 25 => 1, 45 => 2, 80 => 3, _ => -1 };
        int prevSync = clampedSync % 5 == 0 ? clampedSync - 5 : (clampedSync / 5) * 5;
        int nextSync = clampedSync % 5 == 0 ? clampedSync + 5 : ((clampedSync / 5) + 1) * 5;

        float syncStepperX = rightEnd - syncStepperW;
        var syncDecRect = new UiRect(syncStepperX, syncCtrlY, 26f, CtrlH);
        var syncBoxRect = new UiRect(syncDecRect.Right + 2f, syncCtrlY, 54f, CtrlH);
        var syncIncRect = new UiRect(syncBoxRect.Right + 2f, syncCtrlY, 26f, CtrlH);

        UiPrimitives.DrawSecondaryButton(g, t, hit, "st.mirrorsync.dec", syncDecRect, "−", fontSize: 13f, enabled: clampedSync > 0);
        if (clampedSync > 0) register("st.mirrorsync.dec", syncDecRect, () => SetMirrorSyncSpreadMs(prevSync), UiCursorKind.Hand, syncHint);

        string syncDisplay = clampedSync == 0 ? "0ms" : $"{clampedSync}ms";
        UiPrimitives.DrawTextBox(g, t, hit, "st.mirrorsync.box", syncBoxRect, syncDisplay,
            focused: actions.ActiveInlineEditTag == "st.mirrorsync.box", fontSize: 11.5f, centered: true);
        register("st.mirrorsync.box", syncBoxRect, () =>
        {
            actions.StartInlineEdit("st.mirrorsync.box", syncBoxRect, clampedSync.ToString(CultureInfo.InvariantCulture), null, (text, _) =>
            {
                string raw = text.Trim();
                if (raw.EndsWith("ms", StringComparison.OrdinalIgnoreCase)) raw = raw[..^2].Trim();
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                    SetMirrorSyncSpreadMs(value);
            }, centered: true);
        }, UiCursorKind.IBeam, syncHint);

        UiPrimitives.DrawSecondaryButton(g, t, hit, "st.mirrorsync.inc", syncIncRect, "+", fontSize: 13f, enabled: clampedSync < 80);
        if (clampedSync < 80) register("st.mirrorsync.inc", syncIncRect, () => SetMirrorSyncSpreadMs(nextSync), UiCursorKind.Hand, syncHint);

        float availSyncPresetsW = MathF.Min(syncPresetsW, MathF.Max(0f, syncStepperX - 8f - cx));
        if (availSyncPresetsW >= 120f)
        {
            var syncPresetsRect = new UiRect(syncStepperX - 8f - availSyncPresetsW, syncCtrlY, availSyncPresetsW, CtrlH);
            UiSegmentedSwitch.DrawTextSegments(g, t, hit, syncPresetsRect, syncPresets, syncW, syncPresetIdx, true, 11f, _switches);
            _clicks["st.mirrorsync.0"] = () => SetMirrorSyncSpreadMs(0);
            _clicks["st.mirrorsync.25"] = () => SetMirrorSyncSpreadMs(25);
            _clicks["st.mirrorsync.45"] = () => SetMirrorSyncSpreadMs(45);
            _clicks["st.mirrorsync.80"] = () => SetMirrorSyncSpreadMs(80);
        }
        cy += syncRowH;

        // Divider -> Section C: Compact Switch Grid
        cy += 9f;
        g.DrawLine(cx, cy, cx + innerW, cy, t.Rule(g), 1f, roundCaps: false);
        cy += 9f;

        float tileW = twoCols ? (innerW - tileGap) * 0.5f : innerW;
        int tileIdx = 0;
        void AddTile(string id, UiIcon icon, string label, string? tip, bool isOn, Action click, bool accent = false)
        {
            int col = twoCols ? tileIdx % 2 : 0;
            int row = twoCols ? tileIdx / 2 : tileIdx;
            var r = new UiRect(cx + col * (tileW + tileGap), cy + row * (tileH + tileGap), tileW, tileH);
            DrawCompactSwitchTile(g, t, hit, id, r, icon, label, tip, isOn, click, register, accent);
            tileIdx++;
        }

        AddTile("st.traywheel.everywhere", UiIcon.Speaker, L10n.T("St.TrayWheelEverywhere"), L10n.T("St.TrayWheelEverywhereHint"),
            cfg.TrayWheelEverywhere, () => { cfg.TrayWheelEverywhere = !cfg.TrayWheelEverywhere; actions.CommitSettings(notify: true); });
        AddTile("st.panelretainedonly", UiIcon.Speaker, L10n.T("St.PanelOutputVolumesRetainedOnly"), L10n.T("St.PanelOutputVolumesRetainedOnlyHint"),
            cfg.PanelOutputVolumesRetainedOnly, () => { cfg.PanelOutputVolumesRetainedOnly = !cfg.PanelOutputVolumesRetainedOnly; actions.CommitSettings(notify: true); });
        AddTile("st.expmic", UiIcon.Microphone, L10n.T("St.ExperimentalMic"), L10n.T("St.ExperimentalMicHint"),
            cfg.ExperimentalMic, () =>
            {
                cfg.ExperimentalMic = !cfg.ExperimentalMic;
                if (!actions.CommitSettings(notify: true)) return;
                actions.ShowNotice(L10n.T("St.ExpMicNeedRestart"));
            });
        if (cfg.ExperimentalMic)
        {
            AddTile("st.micinpanel", UiIcon.Microphone, L10n.T("Exp.MicPanel"), null, cfg.MicInPanel, () =>
            {
                cfg.MicInPanel = !cfg.MicInPanel;
                if (!actions.CommitSettings(notify: true)) return;
                actions.ShowNotice(L10n.T("St.ExpMicPanelNeedRestart"));
            }, accent: true);
        }
        if (cfg.ExperimentalUnlocked)
        {
            AddTile("st.expmode", UiIcon.Experiment, expModeLabel, L10n.T("St.ExperimentalModeHint"),
                cfg.ExperimentalMode, () =>
                {
                    cfg.ExperimentalMode = !cfg.ExperimentalMode;
                    if (!actions.CommitSettings(notify: true)) return;
                    if (!cfg.ExperimentalMode) AutoRuleService.StopExecutionHistory();
                    actions.ShowNotice(L10n.T("St.ExpModeNeedRestart"));
                });
        }

        return card.Bottom;
    }

    private void SetVolumeStep(int value)
    {
        int step = Math.Clamp(value, 1, 20);
        if (actions.Config.VolumeStep == step) return;
        actions.Config.VolumeStep = step;
        actions.CommitSettings(notify: true);
    }

    private void SetMirrorSyncSpreadMs(int value)
    {
        int ms = Math.Clamp(value, 0, 80);
        if (actions.Config.MirrorSyncClusterSpreadMs == ms) return;
        actions.Config.MirrorSyncClusterSpreadMs = ms;
        actions.CommitSettings(notify: true);
    }

    // =========================================================================
    // Card 3: Startup & Language Combined
    // =========================================================================
    private float RenderStartupAndLanguageCard(
        D2dTarget g, UiThemePalette t, UiHitMap hit,
        float x, float y, float w, AppConfig cfg,
        Action<string, UiRect, Action, UiCursorKind, string?> register)
    {
        float innerW = w - 2f * CardPadX;
        bool packaged = actions.Host.EnvironmentInfo.IsPackaged;
        const float tileH = 36f, tileGap = 8f;
        float maxStartupW = MathF.Max(
            MeasureTextW(L10n.T("St.AutoStart"), 12f),
            MeasureTextW(L10n.T("St.StartPanel"), 12f));
        bool twoCols = maxStartupW + 79f <= (innerW - tileGap) * 0.5f;
        float startupGridH = twoCols ? tileH : 2f * tileH + tileGap;

        var langs = L10n.SupportedLanguages;
        if (!ReferenceEquals(_languageChoices, langs))
        {
            _languageChoices = langs;
            _customLanguages = L10n.ListCustomLanguages()
                .OrderByDescending(l => string.Equals(l.Code, L10n.CurrentLanguage, StringComparison.OrdinalIgnoreCase))
                .ThenBy(l => l.NativeName, StringComparer.OrdinalIgnoreCase).ToArray();
            _languageEdits.Clear();
        }
        int curLangIdx = Array.FindIndex(langs, l => string.Equals(l.Code, L10n.CurrentLanguage, StringComparison.OrdinalIgnoreCase));
        string curLangLabel = langs.Length > 0 ? langs[Math.Max(0, curLangIdx)].NativeName : L10n.CurrentLanguage;

        string langTitle = L10n.T("St.Language");
        string toolsLabel = L10n.T("Settings.LangTools");
        float toolsBtnW = MathF.Max(78f, MeasureTextW(toolsLabel, 12f, 500) + 28f);
        float comboW = MathF.Min(184f, MathF.Max(120f, innerW * 0.34f));
        bool langStacked = 22f + MeasureTextW(langTitle, 13.5f, 600) + 12f + comboW + 8f + toolsBtnW > innerW;
        float langRowH = langStacked ? 20f + 6f + 32f : 32f;

        float maxLangToolW = MathF.Max(
            MathF.Max(MeasureTextW(L10n.T("Exp.ExportLang"), 11.5f), MeasureTextW(L10n.T("Exp.ImportLang"), 11.5f)),
            MathF.Max(MeasureTextW(L10n.T("Exp.OpenLangDir"), 11.5f), MeasureTextW(L10n.T("Exp.RestoreLang"), 11.5f)));
        bool toolsTwoRows = maxLangToolW + 24f > (innerW - 24f) / 4f;
        float langToolsH = _langMoreExpanded ? (toolsTwoRows ? 8f + 30f * 2f + 6f : 8f + 30f) : 0f;
        float customH = _customLanguages.Length == 0 ? 0f : 10f + 22f + 34f * _customLanguages.Length;

        float cardH = CardPadY * 2f + 22f + 8f + startupGridH + 18f + langRowH + langToolsH + customH;
        var card = new UiRect(x, y, w, cardH);
        UiPrimitives.DrawCard(g, t, card, UiMetrics.CardCornerRadius);

        float cx = x + CardPadX;
        float cy = y + CardPadY;

        // Section A: Startup Header + Clean AutoStart subtle link
        g.DrawIcon(UiIcon.Power, new UiRect(cx, cy + 3.5f, 15f, 15f), t.Accent, 1.7f);
        string startTitle = L10n.T("Settings.StartupTitle");
        float startTitleW = MeasureTextW(startTitle, 13.5f, 600);
        float cleanW = 0f;
        if (!packaged)
        {
            string cleanText = L10n.T("St.CleanAutoStart");
            float cleanMaxW = MathF.Max(60f, innerW - 22f - startTitleW - 12f);
            cleanW = MathF.Min(cleanMaxW, MeasureTextW(cleanText, 11.5f, 400) + 6f);
            var cleanRect = new UiRect(cx + innerW - cleanW, cy, cleanW, 22f);
            string? cleanTip = MeasureTextW(cleanText, 11.5f) > cleanW ? cleanText : null;
            if (!_autoStartBusy) register("st.autostart.clean", cleanRect, CleanAutoStart, UiCursorKind.Hand, cleanTip);
            bool cleanHot = !_autoStartBusy && hit.IsHover("st.autostart.clean");
            g.DrawText(cleanText, cleanRect, cleanHot ? t.Accent : t.TextSecondary, 11.5f, 400, UiTextAlign.Trailing, UiVertAlign.Center);
        }
        g.DrawText(startTitle, new UiRect(cx + 22f, cy, MathF.Max(1f, innerW - 26f - cleanW), 22f),
            t.TextPrimary, 13.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        cy += 30f;

        bool autoStart = packaged ? cfg.AutoStartStore : actions.Host.AutoStartEnabled;
        float sTileW = twoCols ? (innerW - tileGap) * 0.5f : innerW;
        UiRect TileRect(int idx) => twoCols
            ? new UiRect(cx + idx * (sTileW + tileGap), cy, sTileW, tileH)
            : new UiRect(cx, cy + idx * (tileH + tileGap), sTileW, tileH);

        DrawCompactSwitchTile(g, t, hit, "st.autostart", TileRect(0), UiIcon.Power,
            L10n.T("St.AutoStart"), L10n.T("Settings.AutoStartHint"), autoStart,
            () => { if (!_autoStartBusy) ToggleAutoStart(!autoStart); }, register);
        DrawCompactSwitchTile(g, t, hit, "st.startpanel", TileRect(1), UiIcon.Application,
            L10n.T("St.StartPanel"), L10n.T("Settings.StartPanelHint"), cfg.StartPanelOnStart,
            () => { cfg.StartPanelOnStart = !cfg.StartPanelOnStart; actions.CommitSettings(notify: true); }, register);
        cy += startupGridH;

        // Divider -> Section B: Language
        cy += 9f;
        g.DrawLine(cx, cy, cx + innerW, cy, t.Rule(g), 1f, roundCaps: false);
        cy += 9f;

        g.DrawIcon(UiIcon.Message, new UiRect(cx, cy + (langStacked ? 2.5f : 8.5f), 15f, 15f), t.Accent, 1.7f);
        g.DrawText(langTitle, new UiRect(cx + 22f, cy, langStacked ? innerW - 22f : MathF.Max(1f, innerW - comboW - toolsBtnW - 36f), langStacked ? 20f : 32f),
            t.TextPrimary, 13.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        float lCtrlY = langStacked ? cy + 26f : cy;
        var toolsRect = new UiRect(cx + innerW - toolsBtnW, lCtrlY, toolsBtnW, 32f);
        float actualComboW = langStacked ? MathF.Max(100f, innerW - toolsBtnW - 8f) : comboW;
        var comboRect = new UiRect(toolsRect.X - 8f - actualComboW, lCtrlY, actualComboW, 32f);

        UiPrimitives.DrawComboBox(g, t, hit, "st.lang.combo", comboRect, curLangLabel, fontSize: 12.5f, showTooltip: false);
        register("st.lang.combo", comboRect, () => OpenLanguageCombo(comboRect), UiCursorKind.Hand, null);

        UiPrimitives.DrawSecondaryButton(g, t, hit, "st.lang.more", toolsRect, toolsLabel,
            fontSize: 12f, radius: UiMetrics.ComboCornerRadius, active: _langMoreExpanded);
        _clicks["st.lang.more"] = () => { _langMoreExpanded = !_langMoreExpanded; actions.Invalidate(); };
        cy += langRowH;

        if (_langMoreExpanded)
        {
            cy += 8f;
            if (toolsTwoRows)
            {
                float bw = (innerW - 8f) * 0.5f;
                DrawToolbarAction(g, t, hit, "st.lang.export", new UiRect(cx, cy, bw, 30f), L10n.T("Exp.ExportLang"), ExportLanguages, register, !_languageFilesBusy);
                DrawToolbarAction(g, t, hit, "st.lang.import", new UiRect(cx + bw + 8f, cy, bw, 30f), L10n.T("Exp.ImportLang"), ImportLanguage, register, !_languageFilesBusy);
                cy += 36f;
                DrawToolbarAction(g, t, hit, "st.lang.dir", new UiRect(cx, cy, bw, 30f), L10n.T("Exp.OpenLangDir"), () =>
                {
                    if (!L10n.OpenExternalLangDir()) actions.ShowNotice(L10n.T("Exp.LangOpenFail"));
                }, register, !_languageFilesBusy);
                DrawToolbarAction(g, t, hit, "st.lang.restore", new UiRect(cx + bw + 8f, cy, bw, 30f), L10n.T("Exp.RestoreLang"), RestoreLanguages, register, !_languageFilesBusy);
                cy += 30f;
            }
            else
            {
                float bw = (innerW - 24f) / 4f;
                DrawToolbarAction(g, t, hit, "st.lang.export", new UiRect(cx, cy, bw, 30f), L10n.T("Exp.ExportLang"), ExportLanguages, register, !_languageFilesBusy);
                DrawToolbarAction(g, t, hit, "st.lang.import", new UiRect(cx + (bw + 8f), cy, bw, 30f), L10n.T("Exp.ImportLang"), ImportLanguage, register, !_languageFilesBusy);
                DrawToolbarAction(g, t, hit, "st.lang.dir", new UiRect(cx + 2f * (bw + 8f), cy, bw, 30f), L10n.T("Exp.OpenLangDir"), () =>
                {
                    if (!L10n.OpenExternalLangDir()) actions.ShowNotice(L10n.T("Exp.LangOpenFail"));
                }, register, !_languageFilesBusy);
                DrawToolbarAction(g, t, hit, "st.lang.restore", new UiRect(cx + 3f * (bw + 8f), cy, bw, 30f), L10n.T("Exp.RestoreLang"), RestoreLanguages, register, !_languageFilesBusy);
                cy += 30f;
            }
        }

        if (_customLanguages.Length > 0)
        {
            cy += 10f;
            g.DrawText(L10n.T("Exp.CustomLang"), new UiRect(cx, cy, innerW, 20f), t.TextSecondary, 12f, 600);
            cy += 22f;
            foreach (var (code, nativeName) in _customLanguages)
            {
                var box = new UiRect(cx, cy, MathF.Min(140f, innerW * 0.31f), 28f);
                string tag = "st.lang.name." + code;
                string draft = _languageEdits.GetValueOrDefault(code, nativeName);
                UiPrimitives.DrawTextBox(g, t, hit, tag, box, draft, focused: actions.ActiveInlineEditTag == tag, fontSize: 12f);
                register(tag, box, () => actions.StartInlineEdit(tag, box, draft, null, (text, _) =>
                {
                    _languageEdits[code] = text;
                    actions.Invalidate();
                }), UiCursorKind.IBeam, null);
                string saveText = L10n.T("Exp.LangSave");
                string delText = L10n.T("Exp.LangDelete");
                float saveW = MathF.Min(innerW * 0.28f, MathF.Max(70f, MeasureTextW(saveText, 11.5f) + 22f));
                float delW = MathF.Min(innerW * 0.24f, MathF.Max(70f, MeasureTextW(delText, 11.5f) + 22f));
                var remove = new UiRect(cx + innerW - delW, cy, delW, 28f);
                var save = new UiRect(remove.X - 6f - saveW, cy, saveW, 28f);
                g.DrawText(code, new UiRect(box.Right + 8f, cy, MathF.Max(1f, save.X - box.Right - 14f), 28f),
                    code == L10n.CurrentLanguage ? t.Accent : t.TextSecondary, 11f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                DrawToolbarAction(g, t, hit, "st.lang.save." + code, save, saveText, () =>
                {
                    if (!L10n.RenameCustomLanguage(code, _languageEdits.GetValueOrDefault(code, nativeName)))
                        actions.ShowNotice(L10n.T("Exp.LangEditFail"));
                    actions.Invalidate();
                }, register);
                DrawToolbarAction(g, t, hit, "st.lang.delete." + code, remove, delText, () =>
                {
                    if (!L10n.DeleteCustomLanguage(code))
                    {
                        actions.ShowNotice(L10n.T("Exp.LangEditFail"));
                        return;
                    }
                    actions.Config.Language = L10n.CurrentLanguage;
                    actions.CommitSettings(notify: true);
                    actions.RefreshAll();
                }, register);
                cy += 34f;
            }
        }

        return card.Bottom;
    }

    // =========================================================================
    // Card 4: Updates & About Combined (Zero Duplicate Version Display)
    // =========================================================================
    private float RenderUpdatesAndAboutCard(
        D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect viewport,
        float x, float y, float w, AppConfig cfg,
        Action<string, UiRect, Action, UiCursorKind, string?> register)
    {
        var updates = actions.Host.Updates;
        bool store = updates.IsPackaged;
        string displayVersion = BuildIdentity.ProductVersion;
        string runtimeBadge = $"{AppRuntimeIdentity.Current.CommandEdition} · {UpdateBootstrap.Architecture} · {UpdateProtocol.RuntimeName}";
        string? newestLine = updates.Release != null ? string.Format(L10n.T("Upd.Newest"), updates.Release.Tag) : null;

        string statusLine = store ? L10n.T("Upd.Store") : L10n.T("Upd." + updates.State);
        string? outcomeLine = !store && updates.LastOutcome.Length != 0 ? L10n.T(updates.LastOutcome) : null;
        string? dlLine = updates.State == UpdateState.Downloading
            ? string.Format(CultureInfo.InvariantCulture, "{0:F1} / {1:F1} MB · {2:F1} KB/s",
                updates.Bytes / 1048576.0,
                (updates.Release?.Package?.Size ?? 0) / 1048576.0,
                updates.BytesPerSecond / 1024.0)
            : null;
        string? errLine = updates.State == UpdateState.Failed ? L10n.T(updates.ErrorHint) : null;

        bool showProgress = updates.State is UpdateState.Downloading or UpdateState.Verifying;
        string notes = string.IsNullOrWhiteSpace(_updateNotes) ? (updates.Release?.Notes ?? "") : _updateNotes;
        bool showDownload = !store && updates.Release?.Package != null && !updates.Busy && updates.State != UpdateState.Ready;
        bool showInstall = !store && updates.State == UpdateState.Ready;
        bool showCancel = showProgress;
        bool showDismiss = !store && updates.ShouldNotify;
        bool showActionRow = showDownload || showInstall || showCancel || showDismiss;

        float innerW = w - 2f * CardPadX;
        string combinedStatus = statusLine;
        if (dlLine != null) combinedStatus += "  " + dlLine;
        if (outcomeLine != null) combinedStatus += "\n" + outcomeLine;
        if (errLine != null) combinedStatus += "\n" + errLine;
        float statusH = MeasureWrappedH(combinedStatus, innerW, 12f);
        float newestH = newestLine != null ? 20f : 0f;
        float progH = showProgress ? 14f : 0f;
        float notesHeight = _releaseNotes.Measure(notes, innerW, viewport.Height);
        float notesH = notesHeight > 0f ? notesHeight + 12f : 0f;
        string checkText = L10n.T("St.CheckUpdate");
        float checkW = MathF.Max(82f, MeasureTextW(checkText, 12f, 500) + 26f);
        string versionTitle = L10n.T("App.About") + " v" + displayVersion;
        float versionW = MeasureTextW(versionTitle, 14f, 600);
        float neededBadgeW = MeasureTextW(runtimeBadge, 11f, 400) + 18f;
        float availBadgeInline = innerW - 30f - 6f - checkW - 8f - versionW - 10f;
        bool badgeBelow = availBadgeInline < neededBadgeW;

        var updButtons = new List<(string Id, string Text, bool Accent, float Width, Action Click)>(5);
        if (showDownload)
        {
            string lbl = L10n.T("Upd.Download");
            updButtons.Add(("st.about.dl", lbl, true, MathF.Min(innerW, MathF.Max(92f, MeasureTextW(lbl, 12f, 600) + 26f)), () => _ = updates.DownloadAsync()));
        }
        if (showInstall)
        {
            string lbl = L10n.T("Upd.Restart");
            updButtons.Add(("st.about.install", lbl, true, MathF.Min(innerW, MathF.Max(96f, MeasureTextW(lbl, 12f, 600) + 26f)), InstallReadyUpdate));
        }
        if (showCancel)
        {
            string lbl = L10n.T("Upd.Cancel");
            updButtons.Add(("st.about.cancel", lbl, false, MathF.Min(innerW, MathF.Max(84f, MeasureTextW(lbl, 12f, 400) + 24f)), () => updates.CancelDownload()));
        }
        if (showDismiss)
        {
            string laterLbl = L10n.T("Upd.Later");
            string ignLbl = L10n.T("Upd.Ignore");
            updButtons.Add(("st.about.later", laterLbl, false, MathF.Min(innerW, MathF.Max(84f, MeasureTextW(laterLbl, 12f, 400) + 24f)), () => updates.Dismiss(false)));
            updButtons.Add(("st.about.ignore", ignLbl, false, MathF.Min(innerW, MathF.Max(84f, MeasureTextW(ignLbl, 12f, 400) + 24f)), () => updates.Dismiss(true)));
        }

        float actionsH = 0f;
        if (updButtons.Count > 0)
        {
            int rows = 1;
            float rx = 0f;
            for (int i = 0; i < updButtons.Count; i++)
            {
                float bw = updButtons[i].Width;
                if (rx > 0f && rx + bw > innerW) { rows++; rx = 0f; }
                rx += bw + 8f;
            }
            actionsH = rows * 30f + (rows - 1) * 8f + 8f;
        }
        float autoRowH = store ? 0f : 34f;
        float headerH = badgeBelow ? 56f : 30f;
        const float aboutFooterH = 24f;

        float cardH = CardPadY * 2f + headerH + 8f + newestH + statusH + 6f + progH + notesH + actionsH + autoRowH + 16f + aboutFooterH;
        var card = new UiRect(x, y, w, cardH);
        UiPrimitives.DrawCard(g, t, card, UiMetrics.CardCornerRadius);

        float cx = x + CardPadX;
        float cy = y + CardPadY;

        // Top Row: Version (5-click Easter Egg) + Runtime Pill (wraps below if tight) + Check Updates / Changelog
        var logRect = new UiRect(cx + innerW - 30f, cy, 30f, 30f);
        register("st.about.changelog", logRect, () => OpenUrl(updates.Release?.Url ?? UpdateProtocol.Repository + "/releases"), UiCursorKind.Hand, L10n.T("Upd.Changelog"));
        UiPrimitives.DrawGhostIconButton(g, t, hit, "st.about.changelog", logRect, UiIcon.History, 15f, tooltip: L10n.T("Upd.Changelog"));

        var chkRect = new UiRect(logRect.X - 6f - checkW, cy, checkW, 30f);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "st.about.checkupd", chkRect, checkText, enabled: !updates.Busy, fontSize: 12f);
        if (!updates.Busy) register("st.about.checkupd", chkRect, CheckForUpdates, UiCursorKind.Hand, null);

        float leftLimit = chkRect.X - 8f;
        var authorRect = new UiRect(cx, cy, MathF.Min(versionW, MathF.Max(1f, leftLimit - cx)), 30f);
        register("st.about.author", authorRect, OnAuthorLabelClicked, UiCursorKind.Hand, null);
        g.DrawText(versionTitle, authorRect, t.TextPrimary, 14f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        var badge = badgeBelow
            ? new UiRect(cx, cy + 32f, MathF.Min(innerW, neededBadgeW), 22f)
            : new UiRect(authorRect.Right + 10f, cy + 4f, neededBadgeW, 22f);
        g.FillRoundedRect(badge, 11f, t.Inset(g));
        g.DrawRoundedRect(badge, 11f, t.Edge(g), 1f);
        g.DrawText(runtimeBadge, badge.Deflate(8f, 0f), t.TextSecondary, 11f, 400, UiTextAlign.Center, UiVertAlign.Center);
        cy += headerH + 8f;

        if (newestLine != null)
        {
            g.DrawText(newestLine, new UiRect(cx, cy, innerW, 18f), t.Accent, 12f, 600, UiTextAlign.Leading, UiVertAlign.Center);
            cy += newestH;
        }

        g.DrawText(combinedStatus, new UiRect(cx, cy, innerW, statusH),
            updates.State == UpdateState.Failed ? t.Fail : t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true);
        cy += statusH + 6f;

        if (showProgress)
        {
            float frac = updates.Release?.Package is { Size: > 0 } pkg
                ? Math.Clamp((float)(updates.Bytes / (double)pkg.Size), 0f, 1f) : 0f;
            var track = new UiRect(cx, cy + 2f, innerW, 6f);
            g.FillRoundedRect(track, 3f, t.Track(g));
            if (frac > 0.005f)
                g.FillRoundedRect(track with { Width = track.Width * frac }, 3f, t.Accent);
            cy += progH;
        }

        if (notesHeight > 0f)
        {
            var notesRect = new UiRect(cx, cy + 4f, innerW, notesHeight);
            _releaseNotes.Draw(g, t, hit, notesRect, OpenUrl, (id, click) => _clicks[id] = click);
            cy += notesH;
        }

        if (updButtons.Count > 0)
        {
            float bx = cx;
            float by = cy;
            for (int i = 0; i < updButtons.Count; i++)
            {
                var btn = updButtons[i];
                if (bx > cx && bx + btn.Width > cx + innerW)
                {
                    bx = cx;
                    by += 38f;
                }
                var r = new UiRect(bx, by, btn.Width, 30f);
                if (btn.Accent)
                    UiPrimitives.DrawAccentButton(g, t, hit, btn.Id, r, btn.Text, fontSize: 12f, tooltip: btn.Text);
                else
                    UiPrimitives.DrawSecondaryButton(g, t, hit, btn.Id, r, btn.Text, fontSize: 12f, tooltip: btn.Text);
                register(btn.Id, r, btn.Click, UiCursorKind.Hand, null);
                bx = r.Right + 8f;
            }
            cy += actionsH;
        }

        if (!store)
        {
            var autoRect = new UiRect(cx, cy + 2f, innerW, 30f);
            register("st.about.autochk", autoRect, () =>
            {
                cfg.AutoCheckUpdates = !cfg.AutoCheckUpdates;
                if (!actions.CommitSettings(notify: true)) return;
                updates.AutomaticSettingChanged(cfg.AutoCheckUpdates);
            }, UiCursorKind.Hand, L10n.T("Upd.AutomaticHint"));
            g.DrawIcon(UiIcon.Clock, new UiRect(autoRect.X, autoRect.CenterY - 7.5f, 15f, 15f),
                cfg.AutoCheckUpdates ? t.Accent : t.TextSecondary, 1.7f);
            g.DrawText(L10n.T("Upd.Automatic"), new UiRect(autoRect.X + 22f, autoRect.Y, MathF.Max(20f, autoRect.Width - 66f), autoRect.Height),
                t.TextPrimary, 12.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            UiPrimitives.DrawSwitch(g, t, hit, "st.about.autochk", new UiRect(autoRect.Right - 36f, autoRect.CenterY - 12f, 34f, 24f),
                cfg.AutoCheckUpdates, tooltip: L10n.T("Upd.AutomaticHint"));
            cy += autoRowH;
        }

        // Divider + Author & License Footer
        cy += 8f;
        g.DrawLine(cx, cy, cx + innerW, cy, t.Rule(g), 1f, roundCaps: false);
        cy += 8f;

        float cursor = cx;
        void AppendLink(string text, string? id = null, Action? open = null)
        {
            float lw = MeasureTextW(text, 12.5f, 400);
            var rect = new UiRect(cursor, cy, lw, aboutFooterH);
            if (id != null && open != null)
            {
                register(id, rect, open, UiCursorKind.Hand, null);
                hit.Describe(id, text);
            }
            g.DrawText(text, rect, id == null ? t.TextSecondary : hit.IsHover(id) ? t.AccentHover : t.Accent,
                12.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            if (id != null) g.DrawLine(rect.X, rect.Bottom - 4f, rect.Right, rect.Bottom - 4f, t.Accent, 0.8f, roundCaps: false);
            cursor += lw + 3f;
        }
        AppendLink(L10n.T("St.AuthorHome"));
        AppendLink(L10n.T("St.Bilibili"), "st.about.bili", () => OpenUrl("https://b23.tv/TDqSAKM"));
        AppendLink(" ‖ ");
        AppendLink(L10n.T("St.Afdian"), "st.about.ifdian", () => OpenUrl("https://www.ifdian.net/a/koukou021"));
        AppendLink(" ‖ ");
        AppendLink("GitHub", "st.about.github", () => OpenUrl(UpdateProtocol.Repository));
        AppendLink(" ‖ ");
        AppendLink("GPL-3.0", "st.about.license", ShowLicense);
        AppendLink(" ‖ ");
        AppendLink(L10n.T("Diag.ExportLog"), "st.about.diaglog", ExportDiagnosticLog);

        return card.Bottom;
    }

    private static void DrawToolbarAction(
        D2dTarget g, UiThemePalette t, UiHitMap hit,
        string id, UiRect rect, string text, Action onClick,
        Action<string, UiRect, Action, UiCursorKind, string?> register, bool enabled = true)
    {
        UiPrimitives.DrawSecondaryButton(g, t, hit, id, rect, text, fontSize: 11.5f, enabled: enabled);
        if (enabled) register(id, rect, onClick, UiCursorKind.Hand, null);
    }

    public bool OnPointerMove(float x, float y, bool leftDown)
    {
        return leftDown && (_releaseNotes.OnPointerMove(x, y) || _scroll.DragMove(y));
    }

    public bool OnPointerDown(UiPointerEventArgs e, string? targetId)
    {
        if (e.Button != UiMouseButton.Left) return false;
        bool notesHandled = _releaseNotes.OnPointerDown(e, targetId);
        if (targetId == "st.scroll" && _scroll.BeginDrag(e.Y))
            return true;

        return notesHandled;
    }

    public bool OnPointerUp(UiPointerEventArgs e, string? clickId)
    {
        if (e.Button != UiMouseButton.Left) return false;
        if (_releaseNotes.OnPointerUp()) return true;
        if (_scroll.Dragging)
        {
            _scroll.EndDrag();
            return true;
        }
        if (clickId == null) return false;
        if (!_clicks.TryGetValue(clickId, out var click)) return false;
        click();
        return true;
    }

    public bool OnMouseWheel(float x, float y, float delta, bool horizontal)
    {
        if (horizontal || !_contentRect.Contains(x, y)) return false;
        if (!_releaseNotes.OnWheel(x, y, delta)) _scroll.OnWheel(delta);
        return true;
    }

    public bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt) =>
        _releaseNotes.HandleCopyKey(vk, ctrl, alt, actions.OwnerWindow.Handle, actions.ShowNotice);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _aliasEditor.Dispose();
        _releaseNotes.Dispose();
        if (_subscribedUpdates)
        {
            actions.Host.Updates.Changed -= OnUpdatesChanged;
            _subscribedUpdates = false;
        }
    }

    private void OpenLanguageCombo(UiRect anchor)
    {
        var choices = L10n.SupportedLanguages.Select(l => new ComboChoice(l.Code, l.NativeName)).ToList();
        actions.ShowCombo(anchor, choices, L10n.CurrentLanguage, picked =>
        {
            if (string.Equals(picked.Key, L10n.CurrentLanguage, StringComparison.OrdinalIgnoreCase)) return;
            actions.Config.Language = picked.Key;
            if (!actions.CommitSettings(notify: true)) return;
            L10n.Instance.ApplyImportedLanguage(picked.Key);
            actions.RefreshAll();
            actions.ShowNotice(L10n.T("St.LangApplied"));
        });
    }

    private string FixedAppLabel(AudioAppInfo app) => AppDisplayName.Get(app, actions.Config);

    private void OnAppPickerIconLoaded() => actions.Host.TryPost(actions.Invalidate);

    private void OpenFixedAppCombo(UiRect anchor)
    {
        var apps = _apps;
        var choices = apps.Select(app => new ComboChoice(app.Identity, FixedAppLabel(app),
            AppIcon: ComboAppIcon.ForApp(app, actions.Config))).ToArray();
        var selected = Array.Find(apps, app => string.Equals(app.ProcessName, actions.Config.FixedAppName, StringComparison.OrdinalIgnoreCase));
        actions.ShowCombo(anchor, choices, selected?.Identity ?? "", picked =>
        {
            if (!string.Equals(actions.Config.DefaultAppMode, "fixed", StringComparison.OrdinalIgnoreCase)) return;
            var app = Array.Find(apps, candidate => candidate.Identity == picked.Key);
            actions.Config.FixedAppName = app?.ProcessName ?? "";
            actions.CommitSettings(notify: true);
        });
    }
    private void OnAuthorLabelClicked()
    {
        var cfg = actions.Config;
        if (cfg.ExperimentalUnlocked && cfg.ExperimentalMode) return;
        _authorClicks++;
        if (_authorClicks >= 5)
        {
            _authorClicks = 0;
            cfg.ExperimentalUnlocked = true;
            cfg.ExperimentalMode = true;
            if (!actions.CommitSettings(notify: true)) return;
            actions.ShowNotice(L10n.T("St.EggDone"));
        }
        else
        {
            actions.ShowNotice(L10n.T("St.Egg" + _authorClicks.ToString(CultureInfo.InvariantCulture)));
        }
    }

    private void ExportLanguages()
    {
        if (_languageFilesBusy) return;
        string? dir = NativeDialogs.BrowseFolder(actions.OwnerWindow.Handle, L10n.T("Exp.ExportLang"));
        if (dir == null) return;
        RunLanguageOperation(() =>
        {
            bool ok = L10n.ExportBuiltinLanguages(dir);
            return () =>
            {
                if (ok) ShellOpen.Folder(dir);
                actions.ShowNotice(L10n.T(ok ? "Exp.LangExportDone" : "Exp.LangExportFail"));
            };
        }, "Exp.LangExportFail");
    }

    private void ImportLanguage()
    {
        if (!_languageFilesBusy)
            ImportLanguages(NativeDialogs.OpenMultiple(actions.OwnerWindow.Handle, "JSON (*.json)|*.json", L10n.T("Exp.ImportLang")));
    }

    private void ImportLanguages(string[] paths)
    {
        if (_languageFilesBusy || paths.Length == 0) return;
        RunLanguageOperation(() =>
        {
            int ok = 0, lastCoverage = 100;
            string? last = null;
            foreach (string path in paths)
            {
                if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                var result = L10n.ImportLanguageFile(path);
                if (!result.Ok) continue;
                ok++;
                last = result.Code;
                lastCoverage = result.CoveragePct;
            }
            return () =>
            {
                if (last == null) { actions.ShowNotice(L10n.T("Exp.LangImportFail")); return; }
                actions.Config.Language = last;
                if (!actions.CommitSettings(notify: true)) return;
                L10n.Instance.ApplyImportedLanguage(last);
                actions.RefreshAll();
                string message = paths.Length == 1 && lastCoverage < 80
                    ? string.Format(L10n.T("Exp.LangCoverageLow"), lastCoverage)
                    : ok < paths.Length ? string.Format(L10n.T("Exp.LangImportPartial"), ok, paths.Length - ok)
                    : L10n.T("Exp.LangImportDone");
                actions.ShowNotice(message);
            };
        }, "Exp.LangImportFail");
    }

    private void RestoreLanguages()
    {
        RunLanguageOperation(async () =>
        {
            var res = await L10n.RestoreBuiltinLanguagesAsync().ConfigureAwait(false);
            return () =>
            {
                if (res.Restored > 0)
                {
                    L10n.Instance.ApplyImportedLanguage(actions.Config.Language);
                    actions.RefreshAll();
                    actions.ShowNotice(string.Format(L10n.T(res.Ok ? "Exp.LangRestored" : "Exp.LangRestorePartial"), res.Restored));
                }
                else actions.ShowNotice(L10n.T(res.Ok ? "Exp.LangNoOverride" : "Exp.LangRestoreFail"));
            };
        }, "Exp.LangRestoreFail");
    }

    private void RunLanguageOperation(Func<Action> work, string errorKey) =>
        RunLanguageOperation(() => Task.Run(work), errorKey);

    private async void RunLanguageOperation(Func<Task<Action>> work, string errorKey)
    {
        if (_languageFilesBusy) return;
        _languageFilesBusy = true;
        actions.Invalidate();
        Action done;
        try { done = await work().ConfigureAwait(false); }
        catch (Exception e)
        {
            ExceptionDiagnostics.Record("Native.LanguageFiles", e);
            done = () => actions.ShowNotice(L10n.T(errorKey));
        }
        actions.Host.TryPost(() =>
        {
            _languageFilesBusy = false;
            if (_disposed) return;
            done();
            actions.Invalidate();
        });
    }

    private void OnUpdatesChanged(string? notes)
    {
        if (_disposed) return;
        actions.Host.TryPost(() =>
        {
            if (_disposed) return;
            if (notes != null) _updateNotes = notes;
            actions.Invalidate();
        });
    }

    private void CheckForUpdates()
    {
        var updates = actions.Host.Updates;
        if (updates.IsPackaged)
        {
            OpenUrl(BuildIdentity.Edition == "Lite"
                ? "ms-windows-store://updates"
                : "ms-windows-store://pdp/?ProductId=9NQZGRTPM1NT");
            return;
        }
        _ = updates.CheckAsync(true);
    }

    private async void InstallReadyUpdate()
    {
        if (!NativeDialogs.Confirm(actions.OwnerWindow.Handle, L10n.T("Upd.Title"), L10n.T("Upd.InstallConfirm")))
            return;
        try
        {
            if (await actions.Host.Updates.InstallAsync()) actions.Host.ExitForUpdate();
        }
        catch (Exception ex)
        {
            ExceptionDiagnostics.Record("SettingsPageView.InstallUpdate", ex);
            if (!_disposed)
                actions.Host.TryPost(() => actions.ShowNotice(L10n.T("Upd.Failed")));
        }
    }

    private async Task SyncStoreAutoStartAsync(int version)
    {
        try
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063)) throw new PlatformNotSupportedException();
            var task = await StoreStartup.GetHandleAsync();
            if (_disposed || _autoStartBusy || version != _autoStartSyncVersion) return;
            int state = task.State;
            bool enabled = state is 2 or 4;
            if (actions.Config.AutoStartStore != enabled)
            {
                actions.Config.AutoStartStore = enabled;
                actions.CommitSettings(notify: true);
            }
            actions.Invalidate();
        }
        catch
        {
            if (!_disposed && !_autoStartBusy && version == _autoStartSyncVersion)
                actions.ShowNotice(L10n.T("St.AutoStartFail"));
        }
    }

    private async void ToggleAutoStart(bool enable)
    {
        bool packaged = actions.Host.EnvironmentInfo.IsPackaged;
        _autoStartBusy = true;
        ++_autoStartSyncVersion;
        actions.Invalidate();
        try
        {
            if (packaged)
            {
                if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063)) throw new PlatformNotSupportedException();
                var task = await StoreStartup.GetHandleAsync();
                int state = enable ? await task.RequestEnableAsync() : task.State;
                if (!enable)
                {
                    task.Disable();
                    state = task.State;
                }
                bool enabled = state is 2 or 4;
                actions.Config.AutoStartStore = enabled;
                actions.CommitSettings(notify: true);
                if (enable && !enabled)
                {
                    string key = state == 1 ? "St.AutoStartDisabledByUser"
                        : state == 3 ? "St.AutoStartDisabledByPolicy"
                        : "St.AutoStartFail";
                    actions.ShowNotice(L10n.T(key));
                }
            }
            else
            {
                actions.Host.SetAutoStart(enable);
                actions.Config.AutoStart = actions.Host.AutoStartEnabled;
                actions.CommitSettings(notify: true);
            }
        }
        catch
        {
            if (!_disposed) actions.ShowNotice(L10n.T("St.AutoStartFail"));
        }
        finally
        {
            _autoStartBusy = false;
            if (!_disposed) actions.Invalidate();
        }
    }

    private async void CleanAutoStart()
    {
        if (_autoStartBusy) return;
        _autoStartBusy = true;
        ++_autoStartSyncVersion;
        actions.Invalidate();
        try
        {
            if (actions.Host.EnvironmentInfo.IsPackaged)
            {
                if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063)) throw new PlatformNotSupportedException();
                var task = await StoreStartup.GetHandleAsync();
                task.Disable();
                actions.Config.AutoStartStore = task.State is 2 or 4;
            }
            else
            {
                actions.Host.SetAutoStart(false);
                actions.Config.AutoStart = false;
            }
            if (!actions.CommitSettings(notify: true)) return;
            if (!_disposed) actions.ShowNotice(L10n.T("St.CleanAutoStartDone"));
        }
        catch
        {
            if (!_disposed) actions.ShowNotice(L10n.T("St.CleanAutoStartFail"));
        }
        finally
        {
            _autoStartBusy = false;
            if (!_disposed) actions.Invalidate();
        }
    }

    private void ExportDiagnosticLog()
    {
        string? path = NativeDialogs.Save(
            actions.OwnerWindow.Handle,
            "Log (*.log)|*.log|Text (*.txt)|*.txt",
            "log",
            L10n.T("Diag.ExportLog"));
        if (string.IsNullOrWhiteSpace(path)) return;
        string runtimeSummary = AudioDiagnostics.FormatRuntimeSummary();
        _ = Task.Run(() =>
        {
            try
            {
                ExceptionDiagnostics.ExportDiagnostics(path, runtimeSummary);
                actions.Host.TryPost(() => { if (!_disposed) actions.ShowNotice(L10n.T("Diag.ExportSuccess")); });
            }
            catch (Exception error)
            {
                ExceptionDiagnostics.Record("Settings.ExportDiagnostics", error);
                actions.Host.TryPost(() => { if (!_disposed) actions.ShowNotice(L10n.T("Diag.ExportFailed")); });
            }
        });
    }

    private void ShowLicense()
    {
        try
        {
            var text = new StringBuilder("SonicRoute\r\nCopyright (c) 2026 kunkunkunQoQ\r\nGPL-3.0-only\r\n\r\n");
            void Append(System.Reflection.Assembly assembly, string resource)
            {
                using var stream = assembly.GetManifestResourceStream(resource) ?? throw new InvalidDataException(resource);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                text.AppendLine(reader.ReadToEnd()).AppendLine();
            }
            var product = typeof(SettingsPageView).Assembly;
            Append(product, "SonicRoute.License");
            Append(product, "SonicRoute.Licenses.Runtime");
#if SONICROUTE_PHONE
            text.AppendLine("QRCoder");
            Append(product, "SonicRoute.Licenses.QRCoder");
            Append(product, "SonicRoute.Licenses.Drawing");
            var audio = typeof(AndroidAudioManager).Assembly;
            text.AppendLine("Concentus / Opus");
            Append(audio, "SonicRoute.Licenses.Concentus");
            text.AppendLine("Bouncy Castle / ADB pairing TLS");
            Append(audio, "SonicRoute.Licenses.BouncyCastle");
            Append(audio, "SonicRoute.AirPlay.PlayFair.NOTICE.md");
            Append(audio, "SonicRoute.AirPlay.PlayFair.LICENSE-MIT.txt");
            Append(audio, "SonicRoute.AirPlay.AacEld.NOTICE.md");
            Append(audio, "SonicRoute.AirPlay.AacEld.FFmpeg-LGPL-2.1.txt");
#endif
            actions.ShowProjectLicense(text.ToString());
        }
        catch (Exception error) { ExceptionDiagnostics.Record("Settings.License", error); actions.ShowNotice(error.Message); }
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    private List<AudioDeviceInfo> BuildDeviceList(Endpoint[] endpoints, Flow flow, bool includeSystemDefault)
    {
        var list = new List<AudioDeviceInfo>(endpoints.Length + 1);
        if (includeSystemDefault)
        {
            list.Add(new AudioDeviceInfo
            {
                Id = flow == Flow.Render ? AudioService.SystemDefaultDeviceId : AudioService.SystemDefaultInputDeviceId,
                DisplayName = L10n.T(flow == Flow.Render ? "Dev.SystemDefaultOut" : "Dev.SystemDefaultIn"),
                Flow = (SonicRoute.Core.Interop.EDataFlow)flow
            });
        }
        foreach (var e in endpoints)
        {
            list.Add(new AudioDeviceInfo { Id = e.Id, DisplayName = e.Name, Flow = (SonicRoute.Core.Interop.EDataFlow)flow });
        }
        return list;
    }

    private string GetDeviceTitle(AudioDeviceInfo device, string original) =>
        actions.Config.DeviceNames.TryGetValue(device.Id, out var custom) && !string.IsNullOrWhiteSpace(custom)
            ? custom
            : string.IsNullOrWhiteSpace(original) ? L10n.T("Dev.Unknown") : original;

    private static (string Title, string Detail) SplitDeviceName(AudioDeviceInfo device)
    {
        string full = device.DisplayName ?? "";
        int split = full.IndexOf(" (", StringComparison.Ordinal);
        if (split > 0 && full.EndsWith(")", StringComparison.Ordinal))
            return (full[..split], full.Substring(split + 2, full.Length - split - 3));
        return (full, "");
    }

    private static UiIcon DeviceIcon(AudioDeviceInfo device)
    {
#if SONICROUTE_PHONE
        if (device.Id.StartsWith(ExternalAudioBridge.AirPlaySourcePrefix, StringComparison.Ordinal)) return UiIcon.AirPlay;
        if (AndroidOutputIdentity.IsPhoneOutput(device.Id)) return UiIcon.Phone;
#endif
        string full = device.DisplayName ?? "";
        if (device.Flow == EDataFlow.eCapture) return UiIcon.Microphone;
        if (device.Id == AudioService.SystemDefaultDeviceId || full.Contains("HDMI", StringComparison.OrdinalIgnoreCase))
            return UiIcon.Monitor;
        if (full.Contains("head", StringComparison.OrdinalIgnoreCase) || full.Contains("耳机") || full.Contains("耳機") || full.Contains("蓝牙"))
            return UiIcon.Headphones;
        return UiIcon.Speaker;
    }

}
