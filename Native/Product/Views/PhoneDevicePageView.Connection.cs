#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PhoneDevicePageView
{
    private const string AdbTabQr = "phone.adbtab.qr";
    private const string AdbTabCode = "phone.adbtab.code";
    private const string AdbTabDirect = "phone.adbtab.direct";

    private static float PhoneTextHeight(string value, float width, float size = 12f) =>
        MathF.Max(size * 1.35f, D2dSharedContext.Instance.MeasureText(value, UiMetrics.FontFamily, size, 400,
            MathF.Max(1f, width), 1024f, wrap: true).Height);

    private static float PhoneTextWidth(string value, float size = 12f, int weight = 400) =>
        MathF.Ceiling(D2dSharedContext.Instance.MeasureText(value, UiMetrics.FontFamily, size, weight, 1600f, 100f, false).Width);

    internal static void DrawConnectionIconBadge(D2dTarget g, UiThemePalette theme, UiRect box, UiIcon icon, bool active)
    {
        var fill = active ? UiColor.Blend(theme.SurfaceBg, theme.Accent, theme.IsDark ? 0.16 : 0.11) : theme.Overlay;
        var ink = active ? theme.Accent : theme.TextSecondary;
        g.FillRoundedRect(box, 9f, fill);
        g.DrawIcon(icon, box.Deflate(8f), ink, 1.75f);
    }

    private void SelectAdbTab(AdbConnectionTab tab)
    {
        if (_adbTab == tab || _busy || !AndroidConnectionVisible) return;
        if (tab != AdbConnectionTab.Direct && _pairedConnection != null)
        {
            _pairedConnection = null;
            _connectAddress = "";
        }
        _actions.CloseInlineEdit(commit: false);
        ClearPairCode();
        _pairStage = AdbPairStage.Idle;
        SetStatus("", false);
        if (tab == AdbConnectionTab.Code && _pairAddressAutoFilled)
        {
            _pairAddress = "";
            _pairAddressAutoFilled = false;
            _pairChoice = null;
            _pairAddressNotice = null;
        }
        _adbTab = tab;
        UpdateQrPairing();
        _actions.Invalidate();
    }

    private float RenderConnectionView(D2dTarget g, UiThemePalette t, float x, float y, float w)
    {
        if (_bluetoothConnectionChoice) return RenderBluetoothConnection(g, t, x, y, w);
        if (_windowsConnectionChoice) return RenderWindowsConnection(g, t, x, y, w);
        if (_airPlayConnectionChoice)
        {
            var bounds = new UiRect(x, y, w, _airPlay.MeasureHeight(w - 26f) + 26f);
            UiPrimitives.DrawCard(g, t, bounds, DeviceCardRadius);
            _airPlay.Render(g, t, _hit, bounds.Deflate(13f));
            return bounds.Bottom + DeviceCardGap;
        }

        y = RenderAppConnection(g, t, x, y, w);
        return RenderAdbConnectionCard(g, t, x, y, w);
    }

    private float RenderAdbConnectionCard(D2dTarget g, UiThemePalette t, float x, float y, float w)
    {
        const float pad = DeviceCardPadding;
        float inner = MathF.Max(1f, w - 2f * pad);
        float qx = x + pad;

        string wireless = L10n.T("Phone.AdbMethod");
        float headingW = PhoneTextWidth(wireless, DeviceHeadingSize, 600);

        ReadOnlySpan<UiTextSegment> segments =
        [
            new(AdbTabQr, L10n.T("Phone.QrPairTitle")),
            new(AdbTabCode, L10n.T("Phone.AdbTabCode")),
            new(AdbTabDirect, L10n.T("Phone.AdbTabDirect")),
        ];
        Span<float> segWidths = stackalloc float[3];
        float segTotalW = MathF.Min(inner, UiSegmentedSwitch.MeasureTextSegments(segments, segWidths, fontSize: 11.5f, horizontalPadding: 16f, minSegmentWidth: 52f));
        bool tabsBeside = headingW + 12f + segTotalW <= inner;
        float headerH = tabsBeside ? 28f : 22f + 8f + 28f;
        const float divGap = 11f;

        float bodyH = MeasureAdbTabBody(inner);
        float usbExtraH = _adbTab != AdbConnectionTab.Direct && _restorableUsb.Length > 0
            ? 14f + 40f * _restorableUsb.Length - 8f : 0f;

        var card = new UiRect(x, y, w, pad * 2f + headerH + divGap + bodyH + usbExtraH);
        UiPrimitives.DrawCard(g, t, card, DeviceCardRadius);

        var headingRect = new UiRect(qx, y + pad, tabsBeside ? inner - segTotalW - 10f : inner, tabsBeside ? 28f : 22f);
        g.DrawText(wireless, headingRect, t.TextPrimary, DeviceHeadingSize, 600, UiTextAlign.Leading, UiVertAlign.Center);
        _hit.DescribeText("phone.adb.heading", headingRect, wireless);

        var segRect = tabsBeside
            ? new UiRect(card.Right - pad - segTotalW, y + pad, segTotalW, 28f)
            : new UiRect(qx, headingRect.Bottom + 8f, segTotalW, 28f);
        UiSegmentedSwitch.DrawTextSegments(g, t, _hit, segRect, segments, segWidths, (int)_adbTab, enabled: !_busy, motion: _textSwitches);

        float divY = y + pad + headerH + 6f;
        g.DrawLine(qx, divY, card.Right - pad, divY, t.Rule(g).WithAlphaFraction(0.65f), 1f, roundCaps: false);
        float bodyY = divY + 6f;

        float bodyEnd = _adbTab switch
        {
            AdbConnectionTab.Qr => RenderAdbQrTab(g, t, qx, bodyY, inner),
            AdbConnectionTab.Code => RenderAdbCodeTab(g, t, qx, bodyY, inner),
            _ => RenderAdbDirectTab(g, t, qx, bodyY, inner),
        };

        if (usbExtraH > 0f)
        {
            float usbDivY = bodyEnd + 6f;
            g.DrawLine(qx, usbDivY, card.Right - pad, usbDivY, t.Rule(g).WithAlphaFraction(0.55f), 1f, roundCaps: false);
            float uy = usbDivY + 8f;
            foreach (var device in _restorableUsb)
            {
                UiPrimitives.DrawSecondaryButton(g, t, _hit, "phone.restoreusb:" + AndroidDeviceIdentity.Key(device),
                    new UiRect(qx, uy, inner, 32f), string.Format(L10n.T("Phone.RestoreUsbDevice"), device.Name), enabled: !_busy, fontSize: 11.5f);
                uy += 40f;
            }
        }

        return card.Bottom + DeviceCardGap;
    }

    private bool QrStopped => _pairStage is AdbPairStage.Cancelled or AdbPairStage.Failed;
    private string QrHint => _qrErrorMessage ?? (QrStopped ? "" : L10n.T(_qrRetry ? "Phone.QrRetryHint" : "Phone.QrRefreshHint"));

    private float MeasureAdbTabBody(float inner)
    {
        if (_adbTab == AdbConnectionTab.Qr)
        {
            const float qrSide = 132f;
            bool stacked = inner < 360f;
            float textW = stacked ? inner : MathF.Max(1f, inner - qrSide - 16f);
            float guideH = PhoneTextHeight(L10n.T("Phone.QrPairSteps"), textW);
            float hintH = PhoneTextHeight(QrHint, textW, 11.5f);
            float infoH = guideH + 6f + hintH + 10f + 28f;
            return stacked ? qrSide + 12f + infoH : MathF.Max(qrSide, infoH);
        }
        if (_adbTab == AdbConnectionTab.Code)
        {
            float guideH = PhoneTextHeight(L10n.T("Phone.CodePairSteps"), inner);
            float noticeH = PairNotice is { } notice ? 6f + PhoneTextHeight(notice, inner, 11.5f) : 0f;
            if (IsAdbCodeHorizontal(inner, out _, out _, out _)) return guideH + 10f + 18f + 4f + 32f + noticeH;
            float addrH = PhoneTextHeight(L10n.T("Phone.PairingAddressLabel"), inner);
            float codeH = PhoneTextHeight(L10n.T("Phone.PairingCodeLabel"), inner);
            return guideH + 10f + addrH + 4f + 32f + 8f + codeH + 4f + 34f + 10f + 32f + noticeH;
        }
        else
        {
            float guideH = PhoneTextHeight(L10n.T(_pairedConnection != null ? "Phone.PairedEnterPort" : "Phone.DirectConnectDesc"), inner);
            string? searchStatus = _savedSearchStatus == null ? null : L10n.T(_savedSearchStatus);
            float searchH = searchStatus == null ? 0f : 6f + PhoneTextHeight(searchStatus, inner);
            float usbH = 40f * _restorableUsb.Length;
            return guideH + 10f + 32f + searchH + usbH;
        }
    }

    private float RenderAdbQrTab(D2dTarget g, UiThemePalette t, float x, float y, float w)
    {
        const float qrSide = 132f;
        bool stacked = w < 360f;
        string qrGuide = L10n.T("Phone.QrPairSteps");
        string qrHint = QrHint;
        string refreshLabel = L10n.T(PairInProgress ? "Auto.Cancel" : QrStopped ? "Phone.ShowQr" : "Apps.Refresh");

        float textW = stacked ? w : MathF.Max(1f, w - qrSide - 16f);
        float guideH = PhoneTextHeight(qrGuide, textW);
        float hintH = PhoneTextHeight(qrHint, textW, 11.5f);
        float infoH = guideH + 6f + hintH + 10f + 28f;
        float rowH = stacked ? qrSide + 12f + infoH : MathF.Max(qrSide, infoH);

        var qr = stacked
            ? new UiRect(x + (w - qrSide) * 0.5f, y, qrSide, qrSide)
            : new UiRect(x, y + (rowH - qrSide) * 0.5f, qrSide, qrSide);
        if (CanShowQr && !PairInProgress) _hit.Add("phone.qrrefresh", qr, UiCursorKind.Hand, QrStopped ? refreshLabel : L10n.T("Phone.QrRefreshHint"));
        g.FillRoundedRect(qr, 8f, UiColor.White);
        g.DrawRoundedRect(qr, 8f, _hit.IsHover("phone.qrrefresh") ? t.Accent : t.Border, 1f);
        if (_qrBgra != null && _qrSizePx > 0)
            g.DrawBgraBitmap("phone.qr", _qrBgra, _qrSizePx, _qrSizePx, qr.Deflate(4f), version: _qrVersion, nearestNeighbor: true);
        else if (QrStopped || _qrRetry)
            g.DrawIcon(UiIcon.Refresh, qr.Deflate(50f), UiColor.FromRgb(0x68, 0x70, 0x80), 1.75f);
        else
            g.DrawText(L10n.T("Phone.ProcessingStatus"), qr, UiColor.FromRgb(0x68, 0x70, 0x80), 11.5f, 400, UiTextAlign.Center, UiVertAlign.Center);

        float tx = stacked ? x : qr.Right + 16f;
        float ty = stacked ? qr.Bottom + 12f : y + (rowH - infoH) * 0.5f;
        var align = stacked ? UiTextAlign.Center : UiTextAlign.Leading;
        g.DrawText(qrGuide, new UiRect(tx, ty, textW, guideH), t.TextPrimary, 12f, 400, align, UiVertAlign.Top, wrap: true);
        g.DrawText(qrHint, new UiRect(tx, ty + guideH + 6f, textW, hintH), _qrErrorMessage != null ? t.Fail : t.TextSecondary, 11.5f, 400, align, UiVertAlign.Top, wrap: true);

        float btnW = MathF.Min(textW, MathF.Max(78f, PhoneTextWidth(refreshLabel, 11.5f) + 22f));
        float btnX = stacked ? tx + (textW - btnW) * 0.5f : tx;
        UiPrimitives.DrawSecondaryButton(g, t, _hit, PairInProgress ? "phone.canceladb" : "phone.qrrefresh.btn",
            new UiRect(btnX, ty + guideH + 6f + hintH + 10f, btnW, 28f), refreshLabel,
            enabled: PairInProgress || CanShowQr && !_busy, fontSize: 11.5f);

        return y + rowH;
    }

    private bool IsAdbCodeHorizontal(float w, out float addrW, out float codeW, out float btnW)
    {
        const float gap = 8f;
        string addrLabel = L10n.T("Phone.PairingAddressLabel");
        string codeLabel = L10n.T("Phone.PairingCodeLabel");
        string pairLabel = L10n.T(PairInProgress ? "Auto.Cancel" : "Phone.PairAndConnect");
        btnW = MathF.Max(94f, PhoneTextWidth(pairLabel, 12f, 600) + 26f);
        float minAddrW = MathF.Max(150f, PhoneTextWidth(addrLabel, 11.5f) + 6f);
        float minCodeW = MathF.Max(110f, PhoneTextWidth(codeLabel, 11.5f) + 6f);
        if (w < 500f || minAddrW + minCodeW + btnW + gap * 2f > w)
        {
            addrW = codeW = 0f;
            return false;
        }
        float rem = w - btnW - gap * 2f;
        float extra = MathF.Max(0f, rem - minAddrW - minCodeW);
        addrW = minAddrW + extra * 0.62f;
        codeW = MathF.Max(minCodeW, rem - addrW);
        return true;
    }

    private float RenderAdbCodeTab(D2dTarget g, UiThemePalette t, float x, float y, float w)
    {
        string codeGuide = L10n.T("Phone.CodePairSteps");
        string addrLabel = L10n.T("Phone.PairingAddressLabel");
        string codeLabel = L10n.T("Phone.PairingCodeLabel");
        string pairLabel = L10n.T(PairInProgress ? "Auto.Cancel" : "Phone.PairAndConnect");

        float guideH = PhoneTextHeight(codeGuide, w);
        g.DrawText(codeGuide, new UiRect(x, y, w, guideH), t.TextSecondary, 12f, wrap: true);
        float rowY = y + guideH + 10f;

        void DrawPairAddressField(UiRect box)
        {
            if (_pairingServices.Count > 1 && _pairChoice != null && _actions.ActiveInlineEditTag != "phone.pairaddr")
            {
                UiPrimitives.DrawComboBox(g, t, _hit, "phone.pairpick", box, PairingServiceLabel(_pairChoice), enabled: !_busy);
            }
            else
            {
                UiPrimitives.DrawTextBox(g, t, _hit, "phone.pairaddr", box, _pairAddress, "192.168.x.x:port",
                    focused: _actions.ActiveInlineEditTag == "phone.pairaddr", fontSize: 12.5f, enabled: !_busy);
                _hit.DescribeControl("phone.pairaddr", box, addrLabel, UiAccessibleRole.TextBox, null, !_busy);
            }
        }

        float bottom;
        if (IsAdbCodeHorizontal(w, out float addrW, out float codeW, out float btnW))
        {
            const float gap = 8f;

            g.DrawText(addrLabel, new UiRect(x, rowY, addrW, 18f), t.TextSecondary, 11.5f);
            g.DrawText(codeLabel, new UiRect(x + addrW + gap, rowY, codeW, 18f), t.TextSecondary, 11.5f);
            float inputY = rowY + 22f;

            var address = new UiRect(x, inputY, addrW, 32f);
            DrawPairAddressField(address);

            var code = new UiRect(address.Right + gap, inputY, codeW, 32f);
            UiPrimitives.DrawTextBox(g, t, _hit, "phone.paircode", code, _pairCode, "000000",
                focused: _actions.ActiveInlineEditTag == "phone.paircode", mono: true, fontSize: 15f, enabled: !_busy);
            _hit.DescribeControl("phone.paircode", code, codeLabel, UiAccessibleRole.TextBox, null, !_busy);

            UiPrimitives.DrawAccentButton(g, t, _hit, PairInProgress ? "phone.canceladb" : "phone.pairbtn",
                new UiRect(x + w - btnW, inputY, btnW, 32f), pairLabel,
                enabled: PairInProgress || !_busy && HasPairingInput, fontSize: 12f, tooltip: pairLabel);
            bottom = inputY + 32f;
        }
        else
        {
            float addrH = PhoneTextHeight(addrLabel, w);
            g.DrawText(addrLabel, new UiRect(x, rowY, w, addrH), t.TextSecondary, 11.5f, wrap: true);
            var addrBox = new UiRect(x, rowY + addrH + 4f, w, 32f);
            DrawPairAddressField(addrBox);

            float cy = addrBox.Bottom + 8f;
            float codeH = PhoneTextHeight(codeLabel, w);
            g.DrawText(codeLabel, new UiRect(x, cy, w, codeH), t.TextSecondary, 11.5f, wrap: true);
            var codeBox = new UiRect(x, cy + codeH + 4f, w, 34f);
            UiPrimitives.DrawTextBox(g, t, _hit, "phone.paircode", codeBox, _pairCode, "000000",
                focused: _actions.ActiveInlineEditTag == "phone.paircode", mono: true, fontSize: 16f, enabled: !_busy);
            _hit.DescribeControl("phone.paircode", codeBox, codeLabel, UiAccessibleRole.TextBox, null, !_busy);

            var btnRect = new UiRect(x, codeBox.Bottom + 10f, w, 32f);
            UiPrimitives.DrawAccentButton(g, t, _hit, PairInProgress ? "phone.canceladb" : "phone.pairbtn", btnRect, pairLabel,
                enabled: PairInProgress || !_busy && HasPairingInput, fontSize: 12f);
            bottom = btnRect.Bottom;
        }
        if (PairNotice is { } notice)
        {
            float nh = PhoneTextHeight(notice, w, 11.5f);
            g.DrawText(notice, new UiRect(x, bottom + 6f, w, nh),
                _pairAddressAutoFilled ? t.Accent : t.TextSecondary, 11.5f, wrap: true);
            bottom += 6f + nh;
        }
        return bottom;
    }

    private float RenderAdbDirectTab(D2dTarget g, UiThemePalette t, float x, float y, float w)
    {
        string directGuide = L10n.T(_pairedConnection != null ? "Phone.PairedEnterPort" : "Phone.DirectConnectDesc");
        string searchText = L10n.T(_pairedConnection != null ? "Phone.RetrySharing" : "Phone.SearchSavedDevices");
        string connectText = L10n.T("Phone.ConnectShort");

        float directHintH = PhoneTextHeight(directGuide, w);
        g.DrawText(directGuide, new UiRect(x, y, w, directHintH), t.TextSecondary, 12f, wrap: true);

        float searchW = MathF.Min(w * 0.36f, MathF.Max(58f, PhoneTextWidth(searchText, 11.5f) + 20f));
        float connectW = MathF.Min(w * 0.28f, MathF.Max(64f, PhoneTextWidth(connectText, 12f, 600) + 22f));
        var manual = new UiRect(x, y + directHintH + 10f, MathF.Max(1f, w - searchW - connectW - 16f), 32f);
        if (_savedChoice == null)
        {
            UiPrimitives.DrawTextBox(g, t, _hit, "phone.connaddr", manual, _connectAddress, "192.168.x.x:port",
                focused: _actions.ActiveInlineEditTag == "phone.connaddr", fontSize: 12.5f, enabled: !_busy);
            _hit.DescribeControl("phone.connaddr", manual, L10n.T("Phone.DirectConnectTitle"), UiAccessibleRole.TextBox, null, !_busy);
        }
        else
        {
            UiPrimitives.DrawComboBox(g, t, _hit, "phone.saved", manual, SavedLabel(_savedChoice), enabled: !_busy);
        }

        UiPrimitives.DrawSecondaryButton(g, t, _hit, "phone.searchsaved", new UiRect(manual.Right + 8f, manual.Y, searchW, 32f),
            searchText, fontSize: 11.5f, enabled: !_busy && _manualSearchAddress == null);

        bool canConnect = !_busy && (_pairedConnection != null ? NormalizePairedAddress() != null :
            _savedChoice != null ? _manualSearchAddress == null : !string.IsNullOrWhiteSpace(_connectAddress));
        UiPrimitives.DrawAccentButton(g, t, _hit, "phone.connbtn", new UiRect(x + w - connectW, manual.Y, connectW, 32f),
            connectText, fontSize: 12f, enabled: canConnect);

        float dy = manual.Bottom;
        if (_savedSearchStatus != null)
        {
            string searchStatus = L10n.T(_savedSearchStatus);
            float sh = PhoneTextHeight(searchStatus, w);
            g.DrawText(searchStatus, new UiRect(x, dy + 6f, w, sh), t.TextSecondary, 12f, wrap: true);
            dy += 6f + sh;
        }
        foreach (var device in _restorableUsb)
        {
            UiPrimitives.DrawSecondaryButton(g, t, _hit, "phone.restoreusb:" + AndroidDeviceIdentity.Key(device),
                new UiRect(x, dy + 8f, w, 32f), string.Format(L10n.T("Phone.RestoreUsbDevice"), device.Name), enabled: !_busy, fontSize: 11.5f);
            dy += 40f;
        }
        return dy;
    }
}
#endif
