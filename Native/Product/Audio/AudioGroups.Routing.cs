using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
#endif

namespace SonicRoute.Native.Product;

internal sealed partial class AudioGroups
{
    private readonly Dictionary<int, PlaybackAppIdentity> _routeTargets = new();
    private const string Default = AudioService.SystemDefaultDeviceId;
    internal static string? StableOutput(string? id) =>
        string.IsNullOrEmpty(id) || AudioService.IsSystemDefault(id) ? Default
        : AudioGroup.IsTarget(id) || string.IsNullOrWhiteSpace(id) ? null
        : CaptureForwardGainPreferences.PersistentOutputId(id);

    internal static string Stable(string? id) =>
        StableOutput(id) ?? throw new InvalidOperationException(L10n.T("Group.UnstableOutput"));

    // Windows needs a physical primary whenever local and phone playback coexist.
    // Never silently promote a mirror, mutate membership or drop an existing sink.
    internal static bool PhonePrimaryConflict(string? primary, IEnumerable<string> outputs) =>
        PcRoutingApi.IsPhoneOutputDevice(primary) && outputs.Any(id => !PcRoutingApi.IsPhoneOutputDevice(id));

    private static bool Conflicts(string? primary, GroupForward[]? extra) =>
        extra != null && PhonePrimaryConflict(primary, extra.Select(f => f.Id));

    private static bool InvalidPrimary(AudioGroup group, string? primary, GroupForward[]? extra) =>
        Conflicts(primary, extra) || group.Members.Any(m => !m.Key.StartsWith("ext:", StringComparison.Ordinal) &&
            Conflicts(primary, m.Forwards));

    private static ControlReply Conflict() => new("error: " + L10n.T("Group.PhonePrimaryConflict"));

    // An Android source's own "current" address and its local playback alias
    // describe the same hardware path. It is not an independently gainable sink.
    // Match the complete saved device key, including Android user scope.
    private static string? SourcePhone(string key)
    {
        int end = key.IndexOf('\n');
        return end > 4 && (key.StartsWith("ext:device:", StringComparison.Ordinal) ||
            key.StartsWith("ext:app:", StringComparison.Ordinal) || key.StartsWith("ext:endpoint:", StringComparison.Ordinal))
            ? key[4..end] : null;
    }

    private static bool OriginalOutput(string key, string? id)
    {
#if SONICROUTE_PHONE
        return SourcePhone(key) is { } source && (Ids.Equals(id, AndroidAudioSession.SourcePhoneOutputId) ||
            AndroidOutputIdentity.TryParseDeviceId(id, out var phone, out var sink) &&
            Ids.Equals(sink, AndroidOutputSink.Current.Key) && Ids.Equals(source, phone));
#else
        return false;
#endif
    }

    private static string? InvalidOriginal(string key, AudioGroup? group, string primary, GroupForward[]? personal,
        AudioGroup? prior)
    {
#if SONICROUTE_PHONE
        var forwards = (personal ?? []).Concat(group?.Forwards ?? []);
        var source = SourcePhone(key);
        bool primaryOriginal = OriginalOutput(key, primary), original = primaryOriginal;
        bool ownSink = OwnSink(primary);
        bool OwnSink(string id) => source != null && AndroidOutputIdentity.TryParseDeviceId(id, out var phone, out var sink)
            && Ids.Equals(source, phone) && !Ids.Equals(sink, AndroidOutputSink.Current.Key);
        if (source == null && Ids.Equals(primary, AndroidAudioSession.SourcePhoneOutputId)) return L10n.T("Group.OriginalPrimary");
        if (group != null && (Ids.Equals(primary, AndroidAudioSession.SourcePhoneOutputId) ||
            group.Forwards?.Any(f => Ids.Equals(f.Id, AndroidAudioSession.SourcePhoneOutputId)) == true) &&
            (source == null || group.Members.Any(m => !Ids.Equals(source, SourcePhone(m.Key)))))
            return L10n.T("Group.OriginalPrimary");
        foreach (var f in forwards)
        {
            if (!OriginalOutput(key, f.Id))
            {
                if (primaryOriginal || Ids.Equals(f.Id, AndroidAudioSession.SourcePhoneOutputId)) return L10n.T("Group.OriginalPrimary");
                ownSink |= OwnSink(f.Id);
                continue;
            }
            if (f.Gain.Muted || f.Gain.VolumePercent != 100) return L10n.T("Group.OriginalGain");
            original = true;
        }
        if (original && ownSink) return L10n.T("Group.OriginalPrimary");
        if (original && (group is { Muted: true } or { Volume: not 100 }) &&
            (prior?.Id != group.Id || prior.Members.FirstOrDefault(m => m.Key == key) is not { } member ||
                !OriginalOutput(key, prior.Output) && !prior.EffectiveForwards(member).Any(f => OriginalOutput(key, f.Id))))
            return L10n.T("Group.OriginalGain");
#endif
        return null;
    }

