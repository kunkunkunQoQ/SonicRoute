using System.Runtime.InteropServices;
using SonicRoute.Native.Audio;
using SonicRoute.Core.Models;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class ProductAudio
{
    internal (int Succeeded, int Total) BatchVolume(Flow flow, int? pid, int? level, int? delta,
        bool? mute, CancellationToken token)
    {
        Dictionary<int, VolumeUpdate> batchUpdates = [];
        try
        {
            using var apartment = new MtaScope();
            lock (_volumeGate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                List<Com> volumes = [];
                Dictionary<Com, int> sessionPids = [];
                Dictionary<int, HashSet<string>>? managed = null;
                // Keep the existing one-pass session batch and its per-instance precision.
                // Only the first confirmed primary per PID can drive a shared forward.
                bool linkApps = flow == Flow.Render && HasAppLinks;
                Dictionary<int, (AudioAppInfo App, string[] Ids)>? linked = null;
                Dictionary<Com, int>? raw = null;
                HashSet<(string Scope, string Output)>? written = null;
                int linkFailures = 0;
                int unknown = 0;
                Dictionary<uint, bool> internalByPid = new();
                bool IsInternal(uint p)
                {
                    if (internalByPid.TryGetValue(p, out bool result)) return result;
                    internalByPid[p] = result = Core.AudioService.IsInternalApplication(p,
                        p <= int.MaxValue ? Core.ForegroundAppService.GetProcessNameSafe((int)p) : null);
                    if (linkApps && !result && p <= int.MaxValue)
                    {
                        var app = new AudioAppInfo { ProcessId = p };
                        if (AppLinks(app) is { } selection) (linked ??= [])[(int)p] = (app, selection);
                    }
                    return result;
                }
                try
                {
                    using var devices = new Endpoints();
                    VisitAll(devices, flow, (p, state, control) =>
                    {
                        if (state != 2 && (pid == null || p == pid) && p != 0 && !IsInternal(p))
                        {
                            if (flow == Flow.Render && p <= int.MaxValue && Groups is { NeedsWatch: true } &&
                                Groups.ControlsPlayback((int)p))
                            {
                                // The live group index may not yet include a new
                                // session of an already registered PID. Match this
                                // scan's exact instances; never write a raw fallback.
                                managed ??= [];
                                if (!managed.TryGetValue((int)p, out var instances))
                                    managed[(int)p] = instances = [];
                                try
                                {
                                    using var ctl = control.Query(Endpoints.SessionControl2);
                                    string token = Endpoints.SessionId(ctl, instance: true);
                                    if (string.IsNullOrEmpty(token)) ++unknown;
                                    else instances.Add(flow + ":" + token);
                                }
                                catch (COMException) { ++unknown; }
                            }
                            else
                            {
                                var v = control.Query(Endpoints.SimpleVolume);
                                volumes.Add(v);
                                if (p <= int.MaxValue) sessionPids[v] = (int)p;
                                if (linked?.ContainsKey((int)p) == true) (raw ??= [])[v] = (int)p;
                            }
                        }
                    });
#if SONICROUTE_PHONE
                    List<AudioAppInfo> systemApps = [];
                    if (flow == Flow.Render && pid == null) ExternalAudio?.AppendSystemApps(systemApps);
#endif
                    bool? target = mute;
                    if (level == null && delta == null && mute == null)
                    {
                        bool allMuted = unknown == 0;
                        foreach (var v in volumes)
                        {
                            token.ThrowIfCancellationRequested();
                            allMuted &= v.UInt32(6) != 0;
                        }
                        if (managed != null)
                            foreach (var (id, instances) in managed)
                            {
                                token.ThrowIfCancellationRequested();
                                allMuted &= Groups.TryVolume(id, flow, null, null, 0, false, out var state, batch: instances)
                                    && state.Count == instances.Count && state.Muted;
                            }
#if SONICROUTE_PHONE
                        foreach (var app in systemApps) allMuted &= Volume(app).Muted;
#endif
                        target = !allMuted;
                    }
                    void Propagate(int process, int before, VolumeState actual)
                    {
                        if (linked == null || !linked.Remove(process, out var entry)) return;
                        try
                        {
                            LinkedApp(entry.App, entry.Ids, null, null, target, 0, false, null,
                                new(before, actual, written ??= []));
                        }
                        catch (Exception error)
                        {
                            ExceptionDiagnostics.Record("Audio.LinkedBatch", error);
                            linkFailures++;
                        }
                    }
                    int succeeded = 0;
                    foreach (var v in volumes)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            int process = raw?.GetValueOrDefault(v) ?? 0;
                            bool drive = process > 0 && linked!.ContainsKey(process);
                            if (level.HasValue || delta.HasValue)
                            {
                                float before = delta.HasValue || drive ? v.Scalar(4) : -1;
                                float request = delta.HasValue
                                    ? Math.Clamp(before + Math.Clamp(delta.Value, -100, 100) / 100f, 0, 1)
                                    : Math.Clamp(level!.Value, 0, 100) / 100f;
                                if (!float.IsFinite(request)) continue;
                                if (before != request) Endpoints.SetVolume(v, false, request, Context);
                                float actual = before == request ? before : v.Scalar(4);
                                if (Math.Abs(actual - request) > .0051f || !float.IsFinite(actual)) continue;
                                succeeded++;
                                int actualPct = (int)Math.Round(actual * 100);
                                bool isMuted = v.UInt32(6) != 0;
                                if (sessionPids.TryGetValue(v, out int sessionPid))
                                    batchUpdates[sessionPid] = VolumeUpdate.App("windows:" + sessionPid, new(actualPct, isMuted, 1), flow);
                                if (drive) Propagate(process, (int)Math.Round(before * 100), new(actualPct, isMuted, 1));
                            }
                            else
                            {
                                bool desired = target!.Value;
                                if (!drive || (v.UInt32(6) != 0) != desired)
                                {
                                    Endpoints.SetMute(v, false, desired, Context);
                                    if (flow != Flow.Capture && (v.UInt32(6) != 0) != desired) continue;
                                }
                                succeeded++;
                                int actualPct = Math.Clamp((int)Math.Round(v.Scalar(4) * 100), 0, 100);
                                if (sessionPids.TryGetValue(v, out int sessionPid))
                                    batchUpdates[sessionPid] = VolumeUpdate.App("windows:" + sessionPid, new(actualPct, desired, 1), flow);
                                if (drive) Propagate(process, actualPct, new(actualPct, desired, 1));
                            }
                        }
                        catch (COMException) { /* A session may have closed during this operation. */ }
                    }
                    int total = volumes.Count + unknown;
#if SONICROUTE_PHONE
                    foreach (var app in systemApps)
                    {
                        token.ThrowIfCancellationRequested();
                        total++;
                        try
                        {
                            var result = Volume(app, level, target, Math.Clamp(delta ?? 0, -100, 100));
                            if (result.Count > 0 && (!target.HasValue || result.Muted == target)) succeeded++;
                        }
                        catch (InvalidOperationException) { /* A stream may have ended during the batch. */ }
                    }
#endif
                    if (managed != null)
                        foreach (var (id, instances) in managed)
                        {
                            token.ThrowIfCancellationRequested();
                            total += instances.Count;
                            try
                            {
                                int before = 0;
                                bool drive = linked?.ContainsKey(id) == true;
                                if (Groups.TryVolume(id, flow, level, target, Math.Clamp(delta ?? 0, -100, 100), false,
                                    out var state, batch: instances, original: drive ? value => before = value : null))
                                {
                                    succeeded += state.Count;
                                    batchUpdates[id] = VolumeUpdate.App("windows:" + id, state, flow);
                                    if (drive) Propagate(id, before, state);
                                }
                            }
                            catch (COMException) { /* A managed session may have closed during this operation. */ }
                        }
                    if (flow == Flow.Capture && pid.HasValue && target.HasValue)
                    {
                        token.ThrowIfCancellationRequested();
                        _volumeGate.Remove(pid.Value, flow);
                        var current = GetGroup(pid.Value, flow).Sources;
                        if (current.Count == 0 || current.Any(v => (v.UInt32(6) != 0) != target.Value))
                        {
                            batchUpdates.Clear();
                            return (0, volumes.Count);
                        }
                    }
                    return (succeeded, total + linkFailures);
                }
                finally { foreach (var v in volumes) v.Dispose(); }
            }
        }
        finally
        {
            if (batchUpdates.Count != 0) PublishVolumeUpdates([.. batchUpdates.Values]);
        }
    }
}
