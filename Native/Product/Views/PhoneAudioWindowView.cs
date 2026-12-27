#if SONICROUTE_PHONE
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Graphics;
using SonicRoute.Native.Ui;
#if SONICROUTE_HOLIDAYS
using SonicRoute.Native.Ui.Holidays;
#endif

namespace SonicRoute.Native.Product.Views;

/// <summary>
/// Companion Phone Audio &amp; App Launcher window anchored beside QuickPanelWindow (235 DIP wide).
/// Exact parity with PhoneAudioWindow.xaml + PhoneCompanionLayout.
/// </summary>
internal sealed partial class PhoneAudioWindowView : LayeredWindow
{
    private const float MediaCardHeight = 64f + 20f + 2f * (5f + 1f);
    private const float FooterHeight = 40f;
    private const string ReturnToPhone = "companion.drop.return";
    private const string DisconnectAirPlay = "companion.drop.airplay";
    private const string AppPrefix = "companion.app:";
    private const string RowPlayPrefix = "companion.row.play:";
    private const string RowAddPrefix = "companion.row.add:";
    private const string RowStopPrefix = "companion.row.stop:";
    private const string RowRemovePrefix = "companion.row.remove:";
    private const string RowCancelPrefix = "companion.row.cancel:";
    private const string RowPinPrefix = "companion.row.pin:";
    private const string LinkChoiceKey = "__LINK__";

    private sealed record DropZoneTarget(string DeviceId, UiRect Bounds, string Title, string Description, AndroidOutputSinkKind Kind);

    private readonly ApplicationHost _host;
#if SONICROUTE_HOLIDAYS
    private HolidayEffectHost? _holiday;
    private bool _clientAnimationsEnabled = true;
    private bool _windowActive = true;
    private bool _holidayOnlyAdvance;
#endif
    private readonly AppConfig _config;
    private readonly Action? _onDeactivatedCheck;
    private readonly Action _closePanel;
    protected override bool InheritTooltipPolicy => false;
    private readonly UiHitMap _hit = new();
    private readonly UiScrollState _scroll = new();
    private readonly InlineEditHost _inlineEdit = new();
    private readonly AirPlayReceiverViewControl _airPlay;

    private readonly PhoneAppIconCache _appIcons;

    private readonly List<DropZoneTarget> _dropZones = new();
    private UiRect _dropAreaRect;
    private string? _externalDragHoverZone;
    private string? _dropStatusMessage;
    private long _commandVersion;
    private IDisposable? _dragRegistration;
    private bool _dragSubscribed;

    private Action<string>? _inlineChanged;
    private Action<string, bool>? _inlineCommitted;

    private UiThemePalette _theme;
    private ComboPopupWindow? _comboPopup;
    private PopupMenuWindow? _contextMenu;
    private bool _linkSelected;
    private IReadOnlyList<AndroidAudioSource>? _visibleSources;
    private AndroidDevice? _visibleDevice;
    private AndroidMediaState? _visibleMedia;
    private string? _visibleGrant;
    private AndroidApp[] _visibleApps = [];
    private IReadOnlyList<AndroidApp>? _visiblePinned;
    private string _searchText = "";
    private string? _visibleQuery;
    private AndroidApp[]? _catalogSearchApps;
    private AndroidDevice? _catalogSearchDevice;
    private long _catalogSearchEpoch;
    private CancellationTokenSource? _catalogSearchCts;
    private bool _catalogSearchLoading;
    private readonly HashSet<string> _catalogOnlyPackages = new(StringComparer.Ordinal);
    private bool HasPhoneLibrary => !_linkSelected &&
        _host.Phone.Store.Profile.LastDevice != null;
    private string? _activeProfileId;
    private AndroidDevice? _activeDevice;
    private AndroidDevice? _catalogDevice;
    private AppCapturePermission? _capturePermission;
    private bool _dualConnected;
    private QuickPanelWindow? _panel;
    private AndroidDevice? _pressDevice;
    private AndroidApp? _pressApp;
    private float _pressX, _pressY;
    private DragIconWindow? _dragIcon;
    private bool _returnHovered;
    private string? _selectedPackage;
    private string? _pressAirPlayId;
    private int _seekKey;
    private AndroidDevice? _mediaDevice;
    private IPhoneMediaSession? _mediaClient;
    private AndroidMediaState? _mediaState;
    private AndroidConnectionQuality? _connectionQuality;
    private CancellationTokenSource? _mediaCts;
    private Task? _mediaWatch;

    // Media seek bar & background artwork decoding
    private bool _seeking;
    private double _seekPositionMs;
    private string? _seekPackage;
    private UiRect _mediaTitleRect;
    private CancellationTokenSource? _connectionRefresh;
    private CancellationTokenSource? _openingReconnect;
    private string? _refreshError;
    private string? _seekTitle;
    private UiRect _seekSliderRect;
    private bool _seekTimerRunning;

    private byte[]? _lastArtPng;
    private byte[]? _artBgra;
    private int _artW, _artH, _artVer, _artGen;
    private bool _wired;
    private int _phoneChangePending;

    internal bool HasOpenModal => (_comboPopup is { IsDisposed: false, IsVisible: true }) || (_contextMenu is { IsDisposed: false, IsVisible: true }) || _inlineEdit.IsOpen;

    internal PhoneAudioWindowView(
        ApplicationHost host,
        AppConfig config,
        Action closePanel,
        Action? onDeactivatedCheck = null)
        : base(UiMetrics.PhoneCompanionWidth, Math.Clamp(config.QuickPanelHeight, 350, 850), UiMetrics.PhoneCompanionWidth, 350f)
    {
        _host = host;
        _config = config;
        _appIcons = new PhoneAppIconCache(host, 64, Invalidate);
        _onDeactivatedCheck = onDeactivatedCheck;
        _closePanel = closePanel;
        _theme = UiThemePalette.Resolve(config);
        TopMost = true;
        ToolWindow = true;
        NoActivate = false;

        _airPlay = new AirPlayReceiverViewControl(
            _host,
            _config,
            Invalidate,
            ShowCombo,
            (tag, rect, value, changed, committed) => StartInlineEdit(tag, rect, value, changed, committed, 50),
            () => _inlineEdit.ActiveTag,
            commit => _inlineEdit.Close(commit, viaEnter: false),
            "companion.airplay");

        _inlineEdit.TextChanged += (_, text) => _inlineChanged?.Invoke(text);
        _inlineEdit.Committed += (tag, text, viaEnter) =>
        {
            var onCommit = _inlineCommitted;
            _inlineChanged = null;
            _inlineCommitted = null;
            onCommit?.Invoke(text, viaEnter);
        };
    }

#if SONICROUTE_HOLIDAYS
    private HolidayEffectHost? SyncHoliday(bool visible) =>
        HolidayEffectHost.Sync(ref _holiday, _config, visible, _clientAnimationsEnabled, _theme.HighContrastScrollInk != null);
#endif

