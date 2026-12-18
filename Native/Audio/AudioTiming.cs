using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SonicRoute.Native.Audio;

internal readonly partial struct AudioThreadPriority : IDisposable
{
    private readonly nint _handle;
    private AudioThreadPriority(nint handle) => _handle = handle;

    internal static AudioThreadPriority Enter(bool proAudio = false)
    {
        nint handle = proAudio ? AvSetMmThreadCharacteristics("Pro Audio", out _) : 0;
        if (handle == 0) handle = AvSetMmThreadCharacteristics("Audio", out _);
        if (handle != 0 && proAudio) AvSetMmThreadPriority(handle, 1); // AVRT_PRIORITY_HIGH
        return new(handle);
    }
    public void Dispose() { if (_handle != 0) AvRevertMmThreadCharacteristics(_handle); }

    [LibraryImport("avrt.dll", EntryPoint = "AvSetMmThreadCharacteristicsW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint AvSetMmThreadCharacteristics(string name, out uint taskIndex);
    [LibraryImport("avrt.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AvSetMmThreadPriority(nint handle, int priority);
    [LibraryImport("avrt.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AvRevertMmThreadCharacteristics(nint handle);
}

internal sealed unsafe class AudioClockReader : IDisposable
{
    private static readonly Guid AudioClock = new("CD63314F-3FBA-4A1B-812C-EF96358728E7");
    private readonly Com _service;
    private readonly ulong _frequency;
    private long _nextRead, _startedAt;
    private int _startupReads;
    private ulong _previousPosition;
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
        catch (COMException ex) { AudioDiagnosticHook.Record("Audio.Clock.TryOpen", ex); return null; }
        finally { clock?.Dispose(); }
    }

    internal double RateAt(long now) => RateAt(now, out _, out _);

    internal double RateAt(long now, out double playedSeconds) => RateAt(now, out playedSeconds, out _);

    internal double RateAt(long now, out double playedSeconds, out ulong positionQpc)
    {
        playedSeconds = double.NaN;
        positionQpc = 0;
        ulong reference = AudioClockEstimate.ToQpc(now);
        if (_startedAt == 0) _startedAt = now;
        // Skip the first 40 ms after start/reset: some virtual drivers (e.g. Steam Streaming
        // Speakers) return a stale/unsettled initial position during the first period.
        if (now - _startedAt < Stopwatch.Frequency / 25)
            return _estimate.RateAt(reference);
        if (now >= _nextRead)
        {
            // Sample faster during the first second so multi-sink sync locks promptly,
            // then back off to 4 Hz in steady state.
            long interval = _startupReads < 16 ? Stopwatch.Frequency / 32 : Stopwatch.Frequency / 4;
            _nextRead = now + interval;
            ulong position = 0, qpc = 0;
            if (((delegate* unmanaged[Stdcall]<nint,ulong*,ulong*,int>)_service.Slot(4))(_service.Handle, &position, &qpc) == 0 &&
                AudioClockEstimate.IsPlausible(qpc, reference))
            {
                // Keep the zero-position startup path. Ignore a backwards nonzero pair,
                // but rebase on the raw reading so one bad high value cannot lock us out.
                ulong previous = _previousPosition;
                _previousPosition = position;
                if (position != 0 && position < previous) return _estimate.RateAt(reference);
                _estimate.Observe(position, qpc, _frequency);
                if (position != 0)
                {
                    playedSeconds = position / (double)_frequency;
                    positionQpc = qpc;
                    if (_startupReads < 16) ++_startupReads;
                }
            }
        }
        return _estimate.RateAt(reference);
    }

    internal void Reset()
    {
        _nextRead = 0;
        _startedAt = 0;
        _startupReads = 0;
        _previousPosition = 0;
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
    // fastConverge allows slightly brisker bounded convergence (up to +/-0.55%) during
    // initial startup lock when joining active audio mid-stream without silent lead-in.
    internal double Observe(long now, double waterSeconds, double targetSeconds, double clockRatio,
        bool integrate = true, bool fastConverge = false)
    {
        if (_window == 0)
        {
            _window = now;
            _lowWater = waterSeconds;
        }
        _lowWater = Math.Min(_lowWater, waterSeconds);
        long span = fastConverge ? Stopwatch.Frequency / 4 : Stopwatch.Frequency / 2;
        if (now - _window >= span)
        {
            double elapsed = (now - _window) / (double)Stopwatch.Frequency;
            double error = Math.Clamp(_lowWater - targetSeconds, -0.025, 0.025);
            // A moving sync target or a queue clamped at zero cannot provide
            // a steady signed error. Don't integrate that into a pitch change.
            if (!integrate)
            {
                _error = error;
                _integral = 0;
            }
            else
            {
                _error += (_error == 0 ? 1d : 0.30) * (error - _error);
                _integral = Math.Clamp(_integral + _error * 0.015 * Math.Min(elapsed, 1), -0.002, 0.002);
            }
            double clock = Math.Clamp(clockRatio - 1, -0.00075, 0.00075);
            double gain = fastConverge && Math.Abs(_error) > 0.004 ? 0.32 : 0.18;
            double maxRate = fastConverge && Math.Abs(_error) > 0.004 ? 0.0055 : 0.0035;
            double maxStep = fastConverge ? 0.0009 : 0.00035;
            double desired = Math.Clamp(clock + gain * _error + _integral, -maxRate, maxRate);
            _correction += Math.Clamp(desired - _correction, -maxStep, maxStep);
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

    // A previously running endpoint may temporarily disappear during a device or
    // service restart. Process activation has a different lifetime and keeps its own rules.
    internal static bool CanReopenEndpoint(COMException error) => CanReopen(error) || (uint)error.HResult is
        0x80070490 or // E_NOTFOUND from GetDevice / GetDefaultAudioEndpoint
        0x80010108 or // RPC_E_DISCONNECTED
        0x800706BA or // RPC_S_SERVER_UNAVAILABLE
        0x8889000A or // device in exclusive use
        0x8889000F;   // endpoint creation failed

    internal static bool CanReopen(COMException error) => (uint)error.HResult is
        0x88890004 or // device invalidated
        0x88890010 or // audio service not running
        0x88890026;   // resources invalidated (including suspend)
}
