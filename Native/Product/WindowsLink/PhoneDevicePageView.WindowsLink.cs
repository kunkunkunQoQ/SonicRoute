using System.Security.Authentication;
using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PhoneDevicePageView
{
    private const string WindowsProfile = "windows:";
    private bool _windowsConnectionChoice, _windowsBusy, _windowsSearching, _windowsSearched;
    private string? _windowsConfigId;
    private bool _relayExpanded;
    private string? _relayEndpointDraft, _relayTokenDraft;

    private void CloseRelayEditor()
    {
        _relayExpanded = false;
        _relayEndpointDraft = _relayTokenDraft = null;
    }
    private (string PeerId, DeviceConnectionState State)? _windowsConnectionAction;
    private WindowsLinkDevice[] _windowsProfiles = [];
    private bool IsWindowsPage => IsConnectionPage ? _windowsConnectionChoice : _windowsConfigId != null;
    private int _windowsNotification;

    internal void ShowWindowsConnection() => SwitchSection(connection: true, windows: true);

    private void OnWindowsDevicesChanged()
    {
        if (Interlocked.Exchange(ref _windowsNotification, 1) != 0) return;
        if (!_actions.Host.TryPost(() =>
        {
            Interlocked.Exchange(ref _windowsNotification, 0);
            if (_active) { RefreshWindowsFiles(); _actions.Invalidate(); }
        })) Interlocked.Exchange(ref _windowsNotification, 0);
    }

    private float RenderWindowsConnection(D2dTarget g, UiThemePalette theme, float x, float y, float w)
    {
        if (_actions.Host.Windows is not { } link) return y;
        if (link.Pairing is { } pairing)
        {
            string guide = L10n.T(pairing.Decision.Task.IsCompletedSuccessfully ? "WindowsLink.WaitForPeer" : "WindowsLink.CompareCode");
            return RenderPairingCard(g, theme, x, y, w, pairing.Name, pairing.Code, guide,
                !pairing.Decision.Task.IsCompleted, "windowslink.approve", "windowslink.cancel", "windowslink.pair");
        }

        const float pad = DeviceCardPadding;
        var card = new UiRect(x, y, w, 94f);
        UiPrimitives.DrawCard(g, theme, card, DeviceCardRadius);
        var switchRow = new UiRect(x + pad, y + 8f, Math.Max(1f, w - 2 * pad), 32f);
        string label = L10n.T("WindowsLink.Enable");
        g.DrawText(label, switchRow.Deflate(0f, 0f, 48f, 0f), theme.TextPrimary, DeviceHeadingSize, 600);
        var toggle = new UiRect(switchRow.Right - 40f, switchRow.CenterY - 12f, 40f, 24f);
        UiPrimitives.DrawSwitch(g, theme, _hit, "windowslink.enable", toggle, link.Listening, !_windowsBusy);
        _hit.DescribeControl("windowslink.enable", toggle, label, UiAccessibleRole.CheckBox, link.Listening, !_windowsBusy);

        string nameLabel = L10n.T("Phone.DeviceNameAutomation");
        float nameW = MathF.Min(switchRow.Width * .46f, PhoneTextWidth(nameLabel) + 10f);
        var nameArea = new UiRect(switchRow.X, switchRow.Bottom + 9f, nameW, 32f);
        g.DrawText(nameLabel, nameArea, theme.TextSecondary, 12f);
        var nameBox = new UiRect(nameArea.Right, nameArea.Y, Math.Max(1f, switchRow.Right - nameArea.Right), 32f);
        string drawName = _actions.ActiveInlineEditTag == "windowslink.name" ? "" : link.Name;
        UiPrimitives.DrawTextBox(g, theme, _hit, "windowslink.name", nameBox, drawName, focused: _actions.ActiveInlineEditTag == "windowslink.name");
        _hit.DescribeControl("windowslink.name", nameBox, nameLabel + " · " + link.Name, UiAccessibleRole.TextBox, null, true);
        y = card.Bottom + DeviceCardGap;

        if (link.Listening && !WindowsLinkCatalog.CanAttemptCapture)
        {
            string warning = L10n.T("WindowsLink.LocalCaptureUnavailable");
            float height = PhoneTextHeight(warning, w - 2 * pad);
            var hint = new UiRect(x + pad, y, w - 2 * pad, height);
            g.DrawText(warning, hint, theme.TextSecondary, 12f, wrap: true);
            _hit.DescribeText("windowslink.captureunavailable", hint, warning);
            y = hint.Bottom + DeviceCardGap;
        }

        if (link.Listening)
        {
            var nearby = link.Nearby;
            const float rowH = 40f;
            string title = L10n.T("WindowsLink.Nearby");
            string findLabel = L10n.T(_windowsSearching ? "WindowsLink.Finding" : "WindowsLink.Find");
            float findW = MathF.Min(w * .49f, MathF.Max(80f, PhoneTextWidth(findLabel, 12f, 600) + 24f));
            bool empty = _windowsSearched && !_windowsSearching && nearby.Length == 0;
            var list = new UiRect(x, y, w, 2 * pad + 36f + rowH * nearby.Length + (empty ? 24f : 0f));
            UiPrimitives.DrawCard(g, theme, list, DeviceCardRadius);
            var titleArea = new UiRect(x + pad, y + pad, Math.Max(1f, w - 3 * pad - findW), 32f);
            g.DrawText(title, titleArea, theme.TextPrimary, DeviceHeadingSize, 600);
            _hit.DescribeText("windowslink.nearby", titleArea, title);
            UiPrimitives.DrawAccentButton(g, theme, _hit, "windowslink.find",
                new UiRect(list.Right - pad - findW, titleArea.Y, findW, 32f), findLabel,
                enabled: !_windowsSearching && !_windowsBusy);
            if (empty)
                g.DrawText(L10n.T("WindowsLink.NoneNearby"), new UiRect(titleArea.X, titleArea.Bottom + 3f, w - 2 * pad, 24f),
                    theme.TextSecondary, 12f);
            float row = titleArea.Bottom + 4f;
            foreach (var peer in nearby)
            {
                string device = peer.Name + " · " + peer.Endpoint.Address;
                UiPrimitives.DrawSecondaryButton(g, theme, _hit, "windowslink.pair:" + peer.Id,
                    new UiRect(titleArea.X, row, w - 2 * pad, 32f), device, enabled: !_windowsBusy, icon: WindowsLinkUi.DeviceIcon);
                row += rowH;
            }
            y = list.Bottom + DeviceCardGap;
        }

        y = RenderRelaySettings(g, theme, link, x, y, w);

        var paired = link.Devices;
        if (paired.Length == 0) return y;
        g.DrawText(L10n.T("WindowsLink.Paired"), new UiRect(x + pad, y, w - 2 * pad, 24f), theme.TextPrimary, DeviceHeadingSize, 600);
        y += 27f;
        foreach (var peer in paired) y = RenderWindowsDevice(g, theme, x, y, w, peer);
        return y;
    }

    private float RenderRelaySettings(D2dTarget g, UiThemePalette theme, WindowsLink link, float x, float y, float w)
    {
        const float pad = DeviceCardPadding;
        float width = Math.Max(1f, w - 2 * pad);
        string title = L10n.T(link.RelayConfigured ? "WindowsLink.RelayConfigured" : "WindowsLink.RelayOff");
        var toggle = new UiRect(x + pad, y + pad, width, 32f);
        string help = L10n.T("WindowsLink.RelayHelp");
        float helpH = _relayExpanded ? PhoneTextHeight(help, width) : 0;
        float height = 2 * pad + 32f + (_relayExpanded ? helpH + 8f + 2 * 62f + 38f : 0);
        UiPrimitives.DrawCard(g, theme, new UiRect(x, y, w, height), DeviceCardRadius);
        UiPrimitives.DrawSecondaryButton(g, theme, _hit, "windowslink.relay", toggle, title, enabled: !_windowsBusy);
        if (_relayExpanded)
        {
            var guide = new UiRect(toggle.X, toggle.Bottom + 8f, width, helpH);
            g.DrawText(help, guide, theme.TextSecondary, 12f, wrap: true);
            _hit.DescribeText("windowslink.relayhelp", guide, help);
            string endpoint = _relayEndpointDraft ?? link.RelayEndpoint ?? "";
            bool reuse = link.RelayConfigured && endpoint == link.RelayEndpoint;
            float fieldY = guide.Bottom;
            Field("windowslink.relayendpoint", L10n.T("WindowsLink.RelayEndpoint"), endpoint);
            Field("windowslink.relaytoken", L10n.T("WindowsLink.RelayToken"), _relayTokenDraft != null || reuse ? "••••••••" : "");
            bool canSave = WindowsLinkRelayTransport.IsValidEndpoint(endpoint) &&
                (_relayTokenDraft != null ? WindowsLinkRelayTransport.IsValidToken(_relayTokenDraft) : reuse);
            float half = (width - 8f) / 2;
            UiPrimitives.DrawAccentButton(g, theme, _hit, "windowslink.relaysave",
                new UiRect(toggle.X, fieldY + 6f, half, 32f), L10n.T("WindowsLink.RelaySave"), enabled: !_windowsBusy && canSave);
            UiPrimitives.DrawSecondaryButton(g, theme, _hit, "windowslink.relayclear",
                new UiRect(toggle.X + half + 8f, fieldY + 6f, half, 32f), L10n.T("WindowsLink.RelayClear"), enabled: !_windowsBusy && link.RelayConfigured);

            void Field(string id, string label, string display)
            {
                var caption = new UiRect(toggle.X, fieldY + 4f, width, 21f);
                var box = new UiRect(toggle.X, caption.Bottom, width, 32f);
                bool focused = _actions.ActiveInlineEditTag == id;
                g.DrawText(label, caption, theme.TextSecondary, 12f);
                UiPrimitives.DrawTextBox(g, theme, _hit, id, box, focused ? "" : display, focused: focused, enabled: !_windowsBusy);
                _hit.DescribeControl(id, box, label, UiAccessibleRole.TextBox, null, !_windowsBusy);
                fieldY += 62f;
            }
        }
        return y + height + DeviceCardGap;
    }

    private float RenderWindowsDevice(D2dTarget g, UiThemePalette theme, float x, float y, float w, WindowsLinkDevice peer)
    {
        var card = new UiRect(x, y, w, 64f);
        UiPrimitives.DrawCard(g, theme, card, DeviceCardRadius);
        var icon = new UiRect(x + DeviceCardPadding, y + 13f, 38f, 38f);
        g.FillRoundedRect(icon, 8f, theme.Overlay);
        g.DrawIcon(WindowsLinkUi.DeviceIcon, icon.Deflate(7f), theme.TextSecondary, 1.6f);
        var state = WindowsLinkUi.ConnectionState(peer, _windowsConnectionAction);
        string status = WindowsLinkUi.ConnectionStatus(peer, state);
        var action = DeviceConnectionButtons.AlignRight(card.Right - DeviceCardPadding, card.CenterY);
        string forget = L10n.T("WindowsLink.Forget");
        float forgetWidth = MathF.Min(card.Width * .27f, MathF.Max(54f, PhoneTextWidth(forget) + 18f));
        var forgetButton = new UiRect(action.X - DeviceConnectionButtons.Gap - forgetWidth,
            card.CenterY - DeviceControlHeight / 2, forgetWidth, DeviceControlHeight);
        UiPrimitives.DrawSecondaryButton(g, theme, _hit, "windowslink.forget:" + peer.Id,
            forgetButton, forget, enabled: !_windowsBusy);
        _deviceConnectionButtons.Draw(g, theme, _hit, (peer.Connected ? "windowslink.disconnect:" : "windowslink.connect:") + peer.Id,
            action, state, !_windowsBusy && _actions.Host.Windows?.Listening == true);
        float left = icon.Right + 10f;
        float space = MathF.Max(1f, forgetButton.X - left - 8f);
        var heading = new UiRect(left, y + 11f, space, 21f);
        g.DrawText(peer.Name, heading, theme.TextPrimary, DeviceHeadingSize, 600);
        _hit.DescribeText("windowslink.peer:" + peer.Id, heading, peer.Name + " · " + status);
        g.DrawText(status, new UiRect(left, heading.Bottom, space, 18f), theme.TextSecondary, 12f);
        return card.Bottom + DeviceCardGap;

    }

    private static string WindowsStatus(WindowsLinkDevice peer) =>
        L10n.T(peer.Connected ? "Phone.ConnectedStatus" : peer.Paused ? "WindowsLink.Paused" : "Phone.Disconnected");

    private bool HandleWindowsAction(string id, UiRect bounds)
    {
        if (_actions.Host.Windows is not { } link || !IsWindowsPage || !id.StartsWith("windowslink.", StringComparison.Ordinal)) return false;
        switch (id)
        {
            case "windowslink.enable": RunWindows(() => link.SetEnabledAsync(!link.Listening)); return true;
            case "windowslink.name":
                _actions.StartInlineEdit(id, bounds, link.Name, null, (name, _) =>
                {
                    if (name != link.Name) RunWindows(() => Task.Run(() => link.Rename(name)));
                }, selectAll: true, maxLength: 64);
                return true;
            case "windowslink.relay":
                if (_relayExpanded) CloseRelayEditor(); else _relayExpanded = true;
                _actions.Invalidate(); return true;
            case "windowslink.relayendpoint":
                _actions.StartInlineEdit(id, bounds, _relayEndpointDraft ?? link.RelayEndpoint ?? "", null,
                    (value, _) => { _relayEndpointDraft = value.Trim(); _actions.Invalidate(); }, selectAll: true, maxLength: 300);
                return true;
            case "windowslink.relaytoken":
                // Never copy a persisted credential into the native edit control.
                _actions.StartInlineEdit(id, bounds, "", null, (value, _) =>
                {
                    _relayTokenDraft = value.Length == 0 ? null : value;
                    _actions.Invalidate();
                }, password: true, maxLength: 65);
                return true;
            case "windowslink.relaysave":
                string endpoint = _relayEndpointDraft ?? link.RelayEndpoint ?? "";
                string? token = _relayTokenDraft;
                if (WindowsLinkRelayTransport.IsValidEndpoint(endpoint) &&
                    (token != null ? WindowsLinkRelayTransport.IsValidToken(token) : link.RelayConfigured && endpoint == link.RelayEndpoint))
                    RunWindows(() => link.SetRelayAsync(endpoint, token), success: CloseRelayEditor);
                return true;
            case "windowslink.relayclear":
                RunWindows(() => link.SetRelayAsync(null, null), success: CloseRelayEditor); return true;
            case "windowslink.find": SearchWindows(); return true;
            case "windowslink.approve": link.Pairing?.Decision.TrySetResult(true); _actions.Invalidate(); return true;
            case "windowslink.cancel": return CancelWindowsPairing();
        }
        if (id.IndexOf(':') is int colon and >= 0)
        {
            string target = id[(colon + 1)..];
            switch (id[..colon])
            {
                case "windowslink.pair": RunWindows(() => link.PairAsync(target)); break;
                case "windowslink.connect": RunWindows(() => link.ConnectAsync(target), connection: (target, DeviceConnectionState.Connecting)); break;
                case "windowslink.disconnect": RunWindows(() => link.DisconnectAsync(target), connection: (target, DeviceConnectionState.Disconnecting)); break;
                case "windowslink.forget": RunWindows(() => link.ForgetAsync(target)); break;
            }
        }
        return true;
    }

    private bool CancelWindowsPairing()
    {
        if (!IsWindowsPage || _actions.Host.Windows?.Pairing is not { } pairing) return false;
        if (!pairing.Decision.TrySetResult(false)) pairing.Cancel();
        return true;
    }

    private void SearchWindows()
    {
        if (_actions.Host.Windows is not { Listening: true } link || _windowsSearching || _windowsBusy) return;
        _windowsSearching = true;
        RunWindows(link.FindAsync, () => { _windowsSearching = false; _windowsSearched = true; });
    }

    private async void RunWindows(Func<Task> work, Action? completed = null,
        (string PeerId, DeviceConnectionState State)? connection = null, Action? success = null)
    {
        if (_windowsBusy) return;
        _windowsBusy = true;
        _windowsConnectionAction = connection;
        _actions.Invalidate();
        string? error = null;
        try { await Task.Run(work).ConfigureAwait(false); }
        catch (Exception failure)
        {
            if (failure is not OperationCanceledException) ExceptionDiagnostics.Record("WindowsLink.Action", failure);
            error = WindowsLinkUi.Error(failure);
        }
        _actions.Host.TryPost(() =>
        {
            _windowsBusy = false;
            _windowsConnectionAction = null;
            completed?.Invoke();
            if (error == null) success?.Invoke();
            if (_windowsConfigId != null && _actions.Host.Windows?.Devices.Any(peer => peer.Id == _windowsConfigId) != true)
                _windowsConfigId = null;
            if (_active)
            {
                if (error != null && IsWindowsPage) _actions.ShowNotice(error);
                _actions.Invalidate();
            }
        });
    }
}