    internal override void ApplyTheme(UiThemePalette theme)
    {
        _theme = theme;
        if (_inlineEdit.IsOpen) _inlineEdit.SetTheme(theme.SurfaceBg, theme.TextPrimary);
        if (IsVisible)
        {
#if SONICROUTE_HOLIDAYS
            _clientAnimationsEnabled = ClientAreaAnimationsEnabled();
            if (SyncHoliday(true)?.NeedsAnimation == true) RequestAnimationFrame();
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

    internal void ShowForOwner(QuickPanelWindow owner)
    {
        _panel = owner;
        OwnerHandle = owner.Handle;
        _theme = UiThemePalette.Resolve(_config);
        EnsureCreated(L10n.T("Phone.AudioWindowTitle"));
        RepositionForOwner(owner);
        ShowAnimatedPanel(owner, activate: false);
        AttachPhone();
        AttachCrossDeviceDrag();
        RefreshData();
        UpdateSeekTimer();
    }

    internal void RepositionForOwner(LayeredWindow owner, bool deferPresentation = false)
    {
        if (owner.Handle == 0) return;
        GetMonitorWorkAreaForWindow(owner.Handle, out int ml, out int mt, out int mr, out int mb, out uint monDpi);
        float s = monDpi / 96f;
        var rect = ArrangeLayout(new UiRect(owner.LeftPx / s, owner.TopPx / s, UiMetrics.QuickPanelSurfaceWidth, owner.HeightDip),
            new UiRect(ml / s, mt / s, (mr - ml) / s, (mb - mt) / s));
        SetPanelBoundsPx((int)MathF.Round(rect.X * s), (int)MathF.Round(rect.Y * s), rect.Width, rect.Height, deferPresentation);
    }

    internal static UiRect ArrangeLayout(UiRect owner, UiRect work)
    {
        float workL = work.X, workT = work.Y, workR = work.Right, workB = work.Bottom;
        float workW = work.Width, workH = work.Height;
        float ownerL = owner.X, ownerT = owner.Y, ownerW = owner.Width, ownerH = owner.Height;

        const float gap = UiMetrics.PhoneCompanionGap;
        float width = MathF.Min(UiMetrics.PhoneCompanionWidth, workW);
        float height = MathF.Min(ownerH, workH);
        float left = ownerL - gap - width;
        float right = ownerL + ownerW + gap;
        float x = left >= workL ? left
            : right + width <= workR ? right
            : (ownerL - workL >= workR - (ownerL + ownerW) ? left : right);
        x = Math.Clamp(x, workL, MathF.Max(workL, workR - width));
        float y = Math.Clamp(ownerT, workT, MathF.Max(workT, workB - height));

        return new UiRect(x, y, width, height);
    }

    internal void RefreshData()
    {
        RefreshWindowsSubscription();
        RefreshLinkSubscriptions();
        if (_windowsSelected != null)
        {
            DetachPhone();
            StopMediaWatch();
            ClearVisibleApps();
            _mediaTitleRect = default;
            if (IsVisible) Invalidate();
            return;
        }
        if (IsVisible) AttachPhone();
        var phone = _host.Phone;
        var profile = phone.Store.Profile;
        if (_activeProfileId != profile.Id)
        {
            _activeProfileId = profile.Id;
            _selectedPackage = null;
            CancelConnectionRefresh();
            ResetCatalogSearch();
            ClearVisibleApps();
            _dropStatusMessage = null;
        }
        _appIcons.SetProfile(profile.Id);
        var channels = phone.Connections.Get(profile.LastDevice);
        var online = channels.Adb ?? channels.App;
        var catalog = phone.Connections.ForCurrentChannels(channels, PhoneFeature.Catalog);
        if (catalog != _catalogDevice)
        {
            _appIcons.ResetMetadata();
            ResetCatalogSearch();
        }
        _catalogDevice = catalog;
        _capturePermission = channels.App == null ? null : phone.Operations.AppCapture(channels.App);
        _dualConnected = channels.Adb != null && channels.App != null;
        if (_linkSelected)
        {
            _activeDevice = online;
            StopMediaWatch();
        }
        else if (!Equals(online, _activeDevice))
        {
            _refreshError = null;
            if (!AndroidDeviceIdentity.SameTransport(online, _activeDevice))
            {
                if (online != null && _activeDevice != null && !AndroidDeviceIdentity.Matches(online, _activeDevice))
                    _appIcons.Clear();
                ++_commandVersion;
                _dropStatusMessage = null;
                CancelAppDrag();
                CancelKeyboardSeek();
            }
            _activeDevice = online;
            _connectionQuality = null;
            RestartMediaWatch(online);
        }
        else if (!Equals(_mediaDevice, phone.Connections.ForCurrentChannels(channels, PhoneFeature.Media)) && IsVisible)
            RestartMediaWatch(online);

        RebuildDropZones(WidthDip, HeightDip);
        UpdateSeekTimer();
        if (IsVisible) Invalidate();
    }

    internal string? HitTestScreenDropZone(int screenXPx, int screenYPx)
    {
        if (!IsPanelOpen) return null;
        var drag = CrossDeviceDragHost.DraggedApp;
        var (x, y) = ScreenToDip(screenXPx, screenYPx);
        if (drag?.ExternalSourceId?.StartsWith(WindowsLinkReceive.Prefix, StringComparison.Ordinal) == true)
            return HitTestWindowsReturn(drag, x, y);
        if (_windowsSelected != null) return null;
        if (_linkSelected)
            return drag?.ProcessName == "airplay:receiver" && LinkPanelBounds(WidthDip, HeightDip).Contains(x, y) ? DisconnectAirPlay : null;
        if (drag?.ProcessName?.StartsWith("android:", StringComparison.Ordinal) == true)
            return OverReturnTarget(screenXPx, screenYPx) ? ReturnToPhone : null;
        EnsureDropGeometry();
        if (_dropZones.Count == 0 || _dropAreaRect.IsEmpty) return null;

        float xDip = x, yDip = y;
        if (xDip < _dropAreaRect.X || xDip > _dropAreaRect.Right || yDip < _dropAreaRect.Y || yDip > _dropAreaRect.Bottom)
            return null;

        for (int i = 0; i < _dropZones.Count; i++)
        {
            if (_dropZones[i].Bounds.Contains(xDip, yDip))
                return _dropZones[i].DeviceId;
        }

        // Clamp to nearest zone vertically when inside the drop overlay padding
        int best = 0;
        float bestDist = float.MaxValue;
        for (int i = 0; i < _dropZones.Count; i++)
        {
            float dist = MathF.Abs(yDip - _dropZones[i].Bounds.CenterY);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = i;
            }
        }
        return _dropZones[best].DeviceId;
    }

    internal void HandleExternalAppDrop(AudioAppInfo app, string targetDeviceId)
    {
        _externalDragHoverZone = null;
        if (string.IsNullOrWhiteSpace(targetDeviceId))
        {
            if (IsVisible) Invalidate();
            return;
        }
        if (targetDeviceId == ReturnToWindows)
        {
            if (_host.Windows?.FindSource(app.ExternalSourceId) is { } source && IsWindowsReturn(source))
                _ = source.Peer.StopReceivingAsync(source, notify: true);
        }
        else if (targetDeviceId == ReturnToPhone)
        {
            if (app.ExternalSourceId is { } id && _host.Phone.Sources.FindSource(id) is { } source)
                _ = CrossDeviceDragHost.FinishAndroidDropAsync(_host, source.Device, source.App, null, 0, 0, returnToPhone: true, fromQuickPanel: true);
        }
        else if (targetDeviceId == DisconnectAirPlay)
        {
            if (_host.HasAirPlay && _host.AirPlay.Source is { } air && air.Id == app.ExternalSourceId)
                _host.AirPlay.Disconnect(air.Id);
        }
        else _ = RouteExternalAppAsync(app, targetDeviceId);
        if (IsVisible) Invalidate();
    }

    private Task RouteExternalAppAsync(AudioAppInfo app, string targetDeviceId)
    {
        string? notice = null;
        return RunCompanionCommand(async () =>
        {
            ControlReply reply = app.IsExternal
                ? await _host.Audio.SetExternalOutputsAsync(app, [targetDeviceId]).ConfigureAwait(false)
                : await _host.CurrentApp.SelectOutputAsync((int)app.ProcessId, targetDeviceId, FeedbackKind.PanelWarning).ConfigureAwait(false);
            notice = RouteFeedback.Notice(reply.Text);
            if (reply.Text.StartsWith("error:", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(notice ?? reply.Text);
        }, () => _dropStatusMessage = notice);
    }

    private async Task RunCompanionCommand(Func<Task> operation, Action? completed = null)
    {
        long request = ++_commandVersion;
        string? error = null;
        try { await operation().ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            ExceptionDiagnostics.Record("PhoneCompanion.Command", ex);
            error = PhonePreview.TranslateError(ex);
        }
        _host.TryPost(() =>
        {
            if (request != _commandVersion || !IsVisible) return;
            _dropStatusMessage = error;
            if (error == null) completed?.Invoke();
            Invalidate();
        });
    }

    protected override void OnShown()
    {
        base.OnShown();
        AttachWindows();
        AttachPhone();
        AttachCrossDeviceDrag();
        RefreshLinkSubscriptions();
        if (_windowsSelected == null && !_linkSelected && _activeDevice != null && _mediaCts == null)
            RestartMediaWatch(_activeDevice);
        UpdateSeekTimer();
#if SONICROUTE_HOLIDAYS
        _clientAnimationsEnabled = ClientAreaAnimationsEnabled();
        _windowActive = true;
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

    protected override void OnPanelClosing()
    {
        _inlineEdit.Close(commit: true, viaEnter: false);
        CloseCombo();
        CloseContextMenu();
    }

    protected override void OnDpiChanged(uint newDpi) => _panel?.ScheduleSharedBackgroundDpiRefresh();

    protected override void OnHidden()
    {
        StopWindowActivity(closing: false);
        base.OnHidden();
        _host.ReleaseSharedBackgroundIfUnused();
    }

    protected override void OnClosed()
    {
        StopWindowActivity(closing: true);
        base.OnClosed();
    }

    private void StopWindowActivity(bool closing)
    {
#if SONICROUTE_HOLIDAYS
        HolidayEffectHost.Unload(ref _holiday);
#endif
        CancelConnectionRefresh();
        ResetCatalogSearch();
        ++_commandVersion;
        CancelAppDrag();
        _seekKey = 0;
        StopSeekTimer();
        _seeking = false;
        if (closing) _inlineEdit.Dispose();
        else _inlineEdit.Close(commit: true, viaEnter: false);
        _inlineChanged = null;
        _inlineCommitted = null;
        CloseCombo();
        CloseContextMenu();
        StopMediaWatch();
        ClearArtworkState();
        ClearVisibleApps();
        _appIcons.Clear();
        DetachLinkSubscriptions();
        DetachCrossDeviceDrag();
        DetachWindows();
        DetachPhone();
    }

    protected override void OnUpdateTimer()
    {
        bool mediaTick = !_seeking && _mediaState is { Playing: true, DurationMs: > 0, Speed: > 0 };
        bool sharingTick = HasActiveSharingCountdown();
        if (!IsVisible || _linkSelected || _windowsSelected != null || (!mediaTick && !sharingTick))
        {
            StopSeekTimer();
            return;
        }
        Invalidate();
    }

    protected override void OnCaptureLost()
    {
        CancelAppDrag();
        bool changed = false;
        if (_seeking)
        {
            changed = true;
            _seeking = false;
            UpdateSeekTimer();
        }
        if (_scroll.Dragging)
        {
            _scroll.EndDrag();
            changed = true;
        }
        if (_hit.ActiveId != null)
        {
            _hit.ActiveId = null;
            changed = true;
        }
        if (changed && IsVisible) Invalidate();
    }

    private void AttachPhone()
    {
        if (_wired || _windowsSelected != null) return;
        _wired = true;
        var phone = _host.Phone;
        phone.Changed += OnPhoneChanged;
        phone.SystemPlaybackFailed += SystemFailed;
        phone.StartTracking();
        var profile = phone.Store.Profile;
        if (!_linkSelected && profile is { LastDevice: not null, ManuallyDisconnected: false, AdbWirelessPairingRequired: false, AdbBindingRevoked: false })
        {
            _openingReconnect = new CancellationTokenSource();
            _ = phone.RefreshInBackgroundAsync(profile.Id, _openingReconnect.Token);
        }
        else _ = phone.RefreshInBackgroundAsync();
    }

    private void DetachPhone()
    {
        CancelOpeningReconnect();
        if (!_wired) return;
        _wired = false;
        _host.Phone.Changed -= OnPhoneChanged;
        _host.Phone.SystemPlaybackFailed -= SystemFailed;
    }

    private void CancelOpeningReconnect()
    {
        if (_openingReconnect is not { } reconnect) return;
        _openingReconnect = null;
        reconnect.Cancel();
        reconnect.Dispose();
    }

    private void AttachCrossDeviceDrag()
    {
        _dragRegistration ??= CrossDeviceDragHost.RegisterTarget(HitTestScreenDropZone, HandleExternalAppDrop, HandleSystemDrop);
        if (!_dragSubscribed)
        {
            _dragSubscribed = true;
            CrossDeviceDragHost.StateChanged += OnCrossDeviceDragStateChanged;
        }
    }

    private void DetachCrossDeviceDrag()
    {
        _dragRegistration?.Dispose();
        _dragRegistration = null;
        if (_dragSubscribed)
        {
            _dragSubscribed = false;
            CrossDeviceDragHost.StateChanged -= OnCrossDeviceDragStateChanged;
        }
        _externalDragHoverZone = null;
    }

    private void OnCrossDeviceDragStateChanged()
    {
        _host.TryPost(() =>
        {
            if (!IsVisible) return;
            _externalDragHoverZone = CrossDeviceDragHost.IsDragging ? CrossDeviceDragHost.ActiveZone : null;
            EnsureDropGeometry();
            Invalidate();
        });
    }

    private void OnPhoneChanged()
    {
        if (Interlocked.Exchange(ref _phoneChangePending, 1) != 0) return;
        if (!_host.TryPost(() =>
        {
            Volatile.Write(ref _phoneChangePending, 0);
            if (_wired && IsVisible) RefreshData();
        })) Volatile.Write(ref _phoneChangePending, 0);
    }

    private void RestartMediaWatch(AndroidDevice? device)
    {
        StopMediaWatch();
        device = _host.Phone.Connections.ForFeature(device, PhoneFeature.Media);
        if (device == null || !_host.Phone.Operations.CanWatchMedia(device) || !IsVisible || _linkSelected) return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_host.Phone.Lifetime, _host.Phone.Connections.OperationToken(device));
        _mediaCts = cts;
        var client = _host.Phone.Operations.OpenMediaSession(device);
        _mediaClient = client;
        _mediaDevice = device;

        client.ConnectionQualityChanged += quality =>
        {
            _host.TryPost(() =>
            {
                if (!ReferenceEquals(_mediaClient, client) || !IsVisible) return;
                _connectionQuality = quality;
                Invalidate();
            });
        };

        var token = cts.Token;
        _mediaWatch = Task.Run(async () =>
        {
            try
            {
                await client.WatchAsync(device, state =>
                {
                    _host.TryPost(() =>
                    {
                        if (!ReferenceEquals(_mediaCts, cts)) return;
                        _mediaState = state;
                        UpdateSeekTimer();
                        if (IsVisible && !_linkSelected) Invalidate();
                    });
                }, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { ExceptionDiagnostics.Record("PhoneCompanion.MediaWatch", ex); }
            finally
            {
                if (!token.IsCancellationRequested) _host.TryPost(() =>
                {
                    if (!ReferenceEquals(_mediaCts, cts)) return;
                    _mediaState = null;
                    _connectionQuality = null;
                    UpdateSeekTimer();
                    if (IsVisible) Invalidate();
                });
            }
        });
    }

    private void StopMediaWatch()
    {
        _seekKey = 0;
        StopSeekTimer();
        _seeking = false;
        var cts = _mediaCts;
        _mediaCts = null;
        _mediaWatch = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        _mediaClient = null;
        _mediaDevice = null;
        _mediaState = null;
        _connectionQuality = null;
    }

    private void ClearArtworkState()
    {
        Interlocked.Increment(ref _artGen);
        _lastArtPng = null;
        _artBgra = null;
        _artW = 0;
        _artH = 0;
    }

    private bool HasActiveSharingCountdown() =>
        _windowsSelected == null && !_linkSelected &&
        _host.Phone.GetSharingState(_host.Phone.Store.Profile.Id)?.IsPending == true;

    private void UpdateSeekTimer()
    {
        bool mediaTick = !_seeking && _mediaState is { Playing: true, DurationMs: > 0, Speed: > 0 };
        bool shouldRun = IsVisible && !_linkSelected && _windowsSelected == null
            && (mediaTick || HasActiveSharingCountdown());
        if (shouldRun && !_seekTimerRunning)
        {
            _seekTimerRunning = true;
            StartUpdateTimer(1000);
        }
        else if (!shouldRun && _seekTimerRunning)
        {
            StopSeekTimer();
        }
    }

    private void StopSeekTimer()
    {
        if (!_seekTimerRunning) return;
        _seekTimerRunning = false;
        StopUpdateTimer();
    }

    protected override string GetWindowTitle() => L10n.T("Phone.AudioWindowTitle");

    private const float PanelPaddingX = 9f;
    private const float PanelPaddingY = 13f;
    private const float MediaInfoOffsetX = 69f;
    private const float MediaInfoRightPadding = 6f;
    private const float MediaTitleHeight = 18f;
    private const float MediaSubtitleHeight = 14f;

    private string GetIdleMediaSubtitle() =>
        _host.Phone.NeedsMediaPermissionHint(_activeDevice)
            ? L10n.T("Phone.MediaPermissionNeeded")
            : L10n.T("Phone.MediaNonePlaying");

    private (float Title, float Subtitle) MeasureMediaText(float contentWidth)
    {
        if (_mediaState?.HasSession == true) return (MediaTitleHeight, MediaSubtitleHeight);
        float width = MathF.Max(20f, contentWidth - MediaInfoOffsetX - MediaInfoRightPadding);
        var ctx = D2dSharedContext.Instance;
        float title = ctx.MeasureText(L10n.T("Phone.MediaDefaultTitle"), UiMetrics.FontFamily,
            13f, 600, width, 2f * MediaTitleHeight, true).Height;
        float subtitle = ctx.MeasureText(GetIdleMediaSubtitle(), UiMetrics.FontFamily,
            10f, 400, width, 2f * MediaSubtitleHeight, true).Height;
        return (Math.Clamp(MathF.Ceiling(title), MediaTitleHeight, 2f * MediaTitleHeight),
            Math.Clamp(MathF.Ceiling(subtitle), MediaSubtitleHeight, 2f * MediaSubtitleHeight));
    }
    protected override int HitTestNonClient(float xDip, float yDip) =>
        !_linkSelected && _mediaTitleRect.Contains(xDip, yDip) ? 2 : 1;

    private float MeasureStatusBannerHeight(PhonePreview phone, AndroidPhoneProfile profile, AndroidDevice? online)
    {
        if (phone.GetSharingState(profile.Id) != null) return 46f;
        if (online != null && phone.FindActiveAppCapture(online)?.Session.State.ErrorCode == AndroidErrorCode.AudioCaptureSilenced)
            return 38f;
        if (!string.IsNullOrWhiteSpace(_dropStatusMessage)) return 38f;
        if (online is { IsApp: true } && (phone.FindActiveAppCapture(online) != null || phone.HasReusableAppProjection(online)))
            return 28f;
        return 0f;
    }

    private UiRect ComputeDropAreaRect(float widthDip, float heightDip, bool airPlaySelected)
    {
        if (_windowsSelected != null) return WindowsListBounds(widthDip, heightDip);
        if (airPlaySelected) return default;
        const float padX = PanelPaddingX;
        const float padY = PanelPaddingY;
        float contentW = widthDip - padX * 2f;
        float footerY = heightDip - padY - FooterHeight;
        var (titleHeight, subtitleHeight) = MeasureMediaText(contentW);
        float extraHeight = titleHeight + subtitleHeight - MediaTitleHeight - MediaSubtitleHeight;
        float bannerH = MeasureStatusBannerHeight(_host.Phone, _host.Phone.Store.Profile, _activeDevice);
        float listY = padY + MediaCardHeight + extraHeight + 6f
            + (HasPhoneLibrary ? 34f : 0f)
            + (bannerH > 0f ? bannerH + 6f : 0f);
        return new UiRect(padX, listY, contentW, MathF.Max(30f, footerY - 6f - listY));
    }

    private void EnsureDropGeometry()
    {
        if (_systemZones != (CrossDeviceDragHost.DraggedSystem != null) ||
            _dropAreaRect != ComputeDropAreaRect(WidthDip, HeightDip, _linkSelected))
            RebuildDropZones(WidthDip, HeightDip);
    }

    private void RebuildDropZones(float widthDip, float heightDip)
    {
        _dropZones.Clear();
        _systemZones = CrossDeviceDragHost.DraggedSystem != null;
        _dropAreaRect = ComputeDropAreaRect(widthDip, heightDip, _linkSelected);
        if (_windowsSelected != null || _linkSelected || _dropAreaRect.IsEmpty) return;

        var phone = _host.Phone;
        var profile = phone.Store.Profile;
        var online = phone.Connections.ForFeature(profile.LastDevice, PhoneFeature.Playback);
        if (online == null) return;
        if (CrossDeviceDragHost.DraggedSystem is { } system)
        {
            if (system.ProfileId == profile.Id && system.Device != null &&
                AndroidDeviceIdentity.SameAttachment(system.Device, online)) BuildSystemZones();
            return;
        }

        string phoneKey = AndroidDeviceIdentity.Key(online);
        IReadOnlyList<AndroidOutputSink> sinks = profile.OutputSinks is { Count: > 0 } configured
            ? AndroidOutputSink.NormalizeList(configured)
            : [AndroidOutputSink.DefaultSpeaker];

        var entries = new List<(AndroidOutputSink Sink, string DeviceId)>(sinks.Count + 1)
        {
            (AndroidOutputSink.Current, AndroidOutputIdentity.FormatDeviceId(phoneKey, AndroidOutputSink.Current.Key))
        };
        foreach (var sink in sinks)
            entries.Add((sink, AndroidOutputIdentity.FormatDeviceId(phoneKey, sink.Key)));

        float innerPad = 4f;
        float gap = 4f;
        float zoneX = _dropAreaRect.X + innerPad;
        float zoneW = MathF.Max(40f, _dropAreaRect.Width - innerPad * 2f);
        float availH = MathF.Max(40f, _dropAreaRect.Height - innerPad * 2f - gap * Math.Max(0, entries.Count - 1));
        float zoneH = availH / entries.Count;
        string phoneName = phone.Store.GetProfileDisplayName(profile);

        for (int i = 0; i < entries.Count; i++)
        {
            var (sink, deviceId) = entries[i];
            string targetName = PhoneAppPresentation.OutputLabel(sink, phoneName);
            string title = sink.Kind == AndroidOutputSinkKind.Speaker
                ? string.Format(L10n.T("Phone.PcDropOnlyOnSpeakerTitle"), targetName)
                : string.Format(L10n.T("Phone.PcDropOnlyOnTargetTitle"), targetName);
            string desc = sink.Kind != AndroidOutputSinkKind.Bluetooth
                ? string.Format(L10n.T("Phone.PcDropOnlyOnSpeakerDesc"), targetName)
                : L10n.T("Phone.PcDropOnlyOnBtDesc");

            var rect = new UiRect(zoneX, _dropAreaRect.Y + innerPad + i * (zoneH + gap), zoneW, zoneH);
            _dropZones.Add(new DropZoneTarget(deviceId, rect, title, desc, sink.Kind));
        }
    }

    internal void SetCompanionAcrylicMotion(bool active) => SetAcrylicInteractiveMotion(active);

    protected override void OnRender(D2dTarget g, float widthDip, float heightDip)
    {
        var outer = new UiRect(0f, 0f, widthDip, heightDip);
        float baseRadius = UiMetrics.QuickPanelCornerRadius;
        bool acrylic = ApplyAcrylic(_theme, baseRadius);
        float radius = AlignAcrylicRadius(baseRadius, acrylic);
#if SONICROUTE_HOLIDAYS
        var holiday = SyncHoliday(IsVisible);
        bool canCacheUi = holiday != null && ActiveEditor is not { IsOpen: true };
        if (canCacheUi && IsHolidayOnlyFrame && g.HasValidUiCache(widthDip, heightDip, DpiScale))
        {
            nint fastLayer = g.PushRoundedLayer(outer, radius);
            try
            {
                bool customBackdrop = _panel?.PaintSharedBackground(g, this, outer, _theme, alreadyClipped: fastLayer != 0)
                    ?? BackgroundPainter.Paint(g, _theme, null, outer, default, radius, alreadyClipped: fastLayer != 0, acrylic: acrylic);
                g.SetCustomBackdrop(customBackdrop, _theme);
                holiday!.RenderBackdrop(g, _theme, outer, HolidaySurfaceKind.Companion);
                g.DrawUiCache(outer);
                holiday.RenderForeground(g, _theme, outer, radius, HolidaySurfaceKind.Companion);
            }
            finally
            {
                if (fastLayer != 0) g.PopRoundedLayer(fastLayer);
            }
            if (acrylic) DrawAcrylicInnerRim(g, _theme, outer, radius);
            g.DrawRoundedRect(outer, radius, _theme.Border, 1f);
            if (holiday!.NeedsAnimation) RequestAnimationFrame();
            UsedUiLayerCache = true;
            return;
        }
        if (holiday == null) g.ReleaseUiCache();
        else if (!canCacheUi) g.InvalidateUiCache();
#endif

        _hit.Clear();
        _scroll.TrackRect = default;

#if SONICROUTE_HOLIDAYS
        nint roundedLayer = holiday != null ? g.PushRoundedLayer(outer, radius) : 0;
        try
        {
            bool customBackdrop = _panel?.PaintSharedBackground(g, this, outer, _theme, alreadyClipped: roundedLayer != 0)
                ?? BackgroundPainter.Paint(g, _theme, null, outer, default, radius, alreadyClipped: roundedLayer != 0, acrylic: acrylic);
            g.SetCustomBackdrop(customBackdrop, _theme);
            holiday?.RenderBackdrop(g, _theme, outer, HolidaySurfaceKind.Companion);

            D2dTarget uiTarget = g;
            bool cachingUi = false;
            if (canCacheUi && g.BeginUiCache(widthDip, heightDip, DpiScale) is { } cachedTarget)
            {
                uiTarget = cachedTarget;
                cachingUi = true;
            }
            try
            {
                RenderCompanionUi(uiTarget, widthDip, heightDip);
            }
            finally
            {
                if (cachingUi && g.EndUiCache())
                    g.DrawUiCache(outer);
            }

            if (holiday != null)
            {
                holiday.RenderForeground(g, _theme, outer, radius, HolidaySurfaceKind.Companion);
                if (holiday.NeedsAnimation) RequestAnimationFrame();
            }
        }
        finally
        {
            if (roundedLayer != 0) g.PopRoundedLayer(roundedLayer);
        }
        if (acrylic) DrawAcrylicInnerRim(g, _theme, outer, radius);
        g.DrawRoundedRect(outer, radius, _theme.Border, 1f);
#else
        bool customBackdrop = _panel?.PaintSharedBackground(g, this, outer, _theme)
            ?? BackgroundPainter.Paint(g, _theme, null, outer, default, radius, acrylic: acrylic);
        g.SetCustomBackdrop(customBackdrop, _theme);
        RenderCompanionUi(g, widthDip, heightDip);
        if (acrylic) DrawAcrylicInnerRim(g, _theme, outer, radius);
        g.DrawRoundedRect(outer, radius, _theme.Border, 1f);
#endif
    }

    private void RenderCompanionUi(D2dTarget g, float widthDip, float heightDip)
    {
        const float padX = PanelPaddingX;
        const float padY = PanelPaddingY;
        float contentW = widthDip - padX * 2f;
        float footerH = FooterHeight;
        float footerY = heightDip - padY - footerH;

        var phone = _host.Phone;
        var profile = phone.Store.Profile;
        var online = _activeDevice;

        if (_windowsSelected != null)
        {
            RenderWindowsApps(g, widthDip, heightDip);
            RenderFooter(g, padX, footerY, contentW, footerH, phone, profile, online);
            return;
        }

        if (_linkSelected)
        {
            RenderLinkPanel(g, LinkPanelBounds(widthDip, heightDip));
            RenderFooter(g, padX, footerY, contentW, footerH, phone, profile, online);
            return;
        }

        // Android media card and seek bar
        float y = padY;
        var (titleHeight, subtitleHeight) = MeasureMediaText(contentW);
        float extraHeight = titleHeight + subtitleHeight - MediaTitleHeight - MediaSubtitleHeight;
        var mediaCard = new UiRect(padX, y, contentW, MediaCardHeight + extraHeight);
        UiPrimitives.DrawCard(g, _theme, mediaCard, 10f);

        var artRect = new UiRect(mediaCard.X + 7f, mediaCard.Y + 10f, 56f, 56f);
        g.FillRoundedRect(artRect, 8f, _theme.SurfaceBg);
        g.DrawRoundedRect(artRect, 8f, _theme.Border, 1f);

        var mediaApp = _mediaState?.Package is { Length: > 0 } activePackage && online != null
            ? _appIcons.Resolve(_catalogDevice, phone.ResolveKnownAppMetadata(_catalogDevice ?? online, activePackage)) : null;

        bool hasArtwork = TryGetArtwork(_mediaState?.ArtworkPng, out var artBgra, out int aw, out int ah, out int aver);
        if (hasArtwork)
        {
            g.DrawBgraBitmap("companion.art", artBgra, aw, ah, artRect.Deflate(1f), version: aver);
            if (mediaApp != null && _appIcons.TryGet(mediaApp, out var bBgra, out int bw, out int bh, out int bver))
            {
                var badgeBox = new UiRect(artRect.Right - 17f, artRect.Bottom - 17f, 16f, 16f);
                g.FillRoundedRect(badgeBox, 4f, _theme.WindowBg);
                g.DrawRoundedRect(badgeBox, 4f, _theme.Border, 0.8f);
                g.DrawBgraBitmap($"companion.artbadge:{mediaApp.Package}", bBgra, bw, bh, badgeBox.Deflate(1.5f), version: bver);
            }
        }
        else if (mediaApp != null && _appIcons.TryGet(mediaApp, out var fallbackBgra, out int fw, out int fh, out int fver))
        {
            g.DrawBgraBitmap($"companion.articon:{mediaApp.Package}", fallbackBgra, fw, fh, artRect.Deflate(4f), version: fver);
        }
        else
        {
            g.DrawText("♫", artRect, _theme.TextSecondary, 22f, 400, UiTextAlign.Center, UiVertAlign.Center);
        }

        float infoX = mediaCard.X + MediaInfoOffsetX;
        float infoW = MathF.Max(20f, mediaCard.Width - MediaInfoOffsetX - MediaInfoRightPadding);
        string mediaTitle = _mediaState is { HasSession: true } ms && ms.Title.Length > 0
            ? ms.Title
            : (_mediaState is { HasSession: true } ? mediaApp?.Name ?? _mediaState.Package : L10n.T("Phone.MediaDefaultTitle"));
        string mediaSub = GetIdleMediaSubtitle();
        if (_mediaState is { HasSession: true } session)
        {
            mediaSub = session.Artist.Length > 0 ? session.Artist : L10n.T(session.Playing ? "Phone.MediaPlaying" : "Phone.MediaPaused");
            if (mediaApp != null) mediaSub += " · " + mediaApp.Name;
        }
        _mediaTitleRect = new UiRect(infoX, mediaCard.Y + 5f, infoW, titleHeight);
        var mediaSubtitleRect = new UiRect(infoX, _mediaTitleRect.Bottom, infoW, subtitleHeight);
        bool idle = _mediaState?.HasSession != true;
        g.DrawText(mediaTitle, _mediaTitleRect, _theme.TextPrimary, 13f, 600, wrap: idle);
        g.DrawText(mediaSub, mediaSubtitleRect, _theme.TextSecondary, 10f, wrap: idle);
        if (idle && _hit.AccessibilityEnabled)
        {
            _hit.DescribeText("companion.media.title", _mediaTitleRect, mediaTitle);
            _hit.DescribeText("companion.media.status", mediaSubtitleRect, mediaSub);
        }

        float ctrlY = mediaCard.Y + 40f + extraHeight;
        const float gap = 4f;
        float btnW = MathF.Min(32f, (infoW - 3 * gap) / 3f);
        float ctrlStartX = infoX + (infoW - 3 * btnW - 2 * gap) / 2f;
        bool canPrev = _mediaState?.CanPrevious == true;
        bool canToggle = _mediaState?.CanToggle == true;
        bool canNext = _mediaState?.CanNext == true;
        bool isPlaying = _mediaState?.Playing == true;

        void TransportButton(string id, int index, UiIcon icon, bool enabled, string tipKey)
        {
            var rect = new UiRect(ctrlStartX + index * (btnW + gap), ctrlY, btnW, 28f);
            if (enabled) _hit.Add(id, rect, UiCursorKind.Hand, L10n.T(tipKey));
            if (enabled && _hit.IsHoverOrActive(id)) g.FillRoundedRect(rect, 6f, _theme.NavHover);
            g.DrawIcon(icon, new UiRect(rect.CenterX - 9f, rect.CenterY - 9f, 18f, 18f),
                enabled ? _theme.TextPrimary : _theme.TextPrimary.WithAlphaFraction(0.5f), filled: true);
        }
        TransportButton("companion.prev", 0, UiIcon.PreviousTrack, canPrev, "Phone.MediaPrevious");
        TransportButton("companion.play", 1, isPlaying ? UiIcon.Pause : UiIcon.Play, canToggle, isPlaying ? "Phone.MediaPause" : "Phone.MediaPlay");
        TransportButton("companion.next", 2, UiIcon.NextTrack, canNext, "Phone.MediaNext");

        // Seek bar row (time · slider · duration)
        float seekY = mediaCard.Y + 70f + extraHeight;
        long durationMs = Math.Max(0L, _mediaState?.DurationMs ?? 0L);
        double posMs = _seeking
            ? _seekPositionMs
            : _mediaState is { } st ? Math.Clamp(st.CurrentPositionMs, 0, Math.Max(1L, durationMs)) : 0;
        float progress01 = durationMs > 0 ? Math.Clamp((float)(posMs / durationMs), 0f, 1f) : 0f;
        bool canSeek = _mediaState?.CanSeek == true && durationMs > 0;

        var posRect = new UiRect(mediaCard.X + 7f, seekY, 32f, 20f);
        var durRect = new UiRect(mediaCard.Right - 39f, seekY, 32f, 20f);
        g.DrawText(FormatMediaTime(posMs), posRect, _theme.TextSecondary, 10f);
        g.DrawText(durationMs > 0 ? FormatMediaTime(durationMs) : "--:--", durRect, _theme.TextSecondary, 10f, 400, UiTextAlign.Trailing);
        var seekSlider = new UiRect(posRect.Right, seekY, durRect.X - posRect.Right, 20f);
        UiPrimitives.DrawValueSlider(g, _theme, _hit, "companion.seek", seekSlider, progress01,
            enabled: canSeek);
        if (_hit.AccessibilityEnabled)
            _hit.DescribeRange("companion.seek", seekSlider, L10n.T("Phone.MediaPlaybackPosition"), canSeek,
                durationMs > 0 ? Math.Round(posMs / 1000, 1) : null, durationMs / 1000d, 0.1, 1,
                string.Concat(_activeDevice?.Serial, "\0", _mediaState?.Package, "\0", _mediaState?.Title), SetAccessibleSeek);

        float sectionY = mediaCard.Bottom + 6f;
        if (HasPhoneLibrary)
        {
            const float manageBtnW = 28f;
            var searchRect = new UiRect(padX, sectionY, contentW - manageBtnW - 4f, 28f);
            UiPrimitives.DrawTextBox(g, _theme, _hit, "companion.search", searchRect, _searchText,
                L10n.T("Phone.SearchAppsHint"), focused: _inlineEdit.ActiveTag == "companion.search", fontSize: 11.5f, search: true);
            var manageRect = new UiRect(searchRect.Right + 4f, sectionY, manageBtnW, 28f);
            UiPrimitives.DrawSecondaryButton(g, _theme, _hit, "companion.manage", manageRect, "",
                radius: 7f, icon: UiIcon.Plus, tooltip: L10n.T("Phone.ManagePhoneApps"), translucent: true);
            sectionY += 34f;
        }

        float bannerH = MeasureStatusBannerHeight(phone, profile, online);
        if (bannerH > 0f)
        {
            RenderStatusBanner(g, new UiRect(padX, sectionY, contentW, bannerH), phone, profile, online);
            sectionY += bannerH + 6f;
        }

        var listRect = ComputeDropAreaRect(widthDip, heightDip, _linkSelected);

        if (_dragIcon != null || CrossDeviceDragHost.DraggedApp?.ProcessName?.StartsWith("android:", StringComparison.Ordinal) == true)
        {
            DrawReturnOverlay(g, listRect, _returnHovered || _externalDragHoverZone == ReturnToPhone, airPlay: false);
            RenderFooter(g, padX, footerY, contentW, footerH, phone, profile, online);
            return;
        }
        // Show cross-device drop zones when user drags a PC app from QuickPanelWindow
        if (CrossDeviceDragHost.IsDragging)
        {
            EnsureDropGeometry();
            RenderDropZoneOverlay(g, listRect, online != null);
            RenderFooter(g, padX, footerY, contentW, footerH, phone, profile, online);
            return;
        }

        var apps = GetVisibleApps();
        var grant = _capturePermission;
        var sharingState = phone.GetSharingState(profile.Id);
        var activeAppCapture = online == null ? null : phone.FindActiveAppCapture(online);
        var liveTargets = online == null ? null : phone.EffectiveAppCaptureTargets(online);
        bool showEmptyGuide = HasPhoneLibrary && online != null && string.IsNullOrWhiteSpace(_searchText)
            && profile.QuickPanelApps.Count == 0 && apps.Length <= 2;
        const float itemH = AppRowHeight;
        const float itemGap = AppRowGap;
        const float guideCardH = 92f;
        float appsHeight = apps.Length * (itemH + itemGap);
        _scroll.ViewportHeight = listRect.Height;
        _scroll.ContentHeight = appsHeight + (showEmptyGuide ? guideCardH + 8f : 0f);
        _scroll.Clamp();

        if (apps.Length == 0)
        {
            if (HasPhoneLibrary)
            {
                string emptyMsg = _catalogSearchLoading ? L10n.T("Phone.LoadingPhoneApps") : L10n.T("Phone.NoDisplayedApps");
                g.DrawText(emptyMsg, new UiRect(listRect.X, listRect.CenterY - 26f, listRect.Width, 20f),
                    _theme.TextSecondary, 11.5f, 400, UiTextAlign.Center, UiVertAlign.Center);
                UiPrimitives.DrawSecondaryButton(g, _theme, _hit, "companion.manage",
                    new UiRect(listRect.CenterX - 70f, listRect.CenterY + 2f, 140f, 28f), L10n.T("Phone.ManagePhoneApps"), fontSize: 11f);
            }
            else
                g.DrawText(L10n.T(online == null ? "Phone.Disconnected" : "Phone.MediaNonePlaying"), listRect,
                    _theme.TextSecondary, 11.5f, 400, UiTextAlign.Center, UiVertAlign.Center);
        }
        else
        {
            const float scrollRightInset = 2f;
            var scrollViewport = new UiRect(listRect.X, listRect.Y, widthDip - listRect.X - scrollRightInset, listRect.Height);
            float itemW = _scroll.MaxOffset > 0.5f ? scrollViewport.Width - UiMetrics.ScrollBarWidth - 2f : listRect.Width;
            g.PushClip(listRect);
            _hit.PushClip(listRect);
            for (int i = 0; i < apps.Length; i++)
            {
                float iy = listRect.Y + 2f + i * (itemH + itemGap) - _scroll.Offset;
                if (iy + itemH < listRect.Y || iy > listRect.Bottom) continue;

                var app = _appIcons.Resolve(_catalogDevice, apps[i]);
                var rowRect = new UiRect(listRect.X + 4f, iy + 2f, MathF.Max(1f, itemW - 6f), itemH);
                string rowId = $"companion.app:{app.Package}";
                bool isCapturedApp = IsAppCaptured(online, app);
                bool isPendingApp = IsAppPendingConsent(sharingState, app);
                bool isPhonePlaying = IsAppCurrentlyPlaying(app);
                bool isCatalogResult = _catalogOnlyPackages.Contains(app.Package);
                bool rowHovered = IsRowOrActionHovered(app.Package);
                string rowName = app.IsDeviceAudio ? phone.Store.GetProfileDisplayName(profile) : app.Name;
                string rowSub = ResolveAppRowSubtitle(online, app, grant, isCapturedApp, isPendingApp, liveTargets);
                bool grantNeeded = online?.IsApp == true && !(grant?.AllowsPackage(app.Package) == true);
                string rowTooltip = isPendingApp
                    ? L10n.T("Phone.WaitPhoneSharing")
                    : grantNeeded ? L10n.T("Phone.SrapDragOrClickRequest") : rowName;
                _hit.Add(rowId, rowRect, UiCursorKind.Hand, rowTooltip, animateColor: !isCapturedApp && !isPendingApp);
                PaintAppCardState(g, rowRect, rowId, isCapturedApp, isPendingApp, isPhonePlaying, rowHovered);

                var iconRect = new UiRect(rowRect.X + 8f, rowRect.CenterY - 14f, 28f, 28f);
                if (app.IsDeviceAudio)
                {
                    g.DrawIcon(UiIcon.Phone, iconRect, isCapturedApp ? _theme.Accent : _theme.TextSecondary, 1.7f);
                }
                else if (_appIcons.TryGet(app, out var ibgra, out int iw, out int ih, out int iver))
                {
                    g.DrawBgraBitmap($"companion.appicon:{app.Package}", ibgra, iw, ih, iconRect, version: iver);
                }
                else
                {
                    string initial = string.IsNullOrEmpty(rowName) ? "♪" : rowName[..1];
                    g.DrawText(initial, iconRect, _theme.TextSecondary, 16f, 400, UiTextAlign.Center, UiVertAlign.Center);
                }

                float rightReserve = DrawAppRowAccessory(g, rowRect, online, app, grant, activeAppCapture, liveTargets,
                    isCapturedApp, isPendingApp, isPhonePlaying, isCatalogResult, rowHovered);

                float tx = iconRect.Right + 8f;
                float tw = MathF.Max(10f, rowRect.Right - 8f - rightReserve - tx);
                g.DrawText(rowName, new UiRect(tx, rowRect.Y + 8f, tw, 18f), _theme.TextPrimary, 13f, 600, UiTextAlign.Leading, UiVertAlign.Center);
                g.DrawText(rowSub, new UiRect(tx, rowRect.Y + 26f, tw, 15f),
                    isCapturedApp || isPendingApp ? _theme.Accent : _theme.TextSecondary, 10f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            }

            if (showEmptyGuide)
            {
                float gy = listRect.Y + 8f + appsHeight - _scroll.Offset;
                var guideRect = new UiRect(listRect.X + 4f, gy, MathF.Max(1f, itemW - 6f), guideCardH);
                if (guideRect.Bottom > listRect.Y && guideRect.Y < listRect.Bottom)
                {
                    UiPrimitives.DrawCard(g, _theme, guideRect, 9f);
                    g.DrawText(L10n.T("Phone.EmptyGuideTitle"),
                        new UiRect(guideRect.X + 10f, guideRect.Y + 8f, guideRect.Width - 20f, 16f),
                        _theme.TextPrimary, 11f, 600);
                    g.DrawText(L10n.T("Phone.EmptyGuideDesc"),
                        new UiRect(guideRect.X + 10f, guideRect.Y + 25f, guideRect.Width - 20f, 32f),
                        _theme.TextSecondary, 9.8f, 400, wrap: true);
                    UiPrimitives.DrawSecondaryButton(g, _theme, _hit, "companion.manage",
                        new UiRect(guideRect.X + 10f, guideRect.Bottom - 30f, guideRect.Width - 20f, 24f),
                        L10n.T("Phone.ManagePhoneApps"), fontSize: 10.5f, radius: 6f, icon: UiIcon.Plus, translucent: true);
                }
            }
            _hit.PopClip();
            g.PopClip();

            _scroll.Draw(g, _theme, _hit, "companion.scroll", scrollViewport);
        }

        RenderFooter(g, padX, footerY, contentW, footerH, phone, profile, online);
    }

    private void PaintAppCardState(D2dTarget g, UiRect row, string id, bool captured, bool pending, bool phonePlaying, bool hovered)
    {
        if (captured)
        {
            g.FillRoundedRect(row, 10f, _theme.NavSelected);
            g.DrawRoundedRect(row, 10f, _theme.Accent, 1.4f);
            return;
        }
        if (pending)
        {
            g.FillRoundedRect(row, 10f, _theme.NavSelected.WithAlphaFraction(0.7f));
            g.DrawRoundedRect(row, 10f, _theme.Accent.WithAlphaFraction(0.85f), 1.2f);
            return;
        }
        UiColor bg = hovered ? _theme.NavHover : _hit.InteractionColor(id,
            phonePlaying ? _theme.Overlay : _theme.SurfaceBgAlpha, _theme.NavHover, _theme.NavSelected);
        UiColor border = hovered ? _theme.Accent.WithAlphaFraction(0.75f) : _hit.InteractionColor(id,
            phonePlaying ? _theme.Border : _theme.Accent.WithAlpha(0), _theme.Accent, _theme.AccentPressed);
        g.FillRoundedRect(row, 10f, bg);
        g.DrawRoundedRect(row, 10f, border, 1f);
    }

    private string ResolveAppRowSubtitle(
        AndroidDevice? online,
        AndroidApp app,
        AppCapturePermission? grant,
        bool isCaptured,
        bool isPending,
        SrapCaptureTargets? liveTargets)
    {
        if (isPending) return L10n.T("Phone.CardPendingSubtitle");
        if (isCaptured)
        {
            if (online?.IsApp == true && liveTargets is { DeviceMedia: false, AppKeys.Count: > 1 })
                return L10n.T("Phone.CardCapturedMultiSubtitle");
            return L10n.T("Phone.CardCapturedSubtitle");
        }
        if (app.IsDeviceAudio)
        {
            if (online?.IsApp == true && !_dualConnected)
            {
                return grant?.IsDeviceMedia == true
                    ? L10n.T("Phone.DeviceMediaReadyDescription")
                    : L10n.T("Phone.DeviceMediaRequestDescription");
            }
            return PhoneAppPresentation.Description(app);
        }
        if (online?.IsApp == true && grant == null && _host.Phone.CanRequestPhoneSharing(online))
            return PhoneAppPresentation.Description(app) + " · " + L10n.T("Phone.CardNeedsConsentShort");
        return PhoneAppPresentation.Description(app);
    }

    private float DrawAppRowAccessory(
        D2dTarget g,
        UiRect rowRect,
        AndroidDevice? online,
        AndroidApp app,
        AppCapturePermission? grant,
        AndroidAudioSource? activeAppCapture,
        SrapCaptureTargets? liveTargets,
        bool isCaptured,
        bool isPending,
        bool isPhonePlaying,
        bool isCatalogResult,
        bool rowHovered)
    {
        if (rowHovered && online != null)
        {
            float rightX = rowRect.Right - 6f;
            const float btnSize = 24f;
            float btnY = rowRect.CenterY - btnSize * 0.5f;
            float used = 0f;

            void AddBtn(string id, UiIcon icon, string tip, bool accent = false)
            {
                rightX -= btnSize;
                var rect = new UiRect(rightX, btnY, btnSize, btnSize);
                _hit.Add(id, rect, UiCursorKind.Hand, tip);
                bool h = _hit.IsHoverOrActive(id);
                if (h) g.FillRoundedRect(rect, 6f, accent ? _theme.Accent.WithAlphaFraction(0.22f) : _theme.NavSelected);
                g.DrawIcon(icon, rect.Deflate(5f), accent || h ? _theme.Accent : _theme.TextPrimary, 1.6f, filled: icon == UiIcon.Play);
                rightX -= 3f;
                used += btnSize + 3f;
            }

            if (isPending)
            {
                AddBtn(RowCancelPrefix + app.Package, UiIcon.Close, L10n.T("Auto.Cancel"));
            }
            else if (isCaptured)
            {
                if (online.IsApp && !app.IsDeviceAudio && liveTargets is { DeviceMedia: false, AppKeys.Count: > 1 })
                    AddBtn(RowRemovePrefix + app.Package, UiIcon.Close, L10n.T("Phone.CaptureRemoveApp"));
                else
                    AddBtn(RowStopPrefix + app.Package, UiIcon.Pause, L10n.T("Phone.SrapCaptureStop"), accent: true);
            }
            else
            {
                bool canPlay = CanImmediateCapture(online, app.Package) || _host.Phone.CanRequestPhoneSharing(online);
                if (canPlay)
                {
                    AddBtn(RowPlayPrefix + app.Package, UiIcon.Play, L10n.T("Phone.SrapCaptureListen"), accent: true);
                    if (online.IsApp && !app.IsDeviceAudio && activeAppCapture != null && grant?.SupportsDynamicTargets == true
                        && liveTargets is { DeviceMedia: false })
                    {
                        AddBtn(RowAddPrefix + app.Package, UiIcon.Plus, L10n.T("Phone.CaptureAddApp"));
                    }
                }
            }

            if (isCatalogResult && !app.IsDeviceAudio)
            {
                AddBtn(RowPinPrefix + app.Package, UiIcon.Pin, L10n.T("Phone.AddToQuickPanel"));
            }
            return used > 0f ? used + 2f : 0f;
        }

        if (isCaptured)
        {
            var bRect = new UiRect(rowRect.Right - 52f, rowRect.CenterY - 9f, 46f, 18f);
            UiPrimitives.DrawBadge(g, _theme, bRect, L10n.T("Phone.ListeningBadge"), _theme.Accent.WithAlphaFraction(0.22f), _theme.Accent, fontSize: 9.5f);
            return 52f;
        }
        if (isPending)
        {
            var bRect = new UiRect(rowRect.Right - 52f, rowRect.CenterY - 9f, 46f, 18f);
            UiPrimitives.DrawBadge(g, _theme, bRect, L10n.T("Phone.PendingBadge"), _theme.SurfaceBg, _theme.Accent, fontSize: 9.5f);
            return 52f;
        }
        if (isPhonePlaying)
        {
            var bRect = new UiRect(rowRect.Right - 54f, rowRect.CenterY - 9f, 48f, 18f);
            UiPrimitives.DrawBadge(g, _theme, bRect, L10n.T("Phone.PhonePlayingBadge"), _theme.SurfaceBg, _theme.TextSecondary, fontSize: 9.2f);
            return 54f;
        }
        return 0f;
    }

    private void RenderStatusBanner(D2dTarget g, UiRect rect, PhonePreview phone, AndroidPhoneProfile profile, AndroidDevice? online)
    {
        var sharing = phone.GetSharingState(profile.Id);
        if (sharing != null)
        {
            bool pending = sharing.IsPending;
            g.FillRoundedRect(rect, 8f, pending ? _theme.NavSelected : _theme.SurfaceBgAlpha);
            g.DrawRoundedRect(rect, 8f, pending ? _theme.Accent : _theme.Border, pending ? 1.2f : 1f);
            var iconRect = new UiRect(rect.X + 8f, rect.CenterY - 8f, 16f, 16f);
            g.DrawIcon(pending ? UiIcon.Waiting : UiIcon.Info, iconRect, pending ? _theme.Accent : _theme.TextSecondary, 1.6f);

            float rightX = rect.Right - 6f;
            if (pending)
            {
                rightX -= 24f;
                var cancelRect = new UiRect(rightX, rect.CenterY - 12f, 24f, 24f);
                _hit.Add("companion.sharing.cancel", cancelRect, UiCursorKind.Hand, L10n.T("Auto.Cancel"));
                if (_hit.IsHoverOrActive("companion.sharing.cancel")) g.FillRoundedRect(cancelRect, 6f, _theme.NavHover);
                g.DrawIcon(UiIcon.Close, cancelRect.Deflate(5f), _theme.TextPrimary, 1.5f);
            }
            else
            {
                rightX -= 24f;
                var dismissRect = new UiRect(rightX, rect.CenterY - 12f, 24f, 24f);
                _hit.Add("companion.sharing.dismiss", dismissRect, UiCursorKind.Hand, L10n.T("Phone.DismissNotice"));
                if (_hit.IsHoverOrActive("companion.sharing.dismiss")) g.FillRoundedRect(dismissRect, 6f, _theme.NavHover);
                g.DrawIcon(UiIcon.Close, dismissRect.Deflate(5f), _theme.TextSecondary, 1.5f);
                if (online != null && phone.CanRequestPhoneSharing(online))
                {
                    rightX -= 26f;
                    var retryRect = new UiRect(rightX, rect.CenterY - 12f, 24f, 24f);
                    _hit.Add("companion.sharing.retry", retryRect, UiCursorKind.Hand, L10n.T("Phone.RetrySharing"));
                    if (_hit.IsHoverOrActive("companion.sharing.retry")) g.FillRoundedRect(retryRect, 6f, _theme.NavHover);
                    g.DrawIcon(UiIcon.Refresh, retryRect.Deflate(5f), _theme.Accent, 1.5f);
                }
            }

            float tx = iconRect.Right + 7f;
            float tw = MathF.Max(20f, rightX - 4f - tx);
            if (pending)
            {
                int sec = sharing.RemainingSeconds(Environment.TickCount64);
                string line1 = sharing.Phase == PhoneSharingPhase.Reviewing
                    ? L10n.T("Phone.SharingReviewingTitle")
                    : string.Format(L10n.T(sharing.Screen ? "Phone.SharingWaitScreenTitle" : "Phone.SharingWaitAudioTitle"), sharing.TargetLabel);
                string line2 = string.Format(L10n.T("Phone.SharingWaitCountdown"), sec);
                g.DrawText(line1, new UiRect(tx, rect.Y + 6f, tw, 17f), _theme.TextPrimary, 11f, 600);
                g.DrawText(line2, new UiRect(tx, rect.Y + 23f, tw, 15f), _theme.Accent, 9.5f, 400);
            }
            else
            {
                string msg = sharing.Message ?? L10n.T("Phone.SharingExpired");
                g.DrawText(msg, new UiRect(tx, rect.Y + 4f, tw, rect.Height - 8f), _theme.TextPrimary, 10.5f, 500, UiTextAlign.Leading, UiVertAlign.Center, wrap: true);
            }
            return;
        }

        if (online != null && phone.FindActiveAppCapture(online)?.Session.State.ErrorCode == AndroidErrorCode.AudioCaptureSilenced)
        {
            g.FillRoundedRect(rect, 8f, _theme.SurfaceBgAlpha);
            g.DrawRoundedRect(rect, 8f, _theme.Accent.WithAlphaFraction(0.7f), 1f);
            var iconRect = new UiRect(rect.X + 8f, rect.CenterY - 7f, 14f, 14f);
            g.DrawIcon(UiIcon.Info, iconRect, _theme.Accent, 1.5f);
            g.DrawText(L10n.T("Phone.CaptureSilencedHint"), new UiRect(iconRect.Right + 6f, rect.Y + 3f, rect.Width - 32f, rect.Height - 6f),
                _theme.TextPrimary, 10f, 400, UiTextAlign.Leading, UiVertAlign.Center, wrap: true);
            return;
        }

        if (!string.IsNullOrWhiteSpace(_dropStatusMessage))
        {
            g.FillRoundedRect(rect, 8f, _theme.SurfaceBgAlpha);
            g.DrawRoundedRect(rect, 8f, _theme.Border, 1f);
            var closeRect = new UiRect(rect.Right - 28f, rect.CenterY - 12f, 24f, 24f);
            _hit.Add("companion.status.dismiss", closeRect, UiCursorKind.Hand, L10n.T("Phone.DismissNotice"));
            if (_hit.IsHoverOrActive("companion.status.dismiss")) g.FillRoundedRect(closeRect, 6f, _theme.NavHover);
            g.DrawIcon(UiIcon.Close, closeRect.Deflate(5f), _theme.TextSecondary, 1.5f);
            g.DrawText(_dropStatusMessage, new UiRect(rect.X + 9f, rect.Y + 3f, closeRect.X - rect.X - 12f, rect.Height - 6f),
                _theme.TextPrimary, 10f, 400, UiTextAlign.Leading, UiVertAlign.Center, wrap: true);
            return;
        }

        if (online is { IsApp: true })
        {
            var active = phone.FindActiveAppCapture(online);
            if (active != null)
            {
                g.FillRoundedRect(rect, 7f, _theme.Overlay);
                g.DrawRoundedRect(rect, 7f, _theme.Accent.WithAlphaFraction(0.55f), 1f);
                var stopRect = new UiRect(rect.Right - 26f, rect.CenterY - 11f, 22f, 22f);
                _hit.Add("companion.capture.stop", stopRect, UiCursorKind.Hand, L10n.T("Phone.SrapCaptureStop"));
                if (_hit.IsHoverOrActive("companion.capture.stop")) g.FillRoundedRect(stopRect, 5f, _theme.NavHover);
                g.DrawIcon(UiIcon.Pause, stopRect.Deflate(4f), _theme.Accent, 1.5f);
                var targets = phone.EffectiveAppCaptureTargets(online);
                string summary = targets != null
                    ? phone.FormatAppCaptureTargetDisplay(online, targets).DisplayName
                    : active.App.Name;
                string label = string.Format(L10n.T("Phone.ListeningSummaryFormat"), summary);
                g.DrawText(label, new UiRect(rect.X + 8f, rect.Y, stopRect.X - rect.X - 10f, rect.Height),
                    _theme.TextPrimary, 10.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);
            }
            else if (phone.HasReusableAppProjection(online))
            {
                g.FillRoundedRect(rect, 7f, _theme.SurfaceBgAlpha);
                g.DrawRoundedRect(rect, 7f, _theme.Border, 1f);
                var iconRect = new UiRect(rect.X + 7f, rect.CenterY - 6f, 12f, 12f);
                g.DrawIcon(UiIcon.Check, iconRect, _theme.Accent, 1.7f);
                g.DrawText(L10n.T("Phone.AppProjectionReadyHint"), new UiRect(iconRect.Right + 6f, rect.Y, rect.Width - 28f, rect.Height),
                    _theme.TextSecondary, 10f, 500, UiTextAlign.Leading, UiVertAlign.Center);
            }
        }
    }

    private void RenderDropZoneOverlay(D2dTarget g, UiRect area, bool isOnline)
    {
        g.FillRoundedRect(area, 8f, _theme.SurfaceBg);
        g.DrawRoundedRect(area, 8f, _theme.Accent, 2f);

        if (!isOnline || _dropZones.Count == 0)
        {
            g.DrawText(L10n.T("Phone.DetailConnectPhoneFirst"), area.Deflate(12f), _theme.TextSecondary, 12f, 500,
                UiTextAlign.Center, UiVertAlign.Center, wrap: true);
            return;
        }

        for (int i = 0; i < _dropZones.Count; i++)
        {
            var zone = _dropZones[i];
            bool hovered = string.Equals(_externalDragHoverZone, zone.DeviceId, StringComparison.Ordinal);
            UiColor cellBg = hovered ? _theme.NavHover : _theme.Overlay;
            UiColor cellBorder = hovered ? _theme.Accent : _theme.Border;
            g.FillRoundedRect(zone.Bounds, 6f, cellBg);
            g.DrawRoundedRect(zone.Bounds, 6f, cellBorder, hovered ? 1.8f : 1f);

            var iconBox = new UiRect(zone.Bounds.X + 10f, zone.Bounds.CenterY - 9f, 18f, 18f);
            g.DrawIcon(zone.Kind is AndroidOutputSinkKind.Bluetooth or AndroidOutputSinkKind.Wired ? UiIcon.Headphones : UiIcon.Speaker,
                iconBox, hovered ? _theme.Accent : _theme.TextPrimary, 1.7f);

            float tx = iconBox.Right + 8f;
            float tw = MathF.Max(20f, zone.Bounds.Right - 8f - tx);
            float midY = zone.Bounds.CenterY;
            g.DrawText(zone.Title, new UiRect(tx, midY - 16f, tw, 16f), _theme.TextPrimary, 11.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);
            g.DrawText(zone.Description, new UiRect(tx, midY, tw, 16f), _theme.TextSecondary, 10f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        }
    }

    private void RenderFooter(
        D2dTarget g,
        float padX,
        float footerY,
        float contentW,
        float footerH,
        PhonePreview phone,
        AndroidPhoneProfile profile,
        AndroidDevice? online)
    {
        var footer = new UiRect(padX, footerY, contentW, footerH);
        float right = footer.Right;
        bool windows = _windowsSelected != null;
        if (!windows && !_linkSelected)
        {
            bool needsRepair = PhoneAppPresentation.NeedsRepair(profile, online);
            var refresh = new UiRect(right - footerH, footerY, footerH, footerH);
            UiPrimitives.DrawSecondaryButton(g, _theme, _hit, "companion.refresh", refresh, "",
                enabled: _connectionRefresh == null, radius: 8f, icon: needsRepair ? UiIcon.Link : UiIcon.Refresh,
                tooltip: _refreshError ?? L10n.T(needsRepair ? "Phone.NeedsRepairHint" : online == null && profile.LastDevice != null ? "Phone.Reconnect" : "History.Refresh"),
                translucent: true);
            right = refresh.X - 4f;
        }
        var card = new UiRect(padX, footerY, right - padX, footerH);
        string name = windows ? _host.Windows?.Devices.FirstOrDefault(peer => peer.Id == _windowsSelected)?.Name ?? "Windows"
            : _linkSelected ? L10n.T("Phone.LinkHub") : profile.LastDevice == null
            ? L10n.T("Phone.DeviceSelector") : phone.Store.GetProfileDisplayName(profile);
        string status = windows ? L10n.T(_windowsPeer == null ? "Phone.Disconnected" : "Phone.ConnectedStatus")
            : _linkSelected ? LinkPanelStatus()
            : L10n.T(_connectionRefresh != null ? "Phone.StatusLoading" : online == null ? "Phone.Disconnected" : "Phone.ConnectedStatus");
        bool cooperative = !_linkSelected && _dualConnected;
        var offlineHint = windows || _linkSelected ? PhonePreview.AdbOfflineHint.None : phone.GetOfflineHint(profile);
        string connection = windows || _linkSelected ? status : PhoneAppPresentation.ConnectionLabel(profile, online, cooperative,
            phone.PendingConnection(profile), offlineHint, compact: true);
        string accessibleName = name + " · " + connection;
        if (!_linkSelected) status = connection;
        string? offlineTip = offlineHint == PhonePreview.AdbOfflineHint.WirelessDebuggingOff ? L10n.T("Phone.Err.WifiServiceMissing") : null;
        _hit.Add("companion.device", card, UiCursorKind.Hand, _refreshError ?? _dropStatusMessage ?? offlineTip ?? accessibleName);
        _hit.Describe("companion.device", accessibleName, UiAccessibleRole.ComboBox);
        g.FillRoundedRect(card, 8f, BackgroundPainter.CardSurface(g, _theme.SurfaceBgAlpha));
        g.DrawRoundedRect(card, 8f, _hit.IsHover("companion.device") ? _theme.Accent : _theme.Border);
        var icon = new UiRect(card.X + 8f, card.CenterY - 8f, 16f, 16f);
        g.DrawIcon(windows ? WindowsLinkUi.DeviceIcon : _linkSelected ? UiIcon.Link : UiIcon.Phone, icon, _theme.TextPrimary, 1.5f);
        float textX = card.X + 29f;
        float chevronRight = right - 21f;
        float textW = MathF.Max(20f, chevronRight - 4f - textX);
        // Two-line compact layout: full device name on top, status dot + channel on bottom so names never truncate.
        g.DrawText(name, new UiRect(textX, card.Y + 4f, textW, 17f),
            _theme.TextPrimary, 11.5f, 700, UiTextAlign.Leading, UiVertAlign.Center);

        float subX = textX;
        float subY = card.Y + 21f;
        bool isOnline = windows ? _windowsPeer != null : !_linkSelected && online != null;
        if (!windows && !_linkSelected && online is { IsApp: false })
        {
            var signal = new UiRect(subX, subY + 1.5f, 13f, 12f);
            if (online.IsWifi)
            {
                string tip = _connectionQuality == null ? L10n.T("Phone.MeasuringLatency")
                    : _connectionQuality.RoundTripMs is { } ms ? string.Format(L10n.T("Phone.LatencyRoundTripFormat"), ms) : L10n.T("Phone.LatencyTimeout");
                _hit.Add("companion.signal", signal, UiCursorKind.Hand, tip);
                DrawSignal(g, signal, _connectionQuality?.SignalLevel ?? 0);
            }
            else
            {
                void Line(float x1, float y1, float x2, float y2) =>
                    g.DrawLine(signal.X + x1, signal.Y + y1, signal.X + x2, signal.Y + y2, _theme.Accent, 1.4f);
                Line(7, 1, 7, 9); Line(3, 5, 11, 5); Line(3, 5, 3, 8);
                Line(11, 5, 11, 3); Line(7, 9, 10, 9); Line(10, 9, 10, 12);
            }
            subX += 16f;
        }
        else if (!_linkSelected)
        {
            bool appAuthorized = online is { IsApp: true } && phone.HasReusableAppProjection(online);
            UiColor dotColor = !isOnline ? _theme.TextSecondary.WithAlphaFraction(0.45f)
                : appAuthorized ? _theme.Accent : _theme.Success;
            g.FillRoundedRect(new UiRect(subX, subY + 4.5f, 6f, 6f), 3f, dotColor);
            subX += 10f;
        }
        string footerSub = status;
        if (!windows && !_linkSelected && online is { IsApp: true } && !_dualConnected && phone.HasReusableAppProjection(online))
            footerSub = L10n.T("Phone.ConnectedAppAuthorized");
        g.DrawText(footerSub, new UiRect(subX, subY, MathF.Max(10f, chevronRight - 4f - subX), 15f),
            _theme.TextSecondary, 9.8f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        g.DrawIcon(UiIcon.ChevronDown, new UiRect(chevronRight, card.CenterY - 5f, 10f, 10f), _theme.TextSecondary, 1.5f);
    }

    private void DrawSignal(D2dTarget g, UiRect rect, int level)
    {
        var box = new UiRect(rect.X, rect.Y, 14f, 14f);
        g.DrawIcon(UiIcon.WifiSignalOuter, box, _theme.Accent.WithAlphaFraction(level >= 4 ? 1f : level == 3 ? 0.6f : 0.2f), filled: true);
        g.DrawIcon(UiIcon.WifiSignalNear, box, _theme.Accent.WithAlphaFraction(level >= 2 ? 1f : 0.2f), filled: true);
        g.DrawIcon(UiIcon.WifiSignalDot, box, _theme.Accent.WithAlphaFraction(level >= 1 ? 1f : 0.2f), filled: true);
    }

    protected override void OnPointerMove(float xDip, float yDip, bool leftDown)
    {
        var app = _pressApp;
        var windowsApp = _pressWindowsApp;
        string? airId = _pressAirPlayId;
        if (leftDown && (app != null || airId != null || windowsApp != null))
        {
            if (_dragIcon == null && MathF.Abs(xDip - _pressX) <= 6f && MathF.Abs(yDip - _pressY) <= 6f) return;
            if (_panel is not { IsVisible: true } || (app != null && !AndroidDeviceIdentity.SameTransport(_pressDevice, _activeDevice)) ||
                (airId != null && (!_host.HasAirPlay || _host.AirPlay.Source?.Id != airId)) ||
                windowsApp != null && _windowsPeer == null)
            {
                ReleasePointerCapture();
                return;
            }
            var (screenX, screenY) = DipToScreenPx(xDip, yDip);
            if (_dragIcon == null)
            {
                NativeAppIconService.IconBitmap? icon = app != null && _appIcons.TryGet(app, out var pixels, out int w, out int h, out _)
                    ? new NativeAppIconService.IconBitmap(pixels, w, h)
                    : windowsApp == null ? null : _windowsPeer?.GetCachedIcon(windowsApp.Icon);
                _hit.ActiveId = null;
                _dragIcon = new DragIconWindow(icon, windowsApp?.DeviceAudio == true ? L10n.T("WindowsLink.DeviceAudio")
                    : windowsApp?.Name ?? app?.Name ?? "AirPlay", _theme.TextPrimary, screenX, screenY,
                    airId != null ? UiIcon.AirPlay : windowsApp?.DeviceAudio == true ? WindowsLinkUi.DeviceIcon : app?.IsDeviceAudio == true ? UiIcon.Phone : null);
                Invalidate();
            }
            else _dragIcon.Follow(screenX, screenY);
            bool overReturn = OverReturnTarget(screenX, screenY);
            if (overReturn != _returnHovered) { _returnHovered = overReturn; Invalidate(); }
            var dropFlags = app != null && _pressDevice != null ? ComputeDropFlags(_pressDevice, app) : default;
            _panel.UpdatePhoneDrop(screenX, screenY, airPlay: airId != null,
                sharedOnly: _pressDevice?.IsApp == true,
                windows: windowsApp != null, windowsSystem: windowsApp?.DeviceAudio == true,
                requestConsent: dropFlags.RequestConsent,
                appDynamicDual: dropFlags.AppDynamicDual,
                appAuthorized: dropFlags.AppAuthorized);
            return;
        }
        if (leftDown && _seeking)
        {
            long durationMs = _mediaState?.DurationMs ?? 0L;
            if (durationMs > 0)
            {
                int pct = UiPrimitives.ValueSliderValueFromX(_seekSliderRect, xDip);
                _seekPositionMs = (long)Math.Round(durationMs * (pct / 100.0));
                Invalidate();
            }
            return;
        }
        if (leftDown && DragScroll(_scroll, yDip)) return;
        if (_hit.UpdateHover(xDip, yDip))
        {
            SetCursorKind(_hit.Hovered?.Cursor ?? UiCursorKind.Arrow);
            Invalidate();
        }
    }

    protected override void OnPointerLeave()
    {
        _hit.ClearHover();
        Invalidate();
    }

    protected override void OnPointerDown(UiPointerEventArgs e)
    {
        CancelKeyboardSeek();
        if (e.Button == UiMouseButton.Right)
        {
            if (_dragIcon != null) { ReleasePointerCapture(); return; }
            var rightHit = _hit.HitTest(e.X, e.Y);
            if (rightHit is { } rowHit && rowHit.Id.StartsWith(AppPrefix, StringComparison.Ordinal) && _activeDevice is { } activeDev)
            {
                string pkg = rowHit.Id[AppPrefix.Length..];
                _selectedPackage = pkg;
                Invalidate();
                ShowAppRowContextMenu(activeDev, pkg, e.X, e.Y);
            }
            return;
        }
        if (e.Button != UiMouseButton.Left) return;
        if (_scroll.TrackRect.Contains(e.X, e.Y) && _scroll.BeginDrag(e.Y))
        {
            Invalidate();
            return;
        }
        var hit = _hit.HitTest(e.X, e.Y);
        _hit.ActiveId = hit?.Id;
        _pressX = e.X;
        _pressY = e.Y;
        if (_windowsPeer is { } windows && hit?.Id is { } hitId && hitId.StartsWith(WindowsAppPrefix, StringComparison.Ordinal) &&
            Guid.TryParseExact(hitId.AsSpan(WindowsAppPrefix.Length), "N", out Guid instance))
            _pressWindowsApp = windows.Apps.FirstOrDefault(candidate => candidate.Instance == instance);
        else if (hit?.Id == "companion.airplaygrip" && _host.HasAirPlay && _host.AirPlay.Source is { } air)
            _pressAirPlayId = air.Id;
        else if (hit is { } row && row.Id.StartsWith(AppPrefix, StringComparison.Ordinal) && _activeDevice is { } active)
        {
            string package = row.Id[AppPrefix.Length..];
            _pressApp = GetDraggableApp(active, package);
            _pressDevice = active;
        }
        if (hit is { } h && h.Id == "companion.seek" && _mediaState is { CanSeek: true, DurationMs: > 0 } st)
        {
            _seeking = true;
            _seekSliderRect = h.Bounds;
            _seekPackage = st.Package;
            _seekTitle = st.Title;
            StopSeekTimer();
            int pct = UiPrimitives.ValueSliderValueFromX(h.Bounds, e.X);
            _seekPositionMs = (long)Math.Round(st.DurationMs * (pct / 100.0));
        }
        Invalidate();
    }

    protected override void OnPointerUp(UiPointerEventArgs e)
    {
        var hit = _hit.HitTest(e.X, e.Y);
        if (e.Button != UiMouseButton.Left) return;
        var app = _pressApp;
        var device = _pressDevice;
        var windowsApp = _pressWindowsApp;
        var windowsPeer = _windowsPeer;
        string? airId = _pressAirPlayId;
        if (_dragIcon != null)
        {
            var (screenX, screenY) = DipToScreenPx(e.X, e.Y);
            var dropFlags = app != null && device != null ? ComputeDropFlags(device, app) : default;
            bool? shared = _panel?.UpdatePhoneDrop(screenX, screenY, airPlay: airId != null, sharedOnly: device?.IsApp == true,
                windows: windowsApp != null, windowsSystem: windowsApp?.DeviceAudio == true,
                requestConsent: dropFlags.RequestConsent,
                appDynamicDual: dropFlags.AppDynamicDual,
                appAuthorized: dropFlags.AppAuthorized);
            PhoneDropAction? dropAction = _panel?.ActivePhoneDropAction;
            bool returnToPhone = OverReturnTarget(screenX, screenY);
            bool outside = !CrossDeviceDragHost.ContainsScreenPoint(this, screenX, screenY) && !CrossDeviceDragHost.ContainsScreenPoint(_panel, screenX, screenY);
            CancelAppDrag();
            if (windowsApp != null)
            {
                if (windowsPeer != null && shared is { } mode) _ = ReceiveWindowsDropAsync(windowsPeer, windowsApp, mode);
            }
            else if (airId != null && _host.HasAirPlay && _host.AirPlay.Source is { } air && air.Id == airId)
            {
                if (shared.HasValue)
                    _ = RouteExternalAppAsync(new AudioAppInfo { ProcessId = 0, ExternalSourceId = air.Id }, AudioService.SystemDefaultDeviceId);
                else if (outside) _host.AirPlay.ShowMirror();
            }
            else if (device != null && app != null && AndroidDeviceIdentity.SameTransport(device, _activeDevice) && (shared.HasValue || outside || returnToPhone))
                _ = CrossDeviceDragHost.FinishAndroidDropAsync(_host, device, app, shared, screenX, screenY, returnToPhone, appDropAction: dropAction);
            return;
        }
        CancelAppDrag();
        if (device != null && !AndroidDeviceIdentity.SameTransport(device, _activeDevice)) { _hit.ActiveId = null; return; }
        if (_seeking)
        {
            _hit.ActiveId = null;
            _ = CommitMediaSeekAsync();
            Invalidate();
            return;
        }
        if (_scroll.Dragging) { _scroll.EndDrag(); Invalidate(); return; }
        string? active = _hit.ActiveId;
        _hit.ActiveId = null;

        if (hit is null || hit.Value.Id != active) { Invalidate(); return; }

        if (hit.Value.Id.StartsWith(AppPrefix, StringComparison.Ordinal))
        {
            string pkg = hit.Value.Id[AppPrefix.Length..];
            _selectedPackage = pkg;
            if (device != null) HandleAppCardPrimaryClick(device, pkg);
            Invalidate();
            return;
        }
        ActivateFocused(hit.Value, e);
    }

    protected override UiHitMap InputMap => _hit;

    protected override bool ActivateFocused(UiHitItem item, UiPointerEventArgs e)
    {
        if (_linkSelected && HandleLinkPanelAction(item.Id, item.Bounds)) return true;

        switch (item.Id)
        {
            case "companion.prev":
            case "companion.play":
            case "companion.next":
                if (_mediaClient is { } client && _mediaCts is { } media)
                {
                    string command = item.Id == "companion.prev" ? "previous" : item.Id == "companion.play" ? "toggle" : "next";
                    _ = RunCompanionCommand(() => client.SendAsync(command, media.Token));
                }
                break;
            case "companion.search" when HasPhoneLibrary:
                StartInlineEdit("companion.search", item.Bounds, _searchText, t =>
                {
                    _searchText = t;
                    if (!string.IsNullOrWhiteSpace(t)) EnsureCatalogLoadedForSearch();
                    Invalidate();
                }, (t, _) => { _searchText = t; Invalidate(); });
                break;
            case "companion.manage" when HasPhoneLibrary:
                OpenPhoneManagementDeepLink();
                break;
            case "companion.sharing.cancel":
                if (_activeDevice is { } cancelDev)
                    _ = RunCompanionCommand(() => _host.Phone.CancelSharingRequestAsync(cancelDev, _host.Phone.Lifetime));
                else
                    _host.Phone.DismissSharingState(_host.Phone.Store.Profile.Id);
                break;
            case "companion.sharing.dismiss":
                _host.Phone.DismissSharingState(_host.Phone.Store.Profile.Id);
                Invalidate();
                break;
            case "companion.sharing.retry":
                if (_activeDevice is { } retryDev && _host.Phone.GetSharingState(_host.Phone.Store.Profile.Id) is { } failedState)
                {
                    var sharer = _host.Phone.Connections.ForFeature(retryDev, PhoneFeature.SharingRequest);
                    if (sharer != null)
                        _ = SendSharingRequestWithFeedbackAsync(sharer, failedState.Screen, failedState.Targets, failedState.TargetLabel);
                }
                break;
            case "companion.status.dismiss":
                _dropStatusMessage = null;
                Invalidate();
                break;
            case "companion.capture.stop":
                if (_activeDevice is { } stopDev && _host.Phone.FindActiveAppCapture(stopDev) is { } liveCapture)
                    _ = RunCompanionCommand(() => _host.Phone.Sources.RemoveAsync(liveCapture.Id));
                break;
            case "companion.refresh":
                if (PhoneAppPresentation.NeedsRepair(_host.Phone.Store.Profile, _activeDevice))
                {
                    var repairProfile = _host.Phone.Store.Profile;
                    Hide();
                    _onDeactivatedCheck?.Invoke();
                    if (repairProfile.LastDevice?.IsApp == true) _host.OpenPhoneManagement(null, false);
                    else _host.OpenPhoneRepair(repairProfile.Id);
                }
                else
                {
                    _ = RefreshConnectionAsync();
                }
                break;
            case "companion.device":
            case "companion.signal":
                OpenDeviceSwitcher(item.Bounds);
                break;
            default:
                if (HandleRowQuickAction(item.Id)) break;
                if (item.Id.StartsWith(AppPrefix, StringComparison.Ordinal) && _activeDevice is { } device)
                {
                    _selectedPackage = item.Id[AppPrefix.Length..];
                    HandleAppCardPrimaryClick(device, _selectedPackage);
                    Invalidate();
                }
                break;
        }
        return true;
    }

    protected override void OnMouseWheel(float xDip, float yDip, float delta, bool horizontal)
    {
        if (_scroll.OnWheel(delta)) Invalidate();
    }

    protected override bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        if (vk == 9) CancelKeyboardSeek();
        if (!ctrl && !alt && vk is 0x25 or 0x27 or 0x24 or 0x23 or 0x21 or 0x22 &&
            _hit.TryGetFocus(out var item, out _) && item.Id == "companion.seek" &&
            _mediaState is { CanSeek: true, DurationMs: > 0 } state && (!_seeking || _seekKey != 0))
        {
            if (!_seeking)
            {
                _seeking = true;
                _seekPackage = state.Package;
                _seekTitle = state.Title;
                _seekPositionMs = state.CurrentPositionMs;
                StopSeekTimer();
            }
            _seekKey = vk;
            _seekPositionMs = Math.Clamp(vk switch
            {
                0x24 => 0d, 0x23 => state.DurationMs,
                0x25 => _seekPositionMs - 100d, 0x27 => _seekPositionMs + 100d,
                0x21 => _seekPositionMs + 1000d, _ => _seekPositionMs - 1000d
            }, 0d, state.DurationMs);
            Invalidate();
            return true;
        }
        if (vk == 0x1B)
        {
            if (_dragIcon != null) { ReleasePointerCapture(); return true; }
            if (_seeking)
            {
                _seeking = false;
                _seekKey = 0;
                UpdateSeekTimer();
                Invalidate();
                return true;
            }
            if (_inlineEdit.IsOpen) { _inlineEdit.Close(false, false); return true; }
            _closePanel();
            _onDeactivatedCheck?.Invoke();
            return true;
        }
        return false;
    }

    protected override bool OnKeyUp(int vk)
    {
        if (vk != _seekKey || _seekKey == 0) return false;
        _seekKey = 0;
        _ = CommitMediaSeekAsync();
        return true;
    }

    private void CancelKeyboardSeek()
    {
        if (_seekKey == 0) return;
        _seekKey = 0;
        _seeking = false;
        UpdateSeekTimer();
        if (IsVisible) Invalidate();
    }

    protected override void OnFocusLost() => CancelKeyboardSeek();

    protected override void OnActivated(bool active)
    {
#if SONICROUTE_HOLIDAYS
        _windowActive = active;
        RefreshFrameCadence();
#endif
        if (!active) CancelKeyboardSeek();
        if (!active && !HasOpenModal) _onDeactivatedCheck?.Invoke();
    }

    private async Task CommitMediaSeekAsync()
    {
        if (!_seeking) return;
        _seeking = false;
        long target = (long)Math.Round(_seekPositionMs);
        var state = _mediaState;
        var client = _mediaClient;
        var cts = _mediaCts;
        UpdateSeekTimer();
        if (state?.CanSeek != true || client == null || cts == null || cts.IsCancellationRequested
            || state.Package != _seekPackage || state.Title != _seekTitle) return;
        await RunCompanionCommand(() => client.SeekAsync(state.Package, target, cts.Token), () =>
        {
            if (!ReferenceEquals(_mediaCts, cts) || !ReferenceEquals(_mediaState, state)) return;
            _mediaState = state with { PositionMs = target, ReceivedTimestamp = Stopwatch.GetTimestamp() };
            UpdateSeekTimer();
        }).ConfigureAwait(false);
    }

    private void SetAccessibleSeek(string id, double seconds)
    {
        if (_seeking || _mediaState is not { CanSeek: true, DurationMs: > 0 } state) return;
        _seeking = true;
        _seekPackage = state.Package;
        _seekTitle = state.Title;
        _seekPositionMs = Math.Clamp(seconds * 1000, 0, state.DurationMs);
        _ = CommitMediaSeekAsync();
    }

    private async Task RefreshConnectionAsync()
    {
        if (_connectionRefresh != null) return;
        ClearVisibleApps();
        _appIcons.Clear();
        CancelOpeningReconnect();
        var phone = _host.Phone;
        var selected = phone.Store.Profile;
        var mediaAtClick = _mediaWatch;
        var refresh = CancellationTokenSource.CreateLinkedTokenSource(phone.Lifetime);
        _connectionRefresh = refresh;
        _refreshError = null;
        Invalidate();
        string? error = null;
        try
        {
            await phone.ReconnectSelectedDeviceAsync(refresh.Token).ConfigureAwait(false);
            refresh.Token.ThrowIfCancellationRequested();
            var current = phone.Store.Profile;
            if (current.Id != selected.Id || current.QuickPanelApps.Count == 0 || current.LastDevice == null ||
                phone.Connections.ForFeature(current.LastDevice, PhoneFeature.Catalog) is not { } device) return;
            using var read = CancellationTokenSource.CreateLinkedTokenSource(refresh.Token, phone.Connections.OperationToken(device));
            var apps = await phone.Operations.AppsAsync(device, read.Token, current.QuickPanelApps.Select(a => a.Package).ToArray()).ConfigureAwait(false);
            read.Token.ThrowIfCancellationRequested();
            if (phone.Store.Profile.Id == current.Id && phone.Connections.IsCurrent(device) &&
                Equals(phone.Connections.ForFeature(current.LastDevice, PhoneFeature.Catalog), device))
                phone.Store.UpdateMetadata(device, apps);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            ExceptionDiagnostics.Record("PhoneCompanion.Refresh", ex);
            error = PhonePreview.TranslateError(ex);
        }
        finally
        {
            if (!_host.TryPost(() =>
            {
                refresh.Dispose();
                if (!ReferenceEquals(_connectionRefresh, refresh)) return;
                _connectionRefresh = null;
                if (!IsVisible || _linkSelected || phone.Store.Profile.Id != selected.Id) return;
                RefreshData();
                _refreshError = error;
                // A failed media session can leave a healthy ADB device online. An
                // explicit refresh retries that ended session, preserving any live one.
                if (ReferenceEquals(_mediaWatch, mediaAtClick) && mediaAtClick is { IsCompleted: true } && _activeDevice != null)
                    RestartMediaWatch(_activeDevice);
            })) refresh.Dispose();
        }
    }

    private void CancelConnectionRefresh()
    {
        _connectionRefresh?.Cancel();
        _connectionRefresh = null;
        _refreshError = null;
    }

    private void OpenPhoneManagementDeepLink()
    {
        var profile = _host.Phone.Store.Profile;
        string? profileId = _linkSelected || profile.LastDevice == null ? null : profile.Id;
        Hide();
        _onDeactivatedCheck?.Invoke();
        _host.OpenPhoneManagement(profileId, _linkSelected);
    }

    private void DrawReturnOverlay(D2dTarget g, UiRect bounds, bool hovered, bool airPlay, bool windows = false)
    {
        g.FillRoundedRect(bounds, 8f, hovered ? _theme.Overlay : _theme.SurfaceBg);
        g.DrawRoundedRect(bounds, 8f, _theme.Accent, 2f);
        g.DrawText(L10n.T(windows ? "WindowsLink.Return" : airPlay ? "Phone.AirPlayDropExit" : "Phone.ReturnToPhoneTitle"),
            new UiRect(bounds.X + 8f, bounds.CenterY - 21f, bounds.Width - 16f, 20f), _theme.TextPrimary, 13f, 600, UiTextAlign.Center);
        g.DrawText(L10n.T(windows ? "WindowsLink.ReturnDesc" : airPlay ? "Phone.AirPlayDropExitDesc" : "Phone.ReturnToPhoneDesc"),
            new UiRect(bounds.X + 8f, bounds.CenterY + 5f, bounds.Width - 16f, 34f), _theme.TextSecondary, 11f, 400,
            UiTextAlign.Center, UiVertAlign.Top, wrap: true);
    }

    private bool OverReturnTarget(int x, int y)
    {
        if (!IsPanelOpen || _windowsSelected != null || _linkSelected) return false;
        var (localX, localY) = ScreenToDip(x, y);
        return ComputeDropAreaRect(WidthDip, HeightDip, false).Contains(localX, localY);
    }

    private void CancelAppDrag()
    {
        _pressApp = null;
        _pressDevice = null;
        _pressAirPlayId = null;
        _pressWindowsApp = null;
        if (_dragIcon == null) return;
        _dragIcon.Dispose();
        _dragIcon = null;
        _panel?.ClearPhoneDrop();
        _returnHovered = false;
        if (IsVisible) Invalidate();
    }

    private (bool RequestConsent, bool AppDynamicDual, bool AppAuthorized) ComputeDropFlags(AndroidDevice device, AndroidApp app)
    {
        var phone = _host.Phone;
        bool isApp = device.IsApp;
        var captureDev = phone.Connections.ForFeature(device, PhoneFeature.Capture, app.Package);
        bool requestConsent = captureDev == null && phone.Connections.ForFeature(device, PhoneFeature.SharingRequest) != null;
        if (!isApp || requestConsent) return (requestConsent, false, false);
        var active = phone.FindActiveAppCapture(device);
        var perm = phone.Operations.AppCapture(device);
        var liveTargets = phone.EffectiveAppCaptureTargets(device);
        bool dynamicDual = !app.IsDeviceAudio && active != null && perm?.SupportsDynamicTargets == true
            && liveTargets is { DeviceMedia: false } && !liveTargets.ContainsApp(app.Package);
        return (false, dynamicDual, perm != null);
    }

    private bool CanImmediateCapture(AndroidDevice device, string package) =>
        _host.Phone.Connections.IsCurrent(device) && _host.Phone.Connections.ForFeature(device, PhoneFeature.Capture, package) != null;

    private AndroidApp? GetDraggableApp(AndroidDevice device, string package)
    {
        var phone = _host.Phone;
        if (!phone.Connections.IsCurrent(device)) return null;
        if (phone.Connections.ForFeature(device, PhoneFeature.Capture, package) == null && !phone.CanRequestPhoneSharing(device))
            return null;
        var app = GetVisibleApps().FirstOrDefault(a => a.Package == package);
        return app == null ? null : _appIcons.Resolve(_catalogDevice, app);
    }

    private static bool IsAppPendingConsent(PhoneSharingRequestState? state, AndroidApp app)
    {
        if (state == null || !state.IsPending || state.Screen) return false;
        if (state.Targets == null || state.Targets.DeviceMedia) return app.IsDeviceAudio;
        return !app.IsDeviceAudio && state.Targets.ContainsApp(app.Package);
    }

    private bool IsRowOrActionHovered(string package)
    {
        string? hovered = _hit.Hovered?.Id;
        if (hovered == null) return false;
        return hovered == AppPrefix + package
            || hovered == RowPlayPrefix + package
            || hovered == RowAddPrefix + package
            || hovered == RowStopPrefix + package
            || hovered == RowRemovePrefix + package
            || hovered == RowCancelPrefix + package
            || hovered == RowPinPrefix + package;
    }

    private void HandleAppCardPrimaryClick(AndroidDevice device, string package)
    {
        var phone = _host.Phone;
        if (!phone.Connections.IsCurrent(device)) return;
        var app = GetVisibleApps().FirstOrDefault(a => a.Package == package);
        if (app == null) return;
        app = _appIcons.Resolve(_catalogDevice, app);
        if (IsAppPendingConsent(phone.GetSharingState(phone.Store.Profile.Id), app)) return;
        if (IsAppCaptured(device, app))
        {
            _dropStatusMessage = L10n.T("Phone.AlreadyListeningHint");
            Invalidate();
            return;
        }
        if (CanImmediateCapture(device, package))
        {
            _dropStatusMessage = null;
            _ = CrossDeviceDragHost.FinishAndroidDropAsync(_host, device, app, true, 0, 0,
                appDropAction: device.IsApp ? PhoneDropAction.AppReplace : null);
        }
        else
        {
            RequestPackageConsent(device, package);
        }
    }

    private bool HandleRowQuickAction(string id)
    {
        var device = _activeDevice;
        if (device == null) return false;
        var phone = _host.Phone;

        if (id.StartsWith(RowPlayPrefix, StringComparison.Ordinal))
        {
            string pkg = id[RowPlayPrefix.Length..];
            HandleAppCardPrimaryClick(device, pkg);
            return true;
        }
        if (id.StartsWith(RowAddPrefix, StringComparison.Ordinal))
        {
            string pkg = id[RowAddPrefix.Length..];
            var app = GetDraggableApp(device, pkg);
            if (app != null)
                _ = CrossDeviceDragHost.FinishAndroidDropAsync(_host, device, app, true, 0, 0, appDropAction: PhoneDropAction.AppAdd);
            return true;
        }
        if (id.StartsWith(RowStopPrefix, StringComparison.Ordinal))
        {
            string pkg = id[RowStopPrefix.Length..];
            if (device.IsApp && phone.FindActiveAppCapture(device) is { } activeApp)
                _ = RunCompanionCommand(() => phone.Sources.RemoveAsync(activeApp.Id));
            else
                _ = RunCompanionCommand(() => phone.ReturnAndroidToPhoneAsync(device, pkg));
            return true;
        }
        if (id.StartsWith(RowRemovePrefix, StringComparison.Ordinal))
        {
            string pkg = id[RowRemovePrefix.Length..];
            if (device.IsApp)
                _ = RunCompanionCommand(async () =>
                    await phone.SetAppCaptureTargetsAsync(device, SrapCaptureTargets.ForApps([pkg]), "remove", phone.Lifetime).ConfigureAwait(false));
            return true;
        }
        if (id.StartsWith(RowCancelPrefix, StringComparison.Ordinal))
        {
            _ = RunCompanionCommand(() => phone.CancelSharingRequestAsync(device, phone.Lifetime));
            return true;
        }
        if (id.StartsWith(RowPinPrefix, StringComparison.Ordinal))
        {
            string pkg = id[RowPinPrefix.Length..];
            var match = _catalogSearchApps?.FirstOrDefault(a => a.Package == pkg);
            if (match != null && phone.Connections.IsCurrent(device))
            {
                phone.Store.Retain(_appIcons.Resolve(_catalogDevice, match));
                ClearVisibleApps();
                Invalidate();
            }
            return true;
        }
        return false;
    }

    private void RequestPackageConsent(AndroidDevice device, string package)
    {
        var phone = _host.Phone;
        if (!phone.Connections.IsCurrent(device) || phone.Connections.ForFeature(device, PhoneFeature.Capture, package) != null) return;
        var app = phone.Connections.ForFeature(device, PhoneFeature.SharingRequest);
        if (app == null)
        {
            _dropStatusMessage = L10n.T("Phone.SrapCaptureGrant");
            Invalidate();
            return;
        }
        var targets = package == AndroidApp.DeviceAudioPackage
            ? SrapCaptureTargets.WholeDevice
            : SrapCaptureTargets.ForApps([package]);
        string label = package == AndroidApp.DeviceAudioPackage
            ? phone.Store.GetProfileDisplayName(phone.Store.Profile)
            : GetVisibleApps().FirstOrDefault(a => a.Package == package)?.Name ?? package;
        _ = SendSharingRequestWithFeedbackAsync(app, screen: false, targets, label);
    }

    private async Task SendSharingRequestWithFeedbackAsync(AndroidDevice appDevice, bool screen, SrapCaptureTargets? targets, string targetLabel)
    {
        var phone = _host.Phone;
        string? profileId = phone.Store.FindProfile(appDevice)?.Id;
        string? error = null;
        try
        {
            await phone.RequestPhoneSharingAsync(appDevice, screen, phone.Lifetime, targets).ConfigureAwait(false);
        }
        catch (SrapException srap) when (srap.Code == "busy")
        {
            error = L10n.T("Phone.SharingBusy");
            phone.RecordSharingError(profileId, appDevice, screen, targets, error);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            ExceptionDiagnostics.Record("PhoneCompanion.SharingRequest", ex);
            error = PhonePreview.TranslateError(ex);
            phone.RecordSharingError(profileId, appDevice, screen, targets, error);
        }
        _host.TryPost(() =>
        {
            if (error != null)
            {
                _host.PublishOsd(L10n.T("Phone.AudioWindowTitle"), error, success: false);
            }
            else
            {
                _dropStatusMessage = null;
                string notice = screen
                    ? L10n.T("Phone.WaitPhoneScreenSharing")
                    : string.Format(L10n.T("Phone.WaitPhoneSharingFormat"), targetLabel);
                _host.PublishOsd(L10n.T("Phone.AudioWindowTitle"), notice, success: true);
            }
            UpdateSeekTimer();
            if (IsVisible) Invalidate();
        });
    }

    private void EnsureCatalogLoadedForSearch()
    {
        var device = _catalogDevice;
        if (device == null || !_host.Phone.Operations.CanListApps(device)) return;
        long epoch = _host.Phone.Operations.AppCatalogRevision(device);
        if (_catalogSearchApps != null && ReferenceEquals(_catalogSearchDevice, device) && _catalogSearchEpoch == epoch) return;
        if (_catalogSearchLoading && ReferenceEquals(_catalogSearchDevice, device)) return;

        ResetCatalogSearch();
        _catalogSearchDevice = device;
        _catalogSearchEpoch = epoch;
        _catalogSearchLoading = true;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_host.Phone.Lifetime, _host.Phone.Connections.OperationToken(device));
        _catalogSearchCts = cts;
        _ = LoadCatalogForSearchAsync(device, epoch, cts);
    }

    private async Task LoadCatalogForSearchAsync(AndroidDevice device, long epoch, CancellationTokenSource cts)
    {
        AndroidApp[]? loaded = null;
        try
        {
            var rows = await _host.Phone.Operations.AppsAsync(device, cts.Token).ConfigureAwait(false);
            loaded = rows.ToArray();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ExceptionDiagnostics.Record("PhoneCompanion.CatalogSearch", ex); }
        finally
        {
            if (!_host.TryPost(() =>
            {
                cts.Dispose();
                if (!ReferenceEquals(_catalogSearchCts, cts)) return;
                _catalogSearchCts = null;
                _catalogSearchLoading = false;
                if (ReferenceEquals(_catalogDevice, device) && _host.Phone.Operations.AppCatalogRevision(device) == epoch)
                {
                    _catalogSearchApps = loaded ?? [];
                    ClearVisibleApps();
                    if (IsVisible) Invalidate();
                }
            })) cts.Dispose();
        }
    }

    private void ResetCatalogSearch()
    {
        var cts = _catalogSearchCts;
        _catalogSearchCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        _catalogSearchLoading = false;
        _catalogSearchApps = null;
        _catalogSearchDevice = null;
        _catalogSearchEpoch = 0;
        _catalogOnlyPackages.Clear();
    }

    private void ShowAppRowContextMenu(AndroidDevice device, string package, float xDip, float yDip)
    {
        var phone = _host.Phone;
        var channels = phone.Connections.Get(device);
        var appDevice = channels.App;
        if (appDevice == null) return;
        var perm = phone.Operations.AppCapture(appDevice);
        if (perm?.SupportsDynamicTargets != true && !phone.CanRequestPhoneSharing(appDevice)) return;

        var active = phone.FindActiveAppCapture(appDevice);
        var liveTargets = phone.EffectiveAppCaptureTargets(appDevice);
        bool isDeviceAudio = package == AndroidApp.DeviceAudioPackage;
        var items = new List<UiMenuItem>();

        void RunTargets(SrapCaptureTargets nextTargets, string action)
        {
            _ = RunCompanionCommand(async () =>
            {
                var (_, waiting) = await phone.SetAppCaptureTargetsAsync(appDevice, nextTargets, action, phone.Lifetime).ConfigureAwait(false);
                if (waiting)
                    _host.TryPost(() => { _dropStatusMessage = null; UpdateSeekTimer(); Invalidate(); });
            });
        }

        if (isDeviceAudio)
        {
            items.Add(new UiMenuItem
            {
                Text = L10n.T("Phone.CaptureAllAudio"),
                Icon = UiIcon.Phone,
                Checked = active != null && liveTargets?.DeviceMedia == true,
                Click = () => RunTargets(SrapCaptureTargets.WholeDevice, "replace")
            });
        }
        else
        {
            var singleTarget = SrapCaptureTargets.ForApps([package]);
            bool inActiveSet = active != null && liveTargets?.ContainsApp(package) == true;
            if (inActiveSet)
            {
                items.Add(new UiMenuItem
                {
                    Text = L10n.T("Phone.CaptureRemoveApp"),
                    Click = () => RunTargets(singleTarget, "remove")
                });
                if (liveTargets!.AppKeys.Count > 1)
                {
                    items.Add(new UiMenuItem
                    {
                        Text = L10n.T("Phone.CaptureOnlyApp"),
                        Click = () => RunTargets(singleTarget, "replace")
                    });
                }
            }
            else
            {
                if (active != null && perm?.SupportsDynamicTargets == true && liveTargets is { DeviceMedia: false })
                {
                    items.Add(new UiMenuItem
                    {
                        Text = L10n.T("Phone.CaptureAddApp"),
                        Click = () => RunTargets(singleTarget, "add")
                    });
                }
                items.Add(new UiMenuItem
                {
                    Text = L10n.T("Phone.CaptureOnlyApp"),
                    Icon = UiIcon.Headphones,
                    Click = () => RunTargets(singleTarget, "replace")
                });
            }
            if (active != null && liveTargets?.DeviceMedia != true)
            {
                items.Add(UiMenuItem.Separator());
                items.Add(new UiMenuItem
                {
                    Text = L10n.T("Phone.CaptureAllAudio"),
                    Icon = UiIcon.Phone,
                    Click = () => RunTargets(SrapCaptureTargets.WholeDevice, "replace")
                });
            }
        }

        if (active != null)
        {
            items.Add(UiMenuItem.Separator());
            items.Add(new UiMenuItem
            {
                Text = L10n.T("Phone.SrapCaptureStop"),
                Icon = UiIcon.Pause,
                Click = () => _ = RunCompanionCommand(() => phone.Sources.RemoveAsync(active.Id))
            });
        }

        if (items.Count == 0) return;
        CloseContextMenu();
        var (sx, sy) = DipToScreenPx(xDip, yDip);
        var menu = PopupMenuWindow.ShowAtCursor(_theme, items, Handle, sx, sy);
        _contextMenu = menu;
        menu.Closed += () =>
        {
            if (ReferenceEquals(_contextMenu, menu)) _contextMenu = null;
            _onDeactivatedCheck?.Invoke();
        };
    }

    private void CloseContextMenu()
    {
        if (_contextMenu is { } menu)
        {
            _contextMenu = null;
            if (!menu.IsDisposed) menu.CloseWindow();
        }
    }

    private bool IsAppCaptured(AndroidDevice? device, AndroidApp app)
    {
        if (device == null) return false;
        var active = _host.Phone.FindActiveAppCapture(device);
        if (active != null)
        {
            var targets = _host.Phone.EffectiveAppCaptureTargets(device) ?? active.CaptureTargets;
            if (targets == null) return active.App.Package == app.Package;
            return app.IsDeviceAudio ? targets.DeviceMedia : targets.ContainsApp(app.Package);
        }
        return _host.Phone.Sources.Sources.Any(s =>
            AndroidDeviceIdentity.Matches(s.Device, device)
            && s.Session.State.State is CaptureState.Starting or CaptureState.Receiving
            && s.App.Package == app.Package);
    }

    private AndroidApp[] GetVisibleApps()
    {
        var phone = _host.Phone;
        var profile = phone.Store.Profile;
        var device = _activeDevice;
        bool adb = HasPhoneLibrary;
        if (profile.LastDevice == null) return [];
        var pinned = adb ? profile.QuickPanelApps : null;
        string? query = adb ? _searchText.Trim() : null;
        var sources = phone.Sources.Sources;
        var grantPermission = _capturePermission;
        var activeTargets = device == null ? null : phone.EffectiveAppCaptureTargets(device);
        int catalogCount = _catalogSearchApps?.Length ?? -1;
        var grant = (grantPermission?.LocalSourceKey ?? "") + "|" + (grantPermission?.SupportsDynamicTargets == true ? "dyn" : "std") +
            "|" + (activeTargets == null ? "" : activeTargets.DeviceMedia ? "dev" : string.Join(",", activeTargets.AppKeys)) +
            "|" + catalogCount;
        if (ReferenceEquals(_visibleDevice, device) && ReferenceEquals(_visibleSources, sources)
            && ReferenceEquals(_visibleMedia, _mediaState) && _visibleGrant == grant &&
            ReferenceEquals(_visiblePinned, pinned) && _visibleQuery == query) return _visibleApps;

        _catalogOnlyPackages.Clear();
        var apps = new Dictionary<string, AndroidApp>(StringComparer.Ordinal);
        if (profile.LastDevice is { IsApp: false } || grantPermission != null || (device != null && phone.CanRequestPhoneSharing(device)))
            apps.Add(AndroidApp.DeviceAudioPackage, AndroidApp.DeviceAudio);
        if (pinned != null)
            foreach (var app in pinned) apps[app.Package] = app;
        void AddPackage(string? package, string? hintLabel = null)
        {
            if (string.IsNullOrEmpty(package) || apps.ContainsKey(package)) return;
            apps.Add(package, phone.ResolveKnownAppMetadata(device, package, hintLabel));
        }
        foreach (var source in sources)
        {
            if (device == null || !AndroidDeviceIdentity.Matches(source.Device, device) || source.Session.State.State == CaptureState.Failed)
                continue;
            if (source.CaptureTargets is { DeviceMedia: false } multi)
            {
                foreach (string pkg in multi.AppKeys) AddPackage(pkg);
            }
            else if (!apps.ContainsKey(source.App.Package))
            {
                apps[source.App.Package] = source.App;
            }
        }
        AddPackage(grantPermission?.LocalSourceKey, grantPermission?.Label);
        if (_mediaState is { } media)
        {
            if (media.Playing) AddPackage(media.Package);
            foreach (var package in media.PlayingPackages) AddPackage(package);
        }

        AndroidApp[] result;
        if (string.IsNullOrEmpty(query))
        {
            result = apps.Values.ToArray();
        }
        else
        {
            string phoneDisplayName = phone.Store.GetProfileDisplayName(profile);
            var matched = new List<AndroidApp>();
            foreach (var app in apps.Values)
            {
                string displayName = app.IsDeviceAudio ? phoneDisplayName : app.Name;
                if (displayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    app.Package.Contains(query, StringComparison.OrdinalIgnoreCase))
                    matched.Add(app);
            }
            if (_catalogSearchApps is { Length: > 0 } catalog)
            {
                int addedCatalog = 0;
                foreach (var candidate in catalog)
                {
                    if (apps.ContainsKey(candidate.Package)) continue;
                    if (!candidate.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) &&
                        !candidate.Package.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                    matched.Add(candidate);
                    _catalogOnlyPackages.Add(candidate.Package);
                    if (++addedCatalog >= 25) break;
                }
            }
            result = matched.ToArray();
        }

        _visibleDevice = device;
        _visibleSources = sources;
        _visibleMedia = _mediaState;
        _visibleGrant = grant;
        _visiblePinned = pinned;
        _visibleQuery = query;
        return _visibleApps = result;
    }

    private void ClearVisibleApps()
    {
        _visibleDevice = null;
        _visiblePinned = null;
        _visibleQuery = null;
        _visibleSources = null;
        _visibleMedia = null;
        _visibleGrant = null;
        _visibleApps = [];
    }


    private bool IsAppCurrentlyPlaying(AndroidApp app) => _mediaState is { } state &&
        (app.IsDeviceAudio ? state.Playing || state.PlayingPackages.Count > 0
            : (state.Playing && state.Package == app.Package) || state.PlayingPackages.Contains(app.Package));

    private void OpenDeviceSwitcher(UiRect anchor)
    {
        var phone = _host.Phone;
        var choices = new List<ComboChoice>();
        foreach (var p in phone.Store.Profiles)
        {
            if (p.LastDevice == null) continue;
            choices.Add(new(p.Id, phone.Store.GetProfileDisplayName(p)));
        }
        foreach (var peer in _host.Windows?.Devices ?? [])
            if (peer.Connected || peer.Id == _windowsSelected)
                choices.Add(new(WindowsChoice + peer.Id, peer.Name, WindowsLinkUi.DeviceIcon));

        choices.Add(new(LinkChoiceKey, L10n.T("Phone.LinkHub"), UiIcon.Link));

        string selected = _windowsSelected != null ? WindowsChoice + _windowsSelected
            : _linkSelected ? LinkChoiceKey : phone.Store.Profile.Id;
        ShowCombo(anchor, choices, selected, picked => SelectDevice(picked.Key));
    }

    private void SelectDevice(string key)
    {
        CancelConnectionRefresh();
        CancelOpeningReconnect();
        _windowsSelected = key.StartsWith(WindowsChoice, StringComparison.Ordinal) ? key[WindowsChoice.Length..] : null;
        _linkSelected = key == LinkChoiceKey;
        if (_windowsSelected == null && !_linkSelected)
            _host.Phone.Store.SelectProfile(key);
        ++_commandVersion;
        _dropStatusMessage = null;
        _scroll.Offset = 0f;
        RefreshData();
    }

    protected override bool ConsumeMouseActivationClick(int mouseMessage)
    {
        if (mouseMessage is not (0x0201 or 0x0203) || _comboPopup is not { IsDisposed: false, IsVisible: true } popup
            || ViewNative.GetCursorPos(out var cursor) == 0) return false;
        var (x, y) = ScreenToDip(cursor.X, cursor.Y);
        if (!popup.Anchor.Contains(x, y)) return false;
        popup.RequestClose();
        return true;
    }

    private void ShowCombo(UiRect anchorDip, IReadOnlyList<ComboChoice> choices, string selectedKey, Action<ComboChoice> onSelected)
    {
        CloseCombo();
        _comboPopup = ComboPopupWindow.ShowFor(_theme, this, anchorDip, choices, selectedKey, picked =>
        {
            _comboPopup = null;
            onSelected(picked);
        });
        _comboPopup.Closed += OnComboClosed;
        if (IsVisible) Invalidate();
    }

    private void OnComboClosed()
    {
        if (_comboPopup != null) _comboPopup.Closed -= OnComboClosed;
        _comboPopup = null;
        if (IsVisible) Invalidate();
        _onDeactivatedCheck?.Invoke();
    }

    private void CloseCombo()
    {
        if (_comboPopup != null) _comboPopup.Closed -= OnComboClosed;
        ComboPopupWindow.Close(ref _comboPopup);
    }

    protected override InlineEditHost ActiveEditor => _inlineEdit;

    private void StartInlineEdit(string tag, UiRect rectDip, string text, Action<string>? onChanged, Action<string, bool> onCommitted, int maxLength = 0)
    {
        _inlineEdit.Close(commit: true, viaEnter: false);
        _inlineChanged = onChanged;
        _inlineCommitted = onCommitted;
        _inlineEdit.Open(this, tag, text, rectDip, 11.5f, _theme.SurfaceBg, _theme.TextPrimary,
            maxLength: maxLength, minWidthPx: 20, minHeightPx: 18);
        Invalidate();
    }

    private bool TryGetArtwork(byte[]? png, out byte[] bgra, out int w, out int h, out int ver)
    {
        if (png is null || png.Length == 0)
        {
            _lastArtPng = null;
            _artBgra = null;
            bgra = Array.Empty<byte>(); w = h = ver = 0;
            return false;
        }
        if (ReferenceEquals(png, _lastArtPng))
        {
            if (_artBgra != null)
            {
                bgra = _artBgra; w = _artW; h = _artH; ver = _artVer;
                return true;
            }
            bgra = Array.Empty<byte>(); w = h = ver = 0;
            return false;
        }
        _lastArtPng = png;
        _artBgra = null;
        int gen = Interlocked.Increment(ref _artGen);
        _ = Task.Run(() =>
        {
            if (!UiBitmap.TryDecodePng(png, 96, out byte[] pixels, out int pw, out int ph))
                return;
            _host.TryPost(() =>
            {
                if (IsVisible && Volatile.Read(ref _artGen) == gen && ReferenceEquals(_lastArtPng, png))
                {
                    _artBgra = pixels;
                    _artW = pw;
                    _artH = ph;
                    _artVer++;
                    Invalidate();
                }
            });
        });

        bgra = Array.Empty<byte>(); w = h = ver = 0;
        return false;
    }

    private static string FormatMediaTime(double milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"mm\:ss");
    }

}
#endif