    private static string? InvalidGroupOriginal(AudioGroup group, string primary, GroupForward[]? extras)
    {
#if SONICROUTE_PHONE
        // An unqualified alias is unambiguous only for a single source phone.
        if ((Ids.Equals(primary, AndroidAudioSession.SourcePhoneOutputId) ||
            extras?.Any(f => Ids.Equals(f.Id, AndroidAudioSession.SourcePhoneOutputId)) == true) &&
            (group.Members.Length == 0 || SourcePhone(group.Members[0].Key) == null)) return L10n.T("Group.OriginalPrimary");
        var proposed = group with { Output = primary, Forwards = extras };
        foreach (var member in group.Members)
            if (member.Key.StartsWith("ext:", StringComparison.Ordinal) &&
                InvalidOriginal(member.Key, proposed, primary, member.Forwards, group) is { } error) return error;
#endif
        return null;
    }

    internal static bool OriginalForward(AudioGroup group, GroupMember? member, string id) =>
        member != null ? OriginalOutput(member.Key, id) : group.Members.Any(m => OriginalOutput(m.Key, id));

    internal static string? Runtime(string? id)
    {
        if (id == null || AudioGroup.IsTarget(id)) return null;
#if SONICROUTE_PHONE
        return PcRoutingApi.ResolvePersistentOutputId(id);
#else
        return PcRoutingApi.IsPhoneOutputDevice(id) ? null : id;
#endif
    }

    internal static string[] OutputSet(AudioGroup group)
    {
        string primary = group.Output ?? Default;
        return new[] { primary }.Concat(group.Forwards?.Select(f => f.Id) ?? [])
            .Select(id => Runtime(id) ?? id).Distinct(Ids).ToArray();
    }

    internal bool TryAppOutputs(AudioAppInfo app, out string[] outputs)
    {
        if (Any && Key(app) is { } key && _members.TryGetValue(key, out var pair))
        {
            outputs = [pair.Group.Target, .. (pair.Member.Forwards ?? []).Select(f => Runtime(f.Id) ?? f.Id)];
            return true;
        }
        outputs = [];
        return false;
    }

    private static GroupForward[] BuildForwards(string[] selected, string primary, GroupForward[]? existing,
        Func<string, MirrorGainState>? fallback = null)
    {
        return selected.Select(Stable).Where(id => !Ids.Equals(id, primary)).Distinct(Ids)
            .Select(id => existing?.FirstOrDefault(f => Ids.Equals(id, f.Id))
                ?? new GroupForward(id, fallback?.Invoke(id) ?? MirrorGainState.Default)).ToArray();
    }

    internal async Task<ControlReply> Select(string id, string preferred, string[]? selected)
    {
        if (AudioGroup.IsTarget(preferred) || selected?.Any(AudioGroup.IsTarget) == true)
            return new("error: invalid_group_target");
        if (StableOutput(preferred) is not { } primary)
            return new("error: " + L10n.T("Group.UnstableOutput"));

        GroupForward[]? forwards;
        lock (_edits)
        {
            if (Find(id) is not { } group) return new("error: " + L10n.T("Group.Missing"));
            try
            {
                forwards = selected == null ? group.Forwards?.Where(f => !Ids.Equals(f.Id, primary)).ToArray()
                    : BuildForwards(selected, primary, group.Forwards);
            }
            catch (InvalidOperationException ex) { return new("error: " + ex.Message); }
            if (InvalidPrimary(group, primary, forwards)) return Conflict();
            if (InvalidGroupOriginal(group, primary, forwards) is { } issue) return new("error: " + issue);
            Change(id, g => g with { Output = primary, Forwards = forwards }, true);
            if (group == Find(id) && !Status(id, Check.Playback).Success)
                Schedule(routes: true, id: id);
        }
        await Completion.ConfigureAwait(false);
        if (Find(id) is not { } current || !Ids.Equals(current.Output, primary) ||
            !(current.Forwards ?? []).Select(f => f.Id).SequenceEqual((forwards ?? []).Select(f => f.Id), Ids))
            return new("error: output_readback_mismatch");
        var status = Status(id, Check.Playback);
        return new(status.Success ? "ok" : "error: " + status.Text);
    }

