using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal readonly record struct GroupResult(int Live, int Failed, int Unsupported, int Offline)
{
    internal bool Success => Failed + Unsupported == 0;
    internal string Text => Failed + Unsupported == 0
        ? string.Format(L10n.T("Group.Summary"), Live, Offline)
        : string.Format(L10n.T("Group.Partial"), Live, Failed, Unsupported, Offline);
}

// Single logical control layer. No stream ownership: native sessions are the gain point
// ahead of Process Loopback. Route mutations go through the existing per-PID serializer.
internal sealed partial class AudioGroups(ProductAudio audio, AppConfig config, IMainThread owner) : IDisposable
{
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private readonly object _edits = new(), _queue = new();
    private static readonly IReadOnlyDictionary<string, (AudioGroup Group, GroupMember Member)> Empty =
        new Dictionary<string, (AudioGroup, GroupMember)>(StringComparer.Ordinal);
    private volatile bool _detached;
    private IReadOnlyDictionary<string, (AudioGroup Group, GroupMember Member)> _members =>
        _detached ? Empty : config.ReadPlaybackRoutes().Members;
    private readonly ConcurrentDictionary<string, string> _errors = new();
    private readonly ConcurrentDictionary<string, string> _sessionErrors = new();
    private readonly ConcurrentDictionary<string, string> _inputErrors = new();
    private readonly ConditionalWeakTable<AudioAppInfo, Identity> _identity = new();
    private sealed record Identity(string? Key);
    private bool _pendingSave, _savePosted;
    private volatile bool _closing;
    private Task _worker = Task.CompletedTask;
    private bool _running, _catalog, _routes, _external, _gains;
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    private long _revision, _routeRevision;
    private bool _refreshViews;
    internal AudioGroup[] All => config.AudioGroups;
    internal bool Any => _members.Count != 0;
    internal AudioGroup? Find(string? id) => id == null ? null : All.FirstOrDefault(g => g.Id == id);
    internal static string? Key(int pid) => AudioGroup.StableKey(PlaybackAppIdentity.Read(pid)?.Key);
    internal string? Key(AudioAppInfo app) => _identity.GetValue(app, static a =>
    {
        if (a.AudioGroupId != null) return new(null);
        if (!a.IsExternal) return new(a.ProcessId is > 0 and <= int.MaxValue ? Key((int)a.ProcessId) : null);
        if (string.IsNullOrWhiteSpace(a.ExternalPreferenceKey)) return new(null);
#if SONICROUTE_PHONE
        if (a.ExternalPreferenceKey.StartsWith(ExternalAudioBridge.AirPlaySourcePrefix + "name:", StringComparison.Ordinal))
            return new(null);
#endif
        return new("ext:" + a.ExternalPreferenceKey);
    }).Key;

    internal AudioGroup? For(AudioAppInfo app) => app.AudioGroupId != null ? Find(app.AudioGroupId)
        : Any && Key(app) is { } key && _members.TryGetValue(key, out var pair) ? pair.Group : null;
    internal GroupMember? Member(AudioAppInfo app) => Any && Key(app) is { } key &&
        _members.TryGetValue(key, out var pair) ? pair.Member : null;
    internal AudioGroup? SharedMic(AudioAppInfo app) =>
        !app.IsExternal && Any && Key(app) is { } key && _members.TryGetValue(key, out var pair) &&
        pair.Member.Input == null && pair.Group.Input != null ? pair.Group : null;

    internal bool SelectInput(string key, string? target)
    {
        lock (_edits)
        {
            if (!_members.TryGetValue(key, out var pair)) return false;
            if (AudioGroup.IsTarget(target))
            {
                if (!Ids.Equals(target, pair.Group.Target) || pair.Group.Input == null) return false;
                target = null;
            }
            ChangeMember(key, m => m with { Input = target });
            return true;
        }
    }

    internal AudioGroup? Target(string? target) => AudioGroup.IsTarget(target)
        ? All.FirstOrDefault(g => Ids.Equals(g.Target, target)) : null;
    internal AudioGroup[] TargetsFor(AudioAppInfo? app)
    {
        var groups = All;
        return groups.Length == 0 || app != null && Key(app) == null ? [] : groups;
    }
    internal bool ValidOutputTarget(AutoRuleStep step) => !AudioGroup.IsTarget(step.TargetDeviceId) ||
        step.Action == AutoRuleAction.SetAppOutput && !AudioGroup.IsTarget(step.TargetApp) && Target(step.TargetDeviceId) != null;

