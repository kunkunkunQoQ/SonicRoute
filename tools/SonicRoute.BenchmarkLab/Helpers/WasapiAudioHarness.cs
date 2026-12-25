using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using SonicRoute.BenchmarkLab.Core;

namespace SonicRoute.BenchmarkLab.Helpers;

public sealed class AudioEndpointDescriptor
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Flow { get; set; } = "Render"; // Render | Capture
    public bool IsDefaultMultimedia { get; set; }
    public bool IsDefaultCommunications { get; set; }
    public bool IsVirtualHint { get; set; }
    public int? SampleRate { get; set; }
    public int? Channels { get; set; }
    public int? BitsPerSample { get; set; }
    public string? SampleFormat { get; set; }
    public double? DefaultPeriodMs { get; set; }
    public double? MinimumPeriodMs { get; set; }
}

public sealed record AudioStreamDiagnostics(
    int SampleRate,
    int Channels,
    int BitsPerSample,
    string SampleFormat,
    uint BufferFrames,
    double DefaultPeriodMs,
    double MinimumPeriodMs,
    double StreamLatencyMs,
    bool EventDriven);

public sealed record LoopbackDetectionResult(
    long OnsetQpc,
    double CorrelationScore,
    float PeakAmplitude,
    int Direction);

public interface ILoopbackPulseProbe : IDisposable
{
    int? SampleRate { get; }
    AudioStreamDiagnostics? StreamDiagnostics { get; }
    string? InitError { get; }
    long CapturedPackets { get; }
    int RejectedTimestampPackets { get; }
    int DiscontinuityPackets { get; }
    int SilentPackets { get; }
    Task<bool> WaitReadyAsync(int timeoutMs = 4000, CancellationToken token = default);
    Task<long> ArmAsync(long minQpc, int expectedDirection, CancellationToken token);
    void Disarm();
    Task<LoopbackDetectionResult?> WaitForDetectionAsync(int timeoutMs, CancellationToken token);
}

/// <summary>
/// Pure C# Core Audio (WASAPI) interop with zero external packages.
/// Used for endpoint capability detection, isolated test audio-source emission,
/// volume readback verification, and loopback end-to-end latency recapture.
/// </summary>
public static class WasapiAudioHarness
{
    private const uint CLSCTX_ALL = 23;
    private const int eRender = 0;
    private const int eCapture = 1;
    private const int eMultimedia = 1;
    private const int eCommunications = 2;
    private const uint DEVICE_STATE_ACTIVE = 0x00000001;
    private const uint STGM_READ = 0;
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
    private const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
    private const uint AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY = 0x1;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    private const uint AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR = 0x4;
    private const int AUDCLNT_S_BUFFER_EMPTY = 0x08890001;

    private const ushort WAVE_FORMAT_PCM = 0x0001;
    private const ushort WAVE_FORMAT_IEEE_FLOAT = 0x0003;
    private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid IID_ISimpleAudioVolume = new("87CE5498-68D6-44E5-9215-6DA47EF883D8");

    private static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");

