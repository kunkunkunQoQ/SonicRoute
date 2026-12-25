using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace SonicRoute.Native.Audio;

[StructLayout(LayoutKind.Sequential, Pack = 2)]
internal struct PcmFormat
{
    internal ushort Tag, Channels;
    internal uint Rate, AverageBytes;
    internal ushort Alignment, Bits, Extra;
    internal static PcmFormat Stereo48() => new() {Tag=1,Channels=2,Rate=48_000,AverageBytes=192_000,Alignment=4,Bits=16};
    internal static PcmFormat Stereo48Float() => new() {Tag=3,Channels=2,Rate=48_000,AverageBytes=384_000,Alignment=8,Bits=32};
}

internal abstract unsafe class AudioStream : IDisposable
{
    protected Com Client = null!;
    protected Com? Service;
    internal readonly AutoResetEvent BufferEvent = new(false);
    private bool _running;
    private bool _disposed;
    protected AudioStream() { }
    protected AudioStream(Com client) => Client = client;
    internal void Start()
    {
        Com.Check(Client.Call(10),"IAudioClient.Start");
        _running = true;
    }
    internal void StopAndReset()
    {
        if (_running) Com.Check(Client.Call(11), "IAudioClient.Stop");
        _running = false;
        Com.Check(Client.Call(12), "IAudioClient.Reset");
    }
    public virtual void Dispose() => DisposeStream();
    protected bool DisposeStream()
    {
        if (_disposed) return false;
        _disposed = true;
        try { return _running && Client.Call(11) >= 0; }
        finally { Service?.Dispose(); Client?.Dispose(); BufferEvent.Dispose(); }
    }
}
internal sealed unsafe class PcmRender : AudioStream
{
    private readonly uint _capacity;
    private readonly SharedAudioBuffers.ProbeEntry? _idleRetry;
    internal RenderStreamFormat Settings { get; }
    internal int SampleRate => (int)Settings.Format.Rate;
    internal int PeriodFrames => (int)Settings.PeriodFrames;
    internal bool FloatOutput => Settings.Format.Tag == 3;

    internal PcmRender(Com endpoint, Guid session, bool preferMix = false, bool allowSurround = false, int periodFloorMs = 5)
        : this(endpoint, session, PcmFormat.Stereo48(), preferMix, periodFloorMs, [0, 20, 100], allowSurround) { }

