using System.Buffers;
using System.Net.Security;
using System.Text.Json;
using System.Threading.Channels;

namespace SonicRoute.AndroidAudio;

internal sealed partial class SrapSession
{
    private readonly object screenLock = new();
    private SrapScreenViewer? screen;
    internal string? ScreenGrant => Capabilities.Entries.TryGetValue("display.mirror", out var cap) &&
        cap is { State: "available", Scope: "one_projection" } && cap.Limits?.GetValueOrDefault("codec") == "h264"
        ? cap.Limits.GetValueOrDefault("grant") : null;

    internal async Task ViewScreenAsync(string title, CancellationToken cancel, AndroidDevice? device = null,
        MirrorControlLabels? labels = null, AndroidStreamSettings? streaming = null)
    {
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            Token.ThrowIfCancellationRequested();
            SrapScreenViewer viewer;
            bool created, retiring;
            lock (screenLock)
            {
                var grant = ScreenGrant ?? throw new SrapException("permission_required");
                created = screen == null;
                if (created)
                {
                    string deviceKey = device == null ? "app:" + PeerFingerprint : AndroidDeviceIdentity.Key(device);
                    screen = new SrapScreenViewer(this, title, grant, deviceKey, labels ?? new MirrorControlLabels(), streaming);
                    screen.Start(finished => { lock (screenLock) { if (ReferenceEquals(screen, finished)) screen = null; } });
                }
                viewer = screen!;
                retiring = !created && !viewer.HasGrant(grant);
            }
            if (retiring)
            {
                viewer.Cancel();
                if (await viewer.Closed.WaitAsync(cancel).ConfigureAwait(false) is { } error) throw error;
                continue;
            }
            if (!created) await viewer.ActivateWhenReadyAsync(cancel).ConfigureAwait(false);
            else
                try { await viewer.Ready.WaitAsync(cancel).ConfigureAwait(false); }
                catch (OperationCanceledException) { viewer.Cancel(); throw; }
            return;
        }
    }

    internal (long Frames, int Width, int Height) ScreenPresentation
    {
        get { lock (screenLock) return screen?.HasGrant(ScreenGrant) == true ? screen.Presentation : default; }
    }
    internal Task? ActivateOpenScreenAsync(CancellationToken cancel)
    {
        SrapScreenViewer? viewer;
        lock (screenLock) viewer = screen?.HasGrant(ScreenGrant) == true ? screen : null;
        return viewer?.ActivateWhenReadyAsync(cancel);
    }
    internal async Task CloseScreenAsync(CancellationToken cancel)
    {
        SrapScreenViewer? viewer;
        lock (screenLock) viewer = screen;
        if (viewer == null) return;
        viewer.Cancel();
        if (await viewer.Closed.WaitAsync(cancel).ConfigureAwait(false) is { } error) throw error;
    }
}

/// <summary>
/// ADB ControlQueue-parity FIFO input queue for SRAP input_v1/input_v2 binary frames.
///
/// Key feel invariants (matching InProcessVirtualDisplayClient.ControlQueue):
/// 1. Strict FIFO ordering — UP never overtakes an unsent MOVE, and UP NEVER deletes a pending TOUCH_MOVE
///    (preserving final swipe/fling velocity for Android VelocityTracker).
/// 2. The first TOUCH_MOVE immediately after TOUCH_DOWN is never coalesced so drags cross Android touch slop instantly.
/// 3. Consecutive unsent TOUCH_MOVE / TOUCH_HOVER_MOVE samples for the same pointer overwrite coordinates in-place
///    at the FIFO tail (zero Wi-Fi lag buildup under high-DPI mice).
/// 4. Pending TOUCH_HOVER_MOVE is discarded when a button transition arrives.
/// 5. Under input_v2, PumpAsync packs queued bursts (e.g. final MOVE + UP) into a single OP_BATCH SRAP DATA frame.
/// </summary>
internal sealed class SrapInputQueue : IDisposable
{
    private const int MaxQueuedItems = 256;
    private const int MaxBatchPayloadBytes = 3800;

    private sealed class PendingMotion(byte[] data, byte action, byte pointerId)
    {
        public byte[]? Data = data;
        public readonly byte Action = action;
        public readonly byte PointerId = pointerId;
    }

    private readonly record struct QueueItem(byte[]? Data, PendingMotion? Motion);

    private readonly object gate = new();
    private readonly Queue<QueueItem> queue = new();
    private readonly PendingMotion?[] tailMotion = new PendingMotion?[SrapInputProtocol.MaxPointers];
    private readonly bool[] keepNextMove = new bool[SrapInputProtocol.MaxPointers];
    private readonly SemaphoreSlim signal = new(0, 1);
    private bool closed;

    internal void Enqueue(byte[] payload)
    {
        if (payload.Length < 2) return;
        byte ver = payload[0];
        byte op = payload[1];
        bool isTouch = op == SrapInputProtocol.OpTouch
            && ((ver == SrapInputProtocol.ProtocolVersion && payload.Length == 12)
                || (ver == SrapInputProtocol.ProtocolVersionV2 && payload.Length == 15));

        lock (gate)
        {
            if (closed) return;

            if (isTouch)
            {
                byte action = payload[2];
                byte ptr = payload[3];
                if (ptr >= SrapInputProtocol.MaxPointers) return;

                bool isMove = action == SrapInputProtocol.TouchMove;
                bool isHover = action == SrapInputProtocol.TouchHoverMove;
                bool isButton = action is SrapInputProtocol.TouchDown or SrapInputProtocol.TouchUp;

                bool canMerge = isHover || (isMove && !keepNextMove[ptr]);
                if (isButton || isMove)
                    keepNextMove[ptr] = action == SrapInputProtocol.TouchDown;

                var existing = tailMotion[ptr];
                if (canMerge)
                {
                    if (existing?.Data is { } existingBytes
                        && existing.Action == action
                        && existingBytes.Length == payload.Length
                        && existingBytes[0] == ver
                        && payload.AsSpan(10).SequenceEqual(existingBytes.AsSpan(10)))
                    {
                        // Overwrite normX, normY, pressure in place at FIFO tail
                        payload.AsSpan(4, 6).CopyTo(existingBytes.AsSpan(4, 6));
                        return;
                    }
                    var motion = new PendingMotion(payload, action, ptr);
                    tailMotion[ptr] = motion;
                    EnqueueLocked(new QueueItem(null, motion));
                    return;
                }

                // Button transitions drop redundant pending hover, NEVER an active TOUCH_MOVE
                if (isButton && existing is { Action: SrapInputProtocol.TouchHoverMove })
                    existing.Data = null;

                tailMotion[ptr] = null;
                EnqueueLocked(new QueueItem(payload, null));
                return;
            }

            if (op == SrapInputProtocol.OpPointerReset)
            {
                Array.Clear(tailMotion);
                Array.Clear(keepNextMove);
            }
            else
            {
                // Preserve strict ordering relative to non-touch commands (scroll, keys, pinch, nav)
                Array.Clear(tailMotion);
            }
            EnqueueLocked(new QueueItem(payload, null));
        }
    }

    private void EnqueueLocked(QueueItem item)
    {
        if (queue.Count >= MaxQueuedItems) return;
        queue.Enqueue(item);
        if (signal.CurrentCount == 0)
        {
            try { signal.Release(); } catch (SemaphoreFullException) { }
        }
    }

