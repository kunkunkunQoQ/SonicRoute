using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SonicRoute.Native.Audio;

internal static unsafe partial class AppAudioCapture
{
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
}
