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

internal sealed class AppCaptureController
{
    private Action? _onSinksChanged;
    private Action? _onRequestFallback;
    private Action? _onRequestUpgrade;
    internal void Attach(Action? onSinksChanged, Action? onRequestFallback = null, Action? onRequestUpgrade = null)
    {
        Volatile.Write(ref _onSinksChanged, onSinksChanged);
        Volatile.Write(ref _onRequestFallback, onRequestFallback);
        Volatile.Write(ref _onRequestUpgrade, onRequestUpgrade);
    }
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
    private const int CrossfadeFrames = 96;              // 2.0 ms boundary crossfade
    private const int MaxSearchFrames = Rate * 160 / 1000;
    private static long _nextBridgeGeneration = 2_000_000;

    private readonly CapturedPcmPool _pool = new();
    private short[]? _history = ArrayPool<short>.Shared.Rent(HistoryFrames * 2);
    private int _historyHead, _historyCount;
    private long _generation = Interlocked.Increment(ref _nextBridgeGeneration);
    private long _sequence;
    private long _lastUpstreamGeneration;
    private long _lastEmitTick;

    // Pending handoff alignment state (active only during a path switch, zero steady-state cost)
    private bool _aligning;
    private bool _hasTailAnchor;
    private int _exactSkipRemaining;
    private long _handoffStartTick;
    private short[]? _anchor;
    private float[]? _anchorMono;
    private float[]? _winMono;
    private double _anchorNorm;
    private short[]? _stage;
    private int _stageFrames;
    private short[]? _paced;
    private int _pacedHead, _pacedFrames;
    private double _pacedFrac;
    private int _fadeRemaining;
    private bool _fadeOutPending;
    private short _fadePrevL, _fadePrevR;

    internal long AlignedHandoffs { get; private set; }
    internal long SkippedDuplicateFrames { get; private set; }
    internal long UnalignedFallbacks { get; private set; }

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

        if (_history == null || _historyCount < AnchorFrames)
        {
            _exactSkipRemaining = 0;
            return;
        }

        _anchor ??= ArrayPool<short>.Shared.Rent(AnchorFrames * 2);
        _anchorMono ??= ArrayPool<float>.Shared.Rent(AnchorFrames);
        // Save very end of history for smooth fade and direct tail-anchor matching if active.
        CopyHistorySlice(_anchor, _historyCount - AnchorFrames, AnchorFrames);
        _fadePrevL = _anchor[(AnchorFrames - 1) * 2];
        _fadePrevR = _anchor[(AnchorFrames - 1) * 2 + 1];

