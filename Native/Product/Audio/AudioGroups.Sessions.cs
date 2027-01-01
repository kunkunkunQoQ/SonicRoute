using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

// Local crash recovery is intentionally outside portable settings. Never export
// another machine's live Windows session identifiers.
internal sealed record GroupRoute(string Key, string? Output, string[] Extras, string? Input,
    string? Console, string? InputConsole, bool Playback = false, bool Recording = false);
internal sealed record GroupRecovery(Dictionary<string, GroupLevel> Levels, Dictionary<string, GroupRoute> Routes);
[JsonSerializable(typeof(GroupRecovery))]
[JsonSerializable(typeof(AudioGroup[]))]
internal partial class GroupJson : JsonSerializerContext { }

internal sealed partial class AudioGroups
{
    private readonly object _levels = new();
    private readonly Dictionary<string, LiveSession> _live = new();
    private readonly Dictionary<string, GroupLevel> _saved = new();
    private readonly Dictionary<string, GroupRoute> _original = new();
    private readonly HashSet<string> _recoveringSessions = new();
    private static readonly Guid GroupContext = new("D355DFE1-2FEA-45E2-925F-CCCD06C38FB7");
    internal static Guid GroupEventContext => GroupContext;
    private static readonly string RecoveryPath = Path.Combine(AppDataRoot.DirectoryPath, "audio-groups.runtime.json");
    private MtaLifetime? _apartment;
    private volatile bool _hasRecovery;
    private FileStream? _lease;
    internal bool NeedsWatch => Any || _hasRecovery || Pending.Length != 0;
    private bool Recovering(string key)
    {
        lock (_levels) return _original.ContainsKey(key) || _saved.Values.Any(v => v.Key == key);
    }

    private sealed class LiveSession(string key, int pid, PlaybackAppIdentity identity, Flow flow,
        GroupSessionId address, Com? volume, Com control, Subscription watch) : IDisposable
    {
        internal readonly string Key = key;
        internal readonly GroupSessionId Address = address;
        internal string Id => Address.Exact;
        internal readonly int Pid = pid;
        internal readonly PlaybackAppIdentity Identity = identity;
        internal readonly Flow Flow = flow;
        // Capture sessions are watched only for device routing. Never acquire
        // their volume service: Windows links it to the recording endpoint.
        internal Com Source => volume ?? throw new InvalidOperationException();
        internal readonly Com Control = control;
        public void Dispose()
        {
            try { watch.Dispose(); }
            catch (COMException error) { ExceptionDiagnostics.Record("Groups.UnregisterSession", error); }
            finally { Control.Dispose(); volume?.Dispose(); }
        }
    }

    private void Lease()
    {
        if (_lease != null) return;
        Directory.CreateDirectory(AppDataRoot.DirectoryPath);
        _lease = new FileStream(RecoveryPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
            1, FileOptions.DeleteOnClose);
    }

