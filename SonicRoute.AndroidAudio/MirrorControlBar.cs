using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace SonicRoute.AndroidAudio;

public sealed record MirrorControlLabels(
    string ControllingNative = "Controlling · Native",
    string ControllingA11y = "Controlling · Accessibility",
    string ViewOnly = "View only",
    string PausedLocal = "Control paused",
    string PausedLocked = "Phone locked · Control paused",
    string EnableControl = "Enable control on phone",
    string PromptSent = "Sent prompt — enable on phone",
    string ResumeControl = "Resume",
    string PauseControl = "Pause",
    string Back = "Back",
    string Home = "Home",
    string Recents = "Recents",
    string Notifications = "Notifications",
    string VolumeDown = "Vol-",
    string VolumeUp = "Vol+",
    string LockScreen = "Lock",
    string WakeScreen = "Wake",
    string Topmost = "Pin",
    string Fullscreen = "Full",
    string A11yKeyNotice = "Accessibility mode supports touch, navigation & text; enable Shizuku for full keyboard",
    string DegradedMiuiNotice = "Switched to Accessibility (enable MIUI USB debugging Security settings for native input)",
    string StoppedOnPhoneNotice = "Control stopped on phone",
    string RawKeyMode = "Raw",
    string MouseMode = "Mouse",
    string SendText = "Send PC clipboard to phone", string GetText = "Copy phone text to PC",
    string ClipboardHelp = "Allow clipboard access on the phone", string Copied = "Text copied",
    string Timing = "Encode / Queue / Write / RTT / Decode / Present", string Lag = "Video backlog / A-V"
)
{
    internal Func<SrapSession, uint, bool, CancellationToken, Task<bool>>? ExchangeText { get; init; }
}

internal enum MirrorBarAction
{
    Back,
    Home,
    Recents,
    Notifications,
    VolumeDown,
    VolumeUp,
    Lock,
    Wake,
    TogglePause,
    PromptEnable,
    ToggleTopmost,
    ToggleFullscreen,
    ToggleRawKeys,
    ToggleMouseMode,
    More, SendText, GetText
}

internal readonly record struct MirrorBarState(
    bool InputActive,
    bool InputPausedLocally,
    bool InputPausedByPhone,
    bool CanPromptEnable,
    string StatusText,
    string? NoticeText,
    bool Topmost,
    bool Fullscreen,
    bool SupportsWake,
    bool IsNativeEngine,
    bool RawKeyMode = false,
    bool MouseHoverMode = false,
    bool SupportsMouseHover = false,
    bool CanTransfer = false,
    string? Timing = null, string? Lag = null
);

