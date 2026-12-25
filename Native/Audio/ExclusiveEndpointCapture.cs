using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Intrinsics;

namespace SonicRoute.Native.Audio;

internal enum CaptureIsolationMode
{
    // Production default for per-app mirroring: strictly uses Windows VAD\Process_Loopback
    // (PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE). Async COM session notifications
    // cannot guarantee zero-leakage per-app isolation against foreign apps, system sounds,
    // cross-process brokers, or virtual routing chains.
    StrictProcessIsolation = 0,

    // Opt-in ONLY for scenarios that explicitly permit endpoint-level mixed capture.
    // Uses event-driven native WASAPI endpoint loopback (~20 ms) with hardened guards and
    // sample-aligned unified-timeline handoff to/from Process Loopback.
    AllowEndpointMixedCapture = 1
}

internal enum CaptureActivePath : byte
{
    StrictProcess = 0,
    EndpointLoopback = 1,
    ProcessFallback = 2
}

internal enum EndpointFallbackReason : byte
{
    None = 0,
    ConfigDisabled = 1,
    TargetNotActive = 2,
    ForeignSession = 3,
    SystemSound = 4,
    TargetMultiEndpoint = 5,
    SinkConflict = 6,
    ShortPeriodBroken = 7,
    FormatUnsupported = 8,
    IncompleteEnumeration = 9,
    TopologyChanged = 10,
    StartupSilentTimeout = 11,
    AlignmentFailed = 12,
    ComError = 13
}

internal readonly record struct CaptureTelemetrySnapshot(
    CaptureActivePath ActivePath,
    EndpointFallbackReason LastFallbackReason,
    string? SourceEndpointId,
    int SourceSampleRate,
    bool NativeRatePassthrough,
    long EndpointSwitches,
    long AlignedHandoffs,
    long SilentHandoffs,
    long UnalignedFallbacks,
    long PacedOverflowEvents,
    long PacedOverflowFrames);

internal sealed class AppCaptureController
{
    private Action? _onSinksChanged;
    private Action? _onRequestFallback;
    private Action? _onRequestUpgrade;
    private Func<CaptureTelemetrySnapshot>? _readTelemetry;
    internal void Attach(Action? onSinksChanged, Action? onRequestFallback = null, Action? onRequestUpgrade = null)
    {
        Volatile.Write(ref _onSinksChanged, onSinksChanged);
        Volatile.Write(ref _onRequestFallback, onRequestFallback);
        Volatile.Write(ref _onRequestUpgrade, onRequestUpgrade);
    }
    internal void SetTelemetryReader(Func<CaptureTelemetrySnapshot>? reader) =>
        Volatile.Write(ref _readTelemetry, reader);
    internal CaptureTelemetrySnapshot? ReadTelemetry() =>
        Volatile.Read(ref _readTelemetry)?.Invoke();
    internal void NotifySinksChanged() => Volatile.Read(ref _onSinksChanged)?.Invoke();
    internal void RequestFallbackToProcess() => Volatile.Read(ref _onRequestFallback)?.Invoke();
    internal void RequestUpgradeToEndpoint() => Volatile.Read(ref _onRequestUpgrade)?.Invoke();
}

internal readonly record struct CaptureStartInfo(bool EventDriven, bool ExclusiveEndpoint, string? EndpointId);

// Sample-aligned unified audio timeline across capture path transitions (Endpoint Loopback <->
// Process Loopback). Maintains a small 140 ms stereo history and monotonic (generation, sequence)
// cursor so switching paths trims duplicate overlap frames and crossfades smoothly without
// forcing DesktopMirrorPlayer to drop buffers or replay audio.
internal sealed class CaptureTimelineBridge : IDisposable
{
    private const int Rate = CapturedPcm.SampleRate;
    private const int HistoryFrames = Rate * 140 / 1000; // 6,720 frames (140 ms)
    private const int AnchorFrames = 192;                // 4.0 ms correlation anchor
    private const int AnchorSplitFrames = 64;            // 1/3 exact Cauchy-Schwarz pruning prefix
    private const int CrossfadeFrames = 96;              // 2.0 ms boundary crossfade
    private const int MaxSearchFrames = Rate * 160 / 1000;
    private const float QuietTrimThreshold = 1.0e-3f;    // -60 dBFS quiet-gap trim ceiling
    private const int MinQuietTrimRunFrames = 192;       // 4.0 ms continuous quiet floor
    private static long _nextBridgeGeneration = 2_000_000;

    internal enum AnchorChannelMode : byte { MonoSum = 0, Left = 1, Right = 2 }

    private readonly CapturedPcmPool _pool = new();
    private float[]? _history = ArrayPool<float>.Shared.Rent(HistoryFrames * 2);
    private int _historyHead, _historyCount;
    private long _generation = Interlocked.Increment(ref _nextBridgeGeneration);
    private long _sequence;
    private long _lastUpstreamGeneration;
    private int _lastSampleRate;
    private long _lastEmitTick;

    // Pending handoff alignment state (active only during a path switch, zero steady-state cost)
    private bool _aligning;
    private bool _hasTailAnchor;
    private int _exactSkipRemaining;
    private long _handoffStartTick;
    private float[]? _anchor;
    private float[]? _anchorMono;
    private float[]? _winMono;
    private double _anchorNorm;
    private AnchorChannelMode _anchorChannel;
    private AnchorChannelMode _winChannel;
    private float[]? _stage;
    private int _stageFrames;
    private float[]? _paced;
    private int _pacedHead, _pacedFrames;
    private double _pacedFrac;
    private int _fadeRemaining;
    private bool _fadeOutPending;
    private float _fadePrevL, _fadePrevR;
    private int _pacedOverflowLogged;

    internal long AlignedHandoffs { get; private set; }
    internal long SilentHandoffs { get; private set; }
    internal long SkippedDuplicateFrames { get; private set; }
    internal long SkippedSilentFrames { get; private set; }
    internal long UnalignedFallbacks { get; private set; }
    internal long PacedOverflowEvents { get; private set; }
    internal long PacedOverflowFrames { get; private set; }
    internal long SteadyStateZeroCopyPackets { get; private set; }
    internal int PacedCapacityFrames => (_paced?.Length ?? 0) / 2;
    internal bool HasPendingTransition => _aligning || _pacedFrames > 0 || _fadeRemaining > 0;

    internal void BeginHandoff(bool toHigherLatency)
    {
        _aligning = true;
        _hasTailAnchor = false;
        _exactSkipRemaining = -1;
        _handoffStartTick = Stopwatch.GetTimestamp();
        _stageFrames = 0;
        _pacedHead = _pacedFrames = 0;
        _pacedFrac = 0;
        _fadeRemaining = 0;
        _fadeOutPending = toHigherLatency;
        _lastUpstreamGeneration = 0;

        if (_history == null || _historyCount < AnchorFrames || _lastSampleRate != Rate)
        {
            _exactSkipRemaining = 0;
            return;
        }

        _anchor ??= ArrayPool<float>.Shared.Rent(AnchorFrames * 2);
        _anchorMono ??= ArrayPool<float>.Shared.Rent(AnchorFrames);
        // Save very end of history for smooth fade and direct tail-anchor matching if active.
        CopyHistorySlice(_anchor, _historyCount - AnchorFrames, AnchorFrames);
        _fadePrevL = _anchor[(AnchorFrames - 1) * 2];
        _fadePrevR = _anchor[(AnchorFrames - 1) * 2 + 1];

        if (TrySelectAnchorChannel(_anchor, AnchorFrames, _anchorMono, out var chMode, out double norm, out _))
        {
            _hasTailAnchor = true;
            _anchorChannel = chMode;
            _anchorNorm = norm;
        }
        else
        {
            _anchorChannel = AnchorChannelMode.MonoSum;
            _anchorNorm = 0;
        }
    }

    private static bool TrySelectAnchorChannel(ReadOnlySpan<float> interleaved, int frames, float[] dst,
        out AnchorChannelMode mode, out double norm, out double rms)
    {
        double eMono = 0, eLeft = 0, eRight = 0;
        for (int i = 0; i < frames; i++)
        {
            float l = interleaved[i * 2];
            float r = interleaved[i * 2 + 1];
            float m = (l + r) * 0.5f;
            eMono += m * m;
            eLeft += l * l;
            eRight += r * r;
        }
        double rmsMono = Math.Sqrt(eMono / frames);
        double rmsL = Math.Sqrt(eLeft / frames);
        double rmsR = Math.Sqrt(eRight / frames);
        double maxSide = Math.Max(rmsL, rmsR);

        // Prefer mono sum on normal stereo/mono; automatically fall back to the stronger side
        // channel when anti-phase stereo (L ~= -R) cancels out the mono sum.
        if (rmsMono >= 2.5e-4 && rmsMono >= maxSide * 0.5)
        {
            mode = AnchorChannelMode.MonoSum;
            norm = Math.Sqrt(eMono);
            rms = rmsMono;
            for (int i = 0; i < frames; i++) dst[i] = (interleaved[i * 2] + interleaved[i * 2 + 1]) * 0.5f;
            return true;
        }
        if (maxSide >= 2.5e-4)
        {
            if (rmsL >= rmsR)
            {
                mode = AnchorChannelMode.Left;
                norm = Math.Sqrt(eLeft);
                rms = rmsL;
                for (int i = 0; i < frames; i++) dst[i] = interleaved[i * 2];
            }
            else
            {
                mode = AnchorChannelMode.Right;
                norm = Math.Sqrt(eRight);
                rms = rmsR;
                for (int i = 0; i < frames; i++) dst[i] = interleaved[i * 2 + 1];
            }
            return true;
        }
        mode = AnchorChannelMode.MonoSum;
        norm = 0;
        rms = 0;
        return false;
    }

    private bool TryExtractLatestAnchor(out int backFrames, out double anchorNorm, out AnchorChannelMode channelMode)
    {
        backFrames = 0;
        anchorNorm = 0;
        channelMode = AnchorChannelMode.MonoSum;
        if (_history == null || _historyCount < AnchorFrames || _lastSampleRate != Rate) return false;
        _anchor ??= ArrayPool<float>.Shared.Rent(AnchorFrames * 2);
        _anchorMono ??= ArrayPool<float>.Shared.Rent(AnchorFrames);

        int maxBack = Math.Min(_historyCount - AnchorFrames, Rate * 100 / 1000);
        int bestBack = -1;
        double bestRms = 0;
        double bestNorm = 0;
        AnchorChannelMode bestChannel = AnchorChannelMode.MonoSum;
        for (int back = 0; back <= maxBack; back += 64)
        {
            int startOffset = _historyCount - AnchorFrames - back;
            CopyHistorySlice(_anchor, startOffset, AnchorFrames);
            if (!TrySelectAnchorChannel(_anchor, AnchorFrames, _anchorMono, out var mode, out double norm, out double rms))
                continue;
            if (rms >= 8.0e-4)
            {
                backFrames = back;
                anchorNorm = norm;
                channelMode = mode;
                return true;
            }
            if (rms > bestRms)
            {
                bestRms = rms;
                bestBack = back;
                bestNorm = norm;
                bestChannel = mode;
            }
        }
        if (bestBack >= 0)
        {
            int startOffset = _historyCount - AnchorFrames - bestBack;
            CopyHistorySlice(_anchor, startOffset, AnchorFrames);
            TrySelectAnchorChannel(_anchor, AnchorFrames, _anchorMono, out bestChannel, out bestNorm, out _);
            backFrames = bestBack;
            anchorNorm = bestNorm;
            channelMode = bestChannel;
            return true;
        }
        return false;
    }

    internal void Emit(CapturedPcm upstream, Action<CapturedPcm> downstream)
    {
        long upstreamGen = upstream.Timing.Generation;
        int upstreamRate = upstream.SampleRateHz;
        bool rateChanged = _lastSampleRate != 0 && upstreamRate != _lastSampleRate;
        // BeginHandoff explicitly resets the upstream generation for an intended switch.
        // A later discontinuity or sample-rate mode switch invalidates any remaining PCM from the old epoch.
        bool disconnected = rateChanged || (_lastUpstreamGeneration != 0 && upstreamGen != _lastUpstreamGeneration);
        if (disconnected)
        {
            _aligning = false;
            _stageFrames = _pacedHead = _pacedFrames = _fadeRemaining = 0;
            _historyHead = _historyCount = 0;
            _fadePrevL = _fadePrevR = 0;
            _pacedFrac = 0;
        }
        if (upstreamRate != Rate)
        {
            if (disconnected) _generation = Interlocked.Increment(ref _nextBridgeGeneration);
            _lastSampleRate = upstreamRate;
            _lastUpstreamGeneration = upstreamGen;
            var timing = new CaptureTiming(upstream.Timing.Arrival, upstream.Timing.SampleTime,
                _generation, ++_sequence, upstream.Timing.ClockRate);
            upstream.UpdateTiming(timing);
            _lastEmitTick = timing.Arrival;
            SteadyStateZeroCopyPackets++;
            downstream(upstream);
            return;
        }
        _lastSampleRate = Rate;
        if (!_aligning)
        {
            if (_pacedFrames > 0)
            {
                EmitWithPacedDrain(upstream, downstream);
                return;
            }
            EmitContinuous(upstream, downstream, isNewDiscontinuity: disconnected, upstreamGen: upstreamGen);
            return;
        }

        _lastUpstreamGeneration = upstreamGen;
        var samples = upstream.Span;
        int frames = upstream.Frames;

        // Exact sample-counted skip phase (entered once correlation pinpoints the exact overlap tail).
        if (_exactSkipRemaining >= 0)
        {
            int skip = Math.Min(frames, _exactSkipRemaining);
            _exactSkipRemaining -= skip;
            SkippedDuplicateFrames += skip;
            if (_exactSkipRemaining > 0 || skip == frames)
            {
                if (_exactSkipRemaining == 0)
                {
                    _aligning = false;
                    AlignedHandoffs++;
                    _lastUpstreamGeneration = upstream.Timing.Generation;
                    _fadeRemaining = CrossfadeFrames;
                }
                EmitComfortSilence(frames, upstream.Timing, downstream);
                return;
            }
            _aligning = false;
            AlignedHandoffs++;
            _lastUpstreamGeneration = upstreamGen;
            _fadeRemaining = CrossfadeFrames;
            if (skip == 0) EmitContinuous(upstream, downstream, isNewDiscontinuity: false, upstreamGen: upstreamGen);
            else EmitPaddedSlice(skip, samples[(skip * 2)..], frames - skip, upstream.Timing, upstream.Silent, downstream);
            return;
        }

        // Accumulate incoming frames during alignment search.
        if (_stageFrames == 0) _handoffStartTick = Stopwatch.GetTimestamp();
        AppendStage(samples, frames);

        // 1. If EndpointLB ended mid-signal, check direct tail anchor first (catches exact sample even on onset straddle).
        if (_hasTailAnchor && _stageFrames >= AnchorFrames)
        {
            int matchEnd = FindAnchorEnd(_stage!, _stageFrames, _anchorMono!, _anchorNorm, _anchorChannel, out double tailNcc);
            if (tailNcc >= 0.80 && matchEnd >= 0)
            {
                FinishAlignedAt(matchEnd, frames, upstream.Timing, downstream);
                return;
            }
        }

        // 2. Universal reverse-lookup: locate the first strong non-silent 4 ms segment in incoming
        //    ProcessLB audio and search for it inside our 140 ms EndpointLB history.
        //    - Match found in history => confirmed duplicate; skip exact remaining (_historyCount - histEnd) frames!
        //    - No match in history    => confirmed brand-new audio past EndpointLB's tail; emit immediately (zero loss)!
        if (_stageFrames >= AnchorFrames && TryExtractFirstActiveWindow(_stage!, _stageFrames, out int winStart, out double winNorm))
        {
            // Ensure we have a full 4 ms strong window (if onset started near end of stage, wait 1 packet if still early).
            if (winStart + AnchorFrames <= _stageFrames)
            {
                int histEnd = FindWindowEndInHistory(_winMono!, winNorm, _winChannel, out double histNcc);
                if (histNcc >= 0.80 && histEnd >= 0)
                {
                    int resumePos = winStart + AnchorFrames + (_historyCount - histEnd);
                    FinishAlignedAt(resumePos, frames, upstream.Timing, downstream);
                    return;
                }
                if (!_hasTailAnchor || _stageFrames >= Rate * 55 / 1000)
                {
                    // Confirmed new audio (never emitted by EndpointLB): resume cleanly from winStart!
                    FinishAlignedAt(winStart, frames, upstream.Timing, downstream);
                    return;
                }
            }
        }

        // 3. If incoming audio stays pure silence past the ~40 ms overlap window, switch cleanly with zero loss.
        if (_stageFrames >= Rate * 45 / 1000 && !HasActiveSignal(_stage!, _stageFrames))
        {
            _aligning = false;
            SilentHandoffs++;
            SkippedSilentFrames += _stageFrames;
            _lastUpstreamGeneration = upstream.Timing.Generation;
            _stageFrames = 0;
            EmitComfortSilence(frames, upstream.Timing, downstream);
            return;
        }

        if (_stageFrames >= MaxSearchFrames ||
            Stopwatch.GetElapsedTime(_handoffStartTick).TotalMilliseconds > 120)
        {
            _aligning = false;
            UnalignedFallbacks++;
            _generation = Interlocked.Increment(ref _nextBridgeGeneration);
            _lastUpstreamGeneration = upstream.Timing.Generation;
            int keep = Math.Min(_stageFrames, frames);
            int start = _stageFrames - keep;
            if (keep > 0)
                EmitSlice(_stage!.AsSpan(start * 2, keep * 2), keep, upstream.Timing, silent: false, downstream);
            _stageFrames = 0;
        }
        else
        {
            // Keep downstream WASAPI players fed smoothly during duplicate-overlap skip window.
            EmitComfortSilence(frames, upstream.Timing, downstream);
        }
    }

