using System.Runtime.InteropServices;

namespace SonicRoute.Native.Ui;

internal abstract class OwnedEditorWindow : LayeredWindow
{
    private readonly LayeredWindow _owner;
    private bool _disabledOwner;

    protected OwnedEditorWindow(LayeredWindow owner, float width, float height, float minWidth, float minHeight)
        : base(width, height, minWidth, minHeight)
    {
        _owner = owner;
        ToolWindow = DestroyOnClose = true;
        OwnerHandle = owner.Handle;
    }

    protected void ShowEditor()
    {
        GetMonitorWorkAreaForWindow(_owner.Handle, out int l, out int t, out int r, out int b, out uint dpi);
        float scale = dpi / 96f;
        int w = (int)MathF.Round(WidthDip * scale), h = (int)MathF.Round(HeightDip * scale);
        int x = Math.Clamp(_owner.LeftPx + (_owner.WidthPx - w) / 2, l, Math.Max(l, r - w));
        int y = Math.Clamp(_owner.TopPx + (_owner.HeightPx - h) / 2, t, Math.Max(t, b - h));
        MovePx(x, y);
        EnsureCreated(GetWindowTitle());
        try
        {
            _disabledOwner = IsWindowEnabled(_owner.Handle);
            if (_disabledOwner) EnableWindow(_owner.Handle, false);
            Show(activate: true);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    protected virtual float TitleBarActionsWidth => 52f;

    protected override int HitTestNonClient(float xDip, float yDip) =>
        yDip < 34f && xDip < WidthDip - TitleBarActionsWidth ? 2 /* HTCAPTION */ : 1;

    protected void DrawEditorChrome(D2dTarget g, UiThemePalette theme, UiHitMap hit, string closeId, float width, float height)
    {
        var surface = new UiRect(0.5f, 0.5f, width - 1f, height - 1f);
        g.FillRoundedRect(surface, 8f, theme.SurfaceBg);
        g.DrawRoundedRect(surface, 8f, theme.Border, 1f);
        g.DrawText(GetWindowTitle(), new UiRect(16f, 0f, width - TitleBarActionsWidth - 12f, 34f), theme.TextPrimary, 14f, 600);
        UiPrimitives.DrawGhostIconButton(g, theme, hit, closeId, new UiRect(width - 46f, 1f, 45f, 32f), UiIcon.Close, 13f);
    }

    protected static void DrawEditorButtons(D2dTarget g, UiThemePalette theme, UiHitMap hit,
        string okId, string cancelId, float width, float height, bool enabled = true)
    {
        var cancel = new UiRect(width - 127f, height - 56f, 100f, 36f);
        UiPrimitives.DrawSecondaryButton(g, theme, hit, okId, cancel.Offset(-110f, 0f), L10n.T("Color.Confirm"),
            enabled: enabled, fontSize: 13f, radius: 8f);
        UiPrimitives.DrawSecondaryButton(g, theme, hit, cancelId, cancel, L10n.T("Auto.Cancel"), fontSize: 13f, radius: 8f);
    }

    protected override void OnClosed()
    {
        if (_disabledOwner && _owner.Handle != 0)
        {
            EnableWindow(_owner.Handle, true);
            if (_owner.IsVisible) _owner.RequestFocus();
        }
        base.OnClosed();
    }

    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32.dll")] private static extern bool EnableWindow(nint hwnd, bool enable);
}
