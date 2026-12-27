using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Graphics;
using SonicRoute.Native.Ui;
#if SONICROUTE_HOLIDAYS
using SonicRoute.Native.Ui.Holidays;
#endif
#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
#endif

namespace SonicRoute.Native.Product.Views;

/// <summary>
/// High-fidelity Direct2D Quick Panel window matching WPF QuickPanelModernWindow 1.36.
/// Window transitions reuse the layered surface. The peak meter runs only while visible.
/// </summary>
internal sealed partial class QuickPanelWindow : LayeredWindow
{
    private static readonly int[] PresetPercentages = [25, 50, 75, 100];
    private static readonly StringComparer IdCmp = StringComparer.OrdinalIgnoreCase;
    private const float ExpandedDeviceInset = 10f;

    private sealed class AppRowState
    {
        public required AudioAppInfo App;
        public AppRowState[]? Children;
        public AudioGroup? MemberOf;
        public required string Identity;
        public required string HitKey;
        public int Pid;
        public bool IsExternal;
        public string DisplayName = "";
        public int Volume = 100;
        public bool Muted;
        public bool Available = true;
        public bool CanMeasurePeak => Available && !Muted;
        public float Peak;
        public float PaintedPeak;
        public bool PeakVisible;
#if SONICROUTE_PHONE
        public bool ExternalPeakTarget;
        public long PeakFrame;
        public float FramePeak;
#endif
        public bool Expanded;
        public string NativeOutputId = AudioService.SystemDefaultDeviceId;
        public Endpoint[] OutputDevices = [];
        public HashSet<string> SelectedOutputs = new(IdCmp);
        public string? OutputAnchor;
        public string NativeInputId = AudioService.SystemDefaultInputDeviceId;
        public string? CachedOutputLabel;
#if SONICROUTE_PHONE
        public byte[]? ExternalIconBgra;
        public int ExtIconW, ExtIconH, ExtIconVer;
#endif
    }

    private static bool SameAppSession(AppRowState a, AppRowState b) =>
        a.Identity == b.Identity && a.App.ExternalSourceId == b.App.ExternalSourceId;

    private static readonly string VersionLabel = "v" + BuildIdentity.ProductVersion;
    private readonly ApplicationHost _host;
    private readonly AppConfig _config;
    private readonly Action? _onOpenMain;
    internal override void ApplyTheme(UiThemePalette theme)
    {
        _theme = theme;
        if (IsVisible)
        {
#if SONICROUTE_HOLIDAYS
            _clientAnimationsEnabled = ClientAreaAnimationsEnabled();
            if (SyncHoliday(true)?.NeedsAnimation == true) RequestAnimationFrame();
#endif
            Invalidate();
        }
#if SONICROUTE_HOLIDAYS
        else
        {
            HolidayEffectHost.Unload(ref _holiday);
        }
#endif
    }

    protected override UiHitMap InputMap => _hit;
    protected override bool ShowOwnedWindowTooltips => false;
    private readonly UiHitMap _hit = new();
    private readonly UiScrollState _scroll = new();
    private string? _displayedMasterId;
#if SONICROUTE_PHONE
    private readonly PhoneAppIconCache _phoneIcons;
#endif



    private UiThemePalette _theme;
    private OutputVolumesPopupWindow? _outputVolumesPopup;
#if SONICROUTE_PHONE
    private PhoneAudioWindowView? _phoneCompanion;
#endif
    private ComboPopupWindow? _comboPopup;
    private PopupMenuWindow? _presetMenu;

    private Endpoint[] _outputs = [];
    private Endpoint[] _inputs = [];
    private string? _defaultOutputId;
    private string? _panelOutputId;
    private int _masterVolume = 100;
    private bool _masterMuted;
    private Dictionary<string, bool> _captureMuted = new(IdCmp);
    private bool _globalMicMuted;
    private bool _micKnown;

    private List<AppRowState> _rows = new();
    private string? _expandedAppId;
    private readonly Dictionary<string, DeviceReveal> _deviceReveals = new(StringComparer.Ordinal);
    private string? _revealScrollId;
    private readonly Dictionary<string, float> _smoothedPeaks = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Identity, Flow Flow), long> _pendingRoutes = new();
    private Task _inputWrites = Task.CompletedTask;
    private Task _externalOutputWrites = Task.CompletedTask;
    private long _routeRevision;
    private long _defaultDeviceRequest;
    private string? _deviceError;

    private bool _pinned;
    private bool _loading;
    private bool _refreshQueued;
    private bool _eventsSubscribed;
    private PanelPeakMeter? _peakMeter;
    private readonly HashSet<int> _peakTargets = [];
    private bool _localPeakDecay;
#if SONICROUTE_PHONE
    private bool _externalPeakSubscribed;
    private bool _externalPeakSampling;
    private long _peakFrame;
    private int _externalPeakWakePending;
#endif
    private uint _peakTimerInterval;
    private int _draggingRowIdx = -1;
    private bool _draggingMaster;
    private UiRect _draggingSliderRect;
    private string? _rightPressId;

#if SONICROUTE_PHONE
    private int _pendingDragRowIdx = -1;
    private bool _pendingSystemDrag;
    private float _appDragStartDipX;
    private float _appDragStartDipY;
    private bool _draggingCrossDevice;
    private DragIconWindow? _dragIcon;
    private UiRect _phoneDropBounds;
    private bool _showPhoneDrop;
    private bool _airPlayDrop;
    private bool _sharedOnlyDrop;
    private AndroidAudioSource? _androidDrag;
    private bool? _sharedDrop;
#endif

    private bool _resizingHeight;
    private bool _resizingTopEdge;
    private float _resizeStartMouseScreenY;
    private float _resizeStartHeightDip;
    private int _resizeStartTopPx;

    private bool _adjustMode;
    private bool _adjustDragging;
    private float _adjustDragStartScreenX;
    private float _adjustDragStartScreenY;
    private int _adjustDragWinStartX;
    private int _adjustDragWinStartY;
    private int _adjustOrigLeftPx;
    private int _adjustOrigTopPx;

#if SONICROUTE_HOLIDAYS
    // Lazy holiday Easter egg host (null on non-holiday days)
    private HolidayEffectHost? _holiday;
    private bool _clientAnimationsEnabled = true;
    private bool _windowActive = true;
    private bool _holidayOnlyAdvance;
    private int _staticHitCount;
    private UiRect _logoOrnamentRect;
#endif


    internal event Action? OnDismissRequested;
    internal bool IsPinned => _pinned;
    internal bool HasOpenModal =>
        (_comboPopup is { IsDisposed: false, IsVisible: true })
        || (_presetMenu is { IsDisposed: false, IsVisible: true })
        || (_outputVolumesPopup is { IsPanelOpen: true, HasOpenModal: true })
        || (PluginInput?.HasOpenPopup == true)
#if SONICROUTE_PHONE
        || (_phoneCompanion is { IsPanelOpen: true, HasOpenModal: true })