    private PendingPlaybackRoute[] Pending => config.PendingPlaybackRoutes ?? [];
    private PendingPlaybackRoute? Direct(string key) => Pending.FirstOrDefault(p => p.Key == key);
    internal bool OwnsPlayback(string key)
    {
        var snapshot = config.ReadPlaybackRoutes();
        return !_detached && (snapshot.Groups.Length != 0 || snapshot.Pending != null) &&
            AudioGroup.StableKey(key) is { } stable &&
            (snapshot.Members.ContainsKey(stable) || snapshot.Pending?.Any(p => p.Key == stable) == true);
    }
    internal enum Check { All, Gain, Playback, Recording }

    // The aggregate is for status badges. An acknowledgement belongs only to the
    // requested operation: e.g. an offline speaker cannot veto a valid mic write.
    internal string? Error(string key, Check check = Check.All)
    {
        string? output = _errors.GetValueOrDefault(key);
        string? gain = _sessionErrors.GetValueOrDefault(key);
        string? input = _inputErrors.GetValueOrDefault(key);
        if (output == null && gain == null && input == null) return null;
        return check switch
        {
            Check.Gain => gain ?? "",
            Check.Playback => output ?? "",
            Check.Recording => input ?? "",
            _ => gain ?? input ?? output
        };
    }

    internal GroupResult Status(string id, Check check = Check.All)
    {
        var g = Find(id);
        if (g == null) return new(0, 1, 0, 0);
        int live = 0, failed = 0, unsupported = 0, offline = 0;
        foreach (var m in g.Members)
        {
            if (Error(m.Key, check) is not { } state) ++offline;
            else if (state == "") ++live;
            else if (state == "unsupported") ++unsupported;
            else ++failed;
        }
        return new(live, failed, unsupported, offline);
    }

    internal void Start()
    {
        ConfigService.PlaybackRestored += OnPlaybackRestored;
        ResolveLegacyForwards();
        LoadRecovery();
        if (NeedsWatch) Schedule(catalog: true);
    }

    private void ResolveLegacyForwards()
    {
        // A missing list in older profiles meant the app's saved outputs were still
        // in effect. An explicit empty list must stay empty. Resolve when the
        // profile is loaded or restored, after playback-outputs.json is available.
        GroupForward[] SavedForwards(string key, string? primary = null)
        {
            if (key.StartsWith("ext:", StringComparison.Ordinal) ||
                !SavedPlaybackStore.ReadAll().TryGetValue(key, out var saved)) return [];
            return saved.Outputs.Where(id => !Ids.Equals(id, saved.Preferred) && !Ids.Equals(id, primary)
                    && !AudioGroup.IsTarget(id))
                .Select(id => new GroupForward(id, config.GetCaptureForwardGain(key, id))).ToArray();
        }
        var startup = config.ReadPlaybackRoutes();
        var groups = startup.Groups;
        var pending = startup.Pending;
        if (groups.Any(g => g.Members.Any(m => m.Forwards == null)))
            groups = groups.Select(g => g with
            {
                Members = g.Members.Select(m => m.Forwards != null ? m :
                    m with { Forwards = g.Forwards == null ? SavedForwards(m.Key) : [] }).ToArray()
            }).ToArray();
        if (pending?.Any(p => p.Forwards == null) == true)
            pending = pending.Select(p => p.Forwards != null ? p :
                p with { Forwards = SavedForwards(p.Key, p.Output) }).ToArray();
        if (groups != startup.Groups || pending != startup.Pending)
            config.TryPublishPlaybackRoutes(startup, groups, pending);
    }

    // The restored array and its index are already visible as a single generation.
    // Drop any in-flight route result and reconcile real audio, not just view rows.
    private void OnPlaybackRestored(AppConfig live)
    {
        if (!ReferenceEquals(live, config) || _closing) return;
        lock (_edits)
        {
            if (_closing) return;
            ResolveLegacyForwards();
            Interlocked.Increment(ref _routeRevision);
        }
        AppPlaybackRestore.RefreshDevices();
        bool local = _hasRecovery || _members.Keys.Any(k => !k.StartsWith("ext:", StringComparison.Ordinal)) ||
            Pending.Any(p => !p.Key.StartsWith("ext:", StringComparison.Ordinal));
        Schedule(catalog: local, routes: true, external: true);
    }

    internal static IReadOnlyList<string> Icons { get; } =
        ["♫", "★", "◎", "♥", "◆", "☀", "♬", "✦", "☁", "☾", "●", "✿"];