    internal async Task<ControlReply> SelectGroupInput(string id, string? input)
    {
        if (AudioGroup.IsTarget(input) || PcRoutingApi.IsPhoneOutputDevice(input)) return new("error: invalid_input");
        var before = Find(id);
        Change(id, g => g with { Input = input }, true);
        if (before != null && before == Find(id) && !Status(id, Check.Recording).Success)
            Schedule(routes: true, id: id);
        await Completion.ConfigureAwait(false);
        if (Find(id) is not { } current || !Ids.Equals(current.Input, input)) return new("error: input_readback_mismatch");
        var status = Status(id, Check.Recording);
        return new(status.Success ? "ok" : "error: " + status.Text);
    }

    // Keep slider state when retargeting an existing edge. Validate and edit
    // against the current immutable group, not a stale canvas snapshot.
    internal string? EditForward(string id, string? key, string? previous, string? next)
    {
        if (AudioGroup.IsTarget(previous) || AudioGroup.IsTarget(next)) return L10n.T("Group.Unsupported");
        string? oldId = previous == null ? null : StableOutput(previous);
        string? newId = next == null ? null : StableOutput(next);
        if (previous != null && oldId == null || next != null && newId == null)
            return L10n.T("Group.UnstableOutput");
        lock (_edits)
        {
            if (Find(id) is not { } group) return L10n.T("Group.Missing");
            var member = key == null ? null : group.Members.FirstOrDefault(m => m.Key == key);
            if (key != null && member == null) return L10n.T("Group.Missing");
            var copy = (member == null ? group.Forwards : member.Forwards)?.ToList() ?? [];
            int index = copy.FindIndex(f => Ids.Equals(f.Id, oldId));
            if (oldId != null && index < 0) return L10n.T("Ov.CurrentUnavailable");
            if (newId == null)
            {
                if (index < 0) return null;
                copy.RemoveAt(index);
            }
            else
            {
                if (member == null && Ids.Equals(newId, group.Output) || copy.Any(f => Ids.Equals(f.Id, newId)))
                    return L10n.T("Group.Unsupported");
                if (index < 0) copy.Add(new(newId, MirrorGainState.Default));
                else copy[index] = copy[index] with { Id = newId };
                if (key?.StartsWith("ext:", StringComparison.Ordinal) != true &&
                    PhonePrimaryConflict(group.Output, copy.Select(f => f.Id))) return L10n.T("Group.PhonePrimaryConflict");
            }
            var updated = copy.ToArray();
            if (newId != null)
            {
                string? invalid = key == null ? InvalidGroupOriginal(group, group.Output ?? Default, updated)
                    : InvalidOriginal(key, group, group.Output ?? Default, updated, group);
                if (invalid != null) return invalid;
            }
            if (key == null) Change(id, g => g with { Forwards = updated }, route: true);
            else ChangeMember(key, m => m with { Forwards = updated });
            return null;
        }
    }

    // A group is valid only as the primary. Never hand its address to audio policy,
    // phone output resolution, or a capture-forward sink.
    internal async Task<ControlReply?> SelectAppAsync(AudioAppInfo app, string preferred, string[]? selected,
        GroupMember? offline = null, string? expectedGroup = null)
    {
        // Offline removals and plugin/external operations do not pass through ProductRouting.
        string? key = offline?.Key ?? Key(app);
        if (key == null) return await SelectInTurnAsync(app, preferred, selected, offline, expectedGroup).ConfigureAwait(false);
        using var turn = await RouteCoordinator.EnterAsync(key).ConfigureAwait(false);
        return await SelectInTurnAsync(app, preferred, selected, offline, expectedGroup).ConfigureAwait(false);
    }

