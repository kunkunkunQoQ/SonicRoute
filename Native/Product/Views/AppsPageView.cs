using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Graphics;
using SonicRoute.Native.Ui;
#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
#endif

namespace SonicRoute.Native.Product.Views;

internal sealed partial class AppsPageView : IViewPage, IViewDockPage
{
    private static readonly StringComparer IdCmp = StringComparer.OrdinalIgnoreCase;

    private enum AppFilterMode { All, Active, Saved, Hidden }

    private readonly IViewHostActions _actions;
    private readonly AliasEditor _aliasEditor;
    private readonly Action _appIconLoaded;
    private UiHitMap? _hit;
    private readonly Dictionary<string, Action> _clicks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AudioAppInfo> _appRows = new(StringComparer.Ordinal);

    private List<AudioAppInfo> _apps = new();
    private List<AudioAppInfo> _filteredApps = new();
    private string _searchQuery = "";
    private AppFilterMode _filterMode = AppFilterMode.All;

    private Endpoint[] _outputs = Array.Empty<Endpoint>();
    private Endpoint[] _inputs = Array.Empty<Endpoint>();
    private string? _outputChoicesIdentity;
    private string? _windowsDefaultRenderId, _routingDefaultRenderId;
    private string? _windowsDefaultCaptureId;
    private Dictionary<string, bool> _mutedByIdentity = new(StringComparer.Ordinal);

    // Globally shared device volume/mute cache across all app canvases (keyed by "render:<id>" / "capture:<id>")
    private readonly Dictionary<string, (int Volume, bool Muted, bool Available)> _deviceVolumes = new(IdCmp);

    private readonly HashSet<string> _multiSelected = new(StringComparer.Ordinal);
    private string? _selectedIdentity;
    private string? _selectionAnchorIdentity;
    private bool _autoSelectApp = true;
    private AudioAppInfo? _selectedApp;

    private int _selectedVolume = -1;
    private bool _selectedMuted;
    private string _nativeOutput = AudioService.SystemDefaultDeviceId;
    private string _nativeInput = AudioService.SystemDefaultInputDeviceId;
    private string[] _selectedOutputs = [];
    private string[]? _pendingOutputs;
    private string[] DisplayedOutputs => _pendingOutputs ?? _selectedOutputs;
    private string? _pendingPrimary;
    private readonly Dictionary<string, MirrorGainState> _mirrorGains = new(IdCmp);

    private UiRect _searchBoxRect;
    private UiRect _filterBtnRect;

    private bool _active;
    private bool _refreshing;
    private bool _refreshPending;
    private bool _forceAppsRefreshPending;
    private int _activationGen;
    private int _stateGen;
    private int _mirrorGainRevision;
    private int _outputEditGen;
    private Task _inputWrites = Task.CompletedTask;
    private string? _pendingInput;
    private string DisplayedInput => _pendingInput ?? _nativeInput;
    private int _inputEditGen;
    private Task _externalOutputs = Task.CompletedTask;
#if SONICROUTE_PHONE
    private bool _phoneSubscribed;
    private string? _externalPeakSourceId;
    private float _externalPeak;
    private int _externalPeakWakePending;
    private IDisposable? _externalPeakSample;
#endif

    public bool HasOpenModal => _outputPopup is { IsDisposed: false, IsVisible: true };
    internal bool IsActive => _active;

    internal AppsPageView(IViewHostActions actions)
    {
        _actions = actions;
        Dock = new UiDockRail(DockItemPrefix, actions.Invalidate);
        _aliasEditor = new(actions);
        _appIconLoaded = () => _actions.Host.TryPost(InvalidateAppIcon);
    }

    private void InvalidateAppIcon()
    {
        if (_active) _actions.Invalidate();
    }

#if SONICROUTE_PHONE
    private void OnPhoneStoreChanged()
    {
        _actions.Host.TryPost(() =>
        {
            if (_active)
            {
                TriggerRefresh(forceAppsRefresh: false);
                _actions.Invalidate();
            }
        });
    }

    private void RefreshExternalPeakTarget()
    {
        string? source = _actions.Config.ShowAppPeakMeter && _selectedApp is { IsExternalOffline: false } app
            ? app.ExternalSourceId : null;
        SetExternalPeakTarget(source);
        if (source != null && _externalPeakSample == null) SampleExternalPeak();
    }

    private void SetExternalPeakTarget(string? source)
    {
        if (_externalPeakSourceId == source) return;
        if (_externalPeakSourceId == null) ExternalAudioBridge.PeakActivity += OnExternalPeakActivity;
        else if (source == null) ExternalAudioBridge.PeakActivity -= OnExternalPeakActivity;
        _externalPeakSourceId = source;
        _externalPeak = 0f;
        _externalPeakSample?.Dispose();
        _externalPeakSample = null;
    }

    private void OnExternalPeakActivity()
    {
        if (Interlocked.Exchange(ref _externalPeakWakePending, 1) != 0) return;
        if (!_actions.Host.TryPost(() =>
        {
            Interlocked.Exchange(ref _externalPeakWakePending, 0);
            if (_externalPeakSample == null) SampleExternalPeak();
        }))
            Interlocked.Exchange(ref _externalPeakWakePending, 0);
    }

    private void SampleExternalPeak()
    {
        _externalPeakSample = null;
        if (!_active || _externalPeakSourceId == null || _actions.Host.Audio.ExternalAudio is not { } bridge) return;
        var (active, peak) = bridge.ReadPeak(_externalPeakSourceId, consume: false);
        if (peak != _externalPeak)
        {
            _externalPeak = peak;
            _actions.Invalidate();
        }
        if (active) _externalPeakSample = _actions.Host.ScheduleOnce(TimeSpan.FromMilliseconds(50), SampleExternalPeak);
    }
#endif

    public void OnActivated()
    {
        if (_active) return;
        _active = true;
        _actions.Host.UpdateVisibleEndpointWatch();
        AudioDiagnostics.Changed += OnAudioDiagnosticsChanged;
#if SONICROUTE_PHONE
        if (!_phoneSubscribed)
        {
            _phoneSubscribed = true;
            var phone = _actions.Host.Phone;
            phone.Changed += OnPhoneStoreChanged;
            phone.StartTracking();
            if (phone.Discovery.CurrentDevices == null)
                _ = phone.RefreshInBackgroundAsync();
        }
#endif
        TriggerRefresh(forceAppsRefresh: false);
    }

    public void OnDeactivated()
    {
        _active = false;
        _actions.Host.UpdateVisibleEndpointWatch();
        AudioDiagnostics.Changed -= OnAudioDiagnosticsChanged;
        _pendingGroupRename = null;
        StopGroupPeak();
        if (_groupPress != null) EndGroupDrag(null);
        _activationGen++;
        _refreshPending = false;
        _forceAppsRefreshPending = false;
        CloseDockTools();
        ResetDockHover();
        CancelCanvasInteraction(commitLayout: true);
        ClosePopups();
        FlushCanvasLayoutSave();
        _wireCache.Clear();
        if (!_actions.Config.ExperimentalMic) ReleaseMicResources();
#if SONICROUTE_PHONE
        SetExternalPeakTarget(null);
        if (_phoneSubscribed)
        {
            _phoneSubscribed = false;
            _actions.Host.Phone.Changed -= OnPhoneStoreChanged;
        }
#endif
    }

    private void OnAudioDiagnosticsChanged()
    {
        if (!_active) return;
        _actions.Host.TryPost(() => { if (_active) _actions.Invalidate(); });
    }

    public void ClosePopups()
    {
        if (_outputPopup is { } popup)
        {
            _outputPopup = null;
            if (!popup.IsDisposed) popup.CloseWindow();
        }
    }

    public void OnThemeChanged(UiThemePalette theme)
    {
        _outputPopup?.ApplyTheme(theme);
    }

    public void RefreshData()
    {
        if (_active) TriggerRefresh(forceAppsRefresh: false);
    }

    internal void RefreshSettings()
    {
        if (!_active) return;
        RefreshGroupPeak();
#if SONICROUTE_PHONE
        RefreshExternalPeakTarget();
#endif
        SortAppsStably(_apps);
        RebuildFilteredApps();
        if (_selectedApp != null && _outputChoicesIdentity == _selectedIdentity)
        {
            SyncCanvasNodesAndLayout();
            SyncOutputPopupIfOpen();
        }
    }

    public void OnCaptureLost()
    {
        if (_groupPress != null) EndGroupDrag(null);
        CancelCanvasInteraction(commitLayout: false);
        _dockResultsScroll.EndDrag();
        ResetDockHover();
        _actions.Invalidate();
    }

    public void OnFilesDropped(string[] paths, string? targetId)
    {
        if (targetId == null || paths.Length != 1) return;
        if (!_appRows.TryGetValue(targetId, out var app))
        {
            var source = SourceByHit(ref targetId);
            if (targetId != "canvas.app.icon") return;
            app = source?.App ?? _selectedApp;
        }
        if (app == null) { _actions.ShowNotice(L10n.T("Apps.SelectHint")); return; }
        if (string.IsNullOrWhiteSpace(app.IconKey)) return;
        string ext = Path.GetExtension(paths[0]);
        if (IdCmp.Equals(ext, ".png") || IdCmp.Equals(ext, ".jpg") || IdCmp.Equals(ext, ".jpeg")
            || IdCmp.Equals(ext, ".ico") || IdCmp.Equals(ext, ".exe"))
        {
            ImportCustomIconFromPath(app.IconKey, paths[0]);
        }
        else
        {
            _actions.ShowNotice(L10n.T("AppIcons.Invalid"));
        }
    }

