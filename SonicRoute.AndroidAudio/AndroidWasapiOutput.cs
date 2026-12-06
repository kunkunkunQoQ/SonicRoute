using System.Diagnostics;
using System.Runtime.InteropServices;
using SonicRoute.Native.Audio;

namespace SonicRoute.AndroidAudio;

// Marshals stream activation, buffer access and release onto the same MTA thread.
internal sealed class AndroidWasapiOutput : IDisposable
{
    private readonly IWasapiPlaybackSource _source;
    private readonly string? _requestedDevice;
    private readonly Guid? _audioSession;
    private readonly AutoResetEvent _control = new(false);
    private readonly object _gate = new();
    private readonly object _commandGate = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private bool _playing, _closing, _exited;
    private int _disposed, _resuming;
    private Exception? _failure;
    private TaskCompletionSource? _pending;
    internal string EndpointId { get; private set; } = "";
    internal int LatencyMs { get; private set; }
    internal double DefaultPeriodMs { get; private set; }
    internal RenderStreamFormat StreamFormat { get; private set; }
    internal Exception? Failure => Volatile.Read(ref _failure);
    internal event Action<Exception>? Failed;

    internal AndroidWasapiOutput(IWasapiPlaybackSource source, string? endpoint, Guid? audioSession)
    {
        _source = source;
        _requestedDevice = endpoint;
        _audioSession = audioSession;
        _thread = new Thread(RenderLoop) { IsBackground = true, Name = "SonicRoute WASAPI playback" };
        _thread.SetApartmentState(ApartmentState.MTA);
        try { _thread.Start(); }
        catch { _control.Dispose(); throw; }
        try { _ready.Task.WaitAsync(TimeSpan.FromSeconds(6)).GetAwaiter().GetResult(); }
        catch { Dispose(); throw; }
    }

    private void RenderLoop()
    {
        WasapiRecovery.Resuming += Resume;
        try
        {
            using var mta = new MtaScope();
            using var devices = new Endpoints();
            int retries = 0;
            while (true)
            {
                lock (_gate) { if (_closing) return; }
                long openedAt = Stopwatch.GetTimestamp();
                try
                {
                    using var device = _requestedDevice == null ? devices.Default(Flow.Render, Role.Multimedia) : devices.Open(_requestedDevice);
                    EndpointId = Endpoints.Id(device);
                    RenderTo(device);
                    return;
                }
                catch (COMException error) when (_ready.Task.IsCompletedSuccessfully && WasapiRecovery.CanReopen(error))
                {
                    if (Stopwatch.GetElapsedTime(openedAt).TotalSeconds > 5) retries = 0;
                    if (++retries > 3) throw;
                    if (_source is AndroidPcmSource pcm) pcm.DiscardStalePlayback();
                    _control.WaitOne(retries switch { 1 => 80, 2 => 250, _ => 600 });
                }
            }
        }
        catch (Exception ex)
        {
            lock (_gate) { Volatile.Write(ref _failure, ex); _pending?.TrySetException(ex); }
            if (!_ready.TrySetException(ex)) ThreadPool.QueueUserWorkItem(_ => Failed?.Invoke(ex));
        }
        finally
        {
            WasapiRecovery.Resuming -= Resume;
            lock (_gate)
            {
                _exited = true;
                _control.Dispose();
            }
        }
    }

    private void Resume()
    {
        Interlocked.Exchange(ref _resuming, 1);
        lock (_gate) { if (!_exited) _control.Set(); }
    }