    internal async Task PumpAsync(Func<byte[], CancellationToken, Task> send, bool useV2Batch, CancellationToken cancel)
    {
        var batch = new List<byte[]>(16);
        while (!cancel.IsCancellationRequested)
        {
            await signal.WaitAsync(cancel).ConfigureAwait(false);
            while (!cancel.IsCancellationRequested)
            {
                batch.Clear();
                int batchBytes = 3;
                lock (gate)
                {
                    if (closed) return;
                    while (queue.Count > 0 && batch.Count < 16)
                    {
                        var peek = queue.Peek();
                        int nextLen = peek.Motion != null ? (peek.Motion.Data?.Length ?? 0) : (peek.Data?.Length ?? 0);
                        if (batch.Count > 0 && batchBytes + 2 + nextLen > MaxBatchPayloadBytes) break;

                        var item = queue.Dequeue();
                        byte[]? data = item.Data;
                        if (item.Motion is { } m)
                        {
                            if (ReferenceEquals(tailMotion[m.PointerId], m)) tailMotion[m.PointerId] = null;
                            data = m.Data;
                        }
                        if (data == null) continue;
                        batch.Add(data);
                        batchBytes += 2 + data.Length;
                    }
                }
                if (batch.Count == 0) break;
                if (batch.Count == 1)
                {
                    await send(batch[0], cancel).ConfigureAwait(false);
                }
                else if (useV2Batch)
                {
                    await send(SrapInputProtocol.EncodeBatch(batch), cancel).ConfigureAwait(false);
                }
                else
                {
                    for (int i = 0; i < batch.Count; i++)
                        await send(batch[i], cancel).ConfigureAwait(false);
                }
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            queue.Clear();
            Array.Clear(tailMotion);
            Array.Clear(keepNextMove);
        }
        signal.Dispose();
    }
}

/// <summary>
/// MediaProjection mirror viewer supporting:
/// - media_v2: ADB-parity same-port dedicated mTLS binary video channel (zero JSON, zero HoL blocking, Wi-Fi ABR)
/// - credit_v1 / pull_v1: backward-compatible fallback flows
/// - Optional HEVC (H.265) decoding, SkipCorruptFrames + on-demand display.sync recovery, ScrcpyPacketMerger
/// - SRAP input_v2 / input_v1 remote control (Privileged Shizuku/DirectRoot + Accessibility) with touch/mouse & raw-key toggles
/// </summary>
internal sealed class SrapScreenViewer(
    SrapSession session,
    string title,
    string grant,
    string deviceKey,
    MirrorControlLabels labels,
    AndroidStreamSettings? userStreaming = null)
{
    internal static Action<string, Exception>? DiagnosticSink;
    private readonly record struct PushedFrame(long Seq, byte[] Buffer, int Length, bool Pooled, long PtsUs, bool Config, bool Key);

    private readonly CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
    private readonly TaskCompletionSource firstFrame = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception?> closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object inputLock = new();
    private readonly Dictionary<ulong, byte> touchSlotMap = new();
    private string? cancelReason;

    private NativeVideoWindow? window;
    private long presented;
    private uint displayStreamId;
    private uint activeInputStreamId;
    private string? activeInputEngine;
    private bool activeInputV2;
    private bool inputPausedLocally;
    private bool inputPausedByPhone;
    private bool inputOpening;
    private bool mouseHoverMode;
    private bool rawKeyMode;
    private bool a11yKeyNoticeShown;
    private string? transientNotice;
    private SrapInputQueue? inputQueue;
    private CancellationTokenSource? inputPumpCts;
    private long lastSyncRequestTick;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);

    internal Task Ready => firstFrame.Task;
    internal Task<Exception?> Closed => closed.Task;
    internal bool HasGrant(string? current) => current == grant && !stop.IsCancellationRequested;
    internal (long Frames, int Width, int Height) Presentation =>
        (Interlocked.Read(ref presented), window?.ContentWidth ?? 0, window?.ContentHeight ?? 0);
    internal void Activate() { if (Ready.IsCompletedSuccessfully) Volatile.Read(ref window)?.Activate(); }
    internal async Task ActivateWhenReadyAsync(CancellationToken cancel)
    {
        await Ready.WaitAsync(cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (!HasGrant(session.ScreenGrant)) throw new SrapException("permission_lost");
        Activate();
    }
    internal void Cancel() => CancelWithReason(null);
    private void CancelWithReason(string? reason)
    {
        if (reason != null) Interlocked.CompareExchange(ref cancelReason, reason, null);
        try { stop.Cancel(); } catch (ObjectDisposedException) { }
    }
    internal void Start(Action<SrapScreenViewer> finished) => _ = Task.Run(() => RunAsync(finished));

    private async Task RunAsync(Action<SrapScreenViewer> finished)
    {
        uint id = 0;
        IDisposable? receiver = null;
        SslStream? mediaStream = null;
        D3D11VideoSurfaceRenderer? renderer = null;
        MediaFoundationH264Decoder? decoder = null;
        Exception? stopError = null;
        int remoteEnded = 0;
        var assembler = new ScreenFrameAssembler();
        var frameChannel = Channel.CreateUnbounded<PushedFrame>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        bool useMediaV2 = session.SupportsMirrorMediaV2;
        bool useCreditFlow = !useMediaV2 && session.SupportsMirrorCreditFlow;
        string activeFlow = useMediaV2 ? "media_v2" : useCreditFlow ? "credit_v1" : "pull_v1";
        string stage = "init";
        long creditTarget = 0;
        long creditSent = 0;
        int creditPumping = 0;

        void GrantChanged()
        {
            if (session.ScreenGrant != grant)
            {
                CancelWithReason($"grant_changed:{grant}->{session.ScreenGrant ?? "none"}");
                return;
            }
            if (Volatile.Read(ref displayStreamId) != 0)
            {
                ReconcileRemoteInput();
                RefreshMirrorUi();
            }
        }

        void OnStreamEvent(JsonElement body)
        {
            string? name = SrapClient.Text(body, "name");
            if (name == "stream.canceled")
            {
                if (body.TryGetProperty("streamId", out var value) && value.TryGetUInt32(out uint ended) && ended != 0)
                {
                    if (ended == Volatile.Read(ref id))
                    {
                        Interlocked.Exchange(ref remoteEnded, 1);
                        CancelWithReason("remote_stream_canceled:" + (SrapClient.Text(body, "error") ?? "unknown"));
                    }
                    else if (ended == Volatile.Read(ref activeInputStreamId))
                    {
                        DetachRemoteInput(sendClose: false, notice: null);
                        RefreshMirrorUi();
                    }
                }
                return;
            }
            if (useCreditFlow && name == "display.frame")
            {
                if (body.TryGetProperty("streamId", out var sidEl) && sidEl.TryGetUInt32(out uint evSid) && evSid == Volatile.Read(ref id))
                {
                    try
                    {
                        long fSeq = Number(body, "seq");
                        long fSize = Number(body, "size");
                        long fPts = Number(body, "ptsUs");
                        bool fCfg = Flag(body, "config");
                        bool fKey = Flag(body, "key");
                        if (fSize is < 1 or > ScreenFrameAssembler.MaxFrame || fPts < 0 || fPts > long.MaxValue / 10)
                            throw Invalid();
                        byte[] rented = assembler.CompletePooledAndBeginNext((int)fSize);
                        if (!frameChannel.Writer.TryWrite(new PushedFrame(fSeq, rented, (int)fSize, true, fPts, fCfg, fKey)))
                            ArrayPool<byte>.Shared.Return(rented);
                    }
                    catch (SrapException err)
                    {
                        frameChannel.Writer.TryComplete(err);
                        CancelWithReason("frame_assemble:" + err.Code);
                    }
                }
                return;
            }
            if (name == "display.input.state")
            {
                HandleRemoteInputStateEvent(body);
                return;
            }
        }

        void EnqueueCreditAck(uint streamId, long consumed, CancellationToken ct)
        {
            long prev;
            do
            {
                prev = Interlocked.Read(ref creditTarget);
                if (consumed <= prev) return;
            } while (Interlocked.CompareExchange(ref creditTarget, consumed, prev) != prev);
            if (Interlocked.CompareExchange(ref creditPumping, 1, 0) != 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        long target = Interlocked.Read(ref creditTarget);
                        if (target <= Interlocked.Read(ref creditSent))
                        {
                            Interlocked.Exchange(ref creditPumping, 0);
                            if (Interlocked.Read(ref creditTarget) > Interlocked.Read(ref creditSent)
                                && Interlocked.CompareExchange(ref creditPumping, 1, 0) == 0)
                                continue;
                            return;
                        }
                        await session.AckDisplayCreditAsync(streamId, target, ct).ConfigureAwait(false);
                        Interlocked.Exchange(ref creditSent, target);
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or SrapException or ObjectDisposedException)
                {
                    DiagnosticSink?.Invoke("SrapScreen.CreditAck", new IOException($"flow=credit_v1 target={Interlocked.Read(ref creditTarget)} err={ex.GetType().Name}:{(ex as SrapException)?.Code ?? ex.Message}"));
                }
                finally
                {
                    Interlocked.Exchange(ref creditPumping, 0);
                }
            });
        }