    private void FinishAlignedAt(int resumePos, int currentPacketFrames, CaptureTiming timing, Action<CapturedPcm> downstream)
    {
        if (resumePos > _stageFrames)
        {
            SkippedDuplicateFrames += _stageFrames;
            _exactSkipRemaining = resumePos - _stageFrames;
            _stageFrames = 0;
            EmitComfortSilence(currentPacketFrames, timing, downstream);
            return;
        }
        _aligning = false;
        AlignedHandoffs++;
        SkippedDuplicateFrames += resumePos;
        _lastUpstreamGeneration = timing.Generation;
        _fadeRemaining = CrossfadeFrames;
        int remain = _stageFrames - resumePos;
        if (remain <= 0)
        {
            EmitComfortSilence(currentPacketFrames, timing, downstream);
        }
        else if (remain < currentPacketFrames)
        {
            EmitPaddedSlice(currentPacketFrames - remain, _stage!.AsSpan(resumePos * 2, remain * 2), remain,
                timing, silent: false, downstream);
        }
        else
        {
            // Cap emitted slice to <= 2 packets and pace any extra smoothly if needed.
            int emitNow = Math.Min(remain, currentPacketFrames);
            EmitSlice(_stage!.AsSpan(resumePos * 2, emitNow * 2), emitNow, timing, silent: false, downstream);
            int extra = remain - emitNow;
            if (extra > 0)
                QueuePacedUpgradeRemainder(_stage!.AsSpan((resumePos + emitNow) * 2, extra * 2), extra, timing);
        }
        _stageFrames = 0;
    }

    private bool TryExtractFirstActiveWindow(float[] buf, int bufFrames, out int winStart, out double winNorm)
    {
        winStart = -1;
        winNorm = 0;
        if (bufFrames < AnchorFrames) return false;
        _winMono ??= ArrayPool<float>.Shared.Rent(AnchorFrames);

        // Find first non-silent sample in buf.
        int first = -1;
        for (int i = 0; i < bufFrames; i++)
        {
            if (MathF.Abs(buf[i * 2]) > 2.5e-4f || MathF.Abs(buf[i * 2 + 1]) > 2.5e-4f) { first = i; break; }
        }
        if (first < 0 || first + AnchorFrames > bufFrames) return false;

        if (!TrySelectAnchorChannel(buf.AsSpan(first * 2, AnchorFrames * 2), AnchorFrames, _winMono,
            out _winChannel, out winNorm, out _))
            return false;
        winStart = first;
        return true;
    }

    private static bool HasActiveSignal(float[] buf, int bufFrames)
    {
        for (int i = 0; i < bufFrames; i++)
            if (MathF.Abs(buf[i * 2]) > 2.5e-4f || MathF.Abs(buf[i * 2 + 1]) > 2.5e-4f) return true;
        return false;
    }

    private int FindWindowEndInHistory(float[] windowMono, double windowNorm, AnchorChannelMode mode, out double bestNcc)
    {
        bestNcc = -1;
        if (_history == null || _historyCount < AnchorFrames) return -1;
        float[] linear = ArrayPool<float>.Shared.Rent(_historyCount * 2);
        try
        {
            CopyHistorySlice(linear, 0, _historyCount);
            return FindAnchorEnd(linear, _historyCount, windowMono, windowNorm, mode, out bestNcc);
        }
        finally { ArrayPool<float>.Shared.Return(linear); }
    }

    private void EmitComfortSilence(int frames, CaptureTiming baseTiming, Action<CapturedPcm> downstream)
    {
        // Cadence gate: suppress back-to-back multi-packet backlog bursts inside the same 2.5 ms
        // window while allowing normal phase-shifted packets (4-10 ms) through so short-period sinks never dry out.
        long minInterval = frames * (Stopwatch.Frequency * 25L / 100L) / Rate;
        if (_lastEmitTick != 0 && baseTiming.Arrival >= _lastEmitTick && baseTiming.Arrival - _lastEmitTick < minInterval)
            return;

        var timing = new CaptureTiming(baseTiming.Arrival, baseTiming.SampleTime,
            _generation, ++_sequence, baseTiming.ClockRate);
        bool hasFade = _fadeOutPending && (_fadePrevL != 0f || _fadePrevR != 0f);
        var packet = _pool.Rent(frames, timing, !hasFade);
        try
        {
            var dst = packet.Samples.AsSpan(0, frames * 2);
            dst.Clear();
            if (hasFade)
            {
                int fade = Math.Min(CrossfadeFrames, frames);
                for (int i = 0; i < fade; i++)
                {
                    float g = (fade - i - 1) / (float)fade;
                    dst[i * 2] = _fadePrevL * g;
                    dst[i * 2 + 1] = _fadePrevR * g;
                }
                _fadePrevL = _fadePrevR = 0f;
            }
            _fadeOutPending = false;
            _lastEmitTick = timing.Arrival;
            downstream(packet);
        }
        finally { packet.Release(); }
    }

    // Used during parallel ProcessLB -> EndpointLB upgrade: checks if EndpointLB's buffered
    // future audio already contains ProcessLB's latest tail anchor so we can switch at the
    // exact sample with zero dropped or duplicated frames.
    internal bool TryFindTailInFutureBuffer(ReadOnlySpan<float> futureInterleaved, int futureFrames, out int resumePos)
    {
        resumePos = -1;
        if (_history == null || _historyCount < AnchorFrames || futureFrames < AnchorFrames || _lastSampleRate != Rate) return false;
        if (!TryExtractLatestAnchor(out int backFrames, out double norm, out var channelMode))
        {
            // History is silent: advance ONLY past leading digital silence in futureBuf so any
            // newly started active audio in futureBuf is preserved verbatim from sample 0.
            // Track this separately from real correlation-aligned handoffs.
            int firstSound = 0;
            while (firstSound < futureFrames &&
                   MathF.Abs(futureInterleaved[firstSound * 2]) <= 6.5e-5f &&
                   MathF.Abs(futureInterleaved[firstSound * 2 + 1]) <= 6.5e-5f)
                firstSound++;
            resumePos = firstSound;
            _fadePrevL = _fadePrevR = 0f;
            SilentHandoffs++;
            SkippedSilentFrames += firstSound;
            return true;
        }
        int matchEnd = FindAnchorEnd(futureInterleaved, futureFrames, _anchorMono!, norm, channelMode, out double ncc);
        if (ncc >= 0.80 && matchEnd >= 0)
        {
            int target = matchEnd + backFrames;
            if (target > futureFrames) return false; // Wait one more packet so future buffer covers up to live tail.
            resumePos = target;
            CopyHistorySlice(_anchor!, _historyCount - 1, 1);
            _fadePrevL = _anchor![0];
            _fadePrevR = _anchor![1];
            _fadeRemaining = CrossfadeFrames;
            AlignedHandoffs++;
            SkippedDuplicateFrames += target;
            return true;
        }
        return false;
    }

    internal void QueuePacedUpgradeRemainder(ReadOnlySpan<float> samples, int frames, CaptureTiming timing)
    {
        _aligning = false;
        _lastUpstreamGeneration = timing.Generation;
        _pacedHead = 0;
        _pacedFrames = 0;
        _pacedFrac = 0;
        Volatile.Write(ref _pacedOverflowLogged, 0);
        if (frames <= 0) return;
        int needed = Math.Max(frames * 2 + 4096, Rate / 3 * 2);
        if (_paced == null || _paced.Length < needed)
        {
            if (_paced != null) ArrayPool<float>.Shared.Return(_paced);
            _paced = ArrayPool<float>.Shared.Rent(needed);
        }
        samples[..(frames * 2)].CopyTo(_paced);
        _pacedFrames = frames;
    }

    // Drains buffered parallel-upgrade remainder WITHOUT overflowing downstream queues:
    // always emits exact upstream.Frames (1.000x cadence) to DesktopMirrorPlayer while
    // (1) instantly trimming digital silence in pauses (zero distortion, immediate latency drop), and
    // (2) gently time-compressing continuous non-silent audio by 0.5% (1.005x) until caught up.
    private void EmitWithPacedDrain(CapturedPcm upstream, Action<CapturedPcm> downstream)
    {
        _lastUpstreamGeneration = upstream.Timing.Generation;
        var src = upstream.Span;
        int cap = _paced!.Length / 2;
        if (_pacedHead > 0 && _pacedHead + _pacedFrames + upstream.Frames > cap)
        {
            _paced.AsSpan(_pacedHead * 2, _pacedFrames * 2).CopyTo(_paced);
            _pacedHead = 0;
        }
        int overflow = _pacedFrames + upstream.Frames - cap;
        bool shed = false;
        if (overflow > 0)
        {
            // Shed the oldest lead first so a full queue keeps the newest audio, then compact
            // so the full incoming packet fits instead of also truncating its tail.
            int drop = Math.Min(overflow, _pacedFrames);
            if (drop > 0)
            {
                _pacedHead += drop;
                _pacedFrames -= drop;
                _pacedFrac = 0;
                shed = true;
                RecordPacedOverflow(drop);
                if (_pacedFrames == 0) _pacedHead = 0;
                else if (_pacedHead > 0)
                {
                    _paced.AsSpan(_pacedHead * 2, _pacedFrames * 2).CopyTo(_paced);
                    _pacedHead = 0;
                }
            }
        }
        int srcOffset = 0;
        int append = upstream.Frames;
        int free = cap - (_pacedHead + _pacedFrames);
        if (append > free)
        {
            int droppedIncoming = append - free;
            srcOffset = droppedIncoming;
            append = free;
            shed = true;
            RecordPacedOverflow(droppedIncoming);
        }
        if (shed && _history != null && _historyCount > 0)
        {
            // Smooth the guarded overflow boundary with a short crossfade from the last emitted sample.
            int last = (_historyHead + _historyCount - 1) % HistoryFrames;
            _fadePrevL = _history[last * 2];
            _fadePrevR = _history[last * 2 + 1];
            _fadeRemaining = CrossfadeFrames;
        }
        if (append > 0)
        {
            if (upstream.Silent) _paced.AsSpan((_pacedHead + _pacedFrames) * 2, append * 2).Clear();
            else src.Slice(srcOffset * 2, append * 2).CopyTo(_paced.AsSpan((_pacedHead + _pacedFrames) * 2));
            _pacedFrames += append;
        }

        // 1. Shed excess buffered lead losslessly during digital silence, and trim sustained
        //    ultra-quiet pause gaps (<= -60 dBFS for >= 4 ms) with a short micro-fade.
        while (_pacedFrames > upstream.Frames)
        {
            int idx = _pacedHead * 2;
            if (MathF.Abs(_paced[idx]) <= 6.5e-5f && MathF.Abs(_paced[idx + 1]) <= 6.5e-5f)
            {
                _pacedHead++;
                _pacedFrames--;
                _pacedFrac = 0;
            }
            else break;
        }
        int excess = _pacedFrames - upstream.Frames;
        if (excess >= MinQuietTrimRunFrames)
        {
            int quietRun = 0;
            while (quietRun < excess)
            {
                int idx = (_pacedHead + quietRun) * 2;
                if (MathF.Abs(_paced[idx]) <= QuietTrimThreshold && MathF.Abs(_paced[idx + 1]) <= QuietTrimThreshold)
                    quietRun++;
                else break;
            }
            if (quietRun >= MinQuietTrimRunFrames)
            {
                if (_history != null && _historyCount > 0)
                {
                    int last = (_historyHead + _historyCount - 1) % HistoryFrames;
                    _fadePrevL = _history[last * 2];
                    _fadePrevR = _history[last * 2 + 1];
                    _fadeRemaining = Math.Max(_fadeRemaining, 48); // 1.0 ms micro-fade
                }
                _pacedHead += quietRun;
                _pacedFrames -= quietRun;
                _pacedFrac = 0;
            }
        }

        int emitCount = Math.Min(_pacedFrames, upstream.Frames);
        if (emitCount <= 0) return;

        // Compensate SampleTime by the exact queued lead still ahead of the emitted head so
        // downstream multi-sink sync (MirrorSyncPlanner.EstimateLead) sees true presentation time.
        long queuedLeadFrames = Math.Max(0, _pacedFrames - upstream.Frames);
        long adjustedSampleTime = upstream.Timing.SampleTime - (queuedLeadFrames * Stopwatch.Frequency / Rate);
        var adjustedTiming = upstream.Timing with { SampleTime = adjustedSampleTime };

        // 2. If still ahead during continuous non-silent audio, smoothly consume at 1.0025x
        // (+4.3 cents, below pitch threshold) while emitting exact upstream.Frames.
        const double CatchupStep = 1.0025;
        int extraNeeded = (int)Math.Ceiling(emitCount * (CatchupStep - 1.0)) + 2;
        if (_pacedFrames >= emitCount + extraNeeded)
        {
            var timing = new CaptureTiming(adjustedTiming.Arrival, adjustedTiming.SampleTime,
                _generation, ++_sequence, adjustedTiming.ClockRate);
            var packet = _pool.Rent(emitCount, timing, false);
            try
            {
                var dst = packet.Samples.AsSpan(0, emitCount * 2);
                double pos = _pacedFrac;
                int maxIdx = _pacedFrames - 2;
                for (int i = 0; i < emitCount; i++)
                {
                    int idx = Math.Min((int)pos, maxIdx);
                    float frac = (float)(pos - idx);
                    int p0 = (_pacedHead + idx) * 2;
                    int p1 = p0 + 2;
                    float l = _paced[p0] + (_paced[p1] - _paced[p0]) * frac;
                    float r = _paced[p0 + 1] + (_paced[p1 + 1] - _paced[p0 + 1]) * frac;
                    if (_fadeRemaining > 0)
                    {
                        float t = (CrossfadeFrames - _fadeRemaining + 1) / (float)(CrossfadeFrames + 1);
                        l = _fadePrevL * (1f - t) + l * t;
                        r = _fadePrevR * (1f - t) + r * t;
                        _fadeRemaining--;
                    }
                    dst[i * 2] = l;
                    dst[i * 2 + 1] = r;
                    pos += CatchupStep;
                }
                int consumed = Math.Min((int)pos, _pacedFrames);
                _pacedHead += consumed;
                _pacedFrames -= consumed;
                _pacedFrac = _pacedFrames > 0 ? pos - consumed : 0;
                if (_pacedFrames == 0) _pacedHead = 0;
                RecordHistory(dst, emitCount, false);
                _lastEmitTick = timing.Arrival;
                downstream(packet);
            }
            finally { packet.Release(); }
            return;
        }

        _pacedFrac = 0;
        EmitSlice(_paced.AsSpan(_pacedHead * 2, emitCount * 2), emitCount, adjustedTiming, silent: false, downstream);
        _pacedHead += emitCount;
        _pacedFrames -= emitCount;
        if (_pacedFrames == 0) _pacedHead = 0;
    }

