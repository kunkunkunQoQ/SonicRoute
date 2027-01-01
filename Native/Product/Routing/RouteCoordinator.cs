using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Product;

namespace SonicRoute;

// An application can have several independent audio PIDs. Serialize the entire
// decision (including propagation), without holding a PID gate while waiting
// for another PID. Only active applications occupy this queue.
internal static class RouteCoordinator
{
    private static readonly Dictionary<string, Turn> Tails = new(StringComparer.OrdinalIgnoreCase);

    private static Turn? _reset;

    internal sealed class Turn(string? key) : IDisposable
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Rescan;
        internal Task Completed => _done.Task;
        public void Dispose()
        {
            bool refresh;
            lock (Tails)
            {
                if (_done.Task.IsCompleted) return;
                if (key == null) _reset = null;
                else if (Tails.GetValueOrDefault(key) == this) Tails.Remove(key);
                _done.SetResult();
                refresh = Rescan;
            }
            if (refresh) AppPlaybackRestore.EnsureWatchingActiveIdentities();
        }
    }

    internal static async ValueTask<Turn> EnterAsync(string key)
    {
        var turn = new Turn(key);
        Turn? previous;
        lock (Tails)
        {
            previous = Tails.GetValueOrDefault(key) ?? _reset;
            Tails[key] = turn;
        }
        if (previous != null) await previous.Completed.ConfigureAwait(false);
        return turn;
    }

    // Reset is exclusive. Never block the host waiting on an in-flight selection.
    internal static Turn? TryBeginReset()
    {
        lock (Tails)
            return _reset != null || Tails.Count != 0 ? null : _reset = new Turn(null);
    }

    internal static bool MayRestore(string key)
    {
        lock (Tails)
        {
            if ((Tails.GetValueOrDefault(key) ?? _reset) is not { } busy) return true;
            busy.Rescan = true;
            return false;
        }
    }

    internal static SavedPlaybackSelection? RestoreChoice(string key, SavedPlaybackSelection? persisted,
        out AppIdentityRouteRegistry.RouteRecord? version)
    {
        version = AppIdentityRouteRegistry.Read(key);
        // A failed save must not push an older disk choice into a sibling.
        // Successfully saved phone routes use their persistent device IDs.
        return version is { Saved: false } ? version.Desired : persisted ?? version?.Desired;
    }

    internal static bool Commit(int pid, PlaybackAppIdentity? identity, string[] outputs, string primary, bool reset = false)
    {
        bool saved = AppPlaybackRestore.Save(pid, identity, outputs, primary);
        if (identity is { } app)
        {
            if (reset && saved) AppIdentityRouteRegistry.ForgetApp(app.Key);
            else AppIdentityRouteRegistry.RecordRoute(app.Key, outputs, primary, saved);
        }
        return saved;
    }

    internal static async Task<ControlReply> SelectAsync(int pid, string[] outputs, string preferred, bool nativeIfUnmanaged)
    {
        var identity = PlaybackAppIdentity.Read(pid);
        using var turn = await EnterAsync(identity?.Key ?? "windows:" + pid).ConfigureAwait(false);
        if (PlaybackAppIdentity.Read(pid) != identity) return new("error: stale_process");
        var app = new AudioAppInfo { ProcessId = (uint)pid };
        if (PcRoutingApi.Groups is { } groups &&
            await groups.SelectInTurnAsync(app, preferred, nativeIfUnmanaged ? null : outputs).ConfigureAwait(false) is { } grouped)
            return grouped;
        if (AudioGroup.IsTarget(preferred) || outputs.Any(AudioGroup.IsTarget)) return new("error: invalid_group_target");
        var result = await AppPlaybackOutputs.SetAsync(app, outputs, preferred, nativeIfUnmanaged, identity).ConfigureAwait(false);
        if (identity != null) turn.Rescan = true;
        if (!result.Success && result.HResult == AppPlaybackOutputs.PartialFailure)
            return new("error: partial_output " + result.Message);
        if (result.Success && result.HResult == 1) return new(RouteFeedback.NotSaved + result.Message);
        return new(result.Success ? "ok" : $"error: 0x{result.HResult:X8} {result.Message}");
    }
}
