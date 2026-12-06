#if SONICROUTE_PHONE
using System.Diagnostics;
using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PhoneDevicePageView
{
    private bool _bluetoothConnectionChoice;
    private UiTransition _bluetoothSwitch;
    private bool IsBluetoothPage => IsConnectionPage && _bluetoothConnectionChoice;

    private float RenderBluetoothConnection(D2dTarget g, UiThemePalette theme, float x, float y, float w)
    {
        var receiver = _actions.Host.Bluetooth;
        bool supported = BluetoothReceiver.IsSupported && receiver != null;
        bool enabled = supported && receiver!.Enabled;
        const float pad = DeviceCardPadding;
        float inner = MathF.Max(1f, w - pad * 2f);
        string title = L10n.T("Bluetooth.Enable");
        string guide = L10n.T(supported ? "Bluetooth.PairGuide" : "Bluetooth.Unsupported");
        float guideHeight = PhoneTextHeight(guide, inner);
        var card = new UiRect(x, y, w, pad * 2 + 23f + guideHeight + (supported ? DeviceControlHeight + 10f : 0f));
        UiPrimitives.DrawCard(g, theme, card, DeviceCardRadius);
        var toggle = new UiRect(card.Right - pad - 38f, y + pad - 1f, 38f, 23f);
        var heading = new UiRect(x + pad, y + pad, MathF.Max(1f, toggle.X - x - pad - 6f), 22f);
        g.DrawText(title, heading, theme.TextPrimary, DeviceHeadingSize, 600);
        UiPrimitives.DrawSwitch(g, theme, _hit, "bluetooth.enable", toggle, enabled, supported,
            position: _bluetoothSwitch.Running ? _bluetoothSwitch.Value : null);
        _hit.DescribeControl("bluetooth.enable", toggle, title, UiAccessibleRole.CheckBox, enabled, supported);
        g.DrawText(guide, new UiRect(x + pad, heading.Bottom + 1f, inner, guideHeight), theme.TextSecondary, 12f, wrap: true);
        if (supported)
        {
            string settings = L10n.T("Bluetooth.OpenSettings");
            UiPrimitives.DrawSecondaryButton(g, theme, _hit, "bluetooth.settings",
                new UiRect(x + pad, card.Bottom - pad - DeviceControlHeight, MathF.Min(inner, PhoneTextWidth(settings, 12.5f) + 44f),
                    DeviceControlHeight), settings, icon: UiIcon.Bluetooth);
        }
        y = card.Bottom + DeviceCardGap;
        if (!enabled) return y;
        var devices = receiver!.Devices;
        if (devices.Length == 0 || receiver.DiscoveryFailed)
        {
            string message = L10n.T(receiver.DiscoveryFailed ? "Bluetooth.DiscoveryFailed" : "Bluetooth.NoDevices");
            float height = PhoneTextHeight(message, inner);
            g.DrawText(message, new UiRect(x + pad, y + 4f, inner, height), theme.TextSecondary, 12f, wrap: true);
            y += height + DeviceCardGap;
        }
        foreach (var device in devices) y = RenderBluetoothDevice(g, theme, x, y, w, device);
        return y;
    }

    private float RenderBluetoothDevice(D2dTarget g, UiThemePalette theme, float x, float y, float w, BluetoothDeviceRow device)
    {
        const float pad = DeviceCardPadding;
        bool disconnect = device.CanDisconnect;
        string reconnect = L10n.T("Bluetooth.AutoReconnect");
        float labelWidth = PhoneTextWidth(reconnect, 12.5f) + 2f;
        var card = new UiRect(x, y, w, 64f);
        UiPrimitives.DrawCard(g, theme, card, DeviceCardRadius);
        var icon = new UiRect(x + pad, card.CenterY - 19f, 38f, 38f);
        g.FillRoundedRect(icon, 8f, theme.Overlay);
        g.DrawIcon(UiIcon.Bluetooth, icon.Deflate(8f), theme.TextSecondary, 1.7f);

        var button = DeviceConnectionButtons.AlignRight(card.Right - pad, card.CenterY);
        var toggle = BluetoothDeviceControls.ReconnectBounds(button);
        float left = icon.Right + 9f;
        float labelSpace = toggle.X - left - 100f;
        var label = labelSpace >= labelWidth + 5f
            ? new UiRect(toggle.X - labelWidth - 5f, toggle.Y, labelWidth, toggle.Height)
            : default;
        BluetoothDeviceControls.DrawReconnect(g, theme, _hit, "bluetooth.reconnect:" + device.Key, label, toggle,
            reconnect, device.AutoReconnect, device.Available);
        _deviceConnectionButtons.Draw(g, theme, _hit, (disconnect ? "bluetooth.disconnect:" : "bluetooth.connect:") + device.Key,
            button, BluetoothDeviceControls.ConnectionState(device), device.Available && device.State != BluetoothReceiveState.Disconnecting);

        float width = MathF.Max(1f, (label.IsEmpty ? toggle.X : label.X) - left - 8f);
        var heading = new UiRect(left, y + 10f, width, 22f);
        string status = device.StatusLabel;
        g.DrawText(device.Name, heading, theme.TextPrimary, DeviceHeadingSize, 600);
        _hit.DescribeText("bluetooth.device:" + device.Key, heading, device.Name + " · " + status);
        g.DrawText(status, new UiRect(left, heading.Bottom, width, 20f), theme.TextSecondary, 12f);
        return card.Bottom + DeviceCardGap;
    }

    private bool HandleBluetoothAction(string id)
    {
        if (id == BluetoothConnectionTab)
        {
            SwitchSection(connection: true, bluetooth: true);
            return true;
        }
        if (!IsBluetoothPage || _actions.Host.Bluetooth is not { } receiver) return false;
        switch (id)
        {
            case "bluetooth.enable":
                bool previous = receiver.Enabled;
                receiver.SetEnabled(!previous);
                UiSegmentedSwitch.SlideSelection(ref _bluetoothSwitch, previous ? 1 : 0, receiver.Enabled ? 1 : 0, milliseconds: 165);
                break;
            case "bluetooth.settings":
                try { Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true })?.Dispose(); }
                catch (Exception error)
                {
                    ExceptionDiagnostics.Record("Bluetooth.Settings", error);
                    _actions.ShowNotice(L10n.T("Bluetooth.SettingsFailed"));
                }
                break;
            default:
                int separator = id.IndexOf(':');
                if (separator < 0) return false;
                string key = id[(separator + 1)..];
                switch (id[..separator])
                {
                    case "bluetooth.connect": receiver.Connect(key); break;
                    case "bluetooth.disconnect": _ = receiver.DisconnectAsync(key); break;
                    case "bluetooth.reconnect": receiver.ToggleReconnect(key); break;
                    default: return false;
                }
                break;
        }
        _actions.Invalidate();
        return true;
    }
}

