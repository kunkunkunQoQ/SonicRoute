using System.Collections.Concurrent;
using SonicRoute.Core;
using SonicRoute.AndroidAudio;

namespace SonicRoute;

/// <summary>
/// Process-tree parent/child deduplication for Process Loopback capture.
/// Windows Process Loopback (PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE)
/// captures the target PID and every descendant process; selecting only minimal
/// tree roots prevents double-capturing child audio processes (e.g. Chrome/Electron).
/// </summary>
internal static class ProcessTreeDeduplicator
{
    internal static int[] SelectCaptureRoots(IReadOnlyCollection<int> pids, Func<int, int, bool>? descendsFrom = null)
    {
        if (pids == null || pids.Count == 0) return [];
        var unique = pids.Where(p => p > 0).Distinct().OrderBy(p => p).ToArray();
        if (unique.Length <= 1) return unique;

        descendsFrom ??= AudioProcessTree.DescendsFrom;
        var roots = new List<int>(unique.Length);
        for (int i = 0; i < unique.Length; i++)
        {
            int candidate = unique[i];
            bool coveredByAncestor = false;
            for (int j = 0; j < unique.Length; j++)
            {
                if (i == j) continue;
                int other = unique[j];
                if (descendsFrom(candidate, other))
                {
                    // Guard against theoretical cycle/PID-reuse symmetry: keep smaller PID as tie-breaker.
                    if (descendsFrom(other, candidate) && candidate < other) continue;
                    coveredByAncestor = true;
                    break;
                }
            }
            if (!coveredByAncestor) roots.Add(candidate);
        }
        return roots.Count > 0 ? roots.ToArray() : [unique[0]];
    }

    internal static bool IsCoveredByAny(int candidatePid, IEnumerable<int> activeRootPids, Func<int, int, bool>? descendsFrom = null)
    {
        if (candidatePid <= 0) return false;
        descendsFrom ??= AudioProcessTree.DescendsFrom;
        foreach (int root in activeRootPids)
        {
            if (root <= 0 || root == candidatePid) continue;
            if (descendsFrom(candidatePid, root)) return true;
        }
        return false;
    }
}

/// <summary>
/// Stores output selections by application identity. Sibling PIDs are resolved
/// from live sessions when a route is applied or restored.
/// </summary>
internal static class AppIdentityRouteRegistry
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;

    // Published once, never mutated. Reference identity distinguishes A -> B -> A
    // for a restore queued before the user's second selection of A.
    internal sealed record RouteRecord(SavedPlaybackSelection Desired, bool Saved);
    private static readonly ConcurrentDictionary<string, RouteRecord> ByAppKey = new(Ids);

    internal static bool HasActiveRoutes => !ByAppKey.IsEmpty;

    internal static void RecordRoute(string? appKey, string[] outputs, string preferredPrimary, bool saved = true)
    {
        if (string.IsNullOrWhiteSpace(appKey) || outputs == null || outputs.Length == 0) return;
        ByAppKey[appKey.Trim()] = new(new SavedPlaybackSelection(outputs, preferredPrimary), saved);
    }

    internal static RouteRecord? Read(string key) => ByAppKey.GetValueOrDefault(key);

    internal static void ForgetApp(string? appKey)
    {
        if (string.IsNullOrWhiteSpace(appKey)) return;
        ByAppKey.TryRemove(appKey.Trim(), out _);
    }

    internal static void ClearAll() => ByAppKey.Clear();

    internal static bool TryGetActiveRoute(string? appKey, out string[] outputs, out string preferredPrimary)
    {
        outputs = [];
        preferredPrimary = "";
        if (string.IsNullOrWhiteSpace(appKey) || !ByAppKey.TryGetValue(appKey.Trim(), out var record))
            return false;
        outputs = record.Desired.Outputs.ToArray();
        preferredPrimary = record.Desired.Preferred;
        return outputs.Length > 0;
    }

    internal static int[] FindSiblingPids(string appKey, int excludePid, IEnumerable<int> candidatePids, Func<int, string?> readAppKey)
    {
        if (string.IsNullOrWhiteSpace(appKey)) return [];
        var matches = new List<int>();
        foreach (int pid in candidatePids)
        {
            if (pid <= 0 || pid == excludePid) continue;
            string? key = readAppKey(pid);
            if (key != null && Ids.Equals(key, appKey)) matches.Add(pid);
        }
        return matches.ToArray();
    }
}
