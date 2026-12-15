#if SONICROUTE_NATIVE_LOOPBACK
using System.Diagnostics;
using SonicRoute.Native.Audio;

namespace SonicRoute.AndroidAudio;

/// <summary>Process-loopback capture backed by the Native Audio library's generated COM activation path.</summary>
internal static class PcProcessLoopbackCapture
{
    internal const string CaptureSessionId = ProcessCaptureIdentity.SessionId;

    internal static async Task RunMtaCaptureLoopAsync(int processId, Stream destination, CancellationToken token,
        Action? onProcessExited, Action<int, int>? onPacketStreamed = null, Action? onStarted = null, bool excludeProcessTree = false)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var queue = new CapturedPcmQueue(CapturedPcm.SampleRate / 8);
        using var available = new SemaphoreSlim(0, 1);
        using var source = onProcessExited == null ? null : Process.GetProcessById(processId);
        void SourceExited(object? sender, EventArgs args)
        {
            try { onProcessExited!(); } catch { }
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (source != null)
        {
            source.Exited += SourceExited;
            source.EnableRaisingEvents = true;
        }
        var capture = Task.Factory.StartNew(() =>
        {
            bool ready = false;
            try
            {
                ProcessCapture.Run((uint)processId, new Guid(CaptureSessionId), stop.Token, packet =>
                {
                    if (queue.Write(packet) && available.CurrentCount == 0) available.Release();
                }, _ =>
                {
                    if (ready) return;
                    ready = true;
                    onStarted?.Invoke();
                }, excludeProcessTree);
            }
            finally { stop.Cancel(); }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            const int rate = CapturedPcm.SampleRate;
            long maxAge = Stopwatch.Frequency * 120 / 1000;
            while (!stop.IsCancellationRequested)
            {
                // A blocked socket or SRAP credit never holds the capture thread.
                // After a stall, favor the last few packets over replaying the backlog.
                queue.Trim(rate * 60 / 1000, Stopwatch.GetTimestamp() - maxAge);
                var packet = queue.Take();
                if (packet == null)
                {
                    await available.WaitAsync(stop.Token).ConfigureAwait(false);
                    continue;
                }
                try
                {
                    int offset = Math.Max(0, packet.Frames - rate * 40 / 1000) * CapturedPcm.FrameBytes;
                    ReadOnlyMemory<byte> bytes = packet.Bytes[offset..];
                    int sent = bytes.Length;
                    if (destination is SrapPcmOutput srap)
                        sent = await srap.WriteLiveAsync(bytes, packet.Timing.EarliestTime + maxAge, stop.Token).ConfigureAwait(false);
                    else
                        await destination.WriteAsync(bytes, stop.Token).ConfigureAwait(false);
                    if (sent != 0 && onPacketStreamed != null)
                        onPacketStreamed(sent, packet.Silent || !bytes.Span[..sent].ContainsAnyExcept((byte)0) ? 0 : sent);
                }
                finally { packet.Release(); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested) { }
        finally
        {
            stop.Cancel();
            if (source != null) source.Exited -= SourceExited;
            try { await capture.ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        token.ThrowIfCancellationRequested();
    }
}
#else
using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using SonicRoute.Native.Audio;

namespace SonicRoute.AndroidAudio;

internal static class PcProcessLoopbackCapture
{
    internal const string CaptureSessionId = ProcessCaptureIdentity.SessionId;
    private const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK = "VAD\\Process_Loopback";
    private const int PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE = 0;
    private const int PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE = 1;
    private const int AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1;
    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    private const ushort VT_BLOB = 65;

    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
    {
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AUDIOCLIENT_ACTIVATION_PARAMS
    {
        public int ActivationType;
        public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLOB
    {
        public uint cbSize;
        public IntPtr pBlobData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT_BLOB
    {
        public ushort vt;
        public ushort r1, r2, r3;
        public BLOB blob;
    }

    [StructLayout(LayoutKind.Sequential)]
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

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig]
        int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig]
        int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, ref WAVEFORMATEX pFormat, [In] ref Guid audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint numBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, ref WAVEFORMATEX pFormat, IntPtr ppClosestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid,
        IntPtr activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _gate = new();
        private bool _abandoned;
        private int _resultHr;
        private object? _result;

        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            object? result = null;
            int resultHr;
            try
            {
                int hr = activateOperation.GetActivateResult(out int activation, out result);
                resultHr = hr < 0 ? hr : activation;
            }
            catch (Exception error) { resultHr = error.HResult; }

            lock (_gate)
            {
                _resultHr = resultHr;
                if (_abandoned || resultHr < 0)
                {
                    if (result != null) Marshal.ReleaseComObject(result);
                }
                else _result = result;
            }
            _ready.TrySetResult(true);
            return 0;
        }

        internal IAudioClient Take(CancellationToken token)
        {
            if (!_ready.Task.Wait(5000, token))
                throw new TimeoutException("ActivateAudioInterfaceAsync timed out.");
            lock (_gate)
            {
                Marshal.ThrowExceptionForHR(_resultHr);
                var client = _result as IAudioClient ??
                    throw new COMException("Process loopback did not return IAudioClient.", unchecked((int)0x80004002));
                _result = null;
                return client;
            }
        }

        internal void Abandon()
        {
            lock (_gate)
            {
                _abandoned = true;
                if (_result != null) Marshal.ReleaseComObject(_result);
                _result = null;
            }
        }
    }

    public static Task RunMtaCaptureLoopAsync(int processId, Stream destination, CancellationToken token, Action? onProcessExited,
        Action<int, int>? onPacketStreamed = null, Action? onStarted = null, bool excludeProcessTree = false)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                CaptureLoopMta(processId, destination, token, onProcessExited, onPacketStreamed, onStarted, excludeProcessTree);
                tcs.TrySetResult(true);
            }
            catch (OperationCanceledException) { tcs.TrySetCanceled(token); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        })
        {
            IsBackground = true,
            Name = $"SonicRoute-ProcessAudio-{processId}"
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        return tcs.Task;
    }

    private static IAudioClient ActivateProcessLoopbackClient(int processId, CancellationToken token, bool excludeProcessTree)
    {
        token.ThrowIfCancellationRequested();
        ProcessLoopbackSupport.EnsureAvailable(excludeProcessTree);
        var actParams = new AUDIOCLIENT_ACTIVATION_PARAMS
        {
            ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
            ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
            {
                TargetProcessId = (uint)processId,
                ProcessLoopbackMode = excludeProcessTree ? PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE : PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
            }
        };
        int paramSize = Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>();
        IntPtr pBlob = Marshal.AllocCoTaskMem(paramSize);
        IntPtr pVar = Marshal.AllocCoTaskMem(Marshal.SizeOf<PROPVARIANT_BLOB>());
        try
        {
            Marshal.StructureToPtr(actParams, pBlob, false);
            var propVar = new PROPVARIANT_BLOB
            {
                vt = VT_BLOB,
                blob = new BLOB { cbSize = (uint)paramSize, pBlobData = pBlob }
            };
            Marshal.StructureToPtr(propVar, pVar, false);

            var handler = new CompletionHandler();
            Guid iid = IID_IAudioClient;
            IActivateAudioInterfaceAsyncOperation? op = null;
            try
            {
                Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK, ref iid, pVar, handler, out op));
                return handler.Take(token);
            }
            catch (Exception error) when (ProcessLoopbackSupport.IsUnsupported(error))
            {
                throw ProcessLoopbackSupport.ReportUnavailable(error, excludeProcessTree);
            }
            finally
            {
                handler.Abandon();
                if (op != null) Marshal.ReleaseComObject(op);
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(pVar);
            Marshal.FreeCoTaskMem(pBlob);
        }
    }

    private static IAudioClient InitializeCaptureClient(int processId, CancellationToken token,
        AutoResetEvent sampleEvent, out bool useEventCallback, out bool floatSamples, bool excludeProcessTree)
    {
        useEventCallback = true;
        floatSamples = true;
        var client = TryInitialize(events: true, useFloat: true, out int hr);
        if (client == null && ProcessLoopbackSupport.IsFormatRejection(hr))
        {
            client = TryInitialize(events: true, useFloat: false, out hr);
            floatSamples = false;
        }
        if (client == null)
        {
            useEventCallback = false;
            floatSamples = true;
            client = TryInitialize(events: false, useFloat: true, out hr);
            if (client == null && ProcessLoopbackSupport.IsFormatRejection(hr))
            {
                client = TryInitialize(events: false, useFloat: false, out hr);
                floatSamples = false;
            }
        }
        Marshal.ThrowExceptionForHR(hr);
        return client!;

        IAudioClient? TryInitialize(bool events, bool useFloat, out int result)
        {
            var format = new WAVEFORMATEX
            {
                wFormatTag = useFloat ? (ushort)3 : (ushort)1,
                nChannels = 2,
                nSamplesPerSec = 48000,
                wBitsPerSample = useFloat ? (ushort)32 : (ushort)16,
                nBlockAlign = useFloat ? (ushort)8 : (ushort)4,
                nAvgBytesPerSec = useFloat ? 48000u * 8 : 48000u * 4
            };
            var session = new Guid(CaptureSessionId);
            var candidate = ActivateProcessLoopbackClient(processId, token, excludeProcessTree);
            result = -1;
            try
            {
                uint flags = AUDCLNT_STREAMFLAGS_LOOPBACK | (events ? AUDCLNT_STREAMFLAGS_EVENTCALLBACK : 0u);
                result = candidate.Initialize(0, flags, 200_000, 0, ref format, ref session);
                if (result >= 0 && events) result = candidate.SetEventHandle(sampleEvent.SafeWaitHandle.DangerousGetHandle());
                return result >= 0 ? candidate : null;
            }
            finally { if (result < 0) Marshal.ReleaseComObject(candidate); }
        }
    }

    private static void CaptureLoopMta(int processId, Stream destination, CancellationToken token, Action? onProcessExited,
        Action<int, int>? onPacketStreamed, Action? onStarted, bool excludeProcessTree)
    {
        IAudioClient? client = null;
        IAudioCaptureClient? capture = null;
        using var sampleEvent = new AutoResetEvent(false);
        try
        {
            client = InitializeCaptureClient(processId, token, sampleEvent, out bool useEventCallback, out bool floatSamples, excludeProcessTree);
            Guid iidCapture = IID_IAudioCaptureClient;
            int hrService = client.GetService(ref iidCapture, out object capObj);
            if (hrService < 0 || capObj == null) Marshal.ThrowExceptionForHR(hrService < 0 ? hrService : -1);
            capture = (IAudioCaptureClient)capObj!;

            int hrStart = client.Start();
            if (hrStart < 0) Marshal.ThrowExceptionForHR(hrStart);
            onStarted?.Invoke();

            byte[] pcmBuffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                long lastAliveCheck = Stopwatch.GetTimestamp();
                bool verified = false;
                // Local mirrors cancel the token from Process.Exited. An idle event-capable capture can sleep until audio or cancellation.
                int eventWait = onProcessExited == null ? Timeout.Infinite : 50;
                WaitHandle[] waits = [token.WaitHandle, sampleEvent];

                while (!token.IsCancellationRequested)
                {
                    if (useEventCallback)
                        WaitHandle.WaitAny(waits, eventWait);
                    else if (token.WaitHandle.WaitOne(10))
                        break;

                    while (!token.IsCancellationRequested)
                    {
                        Marshal.ThrowExceptionForHR(capture!.GetNextPacketSize(out uint packetFrames));
                        if (packetFrames == 0) break;
                        int hrBuf = capture.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _);
                        Marshal.ThrowExceptionForHR(hrBuf);
                        if (hrBuf == 0x08890001) break;
                        byte[]? oversized = null;
                        try
                        {
                            if (numFrames > 48_000) throw new InvalidDataException("Unexpected process capture packet larger than one second.");
                            int byteCount = (int)numFrames * 4;
                            bool silent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
                            byte[] workBuffer = pcmBuffer;
                            if (byteCount > 0)
                            {
                                int inputBytes = floatSamples && !silent ? byteCount * 2 : byteCount;
                                if (inputBytes > pcmBuffer.Length)
                                {
                                    oversized = ArrayPool<byte>.Shared.Rent(inputBytes);
                                    workBuffer = oversized;
                                }
                                if (silent) Array.Clear(workBuffer, 0, byteCount);
                                else
                                {
                                    if (dataPtr == IntPtr.Zero) throw new InvalidDataException("A process capture packet has no PCM buffer.");
                                    Marshal.Copy(dataPtr, workBuffer, 0, inputBytes);
                                    // PCM16 fits in the front of the buffer, behind the float samples already read.
                                    if (floatSamples)
                                        ProcessLoopbackSupport.FloatToPcm16(MemoryMarshal.Cast<byte, float>(workBuffer.AsSpan(0, inputBytes)),
                                            MemoryMarshal.Cast<byte, short>(workBuffer.AsSpan(0, byteCount)));
                                    else
                                    {
                                        // Suppress +/-1 LSB TPDF dither injected by 16-bit process loopback on silence.
                                        var pcm16 = MemoryMarshal.Cast<byte, short>(workBuffer.AsSpan(0, byteCount));
                                        bool onlyDither = true;
                                        for (int i = 0; i < pcm16.Length; i++)
                                        {
                                            if (pcm16[i] < -1 || pcm16[i] > 1) { onlyDither = false; break; }
                                        }
                                        if (onlyDither)
                                        {
                                            Array.Clear(workBuffer, 0, byteCount);
                                            silent = true;
                                        }
                                    }
                                }
                            }
                            uint acquired = numFrames;
                            numFrames = 0;
                            Marshal.ThrowExceptionForHR(capture.ReleaseBuffer(acquired));
                            if (byteCount > 0)
                            {
                                if (!verified)
                                {
                                    verified = true;
                                    ProcessLoopbackSupport.ConfirmPcm(excludeProcessTree);
                                }
                                destination.Write(workBuffer, 0, byteCount);
                                if (onPacketStreamed != null)
                                {
                                    int nonSilent = 0;
                                    if (!silent)
                                    {
                                        for (int i = 0; i < byteCount; i++)
                                        {
                                            if (workBuffer[i] != 0) { nonSilent = byteCount; break; }
                                        }
                                    }
                                    onPacketStreamed(byteCount, nonSilent);
                                }
                            }
                        }
                        finally
                        {
                            if (numFrames > 0)
                                capture.ReleaseBuffer(numFrames);
                            if (oversized != null)
                                ArrayPool<byte>.Shared.Return(oversized);
                        }
                    }

                    if (onProcessExited != null && Stopwatch.GetTimestamp() - lastAliveCheck >= 2 * Stopwatch.Frequency)
                    {
                        lastAliveCheck = Stopwatch.GetTimestamp();
                        if (!IsProcessAlive(processId))
                        {
                            try { onProcessExited(); } catch { }
                            break;
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(pcmBuffer);
            }
        }
        catch (Exception error) when (error is not PlatformNotSupportedException && ProcessLoopbackSupport.IsUnsupported(error))
        {
            throw ProcessLoopbackSupport.ReportUnavailable(error, excludeProcessTree);
        }
        finally
        {
            if (client != null)
            {
                try { client.Stop(); } catch { }
            }
            if (capture != null) Marshal.ReleaseComObject(capture);
            if (client != null) Marshal.ReleaseComObject(client);
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch { return true; }
    }
}
#endif
