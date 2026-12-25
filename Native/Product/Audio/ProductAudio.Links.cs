using System.Runtime.InteropServices;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal enum VolumeTargetKind { Endpoint, App, Forward }

internal readonly record struct VolumeUpdate(
    VolumeTargetKind Kind,
    Flow Flow,
    string? Identity,
    string? Output,
    VolumeState State)
{
    internal static VolumeUpdate Endpoint(Flow flow, string endpointId, VolumeState state) =>
        new(VolumeTargetKind.Endpoint, flow, null, endpointId, state);

    internal static VolumeUpdate App(string identity, VolumeState state, Flow flow = Flow.Render) =>
        new(VolumeTargetKind.App, flow, identity, null, state);

    internal static VolumeUpdate Forward(string identity, string sinkId, VolumeState state) =>
        new(VolumeTargetKind.Forward, Flow.Render, identity, sinkId, state);
}

internal sealed class LinkFailure(int succeeded, int total, Exception? cause = null)
    : InvalidOperationException(L10n.T("Tray.AudioActionFailed"), cause)
{
    internal int Succeeded => succeeded;
    internal int Total => total;
}

internal sealed partial class ProductAudio
{
    internal const string SystemScope = "system";
    private AppConfig? _config;
    internal event Action<List<VolumeUpdate>>? VolumeChanged;

    internal bool HasAppLinks => _config?.PlaybackVolumeLinks is { } map &&
        (map.Count > 1 || !map.ContainsKey(SystemScope));

    internal string? LinkScope(AudioAppInfo app) => app.AudioGroupId != null ? app.Identity : Groups.Key(app);

    private string[]? AppLinks(AudioAppInfo app)
    {
        var links = _config?.PlaybackVolumeLinks;
        if (links == null || links.Count == 1 && links.ContainsKey(SystemScope)) return null;
        return LinkScope(app) is { } scope && links.GetValueOrDefault(scope) is { Length: > 1 } ids ? ids : null;
    }

    // Only explicit commands enter here. COM notifications and UI confirmations never submit writes.
    private VolumeState LinkedEndpoints(string[] ids, string? endpoint, int? level, bool? mute,
        int delta, bool toggle, VolumeDrag? drag)
    {
        List<VolumeUpdate> updates = [];
        try
        {
            using var apartment = new MtaScope();
            lock (_volumeGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                using var devices = new Endpoints();
                string? requested = string.IsNullOrEmpty(endpoint) || AudioService.IsSystemDefault(endpoint)
                    ? null : AudioPolicyConfig.UnpackDeviceId(endpoint);
                using var device = requested == null ? devices.Default(Flow.Render, Role.Console) : devices.Open(requested);
                string source = requested ?? Endpoints.Id(device);
                using var volume = Endpoints.Activate(device, Endpoints.VolumeInterface);
                if (!ids.Contains(source, StringComparer.OrdinalIgnoreCase))
                {
                    var single = Change([volume], true, level, mute, delta, toggle);
                    updates.Add(VolumeUpdate.Endpoint(Flow.Render, source, single));
                    return single;
                }

                var before = ReadEndpoint(volume);
                var result = WriteEndpoint(volume, before,
                    level ?? (delta != 0 ? Math.Clamp(before.Percent + delta, 0, 100) : null),
                    mute ?? (toggle ? !before.Muted : null));
                updates.Add(VolumeUpdate.Endpoint(Flow.Render, source, result));
                var link = VolumeLink.Begin(ids, source, source, before.Percent, result.Percent,
                    mute.HasValue || toggle ? result.Muted : null, drag);
                if (!link.Changed) return result;

                int failed = 0, total = 1;
                Exception? failure = null;
                foreach (var id in ids)
                {
                    if (!link.Peer(id) || AudioService.IsSystemDefault(id)) continue;
                    try
                    {
                        using var peer = devices.Open(id);
                        if (peer.UInt32(6) != 1) continue; // IMMDevice.GetState, inactive preferences stay dormant
                        using var control = Endpoints.Activate(peer, Endpoints.VolumeInterface);
                        var current = ReadEndpoint(control);
                        var target = link.Target(id, current.Percent, current.Muted);
                        var actual = WriteEndpoint(control, current, target.Level, target.Mute);
                        if (target.Level.HasValue) drag?.Applied(id, actual.Percent);
                        if (current != actual) updates.Add(VolumeUpdate.Endpoint(Flow.Render, id, actual));
                    }
                    catch (COMException e) when (e.HResult == unchecked((int)0x80070490)) { continue; }
                    catch (Exception e) { failed++; failure ??= e; }
                    total++;
                }
                if (failed > 0) throw new LinkFailure(total - failed, total, failure);
                return result;
            }
        }
        finally
        {
            PublishVolumeUpdates(updates);
        }
    }

