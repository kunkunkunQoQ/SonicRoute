using System.Diagnostics;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginUi
{
    internal string ImagePath(string source) => source.StartsWith("data:", StringComparison.Ordinal)
        ? PluginFiles.Resolve(slot.Files.Data(slot.Manifest.Id), source[5..])
        : PluginFiles.Resolve(DirectoryPath, source);

    internal NativeAppIconService.IconBitmap? ReadImage(string source, int size)
    {
        string path = ImagePath(source);
        if (!path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
        using var file = File.OpenRead(path);
        if (file.Length is < 1 or > 16777216) return null;
        var bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        return UiBitmap.TryDecodePng(bytes, size, out var pixels, out int w, out int h) ? new(pixels, w, h) : null;
    }

    private bool _prompting;
    private long _nextPrompt;
    private LayeredWindow? _activePrompt;
    private void CloseActivePrompt()
    {
        var p = _activePrompt;
        _activePrompt = null;
        p?.CloseWindow();
    }
    private void Prompt(PluginFrame f)
    {
        bool open = f.Type == "shell.open";
        bool textPrompt = f.Type == "ui.prompt";
        PluginManifest.Check(session != null && !_prompting && Environment.TickCount64 >= _nextPrompt &&
            (open ? Has("ui.shell") : Has("ui.page") || Has("ui.modify_existing")));
        if (textPrompt)
        {
            string message = f.Text ?? "";
            string initial = f.Value ?? "";
            var opts = f.Ui ?? default;
            string placeholder = opts.Str("placeholder");
            bool password = opts.Flag("password");
            int maxLength = Math.Clamp(opts.Int("maxLength", 1024), 1, 4096);
            PluginManifest.Check(message.Length is > 0 and <= 512 && !message.Any(char.IsControl) &&
                initial.Length <= 4096 && !initial.Any(char.IsControl) &&
                placeholder.Length <= 128 && !placeholder.Any(char.IsControl));
            _prompting = true;
            var theme = UiThemePalette.Resolve(Host.Config);
            _activePrompt = PluginPromptWindow.Show(theme, Host.PluginWindow.Handle, Title, message, initial,
                placeholder, password, maxLength, (ok, text) =>
                {
                    _activePrompt = null;
                    _prompting = false;
                    _nextPrompt = Environment.TickCount64 + 1000;
                    if (Online) Send(new("reply", Id: f.Id, Ok: ok, Text: ok ? text : null));
                });
            return;
        }
        var value = (open ? f.Value : f.Text) ?? "";
        PluginManifest.Check(value.Length is > 0 and <= 2048 && !value.Any(char.IsControl));
        bool directory = open && f.Verb == "folder";
        if (directory)
        {
            var root = slot.Files.Data(slot.Manifest.Id);
            value = value == "." ? root : PluginFiles.Resolve(root, value);
            PluginFiles.Safe(value);
            PluginManifest.Check(Directory.Exists(value));
        }
        else if (open)
        {
            PluginManifest.Check(Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
                uri.UserInfo == "" && uri.Host != "" && !value.Contains('\\'));
            value = uri.AbsoluteUri;
        }
        _prompting = true;
        var confirmTheme = UiThemePalette.Resolve(Host.Config);
        _activePrompt = PluginConfirmWindow.Show(confirmTheme, Host.PluginWindow.Handle, Title, value, ok =>
        {
            _activePrompt = null;
            _prompting = false;
            _nextPrompt = Environment.TickCount64 + 1000;
            bool accepted = ok && Online;
            if (accepted && open)
            {
                try
                {
                    if (directory) PluginFiles.Safe(value);
                    using var process = Process.Start(new ProcessStartInfo(value) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    slot.Log = ex.Message;
                    accepted = false;
                }
            }
            if (Online) Send(new("reply", Id: f.Id, Ok: accepted));
        });
    }
}

internal sealed class PluginConfirmWindow : LayeredWindow
{
    private const float DialogWidth = 380f, Pad = 18f, BtnH = 32f;
    private UiThemePalette _theme;
    private readonly string _title, _message;
    private readonly Action<bool> _onDone;
    private readonly UiHitMap _hit = new();
    private string? _hover, _pressed;
    private bool _done;

    private PluginConfirmWindow(UiThemePalette theme, nint owner, string title, string message, Action<bool> onDone)
        : base(DialogWidth, 150f, DialogWidth, 130f)
    {
        _theme = theme;
        _title = title;
        _message = message;
        _onDone = onDone;
        OwnerHandle = owner;
        TopMost = true;
        ToolWindow = true;
        DestroyOnClose = true;
    }

    internal static PluginConfirmWindow Show(UiThemePalette theme, nint owner, string title, string message, Action<bool> onDone)
    {
        var msgSize = D2dSharedContext.Instance.MeasureText(message, UiMetrics.FontFamily, 12.5f, 400, DialogWidth - 2 * Pad, 180f, true);
        float msgH = Math.Clamp(MathF.Ceiling(msgSize.Height), 20f, 180f);
        float h = Pad + 24f + 10f + msgH + 18f + BtnH + Pad;
        var win = new PluginConfirmWindow(theme, owner, title, message, onDone);
        GetMonitorWorkAreaForWindow(owner, out int ml, out int mt, out int mr, out int mb, out uint dpi);
        float scale = dpi / 96f;
        int wp = (int)MathF.Ceiling(DialogWidth * scale), hp = (int)MathF.Ceiling(h * scale);
        win.SetBoundsPx(ml + Math.Max(0, (mr - ml - wp) / 2), mt + Math.Max(0, (mb - mt - hp) / 2), DialogWidth, h);
        win.Show(activate: true);
        return win;
    }

    protected override string GetWindowTitle() => _title;
    protected override UiHitMap InputMap => _hit;

    internal override void ApplyTheme(UiThemePalette theme)
    {
        _theme = theme;
        Invalidate();
    }

    protected override void OnRender(D2dTarget g, float widthDip, float heightDip)
    {
        _hit.Clear();
        var outer = new UiRect(0.5f, 0.5f, widthDip - 1f, heightDip - 1f);
        g.FillRoundedRect(outer, UiMetrics.CardCornerRadius, _theme.SurfaceBg);
        g.DrawRoundedRect(outer, UiMetrics.CardCornerRadius, _theme.Border, 1f);

        g.DrawText(_title, new(Pad, Pad, widthDip - 2 * Pad - 28f, 24f), _theme.TextPrimary, 14f, 600);
        UiPrimitives.DrawGhostIconButton(g, _theme, _hit, "confirm.close", new(widthDip - Pad - 24f, Pad, 24f, 24f), UiIcon.Close);

        float msgY = Pad + 34f;
        float btnY = heightDip - Pad - BtnH;
        float msgH = MathF.Max(20f, btnY - 18f - msgY);
        g.DrawText(_message, new(Pad, msgY, widthDip - 2 * Pad, msgH), _theme.TextSecondary, 12.5f, 400,
            UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: true);

        const float btnW = 84f;
        var okRect = new UiRect(widthDip - Pad - btnW, btnY, btnW, BtnH);
        var cancelRect = new UiRect(okRect.X - 8f - btnW, btnY, btnW, BtnH);
        UiPrimitives.DrawSecondaryButton(g, _theme, _hit, "confirm.cancel", cancelRect, L10n.T("Auto.Cancel"), fontSize: 12.5f);
        UiPrimitives.DrawAccentButton(g, _theme, _hit, "confirm.ok", okRect, L10n.T("Color.Confirm"), fontSize: 12.5f);
    }

    protected override void OnPointerMove(float xDip, float yDip, bool leftDown)
    {
        var hit = _hit.HitTest(xDip, yDip);
        _hover = hit?.Id;
        if (_hit.UpdateHover(xDip, yDip)) Invalidate();
        SetCursorKind(hit?.Cursor ?? UiCursorKind.Arrow);
    }

    protected override void OnPointerDown(UiPointerEventArgs e)
    {
        if (e.Button != UiMouseButton.Left) return;
        _pressed = _hit.HitTest(e.X, e.Y)?.Id;
        _hit.Preview(_hover, _pressed);
        Invalidate();
    }

    protected override void OnPointerUp(UiPointerEventArgs e)
    {
        if (e.Button != UiMouseButton.Left) return;
        string? pressed = _pressed;
        _pressed = null;
        _hit.Preview(_hover, null);
        Invalidate();
        if (pressed == null || _hit.HitTest(e.X, e.Y)?.Id != pressed) return;
        switch (pressed)
        {
            case "confirm.ok": Finish(true); break;
            case "confirm.cancel": case "confirm.close": Finish(false); break;
        }
    }

    protected override bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        if (vk == 0x1B) { Finish(false); return true; }
        if (vk == 0x0D) { Finish(true); return true; }
        return false;
    }

    protected override void OnClosed()
    {
        Finish(false);
        base.OnClosed();
    }

    private void Finish(bool ok)
    {
        if (_done) return;
        _done = true;
        if (Handle != 0) CloseWindow();
        _onDone(ok);
    }
}

internal sealed class PluginPromptWindow : LayeredWindow
{
    private const float DialogWidth = 380f, Pad = 18f, InputH = 34f, BtnH = 32f;
    private UiThemePalette _theme;
    private readonly string _title, _message, _placeholder;
    private readonly bool _password;
    private readonly int _maxLength;
    private readonly Action<bool, string> _onDone;
    private readonly UiHitMap _hit = new();
    private InlineEditHost? _editor;
    private string _text;
    private string? _hover, _pressed;
    private UiRect _inputRect;
    private bool _done;

    private PluginPromptWindow(UiThemePalette theme, nint owner, string title, string message, string initial,
        string placeholder, bool password, int maxLength, Action<bool, string> onDone)
        : base(DialogWidth, 184f, DialogWidth, 160f)
    {
        _theme = theme;
        _title = title;
        _message = message;
        _text = initial;
        _placeholder = placeholder;
        _password = password;
        _maxLength = maxLength;
        _onDone = onDone;
        OwnerHandle = owner;
        TopMost = true;
        ToolWindow = true;
        DestroyOnClose = true;
    }

    internal static PluginPromptWindow Show(UiThemePalette theme, nint owner, string title, string message, string initial,
        string placeholder, bool password, int maxLength, Action<bool, string> onDone)
    {
        var msgSize = D2dSharedContext.Instance.MeasureText(message, UiMetrics.FontFamily, 12.5f, 400, DialogWidth - 2 * Pad, 72f, true);
        float msgH = Math.Clamp(MathF.Ceiling(msgSize.Height), 18f, 72f);
        float h = Pad + 24f + 8f + msgH + 12f + InputH + 16f + BtnH + Pad;
        var win = new PluginPromptWindow(theme, owner, title, message, initial, placeholder, password, maxLength, onDone);
        GetMonitorWorkAreaForWindow(owner, out int ml, out int mt, out int mr, out int mb, out uint dpi);
        float scale = dpi / 96f;
        int wp = (int)MathF.Ceiling(DialogWidth * scale), hp = (int)MathF.Ceiling(h * scale);
        win.SetBoundsPx(ml + Math.Max(0, (mr - ml - wp) / 2), mt + Math.Max(0, (mb - mt - hp) / 2), DialogWidth, h);
        win.Show(activate: true);
        return win;
    }

    protected override string GetWindowTitle() => _title;
    protected override UiHitMap InputMap => _hit;
    protected override InlineEditHost? ActiveEditor => _editor;

    internal override void ApplyTheme(UiThemePalette theme)
    {
        _theme = theme;
        _editor?.SetTheme(theme.SurfaceBg, theme.TextPrimary);
        Invalidate();
    }

    protected override void OnShown() => OpenEditor();

    private void OpenEditor()
    {
        if (_done || _editor?.IsOpen == true) return;
        _editor?.Dispose();
        _editor = new InlineEditHost();
        _editor.TextChanged += (_, s) => _text = s;
        _editor.Committed += (_, s, viaEnter) =>
        {
            _text = s;
            if (viaEnter) Finish(true);
            else Invalidate();
        };
        var rect = _inputRect.IsEmpty ? new UiRect(Pad, 88f, WidthDip - 2 * Pad, InputH) : _inputRect;
        _editor.Open(this, "prompt.input", _text, rect, 12.5f, _theme.SurfaceBg, _theme.TextPrimary,
            password: _password, selectAll: true, maxLength: _maxLength);
        Invalidate();
    }

    protected override void OnRender(D2dTarget g, float widthDip, float heightDip)
    {
        _hit.Clear();
        var outer = new UiRect(0.5f, 0.5f, widthDip - 1f, heightDip - 1f);
        g.FillRoundedRect(outer, UiMetrics.CardCornerRadius, _theme.SurfaceBg);
        g.DrawRoundedRect(outer, UiMetrics.CardCornerRadius, _theme.Border, 1f);

        g.DrawText(_title, new(Pad, Pad, widthDip - 2 * Pad - 28f, 24f), _theme.TextPrimary, 14f, 600);
        UiPrimitives.DrawGhostIconButton(g, _theme, _hit, "prompt.close", new(widthDip - Pad - 24f, Pad, 24f, 24f), UiIcon.Close);

        float msgY = Pad + 32f;
        float btnY = heightDip - Pad - BtnH;
        _inputRect = new(Pad, btnY - 16f - InputH, widthDip - 2 * Pad, InputH);
        float msgH = MathF.Max(18f, _inputRect.Y - 12f - msgY);
        g.DrawText(_message, new(Pad, msgY, widthDip - 2 * Pad, msgH), _theme.TextSecondary, 12.5f, 400,
            UiTextAlign.Leading, UiVertAlign.Top, wrap: true, ellipsis: true);

        if (_editor is { IsOpen: true } ed)
        {
            var inner = UiPrimitives.DrawTextBoxFrame(g, _theme, _inputRect, highlight: true, search: false);
            ed.SetLayout(_inputRect, inner, new(0, 0, widthDip, heightDip), 12.5f, false, _placeholder);
        }
        else
        {
            string shown = _password && _text.Length > 0 ? new string('•', _text.Length) : _text;
            UiPrimitives.DrawTextBox(g, _theme, _hit, "prompt.input", _inputRect, shown, _placeholder, fontSize: 12.5f);
        }

        const float btnW = 84f;
        var okRect = new UiRect(widthDip - Pad - btnW, btnY, btnW, BtnH);
        var cancelRect = new UiRect(okRect.X - 8f - btnW, btnY, btnW, BtnH);
        UiPrimitives.DrawSecondaryButton(g, _theme, _hit, "prompt.cancel", cancelRect, L10n.T("Auto.Cancel"), fontSize: 12.5f);
        UiPrimitives.DrawAccentButton(g, _theme, _hit, "prompt.ok", okRect, L10n.T("Color.Confirm"), fontSize: 12.5f);
    }

    protected override void OnPointerMove(float xDip, float yDip, bool leftDown)
    {
        var hit = _hit.HitTest(xDip, yDip);
        _hover = hit?.Id;
        if (_hit.UpdateHover(xDip, yDip)) Invalidate();
        SetCursorKind(hit?.Cursor ?? UiCursorKind.Arrow);
    }

    protected override void OnPointerDown(UiPointerEventArgs e)
    {
        if (e.Button != UiMouseButton.Left) return;
        _pressed = _hit.HitTest(e.X, e.Y)?.Id;
        _hit.Preview(_hover, _pressed);
        Invalidate();
    }

    protected override void OnPointerUp(UiPointerEventArgs e)
    {
        if (e.Button != UiMouseButton.Left) return;
        string? pressed = _pressed;
        _pressed = null;
        _hit.Preview(_hover, null);
        Invalidate();
        if (pressed == null || _hit.HitTest(e.X, e.Y)?.Id != pressed) return;
        switch (pressed)
        {
            case "prompt.ok": Finish(true); break;
            case "prompt.cancel": case "prompt.close": Finish(false); break;
            case "prompt.input": OpenEditor(); break;
        }
    }

    protected override bool OnKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        if (vk == 0x1B) { Finish(false); return true; }
        if (vk == 0x0D) { Finish(true); return true; }
        return false;
    }

    protected override void OnClosed()
    {
        Finish(false);
        base.OnClosed();
    }

    private void Finish(bool ok)
    {
        if (_done) return;
        _done = true;
        string text = _editor is { IsOpen: true } ed ? ed.GetText() : _text;
        _editor?.Dispose();
        _editor = null;
        if (Handle != 0) CloseWindow();
        _onDone(ok, text);
    }
}
