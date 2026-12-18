using System.Security.Authentication;
using SonicRoute.Core;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PhoneDevicePageView
{
    private const string WindowsProfile = "windows:";
    private bool _windowsConnectionChoice, _windowsBusy, _windowsSearching, _windowsSearched;
    private string? _windowsConfigId;
    private bool _relayExpanded, _relayShowToken, _relayFingerprintExplicit, _relayProbing, _relaySyncing;
    private string? _relayEndpointDraft, _relayTokenDraft, _relayFingerprintDraft;
    private (string Text, bool IsSuccess, bool IsError)? _relayProbeBanner;

    private void CloseRelayEditor()
    {
        _relayExpanded = false;
        _relayShowToken = false;
        _relayFingerprintExplicit = false;
        _relayEndpointDraft = _relayTokenDraft = _relayFingerprintDraft = null;
        _relayProbeBanner = null;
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
        if (link.RelayOffer is { } offer)
            y = RenderRelayOfferCard(g, theme, x, y, w, offer);

        var paired = link.Devices;
        y = RenderWindowsMasterCard(g, theme, link, paired, x, y, w);
        if (link.Listening || paired.Length > 0)
        {
            y = RenderWindowsDevicesCard(g, theme, link, paired, x, y, w);
            y = RenderWindowsFilePermissionsCard(g, theme, link, x, y, w);
        }
        return y;
    }

    private float RenderRelayOfferCard(D2dTarget g, UiThemePalette theme, float x, float y, float w, WindowsLinkPendingRelayOffer offer)
    {
        const float pad = DeviceCardPadding;
        float inner = MathF.Max(1f, w - 2f * pad);
        string title = string.Format(L10n.T("WindowsLink.RelayOfferTitle"), offer.PeerName);
        string endpointLine = offer.Offer.CertificateFingerprint is { } fp
            ? offer.Offer.Endpoint + " · " + string.Format(L10n.T("WindowsLink.RelayPinnedCert"), WindowsLinkRelayTransport.ShortFingerprint(fp))
            : offer.Offer.Endpoint;
        string guide = L10n.T("WindowsLink.RelayOfferDesc");
        string accept = L10n.T("WindowsLink.RelayOfferAccept");
        string decline = L10n.T("WindowsLink.RelayOfferDecline");

        float headingH = UiPrimitives.MeasureWrappedTextHeight(title, DeviceHeadingSize, inner, 600);
        float endpointH = UiPrimitives.MeasureWrappedTextHeight(endpointLine, 13f, inner, 600);
        float guideH = PhoneTextHeight(guide, inner);
        float acceptW = MathF.Min(inner, MathF.Max(92f, PhoneTextWidth(accept, 12f, 600) + 24f));
        float declineW = MathF.Min(inner, MathF.Max(72f, PhoneTextWidth(decline, 12f) + 24f));
        bool stacked = acceptW + declineW + 8f > inner;

        var card = new UiRect(x, y, w, pad * 2f + headingH + 6f + endpointH + 6f + guideH + 10f + (stacked ? 72f : 32f));
        UiPrimitives.DrawCard(g, theme, card, DeviceCardRadius);

        float cx = x + pad;
        float cy = y + pad;
        var heading = new UiRect(cx, cy, inner, headingH);
        g.DrawText(title, heading, theme.TextPrimary, DeviceHeadingSize, 600, wrap: true);
        _hit.DescribeText("windowslink.relayoffer.title", heading, title);
        cy = heading.Bottom + 6f;

        var epRect = new UiRect(cx, cy, inner, endpointH);
        g.DrawText(endpointLine, epRect, theme.Accent, 13f, 600, wrap: true);
        _hit.DescribeText("windowslink.relayoffer.endpoint", epRect, endpointLine);
        cy = epRect.Bottom + 6f;

        var descRect = new UiRect(cx, cy, inner, guideH);
        g.DrawText(guide, descRect, theme.TextSecondary, 12f, wrap: true);
        _hit.DescribeText("windowslink.relayoffer.desc", descRect, guide);
        float actionsY = descRect.Bottom + 10f;

        bool canDecide = !offer.Decision.Task.IsCompleted && !_windowsBusy;
        UiPrimitives.DrawAccentButton(g, theme, _hit, "windowslink.relayoffer.accept",
            new UiRect(cx, actionsY, acceptW, 32f), accept, enabled: canDecide, fontSize: 12f);
        var declineRect = new UiRect(cx + (stacked ? 0f : acceptW + 8f), actionsY + (stacked ? 40f : 0f), declineW, 32f);
        UiPrimitives.DrawSecondaryButton(g, theme, _hit, "windowslink.relayoffer.decline",
            declineRect, decline, enabled: canDecide, fontSize: 12f);
        return card.Bottom + DeviceCardGap;
    }

    private float RenderWindowsMasterCard(D2dTarget g, UiThemePalette theme, WindowsLink link, WindowsLinkDevice[] paired,
        float x, float y, float w)
    {
        const float pad = DeviceCardPadding, iconSide = 34f, iconGap = 11f, gap = 8f;
        float inner = MathF.Max(1f, w - 2f * pad);
        int connectedCount = paired.Count(peer => peer.Connected);
        bool hasRelayedPeers = paired.Any(peer => peer.Route == WindowsLinkRoute.Relay);

        string title = L10n.T("WindowsLink.Enable");
        string settingsLabel = L10n.T("WindowsLink.Settings");
        float settingsW = MathF.Min(inner * 0.46f, UiPrimitives.MeasureSecondaryButtonWidth(settingsLabel, 12f, hasIcon: true, bold: true, minWidth: 82f));
        const float switchW = 40f;
        bool settingsInline = inner - iconSide - iconGap - settingsW - 10f - switchW - 12f >= 165f;
        float headerH = settingsInline ? 38f : 38f + 10f + 30f;

        // Measure expanded settings block (Device Name + Optional Relay unified!)
        float expandedH = 0f;
        string relayStatusLabel = WindowsLinkUi.RelayStatusLabel(link);
        string help = _relayExpanded ? L10n.T("WindowsLink.RelayHelp") : "";
        string? restart = _relayExpanded && hasRelayedPeers ? L10n.T("WindowsLink.RelayRestart") : null;
        float helpH = _relayExpanded ? PhoneTextHeight(help, inner) : 0f;
        float restartH = restart == null ? 0f : PhoneTextHeight(restart, inner) + 6f;
        bool nameInline = inner >= 360f;
        bool relayTwoCols = inner >= 560f;

        string pasteLabel = L10n.T("WindowsLink.RelayPasteLink");
        string copyLabel = L10n.T("WindowsLink.RelayCopyLink");
        float pasteW = MathF.Min(inner * 0.48f, UiPrimitives.MeasureSecondaryButtonWidth(pasteLabel, 11.5f, hasIcon: true, minWidth: 86f));
        float copyW = link.RelayConfigured ? MathF.Min(inner * 0.48f, UiPrimitives.MeasureSecondaryButtonWidth(copyLabel, 11.5f, hasIcon: true, minWidth: 86f)) : 0f;
        float relayHeaderToolsW = pasteW + (copyW > 0f ? gap + copyW : 0f);
        float relayTitleW = PhoneTextWidth(relayStatusLabel, 12.5f, 600) + (link.RelayConfigured ? 11f : 0f);
        bool relayHeaderInline = relayTitleW + 12f + relayHeaderToolsW <= inner;
        float relayHeaderH = relayHeaderInline ? 28f : 22f + 6f + 28f;

        string endpoint = RelayDraftEndpoint(link);
        string? draftFp = RelayDraftFingerprint(link);
        float pinRowH = draftFp != null ? 28f + 8f : 0f;
        float probeBannerH = _relayProbeBanner is { } probe ? PhoneTextHeight(probe.Text, MathF.Max(1f, inner - 14f), 11.5f) + 8f : 0f;

        var actionButtons = _relayExpanded ? BuildRelayActionButtons(link, connectedCount, inner) : [];
        float actionsH = _relayExpanded ? MeasureFlowButtonsHeight(actionButtons, inner, gap) : 0f;

        if (_relayExpanded)
        {
            float nameSectionH = nameInline ? 32f : 18f + 4f + 32f;
            float relayFieldsH = relayTwoCols ? 18f + 4f + 32f : (18f + 4f + 32f) * 2f + 8f;
            expandedH = 12f + nameSectionH + 16f + relayHeaderH + 6f + helpH + restartH + 8f + relayFieldsH + pinRowH + 10f + actionsH + probeBannerH;
        }

        var card = new UiRect(x, y, w, pad * 2f + headerH + expandedH);
        UiPrimitives.DrawCard(g, theme, card, DeviceCardRadius);

        float cx = x + pad;
        float hy = y + pad;
        var iconBox = new UiRect(cx, hy + 2f, iconSide, iconSide);
        DrawConnectionIconBadge(g, theme, iconBox, UiIcon.Windows, active: link.Listening);

        var toggle = new UiRect(card.Right - pad - switchW, hy + 7f, switchW, 24f);
        UiPrimitives.DrawSwitch(g, theme, _hit, "windowslink.enable", toggle, link.Listening, !_windowsBusy);
        _hit.DescribeControl("windowslink.enable", toggle, title, UiAccessibleRole.CheckBox, link.Listening, !_windowsBusy);

        var settingsRect = settingsInline
            ? new UiRect(toggle.X - 10f - settingsW, hy + 4f, settingsW, 30f)
            : new UiRect(cx, hy + 48f, MathF.Min(inner, settingsW + 8f), 30f);
        UiPrimitives.DrawSecondaryButton(g, theme, _hit, "windowslink.relay", settingsRect, settingsLabel,
            enabled: !_windowsBusy, fontSize: 12f, icon: UiIcon.Options, active: _relayExpanded, tooltip: settingsLabel);

        float textX = iconBox.Right + iconGap;
        float textRight = settingsInline ? settingsRect.X - 10f : toggle.X - 10f;
        float textW = MathF.Max(40f, textRight - textX);
        g.DrawText(title, new UiRect(textX, hy, textW, 20f), theme.TextPrimary, DeviceHeadingSize, 600, UiTextAlign.Leading, UiVertAlign.Center);

        UiColor dotCol = !link.Listening ? theme.TextSecondary : connectedCount > 0 ? theme.Success : theme.Accent;
        g.FillEllipse(textX + 3.5f, hy + 28f, 3f, 3f, dotCol);
        string statusSub = !link.Listening
            ? L10n.T("WindowsLink.Off")
            : (connectedCount > 0
                ? string.Format(L10n.T("WindowsLink.ConnectedCount"), connectedCount)
                : L10n.T("WindowsLink.On"))
              + " · " + link.Name
              + (link.RelayConfigured ? " · " + relayStatusLabel : "");
        var statusSubRect = new UiRect(textX + 11f, hy + 20f, MathF.Max(10f, textW - 11f), 16f);
        g.DrawText(statusSub, statusSubRect, theme.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
        if (UiPrimitives.MeasureTextWidth(statusSub, 11.5f) > statusSubRect.Width)
            _hit.Add("windowslink.status.tip", statusSubRect, UiCursorKind.Arrow, statusSub);

        if (!_relayExpanded) return card.Bottom + DeviceCardGap;

        float sy = hy + headerH + 6f;
        g.DrawLine(cx, sy, card.Right - pad, sy, theme.Border.WithAlphaFraction(0.65f), 1f, roundCaps: false);
        sy += 6f;

        // Device Name row
        string nameLabel = L10n.T("Phone.DeviceNameAutomation");
        string drawName = _actions.ActiveInlineEditTag == "windowslink.name" ? "" : link.Name;
        if (nameInline)
        {
            float nameLabelW = MathF.Min(inner * 0.36f, PhoneTextWidth(nameLabel, 12f) + 12f);
            g.DrawText(nameLabel, new UiRect(cx, sy, nameLabelW, 32f), theme.TextSecondary, 12f, 400, UiTextAlign.Leading, UiVertAlign.Center);
            var nameBox = new UiRect(cx + nameLabelW, sy, MathF.Max(1f, inner - nameLabelW), 32f);
            UiPrimitives.DrawTextBox(g, theme, _hit, "windowslink.name", nameBox, drawName, focused: _actions.ActiveInlineEditTag == "windowslink.name", fontSize: 12.5f);
            _hit.DescribeControl("windowslink.name", nameBox, nameLabel + " · " + link.Name, UiAccessibleRole.TextBox, null, true);
            sy += 32f;
        }
        else
        {
            g.DrawText(nameLabel, new UiRect(cx, sy, inner, 18f), theme.TextSecondary, 11.5f);
            var nameBox = new UiRect(cx, sy + 22f, inner, 32f);
            UiPrimitives.DrawTextBox(g, theme, _hit, "windowslink.name", nameBox, drawName, focused: _actions.ActiveInlineEditTag == "windowslink.name", fontSize: 12.5f);
            _hit.DescribeControl("windowslink.name", nameBox, nameLabel + " · " + link.Name, UiAccessibleRole.TextBox, null, true);
            sy += 54f;
        }

        sy += 8f;
        g.DrawLine(cx, sy, card.Right - pad, sy, theme.Border.WithAlphaFraction(0.55f), 1f, roundCaps: false);
        sy += 8f;

        // Relay section header + Paste/Copy connection string buttons
        var relayDotCol = link.RelayHealth switch
        {
            WindowsLinkRelayHealth.Ready => theme.Success,
            WindowsLinkRelayHealth.CertificateError or WindowsLinkRelayHealth.AuthFailed or WindowsLinkRelayHealth.Unreachable => theme.Fail,
            WindowsLinkRelayHealth.Idle => theme.Accent,
            _ => theme.TextSecondary,
        };
        float relayTitleX = cx;
        if (link.RelayConfigured)
        {
            g.FillEllipse(cx + 3.5f, sy + (relayHeaderInline ? 14f : 11f), 3.2f, 3.2f, relayDotCol);
            relayTitleX = cx + 11f;
        }
        float relayTitleAvail = MathF.Max(20f, (relayHeaderInline ? inner - relayHeaderToolsW - 10f : inner) - (relayTitleX - cx));
        g.DrawText(relayStatusLabel, new UiRect(relayTitleX, sy, relayTitleAvail, relayHeaderInline ? 28f : 22f),
            theme.TextPrimary, 12.5f, 600, UiTextAlign.Leading, UiVertAlign.Center);

        float toolsY = relayHeaderInline ? sy : sy + 28f;
        float pasteX = relayHeaderInline ? card.Right - pad - relayHeaderToolsW : cx;
        UiPrimitives.DrawSecondaryButton(g, theme, _hit, "windowslink.relaypaste",
            new UiRect(pasteX, toolsY, pasteW, 28f), pasteLabel, enabled: !_windowsBusy && !_relayProbing, fontSize: 11.5f, icon: UiIcon.Link, tooltip: pasteLabel);
        if (copyW > 0f)
        {
            UiPrimitives.DrawSecondaryButton(g, theme, _hit, "windowslink.relaycopy",
                new UiRect(pasteX + pasteW + gap, toolsY, copyW, 28f), copyLabel, enabled: !_windowsBusy, fontSize: 11.5f, icon: UiIcon.Copy, tooltip: copyLabel);
        }
        sy += relayHeaderH + 6f;

        DrawHint(g, theme, "windowslink.relayhelp", new UiRect(cx, sy, inner, helpH), help);
        sy += helpH;
        if (restart != null)
        {
            DrawHint(g, theme, "windowslink.relayrestart", new UiRect(cx, sy + 6f, inner, restartH - 6f), restart);
            sy += restartH;
        }
        sy += 8f;

        bool normalizedMatch = WindowsLinkRelayTransport.TryNormalizeEndpoint(endpoint, out string normEp) && normEp == link.RelayEndpoint;
        bool keepKey = link.RelayConfigured && normalizedMatch;
        string tokenDisplay = _relayTokenDraft != null
            ? (_relayShowToken ? _relayTokenDraft : "••••••••")
            : (keepKey ? "••••••••" : "");
        string tokenPlaceholder = L10n.T("WindowsLink.RelayTokenPlaceholder");
        if (relayTwoCols)
        {
            float colW = (inner - gap) * 0.5f;
            DrawRelayField(cx, sy, colW, "windowslink.relayendpoint", "WindowsLink.RelayEndpoint", endpoint, "relay.example.com:41443", isPassword: false, showRevealToggle: false);
            DrawRelayField(cx + colW + gap, sy, colW, "windowslink.relaytoken", "WindowsLink.RelayToken", tokenDisplay, tokenPlaceholder, isPassword: !_relayShowToken, showRevealToggle: true);
            sy += 54f;
        }
        else
        {
            DrawRelayField(cx, sy, inner, "windowslink.relayendpoint", "WindowsLink.RelayEndpoint", endpoint, "relay.example.com:41443", isPassword: false, showRevealToggle: false);
            sy += 62f;
            DrawRelayField(cx, sy, inner, "windowslink.relaytoken", "WindowsLink.RelayToken", tokenDisplay, tokenPlaceholder, isPassword: !_relayShowToken, showRevealToggle: true);
            sy += 54f;
        }

        if (draftFp != null)
        {
            sy += 8f;
            string pinText = string.Format(L10n.T("WindowsLink.RelayPinnedCert"), WindowsLinkRelayTransport.ShortFingerprint(draftFp));
            string clearPinLabel = L10n.T("WindowsLink.RelayClearPin");
            float clearPinW = MathF.Min(inner * 0.45f, MathF.Max(82f, PhoneTextWidth(clearPinLabel, 11.5f) + 20f));
            g.DrawText(pinText, new UiRect(cx, sy, MathF.Max(1f, inner - clearPinW - 8f), 28f),
                theme.Accent, 11.5f, 500, UiTextAlign.Leading, UiVertAlign.Center);
            UiPrimitives.DrawSecondaryButton(g, theme, _hit, "windowslink.relayclearpin",
                new UiRect(card.Right - pad - clearPinW, sy + 2f, clearPinW, 24f), clearPinLabel,
                enabled: !_windowsBusy && !_relayProbing, fontSize: 11f);
            sy += 28f;
        }

        sy += 10f;
        sy = DrawFlowButtons(g, theme, cx, sy, inner, gap, actionButtons);

        if (_relayProbeBanner is { } banner)
        {
            sy += 8f;
            UiColor bannerCol = banner.IsSuccess ? theme.Success : banner.IsError ? theme.Fail : theme.TextSecondary;
            g.FillEllipse(cx + 3.5f, sy + 7f, 3.2f, 3.2f, bannerCol);
            var bannerRect = new UiRect(cx + 12f, sy, MathF.Max(1f, inner - 12f), probeBannerH - 8f);
            g.DrawText(banner.Text, bannerRect, bannerCol, 11.5f, 500, UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: false);
            _hit.DescribeText("windowslink.relayprobe", bannerRect, banner.Text);
        }

        return card.Bottom + DeviceCardGap;

        void DrawRelayField(float fx, float fy, float fw, string id, string key, string display, string placeholder, bool isPassword, bool showRevealToggle)
        {
            string fieldLabel = L10n.T(key);
            float labelW = fw;
            if (showRevealToggle)
            {
                string toggleText = L10n.T(_relayShowToken ? "WindowsLink.RelayHideKey" : "WindowsLink.RelayShowKey");
                float toggleW = MathF.Min(fw * 0.32f, MathF.Max(34f, PhoneTextWidth(toggleText, 11f, 600) + 10f));
                labelW = MathF.Max(1f, fw - toggleW - 6f);
                var toggleRect = new UiRect(fx + fw - toggleW, fy, toggleW, 18f);
                _hit.Add("windowslink.relayshowtoken", toggleRect, UiCursorKind.Hand);
                _hit.DescribeControl("windowslink.relayshowtoken", toggleRect, toggleText, UiAccessibleRole.Button, _relayShowToken, true);
                UiColor toggleCol = _hit.IsHover("windowslink.relayshowtoken") ? theme.AccentHover : theme.Accent;
                g.DrawText(toggleText, toggleRect, toggleCol, 11f, 600, UiTextAlign.Trailing, UiVertAlign.Center);
            }
            g.DrawText(fieldLabel, new UiRect(fx, fy, labelW, 18f), theme.TextSecondary, 11.5f);
            var box = new UiRect(fx, fy + 22f, fw, 32f);
            bool focused = _actions.ActiveInlineEditTag == id;
            UiPrimitives.DrawTextBox(g, theme, _hit, id, box, focused ? "" : display, placeholder,
                focused: focused, fontSize: 12f, enabled: !_windowsBusy && !_relayProbing);
            _hit.DescribeControl(id, box, fieldLabel, UiAccessibleRole.TextBox, null, !_windowsBusy && !_relayProbing, isPassword: isPassword);
        }
    }

    private readonly record struct RelayActionButton(string Id, string Label, float Width, bool Accent, bool Enabled, UiIcon? Icon = null);

    private RelayActionButton[] BuildRelayActionButtons(WindowsLink link, int connectedCount, float inner)
    {
        var list = new List<RelayActionButton>(4);
        string saveLabel = L10n.T("WindowsLink.RelaySave");
        float saveW = MathF.Min(inner, MathF.Max(86f, PhoneTextWidth(saveLabel, 12f, 600) + 26f));
        list.Add(new("windowslink.relaysave", saveLabel, saveW, Accent: true, Enabled: !_windowsBusy && !_relayProbing && !_relaySyncing));

        string testLabel = L10n.T(_relayProbing ? "WindowsLink.RelayTesting" : "WindowsLink.RelayTest");
        float testW = MathF.Min(inner, MathF.Max(82f, PhoneTextWidth(testLabel, 12f) + 24f));
        list.Add(new("windowslink.relaytest", testLabel, testW, Accent: false, Enabled: !_windowsBusy && !_relayProbing));

        if (link.RelayConfigured && connectedCount > 0)
        {
            string syncLabel = L10n.T(_relaySyncing ? "WindowsLink.RelaySyncing" : "WindowsLink.RelaySync");
            float syncW = MathF.Min(inner, UiPrimitives.MeasureSecondaryButtonWidth(syncLabel, 12f, hasIcon: true, minWidth: 104f));
            list.Add(new("windowslink.relaysync", syncLabel, syncW, Accent: false, Enabled: !_windowsBusy && !_relayProbing && !_relaySyncing, Icon: UiIcon.Switch));
        }

        if (link.RelayConfigured)
        {
            string clearLabel = L10n.T("WindowsLink.RelayClear");
            float clearW = MathF.Min(inner, MathF.Max(80f, PhoneTextWidth(clearLabel, 12f) + 24f));
            list.Add(new("windowslink.relayclear", clearLabel, clearW, Accent: false, Enabled: !_windowsBusy && !_relayProbing && !_relaySyncing));
        }
        return list.ToArray();
    }

    private static float MeasureFlowButtonsHeight(RelayActionButton[] buttons, float inner, float gap)
    {
        if (buttons.Length == 0) return 0f;
        int rows = 1;
        float rowX = 0f;
        foreach (var btn in buttons)
        {
            float w = MathF.Min(inner, btn.Width);
            if (rowX > 0f && rowX + gap + w > inner + 0.5f) { rows++; rowX = w; }
            else rowX = rowX == 0f ? w : rowX + gap + w;
        }
        return rows * 32f + (rows - 1) * gap;
    }

    private float DrawFlowButtons(D2dTarget g, UiThemePalette theme, float x, float y, float inner, float gap, RelayActionButton[] buttons)
    {
        float bx = x, by = y;
        foreach (var btn in buttons)
        {
            float w = MathF.Min(inner, btn.Width);
            if (bx > x && bx + w > x + inner + 0.5f) { bx = x; by += 32f + gap; }
            var rect = new UiRect(bx, by, w, 32f);
            if (btn.Accent)
                UiPrimitives.DrawAccentButton(g, theme, _hit, btn.Id, rect, btn.Label, enabled: btn.Enabled, fontSize: 12f);
            else
                UiPrimitives.DrawSecondaryButton(g, theme, _hit, btn.Id, rect, btn.Label, enabled: btn.Enabled, fontSize: 12f, icon: btn.Icon);
            bx += w + gap;
        }
        return by + 32f;
    }

    private float RenderWindowsDevicesCard(D2dTarget g, UiThemePalette theme, WindowsLink link, WindowsLinkDevice[] paired,
        float x, float y, float w)
    {
        const float pad = DeviceCardPadding, peerRowH = 56f, nearbyRowH = 38f;
        float inner = MathF.Max(1f, w - 2f * pad);
        var nearby = link.Nearby;

        string pairedTitle = L10n.T("WindowsLink.Paired") + (paired.Length > 0 ? $" ({paired.Length})" : "");
        string findLabel = L10n.T(_windowsSearching ? "WindowsLink.Finding" : "WindowsLink.Find");
        float findW = link.Listening ? MathF.Min(inner * 0.45f, MathF.Max(84f, PhoneTextWidth(findLabel, 12f, 600) + 24f)) : 0f;

        bool showCapWarn = link.Listening && !WindowsLinkCatalog.CanAttemptCapture;
        float capWarnH = showCapWarn ? 8f + PhoneTextHeight(L10n.T("WindowsLink.LocalCaptureUnavailable"), inner) : 0f;

        float pairedBodyH = paired.Length == 0
            ? 8f + PhoneTextHeight(L10n.T("WindowsLink.NonePaired"), inner)
            : 8f + peerRowH * paired.Length;

        bool showNearbySection = link.Listening && (nearby.Length > 0 || _windowsSearched || paired.Length == 0);
        string? nearbyEmpty = _windowsSearched && !_windowsSearching && nearby.Length == 0 ? L10n.T("WindowsLink.NoneNearby") : null;
        string lanGuide = L10n.T("WindowsLink.PairOnLan");
        float nearbyGuideH = showNearbySection ? PhoneTextHeight(nearbyEmpty ?? lanGuide, inner) : 0f;
        float nearbySectionH = showNearbySection
            ? 14f + nearbyGuideH + (nearby.Length > 0 ? 8f + nearbyRowH * nearby.Length - 6f : 0f)
            : 0f;

        var card = new UiRect(x, y, w, pad * 2f + 30f + capWarnH + pairedBodyH + nearbySectionH);
        UiPrimitives.DrawCard(g, theme, card, DeviceCardRadius);

        float cx = x + pad;
        float ry = y + pad;
        var heading = new UiRect(cx, ry, link.Listening ? MathF.Max(1f, inner - findW - 10f) : inner, 30f);
        g.DrawText(pairedTitle, heading, theme.TextPrimary, DeviceHeadingSize, 600, UiTextAlign.Leading, UiVertAlign.Center);
        _hit.DescribeText("windowslink.paired", heading, pairedTitle);
        if (link.Listening)
        {
            UiPrimitives.DrawAccentButton(g, theme, _hit, "windowslink.find",
                new UiRect(card.Right - pad - findW, ry, findW, 30f), findLabel,
                enabled: !_windowsSearching && !_windowsBusy, fontSize: 12f);
        }
        ry += 30f;

        if (showCapWarn)
        {
            ry += 8f;
            ry = DrawWindowsHint(g, theme, "windowslink.captureunavailable", "WindowsLink.LocalCaptureUnavailable", cx, ry, inner);
        }

        ry += 8f;
        if (paired.Length == 0)
        {
            ry = DrawWindowsHint(g, theme, "windowslink.nonepaired", "WindowsLink.NonePaired", cx, ry, inner);
        }
        else
        {
            for (int i = 0; i < paired.Length; i++)
            {
                if (i > 0)
                    g.DrawLine(cx, ry, card.Right - pad, ry, theme.Border.WithAlphaFraction(0.55f), 1f, roundCaps: false);
                RenderWindowsDeviceRow(g, theme, cx, ry, inner, peerRowH, paired[i]);
                ry += peerRowH;
            }
        }

        if (showNearbySection)
        {
            ry += 6f;
            g.DrawLine(cx, ry, card.Right - pad, ry, theme.Border.WithAlphaFraction(0.65f), 1f, roundCaps: false);
            ry += 8f;
            if (nearbyEmpty != null)
                DrawHint(g, theme, "windowslink.nonenearby", new UiRect(cx, ry, inner, nearbyGuideH), nearbyEmpty);
            else
                DrawHint(g, theme, "windowslink.pairguide", new UiRect(cx, ry, inner, nearbyGuideH), lanGuide);
            ry += nearbyGuideH;
            if (nearby.Length > 0)
            {
                ry += 8f;
                foreach (var peer in nearby)
                {
                    string device = peer.Name + " · " + peer.Endpoint.Address;
                    UiPrimitives.DrawSecondaryButton(g, theme, _hit, "windowslink.pair:" + peer.Id,
                        new UiRect(cx, ry, inner, 32f), device, enabled: !_windowsBusy, fontSize: 12f, icon: WindowsLinkUi.DeviceIcon);
                    ry += nearbyRowH;
                }
            }
        }

        return card.Bottom + DeviceCardGap;
    }

    private float DrawWindowsHint(D2dTarget g, UiThemePalette theme, string id, string key, float x, float y, float w)
    {
        string hint = L10n.T(key);
        var bounds = new UiRect(x, y, w, PhoneTextHeight(hint, w));
        DrawHint(g, theme, id, bounds, hint);
        return bounds.Bottom;
    }

    private void DrawHint(D2dTarget g, UiThemePalette theme, string id, UiRect bounds, string hint)
    {
        g.DrawText(hint, bounds, theme.TextSecondary, 12f, vAlign: UiVertAlign.Top, wrap: true, ellipsis: false);
        _hit.DescribeText(id, bounds, hint);
    }

    private string RelayDraftEndpoint(WindowsLink link) => _relayEndpointDraft ?? link.RelayEndpoint ?? "";

    private string? RelayDraftFingerprint(WindowsLink link)
    {
        if (_relayFingerprintExplicit) return _relayFingerprintDraft;
        string endpoint = RelayDraftEndpoint(link);
        if (WindowsLinkRelayTransport.TryNormalizeEndpoint(endpoint, out string canonical) && canonical == link.RelayEndpoint)
            return link.RelayCertFingerprint;
        return null;
    }

    private bool TryApplyRelayConnectionUri(string? raw)
    {
        if (!WindowsLinkRelayTransport.TryParseConnectionUri(raw, out var parsed)) return false;
        _relayEndpointDraft = parsed.Endpoint;
        _relayTokenDraft = parsed.Token;
        _relayFingerprintDraft = parsed.CertificateFingerprint;
        _relayFingerprintExplicit = true;
        _relayProbeBanner = null;
        _actions.ShowNotice(L10n.T("WindowsLink.RelayLinkApplied"));
        _actions.Invalidate();
        return true;
    }

    private bool TryValidateRelayDraft(WindowsLink link, out string canonicalEndpoint, out string? token, out string? fingerprint)
    {
        canonicalEndpoint = "";
        token = _relayTokenDraft;
        fingerprint = RelayDraftFingerprint(link);
        string rawEndpoint = RelayDraftEndpoint(link);
        if (WindowsLinkRelayTransport.TryParseConnectionUri(rawEndpoint, out var parsed))
        {
            canonicalEndpoint = parsed.Endpoint;
            token = parsed.Token;
            fingerprint = parsed.CertificateFingerprint;
            _relayEndpointDraft = canonicalEndpoint;
            _relayTokenDraft = token;
            _relayFingerprintDraft = fingerprint;
            _relayFingerprintExplicit = true;
            return true;
        }
        if (!WindowsLinkRelayTransport.TryNormalizeEndpoint(rawEndpoint, out canonicalEndpoint))
        {
            _actions.ShowNotice(L10n.T("WindowsLink.RelayInvalidAddress"));
            return false;
        }
        if (token != null ? !WindowsLinkRelayTransport.IsValidToken(token)
            : !link.RelayConfigured || canonicalEndpoint != link.RelayEndpoint)
        {
            _actions.ShowNotice(L10n.T("WindowsLink.RelayInvalidKey"));
            return false;
        }
        return true;
    }

    private float RenderWindowsDevice(D2dTarget g, UiThemePalette theme, float x, float y, float w, WindowsLinkDevice peer)
    {
        var card = new UiRect(x, y, w, 64f);
        UiPrimitives.DrawCard(g, theme, card, DeviceCardRadius);
        RenderWindowsDeviceRow(g, theme, x + DeviceCardPadding, y + 4f, MathF.Max(1f, w - 2f * DeviceCardPadding), 56f, peer);
        return card.Bottom + DeviceCardGap;
    }

    private void RenderWindowsDeviceRow(D2dTarget g, UiThemePalette theme, float x, float y, float w, float h, WindowsLinkDevice peer)
    {
        var row = new UiRect(x, y, w, h);
        var icon = new UiRect(x, row.CenterY - 17f, 34f, 34f);
        DrawConnectionIconBadge(g, theme, icon, WindowsLinkUi.DeviceIcon, active: peer.Connected);

        var state = WindowsLinkUi.ConnectionState(peer, _windowsConnectionAction);
        string status = WindowsLinkUi.ConnectionStatus(peer, state);
        var action = DeviceConnectionButtons.AlignRight(row.Right, row.CenterY);
        string forget = L10n.T("WindowsLink.Forget");
        float forgetWidth = MathF.Min(w * 0.28f, MathF.Max(54f, PhoneTextWidth(forget, 12f) + 18f));
        var forgetButton = new UiRect(action.X - DeviceConnectionButtons.Gap - forgetWidth,
            row.CenterY - DeviceControlHeight / 2f, forgetWidth, DeviceControlHeight);
        UiPrimitives.DrawSecondaryButton(g, theme, _hit, "windowslink.forget:" + peer.Id,
            forgetButton, forget, enabled: !_windowsBusy, fontSize: 12f);
        _deviceConnectionButtons.Draw(g, theme, _hit, (peer.Connected ? "windowslink.disconnect:" : "windowslink.connect:") + peer.Id,
            action, state, !_windowsBusy && _actions.Host.Windows?.Listening == true);

        float left = icon.Right + 10f;
        float space = MathF.Max(1f, forgetButton.X - left - 8f);
        var heading = new UiRect(left, row.Y + 9f, space, 20f);
        g.DrawText(peer.Name, heading, theme.TextPrimary, 13f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        _hit.DescribeText("windowslink.peer:" + peer.Id, heading, peer.Name + " · " + status);

        UiColor dotCol = peer.Connected ? theme.Success
            : state is DeviceConnectionState.Connecting or DeviceConnectionState.Disconnecting ? theme.Accent
            : theme.TextSecondary;
        g.FillEllipse(left + 3.5f, heading.Bottom + 9f, 3f, 3f, dotCol);
        g.DrawText(status, new UiRect(left + 11f, heading.Bottom + 1f, MathF.Max(1f, space - 11f), 16f),
            theme.TextSecondary, 11.5f, 400, UiTextAlign.Leading, UiVertAlign.Center);
    }

    private bool HandleWindowsAction(string id, UiRect bounds)
    {
        if (_actions.Host.Windows is not { } link || !IsWindowsPage || !id.StartsWith("windowslink.", StringComparison.Ordinal)) return false;
        switch (id)
        {
            case "windowslink.enable": RunWindows(() => link.SetEnabledAsync(!link.Listening)); return true;
            case "windowslink.filesharing":
                RunWindows(() => Task.Run(() => link.SetFileSharingEnabled(!link.FileSharingEnabled)));
                return true;
            case "windowslink.addshare":
                if (NativeDialogs.BrowseFolder(_actions.OwnerWindow.Handle, L10n.T("WindowsLink.File.AddSharedFolder")) is { Length: > 0 } pickedShare)
                    ToggleShare(link, pickedShare, remove: false);
                return true;
            case "windowslink.name":
                _actions.StartInlineEdit(id, bounds, link.Name, null, (name, _) =>
                {
                    if (name != link.Name) RunWindows(() => Task.Run(() => link.Rename(name)));
                }, selectAll: true, maxLength: 64);
                return true;
            case "windowslink.relay":
                if (_relayExpanded)
                {
                    _actions.CloseInlineEdit(commit: false);
                    CloseRelayEditor();
                }
                else _relayExpanded = true;
                _actions.Invalidate(); return true;
            case "windowslink.relaypaste":
                _actions.CloseInlineEdit(commit: false);
                string? clip = NativeTextClipboard.ReadBoundedText(1024);
                if (TryApplyRelayConnectionUri(clip)) return true;
                if (WindowsLinkRelayTransport.TryNormalizeEndpoint(clip, out string clipEndpoint))
                {
                    _relayEndpointDraft = clipEndpoint;
                    _relayProbeBanner = null;
                    _actions.Invalidate();
                    return true;
                }
                _actions.ShowNotice(L10n.T("WindowsLink.RelayPasteInvalid"));
                return true;
            case "windowslink.relaycopy":
                if (link.FormatRelayConnectionUri() is { } shareUri &&
                    NativeTextClipboard.TryWrite(_actions.OwnerWindow.Handle, shareUri))
                    _actions.ShowNotice(L10n.T("WindowsLink.RelayLinkCopied"));
                return true;
            case "windowslink.relayshowtoken":
                _actions.CloseInlineEdit(commit: true);
                _relayShowToken = !_relayShowToken;
                _actions.Invalidate();
                return true;
            case "windowslink.relayclearpin":
                _relayFingerprintDraft = null;
                _relayFingerprintExplicit = true;
                _relayProbeBanner = null;
                _actions.Invalidate();
                return true;
            case "windowslink.relayendpoint":
                _actions.StartInlineEdit(id, bounds, RelayDraftEndpoint(link), null, (value, _) =>
                {
                    if (TryApplyRelayConnectionUri(value)) return;
                    _relayEndpointDraft = value.Trim();
                    _relayProbeBanner = null;
                    _actions.Invalidate();
                }, selectAll: true, maxLength: 600);
                return true;
            case "windowslink.relaytoken":
                // Never copy a persisted credential into the native edit control.
                _actions.StartInlineEdit(id, bounds, _relayTokenDraft ?? "", null, (value, _) =>
                {
                    if (TryApplyRelayConnectionUri(value)) return;
                    string trimmed = value.Trim();
                    _relayTokenDraft = trimmed.Length == 0 ? null : trimmed;
                    _relayProbeBanner = null;
                    _actions.Invalidate();
                }, password: !_relayShowToken, selectAll: true, maxLength: 600);
                return true;
            case "windowslink.relaytest":
                _actions.CloseInlineEdit(commit: true);
                if (TryValidateRelayDraft(link, out string probeEndpoint, out string? probeToken, out string? probeFp))
                    ProbeRelay(link, probeEndpoint, probeToken, probeFp);
                return true;
            case "windowslink.relaysave":
                // Commit an active field before validation, including when invoked from the keyboard.
                _actions.CloseInlineEdit(commit: true);
                if (TryValidateRelayDraft(link, out string endpoint, out string? token, out string? fp))
                    RunWindows(() => link.SetRelayAsync(endpoint, token, fp), success: CloseRelayEditor);
                return true;
            case "windowslink.relaysync":
                _actions.CloseInlineEdit(commit: false);
                SyncRelayToPeers(link);
                return true;
            case "windowslink.relayclear":
                _actions.CloseInlineEdit(commit: false);
                RunWindows(() => link.SetRelayAsync(null, null, null), success: CloseRelayEditor); return true;
            case "windowslink.relayoffer.accept":
                link.RelayOffer?.Decision.TrySetResult(true); _actions.Invalidate(); return true;
            case "windowslink.relayoffer.decline":
                link.RelayOffer?.Decision.TrySetResult(false); _actions.Invalidate(); return true;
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
                case "windowslink.drive":
                    if (_shareDrives?.Contains(target) == true) ToggleShare(link, target, remove: true);
                    break;
                case "windowslink.unshare":
                    if (int.TryParse(target, out int shareIndex))
                    {
                        var shares = link.SharedFolders;
                        if ((uint)shareIndex < (uint)shares.Length)
                        {
                            string removed = shares[shareIndex];
                            RunWindows(() => Task.Run(() => link.RemoveSharedFolder(removed)));
                        }
                    }
                    break;
            }
        }
        return true;
    }

    private async void ProbeRelay(WindowsLink link, string endpoint, string? token, string? certFingerprint)
    {
        if (_relayProbing || _windowsBusy) return;
        _relayProbing = true;
        _relayProbeBanner = (L10n.T("WindowsLink.RelayTesting"), false, false);
        _actions.Invalidate();
        WindowsLinkRelayProbeResult? result = null;
        try
        {
            result = await Task.Run(() => link.ProbeRelayAsync(endpoint, token, certFingerprint)).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            ExceptionDiagnostics.Record("WindowsLink.RelayProbe", error);
        }
        _actions.Host.TryPost(() =>
        {
            _relayProbing = false;
            _relayProbeBanner = result is { } r
                ? WindowsLinkUi.ProbeFeedback(r)
                : (L10n.T("WindowsLink.RelayTestUnreachable"), false, true);
            if (_active) _actions.Invalidate();
        });
    }

    private async void SyncRelayToPeers(WindowsLink link)
    {
        if (_relaySyncing || _windowsBusy) return;
        _relaySyncing = true;
        _actions.Invalidate();
        WindowsLink.WindowsLinkRelaySyncSummary? summary = null;
        string? error = null;
        try
        {
            summary = await Task.Run(() => link.SyncRelayToPeersAsync()).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            if (failure is not OperationCanceledException) ExceptionDiagnostics.Record("WindowsLink.RelaySync", failure);
            error = WindowsLinkUi.Error(failure);
        }
        _actions.Host.TryPost(() =>
        {
            _relaySyncing = false;
            if (_active)
            {
                string message = error ?? (summary is { } s ? WindowsLinkUi.SyncFeedback(s) : L10n.T("WindowsLink.OperationFailed"));
                _actions.ShowNotice(message);
                _actions.Invalidate();
            }
        });
    }

    private bool CancelWindowsPairing()
    {
        if (!IsWindowsPage) return false;
        if (_actions.Host.Windows?.Pairing is { } pairing)
        {
            if (!pairing.Decision.TrySetResult(false)) pairing.Cancel();
            return true;
        }
        if (_actions.Host.Windows?.RelayOffer is { } offer)
        {
            offer.Decision.TrySetResult(false);
            return true;
        }
        return false;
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

    internal static string ConnectionStatus(WindowsLinkDevice peer, DeviceConnectionState? state = null) =>
        L10n.T(state switch
        {
            DeviceConnectionState.Connecting => "Phone.ChannelConnecting",
            DeviceConnectionState.Disconnecting => "Bluetooth.Disconnecting",
            _ when peer.Route == WindowsLinkRoute.Lan => "WindowsLink.ConnectedLan",
            _ when peer.Route == WindowsLinkRoute.Relay => "WindowsLink.ConnectedRelay",
            _ => peer.Paused ? "WindowsLink.Paused" : "Phone.Disconnected",
        });

    internal static string RelayStatusLabel(WindowsLink link) =>
        !link.RelayConfigured ? L10n.T("WindowsLink.RelayOff") : L10n.T(link.RelayHealth switch
        {
            WindowsLinkRelayHealth.Ready => "WindowsLink.RelayReady",
            WindowsLinkRelayHealth.CertificateError => "WindowsLink.RelayStatusCertError",
            WindowsLinkRelayHealth.AuthFailed => "WindowsLink.RelayStatusAuthFailed",
            WindowsLinkRelayHealth.Unreachable => "WindowsLink.RelayStatusUnreachable",
            _ => "WindowsLink.RelayConfigured",
        });

    internal static (string Text, bool IsSuccess, bool IsError) ProbeFeedback(WindowsLinkRelayProbeResult result) => result.Status switch
    {
        WindowsLinkRelayProbeStatus.Ok => (string.Format(L10n.T("WindowsLink.RelayTestOk"), result.LatencyMs), true, false),
        WindowsLinkRelayProbeStatus.CertificateMismatch => (L10n.T("WindowsLink.RelayTestCertMismatch"), false, true),
        WindowsLinkRelayProbeStatus.CertificateUntrusted => (L10n.T("WindowsLink.RelayTestCertUntrusted"), false, true),
        WindowsLinkRelayProbeStatus.KeyRejected => (L10n.T("WindowsLink.RelayTestKeyRejected"), false, true),
        _ => (L10n.T("WindowsLink.RelayTestUnreachable"), false, true),
    };

    internal static string SyncFeedback(WindowsLink.WindowsLinkRelaySyncSummary summary)
    {
        if (summary.Total == 0) return L10n.T("WindowsLink.RelaySyncNoPeers");
        if (summary.Accepted == 1 && summary.SinglePeerName != null)
            return string.Format(L10n.T("WindowsLink.RelaySyncAccepted"), summary.SinglePeerName);
        if (summary.Accepted > 0)
            return string.Format(L10n.T("WindowsLink.RelaySyncAcceptedMany"), summary.Accepted);
        if (summary.Unsupported == summary.Total)
            return L10n.T("WindowsLink.RelaySyncUnsupported");
        if (summary.Declined > 0)
            return L10n.T("WindowsLink.RelaySyncDeclined");
        if (summary.Busy > 0)
            return L10n.T("WindowsLink.Busy");
        return L10n.T("WindowsLink.OperationFailed");
    }

    internal static string Error(Exception error) => error is WindowsFileException fileError
        ? WindowsFileText.Error(fileError.Code)
        : L10n.T(error switch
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