    private void BeginSearchEdit()
    {
        _actions.StartInlineEdit(
            "apps.search",
            _searchBoxRect,
            _searchQuery,
            SetDockSearch,
            (text, viaEnter) =>
            {
                SetDockSearch(text);
                if (viaEnter && _filteredApps.Count != 0 && !string.IsNullOrWhiteSpace(text))
                {
                    var app = _filteredApps[0];
                    CloseDockTools();
                    SelectSingleApp(app);
                }
            },
            selectAll: false);
    }

    private void SetDockSearch(string text)
    {
        if (_searchQuery == text) return;
        _searchQuery = text;
        Dock.ResetScroll();
        _dockResultsScroll.Offset = 0f;
        RebuildFilteredApps();
        _actions.Invalidate();
    }

    private void OpenFilterMenu()
    {
        var items = new List<UiMenuItem>
        {
            new() { Text = GetFilterLabel(AppFilterMode.All), Checked = _filterMode == AppFilterMode.All, Click = () => SetFilterMode(AppFilterMode.All) },
            new() { Text = GetFilterLabel(AppFilterMode.Active), Checked = _filterMode == AppFilterMode.Active, Click = () => SetFilterMode(AppFilterMode.Active) },
            new() { Text = GetFilterLabel(AppFilterMode.Saved), Checked = _filterMode == AppFilterMode.Saved, Click = () => SetFilterMode(AppFilterMode.Saved) },
            new() { Text = GetFilterLabel(AppFilterMode.Hidden), Checked = _filterMode == AppFilterMode.Hidden, Click = () => SetFilterMode(AppFilterMode.Hidden) },
        };
        if (_actions.Config.HiddenPanelApps.Count > 0)
        {
            items.Add(UiMenuItem.Separator());
            items.Add(new UiMenuItem
            {
                Text = L10n.T("Apps.ShowInPanel") + " (" + L10n.T("St.SelectAll") + ")",
                Icon = UiIcon.Refresh,
                Click = UnhideAllPanelApps,
            });
        }
        items.Add(UiMenuItem.Separator());
        items.Add(new UiMenuItem { Text = L10n.T("Group.New"), Icon = UiIcon.Plus, Click = () => CreateGroup() });
        _actions.ShowMenu(_filterBtnRect, items);
    }

    private void SetFilterMode(AppFilterMode mode)
    {
        if (_filterMode == mode) return;
        _filterMode = mode;
        Dock.ResetScroll();
        _dockResultsScroll.Offset = 0f;
        RebuildFilteredApps();
        _actions.Invalidate();
    }

    private static string GetFilterLabel(AppFilterMode mode) => mode switch
    {
        AppFilterMode.Active => L10n.T("Apps.Filter.Active"),
        AppFilterMode.Saved => L10n.T("Apps.Filter.Saved"),
        AppFilterMode.Hidden => L10n.T("Apps.Filter.Hidden"),
        _ => L10n.T("Apps.Filter.All"),
    };

    private bool HasSavedConfig(AudioAppInfo app)
    {
        var cfg = _actions.Config;
        string stableKey = GetStableAppKey(app);
        if (cfg.AppCanvasLayouts.ContainsKey(stableKey) || Groups.For(app) != null) return true;
        if (!string.IsNullOrWhiteSpace(app.AppIdentityKey) &&
            (cfg.AppNames.ContainsKey(app.AppIdentityKey!) || AppIconFiles.GetFileName(cfg, app.AppIdentityKey!) != null))
            return true;
        if (!string.IsNullOrWhiteSpace(app.ProcessName))
        {
            string proc = app.ProcessName!;
            if (cfg.AppNames.ContainsKey(proc) || AppIconFiles.GetFileName(cfg, proc) != null
                || cfg.DisabledAutoSwitchApps.Contains(proc, IdCmp)
                || cfg.HiddenPanelApps.Contains(proc, IdCmp))
                return true;
        }
        if (app.IsExternal && app.ExternalPreferenceKey != null) return true;
        if (!app.IsExternal && app.ProcessId > 0 && AppPlaybackRestore.HasSavedChoice((int)app.ProcessId)) return true;
        return false;
    }

    private void RebuildFilteredApps()
    {
        string q = _searchQuery.Trim();
        _filteredApps.Clear();
        for (int i = 0; i < _apps.Count; i++)
        {
            var app = _apps[i];
            if (_filterMode == AppFilterMode.Active && !app.HasActiveSession && (app.AudioGroupId == null || Groups.Status(app.AudioGroupId).Live == 0)) continue;
            if (_filterMode == AppFilterMode.Saved && !HasSavedConfig(app)) continue;
            if (_filterMode == AppFilterMode.Hidden &&
                (string.IsNullOrWhiteSpace(app.ProcessName) || !_actions.Config.HiddenPanelApps.Contains(app.ProcessName!, IdCmp)))
                continue;

            if (q.Length > 0)
            {
                string label = GetAppDisplayLabel(app);
                bool match = label.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || (app.ProcessName?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)
                    || (app.SourceLabel?.Contains(q, StringComparison.OrdinalIgnoreCase) == true);
                if (!match) continue;
            }
            _filteredApps.Add(app);
        }
    }