    private static readonly string[] GroupColors =
    [
        "#5485EA", "#E88736", "#25AF83", "#A06BE0", "#E35478", "#17A7C6",
        "#D4A219", "#6571DD", "#82B339", "#CF5AB5", "#DB6046", "#528DA0"
    ];

    internal string? CustomIcon(AudioGroup group) => AppIconFiles.GetFileName(config, group.Target);
    internal string? CustomIcon(string? target) => AudioGroup.IsTarget(target) ? AppIconFiles.GetFileName(config, target!) : null;
    internal string Label(AudioGroup group) => CustomIcon(group) == null ? group.Icon + "  " + group.Name : group.Name;

    internal string Create(string name)
    {
        var group = new AudioGroup { Name = name.Trim(), Output = Default };
        if (group.Name.Length == 0) throw new ArgumentException(nameof(name));
        Edit(groups =>
        {
            var builtIns = groups.Where(g => CustomIcon(g) == null).Select(g => g.Icon).ToArray();
            var icon = Icons.MinBy(symbol => builtIns.Count(used => used == symbol))!;
            var color = GroupColors.MinBy(candidate => groups.Count(g => Ids.Equals(g.Color, candidate)))!;
            return [.. groups, group with { Icon = icon, Color = color }];
        }, catalog: false);
        return group.Id;
    }

    internal event Action? Removed;
    internal void Delete(string id)
    {
        if (Find(id) is not { } group) return;
        Edit(groups => groups.Where(g => g.Id != id).ToArray(), catalog: true);
        // The isolated pipe can delete a group off the UI thread. Retire the same
        // layout and key registration as the context menu, without dropping the rule.
        owner.TryPost(() =>
        {
            if (config.PlaybackVolumeLinks?.ContainsKey(group.Target) == true)
            {
                config.SetPlaybackVolumeLink(group.Target, null);
                ConfigService.QueueSave(config);
            }
            if (config.AppCanvasLayouts.Remove(group.Target)) ConfigService.QueueSave(config);
            if (CustomIcon(group) != null && ConfigService.TrySetAppIcon(group.Target, null))
                AppIconFiles.CleanupUnused(config);
            Removed?.Invoke();
        });
    }
    internal void Move(string id, int index) => Edit(groups =>
    {
        var next = groups.ToList();
        if (next.Find(g => g.Id == id) is not { } group) return groups;
        next.Remove(group);
        next.Insert(Math.Clamp(index, 0, next.Count), group);
        return next.ToArray();
    }, catalog: false);

    // The membership index is derived from primary routes. A device selection
    // removes the group edge in the same edit that schedules its device write.
    private void SetPrimary(string key, string label, string target, GroupForward[] forwards)
    {
        EditRoutes(state =>
        {
            var (before, member) = state.Members.GetValueOrDefault(key);
            var group = state.Groups.FirstOrDefault(g => Ids.Equals(g.Target, target));
            if (AudioGroup.IsTarget(target) && group == null) throw new InvalidOperationException(L10n.T("Group.Missing"));
            if (group != null && Ids.Equals(before?.Id, group.Id)) return (state.Groups, state.Pending);
            var input = member?.Input ?? state.Pending?.FirstOrDefault(p => p.Key == key)?.Input;
            var pending = (state.Pending ?? []).Where(p => p.Key != key).ToList();
            if (group == null)
                pending.Add(new(key, target, input, forwards));
            // A record contains array fields; equality does not identify an ownership edge.
            var next = state.Groups.Select(g =>
            {
                if (Ids.Equals(g.Id, group?.Id)) return g with
                {
                    Members = [.. g.Members, new GroupMember(key, member?.Label ?? label) { Input = input, Forwards = forwards }]
                };
                if (Ids.Equals(g.Id, before?.Id)) return g with { Members = g.Members.Where(m => m.Key != key).ToArray() };
                return g;
            }).ToArray();
            return (next, pending.Count == 0 ? null : pending.ToArray());
        }, catalog: true);
    }

    private void FinishDirect(PendingPlaybackRoute route)
    {
        lock (_edits)
        {
            var state = config.ReadPlaybackRoutes();
            if (state.Pending == null || !state.Pending.Any(p => ReferenceEquals(p, route))) return;
            var next = state.Pending.Where(p => p.Key != route.Key).ToArray();
            if (!config.TryPublishPlaybackRoutes(state, state.Groups, next.Length == 0 ? null : next)) return;
            _errors.TryRemove(route.Key, out _);
            _inputErrors.TryRemove(route.Key, out _);
            RequestSave();
            AppPlaybackRestore.RefreshDevices();
        }
    }

