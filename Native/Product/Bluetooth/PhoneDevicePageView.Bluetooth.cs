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
        var devices = enabled ? receiver!.Devices : [];
        int connectedCount = devices.Count(dev => dev.Connected);

        const float pad = DeviceCardPadding, iconSide = 34f, iconGap = 11f, switchW = 38f;
        float inner = MathF.Max(1f, w - pad * 2f);
        string title = L10n.T("Bluetooth.Enable");
        string settingsLabel = L10n.T("Bluetooth.OpenSettings");
        float settingsW = supported ? MathF.Min(inner * 0.46f, UiPrimitives.MeasureSecondaryButtonWidth(settingsLabel, 12f, hasIcon: true, minWidth: 90f)) : 0f;
        bool settingsInline = !supported || inner - iconSide - iconGap - settingsW - 10f - switchW - 12f >= 180f;

        float textX = x + pad + iconSide + iconGap;
        float textRight = x + w - pad - switchW - 10f - (supported && settingsInline ? settingsW + 10f : 0f);
        float textW = MathF.Max(40f, textRight - textX);
        string statusSub = !supported
            ? L10n.T("Bluetooth.Unsupported")
            : !enabled
                ? L10n.T("Bluetooth.Off") + " · " + L10n.T("Bluetooth.PairGuide")
                : (connectedCount > 0
                    ? string.Format(L10n.T("Bluetooth.ConnectedCount"), connectedCount)
                    : L10n.T("Bluetooth.On"))
                  + " · " + L10n.T("Bluetooth.PairGuide");
        float subH = PhoneTextHeight(statusSub, MathF.Max(1f, textW - 11f), 11.5f);
        float topBlockH = MathF.Max(iconSide, 20f + 2f + subH);
        float cardH = pad * 2f + topBlockH + (supported && !settingsInline ? 10f + 30f : 0f);

        var card = new UiRect(x, y, w, cardH);
        UiPrimitives.DrawCard(g, theme, card, DeviceCardRadius);

        float hy = y + pad;
        var iconBox = new UiRect(x + pad, hy + (topBlockH - iconSide) * 0.5f, iconSide, iconSide);
        DrawConnectionIconBadge(g, theme, iconBox, UiIcon.Bluetooth, active: enabled);

        var toggle = new UiRect(card.Right - pad - switchW, hy + (topBlockH - 23f) * 0.5f, switchW, 23f);
        UiPrimitives.DrawSwitch(g, theme, _hit, "bluetooth.enable", toggle, enabled, supported,
            position: _bluetoothSwitch.Running ? _bluetoothSwitch.Value : null);
        _hit.DescribeControl("bluetooth.enable", toggle, title, UiAccessibleRole.CheckBox, enabled, supported);

        if (supported)
        {
            var settingsRect = settingsInline
                ? new UiRect(toggle.X - 10f - settingsW, hy + (topBlockH - 30f) * 0.5f, settingsW, 30f)
                : new UiRect(x + pad, hy + topBlockH + 10f, MathF.Min(inner, settingsW + 10f), 30f);
            UiPrimitives.DrawSecondaryButton(g, theme, _hit, "bluetooth.settings", settingsRect, settingsLabel,
                fontSize: 12f, icon: UiIcon.Bluetooth, tooltip: settingsLabel);
        }

        var heading = new UiRect(textX, hy, textW, 20f);
        g.DrawText(title, heading, theme.TextPrimary, DeviceHeadingSize, 600, UiTextAlign.Leading, UiVertAlign.Center);

        UiColor dotCol = !enabled ? theme.TextSecondary : connectedCount > 0 ? theme.Success : theme.Accent;
        g.FillEllipse(textX + 3.5f, heading.Bottom + 9f, 3f, 3f, dotCol);
        g.DrawText(statusSub, new UiRect(textX + 11f, heading.Bottom + 2f, MathF.Max(1f, textW - 11f), subH),
            theme.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Top, wrap: true);

        y = card.Bottom + DeviceCardGap;
        if (!enabled) return y;

        const float rowH = 56f;
        if (devices.Length == 0 || receiver!.DiscoveryFailed)
        {
            string message = L10n.T(receiver!.DiscoveryFailed ? "Bluetooth.DiscoveryFailed" : "Bluetooth.NoDevices");
            float msgH = PhoneTextHeight(message, inner);
            var emptyCard = new UiRect(x, y, w, pad * 2f + msgH);
            UiPrimitives.DrawCard(g, theme, emptyCard, DeviceCardRadius);
            g.DrawText(message, new UiRect(x + pad, y + pad, inner, msgH), theme.TextSecondary, 12f, wrap: true);
            y = emptyCard.Bottom + DeviceCardGap;
            if (devices.Length == 0) return y;
        }

        string listTitle = L10n.T("Bluetooth.PairedSources") + $" ({devices.Length})";
        var listCard = new UiRect(x, y, w, pad * 2f + 22f + 8f + rowH * devices.Length);
        UiPrimitives.DrawCard(g, theme, listCard, DeviceCardRadius);

        float lx = x + pad;
        float ly = y + pad;
        g.DrawText(listTitle, new UiRect(lx, ly, inner, 22f), theme.TextSecondary, 12f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        ly += 22f + 4f;
        g.DrawLine(lx, ly, listCard.Right - pad, ly, theme.Border.WithAlphaFraction(0.65f), 1f, roundCaps: false);
        ly += 4f;

        for (int i = 0; i < devices.Length; i++)
        {
            if (i > 0)
                g.DrawLine(lx, ly, listCard.Right - pad, ly, theme.Border.WithAlphaFraction(0.55f), 1f, roundCaps: false);
            RenderBluetoothDeviceRow(g, theme, lx, ly, inner, rowH, devices[i]);
            ly += rowH;
        }

        return listCard.Bottom + DeviceCardGap;
    }

    private void RenderBluetoothDeviceRow(D2dTarget g, UiThemePalette theme, float x, float y, float w, float h, BluetoothDeviceRow device)
    {
        bool disconnect = device.CanDisconnect;
        string reconnect = L10n.T("Bluetooth.AutoReconnect");
        float labelWidth = PhoneTextWidth(reconnect, 12.5f) + 4f;
        var row = new UiRect(x, y, w, h);

        var icon = new UiRect(x, row.CenterY - 17f, 34f, 34f);
        DrawConnectionIconBadge(g, theme, icon, UiIcon.Bluetooth, active: device.Connected);

        var button = DeviceConnectionButtons.AlignRight(row.Right, row.CenterY);
        var toggle = BluetoothDeviceControls.ReconnectBounds(button);
        float left = icon.Right + 10f;
        float labelSpace = toggle.X - left - 100f;
        var label = labelSpace >= labelWidth + 5f
            ? new UiRect(toggle.X - labelWidth - 5f, toggle.Y, labelWidth, toggle.Height)
            : default;
        BluetoothDeviceControls.DrawReconnect(g, theme, _hit, "bluetooth.reconnect:" + device.Key, label, toggle,
            reconnect, device.AutoReconnect, device.Available);
        _deviceConnectionButtons.Draw(g, theme, _hit, (disconnect ? "bluetooth.disconnect:" : "bluetooth.connect:") + device.Key,
            button, BluetoothDeviceControls.ConnectionState(device), device.Available && device.State != BluetoothReceiveState.Disconnecting);

        float width = MathF.Max(1f, (label.IsEmpty ? toggle.X : label.X) - left - 8f);
        var heading = new UiRect(left, row.Y + 9f, width, 20f);
        string status = device.StatusLabel;
        g.DrawText(device.Name, heading, theme.TextPrimary, 13f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        _hit.DescribeText("bluetooth.device:" + device.Key, heading, device.Name + " · " + status);

        UiColor dotCol = device.State == BluetoothReceiveState.Routing ? theme.Success
            : device.State is BluetoothReceiveState.WindowsPlayback or BluetoothReceiveState.Connecting or BluetoothReceiveState.Waiting ? theme.Accent
            : theme.TextSecondary;
        g.FillEllipse(left + 3.5f, heading.Bottom + 9f, 3f, 3f, dotCol);
        var statusRect = new UiRect(left + 11f, heading.Bottom + 1f, MathF.Max(1f, width - 11f), 16f);
        g.DrawText(status, statusRect, theme.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        if (UiPrimitives.MeasureTextWidth(device.Name, 13f, 600) > heading.Width || UiPrimitives.MeasureTextWidth(status, 11.5f) > statusRect.Width)
            _hit.Add("bluetooth.device.tip:" + device.Key, new UiRect(left, row.Y + 6f, width, row.Height - 12f), UiCursorKind.Arrow, $"{device.Name}\n{status}");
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
