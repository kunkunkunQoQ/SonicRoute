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
        Check(RouteFeedback.Notice("error: partial_output failed") == "failed",
            "partial sibling writes retain actionable feedback");
    }
}