internal static class BluetoothDeviceControls
{
    internal static DeviceConnectionState ConnectionState(BluetoothDeviceRow device) => device.State switch
    {
        BluetoothReceiveState.Connecting => DeviceConnectionState.Connecting,
        BluetoothReceiveState.Waiting => DeviceConnectionState.Waiting,
        BluetoothReceiveState.Disconnecting => DeviceConnectionState.Disconnecting,
        _ => device.CanDisconnect ? DeviceConnectionState.Disconnect : DeviceConnectionState.Connect,
    };

    internal static UiRect ReconnectBounds(UiRect button) =>
        new(button.X - DeviceConnectionButtons.Gap - 38f, button.CenterY - 12f, 38f, 24f);

    internal static void DrawReconnect(D2dTarget g, UiThemePalette theme, UiHitMap hit, string id, UiRect label,
        UiRect toggle, string text, bool isOn, bool enabled)
    {
        if (!label.IsEmpty)
            g.DrawText(text, label, theme.TextSecondary, 12.5f, 400, UiTextAlign.Trailing, UiVertAlign.Center);
        UiPrimitives.DrawSwitch(g, theme, hit, id, toggle, isOn, enabled, tooltip: text);
        if (!enabled) hit.Add("disabled." + id, toggle, UiCursorKind.Arrow, text);
        hit.DescribeControl(id, toggle, text, UiAccessibleRole.CheckBox, isOn, enabled);
    }
}
#endif