#endif
        ;

    internal QuickPanelWindow(
        ApplicationHost host,
        AppConfig config,
        Action? onOpenMain = null,
        Action? onDismissRequested = null)
        : base(UiMetrics.QuickPanelSurfaceWidth, Math.Clamp(config.QuickPanelHeight, 350, 850), UiMetrics.QuickPanelSurfaceWidth, UiMetrics.QuickPanelMinHeight)
    {
        _host = host;
#if SONICROUTE_PHONE
        _phoneIcons = new(host, 64, Invalidate);
#endif
        _config = config;
        _onOpenMain = onOpenMain;
        if (onDismissRequested != null) OnDismissRequested += onDismissRequested;
        _theme = UiThemePalette.Resolve(config);
        TopMost = true;
        ToolWindow = true;
        NoActivate = false;
    }

    internal void ApplyThemeAndSettings()
    {
        _theme = UiThemePalette.Resolve(_config);
        foreach (var reveal in _deviceReveals.Values) reveal.Source = null;
        _outputVolumesPopup?.ApplyTheme(_theme);
#if SONICROUTE_PHONE
        _phoneCompanion?.ApplyTheme(_theme);
#endif
        if (IsVisible)
        {
            ApplyConfiguredBounds();
            if (!_config.ShowAppPeakMeter)
            {
                StopPeakSampling();
                UpdatePeakTimer();
            }
#if SONICROUTE_HOLIDAYS
            if (SyncHoliday(true)?.NeedsAnimation == true) RequestAnimationFrame();
            InvalidateUiLayerCache();
#endif
            RefreshData();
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

    internal void ShowQuickPanel(bool animate = true)
    {
        _theme = UiThemePalette.Resolve(_config);
        EnsureCreated(L10n.T("Qp.Panel"));
        if (!IsVisible) ApplyConfiguredBounds();

        UpdateSharedBackgroundLayout();
        ShowAnimatedPanel(animate: animate);
        RefreshData();
        SyncCompanionsVisibility();
    }

    internal bool IsAdjusting => _adjustMode;

    internal void BeginAdjust()
    {
        ShowQuickPanel(animate: false);
        _adjustMode = true;
        _host.NotifyAdjustmentChanged();
        _adjustDragging = false;
        _adjustOrigLeftPx = LeftPx;
        _adjustOrigTopPx = TopPx;
        if (_outputVolumesPopup is { IsPanelOpen: true }) _outputVolumesPopup.Hide();
        UpdateSharedBackgroundLayout();
        _host.PublishOsd(L10n.T("Exp.PanelPosDragTitle"), L10n.T("Exp.PanelPosHint"), success: true);
        Invalidate();
    }

    internal void RefreshData()
    {
        if (IsDisposed) return;
        if (_loading)
        {
            _refreshQueued = true;
            return;
        }
        _loading = true;
        _refreshQueued = false;

        bool needOutputName = _config.QuickPanelUseLegacyAppRows
            ? _config.QuickPanelCompactShowOutputName
            : _config.QuickPanelShowOutputName;
        bool includeInputs = _config.ExperimentalMic && _config.MicInPanel;
        string? expandedId = _expandedAppId;
        string? panelOutputSnapshot = _panelOutputId;
        long readRevision = _host.EndpointWriteRevision;
        long routesAtRead = _routeRevision;
        long volumeAtRead = _host.AppVolumeRevision;

        _ = Task.Run(() =>
        {
            Endpoint[] render = [];
            Endpoint[] allRenderWithPhone = [];
            Endpoint[] capture = [];
            string? defId = null;
            int masterVol = 100;
            bool masterMute = false;
            var nextCaptureMuted = new Dictionary<string, bool>(IdCmp);
            var newRows = new List<AppRowState>();

            try
            {
                render = ProductAudio.Devices(Flow.Render);
                allRenderWithPhone = _host.Audio.RenderDevicesWithPhone(windows: render, includePhoneCurrent: true);
                defId = render.Length > 0 ? ProductAudio.DefaultId(Flow.Render) : null;
                string? validPanelId = panelOutputSnapshot != null && render.Any(d => IdCmp.Equals(d.Id, panelOutputSnapshot))
                    ? panelOutputSnapshot : defId;
                string? targetEndpoint = _config.PanelChangeSystemDefault ? defId : validPanelId;
                try
                {
                    var mv = _host.Audio.Volume(Flow.Render, targetEndpoint, 0);
                    masterVol = mv.Percent;
                    masterMute = mv.Muted;
                }
                catch { }

                // Live capture mute state always synced to match WPF QuickPanelModernWindow
                try
                {
                    capture = ProductAudio.Devices(Flow.Capture);
                    foreach (var d in capture)
                        nextCaptureMuted[d.Id] = _host.Audio.Volume(Flow.Capture, d.Id).Muted;
                }
                catch { }

                var apps = _host.Audio.Apps(refresh: false, includeOfflineExternal: true);
                foreach (var app in apps)
                {
                    if (!app.IsExternal && !ProductAudio.IsLocalQuickPanelApp(app, _config))
                        continue;
#if SONICROUTE_PHONE
                    if (app.IsExternal && !PluginHost.IsSource(app) && _host.Audio.ExternalAudio?.IsQuickPanelSourceVisible(app, _config) != true)
                        continue;
#endif

                    int pid = checked((int)app.ProcessId);
                    string label = ProductAudio.QuickPanelLabel(app, _config);

                    int vol = 0;
                    bool muted = false;
                    bool avail = !app.IsExternalOffline;
                    try
                    {
                        var vs = _host.Audio.Volume(app);
                        if (vs.Percent < 0)
                        {
                            avail = false;
                            vol = 0;
                        }
                        else
                        {
                            vol = vs.Percent;
                            muted = vs.Muted;
                        }
                    }
                    catch
                    {
                        avail = false;
                        vol = 0;
                    }

                    bool expanded = string.Equals(expandedId, app.Identity, StringComparison.Ordinal);
                    string nativeOut = AudioService.SystemDefaultDeviceId;
                    HashSet<string> selectedOuts = new(IdCmp);
                    string nativeIn = AudioService.SystemDefaultInputDeviceId;

                    if (expanded || needOutputName)
                    {
                        try
                        {
                            string? persisted = _host.Audio.ReadRoute(app, Flow.Render);
                            nativeOut = string.IsNullOrWhiteSpace(persisted) || AudioService.IsSystemDefault(persisted)
                                ? AudioService.SystemDefaultDeviceId
                                : AudioPolicyConfig.UnpackDeviceId(persisted);
                            foreach (string s in _host.Audio.GetSelectedOutputs(app))
                                selectedOuts.Add(s);
                        }
                        catch { }
                    }
                    if (selectedOuts.Count == 0) selectedOuts.Add(nativeOut);

                    if (expanded && includeInputs && !app.IsExternal)
                    {
                        try
                        {
                            string? persistedIn = _host.Audio.ReadRoute(app, Flow.Capture);
                            nativeIn = string.IsNullOrWhiteSpace(persistedIn) || AudioService.IsSystemDefault(persistedIn)
                                ? AudioService.SystemDefaultInputDeviceId
                                : AudioPolicyConfig.UnpackDeviceId(persistedIn);
                        }
                        catch { }
                    }

                    var outputDevices = app.IsExternal
                        ? _host.Audio.RenderDevicesWithPhone(app, render)
                        : allRenderWithPhone;
                    string? outLabel = needOutputName ? ResolveDeviceDisplayName(outputDevices, nativeOut) : null;

                    newRows.Add(new AppRowState
                    {
                        App = app,
                        Identity = app.Identity,
                        HitKey = Uri.EscapeDataString(app.ExternalSourceId ?? app.Identity),
                        Pid = pid,
                        IsExternal = app.IsExternal,
                        DisplayName = label,
                        Volume = vol,
                        Muted = muted,
                        Available = avail,
                        Expanded = expanded,
                        NativeOutputId = nativeOut,
                        OutputDevices = outputDevices,
                        SelectedOutputs = selectedOuts,
                        NativeInputId = nativeIn,
                        CachedOutputLabel = outLabel,
                    });
                }
                ProjectGroups(newRows, allRenderWithPhone);
            }
            catch { }

            _host.TryPost(() =>
            {
                _loading = false;
                if (IsDisposed) return;

                if (_draggingRowIdx >= 0 && _draggingRowIdx < _rows.Count)
                {
                    var draggingOld = _rows[_draggingRowIdx];
                    if (_draggingRowIdx < newRows.Count && SameAppSession(newRows[_draggingRowIdx], draggingOld))
                        newRows[_draggingRowIdx].Volume = draggingOld.Volume;
                    else
                    {
                        _draggingRowIdx = -1;
                        _hit.ActiveId = null;
                        _host.FlushVolumeWrites();
                    }
                }
#if SONICROUTE_PHONE
                if (_pendingDragRowIdx >= 0 && (_pendingDragRowIdx >= newRows.Count ||
                    !SameAppSession(_rows[_pendingDragRowIdx], newRows[_pendingDragRowIdx])))
                    _pendingDragRowIdx = -1;
#endif

                _outputs = render;
                _inputs = capture;
                _defaultOutputId = defId;
                if (_panelOutputId == null || !render.Any(d => IdCmp.Equals(d.Id, _panelOutputId)))
                    _panelOutputId = defId;
                string? masterId = _config.PanelChangeSystemDefault ? defId : _panelOutputId;
                bool sameMaster = IdCmp.Equals(_displayedMasterId, masterId);
                bool keepMaster = (sameMaster && (_draggingMaster || readRevision != _host.EndpointWriteRevision))
                    || _host.EndpointVolumePending(masterId);
                _displayedMasterId = masterId;
                if (!keepMaster)
                {
                    _masterVolume = masterVol;
                    _masterMuted = masterMute;
                }
                var mergedCapture = new Dictionary<string, bool>(nextCaptureMuted.Count, IdCmp);
                foreach (var (id, muted) in nextCaptureMuted)
                    mergedCapture[id] = _host.EndpointVolumePending(Flow.Capture, id) && _captureMuted.TryGetValue(id, out bool prevMuted)
                        ? prevMuted : muted;
                _captureMuted = mergedCapture;
                _micKnown = mergedCapture.Count > 0;
                if (!_host.GlobalMicMutePending && (readRevision == _host.EndpointWriteRevision ||
                    !mergedCapture.Keys.Any(id => _host.EndpointVolumePending(Flow.Capture, id))))
                    _globalMicMuted = _micKnown && mergedCapture.Values.All(m => m);
                _smoothedPeaks.Clear();
                foreach (var previous in _rows)
                    if (previous.Peak > 0f) _smoothedPeaks[previous.Identity] = previous.Peak;
                foreach (var next in newRows)
                {
                    next.Expanded = next.Identity == _expandedAppId;
                    var previous = _rows.Find(r => r.Identity == next.Identity);
                    if (previous == null) continue;
                    if (routesAtRead != _routeRevision || _pendingRoutes.ContainsKey((next.Identity, Flow.Render)))
                    {
                        next.NativeOutputId = previous.NativeOutputId;
                        next.SelectedOutputs = previous.SelectedOutputs;
                        next.CachedOutputLabel = previous.CachedOutputLabel;
                    }
                    next.OutputAnchor = previous.OutputAnchor;
                    if (routesAtRead != _routeRevision || _pendingRoutes.ContainsKey((next.Identity, Flow.Capture)))
                        next.NativeInputId = previous.NativeInputId;
                    if (volumeAtRead != _host.AppVolumeRevision || _host.HasPendingVolume(next.App))
                    {
                        next.Volume = previous.Volume;
                        next.Muted = previous.Muted;
                    }
                }
                _rows = newRows;
                if (expandedId == _expandedAppId) SyncOutputContext();
                foreach (var id in _deviceReveals.Keys)
                    if (!_rows.Exists(row => row.Identity == id)) _deviceReveals.Remove(id);
                if (_revealScrollId != null && !_deviceReveals.ContainsKey(_revealScrollId)) _revealScrollId = null;

                foreach (var row in _rows)
                {
                    row.Peak = row.CanMeasurePeak ? _smoothedPeaks.GetValueOrDefault(row.Identity) : 0f;
                }

                if (IsVisible) Invalidate();
                if (_refreshQueued && IsVisible)
                {
                    _refreshQueued = false;
                    RefreshData();
                }
            });
        });
    }

    private void UpdatePeakTargets()
    {
        if (!_config.ShowAppPeakMeter)
        {
            if (_peakMeter != null) StopPeakSampling();
            UpdatePeakTimer();
            return;
        }

        _peakTargets.Clear();
        _localPeakDecay = false;
#if SONICROUTE_PHONE
        bool hasExternal = false;
#endif
        foreach (var row in _rows)
        {
            if (!row.PeakVisible || !row.CanMeasurePeak) row.Peak = 0f;
            if (row.Children is { } children)
            {
                if (row.PeakVisible && row.CanMeasurePeak)
                {
                    foreach (var child in children)
                    {
                        if (!child.IsExternal && child.Pid > 0) _peakTargets.Add(child.Pid);
#if SONICROUTE_PHONE
                        else if (child.IsExternal && child.Available) hasExternal = true;
#endif
                    }
                    _localPeakDecay |= row.Peak > 0;
                }
                continue;
            }
#if SONICROUTE_PHONE
            if (row.IsExternal)
            {
                bool eligible = row.PeakVisible && row.CanMeasurePeak;
                _externalPeakSampling |= eligible && !row.ExternalPeakTarget;
                row.ExternalPeakTarget = eligible;
                hasExternal |= eligible;
                continue;
            }
#endif
            if (!row.PeakVisible) continue;
            if (!row.IsExternal && row.Available && row.Pid > 0)
            {
                // Keep muted sessions subscribed so an external unmute can restart sampling.
                _peakTargets.Add(row.Pid);
                _localPeakDecay |= row.Peak > 0f;
            }
        }

        (_peakMeter ??= new PanelPeakMeter(OnLocalPeakChanged, sessionVolume: _host.Audio.PublishExternalSessionVolume)).SetTargets(_peakTargets);
#if SONICROUTE_PHONE
        SubscribeExternalPeak(hasExternal);
#endif
        UpdatePeakTimer();
    }

    private void OnLocalPeakChanged(PanelPeakMeter meter, bool refreshCatalog)
    {
        _host.TryPost(() =>
        {
            if (!ReferenceEquals(_peakMeter, meter) || !IsVisible || IsDisposed || !_config.ShowAppPeakMeter) return;
            if (refreshCatalog) RefreshData();
            UpdatePeakTimer();
        });
    }

    private void StopPeakSampling()
    {
        _peakMeter?.Dispose();
        _peakMeter = null;
        _localPeakDecay = false;
        foreach (var row in _rows)
        {
            row.Peak = 0f;
            row.PaintedPeak = 0f;
            row.PeakVisible = false;
#if SONICROUTE_PHONE
            row.ExternalPeakTarget = false;
#endif
        }
#if SONICROUTE_PHONE
        SubscribeExternalPeak(false);
#endif
    }

#if SONICROUTE_PHONE
    private void SubscribeExternalPeak(bool enable)
    {
        if (enable == _externalPeakSubscribed) return;
        _externalPeakSubscribed = enable;
        _externalPeakSampling = enable;
        if (enable) ExternalAudioBridge.PeakActivity += OnExternalPeakActivity;
        else ExternalAudioBridge.PeakActivity -= OnExternalPeakActivity;
    }

    private void OnExternalPeakActivity()
    {
        if (Interlocked.Exchange(ref _externalPeakWakePending, 1) != 0) return;
        if (!_host.TryPost(() =>
        {
            Interlocked.Exchange(ref _externalPeakWakePending, 0);
            if (!_externalPeakSubscribed || !IsVisible || IsDisposed || !_config.ShowAppPeakMeter) return;
            _externalPeakSampling = true;
            UpdatePeakTimer();
        }))
            Interlocked.Exchange(ref _externalPeakWakePending, 0);
    }

    private bool ReadExternalPeaks()
    {
        ++_peakFrame;
        if (!_externalPeakSampling || _host.Audio.ExternalAudio is not { } bridge) return false;
        bool keepSampling = false;
        bool changed = false;
        foreach (var row in _rows)
        {
            if (!row.IsExternal || !row.PeakVisible || !row.CanMeasurePeak) continue;
            var (active, peak) = bridge.ReadPeak(row.App.ExternalSourceId);
            row.PeakFrame = _peakFrame;
            row.FramePeak = peak;
            changed |= UpdateRowPeak(row, peak);
            keepSampling |= active || row.Peak > 0f;
        }
        _externalPeakSampling = keepSampling;
        return changed;
    }
#endif

    private void UpdatePeakTimer()
    {
        uint interval = 0;
        if (IsVisible && !IsDisposed)
        {
            if (_config.ShowAppPeakMeter && (_peakMeter?.IsSampling == true || _localPeakDecay
#if SONICROUTE_PHONE
                || _externalPeakSampling
#endif
                )) interval = 50;
        }
        if (_peakTimerInterval == interval) return;
        StopUpdateTimer();
        _peakTimerInterval = interval;
        if (interval != 0) StartUpdateTimer(interval);
    }

#if SONICROUTE_HOLIDAYS
    private HolidayEffectHost? SyncHoliday(bool visible) =>
        HolidayEffectHost.Sync(ref _holiday, _config, visible, _clientAnimationsEnabled, _theme.HighContrastScrollInk != null);
#endif

    protected override void OnShown()
    {
        base.OnShown();
#if SONICROUTE_HOLIDAYS
        _clientAnimationsEnabled = ClientAreaAnimationsEnabled();
        _windowActive = true;
#endif
        SubscribeEvents(true);
        _host.UpdateVisibleEndpointWatch();
#if SONICROUTE_HOLIDAYS
        if (SyncHoliday(true)?.NeedsAnimation == true) RequestAnimationFrame();
#endif
    }

#if SONICROUTE_HOLIDAYS
    protected override void OnAnimationSettingsChanged()
    {
        base.OnAnimationSettingsChanged();
        _clientAnimationsEnabled = ClientAreaAnimationsEnabled();
        if (IsVisible && SyncHoliday(true)?.NeedsAnimation == true) RequestAnimationFrame();
    }
#endif

    protected override void OnHidden()
    {
        _deviceError = null;
        _revealScrollId = null;
        StopPanelActivity();
        HideCompanions();
        base.OnHidden();
        _host.UpdateVisibleEndpointWatch();
        _host.ReleaseSharedBackgroundIfUnused();
    }

    protected override void OnClosed()
    {
        StopPanelActivity();
        DisposeCompanions();
        base.OnClosed();
        _host.UpdateVisibleEndpointWatch();
        _host.ReleaseSharedBackgroundIfUnused();
    }

    private void StopPanelActivity()
    {
#if SONICROUTE_HOLIDAYS
        HolidayEffectHost.Unload(ref _holiday);
#endif
#if SONICROUTE_PHONE
        _phoneIcons.Clear();
#endif
        _deviceReveals.Clear();
        StopUpdateTimer();
        _peakTimerInterval = 0;
        StopPeakSampling();
        if (_adjustMode)
        {
            _adjustMode = false;
            _host.NotifyAdjustmentChanged();
        }
        _adjustDragging = false;
        SubscribeEvents(false);
        CloseCombo();
        ClosePresetMenu();
        CancelActiveInteractions();
    }

    protected override void OnCaptureLost()
    {
#if SONICROUTE_HOLIDAYS
        bool hadGhost = _holiday?.EndMascotDrag(cancelled: true) == true;
        bool hadDrag = hadGhost || _resizingHeight || _adjustDragging || _scroll.Dragging || _draggingMaster || _draggingRowIdx >= 0;
#else
        bool hadDrag = _resizingHeight || _adjustDragging || _scroll.Dragging || _draggingMaster || _draggingRowIdx >= 0;
#endif
        CancelActiveInteractions();
        if (hadDrag && IsVisible) Invalidate();
    }

    protected override void OnUpdateTimer()
    {
        if (!IsVisible || IsDisposed)
        {
            UpdatePeakTimer();
            return;
        }

        if (!_config.ShowAppPeakMeter) return;
        bool changed = ReadLocalPeaks();
#if SONICROUTE_PHONE
        changed |= ReadExternalPeaks();
#endif
        if (_host.Audio.Groups.Any) changed |= GroupPeaks();
        if (changed) Invalidate();
        UpdatePeakTimer();
    }

    private bool ReadLocalPeaks()
    {
        if (_peakMeter is not { } meter || (!meter.IsSampling && !_localPeakDecay)) return false;
        bool changed = false;
        _localPeakDecay = false;
        foreach (var row in _rows)
        {
            if (row.IsExternal || row.Children != null || !row.PeakVisible || !row.CanMeasurePeak) continue;
            changed |= UpdateRowPeak(row, meter.Read(row.Pid));
            _localPeakDecay |= row.Peak > 0f;
        }
        meter.Sample();
        return changed;
    }

    private static bool UpdateRowPeak(AppRowState row, float peak)
    {
        UiPrimitives.UpdateVolumePeak(ref row.Peak, peak);
        return UiPrimitives.HasVolumePeakChanged(row.PaintedPeak, row.Peak);
    }

    protected override string GetWindowTitle() => L10n.T("Qp.Panel");

    protected override void OnRender(D2dTarget g, float surfaceW, float heightDip)
    {
        var surface = new UiRect(0f, 0f, surfaceW, heightDip);
        float baseRadius = UiMetrics.QuickPanelCornerRadius;
        bool acrylic = ApplyAcrylic(_theme, baseRadius);
        float radius = AlignAcrylicRadius(baseRadius, acrylic);
#if SONICROUTE_HOLIDAYS
        var holiday = SyncHoliday(IsVisible);
        bool canCacheUi = !PluginUi.Active && holiday != null && !_adjustMode && ActiveEditor is not { IsOpen: true };
        if (canCacheUi && IsHolidayOnlyFrame && g.HasValidUiCache(surface.Width, surface.Height, DpiScale))
        {
            nint fastLayer = g.PushRoundedLayer(surface, radius);
            try
            {
                g.SetCustomBackdrop(PaintSharedBackground(g, this, surface, _theme, alreadyClipped: fastLayer != 0), _theme);
                if (_theme.HighContrastScrollInk == null) PluginSkin.Backdrop(g, surface, radius);
                holiday!.RenderBackdrop(g, _theme, surface, HolidaySurfaceKind.QuickPanel);
                g.DrawUiCache(surface);
                _hit.TruncateItems(_staticHitCount);
                if (!_logoOrnamentRect.IsEmpty)
                    holiday.DrawLogoOrnament(g, _theme, _logoOrnamentRect);
                holiday.RenderForeground(g, _theme, surface, radius, HolidaySurfaceKind.QuickPanel, _hit);
            }
            finally
            {
                if (fastLayer != 0) g.PopRoundedLayer(fastLayer);
            }
            if (acrylic) DrawAcrylicInnerRim(g, _theme, surface, radius);
            g.DrawRoundedRect(surface, radius, _theme.Border, 1f);
            if (holiday!.NeedsAnimation) RequestAnimationFrame();
            UsedUiLayerCache = true;
            return;
        }
        if (holiday == null) g.ReleaseUiCache();
        else if (!canCacheUi) g.InvalidateUiCache();
#endif

        _hit.Clear();
        foreach (var row in _rows) row.PeakVisible = false;

#if SONICROUTE_HOLIDAYS
        nint roundedLayer = holiday != null ? g.PushRoundedLayer(surface, radius) : 0;
        try
        {
            g.SetCustomBackdrop(PaintSharedBackground(g, this, surface, _theme, alreadyClipped: roundedLayer != 0), _theme);
            if (_theme.HighContrastScrollInk == null) PluginSkin.Backdrop(g, surface, radius);
            holiday?.RenderBackdrop(g, _theme, surface, HolidaySurfaceKind.QuickPanel);

            D2dTarget uiTarget = g;
            bool cachingUi = false;
            if (canCacheUi && g.BeginUiCache(surface.Width, surface.Height, DpiScale) is { } cachedTarget)
            {
                uiTarget = cachedTarget;
                cachingUi = true;
            }
            try
            {
                RenderPanelUi(uiTarget, _theme, surfaceW, heightDip);
            }
            finally
            {
                if (cachingUi && g.EndUiCache())
                    g.DrawUiCache(surface);
            }

            _staticHitCount = _hit.ItemCount;
            if (holiday != null)
            {
                if (!_logoOrnamentRect.IsEmpty)
                    holiday.DrawLogoOrnament(g, _theme, _logoOrnamentRect);
                holiday.RenderForeground(g, _theme, surface, radius, HolidaySurfaceKind.QuickPanel, _hit);
                if (holiday.NeedsAnimation) RequestAnimationFrame();
            }
        }
        finally
        {
            if (roundedLayer != 0) g.PopRoundedLayer(roundedLayer);
        }
        if (acrylic) DrawAcrylicInnerRim(g, _theme, surface, radius);
        g.DrawRoundedRect(surface, radius, _adjustMode ? _theme.Accent : _theme.Border, _adjustMode ? 2f : 1f);
#else
        g.SetCustomBackdrop(PaintSharedBackground(g, this, surface, _theme), _theme);
        if (_theme.HighContrastScrollInk == null) PluginSkin.Backdrop(g, surface, radius);
        RenderPanelUi(g, _theme, surfaceW, heightDip);
        if (acrylic) DrawAcrylicInnerRim(g, _theme, surface, radius);
        g.DrawRoundedRect(surface, radius, _adjustMode ? _theme.Accent : _theme.Border, _adjustMode ? 2f : 1f);
#endif
        UpdatePeakTargets();
    }

    private void RenderPanelUi(D2dTarget g, UiThemePalette theme, float surfaceW, float heightDip)
    {
        // Top & bottom resize grips (invisible hit zones)
        _hit.Add("qp.resize.top", new UiRect(12f, 0f, surfaceW - 24f, 5f), UiCursorKind.SizeNS);
        _hit.Add("qp.resize.bottom", new UiRect(12f, heightDip - 5f, surfaceW - 24f, 5f), UiCursorKind.SizeNS);

        const float padX = 17f;
        const float padTop = 15f;
        const float padBottom = 13f;
        float innerW = surfaceW - padX * 2f;

        // 1. Header Bar
        float y = padTop;
        var headerRect = new UiRect(padX, y, innerW, 32f);
        float rx = headerRect.Right;

        float titleWidth = D2dSharedContext.Instance.MeasureText(BuildIdentity.DisplayName, UiMetrics.FontFamily,
            14f, 700, innerW, 28f, false).Width;
        var titleRect = new UiRect(padX, y, titleWidth + 4f, 28f);
        _hit.Add("qp.title", titleRect, UiCursorKind.Hand, L10n.T(_pinned ? "Qp.UnpinPanel" : "Qp.PinPanel"), animateColor: true);
        var titleFill = _hit.InteractionColor("qp.title", theme.NavHover.WithAlpha(0), theme.NavHover, theme.NavSelected);
        if (titleFill.A != 0) g.FillRoundedRect(titleRect, UiMetrics.ControlRadius(4f), titleFill);
        g.DrawText(BuildIdentity.DisplayName, titleRect, _pinned ? theme.Accent : theme.TextPrimary,
            14f, 700, UiTextAlign.Leading, UiVertAlign.Top);
#if SONICROUTE_HOLIDAYS
        _logoOrnamentRect = titleRect;
#endif

#if SONICROUTE_PHONE
        const float phoneBtnW = 30f;
        var phoneRect = new UiRect(rx - phoneBtnW, y - 1f, phoneBtnW, 28f);
        bool phoneOpen = _phoneCompanion is { IsPanelOpen: true };
        UiPrimitives.DrawSecondaryButton(g, theme, _hit, "qp.phone", phoneRect, "",
            radius: 8f, icon: UiIcon.Devices, active: phoneOpen, tooltip: L10n.T("Phone.Title"), translucent: AcrylicActive);
        rx = phoneRect.X - 6f;
#endif

        var statusRect = new UiRect(titleRect.Right + 4f, y, MathF.Max(0f, rx - titleRect.Right - 4f), 28f);
        if (_deviceError != null || !PluginPainter.Shared(this, g, theme, statusRect, "quickpanel.header"))
        {
            if (_deviceError != null) _hit.Add("qp.deviceError", statusRect, UiCursorKind.Arrow, _deviceError);
            g.DrawText(_deviceError ?? VersionLabel, statusRect, _deviceError == null ? theme.TextSecondary : theme.TextPrimary,
                10.5f, 400, UiTextAlign.Trailing, UiVertAlign.Center);
        }

        // 2. Output Device Selector + Expand Output Volumes Toggle
        y = headerRect.Bottom + 10f;
        string activeId = _config.PanelChangeSystemDefault ? (_defaultOutputId ?? "") : (_panelOutputId ?? _defaultOutputId ?? "");
        string devName = ResolveDeviceDisplayName(_outputs, activeId);
        const float expBtnSize = 32f;
        var outputsToggleRect = new UiRect(padX + innerW - expBtnSize, y, expBtnSize, expBtnSize);
        bool outPopOpen = _outputVolumesPopup is { IsPanelOpen: true };
        _hit.Add("qp.outputs", outputsToggleRect, UiCursorKind.Hand,
            L10n.T(outPopOpen ? "Qp.CollapseOutputVolumes" : "Qp.ExpandOutputVolumes"), animateColor: !outPopOpen);
        g.FillRoundedRect(outputsToggleRect, UiMetrics.ControlRadius(8f), outPopOpen ? theme.NavSelected :
            _hit.InteractionColor("qp.outputs", PanelControlSurface(g, theme), theme.NavHover, theme.NavSelected));
        g.DrawRoundedRect(outputsToggleRect, UiMetrics.ControlRadius(8f), outPopOpen ? theme.Accent :
            _hit.InteractionColor("qp.outputs", theme.Border, theme.Accent, theme.Accent), 1f);
        g.DrawIcon(UiIcon.ChevronUp, new UiRect(outputsToggleRect.CenterX - 5f, outputsToggleRect.CenterY - 5f, 10f, 10f),
            outPopOpen ? theme.Accent : theme.TextSecondary, 1.8f, outPopOpen ? 180f : 0f);

        var masterComboRect = new UiRect(padX, y, MathF.Max(60f, outputsToggleRect.X - 6f - padX), 32f);
        _hit.Add("qp.masterdev", masterComboRect, UiCursorKind.Hand, devName);
        if (_hit.AccessibilityEnabled)
            _hit.Describe("qp.masterdev", L10n.T("St.Output") + " · " + devName, UiAccessibleRole.ComboBox);
        bool comboHot = _hit.IsHover("qp.masterdev");
        bool comboOpen = _comboPopup is { IsDisposed: false, IsVisible: true };
        g.FillRoundedRect(masterComboRect, UiMetrics.ControlRadius(8f), PanelControlSurface(g, theme));
        g.DrawRoundedRect(masterComboRect, UiMetrics.ControlRadius(8f), comboOpen || comboHot ? theme.Accent : theme.Border, 1f);
        g.DrawIcon(UiIcon.Headphones, new UiRect(masterComboRect.X + 10f, masterComboRect.CenterY - 7f, 14f, 14f), theme.TextPrimary, 1.7f);
        g.DrawText(devName, new UiRect(masterComboRect.X + 30f, masterComboRect.Y, MathF.Max(20f, masterComboRect.Width - 52f), masterComboRect.Height),
            theme.TextPrimary, 12.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        g.DrawIcon(UiIcon.ChevronDown, new UiRect(masterComboRect.Right - 20f, masterComboRect.CenterY - 5.5f, 11f, 11f),
            theme.TextSecondary, 1.8f, comboOpen ? 180f : 0f);

        // 3. Master Volume Row (Dynamic Speaker Icon Mute + Slider + Percentage)
        y = masterComboRect.Bottom + 10f;
        var masterMuteRect = new UiRect(padX + 4f, y + 1f, 30f, 30f);
        string masterMuteLabel = L10n.T(_masterMuted ? "Qp.Unmute" : "Qp.Mute");
#if SONICROUTE_PHONE
        if (_phoneCompanion is { IsPanelOpen: true, IsAndroidPanel: true })
            masterMuteLabel += " · " + L10n.T("Phone.SystemDrag");
#endif
        UiPrimitives.DrawMuteIconButton(g, theme, _hit, "qp.mastermute", masterMuteRect,
            _masterMuted ? UiIcon.SpeakerMuted : UiIcon.Speaker,
            muted: _masterMuted, iconSize: 16f, tooltip: masterMuteLabel, radius: 8f);

        var pctRect = new UiRect(padX + innerW - 42f, y, 42f, 32f);
        g.DrawText($"{_masterVolume}%", pctRect, theme.TextPrimary,
            12.5f, 600, UiTextAlign.Trailing, UiVertAlign.Center, wrap: false, ellipsis: false);

        var masterSliderRect = new UiRect(masterMuteRect.Right + 2f, y, MathF.Max(40f, pctRect.X - 6f - (masterMuteRect.Right + 2f)), 32f);
        UiPrimitives.DrawVolumeSlider(g, theme, _hit, "qp.masterslider", masterSliderRect,
            _masterVolume / 100f, 0f, _masterMuted, showPeak: false);
        if (_hit.AccessibilityEnabled)
            _hit.DescribeVolume("qp.masterslider", masterSliderRect, devName, activeId.Length > 0,
                activeId.Length > 0 ? _masterVolume : null, activeId,
                SetAccessibleVolume);

        // 4. Divider + App Volumes Header
        y = masterSliderRect.Bottom + 10f;
        g.DrawLine(padX, y, padX + innerW, y, theme.Border, 1f, roundCaps: false);
        y += 8f;

        // 5. Footer bounds
        const float footerH = 28f;
        float footerTop = heightDip - padBottom - footerH;
        g.DrawLine(padX, footerTop - 10f, padX + innerW, footerTop - 10f, theme.Border, 1f, roundCaps: false);

        // 6. Scrollable Apps List Area
        var appsHeaderRect = new UiRect(padX, y, innerW, 18f);
        g.DrawText(L10n.T("Qp.AppVolumes"), appsHeaderRect, theme.TextSecondary, 12f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        y = appsHeaderRect.Bottom + 6f;

        var listRect = new UiRect(padX, y, innerW + 14f, MathF.Max(36f, footerTop - 14f - y));
#if SONICROUTE_PHONE
        _phoneDropBounds = listRect;
        if (_showPhoneDrop)
        {
            DrawPhoneDropArea(g, theme, listRect);
            RenderFooterBar(g, theme, new UiRect(padX, footerTop, innerW, footerH));
            return;
        }
#endif
        bool legacyLayout = _config.QuickPanelUseLegacyAppRows;
        bool showInputsInPanel = _config.ExperimentalMic && _config.MicInPanel;
        var currentApp = _host.CurrentApp.Current;

        float collapsedHeight = legacyLayout ? UiMetrics.QuickPanelCompactRowHeight : UiMetrics.QuickPanelFullRowHeight;
        const float deviceTrackGap = 2f;
        float deviceWidth = MathF.Max(60f, listRect.Width - UiMetrics.ScrollBarWidth - deviceTrackGap - ExpandedDeviceInset);
        var collapsed = new RowLayout(collapsedHeight, [], []);
        float contentHeight = _rows.Count * collapsedHeight;
        float fullHeight = contentHeight;
        _listViewport=listRect;
        _scroll.ViewportHeight = listRect.Height;
        if (_expandedAppId != null || _deviceReveals.Count != 0)
        {
            float rowTop = 0f;
            foreach (var row in _rows)
            {
                var reveal = GetDeviceReveal(row, collapsedHeight, showInputsInPanel, deviceWidth);
                float extra = (reveal?.Layout.TotalH ?? collapsedHeight) - collapsedHeight;
                float visibleExtra = extra * (reveal?.Amount.Value ?? 0f);
                float rowHeight = collapsedHeight + visibleExtra;
                if (_revealScrollId == row.Identity)
                {
                    // Reveal only as much as fits below this row and leave manual scrolling in control.
                    _scroll.Offset = MathF.Max(_scroll.Offset, rowTop + MathF.Min(rowHeight, listRect.Height) - listRect.Height);
                    if (reveal?.Amount.Running != true) _revealScrollId = null;
                }
                rowTop += rowHeight;
                contentHeight += visibleExtra;
                fullHeight += extra;
            }
        }
        _scroll.ContentHeight = contentHeight;
        _scroll.Clamp();

        if (_rows.Count == 0)
        {
            g.DrawText(L10n.T("Qp.NoAudioMsg"), listRect, theme.TextSecondary, 12f, 400, UiTextAlign.Center, UiVertAlign.Center);
        }
        else
        {
            float rowW = fullHeight > listRect.Height + 0.5f ? listRect.Width - UiMetrics.ScrollBarWidth - 4f : listRect.Width;
            g.PushClip(listRect);
            _hit.PushClip(listRect);
            float curY = listRect.Y - _scroll.Offset;
            for (int i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                var reveal = _deviceReveals.GetValueOrDefault(row.Identity);
                var layout = reveal?.Layout ?? collapsed;
                float rowHeight = collapsedHeight + (layout.TotalH - collapsedHeight) * (reveal?.Amount.Value ?? 0f);
                if (curY + rowHeight >= listRect.Y && curY <= listRect.Bottom)
                {
                    bool isCurrent = currentApp != null && string.Equals(row.Identity, currentApp.Identity, StringComparison.OrdinalIgnoreCase);
                    RenderAppRow(g, theme, row, new UiRect(listRect.X, curY, rowW, rowHeight),
                        legacyLayout, isCurrent, deviceWidth, layout.OutPills, layout.InPills);
                }
                curY += rowHeight;
            }
            _hit.PopClip();
            g.PopClip();
            _scroll.Draw(g, theme, _hit, "qp.scroll", listRect);
        }

        // 7. Footer Toolbar (Mic Mute, Full UI)
        RenderFooterBar(g, theme, new UiRect(padX, footerTop, innerW, footerH));
    }

#if SONICROUTE_PHONE
    private bool _windowsDrop;
    private bool _requestConsentDrop;
    private bool _appDynamicDualDrop;
    private bool _appAuthorizedDrop;
    internal PhoneDropAction? ActivePhoneDropAction { get; private set; }

    internal bool? UpdatePhoneDrop(int xPx, int yPx, bool airPlay = false, bool sharedOnly = false, bool windows = false,
        bool windowsSystem = false, bool requestConsent = false, bool appDynamicDual = false, bool appAuthorized = false)
    {
        if (!IsPanelOpen) return null;
        var (x, y) = ScreenToDip(xPx, yPx);
        sharedOnly |= windows && !windowsSystem || _androidDrag?.Device.IsApp == true;
        bool inBounds = _phoneDropBounds.Contains(x, y);
        bool bottomHalf = y >= _phoneDropBounds.CenterY;
        bool? shared = !inBounds ? null
            : appDynamicDual ? true
            : sharedOnly || (!airPlay && bottomHalf);
        PhoneDropAction? action = !inBounds ? null
            : requestConsent ? PhoneDropAction.RequestConsent
            : appDynamicDual ? (bottomHalf ? PhoneDropAction.AppAdd : PhoneDropAction.AppReplace)
            : shared == true ? PhoneDropAction.SharedPlay
            : PhoneDropAction.ComputerOnly;
        if (!_showPhoneDrop || shared != _sharedDrop || _airPlayDrop != airPlay || _sharedOnlyDrop != sharedOnly ||
            _windowsDrop != windows || _requestConsentDrop != requestConsent || _appDynamicDualDrop != appDynamicDual ||
            _appAuthorizedDrop != appAuthorized || ActivePhoneDropAction != action)
        {
            _showPhoneDrop = true;
            _airPlayDrop = airPlay;
            _sharedOnlyDrop = sharedOnly;
            _windowsDrop = windows;
            _requestConsentDrop = requestConsent;
            _appDynamicDualDrop = appDynamicDual;
            _appAuthorizedDrop = appAuthorized;
            _sharedDrop = shared;
            ActivePhoneDropAction = action;
            Invalidate();
        }
        return shared;
    }

    internal void ClearPhoneDrop()
    {
        if (!_showPhoneDrop) return;
        _showPhoneDrop = false;
        _sharedDrop = null;
        _requestConsentDrop = false;
        _appDynamicDualDrop = false;
        _appAuthorizedDrop = false;
        ActivePhoneDropAction = null;
        if (IsVisible) Invalidate();
    }

    private void DrawPhoneDropArea(D2dTarget g, UiThemePalette theme, UiRect bounds)
    {
        g.FillRoundedRect(bounds, UiMetrics.ControlRadius(8f), theme.SurfaceBg);
        int count = _appDynamicDualDrop ? 2 : (_airPlayDrop || _sharedOnlyDrop || _requestConsentDrop ? 1 : 2);
        for (int i = 0; i < count; i++)
        {
            var zone = new UiRect(bounds.X + 2f, (i == 1 ? bounds.CenterY : bounds.Y) + 2f,
                bounds.Width - 4f, bounds.Height / count - 4f);
            bool hovered;
            string title;
            string desc;
            if (_appDynamicDualDrop)
            {
                bool isAdd = i == 1;
                hovered = ActivePhoneDropAction == (isAdd ? PhoneDropAction.AppAdd : PhoneDropAction.AppReplace);
                title = L10n.T(isAdd ? "Phone.DropAppAddTitle" : "Phone.DropAppReplaceTitle");
                desc = L10n.T(isAdd ? "Phone.DropAppAddDesc" : "Phone.DropAppReplaceDesc");
            }
            else if (_requestConsentDrop)
            {
                hovered = ActivePhoneDropAction == PhoneDropAction.RequestConsent;
                title = L10n.T("Phone.DropRequestConsentTitle");
                desc = L10n.T("Phone.DropRequestConsentDesc");
            }
            else
            {
                bool shared = _sharedOnlyDrop || i == 1;
                hovered = _sharedDrop == shared;
                title = L10n.T(_windowsDrop ? (shared ? "WindowsLink.DropShared" : "WindowsLink.DropExclusive")
                    : _airPlayDrop ? "Dev.SystemDefaultOut" : shared ? "Phone.DropBothPlayTitle" : "Phone.DropComputerOnlyTitle");
                desc = L10n.T(_windowsDrop ? (shared ? "WindowsLink.DropSharedDesc" : "WindowsLink.SystemExclusiveDesc")
                    : _airPlayDrop ? "Phone.AirPlayDropWindowsDesc"
                    : shared ? (_appAuthorizedDrop ? "Phone.DropAuthorizedPlayDesc" : "Phone.DropBothPlayDesc")
                    : "Phone.DropComputerOnlyDesc");
            }
            if (hovered) g.FillRoundedRect(zone, UiMetrics.ControlRadius(6f), theme.Overlay);
            g.PushClip(zone);
            _hit.DescribeText("companion.drop.target." + i, zone, title);
            g.DrawText(title,
                new UiRect(zone.X + 8f, zone.CenterY - 20f, zone.Width - 16f, 20f), theme.TextPrimary, 13f, 600, UiTextAlign.Center);
            g.DrawText(desc,
                new UiRect(zone.X + 8f, zone.CenterY + 4f, zone.Width - 16f, 34f), theme.TextSecondary, 11f, 400,
                UiTextAlign.Center, UiVertAlign.Top, wrap: true);
            g.PopClip();
        }
        if (count == 2) g.DrawLine(bounds.X + 2f, bounds.CenterY, bounds.Right - 2f, bounds.CenterY, theme.Accent, 1f);
        g.DrawRoundedRect(bounds, UiMetrics.ControlRadius(8f), theme.Accent, 2f);
    }
#endif

    private sealed class DeviceReveal
    {
        internal AppRowState? Source;
        internal RowLayout Layout;
        internal UiTransition Amount;
        internal float CollapsedHeight, DeviceWidth;
        internal bool ShowInputs;
        internal string? Language;
    }

    private DeviceReveal? GetDeviceReveal(AppRowState row, float collapsedHeight, bool showInputs, float deviceWidth)
    {
        if (!_deviceReveals.TryGetValue(row.Identity, out var reveal))
        {
            if (!row.Expanded) return null;
            reveal = new DeviceReveal();
            reveal.Amount.Set(1f);
            _deviceReveals.Add(row.Identity, reveal);
        }
        if (reveal.Source != row || reveal.DeviceWidth != deviceWidth || reveal.CollapsedHeight != collapsedHeight ||
            reveal.ShowInputs != showInputs || reveal.Language != L10n.CurrentLanguage)
        {
            reveal.Layout = MeasureExpandedRow(row, collapsedHeight, showInputs, deviceWidth);
            reveal.Source = row;
            reveal.CollapsedHeight = collapsedHeight;
            reveal.DeviceWidth = deviceWidth;
            reveal.ShowInputs = showInputs;
            reveal.Language = L10n.CurrentLanguage;
        }
        return reveal;
    }

    protected override bool HasAnimatedPanelContent
    {
        get
        {
#if SONICROUTE_HOLIDAYS
            if (_holiday?.NeedsAnimation == true) return true;
#endif
            foreach (var reveal in _deviceReveals.Values)
                if (reveal.Amount.Running) return true;
            return false;
        }
    }

#if SONICROUTE_HOLIDAYS
    protected override bool WasHolidayOnlyAdvance => _holidayOnlyAdvance;

    protected override long SlowFrameInterval
    {
        get
        {
            if (_holiday == null || _windowActive || _holiday.NeedsFastAnimation) return 0;
            if (InputMap?.HasInteractionAnimation == true) return 0;
            foreach (var reveal in _deviceReveals.Values)
                if (reveal.Amount.Running) return 0;
            return MonitorFrameInterval * 2;
        }
    }
#endif

    protected override bool AdvancePanelContent(long now)
    {
#if SONICROUTE_HOLIDAYS
        bool holidayFrame = _holiday?.Advance(now) == true;
#else
        bool holidayFrame = false;
#endif
        bool revealChanged = false;
        foreach (var (id, reveal) in _deviceReveals)
        {
            if (reveal.Amount.Running && !PanelAnimationsEnabled)
            {
                reveal.Amount.Set(id == _expandedAppId ? 1f : 0f);
                revealChanged = true;
            }
            else revealChanged |= reveal.Amount.Advance(now);
            if (!reveal.Amount.Running && reveal.Amount.Value == 0f) _deviceReveals.Remove(id);
        }
#if SONICROUTE_HOLIDAYS
        _holidayOnlyAdvance = holidayFrame && !revealChanged;
#endif
        return holidayFrame || revealChanged;
    }

    private readonly record struct RowLayout(float TotalH, IReadOnlyList<(string Id, string Label, UiRect Rect, bool IsExit)> OutPills,
        IReadOnlyList<(string Id, string Label, UiRect Rect)> InPills);

    private RowLayout MeasureExpandedRow(AppRowState row, float collapsedHeight, bool showInputs, float deviceWidth)
    {
        float headerH = collapsedHeight - 2f;
        var outPills = new List<(string, string, UiRect, bool)>();
        var inPills = new List<(string, string, UiRect)>();
        float devX = ExpandedDeviceInset;
        float y = headerH + 4f;

        // Output group label + wrapped pills
        y += 20f;
        var outChoices = BuildOutputChoicesForRow(row);
        float outH = LayoutWrappedPills(outChoices, hasTrailingExit: row.IsExternal && !PluginHost.IsSource(row.App), devX, y, deviceWidth, outPills);
        y += outH;

        // Input group when ExperimentalMic && MicInPanel && !IsExternal
        if (showInputs && !row.IsExternal)
        {
            y += 8f;
            y += 20f;
            var inChoices = BuildInputChoices();
            if (row.MemberOf is { Input: not null } shared)
                inChoices.Add((shared.Target, _host.Audio.Groups.Label(shared)));
            float inH = LayoutWrappedPills(inChoices, devX, y, deviceWidth, inPills);
            y += inH;
        }

        y += 6f;
        return new RowLayout(y, outPills, inPills);
    }

    private float LayoutWrappedPills(
        List<(string Id, string Name)> choices,
        bool hasTrailingExit,
        float startX,
        float startY,
        float maxW,
        List<(string Id, string Label, UiRect Rect, bool IsExit)> result)
    {
        const float btnH = 26f;
        const float gapX = 5f;
        const float gapY = 5f;
        var ctx = D2dSharedContext.Instance;
        float curX = startX;
        float curY = startY;

        foreach (var (id, name) in choices)
        {
            string shortLbl = UiPrimitives.ShortDeviceName(name);
            float textW = ctx.MeasureText(shortLbl, UiMetrics.FontFamily, 11.5f, 600, maxW - 18f, btnH, false).Width;
            if (_host.Audio.Groups.CustomIcon(id) != null) textW += 18f;
            float bw = Math.Clamp(MathF.Ceiling(textW + 18f), 48f, maxW);
            if (curX > startX && curX + bw > startX + maxW)
            {
                curX = startX;
                curY += btnH + gapY;
            }
            result.Add((id, shortLbl, new UiRect(curX, curY, bw, btnH), false));
            curX += bw + gapX;
        }

        if (hasTrailingExit)
        {
            string exitLbl = L10n.T("Tray.Exit");
            float textW = ctx.MeasureText(exitLbl, UiMetrics.FontFamily, 11.5f, 400, maxW - 18f, btnH, false).Width;
            float bw = Math.Clamp(MathF.Ceiling(textW + 18f), 48f, maxW);
            if (curX > startX && curX + bw > startX + maxW)
            {
                curX = startX;
                curY += btnH + gapY;
            }
            result.Add(("__EXIT__", exitLbl, new UiRect(curX, curY, bw, btnH), true));
        }

        return result.Count == 0 ? 0f : (curY + btnH - startY);
    }

    private float LayoutWrappedPills(
        List<(string Id, string Name)> choices,
        float startX,
        float startY,
        float maxW,
        List<(string Id, string Label, UiRect Rect)> result)
    {
        var tmp = new List<(string Id, string Label, UiRect Rect, bool IsExit)>(choices.Count);
        float h = LayoutWrappedPills(choices, hasTrailingExit: false, startX, startY, maxW, tmp);
        foreach (var item in tmp) result.Add((item.Id, item.Label, item.Rect));
        return h;
    }

    private List<(string Id, string Name)> BuildOutputChoicesForRow(AppRowState row)
    {
        var choices = new List<(string Id, string Name)>(row.OutputDevices.Length + 1);
        const string defaultId = AudioService.SystemDefaultDeviceId;
        if (_config.IsDeviceShown(EDataFlow.eRender, defaultId))
            choices.Add((defaultId, Label(defaultId, L10n.T("Dev.SystemDefaultOut"))));

        foreach (var d in row.OutputDevices)
        {
            if (!_config.IsDeviceShown(EDataFlow.eRender, d.PreferenceId)) continue;
            choices.Add((d.Id, Label(d.Id, d.Name)));
        }
        if (row.MemberOf is { } group)
            choices.Add((group.Target, _host.Audio.Groups.Label(group)));
        return choices;

        string Label(string id, string fallback) =>
            _config.DeviceNames.TryGetValue(id, out var alias) && !string.IsNullOrWhiteSpace(alias) ? alias : fallback;
    }

    private List<(string Id, string Name)> BuildInputChoices()
    {
        var choices = new List<(string Id, string Name)>(_inputs.Length + 1);
        const string defaultId = AudioService.SystemDefaultInputDeviceId;
        if (_config.IsDeviceShown(EDataFlow.eCapture, defaultId))
            choices.Add((defaultId, ProductAudio.SystemDefaultName(_config, Flow.Capture)));
        foreach (var d in _inputs)
        {
            if (!_config.IsDeviceShown(EDataFlow.eCapture, d.PreferenceId)) continue;
            choices.Add((d.Id, ProductAudio.DeviceName(_config, d.Id, d.Name)));
        }
        return choices;
    }

    private bool TryGetAppIndex(ReadOnlySpan<char> hitKey, out int index)
    {
        for (index = 0; index < _rows.Count; index++)
            if (hitKey.SequenceEqual(_rows[index].HitKey)) return true;
        index = -1;
        return false;
    }

    private void DrawAppSlider(D2dTarget g, UiThemePalette theme, AppRowState row, string id, UiRect rect)
    {
        row.PeakVisible = !_hit.VisiblePart(rect).IsEmpty;
        row.PaintedPeak = row.Peak;
        UiPrimitives.DrawVolumeSlider(g, theme, _hit, id, rect, row.Volume / 100f, row.Peak, row.Muted,
            _config.ShowAppPeakMeter, enabled: row.Available, compact: true, dimUnavailable: row.App.IsExternalOffline);
        if (_hit.AccessibilityEnabled)
            _hit.DescribeVolume(id, rect, row.DisplayName, row.Available, row.Available ? row.Volume : null,
                row.App.ExternalSourceId ?? row.App.Identity, SetAccessibleVolume);
    }

    private UiRect _listViewport;
    private void RenderAppRow(
        D2dTarget g,
        UiThemePalette theme,
        AppRowState row,
        UiRect rowBounds,
        bool legacyLayout,
        bool isCurrent,
        float deviceWidth,
        IReadOnlyList<(string Id, string Label, UiRect Rect, bool IsExit)> outPills,
        IReadOnlyList<(string Id, string Label, UiRect Rect)> inPills)
    {
        float headerH = (legacyLayout ? UiMetrics.QuickPanelCompactRowHeight : UiMetrics.QuickPanelFullRowHeight) - 2f;
        var headerRect = new UiRect(rowBounds.X, rowBounds.Y, rowBounds.Width, headerH);
        var logical = _host.Audio.Groups.Find(row.App.AudioGroupId);
        _hit.Add("qp.row:" + row.HitKey, headerRect, UiCursorKind.Arrow,
            logical == null ? null : row.DisplayName + "\n" + _host.Audio.Groups.Status(logical.Id).Text);
        if (logical != null || row.MemberOf != null)
        {
            if (UiColor.TryParseHex((logical ?? row.MemberOf)?.Color, out var tint))
            {
                if (logical != null) g.FillRoundedRect(headerRect, UiMetrics.ControlRadius(8), tint.WithAlpha(24));
                g.FillRoundedRect(new UiRect(headerRect.X + 1, headerRect.Y + 5, 2.5f, headerH - 10), 1, tint);
            }
        }

        if (isCurrent)
        {
            g.FillRoundedRect(headerRect, UiMetrics.ControlRadius(8f), theme.Overlay);
            g.FillRoundedRect(new UiRect(headerRect.X + 1f, headerRect.Y + 6f, 2.5f, MathF.Max(8f, headerRect.Height - 12f)), 1.25f, theme.Accent);
        }
        else if (row.Expanded)
        {
            g.FillRoundedRect(headerRect, UiMetrics.ControlRadius(8f), theme.SurfaceAlt.WithAlphaFraction(0.55f));
        }

        // 30x30 Icon button on left + 18x18 real icon + 8x8 AccentInverse mute dot
        var iconBtnRect = new UiRect(headerRect.X + 4f, headerRect.CenterY - 15f, 30f, 30f);
        string iconHitId = $"qp.appmute:{row.HitKey}";
        _hit.Add(iconHitId, iconBtnRect, row.Available ? UiCursorKind.Hand : UiCursorKind.Arrow, row.DisplayName);
        if (_hit.AccessibilityEnabled)
            _hit.Describe(iconHitId, L10n.T("Qp.Mute") + " · " + row.DisplayName,
                UiAccessibleRole.CheckBox, row.Muted, row.Available);
        if (row.Available && _hit.IsHover(iconHitId))
        {
            g.FillRoundedRect(iconBtnRect, UiMetrics.ControlRadius(6f), theme.NavHover);
        }

        var iconBox = new UiRect(iconBtnRect.CenterX - 9f, iconBtnRect.CenterY - 9f, 18f, 18f);
        bool hasCustomIcon = AppIconFiles.GetFileName(_config, row.App) != null;
        if (logical != null)
        {
            if (ComboAppIcon.ForGroup(_host.Audio.Groups.CustomIcon(logical)) is { } icon)
                icon.Draw(g, iconBox, theme.TextPrimary, Invalidate);
            else
                g.DrawText(logical.Icon, iconBox, theme.TextPrimary, 16, 600, UiTextAlign.Center, UiVertAlign.Center);
        }
        else if (hasCustomIcon && NativeAppIconService.GetAppIcon(_config, row.Pid, row.App.IconPath, row.App.ProcessName, () =>
        {
            if (IsVisible && !IsDisposed) Invalidate();
        }, row.App.IconKey) is { } customBmp)
        {
            g.DrawBgraBitmap(customBmp.BgraPixels, customBmp.BgraPixels, customBmp.Width, customBmp.Height, iconBox);
        }
        else
#if SONICROUTE_PHONE
        if (row.IsExternal && _host.Audio.ExternalAudio?.GetExternalIcon(row.App) is { } externalIcon)
        {
            g.DrawBgraBitmap(externalIcon.BgraPixels, externalIcon.BgraPixels, externalIcon.Width, externalIcon.Height, iconBox);
        }
        else if (row.IsExternal && TryGetPhoneIcon(row) && row.ExternalIconBgra is { } extBgra)
        {
            g.DrawBgraBitmap($"qp.ext:{row.Identity}", extBgra, row.ExtIconW, row.ExtIconH, iconBox, version: row.ExtIconVer);
        }
        else
#endif
        if (!row.IsExternal && NativeAppIconService.GetAppIcon(_config, row.Pid, row.App.IconPath, row.App.ProcessName, () =>
        {
            if (IsVisible && !IsDisposed) Invalidate();
        }, row.App.IconKey) is { } bmp)
        {
            g.DrawBgraBitmap(bmp.BgraPixels, bmp.BgraPixels, bmp.Width, bmp.Height, iconBox);
        }
#if SONICROUTE_PHONE
        else if (row.IsExternal && _host.Audio.ExternalAudio?.GetExternalGlyph(row.App) is { } glyph)
            g.DrawIcon(glyph, iconBox, theme.TextSecondary, 1.6f);
#endif
        else
        {
            string ch = string.IsNullOrEmpty(row.DisplayName) ? "♪" : row.DisplayName[..1].ToUpperInvariant();
            g.DrawText(ch, iconBox, theme.TextPrimary, 12.5f, 600, UiTextAlign.Center, UiVertAlign.Center);
        }

        if (row.Available && row.Muted)
        {
            g.FillEllipse(iconBtnRect.Right - 5f, iconBtnRect.Y + 6f, 4f, 4f, theme.AccentInverse);
        }

        float trailing = Math.Min(headerRect.Width * .35f, 36 * PluginUi.Shared("quickpanel.app_row.trailing").Count());
        if (trailing > 0 && PluginPainter.Shared(this, g, theme, new(headerRect.Right - trailing - 2, headerRect.Y, trailing, headerH),
            "quickpanel.app_row.trailing", row.App.Identity, _listViewport))
            headerRect = headerRect.Deflate(0, 0, trailing + 4, 0);
        // Expand button on right
        bool showCompactOutName = legacyLayout && _config.QuickPanelCompactShowOutputName;
        float expandW = showCompactOutName ? 80f : 32f;
        float expandH = legacyLayout ? (showCompactOutName ? 24f : 20f) : 32f;
        var expandRect = new UiRect(headerRect.Right - expandW - 2f, headerRect.CenterY - expandH * 0.5f, expandW, expandH);
        string expandId = $"qp.expand:{row.HitKey}";
        _hit.Add(expandId, expandRect, UiCursorKind.Hand, animateColor: !row.Expanded);
        if (_hit.AccessibilityEnabled)
            _hit.Describe(expandId, L10n.T("Exp.MoreOptions") + " · " + row.DisplayName);
        if (row.Expanded) g.FillRoundedRect(expandRect, UiMetrics.ControlRadius(6f), theme.NavSelected);
        else
        {
            UiColor fill = _hit.InteractionColor(expandId, theme.NavHover.WithAlpha(0), theme.NavHover, theme.NavSelected);
            if (fill.A != 0) g.FillRoundedRect(expandRect, UiMetrics.ControlRadius(6f), fill);
        }

        if (showCompactOutName)
        {
            string outName = row.CachedOutputLabel ?? L10n.T("Dev.SystemDefaultOut");
            g.DrawText(outName, new UiRect(expandRect.X + 4f, expandRect.Y, expandRect.Width - 18f, expandRect.Height),
                row.Expanded ? theme.Accent : theme.TextSecondary, 10.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            g.DrawIcon(UiIcon.ChevronDown, new UiRect(expandRect.Right - 14f, expandRect.CenterY - 5f, 10f, 10f),
                row.Expanded ? theme.Accent : theme.TextSecondary, 1.8f, row.Expanded ? 180f : 0f);
        }
        else
        {
            g.DrawIcon(UiIcon.ChevronDown, new UiRect(expandRect.CenterX - 5.5f, expandRect.CenterY - 5.5f, 11f, 11f),
                row.Expanded ? theme.Accent : theme.TextSecondary, 1.8f, row.Expanded ? 180f : 0f);
        }

        float midX = iconBtnRect.Right + 4f;
        float midW = MathF.Max(40f, expandRect.X - 6f - midX);
        string sliderId = $"qp.appslider:{row.HitKey}";
        var rowDiag = !row.IsExternal && row.Pid > 0 && logical == null
            ? AudioDiagnostics.GetProcessFlags(row.Pid)
            : AudioDiagnosticFlags.None;

        if (legacyLayout || logical != null)
        {
            if (rowDiag != AudioDiagnosticFlags.None)
            {
                var tone = AudioDiagnostics.IsErrorSeverity(rowDiag)
                    ? theme.Fail
                    : (theme.IsDark ? UiColor.FromRgb(0xF5, 0xB8, 0x41) : UiColor.FromRgb(0xD9, 0x77, 0x06));
                var dotRect = new UiRect(iconBtnRect.Right - 13f, iconBtnRect.Bottom - 13f, 13f, 13f);
                g.FillEllipse(dotRect.CenterX, dotRect.CenterY, 6.2f, 6.2f, theme.SurfaceBg);
                g.FillEllipse(dotRect.CenterX, dotRect.CenterY, 5.2f, 5.2f, tone);
                g.DrawText("!", dotRect, UiColor.White, 8.5f, 700, UiTextAlign.Center, UiVertAlign.Center);
                _hit.Add($"qp.diag:{row.HitKey}", dotRect, UiCursorKind.Arrow, AudioDiagnostics.FormatTooltip(rowDiag));
            }
            var sliderRect = new UiRect(midX, headerRect.CenterY - 16f, midW, 32f);
            DrawAppSlider(g, theme, row, sliderId, sliderRect);
        }
        else
        {
            string title = row.DisplayName;
            if (!string.IsNullOrEmpty(row.App.SourceLabel))
                title += $" · {row.App.SourceLabel}";
            if (_config.QuickPanelShowOutputName && !string.IsNullOrEmpty(row.CachedOutputLabel))
                title += $" · {row.CachedOutputLabel}";

            float diagReserved = 0f;
            if (rowDiag != AudioDiagnosticFlags.None)
            {
                string badge = AudioDiagnostics.FormatShortBadge(rowDiag);
                var tone = AudioDiagnostics.IsErrorSeverity(rowDiag)
                    ? theme.Fail
                    : (theme.IsDark ? UiColor.FromRgb(0xF5, 0xB8, 0x41) : UiColor.FromRgb(0xD9, 0x77, 0x06));
                float bw = MathF.Min(68f, MathF.Max(28f,
                    MathF.Ceiling(D2dSharedContext.Instance.MeasureText(badge, UiMetrics.FontFamily, 9.5f, 600, 68f, 15f, false).Width) + 12f));
                var badgeRect = new UiRect(midX + midW - bw - 4f, headerRect.Y + 2.5f, bw, 15f);
                g.FillRoundedRect(badgeRect, 7.5f, tone.WithAlpha(theme.IsDark ? (byte)42 : (byte)28));
                g.DrawRoundedRect(badgeRect, 7.5f, tone.WithAlpha(185), 0.9f);
                g.DrawText(badge, badgeRect.Deflate(3f, 0f), tone, 9.5f, 600, UiTextAlign.Center, UiVertAlign.Center);
                _hit.Add($"qp.diag:{row.HitKey}", badgeRect, UiCursorKind.Arrow, AudioDiagnostics.FormatTooltip(rowDiag));
                diagReserved = bw + 6f;
            }

            var nameRect = new UiRect(midX + 6f, headerRect.Y + 2f, MathF.Max(20f, midW - 12f - diagReserved), 16f);
            g.DrawText(title, nameRect, row.Available ? theme.TextPrimary : theme.TextSecondary, 11.5f, isCurrent ? 700 : 600, UiTextAlign.Leading, UiVertAlign.Center);

            var sliderRect = new UiRect(midX, headerRect.Y + 18f, midW, 32f);
            DrawAppSlider(g, theme, row, sliderId, sliderRect);
        }

        // Use the same reveal bounds for drawing, focus, pointer hits, and accessibility.
        float revealTop = headerRect.Bottom + 2f;
        if (rowBounds.Bottom <= revealTop || outPills.Count == 0 && inPills.Count == 0 && !row.Expanded) return;
        var revealBounds = new UiRect(rowBounds.X, revealTop, rowBounds.Width + UiMetrics.ScrollBarWidth, rowBounds.Bottom - revealTop);
        g.PushClip(revealBounds);
        _hit.PushClip(revealBounds);
        RenderDevicePills(g, theme, row, rowBounds, headerRect, deviceWidth, outPills, inPills);
        _hit.PopClip();
        g.PopClip();
    }

    private void RenderDevicePills(D2dTarget g, UiThemePalette theme, AppRowState row, UiRect rowBounds, UiRect headerRect, float deviceWidth,
        IReadOnlyList<(string Id, string Label, UiRect Rect, bool IsExit)> outPills,
        IReadOnlyList<(string Id, string Label, UiRect Rect)> inPills)
    {
        float devX = rowBounds.X + ExpandedDeviceInset;
        float outLabelY = headerRect.Bottom + 4f;
        if (outLabelY >= rowBounds.Bottom) return;
        g.DrawText(L10n.T("Qp.Output"), new UiRect(devX, outLabelY, deviceWidth, 16f), theme.TextSecondary, 11f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        foreach (var (devId, label, relRect, isExit) in outPills)
        {
            var btnRect = relRect.Offset(rowBounds.X, rowBounds.Y);
            if (btnRect.Y >= rowBounds.Bottom) break;
            if (isExit)
            {
                string exitId = $"qp.appexit:{row.HitKey}";
                _hit.Add(exitId, btnRect, UiCursorKind.Hand, label);
                bool exitHot = _hit.IsHover(exitId);
                g.FillRoundedRect(btnRect, UiMetrics.ControlRadius(7f), PanelControlSurface(g, theme));
                g.DrawRoundedRect(btnRect, UiMetrics.ControlRadius(7f), exitHot ? theme.Fail : theme.Border, 1f);
                g.DrawText(label, btnRect.Deflate(6f, 0f), exitHot ? theme.Fail : theme.TextPrimary, 11.5f, 400, UiTextAlign.Center, UiVertAlign.Center);
                continue;
            }

            string hitId = $"qp.appdev:{row.HitKey}:{devId}";
            if (row.Available) _hit.Add(hitId, btnRect, UiCursorKind.Hand, label, animateColor: true);
            else _hit.DescribeDisabled(hitId, btnRect, label);

            var role = OutputRole(row.NativeOutputId, row.SelectedOutputs, devId);
            bool isNative = role == PlaybackRole.Native;
            bool isMirror = role == PlaybackRole.Mirror;
            UiColor baseSurface = PanelControlSurface(g, theme);
            UiColor bg = isNative ? theme.DeviceNativeBg : isMirror ? theme.Overlay : baseSurface;
            UiColor fg = isNative ? theme.DeviceNativeFg : theme.TextPrimary;
            UiColor border = OutputColor(role, theme);
            UiColor brd = isNative ? border : _hit.InteractionColor(hitId, border, theme.Accent, theme.AccentPressed);
            if (!row.Available)
            {
                bg = baseSurface;
                fg = theme.TextSecondary;
                brd = theme.Border;
            }

            if (row.Available && !isNative) bg = _hit.InteractionColor(hitId, bg, theme.SurfaceAlt, theme.NavHover);
            g.FillRoundedRect(btnRect, UiMetrics.ControlRadius(7f), bg);
            g.DrawRoundedRect(btnRect, UiMetrics.ControlRadius(7f), brd, 1f);
            DrawDeviceLabel(g, devId, label, btnRect, fg, isNative);
        }

        if (inPills.Count > 0)
        {
            float inLabelY = inPills[0].Rect.Y - 20f + rowBounds.Y;
            if (inLabelY >= rowBounds.Bottom) return;
            g.DrawText(L10n.T("Qp.Input"), new UiRect(devX, inLabelY, deviceWidth, 16f), theme.TextSecondary, 11f, 600, UiTextAlign.Leading, UiVertAlign.Center);

            foreach (var (devId, label, relRect) in inPills)
            {
                var btnRect = relRect.Offset(rowBounds.X, rowBounds.Y);
                if (btnRect.Y >= rowBounds.Bottom) break;
                string hitId = $"qp.appin:{row.HitKey}:{devId}";
                _hit.Add(hitId, btnRect, UiCursorKind.Hand);

                bool isNativeIn = IdCmp.Equals(row.NativeInputId, devId) &&
                    _host.Audio.Groups.Find(row.App.AudioGroupId) is not { Input: null };
                _hit.Describe(hitId, label, UiAccessibleRole.RadioButton, isNativeIn);
                bool hot = _hit.IsHover(hitId);

                UiColor bg = isNativeIn ? theme.DeviceNativeBg : PanelControlSurface(g, theme);
                UiColor fg = isNativeIn ? theme.DeviceNativeFg : theme.TextPrimary;
                UiColor brd = isNativeIn ? theme.Accent : hot ? theme.Accent : theme.Border;

                g.FillRoundedRect(btnRect, UiMetrics.ControlRadius(7f), bg);
                g.DrawRoundedRect(btnRect, UiMetrics.ControlRadius(7f), brd, 1f);
                DrawDeviceLabel(g, devId, label, btnRect, fg, isNativeIn);
            }
        }
    }

    private void DrawDeviceLabel(D2dTarget g, string id, string label, UiRect rect, UiColor ink, bool selected)
    {
        if (ComboAppIcon.ForGroup(_host.Audio.Groups.CustomIcon(id)) is { } icon)
        {
            icon.Draw(g, new(rect.X + 8f, rect.CenterY - 7f, 14f, 14f), ink, Invalidate);
            rect = rect.Deflate(18f, 0, 0, 0);
        }
        g.DrawText(label, rect.Deflate(6f, 0f), ink, 11.5f, selected ? 600 : 400, UiTextAlign.Center, UiVertAlign.Center);
    }

    private void RenderFooterBar(D2dTarget g, UiThemePalette theme, UiRect rect)
    {
        const float gap = 6f;
        float extra = Math.Min(rect.Width * .35f, 48 * PluginUi.Shared("quickpanel.footer").Count());
        if (extra > 0 && PluginPainter.Shared(this, g, theme, new(rect.Right - extra, rect.Y, extra, rect.Height), "quickpanel.footer"))
            rect = rect.Deflate(0, 0, extra + 4, 0);
        string micLabel = L10n.T("Qp.MicMute");
        string mainLabel = L10n.T("Qp.FullUi");
        float available = MathF.Max(0f, rect.Width - gap);
        float micWidth = MeasureToolButton(micLabel, available);
        float mainWidth = MeasureToolButton(mainLabel, available);
        float labelWidth = micWidth + mainWidth;
        float spare = MathF.Max(0f, available - labelWidth) / 2f;
        float scale = labelWidth > 0f ? MathF.Min(1f, available / labelWidth) : 1f;
        micWidth = micWidth * scale + spare;
        mainWidth = mainWidth * scale + spare;
        DrawToolButton(g, theme, "qp.mic", new UiRect(rect.X, rect.Y, micWidth, 28), micLabel,
            enabled: _micKnown, active: _globalMicMuted, toggle: true);
        DrawToolButton(g, theme, "qp.settings", new UiRect(rect.X + micWidth + gap, rect.Y, mainWidth, 28), mainLabel);
    }

    private static float MeasureToolButton(string label, float available) =>
        MathF.Ceiling(D2dSharedContext.Instance.MeasureText(label, UiMetrics.FontFamily, 12f, 400, available, 28f, false).Width) + 8f;

    private UiColor PanelControlSurface(D2dTarget g, UiThemePalette theme) =>
        AcrylicActive ? BackgroundPainter.CardSurface(g, theme.SurfaceBg) : theme.SurfaceBg;

    private void DrawToolButton(D2dTarget g, UiThemePalette theme, string id, UiRect rect, string label,
        bool enabled = true, bool active = false, bool toggle = false)
    {
        if (enabled) _hit.Add(id, rect, UiCursorKind.Hand, label, animateColor: true);
        _hit.DescribeControl(id, rect, label, toggle ? UiAccessibleRole.CheckBox : UiAccessibleRole.Button,
            toggle ? active : null, enabled);
        var surface = PanelControlSurface(g, theme);
        var fill = enabled ? _hit.InteractionColor(id, surface, theme.NavHover, theme.NavSelected) : surface;
        g.FillRoundedRect(rect, UiMetrics.ControlRadius(8f), fill);
        var ink = active ? theme.Accent : theme.TextPrimary;
        if (!enabled) ink = ink.WithAlphaFraction(0.5f);
        g.DrawRoundedRect(rect, UiMetrics.ControlRadius(8f), theme.Border, 1);
        g.DrawText(label, rect.Deflate(3, 0), ink, 12, 400, UiTextAlign.Center, UiVertAlign.Center);
    }

    protected override void OnPointerMove(float xDip, float yDip, bool leftDown)
    {
        if (leftDown && _adjustMode && _adjustDragging)
        {
            ViewNative.GetCursorPos(out var cur);
            int dx = cur.X - (int)MathF.Round(_adjustDragStartScreenX);
            int dy = cur.Y - (int)MathF.Round(_adjustDragStartScreenY);

            int vsL = ShellNative.GetSystemMetrics(76); // SM_XVIRTUALSCREEN
            int vsT = ShellNative.GetSystemMetrics(77); // SM_YVIRTUALSCREEN
            int vsW = ShellNative.GetSystemMetrics(78); // SM_CXVIRTUALSCREEN
            int vsH = ShellNative.GetSystemMetrics(79); // SM_CYVIRTUALSCREEN

            int minX = vsL;
            int maxX = Math.Max(minX, vsL + vsW - WidthPx);
            int minY = vsT;
            int maxY = Math.Max(minY, vsT + vsH - HeightPx);

            int nextX = Math.Clamp(_adjustDragWinStartX + dx, minX, maxX);
            int nextY = Math.Clamp(_adjustDragWinStartY + dy, minY, maxY);
            if (nextX == LeftPx && nextY == TopPx) return;
            MovePx(nextX, nextY);
            RefreshCompanionBounds();
            return;
        }

        if (leftDown && _resizingHeight)
        {
            ViewNative.GetCursorPos(out var cur);
            float dyDip = (cur.Y - _resizeStartMouseScreenY) / DpiScale;
            float newH = _resizingTopEdge ? _resizeStartHeightDip - dyDip : _resizeStartHeightDip + dyDip;

            GetMonitorWorkAreaForWindow(Handle, out _, out int mt, out _, out int mb, out uint monDpi);
            float s = monDpi / 96f;
            float maxH = MathF.Min(UiMetrics.QuickPanelMaxHeight, MathF.Max(350f, (mb - mt) / s - 16f));
            newH = Math.Clamp(newH, UiMetrics.QuickPanelMinHeight, maxH);

            int newTopPx = _resizeStartTopPx;
            if (_resizingTopEdge)
            {
                int fixedBottom = _resizeStartTopPx + (int)MathF.Round(_resizeStartHeightDip * DpiScale);
                newH = MathF.Min(newH, MathF.Max(UiMetrics.QuickPanelMinHeight, (fixedBottom - mt) / DpiScale));
                newTopPx = fixedBottom - (int)MathF.Round(newH * DpiScale);
            }
            else
            {
                newH = MathF.Min(newH, MathF.Max(UiMetrics.QuickPanelMinHeight, (mb - _resizeStartTopPx) / DpiScale));
            }

            if (newTopPx != TopPx || (int)MathF.Round(newH * DpiScale) != HeightPx)
                SetGroupBounds(LeftPx, newTopPx, newH);
            return;
        }

#if SONICROUTE_PHONE
        if (leftDown && _draggingCrossDevice)
        {
            var (screenX, screenY) = DipToScreenPx(xDip, yDip);
            _dragIcon?.Follow(screenX, screenY);
            if (_androidDrag != null) UpdatePhoneDrop(screenX, screenY);
            CrossDeviceDragHost.UpdateDrag(screenX, screenY);
            return;
        }
        if (leftDown && _pendingSystemDrag &&
            (MathF.Abs(xDip - _appDragStartDipX) > 6f || MathF.Abs(yDip - _appDragStartDipY) > 6f))
        {
            _pendingSystemDrag = false;
            _hit.ActiveId = null;
            if (_phoneCompanion is { IsPanelOpen: true, IsAndroidPanel: true } panel)
                BeginSystemDrag(panel, xDip, yDip);
            return;
        }
        if (leftDown && _pendingDragRowIdx >= 0 && _pendingDragRowIdx < _rows.Count)
        {
            if (MathF.Abs(xDip - _appDragStartDipX) > 6f || MathF.Abs(yDip - _appDragStartDipY) > 6f)
            {
                var dragRow = _rows[_pendingDragRowIdx];
                _pendingDragRowIdx = -1;
                _hit.ActiveId = null;
                var sourceId = dragRow.App.ExternalSourceId;
                if (ExternalAudioBridge.IsSystemStream(sourceId) && _phoneCompanion is { IsPanelOpen: true, IsAndroidPanel: true } target)
                {
                    BeginSystemDrag(target, xDip, yDip, sourceId);
                    return;
                }
                var android = sourceId != null && _host.HasPhone ? _host.Phone.Sources.FindSource(sourceId) : null;
                bool airPlay = sourceId != null && _host.HasAirPlay && _host.AirPlay.Source?.Id == sourceId;
                var windows = _host.Windows?.FindSource(sourceId);
                if (android != null || airPlay || (windows != null && _phoneCompanion?.IsWindowsReturn(windows) == true) || (!dragRow.IsExternal && dragRow.Pid > 0 && _phoneCompanion is { IsPanelOpen: true }))
                {
                    _draggingCrossDevice = true;
                    var (screenX, screenY) = DipToScreenPx(xDip, yDip);
                    _androidDrag = android;
                    if (android != null) UpdatePhoneDrop(screenX, screenY);
                    NativeAppIconService.IconBitmap? icon = windows?.Icon ?? (dragRow.ExternalIconBgra is { } bgra
                        ? new NativeAppIconService.IconBitmap(bgra, dragRow.ExtIconW, dragRow.ExtIconH)
                        : !dragRow.IsExternal ? NativeAppIconService.GetAppIcon(_config, dragRow.Pid, dragRow.App.IconPath, dragRow.App.ProcessName) : null);
                    _dragIcon = new DragIconWindow(icon, dragRow.DisplayName, _theme.TextPrimary, screenX, screenY,
                        windows?.App.DeviceAudio == true ? WindowsLinkUi.DeviceIcon : airPlay ? UiIcon.AirPlay :
                        android?.App.IsDeviceAudio == true ? UiIcon.Phone : null);
                    CrossDeviceDragHost.BeginDrag(dragRow.App, screenX, screenY);
                    SetCursorKind(UiCursorKind.Hand);
                    Invalidate();
                    return;
                }
            }
        }
#endif

#if SONICROUTE_HOLIDAYS
        if (leftDown && _holiday?.DragMascotTo(xDip, yDip, new UiRect(0f, 0f, MathF.Min(UiMetrics.QuickPanelSurfaceWidth, WidthDip), HeightDip), HolidaySurfaceKind.QuickPanel) == true)
        {
            SetCursorKind(UiCursorKind.Hand);
            if (_holiday.NeedsAnimation) RequestAnimationFrame();
            else Invalidate();
            return;
        }
#endif

        if (leftDown && DragScroll(_scroll, yDip)) return;

        if (leftDown && _draggingMaster)
        {
            int val = UiPrimitives.VolumeSliderValueFromX(_draggingSliderRect, xDip);
            if (_masterVolume != val)
            {
                _masterVolume = val;
                QueueMasterVolume(val);
                SyncMasterToOutputPopup(val, null);
#if SONICROUTE_HOLIDAYS
                if (_holiday != null)
                {
                    _holiday.EmitSliderSpark(Math.Clamp(xDip, _draggingSliderRect.X + 8f, _draggingSliderRect.Right - 8f), _draggingSliderRect.CenterY);
                    if (_holiday.NeedsAnimation) RequestAnimationFrame();
                }
#endif
                Invalidate();
            }
            return;
        }

        if (leftDown && _draggingRowIdx >= 0 && _draggingRowIdx < _rows.Count)
        {
            var row = _rows[_draggingRowIdx];
            int val = UiPrimitives.VolumeSliderValueFromX(_draggingSliderRect, xDip, compact: true);
            if (row.Volume != val)
            {
                row.Volume = val;
                QueueAppVolume(row, val);
#if SONICROUTE_HOLIDAYS
                if (_holiday != null)
                {
                    _holiday.EmitSliderSpark(Math.Clamp(xDip, _draggingSliderRect.X + 6f, _draggingSliderRect.Right - 6f), _draggingSliderRect.CenterY);
                    if (_holiday.NeedsAnimation) RequestAnimationFrame();
                }
#endif
                Invalidate();
            }
            return;
        }

        if (_hit.UpdateHover(xDip, yDip))
        {
            SetCursorKind(_adjustMode ? UiCursorKind.Hand : (_hit.Hovered?.Cursor ?? UiCursorKind.Arrow));
            Invalidate();
        }
    }

    protected override void OnPointerLeave()
    {
        _hit.ClearHover();
        Invalidate();
    }

    protected override bool ConsumeMouseActivationClick(int mouseMessage)
    {
        if (mouseMessage is not (0x0201 or 0x0203) || _comboPopup is not { IsDisposed: false, IsVisible: true } popup
            || ViewNative.GetCursorPos(out var cursor) == 0) return false;
        var (x, y) = ScreenToDip(cursor.X, cursor.Y);
        if (!popup.Anchor.Contains(x, y)) return false;
        // Consume the trigger click so activating QuickPanel closes the dropdown without reopening it on release.
        popup.RequestClose();
        return true;
    }

    protected override void OnPointerDown(UiPointerEventArgs e)
    {
        if (e.Button == UiMouseButton.Right)
        {
#if SONICROUTE_PHONE
            if (_draggingCrossDevice)
            {
                ReleasePointerCapture();
                return;
            }
#endif
            if (_adjustMode)
            {
                CancelAdjustMode();
                return;
            }
            var rHit = _hit.HitTest(e.X, e.Y);
            _rightPressId = rHit?.Id;
            return;
        }

        if (e.Button != UiMouseButton.Left) return;

        ClosePresetMenu();

        if (_adjustMode)
        {
            _adjustDragging = true;
            SetGroupAcrylicMotion(true);
            ViewNative.GetCursorPos(out var cur);
            _adjustDragStartScreenX = cur.X;
            _adjustDragStartScreenY = cur.Y;
            _adjustDragWinStartX = LeftPx;
            _adjustDragWinStartY = TopPx;
            return;
        }

        var hit = _hit.HitTest(e.X, e.Y);
#if SONICROUTE_HOLIDAYS
        if (hit is { } gh && HolidayEffectHost.IsMascotHit(gh.Id) && _holiday?.TryBeginMascotDrag(gh.Id, e.X, e.Y) == true)
        {
            SetCursorKind(UiCursorKind.Hand);
            if (_holiday.NeedsAnimation) RequestAnimationFrame();
            Invalidate();
            return;
        }
#endif
        if (hit is { } rh && (rh.Id == "qp.resize.top" || rh.Id == "qp.resize.bottom"))
        {
            _resizingHeight = true;
            SetGroupAcrylicMotion(true);
            _resizingTopEdge = rh.Id == "qp.resize.top";
            ViewNative.GetCursorPos(out var cur);
            _resizeStartMouseScreenY = cur.Y;
            _resizeStartHeightDip = HeightDip;
            _resizeStartTopPx = TopPx;
            return;
        }

        if (hit?.Id == "qp.scroll" && _scroll.BeginDrag(e.Y))
        {
            _revealScrollId = null;
            Invalidate();
            return;
        }

        if (hit is null) return;
        _hit.ActiveId = hit.Value.Id;

        if (hit.Value.Id == "qp.masterslider")
        {
            _host.BeginVolumeDrag();
            _draggingMaster = true;
            _draggingSliderRect = hit.Value.Bounds;
            int val = UiPrimitives.VolumeSliderValueFromX(_draggingSliderRect, e.X);
            _masterVolume = val;
            QueueMasterVolume(val);
            SyncMasterToOutputPopup(val, null);
            Invalidate();
            return;
        }

        if (hit.Value.Id.StartsWith("qp.appslider:", StringComparison.Ordinal) && TryGetAppIndex(hit.Value.Id.AsSpan(13), out int rIdx))
        {
            if (rIdx >= 0 && rIdx < _rows.Count && _rows[rIdx].Available)
            {
                _host.BeginVolumeDrag();
                _draggingRowIdx = rIdx;
                _draggingSliderRect = hit.Value.Bounds;
                int val = UiPrimitives.VolumeSliderValueFromX(_draggingSliderRect, e.X, compact: true);
                _rows[rIdx].Volume = val;
                QueueAppVolume(_rows[rIdx], val);
                Invalidate();
            }
            return;
        }

#if SONICROUTE_PHONE
        if (hit.Value.Id == "qp.mastermute" && _phoneCompanion is { IsPanelOpen: true, IsAndroidPanel: true })
        {
            _pendingSystemDrag = true;
            _appDragStartDipX = e.X;
            _appDragStartDipY = e.Y;
        }
        if (hit.Value.Id.StartsWith("qp.appmute:", StringComparison.Ordinal) && TryGetAppIndex(hit.Value.Id.AsSpan(11), out int dragIdx))
        {
            if (dragIdx >= 0 && dragIdx < _rows.Count && _rows[dragIdx].Available && (_rows[dragIdx].IsExternal || _phoneCompanion is { IsPanelOpen: true }))
            {
                _pendingDragRowIdx = dragIdx;
                _appDragStartDipX = e.X;
                _appDragStartDipY = e.Y;
            }
        }
#endif

        Invalidate();
    }

    protected override void OnPointerUp(UiPointerEventArgs e)
    {
        if (e.Button == UiMouseButton.Right)
        {
            string? pressed = _rightPressId;
            _rightPressId = null;
            var rHit = _hit.HitTest(e.X, e.Y);
            if (rHit is { } rh && rh.Id == pressed)
            {
#if SONICROUTE_PHONE
                if (rh.Id == "qp.mastermute" && _phoneCompanion is not { IsPanelOpen: true, IsAndroidPanel: false })
                {
                    ClosePresetMenu();
                    var pt = DipToScreenPx(e.X, e.Y);
                    List<UiMenuItem> items = _phoneCompanion is { IsPanelOpen: true, IsAndroidPanel: true } panel
                        ? panel.SystemMenu() : [new() { Text = L10n.T("Phone.Title"), Icon = UiIcon.Phone,
                            Click = () => { if (_phoneCompanion?.IsPanelOpen != true) TogglePhoneCompanion(); } }];
                    AttachPresetMenu(PopupMenuWindow.ShowAtCursor(_theme, items, Handle, pt.X, pt.Y));
                    return;
                }
#endif
                if (rh.Id == "qp.masterslider")
                {
                    ShowMasterPresetsMenu(e.X, e.Y);
                }
                else if (rh.Id.StartsWith("qp.appslider:", StringComparison.Ordinal) && TryGetAppIndex(rh.Id.AsSpan(13), out int pIdx))
                {
                    if (pIdx >= 0 && pIdx < _rows.Count && _rows[pIdx].Available)
                        ShowAppPresetsMenu(_rows[pIdx], e.X, e.Y);
                }
                else if ((rh.Id.StartsWith("qp.row:", StringComparison.Ordinal) ||
                          rh.Id.StartsWith("qp.appmute:", StringComparison.Ordinal) ||
                          rh.Id.StartsWith("qp.expand:", StringComparison.Ordinal)) &&
                         TryGetAppIndex(rh.Id.AsSpan(rh.Id.IndexOf(':') + 1), out int rowIdx))
                {
                    ShowRowOptionsMenu(_rows[rowIdx], e.X, e.Y);
                }
            }
            return;
        }

        if (e.Button != UiMouseButton.Left) return;

        if (_adjustMode && _adjustDragging)
        {
            _adjustDragging = false;
            SetGroupAcrylicMotion(false);
            SaveAdjustPosition();
            return;
        }

        if (_resizingHeight)
        {
            _resizingHeight = false;
            SetGroupAcrylicMotion(false);
            if (HeightPx == (int)MathF.Round(_resizeStartHeightDip * DpiScale) && TopPx == _resizeStartTopPx) return;
            _config.QuickPanelHeight = (int)Math.Clamp(MathF.Round(HeightDip), 350f, 850f);
            if (_resizingTopEdge && string.Equals(_config.QuickPanelPosMode, "custom", StringComparison.OrdinalIgnoreCase))
                _config.QuickPanelCustomY = CurrentCustomPosition().Y;
            if (!CommitPanelSettings())
            {
                SetGroupBounds(LeftPx, _resizeStartTopPx, _resizeStartHeightDip);
                return;
            }
            _host.PanelGeometryChanged();
            return;
        }

#if SONICROUTE_PHONE
        _pendingDragRowIdx = -1;
        _pendingSystemDrag = false;
        if (_draggingCrossDevice)
        {
            _draggingCrossDevice = false;
            _hit.ActiveId = null;
            var (screenX, screenY) = DipToScreenPx(e.X, e.Y);
            _dragIcon?.Dispose();
            _dragIcon = null;
            var android = _androidDrag;
            _androidDrag = null;
            string? sourceId = CrossDeviceDragHost.DraggedApp?.ExternalSourceId;
            bool? shared = android == null ? null : UpdatePhoneDrop(screenX, screenY, sharedOnly: android.Device.IsApp);
            bool outside = !CrossDeviceDragHost.ContainsScreenPoint(this, screenX, screenY) &&
                !CrossDeviceDragHost.ContainsScreenPoint(_phoneCompanion, screenX, screenY);
            ClearPhoneDrop();
            if (android != null && !ReferenceEquals(_host.Phone.Sources.FindSource(android.Id), android))
                CrossDeviceDragHost.CancelDrag();
            else if (!CrossDeviceDragHost.EndDrag(screenX, screenY))
            {
                if (android != null && (shared != null || outside))
                    _ = CrossDeviceDragHost.FinishAndroidDropAsync(_host, android.Device, android.App, shared, screenX, screenY);
                else if (outside && sourceId != null && _host.HasAirPlay && _host.AirPlay.Source?.Id == sourceId)
                    _host.AirPlay.ShowMirror();
            }
            SetCursorKind(UiCursorKind.Arrow);
            Invalidate();
            return;
        }
#endif

#if SONICROUTE_HOLIDAYS
        if (_holiday?.EndMascotDrag() == true)
        {
            _hit.ActiveId = null;
            if (_holiday.NeedsAnimation) RequestAnimationFrame();
            Invalidate();
            return;
        }
#endif
        if (_scroll.Dragging) { _scroll.EndDrag(); Invalidate(); return; }
        if (_draggingMaster) { _draggingMaster = false; _hit.ActiveId = null; _host.FlushVolumeWrites(); Invalidate(); return; }
        if (_draggingRowIdx >= 0) { _draggingRowIdx = -1; _hit.ActiveId = null; _host.FlushVolumeWrites(); Invalidate(); return; }

        string? active = _hit.ActiveId;
        _hit.ActiveId = null;

        var hit = _hit.HitTest(e.X, e.Y);
        if (hit is null || hit.Value.Id != active) { Invalidate(); return; }

        ActivateFocused(hit.Value, e);
    }

    protected override bool ActivateFocused(UiHitItem item, UiPointerEventArgs e)
    {
        switch (item.Id)
        {
            case "qp.title":
                _pinned = !_pinned;
                Invalidate();
                break;
            case "qp.settings":
                Hide();
                (_onOpenMain ?? _host.OpenProductMain)();
                break;
            case "qp.mic":
                ToggleGlobalMicMute();
                break;
            case "qp.outputs":
                ToggleOutputVolumesPopup();
                break;
#if SONICROUTE_PHONE
            case "qp.phone":
                TogglePhoneCompanion();
                break;
#endif
            case "qp.mastermute":
                ToggleMasterMute();
                break;
            case "qp.masterdev":
                OpenMasterDeviceCombo(item.Bounds);
                break;
            default:
                if (item.Id.StartsWith("qp.appmute:", StringComparison.Ordinal) && TryGetAppIndex(item.Id.AsSpan(11), out int mIdx))
                {
                    ToggleAppMute(mIdx);
                }
                else if (item.Id.StartsWith("qp.expand:", StringComparison.Ordinal) && TryGetAppIndex(item.Id.AsSpan(10), out int eIdx))
                {
                    ToggleRowExpand(eIdx);
                }
                else if (item.Id.StartsWith("qp.appexit:", StringComparison.Ordinal) && TryGetAppIndex(item.Id.AsSpan(11), out int xIdx))
                {
                    DisconnectExternalRow(xIdx);
                }
                else if (item.Id.StartsWith("qp.appdev:", StringComparison.Ordinal))
                {
                    var rest = item.Id.AsSpan(10);
                    int colon = rest.IndexOf(':');
                    if (colon > 0 && TryGetAppIndex(rest[..colon], out int aIdx))
                    {
                        string devId = rest[(colon + 1)..].ToString();
                        SelectAppOutput(aIdx, devId, e.Ctrl, e.Shift);
                    }
                }
                else if (item.Id.StartsWith("qp.appin:", StringComparison.Ordinal))
                {
                    var rest = item.Id.AsSpan(9);
                    int colon = rest.IndexOf(':');
                    if (colon > 0 && TryGetAppIndex(rest[..colon], out int iIdx))
                    {
                        string devId = rest[(colon + 1)..].ToString();
                        SelectAppInput(iIdx, devId);
                    }
                }
                break;
        }
        return true;
    }

    protected override void OnMouseWheel(float xDip, float yDip, float delta, bool horizontal)
    {
        _revealScrollId = null;
        var hit = _hit.HitTest(xDip, yDip);
        int step = Math.Clamp(_config.VolumeStep, 1, 20);
        if (hit is { } item && AdjustSlider(item.Id, delta > 0 ? step : -step)) return;
        if (_scroll.OnWheel(delta)) Invalidate();
    }

    internal static int PanelSliderKeyDelta(int vk) => vk switch
    {
        0x25 or 0x28 => -1, 0x26 or 0x27 => 1, // arrows
        0x21 => 10, 0x22 => -10, // PageUp / PageDown
        0x24 => -100, 0x23 => 100, // Home / End
        _ => 0,
    };

    private void SetAccessibleVolume(string id, double value) => AdjustSlider(id, (int)Math.Round(value), absolute: true);

    private bool AdjustSlider(string id, int value, bool absolute = false)
    {
        if (id == "qp.masterslider")
        {
            int previous = _masterVolume;
            _masterVolume = Math.Clamp(absolute ? value : _masterVolume + value, 0, 100);
            QueueMasterVolume(_masterVolume);
            SyncMasterToOutputPopup(_masterVolume, null);
            if (_masterVolume != previous) Invalidate();
        }
        else if (id.StartsWith("qp.appslider:", StringComparison.Ordinal) && TryGetAppIndex(id.AsSpan(13), out int index) && _rows[index].Available)
        {
            var row = _rows[index];
            int previous = row.Volume;
            row.Volume = Math.Clamp(absolute ? value : row.Volume + value, 0, 100);
            QueueAppVolume(row, row.Volume);
            if (row.Volume != previous) Invalidate();
        }
        else return false;
        return true;
    }

    protected override bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        _revealScrollId = null;
        int delta = PanelSliderKeyDelta(vk);
        if (!ctrl && !alt && delta != 0 && _hit.TryGetFocus(out var item, out _) && AdjustSlider(item.Id, delta)) return true;
        if (vk == 0x1B /*VK_ESCAPE*/)
        {
            if (_adjustMode)
            {
                CancelAdjustMode();
                return true;
            }
#if SONICROUTE_PHONE
            if (_draggingCrossDevice)
            {
                ReleasePointerCapture();
                Invalidate();
                return true;
            }
#endif
            if (_presetMenu is { IsDisposed: false, IsVisible: true }) { ClosePresetMenu(); return true; }
            if (_comboPopup is { IsDisposed: false, IsVisible: true }) { CloseCombo(); return true; }
            Hide();
            OnDismissRequested?.Invoke();
            return true;
        }
        return false;
    }

    protected override void OnActivated(bool active)
    {
#if SONICROUTE_HOLIDAYS
        _windowActive = active;
        RefreshFrameCadence();
#endif
        if (!active) CheckAutoDismiss();
    }

    private void CheckAutoDismiss()
    {
        if (_pinned || _adjustMode || HasOpenModal || !IsPanelOpen) return;
        _host.TryPost(() =>
        {
            if (_pinned || _adjustMode || HasOpenModal || !IsPanelOpen) return;
            nint fg = ShellNative.GetForegroundWindow();
            if (fg == Handle) return;
            if (_outputVolumesPopup is { IsPanelOpen: true } && fg == _outputVolumesPopup.Handle) return;
#if SONICROUTE_PHONE
            if (_phoneCompanion is { IsPanelOpen: true } && (fg == _phoneCompanion.Handle || _phoneCompanion.HasOpenModal)) return;
#endif
            if (_comboPopup is { IsDisposed: false, IsVisible: true } && fg == _comboPopup.Handle) return;
            Hide();
            OnDismissRequested?.Invoke();
        });
    }

    private void ShowMasterPresetsMenu(float xDip, float yDip)
    {
        ClosePresetMenu();
        var items = new List<UiMenuItem>(PresetPercentages.Length);
        foreach (int pct in PresetPercentages)
        {
            int captured = pct;
            items.Add(new UiMenuItem
            {
                Text = $"{captured}%",
                Checked = _masterVolume == captured,
                Click = () =>
                {
                    _presetMenu = null;
                    _masterVolume = captured;
                    QueueMasterVolume(captured);
                    SyncMasterToOutputPopup(captured, null);
                    Invalidate();
                },
            });
        }
        var pt = DipToScreenPx(xDip, yDip);
        AttachPresetMenu(PopupMenuWindow.ShowAtCursor(_theme, items, Handle, pt.X, pt.Y));
    }

    private void ShowRowOptionsMenu(AppRowState row, float xDip, float yDip)
    {
        ClosePresetMenu();
        UiMenuItem option;
        if (_host.Audio.Groups.Find(row.App.AudioGroupId) is { } group)
        {
            option = new UiMenuItem
            {
                Text = L10n.T("Group.ShowMembers"), Checked = !group.HideMembers,
                Click = () =>
                {
                    _presetMenu = null;
                    if (!group.HideMembers && row.Children?.Any(child => child.Identity == _expandedAppId) == true)
                        _expandedAppId = null;
                    _host.Audio.Groups.Change(group.Id, current => current with { HideMembers = !group.HideMembers });
                }
            };
        }
        else if (row.Available && _host.Audio.Groups.TargetsFor(row.App).Length > 0)
        {
            option = PlaybackSelection.GroupMenu(_host.Audio.Groups, row.MemberOf, target =>
            {
                _presetMenu = null;
                int index = _rows.FindIndex(current => SameAppSession(current, row));
                if (index >= 0 && _rows[index].MemberOf?.Id == row.MemberOf?.Id)
                    SelectAppOutput(index, target, ctrl: false, shift: false);
            });
        }
        else return;
        var pt = DipToScreenPx(xDip, yDip);
        AttachPresetMenu(PopupMenuWindow.ShowAtCursor(_theme, [option], Handle, pt.X, pt.Y, schedule: _host.ScheduleOnce));
    }

    private void ShowAppPresetsMenu(AppRowState row, float xDip, float yDip)
    {
        ClosePresetMenu();
        var items = new List<UiMenuItem>(PresetPercentages.Length);
        foreach (int pct in PresetPercentages)
        {
            int captured = pct;
            items.Add(new UiMenuItem
            {
                Text = $"{captured}%",
                Checked = row.Volume == captured,
                Click = () =>
                {
                    _presetMenu = null;
                    row.Volume = captured;
                    QueueAppVolume(row, captured);
                    Invalidate();
                },
            });
        }
        var pt = DipToScreenPx(xDip, yDip);
        AttachPresetMenu(PopupMenuWindow.ShowAtCursor(_theme, items, Handle, pt.X, pt.Y));
    }

    private void AttachPresetMenu(PopupMenuWindow menu)
    {
        _presetMenu = menu;
        menu.Closed += () =>
        {
            if (ReferenceEquals(_presetMenu, menu)) _presetMenu = null;
            CheckAutoDismiss();
        };
    }

    private void ClosePresetMenu()
    {
        if (_presetMenu is { } menu)
        {
            _presetMenu = null;
            if (!menu.IsDisposed) menu.CloseWindow();
        }
    }

    private void QueueAppVolume(AppRowState row, int value) => _host.QueueAppVolume(row.App, value);

    internal void RefreshFromHost()
    {
        RefreshData();
        if (_outputVolumesPopup is { IsPanelOpen: true }) _outputVolumesPopup.RefreshFromHost();
    }

    internal void ConfirmVolume(VolumeUpdate update)
    {
        var (kind, flow, identity, output, state) = update;
        if (kind == VolumeTargetKind.Endpoint)
        {
            if (flow == Flow.Capture)
            {
                if (!string.IsNullOrEmpty(output))
                {
                    _captureMuted[output] = state.Muted;
                    bool muted = _captureMuted.Values.All(m => m);
                    bool micChanged = !_micKnown || _globalMicMuted != muted;
                    _micKnown = true;
                    _globalMicMuted = muted;
                    if (micChanged && IsVisible) Invalidate();
                }
                return;
            }
            OnOutputPopupEndpointChanged(output, state.Percent, state.Muted);
            _outputVolumesPopup?.SyncEndpointState(output, state.Percent, state.Muted);
            return;
        }
        if (flow == Flow.Capture || identity == null) return;
        _outputVolumesPopup?.SyncAppState(identity, output, state);
        if (kind != VolumeTargetKind.App) return;
        bool changed = false;
        for (int i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            if (row.Identity == identity)
            {
                int volume = i == _draggingRowIdx ? row.Volume : state.Percent;
                changed |= row.Volume != volume || row.Muted != state.Muted;
                row.Volume = volume;
                row.Muted = state.Muted;
            }
            if (row.Children != null)
            {
                foreach (var child in row.Children)
                {
                    if (child.Identity == identity)
                    {
                        child.Volume = state.Percent;
                        child.Muted = state.Muted;
                    }
                }
            }
        }
        if (changed && IsVisible) Invalidate();
    }

    private void QueueMasterVolume(int level)
    {
        string? target = _config.PanelChangeSystemDefault ? _defaultOutputId : (_panelOutputId ?? _defaultOutputId);
        _host.QueueEndpointVolume(Flow.Render, target, level, _defaultOutputId);
    }

    private void ToggleMasterMute()
    {
        _masterMuted = !_masterMuted;
        SyncMasterToOutputPopup(null, _masterMuted);
        Invalidate();

        string? target = _config.PanelChangeSystemDefault ? _defaultOutputId : (_panelOutputId ?? _defaultOutputId);
        string title = ResolveDeviceDisplayName(_outputs, target);
        _host.ToggleEndpointMute(Flow.Render, target, _defaultOutputId, title, showOsd: true);
    }

    private void ToggleGlobalMicMute()
    {
        _globalMicMuted = !_globalMicMuted;
        Invalidate();
        _host.ToggleGlobalMicMute(showOsd: true);
    }

    private void ToggleAppMute(int rowIdx)
    {
        if (rowIdx < 0 || rowIdx >= _rows.Count) return;
        var row = _rows[rowIdx];
        if (!row.Available) return;

        row.Muted = !row.Muted;
        _outputVolumesPopup?.SyncAppState(row.Identity, null, new(row.Volume, row.Muted, 1));
        Invalidate();
        _host.ToggleAppMute(row.App);
    }

    private void ToggleRowExpand(int rowIdx)
    {
        if (rowIdx < 0 || rowIdx >= _rows.Count) return;
        var target = _rows[rowIdx];
        bool next = !target.Expanded;

        string? previous = _expandedAppId;
        _expandedAppId = next ? target.Identity : null;
        _revealScrollId = next && PanelAnimationsEnabled ? target.Identity : null;
        foreach (var row in _rows) row.Expanded = next && ReferenceEquals(row, target);

        if (PanelAnimationsEnabled)
        {
            long now = Stopwatch.GetTimestamp();
            if (previous != null && previous != _expandedAppId && _deviceReveals.TryGetValue(previous, out var oldReveal))
                oldReveal.Amount.Retarget(0f, now, 140);
            if (next)
            {
                if (!_deviceReveals.TryGetValue(target.Identity, out var reveal))
                    _deviceReveals.Add(target.Identity, reveal = new DeviceReveal());
                reveal.Amount.Retarget(1f, now, 180);
            }
            RequestAnimationFrame();
        }
        else _deviceReveals.Clear();
        Invalidate();

        if (!next) { SyncOutputContext(); return; }
        var app = target.App;
        bool includeInputs = _config.ExperimentalMic && _config.MicInPanel && !target.IsExternal;
        long generation = _routeRevision;
        _ = Task.Run(() =>
        {
            try
            {
                string? persisted = _host.Audio.ReadRoute(app, Flow.Render);
                string route = string.IsNullOrWhiteSpace(persisted) || AudioService.IsSystemDefault(persisted)
                    ? AudioService.SystemDefaultDeviceId
                    : AudioPolicyConfig.UnpackDeviceId(persisted);
                var selected = _host.Audio.GetSelectedOutputs(app).ToHashSet(IdCmp);
                if (selected.Count == 0) selected.Add(route);

                string inputRoute = AudioService.SystemDefaultInputDeviceId;
                if (includeInputs)
                {
                    string? pin = _host.Audio.ReadRoute(app, Flow.Capture);
                    inputRoute = string.IsNullOrWhiteSpace(pin) || AudioService.IsSystemDefault(pin)
                        ? AudioService.SystemDefaultInputDeviceId
                        : AudioPolicyConfig.UnpackDeviceId(pin);
                }

                _host.TryPost(() =>
                {
                    if (IsDisposed || generation != _routeRevision ||
                        _rows.Find(r => r.Identity == target.Identity && r.Expanded) is not { } current) return;
                    if (!_pendingRoutes.ContainsKey((current.Identity, Flow.Render)))
                    {
                        current.NativeOutputId = route;
                        current.SelectedOutputs = selected;
                    }
                    if (!_pendingRoutes.ContainsKey((current.Identity, Flow.Capture))) current.NativeInputId = inputRoute;
                    SyncOutputContext();
                    if (IsVisible) Invalidate();
                });
            }
            catch { }
        });
    }

    private void SelectAppOutput(int rowIdx, string devId, bool ctrl, bool shift)
    {
        if (rowIdx < 0 || rowIdx >= _rows.Count) return;
        var row = _rows[rowIdx];
        if (!row.Available) return;

        var choices = BuildOutputChoicesForRow(row);
        string[] order = choices.Select(c => c.Id).ToArray();
        bool isMultiExternal = PlaybackSelection.IsMultiOutputExternal(_host.Audio, row.App);
        if (row.IsExternal && !isMultiExternal)
        {
            ctrl = false;
            shift = false;
        }
        bool primarySwitch = AudioGroup.IsTarget(devId) || !ctrl && !shift &&
            (row.App.AudioGroupId != null || row.MemberOf != null || AudioGroup.IsTarget(row.NativeOutputId));
        devId = PlaybackSelection.ToggleGroupTarget(row.MemberOf?.Target, devId);
        if (primarySwitch) ctrl = shift = false;
        string[] nextOutputs = primarySwitch
            ? PlaybackSelection.ReplacePrimary(row.SelectedOutputs, row.NativeOutputId, devId)
            : PlaybackSelection.SelectRange(order, row.SelectedOutputs, devId, row.OutputAnchor, ctrl, shift);
        if (nextOutputs.Length == 0) nextOutputs = [AudioService.SystemDefaultDeviceId];

#if SONICROUTE_PHONE
        if (row.IsExternal && _host.Audio.ExternalAudio?.FindSession(row.App.ExternalSourceId) is AndroidAudioSession android && android.State.Device is { } sourceDevice)
        {
            bool OwnForcedOutput(string id) => AndroidOutputIdentity.TryParseDeviceId(id, out var key, out _)
                && IdCmp.Equals(key, AndroidDeviceIdentity.Key(sourceDevice));
            if (nextOutputs.Contains(AndroidAudioSession.SourcePhoneOutputId, IdCmp) &&
                (nextOutputs.Any(OwnForcedOutput) || ctrl == shift && nextOutputs.Length > 1 &&
                    IdCmp.Equals(devId, AndroidAudioSession.SourcePhoneOutputId)))
            {
                ShowDeviceError(L10n.T("Group.OriginalPrimary"));
                return;
            }
        }
#endif

        // A plain click or Ctrl+Shift explicitly chooses the primary; range/toggle keeps it.
        string? explicitPrimary = ctrl == shift ? devId
            : row.SelectedOutputs.Contains(row.NativeOutputId) && nextOutputs.Contains(row.NativeOutputId, IdCmp) ? row.NativeOutputId : null;
#if SONICROUTE_PHONE
        if (row.IsExternal && !PluginHost.IsSource(row.App) && ExternalAudioBridge.DefaultPrimaryConflict(row.App.ExternalSourceId, explicitPrimary, nextOutputs))
        {
            ShowDeviceError(L10n.T("Group.DefaultPrimaryOnly"));
            return;
        }
#endif
        if (!row.IsExternal && AudioGroups.PhonePrimaryConflict(explicitPrimary, nextOutputs))
        {
            ShowDeviceError(L10n.T("Group.PhonePrimaryConflict"));
            return;
        }

        row.OutputAnchor = shift && !ctrl ? (row.OutputAnchor ?? devId) : devId;
        string preferred = PlaybackSelection.SelectPrimary(
            nextOutputs,
            explicitPrimary ?? row.NativeOutputId,
            preferPhysical: !row.IsExternal,
            lowPriorityId: PlaybackSelection.LowPriorityOutputId(_host.Audio, row.App));

        row.SelectedOutputs = new HashSet<string>(nextOutputs, IdCmp);
        row.NativeOutputId = preferred;
        row.CachedOutputLabel = ResolveDeviceDisplayName(row.OutputDevices, preferred);
        Invalidate();

        Task<ControlReply> write;
        if (row.App.AudioGroupId is { } group)
            write = _host.Audio.Groups.Select(group, preferred, ctrl || shift ? nextOutputs : null);
        else
        if (row.IsExternal)
        {
            var previous = _externalOutputWrites;
            write = Task.Run(async () =>
            {
                try { await previous.ConfigureAwait(false); } catch { /* A failed selection does not cancel the next. */ }

#if SONICROUTE_PHONE
                if (primarySwitch && !PluginHost.IsSource(row.App) && _host.Audio.ExternalAudio is { } bridge)
                    return await bridge.SetExternalOutputAsync(row.App, devId).ConfigureAwait(false);
#endif
                return await _host.Audio.SetExternalOutputsAsync(row.App, nextOutputs, preferred).ConfigureAwait(false);
            });
            _externalOutputWrites = write;
        }
        else
        {
            write = !ctrl && !shift
                ? _host.CurrentApp.SelectOutputAsync(row.Pid, devId, FeedbackKind.PanelWarning)
                : _host.CurrentApp.SetOutputsAsync(row.Pid, preferred, nextOutputs, FeedbackKind.PanelWarning);
        }
        ObserveRoute(row.Identity, Flow.Render, write);
    }

    private void SelectAppInput(int rowIdx, string devId)
    {
        if ((uint)rowIdx >= (uint)_rows.Count) return;
        var row = _rows[rowIdx];
        if (row.IsExternal) return;
        if (row.App.AudioGroupId is { } group)
        {
            ObserveRoute(row.Identity, Flow.Capture, _host.Audio.Groups.SelectGroupInput(group, devId));
            return;
        }
        row.NativeInputId = devId;
        Invalidate();

        Task previous = _inputWrites;
        var write = Task.Run(async () =>
        {
            try { await previous.ConfigureAwait(false); } catch { }
            bool applied = _host.Audio.SetRoute(row.Pid, Flow.Capture, AudioService.IsSystemDefault(devId) ? null : devId);
            return new ControlReply(applied ? "ok" : "error: route");
        });
        _inputWrites = write;
        ObserveRoute(row.Identity, Flow.Capture, write);
    }

    private async void ObserveRoute(string identity, Flow flow, Task<ControlReply> write)
    {
        _deviceError = null;
        var key = (identity, flow);
        long version = ++_routeRevision;
        _pendingRoutes[key] = version;
        string? notice;
        try
        {
            var result = await write.ConfigureAwait(false);
            notice = RouteFeedback.Notice(result.Text) ?? (result.Text.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                ? L10n.T("Tray.AudioActionFailed") : null);
        }
        catch (Exception ex) { ExceptionDiagnostics.Record("Panel.Route", ex); notice = L10n.T("Tray.AudioActionFailed"); }
        _host.PostContinuation(() =>
        {
            if (IsDisposed || _pendingRoutes.GetValueOrDefault(key) != version) return;
            _pendingRoutes.Remove(key);
            ++_routeRevision;
            if (notice != null) ShowDeviceError(notice);
            if (IsVisible) RefreshData();
        });
    }

    private void DisconnectExternalRow(int rowIdx)
    {
        if (rowIdx < 0 || rowIdx >= _rows.Count) return;
        var row = _rows[rowIdx];
        if (!row.IsExternal) return;
#if SONICROUTE_PHONE
        _ = Task.Run(async () =>
        {
            try
            {
                if (_host.Audio.ExternalAudio is { } bridge)
                    await bridge.StopExternalSourceAsync(row.App).ConfigureAwait(false);
            }
            catch (Exception ex) { ExceptionDiagnostics.Record("Panel.Disconnect", ex); _host.TryPost(_host.ReportAudioWriteFailure); }
            _host.TryPost(() => { if (IsVisible && !IsDisposed) RefreshData(); });
        });
#endif
    }

    internal void ShowDeviceError(string message)
    {
        if (IsDisposed || !IsVisible) return;
        _deviceError = message;
        Invalidate();
    }

    private void SelectSystemDefault(string id)
    {
        _deviceError = null;
        long request = ++_defaultDeviceRequest;
        _host.SubmitPanelAudio(() =>
        {
            bool applied = false;
            try
            {
                applied = _host.Audio.SetDefault(Flow.Render, id)
                    && IdCmp.Equals(ProductAudio.DefaultId(Flow.Render, Role.Multimedia), id)
                    && IdCmp.Equals(ProductAudio.DefaultId(Flow.Render, Role.Console), id);
            }
            catch (Exception ex) { ExceptionDiagnostics.Record("Panel.Default", ex); }
            _host.PostContinuation(() =>
            {
                if (IsDisposed || request != _defaultDeviceRequest) return;
                if (!applied) ShowDeviceError(L10n.T("Tray.AudioActionFailed"));
                if (_outputVolumesPopup is { IsPanelOpen: true }) _outputVolumesPopup.RefreshData();
                _host.NotifyAudioVisualChanged();
            });
        });
    }

    private void OpenMasterDeviceCombo(UiRect anchor)
    {
        var visibleOutputs = _outputs.Where(d => _config.IsDeviceShown(EDataFlow.eRender, d.PreferenceId)).ToArray();
        var choices = visibleOutputs
            .Select(d => new ComboChoice(d.Id, _config.DeviceNames.GetValueOrDefault(d.Id, d.Name)
                + (IdCmp.Equals(d.Id, _defaultOutputId) ? L10n.T("Ov.Default") : ""), UiIcon.Headphones))
            .ToList();
        if (choices.Count == 0) return;

        string selected = _config.PanelChangeSystemDefault ? (_defaultOutputId ?? choices[0].Key) : (_panelOutputId ?? _defaultOutputId ?? choices[0].Key);
        CloseCombo();
        _comboPopup = ComboPopupWindow.ShowFor(_theme, this, anchor, choices, selected, picked =>
        {
            _comboPopup = null;
            _deviceError = null;
            if (_config.PanelChangeSystemDefault)
                SelectSystemDefault(picked.Key);
            else
            {
                _panelOutputId = picked.Key;
                RefreshData();
            }
        });
        _comboPopup.Closed += OnComboClosed;
        if (IsVisible) Invalidate();
    }

    private void OnComboClosed()
    {
        if (_comboPopup != null) _comboPopup.Closed -= OnComboClosed;
        _comboPopup = null;
        if (IsVisible) Invalidate();
        CheckAutoDismiss();
    }

    private void CloseCombo()
    {
        if (_comboPopup != null) _comboPopup.Closed -= OnComboClosed;
        ComboPopupWindow.Close(ref _comboPopup);
    }

    private void ToggleOutputVolumesPopup()
    {
        if (_adjustMode) return;
        _config.QuickPanelShowAllOutputVolumes = !_config.QuickPanelShowAllOutputVolumes;
        if (!CommitPanelSettings()) return;
        SyncCompanionsVisibility();
        _host.InvalidateSharedBackgroundPreview();
        Invalidate();
    }

#if SONICROUTE_PHONE
    private void TogglePhoneCompanion()
    {
        _config.QuickPanelShowPhoneAudio = !_config.QuickPanelShowPhoneAudio;
        if (!CommitPanelSettings()) return;
        SyncCompanionsVisibility();
        _host.InvalidateSharedBackgroundPreview();
        Invalidate();
    }
#endif

    private void SyncCompanionsVisibility()
    {
        if (!IsPanelOpen) return;

        UiRect? phoneOccupied = null;
#if SONICROUTE_PHONE
        if (_config.QuickPanelShowPhoneAudio)
        {
            _phoneCompanion ??= new PhoneAudioWindowView(_host, _config, TogglePhoneCompanion, CheckAutoDismiss);
            _phoneCompanion.ShowForOwner(this);
            float s = DpiScale;
            phoneOccupied = new UiRect(_phoneCompanion.LeftPx / s, _phoneCompanion.TopPx / s, _phoneCompanion.WidthDip, _phoneCompanion.HeightDip);
        }
        else if (_phoneCompanion is { IsPanelOpen: true })
        {
            _phoneCompanion.Hide();
        }
#endif

        if (_config.QuickPanelShowAllOutputVolumes && !_adjustMode)
        {
            _outputVolumesPopup ??= new OutputVolumesPopupWindow(_host, _config, SelectSystemDefault, ToggleOutputVolumesPopup,
                CheckAutoDismiss, OnOutputPopupEndpointChanged);
            _outputVolumesPopup.ShowForOwner(this, phoneOccupied);
            SyncOutputContext();
        }
        else if (_outputVolumesPopup is { IsPanelOpen: true })
        {
            _outputVolumesPopup.Hide();
        }
        UpdateSharedBackgroundLayout();
    }

    private void OnOutputPopupEndpointChanged(string? deviceId, int? volume, bool? muted)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        string? masterTarget = _config.PanelChangeSystemDefault ? _defaultOutputId : (_panelOutputId ?? _defaultOutputId);
        bool matches = AudioService.IsSystemDefault(deviceId)
            ? _config.PanelChangeSystemDefault || (masterTarget != null && IdCmp.Equals(masterTarget, _defaultOutputId))
            : masterTarget != null && IdCmp.Equals(deviceId, masterTarget);
        if (!matches) return;

        int nextVolume = _draggingMaster ? _masterVolume : volume ?? _masterVolume;
        bool nextMuted = muted ?? _masterMuted;
        if (_masterVolume == nextVolume && _masterMuted == nextMuted) return;
        _masterVolume = nextVolume;
        _masterMuted = nextMuted;
        if (IsVisible) Invalidate();
    }

    private void SyncMasterToOutputPopup(int? volume, bool? muted)
    {
        string? masterTarget = _config.PanelChangeSystemDefault ? _defaultOutputId : (_panelOutputId ?? _defaultOutputId);
        if (masterTarget != null) _outputVolumesPopup?.SyncEndpointState(masterTarget, volume, muted);
    }

    private void SetGroupBounds(int left, int top, float height)
    {
        // Anchor the visible edge, independent of the current compositor policy.
        SetPanelBoundsPx(left, top, UiMetrics.QuickPanelSurfaceWidth, height, deferPresentation: true);
        RefreshCompanionBounds();
    }

    internal void RefreshCompanionBounds()
    {
        RepositionCompanions(deferPresentation: true);
        UpdateSharedBackgroundLayout();
        PresentPanelBounds();
#if SONICROUTE_PHONE
        _phoneCompanion?.PresentPanelBounds();
#endif
        _outputVolumesPopup?.PresentPanelBounds();
    }

    private void RepositionCompanions(bool deferPresentation = false)
    {
        UiRect? phoneOccupied = null;
#if SONICROUTE_PHONE
        if (_phoneCompanion is { IsPanelOpen: true })
        {
            _phoneCompanion.RepositionForOwner(this, deferPresentation);
            float s = DpiScale;
            phoneOccupied = new UiRect(_phoneCompanion.LeftPx / s, _phoneCompanion.TopPx / s, _phoneCompanion.WidthDip, _phoneCompanion.HeightDip);
        }
#endif
        if (_outputVolumesPopup is { IsPanelOpen: true })
        {
            _outputVolumesPopup.RepositionForOwner(this, phoneOccupied, deferPresentation);
        }
    }

    protected override bool CanFinishPanelClose => _outputVolumesPopup?.IsVisible != true
#if SONICROUTE_PHONE
        && _phoneCompanion?.IsVisible != true
#endif
        ;

    protected override void OnPanelClosing()
    {
        CloseCombo();
        ClosePresetMenu();
        _outputVolumesPopup?.Hide();
#if SONICROUTE_PHONE
        _phoneCompanion?.Hide();
#endif
    }

    private void HideCompanions()
    {
        _outputVolumesPopup?.HideImmediately();
#if SONICROUTE_PHONE
        _phoneCompanion?.HideImmediately();
#endif
    }

    private void DisposeCompanions()
    {
        _outputVolumesPopup?.Dispose();
        _outputVolumesPopup = null;
#if SONICROUTE_PHONE
        _phoneCompanion?.Dispose();
        _phoneCompanion = null;
#endif
    }

    internal void ApplyConfiguredBounds()
    {
        if (!_adjustMode)
        {
            var placement = GetConfiguredPlacement(_config);
            SetGroupBounds(placement.Left, placement.Top, placement.Height);
            return;
        }
        GetMonitorWorkAreaForWindow(Handle, out _, out int mt, out _, out int mb, out uint monDpi);
        float s = monDpi / 96f;
        float maxH = MathF.Max(240f, (mb - mt) / s - 16f);
        float h = Math.Clamp(_config.QuickPanelHeight, UiMetrics.QuickPanelMinHeight, UiMetrics.QuickPanelMaxHeight);
        SetGroupBounds(LeftPx, TopPx, MathF.Min(h, maxH));
    }

    private static float PrimaryCoordinateScale()
    {
        GetMonitorWorkAreaForPoint(0, 0, out _, out _, out _, out _, out uint primaryDpi);
        return primaryDpi / 96f;
    }

    private (int X, int Y) CurrentCustomPosition()
    {
        float scale = PrimaryCoordinateScale();
        return (Math.Max(0, (int)MathF.Round(LeftPx / scale)), Math.Max(0, (int)MathF.Round(TopPx / scale)));
    }

    private bool CommitPanelSettings()
    {
        if (ConfigService.TryCommit(_config)) return true;
        _host.PublishOsd(BuildIdentity.DisplayName, L10n.T("Tray.SaveFailed"), success: false);
        Invalidate();
        return false;
    }

    private void SaveAdjustPosition()
    {
        _config.QuickPanelPosMode = "custom";
        (_config.QuickPanelCustomX, _config.QuickPanelCustomY) = CurrentCustomPosition();
        if (!CommitPanelSettings()) { CancelAdjustMode(); return; }
        if (_adjustMode)
        {
            _adjustMode = false;
            _host.NotifyAdjustmentChanged();
        }
        _adjustDragging = false;
        _host.ViewSettingsChanged();
        _host.PublishOsd("📍", L10n.T("Exp.PanelPosSaved"), success: true);
        SyncCompanionsVisibility();
        Invalidate();
    }

    internal void CancelAdjustMode()
    {
        if (!_adjustMode) return;
        _adjustMode = false;
        _host.NotifyAdjustmentChanged();
        if (_adjustDragging)
        {
            _adjustDragging = false;
            SetGroupAcrylicMotion(false);
            ReleasePointerCapture();
        }
        MovePx(_adjustOrigLeftPx, _adjustOrigTopPx);
        SyncCompanionsVisibility();
        Invalidate();
    }

    private void SetGroupAcrylicMotion(bool active)
    {
        SetAcrylicInteractiveMotion(active);
        _outputVolumesPopup?.SetCompanionAcrylicMotion(active);
#if SONICROUTE_PHONE
        _phoneCompanion?.SetCompanionAcrylicMotion(active);
#endif
    }

    private void CancelActiveInteractions()
    {
        SetGroupAcrylicMotion(false);
        if (_resizingHeight)
        {
            _resizingHeight = false;
            if (IsPanelOpen) SetGroupBounds(LeftPx, _resizeStartTopPx, _resizeStartHeightDip);
        }
        if (_adjustDragging)
        {
            _adjustDragging = false;
            MovePx(_adjustOrigLeftPx, _adjustOrigTopPx);
            if (IsPanelOpen) RefreshCompanionBounds();
        }
        _scroll.EndDrag();
        if (_draggingMaster || _draggingRowIdx >= 0) _host.FlushVolumeWrites();
        _draggingMaster = false;
        _draggingRowIdx = -1;
        _rightPressId = null;
        _hit.ActiveId = null;
#if SONICROUTE_PHONE
        _pendingDragRowIdx = -1;
        _pendingSystemDrag = false;
        if (_draggingCrossDevice)
        {
            _draggingCrossDevice = false;
            _dragIcon?.Dispose();
            _dragIcon = null;
            _androidDrag = null;
            ClearPhoneDrop();
            CrossDeviceDragHost.CancelDrag();
        }
#endif
    }

    private void SubscribeEvents(bool enable)
    {
        if (enable == _eventsSubscribed) return;
        _eventsSubscribed = enable;
        if (enable)
        {
            _host.CurrentApp.CurrentChanged += OnCurrentAppChanged;
            AudioDiagnostics.Changed += OnAudioDiagnosticsChanged;
        }
        else
        {
            _host.CurrentApp.CurrentChanged -= OnCurrentAppChanged;
            AudioDiagnostics.Changed -= OnAudioDiagnosticsChanged;
        }
    }

    private void OnAudioDiagnosticsChanged()
    {
        if (!IsVisible || IsDisposed) return;
        _host.TryPost(() => { if (IsVisible && !IsDisposed) Invalidate(); });
    }

    private void OnCurrentAppChanged()
    {
        if (!IsVisible || IsDisposed) return;
        _host.TryPost(() =>
        {
            if (IsVisible && !IsDisposed) Invalidate();
        });
    }

#if SONICROUTE_PHONE
    private void BeginSystemDrag(PhoneAudioWindowView panel, float xDip, float yDip, string? sourceId = null)
    {
        _draggingCrossDevice = true;
        var (screenX, screenY) = DipToScreenPx(xDip, yDip);
        _dragIcon = new DragIconWindow(null, L10n.T("Phone.SystemAudio"), _theme.TextPrimary,
            screenX, screenY, UiIcon.Speaker);
        CrossDeviceDragHost.BeginSystemDrag(panel.SystemTarget() with { SourceId = sourceId }, screenX, screenY);
        SetCursorKind(UiCursorKind.Hand);
        Invalidate();
    }

    private bool TryGetPhoneIcon(AppRowState row)
    {
        if (row.App.ProcessName is not { } name || !name.StartsWith("android:", StringComparison.Ordinal)) return false;
        var live = row.App.ExternalSourceId is { } id ? _host.Phone.Sources.FindSource(id) : null;
        var app = live?.App ?? new AndroidApp(name["android:".Length..], row.DisplayName, 0, "", row.App.ExternalIconPng);
        if (app.IsDeviceAudio) return false;
        app = _phoneIcons.Resolve(live?.Device, app);
        bool hasCustomName = _config.AppNames.TryGetValue(name, out var customName) && !string.IsNullOrWhiteSpace(customName);
        if (live != null && !hasCustomName && row.DisplayName == app.Package && !string.IsNullOrWhiteSpace(app.Name))
            row.DisplayName = app.Name;
        bool ready = _phoneIcons.TryGet(app, out var pixels, out row.ExtIconW, out row.ExtIconH, out row.ExtIconVer, row.Identity);
        row.ExternalIconBgra = ready ? pixels : null;
        return ready;
    }
#endif

    internal enum PlaybackRole { None, Native, Mirror }

    internal static PlaybackRole OutputRole(string? primary, HashSet<string>? outputs, string id) =>
        IdCmp.Equals(primary, id) ? PlaybackRole.Native :
        outputs?.Contains(id) == true ? PlaybackRole.Mirror : PlaybackRole.None;

    internal static UiColor OutputColor(PlaybackRole role, UiThemePalette theme) => role switch
    {
        PlaybackRole.Native => theme.Accent,
        PlaybackRole.Mirror => theme.DeviceMirrorBorder,
        _ => theme.Border
    };

    private void SyncOutputContext()
    {
        if (_outputVolumesPopup is not { IsPanelOpen: true } popup) return;
        var row = _rows.Find(item => item.Expanded);
        if (row == null) { popup.ShowSystem(); return; }
        if (_pendingRoutes.ContainsKey((row.Identity, Flow.Render))) return;
        var outputs = row.SelectedOutputs.Prepend(row.NativeOutputId).Distinct(IdCmp)
            .Select(id => new OutputVolumesPopupWindow.Output(id, ResolveDeviceDisplayName(row.OutputDevices, id),
                OutputRole(row.NativeOutputId, row.SelectedOutputs, id),
                AudioService.IsSystemDefault(id) || AudioGroup.IsTarget(id) ||
                    row.OutputDevices.Any(d => IdCmp.Equals(d.Id, id)))).ToArray();
        popup.ShowApp(row.App, row.DisplayName, row.Volume, row.Muted, row.Available, _defaultOutputId, outputs);
    }

    private string ResolveDeviceDisplayName(Endpoint[] devices, string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId) || AudioService.IsSystemDefault(deviceId))
            return L10n.T("Dev.SystemDefaultOut");
        if (_host.Audio.Groups.Target(deviceId) is { } group) return _host.Audio.Groups.Label(group);
        if (_config.DeviceNames.TryGetValue(deviceId, out string? custom) && !string.IsNullOrWhiteSpace(custom))
            return custom;
        var found = devices.FirstOrDefault(d => IdCmp.Equals(d.Id, deviceId));
        return found?.Name ?? L10n.T("Dev.Unknown");
    }


}
