using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed partial class ProductAudio
{
    // Negative results belong to this refresh only. Writes and subsequent reads
    // must be able to discover a session that appeared just after the scan.
    internal readonly struct ViewVolumes(ProductAudio audio, HashSet<int>? absent,
        IReadOnlyDictionary<int, PlaybackLevel>? levels = null)
    {
        internal VolumeState Read(AudioAppInfo app)
        {
            if (app.IsExternal || app.AudioGroupId != null || app.ProcessId is 0 or > int.MaxValue)
                return audio.Volume(app);
            int pid = (int)app.ProcessId;
            if (levels != null)
            {
                // A group's displayed level is logical, not the attenuated session value.
                if (audio.Groups is { NeedsWatch: true } groups && groups.ControlsPlayback(pid))
                    return audio.Volume(app);
                return levels.TryGetValue(pid, out var value)
                    ? new(value.Percent, value.Muted, value.Count) : new(-1, false, 0);
            }
            return absent?.Contains(pid) == true ? new(-1, false, 0) : audio.Volume(app);
        }
    }

    internal ViewVolumes PrepareViewVolumes(List<AudioAppInfo> apps, AppRead read, AppConfig? panel = null)
    {
        if (read.ViewLevels(this) is { } levels) return new(this, null, levels);
        if (apps.Count < 2) return new(this, null);
        try
        {
            HashSet<int>? cold;
            lock (_volumeGate)
            {
                if (_disposed) return new(this, null);
                cold = ColdPlaybackPids(apps, panel, HasCachedPlayback);
            }
            if (cold == null) return new(this, null);

            // Never take the group session lock under _volumeGate.
            if (Groups is { NeedsWatch: true } groups) cold.RemoveWhere(groups.ControlsPlayback);
            if (cold.Count < 2) return new(this, null);

            using var apartment = new MtaScope();
            lock (_volumeGate)
            {
                if (_disposed) return new(this, null);
                // Another view (or a write) may have filled the cache in the meantime.
                cold.RemoveWhere(HasCachedPlayback);
                if (cold.Count < 2) return new(this, null);
                _volumeGate.RemoveExpired();
                foreach (int pid in cold) _volumeGate.Remove(pid, Flow.Render);
                if (_volumeGate.Count + cold.Count > VolumeGroupCache.Capacity) return new(this, null);
                if (!TryLoadPlaybackGroups(cold)) return new(this, null);
                cold.RemoveWhere(pid => _volumeGate.Find(pid, Flow.Render) != null);
                return new(this, cold.Count == 0 ? null : cold);
            }
        }
        catch (Exception error)
        {
            // Let the ordinary per-row path isolate device or apartment failures.
            ExceptionDiagnostics.RecordRateLimited("ViewVolumes.Prepare", error);
            return new(this, null);
        }
    }

    // Called under _volumeGate. Discard an incomplete pass before any writer
    // can see a partial set of sessions for a process.
    private bool TryLoadPlaybackGroups(HashSet<int> cold)
    {
        bool complete = false;
        try
        {
            using var devices = new Endpoints();
            Action<uint, uint, Com> addSession = (p, state, control) =>
            {
                if (state == 2 || p > int.MaxValue || !cold.Contains((int)p)) return;
                int pid = (int)p;
                var group = _volumeGate.Find(pid, Flow.Render);
                if (group == null)
                    _volumeGate.Add(group = new VolumeGroup(pid), Flow.Render);
                // Keep every instance in enumeration order, just as GetGroup does.
                group.Sources.Add(control.Query(Endpoints.SimpleVolume));
            };
            // Active() skips unreadable devices, which would produce false misses.
            // ForEachActiveDevice reports a visitor stop as a successful device
            // walk, so also require the session walk to have completed.
            bool sessionsComplete = true;
            bool devicesComplete = devices.ForEachActiveDevice(Flow.Render, (_, endpoint) =>
            {
                sessionsComplete = Endpoints.TryVisitSessions(endpoint, addSession);
                return sessionsComplete;
            });
            complete = devicesComplete && sessionsComplete;
            return complete;
        }
        finally
        {
            if (!complete)
                foreach (int pid in cold) _volumeGate.Remove(pid, Flow.Render);
        }
    }

    private bool HasCachedPlayback(int pid) =>
        _volumeGate.Find(pid, Flow.Render) is { IsFresh: true };

    internal static HashSet<int>? ColdPlaybackPids(List<AudioAppInfo> apps, AppConfig? panel, Func<int, bool> isCached)
    {
        HashSet<int>? missing = null;
        foreach (var app in apps)
        {
            if (app.IsExternal || app.AudioGroupId != null || app.ProcessId is 0 or > int.MaxValue ||
                (panel != null && !IsLocalQuickPanelApp(app, panel)) || isCached((int)app.ProcessId)) continue;
            (missing ??= []).Add((int)app.ProcessId);
        }
        return missing is { Count: > 1 } ? missing : null;
    }
}
