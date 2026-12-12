using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Product;

namespace SonicRoute.AndroidAudio;

// Cluster-aware multi-sink sync target planner:
// Syncs devices whose intrinsic hardware/driver pipeline difference is within MaxSyncClusterSpread
// (45 ms), while exempting un-syncable high-latency outliers (e.g. Bluetooth / high-buffer virtual
// sinks) so they never drag down low-latency local devices without achieving sync.
internal static class MirrorSyncPlanner
{
    internal const int MaxSyncClusterSpreadFrames = CapturedPcm.SampleRate * 45 / 1000; // 45 ms

    internal static int TargetLeadFor(ReadOnlySpan<int> leads, int myIndex)
    {
        if (leads.Length <= 1 || (uint)myIndex >= (uint)leads.Length) return 0;
        int myLead = leads[myIndex];
        if (myLead <= 0) return 0;
        int best = myLead;
        int ceiling = myLead + MaxSyncClusterSpreadFrames;
        for (int i = 0; i < leads.Length; i++)
        {
            int other = leads[i];
            if (other > best && other <= ceiling) best = other;
        }
        return best;
    }
}

// Reference-counted pooled stereo float packet produced once per shared non-48k sample rate
// when 2+ mirror sinks target the same rate at nominal ratio, eliminating duplicate FIR work.
internal sealed class SharedResampledPcm
{
    private readonly SharedResampledPcm?[]? _pool;
    private int _refs;
    internal float[] Buffer { get; private set; } = [];
    internal int SampleRate { get; private set; }
    internal int Frames { get; private set; }
    internal bool Silent { get; private set; }
    internal CaptureTiming Timing { get; private set; }
    internal ReadOnlySpan<float> Stereo => Buffer.AsSpan(0, Frames * 2);

    private SharedResampledPcm(SharedResampledPcm?[]? pool) => _pool = pool;

    internal static SharedResampledPcm Rent(SharedResampledPcm?[] pool, int sampleRate, int maxFrames, CaptureTiming timing, bool silent)
    {
        SharedResampledPcm? pkt = null;
        for (int i = 0; i < pool.Length; i++)
        {
            if (Volatile.Read(ref pool[i]) != null && (pkt = Interlocked.Exchange(ref pool[i], null)) != null)
                break;
        }
        pkt ??= new SharedResampledPcm(pool);
        pkt._refs = 1;
        pkt.SampleRate = sampleRate;
        pkt.Frames = maxFrames;
        pkt.Timing = timing;
        pkt.Silent = silent;
        int needed = maxFrames * 2;
        if (pkt.Buffer.Length < needed)
        {
            if (pkt.Buffer.Length > 0) ArrayPool<float>.Shared.Return(pkt.Buffer);
            pkt.Buffer = needed > 0 ? ArrayPool<float>.Shared.Rent(needed) : [];
        }
        return pkt;
    }

    internal void SetFrames(int frames) => Frames = frames;
    internal void Retain() => Interlocked.Increment(ref _refs);

    internal void Release()
    {
        if (Interlocked.Decrement(ref _refs) != 0) return;
        if (_pool != null)
        {
            for (int i = 0; i < _pool.Length; i++)
                if (Volatile.Read(ref _pool[i]) == null && Interlocked.CompareExchange(ref _pool[i], this, null) == null)
                    return;
        }
        var buf = Buffer;
        Buffer = [];
        if (buf.Length > 0) ArrayPool<float>.Shared.Return(buf);
    }

    internal void ReturnBufferNow()
    {
        var buf = Buffer;
        Buffer = [];
        if (buf.Length > 0) ArrayPool<float>.Shared.Return(buf);
    }
}

// Per-route multi-sink resampling cache: when >= 2 active sinks share the same non-48k sample
// rate and accept nominal-rate resampled frames, runs StereoResampler ONCE per rate per packet.
// Zero overhead when < 2 sinks share a non-48k rate.
internal sealed class SharedRateResampler : IDisposable
{
    private sealed class RateState : IDisposable
    {
        internal readonly int SampleRate;
        internal readonly double NominalStep;
        internal readonly StereoResampler Resampler;
        internal readonly SharedResampledPcm?[] Pool = new SharedResampledPcm?[12];
        internal float[] Ring;
        internal int Head, Frames;
        internal long LastGeneration, LastSequence;

        internal RateState(int rate)
        {
            SampleRate = rate;
            NominalStep = CapturedPcm.SampleRate / (double)rate;
            Resampler = new StereoResampler(NominalStep);
            Ring = ArrayPool<float>.Shared.Rent((CapturedPcm.SampleRate / 8) * 2);
            int seed = Resampler.Lookahead;
            Ring.AsSpan(0, seed * 2).Clear();
            Frames = seed;
        }

        internal SharedResampledPcm? Process(CapturedPcm pcm)
        {
            var timing = pcm.Timing;
            bool continuous = LastGeneration == timing.Generation && timing.Sequence == LastSequence + 1;
            if (LastGeneration != 0 && !continuous)
            {
                Resampler.Reset();
                int seed = Resampler.Lookahead;
                Ring.AsSpan(0, seed * 2).Clear();
                Head = 0;
                Frames = seed;
            }
            LastGeneration = timing.Generation;
            LastSequence = timing.Sequence;

            int len = pcm.Frames;
            int cap = Ring.Length / 2;
            int drop = Math.Max(0, Frames + len - cap);
            if (drop > 0)
            {
                Head = (Head + drop * 2) % Ring.Length;
                Frames -= drop;
                Resampler.Reset();
            }
            int end = (Head + Frames * 2) % Ring.Length;
            var samples = MemoryMarshal.Cast<byte, short>(pcm.Bytes.Span);
            int first = Math.Min(samples.Length, Ring.Length - end);
            DesktopMirrorPlayer.ConvertPcm16ToFloat(samples[..first], Ring.AsSpan(end, first));
            if (samples.Length > first)
                DesktopMirrorPlayer.ConvertPcm16ToFloat(samples[first..], Ring);
            Frames += len;

            int maxOut = Math.Max(1, (int)Math.Ceiling(Frames / NominalStep) + 16);
            var rented = SharedResampledPcm.Rent(Pool, SampleRate, maxOut, timing, pcm.Silent);
            int produced = Resampler.Read(Ring, Head, Frames, rented.Buffer.AsSpan(0, maxOut * 2), NominalStep, out int used);
            Head = (Head + used * 2) % Ring.Length;
            Frames -= used;
            if (produced <= 0)
            {
                rented.Release();
                return null;
            }
            rented.SetFrames(produced);
            return rented;
        }