    internal PcmRender(Com endpoint, Guid? session, PcmFormat requested, bool preferMix,
        int periodFloorMs, ReadOnlySpan<int> fallbackMs, bool allowSurround = false)
    {
        try
        {
            Client = SharedAudioBuffers.OpenSharedRender(endpoint, requested, preferMix, session, BufferEvent,
                periodFloorMs, fallbackMs, out var settings, out var idleRetry, allowSurround);
            Settings = settings;
            Service = SharedAudioBuffers.OpenRenderService(Client);
            _capacity = SharedAudioBuffers.Capacity(Client);
            if (_capacity == 0) throw new InvalidOperationException("WASAPI returned an empty render buffer.");
            _idleRetry = idleRetry;
        }
        catch { Dispose(); throw; }
    }
    public override void Dispose()
    {
        // Count the retry interval from the last clean retirement of this exact fallback.
        // Invalidation removes the entry: an old owner cannot reinsert or refresh its successor.
        if (DisposeStream()) _idleRetry?.BackOff();
    }
    internal uint Capacity => _capacity;
    internal int WriteAvailable(ReadOnlySpan<byte> frames) => SharedAudioBuffers.Write(Service!, frames, Settings.Format.Alignment);
    internal uint Available => _capacity - Math.Min(_capacity, Padding);
    internal uint Padding => SharedAudioBuffers.Padding(Client);
    internal AudioClockReader? OpenClock() => AudioClockReader.TryOpen(Client);
    internal void WriteSilence(int frames)
    {
        if (frames <= 0) return;
        SharedAudioBuffers.Acquire(Service!, (uint)frames);
        SharedAudioBuffers.Release(Service!, (uint)frames, 2);
    }
    internal void WriteFloat(ReadOnlySpan<float> stereo, float gain = 1f)
    {
        if ((stereo.Length & 1) != 0) throw new ArgumentException("Partial stereo frame.", nameof(stereo));
        int channels = Settings.Format.Channels;
        uint frames = (uint)stereo.Length / 2;
        nint target = SharedAudioBuffers.Acquire(Service!, frames);
        uint committed = 0;
        try
        {
            if (FloatOutput)
            {
                var pcm = new Span<float>((void*)target, (int)frames * channels);
                bool softLimit = gain > 1f;
                if (channels == 2)
                {
                    ProcessLoopbackSupport.ApplyGainFloat(stereo, pcm, gain);
                }
                else if (channels == 8 && Avx2.IsSupported)
                {
                    int i = 0, dst = 0;
                    var vScale = Vector256.Create(gain);
                    var lo = Vector256.Create(-1f);
                    var hi = Vector256.Create(1f);
                    ref float srcRef = ref MemoryMarshal.GetReference(stereo);
                    ref float dstRef = ref MemoryMarshal.GetReference(pcm);
                    for (; i <= stereo.Length - 8; i += 8, dst += 32)
                    {
                        var f = Vector256.LoadUnsafe(ref srcRef, (nuint)i) * vScale;
                        f = softLimit ? ProcessLoopbackSupport.SoftLimitVector256(f) : Vector256.MinNative(hi, Vector256.MaxNative(lo, f));
                        WriteSurround(ref dstRef, dst, f);
                    }
                    for (; i < stereo.Length; i += 2, dst += 8)
                    {
                        float l = softLimit ? ProcessLoopbackSupport.SoftLimitSample(stereo[i] * gain) : Math.Clamp(stereo[i] * gain, -1f, 1f);
                        float r = softLimit ? ProcessLoopbackSupport.SoftLimitSample(stereo[i + 1] * gain) : Math.Clamp(stereo[i + 1] * gain, -1f, 1f);
                        Vector256.Create(l, r, 0f, 0f, 0f, 0f, 0f, 0f).StoreUnsafe(ref dstRef, (nuint)dst);
                    }
                }
                else
                {
                    pcm.Clear();
                    if (softLimit)
                    {
                        for (int i = 0, dst = 0; i < stereo.Length; i += 2, dst += channels)
                        {
                            pcm[dst] = ProcessLoopbackSupport.SoftLimitSample(stereo[i] * gain);
                            pcm[dst + 1] = ProcessLoopbackSupport.SoftLimitSample(stereo[i + 1] * gain);
                        }
                    }
                    else
                    {
                        for (int i = 0, dst = 0; i < stereo.Length; i += 2, dst += channels)
                        {
                            pcm[dst] = Math.Clamp(stereo[i] * gain, -1f, 1f);
                            pcm[dst + 1] = Math.Clamp(stereo[i + 1] * gain, -1f, 1f);
                        }
                    }
                }
            }
            else
            {
                var pcm = new Span<short>((void*)target, stereo.Length);
                if (gain == 1f) ProcessLoopbackSupport.FloatToPcm16(stereo, pcm);
                else if (gain > 1f)
                {
                    for (int i = 0; i < stereo.Length; i++)
                    {
                        float s = ProcessLoopbackSupport.SoftLimitSample(stereo[i] * gain);
                        pcm[i] = (short)Math.Clamp((int)MathF.Round(s * 32768f), short.MinValue, short.MaxValue);
                    }
                }
                else
                {
                    for (int i = 0; i < stereo.Length; i++)
                    {
                        float s = stereo[i] * gain;
                        pcm[i] = float.IsNaN(s) || float.IsInfinity(s) ? (short)0
                            : (short)Math.Clamp((int)MathF.Round(Math.Clamp(s, -1f, 1f) * 32768f), short.MinValue, short.MaxValue);
                    }
                }
            }
            committed = frames;
        }
        finally { SharedAudioBuffers.Release(Service!, committed, 0); }
    }
    internal void WriteFloat(int frames, PcmFloatFill fill)
    {
        if (!FloatOutput || Settings.Format.Channels != 2) throw new InvalidOperationException("Expected a stereo float render stream.");
        nint target = SharedAudioBuffers.Acquire(Service!, (uint)frames);
        uint committed = 0;
        try
        {
            fill(new Span<float>((void*)target, frames * 2));
            committed = (uint)frames;
        }
        finally { SharedAudioBuffers.Release(Service!, committed, 0); }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteSurround(ref float dst, int offset, Vector256<float> samples)
    {
        // Each 64-bit lane carries the complete front-left/front-right pair.
        var pairs = samples.AsInt64();
        var mask = Vector256.Create(-1L, 0, 0, 0);
        (pairs & mask).AsSingle().StoreUnsafe(ref dst, (nuint)offset);
        (Avx2.Permute4x64(pairs, 0x55) & mask).AsSingle().StoreUnsafe(ref dst, (nuint)(offset + 8));
        (Avx2.Permute4x64(pairs, 0xAA) & mask).AsSingle().StoreUnsafe(ref dst, (nuint)(offset + 16));
        (Avx2.Permute4x64(pairs, 0xFF) & mask).AsSingle().StoreUnsafe(ref dst, (nuint)(offset + 24));
    }
    internal void WritePcm16(ReadOnlySpan<short> stereo, float gain)
    {
        if ((stereo.Length & 1) != 0) throw new ArgumentException("Partial stereo frame.", nameof(stereo));
        if (!FloatOutput && gain == 1f) { WriteAvailable(MemoryMarshal.AsBytes(stereo)); return; }
        uint frames = (uint)stereo.Length / 2;
        nint target = SharedAudioBuffers.Acquire(Service!, frames);
        uint committed = 0;
        try
        {
            if (FloatOutput)
            {
                int channels = Settings.Format.Channels;
                var pcm = new Span<float>((void*)target, (int)frames * channels);
                float scale = gain / 32768f;
                bool softLimit = gain > 1f;
                if (channels == 2 && Vector256.IsHardwareAccelerated && stereo.Length >= 8)
                {
                    var vScale = Vector256.Create(scale);
                    var vMin = Vector256.Create(-1f);
                    var vMax = Vector256.Create(1f);
                    ref short srcRef = ref MemoryMarshal.GetReference(stereo);
                    ref float dstRef = ref MemoryMarshal.GetReference(pcm);
                    int i = 0, limit = stereo.Length - 8;
                    for (; i <= limit; i += 8)
                    {
                        var s16 = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                        var (lo, hi) = Vector128.Widen(s16);
                        var f = Vector256.ConvertToSingle(Vector256.Create(lo, hi)) * vScale;
                        if (softLimit) f = ProcessLoopbackSupport.SoftLimitVector256(f);
                        else if (gain < -1f) f = Vector256.MinNative(vMax, Vector256.MaxNative(vMin, f));
                        f.StoreUnsafe(ref dstRef, (nuint)i);
                    }
                    for (; i < stereo.Length; i++)
                        pcm[i] = softLimit ? ProcessLoopbackSupport.SoftLimitSample(stereo[i] * scale) : Math.Clamp(stereo[i] * scale, -1f, 1f);
                }
                else if (channels == 8 && Avx2.IsSupported)
                {
                    int i = 0, dst = 0;
                    var vScale = Vector256.Create(scale);
                    var lo = Vector256.Create(-1f);
                    var hi = Vector256.Create(1f);
                    ref short srcRef = ref MemoryMarshal.GetReference(stereo);
                    ref float dstRef = ref MemoryMarshal.GetReference(pcm);
                    for (; i <= stereo.Length - 8; i += 8, dst += 32)
                    {
                        var f = Vector256.ConvertToSingle(Avx2.ConvertToVector256Int32(Vector128.LoadUnsafe(ref srcRef, (nuint)i))) * vScale;
                        if (softLimit) f = ProcessLoopbackSupport.SoftLimitVector256(f);
                        else if (gain < -1f) f = Vector256.MinNative(hi, Vector256.MaxNative(lo, f));
                        WriteSurround(ref dstRef, dst, f);
                    }
                    for (; i < stereo.Length; i += 2, dst += 8)
                    {
                        float l = softLimit ? ProcessLoopbackSupport.SoftLimitSample(stereo[i] * scale) : Math.Clamp(stereo[i] * scale, -1f, 1f);
                        float r = softLimit ? ProcessLoopbackSupport.SoftLimitSample(stereo[i + 1] * scale) : Math.Clamp(stereo[i + 1] * scale, -1f, 1f);
                        Vector256.Create(l, r, 0f, 0f, 0f, 0f, 0f, 0f).StoreUnsafe(ref dstRef, (nuint)dst);
                    }
                }
                else
                {
                    if (channels != 2) pcm.Clear();
                    for (int i = 0, dst = 0; i < stereo.Length; i += 2, dst += channels)
                    {
                        pcm[dst] = softLimit ? ProcessLoopbackSupport.SoftLimitSample(stereo[i] * scale) : Math.Clamp(stereo[i] * scale, -1f, 1f);
                        pcm[dst + 1] = softLimit ? ProcessLoopbackSupport.SoftLimitSample(stereo[i + 1] * scale) : Math.Clamp(stereo[i + 1] * scale, -1f, 1f);
                    }
                }
            }
            else
            {
                var pcm = new Span<short>((void*)target, stereo.Length);
                if (gain > 1f)
                {
                    float scale = gain / 32768f;
                    for (int i = 0; i < stereo.Length; i++)
                        pcm[i] = (short)Math.Clamp((int)MathF.Round(ProcessLoopbackSupport.SoftLimitSample(stereo[i] * scale) * 32768f), short.MinValue, short.MaxValue);
                }
                else
                {
                    for (int i = 0; i < stereo.Length; i++)
                        pcm[i] = (short)Math.Clamp((int)MathF.Round(stereo[i] * gain), short.MinValue, short.MaxValue);
                }
            }
            committed = frames;
        }
        finally { SharedAudioBuffers.Release(Service!, committed, 0); }
    }
    internal Com GetControl() => Client.Service(14,new("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"));
    internal Com GetSimpleVolume() => Client.Service(14,Endpoints.SimpleVolume);
    internal int Write(ReadOnlySpan<short> stereo)
    {
        if ((stereo.Length & 1) != 0) throw new ArgumentException("Partial stereo PCM frame.",nameof(stereo));
        uint frames = Math.Min(Available,checked((uint)stereo.Length / 2));
        if (frames == 0) return 0;
        int samples = checked((int)frames * 2);
        WritePcm16(stereo[..samples], 1f);
        return (int)frames;
    }
}

[GeneratedComInterface, Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
internal partial interface ICompletion
{
    [PreserveSig] int ActivateCompleted(nint operation);
}
[GeneratedComInterface, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
internal partial interface IAgile { }
[GeneratedComClass]
internal sealed unsafe partial class LoopbackCompletion : ICompletion, IAgile
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private bool _abandoned;
    private nint _result;
    private int _hr;
    private bool _lateResultReleased;
    internal Task Completed => _ready.Task;
    internal bool LateResultReleased { get { lock (_gate) return _lateResultReleased; } }
    public int ActivateCompleted(nint operation)
    {
        int activation = -1;
        nint result = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint,int*,nint*,int>)Com.Slot(operation,3))(operation,&activation,&result);
        lock (_gate)
        {
            _hr = hr < 0 ? hr : activation;
            if (_abandoned || _hr < 0)
            {
                _lateResultReleased = _abandoned && result != 0;
                Com.Release(result);
            }
            else _result = result;
        }
        _ready.TrySetResult();
        return 0;
    }
    internal Com Take(TimeSpan timeout, CancellationToken token)
    {
        _ready.Task.WaitAsync(timeout,token).GetAwaiter().GetResult();
        lock (_gate)
        {
            Com.Check(_hr, "GetActivateResult");
            if (_result == 0) Com.Check(unchecked((int)0x80004002), "Process loopback IAudioClient");
            return new(Interlocked.Exchange(ref _result, 0));
        }
    }
    internal void Abandon()
    {
        lock (_gate)
        {
            _abandoned = true;
            Com.Release(Interlocked.Exchange(ref _result,0));
        }
    }
}
internal delegate void PcmPacket(ReadOnlySpan<short> samples);
internal delegate void PcmFloatFill(Span<float> samples);

