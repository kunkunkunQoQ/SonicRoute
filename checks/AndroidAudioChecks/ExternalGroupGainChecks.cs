using System.Runtime.InteropServices;
using SonicRoute.AirPlay;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    // Real decoder/queues and output selection, no physical transport or speaker.
    private static async Task CheckExternalGroupGainAsync()
    {
        static float[] Drain(AndroidPcmSource pcm)
        {
            var bytes = new byte[pcm.BufferedSamples * sizeof(float)];
            if (bytes.Length != 0) pcm.Read(bytes, 0, bytes.Length);
            return MemoryMarshal.Cast<byte, float>(bytes).ToArray();
        }
        static bool Scaled(float[] samples, float[] original, float gain) =>
            original.Length > 0 && original.Length == samples.Length &&
            original.Zip(samples, (x, y) => gain == 0 ? y == 0 : Math.Abs(x * gain - y) < 0.000001f).All(ok => ok);

        var device = new AndroidDevice("links-fixture", "Fixture", "device", true, "stable-fixture");
        var app = new AndroidApp("fixture.music", "Music", 1001, "media");
        var wire = BuildWire();
        var control = new AndroidPcmSource { SmartVolume = false, Volume = 1 };
        try { await new ScrcpyOpusReceiver().ReceiveAsync(new MemoryStream(wire), control, () => { }, default); }
        catch (EndOfStreamException) { }
        var decoded = Drain(control);
        Check(decoded.Length == 8976 && decoded.Any(x => Math.Abs(x) > 0.1f), "unattenuated Opus control is non-silent");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var outputs = new Dictionary<string, AndroidPcmSource>();
        var modes = new List<bool>();
        var starts = new List<(float Gain, float Volume)>();
        float level = 0;
        float? groupMirror = 0.25f;
        var gain = new PcmGroupLevel(id => (Volatile.Read(ref level), id == "extra" ? groupMirror : null));
        bool rejectNext = false;
        Action? duringSwitch = null;
        int active = 0;
        await using var source = new AndroidAudioSession(() =>
        {
            if (rejectNext) { rejectNext = false; return new RejectedTransport(); }
            return new FakeTransport(wire, () => active--, mode =>
            {
                active++;
                modes.Add(mode);
                duringSwitch?.Invoke();
            });
        }, (pcm, id) =>
        {
            outputs[id!] = pcm;
            return new StartupPlayer(() => starts.Add((pcm.GroupGain, pcm.Volume)), () => { });
        });
        source.ResolveGroupLevel = (_, candidate) => candidate.Package == app.Package ? gain : new();
        source.SetMirrorGainResolver((_, _, _) => (50, false));
        source.SetSmartVolume(false);
        source.SetVolume(40);
        await ((IMultiOutputAudioSession)source).SetOutputsAsync(["main", "extra"]);
        await source.StartAsync(device, app, false, deadline.Token);

        void First(string description, float primary, float extra)
        {
            var samples = Drain(source.Pcm!);
            var mirror = Drain(outputs["extra"]);
            Check(active == 1 && Scaled(samples, decoded, primary) && Scaled(mirror, decoded, extra), description);
        }
        First("first decoded primary and mirrored frames start muted", 0, 0);
        Check(starts.All(s => s == (0, 0.4f)), "cold players see the saved app level and group mute before Play");
        const string original = AndroidAudioSession.SourcePhoneOutputId;
        duringSwitch = () => { Volatile.Write(ref level, 0.25f); source.SetVolume(50); };
        await source.RestoreOutputsAsync(["main", "extra", original], () => true, "main");
        First("keep-original recapture reads a concurrent level change; per-mirror override replaces saved gain", 0.125f, 0.03125f);
        Check(starts[^1] == (0.25f, 0.5f), "replacement player has the effective level before Play");
        duringSwitch = () => { Volatile.Write(ref level, 1); source.SetMute(true); };
        await source.RestoreOutputsAsync(["main", "extra"], () => true, "main");
        First("leaving keep-original cannot unmute the app during recapture", 0, 0);
        source.SetMute(false);
        groupMirror = 0;
        duringSwitch = null;
        await source.RestoreOutputsAsync(["main", "extra", original], () => true, "main");
        First("a muted group forward is silent on its first block at normal primary gain", 0.5f, 0);

        level = 0;
        rejectNext = true;
        try
        {
            await source.RestoreOutputsAsync(["main", "extra"], () => true, "main");
            throw new InvalidOperationException("Failed capture unexpectedly accepted.");
        }
        catch (IOException) { }
        First("failed recapture restores the original muted stream and its mirror", 0, 0);
        Check(source.UsesSourcePhonePlayback && modes.SequenceEqual([false, true, false, true, true]),
            "rollback retains keep-original without a second simultaneous capture");

        level = 0.25f;
        groupMirror = null;
        string speaker = AndroidOutputIdentity.FormatDeviceId(AndroidDeviceIdentity.Key(device), "speaker");
        await source.RestoreOutputsAsync([speaker, "extra"], () => true, speaker);
        First("warm phone player and preserved mirror inherit the live group level exactly once", 0.125f, 0.0625f);
        await source.StopAsync();
        level = 0;
        await source.StartAsync(device, app, false, deadline.Token);
        First("full restart rebinds the app before its first decoded PCM", 0, 0);
        await source.StopAsync();
        await source.StartAsync(device, app with { Package = "fixture.other", Uid = 1002 }, false, deadline.Token);
        First("a different app cannot inherit the retired source's mute", 0.5f, 0.25f);
        await source.StopAsync();
        Check(active == 0, "all recapture transports released");

        await using var shared = new AirPlayAudioOutput("Fixture", () => { }, () => { },
            (pcm, id, _) => { outputs[id!] = pcm; return new FakePlayer(); },
            _ => throw new InvalidOperationException("Unexpected default"), deadline.Token,
            resolveOutputs: _ => ["main", "extra"], resolveMirrorGain: (_, _) => (50, false),
            resolveGroupLevel: _ => gain);
        shared.SetVolume(50);
        await shared.StartConfirmedAsync(deadline.Token);
        var raw = Enumerable.Repeat(0.2f, 960).ToArray();
        foreach (float value in new[] { 0f, 0.25f, 1f })
        {
            level = value;
            shared.Write(raw, AndroidPcmSource.SampleRate);
            Check(Scaled(Drain(outputs["main"]), raw, value * 0.5f) &&
                Scaled(Drain(outputs["extra"]), raw, value * 0.25f), $"shared external player, group {value:P0}");
        }
        var smart = new AndroidPcmSource { SmartVolume = true, Volume = 1, GroupLevel = gain };
        smart.Write(raw);
        Check(Drain(smart).Any(s => s > 0), "smart gain control is audible");
        level = 0;
        smart.Write(raw);
        Check(Scaled(Drain(smart), raw, 0), "smart gain does not fade through mute");
    }
}