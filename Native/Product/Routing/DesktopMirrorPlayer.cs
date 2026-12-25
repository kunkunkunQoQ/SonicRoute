using System.Buffers;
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
// (default 45 ms, user-configurable 0–80 ms; 0 disables sync alignment), while exempting un-syncable
// high-latency outliers (e.g. Bluetooth / high-buffer virtual sinks) so they never drag down
// low-latency local devices without achieving sync.
internal static class MirrorSyncPlanner
{
    internal const int DefaultSpreadMs = 45;
    internal const int MinSpreadMs = 0;
    internal const int MaxSpreadMs = 80;

    private static int _maxSyncClusterSpreadFrames = CapturedPcm.SampleRate * DefaultSpreadMs / 1000;

    internal static int MaxSyncClusterSpreadFrames => Volatile.Read(ref _maxSyncClusterSpreadFrames);

    internal static void ConfigureSpreadMs(int spreadMs)
    {
        int clamped = Math.Clamp(spreadMs, MinSpreadMs, MaxSpreadMs);
        Volatile.Write(ref _maxSyncClusterSpreadFrames, CapturedPcm.SampleRate * clamped / 1000);
    }

    internal static int TargetLeadFor(ReadOnlySpan<int> leads, int myIndex)
    {
        int spread = MaxSyncClusterSpreadFrames;
        if (spread <= 0 || leads.Length <= 1 || (uint)myIndex >= (uint)leads.Length) return 0;
        int myLead = leads[myIndex];
        if (myLead <= 0) return 0;
        if (leads.Length == 2)
        {
            int other = leads[1 - myIndex];
            return other > myLead && other - myLead <= spread ? other : myLead;
        }

        // Partition from the fastest remaining device, not from each device independently.
        // Otherwise 13/43/73 ms produces 43/73/73: the middle sink bridges two clusters.
        // Each step advances floor past at least one active sink, so termination is bounded.
        int floor = 0;
        while (true)
        {
            int first = myLead;
            foreach (int lead in leads)
                if (lead > floor && lead < first) first = lead;
            if (myLead - first <= spread)
            {
                int target = myLead;
                foreach (int lead in leads)
                    if (lead > target && lead - first <= spread) target = lead;
                return target;
            }
            floor = first + spread;
        }
    }

    // Frame distance from receipt of the last *dequeued* packet to its projected end on
    // IAudioClock. Mixing its timestamp with the queue's newer packets adds a whole packet
    // of false lead under load. Position QPC and WASAPI capture times use 100 ns units.
    internal static double EstimateLead(long now, long arrival, ulong positionQpc,
        double playedSeconds, double endFrame)
    {
        if (arrival <= 0 || positionQpc == 0) return double.NaN;
        ulong reading = AudioClockEstimate.ToQpc(now);
        if (positionQpc > reading ? positionQpc - reading > 5 * TimeSpan.TicksPerMillisecond
            : reading - positionQpc > 50 * TimeSpan.TicksPerMillisecond)
            return double.NaN;
        double delta = ((long)positionQpc - (long)AudioClockEstimate.ToQpc(arrival)) / (double)TimeSpan.TicksPerSecond;
        return endFrame + (delta - playedSeconds) * CapturedPcm.SampleRate;
    }
}

// Reference-counted pooled stereo float packet produced once per shared non-48k sample rate
// when 2+ mirror sinks target the same rate at nominal ratio, eliminating duplicate FIR work.
internal sealed class SharedResampledPcm
{
    private readonly SharedResampledPcm?[]? _pool;
    private int _refs;
    private int _past, _pending;
    private double _position;
    internal float[] Buffer { get; private set; } = [];
    internal int SampleRate { get; private set; }
    internal int Frames { get; private set; }
    internal int InputFrames { get; private set; }
    internal CapturedPcm? Source { get; private set; }
    internal bool Silent { get; private set; }
    internal bool HasPriorInput { get; private set; }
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
        pkt.InputFrames = 0;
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

    internal void SetFrames(int frames, CapturedPcm input, StereoResampler filter, float[] ring, int head, int pending, bool hasPriorInput)
    {
        Frames = frames;
        InputFrames = input.Frames;
        HasPriorInput = hasPriorInput;
        // A silent input packet can still carry the previous packet's FIR tail.
        if (Silent) Silent = !Stereo.ContainsAnyExcept(0f);
        // The pooled suffix is not part of Stereo. It keeps just one FIR window,
        // allowing any sink to continue on the exact next sample without sharing state.
        var tail = Buffer.AsSpan(frames * 2);
        (_past, _position) = filter.SaveHistory(tail);
        _pending = pending;
        int first = Math.Min(pending * 2, ring.Length - head);
        ring.AsSpan(head, first).CopyTo(tail[(_past * 2)..]);
        ring.AsSpan(0, pending * 2 - first).CopyTo(tail[(_past * 2 + first)..]);
        // A recovering sink cannot play a shared FIR prefix containing expired
        // samples. Retain the original once for the group, never per destination.
        input.Retain();
        Source = input;
    }

    internal int Restore(StereoResampler filter, float[] ring)
    {
        var tail = Buffer.AsSpan(Frames * 2);
        filter.RestoreHistory(tail[..(_past * 2)], _position);
        tail.Slice(_past * 2, _pending * 2).CopyTo(ring);
        return _pending;
    }
    internal void Retain() => Interlocked.Increment(ref _refs);

    internal void Release()
    {
        if (Interlocked.Decrement(ref _refs) != 0) return;
        Source?.Release();
        Source = null;
        if (_pool != null)
        {
            for (int i = 0; i < _pool.Length; i++)
                if (Volatile.Read(ref _pool[i]) == null && Interlocked.CompareExchange(ref _pool[i], this, null) == null)
                    return;
        }
        ReturnBufferNow();
    }

    // Rent and ClosePool share the capture owner; final Release can race on any sink.
    // Fill every free slot with a tombstone so late packets go back to ArrayPool.
    private static readonly SharedResampledPcm Closed = new(null);
    internal static void ClosePool(SharedResampledPcm?[] pool)
    {
        for (int i = 0; i < pool.Length; i++)
            Interlocked.Exchange(ref pool[i], Closed)?.ReturnBufferNow();
    }

    private void ReturnBufferNow()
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
            // A delayed driver may coalesce more than our entire ring. Let the
            // normal per-sink queue handle it, and reset FIR history on re-entry.
            if (pcm.Frames > Ring.Length / 2 - Resampler.Lookahead)
            {
                LastGeneration = -1;
                return null;
            }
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
            var samples = pcm.Span;
            int first = Math.Min(samples.Length, Ring.Length - end);
            if (pcm.Silent)
            {
                Ring.AsSpan(end, first).Clear();
                Ring.AsSpan(0, samples.Length - first).Clear();
            }
            else
            {
                samples[..first].CopyTo(Ring.AsSpan(end, first));
                if (samples.Length > first)
                    samples[first..].CopyTo(Ring);
            }
            Frames += len;

