#if SONICROUTE_PHONE
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using QRCoder;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Native.Graphics;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

/// <summary>
/// Device configuration and Android / AirPlay connection page.
/// </summary>
internal sealed partial class PhoneDevicePageView : IViewPage, IViewDockPage, IViewAnimationPatch
{
    private const string PinnedAppGrip = "phone.order:";
    private const string StreamPresetGamingId = "phone.stream.preset.gaming";
    private readonly IViewHostActions _actions;
    private readonly UiScrollState _scroll = new();
    private readonly UiScrollState _fileScroll = new();
    private readonly UiVerticalReorder<string> _pinnedOrder = new();
    private string? _pinnedOrderProfile;
    private readonly ReceiveDirectorySettings _pcReceiveFolder;
    private UiHitMap _hit = new();
    private readonly AirPlayReceiverViewControl _airPlay;

    private readonly PhoneAppIconCache _appIcons;

    private bool _active;
    private bool _showConnection;
    private bool _airPlayConnectionChoice;
    private bool _busy;
    private (string ProfileId, DeviceConnectionState State)? _phoneConnectionAction;
    private CancellationTokenSource? _operation;
    private Task _qrTask = Task.CompletedTask;
    private string? _statusMessage;
    private bool _statusError;
    private (string Label, Action Click)? _statusAction;

    // Connection view state
    private enum AdbConnectionTab { Qr, Code, Direct }
    private AdbConnectionTab _adbTab = AdbConnectionTab.Qr;
    private int _externalStatusQueued;
    private string _pairAddress = "";
    private string _pairCode = "";
    private enum AdbPairStage { Idle, Discovering, Pairing, Connecting, Failed, Cancelled, Connected }
    private AdbPairStage _pairStage;
    private long _snapshotTime;
    private bool SnapshotCurrent => _snapshotTime != 0 && Environment.TickCount64 - _snapshotTime < 5000;
    private bool PairInProgress => _pairStage is AdbPairStage.Pairing or AdbPairStage.Connecting;
    private bool _pairAddressAutoFilled;
    private string? _pairAddressNotice;
    private string? _repairTargetProfileId;
    private IReadOnlyList<AndroidMdnsService> _pairingServices = [];
    private AndroidMdnsService? _pairChoice;
    private IReadOnlySet<string>? _knownConnectAddresses;
    private CancellationTokenSource? _pairingWatchCts;
    private string _connectAddress = "";
    private (PhonePreview.PairingRequest Request, AndroidPairingResult Result)? _pairedConnection;
    private bool CanUseStatusAction => !_busy || _pairStage == AdbPairStage.Connecting;
    private IReadOnlyList<AndroidSavedConnection> _savedConnections = [];
    private AndroidSavedConnection? _savedChoice;
    private AndroidDevice[] _restorableUsb = [];
    private CancellationTokenSource? _searchSaved;

    private string? _manualSearchAddress;
    private string? _savedSearchStatus;
    private byte[]? _qrBgra;
    private int _qrSizePx;
    private int _qrVersion;
    private bool _qrRetry;
    private string? _qrErrorMessage;
    private CancellationTokenSource? _qrCts;

    // Connected view state
    private AndroidDevice? _activeDevice;
    private CancellationTokenSource? _catalogCts;
    private IReadOnlyList<AndroidApp> _catalogApps = Array.Empty<AndroidApp>();
    private string _appSearch = "";

    // Inline edit & slider drag state
    private UiRect _renameRect;

    // File transfer & remote browser state
    private string _remoteFolder = AndroidFileTransfer.Downloads;
    private IReadOnlyList<AndroidStorageFile> _remoteFiles = Array.Empty<AndroidStorageFile>();
    private readonly HashSet<string> _selectedRemoteFiles = new(StringComparer.Ordinal);

    private bool _showFileBrowser;
    private bool _choosingPhoneFolder;
    private bool _remoteLoading;
    private string? _remoteError;
    private CancellationTokenSource? _remoteListCts;
    private UiRect _fileBrowserListRect;

    // Streaming codec/fps/bitrate settings state
    private static readonly UiNumericRange AudioBitRateRange = new(AndroidStreamSettings.MinAudioBitRate,
        AndroidStreamSettings.MaxAudioBitRate, 1000, 1000, "Kbps", [64000, 128000, 192000, 256000, 320000, 512000, 96000]);
    private static readonly UiNumericRange VideoBitRateRange = new(AndroidStreamSettings.MinVideoBitRate,
        AndroidStreamSettings.MaxVideoBitRate, 1000000, 100000, "Mbps",
        [4000000, 16000000, 24000000, 32000000, 50000000, 1000000, 8000000, 12000000, 6000000]);
    private static readonly UiNumericRange VideoFpsRange = new(AndroidStreamSettings.MinVideoFps,
        AndroidStreamSettings.MaxVideoFps, 1, 1, "fps", [15, 30, 60, 120, 24]);
    private AndroidStreamSettings _streamSettings = AndroidStreamSettings.Default;
    private string? _streamDeviceKey;
    private bool _appStream;
    private bool _appHevc = true;
    private int _appBitRateMax = AndroidStreamSettings.AppMaxBitRate;
    private int _appFpsMax = AndroidStreamSettings.MaxVideoFps;
    private AndroidEncoderCatalog? _streamEncoders;
    private CancellationTokenSource? _encoderCts;
    private string? _encoderError;
    private bool? _windowsHevcAvailable;
    private bool _hevcLoadStarted;
    private bool _streamAdvancedExpanded;
    private string? _lastOpusAudioDecoder;
    private string? _lastAvcVideoDecoder;

    private bool IsConnectionPage => _showConnection;
    private bool AndroidConnectionVisible => _active && IsConnectionPage && SelectedPlatformTab == 0;
    private bool _pauseWirelessPairing;
    private bool CanAcceptSavedSearch => AndroidConnectionVisible && _adbTab == AdbConnectionTab.Direct && !_pauseWirelessPairing;
    private bool CanWatchPairingCode => AndroidConnectionVisible && _adbTab == AdbConnectionTab.Code && !_pauseWirelessPairing;
    private bool CanShowQr => AndroidConnectionVisible && _adbTab == AdbConnectionTab.Qr && !_pauseWirelessPairing;
    private bool HasPairingInput => AndroidWirelessConnection.NormalizeEndpoint(_pairAddress) != null
        && AndroidWirelessConnection.NormalizePairingCode(_pairCode) != null;
    private string? PairNotice => PairInProgress ? null
        : _pairAddress.Length > 0 && AndroidWirelessConnection.NormalizeEndpoint(_pairAddress) == null ? L10n.T("Phone.Err.InvalidAddress")
        : _pairCode.Length > 0 && AndroidWirelessConnection.NormalizePairingCode(_pairCode) == null ? L10n.T("Phone.Err.InvalidPairCode")
        : _pairStage == AdbPairStage.Discovering ? L10n.T("Phone.SrapFinding") : _pairAddressNotice;
    private bool UseHevc => _streamSettings.VideoDecoder == AndroidStreamSettings.WindowsHevcDecoder;
    public bool NeedsContentAnimationTick => _pinnedOrder.NeedsScrollTick(_scroll, _visibleDeviceRect)
        || IsBluetoothPage && _bluetoothSwitch.Running;
    public bool NeedsAnimationTick => NeedsContentAnimationTick || Dock.NeedsAnimationTick;

    public bool TickAnimation(long now, float elapsedSeconds) =>
        _pinnedOrder.TickScroll(_scroll, _visibleDeviceRect, elapsedSeconds) | Dock.TickAnimation(now)
        | (IsBluetoothPage && _bluetoothSwitch.Advance(now));

    public void OnFocusLost()
    {
        if (Dock.ResetHover()) _actions.Invalidate();
    }
    internal PhoneDevicePageView(IViewHostActions actions)
    {
        _actions = actions;
        Dock = new UiDockRail(DeviceProfilePrefix, actions.Invalidate);
        _appIcons = new PhoneAppIconCache(actions.Host, 96, actions.Invalidate);
        _pcReceiveFolder = new ReceiveDirectorySettings(Path.Combine(actions.Host.DataDirectory, "android-file-receive-folder.txt"));
        _airPlay = new AirPlayReceiverViewControl(actions, "phonepage.airplay");
        _windowsHevcAvailable = MediaFoundationH264Decoder.CachedSupportsHevc;
        _hevcLoadStarted = _windowsHevcAvailable != null;
    }

    internal void ShowConnectionPage(bool airPlay = false) => SwitchSection(connection: true, airPlay: airPlay);

    internal void ShowAdbRepairPage(string? targetProfileId = null)
    {
        if (AndroidConnectionVisible)
        {
            CancelViewOperation();
            StopPairingWatch();
            ClearPairingSnapshot();
        }
        if (_active) _actions.CloseInlineEdit(commit: false);
        _pairAddress = "";
        _adbTab = AdbConnectionTab.Code;
        SwitchSection(connection: true, airPlay: false);
        _repairTargetProfileId = targetProfileId;
        if (_active)
        {
            UpdateQrPairing();
            _actions.Invalidate();
        }
    }

    internal void ShowConfigurationPage(string? profileId = null) => SwitchSection(connection: false, profileId: profileId);

    private AndroidDevice? SelectedDeviceForTools => !IsConnectionPage && _actions.Host.Phone.Store.Profile.LastDevice is { } last
        ? _actions.Host.Phone.Connections.Get(last).Device ?? last : null;

    private AndroidDevice? _catalogDevice;
    private AndroidManagedConnection? _channels;
    private bool CurrentCatalog(AndroidDevice device) => !IsConnectionPage && Equals(_catalogDevice, device) &&
        _actions.Host.Phone.Connections.IsCurrent(device);
    private bool AdbToolsSelected => !IsConnectionPage && (_activeDevice ?? _actions.Host.Phone.Store.Profile.LastDevice) is { IsApp: false };

    private bool CurrentAdb(AndroidDevice device) => AdbToolsSelected && !device.IsApp &&
        AndroidDeviceIdentity.SameTransport(_activeDevice, device) && _actions.Host.Phone.IsSelectedAdbAttachment(device);

    private void SwitchSection(bool connection, bool airPlay = false, string? profileId = null, bool windows = false,
        string? windowsId = null, bool bluetooth = false)
    {
        var store = _actions.Host.Phone.Store;
        bool switchProfile = profileId != null && store.Profile.Id != profileId;
        if (_showConnection == connection && _airPlayConnectionChoice == airPlay && !switchProfile &&
            _windowsConnectionChoice == windows && _windowsConfigId == windowsId && _bluetoothConnectionChoice == bluetooth) return;

        bool wasConnection = IsConnectionPage;
        int previousPlatform = SelectedPlatformTab;
        OnCaptureLost();
        CancelViewOperation();
        if (_active)
        {
            _actions.CloseInlineEdit(commit: false);
            _actions.ClosePopups();
        }
        CloseRelayEditor();
        CloseCatalog();
        CloseAndroidPicker();
        _showConnection = connection;
        _airPlayConnectionChoice = airPlay;
        _windowsConnectionChoice = windows;
        _bluetoothConnectionChoice = bluetooth;
        _windowsConfigId = windowsId;
        _bluetoothSwitch.Set(_actions.Host.Bluetooth?.Enabled == true ? 1f : 0f);
        _textSwitches.Clear();
        if (_active && IsBluetoothPage) _actions.Host.Bluetooth?.QueueDiscovery();
        UpdateNavigationSelection(wasConnection, previousPlatform);
        if (_active) RefreshWindowsFiles();
        _appCandidates = [];
        _appSearchComplete = false;
        if (switchProfile) store.SelectProfile(profileId!);
        _scroll.Offset = 0f;
        CancelEncoderRead();
        if (_active)
        {
            RefreshData();
            if (AndroidConnectionVisible) SearchAppCandidates();
        }
    }

    public void OnActivated()
    {
        if (_active) return;
        _active = true;
        _textSwitches.Clear();
        var phone = _actions.Host.Phone;
        phone.Changed += OnPhoneChanged;
        _actions.Host.AirPlay.Changed += OnExternalStatusChanged;
        if (_actions.Host.Bluetooth is { } bt)
            bt.DevicesChanged += OnExternalStatusChanged;
        if (_actions.Host.Windows is { } link)
        {
            link.DevicesChanged += OnWindowsDevicesChanged;
            link.Files.Changed += OnWindowsDevicesChanged;
            link.Files.Transfers.Changed += OnWindowsTransferChanged;
        }
        RefreshWindowsFiles();

        phone.StartTracking();

        if (IsBluetoothPage)
        {
            _bluetoothSwitch.Set(_actions.Host.Bluetooth?.Enabled == true ? 1f : 0f);
            _actions.Host.Bluetooth?.QueueDiscovery();
        }
        if (!IsWindowsPage && phone.Discovery.CurrentDevices == null && (IsConnectionPage ? AndroidConnectionVisible : phone.Store.Profile.LastDevice?.IsApp == true))
            _ = phone.RefreshAsync();
        RefreshData();
        if (AndroidConnectionVisible) SearchAppCandidates();
    }

    public void OnDeactivated()
    {
        _shareDrives = null;
        if (!_active) return;
        _active = false;
        ResetNavigationSelection();
        _textSwitches.Clear();
        CancelViewOperation();
        _actions.CloseInlineEdit(commit: false);
        CloseRelayEditor();
        OnCaptureLost();
        var phone = _actions.Host.Phone;
        phone.Changed -= OnPhoneChanged;
        _actions.Host.AirPlay.Changed -= OnExternalStatusChanged;
        if (_actions.Host.Bluetooth is { } bt)
            bt.DevicesChanged -= OnExternalStatusChanged;
        if (_actions.Host.Windows is { } link)
        {
            link.DevicesChanged -= OnWindowsDevicesChanged;
            link.Files.Changed -= OnWindowsDevicesChanged;
            link.Files.Transfers.Changed -= OnWindowsTransferChanged;
        }
        DetachWindowsFiles();
        phone.SetPairingPageVisible(false);
        phone.SetVisibleAdbProfile(null);

        _airPlay.Detach();
        _appIcons.Clear();
        _deviceProfiles = [];
        StopQrPairing();
        StopPairingWatch();
        ClearPairingSnapshot();
        CancelAppDiscovery();
        ResetSavedSearch();
        CancelEncoderRead();
        CloseAndroidPicker();
        CloseCatalog();
    }

    public void OnCaptureLost()
    {
        bool changed = _fileScroll.Dragging || _scroll.Dragging || _pinnedOrder.Pressed;
        FinishPinnedOrder(commit: false);
        _fileScroll.EndDrag();
        Dock.ResetHover();
        _scroll.EndDrag();
        if (changed) _actions.Invalidate();
    }

    public void OnFilesDropped(string[] paths, string? targetId)
    {
        if (IsWindowsPage)
        {
            if (targetId == "phone.sendfile" && _active && !_showFileBrowser) SendWindowsFiles(paths);
            return;
        }
        if (targetId != "phone.sendfile" || !AdbToolsSelected || !_active || _showCatalog || _showFileBrowser || IsConnectionPage || _activeDevice is not { } online || paths.Length == 0) return;
        var phone = _actions.Host.Phone;
        var profile = phone.Store.Profile;
        if (CurrentAdb(online) && phone.Operations.CanWriteFiles(online))
            EnqueueOrStartFiles(online, profile.Id, paths, profile.ReceiveFolder, pullFrom: null);
    }

    public void RefreshData()
    {
        var phone = _actions.Host.Phone;
        var profile = phone.Store.Profile;
        phone.SetVisibleAdbProfile(_active && !IsConnectionPage && !IsWindowsPage && profile.LastDevice is { IsApp: false }
            ? profile.Id : null);
        _deviceProfiles = IsConnectionPage ? [] : phone.Store.Profiles.Where(p => p.LastDevice != null).ToArray();
        if (_pinnedOrder.Pressed && _pinnedOrderProfile != profile.Id) FinishPinnedOrder(commit: false);
        _appIcons.SetProfile(profile.Id);
        var channels = _channels = phone.Connections.Get(profile.LastDevice);
        var online = channels.Adb ?? channels.App;
        var catalog = phone.Connections.ForCurrentChannels(channels, PhoneFeature.Catalog);
        if (!Equals(catalog, _catalogDevice))
        {
            _appIcons.ResetMetadata();
            CloseCatalog();
        }
        _catalogDevice = catalog;
        RefreshSharingStatus(online);
        if (!Equals(online, _activeDevice))
        {
            if (online != null && _activeDevice != null && !AndroidDeviceIdentity.Matches(online, _activeDevice)) _appIcons.Clear();
            if (_active && !IsConnectionPage && _activeDevice?.IsApp != online?.IsApp)
                _actions.ClosePopups();
            FinishPinnedOrder(commit: false);
            CancelEncoderRead();
            _streamDeviceKey = null;
            _activeDevice = online;
            if (!IsWindowsPage) CloseAndroidPicker();
            _catalogApps = Array.Empty<AndroidApp>();
            CloseCatalog();
        }
        var cached = phone.Discovery.CurrentDevices ?? [];
        _restorableUsb = IsConnectionPage ? cached.Where(device => !device.IsWifi && device.State == "device" &&
            phone.Connections.Get(device).Adb == null && !AndroidConnectionManager.IsAmbiguous(device, cached)
            && phone.Store.FindProfile(device)?.ConnectionPolicy != AndroidConnectionPolicy.AppOnly).ToArray() : [];
        var streamingDevice = IsConnectionPage || IsWindowsPage ? null : online ?? profile.LastDevice;
        RefreshStreamingSettings(streamingDevice);
        if (_windowsHevcAvailable == null && MediaFoundationH264Decoder.CachedSupportsHevc is { } cachedHevc)
        {
            _windowsHevcAvailable = cachedHevc;
            _hevcLoadStarted = true;
        }
        if (!_hevcLoadStarted && _active && streamingDevice != null)
        {
            _hevcLoadStarted = true;
            _ = LoadWindowsHevcAsync();
        }
        UpdateQrPairing();
        _actions.Invalidate();
    }

    public void Dispose()
    {
        OnDeactivated();
    }

