using SonicRoute.Core.Models;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PhoneAudioWindowView
{
    private const string WindowsChoice = "windows:";
    private const string WindowsAppPrefix = "companion.windows:";
    private const string ReturnToWindows = "companion.drop.windows";
    private const float AppRowHeight = 50f, AppRowGap = 4f;
    private string? _windowsSelected;
    private WindowsLinkPeer? _windowsPeer;
    private WindowsLinkApp? _pressWindowsApp;
    private bool _windowsWired;
    private int _windowsRefreshPending;

    internal bool IsWindowsReturn(WindowsLinkReceive source) =>
        IsVisible && ReferenceEquals(_windowsPeer, source.Peer);

    private void AttachWindows()
    {
        if (_windowsWired || _host.Windows is not { } link) return;
        _windowsWired = true;
        link.DevicesChanged += OnCompanionDevicesChanged;
        RefreshWindowsSubscription();
    }

    private void DetachWindows()
    {
        if (_windowsWired && _host.Windows is { } link) link.DevicesChanged -= OnCompanionDevicesChanged;
        _windowsWired = false;
        RefreshWindowsSubscription();
    }

    private void RefreshWindowsSubscription()
    {
        var peer = _windowsWired && _windowsSelected != null ? _host.Windows?.Connected(_windowsSelected) : null;
        if (ReferenceEquals(peer, _windowsPeer)) return;
        if (_windowsPeer != null)
        {
            _windowsPeer.CatalogChanged -= OnCompanionDevicesChanged;
            _windowsPeer.SelectCatalog(false);
        }
        CancelAppDrag();
        _windowsPeer = peer;
        if (peer != null)
        {
            peer.CatalogChanged += OnCompanionDevicesChanged;
            peer.SelectCatalog(true);
        }
    }

    private void OnCompanionDevicesChanged()
    {
        if (Interlocked.Exchange(ref _windowsRefreshPending, 1) != 0) return;
        if (!_host.TryPost(() =>
        {
            Volatile.Write(ref _windowsRefreshPending, 0);
            if (IsVisible && !IsDisposed && (_windowsSelected != null || _linkSelected))
            {
                RefreshWindowsSubscription();
                Invalidate();
            }
        })) Volatile.Write(ref _windowsRefreshPending, 0);
    }

    private static UiRect WindowsListBounds(float width, float height) =>
        new(PanelPaddingX, PanelPaddingY, width - PanelPaddingX * 2, MathF.Max(30f, height - 2 * PanelPaddingY - 42f));

    private void RenderWindowsApps(D2dTarget g, float widthDip, float heightDip)
    {
        var list = WindowsListBounds(widthDip, heightDip);
        if (CrossDeviceDragHost.DraggedApp?.ExternalSourceId is { } id &&
            _host.Windows?.FindSource(id) is { } source && IsWindowsReturn(source))
        {
            DrawReturnOverlay(g, list, _externalDragHoverZone == ReturnToWindows, airPlay: false, windows: true);
            return;
        }

        if (_windowsPeer is not { } peer) return;
        var apps = peer.Apps;
        _scroll.ViewportHeight = list.Height;
        _scroll.ContentHeight = apps.Length * (AppRowHeight + AppRowGap);
        _scroll.Clamp();
        var viewport = new UiRect(list.X, list.Y, widthDip - list.X - 2f, list.Height);
        float width = _scroll.MaxOffset > 0.5f ? viewport.Width - UiMetrics.ScrollBarWidth - 2f : list.Width;
        g.PushClip(list);
        _hit.PushClip(list);
        for (int i = 0; i < apps.Length; i++)
        {
            float y = list.Y + 4f + i * (AppRowHeight + AppRowGap) - _scroll.Offset;
            if (y + AppRowHeight < list.Y || y > list.Bottom) continue;
            var app = apps[i];
            string key = WindowsAppPrefix + app.Instance.ToString("N");
            var row = new UiRect(list.X + 4f, y, MathF.Max(1f, width - 6f), AppRowHeight);
            string name = app.DeviceAudio ? L10n.T("WindowsLink.DeviceAudio") : app.Name;
            _hit.Add(key, row, UiCursorKind.Hand, app.CanCapture ? name : L10n.T("WindowsLink.CaptureUnavailable"), animateColor: true);
            _hit.DescribeControl(key, row, name, UiAccessibleRole.Button, null, app.CanCapture);
            PaintAppRow(g, row, key, _pressWindowsApp?.Instance == app.Instance);
            var icon = new UiRect(row.X + 8f, row.CenterY - 14f, 28f, 28f);
            if (app.DeviceAudio) g.DrawIcon(WindowsLinkUi.DeviceIcon, icon, _theme.TextSecondary, 1.7f);
            else if (peer.GetIcon(app.Icon) is { } bitmap)
                g.DrawBgraBitmap(bitmap.BgraPixels, bitmap.BgraPixels, bitmap.Width, bitmap.Height, icon);
            else g.DrawIcon(UiIcon.Application, icon, _theme.TextSecondary, 1.7f);
            g.DrawText(name, new UiRect(icon.Right + 8f, row.Y, MathF.Max(1f, row.Right - icon.Right - 12f), row.Height),
                _theme.TextPrimary, 13f, 600, UiTextAlign.Leading, UiVertAlign.Center);
        }
        _hit.PopClip();
        g.PopClip();
        _scroll.Draw(g, _theme, _hit, "companion.scroll", viewport);
    }

    private void PaintAppRow(D2dTarget g, UiRect row, string id, bool selected, bool playing = false)
    {
        UiColor bg = selected ? _theme.NavSelected : _hit.InteractionColor(id,
            playing ? _theme.Overlay : _theme.SurfaceBgAlpha, _theme.NavHover, _theme.NavSelected);
        UiColor border = selected ? _theme.Accent : _hit.InteractionColor(id,
            _theme.Accent.WithAlpha(0), _theme.Accent, _theme.AccentPressed);
        g.FillRoundedRect(row, 10f, bg);
        g.DrawRoundedRect(row, 10f, border, 1f);
    }

    private async Task ReceiveWindowsDropAsync(WindowsLinkPeer peer, WindowsLinkApp app, bool shared)
    {
        var current = peer.Apps.FirstOrDefault(candidate => candidate.Instance == app.Instance) ?? app;
        try { await peer.StartReceivingAsync(current, shared).ConfigureAwait(false); }
        catch (Exception error)
        {
            string message = current.DeviceAudio && error is WindowsLinkException { Result: WindowsLinkResult.ExclusiveUnavailable }
                ? L10n.T("WindowsLink.SystemExclusiveUnavailable") : WindowsLinkUi.Error(error);
            _host.TryPost(() => _host.PublishOsd("Windows", message, success: false));
        }
    }

    private string? HitTestWindowsReturn(AudioAppInfo? app, float x, float y) =>
        _host.Windows?.FindSource(app?.ExternalSourceId) is { } source && IsWindowsReturn(source) &&
            WindowsListBounds(WidthDip, HeightDip).Contains(x, y) ? ReturnToWindows : null;
}
