using SonicRoute.Core;
using SonicRoute.Native.Product;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;

namespace SonicRoute;

internal static partial class AppPlaybackOutputs
{
    internal const int PartialFailure = unchecked((int)0x8007012B); // ERROR_PARTIAL_COPY
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private static readonly Dictionary<int, ProcessGate> Gates = [];
    private sealed class ProcessGate { internal readonly SemaphoreSlim Changes = new(1, 1); internal int Users; }

    private static string Endpoint(string? id) => string.IsNullOrWhiteSpace(id) || PcRoutingApi.IsSystemDefault(id)
        ? PcRoutingApi.SystemDefaultDeviceId : PcRoutingPolicy.UnpackDeviceId(id!);

    internal static HashSet<string> GetSelected(int pid, string? persistedEndpoint)
    {
        var directExtras = LocalAppOutputMirrors.GetExtraOutputs(pid);
        if (directExtras.Length == 0 && LocalAppOutputMirrors.HasActiveRoutes && PlaybackAppIdentity.Read(pid) is { } id)
            directExtras = LocalAppOutputMirrors.GetEffectiveExtraOutputs(pid, id.Key);
        var outputs = directExtras.ToHashSet(Ids);
        if (LocalAppOutputMirrors.PluginOnly(pid)) return outputs;
#if SONICROUTE_PHONE
        if (LocalAppOutputMirrors.GetExclusivePhone(pid, out _) != null) return outputs;
        persistedEndpoint = PcRoutingApi.TryGetPcAppPhoneOutput(pid) ?? persistedEndpoint;
#endif
        outputs.Add(Endpoint(persistedEndpoint));
        return outputs;
    }

    internal static HashSet<string> GetSelected(AudioAppInfo app, string? persistedEndpoint)
    {
        if (!app.IsExternal) return GetSelected((int)app.ProcessId, persistedEndpoint);
        return new HashSet<string>(Ids) { Endpoint(persistedEndpoint) };
    }

    internal static Task<(bool Success, int HResult, string Message)> SetAsync(
        AudioAppInfo app, string[] selected, string? preferredPrimary)
        => SetAsync(app, selected, preferredPrimary, nativeIfUnmanaged: false);