    internal async Task<ControlReply?> SelectInTurnAsync(AudioAppInfo app, string preferred, string[]? selected,
        GroupMember? offline = null, string? expectedGroup = null)
    {
        bool logical = AudioGroup.IsTarget(preferred);
        if (app.AudioGroupId != null || selected?.Any(s => AudioGroup.IsTarget(s) && !Ids.Equals(s, preferred)) == true)
            return new("error: invalid_group_target");
        if (!logical && !Any && Pending.Length == 0) return null;
        string? key = offline?.Key ?? Key(app);
        if (key == null) return logical ? new("error: " + L10n.T("Group.Unstable")) : null;
        var (current, member) = _members.GetValueOrDefault(key);
        if (expectedGroup != null && current?.Id != expectedGroup) return new("error: not_member");
        var pending = Direct(key);
        if (!logical && current == null && pending == null) return null;
        if (logical && Target(preferred) == null) return new("error: " + L10n.T("Group.Missing"));
        if (offline == null && !app.IsExternal && Key((int)app.ProcessId) != key) return new("error: stale_process");
        var primary = logical ? preferred : StableOutput(preferred);
        if (primary == null) return new("error: " + L10n.T("Group.UnstableOutput"));
        var prior = member?.Forwards ?? pending?.Forwards;
        string[] extras;
        if (selected != null) extras = selected.Where(s => !AudioGroup.IsTarget(s)).ToArray();
        else if (prior != null) extras = prior.Select(f => f.Id).ToArray();
        else if (current != null || offline != null) extras = [];
        else
        {
            var selection = audio.ReadPlaybackSelection(app);
            var old = selection.Primary ?? Default;
            extras = selection.Outputs.Where(s => !Ids.Equals(s, old)).ToArray();
            if (!app.IsExternal && SavedPlaybackStore.ReadAll().TryGetValue(key, out var saved))
                extras = saved.Outputs.Where(s => !Ids.Equals(s, saved.Preferred)).ToArray();
        }
        GroupForward[] forwards;
        try
        {
            forwards = BuildForwards(extras, primary, prior, sink => audio.GetMirrorGain(app, Runtime(sink) ?? sink));
        }
        catch (InvalidOperationException ex) { return new("error: " + ex.Message); }
        lock (_edits)
        {
            var target = Target(preferred);
            if (logical && target == null) return new("error: " + L10n.T("Group.Missing"));
            if (!key.StartsWith("ext:", StringComparison.Ordinal) && Conflicts(target?.Output ?? primary, forwards))
                return Conflict();
            if (InvalidOriginal(key, target, target?.Output ?? primary, forwards, current) is { } issue) return new("error: " + issue);
            var latest = _members.GetValueOrDefault(key);
            if (latest.Group?.Id != current?.Id || latest.Member != member || pending != Direct(key))
                return new("error: stale_route");
            if (logical && current != null && Ids.Equals(current.Target, preferred))
            {
                if (!(member!.Forwards ?? []).SequenceEqual(forwards))
                    ChangeMember(key, m => m with { Forwards = forwards });
                else if (!string.IsNullOrEmpty(Error(key, Check.Playback)))
                    Schedule(routes: true, id: current.Id);
            }
            else
            {
                var label = offline?.Label ?? (app.ProcessId > 0 && app.DisplayName == null && app.ProcessName == null
                    ? ForegroundAppService.GetProcessNameSafe((int)app.ProcessId) : app.Label);
                SetPrimary(key, label ?? key, primary, forwards);
            }
        }
        await Completion.ConfigureAwait(false);
        var applied = _members.GetValueOrDefault(key);
        if (logical ? !Ids.Equals(applied.Group?.Target, preferred) ||
            !(applied.Member?.Forwards ?? []).Select(f => f.Id).SequenceEqual(forwards.Select(f => f.Id), Ids)
            : applied.Group != null)
            return new("error: output_readback_mismatch");
        string? error = Error(key, Check.Playback);
        if (RouteFeedback.AppliedNotSaved(error)) return new(error!);
        return new(string.IsNullOrEmpty(error) ? "ok" : "error: " + error);
    }

