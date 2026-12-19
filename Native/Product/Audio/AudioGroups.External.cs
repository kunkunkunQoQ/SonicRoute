#if SONICROUTE_PHONE
using SonicRoute.AirPlay;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Core.Models;

namespace SonicRoute.Native.Product;

internal sealed partial class AudioGroups
{
    private sealed record Receiver(AudioAppInfo App, IPhoneAudioSession Session, string[] Outputs)
    {
        internal readonly Dictionary<string, MirrorGainState> OriginalGains = new(Ids);
        internal bool Routed;
    }

    private readonly Dictionary<string, Receiver> _receivers = new();

    // Called once per source, before any player can receive data. Playback only
    // reads the published immutable index, never a config file, lock or UI object.
    internal static PcmGroupLevel ExternalLevel(string? preferenceKey)
    {
        if (string.IsNullOrWhiteSpace(preferenceKey) ||
            preferenceKey.StartsWith(ExternalAudioBridge.AirPlaySourcePrefix + "name:", StringComparison.Ordinal)) return new();
        // The Full host starts groups before receivers, but retires them before
        // the Android/AirPlay players. Do not bind an old stream to a new host.
        var owner = PcRoutingApi.Groups;
        string key = "ext:" + preferenceKey;
        string analysisKey = PluginExternal.AnalysisKey(key);
        return new(Read, CaptureForwardGainPreferences.PersistentOutputId)
        {
            Player = PluginExternal.Create,
            Filter = (samples, edge) => PluginExternal.Filter(samples, owner, key, analysisKey, edge)
        };

        (float Group, float? Mirror) Read(string? sink)
        {
            if (owner == null) return (0, null);
            var members = owner._members;
            // Check the volatile shutdown bit *after* taking the snapshot: an
            // empty detached index must never appear to be a normal group exit.
            if (owner._closing) return (0, null);
            if (!members.TryGetValue(key, out var pair)) return (1, null);
            var group = pair.Group;
            float level = group.Muted ? 0 : group.Volume / 100f;
            if (sink == null) return (level, null);
            // EffectiveForwards order, without an iterator or a closure per buffer.
            return (level, Find(pair.Member.Forwards, sink) ?? Find(group.Forwards, sink));
        }

        static float? Find(GroupForward[]? outputs, string sink)
        {
            if (outputs != null)
                foreach (var output in outputs)
                    if (Ids.Equals(output.Id, sink)) return output.Gain.Muted ? 0 : output.Gain.VolumePercent / 100f;
            return null;
        }
    }

    private void ForgetExternal(string key)
    {
        _receivers.Remove(key);
        _errors.TryRemove(key, out _);
        _sessionErrors.TryRemove(key, out _);
        _inputErrors.TryRemove(key, out _);
    }

    private volatile string[] _missingPhones = [];
    internal IReadOnlyList<string> MissingPhones => _missingPhones;
    private void UpdatePhoneTargets()
    {
        var missing = new HashSet<string>(Ids);
        void Add(string? id)
        {
            if (id != null && PcRoutingApi.IsPhoneOutputDevice(id) && Runtime(id) == null) missing.Add(id);
        }
        foreach (var (key, pair) in _members)
        {
            if (!_errors.ContainsKey(key)) continue; // Do not start discovery for offline members.
            Add(pair.Group.Output);
            foreach (var sink in pair.Group.EffectiveForwards(pair.Member)) Add(sink.Id);
        }
        foreach (var route in Pending)
        {
            if (!_errors.ContainsKey(route.Key)) continue;
            Add(route.Output);
            foreach (var sink in route.Forwards ?? []) Add(sink.Id);
        }
        if (missing.SetEquals(_missingPhones)) return;
        _missingPhones = missing.ToArray();
        AppPlaybackRestore.GroupOutputsChanged();
    }