    private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 14
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    // x64 Windows PROPVARIANT is exactly 24 bytes (vt + 3 reserved ushorts + 16-byte value union).
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(2)] public ushort wReserved1;
        [FieldOffset(4)] public ushort wReserved2;
        [FieldOffset(6)] public ushort wReserved3;
        [FieldOffset(8)] public IntPtr pwszVal;
        [FieldOffset(8)] public long hVal;
        [FieldOffset(16)] public IntPtr reservedPadding;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEXTENSIBLE
    {
        public WAVEFORMATEX Format;
        public ushort wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    private enum AudioSampleFormat
    {
        Unknown,
        Float32,
        Pcm16,
        Pcm24,
        Pcm32
    }

    private readonly record struct ParsedWaveFormat(
        AudioSampleFormat SampleFormat,
        int Channels,
        int SampleRate,
        int BlockAlign,
        int BitsPerSample);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        [PreserveSig] int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        [PreserveSig] int GetState(out uint pdwState);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PROPERTYKEY pkey);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, ref Guid audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr ppData);
        [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint dwFlags);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QpcPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float fLevel, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid eventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    private static ParsedWaveFormat ParseWaveFormat(IntPtr formatPtr)
    {
        var wfx = Marshal.PtrToStructure<WAVEFORMATEX>(formatPtr);
        bool isFloat = false;
        bool isPcm = false;

        if (wfx.wFormatTag == WAVE_FORMAT_IEEE_FLOAT)
        {
            isFloat = true;
        }
        else if (wfx.wFormatTag == WAVE_FORMAT_PCM)
        {
            isPcm = true;
        }
        else if (wfx.wFormatTag == WAVE_FORMAT_EXTENSIBLE && wfx.cbSize >= 22)
        {
            var ext = Marshal.PtrToStructure<WAVEFORMATEXTENSIBLE>(formatPtr);
            if (ext.SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT) isFloat = true;
            else if (ext.SubFormat == KSDATAFORMAT_SUBTYPE_PCM) isPcm = true;
        }

        AudioSampleFormat fmt = AudioSampleFormat.Unknown;
        if (isFloat && wfx.wBitsPerSample == 32) fmt = AudioSampleFormat.Float32;
        else if (isPcm && wfx.wBitsPerSample == 16) fmt = AudioSampleFormat.Pcm16;
        else if (isPcm && wfx.wBitsPerSample == 24) fmt = AudioSampleFormat.Pcm24;
        else if (isPcm && wfx.wBitsPerSample == 32) fmt = AudioSampleFormat.Pcm32;

        int channels = Math.Max(1, (int)wfx.nChannels);
        int sampleRate = Math.Max(8000, (int)wfx.nSamplesPerSec);
        int blockAlign = wfx.nBlockAlign > 0 ? wfx.nBlockAlign : channels * Math.Max(1, wfx.wBitsPerSample / 8);
        return new ParsedWaveFormat(fmt, channels, sampleRate, blockAlign, wfx.wBitsPerSample);
    }

    public static List<AudioEndpointDescriptor> EnumerateEndpoints()
    {
        object gate = new();
        var collected = new List<AudioEndpointDescriptor>();
        bool completed = false;

        var thread = new Thread(() =>
        {
            int hr = CoInitializeEx(IntPtr.Zero, 0); // MTA
            try
            {
                var local = new List<AudioEndpointDescriptor>();
                var enumeratorType = Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator);
                if (enumeratorType == null) return;
                var enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumeratorType)!;
                try
                {
                    CollectFlow(enumerator, eRender, "Render", local);
                    CollectFlow(enumerator, eCapture, "Capture", local);
                }
                finally { Marshal.ReleaseComObject(enumerator); }

                lock (gate)
                {
                    collected.AddRange(local);
                    completed = true;
                }
            }
            catch { }
            finally
            {
                if (hr == 0 || hr == 1) CoUninitialize();
            }
        }) { IsBackground = true };

        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        if (!thread.Join(4000))
            return new List<AudioEndpointDescriptor>();

        lock (gate)
        {
            return completed ? new List<AudioEndpointDescriptor>(collected) : new List<AudioEndpointDescriptor>();
        }
    }

    private static void CollectFlow(IMMDeviceEnumerator enumerator, int flow, string flowName, List<AudioEndpointDescriptor> target)
    {
        string? defaultMedia = GetDefaultId(enumerator, flow, eMultimedia);
        string? defaultComm = GetDefaultId(enumerator, flow, eCommunications);

        if (enumerator.EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, out var collection) != 0 || collection == null) return;
        try
        {
            if (collection.GetCount(out uint count) != 0) return;
            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out var device) != 0 || device == null) continue;
                try
                {
                    if (device.GetId(out string id) != 0 || string.IsNullOrEmpty(id)) continue;
                    string name = ReadFriendlyName(device);
                    bool virtualHint = name.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Cable", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Steam", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("MIXLINE", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Pico", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("Sonar", StringComparison.OrdinalIgnoreCase)
                        || name.Contains("DroidCam", StringComparison.OrdinalIgnoreCase);
                    int? rate = null, ch = null, bits = null;
                    string? fmtName = null;
                    double? defPeriodMs = null, minPeriodMs = null;
                    try
                    {
                        Guid iidClient = IID_IAudioClient;
                        if (device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out var cObj) == 0 && cObj is IAudioClient ac)
                        {
                            try
                            {
                                if (ac.GetMixFormat(out IntPtr fp) == 0 && fp != IntPtr.Zero)
                                {
                                    try
                                    {
                                        var pw = ParseWaveFormat(fp);
                                        rate = pw.SampleRate;
                                        ch = pw.Channels;
                                        bits = pw.BitsPerSample;
                                        fmtName = pw.SampleFormat.ToString();
                                    }
                                    finally { Marshal.FreeCoTaskMem(fp); }
                                }
                                if (ac.GetDevicePeriod(out long dp, out long mp) == 0)
                                {
                                    if (dp > 0) defPeriodMs = dp / 10_000.0;
                                    if (mp > 0) minPeriodMs = mp / 10_000.0;
                                }
                            }
                            finally { Marshal.ReleaseComObject(ac); }
                        }
                    }
                    catch { }
                    target.Add(new AudioEndpointDescriptor
                    {
                        Id = id,
                        Name = string.IsNullOrWhiteSpace(name) ? id : name,
                        Flow = flowName,
                        IsDefaultMultimedia = string.Equals(id, defaultMedia, StringComparison.OrdinalIgnoreCase),
                        IsDefaultCommunications = string.Equals(id, defaultComm, StringComparison.OrdinalIgnoreCase),
                        IsVirtualHint = virtualHint,
                        SampleRate = rate,
                        Channels = ch,
                        BitsPerSample = bits,
                        SampleFormat = fmtName,
                        DefaultPeriodMs = defPeriodMs,
                        MinimumPeriodMs = minPeriodMs
                    });
                }
                finally { Marshal.ReleaseComObject(device); }
            }
        }
        finally { Marshal.ReleaseComObject(collection); }
    }

    private static string? GetDefaultId(IMMDeviceEnumerator enumerator, int flow, int role)
    {
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(flow, role, out var dev) == 0 && dev != null)
            {
                try { return dev.GetId(out var id) == 0 ? id : null; }
                finally { Marshal.ReleaseComObject(dev); }
            }
        }
        catch { }
        return null;
    }

    private static string ReadFriendlyName(IMMDevice device)
    {
        try
        {
            if (device.OpenPropertyStore(STGM_READ, out var store) == 0 && store != null)
            {
                try
                {
                    var key = PKEY_Device_FriendlyName;
                    if (store.GetValue(ref key, out var pv) == 0)
                    {
                        try
                        {
                            if (pv.vt == 31 && pv.pwszVal != IntPtr.Zero) // VT_LPWSTR
                                return Marshal.PtrToStringUni(pv.pwszVal) ?? "";
                        }
                        finally { PropVariantClear(ref pv); }
                    }
                }
                finally { Marshal.ReleaseComObject(store); }
            }
        }
        catch { }
        return "";
    }

    /// <summary>
    /// Isolated worker process entry (`__worker audio-source`).
    /// Keeps an active MMCSS event-driven WASAPI render session alive. Prints "READY ..." on stdout once initialized.
    /// Reads commands on stdin:
    /// - "PULSE [seq] [dir]" -> injects a deterministic 12ms quadrature-verifiable linear FM chirp (1800&lt;-&gt;4200 Hz)
    ///   (or legacy 1 kHz tone if --mode tone) and writes "PULSE_TS &lt;seq&gt; &lt;predictedPlayoutQpc&gt; &lt;submitQpc&gt; &lt;dir&gt;"
    /// - "GETVOL [seq]" -> reads ISimpleAudioVolume &amp; writes "VOL [seq] &lt;0..100&gt; &lt;muted&gt;"
    /// - "REOPEN [seq]" -> reopens render stream on current Windows per-app/default endpoint &amp; writes "REOPENED &lt;seq&gt; &lt;endpointId&gt; &lt;qpc&gt;"
    /// - "GAIN &lt;amp&gt;" -> adjusts base carrier amplitude live
    /// - "STOP" or EOF -> exits cleanly.
    /// </summary>
    public static int RunAudioSourceWorker(string[] args)
    {
        long maxDurationMs = 60_000;
        float baseAmplitude = 0.0004f; // ~ -68 dBFS quiet carrier well below chirp band
        string? endpointId = null;
        bool useLegacyTone = false;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--duration" && i + 1 < args.Length && long.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long d))
                maxDurationMs = Math.Clamp(d, 500L, 86_400_000L);
            else if (args[i] == "--amplitude" && i + 1 < args.Length && float.TryParse(args[i + 1], CultureInfo.InvariantCulture, out float amp))
                baseAmplitude = Math.Clamp(amp, 0f, 0.25f);
            else if (args[i] == "--endpoint" && i + 1 < args.Length)
                endpointId = args[i + 1];
            else if (args[i] == "--mode" && i + 1 < args.Length && args[i + 1].Equals("tone", StringComparison.OrdinalIgnoreCase))
                useLegacyTone = true;
        }

        int exitCode = 0;
        var thread = new Thread(() =>
        {
            int hr = CoInitializeEx(IntPtr.Zero, 0); // MTA
            uint mmcssTaskIndex = 0;
            IntPtr mmcssHandle = IntPtr.Zero;
            try { mmcssHandle = NativeMethods.AvSetMmThreadCharacteristicsW("Audio", ref mmcssTaskIndex); } catch { }

            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? client = null;
            IAudioRenderClient? render = null;
            ISimpleAudioVolume? volume = null;
            IntPtr mixFormatPtr = IntPtr.Zero;
            AutoResetEvent? bufferReadyEvent = null;
            Thread? cmdThread = null;
            Thread? writerThread = null;
            LoopbackPulseDetector? localLoopback = null;

            int stopFlag = 0;
            long pulsePendingToken = 0; // 0 = idle, -1 = legacy unsequenced PULSE, >0 = sequenced PULSE <seq>
            int pulsePendingDir = 1;    // +1 up-chirp, -1 down-chirp
            long reopenPendingSeq = 0;
            int baseAmpBits = BitConverter.SingleToInt32Bits(baseAmplitude);
            object volLock = new();
            var outQueue = new ConcurrentQueue<string>();
            using var outSignal = new AutoResetEvent(false);
            bool volumeReleased = false;

            void EnqueueLine(string text)
            {
                outQueue.Enqueue(text);
                try { outSignal.Set(); } catch { }
            }

            writerThread = new Thread(() =>
            {
                while (true)
                {
                    while (outQueue.TryDequeue(out var msg))
                    {
                        try
                        {
                            Console.WriteLine(msg);
                            Console.Out.Flush();
                        }
                        catch { return; }
                    }
                    if (Volatile.Read(ref stopFlag) != 0 && outQueue.IsEmpty) break;
                    outSignal.WaitOne(25);
                }
            }) { IsBackground = true, Name = "BenchmarkLab-AudioSourceStdout" };
            writerThread.Start();

            Guid sessionGuid = Guid.NewGuid();

            bool OpenStream(
                out ParsedWaveFormat parsedOut,
                out uint bufferFramesOut,
                out bool useEventOut,
                out string activeEndpointId,
                out double defaultPeriodMsOut,
                out double minPeriodMsOut,
                out double streamLatencyMsOut)
            {
                parsedOut = default;
                bufferFramesOut = 0;
                useEventOut = true;
                activeEndpointId = "";
                defaultPeriodMsOut = 10.0;
                minPeriodMsOut = 0;
                streamLatencyMsOut = 0;

                // Release any prior stream cleanly before reopening
                lock (volLock)
                {
                    volumeReleased = true;
                    if (volume != null) { try { Marshal.ReleaseComObject(volume); } catch { } volume = null; }
                }
                if (client != null) { try { client.Stop(); } catch { } }
                if (render != null) { try { Marshal.ReleaseComObject(render); } catch { } render = null; }
                if (client != null) { try { Marshal.ReleaseComObject(client); } catch { } client = null; }
                bufferReadyEvent?.Dispose();
                bufferReadyEvent = null;
                if (device != null) { try { Marshal.ReleaseComObject(device); } catch { } device = null; }
                if (mixFormatPtr != IntPtr.Zero) { Marshal.FreeCoTaskMem(mixFormatPtr); mixFormatPtr = IntPtr.Zero; }

                int devHr = string.IsNullOrWhiteSpace(endpointId)
                    ? enumerator!.GetDefaultAudioEndpoint(eRender, eMultimedia, out device)
                    : enumerator!.GetDevice(endpointId, out device);
                if (devHr != 0 || device == null) return false;
                if (device.GetId(out string devId) == 0 && !string.IsNullOrWhiteSpace(devId))
                    activeEndpointId = devId;

                Guid iidClient = IID_IAudioClient;
                Marshal.ThrowExceptionForHR(device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out var clientObj));
                client = (IAudioClient)clientObj;

                long defaultPeriodHns = 100_000;
                long minPeriodHns = 0;
                if (client.GetDevicePeriod(out long devDefaultHns, out long devMinHns) == 0)
                {
                    if (devDefaultHns > 0) defaultPeriodHns = devDefaultHns;
                    if (devMinHns > 0) minPeriodHns = devMinHns;
                }
                defaultPeriodMsOut = defaultPeriodHns / 10_000.0;
                minPeriodMsOut = minPeriodHns / 10_000.0;
                long targetBufferHns = Math.Clamp(defaultPeriodHns, 100_000, 200_000);

                uint extraFlags = 0;
                if (client.GetMixFormat(out mixFormatPtr) == 0 && mixFormatPtr != IntPtr.Zero)
                {
                    parsedOut = ParseWaveFormat(mixFormatPtr);
                    if (parsedOut.SampleFormat == AudioSampleFormat.Unknown)
                    {
                        Marshal.FreeCoTaskMem(mixFormatPtr);
                        mixFormatPtr = IntPtr.Zero;
                    }
                }

                if (mixFormatPtr == IntPtr.Zero)
                {
                    var wfx = new WAVEFORMATEX
                    {
                        wFormatTag = WAVE_FORMAT_PCM,
                        nChannels = 2,
                        nSamplesPerSec = 48000,
                        wBitsPerSample = 16,
                        nBlockAlign = 4,
                        nAvgBytesPerSec = 48000 * 4,
                        cbSize = 0
                    };
                    mixFormatPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WAVEFORMATEX>());
                    Marshal.StructureToPtr(wfx, mixFormatPtr, false);
                    parsedOut = new ParsedWaveFormat(AudioSampleFormat.Pcm16, 2, 48000, 4, 16);
                    extraFlags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                }

                extraFlags |= 0x00080000; // AUDCLNT_STREAMFLAGS_NOPERSIST
                useEventOut = true;
                Guid localSession = sessionGuid;
                int initHr = client.Initialize(
                    AUDCLNT_SHAREMODE_SHARED,
                    AUDCLNT_STREAMFLAGS_EVENTCALLBACK | extraFlags,
                    targetBufferHns,
                    0,
                    mixFormatPtr,
                    ref localSession);

                if (initHr < 0)
                {
                    useEventOut = false;
                    Marshal.ReleaseComObject(client);
                    client = null;
                    Marshal.ThrowExceptionForHR(device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out var retryClientObj));
                    client = (IAudioClient)retryClientObj;
                    localSession = sessionGuid; // Preserve unique session GUID on non-event fallback!
                    Marshal.ThrowExceptionForHR(client.Initialize(
                        AUDCLNT_SHAREMODE_SHARED,
                        extraFlags,
                        Math.Max(targetBufferHns, 200_000),
                        0,
                        mixFormatPtr,
                        ref localSession));
                }

                if (useEventOut)
                {
                    bufferReadyEvent = new AutoResetEvent(false);
                    Marshal.ThrowExceptionForHR(client.SetEventHandle(bufferReadyEvent.SafeWaitHandle.DangerousGetHandle()));
                }

                Marshal.ThrowExceptionForHR(client.GetBufferSize(out bufferFramesOut));
                if (client.GetStreamLatency(out long latHns) == 0 && latHns >= 0)
                    streamLatencyMsOut = latHns / 10_000.0;

                Guid iidRender = IID_IAudioRenderClient;
                Marshal.ThrowExceptionForHR(client.GetService(ref iidRender, out var renderObj));
                render = (IAudioRenderClient)renderObj;

                Guid iidVol = IID_ISimpleAudioVolume;
                Marshal.ThrowExceptionForHR(client.GetService(ref iidVol, out var volObj));
                lock (volLock)
                {
                    volume = (ISimpleAudioVolume)volObj;
                    volumeReleased = false;
                }

                Marshal.ThrowExceptionForHR(render.GetBuffer(bufferFramesOut, out _));
                Marshal.ThrowExceptionForHR(render.ReleaseBuffer(bufferFramesOut, AUDCLNT_BUFFERFLAGS_SILENT));
                Marshal.ThrowExceptionForHR(client.Start());
                return true;
            }

            try
            {
                enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator)!)!;
                if (!OpenStream(out var parsed, out uint bufferFrames, out bool useEventCallback, out string currentEpId,
                    out double defaultPeriodMs, out double minPeriodMs, out double streamLatencyMs))
                {
                    EnqueueLine("ERR:NO_ENDPOINT");
                    exitCode = 4;
                    return;
                }

                // Command listener thread on stdin (explicit MTA + volLock COM protection)
                cmdThread = new Thread(() =>
                {
                    int cmdHr = CoInitializeEx(IntPtr.Zero, 0);
                    try
                    {
                        while (Volatile.Read(ref stopFlag) == 0)
                        {
                            string? line = Console.ReadLine();
                            if (line == null || line.Equals("STOP", StringComparison.OrdinalIgnoreCase))
                            {
                                Volatile.Write(ref stopFlag, 1);
                                try { bufferReadyEvent?.Set(); } catch { }
                                break;
                            }
                            if (line.Equals("PULSE", StringComparison.OrdinalIgnoreCase))
                            {
                                Volatile.Write(ref pulsePendingDir, 1);
                                Interlocked.Exchange(ref pulsePendingToken, -1);
                            }
                            else if (line.StartsWith("PULSE ", StringComparison.OrdinalIgnoreCase))
                            {
                                var parts = line.Substring(6).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                                if (parts.Length >= 1 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long pSeq) && pSeq > 0)
                                {
                                    int dir = parts.Length >= 2 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int dVal) && dVal != 0
                                        ? (dVal > 0 ? 1 : -1)
                                        : (pSeq % 2 == 0 ? -1 : 1);
                                    Volatile.Write(ref pulsePendingDir, dir);
                                    Interlocked.Exchange(ref pulsePendingToken, pSeq);
                                }
                            }
                            else if (line.StartsWith("REOPEN ", StringComparison.OrdinalIgnoreCase)
                                && long.TryParse(line.AsSpan(7).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long rSeq) && rSeq > 0)
                            {
                                Interlocked.Exchange(ref reopenPendingSeq, rSeq);
                                try { bufferReadyEvent?.Set(); } catch { }
                            }
                            else if (line.StartsWith("GAIN ", StringComparison.OrdinalIgnoreCase)
                                && float.TryParse(line.AsSpan(5).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float gAmp))
                            {
                                Volatile.Write(ref baseAmpBits, BitConverter.SingleToInt32Bits(Math.Clamp(gAmp, 0f, 0.25f)));
                            }
                            else if (line.Equals("GETVOL", StringComparison.OrdinalIgnoreCase)
                                || line.StartsWith("GETVOL ", StringComparison.OrdinalIgnoreCase))
                            {
                                long vSeq = 0;
                                if (line.Length > 7)
                                    long.TryParse(line.AsSpan(7).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out vSeq);

                                bool okVol = false;
                                int volPct = 0;
                                bool volMuted = false;
                                lock (volLock)
                                {
                                    if (!volumeReleased && volume != null
                                        && volume.GetMasterVolume(out float lvl) == 0
                                        && volume.GetMute(out bool muted) == 0)
                                    {
                                        okVol = true;
                                        volPct = (int)Math.Round(lvl * 100);
                                        volMuted = muted;
                                    }
                                }

                                if (okVol)
                                    EnqueueLine(vSeq > 0 ? $"VOL {vSeq} {volPct} {(volMuted ? 1 : 0)}" : $"VOL {volPct} {(volMuted ? 1 : 0)}");
                                else
                                    EnqueueLine(vSeq > 0 ? $"VOL_ERR {vSeq}" : "VOL_ERR");
                            }
                            else if (line.StartsWith("LB_INIT ", StringComparison.OrdinalIgnoreCase))
                            {
                                var parts = line.Substring(8).Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
                                if (parts.Length == 2 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long lSeq))
                                {
                                    localLoopback?.Dispose();
                                    localLoopback = new LoopbackPulseDetector(parts[1].Trim(), 0.0025f);
                                    bool readyOk = localLoopback.WaitReadyAsync(4000, CancellationToken.None).GetAwaiter().GetResult();
                                    if (readyOk && localLoopback.StreamDiagnostics is { } diag)
                                    {
                                        EnqueueLine(string.Create(CultureInfo.InvariantCulture,
                                            $"LB_READY {lSeq} {diag.SampleRate} {diag.Channels} {diag.BitsPerSample} {diag.SampleFormat} {diag.BufferFrames} {diag.DefaultPeriodMs:F4} {diag.MinimumPeriodMs:F4} {diag.StreamLatencyMs:F4} {(diag.EventDriven ? 1 : 0)}"));
                                    }
                                    else
                                    {
                                        EnqueueLine($"LB_ERR {lSeq} {(localLoopback.InitError ?? "init failed").Replace('\r', ' ').Replace('\n', ' ')}");
                                    }
                                }
                            }
                            else if (line.StartsWith("LB_ARM ", StringComparison.OrdinalIgnoreCase))
                            {
                                var parts = line.Substring(7).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                                if (parts.Length >= 3 && localLoopback != null
                                    && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long lSeq)
                                    && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long minQpc)
                                    && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int expDir))
                                {
                                    long beforePkts = localLoopback.CapturedPackets;
                                    localLoopback.Arm(minQpc, expDir);
                                    EnqueueLine($"LB_ARMED {lSeq} {beforePkts}");
                                }
                            }
                            else if (line.StartsWith("LB_WAIT ", StringComparison.OrdinalIgnoreCase))
                            {
                                var parts = line.Substring(8).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                                if (parts.Length >= 2 && localLoopback != null
                                    && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long lSeq)
                                    && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int waitMs))
                                {
                                    var det = localLoopback.WaitForDetectionAsync(waitMs, CancellationToken.None).GetAwaiter().GetResult();
                                    localLoopback.Disarm();
                                    string detStr = det != null
                                        ? string.Create(CultureInfo.InvariantCulture, $"{det.OnsetQpc} {det.CorrelationScore:R} {det.PeakAmplitude:R} {det.Direction}")
                                        : "NONE 0 0 0";
                                    EnqueueLine(string.Create(CultureInfo.InvariantCulture,
                                        $"LB_DET {lSeq} {detStr} {localLoopback.CapturedPackets} {localLoopback.RejectedTimestampPackets} {localLoopback.DiscontinuityPackets} {localLoopback.SilentPackets}"));
                                }
                            }
                        }
                    }
                    catch
                    {
                        Volatile.Write(ref stopFlag, 1);
                        try { bufferReadyEvent?.Set(); } catch { }
                    }
                    finally
                    {
                        if (cmdHr == 0 || cmdHr == 1) CoUninitialize();
                    }
                }) { IsBackground = true, Name = "BenchmarkLab-AudioSourceCmd" };
                cmdThread.SetApartmentState(ApartmentState.MTA);
                cmdThread.Start();

                EnqueueLine(string.Create(CultureInfo.InvariantCulture,
                    $"READY rate={parsed.SampleRate} ch={parsed.Channels} bits={parsed.BitsPerSample} fmt={parsed.SampleFormat} buf={bufferFrames} periodMs={defaultPeriodMs:F3} minPeriodMs={minPeriodMs:F3} streamLatMs={streamLatencyMs:F3} event={(useEventCallback ? 1 : 0)} ep={currentEpId}"));

                var sw = Stopwatch.StartNew();
                double carrierPhase = 0;
                double carrierInc = 2.0 * Math.PI * 220.0 / parsed.SampleRate;
                double legacyPulseInc = 2.0 * Math.PI * 1000.0 / parsed.SampleRate;
                int legacyPulseFrames = Math.Max(1, parsed.SampleRate / 100);
                float[] upChirp = BuildChirpWaveform(parsed.SampleRate, +1, 0.15f);
                float[] downChirp = BuildChirpWaveform(parsed.SampleRate, -1, 0.15f);
                float[]? activeChirp = null;
                int activeChirpOffset = 0;
                int pulseRemainingFrames = 0;
                double qpcTicksPerFrame = (double)Stopwatch.Frequency / parsed.SampleRate;

                while (Volatile.Read(ref stopFlag) == 0 && sw.ElapsedMilliseconds < maxDurationMs)
                {
                    if (useEventCallback && bufferReadyEvent != null)
                        bufferReadyEvent.WaitOne(25);
                    else
                        Thread.Sleep(3);

                    if (Volatile.Read(ref stopFlag) != 0) break;

                    long rSeq = Interlocked.Exchange(ref reopenPendingSeq, 0);
                    if (rSeq > 0)
                    {
                        if (OpenStream(out parsed, out bufferFrames, out useEventCallback, out currentEpId,
                            out defaultPeriodMs, out minPeriodMs, out streamLatencyMs))
                        {
                            carrierPhase = 0;
                            carrierInc = 2.0 * Math.PI * 220.0 / parsed.SampleRate;
                            legacyPulseInc = 2.0 * Math.PI * 1000.0 / parsed.SampleRate;
                            legacyPulseFrames = Math.Max(1, parsed.SampleRate / 100);
                            upChirp = BuildChirpWaveform(parsed.SampleRate, +1, 0.15f);
                            downChirp = BuildChirpWaveform(parsed.SampleRate, -1, 0.15f);
                            activeChirp = null;
                            activeChirpOffset = 0;
                            pulseRemainingFrames = 0;
                            qpcTicksPerFrame = (double)Stopwatch.Frequency / parsed.SampleRate;
                            EnqueueLine($"REOPENED {rSeq} {Stopwatch.GetTimestamp()} {currentEpId}");
                        }
                        else
                        {
                            EnqueueLine($"REOPEN_ERR {rSeq}");
                            break;
                        }
                    }

                    // Claim pulse token BEFORE reading paddingQpc so playoutQpc can never precede armQpc!
                    long activePulseToken = Interlocked.Exchange(ref pulsePendingToken, 0);
                    int activeDir = activePulseToken != 0 ? Volatile.Read(ref pulsePendingDir) : 1;

                    long paddingQpc = Stopwatch.GetTimestamp();
                    if (client!.GetCurrentPadding(out uint padding) != 0) break;
                    uint available = bufferFrames > padding ? bufferFrames - padding : 0;
                    if (available == 0)
                    {
                        // Put back unclaimed pulse token for the next buffer turn.
                        if (activePulseToken != 0)
                            Interlocked.CompareExchange(ref pulsePendingToken, activePulseToken, 0);
                        continue;
                    }

                    if (render!.GetBuffer(available, out IntPtr dataPtr) == 0)
                    {
                        bool startedPulse = activePulseToken != 0;
                        long playoutQpc = 0;
                        if (startedPulse)
                        {
                            if (useLegacyTone)
                            {
                                pulseRemainingFrames = legacyPulseFrames;
                                carrierPhase = 0;
                            }
                            else
                            {
                                activeChirp = activeDir >= 0 ? upChirp : downChirp;
                                activeChirpOffset = 0;
                            }
                            playoutQpc = paddingQpc + (long)Math.Round(padding * qpcTicksPerFrame);
                        }

                        float curBaseAmp = BitConverter.Int32BitsToSingle(Volatile.Read(ref baseAmpBits));
                        WriteAudioFrames(
                            dataPtr,
                            available,
                            parsed,
                            curBaseAmp,
                            carrierInc,
                            legacyPulseInc,
                            ref carrierPhase,
                            ref pulseRemainingFrames,
                            ref activeChirp,
                            ref activeChirpOffset);

                        int releaseHr = render.ReleaseBuffer(available, 0);
                        long submitQpc = Stopwatch.GetTimestamp();
                        if (releaseHr != 0) break;

                        if (startedPulse)
                        {
                            EnqueueLine(activePulseToken > 0
                                ? $"PULSE_TS {activePulseToken} {playoutQpc} {submitQpc} {activeDir}"
                                : $"PULSE_TS {playoutQpc}");
                        }
                    }
                    else if (activePulseToken != 0)
                    {
                        Interlocked.CompareExchange(ref pulsePendingToken, activePulseToken, 0);
                    }
                }

                Volatile.Write(ref stopFlag, 1);
                try { client?.Stop(); } catch { }
            }
            catch (Exception ex)
            {
                EnqueueLine("ERR:" + ex.Message.Replace('\r', ' ').Replace('\n', ' '));
                exitCode = 3;
            }
            finally
            {
                Volatile.Write(ref stopFlag, 1);
                try { outSignal.Set(); } catch { }
                if (cmdThread != null) { try { cmdThread.Join(300); } catch { } }
                if (writerThread != null) { try { writerThread.Join(500); } catch { } }

                if (mixFormatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(mixFormatPtr);
                lock (volLock)
                {
                    volumeReleased = true;
                    if (volume != null)
                    {
                        try { Marshal.ReleaseComObject(volume); } catch { }
                        volume = null;
                    }
                }
                if (render != null) { try { Marshal.ReleaseComObject(render); } catch { } }
                if (client != null) { try { Marshal.ReleaseComObject(client); } catch { } }
                bufferReadyEvent?.Dispose();
                try { localLoopback?.Dispose(); } catch { }
                if (device != null) { try { Marshal.ReleaseComObject(device); } catch { } }
                if (enumerator != null) { try { Marshal.ReleaseComObject(enumerator); } catch { } }
                if (mmcssHandle != IntPtr.Zero) { try { NativeMethods.AvRevertMmThreadCharacteristics(mmcssHandle); } catch { } }
                if (hr == 0 || hr == 1) CoUninitialize();
            }
        }) { IsBackground = false, Name = "BenchmarkLab-AudioSourceRender" };

        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();
        return exitCode;
    }

    internal const int ChirpDurationMs = 12;
    internal const double ChirpLowHz = 1800.0;
    internal const double ChirpHighHz = 4200.0;

    internal static float[] BuildChirpWaveform(int sampleRate, int direction, float amplitude)
    {
        int n = Math.Max(16, (int)Math.Round(sampleRate * (ChirpDurationMs / 1000.0)));
        int taper = Math.Max(2, (int)Math.Round(sampleRate * 0.001)); // 1 ms raised-cosine edge taper
        double durationSec = n / (double)sampleRate;
        double f0 = direction >= 0 ? ChirpLowHz : ChirpHighHz;
        double f1 = direction >= 0 ? ChirpHighHz : ChirpLowHz;
        double sweepRate = (f1 - f0) / durationSec;
        var buf = new float[n];
        for (int k = 0; k < n; k++)
        {
            double t = k / (double)sampleRate;
            double phase = 2.0 * Math.PI * (f0 * t + 0.5 * sweepRate * t * t);
            double env = 1.0;
            if (k < taper)
                env = 0.5 * (1.0 - Math.Cos(Math.PI * (k + 0.5) / taper));
            else if (k >= n - taper)
                env = 0.5 * (1.0 - Math.Cos(Math.PI * (n - 1 - k + 0.5) / taper));
            buf[k] = (float)(Math.Cos(phase) * env * amplitude);
        }
        return buf;
    }

    private static unsafe void WriteAudioFrames(
        IntPtr dataPtr,
        uint frames,
        ParsedWaveFormat fmt,
        float baseAmplitude,
        double baseInc,
        double pulseInc,
        ref double phase,
        ref int pulseRemainingFrames,
        ref float[]? activeChirp,
        ref int activeChirpOffset)
    {
        int channels = fmt.Channels;
        const double TwoPi = 2.0 * Math.PI;

        for (uint f = 0; f < frames; f++)
        {
            double sampleNorm;
            if (activeChirp != null)
            {
                sampleNorm = activeChirp[activeChirpOffset++];
                if (activeChirpOffset >= activeChirp.Length)
                {
                    activeChirp = null;
                    activeChirpOffset = 0;
                }
                phase += baseInc;
                if (phase >= TwoPi) phase -= TwoPi;
            }
            else if (pulseRemainingFrames > 0)
            {
                pulseRemainingFrames--;
                phase += pulseInc;
                if (phase >= TwoPi) phase -= TwoPi;
                sampleNorm = Math.Clamp(Math.Sin(phase) * 0.08, -1.0, 1.0);
            }
            else
            {
                phase += baseInc;
                if (phase >= TwoPi) phase -= TwoPi;
                sampleNorm = Math.Clamp(Math.Sin(phase) * baseAmplitude, -1.0, 1.0);
            }

            int baseIdx = (int)f * channels;

            switch (fmt.SampleFormat)
            {
                case AudioSampleFormat.Float32:
                {
                    float* dst = (float*)dataPtr.ToPointer();
                    float val = (float)sampleNorm;
                    for (int ch = 0; ch < channels; ch++) dst[baseIdx + ch] = val;
                    break;
                }
                case AudioSampleFormat.Pcm16:
                {
                    short* dst = (short*)dataPtr.ToPointer();
                    short val = (short)Math.Clamp(Math.Round(sampleNorm * 32767.0), -32767, 32767);
                    for (int ch = 0; ch < channels; ch++) dst[baseIdx + ch] = val;
                    break;
                }
                case AudioSampleFormat.Pcm24:
                {
                    byte* dst = (byte*)dataPtr.ToPointer();
                    int val = (int)Math.Clamp(Math.Round(sampleNorm * 8388607.0), -8388607, 8388607);
                    byte b0 = (byte)(val & 0xFF);
                    byte b1 = (byte)((val >> 8) & 0xFF);
                    byte b2 = (byte)((val >> 16) & 0xFF);
                    for (int ch = 0; ch < channels; ch++)
                    {
                        int off = (baseIdx + ch) * 3;
                        dst[off] = b0;
                        dst[off + 1] = b1;
                        dst[off + 2] = b2;
                    }
                    break;
                }
                case AudioSampleFormat.Pcm32:
                {
                    int* dst = (int*)dataPtr.ToPointer();
                    int val = (int)Math.Clamp(Math.Round(sampleNorm * 2147483647.0), -2147483647, 2147483647);
                    for (int ch = 0; ch < channels; ch++) dst[baseIdx + ch] = val;
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Opens an MMCSS WASAPI loopback capture stream on a render endpoint and detects directional
    /// 12 ms linear FM chirps (1800&lt;-&gt;4200 Hz) via quadrature normalized cross-correlation with
    /// exact Int128 QPC conversion, separate discontinuity/silence/timestamp-error accounting,
    /// and optional RMS level transition detection for audio-plane volume/mute/routing checks.
    /// </summary>
    public sealed class LoopbackPulseDetector : ILoopbackPulseProbe
    {
        private readonly string _endpointId;
        private readonly float _threshold;
        private readonly CancellationTokenSource _cts = new();
        private sealed record Observation(long Since, int ExpectedDirection, TaskCompletionSource<LoopbackDetectionResult?> Result);
        private sealed record RmsCondition(long Since, Func<float, bool> Predicate, TaskCompletionSource<long?> Result);
        private Observation? _observation;
        private RmsCondition? _rmsCondition;
        public int? SampleRate { get; private set; }
        public AudioStreamDiagnostics? StreamDiagnostics { get; private set; }
        private readonly Thread _thread;
        private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private float _peakObserved;
        private float _lastPacketRms;
        private int _rejectedTimestampPackets;
        private int _discontinuityPackets;
        private int _silentPackets;
        private long _capturedPackets;
        private long _capturedFrames;
        private int _disposed;

        public string EndpointId => _endpointId;
        public string? InitError { get; private set; }
        public float PeakObserved => Volatile.Read(ref _peakObserved);
        public float LastPacketRms => Volatile.Read(ref _lastPacketRms);
        public int RejectedTimestampPackets => Volatile.Read(ref _rejectedTimestampPackets);
        public int DiscontinuityPackets => Volatile.Read(ref _discontinuityPackets);
        public int SilentPackets => Volatile.Read(ref _silentPackets);
        public long CapturedPackets => Volatile.Read(ref _capturedPackets);
        public long CapturedFrames => Volatile.Read(ref _capturedFrames);

        public LoopbackPulseDetector(string endpointId, float threshold = 0.0025f)
        {
            _endpointId = endpointId;
            _threshold = threshold;
            CancellationToken loopToken = _cts.Token;
            _thread = new Thread(() => CaptureLoop(loopToken)) { IsBackground = true, Name = "BenchmarkLab-LoopbackProbe" };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        public async Task<bool> WaitReadyAsync(int timeoutMs = 4000, CancellationToken token = default)
        {
            try
            {
                return await _ready.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                InitError ??= $"Loopback capture initialization timed out after {timeoutMs}ms.";
                return false;
            }
        }

        /// <param name="expectedDirection">+1 for up-chirp, -1 for down-chirp, 0 for either direction (used in negative controls).</param>
        public void Arm(long minQpc, int expectedDirection = 0)
        {
            Volatile.Write(ref _peakObserved, 0f);
            var observation = new Observation(minQpc, expectedDirection, new(TaskCreationOptions.RunContinuationsAsynchronously));
            Interlocked.Exchange(ref _observation, observation)?.Result.TrySetResult(null);
        }

        public Task<long> ArmAsync(long minQpc, int expectedDirection, CancellationToken token)
        {
            long before = CapturedPackets;
            Arm(minQpc, expectedDirection);
            return Task.FromResult(before);
        }

        public void Disarm() => Interlocked.Exchange(ref _observation, null)?.Result.TrySetResult(null);

        public async Task<long?> WaitForPulseAsync(int timeoutMs, CancellationToken token)
        {
            var res = await WaitForDetectionAsync(timeoutMs, token).ConfigureAwait(false);
            return res?.OnsetQpc;
        }

        public async Task<LoopbackDetectionResult?> WaitForDetectionAsync(int timeoutMs, CancellationToken token)
        {
            var active = Volatile.Read(ref _observation);
            if (active == null) return null;
            try { return await active.Result.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), token).ConfigureAwait(false); }
            catch (TimeoutException) { return null; }
        }

        public void ArmRmsCondition(long minQpc, Func<float, bool> predicate)
        {
            var cond = new RmsCondition(minQpc, predicate, new(TaskCreationOptions.RunContinuationsAsynchronously));
            Interlocked.Exchange(ref _rmsCondition, cond)?.Result.TrySetResult(null);
        }

        public void DisarmRmsCondition() => Interlocked.Exchange(ref _rmsCondition, null)?.Result.TrySetResult(null);

        public async Task<long?> WaitForRmsConditionAsync(int timeoutMs, CancellationToken token)
        {
            var active = Volatile.Read(ref _rmsCondition);
            if (active == null) return null;
            try { return await active.Result.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), token).ConfigureAwait(false); }
            catch (TimeoutException) { return null; }
        }

        private void CaptureLoop(CancellationToken token)
        {
            int hr = CoInitializeEx(IntPtr.Zero, 0); // MTA
            uint mmcssTaskIndex = 0;
            IntPtr mmcssHandle = IntPtr.Zero;
            try { mmcssHandle = NativeMethods.AvSetMmThreadCharacteristicsW("Audio", ref mmcssTaskIndex); } catch { }

            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? client = null;
            IAudioCaptureClient? capture = null;
            using var ready = new AutoResetEvent(false);
            IntPtr formatPtr = IntPtr.Zero;

            try
            {
                enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator)!)!;
                Marshal.ThrowExceptionForHR(enumerator.GetDevice(_endpointId, out device));
                Guid iidClient = IID_IAudioClient;
                Marshal.ThrowExceptionForHR(device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out var obj));
                client = (IAudioClient)obj;
                Marshal.ThrowExceptionForHR(client.GetMixFormat(out formatPtr));
                var parsed = ParseWaveFormat(formatPtr);
                if (parsed.SampleFormat == AudioSampleFormat.Unknown)
                    throw new NotSupportedException($"Unsupported WASAPI loopback mix format ({parsed.BitsPerSample}-bit).");

                double defPeriodMs = 10.0, minPeriodMs = 0, streamLatMs = 0;
                if (client.GetDevicePeriod(out long dp, out long mp) == 0)
                {
                    if (dp > 0) defPeriodMs = dp / 10_000.0;
                    if (mp > 0) minPeriodMs = mp / 10_000.0;
                }

                Guid session = Guid.Empty;
                SampleRate = parsed.SampleRate;
                bool useEventCallback = true;
                int initHr = client.Initialize(AUDCLNT_SHAREMODE_SHARED,
                    AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK, 1_000_000, 0, formatPtr, ref session);
                if (initHr < 0)
                {
                    useEventCallback = false;
                    Marshal.ReleaseComObject(client);
                    client = null;
                    Marshal.ThrowExceptionForHR(device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out var retryObj));
                    client = (IAudioClient)retryObj;
                    Marshal.ThrowExceptionForHR(client.Initialize(AUDCLNT_SHAREMODE_SHARED,
                        AUDCLNT_STREAMFLAGS_LOOPBACK, 1_000_000, 0, formatPtr, ref session));
                }
                else
                {
                    Marshal.ThrowExceptionForHR(client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()));
                }
                using var wake = token.Register(() => ready.Set());

                Marshal.ThrowExceptionForHR(client.GetBufferSize(out uint bufFrames));
                if (client.GetStreamLatency(out long latHns) == 0 && latHns >= 0) streamLatMs = latHns / 10_000.0;
                StreamDiagnostics = new AudioStreamDiagnostics(
                    parsed.SampleRate, parsed.Channels, parsed.BitsPerSample, parsed.SampleFormat.ToString(),
                    bufFrames, defPeriodMs, minPeriodMs, streamLatMs, useEventCallback);

                Guid iidCap = IID_IAudioCaptureClient;
                Marshal.ThrowExceptionForHR(client.GetService(ref iidCap, out var capObj));
                capture = (IAudioCaptureClient)capObj;
                Marshal.ThrowExceptionForHR(client.Start());
                _ready.TrySetResult(true);

                var chirpDetector = new ChirpCorrelationDetector(parsed.SampleRate, Stopwatch.Frequency, _threshold);
                float[] frameMonoScratch = new float[Math.Max(4096, parsed.SampleRate / 10)];
                Observation? armedObs = null;

                while (!token.IsCancellationRequested)
                {
                    if (useEventCallback)
                        ready.WaitOne(25);
                    else
                        Thread.Sleep(3);
                    if (token.IsCancellationRequested) break;

                    Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out uint packetFrames));
                    while (packetFrames > 0 && !token.IsCancellationRequested)
                    {
                        int bufHr = capture.GetBuffer(out IntPtr data, out uint numFrames, out uint flags, out ulong devicePosition, out ulong qpcPosition100ns);
                        if (bufHr == AUDCLNT_S_BUFFER_EMPTY) break;
                        Marshal.ThrowExceptionForHR(bufHr);

                        try
                        {
                            long nowQpc = Stopwatch.GetTimestamp();
                            Interlocked.Increment(ref _capturedPackets);
                            Interlocked.Add(ref _capturedFrames, numFrames);

                            bool isSilent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || data == IntPtr.Zero;
                            bool isDiscontinuity = (flags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY) != 0;
                            if (isSilent) Interlocked.Increment(ref _silentPackets);
                            if (isDiscontinuity) Interlocked.Increment(ref _discontinuityPackets);

                            if (numFrames > 0)
                            {
                                if (frameMonoScratch.Length < (int)numFrames)
                                    frameMonoScratch = new float[numFrames];

                                float packetPeak = 0f;
                                double sumSq = 0;
                                if (isSilent)
                                {
                                    Array.Clear(frameMonoScratch, 0, (int)numFrames);
                                }
                                else
                                {
                                    ExtractFrontChannel(data, (int)numFrames, parsed, frameMonoScratch, out packetPeak, out sumSq);
                                }
                                float packetRms = numFrames > 0 ? (float)Math.Sqrt(sumSq / numFrames) : 0f;
                                Volatile.Write(ref _lastPacketRms, packetRms);

                                // Timestamp validation: separate TIMESTAMP_ERROR from DATA_DISCONTINUITY!
                                bool tsOk = TryGetPacketStartQpc(flags, qpcPosition100ns, nowQpc, Stopwatch.Frequency, out long packetStartQpc);
                                if (!tsOk)
                                {
                                    Interlocked.Increment(ref _rejectedTimestampPackets);
                                    chirpDetector.BreakContinuity();
                                }
                                else
                                {
                                    // Check optional RMS level condition (for audio-plane volume/mute/route verification)
                                    var rmsCond = Volatile.Read(ref _rmsCondition);
                                    if (rmsCond != null && !rmsCond.Result.Task.IsCompleted && packetStartQpc >= rmsCond.Since && rmsCond.Predicate(packetRms))
                                        rmsCond.Result.TrySetResult(packetStartQpc);

                                    var observation = Volatile.Read(ref _observation);
                                    if (!ReferenceEquals(armedObs, observation))
                                    {
                                        // New arm starts fresh peak search without breaking the continuous audio history
                                        // (so pre-onset quiet verification still sees actual preceding samples!).
                                        chirpDetector.ResetPendingMatch();
                                        armedObs = observation;
                                    }

                                    if (isDiscontinuity)
                                        chirpDetector.BreakContinuity();

                                    var detected = chirpDetector.PushPacket(
                                        frameMonoScratch.AsSpan(0, (int)numFrames),
                                        devicePosition,
                                        packetStartQpc,
                                        observation?.Since ?? long.MaxValue,
                                        observation?.ExpectedDirection ?? 0,
                                        searchActive: observation != null && !observation.Result.Task.IsCompleted);

                                    if (observation != null && !observation.Result.Task.IsCompleted)
                                    {
                                        if (packetPeak > Volatile.Read(ref _peakObserved))
                                            Volatile.Write(ref _peakObserved, packetPeak);
                                        if (detected != null && detected.OnsetQpc >= observation.Since)
                                            observation.Result.TrySetResult(detected);
                                    }
                                }
                            }
                        }
                        finally { Marshal.ThrowExceptionForHR(capture.ReleaseBuffer(numFrames)); }

                        Marshal.ThrowExceptionForHR(capture.GetNextPacketSize(out packetFrames));
                    }
                }

                try { client.Stop(); } catch { }
            }
            catch (Exception ex)
            {
                InitError = ex.Message;
                _ready.TrySetResult(false);
                // Immediately unblock any waiting observation instead of making remaining pulses sit through 400-500ms timeouts.
                Interlocked.Exchange(ref _observation, null)?.Result.TrySetResult(null);
                Interlocked.Exchange(ref _rmsCondition, null)?.Result.TrySetResult(null);
            }
            finally
            {
                if (formatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(formatPtr);
                if (capture != null) { try { Marshal.ReleaseComObject(capture); } catch { } }
                if (client != null) { try { Marshal.ReleaseComObject(client); } catch { } }
                if (device != null) { try { Marshal.ReleaseComObject(device); } catch { } }
                if (enumerator != null) { try { Marshal.ReleaseComObject(enumerator); } catch { } }
                if (mmcssHandle != IntPtr.Zero) { try { NativeMethods.AvRevertMmThreadCharacteristics(mmcssHandle); } catch { } }
                if (hr == 0 || hr == 1) CoUninitialize();
            }
        }

        // GetBuffer reports the first frame's QPC in 100 ns units, not Stopwatch ticks.
        // Uses exact Int128 arithmetic, allows valid future-scheduled render-loopback timestamps (up to +200 ms),
        // and rejects ONLY TIMESTAMP_ERROR (0x4) or implausible timestamps (DATA_DISCONTINUITY 0x1 is tracked separately).
        internal static bool TryGetPacketStartQpc(uint flags, ulong position100ns, long nowQpc, long frequency, out long packetStartQpc)
        {
            packetStartQpc = 0;
            if ((flags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) != 0
                || position100ns == 0 || nowQpc <= 0 || frequency <= 0)
                return false;

            Int128 scaled = ((Int128)position100ns * frequency + 5_000_000) / 10_000_000;
            if (scaled <= 0 || scaled >= long.MaxValue)
                return false;

            long converted = (long)scaled;
            long maxLeadTicks = Math.Max(frequency / 5, 1); // allow up to +200 ms scheduled presentation ahead of nowQpc
            if (converted - nowQpc > maxLeadTicks || nowQpc - converted > frequency)
                return false;

            packetStartQpc = converted;
            return packetStartQpc > 0;
        }

        private static unsafe void ExtractFrontChannel(IntPtr ptr, int frames, ParsedWaveFormat fmt, float[] dst, out float peak, out double sumSq)
        {
            peak = 0f;
            sumSq = 0;
            int ch = fmt.Channels;
            // Read Front-Left (ch 0) directly (or max-energy of L/R if ch 0 is silent) so 5.1/7.1 endpoints never dilute stereo mirrors
            // and L/R APO phase shifts never cause L+R cancellation.
            switch (fmt.SampleFormat)
            {
                case AudioSampleFormat.Float32:
                {
                    float* f = (float*)ptr.ToPointer();
                    for (int i = 0; i < frames; i++)
                    {
                        float v0 = f[i * ch];
                        if (!float.IsFinite(v0)) v0 = 0f;
                        float a = MathF.Abs(v0);
                        if (ch >= 2)
                        {
                            float v1 = f[i * ch + 1];
                            if (float.IsFinite(v1))
                            {
                                float a1 = MathF.Abs(v1);
                                if (a1 > peak) peak = a1;
                                if (a == 0f && a1 > 0f) { v0 = v1; a = a1; }
                            }
                        }
                        if (a > peak) peak = a;
                        dst[i] = v0;
                        sumSq += (double)v0 * v0;
                    }
                    break;
                }
                case AudioSampleFormat.Pcm16:
                {
                    short* s = (short*)ptr.ToPointer();
                    for (int i = 0; i < frames; i++)
                    {
                        float v0 = s[i * ch] / 32768f;
                        float a = MathF.Abs(v0);
                        if (ch >= 2)
                        {
                            float v1 = s[i * ch + 1] / 32768f;
                            float a1 = MathF.Abs(v1);
                            if (a1 > peak) peak = a1;
                            if (a == 0f && a1 > 0f) { v0 = v1; a = a1; }
                        }
                        if (a > peak) peak = a;
                        dst[i] = v0;
                        sumSq += (double)v0 * v0;
                    }
                    break;
                }
                case AudioSampleFormat.Pcm24:
                {
                    byte* b = (byte*)ptr.ToPointer();
                    for (int i = 0; i < frames; i++)
                    {
                        int off0 = (i * ch) * 3;
                        int r0 = b[off0] | (b[off0 + 1] << 8) | ((sbyte)b[off0 + 2] << 16);
                        float v0 = r0 / 8388608f;
                        float a = MathF.Abs(v0);
                        if (a > peak) peak = a;
                        dst[i] = v0;
                        sumSq += (double)v0 * v0;
                    }
                    break;
                }
                case AudioSampleFormat.Pcm32:
                {
                    int* p = (int*)ptr.ToPointer();
                    for (int i = 0; i < frames; i++)
                    {
                        float v0 = (float)(p[i * ch] / 2147483648.0);
                        float a = MathF.Abs(v0);
                        if (a > peak) peak = a;
                        dst[i] = v0;
                        sumSq += (double)v0 * v0;
                    }
                    break;
                }
            }
        }

        /// <summary>
        /// Quadrature analytic matched-filter detector for directional 12 ms linear FM chirps (1800&lt;-&gt;4200 Hz).
        /// Invariant to gain, polarity inversion, and constant phase rotation; breaks continuity ONLY on
        /// true devicePosition gaps or DATA_DISCONTINUITY (never on harmless DPC QPC jitter).
        /// </summary>
        internal sealed class ChirpCorrelationDetector
        {
            private const double MinCorrelation = 0.62;
            private readonly int _sampleRate;
            private readonly double _ticksPerFrame;
            private readonly float _minRms;
            private readonly int _len;
            private readonly int _preQuietFrames;
            private readonly int _peakHoldFrames;
            private readonly double[] _upCos, _upSin, _dnCos, _dnSin;
            private readonly double _upCosE, _upSinE, _dnCosE, _dnSinE;

            // Continuous history buffer with per-sample QPC anchor array (small: ~120 ms)
            private readonly int _cap;
            private readonly float[] _ring;
            private readonly long[] _ringQpc;
            private long _totalWritten;
            private long _contiguousSince;
            private long _nextEvalIndex;
            private ulong? _nextDevicePosition;

            // Peak-tracking state after threshold crossing
            private bool _trackingPeak;
            private long _bestIndex;
            private double _bestScore;
            private double _bestScorePrev;
            private double _bestScoreNext;
            private float _bestPeakAmp;
            private int _bestDir;
            private long _bestOnsetQpc;

            internal ChirpCorrelationDetector(int sampleRate, long stopwatchFrequency, float minRms = 0.0025f)
            {
                if (sampleRate < 8_000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
                if (stopwatchFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(stopwatchFrequency));
                _sampleRate = sampleRate;
                _ticksPerFrame = (double)stopwatchFrequency / sampleRate;
                _minRms = Math.Max(0.0005f, minRms);
                _len = Math.Max(16, (int)Math.Round(sampleRate * (ChirpDurationMs / 1000.0)));
                _preQuietFrames = Math.Max(8, (int)Math.Round(sampleRate * 0.004)); // 4 ms quiet prefix
                _peakHoldFrames = Math.Max(8, (int)Math.Round(sampleRate * 0.003)); // 3 ms post-peak confirm
                _cap = Math.Max(4096, _len * 8);
                _ring = new float[_cap];
                _ringQpc = new long[_cap];

                BuildQuadratureTemplate(sampleRate, +1, out _upCos, out _upSin, out _upCosE, out _upSinE);
                BuildQuadratureTemplate(sampleRate, -1, out _dnCos, out _dnSin, out _dnCosE, out _dnSinE);
            }

            private static void BuildQuadratureTemplate(int sampleRate, int direction,
                out double[] hCos, out double[] hSin, out double eCos, out double eSin)
            {
                int n = Math.Max(16, (int)Math.Round(sampleRate * (ChirpDurationMs / 1000.0)));
                int taper = Math.Max(2, (int)Math.Round(sampleRate * 0.001));
                double dur = n / (double)sampleRate;
                double f0 = direction >= 0 ? ChirpLowHz : ChirpHighHz;
                double f1 = direction >= 0 ? ChirpHighHz : ChirpLowHz;
                double rate = (f1 - f0) / dur;
                hCos = new double[n];
                hSin = new double[n];
                double meanC = 0, meanS = 0;
                for (int k = 0; k < n; k++)
                {
                    double t = k / (double)sampleRate;
                    double phase = 2.0 * Math.PI * (f0 * t + 0.5 * rate * t * t);
                    double env = 1.0;
                    if (k < taper) env = 0.5 * (1.0 - Math.Cos(Math.PI * (k + 0.5) / taper));
                    else if (k >= n - taper) env = 0.5 * (1.0 - Math.Cos(Math.PI * (n - 1 - k + 0.5) / taper));
                    hCos[k] = Math.Cos(phase) * env;
                    hSin[k] = Math.Sin(phase) * env;
                    meanC += hCos[k];
                    meanS += hSin[k];
                }
                meanC /= n;
                meanS /= n;
                eCos = 0;
                eSin = 0;
                for (int k = 0; k < n; k++)
                {
                    hCos[k] -= meanC;
                    hSin[k] -= meanS;
                    eCos += hCos[k] * hCos[k];
                    eSin += hSin[k] * hSin[k];
                }
            }

            internal void BreakContinuity()
            {
                _nextDevicePosition = null;
                _contiguousSince = _totalWritten;
                _nextEvalIndex = _totalWritten;
                ResetPendingMatch();
            }

            internal void ResetPendingMatch()
            {
                _trackingPeak = false;
                _bestScore = 0;
                _bestScorePrev = 0;
                _bestScoreNext = 0;
                _bestIndex = -1;
            }

            internal LoopbackDetectionResult? PushPacket(
                ReadOnlySpan<float> samples,
                ulong devicePosition,
                long packetStartQpc,
                long minOnsetQpc,
                int expectedDirection,
                bool searchActive)
            {
                if (_nextDevicePosition.HasValue && _nextDevicePosition.Value != devicePosition)
                {
                    _contiguousSince = _totalWritten;
                    _nextEvalIndex = _totalWritten;
                    ResetPendingMatch();
                }
                _nextDevicePosition = devicePosition <= ulong.MaxValue - (ulong)samples.Length
                    ? devicePosition + (ulong)samples.Length : null;

                for (int i = 0; i < samples.Length; i++)
                {
                    int slot = (int)(_totalWritten % _cap);
                    _ring[slot] = samples[i];
                    _ringQpc[slot] = packetStartQpc + (long)Math.Round(i * _ticksPerFrame);
                    _totalWritten++;
                }

                if (!searchActive)
                {
                    _nextEvalIndex = Math.Max(_contiguousSince, _totalWritten - _len);
                    return null;
                }

                long earliestAvailable = Math.Max(_contiguousSince, _totalWritten - _cap + 4);
                long maxStart = _totalWritten - _len;
                if (maxStart < earliestAvailable) return null;

                if (_nextEvalIndex < earliestAvailable) _nextEvalIndex = earliestAvailable;

                // Coarse stride = 4 samples (~83 us at 48 kHz), then exact 1-sample refinement around peak!
                const int coarseStep = 4;
                while (_nextEvalIndex <= maxStart)
                {
                    long idx = _nextEvalIndex;
                    long onsetQpc = _ringQpc[(int)(idx % _cap)];
                    if (onsetQpc < minOnsetQpc)
                    {
                        _nextEvalIndex += coarseStep;
                        continue;
                    }

                    // Fast energy gate before computing inner products
                    if (!WindowHasEnergy(idx, out float peakAmp, out double winEnergy))
                    {
                        if (_trackingPeak && idx - _bestIndex >= _peakHoldFrames)
                            return FinalizePeak();
                        _nextEvalIndex += coarseStep;
                        continue;
                    }

                    (double score, int dir) = ScoreWindow(idx, winEnergy, expectedDirection);
                    if (score >= MinCorrelation)
                    {
                        // Refine to exact 1-sample maximum around [idx - coarseStep, min(maxStart, idx + coarseStep)]
                        long refLo = Math.Max(earliestAvailable, idx - coarseStep);
                        long refHi = Math.Min(maxStart, idx + coarseStep);
                        for (long r = refLo; r <= refHi; r++)
                        {
                            long rQpc = _ringQpc[(int)(r % _cap)];
                            if (rQpc < minOnsetQpc) continue;
                            if (!WindowHasEnergy(r, out float rPeak, out double rEnergy)) continue;
                            var (rs, rd) = ScoreWindow(r, rEnergy, expectedDirection);
                            if (rs >= MinCorrelation && (!_trackingPeak || rs > _bestScore))
                            {
                                _trackingPeak = true;
                                _bestIndex = r;
                                _bestScore = rs;
                                _bestPeakAmp = rPeak;
                                _bestDir = rd;
                                _bestOnsetQpc = rQpc;
                                _bestScorePrev = r > earliestAvailable && WindowHasEnergy(r - 1, out _, out double eP)
                                    ? ScoreWindow(r - 1, eP, rd).Score : rs;
                                _bestScoreNext = r < maxStart && WindowHasEnergy(r + 1, out _, out double eN)
                                    ? ScoreWindow(r + 1, eN, rd).Score : rs;
                            }
                        }
                    }

                    if (_trackingPeak && idx - _bestIndex >= _peakHoldFrames)
                        return FinalizePeak();

                    _nextEvalIndex += coarseStep;
                }

                if (_trackingPeak && maxStart - _bestIndex >= _peakHoldFrames)
                    return FinalizePeak();

                return null;
            }

            private LoopbackDetectionResult? FinalizePeak()
            {
                long bestIdx = _bestIndex;
                double bestScore = _bestScore;
                float bestAmp = _bestPeakAmp;
                int bestDir = _bestDir;
                long onsetQpc = _bestOnsetQpc;

                // Parabolic sub-sample peak interpolation using neighbors (bestIdx-1, bestIdx, bestIdx+1)
                double denom = _bestScorePrev - 2.0 * bestScore + _bestScoreNext;
                if (denom < -1e-9)
                {
                    double delta = Math.Clamp(0.5 * (_bestScorePrev - _bestScoreNext) / denom, -0.5, 0.5);
                    onsetQpc += (long)Math.Round(delta * _ticksPerFrame);
                }

                // Quiet prefix guard (if >= _preQuietFrames contiguous before onset): reject mid-tone re-triggers
                // where energy was already at full chirp level before frame 0.
                long earliest = Math.Max(_contiguousSince, _totalWritten - _cap + 4);
                bool prefixOk = true;
                if (bestIdx - earliest >= _preQuietFrames)
                {
                    double preSq = 0, sigSq = 0;
                    for (int k = 1; k <= _preQuietFrames; k++)
                    {
                        float v = _ring[(int)((bestIdx - k) % _cap)];
                        preSq += (double)v * v;
                    }
                    int sigCheck = Math.Min(_len, _preQuietFrames * 2);
                    for (int k = 0; k < sigCheck; k++)
                    {
                        float v = _ring[(int)((bestIdx + k) % _cap)];
                        sigSq += (double)v * v;
                    }
                    double preRms = Math.Sqrt(preSq / _preQuietFrames);
                    double sigRms = Math.Sqrt(sigSq / sigCheck);
                    if (preRms > sigRms * 0.45) prefixOk = false;
                }

                ResetPendingMatch();
                _nextEvalIndex = bestIdx + _len / 2;
                return prefixOk ? new LoopbackDetectionResult(onsetQpc, bestScore, bestAmp, bestDir) : null;
            }

            private bool WindowHasEnergy(long startIdx, out float peak, out double zeroMeanEnergy)
            {
                peak = 0f;
                double sum = 0, sumSq = 0;
                for (int k = 0; k < _len; k++)
                {
                    float v = _ring[(int)((startIdx + k) % _cap)];
                    float a = MathF.Abs(v);
                    if (a > peak) peak = a;
                    sum += v;
                    sumSq += (double)v * v;
                }
                double mean = sum / _len;
                zeroMeanEnergy = Math.Max(0, sumSq - mean * sum);
                double rms = Math.Sqrt(zeroMeanEnergy / _len);
                return rms >= _minRms && peak >= _minRms * 1.5f;
            }

            private (double Score, int Dir) ScoreWindow(long startIdx, double winEnergy, int expectedDirection)
            {
                if (winEnergy <= 1e-12) return (0, 0);
                double bestScore = 0;
                int bestDir = 0;

                if (expectedDirection >= 0)
                {
                    double ic = 0, isin = 0;
                    for (int k = 0; k < _len; k++)
                    {
                        double v = _ring[(int)((startIdx + k) % _cap)];
                        ic += v * _upCos[k];
                        isin += v * _upSin[k];
                    }
                    double s = Math.Sqrt(Math.Max(0, (ic * ic) / (winEnergy * _upCosE) + (isin * isin) / (winEnergy * _upSinE)));
                    if (s > bestScore) { bestScore = s; bestDir = +1; }
                }
                if (expectedDirection <= 0)
                {
                    double ic = 0, isin = 0;
                    for (int k = 0; k < _len; k++)
                    {
                        double v = _ring[(int)((startIdx + k) % _cap)];
                        ic += v * _dnCos[k];
                        isin += v * _dnSin[k];
                    }
                    double s = Math.Sqrt(Math.Max(0, (ic * ic) / (winEnergy * _dnCosE) + (isin * isin) / (winEnergy * _dnSinE)));
                    if (s > bestScore) { bestScore = s; bestDir = -1; }
                }
                return (Math.Min(1.0, bestScore), bestDir);
            }
        }

        /// <summary>
        /// Legacy 1 kHz tone verifier retained for unit-test backward compatibility (with fixed DPC QPC jitter tolerance).
        /// </summary>
        internal sealed class PulseToneVerifier
        {
            internal const int ConfirmationMs = 4;
            private const double MinToneRatio = 0.55;
            private readonly double _coefficient;
            private readonly int _halfFrames;
            private readonly double _ticksPerFrame;
            private readonly double _continuityTolerance;
            private ulong? _nextDevicePosition;
            private double _expectedPacketQpc;
            private long? _onsetQpc;
            private int _framesInHalf;
            private int _verifiedHalves;
            private double _s1, _s2, _sumSquares;

            internal PulseToneVerifier(int sampleRate, long stopwatchFrequency, float threshold)
            {
                if (sampleRate < 4_000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
                if (stopwatchFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(stopwatchFrequency));
                if (!float.IsFinite(threshold) || threshold <= 0) throw new ArgumentOutOfRangeException(nameof(threshold));
                Threshold = threshold;
                _halfFrames = Math.Max(8, (int)Math.Round(sampleRate * (ConfirmationMs / 2.0) / 1000.0));
                _coefficient = 2 * Math.Cos(2 * Math.PI * 1000.0 / sampleRate);
                _ticksPerFrame = (double)stopwatchFrequency / sampleRate;
                _continuityTolerance = Math.Max(_ticksPerFrame * 2, stopwatchFrequency * 0.005); // 5 ms tolerance for harmless DPC jitter
            }

            internal float Threshold { get; }
            internal bool HasCandidate => _onsetQpc.HasValue;

            internal void BeginPacket(ulong devicePosition, uint frames, long startQpc)
            {
                if (_nextDevicePosition != devicePosition || Math.Abs(startQpc - _expectedPacketQpc) > _continuityTolerance)
                    ResetCandidate();
                _nextDevicePosition = devicePosition <= ulong.MaxValue - frames ? devicePosition + frames : null;
                _expectedPacketQpc = startQpc + frames * _ticksPerFrame;
            }

            internal void BreakContinuity()
            {
                _nextDevicePosition = null;
                ResetCandidate();
            }

            internal long? PushFrame(double sample, float peak, long frameQpc)
            {
                if (!_onsetQpc.HasValue)
                {
                    if (!float.IsFinite(peak) || peak < Threshold) return null;
                    _onsetQpc = frameQpc;
                }
                if (!double.IsFinite(sample))
                {
                    ResetCandidate();
                    return null;
                }

                double s0 = sample + _coefficient * _s1 - _s2;
                _s2 = _s1;
                _s1 = s0;
                _sumSquares += sample * sample;
                if (++_framesInHalf < _halfFrames) return null;

                double power = _s1 * _s1 + _s2 * _s2 - _coefficient * _s1 * _s2;
                double ratio = _sumSquares > 1e-12 ? 2 * power / (_halfFrames * _sumSquares) : 0;
                if (ratio < MinToneRatio || _sumSquares / _halfFrames < Threshold * Threshold / 8.0)
                {
                    ResetCandidate();
                    return null;
                }
                _framesInHalf = 0;
                _s1 = _s2 = _sumSquares = 0;
                if (++_verifiedHalves < 2) return null;

                long? onset = _onsetQpc;
                ResetCandidate();
                return onset;
            }

            private void ResetCandidate()
            {
                _onsetQpc = null;
                _framesInHalf = _verifiedHalves = 0;
                _s1 = _s2 = _sumSquares = 0;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _cts.Cancel(); } catch { }
            bool joined = false;
            try { joined = _thread.Join(1500); } catch { }
            if (joined)
            {
                try { _cts.Dispose(); } catch { }
                Disarm();
                DisarmRmsCondition();
            }
        }
    }
}
