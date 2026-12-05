using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Win = SonicRoute.Native.Product.ShellNative;

namespace SonicRoute.Native.Ui;

// One one-shot timer per STA. Post to an HWND so that native move/size loops
// dispatch frames too. The wait callback never touches window or animation state.
internal sealed unsafe class UiFrameClock(nint host) : IDisposable
{
    internal const uint FrameMessage = 0x8004;
    private readonly List<LayeredWindow> _windows = [];
    private nint _timer;
    private nint _wait;
    private long _armedDeadline;
    private bool _advancing;

    internal void Request(LayeredWindow window)
    {
        _windows.Add(window);
        UpdateDeadline();
    }

    internal void Cancel(LayeredWindow window)
    {
        if (_windows.Remove(window)) UpdateDeadline();
    }

    internal void Advance()
    {
        if (_advancing) return;
        _armedDeadline = 0;
        _advancing = true;
        long now = Stopwatch.GetTimestamp();
        try
        {
            while (DueWindow(now) is { } window) window.AdvanceFrame(Stopwatch.GetTimestamp());
        }
        finally
        {
            _advancing = false;
            UpdateDeadline();
        }
    }

    private LayeredWindow? DueWindow(long now)
    {
        foreach (var window in _windows)
            if (window.NextFrame <= now) return window;
        return null;
    }

    internal void UpdateDeadline()
    {
        if (_advancing) return;
        if (_windows.Count == 0)
        {
            if (_armedDeadline != 0)
            {
                SetThreadpoolWait(_wait, 0, 0);
                CancelWaitableTimer(_timer);
                _armedDeadline = 0;
            }
            return;
        }

        long deadline = long.MaxValue;
        foreach (var window in _windows) deadline = Math.Min(deadline, window.NextFrame);
        if (deadline == _armedDeadline) return;

        if (_timer == 0)
        {
            const uint access = 0x00100002; // SYNCHRONIZE | TIMER_MODIFY_STATE
            _timer = CreateWaitableTimerExW(0, null, 2 /* CREATE_WAITABLE_TIMER_HIGH_RESOLUTION */, access);
            if (_timer == 0) _timer = CreateWaitableTimerExW(0, null, 0, access);
            if (_timer == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        if (_wait == 0)
        {
            _wait = CreateThreadpoolWait(&Wake, host, 0);
            if (_wait == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        long remaining = deadline - Stopwatch.GetTimestamp();
        long due = -Math.Max(1, (long)(remaining * (10_000_000d / Stopwatch.Frequency)));
        if (!SetWaitableTimer(_timer, in due, 0, 0, 0, false))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        SetThreadpoolWait(_wait, _timer, 0);
        _armedDeadline = deadline;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void Wake(nint instance, nint host, nint wait, uint result) =>
        Win.PostMessageW(host, FrameMessage, 0, 0);

    public void Dispose()
    {
        if (_wait != 0)
        {
            SetThreadpoolWait(_wait, 0, 0);
            WaitForThreadpoolWaitCallbacks(_wait, true);
            CloseThreadpoolWait(_wait);
            _wait = 0;
        }
        if (_timer != 0)
        {
            CloseHandle(_timer);
            _timer = 0;
        }
        _windows.Clear();
        _armedDeadline = 0;
    }

    internal static long GetFrameInterval(nint monitor)
    {
        var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        var mode = new DisplayMode { Size = (ushort)sizeof(DisplayMode) };
        bool found = GetMonitorInfoW(monitor, &info) && EnumDisplaySettingsW(info.DeviceName, -1, &mode)
            && mode.Frequency > 1;
        if (!found)
            found = EnumDisplaySettingsW(null, -1, &mode) && mode.Frequency > 1;
        // Windows can report its default (0/1) for virtual or unavailable displays.
        uint hz = found ? mode.Frequency : 60;
        return Math.Max(1, (long)Math.Round(Stopwatch.Frequency / (double)hz));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public uint Size;
        public fixed int Rectangles[8];
        public uint Flags;
        public fixed char DeviceName[32];
    }

    [StructLayout(LayoutKind.Explicit, Size = 220)] // DEVMODEW
    private struct DisplayMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(184)] public uint Frequency;
    }

    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(nint monitor, MonitorInfo* info);
    [DllImport("user32.dll")] private static extern bool EnumDisplaySettingsW(char* device, int mode, DisplayMode* settings);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetWaitableTimer(nint timer, in long due, int period, nint completion, nint context, bool resume);
    [DllImport("kernel32.dll")] private static extern bool CancelWaitableTimer(nint timer);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint CreateThreadpoolWait(
        delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void> callback, nint context, nint environment);
    [DllImport("kernel32.dll")] private static extern void SetThreadpoolWait(nint wait, nint handle, nint timeout);
    [DllImport("kernel32.dll")] private static extern void WaitForThreadpoolWaitCallbacks(nint wait, bool cancelPending);
    [DllImport("kernel32.dll")] private static extern void CloseThreadpoolWait(nint wait);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}

internal struct UiTransition
{
    private long _start, _duration;
    private float _from, _to;
    private bool _accelerate;
    private bool _soft;

    internal float Value { get; private set; }
    internal bool Running => _duration != 0;

    internal void Set(float value)
    {
        Value = value;
        _duration = 0;
    }

    internal void Retarget(float value, long now, int milliseconds, bool accelerate = false)
    {
        if (milliseconds == 0 || Value == value)
        {
            Set(value);
            return;
        }
        _from = Value;
        _to = value;
        _start = now;
        _duration = milliseconds * Stopwatch.Frequency / 1000;
        _accelerate = accelerate;
        _soft = false;
    }

    internal void RetargetSoft(float value, long now, int milliseconds)
    {
        if (milliseconds > 0 && Running && _to == value) return;
        Retarget(value, now, milliseconds);
        _soft = true;
    }

    internal bool Advance(long now)
    {
        if (!Running) return false;
        if (now - _start >= _duration)
        {
            Set(_to);
            return true;
        }
        float t = Math.Clamp((now - _start) / (float)_duration, 0f, 1f);
        float rest = 1f - t;
        float eased = _soft ? 1f - rest * rest * rest * rest : _accelerate ? t * t : 1f - rest * rest * rest;
        float previous = Value;
        Value = _from + (_to - _from) * eased;
        return !_soft || Value != previous;
    }
}