    private static VolumeState ReadEndpoint(Com control)
    {
        var (level, muted) = Endpoints.ReadVolume(control, true);
        return new((int)Math.Round(level * 100), muted, 1);
    }

    private static VolumeState WriteEndpoint(Com control, VolumeState before, int? level, bool? mute)
    {
        int percent = before.Percent;
        bool muted = before.Muted;
        if (level is { } value && value != percent)
        {
            Endpoints.SetVolume(control, true, Math.Clamp(value, 0, 100) / 100f, Context);
            percent = (int)Math.Round(control.Scalar(9) * 100);
            if (percent == before.Percent && value != before.Percent)
                throw new InvalidOperationException(L10n.T("Tray.AudioActionFailed"));
        }
        if (mute is { } target && target != muted)
        {
            Endpoints.SetMute(control, true, target, Context);
            muted = control.UInt32(15) != 0;
            if (muted != target) throw new InvalidOperationException(L10n.T("Tray.AudioActionFailed"));
        }
        return new(percent, muted, 1);
    }

    internal bool CanAdjustForward(AudioAppInfo app, string sink, string? currentDefault)
    {
        if (app.IsExternalOffline || AudioGroup.IsTarget(sink) ||
            AudioGroups.StableOutput(sink) is not { } stable) return false;
        if (Groups.For(app) is { } group)
        {
            var member = Groups.Member(app);
            return !AudioGroups.SamePlaybackEndpoint(stable, group.Output, currentDefault)
                && !AudioGroups.OriginalForward(group, member, stable)
                && (member == null ? group.Forwards : member.Forwards)?.Any(f => Same(f.Id, stable)) == true;
        }
#if SONICROUTE_PHONE
        if (app.IsExternal && !PluginHost.IsSource(app)) return ExternalAudio?.HasAdjustableMirror(app, sink) == true;
#endif
        return SupportsMirrorVolumeLimit(app, sink);
    }

