using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Ui;
#if SONICROUTE_HOLIDAYS
using SonicRoute.Native.Ui.Holidays;
#endif

namespace SonicRoute.Native.Product.Views;

/// <summary>
/// Non-modal frameless Direct2D Execution History viewer (Plan A: frosted master-detail).
/// Reuses SonicRoute's native theme, InlineEditHost search, UiSegmentedSwitch filters, and UiScrollState.
/// Zero background polling; refreshes on open, manual Refresh, Clear, or RefreshHistoryIfOpen().
/// </summary>
internal sealed class HistoryWindow : LayeredWindow
{
    private const float TitleBarH = 40f;
    private const float CaptionButtonsZoneW = 142f;
    private const float NarrowBreakpoint = 600f;
    private const string SearchTag = "hist.search";
    private const string ListScrollId = "hist.list.scroll";
    private const string DetailScrollId = "hist.detail.scroll";

    private readonly IViewHostActions _actions;
    private readonly LayeredWindow _owner;
    private readonly UiHitMap _hit = new();
    private readonly InlineEditHost _inlineEdit = new();
    private readonly UiScrollState _listScroll = new();
    private readonly UiScrollState _detailScroll = new();
    private readonly UiSegmentedSwitchMotion _switches = new();
    private readonly Dictionary<string, Action> _clicks = new(StringComparer.Ordinal);
    private readonly List<ExecutionHistoryEntry> _filtered = new();

    private UiThemePalette _theme;
    private IReadOnlyList<ExecutionHistoryEntry> _entries = [];
    private CancellationTokenSource? _read;
    private IDisposable? _noticeTimer;
    private string? _noticeText;
    private string? _readErrorKey;
    private string? _selectedKey;
    private string _searchText = "";
    private int _statusFilter; // 0 = All, 1 = Success, 2 = Issues
    private bool _narrowDetailOpen;
    private bool _loading;
    private bool _clearing;

    private UiRect _searchRect;
    private UiRect _listViewport;
    private UiRect _detailViewport;
    private float _listRowStride = 60f;

    internal bool IsOpen => Handle != 0 && !IsDisposed;

    private HistoryWindow(IViewHostActions actions)
        : base(900f, 560f, 480f, 360f)
    {
        _actions = actions;
        _owner = actions.OwnerWindow;
        _theme = actions.Theme;

        Resizable = true;
        DestroyOnClose = true;
        ShowInTaskbar = false;
        ToolWindow = false;
        OwnerHandle = _owner.Handle;

        _inlineEdit.TextChanged += OnSearchTextChanged;
        _inlineEdit.Committed += OnSearchCommitted;
    }

    internal static HistoryWindow Open(IViewHostActions actions)
    {
        var window = new HistoryWindow(actions);
        window.ShowCentered();
        window.Refresh();
        return window;
    }

    private void ShowCentered()
    {
        GetMonitorWorkAreaForWindow(_owner.Handle, out int l, out int t, out int r, out int b, out uint dpi);
        float scale = dpi / 96f;
        int w = Math.Min(Math.Max(1, r - l), (int)MathF.Round(WidthDip * scale));
        int h = Math.Min(Math.Max(1, b - t), (int)MathF.Round(HeightDip * scale));
        int x = Math.Clamp(_owner.LeftPx + (_owner.WidthPx - w) / 2, l, Math.Max(l, r - w));
        int y = Math.Clamp(_owner.TopPx + (_owner.HeightPx - h) / 2, t, Math.Max(t, b - h));
        SetBoundsPx(x, y, w / scale, h / scale);
        Show(activate: true);
    }

    internal void Activate()
    {
        if (!IsOpen) return;
        if (!IsVisible) Show(activate: true);
        else RequestFocus();
    }

    internal void Close()
    {
        if (Handle != 0) CloseWindow();
    }

    internal override void ApplyTheme(UiThemePalette theme)
    {
        _theme = theme;
        if (_inlineEdit.IsOpen)
            _inlineEdit.SetTheme(_theme.SurfaceBg, _theme.TextPrimary);
        if (IsVisible) Invalidate();
    }

    protected override UiHitMap InputMap => _hit;
    protected override InlineEditHost ActiveEditor => _inlineEdit;
    protected override string GetWindowTitle() => L10n.T("History.Title");

    protected override int HitTestNonClient(float xDip, float yDip) =>
        yDip < TitleBarH && xDip < WidthDip - CaptionButtonsZoneW ? 2 /* HTCAPTION */ : 1;

    protected override void OnDpiChanged(uint newDpi) => Invalidate();

    protected override void OnWindowStateChanged(bool minimized, bool maximized)
    {
        if (!minimized) ApplyTheme(UiThemePalette.Resolve(_actions.Config));
    }

    protected override bool HasAnimatedPanelContent => _switches.Running;

    protected override bool AdvancePanelContent(long now) => _switches.Advance(now);

    protected override void OnAnimationSettingsChanged()
    {
        if (!ClientAreaAnimationsEnabled())
        {
            _switches.Finish();
            if (IsVisible) Invalidate();
        }
    }

    protected override void OnResized(float widthDip, float heightDip)
    {
        if (widthDip >= NarrowBreakpoint) _narrowDetailOpen = false;
    }

    protected override void OnCaptureLost()
    {
        _listScroll.EndDrag();
        _detailScroll.EndDrag();
        _hit.ActiveId = null;
        Invalidate();
    }

    protected override void OnPointerLeave()
    {
        _hit.ClearHover();
        SetCursorKind(UiCursorKind.Arrow);
        Invalidate();
    }

    private void CancelRead()
    {
        if (_read is not { } request) return;
        lock (request)
        {
            if (Interlocked.CompareExchange(ref _read, null, request) == request) request.Cancel();
        }
    }