    private void RecordPacedOverflow(int frames)
    {
        if (frames <= 0) return;
        PacedOverflowEvents++;
        PacedOverflowFrames += frames;
        if (Interlocked.Exchange(ref _pacedOverflowLogged, 1) == 0)
            AudioDiagnosticHook.Record("Audio.CaptureTimeline.PacedOverflow",
                new InvalidOperationException($"Paced drain shed {frames} frames."));
    }

    private void EmitContinuous(CapturedPcm upstream, Action<CapturedPcm> downstream, bool isNewDiscontinuity, long upstreamGen)
    {
        if (isNewDiscontinuity) _generation = Interlocked.Increment(ref _nextBridgeGeneration);
        _lastUpstreamGeneration = upstreamGen;
        var src = upstream.Span;
        if (_fadeRemaining > 0 && !upstream.Silent)
        {
            EmitSlice(src, upstream.Frames, upstream.Timing, silent: false, downstream);
            return;
        }
        // Steady-state zero-copy passthrough: record into 140 ms handoff ring and restamp
        // unified (Generation, Sequence) directly on the single-owner upstream packet.
        RecordHistory(src, upstream.Frames, upstream.Silent);
        var timing = new CaptureTiming(upstream.Timing.Arrival, upstream.Timing.SampleTime,
            _generation, ++_sequence, upstream.Timing.ClockRate);
        upstream.UpdateTiming(timing);
        _lastEmitTick = timing.Arrival;
        SteadyStateZeroCopyPackets++;
        downstream(upstream);
    }

    private void EmitPaddedSlice(int leadingSilenceFrames, ReadOnlySpan<float> samples, int frames,
        CaptureTiming baseTiming, bool silent, Action<CapturedPcm> downstream)
    {
        int totalFrames = leadingSilenceFrames + frames;
        var timing = new CaptureTiming(baseTiming.Arrival, baseTiming.SampleTime,
            _generation, ++_sequence, baseTiming.ClockRate);
        var packet = _pool.Rent(totalFrames, timing, silent && !_fadeOutPending);
        try
        {
            var dst = packet.Samples.AsSpan(0, totalFrames * 2);
            dst[..(leadingSilenceFrames * 2)].Clear();
            if (_fadeOutPending && (_fadePrevL != 0f || _fadePrevR != 0f))
            {
                int fadeOut = Math.Min(CrossfadeFrames, leadingSilenceFrames);
                for (int i = 0; i < fadeOut; i++)
                {
                    float g = (fadeOut - i - 1) / (float)fadeOut;
                    dst[i * 2] = _fadePrevL * g;
                    dst[i * 2 + 1] = _fadePrevR * g;
                }
                _fadePrevL = _fadePrevR = 0f;
            }
            _fadeOutPending = false;
            var activeDst = dst.Slice(leadingSilenceFrames * 2, frames * 2);
            if (silent) activeDst.Clear();
            else
            {
                samples[..(frames * 2)].CopyTo(activeDst);
                if (_fadeRemaining > 0)
                {
                    int fade = Math.Min(_fadeRemaining, frames);
                    for (int i = 0; i < fade; i++)
                    {
                        float t = (CrossfadeFrames - _fadeRemaining + 1) / (float)(CrossfadeFrames + 1);
                        activeDst[i * 2] *= t;
                        activeDst[i * 2 + 1] *= t;
                        _fadeRemaining--;
                    }
                }
            }
            RecordHistory(dst, totalFrames, silent);
            _lastEmitTick = timing.Arrival;
            downstream(packet);
        }
        finally { packet.Release(); }
    }

    private void EmitSlice(ReadOnlySpan<float> samples, int frames, CaptureTiming baseTiming, bool silent, Action<CapturedPcm> downstream)
    {
        var timing = new CaptureTiming(baseTiming.Arrival, baseTiming.SampleTime,
            _generation, ++_sequence, baseTiming.ClockRate);
        var packet = _pool.Rent(frames, timing, silent);
        try
        {
            var dst = packet.Samples.AsSpan(0, frames * 2);
            if (silent) dst.Clear();
            else
            {
                samples[..(frames * 2)].CopyTo(dst);
                if (_fadeRemaining > 0)
                {
                    int fade = Math.Min(_fadeRemaining, frames);
                    for (int i = 0; i < fade; i++)
                    {
                        float t = (CrossfadeFrames - _fadeRemaining + 1) / (float)(CrossfadeFrames + 1);
                        dst[i * 2] = _fadePrevL * (1f - t) + dst[i * 2] * t;
                        dst[i * 2 + 1] = _fadePrevR * (1f - t) + dst[i * 2 + 1] * t;
                        _fadeRemaining--;
                    }
                }
            }
            RecordHistory(dst, frames, silent);
            _lastEmitTick = timing.Arrival;
            downstream(packet);
        }
        finally { packet.Release(); }
    }

    private void AppendStage(ReadOnlySpan<float> samples, int frames)
    {
        int needed = (_stageFrames + frames) * 2;
        if (_stage == null || _stage.Length < needed)
        {
            var next = ArrayPool<float>.Shared.Rent(Math.Max(needed, MaxSearchFrames * 2 + 4096));
            if (_stage != null)
            {
                if (_stageFrames > 0) _stage.AsSpan(0, _stageFrames * 2).CopyTo(next);
                ArrayPool<float>.Shared.Return(_stage);
            }
            _stage = next;
        }
        samples[..(frames * 2)].CopyTo(_stage.AsSpan(_stageFrames * 2));
        _stageFrames += frames;
    }

    private void RecordHistory(ReadOnlySpan<float> samples, int frames, bool silent)
    {
        if (_history == null || frames <= 0) return;
        if (frames >= HistoryFrames)
        {
            if (silent) _history.AsSpan(0, HistoryFrames * 2).Clear();
            else samples.Slice((frames - HistoryFrames) * 2, HistoryFrames * 2).CopyTo(_history);
            _historyHead = 0;
            _historyCount = HistoryFrames;
            return;
        }
        int drop = Math.Max(0, _historyCount + frames - HistoryFrames);
        if (drop > 0)
        {
            _historyHead = (_historyHead + drop) % HistoryFrames;
            _historyCount -= drop;
        }
        int writePos = (_historyHead + _historyCount) % HistoryFrames;
        int first = Math.Min(frames, HistoryFrames - writePos);
        if (silent)
        {
            _history.AsSpan(writePos * 2, first * 2).Clear();
            if (frames > first) _history.AsSpan(0, (frames - first) * 2).Clear();
        }
        else
        {
            samples[..(first * 2)].CopyTo(_history.AsSpan(writePos * 2));
            if (frames > first) samples.Slice(first * 2, (frames - first) * 2).CopyTo(_history);
        }
        _historyCount += frames;
    }

    private void CopyHistorySlice(float[] dst, int offsetFromHead, int frames)
    {
        int start = (_historyHead + offsetFromHead) % HistoryFrames;
        int first = Math.Min(frames, HistoryFrames - start);
        _history.AsSpan(start * 2, first * 2).CopyTo(dst);
        if (frames > first) _history.AsSpan(0, (frames - first) * 2).CopyTo(dst.AsSpan(first * 2));
    }

    // Mathematically exact stride-1 SIMD normalized cross-correlation with O(1) prefix energy
    // and two-stage Cauchy-Schwarz upper-bound pruning: never misses 1-sample-wide wideband/MLS
    // peaks while cutting inner-loop work dramatically (~6-8x) on typical audio.
    private static int FindAnchorEnd(ReadOnlySpan<float> buf, int bufFrames, float[] anchorMono,
        double anchorNorm, AnchorChannelMode mode, out double bestNcc, double minAcceptNcc = 0.80)
    {
        bestNcc = -1;
        if (bufFrames < AnchorFrames || anchorNorm <= 1e-8) return -1;
        int maxStart = bufFrames - AnchorFrames;
        float[] mono = ArrayPool<float>.Shared.Rent(bufFrames);
        double[] prefixSq = ArrayPool<double>.Shared.Rent(bufFrames + 1);
        try
        {
            double runningSq = 0;
            prefixSq[0] = 0;
            switch (mode)
            {
                case AnchorChannelMode.Left:
                    for (int i = 0; i < bufFrames; i++)
                    {
                        float s = buf[i * 2];
                        mono[i] = s;
                        runningSq += s * (double)s;
                        prefixSq[i + 1] = runningSq;
                    }
                    break;
                case AnchorChannelMode.Right:
                    for (int i = 0; i < bufFrames; i++)
                    {
                        float s = buf[i * 2 + 1];
                        mono[i] = s;
                        runningSq += s * (double)s;
                        prefixSq[i + 1] = runningSq;
                    }
                    break;
                default:
                    for (int i = 0; i < bufFrames; i++)
                    {
                        float s = (buf[i * 2] + buf[i * 2 + 1]) * 0.5f;
                        mono[i] = s;
                        runningSq += s * (double)s;
                        prefixSq[i + 1] = runningSq;
                    }
                    break;
            }

            double anchorTailSq = 0;
            for (int j = AnchorSplitFrames; j < AnchorFrames; j++)
                anchorTailSq += anchorMono[j] * (double)anchorMono[j];
            double anchorTailNorm = Math.Sqrt(anchorTailSq);

            int bestPos = -1;
            double bestScore = -1;
            ref float monoRef = ref MemoryMarshal.GetArrayDataReference(mono);
            ref float ancRef = ref MemoryMarshal.GetArrayDataReference(anchorMono);
            bool useAvx = Vector256.IsHardwareAccelerated;

            for (int pos = 0; pos <= maxStart; pos++)
            {
                double normSq = prefixSq[pos + AnchorFrames] - prefixSq[pos];
                if (normSq < 1e-10) continue;
                double totalNorm = Math.Sqrt(normSq);
                double threshold = Math.Max(minAcceptNcc, bestScore);
                double neededDot = threshold * totalNorm * anchorNorm;

                float dotHead = 0f;
                int j = 0;
                if (useAvx)
                {
                    var vDot = Vector256<float>.Zero;
                    for (; j <= AnchorSplitFrames - 8; j += 8)
                    {
                        var s = Vector256.LoadUnsafe(ref monoRef, (nuint)(pos + j));
                        var a = Vector256.LoadUnsafe(ref ancRef, (nuint)j);
                        vDot = Vector256.MultiplyAddEstimate(s, a, vDot);
                    }
                    dotHead = Vector256.Sum(vDot);
                }
                for (; j < AnchorSplitFrames; j++)
                    dotHead += mono[pos + j] * anchorMono[j];

                // Exact Cauchy-Schwarz bound: dot(s,a) <= dot(s_head,a_head) + ||s_tail|| * ||a_tail||.
                double tailEnergy = prefixSq[pos + AnchorFrames] - prefixSq[pos + AnchorSplitFrames];
                if (tailEnergy < 0) tailEnergy = 0;
                if (dotHead + Math.Sqrt(tailEnergy) * anchorTailNorm < neededDot - 1e-5)
                    continue;

                float dotTail = 0f;
                if (useAvx)
                {
                    var vDot = Vector256<float>.Zero;
                    for (; j <= AnchorFrames - 8; j += 8)
                    {
                        var s = Vector256.LoadUnsafe(ref monoRef, (nuint)(pos + j));
                        var a = Vector256.LoadUnsafe(ref ancRef, (nuint)j);
                        vDot = Vector256.MultiplyAddEstimate(s, a, vDot);
                    }
                    dotTail = Vector256.Sum(vDot);
                }
                for (; j < AnchorFrames; j++)
                    dotTail += mono[pos + j] * anchorMono[j];

                double ncc = (dotHead + dotTail) / (totalNorm * anchorNorm);
                if (ncc > bestScore) { bestScore = ncc; bestPos = pos; }
            }
            if (bestPos >= 0) bestNcc = bestScore;
            return bestPos >= 0 ? bestPos + AnchorFrames : -1;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(mono);
            ArrayPool<double>.Shared.Return(prefixSq);
        }
    }

    public void Dispose()
    {
        if (_history != null) { ArrayPool<float>.Shared.Return(_history); _history = null; }
        if (_anchor != null) { ArrayPool<float>.Shared.Return(_anchor); _anchor = null; }
        if (_anchorMono != null) { ArrayPool<float>.Shared.Return(_anchorMono); _anchorMono = null; }
        if (_winMono != null) { ArrayPool<float>.Shared.Return(_winMono); _winMono = null; }
        if (_stage != null) { ArrayPool<float>.Shared.Return(_stage); _stage = null; }
        if (_paced != null) { ArrayPool<float>.Shared.Return(_paced); _paced = null; }
    }
}

// Endpoint/process handoffs must release COM objects off the live capture thread. Keep one
// lazy, bounded sequential MTA worker per AllowEndpointMixedCapture run so rapid handoffs
// cannot leak teardown threads, idle routes create zero threads, and shutdown stays bounded.
internal sealed class CaptureDisposeQueue : IDisposable
{
    internal const int DefaultMaxQueued = 32;
    internal const int DefaultJoinTimeoutMs = 300;

    private readonly object _gate = new();
    private readonly Queue<IDisposable> _pending = new();
    private readonly int _maxQueued;
    private readonly int _joinTimeoutMs;
    private Thread? _worker;
    private bool _stopping;

    internal int WorkerThreadsCreated { get; private set; }
    internal int InlineOverflowDisposals { get; private set; }
    internal bool WorkerAlive
    {
        get { lock (_gate) return _worker?.IsAlive == true; }
    }

    internal CaptureDisposeQueue(int maxQueued = DefaultMaxQueued, int joinTimeoutMs = DefaultJoinTimeoutMs)
    {
        _maxQueued = Math.Max(1, maxQueued);
        _joinTimeoutMs = Math.Max(1, joinTimeoutMs);
    }

    internal void Enqueue(IDisposable value)
    {
        bool disposeInline = false;
        lock (_gate)
        {
            if (_stopping)
            {
                disposeInline = true;
            }
            else if (_pending.Count >= _maxQueued)
            {
                InlineOverflowDisposals++;
                disposeInline = true;
            }
            else
            {
                if (_worker == null)
                {
                    var worker = new Thread(Work)
                    {
                        IsBackground = true,
                        Name = "SonicRoute.CaptureDispose"
                    };
                    worker.SetApartmentState(ApartmentState.MTA);
                    _worker = worker;
                    WorkerThreadsCreated++;
                    worker.Start();
                }
                _pending.Enqueue(value);
                Monitor.Pulse(_gate);
            }
        }
        if (disposeInline) DisposeOne(value);
    }

    private void Work()
    {
        using var mta = new MtaScope();
        while (true)
        {
            IDisposable value;
            lock (_gate)
            {
                while (_pending.Count == 0)
                {
                    if (_stopping) return;
                    Monitor.Wait(_gate);
                }
                value = _pending.Dequeue();
            }
            DisposeOne(value);
        }
    }

    private static void DisposeOne(IDisposable value)
    {
        try { value.Dispose(); }
        catch (Exception ex) { AudioDiagnosticHook.Record("Audio.Capture.DeferDispose", ex); }
    }

    public void Dispose()
    {
        Thread? worker;
        lock (_gate)
        {
            if (_stopping) return;
            _stopping = true;
            worker = _worker;
            Monitor.PulseAll(_gate);
        }
        bool stopped = worker == null || Thread.CurrentThread == worker || worker.Join(_joinTimeoutMs);
        if (!stopped)
        {
            // Worker is blocked inside a slow COM Release; drain remaining unstarted items
            // on the caller thread so their resources are still released promptly.
            while (true)
            {
                IDisposable? leftover;
                lock (_gate)
                {
                    if (_pending.Count == 0) break;
                    leftover = _pending.Dequeue();
                }
                DisposeOne(leftover);
            }
        }
    }
}

// Debounced exponential backoff for ProcessCapture -> ExclusiveEndpointLoopback recovery.
// Avoids tight COM probing or flapping after transient notification sounds while allowing
// routes to upgrade back once the source endpoint becomes exclusive again.
internal struct EndpointUpgradeBackoff
{
    internal const int InitialDelayMs = 3_000;
    internal const int MaxDelayMs = 30_000;
    internal const int SinkChangeDebounceMs = 1_000;
    internal const int StableEndpointThresholdMs = 10_000;
    internal const int SilentSuspendThresholdMs = 2_000;

    internal int CurrentDelayMs { get; private set; }
    internal long NextProbeTicks { get; private set; }