    private void SortAppsStably(List<AudioAppInfo> apps)
    {
        // Stable sort independent of transient HasActiveSession changes so rows never jump during playback pauses.
        apps.Sort((a, b) =>
        {
            if (a.AudioGroupId != null || b.AudioGroupId != null)
                return a.AudioGroupId == null ? 1 : b.AudioGroupId == null ? -1 :
                    Array.FindIndex(Groups.All, g => g.Id == a.AudioGroupId).CompareTo(Array.FindIndex(Groups.All, g => g.Id == b.AudioGroupId));
            int extCmp = (a.IsExternal ? 1 : 0).CompareTo(b.IsExternal ? 1 : 0);
            if (extCmp != 0) return extCmp;
            int nameCmp = StringComparer.CurrentCultureIgnoreCase.Compare(GetAppDisplayLabel(a), GetAppDisplayLabel(b));
            if (nameCmp != 0) return nameCmp;
            int procCmp = StringComparer.OrdinalIgnoreCase.Compare(a.ProcessName ?? "", b.ProcessName ?? "");
            if (procCmp != 0) return procCmp;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Identity, b.Identity);
        });
    }

    private void DrawAppIcon(D2dTarget g, UiThemePalette t, AudioAppInfo app, UiRect rect) =>
        ResolveAppIcon(app, GetAppDisplayLabel(app)).Render(g, t, rect);

    private UiItemIcon ResolveAppIcon(AudioAppInfo app, string label)
    {
        if (Groups.Find(app.AudioGroupId) is { } group)
        {
            if (Groups.CustomIcon(group) is not { } file) return new(null, Initial: group.Icon);
            return new(NativeAppIconService.GetCustomIcon(file, _appIconLoaded), UiIcon.Templates);
        }
        bool hasCustomIcon = AppIconFiles.GetFileName(_actions.Config, app) != null;
        if (hasCustomIcon && NativeAppIconService.GetAppIcon(
            _actions.Config,
            (int)app.ProcessId,
            app.IconPath,
            app.ProcessName,
            _appIconLoaded,
            app.IconKey) is { } customBitmap)
            return new(customBitmap);
#if SONICROUTE_PHONE
        if (app.IsExternal && _actions.Host.Audio.ExternalAudio?.GetExternalIcon(app) is { } externalBitmap)
            return new(externalBitmap);
#endif
        if (app.ExternalIconPng is { Length: > 0 } extBytes &&
            NativeAppIconService.GetPngIcon(extBytes, _appIconLoaded) is { } eb)
            return new(eb);
        if (!hasCustomIcon)
        {
            var resolved = NativeAppIconService.GetAppIcon(
                _actions.Config,
                (int)app.ProcessId,
                app.IconPath,
                app.ProcessName,
                _appIconLoaded,
                app.IconKey);
            if (resolved is { } nb) return new(nb);
        }

#if SONICROUTE_PHONE
        if (app.IsExternal && _actions.Host.Audio.ExternalAudio?.GetExternalGlyph(app) is { } glyph)
            return new(null, glyph);
#endif
        string initial = label.Length > 0 ? StringInfo.GetNextTextElement(label).ToUpperInvariant() : "?";
        return new(null, Initial: initial);
    }

    private void TriggerRefresh(bool forceAppsRefresh)
    {
        if (!_active) return;
        if (_refreshing)
        {
            _refreshPending = true;
            _forceAppsRefreshPending |= forceAppsRefresh;
            return;
        }
        _refreshing = true;
        _refreshPending = false;
        forceAppsRefresh |= _forceAppsRefreshPending;
        _forceAppsRefreshPending = false;

        int activation = _activationGen;
        int gen = _stateGen;
        int mirrorRevision = _mirrorGainRevision;
        long appVolAtRead = _actions.Host.AppVolumeRevision;
        long epVolAtRead = _actions.Host.EndpointWriteRevision;
        string? targetIdentity = _selectedIdentity;
        bool autoSelectApp = _autoSelectApp;
        var selectedSnapshot = _selectedApp;
        bool readMic = ShowMic;
        var groupsAtRead = Groups.All;

        _ = Task.Run(() =>
        {
            try
            {
                var winRender = ProductAudio.Devices(Flow.Render);
                var outs = _actions.Host.Audio.RenderDevicesWithPhone(selectedSnapshot, windows: winRender, includePhoneCurrent: true);
                var ins = readMic ? ProductAudio.Devices(Flow.Capture) : Array.Empty<Endpoint>();
                string? defRenderId = winRender.Length > 0 ? TryReadDefaultId(Flow.Render) : null;
                string? routeDefault = groupsAtRead.Length > 0 && winRender.Length > 0
                    ? TryReadDefaultId(Flow.Render, Role.Multimedia) : null;
                string? defCaptureId = readMic && ins.Length > 0 ? TryReadDefaultId(Flow.Capture) : null;

                var apps = _actions.Host.Audio.Apps(forceAppsRefresh, includeOfflineExternal: true);
                if (groupsAtRead.Length != 0) foreach (var app in apps) _ = Groups.Key(app);
                if (groupsAtRead.Length > 0) apps.InsertRange(0, groupsAtRead.Select(AudioGroups.Node));
                var levels = new Dictionary<string, int>(StringComparer.Ordinal);
                var micRoutes = new Dictionary<string, string>(StringComparer.Ordinal);
                var mutedMap = new Dictionary<string, bool>(apps.Count, StringComparer.Ordinal);

                // Read shared device endpoint volumes & mute states
                var devVols = new Dictionary<string, (int Volume, bool Muted, bool Available)>(IdCmp);
                foreach (var ep in outs)
                    if (PluginHost.IsSink(ep.Id)) ReadEndpointVolumeInto(devVols, Flow.Render, ep.Id);
                if (winRender.Length > 0)
                {
                    ReadEndpointVolumeInto(devVols, Flow.Render, AudioService.SystemDefaultDeviceId);
                    foreach (var ep in winRender)
                        ReadEndpointVolumeInto(devVols, Flow.Render, ep.Id);
                }
                if (readMic && ins.Length > 0)
                {
                    ReadEndpointVolumeInto(devVols, Flow.Capture, AudioService.SystemDefaultInputDeviceId);
                    foreach (var ep in ins)
                        ReadEndpointVolumeInto(devVols, Flow.Capture, ep.Id);
                }

                int vol = -1;
                bool muted = false;
                string natOut = AudioService.SystemDefaultDeviceId;
                string natIn = AudioService.SystemDefaultInputDeviceId;
                string[] selOuts = [AudioService.SystemDefaultDeviceId];
                var mirrorGains = new Dictionary<string, MirrorGainState>(IdCmp);

                var liveSelected = targetIdentity != null ? apps.FirstOrDefault(a => a.Identity == targetIdentity) : null;
                if (autoSelectApp && targetIdentity == null && apps.Count > 0)
                {
                    // Auto-pick preferred app on first visit (current foreground/last app if present, else first stably sorted)
                    var preferred = _actions.Host.CurrentApp.Current;
                    liveSelected = preferred != null ? apps.FirstOrDefault(a => a.Identity == preferred.Identity) : null;
                    if (liveSelected == null)
                    {
                        var sortedPreview = new List<AudioAppInfo>(apps);
                        SortAppsStably(sortedPreview);
                        liveSelected = sortedPreview.FirstOrDefault(a => a.AudioGroupId == null) ?? sortedPreview[0];
                    }
                    // Re-fetch phone outputs scoped for the auto-selected app if external
                    if (liveSelected.IsExternal)
                        outs = _actions.Host.Audio.RenderDevicesWithPhone(liveSelected, windows: winRender, includePhoneCurrent: true);
                }

                foreach (var app in apps)
                {
                    try
                    {
                        var volume = _actions.Host.Audio.Volume(app);
                        mutedMap[app.Identity] = volume.Muted;
                        if (groupsAtRead.Length != 0 && volume.Count > 0) levels[app.Identity] = volume.Percent;
                        if (ReferenceEquals(app, liveSelected))
                        {
                            vol = volume.Count > 0 ? volume.Percent : -1;
                            muted = volume.Muted;
                        }
                    }
                    catch { mutedMap[app.Identity] = false; }
                    if (readMic && liveSelected?.AudioGroupId is { } selectedGroup &&
                        !app.IsExternal && app.AudioGroupId == null && Groups.For(app) is { Input: null } parent &&
                        parent.Id == selectedGroup && Groups.Member(app)?.Input == null)
                    {
                        try { micRoutes[app.Identity] = _actions.Host.Audio.ReadDeviceRoute((int)app.ProcessId, Flow.Capture)
                                ?? AudioService.SystemDefaultInputDeviceId; }
                        catch { /* A session can disappear during the snapshot. */ }
                    }
                }

                if (liveSelected != null)
                {
                    try
                    {
                        string? persisted = _actions.Host.Audio.ReadRoute(liveSelected, Flow.Render);
                        natOut = string.IsNullOrWhiteSpace(persisted) || AudioService.IsSystemDefault(persisted)
                            ? AudioService.SystemDefaultDeviceId
                            : AudioPolicyConfig.UnpackDeviceId(persisted);
                        selOuts = _actions.Host.Audio.GetSelectedOutputs(liveSelected);
                        if (selOuts.Length == 0) selOuts = [natOut];
                        foreach (string oid in selOuts)
                            mirrorGains[oid] = _actions.Host.Audio.GetMirrorGain(liveSelected, oid);
                    }
                    catch { }

                    if (readMic && !liveSelected.IsExternal)
                    {
                        try
                        {
                            string? persistedIn = _actions.Host.Audio.ReadRoute(liveSelected, Flow.Capture);
                            natIn = string.IsNullOrWhiteSpace(persistedIn) || AudioService.IsSystemDefault(persistedIn)
                                ? AudioService.SystemDefaultInputDeviceId
                                : AudioPolicyConfig.UnpackDeviceId(persistedIn);
                        }
                        catch { }
                    }
                }

                _actions.Host.TryPost(() =>
                {
                    _refreshing = false;
                    if (!_active) return;
                    if (activation != _activationGen || readMic != ShowMic || !ReferenceEquals(groupsAtRead, Groups.All))
                    {
                        TriggerRefresh(forceAppsRefresh: false);
                        return;
                    }

                    SortAppsStably(apps);
                    _apps = apps;
                    if (appVolAtRead != _actions.Host.AppVolumeRevision)
                    {
                        foreach (var app in apps)
                            if (_actions.Host.HasPendingVolume(app) && _mutedByIdentity.TryGetValue(app.Identity, out bool prevMuted))
                                mutedMap[app.Identity] = prevMuted;
                    }
                    _mutedByIdentity = mutedMap;
                    if (appVolAtRead != _actions.Host.AppVolumeRevision)
                        foreach (var c in _sources)
                            if (c.Volume >= 0 && !c.App.IsExternalOffline && !c.Bus) levels[c.App.Identity] = c.Volume;
                    _visibleLevels = levels;
                    _visibleInputs = micRoutes;
                    bool renderDefaultChanged = !IdCmp.Equals(_windowsDefaultRenderId, defRenderId);
                    bool captureDefaultChanged = !IdCmp.Equals(_windowsDefaultCaptureId, defCaptureId);
                    _windowsDefaultRenderId = defRenderId;
                    _routingDefaultRenderId = routeDefault;
                    _windowsDefaultCaptureId = defCaptureId;

                    if (readMic)
                        _inputs = ins;
                    else
                        ReleaseMicResources();

                    // Merge device volumes while respecting active drags / pending endpoint writes
                    foreach (string key in _deviceVolumes.Keys)
                        if (!devVols.ContainsKey(key)) _deviceVolumes.Remove(key);
                    foreach (var pair in devVols)
                    {
                        bool draggingThis = _interaction == InteractionMode.DraggingDeviceVolume
                            && IsSameOrEquivalentDeviceNodeKey(_dragDeviceNodeKey, pair.Key);
                        bool defaultChanged = (renderDefaultChanged && IdCmp.Equals(pair.Key, "render:" + AudioService.SystemDefaultDeviceId))
                            || (captureDefaultChanged && IdCmp.Equals(pair.Key, "capture:" + AudioService.SystemDefaultInputDeviceId));
                        bool pendingWrite = IsEndpointWritePendingByNodeKey(pair.Key, epVolAtRead, defaultChanged);
                        if ((draggingThis || pendingWrite) && _deviceVolumes.TryGetValue(pair.Key, out var existing))
                            _deviceVolumes[pair.Key] = (existing.Volume, pendingWrite ? existing.Muted : pair.Value.Muted, pair.Value.Available);
                        else
                            _deviceVolumes[pair.Key] = pair.Value;
                    }

                    bool autoSelected = _autoSelectApp && gen == _stateGen && targetIdentity == null && _selectedIdentity == null && liveSelected != null;
                    if (autoSelected)
                    {
                        _autoSelectApp = false;
                        _selectedIdentity = liveSelected!.Identity;
                        _selectionAnchorIdentity = liveSelected.Identity;
                        _multiSelected.Clear();
                        _multiSelected.Add(liveSelected.Identity);
                        targetIdentity = liveSelected.Identity;
                    }

                    if (targetIdentity == _selectedIdentity)
                    {
                        _outputs = outs;
                        _outputChoicesIdentity = liveSelected != null ? targetIdentity : null;
                    }

                    if (targetIdentity != null && gen == _stateGen)
                    {
                        if (liveSelected != null)
                        {
                            if (_selectedApp is { IsExternal: true } old && old.ExternalSourceId != liveSelected.ExternalSourceId)
                            {
                                ClosePopups();
                                CancelCanvasInteraction(commitLayout: false);
                                _pendingOutputs = null;
                                _pendingPrimary = null;
                                _outputEditGen++;
                            }
                            _selectedApp = liveSelected;
                            if (_interaction != InteractionMode.DraggingAppVolume
                                && appVolAtRead == _actions.Host.AppVolumeRevision
                                && !_actions.Host.HasPendingVolume(liveSelected))
                            {
                                _selectedVolume = vol;
                                _selectedMuted = muted;
                            }
                            if (_pendingInput == null) _nativeInput = natIn;
                            if (_pendingOutputs == null)
                            {
                                _nativeOutput = natOut;
                                // Readback confirms membership. Keep the display order of surviving connections.
                                var previousOutputs = _selectedOutputs;
                                if (previousOutputs.Length != selOuts.Length || !previousOutputs.All(id => selOuts.Contains(id, IdCmp)))
                                {
                                    _selectedOutputs = [.. previousOutputs.Where(id => selOuts.Contains(id, IdCmp)),
                                        .. selOuts.Where(id => !previousOutputs.Contains(id, IdCmp))];
                                }
                                if (mirrorRevision == _mirrorGainRevision)
                                {
                                    _mirrorGains.Clear();
                                    foreach (var gain in mirrorGains) _mirrorGains.Add(gain.Key, gain.Value);
                                }
                            }
                        }
                        else if (_selectedApp != null)
                        {
                            ClearAppSelection();
                            if (_apps.Count > 0) SelectSingleApp(_apps.FirstOrDefault(a => a.AudioGroupId == null) ?? _apps[0]);
                            else _autoSelectApp = true;
                        }
                    }

                    RefreshGroupPeak();
#if SONICROUTE_PHONE
                    RefreshExternalPeakTarget();
#endif
                    RebuildFilteredApps();
                    if (_selectedApp == null || _outputChoicesIdentity == _selectedIdentity)
                        SyncCanvasNodesAndLayout(autoSelected);
                    SyncOutputPopupIfOpen();
                    _actions.Invalidate();
                    if (_refreshPending) TriggerRefresh(forceAppsRefresh: false);
                });
            }
            catch
            {
                _actions.Host.TryPost(() =>
                {
                    _refreshing = false;
                    if (_active && _refreshPending) TriggerRefresh(forceAppsRefresh: false);
                });
            }
        });
    }

    private string? TryReadDefaultId(Flow flow, Role role = Role.Console)
    {
        try { return ProductAudio.DefaultId(flow, role); }
        catch { return null; }
    }

    private void ReadEndpointVolumeInto(Dictionary<string, (int Volume, bool Muted, bool Available)> map, Flow flow, string endpointId)
    {
        string key = DeviceNodeKey(flow, endpointId);
        try
        {
            var st = _actions.Host.Audio.Volume(flow, endpointId, 0);
            map[key] = (st.Percent, st.Muted, true);
        }
        catch
        {
            map[key] = (0, false, false);
        }
    }

    private bool IsSameOrEquivalentDeviceNodeKey(string? leftKey, string rightKey)
    {
        if (string.IsNullOrEmpty(leftKey)) return false;
        if (IdCmp.Equals(leftKey, rightKey)) return true;
        bool capture = rightKey.StartsWith("capture:", StringComparison.OrdinalIgnoreCase);
        if (capture != leftKey.StartsWith("capture:", StringComparison.OrdinalIgnoreCase)) return false;
        int prefixLen = capture ? 8 : 7;
        string leftId = leftKey[prefixLen..];
        string rightId = rightKey[prefixLen..];
        string sysId = capture ? AudioService.SystemDefaultInputDeviceId : AudioService.SystemDefaultDeviceId;
        string? actualId = capture ? _windowsDefaultCaptureId : _windowsDefaultRenderId;
        return actualId != null && ((IdCmp.Equals(leftId, sysId) && IdCmp.Equals(rightId, actualId))
            || (IdCmp.Equals(leftId, actualId) && IdCmp.Equals(rightId, sysId)));
    }

    private bool IsEndpointWritePendingByNodeKey(string nodeKey, long epVolAtRead, bool defaultChanged = false)
    {
        if (!defaultChanged && epVolAtRead != _actions.Host.EndpointWriteRevision) return true;
        bool capture = nodeKey.StartsWith("capture:", StringComparison.OrdinalIgnoreCase);
        var flow = capture ? Flow.Capture : Flow.Render;
        string id = nodeKey[(capture ? 8 : 7)..];
        string sysId = capture ? AudioService.SystemDefaultInputDeviceId : AudioService.SystemDefaultDeviceId;
        string? actualId = capture ? _windowsDefaultCaptureId : _windowsDefaultRenderId;
        string? equivalent = IdCmp.Equals(id, sysId) ? actualId : IdCmp.Equals(id, actualId) ? sysId : null;
        return _actions.Host.EndpointVolumePending(flow, id) || _actions.Host.EndpointVolumePending(flow, equivalent);
    }

    private void HandleAppRowClick(AudioAppInfo app, bool ctrl, bool shift)
    {
        if (app.AudioGroupId != null || _selectedApp?.AudioGroupId != null) { SelectSingleApp(app); return; }
        if (shift && _selectionAnchorIdentity != null)
        {
            int a = _filteredApps.FindIndex(x => x.Identity == _selectionAnchorIdentity);
            int b = _filteredApps.FindIndex(x => x.Identity == app.Identity);
            if (a >= 0 && b >= 0)
            {
                if (!ctrl) _multiSelected.Clear();
                for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++)
                    _multiSelected.Add(_filteredApps[i].Identity);
                SetPrimarySelectedApp(app);
                return;
            }
        }

        if (ctrl)
        {
            if (!_multiSelected.Remove(app.Identity))
            {
                _multiSelected.Add(app.Identity);
                _selectionAnchorIdentity = app.Identity;
                SetPrimarySelectedApp(app);
            }
            else if (_selectedIdentity == app.Identity)
            {
                var nextId = _multiSelected.FirstOrDefault();
                var nextApp = nextId != null ? _apps.FirstOrDefault(x => x.Identity == nextId) : null;
                if (nextApp != null) SetPrimarySelectedApp(nextApp);
                else ClearAppSelection();
            }
            _actions.Invalidate();
            return;
        }

        SelectSingleApp(app);
    }

    private void SelectSingleApp(AudioAppInfo app)
    {
        _multiSelected.Clear();
        _multiSelected.Add(app.Identity);
        _selectionAnchorIdentity = app.Identity;
        SetPrimarySelectedApp(app);
    }

    private void SetPrimarySelectedApp(AudioAppInfo app)
    {
        if (_selectedIdentity == app.Identity) return;
        FlushCanvasLayoutSave();
        ClosePopups();
        CancelCanvasInteraction(commitLayout: false);
        _actions.CloseInlineEdit(commit: true);
        ResetSelectionRouting();
        _autoSelectApp = false;
        _selectedIdentity = app.Identity;
        _selectedApp = app;
        StopGroupPeak();
        RefreshGroupPeak();
#if SONICROUTE_PHONE
        RefreshExternalPeakTarget();
#endif
        _selectedVolume = -1;
        _selectedMuted = _mutedByIdentity.GetValueOrDefault(app.Identity);
        // Load the selected app's layout only when its route snapshot is ready.
        _actions.Invalidate();
        TriggerRefresh(forceAppsRefresh: false);
    }

    private void ClearAppSelection()
    {
        FlushCanvasLayoutSave();
        ClosePopups();
        CancelCanvasInteraction(commitLayout: false);
        ResetSelectionRouting();
        _autoSelectApp = false;
        _selectedIdentity = null;
        _selectedApp = null;
        StopGroupPeak();
#if SONICROUTE_PHONE
        SetExternalPeakTarget(null);
#endif
        _selectedVolume = -1;
        _selectedMuted = false;
        _actions.Invalidate();
    }

    private void ResetSelectionRouting()
    {
        _pendingGroupRename = null;
        _sources.Clear();
        _stateGen++;
        _outputEditGen++;
        _inputEditGen++;
        _pendingInput = null;
        _nativeInput = AudioService.SystemDefaultInputDeviceId;
        _pendingOutputs = null;
        _pendingPrimary = null;
        _nativeOutput = AudioService.SystemDefaultDeviceId;
        _selectedOutputs = [];
        _mirrorGains.Clear();
        _outputChoicesIdentity = null;
        foreach (var node in _deviceNodes.Values)
            RememberNodePosition(_activeCanvasAppKey, node);
        _activeCanvasAppKey = null;
        _lastLayoutSignature = null;
        _needsInitialFit = false;
        _deviceNodes.Clear();
        _orderedRenderNodes.Clear();
        _orderedCaptureNodes.Clear();
        _canvasCardOrder.Clear();
        _raisedCanvasCards.Clear();
        _wires.Clear();
        _wireCache.Clear();
    }

    private void ShowAppContextMenu(AudioAppInfo primary, UiRect anchor, bool fromAppList = false)
    {
        if (Groups.Find(primary.AudioGroupId) is { } group) { ShowGroupMenu(group, anchor); return; }
        var selectedApps = _apps.Where(a => a.AudioGroupId == null && _multiSelected.Contains(a.Identity)).ToList();
        if (selectedApps.Count == 0 || !selectedApps.Any(a => a.Identity == primary.Identity))
            selectedApps = new List<AudioAppInfo> { primary };
        var availableApps = selectedApps.Where(a => !a.IsExternalOffline).ToList();
        bool multi = selectedApps.Count > 1;
        bool primaryMuted = _mutedByIdentity.GetValueOrDefault(primary.Identity);
        bool hasProc = !string.IsNullOrWhiteSpace(primary.ProcessName);

        var items = new List<UiMenuItem>();
        if (!multi && hasProc)
        {
            items.Add(new UiMenuItem { Text = L10n.T("Apps.Rename"), Icon = UiIcon.Edit, Click = () => RenameCard(primary) });
            AddIconMenuItems(items, primary.ProcessName!);
        }

        if (availableApps.Count != 0)
        {
            if (items.Count > 0) items.Add(UiMenuItem.Separator());
            items.Add(new UiMenuItem
            {
                Text = L10n.T(primaryMuted ? "Auto.MuteOff" : "Auto.MuteOn"),
                Icon = primaryMuted ? UiIcon.Speaker : UiIcon.SpeakerMuted,
                Click = () => BatchToggleMute(availableApps, !primaryMuted),
            });
        }

        if (fromAppList && multi) AddBatchSettingsItems(selectedApps, items);

        if (availableApps.Count != 0)
        {
            items.Add(UiMenuItem.Separator());
            AddGroupOutputMenu(items, availableApps);
            items.Add(new UiMenuItem
            {
                Text = L10n.T("Dev.SystemDefault"),
                Icon = UiIcon.Reset,
                Click = () => BatchResetRoutes(availableApps),
            });
        }

#if SONICROUTE_PHONE
        if (!multi && primary.IsExternal && !PluginHost.IsSource(primary))
        {
            items.Add(UiMenuItem.Separator());
            items.Add(new UiMenuItem
            {
                Text = L10n.T(ExternalAudioBridge.IsSystemStream(primary.ExternalSourceId) ? "Phone.StopPcAudioOnPhone" : "Phone.StopReceivingApp"),
                Icon = UiIcon.Exit,
                Click = () => _ = StopExternalAppAsync(primary),
            });
        }
#endif

        UiMenuItem.AddPlugin(items,"canvas.context_menu",primary.Identity);
        _actions.ShowMenu(anchor, items);
    }

    private void AddBatchSettingsItems(List<AudioAppInfo> selectedApps, List<UiMenuItem> items)
    {
        var withProcess = selectedApps.Where(app => !string.IsNullOrWhiteSpace(app.ProcessName)).ToList();
        if (withProcess.Count == 0) return;

        var disabled = _actions.Config.DisabledAutoSwitchApps;
        bool allDisabled = withProcess.All(app => disabled.Contains(app.ProcessName!, IdCmp));
        items.Add(new UiMenuItem
        {
            Text = L10n.T("Apps.DisableAuto"),
            Checked = allDisabled,
            Click = () => SetBatchMembership(withProcess, disabled, !allDisabled),
        });

        var hidden = _actions.Config.HiddenPanelApps;
        bool allShown = withProcess.All(app => !hidden.Contains(app.ProcessName!, IdCmp));
        items.Add(new UiMenuItem
        {
            Text = L10n.T("Apps.ShowInPanel"),
            Checked = allShown,
            Click = () => SetBatchMembership(withProcess, hidden, allShown),
        });
    }

    private void AddIconMenuItems(List<UiMenuItem> items, string key, string? legacyKey = null)
    {
        items.Add(new() { Text = L10n.T("AppIcons.Import"), Icon = UiIcon.Apps, Click = () => ImportCustomIcon(key) });
        items.Add(new() { Text = L10n.T("AppIcons.Reset"), Icon = UiIcon.Reset,
            Enabled = AppIconFiles.GetFileName(_actions.Config, key, legacyKey) != null, Click = () => ResetCustomIcon(key, legacyKey: legacyKey) });
    }

    private void ShowAppIconContextMenu(AudioAppInfo app, UiRect anchor)
    {
        if (Groups.Find(app.AudioGroupId) is { } group) { ShowGroupMenu(group, anchor); return; }
        string? iconKey = app.IconKey ?? app.ProcessName;
        if (string.IsNullOrWhiteSpace(iconKey)) return;
        var items = new List<UiMenuItem>();
        AddIconMenuItems(items, iconKey, app.ProcessName);
        AddGroupOutputMenu(items, [app]);
        _actions.ShowMenu(anchor, items);
    }

