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
        CheckVolumeExpiry();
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
