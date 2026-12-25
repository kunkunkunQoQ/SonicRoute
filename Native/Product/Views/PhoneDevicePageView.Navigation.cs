#if SONICROUTE_PHONE
using SonicRoute.AirPlay;
using SonicRoute.AndroidAudio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PhoneDevicePageView
{
    private const string ConfigureTab = "phone.tabs.configure";
    private const string ConnectTab = "phone.tabs.connect";
    private const string RefreshDevice = "phone.refresh";
    private const string DeviceProfilePrefix = "phone.profile:";
    private const string AndroidConnectionTab = "phone.connchoice.android";
    private const string AirPlayConnectionTab = "phone.connchoice.airplay";
    private const string WindowsConnectionTab = "phone.connchoice.windows";
    private const string BluetoothConnectionTab = "phone.connchoice.bluetooth";
    private static readonly UiSwitchSegment[] DeviceSegments =
    [
        new(ConfigureTab, "Phone.ConfigureTab", UiIcon.Settings),
        new(ConnectTab, "Phone.ConnectTab", UiIcon.Link)
    ];
    private static readonly UiSwitchSegment[] PlatformSegments =
    [
        new(AndroidConnectionTab, "Phone.SrapTab", UiIcon.Android),
        new(AirPlayConnectionTab, "AirPlay", UiIcon.AirPlay),
        new(WindowsConnectionTab, "Windows", UiIcon.Windows),
        new(BluetoothConnectionTab, "Bluetooth.Tab", UiIcon.Bluetooth)
    ];
    private readonly float[] _deviceTabWidths = new float[DeviceSegments.Length];
    private readonly float[] _platformTabWidths = new float[PlatformSegments.Length];
    private UiRect _deviceTabsBounds, _platformTabsBounds;
    private UiTransition _deviceTabSlide, _platformTabSlide;
    private DeviceConnectionButtons _deviceConnectionButtons;
    private readonly UiSegmentedSwitchMotion _textSwitches = new();
    private int SelectedDeviceTab => IsConnectionPage ? 1 : 0;
    private int SelectedPlatformTab => _bluetoothConnectionChoice ? 3 : _windowsConnectionChoice ? 2 : _airPlayConnectionChoice ? 1 : 0;
    private UiRect _deviceDockArea;
    private AndroidPhoneProfile[] _deviceProfiles = [];

    private UiRect RenderDeviceTabs(D2dTarget g, UiThemePalette theme, UiRect area)
    {
        const float gap = 8f, height = 32f;
        string refresh = L10n.T("Apps.Refresh");
        bool showRefresh = !IsWindowsPage && (!IsConnectionPage || !_airPlayConnectionChoice);
        float refreshWidth = showRefresh ? PhoneTextWidth(refresh, 12.5f) + 24f : 0f;
        float rightReserved = showRefresh ? refreshWidth + gap : 0f;
        _platformTabsBounds = default;

        float deviceRowAvail = MathF.Max(1f, area.Width - rightReserved);
        _deviceTabsBounds = MeasureNavigationTabs(new UiRect(area.X, area.Y, deviceRowAvail, height),
            DeviceSegments, _deviceTabWidths);
        DrawNavigationTabs(g, theme, platform: false, registerTargets: true);

        if (showRefresh)
        {
            bool canRefresh = IsBluetoothPage ? _actions.Host.Bluetooth?.Enabled == true
                : IsConnectionPage || _actions.Host.Phone.Store.Profile.LastDevice != null;
            UiPrimitives.DrawSecondaryButton(g, theme, _hit, RefreshDevice,
                new UiRect(area.Right - refreshWidth, area.Y, refreshWidth, height), refresh, enabled: canRefresh && !_busy && !PairInProgress);
        }

        float usedHeight = height;
        if (IsConnectionPage)
        {
            float platformNeeded = MeasureNavigationWidth(PlatformSegments, _platformTabWidths, extraPerSegment: 36f);
            float inlineLeft = _deviceTabsBounds.Right + gap;
            float inlineAvail = area.Right - rightReserved - inlineLeft;
            if (inlineAvail >= platformNeeded)
            {
                _platformTabsBounds = new UiRect(inlineLeft, area.Y, platformNeeded, height);
            }
            else
            {
                float row2Y = area.Y + height + 6f;
                _platformTabsBounds = new UiRect(area.X, row2Y, MathF.Min(platformNeeded, area.Width), height);
                usedHeight = height + 6f + height;
            }
            DrawNavigationTabs(g, theme, platform: true, registerTargets: true);
        }

        return area.Deflate(0f, usedHeight + 10f, 0f, 0f);
    }

    private static float MeasureNavigationWidth(ReadOnlySpan<UiSwitchSegment> segments, Span<float> widths, float extraPerSegment = 32f)
    {
        float total = 0f;
        for (int i = 0; i < segments.Length; i++)
        {
            widths[i] = PhoneTextWidth(L10n.T(segments[i].LabelKey), 11f, 600) + extraPerSegment;
            total += widths[i];
        }
        for (int i = 0; i < widths.Length; i++) widths[i] /= total;
        return total + UiSegmentedSwitch.Padding * 2f;
    }

    private static UiRect MeasureNavigationTabs(UiRect area, ReadOnlySpan<UiSwitchSegment> segments, Span<float> widths, float extraPerSegment = 32f)
    {
        float needed = MeasureNavigationWidth(segments, widths, extraPerSegment);
        return area with { Width = MathF.Min(needed, area.Width) };
    }

    private UiColor? PlatformIndicatorColor(int index, UiThemePalette theme)
    {
        return index switch
        {
            0 => _nearbyPairing != null || _appCandidates.Length > 0 ? theme.Accent : null,
            1 => _actions.Host.AirPlay.Status.Stage == AirPlayStage.Connected
                ? theme.Success
                : _actions.Host.AirPlay.Enabled || _actions.Host.AirPlay.Status.Stage is AirPlayStage.Waiting or AirPlayStage.Starting
                    ? theme.Accent
                    : null,
            2 => _actions.Host.Windows is { Listening: true } link
                ? (link.Devices.Any(peer => peer.Connected) ? theme.Success : theme.Accent)
                : null,
            3 => _actions.Host.Bluetooth is { Enabled: true } bt
                ? (bt.Devices.Any(dev => dev.Connected) ? theme.Success : theme.Accent)
                : null,
            _ => null,
        };
    }

    private void DrawNavigationTabs(D2dTarget g, UiThemePalette theme, bool platform, bool registerTargets)
    {
        var bounds = platform ? _platformTabsBounds : _deviceTabsBounds;
        if (bounds.Width <= 2f * UiSegmentedSwitch.Padding) return;
        int selected = platform ? SelectedPlatformTab : SelectedDeviceTab;
        var slide = platform ? _platformTabSlide : _deviceTabSlide;
        UiSegmentedSwitch.Draw(g, theme, _hit, bounds, platform ? PlatformSegments : DeviceSegments,
            platform ? _platformTabWidths : _deviceTabWidths, selected, slide.Running ? slide.Value : selected,
            registerTargets: registerTargets);

        if (!platform) return;
        var inner = bounds.Deflate(UiSegmentedSwitch.Padding);
        float cellX = inner.X;
        for (int i = 0; i < PlatformSegments.Length; i++)
        {
            float cellW = inner.Width * _platformTabWidths[i];
            if (PlatformIndicatorColor(i, theme) is UiColor dotColor)
                g.FillEllipse(cellX + cellW - 5.5f, inner.Y + 5.5f, 2.5f, 2.5f, dotColor);
            cellX += cellW;
        }
    }

    private void UpdateNavigationSelection(bool wasConnection, int previousPlatform)
    {
        if (!_active || !_actions.OwnerWindow.IsVisible)
        {
            ResetNavigationSelection();
            return;
        }
        UiSegmentedSwitch.SlideSelection(ref _deviceTabSlide, wasConnection ? 1 : 0, SelectedDeviceTab);
        if (wasConnection && IsConnectionPage)
            UiSegmentedSwitch.SlideSelection(ref _platformTabSlide, previousPlatform, SelectedPlatformTab);
        else _platformTabSlide.Set(SelectedPlatformTab);
    }

    private void ResetNavigationSelection()
    {
        _deviceTabSlide.Set(SelectedDeviceTab);
        _platformTabSlide.Set(SelectedPlatformTab);
    }

    public bool NeedsAnimationPatch => _deviceTabSlide.Running || _platformTabSlide.Running ||
        _deviceConnectionButtons.Running || _textSwitches.Running;

    public void FinishAnimationPatches()
    {
        ResetNavigationSelection();
        _deviceConnectionButtons.BeginRender(animate: false);
        _bluetoothSwitch.Set(_actions.Host.Bluetooth?.Enabled == true ? 1f : 0f);
        _textSwitches.Finish();
    }

    public int AdvanceAnimationPatches(long now, Span<UiRect> patches)
    {
        int count = 0;
        if (_deviceTabSlide.Advance(now) && !_deviceTabsBounds.IsEmpty)
            patches[count++] = _deviceTabsBounds.Deflate(-1.5f);
        if (_platformTabSlide.Advance(now) && !_platformTabsBounds.IsEmpty)
            patches[count++] = _platformTabsBounds.Deflate(-1.5f);
        bool buttonMoved = _deviceConnectionButtons.Advance(now);
        bool switchMoved = _textSwitches.Advance(now);
        return buttonMoved || switchMoved ? -1 : count;
    }

    public void RenderAnimationPatch(D2dTarget g, UiThemePalette theme, UiRect patch) =>
        DrawNavigationTabs(g, theme, platform: patch == _platformTabsBounds.Deflate(-1.5f), registerTargets: false);

    public UiDockRail Dock { get; }

    public void RenderDock(D2dTarget g, UiThemePalette theme, UiHitMap hit, float navEdge)
    {
        if (_deviceDockArea.IsEmpty)
        {
            Dock.Hide();
            return;
        }

        var area = new UiRect(navEdge, _deviceDockArea.Y, _deviceDockArea.Right - navEdge, _deviceDockArea.Height);
        Dock.Render(g, theme, hit, area, _deviceProfiles.Length + _windowsProfiles.Length, GetDeviceDockItem);
    }

    private UiDockRail.Item GetDeviceDockItem(int index)
    {
        if (index >= _deviceProfiles.Length)
        {
            var peer = _windowsProfiles[index - _deviceProfiles.Length];
            bool active = _windowsConfigId == peer.Id;
            return new UiDockRail.Item(DeviceProfilePrefix + WindowsProfile + peer.Id, peer.Name,
                new UiItemIcon(null, UiIcon.Monitor, GlyphInset: 0.05f), active, active, !peer.Connected, WindowsLinkUi.ConnectionStatus(peer));
        }
        var phone = _actions.Host.Phone;
        var profile = _deviceProfiles[index];
        var channels = phone.Connections.Get(profile.LastDevice);
        var device = channels.Device;
        string status = PhoneAppPresentation.ConnectionLabel(profile, device, channels is { Adb: not null, App: not null },
            phone.PendingConnection(profile), phone.GetOfflineHint(profile), compact: true);
        bool selected = _windowsConfigId == null && phone.Store.Profile.Id == profile.Id;
        return new UiDockRail.Item(DeviceProfilePrefix + profile.Id, phone.Store.GetProfileDisplayName(profile),
            new UiItemIcon(null, UiIcon.Phone, GlyphInset: 0.05f), selected, selected, device == null, status);
    }
    private bool HandleDeviceNavigation(string id)
    {
        switch (id)
        {
            case ConfigureTab: ShowConfigurationPage(); return true;
            case ConnectTab: if (!IsConnectionPage) ShowConnectionPage(); return true;
            case RefreshDevice: RefreshFromUser(); return true;
        }
        if (!id.StartsWith(DeviceProfilePrefix, StringComparison.Ordinal)) return false;
        string profile = id[DeviceProfilePrefix.Length..];
        if (profile.StartsWith(WindowsProfile, StringComparison.Ordinal))
            SwitchSection(connection: false, windowsId: profile[WindowsProfile.Length..]);
        else ShowConfigurationPage(profile);
        return true;
    }

    private void CompleteDeviceConnection()
    {
        bool wasConnection = IsConnectionPage;
        int previousPlatform = SelectedPlatformTab;
        _showConnection = false;
        _airPlayConnectionChoice = false;
        _windowsConnectionChoice = false;
        _bluetoothConnectionChoice = false;
        _windowsConfigId = null;
        _scroll.Offset = 0f;
        UpdateNavigationSelection(wasConnection, previousPlatform);
    }
}
#endif