/// <summary>
/// Lightweight Win32 GDI child control bar docked beneath the mirror video surface.
/// Event-driven painting only (WM_PAINT / hover / state update) — zero timers and zero idle CPU.
/// </summary>
internal sealed class MirrorControlBar
{
    private const string BarClassName = "SonicRoute_MirrorControlBar_Class";
    private const int WmPaint = 0x000F;
    private const int WmEraseBkgnd = 0x0014;
    private const int WmMouseMove = 0x0200;
    private const int WmMouseLeave = 0x02A3;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmNcDestroy = 0x0082;
    private const uint WsChild = 0x4000_0000;
    private const uint WsVisible = 0x1000_0000;
    private const uint WsClipSiblings = 0x0400_0000;
    private const uint TmeLeave = 0x0000_0002;
    private const int TransparentBk = 1;
    private const uint DtCenter = 0x01;
    private const uint DtVCenter = 0x04;
    private const uint DtSingleLine = 0x20;
    private const uint DtLeft = 0x00;
    private const uint DtEndEllipsis = 0x8000;

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);
    private static readonly WndProcDelegate SharedProc = StaticWndProc;
    private static readonly object ClassLock = new();
    private static bool _classRegistered;
    private static readonly ConcurrentDictionary<nint, MirrorControlBar> Instances = new();

    private readonly MirrorControlLabels _labels;
    private readonly Action<MirrorBarAction> _onAction;
    private readonly record struct ButtonHit(MirrorBarAction Action, int Left, int Top, int Right, int Bottom, string Text, bool Accent);
    private readonly List<ButtonHit> _buttons = new();

    private nint _hwnd;
    private int _width;
    private int _height;
    private int _hoverIdx = -1;
    private int _pressedIdx = -1;
    private bool _trackingLeave;
    private MirrorBarState _state;

    internal MirrorControlBar(MirrorControlLabels labels, Action<MirrorBarAction> onAction)
    {
        _labels = labels;
        _onAction = onAction;
        _state = new MirrorBarState(false, false, false, false, labels.ViewOnly, null, false, false, false, false);
    }

    internal nint Handle => Volatile.Read(ref _hwnd);

    internal nint Create(nint parentHwnd, nint hInstance, int x, int y, int width, int height)
    {
        EnsureClassRegistered(hInstance);
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);
        nint hwnd = CreateWindowEx(0, BarClassName, string.Empty, WsChild | WsVisible | WsClipSiblings,
            x, y, _width, _height, parentHwnd, 0, hInstance, 0);
        if (hwnd != 0)
        {
            Instances[hwnd] = this;
            Volatile.Write(ref _hwnd, hwnd);
            RebuildLayout();
            InvalidateRect(hwnd, 0, false);
        }
        return hwnd;
    }

    internal void Resize(int x, int y, int width, int height, bool visible)
    {
        nint hwnd = Handle;
        if (hwnd == 0) return;
        _width = Math.Max(1, width);
        _height = Math.Max(1, height);
        ShowWindow(hwnd, visible ? 5 : 0);
        if (visible)
        {
            MoveWindow(hwnd, x, y, _width, _height, true);
            RebuildLayout();
            InvalidateRect(hwnd, 0, false);
        }
    }

    internal void UpdateState(MirrorBarState state)
    {
        _state = state;
        nint hwnd = Handle;
        if (hwnd == 0) return;
        RebuildLayout();
        InvalidateRect(hwnd, 0, false);
    }

    private void RebuildLayout()
    {
        var pressed = _pressedIdx >= 0 && _pressedIdx < _buttons.Count ? _buttons[_pressedIdx].Action : (MirrorBarAction?)null;
        _buttons.Clear();
        int pad = 6;
        int gap = 4;
        int top = 4;
        int bottom = Math.Max(top + 16, _height - 4);
        int right = _width - pad;

        void AddRight(MirrorBarAction action, string text, int minW, bool accent = false)
        {
            int w = Math.Max(minW, text.Length * 9 + 14);
            int left = right - w;
            if (left < 72) return;
            _buttons.Add(new ButtonHit(action, left, top, right, bottom, text, accent));
            right = left - gap;
        }

        // Right-most window controls
        if (_state.CanTransfer || _state.Timing != null || _state.InputActive && !_state.InputPausedByPhone)
            AddRight(MirrorBarAction.More, "⋯", 30);
        AddRight(MirrorBarAction.ToggleFullscreen, _state.Fullscreen ? "⛶" : "⛶", 28);
        AddRight(MirrorBarAction.ToggleTopmost, "📌", 28, accent: _state.Topmost);

        if (_state.InputActive && !_state.InputPausedByPhone)
        {
            AddRight(MirrorBarAction.TogglePause, _labels.PauseControl, 44);
            if (_state.IsNativeEngine)
            {
                AddRight(MirrorBarAction.ToggleRawKeys, _labels.RawKeyMode, 38, accent: _state.RawKeyMode);
                if (_state.SupportsMouseHover)
                    AddRight(MirrorBarAction.ToggleMouseMode, _labels.MouseMode, 42, accent: _state.MouseHoverMode);
            }
            AddRight(MirrorBarAction.Lock, "🔒", 28);
            AddRight(MirrorBarAction.VolumeUp, "+", 24);
            AddRight(MirrorBarAction.VolumeDown, "-", 24);
            AddRight(MirrorBarAction.Notifications, "▾", 26);
            AddRight(MirrorBarAction.Recents, "▢", 26);
            AddRight(MirrorBarAction.Home, "●", 26);
            AddRight(MirrorBarAction.Back, "◀", 26);
        }
        else if (_state.InputPausedLocally)
        {
            AddRight(MirrorBarAction.TogglePause, _labels.ResumeControl, 50, accent: true);
        }
        else if (_state.InputPausedByPhone && _state.SupportsWake)
        {
            AddRight(MirrorBarAction.Wake, _labels.WakeScreen, 44, accent: true);
        }
        else if (_state.CanPromptEnable)
        {
            AddRight(MirrorBarAction.PromptEnable, _labels.EnableControl, 88, accent: true);
        }

        if (_hoverIdx >= _buttons.Count) _hoverIdx = -1;
        if (_pressedIdx >= _buttons.Count || _pressedIdx >= 0 && _buttons[_pressedIdx].Action != pressed) _pressedIdx = -1;
    }

    private static void EnsureClassRegistered(nint hInstance)
    {
        lock (ClassLock)
        {
            if (_classRegistered) return;
            var wc = new WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                style = 0x0003, // CS_HREDRAW | CS_VREDRAW
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(SharedProc),
                hInstance = hInstance,
                hCursor = LoadCursor(0, 32512), // IDC_ARROW
                lpszClassName = BarClassName
            };
            if (RegisterClassEx(ref wc) != 0) _classRegistered = true;
        }
    }

    private static nint StaticWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (Instances.TryGetValue(hwnd, out var bar))
            return bar.WndProc(hwnd, msg, wParam, lParam);
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case WmEraseBkgnd:
                return 1;
            case WmPaint:
                Paint(hwnd);
                return 0;
            case WmMouseMove:
            {
                if (!_trackingLeave)
                {
                    var tme = new TrackMouseEvent { cbSize = (uint)Marshal.SizeOf<TrackMouseEvent>(), dwFlags = TmeLeave, hwndTrack = hwnd };
                    if (TrackMouseEventApi(ref tme)) _trackingLeave = true;
                }
                int px = unchecked((short)(lParam.ToInt64() & 0xFFFF));
                int py = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF));
                int idx = HitTest(px, py);
                if (idx != _hoverIdx)
                {
                    _hoverIdx = idx;
                    InvalidateRect(hwnd, 0, false);
                }
                return 0;
            }
            case WmMouseLeave:
                _trackingLeave = false;
                if (_hoverIdx != -1 || _pressedIdx != -1)
                {
                    _hoverIdx = -1;
                    _pressedIdx = -1;
                    InvalidateRect(hwnd, 0, false);
                }
                return 0;
            case WmLButtonDown:
            {
                int px = unchecked((short)(lParam.ToInt64() & 0xFFFF));
                int py = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF));
                _pressedIdx = HitTest(px, py);
                if (_pressedIdx >= 0) InvalidateRect(hwnd, 0, false);
                return 0;
            }
            case WmLButtonUp:
            {
                int px = unchecked((short)(lParam.ToInt64() & 0xFFFF));
                int py = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF));
                int idx = HitTest(px, py);
                int prev = _pressedIdx;
                _pressedIdx = -1;
                InvalidateRect(hwnd, 0, false);
                if (idx >= 0 && idx == prev && idx < _buttons.Count)
                {
                    var action = _buttons[idx].Action;
                    if (action == MirrorBarAction.More) ShowMenu(hwnd);
                    else _onAction(action);
                }
                return 0;
            }
            case WmNcDestroy:
                Instances.TryRemove(hwnd, out _);
                Volatile.Write(ref _hwnd, 0);
                return DefWindowProc(hwnd, msg, wParam, lParam);
            default:
                return DefWindowProc(hwnd, msg, wParam, lParam);
        }
    }

    private int HitTest(int x, int y)
    {
        for (int i = 0; i < _buttons.Count; i++)
        {
            var b = _buttons[i];
            if (x >= b.Left && x <= b.Right && y >= b.Top && y <= b.Bottom) return i;
        }
        return -1;
    }

    private void Paint(nint hwnd)
    {
        nint hdc = BeginPaint(hwnd, out var ps);
        if (hdc == 0) return;
        try
        {
            var bgRect = new Rect { Left = 0, Top = 0, Right = _width, Bottom = _height };
            nint bgBrush = CreateSolidBrush(Rgb(22, 24, 29));
            nint borderBrush = CreateSolidBrush(Rgb(46, 50, 60));
            nint btnBg = CreateSolidBrush(Rgb(36, 40, 48));
            nint btnHover = CreateSolidBrush(Rgb(54, 60, 72));
            nint accentBrush = CreateSolidBrush(Rgb(16, 148, 136));
            nint accentHover = CreateSolidBrush(Rgb(22, 174, 160));
            nint dotBrush = CreateSolidBrush(
                _state.InputActive && !_state.InputPausedByPhone
                    ? (_state.IsNativeEngine ? Rgb(34, 197, 94) : Rgb(45, 212, 191))
                    : (_state.InputPausedByPhone || _state.InputPausedLocally ? Rgb(245, 158, 11) : Rgb(148, 163, 184)));
            nint font = CreateFont(-12, 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
            nint oldFont = font != 0 ? SelectObject(hdc, font) : 0;
            try
            {
                FillRect(hdc, ref bgRect, bgBrush);
                var topLine = new Rect { Left = 0, Top = 0, Right = _width, Bottom = 1 };
                FillRect(hdc, ref topLine, borderBrush);
                SetBkMode(hdc, TransparentBk);

                // Left status dot + text
                int dotY = (_height - 8) / 2;
                var dotRect = new Rect { Left = 10, Top = dotY, Right = 18, Bottom = dotY + 8 };
                nint prevPen = SelectObject(hdc, GetStockObject(8 /* NULL_PEN */));
                nint prevBrush = SelectObject(hdc, dotBrush);
                Ellipse(hdc, dotRect.Left, dotRect.Top, dotRect.Right, dotRect.Bottom);
                SelectObject(hdc, prevBrush);
                SelectObject(hdc, prevPen);

                int statusRight = _buttons.Count > 0 ? _buttons[^1].Left - 8 : _width - 10;
                if (statusRight > 26)
                {
                    string statusLine = !string.IsNullOrWhiteSpace(_state.NoticeText) ? _state.NoticeText! : _state.StatusText;
                    SetTextColor(hdc, !string.IsNullOrWhiteSpace(_state.NoticeText) ? Rgb(251, 191, 36) : Rgb(226, 232, 240));
                    var textRc = new Rect { Left = 24, Top = 1, Right = statusRight, Bottom = _height };
                    DrawText(hdc, statusLine, statusLine.Length, ref textRc, DtLeft | DtVCenter | DtSingleLine | DtEndEllipsis);
                }

                // Right action buttons
                for (int i = 0; i < _buttons.Count; i++)
                {
                    var b = _buttons[i];
                    bool hover = i == _hoverIdx || i == _pressedIdx;
                    nint fill = b.Accent ? (hover ? accentHover : accentBrush) : (hover ? btnHover : btnBg);
                    nint pen = SelectObject(hdc, GetStockObject(8 /* NULL_PEN */));
                    nint br = SelectObject(hdc, fill);
                    RoundRect(hdc, b.Left, b.Top, b.Right, b.Bottom, 8, 8);
                    SelectObject(hdc, br);
                    SelectObject(hdc, pen);
                    SetTextColor(hdc, b.Accent ? Rgb(255, 255, 255) : Rgb(232, 236, 244));
                    var rc = new Rect { Left = b.Left + 2, Top = b.Top, Right = b.Right - 2, Bottom = b.Bottom };
                    DrawText(hdc, b.Text, b.Text.Length, ref rc, DtCenter | DtVCenter | DtSingleLine | DtEndEllipsis);
                }
            }
            finally
            {
                if (oldFont != 0) SelectObject(hdc, oldFont);
                if (font != 0) DeleteObject(font);
                DeleteObject(bgBrush);
                DeleteObject(borderBrush);
                DeleteObject(btnBg);
                DeleteObject(btnHover);
                DeleteObject(accentBrush);
                DeleteObject(accentHover);
                DeleteObject(dotBrush);
            }
        }
        finally
        {
            EndPaint(hwnd, ref ps);
        }
    }

    private static uint Rgb(byte r, byte g, byte b) => (uint)(r | (g << 8) | (b << 16));

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public nint hdc;
        public int fErase;
        public Rect rcPaint;
        public int fRestore;
        public int fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEvent
    {
        public uint cbSize;
        public uint dwFlags;
        public nint hwndTrack;
        public uint dwHoverTime;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WndClassEx lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProc(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern nint LoadCursor(nint hInstance, int cursorId);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveWindow(nint hwnd, int x, int y, int w, int h, [MarshalAs(UnmanagedType.Bool)] bool repaint);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(nint hwnd, nint rect, [MarshalAs(UnmanagedType.Bool)] bool erase);
    [DllImport("user32.dll")]
    private static extern nint BeginPaint(nint hwnd, out PaintStruct ps);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndPaint(nint hwnd, ref PaintStruct ps);
    [DllImport("user32.dll")]
    private static extern int FillRect(nint hdc, ref Rect rc, nint brush);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawText(nint hdc, string text, int count, ref Rect rc, uint format);
    private void ShowMenu(nint hwnd)
    {
        if (!GetCursorPos(out var point)) return;
        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            void Item(MirrorBarAction action, string label) =>
                AppendMenuW(menu, 0, (nuint)action + 1, label.Replace("&", "&&"));
            void Separate() => AppendMenuW(menu, 0x800, 0, null);
            var state = _state;
            if (state.CanTransfer)
            {
                Item(MirrorBarAction.SendText, _labels.SendText);
                Item(MirrorBarAction.GetText, _labels.GetText);
                if (state.NoticeText == _labels.ClipboardHelp || state.NoticeText == _labels.Copied)
                    AppendMenuW(menu, 3, 0, state.NoticeText);
            }
            if (state.InputActive && !state.InputPausedByPhone && !state.InputPausedLocally)
            {
                if (state.CanTransfer) Separate();
                Item(MirrorBarAction.Back, _labels.Back);
                Item(MirrorBarAction.Home, _labels.Home);
                Item(MirrorBarAction.Recents, _labels.Recents);
                Item(MirrorBarAction.Notifications, _labels.Notifications);
                Item(MirrorBarAction.VolumeDown, _labels.VolumeDown);
                Item(MirrorBarAction.VolumeUp, _labels.VolumeUp);
                Item(MirrorBarAction.Lock, _labels.LockScreen);
            }
            if (state.Timing != null)
            {
                Separate();
                AppendMenuW(menu, 3, 0, _labels.Timing);
                AppendMenuW(menu, 3, 0, state.Timing);
                AppendMenuW(menu, 3, 0, _labels.Lag + "   " + state.Lag);
            }
            int id = TrackPopupMenu(menu, 0x102, point.X, point.Y, 0, hwnd, 0);
            if (id > 0 && Handle == hwnd) _onAction((MirrorBarAction)(id - 1));
        }
        finally { DestroyMenu(menu); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct MenuPoint { internal int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out MenuPoint point);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? label);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);

    [DllImport("user32.dll", EntryPoint = "TrackMouseEvent")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEventApi(ref TrackMouseEvent lpEventTrack);
    [DllImport("gdi32.dll")]
    private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(nint hdc, int mode);
    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(nint hdc, uint color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateFont(int h, int w, int esc, int ori, int weight, uint italic, uint under, uint strike,
        uint charset, uint outPrec, uint clipPrec, uint quality, uint pitchAndFam, string faceName);
    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")]
    private static extern nint GetStockObject(int fnObject);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Ellipse(nint hdc, int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RoundRect(nint hdc, int left, int top, int right, int bottom, int w, int h);
}
