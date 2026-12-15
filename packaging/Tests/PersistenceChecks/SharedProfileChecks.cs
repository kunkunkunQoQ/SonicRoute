#if NET10_0_OR_GREATER
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Core.Models;

internal static partial class Program
{
    private static void GroupTransactions(AppConfig live)
    {
        const string Key = "APP:GROUP-CHECK";
        var member = new GroupMember(Key, "Fixture") { Forwards = [] };
        var a = new AudioGroup { Name = "A", Volume = 80, Members = [member] };
        var b = new AudioGroup { Name = "B", Volume = 25, Muted = true };
        static AppConfig Disk() => JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigService.ConfigPath))!;
        static bool Owns(AppConfig config, string group)
        {
            var state = config.ReadPlaybackRoutes();
            return state.Members.Count == 1 && state.Members.TryGetValue(Key, out var entry) &&
                entry.Group.Id == group && ReferenceEquals(entry.Group, state.Groups.Single(g => g.Id == group)) &&
                state.Groups.Sum(g => g.Members.Length) == 1 && state.Pending == null;
        }
        foreach (bool reverse in new[] { false, true })
        {
            live.AudioGroups = reverse ? [b, a] : [a, b];
            Check(ConfigService.TryCommit(live), "save group transaction baseline");
            var before = live.ReadPlaybackRoutes();
            bool rejected = false;
            try { live.TryPublishPlaybackRoutes(before, [a, b with { Members = [member] }], null); }
            catch (ArgumentException) { rejected = true; }
            Check(rejected && ReferenceEquals(before, live.ReadPlaybackRoutes()), "reject duplicate before publication");
            bool Move()
            {
                var state = live.ReadPlaybackRoutes();
                var next = state.Groups.Select(g => g with { Members = g.Id == b.Id ? [member] : [] }).ToArray();
                return live.TryPublishPlaybackRoutes(state, next, null);
            }
            using (var hold = File.Open(ConfigService.BackupPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                live.VolumeStep = 9;
                Check(!ConfigService.TryCommit(live) && Owns(live, a.Id), "rollback unrelated owner setting with membership intact");
                Check(Move() && Owns(live, b.Id), "stable ID move regardless of array order");
                ConfigService.QueueSave(live);
                ConfigService.FlushPendingSaves();
                Check(Owns(live, a.Id) && Owns(Disk(), a.Id), "failed queued transfer restores exactly one owner");
                Check(!live.TryPublishPlaybackRoutes(before, [a, b], null), "stale generation cannot win after rollback");
            }
            live.VolumeStep = 11;
            Check(ConfigService.TryCommit(live) && Move() && ConfigService.TryCommit(live) &&
                Owns(live, b.Id) && Owns(Disk(), b.Id), "retry owns only B in memory and on disk");
        }

        // A queue-only slider must not require an unrelated synchronous commit
        // to recover from a sibling edit, or silently clobber that edit on retry.
        var peer = Disk();
        peer.AudioGroups = peer.AudioGroups.Select(g => g.Id == b.Id ? g with { Volume = 39, Muted = false } : g).ToArray();
        File.WriteAllText(ConfigService.ConfigPath, JsonSerializer.Serialize(peer));
        void QueueVolume(int value)
        {
            live.AudioGroups = live.AudioGroups.Select(g => g.Id == b.Id ? g with { Volume = value, Muted = true } : g).ToArray();
            ConfigService.QueueSave(live);
            ConfigService.FlushPendingSaves();
        }
        QueueVolume(23);
        Check(Owns(live, b.Id) && live.ReadPlaybackRoutes().Members[Key].Group is { Volume: 39, Muted: false } &&
            Disk().AudioGroups.Single(g => g.Id == b.Id) is { Volume: 39, Muted: false },
            "queued same-group conflict refreshes the committed sibling state");
        live.VolumeStep = 14;
        ConfigService.QueueSave(live);
        ConfigService.FlushPendingSaves();
        Check(Disk().VolumeStep == 14 && Disk().AudioGroups.Single(g => g.Id == b.Id).Volume == 39,
            "unrelated queued retry cannot overwrite the sibling edit");
        QueueVolume(24);
        Check(Owns(live, b.Id) && Disk().AudioGroups.Single(g => g.Id == b.Id) is { Volume: 24, Muted: true },
            "new explicit edit succeeds without a synchronous save");

        // A sibling commits a direct route while the local owner is editing group state.
        peer = Disk();
        peer.AudioGroups = peer.AudioGroups.Select(g => g with { Members = [] }).ToArray();
        peer.PendingPlaybackRoutes = [new(Key, "fixture-endpoint", null, [])];
        File.WriteAllText(ConfigService.ConfigPath, JsonSerializer.Serialize(peer));
        live.AudioGroups = [a, b];
        bool Direct(AppConfig c) => c.ReadPlaybackRoutes().Members.Count == 0 &&
            c.PendingPlaybackRoutes is [{ Key: Key, Output: "fixture-endpoint" }];
        Check(!ConfigService.TryCommit(live, out bool conflict) && conflict && Direct(live) && Direct(Disk()),
            "reject conflicting grouped + pending handoff and pick up sibling ownership");
        live.VolumeStep = 12;
        Check(ConfigService.TryCommit(live) && Direct(Disk()), "unrelated retry preserves the pending direct route");
    }

    // Run in a fresh process with SONICROUTE_DATA_DIRECTORY pointing to an empty folder.
    private static void SharedProfileChecks(bool busy)
    {
        Directory.CreateDirectory(AppDataRoot.DirectoryPath);
        string path = ConfigService.ConfigPath;
        if (File.Exists(path)) throw new IOException("Expected an empty shared-profile fixture.");
        File.WriteAllText(path, """{"FixedAppName":"saved"}""");
        if (busy)
        {
            string key = @"Global\SonicRoute.Settings." + Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));
            using var acquired = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                using var mutex = new Mutex(false, key);
                mutex.WaitOne();
                try { acquired.Set(); release.Wait(); } finally { mutex.ReleaseMutex(); }
            });
            holder.Start(); acquired.Wait();
            try
            {
                Check(ConfigService.Load().FixedAppName == "saved",
                    "cold start can read committed settings while sibling owns the writer lease");
            }
            finally { release.Set(); holder.Join(); }
            var owner = ConfigService.Load();
            owner.FixedAppName = "next";
            Check(ConfigService.TryCommit(owner), "commits resume after sibling releases the writer");
            GroupTransactions(owner);
            return;
        }

        var live = ConfigService.Load();
        var external = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path))!;
        external.HiddenPanelApps.Add("sibling.exe");
        File.WriteAllText(path, JsonSerializer.Serialize(external));
        live.FixedAppName = "merged";
        Check(ConfigService.TryCommit(live), "disjoint sibling and local edits saved");
        live.FixedAppName = "uncommitted export edit";
        string saved = File.ReadAllText(path);
        var portable = JsonSerializer.Deserialize<AppConfig>(ConfigService.CaptureExportSnapshot())!;
        Check(portable.FixedAppName == live.FixedAppName && portable.HiddenPanelApps.Contains("sibling.exe"),
            "export contains sibling's persisted and owner's current fields");
        Check(File.ReadAllText(path) == saved && !live.HiddenPanelApps.Contains("sibling.exe"),
            "export is read-only and does not publish sibling data to live state");
        var colliding = JsonSerializer.Deserialize<AppConfig>(saved)!;
        colliding.FixedAppName = "sibling's new value";
        string changed = JsonSerializer.Serialize(colliding);
        File.WriteAllText(path, changed);
        bool conflict = false;
        try { _ = ConfigService.CaptureExportSnapshot(); } catch (IOException) { conflict = true; }
        Check(conflict && live.FixedAppName == "uncommitted export edit" && File.ReadAllText(path) == changed,
            "conflicting export fails closed without changing either owner's settings");
    }
}
#endif