    private int _refreshQueued;
    private void OnPhoneChanged()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        if (!_actions.Host.TryPost(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (_active) RefreshData();
        })) Interlocked.Exchange(ref _refreshQueued, 0);
    }

    private void OnExternalStatusChanged()
    {
        if (Interlocked.Exchange(ref _externalStatusQueued, 1) != 0) return;
        if (!_actions.Host.TryPost(() =>
        {
            Interlocked.Exchange(ref _externalStatusQueued, 0);
            if (_active && IsConnectionPage) _actions.Invalidate();
        })) Interlocked.Exchange(ref _externalStatusQueued, 0);
    }



    public void Render(D2dTarget g, UiThemePalette t, UiHitMap hit, UiRect contentRect)
    {
        _deviceConnectionButtons.BeginRender();
        _textSwitches.BeginRender();
        _hit = hit;
        _pinnedOrder.ClearRows();
        _windowsProfiles = IsConnectionPage ? [] : _actions.Host.Windows?.Devices ?? [];
        if (_windowsConfigId != null && !_windowsProfiles.Any(peer => peer.Id == _windowsConfigId)) _windowsConfigId = null;
        contentRect = RenderDeviceTabs(g, t, contentRect);
        _deviceDockArea = !IsConnectionPage && (_deviceProfiles.Length != 0 || _windowsProfiles.Length != 0) ? contentRect : default;
        if (!_deviceDockArea.IsEmpty)
            contentRect = contentRect.Deflate(UiDockRail.Width - 3f, 0f, 0f, 0f);
        string? status = IsWindowsPage || IsConnectionPage && (SelectedPlatformTab != 0 || _nearbyPairing != null) ? null : _statusMessage;
        if (!string.IsNullOrEmpty(status))
        {
            float usable = MathF.Max(1f, contentRect.Width - 8f);
            if (_statusAction is { } action)
            {
                float btnW = MathF.Min(usable * 0.42f, MathF.Max(78f, PhoneTextWidth(action.Label, 11.5f, 600) + 22f));
                float textW = MathF.Max(1f, usable - btnW - 10f);
                float textH = PhoneTextHeight(status, textW);
                float rowH = MathF.Max(28f, textH);
                float footerY = contentRect.Bottom - 8f - rowH;
                var textRect = new UiRect(contentRect.X + 4f, footerY + (rowH - textH) * 0.5f, textW, textH);
                g.DrawText(status, textRect, _statusError ? t.Fail : t.TextSecondary, 12f, wrap: true);
                _hit.DescribeText("phone.status", textRect, status);
                var btnRect = new UiRect(contentRect.Right - 4f - btnW, footerY + (rowH - 28f) * 0.5f, btnW, 28f);
                UiPrimitives.DrawAccentButton(g, t, _hit, "phone.status.action", btnRect, action.Label, enabled: CanUseStatusAction, fontSize: 11.5f);
                contentRect = new UiRect(contentRect.X, contentRect.Y, contentRect.Width, MathF.Max(1f, contentRect.Height - rowH - 8f));
            }
            else
            {
                float height = PhoneTextHeight(status, usable);
                var footer = new UiRect(contentRect.X + 4f, contentRect.Bottom - 8f - height, usable, height);
                g.DrawText(status, footer, _statusError ? t.Fail : t.TextSecondary, 12f, wrap: true);
                _hit.DescribeText("phone.status", footer, status);
                contentRect = new UiRect(contentRect.X, contentRect.Y, contentRect.Width, MathF.Max(1f, contentRect.Height - height - 8f));
            }
        }
        _visibleDeviceRect = contentRect;
        if (!IsWindowsPage && !IsConnectionPage && _actions.Host.Phone.Store.Profile.LastDevice == null)
        {
            UiPrimitives.DrawCard(g, t, new UiRect(contentRect.X, contentRect.Y, contentRect.Width, 68f));
            g.DrawText(L10n.T("Phone.DetailConnectPhoneFirst"), new UiRect(contentRect.X + 14f, contentRect.Y, contentRect.Width - 28f, 68f),
                t.TextSecondary, 13f, wrap: true);
            return;
        }
        if (_showCatalog)
        {
            RenderCatalog(g, t, contentRect);
            return;
        }
        _scroll.ViewportHeight = contentRect.Height;

        float viewW = MathF.Max(1f, contentRect.Width - 6f - (_scroll.MaxOffset > 0.5f ? UiMetrics.ScrollBarWidth : 0f));
        float startY = contentRect.Y - _scroll.Offset;

        g.PushClip(contentRect);
        _hit.PushClip(contentRect);
        float endY = IsConnectionPage
            ? RenderConnectionView(g, t, contentRect.X + 2f, startY, viewW)
            : _windowsConfigId == null ? RenderConnectedView(g, t, contentRect.X + 2f, startY, viewW)
            : RenderWindowsDeviceConfiguration(g, t, contentRect.X + 2f, startY, viewW, _windowsProfiles.First(peer => peer.Id == _windowsConfigId));
        _hit.PopClip();
        g.PopClip();

        bool hadScroll = _scroll.MaxOffset > 0.5f;
        float oldOffset = _scroll.Offset;
        _scroll.ContentHeight = MathF.Max(0f, endY - startY);
        _scroll.Clamp();
        bool targetChanged = _pinnedOrder.Retarget(_scroll, _visibleDeviceRect);
        if (targetChanged || hadScroll != (_scroll.MaxOffset > 0.5f) || oldOffset != _scroll.Offset) _actions.Invalidate();
        _scroll.Draw(g, t, _hit, "phone.scroll", contentRect);
    }

    private const float DeviceCardGap = 10f;
    private const float DeviceCardPadding = 12f;
    private const float DeviceCardRadius = 12f;
    private const float DeviceControlHeight = 28f;
    private const float DeviceHeadingSize = 14f;

    private float RenderDeviceHeader(D2dTarget g, UiThemePalette t, float x, float y, float w, string name, AndroidDevice? online)
    {
        var phone = _actions.Host.Phone;
        var profile = phone.Store.Profile;
        var card = new UiRect(x, y, w, 64f);
        UiPrimitives.DrawCard(g, t, card, DeviceCardRadius);
        var iconBox = new UiRect(x + DeviceCardPadding, y + 13f, 38f, 38f);
        g.FillRoundedRect(iconBox, 8f, t.Overlay);
        g.DrawIcon(UiIcon.Phone, iconBox.Deflate(7f), t.TextSecondary, 1.6f);

        bool needsRepair = PhoneAppPresentation.NeedsRepair(profile, online);
        string repairLabel = L10n.T("Phone.SrapPairAgain");
        string connectTooltip = L10n.T(needsRepair ? "Phone.SrapPairAgain" : "Phone.Reconnect");
        var more = new UiRect(card.Right - DeviceCardPadding - 28f, card.CenterY - DeviceControlHeight / 2f, 28f, DeviceControlHeight);
        float repairW = MathF.Min(w * 0.36f, MathF.Max(78f, PhoneTextWidth(repairLabel, 11.5f, 600) + 20f));
        var primary = needsRepair
            ? new UiRect(more.X - DeviceConnectionButtons.Gap - repairW, card.CenterY - DeviceControlHeight / 2f, repairW, DeviceControlHeight)
            : DeviceConnectionButtons.AlignRight(more.X - DeviceConnectionButtons.Gap, card.CenterY);
        float nameX = iconBox.Right + 10f;
        float? appActions = online != null ? RenderMediaHeaderActions(g, t, more, nameX, online) : null;
        float nameAreaW = MathF.Max(1f, (appActions ?? primary.X) - nameX - 12f);
        bool editing = _actions.ActiveInlineEditTag == "phone.rename.box";
        _renameRect = new UiRect(nameX, y + 9f, MathF.Max(1f, nameAreaW - 30f), 26f);
        if (editing)
            UiPrimitives.DrawTextBox(g, t, _hit, "phone.rename.box", _renameRect, name, focused: true, fontSize: 16f);
        else
            g.DrawText(name, _renameRect, t.TextPrimary, 16f, 600);
        float renameX = editing ? _renameRect.Right : nameX + MathF.Min(_renameRect.Width, PhoneTextWidth(name, 16f, 600));
        UiPrimitives.DrawGhostIconButton(g, t, _hit, "phone.rename", new UiRect(renameX + 4f, _renameRect.Y, 26f, 26f),
            UiIcon.Edit, 13f, tooltip: L10n.T("Phone.RenamePhoneAutomation"));

        string connection = PhoneAppPresentation.ConnectionLabel(profile, online, _channels is { Adb: not null, App: not null },
            phone.PendingConnection(profile), phone.GetOfflineHint(profile));
        var dotColor = online != null ? t.Success : needsRepair ? t.Fail : t.TextSecondary;
        g.FillEllipse(nameX + 4f, y + 46f, 3.5f, 3.5f, dotColor);
        g.DrawText(connection, new UiRect(nameX + 14f, y + 37f, MathF.Max(1f, nameAreaW - 14f), 18f),
            needsRepair ? t.Fail : t.TextSecondary, 11.5f);
        _hit.DescribeText("phone.connection.status", new UiRect(nameX, y + 35f, nameAreaW, 22f), name + " · " + connection);

        if (appActions == null)
        {
            if (needsRepair && _phoneConnectionAction?.ProfileId != profile.Id)
            {
                UiPrimitives.DrawAccentButton(g, t, _hit, "phone.repair", primary, repairLabel,
                    enabled: !_busy, fontSize: 11.5f, tooltip: L10n.T("Phone.NeedsRepairHint"));
            }
            else
            {
                var state = _phoneConnectionAction is { } pendingAction && pendingAction.ProfileId == profile.Id
                    ? pendingAction.State
                    : online != null ? DeviceConnectionState.Disconnect : DeviceConnectionState.Connect;
                _deviceConnectionButtons.Draw(g, t, _hit, online == null ? "phone.connect" : "phone.disconnect",
                    primary, state, enabled: !_busy,
                    tooltip: state == DeviceConnectionState.Connect ? connectTooltip : null);
            }
        }
        UiPrimitives.DrawSecondaryButton(g, t, _hit, "phone.more", more, "", enabled: !_busy, icon: UiIcon.More,
            tooltip: L10n.T("Phone.DeviceTools"));
        return card.Bottom + DeviceCardGap;
    }

    private float RenderConnectedView(D2dTarget g, UiThemePalette t, float x, float y, float w)
    {
        var phone = _actions.Host.Phone;
        var profile = phone.Store.Profile;
        var online = _activeDevice;
        var detail = profile.LastDevice;
        y = RenderDeviceHeader(g, t, x, y, w, phone.Store.GetProfileDisplayName(profile), online);
        var device = online ?? detail;
        if (!_active) RefreshStreamingSettings(detail);
        y = RenderStreamingCard(g, t, x, y, w, detail != null);
        y = RenderQuickPanelApps(g, t, x, y, w, phone, profile, _catalogDevice != null);
        if (device?.IsApp == true)
        {
            return RenderDeviceSwitchCard(g, t, x, y, w, "phone.app.smartvolume", L10n.T("Phone.SmartVolumeTitle"),
                L10n.T("Phone.AppSmartVolumeHint"), phone.Store.AppSmartVolumeEnabled, enabled: true);
        }
        y = RenderFileTransferCard(g, t, x, y, w, phone, profile, online);
        return RenderDeviceSwitchCard(g, t, x, y, w, "phone.clipboard", L10n.T("Phone.ClipboardSyncTitle"),
            phone.Clipboard.StatusFor(device), phone.Clipboard.IsEnabled(device), device != null);
    }

    private float RenderDeviceSwitchCard(D2dTarget g, UiThemePalette t, float x, float y, float w,
        string id, string title, string description, bool isOn, bool enabled)
    {
        float textWidth = MathF.Max(1f, w - 72f);
        float hintHeight = PhoneTextHeight(description, textWidth, 11.5f);
        var card = new UiRect(x, y, w, MathF.Max(60f, 30f + hintHeight + DeviceCardPadding));
        UiPrimitives.DrawCard(g, t, card, DeviceCardRadius);
        g.DrawText(title, new UiRect(x + DeviceCardPadding, y + 9f, textWidth, 20f),
            t.TextPrimary, DeviceHeadingSize, 600);
        g.DrawText(description, new UiRect(x + DeviceCardPadding, y + 30f, textWidth, hintHeight), t.TextSecondary, 11.5f, wrap: true);
        var toggle = new UiRect(card.Right - DeviceCardPadding - 36f, card.CenterY - 12f, 36f, 24f);
        UiPrimitives.DrawSwitch(g, t, _hit, id, toggle, isOn, enabled);
        _hit.DescribeControl(id, toggle, title, UiAccessibleRole.CheckBox, isOn, enabled);
        return card.Bottom + DeviceCardGap;
    }

    private float RenderQuickPanelApps(D2dTarget g, UiThemePalette t, float x, float y, float w,
        PhonePreview phone, AndroidPhoneProfile profile, bool online)
    {
        var apps = profile.RetainedApps;
        float lx = x + DeviceCardPadding;
        float lw = w - 2f * DeviceCardPadding;
        float right = lx + lw;
        string pinHint = L10n.T("Phone.PinDesc");
        float pinHintH = PhoneTextHeight(pinHint, lw, 11f);
        float ly = y + DeviceCardPadding;
        float hintY = ly + DeviceControlHeight + 3f;
        float headerY = hintY + pinHintH + 7f;
        const float libRowH = 36f, columnHeaderH = 22f;
        float bodyY = headerY + (apps.Count == 0 ? 0f : columnHeaderH);
        string emptyHint = L10n.T("Phone.RetainedEmptyHint");
        float emptyHintH = apps.Count == 0 ? MathF.Max(22f, PhoneTextHeight(emptyHint, lw, 11.5f)) : 0f;
        var libCard = new UiRect(x, y, w, bodyY - y + (apps.Count == 0 ? emptyHintH + 4f : apps.Count * libRowH) + 8f);
        UiPrimitives.DrawCard(g, t, libCard, DeviceCardRadius);

        string addLabel = L10n.T("Phone.AddAppsShort");
        float addWidth = MathF.Min(lw * 0.46f, UiPrimitives.MeasureSecondaryButtonWidth(addLabel, 12f, hasIcon: true));
        var addRect = new UiRect(right - addWidth, ly, addWidth, DeviceControlHeight);
        string title = L10n.T("Phone.QuickPanelAppsTitle");
        string count = string.Format(L10n.T("Phone.RetainedCountFormat"), apps.Count);
        float titleW = PhoneTextWidth(title, DeviceHeadingSize, 600);
        float titleArea = MathF.Max(40f, addRect.X - lx - 10f);
        if (titleW + 10f + PhoneTextWidth(count, 11f) <= titleArea)
        {
            g.DrawText(count, new UiRect(lx + titleW + 10f, ly, titleArea - titleW - 10f, DeviceControlHeight), t.TextSecondary, 11f);
            titleArea = titleW + 2f;
        }
        var titleRect = new UiRect(lx, ly, titleArea, DeviceControlHeight);
        g.DrawText(title, titleRect, t.TextPrimary, DeviceHeadingSize, 600);
        if (titleW > titleArea) _hit.Add("phone.retained.title.tip", titleRect, UiCursorKind.Arrow, $"{title} ({count})");
        UiPrimitives.DrawSecondaryButton(g, t, _hit, "phone.addapps", addRect, addLabel, enabled: online && !_busy,
            fontSize: 12f, icon: UiIcon.Plus, tooltip: addLabel);
        g.DrawText(pinHint, new UiRect(lx, hintY, lw, pinHintH), t.TextSecondary, 11f, wrap: true);

        if (apps.Count == 0)
        {
            g.DrawText(emptyHint, new UiRect(lx, bodyY, lw, emptyHintH), t.TextSecondary, 11.5f, wrap: true);
            return libCard.Bottom + DeviceCardGap;
        }

        string smartLabel = L10n.T("Phone.SmartVolumeTitle");
        string pinLabel = L10n.T("Phone.AppPinColumn");
        float smartW = MathF.Max(68f, PhoneTextWidth(smartLabel, 11f, 600) + 16f);
        float pinW = MathF.Max(48f, PhoneTextWidth(pinLabel, 11f, 600) + 16f);
        float smartX = right - smartW;
        float pinX = smartX - pinW;
        float pinCenter = pinX + pinW / 2f;
        float smartCenter = smartX + smartW / 2f;
        float textX = lx + 38f;
        float textW = MathF.Max(1f, pinX - textX - 8f);

        g.DrawText(L10n.T("Nav.Apps"), new UiRect(textX, headerY, textW, columnHeaderH), t.TextSecondary, 11f, 600);
        g.DrawText(pinLabel, new UiRect(pinX, headerY, pinW, columnHeaderH), t.TextSecondary, 11f, 600, UiTextAlign.Center);
        g.DrawText(smartLabel, new UiRect(smartX, headerY, smartW, columnHeaderH), t.TextSecondary, 11f, 600, UiTextAlign.Center);

        for (int i = 0; i < apps.Count; i++)
        {
            var app = apps[i];
            var row = new UiRect(lx, bodyY + i * libRowH, lw, libRowH);
            if (apps.Count > 1) _pinnedOrder.AddRow(app.Package, row, _scroll.Offset);
            if (row.Bottom < _visibleDeviceRect.Y || row.Y >= _visibleDeviceRect.Bottom) continue;
            g.DrawLine(row.X, row.Y, row.Right, row.Y, t.Rule(g), 1f);
            bool dragged = _pinnedOrder.IsSource(app.Package);
            if (dragged)
            {
                var selected = row.Deflate(0f, 2f);
                g.FillRoundedRect(selected, 6f, t.NavHover);
                g.DrawRoundedRect(selected, 6f, t.Accent, 1f);
            }
            _pinnedOrder.DrawInsertionLine(g, t, app.Package, row, gap: 0f);

            var icon = new UiRect(row.X + 4f, row.CenterY - 12f, 24f, 24f);
            if (_appIcons.TryGet(_appIcons.Resolve(_catalogDevice, app), out var pixels, out int iw, out int ih, out int version))
                g.DrawBgraBitmap($"phonepage.icon:{app.Package}", pixels, iw, ih, icon, version: version);
            else
            {
                g.FillRoundedRect(icon, 6f, t.Overlay);
                string initial = string.IsNullOrEmpty(app.Name) ? "♪" : StringInfo.GetNextTextElement(app.Name);
                g.DrawText(initial, icon, t.TextSecondary, 13f, 600, UiTextAlign.Center);
            }

            if (apps.Count > 1)
            {
                string grip = PinnedAppGrip + app.Package;
                var dragArea = new UiRect(row.X, row.Y, pinX - row.X, row.Height);
                _hit.Add(grip, dragArea, UiCursorKind.Hand, L10n.T("Phone.DragAppOrder"));
                if (dragged || _hit.IsHover(grip))
                {
                    var badge = new UiRect(icon.Right - 10f, icon.Bottom - 10f, 13f, 13f);
                    g.FillRoundedRect(badge, 4f, t.SurfaceBg);
                    g.DrawIcon(UiIcon.Grip, badge.Deflate(2f), t.TextPrimary);
                }
            }

            g.DrawText(app.Name, new UiRect(textX, row.Y + 3f, textW, 16f), t.TextPrimary, 12f, 600);
            g.DrawText(PhoneAppPresentation.Description(app), new UiRect(textX, row.Y + 19f, textW, 14f), t.TextSecondary, 10.5f);
            DrawAppPin(g, t, new UiRect(pinCenter - 14f, row.CenterY - 14f, 28f, 28f), app, retained: true, compact: true);
            bool smart = phone.Store.IsSmartVolumeEnabled(profile.LastDevice, app.Package);
            string smartId = $"phone.smart:{app.Package}";
            UiPrimitives.DrawSwitch(g, t, _hit, smartId, new UiRect(smartCenter - 20f, row.CenterY - 12f, 40f, 24f), smart);
            if (_hit.AccessibilityEnabled)
                _hit.Describe(smartId, app.Name + " · " + smartLabel, UiAccessibleRole.CheckBox, smart);
        }

        return libCard.Bottom + DeviceCardGap;
    }

    private bool IsDeviceHevcAvailable() => _appStream ? _appHevc : _streamEncoders?.Hevc is not { Count: 0 };
    private bool IsHevcAvailable() => _windowsHevcAvailable == true && IsDeviceHevcAvailable();
    private bool? GetKnownHevcAvailability() =>
        _windowsHevcAvailable == false || !IsDeviceHevcAvailable() ? false : _windowsHevcAvailable;

    private bool ResolveHevcAvailable()
    {
        if (_windowsHevcAvailable == null)
        {
            _hevcLoadStarted = true;
            _windowsHevcAvailable = MediaFoundationH264Decoder.SupportsHevc;
            if (_active) _actions.Invalidate();
        }
        return IsHevcAvailable();
    }

    private int GamingRate => _appStream && _appBitRateMax < 16_000_000 ? 8_000_000 : 16_000_000;
    private int CinemaRate => _appStream ? _appBitRateMax : 32_000_000;
    private int SaverRate => _appStream ? 4_000_000 : 8_000_000;
    private int PresetFps(int target) => _appStream ? Math.Min(target, _appFpsMax) : target;

    private int GetMatchedStreamPreset(bool? hevcAvailable)
    {
        bool rawPcm = _appStream || _streamSettings.AudioDecoder == AndroidStreamSettings.RawPcmDecoder;
        string latency = _streamSettings.AudioLatencyMode ?? AndroidStreamSettings.LatencyModeBalanced;
        bool hevcMatch = hevcAvailable is not bool known || (known ? UseHevc : !UseHevc);

        if (rawPcm && latency == AndroidStreamSettings.LatencyModeUltraLow
            && _streamSettings.VideoBitRate == GamingRate && _streamSettings.MaxFps == PresetFps(60) && hevcMatch)
            return 0;
        if (rawPcm && latency == AndroidStreamSettings.LatencyModeBalanced
            && _streamSettings.VideoBitRate == CinemaRate && _streamSettings.MaxFps == PresetFps(60) && hevcMatch)
            return 1;
        if ((_appStream || !rawPcm && _streamSettings.AudioBitRate == 128_000) && latency == AndroidStreamSettings.LatencyModeBalanced
            && !UseHevc && _streamSettings.VideoBitRate == SaverRate && _streamSettings.MaxFps == PresetFps(30))
            return 2;
        return 3;
    }

    private static float MeasureStreamChip(string label, string value)
    {
        float labelW = PhoneTextWidth(label, 11.5f, 400);
        float valueW = PhoneTextWidth(value, 12f, 500);
        return 10f + labelW + 5f + valueW + 22f;
    }

    private void DrawStreamChip(D2dTarget g, UiThemePalette t, string id, UiRect rect,
        string label, string value, bool enabled, string? tooltip = null)
    {
        string accessible = $"{label} {value}";
        if (enabled) _hit.Add(id, rect, UiCursorKind.Hand, tooltip ?? accessible);
        _hit.DescribeControl(id, rect, accessible, UiAccessibleRole.ComboBox, null, enabled);

        bool hot = enabled && (_hit.IsHover(id) || _hit.IsActive(id));
        bool focused = enabled && _hit.ShowFocus && _hit.FocusId == id;
        float opacity = enabled ? 1f : 0.5f;
        var bg = hot ? UiColor.Blend(t.SurfaceBg, t.NavHover, 0.5) : t.SurfaceBg;
        g.FillRoundedRect(rect, 7f, bg.WithAlphaFraction(opacity));
        g.DrawRoundedRect(rect, 7f, (hot || focused ? t.Accent : t.Edge(g)).WithAlphaFraction(opacity), 1f);

        float labelW = PhoneTextWidth(label, 11.5f, 400);
        float textX = rect.X + 10f;
        float rightLimit = rect.Right - 20f;
        g.DrawText(label, new UiRect(textX, rect.Y, MathF.Min(labelW, MathF.Max(0f, rightLimit - textX)), rect.Height),
            t.TextSecondary.WithAlphaFraction(opacity), 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);

        float valX = textX + labelW + 5f;
        g.DrawText(value, new UiRect(valX, rect.Y, MathF.Max(0f, rightLimit - valX), rect.Height),
            t.TextPrimary.WithAlphaFraction(opacity), 12f, 500, UiTextAlign.Leading, UiVertAlign.Center);

        float arrowRight = rect.Right - 10f;
        float arrowTop = rect.CenterY - 2f;
        var arrowColor = t.TextSecondary.WithAlphaFraction(opacity);
        g.DrawLine(arrowRight - 7f, arrowTop, arrowRight - 3.5f, arrowTop + 3.5f, arrowColor, 1.5f);
        g.DrawLine(arrowRight - 3.5f, arrowTop + 3.5f, arrowRight, arrowTop, arrowColor, 1.5f);
    }

    private static float LayoutStreamRow(float cx, float cy, float cw, float headerW, float ctrlH, float gap,
        ReadOnlySpan<float> itemWidths, out UiRect headerRect, Span<UiRect> itemRects)
    {
        int count = itemWidths.Length;
        float controlsW = 0f;
        for (int i = 0; i < count; i++) controlsW += itemWidths[i];
        if (count > 1) controlsW += (count - 1) * gap;

        if (headerW + 12f + controlsW <= cw)
        {
            headerRect = new UiRect(cx, cy, headerW, ctrlH);
            float ix = cx + cw - controlsW;
            for (int i = 0; i < count; i++)
            {
                itemRects[i] = new UiRect(ix, cy, itemWidths[i], ctrlH);
                ix += itemWidths[i] + gap;
            }
            return ctrlH;
        }

        headerRect = new UiRect(cx, cy, cw, 20f);
        float rowY = cy + 24f;
        if (controlsW <= cw)
        {
            float ix = cx;
            for (int i = 0; i < count; i++)
            {
                itemRects[i] = new UiRect(ix, rowY, itemWidths[i], ctrlH);
                ix += itemWidths[i] + gap;
            }
            return 24f + ctrlH;
        }

        float fx = cx;
        for (int i = 0; i < count; i++)
        {
            float itemW = MathF.Min(itemWidths[i], cw);
            if (fx > cx && fx + itemW > cx + cw + 0.5f)
            {
                fx = cx;
                rowY += ctrlH + 6f;
            }
            itemRects[i] = new UiRect(fx, rowY, itemW, ctrlH);
            fx += itemW + gap;
        }
        return rowY + ctrlH - cy;
    }

    private float RenderStreamingCard(D2dTarget g, UiThemePalette t, float x, float y, float w, bool enabled)
    {
        const float ctrlH = 28f, gap = 8f, sepPad = 9f, footerH = 28f, drawerPad = 10f;
        const float labelSize = 11.5f, valueSize = 12f;
        float cx = x + DeviceCardPadding;
        float cw = w - 2f * DeviceCardPadding;

        bool rawPcm = _appStream || _streamSettings.AudioDecoder == AndroidStreamSettings.RawPcmDecoder;
        bool opus = enabled && !rawPcm;
        bool? hevcAvailability = GetKnownHevcAvailability();
        string latencyMode = _streamSettings.AudioLatencyMode ?? AndroidStreamSettings.LatencyModeBalanced;
        string? videoEncoder = _appStream ? null : UseHevc ? _streamSettings.HevcEncoder : _streamSettings.VideoEncoder;

        // --- Zone 0: Presets (Plan C header) ---
        string presetTitle = L10n.T("Phone.StreamPresetsTitle");
        string presetVideoCodecTag = (hevcAvailability ?? UseHevc) ? "H.265" : "H.264";
        string pcmLabel = L10n.T("Phone.StreamAudioModeRaw");
        string gamingTip = $"{L10n.T("Phone.StreamPresetGaming")} · {pcmLabel} · {L10n.T("Phone.StreamLatencyUltraLow")} · {presetVideoCodecTag} {VideoBitRateRange.Format(GamingRate)} {PresetFps(60)} fps";
        string cinemaTip = $"{L10n.T("Phone.StreamPresetCinema")} · {pcmLabel} · {L10n.T("Phone.StreamLatencyBalanced")} · {presetVideoCodecTag} {VideoBitRateRange.Format(CinemaRate)} {PresetFps(60)} fps";
        string saverTip = $"{L10n.T("Phone.StreamPresetSaver")} · {(_appStream ? pcmLabel : "Opus 128 Kbps")} · {L10n.T("Phone.StreamLatencyBalanced")} · H.264 {VideoBitRateRange.Format(SaverRate)} {PresetFps(30)} fps";
        ReadOnlySpan<UiTextSegment> presetSegments =
        [
            new(StreamPresetGamingId, L10n.T("Phone.StreamPresetGaming"), true, gamingTip),
            new("phone.stream.preset.cinema", L10n.T("Phone.StreamPresetCinema"), true, cinemaTip),
            new("phone.stream.preset.saver", L10n.T("Phone.StreamPresetSaver"), true, saverTip),
            new("phone.stream.preset.custom", L10n.T("Phone.StreamPresetCustom"), true, L10n.T("Phone.StreamApplyHint"), Interactive: false),
        ];
        Span<float> presetWeights = stackalloc float[4];
        float presetBarW = UiSegmentedSwitch.MeasureTextSegments(presetSegments, presetWeights, 11.5f, 16f, 42f);
        float presetTitleW = PhoneTextWidth(presetTitle, DeviceHeadingSize, 600);
        int activePreset = GetMatchedStreamPreset(hevcAvailability);

        float cy = y + DeviceCardPadding;
        UiRect presetTitleRect, presetBarRect;
        if (presetTitleW + 12f + presetBarW <= cw)
        {
            presetTitleRect = new UiRect(cx, cy, presetTitleW, ctrlH);
            presetBarRect = new UiRect(cx + cw - presetBarW, cy, presetBarW, ctrlH);
            cy += ctrlH;
        }
        else
        {
            presetTitleRect = new UiRect(cx, cy, cw, 20f);
            presetBarRect = new UiRect(cx, cy + 24f, cw, ctrlH);
            cy += 24f + ctrlH;
        }
        float sep0Y = cy + sepPad;
        cy += 2f * sepPad;

        // --- Zone 1: Audio Primary Row ---
        string audioLabel = L10n.T("Phone.StreamAudioLabel");
        float audioHeaderW = 14f + 6f + PhoneTextWidth(audioLabel, 13f, 600);
        ReadOnlySpan<UiTextSegment> audioModeSegments =
        [
            new("phone.stream.audiomode.raw", pcmLabel, true, GetAudioDecoderFullLabel(AndroidStreamSettings.RawPcmDecoder), Interactive: !_appStream),
            new("phone.stream.audiomode.opus", L10n.T("Phone.StreamAudioModeOpus"), true, GetAudioDecoderFullLabel(_lastOpusAudioDecoder ?? AndroidStreamSettings.ConcentusDecoder)),
        ];
        if (_appStream) audioModeSegments = audioModeSegments[..1];
        Span<float> audioModeWeights = stackalloc float[audioModeSegments.Length];
        float audioModeW = UiSegmentedSwitch.MeasureTextSegments(audioModeSegments, audioModeWeights, 11.5f, 16f, 52f);

        string bitrateLabel = L10n.T("Phone.StreamBitRate");
        string audioBrText = AudioBitRateRange.Format(_streamSettings.AudioBitRate);
        float audioBrW = MeasureStreamChip(bitrateLabel, audioBrText);

        string latencyTitle = L10n.T("Phone.StreamAudioLatency");
        ReadOnlySpan<UiTextSegment> latencySegments =
        [
            new("phone.stream.audiolat.ultralow", L10n.T("Phone.StreamLatencyUltraLowShort"), true, $"{latencyTitle} · {L10n.T("Phone.StreamLatencyUltraLow")}"),
            new("phone.stream.audiolat.balanced", L10n.T("Phone.StreamLatencyBalanced"), true, $"{latencyTitle} · {L10n.T("Phone.StreamLatencyBalanced")}"),
            new("phone.stream.audiolat.stable", L10n.T("Phone.StreamLatencyStable"), true, $"{latencyTitle} · {L10n.T("Phone.StreamLatencyStable")}"),
        ];
        Span<float> latencyWeights = stackalloc float[3];
        float latencyW = UiSegmentedSwitch.MeasureTextSegments(latencySegments, latencyWeights, 11.5f, 14f, 38f);
        int activeLatency = latencyMode switch
        {
            AndroidStreamSettings.LatencyModeUltraLow => 0,
            AndroidStreamSettings.LatencyModeStable => 2,
            _ => 1
        };

        int audioControlCount = rawPcm ? 2 : 3;
        Span<float> audioItemWidths = stackalloc float[3];
        Span<UiRect> audioItemRects = stackalloc UiRect[3];
        audioItemWidths[0] = audioModeW;
        if (rawPcm)
        {
            audioItemWidths[1] = latencyW;
        }
        else
        {
            audioItemWidths[1] = audioBrW;
            audioItemWidths[2] = latencyW;
        }
        cy += LayoutStreamRow(cx, cy, cw, audioHeaderW, ctrlH, gap, audioItemWidths[..audioControlCount],
            out var audioHeaderRect, audioItemRects[..audioControlCount]);
        float sep1Y = cy + sepPad;
        cy += 2f * sepPad;

        // --- Zone 2: Video Primary Row ---
        string videoLabel = L10n.T("Phone.StreamVideoLabel");
        float videoHeaderW = 14f + 6f + PhoneTextWidth(videoLabel, 13f, 600);
        string hevcUnavailableTip = _windowsHevcAvailable == false
            ? L10n.T("Phone.StreamDecoderHevcWindowsUnavailable")
            : L10n.T("Phone.StreamDecoderHevcAndroidUnavailable");
        string hevcSegmentTip = hevcAvailability != false
            ? GetVideoDecoderFullLabel(AndroidStreamSettings.WindowsHevcDecoder)
            : hevcUnavailableTip;
        ReadOnlySpan<UiTextSegment> videoCodecSegments =
        [
            new("phone.stream.videocodec.avc", "H.264", true, GetVideoDecoderFullLabel(UseHevc ? _lastAvcVideoDecoder : _streamSettings.VideoDecoder)),
            new("phone.stream.videocodec.hevc", "H.265", hevcAvailability != false || UseHevc, hevcSegmentTip),
        ];
        Span<float> videoCodecWeights = stackalloc float[2];
        float videoCodecW = UiSegmentedSwitch.MeasureTextSegments(videoCodecSegments, videoCodecWeights, 11.5f, 16f, 48f);

        string videoBrText = VideoBitRateRange.Format(_streamSettings.VideoBitRate);
        float videoBrW = MeasureStreamChip(bitrateLabel, videoBrText);
        string fpsLabel = L10n.T("Phone.StreamFps");
        string videoFpsText = VideoFpsRange.Format(_streamSettings.MaxFps);
        float videoFpsW = MeasureStreamChip(fpsLabel, videoFpsText);

        Span<float> videoItemWidths = [videoCodecW, videoBrW, videoFpsW];
        Span<UiRect> videoItemRects = stackalloc UiRect[3];
        cy += LayoutStreamRow(cx, cy, cw, videoHeaderW, ctrlH, gap, videoItemWidths,
            out var videoHeaderRect, videoItemRects);
        float sep2Y = cy + sepPad;
        cy += sepPad + 5f;

        // --- Zone 3: Collapsible Codec Pipeline Footer & Drawer ---
        var footerRect = new UiRect(cx, cy, cw, footerH);
        cy += footerH;

        var videoEncVal = GetEncoderSelectedLabel(videoEncoder);
        var audioEncVal = GetEncoderSelectedLabel(_streamSettings.AudioEncoder);
        var videoDecVal = GetVideoDecoderCompactLabel(_streamSettings.VideoDecoder);
        var audioDecVal = GetAudioDecoderCompactLabel(_streamSettings.AudioDecoder);

        UiRect drawerRect = default;
        UiRect videoGroupTitleRect = default, audioGroupTitleRect = default;
        UiRect videoDecLblRect = default, videoDecCtrlRect = default, videoEncLblRect = default, videoEncCtrlRect = default;
        UiRect audioDecLblRect = default, audioDecCtrlRect = default, audioEncLblRect = default, audioEncCtrlRect = default;
        UiRect rawPcmHintRect = default;
        string rawPcmHint = L10n.T("Phone.StreamRawPcmNoCodecHint");
        string pcDecoderLabel = L10n.T("Phone.StreamPcDecoder");
        string phoneEncoderLabel = L10n.T("Phone.StreamPhoneEncoder");

        if (_streamAdvancedExpanded)
        {
            cy += 8f;
            float dx = cx + drawerPad;
            float dw = MathF.Max(1f, cw - 2f * drawerPad);
            float dy = cy + drawerPad;
            bool sideBySide = dw >= 640f;
            float subLabelH = 16f;
            float groupHeaderH = 18f;

            if (_appStream)
            {
                videoDecLblRect = new UiRect(dx, dy, dw, subLabelH);
                videoDecCtrlRect = new UiRect(dx, dy + subLabelH + 3f, dw, ctrlH);
                drawerRect = new UiRect(cx, cy, cw, videoDecCtrlRect.Bottom - cy + drawerPad);
                cy = drawerRect.Bottom;
            }
            else if (sideBySide)
            {
                const float groupGap = 14f;
                float leftW = (dw - groupGap) * 0.52f;
                float rightW = dw - groupGap - leftW;
                float rx = dx + leftW + groupGap;

                videoGroupTitleRect = new UiRect(dx, dy, leftW, groupHeaderH);
                audioGroupTitleRect = new UiRect(rx, dy, rightW, groupHeaderH);
                float fieldsY = dy + groupHeaderH + 4f;

                float vColW = (leftW - gap) * 0.5f;
                videoDecLblRect = new UiRect(dx, fieldsY, vColW, subLabelH);
                videoDecCtrlRect = new UiRect(dx, fieldsY + subLabelH + 3f, vColW, ctrlH);
                videoEncLblRect = new UiRect(dx + vColW + gap, fieldsY, vColW, subLabelH);
                videoEncCtrlRect = new UiRect(dx + vColW + gap, fieldsY + subLabelH + 3f, vColW, ctrlH);

                float fieldsH = subLabelH + 3f + ctrlH;
                if (rawPcm)
                {
                    float hintH = MathF.Max(fieldsH, PhoneTextHeight(rawPcmHint, rightW - 20f, 11.5f) + 12f);
                    rawPcmHintRect = new UiRect(rx, fieldsY, rightW, hintH);
                    fieldsH = MathF.Max(fieldsH, hintH);
                }
                else
                {
                    float aColW = (rightW - gap) * 0.5f;
                    audioDecLblRect = new UiRect(rx, fieldsY, aColW, subLabelH);
                    audioDecCtrlRect = new UiRect(rx, fieldsY + subLabelH + 3f, aColW, ctrlH);
                    audioEncLblRect = new UiRect(rx + aColW + gap, fieldsY, aColW, subLabelH);
                    audioEncCtrlRect = new UiRect(rx + aColW + gap, fieldsY + subLabelH + 3f, aColW, ctrlH);
                }

                float drawerH = drawerPad + groupHeaderH + 4f + fieldsH + drawerPad;
                drawerRect = new UiRect(cx, cy, cw, drawerH);
                cy += drawerH;
            }
            else
            {
                videoGroupTitleRect = new UiRect(dx, dy, dw, groupHeaderH);
                float vFieldsY = dy + groupHeaderH + 4f;
                float colW = (dw - gap) * 0.5f;
                videoDecLblRect = new UiRect(dx, vFieldsY, colW, subLabelH);
                videoDecCtrlRect = new UiRect(dx, vFieldsY + subLabelH + 3f, colW, ctrlH);
                videoEncLblRect = new UiRect(dx + colW + gap, vFieldsY, colW, subLabelH);
                videoEncCtrlRect = new UiRect(dx + colW + gap, vFieldsY + subLabelH + 3f, colW, ctrlH);

                float aGroupY = vFieldsY + subLabelH + 3f + ctrlH + 10f;
                audioGroupTitleRect = new UiRect(dx, aGroupY, dw, groupHeaderH);
                float aFieldsY = aGroupY + groupHeaderH + 4f;
                float aBottom;
                if (rawPcm)
                {
                    float hintH = MathF.Max(36f, PhoneTextHeight(rawPcmHint, dw - 20f, 11.5f) + 14f);
                    rawPcmHintRect = new UiRect(dx, aFieldsY, dw, hintH);
                    aBottom = rawPcmHintRect.Bottom;
                }
                else
                {
                    audioDecLblRect = new UiRect(dx, aFieldsY, colW, subLabelH);
                    audioDecCtrlRect = new UiRect(dx, aFieldsY + subLabelH + 3f, colW, ctrlH);
                    audioEncLblRect = new UiRect(dx + colW + gap, aFieldsY, colW, subLabelH);
                    audioEncCtrlRect = new UiRect(dx + colW + gap, aFieldsY + subLabelH + 3f, colW, ctrlH);
                    aBottom = audioDecCtrlRect.Bottom;
                }

                float drawerH = aBottom - cy + drawerPad;
                drawerRect = new UiRect(cx, cy, cw, drawerH);
                cy += drawerH;
            }
        }

        float bottomPad = _streamAdvancedExpanded ? DeviceCardPadding : 10f;
        var card = new UiRect(x, y, w, cy - y + bottomPad);
        UiPrimitives.DrawCard(g, t, card, DeviceCardRadius);

        // Draw Zone 0: Presets
        g.DrawText(presetTitle, presetTitleRect, t.TextPrimary, DeviceHeadingSize, 600, UiTextAlign.Leading, UiVertAlign.Center);
        UiSegmentedSwitch.DrawTextSegments(g, t, _hit, presetBarRect, presetSegments, presetWeights, activePreset, enabled, motion: _textSwitches);
        g.DrawLine(cx, sep0Y, cx + cw, sep0Y, t.Rule(g), 1f);

        // Draw Zone 1: Audio Primary Row
        g.DrawIcon(UiIcon.Speaker, new UiRect(audioHeaderRect.X, audioHeaderRect.CenterY - 7f, 14f, 14f), t.Accent, 1.7f);
        g.DrawText(audioLabel, audioHeaderRect.Deflate(20f, 0f, 0f, 0f), t.TextPrimary, 13f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        UiSegmentedSwitch.DrawTextSegments(g, t, _hit, audioItemRects[0], audioModeSegments, audioModeWeights, rawPcm ? 0 : 1, enabled, motion: _textSwitches);
        if (rawPcm)
        {
            UiSegmentedSwitch.DrawTextSegments(g, t, _hit, audioItemRects[1], latencySegments, latencyWeights, activeLatency, enabled, motion: _textSwitches);
        }
        else
        {
            DrawStreamChip(g, t, "phone.stream.audiobr", audioItemRects[1], bitrateLabel, audioBrText, opus,
                $"{audioLabel} · {bitrateLabel} · {audioBrText}");
            UiSegmentedSwitch.DrawTextSegments(g, t, _hit, audioItemRects[2], latencySegments, latencyWeights, activeLatency, enabled, motion: _textSwitches);
        }
        g.DrawLine(cx, sep1Y, cx + cw, sep1Y, t.Rule(g), 1f);

        // Draw Zone 2: Video Primary Row
        g.DrawIcon(UiIcon.Monitor, new UiRect(videoHeaderRect.X, videoHeaderRect.CenterY - 7f, 14f, 14f), t.Accent, 1.7f);
        g.DrawText(videoLabel, videoHeaderRect.Deflate(20f, 0f, 0f, 0f), t.TextPrimary, 13f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        UiSegmentedSwitch.DrawTextSegments(g, t, _hit, videoItemRects[0], videoCodecSegments, videoCodecWeights, UseHevc ? 1 : 0, enabled, motion: _textSwitches);
        DrawStreamChip(g, t, "phone.stream.videobr", videoItemRects[1], bitrateLabel, videoBrText, enabled,
            $"{videoLabel} · {bitrateLabel} · {videoBrText}");
        DrawStreamChip(g, t, "phone.stream.videofps", videoItemRects[2], fpsLabel, videoFpsText, enabled,
            $"{videoLabel} · {fpsLabel} · {videoFpsText}");
        g.DrawLine(cx, sep2Y, cx + cw, sep2Y, t.Rule(g), 1f);

        // Draw Zone 3: Collapsible Codec Pipeline Footer
        const string toggleId = "phone.stream.advanced.toggle";
        string codecLabel = L10n.T("Phone.StreamCodecDetails");
        string toggleText = L10n.T(_streamAdvancedExpanded ? "Phone.StreamCollapse" : "Phone.StreamExpand");
        string audioSummary = rawPcm
            ? L10n.T("Phone.StreamAudioModeRaw")
            : $"Opus ({audioEncVal.Text})";
        bool appAvcFallback = _appStream && UseHevc && (_windowsHevcAvailable == false || !_appHevc);
        string videoSummary = appAvcFallback
            ? $"H.265 → H.264 · {GetVideoDecoderCompactLabel(null).ModeShort}"
            : $"{videoEncVal.Text} → {videoDecVal.ModeShort}";
        string summaryText = $"{audioSummary}  ·  {videoSummary}";
        string footerTip = $"{codecLabel} · {summaryText}";
        if (appAvcFallback) footerTip += " · " + hevcUnavailableTip;
        if (enabled) _hit.Add(toggleId, footerRect, UiCursorKind.Hand, footerTip);
        _hit.DescribeControl(toggleId, footerRect, $"{codecLabel}: {summaryText}", UiAccessibleRole.Button, _streamAdvancedExpanded, enabled);

        float footerOpacity = enabled ? 1f : 0.5f;
        bool footerHot = enabled && (_hit.IsHover(toggleId) || _hit.IsActive(toggleId));
        bool footerFocused = enabled && _hit.ShowFocus && _hit.FocusId == toggleId;
        if (footerHot) g.FillRoundedRect(footerRect, 6f, t.NavHover);
        if (footerFocused) g.DrawRoundedRect(footerRect, 6f, t.Accent, 1f);

        float rightActionW = PhoneTextWidth(toggleText, 11.5f, 500) + 16f;
        float rightActionX = footerRect.Right - rightActionW - 4f;
        g.DrawIcon(UiIcon.Options, new UiRect(footerRect.X + 4f, footerRect.CenterY - 6.5f, 13f, 13f),
            t.TextSecondary.WithAlphaFraction(footerOpacity), 1.6f);
        float codecLabelX = footerRect.X + 23f;
        float codecLabelW = PhoneTextWidth(codecLabel, 12f, 500);
        g.DrawText(codecLabel, new UiRect(codecLabelX, footerRect.Y, MathF.Min(codecLabelW, MathF.Max(0f, rightActionX - codecLabelX - 6f)), footerRect.Height),
            t.TextSecondary.WithAlphaFraction(footerOpacity), 12f, 500, UiTextAlign.Leading, UiVertAlign.Center);

        float summaryX = codecLabelX + codecLabelW + 8f;
        float summaryW = rightActionX - summaryX - 8f;
        if (summaryW > 32f)
        {
            g.DrawText(summaryText, new UiRect(summaryX, footerRect.Y, summaryW, footerRect.Height),
                t.TextSecondary.WithAlphaFraction(0.76f * footerOpacity), 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        }

        var actionColor = t.Accent.WithAlphaFraction(footerOpacity);
        g.DrawText(toggleText, new UiRect(rightActionX, footerRect.Y, rightActionW - 14f, footerRect.Height),
            actionColor, 11.5f, 500, UiTextAlign.Trailing, UiVertAlign.Center);
        g.DrawIcon(_streamAdvancedExpanded ? UiIcon.ChevronUp : UiIcon.ChevronDown,
            new UiRect(footerRect.Right - 15f, footerRect.CenterY - 5.5f, 11f, 11f), actionColor, 1.7f);

        // Draw Expanded Codec Drawer
        if (_streamAdvancedExpanded)
        {
            g.FillRoundedRect(drawerRect, 8f, t.Inset(g).WithAlphaFraction(0.55f));
            g.DrawRoundedRect(drawerRect, 8f, t.Edge(g), 1f);

            if (!_appStream)
                g.DrawText($"{videoLabel} · {codecLabel}", videoGroupTitleRect, t.TextSecondary, 11.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);
            g.DrawText(pcDecoderLabel, videoDecLblRect, t.TextSecondary, labelSize);
            UiPrimitives.DrawComboBox(g, t, _hit, "phone.stream.videodec", videoDecCtrlRect, videoDecVal.Short,
                fontSize: valueSize, enabled: enabled, tooltip: videoDecVal.Full);
            if (_appStream) return card.Bottom + DeviceCardGap;
            g.DrawText(phoneEncoderLabel, videoEncLblRect, t.TextSecondary, labelSize);
            UiPrimitives.DrawComboBox(g, t, _hit, "phone.stream.videoenc", videoEncCtrlRect, videoEncVal.Text,
                fontSize: valueSize, enabled: enabled, tooltip: videoEncVal.Tooltip ?? videoEncVal.Text);

            g.DrawText($"{audioLabel} · {codecLabel}", audioGroupTitleRect, t.TextSecondary, 11.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);
            if (rawPcm)
            {
                g.FillRoundedRect(rawPcmHintRect, 7f, t.Field(g).WithAlphaFraction(0.35f));
                g.DrawRoundedRect(rawPcmHintRect, 7f, t.Edge(g).WithAlphaFraction(0.75f), 1f);
                g.DrawText(rawPcmHint, rawPcmHintRect.Deflate(10f, 6f), t.TextSecondary, 11.5f, 400,
                    UiTextAlign.Leading, UiVertAlign.Center, wrap: true);
            }
            else
            {
                g.DrawText(pcDecoderLabel, audioDecLblRect, t.TextSecondary, labelSize);
                UiPrimitives.DrawComboBox(g, t, _hit, "phone.stream.audiodec", audioDecCtrlRect, audioDecVal.Short,
                    fontSize: valueSize, enabled: enabled, tooltip: audioDecVal.Full);
                g.DrawText(phoneEncoderLabel, audioEncLblRect, t.TextSecondary, labelSize);
                UiPrimitives.DrawComboBox(g, t, _hit, "phone.stream.audioenc", audioEncCtrlRect, audioEncVal.Text,
                    fontSize: valueSize, enabled: opus, tooltip: audioEncVal.Tooltip ?? audioEncVal.Text);
            }
        }

        return card.Bottom + DeviceCardGap;
    }

    private readonly record struct FileCardData(string? Root, bool CanSend, string RemoteFolder, string LocalFolder,
        AndroidFileProgress? Transfer, int Queued = 0, bool Windows = false, bool RemoteDisabled = false);

    private float RenderFileTransferCard(D2dTarget g, UiThemePalette t, float x, float y, float w,
        PhonePreview phone, AndroidPhoneProfile profile, AndroidDevice? online) =>
        RenderFileTransferCard(g, t, x, y, w, new FileCardData(
            online == null ? null : phone.Operations.FileRoot(online), online != null && phone.Operations.CanWriteFiles(online),
            AndroidFolderLabel(profile.ReceiveFolder), _pcReceiveFolder.GetReceiveDirectory(),
            phone.Transfers.Get(profile.Id), phone.QueuedTransferCount(profile.Id)));

    private float RenderFileTransferCard(D2dTarget g, UiThemePalette t, float x, float y, float w, FileCardData files)
    {
        var transfer = files.Transfer;
        int queuedCount = files.Queued;
        var entries = _remoteFiles;

        if (_showFileBrowser)
        {
            const float rowH = 40f;
            float listViewH = Math.Clamp(entries.Count * rowH, 84f, 260f) + 6f;
            float browserCardH = 104f + listViewH;
            var fileCard = new UiRect(x, y, w, browserCardH);
            UiPrimitives.DrawCard(g, t, fileCard, DeviceCardRadius);

            float fx = fileCard.X + DeviceCardPadding;
            float fw = fileCard.Width - 2f * DeviceCardPadding;
            float fy = fileCard.Y + DeviceCardPadding;
            bool windowsSelection = files.Windows && !_choosingPhoneFolder && _remoteFolder.Length != 0;

            bool canUp = files.Root != null && _remoteFolder != files.Root && !_remoteLoading;
            UiPrimitives.DrawSecondaryButton(g, t, _hit, "phone.folderup", new UiRect(fx, fy, 34f, 28f), "..",
                enabled: canUp, fontSize: 12f, tooltip: L10n.T("Phone.AndroidParentFolder"));
            var pathBox = new UiRect(fx + 42f, fy, MathF.Max(40f, fw - (files.Windows ? 112f : 82f)), 28f);
            if (files.Windows) RenderWindowsBrowsePath(g, t, pathBox);
            else g.DrawText(AndroidFolderLabel(_remoteFolder), pathBox, t.TextPrimary, 13f, 600, UiTextAlign.Leading, UiVertAlign.Center);
            UiPrimitives.DrawGhostIconButton(g, t, _hit, "phone.fileclose", new UiRect(fileCard.Right - 40f, fy, 28f, 28f),
                UiIcon.Close, 13f, tooltip: L10n.T("Phone.FileClose"));
            if (files.Windows)
                UiPrimitives.DrawGhostIconButton(g, t, _hit, "phone.filerefresh", new UiRect(fileCard.Right - 71f, fy, 28f, 28f),
                    UiIcon.Refresh, 13f, enabled: files.Root != null, tooltip: L10n.T("Apps.Refresh"));
            fy += 36f;

            var listBox = new UiRect(fx, fy, fw, listViewH);
            _fileBrowserListRect = listBox;
            g.FillRoundedRect(listBox, 8f, t.Field(g));
            g.DrawRoundedRect(listBox, 8f, t.Edge(g), 1f);

            var inner = listBox.Deflate(4f);
            _fileScroll.ViewportHeight = inner.Height;
            _fileScroll.ContentHeight = entries.Count * rowH;
            _fileScroll.Clamp();

            if (_remoteLoading)
            {
                g.DrawText(L10n.T("Phone.ProcessingStatus"), inner, t.TextSecondary, 11.5f, 400, UiTextAlign.Center, UiVertAlign.Center);
            }
            else if (!string.IsNullOrEmpty(_remoteError))
            {
                g.DrawText(_remoteError, inner, t.Fail, 11.5f, 400, UiTextAlign.Center, UiVertAlign.Center, wrap: true);
                _hit.DescribeText("phone.filebrowser.error", inner, _remoteError);
            }
            else if (entries.Count == 0)
            {
                string emptyKey = files.Windows && _remoteFolder.Length == 0
                    ? "WindowsLink.File.RemoteNoSharedFolders"
                    : _choosingPhoneFolder ? "Phone.AndroidNoSubfolders" : "Phone.AndroidEmptyFolder";
                g.DrawText(L10n.T(emptyKey),
                    inner, t.TextSecondary, 11.5f, 400, UiTextAlign.Center, UiVertAlign.Center, wrap: true);
            }
            else
            {
                float rowW = _fileScroll.MaxOffset > 0.5f ? inner.Width - UiMetrics.ScrollBarWidth - 2f : inner.Width;
                g.PushClip(inner);
                _hit.PushClip(inner);
                int first = Math.Max(0, (int)(_fileScroll.Offset / rowH));
                int end = Math.Min(entries.Count, (int)MathF.Ceiling((_fileScroll.Offset + inner.Height) / rowH) + 1);
                for (int i = first; i < end; i++)
                {
                    float ry = inner.Y + i * rowH - _fileScroll.Offset;

                    var f = entries[i];
                    var rowRect = new UiRect(inner.X, ry, rowW, rowH);
                    string fid = $"phone.rfile:{_remoteFolder}/{f.Name}";
                    bool selected = (files.Windows || !f.Directory) && _selectedRemoteFiles.Contains(f.Name);
                    _hit.Add(fid, rowRect, UiCursorKind.Hand, f.Label);
                    if (selected) g.FillRoundedRect(rowRect, 6f, t.NavSelected);
                    else if (_hit.IsHover(fid)) g.FillRoundedRect(rowRect, 6f, t.NavHover);

                    var icon = new UiRect(rowRect.X + 11f, rowRect.CenterY - 8f, 16f, 16f);
                    if (f.Directory) g.DrawIcon(UiIcon.Folder, icon, t.Overlay, filled: true);
                    g.DrawIcon(f.Directory ? UiIcon.Folder : UiIcon.File, icon, f.Directory ? t.TextPrimary : t.TextSecondary, 1.5f);
                    float textLeft = icon.Right + 10f;
                    if (!f.Directory || windowsSelection)
                    {
                        if (windowsSelection)
                        {
                            var cell = new UiRect(rowRect.Right - 33f, rowRect.Y, 30f, rowRect.Height);
                            string selection = "phone.rcheck:" + f.Name;
                            _hit.Add(selection, cell, UiCursorKind.Hand, f.Label);
                            _hit.Describe(selection, f.Label, UiAccessibleRole.CheckBox, selected);
                        }
                        var cbBox = new UiRect(rowRect.Right - 26f, rowRect.CenterY - 7.5f, 15f, 15f);
                        if (selected)
                        {
                            g.FillRoundedRect(cbBox, 4f, t.Accent);
                            g.DrawLine(cbBox.X + 3f, cbBox.Y + 7.5f, cbBox.X + 6.2f, cbBox.Y + 10.6f, t.OnAccent, 1.7f);
                            g.DrawLine(cbBox.X + 6.2f, cbBox.Y + 10.6f, cbBox.X + 11.6f, cbBox.Y + 4.4f, t.OnAccent, 1.7f);
                        }
                        else
                        {
                            g.FillRoundedRect(cbBox, 4f, t.SurfaceBg);
                            g.DrawRoundedRect(cbBox, 4f, t.Border, 1f);
                        }
                    }
                    else g.DrawIcon(UiIcon.ChevronRight, new UiRect(rowRect.Right - 24f, rowRect.CenterY - 7f, 14f, 14f), t.TextSecondary);

                    float rightReserved = f.Directory && !windowsSelection ? 35f : 102f;
                    bool hasDate = files.Windows && f.Modified is > 0 and <= 2650467743999999999L;
                    g.DrawText(f.Label,
                        new UiRect(textLeft, rowRect.Y, MathF.Max(20f, rowRect.Right - rightReserved - textLeft), hasDate ? 22f : rowRect.Height),
                        t.TextPrimary, 13f, 400, UiTextAlign.Leading, UiVertAlign.Center);
                    if (hasDate)
                        g.DrawText(DateTime.FromFileTimeUtc(f.Modified).ToLocalTime().ToString("g"),
                            new UiRect(textLeft, rowRect.Y + 21f, MathF.Max(20f, rowRect.Right - rightReserved - textLeft), 16f),
                            t.TextSecondary, 10.5f);
                    if (!f.Directory)
                        g.DrawText(f.SizeText, new UiRect(rowRect.Right - 99f, rowRect.Y, 64f, rowRect.Height),
                            t.TextSecondary, 11f, 400, UiTextAlign.Trailing, UiVertAlign.Center);
                }
                _hit.PopClip();
                g.PopClip();
                _fileScroll.Draw(g, t, _hit, "phone.filescroll", inner);
            }

            fy = listBox.Bottom + 8f;
            int selCount = _selectedRemoteFiles.Count;
            string actionBase = L10n.T(_choosingPhoneFolder ? "Phone.AndroidUseFolder" : "Phone.AndroidReceiveToPc");
            string actionText = !_choosingPhoneFolder && selCount > 0 ? $"{actionBase} ({selCount})" : actionBase;
            bool canAct = _choosingPhoneFolder ? !files.Windows || _remoteFolder.Length != 0 : selCount > 0;
            bool actionEnabled = !_remoteLoading && _remoteError == null && files.Root != null && canAct;
            bool showMore = files.Windows && _windowsMore;
            string moreText = L10n.T("WindowsLink.File.More");
            float moreW = showMore ? MathF.Min(fw * 0.36f, MathF.Max(92f, PhoneTextWidth(moreText, 11.5f) + 22f)) : 0f;
            float maxActW = MathF.Max(120f, fw - (showMore ? moreW + 8f : 0f));
            float actW = Math.Clamp(PhoneTextWidth(actionText, 11.5f, 600) + 26f, MathF.Min(136f, maxActW), maxActW);
            if (showMore)
                UiPrimitives.DrawSecondaryButton(g, t, _hit, "phone.filemore", new UiRect(fx, fy, moreW, 30f),
                    moreText, enabled: !_remoteLoading && files.Root != null, fontSize: 11.5f, tooltip: moreText);
            UiPrimitives.DrawAccentButton(g, t, _hit, "phone.rfileact", new UiRect(fileCard.Right - 12f - actW, fy, actW, 30f),
                actionText, enabled: actionEnabled, fontSize: 11.5f, tooltip: actionText);

            return fileCard.Bottom + DeviceCardGap;
        }

        _fileBrowserListRect = default;
        bool hasStatus = transfer != null || queuedCount > 0;
        float cw = w - 2f * DeviceCardPadding;
        bool dropEnabled = files.CanSend;
        string dropText = L10n.T(files.Windows && files.RemoteDisabled ? "WindowsLink.File.RemoteDisabled"
            : dropEnabled && files.Windows ? "WindowsLink.File.Drop"
            : dropEnabled ? "Phone.FileDropHint" : "Phone.FileOfflineHint");
        float hintHeight = PhoneTextHeight(dropText, cw - 24f);
        float dropH = MathF.Max(70f, hintHeight + 42f);
        float statusHeight = hasStatus ? files.Windows ? 41f : 30f : 0f;
        float fileCardH = 124f + dropH + statusHeight;
        var card = new UiRect(x, y, w, fileCardH);
        UiPrimitives.DrawCard(g, t, card, DeviceCardRadius);

        float x0 = card.X + DeviceCardPadding;
        float y0 = card.Y + DeviceCardPadding;

        string browse = L10n.T(files.Windows ? "WindowsLink.File.Browse" : "Phone.AndroidBrowseFiles");
        float browseW = MathF.Min(cw * 0.48f, PhoneTextWidth(browse, 12f) + 42f);
        g.DrawText(L10n.T("Phone.Files"), new UiRect(x0, y0, cw - browseW - 6f, DeviceControlHeight), t.TextPrimary, DeviceHeadingSize, 600);
        UiPrimitives.DrawSecondaryButton(g, t, _hit, "phone.browsefiles", new UiRect(x0 + cw - browseW, y0, browseW, DeviceControlHeight),
            browse, enabled: files.Root != null, fontSize: 12f, icon: UiIcon.Download);
        y0 += DeviceControlHeight + 7f;

        var dropRect = new UiRect(x0, y0, cw, dropH);
        if (dropEnabled) _hit.Add("phone.sendfile", dropRect, UiCursorKind.Hand, L10n.T("Phone.FileSend"));
        bool dropHot = dropEnabled && _hit.IsHover("phone.sendfile");
        if (dropHot) g.FillRoundedRect(dropRect, 8f, t.NavHover);
        g.DrawRoundedRect(dropRect, 8f, dropHot ? t.Accent : t.Edge(g), 1f);
        float iconTop = dropRect.CenterY - (24f + hintHeight) / 2f;
        g.DrawIcon(UiIcon.File, new UiRect(dropRect.CenterX - 9f, iconTop, 18f, 18f), t.TextSecondary, 1.5f);
        g.DrawText(dropText, new UiRect(x0 + 12f, iconTop + 24f, cw - 24f, hintHeight), t.TextSecondary,
            12f, 400, UiTextAlign.Center, UiVertAlign.Center, wrap: true);
        if (files.Windows)
            UiPrimitives.DrawGhostIconButton(g, t, _hit, "phone.sendfolder", new UiRect(dropRect.Right - 34f, dropRect.Y + 6f, 28f, 28f),
                UiIcon.Folder, 15f, enabled: dropEnabled, tooltip: L10n.T("WindowsLink.File.SendFolder"));
        y0 = dropRect.Bottom + 10f;

        if (hasStatus)
        {
            string prog = files.Windows ? FormatWindowsTransferStatus(transfer!) : FormatTransferStatus(transfer, queuedCount);
            bool running = transfer?.Phase is AndroidFilePhase.Running or AndroidFilePhase.Waiting;
            if (files.Windows)
                DrawFileProgress(g, t, new UiRect(x0, y0 + 28f, cw, 4f), transfer!, prog);
            g.DrawText(prog, new UiRect(x0, y0, cw - (running ? 76f : 0f), 24f),
                transfer?.Phase == AndroidFilePhase.Failed ? t.Fail : t.Accent, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            if (running)
            {
                UiPrimitives.DrawSecondaryButton(g, t, _hit, "phone.cancelfile", new UiRect(card.Right - 82f, y0, 70f, 24f),
                    L10n.T("Auto.Cancel"), fontSize: 11f, danger: true);
            }
        }

        y0 += statusHeight;
        void DrawFolder(string label, string location, string id, bool enabled, bool readOnly = false)
        {
            string change = L10n.T("Phone.FileChangeFolder");
            float actionW = readOnly ? 0f : MathF.Min(cw * 0.34f, PhoneTextWidth(change, 11f) + 18f);
            float labelW = MathF.Min(cw * 0.42f, PhoneTextWidth(label, 11f) + 2f);
            var labelRect = new UiRect(x0, y0, labelW, 24f);
            g.DrawText(label, labelRect, t.TextSecondary, 11f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            float pathX = x0 + labelW + 9f;
            float rightReserve = readOnly ? 0f : actionW + 6f;
            var pathRect = new UiRect(pathX, y0, MathF.Max(1f, x0 + cw - rightReserve - pathX), 24f);
            g.DrawText(location, pathRect, t.TextPrimary, 11f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            if (PhoneTextWidth(label, 11f) > labelRect.Width || PhoneTextWidth(location, 11f) > pathRect.Width)
                _hit.Add(id + ".tip", new UiRect(x0, y0, MathF.Max(1f, x0 + cw - rightReserve - x0 - (readOnly ? 0f : 4f)), 24f), UiCursorKind.Arrow, $"{label}\n{location}");
            if (readOnly) return;
            var action = new UiRect(x0 + cw - actionW, y0, actionW, 24f);
            if (enabled)
            {
                _hit.Add(id, action, UiCursorKind.Hand);
                if (_hit.IsHover(id)) g.FillRoundedRect(action, 7f, t.NavHover);
            }
            if (_hit.AccessibilityEnabled)
                _hit.DescribeControl(id, action, label + " · " + change, UiAccessibleRole.Button, null, enabled);
            g.DrawText(change, action, enabled ? t.TextPrimary : t.TextSecondary.WithAlphaFraction(0.55f), 11f, 400, UiTextAlign.Center, UiVertAlign.Center);
        }
        DrawFolder(L10n.T(files.Windows ? "WindowsLink.File.RemoteFolder" : "Phone.AndroidReceiveFolder"),
            files.RemoteFolder, "phone.remotefolder", dropEnabled, readOnly: files.Windows);
        y0 += 31f;
        DrawFolder(L10n.T("Phone.FileReceiveFolder"), files.LocalFolder, "phone.localfolder", true);
        return card.Bottom + DeviceCardGap;
    }

    public bool OnPointerMove(float x, float y, bool leftDown)
    {
        if (_pinnedOrder.Pressed)
        {
            if (leftDown) return _pinnedOrder.Move(y, _scroll, _visibleDeviceRect);
            FinishPinnedOrder(commit: false);
            return true;
        }
        if (leftDown && _fileScroll.DragMove(y)) { _actions.Invalidate(); return true; }
        if (leftDown && _scroll.DragMove(y)) { _actions.Invalidate(); return true; }
        bool changed = _hit.UpdateHover(x, y);
        if (changed)
        {
            _actions.OwnerWindow.SetCursorKind(_hit.Hovered?.Cursor ?? UiCursorKind.Arrow);
            _actions.Invalidate();
        }
        return changed;
    }

    public bool OnPointerDown(UiPointerEventArgs e, string? targetId)
    {
        if (_showCatalog && e.Button == UiMouseButton.Right && targetId?.StartsWith(CatalogRow, StringComparison.Ordinal) == true)
        {
            ShowCatalogMenu(targetId[CatalogRow.Length..]);
            return true;
        }
        if (e.Button != UiMouseButton.Left) return false;
        if (!IsConnectionPage && targetId?.StartsWith(PinnedAppGrip, StringComparison.Ordinal) == true)
        {
            _pinnedOrderProfile = _actions.Host.Phone.Store.Profile.Id;
            _pinnedOrder.Begin(targetId[PinnedAppGrip.Length..], e.Y);
            return true;
        }
        if (targetId == "phone.filescroll" && _fileScroll.BeginDrag(e.Y))
        {
            _actions.Invalidate();
            return true;
        }
        if (targetId == "phone.scroll" && _scroll.BeginDrag(e.Y))
        {
            _actions.CloseInlineEdit(commit: true);
            _actions.Invalidate();
            return true;
        }
        var hit = _hit.HitTest(e.X, e.Y);
        _actions.Invalidate();
        return hit != null;
    }

    public bool OnPointerUp(UiPointerEventArgs e, string? clickId)
    {
        if (e.Button != UiMouseButton.Left) return false;
        if (_pinnedOrder.Pressed)
        {
            if (_pinnedOrder.Dragging) _pinnedOrder.Move(e.Y, _scroll, _visibleDeviceRect);
            FinishPinnedOrder(commit: true);
            return true;
        }
        if (_fileScroll.Dragging)
        {
            _fileScroll.EndDrag();
            _actions.Invalidate();
            return true;
        }
        if (_scroll.Dragging)
        {
            _scroll.EndDrag();
            _actions.Invalidate();
            return true;
        }

        var hit = _hit.HitTest(e.X, e.Y);
        if (hit is null || hit.Value.Id != clickId) { _actions.Invalidate(); return false; }
        string id = hit.Value.Id;

        if (HandleDeviceNavigation(id) || HandleBluetoothAction(id) || HandleWindowsAction(id, hit.Value.Bounds) ||
            HandleWindowsFileAction(id, hit.Value.Bounds)) return true;
        if (_airPlay.HandleClick(id, hit.Value.Bounds)) return true;
        if (HandleAppDeviceAction(id, hit.Value.Bounds)) return true;

        var phone = _actions.Host.Phone;
        var profile = phone.Store.Profile;
        var online = _activeDevice;

        switch (id)
        {
            case AndroidConnectionTab: ShowConnectionPage(); return true;
            case AirPlayConnectionTab: ShowConnectionPage(airPlay: true); return true;
            case WindowsConnectionTab: ShowWindowsConnection(); return true;
            case AdbTabQr: SelectAdbTab(AdbConnectionTab.Qr); return true;
            case AdbTabCode: SelectAdbTab(AdbConnectionTab.Code); return true;
            case AdbTabDirect: SelectAdbTab(AdbConnectionTab.Direct); return true;
        }

        if (id == "phone.canceladb") return CancelAdbPairing();
        if (id is "phone.qrrefresh" or "phone.qrrefresh.btn")
        {
            if (CanShowQr && !_busy && !PairInProgress)
            {
                SetStatus("", false);
                StopQrPairing();
                _pairStage = AdbPairStage.Idle;
                UpdateQrPairing();
                _actions.Invalidate();
            }
            return true;
        }

        if (id == "phone.rename" || id == "phone.rename.box")
        {
            var boxRect = _renameRect.IsEmpty ? hit.Value.Bounds : _renameRect;
            void Rename(string text)
            {
                if (phone.Store.Profile.Id == profile.Id) phone.Store.Rename(text);
            }
            _actions.StartInlineEdit("phone.rename.box", boxRect, phone.Store.GetProfileDisplayName(profile), Rename, (text, _) =>
            {
                Rename(text);
                _actions.Invalidate();
            }, selectAll: true, maxLength: 64);
            return true;
        }
        if (id == "phone.appsearch" && _showCatalog)
        {
            _actions.StartInlineEdit(id, hit.Value.Bounds, _appSearch, SetCatalogSearch, (text, _) => SetCatalogSearch(text));
            return true;
        }
        if (id == "phone.status.action" && CanUseStatusAction)
        {
            var act = _statusAction;
            _statusAction = null;
            act?.Click();
            return true;
        }
        if (id == "phone.repair" && !_busy)
        {
            if (profile.LastDevice?.IsApp == true) ShowConnectionPage();
            else ShowAdbRepairPage(profile.Id);
            return true;
        }
        if (id == "phone.pairpick" && !_busy)
        {
            var choices = _pairingServices.Select(s => new ComboChoice(s.Address, PairingServiceLabel(s))).ToList();
            choices.Add(new("", L10n.T("Phone.ManualConnectAddress")));
            _actions.ShowCombo(hit.Value.Bounds, choices, _pairChoice?.Address ?? "", pick =>
            {
                if (!CanWatchPairingCode || _busy) return;
                var selected = _pairingServices.FirstOrDefault(s => s.Address == pick.Key);
                if (pick.Key.Length != 0 && selected == null) return;
                if (_pairAddress != pick.Key) { ClearPairCode(); ClearPairFailure(); }
                _pairChoice = selected;
                if (_pairChoice != null)
                {
                    _pairAddress = _pairChoice.Address;
                    _pairAddressAutoFilled = true;
                    _pairAddressNotice = PairingNoticeFor(_pairChoice);
                    _actions.Invalidate();
                    return;
                }
                _pairAddressAutoFilled = false;
                _pairAddressNotice = null;
                _actions.Invalidate();
                var box = hit.Value.Bounds;
                _actions.OwnerWindow.RenderNow();
                _hit.FocusPointer(box.CenterX, box.CenterY);
                OpenPairAddress(box);
            });
            return true;
        }
        if (id == "phone.pairaddr" && !_busy && CanWatchPairingCode)
        {
            OpenPairAddress(hit.Value.Bounds);
            return true;
        }
        if (id == "phone.paircode" && !_busy && CanWatchPairingCode)
        {
            if (_pairAddress.Length == 0 && _pairStage != AdbPairStage.Discovering) RestartPairingWatch();
            _actions.StartInlineEdit("phone.paircode", hit.Value.Bounds, _pairCode, text =>
            {
                ClearPairFailure();
                _pairCode = text;
                _actions.Invalidate();
            }, (text, _) =>
            {
                _pairCode = AndroidWirelessConnection.NormalizePairingCode(text) ?? text.Trim();
                _actions.Invalidate();
            }, mono: true, selectAll: true, maxLength: 64);
            return true;
        }
        if (id == "phone.connaddr" && !_busy && CanAcceptSavedSearch)
        {
            OpenConnectAddress(hit.Value.Bounds);
            return true;
        }
        if (id == "phone.pairbtn")
        {
            StartCodePairing();
            return true;
        }
        if (id == "phone.searchsaved")
        {
            if (_pairedConnection is { } paired) ResumePairedConnection(paired.Request, paired.Result);
            else SearchSaved();
            return true;
        }
        if (id == "phone.saved" && !_busy)
        {
            var choices = _savedConnections.Select(saved => new ComboChoice(saved.Address, SavedLabel(saved))).ToList();
            choices.Add(new("", L10n.T("Phone.ManualConnectAddress")));
            _actions.ShowCombo(hit.Value.Bounds, choices, _savedChoice?.Address ?? "", pick =>
            {
                if (!CanAcceptSavedSearch || _busy) return;
                _savedChoice = _savedConnections.FirstOrDefault(saved => saved.Address == pick.Key);
                _actions.Invalidate();
                if (pick.Key.Length == 0)
                {
                    var box = hit.Value.Bounds;
                    _actions.OwnerWindow.RenderNow();
                    _hit.FocusPointer(box.CenterX, box.CenterY);
                    OpenConnectAddress(box);
                }
            });
            return true;
        }
        if (id == "phone.connbtn" && !_busy && CanAcceptSavedSearch)
        {
            _actions.CloseInlineEdit(commit: true);
            string address = _connectAddress.Trim();
            if (_pairedConnection is { } pending)
            {
                if (NormalizePairedAddress() is { } endpoint)
                    ResumePairedConnection(pending.Request, pending.Result, endpoint);
                return true;
            }
            var saved = _savedChoice;
            var knownPairings = SnapshotCurrent ? _pairingServices.Select(s => s.Address).ToHashSet(StringComparer.Ordinal) : null;
            RunBusy(ct => phone.DiscoverAndConnectAsync(address, ct, saved, knownPairings), "Phone.ConnectedStatus", openDevice: true,
                failed: error =>
                {
                    if (saved != null && error is IOException or System.Net.Sockets.SocketException)
                        _savedChoice = null;
                    string? targetProfile = saved != null ? phone.Store.FindProfile(saved.Device)?.Id : null;
                    HandleAdbOperationFailure(error, saved?.Address ?? address, fromPairing: false, profileId: targetProfile);
                });
            return true;
        }
        const string restoreUsb = "phone.restoreusb:";
        if (id.StartsWith(restoreUsb, StringComparison.Ordinal))
        {
            var chosen = _restorableUsb.FirstOrDefault(d => AndroidDeviceIdentity.Key(d) == id[restoreUsb.Length..]);
            if (chosen != null) RunBusy(ct => phone.RestoreUsbAsync(chosen, ct), "Phone.ConnectedStatus", openDevice: true);
            return true;
        }
        if (id == "phone.more" && profile.LastDevice != null)
        {
            ShowDeviceMenu(hit.Value.Bounds, profile.Id);
            return true;
        }
        if (id is "phone.connect" or "phone.disconnect")
        {
            RunDeviceCommand(id);
            return true;
        }
        if (id == "phone.addapps" && _catalogDevice is { } catalog)
        {
            OpenCatalog(catalog);
            return true;
        }
        if (id == "phone.catalog.done") { CloseCatalog(); _actions.Invalidate(); return true; }
        if (id.StartsWith(CatalogRow, StringComparison.Ordinal) && _showCatalog)
        {
            SelectCatalogRow(id[CatalogRow.Length..], e.Ctrl, e.Shift);
            return true;
        }

        if (!IsConnectionPage && !IsWindowsPage && id.StartsWith("phone.stream.", StringComparison.Ordinal) && (online ?? profile.LastDevice) is { } settingsDevice)
        {
            return HandleStreamComboClick(id, hit.Value.Bounds, settingsDevice);
        }

        if (id.StartsWith("phone.pin:", StringComparison.Ordinal))
        {
            string pkg = id[10..];
            var app = profile.RetainedApps.Concat(_catalogApps).FirstOrDefault(a => a.Package == pkg);
            if (app != null)
            {
                if (profile.RetainedApps.Any(a => a.Package == pkg)) phone.Store.Remove(pkg);
                else phone.Store.Retain(_appIcons.Resolve(_catalogDevice, app));
                _actions.Invalidate();
            }
            return true;
        }
        if (id.StartsWith("phone.smart:", StringComparison.Ordinal))
        {
            string pkg = id[12..];
            bool smart = phone.Store.IsSmartVolumeEnabled(profile.LastDevice, pkg);
            phone.Store.SetSmartVolume(pkg, !smart);
            _actions.Invalidate();
            return true;
        }
        if (!AdbToolsSelected) return false;
        if (id == "phone.sendfile" && online != null)
        {
            var paths = NativeDialogs.OpenMultiple(_actions.OwnerWindow.Handle, "All Files|*.*", L10n.T("Phone.FileSend"));
            if (paths.Length > 0 && _active && Equals(_activeDevice, online))
            {
                EnqueueOrStartFiles(online, profile.Id, paths, profile.ReceiveFolder, pullFrom: null);
            }
            return true;
        }
        if (id == "phone.browsefiles" && online != null)
        {
            OpenAndroidPicker(online, profile.ReceiveFolder, chooseFolder: false);
            return true;
        }
        if (id == "phone.remotefolder" && online != null)
        {
            OpenAndroidPicker(online, profile.ReceiveFolder, chooseFolder: true);
            return true;
        }
        if (id == "phone.localfolder")
        {
            string currentDir = _pcReceiveFolder.GetReceiveDirectory();
            if (NativeDialogs.BrowseFolder(_actions.OwnerWindow.Handle, L10n.T("Phone.FileReceiveFolder"), currentDir) is { Length: > 0 } picked)
            {
                try
                {
                    _pcReceiveFolder.SetReceiveDirectory(picked);
                    _actions.Invalidate();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    SetStatus(ex.Message, true);
                }
            }
            return true;
        }
        if (id == "phone.fileclose")
        {
            CloseAndroidPicker();
            return true;
        }
        if (id == "phone.folderup" && online != null && _remoteFolder != phone.Operations.FileRoot(online))
        {
            int slash = _remoteFolder.TrimEnd('/').LastIndexOf('/');
            string parent = slash <= 0 ? AndroidFileTransfer.Storage : _remoteFolder[..slash];
            LoadRemoteFolder(online, parent);
            return true;
        }
        if (id.StartsWith("phone.rfile:", StringComparison.Ordinal) && online != null)
        {
            string prefix = $"phone.rfile:{_remoteFolder}/";
            if (!id.StartsWith(prefix, StringComparison.Ordinal)) return false;
            string name = id[prefix.Length..];
            var file = _remoteFiles.FirstOrDefault(f => f.Name == name);
            if (file != null)
            {
                if (file.Directory)
                {
                    LoadRemoteFolder(online, _remoteFolder.TrimEnd('/') + "/" + file.Name);
                }
                else if (!_choosingPhoneFolder)
                {
                    if (!_selectedRemoteFiles.Add(file.Name))
                        _selectedRemoteFiles.Remove(file.Name);
                    _actions.Invalidate();
                }
            }
            return true;
        }
        if (id == "phone.rfileact" && online != null)
        {
            ActOnAndroidPicker(online, profile.Id);
            return true;
        }
        if (id == "phone.cancelfile")
        {
            phone.ClearQueuedTransfers(profile.Id);
            phone.Transfers.Cancel(profile.Id);
            return true;
        }
        if ((id == "phone.clipboard" || id == "phone.clipboard:sw") && profile.LastDevice is { } clipDevice)
        {
            bool next = !phone.Clipboard.IsEnabled(clipDevice);
            phone.Clipboard.SetEnabled(clipDevice, next);
            _actions.Invalidate();
            return true;
        }

        return false;
    }

    private void OpenPairAddress(UiRect box) =>
        _actions.StartInlineEdit("phone.pairaddr", box, _pairAddress, value =>
        {
            if (_pairChoice != null && AndroidWirelessConnection.NormalizeEndpoint(value) == _pairChoice.Address) return;
            ClearPairFailure();
            if (_pairCode.Length != 0 && AndroidWirelessConnection.NormalizeEndpoint(_pairAddress) is { } previous &&
                previous != AndroidWirelessConnection.NormalizeEndpoint(value)) ClearPairCode();
            _pairAddress = value;
            _pairAddressAutoFilled = false;
            _pairChoice = null;
            _pairAddressNotice = null;
            _actions.Invalidate();
        }, (value, _) =>
        {
            _pairAddress = AndroidWirelessConnection.NormalizeEndpoint(value) ?? value.Trim();
            _pairChoice = _pairingServices.FirstOrDefault(s => s.Address == _pairAddress);
            _pairAddressAutoFilled = _pairChoice != null;
            _pairAddressNotice = _pairChoice == null ? null : PairingNoticeFor(_pairChoice);
            _actions.Invalidate();
        });

    private void OpenConnectAddress(UiRect box) =>
        _actions.StartInlineEdit("phone.connaddr", box, _connectAddress, value => { _connectAddress = value; _actions.Invalidate(); },
            (value, _) => { _connectAddress = AndroidWirelessConnection.NormalizeEndpoint(value) ?? value.Trim(); _actions.Invalidate(); });

    public bool OnMouseWheel(float x, float y, float delta, bool horizontal)
    {
        if (!horizontal && !_pinnedOrder.Pressed && Dock.HandlesWheel(_hit, x, y)) return Dock.Scroll(delta);
        if (!_visibleDeviceRect.Contains(x, y) && !_pinnedOrder.Pressed) return false;
        _actions.CloseInlineEdit(commit: true);
        if (_showFileBrowser && _fileBrowserListRect.Contains(x, y))
        {
            _fileScroll.OnWheel(delta);
            _actions.Invalidate();
            return true;
        }
        _scroll.OnWheel(delta);
        _pinnedOrder.Retarget(_scroll, _visibleDeviceRect);
        _actions.Invalidate();
        return true;
    }

    public bool OnFocusedKey(string id, int vk)
    {
        if (!_showFileBrowser || vk != 0x0D || _remoteLoading) return false;
        if (IsWindowsPage && id.StartsWith("phone.rfile:", StringComparison.Ordinal)) return HandleWindowsFileAction(id, default);
        if (_activeDevice is not { } device) return false;
        string prefix = "phone.rfile:" + _remoteFolder + "/";
        if (!id.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var file = _remoteFiles.FirstOrDefault(entry => entry.Name == id[prefix.Length..]);
        if (file == null) return false;
        if (file.Directory) LoadRemoteFolder(device, _remoteFolder.TrimEnd('/') + "/" + file.Name);
        else if (_selectedRemoteFiles.Count > 0) ActOnAndroidPicker(device, _actions.Host.Phone.Store.Profile.Id);
        return true;
    }

    public bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        if (vk == 0x1B && (CancelAdbPairing() || CancelWindowsPairing())) return true;
        if (vk == 0x08 && _showFileBrowser && IsWindowsPage && !_remoteLoading && _remoteFolder.Length != 0 &&
            _actions.ActiveInlineEditTag == null)
        {
            GoUpWindows();
            return true;
        }
        if (vk == 0x1B && _pinnedOrder.Pressed)
        {
            FinishPinnedOrder(commit: false);
            return true;
        }
        if (_actions.ActiveInlineEditTag != null) return false;
        if (_showCatalog)
        {
            if (vk == 0x1B) { CloseCatalog(); _actions.Invalidate(); return true; }
            if (ctrl && vk == 0x41)
            {
                _selectedCatalog.Clear();
                foreach (var app in _filteredCatalog) _selectedCatalog.Add(app.Package);
                _actions.Invalidate();
                return true;
            }
            return false;
        }
        if (_showFileBrowser)
        {
            if (vk == 0x1B) // Escape
            {
                CloseAndroidPicker();
                return true;
            }
            if (vk == 0x08 && _activeDevice is { } online && _remoteFolder != _actions.Host.Phone.Operations.FileRoot(online) && !_remoteLoading) // Backspace
            {
                int slash = _remoteFolder.TrimEnd('/').LastIndexOf('/');
                string parent = slash <= 0 ? AndroidFileTransfer.Storage : _remoteFolder[..slash];
                LoadRemoteFolder(online, parent);
                return true;
            }
        }
        return false;
    }

    private void FinishPinnedOrder(bool commit)
    {
        string? profileId = _pinnedOrderProfile;
        _pinnedOrderProfile = null;
        if (_pinnedOrder.End(commit) is not { } drop || profileId == null) return;
        var store = _actions.Host.Phone.Store;
        if (IsConnectionPage || store.Profile.Id != profileId) return;
        try { store.MoveRetainedApp(profileId, drop.Source, drop.Anchor, drop.After); }
        catch (IOException ex)
        {
            ExceptionDiagnostics.Record("Phone.MoveRetainedApp", ex);
            _actions.ShowNotice(L10n.T("Tray.SaveFailed"));
        }
    }

    private void EnqueueOrStartFiles(AndroidDevice online, string profileId, string[] paths, string destination, string? pullFrom)
    {
        if (!CurrentAdb(online)) return;
        bool accepted = _actions.Host.Phone.EnqueueTransfer(online, profileId, paths, destination, pullFrom);
        SetStatus(accepted ? "" : L10n.T("Tray.AudioActionFailed"), !accepted);
        _actions.Invalidate();
    }

    private void OpenAndroidPicker(AndroidDevice online, string initialFolder, bool chooseFolder)
    {
        if (!CurrentAdb(online)) return;
        if (_showFileBrowser && _choosingPhoneFolder == chooseFolder)
        {
            CloseAndroidPicker();
            return;
        }
        _choosingPhoneFolder = chooseFolder;
        _showFileBrowser = true;
        _fileScroll.Offset = 0f;
        LoadRemoteFolder(online, string.IsNullOrWhiteSpace(initialFolder) ? AndroidFileTransfer.Downloads : initialFolder);
    }

    private void CloseAndroidPicker()
    {
        CancelRemoteList();
        CloseWindowsBrowser();
        _showFileBrowser = false;
        _remoteFiles = [];
        _remoteLoading = false;
        _remoteError = null;
        _selectedRemoteFiles.Clear();
        _actions.Invalidate();
    }

    private void CancelRemoteList()
    {
        var old = _remoteListCts;
        _remoteListCts = null;
        if (old != null)
        {
            try { old.Cancel(); } catch { }
        }
    }

    private void ActOnAndroidPicker(AndroidDevice online, string profileId)
    {
        if (!CurrentAdb(online)) return;
        if (_remoteLoading || _remoteError != null || !_actions.Host.Phone.Connections.IsCurrent(online)) return;
        if (_choosingPhoneFolder)
        {
            _actions.Host.Phone.Store.SetReceiveFolder(profileId, _remoteFolder);
            CloseAndroidPicker();
            return;
        }
        string[] names = _remoteFiles.Where(f => !f.Directory && _selectedRemoteFiles.Contains(f.Name)).Select(f => f.Name).ToArray();
        if (names.Length == 0) return;
        EnqueueOrStartFiles(online, profileId, names, _pcReceiveFolder.GetReceiveDirectory(), pullFrom: _remoteFolder);
        CloseAndroidPicker();
    }

    private static string FormatTransferStatus(AndroidFileProgress? progress, int queuedCount)
    {
        string text = progress?.Phase switch
        {
            AndroidFilePhase.Running => string.Format(L10n.T("Phone.FileBatchProgress"), progress.Index, progress.Count, progress.Text),
            AndroidFilePhase.Saved => string.Format(L10n.T("Phone.FileSaved"), progress.Text),
            AndroidFilePhase.InvalidFile => L10n.T("Phone.FileOnlyFiles"),
            AndroidFilePhase.Cancelled => L10n.T("Auto.Cancel"),
            AndroidFilePhase.Failed => progress.Text,
            _ => ""
        };
        if (queuedCount > 0)
            text = string.IsNullOrEmpty(text) ? $"+{queuedCount}" : $"{text} (+{queuedCount})";
        return text;
    }

    private static string AndroidFolderLabel(string path)
    {
        string phone = L10n.T("Phone.AndroidStorage");
        if (path == AndroidFileTransfer.Storage) return phone;
        int split = path.LastIndexOf('/');
        if (split <= 0) return path;
        string parent = path[..split];
        string downloads = L10n.T("Phone.AndroidDownloads");
        string current = path == AndroidFileTransfer.Downloads ? downloads : AndroidFileTransfer.FormatDisplayName(path[(split + 1)..]);
        string prefix = parent == AndroidFileTransfer.Storage ? phone : parent == AndroidFileTransfer.Downloads ? downloads : "…";
        return $"{prefix}  ›  {current}";
    }

    // --- Streaming Settings Helpers (matching WPF PhoneDevicePage.Streaming.cs) ---

    private void RefreshStreamingSettings(AndroidDevice? device)
    {
        var phone = _actions.Host.Phone;
        bool app = device?.IsApp == true;
        var session = app && _active && _activeDevice != null ? phone.MirrorCapabilities(device!) : null;
        int maxBitRate = session?.SupportsMirrorMediaV2 == false ? AndroidStreamSettings.AppCreditMaxBitRate : AndroidStreamSettings.AppMaxBitRate;
        int maxFps = session?.MirrorFpsMax ?? AndroidStreamSettings.MaxVideoFps;
        bool appHevc = session?.SupportsMirrorHevc ?? true;
        string? key = device == null ? null : AndroidDeviceIdentity.Key(device);
        if (key == _streamDeviceKey && app == _appStream && maxBitRate == _appBitRateMax && maxFps == _appFpsMax && appHevc == _appHevc &&
            (app || device == null || !_active || _activeDevice == null || _encoderCts != null || _streamEncoders != null || _encoderError != null))
        {
            return;
        }

        var previousSettings = _streamSettings;
        bool previousApp = _appStream;
        int previousBitRateMax = _appBitRateMax;
        int previousFpsMax = _appFpsMax;
        bool previousAppHevc = _appHevc;

        CancelEncoderRead();
        _streamDeviceKey = key;
        _appStream = app;
        _appBitRateMax = maxBitRate;
        _appFpsMax = maxFps;
        _appHevc = appHevc;
        _streamEncoders = null;
        _streamAdvancedExpanded = false;
        _streamSettings = device == null ? AndroidStreamSettings.Default : phone.Settings.GetStreaming(device);
        if (app) _streamSettings = _streamSettings.ForAppMirror(maxBitRate, maxFps);
        _lastOpusAudioDecoder = _streamSettings.AudioDecoder != AndroidStreamSettings.RawPcmDecoder ? _streamSettings.AudioDecoder : null;
        _lastAvcVideoDecoder = _streamSettings.VideoDecoder != AndroidStreamSettings.WindowsHevcDecoder ? _streamSettings.VideoDecoder : null;
        if (_streamSettings != previousSettings || app != previousApp || maxBitRate != previousBitRateMax
            || maxFps != previousFpsMax || appHevc != previousAppHevc)
        {
            _textSwitches.Clear();
        }

        if (!app && _active && !IsConnectionPage && _activeDevice != null && device != null)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(phone.Lifetime, phone.Connections.OperationToken(device));
            _encoderCts = cts;
            _ = LoadStreamEncodersAsync(device, key!, cts);
        }
    }

    private async Task LoadWindowsHevcAsync()
    {
        bool available = await Task.Run(() => MediaFoundationH264Decoder.SupportsHevc).ConfigureAwait(false);
        _actions.Host.TryPost(() =>
        {
            if (_windowsHevcAvailable == available) return;
            _windowsHevcAvailable = available;
            _textSwitches.Reset(StreamPresetGamingId);
            if (_active) _actions.Invalidate();
        });
    }

    private async Task LoadStreamEncodersAsync(AndroidDevice device, string key, CancellationTokenSource cts)
    {
        CancellationToken token = cts.Token;
        try
        {
            var encoders = await Task.Run(() => _actions.Host.Phone.Operations.EncodersAsync(device, token), token).ConfigureAwait(false);
            _actions.Host.TryPost(() =>
            {
                if (!_active || token.IsCancellationRequested || !ReferenceEquals(_encoderCts, cts) || _streamDeviceKey != key)
                    return;
                bool? previousHevc = GetKnownHevcAvailability();
                _streamEncoders = encoders;
                if (GetKnownHevcAvailability() != previousHevc)
                    _textSwitches.Reset(StreamPresetGamingId);
                _actions.Invalidate();
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _actions.Host.TryPost(() =>
            {
                if (_active && !token.IsCancellationRequested && ReferenceEquals(_encoderCts, cts))
                {
                    _encoderError = PhonePreview.TranslateError(ex);
                    SetStatus(_encoderError, true);
                }
            });
        }
        finally
        {
            _actions.Host.TryPost(() =>
            {
                if (ReferenceEquals(_encoderCts, cts))
                {
                    _encoderCts = null;
                    if (_active) _actions.Invalidate();
                }
                cts.Dispose();
            });
        }
    }

    private bool HandleStreamComboClick(string id, UiRect anchor, AndroidDevice online)
    {
        if (_appStream && (id.StartsWith("phone.stream.audiomode.", StringComparison.Ordinal) ||
            id is "phone.stream.audioenc" or "phone.stream.audiodec" or "phone.stream.audiobr" or "phone.stream.videoenc")) return false;
        if (id == "phone.stream.advanced.toggle")
        {
            _streamAdvancedExpanded = !_streamAdvancedExpanded;
            if (_streamAdvancedExpanded && !_appStream) RetryEncodersIfNeeded(online);
            _actions.Invalidate();
            return true;
        }
        if (id is StreamPresetGamingId or "phone.stream.preset.cinema" or "phone.stream.preset.saver")
        {
            if (_streamSettings.AudioDecoder != AndroidStreamSettings.RawPcmDecoder)
                _lastOpusAudioDecoder = _streamSettings.AudioDecoder;
            if (!UseHevc)
                _lastAvcVideoDecoder = _streamSettings.VideoDecoder;

            bool hevcOk = ResolveHevcAvailable();
            string? preferredHighVideoDecoder = hevcOk
                ? AndroidStreamSettings.WindowsHevcDecoder
                : (UseHevc ? _lastAvcVideoDecoder : _streamSettings.VideoDecoder);

            AndroidStreamSettings next = id switch
            {
                StreamPresetGamingId => _streamSettings with
                {
                    AudioDecoder = AndroidStreamSettings.RawPcmDecoder,
                    AudioLatencyMode = AndroidStreamSettings.LatencyModeUltraLow,
                    VideoDecoder = preferredHighVideoDecoder,
                    VideoBitRate = GamingRate,
                    MaxFps = PresetFps(60),
                },
                "phone.stream.preset.cinema" => _streamSettings with
                {
                    AudioDecoder = AndroidStreamSettings.RawPcmDecoder,
                    AudioLatencyMode = AndroidStreamSettings.LatencyModeBalanced,
                    VideoDecoder = preferredHighVideoDecoder,
                    VideoBitRate = CinemaRate,
                    MaxFps = PresetFps(60),
                },
                _ => _streamSettings with
                {
                    AudioDecoder = _streamSettings.AudioDecoder == AndroidStreamSettings.RawPcmDecoder
                        ? (_lastOpusAudioDecoder ?? AndroidStreamSettings.ConcentusDecoder)
                        : _streamSettings.AudioDecoder,
                    AudioBitRate = 128_000,
                    AudioLatencyMode = AndroidStreamSettings.LatencyModeBalanced,
                    VideoDecoder = UseHevc ? _lastAvcVideoDecoder : _streamSettings.VideoDecoder,
                    VideoBitRate = SaverRate,
                    MaxFps = PresetFps(30),
                }
            };
            SaveStreaming(online, next, preset: true);
            return true;
        }
        if (id == "phone.stream.audiomode.raw")
        {
            if (_streamSettings.AudioDecoder != AndroidStreamSettings.RawPcmDecoder)
            {
                _lastOpusAudioDecoder = _streamSettings.AudioDecoder;
                SaveStreaming(online, _streamSettings with { AudioDecoder = AndroidStreamSettings.RawPcmDecoder });
            }
            return true;
        }
        if (id == "phone.stream.audiomode.opus")
        {
            if (_streamSettings.AudioDecoder == AndroidStreamSettings.RawPcmDecoder)
                SaveStreaming(online, _streamSettings with { AudioDecoder = _lastOpusAudioDecoder ?? AndroidStreamSettings.ConcentusDecoder });
            return true;
        }
        if (id is "phone.stream.audiolat.ultralow" or "phone.stream.audiolat.balanced" or "phone.stream.audiolat.stable")
        {
            string mode = id switch
            {
                "phone.stream.audiolat.ultralow" => AndroidStreamSettings.LatencyModeUltraLow,
                "phone.stream.audiolat.stable" => AndroidStreamSettings.LatencyModeStable,
                _ => AndroidStreamSettings.LatencyModeBalanced
            };
            if (_streamSettings.AudioLatencyMode != mode)
                SaveStreaming(online, _streamSettings with { AudioLatencyMode = mode });
            return true;
        }
        if (id == "phone.stream.videocodec.avc")
        {
            if (UseHevc)
                SaveStreaming(online, _streamSettings with { VideoDecoder = _lastAvcVideoDecoder });
            return true;
        }
        if (id == "phone.stream.videocodec.hevc")
        {
            if (!UseHevc && ResolveHevcAvailable())
            {
                _lastAvcVideoDecoder = _streamSettings.VideoDecoder;
                SaveStreaming(online, _streamSettings with { VideoDecoder = AndroidStreamSettings.WindowsHevcDecoder });
            }
            return true;
        }
        if (id == "phone.stream.audioenc")
        {
            if (_streamSettings.AudioDecoder == AndroidStreamSettings.RawPcmDecoder) return true;
            RetryEncodersIfNeeded(online);
            var choices = BuildEncoderChoices(_streamEncoders?.Audio, _streamEncoders?.Kinds, _streamSettings.AudioEncoder);
            _actions.ShowCombo(anchor, choices, _streamSettings.AudioEncoder ?? "", picked =>
            {
                if (picked.Key == "#status")
                {
                    RetryEncodersIfNeeded(online, forceRetry: true);
                    return;
                }
                SaveStreaming(online, _streamSettings with { AudioEncoder = NullIfEmpty(picked.Key) });
            }, fitChoices: true);
            return true;
        }
        if (id == "phone.stream.videoenc")
        {
            RetryEncodersIfNeeded(online);
            string? selected = UseHevc ? _streamSettings.HevcEncoder : _streamSettings.VideoEncoder;
            var list = UseHevc ? _streamEncoders?.Hevc : _streamEncoders?.Video;
            var choices = BuildEncoderChoices(list, _streamEncoders?.Kinds, selected);
            _actions.ShowCombo(anchor, choices, selected ?? "", picked =>
            {
                if (picked.Key == "#status")
                {
                    RetryEncodersIfNeeded(online, forceRetry: true);
                    return;
                }
                string? val = NullIfEmpty(picked.Key);
                SaveStreaming(online, UseHevc
                    ? _streamSettings with { HevcEncoder = val }
                    : _streamSettings with { VideoEncoder = val });
            }, fitChoices: true);
            return true;
        }
        if (id == "phone.stream.audiodec")
        {
            var choices = new List<ComboChoice>
            {
                new("", L10n.T("Phone.StreamDecoderAutomatic")),
                new(AndroidStreamSettings.ConcentusDecoder, string.Format(L10n.T("Phone.StreamDecoderManaged"), "Concentus Opus")),
                new(AndroidStreamSettings.RawPcmDecoder, string.Format(L10n.T("Phone.StreamDecoderRawPcm"), "Raw PCM")),
            };
            _actions.ShowCombo(anchor, choices, _streamSettings.AudioDecoder ?? "", picked =>
            {
                string? nextDec = NullIfEmpty(picked.Key);
                if (nextDec != AndroidStreamSettings.RawPcmDecoder) _lastOpusAudioDecoder = nextDec;
                SaveStreaming(online, _streamSettings with { AudioDecoder = nextDec });
            }, fitChoices: true);
            return true;
        }
        if (id == "phone.stream.videodec")
        {
            const string windowsName = "Microsoft H.264 Video Decoder MFT";
            var choices = new List<ComboChoice>
            {
                new("", L10n.T("Phone.StreamDecoderAutomatic")),
                new(AndroidStreamSettings.WindowsVideoDecoder, string.Format(L10n.T("Phone.StreamDecoderAccelerated"), windowsName + " / D3D11")),
                new(AndroidStreamSettings.SoftwareVideoDecoder, string.Format(L10n.T("Phone.StreamDecoderSoftware"), windowsName + " / CPU")),
            };
            if (ResolveHevcAvailable())
            {
                choices.Add(new(AndroidStreamSettings.WindowsHevcDecoder,
                    string.Format(L10n.T("Phone.StreamDecoderHevc"), "Microsoft HEVC Video Decoder MFT")));
            }
            else if (_streamSettings.VideoDecoder == AndroidStreamSettings.WindowsHevcDecoder)
            {
                string label = _windowsHevcAvailable == false ? L10n.T("Phone.StreamDecoderHevcWindowsUnavailable")
                    : L10n.T("Phone.StreamDecoderHevcAndroidUnavailable");
                choices.Add(new(AndroidStreamSettings.WindowsHevcDecoder, label));
            }
            _actions.ShowCombo(anchor, choices, _streamSettings.VideoDecoder ?? "", picked =>
            {
                string? nextDec = NullIfEmpty(picked.Key);
                if (nextDec != AndroidStreamSettings.WindowsHevcDecoder) _lastAvcVideoDecoder = nextDec;
                SaveStreaming(online, _streamSettings with { VideoDecoder = nextDec });
            }, fitChoices: true);
            return true;
        }
        if (id == "phone.stream.audiobr")
        {
            if (_streamSettings.AudioDecoder == AndroidStreamSettings.RawPcmDecoder) return true;
            var range = LimitRange(AudioBitRateRange, _streamEncoders?.FindRange(AndroidEncoderMedia.Opus, _streamSettings.AudioEncoder));
            _actions.ShowNumericCombo(anchor, L10n.T("Phone.StreamBitRate"), range, _streamSettings.AudioBitRate, value =>
            {
                if (_streamSettings.AudioDecoder != AndroidStreamSettings.RawPcmDecoder)
                    SaveStreaming(online, _streamSettings with { AudioBitRate = value });
                return _streamSettings.AudioBitRate;
            });
            return true;
        }
        if (id == "phone.stream.videobr")
        {
            var range = LimitRange(VideoBitRateRange, FindVideoRange(frameRate: false));
            _actions.ShowNumericCombo(anchor, L10n.T("Phone.StreamBitRate"), range, _streamSettings.VideoBitRate, value =>
            {
                SaveStreaming(online, _streamSettings with { VideoBitRate = value });
                return _streamSettings.VideoBitRate;
            });
            return true;
        }
        if (id == "phone.stream.videofps")
        {
            var range = LimitRange(VideoFpsRange, FindVideoRange(frameRate: true));
            _actions.ShowNumericCombo(anchor, L10n.T("Phone.StreamFps"), range, _streamSettings.MaxFps, value =>
            {
                SaveStreaming(online, _streamSettings with { MaxFps = value });
                return _streamSettings.MaxFps;
            });
            return true;
        }
        return false;
    }

    private void SaveStreaming(AndroidDevice online, AndroidStreamSettings next, bool preset = false)
    {
        if (!_active || IsConnectionPage || IsWindowsPage || _appStream != online.IsApp ||
            _streamDeviceKey != AndroidDeviceIdentity.Key(online) ||
            _actions.Host.Phone.Store.Profile.LastDevice is not { } current ||
            !(AndroidDeviceIdentity.MatchesSavedDevice(current, online) || AndroidDeviceIdentity.SameBoundDevice(current, online))) return;
        try
        {
            var settings = _actions.Host.Phone.Settings;
            if (_appStream)
                next = settings.GetStreaming(online).WithAppChanges(_streamSettings, next, preset);
            settings.RememberStreaming(online, next);
            _streamSettings = settings.GetStreaming(online);
            if (_appStream) _streamSettings = _streamSettings.ForAppMirror(_appBitRateMax, _appFpsMax);
        }
        catch (Exception error) { SetStatus(PhonePreview.TranslateError(error), true); }
        _actions.Invalidate();
    }

    private void RetryEncodersIfNeeded(AndroidDevice online, bool forceRetry = false)
    {
        if (_activeDevice == null || !_actions.Host.Phone.Connections.IsCurrent(online)) return;
        if (forceRetry) ClearEncoderError();
        if (_streamEncoders == null && _encoderCts == null && _encoderError == null && _streamDeviceKey is { } key)
        {
            var phone = _actions.Host.Phone;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(phone.Lifetime, phone.Connections.OperationToken(online));
            _encoderCts = cts;
            _ = LoadStreamEncodersAsync(online, key, cts);
        }
    }

    private List<ComboChoice> BuildEncoderChoices(IReadOnlyList<string>? names, IReadOnlyDictionary<string, AndroidEncoderKind>? kinds, string? selected)
    {
        var choices = new List<ComboChoice> { new("", L10n.T("Phone.StreamAutomatic")) };
        var entries = (names ?? Array.Empty<string>())
            .Concat(selected == null ? Array.Empty<string>() : new[] { selected })
            .Distinct(StringComparer.Ordinal)
            .Select(name =>
            {
                var reported = kinds != null && kinds.TryGetValue(name, out var kind) ? kind : AndroidEncoderKind.Unknown;
                var (_, fallbackKind) = ClassifyEncoder(name);
                var effective = reported != AndroidEncoderKind.Unknown ? reported : fallbackKind;
                int rank = effective switch { AndroidEncoderKind.Hardware => 0, AndroidEncoderKind.Software => 1, _ => 2 };
                return (Name: name, Label: FormatEncoderLabels(name, reported).Full, Rank: rank);
            })
            .OrderBy(item => item.Rank)
            .ThenBy(item => item.Name, StringComparer.Ordinal);
        foreach (var item in entries) choices.Add(new(item.Name, item.Label));
        if (_streamEncoders == null && (_encoderCts != null || _encoderError != null))
            choices.Add(new("#status", L10n.T(_encoderError != null ? "Phone.StreamEncoderRetry" : "Phone.StreamEncoderLoading")));
        return choices;
    }

    private AndroidStreamRange? FindVideoRange(bool frameRate) => _appStream
        ? frameRate ? new(AndroidStreamSettings.AppMinFps, _appFpsMax) : new(AndroidStreamSettings.AppMinBitRate, _appBitRateMax)
        : UseHevc
        ? _streamEncoders?.FindRange(AndroidEncoderMedia.Hevc, _streamSettings.HevcEncoder, frameRate)
        : _streamEncoders?.FindRange(AndroidEncoderMedia.Avc, _streamSettings.VideoEncoder, frameRate);

    private static UiNumericRange LimitRange(UiNumericRange range, AndroidStreamRange? deviceRange)
    {
        if (deviceRange is not { } limits) return range;
        int minimum = Math.Max(range.Minimum, limits.Minimum);
        int maximum = Math.Min(range.Maximum, limits.Maximum);
        return minimum <= maximum ? range with { Minimum = minimum, Maximum = maximum } : range;
    }

    private (string Text, string? Tooltip) GetEncoderSelectedLabel(string? selected)
    {
        if (string.IsNullOrEmpty(selected)) return (L10n.T("Phone.StreamAutoShort"), L10n.T("Phone.StreamAutomatic"));
        var kind = _streamEncoders?.Kinds != null && _streamEncoders.Kinds.TryGetValue(selected, out var k)
            ? k : AndroidEncoderKind.Unknown;
        var labels = FormatEncoderLabels(selected, kind);
        return labels.Compact != null ? (labels.Compact, labels.Full) : (labels.Full, null);
    }

    private static string GetAudioDecoderFullLabel(string? decoder) => decoder switch
    {
        AndroidStreamSettings.ConcentusDecoder => string.Format(L10n.T("Phone.StreamDecoderManaged"), "Concentus Opus"),
        AndroidStreamSettings.RawPcmDecoder => string.Format(L10n.T("Phone.StreamDecoderRawPcm"), "Raw PCM"),
        _ => L10n.T("Phone.StreamDecoderAutomatic")
    };

    private static (string Short, string Full) GetAudioDecoderCompactLabel(string? decoder) => decoder switch
    {
        AndroidStreamSettings.ConcentusDecoder => ("Opus (Concentus)", GetAudioDecoderFullLabel(decoder)),
        AndroidStreamSettings.RawPcmDecoder => (L10n.T("Phone.StreamAudioModeRaw"), GetAudioDecoderFullLabel(decoder)),
        _ => (L10n.T("Phone.StreamAutoShort"), GetAudioDecoderFullLabel(decoder))
    };

    private static string GetVideoDecoderFullLabel(string? decoder) => decoder switch
    {
        AndroidStreamSettings.WindowsVideoDecoder => string.Format(L10n.T("Phone.StreamDecoderAccelerated"), "Microsoft H.264 / D3D11"),
        AndroidStreamSettings.SoftwareVideoDecoder => string.Format(L10n.T("Phone.StreamDecoderSoftware"), "Microsoft H.264 / CPU"),
        AndroidStreamSettings.WindowsHevcDecoder => string.Format(L10n.T("Phone.StreamDecoderHevc"), "Microsoft HEVC"),
        _ => L10n.T("Phone.StreamDecoderAutomatic")
    };

    private static (string Short, string ModeShort, string Full) GetVideoDecoderCompactLabel(string? decoder) => decoder switch
    {
        AndroidStreamSettings.WindowsVideoDecoder => ($"H.264 · {L10n.T("Phone.StreamDecoderHardwareShort")}", L10n.T("Phone.StreamDecoderHardwareShort"), GetVideoDecoderFullLabel(decoder)),
        AndroidStreamSettings.SoftwareVideoDecoder => ($"H.264 · {L10n.T("Phone.StreamDecoderSoftwareShort")}", L10n.T("Phone.StreamDecoderSoftwareShort"), GetVideoDecoderFullLabel(decoder)),
        AndroidStreamSettings.WindowsHevcDecoder => ($"H.265 · {L10n.T("Phone.StreamDecoderHardwareShort")}", L10n.T("Phone.StreamDecoderHardwareShort"), GetVideoDecoderFullLabel(decoder)),
        _ => ($"H.264 · {L10n.T("Phone.StreamAutoShort")}", L10n.T("Phone.StreamAutoShort"), GetVideoDecoderFullLabel(decoder))
    };

    private static (string? VendorKey, AndroidEncoderKind FallbackKind) ClassifyEncoder(string name)
    {
        if (Starts(name, "c2.qti.", "c2.qcom.", "omx.qcom.")) return ("Phone.StreamVendorQualcomm", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.mtk.", "omx.mtk.")) return ("Phone.StreamVendorMediaTek", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.exynos.", "omx.exynos.", "c2.samsung.", "omx.sec.")) return ("Phone.StreamVendorSamsung", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.hisi.", "omx.hisi.", "c2.kirin.")) return ("Phone.StreamVendorHiSilicon", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.unisoc.", "c2.sprd.", "omx.sprd.")) return ("Phone.StreamVendorUnisoc", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.rk.", "omx.rk.")) return ("Phone.StreamVendorRockchip", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.amlogic.", "omx.amlogic.")) return ("Phone.StreamVendorAmlogic", AndroidEncoderKind.Hardware);
        if (Starts(name, "c2.google.", "omx.google.")) return ("Phone.StreamVendorGoogle", AndroidEncoderKind.Software);
        if (Starts(name, "c2.android.", "omx.android.")) return ("Phone.StreamVendorAndroid", AndroidEncoderKind.Software);
        return (null, AndroidEncoderKind.Unknown);

        static bool Starts(string value, params string[] prefixes) =>
            prefixes.Any(prefix => value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static (string Full, string? Compact) FormatEncoderLabels(string name, AndroidEncoderKind reportedKind)
    {
        var (vendorKey, fallbackKind) = ClassifyEncoder(name);
        var effectiveKind = reportedKind != AndroidEncoderKind.Unknown ? reportedKind : fallbackKind;
        string kindText = effectiveKind switch
        {
            AndroidEncoderKind.Hardware => L10n.T("Phone.StreamEncoderHardware"),
            AndroidEncoderKind.Software => L10n.T("Phone.StreamEncoderSoftware"),
            _ => L10n.T("Phone.StreamEncoderCustom")
        };
        string? compact = null;
        bool isHevc = name.Contains(".hevc", StringComparison.OrdinalIgnoreCase) || name.Contains(".h265", StringComparison.OrdinalIgnoreCase);
        if (isHevc)
        {
            compact = name.EndsWith(".cq", StringComparison.OrdinalIgnoreCase) ? "H.265 CQ"
                : name.EndsWith(".hdr", StringComparison.OrdinalIgnoreCase) ? "H.265 HDR" : "H.265";
            string format = compact switch
            {
                "H.265 CQ" => L10n.T("Phone.StreamEncoderHevcCq"),
                "H.265 HDR" => L10n.T("Phone.StreamEncoderHevcHdr"),
                _ => "H.265"
            };
            kindText = format + " · " + kindText;
        }
        string? vendor = vendorKey != null && effectiveKind != AndroidEncoderKind.Unknown ? L10n.T(vendorKey) : null;
        string full = vendor != null
            ? string.Format(L10n.T("Phone.StreamEncoderVendorFormat"), vendor, kindText, name)
            : string.Format(L10n.T("Phone.StreamEncoderFormat"), kindText, name);
        string? compactLabel = compact != null
            ? (vendor != null ? $"{compact} · {vendor}" : compact)
            : (vendor != null ? $"{vendor} · {kindText}" : null);
        return (full, compactLabel);
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

    private void CancelEncoderRead()
    {
        ClearEncoderError();
        var old = _encoderCts;
        _encoderCts = null;
        if (old != null)
        {
            try { old.Cancel(); } catch { }
        }
    }

    private void ClearEncoderError()
    {
        if (_encoderError != null && _statusError && _statusMessage == _encoderError) _statusMessage = null;
        _encoderError = null;
    }

    // --- Busy & QR Pairing ---

    internal void RefreshFromUser()
    {
        if (IsWindowsPage) { SearchWindows(); return; }
        if (IsBluetoothPage) { _actions.Host.Bluetooth?.QueueDiscovery(); return; }
        if (!_active || _busy || PairInProgress || (IsConnectionPage && _airPlayConnectionChoice)) return;
        if (_showCatalog && _catalogDevice is { } catalogDevice && CurrentCatalog(catalogDevice))
        {
            LoadCatalog(catalogDevice, refresh: true);
            return;
        }
        var phone = _actions.Host.Phone;
        if (IsConnectionPage)
        {
            SearchAppCandidates();
            if (CanWatchPairingCode) RestartPairingWatch();
            // Refreshing attachments must not take over the status or cancel a just-scanned QR code.
            if (CanShowQr) _ = phone.RefreshInBackgroundAsync();
            else RunBusy(ct => phone.RefreshAsync().WaitAsync(ct), pauseWirelessPairing: false);
        }
        else
        {
            if (_activeDevice is { } online)
            {
                CancelEncoderRead();
                phone.Operations.InvalidateEncoders(online);
                _streamDeviceKey = null;
            }
            RunBusy(ct => phone.RefreshSelectedDeviceAsync(ct));
        }
    }

    private void ShowDeviceMenu(UiRect anchor, string profileId)
    {
        void Execute(string action)
        {
            if (!_active || IsConnectionPage || _actions.Host.Phone.Store.Profile.Id != profileId) return;
            RunDeviceCommand(action);
        }

        List<UiMenuItem> items =
        [
            new UiMenuItem { Text = L10n.T("Phone.Reconnect"), Icon = UiIcon.Refresh, Click = () => Execute("phone.connect") },
        ];
        var phone = _actions.Host.Phone;
        var profile = phone.Store.Profile;
        bool Selected() => _active && !_busy && !IsConnectionPage && phone.Store.Profile.Id == profileId;
        items.Add(new() { Text = L10n.T("Phone.ConnectionMode"), SubItems = Enum.GetValues<AndroidConnectionPolicy>().Select(mode =>
            new UiMenuItem { Text = PhoneAppPresentation.PolicyLabel(mode), Checked = mode == profile.ConnectionPolicy,
                Click = () => { if (Selected()) RunBusy(_ => { phone.SetPolicy(profileId, mode); return Task.CompletedTask; }); } }).ToList() });
        List<UiMenuItem> channels = [];
        if (_activeDevice != null) channels.Add(new() { Text = L10n.T("Phone.Disconnect"), Click = () => Execute("phone.disconnect") });
        AddAppBindingMenu(channels, profile);
        if (profile.LastDevice?.IsApp == false && !profile.AdbBindingRevoked)
            channels.Add(new() { Text = L10n.T("Phone.UnlinkAdb"), Click = () =>
                { if (Selected()) RunBusy(_ => phone.UnlinkAdbAsync(profileId), "Phone.AdbTrustGuide"); } });
        if (profile.LastDevice?.IsApp == true && !profile.AppTrustRevoked)
            channels.Add(new() { Text = L10n.T("Phone.SrapAliasForget"), Click = () => Execute("phone.unpair") });
        items.Add(new() { Text = L10n.T("Phone.ManageChannels"), SubItems = channels, Enabled = channels.Count > 0 });
        items.Add(DeviceCapabilitiesMenu(profileId, anchor));
        string off = L10n.T("Phone.ReportingOff"), on = L10n.T("Phone.ReportingOn");
        void SetReporting(bool enabled)
        {
            if (Selected()) phone.Store.SetCompatibilityReporting(profileId, enabled);
        }
        items.Add(new()
        {
            Text = string.Format(L10n.T("Phone.CompatibilityReporting"), profile.CompatibilityReporting ? on : off),
            SubItems =
            [
                new() { Text = off, Checked = !profile.CompatibilityReporting, Click = () => SetReporting(false) },
                new() { Text = on, Checked = profile.CompatibilityReporting, Click = () => SetReporting(true) }
            ]
        });
        items.Add(new UiMenuItem { Text = L10n.T("Phone.ExportCompatibility"), Click = () => Execute("phone.compatibility.export") });
        items.Add(new UiMenuItem { Text = L10n.T("Phone.Unpair"), Icon = UiIcon.Link, Click = () => Execute("phone.unpair") });
        items.Add(UiMenuItem.Separator());
        items.Add(new UiMenuItem { Text = L10n.T("Phone.DeleteDevice"), Icon = UiIcon.Delete, Click = () => Execute("phone.remove") });
        _actions.ShowMenu(anchor, items);
    }

    private void RunDeviceCommand(string action)
    {
        var phone = _actions.Host.Phone;
        var profile = phone.Store.Profile;
        if (_busy || profile.LastDevice == null) return;
        var online = _activeDevice;

        switch (action)
        {
            case "phone.compatibility.export":
                string? path = NativeDialogs.Save(_actions.OwnerWindow.Handle, "Text (*.txt)|*.txt", "txt", L10n.T("Phone.ExportCompatibility"));
                if (path != null)
                {
                    var status = phone.Connections.Get(profile.LastDevice);
                    string report = AndroidCompatibilityLog.Snapshot(status.Device ?? profile.LastDevice, status.Device != null,
                        status is { Adb: not null, App: not null }, status);
                    RunBusy(ct => File.WriteAllTextAsync(path, report, ct), "Phone.CompatibilityExported", pauseWirelessPairing: false);
                }
                break;
            case "phone.connect" when profile.LastDevice.IsApp && profile.AppTrustRevoked:
                ShowConnectionPage();
                SetStatus(L10n.T("Phone.Srap.not_paired"), false);
                break;
            case "phone.connect" when profile.AdbBindingRevoked && (profile.AppPublicKeySha256 == null || profile.AppTrustRevoked):
                ShowAdbRepairPage(profile.Id);
                SetStatus(L10n.T("Phone.AdbRepairPrompt"), false);
                break;
            case "phone.connect":
                RunBusy(ct => phone.ReconnectSelectedDeviceAsync(ct),
                    failed: error => HandleAdbOperationFailure(error, null, fromPairing: false, profileId: profile.Id),
                    connection: (profile.Id, DeviceConnectionState.Connecting));
                break;
            case "phone.disconnect" when online != null:
                RunBusy(_ => phone.DisconnectAsync(online, unpair: false), "Phone.Disconnected", connection: (profile.Id, DeviceConnectionState.Disconnecting));
                break;
            case "phone.unpair":
                bool confirmed = false;
                RunBusy(async _ => { confirmed = await phone.DisconnectAsync(profile.LastDevice, unpair: true); }, completedText: () =>
                    string.Join(" ", new[] { profile.LastDevice.IsApp ? null : L10n.T("Phone.AdbTrustGuide"),
                        profile.AppPublicKeySha256 == null ? null : L10n.T(confirmed ? "Phone.TrustRemoved" : "Phone.SrapUnpairedLocally") }
                        .Where(message => message != null)));
                break;
            case "phone.remove":
                RunBusy(_ => phone.RemovePhoneAsync(profile.Id), "Phone.StatusRemovedKeepAuth");
                break;
        }
    }

    private void CancelViewOperation()
    {
        var previous = _operation;
        _operation = null;
        _busy = false;
        _phoneConnectionAction = null;
        _pauseWirelessPairing = false;
        _pairStage = AdbPairStage.Idle;
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }
        ClearNearbyPairing();
        _statusMessage = null;
        _statusAction = null;
    }

    private void RunBusy(Func<CancellationToken, Task> op, string? successKey = null, bool openDevice = false, Action<Exception>? failed = null,
        int timeoutSeconds = 25, bool pauseWirelessPairing = true, Func<string>? completedText = null,
        (string ProfileId, DeviceConnectionState State)? connection = null, string progressKey = "Phone.ProcessingStatus")
    {
        if (_busy || !_active) return;
        if (progressKey == "Phone.ProcessingStatus" && pauseWirelessPairing) _pairStage = AdbPairStage.Idle;
        _busy = true;
        _phoneConnectionAction = connection;
        _pauseWirelessPairing = pauseWirelessPairing;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_actions.Host.Phone.Lifetime);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        _operation = cts;
        if (pauseWirelessPairing)
        {
            CancelCts(ref _searchSaved);
            CancelAppDiscovery();
            _manualSearchAddress = null;
            _savedSearchStatus = null;
        }
        var pendingQr = pauseWirelessPairing ? _qrTask : Task.CompletedTask;
        UpdateQrPairing();
        SetStatus(L10n.T(progressKey), false);
        _ = Task.Run(async () =>
        {
            Exception? failure = null;
            try
            {
                await pendingQr.WaitAsync(cts.Token).ConfigureAwait(false);
                cts.Token.ThrowIfCancellationRequested();
                await op(cts.Token).ConfigureAwait(false);
            }
            catch (Exception error) { failure = error; }
            if (!_actions.Host.PostContinuation(() =>
            {
                try
                {
                    if (!ReferenceEquals(_operation, cts)) return;
                    _operation = null;
                    _busy = false;
                    _phoneConnectionAction = null;
                    _pauseWirelessPairing = false;
                    if (!_active) return;
                    if (failure != null)
                    {
                        SetStatus(failure is OperationCanceledException ? L10n.T("Phone.StatusCancelled") : PhonePreview.TranslateError(failure), true);
                        failed?.Invoke(failure);
                    }
                    else
                    {
                        if (PairInProgress) _pairStage = AdbPairStage.Connected;
                        if (openDevice) CompleteDeviceConnection();
                        SetStatus(completedText?.Invoke() ?? (successKey == null ? "" : L10n.T(successKey)), false);
                    }
                    RefreshData();
                }
                finally { cts.Dispose(); }
            })) cts.Dispose();
        });
    }

    private void SetStatus(string msg, bool error, (string Label, Action Click)? action = null)
    {
        _statusMessage = msg;
        _statusError = error;
        _statusAction = action;
        _actions.Invalidate();
    }

    private void ClearPairFailure()
    {
        if (_pairStage is not (AdbPairStage.Failed or AdbPairStage.Cancelled)) return;
        _pairStage = AdbPairStage.Idle;
        SetStatus("", false);
    }

    private void ClearPairCode()
    {
        _pairCode = "";
        if (_actions.ActiveInlineEditTag == "phone.paircode") _actions.CloseInlineEdit(commit: false);
    }

    private bool CancelAdbPairing()
    {
        if (!AndroidConnectionVisible || !PairInProgress) return false;
        CancelViewOperation();
        StopQrPairing();
        ClearPairCode();
        _pairStage = AdbPairStage.Cancelled;
        SetStatus(L10n.T("Phone.StatusCancelled"), false);
        UpdateQrPairing();
        return true;
    }

    private void StartCodePairing()
    {
        if (!CanWatchPairingCode || _busy) return;
        _actions.CloseInlineEdit(commit: true);
        string? address = AndroidWirelessConnection.NormalizeEndpoint(_pairAddress);
        string? code = AndroidWirelessConnection.NormalizePairingCode(_pairCode);
        if (address == null || code == null)
        {
            SetStatus(L10n.T(address == null ? "Phone.Err.InvalidAddress" : "Phone.Err.InvalidPairCode"), true);
            return;
        }
        var phone = _actions.Host.Phone;
        var request = phone.CapturePairing(_repairTargetProfileId);
        bool verified = SnapshotCurrent && _pairingServices.Any(s => s.Address == address);
        var known = CollectKnownConnectAddresses(phone);
        AndroidPairingResult? paired = null;
        _pairStage = AdbPairStage.Pairing;
        RunBusy(ct => phone.PairAsync(request, address, code, known, verified, result =>
        {
            if (result == null) return;
            paired = result;
            PostPairingProgress(ct, result, request);
        }, ct), "Phone.ConnectedStatus", openDevice: true, timeoutSeconds: 60, progressKey: "Phone.StatusPairing",
            failed: error =>
            {
                _pairStage = error is OperationCanceledException ? AdbPairStage.Cancelled : AdbPairStage.Failed;
                if (paired != null)
                {
                    ClearPairCode();
                    PairConnectionFailed(error, request, paired);
                    return;
                }
                if (AndroidError.TryGetCode(error, out var reason) && reason is AndroidErrorCode.PairWrongPassword
                    or AndroidErrorCode.PairWindowClosed or AndroidErrorCode.PairTimedOut) ClearPairCode();
                HandleAdbOperationFailure(error, address, fromPairing: true);
                if (_statusAction == null && HasPairingInput)
                    _statusAction = (L10n.T("Phone.RetrySharing"), StartCodePairing);
            });
    }

    private void PostPairingProgress(CancellationToken token, AndroidPairingResult? paired, PhonePreview.PairingRequest request,
        CancellationTokenSource? qr = null)
    {
        _actions.Host.PostContinuation(() =>
        {
            if (token.IsCancellationRequested || !AndroidConnectionVisible ||
                (qr == null ? _operation?.Token != token : !ReferenceEquals(_qrCts, qr) || !CanShowQr)) return;
            _pairStage = paired == null ? AdbPairStage.Pairing : AdbPairStage.Connecting;
            if (paired == null) SetStatus(L10n.T("Phone.StatusPairing"), false);
            else
            {
                ClearPairCode();
                SetStatus(L10n.T("Phone.StatusPairedConnecting"), false,
                    (L10n.T("Phone.EnterConnectPort"), () => OfferConnectionPort(request, paired)));
            }
        });
    }

    private void PairConnectionFailed(Exception error, PhonePreview.PairingRequest request, AndroidPairingResult paired)
    {
        if (!AndroidError.TryGetCode(error, out var reason) || reason is not
            (AndroidErrorCode.PairedButNotConnected or AndroidErrorCode.ReconnectNoDeviceFound)) return;
        OfferConnectionPort(request, paired);
    }

    private string? NormalizePairedAddress()
    {
        if (_pairedConnection is not { } pending) return null;
        return AndroidWirelessConnection.NormalizePairedAddress(pending.Result, _connectAddress);
    }

    private void OfferConnectionPort(PhonePreview.PairingRequest request, AndroidPairingResult paired)
    {
        if (!AndroidConnectionVisible) return;
        if (PairInProgress) CancelViewOperation();
        StopQrPairing();
        ResetSavedSearch();
        _connectAddress = AndroidWirelessConnection.Host(paired.Address) + ":";
        _pairedConnection = (request, paired);
        SelectAdbTab(AdbConnectionTab.Direct);
        _pairStage = AdbPairStage.Failed;
        SetStatus("", false);
    }

    private void ResumePairedConnection(PhonePreview.PairingRequest request, AndroidPairingResult paired, string? address = null)
    {
        if (!AndroidConnectionVisible || _busy) return;
        _actions.CloseInlineEdit(commit: false);
        _pairStage = AdbPairStage.Connecting;
        RunBusy(ct => _actions.Host.Phone.RetryPairConnectionAsync(request, paired, ct, address), "Phone.ConnectedStatus",
            openDevice: true, progressKey: "Phone.StatusPairedConnecting", timeoutSeconds: 30, failed: next =>
            {
                _pairStage = AdbPairStage.Failed;
                PairConnectionFailed(next, request, paired);
            });
    }

    private HashSet<string> CollectKnownConnectAddresses(PhonePreview phone)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (SnapshotCurrent && _knownConnectAddresses != null) set.UnionWith(_knownConnectAddresses);
        foreach (var device in phone.Discovery.CurrentDevices ?? [])
        {
            if (!device.IsWifi || device.State != "device") continue;
            if (AndroidWirelessConnection.NormalizeEndpoint(device.Serial) is { } endpoint) set.Add(endpoint);
        }
        return set;
    }

    private void HandleAdbOperationFailure(Exception error, string? attemptedAddress, bool fromPairing, string? profileId = null)
    {
        if (!AndroidError.TryGetCode(error, out var code)) return;
        switch (code)
        {
            case AndroidErrorCode.WifiTlsRejected:
                _statusAction = (L10n.T("Phone.SrapPairAgain"), () =>
                {
                    ShowAdbRepairPage(profileId);
                    SetStatus("", false);
                });
                _actions.Invalidate();
                break;
            case AndroidErrorCode.PairAddressIsConnectPort when fromPairing:
                AndroidMdnsService? suggested = null;
                if (!string.IsNullOrWhiteSpace(attemptedAddress))
                {
                    int colon = attemptedAddress.LastIndexOf(':');
                    string host = colon > 0 ? attemptedAddress[..colon] : "";
                    suggested = _pairingServices.FirstOrDefault(s => host.Length > 0 && s.Address.StartsWith(host + ":", StringComparison.OrdinalIgnoreCase));
                }
                if (suggested != null)
                {
                    var picked = suggested;
                    _statusAction = (L10n.T("Phone.UseFoundPairAddress"), () =>
                    {
                        if (!_pairingServices.Contains(picked)) { RestartPairingWatch(); return; }
                        _pairAddress = picked.Address;
                        _pairChoice = _pairingServices.Count > 1 ? picked : null;
                        _pairAddressAutoFilled = true;
                        _pairAddressNotice = PairingNoticeFor(picked);
                        SetStatus("", false);
                    });
                }
                else if (!string.IsNullOrWhiteSpace(attemptedAddress))
                {
                    string connectAddr = attemptedAddress;
                    _statusAction = (L10n.T("Phone.GoDirectConnect"), () =>
                    {
                        _connectAddress = connectAddr;
                        _savedChoice = null;
                        SelectAdbTab(AdbConnectionTab.Direct);
                        SetStatus("", false);
                    });
                }
                _actions.Invalidate();
                break;
            case AndroidErrorCode.ConnectAddressIsPairingPort when !fromPairing && !string.IsNullOrWhiteSpace(attemptedAddress):
                string pairAddr = attemptedAddress;
                _statusAction = (L10n.T("Phone.GoPairCode"), () =>
                {
                    _pairAddress = pairAddr;
                    _pairAddressAutoFilled = false;
                    _pairChoice = null;
                    _pairAddressNotice = null;
                    SelectAdbTab(AdbConnectionTab.Code);
                    SetStatus("", false);
                });
                _actions.Invalidate();
                break;
        }
    }

    private string? MatchPairingDeviceName(AndroidMdnsService service)
    {
        string? hw = AndroidWirelessConnection.PairingServiceHardwareId(service);
        if (hw == null) return null;
        var store = _actions.Host.Phone.Store;
        var profile = store.Profiles.FirstOrDefault(p => p.LastDevice is { IsApp: false } d
            && string.Equals(d.HardwareId, hw, StringComparison.OrdinalIgnoreCase));
        return profile == null ? null : store.GetProfileDisplayName(profile);
    }

    private string PairingServiceLabel(AndroidMdnsService service) =>
        MatchPairingDeviceName(service) is { Length: > 0 } name ? name + " · " + service.Address : service.Address;

    private string PairingNoticeFor(AndroidMdnsService service) =>
        MatchPairingDeviceName(service) is { Length: > 0 } name
            ? string.Format(L10n.T("Phone.PairAddressAutoFilledDevice"), name)
            : L10n.T("Phone.PairAddressAutoFilled");

    private void StartPairingWatch()
    {
        if (!CanWatchPairingCode || _pairingWatchCts != null) return;
        var phone = _actions.Host.Phone;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(phone.Lifetime);
        _pairingWatchCts = cts;
        if (_pairStage == AdbPairStage.Idle) _pairStage = AdbPairStage.Discovering;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await phone.WatchPairingAsync((pairing, connects) =>
                {
                    PostPairingSnapshot(cts, pairing, connects);
                    return Task.CompletedTask;
                }, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { ExceptionDiagnostics.Record("NativePhone.PairingWatch", ex); }
            finally
            {
                if (!_actions.Host.PostContinuation(() =>
                {
                    if (ReferenceEquals(_pairingWatchCts, cts))
                    {
                        _pairingWatchCts = null;
                        if (_pairStage == AdbPairStage.Discovering) _pairStage = AdbPairStage.Idle;
                        if (_active) _actions.Invalidate();
                    }
                    cts.Dispose();
                })) cts.Dispose();
            }
        });
    }

    private void RestartPairingWatch()
    {
        StopPairingWatch();
        _snapshotTime = 0;
        _pairStage = AdbPairStage.Discovering;
        StartPairingWatch();
    }

    private void StopPairingWatch()
    {
        var old = _pairingWatchCts;
        _pairingWatchCts = null;
        if (old != null)
        {
            try { old.Cancel(); } catch { }
        }
    }

    private void PostPairingSnapshot(CancellationTokenSource cts, IReadOnlyList<AndroidMdnsService> pairing, IReadOnlySet<string> connects)
    {
        _actions.Host.PostContinuation(() =>
        {
            if (!ReferenceEquals(_pairingWatchCts, cts) || !CanWatchPairingCode || cts.IsCancellationRequested) return;
            if (_pairStage == AdbPairStage.Discovering) _pairStage = AdbPairStage.Idle;
            _snapshotTime = Environment.TickCount64;
            _pairingServices = pairing;
            _knownConnectAddresses = connects;
            bool editing = _actions.ActiveInlineEditTag == "phone.pairaddr";
            if (pairing.Count == 0)
            {
                _pairChoice = null;
                if (!editing && _pairAddressAutoFilled)
                {
                    ClearPairCode();
                    _pairAddress = "";
                    _pairAddressAutoFilled = false;
                    _pairAddressNotice = null;
                }
                _actions.Invalidate();
                return;
            }

            AndroidMdnsService? target = null;
            if (_repairTargetProfileId != null)
            {
                var targetProfile = _actions.Host.Phone.Store.Profiles.FirstOrDefault(p => p.Id == _repairTargetProfileId);
                string? targetHw = targetProfile?.LastDevice?.HardwareId;
                if (!string.IsNullOrWhiteSpace(targetHw))
                    target = pairing.FirstOrDefault(s => string.Equals(AndroidWirelessConnection.PairingServiceHardwareId(s), targetHw, StringComparison.OrdinalIgnoreCase));
            }
            var previous = _pairChoice;
            var preferred = pairing.FirstOrDefault(s => s == previous)
                ?? target ?? pairing.FirstOrDefault(s => previous != null && s.Name == previous.Name) ?? pairing[0];
            // A manually confirmed address which exactly matches discovery can follow a port rotation too.
            var exact = pairing.FirstOrDefault(s => s.Address == _pairAddress);
            if (!editing && (string.IsNullOrWhiteSpace(_pairAddress) || _pairAddressAutoFilled || exact != null))
            {
                preferred = exact ?? preferred;
                if (_pairAddressAutoFilled && previous != preferred) { ClearPairCode(); ClearPairFailure(); }
                _pairAddress = preferred.Address;
                _pairChoice = preferred;
                _pairAddressAutoFilled = true;
                _pairAddressNotice = PairingNoticeFor(preferred);
            }
            _actions.Invalidate();
        });
    }

    private static string SavedLabel(AndroidSavedConnection saved) =>
        saved.Name == saved.Address ? saved.Address : saved.Name + " · " + saved.Address;

    private void ResetSavedSearch()
    {
        CancelCts(ref _searchSaved);
        _savedConnections = [];
        _savedChoice = null;
        _manualSearchAddress = null;
        _savedSearchStatus = null;
    }

    private void SearchSaved()
    {
        if (!CanAcceptSavedSearch || _pairedConnection != null || _searchSaved != null) return;
        _actions.CloseInlineEdit(commit: true);
        _manualSearchAddress = _connectAddress;
        _savedSearchStatus = "Phone.ProcessingStatus";
        _actions.Invalidate();
        var phone = _actions.Host.Phone;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(phone.Lifetime);
        var token = cts.Token;
        _searchSaved = cts;
        _ = Task.Run(async () =>
        {
            IReadOnlyList<AndroidSavedConnection> found = [];
            try
            {
                var services = await phone.DiscoverSavedConnectionsAsync(token).ConfigureAwait(false);
                var candidates = phone.Store.FindWirelessConnectionCandidates(services, phone.Discovery.CurrentDevices ?? []);
                found = await AndroidWirelessConnection.VerifySavedConnectionsAsync(candidates, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { ExceptionDiagnostics.Record("NativePhone.SavedDeviceSearch", ex); }
            if (!_actions.Host.PostContinuation(() =>
            {
                cts.Dispose();
                if (!ReferenceEquals(_searchSaved, cts)) return;
                _searchSaved = null;
                // An explicit search can replace an old address, but never a newer edit.
                bool requested = _manualSearchAddress == _connectAddress;
                _manualSearchAddress = null;
                _savedSearchStatus = requested && found.Count == 0 ? "Phone.SavedDevicesNotFound" : null;
                if (CanAcceptSavedSearch && requested && _actions.ActiveInlineEditTag != "phone.connaddr")
                {
                    _savedConnections = found;
                    _savedChoice = found.FirstOrDefault(item => _savedChoice is { } old &&
                        AndroidDeviceIdentity.MatchesSavedDevice(item.Device, old.Device)) ?? found.FirstOrDefault();
                }
                if (_active) _actions.Invalidate();
            })) cts.Dispose();
        });
    }

    private void ClearPairingSnapshot()
    {
        if (_pairedConnection != null) _connectAddress = "";
        _pairedConnection = null;
        _pairStage = AdbPairStage.Idle;
        _snapshotTime = 0;
        _pairingServices = [];
        _knownConnectAddresses = null;
        _pairChoice = null;
        _pairAddressNotice = null;
        _repairTargetProfileId = null;
        _pairCode = "";
        if (_pairAddressAutoFilled) _pairAddress = "";
        _pairAddressAutoFilled = false;
    }

    private void UpdateQrPairing()
    {
        _actions.Host.Phone.SetPairingPageVisible(AndroidConnectionVisible);
        if (_active && IsConnectionPage && _airPlayConnectionChoice) _airPlay.Attach();
        else _airPlay.Detach();
        if (!AndroidConnectionVisible)
        {
            CancelAppDiscovery();
            _appCandidates = [];
            ClearNearbyPairing();
            _appSearchComplete = false;
            ResetSavedSearch();
            StopPairingWatch();
            ClearPairingSnapshot();
        }
        else
        {
            if (_adbTab != AdbConnectionTab.Direct) ResetSavedSearch();
            if (CanWatchPairingCode) StartPairingWatch();
            else StopPairingWatch();
        }
        if (!CanShowQr)
        {
            StopQrPairing();
            return;
        }
        // Cancelling a scan that already reached the handshake must not start another scan.
        if (_qrCts != null || QrStopped) return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_actions.Host.Phone.Lifetime);
        _qrCts = cts;
        _pairStage = AdbPairStage.Discovering;
        var previous = _qrTask;
        var request = _actions.Host.Phone.CapturePairing(_repairTargetProfileId);
        _qrTask = WatchQrPairingAsync(cts, previous, request);
    }

    private void StopQrPairing()
    {
        var old = _qrCts;
        _qrCts = null;
        if (old != null)
        {
            try { old.Cancel(); } catch { }
        }
        _qrBgra = null;
        _qrSizePx = 0;
        _qrRetry = false;
        _qrErrorMessage = null;
    }

    private async Task WatchQrPairingAsync(CancellationTokenSource cts, Task previous, PhonePreview.PairingRequest request)
    {
        CancellationToken token = cts.Token;
        var phone = _actions.Host.Phone;
        int failures = 0;

        try
        {
            await previous.WaitAsync(token).ConfigureAwait(false);
            while (!token.IsCancellationRequested)
            {
                AndroidPairingResult? paired = null;
                try
                {
                    _actions.Host.PostContinuation(() =>
                    {
                        if (ReferenceEquals(_qrCts, cts))
                        {
                            _qrRetry = false;
                            _qrErrorMessage = null;
                            _actions.Invalidate();
                        }
                    });

                    var (qr, pixels, size) = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        var pair = AndroidQrPairing.Create();
                        using var data = QRCodeGenerator.GenerateQrCode(pair.Payload, QRCodeGenerator.ECCLevel.M);
                        var matrix = data.ModuleMatrix;
                        int n = matrix.Count;
                        int cell = Math.Max(2, 144 / Math.Max(1, n));
                        int pxSize = n * cell;
                        byte[] buf = new byte[pxSize * pxSize * 4];
                        for (int r = 0; r < n; r++)
                        {
                            for (int c = 0; c < n; c++)
                            {
                                byte v = matrix[r][c] ? (byte)0 : (byte)255;
                                for (int dy = 0; dy < cell; dy++)
                                {
                                    int py = r * cell + dy;
                                    for (int dx = 0; dx < cell; dx++)
                                    {
                                        int px = c * cell + dx;
                                        int idx = (py * pxSize + px) * 4;
                                        buf[idx] = v;
                                        buf[idx + 1] = v;
                                        buf[idx + 2] = v;
                                        buf[idx + 3] = 255;
                                    }
                                }
                            }
                        }
                        return (pair, buf, pxSize);
                    }, token).ConfigureAwait(false);

                    token.ThrowIfCancellationRequested();

                    _actions.Host.PostContinuation(() =>
                    {
                        if (ReferenceEquals(_qrCts, cts) && CanShowQr)
                        {
                            _qrBgra = pixels;
                            _qrSizePx = size;
                            _qrVersion++;
                            _actions.Invalidate();
                        }
                    });

                    await phone.PairAsync(request, qr, result =>
                    {
                        paired = result;
                        PostPairingProgress(token, result, request, cts);
                    }, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();

                    _actions.Host.PostContinuation(() =>
                    {
                        if (token.IsCancellationRequested || !ReferenceEquals(_qrCts, cts) || !CanShowQr) return;
                        _qrCts = null;
                        _qrBgra = null;
                        _pairStage = AdbPairStage.Connected;
                        CloseCatalog();
                        CompleteDeviceConnection();
                        SetStatus(L10n.T("Phone.ConnectedStatus"), false);
                        RefreshData();
                    });
                    return;
                }
                catch (TimeoutException ex) when (!token.IsCancellationRequested
                    && AndroidError.TryGetCode(ex, out var code) && code == AndroidErrorCode.QrExpired)
                {
                    failures = 0;
                    _actions.Host.PostContinuation(() =>
                    {
                        if (ReferenceEquals(_qrCts, cts))
                        {
                            _qrBgra = null;
                            _actions.Invalidate();
                        }
                    });
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine("Phone QR pairing retry: " + ex.GetType().Name);
                    failures = Math.Min(failures + 1, 4);
                    if (token.IsCancellationRequested) return;
                    bool stop = paired != null || ex is OperationCanceledException;
                    _actions.Host.PostContinuation(() =>
                    {
                        if (ReferenceEquals(_qrCts, cts))
                        {
                            _qrBgra = null;
                            _qrRetry = true;
                            _qrErrorMessage = ex is OperationCanceledException ? L10n.T("Phone.StatusCancelled") : PhonePreview.TranslateError(ex);
                            _pairStage = stop ? AdbPairStage.Failed : AdbPairStage.Idle;
                            SetStatus("", false);
                            if (paired != null) PairConnectionFailed(ex, request, paired);
                            _actions.Invalidate();
                        }
                    });
                    if (stop) return;
                    int delaySec = failures switch { 1 => 5, 2 => 15, 3 => 30, _ => 60 };
                    await Task.Delay(TimeSpan.FromSeconds(delaySec), token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            _actions.Host.PostContinuation(() =>
            {
                if (ReferenceEquals(_qrCts, cts))
                {
                    _qrCts = null;
                    _qrBgra = null;
                    _qrSizePx = 0;
                    _actions.Invalidate();
                }
            });
            cts.Dispose();
        }
    }

    private void LoadCatalog(AndroidDevice device, bool refresh)
    {
        if (!CurrentCatalog(device)) return;
        if (refresh) { _appIcons.Clear(); _actions.Host.Phone.Operations.InvalidateAppCatalog(device); }
        CancelCts(ref _catalogCts);
        var phone = _actions.Host.Phone;
        var cache = _catalogCache = phone.Catalog;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(phone.Lifetime, phone.Connections.OperationToken(device));
        cts.CancelAfter(TimeSpan.FromSeconds(18));
        var token = cts.Token;
        _catalogCts = cts;
        _catalogLoading = true;
        SetStatus(L10n.T("Phone.ProcessingStatus"), false);

        _ = Task.Run(async () =>
        {
            IReadOnlyList<AndroidApp> apps = [];
            Exception? failure = null;
            try
            {
                apps = device.IsApp ? await phone.Operations.AppsAsync(device, token).ConfigureAwait(false)
                    : await cache.GetAsync(device, refresh, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (phone.IsSelectedAdbAttachment(device)) phone.Store.UpdateMetadata(device, apps);
            }
            catch (Exception error) { failure = error; }
            if (!_actions.Host.TryPost(() =>
            {
                if (!ReferenceEquals(_catalogCts, cts)) return;
                _catalogCts = null;
                cts.Dispose();
                _catalogLoading = false;
                if (!_active || !_showCatalog) return;
                if (failure != null)
                {
                    SetStatus(failure is OperationCanceledException ? L10n.T("Phone.StatusCancelled") : PhonePreview.TranslateError(failure), true);
                    return;
                }
                if (!CurrentCatalog(device)) { RefreshData(); return; }
                _catalogFetched = true;
                _catalogApps = apps;
                FilterCatalog();
                SetStatus("", false);
            })) cts.Dispose();
        });
    }

    private void LoadRemoteFolder(AndroidDevice device, string folder)
    {
        if (!CurrentAdb(device)) return;
        CancelRemoteList();
        var phone = _actions.Host.Phone;
        var deviceToken = phone.Connections.OperationToken(device);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(phone.Lifetime, deviceToken);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        _remoteListCts = cts;
        _remoteFolder = folder;
        _remoteFiles = [];
        _remoteLoading = true;
        _remoteError = null;
        _selectedRemoteFiles.Clear();
        _fileScroll.Offset = 0f;
        _actions.Invalidate();

        _ = Task.Run(async () =>
        {
            try
            {
                var list = await phone.Operations.OpenFiles(device).ListAsync(folder, cts.Token).ConfigureAwait(false);
                cts.Token.ThrowIfCancellationRequested();
                _actions.Host.TryPost(() =>
                {
                    if (!ReferenceEquals(_remoteListCts, cts) || !Equals(_activeDevice, device)) return;
                    _remoteFiles = _choosingPhoneFolder ? list.Where(entry => entry.Directory).ToArray() : list;
                    _remoteError = null;
                });
            }
            catch (Exception error)
            {
                _actions.Host.TryPost(() =>
                {
                    if (!ReferenceEquals(_remoteListCts, cts)) return;
                    _remoteError = error is OperationCanceledException
                        ? L10n.T(deviceToken.IsCancellationRequested || phone.Lifetime.IsCancellationRequested ? "Phone.StatusCancelled" : "Phone.LatencyTimeout")
                        : PhonePreview.TranslateError(error);
                });
            }
            finally
            {
                if (!_actions.Host.TryPost(() =>
                {
                    if (ReferenceEquals(_remoteListCts, cts))
                    {
                        _remoteListCts = null;
                        _remoteLoading = false;
                        if (_active) _actions.Invalidate();
                    }
                    cts.Dispose();
                })) cts.Dispose();
            }
        });
    }

    private static void CancelCts(ref CancellationTokenSource? cts)
    {
        var old = cts;
        cts = null;
        if (old != null)
        {
            try { old.Cancel(); } catch { }
            old.Dispose();
        }
    }
}
#endif
