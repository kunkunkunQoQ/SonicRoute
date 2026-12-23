using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SonicRoute.Core;
using SonicRoute.Native.Ui;
#if SONICROUTE_HOLIDAYS
using SonicRoute.Native.Ui.Holidays;
#endif
using SonicRoute.Updates;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class MainWindowShell : LayeredWindow, IViewHostActions
{
    private static readonly string WindowTitle = $"{BuildIdentity.DisplayName} v{BuildIdentity.ProductVersion}";

    private const uint WmSysCommand = 0x0112;
    private const nuint ScMoveCaption = 0xF012;

    private readonly ApplicationHost _host;
    private readonly AppConfig _config;
    private readonly Func<MainNavTab, IViewHostActions, IViewPage> _pageFactory;
    private readonly Dictionary<MainNavTab, IViewPage> _pages = new();
    private readonly UiHitMap _hit = new();
    private readonly InlineEditHost _inlineEdit = new();
    private long _pageAnimationAt;

    protected override UiHitMap InputMap => _hit;

    protected override bool ActivateFocused(UiHitItem item, UiPointerEventArgs e)
    {
        if (item.Id == "shell.titleToggle")
        {
            ToggleSidebar();
            return true;
        }
        if (ActivateShellControl(item.Id)) return true;
        if (_activePage?.ActivateFocused(e, item.Id) != true) return false;
        Invalidate();
        return true;
    }

    private UiThemePalette _theme;
    private MainNavTab _currentTab = MainNavTab.Apps;
    private IViewPage? _activePage;
    private IViewPage? _pressedPage;
    private UiRect _pageViewport;
    private nint _appIconHandle;

    // Title drag tracking (click toggles sidebar, >=4px drag initiates SC_MOVE)
    private bool _titleTextPressed;
    private bool _titleBarPressed;
    private float _pressStartX;
    private float _pressStartY;

    // Popups & modals
    private HistoryWindow? _historyViewer;
    private ReadOnlyWindow? _licenseViewer;
    private PopupMenuWindow? _activeMenu;
    private ComboPopupWindow? _activeCombo;
    private NumericSliderPopupWindow? _activeNumericCombo;
    private Action<string>? _inlineTextChanged;
    private Action<string, bool>? _inlineCommitted;
    private UiRect _inlineRectDip;
    private float _inlineFontSize = 12.5f;

    // Toast notice pill
    private string? _noticeText;
    private IDisposable? _noticeTimer;

#if SONICROUTE_HOLIDAYS
    // Lazy holiday Easter egg host (null on non-holiday days)
    private HolidayEffectHost? _holiday;
    private bool _clientAnimationsEnabled = true;
    private bool _windowActive = true;
    private bool _holidayOnlyAdvance;
    private int _staticHitCount;
    private UiRect _logoOrnamentRect;
#endif

    internal MainWindowShell(
        ApplicationHost host,
        AppConfig config,
        Func<MainNavTab, IViewHostActions, IViewPage> pageFactory)
        : base(UiMetrics.MainDefaultWidth, UiMetrics.MainDefaultHeight, UiMetrics.MainMinWidth, UiMetrics.MainMinHeight)
    {
        _host = host;
        _config = config;
        _pageFactory = pageFactory;
        _theme = UiThemePalette.Resolve(config);
        ResetNavigationMotion();
#if SONICROUTE_PLUGINS
        if (PluginUi.Active) CheckExtension();
#endif

        Resizable = true;
        ShowInTaskbar = true;
        EnableFileDrop();

        _inlineEdit.TextChanged += OnInlineTextChanged;
        _inlineEdit.Committed += OnInlineCommitted;
        _host.Updates.Changed += OnUpdatesChanged;
    }

    public ApplicationHost Host => _host;
    public AppConfig Config => _config;
    public UiThemePalette Theme => _theme;
    public LayeredWindow OwnerWindow => this;
    public bool HasOpenModal =>
        _activeMenu is { IsVisible: true } ||
        _activeCombo is { IsVisible: true } ||
        _activeNumericCombo is { IsVisible: true } ||
        _activePage is { HasOpenModal: true } ||
        _inlineEdit.IsOpen || _licenseViewer is { IsOpen: true };
    public string? ActiveInlineEditTag => _inlineEdit.ActiveTag;
    public UiRect ActiveInlineEditRect => _inlineEdit.FieldBounds.IsEmpty ? _inlineRectDip : _inlineEdit.FieldBounds;

    public void ShowMain(nint ownerHint)
    {
        OwnerHandle = 0; // Main window is top-level in taskbar
        bool firstCreate = Handle == 0;
        if (firstCreate)
        {
            _restoringPlacement = true;
            try
            {
                bool restoreMaximized = PrepareWindowPlacementBeforeCreate(out uint expectedDpi);
                EnsureCreated(GetWindowTitle());
                FinalizeWindowPlacementAfterCreate(expectedDpi);
                if (_appIconHandle == 0) _appIconHandle = LoadAppIconHandle();
                if (_appIconHandle != 0) SetIcon(_appIconHandle);
                _theme = UiThemePalette.Resolve(_config);
                EnsureValidTab();
                Show(activate: true, maximized: restoreMaximized);
                RecordBaselinePlacementAfterFirstShow();
            }
            finally
            {
                _restoringPlacement = false;
            }
        }
        else
        {
            _theme = UiThemePalette.Resolve(_config);
            EnsureValidTab();
            Show(activate: true);
        }

        RequestFocus();
        ActivateCurrentPage();
    }

#if SONICROUTE_PHONE
    internal void OpenWindowsConnection()
    {
        ((PhoneDevicePageView)GetPage(MainNavTab.Devices)).ShowWindowsConnection();
        NavigateTo(MainNavTab.Devices);
        ShowMain(0);
    }

    internal void OpenPhoneDevice(string? profileId, bool airPlay)
    {
        var devices = (PhoneDevicePageView)GetPage(MainNavTab.Devices);
        if (profileId == null)
            devices.ShowConnectionPage(airPlay);
        else
            devices.ShowConfigurationPage(profileId);
        NavigateTo(MainNavTab.Devices);
        ShowMain(0);
    }

    internal void OpenPhoneRepair(string? profileId)
    {
        var devices = (PhoneDevicePageView)GetPage(MainNavTab.Devices);
        devices.ShowAdbRepairPage(profileId);
        NavigateTo(MainNavTab.Devices);
        ShowMain(0);
    }
#endif

    internal void UpdateGroupScalars()
    {
        if (!IsDisposed && _activePage is AppsPageView apps) apps.UpdateGroupScalars();
    }

    internal void ConfirmVolume(VolumeUpdate update)
    {
        if (!IsDisposed && IsVisible && _activePage is AppsPageView apps) apps.ConfirmVolume(update);
    }

    internal void ConfirmAppVolume(string identity, int actual)
    {
        if (!IsDisposed && IsVisible && _activePage is AppsPageView apps)
            apps.ConfirmAppVolume(identity, actual);
    }

    internal void ConfirmEndpointVolume(SonicRoute.Native.Audio.Flow flow, string endpointId, int actual)
    {
        if (!IsDisposed && IsVisible && _activePage is AppsPageView apps)
            apps.ConfirmEndpointVolume(flow, endpointId, actual);
    }

    public void ExternalRefresh()
    {
        if (IsDisposed) return;
        _theme = UiThemePalette.Resolve(_config);
        EnsureValidTab();
        if (IsVisible)
        {
            _activePage?.RefreshData();
            Invalidate();
        }
    }

    internal void ApplySettings()
    {
        if (IsVisible && _activePage is AppsPageView apps) apps.RefreshSettings();
        InvalidateTheme();
    }

    public void InvalidateTheme() => ApplyTheme(UiThemePalette.Resolve(_config));

    internal override void ApplyTheme(UiThemePalette theme)
    {
        _theme = theme;
        _historyViewer?.ApplyTheme(theme);
        _licenseViewer?.UpdateTheme();
        _activePage?.OnThemeChanged(theme);
        if (_inlineEdit.IsOpen)
            _inlineEdit.SetTheme(_theme.SurfaceBg, _theme.TextPrimary);
        if (IsVisible)
        {
#if SONICROUTE_HOLIDAYS
            _clientAnimationsEnabled = ClientAreaAnimationsEnabled();
            if (SyncHoliday(!IsMinimized)?.NeedsAnimation == true) RequestAnimationFrame();
            InvalidateUiLayerCache();
#endif
            Invalidate();
        }
#if SONICROUTE_HOLIDAYS
        else
        {
            HolidayEffectHost.Unload(ref _holiday);
            ReleaseUiLayerCache();
        }
#endif
    }

    public void RefreshAll() => ExternalRefresh();

    public void NotifyThemeChanged() => _host.RefreshViewThemes();

    public void NotifySettingsChanged()
    {
        if (!_config.ExperimentalMode || !_config.ExecutionHistoryEnabled) _historyViewer?.Close();
        EnsureValidTab();
        _host.ViewSettingsChanged();
        if (IsVisible) Invalidate();
    }

    public void OpenHistory()
    {
        if (!_config.ExperimentalMode || !_config.ExecutionHistoryEnabled) return;
        if (_historyViewer is { IsOpen: true })
        {
            _historyViewer.Activate();
            _historyViewer.Refresh();
        }
        else _historyViewer = HistoryWindow.Open(this);
    }

    public void RefreshHistoryIfOpen() => _historyViewer?.Refresh();

    public void ShowProjectLicense(string text)
    {
        if (_licenseViewer is { IsOpen: true }) _licenseViewer.Activate();
        else _licenseViewer = new ReadOnlyWindow(this, text);
    }

    public void ShowNotice(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        _noticeText = message;
        _noticeTimer?.Dispose();
        _noticeTimer = _host.ScheduleOnce(TimeSpan.FromSeconds(3.2), () =>
        {
            _noticeTimer = null;
            _noticeText = null;
            if (IsVisible) Invalidate();
        });
        if (IsVisible) Invalidate();
    }

    public void ShowMenu(UiRect anchorDip, List<UiMenuItem> items)
    {
        ClosePopups();
        if (Handle == 0 || items.Count == 0) return;
        _activeMenu = PopupMenuWindow.ShowAtRect(_theme, items, this, anchorDip);
    }

    public void ShowMenuAtCursor(List<UiMenuItem> items, bool alignBottomUp = false)
    {
        ClosePopups();
        if (Handle == 0 || items.Count == 0) return;
        if (GetCursorPos(out var pt))
            _activeMenu = PopupMenuWindow.ShowAtCursor(_theme, items, Handle, pt.X, pt.Y, alignBottomUp);
    }

    public void ShowCombo(UiRect anchorDip, IReadOnlyList<ComboChoice> choices, string selectedKey,
        Action<ComboChoice> onSelected, bool fitChoices)
    {
        ClosePopups();
        if (Handle == 0 || choices.Count == 0) return;
        _activeCombo = ComboPopupWindow.ShowFor(_theme, this, anchorDip, choices, selectedKey, choice =>
        {
            onSelected(choice);
            if (IsVisible) Invalidate();
        }, _host.TryPost, fitChoices);
    }

    public void ShowNumericCombo(UiRect anchorDip, string label, UiNumericRange range, int value, Func<int, int> onCommit)
    {
        ClosePopups();
        if (Handle == 0) return;
        _activeNumericCombo = NumericSliderPopupWindow.ShowFor(
            _theme, this, anchorDip, label, range, value, onCommit, _hit.ShowFocus);
    }

    public void StartInlineEdit(
        string tag,
        UiRect rectDip,
        string initialText,
        Action<string>? onTextChanged,
        Action<string, bool> onCommitted,
        bool mono = false,
        bool password = false,
        bool selectAll = false,
        int maxLength = 0,
        bool acceptFileDrop = false,
        bool centered = false)
    {
        if (Handle == 0 || !IsVisible) return;
        ClosePopups();
        CloseInlineEdit(commit: true);
        if (Handle == 0 || !IsVisible || IsDisposed) return;

        _inlineTextChanged = onTextChanged;
        _inlineCommitted = onCommitted;
        _inlineRectDip = rectDip;
        _inlineFontSize = rectDip.Height >= 34f ? 13f : 12f;

        _inlineEdit.Open(
            this,
            tag,
            initialText,
            rectDip,
            _inlineFontSize,
            _theme.SurfaceBg,
            _theme.TextPrimary,
            mono,
            password,
            selectAll,
            maxLength,
            acceptFileDrop,
            centered,
            minWidthPx: 24,
            minHeightPx: 20);
        Invalidate();
    }

    public void SetInlineEditText(string tag, string text) => _inlineEdit.SetText(tag, text);

    public void CloseInlineEdit(bool commit)
    {
        if (_inlineEdit.IsOpen)
        {
            _inlineEdit.Close(commit, viaEnter: false);
            Invalidate();
        }
    }

    internal void OpenUpdateSettings()
    {
        NavigateTo(MainNavTab.Settings);
        if (_activePage is SettingsPageView settings) settings.ScrollToUpdates();
    }

    public void OpenNewHotkeyRule()
    {
        NavigateTo(MainNavTab.Automation);
        if (_activePage is AutomationPageView automation) automation.OpenNewHotkeyRuleIfIdle();
    }

#if SONICROUTE_PLUGINS
    public void NavigateTo(MainNavTab tab) => Navigate(tab, null);

    private void Navigate(MainNavTab tab, PluginView? extension)
    {
        if (tab == MainNavTab.Experimental && !(_config.ExperimentalUnlocked && _config.ExperimentalMode))
            tab = MainNavTab.Settings;
        if (_currentTab == tab && _extension == extension && (_activePage != null || extension != null)) return;

        int previous = SelectedIndex;
        bool switching = _activePage != null || _extension != null;
        CloseInlineEdit(commit: true);
        ClosePopups();
        if (_pressedPage != null) OnCaptureLost();
        _pageViewport = default;
        _activePage?.OnDeactivated();
        _activePage = null;
        _extension = extension;
        _currentTab = tab;
        if (switching) BeginNavigationMotion(previous, SelectedIndex);
        else ResetNavigationMotion();
        ActivateCurrentPage();
        Invalidate();
    }
#else
    public void NavigateTo(MainNavTab tab)
    {
        if (tab == MainNavTab.Experimental && !(_config.ExperimentalUnlocked && _config.ExperimentalMode))
            tab = MainNavTab.Settings;
        if (_currentTab == tab && _activePage != null) return;

        int previous = SelectedIndex;
        bool switching = _activePage != null;
        CloseInlineEdit(commit: true);
        ClosePopups();
        if (_pressedPage != null) OnCaptureLost();
        _pageViewport = default;
        _activePage?.OnDeactivated();
        _activePage = null;
        _currentTab = tab;
        if (switching) BeginNavigationMotion(previous, SelectedIndex);
        else ResetNavigationMotion();
        ActivateCurrentPage();
        Invalidate();
    }
#endif

    protected override InlineEditHost ActiveEditor => _inlineEdit;
    // Avoid rebuilding the graphics device on the UI thread after idle release.
    // Keep the same target for the entire visible lifetime, including animations.
    protected override bool PreferSoftwareRendering => true;
    protected override bool ShowOwnedWindowTooltips => _currentTab != MainNavTab.Settings;

    protected override string GetWindowTitle() => WindowTitle;

    protected override void OnShown()
    {
        _theme = UiThemePalette.Resolve(_config);
#if SONICROUTE_HOLIDAYS
        _clientAnimationsEnabled = ClientAreaAnimationsEnabled();
        _windowActive = true;
#endif
        _activePage?.OnActivated();
#if SONICROUTE_HOLIDAYS
        if (SyncHoliday(true)?.NeedsAnimation == true) RequestAnimationFrame();
#endif
    }

    protected override void OnHidden()
    {
        CapturePlacementState();
        FlushPlacementSave();
#if SONICROUTE_HOLIDAYS
        HolidayEffectHost.Unload(ref _holiday);
#endif
        _historyViewer?.Close();
        _licenseViewer?.Close();
        CloseInlineEdit(commit: true);
        ClosePopups();
        _activePage?.OnDeactivated();
        ResetNavigationMotion();
        _modeSlide.Set(SelectedMode);
        _pageAnimationAt = 0;
        ReleaseRenderResources();
        _host.ReleaseMainBackground();
    }

    internal void ReleaseIdleResources()
    {
        if (_pages.TryGetValue(MainNavTab.Settings, out var page) && page is SettingsPageView settings)
            settings.ReleaseIdleResources();
    }

    protected override bool OnClosing()
    {
        // Hide window on close button instead of destroying process; OnHidden releases D2D/DIB resources.
        return true;
    }

    protected override void OnWindowStateChanged(bool minimized, bool maximized)
    {
        if (minimized)
        {
            FlushPlacementSave();
#if SONICROUTE_HOLIDAYS
            HolidayEffectHost.Unload(ref _holiday);
            ReleaseUiLayerCache();
#endif
            CloseInlineEdit(commit: true);
            ClosePopups();
            _activePage?.OnDeactivated();
            _pageAnimationAt = 0;
            _modeSlide.Set(SelectedMode);
            ResetNavigationMotion();
            ReleaseRenderSnapshot();
            _host.ReleaseMainBackground();
        }
        else
        {
            InvalidateTheme();
            _activePage?.OnActivated();
            _activePage?.RefreshData();
            SyncPageAnimation();
#if SONICROUTE_HOLIDAYS
            if (SyncHoliday(true)?.NeedsAnimation == true) RequestAnimationFrame();
#endif
            Invalidate();
        }
    }

    protected override void OnFilesDropped(string[] paths, float xDip, float yDip)
    {
        if (paths.Length == 0 || !IsVisible) return;
#if SONICROUTE_PLUGINS
        bool sent = false;
        foreach (var path in paths) sent |= DropOnExtension(xDip, yDip, "file", path);
        var id = _hit.HitTest(xDip, yDip)?.Id;
        if (!sent && _extension == null && ExtensionAt(id) == null) _activePage?.OnFilesDropped(paths, id);
#else
        var id = _hit.HitTest(xDip, yDip)?.Id;
        _activePage?.OnFilesDropped(paths, id);
#endif
        Invalidate();
    }

    protected override void OnCaptureLost()
    {
        _navScroll?.EndDrag();
#if SONICROUTE_HOLIDAYS
        _holiday?.EndMascotDrag(cancelled: true);
#endif
        _titleTextPressed = false;
        _titleBarPressed = false;
        bool navPress = IsNavigationItem(_hit.ActiveId);
        _hit.ActiveId = null;
        if (navPress) UpdateNavigationPointer();
        var page = _pressedPage;
        _pressedPage = null;
        page?.OnCaptureLost();
        SyncPageAnimation();
        Invalidate();
    }

    protected override void OnFocusLost() => _activePage?.OnFocusLost();

    protected override void OnActivated(bool active)
    {
#if SONICROUTE_HOLIDAYS
        _windowActive = active;
        RefreshFrameCadence();
#endif
        if (!active)
        {
            _activePage?.OnFocusLost();
            _titleTextPressed = false;
            _titleBarPressed = false;
        }
    }

    protected override bool HasAnimatedPanelContent =>
        _modeSlide.Running || _sidebarMotion.Running || PageMotionRunning || _navigationAnimating || _navigationDirty ||
        _activePage?.NeedsAnimationTick == true ||
        _activePage is IViewAnimationPatch { NeedsAnimationPatch: true }
#if SONICROUTE_HOLIDAYS
        || _holiday?.NeedsAnimation == true
#endif
        ;

#if SONICROUTE_HOLIDAYS
    protected override bool WasHolidayOnlyAdvance => _holidayOnlyAdvance;

    protected override long SlowFrameInterval
    {
        get
        {
            if (_holiday == null || _windowActive) return 0;
            if (_modeSlide.Running || _sidebarMotion.Running || PageMotionRunning || _navigationAnimating || _navigationDirty ||
                _activePage?.NeedsAnimationTick == true ||
                _activePage is IViewAnimationPatch { NeedsAnimationPatch: true } ||
                InputMap?.HasInteractionAnimation == true ||
                _holiday.NeedsFastAnimation)
                return 0;
            return MonitorFrameInterval * 2;
        }
    }
#endif

    protected override bool AdvancePanelContent(long now)
    {
        bool themeFrame = _modeSlide.Advance(now);
        bool sidebarFrame = _sidebarMotion.Advance(now);
        if (sidebarFrame)
        {
            float width = _sidebarMotion.Running ? MathF.Round(_sidebarMotion.Value * DpiScale) / DpiScale : _sidebarMotion.Value;
            sidebarFrame = width != _sidebarWidth || !_sidebarMotion.Running;
            _sidebarWidth = width;
        }
#if SONICROUTE_HOLIDAYS
        bool holidayFrame = _holiday?.Advance(now) == true;
        bool fullFrame = sidebarFrame || holidayFrame;
#else
        bool fullFrame = sidebarFrame;
#endif
        bool navFrame = AdvanceNavigationItems(now);
        bool pageFrame = _pageOpacity.Advance(now) | _pageOffset.Advance(now);
        bool dockFrame = false;
#if SONICROUTE_HOLIDAYS
        bool pageTickFrame = false;
#endif

        if (_activePage is { NeedsAnimationTick: true } page)
        {
            bool overlayOnly = page is IViewDockPage { NeedsContentAnimationTick: false };
            float elapsedSeconds = _pageAnimationAt == 0 ? 0f
                : (float)Stopwatch.GetElapsedTime(_pageAnimationAt, now).TotalSeconds;
            _pageAnimationAt = now;
            if (page.TickAnimation(now, elapsedSeconds))
            {
#if SONICROUTE_HOLIDAYS
                pageTickFrame = true;
#endif
                fullFrame |= !overlayOnly;
                dockFrame = overlayOnly;
            }
        }
        if (_activePage?.NeedsAnimationTick != true) _pageAnimationAt = 0;

        Span<UiRect> patches = stackalloc UiRect[5];
        int count = _activePage is IViewAnimationPatch { NeedsAnimationPatch: true } patchPage
            ? patchPage.AdvanceAnimationPatches(now, patches) : 0;
#if SONICROUTE_HOLIDAYS
        _holidayOnlyAdvance = holidayFrame && !themeFrame && !sidebarFrame && !navFrame && !pageFrame && !dockFrame && !pageTickFrame && count == 0;
#endif
#if SONICROUTE_PLUGINS
        if (fullFrame || count < 0 || PluginInput != null && (count != 0 || dockFrame)) return true;
#else
        if (fullFrame || count < 0) return true;
#endif
        if (pageFrame)
        {
            // End on the live layout so text and borders use native pixel alignment.
            if (!PageMotionRunning || count != 0 || _pageViewport.IsEmpty || _pageMotionPatch.IsEmpty || !RenderOverlayBounds.IsEmpty)
                return true;
            patches[count++] = _pageMotionPatch;
        }
        if (navFrame)
        {
            if (_navigationMotionPatch.IsEmpty) return true;
            patches[count++] = _navigationMotionPatch;
        }
        if (themeFrame)
        {
            if (_themeSwitchBounds.IsEmpty) return true;
            patches[count++] = ThemeSwitchPatch;
        }
#if SONICROUTE_HOLIDAYS
        if ((count != 0 || dockFrame) && (_noticeText != null || _holiday?.IsActive == true)) return true;
#else
        if ((count != 0 || dockFrame) && _noticeText != null) return true;
#endif
        return (count != 0 || dockFrame) && !RefreshRenderOverlay(dockFrame, patches[..count]);
    }

    private void SyncPageAnimation()
    {
        if (_activePage?.NeedsAnimationTick == true)
        {
            if (_pageAnimationAt == 0) _pageAnimationAt = Stopwatch.GetTimestamp();
            RequestAnimationFrame();
        }
        else _pageAnimationAt = 0;
    }

    protected override void OnRender(D2dTarget g, float widthDip, float heightDip)
    {
        bool maximized = IsMaximized;
        float radius = maximized ? 0f : UiMetrics.MainCornerRadius;
        var windowRect = new UiRect(0f, 0f, widthDip, heightDip);
        bool isApps = _currentTab == MainNavTab.Apps;

#if SONICROUTE_HOLIDAYS
        var holiday = SyncHoliday(IsVisible && !IsMinimized);
#if SONICROUTE_PLUGINS
        bool canCacheUi = !PluginUi.Active && holiday != null && !PageMotionRunning && ActiveEditor is not { IsOpen: true } && string.IsNullOrEmpty(_noticeText);
#else
        bool canCacheUi = holiday != null && !PageMotionRunning && ActiveEditor is not { IsOpen: true } && string.IsNullOrEmpty(_noticeText);
#endif
        if (canCacheUi && IsHolidayOnlyFrame && g.HasValidUiCache(widthDip, heightDip, DpiScale))
        {
            nint fastLayer = radius > 0f ? g.PushRoundedLayer(windowRect, radius) : 0;
            DrawMainBackdrop(g, windowRect, radius, alreadyClipped: fastLayer != 0);
            holiday!.RenderBackdrop(g, _theme, windowRect, HolidaySurfaceKind.MainWindow);
            g.DrawUiCache(windowRect);
            _hit.TruncateItems(_staticHitCount);
            if (!_logoOrnamentRect.IsEmpty)
                holiday.DrawLogoOrnament(g, _theme, _logoOrnamentRect);
            holiday.RenderForeground(g, _theme, windowRect, radius, HolidaySurfaceKind.MainWindow, _hit, avoidTopRightToolbar: isApps);
            if (ActiveDock is { } fastDock && !fastDock.OverlayBounds.IsEmpty)
                fastDock.RenderOverlay(g, _theme);
            if (holiday.NeedsAnimation) RequestAnimationFrame();
            if (fastLayer != 0) g.PopRoundedLayer(fastLayer);
            g.DrawRoundedRect(new UiRect(0.5f, 0.5f, widthDip - 1f, heightDip - 1f), radius, _theme.Border, 1f);
            UsedUiLayerCache = true;
            return;
        }
        if (holiday == null) g.ReleaseUiCache();
        else if (!canCacheUi) g.InvalidateUiCache();
#endif

        _hit.Clear();
        nint layer = 0;
        if (radius > 0f) layer = g.PushRoundedLayer(windowRect, radius);

        DrawMainBackdrop(g, windowRect, radius, alreadyClipped: layer != 0);
#if SONICROUTE_PLUGINS
        if (_theme.HighContrastScrollInk == null) PluginSkin.Backdrop(g, windowRect, radius);
        PluginPainter.Shared(this, g, _theme, windowRect, "main.backdrop", overlay: true);
#endif
#if SONICROUTE_HOLIDAYS
        holiday?.RenderBackdrop(g, _theme, windowRect, HolidaySurfaceKind.MainWindow);
#endif

        D2dTarget uiTarget = g;
#if SONICROUTE_HOLIDAYS
        bool cachingUi = false;
        if (canCacheUi && g.BeginUiCache(widthDip, heightDip, DpiScale) is { } cachedTarget)
        {
            uiTarget = cachedTarget;
            cachingUi = true;
        }
#endif
        try
        {
            RenderMainUiContent(uiTarget, widthDip, heightDip, isApps);
        }
        finally
        {
#if SONICROUTE_HOLIDAYS
            if (cachingUi && g.EndUiCache())
                g.DrawUiCache(windowRect);
#endif
        }

#if SONICROUTE_HOLIDAYS
        _staticHitCount = _hit.ItemCount;
        if (holiday != null)
        {
            if (!_logoOrnamentRect.IsEmpty)
                holiday.DrawLogoOrnament(g, _theme, _logoOrnamentRect);
            holiday.RenderForeground(g, _theme, windowRect, radius, HolidaySurfaceKind.MainWindow, _hit, avoidTopRightToolbar: isApps);
            // When a holiday is active, RenderOverlayBounds yields default to avoid per-frame GdiFlush/bitmap churn;
            // draw the lifted/expanding dock card right here so hovered dock items stay crisp above holiday art and never vanish.
            if (ActiveDock is { } activeDock && !activeDock.OverlayBounds.IsEmpty)
                activeDock.RenderOverlay(g, _theme);
        }
#endif

#if SONICROUTE_PLUGINS
        PluginPainter.Shared(this, g, _theme, windowRect, "main.overlay", overlay: true);
#endif
        if (!string.IsNullOrEmpty(_noticeText))
            RenderNoticeToast(g, widthDip, heightDip, _noticeText);

#if SONICROUTE_HOLIDAYS
        if (holiday?.NeedsAnimation == true) RequestAnimationFrame();
#endif

        if (layer != 0) g.PopRoundedLayer(layer);

        g.DrawRoundedRect(new UiRect(0.5f, 0.5f, widthDip - 1f, heightDip - 1f), radius, _theme.Border, 1f);
    }

    private void RenderMainUiContent(D2dTarget g, float widthDip, float heightDip, bool isApps)
    {
        var titleRect = new UiRect(0f, 0f, widthDip, UiMetrics.TitleBarHeight);
        RenderTitleBar(g, titleRect);

        float bodyY = UiMetrics.TitleBarHeight;
        float bodyH = MathF.Max(0f, heightDip - bodyY);

        var navClip = new UiRect(0f, bodyY, _sidebarWidth, bodyH);
        _pageViewport = new UiRect(navClip.Right, bodyY, MathF.Max(0f, widthDip - navClip.Right), bodyH);
        var dockPage = _activePage as IViewDockPage;
        if (dockPage == null) DrawNavigation(g, navClip);
        const float padLeft = 9f;
        float padRight = isApps ? 14f : 26f;
        float padTop = isApps ? 0f : 20f;
        float padBottom = isApps ? 10f : 20f;
        var contentRect = new UiRect(
            _pageViewport.X + padLeft,
            bodyY + padTop,
            MathF.Max(40f, _pageViewport.Width - padLeft - padRight),
            MathF.Max(40f, bodyH - padTop - padBottom)).Deflate(1f, isApps ? 0f : 1f, 1f, 1f);
        // The frozen RootBorder reserves 1 DIP on every side of the content presenter; the Apps canvas aligns flush with bodyY.

#if SONICROUTE_PLUGINS
        if (_extension != null || _activePage != null)
#else
        if (_activePage != null)
#endif
        {
            g.PushClip(_pageViewport);
            RenderMovingPage(g, contentRect, dockPage);
            g.PopClip();
            if (_activePage is IViewAnimationPatch { NeedsAnimationPatch: true }) RequestAnimationFrame();
        }

        if (dockPage != null) DrawNavigation(g, navClip);
    }

    private void DrawMainBackdrop(D2dTarget g, UiRect bounds, float radius, bool alreadyClipped = false)
    {
        var crop = _config.MainBackgroundPosition;
        float pixelsPerDip = DpiScale / MathF.Min(1f, crop.GetScale());
        var image = _config.MainBackgroundImage != null
            ? _host.Backgrounds.Get(shared: false, bounds.Width * pixelsPerDip, bounds.Height * pixelsPerDip)
            : null;
        var destination = image == null ? default : BackgroundPainter.ImageDestination(bounds, bounds, bounds,
            image.AspectRatio, panelPosition: crop);
        g.SetCustomBackdrop(BackgroundPainter.Paint(g, _theme, image, bounds, destination, radius, alreadyClipped), _theme);
    }

    private void DrawNavigationBackdrop(D2dTarget g, UiRect bounds)
    {
        if (g.HasCustomBackdrop)
            g.FillRect(bounds, _theme.WindowBgAlpha.WithAlphaFraction(.58f));
    }

    private void DrawNavigation(D2dTarget g, UiRect bounds)
    {
        if (bounds.Width <= 0.5f) return;
        g.PushClip(bounds);
        _hit.PushClip(bounds);
        DrawNavigationBackdrop(g, bounds);
        _navigationBounds = bounds;
        LayoutThemeSwitch(bounds);
        if (_layoutBuiltins != BuiltinCount) ResetNavigationMotion();
        float height = 20 + ItemOffset(NavigationCount - 1) + UiMetrics.NavItemHeight;
        var viewport = new UiRect(bounds.X, bounds.Y + 12, bounds.Width, Math.Max(0, _themeSwitchBounds.Y - bounds.Y - 16));
        if (height > viewport.Height + .5f)
        {
            _revealSelection |= _navScroll == null || viewport.Height < _navScroll.ViewportHeight;
            _navScroll ??= new();
            _navScroll.ContentHeight = height;
            _navScroll.ViewportHeight = viewport.Height;
            if (_revealSelection)
            {
                float top = ItemOffset(SelectedIndex) + 10;
                _navScroll.EnsureVisible(top, top + UiMetrics.NavItemHeight);
                _revealSelection = false;
            }
            _navScroll.Clamp();
        }
        else _navScroll = null;
        _navigationPatch = viewport.Deflate(3, 0, _navScroll?.MaxOffset > 0 ? 10 : 3, 0)
            with { Height = Math.Min(height, viewport.Height) };
        g.PushClip(_navigationPatch);
        _hit.PushClip(_navigationPatch);
        DrawNavigationItems(g, registerTargets: true);
        _hit.PopClip();
        g.PopClip();
        _navScroll?.Draw(g, _theme, _hit, "shell.navScroll", viewport, trackWidth: 10);
        DrawThemeSelector(g, registerTargets: true);
        _hit.PopClip();
        g.PopClip();
        float edge = bounds.Right - 0.5f;
        g.DrawLine(edge, bounds.Y, edge, bounds.Bottom, _theme.Border, 1f, roundCaps: false);
    }

    private UiDockRail? ActiveDock => (_activePage as IViewDockPage)?.Dock;

#if SONICROUTE_HOLIDAYS
    protected override UiRect RenderOverlayBounds => _holiday?.IsActive == true ? default : (ActiveDock?.OverlayBounds ?? default);
#else
    protected override UiRect RenderOverlayBounds => ActiveDock?.OverlayBounds ?? default;
#endif

    protected override string? RenderOverlayFocusId => ActiveDock?.OverlayFocusId;

    protected override void OnRenderOverlay(D2dTarget g)
    {
        if (ActiveDock is { } dock)
        {
            dock.RenderOverlay(g, _theme);
            if (_noticeText is { Length: > 0 } notice)
                RenderNoticeToast(g, WidthDip, HeightDip, notice);
        }
    }
#if SONICROUTE_HOLIDAYS
    private HolidayEffectHost? SyncHoliday(bool visible) =>
        HolidayEffectHost.Sync(ref _holiday, _config, visible && !IsMinimized, _clientAnimationsEnabled, _theme.HighContrastScrollInk != null);
#endif

    private void RenderTitleBar(D2dTarget g, UiRect rect)
    {
        float textW = D2dSharedContext.Instance.MeasureText(WindowTitle, UiMetrics.FontFamily, 13.5f, 600, 200f, 32f, false).Width;
        var pillRect = new UiRect(8f, (rect.Height - 28f) * 0.5f, textW + 16f, 28f);
        string toggleTip = L10n.T(_config.MainSidebarCollapsed ? "Window.ExpandNavigation" : "Window.CollapseNavigation");
        _hit.Add("shell.titleToggle", pillRect, UiCursorKind.Hand, toggleTip + "\n" + L10n.T("Window.DragToMove"));

        bool pillHot = _hit.IsHover("shell.titleToggle");
        if (pillHot) g.FillRoundedRect(pillRect, UiMetrics.ControlRadius(7f), _theme.NavHover);
        UiColor titleFg = _titleTextPressed ? _theme.TextPrimary.WithAlphaFraction(0.7f) : _theme.TextPrimary;
        g.DrawText(WindowTitle, pillRect, titleFg, 13.5f, 600, UiTextAlign.Center, UiVertAlign.Center);
#if SONICROUTE_HOLIDAYS
        _logoOrnamentRect = new UiRect(pillRect.X + 7f, pillRect.Y + 4f, textW, 20f);
#endif

        float btnW = 46f, btnH = 30f;
        float btnY = (rect.Height - btnH) * 0.5f;
        float closeX = rect.Right - 10f - btnW;
        float maxX = closeX - btnW;
        float minX = maxX - btnW;

        float dragRight = minX;

        if (_host.Updates.ShouldNotify)
        {
            string updText = string.Format(L10n.T("Upd.Notice"), _host.Updates.Release?.Tag ?? "");
            float measuredUpd = D2dSharedContext.Instance.MeasureText(updText, UiMetrics.FontFamily, 12f, 600, 260f, 28f, false).Width;
            float updW = Math.Clamp(measuredUpd + 24f, 80f, 300f);
            float updX = minX - 12f - updW;
            if (updX > pillRect.Right + 12f)
            {
                var updRect = new UiRect(updX, (rect.Height - 28f) * 0.5f, updW, 28f);
                UiPrimitives.DrawSecondaryButton(g, _theme, _hit, "shell.updateNotice", updRect, updText, fontSize: 12f, radius: 7f, active: true, tooltip: L10n.T("Upd.Available"));
                dragRight = updRect.X;
            }
        }

        float dragLeft = pillRect.Right + 4f;
#if SONICROUTE_PLUGINS
        float actionsWidth = PluginPainter.MeasureSharedWidth("main.header.actions", MathF.Max(0f, dragRight - dragLeft - 88f));
        if (actionsWidth > 0f)
        {
            var actionsRect = new UiRect(dragRight - actionsWidth - 4f, btnY, actionsWidth, btnH);
            PluginPainter.Shared(this, g, _theme, actionsRect, "main.header.actions");
            dragRight = actionsRect.X - 4f;
        }
#endif
        if (dragRight > dragLeft)
            _hit.Add("shell.titleDrag", new UiRect(dragLeft, 0f, dragRight - dragLeft, rect.Height), UiCursorKind.Arrow);
        DrawCaptionButton(g, "shell.min", new UiRect(minX, btnY, btnW, btnH), UiIcon.Minimize, false, L10n.T("Window.Minimize"));
        DrawCaptionButton(g, "shell.max", new UiRect(maxX, btnY, btnW, btnH), IsMaximized ? UiIcon.Restore : UiIcon.Maximize, false,
            L10n.T(IsMaximized ? "Window.Restore" : "Window.Maximize"));
        DrawCaptionButton(g, "shell.close", new UiRect(closeX, btnY, btnW, btnH), UiIcon.Close, true, L10n.T("Window.Close"));
    }

    private void DrawCaptionButton(D2dTarget g, string id, UiRect rect, UiIcon icon, bool isClose, string tooltip)
    {
        _hit.Add(id, rect, UiCursorKind.Hand, tooltip);
        bool hot = _hit.IsHover(id);
        bool down = _hit.IsActive(id);

        if (hot)
        {
            UiColor bg = isClose ? UiColor.FromRgb(0xE8, 0x11, 0x23) : _theme.NavHover;
            if (down) bg = bg.WithAlphaFraction(0.75f);
            g.FillRoundedRect(rect, UiMetrics.ControlRadius(7f), bg);
        }

        UiColor fg = (hot && isClose)
            ? UiColor.White
            : hot ? _theme.TextPrimary : (g.HasCustomBackdrop ? _theme.BackdropSecondaryText : _theme.TextSecondary);
        if (down && !isClose) fg = fg.WithAlphaFraction(0.7f);

        var iconBox = new UiRect(rect.CenterX - 5.5f, rect.CenterY - 5.5f, 11f, 11f);
        g.DrawIcon(icon, iconBox, fg, 1.5f);
    }

    private void RenderNoticeToast(D2dTarget g, float widthDip, float heightDip, string text)
    {
        float maxW = MathF.Min(460f, widthDip - 64f);
        var size = D2dSharedContext.Instance.MeasureText(text, UiMetrics.FontFamily, 12.5f, 600, maxW - 28f, 44f, wrap: true);
        float pillW = Math.Clamp(size.Width + 28f, 120f, maxW);
        float pillH = MathF.Max(32f, size.Height + 14f);
        float pillRadius = MathF.Min(16f, pillH * 0.5f);
        var rect = new UiRect((widthDip - pillW) * 0.5f, heightDip - pillH - 18f, pillW, pillH);

        g.FillRoundedRect(rect, pillRadius, _theme.SurfaceBg);
        g.DrawRoundedRect(rect, pillRadius, _theme.Accent, 1.2f);
        g.DrawText(text, rect.Deflate(14f, 4f), _theme.TextPrimary, 12.5f, 600, UiTextAlign.Center, UiVertAlign.Center, wrap: true, ellipsis: false);
    }

    protected override void OnPointerMove(float xDip, float yDip, bool leftDown)
    {
#if SONICROUTE_HOLIDAYS
        if (leftDown && _holiday?.DragMascotTo(xDip, yDip, new UiRect(0f, 0f, WidthDip, HeightDip), HolidaySurfaceKind.MainWindow) == true)
        {
            SetCursorKind(UiCursorKind.Hand);
            if (_holiday.NeedsAnimation) RequestAnimationFrame();
            else Invalidate();
            return;
        }
#endif
        if (_titleTextPressed && leftDown)
        {
            if (MathF.Abs(xDip - _pressStartX) >= 4f || MathF.Abs(yDip - _pressStartY) >= 4f)
            {
                _titleTextPressed = false;
                ReleasePointerCapture();
                if (!IsMaximized) BeginWindowMoveDrag();
                return;
            }
        }
        else if (_titleBarPressed && leftDown)
        {
            if (MathF.Abs(xDip - _pressStartX) >= 4f || MathF.Abs(yDip - _pressStartY) >= 4f)
            {
                _titleBarPressed = false;
                ReleasePointerCapture();
                if (!IsMaximized) BeginWindowMoveDrag();
                return;
            }
        }

        if (leftDown && _navScroll?.Dragging == true)
        {
            if (_navScroll.DragMove(yDip)) Invalidate();
            return;
        }
        string? previousHover = _hit.Hovered?.Id;
        bool hoverChanged = _hit.UpdateHover(xDip, yDip);
        string? hovered = _hit.Hovered?.Id;
        if (hoverChanged && (IsNavigationItem(previousHover) || IsNavigationItem(hovered)))
        {
            UpdateNavigationPointer();
            hoverChanged = !IsPlainNavigationHover(previousHover) || !IsPlainNavigationHover(hovered);
        }
        if (_hit.Hovered is { } hit) SetCursorKind(hit.Cursor);
        else SetCursorKind(UiCursorKind.Arrow);

        bool pageChanged = _activePage?.OnPointerMove(xDip, yDip, leftDown) ?? false;
        if (ActiveDock is { } dock)
        {
            if (!leftDown) pageChanged |= dock.UpdateHover(HasOpenModal ? null : _hit.Hovered?.Id);
            if (hoverChanged && IsPlainDockHover(previousHover) && IsPlainDockHover(_hit.Hovered?.Id))
                hoverChanged = false;
            SyncPageAnimation();
        }
        else if (_pressedPage != null) SyncPageAnimation();
        if (hoverChanged || pageChanged) Invalidate();
    }

    private bool IsPlainDockHover(string? id) =>
        id is null or "canvas.bg" || ActiveDock?.OwnsItem(id) == true;

    private bool IsPlainNavigationHover(string? id) => IsNavigationItem(id) || IsPlainDockHover(id);

    protected override void OnPointerLeave()
    {
        string? previous = _hit.Hovered?.Id;
        bool redraw = !IsPlainNavigationHover(previous);
        _hit.ClearHover();
        if (IsNavigationItem(previous)) UpdateNavigationPointer();
        SetCursorKind(UiCursorKind.Arrow);
        if (ActiveDock is { } dock)
        {
            redraw |= dock.UpdateHover(null);
            SyncPageAnimation();
        }
        if (redraw) Invalidate();
    }

    protected override bool ConsumeMouseActivationClick(int mouseMessage)
    {
        if (mouseMessage is not (0x0201 or 0x0203) || _activeNumericCombo is not { IsVisible: true } popup ||
            !GetCursorPos(out var cursor)) return false;
        var (x, y) = ScreenToDip(cursor.X, cursor.Y);
        if (!popup.Anchor.Contains(x, y)) return false;
        // Consume the opening field's click so activation cannot reopen the dropdown on release.
        popup.CloseWindow();
        return true;
    }

    protected override void OnPointerDown(UiPointerEventArgs e)
    {
        if (_inlineEdit.IsOpen && !ActiveInlineEditRect.Contains(e.X, e.Y))
        {
            CloseInlineEdit(commit: true);
            if (!IsVisible || IsDisposed) return;
        }

        var hit = _hit.HitTest(e.X, e.Y);
        if (!_pageViewport.Contains(e.X, e.Y)) _activePage?.OnFocusLost();
        if (e.Button != UiMouseButton.Left)
        {
            if (_activePage?.OnPointerDown(e, hit?.Id) == true) Invalidate();
            return;
        }
        _hit.ActiveId = hit?.Id;
        if (hit?.Id == "shell.navScroll" && _navScroll?.BeginDrag(e.Y) == true)
        {
            Invalidate();
            return;
        }
        if (IsNavigationItem(hit?.Id))
        {
            _hit.UpdateHover(e.X, e.Y);
            UpdateNavigationPointer();
        }
        else if (hit != null) Invalidate();

#if SONICROUTE_HOLIDAYS
        if (HolidayEffectHost.IsMascotHit(hit?.Id) && _holiday?.TryBeginMascotDrag(hit!.Value.Id, e.X, e.Y) == true)
        {
            SetCursorKind(UiCursorKind.Hand);
            if (_holiday.NeedsAnimation) RequestAnimationFrame();
            Invalidate();
            return;
        }
#endif

        if (hit?.Id == "shell.titleToggle")
        {
            _titleTextPressed = true;
            _pressStartX = e.X;
            _pressStartY = e.Y;
            return;
        }
        if (hit?.Id == "shell.titleDrag")
        {
            if (e.ClickCount >= 2)
            {
                ReleasePointerCapture();
                ToggleMaximize();
                return;
            }
            _titleBarPressed = true;
            _pressStartX = e.X;
            _pressStartY = e.Y;
            return;
        }

        _pressedPage = _pageViewport.Contains(e.X, e.Y) ? _activePage : null;
        if (_pressedPage?.OnPointerDown(e, hit?.Id) == true)
        {
            SyncPageAnimation();
            Invalidate();
        }
    }

    protected override void OnPointerUp(UiPointerEventArgs e)
    {
        if (e.Button != UiMouseButton.Left) return;
        _navScroll?.EndDrag();

#if SONICROUTE_HOLIDAYS
        if (_holiday?.EndMascotDrag() == true)
        {
            _hit.ActiveId = null;
            if (_holiday.NeedsAnimation) RequestAnimationFrame();
            Invalidate();
            return;
        }
#endif

        var page = _pressedPage;
        _pressedPage = null;
        var releasedId = _hit.HitTest(e.X, e.Y)?.Id;
        var clickId = releasedId == _hit.ActiveId ? releasedId : null;
        bool navPress = IsNavigationItem(_hit.ActiveId);
        if (_hit.ActiveId != null && !navPress) Invalidate();
        _hit.ActiveId = null;
        if (navPress) UpdateNavigationPointer();

        if (page != null)
        {
            if (page == _activePage && page.OnPointerUp(e, clickId)) Invalidate();
            SyncPageAnimation();
            return;
        }

        if (_titleTextPressed)
        {
            _titleTextPressed = false;
            if (clickId == "shell.titleToggle" && MathF.Abs(e.X - _pressStartX) < 4f && MathF.Abs(e.Y - _pressStartY) < 4f)
                ToggleSidebar();
            Invalidate();
            return;
        }
        if (_titleBarPressed)
        {
            _titleBarPressed = false;
            Invalidate();
            return;
        }

        ActivateShellControl(clickId);
    }

    private bool ActivateShellControl(string? clickId)
    {
#if SONICROUTE_PLUGINS
        if (ExtensionAt(clickId) is { } page) { Navigate(MainNavTab.Plugins, page); return true; }
#endif
        if (clickId is "shell.mode.system" or "shell.mode.light" or "shell.mode.dark")
        {
            SelectThemeMode(clickId);
            return true;
        }
        switch (clickId)
        {
            case "shell.min": MinimizeWindow(); break;
            case "shell.max": ToggleMaximize(); break;
            case "shell.close": Hide(); break;
            case "shell.updateNotice": OpenUpdateSettings(); break;
            case "nav.Apps": NavigateTo(MainNavTab.Apps); break;
#if SONICROUTE_PHONE
            case "nav.Devices":
                ((PhoneDevicePageView)GetPage(MainNavTab.Devices)).ShowConfigurationPage();
                NavigateTo(MainNavTab.Devices);
                break;
#endif
            case "nav.Hotkeys": NavigateTo(MainNavTab.Hotkeys); break;
            case "nav.Theme": NavigateTo(MainNavTab.Theme); break;
            case "nav.Settings": NavigateTo(MainNavTab.Settings); break;
            case "nav.Automation": NavigateTo(MainNavTab.Automation); break;
#if SONICROUTE_PLUGINS
            case "nav.Plugins": NavigateTo(MainNavTab.Plugins); break;
#endif
            case "nav.Experimental": NavigateTo(MainNavTab.Experimental); break;
            default: return false;
        }
        return true;
    }

    protected override void OnMouseWheel(float xDip, float yDip, float delta, bool horizontal)
    {
        if (!horizontal && _navScroll is { MaxOffset: > 0 } scroll && _navigationBounds.Contains(xDip, yDip) && yDip < _themeSwitchBounds.Y)
        {
            scroll.OnWheel(delta);
            _hit.ClearHover();
            UpdateNavigationPointer();
            Invalidate();
            return;
        }
        if (_activePage?.OnMouseWheel(xDip, yDip, delta, horizontal) == true)
        {
            if (_pressedPage != null) SyncPageAnimation();
            Invalidate();
        }
    }

    protected override bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        if (_activePage?.OnKeyDown(vk, ctrl, shift, alt) == true ||
            (!ctrl && !alt && _hit.TryGetFocus(out var item, out _) && _activePage?.OnFocusedKey(item.Id, vk) == true))
        {
            SyncPageAnimation();
            Invalidate();
            return true;
        }
        return false;
    }

    protected override bool OnKeyUp(int vk)
    {
        string? id = _hit.TryGetFocus(out var item, out _) ? item.Id : null;
        if (_activePage?.OnFocusedKeyUp(id, vk) != true) return false;
        SyncPageAnimation();
        Invalidate();
        return true;
    }

    private void OnUpdatesChanged(string? _)
    {
        _host.TryPost(() =>
        {
            if (!IsDisposed && IsVisible) Invalidate();
        });
    }

    private void ToggleSidebar()
    {
        _config.MainSidebarCollapsed = !_config.MainSidebarCollapsed;
        if (!ConfigService.TryCommit(_config))
        {
            ShowNotice(L10n.T("Tray.SaveFailed"));
            return;
        }

        _sidebarMotion.Set(_sidebarWidth);
        _sidebarMotion.RetargetSoft(SidebarTargetWidth, Stopwatch.GetTimestamp(), ClientAreaAnimationsEnabled() ? SidebarDuration : 0);
        if (_sidebarMotion.Running) RequestAnimationFrame();
        else _sidebarWidth = _sidebarMotion.Value;
        Invalidate();
    }

    private void BeginWindowMoveDrag()
    {
        if (Handle != 0)
            SendMessageW(Handle, WmSysCommand, ScMoveCaption, 0);
    }

    private IViewPage GetPage(MainNavTab tab)
    {
        if (!_pages.TryGetValue(tab, out var page))
        {
            page = _pageFactory(tab, this);
            _pages[tab] = page;
        }
        return page;
    }

    private void ActivateCurrentPage()
    {
#if SONICROUTE_PLUGINS
        if (_extension != null) return;
#endif
        var page = GetPage(_currentTab);
        _activePage = page;
        if (IsVisible) _activePage.OnActivated();
        _pageAnimationAt = 0;
        SyncPageAnimation();
    }

    private void EnsureValidTab()
    {
        if (_currentTab == MainNavTab.Experimental && !(_config.ExperimentalUnlocked && _config.ExperimentalMode))
            NavigateTo(MainNavTab.Settings);
    }

    public void ClosePopups()
    {
        if (_activeMenu is { IsVisible: true }) _activeMenu.CloseWindow();
        _activeMenu = null;
        ComboPopupWindow.Close(ref _activeCombo);
        _activeNumericCombo?.Dispose();
        _activeNumericCombo = null;
        _activePage?.ClosePopups();
    }



    private void OnInlineTextChanged(string tag, string text) => _inlineTextChanged?.Invoke(text);

    private void OnInlineCommitted(string tag, string text, bool viaEnter)
    {
        var cb = _inlineCommitted;
        _inlineTextChanged = null;
        _inlineCommitted = null;
        cb?.Invoke(text, viaEnter);
        if (IsVisible) Invalidate();
    }

    private static nint LoadAppIconHandle()
    {
        try
        {
            var icon = NativeAppIconService.GetBrandIcon();
            if (icon is { } bmp)
                return SonicRoute.Native.Graphics.WicIconLoader.CreateIconFromBgra32(bmp.BgraPixels, bmp.Width, bmp.Height);
        }
        catch { }
        return 0;
    }

    public override void Dispose()
    {
        if (!IsDisposed)
        {
            CapturePlacementState();
            FlushPlacementSave();
        }
        _placementSaveTimer?.Dispose();
        _placementSaveTimer = null;
#if SONICROUTE_HOLIDAYS
        HolidayEffectHost.Unload(ref _holiday);
#endif
        _historyViewer?.Close();
        _licenseViewer?.Close();
        _host.Updates.Changed -= OnUpdatesChanged;
        _noticeTimer?.Dispose();
        _noticeTimer = null;
        ClosePopups();
        CloseInlineEdit(commit: true);
        _inlineEdit.TextChanged -= OnInlineTextChanged;
        _inlineEdit.Committed -= OnInlineCommitted;
        _inlineEdit.Dispose();
        foreach (var page in _pages.Values)
            page.Dispose();
        _pages.Clear();
        _activePage = null;
        if (_appIconHandle != 0)
        {
            DestroyIcon(_appIconHandle);
            _appIconHandle = 0;
        }
        base.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint pt);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint hIcon);
}
