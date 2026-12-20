using System.Diagnostics;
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
    }
}
