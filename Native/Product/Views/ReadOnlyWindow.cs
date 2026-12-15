using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SonicRoute.Native.Graphics;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

// Uses a native read-only EDIT control for text selection, clipboard, and scrolling (GPL-3.0 license viewer).
internal sealed class ReadOnlyWindow
{
    private const string ClassName = "SonicRoute.Native.ReadOnlyWindow";
    private static readonly Dictionary<nint, ReadOnlyWindow> Windows = new();
    private readonly IViewHostActions _actions;
    private readonly nint _owner;
    private nint _window, _detail, _font, _surfaceBrush, _windowBrush;
    private int _textColor, _surfaceColor, _windowColor;
    private bool _disabledOwner;

    public bool IsOpen => _window != 0;

    internal unsafe ReadOnlyWindow(IViewHostActions actions, string licenseText)
    {
        _actions = actions;
        _owner = actions.OwnerWindow.Handle;
        nint module = ShellNative.GetModuleHandleW(null);
        fixed (char* name = ClassName)
        {
            var cls = new ViewNative.WindowClass
            {
                Size = (uint)sizeof(ViewNative.WindowClass), Instance = module, Name = (nint)name,
                Proc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint>)&WindowProc,
                Cursor = ViewNative.LoadCursorW(0, 32512)
            };
            if (ViewNative.RegisterClassExW(cls) == 0 && Marshal.GetLastPInvokeError() != 1410)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        GetWindowRect(_owner, out var owner);
        var (work, dpi) = ViewNative.WorkArea(new ViewNative.Point(owner.Left + owner.Width / 2, owner.Top + owner.Height / 2));
        int width = Math.Min(work.Width, (int)(800 * dpi / 96));
        int height = Math.Min(work.Height, (int)(600 * dpi / 96));
        int left = Math.Clamp(owner.Left + (owner.Width - width) / 2, work.Left, work.Right - width);
        int top = Math.Clamp(owner.Top + (owner.Height - height) / 2, work.Top, work.Bottom - height);
        _window = ViewNative.CreateWindowExW(0, ClassName, "SonicRoute · GPL-3.0",
            0x02CF0000, left, top, width, height, _owner, 0, module, 0);
        if (_window == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        Windows.Add(_window, this);
        try
        {
            _detail = Child("EDIT", "", 0x50210844, 101); // read-only multiline, vertical scroll, word wrap
            SetWindowTextW(_detail, licenseText.ReplaceLineEndings("\r\n"));
            if (IsWindowEnabled(_owner)) { EnableWindow(_owner, false); _disabledOwner = true; }
            UpdateTheme();
            SetFont();
            Layout();
            Activate();
            SetFocus(_detail);
        }
        catch
        {
            Close();
            throw;
        }
    }

    internal void Activate()
    {
        ViewNative.ShowWindow(_window, IsIconic(_window) ? 9 : 5);
        ViewNative.SetForegroundWindow(_window);
    }

    private unsafe nint Child(string cls, string text, uint style, int id)
    {
        nint child = ViewNative.CreateWindowExW(0, cls, text, style, 0, 0, 1, 1, _window, id, ShellNative.GetModuleHandleW(null), 0);
        if (child == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (!SetWindowSubclass(child, &ChildProc, 1, (nuint)_window))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return child;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint ChildProc(nint hwnd, uint msg, nuint w, nint l, nuint id, nuint owner)
    {
        if (msg == 0x100 && Windows.TryGetValue((nint)owner, out var viewer))
        {
            if (w == 27) { viewer.Close(); return 0; }
            if (w == 65 && hwnd == viewer._detail && GetKeyState(17) < 0)
            {
                ViewNative.SendMessageW(hwnd, 0xB1, 0, -1);
                return 0;
            }
        }
        return DefSubclassProc(hwnd, msg, w, l);
    }

    private int Scale(int dip) => (int)Math.Round(dip * ViewNative.GetDpiForWindow(_window) / 96d);

    private void SetFont()
    {
        nint previous = _font;
        _font = CreateFontW(-Scale(13), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, UiMetrics.FontFamily);
        if (_detail != 0) ViewNative.SendMessageW(_detail, 0x30, (nuint)_font, 1);
        if (previous != 0) ViewNative.DeleteObject(previous);
    }

    internal void UpdateTheme()
    {
        if (!IsOpen) return;
        var theme = _actions.Theme;
        static int Rgb(UiColor c) => c.R | (c.G << 8) | (c.B << 16);
        _textColor = Rgb(theme.TextPrimary);
        _surfaceColor = Rgb(theme.SurfaceBg);
        _windowColor = Rgb(theme.WindowBg);
        if (_surfaceBrush != 0) ViewNative.DeleteObject(_surfaceBrush);
        if (_windowBrush != 0) ViewNative.DeleteObject(_windowBrush);
        _surfaceBrush = CreateSolidBrush(_surfaceColor);
        _windowBrush = CreateSolidBrush(_windowColor);
        int dark = theme.IsDark ? 1 : 0;
        ViewNative.DwmSetWindowAttribute(_window, 20, in dark, 4);
        RedrawWindow(_window, 0, 0, 0x85);
    }

    private void Layout()
    {
        if (_detail == 0 || ViewNative.GetClientRect(_window, out var client) == 0) return;
        int p = Scale(16), width = Math.Max(1, client.Width - 2 * p), height = Math.Max(1, client.Height - 2 * p);
        MoveWindow(_detail, p, p, width, height, true);
    }

    internal void Close() { if (_window != 0) ViewNative.DestroyWindow(_window); }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe nint WindowProc(nint hwnd, uint msg, nuint w, nint l)
    {
        if (!Windows.TryGetValue(hwnd, out var viewer)) return ViewNative.DefWindowProcW(hwnd, msg, w, l);
        switch (msg)
        {
            case 0x5: viewer.Layout(); break;
            case 0x24:
                var minMax = (ViewNative.Point*)l;
                minMax[3] = new ViewNative.Point(viewer.Scale(400), viewer.Scale(300));
                return 0;
            case 0x2E0:
                var rect = *(WinRect*)l;
                ViewNative.SetWindowPos(hwnd, 0, rect.Left, rect.Top, rect.Width, rect.Height, 0x14);
                viewer.SetFont();
                viewer.Layout();
                return 0;
            case 0x14:
                ViewNative.GetClientRect(hwnd, out var bounds);
                FillRect((nint)w, in bounds, viewer._windowBrush);
                return 1;
            case 0x138:
                SetTextColor((nint)w, viewer._textColor);
                SetBkColor((nint)w, viewer._surfaceColor);
                return viewer._surfaceBrush;
            case 0x82:
                Windows.Remove(hwnd);
                viewer._window = 0;
                if (viewer._disabledOwner) { EnableWindow(viewer._owner, true); ViewNative.SetForegroundWindow(viewer._owner); }
                foreach (nint handle in new[] { viewer._font, viewer._surfaceBrush, viewer._windowBrush })
                    if (handle != 0) ViewNative.DeleteObject(handle);
                break;
        }
        return ViewNative.DefWindowProcW(hwnd, msg, w, l);
    }

    [DllImport("comctl32", SetLastError = true)] private static extern unsafe bool SetWindowSubclass(nint hwnd, delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nuint, nuint, nint> proc, nuint id, nuint data);
    [DllImport("comctl32")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nuint w, nint l);
    [DllImport("user32")] private static extern short GetKeyState(int key);
    [DllImport("user32")] private static extern bool IsWindowEnabled(nint hwnd);
    [DllImport("user32")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] private static extern bool EnableWindow(nint hwnd, bool enable);
    [DllImport("user32")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32")] private static extern bool GetWindowRect(nint hwnd, out WinRect rect);
    [DllImport("user32")] private static extern bool MoveWindow(nint hwnd, int x, int y, int w, int h, bool redraw);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool SetWindowTextW(nint hwnd, string text);
    [DllImport("gdi32", CharSet = CharSet.Unicode)] private static extern nint CreateFontW(int h, int w, int escape, int orientation, int weight, uint italic, uint underline, uint strike, uint charset, uint outp, uint clip, uint quality, uint pitch, string name);
    [DllImport("gdi32")] private static extern nint CreateSolidBrush(int color);
    [DllImport("gdi32")] private static extern int SetTextColor(nint dc, int color);
    [DllImport("gdi32")] private static extern int SetBkColor(nint dc, int color);
    [DllImport("user32")] private static extern int FillRect(nint dc, in WinRect rect, nint brush);
    [DllImport("user32")] private static extern bool RedrawWindow(nint hwnd, nint rect, nint region, uint flags);
}
