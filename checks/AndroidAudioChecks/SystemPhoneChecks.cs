using System.Net;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    private sealed class FakeSystemOutput : IPhonePcmConnection
    {
        internal readonly TaskCompletionSource Verified = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Exception> failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public AndroidDevice Device { get; } = new("offline-fixture", "test", "device", false);
        public Stream Stream { get; } = new MemoryStream();
        public Task<Exception> Completion => failure.Task;
        public int RoutedType => 2;
        public event Action<Exception>? Failed;
        public Task WaitForRoutingAsync(CancellationToken token) => Verified.Task.WaitAsync(token);
        public Task SwitchTargetAsync(string target, CancellationToken token) => Task.CompletedTask;
        public void SetPaused(bool paused) { }
        public void Abort(Exception error) { failure.TrySetResult(error); Failed?.Invoke(error); }
        public ValueTask DisposeAsync() => Stream.DisposeAsync();
    }

    private static async Task SystemPhoneChecksAsync(string directory)
    {
        string nonce = new('a', 32);
        string reply = "SRAP-H1!" + nonce + ":0123456789abcdef:43210:1";
        var ip = IPAddress.Parse("192.168.173.41");
        Check(AndroidMdnsDiscovery.ParseHotspot(reply, nonce, ip) is { App.Pairing: true, Address: "192.168.173.41:43210" },
            "hotspot reply vector, arbitrary private gateway and port");
        Check(AndroidMdnsDiscovery.ParseHotspot(reply, new string('b', 32), ip) == null &&
            AndroidMdnsDiscovery.ParseHotspot(reply + "x", nonce, ip) == null &&
            AndroidMdnsDiscovery.ParseHotspot(reply.Replace("43210", "0"), nonce, ip) == null &&
            AndroidMdnsDiscovery.ParseHotspot(reply[..^1] + "0", nonce, ip)?.App?.Pairing == false, "nonce, bounds and pairing flag");
        Check(AndroidMdnsDiscovery.ManualApp("10.29.0.1:63780") != null &&
            AndroidMdnsDiscovery.ManualApp("127.0.0.1:5555") == null &&
            AndroidMdnsDiscovery.ManualApp("192.168.1.1:0") == null &&
            AndroidMdnsDiscovery.ManualApp("8.8.8.8:53") == null, "manual LAN endpoint validation");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "system-app.json");
        var settings = new AndroidAudioSettingsStore(file);
        string profile = Guid.NewGuid().ToString("N");
        byte[] samples = [0, 128, 0, 64];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        int starts = 0;
        Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> render = null!;
        async Task Pump(Stream output, CancellationToken cancel, Action<int, int> sent,
            Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> transform)
        {
            Interlocked.Increment(ref starts);
            render = transform;
            var first = render(samples);
            await output.WriteAsync(first, cancel);
            sent(first.Length, first.Length);
            await Task.Delay(Timeout.Infinite, cancel);
        }
        await using var fake = new FakeSystemOutput();
        var group = new PcmGroupLevel();
        AndroidPcmSource? other = null;
        SystemPhoneStream Build(CancellationToken token, AndroidAudioSettingsStore store) =>
            new(fake.Device, profile, "PC", () => { }, token, (source, endpoint, _) =>
            {
                if (endpoint != "other") throw new IOException("invalid output");
                other = source;
                return new FakePlayer();
            }, store, resolveGroupLevel: _ => group);
        using var stream = Build(ct, settings);
        var run = stream.RunAsync(fake, Pump);
        Check(fake.Stream.Length == 3840 && starts == 0, "only silent priming before ADB hardware confirmation");
        fake.Verified.SetResult();
        await stream.Ready.WaitAsync(ct);
        var app = stream.Playback;
        var outputs = (IMultiOutputAudioSession)app;
        string phone = AndroidOutputIdentity.FormatDeviceId(AndroidDeviceIdentity.Key(fake.Device), AndroidOutputSink.Current.Key);
        Check(stream.Playing && starts == 1 && app.State.OutputId == phone && app.Pcm?.LastPeak == 1f &&
            render(samples).Span.SequenceEqual(samples), "live app starts on the original phone, exact samples and a real peak");
        app.SetVolume(50);
        Check(render(samples).Span.SequenceEqual(new byte[] { 0, 192, 0, 32 }), "app gain scales only the outgoing copy");
        app.SetMute(true);
        Check(render(samples).Span.SequenceEqual(new byte[4]) && app.State.Volume == 50, "mute retains the app level");
        app.SetMute(false);
        group.Value = .5f;
        Check(render(samples).Span.SequenceEqual(new byte[] { 0, 224, 0, 16 }), "group and app volume multiply");
        group.Value = 1;
        await app.SetConfirmedOutputsAsync([phone, "other"], phone);
        Check(render(samples).Length == 4 && other?.SamplesWritten == 2 && outputs.GetOutputs().Length == 2, "canvas forward also receives the mix");
        await app.SetConfirmedOutputsAsync(["other", phone], "other");
        outputs.SetMirrorGain(phone, 50, false, false);
        Check(render(samples).Span.SequenceEqual(new byte[] { 0, 224, 0, 16 }) && app.State.OutputId == "other", "phone as a forward has independent gain");
        await app.SetOutputAsync("other");
        Check(render(samples).IsEmpty && other?.SamplesWritten > 0, "removing the phone wire stops only that branch");
        await app.SetOutputAsync(phone);
        Check(render(samples).Span.SequenceEqual(new byte[] { 0, 192, 0, 32 }) && starts == 1, "restoring the phone wire reuses the existing capture");
        try { await app.SetOutputAsync("missing"); } catch (IOException) { }
        Check(app.State.OutputId == phone && render(samples).Length == 4, "unavailable selection preserves the working output");
        fake.Abort(new IOException("unplugged"));
        try { await run.WaitAsync(ct); } catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        Check(run.IsCompleted && !stream.Playing && app.State.State == CaptureState.Idle, "disconnect retires every renderer");
        await using var refused = new FakeSystemOutput();
        using var rejected = Build(ct, settings);
        var pending = rejected.RunAsync(refused, Pump);
        refused.Verified.SetException(new IOException("route rejected"));
        try { await pending.WaitAsync(ct); } catch (IOException) { }
        Check(pending.IsFaulted && starts == 1, "rejected route never captures");
        await settings.FlushAsync();
        using var detached = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var restored = new AndroidAudioSettingsStore(file);
        using var removed = Build(detached.Token, restored);
        await using var verified = new FakeSystemOutput();
        verified.Verified.SetResult();
        var pendingStop = removed.RunAsync(verified, Pump);
        await removed.Ready.WaitAsync(ct);
        Check(removed.Key == stream.Key && removed.Id != stream.Id && removed.Playback.State.Volume == 50 &&
            restored.FindExternalAudio(stream.Key) is { Resume: false, Visible: false }, "stable automation identity, fresh session and no automatic capture");
        detached.Cancel();
        try { await pendingStop.WaitAsync(ct); } catch (OperationCanceledException) { }
        Check(pendingStop.IsCompleted && !ct.IsCancellationRequested, "retired attachment joins the pump");
        await restored.FlushAsync();
    }
}