        double energy = 0;
        for (int i = 0; i < AnchorFrames; i++)
        {
            float m = (_anchor[i * 2] + _anchor[i * 2 + 1]) * (0.5f / 32768f);
            _anchorMono[i] = m;
            energy += m * m;
        }
        if (Math.Sqrt(energy / AnchorFrames) >= 2.5e-4)
        {
            _hasTailAnchor = true;
            _anchorNorm = Math.Sqrt(energy);
        }
        else
        {
            _anchorNorm = 0;
        }
    }

    private bool TryExtractLatestAnchor(out int backFrames, out double anchorNorm)
    {
        backFrames = 0;
        anchorNorm = 0;
        if (_history == null || _historyCount < AnchorFrames) return false;
        _anchor ??= ArrayPool<short>.Shared.Rent(AnchorFrames * 2);
        _anchorMono ??= ArrayPool<float>.Shared.Rent(AnchorFrames);

        int maxBack = Math.Min(_historyCount - AnchorFrames, Rate * 100 / 1000);
        int bestBack = -1;
        double bestRms = 0;
        double bestNorm = 0;
        for (int back = 0; back <= maxBack; back += 64)
        {
            int startOffset = _historyCount - AnchorFrames - back;
            CopyHistorySlice(_anchor, startOffset, AnchorFrames);
            double energy = 0;
            for (int i = 0; i < AnchorFrames; i++)
            {
                float m = (_anchor[i * 2] + _anchor[i * 2 + 1]) * (0.5f / 32768f);
                _anchorMono[i] = m;
                energy += m * m;
            }
            double rms = Math.Sqrt(energy / AnchorFrames);
            if (rms >= 8.0e-4)
            {
                backFrames = back;
                anchorNorm = Math.Sqrt(energy);
                return true;
            }
            if (rms >= 2.5e-4 && rms > bestRms)
            {
                bestRms = rms;
                bestBack = back;
                bestNorm = Math.Sqrt(energy);
            }
        }
        if (bestBack >= 0)
        {
            int startOffset = _historyCount - AnchorFrames - bestBack;
            CopyHistorySlice(_anchor, startOffset, AnchorFrames);
            for (int i = 0; i < AnchorFrames; i++)
                _anchorMono[i] = (_anchor[i * 2] + _anchor[i * 2 + 1]) * (0.5f / 32768f);
            backFrames = bestBack;
            anchorNorm = bestNorm;
            return true;
        }
        return false;
    }

    internal void Emit(CapturedPcm upstream, Action<CapturedPcm> downstream)
    {
        // BeginHandoff explicitly resets the upstream generation for an intended switch.
        // A later discontinuity invalidates any remaining PCM from the old clock epoch.
        bool disconnected = _lastUpstreamGeneration != 0 && upstream.Timing.Generation != _lastUpstreamGeneration;
        if (disconnected)
        {
            _aligning = false;
            _stageFrames = _pacedHead = _pacedFrames = _fadeRemaining = 0;
            _historyHead = _historyCount = 0;
            _fadePrevL = _fadePrevR = 0;
            _pacedFrac = 0;
        }
        if (!_aligning)
        {
            if (_pacedFrames > 0)
            {
                EmitWithPacedDrain(upstream, downstream);
                return;
            }
            EmitContinuous(upstream, downstream, isNewDiscontinuity: disconnected);
            return;
        }

        _lastUpstreamGeneration = upstream.Timing.Generation;
        var samples = MemoryMarshal.Cast<byte, short>(upstream.Bytes.Span);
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
            _lastUpstreamGeneration = upstream.Timing.Generation;
            _fadeRemaining = CrossfadeFrames;
            if (skip == 0) EmitContinuous(upstream, downstream, isNewDiscontinuity: false);
            else EmitPaddedSlice(skip, samples[(skip * 2)..], frames - skip, upstream.Timing, upstream.Silent, downstream);
            return;
        }

        // Accumulate incoming frames during alignment search.
        if (_stageFrames == 0) _handoffStartTick = Stopwatch.GetTimestamp();
        AppendStage(samples, frames);

        // 1. If EndpointLB ended mid-signal, check direct tail anchor first (catches exact sample even on onset straddle).
        if (_hasTailAnchor && _stageFrames >= AnchorFrames)
        {
            int matchEnd = FindAnchorEnd(_stage!, _stageFrames, _anchorMono!, _anchorNorm, out double tailNcc);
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
                int histEnd = FindWindowEndInHistory(_winMono!, winNorm, out double histNcc);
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
            AlignedHandoffs++;
            SkippedDuplicateFrames += _stageFrames;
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

    private bool TryExtractFirstActiveWindow(short[] buf, int bufFrames, out int winStart, out double winNorm)
    {
        winStart = -1;
        winNorm = 0;
        if (bufFrames < AnchorFrames) return false;
        _winMono ??= ArrayPool<float>.Shared.Rent(AnchorFrames);

        // Find first non-silent sample in buf.
        int first = -1;
        for (int i = 0; i < bufFrames; i++)
        {
            if (Math.Abs((int)buf[i * 2]) > 8 || Math.Abs((int)buf[i * 2 + 1]) > 8) { first = i; break; }
        }
        if (first < 0 || first + AnchorFrames > bufFrames) return false;

        double energy = 0;
        for (int i = 0; i < AnchorFrames; i++)
        {
            float m = (buf[(first + i) * 2] + buf[(first + i) * 2 + 1]) * (0.5f / 32768f);
            _winMono[i] = m;
            energy += m * m;
        }
        if (Math.Sqrt(energy / AnchorFrames) < 2.5e-4) return false;
        winStart = first;
        winNorm = Math.Sqrt(energy);
        return true;
    }

    private static bool HasActiveSignal(short[] buf, int bufFrames)
    {
        for (int i = 0; i < bufFrames; i++)
            if (Math.Abs((int)buf[i * 2]) > 8 || Math.Abs((int)buf[i * 2 + 1]) > 8) return true;
        return false;
    }

    private int FindWindowEndInHistory(float[] windowMono, double windowNorm, out double bestNcc)
    {
        bestNcc = -1;
        if (_history == null || _historyCount < AnchorFrames) return -1;
        short[] linear = ArrayPool<short>.Shared.Rent(_historyCount * 2);
        try
        {
            CopyHistorySlice(linear, 0, _historyCount);
            return FindAnchorEnd(linear, _historyCount, windowMono, windowNorm, out bestNcc);
        }
        finally { ArrayPool<short>.Shared.Return(linear); }
    }

    private void EmitComfortSilence(int frames, CaptureTiming baseTiming, Action<CapturedPcm> downstream)
    {
        // Cadence gate: suppress back-to-back multi-packet backlog bursts inside the same 2.5 ms
        // window while allowing normal phase-shifted packets (4-10 ms) through so short-period sinks never dry out.
        long minInterval = frames * (Stopwatch.Frequency * 25L / 100L) / Rate;
        if (_lastEmitTick != 0 && baseTiming.Arrival >= _lastEmitTick && baseTiming.Arrival - _lastEmitTick < minInterval)
            return;

        int bytes = frames * CapturedPcm.FrameBytes;
        var timing = new CaptureTiming(baseTiming.Arrival, baseTiming.SampleTime,
            _generation, ++_sequence, baseTiming.ClockRate);
        bool hasFade = _fadeOutPending && (_fadePrevL != 0 || _fadePrevR != 0);
        var packet = _pool.Rent(bytes, timing, !hasFade);
        try
        {
            var dst = MemoryMarshal.Cast<byte, short>(packet.Buffer.AsSpan(0, bytes));
            dst.Clear();
            if (hasFade)
            {
                int fade = Math.Min(CrossfadeFrames, frames);
                for (int i = 0; i < fade; i++)
                {
                    float g = (fade - i - 1) / (float)fade;
                    dst[i * 2] = (short)MathF.Round(_fadePrevL * g);
                    dst[i * 2 + 1] = (short)MathF.Round(_fadePrevR * g);
                }
                _fadePrevL = _fadePrevR = 0;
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
    internal bool TryFindTailInFutureBuffer(ReadOnlySpan<short> futureInterleaved, int futureFrames, out int resumePos)
    {
        resumePos = -1;
        if (_history == null || _historyCount < AnchorFrames || futureFrames < AnchorFrames) return false;
        if (!TryExtractLatestAnchor(out int backFrames, out double norm))
        {
            // History is silent: advance ONLY past leading digital silence in futureBuf so any
            // newly started active audio in futureBuf is preserved verbatim from sample 0.
            int firstSound = 0;
            while (firstSound < futureFrames &&
                   Math.Abs((int)futureInterleaved[firstSound * 2]) <= 2 &&
                   Math.Abs((int)futureInterleaved[firstSound * 2 + 1]) <= 2)
                firstSound++;
            resumePos = firstSound;
            _fadePrevL = _fadePrevR = 0;
            AlignedHandoffs++;
            SkippedDuplicateFrames += firstSound;
            return true;
        }
        int matchEnd = FindAnchorEnd(futureInterleaved, futureFrames, _anchorMono!, norm, out double ncc);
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

    internal void QueuePacedUpgradeRemainder(ReadOnlySpan<short> samples, int frames, CaptureTiming timing)
    {
        _aligning = false;
        _lastUpstreamGeneration = timing.Generation;
        _pacedHead = 0;
        _pacedFrames = 0;
        _pacedFrac = 0;
        if (frames <= 0) return;
        int needed = Math.Max(frames * 2 + 4096, Rate / 3 * 2);
        if (_paced == null || _paced.Length < needed)
        {
            if (_paced != null) ArrayPool<short>.Shared.Return(_paced);
            _paced = ArrayPool<short>.Shared.Rent(needed);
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
        var src = MemoryMarshal.Cast<byte, short>(upstream.Bytes.Span);
        int cap = _paced!.Length / 2;
        if (_pacedHead > 0 && _pacedHead + _pacedFrames + upstream.Frames > cap)
        {
            _paced.AsSpan(_pacedHead * 2, _pacedFrames * 2).CopyTo(_paced);
            _pacedHead = 0;
        }
        int append = Math.Min(upstream.Frames, cap - (_pacedHead + _pacedFrames));
        if (append > 0)
        {
            if (upstream.Silent) _paced.AsSpan((_pacedHead + _pacedFrames) * 2, append * 2).Clear();
            else src[..(append * 2)].CopyTo(_paced.AsSpan((_pacedHead + _pacedFrames) * 2));
            _pacedFrames += append;
        }

        // 1. Shed excess buffered lead losslessly during digital silence.
        while (_pacedFrames > upstream.Frames)
        {
            int idx = _pacedHead * 2;
            if (Math.Abs((int)_paced[idx]) <= 2 && Math.Abs((int)_paced[idx + 1]) <= 2)
            {
                _pacedHead++;
                _pacedFrames--;
                _pacedFrac = 0;
            }
            else break;
        }

        int emitCount = Math.Min(_pacedFrames, upstream.Frames);
        if (emitCount <= 0) return;

        // 2. If still ahead during continuous non-silent audio, smoothly consume at 1.005x
        // while emitting exact upstream.Frames so DesktopMirrorPlayer never sees burst rates.
        const double CatchupStep = 1.005;
        if (_pacedFrames > emitCount + 4)
        {
            int bytes = emitCount * CapturedPcm.FrameBytes;
            var timing = new CaptureTiming(upstream.Timing.Arrival, upstream.Timing.SampleTime,
                _generation, ++_sequence, upstream.Timing.ClockRate);
            var packet = _pool.Rent(bytes, timing, false);
            try
            {
                var dst = MemoryMarshal.Cast<byte, short>(packet.Buffer.AsSpan(0, bytes));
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
                    dst[i * 2] = (short)Math.Clamp(MathF.Round(l), short.MinValue, short.MaxValue);
                    dst[i * 2 + 1] = (short)Math.Clamp(MathF.Round(r), short.MinValue, short.MaxValue);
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
        EmitSlice(_paced.AsSpan(_pacedHead * 2, emitCount * 2), emitCount, upstream.Timing, silent: false, downstream);
        _pacedHead += emitCount;
        _pacedFrames -= emitCount;
        if (_pacedFrames == 0) _pacedHead = 0;
    }

    private void EmitContinuous(CapturedPcm upstream, Action<CapturedPcm> downstream, bool isNewDiscontinuity)
    {
        if (isNewDiscontinuity) _generation = Interlocked.Increment(ref _nextBridgeGeneration);
        _lastUpstreamGeneration = upstream.Timing.Generation;
        var src = MemoryMarshal.Cast<byte, short>(upstream.Bytes.Span);
        if (_fadeRemaining > 0 && !upstream.Silent)
        {
            EmitSlice(src, upstream.Frames, upstream.Timing, silent: false, downstream);
            return;
        }
        RecordHistory(src, upstream.Frames, upstream.Silent);
        var timing = new CaptureTiming(upstream.Timing.Arrival, upstream.Timing.SampleTime,
            _generation, ++_sequence, upstream.Timing.ClockRate);
        var cloned = _pool.Rent(upstream.Bytes.Length, timing, upstream.Silent);
        try
        {
            if (upstream.Silent) cloned.Buffer.AsSpan(0, upstream.Bytes.Length).Clear();
            else upstream.Bytes.Span.CopyTo(cloned.Buffer);
            _lastEmitTick = timing.Arrival;
            downstream(cloned);
        }
        finally { cloned.Release(); }
    }

    private void EmitPaddedSlice(int leadingSilenceFrames, ReadOnlySpan<short> samples, int frames,
        CaptureTiming baseTiming, bool silent, Action<CapturedPcm> downstream)
    {
        int totalFrames = leadingSilenceFrames + frames;
        int bytes = totalFrames * CapturedPcm.FrameBytes;
        var timing = new CaptureTiming(baseTiming.Arrival, baseTiming.SampleTime,
            _generation, ++_sequence, baseTiming.ClockRate);
        var packet = _pool.Rent(bytes, timing, silent && !_fadeOutPending);
        try
        {
            var dst = MemoryMarshal.Cast<byte, short>(packet.Buffer.AsSpan(0, bytes));
            dst[..(leadingSilenceFrames * 2)].Clear();
            if (_fadeOutPending && (_fadePrevL != 0 || _fadePrevR != 0))
            {
                int fadeOut = Math.Min(CrossfadeFrames, leadingSilenceFrames);
                for (int i = 0; i < fadeOut; i++)
                {
                    float g = (fadeOut - i - 1) / (float)fadeOut;
                    dst[i * 2] = (short)MathF.Round(_fadePrevL * g);
                    dst[i * 2 + 1] = (short)MathF.Round(_fadePrevR * g);
                }
                _fadePrevL = _fadePrevR = 0;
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
                        activeDst[i * 2] = (short)Math.Clamp(MathF.Round(activeDst[i * 2] * t), short.MinValue, short.MaxValue);
                        activeDst[i * 2 + 1] = (short)Math.Clamp(MathF.Round(activeDst[i * 2 + 1] * t), short.MinValue, short.MaxValue);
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

    private void EmitSlice(ReadOnlySpan<short> samples, int frames, CaptureTiming baseTiming, bool silent, Action<CapturedPcm> downstream)
    {
        int bytes = frames * CapturedPcm.FrameBytes;
        var timing = new CaptureTiming(baseTiming.Arrival, baseTiming.SampleTime,
            _generation, ++_sequence, baseTiming.ClockRate);
        var packet = _pool.Rent(bytes, timing, silent);
        try
        {
            var dst = MemoryMarshal.Cast<byte, short>(packet.Buffer.AsSpan(0, bytes));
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
                        dst[i * 2] = (short)Math.Clamp(MathF.Round(_fadePrevL * (1f - t) + dst[i * 2] * t), short.MinValue, short.MaxValue);
                        dst[i * 2 + 1] = (short)Math.Clamp(MathF.Round(_fadePrevR * (1f - t) + dst[i * 2 + 1] * t), short.MinValue, short.MaxValue);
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

    private void AppendStage(ReadOnlySpan<short> samples, int frames)
    {
        int needed = (_stageFrames + frames) * 2;
        if (_stage == null || _stage.Length < needed)
        {
            var next = ArrayPool<short>.Shared.Rent(Math.Max(needed, MaxSearchFrames * 2 + 4096));
            if (_stage != null)
            {
                if (_stageFrames > 0) _stage.AsSpan(0, _stageFrames * 2).CopyTo(next);
                ArrayPool<short>.Shared.Return(_stage);
            }
            _stage = next;
        }
        samples[..(frames * 2)].CopyTo(_stage.AsSpan(_stageFrames * 2));
        _stageFrames += frames;
    }

    private void RecordHistory(ReadOnlySpan<short> samples, int frames, bool silent)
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

    private void CopyHistorySlice(short[] dst, int offsetFromHead, int frames)
    {
        int start = (_historyHead + offsetFromHead) % HistoryFrames;
        int first = Math.Min(frames, HistoryFrames - start);
        _history.AsSpan(start * 2, first * 2).CopyTo(dst);
        if (frames > first) _history.AsSpan(0, (frames - first) * 2).CopyTo(dst.AsSpan(first * 2));
    }

    // Exact stride-1 SIMD normalized cross-correlation: never misses 1-sample-wide wideband/MLS peaks.
    private static int FindAnchorEnd(ReadOnlySpan<short> buf, int bufFrames, float[] anchorMono, double anchorNorm, out double bestNcc)
    {
        bestNcc = -1;
        if (bufFrames < AnchorFrames || anchorNorm <= 1e-8) return -1;
        int maxStart = bufFrames - AnchorFrames;
        float[] mono = ArrayPool<float>.Shared.Rent(bufFrames);
        try
        {
            for (int i = 0; i < bufFrames; i++)
                mono[i] = (buf[i * 2] + buf[i * 2 + 1]) * (0.5f / 32768f);

            int bestPos = -1;
            double bestScore = -1;
            ref float monoRef = ref MemoryMarshal.GetArrayDataReference(mono);
            ref float ancRef = ref MemoryMarshal.GetArrayDataReference(anchorMono);
            bool useAvx = Vector256.IsHardwareAccelerated;

            for (int pos = 0; pos <= maxStart; pos++)
            {
                float dot = 0f, normSq = 0f;
                int j = 0;
                if (useAvx)
                {
                    var vDot = Vector256<float>.Zero;
                    var vNorm = Vector256<float>.Zero;
                    for (; j <= AnchorFrames - 8; j += 8)
                    {
                        var s = Vector256.LoadUnsafe(ref monoRef, (nuint)(pos + j));
                        var a = Vector256.LoadUnsafe(ref ancRef, (nuint)j);
                        vDot += s * a;
                        vNorm += s * s;
                    }
                    dot = Vector256.Sum(vDot);
                    normSq = Vector256.Sum(vNorm);
                }
                for (; j < AnchorFrames; j++)
                {
                    float s = mono[pos + j];
                    dot += s * anchorMono[j];
                    normSq += s * s;
                }
                if (normSq < 1e-10f) continue;
                double score = dot / Math.Sqrt(normSq);
                if (score > bestScore) { bestScore = score; bestPos = pos; }
            }
            if (bestPos >= 0) bestNcc = bestScore / anchorNorm;
            return bestPos >= 0 ? bestPos + AnchorFrames : -1;
        }
        finally { ArrayPool<float>.Shared.Return(mono); }
    }

    public void Dispose()
    {
        if (_history != null) { ArrayPool<short>.Shared.Return(_history); _history = null; }
        if (_anchor != null) { ArrayPool<short>.Shared.Return(_anchor); _anchor = null; }
        if (_anchorMono != null) { ArrayPool<float>.Shared.Return(_anchorMono); _anchorMono = null; }
        if (_winMono != null) { ArrayPool<float>.Shared.Return(_winMono); _winMono = null; }
        if (_stage != null) { ArrayPool<short>.Shared.Return(_stage); _stage = null; }
        if (_paced != null) { ArrayPool<short>.Shared.Return(_paced); _paced = null; }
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

    internal static void Run(uint pid, Guid session, string sessionSuffix, Func<int, bool> isTargetProcess,
        Func<HashSet<string>> excludedEndpoints, AppCaptureController? controller, CancellationToken token,
        Action<CapturedPcm> packet, Action<CaptureStartInfo, Func<long>>? started,
        CaptureIsolationMode isolationMode = CaptureIsolationMode.StrictProcessIsolation)
    {
        using var mta = new MtaScope();
        using var resume = new AutoResetEvent(false);
        void Wake() { try { resume.Set(); } catch (ObjectDisposedException) { } }
        WasapiRecovery.Resuming += Wake;
        try
        {
            RunLoop(pid, session, sessionSuffix, isTargetProcess, excludedEndpoints, controller, token,
                packet, started, resume, isolationMode);
        }
        finally
        {
            controller?.Attach(null);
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

    private static void RunLoop(uint pid, Guid session, string sessionSuffix, Func<int, bool> isTargetProcess,
        Func<HashSet<string>> excludedEndpoints, AppCaptureController? controller, CancellationToken token,
        Action<CapturedPcm> packet, Action<CaptureStartInfo, Func<long>>? started, AutoResetEvent resume,
        CaptureIsolationMode isolationMode)
    {
        // Zero-overhead direct path for StrictProcessIsolation: no timeline history ring or packet cloning.
        if (isolationMode != CaptureIsolationMode.AllowEndpointMixedCapture)
        {
            RunStrictProcessLoop(pid, session, token, packet, started, resume);
            return;
        }

        using var bridge = new CaptureTimelineBridge();
        using var upgradeEvent = new AutoResetEvent(false);
        long priorDiscontinuities = 0;
        ExclusiveEndpointLoopback? activeFast = null;
        ProcessCapture? activeProc = null;
        long ReadDiscontinuities() => priorDiscontinuities +
            (activeFast?.Discontinuities ?? activeProc?.Discontinuities ?? 0);
        bool useEndpointFast = true;
        bool startedReported = false;
        int retries = 0;
        bool previouslyStarted = false;
        bool hasEmitted = false;
        ExclusiveEndpointLoopback? preopenedFast = null;
        ProcessCapture? preopenedProc = null;
        var pendingDisposals = new List<Thread>();

        void DeferDispose(IDisposable? obj)
        {
            if (obj == null) return;
            var t = new Thread(() =>
            {
                try { using var mta = new MtaScope(); obj.Dispose(); }
                catch { }
            })
            { IsBackground = true, Name = "SonicRoute.CaptureDispose" };
            t.SetApartmentState(ApartmentState.MTA);
            t.Start();
            pendingDisposals.Add(t);
            pendingDisposals.RemoveAll(th => !th.IsAlive);
        }

        void EmitBridged(CapturedPcm pcm)
        {
            hasEmitted = true;
            bridge.Emit(pcm, packet);
        }

        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (useEndpointFast)
                {
                    ExclusiveEndpointLoopback? fast = preopenedFast;
                    preopenedFast = null;
                    string? sourceEndpointId = fast?.EndpointId
                        ?? TryFindExclusiveEndpoint(isTargetProcess, excludedEndpoints(), sessionSuffix);
                    if (sourceEndpointId != null)
                    {
                        long openedAt = Stopwatch.GetTimestamp();
                        int controlledFallback = 0;
                        try
                        {
                            bool alreadyRunning = fast != null;
                            fast ??= new ExclusiveEndpointLoopback(sourceEndpointId, session, sessionSuffix,
                                isTargetProcess, excludedEndpoints, token, resume);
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
                                    if (!alreadyRunning)
                                    {
                                        fast.Start();
                                        if (!fast.ConfirmExclusiveAfterStart())
                                        {
                                            useEndpointFast = false;
                                            continue;
                                        }
                                    }
                                    else if (fast.Invalidated || excludedEndpoints().Contains(sourceEndpointId))
                                    {
                                        useEndpointFast = false;
                                        continue;
                                    }
                                    previouslyStarted = true;
                                    activeFast = fast;
                                    if (!startedReported)
                                    {
                                        startedReported = true;
                                        started?.Invoke(new(true, true, sourceEndpointId), ReadDiscontinuities);
                                    }
                                    using var priority = AudioThreadPriority.Enter(proAudio: true);
                                    bool firstPacketSeen = alreadyRunning;
                                    if (alreadyRunning) fast.DrainShared(EmitBridged);
                                    while (fast.WaitForPacket(firstPacketSeen ? Timeout.Infinite : 90, out bool timedOut))
                                    {
                                        if (timedOut)
                                        {
                                            if (!firstPacketSeen && IsTargetActiveOn(sourceEndpointId, isTargetProcess, sessionSuffix))
                                            {
                                                useEndpointFast = false;
                                                break;
                                            }
                                            continue;
                                        }
                                        if (fast.DrainShared(EmitBridged)) firstPacketSeen = true;
                                        if (fast.Invalidated) break;
                                    }
                                    bool requested = Volatile.Read(ref controlledFallback) != 0;
                                    if (fast.Invalidated || !useEndpointFast || requested)
                                    {
                                        useEndpointFast = false;
                                        if (requested && !fast.Invalidated && hasEmitted)
                                        {
                                            // Keep draining a valid stream while the replacement activates.
                                            preopenedProc = TryParallelFallbackToProcess(fast, pid, session, bridge, packet, token, resume, upgradeEvent);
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
                                priorDiscontinuities += activeFast?.Discontinuities ?? 0;
                                activeFast = null;
                                fast?.Dispose();
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception error) when (error is COMException or InvalidDataException or InvalidOperationException)
                        {
                            if (Stopwatch.GetElapsedTime(openedAt).TotalSeconds > 5) retries = 0;
                            useEndpointFast = false;
                            if (hasEmitted) bridge.BeginHandoff(toHigherLatency: true);
                            continue;
                        }
                    }
                    useEndpointFast = false;
                }

                // Standard per-process loopback path.
                long procOpenedAt = Stopwatch.GetTimestamp();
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
                        // Attach upgrade event on reused or newly opened capture.
                        controller?.Attach(null, onRequestUpgrade: () =>
                        {
                            if (Interlocked.Exchange(ref upgradeRequested, 1) == 0)
                            {
                                try { upgradeEvent.Set(); } catch (ObjectDisposedException) { }
                            }
                        });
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
                            while (capture.WaitForPacket(Timeout.Infinite))
                            {
                                capture.DrainShared(EmitBridged);
                                if (Volatile.Read(ref upgradeRequested) != 0)
                                {
                                    Interlocked.Exchange(ref upgradeRequested, 0);
                                    preopenedFast = TryParallelUpgradeToEndpoint(capture, bridge, packet,
                                        session, sessionSuffix, isTargetProcess, excludedEndpoints, token, resume);
                                    if (preopenedFast != null)
                                    {
                                        useEndpointFast = true;
                                        DeferDispose(capture);
                                        capture = null;
                                        break;
                                    }
                                }
                            }
                        }
                        finally { controller?.Attach(null); }
                    }
                    finally
                    {
                        priorDiscontinuities += activeProc?.Discontinuities ?? 0;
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
            foreach (var t in pendingDisposals) t.Join(300);
        }
    }

    private static void RunStrictProcessLoop(uint pid, Guid session, CancellationToken token,
        Action<CapturedPcm> packet, Action<CaptureStartInfo, Func<long>>? started, AutoResetEvent resume)
    {
        long priorDiscontinuities = 0;
        ProcessCapture? active = null;
        long ReadDiscontinuities() => priorDiscontinuities + (active?.Discontinuities ?? 0);
        bool startedReported = false;
        bool previouslyStarted = false;
        int retries = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            long openedAt = Stopwatch.GetTimestamp();
            try
            {
                using var capture = new ProcessCapture(pid, session, token, excludeProcessTree: false, resume: resume);
                capture.Start();
                previouslyStarted = true;
                active = capture;
                if (!startedReported)
                {
                    startedReported = true;
                    started?.Invoke(new(capture.EventDriven, false, null), ReadDiscontinuities);
                }
                using var priority = AudioThreadPriority.Enter(proAudio: true);
                while (capture.WaitForPacket(Timeout.Infinite)) capture.DrainShared(packet);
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
                priorDiscontinuities += active?.Discontinuities ?? 0;
                active = null;
            }
        }
    }

    // Keep draining the valid stream while activating the replacement on another MTA.
    // Publication and abandonment share one lock; a late opener owns its own cleanup.
    private static ProcessCapture? TryParallelFallbackToProcess(ExclusiveEndpointLoopback fast, uint pid, Guid session,
        CaptureTimelineBridge bridge, Action<CapturedPcm> downstream, CancellationToken token, WaitHandle resume, WaitHandle extraWake)
    {
        ProcessCapture? openedProc = null;
        using var openDone = new ManualResetEvent(false);
        bool abandoned = false;

        var opener = new Thread(() =>
        {
            ProcessCapture? p = null;
            try
            {
                using var mta = new MtaScope();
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
        })
        { IsBackground = true, Name = "SonicRoute.ParallelProcOpen" };
        opener.SetApartmentState(ApartmentState.MTA);
        opener.Start();

        ProcessCapture? proc = null;
        try
        {
            Action<CapturedPcm> deliver = pcm => bridge.Emit(pcm, downstream);
            var sw = Stopwatch.StartNew();
            WaitHandle[] openWaits = [openDone, fast.BufferEvent, token.WaitHandle];
            while (sw.ElapsedMilliseconds < 600 && !token.IsCancellationRequested)
            {
                fast.DrainShared(deliver);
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
                fast.DrainShared(deliver);
                int w = WaitHandle.WaitAny(readyWaits, 15);
                if (w == 0) { procReady = true; break; }
                if (w == 2) break;
            }
            token.ThrowIfCancellationRequested();
            fast.DrainShared(deliver);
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
        CancellationToken token, WaitHandle resume)
    {
        ExclusiveEndpointLoopback? openedFast = null;
        using var openDone = new ManualResetEvent(false);
        bool abandoned = false;

        var opener = new Thread(() =>
        {
            ExclusiveEndpointLoopback? f = null;
            try
            {
                using var mta = new MtaScope();
                string? endpointId = TryFindExclusiveEndpoint(isTargetProcess, excludedEndpoints(), sessionSuffix);
                if (endpointId == null || Volatile.Read(ref abandoned) || token.IsCancellationRequested) return;
                f = new ExclusiveEndpointLoopback(endpointId, session, sessionSuffix,
                    isTargetProcess, excludedEndpoints, token, resume);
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
                f?.Dispose();
            }
            catch { f?.Dispose(); }
            finally { try { openDone.Set(); } catch (ObjectDisposedException) { } }
        })
        { IsBackground = true, Name = "SonicRoute.ParallelFastOpen" };
        opener.SetApartmentState(ApartmentState.MTA);
        opener.Start();

        ExclusiveEndpointLoopback? fast = null;
        short[]? futureBuf = null;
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
            if (fast == null || fast.Invalidated || token.IsCancellationRequested) return null;

            // Phase 2: Capture EndpointLB in parallel while continuing to emit ProcessLB smoothly,
            // until ProcessLB's tail anchor appears inside EndpointLB's future buffer.
            futureBuf = ArrayPool<short>.Shared.Rent(CapturedPcm.SampleRate * 280 / 1000 * 2); // 280 ms staging
            int futureFrames = 0;
            CaptureTiming lastFastTiming = default;
            var sw = Stopwatch.StartNew();

            void CollectFast(CapturedPcm pcm)
            {
                if (futureFrames > 0 && lastFastTiming.Generation != pcm.Timing.Generation) futureFrames = 0;
                lastFastTiming = pcm.Timing;
                int copy = Math.Min(pcm.Frames, (futureBuf.Length / 2) - futureFrames);
                if (copy <= 0) return;
                if (pcm.Silent) futureBuf.AsSpan(futureFrames * 2, copy * 2).Clear();
                else MemoryMarshal.Cast<byte, short>(pcm.Bytes.Span)[..(copy * 2)].CopyTo(futureBuf.AsSpan(futureFrames * 2));
                futureFrames += copy;
            }

            WaitHandle[] waits = [fast.BufferEvent, proc.BufferEvent, token.WaitHandle];
            Action<CapturedPcm> collect = CollectFast;
            while (sw.ElapsedMilliseconds < 220 && !token.IsCancellationRequested && !fast.Invalidated)
            {
                fast.DrainShared(collect);
                proc.DrainShared(deliver);

                if (futureFrames >= CapturedPcm.SampleRate * 45 / 1000 &&
                    bridge.TryFindTailInFutureBuffer(futureBuf, futureFrames, out int matchEnd))
                {
                    if (fast.Invalidated || token.IsCancellationRequested || excludedEndpoints().Contains(fast.EndpointId))
                        return null;
                    int remain = Math.Max(0, futureFrames - matchEnd);
                    bridge.QueuePacedUpgradeRemainder(
                        remain > 0 ? futureBuf.AsSpan(matchEnd * 2, remain * 2) : ReadOnlySpan<short>.Empty,
                        remain, lastFastTiming);
                    var accepted = fast;
                    fast = null;
                    return accepted;
                }
                int w = WaitHandle.WaitAny(waits, 15);
                if (w == 2) break;
            }
            return null;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
        finally
        {
            lock (openDone) abandoned = true;
            openedFast?.Dispose();
            fast?.Dispose();
            if (futureBuf != null) ArrayPool<short>.Shared.Return(futureBuf);
        }
    }

    internal static string? TryFindExclusiveEndpoint(Func<int, bool> isTargetProcess,
        HashSet<string> excludedEndpoints, string sessionSuffix)
    {
        try
        {
            using var endpoints = new Endpoints();
            string? candidate = null;
            int targetEndpointCount = 0;
            bool candidateContaminated = false;

            foreach (var ep in endpoints.Active(Flow.Render))
            {
                bool targetHere = false;
                bool otherHere = false;
                try
                {
                    using var dev = endpoints.Open(ep.Id);
                    Endpoints.VisitSessions(dev, (sessionPid, state, control) =>
                    {
                        if (state != 1 || IsOwnLoopback(sessionPid, control, sessionSuffix)) return;
                        if (IsSystemSoundsSession(control) || sessionPid == 0 || sessionPid == (uint)Environment.ProcessId)
                        {
                            otherHere = true;
                            return;
                        }
                        if (sessionPid <= int.MaxValue && isTargetProcess((int)sessionPid))
                            targetHere = true;
                        else
                            otherHere = true;
                    });
                }
                catch (COMException) { return null; }

                if (targetHere)
                {
                    targetEndpointCount++;
                    if (targetEndpointCount > 1) return null; // Target plays on multiple endpoints -> must use Process Loopback.
                    candidate = ep.Id;
                    candidateContaminated = otherHere;
                }
            }

            if (candidate == null || candidateContaminated || excludedEndpoints.Contains(candidate))
                return null;

            using var devCheck = endpoints.Open(candidate);
            if (SharedAudioBuffers.TryReadEnginePeriods(devCheck, out uint curP, out uint defP) &&
                curP < defP && SharedAudioBuffers.IsShortPeriodLoopbackKnownBroken(candidate))
                return null;

            using var ac = Endpoints.Activate(devCheck, Endpoints.AudioClient);
            nint mix = 0;
            try
            {
                int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)ac.Slot(8))(ac.Handle, &mix);
                if (hr < 0 || mix == 0) return null;
                if (!SharedAudioBuffers.TryDescribeMix((PcmFormat*)mix, allowSurround: true, out PcmFormat desc)) return null;
                if (desc.Rate is < 8_000 or > 192_000) return null;
                return candidate;
            }
            finally { Marshal.FreeCoTaskMem(mix); }
        }
        catch (COMException) { return null; }
    }

    private static bool IsTargetActiveOn(string endpointId, Func<int, bool> isTargetProcess, string sessionSuffix)
    {
        try
        {
            using var endpoints = new Endpoints();
            using var dev = endpoints.Open(endpointId);
            bool active = false;
            Endpoints.VisitSessions(dev, (sessionPid, state, control) =>
            {
                if (state == 1 && !IsOwnLoopback(sessionPid, control, sessionSuffix) &&
                    !IsSystemSoundsSession(control) && sessionPid > 0 &&
                    sessionPid <= int.MaxValue && isTargetProcess((int)sessionPid))
                    active = true;
            });
            return active;
        }
        catch (COMException) { return false; }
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
        catch (COMException) { return true; }
    }

    internal static bool IsOwnLoopback(uint pid, Com control, string sessionSuffix)
    {
        if (pid != (uint)Environment.ProcessId || string.IsNullOrEmpty(sessionSuffix)) return false;
        try
        {
            using var control2 = control.Query(Endpoints.SessionControl2);
            return Endpoints.SessionId(control2, instance: false).EndsWith(sessionSuffix, StringComparison.OrdinalIgnoreCase);
        }
        catch (COMException) { return false; }
    }

    private sealed class ExclusiveEndpointLoopback : AudioStream
    {
        private readonly string _endpointId;
        private readonly string _sessionSuffix;
        private readonly Func<int, bool> _isTargetProcess;
        private readonly Func<HashSet<string>> _excludedEndpoints;
        private readonly CancellationToken _token;
        private readonly AutoResetEvent _invalidateEvent = new(false);
        private readonly WaitHandle[] _waits;
        private readonly CapturedPcmPool _packets = new();
        private readonly PcmFormat _format;
        private readonly StereoResampler? _resampler;
        private readonly double _nominalStep;
        private float[]? _ring;
        private float[]? _scratch;
        private int _ringHead, _ringFrames;
        private IsolationGuard? _guard;
        private AudioClockEstimate _clock;
        private static long _nextGeneration = 1_000_000;
        private long _generation = Interlocked.Increment(ref _nextGeneration), _sequence, _lastArrival;
        private long _timestampOffset = -1;
        private ulong _lastQpc;
        private int _invalidated;
        internal string EndpointId => _endpointId;
        internal bool Invalidated => Volatile.Read(ref _invalidated) != 0;
        internal long Discontinuities { get; private set; }

        internal ExclusiveEndpointLoopback(string endpointId, Guid session, string sessionSuffix,
            Func<int, bool> isTargetProcess, Func<HashSet<string>> excludedEndpoints,
            CancellationToken token, WaitHandle resume)
        {
            _endpointId = endpointId;
            _sessionSuffix = sessionSuffix;
            _isTargetProcess = isTargetProcess;
            _excludedEndpoints = excludedEndpoints;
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
                    if (mix == 0 || !SharedAudioBuffers.TryDescribeMix((PcmFormat*)mix, allowSurround: true, out _format))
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
            bool ok = CheckExclusiveSnapshot();
            if (!ok) Invalidate();
            return ok;
        }

        internal void RevalidateSinks()
        {
            if (_excludedEndpoints().Contains(_endpointId)) Invalidate();
        }

        internal void Invalidate()
        {
            if (Interlocked.Exchange(ref _invalidated, 1) == 0) WakeForHandoff();
        }

        internal void WakeForHandoff()
        {
            try { _invalidateEvent.Set(); } catch (ObjectDisposedException) { }
        }

        private bool CheckExclusiveSnapshot()
        {
            if (_excludedEndpoints().Contains(_endpointId)) return false;
            try
            {
                using var endpoints = new Endpoints();
                bool contaminated = false;
                bool targetElsewhere = false;
                bool sourceActive = false;
                foreach (var ep in endpoints.Active(Flow.Render))
                {
                    bool isSource = Ids.Equals(ep.Id, _endpointId);
                    try
                    {
                        using var dev = endpoints.Open(ep.Id);
                        Endpoints.VisitSessions(dev, (sessionPid, state, control) =>
                        {
                            if (state != 1 || IsOwnLoopback(sessionPid, control, _sessionSuffix)) return;
                            bool isSysOrSelf = IsSystemSoundsSession(control) || sessionPid == 0 || sessionPid == (uint)Environment.ProcessId;
                            bool isTarget = !isSysOrSelf && sessionPid <= int.MaxValue && _isTargetProcess((int)sessionPid);
                            if (isSource && !isTarget) contaminated = true;
                            else if (isSource) sourceActive = true;
                            else if (!isSource && isTarget) targetElsewhere = true;
                        });
                    }
                    catch (COMException) { return false; }
                    if (contaminated || targetElsewhere) return false;
                }
                return sourceActive && !Invalidated;
            }
            catch (COMException) { return false; }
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

        internal bool DrainShared(Action<CapturedPcm> emit)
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
                        var timing = TrackTiming(flags, position, qpc);
                        if (_resampler == null)
                        {
                            int outBytes = checked((int)frames * CapturedPcm.FrameBytes);
                            if (outBytes > 192_000) throw new InvalidDataException("Unexpected loopback packet larger than one second.");
                            packet = _packets.Rent(outBytes, timing, silent);
                            var dstBytes = packet.Buffer.AsSpan(0, outBytes);
                            if (silent) dstBytes.Clear();
                            else Convert48k(data, (int)frames, dstBytes);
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

        private void Convert48k(nint data, int frames, Span<byte> dstBytes)
        {
            var dstShort = MemoryMarshal.Cast<byte, short>(dstBytes);
            int ch = _format.Channels;
            if (_format.Tag == 3) // Float32
            {
                if (ch == 2)
                {
                    ProcessLoopbackSupport.FloatToPcm16(new ReadOnlySpan<float>((void*)data, frames * 2), dstShort);
                }
                else
                {
                    // Single-pass front-LR float -> PCM16 conversion without intermediate scratch copy.
                    var src = new ReadOnlySpan<float>((void*)data, frames * ch);
                    for (int i = 0, s = 0; i < frames; i++, s += ch)
                    {
                        float l = src[s], r = src[s + 1];
                        dstShort[i * 2] = FloatSampleToPcm16(l);
                        dstShort[i * 2 + 1] = FloatSampleToPcm16(r);
                    }
                }
            }
            else if (ch == 2) // PCM16 stereo
            {
                new ReadOnlySpan<byte>((void*)data, frames * 4).CopyTo(dstBytes);
            }
            else
            {
                var src = new ReadOnlySpan<short>((void*)data, frames * ch);
                for (int i = 0, s = 0; i < frames; i++, s += ch)
                {
                    dstShort[i * 2] = src[s];
                    dstShort[i * 2 + 1] = src[s + 1];
                }
            }
        }

        private static short FloatSampleToPcm16(float sample)
        {
            if (float.IsNaN(sample) || float.IsInfinity(sample)) return 0;
            float clamped = Math.Clamp(sample, -1f, 1f);
            return (short)Math.Clamp((int)MathF.Round(clamped * 32767f), short.MinValue, short.MaxValue);
        }

        private CapturedPcm? ConvertResampled(nint data, int frames, bool silent, CaptureTiming timing)
        {
            float[] ring = _ring!;
            int ringCapFrames = ring.Length / 2;
            int drop = Math.Max(0, _ringFrames + frames - ringCapFrames);
            if (drop > 0)
            {
                _ringHead = (_ringHead + drop * 2) % ring.Length;
                _ringFrames -= drop;
                _resampler!.Reset();
            }
            int ch = _format.Channels;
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
                var src = new ReadOnlySpan<float>((void*)data, frames * ch);
                int idx = end;
                for (int i = 0, s = 0; i < frames; i++, s += ch)
                {
                    ring[idx] = src[s];
                    ring[idx + 1] = src[s + 1];
                    idx += 2;
                    if (idx == ring.Length) idx = 0;
                }
            }
            else
            {
                var src = new ReadOnlySpan<short>((void*)data, frames * ch);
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

            var packet = _packets.Rent(produced * CapturedPcm.FrameBytes, timing, silent && _ringFrames == 0);
            var dstShort = MemoryMarshal.Cast<byte, short>(packet.Buffer.AsSpan(0, produced * CapturedPcm.FrameBytes));
            if (packet.Silent) dstShort.Clear();
            else ProcessLoopbackSupport.FloatToPcm16(outFloat[..(produced * 2)], dstShort);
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
        }
    }

    [GeneratedComClass]
    private sealed partial class TopologyWatch(string sourceId, Action invalidate) : IDeviceNotifications
    {
        private Action? _invalidate = invalidate;
        internal void Stop() => Interlocked.Exchange(ref _invalidate, null);
        public int OnDeviceStateChanged(nint id, uint state)
        {
            // Ignore unrelated endpoints becoming disabled/unplugged; invalidate if our source changes
            // or if a new endpoint becomes ACTIVE (1) where the target app might start outputting.
            if (state == 1 || id == 0 || Ids.Equals(Marshal.PtrToStringUni(id), sourceId))
                Volatile.Read(ref _invalidate)?.Invoke();
            return 0;
        }
        public int OnDeviceAdded(nint id) { Volatile.Read(ref _invalidate)?.Invoke(); return 0; }
        public int OnDeviceRemoved(nint id)
        {
            if (id == 0 || Ids.Equals(Marshal.PtrToStringUni(id), sourceId))
                Volatile.Read(ref _invalidate)?.Invoke();
            return 0;
        }
        public int OnDefaultDeviceChanged(int flow, int role, nint id)
        {
            // Render default device changes can migrate the target app off our captured endpoint.
            if (flow == 0) Volatile.Read(ref _invalidate)?.Invoke();
            return 0;
        }
        public int OnPropertyValueChanged(nint id, PropertyKey key)
        {
            // Only invalidate on format / SysFx / APO changes, never on volume/peak/icon metadata updates.
            if (id != 0 && DeviceBroadcast.IsFormatOrEnhancementKey(key) &&
                Ids.Equals(Marshal.PtrToStringUni(id), sourceId))
                Volatile.Read(ref _invalidate)?.Invoke();
            return 0;
        }
    }

    [GeneratedComClass]
    private sealed partial class ActiveSessionWatch(Action invalidate) : ISessionNotifications
    {
        private Action? _invalidate = invalidate;
        internal void Stop() => Interlocked.Exchange(ref _invalidate, null);
        public int OnDisplayNameChanged(nint name, nint context) => 0;
        public int OnIconPathChanged(nint path, nint context) => 0;
        public int OnSimpleVolumeChanged(float level, int mute, nint context) => 0;
        public int OnChannelVolumeChanged(uint count, nint levels, uint channel, nint context) => 0;
        public int OnGroupingParamChanged(nint grouping, nint context) => 0;
        public int OnStateChanged(int state)
        {
            if (state == 1) Volatile.Read(ref _invalidate)?.Invoke();
            return 0;
        }
        public int OnSessionDisconnected(int reason) => 0;
    }

    private sealed class SessionEventSubscription : IDisposable
    {
        private readonly Com _control;
        private readonly ActiveSessionWatch _watch;
        private nint _ptr;
        internal SessionEventSubscription(Com control, Action invalidate)
        {
            _control = control;
            _watch = new ActiveSessionWatch(invalidate);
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
    private sealed partial class SourceSessionCreatedWatch(string sessionSuffix, Func<int, bool> isTargetProcess, Action invalidate) : ISessionCreated
    {
        private Action? _invalidate = invalidate;
        internal void Stop() => Interlocked.Exchange(ref _invalidate, null);
        public int OnSessionCreated(nint borrowedSession)
        {
            var emit = Volatile.Read(ref _invalidate);
            if (emit == null) return 0;
            if (borrowedSession == 0) { emit(); return 0; }
            Guid iid = Endpoints.SessionControl2;
            nint owned = 0;
            try
            {
                int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Com.Slot(borrowedSession, 0))(borrowedSession, &iid, &owned);
                if (hr < 0 || owned == 0) { emit(); return 0; }
                if (((delegate* unmanaged[Stdcall]<nint, int>)Com.Slot(owned, 15))(owned) != 1) { emit(); return 0; }
                uint pid = 0;
                hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Com.Slot(owned, 14))(owned, &pid);
                if (hr != 0 || pid == 0) { emit(); return 0; }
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
                    emit();
                    return 0;
                }
                if (pid > int.MaxValue || !isTargetProcess((int)pid)) emit();
            }
            catch { emit(); }
            finally { Com.Release(owned); }
            return 0;
        }
    }

    private sealed class SourceSessionCreationSubscription : IDisposable
    {
        private readonly Com _manager;
        private readonly SourceSessionCreatedWatch _sink;
        private nint _callback;
        internal SourceSessionCreationSubscription(Com device, string sessionSuffix, Func<int, bool> isTargetProcess, Action invalidate)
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

    // Purely event-driven isolation monitor: zero timers, zero background polling.
    private sealed class IsolationGuard : IDisposable
    {
        private readonly string _sessionSuffix;
        private readonly Func<int, bool> _isTargetProcess;
        private readonly Action _invalidate;
        private readonly TopologyWatch _topologyWatch;
        private readonly List<IDisposable> _watches = [];
        private readonly List<Com> _sessionControls = [];
        private int _disposed;

        internal IsolationGuard(string sourceId, string sessionSuffix, Func<int, bool> isTargetProcess, Action invalidate)
        {
            _sessionSuffix = sessionSuffix;
            _isTargetProcess = isTargetProcess;
            _invalidate = invalidate;
            _topologyWatch = new TopologyWatch(sourceId, invalidate);
            try
            {
                _watches.Add(DeviceNotificationHub.Subscribe(_topologyWatch));
                using var endpoints = new Endpoints();
                foreach (var ep in endpoints.Active(Flow.Render))
                {
                    bool isSource = Ids.Equals(ep.Id, sourceId);
                    try
                    {
                        using var dev = endpoints.Open(ep.Id);
                        if (isSource)
                        {
                            _watches.Add(new SourceSessionCreationSubscription(dev, _sessionSuffix, _isTargetProcess, _invalidate));
                            // Watch ALL existing dormant/active non-target sessions (including System Sounds PID 0).
                            Endpoints.VisitSessions(dev, (sessionPid, state, control) =>
                            {
                                if (state == 2 || IsOwnLoopback(sessionPid, control, _sessionSuffix)) return;
                                bool isTarget = !IsSystemSoundsSession(control) && sessionPid > 0 &&
                                    sessionPid != (uint)Environment.ProcessId && sessionPid <= int.MaxValue && _isTargetProcess((int)sessionPid);
                                if (isTarget) return;
                                var ctrl2 = control.Query(Endpoints.SessionControl2);
                                try
                                {
                                    var sub = new SessionEventSubscription(ctrl2, _invalidate);
                                    _sessionControls.Add(ctrl2);
                                    _watches.Add(sub);
                                }
                                catch { ctrl2.Dispose(); throw; }
                            });
                        }
                        else
                        {
                            _watches.Add(new SessionCreationWatch(dev, pid =>
                            {
                                if (_isTargetProcess(pid)) _invalidate();
                            }, includeSystem: false));

                            Endpoints.VisitSessions(dev, (sessionPid, state, control) =>
                            {
                                if (state == 2 || IsOwnLoopback(sessionPid, control, _sessionSuffix)) return;
                                if (sessionPid == 0 || sessionPid > int.MaxValue || !_isTargetProcess((int)sessionPid)) return;
                                var ctrl2 = control.Query(Endpoints.SessionControl2);
                                try
                                {
                                    var sub = new SessionEventSubscription(ctrl2, _invalidate);
                                    _sessionControls.Add(ctrl2);
                                    _watches.Add(sub);
                                }
                                catch { ctrl2.Dispose(); throw; }
                            });
                        }
                    }
                    catch (COMException)
                    {
                        // Missing a source or a second active target is not a valid guard.
                        _invalidate();
                        return;
                    }
                }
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
