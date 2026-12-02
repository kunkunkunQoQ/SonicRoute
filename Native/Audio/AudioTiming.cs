using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SonicRoute.Native.Audio;

internal readonly partial struct AudioThreadPriority : IDisposable
{
    private readonly nint _handle;
    private AudioThreadPriority(nint handle) => _handle = handle;

    internal static AudioThreadPriority Enter() => new(AvSetMmThreadCharacteristics("Audio", out _));
    public void Dispose() { if (_handle != 0) AvRevertMmThreadCharacteristics(_handle); }

    [LibraryImport("avrt.dll", EntryPoint = "AvSetMmThreadCharacteristicsW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint AvSetMmThreadCharacteristics(string name, out uint taskIndex);
    [LibraryImport("avrt.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AvRevertMmThreadCharacteristics(nint handle);
}

internal sealed unsafe class AudioClockReader : IDisposable
{
    private static readonly Guid AudioClock = new("CD63314F-3FBA-4A1B-812C-EF96358728E7");
    private readonly Com _service;
    private readonly ulong _frequency;
    private long _nextRead;
    private AudioClockEstimate _estimate;

    private AudioClockReader(Com service, ulong frequency) => (_service, _frequency) = (service, frequency);

    internal static AudioClockReader? TryOpen(Com client)
    {
        Com? clock = null;
        try
        {
            clock = client.Service(14, AudioClock);
            ulong frequency = 0;
            if (((delegate* unmanaged[Stdcall]<nint,ulong*,int>)clock.Slot(3))(clock.Handle, &frequency) < 0 || frequency == 0)
                return null;
            var reader = new AudioClockReader(clock, frequency);
            clock = null;
            return reader;
        }
        catch (COMException) { return null; }
        finally { clock?.Dispose(); }
    }

    internal double RateAt(long now)
    {
        ulong reference = AudioClockEstimate.ToQpc(now);
        if (now >= _nextRead)
        {
            _nextRead = now + Stopwatch.Frequency / 4;
            ulong position = 0, qpc = 0;
            if (((delegate* unmanaged[Stdcall]<nint,ulong*,ulong*,int>)_service.Slot(4))(_service.Handle, &position, &qpc) == 0 &&
                AudioClockEstimate.IsPlausible(qpc, reference))
                _estimate.Observe(position, qpc, _frequency);
        }
        return _estimate.RateAt(reference);
    }

    internal void Reset()
    {
        _nextRead = 0;
        _estimate = default;
    }

    public void Dispose() => _service.Dispose();
}

internal struct AudioClockEstimate
{
    private ulong _position, _qpc, _lastValidRate;
    private double _rate;

    internal static ulong ToQpc(long timestamp) =>
        (ulong)(timestamp * (TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency));

    internal static bool IsPlausible(ulong qpc, ulong now) =>
        qpc != 0 && (qpc > now ? qpc - now : now - qpc) < 5 * TimeSpan.TicksPerSecond;

    // Give intermittent driver timestamps two estimation windows to recover.
    // A stopped or unreliable clock leaves queue feedback in control.
    internal readonly double RateAt(ulong now) =>
        _lastValidRate != 0 && (now <= _lastValidRate || now - _lastValidRate <= 5 * TimeSpan.TicksPerSecond)
            ? _rate : 1d;

    // Both WASAPI capture timestamps and IAudioClock return QPC in 100 ns units.
    internal void Observe(ulong position, ulong qpc, ulong frequency)
    {
        if (qpc == 0 || frequency == 0) return;
        if (_qpc == 0 || qpc < _qpc || position < _position || qpc - _qpc > 10 * TimeSpan.TicksPerSecond)
        {
            (_position, _qpc, _lastValidRate, _rate) = (position, qpc, 0, 0);
            return;
        }
        ulong elapsed = qpc - _qpc;
        if (elapsed < 2 * TimeSpan.TicksPerSecond) return;
        double rate = ((position - _position) / (double)frequency) * TimeSpan.TicksPerSecond / elapsed;
        if (rate is > 0.998 and < 1.002)
        {
            double previous = RateAt(qpc);
            _rate = previous + 0.20 * (rate - previous);
            _lastValidRate = qpc;
        }
        (_position, _qpc) = (position, qpc);
    }
}

internal struct AudioDrift
{
    private long _window;
    private double _lowWater, _error, _integral, _correction;
    internal readonly double Ratio => 1d + _correction;

    // Use the trough over a window so packet bursts do not modulate pitch. The
    // clocks seed the correction, and queue feedback also works without either clock.
    internal double Observe(long now, double waterSeconds, double targetSeconds, double clockRatio)
    {
        if (_window == 0)
        {
            _window = now;
            _lowWater = waterSeconds;
        }
        _lowWater = Math.Min(_lowWater, waterSeconds);
        if (now - _window >= Stopwatch.Frequency / 2)
        {
            double elapsed = (now - _window) / (double)Stopwatch.Frequency;
            double error = Math.Clamp(_lowWater - targetSeconds, -0.018, 0.018);
            _error += (_error == 0 ? 1d : 0.30) * (error - _error);
            _integral = Math.Clamp(_integral + _error * 0.015 * Math.Min(elapsed, 1), -0.002, 0.002);
            double clock = Math.Clamp(clockRatio - 1, -0.00075, 0.00075);
            double desired = Math.Clamp(clock + 0.18 * _error + _integral, -0.004, 0.004);
            _correction += Math.Clamp(desired - _correction, -0.00035, 0.00035);
            _window = now;
            _lowWater = waterSeconds;
        }
        return 1d + _correction;
    }
}

internal static class WasapiRecovery
{
    internal static event Action? Resuming;
    internal static void NotifyResume() => Resuming?.Invoke();

    internal static bool CanReopen(COMException error) => (uint)error.HResult is
        0x88890004 or // device invalidated
        0x88890010 or // audio service not running
        0x88890026;   // resources invalidated (including suspend)
}