#if SONICROUTE_PHONE
    private async Task StopExternalAppAsync(AudioAppInfo app)
    {
        try
        {
            if (_actions.Host.Audio.ExternalAudio is { } bridge)
                await bridge.StopExternalSourceAsync(app).ConfigureAwait(false);
            _actions.Host.TryPost(() =>
            {
                if (_active) TriggerRefresh(forceAppsRefresh: true);
            });
        }
        catch (Exception ex)
        {
            _actions.Host.TryPost(() => _actions.ShowNotice(ex.Message));
        }
    }
#endif

    private void UnhideAllPanelApps()
    {
        if (_actions.Config.HiddenPanelApps.Count == 0) return;
        _actions.Config.HiddenPanelApps.Clear();
        _actions.CommitSettings(notify: true);
    }

    private void BatchToggleMute(List<AudioAppInfo> targets, bool targetMute)
    {
        foreach (var app in targets)
        {
            _mutedByIdentity[app.Identity] = targetMute;
            if (_selectedIdentity == app.Identity) _selectedMuted = targetMute;
            if (_sources.Find(c => c.App.Identity == app.Identity) is { } card) card.Muted = targetMute;
        }
        _actions.Invalidate();
        _actions.Host.SubmitPanelAudio(() =>
        {
            int failed = 0;
            foreach (var app in targets)
            {
                try
                {
                    var actual = _actions.Host.Audio.Volume(app, mute: targetMute);
                    if (actual.Count == 0 || actual.Muted != targetMute) failed++;
                }
                catch (Exception ex)
                {
                    ExceptionDiagnostics.Record("Native.Apps.BatchMute", ex);
                    failed++;
                }
            }
            if (failed > 0) CompleteAudioBatch(targets.Count, failed);
        });
    }

    private void SetBatchMembership(List<AudioAppInfo> targets, List<string> configList, bool include)
    {
        foreach (var app in targets)
        {
            string pn = app.ProcessName!;
            if (!include) configList.RemoveAll(x => IdCmp.Equals(x, pn));
            else if (!configList.Contains(pn, IdCmp)) configList.Add(pn);
        }
        _actions.CommitSettings(notify: true);
    }

    private async void BatchResetRoutes(List<AudioAppInfo> targets)
    {
        bool resetMic = _actions.Config.ExperimentalMic;
        async Task<bool> ResetAsync(AudioAppInfo app)
        {
            try
            {
                Task<ControlReply> output;
                if (app.IsExternal)
                    output = QueueExternalOutputs(app, [AudioService.SystemDefaultDeviceId]);
                else
                    output = _actions.Host.CurrentApp.SetOutputsAsync((int)app.ProcessId, AudioService.SystemDefaultDeviceId, [], FeedbackKind.AppsWarning);
                var input = !app.IsExternal && resetMic ? QueueInputRoute((int)app.ProcessId, null) : Task.FromResult<string?>(null);
                var reply = await output.ConfigureAwait(false);
                if (RouteFeedback.Notice(reply.Text) is { } notice)
                    _actions.Host.TryPost(() => { if (_active) _actions.ShowNotice(notice); });
                return await input.ConfigureAwait(false) == null && !reply.Text.StartsWith("error", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                ExceptionDiagnostics.Record("Native.Apps.BatchReset", ex);
                return false;
            }
        }

        var results = await Task.WhenAll(targets.Select(ResetAsync)).ConfigureAwait(false);
        CompleteAudioBatch(results.Length, results.Count(ok => !ok));
    }

    private void CompleteAudioBatch(int count, int failed)
    {
        _actions.Host.TryPost(() =>
        {
            if (_active && failed > 0) _actions.ShowNotice(string.Format(L10n.T("Auto.RunPartial"), count - failed, failed));
            _actions.Host.NotifyAudioVisualChanged();
        });
    }

    private void BeginInlineRename()
    {
        if (_selectedApp?.AudioGroupId is { } group) { EditGroupName(group); return; }
        string? key = _selectedApp?.PersistenceKey;
        if (_selectedApp == null || string.IsNullOrWhiteSpace(key)) return;
        var screenRect = WorldToScreen(_mainPorts.Rename);
        if (screenRect.IsEmpty) return;
        _aliasEditor.Open("apps.rename", screenRect, key, device: false, displayName: GetAppDisplayLabel(_selectedApp), legacyKey: _selectedApp.ProcessName);
    }

    private void BeginDeviceInlineRename(CanvasDeviceNode node)
    {
        var screenRect = WorldToScreen(new UiRect(node.X + 46f, node.Y + 8f, node.Width - 78f, 24f));
        if (screenRect.IsEmpty) return;
        _aliasEditor.Open("canvas.dev.rename:" + node.NodeKey, screenRect, node.DeviceId, device: true, displayName: node.PrimaryName);
    }

    private void ImportCustomIcon(string key)
    {
        string? path = NativeDialogs.Open(_actions.OwnerWindow.Handle, "PNG / JPEG / ICO / EXE|*.png;*.jpg;*.jpeg;*.ico;*.exe");
        if (!string.IsNullOrWhiteSpace(path))
            ImportCustomIconFromPath(key, path);
    }

    private void ImportCustomIconFromPath(string key, string path)
    {
        if (AudioGroup.IsTarget(key) && Groups.Target(key) == null) return;
        if (_actions.Config.AppIcons.Count >= AppIconFiles.MaxIcons && !_actions.Config.AppIcons.ContainsKey(key))
        {
            _actions.ShowNotice(L10n.T("AppIcons.Limit"));
            return;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > 32 * 1024 * 1024)
            {
                _actions.ShowNotice(L10n.T("AppIcons.Invalid"));
                return;
            }

            byte[] bgra;
            int w, h;
            if (IdCmp.Equals(Path.GetExtension(path), ".exe"))
            {
                if (!TryExtractExeIconBgra(path, out bgra, out w, out h))
                {
                    _actions.ShowNotice(L10n.T("AppIcons.Invalid"));
                    return;
                }
            }
            else
            {
                if (info.Length > 8 * 1024 * 1024)
                {
                    _actions.ShowNotice(L10n.T("AppIcons.Invalid"));
                    return;
                }
                byte[] raw = File.ReadAllBytes(path);
                if (!SonicRoute.Native.Graphics.WicIconLoader.TryDecodePngToBgra32(raw, AppIconFiles.IconSize, AppIconFiles.IconSize, out bgra, out w, out h)
                    || w != AppIconFiles.IconSize || h != AppIconFiles.IconSize)
                {
                    _actions.ShowNotice(L10n.T("AppIcons.Invalid"));
                    return;
                }
            }

            byte[] png64 = EncodePng64(bgra, w, h);
            string? previous = AppIconFiles.GetFileName(_actions.Config, key);
            string savedName = AppIconFiles.SavePngIfChanged(png64, out bool changed);
            if (!ConfigService.TrySetAppIcon(key, savedName))
            {
                _actions.ShowNotice(L10n.T("AppIcons.SaveFailed"));
                return;
            }
            if (!string.IsNullOrEmpty(previous)) NativeAppIconService.InvalidateCustomIcon(previous);
            if (changed) NativeAppIconService.InvalidateCustomIcon(savedName);
            AppIconFiles.CleanupUnused(_actions.Config);
            _actions.Host.ViewSettingsChanged();
            _actions.ShowNotice(L10n.T("AppIcons.Imported"));
        }
        catch
        {
            _actions.ShowNotice(L10n.T("AppIcons.Invalid"));
        }
    }

    private bool ResetCustomIcon(string key, bool notify = true, string? legacyKey = null)
    {
        string? previous = AppIconFiles.GetFileName(_actions.Config, key);
        string? targetKey = previous != null ? key : (!string.IsNullOrWhiteSpace(legacyKey) && AppIconFiles.GetFileName(_actions.Config, legacyKey!) != null ? legacyKey : null);
        previous ??= targetKey != null ? AppIconFiles.GetFileName(_actions.Config, targetKey) : null;
        if (previous == null || targetKey == null) return true;
        if (!ConfigService.TrySetAppIcon(targetKey, null))
        {
            _actions.ShowNotice(L10n.T("AppIcons.SaveFailed"));
            return false;
        }
        NativeAppIconService.InvalidateCustomIcon(previous);
        AppIconFiles.CleanupUnused(_actions.Config);
        _actions.Host.ViewSettingsChanged();
        if (notify) _actions.ShowNotice(L10n.T("AppIcons.ResetDone"));
        return true;
    }

    // --- Routing Submission (reuses existing optimistic UI + serialized write + rollback) ---

    private void SubmitOutputsChange(AudioAppInfo app, string[] nextOutputs, string preferred, bool singleNativeSwitch,
        bool primaryOnly = false)
    {
        if (app.Identity != _selectedIdentity || app.Identity != _outputChoicesIdentity || app.IsExternalOffline) return;

        var normalized = nextOutputs.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(IdCmp).ToArray();
        if (normalized.Length == 0) normalized = [AudioService.SystemDefaultDeviceId];

#if SONICROUTE_PHONE
        if (app.IsExternal && !PluginHost.IsSource(app) && ExternalAudioBridge.DefaultPrimaryConflict(app.ExternalSourceId, preferred, normalized))
        {
            _actions.ShowNotice(L10n.T("Group.DefaultPrimaryOnly"));
            return;
        }
        if (app.IsExternal && _actions.Host.Audio.ExternalAudio?.FindSession(app.ExternalSourceId) is AndroidAudioSession android && android.State.Device is { } sourceDevice)
        {
            bool OwnForcedOutput(string id) => AndroidOutputIdentity.TryParseDeviceId(id, out var key, out _)
                && string.Equals(key, AndroidDeviceIdentity.Key(sourceDevice), StringComparison.OrdinalIgnoreCase);
            if (normalized.Contains(AndroidAudioSession.SourcePhoneOutputId, IdCmp) &&
                (normalized.Any(OwnForcedOutput) || primaryOnly && normalized.Length > 1 &&
                    IdCmp.Equals(preferred, AndroidAudioSession.SourcePhoneOutputId)))
            {
                _actions.ShowNotice(L10n.T("Group.OriginalPrimary"));
                return;
            }
        }
#endif

        if (!app.IsExternal && AudioGroups.PhonePrimaryConflict(preferred, normalized))
        {
            _actions.ShowNotice(L10n.T("Group.PhonePrimaryConflict"));
            return;
        }
        string effectivePrimary = PlaybackSelection.SelectPrimary(
            normalized,
            preferred,
            preferPhysical: !app.IsExternal,
            lowPriorityId: PlaybackSelection.LowPriorityOutputId(_actions.Host.Audio, app));

        _pendingOutputs = normalized;
        _pendingPrimary = effectivePrimary;
        _stateGen++;
        int editGen = ++_outputEditGen;
        ReconcileCanvasIfAppHeightChanged();
        SyncOutputPopupIfOpen();
        _actions.Invalidate();

        Task<ControlReply> write;
        if (app.AudioGroupId is { } groupId)
            write = Groups.Select(groupId, effectivePrimary, primaryOnly ? null : normalized);
        else
        if (app.IsExternal)
            write = QueueExternalOutputs(app, normalized, effectivePrimary);
        else
        {
            int pid = (int)app.ProcessId;
            write = singleNativeSwitch && normalized.Length == 1
                ? _actions.Host.CurrentApp.SelectOutputAsync(pid, normalized[0], FeedbackKind.AppsWarning)
                : _actions.Host.CurrentApp.SetOutputsAsync(pid, effectivePrimary, normalized, FeedbackKind.AppsWarning);
        }
        _ = FinishOutputAsync(write, app.Identity, editGen);
    }

    private void ConnectOutputDevice(AudioAppInfo app, string deviceId)
    {
        bool isMultiExternal = PlaybackSelection.IsMultiOutputExternal(_actions.Host.Audio, app);
        if (app.IsExternal && !isMultiExternal)
        {
            SubmitOutputsChange(app, [deviceId], deviceId, singleNativeSwitch: true);
            return;
        }
        var current = DisplayedOutputs;
        if (current.Contains(deviceId, IdCmp)) return;
        string currentPrimary = GetDisplayedPrimaryOutput();
        SubmitOutputsChange(app, [.. current, deviceId], currentPrimary, singleNativeSwitch: false);
    }

    private void DisconnectOutputDevice(AudioAppInfo app, string deviceId)
    {
        var current = DisplayedOutputs;
        if (!current.Contains(deviceId, IdCmp)) return;
        if (AudioGroup.IsTarget(deviceId))
        {
            SwitchNativeOutputDevice(app, AudioService.SystemDefaultDeviceId);
            return;
        }
        var remaining = current.Where(id => !IdCmp.Equals(id, deviceId)).ToArray();
        if (remaining.Length == 0)
        {
            if (AudioService.IsSystemDefault(deviceId)) return;
            SubmitOutputsChange(app, [AudioService.SystemDefaultDeviceId], AudioService.SystemDefaultDeviceId, singleNativeSwitch: true);
            return;
        }
        string currentPrimary = GetDisplayedPrimaryOutput();
        string preferred = IdCmp.Equals(currentPrimary, deviceId)
            ? PlaybackSelection.SelectPrimary(remaining, null, preferPhysical: !app.IsExternal,
                lowPriorityId: PlaybackSelection.LowPriorityOutputId(_actions.Host.Audio, app))
            : currentPrimary;
        SubmitOutputsChange(app, remaining, preferred, singleNativeSwitch: false);
    }

    private void SwitchNativeOutputDevice(AudioAppInfo app, string newNativeId)
    {
        string? oldNative = GetDisplayedPrimaryOutput();
        if (IdCmp.Equals(oldNative, newNativeId)) return;
        var next = PlaybackSelection.ReplacePrimary(DisplayedOutputs, oldNative, newNativeId);
        SubmitOutputsChange(app, next, newNativeId, singleNativeSwitch: next.Length == 1, primaryOnly: true);
    }

    private void RetargetForwardOutput(AudioAppInfo app, string oldForwardId, string newTargetId)
    {
        if (IdCmp.Equals(oldForwardId, newTargetId)) return;
        string? nativeId = GetDisplayedNativeOutputId(app);
        if (nativeId != null && IdCmp.Equals(nativeId, newTargetId))
        {
            // Dropping forward onto existing native simply disconnects the old forward.
            DisconnectOutputDevice(app, oldForwardId);
            return;
        }
        var next = DisplayedOutputs.Where(id => !IdCmp.Equals(id, oldForwardId)).Append(newTargetId).ToArray();
        string preferred = nativeId ?? GetDisplayedPrimaryOutput();
        SubmitOutputsChange(app, next, preferred, singleNativeSwitch: false);
    }

    private Task<ControlReply> QueueExternalOutputs(AudioAppInfo app, string[] outputs, string? preferred = null)
    {
        var previous = _externalOutputs;
        var write = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            try { return await _actions.Host.Audio.SetExternalOutputsAsync(app, outputs, preferred).ConfigureAwait(false); }
            catch (Exception ex) { return new ControlReply("error: " + ex.Message); }
        });
        _externalOutputs = write;
        return write;
    }

    private const string OutputReadbackMismatch = "error: output_readback_mismatch";

    private async Task FinishOutputAsync(Task<ControlReply> write, string identity, int generation)
    {
        string? error = null, notice = null;
        try
        {
            var reply = await write.ConfigureAwait(false);
            notice = RouteFeedback.Notice(reply.Text);
            if (reply.Text.StartsWith("error", StringComparison.OrdinalIgnoreCase)) error = reply.Text;
        }
        catch (Exception ex) { error = ex.Message; }
        bool readbackMismatch = error?.StartsWith(OutputReadbackMismatch, StringComparison.OrdinalIgnoreCase) == true;
        if (readbackMismatch) ExceptionDiagnostics.Record("Native.Apps.OutputReadback", new InvalidOperationException(error));
        _actions.Host.TryPost(() =>
        {
            if (generation != _outputEditGen || identity != _selectedIdentity) return;
            if (error == null && _pendingOutputs != null)
            {
                _selectedOutputs = _pendingOutputs;
                _nativeOutput = _pendingPrimary ?? AudioService.SystemDefaultDeviceId;
            }
            _pendingOutputs = null;
            _pendingPrimary = null;
            _stateGen++;
            if (!_active) return;
            if (notice != null) _actions.ShowNotice(notice);
            else if (error != null) _actions.ShowNotice(readbackMismatch ? FormatOutputReadbackMismatch(error) : error);
            ReconcileCanvasIfAppHeightChanged();
            SyncOutputPopupIfOpen();
            _actions.Invalidate();
            TriggerRefresh(forceAppsRefresh: false);
        });
    }

    private string FormatOutputReadbackMismatch(string error)
    {
        const string actualPrefix = OutputReadbackMismatch + ", actual=";
        if (error.StartsWith(actualPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string actual = error[actualPrefix.Length..];
            if (!string.IsNullOrWhiteSpace(actual))
            {
                string label = AudioService.IsSystemDefault(actual)
                    ? L10n.T("Dev.SystemDefaultOut") : DeviceLabel(actual, Flow.Render);
                if (!IdCmp.Equals(actual, label))
                    return string.Format(L10n.T("Ov.OutputReadbackMismatchActual"), label);
            }
        }
        return L10n.T("Ov.OutputReadbackMismatch");
    }

    private string GetDisplayedPrimaryOutput() => _pendingPrimary ?? _nativeOutput;

    private string? GetDisplayedNativeOutputId(AudioAppInfo app)
    {
        string primary = GetDisplayedPrimaryOutput();
        if (!DisplayedOutputs.Contains(primary, IdCmp)) return null;
        if (!app.IsExternal && PcRoutingApi.IsPhoneOutputDevice(primary)) return null;
        return primary;
    }

    private void SelectInputRoute(string deviceId)
    {
        if (_selectedApp?.AudioGroupId is { } groupId)
        {
            ObservePrimary(Groups.SelectGroupInput(groupId, deviceId));
            return;
        }
        if (!ShowMic || _selectedApp == null || _selectedApp.IsExternal
            || _outputChoicesIdentity != _selectedIdentity || IdCmp.Equals(deviceId, DisplayedInput)) return;
        int pid = (int)_selectedApp.ProcessId;
        string identity = _selectedApp.Identity;
        int generation = ++_inputEditGen;
        _stateGen++;
        _pendingInput = deviceId;
        _actions.Invalidate();

        _ = FinishInputAsync(QueueInputRoute(pid, AudioService.IsSystemDefault(deviceId) ? null : deviceId), identity, generation);
    }

    private Task<string?> QueueInputRoute(int pid, string? deviceId)
    {
        Task previous = _inputWrites;
        var write = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            try { return _actions.Host.Audio.SetRoute(pid, Flow.Capture, deviceId) ? (string?)null : L10n.T("Ov.CurrentUnavailable"); }
            catch (Exception ex) { return ex.Message; }
        });
        _inputWrites = write;
        return write;
    }

    private async Task FinishInputAsync(Task<string?> write, string identity, int generation)
    {
        string? error = await write.ConfigureAwait(false);
        _actions.Host.TryPost(() =>
        {
            if (generation != _inputEditGen || _selectedIdentity != identity) return;
            if (error == null && _pendingInput != null) _nativeInput = _pendingInput;
            _pendingInput = null;
            _stateGen++;
            if (!_active) return;
            if (error != null) _actions.ShowNotice(error);
            _actions.Invalidate();
            TriggerRefresh(forceAppsRefresh: false);
        });
    }

    private void ToggleSelectedAppMute()
    {
        if (_selectedApp is not { IsExternalOffline: false } app || _selectedVolume < 0) return;
        _selectedMuted = !_selectedMuted;
        _mutedByIdentity[app.Identity] = _selectedMuted;
        _actions.Invalidate();
        _actions.Host.ToggleAppMute(app, FeedbackKind.AppsWarning);
    }

    private void ApplyAppSliderVolume(int percent)
    {
        if (_selectedApp is not { IsExternalOffline: false } || _selectedVolume < 0) return;
        _selectedVolume = percent;
        _actions.Host.QueueAppVolume(_selectedApp, percent, FeedbackKind.AppsWarning);
        _actions.Invalidate();
    }

    private MirrorGainState GetForwardGain(string targetDeviceId) =>
        _mirrorGains.GetValueOrDefault(targetDeviceId, MirrorGainState.Default);

    private void ChangeForwardGain(string targetDeviceId, int? percent = null, bool toggleMute = false,
        int? maximumVolumePercent = null, bool persist = true)
    {
        if (_selectedApp is not { IsExternalOffline: false } app || _outputChoicesIdentity != app.Identity
            || !DisplayedOutputs.Contains(targetDeviceId, IdCmp)
            || IdCmp.Equals(GetDisplayedNativeOutputId(app), targetDeviceId)) return;
        _mirrorGainRevision++;
        if (maximumVolumePercent == null)
        {
            var pending = GetForwardGain(targetDeviceId).WithChange(percent, null, toggleMute, null);
            _mirrorGains[targetDeviceId] = pending;
            if (percent.HasValue)
                _actions.Host.QueueForwardVolume(app, targetDeviceId, pending.VolumePercent, persist: persist, FeedbackKind.AppsWarning);
            else if (toggleMute)
                _actions.Host.ToggleForwardMute(app, targetDeviceId, FeedbackKind.AppsWarning);
            _actions.Invalidate();
            return;
        }
        try
        {
            _mirrorGains[targetDeviceId] = _actions.Host.Audio.SetMirrorGain(app, targetDeviceId,
                volumePercent: percent, toggleMute: toggleMute, maximumVolumePercent: maximumVolumePercent, persist: persist);
        }
        catch (Exception error)
        {
            ExceptionDiagnostics.Record("Native.Apps.MirrorGain", error);
            _actions.ShowNotice(error.Message);
            TriggerRefresh(false);
        }
        _actions.Invalidate();
    }

    private void ApplyDeviceSliderVolume(CanvasDeviceNode node, int percent)
    {
        if (node.IsPhoneOutput || !node.IsAvailable) return;
        SetLocalDeviceVolumeAndMirrorDefault(node, percent, muted: null);
        string? actualDefault = node.Flow == Flow.Capture ? _windowsDefaultCaptureId : _windowsDefaultRenderId;
        _actions.Host.QueueEndpointVolume(node.Flow, node.DeviceId, percent, actualDefault);
        _actions.Invalidate();
    }

    private void ToggleDeviceMute(CanvasDeviceNode node)
    {
        if (node.IsPhoneOutput || !node.IsAvailable) return;
        SetLocalDeviceVolumeAndMirrorDefault(node, volume: null, muted: !node.Muted);
        _actions.Invalidate();
        string? actualDefault = node.Flow == Flow.Capture ? _windowsDefaultCaptureId : _windowsDefaultRenderId;
        _actions.Host.ToggleEndpointMute(node.Flow, node.DeviceId, actualDefault, failureFeedback: FeedbackKind.AppsWarning);
    }

    private void SetLocalDeviceVolumeAndMirrorDefault(CanvasDeviceNode node, int? volume, bool? muted)
    {
        void Apply(CanvasDeviceNode target)
        {
            if (volume.HasValue) target.Volume = Math.Clamp(volume.Value, 0, 100);
            if (muted.HasValue) target.Muted = muted.Value;
            _deviceVolumes[target.NodeKey] = (target.Volume, target.Muted, target.IsAvailable);
        }
        Apply(node);
        // Keep SystemDefault node and the actual Windows default physical device node synchronized!
        string sysId = node.Flow == Flow.Render ? AudioService.SystemDefaultDeviceId : AudioService.SystemDefaultInputDeviceId;
        string? actualDefId = node.Flow == Flow.Render ? _windowsDefaultRenderId : _windowsDefaultCaptureId;
        if (node.IsSystemDefault && actualDefId != null)
        {
            string physKey = DeviceNodeKey(node.Flow, actualDefId);
            if (_deviceNodes.TryGetValue(physKey, out var phys)) Apply(phys);
            else if (_deviceVolumes.TryGetValue(physKey, out var cached))
                _deviceVolumes[physKey] = (volume.HasValue ? Math.Clamp(volume.Value, 0, 100) : cached.Volume, muted ?? cached.Muted, cached.Available);
        }
        else if (node.IsActualWindowsDefault)
        {
            string sysKey = DeviceNodeKey(node.Flow, sysId);
            if (_deviceNodes.TryGetValue(sysKey, out var sysNode)) Apply(sysNode);
            else if (_deviceVolumes.TryGetValue(sysKey, out var cached))
                _deviceVolumes[sysKey] = (volume.HasValue ? Math.Clamp(volume.Value, 0, 100) : cached.Volume, muted ?? cached.Muted, cached.Available);
        }
    }

    internal void ConfirmVolume(VolumeUpdate update)
    {
        if (!_active) return;
        var (kind, flow, identity, output, state) = update;
        if (kind == VolumeTargetKind.Endpoint)
        {
            if (string.IsNullOrEmpty(output)) return;
            ApplyEndpointVolumeUpdate(flow, output, state.Percent, state.Muted);
            _actions.Invalidate();
            return;
        }
        if (flow == Flow.Capture || identity == null) return;
        if (kind == VolumeTargetKind.App)
        {
            _mutedByIdentity[identity] = state.Muted;
            bool draggingThis = _interaction == InteractionMode.DraggingAppVolume &&
                (_dragSource?.App.Identity ?? _selectedIdentity) == identity;
            var card = _sources.Find(c => c.App.Identity == identity && !c.App.IsExternalOffline);
            if (card != null)
            {
                if (!draggingThis) { card.Volume = state.Percent; _visibleLevels[identity] = state.Percent; }
                card.Muted = state.Muted;
            }
            if (_selectedIdentity == identity)
            {
                if (!draggingThis) _selectedVolume = state.Percent;
                _selectedMuted = state.Muted;
            }
            else if (card == null) return;
            _actions.Invalidate();
            return;
        }
        if (output == null) return;
        bool draggingForward = _interaction == InteractionMode.DraggingForwardVolume && IdCmp.Equals(output, _dragForwardDeviceId)
            && (_dragSource?.App.Identity ?? _selectedIdentity) == identity;
        var fwdCard = _sources.Find(c => c.App.Identity == identity);
        if (fwdCard == null && _selectedIdentity != identity) return;
        int pct = draggingForward ? (fwdCard?.Gain(output) ?? GetForwardGain(output)).VolumePercent : state.Percent;
        var gain = new MirrorGainState(pct, state.Muted, state.Maximum);
        bool updated = false;
        if (fwdCard != null && fwdCard.Gains.ContainsKey(output)) { fwdCard.Gains[output] = gain; updated = true; }
        if (_selectedIdentity == identity && _mirrorGains.ContainsKey(output)) { _mirrorGains[output] = gain; updated = true; }
        if (!updated) return;
        ++_mirrorGainRevision;
        _actions.Invalidate();
    }

    private void ApplyEndpointVolumeUpdate(Flow flow, string endpointId, int percent, bool muted)
    {
        string sysId = flow == Flow.Capture ? AudioService.SystemDefaultInputDeviceId : AudioService.SystemDefaultDeviceId;
        string? actualDefId = flow == Flow.Capture ? _windowsDefaultCaptureId : _windowsDefaultRenderId;
        bool isSys = AudioService.IsSystemDefault(endpointId);
        string primaryKey = DeviceNodeKey(flow, endpointId);
        string? mirrorKey = isSys && actualDefId != null ? DeviceNodeKey(flow, actualDefId)
            : !isSys && actualDefId != null && IdCmp.Equals(endpointId, actualDefId) ? DeviceNodeKey(flow, sysId)
            : null;
        bool dragging = _interaction == InteractionMode.DraggingDeviceVolume &&
            (IdCmp.Equals(_dragDeviceNodeKey, primaryKey) || (mirrorKey != null && IdCmp.Equals(_dragDeviceNodeKey, mirrorKey)));
        int clamped = Math.Clamp(percent, 0, 100);

        void UpdateKey(string key)
        {
            if (_deviceNodes.TryGetValue(key, out var node))
            {
                if (!dragging) node.Volume = clamped;
                node.Muted = muted;
                _deviceVolumes[key] = (node.Volume, node.Muted, node.IsAvailable);
            }
            else if (_deviceVolumes.TryGetValue(key, out var cached))
            {
                _deviceVolumes[key] = (dragging ? cached.Volume : clamped, muted, cached.Available);
            }
            else
            {
                _deviceVolumes[key] = (clamped, muted, true);
            }
        }

        UpdateKey(primaryKey);
        if (mirrorKey != null && !IdCmp.Equals(mirrorKey, primaryKey)) UpdateKey(mirrorKey);
    }

    private void ToggleDisableAutoSwitch(AudioAppInfo? target = null)
    {
        if (string.IsNullOrWhiteSpace((target ?? _selectedApp)?.ProcessName)) return;
        string proc = (target ?? _selectedApp)!.ProcessName!;
        var list = _actions.Config.DisabledAutoSwitchApps;
        if (list.RemoveAll(x => IdCmp.Equals(x, proc)) == 0) list.Add(proc);
        _actions.CommitSettings(notify: true);
    }

    private void ToggleShowInQuickPanel(AudioAppInfo? target = null)
    {
        if (string.IsNullOrWhiteSpace((target ?? _selectedApp)?.ProcessName)) return;
        string proc = (target ?? _selectedApp)!.ProcessName!;
        var list = _actions.Config.HiddenPanelApps;
        if (list.RemoveAll(x => IdCmp.Equals(x, proc)) == 0) list.Add(proc);
        _actions.CommitSettings(notify: true);
    }

    private string GetAppDisplayLabel(AudioAppInfo app) => AppDisplayName.Get(app, _actions.Config);

    private static string GetStableAppKey(AudioAppInfo app)
    {
        if (app.AudioGroupId != null) return app.Identity;
        if (!string.IsNullOrWhiteSpace(app.ExternalPreferenceKey)) return app.ExternalPreferenceKey!;
        if (!string.IsNullOrWhiteSpace(app.ProcessName)) return "proc:" + app.ProcessName!.Trim();
        return "label:" + app.Label;
    }

    private static string DeviceNodeKey(Flow flow, string id) =>
        (flow == Flow.Capture ? "capture:" : "render:") + id;

    private string DeviceLabel(string? id, Flow flow, string? fallback = null)
    {
        if (Groups.Target(id) is { } group) return group.Name;
        if (id != null && (flow == Flow.Render || !AudioService.IsSystemDefault(id))
            && _actions.Config.DeviceNames.TryGetValue(id, out string? custom) && !string.IsNullOrWhiteSpace(custom))
            return custom;
        if (string.IsNullOrWhiteSpace(id) || AudioService.IsSystemDefault(id))
            return L10n.T(flow == Flow.Render ? "Dev.SystemDefaultOut" : "Dev.SystemDefaultIn");

        var list = flow == Flow.Render ? _outputs : _inputs;
        return fallback ?? list.FirstOrDefault(e => IdCmp.Equals(e.Id, id))?.Name ?? id;
    }

    private static bool TryExtractExeIconBgra(string path, out byte[] pixels, out int width, out int height)
    {
        if (!NativeAppIconService.TryExtractFileIcon(path, out var bitmap, premultiply: false))
        {
            pixels = [];
            width = height = 0;
            return false;
        }

        width = height = AppIconFiles.IconSize;
        pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int sourceY = y * bitmap.Height / height;
            for (int x = 0; x < width; x++)
            {
                int sourceX = x * bitmap.Width / width;
                bitmap.BgraPixels.AsSpan((sourceY * bitmap.Width + sourceX) * 4, 4)
                    .CopyTo(pixels.AsSpan((y * width + x) * 4, 4));
            }
        }
        return true;
    }

    internal static byte[] EncodePng64(byte[] bgra, int w, int h)
    {
        int stride = w * 4;
        byte[] raw = new byte[(stride + 1) * h];
        for (int row = 0; row < h; row++)
        {
            int dst = row * (stride + 1);
            int src = row * stride;
            raw[dst] = 0;
            for (int col = 0; col < w; col++)
            {
                int s = src + col * 4;
                int d = dst + 1 + col * 4;
                raw[d + 0] = bgra[s + 2];
                raw[d + 1] = bgra[s + 1];
                raw[d + 2] = bgra[s + 0];
                raw[d + 3] = bgra[s + 3];
            }
        }

        byte[] idatPayload;
        using (var zms = new MemoryStream())
        {
            using (var zs = new ZLibStream(zms, CompressionLevel.Optimal, leaveOpen: true))
                zs.Write(raw, 0, raw.Length);
            idatPayload = zms.ToArray();
        }

        using var ms = new MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

        var ihdr = new byte[13];
        WriteBigEndianUInt32(ihdr, 0, (uint)w);
        WriteBigEndianUInt32(ihdr, 4, (uint)h);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(ms, "IHDR", ihdr);
        WriteChunk(ms, "IDAT", idatPayload);
        WriteChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        WriteBigEndianUInt32(lenBuf, 0, (uint)data.Length);
        s.Write(lenBuf);

        byte[] typeAndData = new byte[4 + data.Length];
        for (int i = 0; i < 4; i++) typeAndData[i] = (byte)type[i];
        data.CopyTo(typeAndData, 4);
        s.Write(typeAndData);

        uint crc = Crc32(typeAndData);
        Span<byte> crcBuf = stackalloc byte[4];
        WriteBigEndianUInt32(crcBuf, 0, crc);
        s.Write(crcBuf);
    }

    private static void WriteBigEndianUInt32(Span<byte> buf, int offset, uint val)
    {
        buf[offset + 0] = (byte)(val >> 24);
        buf[offset + 1] = (byte)(val >> 16);
        buf[offset + 2] = (byte)(val >> 8);
        buf[offset + 3] = (byte)val;
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < bytes.Length; i++)
        {
            crc ^= bytes[i];
            for (int b = 0; b < 8; b++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    public void Dispose()
    {
        OnDeactivated();
        _wireCache.Dispose();
        if (_groupPicker is { IsDisposed: false }) _groupPicker.CloseWindow();
        _aliasEditor.Dispose();
    }
}