    internal static long MsToTicks(long ms) =>
        ms <= 0 ? 0 : (long)Math.Ceiling(ms * (Stopwatch.Frequency / 1000.0));

    internal void ArmInitial(long nowTicks)
    {
        CurrentDelayMs = InitialDelayMs;
        NextProbeTicks = nowTicks + MsToTicks(InitialDelayMs);
    }

    internal void RecordEndpointFallback(long nowTicks, long endpointDurationMs, bool controlledFallback)
    {
        if (controlledFallback || endpointDurationMs >= StableEndpointThresholdMs)
        {
            ArmInitial(nowTicks);
            return;
        }
        // Short-lived endpoint runs indicate flapping; escalate instead of resetting.
        RecordProbeFailure(nowTicks);
    }

    internal void RecordProbeFailure(long nowTicks)
    {
        CurrentDelayMs = CurrentDelayMs <= 0
            ? InitialDelayMs
            : Math.Min(MaxDelayMs, CurrentDelayMs * 2);
        NextProbeTicks = nowTicks + MsToTicks(CurrentDelayMs);
    }

    internal void NotifySinksChanged(long nowTicks)
    {
        CurrentDelayMs = InitialDelayMs;
        NextProbeTicks = nowTicks + MsToTicks(SinkChangeDebounceMs);
    }

    internal void NotifyTopologyChanged(long nowTicks) => NotifySinksChanged(nowTicks);

    internal void NotifyAudioResumed(long nowTicks)
    {
        CurrentDelayMs = CurrentDelayMs <= 0 ? InitialDelayMs : Math.Min(CurrentDelayMs, InitialDelayMs);
        NextProbeTicks = nowTicks + MsToTicks(CurrentDelayMs);
    }

    internal static bool IsSuspendedForSilence(long nowTicks, long lastNonSilentTicks, long enteredProcessTicks)
    {
        long reference = lastNonSilentTicks != 0 ? lastNonSilentTicks : enteredProcessTicks;
        return reference != 0 && nowTicks - reference >= MsToTicks(SilentSuspendThresholdMs);
    }

    internal readonly bool IsDue(long nowTicks) =>
        NextProbeTicks != 0 && nowTicks >= NextProbeTicks;

    internal readonly int RemainingWaitMs(long nowTicks)
    {
        if (NextProbeTicks == 0) return InitialDelayMs;
        long remainingTicks = NextProbeTicks - nowTicks;
        if (remainingTicks <= 0) return 0;
        long ms = (long)Math.Ceiling(remainingTicks * 1000.0 / Stopwatch.Frequency);
        return (int)Math.Clamp(ms, 50, MaxDelayMs);
    }
}

// Single-concurrency MTA ThreadPool activator for parallel handoff stream opening.
// Avoids allocating a fresh OS thread per switch and prevents piling up blocked COM
// activations if a slow audio driver times out during a prior handoff attempt.
internal sealed class BoundedParallelOpener
{
    private int _inFlight;
    private int _rejectedOverlaps;

    internal bool IsBusy => Volatile.Read(ref _inFlight) != 0;
    internal int RejectedOverlaps => Volatile.Read(ref _rejectedOverlaps);

    internal bool TryStart(Action work)
    {
        if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
        {
            Interlocked.Increment(ref _rejectedOverlaps);
            return false;
        }
        try
        {
            ThreadPool.UnsafeQueueUserWorkItem(static state =>
            {
                try
                {
                    using var mta = new MtaScope();
                    state.Work();
                }
                finally
                {
                    Volatile.Write(ref state.Owner._inFlight, 0);
                }
            }, (Owner: this, Work: work), preferLocal: false);
            return true;
        }
        catch
        {
            Volatile.Write(ref _inFlight, 0);
            throw;
        }
    }
}

// Captures application audio according to the requested CaptureIsolationMode:
// - StrictProcessIsolation (default for per-app routes): always runs Windows VAD\Process_Loopback.
// - AllowEndpointMixedCapture (opt-in for explicit endpoint-mixed scenarios): uses event-driven
//   native WASAPI endpoint loopback with hardened session/system-sound/topology/feedback guards
//   and unified-timeline sample-aligned handoff to/from Process Loopback.
internal static unsafe partial class AppAudioCapture
{
    private const uint LoopbackFlag = 0x00020000u;
    private static readonly Guid CaptureClientIid = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    internal static CaptureIsolationMode SelectIsolationMode(bool allowEndpointLoopback) =>
        allowEndpointLoopback ? CaptureIsolationMode.AllowEndpointMixedCapture : CaptureIsolationMode.StrictProcessIsolation;

    internal static void Run(uint pid, Guid session, string sessionSuffix, Func<int, bool> isTargetProcess,
        Func<HashSet<string>> excludedEndpoints, AppCaptureController? controller, CancellationToken token,
        Action<CapturedPcm> packet, Action<CaptureStartInfo, Func<long>>? started,
        CaptureIsolationMode isolationMode = CaptureIsolationMode.StrictProcessIsolation,
        Func<bool>? allowEndpointMixedCapture = null,
        Func<int, bool>? canPassthroughNativeRate = null)
    {
        using var mta = new MtaScope();
        using var resume = new AutoResetEvent(false);
        void Wake() { try { resume.Set(); } catch (ObjectDisposedException) { } }
        WasapiRecovery.Resuming += Wake;
        try
        {
            RunLoop(pid, session, sessionSuffix, isTargetProcess, excludedEndpoints, controller, token,
                packet, started, resume, isolationMode, allowEndpointMixedCapture, canPassthroughNativeRate);
        }
        finally
        {
            controller?.Attach(null);
            controller?.SetTelemetryReader(null);
            WasapiRecovery.Resuming -= Wake;
        }
    }

    // Legacy overload kept for existing callers/benchmarks; maps boolean flag to CaptureIsolationMode.
    internal static void Run(uint pid, Guid session, string sessionSuffix, Func<int, bool> isTargetProcess,
        Func<HashSet<string>> excludedEndpoints, AppCaptureController? controller, CancellationToken token,
        Action<CapturedPcm> packet, Action<CaptureStartInfo, Func<long>>? started,
        bool allowExclusiveEndpoint) =>
        Run(pid, session, sessionSuffix, isTargetProcess, excludedEndpoints, controller, token, packet, started,
            allowExclusiveEndpoint ? CaptureIsolationMode.AllowEndpointMixedCapture : CaptureIsolationMode.StrictProcessIsolation);

    // ITU-R BS.775 compliant 5.1 / 7.1 float surround downmix to stereo with NaN/Inf sanitization
    // and soft-knee peak limiting so center dialogue and rear/side channels are never dropped.
    internal static void DownmixSurroundFloatToStereo(ReadOnlySpan<float> src, int channels, uint channelMask, Span<float> dstFloats)
    {
        const float CenterGain = 0.70710678f;   // -3 dB
        const float SurroundGain = 0.70710678f; // -3 dB
        const float Back71Gain = 0.5f;          // -6 dB when paired with side channels (0x63F)

        static float Clean(float v) => float.IsFinite(v) ? v : 0f;

        int frames = dstFloats.Length / 2;
        if (channels == 6 && (channelMask is 0x3F or 0x60F or 0))
        {
            for (int i = 0, s = 0; i < frames; i++, s += 6)
            {
                float c = Clean(src[s + 2]) * CenterGain;
                float l = Clean(src[s]) + c + Clean(src[s + 4]) * SurroundGain;
                float r = Clean(src[s + 1]) + c + Clean(src[s + 5]) * SurroundGain;
                dstFloats[i * 2] = ProcessLoopbackSupport.SoftLimitSample(l);
                dstFloats[i * 2 + 1] = ProcessLoopbackSupport.SoftLimitSample(r);
            }
            return;
        }
        if (channels == 8 && channelMask == 0x63F)
        {
            // Standard 7.1 Home Theater: FL, FR, FC, LFE, BL, BR, SL, SR
            for (int i = 0, s = 0; i < frames; i++, s += 8)
            {
                float c = Clean(src[s + 2]) * CenterGain;
                float l = Clean(src[s]) + c + Clean(src[s + 4]) * Back71Gain + Clean(src[s + 6]) * SurroundGain;
                float r = Clean(src[s + 1]) + c + Clean(src[s + 5]) * Back71Gain + Clean(src[s + 7]) * SurroundGain;
                dstFloats[i * 2] = ProcessLoopbackSupport.SoftLimitSample(l);
                dstFloats[i * 2 + 1] = ProcessLoopbackSupport.SoftLimitSample(r);
            }
            return;
        }
        if (channels == 8 && channelMask == 0xFF)
        {
            // 7.1 Wide: FL, FR, FC, LFE, BL, BR, FLC, FRC
            for (int i = 0, s = 0; i < frames; i++, s += 8)
            {
                float c = Clean(src[s + 2]) * CenterGain;
                float l = Clean(src[s]) + c + Clean(src[s + 4]) * SurroundGain + Clean(src[s + 6]) * CenterGain;
                float r = Clean(src[s + 1]) + c + Clean(src[s + 5]) * SurroundGain + Clean(src[s + 7]) * CenterGain;
                dstFloats[i * 2] = ProcessLoopbackSupport.SoftLimitSample(l);
                dstFloats[i * 2 + 1] = ProcessLoopbackSupport.SoftLimitSample(r);
            }
            return;
        }

        for (int i = 0, s = 0; i < frames; i++, s += channels)
        {
            dstFloats[i * 2] = Clean(src[s]);
            dstFloats[i * 2 + 1] = Clean(src[s + 1]);
        }
    }

    private static void RunLoop(uint pid, Guid session, string sessionSuffix, Func<int, bool> isTargetProcess,
        Func<HashSet<string>> excludedEndpoints, AppCaptureController? controller, CancellationToken token,
        Action<CapturedPcm> packet, Action<CaptureStartInfo, Func<long>>? started, AutoResetEvent resume,
        CaptureIsolationMode isolationMode, Func<bool>? allowEndpointMixedCapture,
        Func<int, bool>? canPassthroughNativeRate)
    {
        bool startedReported = false;
        long priorDiscontinuities = 0;
        ExclusiveEndpointLoopback? activeFast = null;
        ProcessCapture? activeProc = null;
        long ReadDiscontinuities() => Volatile.Read(ref priorDiscontinuities) +
            (activeFast?.Discontinuities ?? activeProc?.Discontinuities ?? 0);

        // Zero-overhead direct path for StrictProcessIsolation: no timeline history ring,
        // no packet cloning, no dispose queue, and no periodic timers or polling.
        // If the user explicitly opts into Endpoint Loopback at runtime, wake once via resume
        // and transition cleanly into the mixed-capture loop below.
        if (isolationMode != CaptureIsolationMode.AllowEndpointMixedCapture)
        {
            controller?.SetTelemetryReader(static () => new CaptureTelemetrySnapshot(
                CaptureActivePath.StrictProcess, EndpointFallbackReason.ConfigDisabled,
                null, CapturedPcm.SampleRate, false, 0, 0, 0, 0, 0, 0));
            bool promoted = RunStrictProcessLoop(pid, session, controller, token, packet, started, resume,
                allowEndpointMixedCapture, ReadDiscontinuities, p => activeProc = p,
                ref startedReported, ref priorDiscontinuities);
            if (!promoted) return;
        }

        using var bridge = new CaptureTimelineBridge();
        using var upgradeEvent = new AutoResetEvent(false);
        bool useEndpointFast = allowEndpointMixedCapture == null || allowEndpointMixedCapture();
        int retries = 0;
        bool previouslyStarted = startedReported;
        bool hasEmitted = false;
        ExclusiveEndpointLoopback? preopenedFast = null;
        ProcessCapture? preopenedProc = null;
        using var deferredDisposals = new CaptureDisposeQueue();
        var parallelOpener = new BoundedParallelOpener();
        object backoffGate = new();
        EndpointUpgradeBackoff upgradeBackoff = default;
        long nextUpgradeProbeTicks = 0;
        int upgradeProbeInFlight = 0;
        int probesSuspendedForSilence = 0;
        long lastNonSilentTick = 0;
        int activePath = (int)CaptureActivePath.ProcessFallback;
        int lastFallbackReason = (int)(useEndpointFast ? EndpointFallbackReason.None : EndpointFallbackReason.ConfigDisabled);
        long endpointSwitches = 0;
        string? lastSourceEndpointId = null;
        int lastSourceSampleRate = CapturedPcm.SampleRate;
        int lastNativeRatePassthrough = 0;

        upgradeBackoff.ArmInitial(Stopwatch.GetTimestamp());
        Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);

        controller?.SetTelemetryReader(() => new CaptureTelemetrySnapshot(
            (CaptureActivePath)Volatile.Read(ref activePath),
            (EndpointFallbackReason)Volatile.Read(ref lastFallbackReason),
            Volatile.Read(ref lastSourceEndpointId),
            Volatile.Read(ref lastSourceSampleRate),
            Volatile.Read(ref lastNativeRatePassthrough) != 0,
            Interlocked.Read(ref endpointSwitches),
            bridge.AlignedHandoffs,
            bridge.SilentHandoffs,
            bridge.UnalignedFallbacks,
            bridge.PacedOverflowEvents,
            bridge.PacedOverflowFrames));

        void RecordFallbackReason(EndpointFallbackReason reason)
        {
            if (reason != EndpointFallbackReason.None)
                Volatile.Write(ref lastFallbackReason, (int)reason);
        }

        void DeferDispose(IDisposable? obj)
        {
            if (obj != null) deferredDisposals.Enqueue(obj);
        }

        void EmitBridged(CapturedPcm pcm)
        {
            hasEmitted = true;
            if (!pcm.Silent)
            {
                long arrival = pcm.Timing.Arrival;
                Volatile.Write(ref lastNonSilentTick, arrival);
                if (Interlocked.Exchange(ref probesSuspendedForSilence, 0) != 0)
                {
                    lock (backoffGate)
                    {
                        upgradeBackoff.NotifyAudioResumed(arrival);
                        Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                    }
                }
            }
            bridge.Emit(pcm, packet);
        }

