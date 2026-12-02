using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Product;

namespace SonicRoute.AndroidAudio;

internal sealed class DesktopMirrorPlayer : IDisposable
{
    private const int Rate = CapturedPcm.SampleRate, MuteBit = 1 << 9;
    private readonly CapturedPcmQueue _packets = new(Rate / 8);
    private readonly AutoResetEvent _wake = new(false);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly MirrorMeasurement _measurement;
    private readonly Thread _thread;
    private int _closed, _resuming, _wantInput = 1;
    private int _gain = MirrorGainState.DefaultMaximumVolumePercent;
    private int _deviceRate, _period, _capacity, _padding, _queued, _driftPpm;
    private bool _negotiatedPeriod;
    private long _lastService, _wakeAfter;
    private long _written, _dropped, _emptyAfterStart, _firstWrite, _signalFrames;
    internal string EndpointId { get; private set; } = "";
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
        _measurement.Milliseconds(Volatile.Read(ref _firstWrite)), Volatile.Read(ref _signalFrames))
    {
        Buffer = !_measurement.Enabled ? null : new(Volatile.Read(ref _deviceRate), Volatile.Read(ref _period),
            Volatile.Read(ref _capacity), Volatile.Read(ref _padding), Volatile.Read(ref _queued),
            Volatile.Read(ref _driftPpm), Volatile.Read(ref _negotiatedPeriod))
    };

    internal void Write(CapturedPcm packet)
    {
        if (Volatile.Read(ref _closed) != 0) return;
        _packets.Write(packet);
        bool waiting = Volatile.Read(ref _wantInput) != 0 && Interlocked.Exchange(ref _wantInput, 0) != 0;
        if (waiting || packet.Timing.Arrival - Volatile.Read(ref _lastService) > Volatile.Read(ref _wakeAfter))
            Signal();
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
            while (Volatile.Read(ref _closed) == 0)
            {
                long openedAt = Stopwatch.GetTimestamp();
                try
                {
                    using var endpoint = requested == null ? endpoints.Default(Flow.Render, Role.Multimedia) : endpoints.Open(requested);
                    EndpointId = Endpoints.Id(endpoint);
                    using var output = new PcmRender(endpoint, Guid.Empty, preferMix: true);
                    using var clock = output.OpenClock();
                    using var playback = new Playback(this, output);
                    _deviceRate = output.SampleRate;
                    _period = output.PeriodFrames;
                    _capacity = (int)output.Capacity;
                    _negotiatedPeriod = output.Settings.NegotiatedPeriod;
                    Volatile.Write(ref _wakeAfter, Math.Max(Stopwatch.Frequency / 100,
                        output.PeriodFrames * 2L * Stopwatch.Frequency / output.SampleRate));
                    _ready.TrySetResult();
                    using var priority = AudioThreadPriority.Enter();
                    playback.Run(clock);
                }
                catch (COMException error) when (_ready.Task.IsCompletedSuccessfully && WasapiRecovery.CanReopen(error))
                {
                    if (Stopwatch.GetElapsedTime(openedAt).TotalSeconds > 5) retries = 0;
                    if (++retries > 3) throw;
                    _packets.Trim(0, Stopwatch.GetTimestamp());
                    Thread.Sleep(retries switch { 1 => 80, 2 => 250, _ => 600 });
                }
            }
        }
        catch (Exception error)
        {
            if (!_ready.TrySetException(error) && Volatile.Read(ref _closed) == 0) Failed?.Invoke(error);
        }
        finally
        {
            WasapiRecovery.Resuming -= Resume;
            Interlocked.Exchange(ref _closed, 1);
            _packets.Dispose();
            _wake.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _packets.Dispose();
        Signal();
        // An invalidated driver can be stuck in a native call. It owns its interfaces
        // until it returns. Waiting here must never hold the capture or another sink.
        if (_thread != Thread.CurrentThread) _thread.Join(350);
    }

    private sealed class Playback : IDisposable
    {
        private const int MaximumFrames = Rate / 8;
        private readonly DesktopMirrorPlayer _sink;
        private readonly PcmRender _output;
        private readonly WaitHandle[] _wait;
        private readonly int _lead, _periodIn, _fadeFrames;
        private readonly double _nominalStep;
        private readonly StereoResampler _resampler;
        private readonly float[] _ring = ArrayPool<float>.Shared.Rent(MaximumFrames * 2);
        private readonly float[] _scratch;
        private AudioDrift _drift;
        private CapturedPcm? _current;
        private long _generation, _sequence, _lastArrival, _lastPass, _lastShortage, _primingSince, _pendingShortage;
        private double _clockRate = 1d;
        private int _offset, _head, _frames, _packetFrames, _reserve, _fadeLeft;
        private float _lastL, _lastR, _fromL, _fromR;
        private bool _resampling, _running, _starved;

        internal Playback(DesktopMirrorPlayer sink, PcmRender output)
        {
            (_sink, _output) = (sink, output);
            _wait = [sink._wake, output.BufferEvent];
            _nominalStep = Rate / (double)output.SampleRate;
            _lead = Math.Min(checked((int)output.Capacity), output.PeriodFrames * 2);
            _periodIn = Math.Max(1, (int)Math.Round(output.PeriodFrames * _nominalStep));
            _packetFrames = _periodIn;
            _fadeFrames = Math.Max(1, output.SampleRate / 1000);
            _resampling = output.SampleRate != Rate;
            _resampler = new StereoResampler(_nominalStep);
            _scratch = ArrayPool<float>.Shared.Rent(Math.Max(_lead, _fadeFrames) * 2);
        }

        private int Buffered => _frames + (_current == null ? 0 : _current.Frames - _offset) + _sink._packets.Frames;

        internal void Run(AudioClockReader? clock)
        {
            while (Volatile.Read(ref _sink._closed) == 0)
            {
                long now = Stopwatch.GetTimestamp();
                Volatile.Write(ref _sink._lastService, now);
                int cadence = Math.Max(_packetFrames, _periodIn);
                int keep = Math.Min(MaximumFrames, cadence * 2 + _reserve);
                int high = Math.Min(MaximumFrames, keep + cadence * 2);
                long oldest = now - Math.Max(Stopwatch.Frequency * 80 / 1000, high * 2L * Stopwatch.Frequency / Rate);
                bool resuming = Interlocked.Exchange(ref _sink._resuming, 0) != 0;
                if (resuming || (_lastPass != 0 && now - _lastPass > Stopwatch.Frequency / 5) ||
                    (_current != null && _current.Timing.EarliestTime < oldest) ||
                    (_frames > 0 && _lastArrival < oldest))
                {
                    DropBuffered();
                    if (resuming) _sink._packets.Trim(0, now);
                    if (_running)
                    {
                        _output.StopAndReset();
                        _running = false;
                    }
                    clock?.Reset();
                    _lastL = _lastR = 0;
                    BreakContinuity();
                }
                _lastPass = now;
                if (Buffered > high || (_sink._packets.Frames > 0 && _sink._packets.Trim(int.MaxValue, oldest)))
                {
                    DropBuffered();
                    _sink._packets.Trim(keep, oldest);
                    BreakContinuity();
                }
                TakePacket();
                int padding = _running ? (int)_output.Padding : 0;
                bool fresh = _current != null || (_lastArrival != 0 &&
                    now - _lastArrival < cadence * 3L * Stopwatch.Frequency / (2 * Rate));
                if (!_running && Buffered == 0)
                {
                    WaitForInput(Timeout.Infinite);
                    continue;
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

                double correction = _drift.Ratio;
                _resampling |= Math.Abs(correction - 1d) > 0.00005;
                int writable = Math.Max(0, _lead - padding);
                int sent = writable == 0 ? 0 : Fill(writable, correction);
                if (sent > 0)
                {
                    _starved = false;
                    if (!_running) { _output.Start(); _running = true; }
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
                        clock?.Reset();
                        _lastL = _lastR = 0;
                        BreakContinuity();
                    }
                }
                if (_running && fresh && !_starved)
                {
                    // Padding is stepped at the device period. It paces filling,
                    // while sustained excess is measured in the unsubmitted FIFO.
                    double queued = Buffered;
                    if (_resampling) queued = Math.Max(0, queued - _resampler.Lookahead);
                    correction = _drift.Observe(now, queued / Rate,
                        _reserve / (double)Rate, _clockRate / (clock?.RateAt(now) ?? 1d));
                }
                if (_reserve > 0 && now - _lastShortage > 10 * Stopwatch.Frequency)
                {
                    _reserve = Math.Max(0, _reserve - Math.Max(1, _periodIn / 8));
                    _lastShortage = now;
                }
                if (_sink._measurement.Enabled)
                {
                    Volatile.Write(ref _sink._padding, padding);
                    Volatile.Write(ref _sink._queued, Buffered);
                    Volatile.Write(ref _sink._driftPpm, (int)Math.Round((correction - 1d) * 1_000_000));
                }
                if (_running)
                {
                    // Arm before looking for work to avoid missing a packet
                    // while the endpoint needs its next period of audio.
                    bool needsInput = padding < _output.PeriodFrames;
                    Interlocked.Exchange(ref _sink._wantInput, needsInput ? 1 : 0);
                    if (needsInput && _sink._packets.Frames != 0) continue;
                    WaitHandle.WaitAny(_wait);
                }
                else if (sent == 0)
                    WaitForInput(Buffered > 0 ? Math.Clamp(_periodIn * 1000 / Rate, 2, 40) : Timeout.Infinite);
            }
        }

        private void WaitForInput(int timeout, bool priming = false)
        {
            Interlocked.Exchange(ref _sink._wantInput, 1);
            if (Volatile.Read(ref _sink._closed) == 0 && (priming || _sink._packets.Frames == 0))
                _sink._wake.WaitOne(timeout);
        }

        private void TakePacket()
        {
            if (_current != null) return;
            _current = _sink._packets.Take();
            if (_current == null) return;
            var timing = _current.Timing;
            bool continuous = _generation == timing.Generation && timing.Sequence == _sequence + 1;
            if (_generation != 0 && !continuous)
            {
                _sink._dropped += _frames;
                _frames = _head = 0;
                BreakContinuity();
            }
            if (_pendingShortage != 0)
            {
                if (continuous && timing.Arrival - _lastArrival < Stopwatch.Frequency / 12
                    && _pendingShortage - _lastShortage > Stopwatch.Frequency / 2)
                {
                    int ceiling = Math.Max(Rate / 50, Math.Max(_packetFrames, _periodIn));
                    _reserve = Math.Min(ceiling, _reserve + Math.Max(1, _periodIn / 2));
                    _lastShortage = _pendingShortage;
                }
                _pendingShortage = 0;
            }
            (_generation, _sequence, _lastArrival, _clockRate) = (timing.Generation, timing.Sequence, timing.Arrival, timing.ClockRate);
            // Track packet cadence separately from the buffer's capacity.
            _packetFrames = Math.Clamp(_current.Frames, 1, Rate / 20);
            int keep = Math.Min(MaximumFrames, Math.Max(_packetFrames, _periodIn) * 2 + _reserve);
            _offset = Math.Max(0, _current.Frames - keep);
            _sink._dropped += _offset;
            if (_offset != 0) BreakContinuity();
        }

        private int Fill(int frames, double correction)
        {
            int gainState = Volatile.Read(ref _sink._gain);
            float gain = (gainState & MuteBit) != 0 ? 0 : gainState / 100f;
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
                    ToFloat(source, target);
                    Emit(target, gain);
                }
                else
                {
                    bool silent = gain == 0 || _current.Silent;
                    if (silent) _output.WriteSilence(take);
                    else _output.WritePcm16(source, gain);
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
            var samples = MemoryMarshal.Cast<byte, short>(packet.Bytes.Span[(offset * 4)..]);
            int first = Math.Min(samples.Length, _ring.Length - end);
            ToFloat(samples[..first], _ring.AsSpan(end, first));
            ToFloat(samples[first..], _ring);
            _frames += length;
        }

        private static void ToFloat(ReadOnlySpan<short> source, Span<float> target)
        {
            for (int i = 0; i < source.Length; i++) target[i] = source[i] * (1f / 32768f);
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
            for (int i = 0; i < samples.Length; i += 2)
            {
                float mix = _fadeLeft > 0 ? --_fadeLeft / (float)_fadeFrames : 0;
                samples[i] = Math.Clamp(samples[i] * gain * (1 - mix) + _fromL * mix, -1f, 1f);
                samples[i + 1] = Math.Clamp(samples[i + 1] * gain * (1 - mix) + _fromR * mix, -1f, 1f);
            }
            _output.WriteFloat(samples);
            (_lastL, _lastR) = (samples[^2], samples[^1]);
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
            _output.WriteFloat(tail);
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

        private void DropBuffered()
        {
            _sink._dropped += _frames + (_current == null ? 0 : _current.Frames - _offset);
            _frames = _head = 0;
            ReleasePacket();
        }

        public void Dispose()
        {
            ReleasePacket();
            ArrayPool<float>.Shared.Return(_ring);
            ArrayPool<float>.Shared.Return(_scratch);
        }
    }
}