    internal MirrorGainState? ForwardGain(string? raw, string? sink)
    {
        if (!Any || sink == null || AudioGroup.StableKey(raw) is not { } key ||
            !_members.TryGetValue(key, out var pair)) return null;
        return pair.Group.EffectiveForwards(pair.Member).FirstOrDefault(f => Ids.Equals(f.Id, sink))?.Gain;
    }

    internal MirrorGainState? ChangeGain(AudioAppInfo app, string sink, int? level, bool? mute, bool toggle, int? maximum)
    {
        var group = For(app);
        if (group == null) return null;
        if (StableOutput(sink) is not { } target) return null;
        var member = Member(app);
        var forwards = member == null ? group.Forwards : member.Forwards;
        if (forwards?.FirstOrDefault(f => Ids.Equals(f.Id, target)) is not { } active) return null;
        var gain = active.Gain.WithChange(level, mute, toggle, maximum);
        if ((gain.Muted || gain.VolumePercent != 100) && OriginalForward(group, member, target)) return null;
        var updated = forwards.Select(f => Ids.Equals(f.Id, target) ? f with { Gain = gain } : f).ToArray();
        if (member != null) ChangeMember(member.Key, m => m with { Forwards = updated },
            gains: true);
        else Change(group.Id, g => g with { Forwards = updated }, gains: true);
        return gain;
    }

    private GroupRoute Snapshot(int pid, PlaybackAppIdentity app, string key)
    {
        string primary = Stable(audio.ReadDeviceRoute(pid, Flow.Render));
        var extra = LocalAppOutputMirrors.GetExtraOutputs(pid).Select(Stable).Where(id => !Ids.Equals(primary, id)).ToArray();
        if (SavedPlaybackStore.ReadAll().TryGetValue(app.Key, out var saved))
        {
            primary = saved.Preferred;
            extra = saved.Outputs.Where(id => !Ids.Equals(primary, id)).ToArray();
        }
        using var render = new PcRoutingPolicy(EDataFlow.eRender);
        using var input = new PcRoutingPolicy(EDataFlow.eCapture);
        return new(key, primary, extra, audio.ReadRoute(pid, Flow.Capture),
            render.GetDefaultEndPoint(pid, ERole.eConsole), input.GetDefaultEndPoint(pid, ERole.eConsole));
    }

