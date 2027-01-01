using SonicRoute.Native.Product;
using SonicRoute.Core;
using SonicRoute.Core.Compat;

namespace SonicRoute;

internal static class AppPlaybackRestore
{
    private const int RetryDelay = 5000;
    private enum DeferredCheck { Available, Pending, Spent }

    private sealed record Applied(PlaybackAppIdentity App, SavedPlaybackSelection Choice, string[] Available, bool Complete,
        long RetryAfter = 0, bool Failed = false, DeferredCheck Deferred = DeferredCheck.Available)
    {
        // Device availability alone does not prove the renderer survived. Phone
        // fallback has its own ownership and must not be undone by this repair.
        internal bool DesktopMirrorsLive(int pid)
        {
            var extras = LocalAppOutputMirrors.GetEffectiveExtraOutputs(pid, App.Key);
            if (Available.Any(PluginHost.IsSink) && Available.Where(PluginHost.IsSink).Any(id => !extras.Contains(id, Ids))) return false;
            if (Available.Length < 2) return true;
            var physical = Available.Where(id => !PcRoutingApi.IsPhoneOutputDevice(id) && !PluginHost.IsSink(id)).ToArray();
            if (physical.Length < 2) return true;
            var primary = AppPlaybackOutputs.PreferredPrimary(physical, Choice.Preferred);
            return physical.All(id => Ids.Equals(id, primary) || extras.Contains(id, Ids));
        }
    }
    private static readonly object Gate = new();
    private static readonly Dictionary<int, Applied> AppliedRoutes = new();
    // An accepted live choice supersedes the older disk value for this process only.
    // Explicit save/clear or a new process generation ends that temporary ownership.
    private static readonly Dictionary<int, PlaybackAppIdentity> Unsaved = new();
    private static readonly HashSet<int> Pending = new(), ChangedRoutes = new();
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
#if SONICROUTE_PHONE
    private static HashSet<string> _pendingPhones = new(Ids);
    private static CancellationTokenSource? _phoneStop;
    private static Task _phoneWork = Task.CompletedTask;
#endif
    private static PlaybackSessionWatch? _watch;
    private static Task _worker = Task.CompletedTask;
    private static bool _active, _running, _refresh, _scan;

    internal static void Start()
    {
        lock (Gate)
        {
            if (_active) return;
            _active = true;
            RefreshDevices();
        }
    }

    internal static async Task StopAsync()
    {
        Task worker;
        lock (Gate)
        {
            _active = false;
            worker = _worker;
        }
        await worker.ConfigureAwait(false);
#if SONICROUTE_PHONE
        UpdatePhonePreparation(new HashSet<string>(Ids), replace: true);
        await _phoneWork.ConfigureAwait(false);
#endif
        // COM notification removal may block briefly and should run off the dispatcher.
        await Task.Run(() =>
        {
            ReleaseWatch();
            lock (Gate) { AppliedRoutes.Clear(); Unsaved.Clear(); Pending.Clear(); ChangedRoutes.Clear(); }
        }).ConfigureAwait(false);
    }

    internal static bool HasSavedChoice(int pid) =>
        SavedPlaybackStore.ReadAll() is { Count: > 0 } saved && PlaybackAppIdentity.Read(pid) is { } app && saved.ContainsKey(app.Key);

    internal static bool Save(int pid, PlaybackAppIdentity? app, string[] outputs, string preferred)
    {
        if (app == null) return outputs.Length < 2;
        var previous = SavedPlaybackStore.ReadAll();
        bool NotSaved()
        {
            lock (Gate)
            {
                AppliedRoutes.Remove(pid);
                // A sibling may own a choice absent from this process's cache.
                Unsaved[pid] = app.Value;
            }
            PruneUnsaved();
            return false;
        }
        var ids = outputs;
        string first = preferred;
#if SONICROUTE_PHONE
        if (outputs.Length > 1)
        {
            string? Persistent(string id) => PcRoutingApi.GetPersistentOutputId(id);
            var stable = outputs.Select(Persistent).ToArray();
            if (stable.Any(id => id == null)) return NotSaved();
            ids = stable.Select(id => id!).ToArray();
            first = Persistent(preferred) ?? ids.FirstOrDefault() ?? preferred;
        }
#endif
        // Re-read under the store's interprocess writer lock even with an empty local cache.
        // For a lone native endpoint without a known mirror, do not wait seconds to
        // confirm a likely no-op. A busy writer still returns an explicit save warning.
        bool wait = ids.Length > 1 || PluginHost.IsSink(first) || previous.ContainsKey(app.Value.Key);
        if (!SavedPlaybackStore.TrySave(app.Value.Key, ids, first, wait)) return NotSaved();
        var saved = SavedPlaybackStore.ReadAll();
        lock (Gate)
        {
            if (Unsaved.Count != 0)
                foreach (var other in Unsaved.Where(pair => Ids.Equals(pair.Value.Key, app.Value.Key)).Select(pair => pair.Key).ToArray())
                    Unsaved.Remove(other);
            if (saved.TryGetValue(app.Value.Key, out var choice))
            {
                AppliedRoutes[pid] = new Applied(app.Value, choice, outputs, true);
                ScheduleScan();
            }
            else if (AppliedRoutes.Remove(pid) || !ReferenceEquals(previous, saved)) ScheduleScan();
        }
        return true;
    }

