using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Product;
using SonicRoute.Native.Audio;

internal static partial class Program
{
    private static void CheckViewVolumes()
    {
        static AudioAppInfo Local(uint pid) => new() { ProcessId = pid, ProcessName = $"app{pid}" };
        foreach (int count in new[] { 1, 10, 30 })
        {
            var rows = Enumerable.Range(1, count).Select(i => Local((uint)i)).ToList();
            var batch = ProductAudio.ColdPlaybackPids(rows, null, _ => false);
            Check(count == 1 ? batch == null : batch != null && batch.SetEquals(Enumerable.Range(1, count)),
                $"cold refresh of {count} apps selects one batch only for multiple misses");
            Check(ProductAudio.ColdPlaybackPids(rows, null, _ => true) == null,
                $"warm refresh of {count} apps skips batch discovery");
            Check(ProductAudio.ColdPlaybackPids(rows, null, pid => pid != 1) == null,
                $"a single miss among {count} apps stays on the normal read path");
        }
        var panel = new AppConfig { HiddenPanelApps = ["APP3"] };
        List<AudioAppInfo> mixed = [Local(1), Local(2), Local(2), Local(3), Local(4), Local(0), Local(uint.MaxValue),
            new() { ProcessId = 5, AudioGroupId = "bus" },
            new() { ProcessId = 6, ExternalSourceId = "plugin:source" },
            new() { ProcessId = 7, ExternalSourceId = "phone:source" }];
        var pids = ProductAudio.ColdPlaybackPids(mixed, panel, pid => pid == 4);
        Check(pids != null && pids.SetEquals([1, 2]),
            "panel skips hidden, cached, duplicate, group, external and invalid PIDs");
        Check(ProductAudio.ColdPlaybackPids(mixed, null, pid => pid == 4)?.SetEquals([1, 2, 3]) == true,
            "canvas keeps apps hidden only from the panel");
        var snapshot = new ProductAudio.ViewVolumes(new ProductAudio(), [1]);
        Check(snapshot.Read(Local(1)) is { Count: 0, Percent: -1, Muted: false },
            "a missing render session is unavailable without a second scan");
        CheckAppRead();
        CheckVolumeExpiry();
    }

    private static void CheckAppRead()
    {
        var audio = new ProductAudio();
        List<AudioAppInfo> apps = [new() { ProcessId = 101 }, new() { ProcessId = 102 }];
        Endpoint[] outputs = [new("output", "Speakers")];
        Endpoint[] inputs = [new("input", "Mic")];
        ProductAudio.AppRead Start(AppConfig? panel = null)
        {
            var read = new ProductAudio.AppRead(panel);
            read.Begin(audio);
            read.RecordDevices(Flow.Render, new(outputs, DeviceNotificationHub.Revision, true));
            read.RecordDevices(Flow.Capture, new(inputs, DeviceNotificationHub.Revision, true));
            return read;
        }

        var first = Start();
        Check(first.ViewLevels(audio) == null, "an unfinished catalog cannot establish a missing playback session");
        first.Publish(apps);
        var joined = new ProductAudio.AppRead();
        joined.Join(audio, first, apps);
        Check(first.ViewLevels(audio) is { } levels && ReferenceEquals(levels, joined.ViewLevels(audio)) &&
            ReferenceEquals(levels, joined.PluginLevels(audio)) && joined.Devices(Flow.Render) == outputs &&
            joined.Devices(Flow.Capture) == inputs, "overlapping views and JSON plugins share one complete read");
        var different = new ProductAudio.AppRead();
        different.Join(audio, first, [.. apps]);
        Check(different.ViewLevels(audio) == null, "a newer catalog cannot adopt an older walk");
        var filtered = Start(new() { HiddenPanelApps = ["hidden"] });
        filtered.Publish(apps);
        different.Join(audio, filtered, apps);
        Check(different.ViewLevels(audio) == null, "panel exclusions never become plugin or canvas misses");
        audio.PublishVolumeUpdate(VolumeUpdate.App("windows:101", new(48, false, 1)));
        Check(first.ViewLevels(audio) == null && joined.ViewLevels(audio) == null, "a volume confirmation expires both readers");
        var changed = Start();
        changed.Publish(apps);
        AudioTopologyService.SessionCreated();
        Check(changed.ViewLevels(audio) == null, "a new session invalidates absence without waiting for catalog timeout");
        var unplugged = Start();
        DeviceNotificationHub.Invalidate();
        unplugged.Publish(apps);
        Check(unplugged.ViewLevels(audio) == null, "a device change during enumeration rejects merged levels");
        var view = new ProductAudio.ViewVolumes(audio, null,
            new Dictionary<int, ProductAudio.PlaybackLevel> { [101] = new(42, true, 2) });
        Check(view.Read(apps[0]) is { Percent: 42, Muted: true, Count: 2 } &&
            view.Read(apps[1]) is { Percent: -1, Muted: false, Count: 0 },
            "a playback primary retains its sibling count and capture alone has no playback level");
    }

    private static void CheckVolumeExpiry()
    {
        using var apartment = new MtaScope();
        int before = MtaLifetime.Active;
        var cache = new VolumeGroupCache();
        try
        {
            lock (cache)
            {
                for (int i = 1; i <= 64; i++) cache.Add(new VolumeGroup(i), Flow.Render);
                Check(cache.Count == 64 && cache.Find(1, Flow.Render) != null, "64 cached volume groups fit");
                cache.Add(new VolumeGroup(2), Flow.Capture);
                Check(cache.Count == 64 && cache.Find(1, Flow.Render) == null &&
                    cache.Find(2, Flow.Render) != null && cache.Find(2, Flow.Capture) != null &&
                    MtaLifetime.Active == before + 64, "65th group evicts only the oldest and keeps the two flows distinct");
                cache.Remove(2, Flow.Capture);
                Check(cache.Count == 63 && cache.Find(2, Flow.Render) != null, "targeted capture refresh preserves playback");
                cache.Clear();
                Check(cache.Count == 0 && MtaLifetime.Active == before, "invalidation releases all apartment cookies");
                cache.Add(new VolumeGroup(3), Flow.Render);
                Thread.Sleep(5100);
                Check(MtaLifetime.Active == before + 1, "expiry waits while a volume transaction holds its group");
            }
            Check(SpinWait.SpinUntil(() => { lock (cache) return cache.Count == 0; }, 4000)
                && MtaLifetime.Active == before, "one-shot expiry after reuse releases an idle group without another lookup");
        }
        finally { lock (cache) cache.Clear(); }
    }
}