    private void LoadRecovery()
    {
        if (!File.Exists(RecoveryPath)) return;
        try
        {
            Lease();
            using var input = new FileStream(RecoveryPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (JsonSerializer.Deserialize(input, GroupJson.Default.GroupRecovery) is not { } saved) return;
            // Legacy logs lack a PID or instance. A process born after the
            // original file cannot own one of its records, even if it is the
            // only process now visible. Preserve this upper bound on rewrite.
            long written = File.GetLastWriteTimeUtc(input.SafeFileHandle).ToFileTimeUtc();
            if (written > DateTime.UtcNow.ToFileTimeUtc()) written = 0;
            foreach (var (key, value) in saved.Levels)
                if (value != null && key.StartsWith(value.Key + "|Render|", StringComparison.Ordinal) &&
                    AudioGroup.StableKey(value.Key) == value.Key && value.Base is >= 0 and <= 1 &&
                    value.Applied is >= 0 and <= 1 && value.Gain is >= 0 and <= 1 &&
                    (value.Legacy == null || value.Legacy.StartsWith(value.Key + "|Render|", StringComparison.Ordinal)))
                {
                    _saved[key] = value.Legacy == null && value.Owner == null
                        ? value with { LegacyWritten = Math.Min(written, value.LegacyWritten ?? written) }
                        : value;
                    _recoveringSessions.Add(key);
                }
            foreach (var (key, value) in saved.Routes)
                if (value != null && value.Key == key && AudioGroup.StableKey(key) == key && value.Extras != null)
                    _original[key] = value;
            _hasRecovery = _original.Count + _saved.Count != 0;
        }
        catch (Exception error) { ExceptionDiagnostics.Record("Groups.Recovery", error); }
    }

    // Called under _levels, before the first temporary write and on each change
    // of the rollback record; no timer and no writes on normal reads.
    private void Journal(IReadOnlyList<LevelChange>? preparing = null)
    {
        Lease();
        _hasRecovery = _original.Count + _saved.Count != 0;
        if (!_hasRecovery)
        {
            File.Delete(RecoveryPath);
            _lease?.Dispose(); _lease = null;
            if (!Any && !_closing) AppPlaybackRestore.RefreshDevices();
            return;
        }
        string pending = RecoveryPath + ".pending";
        // Keep both sides of a possible interrupted write. A crash during a
        // 50% -> 25% change must not mistake the old half gain for a mixer edit.
        var levels = _saved;
        if (preparing != null)
        {
            levels = new(_saved);
            foreach (var change in preparing)
                if (change.Managed && change.Previous != change.Next)
                    levels[change.Session.Id] = change.Next with { BeforeWrite = change.Actual, BeforeMute = change.Muted };
        }
        File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(new GroupRecovery(levels, _original), GroupJson.Default.GroupRecovery));
        File.Move(pending, RecoveryPath, true);
    }

    private AudioTopologyService.Recovery? _sessionRetry;
    private void ReportSessionRead(bool complete)
    {
        if (!complete && NeedsWatch) _sessionRetry ??= new(TopologyChanged);
        _sessionRetry?.Report(complete || !NeedsWatch);
    }

    private void RefreshSessions()
    {
        try { RefreshSessionsCore(); }
        catch (COMException) { ReportSessionRead(false); throw; }
    }

