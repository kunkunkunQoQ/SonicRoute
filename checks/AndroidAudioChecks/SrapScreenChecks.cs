using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    private static async Task SrapVerifyScreenAsync(SrapSession session, CancellationToken token)
    {
        static async Task WaitGrantAsync(SrapSession session, bool active, CancellationToken token)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void CheckGrant() { if ((session.ScreenGrant != null) == active) ready.TrySetResult(); }
            session.CapabilitiesChanged += CheckGrant;
            try { CheckGrant(); await ready.Task.WaitAsync(token); }
            finally { session.CapabilitiesChanged -= CheckGrant; }
        }
        Console.WriteLine("SCREEN_WAITING Phone PC page / Share phone screen / choose this computer / approve the system picker.");
        await WaitGrantAsync(session, true, token);
        try
        {
            var opening = Stopwatch.StartNew();
            await session.ViewScreenAsync("SonicRoute screen check", token);
            opening.Stop();
            var actual = session.ScreenPresentation;
            Check(actual.Frames > 0 && actual.Width > 0 && actual.Height > 0,
                $"MediaProjection H.264 produced a decoded and presented Native video frame ({actual.Width}x{actual.Height}, frames={actual.Frames})");
            Console.WriteLine(FormattableString.Invariant($"SCREEN_TIMING start=windows_view_open_after_grant firstPresentedFrameMs={opening.Elapsed.TotalMilliseconds:F1} width={actual.Width} height={actual.Height} presentedFrames={actual.Frames} opticalLatency=unmeasured"));
        }
        finally { await session.CloseScreenAsync(token); }
        await WaitGrantAsync(session, false, token);
        Check(!session.Token.IsCancellationRequested && session.ScreenGrant == null,
            "stopping the viewer revokes the single projection and preserves the authenticated connection");
    }

    private static void SrapScreenFramesCheck()
    {
        var a = new ScreenFrameAssembler();
        void Denied(Action action, string label)
        {
            try { action(); } catch (SrapException e) when (e.Code == "invalid_argument") { Check(true, label); return; }
            throw new InvalidDataException(label);
        }
        byte[] first = new byte[32768]; first[3] = 1; first[4] = 0x65;
        Denied(() => a.Append(first), "DATA requires an outstanding display.next");
        a.Begin(); a.Append(first); a.Append(new byte[] { 7, 8 });
        var merged = a.Complete(first.Length + 2);
        Check(merged.Span[..first.Length].SequenceEqual(first) && merged.Span[^1] == 8, "Annex-B DATA chunks reconstruct one access unit");
        a.Begin(); a.Append(first);
        Denied(() => a.Complete(first.Length - 1), "declared access unit size matches the bytes received");
        a.Begin(); a.Append(new byte[] { 1, 2, 3, 4, 5 });
        Denied(() => a.Complete(5), "only Annex-B is accepted");
        a.Begin();
        Denied(() => a.Append(new byte[32769]), "a single DATA frame is bounded to 32 KiB");
        for (int n = 0; n < ScreenFrameAssembler.MaxFrame / first.Length; n++) a.Append(first);
        Denied(() => a.Append(new byte[] { 1 }), "aggregate access unit remains bounded to 1 MiB");

        // credit_v1 CompleteAndBeginNext re-arms collector immediately for next frame
        a.Begin(); a.Append(first);
        byte[] pushed = a.CompleteAndBeginNext(first.Length);
        Check(pushed.Length == first.Length && pushed[4] == 0x65, "CompleteAndBeginNext extracts pushed frame");
        byte[] second = [0, 0, 0, 1, 0x41, 0x9A];
        a.Append(second);
        byte[] pushed2 = a.CompleteAndBeginNext(second.Length);
        Check(pushed2.SequenceEqual(second), "CompleteAndBeginNext keeps collector armed for consecutive frames");

        static JsonElement Json(string value) { using var doc = JsonDocument.Parse(value); return doc.RootElement.Clone(); }
        var format = SrapScreenViewer.ReadDisplayFormat(Json("""{"width":720,"height":1280,"codec":"h264"}"""));
        Check(format == (720, 1280, false), "credit fallback uses the replacement codec and geometry");
        Denied(() => SrapScreenViewer.ReadDisplayFormat(Json("""{"width":720,"height":1279,"codec":"h265"}""")), "reject malformed fallback geometry");
        Denied(() => SrapScreenViewer.ReadDisplayFormat(Json("""{"width":720,"height":1280,"codec":"vp9"}""")), "reject unknown fallback codec");
        var rotation = new MirrorRotation();
        rotation.Presented(720, 1280);
        var landscape = Json("""{"streamId":4,"displayWidth":2400,"displayHeight":1080,"rotation":90}""");
        Check(!rotation.Change(landscape, 8) && rotation.Change(landscape, 4) && rotation.Waiting &&
            !rotation.Change(landscape, 4), "rotation ignores stale streams and duplicate callbacks");
        rotation.Presented(720, 1280);
        Check(rotation.Waiting, "old portrait frame does not enable landscape input");
        rotation.Presented(1600, 720);
        Check(!rotation.Waiting && rotation.Change(Json("""{"streamId":4,"displayWidth":2400,"displayHeight":1080,"rotation":270}"""), 4)
            && !rotation.Waiting, "first matching frame resumes control and 180 degree turns clear gestures");
        var portrait = Json("""{"streamId":4,"displayWidth":1080,"displayHeight":2400,"rotation":0}""");
        Check(rotation.Change(portrait, 4) && rotation.Waiting && rotation.Change(landscape, 4) && !rotation.Waiting,
            "a rapid rotation back to the visible orientation does not stall control");
        rotation.Presented(720, 1600);
        Check(rotation.Waiting, "a late frame from the intermediate orientation blocks mismatched touches");
        rotation.Presented(1600, 720);
        Check(!rotation.Waiting, "input resumes when the latest orientation is displayed again");
        var backlog = new MirrorBacklog();
        Check(!backlog.Observe(1000, 4_000_000, false) && backlog.Observe(2000, 4_151_000, false) &&
            backlog.LagUs == 150000 && !backlog.Observe(3000, 4_180_000, false), "backlog uses relative clocks and rate limits sync requests");
        Check(!backlog.Observe(4000, 4_200_000, true) && backlog.LagUs == 0, "new encoder timeline clears lag estimate");
        var source = new AndroidPcmSource();
        var audio = new MirrorAudioClock(6, source);
        source.Write(new float[4800]);
        source.Read(new byte[3840], 0, 3840);
        var stamp = Json("""{"audioId":6,"audioFrame":2400,"audioUs":1100000}""");
        Check(audio.Align(stamp, 1_000_000) is > 40 and < 110 && audio.Align(stamp, 100_000) == null &&
            new MirrorAudioClock(8, source).Align(stamp, 1_000_000) == null, "audio clock rejects stale streams and incompatible timestamps");
        audio.Reset();
        CheckMediaReadAheadAsync().GetAwaiter().GetResult();
        CheckDisplayCreditRecoveryAsync().GetAwaiter().GetResult();
        if (OperatingSystem.IsWindows()) CheckMirrorMouseHoldAsync().GetAwaiter().GetResult();

        // SrapInputProtocol normalization + binary framing checks
        Check(SrapInputProtocol.NormalizeCoordinate(0, 1080) == 0 && SrapInputProtocol.NormalizeCoordinate(1079, 1080) == 65535,
            "normalized coordinates span 0..65535 cleanly");
        byte[] touchPkt = SrapInputProtocol.EncodeTouch(SrapInputProtocol.TouchDown, 0, 32768, 65535, 1.0f, 1);
        Check(touchPkt.Length == 12 && touchPkt[0] == 1 && touchPkt[1] == SrapInputProtocol.OpTouch && touchPkt[2] == SrapInputProtocol.TouchDown,
            "TOUCH binary frame matches input_v1 layout");
        byte[] scrollPkt = SrapInputProtocol.EncodeScroll(1000, 2000, 0f, 1.5f);
        Check(scrollPkt.Length == 10 && scrollPkt[1] == SrapInputProtocol.OpScroll, "SCROLL binary frame matches input_v1 layout");
        byte[] navPkt = SrapInputProtocol.EncodeNav(SrapInputProtocol.NavBack);
        Check(navPkt.SequenceEqual(new byte[] { 1, SrapInputProtocol.OpNavAction, SrapInputProtocol.NavBack }), "NAV binary frame matches input_v1 layout");
        byte[] textPkt = SrapInputProtocol.EncodeText("你好")!;
        Check(textPkt.Length == 5 + 6 && textPkt[1] == SrapInputProtocol.OpTextCommit, "UTF-8 TEXT_COMMIT binary frame encodes CJK");
        Check(SrapInputProtocol.EncodeText("bad\0text") == null, "TEXT_COMMIT rejects NUL bytes");
        byte[] pinchPkt = SrapInputProtocol.EncodePinch(32768, 32768, 12000, 26000, 160);
        Check(pinchPkt.Length == 12 && pinchPkt[1] == SrapInputProtocol.OpPinchGesture, "PINCH_GESTURE binary frame matches input_v1 layout");

        // SrapInputQueue ADB ControlQueue parity:
        // 1) preserves DOWN + first MOVE after DOWN (instant drag start) + coalesces subsequent MOVEs to latest coordinate
        // 2) NEVER drops pending TOUCH_MOVE when TOUCH_UP arrives (preserves fling velocity)
        // 3) drops redundant HOVER_MOVE on button press
        // 4) packs queued bursts into ONE OP_BATCH frame under input_v2
        using (var q = new SrapInputQueue())
        {
            q.Enqueue(SrapInputProtocol.EncodeTouchV2(SrapInputProtocol.TouchHoverMove, 0, 5, 6, 0f, 0, 0, true));
            q.Enqueue(SrapInputProtocol.EncodeTouch(SrapInputProtocol.TouchDown, 0, 10, 20, 1f, 1));
            q.Enqueue(SrapInputProtocol.EncodeTouch(SrapInputProtocol.TouchMove, 0, 30, 40, 1f, 1));
            q.Enqueue(SrapInputProtocol.EncodeTouch(SrapInputProtocol.TouchMove, 0, 50, 60, 1f, 1));
            q.Enqueue(SrapInputProtocol.EncodeTouch(SrapInputProtocol.TouchMove, 0, 70, 80, 1f, 1));
            q.Enqueue(SrapInputProtocol.EncodeTouch(SrapInputProtocol.TouchUp, 0, 75, 85, 0f, 0));
            var sent = new List<byte[]>();
            using var cts = new CancellationTokenSource();
            var pumpTask = q.PumpAsync((pkt, _) =>
            {
                sent.Add(pkt);
                if (sent.Count == 4) cts.Cancel();
                return Task.CompletedTask;
            }, useV2Batch: false, cts.Token);
            try { pumpTask.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
            Check(sent.Count == 4
                && sent[0][2] == SrapInputProtocol.TouchDown
                && sent[1][2] == SrapInputProtocol.TouchMove && sent[1][5] == 30
                && sent[2][2] == SrapInputProtocol.TouchMove && sent[2][5] == 70
                && sent[3][2] == SrapInputProtocol.TouchUp && sent[3][5] == 75,
                "SrapInputQueue drops hover on down, keeps first drag MOVE, coalesces redundant MOVEs, and preserves final MOVE before UP for fling");
        }

        // input_v2 batch packing combines queued MOVE+UP into one SRAP DATA frame
        using (var q2 = new SrapInputQueue())
        {
            q2.Enqueue(SrapInputProtocol.EncodeTouchV2(SrapInputProtocol.TouchDown, 0, 10, 20, 1f, 1, 1, true));
            q2.Enqueue(SrapInputProtocol.EncodeTouchV2(SrapInputProtocol.TouchMove, 0, 30, 40, 1f, 0, 1, true));
            q2.Enqueue(SrapInputProtocol.EncodeTouchV2(SrapInputProtocol.TouchUp, 0, 50, 60, 0f, 1, 0, true));
            byte[]? batched = null;
            using var cts2 = new CancellationTokenSource();
            var pump2 = q2.PumpAsync((pkt, _) =>
            {
                batched = pkt;
                cts2.Cancel();
                return Task.CompletedTask;
            }, useV2Batch: true, cts2.Token);
            try { pump2.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
            Check(batched != null && batched[0] == SrapInputProtocol.ProtocolVersionV2
                && batched[1] == SrapInputProtocol.OpBatch && batched[2] == 3,
                "SrapInputQueue batches queued input_v2 events into one OP_BATCH frame");
        }

        using var rotating = new SrapInputQueue();
        rotating.Enqueue(touchPkt);
        rotating.Enqueue(scrollPkt);
        rotating.Reset();
        using var resetCancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        byte[]? reset = null;
        rotating.PumpAsync((pkt, _) =>
        {
            reset = pkt;
            resetCancel.Cancel();
            return Task.CompletedTask;
        }, true, resetCancel.Token).GetAwaiter().GetResult();
        Check(reset?.SequenceEqual(SrapInputProtocol.EncodePointerReset()) == true, "rotation discards old touches and scrolls before reset");

        using var blocked = new SrapInputQueue();
        blocked.Enqueue(touchPkt);
        for (int i = 0; i < 255; i++) blocked.Enqueue(scrollPkt);
        blocked.Enqueue(SrapInputProtocol.EncodeTouch(SrapInputProtocol.TouchUp, 0, 0, 0, 0, 0));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        byte[]? recovery = null;
        blocked.PumpAsync((pkt, _) =>
        {
            recovery = pkt;
            timeout.Cancel();
            return Task.CompletedTask;
        }, true, timeout.Token).GetAwaiter().GetResult();
        Check(recovery?.SequenceEqual(SrapInputProtocol.EncodePointerReset()) == true,
            "a release behind a saturated input queue resets immediately instead of replaying stale input");
    }

    private sealed class StillScreenStream(byte[] bytes) : MemoryStream(bytes)
    {
        internal bool Waiting, Canceled;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (Position < Length) return Read(buffer.Span);
            Waiting = true;
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { Canceled = ct.IsCancellationRequested; }
            return 0;
        }
    }

    private static async Task CheckMediaReadAheadAsync()
    {
        static byte[] Packet(ulong pts, int size)
        {
            byte[] b = new byte[12 + size];
            BinaryPrimitives.WriteUInt64BigEndian(b, pts);
            BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(8), size);
            b[^1] = (byte)pts;
            return b;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        using var burst = new MemoryStream();
        for (ulong i = 1; i <= 7; i++)
            burst.Write(Packet(i == 6 ? ScrcpyVideoPacketHeader.ConfigFlag | i : i, i == 3 ? 90000 : 10));
        burst.Position = 0;
        var seen = new List<(long Pts, bool Skip)>();
        try
        {
            await SrapScreenViewer.ReadMediaPacketsAsync(burst, (hdr, data, skip) =>
            {
                if (data.Span[^1] != hdr.PtsUs) throw new InvalidDataException("packet buffer overwritten");
                seen.Add((hdr.PtsUs, skip));
            }, timeout.Token);
            throw new InvalidDataException("missing EOF");
        }
        catch (EndOfStreamException) { }
        Check(seen.SequenceEqual([(1L,true), (2L,true), (3L,false), (4L,true), (5L,false), (6L,false), (7L,false)]),
            "media_v2 decodes all references, limits skipped presents and preserves frames before config or EOF");
        burst.Position = 0;
        seen.Clear();
        try
        {
            await SrapScreenViewer.ReadMediaPacketsAsync(burst, (hdr, _, skip) => seen.Add((hdr.PtsUs, skip)),
                timeout.Token, () => true);
        }
        catch (EndOfStreamException) { }
        Check(seen.SequenceEqual([(1L,true), (2L,true), (3L,true), (4L,true), (5L,false), (6L,false), (7L,false)]),
            "weak-link catch-up suppresses more obsolete presents but keeps all references and the last image");

        using var still = new StillScreenStream(Packet(1, 20));
        try
        {
            await SrapScreenViewer.ReadMediaPacketsAsync(still, (_, _, skip) =>
            {
                Check(still.Waiting && !skip, "TLS read overlaps decode without delaying the last frame on a still screen");
                throw new InvalidOperationException("decoder stopped");
            }, timeout.Token);
        }
        catch (InvalidOperationException e) when (e.Message == "decoder stopped") { }
        Check(still.Canceled, "failed decode drains the pending media read before returning its buffer");
    }

    private static async Task CheckDisplayCreditRecoveryAsync()
    {
        var credits = Channel.CreateBounded<long>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var sent = new List<long>();
        credits.Writer.TryWrite(1);
        await SrapScreenViewer.PumpCreditsAsync(credits.Reader, async (count, ct) =>
        {
            sent.Add(count);
            await Task.Yield();
            if (sent.Count == 1)
            {
                credits.Writer.TryWrite(3);
                credits.Writer.TryWrite(5);
            }
            if (sent.Count == 1 || sent.Count == 3) throw new SrapException("timeout");
            if (sent.Count == 2) credits.Writer.TryWrite(7);
            else credits.Writer.TryComplete();
        }, timeout.Token);
        Check(sent.SequenceEqual([1L, 5L, 7L, 7L]), "credit retries use the latest count and do not wait for another frame");
    }

    private static async Task CheckMirrorMouseHoldAsync()
    {
        await using var view = new NativeVideoWindow("Hidden SRAP hold check", true, true, null,
            0, 0, 360, 640, mirrorControlBar: true);
        view.UpdateContentSize(360, 640);
        view.SetMirrorBarState(new MirrorBarState(true, false, false, false, "", null, false, false, false, true));
        int moves = 0;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.TouchEvent += (action, _, _, _, _, _, _, _, _) =>
        {
            if (action == ScrcpyControlMessageWriter.MotionActionMove && Interlocked.Increment(ref moves) >= 3)
                held.TrySetResult();
        };
        nint hwnd = await view.CreateAsync(CancellationToken.None);
        nint position = (200 << 16) | 120;
        LayoutSendMessage(hwnd, 0x0201, 1, position);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(3));
        LayoutSendMessage(hwnd, 0x0202, 0, position);
        int atRelease = Volatile.Read(ref moves);
        await Task.Delay(300);
        Check(atRelease == Volatile.Read(ref moves), "stationary SRAP hold survives watchdog and stops on release");
        int originalHeight = view.VideoClientHeight;
        async Task Rotate(int w, int h)
        {
            view.UpdateContentSize(w, h);
            for (int i = 0; i < 100 && (view.VideoClientWidth > view.VideoClientHeight) != (w > h); i++) await Task.Delay(10);
            Check((view.VideoClientWidth > view.VideoClientHeight) == (w > h), "hidden mirror follows decoded orientation");
        }
        var pointerReset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        view.PointerResetRequested += () => pointerReset.TrySetResult();
        LayoutSendMessage(hwnd, 0x0201, 1, position);
        await Rotate(640, 360);
        await pointerReset.Task.WaitAsync(TimeSpan.FromSeconds(2));
        int afterRotation = Volatile.Read(ref moves);
        await Task.Delay(300);
        Check(afterRotation == Volatile.Read(ref moves), "rotation cancels the old held pointer and its refresh timer");
        await Rotate(360, 640);
        int firstReturn = view.VideoClientHeight;
        await Rotate(640, 360);
        await Rotate(360, 640);
        Check(firstReturn >= originalHeight * .8 && Math.Abs(view.VideoClientHeight - firstReturn) <= 2,
            "repeated portrait landscape round trips preserve mirror scale");
    }
}