    internal static async Task<(bool Success, int HResult, string Message)> SetAsync(
        AudioAppInfo app, string[] selected, string? preferredPrimary, bool nativeIfUnmanaged, PlaybackAppIdentity? expected = null)
    {
        var outputs = selected.Select(Endpoint).Distinct(Ids).ToArray();
        if (outputs.Length == 0) outputs = [PcRoutingApi.SystemDefaultDeviceId];
        if (app.IsExternal)
        {
            return outputs.Length == 1 ? await PcRoutingApi.ApplyEndpointAsync(app, EDataFlow.eRender, outputs[0])
                : (false, -1, L10n.T("Phone.StatusOperationFailed"));
        }
        if (app.ProcessId == 0 || app.ProcessId > int.MaxValue)
            return (false, -1, L10n.T("Phone.Err.InvalidProcessId"));
        int pid = (int)app.ProcessId;
        PlaybackAppIdentity? resolvedIdentity = null;
        string preferredFinal = Endpoint(preferredPrimary);
        var outcome = await SerializeAsync(pid, async () =>
        {
            var identity = resolvedIdentity = PlaybackAppIdentity.Read(pid);
            if (expected != null && identity != expected) return (Success: false, HResult: -1, Message: "stale_process");
            string preferred = preferredFinal;
            // A simple app switch stays on the native OS path. Test saved/mirrored
            // ownership inside the same per-process gate used for explicit selections.
            if (nativeIfUnmanaged && outputs.Length == 1 && !PcRoutingApi.IsPhoneOutputDevice(outputs[0]) && !PluginHost.IsSink(outputs[0])
                && LocalAppOutputMirrors.GetExtraOutputs(pid).Length == 0 && !AppPlaybackRestore.HasSavedChoice(pid)
#if SONICROUTE_PHONE
                && !IsManaged(pid) && PcRoutingApi.TryGetPcAppPhoneOutput(pid) == null
#endif
                )
            {
                var single = PcRoutingApi.ApplyEndpoint(pid, EDataFlow.eRender, outputs[0]);
                if (single.Success && identity != null)
                {
                    if (selected.Length == 0) AppIdentityRouteRegistry.ForgetApp(identity.Value.Key);
                    else AppIdentityRouteRegistry.RecordRoute(identity.Value.Key, outputs, preferred);
                }
                PcRoutingApi.NotifyRouteChanged(pid);
                return SaveSelection(single);
            }
#if SONICROUTE_PHONE
            bool reset = selected.Length == 0;
            if (reset) Forget(pid, HistoryFor(pid));
            long epoch = Volatile.Read(ref _historyEpoch);
            string? saved = PcRoutingApi.GetPersistedEndpoint(pid, EDataFlow.eRender);
            var before = GetSelected(pid, saved);
#endif
            var result = await ApplyAsync(pid, outputs, preferred, allowSpeakerMute: true,
                authorized: nativeIfUnmanaged ? null : identity).ConfigureAwait(false);
            if (result.Success && identity != null)
            {
                if (selected.Length == 0) AppIdentityRouteRegistry.ForgetApp(identity.Value.Key);
                else AppIdentityRouteRegistry.RecordRoute(identity.Value.Key, outputs, preferred);
            }
#if SONICROUTE_PHONE
            if (result.Success && !reset && Volatile.Read(ref _historyEpoch) == epoch)
                Remember(pid, before.ToArray(), outputs, preferred);
#endif
            return SaveSelection(result);

            (bool Success, int HResult, string Message) SaveSelection((bool Success, int HResult, string Message) applied)
            {
                if (!applied.Success || AppPlaybackRestore.Save(pid, identity, outputs, preferred)) return applied;
                // S_FALSE: the endpoint change succeeded; persistence did not. The caller still
                // verifies the selected endpoint(s) and must surface this as a separate warning.
                return (true, 1, L10n.T("St.SaveFailed"));
            }
        }).ConfigureAwait(false);

        if (outcome.Success && resolvedIdentity is { } appId)
        {
            var peers = await PropagateToSiblingPidsAsync(appId.Key, pid, outputs, preferredFinal).ConfigureAwait(false);
            if (selected.Length > 0) AppPlaybackRestore.EnsureWatchingActiveIdentities();
            if (peers.Failed != 0)
                return (false, PartialFailure, peers.Text + (outcome.Item2 == 1 ? " " + outcome.Item3 : ""));
        }
        return outcome;
    }

    private static async Task<GroupResult> PropagateToSiblingPidsAsync(string appKey, int sourcePid, string[] outputs, string preferred)
    {
        int live = 1, failed = 0;
        try
        {
            var liveApps = await PcRoutingApi.GetAppsAsync(refresh: true).ConfigureAwait(false);
            var candidatePids = liveApps
                .Where(a => !a.IsExternal && a.ProcessId > 0 && a.ProcessId <= int.MaxValue)
                .Select(a => (int)a.ProcessId)
                .ToArray();
            var siblings = AppIdentityRouteRegistry.FindSiblingPids(
                appKey, sourcePid, candidatePids, static p => PlaybackAppIdentity.Read(p)?.Key);
            if (siblings.Length == 0) return new(live, 0, 0, 0);

            var allGroupPids = new List<int>(siblings.Length + 1) { sourcePid };
            allGroupPids.AddRange(siblings);
            var captureRoots = ProcessTreeDeduplicator.SelectCaptureRoots(allGroupPids).ToHashSet();

            var physical = outputs.Where(id => !PcRoutingApi.IsPhoneOutputDevice(id) && !PluginHost.IsSink(id)).ToArray();
            string? primary = PreferredPrimary(physical, preferred);
            var extras = outputs.Where(id => !Ids.Equals(id, primary)).ToArray();

            foreach (int siblingPid in siblings)
            {
                bool? success = await SerializeAsync<bool?>(siblingPid, async () =>
                {
                    if (PlaybackAppIdentity.Read(siblingPid) is not { } siblingId || !Ids.Equals(siblingId.Key, appKey))
                        return null;
                    // All sibling/child PIDs receive the primary endpoint; only deduplicated process-tree
                    // roots open Process Loopback forwarding captures (zero double capture!).
                    if (extras.Length == 0 || !captureRoots.Contains(siblingPid))
                    {
                        if (LocalAppOutputMirrors.GetExtraOutputs(siblingPid).Length > 0)
                            await LocalAppOutputMirrors.ClearAsync(siblingPid).ConfigureAwait(false);
                        if (primary != null && !PcRoutingApi.ApplyEndpoint(siblingPid, EDataFlow.eRender, primary).Success)
                            return false;
                        PcRoutingApi.NotifyRouteChanged(siblingPid);
                        return true;
                    }
                    var applied = await ApplyAsync(siblingPid, outputs, preferred, allowSpeakerMute: true).ConfigureAwait(false);
                    return applied.Success;
                }).ConfigureAwait(false);
                if (success == true) ++live;
                else if (success == false) ++failed;
            }
        }
        catch (Exception ex)
        {
            ++failed;
            ExceptionDiagnostics.RecordRateLimited("AppPlaybackOutputs.SiblingPropagate", ex);
        }
        return new(live, failed, 0, 0);
    }

