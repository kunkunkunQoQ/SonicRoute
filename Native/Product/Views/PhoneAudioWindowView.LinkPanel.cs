#if SONICROUTE_PHONE
using System.Diagnostics;
using SonicRoute.AirPlay;
using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PhoneAudioWindowView
{
    private const string LinkBluetooth = "companion.link.bluetooth";
    private const string LinkWindows = "companion.link.windows";
    private const string LinkAirPlay = "companion.airplay.toggle";
    private const float LinkRowGap = 5f, LinkDeviceHeight = 46f;
    private bool _linkWired, _linkWindowsBusy;
    private (string PeerId, DeviceConnectionState State)? _linkWindowsConnectionAction;
    private DeviceConnectionButtons _linkConnectionButtons;
    private UiTransition _linkBluetoothSwitch, _linkWindowsSwitch, _linkAirPlaySwitch;

    private static UiRect LinkPanelBounds(float width, float height) =>
        new(PanelPaddingX, PanelPaddingY, width - 2 * PanelPaddingX, MathF.Max(1f, height - 2 * PanelPaddingY - 42f));

    private void RefreshLinkSubscriptions()
    {
        if (!_linkSelected || !IsVisible)
        {
            DetachLinkSubscriptions();
            return;
        }
        if (_linkWired) return;
        _linkWired = true;
        _airPlay.Attach();
        _linkBluetoothSwitch.Set(_host.Bluetooth?.Enabled == true ? 1f : 0f);
        _linkWindowsSwitch.Set(_host.Windows?.Listening == true ? 1f : 0f);
        _linkAirPlaySwitch.Set(_host.AirPlay.Enabled ? 1f : 0f);
        if (_host.Bluetooth is { } receiver)
        {
            receiver.DevicesChanged += OnCompanionDevicesChanged;
            receiver.RefreshDeviceList();
        }
    }

    private void DetachLinkSubscriptions()
    {
        if (!_linkWired) return;
        _linkWired = false;
        _airPlay.Detach();
        if (_host.Bluetooth is { } receiver) receiver.DevicesChanged -= OnCompanionDevicesChanged;
        _linkBluetoothSwitch = _linkWindowsSwitch = _linkAirPlaySwitch = default;
        _linkConnectionButtons.BeginRender(animate: false);
    }

    protected override bool HasAnimatedPanelContent =>
#if SONICROUTE_HOLIDAYS
        _holiday?.NeedsAnimation == true ||
#endif
        _linkBluetoothSwitch.Running || _linkWindowsSwitch.Running || _linkAirPlaySwitch.Running || _linkConnectionButtons.Running;

#if SONICROUTE_HOLIDAYS
    protected override bool WasHolidayOnlyAdvance => _holidayOnlyAdvance;

    protected override long SlowFrameInterval =>
        _holiday == null || _windowActive || _holiday.NeedsFastAnimation || InputMap?.HasInteractionAnimation == true ||
        _linkBluetoothSwitch.Running || _linkWindowsSwitch.Running || _linkAirPlaySwitch.Running || _linkConnectionButtons.Running
            ? 0 : MonitorFrameInterval * 2;
#endif

    protected override bool AdvancePanelContent(long now)
    {
#if SONICROUTE_HOLIDAYS
        bool holidayFrame = _holiday?.Advance(now) == true;
#else
        bool holidayFrame = false;
#endif
        bool uiChanged = _linkBluetoothSwitch.Advance(now)
            | _linkWindowsSwitch.Advance(now)
            | _linkAirPlaySwitch.Advance(now)
            | _linkConnectionButtons.Advance(now);
#if SONICROUTE_HOLIDAYS
        _holidayOnlyAdvance = holidayFrame && !uiChanged;
#endif
        return holidayFrame || uiChanged;
    }

    private string LinkPanelStatus()
    {
        bool enabled = _host.Bluetooth?.Enabled == true || _host.Windows?.Listening == true || _host.AirPlay.Enabled;
        return L10n.T(enabled ? "Phone.ReportingOn" : "Phone.AirPlayOff");
    }

    private void RenderLinkPanel(D2dTarget g, UiRect bounds)
    {
        _linkConnectionButtons.BeginRender(PanelAnimationsEnabled);
        if (CrossDeviceDragHost.DraggedApp?.ProcessName == "airplay:receiver")
        {
            DrawReturnOverlay(g, bounds, _externalDragHoverZone == DisconnectAirPlay, airPlay: true);
            return;
        }

        var bluetooth = _host.Bluetooth;
        var windows = _host.Windows;
        var airPlay = _host.AirPlay.Status;
        bool bluetoothSupported = BluetoothReceiver.IsSupported && bluetooth != null;
        bool bluetoothEnabled = bluetoothSupported && bluetooth!.Enabled;
        bool windowsEnabled = windows?.Listening == true;
        bool airPlayChanging = airPlay.Stage is AirPlayStage.Starting or AirPlayStage.Stopping;

        var bluetoothDevices = bluetooth?.Devices ?? [];
        var windowsDevices = windows?.Devices ?? [];
        string? sender = airPlay.Stage == AirPlayStage.Connected
            ? airPlay.Sender ?? _host.AirPlay.Source?.Name ?? "AirPlay" : null;
        int deviceCount = bluetoothDevices.Length + windowsDevices.Length + (sender == null ? 0 : 1);
        float rowsHeight = deviceCount == 0 ? 28f + LinkRowGap : deviceCount * (LinkDeviceHeight + LinkRowGap);

        const float switchHeight = 34f, switchGroupHeight = 3 * switchHeight + 12f, inset = 8f;
        const float airPlaySubGap = 2f, airPlaySubBottomPad = 8f;
        float width = bounds.Width;
        _scroll.ViewportHeight = bounds.Height;
        _scroll.ContentHeight = MeasureContent(width, out float switchesHeight, out float settingsHeight, out float activityHeight);
        if (_scroll.MaxOffset > .5f)
        {
            width -= UiMetrics.ScrollBarWidth + 2f;
            _scroll.ContentHeight = MeasureContent(width, out switchesHeight, out settingsHeight, out activityHeight);
        }
        _scroll.Clamp();

        g.PushClip(bounds);
        _hit.PushClip(bounds);
        float y = bounds.Y - _scroll.Offset;
        var switches = new UiRect(bounds.X, y, width, switchesHeight);
        UiPrimitives.DrawCard(g, _theme, switches, 10f);
        var row = new UiRect(switches.X + inset, switches.Y + 6f, switches.Width - 2 * inset, switchHeight);
        DrawLinkSwitch(g, row, LinkBluetooth, "Bluetooth.Enable", UiIcon.Bluetooth,
            bluetoothEnabled, bluetoothSupported, ref _linkBluetoothSwitch);
        row = row.Offset(0f, switchHeight);
        DrawLinkSwitch(g, row, LinkWindows, "WindowsLink.Enable", WindowsLinkUi.DeviceIcon,
            windowsEnabled, windows != null && !_linkWindowsBusy, ref _linkWindowsSwitch);
        row = row.Offset(0f, switchHeight);
        DrawLinkSwitch(g, row, LinkAirPlay, "Phone.AirPlayReceive", UiIcon.AirPlay,
            _host.AirPlay.Enabled || airPlay.Stage == AirPlayStage.Starting, !airPlayChanging, ref _linkAirPlaySwitch);

        if (settingsHeight > 0f)
        {
            _airPlay.Render(g, _theme, _hit, new UiRect(row.X, row.Bottom + airPlaySubGap, row.Width, settingsHeight),
                AirPlayReceiverSection.Preferences);
        }

        y = switches.Bottom + LinkRowGap;
        foreach (var device in bluetoothDevices)
        {
            var card = new UiRect(bounds.X, y, width, LinkDeviceHeight);
            if (card.Bottom > bounds.Y && card.Y < bounds.Bottom) RenderLinkBluetoothDevice(g, card, device, bluetoothEnabled);
            y = card.Bottom + LinkRowGap;
        }
        foreach (var peer in windowsDevices)
        {
            var card = new UiRect(bounds.X, y, width, LinkDeviceHeight);
            if (card.Bottom > bounds.Y && card.Y < bounds.Bottom) RenderLinkWindowsDevice(g, card, peer, windowsEnabled);
            y = card.Bottom + LinkRowGap;
        }
        if (sender != null)
        {
            var card = new UiRect(bounds.X, y, width, LinkDeviceHeight);
            if (card.Bottom > bounds.Y && card.Y < bounds.Bottom) RenderLinkAirPlayDevice(g, card, sender, airPlay);
            y = card.Bottom + LinkRowGap;
        }
        if (bluetoothDevices.Length == 0 && windowsDevices.Length == 0 && sender == null)
        {
            string message = L10n.T(bluetooth?.DiscoveryFailed == true ? "Bluetooth.DiscoveryFailed" : "Phone.LinkNoDevices");
            var empty = new UiRect(bounds.X + 8f, y, width - 16f, 28f);
            g.DrawText(message, empty, _theme.TextSecondary, 11f);
            _hit.DescribeText("companion.link.empty", empty, message);
            y += rowsHeight;
        }

        if (activityHeight > 0f)
        {
            var details = new UiRect(bounds.X, y, width, activityHeight);
            if (details.Bottom > bounds.Y && details.Y < bounds.Bottom)
            {
                UiPrimitives.DrawCard(g, _theme, details, 10f);
                _airPlay.Render(g, _theme, _hit, details.Deflate(inset), AirPlayReceiverSection.Activity);
            }
        }
        _hit.PopClip();
        g.PopClip();
        _scroll.Draw(g, _theme, _hit, "companion.scroll", bounds);
        if (_linkConnectionButtons.Running) RequestAnimationFrame();

        float MeasureContent(float contentWidth, out float switchesCardHeight, out float settings, out float activity)
        {
            float inner = contentWidth - 2 * inset;
            settings = _airPlay.MeasureHeight(inner, AirPlayReceiverSection.Preferences);
            switchesCardHeight = settings > 0f
                ? 6f + 3 * switchHeight + airPlaySubGap + settings + airPlaySubBottomPad
                : switchGroupHeight;
            activity = _airPlay.MeasureHeight(inner, AirPlayReceiverSection.Activity);
            activity = activity > 4f ? activity + 2 * inset : 0f;
            return switchesCardHeight + LinkRowGap + rowsHeight + activity;
        }
    }

    private void DrawLinkSwitch(D2dTarget g, UiRect row, string id, string labelKey, UiIcon icon, bool on, bool enabled,
        ref UiTransition transition)
    {
        float target = on ? 1f : 0f;
        if (transition.Value != target || transition.Running)
            transition.RetargetSoft(target, Stopwatch.GetTimestamp(), PanelAnimationsEnabled ? 165 : 0);
        if (transition.Running) RequestAnimationFrame();

        string label = L10n.T(labelKey);
        var toggle = new UiRect(row.Right - 38f, row.CenterY - 12f, 38f, 24f);
        g.DrawIcon(icon, new UiRect(row.X + 4f, row.CenterY - 8f, 16f, 16f), _theme.TextPrimary, 1.6f);
        g.DrawText(label, new UiRect(row.X + 29f, row.Y, toggle.X - row.X - 35f, row.Height), _theme.TextPrimary, 12.5f, 600);
        UiPrimitives.DrawSwitch(g, _theme, _hit, id, toggle, on, enabled, transition.Running ? transition.Value : null);
        _hit.DescribeControl(id, toggle, label, UiAccessibleRole.CheckBox, on, enabled);
    }

    private void RenderLinkBluetoothDevice(D2dTarget g, UiRect card, BluetoothDeviceRow device, bool enabled)
    {
        const string prefix = "companion.link.bluetooth.";
        var button = DeviceConnectionButtons.AlignRight(card.Right - 8f, card.CenterY);
        var toggle = BluetoothDeviceControls.ReconnectBounds(button);
        DrawLinkDevice(g, card, UiIcon.Bluetooth, device.Name, device.StatusLabel, toggle.X - 6f,
            prefix + "device:" + device.Key);
        BluetoothDeviceControls.DrawReconnect(g, _theme, _hit, prefix + "reconnect:" + device.Key,
            default, toggle, L10n.T("Bluetooth.AutoReconnect"), device.AutoReconnect, enabled && device.Available);
        _linkConnectionButtons.Draw(g, _theme, _hit, prefix + (device.CanDisconnect ? "disconnect:" : "connect:") + device.Key,
            button, BluetoothDeviceControls.ConnectionState(device),
            enabled && device.Available && device.State != BluetoothReceiveState.Disconnecting);
    }

    private void RenderLinkWindowsDevice(D2dTarget g, UiRect card, WindowsLinkDevice peer, bool enabled)
    {
        const string prefix = "companion.link.windows.";
        var state = WindowsLinkUi.ConnectionState(peer, _linkWindowsConnectionAction);
        var button = DeviceConnectionButtons.AlignRight(card.Right - 8f, card.CenterY);
        DrawLinkDevice(g, card, WindowsLinkUi.DeviceIcon, peer.Name, WindowsLinkUi.ConnectionStatus(peer, state),
            button.X - 6f, prefix + "device:" + peer.Id, openApps: peer.Connected);
        _linkConnectionButtons.Draw(g, _theme, _hit, prefix + (peer.Connected ? "disconnect:" : "connect:") + peer.Id,
            button, state, enabled && !_linkWindowsBusy);
    }

    private void RenderLinkAirPlayDevice(D2dTarget g, UiRect card, string sender, AirPlayStatus status)
    {
        var button = DeviceConnectionButtons.AlignRight(card.Right - 8f, card.CenterY);
        string label = status.Mirroring ? AirPlayReceiverViewControl.GetStatusMessage(status) ?? sender
            : AirPlayReceiverViewControl.GetStageLabel(status);
        DrawLinkDevice(g, card, UiIcon.AirPlay, sender, label, button.X - 6f, "companion.airplaygrip",
            airPlayGrip: _host.AirPlay.Source != null);
        _linkConnectionButtons.Draw(g, _theme, _hit, "companion.link.airplay.disconnect", button,
            DeviceConnectionState.Disconnect, enabled: true);
    }

    private void DrawLinkDevice(D2dTarget g, UiRect card, UiIcon icon, string name, string status, float right, string id,
        bool openApps = false, bool airPlayGrip = false)
    {
        UiPrimitives.DrawCard(g, _theme, card, 9f);
        var iconBox = new UiRect(card.X + 8f, card.Y + 9f, 28f, 28f);
        g.FillRoundedRect(iconBox, 7f, _theme.Overlay);
        g.DrawIcon(icon, iconBox.Deflate(6f), _theme.TextSecondary, 1.6f);
        float x = iconBox.Right + 7f;
        var title = new UiRect(x, card.Y + 5f, MathF.Max(1f, right - x), 19f);
        var description = new UiRect(x, title.Bottom, title.Width, 16f);
        g.DrawText(name, title, _theme.TextPrimary, 12f, 600);
        g.DrawText(status, description, _theme.TextSecondary, 10.5f);
        var target = new UiRect(iconBox.X, card.Y + 4f, MathF.Max(1f, right - iconBox.X), 37f);
        string accessibleName = name + " · " + status;
        if (openApps)
        {
            _hit.Add(id, target, UiCursorKind.Hand, L10n.T("Nav.Apps"));
            _hit.DescribeControl(id, target, accessibleName, UiAccessibleRole.Button, null, true);
        }
        else
        {
            if (airPlayGrip) _hit.Add(id, target, UiCursorKind.Hand, L10n.T("Phone.AirPlayDragToWindows"));
            _hit.DescribeText(id, title, accessibleName);
        }
    }

    private bool HandleLinkPanelAction(string id, UiRect bounds)
    {
        if (_airPlay.HandleClick(id, bounds)) return true;
        var bluetooth = _host.Bluetooth;
        var windows = _host.Windows;
        switch (id)
        {
            case LinkBluetooth when bluetooth != null:
                bluetooth.SetEnabled(!bluetooth.Enabled);
                return true;
            case LinkWindows when windows != null:
                RunLinkWindowsAction(() => windows.SetEnabledAsync(!windows.Listening));
                return true;
            case "companion.link.airplay.disconnect":
                _host.AirPlay.Disconnect();
                return true;
        }

        int separator = id.IndexOf(':');
        if (separator < 0) return false;
        string key = id[(separator + 1)..];
        switch (id[..separator])
        {
            case "companion.link.bluetooth.connect" when bluetooth != null: bluetooth.Connect(key); break;
            case "companion.link.bluetooth.disconnect" when bluetooth != null: _ = bluetooth.DisconnectAsync(key); break;
            case "companion.link.bluetooth.reconnect" when bluetooth != null: bluetooth.ToggleReconnect(key); break;
            case "companion.link.windows.connect" when windows != null:
                RunLinkWindowsAction(() => windows.ConnectAsync(key), (key, DeviceConnectionState.Connecting));
                break;
            case "companion.link.windows.disconnect" when windows != null:
                RunLinkWindowsAction(() => windows.DisconnectAsync(key), (key, DeviceConnectionState.Disconnecting));
                break;
            case "companion.link.windows.device" when windows?.Connected(key) != null: SelectDevice(WindowsChoice + key); break;
            default: return false;
        }
        return true;
    }

    private async void RunLinkWindowsAction(Func<Task> work,
        (string PeerId, DeviceConnectionState State)? connection = null)
    {
        if (_linkWindowsBusy) return;
        _linkWindowsBusy = true;
        _linkWindowsConnectionAction = connection;
        Invalidate();
        string? error = null;
        try { await Task.Run(work).ConfigureAwait(false); }
        catch (Exception failure)
        {
            if (failure is not OperationCanceledException) ExceptionDiagnostics.Record("WindowsLink.Action", failure);
            error = WindowsLinkUi.Error(failure);
        }
        _host.TryPost(() =>
        {
            _linkWindowsBusy = false;
            _linkWindowsConnectionAction = null;
            if (!IsVisible || !_linkSelected) return;
            if (error != null) _host.PublishOsd("Windows", error, success: false);
            Invalidate();
        });
    }
}
#endif
