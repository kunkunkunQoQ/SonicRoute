using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace SonicRoute.Native.Audio;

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