    private void RefreshSessionsCore()
    {
        using var mta = new MtaScope();
        lock (_levels)
        {
            if (NeedsWatch) _apartment ??= new MtaLifetime();
            var current = new HashSet<string>();
            long revision = DeviceNotificationHub.Revision;
            bool complete = true;
            bool journalChanged = false;
            using var endpoints = new Endpoints();
            var identities = new Dictionary<int, PlaybackAppIdentity?>();
            foreach (Flow flow in new[] { Flow.Render, Flow.Capture })
            {
                if (!ProductAudio.VisitAll(endpoints, flow, (raw, state, control) =>
                {
                    if (raw == 0 || raw > int.MaxValue || raw == Environment.ProcessId || state == 2) return;
                    int pid = (int)raw;
                    if (!identities.TryGetValue(pid, out var app)) identities[pid] = app = PlaybackAppIdentity.Read(pid);
                    if (app == null || AudioGroup.StableKey(app.Value.Key) is not { } key ||
                        (!_members.ContainsKey(key) && !Recovering(key))) return;
                    try
                    {
                        using var control2 = control.Query(Endpoints.SessionControl2);
                        string token = Endpoints.SessionId(control2, instance: true);
                        if (string.IsNullOrEmpty(token))
                        {
                            complete = false;
                            _sessionErrors[key] = L10n.T("Group.Unstable");
                            return;
                        }
                        string instance = flow + ":" + token;
                        if (!current.Add(instance)) return;
                        if (_live.TryGetValue(instance, out var existing) && existing.Identity == app && existing.Pid == pid) return;
                        if (_live.Remove(instance, out var old))
                        {
                            if (old.Flow == Flow.Render)
                            {
                                journalChanged |= _saved.Remove(old.Id);
                                _recoveringSessions.Remove(old.Id);
                            }
                            old.Dispose();
                        }
                        GroupSessionId session = flow == Flow.Render
                            ? GroupSessionId.Create(key, pid, app.Value.Created, Endpoints.SessionId(control2, instance: false), token)
                            : default;
                        var volume = flow == Flow.Render ? control.Query(Endpoints.SimpleVolume) : null;
                        try
                        {
                            var sink = new Notice(() => SessionSignal(instance), stateOnly: flow == Flow.Capture, ignoreVolumeContext: GroupContext);
                            var kept = control2.Query(Endpoints.SessionControl2);
                            Subscription sub;
                            try { sub = Subscription.ForSession(kept, sink); }
                            catch { kept.Dispose(); throw; }
                            _live[instance] = new(key, pid, app.Value, flow, session, volume, kept, sub);
                        }
                        catch { volume?.Dispose(); throw; }
                    }
                    catch (COMException e) { complete = false; _sessionErrors[key] = e.Message; }
                })) complete = false;
            }
            foreach (var (pid, app) in identities)
                if (app is { } identity && AudioGroup.StableKey(identity.Key) is { } key &&
                    (_members.ContainsKey(key) || _original.ContainsKey(key) || Direct(key) != null)) _routeTargets[pid] = identity;
            // A missing instance is not a removal until both walks succeeded.
            complete &= revision == DeviceNotificationHub.Revision;
            ReportSessionRead(complete);
            foreach (var id in _live.Keys.Where(id => complete && !current.Contains(id)).ToArray())
            {
                var item = _live[id];
                _live.Remove(id);
                try
                {
                    // The retained COM interface and rollback entry belong to
                    // this particular instance, never its same-app siblings.
                    if (item.Flow == Flow.Render && _saved.TryGetValue(item.Id, out var saved))
                    {
                        var (actual, muted) = Endpoints.ReadVolume(item.Source, false);
                        bool restoreMute = muted == saved.AppliedMute && muted != saved.Muted;
                        if (restoreMute && saved.Muted) Endpoints.SetMute(item.Source, false, true, GroupContext);
                        if (GroupLevel.Same(actual, saved.Applied) && !GroupLevel.Same(actual, saved.Base))
                            Endpoints.SetVolume(item.Source, false, saved.Base, GroupContext);
                        if (restoreMute && !saved.Muted) Endpoints.SetMute(item.Source, false, false, GroupContext);
                        journalChanged |= _saved.Remove(item.Id);
                        _recoveringSessions.Remove(item.Id);
                    }
                }
                catch (COMException)
                {
                    // A disconnected endpoint keeps its record until it returns.
                    if (item.Flow == Flow.Render && _saved.ContainsKey(item.Id)) _recoveringSessions.Add(item.Id);
                }
                finally { item.Dispose(); }
                if (!_live.Values.Any(s => s.Key == item.Key))
                {
                    _errors.TryRemove(item.Key, out _);
                    _inputErrors.TryRemove(item.Key, out _);
                    _sessionErrors.TryRemove(item.Key, out _);
                }
            }
            if (complete && _recoveringSessions.Count != 0)
            {
                bool Running(GroupSessionOwner process)
                {
                    if (!identities.TryGetValue(process.Pid, out var app))
                        identities[process.Pid] = app = PlaybackAppIdentity.Read(process.Pid);
                    return app?.Created == process.Created;
                }
                journalChanged |= GroupSessionId.BindRecovery(_saved, _recoveringSessions,
                    _live.Values.Where(s => s.Flow == Flow.Render).Select(s => s.Address), Running);
            }
            if (_live.Count == 0) { _apartment?.Dispose(); _apartment = null; }
            if (journalChanged) Journal();
        }
        audio.InvalidateAppsCache();
        audio.InvalidateVolumeCache();
    }