    private static void PruneUnsaved(HashSet<int>? present = null)
    {
        KeyValuePair<int, PlaybackAppIdentity>[] candidates;
        lock (Gate)
        {
            if (Unsaved.Count == 0) return;
            candidates = Unsaved.Where(kv => present?.Contains(kv.Key) != true).ToArray();
        }
        // Process identity lookup can block; never do it under the restore gate.
        foreach (var (id, app) in candidates)
            if (PlaybackAppIdentity.Read(id) != app)
                lock (Gate)
                    if (Unsaved.TryGetValue(id, out var current) && current == app) Unsaved.Remove(id);
    }

    internal static void EnsureWatchingActiveIdentities()
    {
        lock (Gate) { if (_active) ScheduleScan(); }
    }

    internal static async Task<bool> ClearAsync()
    {
        if (!SavedPlaybackStore.TryClear()) return false;
        AppIdentityRouteRegistry.ClearAll();
        Task worker;
        lock (Gate)
        {
            AppliedRoutes.Clear();
            Unsaved.Clear();
            ScheduleScan();
            worker = _worker;
        }
        await worker.ConfigureAwait(false);
        return true;
    }

    internal static void SessionCreated(int pid)
    {
        if (pid == AppInfo.CurrentProcessId) return;
        AudioTopologyService.SessionCreated();
        if (PluginUi.Sessions) PluginUi.Publish("app.session", pid.ToString(), data: new(Pid: pid));
        lock (Gate) { if (!_active) return; if (Pending.Count < 256) Pending.Add(pid); else _scan = true; Queue(); }
    }

    private static void RouteChanged(int pid)
    {
        lock (Gate)
        {
            if (!_active) return;
            if (ChangedRoutes.Count < 256) ChangedRoutes.Add(pid);
            else _scan = true;
            Queue();
        }
    }

    internal static void RefreshDevices()
    {
        lock (Gate) { if (!_active) return; _refresh = true; ScheduleScan(); }
    }

#if SONICROUTE_PHONE
    internal static void GroupOutputsChanged() => OutputsChanged();
#endif

    private static void OutputsChanged()
    {
        lock (Gate) ScheduleScan();
    }

    private static void ScheduleScan()
    {
        if (!_active) return;
        _scan = true;
        Queue();
    }

    private static void Queue()
    {
        if (_running) return;
        _running = true;
        _worker = Task.Run(RunAsync);
    }