        public void Dispose()
        {
            if (Ring.Length > 0)
            {
                ArrayPool<float>.Shared.Return(Ring);
                Ring = [];
            }
            for (int i = 0; i < Pool.Length; i++)
                Interlocked.Exchange(ref Pool[i], null)?.ReturnBufferNow();
        }
    }

    private readonly Dictionary<int, RateState> _rates = new();

    internal SharedResampledPcm? TryProcess(int rate, CapturedPcm pcm)
    {
        if (rate == CapturedPcm.SampleRate || rate <= 0) return null;
        if (!_rates.TryGetValue(rate, out var state))
            _rates[rate] = state = new RateState(rate);
        return state.Process(pcm);
    }

    public void Dispose()
    {
        foreach (var state in _rates.Values) state.Dispose();
        _rates.Clear();
    }
}

internal sealed class DesktopMirrorPlayer : IDisposable
{
    private const int Rate = CapturedPcm.SampleRate, MuteBit = 1 << 9;
    private static readonly ConcurrentDictionary<string, int> EndpointLeadCache = new(StringComparer.OrdinalIgnoreCase);

    static DesktopMirrorPlayer()
    {
        WasapiRecovery.Resuming += ClearLeadCache;
    }

    internal static void ClearLeadCache() => EndpointLeadCache.Clear();

    private readonly CapturedPcmQueue _packets = new(Rate / 8);
    private readonly ConcurrentQueue<SharedResampledPcm> _sharedFloatQueue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly MirrorMeasurement _measurement;
    private readonly Thread _thread;
    private int _closed, _resuming, _wantInput = 1, _outputSampleRate, _acceptsSharedResample;
    private int _gain = MirrorGainState.DefaultMaximumVolumePercent;
    private long _lastService, _wakeAfter;
    private long _leadUpdated;
    private int _deviceLead, _groupLead;
    private long _written, _dropped, _emptyAfterStart, _firstWrite, _signalFrames;
    private Exception? _failure;
    internal Exception? Failure => Volatile.Read(ref _failure);
    private string _endpointId = "";
    internal string EndpointId => Volatile.Read(ref _endpointId);
    internal int OutputSampleRate => Volatile.Read(ref _outputSampleRate);
    internal bool AcceptsSharedResample => Volatile.Read(ref _acceptsSharedResample) != 0 && Volatile.Read(ref _closed) == 0;
    internal int DeliveryGain
    {
        get
        {
            int gain = Volatile.Read(ref _gain);
            return Volatile.Read(ref _closed) != 0 || Failure != null ? -1 : (gain & MuteBit) != 0 ? 0 : gain;
        }
    }
    internal event Action<Exception>? Failed;

    internal DesktopMirrorPlayer(string? endpointId, MirrorMeasurement measurement)
    {
        _measurement = measurement;
        _thread = new Thread(() => Run(endpointId)) { IsBackground = true, Name = "SonicRoute mirror render" };
        _thread.SetApartmentState(ApartmentState.MTA);
        try { _thread.Start(); }
        catch { _wake.Dispose(); throw; }
        try { _ready.Task.WaitAsync(TimeSpan.FromSeconds(6)).GetAwaiter().GetResult(); }
        catch { Dispose(); throw; }
    }

    internal void SetGain(int volumePercent, bool muted) =>
        Volatile.Write(ref _gain, Math.Clamp(volumePercent, 0, MirrorGainState.MaximumSupportedVolumePercent)
            | (muted ? MuteBit : 0));

    internal MirrorSinkStatus Status() => new(EndpointId, Volatile.Read(ref _written),
        _packets.Dropped + Volatile.Read(ref _dropped), Volatile.Read(ref _emptyAfterStart),
        _measurement.Milliseconds(Volatile.Read(ref _firstWrite)), Volatile.Read(ref _signalFrames));

    internal int DeviceLeadAt(long now) =>
        now - Volatile.Read(ref _leadUpdated) < Stopwatch.Frequency && DeliveryGain > 0
            ? Volatile.Read(ref _deviceLead) : 0;

    internal void Write(CapturedPcm packet, int groupLead = 0, SharedResampledPcm? sharedResampled = null)
    {
        if (Volatile.Read(ref _closed) != 0) return;
        Volatile.Write(ref _groupLead, groupLead);
        if (sharedResampled != null && sharedResampled.SampleRate == OutputSampleRate && AcceptsSharedResample)
        {
            sharedResampled.Retain();
            _sharedFloatQueue.Enqueue(sharedResampled);
            while (_sharedFloatQueue.Count > 12 && _sharedFloatQueue.TryDequeue(out var stale))
                stale.Release();
        }
        else
        {
            // Keep shared queue drained if falling back to per-sink resampling.
            DrainSharedFloatQueue();
            _packets.Write(packet);
        }
        bool waiting = Volatile.Read(ref _wantInput) != 0 && Interlocked.Exchange(ref _wantInput, 0) != 0;
        if (waiting || packet.Timing.Arrival - Volatile.Read(ref _lastService) > Volatile.Read(ref _wakeAfter))
            Signal();
    }

    private void DrainSharedFloatQueue()
    {
        while (_sharedFloatQueue.TryDequeue(out var item)) item.Release();
    }

