using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace SonicRoute.BenchmarkLab.Helpers;

public sealed class AudioEndpointDescriptor
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Flow { get; set; } = "Render"; // Render | Capture
    public bool IsDefaultMultimedia { get; set; }
    public bool IsDefaultCommunications { get; set; }
    public bool IsVirtualHint { get; set; }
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
                    target.Add(new AudioEndpointDescriptor
                    {
                        Id = id,
                        Name = string.IsNullOrWhiteSpace(name) ? id : name,
                        Flow = flowName,
                        IsDefaultMultimedia = string.Equals(id, defaultMedia, StringComparison.OrdinalIgnoreCase),
                        IsDefaultCommunications = string.Equals(id, defaultComm, StringComparison.OrdinalIgnoreCase),
                        IsVirtualHint = virtualHint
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
    /// Keeps an active event-driven WASAPI render session alive. Prints "READY" on stdout once initialized.
    /// Reads commands on stdin:
    /// - "PULSE" -> injects a deterministic 10ms 1 kHz burst into the next buffer &amp; writes "PULSE_TS &lt;playoutQpcTicks&gt;"
    /// - "GETVOL" -> reads ISimpleAudioVolume &amp; writes "VOL &lt;0..100&gt; &lt;muted&gt;"
    /// - "STOP" or EOF -> exits cleanly.
    /// </summary>
    public static int RunAudioSourceWorker(string[] args)
    {
        int maxDurationMs = 60000;
        float baseAmplitude = 0.0008f; // ~ -62 dBFS non-silent PCM so SonicRoute confirms NonSilentPacketFrames without disturbing user
        string? endpointId = null;

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--duration" && i + 1 < args.Length && int.TryParse(args[i + 1], out int d))
                maxDurationMs = Math.Clamp(d, 500, 600_000);
            else if (args[i] == "--amplitude" && i + 1 < args.Length && float.TryParse(args[i + 1], CultureInfo.InvariantCulture, out float amp))
                baseAmplitude = Math.Clamp(amp, 0f, 0.25f);
            else if (args[i] == "--endpoint" && i + 1 < args.Length)
                endpointId = args[i + 1];
        }

        int exitCode = 0;
        var thread = new Thread(() =>
        {
            int hr = CoInitializeEx(IntPtr.Zero, 0); // MTA
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? client = null;
            IAudioRenderClient? render = null;
            ISimpleAudioVolume? volume = null;
            IntPtr mixFormatPtr = IntPtr.Zero;
            AutoResetEvent? bufferReadyEvent = null;
            Thread? cmdThread = null;

            int stopFlag = 0;
            long pulsePendingToken = 0; // 0 = idle, -1 = legacy unsequenced PULSE, >0 = sequenced PULSE <seq>
            object volLock = new();
            object stdoutLock = new();
            bool volumeReleased = false;

            try
            {
                enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_MMDeviceEnumerator)!)!;
                int devHr = string.IsNullOrWhiteSpace(endpointId)
                    ? enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out device)
                    : enumerator.GetDevice(endpointId, out device);
                if (devHr != 0 || device == null)
                {
                    lock (stdoutLock)
                    {
                        Console.WriteLine("ERR:NO_ENDPOINT");
                        Console.Out.Flush();
                    }
                    exitCode = 4;
                    return;
                }

                Guid iidClient = IID_IAudioClient;
                Marshal.ThrowExceptionForHR(device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out var clientObj));
                client = (IAudioClient)clientObj;

                long defaultPeriodHns = 100_000; // 10ms fallback
                if (client.GetDevicePeriod(out long devDefaultHns, out _) == 0 && devDefaultHns > 0)
                    defaultPeriodHns = devDefaultHns;
                long targetBufferHns = Math.Clamp(defaultPeriodHns, 100_000, 200_000);

                // Prefer native mix format for minimum latency; fall back to 48kHz 16-bit PCM with AUTOCONVERTPCM if unsupported.
                ParsedWaveFormat parsed;
                uint extraFlags = 0;
                if (client.GetMixFormat(out mixFormatPtr) == 0 && mixFormatPtr != IntPtr.Zero)
                {
                    parsed = ParseWaveFormat(mixFormatPtr);
                    if (parsed.SampleFormat == AudioSampleFormat.Unknown)
                    {
                        Marshal.FreeCoTaskMem(mixFormatPtr);
                        mixFormatPtr = IntPtr.Zero;
                    }
                }
                else
                {
                    parsed = default;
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
                    parsed = new ParsedWaveFormat(AudioSampleFormat.Pcm16, 2, 48000, 4, 16);
                    extraFlags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                }

                Guid sessionGuid = Guid.Empty;
                bool useEventCallback = true;
                int initHr = client.Initialize(
                    AUDCLNT_SHAREMODE_SHARED,
                    AUDCLNT_STREAMFLAGS_EVENTCALLBACK | extraFlags,
                    targetBufferHns,
                    0,
                    mixFormatPtr,
                    ref sessionGuid);

                if (initHr < 0)
                {
                    // Rare virtual driver fallback: reactivate fresh IAudioClient without EVENTCALLBACK.
                    useEventCallback = false;
                    Marshal.ReleaseComObject(client);
                    client = null;
                    Marshal.ThrowExceptionForHR(device.Activate(ref iidClient, CLSCTX_ALL, IntPtr.Zero, out var retryClientObj));
                    client = (IAudioClient)retryClientObj;
                    sessionGuid = Guid.Empty;
                    Marshal.ThrowExceptionForHR(client.Initialize(
                        AUDCLNT_SHAREMODE_SHARED,
                        extraFlags,
                        Math.Max(targetBufferHns, 200_000),
                        0,
                        mixFormatPtr,
                        ref sessionGuid));
                }

                if (useEventCallback)
                {
                    bufferReadyEvent = new AutoResetEvent(false);
                    Marshal.ThrowExceptionForHR(client.SetEventHandle(bufferReadyEvent.SafeWaitHandle.DangerousGetHandle()));
                }

                Marshal.ThrowExceptionForHR(client.GetBufferSize(out uint bufferFrames));

                Guid iidRender = IID_IAudioRenderClient;
                Marshal.ThrowExceptionForHR(client.GetService(ref iidRender, out var renderObj));
                render = (IAudioRenderClient)renderObj;

                Guid iidVol = IID_ISimpleAudioVolume;
                Marshal.ThrowExceptionForHR(client.GetService(ref iidVol, out var volObj));
                volume = (ISimpleAudioVolume)volObj;

                // Prime buffer with silence then start
                Marshal.ThrowExceptionForHR(render.GetBuffer(bufferFrames, out _));
                Marshal.ThrowExceptionForHR(render.ReleaseBuffer(bufferFrames, AUDCLNT_BUFFERFLAGS_SILENT));
                Marshal.ThrowExceptionForHR(client.Start());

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
                                Interlocked.Exchange(ref pulsePendingToken, -1);
                            }
                            else if (line.StartsWith("PULSE ", StringComparison.OrdinalIgnoreCase)
                                && long.TryParse(line.AsSpan(6).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long pSeq) && pSeq > 0)
                            {
                                Interlocked.Exchange(ref pulsePendingToken, pSeq);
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

                                lock (stdoutLock)
                                {
                                    if (okVol)
                                        Console.WriteLine(vSeq > 0 ? $"VOL {vSeq} {volPct} {(volMuted ? 1 : 0)}" : $"VOL {volPct} {(volMuted ? 1 : 0)}");
                                    else
                                        Console.WriteLine(vSeq > 0 ? $"VOL_ERR {vSeq}" : "VOL_ERR");
                                    Console.Out.Flush();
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

                lock (stdoutLock)
                {
                    Console.WriteLine("READY");
                    Console.Out.Flush();
                }

                var sw = Stopwatch.StartNew();
                double phase = 0;
                double baseInc = 2.0 * Math.PI * 440.0 / parsed.SampleRate;
                double pulseInc = 2.0 * Math.PI * 1000.0 / parsed.SampleRate;
                int pulseLengthFrames = Math.Max(1, parsed.SampleRate / 100); // 10ms 1kHz pulse
                int pulseRemainingFrames = 0;
                double qpcTicksPerFrame = (double)Stopwatch.Frequency / parsed.SampleRate;

                while (Volatile.Read(ref stopFlag) == 0 && sw.ElapsedMilliseconds < maxDurationMs)
                {
                    if (useEventCallback && bufferReadyEvent != null)
                        bufferReadyEvent.WaitOne(50);
                    else
                        Thread.Sleep(5);

                    if (Volatile.Read(ref stopFlag) != 0) break;

                    if (client.GetCurrentPadding(out uint padding) != 0) break;
                    uint available = bufferFrames > padding ? bufferFrames - padding : 0;
                    if (available == 0) continue;

                    if (render.GetBuffer(available, out IntPtr dataPtr) == 0)
                    {
                        long activePulseToken = Interlocked.Exchange(ref pulsePendingToken, 0);
                        bool startedPulse = activePulseToken != 0;
                        long playoutQpc = 0;
                        if (startedPulse)
                        {
                            pulseRemainingFrames = pulseLengthFrames;
                            phase = 0; // Crisp deterministic 1 kHz onset right at frame 0
                            long qpcNow = Stopwatch.GetTimestamp();
                            playoutQpc = qpcNow + (long)Math.Round(padding * qpcTicksPerFrame);
                        }

                        WriteAudioFrames(
                            dataPtr,
                            available,
                            parsed,
                            baseAmplitude,
                            baseInc,
                            pulseInc,
                            ref phase,
                            ref pulseRemainingFrames);

                        int releaseHr = render.ReleaseBuffer(available, 0);
                        if (releaseHr != 0) break;

                        if (startedPulse)
                        {
                            lock (stdoutLock)
                            {
                                Console.WriteLine(activePulseToken > 0 ? $"PULSE_TS {activePulseToken} {playoutQpc}" : $"PULSE_TS {playoutQpc}");
                                Console.Out.Flush();
                            }
                        }
                    }
                }

                Volatile.Write(ref stopFlag, 1);
                try { client.Stop(); } catch { }
            }
            catch (Exception ex)
            {
                lock (stdoutLock)
                {
                    Console.WriteLine("ERR:" + ex.Message.Replace('\r', ' ').Replace('\n', ' '));
                    Console.Out.Flush();
                }
                exitCode = 3;
            }
            finally
            {
                Volatile.Write(ref stopFlag, 1);
                if (cmdThread != null)
                {
                    try { cmdThread.Join(400); } catch { }
                }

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
                if (device != null) { try { Marshal.ReleaseComObject(device); } catch { } }
                if (enumerator != null) { try { Marshal.ReleaseComObject(enumerator); } catch { } }
                if (hr == 0 || hr == 1) CoUninitialize();
            }
        }) { IsBackground = false, Name = "BenchmarkLab-AudioSourceRender" };

        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();
        return exitCode;
    }

    private static unsafe void WriteAudioFrames(
        IntPtr dataPtr,
        uint frames,
        ParsedWaveFormat fmt,
        float baseAmplitude,
        double baseInc,
        double pulseInc,
        ref double phase,
        ref int pulseRemainingFrames)
    {
        int channels = fmt.Channels;
        const double TwoPi = 2.0 * Math.PI;

        for (uint f = 0; f < frames; f++)
        {
            double amp;
            if (pulseRemainingFrames > 0)
            {
                pulseRemainingFrames--;
                amp = 0.08; // ~ -22 dBFS crisp 10ms pulse easily detected in digital loopback
                phase += pulseInc;
            }
            else
            {
                amp = baseAmplitude;
                phase += baseInc;
            }
            if (phase >= TwoPi) phase -= TwoPi;

            double sampleNorm = Math.Clamp(Math.Sin(phase) * amp, -1.0, 1.0);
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
    /// Opens a WASAPI loopback capture stream on a render endpoint and waits for a 1 kHz pulse
    /// whose amplitude exceeds threshold after minEmitQpc, returning exact arrival QPC timestamp
    /// anchored to WASAPI packet pu64QpcPosition + onset frame offset.
    /// </summary>
    public sealed class LoopbackPulseDetector : IDisposable
    {
        private readonly string _endpointId;
        private readonly float _threshold;
        private readonly CancellationTokenSource _cts = new();
        private readonly ManualResetEventSlim _pulseEvent = new(false);
        private readonly Thread _thread;
        private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _armedAfterQpc = long.MaxValue;
        private long _detectedQpc;
        private float _peakObserved;
        private int _disposed;

        public string EndpointId => _endpointId;
        public string? InitError { get; private set; }
        public float PeakObserved => Volatile.Read(ref _peakObserved);

        public LoopbackPulseDetector(string endpointId, float threshold = 0.015f)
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
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        public void Arm(long minEmitQpc = 0)
        {
            Volatile.Write(ref _armedAfterQpc, long.MaxValue);
            _pulseEvent.Reset();
            Volatile.Write(ref _detectedQpc, 0);
            Volatile.Write(ref _peakObserved, 0f);
            Volatile.Write(ref _armedAfterQpc, minEmitQpc);
        }

        public long? WaitForPulse(int timeoutMs, CancellationToken token)
        {
            long existing = Volatile.Read(ref _detectedQpc);
            if (existing > 0) return existing;

            try
            {
                if (_pulseEvent.Wait(timeoutMs, token))
                {
                    long ts = Volatile.Read(ref _detectedQpc);
                    return ts > 0 ? ts : null;
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            return null;
        }

        private void CaptureLoop(CancellationToken token)
        {
            int hr = CoInitializeEx(IntPtr.Zero, 0); // MTA
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IAudioClient? client = null;
            IAudioCaptureClient? capture = null;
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

                Guid session = Guid.Empty;
                Marshal.ThrowExceptionForHR(client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK, 200_000, 0, formatPtr, ref session));

                Guid iidCap = IID_IAudioCaptureClient;
                Marshal.ThrowExceptionForHR(client.GetService(ref iidCap, out var capObj));
                capture = (IAudioCaptureClient)capObj;
                Marshal.ThrowExceptionForHR(client.Start());
                _ready.TrySetResult(true);

                double qpcTicksPerFrame = (double)Stopwatch.Frequency / parsed.SampleRate;
                double hnsToQpcScale = Stopwatch.Frequency / 10_000_000.0;
                long maxQpcDriftTicks = Stopwatch.Frequency; // 1s sanity guard against bogus driver QPC

                while (!token.IsCancellationRequested)
                {
                    if (capture.GetNextPacketSize(out uint packetFrames) != 0) break;
                    while (packetFrames > 0 && !token.IsCancellationRequested)
                    {
                        int bufHr = capture.GetBuffer(out IntPtr data, out uint numFrames, out uint flags, out _, out ulong qpcPosition100ns);
                        if (bufHr == AUDCLNT_S_BUFFER_EMPTY) break;
                        if (bufHr < 0) break;

                        try
                        {
                            long nowQpc = Stopwatch.GetTimestamp();
                            long armed = Volatile.Read(ref _armedAfterQpc);
                            if (armed != long.MaxValue && Volatile.Read(ref _detectedQpc) == 0
                                && (flags & AUDCLNT_BUFFERFLAGS_SILENT) == 0 && numFrames > 0 && data != IntPtr.Zero)
                            {
                                long packetDurationTicks = (long)Math.Round(numFrames * qpcTicksPerFrame);
                                long packetStartQpc;
                                if ((flags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) == 0 && qpcPosition100ns > 0)
                                {
                                    long converted = Stopwatch.Frequency == 10_000_000L
                                        ? (long)qpcPosition100ns
                                        : (long)Math.Round(qpcPosition100ns * hnsToQpcScale);
                                    packetStartQpc = Math.Abs(nowQpc - converted) <= maxQpcDriftTicks
                                        ? converted
                                        : nowQpc - packetDurationTicks;
                                }
                                else
                                {
                                    packetStartQpc = nowQpc - packetDurationTicks;
                                }

                                long packetEndQpc = packetStartQpc + packetDurationTicks;
                                if (packetEndQpc >= armed)
                                {
                                    int startFrame = 0;
                                    if (packetStartQpc < armed)
                                    {
                                        double offsetFrames = (armed - packetStartQpc) / qpcTicksPerFrame;
                                        startFrame = (int)Math.Clamp(Math.Floor(offsetFrames), 0, (int)numFrames - 1);
                                    }

                                    int hitFrame = DetectPulseFrame(data, numFrames, startFrame, parsed, _threshold, out float peak);
                                    if (peak > Volatile.Read(ref _peakObserved))
                                        Volatile.Write(ref _peakObserved, peak);

                                    if (hitFrame >= 0)
                                    {
                                        long arrivalQpc = packetStartQpc + (long)Math.Round(hitFrame * qpcTicksPerFrame);
                                        if (arrivalQpc >= armed && Interlocked.CompareExchange(ref _detectedQpc, arrivalQpc, 0) == 0)
                                        {
                                            _pulseEvent.Set();
                                        }
                                    }
                                }
                            }
                        }
                        finally { capture.ReleaseBuffer(numFrames); }

                        if (capture.GetNextPacketSize(out packetFrames) != 0) break;
                    }

                    // Wakes immediately on Dispose/Cancel while reliably polling silent WASAPI loopback endpoints.
                    token.WaitHandle.WaitOne(2);
                }

                try { client.Stop(); } catch { }
            }
            catch (Exception ex)
            {
                InitError = ex.Message;
                _ready.TrySetResult(false);
            }
            finally
            {
                if (formatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(formatPtr);
                if (capture != null) { try { Marshal.ReleaseComObject(capture); } catch { } }
                if (client != null) { try { Marshal.ReleaseComObject(client); } catch { } }
                if (device != null) { try { Marshal.ReleaseComObject(device); } catch { } }
                if (enumerator != null) { try { Marshal.ReleaseComObject(enumerator); } catch { } }
                if (hr == 0 || hr == 1) CoUninitialize();
            }
        }

        private static unsafe int DetectPulseFrame(
            IntPtr ptr,
            uint frames,
            int startFrame,
            ParsedWaveFormat fmt,
            float threshold,
            out float peakOut)
        {
            peakOut = 0f;
            int firstHitFrame = -1;
            int channels = fmt.Channels;
            int totalFrames = (int)frames;

            for (int f = startFrame; f < totalFrames; f++)
            {
                float framePeak = ReadFrameMaxAbs(ptr, f, channels, fmt.SampleFormat);
                if (framePeak > peakOut) peakOut = framePeak;
                if (firstHitFrame < 0 && framePeak >= threshold)
                    firstHitFrame = f;
            }

            if (firstHitFrame < 0)
                return -1;

            // Verify 1 kHz spectral concentration via Goertzel when enough tail frames exist (>= 24 frames)
            // so faint 50/60Hz hum or 440Hz background bleed does not false-trigger.
            int availableAfterHit = totalFrames - firstHitFrame;
            if (availableAfterHit >= 24)
            {
                int windowFrames = Math.Min(availableAfterHit, Math.Max(48, fmt.SampleRate / 100));
                double w = 2.0 * Math.PI * 1000.0 / fmt.SampleRate;
                double coeff = 2.0 * Math.Cos(w);
                double s1 = 0, s2 = 0, totalSq = 0;

                for (int i = 0; i < windowFrames; i++)
                {
                    double x = ReadFrameMono(ptr, firstHitFrame + i, channels, fmt.SampleFormat);
                    totalSq += x * x;
                    double s0 = x + coeff * s1 - s2;
                    s2 = s1;
                    s1 = s0;
                }

                double power1k = s1 * s1 + s2 * s2 - coeff * s1 * s2;
                double energyRatio = totalSq > 1e-12 ? (2.0 * power1k) / (windowFrames * totalSq) : 0.0;
                if (energyRatio < 0.25)
                    return -1;
            }

            return firstHitFrame;
        }

        private static unsafe float ReadFrameMaxAbs(IntPtr ptr, int frameIndex, int channels, AudioSampleFormat format)
        {
            float maxAbs = 0f;
            int baseIdx = frameIndex * channels;
            switch (format)
            {
                case AudioSampleFormat.Float32:
                {
                    float* f = (float*)ptr.ToPointer();
                    for (int ch = 0; ch < channels; ch++)
                    {
                        float v = f[baseIdx + ch];
                        if (float.IsFinite(v))
                        {
                            float a = MathF.Abs(v);
                            if (a > maxAbs) maxAbs = a;
                        }
                    }
                    break;
                }
                case AudioSampleFormat.Pcm16:
                {
                    short* s = (short*)ptr.ToPointer();
                    for (int ch = 0; ch < channels; ch++)
                    {
                        float a = MathF.Abs(s[baseIdx + ch] / 32768f);
                        if (a > maxAbs) maxAbs = a;
                    }
                    break;
                }
                case AudioSampleFormat.Pcm24:
                {
                    byte* b = (byte*)ptr.ToPointer();
                    for (int ch = 0; ch < channels; ch++)
                    {
                        int off = (baseIdx + ch) * 3;
                        int raw = b[off] | (b[off + 1] << 8) | ((sbyte)b[off + 2] << 16);
                        float a = MathF.Abs(raw / 8388608f);
                        if (a > maxAbs) maxAbs = a;
                    }
                    break;
                }
                case AudioSampleFormat.Pcm32:
                {
                    int* p = (int*)ptr.ToPointer();
                    for (int ch = 0; ch < channels; ch++)
                    {
                        float a = (float)Math.Abs(p[baseIdx + ch] / 2147483648.0);
                        if (a > maxAbs) maxAbs = a;
                    }
                    break;
                }
            }
            return maxAbs;
        }

        private static unsafe double ReadFrameMono(IntPtr ptr, int frameIndex, int channels, AudioSampleFormat format)
        {
            double sum = 0;
            int baseIdx = frameIndex * channels;
            switch (format)
            {
                case AudioSampleFormat.Float32:
                {
                    float* f = (float*)ptr.ToPointer();
                    for (int ch = 0; ch < channels; ch++)
                    {
                        float v = f[baseIdx + ch];
                        if (float.IsFinite(v)) sum += v;
                    }
                    break;
                }
                case AudioSampleFormat.Pcm16:
                {
                    short* s = (short*)ptr.ToPointer();
                    for (int ch = 0; ch < channels; ch++) sum += s[baseIdx + ch] / 32768.0;
                    break;
                }
                case AudioSampleFormat.Pcm24:
                {
                    byte* b = (byte*)ptr.ToPointer();
                    for (int ch = 0; ch < channels; ch++)
                    {
                        int off = (baseIdx + ch) * 3;
                        int raw = b[off] | (b[off + 1] << 8) | ((sbyte)b[off + 2] << 16);
                        sum += raw / 8388608.0;
                    }
                    break;
                }
                case AudioSampleFormat.Pcm32:
                {
                    int* p = (int*)ptr.ToPointer();
                    for (int ch = 0; ch < channels; ch++) sum += p[baseIdx + ch] / 2147483648.0;
                    break;
                }
            }
            return sum / channels;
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
                try { _pulseEvent.Dispose(); } catch { }
            }
        }
    }
}
