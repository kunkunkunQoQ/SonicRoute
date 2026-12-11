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

                // Separate audio session per worker. Do not persist the fixture's volume.
                Guid sessionGuid = Guid.NewGuid();
                extraFlags |= 0x00080000; // AUDCLNT_STREAMFLAGS_NOPERSIST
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

                    long paddingQpc = Stopwatch.GetTimestamp();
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
                            playoutQpc = paddingQpc + (long)Math.Round(padding * qpcTicksPerFrame);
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
    /// whose candidate onset is followed by a confirmed 1 kHz tone in contiguous, timestamped frames.
    /// </summary>
    public sealed class LoopbackPulseDetector : IDisposable
    {
        private readonly string _endpointId;
        private readonly float _threshold;
        private readonly CancellationTokenSource _cts = new();
        private sealed record Observation(long Since, TaskCompletionSource<long?> Result);
        private Observation? _observation;
        public int? SampleRate { get; private set; }
        private readonly Thread _thread;
        private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private float _peakObserved;
        private int _rejectedTimestampPackets;
        private int _disposed;

        public string EndpointId => _endpointId;
        public string? InitError { get; private set; }
        public float PeakObserved => Volatile.Read(ref _peakObserved);
        public int RejectedTimestampPackets => Volatile.Read(ref _rejectedTimestampPackets);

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
        }

        public void Arm(long minQpc)
        {
            Volatile.Write(ref _peakObserved, 0f);
            var observation = new Observation(minQpc, new(TaskCreationOptions.RunContinuationsAsynchronously));
            Interlocked.Exchange(ref _observation, observation)?.Result.TrySetResult(null);
        }

        public void Disarm() => Interlocked.Exchange(ref _observation, null)?.Result.TrySetResult(null);

        public async Task<long?> WaitForPulseAsync(int timeoutMs, CancellationToken token)
        {
            var active = Volatile.Read(ref _observation);
            if (active == null) return null;
            try { return await active.Result.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), token).ConfigureAwait(false); }
            catch (TimeoutException) { return null; }
        }

        private void CaptureLoop(CancellationToken token)
        {
            int hr = CoInitializeEx(IntPtr.Zero, 0); // MTA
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

                Guid session = Guid.Empty;
                SampleRate = (int)parsed.SampleRate;
                Marshal.ThrowExceptionForHR(client.Initialize(AUDCLNT_SHAREMODE_SHARED,
                    AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK, 1_000_000, 0, formatPtr, ref session));
                Marshal.ThrowExceptionForHR(client.SetEventHandle(ready.SafeWaitHandle.DangerousGetHandle()));
                using var wake = token.Register(() => ready.Set());

                Guid iidCap = IID_IAudioCaptureClient;
                Marshal.ThrowExceptionForHR(client.GetService(ref iidCap, out var capObj));
                capture = (IAudioCaptureClient)capObj;
                Marshal.ThrowExceptionForHR(client.Start());
                _ready.TrySetResult(true);

                double qpcTicksPerFrame = (double)Stopwatch.Frequency / parsed.SampleRate;

                var verifier = new PulseToneVerifier((int)parsed.SampleRate, Stopwatch.Frequency, _threshold);
                Observation? verifierArm = null;

                while (!token.IsCancellationRequested)
                {
                    ready.WaitOne();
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
                            var observation = Volatile.Read(ref _observation);
                            long armed = observation?.Since ?? long.MaxValue;
                            if (!ReferenceEquals(verifierArm, observation))
                            {
                                verifier.BreakContinuity();
                                verifierArm = observation;
                            }

                            if (observation != null && !observation.Result.Task.IsCompleted)
                            {
                                if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || numFrames == 0 || data == IntPtr.Zero)
                                {
                                    verifier.BreakContinuity();
                                }
                                else if (!TryGetPacketStartQpc(flags, qpcPosition100ns, nowQpc, Stopwatch.Frequency, out long packetStartQpc))
                                {
                                    Interlocked.Increment(ref _rejectedTimestampPackets);
                                    verifier.BreakContinuity();
                                }
                                else
                                {
                                    verifier.BeginPacket(devicePosition, numFrames, packetStartQpc);
                                    int startFrame = packetStartQpc < armed
                                        ? (int)Math.Clamp(Math.Ceiling((armed - packetStartQpc) / qpcTicksPerFrame), 0, (int)numFrames)
                                        : 0;
                                    long? verifiedOnset = ScanPacket(data, numFrames, startFrame, packetStartQpc, qpcTicksPerFrame, parsed,
                                        verifier, out float peak);
                                    if (peak > Volatile.Read(ref _peakObserved))
                                        Volatile.Write(ref _peakObserved, peak);
                                    // Completion belongs to this arm only, even if the next attempt already began.
                                    if (verifiedOnset is long arrivalQpc && arrivalQpc >= armed)
                                        observation.Result.TrySetResult(arrivalQpc);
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

        // GetBuffer reports the first frame's QPC in 100 ns units, not Stopwatch ticks.
        internal static bool TryGetPacketStartQpc(uint flags, ulong position100ns, long nowQpc, long frequency, out long packetStartQpc)
        {
            packetStartQpc = 0;
            if ((flags & (AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR | AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY)) != 0
                || position100ns == 0 || nowQpc <= 0 || frequency <= 0)
                return false;

            double converted = position100ns * (frequency / 10_000_000.0);
            if (converted <= 0 || converted > (double)nowQpc + 1 || ((double)nowQpc - converted) > frequency || converted >= long.MaxValue)
                return false;

            packetStartQpc = (long)Math.Round(converted);
            return packetStartQpc > 0;
        }

        private static unsafe long? ScanPacket(
            IntPtr ptr, uint frames, int startFrame, long packetStartQpc, double ticksPerFrame,
            ParsedWaveFormat fmt, PulseToneVerifier verifier, out float peak)
        {
            peak = 0;
            for (int frame = startFrame; frame < (int)frames; frame++)
            {
                float framePeak = ReadFrameMaxAbs(ptr, frame, fmt.Channels, fmt.SampleFormat);
                peak = Math.Max(peak, framePeak);
                if (!verifier.HasCandidate && framePeak < verifier.Threshold)
                    continue;

                double mono = ReadFrameMono(ptr, frame, fmt.Channels, fmt.SampleFormat);
                long frameQpc = packetStartQpc + (long)Math.Round(frame * ticksPerFrame);
                if (verifier.PushFrame(mono, framePeak, frameQpc) is long onset)
                    return onset;
            }
            return null;
        }

        /// <summary>
        /// Two consecutive 2 ms windows must each contain 1 kHz energy. No packet-tail fallback:
        /// retain a pending candidate only across adjacent device frames with consistent QPC.
        /// This is a tone detector, not a unique watermark or an acoustic timestamp.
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
                _continuityTolerance = Math.Max(_ticksPerFrame * 2, stopwatchFrequency * 0.0005);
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
                // Require sustained amplitude as well as tone concentration; a click plus faint ambient 1 kHz is not enough.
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
                Disarm();
            }
        }
    }
}