    // A primary is the existing logical session/group level. A forward is its own
    // sink gain, never the Windows endpoint scalar. One lock orders commands from
    // separate UI writers, the pipe, hotkeys and automation.
    private VolumeState LinkedApp(AudioAppInfo app, string[] ids, string? sink, int? level, bool? mute,
        int delta, bool toggle, VolumeDrag? drag, BatchSource? batch = null)
    {
        List<VolumeUpdate> updates = [];
        try
        {
            using var apartment = new MtaScope();
            lock (_volumeGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (app.IsExternalOffline || !app.IsExternal && app.AudioGroupId == null &&
                    AudioGroups.Key((int)app.ProcessId) != LinkScope(app))
                    throw new InvalidOperationException(L10n.T("Tray.AppUnavailable"));
                var group = Groups.For(app);
                if (app.AudioGroupId != null && group == null)
                    throw new InvalidOperationException(L10n.T("Group.Missing"));
                var member = group == null ? null : Groups.Member(app);
                string? route = group == null ? ReadRoute(app, Flow.Render) : member == null ? group.Output : group.Target;
                string? primary = AudioGroup.IsTarget(route) ? route : AudioGroups.StableOutput(route);
                if (primary == null || sink == null && !ids.Contains(primary, StringComparer.OrdinalIgnoreCase))
                {
                    if (batch != null) return batch.After;
                    if (sink != null) throw new InvalidOperationException(L10n.T("Ov.CurrentUnavailable"));
                    var single = Primary(app, level, mute, delta, toggle);
                    if (single.Count > 0) updates.Add(VolumeUpdate.App(app.Identity, single));
                    return single;
                }
                if (sink != null && Same(primary, sink)) throw new InvalidOperationException(L10n.T("Ov.CurrentUnavailable"));
                string source = sink ?? primary;
                var edit = group == null ? null : new GroupVolumeEdit(group, member);
                string? currentDefault = null;
                if (group != null && (AudioService.IsSystemDefault(group.Output) || ids.Any(AudioService.IsSystemDefault)))
                    currentDefault = DefaultId(Flow.Render);

                VolumeState Apply(string id, string? runtime, VolumeLink? propagation, out int original)
                {
                    bool main = runtime == null;
                    // Keep the original per-session fractional bases for managed relative commands.
                    // The first session supplies the displayed level and the one shared sink delta.
                    if (main && propagation == null && !app.IsExternal && app.AudioGroupId == null &&
                        delta != 0 && level == null && !toggle && Groups.NeedsWatch)
                    {
                        int initial = 0;
                        if (Groups.TryVolume((int)app.ProcessId, Flow.Render, null, mute, delta, false,
                            out var managed, original: value => initial = value))
                        {
                            original = initial;
                            if (managed.Percent != initial || mute.HasValue) updates.Add(VolumeUpdate.App(app.Identity, managed));
                            return managed;
                        }
                    }
                    VolumeState before;
                    if (main && app.AudioGroupId != null) before = new(group!.Volume, group.Muted, 1);
                    else if (main) before = Primary(app);
                    else
                    {
                        var gain = GetMirrorGain(app, runtime!);
                        before = new(gain.VolumePercent, gain.Muted, 1) { Maximum = gain.MaximumVolumePercent };
                    }
                    if (before.Count == 0 || before.Percent < 0) throw new InvalidOperationException(L10n.T("Ov.NoOutputSession"));
                    original = before.Percent;
                    int? requested = level;
                    bool? muted = mute ?? (toggle ? !before.Muted : null);
                    if (propagation is { } peer)
                    {
                        (requested, muted) = peer.Target(id, original, before.Muted, before.Maximum);
                        if (before.Count > 1) muted = peer.Mute;
                    }
                    else if (level.HasValue || delta != 0)
                        requested = Math.Clamp(level ?? original + delta, 0, before.Maximum);
                    if (requested == original && before.Count == 1) requested = null;
                    if (muted == before.Muted && before.Count == 1) muted = null;
                    if (requested == null && muted == null)
                    {
                        if (propagation == null)
                            updates.Add(main ? VolumeUpdate.App(app.Identity, before) : VolumeUpdate.Forward(app.Identity, runtime!, before));
                        return before;
                    }
                    VolumeState actual;
                    if (main && app.AudioGroupId == null)
                        actual = Primary(app, requested, muted, known: before);
                    else if (edit != null)
                    {
                        actual = before with { Percent = requested ?? original, Muted = muted ?? before.Muted };
                        edit.Put(main ? null : id, actual);
                    }
                    else
                    {
                        var applied = WriteMirror(app, runtime!, requested, muted, false, null, true, drag);
                        actual = new(applied.VolumePercent, applied.Muted, 1) { Maximum = applied.MaximumVolumePercent };
                        if (actual.Maximum != before.Maximum || requested.HasValue && actual.Percent != requested ||
                            !CanAdjustForward(app, runtime!, currentDefault))
                            throw new InvalidOperationException(L10n.T("Ov.CurrentUnavailable"));
                    }
                    if (actual.Count < before.Count || muted.HasValue && actual.Muted != muted)
                        throw new InvalidOperationException(L10n.T("Tray.AudioActionFailed"));
                    if (propagation != null && requested.HasValue) drag?.Applied(id, actual.Percent);
                    if (edit == null || main && member != null)
                        updates.Add(main ? VolumeUpdate.App(app.Identity, actual) : VolumeUpdate.Forward(app.Identity, runtime!, actual));
                    return actual;
                }

                int start;
                VolumeState result;
                if (batch == null)
                {
                    string? runtime = AudioGroups.Runtime(sink);
                    if (sink != null && (runtime == null || !CanAdjustForward(app, runtime, currentDefault)))
                        throw new InvalidOperationException(L10n.T("Ov.CurrentUnavailable"));
                    result = Apply(source, runtime, null, out start);
                }
                else { start = batch.Before; result = batch.After; }
                var link = VolumeLink.Begin(ids, primary, source, start, result.Percent,
                    mute.HasValue || toggle ? result.Muted : null, drag);
                int failed = 0, total = 1;
                Exception? failure = null;
                if (link.Changed)
                    foreach (var id in ids)
                    {
                        if (!link.Peer(id)) continue;
                        // A saved ID can be dormant after rerouting. Never recreate its route.
                        try
                        {
                            bool main = Same(primary, id);
                            string? runtime = main ? null : AudioGroups.Runtime(id);
                            if (!main && (runtime == null || !CanAdjustForward(app, runtime, currentDefault))) continue;
                            if (batch != null && !batch.Written.Add((LinkScope(app)!, id))) continue;
                            Apply(id, runtime, link, out _);
                        }
                        catch (Exception error) { failed++; failure ??= error; }
                        total++;
                    }
                if (edit != null && edit.Changed)
                {
                    Groups.ApplyLinked(edit, drag);
                    if (edit.Primary != null) updates.Add(VolumeUpdate.App(app.Identity, edit.Primary));
                    foreach (var (id, value) in edit.Forwards)
                        updates.Add(VolumeUpdate.Forward(app.Identity, AudioGroups.Runtime(id) ?? id, value));
                }
                if (failed > 0) throw new LinkFailure(total - failed, total, failure);
                return result;
            }
        }
        finally
        {
            PublishVolumeUpdates(updates);
        }
    }