        bool CanAutoUpgrade() => allowEndpointMixedCapture != null && allowEndpointMixedCapture();

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (useEndpointFast && (allowEndpointMixedCapture == null || allowEndpointMixedCapture()))
                {
                    ExclusiveEndpointLoopback? fast = preopenedFast;
                    preopenedFast = null;
                    EndpointFallbackReason findReason = EndpointFallbackReason.None;
                    string? sourceEndpointId = fast?.EndpointId
                        ?? TryFindExclusiveEndpoint(isTargetProcess, excludedEndpoints(), sessionSuffix, out findReason);
                    if (sourceEndpointId != null)
                    {
                        long openedAt = Stopwatch.GetTimestamp();
                        int controlledFallback = 0;
                        try
                        {
                            bool alreadyRunning = fast != null;
                            fast ??= new ExclusiveEndpointLoopback(sourceEndpointId, session, sessionSuffix,
                                isTargetProcess, excludedEndpoints, canPassthroughNativeRate, token, resume);
                            try
                            {
                                var thisStream = fast;
                                controller?.Attach(thisStream.RevalidateSinks, onRequestFallback: () =>
                                {
                                    Interlocked.Exchange(ref controlledFallback, 1);
                                    thisStream.WakeForHandoff();
                                });
                                try
                                {
                                    if (allowEndpointMixedCapture != null && !allowEndpointMixedCapture())
                                    {
                                        RecordFallbackReason(EndpointFallbackReason.ConfigDisabled);
                                        useEndpointFast = false;
                                        continue;
                                    }
                                    if (!alreadyRunning)
                                    {
                                        fast.Start();
                                        if (!fast.ConfirmExclusiveAfterStart())
                                        {
                                            RecordFallbackReason(fast.InvalidationReason);
                                            useEndpointFast = false;
                                            lock (backoffGate)
                                            {
                                                upgradeBackoff.RecordEndpointFallback(Stopwatch.GetTimestamp(), 0, controlledFallback: false);
                                                Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                            }
                                            continue;
                                        }
                                    }
                                    else if (fast.Invalidated || excludedEndpoints().Contains(sourceEndpointId))
                                    {
                                        RecordFallbackReason(fast.Invalidated ? fast.InvalidationReason : EndpointFallbackReason.SinkConflict);
                                        useEndpointFast = false;
                                        lock (backoffGate)
                                        {
                                            upgradeBackoff.RecordEndpointFallback(Stopwatch.GetTimestamp(), 0, controlledFallback: false);
                                            Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                        }
                                        continue;
                                    }
                                    previouslyStarted = true;
                                    activeFast = fast;
                                    Volatile.Write(ref activePath, (int)CaptureActivePath.EndpointLoopback);
                                    Volatile.Write(ref lastFallbackReason, (int)EndpointFallbackReason.None);
                                    Volatile.Write(ref lastSourceEndpointId, sourceEndpointId);
                                    Volatile.Write(ref lastSourceSampleRate, fast.SourceSampleRate);
                                    Volatile.Write(ref lastNativeRatePassthrough, fast.NativeRatePassthrough ? 1 : 0);
                                    Interlocked.Increment(ref endpointSwitches);
                                    if (!startedReported)
                                    {
                                        startedReported = true;
                                        started?.Invoke(new(true, true, sourceEndpointId), ReadDiscontinuities);
                                    }
                                    using var priority = AudioThreadPriority.Enter(proAudio: true);
                                    bool startupCheckDone = alreadyRunning;
                                    if (alreadyRunning) fast.DrainShared(EmitBridged, allowNativeRate: !bridge.HasPendingTransition);
                                    while (fast.WaitForPacket(startupCheckDone ? Timeout.Infinite : 90, out bool timedOut))
                                    {
                                        if (timedOut)
                                        {
                                            if (!startupCheckDone && IsTargetActiveOn(sourceEndpointId, isTargetProcess, sessionSuffix))
                                            {
                                                RecordFallbackReason(EndpointFallbackReason.StartupSilentTimeout);
                                                useEndpointFast = false;
                                                break;
                                            }
                                            startupCheckDone = true;
                                            continue;
                                        }
                                        bool allowNative = !bridge.HasPendingTransition;
                                        if (fast.DrainShared(EmitBridged, allowNativeRate: allowNative)) startupCheckDone = true;
                                        Volatile.Write(ref lastNativeRatePassthrough, fast.NativeRatePassthrough && allowNative ? 1 : 0);
                                        if (fast.Invalidated) break;
                                    }
                                    bool requested = Volatile.Read(ref controlledFallback) != 0;
                                    if (fast.Invalidated || !useEndpointFast || requested)
                                    {
                                        RecordFallbackReason(requested
                                            ? EndpointFallbackReason.ConfigDisabled
                                            : fast.InvalidationReason);
                                        useEndpointFast = false;
                                        long endpointMs = (long)Stopwatch.GetElapsedTime(openedAt).TotalMilliseconds;
                                        lock (backoffGate)
                                        {
                                            upgradeBackoff.RecordEndpointFallback(Stopwatch.GetTimestamp(), endpointMs, requested);
                                            Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                        }
                                        if (requested && !fast.Invalidated && hasEmitted)
                                        {
                                            // Keep draining a valid stream while the replacement activates.
                                            preopenedProc = TryParallelFallbackToProcess(fast, pid, session, bridge, packet,
                                                parallelOpener, token, resume, upgradeEvent);
                                            if (preopenedProc != null)
                                            {
                                                // Offload COM notification teardown from the live capture thread.
                                                DeferDispose(fast);
                                                fast = null;
                                            }
                                        }
                                        else if (hasEmitted)
                                        {
                                            bridge.BeginHandoff(toHigherLatency: true);
                                        }
                                        continue;
                                    }
                                    continue;
                                }
                                finally { controller?.Attach(null); }
                            }
                            finally
                            {
                                Interlocked.Add(ref priorDiscontinuities, activeFast?.Discontinuities ?? 0);
                                activeFast = null;
                                Volatile.Write(ref lastNativeRatePassthrough, 0);
                                fast?.Dispose();
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception error) when (error is COMException or InvalidDataException or InvalidOperationException)
                        {
                            RecordFallbackReason(EndpointFallbackReason.ComError);
                            long endpointMs = (long)Stopwatch.GetElapsedTime(openedAt).TotalMilliseconds;
                            if (endpointMs > 5_000) retries = 0;
                            useEndpointFast = false;
                            lock (backoffGate)
                            {
                                upgradeBackoff.RecordEndpointFallback(Stopwatch.GetTimestamp(), endpointMs, controlledFallback: false);
                                Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                            }
                            if (hasEmitted) bridge.BeginHandoff(toHigherLatency: true);
                            continue;
                        }
                    }
                    RecordFallbackReason(findReason);
                    useEndpointFast = false;
                    lock (backoffGate)
                    {
                        upgradeBackoff.ArmInitial(Stopwatch.GetTimestamp());
                        Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                    }
                }
                else
                {
                    if (allowEndpointMixedCapture != null && !allowEndpointMixedCapture())
                        RecordFallbackReason(EndpointFallbackReason.ConfigDisabled);
                    useEndpointFast = false;
                }

                // Standard per-process loopback path.
                long procOpenedAt = Stopwatch.GetTimestamp();
                Volatile.Write(ref activePath, (int)CaptureActivePath.ProcessFallback);
                Volatile.Write(ref lastSourceSampleRate, CapturedPcm.SampleRate);
                Volatile.Write(ref lastNativeRatePassthrough, 0);
                Volatile.Write(ref probesSuspendedForSilence, 0);
                upgradeEvent.Reset();
                int upgradeRequested = 0;
                try
                {
                    bool procAlreadyStarted = preopenedProc != null;
                    ProcessCapture? capture = preopenedProc ?? new ProcessCapture(pid, session, token, excludeProcessTree: false,
                        resume: resume, extraWake: upgradeEvent);
                    preopenedProc = null;
                    try
                    {
                        void WakeUpgradeLoop()
                        {
                            try { upgradeEvent.Set(); } catch (ObjectDisposedException) { }
                        }
                        void OnFallbackSettingChanged()
                        {
                            if (allowEndpointMixedCapture != null && !allowEndpointMixedCapture())
                            {
                                RecordFallbackReason(EndpointFallbackReason.ConfigDisabled);
                                lock (backoffGate)
                                {
                                    upgradeBackoff.ArmInitial(Stopwatch.GetTimestamp());
                                    Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                }
                            }
                            WakeUpgradeLoop();
                        }
                        void RequestUpgrade()
                        {
                            if (allowEndpointMixedCapture != null && !allowEndpointMixedCapture()) return;
                            if (Interlocked.Exchange(ref upgradeRequested, 1) == 0) WakeUpgradeLoop();
                        }
                        void OnFallbackSinksOrTopologyChanged()
                        {
                            if (!CanAutoUpgrade()) return;
                            Volatile.Write(ref probesSuspendedForSilence, 0);
                            lock (backoffGate)
                            {
                                upgradeBackoff.NotifyTopologyChanged(Stopwatch.GetTimestamp());
                                Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                            }
                            WakeUpgradeLoop();
                        }
                        // Event-driven topology monitor while in ProcessFallback: zero polling,
                        // prompts a 1s debounced re-probe if devices or default output change.
                        FallbackTopologyWatch? topologyWatch = null;
                        IDisposable? topologySub = null;
                        if (allowEndpointMixedCapture != null)
                        {
                            topologyWatch = new FallbackTopologyWatch(OnFallbackSinksOrTopologyChanged);
                            try { topologySub = DeviceNotificationHub.Subscribe(topologyWatch); }
                            catch (COMException ex) { AudioDiagnosticHook.Record("Audio.Capture.FallbackTopologyWatch", ex); }
                        }
                        // Attach sink, fallback, and upgrade callbacks on the active ProcessCapture.
                        // Fallback while already in ProcessCapture wakes the wait so it drops to Timeout.Infinite immediately.
                        controller?.Attach(
                            onSinksChanged: allowEndpointMixedCapture != null ? OnFallbackSinksOrTopologyChanged : null,
                            onRequestFallback: OnFallbackSettingChanged,
                            onRequestUpgrade: RequestUpgrade);
                        try
                        {
                            if (!procAlreadyStarted) capture.Start();
                            previouslyStarted = true;
                            activeProc = capture;
                            if (!startedReported)
                            {
                                startedReported = true;
                                started?.Invoke(new(capture.EventDriven, false, null), ReadDiscontinuities);
                            }
                            using var priority = AudioThreadPriority.Enter(proAudio: true);
                            if (procAlreadyStarted) capture.DrainShared(EmitBridged);
                            while (true)
                            {
                                int processWaitMs = Timeout.Infinite;
                                if (CanAutoUpgrade())
                                {
                                    long now = Stopwatch.GetTimestamp();
                                    // Suspend periodic probing while target audio is paused/silent for >= 2s
                                    // (zero idle wakes and zero COM enumerations until playback resumes).
                                    if (EndpointUpgradeBackoff.IsSuspendedForSilence(now, Volatile.Read(ref lastNonSilentTick), procOpenedAt))
                                    {
                                        Volatile.Write(ref probesSuspendedForSilence, 1);
                                        processWaitMs = Timeout.Infinite;
                                    }
                                    else
                                    {
                                        long dueAt = Volatile.Read(ref nextUpgradeProbeTicks);
                                        if (now >= dueAt && Interlocked.CompareExchange(ref upgradeProbeInFlight, 1, 0) == 0)
                                        {
                                            // Push the next deadline forward before queuing the ThreadPool probe
                                            // so the capture loop neither busy-spins nor launches overlapping probes.
                                            lock (backoffGate)
                                            {
                                                int delay = upgradeBackoff.CurrentDelayMs > 0
                                                    ? upgradeBackoff.CurrentDelayMs
                                                    : EndpointUpgradeBackoff.InitialDelayMs;
                                                Volatile.Write(ref nextUpgradeProbeTicks, now + EndpointUpgradeBackoff.MsToTicks(delay));
                                            }
                                            ThreadPool.UnsafeQueueUserWorkItem(static probe => probe(), () =>
                                            {
                                                try
                                                {
                                                    if (token.IsCancellationRequested || !CanAutoUpgrade()) return;
                                                    using var mta = new MtaScope();
                                                    string? candidate = TryFindExclusiveEndpoint(isTargetProcess, excludedEndpoints(), sessionSuffix, out var reason);
                                                    if (candidate != null && !token.IsCancellationRequested && CanAutoUpgrade())
                                                    {
                                                        if (controller != null) controller.RequestUpgradeToEndpoint();
                                                        else RequestUpgrade();
                                                    }
                                                    else
                                                    {
                                                        RecordFallbackReason(reason);
                                                        lock (backoffGate)
                                                        {
                                                            upgradeBackoff.RecordProbeFailure(Stopwatch.GetTimestamp());
                                                            Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                                        }
                                                    }
                                                }
                                                catch (Exception ex)
                                                {
                                                    RecordFallbackReason(EndpointFallbackReason.ComError);
                                                    AudioDiagnosticHook.Record("Audio.Capture.UpgradeProbe", ex);
                                                    lock (backoffGate)
                                                    {
                                                        upgradeBackoff.RecordProbeFailure(Stopwatch.GetTimestamp());
                                                        Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                                    }
                                                }
                                                finally
                                                {
                                                    Volatile.Write(ref upgradeProbeInFlight, 0);
                                                }
                                            }, preferLocal: false);
                                        }
                                        lock (backoffGate)
                                        {
                                            processWaitMs = Volatile.Read(ref upgradeProbeInFlight) != 0
                                                ? Math.Clamp(upgradeBackoff.CurrentDelayMs > 0 ? upgradeBackoff.CurrentDelayMs : EndpointUpgradeBackoff.InitialDelayMs,
                                                    250, EndpointUpgradeBackoff.MaxDelayMs)
                                                : Math.Max(50, upgradeBackoff.RemainingWaitMs(now));
                                        }
                                    }
                                }

                                if (!capture.WaitForPacket(processWaitMs, out bool processTimedOut)) break;
                                if (!processTimedOut || !capture.EventDriven) capture.DrainShared(EmitBridged);

                                if (Volatile.Read(ref upgradeRequested) != 0)
                                {
                                    Interlocked.Exchange(ref upgradeRequested, 0);
                                    if (allowEndpointMixedCapture != null && !allowEndpointMixedCapture()) continue;
                                    preopenedFast = TryParallelUpgradeToEndpoint(capture, bridge, packet,
                                        session, sessionSuffix, isTargetProcess, excludedEndpoints, canPassthroughNativeRate,
                                        parallelOpener, token, resume, out var upgradeFailReason);
                                    if (preopenedFast != null)
                                    {
                                        useEndpointFast = true;
                                        DeferDispose(capture);
                                        capture = null;
                                        break;
                                    }
                                    RecordFallbackReason(upgradeFailReason);
                                    lock (backoffGate)
                                    {
                                        upgradeBackoff.RecordProbeFailure(Stopwatch.GetTimestamp());
                                        Volatile.Write(ref nextUpgradeProbeTicks, upgradeBackoff.NextProbeTicks);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            controller?.Attach(null);
                            topologyWatch?.Stop();
                            topologySub?.Dispose();
                        }
                    }
                    finally
                    {
                        Interlocked.Add(ref priorDiscontinuities, activeProc?.Discontinuities ?? 0);
                        activeProc = null;
                        capture?.Dispose();
                    }
                }
                catch (COMException error) when (!previouslyStarted && ProcessLoopbackSupport.IsUnsupported(error.HResult))
                {
                    throw ProcessLoopbackSupport.ReportUnavailable(error, false);
                }
                catch (Exception error) when (previouslyStarted &&
                    (error is TimeoutException || error is COMException com && WasapiRecovery.CanReopen(com)))
                {
                    if (Stopwatch.GetElapsedTime(procOpenedAt).TotalSeconds > 5) retries = 0;
                    if (++retries > 3) throw;
                    token.WaitHandle.WaitOne(retries switch { 1 => 80, 2 => 250, _ => 600 });
                }
            }
        }
        finally
        {
            preopenedFast?.Dispose();
            preopenedProc?.Dispose();
        }
    }

    private static bool RunStrictProcessLoop(uint pid, Guid session, AppCaptureController? controller,
        CancellationToken token, Action<CapturedPcm> packet, Action<CaptureStartInfo, Func<long>>? started,
        AutoResetEvent resume, Func<bool>? allowEndpointMixedCapture,
        Func<long> readDiscontinuities, Action<ProcessCapture?> setActive,
        ref bool startedReported, ref long priorDiscontinuities)
    {
        ProcessCapture? active = null;
        bool previouslyStarted = startedReported;
        int retries = 0;
        int promoteRequested = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (allowEndpointMixedCapture?.Invoke() == true && Volatile.Read(ref promoteRequested) != 0)
                return true;
            long openedAt = Stopwatch.GetTimestamp();
            try
            {
                using var capture = new ProcessCapture(pid, session, token, excludeProcessTree: false, resume: resume);
                if (controller != null && allowEndpointMixedCapture != null)
                {
                    controller.Attach(null, onRequestUpgrade: () =>
                    {
                        if (allowEndpointMixedCapture() && Interlocked.Exchange(ref promoteRequested, 1) == 0)
                        {
                            try { resume.Set(); } catch (ObjectDisposedException) { }
                        }
                    });
                }
                try
                {
                    // Close the startup race window if the user toggled opt-in on before Attach completed.
                    if (allowEndpointMixedCapture?.Invoke() == true)
                        return true;
                    capture.Start();
                    previouslyStarted = true;
                    active = capture;
                    setActive(capture);
                    if (!startedReported)
                    {
                        startedReported = true;
                        started?.Invoke(new(capture.EventDriven, false, null), readDiscontinuities);
                    }
                    using var priority = AudioThreadPriority.Enter(proAudio: true);
                    while (capture.WaitForPacket(Timeout.Infinite)) capture.DrainShared(packet);
                }
                finally
                {
                    controller?.Attach(null);
                }
                if (Volatile.Read(ref promoteRequested) != 0 && allowEndpointMixedCapture?.Invoke() == true)
                    return true;
            }
            catch (COMException error) when (!previouslyStarted && ProcessLoopbackSupport.IsUnsupported(error.HResult))
            {
                throw ProcessLoopbackSupport.ReportUnavailable(error, false);
            }
            catch (Exception error) when (previouslyStarted &&
                (error is TimeoutException || error is COMException com && WasapiRecovery.CanReopen(com)))
            {
                if (Stopwatch.GetElapsedTime(openedAt).TotalSeconds > 5) retries = 0;
                if (++retries > 3) throw;
                token.WaitHandle.WaitOne(retries switch { 1 => 80, 2 => 250, _ => 600 });
            }
            finally
            {
                Interlocked.Add(ref priorDiscontinuities, active?.Discontinuities ?? 0);
                active = null;
                setActive(null);
            }
        }
    }