    internal void Change(string id, Func<AudioGroup, AudioGroup> change, bool route = false, bool gains = false) =>
        Edit(groups => groups.Select(g => g.Id == id ? change(g) : g).ToArray(), false, id, route, gains);

    internal void ChangeMember(string key, Func<GroupMember, GroupMember> change, bool gains = false)
    {
        if (!_members.TryGetValue(key, out var m)) return;
        Change(m.Group.Id, group => group with
        {
            Members = group.Members.Select(member => member.Key == key ? change(member) : member).ToArray()
        }, route: !gains, gains: gains);
    }

    private void Edit(Func<AudioGroup[], AudioGroup[]> apply, bool catalog, string? id = null, bool routes = false, bool gains = false) =>
        EditRoutes(state => (apply(state.Groups), state.Pending), catalog, id, routes, gains);

    private void EditRoutes(Func<AppConfig.PlaybackRoutes, (AudioGroup[] Groups, PendingPlaybackRoute[]? Pending)> apply,
        bool catalog, string? id = null, bool routes = false, bool gains = false, bool linked = false, VolumeDrag? drag = null)
    {
        lock (_edits)
        {
            var state = config.ReadPlaybackRoutes();
            var prior = state.Groups;
            if (_closing || id != null && !prior.Any(g => g.Id == id)) return;
            var (next, pending) = apply(state);
            if (state.Pending == pending && (ReferenceEquals(prior, next) || prior.SequenceEqual(next))) return;
            if (!config.TryPublishPlaybackRoutes(state, next, pending))
                throw new InvalidOperationException(L10n.T("Config.SharedConflict"));
            if (PluginUi.WatchingGroups)
            {
                if (id != null && !catalog)
                    Notify(prior.FirstOrDefault(g => g.Id == id), next.FirstOrDefault(g => g.Id == id));
                else
                {
                    var old = prior.ToDictionary(g => g.Id);
                    foreach (var g in next) { old.Remove(g.Id, out var before); Notify(before, g); }
                    foreach (var g in old.Values) Notify(g, null);
                }
                static void Notify(AudioGroup? before, AudioGroup? after)
                {
                    if (before == after) return;
                    var key = (before ?? after!).Id;
                    string change = before == null ? "create" : after == null ? "delete" :
                        before.Name != after.Name ? "rename" : before.Members != after.Members ? "members" : "update";
                    PluginUi.Publish("group", change, key, new(key, Change: change));
                }
            }
            if (drag != null) drag.Save = true;
            else RequestSave();
            if (catalog || routes) Interlocked.Increment(ref _routeRevision);
            if (catalog) AppPlaybackRestore.RefreshDevices();
            if (gains)
            {
                Schedule(id: id, gains: true, scalarOnly: true);
                return;
            }
            if (!catalog && !routes)
            {
                var before = prior.FirstOrDefault(g => g.Id == id);
                var after = Find(id);
                if (before == null || after == null ||
                    before.Volume == after.Volume && before.Muted == after.Muted)
                {
                    audio.NotifyAudioChanged();
                    return;
                }
            }
            Schedule(catalog, routes || catalog, id: id, scalarOnly: !routes && !catalog);
        }
    }

    // Never wait for queue space under _edits. A rejected post at shutdown
    // still leaves the edit dirty for Dispose after the writers have drained.
    private void RequestSave()
    {
        _pendingSave = true;
        if (_savePosted) return;
        _savePosted = true;
        if (!owner.TryPost(Save)) _ = Task.Run(() => owner.PostContinuation(Save));
    }

    private void Save()
    {
        lock (_edits)
        {
            _savePosted = false;
            if (!_pendingSave) return;
            _pendingSave = false;
            ConfigService.QueueSave(config);
        }
    }

    internal VolumeState Level(string id, int? level = null, bool? mute = null, int delta = 0, bool toggle = false) =>
        Find(id) is { } group
            ? audio.Volume(Node(group), level, mute, delta, toggle)
            : throw new InvalidOperationException(L10n.T("Group.Missing"));