    private void SessionSignal(string instance)
    {
        using var mta = new MtaScope();
        lock (_levels)
        {
            if (_closing || !_live.TryGetValue(instance, out var session)) return;
            try
            {
                if (session.Control.UInt32(3) == 2 || PlaybackAppIdentity.Read(session.Pid) != session.Identity) { Schedule(catalog: true); return; }
            }
            catch (COMException) { Schedule(catalog: true); return; }
            Schedule(id: _members.GetValueOrDefault(session.Key).Group?.Id);
        }
    }

    private readonly record struct LevelChange(LiveSession Session, float Actual, bool Muted, GroupLevel Next,
        GroupLevel? Previous, bool Managed)
    {
        internal VolumeState State => new((int)Math.Round(Next.Base * 100), Next.Muted, 1);
    }

    private LevelChange Plan(LiveSession session, int? level = null, bool? mute = null, int delta = 0, bool toggle = false, Action<int>? original = null)
    {
        var (actual, muted) = Endpoints.ReadVolume(session.Source, false);
        var prior = _saved.GetValueOrDefault(session.Id);
        var group = _members.GetValueOrDefault(session.Key).Group;
        float gain = group != null ? group.Volume / 100f : 1;
        bool suppress = group?.Muted == true;
        if (original != null)
        {
            var before = GroupLevel.Plan(session.Key, session.Address, prior, _recoveringSessions.Contains(session.Id),
                actual, muted, gain, suppress);
            original((int)Math.Round(before.Base * 100));
        }
        var next = GroupLevel.Plan(session.Key, session.Address, prior, _recoveringSessions.Contains(session.Id),
            actual, muted, gain, suppress, level, mute, delta, toggle);
        return new(session, actual, muted, next, prior, gain != 1 || suppress);
    }

    private void Prepare(IReadOnlyList<LevelChange> changes)
    {
        bool modified = false;
        foreach (var change in changes)
        {
            if (!change.Managed || change.Previous == change.Next) continue;
            _saved[change.Session.Id] = change.Next;
            modified = true;
        }
        if (!modified) return;
        // All affected members share one atomic rollback write per coalesced update.
        try { Journal(changes); }
        catch
        {
            foreach (var c in changes)
            {
                if (c.Previous == null) _saved.Remove(c.Session.Id);
                else _saved[c.Session.Id] = c.Previous;
            }
            throw;
        }
    }

    private bool Commit(LevelChange change)
    {
        var (session, actual, muted, next, _, managed) = change;
        // Mask first, release last: never expose the base gain while changing mute.
        try
        {
            if (!muted && next.AppliedMute) Endpoints.SetMute(session.Source, false, true, GroupContext);
            if (!GroupLevel.Same(actual, next.Applied)) Endpoints.SetVolume(session.Source, false, next.Applied, GroupContext);
            if (muted && !next.AppliedMute) Endpoints.SetMute(session.Source, false, false, GroupContext);
        }
        catch
        {
            // A device can disappear between mask, gain and unmask. A
            // partial release of a previous group is just as recoverable
            // as a partial gain change; do not invert restored gain again.
            if (managed || change.Previous != null)
            {
                _saved[session.Id] = next with { BeforeWrite = actual, BeforeMute = muted };
                _recoveringSessions.Add(session.Id);
            }
            throw;
        }
        _recoveringSessions.Remove(session.Id);
        return !managed && _saved.Remove(session.Id);
    }