    private sealed record BatchSource(int Before, VolumeState After, HashSet<(string Scope, string Output)> Written);
}

internal sealed class GroupVolumeEdit(AudioGroup group, GroupMember? member)
{
    internal AudioGroup Group => group;
    internal GroupMember? Member => member;
    internal VolumeState? Primary;
    internal readonly Dictionary<string, VolumeState> Forwards = new(StringComparer.OrdinalIgnoreCase);
    internal bool Changed => Primary != null || Forwards.Count > 0;
    internal void Put(string? id, VolumeState value)
    {
        if (id == null) Primary = value;
        else Forwards[id] = value;
    }
}

internal sealed partial class AudioGroups
{
    // Publish the bus scalar and all changed sinks together. Reconcile once,
    // without a catalog/route refresh or an intermediate gain on member sessions.
    internal void ApplyLinked(GroupVolumeEdit edit, VolumeDrag? drag)
    {
        GroupForward[]? Update(GroupForward[]? outputs) => edit.Forwards.Count == 0 ? outputs :
            outputs?.Select(f => edit.Forwards.TryGetValue(f.Id, out var v)
                ? f with { Gain = f.Gain.WithChange(v.Percent, v.Muted, false, null) } : f).ToArray();

        lock (_edits)
        {
            if (_closing || !ReferenceEquals(Find(edit.Group.Id), edit.Group))
                throw new InvalidOperationException(L10n.T("Config.SharedConflict"));
            var g = edit.Group;
            var next = edit.Member == null ? g with
            {
                Volume = edit.Primary?.Percent ?? g.Volume, Muted = edit.Primary?.Muted ?? g.Muted,
                Forwards = Update(g.Forwards)
            } : g with
            {
                Members = g.Members.Select(m => m == edit.Member ? m with { Forwards = Update(m.Forwards) } : m).ToArray()
            };
            EditRoutes(state => (state.Groups.Select(item => item == g ? next : item).ToArray(), state.Pending),
                false, g.Id, gains: edit.Forwards.Count > 0, linked: true, drag: drag);
        }
    }
}
