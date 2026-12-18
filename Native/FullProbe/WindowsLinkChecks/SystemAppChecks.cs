using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Product;

internal static class SystemAppChecks
{
    internal static async Task RunAsync(string root)
    {
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("Use an empty test directory.");
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY", root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        var owner = new PlaybackFixtureThread();
        var config = new AppConfig();
        await using var adb = new FakeAdbServer();
        using var phone = new PhonePreview(Path.Combine(root, "phone"), null!, owner, config,
            adbFixture: new AdbSocketClient(adb.EndPoint)) { SystemCapture = Samples };
        using var audio = new ProductAudio();
        using var bridge = new ExternalAudioBridge(() => phone, () => phone, () => null, () => { }, preferences: phone.Settings);
        audio.ExternalAudio = bridge;
        audio.Start(false, config, owner);
        var rules = new ProductAutomation(null!, null!, config, new FeedbackState(), audio);
        var device = (await phone.Discovery.ReadAsync(ct)).Single(d => d.State == "device");
        phone.Store.RememberDevice(device);
        phone.Connections.ObserveCurrent();
        string profile = phone.Store.Profile.Id;
        string key = ExternalAudioPreference.SystemPrefix + profile;
        int notifications = 0;
        phone.AudioSourcesChanged += () => Interlocked.Increment(ref notifications);
        phone.SystemPlaybackFailed += (_, error) => Console.Error.WriteLine(error);
        Check(!rules.ExternalApps().Any(a => a.ProcessName == key), "no session before drop");
        await phone.StartSystemAsync(profile, device).WaitAsync(ct);
        await phone.StartSystemAsync(profile, device).WaitAsync(ct);
        var app = audio.Apps(false, includeOfflineExternal: true).Single(a => a.ProcessName == key);
        Check(app.HasActiveSession && !app.IsExternalOffline && bridge.IsQuickPanelSourceVisible(app, config) &&
            bridge.GetExternalGlyph(app) != null, "one visible app after repeated drops");
        Check(rules.ExternalApps().Single(a => a.ProcessName == key).ExternalSourceId == app.ExternalSourceId &&
            audio.Groups.Key(app) == "ext:" + key && notifications > 0, "common group and rule identity");
        string current = AndroidOutputIdentity.FormatDeviceId(AndroidDeviceIdentity.Key(device), "current");
        string speaker = AndroidOutputIdentity.FormatDeviceId(AndroidDeviceIdentity.Key(device), "speaker");
        Check(audio.GetSelectedOutputs(app).SequenceEqual([current]) &&
            audio.RenderDevicesWithPhone(app, windows: []).Any(d => d.Id == speaker), "canvas output and phone choices");
        async Task Apply(AutoRuleAction action, string target = "")
        {
            var step = new AutoRuleStep { Action = action, TargetApp = key, Volume = 37, TargetDeviceId = target };
            Check(await rules.ExecuteStepAsync(step, null, ct), "execute " + action);
        }
        await Apply(AutoRuleAction.SetAppVolume);
        await Apply(AutoRuleAction.ToggleAppMute);
        Check(audio.Volume(app) is { Percent: 37, Muted: true }, "rule controls the live mixer");
        await Apply(AutoRuleAction.ToggleAppMute);
        await Apply(AutoRuleAction.SetAppOutput, speaker);
        Check(audio.GetSelectedOutputs(app).SequenceEqual([speaker]), "route readback");
        var active = phone.SystemStream(profile)!;
        await bridge.AddSystemPhoneAsync(active, device);
        Check(audio.GetSelectedOutputs(app).SequenceEqual([speaker]), "repeated drop preserves the selected phone route");
        var route = await bridge.SetExternalOutputsAsync(app, [speaker, current], speaker);
        Check(route.Text == "ok" && audio.GetSelectedOutputs(app).Length == 2, "canvas multi-output " + route.Text);
        await bridge.StopExternalSourceAsync(app).WaitAsync(ct);
        Check(rules.ExternalApps().All(a => a.ProcessName != key) && bridge.FindSession(app.ExternalSourceId) == null,
            "stop withdraws the live session");
        await phone.StartSystemAsync(profile, device).WaitAsync(ct);
        var next = audio.Apps().Single(a => a.ProcessName == key);
        await bridge.StopExternalSourceAsync(app);
        Check(next.Identity == app.Identity && next.ExternalSourceId != app.ExternalSourceId &&
            audio.Volume(next).Percent == 37, "reconnect preserves rule identity and rejects stale actions");
        await bridge.StopExternalSourceAsync(next).WaitAsync(ct);
        await phone.Settings.FlushAsync();

        static async Task Samples(Stream output, CancellationToken cancel, Action<int, int> sent,
            Func<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> render)
        {
            byte[] samples = [0, 64, 0, 32];
            while (true)
            {
                var bytes = render(samples);
                if (!bytes.IsEmpty) { await output.WriteAsync(bytes, cancel); sent(bytes.Length, bytes.Length); }
                await Task.Delay(20, cancel);
            }
        }
        static void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }
    }
}