    internal async void Refresh()
    {
        if (!IsOpen) return;
        CancelRead();
        var store = AutoRuleService.GetHistoryStore();
        if (store == null)
        {
            _loading = false;
            ApplyEntries([], null);
            return;
        }
        var request = _read = new CancellationTokenSource();
        var token = request.Token;
        _loading = true;
        Invalidate();

        IReadOnlyList<ExecutionHistoryEntry> rows = [];
        string? errorKey = null;
        try
        {
            rows = await Task.Run(async () =>
            {
                await store.WhenIdleAsync().WaitAsync(token).ConfigureAwait(false);
                return await store.ReadRecentAsync(token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
            if (store.LastError != null) errorKey = "History.ReadError";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch { errorKey = "History.ReadError"; }

        if (!_actions.Host.PostContinuation(() =>
        {
            try
            {
                if (_read != request || !IsOpen) return;
                _read = null;
                _loading = false;
                ApplyEntries(rows, errorKey);
            }
            finally { request.Dispose(); }
        }))
        {
            lock (request)
            {
                Interlocked.CompareExchange(ref _read, null, request);
                request.Dispose();
            }
        }
    }

    private void ClearHistory()
    {
        var store = AutoRuleService.GetHistoryStore();
        if (store == null || _clearing) return;
        CloseSearchEdit(commit: false);
        _clearing = true;
        Invalidate();
        _ = Task.Run(async () =>
        {
            bool ok = await store.ClearAsync().ConfigureAwait(false);
            _actions.Host.TryPost(() =>
            {
                _clearing = false;
                if (!IsOpen) return;
                if (ok)
                {
                    _searchText = "";
                    _statusFilter = 0;
                    _narrowDetailOpen = false;
                    ApplyEntries([], null);
                    ShowLocalNotice(L10n.T("History.Cleared"));
                }
                else
                {
                    ShowLocalNotice(L10n.T("History.ReadError"));
                    Invalidate();
                }
            });
        });
    }

    private void ApplyEntries(IReadOnlyList<ExecutionHistoryEntry> rows, string? errorKey)
    {
        bool wasAtTop = _entries.Count == 0 || (_selectedKey != null && EntryKey(_entries[0]) == _selectedKey);
        string? previousTopKey = _entries.Count > 0 ? EntryKey(_entries[0]) : null;
        _entries = rows;
        _readErrorKey = errorKey;

        if (_entries.Count == 0)
        {
            CloseSearchEdit(commit: false);
            _selectedKey = null;
            _narrowDetailOpen = false;
        }
        else if (wasAtTop && EntryKey(_entries[0]) != previousTopKey)
        {
            _selectedKey = EntryKey(_entries[0]);
            _listScroll.Offset = 0f;
            _detailScroll.Offset = 0f;
        }

        RebuildFiltered(preserveSelection: true);
        Invalidate();
    }

    private void RebuildFiltered(bool preserveSelection)
    {
        _filtered.Clear();
        string q = _searchText.Trim();
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (_statusFilter == 1 && !IsSuccessStatus(e.Status)) continue;
            if (_statusFilter == 2 && IsSuccessStatus(e.Status)) continue;
            if (q.Length > 0 && !MatchesQuery(e, q)) continue;
            _filtered.Add(e);
        }

        if (_filtered.Count == 0)
        {
            _selectedKey = null;
            _narrowDetailOpen = false;
            return;
        }

        if (!preserveSelection || _selectedKey == null || !_filtered.Any(e => EntryKey(e) == _selectedKey))
        {
            _selectedKey = EntryKey(_filtered[0]);
            _detailScroll.Offset = 0f;
        }
    }

    private bool MatchesQuery(ExecutionHistoryEntry e, string query)
    {
        if (ContainsIgnoreCase(e.RuleName, query)) return true;
        if (ContainsIgnoreCase(SourceLabel(e.Source), query)) return true;
        if (ContainsIgnoreCase(StatusLabel(e.Status), query)) return true;
        for (int i = 0; i < e.Steps.Count; i++)
        {
            var s = e.Steps[i];
            if (ContainsIgnoreCase(StepActionLabel(s), query)) return true;
            if (s.TargetApp.Length > 0 && ContainsIgnoreCase(FormatApp(s.TargetApp), query)) return true;
            if (!string.IsNullOrEmpty(s.TargetDeviceName) && ContainsIgnoreCase(s.TargetDeviceName, query)) return true;
            if (!string.IsNullOrEmpty(s.TargetRuleName) && ContainsIgnoreCase(s.TargetRuleName, query)) return true;
            if (s.Reason.Length > 0 && ContainsIgnoreCase(ReasonLabel(s.Reason), query)) return true;
        }
        return false;
    }

    private static bool ContainsIgnoreCase(string? text, string query) =>
        !string.IsNullOrEmpty(text) && text.Contains(query, StringComparison.OrdinalIgnoreCase);

    private int SelectedFilteredIndex()
    {
        if (_selectedKey == null) return _filtered.Count > 0 ? 0 : -1;
        for (int i = 0; i < _filtered.Count; i++)
            if (EntryKey(_filtered[i]) == _selectedKey) return i;
        return _filtered.Count > 0 ? 0 : -1;
    }

    private ExecutionHistoryEntry? SelectedEntry()
    {
        int idx = SelectedFilteredIndex();
        return (uint)idx < (uint)_filtered.Count ? _filtered[idx] : null;
    }

    private void SelectEntryAt(int index, bool openNarrowDetail = false, bool ensureVisible = false)
    {
        if ((uint)index >= (uint)_filtered.Count) return;
        string key = EntryKey(_filtered[index]);
        bool changed = key != _selectedKey;
        _selectedKey = key;
        if (changed) _detailScroll.Offset = 0f;
        if (openNarrowDetail && WidthDip < NarrowBreakpoint) _narrowDetailOpen = true;
        if (ensureVisible)
        {
            float top = 8f + index * _listRowStride;
            _listScroll.EnsureVisible(top, top + _listRowStride - 4f, 8f);
        }
        Invalidate();
    }

    private void CopySelectedDetail()
    {
        var entry = SelectedEntry();
        if (entry == null) return;
        bool ok = NativeTextClipboard.TryWrite(Handle, FormatHistory(entry));
        ShowLocalNotice(L10n.T(ok ? "History.Copied" : "History.CopyFailed"));
    }

    private void ShowLocalNotice(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _noticeText = message;
        _noticeTimer?.Dispose();
        _noticeTimer = _actions.Host.ScheduleOnce(TimeSpan.FromSeconds(2.4), () =>
        {
            _noticeTimer = null;
            _noticeText = null;
            if (IsOpen && IsVisible) Invalidate();
        });
        if (IsVisible) Invalidate();
    }

    private void StartSearchEdit()
    {
        if (Handle == 0 || !IsVisible || _searchRect.IsEmpty) return;
        _inlineEdit.Open(
            this,
            SearchTag,
            _searchText,
            _searchRect,
            12f,
            _theme.SurfaceBg,
            _theme.TextPrimary,
            minWidthPx: 24,
            minHeightPx: 20);
        Invalidate();
    }

    private void CloseSearchEdit(bool commit)
    {
        if (_inlineEdit.IsOpen)
        {
            _inlineEdit.Close(commit, viaEnter: false);
            Invalidate();
        }
    }

    private void OnSearchTextChanged(string tag, string text)
    {
        if (tag != SearchTag) return;
        _searchText = text;
        _listScroll.Offset = 0f;
        RebuildFiltered(preserveSelection: true);
        Invalidate();
    }

    private void OnSearchCommitted(string tag, string text, bool viaEnter)
    {
        if (tag != SearchTag) return;
        _searchText = text;
        RebuildFiltered(preserveSelection: true);
        Invalidate();
    }

    // ==================== Rendering ====================

    protected override void OnRender(D2dTarget g, float width, float height)
    {
        _hit.Clear();
        _clicks.Clear();
        _switches.BeginRender();
        _searchRect = default;
        _listViewport = default;
        _detailViewport = default;

        var t = _theme;
        bool maximized = IsMaximized;
        float baseRadius = maximized ? 0f : UiMetrics.MainCornerRadius;
        bool acrylic = ApplyAcrylic(t, baseRadius);
        float radius = AlignAcrylicRadius(baseRadius, acrylic);
        var windowRect = new UiRect(0f, 0f, width, height);

        nint layer = 0;
        if (radius > 0f) layer = g.PushRoundedLayer(windowRect, radius);

        // Keep window cleanly legible even if user sets very low main-window opacity
        byte bgAlpha = (byte)Math.Clamp(Math.Max((int)t.WindowBgAlpha.A, 238), 238, 255);
        g.FillRect(windowRect, acrylic ? t.WindowBg.WithAlphaFraction(t.PopupAcrylicOpacity) : t.WindowBg.WithAlpha(bgAlpha));
        if (acrylic) g.FillAcrylicNoise(windowRect, 0f, t.IsDark);
        g.SetCustomBackdrop(acrylic, t);
#if SONICROUTE_HOLIDAYS
        HolidayEffectHost.RenderCompanionBackdrop(g, _actions.Config, t, windowRect, radius);
#endif

        RenderTitleBar(g, t, width);

        float curY = TitleBarH;
        if (_entries.Count > 0)
        {
            curY = RenderToolbar(g, t, width, curY);
        }

        var bodyRect = new UiRect(0f, curY, width, MathF.Max(1f, height - curY));
        if (_entries.Count == 0)
        {
            RenderEmptyState(g, t, bodyRect, isFiltered: false);
        }
        else if (_filtered.Count == 0)
        {
            RenderEmptyState(g, t, bodyRect, isFiltered: true);
        }
        else if (width < NarrowBreakpoint)
        {
            if (_narrowDetailOpen && SelectedEntry() is { } selected)
                RenderDetailPane(g, t, bodyRect, selected, showBackButton: true);
            else
                RenderListPane(g, t, bodyRect, narrowMode: true);
        }
        else
        {
            float listW = MathF.Round(Math.Clamp(width * 0.37f, 236f, 340f));
            var listRect = new UiRect(bodyRect.X, bodyRect.Y, listW, bodyRect.Height);
            var detailRect = new UiRect(listRect.Right, bodyRect.Y, MathF.Max(1f, bodyRect.Width - listW), bodyRect.Height);
            RenderListPane(g, t, listRect, narrowMode: false);
            g.DrawLine(listRect.Right - 0.5f, bodyRect.Y, listRect.Right - 0.5f, bodyRect.Bottom, t.Border.WithAlphaFraction(0.65f), 1f, roundCaps: false);
            if (SelectedEntry() is { } selected)
                RenderDetailPane(g, t, detailRect, selected, showBackButton: false);
        }

        if (!string.IsNullOrEmpty(_noticeText))
            RenderNoticeToast(g, t, width, height, _noticeText);

#if SONICROUTE_HOLIDAYS
        HolidayEffectHost.RenderCompanionForeground(g, _actions.Config, t, windowRect, radius, alreadyClipped: layer != 0);
#endif
        if (layer != 0) g.PopRoundedLayer(layer);
        if (acrylic)
        {
            DrawAcrylicInnerRim(g, t, windowRect, radius);
            g.DrawRoundedRect(windowRect, radius, t.Border, 1f);
        }
        else
            g.DrawRoundedRect(new UiRect(0.5f, 0.5f, width - 1f, height - 1f), radius, t.Border, 1f);
        if (_switches.Running) RequestAnimationFrame();
    }

    private void RenderTitleBar(D2dTarget g, UiThemePalette t, float width)
    {
        float x = 14f;
        var iconBox = new UiRect(x, (TitleBarH - 24f) * 0.5f, 24f, 24f);
        g.FillRoundedRect(iconBox, 6f, t.Accent.WithAlphaFraction(t.IsDark ? 0.16f : 0.12f));
        g.DrawIcon(UiIcon.History, iconBox.Deflate(4.5f), t.Accent, 1.8f);
        x = iconBox.Right + 9f;

        string title = L10n.T("History.Title");
        int limitMb = Math.Clamp(_actions.Config.ExecutionHistoryLimitMb, 1, 64);
        string meta = _entries.Count > 0 ? $"{_entries.Count} · {limitMb} MB" : $"{limitMb} MB";
        float metaW = MeasureTextW(meta, 11f, 500) + 16f;
        float rightBound = width - CaptionButtonsZoneW - 8f;
        float fullTitleW = MeasureTextW(title, 13.5f, 600);
        bool showMeta = x + fullTitleW + 10f + metaW <= rightBound;
        float titleW = MathF.Min(fullTitleW, MathF.Max(80f, rightBound - x - (showMeta ? metaW + 10f : 0f)));
        g.DrawText(title, new UiRect(x, 0f, titleW + 4f, TitleBarH), t.TextPrimary, 13.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        x += titleW + 10f;

        if (showMeta)
        {
            var pill = new UiRect(x, (TitleBarH - 20f) * 0.5f, metaW, 20f);
            UiPrimitives.DrawBadge(g, t, pill, meta, t.SurfaceAlt, t.TextSecondary, t.Border.WithAlphaFraction(0.6f), 11f);
        }

        // Caption buttons (Minimize, Maximize/Restore, Close)
        const float btnW = 42f, btnH = 30f;
        float btnY = (TitleBarH - btnH) * 0.5f;
        float closeX = width - 8f - btnW;
        float maxX = closeX - btnW;
        float minX = maxX - btnW;

        DrawCaptionButton(g, t, "hist.win.min", new UiRect(minX, btnY, btnW, btnH), UiIcon.Minimize, false, L10n.T("Window.Minimize"), MinimizeWindow);
        DrawCaptionButton(g, t, "hist.win.max", new UiRect(maxX, btnY, btnW, btnH), IsMaximized ? UiIcon.Restore : UiIcon.Maximize, false,
            L10n.T(IsMaximized ? "Window.Restore" : "Window.Maximize"), ToggleMaximize);
        DrawCaptionButton(g, t, "hist.win.close", new UiRect(closeX, btnY, btnW, btnH), UiIcon.Close, true, L10n.T("Window.Close"), CloseWindow);

        g.DrawLine(0f, TitleBarH - 0.5f, width, TitleBarH - 0.5f, t.Border.WithAlphaFraction(0.55f), 1f, roundCaps: false);
    }

    private void DrawCaptionButton(D2dTarget g, UiThemePalette t, string id, UiRect rect, UiIcon icon, bool isClose, string tooltip, Action onClick)
    {
        _hit.Add(id, rect, UiCursorKind.Hand, tooltip);
        _clicks[id] = onClick;
        bool hot = _hit.IsHover(id);
        bool down = _hit.IsActive(id);
        if (hot)
        {
            UiColor bg = isClose ? UiColor.FromRgb(0xE8, 0x11, 0x23) : t.NavHover;
            if (down) bg = bg.WithAlphaFraction(0.75f);
            g.FillRoundedRect(rect, 7f, bg);
        }
        UiColor fg = (hot && isClose) ? UiColor.White : hot ? t.TextPrimary : t.TextSecondary;
        if (down && !isClose) fg = fg.WithAlphaFraction(0.7f);
        var box = new UiRect(rect.CenterX - 5.5f, rect.CenterY - 5.5f, 11f, 11f);
        g.DrawIcon(icon, box, fg, 1.5f);
    }

    private float RenderToolbar(D2dTarget g, UiThemePalette t, float width, float y)
    {
        const float padX = 14f;
        const float padY = 8f;
        const float rowH = 30f;
        float innerW = MathF.Max(120f, width - padX * 2f);

        int okCount = 0;
        for (int i = 0; i < _entries.Count; i++)
            if (IsSuccessStatus(_entries[i].Status)) okCount++;
        int issueCount = _entries.Count - okCount;

        ReadOnlySpan<UiTextSegment> segs =
        [
            new("hist.flt.0", $"{L10n.T("History.FilterAll")} {_entries.Count}"),
            new("hist.flt.1", $"{L10n.T("History.Status.success")} {okCount}"),
            new("hist.flt.2", $"{L10n.T("History.FilterIssues")} {issueCount}")
        ];
        Span<float> segWidths = stackalloc float[3];
        float segW = UiSegmentedSwitch.MeasureTextSegments(segs, segWidths, 11.5f, 16f, 44f);

        bool compactActions = width < 680f;
        string refreshLbl = L10n.T("History.Refresh");
        string clearLbl = L10n.T("History.ClearShort");
        float refreshW = compactActions ? 32f : MathF.Max(68f, MeasureTextW(refreshLbl, 12f, 400) + 42f);
        float clearW = compactActions ? 32f : MathF.Max(68f, MeasureTextW(clearLbl, 12f, 400) + 42f);
        float actionsW = refreshW + 6f + clearW;

        float remainingForSearch = innerW - segW - actionsW - 20f;
        bool wrapSearch = remainingForSearch < 140f;

        float row1Y = y + padY;
        var segRect = new UiRect(padX, row1Y, MathF.Min(segW, innerW - actionsW - 8f), rowH);
        UiSegmentedSwitch.DrawTextSegments(g, t, _hit, segRect, segs, segWidths, _statusFilter, enabled: true, fontSize: 11.5f, motion: _switches);
        _clicks["hist.flt.0"] = () => SetStatusFilter(0);
        _clicks["hist.flt.1"] = () => SetStatusFilter(1);
        _clicks["hist.flt.2"] = () => SetStatusFilter(2);

        var clearRect = new UiRect(width - padX - clearW, row1Y, clearW, rowH);
        var refreshRect = new UiRect(clearRect.X - 6f - refreshW, row1Y, refreshW, rowH);

        UiPrimitives.DrawSecondaryButton(g, t, _hit, "hist.refresh", refreshRect, compactActions ? "" : refreshLbl,
            enabled: !_loading, fontSize: 12f, icon: UiIcon.Refresh, tooltip: refreshLbl);
        if (!_loading) _clicks["hist.refresh"] = Refresh;

        UiPrimitives.DrawSecondaryButton(g, t, _hit, "hist.clear", clearRect, compactActions ? "" : clearLbl,
            enabled: !_clearing && _entries.Count > 0, fontSize: 12f, icon: UiIcon.Delete, danger: true, tooltip: L10n.T("History.Clear"));
        if (!_clearing && _entries.Count > 0) _clicks["hist.clear"] = ClearHistory;

        float nextY = row1Y + rowH + padY;
        if (wrapSearch)
        {
            _searchRect = new UiRect(padX, row1Y + rowH + 8f, innerW, rowH);
            nextY = _searchRect.Bottom + padY;
        }
        else
        {
            float searchW = MathF.Min(280f, remainingForSearch);
            _searchRect = new UiRect(segRect.Right + 10f, row1Y, searchW, rowH);
        }

        bool searchFocused = _inlineEdit.ActiveTag == SearchTag;
        bool showClearSearch = !searchFocused && _searchText.Length > 0 && _searchRect.Width >= 90f;
        UiPrimitives.DrawTextBox(g, t, _hit, SearchTag, _searchRect, _searchText, L10n.T("History.SearchPlaceholder"),
            focused: searchFocused, fontSize: 12f, search: true, rightPadding: showClearSearch ? 30f : 11f);
        _clicks[SearchTag] = StartSearchEdit;

        if (showClearSearch)
        {
            var clearSearchRect = new UiRect(_searchRect.Right - 26f, _searchRect.Y + 3f, 22f, _searchRect.Height - 6f);
            UiPrimitives.DrawGhostIconButton(g, t, _hit, "hist.search.clear", clearSearchRect, UiIcon.Close, 10.5f, radius: 5f);
            _clicks["hist.search.clear"] = () =>
            {
                _searchText = "";
                _listScroll.Offset = 0f;
                RebuildFiltered(preserveSelection: true);
                Invalidate();
            };
        }

        // Optional inline error banner if read had warnings while entries exist
        if (_readErrorKey != null)
        {
            string err = L10n.T(_readErrorKey);
            float errH = UiPrimitives.MeasureWrappedTextHeight(err, 11.5f, innerW - 36f) + 12f;
            var errRect = new UiRect(padX, nextY, innerW, errH);
            var errInk = StatusInk(t, "failed");
            g.FillRoundedRect(errRect, 7f, errInk.WithAlphaFraction(t.IsDark ? 0.14f : 0.10f));
            g.DrawIcon(UiIcon.Info, new UiRect(errRect.X + 10f, errRect.CenterY - 6.5f, 13f, 13f), errInk, 1.8f);
            g.DrawText(err, errRect.Deflate(30f, 5f, 10f, 5f), errInk, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center, wrap: true, ellipsis: false);
            nextY = errRect.Bottom + 8f;
        }

        g.DrawLine(0f, nextY - 0.5f, width, nextY - 0.5f, t.Border.WithAlphaFraction(0.55f), 1f, roundCaps: false);
        return nextY;
    }

    private void SetStatusFilter(int filter)
    {
        if (_statusFilter == filter) return;
        _statusFilter = filter;
        _listScroll.Offset = 0f;
        _narrowDetailOpen = false;
        RebuildFiltered(preserveSelection: true);
        Invalidate();
    }

    private void RenderEmptyState(D2dTarget g, UiThemePalette t, UiRect area, bool isFiltered)
    {
        float cardW = MathF.Min(420f, MathF.Max(260f, area.Width - 48f));
        float textW = cardW - 48f;
        string heading = isFiltered
            ? L10n.T("History.NoMatches")
            : (_readErrorKey != null ? L10n.T(_readErrorKey) : L10n.T("History.EmptyTitle"));
        string body = isFiltered
            ? ""
            : (_readErrorKey != null ? "" : L10n.T("History.Empty"));

        float headH = UiPrimitives.MeasureWrappedTextHeight(heading, 14f, textW, 600);
        float bodyH = body.Length > 0 ? UiPrimitives.MeasureWrappedTextHeight(body, 12f, textW, 400) + 8f : 0f;
        float cardH = 26f + 46f + 14f + headH + bodyH + 18f + 32f + 24f;
        var cardRect = new UiRect(
            area.CenterX - cardW * 0.5f,
            MathF.Max(area.Y + 20f, area.CenterY - cardH * 0.5f),
            cardW,
            cardH);

        UiPrimitives.DrawCard(g, t, cardRect, 12f);

        float cy = cardRect.Y + 26f;
        UiColor iconTone = !isFiltered && _readErrorKey != null ? StatusInk(t, "failed") : t.Accent;
        var iconCircle = new UiRect(cardRect.CenterX - 23f, cy, 46f, 46f);
        g.FillRoundedRect(iconCircle, 13f, iconTone.WithAlphaFraction(t.IsDark ? 0.15f : 0.11f));
        g.DrawRoundedRect(iconCircle, 13f, iconTone.WithAlphaFraction(0.35f), 1f);
        g.DrawIcon(isFiltered ? UiIcon.Search : UiIcon.History, iconCircle.Deflate(12f), iconTone, 1.8f);
        cy = iconCircle.Bottom + 14f;

        g.DrawText(heading, new UiRect(cardRect.X + 24f, cy, textW, headH + 2f),
            !isFiltered && _readErrorKey != null ? StatusInk(t, "failed") : t.TextPrimary,
            14f, 600, UiTextAlign.Center, UiVertAlign.Top, wrap: true, ellipsis: false);
        cy += headH + 8f;

        if (body.Length > 0)
        {
            g.DrawText(body, new UiRect(cardRect.X + 24f, cy, textW, bodyH),
                t.TextSecondary, 12f, 400, UiTextAlign.Center, UiVertAlign.Top, wrap: true, ellipsis: false);
            cy += bodyH;
        }

        cy += 10f;
        if (isFiltered)
        {
            string resetText = L10n.T("Auto.ResetFilters");
            float btnW = MathF.Max(108f, MeasureTextW(resetText, 12.5f, 500) + 32f);
            var btnRect = new UiRect(cardRect.CenterX - btnW * 0.5f, cy, btnW, 32f);
            UiPrimitives.DrawSecondaryButton(g, t, _hit, "hist.reset.filters", btnRect, resetText, fontSize: 12.5f);
            _clicks["hist.reset.filters"] = () =>
            {
                _searchText = "";
                _statusFilter = 0;
                _listScroll.Offset = 0f;
                RebuildFiltered(preserveSelection: false);
                Invalidate();
            };
        }
        else
        {
            string refText = L10n.T("History.Refresh");
            float btnW = MathF.Max(96f, MeasureTextW(refText, 12.5f, 500) + 46f);
            var btnRect = new UiRect(cardRect.CenterX - btnW * 0.5f, cy, btnW, 32f);
            UiPrimitives.DrawSecondaryButton(g, t, _hit, "hist.empty.refresh", btnRect, refText, enabled: !_loading, fontSize: 12.5f, icon: UiIcon.Refresh);
            if (!_loading) _clicks["hist.empty.refresh"] = Refresh;
        }
    }

    private void RenderListPane(D2dTarget g, UiThemePalette t, UiRect area, bool narrowMode)
    {
        _listViewport = area;
        _listScroll.ViewportHeight = area.Height;

        const float padX = 10f, padTop = 8f, rowH = 56f, rowGap = 4f;
        _listRowStride = rowH + rowGap;
        float totalH = padTop + _filtered.Count * _listRowStride + 8f;
        _listScroll.ContentHeight = totalH;
        _listScroll.Clamp();

        bool hasScroll = _listScroll.MaxOffset > 0.5f;
        float itemW = MathF.Max(120f, area.Width - padX * 2f - (hasScroll ? UiMetrics.ScrollBarWidth - 2f : 0f));
        DateTime today = DateTime.Today;

        g.PushClip(area);
        _hit.PushClip(area);

        for (int i = 0; i < _filtered.Count; i++)
        {
            float rowY = area.Y + padTop + i * _listRowStride - _listScroll.Offset;
            if (rowY + rowH < area.Y) continue;
            if (rowY > area.Bottom) break;

            var entry = _filtered[i];
            var rowRect = new UiRect(area.X + padX, rowY, itemW, rowH);
            string rowId = $"hist.row.{i}";
            bool selected = !narrowMode && EntryKey(entry) == _selectedKey;
            bool hovered = _hit.IsHover(rowId);

            if (selected)
            {
                g.FillRoundedRect(rowRect, 8f, t.NavSelected);
                g.DrawRoundedRect(rowRect, 8f, t.Accent.WithAlphaFraction(t.IsDark ? 0.52f : 0.42f), 1f);
            }
            else if (hovered)
            {
                g.FillRoundedRect(rowRect, 8f, t.NavHover);
            }

            int stepCount = Math.Max(entry.Steps.Count, entry.TotalSteps);
            string sub = $"{string.Format(L10n.T("History.StepCount"), stepCount)} · {SourceLabel(entry.Source)}";
            string rowTip = $"{entry.RuleName}\n{StatusLabel(entry.Status)} · {SourceLabel(entry.Source)} · {entry.ElapsedMs} ms";
            _hit.Add(rowId, rowRect, UiCursorKind.Hand, rowTip);
            _hit.DescribeControl(rowId, rowRect, $"{entry.RuleName}, {StatusLabel(entry.Status)}", UiAccessibleRole.ListItem, selected, true);
            int captureIdx = i;
            _clicks[rowId] = () => SelectEntryAt(captureIdx, openNarrowDetail: narrowMode);

            UiColor dotCol = StatusDot(entry.Status);
            float dotCx = rowRect.X + 14f;
            float dotCy = rowRect.Y + 19f;
            g.FillEllipse(dotCx, dotCy, 6.5f, 6.5f, dotCol.WithAlphaFraction(0.20f));
            g.FillEllipse(dotCx, dotCy, 3.8f, 3.8f, dotCol);

            float textX = rowRect.X + 26f;
            float rightEdge = rowRect.Right - 10f;

            string elapsedStr = $"{entry.ElapsedMs} ms";
            float elapsedW = MeasureTextW(elapsedStr, 11.5f, 400) + 4f;
            float nameW = MathF.Max(40f, rightEdge - elapsedW - 6f - textX);
            g.DrawText(entry.RuleName, new UiRect(textX, rowRect.Y + 9f, nameW, 20f),
                t.TextPrimary, 12.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);
            g.DrawText(elapsedStr, new UiRect(rightEdge - elapsedW, rowRect.Y + 9f, elapsedW, 20f),
                t.TextSecondary, 11.5f, 400, UiTextAlign.Trailing, UiVertAlign.Center);

            DateTime local = entry.StartedUtc.ToLocalTime();
            string timeStr = local.Date == today
                ? local.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                : local.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
            float timeW = MeasureTextW(timeStr, 11f, 400) + 4f;
            float subW = MathF.Max(40f, rightEdge - timeW - 6f - textX);
            g.DrawText(sub, new UiRect(textX, rowRect.Y + 31f, subW, 18f),
                t.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            g.DrawText(timeStr, new UiRect(rightEdge - timeW, rowRect.Y + 31f, timeW, 18f),
                t.TextSecondary.WithAlphaFraction(0.85f), 11f, 400, UiTextAlign.Trailing, UiVertAlign.Center);
        }

        _hit.PopClip();
        g.PopClip();

        _listScroll.Draw(g, t, _hit, ListScrollId, area);
    }

    private void RenderDetailPane(D2dTarget g, UiThemePalette t, UiRect area, ExecutionHistoryEntry entry, bool showBackButton)
    {
        const float padX = 16f;
        float x = area.X + padX;
        float y = area.Y + 12f;
        float contentW = MathF.Max(140f, area.Width - padX * 2f);

        // Narrow drill-down back button
        if (showBackButton)
        {
            string backText = L10n.T("History.BackToList");
            float backW = MathF.Max(82f, MeasureTextW(backText, 12f, 500) + 42f);
            var backRect = new UiRect(x, y, backW, 28f);
            UiPrimitives.DrawSecondaryButton(g, t, _hit, "hist.narrow.back", backRect, backText, fontSize: 12f, icon: UiIcon.CollapseNav);
            _clicks["hist.narrow.back"] = () => { _narrowDetailOpen = false; Invalidate(); };
            y = backRect.Bottom + 10f;
        }

        // Header line 1: Rule name + Copy Detail button
        string copyText = L10n.T("History.CopyDetail");
        float copyW = MathF.Max(86f, MeasureTextW(copyText, 12f, 400) + 42f);
        var copyRect = new UiRect(area.Right - padX - copyW, y, copyW, 30f);
        UiPrimitives.DrawSecondaryButton(g, t, _hit, "hist.copy", copyRect, copyText, fontSize: 12f, icon: UiIcon.Copy, tooltip: copyText);
        _clicks["hist.copy"] = CopySelectedDetail;

        float titleW = MathF.Max(60f, copyRect.X - 10f - x);
        g.DrawText(entry.RuleName, new UiRect(x, y, titleW, 30f), t.TextPrimary, 15f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        y += 34f;

        // Header line 2: Status badge + timestamp + source (auto-wrap when either is wide!)
        string statusText = StatusLabel(entry.Status);
        UiColor statusInk = StatusInk(t, entry.Status);
        UiColor statusBg = statusInk.WithAlphaFraction(t.IsDark ? 0.16f : 0.12f);
        float statusNeedW = MeasureTextW(statusText, 11.5f, 600) + 18f;
        string metaLine = $"{entry.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}  ·  {SourceLabel(entry.Source)}";
        float metaNeedW = MeasureTextW(metaLine, 12f, 400);
        bool metaInline = statusNeedW + 10f + metaNeedW <= contentW;
        float statusW = MathF.Min(contentW, statusNeedW);
        var statusRect = new UiRect(x, y, statusW, 22f);
        UiPrimitives.DrawBadge(g, t, statusRect, statusText, statusBg, statusInk, statusInk.WithAlphaFraction(0.32f), 11.5f);
        if (statusNeedW > contentW) _hit.Add("hist.detail.status.tip", statusRect, UiCursorKind.Arrow, statusText);

        if (metaInline)
        {
            float metaX = statusRect.Right + 10f;
            g.DrawText(metaLine, new UiRect(metaX, y, MathF.Max(20f, area.Right - padX - metaX), 22f),
                t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            y += 28f;
        }
        else
        {
            y += 26f;
            var metaRect = new UiRect(x, y, contentW, 18f);
            g.DrawText(metaLine, metaRect, t.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            if (metaNeedW > contentW) _hit.Add("hist.detail.meta.tip", metaRect, UiCursorKind.Arrow, metaLine);
            y += 22f;
        }

        // Header line 3: Metric pills (Succeeded / Failed / Skipped / Total Elapsed)
        y = DrawMetricPills(g, t, x, y, contentW, entry);
        y += 10f;

        g.DrawLine(area.X, y - 0.5f, area.Right, y - 0.5f, t.Border.WithAlphaFraction(0.55f), 1f, roundCaps: false);

        // Scrollable Step Cards body
        var stepsArea = new UiRect(area.X, y, area.Width, MathF.Max(1f, area.Bottom - y));
        _detailViewport = stepsArea;
        _detailScroll.ViewportHeight = stepsArea.Height;

        float stepInnerW = MathF.Max(140f, stepsArea.Width - padX * 2f - UiMetrics.ScrollBarWidth + 2f);
        float totalH = MeasureStepsTotalHeight(entry, stepInnerW);
        if (totalH <= stepsArea.Height)
        {
            stepInnerW = MathF.Max(140f, stepsArea.Width - padX * 2f);
            totalH = MeasureStepsTotalHeight(entry, stepInnerW);
        }
        _detailScroll.ContentHeight = totalH;
        _detailScroll.Clamp();

        g.PushClip(stepsArea);
        _hit.PushClip(stepsArea);

        float sy = stepsArea.Y + 12f - _detailScroll.Offset;
        for (int i = 0; i < entry.Steps.Count; i++)
        {
            var step = entry.Steps[i];
            float cardH = MeasureStepCardHeight(step, stepInnerW);
            if (sy + cardH >= stepsArea.Y && sy <= stepsArea.Bottom)
                RenderStepCard(g, t, new UiRect(stepsArea.X + padX, sy, stepInnerW, cardH), step);
            sy += cardH + 8f;
        }

        if (entry.TotalSteps > 100)
        {
            string trunc = string.Format(L10n.T("History.StepsTruncated"), entry.TotalSteps - 100);
            float th = UiPrimitives.MeasureWrappedTextHeight(trunc, 11.5f, stepInnerW - 24f, 500) + 14f;
            if (sy + th >= stepsArea.Y && sy <= stepsArea.Bottom)
            {
                var warnInk = StatusInk(t, "skipped");
                var truncRect = new UiRect(stepsArea.X + padX, sy, stepInnerW, th);
                g.FillRoundedRect(truncRect, 8f, warnInk.WithAlphaFraction(t.IsDark ? 0.14f : 0.10f));
                g.DrawRoundedRect(truncRect, 8f, warnInk.WithAlphaFraction(0.32f), 1f);
                g.DrawText(trunc, truncRect.Deflate(12f, 6f), warnInk, 11.5f, 500, UiTextAlign.Leading, UiVertAlign.Center, wrap: true, ellipsis: false);
            }
        }

        _hit.PopClip();
        g.PopClip();

        _detailScroll.Draw(g, t, _hit, DetailScrollId, stepsArea);
    }

    private float DrawMetricPills(D2dTarget g, UiThemePalette t, float x, float y, float maxW, ExecutionHistoryEntry entry)
    {
        var pills = new List<(string Text, UiColor Bg, UiColor Fg, UiColor? Border)>(4);
        var okInk = StatusInk(t, "success");
        pills.Add(($"{L10n.T("History.Status.success")} {entry.Succeeded}", okInk.WithAlphaFraction(t.IsDark ? 0.15f : 0.11f), okInk, null));
        if (entry.Failed > 0)
        {
            var failInk = StatusInk(t, "failed");
            pills.Add(($"{L10n.T("History.Status.failed")} {entry.Failed}", failInk.WithAlphaFraction(t.IsDark ? 0.15f : 0.11f), failInk, null));
        }
        if (entry.Skipped > 0)
        {
            var skipInk = StatusInk(t, "skipped");
            pills.Add(($"{L10n.T("History.Status.skipped")} {entry.Skipped}", skipInk.WithAlphaFraction(t.IsDark ? 0.15f : 0.11f), skipInk, null));
        }
        pills.Add((string.Format(L10n.T("History.Elapsed"), entry.ElapsedMs), t.SurfaceAlt, t.TextSecondary, t.Border.WithAlphaFraction(0.6f)));

        float cx = x, cy = y;
        const float h = 22f, gap = 6f;
        for (int i = 0; i < pills.Count; i++)
        {
            var p = pills[i];
            float pw = MathF.Min(maxW, MeasureTextW(p.Text, 11.5f, 600) + 18f);
            if (cx > x && cx + pw > x + maxW)
            {
                cx = x;
                cy += h + 5f;
            }
            UiPrimitives.DrawBadge(g, t, new UiRect(cx, cy, pw, h), p.Text, p.Bg, p.Fg, p.Border, 11.5f);
            cx += pw + gap;
        }
        return cy + h;
    }

    private List<string> BuildStepChips(ExecutionHistoryStep step)
    {
        var chips = new List<string>(5);
        if (step.TargetApp.Length > 0) chips.Add(FormatApp(step.TargetApp));
        if (step.TargetPid.HasValue) chips.Add($"PID {step.TargetPid.Value.ToString(CultureInfo.InvariantCulture)}");
        if (!string.IsNullOrEmpty(step.TargetDeviceId)) chips.Add(step.TargetDeviceName ?? step.TargetDeviceId);
        if (!string.IsNullOrEmpty(step.TargetRuleName)) chips.Add(step.TargetRuleName);
        if (step.TotalTargets.HasValue)
            chips.Add(string.Format(L10n.T("History.TargetCounts"), step.SucceededTargets ?? 0, step.TotalTargets.Value));
        return chips;
    }

    private float MeasureStepChipsHeight(List<string> chips, float innerW)
    {
        if (chips.Count == 0) return 0f;
        float cx = 0f;
        int rows = 1;
        const float chipH = 22f, gapX = 6f, gapY = 5f;
        for (int i = 0; i < chips.Count; i++)
        {
            float w = MathF.Min(innerW, MeasureTextW(chips[i], 11.5f, 400) + 18f);
            if (cx > 0f && cx + w > innerW)
            {
                rows++;
                cx = 0f;
            }
            cx += w + gapX;
        }
        return rows * chipH + (rows - 1) * gapY;
    }

    private float MeasureStepCardHeight(ExecutionHistoryStep step, float cardW)
    {
        float innerW = MathF.Max(80f, cardW - 26f);
        float h = 10f + 22f; // top pad + header line
        var chips = BuildStepChips(step);
        if (chips.Count > 0) h += 8f + MeasureStepChipsHeight(chips, innerW);
        if (step.Reason.Length > 0)
        {
            float reasonTextH = UiPrimitives.MeasureWrappedTextHeight(ReasonLabel(step.Reason), 11.5f, MathF.Max(40f, innerW - 36f), 500);
            h += 8f + MathF.Max(26f, reasonTextH + 10f);
        }
        return h + 10f;
    }

    private float MeasureStepsTotalHeight(ExecutionHistoryEntry entry, float cardW)
    {
        float total = 12f;
        for (int i = 0; i < entry.Steps.Count; i++)
            total += MeasureStepCardHeight(entry.Steps[i], cardW) + 8f;
        if (entry.TotalSteps > 100)
        {
            string trunc = string.Format(L10n.T("History.StepsTruncated"), entry.TotalSteps - 100);
            total += UiPrimitives.MeasureWrappedTextHeight(trunc, 11.5f, MathF.Max(60f, cardW - 24f), 500) + 22f;
        }
        return total + 8f;
    }

    private void RenderStepCard(D2dTarget g, UiThemePalette t, UiRect rect, ExecutionHistoryStep step)
    {
        UiPrimitives.DrawCard(g, t, rect, 10f);
        UiColor stripCol = StatusDot(step.Status);
        UiColor inkCol = StatusInk(t, step.Status);
        g.FillRoundedRect(new UiRect(rect.X + 1.5f, rect.Y + 6f, 3f, MathF.Max(8f, rect.Height - 12f)), 1.5f, stripCol);

        float x = rect.X + 14f;
        float right = rect.Right - 12f;
        float innerW = MathF.Max(80f, right - x);
        float y = rect.Y + 10f;

        // Header line: #N badge + Action name + right Status pill + elapsed ms
        string idxStr = $"#{step.Number}";
        float idxW = MathF.Max(30f, MeasureTextW(idxStr, 11f, 600) + 14f);
        UiPrimitives.DrawBadge(g, t, new UiRect(x, y + 1f, idxW, 20f), idxStr,
            inkCol.WithAlphaFraction(t.IsDark ? 0.16f : 0.12f), inkCol, null, 11f);

        string msStr = $"{step.ElapsedMs} ms";
        float msW = MeasureTextW(msStr, 11.5f, 400) + 4f;
        g.DrawText(msStr, new UiRect(right - msW, y, msW, 22f), t.TextSecondary, 11.5f, 400, UiTextAlign.Trailing, UiVertAlign.Center);

        string statusStr = StatusLabel(step.Status);
        float statusW = MathF.Min(innerW * 0.38f, MeasureTextW(statusStr, 11f, 600) + 16f);
        float statusX = right - msW - 8f - statusW;
        UiPrimitives.DrawBadge(g, t, new UiRect(statusX, y + 1f, statusW, 20f), statusStr,
            inkCol.WithAlphaFraction(t.IsDark ? 0.16f : 0.12f), inkCol, null, 11f);

        float actX = x + idxW + 8f;
        float actW = MathF.Max(40f, statusX - 8f - actX);
        string actLabel = StepActionLabel(step);
        var actRect = new UiRect(actX, y, actW, 22f);
        g.DrawText(actLabel, actRect, t.TextPrimary, 12.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        if (MeasureTextW(actLabel, 12.5f, 600) > actW)
            _hit.Add($"hist.step.{step.Number}.tip", actRect, UiCursorKind.Arrow, actLabel);
        y += 22f;

        // Flow-wrapped metadata chips
        var chips = BuildStepChips(step);
        if (chips.Count > 0)
        {
            y += 8f;
            float cx = x;
            const float chipH = 22f, gapX = 6f, gapY = 5f;
            for (int i = 0; i < chips.Count; i++)
            {
                string chip = chips[i];
                float w = MathF.Min(innerW, MeasureTextW(chip, 11.5f, 400) + 18f);
                if (cx > x && cx + w > x + innerW)
                {
                    cx = x;
                    y += chipH + gapY;
                }
                var chipRect = new UiRect(cx, y, w, chipH);
                g.FillRoundedRect(chipRect, 6f, t.SurfaceAlt);
                g.DrawRoundedRect(chipRect, 6f, t.Border.WithAlphaFraction(0.55f), 1f);
                g.DrawText(chip, chipRect.Deflate(8f, 0f), t.TextPrimary.WithAlphaFraction(0.92f), 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                cx += w + gapX;
            }
            y += chipH;
        }

        // Failure / skip reason callout
        if (step.Reason.Length > 0)
        {
            y += 8f;
            string reason = ReasonLabel(step.Reason);
            float reasonH = MathF.Max(26f, UiPrimitives.MeasureWrappedTextHeight(reason, 11.5f, MathF.Max(40f, innerW - 36f), 500) + 10f);
            var reasonRect = new UiRect(x, y, innerW, reasonH);
            g.FillRoundedRect(reasonRect, 7f, inkCol.WithAlphaFraction(t.IsDark ? 0.14f : 0.10f));
            g.DrawIcon(UiIcon.Info, new UiRect(reasonRect.X + 9f, reasonRect.CenterY - 6.5f, 13f, 13f), inkCol, 1.8f);
            g.DrawText(reason, reasonRect.Deflate(28f, 4f, 8f, 4f), inkCol, 11.5f, 500, UiTextAlign.Leading, UiVertAlign.Center, wrap: true, ellipsis: false);
        }
    }

    private static void RenderNoticeToast(D2dTarget g, UiThemePalette t, float width, float height, string text)
    {
        float maxW = MathF.Min(420f, width - 48f);
        var size = D2dSharedContext.Instance.MeasureText(text, UiMetrics.FontFamily, 12f, 600, maxW - 28f, 40f, wrap: true);
        float pillW = Math.Clamp(size.Width + 28f, 120f, maxW);
        float pillH = MathF.Max(30f, size.Height + 12f);
        var rect = new UiRect((width - pillW) * 0.5f, height - pillH - 16f, pillW, pillH);
        g.FillRoundedRect(rect, pillH * 0.5f, t.SurfaceBg);
        g.DrawRoundedRect(rect, pillH * 0.5f, t.Accent, 1.2f);
        g.DrawText(text, rect.Deflate(14f, 3f), t.TextPrimary, 12f, 600, UiTextAlign.Center, UiVertAlign.Center, wrap: true, ellipsis: false);
    }

    // ==================== Input Handling ====================

    protected override void OnPointerMove(float xDip, float yDip, bool leftDown)
    {
        if (leftDown)
        {
            if (_listScroll.Dragging && _listScroll.DragMove(yDip)) { Invalidate(); return; }
            if (_detailScroll.Dragging && _detailScroll.DragMove(yDip)) { Invalidate(); return; }
        }
        if (_hit.UpdateHover(xDip, yDip))
        {
            SetCursorKind(_hit.Hovered?.Cursor ?? UiCursorKind.Arrow);
            Invalidate();
        }
    }

    protected override void OnPointerDown(UiPointerEventArgs e)
    {
        if (_inlineEdit.IsOpen && !_searchRect.Contains(e.X, e.Y))
            CloseSearchEdit(commit: true);

        if (e.Button != UiMouseButton.Left) return;
        var hit = _hit.HitTest(e.X, e.Y);
        string? id = hit?.Id;
        _hit.ActiveId = id;

        if (id == ListScrollId && _listScroll.BeginDrag(e.Y)) { Invalidate(); return; }
        if (id == DetailScrollId && _detailScroll.BeginDrag(e.Y)) { Invalidate(); return; }
        if (id != null) Invalidate();
    }

    protected override void OnPointerUp(UiPointerEventArgs e)
    {
        if (e.Button != UiMouseButton.Left) return;
        bool wasDragging = _listScroll.Dragging || _detailScroll.Dragging;
        _listScroll.EndDrag();
        _detailScroll.EndDrag();

        string? pressed = _hit.ActiveId;
        _hit.ActiveId = null;
        if (wasDragging) { Invalidate(); return; }

        if (pressed != null && _hit.HitTest(e.X, e.Y)?.Id == pressed && _clicks.TryGetValue(pressed, out var action))
        {
            action();
            return;
        }
        if (pressed != null) Invalidate();
    }

    protected override void OnMouseWheel(float xDip, float yDip, float delta, bool horizontal)
    {
        if (_listViewport.Contains(xDip, yDip))
        {
            _listScroll.OnWheel(delta);
            Invalidate();
        }
        else if (_detailViewport.Contains(xDip, yDip))
        {
            _detailScroll.OnWheel(delta);
            Invalidate();
        }
    }

    protected override bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        if (vk == 0x1B /* VK_ESCAPE */)
        {
            if (_inlineEdit.IsOpen) { CloseSearchEdit(commit: false); return true; }
            if (_narrowDetailOpen) { _narrowDetailOpen = false; Invalidate(); return true; }
            CloseWindow();
            return true;
        }
        if (vk == 0x74 /* VK_F5 */)
        {
            Refresh();
            return true;
        }
        if (ctrl && !alt && vk == 0x46 /* 'F' */ && _entries.Count > 0)
        {
            StartSearchEdit();
            return true;
        }
        if (ctrl && !alt && vk == 0x43 /* 'C' */ && !_inlineEdit.IsOpen)
        {
            CopySelectedDetail();
            return true;
        }
        if (!ctrl && !alt && !_inlineEdit.IsOpen && _filtered.Count > 0)
        {
            int cur = SelectedFilteredIndex();
            if (vk == 0x26 /* VK_UP */ && cur > 0)
            {
                SelectEntryAt(cur - 1, ensureVisible: true);
                return true;
            }
            if (vk == 0x28 /* VK_DOWN */ && cur >= 0 && cur + 1 < _filtered.Count)
            {
                SelectEntryAt(cur + 1, ensureVisible: true);
                return true;
            }
        }
        return false;
    }

    protected override bool ActivateFocused(UiHitItem item, UiPointerEventArgs e)
    {
        if (_clicks.TryGetValue(item.Id, out var action))
        {
            action();
            return true;
        }
        return false;
    }

    protected override void OnClosed()
    {
        CleanupResources();
        base.OnClosed();
#if SONICROUTE_HOLIDAYS
        HolidayEffectHost.ReleaseGeometriesIfIdle();
#endif
    }

    public override void Dispose()
    {
        CleanupResources();
        base.Dispose();
    }

    private void CleanupResources()
    {
        CancelRead();
        _noticeTimer?.Dispose();
        _noticeTimer = null;
        _noticeText = null;
        _inlineEdit.TextChanged -= OnSearchTextChanged;
        _inlineEdit.Committed -= OnSearchCommitted;
        _inlineEdit.Dispose();
        _entries = [];
        _filtered.Clear();
        _switches.Clear();
    }

    // ==================== Formatting & Helpers ====================

    private static bool IsSuccessStatus(string status) =>
        string.Equals(status, "success", StringComparison.OrdinalIgnoreCase);

    private static UiColor StatusDot(string status) => status.ToLowerInvariant() switch
    {
        "success" => UiColor.FromRgb(0x22, 0xC5, 0x5E),
        "failed" => UiColor.FromRgb(0xF4, 0x3F, 0x5E),
        _ => UiColor.FromRgb(0xF5, 0x9E, 0x0B),
    };

    private static UiColor StatusInk(UiThemePalette t, string status) => status.ToLowerInvariant() switch
    {
        "success" => t.IsDark ? UiColor.FromRgb(0x4A, 0xDE, 0x80) : UiColor.FromRgb(0x15, 0x80, 0x3D),
        "failed" => t.IsDark ? UiColor.FromRgb(0xFB, 0x71, 0x85) : UiColor.FromRgb(0xDC, 0x26, 0x26),
        _ => t.IsDark ? UiColor.FromRgb(0xFB, 0xBF, 0x24) : UiColor.FromRgb(0xB4, 0x53, 0x09),
    };

    private static string StatusLabel(string status) => L10n.T("History.Status." + status);
    private static string SourceLabel(string source) => L10n.T("History.Source." + source);
    private static string ReasonLabel(string reason) => L10n.T("History.Reason." + reason);

    private static string StepActionLabel(ExecutionHistoryStep step) =>
        Enum.IsDefined(typeof(AutoRuleAction), step.Action)
            ? L10n.T(AutomationPageView.AutoActionKey((AutoRuleAction)step.Action))
            : step.Action.ToString(CultureInfo.InvariantCulture);

    private static string EntryKey(ExecutionHistoryEntry e) =>
        !string.IsNullOrEmpty(e.RunId) ? e.RunId : $"{e.StartedUtc.Ticks}:{e.RuleId}:{e.RuleName}";

    private string FormatApp(string identifier) => AppDisplayName.Get(identifier, identifier, _actions.Config);

    private static float MeasureTextW(string text, float size, int weight) =>
        MathF.Ceiling(D2dSharedContext.Instance.MeasureText(text, UiMetrics.FontFamily, size, weight, 800f, 36f, false).Width);

    private string FormatHistory(ExecutionHistoryEntry entry)
    {
        var text = new StringBuilder();
        text.AppendLine(entry.RuleName).AppendLine(entry.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        text.AppendLine(SourceLabel(entry.Source)).AppendLine(StatusLabel(entry.Status));
        text.AppendLine(string.Format(L10n.T("History.Summary"), entry.Succeeded, entry.Failed, entry.Skipped));
        text.AppendLine(string.Format(L10n.T("History.Elapsed"), entry.ElapsedMs)).AppendLine();
        foreach (var step in entry.Steps)
        {
            text.AppendLine(string.Format(L10n.T("History.Step"), step.Number, StepActionLabel(step)));
            if (step.TargetApp.Length > 0) text.AppendLine(FormatApp(step.TargetApp));
            if (step.TargetPid.HasValue) text.Append("PID ").AppendLine(step.TargetPid.Value.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(step.TargetDeviceId)) text.AppendLine(step.TargetDeviceName ?? step.TargetDeviceId);
            if (!string.IsNullOrEmpty(step.TargetRuleName)) text.AppendLine(step.TargetRuleName);
            if (step.TotalTargets.HasValue) text.AppendLine(string.Format(L10n.T("History.TargetCounts"), step.SucceededTargets ?? 0, step.TotalTargets));
            text.Append(StatusLabel(step.Status)).Append(" · ").AppendLine(string.Format(L10n.T("History.Elapsed"), step.ElapsedMs));
            if (step.Reason.Length > 0) text.AppendLine(ReasonLabel(step.Reason));
            text.AppendLine();
        }
        if (entry.TotalSteps > 100) text.AppendLine(string.Format(L10n.T("History.StepsTruncated"), entry.TotalSteps - 100));
        return text.ToString();
    }
}
