using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SonicRoute.Native.Ui;

// The existing UI message pump waits on one timer while any window needs a frame.
internal sealed unsafe class UiFrameClock
{
    [ThreadStatic] private static UiFrameClock? _current;
    internal static UiFrameClock? Current => _current;
    private readonly List<LayeredWindow> _windows = new(3);
    private nint _timer;
    private long _armedDeadline;

    internal bool HasFrames => _windows.Count != 0;

    internal static void Request(LayeredWindow window)
    {
        var clock = _current ??= new UiFrameClock();
        clock._windows.Add(window);
    }

    internal static void Cancel(LayeredWindow window)
    {
        if (_current is not { } clock || !clock._windows.Remove(window) || clock.HasFrames) return;
        if (clock._timer != 0) CancelWaitableTimer(clock._timer);
        clock._armedDeadline = 0;
    }

    internal void Advance()
    {
        long now = Stopwatch.GetTimestamp();
        while (DueWindow(now) is { } window) window.AdvanceFrame(now);
    }

    private LayeredWindow? DueWindow(long now)
    {
        foreach (var window in _windows)
            if (window.NextFrame <= now) return window;
        return null;
    }

    internal void WaitForInput()
    {
        long deadline = long.MaxValue;
        foreach (var window in _windows) deadline = Math.Min(deadline, window.NextFrame);
        long remaining = deadline - Stopwatch.GetTimestamp();
        if (remaining <= 0) return;

        if (_timer == 0)
        {
            const uint access = 0x00100002; // SYNCHRONIZE | TIMER_MODIFY_STATE
            _timer = CreateWaitableTimerExW(0, null, 2 /* CREATE_WAITABLE_TIMER_HIGH_RESOLUTION */, access);
            if (_timer == 0) _timer = CreateWaitableTimerExW(0, null, 0, access);
        }

        nint timer = _timer;
        if (timer != 0 && deadline != _armedDeadline)
        {
            long due = -Math.Max(1, (long)(remaining * (10_000_000d / Stopwatch.Frequency)));
            if (SetWaitableTimer(timer, in due, 0, 0, 0, false)) _armedDeadline = deadline;
            else timer = 0;
        }

        const uint input = 0x04FF; // QS_ALLINPUT
        const uint available = 4; // MWMO_INPUTAVAILABLE
        if (timer != 0)
        {
            uint wake = MsgWaitForMultipleObjectsEx(1, &timer, uint.MaxValue, input, available);
            if (wake == 0) _armedDeadline = 0;
            if (wake != uint.MaxValue) return;
        }
        // Keep the message pump responsive if a waitable timer is unavailable.
        uint timeout = (uint)Math.Ceiling(remaining * (1000d / Stopwatch.Frequency));
        MsgWaitForMultipleObjectsEx(0, null, timeout, input, available);
    }

    internal static void ReleaseTimer()
    {
        if (_current is not { } clock || clock._timer == 0) return;
        CloseHandle(clock._timer);
        clock._timer = 0;
        clock._armedDeadline = 0;
    }

    internal static long GetFrameInterval(nint monitor)
    {
        var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        var mode = new DisplayMode { Size = (ushort)sizeof(DisplayMode) };
        uint hz = GetMonitorInfoW(monitor, &info) && EnumDisplaySettingsW(info.DeviceName, -1, &mode)
            && mode.Frequency > 1 ? mode.Frequency : 60;
        return Stopwatch.Frequency / Math.Clamp(hz, 24u, 480u);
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
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjectsEx(uint count, nint* handles, uint timeout, uint mask, uint flags);
    [DllImport("kernel32.dll")] private static extern nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);
    [DllImport("kernel32.dll")] private static extern bool SetWaitableTimer(nint timer, in long due, int period, nint completion, nint context, bool resume);
    [DllImport("kernel32.dll")] private static extern bool CancelWaitableTimer(nint timer);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}

internal struct UiTransition
{
    private long _start, _duration;
    private float _from, _to;
    private bool _accelerate;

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
        float eased = _accelerate ? t * t : 1f - rest * rest * rest;
        Value = _from + (_to - _from) * eased;
        return true;
    }
}