// Single capture worker owns WaitForPacket, Drain and Dispose. Its caller cancels
// the token, joins that worker and then releases the token source.
internal sealed unsafe class ProcessCapture : AudioStream
{
    private readonly CancellationToken _token;
    private readonly WaitHandle[] _waits;
    private readonly int _resumeIndex = -1;
    private readonly CapturedPcmPool _packets = new();
    private readonly int _pollMilliseconds;
    private readonly bool _floatSamples, _excludeProcessTree;
    private bool _verified;
    private AudioClockEstimate _clock;
    private static long _nextGeneration;
    private long _generation = Interlocked.Increment(ref _nextGeneration), _sequence, _lastArrival;
    private long _timestampOffset = -1;
    private ulong _lastQpc;
    internal bool EventDriven { get; private set; }
    internal long Discontinuities { get; private set; }
    internal static void Run(uint pid, Guid session, CancellationToken token, Action<CapturedPcm> packet,
        Action<ProcessCapture>? started, bool excludeProcessTree = false)
    {
        using var mta = new MtaScope();
        using var resume = new AutoResetEvent(false);
        void Wake() { try { resume.Set(); } catch (ObjectDisposedException) { } }
        WasapiRecovery.Resuming += Wake;
        try { RunUntilStopped(pid, session, token, packet, started, excludeProcessTree, resume); }
        finally { WasapiRecovery.Resuming -= Wake; }
    }