    internal VolumeState LevelCore(string id, int? level, bool? mute, int delta, bool toggle)
    {
        if (level != null || mute != null || delta != 0 || toggle)
            Change(id, group => group with { Volume = Math.Clamp(level ?? group.Volume + delta, 0, 100),
                Muted = toggle ? !group.Muted : mute ?? group.Muted });
        var g = Find(id) ?? throw new InvalidOperationException(L10n.T("Group.Missing"));
        return new(g.Volume, g.Muted, 1);
    }

    internal void SessionCreated(int pid)
    {
        if (!NeedsWatch || pid == Environment.ProcessId) return;
        if (Key(pid) is { } key && (_members.ContainsKey(key) || Direct(key) != null || Recovering(key))) Schedule(catalog: true);
    }
    internal void TopologyChanged() { if (NeedsWatch) Schedule(catalog: true); }
    internal void ExternalChanged()
    {
        if (!Any && Pending.Length == 0) return;
        bool phone = _members.Values.Any(v => PcRoutingApi.IsPhoneOutputDevice(v.Group.Output) ||
            v.Group.EffectiveForwards(v.Member).Any(x => PcRoutingApi.IsPhoneOutputDevice(x.Id))) ||
            Pending.Any(p => PcRoutingApi.IsPhoneOutputDevice(p.Output) || p.Forwards?.Any(x => PcRoutingApi.IsPhoneOutputDevice(x.Id)) == true);
        Schedule(routes: phone, external: true);
    }
    internal Task Completion { get { lock (_queue) return _worker; } }

    private void Schedule(bool catalog = false, bool routes = false, bool external = false, string? id = null, bool scalarOnly = false, bool gains = false)
    {
        lock (_queue)
        {
            if (_closing) return;
            _refreshViews |= !scalarOnly;
            _catalog |= catalog;
            _gains |= gains;
            _routes |= routes || catalog;
            _external |= external;
            _dirty.Add(id ?? "");
            ++_revision;
            if (_running) return;
            _running = true;
            _worker = Task.Run(Drain);
        }
    }

    private async Task Drain()
    {
        while (true)
        {
            bool scan, routes, external, refresh, gains;
            long revision;
            HashSet<string> dirty;
            lock (_queue)
            {
                if (_dirty.Count == 0 || _closing) { _running = false; return; }
                refresh = _refreshViews; _refreshViews = false;
                scan = _catalog; routes = _routes; external = _external;
                gains = _gains;
                _catalog = _routes = _external = _gains = false;
                dirty = new(_dirty); _dirty.Clear();
                revision = _revision;
            }
            try
            {
                ReconcilePlugins(PluginHost.Current);
                if (scan) RefreshSessions();
                ReconcileLevels(dirty);
                if (routes) await ReconcileRoutesAsync(dirty).ConfigureAwait(false);
                else if (gains)
                {
                    foreach (var (pid, app) in _routeTargets)
                        if (AudioGroup.StableKey(app.Key) is { } key && _members.TryGetValue(key, out var pair) &&
                            (dirty.Contains("") || dirty.Contains(pair.Group.Id))) LocalAppOutputMirrors.RefreshGroupGains(pid);
                }
#if SONICROUTE_PHONE
                await ReconcileExternalAsync(scan || external, routes || external, dirty, gains).ConfigureAwait(false);
                if (routes || external) UpdatePhoneTargets();
#endif
            }
            catch (Exception ex)
            {
                ExceptionDiagnostics.Record("Groups.Reconcile", ex);
                foreach (var key in _members.Keys)
                    _errors[key] = _inputErrors[key] = _sessionErrors[key] = ex.Message;
            }
            if (!_closing)
            {
                if (revision != Interlocked.Read(ref _revision))
                {
                    lock (_queue) _refreshViews |= refresh;
                }
                else if (refresh) audio.NotifyAudioChanged();
                else audio.NotifyGroupScalars();
            }
        }
    }

    public void Dispose()
    {
        ConfigService.PlaybackRestored -= OnPlaybackRestored;
        lock (_queue) _closing = true;
        Completion.GetAwaiter().GetResult();
        _sessionRetry?.Dispose();
        _detached = true;
        Interlocked.Increment(ref _routeRevision);
        try
        {
            ReconcileLevels([""]);
            ReconcileRoutesAsync().GetAwaiter().GetResult();
#if SONICROUTE_PHONE
            ReconcileExternalAsync(false, true, [""]).GetAwaiter().GetResult();
#endif
        }
        catch (Exception ex) { ExceptionDiagnostics.Record("Groups.Close", ex); }
        finally { ReleaseSessions(); }
        Save();
    }
}