    private async Task ReconcileRoutesAsync(HashSet<string>? dirty = null)
    {
        var targets = _routeTargets.ToArray();
        if (targets.Length == 0) return;
        long revision = Interlocked.Read(ref _routeRevision);
        bool Current() => Interlocked.Read(ref _routeRevision) == revision;
        var groups = _members;
        HashSet<string>? outputs = null, inputs = null;
        var completed = new Dictionary<string, GroupRoute?>();
        var failed = new Dictionary<string, (string? Playback, string? Recording)>();
        void Fail(string key, string? playback, string? recording)
        {
            var prior = failed.GetValueOrDefault(key);
            failed[key] = (prior.Playback ?? playback, prior.Recording ?? recording);
        }
        var applied = new Dictionary<string, PendingPlaybackRoute>();
        foreach (var (pid, app) in targets)
        {
            string key = AudioGroup.StableKey(app.Key)!;
            if (PlaybackAppIdentity.Read(pid) != app) { _routeTargets.Remove(pid); continue; }
            var (group, member) = groups.GetValueOrDefault(key);
            if (dirty != null && group != null && !dirty.Contains("") && !dirty.Contains(group.Id)) continue;
            var direct = group == null ? Direct(key) : null;
            string? output = group?.Output ?? direct?.Output, input = member?.Input ?? group?.Input ?? direct?.Input;
            var forwards = group != null ? group.EffectiveForwards(member!).ToArray() : direct?.Forwards;
            bool playback = output != null || forwards != null, recording = input != null;
            bool enabled = playback || recording;
            try
            {
                GroupRoute? baseline;
                lock (_levels)
                {
                    var prior = _original.GetValueOrDefault(key);
                    if (prior == null && !enabled)
                    {
                        if (group == null) _routeTargets.Remove(pid);
                        continue;
                    }
                    baseline = prior;
                    // Acquire each dimension independently: an input-only setting must
                    // neither open a stream nor pin an unrelated playback choice.
                    if (prior == null || playback && !prior.Playback || recording && !prior.Recording)
                    {
                        var now = Snapshot(pid, app, key);
                        baseline = prior == null ? now with { Playback = playback, Recording = recording } :
                            prior with
                            {
                                Output = prior.Playback ? prior.Output : now.Output,
                                Extras = prior.Playback ? prior.Extras : now.Extras,
                                Console = prior.Playback ? prior.Console : now.Console,
                                Input = prior.Recording ? prior.Input : now.Input,
                                InputConsole = prior.Recording ? prior.InputConsole : now.InputConsole,
                                Playback = playback || prior.Playback,
                                Recording = recording || prior.Recording
                            };
                        _original[key] = baseline;
                        try { Journal(); }
                        catch
                        {
                            if (prior == null) _original.Remove(key); else _original[key] = prior;
                            throw;
                        }
                    }
                }
                if (!Current()) { Schedule(routes: true); return; }
                string? playbackError = null, recordingError = null;
                if (baseline!.Playback)
                {
                    try
                    {
                        outputs ??= AudioTopologyService.Read(Flow.Render).RequireComplete().Select(d => d.Id).ToHashSet(Ids);
                        playbackError = await RestorePlaybackAsync(pid, app, group, direct, baseline, output, forwards,
                            outputs, Current).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        playbackError = error.Message;
                        ExceptionDiagnostics.Record("Groups.Playback", error);
                    }
                    if (!Current()) { Schedule(routes: true); return; }
                    if (PlaybackAppIdentity.Read(pid) != app) continue;
                }
                if (baseline.Recording)
                {
                    try
                    {
                        string? mic = input ?? baseline.Input;
                        if (AudioService.IsSystemDefault(mic)) mic = null;
                        if (!Ids.Equals(audio.ReadRoute(pid, Flow.Capture), mic))
                        {
                            inputs ??= AudioTopologyService.Read(Flow.Capture).RequireComplete().Select(d => d.Id).ToHashSet(Ids);
                            if (mic != null && !inputs.Contains(mic) ||
                                !PcRoutingApi.ApplyEndpoint(pid, EDataFlow.eCapture, mic).Success ||
                                !Ids.Equals(audio.ReadRoute(pid, Flow.Capture), mic))
                                recordingError = L10n.T("Ov.CurrentUnavailable");
                        }
                        if (recordingError == null && input == null)
                            RestoreConsole(pid, EDataFlow.eCapture, baseline.InputConsole);
                    }
                    catch (Exception error)
                    {
                        recordingError = error.Message;
                        ExceptionDiagnostics.Record("Groups.Recording", error);
                    }
                }
                if (playbackError != null || recordingError != null) Fail(key, playbackError, recordingError);
                else
                {
                    _inputErrors.TryRemove(key, out _);
                    if (group == null)
                    {
                        _errors.TryRemove(key, out _);
                        if (direct != null) applied[key] = direct;
                        _routeTargets.Remove(pid);
                    }
                    else _errors[key] = "";
                    if (!enabled || direct != null) completed[key] = null;
                    else if (baseline.Playback != playback || baseline.Recording != recording)
                        completed[key] = baseline with { Playback = playback, Recording = recording };
                }
            }
            catch (Exception error)
            {
                Fail(key, error.Message, error.Message);
                ExceptionDiagnostics.Record("Groups.Route", error);
            }
        }
        lock (_levels)
        {
            if (!Current()) { Schedule(routes: true); return; }
            // More than one PID can share the same preference key. A later
            // successful PID must not hide another instance's failed dimension.
            foreach (var (key, issues) in failed)
            {
                completed.Remove(key);
                _errors[key] = issues.Playback ?? "";
                if (issues.Recording == null) _inputErrors.TryRemove(key, out _);
                else _inputErrors[key] = issues.Recording;
            }
            if (completed.Count > 0)
            {
                foreach (var (key, prior) in completed)
                {
                    if (prior == null) _original.Remove(key); else _original[key] = prior;
                }
                Journal();
            }
        }
        foreach (var (key, route) in applied)
            if (!failed.ContainsKey(key)) FinishDirect(route);
    }