    private static void RunUntilStopped(uint pid, Guid session, CancellationToken token, Action<CapturedPcm> packet,
        Action<ProcessCapture>? started, bool excludeProcessTree, WaitHandle resume)
    {
        int retries = 0;
        bool previouslyStarted = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            long openedAt = Stopwatch.GetTimestamp();
            try
            {
                using var capture = new ProcessCapture(pid, session, token, excludeProcessTree: excludeProcessTree, resume: resume);
                capture.Start();
                previouslyStarted = true;
                started?.Invoke(capture);
                using var priority = AudioThreadPriority.Enter(proAudio: true);
                while (capture.WaitForPacket(Timeout.Infinite)) capture.DrainShared(packet);
            }
            catch (COMException error) when (!previouslyStarted && ProcessLoopbackSupport.IsUnsupported(error.HResult))
            {
                throw ProcessLoopbackSupport.ReportUnavailable(error, excludeProcessTree);
            }
            catch (Exception error) when (previouslyStarted &&
                (error is TimeoutException || error is COMException com && WasapiRecovery.CanReopen(com)))
            {
                if (Stopwatch.GetElapsedTime(openedAt).TotalSeconds > 5) retries = 0;
                if (++retries > 3) throw;
                token.WaitHandle.WaitOne(retries switch { 1 => 80, 2 => 250, _ => 600 });
            }
        }
    }
    internal static Com Begin(uint processId,ICompletion handler,bool excludeProcessTree = false)
    {
        ProcessLoopbackSupport.EnsureAvailable(excludeProcessTree);
        nint callback = (nint)ComInterfaceMarshaller<ICompletion>.ConvertToUnmanaged(handler);
        nint op = 0;
        try
        {
            // AUDIOCLIENT_ACTIVATION_PARAMS: process loopback, target PID, PROCESS_LOOPBACK_MODE.
            uint* data = stackalloc uint[3] {1,processId,excludeProcessTree ? 1u : 0u};
            PropVariant parameters = new() { Type = 65,BlobSize = 12,Blob = (nint)data };
            Guid iid = Endpoints.AudioClient;
            fixed (char* path = @"VAD\Process_Loopback")
                Com.Check(NativeMethods.ActivateAudioInterfaceAsync(path,&iid,&parameters,callback,&op),"ActivateAudioInterfaceAsync");
            var owner = new Com(op);
            op = 0;
            return owner;
        }
        catch (Exception error) when (ProcessLoopbackSupport.IsUnsupported(error))
        {
            throw ProcessLoopbackSupport.ReportUnavailable(error, excludeProcessTree);
        }
        finally { Com.Release(op); Com.Release(callback); }
    }
    internal static Com Activate(uint processId,CancellationToken token,bool excludeProcessTree = false)
    {
        token.ThrowIfCancellationRequested();
        var handler = new LoopbackCompletion();
        using var operation = Begin(processId,handler,excludeProcessTree);
        try { return handler.Take(TimeSpan.FromSeconds(5),token); }
        catch (Exception error) when (ProcessLoopbackSupport.IsUnsupported(error))
        {
            throw ProcessLoopbackSupport.ReportUnavailable(error, excludeProcessTree);
        }
        finally { handler.Abandon(); }
    }
    internal ProcessCapture(uint pid,Guid session,CancellationToken token,bool preferEvents = true,
        bool excludeProcessTree = false, WaitHandle? resume = null, WaitHandle? extraWake = null) : base(Activate(pid,token,excludeProcessTree))
    {
        _token = token;
        _excludeProcessTree = excludeProcessTree;
        try
        {
            if (resume != null && extraWake != null)
            {
                _waits = [token.WaitHandle, resume, extraWake, BufferEvent];
                _resumeIndex = 1;
            }
            else if (resume != null)
            {
                _waits = [token.WaitHandle, resume, BufferEvent];
                _resumeIndex = 1;
            }
            else if (extraWake != null)
            {
                _waits = [token.WaitHandle, extraWake, BufferEvent];
            }
            else _waits = [token.WaitHandle, BufferEvent];
            // Prefer 32-bit IEEE float so Windows process loopback emits exact zeros
            // for silent processes instead of injecting 16-bit +/-1 LSB TPDF dither.
            var floatFormat = PcmFormat.Stereo48Float();
            var pcm = PcmFormat.Stereo48();
            int hr = TryInitialize(floatFormat, preferEvents ? 0 : 200_000, preferEvents, reopen: false);
            if (hr >= 0) _floatSamples = true;
            if (hr < 0 && preferEvents)
            {
                hr = TryInitialize(floatFormat, 200_000, events: true, reopen: true);
                if (hr >= 0) _floatSamples = true;
            }
            if (hr < 0 && preferEvents && ProcessLoopbackSupport.IsFormatRejection(hr))
            {
                hr = TryInitialize(pcm, 0, events: true, reopen: true);
                if (hr < 0) hr = TryInitialize(pcm, 200_000, events: true, reopen: true);
            }
            if (hr < 0 && preferEvents)
            {
                int floatPoll = TryInitialize(floatFormat, 200_000, events: false, reopen: true);
                if (floatPoll >= 0) { hr = floatPoll; _floatSamples = true; }
                else if (ProcessLoopbackSupport.IsFormatRejection(floatPoll))
                    hr = TryInitialize(pcm, 200_000, events: false, reopen: true);
                else hr = floatPoll;
            }
            if (hr < 0 && !preferEvents && ProcessLoopbackSupport.IsFormatRejection(hr))
                hr = TryInitialize(pcm, 200_000, events: false, reopen: true);
            Com.Check(hr, "IAudioClient.Initialize process loopback");
            if (!EventDriven)
                _pollMilliseconds = Math.Clamp((int)Math.Round(SharedAudioBuffers.DefaultPeriod(Client) / 10_000d), 3, 10);
            Service = Client.Service(14, new("C8ADBD64-E71E-48a0-A4DE-185C395CD317"));
        }
        catch { Dispose(); throw; }

        int TryInitialize(PcmFormat format, long duration, bool events, bool reopen)
        {
            if (reopen)
            {
                Client.Dispose();
                Client = Activate(pid, token, excludeProcessTree);
            }
            // The virtual process client wants an explicit format and loopback flags.
            // Engine-side conversion flags are for ordinary endpoints.
            const uint loopback = 0x00020000;
            int result = SharedAudioBuffers.Initialize(Client, format, loopback, duration, session,
                events ? BufferEvent : null, autoConvert: false);
            if (result >= 0) EventDriven = events;
            return result;
        }
    }
    // Shared render-endpoint loopback uses the same packet reader and pool as
    // process loopback. Never activate a recording device for UI analysis.
    private ProcessCapture(Com endpoint, CancellationToken token, Flow flow)
    {
        try
        {
            _token = token;
            _waits = [token.WaitHandle, BufferEvent];
            _floatSamples = EventDriven = _verified = true;
            Client = Endpoints.Activate(endpoint, Endpoints.AudioClient);
            Com.Check(SharedAudioBuffers.Initialize(Client, PcmFormat.Stereo48Float(), flow == Flow.Render ? 0x00020000u : 0u, 0, null, BufferEvent),
                "IAudioClient.Initialize render loopback");
            Service = Client.Service(14, new("C8ADBD64-E71E-48a0-A4DE-185C395CD317"));
        }
        catch { Dispose(); throw; }
    }

    internal static void RunEndpoint(string id, CancellationToken token, Action<CapturedPcm> packet, Flow flow = Flow.Render)
    {
        using var mta = new MtaScope();
        using var devices = new Endpoints();
        if (!devices.Active(flow).Any(d => d.Id == id)) throw new InvalidDataException();
        using var endpoint = devices.Open(id);
        using var capture = new ProcessCapture(endpoint, token, flow);
        capture.Start();
        while (capture.WaitForPacket(Timeout.Infinite)) capture.DrainShared(packet);
    }

    internal bool WaitForPacket(int timeoutMs)
    {
        _token.ThrowIfCancellationRequested();
        int wait = EventDriven ? timeoutMs : timeoutMs < 0 ? _pollMilliseconds : Math.Min(_pollMilliseconds, timeoutMs);
        int signaled = WaitHandle.WaitAny(_waits, wait);
        _token.ThrowIfCancellationRequested();
        if (_resumeIndex >= 0 && signaled == _resumeIndex) return false;
        return !EventDriven || signaled != WaitHandle.WaitTimeout;
    }

    internal bool WaitForPacket(int timeoutMs, out bool timedOut)
    {
        timedOut = false;
        _token.ThrowIfCancellationRequested();
        int wait = EventDriven ? timeoutMs : timeoutMs < 0 ? _pollMilliseconds : Math.Min(_pollMilliseconds, timeoutMs);
        int signaled = WaitHandle.WaitAny(_waits, wait);
        _token.ThrowIfCancellationRequested();
        if (_resumeIndex >= 0 && signaled == _resumeIndex) return false;
        timedOut = signaled == WaitHandle.WaitTimeout;
        return true;
    }
    internal void Drain(PcmPacket packet) => DrainCore(packet, null);
    internal void DrainShared(Action<CapturedPcm> packet) => DrainCore(null, packet);

    private void DrainCore(PcmPacket? samplesPacket, Action<CapturedPcm>? sharedPacket)
    {
        Com reader = Service!;
        // Bound dispatch work when a slow consumer lets the engine refill continuously.
        for (int drained = 0; drained < 64; drained++)
        {
            if (reader.UInt32(5) == 0) return;
            _token.ThrowIfCancellationRequested();
            nint data = 0;
            uint frames = 0, flags = 0;
            ulong position = 0, qpc = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint,nint*,uint*,uint*,ulong*,ulong*,int>)reader.Slot(3))
                (reader.Handle,&data,&frames,&flags,&position,&qpc);
            Com.Check(hr,"IAudioCaptureClient.GetBuffer");
            if (hr == 0x08890001) return;
            if ((flags & 1) != 0) ++Discontinuities;
            CapturedPcm? packet = null;
            try
            {
                try
                {
                    int frameCount = checked((int)frames);
                    if (frameCount > CapturedPcm.SampleRate) throw new InvalidDataException("Unexpected process capture packet larger than one second.");
                    if (frameCount == 0) return;
                    bool silent = (flags & 2) != 0;
                    if (!silent && data == 0) throw new InvalidDataException("A process capture packet has no PCM buffer.");
                    int sampleCount = checked(frameCount * CapturedPcm.Channels);
                    ReadOnlySpan<float> floatInput = default;
                    ReadOnlySpan<short> pcmInput = default;
                    if (!silent)
                    {
                        if (_floatSamples)
                        {
                            floatInput = new ReadOnlySpan<float>((void*)data, sampleCount);
                            if (!floatInput.ContainsAnyExcept(0f)) silent = true;
                        }
                        else
                        {
                            // Fallback 16-bit loopback injects +/-1 LSB TPDF dither into silent streams.
                            pcmInput = new ReadOnlySpan<short>((void*)data, sampleCount);
                            if (!pcmInput.ContainsAnyExceptInRange((short)-1, (short)1)) silent = true;
                        }
                    }
                    packet = _packets.Rent(frameCount, TrackTiming(flags, position, qpc), silent);
                    var samples = packet.Samples.AsSpan(0, sampleCount);
                    if (silent) samples.Clear();
                    else if (_floatSamples)
                    {
                        ProcessLoopbackSupport.SanitizeFloat(floatInput, samples);
                        if (!samples.ContainsAnyExcept(0f)) packet.MarkSilent();
                    }
                    else
                    {
                        ProcessLoopbackSupport.Pcm16ToFloat(pcmInput, samples);
                    }
                }
                finally { Com.Check(((delegate* unmanaged[Stdcall]<nint,uint,int>)reader.Slot(4))(reader.Handle,frames),"IAudioCaptureClient.ReleaseBuffer"); }
                if (!_verified)
                {
                    _verified = true;
                    ProcessLoopbackSupport.ConfirmPcm(_excludeProcessTree);
                }
                if (sharedPacket != null) sharedPacket(packet);
                else
                {
                    short[] pcm16 = ArrayPool<short>.Shared.Rent(packet.SampleCount);
                    try
                    {
                        var slice = pcm16.AsSpan(0, packet.SampleCount);
                        if (packet.Silent) slice.Clear();
                        else ProcessLoopbackSupport.FloatToPcm16(packet.Span, slice);
                        samplesPacket!(slice);
                    }
                    finally { ArrayPool<short>.Shared.Return(pcm16); }
                }
            }
            finally { packet?.Release(); }
        }
        // A bounded batch can return while WASAPI still has readable frames.
        // Keep capture runnable even if the engine has no new event to deliver.
        if (EventDriven && reader.UInt32(5) != 0) BufferEvent.Set();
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
        }
        _lastArrival = now;
        if (clockMovedBack || discontinuity) _timestampOffset = -1;
        if (valid)
        {
            _clock.Observe(position, qpc, CapturedPcm.SampleRate);
            _lastQpc = qpc;
            long packetTick = (long)(qpc * (Stopwatch.Frequency / (double)TimeSpan.TicksPerSecond));
            long age = now - packetTick;
            if (age >= 0 && age < 5 * Stopwatch.Frequency)
            {
                // Preserve fixed engine/driver delay. Only excess age indicates that
                // the capture thread is draining already queued packets.
                if (_timestampOffset < 0 || age < _timestampOffset) _timestampOffset = age;
                sampleTime -= age - _timestampOffset;
            }
        }
        return new(now, sampleTime, _generation, ++_sequence, _clock.RateAt(nowQpc));
    }
}