    private void ReconcileLevels(HashSet<string> dirty)
    {
        using var mta = new MtaScope();
        lock (_levels)
        {
            var changes = new List<LevelChange>();
            var release = new List<string>();
            var failed = new HashSet<string>();
            foreach (var (instance, session) in _live)
            {
                string? id = _members.GetValueOrDefault(session.Key).Group?.Id;
                if (id != null && !dirty.Contains("") && !dirty.Contains(id)) continue;
                try
                {
                    if (session.Flow == Flow.Render) changes.Add(Plan(session));
                    if (id == null) release.Add(instance);
                    else _errors.TryAdd(session.Key, "");
                }
                catch (Exception error) { failed.Add(session.Key); _sessionErrors[session.Key] = error.Message; }
            }
            Prepare(changes);
            bool removed = false;
            foreach (var change in changes)
            {
                string key = change.Session.Key;
                try
                {
                    removed |= Commit(change);
                    if (!failed.Contains(key)) _sessionErrors.TryRemove(key, out _);
                }
                catch (Exception error)
                {
                    failed.Add(key);
                    _sessionErrors[key] = error.Message;
                }
            }
            if (removed) Journal();
            foreach (string key in release)
            {
                var session = _live[key];
                if (failed.Contains(session.Key)) continue;
                _live.Remove(key);
                if (!_live.Values.Any(s => s.Key == session.Key))
                {
                    _errors.TryRemove(session.Key, out _);
                    _inputErrors.TryRemove(session.Key, out _);
                    _sessionErrors.TryRemove(session.Key, out _);
                }
                session.Dispose();
            }
            if (_live.Count == 0) { _apartment?.Dispose(); _apartment = null; }
        }
    }

    private bool GroupedProcess(int pid) => Any && AudioGroup.StableKey(PlaybackAppIdentity.Read(pid)?.Key) is { } key &&
        _members.ContainsKey(key);

    internal bool ControlsPlayback(int pid)
    {
        lock (_levels) return _live.Values.Any(s => s.Pid == pid && s.Flow == Flow.Render) || GroupedProcess(pid);
    }

    internal bool TryVolume(int pid, Flow flow, int? level, bool? mute, int delta, bool toggle, out VolumeState result,
        HashSet<string>? batch = null, Action<int>? original = null)
    {
        result = null!;
        if (flow != Flow.Render || !NeedsWatch || pid <= 0) return false;
        bool writing = level.HasValue || mute.HasValue || delta != 0 || toggle;
        bool Unavailable()
        {
            Schedule(catalog: true);
            // A normal false return allows the caller to write directly to
            // WASAPI, bypassing a group mask during creation or PID turnover.
            // Batch callers already count a missing managed target as failed.
            if (writing && batch == null) throw new InvalidOperationException(L10n.T("Tray.AppUnavailable"));
            return false;
        }
        lock (_levels)
        {
            List<LevelChange>? changes = null;
            PlaybackAppIdentity? identity = null;
            foreach (var (instance, session) in _live)
            {
                if (session.Pid != pid || session.Flow != flow || batch != null && !batch.Contains(instance)) continue;
                if (changes == null) identity = PlaybackAppIdentity.Read(pid);
                if (identity != session.Identity) return Unavailable();
                (changes ??= []).Add(Plan(session, level, mute, delta, toggle, original));
                original = null;
            }
            if (changes == null)
            {
                if (writing && GroupedProcess(pid)) return Unavailable();
                return false;
            }
            Prepare(changes);
            bool removed = false;
            // A partial COM failure cannot strand the later siblings in their
            // prepared (but never written) state. Reconcile each, then report.
            Exception? failure = null;
            foreach (var change in changes)
            {
                try { removed |= Commit(change); }
                catch (COMException error) { failure ??= error; }
            }
            if (removed) Journal();
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            // Toggle-all must inspect the personal state of every session,
            // not the first one or the group's temporary mute mask.
            result = changes[0].State with
            {
                Count = changes.Count,
                Muted = batch != null && !writing ? changes.All(c => c.Next.Muted) : changes[0].Next.Muted
            };
            return true;
        }
    }

    private void ReleaseSessions()
    {
        using var mta = new MtaScope();
        lock (_levels)
        {
            foreach (var session in _live.Values) session.Dispose();
            _live.Clear();
            _apartment?.Dispose(); _apartment = null;
            _lease?.Dispose(); _lease = null;
        }
    }
}