            // Read stops at Frames - Lookahead. Allow one extra frame for rounding,
            // and reserve both halves of the filter window after the actual samples.
            int maxOut = Math.Max(1, (int)Math.Ceiling((Frames - Resampler.Lookahead) / NominalStep) + 1);
            var rented = SharedResampledPcm.Rent(Pool, SampleRate, maxOut + Resampler.Lookahead * 2, timing, pcm.Silent);
            int produced = Resampler.Read(Ring, Head, Frames, rented.Buffer.AsSpan(0, maxOut * 2), NominalStep, out int used);
            Head = (Head + used * 2) % Ring.Length;
            Frames -= used;
            if (produced <= 0)
            {
                rented.Release();
                return null;
            }
            rented.SetFrames(produced, pcm, Resampler, Ring, Head, Frames, continuous);
            return rented;
        }

        public void Dispose()
        {
            if (Ring.Length > 0)
            {
                ArrayPool<float>.Shared.Return(Ring);
                Ring = [];
            }
            SharedResampledPcm.ClosePool(Pool);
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

internal struct ShortPeriodRecoveryTracker
{
    internal const int BaseStableSeconds = 60;
    internal const int MaxBackoffSeconds = 900;
    internal const int ProbeConfirmSeconds = 120;

    private int _backoffLevel;
    private long _probeStartedMs;
    private long _stableSinceMs;

    internal readonly int BackoffLevel => _backoffLevel;
    internal readonly int RequiredStableSeconds =>
        Math.Min(MaxBackoffSeconds, BaseStableSeconds << Math.Min(4, _backoffLevel));

    internal void BeginProbe(long nowMs)
    {
        _probeStartedMs = nowMs;
        _stableSinceMs = 0;
    }

    internal void RecordDegraded(long nowMs)
    {
        if (_probeStartedMs != 0 && nowMs - _probeStartedMs < ProbeConfirmSeconds * 1000L)
            _backoffLevel = Math.Min(4, _backoffLevel + 1);
        _probeStartedMs = 0;
        _stableSinceMs = 0;
    }

    /// <summary>
    /// Advances stability tracking during healthy active audio playback.
    /// Returns true once <paramref name="periodStep"/> > 0 has remained underrun-free
    /// for at least <see cref="RequiredStableSeconds"/> and is ready to probe lower latency.
    /// </summary>
    internal bool ObserveHealthyPlayback(long nowMs, int periodStep)
    {
        if (_probeStartedMs != 0 && nowMs - _probeStartedMs >= ProbeConfirmSeconds * 1000L)
        {
            _probeStartedMs = 0;
            _backoffLevel = 0;
        }
        if (periodStep <= 0)
        {
            _stableSinceMs = 0;
            return false;
        }
        if (_stableSinceMs == 0)
        {
            _stableSinceMs = nowMs;
            return false;
        }
        return nowMs - _stableSinceMs >= RequiredStableSeconds * 1000L;
    }
}

internal sealed class DesktopMirrorPlayer : IDisposable
{
    private const int Rate = CapturedPcm.SampleRate, MuteBit = 1 << 9;
    private readonly CapturedPcmQueue _packets = new(Rate / 2);
    // Single capture producer, one render consumer. Keep queued duration in 48 kHz
    // input frames, including the unconsumed shared FIFO in the water level.
    private const int SharedPacketLimit = 12;
    private readonly Queue<SharedResampledPcm> _sharedFloatQueue = new(SharedPacketLimit);
    private int _sharedQueuedFrames;
    private int SharedQueuedFrames => Volatile.Read(ref _sharedQueuedFrames);
    private long _inputCutoff; // render-thread boundary for in-flight writers across recovery
    private readonly AutoResetEvent _wake = new(false);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly MirrorMeasurement _measurement;
    private readonly int _ownerPid;
    private readonly Thread _thread;
    private int _closed, _resuming, _wantInput = 1, _idle, _outputSampleRate, _acceptsSharedResample, _periodStep;
    private int _gain = MirrorGainState.DefaultMaximumVolumePercent;
    private long _lastService, _wakeAfter;
    private long _leadUpdated;
    private int _deviceLead, _groupLead;
    private long _written, _dropped, _inputDrops, _emptyAfterStart, _firstWrite, _signalFrames;
    private Exception? _failure;
    internal Exception? Failure => Volatile.Read(ref _failure);
    private string _endpointId = "";
    internal string EndpointId => Volatile.Read(ref _endpointId);
    internal int OutputSampleRate => Volatile.Read(ref _outputSampleRate);
    internal int PeriodStep => Volatile.Read(ref _periodStep);
    internal bool AcceptsSharedResample => Volatile.Read(ref _acceptsSharedResample) != 0 &&
        Volatile.Read(ref _closed) == 0 && _packets.Frames == 0;
    internal int DeliveryGain
    {
        get
        {
            int gain = Volatile.Read(ref _gain);
            return Volatile.Read(ref _closed) != 0 || Failure != null ? -1 : (gain & MuteBit) != 0 ? 0 : gain;
        }
    }
    internal event Action<Exception>? Failed;

    // Existing synchronous callers (including endpoint recovery) retain the
    // same startup deadline. A batch owns every player before awaiting it.
    internal DesktopMirrorPlayer(string? endpointId, MirrorMeasurement measurement, int ownerPid = 0)
        : this(endpointId, measurement, startOnly: false, ownerPid: ownerPid) { }

    internal static (DesktopMirrorPlayer Player, Task Ready) BeginOpen(
        string? endpointId, MirrorMeasurement measurement, CancellationToken token, int ownerPid = 0)
    {
        token.ThrowIfCancellationRequested();
        var player = new DesktopMirrorPlayer(endpointId, measurement, startOnly: true, ownerPid: ownerPid);
        try { return (player, player.WaitReady(token)); }
        catch { player.Dispose(); throw; }
    }

    private Task WaitReady(CancellationToken token) =>
        _ready.Task.WaitAsync(TimeSpan.FromSeconds(6), token);

    private DesktopMirrorPlayer(string? endpointId, MirrorMeasurement measurement, bool startOnly, int ownerPid = 0)
    {
        _measurement = measurement;
        _ownerPid = ownerPid;
        _thread = new Thread(() => Run(endpointId)) { IsBackground = true, Name = "SonicRoute mirror render" };
        _thread.SetApartmentState(ApartmentState.MTA);
        try { _thread.Start(); }
        catch { _wake.Dispose(); throw; }
        if (startOnly) return;
        try { WaitReady(default).GetAwaiter().GetResult(); }
        catch { Dispose(); throw; }
    }

    internal void SetGain(int volumePercent, bool muted) =>
        Volatile.Write(ref _gain, Math.Clamp(volumePercent, 0, MirrorGainState.MaximumSupportedVolumePercent)
            | (muted ? MuteBit : 0));

    internal MirrorSinkStatus Status() => new(EndpointId, Volatile.Read(ref _written),
        _packets.Dropped + Volatile.Read(ref _dropped) + Volatile.Read(ref _inputDrops), Volatile.Read(ref _emptyAfterStart),
        _measurement.Milliseconds(Volatile.Read(ref _firstWrite)), Volatile.Read(ref _signalFrames));

    internal int DeviceLeadAt(long now) =>
        now - Volatile.Read(ref _leadUpdated) < Stopwatch.Frequency && DeliveryGain > 0
            ? Volatile.Read(ref _deviceLead) : 0;

    internal void Write(CapturedPcm packet, int groupLead = 0, SharedResampledPcm? sharedResampled = null)
    {
        if (Volatile.Read(ref _closed) != 0) return;
        if (OutputSampleRate == 0) // recovery backoff: don't queue stale audio or wake the retry early
        {
            Interlocked.Add(ref _inputDrops, packet.Frames);
            return;
        }
        Volatile.Write(ref _groupLead, groupLead);
        int gain = Volatile.Read(ref _gain);
        bool muted = gain == 0 || (gain & MuteBit) != 0;
        if (Volatile.Read(ref _idle) != 0 && (muted || packet.Silent)) return;
        if (sharedResampled != null && sharedResampled.SampleRate == OutputSampleRate && AcceptsSharedResample)
        {
            lock (_sharedFloatQueue)
            {
                // Dispose/reopen may have drained the FIFO after the first check.
                if (Volatile.Read(ref _closed) != 0 || OutputSampleRate != sharedResampled.SampleRate) return;
                if (_sharedFloatQueue.Count == SharedPacketLimit) DropShared(DequeueSharedLocked());
                sharedResampled.Retain();
                _sharedFloatQueue.Enqueue(sharedResampled);
                Volatile.Write(ref _sharedQueuedFrames, _sharedQueuedFrames + sharedResampled.InputFrames);
            }
        }
        else
        {
            // Preserve already queued shared packets. The consumer finishes them in order
            // before taking this raw packet and returning to per-sink resampling.
            _packets.Write(packet);
        }
        if (Volatile.Read(ref _idle) != 0) Interlocked.Exchange(ref _idle, 0);
        bool waiting = Volatile.Read(ref _wantInput) != 0 && Interlocked.Exchange(ref _wantInput, 0) != 0;
        if (waiting || packet.Timing.Arrival - Volatile.Read(ref _lastService) > Volatile.Read(ref _wakeAfter))
            Signal();
    }

    private void DropShared(SharedResampledPcm item)
    {
        Interlocked.Add(ref _inputDrops, item.InputFrames);
        item.Release();
    }

    private SharedResampledPcm DequeueSharedLocked()
    {
        var item = _sharedFloatQueue.Dequeue();
        Volatile.Write(ref _sharedQueuedFrames, _sharedQueuedFrames - item.InputFrames);
        return item;
    }

    private SharedResampledPcm? TakeShared()
    {
        if (SharedQueuedFrames == 0) return null;
        lock (_sharedFloatQueue)
            return _sharedFloatQueue.Count == 0 ? null : DequeueSharedLocked();
    }

    private bool TrimShared(int keepFrames, long oldest)
    {
        bool dropped = false;
        lock (_sharedFloatQueue)
        {
            while (_sharedFloatQueue.TryPeek(out var item) &&
                (item.Timing.EarliestTime < oldest || _sharedQueuedFrames - item.InputFrames >= keepFrames))
            {
                DropShared(DequeueSharedLocked());
                dropped = true;
            }
        }
        return dropped;
    }

    private void DrainSharedFloatQueue()
    {
        lock (_sharedFloatQueue)
            while (_sharedFloatQueue.Count != 0) DequeueSharedLocked().Release();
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
            int retries = 0;
            int periodStep = 0; // Per-sink fallback ladder: 0 -> 3 ms, 1 -> 5 ms, 2 -> engine default.
            var recovery = new ShortPeriodRecoveryTracker();
            while (Volatile.Read(ref _closed) == 0)
            {
                long playbackStart = 0;
                try
                {
                    // A service restart can invalidate the enumerator as well as the stream.
                    using var endpoints = new Endpoints();
                    using var endpoint = requested == null ? endpoints.Default(Flow.Render, Role.Multimedia) : endpoints.Open(requested);
                    string endpointId = Endpoints.Id(endpoint);
                    Volatile.Write(ref _endpointId, endpointId);
                    int floorMs = periodStep switch { 0 => 3, 1 => 5, _ => SharedAudioBuffers.EngineDefault };
                    using var output = new PcmRender(endpoint, Guid.Empty, preferMix: true,
                        allowSurround: true, periodFloorMs: floorMs);
                    if (Volatile.Read(ref _closed) != 0) return;
                    Volatile.Write(ref _outputSampleRate, output.SampleRate);
                    Volatile.Write(ref _periodStep, periodStep);
                    AudioDiagnostics.ClearSinkFlag(_ownerPid, endpointId, AudioDiagnosticFlags.DeviceInExclusiveUse);
                    if (periodStep > 0)
                        AudioDiagnostics.ReportSinkFlag(_ownerPid, endpointId, AudioDiagnosticFlags.ShortPeriodDegraded, periodStep: periodStep);
                    else
                        AudioDiagnostics.ClearSinkFlag(_ownerPid, endpointId, AudioDiagnosticFlags.ShortPeriodDegraded);
                    using var clock = output.OpenClock();
                    bool canRecoverPeriod = periodStep > 0 && !SharedAudioBuffers.IsShortPeriodLoopbackKnownBroken(endpointId);
                    using var playback = new Playback(this, output, periodStep,
                        canRecoverPeriod ? recovery.RequiredStableSeconds : 0);
                    Volatile.Write(ref _wakeAfter, Math.Max(Stopwatch.Frequency / 100,
                        output.PeriodFrames * 2L * Stopwatch.Frequency / output.SampleRate));
                    if (Volatile.Read(ref _closed) != 0) return;
                    _ready.TrySetResult();
                    bool shortPeriod = output.Settings.NegotiatedPeriod && output.PeriodFrames * 100 < output.SampleRate;
                    using var priority = AudioThreadPriority.Enter(proAudio: shortPeriod);
                    playbackStart = Stopwatch.GetTimestamp();
                    playback.Run(clock);
                    long nowMs = Environment.TickCount64;
                    recovery.ObserveHealthyPlayback(nowMs, periodStep);
                    if (playback.NeedsLongerPeriod && periodStep < 2)
                    {
                        recovery.RecordDegraded(nowMs);
                        // A 3 ms floor can round up to e.g. 133 frames at 44.1 kHz.
                        periodStep = output.PeriodFrames * 200L < output.SampleRate ? 1 : 2;
                        Volatile.Write(ref _periodStep, periodStep);
                        AudioDiagnostics.ReportSinkFlag(_ownerPid, endpointId, AudioDiagnosticFlags.ShortPeriodDegraded, periodStep: periodStep);
                    }
                    else if (playback.ReadyForShorterPeriod && periodStep > 0 && Volatile.Read(ref _closed) == 0)
                    {
                        periodStep = Math.Max(0, periodStep - 1);
                        recovery.BeginProbe(nowMs);
                        Volatile.Write(ref _periodStep, periodStep);
                        if (periodStep == 0)
                            AudioDiagnostics.ClearSinkFlag(_ownerPid, endpointId, AudioDiagnosticFlags.ShortPeriodDegraded);
                        else
                            AudioDiagnostics.ReportSinkFlag(_ownerPid, endpointId, AudioDiagnosticFlags.ShortPeriodDegraded, periodStep: periodStep);
                    }
                }
                catch (COMException error) when (_ready.Task.IsCompletedSuccessfully && WasapiRecovery.CanReopenEndpoint(error))
                {
                    if (AudioDiagnostics.IsExclusiveUseHResult(error.HResult))
                        AudioDiagnostics.ReportSinkFlag(_ownerPid, string.IsNullOrEmpty(EndpointId) ? requested : EndpointId,
                            AudioDiagnosticFlags.DeviceInExclusiveUse, error.HResult);
                    // A stream can be invalidated before a device notification reaches us.
                    if (playbackStart != 0 && WasapiRecovery.CanReopen(error))
                        SharedAudioBuffers.InvalidateEndpoint(EndpointId);
                    // A failed activation can itself take seconds. It is not a healthy run.
                    if (playbackStart != 0 && Stopwatch.GetElapsedTime(playbackStart).TotalSeconds > 5) retries = 0;
                    if (++retries > 3) throw;
                    Volatile.Write(ref _acceptsSharedResample, 0);
                    Volatile.Write(ref _outputSampleRate, 0);
                    Volatile.Write(ref _leadUpdated, 0);
                    Volatile.Write(ref _idle, 0);
                    _inputCutoff = Stopwatch.GetTimestamp();
                    _packets.Trim(0, _inputCutoff);
                    TrimShared(0, _inputCutoff);
                    _wake.Reset();
                    if (Volatile.Read(ref _closed) == 0)
                        _wake.WaitOne(retries switch { 1 => 80, 2 => 250, _ => 600 });
                }
            }
        }
        catch (Exception error)
        {
            if (AudioDiagnostics.IsExclusiveUseError(error))
                AudioDiagnostics.ReportSinkFlag(_ownerPid, string.IsNullOrEmpty(EndpointId) ? requested : EndpointId,
                    AudioDiagnosticFlags.DeviceInExclusiveUse, error.HResult);
            Volatile.Write(ref _failure, error);
            // WaitAsync may already have detached on cancellation or timeout.
            // Observe the source task too, without changing the caller's exception.
            if (_ready.TrySetException(error)) _ = _ready.Task.Exception;
            else if (Volatile.Read(ref _closed) == 0) Failed?.Invoke(error);
        }
        finally
        {
            string activeEndpoint = EndpointId;
            if (!string.IsNullOrEmpty(activeEndpoint))
                AudioDiagnostics.ClearSinkFlag(_ownerPid, activeEndpoint, AudioDiagnosticFlags.ShortPeriodDegraded);
            WasapiRecovery.Resuming -= Resume;
            Interlocked.Exchange(ref _closed, 1);
            Volatile.Write(ref _acceptsSharedResample, 0);
            _packets.Dispose();
            DrainSharedFloatQueue();
            _wake.Dispose();
        }
    }

    // Revoke staged delivery immediately; disposal may first wait for another
    // endpoint. Never join a worker while the route's gain lock is held.
    internal void RequestStop()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        SetGain(0, true);
        _ready.TrySetCanceled();
        Volatile.Write(ref _acceptsSharedResample, 0);
        Signal();
    }

    private int _disposeStarted;
    public void Dispose()
    {
        RequestStop();
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0) return;
        _packets.Dispose();
        DrainSharedFloatQueue();
        if (_thread != Thread.CurrentThread) _thread.Join(350);
    }

    private sealed class Playback : IDisposable
    {
        private const int BaseMaximumFrames = Rate / 8;
        private readonly DesktopMirrorPlayer _sink;
        private readonly PcmRender _output;
        private readonly WaitHandle[] _wait;
        private readonly int _maxLead, _fadeFrames, _idleStopFrames;
        private readonly long _bufferTicks, _periodTicks, _recoveryThresholdTicks;
        private int _inputRate = Rate;
        private int _maximumFrames = BaseMaximumFrames;
        private int _periodIn;
        private long _lateWindow, _missWindow, _lastBufferEventTick, _lastPredictiveBump, _stableActiveStartTick;
        private long _emptyAtStableStart;
        private int _lateWakes, _shortageBurst;
        internal bool NeedsLongerPeriod { get; private set; }
        internal bool ReadyForShorterPeriod { get; private set; }
        private double _nominalStep;
        private StereoResampler _resampler;
        private float[] _ring = ArrayPool<float>.Shared.Rent(BaseMaximumFrames * 2);
        private readonly float[] _scratch;
        private AudioDrift _drift;
        private CapturedPcm? _current;
        private SharedResampledPcm? _sharedCurrent;
        private int _sharedOffset, _sharedTailFrames;
        private long _generation, _sequence, _lastArrival, _lastPass, _lastShortage, _primingSince, _pendingShortage;
        private long _openingUntil, _writtenAtReset, _startedAt;
        private int _syncFrames;
        private double _clockRate = 1d;
        private double _capJitterFrames, _renJitterFrames;
        private int _adaptiveMargin;
        private int _offset, _head, _frames, _packetFrames, _reserve, _fadeLeft, _silentFrames;
        private float _lastL, _lastR, _fromL, _fromR;
        private bool _resampling, _running, _starved, _wroteSinceEvent, _clockLocked, _syncEngaged, _ringSilent = true, _hadSignal;
        private int _lastWait = -1;

        internal Playback(DesktopMirrorPlayer sink, PcmRender output, int periodStep, int recoveryThresholdSeconds = 0)
        {
            (_sink, _output) = (sink, output);
            _recoveryThresholdTicks = periodStep > 0 && recoveryThresholdSeconds > 0
                ? recoveryThresholdSeconds * Stopwatch.Frequency : 0;
            _writtenAtReset = sink._written;
            Volatile.Write(ref sink._idle, 0);
            _wait = [sink._wake, output.BufferEvent];
            _nominalStep = _inputRate / (double)output.SampleRate;
            _maxLead = Math.Min(checked((int)output.Capacity), output.PeriodFrames * 2);
            _periodIn = Math.Max(1, (int)Math.Round(output.PeriodFrames * _nominalStep));
            _periodTicks = Math.Max(1, output.PeriodFrames * (long)Stopwatch.Frequency / output.SampleRate);
            if (periodStep < 2 && output.Settings.NegotiatedPeriod && !output.Settings.IsEngineDefault && _periodIn < _inputRate / 100)
                _bufferTicks = output.Capacity * Stopwatch.Frequency / output.SampleRate;
            _packetFrames = _periodIn;
            _fadeFrames = Math.Max(1, output.SampleRate / 1000);
            _idleStopFrames = Math.Max(output.PeriodFrames * 2, output.SampleRate / 2);
            _resampling = output.SampleRate != _inputRate;
            Volatile.Write(ref sink._acceptsSharedResample, _inputRate == Rate && _resampling ? 1 : 0);
            _resampler = new StereoResampler(_nominalStep);
            _scratch = ArrayPool<float>.Shared.Rent(Math.Max(_maxLead, _fadeFrames) * 2);

            // Lead includes this stream's scheduling phase and queue. A previous
            // stream must not steer other outputs before this clock is valid.
            Volatile.Write(ref sink._leadUpdated, 0);
        }

        private void SwitchInputRate(int newInputRate)
        {
            if (newInputRate <= 0 || newInputRate == _inputRate) return;
            _inputRate = newInputRate;
            _maximumFrames = Math.Max(BaseMaximumFrames, newInputRate / 8);
            if (_ring.Length < _maximumFrames * 2)
            {
                ArrayPool<float>.Shared.Return(_ring);
                _ring = ArrayPool<float>.Shared.Rent(_maximumFrames * 2);
            }
            _nominalStep = _inputRate / (double)_output.SampleRate;
            _periodIn = Math.Max(1, (int)Math.Round(_output.PeriodFrames * _nominalStep));
            _packetFrames = _periodIn;
            _resampler = new StereoResampler(_nominalStep);
            _resampling = _output.SampleRate != _inputRate;
            Volatile.Write(ref _sink._acceptsSharedResample, _inputRate == Rate && _resampling ? 1 : 0);
            _sink._dropped += _frames;
            _frames = _head = 0;
            _ringSilent = true;
            _capJitterFrames = 0;
            BreakContinuity();
        }

        private int SharedBufferedIn => _sharedCurrent == null ? 0
            : _sharedOffset == 0 ? _sharedCurrent.InputFrames
            : (int)Math.Round((_sharedCurrent.Frames - _sharedOffset) * _nominalStep);
        private int Buffered => _frames + (_current == null ? 0 : _current.Frames - _offset)
            + _sink._packets.Frames + SharedBufferedIn + _sink.SharedQueuedFrames;
        private int Lookahead => _resampling && _sharedCurrent == null ? _resampler.Lookahead : 0;

        // Keep full 2-period WASAPI double-buffer so 10 ms capture packets never split at
        // the render write boundary and bursty virtual drivers (e.g. Steam 11/19 ms) never stall.
        // Adaptive buffering instead governs software target margin, startup trim, and drift.
        private int EffectiveLead() => _maxLead;

        // An empty WASAPI buffer on an event is not itself a missed deadline. With
        // matched capture/render periods, the next packet can arrive just after
        // this wake and still cover the next engine tick. Protect the late, jittery,
        // resampled and mixed-period cases with the original reserve policy.
        private bool HasInputSlack(long now)
        {
            if (!_wroteSinceEvent || _resampling || _periodIn != _packetFrames || _lastArrival == 0)
                return false;
            long age = now - _lastArrival;
            if (age <= 0 || age > _periodTicks * 5 / 4) return false;
            double guard = Math.Max(_periodIn / 4d, _capJitterFrames + _renJitterFrames + _inputRate / 1000d);
            return age * (double)_inputRate / Stopwatch.Frequency > guard;
        }

        private void UpdateAdaptiveMargin()
        {
            // Zero static extra margin on smooth 10 ms streams (WASAPI 1-period double-buffer
            // already covers smooth phase); mixed short-period sinks (e.g. 3 ms render fed by
            // 10 ms capture) keep a small 2.5 ms phase floor so normal capture jitter never dries out.
            double jitterFloor = _periodIn < _packetFrames ? _inputRate * 0.0025 : 0d;
            double excessCap = Math.Max(0d, _capJitterFrames - _inputRate * 0.0012);
            double excessRen = Math.Max(0d, _renJitterFrames - _inputRate * 0.0008);
            double raw = 1.10 * excessCap + 1.25 * excessRen + jitterFloor;
            _adaptiveMargin = Math.Clamp((int)Math.Ceiling(raw), 0, _inputRate * 12 / 1000);
        }

        internal void Run(AudioClockReader? clock)
        {
            while (Volatile.Read(ref _sink._closed) == 0)
            {
                long now = Stopwatch.GetTimestamp();
                Volatile.Write(ref _sink._lastService, now);
                int cadence = Math.Max(_packetFrames, _periodIn);
                int keep = Math.Min(_maximumFrames, cadence * 2 + _adaptiveMargin + _reserve + _syncFrames + Lookahead);
                // Keep steady-state water level tight via targetFrames, while giving the emergency
                // overflow ceiling enough headroom (>= 65 ms) to absorb virtual-driver wake bursts
                // (e.g. Steam / Sonar) without destructive frame drops.
                int high = Math.Min(_maximumFrames, Math.Max(_inputRate * 65 / 1000, keep + cadence * 3));
                long oldest = now - Math.Max(Stopwatch.Frequency * 80 / 1000, high * 2L * Stopwatch.Frequency / _inputRate);
                bool resuming = Interlocked.Exchange(ref _sink._resuming, 0) != 0;

                // Track render wake jitter inline on BufferEvent wakes (zero polling).
                if (_running && _lastWait == 1 && !resuming)
                {
                    if (_lastBufferEventTick != 0)
                    {
                        long wakeDelta = now - _lastBufferEventTick;
                        if (wakeDelta > _periodTicks)
                        {
                            double excessFrames = Math.Min(_inputRate / 40d, (wakeDelta - _periodTicks) * (double)_inputRate / Stopwatch.Frequency);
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
                    (_sharedCurrent != null && _sharedCurrent.Timing.EarliestTime < oldest) ||
                    (_frames > 0 && _lastArrival < oldest))
                {
                    DropBuffered();
                    if (resuming)
                    {
                        _sink._inputCutoff = now;
                        _sink._packets.Trim(0, now);
                        _sink.TrimShared(0, now);
                    }
                    if (_running)
                    {
                        _output.StopAndReset();
                        _running = false;
                    }
                    ResetClock(clock);
                    _lastL = _lastR = 0;
                    _silentFrames = 0;
                    BreakContinuity();
                }
                _lastPass = now;
                bool overflow = Buffered > high;
                if (overflow || (_sink._packets.Frames > 0 && _sink._packets.Trim(int.MaxValue, oldest)) ||
                    (_sink.SharedQueuedFrames > 0 && _sink.TrimShared(int.MaxValue, oldest)))
                {
                    DropBuffered();
                    _sink._packets.Trim(keep, oldest);
                    // A raw handoff follows all pending shared packets. Keep the newest audio.
                    if (_sink.SharedQueuedFrames > 0) _sink.TrimShared(Math.Max(0, keep - _sink._packets.Frames), oldest);
                    if (overflow && _lateWakes >= 6 && now - _lateWindow <= Stopwatch.Frequency * 3 / 2)
                    {
                        NeedsLongerPeriod = true;
                        return;
                    }
                    _stableActiveStartTick = 0;
                    BreakContinuity();
                }
                if (!_running && _frames == 0)
                {
                    int gainState = Volatile.Read(ref _sink._gain);
                    bool muted = gainState == 0 || (gainState & MuteBit) != 0;
                    if (_sharedCurrent != null && (muted || _sharedCurrent.Silent))
                        ReleaseSharedPacket();
                    if (_current != null && (muted || IsPacketSilent(_current, _offset)))
                        ReleasePacket();
                    while (_sharedCurrent == null && _current == null)
                    {
                        TakePacket();
                        if (_sharedCurrent == null && _current == null) break;
                        if (_sharedCurrent != null && (muted || _sharedCurrent.Silent))
                            ReleaseSharedPacket();
                        else if (_current != null && (muted || IsPacketSilent(_current, _offset)))
                            ReleasePacket();
                        else break;
                    }
                    if (_sharedCurrent == null && _current == null)
                    {
                        _generation = 0;
                        _sequence = 0;
                        _lastArrival = 0;
                        _primingSince = 0;
                        _silentFrames = 0;
                        _openingUntil = 0;
                        _sharedTailFrames = 0;
                        WaitForIdleInput();
                        continue;
                    }
                }
                else
                {
                    TakePacket();
                }
                UpdateAdaptiveMargin();
                int padding = _running ? (int)_output.Padding : 0;
                long freshTicks = Math.Max(Stopwatch.Frequency * 3 / 100,
                    cadence * 3L * Stopwatch.Frequency / _inputRate);
                bool fresh = _current != null || _sharedCurrent != null || (_lastArrival != 0 && now - _lastArrival < freshTicks);

                // Stepped short-period stall fallback (3 -> 5 ms -> default) on genuine persistent hardware dryout bursts.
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
                    // FIR lookahead is not playable by itself; an empty engine tick with
                    // only the filter tail is upstream starvation, not a missed render write.
                    if (padding == 0 && !_wroteSinceEvent && Buffered > Lookahead && fresh && !_starved && now > _openingUntil && _bufferTicks != 0)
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
                        padding == 0 && Buffered == 0 && !HasInputSlack(now) &&
                        now - _lastPredictiveBump > Stopwatch.Frequency / 2)
                    {
                        int bump = Math.Max(_inputRate / 800, _periodIn / 4); // ~1.25-2.5 ms
                        int ceiling = Math.Max(_inputRate / 40, cadence);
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
                    WaitForIdleInput();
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
                    if (now - _primingSince < Math.Max(_periodIn, _reserve) * (long)Stopwatch.Frequency / _inputRate)
                    {
                        WaitForInput(Math.Clamp(_periodIn * 1000 / _inputRate, 2, 40), priming: true);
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
                if (_running && !_hadSignal && _clockLocked && _syncFrames > _inputRate / 400 && writable > 0)
                {
                    if (IsOutputSilent())
                    {
                        int currentWater = Math.Max(0, Buffered - Lookahead)
                            + Math.Max(0, (int)Math.Round((padding - _output.PeriodFrames) * _nominalStep));
                        int wantWater = _adaptiveMargin + _reserve + _syncFrames;
                        int deficitIn = wantWater - currentWater;
                        if (deficitIn > _inputRate / 500)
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
                bool nativeMatch = _output.SampleRate == _inputRate;
                if (!nativeMatch || Math.Abs(correction - 1d) > 0.00015)
                    _resampling = true;
                // Advertise whether this sink can consume route-shared nominal-rate resampled audio (48 kHz input only).
                bool canUseShared = _inputRate == Rate && _output.SampleRate != Rate && Math.Abs(correction - 1d) <= 0.00015 &&
                    _syncFrames == 0 && _frames == 0 && _current == null && _sink._packets.Frames == 0;
                Volatile.Write(ref _sink._acceptsSharedResample, canUseShared ? 1 : 0);

                int sent = writable == 0 ? 0 : Fill(writable, _resampling ? correction : 1d);
                if (sent > 0 || silentAligned > 0)
                {
                    _starved = false;
                    _wroteSinceEvent = true;
                    if (!_running)
                    {
                        // A blocking first submit can outlive a revoked route.
                        if (Volatile.Read(ref _sink._closed) != 0) return;
                        _output.Start();
                        _running = true;
                        _startedAt = now;
                    }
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
                        _silentFrames = 0;
                        BreakContinuity();
                    }
                }
                if (_running && _silentFrames >= _idleStopFrames && _fadeLeft == 0 && _lastL == 0f && _lastR == 0f)
                {
                    StopToIdle(clock);
                    continue;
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
                    bool skipDrift = nativeMatch && !_resampling && _syncFrames == 0 &&
                        Math.Abs(clockRatio - 1d) < 0.0001 && Math.Abs(queued - targetFrames) < _inputRate * 0.0015;
                    if (!skipDrift)
                    {
                        bool fastConverge = (_syncFrames > 0 || queued > targetFrames + _inputRate * 0.004) &&
                            _startedAt != 0 && now - _startedAt < 4 * Stopwatch.Frequency;
                        _drift.Observe(now, queued / _inputRate, targetFrames / _inputRate, clockRatio,
                            integrate: _syncFrames == 0 && (_adaptiveMargin > 0 || _reserve > 0 || _periodIn < _packetFrames),
                            fastConverge: fastConverge);
                    }
                }
                if (_reserve > 0 && now - _lastShortage > 8 * Stopwatch.Frequency)
                {
                    _reserve = Math.Max(0, _reserve - Math.Max(1, _periodIn / 8));
                    _lastShortage = now;
                }
                // Short-period latency recovery probe: after sustained underrun-free active playback
                // (e.g. 60s with backoff on failed probes), safely try stepping back to a lower latency tier.
                if (_recoveryThresholdTicks != 0)
                {
                    long curEmpty = Volatile.Read(ref _sink._emptyAfterStart);
                    if (_running && _hadSignal && !_starved && !lateWake && _silentFrames == 0 && _reserve == 0)
                    {
                        if (_stableActiveStartTick == 0 || curEmpty != _emptyAtStableStart)
                        {
                            _stableActiveStartTick = now;
                            _emptyAtStableStart = curEmpty;
                        }
                        else if (now - _stableActiveStartTick >= _recoveryThresholdTicks)
                        {
                            ReadyForShorterPeriod = true;
                            return;
                        }
                    }
                    else
                    {
                        _stableActiveStartTick = 0;
                    }
                }
                if (_running)
                {
                    bool needsInput = padding < _output.PeriodFrames;
                    Interlocked.Exchange(ref _sink._wantInput, needsInput ? 1 : 0);
                    if (needsInput && (_sink._packets.Frames != 0 || _sink.SharedQueuedFrames != 0)) continue;
                    _lastWait = WaitHandle.WaitAny(_wait);
                }
                else if (sent == 0)
                    WaitForInput(Buffered > 0 ? Math.Clamp(_periodIn * 1000 / _inputRate, 2, 40) : Timeout.Infinite);
            }
        }

        private static bool IsPacketSilent(CapturedPcm packet, int offset) =>
            packet.Silent || ProcessLoopbackSupport.IsFloatSilent(packet.Span[(offset * 2)..]);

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
            Volatile.Write(ref _sink._leadUpdated, 0);
            _syncFrames = 0;
            _syncEngaged = false;
        }

        private void UpdateSync(long now, double playedSeconds, ulong positionQpc, double queued)
        {
            // Only include input represented by _lastArrival; later packets are still in the
            // producer queues. Express lead in canonical 48 kHz frames for MirrorSyncPlanner.
            int pending = _frames + (_current == null ? 0 : _current.Frames - _offset) + SharedBufferedIn;
            double canonicalOutScale = Rate / (double)_output.SampleRate;
            double canonicalInScale = Rate / (double)_inputRate;
            double endFrame48k = (_sink._written - _writtenAtReset) * canonicalOutScale
                + Math.Max(0, pending - Lookahead) * canonicalInScale;
            double totalDelay = MirrorSyncPlanner.EstimateLead(now, _lastArrival, positionQpc, playedSeconds, endFrame48k);
            if (!double.IsFinite(totalDelay) || totalDelay < -_periodIn * canonicalInScale || totalDelay > BaseMaximumFrames * 2) return;

            // Subtract ONLY this sink's currently realized sync delay so compensating a faster
            // sink never pushes the cluster target upward (zero compensation ratcheting).
            double realizedSync = _syncFrames > 0
                ? Math.Min(_syncFrames, Math.Max(0, queued - _adaptiveMargin - _reserve)) * canonicalInScale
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

            int groupLead = Volatile.Read(ref _sink._groupLead);
            UpdateSyncTarget(groupLead - lead);
        }

        private void UpdateSyncTarget(int difference48k)
        {
            int maxSpread = MirrorSyncPlanner.MaxSyncClusterSpreadFrames;
            if (maxSpread <= 0)
            {
                _syncEngaged = false;
                _syncFrames = 0;
                return;
            }

            // Hysteresis deadband prevents needless intervention on naturally-synced devices.
            if (!_syncEngaged)
            {
                if (difference48k > Rate / 400) _syncEngaged = true; // > 2.5 ms
            }
            else if (difference48k < Rate / 800) _syncEngaged = false; // < 1.25 ms

            int sync48k = _syncEngaged
                ? Math.Min(maxSpread, Math.Max(0, difference48k))
                : 0;
            _syncFrames = sync48k == 0 ? 0 : (int)Math.Round(sync48k * (_inputRate / (double)Rate));
        }

        private void AlignOpening(int padding)
        {
            int target = Math.Max(_periodIn, _packetFrames) + _adaptiveMargin + _reserve + _syncFrames + Lookahead
                + (_periodIn < _packetFrames ? _periodIn : 0);
            int surplus = Buffered + (int)Math.Round(padding * _nominalStep) - target;
            while (_current != null)
            {
                if (!IsPacketSilent(_current, _offset))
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
            if (Volatile.Read(ref _sink._closed) == 0 && (priming || (_sink._packets.Frames == 0 && _sink.SharedQueuedFrames == 0)))
                _sink._wake.WaitOne(timeout);
        }

        private void WaitForIdleInput()
        {
            Volatile.Write(ref _sink._acceptsSharedResample, 0);
            _lastPass = 0;
            Interlocked.Exchange(ref _sink._idle, 1);
            Interlocked.Exchange(ref _sink._wantInput, 1);
            if (Volatile.Read(ref _sink._closed) != 0) return;
            if (_sink._packets.Frames != 0 || _sink.SharedQueuedFrames != 0)
            {
                Interlocked.Exchange(ref _sink._idle, 0);
                return;
            }
            _sink._wake.WaitOne(Timeout.Infinite);
        }

        private void StopToIdle(AudioClockReader? clock)
        {
            // All buffered frames after sustained silence are silent; discard without counting drops.
            _stableActiveStartTick = 0;
            Volatile.Write(ref _sink._acceptsSharedResample, 0);
            _frames = _head = 0;
            _ringSilent = true;
            _sharedTailFrames = 0;
            ReleasePacket();
            ReleaseSharedPacket();
            _output.StopAndReset();
            _running = false;
            ResetClock(clock);
            ClearFade();
            _resampler.Reset();
            _drift = default;
            _resampling = _output.SampleRate != _inputRate;
            _generation = 0;
            _sequence = 0;
            _lastArrival = 0;
            _lastPass = 0;
            _openingUntil = 0;
            _primingSince = 0;
            _pendingShortage = 0;
            _silentFrames = 0;
            _starved = false;
        }

        private static bool IsFloatSilent(ReadOnlySpan<float> samples) =>
            ProcessLoopbackSupport.IsFloatSilent(samples);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float ApplyGainSingle(float sample, float gain) =>
            gain > 1f ? ProcessLoopbackSupport.SoftLimitSample(sample * gain) : Math.Clamp(sample * gain, -1f, 1f);

        private int PacketLimit => Math.Min(_maximumFrames, Math.Max(_packetFrames, _periodIn) * 2
            + _adaptiveMargin + _reserve + _syncFrames + Lookahead);

        private void TakePacket()
        {
            if (_sharedCurrent != null || _current != null) return;
            // Snapshot raw availability first: the producer publishes shared packets before
            // the raw fallback. Close the handoff gate before removing the last raw packet.
            bool rawWaiting = _sink._packets.Frames != 0;
            if (rawWaiting && _output.SampleRate != _inputRate) Volatile.Write(ref _sink._acceptsSharedResample, 0);
            while (_sink.TakeShared() is { } shared)
            {
                if (shared.SampleRate != _output.SampleRate || shared.Timing.EarliestTime < _sink._inputCutoff)
                {
                    _sink.DropShared(shared);
                    continue;
                }
                // The first surviving packet can contain FIR history from a rejected
                // predecessor. Re-filter its own source locally, including any following
                // queued shares. A normal mid-stream join still uses the warm shared FIR.
                // A new capture can restart sequence numbers. Its first accepted
                // packet is clean only if the producer also started a fresh window.
                bool skipped = _generation == 0 ? Volatile.Read(ref _sink._inputDrops) != 0
                    : shared.Timing.Generation == _generation ? shared.Timing.Sequence != _sequence + 1
                    : shared.HasPriorInput;
                // AlignOpening may have discarded the entire private prefix.
                // Dequeuing it advanced the sequence, but no shared FIR was rendered.
                bool missingWindow = _sharedTailFrames == 0 && _generation != 0 && shared.HasPriorInput;
                bool cold = _frames != 0 || skipped || missingWindow || _lastArrival < _sink._inputCutoff || _fadeLeft > 0;
                _sharedCurrent = shared;
                _sharedOffset = 0;
                TrackArrival(shared.Timing, shared.InputFrames, Rate);
                int excess = shared.InputFrames - PacketLimit;
                if (cold || excess > 0)
                {
                    Volatile.Write(ref _sink._acceptsSharedResample, 0);
                    _current = shared.Source!;
                    _current.Retain();
                    ReleaseSharedPacket();
                    _offset = Math.Max(0, excess);
                    if (_offset != 0) { _sink._dropped += _offset; BreakContinuity(); }
                }
                return;
            }
            if (!rawWaiting) return;
            while ((_current = _sink._packets.Take()) != null && _current.Timing.EarliestTime < _sink._inputCutoff)
            {
                _sink._dropped += _current.Frames;
                ReleasePacket();
            }
            if (_current == null) return;
            TrackArrival(_current.Timing, _current.Frames, _current.SampleRateHz);
            _offset = Math.Max(0, _current.Frames - PacketLimit);
            _sink._dropped += _offset;
            if (_offset != 0) BreakContinuity();
        }

        private void TrackArrival(CaptureTiming timing, int packetFramesIn, int sampleRateHz)
        {
            if (sampleRateHz > 0 && sampleRateHz != _inputRate)
                SwitchInputRate(sampleRateHz);
            bool continuous = _generation == timing.Generation && timing.Sequence == _sequence + 1;
            // A stopped sink reopening after a capture epoch break has no old packet
            // deadline to protect. Keep learned safety margins for short gaps and live streams.
            if (!_running && _lastArrival != 0 && timing.Generation != _generation &&
                timing.Arrival - _lastArrival > Stopwatch.Frequency / 5)
            {
                _reserve = 0;
                _capJitterFrames = _renJitterFrames = 0;
                _openingUntil = _primingSince = _pendingShortage = 0;
                _lastShortage = _lastPredictiveBump = 0;
                _resampling = _output.SampleRate != _inputRate;
            }
            if (_generation != 0 && !continuous)
            {
                _sink._dropped += _frames;
                _frames = _head = 0;
                _ringSilent = true;
                BreakContinuity();
            }
            else if (continuous && _lastArrival != 0 && timing.Arrival >= _lastArrival)
            {
                double actualFrames = (timing.Arrival - _lastArrival) * (double)_inputRate / Stopwatch.Frequency;
                double jitter = Math.Min(_inputRate / 25d, Math.Abs(actualFrames - _packetFrames));
                _capJitterFrames = jitter > _capJitterFrames
                    ? _capJitterFrames + 0.35 * (jitter - _capJitterFrames)
                    : _capJitterFrames + 0.015 * (jitter - _capJitterFrames);
            }
            if (_pendingShortage != 0)
            {
                if (continuous && timing.Arrival - _lastArrival < Stopwatch.Frequency / 12
                    && _pendingShortage - _lastShortage > Stopwatch.Frequency / 2)
                {
                    int ceiling = Math.Max(_inputRate / 40, Math.Max(_packetFrames, _periodIn));
                    _reserve = Math.Min(ceiling, _reserve + Math.Max(1, _periodIn / 2));
                    _lastShortage = _pendingShortage;
                }
                _pendingShortage = 0;
            }
            (_generation, _sequence, _lastArrival, _clockRate) = (timing.Generation, timing.Sequence, timing.Arrival, timing.ClockRate);
            _packetFrames = Math.Clamp(packetFramesIn, 1, _inputRate / 20);
        }

        private int Fill(int frames, double correction)
        {
            int gainState = Volatile.Read(ref _sink._gain);
            float gain = (gainState & MuteBit) != 0 ? 0 : gainState / 100f;

            // Fast multi-sink shared-resampling zero-FIR path.
            int sharedSent = 0;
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
                        _silentFrames = Math.Min(_idleStopFrames, _silentFrames + take);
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
                        else if (IsFloatSilent(slice))
                        {
                            _output.WriteSilence(take);
                            _lastL = _lastR = 0;
                            _silentFrames = Math.Min(_idleStopFrames, _silentFrames + take);
                            Count(take, false);
                        }
                        else
                        {
                            _output.WriteFloat(slice, gain);
                            _lastL = ApplyGainSingle(slice[^2], gain);
                            _lastR = ApplyGainSingle(slice[^1], gain);
                            _silentFrames = 0;
                            if (!_hadSignal) _hadSignal = true;
                            Count(take, _sink._measurement.Enabled && slice.ContainsAnyExcept(0f));
                        }
                    }
                    _sharedOffset += take;
                    rem -= take;
                    if (_sharedOffset < _sharedCurrent.Frames) break;
                    _sharedTailFrames = _sharedCurrent.Restore(_resampler, _ring);
                    ReleaseSharedPacket();
                    TakePacket();
                }
                sharedSent = frames - rem;
                if (rem == 0 || _current == null) return sharedSent;
                frames = rem; // A queued raw packet can finish this same render request.
            }

            if (_resampling)
            {
                // Do not expose the dormant lookahead as queued raw audio. A following
                // shared packet supersedes it; only a contiguous raw packet resumes it.
                if (_current != null && _sharedTailFrames != 0)
                {
                    _head = 0;
                    _frames = _sharedTailFrames;
                    _sharedTailFrames = 0;
                    _ringSilent = !_ring.AsSpan(0, _frames * 2).ContainsAnyExcept(0f);
                }
                for (int count = 0; count < 32 && _current != null && _resampling; count++)
                {
                    Append(_current, _offset);
                    ReleasePacket();
                    TakePacket();
                }
                Span<float> target = _scratch.AsSpan(0, frames * 2);
                int sent = _resampler.Read(_ring, _head, _frames, target, _nominalStep * correction, out int used);
                // A failed GetBuffer/ReleaseBuffer leaves this input unsubmitted.
                if (sent > 0) Emit(target[..(sent * 2)], gain);
                _head = (_head + used * 2) % _ring.Length;
                _frames -= used;
                if (_frames == 0) _ringSilent = true;
                return sharedSent + sent;
            }

            int remaining = frames;
            while (remaining > 0 && _current != null && !_resampling)
            {
                int take = Math.Min(remaining, _current.Frames - _offset);
                var source = _current.Span.Slice(_offset * 2, take * 2);
                if (_fadeLeft > 0)
                {
                    Span<float> target = _scratch.AsSpan(0, source.Length);
                    source.CopyTo(target);
                    Emit(target, gain);
                }
                else
                {
                    bool silent = gain == 0f || _current.Silent || IsFloatSilent(source);
                    if (silent)
                    {
                        _output.WriteSilence(take);
                        _silentFrames = Math.Min(_idleStopFrames, _silentFrames + take);
                    }
                    else
                    {
                        _output.WriteFloat(source, gain);
                        _silentFrames = 0;
                        if (!_hadSignal) _hadSignal = true;
                    }
                    _lastL = silent ? 0f : ApplyGainSingle(source[^2], gain);
                    _lastR = silent ? 0f : ApplyGainSingle(source[^1], gain);
                    Count(take, _sink._measurement.Enabled && !silent && source.ContainsAnyExcept(0f));
                }
                _offset += take;
                remaining -= take;
                if (_offset != _current.Frames) break;
                ReleasePacket();
                TakePacket();
            }
            return sharedSent + (frames - remaining);
        }

        private void Append(CapturedPcm packet, int offset)
        {
            int length = packet.Frames - offset;
            int drop = Math.Max(0, _frames + length - _maximumFrames);
            if (drop > 0)
            {
                // A coalesced packet can exceed the whole ring. Discard its oldest
                // prefix only after accounting for frames already in the ring.
                int buffered = Math.Min(drop, _frames);
                _head = (_head + buffered * 2) % _ring.Length;
                _frames -= buffered;
                offset += drop - buffered;
                length -= drop - buffered;
                _sink._dropped += drop;
                BreakContinuity();
            }
            int end = (_head + _frames * 2) % _ring.Length;
            if (_frames == 0) _ringSilent = true;
            int first = Math.Min(length * 2, _ring.Length - end);
            if (IsPacketSilent(packet, offset))
            {
                _ring.AsSpan(end, first).Clear();
                _ring.AsSpan(0, length * 2 - first).Clear();
            }
            else
            {
                _ringSilent = false;
                _hadSignal = true;
                var samples = packet.Span[(offset * 2)..];
                samples[..first].CopyTo(_ring.AsSpan(end, first));
                if (samples.Length > first) samples[first..].CopyTo(_ring);
            }
            _frames += length;
        }

        private void Emit(Span<float> samples, float gain)
        {
            int frames = samples.Length / 2;
            if (gain == 0f)
            {
                ClearFade();
                _output.WriteSilence(frames);
                _silentFrames = Math.Min(_idleStopFrames, _silentFrames + frames);
                Count(frames, false);
                return;
            }
            if (_fadeLeft == 0 && IsFloatSilent(samples))
            {
                _output.WriteSilence(frames);
                _lastL = _lastR = 0;
                _silentFrames = Math.Min(_idleStopFrames, _silentFrames + frames);
                Count(frames, false);
                return;
            }
            if (_fadeLeft == 0)
            {
                // Single-pass fused gain + soft-limit/clamp + channel expansion directly inside PcmRender.WriteFloat.
                _output.WriteFloat(samples, gain);
                _lastL = ApplyGainSingle(samples[^2], gain);
                _lastR = ApplyGainSingle(samples[^1], gain);
            }
            else
            {
                for (int i = 0; i < samples.Length; i += 2)
                {
                    float mix = _fadeLeft > 0 ? --_fadeLeft / (float)_fadeFrames : 0;
                    float l = ApplyGainSingle(samples[i], gain);
                    float r = ApplyGainSingle(samples[i + 1], gain);
                    samples[i] = Math.Clamp(l * (1 - mix) + _fromL * mix, -1f, 1f);
                    samples[i + 1] = Math.Clamp(r * (1 - mix) + _fromR * mix, -1f, 1f);
                }
                _output.WriteFloat(samples, 1f);
                (_lastL, _lastR) = (samples[^2], samples[^1]);
            }
            _silentFrames = 0;
            Count(frames, _sink._measurement.Enabled && samples.ContainsAnyExcept(0f));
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
            _sharedTailFrames = 0;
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
            _sink._dropped += _frames + SharedBufferedIn + (_current == null ? 0 : _current.Frames - _offset);
            _frames = _head = 0;
            _ringSilent = true;
            ReleasePacket();
            ReleaseSharedPacket();
        }

        public void Dispose()
        {
            Volatile.Write(ref _sink._leadUpdated, 0); // Never publish a retired clock while a replacement opens.
            // During an endpoint reopen or period downgrade the queued packets have
            // their own accounting. Only the private, unsubmitted input is lost here.
            if (Volatile.Read(ref _sink._closed) == 0)
            {
                if (!_running && _resampling && _head == 0 && _sink._written == _writtenAtReset)
                    _frames = Math.Max(0, _frames - _resampler.Lookahead); // startup zero seed
                DropBuffered();
            }
            else
            {
                ReleasePacket();
                ReleaseSharedPacket();
            }
            ArrayPool<float>.Shared.Return(_ring);
            ArrayPool<float>.Shared.Return(_scratch);
        }
    }
}