        void TryRequestSyncFrame()
        {
            uint sid = Volatile.Read(ref displayStreamId);
            if (sid == 0 || !session.SupportsMirrorSync || stop.IsCancellationRequested) return;
            long now = Environment.TickCount64;
            long prev = Volatile.Read(ref lastSyncRequestTick);
            if (now - prev < 250 || Interlocked.CompareExchange(ref lastSyncRequestTick, now, prev) != prev) return;
            _ = Task.Run(async () =>
            {
                try { await session.RequestDisplaySyncAsync(sid, stop.Token).ConfigureAwait(false); }
                catch { }
            });
        }

        session.CapabilitiesChanged += GrantChanged;
        session.StreamEvent += OnStreamEvent;
        try
        {
            var token = stop.Token;
            stop.CancelAfter(TimeSpan.FromSeconds(20));
            GrantChanged();

            // Resolve streaming preferences: respect user per-device overrides if present, else optimal 1080p/60fps/6Mbps/ABR preset.
            var normStream = userStreaming?.Normalize();
            bool wantHevc = normStream?.VideoDecoder == AndroidStreamSettings.WindowsHevcDecoder
                && MediaFoundationH264Decoder.SupportsHevc
                && session.SupportsMirrorHevc;
            int requestedFps = Math.Clamp(normStream?.MaxFps ?? 60, 15, session.MirrorFpsMax);
            int requestedBitRate = Math.Clamp(normStream?.VideoBitRate ?? 6_000_000, 500_000, 25_000_000);
            int requestedMaxSide = Math.Clamp(session.MirrorMaxSide, 1280, 1920);

            stage = "display.start";
            var startParams = new System.Text.Json.Nodes.JsonObject
            {
                ["codec"] = wantHevc ? "h265" : "h264"
            };
            if (useMediaV2)
            {
                startParams["flow"] = "media_v2";
                startParams["maxFps"] = requestedFps;
                startParams["bitRate"] = requestedBitRate;
                startParams["maxSide"] = requestedMaxSide;
                if (session.SupportsMirrorAbr) startParams["abr"] = true;
            }
            else if (useCreditFlow)
            {
                startParams["flow"] = "credit_v1";
                startParams["maxFps"] = Math.Min(requestedFps, session.MirrorFpsMax);
                startParams["bitRate"] = Math.Min(requestedBitRate, 12_000_000);
                startParams["credit"] = 4;
                if (session.MirrorMaxSide > 1280) startParams["maxSide"] = requestedMaxSide;
                if (session.SupportsMirrorAbr) startParams["abr"] = true;
            }
            var opened = await session.RequestAsync("display.start", "display.mirror", startParams, token).ConfigureAwait(false);
            long streamId = Number(opened, "streamId");
            if (streamId is < 2 or > uint.MaxValue || (streamId & 1) != 0) throw Invalid();
            string negotiatedFlow = SrapClient.Text(opened, "flow") ?? "pull_v1";
            useMediaV2 = useMediaV2 && negotiatedFlow == "media_v2";
            useCreditFlow = !useMediaV2 && useCreditFlow && negotiatedFlow == "credit_v1";
            activeFlow = useMediaV2 ? "media_v2" : useCreditFlow ? "credit_v1" : "pull_v1";

            string negotiatedCodec = SrapClient.Text(opened, "codec") ?? "h264";
            if (negotiatedCodec is not ("h264" or "h265")) throw Invalid();
            bool hevc = negotiatedCodec == "h265";
            uint codecFourCc = hevc ? ScrcpyVideoStreamHeader.CodecH265 : ScrcpyVideoStreamHeader.CodecH264;

            if (!useMediaV2)
            {
                if (useCreditFlow) assembler.Begin();
                receiver = session.ExpectData((uint)streamId, chunk =>
                {
                    if (stop.IsCancellationRequested) return;
                    try { assembler.Append(chunk); }
                    catch (SrapException error)
                    {
                        firstFrame.TrySetException(error);
                        frameChannel.Writer.TryComplete(error);
                        CancelWithReason("data_append:" + error.Code);
                    }
                });
            }
            Volatile.Write(ref id, (uint)streamId);
            Volatile.Write(ref displayStreamId, (uint)streamId);

            long width = Number(opened, "width"), height = Number(opened, "height");
            if (width is < 16 or > 2560 || height is < 16 or > 2560 || (width | height) % 2 != 0) throw Invalid();

            stage = "create_window";
            var (w, h) = MirrorAspectMath.FitAspect((int)width, (int)height, 1120, 800);
            var view = new NativeVideoWindow(title, isMirrorMode: true, preferText: true,
                iconPng: WicIconLoader.LoadDefaultPhoneIconPng(), x: 100, y: 80, w, h,
                appUserModelId: InProcessVirtualDisplayClient.BuildWindowAppUserModelId(deviceKey, AndroidApp.DeviceAudioPackage),
                acceptsGamepad: false, windowModes: true, mirrorControlBar: true, controlLabels: labels);
            Volatile.Write(ref window, view);
            view.UpdateContentSize((int)width, (int)height);
            view.CloseRequested += () => CancelWithReason("user_closed");
            WireWindowInputEvents(view);
            nint handle = await view.CreateAsync(token).ConfigureAwait(false);
            stage = "create_renderer";
            renderer = new D3D11VideoSurfaceRenderer(view.VideoSurfaceHandle, view.VideoClientWidth, view.VideoClientHeight, isMirrorMode: true);
            view.ClientSizeChanged += renderer.Resize;
            stage = "create_decoder";
            string? decoderPref = !hevc && normStream?.VideoDecoder == AndroidStreamSettings.WindowsHevcDecoder
                ? null : normStream?.VideoDecoder;
            decoder = new MediaFoundationH264Decoder(renderer.DeviceHandle, (int)width, (int)height, decoderPref, codecFourCc)
            {
                SkipCorruptFrames = true
            };
            decoder.CorruptFrameSkipped += TryRequestSyncFrame;

            int ready = 0;
            void ConfirmVisibleFrame()
            {
                if (!renderer.VideoPresentSucceeded || Interlocked.Read(ref presented) == 0 || stop.IsCancellationRequested ||
                    !IsWindowVisible(view.WindowHandle) || Interlocked.CompareExchange(ref ready, 1, 0) != 0) return;
                stop.CancelAfter(Timeout.InfiniteTimeSpan);
                firstFrame.TrySetResult();
                ReconcileRemoteInput();
                RefreshMirrorUi();
            }
            view.PaintRequested += () => { renderer.RenderLastFrame(); ConfirmVisibleFrame(); };
            void Presented(int cropW, int cropH)
            {
                view.UpdateContentSize(cropW, cropH);
                if (!renderer.HasPresentedFrame) return;
                Interlocked.Increment(ref presented);
                if (Volatile.Read(ref ready) != 0) return;
                token.ThrowIfCancellationRequested();
                view.EnsureVisible();
                ConfirmVisibleFrame();
            }
            bool suppressPresent = false;
            DecodedHardwareFrameHandler hardware = (texture, slice, fw, fh, x, y, cw, ch, matrix) =>
            {
                if (suppressPresent) return;
                renderer.PresentHardwareTexture(texture, slice, fw, fh, x, y, cw, ch, matrix);
                Presented(cw, ch);
            };
            DecodedSoftwareFrameHandler software = (pixels, stride, fh, x, y, cw, ch, matrix) =>
            {
                if (suppressPresent) return;
                renderer.PresentSoftwareNv12(pixels, stride, fh, x, y, cw, ch, matrix);
                Presented(cw, ch);
            };

            if (useMediaV2)
            {
                stage = "media_v2_attach";
                string mediaToken = SrapClient.Text(opened, "mediaToken") ?? throw Invalid();
                try
                {
                    mediaStream = await session.AttachMediaChannelAsync(mediaToken, (uint)streamId, token).ConfigureAwait(false);
                }
                catch (Exception attachEx) when (!stop.IsCancellationRequested && !session.Token.IsCancellationRequested
                    && session.SupportsMirrorCreditFlow
                    && attachEx is SrapException or IOException or System.Net.Sockets.SocketException
                        or System.Security.Authentication.AuthenticationException or OperationCanceledException)
                {
                    DiagnosticSink?.Invoke("SrapScreen.MediaV2Fallback",
                        new IOException($"media_v2 attach failed ({attachEx.GetType().Name}:{(attachEx as SrapException)?.Code ?? attachEx.Message}); falling back to credit_v1", attachEx));
                    uint staleId = Volatile.Read(ref id);
                    Volatile.Write(ref id, 0u);
                    Volatile.Write(ref displayStreamId, 0u);
                    if (staleId != 0)
                    {
                        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        try { await session.StopPcmAsync(staleId, stopCts.Token).ConfigureAwait(false); }
                        catch { try { await session.StopTrackAsync(staleId, stopCts.Token).ConfigureAwait(false); } catch { } }
                    }
                    useMediaV2 = false;
                    useCreditFlow = true;
                    activeFlow = "credit_v1";
                    stage = "display.start_fallback";
                    var fallbackParams = new System.Text.Json.Nodes.JsonObject
                    {
                        ["codec"] = wantHevc ? "h265" : "h264",
                        ["flow"] = "credit_v1",
                        ["maxFps"] = Math.Min(requestedFps, session.MirrorFpsMax),
                        ["bitRate"] = Math.Min(requestedBitRate, 12_000_000),
                        ["credit"] = 4
                    };
                    if (session.MirrorMaxSide > 1280) fallbackParams["maxSide"] = requestedMaxSide;
                    if (session.SupportsMirrorAbr) fallbackParams["abr"] = true;
                    var reopened = await session.RequestAsync("display.start", "display.mirror", fallbackParams, token).ConfigureAwait(false);
                    long reopenedId = Number(reopened, "streamId");
                    if (reopenedId is < 2 or > uint.MaxValue || (reopenedId & 1) != 0) throw Invalid();
                    string reopenedFlow = SrapClient.Text(reopened, "flow") ?? "pull_v1";
                    useCreditFlow = reopenedFlow == "credit_v1";
                    activeFlow = useCreditFlow ? "credit_v1" : "pull_v1";
                    if (useCreditFlow) assembler.Begin();
                    receiver = session.ExpectData((uint)reopenedId, chunk =>
                    {
                        if (stop.IsCancellationRequested) return;
                        try { assembler.Append(chunk); }
                        catch (SrapException error)
                        {
                            firstFrame.TrySetException(error);
                            frameChannel.Writer.TryComplete(error);
                            CancelWithReason("data_append:" + error.Code);
                        }
                    });
                    Volatile.Write(ref id, (uint)reopenedId);
                    Volatile.Write(ref displayStreamId, (uint)reopenedId);
                }
            }

            if (useMediaV2 && mediaStream != null)
            {
                stage = "media_v2_loop";
                await RunMediaV2LoopAsync(mediaStream, decoder, hevc, hardware, software, token).ConfigureAwait(false);
                if (Volatile.Read(ref ready) == 0)
                    throw new IOException("media_v2 stream ended before first frame");
            }
            else if (useCreditFlow)
            {
                stage = "credit_arm";
                await session.AckDisplayCreditAsync(id, 0, token).ConfigureAwait(false);
                stage = "credit_loop";
                var merger = new ScrcpyPacketMerger();
                bool hasVideoInput = false;
                long expectedSeq = 0;
                long consumed = 0;
                long lastAcked = 0;
                var burst = new List<PushedFrame>(8);
                while (await frameChannel.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    burst.Clear();
                    while (frameChannel.Reader.TryRead(out var f)) burst.Add(f);
                    try
                    {
                        // If a backlog built up during a transient stall and a newer IDR is already in the burst,
                        // skip straight to the latest config/keyframe for zero-lag catch-up.
                        int startIdx = 0;
                        if (burst.Count > 2)
                        {
                            for (int i = burst.Count - 1; i >= 1; i--)
                            {
                                if (burst[i].Key)
                                {
                                    startIdx = (i > 0 && burst[i - 1].Config) ? i - 1 : i;
                                    break;
                                }
                            }
                        }
                        for (int i = 0; i < burst.Count; i++)
                        {
                            var frame = burst[i];
                            token.ThrowIfCancellationRequested();
                            if (frame.Seq != expectedSeq++) throw Invalid();
                            if (i < startIdx)
                            {
                                if (frame.Config) merger.Process(frame.Buffer.AsSpan(0, frame.Length), isConfig: true);
                                consumed++;
                                continue;
                            }
                            if (frame.Config)
                            {
                                if (frame.Key || frame.Length > 65536) throw Invalid();
                                merger.Process(frame.Buffer.AsSpan(0, frame.Length), isConfig: true);
                            }
                            else
                            {
                                if (session.ScreenGrant != grant) throw new SrapException("permission_lost");
                                var payload = frame.Buffer.AsSpan(0, frame.Length);
                                bool newSequence = merger.HasPendingConfig;
                                if ((newSequence || !hasVideoInput) && !frame.Key &&
                                    !(hevc ? InProcessVirtualDisplayClient.ContainsHevcRandomAccessPicture(payload)
                                           : InProcessVirtualDisplayClient.ContainsH264Idr(payload)))
                                {
                                    consumed++;
                                    continue;
                                }
                                merger.TryConsumePendingConfig(out byte[]? pendingConfig);
                                // Decode intermediate queued P-frames without GPU Present(), present only the newest frame in the burst.
                                suppressPresent = i < burst.Count - 1 && Volatile.Read(ref ready) != 0;
                                decoder.DecodePacket(pendingConfig.AsSpan(), payload, frame.PtsUs, hardware, software,
                                    discontinuity: newSequence && hasVideoInput);
                                suppressPresent = false;
                                hasVideoInput = true;
                            }
                            consumed++;
                        }
                        if (consumed - lastAcked >= 2 || consumed == 1)
                        {
                            lastAcked = consumed;
                            EnqueueCreditAck(id, consumed, token);
                        }
                    }
                    finally
                    {
                        suppressPresent = false;
                        for (int i = 0; i < burst.Count; i++)
                        {
                            if (burst[i].Pooled) ArrayPool<byte>.Shared.Return(burst[i].Buffer);
                        }
                    }
                }
            }
            else
            {
                stage = "pull_loop";
                byte[]? config = null;
                bool decoded = false;
                for (long seq = 0; ; seq++)
                {
                    token.ThrowIfCancellationRequested();
                    assembler.Begin();
                    var frame = await session.RequestAsync("display.next", "display.mirror", new() { ["streamId"] = id, ["seq"] = seq }, token).ConfigureAwait(false);
                    if (Number(frame, "seq") != seq || Number(frame, "streamId") != id) throw Invalid();
                    long size = Number(frame, "size"), pts = Number(frame, "ptsUs");
                    if (size is < 1 or > ScreenFrameAssembler.MaxFrame || pts < 0 || pts > long.MaxValue / 10) throw Invalid();
                    bool isConfig = Flag(frame, "config"), key = Flag(frame, "key");
                    var bytes = assembler.Complete((int)size);
                    if (isConfig)
                    {
                        if (key || bytes.Length > 65536) throw Invalid();
                        config = bytes.ToArray();
                        continue;
                    }
                    if (config != null && !key || !decoded && config == null) throw Invalid();
                    if (session.ScreenGrant != grant) throw new SrapException("permission_lost");
                    decoder.DecodePacket(config, bytes.Span, pts, hardware, software, discontinuity: decoded && config != null);
                    config = null;
                    decoded = true;
                }
            }
        }
        catch (Exception ex)
        {
            firstFrame.TrySetException(ex);
            string? reason = Volatile.Read(ref cancelReason);
            bool expectedCleanRemoteEnd = ex is EndOfStreamException && Interlocked.Read(ref presented) > 0 && Volatile.Read(ref remoteEnded) != 0;
            if (reason != "user_closed" && !expectedCleanRemoteEnd)
            {
                string detail = $"stage={stage} flow={activeFlow} presented={Interlocked.Read(ref presented)} reason={reason ?? "none"} sessionCanceled={session.Token.IsCancellationRequested} err={ex.GetType().Name}:{(ex as SrapException)?.Code ?? ex.Message}";
                System.Diagnostics.Trace.WriteLine("SRAP screen stopped: " + detail);
                DiagnosticSink?.Invoke("SrapScreen.Stopped", new IOException(detail, ex));
            }
        }
        finally
        {
            if (!firstFrame.Task.IsCompleted)
                firstFrame.TrySetException(new SrapException("io_failure", Volatile.Read(ref cancelReason) ?? "stream_ended_before_first_frame"));
            session.CapabilitiesChanged -= GrantChanged;
            DetachRemoteInput(sendClose: true, notice: null);
            try { mediaStream?.Dispose(); } catch { }
            if (id != 0 && Volatile.Read(ref remoteEnded) == 0 && !session.Token.IsCancellationRequested)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await session.StopPcmAsync(id, cleanup.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or ChannelClosedException)
                {
                    stopError = ex;
                    using var fallback = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    if (!session.Token.IsCancellationRequested && Volatile.Read(ref remoteEnded) == 0)
                        try { await session.StopTrackAsync(id, fallback.Token).ConfigureAwait(false); }
                        catch (Exception fallbackError) when (fallbackError is IOException or OperationCanceledException or ObjectDisposedException or ChannelClosedException)
                        {
                            System.Diagnostics.Trace.WriteLine("SRAP screen stop: " + fallbackError.GetType().Name);
                        }
                }
            }
            if (useCreditFlow && id != 0) session.RetireData(id);
            session.StreamEvent -= OnStreamEvent;
            receiver?.Dispose();
            // Return any unread pooled frames from channel
            while (frameChannel.Reader.TryRead(out var leftover))
            {
                if (leftover.Pooled) ArrayPool<byte>.Shared.Return(leftover.Buffer);
            }
            try
            {
                try { if (window != null) await window.DisposeAsync().ConfigureAwait(false); }
                finally { try { decoder?.Dispose(); } finally { renderer?.Dispose(); } }
            }
            finally { stop.Dispose(); finished(this); closed.TrySetResult(Volatile.Read(ref remoteEnded) != 0 ? null : stopError); }
        }
    }

    /// <summary>
    /// Exact ADB InProcessVirtualDisplayClient.RunVideoLoopAsync parity:
    /// reads 12-byte ScrcpyVideoPacketHeader + Annex-B payload directly from the dedicated media_v2 TLS socket
    /// into a reusable buffer / ArrayPool and decodes inline with zero intermediate channel queue.
    /// </summary>
    private async Task RunMediaV2LoopAsync(
        Stream videoStream,
        MediaFoundationH264Decoder decoder,
        bool hevc,
        DecodedHardwareFrameHandler onHardwareFrame,
        DecodedSoftwareFrameHandler onSoftwareFrame,
        CancellationToken ct)
    {
        const int BasePacketBufferSize = 64 * 1024;
        var merger = new ScrcpyPacketMerger();
        bool hasVideoInput = false;
        byte[] header12 = new byte[12];
        byte[] packetBuf = new byte[BasePacketBufferSize];

        // Let EndOfStreamException, IOException, and OperationCanceledException propagate to RunAsync
        // so firstFrame and DiagnosticSink never miss a premature disconnect or startup timeout.
        while (!ct.IsCancellationRequested)
        {
            await videoStream.ReadExactlyAsync(header12, ct).ConfigureAwait(false);
            var hdr = ScrcpyVideoPacketHeader.Parse(header12);
            if (hdr.PayloadLength > ScreenFrameAssembler.MaxFrame)
                throw new InvalidDataException($"Video frame exceeds max limit: {hdr.PayloadLength}.");

            byte[]? rented = hdr.PayloadLength > packetBuf.Length
                ? ArrayPool<byte>.Shared.Rent(hdr.PayloadLength)
                : null;
            byte[] targetBuf = rented ?? packetBuf;
            try
            {
                await videoStream.ReadExactlyAsync(targetBuf.AsMemory(0, hdr.PayloadLength), ct).ConfigureAwait(false);
                if (session.ScreenGrant != grant) throw new SrapException("permission_lost");

                var payload = targetBuf.AsSpan(0, hdr.PayloadLength);
                if (hdr.IsConfig)
                {
                    merger.Process(payload, isConfig: true);
                    continue;
                }

                bool newSequence = merger.HasPendingConfig;
                if ((newSequence || !hasVideoInput) && !hdr.IsKeyFrame &&
                    !(hevc ? InProcessVirtualDisplayClient.ContainsHevcRandomAccessPicture(payload)
                           : InProcessVirtualDisplayClient.ContainsH264Idr(payload)))
                    continue;

                merger.TryConsumePendingConfig(out byte[]? pendingConfig);
                decoder.DecodePacket(pendingConfig.AsSpan(), payload, hdr.PtsUs, onHardwareFrame, onSoftwareFrame,
                    discontinuity: newSequence && hasVideoInput);
                hasVideoInput = true;
            }
            finally
            {
                if (rented != null) ArrayPool<byte>.Shared.Return(rented);
            }
        }
        ct.ThrowIfCancellationRequested();
    }

    private void WireWindowInputEvents(NativeVideoWindow view)
    {
        view.WindowModeChanged += (_, _) => RefreshMirrorUi();
        view.MirrorBarActionRequested += OnMirrorBarAction;
        view.PointerResetRequested += () => EnqueueInputIfActive(SrapInputProtocol.EncodePointerReset());

        view.TouchEvent += (action, ptrId, x, y, sw, sh, pressure, actionButton, buttons) =>
        {
            bool useV2;
            bool isMouseHoverEnabled;
            bool isNative;
            lock (inputLock)
            {
                if (activeInputStreamId == 0 || inputPausedLocally || inputPausedByPhone || inputQueue == null) return;
                useV2 = activeInputV2;
                isMouseHoverEnabled = mouseHoverMode;
                isNative = activeInputEngine == "privileged";
            }

            bool isMousePtr = ptrId == ScrcpyControlMessageWriter.PointerIdMouse;
            bool sendMouseSemantics = isMousePtr && isMouseHoverEnabled && isNative && useV2;
            if (action == ScrcpyControlMessageWriter.MotionActionHoverMove && !sendMouseSemantics) return;

            byte mappedAction = action switch
            {
                ScrcpyControlMessageWriter.MotionActionDown => SrapInputProtocol.TouchDown,
                ScrcpyControlMessageWriter.MotionActionUp => SrapInputProtocol.TouchUp,
                ScrcpyControlMessageWriter.MotionActionMove => SrapInputProtocol.TouchMove,
                ScrcpyControlMessageWriter.MotionActionHoverMove => SrapInputProtocol.TouchHoverMove,
                _ => SrapInputProtocol.TouchCancel
            };
            byte slot = MapPointerSlot(ptrId, mappedAction);
            ushort nx = SrapInputProtocol.NormalizeCoordinate(x, sw);
            ushort ny = SrapInputProtocol.NormalizeCoordinate(y, sh);
            byte[] packet = useV2
                ? SrapInputProtocol.EncodeTouchV2(mappedAction, slot, nx, ny, pressure, (ushort)actionButton, (ushort)buttons, sendMouseSemantics)
                : SrapInputProtocol.EncodeTouch(mappedAction, slot, nx, ny, pressure, (ushort)buttons);
            EnqueueInputIfActive(packet);
        };

        view.ScrollEvent += (x, y, sw, sh, hScroll, vScroll, buttons) =>
        {
            bool useV2;
            lock (inputLock)
            {
                if (activeInputStreamId == 0 || inputPausedLocally || inputPausedByPhone || inputQueue == null) return;
                useV2 = activeInputV2;
            }
            ushort nx = SrapInputProtocol.NormalizeCoordinate(x, sw);
            ushort ny = SrapInputProtocol.NormalizeCoordinate(y, sh);
            byte[] packet = useV2
                ? SrapInputProtocol.EncodeScrollV2(nx, ny, hScroll, vScroll, (ushort)buttons)
                : SrapInputProtocol.EncodeScroll(nx, ny, hScroll, vScroll);
            EnqueueInputIfActive(packet);
        };

        view.PinchWheelEvent += (fx, fy, sw, sh, steps) =>
        {
            if (!CanSendLiveInput()) return;
            ushort cx = SrapInputProtocol.NormalizeCoordinate(fx, sw);
            ushort cy = SrapInputProtocol.NormalizeCoordinate(fy, sh);
            bool zoomIn = steps > 0;
            ushort startSpan = zoomIn ? (ushort)12000 : (ushort)26000;
            ushort endSpan = zoomIn ? (ushort)26000 : (ushort)12000;
            EnqueueInputIfActive(SrapInputProtocol.EncodePinch(cx, cy, startSpan, endSpan, 140));
        };

        view.MouseShortcut += (binding, action) =>
        {
            if (action != ScrcpyControlMessageWriter.KeyActionDown || !CanSendLiveInput()) return;
            byte? nav = binding switch
            {
                NativeWindowMouseBinding.Back => SrapInputProtocol.NavBack,
                NativeWindowMouseBinding.Home => SrapInputProtocol.NavHome,
                NativeWindowMouseBinding.AppSwitch => SrapInputProtocol.NavRecents,
                NativeWindowMouseBinding.ExpandNotificationPanel => SrapInputProtocol.NavNotifications,
                NativeWindowMouseBinding.ExpandSettingsPanel => SrapInputProtocol.NavQuickSettings,
                _ => null
            };
            if (nav is { } code) EnqueueInputIfActive(SrapInputProtocol.EncodeNav(code));
        };

        view.TextInput += text =>
        {
            if (!CanSendLiveInput()) return;
            if (SrapInputProtocol.EncodeText(text) is { } packet)
                EnqueueInputIfActive(packet);
        };

        view.KeyEvent += (action, keycode, repeat, meta) =>
        {
            if (!CanSendLiveInput()) return;
            string? engine;
            lock (inputLock) engine = activeInputEngine;
            if (engine == "a11y" && action == ScrcpyControlMessageWriter.KeyActionDown && !IsA11ySupportedKey(keycode))
            {
                bool showNotice = false;
                lock (inputLock)
                {
                    if (!a11yKeyNoticeShown)
                    {
                        a11yKeyNoticeShown = true;
                        transientNotice = labels.A11yKeyNotice;
                        showNotice = true;
                    }
                }
                if (showNotice) RefreshMirrorUi();
                return;
            }
            byte keyAction = action == ScrcpyControlMessageWriter.KeyActionDown ? SrapInputProtocol.KeyDown : SrapInputProtocol.KeyUp;
            EnqueueInputIfActive(SrapInputProtocol.EncodeKey(keyAction, keycode, repeat, meta));
        };
    }

    private static bool IsA11ySupportedKey(int keycode) => keycode is
        4 /* BACK */ or 3 /* HOME */ or 187 /* APP_SWITCH */ or 111 /* ESCAPE */ or
        66 /* ENTER */ or 160 /* NUMPAD_ENTER */ or 67 /* DEL */ or 112 /* FORWARD_DEL */ or
        24 /* VOLUME_UP */ or 25 /* VOLUME_DOWN */;

    private byte MapPointerSlot(ulong ptrId, byte action)
    {
        if (ptrId == ScrcpyControlMessageWriter.PointerIdMouse) return 0;
        lock (inputLock)
        {
            if (touchSlotMap.TryGetValue(ptrId, out byte existing))
            {
                if (action is SrapInputProtocol.TouchUp or SrapInputProtocol.TouchCancel)
                    touchSlotMap.Remove(ptrId);
                return existing;
            }
            for (byte slot = 1; slot < SrapInputProtocol.MaxPointers; slot++)
            {
                if (!touchSlotMap.ContainsValue(slot))
                {
                    if (action is SrapInputProtocol.TouchDown or SrapInputProtocol.TouchMove)
                        touchSlotMap[ptrId] = slot;
                    return slot;
                }
            }
            return 1;
        }
    }

    private bool CanSendLiveInput()
    {
        lock (inputLock)
        {
            return activeInputStreamId != 0 && !inputPausedLocally && !inputPausedByPhone && inputQueue != null;
        }
    }

    private void EnqueueInputIfActive(byte[] packet)
    {
        SrapInputQueue? q;
        lock (inputLock)
        {
            q = activeInputStreamId != 0 && !inputPausedLocally ? inputQueue : null;
        }
        q?.Enqueue(packet);
    }

    private void OnMirrorBarAction(MirrorBarAction action)
    {
        var view = Volatile.Read(ref window);
        switch (action)
        {
            case MirrorBarAction.Back: EnqueueInputIfActive(SrapInputProtocol.EncodeNav(SrapInputProtocol.NavBack)); break;
            case MirrorBarAction.Home: EnqueueInputIfActive(SrapInputProtocol.EncodeNav(SrapInputProtocol.NavHome)); break;
            case MirrorBarAction.Recents: EnqueueInputIfActive(SrapInputProtocol.EncodeNav(SrapInputProtocol.NavRecents)); break;
            case MirrorBarAction.Notifications: EnqueueInputIfActive(SrapInputProtocol.EncodeNav(SrapInputProtocol.NavNotifications)); break;
            case MirrorBarAction.VolumeDown: EnqueueInputIfActive(SrapInputProtocol.EncodeNav(SrapInputProtocol.NavVolumeDown)); break;
            case MirrorBarAction.VolumeUp: EnqueueInputIfActive(SrapInputProtocol.EncodeNav(SrapInputProtocol.NavVolumeUp)); break;
            case MirrorBarAction.Lock: EnqueueInputIfActive(SrapInputProtocol.EncodeNav(SrapInputProtocol.NavLockScreen)); break;
            case MirrorBarAction.Wake: EnqueueInputIfActive(SrapInputProtocol.EncodeNav(SrapInputProtocol.NavWakeScreen)); break;
            case MirrorBarAction.ToggleTopmost:
                if (view != null) view.SetTopmost(!view.IsTopmost);
                break;
            case MirrorBarAction.ToggleFullscreen:
                if (view != null) view.SetFullscreen(!view.IsFullscreen);
                break;
            case MirrorBarAction.ToggleRawKeys:
            {
                bool nextRaw;
                lock (inputLock)
                {
                    rawKeyMode = !rawKeyMode;
                    nextRaw = rawKeyMode;
                }
                view?.SetPreferText(!nextRaw);
                RefreshMirrorUi();
                break;
            }
            case MirrorBarAction.ToggleMouseMode:
            {
                lock (inputLock) mouseHoverMode = !mouseHoverMode;
                EnqueueInputIfActive(SrapInputProtocol.EncodePointerReset());
                RefreshMirrorUi();
                break;
            }
            case MirrorBarAction.TogglePause:
            {
                bool pauseNow;
                lock (inputLock)
                {
                    inputPausedLocally = !inputPausedLocally;
                    pauseNow = inputPausedLocally;
                    transientNotice = null;
                }
                if (pauseNow)
                {
                    DetachRemoteInput(sendClose: true, notice: null);
                }
                else
                {
                    ReconcileRemoteInput();
                }
                RefreshMirrorUi();
                break;
            }
            case MirrorBarAction.PromptEnable:
                _ = PromptPhoneRemoteInputAsync();
                break;
        }
    }

    private async Task PromptPhoneRemoteInputAsync()
    {
        try
        {
            await session.PromptRemoteInputAsync(stop.Token).ConfigureAwait(false);
            lock (inputLock) transientNotice = labels.PromptSent;
            RefreshMirrorUi();
        }
        catch (Exception ex) when (ex is SrapException or OperationCanceledException or IOException)
        {
            // Ignore transient prompt errors; capability updates refresh the bar automatically.
        }
    }

    private void ReconcileRemoteInput()
    {
        uint dispId = Volatile.Read(ref displayStreamId);
        if (dispId == 0 || stop.IsCancellationRequested) return;
        bool shouldOpen;
        bool shouldClose;
        lock (inputLock)
        {
            bool allowed = !inputPausedLocally && session.CanOpenDisplayInput(grant);
            shouldOpen = allowed && activeInputStreamId == 0 && !inputOpening;
            shouldClose = !allowed && activeInputStreamId != 0;
            if (shouldOpen) inputOpening = true;
        }
        if (shouldClose)
        {
            DetachRemoteInput(sendClose: true, notice: null);
            RefreshMirrorUi();
        }
        else if (shouldOpen)
        {
            _ = OpenRemoteInputChannelAsync(dispId);
        }
    }

    private async Task OpenRemoteInputChannelAsync(uint dispId)
    {
        try
        {
            var opened = await session.OpenRemoteInputAsync(dispId, stop.Token).ConfigureAwait(false);
            var q = new SrapInputQueue();
            var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            bool useV2 = opened.Protocol == SrapInputProtocol.ProtocolIdV2;
            lock (inputLock)
            {
                inputOpening = false;
                if (stop.IsCancellationRequested || inputPausedLocally || Volatile.Read(ref displayStreamId) != dispId)
                {
                    q.Dispose();
                    pumpCts.Dispose();
                    _ = CloseInputStreamFireAndForgetAsync(opened.InputStreamId);
                    return;
                }
                activeInputStreamId = opened.InputStreamId;
                activeInputEngine = opened.Engine;
                activeInputV2 = useV2;
                inputPausedByPhone = false;
                transientNotice = null;
                inputQueue = q;
                inputPumpCts = pumpCts;
                if (opened.Engine != "privileged")
                {
                    rawKeyMode = false;
                    mouseHoverMode = false;
                }
            }
            Volatile.Read(ref window)?.SetPreferText(!rawKeyMode);
            _ = Task.Run(async () =>
            {
                try
                {
                    await q.PumpAsync((payload, ct) => session.WriteDataFrameAsync(opened.InputStreamId, payload, ct),
                        useV2Batch: useV2, pumpCts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or SrapException)
                {
                    // Stream or session ended cleanly.
                }
            });
            RefreshMirrorUi();
        }
        catch (Exception ex) when (ex is SrapException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            lock (inputLock) inputOpening = false;
            RefreshMirrorUi();
        }
    }

    private void HandleRemoteInputStateEvent(JsonElement body)
    {
        if (!body.TryGetProperty("streamId", out var sidEl) || !sidEl.TryGetUInt32(out uint evStreamId)) return;
        string? state = SrapClient.Text(body, "state");
        string? engine = SrapClient.Text(body, "engine");
        string? reason = SrapClient.Text(body, "reason");
        bool matched;
        lock (inputLock)
        {
            matched = evStreamId == activeInputStreamId && activeInputStreamId != 0;
            if (!matched) return;
            switch (state)
            {
                case "active":
                    inputPausedByPhone = false;
                    if (!string.IsNullOrEmpty(engine)) activeInputEngine = engine;
                    transientNotice = null;
                    break;
                case "paused":
                    inputPausedByPhone = true;
                    break;
                case "degraded":
                    inputPausedByPhone = false;
                    if (!string.IsNullOrEmpty(engine)) activeInputEngine = engine;
                    if (engine != "privileged") { rawKeyMode = false; mouseHoverMode = false; }
                    if (reason is "miui_input_denied" or "miui_security_input_disabled")
                        transientNotice = labels.DegradedMiuiNotice;
                    break;
                case "revoked":
                    break;
            }
        }
        Volatile.Read(ref window)?.SetPreferText(!rawKeyMode);
        if (state == "revoked")
        {
            string? notice = reason == "user_stopped" ? labels.StoppedOnPhoneNotice
                : reason is "miui_input_denied" or "miui_security_input_disabled" ? labels.DegradedMiuiNotice
                : null;
            DetachRemoteInput(sendClose: false, notice: notice);
        }
        RefreshMirrorUi();
    }

    private void DetachRemoteInput(bool sendClose, string? notice)
    {
        uint prevId;
        SrapInputQueue? prevQueue;
        CancellationTokenSource? prevPump;
        lock (inputLock)
        {
            prevId = activeInputStreamId;
            activeInputStreamId = 0;
            activeInputEngine = null;
            activeInputV2 = false;
            inputPausedByPhone = false;
            inputOpening = false;
            rawKeyMode = false;
            mouseHoverMode = false;
            touchSlotMap.Clear();
            prevQueue = inputQueue;
            inputQueue = null;
            prevPump = inputPumpCts;
            inputPumpCts = null;
            if (notice != null) transientNotice = notice;
        }
        Volatile.Read(ref window)?.SetPreferText(true);
        try { prevPump?.Cancel(); } catch (ObjectDisposedException) { }
        prevPump?.Dispose();
        prevQueue?.Dispose();
        if (sendClose && prevId != 0 && !session.Token.IsCancellationRequested)
        {
            _ = CloseInputStreamFireAndForgetAsync(prevId);
        }
    }

    private async Task CloseInputStreamFireAndForgetAsync(uint inputId)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await session.CloseRemoteInputAsync(inputId, cts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    private void RefreshMirrorUi()
    {
        var view = Volatile.Read(ref window);
        if (view == null) return;
        bool active;
        bool pausedLocal;
        bool pausedPhone;
        bool rawKeys;
        bool mouseHover;
        bool inputV2;
        string? engine;
        string? notice;
        lock (inputLock)
        {
            active = activeInputStreamId != 0;
            pausedLocal = inputPausedLocally;
            pausedPhone = inputPausedByPhone;
            rawKeys = rawKeyMode;
            mouseHover = mouseHoverMode;
            inputV2 = activeInputV2;
            engine = activeInputEngine;
            notice = transientNotice;
        }
        bool isNative = engine == "privileged";
        bool canPrompt = !active && !pausedLocal && session.CanPromptDisplayInput;
        string statusText = active
            ? (pausedPhone ? labels.PausedLocked : isNative ? labels.ControllingNative : labels.ControllingA11y)
            : (pausedLocal ? labels.PausedLocal : labels.ViewOnly);
        bool supportsWake = isNative || session.DisplayInputCapability?.Limits?.GetValueOrDefault("wake") == "1";
        bool supportsHover = isNative && inputV2 && session.SupportsInputHover;
        view.SetMirrorBarState(new MirrorBarState(
            InputActive: active,
            InputPausedLocally: pausedLocal,
            InputPausedByPhone: pausedPhone,
            CanPromptEnable: canPrompt,
            StatusText: statusText,
            NoticeText: notice,
            Topmost: view.IsTopmost,
            Fullscreen: view.IsFullscreen,
            SupportsWake: supportsWake,
            IsNativeEngine: isNative,
            RawKeyMode: rawKeys,
            MouseHoverMode: mouseHover,
            SupportsMouseHover: supportsHover));
        view.SetTitle($"{title} · {statusText}");
    }

    private static long Number(JsonElement obj, string name) => obj.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : throw Invalid();
    private static bool Flag(JsonElement obj, string name) => obj.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
        ? v.GetBoolean() : throw Invalid();
    private static SrapException Invalid() => new("invalid_argument");
}

internal sealed class ScreenFrameAssembler
{
    internal const int MaxFrame = 2 * 1024 * 1024;
    private byte[] buffer = new byte[32768];
    private int length;
    private bool collecting;
    internal void Begin() { lock (this) { collecting = true; length = 0; } }
    internal void Append(ReadOnlyMemory<byte> chunk)
    {
        lock (this)
        {
            if (!collecting || chunk.Length is < 1 or > 32768 || chunk.Length > MaxFrame - length)
                throw new SrapException("invalid_argument");
            int end = length + chunk.Length;
            if (end > buffer.Length) Array.Resize(ref buffer, Math.Min(MaxFrame, Math.Max(end, buffer.Length * 2)));
            chunk.Span.CopyTo(buffer.AsSpan(length));
            length = end;
        }
    }
    internal ReadOnlyMemory<byte> Complete(int expected)
    {
        lock (this)
        {
            if (!collecting || length != expected || length < 4 || buffer[0] != 0 || buffer[1] != 0 ||
                (buffer[2] != 1 && (buffer[2] != 0 || buffer[3] != 1))) throw new SrapException("invalid_argument");
            collecting = false;
            return buffer.AsMemory(0, length);
        }
    }

    internal byte[] CompleteAndBeginNext(int expected)
    {
        lock (this)
        {
            if (!collecting || length != expected || length < 4 || buffer[0] != 0 || buffer[1] != 0 ||
                (buffer[2] != 1 && (buffer[2] != 0 || buffer[3] != 1))) throw new SrapException("invalid_argument");
            byte[] copy = new byte[length];
            Buffer.BlockCopy(buffer, 0, copy, 0, length);
            length = 0;
            collecting = true;
            return copy;
        }
    }

    internal byte[] CompletePooledAndBeginNext(int expected)
    {
        lock (this)
        {
            if (!collecting || length != expected || length < 4 || buffer[0] != 0 || buffer[1] != 0 ||
                (buffer[2] != 1 && (buffer[2] != 0 || buffer[3] != 1))) throw new SrapException("invalid_argument");
            byte[] rented = ArrayPool<byte>.Shared.Rent(length);
            Buffer.BlockCopy(buffer, 0, rented, 0, length);
            length = 0;
            collecting = true;
            return rented;
        }
    }
}
