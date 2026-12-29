using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Product;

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
    }
}