    // Keep draining the valid stream while activating the replacement on the bounded MTA opener.
    // Publication and abandonment share one lock; a late opener owns its own cleanup.
    private static ProcessCapture? TryParallelFallbackToProcess(ExclusiveEndpointLoopback fast, uint pid, Guid session,
        CaptureTimelineBridge bridge, Action<CapturedPcm> downstream, BoundedParallelOpener parallelOpener,
        CancellationToken token, WaitHandle resume, WaitHandle extraWake)
    {
        ProcessCapture? openedProc = null;
        using var openDone = new ManualResetEvent(false);
        bool abandoned = false;

        bool started = parallelOpener.TryStart(() =>
        {
            ProcessCapture? p = null;
            try
            {
                p = new ProcessCapture(pid, session, token, excludeProcessTree: false, resume: resume, extraWake: extraWake);
                p.Start();
                lock (openDone)
                {
                    if (!abandoned && !token.IsCancellationRequested)
                    {
                        openedProc = p;
                        p = null;
                    }
                }
                p?.Dispose();
            }
            catch { p?.Dispose(); }
            finally { try { openDone.Set(); } catch (ObjectDisposedException) { } }
        });
        if (!started)
        {
            bridge.BeginHandoff(toHigherLatency: true);
            return null;
        }

        ProcessCapture? proc = null;
        try
        {
            Action<CapturedPcm> deliver = pcm => bridge.Emit(pcm, downstream);
            var sw = Stopwatch.StartNew();
            WaitHandle[] openWaits = [openDone, fast.BufferEvent, token.WaitHandle];
            while (sw.ElapsedMilliseconds < 600 && !token.IsCancellationRequested)
            {
                fast.DrainShared(deliver, allowNativeRate: false);
                int w = WaitHandle.WaitAny(openWaits, 15);
                if (w == 0 || w == 2) break;
            }
            lock (openDone)
            {
                abandoned = true;
                proc = openedProc;
                openedProc = null;
            }
            if (proc == null || token.IsCancellationRequested)
            {
                bridge.BeginHandoff(toHigherLatency: true);
                return null;
            }

            WaitHandle[] readyWaits = [proc.BufferEvent, fast.BufferEvent, token.WaitHandle];
            bool procReady = false;
            long waitStart = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds < 70 && !token.IsCancellationRequested)
            {
                if (fast.Invalidated) break;
                fast.DrainShared(deliver, allowNativeRate: false);
                int w = WaitHandle.WaitAny(readyWaits, 15);
                if (w == 0) { procReady = true; break; }
                if (w == 2) break;
            }
            token.ThrowIfCancellationRequested();
            fast.DrainShared(deliver, allowNativeRate: false);
            bridge.BeginHandoff(toHigherLatency: true);
            if (procReady) proc.DrainShared(deliver);
            var accepted = proc;
            proc = null;
            return accepted;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            bridge.BeginHandoff(toHigherLatency: true);
            return null;
        }
        finally
        {
            lock (openDone) abandoned = true;
            openedProc?.Dispose();
            proc?.Dispose();
        }
    }

    // Upgrade only with an aligned tail and a still-valid destination. Keep ProcessLB
    // running through discovery, confirmation and correlation of the future buffer.
    private static ExclusiveEndpointLoopback? TryParallelUpgradeToEndpoint(ProcessCapture proc,
        CaptureTimelineBridge bridge, Action<CapturedPcm> downstream, Guid session, string sessionSuffix,
        Func<int, bool> isTargetProcess, Func<HashSet<string>> excludedEndpoints,
        Func<int, bool>? canPassthroughNativeRate, BoundedParallelOpener parallelOpener,
        CancellationToken token, WaitHandle resume, out EndpointFallbackReason failReason)
    {
        failReason = EndpointFallbackReason.None;
        ExclusiveEndpointLoopback? openedFast = null;
        EndpointFallbackReason openFailReason = EndpointFallbackReason.None;
        using var openDone = new ManualResetEvent(false);
        bool abandoned = false;

        bool started = parallelOpener.TryStart(() =>
        {
            ExclusiveEndpointLoopback? f = null;
            try
            {
                string? endpointId = TryFindExclusiveEndpoint(isTargetProcess, excludedEndpoints(), sessionSuffix, out var findReason);
                if (endpointId == null || Volatile.Read(ref abandoned) || token.IsCancellationRequested)
                {
                    openFailReason = findReason;
                    return;
                }
                f = new ExclusiveEndpointLoopback(endpointId, session, sessionSuffix,
                    isTargetProcess, excludedEndpoints, canPassthroughNativeRate, token, resume);
                f.Start();
                if (f.ConfirmExclusiveAfterStart())
                {
                    lock (openDone)
                    {
                        if (!abandoned && !token.IsCancellationRequested)
                        {
                            openedFast = f;
                            f = null;
                        }
                    }
                }
                else
                {
                    openFailReason = f.InvalidationReason;
                }
                f?.Dispose();
            }
            catch { openFailReason = EndpointFallbackReason.ComError; f?.Dispose(); }
            finally { try { openDone.Set(); } catch (ObjectDisposedException) { } }
        });
        if (!started)
        {
            failReason = EndpointFallbackReason.ComError;
            return null;
        }

        ExclusiveEndpointLoopback? fast = null;
        float[]? futureBuf = null;
        try
        {
            // Phase 1: Drain ProcessCapture continuously while EndpointLB discovers/opens/confirms.
            Action<CapturedPcm> deliver = pcm => bridge.Emit(pcm, downstream);
            var openSw = Stopwatch.StartNew();
            WaitHandle[] openWaits = [openDone, proc.BufferEvent, token.WaitHandle];
            while (openSw.ElapsedMilliseconds < 600 && !token.IsCancellationRequested)
            {
                proc.DrainShared(deliver);
                int w = WaitHandle.WaitAny(openWaits, 15);
                if (w == 0 || w == 2) break;
            }
            lock (openDone)
            {
                abandoned = true;
                fast = openedFast;
                openedFast = null;
            }
            if (fast == null || fast.Invalidated || token.IsCancellationRequested)
            {
                failReason = fast?.InvalidationReason ?? openFailReason;
                return null;
            }

            // Phase 2: Capture EndpointLB in parallel (at 48 kHz during correlation) while continuing
            // to emit ProcessLB smoothly, until ProcessLB's tail anchor appears in futureBuf.
            futureBuf = ArrayPool<float>.Shared.Rent(CapturedPcm.SampleRate * 280 / 1000 * 2); // 280 ms staging
            int futureFrames = 0;
            int lastSearchedFrames = 0;
            CaptureTiming lastFastTiming = default;
            var sw = Stopwatch.StartNew();

            void CollectFast(CapturedPcm pcm)
            {
                if (futureFrames > 0 && lastFastTiming.Generation != pcm.Timing.Generation)
                {
                    futureFrames = 0;
                    lastSearchedFrames = 0;
                }
                lastFastTiming = pcm.Timing;
                int copy = Math.Min(pcm.Frames, (futureBuf.Length / 2) - futureFrames);
                if (copy <= 0) return;
                if (pcm.Silent) futureBuf.AsSpan(futureFrames * 2, copy * 2).Clear();
                else pcm.Span[..(copy * 2)].CopyTo(futureBuf.AsSpan(futureFrames * 2));
                futureFrames += copy;
            }

            WaitHandle[] waits = [fast.BufferEvent, proc.BufferEvent, token.WaitHandle];
            Action<CapturedPcm> collect = CollectFast;
            const int MinSearchFrames = CapturedPcm.SampleRate * 45 / 1000;
            const int SearchStrideFrames = CapturedPcm.SampleRate / 100; // search at most once per 10 ms of new endpoint audio
            while (sw.ElapsedMilliseconds < 220 && !token.IsCancellationRequested && !fast.Invalidated)
            {
                fast.DrainShared(collect, allowNativeRate: false);
                proc.DrainShared(deliver);

                if (futureFrames >= MinSearchFrames && (lastSearchedFrames == 0 || futureFrames - lastSearchedFrames >= SearchStrideFrames))
                {
                    lastSearchedFrames = futureFrames;
                    if (bridge.TryFindTailInFutureBuffer(futureBuf, futureFrames, out int matchEnd))
                    {
                        if (fast.Invalidated || token.IsCancellationRequested || excludedEndpoints().Contains(fast.EndpointId))
                        {
                            failReason = fast.Invalidated ? fast.InvalidationReason : EndpointFallbackReason.SinkConflict;
                            return null;
                        }
                        int remain = Math.Max(0, futureFrames - matchEnd);
                        bridge.QueuePacedUpgradeRemainder(
                            remain > 0 ? futureBuf.AsSpan(matchEnd * 2, remain * 2) : ReadOnlySpan<float>.Empty,
                            remain, lastFastTiming);
                        var accepted = fast;
                        fast = null;
                        return accepted;
                    }
                }
                int w = WaitHandle.WaitAny(waits, 15);
                if (w == 2) break;
            }
            failReason = fast.Invalidated ? fast.InvalidationReason : EndpointFallbackReason.AlignmentFailed;
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            failReason = EndpointFallbackReason.ComError;
            return null;
        }
        finally
        {
            lock (openDone) abandoned = true;
            openedFast?.Dispose();
            fast?.Dispose();
            if (futureBuf != null) ArrayPool<float>.Shared.Return(futureBuf);
        }
    }

    internal static string? TryFindExclusiveEndpoint(Func<int, bool> isTargetProcess,
        HashSet<string> excludedEndpoints, string sessionSuffix) =>
        TryFindExclusiveEndpoint(isTargetProcess, excludedEndpoints, sessionSuffix, out _);

    internal static string? TryFindExclusiveEndpoint(Func<int, bool> isTargetProcess,
        HashSet<string> excludedEndpoints, string sessionSuffix, out EndpointFallbackReason reason)
    {
        reason = EndpointFallbackReason.None;
        try
        {
            using var endpoints = new Endpoints();
            string? candidate = null;
            int targetEndpointCount = 0;
            bool candidateContaminated = false;
            bool candidateSystemSound = false;
            bool incomplete = false;

            // Lightweight active walk: skips OpenPropertyStore and duplicate IMMDevice opens,
            // and fails closed if any endpoint or session fails to enumerate completely.
            bool walked = endpoints.ForEachActiveDevice(Flow.Render, (epId, dev) =>
            {
                bool targetHere = false;
                bool otherHere = false;
                bool systemSoundHere = false;
                try
                {
                    bool complete = Endpoints.TryVisitSessions(dev, (sessionPid, state, control) =>
                    {
                        if (state != 1 || IsOwnLoopback(sessionPid, control, sessionSuffix)) return;
                        if (IsSystemSoundsSession(control) || sessionPid == 0)
                        {
                            otherHere = true;
                            systemSoundHere = true;
                            return;
                        }
                        if (sessionPid == (uint)Environment.ProcessId)
                        {
                            otherHere = true;
                            return;
                        }
                        if (sessionPid <= int.MaxValue && isTargetProcess((int)sessionPid))
                            targetHere = true;
                        else
                            otherHere = true;
                    });
                    if (!complete)
                    {
                        incomplete = true;
                        return false;
                    }
                }
                catch (COMException ex)
                {
                    AudioDiagnosticHook.Record("Audio.Capture.FindExclusiveEndpoint", ex);
                    if (IsEndpointAudioGraphUnavailable(dev, ex.HResult))
                        return true;
                    incomplete = true;
                    return false;
                }

                if (targetHere)
                {
                    targetEndpointCount++;
                    if (targetEndpointCount > 1) return false; // Target plays on multiple endpoints -> must use Process Loopback.
                    candidate = epId;
                    candidateContaminated = otherHere;
                    candidateSystemSound = systemSoundHere;
                }
                return true;
            });

            if (!walked || incomplete) { reason = EndpointFallbackReason.IncompleteEnumeration; return null; }
            if (targetEndpointCount > 1) { reason = EndpointFallbackReason.TargetMultiEndpoint; return null; }
            if (candidate == null) { reason = EndpointFallbackReason.TargetNotActive; return null; }
            if (candidateContaminated)
            {
                reason = candidateSystemSound ? EndpointFallbackReason.SystemSound : EndpointFallbackReason.ForeignSession;
                return null;
            }
            if (excludedEndpoints.Contains(candidate)) { reason = EndpointFallbackReason.SinkConflict; return null; }

            using var devCheck = endpoints.Open(candidate);
            if (SharedAudioBuffers.TryReadEnginePeriods(devCheck, out uint curP, out uint defP) &&
                curP < defP && SharedAudioBuffers.IsShortPeriodLoopbackKnownBroken(candidate))
            {
                reason = EndpointFallbackReason.ShortPeriodBroken;
                return null;
            }

            using var ac = Endpoints.Activate(devCheck, Endpoints.AudioClient);
            nint mix = 0;
            try
            {
                int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)ac.Slot(8))(ac.Handle, &mix);
                if (hr < 0 || mix == 0) { reason = EndpointFallbackReason.FormatUnsupported; return null; }
                if (!SharedAudioBuffers.TryDescribeMix((PcmFormat*)mix, allowSurround: true, out PcmFormat desc, out _))
                {
                    reason = EndpointFallbackReason.FormatUnsupported;
                    return null;
                }
                if (desc.Rate is < 8_000 or > 192_000) { reason = EndpointFallbackReason.FormatUnsupported; return null; }
                return candidate;
            }
            finally { Marshal.FreeCoTaskMem(mix); }
        }
        catch (COMException ex)
        {
            AudioDiagnosticHook.Record("Audio.Capture.InspectExclusiveEndpoint", ex);
            reason = EndpointFallbackReason.ComError;
            return null;
        }
    }

    internal static bool IsEndpointAudioGraphUnavailable(int hresult, Func<bool> isMixFormatUnavailable)
    {
        const int REGDB_E_CLASSNOTREG = unchecked((int)0x80040154);
        const int E_NOTIMPL = unchecked((int)0x80004001);
        const int ERROR_NOT_FOUND = unchecked((int)0x80070490);
        const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
        const int AUDCLNT_E_ENDPOINT_CREATE_FAILED = unchecked((int)0x8889000F);

        if (hresult is not (REGDB_E_CLASSNOTREG or E_NOTIMPL or ERROR_NOT_FOUND
            or AUDCLNT_E_DEVICE_INVALIDATED or AUDCLNT_E_ENDPOINT_CREATE_FAILED))
            return false;

        return isMixFormatUnavailable();
    }

    private static bool IsEndpointAudioGraphUnavailable(Com dev, int hresult) =>
        IsEndpointAudioGraphUnavailable(hresult, () =>
        {
            try
            {
                using var ac = Endpoints.Activate(dev, Endpoints.AudioClient);
                nint mix = 0;
                try
                {
                    int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)ac.Slot(8))(ac.Handle, &mix);
                    return hr < 0 || mix == 0;
                }
                finally { if (mix != 0) Marshal.FreeCoTaskMem(mix); }
            }
            catch (COMException)
            {
                return true;
            }
        });

    private static bool IsTargetActiveOn(string endpointId, Func<int, bool> isTargetProcess, string sessionSuffix)
    {
        try
        {
            using var endpoints = new Endpoints();
            using var dev = endpoints.Open(endpointId);
            bool active = false;
            bool complete = Endpoints.TryVisitSessions(dev, (sessionPid, state, control) =>
            {
                if (state == 1 && !IsOwnLoopback(sessionPid, control, sessionSuffix) &&
                    !IsSystemSoundsSession(control) && sessionPid > 0 &&
                    sessionPid <= int.MaxValue && isTargetProcess((int)sessionPid))
                    active = true;
            });
            return complete && active;
        }
        catch (COMException ex) { AudioDiagnosticHook.Record("Audio.Capture.TargetActiveCheck", ex); return false; }
    }

    private static bool IsSystemSoundsSession(Com control)
    {
        try
        {
            using var control2 = control.Query(Endpoints.SessionControl2);
            // Only S_FALSE positively identifies a non-system session. A failed query
            // must not make an unknown session eligible for the mixed fast path.
            return ((delegate* unmanaged[Stdcall]<nint, int>)control2.Slot(15))(control2.Handle) != 1;
        }
        catch (COMException ex) { AudioDiagnosticHook.Record("Audio.Capture.SystemSoundsCheck", ex); return true; }
    }

    internal static bool IsOwnLoopback(uint pid, Com control, string sessionSuffix)
    {
        if (pid != (uint)Environment.ProcessId || string.IsNullOrEmpty(sessionSuffix)) return false;
        try
        {
            using var control2 = control.Query(Endpoints.SessionControl2);
            return Endpoints.SessionId(control2, instance: false).EndsWith(sessionSuffix, StringComparison.OrdinalIgnoreCase);
        }
        catch (COMException ex) { AudioDiagnosticHook.Record("Audio.Capture.OwnLoopbackCheck", ex); return false; }
    }

    private sealed class ExclusiveEndpointLoopback : AudioStream
    {
        private readonly string _endpointId;
        private readonly string _sessionSuffix;
        private readonly Func<int, bool> _isTargetProcess;
        private readonly Func<HashSet<string>> _excludedEndpoints;
        private readonly Func<int, bool>? _canPassthroughNativeRate;
        private readonly CancellationToken _token;
        private readonly AutoResetEvent _invalidateEvent = new(false);
        private readonly WaitHandle[] _waits;
        private readonly CapturedPcmPool _packets = new();
        private readonly PcmFormat _format;
        private readonly uint _channelMask;
        private readonly StereoResampler? _resampler;
        private readonly double _nominalStep;
        private float[]? _ring;
        private float[]? _scratch;
        private float[]? _downmixScratch;
        private int _ringHead, _ringFrames;
        private IsolationGuard? _guard;
        private AudioClockEstimate _clock;
        private static long _nextGeneration = 1_000_000;
        private long _generation = Interlocked.Increment(ref _nextGeneration), _sequence, _lastArrival;
        private long _timestampOffset = -1;
        private ulong _lastQpc;
        private int _invalidated;
        private int _invalidationReason;
        private int _nativeRateEligible;
        private bool _lastEmittedNativeRate;
        internal string EndpointId => _endpointId;
        internal int SourceSampleRate => (int)_format.Rate;
        internal bool NativeRatePassthrough => _format.Rate != CapturedPcm.SampleRate && Volatile.Read(ref _nativeRateEligible) != 0;
        internal bool Invalidated => Volatile.Read(ref _invalidated) != 0;
        internal EndpointFallbackReason InvalidationReason => (EndpointFallbackReason)Volatile.Read(ref _invalidationReason);
        internal long Discontinuities { get; private set; }

        internal ExclusiveEndpointLoopback(string endpointId, Guid session, string sessionSuffix,
            Func<int, bool> isTargetProcess, Func<HashSet<string>> excludedEndpoints,
            Func<int, bool>? canPassthroughNativeRate, CancellationToken token, WaitHandle resume)
        {
            _endpointId = endpointId;
            _sessionSuffix = sessionSuffix;
            _isTargetProcess = isTargetProcess;
            _excludedEndpoints = excludedEndpoints;
            _canPassthroughNativeRate = canPassthroughNativeRate;
            _token = token;
            _waits = [token.WaitHandle, _invalidateEvent, resume, BufferEvent];
            try
            {
                using var endpoints = new Endpoints();
                using var device = endpoints.Open(endpointId);
                Client = Endpoints.Activate(device, Endpoints.AudioClient);
                nint mix = 0;
                try
                {
                    Com.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Client.Slot(8))(Client.Handle, &mix), "GetMixFormat");
                    if (mix == 0 || !SharedAudioBuffers.TryDescribeMix((PcmFormat*)mix, allowSurround: true, out _format, out _channelMask))
                        throw new InvalidOperationException("Unsupported endpoint loopback mix format.");
                    int hr = SharedAudioBuffers.InitializeRaw(Client, (PcmFormat*)mix, LoopbackFlag, 0, session, BufferEvent);
                    if (hr < 0)
                    {
                        // SetEventHandle can fail after Initialize succeeded. A client can
                        // only be initialized once; retry with a clean activation.
                        Client.Dispose();
                        Client = Endpoints.Activate(device, Endpoints.AudioClient);
                        hr = SharedAudioBuffers.InitializeRaw(Client, (PcmFormat*)mix, LoopbackFlag, 200_000, session, BufferEvent);
                    }
                    Com.Check(hr, "IAudioClient.Initialize endpoint loopback");
                }
                finally { Marshal.FreeCoTaskMem(mix); }

                Service = Client.Service(14, CaptureClientIid);
                if (_format.Rate != CapturedPcm.SampleRate)
                {
                    _nominalStep = _format.Rate / (double)CapturedPcm.SampleRate;
                    _resampler = new StereoResampler(_nominalStep);
                    int ringFrames = Math.Max(4096, (int)_format.Rate / 4);
                    _ring = ArrayPool<float>.Shared.Rent(ringFrames * 2);
                    Volatile.Write(ref _nativeRateEligible, _canPassthroughNativeRate?.Invoke((int)_format.Rate) == true ? 1 : 0);
                }
                else _nominalStep = 1d;

                if (_resampler != null)
                    _scratch = ArrayPool<float>.Shared.Rent(Math.Max(4096, (int)_format.Rate / 10) * 2);

                _guard = new IsolationGuard(endpointId, sessionSuffix, isTargetProcess, Invalidate);
            }
            catch { Dispose(); throw; }
        }

        internal bool ConfirmExclusiveAfterStart()
        {
            if (Invalidated) return false;
            bool ok = CheckExclusiveSnapshot(out var reason);
            if (!ok) Invalidate(reason);
            return ok;
        }

        internal void RevalidateSinks()
        {
            if (_excludedEndpoints().Contains(_endpointId))
            {
                Invalidate(EndpointFallbackReason.SinkConflict);
                return;
            }
            if (_format.Rate != CapturedPcm.SampleRate)
                Volatile.Write(ref _nativeRateEligible, _canPassthroughNativeRate?.Invoke((int)_format.Rate) == true ? 1 : 0);
        }

        internal void Invalidate(EndpointFallbackReason reason = EndpointFallbackReason.ForeignSession)
        {
            if (reason != EndpointFallbackReason.None)
                Interlocked.CompareExchange(ref _invalidationReason, (int)reason, 0);
            if (Interlocked.Exchange(ref _invalidated, 1) == 0) WakeForHandoff();
        }

        internal void WakeForHandoff()
        {
            try { _invalidateEvent.Set(); } catch (ObjectDisposedException) { }
        }

        private bool CheckExclusiveSnapshot(out EndpointFallbackReason reason)
        {
            reason = EndpointFallbackReason.None;
            if (_excludedEndpoints().Contains(_endpointId))
            {
                reason = EndpointFallbackReason.SinkConflict;
                return false;
            }
            try
            {
                using var endpoints = new Endpoints();
                bool contaminated = false;
                bool systemSound = false;
                bool targetElsewhere = false;
                bool sourceActive = false;
                bool incomplete = false;

                bool walked = endpoints.ForEachActiveDevice(Flow.Render, (epId, dev) =>
                {
                    bool isSource = Ids.Equals(epId, _endpointId);
                    try
                    {
                        bool complete = Endpoints.TryVisitSessions(dev, (sessionPid, state, control) =>
                        {
                            if (state != 1 || IsOwnLoopback(sessionPid, control, _sessionSuffix)) return;
                            bool isSys = IsSystemSoundsSession(control) || sessionPid == 0;
                            bool isSysOrSelf = isSys || sessionPid == (uint)Environment.ProcessId;
                            bool isTarget = !isSysOrSelf && sessionPid <= int.MaxValue && _isTargetProcess((int)sessionPid);
                            if (isSource && !isTarget)
                            {
                                contaminated = true;
                                if (isSys) systemSound = true;
                            }
                            else if (isSource) sourceActive = true;
                            else if (!isSource && isTarget) targetElsewhere = true;
                        });
                        if (!complete)
                        {
                            incomplete = true;
                            return false;
                        }
                    }
                    catch (COMException ex)
                    {
                        if (!isSource && IsEndpointAudioGraphUnavailable(dev, ex.HResult))
                            return true;
                        incomplete = true;
                        return false;
                    }
                    return !(contaminated || targetElsewhere);
                });

                if (!walked || incomplete) { reason = EndpointFallbackReason.IncompleteEnumeration; return false; }
                if (contaminated)
                {
                    reason = systemSound ? EndpointFallbackReason.SystemSound : EndpointFallbackReason.ForeignSession;
                    return false;
                }
                if (targetElsewhere) { reason = EndpointFallbackReason.TargetMultiEndpoint; return false; }
                if (!sourceActive) { reason = EndpointFallbackReason.TargetNotActive; return false; }
                return !Invalidated;
            }
            catch (COMException)
            {
                reason = EndpointFallbackReason.ComError;
                return false;
            }
        }

        internal bool WaitForPacket(int timeoutMs, out bool timedOut)
        {
            timedOut = false;
            _token.ThrowIfCancellationRequested();
            if (Invalidated) return false;
            int signaled = WaitHandle.WaitAny(_waits, timeoutMs);
            _token.ThrowIfCancellationRequested();
            if (Invalidated || signaled == 1 || signaled == 2) return false;
            if (signaled == WaitHandle.WaitTimeout) { timedOut = true; return true; }
            return true;
        }

        internal bool DrainShared(Action<CapturedPcm> emit, bool allowNativeRate = true)
        {
            Com reader = Service!;
            bool deliveredAny = false;
            for (int drained = 0; drained < 64; drained++)
            {
                if (Invalidated || reader.UInt32(5) == 0) return deliveredAny;
                _token.ThrowIfCancellationRequested();
                nint data = 0;
                uint frames = 0, flags = 0;
                ulong position = 0, qpc = 0;
                int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, ulong*, ulong*, int>)reader.Slot(3))
                    (reader.Handle, &data, &frames, &flags, &position, &qpc);
                Com.Check(hr, "IAudioCaptureClient.GetBuffer");
                if (hr == 0x08890001 || frames == 0) return deliveredAny;
                if ((flags & 1) != 0) ++Discontinuities;
                bool silent = (flags & 2) != 0;

                CapturedPcm? packet = null;
                try
                {
                    try
                    {
                        if (!silent && data == 0) throw new InvalidDataException("Endpoint loopback packet has no PCM buffer.");
                        bool useNativeRate = _resampler == null ||
                            (allowNativeRate && (_canPassthroughNativeRate != null
                                ? _canPassthroughNativeRate((int)_format.Rate)
                                : Volatile.Read(ref _nativeRateEligible) != 0));
                        if (_resampler != null)
                        {
                            Volatile.Write(ref _nativeRateEligible, useNativeRate ? 1 : 0);
                            if (useNativeRate != _lastEmittedNativeRate)
                            {
                                _lastEmittedNativeRate = useNativeRate;
                                _generation = Interlocked.Increment(ref _nextGeneration);
                                _resampler.Reset();
                                _ringHead = _ringFrames = 0;
                            }
                        }
                        var timing = TrackTiming(flags, position, qpc);
                        if (useNativeRate)
                        {
                            int frameCount = checked((int)frames);
                            if (frameCount > (int)_format.Rate) throw new InvalidDataException("Unexpected loopback packet larger than one second.");
                            packet = _packets.Rent(frameCount, timing, silent, (int)_format.Rate);
                            var dstFloats = packet.Samples.AsSpan(0, frameCount * CapturedPcm.Channels);
                            if (silent) dstFloats.Clear();
                            else
                            {
                                ConvertDirect(data, frameCount, dstFloats);
                                if (!dstFloats.ContainsAnyExcept(0f)) packet.MarkSilent();
                            }
                        }
                        else
                        {
                            packet = ConvertResampled(data, (int)frames, silent, timing);
                        }
                    }
                    finally
                    {
                        Com.Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)reader.Slot(4))(reader.Handle, frames),
                            "IAudioCaptureClient.ReleaseBuffer");
                    }

                    if (Invalidated) return deliveredAny;
                    if (packet != null)
                    {
                        emit(packet);
                        deliveredAny = true;
                    }
                }
                finally { packet?.Release(); }
            }
            if (!Invalidated && reader.UInt32(5) != 0) BufferEvent.Set();
            return deliveredAny;
        }

        private void ConvertDirect(nint data, int frames, Span<float> dstFloats)
        {
            int ch = _format.Channels;
            if (_format.Tag == 3) // Float32
            {
                if (ch == 2)
                    ProcessLoopbackSupport.SanitizeFloat(new ReadOnlySpan<float>((void*)data, frames * 2), dstFloats);
                else
                    DownmixSurroundFloatToStereo(new ReadOnlySpan<float>((void*)data, frames * ch), ch, _channelMask, dstFloats);
            }
            else if (ch == 2) // PCM16 stereo
            {
                ProcessLoopbackSupport.Pcm16ToFloat(new ReadOnlySpan<short>((void*)data, frames * 2), dstFloats);
            }
            else
            {
                var src = new ReadOnlySpan<short>((void*)data, frames * ch);
                for (int i = 0, s = 0; i < frames; i++, s += ch)
                {
                    dstFloats[i * 2] = src[s] * (1f / 32768f);
                    dstFloats[i * 2 + 1] = src[s + 1] * (1f / 32768f);
                }
            }
        }

        private CapturedPcm? ConvertResampled(nint data, int frames, bool silent, CaptureTiming timing)
        {
            if (frames <= 0) return null;
            float[] ring = _ring!;
            int ringCapFrames = ring.Length / 2;
            int ch = _format.Channels;
            int srcOffsetFrames = 0;
            if (frames > ringCapFrames)
            {
                srcOffsetFrames = frames - ringCapFrames;
                frames = ringCapFrames;
            }
            int drop = Math.Max(0, _ringFrames + frames - ringCapFrames);
            if (drop > 0 || srcOffsetFrames > 0)
            {
                int buffered = Math.Min(drop, _ringFrames);
                _ringHead = (_ringHead + buffered * 2) % ring.Length;
                _ringFrames -= buffered;
                _resampler!.Reset();
            }
            int end = (_ringHead + _ringFrames * 2) % ring.Length;
            if (silent)
            {
                int count = frames * 2;
                int first = Math.Min(count, ring.Length - end);
                ring.AsSpan(end, first).Clear();
                if (count > first) ring.AsSpan(0, count - first).Clear();
            }
            else if (_format.Tag == 3)
            {
                var src = new ReadOnlySpan<float>((float*)data + srcOffsetFrames * ch, frames * ch);
                if (ch == 2)
                {
                    int idx = end;
                    for (int i = 0, s = 0; i < frames; i++, s += 2)
                    {
                        float l = src[s], r = src[s + 1];
                        ring[idx] = float.IsFinite(l) ? l : 0f;
                        ring[idx + 1] = float.IsFinite(r) ? r : 0f;
                        idx += 2;
                        if (idx == ring.Length) idx = 0;
                    }
                }
                else
                {
                    int needed = frames * 2;
                    if (_downmixScratch == null || _downmixScratch.Length < needed)
                    {
                        if (_downmixScratch != null) ArrayPool<float>.Shared.Return(_downmixScratch);
                        _downmixScratch = ArrayPool<float>.Shared.Rent(needed);
                    }
                    var stereo = _downmixScratch.AsSpan(0, needed);
                    DownmixSurroundFloatToStereo(src, ch, _channelMask, stereo);
                    int first = Math.Min(needed, ring.Length - end);
                    stereo[..first].CopyTo(ring.AsSpan(end, first));
                    if (needed > first) stereo[first..].CopyTo(ring);
                }
            }
            else
            {
                var src = new ReadOnlySpan<short>((short*)data + srcOffsetFrames * ch, frames * ch);
                int idx = end;
                for (int i = 0, s = 0; i < frames; i++, s += ch)
                {
                    ring[idx] = src[s] * (1f / 32768f);
                    ring[idx + 1] = src[s + 1] * (1f / 32768f);
                    idx += 2;
                    if (idx == ring.Length) idx = 0;
                }
            }
            _ringFrames += frames;

            int maxOutFrames = Math.Max(1, (int)Math.Ceiling(_ringFrames / _nominalStep) + 16);
            EnsureScratch(maxOutFrames * 2);
            var outFloat = _scratch!.AsSpan(0, maxOutFrames * 2);
            int produced = _resampler!.Read(ring, _ringHead, _ringFrames, outFloat, _nominalStep, out int used);
            _ringHead = (_ringHead + used * 2) % ring.Length;
            _ringFrames -= used;
            if (produced <= 0) return null;

            var packet = _packets.Rent(produced, timing, silent && _ringFrames == 0);
            var dstFloats = packet.Samples.AsSpan(0, produced * CapturedPcm.Channels);
            if (packet.Silent) dstFloats.Clear();
            else
            {
                ProcessLoopbackSupport.SanitizeFloat(outFloat[..(produced * 2)], dstFloats);
                if (!dstFloats.ContainsAnyExcept(0f)) packet.MarkSilent();
            }
            return packet;
        }

        private void EnsureScratch(int neededFloats)
        {
            if (_scratch != null && _scratch.Length >= neededFloats) return;
            if (_scratch != null) ArrayPool<float>.Shared.Return(_scratch);
            _scratch = ArrayPool<float>.Shared.Rent(neededFloats);
        }

        private CaptureTiming TrackTiming(uint flags, ulong position, ulong qpc)
        {
            long now = Stopwatch.GetTimestamp();
            ulong nowQpc = AudioClockEstimate.ToQpc(now);
            long sampleTime = now;
            bool valid = (flags & 4) == 0 && AudioClockEstimate.IsPlausible(qpc, nowQpc);
            bool clockMovedBack = valid && qpc < _lastQpc;
            bool discontinuity = (flags & 1) != 0;
            if (discontinuity || (_lastArrival != 0 && now - _lastArrival > Stopwatch.Frequency / 5) || clockMovedBack)
            {
                _generation = Interlocked.Increment(ref _nextGeneration);
                _clock = default;
                _lastQpc = 0;
                _resampler?.Reset();
                _ringHead = _ringFrames = 0;
            }
            _lastArrival = now;
            if (clockMovedBack || discontinuity) _timestampOffset = -1;
            if (valid)
            {
                _clock.Observe(position, qpc, _format.Rate);
                _lastQpc = qpc;
                long packetTick = (long)(qpc * (Stopwatch.Frequency / (double)TimeSpan.TicksPerSecond));
                long age = now - packetTick;
                if (age >= 0 && age < 5 * Stopwatch.Frequency)
                {
                    if (_timestampOffset < 0 || age < _timestampOffset) _timestampOffset = age;
                    sampleTime -= age - _timestampOffset;
                }
            }
            return new(now, sampleTime, _generation, ++_sequence, _clock.RateAt(nowQpc));
        }

        public override void Dispose()
        {
            _guard?.Dispose();
            _guard = null;
            base.Dispose();
            _invalidateEvent.Dispose();
            if (_ring != null) { ArrayPool<float>.Shared.Return(_ring); _ring = null; }
            if (_scratch != null) { ArrayPool<float>.Shared.Return(_scratch); _scratch = null; }
            if (_downmixScratch != null) { ArrayPool<float>.Shared.Return(_downmixScratch); _downmixScratch = null; }
        }
    }

    [GeneratedComClass]
    private sealed partial class FallbackTopologyWatch(Action onTopologyChanged) : IDeviceNotifications
    {
        private Action? _onTopologyChanged = onTopologyChanged;
        internal void Stop() => Interlocked.Exchange(ref _onTopologyChanged, null);
        public int OnDeviceStateChanged(nint id, uint state) { Volatile.Read(ref _onTopologyChanged)?.Invoke(); return 0; }
        public int OnDeviceAdded(nint id) { Volatile.Read(ref _onTopologyChanged)?.Invoke(); return 0; }
        public int OnDeviceRemoved(nint id) { Volatile.Read(ref _onTopologyChanged)?.Invoke(); return 0; }
        public int OnDefaultDeviceChanged(int flow, int role, nint id)
        {
            if (flow == 0) Volatile.Read(ref _onTopologyChanged)?.Invoke();
            return 0;
        }
        public int OnPropertyValueChanged(nint id, PropertyKey key)
        {
            if (id != 0 && DeviceBroadcast.IsFormatOrEnhancementKey(key))
                Volatile.Read(ref _onTopologyChanged)?.Invoke();
            return 0;
        }
    }

    [GeneratedComClass]
    private sealed partial class TopologyWatch(string sourceId, Action<EndpointFallbackReason> invalidate) : IDeviceNotifications
    {
        private Action<EndpointFallbackReason>? _invalidate = invalidate;
        internal void Stop() => Interlocked.Exchange(ref _invalidate, null);
        public int OnDeviceStateChanged(nint id, uint state)
        {
            // Ignore unrelated endpoints becoming disabled/unplugged; invalidate if our source changes
            // or if a new endpoint becomes ACTIVE (1) where the target app might start outputting.
            if (state == 1 || id == 0 || Ids.Equals(Marshal.PtrToStringUni(id), sourceId))
                Volatile.Read(ref _invalidate)?.Invoke(EndpointFallbackReason.TopologyChanged);
            return 0;
        }
        public int OnDeviceAdded(nint id) { Volatile.Read(ref _invalidate)?.Invoke(EndpointFallbackReason.TopologyChanged); return 0; }
        public int OnDeviceRemoved(nint id)
        {
            if (id == 0 || Ids.Equals(Marshal.PtrToStringUni(id), sourceId))
                Volatile.Read(ref _invalidate)?.Invoke(EndpointFallbackReason.TopologyChanged);
            return 0;
        }
        public int OnDefaultDeviceChanged(int flow, int role, nint id)
        {
            // Render default device changes can migrate the target app off our captured endpoint.
            if (flow == 0) Volatile.Read(ref _invalidate)?.Invoke(EndpointFallbackReason.TopologyChanged);
            return 0;
        }
        public int OnPropertyValueChanged(nint id, PropertyKey key)
        {
            // Only invalidate on format / SysFx / APO changes, never on volume/peak/icon metadata updates.
            if (id != 0 && DeviceBroadcast.IsFormatOrEnhancementKey(key) &&
                Ids.Equals(Marshal.PtrToStringUni(id), sourceId))
                Volatile.Read(ref _invalidate)?.Invoke(EndpointFallbackReason.TopologyChanged);
            return 0;
        }
    }

    [GeneratedComClass]
    private sealed partial class ActiveSessionWatch(Action<EndpointFallbackReason> invalidate, EndpointFallbackReason reason) : ISessionNotifications
    {
        private Action<EndpointFallbackReason>? _invalidate = invalidate;
        internal void Stop() => Interlocked.Exchange(ref _invalidate, null);
        public int OnDisplayNameChanged(nint name, nint context) => 0;
        public int OnIconPathChanged(nint path, nint context) => 0;
        public int OnSimpleVolumeChanged(float level, int mute, nint context) => 0;
        public int OnChannelVolumeChanged(uint count, nint levels, uint channel, nint context) => 0;
        public int OnGroupingParamChanged(nint grouping, nint context) => 0;
        public int OnStateChanged(int state)
        {
            if (state == 1) Volatile.Read(ref _invalidate)?.Invoke(reason);
            return 0;
        }
        public int OnSessionDisconnected(int reason) => 0;
    }

    private sealed class SessionEventSubscription : IDisposable
    {
        private readonly Com _control;
        private readonly ActiveSessionWatch _watch;
        private nint _ptr;
        internal SessionEventSubscription(Com control, Action<EndpointFallbackReason> invalidate, EndpointFallbackReason reason)
        {
            _control = control;
            _watch = new ActiveSessionWatch(invalidate, reason);
            _ptr = (nint)ComInterfaceMarshaller<ISessionNotifications>.ConvertToUnmanaged(_watch);
            try
            {
                Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)_control.Slot(10))(_control.Handle, _ptr),
                    "RegisterAudioSessionNotification");
            }
            catch
            {
                Com.Release(Interlocked.Exchange(ref _ptr, 0));
                throw;
            }
        }
        public void Dispose()
        {
            nint ptr = Interlocked.Exchange(ref _ptr, 0);
            if (ptr == 0) return;
            _watch.Stop();
            try { ((delegate* unmanaged[Stdcall]<nint, nint, int>)_control.Slot(11))(_control.Handle, ptr); }
            finally { Com.Release(ptr); }
        }
    }

    [GeneratedComClass]
    private sealed partial class SourceSessionCreatedWatch(string sessionSuffix, Func<int, bool> isTargetProcess, Action<EndpointFallbackReason> invalidate) : ISessionCreated
    {
        private Action<EndpointFallbackReason>? _invalidate = invalidate;
        internal void Stop() => Interlocked.Exchange(ref _invalidate, null);
        public int OnSessionCreated(nint borrowedSession)
        {
            var emit = Volatile.Read(ref _invalidate);
            if (emit == null) return 0;
            if (borrowedSession == 0) { emit(EndpointFallbackReason.ForeignSession); return 0; }
            Guid iid = Endpoints.SessionControl2;
            nint owned = 0;
            try
            {
                int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Com.Slot(borrowedSession, 0))(borrowedSession, &iid, &owned);
                if (hr < 0 || owned == 0) { emit(EndpointFallbackReason.ForeignSession); return 0; }
                if (((delegate* unmanaged[Stdcall]<nint, int>)Com.Slot(owned, 15))(owned) != 1) { emit(EndpointFallbackReason.SystemSound); return 0; }
                uint pid = 0;
                hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Com.Slot(owned, 14))(owned, &pid);
                if (hr != 0 || pid == 0) { emit(EndpointFallbackReason.SystemSound); return 0; }
                if (pid == (uint)Environment.ProcessId)
                {
                    if (!string.IsNullOrEmpty(sessionSuffix))
                    {
                        nint text = 0;
                        try
                        {
                            if (((delegate* unmanaged[Stdcall]<nint, nint*, int>)Com.Slot(owned, 12))(owned, &text) >= 0 && text != 0)
                            {
                                string id = Marshal.PtrToStringUni(text) ?? "";
                                if (id.EndsWith(sessionSuffix, StringComparison.OrdinalIgnoreCase)) return 0;
                            }
                        }
                        finally { Marshal.FreeCoTaskMem(text); }
                    }
                    // Any non-loopback session owned by SonicRoute itself (e.g. a render sink) would form a feedback loop.
                    emit(EndpointFallbackReason.SinkConflict);
                    return 0;
                }
                if (pid > int.MaxValue || !isTargetProcess((int)pid)) emit(EndpointFallbackReason.ForeignSession);
            }
            catch { emit(EndpointFallbackReason.ForeignSession); }
            finally { Com.Release(owned); }
            return 0;
        }
    }

    private sealed class SourceSessionCreationSubscription : IDisposable
    {
        private readonly Com _manager;
        private readonly SourceSessionCreatedWatch _sink;
        private nint _callback;
        internal SourceSessionCreationSubscription(Com device, string sessionSuffix, Func<int, bool> isTargetProcess, Action<EndpointFallbackReason> invalidate)
        {
            _manager = Endpoints.Activate(device, Endpoints.SessionManager);
            _sink = new(sessionSuffix, isTargetProcess, invalidate);
            bool registered = false;
            try
            {
                _callback = (nint)ComInterfaceMarshaller<ISessionCreated>.ConvertToUnmanaged(_sink);
                Com.Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)_manager.Slot(6))(_manager.Handle, _callback), "RegisterSessionNotification");
                registered = true;
                nint enumerator = 0;
                Com.Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)_manager.Slot(5))(_manager.Handle, &enumerator), "GetSessionEnumerator");
                using var sessions = new Com(enumerator);
                _ = sessions.UInt32(3);
            }
            catch
            {
                _sink.Stop();
                if (registered) ((delegate* unmanaged[Stdcall]<nint, nint, int>)_manager.Slot(7))(_manager.Handle, _callback);
                Com.Release(_callback);
                _manager.Dispose();
                throw;
            }
        }
        public void Dispose()
        {
            nint cb = Interlocked.Exchange(ref _callback, 0);
            if (cb == 0) return;
            _sink.Stop();
            try { ((delegate* unmanaged[Stdcall]<nint, nint, int>)_manager.Slot(7))(_manager.Handle, cb); }
            finally { Com.Release(cb); _manager.Dispose(); }
        }
    }

    // Purely event-driven isolation monitor: zero timers, zero background polling,
    // lightweight device walk, and strict fail-closed on incomplete session enumeration.
    private sealed class IsolationGuard : IDisposable
    {
        private readonly string _sessionSuffix;
        private readonly Func<int, bool> _isTargetProcess;
        private readonly Action<EndpointFallbackReason> _invalidate;
        private readonly TopologyWatch _topologyWatch;
        private readonly List<IDisposable> _watches = [];
        private readonly List<Com> _sessionControls = [];
        private int _disposed;

        internal IsolationGuard(string sourceId, string sessionSuffix, Func<int, bool> isTargetProcess, Action<EndpointFallbackReason> invalidate)
        {
            _sessionSuffix = sessionSuffix;
            _isTargetProcess = isTargetProcess;
            _invalidate = invalidate;
            _topologyWatch = new TopologyWatch(sourceId, invalidate);
            try
            {
                _watches.Add(DeviceNotificationHub.Subscribe(_topologyWatch));
                using var endpoints = new Endpoints();
                bool sourceSeen = false;
                bool failed = false;
                bool walked = endpoints.ForEachActiveDevice(Flow.Render, (epId, dev) =>
                {
                    bool isSource = Ids.Equals(epId, sourceId);
                    if (isSource) sourceSeen = true;
                    try
                    {
                        if (isSource)
                        {
                            _watches.Add(new SourceSessionCreationSubscription(dev, _sessionSuffix, _isTargetProcess, _invalidate));
                            // Watch ALL existing dormant/active non-target sessions (including System Sounds PID 0).
                            bool complete = Endpoints.TryVisitSessions(dev, (sessionPid, state, control) =>
                            {
                                if (state == 2 || IsOwnLoopback(sessionPid, control, _sessionSuffix)) return;
                                bool isSys = IsSystemSoundsSession(control) || sessionPid == 0;
                                bool isTarget = !isSys && sessionPid > 0 &&
                                    sessionPid != (uint)Environment.ProcessId && sessionPid <= int.MaxValue && _isTargetProcess((int)sessionPid);
                                if (isTarget) return;
                                var watchReason = isSys ? EndpointFallbackReason.SystemSound
                                    : sessionPid == (uint)Environment.ProcessId ? EndpointFallbackReason.SinkConflict
                                    : EndpointFallbackReason.ForeignSession;
                                var ctrl2 = control.Query(Endpoints.SessionControl2);
                                try
                                {
                                    var sub = new SessionEventSubscription(ctrl2, _invalidate, watchReason);
                                    _sessionControls.Add(ctrl2);
                                    _watches.Add(sub);
                                }
                                catch { ctrl2.Dispose(); throw; }
                            });
                            if (!complete) { failed = true; return false; }
                        }
                        else
                        {
                            _watches.Add(new SessionCreationWatch(dev, pid =>
                            {
                                if (_isTargetProcess(pid)) _invalidate(EndpointFallbackReason.TargetMultiEndpoint);
                            }, includeSystem: false));

                            bool complete = Endpoints.TryVisitSessions(dev, (sessionPid, state, control) =>
                            {
                                if (state == 2 || IsOwnLoopback(sessionPid, control, _sessionSuffix)) return;
                                if (sessionPid == 0 || sessionPid > int.MaxValue || !_isTargetProcess((int)sessionPid)) return;
                                var ctrl2 = control.Query(Endpoints.SessionControl2);
                                try
                                {
                                    var sub = new SessionEventSubscription(ctrl2, _invalidate, EndpointFallbackReason.TargetMultiEndpoint);
                                    _sessionControls.Add(ctrl2);
                                    _watches.Add(sub);
                                }
                                catch { ctrl2.Dispose(); throw; }
                            });
                            if (!complete) { failed = true; return false; }
                        }
                        return true;
                    }
                    catch (COMException ex)
                    {
                        if (!isSource && IsEndpointAudioGraphUnavailable(dev, ex.HResult))
                            return true;
                        failed = true;
                        return false;
                    }
                });
                if (!walked || failed || !sourceSeen)
                    _invalidate(EndpointFallbackReason.IncompleteEnumeration);
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _topologyWatch.Stop();
            for (int i = _watches.Count - 1; i >= 0; i--)
            {
                try { _watches[i].Dispose(); } catch { }
            }
            _watches.Clear();
            foreach (var ctrl in _sessionControls)
            {
                try { ctrl.Dispose(); } catch { }
            }
            _sessionControls.Clear();
        }
    }
}
