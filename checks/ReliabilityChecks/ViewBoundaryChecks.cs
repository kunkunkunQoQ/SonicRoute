using System.Diagnostics;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Product;
using SonicRoute.Native.Product.Views;
using SonicRoute.Native.Ui;
#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
#endif

internal static partial class Program
{
    private static void CheckViewBoundaries()
    {
        var ports = new CardPorts
        {
            Native = new(180, 30), Add = new(180, 98), Mic = new(180, 140),
            MasterZone = new(0, 10, 180, 36), ForwardZone = new(0, 50, 180, 64), MicZone = new(0, 120, 180, 38)
        };
        ports.Forwards["speaker"] = new(180, 64);
        UiRect card = new(0, 0, 190, 180);
        RenderDeviceDropKind Hit(float x, float y, bool group = false, bool app = true) =>
            CanvasPortHitTest.Render(ports, card, 1, x, y, true, group, app, out _);
        Check(Hit(180, 30) == RenderDeviceDropKind.Native && Hit(50, 30) == RenderDeviceDropKind.Native &&
            Hit(179, 140) == RenderDeviceDropKind.None, "canvas native target ignores mic zone");
        Check(CanvasPortHitTest.Render(ports, card, .25f, 208, 64, true, false, true, out var id) ==
            RenderDeviceDropKind.ForwardRow && id == "speaker" && Hit(208, 64) == RenderDeviceDropKind.None,
            "scaled forward socket keeps its exact identity outside the card");
        Check(Hit(20, 170) == RenderDeviceDropKind.AddOutput && Hit(180, 98) == RenderDeviceDropKind.AddOutput &&
            Hit(50, 30, true) == RenderDeviceDropKind.Native && Hit(180, 64, true) == RenderDeviceDropKind.None &&
            Hit(180, 30, true, false) == RenderDeviceDropKind.None, "groups can join only the primary socket of a non-bus app");
        Check(CanvasPortHitTest.Capture(ports, card, 1, 180, 140, true, true) &&
            !CanvasPortHitTest.Capture(ports, card, 1, 180, 140, true, false) &&
            !CanvasPortHitTest.Capture(ports, card, 1, 90, 64, false, false) &&
            CanvasPortHitTest.Capture(ports, card, 1, 90, 170, false, false), "mic accepts own group or free app space");

        var rows = new Dictionary<string, DeviceReveal>();
        long now = Stopwatch.GetTimestamp();
        PanelRowAnimation.Retarget(rows, null, "A", now);
        Check(PanelRowAnimation.Advance(rows, "A", true, now + Stopwatch.Frequency) && rows["A"].Amount.Value == 1,
            "panel expansion reaches its target");
        PanelRowAnimation.Retarget(rows, "A", "B", now + Stopwatch.Frequency);
        PanelRowAnimation.Advance(rows, "B", false, now + Stopwatch.Frequency);
        Check(rows.Count == 1 && rows["B"].Amount.Value == 1 && !PanelRowAnimation.Advance(rows, "B", true, now),
            "disabled animation drops the previous row and stops scheduling frames");

        var a = new AudioGroup { Members = [new("key", "saved") { Input = "mic" }] };
        var b = new AudioGroup();
        GroupForward[] sends = [new("aux", MirrorGainState.Default)];
        var original = new AppConfig.PlaybackRoutes([a, b], [new("other", "usb", null, null)]);
        var joined = GroupMembership.Move(original, "key", "new", b.Target, sends);
        Check(a.Members.Length == 1 && joined.Groups[0].Members.Length == 0 &&
            joined.Groups[1].Members.Single() is { Input: "mic", Label: "saved" } moved && moved.Forwards == sends &&
            joined.Pending?.Single().Key == "other", "group move preserves labels, mic, sends and unrelated pending routes");
        var snapshot = new AppConfig.PlaybackRoutes(joined.Groups, joined.Pending);
        Check(GroupMembership.Move(snapshot, "key", "new", b.Target, []) == joined, "same target preserves snapshot references");
        var left = GroupMembership.Move(snapshot, "key", "new", "speakers", sends);
        Check(left.Groups.All(g => g.Members.Length == 0) && left.Pending?.Last() == new PendingPlaybackRoute("key", "speakers", "mic", sends),
            "leaving a group creates the matching pending physical route");
        var writes = new RouteWriteQueue();
        var gate = new TaskCompletionSource<ControlReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = writes.Enqueue(() => gate.Task);
        int calls = 0;
        var last = writes.Enqueue(() => { ++calls; return Task.FromResult(new ControlReply("ok")); });
        var drain = writes.Close();
        Check(!drain.IsCompleted && calls == 0, "route drain waits for the predecessor");
        gate.SetException(new InvalidOperationException("expected test fault"));
        Pump(drain.WaitAsync(TimeSpan.FromSeconds(3)));
        Check(failed.Exception?.InnerException is InvalidOperationException && last.Result.Text == "ok" && calls == 1,
            "failed route does not poison the next selection");
        Check(writes.Enqueue(() => throw new InvalidOperationException()).Result.Text == "error: closing",
            "shutdown rejects new writes");
#if SONICROUTE_PHONE
        CheckPhoneRequests();
#endif
    }

#if SONICROUTE_PHONE
    private static void CheckPhoneRequests()
    {
        var request = new PhonePageRequest();
        var ui = new RefreshDispatcher { Full = true };
        var results = new List<int>();
        Task Read(int n, CancellationToken device = default) =>
            request.Run(ui, default, device, 5, _ => Task.FromResult(n),
                (value, error) => results.Add(error is OperationCanceledException ? -1 : value));
        Pump(Read(1));
        Pump(Read(2));
        while (ui.Queue.TryDequeue(out var post)) post();
        Check(results.SequenceEqual([2]), "only the latest phone folder result completes the view");
        Pump(Read(3, new CancellationToken(true)));
        ui.Queue.Dequeue()();
        Check(results.SequenceEqual([2, -1]), "device cancellation completes once even when the UI queue is full");
        Pump(Read(4));
        request.Cancel();
        ui.Queue.Dequeue()();
        ui.Closing = true;
        Pump(Read(5));
        Check(ui.Queue.Count == 0 && results.Count == 2, "closed phones and disposed owners receive no stale page callbacks");
        var wireless = new WirelessRecovery();
        using var attempt = new CancellationTokenSource();
        var profile = new AndroidPhoneProfile("fixture", null, []);
        WirelessRecovery.PairingClaim? claim = null;
        wireless.Claim(ref claim, new("local", profile.Id, null), [profile]);
        Check(!wireless.Begin("key", profile, null, attempt, out bool duplicate) && !duplicate, "pairing defers recovery without reporting a duplicate");
        wireless.Release(claim!);
        Check(wireless.Begin("key", profile, null, attempt, out _) && wireless.Contains("key") &&
            !wireless.Begin("key", profile, null, attempt, out duplicate) && duplicate, "wireless duplicate is coalesced after claim release");
        wireless.Cancel("key");
        wireless.Finish("key");
        Check(attempt.IsCancellationRequested && !wireless.Contains("key"), "wireless cancellation retires the attachment");
        Check(PhoneEncoderLabels.ClassifyEncoder("c2.android.avc.encoder").FallbackKind == AndroidEncoderKind.Software &&
            PhoneEncoderLabels.FormatEncoderLabels("c2.qti.hevc.encoder.hdr", AndroidEncoderKind.Unknown).Compact?.StartsWith("H.265 HDR · ", StringComparison.Ordinal) == true,
            "decoder labels retain software fallback and HDR variants");
    }
#endif
}