internal static class WindowsLinkUi
{
    internal const UiIcon DeviceIcon = UiIcon.Monitor;

    internal static DeviceConnectionState ConnectionState(WindowsLinkDevice peer,
        (string PeerId, DeviceConnectionState State)? action) =>
        action is { } pending && pending.PeerId == peer.Id ? pending.State
            : peer.Connected ? DeviceConnectionState.Disconnect : DeviceConnectionState.Connect;

    internal static string ConnectionStatus(WindowsLinkDevice peer, DeviceConnectionState state) =>
        L10n.T(state switch
        {
            DeviceConnectionState.Connecting => "Phone.ChannelConnecting",
            DeviceConnectionState.Disconnect => "Phone.ConnectedStatus",
            DeviceConnectionState.Disconnecting => "Bluetooth.Disconnecting",
            _ => peer.Paused ? "WindowsLink.Paused" : "Phone.Disconnected",
        });

    internal static string Error(Exception error) => L10n.T(error switch
    {
        WindowsLinkException { Result: WindowsLinkResult.ExclusiveUnavailable } => "WindowsLink.ExclusiveUnavailable",
        WindowsLinkException { Result: WindowsLinkResult.Unavailable } => "WindowsLink.CaptureUnavailable",
        WindowsLinkException { Result: WindowsLinkResult.Busy } => "WindowsLink.Busy",
        WindowsLinkPlaybackException => "WindowsLink.PlaybackUnavailable",
        AuthenticationException => "WindowsLink.IdentityRejected",
        ArgumentException => "WindowsLink.InvalidName",
        TimeoutException => "WindowsLink.Timeout",
        OperationCanceledException => "Phone.StatusCancelled",
        _ => "WindowsLink.OperationFailed"
    });
}