    private static async Task RunAsync()
    {
        while (true)
        {
            bool refresh, scan;
            int[] ids, changed;
            lock (Gate)
            {
                if (!_active || (!_scan && Pending.Count == 0 && ChangedRoutes.Count == 0))
                { _running = false; return; }
                refresh = _refresh;
                scan = _scan;
                _refresh = _scan = false;
                ids = Pending.ToArray();
                Pending.Clear();
                changed = ChangedRoutes.ToArray();
                ChangedRoutes.Clear();
            }
            try
            {
#if SONICROUTE_PHONE
                var missingPhones = new HashSet<string>(Ids);
#endif
                var groups = PcRoutingApi.Groups;
                if (groups?.NeedsWatch == true)
                {
                    if (refresh || scan && ids.Length == 0 && _watch == null) groups.TopologyChanged();
                    else foreach (int pid in ids) groups.SessionCreated(pid);
                }
                if (changed.Length != 0) ids = ids.Length == 0 ? changed : ids.Union(changed).ToArray();
                bool hasRuntimeIdentityRoutes = AppIdentityRouteRegistry.HasActiveRoutes;
                if (groups?.NeedsWatch != true && SavedPlaybackStore.ReadAll().Count == 0 && !hasRuntimeIdentityRoutes && !PluginUi.Sessions)
                {
                    ReleaseWatch();
#if SONICROUTE_PHONE
                    UpdatePhonePreparation(missingPhones, replace: true);
#endif
                    continue;
                }
                if (_watch == null)
                {
                    _watch = new PlaybackSessionWatch();
                    PcRoutingApi.RouteChanged += RouteChanged;
                    refresh = true;
                }
                if (refresh || !_watch.Ready) _watch.RefreshDevices();
                if (!_watch.Ready) continue;
#if SONICROUTE_PHONE
                if (groups != null) missingPhones.UnionWith(groups.MissingPhones);
#endif
                if (SavedPlaybackStore.ReadAll().Count == 0 && !hasRuntimeIdentityRoutes)
                {
#if SONICROUTE_PHONE
                    UpdatePhonePreparation(missingPhones, replace: scan);
#endif
                    continue;
                }
                if (scan)
                {
                    var sessions = await AudioTopologyService.PlaybackAsync().ConfigureAwait(false);
                    _watch.ReportScan(sessions.Complete);
                    ids = sessions.Pids.Concat(ids).Distinct().ToArray();
                    if (sessions.Complete)
                    {
                        var present = ids.ToHashSet();
                        lock (Gate)
                            foreach (int stale in AppliedRoutes.Keys.Where(id => !present.Contains(id)).ToArray()) AppliedRoutes.Remove(stale);
                        PruneUnsaved(present);
                    }
                    else scan = false; // Preserve pending phone preparations until a complete scan.
                }
                var savedAll = SavedPlaybackStore.ReadAll();
                foreach (int pid in ids)
                {
                    if (PlaybackAppIdentity.Read(pid) is not { } app) continue;
                    if (!RouteCoordinator.MayRestore(app.Key)) continue;
                    var choice = RouteCoordinator.RestoreChoice(app.Key, savedAll.GetValueOrDefault(app.Key), out var version);
                    if (choice == null) continue;
                    if (groups?.OwnsPlayback(app.Key) == true) { lock (Gate) AppliedRoutes.Remove(pid); continue; }
                    lock (Gate)
                    {
                        if (!_active) break;
                        if (Unsaved.TryGetValue(pid, out var retained))
                        {
                            if (retained == app) continue;
                            Unsaved.Remove(pid);
                        }
                        if (AppliedRoutes.TryGetValue(pid, out var done) && done.App == app && SameChoice(done.Choice, choice) &&
                            done.Complete && !refresh && done.DesktopMirrorsLive(pid)) continue;
                    }
#if SONICROUTE_PHONE
                    foreach (string id in choice.Outputs)
                        if (PcRoutingApi.IsPhoneOutputDevice(id) && PcRoutingApi.ResolvePersistentOutputId(id) == null)
                            missingPhones.Add(id);
#endif
                    try { await RestoreAsync(pid, app, choice, version).ConfigureAwait(false); }
                    catch (Exception ex) { ExceptionDiagnostics.Record("PlaybackRestore.Apply", ex); }
                }
#if SONICROUTE_PHONE
                UpdatePhonePreparation(missingPhones, replace: scan);
#endif
            }
            catch (Exception ex) { ExceptionDiagnostics.Record("PlaybackRestore.Refresh", ex); }
        }
    }

#if SONICROUTE_PHONE
    private static void UpdatePhonePreparation(HashSet<string> missing, bool replace)
    {
        if (!replace) missing.UnionWith(_pendingPhones);
        if (_pendingPhones.SetEquals(missing)) return;
        _pendingPhones = missing;
        var previousStop = _phoneStop;
        previousStop?.Cancel();
        var prior = _phoneWork;
        var stop = _phoneStop = missing.Count == 0 ? null : new CancellationTokenSource();
        _phoneWork = PrepareAsync();

        async Task PrepareAsync()
        {
            await prior.ConfigureAwait(false);
            previousStop?.Dispose();
            if (stop == null) return;
            try
            {
                await PcRoutingApi.PrepareSavedPhoneOutputsAsync(missing, stop.Token).ConfigureAwait(false);
                if (!stop.IsCancellationRequested)
                {
                    if (PcRoutingApi.Groups?.MissingPhones.Count > 0) PcRoutingApi.Groups.ExternalChanged();
                    OutputsChanged();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception ex) { ExceptionDiagnostics.Record("PlaybackRestore.Phone", ex); }
        }
    }
#endif

    private static void ReleaseWatch()
    {
        var watch = _watch;
        _watch = null;
        if (watch == null) return;
        PcRoutingApi.RouteChanged -= RouteChanged;
        try { watch.Dispose(); }
        catch (Exception ex) { ExceptionDiagnostics.Record("PlaybackRestore.Stop", ex); }
    }

    private static async Task RestoreAsync(int pid, PlaybackAppIdentity app, SavedPlaybackSelection choice,
        AppIdentityRouteRegistry.RouteRecord? version)
    {
        string? Available(string id)
        {
            if (PluginHost.IsSink(id)) return PluginHost.Available(id) ? id : null;
            if (_watch!.IsAvailable(id)) return id;
#if SONICROUTE_PHONE
            if (PcRoutingApi.ResolvePersistentOutputId(id) is { } runtime && PcRoutingApi.IsPhoneOutputDevice(runtime)) return runtime;
#endif
            return null;
        }
        var available = choice.Outputs.Select(Available).Where(id => id != null).Cast<string>().Distinct(Ids).ToArray();
        if (available.Length == 0) return;
        // Do not turn a mixed PC/phone choice into exclusive phone playback while its PC endpoint is missing.
        if (available.All(id => PcRoutingApi.IsPhoneOutputDevice(id) || PluginHost.IsSink(id)) && available.Length < choice.Outputs.Count) return;
        bool repair = false, alreadyFailed = false, deferred = false;
        lock (Gate)
        {
            if (AppliedRoutes.TryGetValue(pid, out var prior) && prior.App == app && SameChoice(prior.Choice, choice)
                && prior.Available.SequenceEqual(available, Ids))
            {
                long remaining = prior.RetryAfter - Environment.TickCount64;
                if (remaining > 0)
                {
                    // A second prune can be the only event during cooldown. Coalesce
                    // it, without letting another immediate loss renew this chain.
                    if (!prior.Failed && prior.Deferred == DeferredCheck.Available && !prior.DesktopMirrorsLive(pid))
                    {
                        var pending = prior with { Deferred = DeferredCheck.Pending };
                        AppliedRoutes[pid] = pending;
                        _ = RetryOnceAsync(pid, pending, (int)remaining);
                    }
                    return;
                }
                if (!prior.Failed && prior.DesktopMirrorsLive(pid)) return;
                repair = true;
                alreadyFailed = prior.Failed;
                deferred = prior.Deferred == DeferredCheck.Pending;
            }
        }
        string preferred = Available(choice.Preferred) ?? available[0];
        bool StillWanted()
        {
            if (!RouteCoordinator.MayRestore(app.Key) || PcRoutingApi.Groups?.OwnsPlayback(app.Key) == true) return false;
            lock (Gate)
            {
                if (!_active || (Unsaved.TryGetValue(pid, out var retained) && retained == app)) return false;
                var current = RouteCoordinator.RestoreChoice(app.Key, SavedPlaybackStore.ReadAll().GetValueOrDefault(app.Key), out var latest);
                return ReferenceEquals(version, latest) && current != null && SameChoice(current, choice);
            }
        }
        bool applied = false;
        try { applied = await AppPlaybackOutputs.RestoreAsync(pid, app, available, preferred, StillWanted).ConfigureAwait(false); }
        finally
        {
            lock (Gate)
            {
                // ApplyAsync notifies even after a failed first open on a new
                // process. Record failures as such; never turn them into success.
                if (StillWanted())
                {
                    bool retry = !applied && !alreadyFailed && !deferred;
                    var state = new Applied(app, choice, available, applied && available.Length == choice.Outputs.Count,
                        repair || !applied ? Environment.TickCount64 + RetryDelay : 0, Failed: !applied,
                        Deferred: deferred ? DeferredCheck.Spent : retry ? DeferredCheck.Pending : DeferredCheck.Available);
                    AppliedRoutes[pid] = state;
                    if (retry) _ = RetryOnceAsync(pid, state, RetryDelay);
                }
            }
        }
    }

    private static bool SameChoice(SavedPlaybackSelection a, SavedPlaybackSelection b) =>
        ReferenceEquals(a, b)
        || (Ids.Equals(a.Preferred, b.Preferred) && a.Outputs.SequenceEqual(b.Outputs, Ids));

    private static async Task RetryOnceAsync(int pid, Applied pending, int delay)
    {
        await Task.Delay(delay).ConfigureAwait(false);
        bool Current() => _active && ReferenceEquals(AppliedRoutes.GetValueOrDefault(pid), pending);
        lock (Gate) if (!Current()) return;
        // The PID may have been recycled before a new session notification arrived.
        if (PlaybackAppIdentity.Read(pid) != pending.App) return;
        lock (Gate)
        {
            if (!Current()) return;
            if (!pending.Failed && pending.DesktopMirrorsLive(pid))
            {
                AppliedRoutes[pid] = pending with { RetryAfter = 0, Deferred = DeferredCheck.Available };
                return;
            }
            AppliedRoutes[pid] = pending with { RetryAfter = 0 };
            SessionCreated(pid);
        }
    }
}