    private void RenderTo(Com device)
    {
        var pcm = _source as AndroidPcmSource;
        var mode = pcm?.LatencyMode ?? AudioLatencyMode.Balanced;
        using var query = Endpoints.Activate(device, Endpoints.AudioClient);
        DefaultPeriodMs = SharedAudioBuffers.DefaultPeriod(query) / 10_000d;
        var candidates = AudioLatencyProfile.For(mode).GetWasapiLatencyCandidates(DefaultPeriodMs);
        var wave = _source.WaveFormat;
        var requested = new PcmFormat
        {
            Tag = (ushort)wave.Encoding, Channels = checked((ushort)wave.Channels),
            Rate = checked((uint)wave.SampleRate), AverageBytes = checked((uint)wave.AverageBytesPerSecond),
            Alignment = checked((ushort)wave.BlockAlign), Bits = checked((ushort)wave.BitsPerSample)
        };
        using var output = new PcmRender(device, _audioSession, requested, preferMix: pcm != null,
            mode switch { AudioLatencyMode.UltraLow => 5, AudioLatencyMode.Stable => 10, _ => 7 }, candidates);
        StreamFormat = output.Settings;
        LatencyMs = output.Settings.NegotiatedPeriod
            ? (int)Math.Ceiling(output.PeriodFrames * 1000d / output.SampleRate) : output.Settings.LegacyBufferRequestMs;
        int lead = Math.Min((int)output.Capacity, output.PeriodFrames * (mode == AudioLatencyMode.Stable ? 3 : 2));
        using var clock = pcm == null ? null : output.OpenClock();
        var rate = pcm == null ? null : new AndroidPcmSource.PlaybackRate(output.SampleRate);
        byte[]? data = pcm == null ? new byte[lead * wave.BlockAlign] : null;
        float[]? scratch = pcm != null && !output.FloatOutput ? new float[lead * AndroidPcmSource.Channels] : null;
        long now = 0, previous = 0;
        double clockRate = 1d;
        PcmFloatFill fill = samples => pcm!.ReadForWasapi(samples, rate!, now, clockRate);
        WaitHandle[] waits = [_control, output.BufferEvent];
        bool running = false;
        _ready.TrySetResult();
        using var realtime = AudioThreadPriority.Enter();
        while (true)
        {
            bool play;
            TaskCompletionSource? command;
            lock (_gate) { if (_closing) break; play = _playing; command = _pending; }
            if (play)
            {
                now = Stopwatch.GetTimestamp();
                bool resuming = Interlocked.Exchange(ref _resuming, 0) != 0;
                if (running && (resuming || now - previous > Stopwatch.Frequency / 4))
                {
                    output.StopAndReset();
                    running = false;
                    clock?.Reset();
                    rate?.Reset();
                    pcm?.DiscardStalePlayback();
                }
                previous = now;
                int frames = lead - (int)output.Padding;
                if (frames > 0)
                {
                    clockRate = running ? clock?.RateAt(now) ?? 1d : 1d;
                    if (output.FloatOutput && pcm != null) output.WriteFloat(frames, fill);
                    else if (scratch != null)
                    {
                        var samples = scratch.AsSpan(0, frames * AndroidPcmSource.Channels);
                        fill(samples);
                        output.WriteFloat(samples);
                    }
                    else FillFallback(output, data!, frames * wave.BlockAlign);
                }
                if (!running) { output.Start(); running = true; }
            }
            else if (running)
            {
                output.StopAndReset();
                running = false;
                clock?.Reset();
                rate?.Reset();
            }
            command?.TrySetResult();
            if (running) WaitHandle.WaitAny(waits);
            else _control.WaitOne();
        }
    }

    private void FillFallback(PcmRender output, byte[] data, int bytes)
    {
        int actual = _source.Read(data, 0, bytes);
        if ((uint)actual > (uint)bytes) throw new InvalidDataException("Invalid PCM read length.");
        Array.Clear(data, actual, bytes - actual);
        output.WriteAvailable(data.AsSpan(0, bytes));
    }

    internal void SetPlaying(bool value)
    {
        lock (_commandGate)
        {
            var command = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                if (_failure != null) throw new IOException("WASAPI render thread stopped", _failure);
                ObjectDisposedException.ThrowIf(_closing, this);
                _playing = value;
                _pending = command;
                _control.Set();
            }
            try { command.Task.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult(); }
            catch (TimeoutException) { Dispose(); throw; }
            lock (_gate) _pending = null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_gate)
        {
            _closing = true;
            _pending?.TrySetCanceled();
            if (!_exited) _control.Set();
        }
        // A stuck driver cannot hold the application UI on shutdown. The MTA remains
        // the sole owner and releases COM objects and wait handles upon returning.
        if (_thread.IsAlive && _thread != Thread.CurrentThread) _thread.Join(TimeSpan.FromSeconds(2));
    }
}