    private async Task ReconcileExternalAsync(bool scan, bool routes, HashSet<string> dirty, bool gains = false)
    {
        if (_closing || audio.ExternalAudio is not { } bridge) return;
        // During a keep-original recapture only the decoder is retired. The
        // output lifetime (and therefore our original personal route) survives.
        static bool Recapturing(IPhoneAudioSession source) => source is AndroidAudioSession
            { CanChangeActiveOutputs: true, State.State: not CaptureState.Receiving };
        long revision = Interlocked.Read(ref _routeRevision);
        var groups = _members;
        if (scan && (Pending.Any(p => p.Key.StartsWith("ext:", StringComparison.Ordinal)) || groups.Keys.Any(k => k.StartsWith("ext:", StringComparison.Ordinal)) || _receivers.Count > 0))
        {
            List<AudioAppInfo> live = [];
            bridge.AppendExternalApps(live, false);
            var seen = new HashSet<string>();
            foreach (var app in live)
            {
                if (Key(app) is not { } key || !groups.ContainsKey(key) && Direct(key) == null ||
                    bridge.FindSession(app.ExternalSourceId) is not { State.State: CaptureState.Receiving } session) continue;
                seen.Add(key);
                if (_receivers.TryGetValue(key, out var prior) && ReferenceEquals(prior.Session, session)) continue;
                if (prior?.Session.Pcm is { } replaced) replaced.GroupGain = 1;
                _receivers[key] = new(app, session, bridge.GetExternalOutputs(app, includeRequiredPhonePlayback: true));
            }
            foreach (var (key, receiver) in _receivers.ToArray())
            {
                if (seen.Contains(key) || Recapturing(receiver.Session) || !groups.ContainsKey(key) && Direct(key) == null) continue;
                if (receiver.Session.Pcm is { } pcm) pcm.GroupGain = 1;
                ForgetExternal(key);
            }
        }
        foreach (var (key, receiver) in _receivers.ToArray())
        {
            var (group, member) = groups.GetValueOrDefault(key);
            if (group != null && !dirty.Contains("") && !dirty.Contains(group.Id)) continue;
            var app = receiver.App;
            var session = receiver.Session;
            bool Active() => !_closing && revision == Interlocked.Read(ref _routeRevision) &&
                ReferenceEquals(session, bridge.FindSession(app.ExternalSourceId)) && session.State.State == CaptureState.Receiving;
            if (!Active())
            {
                if (Recapturing(session)) continue;
                if (revision == Interlocked.Read(ref _routeRevision))
                {
                    if (session.Pcm is { } retired) retired.GroupGain = 1;
                    ForgetExternal(key);
                }
                else Schedule(external: true);
                continue;
            }
            try
            {
                float gain = group == null ? 1 : group.Muted ? 0 : group.Volume / 100f;
                void ApplyLevel()
                {
                    var pcm = session.Pcm;
                    if (pcm != null) pcm.GroupGain = gain;
                    if (group != null && (pcm == null || pcm.GroupGain != gain ||
                        session is AndroidAudioSession { UsesSourcePhonePlayback: true } && gain != 1))
                        _sessionErrors[key] = "unsupported";
                    else _sessionErrors.TryRemove(key, out _);
                }
                ApplyLevel();
                if (group?.Input != null) _inputErrors[key] = "unsupported";
                else _inputErrors.TryRemove(key, out _);
                bool Original(string? id) => session is AndroidAudioSession && Ids.Equals(
                    bridge.AddressedOutput(app, id), bridge.AddressedOutput(app, AndroidAudioSession.SourcePhoneOutputId));
                static bool Adjustable(MirrorGainState level) => level.Muted || level.VolumePercent != 100;
                bool unsupported = false;
                if (routes || gains)
                {
                    if (group == null && Direct(key) is { } direct)
                    {
                        var resolved = (direct.Forwards ?? []).Select(f => f.Id).Prepend(direct.Output).Distinct(Ids)
                            .ToDictionary(id => id, id => Runtime(id) ?? throw new IOException(L10n.T("Ov.CurrentUnavailable")), Ids);
                        var ids = resolved.Values.Distinct(Ids).ToArray();
                        if ((direct.Forwards ?? []).Any(sink => Original(resolved[sink.Id]) && Adjustable(sink.Gain)))
                            throw new NotSupportedException();
                        if (_closing) return;
                        var result = await bridge.ApplyExternalOutputsAsync(app, ids, ids[0]).ConfigureAwait(false);
                        if (!Active()) { Schedule(external: true); continue; }
                        if (result.Text.StartsWith("error", StringComparison.Ordinal)) throw new IOException(result.Text);
                        // A phone may have disappeared or been rebound while the
                        // output change was awaiting confirmation. Keep the pending
                        // restore until every original target and gain still matches.
                        foreach (var (id, output) in resolved)
                            if (!Ids.Equals(output, Runtime(id))) throw new IOException(L10n.T("Ov.CurrentUnavailable"));
                        foreach (var sink in direct.Forwards ?? [])
                        {
                            var id = resolved[sink.Id];
                            if (Original(id)) continue; // Original playback has no independent PCM fader.
                            if (!Active() || !bridge.GetExternalOutputs(app).Skip(1).Any(output =>
                                Ids.Equals(bridge.AddressedOutput(app, output), bridge.AddressedOutput(app, id))) ||
                                bridge.SetMirrorGain(app, id, sink.Gain.VolumePercent, sink.Gain.Muted,
                                    false, sink.Gain.MaximumVolumePercent, true) != sink.Gain)
                                throw new IOException(L10n.T("Ov.CurrentUnavailable"));
                        }
                        if (!Active()) { Schedule(external: true); continue; }
                        ForgetExternal(key);
                        FinishDirect(direct);
                        continue;
                    }
                    var setting = group?.Output;
                    var extras = group?.EffectiveForwards(member!).ToArray();
                    bool owns = setting != null || extras != null;
                    if (owns || receiver.Routed)
                    {
                        string primary = setting ?? receiver.Outputs.FirstOrDefault() ?? Default;
                        var ids = new[] { primary }.Concat(extras?.Select(f => f.Id) ?? receiver.Outputs.Skip(1))
                            .Distinct(Ids).ToArray();
                        string? Resolve(string id)
                        {
                            if (AudioService.IsSystemDefault(id)) return null;
                            if (id == AndroidAudioSession.SourcePhoneOutputId) return id;
                            return Runtime(id) ?? throw new IOException(L10n.T("Ov.CurrentUnavailable"));
                        }
                        var outputs = ids.Select(Resolve).ToArray();
                        string? preferred = outputs[0];
                        if (preferred != null && outputs.Contains(null)) throw new NotSupportedException();
                        if (session is AndroidAudioSession { State.Device: { IsApp: true } device })
                            outputs = AppCapturePermission.WithLocalPlayback(device, outputs);
                        // An Android original is not a controllable PCM sink.
                        // Do not enable it through a muted/attenuated group, or
                        // claim an independent volume change on that branch.
                        if (group != null && session is AndroidAudioSession phone && outputs.Any(Original) &&
                            (!phone.UsesSourcePhonePlayback && gain != 1 ||
                             extras?.Any(f => Original(Runtime(f.Id)) && Adjustable(f.Gain)) == true))
                            throw new NotSupportedException();
                        var addressed = outputs.Select(o => bridge.AddressedOutput(app, o ?? Default)).ToHashSet(Ids);
                        bool Matches() => addressed.SetEquals(bridge.GetExternalOutputs(app, true)
                            .Select(o => bridge.AddressedOutput(app, o))) && Ids.Equals(
                                bridge.AddressedOutput(app, session.State.OutputId ?? Default),
                                bridge.AddressedOutput(app, preferred ?? Default));
                        if (routes && !Matches())
                        {
                            if (session is AirPlayAudioOutput player)
                                await player.RestoreOutputsAsync(outputs, Active, preferred).ConfigureAwait(false);
                            else if (session is AndroidAudioSession android)
                                await android.RestoreOutputsAsync(outputs, Active, preferred).ConfigureAwait(false);
                            else throw new NotSupportedException();
                            if (!Active()) { Schedule(external: true); continue; }
                            if (!Matches()) throw new IOException(L10n.T("Ov.CurrentUnavailable"));
                        }
                        if (routes) receiver.Routed = owns;
                        ApplyLevel();
                        foreach (string id in bridge.GetExternalOutputs(app).Skip(1))
                        {
                            if (Original(id)) continue;
                            var requested = extras?.FirstOrDefault(f => Ids.Equals(f.Id, Stable(id)))?.Gain;
                            if (requested == null && !receiver.OriginalGains.ContainsKey(id)) continue;
                            receiver.OriginalGains.TryAdd(id, bridge.GetMirrorGain(app, id));
                            var desired = requested ?? receiver.OriginalGains[id];
                            var observed = bridge.SetMirrorGain(app, id, desired.VolumePercent, desired.Muted,
                                false, desired.MaximumVolumePercent, false);
                            if (observed != desired) unsupported = true;
                            if (!requested.HasValue) receiver.OriginalGains.Remove(id);
                        }
                    }
                    if (routes || unsupported) _errors[key] = unsupported ? "unsupported" : "";
                }
                _errors.TryAdd(key, ""); // A level-only edit must not clear an earlier route error.
                if (group == null) ForgetExternal(key);
            }
            catch (NotSupportedException) { _errors[key] = "unsupported"; }
            catch (Exception ex)
            {
                _errors[key] = ex.Message;
                ExceptionDiagnostics.Record("Groups.External", ex);
            }
        }
    }
}
#endif