    internal static bool SamePlaybackEndpoint(string? first, string? second, string? currentDefault)
    {
        if (AudioService.IsSystemDefault(first)) first = currentDefault;
        if (AudioService.IsSystemDefault(second)) second = currentDefault;
        return !string.IsNullOrEmpty(first) && Ids.Equals(first, second);
    }

    private async Task<string?> RestorePlaybackAsync(int pid, PlaybackAppIdentity app, AudioGroup? group,
        PendingPlaybackRoute? direct, GroupRoute baseline, string? output, GroupForward[]? forwards,
        HashSet<string> outputs, Func<bool> current)
    {
        string wanted = output ?? baseline.Output ?? Default;
        var desired = (forwards?.Select(f => f.Id) ?? baseline.Extras).Prepend(wanted).Distinct(Ids).ToArray();
        if (PhonePrimaryConflict(wanted, desired)) return "unsupported";

        // Resolve each phone once. A disconnect between two lookups must not
        // substitute a different primary or pass a null sink to the route writer.
        string? Resolve(string id) => AudioService.IsSystemDefault(id) ? outputs.Count != 0 ? id : null
            : PluginHost.IsSink(id) ? PluginHost.Available(id) ? id : null
            : PcRoutingApi.IsPhoneOutputDevice(id) ? Runtime(id) : outputs.Contains(id) ? id : null;
        var resolved = desired.Select(Resolve).ToArray();
        string? primary = resolved[0];
        string[] ready = resolved.OfType<string>().Distinct(Ids).ToArray();
        bool complete = ready.Length == desired.Length;
        if (group != null && ready.Length > 1 && ready.Any(AudioService.IsSystemDefault))
        {
            // Preserve standby preferences so they reactivate when default changes.
            string currentDefault = ProductAudio.DefaultId(Flow.Render, Role.Multimedia);
            ready = ready.Where(id => Ids.Equals(id, primary) ||
                !SamePlaybackEndpoint(id, primary, currentDefault)).ToArray();
        }
        if (primary == null || ready.All(id => PcRoutingApi.IsPhoneOutputDevice(id) || PluginHost.IsSink(id)) && !complete)
        {
            string? actual = audio.ReadDeviceRoute(pid, Flow.Render);
            if (!PcRoutingApi.IsPhoneOutputDevice(actual) && LocalAppOutputMirrors.GetExtraOutputs(pid).Length != 0)
                await AppPlaybackOutputs.RestoreAsync(pid, app, [actual ?? Default], actual ?? Default,
                    current, remember: false).ConfigureAwait(false);
            return L10n.T("Ov.CurrentUnavailable");
        }
        bool applied = await AppPlaybackOutputs.RestoreAsync(pid, app, ready, primary, current, remember: false)
            .ConfigureAwait(false);
        if (!current() || PlaybackAppIdentity.Read(pid) != app) return L10n.T("Ov.CurrentUnavailable");
        LocalAppOutputMirrors.RefreshGroupGains(pid);
        if (!applied || !complete) return L10n.T("Ov.CurrentUnavailable");
        if (output == null) RestoreConsole(pid, EDataFlow.eRender, baseline.Console);
        if (direct != null)
        {
            foreach (var f in direct.Forwards ?? [])
                CaptureForwardGainPreferences.Save(app.Key, f.Id, f.Gain);
            LocalAppOutputMirrors.RefreshGroupGains(pid);
            if (!RouteCoordinator.Commit(pid, app, ready, primary))
                return RouteFeedback.NotSaved + L10n.T("St.SaveFailed");
        }
        return null;
    }

    private static void RestoreConsole(int pid, EDataFlow flow, string? value)
    {
        using var policy = new PcRoutingPolicy(flow);
        if (!Ids.Equals(policy.GetDefaultEndPoint(pid, ERole.eConsole), value))
            System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(policy.SetDefaultEndPoint(value, pid, ERole.eConsole));
    }
}