    internal static Task<bool> RestoreAsync(int pid, PlaybackAppIdentity app, string[] outputs, string preferred, Func<bool> stillWanted, bool remember = true) =>
        SerializeAsync(pid, async () =>
        {
            if (!stillWanted() || PlaybackAppIdentity.Read(pid) != app) return false;
            string? saved = PcRoutingApi.GetPersistedEndpoint(pid, EDataFlow.eRender);
            var before = GetSelected(pid, saved);
            if (before.SetEquals(outputs) && (outputs.All(PcRoutingApi.IsPhoneOutputDevice) || Ids.Equals(LocalAppOutputMirrors.LogicalPrimary(pid) ?? Endpoint(saved), preferred)))
                return true;
            var result = await ApplyAsync(pid, outputs, preferred, allowSpeakerMute: true).ConfigureAwait(false);
#if SONICROUTE_PHONE
            if (result.Success && remember) Remember(pid, before.ToArray(), outputs, preferred);
#endif
            if (!result.Success) System.Diagnostics.Trace.WriteLine("Playback restore: " + result.Message);
            return result.Success;
        });

    private static async Task<T> SerializeAsync<T>(int pid, Func<Task<T>> action)
    {
        ProcessGate gate;
        lock (Gates)
        {
            if (!Gates.TryGetValue(pid, out gate!)) Gates.Add(pid, gate = new ProcessGate());
            gate.Users++;
        }
        await gate.Changes.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(action).ConfigureAwait(false);
        }
        finally
        {
            gate.Changes.Release();
            lock (Gates)
                if (--gate.Users == 0) { Gates.Remove(pid); gate.Changes.Dispose(); }
        }
    }

    internal static string? PreferredPrimary(string[] physical, string preferred) =>
        physical.FirstOrDefault(id => Ids.Equals(id, preferred)) ?? physical.FirstOrDefault(PcRoutingApi.IsSystemDefault) ?? physical.FirstOrDefault();

    private static async Task<(bool Success, int HResult, string Message)> ApplyAsync(
        int pid, string[] outputs, string preferred, bool allowSpeakerMute, PlaybackAppIdentity? authorized = null)
    {
        var undo = new Stack<Func<Task>>();
        var physical = outputs.Where(id => !PcRoutingApi.IsPhoneOutputDevice(id) && !PluginHost.IsSink(id)).ToArray();
        string? primary = PreferredPrimary(physical, preferred);
        var extras = outputs.Where(id => !Ids.Equals(id, primary)).ToArray();
        string[] oldExtras = LocalAppOutputMirrors.GetExtraOutputs(pid);
        if (oldExtras.Length != 0 || extras.Length != 2) authorized = null;
        bool previousPluginOnly = LocalAppOutputMirrors.PluginOnly(pid);
        string? previousLogical = LocalAppOutputMirrors.LogicalPrimary(pid);
#if SONICROUTE_PHONE
        string? previousPhone = PcRoutingApi.TryGetPcAppPhoneOutput(pid);
        bool previousPhoneOnly = LocalAppOutputMirrors.GetExclusivePhone(pid, out bool previousSpeakerMute) != null;
#endif
        try
        {
            using var reservation = outputs.Length > 1 || extras.Any(PluginHost.IsSink) ? LocalAppOutputMirrors.Reserve(pid) : null;
            if (previousPluginOnly && primary != null)
            {
                // Restore the original Windows policy before applying a new primary.
                await LocalAppOutputMirrors.SetExtraOutputsAsync(pid, oldExtras).ConfigureAwait(false);
                undo.Push(async () =>
                {
                    await LocalAppOutputMirrors.SetPluginOnlyAsync(pid, oldExtras).ConfigureAwait(false);
                    LocalAppOutputMirrors.SetLogicalPrimary(pid, previousLogical ?? oldExtras[0]);
                });
            }
#if SONICROUTE_PHONE
            if (previousPhone != null || previousPhoneOnly) authorized = null;
            if (previousPhone != null) StopPhone();
            if (previousPhoneOnly && !previousPluginOnly && primary != null)
            {
                await LocalAppOutputMirrors.SetExtraOutputsAsync(pid, oldExtras).ConfigureAwait(false);
                undo.Push(RestoreMirrors);
            }
#endif
            if (primary != null)
            {
                using var policy = new PcRoutingPolicy(EDataFlow.eRender);
                var baseline = (Media: policy.GetDefaultEndPoint(pid, ERole.eMultimedia),
                    Console: policy.GetDefaultEndPoint(pid, ERole.eConsole));
                if (!Ids.Equals(primary, Endpoint(baseline.Media)) || !Ids.Equals(primary, Endpoint(baseline.Console)))
                {
                    authorized = null;
                    // The OS may change one render role before returning a failure for the other.
                    undo.Push(() =>
                    {
                        using var restore = new PcRoutingPolicy(EDataFlow.eRender);
                        int media = restore.SetDefaultEndPoint(baseline.Media, pid, ERole.eMultimedia);
                        int console = restore.SetDefaultEndPoint(baseline.Console, pid, ERole.eConsole);
                        System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(media < 0 ? media : console);
                        return Task.CompletedTask;
                    });
                    Require(PcRoutingApi.ApplyEndpoint(pid, EDataFlow.eRender, primary));
                }
            }

            if (extras.Length != 0 || oldExtras.Length != 0)
            {
#if SONICROUTE_PHONE
                if (primary == null && !extras.Any(PluginHost.IsSink)) await LocalAppOutputMirrors.SetExclusivePhoneOutputsAsync(pid, extras, allowSpeakerMute).ConfigureAwait(false);
                else
#endif
                if (primary == null && extras.Any(PluginHost.IsSink))
                    await LocalAppOutputMirrors.SetPluginOnlyAsync(pid, extras).ConfigureAwait(false);
                else await LocalAppOutputMirrors.SetExtraOutputsAsync(pid, extras, authorized: authorized).ConfigureAwait(false);
                LocalAppOutputMirrors.SetLogicalPrimary(pid, preferred);
            }
            return (true, 0, L10n.T("History.Status.success"));
        }
        catch (Exception ex)
        {
            while (undo.Count > 0)
            {
                var restore = undo.Pop();
                try { await restore().ConfigureAwait(false); }
                catch (Exception rollback) { ExceptionDiagnostics.Record("AppPlaybackOutputs.Restore", rollback); }
            }
            return RouteError(ex);
        }
        finally { PcRoutingApi.NotifyRouteChanged(pid); }

#if SONICROUTE_PHONE
        Task RestoreMirrors() => previousPhoneOnly
            ? LocalAppOutputMirrors.SetExclusivePhoneOutputsAsync(pid, oldExtras, previousSpeakerMute)
            : LocalAppOutputMirrors.SetExtraOutputsAsync(pid, oldExtras);

        void StopPhone()
        {
            if (PcRoutingApi.StopPcAppToPhone(pid, restorePreviousEndpoint: true))
                undo.Push(() => { Require(PcRoutingApi.RoutePcAppToPhone(pid, previousPhone!)); return Task.CompletedTask; });
        }
#endif
    }

    private static (bool Success, int HResult, string Message) RouteError(Exception error)
    {
#if SONICROUTE_PHONE
        string detail = SonicRoute.Native.Product.PhonePreview.TranslateError(error);
#else
        string detail = error.Message;
#endif
        return (false, error.HResult, string.Format(L10n.T("Dev.RouteFailed"), detail));
    }

    private sealed class RouteFailure : Exception
    {
        internal RouteFailure(string message, int result) : base(message) { HResult = result; }
    }

    private static void Require((bool Success, int HResult, string Message) result)
    {
        if (!result.Success) throw new RouteFailure(result.Message, result.HResult);
    }
}