    private void Signal()
    {
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    private void Resume()
    {
        Interlocked.Exchange(ref _resuming, 1);
        Signal();
    }

    private void Run(string? requested)
    {
        WasapiRecovery.Resuming += Resume;
        try
        {
            using var mta = new MtaScope();
            using var endpoints = new Endpoints();
            int retries = 0;
            int periodStep = 0; // Per-sink fallback ladder: 0 -> 3 ms, 1 -> 5 ms, 2 -> 10 ms.
            while (Volatile.Read(ref _closed) == 0)
            {
                long openedAt = Stopwatch.GetTimestamp();
                try
                {
                    using var endpoint = requested == null ? endpoints.Default(Flow.Render, Role.Multimedia) : endpoints.Open(requested);
                    string endpointId = Endpoints.Id(endpoint);
                    Volatile.Write(ref _endpointId, endpointId);
                    int floorMs = periodStep switch { 0 => 3, 1 => 5, _ => 10 };
                    using var output = new PcmRender(endpoint, Guid.Empty, preferMix: true,
                        allowSurround: true, periodFloorMs: floorMs);
                    Volatile.Write(ref _outputSampleRate, output.SampleRate);
                    using var clock = output.OpenClock();
                    using var playback = new Playback(this, output, endpointId, periodStep);
                    Volatile.Write(ref _wakeAfter, Math.Max(Stopwatch.Frequency / 100,
                        output.PeriodFrames * 2L * Stopwatch.Frequency / output.SampleRate));
                    _ready.TrySetResult();
                    bool shortPeriod = output.Settings.NegotiatedPeriod && output.PeriodFrames * 100 < output.SampleRate;
                    using var priority = AudioThreadPriority.Enter(proAudio: shortPeriod);
                    playback.Run(clock);
                    if (playback.NeedsLongerPeriod && periodStep < 2)
                    {
                        int actualMs = (int)Math.Ceiling(output.PeriodFrames * 1000d / output.SampleRate);
                        periodStep = actualMs <= 3 ? 1 : 2;
                    }
                }
                catch (COMException error) when (_ready.Task.IsCompletedSuccessfully && WasapiRecovery.CanReopen(error))
                {
                    if (Stopwatch.GetElapsedTime(openedAt).TotalSeconds > 5) retries = 0;
                    if (++retries > 3) throw;
                    _packets.Trim(0, Stopwatch.GetTimestamp());
                    DrainSharedFloatQueue();
                    Thread.Sleep(retries switch { 1 => 80, 2 => 250, _ => 600 });
                }
            }
        }
        catch (Exception error)
        {
            Volatile.Write(ref _failure, error);
            if (!_ready.TrySetException(error) && Volatile.Read(ref _closed) == 0) Failed?.Invoke(error);
        }
        finally
        {
            WasapiRecovery.Resuming -= Resume;
            Interlocked.Exchange(ref _closed, 1);
            Volatile.Write(ref _acceptsSharedResample, 0);
            _packets.Dispose();
            DrainSharedFloatQueue();
            _wake.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        Volatile.Write(ref _acceptsSharedResample, 0);
        _packets.Dispose();
        DrainSharedFloatQueue();
        Signal();
        if (_thread != Thread.CurrentThread) _thread.Join(350);
    }

    internal static void ConvertPcm16ToFloat(ReadOnlySpan<short> source, Span<float> target)
    {
        int i = 0;
        if (Vector256.IsHardwareAccelerated && source.Length >= 8)
        {
            var scale = Vector256.Create(1f / 32768f);
            ref short srcRef = ref MemoryMarshal.GetReference(source);
            ref float dstRef = ref MemoryMarshal.GetReference(target);
            int limit = source.Length - 8;
            for (; i <= limit; i += 8)
            {
                var s16 = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                var (lo, hi) = Vector128.Widen(s16);
                (Vector256.ConvertToSingle(Vector256.Create(lo, hi)) * scale).StoreUnsafe(ref dstRef, (nuint)i);
            }
        }
        for (; i < source.Length; i++) target[i] = source[i] * (1f / 32768f);
    }

    private sealed class Playback : IDisposable
    {
        private const int MaximumFrames = Rate / 8;
        private readonly DesktopMirrorPlayer _sink;
        private readonly PcmRender _output;
        private readonly string _leadCacheKey;
        private readonly WaitHandle[] _wait;
        private readonly int _maxLead, _periodIn, _fadeFrames;
        private readonly long _bufferTicks, _periodTicks;
        private long _lateWindow, _missWindow, _lastBufferEventTick, _lastPredictiveBump;
        private int _lateWakes, _shortageBurst;
        internal bool NeedsLongerPeriod { get; private set; }
        private readonly double _nominalStep;
        private readonly StereoResampler _resampler;
        private readonly float[] _ring = ArrayPool<float>.Shared.Rent(MaximumFrames * 2);
        private readonly float[] _scratch;
        private AudioDrift _drift;
        private CapturedPcm? _current;
        private SharedResampledPcm? _sharedCurrent;
        private int _sharedOffset;
        private long _generation, _sequence, _lastArrival, _lastPass, _lastShortage, _primingSince, _pendingShortage;
        private long _openingUntil, _writtenAtReset, _startedAt;
        private int _syncFrames;
        private double _clockRate = 1d;
        private double _capJitterFrames, _renJitterFrames;
        private int _adaptiveMargin;
        private int _offset, _head, _frames, _packetFrames, _reserve, _fadeLeft;
        private float _lastL, _lastR, _fromL, _fromR;
        private bool _resampling, _running, _starved, _wroteSinceEvent, _clockLocked, _syncEngaged, _ringSilent = true, _hadSignal;
        private int _lastWait = -1;

        internal Playback(DesktopMirrorPlayer sink, PcmRender output, string endpointId, int periodStep)
        {
            (_sink, _output) = (sink, output);
            _leadCacheKey = $"{endpointId}|{output.SampleRate}|{output.PeriodFrames}";
            _writtenAtReset = sink._written;
            _wait = [sink._wake, output.BufferEvent];
            _nominalStep = Rate / (double)output.SampleRate;
            _maxLead = Math.Min(checked((int)output.Capacity), output.PeriodFrames * 2);
            _periodIn = Math.Max(1, (int)Math.Round(output.PeriodFrames * _nominalStep));
            _periodTicks = Math.Max(1, output.PeriodFrames * (long)Stopwatch.Frequency / output.SampleRate);
            if (periodStep < 2 && output.Settings.NegotiatedPeriod && _periodIn < Rate / 100)
                _bufferTicks = output.Capacity * Stopwatch.Frequency / output.SampleRate;
            _packetFrames = _periodIn;
            _fadeFrames = Math.Max(1, output.SampleRate / 1000);
            _resampling = output.SampleRate != Rate;
            Volatile.Write(ref sink._acceptsSharedResample, _resampling ? 1 : 0);
            _resampler = new StereoResampler(_nominalStep);
            _scratch = ArrayPool<float>.Shared.Rent(Math.Max(_maxLead, _fadeFrames) * 2);

            if (EndpointLeadCache.TryGetValue(_leadCacheKey, out int cachedLead) && cachedLead > 0)
            {
                Volatile.Write(ref sink._deviceLead, cachedLead);
                Volatile.Write(ref sink._leadUpdated, Stopwatch.GetTimestamp());
            }
            else Volatile.Write(ref sink._leadUpdated, 0);
        }

        private int SharedBufferedIn => _sharedCurrent == null ? 0
            : (int)Math.Round((_sharedCurrent.Frames - _sharedOffset) * _nominalStep);
        private int Buffered => _frames + (_current == null ? 0 : _current.Frames - _offset)
            + _sink._packets.Frames + SharedBufferedIn;
        private int Lookahead => _resampling && _sharedCurrent == null ? _resampler.Lookahead : 0;

        // Keep full 2-period WASAPI double-buffer so 10 ms capture packets never split at
        // the render write boundary and bursty virtual drivers (e.g. Steam 11/19 ms) never stall.
        // Adaptive buffering instead governs software target margin, startup trim, and drift.
        private int EffectiveLead() => _maxLead;

        private void UpdateAdaptiveMargin()
        {
            // Zero static extra margin on smooth 10 ms streams (WASAPI 1-period double-buffer
            // already covers smooth phase); mixed short-period sinks (e.g. 3 ms render fed by
            // 10 ms capture) keep a small 2.5 ms phase floor so normal capture jitter never dries out.
            double jitterFloor = _periodIn < _packetFrames ? Rate * 0.0025 : 0d;
            double excessCap = Math.Max(0d, _capJitterFrames - Rate * 0.0012);
            double excessRen = Math.Max(0d, _renJitterFrames - Rate * 0.0008);
            double raw = 1.10 * excessCap + 1.25 * excessRen + jitterFloor;
            _adaptiveMargin = Math.Clamp((int)Math.Ceiling(raw), 0, Rate * 12 / 1000);
        }

        internal void Run(AudioClockReader? clock)
        {
            while (Volatile.Read(ref _sink._closed) == 0)
            {
                long now = Stopwatch.GetTimestamp();
                Volatile.Write(ref _sink._lastService, now);
                int cadence = Math.Max(_packetFrames, _periodIn);
                int keep = Math.Min(MaximumFrames, cadence * 2 + _adaptiveMargin + _reserve + _syncFrames + Lookahead);
                // Keep steady-state water level tight via targetFrames, while giving the emergency
                // overflow ceiling enough headroom (>= 65 ms) to absorb virtual-driver wake bursts
                // (e.g. Steam / Sonar) without destructive frame drops.
                int high = Math.Min(MaximumFrames, Math.Max(Rate * 65 / 1000, keep + cadence * 3));
                long oldest = now - Math.Max(Stopwatch.Frequency * 80 / 1000, high * 2L * Stopwatch.Frequency / Rate);
                bool resuming = Interlocked.Exchange(ref _sink._resuming, 0) != 0;

                // Track render wake jitter inline on BufferEvent wakes (zero polling).
                if (_running && _lastWait == 1 && !resuming)
                {
                    if (_lastBufferEventTick != 0)
                    {
                        long wakeDelta = now - _lastBufferEventTick;
                        if (wakeDelta > _periodTicks)
                        {
                            double excessFrames = Math.Min(Rate / 40d, (wakeDelta - _periodTicks) * (double)Rate / Stopwatch.Frequency);
                            _renJitterFrames = excessFrames > _renJitterFrames
                                ? _renJitterFrames + 0.35 * (excessFrames - _renJitterFrames)
                                : _renJitterFrames + 0.015 * (excessFrames - _renJitterFrames);
                        }
                        else
                        {
                            _renJitterFrames *= 0.985;
                        }
                    }
                    _lastBufferEventTick = now;
                }

                // Track genuine hardware short-period render stalls (wake missed hardware buffer deadline
                // with an actual empty render buffer), never transient OS jitter while frames remain queued.
                bool lateWake = _bufferTicks != 0 && _running && !resuming && now > _openingUntil &&
                    now - _lastPass > _bufferTicks * 5 / 4 && now - _lastArrival < Stopwatch.Frequency / 8;
                if (resuming || (_lastPass != 0 && now - _lastPass > Stopwatch.Frequency / 5) ||
                    (_current != null && _current.Timing.EarliestTime < oldest) ||
                    (_frames > 0 && _lastArrival < oldest))
                {
                    DropBuffered();
                    if (resuming) { _sink._packets.Trim(0, now); _sink.DrainSharedFloatQueue(); }
                    if (_running)
                    {
                        _output.StopAndReset();
                        _running = false;
                    }
                    ResetClock(clock);
                    _lastL = _lastR = 0;
                    BreakContinuity();
                }
                _lastPass = now;
                bool overflow = Buffered > high;
                if (overflow || (_sink._packets.Frames > 0 && _sink._packets.Trim(int.MaxValue, oldest)))
                {
                    DropBuffered();
                    _sink._packets.Trim(keep, oldest);
                    if (overflow && _lateWakes >= 6 && now - _lateWindow <= Stopwatch.Frequency * 3 / 2)
                    {
                        NeedsLongerPeriod = true;
                        return;
                    }
                    BreakContinuity();
                }
                TakePacket();
                UpdateAdaptiveMargin();
                int padding = _running ? (int)_output.Padding : 0;
                long freshTicks = Math.Max(Stopwatch.Frequency * 3 / 100,
                    cadence * 3L * Stopwatch.Frequency / Rate);
                bool fresh = _current != null || _sharedCurrent != null || (_lastArrival != 0 && now - _lastArrival < freshTicks);

                // Stepped short-period stall fallback (3 -> 5 -> 10 ms) on genuine persistent hardware dryout bursts.
                if (lateWake && padding == 0)
                {
                    if (now - _lateWindow > Stopwatch.Frequency * 3 / 2) { _lateWindow = now; _lateWakes = 0; }
                    if (++_lateWakes >= 6)
                    {
                        NeedsLongerPeriod = true;
                        return;
                    }
                }
                if (_running && _lastWait == 1)
                {
                    // Only count genuine render-side stalls (missed write while audio was buffered);
                    // transient upstream capture jitter (Buffered == 0) is absorbed by _reserve without reopening.
                    if (padding == 0 && !_wroteSinceEvent && Buffered > 0 && fresh && !_starved && now > _openingUntil && _bufferTicks != 0)
                    {
                        if (now - _missWindow > Stopwatch.Frequency * 3 / 2) { _missWindow = now; _shortageBurst = 0; }
                        if (++_shortageBurst >= 6)
                        {
                            NeedsLongerPeriod = true;
                            return;
                        }
                    }
                    // Predictive near-dryout protection: expand reserve BEFORE audible dryout occurs.
                    if (fresh && !_starved && now > _openingUntil &&
                        padding == 0 && Buffered == 0 &&
                        now - _lastPredictiveBump > Stopwatch.Frequency / 2)
                    {
                        int bump = Math.Max(Rate / 800, _periodIn / 4); // ~1.25-2.5 ms
                        int ceiling = Math.Max(Rate / 40, cadence);
                        _reserve = Math.Min(ceiling, _reserve + bump);
                        _lastPredictiveBump = now;
                        _lastShortage = now;
                    }
                    _wroteSinceEvent = false;
                }
                _lastWait = -1;

                if (_openingUntil == 0 && (_current != null || _sharedCurrent != null))
                    _openingUntil = now + Stopwatch.Frequency / 2;
                if (now < _openingUntil && _current != null)
                    AlignOpening(padding);
                if (!_running && Buffered == 0)
                {
                    WaitForInput(Timeout.Infinite);
                    continue;
                }

                // Pre-seed FIR lookahead silence (16 frames = 0.33 ms) before first write on
                // per-sink resampling paths so packet #1 produces a full output period immediately.
                if (!_running && _resampling && _sharedCurrent == null && _frames == 0 && _current != null)
                {
                    int seed = _resampler.Lookahead;
                    _ring.AsSpan(0, seed * 2).Clear();
                    _head = 0;
                    _frames = seed;
                    _ringSilent = true;
                }

                if (!_running && _reserve > 0 && Buffered < _reserve + Math.Min(_packetFrames, _periodIn))
                {
                    _primingSince = _primingSince == 0 ? now : _primingSince;
                    if (now - _primingSince < Math.Max(_periodIn, _reserve) * (long)Stopwatch.Frequency / Rate)
                    {
                        WaitForInput(Math.Clamp(_periodIn * 1000 / Rate, 2, 40), priming: true);
                        continue;
                    }
                }
                _primingSince = 0;

                // Refresh cluster sync target from latest intrinsic lead.
                int cachedGroup = Volatile.Read(ref _sink._groupLead);
                int myLead = _sink.DeviceLeadAt(now);
                if (cachedGroup > 0 && myLead > 0) UpdateSyncTarget(cachedGroup - myLead);
                else if (cachedGroup == 0) { _syncFrames = 0; _syncEngaged = false; }

                int lead = EffectiveLead();
                int writable = Math.Max(0, lead - padding);
                if (!_running && now < _openingUntil)
                    writable = Math.Min(writable, _output.PeriodFrames);

                // Direct silent alignment before first audible signal arrives so multi-sink sync
                // locks immediately without step-jumping mid-stream once signal starts.
                int silentAligned = 0;
                if (_running && !_hadSignal && _clockLocked && _syncFrames > Rate / 400 && writable > 0)
                {
                    if (IsOutputSilent())
                    {
                        int currentWater = Math.Max(0, Buffered - Lookahead)
                            + Math.Max(0, (int)Math.Round((padding - _output.PeriodFrames) * _nominalStep));
                        int wantWater = _adaptiveMargin + _reserve + _syncFrames;
                        int deficitIn = wantWater - currentWater;
                        if (deficitIn > Rate / 500)
                        {
                            int padOut = Math.Min(writable, Math.Max(1, (int)Math.Round(deficitIn / _nominalStep)));
                            _output.WriteSilence(padOut);
                            Count(padOut, false);
                            padding += padOut;
                            writable -= padOut;
                            silentAligned = padOut;
                            _wroteSinceEvent = true;
                        }
                    }
                    else if (_current != null && !IsPacketSilent(_current, _offset))
                        _hadSignal = true;
                }

                double correction = _drift.Ratio;
                if (_output.SampleRate != Rate || Math.Abs(correction - 1d) > 0.00015)
                    _resampling = true;
                // Advertise whether this sink can consume route-shared nominal-rate resampled audio.
                bool canUseShared = _output.SampleRate != Rate && Math.Abs(correction - 1d) <= 0.00015 &&
                    _syncFrames == 0 && _frames == 0 && _current == null;
                Volatile.Write(ref _sink._acceptsSharedResample, canUseShared ? 1 : 0);

                int sent = writable == 0 ? 0 : Fill(writable, _resampling ? correction : 1d);
                if (sent > 0 || silentAligned > 0)
                {
                    _starved = false;
                    _wroteSinceEvent = true;
                    if (!_running) { _output.Start(); _running = true; _startedAt = now; }
                    padding += sent;
                }
                else if (_running && padding == 0 && !fresh)
                {
                    if (!_starved && _lastArrival != 0 && now - _lastArrival < Stopwatch.Frequency / 8)
                    {
                        ++_sink._emptyAfterStart;
                        _pendingShortage = now;
                        padding = FadeOut(writable);
                        BreakContinuity();
                        _starved = true;
                    }
                    if (padding == 0)
                    {
                        DropBuffered();
                        _output.StopAndReset();
                        _running = false;
                        ResetClock(clock);
                        _lastL = _lastR = 0;
                        BreakContinuity();
                    }
                }
                if (_running && fresh && !_starved)
                {
                    double queued = Math.Max(0, Buffered - Lookahead);
                    queued += (_periodIn < _packetFrames
                        ? padding - _output.PeriodFrames
                        : Math.Max(0, padding - _output.PeriodFrames)) * _nominalStep;
                    double played = double.NaN;
                    ulong posQpc = 0;
                    double renderRate = clock?.RateAt(now, out played, out posQpc) ?? 1d;
                    if (double.IsFinite(played)) UpdateSync(now, played, posQpc, queued);
                    if (Volatile.Read(ref _sink._groupLead) == 0 ||
                        now - Volatile.Read(ref _sink._leadUpdated) >= Stopwatch.Frequency)
                    {
                        _syncFrames = 0;
                        _syncEngaged = false;
                    }
                    double targetFrames = _adaptiveMargin + _reserve + _syncFrames;
                    double clockRatio = _clockRate / renderRate;
                    bool skipDrift = _output.SampleRate == Rate && !_resampling && _syncFrames == 0 &&
                        Math.Abs(clockRatio - 1d) < 0.0001 && Math.Abs(queued - targetFrames) < Rate * 0.0015;
                    if (!skipDrift)
                    {
                        bool fastConverge = (_syncFrames > 0 || queued > targetFrames + Rate * 0.004) &&
                            _startedAt != 0 && now - _startedAt < 4 * Stopwatch.Frequency;
                        _drift.Observe(now, queued / Rate, targetFrames / Rate, clockRatio,
                            integrate: _syncFrames == 0 && (_adaptiveMargin > 0 || _reserve > 0 || _periodIn < _packetFrames),
                            fastConverge: fastConverge);
                    }
                }
                if (_reserve > 0 && now - _lastShortage > 8 * Stopwatch.Frequency)
                {
                    _reserve = Math.Max(0, _reserve - Math.Max(1, _periodIn / 8));
                    _lastShortage = now;
                }
                if (_running)
                {
                    bool needsInput = padding < _output.PeriodFrames;
                    Interlocked.Exchange(ref _sink._wantInput, needsInput ? 1 : 0);
                    if (needsInput && (_sink._packets.Frames != 0 || !_sink._sharedFloatQueue.IsEmpty)) continue;
                    _lastWait = WaitHandle.WaitAny(_wait);
                }
                else if (sent == 0)
                    WaitForInput(Buffered > 0 ? Math.Clamp(_periodIn * 1000 / Rate, 2, 40) : Timeout.Infinite);
            }
        }

        private static bool IsPacketSilent(CapturedPcm packet, int offset) =>
            packet.Silent ||
            !MemoryMarshal.Cast<byte, short>(packet.Bytes.Span[(offset * 4)..]).ContainsAnyExceptInRange((short)-1, (short)1);

        private bool IsOutputSilent() =>
            _lastL == 0f && _lastR == 0f &&
            (_frames == 0 || _ringSilent) &&
            (_current == null || IsPacketSilent(_current, _offset)) &&
            (_sharedCurrent == null || _sharedCurrent.Silent) &&
            (_frames > 0 || _current != null || _sharedCurrent != null || _sink._packets.Frames > 0);

        private void ResetClock(AudioClockReader? clock)
        {
            clock?.Reset();
            _writtenAtReset = _sink._written;
            _clockLocked = false;
            _wroteSinceEvent = false;
            _hadSignal = false;
            _lastBufferEventTick = 0;
            _startedAt = 0;
            if (!EndpointLeadCache.TryGetValue(_leadCacheKey, out int cached) || cached <= 0)
                Volatile.Write(ref _sink._leadUpdated, 0);
            _syncFrames = 0;
            _syncEngaged = false;
        }

        private void UpdateSync(long now, double playedSeconds, ulong positionQpc, double queued)
        {
            // Extrapolate IAudioClock to 'now' using its QPC timestamp so clock read lag
            // does not bias the pipeline latency estimate.
            ulong nowQpc = AudioClockEstimate.ToQpc(now);
            double clockAge = positionQpc != 0 && nowQpc >= positionQpc
                ? Math.Min(0.05, (nowQpc - positionQpc) / (double)TimeSpan.TicksPerSecond)
                : 0d;
            double playedFrames = (playedSeconds + clockAge) * Rate;

            // Arrival-compensated exact end-to-end playout delay (software FIFO + WASAPI buffer +
            // audio engine + driver pipeline). Moving frames across stages or advancing between
            // packet arrivals leaves this sum invariant (zero sawtooth across mixed periods).
            double sinceArrival = _lastArrival != 0 && now >= _lastArrival
                ? Math.Min(_packetFrames, (now - _lastArrival) * (double)Rate / Stopwatch.Frequency)
                : 0d;
            double totalDelay = Math.Max(0, Buffered - Lookahead)
                + (_sink._written - _writtenAtReset) * _nominalStep - playedFrames + sinceArrival;
            if (totalDelay < -_periodIn || totalDelay > MaximumFrames * 2) return;

            // Subtract ONLY this sink's currently realized sync delay so compensating a faster
            // sink never pushes the cluster target upward (zero compensation ratcheting).
            double realizedSync = _syncFrames > 0
                ? Math.Min(_syncFrames, Math.Max(0, queued - _adaptiveMargin - _reserve))
                : 0d;
            int lead = Math.Max(0, (int)Math.Round(totalDelay - realizedSync));
            if (_clockLocked)
            {
                int previous = _sink.DeviceLeadAt(now);
                if (previous > 0) lead = (previous * 3 + lead + 2) / 4;
            }
            else _clockLocked = true;

            Volatile.Write(ref _sink._deviceLead, lead);
            Volatile.Write(ref _sink._leadUpdated, now);
            EndpointLeadCache[_leadCacheKey] = lead;

            int groupLead = Volatile.Read(ref _sink._groupLead);
            UpdateSyncTarget(groupLead - lead);
        }

        private void UpdateSyncTarget(int difference)
        {
            // Hysteresis deadband prevents needless intervention on naturally-synced devices.
            if (!_syncEngaged)
            {
                if (difference > Rate / 400) _syncEngaged = true; // > 2.5 ms
            }
            else if (difference < Rate / 800) _syncEngaged = false; // < 1.25 ms

            _syncFrames = _syncEngaged
                ? Math.Min(MirrorSyncPlanner.MaxSyncClusterSpreadFrames, Math.Max(0, difference))
                : 0;
        }

        private void AlignOpening(int padding)
        {
            int target = Math.Max(_periodIn, _packetFrames) + _adaptiveMargin + _reserve + _syncFrames + Lookahead
                + (_periodIn < _packetFrames ? _periodIn : 0);
            int surplus = Buffered + (int)Math.Round(padding * _nominalStep) - target;
            while (_current != null)
            {
                if (!_current.Silent && MemoryMarshal.Cast<byte, short>(_current.Bytes.Span)
                    .ContainsAnyExceptInRange((short)-1, (short)1))
                {
                    _openingUntil = -1;
                    _hadSignal = true;
                    return;
                }
                if (surplus <= 0) return;
                int skip = Math.Min(surplus, _current.Frames - _offset);
                surplus -= skip;
                _offset += skip;
                if (_offset < _current.Frames) return;
                ReleasePacket();
                TakePacket();
            }
        }

        private void WaitForInput(int timeout, bool priming = false)
        {
            Interlocked.Exchange(ref _sink._wantInput, 1);
            if (Volatile.Read(ref _sink._closed) == 0 && (priming || (_sink._packets.Frames == 0 && _sink._sharedFloatQueue.IsEmpty)))
                _sink._wake.WaitOne(timeout);
        }

        private void TakePacket()
        {
            if (_sharedCurrent == null && _current == null && _frames == 0 &&
                _sink._sharedFloatQueue.TryDequeue(out var shared))
            {
                _sharedCurrent = shared;
                _sharedOffset = 0;
                TrackArrival(shared.Timing, Math.Max(1, (int)Math.Round(shared.Frames * _nominalStep)));
                return;
            }
            if (_current != null) return;
            _current = _sink._packets.Take();
            if (_current == null) return;
            TrackArrival(_current.Timing, _current.Frames);
            int keep = Math.Min(MaximumFrames, Math.Max(_packetFrames, _periodIn) * 2 + _adaptiveMargin + _reserve + _syncFrames + Lookahead);
            _offset = Math.Max(0, _current.Frames - keep);
            _sink._dropped += _offset;
            if (_offset != 0) BreakContinuity();
        }

        private void TrackArrival(CaptureTiming timing, int packetFramesIn)
        {
            bool continuous = _generation == timing.Generation && timing.Sequence == _sequence + 1;
            if (_generation != 0 && !continuous)
            {
                _sink._dropped += _frames;
                _frames = _head = 0;
                _ringSilent = true;
                BreakContinuity();
            }
            else if (continuous && _lastArrival != 0 && timing.Arrival >= _lastArrival)
            {
                double actualFrames = (timing.Arrival - _lastArrival) * (double)Rate / Stopwatch.Frequency;
                double jitter = Math.Min(Rate / 25d, Math.Abs(actualFrames - _packetFrames));
                _capJitterFrames = jitter > _capJitterFrames
                    ? _capJitterFrames + 0.35 * (jitter - _capJitterFrames)
                    : _capJitterFrames + 0.015 * (jitter - _capJitterFrames);
            }
            if (_pendingShortage != 0)
            {
                if (continuous && timing.Arrival - _lastArrival < Stopwatch.Frequency / 12
                    && _pendingShortage - _lastShortage > Stopwatch.Frequency / 2)
                {
                    int ceiling = Math.Max(Rate / 40, Math.Max(_packetFrames, _periodIn));
                    _reserve = Math.Min(ceiling, _reserve + Math.Max(1, _periodIn / 2));
                    _lastShortage = _pendingShortage;
                }
                _pendingShortage = 0;
            }
            (_generation, _sequence, _lastArrival, _clockRate) = (timing.Generation, timing.Sequence, timing.Arrival, timing.ClockRate);
            _packetFrames = Math.Clamp(packetFramesIn, 1, Rate / 20);
        }

        private int Fill(int frames, double correction)
        {
            int gainState = Volatile.Read(ref _sink._gain);
            float gain = (gainState & MuteBit) != 0 ? 0 : gainState / 100f;

            // Fast multi-sink shared-resampling zero-FIR path.
            if (_sharedCurrent != null)
            {
                int rem = frames;
                while (rem > 0 && _sharedCurrent != null)
                {
                    int take = Math.Min(rem, _sharedCurrent.Frames - _sharedOffset);
                    if (gain == 0f || _sharedCurrent.Silent)
                    {
                        ClearFade();
                        _output.WriteSilence(take);
                        Count(take, false);
                    }
                    else
                    {
                        var slice = _sharedCurrent.Stereo.Slice(_sharedOffset * 2, take * 2);
                        if (_fadeLeft > 0)
                        {
                            var buf = _scratch.AsSpan(0, slice.Length);
                            slice.CopyTo(buf);
                            Emit(buf, gain);
                        }
                        else
                        {
                            _output.WriteFloat(slice, gain);
                            _lastL = Math.Clamp(slice[^2] * gain, -1f, 1f);
                            _lastR = Math.Clamp(slice[^1] * gain, -1f, 1f);
                            if (!_hadSignal) _hadSignal = true;
                            Count(take, _sink._measurement.Enabled && slice.ContainsAnyExcept(0f));
                        }
                    }
                    _sharedOffset += take;
                    rem -= take;
                    if (_sharedOffset < _sharedCurrent.Frames) break;
                    ReleaseSharedPacket();
                    TakePacket();
                }
                return frames - rem;
            }

            if (_resampling)
            {
                for (int count = 0; count < 32 && _current != null; count++)
                {
                    Append(_current, _offset);
                    ReleasePacket();
                    TakePacket();
                }
                Span<float> target = _scratch.AsSpan(0, frames * 2);
                int sent = _resampler.Read(_ring, _head, _frames, target, _nominalStep * correction, out int used);
                _head = (_head + used * 2) % _ring.Length;
                _frames -= used;
                if (_frames == 0) _ringSilent = true;
                if (sent > 0) Emit(target[..(sent * 2)], gain);
                return sent;
            }

            int remaining = frames;
            while (remaining > 0 && _current != null)
            {
                int take = Math.Min(remaining, _current.Frames - _offset);
                var source = MemoryMarshal.Cast<byte, short>(_current.Bytes.Span.Slice(_offset * 4, take * 4));
                if (_fadeLeft > 0)
                {
                    Span<float> target = _scratch.AsSpan(0, source.Length);
                    ConvertPcm16ToFloat(source, target);
                    Emit(target, gain);
                }
                else
                {
                    bool silent = gain == 0 || _current.Silent;
                    if (silent) _output.WriteSilence(take);
                    else
                    {
                        _output.WritePcm16(source, gain);
                        if (!_hadSignal && source.ContainsAnyExceptInRange((short)-1, (short)1)) _hadSignal = true;
                    }
                    _lastL = silent ? 0 : Math.Clamp(source[^2] * (gain / 32768f), -1f, 1f);
                    _lastR = silent ? 0 : Math.Clamp(source[^1] * (gain / 32768f), -1f, 1f);
                    Count(take, _sink._measurement.Enabled && !silent && source.ContainsAnyExcept((short)0));
                }
                _offset += take;
                remaining -= take;
                if (_offset != _current.Frames) break;
                ReleasePacket();
                TakePacket();
            }
            return frames - remaining;
        }

        private void Append(CapturedPcm packet, int offset)
        {
            int length = packet.Frames - offset;
            int drop = Math.Max(0, _frames + length - MaximumFrames);
            if (drop > 0)
            {
                _head = (_head + drop * 2) % _ring.Length;
                _frames -= drop;
                _sink._dropped += drop;
                BreakContinuity();
            }
            int end = (_head + _frames * 2) % _ring.Length;
            if (_frames == 0) _ringSilent = true;
            if (!IsPacketSilent(packet, offset)) { _ringSilent = false; _hadSignal = true; }
            var samples = MemoryMarshal.Cast<byte, short>(packet.Bytes.Span[(offset * 4)..]);
            int first = Math.Min(samples.Length, _ring.Length - end);
            ConvertPcm16ToFloat(samples[..first], _ring.AsSpan(end, first));
            ConvertPcm16ToFloat(samples[first..], _ring);
            _frames += length;
        }

        private void Emit(Span<float> samples, float gain)
        {
            if (gain == 0f)
            {
                ClearFade();
                _output.WriteSilence(samples.Length / 2);
                Count(samples.Length / 2, false);
                return;
            }
            if (_fadeLeft == 0)
            {
                // Single-pass fused gain + clamp + channel expansion directly inside PcmRender.WriteFloat.
                _output.WriteFloat(samples, gain);
                _lastL = Math.Clamp(samples[^2] * gain, -1f, 1f);
                _lastR = Math.Clamp(samples[^1] * gain, -1f, 1f);
            }
            else
            {
                for (int i = 0; i < samples.Length; i += 2)
                {
                    float mix = _fadeLeft > 0 ? --_fadeLeft / (float)_fadeFrames : 0;
                    samples[i] = Math.Clamp(samples[i] * gain * (1 - mix) + _fromL * mix, -1f, 1f);
                    samples[i + 1] = Math.Clamp(samples[i + 1] * gain * (1 - mix) + _fromR * mix, -1f, 1f);
                }
                _output.WriteFloat(samples, 1f);
                (_lastL, _lastR) = (samples[^2], samples[^1]);
            }
            Count(samples.Length / 2, _sink._measurement.Enabled && samples.ContainsAnyExcept(0f));
        }

        private int FadeOut(int available)
        {
            int gainState = Volatile.Read(ref _sink._gain);
            if (gainState == 0 || (gainState & MuteBit) != 0)
            {
                ClearFade();
                return 0;
            }
            int frames = Math.Min(available, _fadeFrames);
            if (frames == 0 || (_lastL == 0 && _lastR == 0)) return 0;
            var tail = _scratch.AsSpan(0, frames * 2);
            for (int i = 0; i < frames; i++)
            {
                float gain = (frames - i - 1) / (float)frames;
                tail[i * 2] = _lastL * gain;
                tail[i * 2 + 1] = _lastR * gain;
            }
            _output.WriteFloat(tail, 1f);
            _lastL = _lastR = 0;
            return frames;
        }

        private void Count(int frames, bool signal)
        {
            _sink._written += frames;
            if (!signal) return;
            _sink._signalFrames += frames;
            if (_sink._firstWrite == 0) _sink._firstWrite = Stopwatch.GetTimestamp();
        }

        private void BreakContinuity()
        {
            (_fromL, _fromR) = (_lastL, _lastR);
            _fadeLeft = _fadeFrames;
            _resampler.Reset();
            _drift = default;
        }

        private void ClearFade()
        {
            _lastL = _lastR = _fromL = _fromR = 0;
            _fadeLeft = 0;
        }

        private void ReleasePacket()
        {
            _current?.Release();
            _current = null;
            _offset = 0;
        }

        private void ReleaseSharedPacket()
        {
            _sharedCurrent?.Release();
            _sharedCurrent = null;
            _sharedOffset = 0;
        }

        private void DropBuffered()
        {
            _sink._dropped += _frames + (_current == null ? 0 : _current.Frames - _offset);
            _frames = _head = 0;
            _ringSilent = true;
            ReleasePacket();
            ReleaseSharedPacket();
        }

        public void Dispose()
        {
            ReleasePacket();
            ReleaseSharedPacket();
            ArrayPool<float>.Shared.Return(_ring);
            ArrayPool<float>.Shared.Return(_scratch);
        }
    }
}
