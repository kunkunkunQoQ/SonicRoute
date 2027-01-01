using SonicRoute;
using SonicRoute.Core;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Product;

internal static partial class Program
{
    private static void CheckRoutingSafety()
    {
        var dynamic = ShellInterest.Foreground | ShellInterest.Clipboard;
        var flags = ApplicationHost.ResidentInterest(dynamic);
        Check((flags & dynamic) == dynamic && flags.HasFlag(ShellInterest.Device)
            && !ApplicationHost.ResidentInterest(ShellInterest.None).HasFlag(ShellInterest.Foreground),
            "resident startup preserves requested hooks without adding unused foreground work");
        Endpoint[] mic = [new("one", "one")];
        bool rejected = false;
        try { ProductAudio.CheckedMicrophones(mic, false); }
        catch (InvalidOperationException) { rejected = true; }
        Check(rejected && ProductAudio.CheckedMicrophones(mic, true) == mic,
            "partial capture discovery cannot confirm a global mute");

        var dispatcher = new RefreshDispatcher { Closing = true };
        var config = ConfigService.Load();
        var groups = new AudioGroups(new ProductAudio(), config, dispatcher);
        string id = groups.Create("pending close");
        groups.Change(id, group => group with { Volume = 23 });
        groups.Dispose();
        ClearConfigurationCache();
        Check(ConfigService.Load().AudioGroups.Any(g => g.Id == id && g.Volume == 23),
            "closing owner still persists a rejected group save after final volume edit");

        var first = RouteCoordinator.EnterAsync("app:player").Result;
        var second = RouteCoordinator.EnterAsync("APP:PLAYER").AsTask();
        var third = RouteCoordinator.EnterAsync("app:player").AsTask();
        using var independent = RouteCoordinator.EnterAsync("app:other").Result;
        Check(!second.IsCompleted && !third.IsCompleted, "siblings wait behind the entire application write");
        first.Dispose();
        using var next = second.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        Check(!third.IsCompleted, "application writes keep FIFO order without blocking unrelated apps");
        next.Dispose();
        using var final = third.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        Check(!RouteCoordinator.MayRestore("app:player") && RouteCoordinator.MayRestore("app:free")
            && RouteCoordinator.TryBeginReset() == null, "passive restore and reset yield to explicit application changes");
        final.Dispose();
        independent.Dispose();
        using var reset = RouteCoordinator.TryBeginReset();
        var deferred = RouteCoordinator.EnterAsync("app:player").AsTask();
        Check(reset != null && !deferred.IsCompleted && !RouteCoordinator.MayRestore("app:free"),
            "global reset protects persisted and live state together");
        reset!.Dispose();
        deferred.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult().Dispose();

        const string key = "app:test-player";
        var identity = new PlaybackAppIdentity(key, 42);
        var older = new SavedPlaybackSelection(["old", "extra"], "old");
        AppIdentityRouteRegistry.RecordRoute(key, ["A"], "A");
        _ = RouteCoordinator.RestoreChoice(key, null, out var oldVersion);
        Check(RouteCoordinator.Commit(991, identity, ["B"], "B")
            && RouteCoordinator.RestoreChoice(key, SavedPlaybackStore.ReadAll().GetValueOrDefault(key), out _)?.Preferred == "B",
            "leaving a group replaces the live single endpoint even without a saved mirror");
        AppIdentityRouteRegistry.RecordRoute(key, ["A"], "A", saved: false);
        Check(RouteCoordinator.RestoreChoice(key, older, out var newVersion)?.Preferred == "A"
            && !ReferenceEquals(oldVersion, newVersion), "new live choice wins on save failure and rejects ABA restorations");
        Check(RouteCoordinator.Commit(991, identity, ["A", "extra"], "A")
            && SavedPlaybackStore.ReadAll()[key].Outputs.SequenceEqual(["A", "extra"]),
            "coordinated commit preserves additional outputs");
        var version = AppIdentityRouteRegistry.Read(key);
        string file = Path.Combine(AppDataRoot.DirectoryPath, "playback-outputs.json");
        using (var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            Check(!AppPlaybackRestore.ClearAsync().GetAwaiter().GetResult()
                && version != null && ReferenceEquals(version, AppIdentityRouteRegistry.Read(key))
                && SavedPlaybackStore.ReadAll()[key].Outputs.SequenceEqual(["A", "extra"]),
                "failed disk clear leaves live ownership and saved selections intact");
        Check(AppPlaybackRestore.ClearAsync().GetAwaiter().GetResult() && AppIdentityRouteRegistry.Read(key) == null
            && !SavedPlaybackStore.ReadAll().ContainsKey(key), "retry clears both stores after the writer releases its lock");
        AppIdentityRouteRegistry.RecordRoute(key, ["A"], "A");
        Check(RouteCoordinator.Commit(991, identity, ["default"], "default", reset: true)
            && !SavedPlaybackStore.ReadAll().ContainsKey(key) && AppIdentityRouteRegistry.Read(key) == null,
            "reset drops both runtime and persisted choices");
        Check(RouteFeedback.Notice("error: partial_output failed") == "failed",
            "partial sibling writes retain actionable feedback");
    }
}
