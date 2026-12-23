using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using SonicRoute.Native.Product;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Core.Compat;
#if SONICROUTE_PHONE
using System.Buffers;
#endif

namespace SonicRoute;

// The app's original output belongs to Windows. One process loopback capture feeds all additional outputs.
internal static partial class LocalAppOutputMirrors
{
    private static readonly SemaphoreSlim Changes = new(1, 1);
    private static readonly ConcurrentDictionary<int, Route> Routes = new();
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private static IDisposable? _deviceWatch;
    private static int _refreshQueued;
    private static readonly CancellationTokenSource Shutdown = new();

    internal static bool HasActiveRoutes => !Routes.IsEmpty;

    internal static bool HasAncestorRoute(int childPid)
    {
        if (childPid <= 0 || Routes.IsEmpty) return false;
        return ProcessTreeDeduplicator.IsCoveredByAny(childPid, Routes.Keys);
    }

    internal static string[] GetEffectiveExtraOutputs(int pid, string? appKey)
    {
        if (Routes.TryGetValue(pid, out var direct))
            return direct.Sinks.Select(s => s.Id).ToArray();
        if (!string.IsNullOrWhiteSpace(appKey))
        {
            foreach (var pair in Routes)
            {
                if (Ids.Equals(pair.Value.GainAppKey, appKey) && AudioProcessTree.DescendsFrom(pid, pair.Key))
                    return pair.Value.Sinks.Select(s => s.Id).ToArray();
            }
        }
        return [];
    }

    private static string OwnerName(int pid) =>
        PcRoutingApi.MirrorOwnerName(pid);

    // Full and Lite can share settings and run side by side. Only one may replay the same process.
    internal static IDisposable Reserve(int pid)
    {
        var owner = new EventWaitHandle(false, EventResetMode.ManualReset, OwnerName(pid), out bool created);
        if (created || Routes.ContainsKey(pid)) return owner;
        owner.Dispose();
        throw new System.ComponentModel.Win32Exception(170); // ERROR_BUSY
    }

    internal static string[] GetExtraOutputs(int processId) =>
        Routes.TryGetValue(processId, out var route) ? route.Sinks.Select(s => s.Id).ToArray() : [];

    internal static Task SetExtraOutputsAsync(int processId, IReadOnlyCollection<string> extraOutputIds,
        CancellationToken token = default, PlaybackAppIdentity? authorized = null) =>
        SetOutputsAsync(processId, extraOutputIds, false, false, token, authorized);

    private static Task SetOutputsAsync(int processId, IReadOnlyCollection<string> extraOutputIds,
        bool phoneOnly, bool allowSpeakerMute, CancellationToken token, PlaybackAppIdentity? authorized = null)
    {
        token.ThrowIfCancellationRequested();
        var requested = extraOutputIds.Distinct(Ids).ToArray();
        if (requested.Length == 0) return ClearAsync(processId);
        return Task.Run(async () =>
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, Shutdown.Token);
            await Changes.WaitAsync(lifetime.Token).ConfigureAwait(false);
            try
            {
                if (processId <= 0 || AudioProcessTree.ContainsProcess(processId, AppInfo.CurrentProcessId))
                    throw new InvalidOperationException(L10n.T("Tray.AppUnavailable"));
                // Prevent duplicate capture when an ancestor process already mirrors this process tree.
                if (HasAncestorRoute(processId))
                {
                    if (Routes.TryGetValue(processId, out var redundant)) await ReplaceLocalAsync(redundant, []).ConfigureAwait(false);
                    return;
                }
                // If this process is an ancestor of existing child routes, retire redundant child captures.
                foreach (var childRoute in Routes.Values.ToArray())
                {
                    if (childRoute.ProcessId != processId && AudioProcessTree.DescendsFrom(childRoute.ProcessId, processId))
                        await ReplaceLocalAsync(childRoute, []).ConfigureAwait(false);
                }
                _deviceWatch ??= ProductAudio.WatchDevices(QueueRefresh);
                var endpoints = ResolveOutputs(requested, strict: true);
                Routes.TryGetValue(processId, out var route);
                if (endpoints.Length == 0) { if (route != null) await ReplaceLocalAsync(route, []); return; }
                if (route != null && route.HasExited) { await RemoveAsync(route); route = null; }
                bool starting = route == null;
                route ??= new Route(processId);
                try
                {
                    if (starting) await route.StartAsync(lifetime.Token).ConfigureAwait(false);
                    await route.UpdateAsync(endpoints, phoneOnly, allowSpeakerMute, starting, lifetime.Token, authorized).ConfigureAwait(false);
                    if (starting) _ = RetireAfterCaptureAsync(route);
                    PcRoutingApi.NotifyRouteChanged(route.ProcessId);
                }
                catch
                {
                    if (starting) await route.StopAsync().ConfigureAwait(false);
                    throw;
                }
            }
            finally { ReleaseChanges(); }
        }, token);
    }

    internal static Task ClearAsync(int processId) => Task.Run(async () =>
    {
        await Changes.WaitAsync().ConfigureAwait(false);
        try { if (Routes.TryGetValue(processId, out var route)) await ReplaceLocalAsync(route, []); }
        finally { ReleaseChanges(); }
    });

    internal static async Task ShutdownAsync()
    {
#if SONICROUTE_PHONE
        AppPlaybackOutputs.ForgetAll();
#endif
        Shutdown.Cancel();
        await ClearAllAsync().ConfigureAwait(false);
    }

    internal static async Task ClearAllAsync()
    {
        await Changes.WaitAsync().ConfigureAwait(false);
        try { foreach (var route in Routes.Values) await RemoveAsync(route).ConfigureAwait(false); }
        finally { ReleaseChanges(); }
    }

    private static void ReleaseChanges()
    {
        try
        {
            ReleaseUnusedPhoneWatch();
            if (_deviceWatch != null && (Routes.IsEmpty
#if SONICROUTE_PHONE
                || !Routes.Values.Any(route => route.Sinks.Length != 0)
#endif
                )) DisposeWatch(ref _deviceWatch);
        }
        catch (COMException ex) { ExceptionDiagnostics.Record("LocalAppOutputMirrors.DisposeDeviceWatch", ex); }
        finally { Changes.Release(); }
    }

    private static void DisposeWatch(ref IDisposable? watch)
    {
        try { Interlocked.Exchange(ref watch, null)?.Dispose(); }
        catch (COMException ex) { ExceptionDiagnostics.Record("LocalAppOutputMirrors.DisposeDeviceWatch", ex); }
    }

    static partial void ReleaseUnusedPhoneWatch();

    private static async Task ReplaceLocalAsync(Route route, Sink[] retained)
    {
        if (retained.Length == 0)
        {
#if SONICROUTE_PHONE
            if (route.HasWindowsSinks) route.ClearLocalIsolation();
            else
#endif
            {
                await RemoveAsync(route).ConfigureAwait(false);
                return;
            }
        }
        route.Replace(retained);
        PcRoutingApi.NotifyRouteChanged(route.ProcessId);
    }

    private static async Task RemoveAsync(Route route)
    {
        Routes.TryRemove(route.ProcessId, out _);
        await route.StopAsync().ConfigureAwait(false);
        PcRoutingApi.NotifyRouteChanged(route.ProcessId);
    }

    private static async Task RetireAfterCaptureAsync(Route route)
    {
        try { await route.Capture.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (AudioDiagnostics.IsExclusiveUseError(ex))
                AudioDiagnostics.ReportProcessFlag(route.ProcessId, AudioDiagnosticFlags.DeviceInExclusiveUse, ex.HResult);
            ExceptionDiagnostics.Record("LocalAppOutputMirrors.Capture", ex);
        }
        await Changes.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Routes.TryGetValue(route.ProcessId, out var active) && active == route) await RemoveAsync(route);
        }
        finally { ReleaseChanges(); }
    }

    private static Task PruneAsync(Func<Route, Sink, bool> remove, bool recover = false) => Task.Run(async () =>
    {
        await Changes.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var route in Routes.Values)
            {
                var previous = route.Sinks;
                var retained = previous.Where(sink => !remove(route, sink)).ToArray();
                if (retained.Length == previous.Length) continue;
                await ReplaceLocalAsync(route, retained).ConfigureAwait(false);
                NotifyPrunedPhoneOutputs(route, previous, retained, recover);
            }
        }
        finally { ReleaseChanges(); }
    });

    static partial void NotifyPrunedPhoneOutputs(Route route, Sink[] previous, Sink[] retained, bool recover);

    private static void QueueRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            await Changes.WaitAsync().ConfigureAwait(false);
            try
            {
                Interlocked.Exchange(ref _refreshQueued, 0);
                bool defaultLookedUp = false;
                string? currentDefaultId = null;
                string? CurrentDefaultId()
                {
                    if (!defaultLookedUp)
                    {
                        defaultLookedUp = true;
                        try
                        {
                            currentDefaultId = ProductAudio.DefaultId(SonicRoute.Native.Audio.Flow.Render, SonicRoute.Native.Audio.Role.Multimedia);
                        }
                        catch (COMException ex)
                        {
                            ExceptionDiagnostics.Record("LocalAppOutputMirrors.OutputChange", ex);
                            currentDefaultId = null;
                        }
                    }
                    return currentDefaultId;
                }

                foreach (var route in Routes.Values)
                {
                    var current = route.Sinks;
                    var allowed = ResolveOutputs(current.Select(s => s.Id).ToArray(), strict: false).ToHashSet(Ids);
                    bool changed = false;
                    var next = new List<Sink>(current.Length);
                    foreach (var sink in current)
                    {
                        if (!allowed.Contains(sink.Id)) { changed = true; continue; }
                        if (!PcRoutingApi.IsSystemDefault(sink.Id)) { next.Add(sink); continue; }
                        string? defaultId = CurrentDefaultId();
                        if (defaultId == null) { changed = true; continue; }
                        if (Ids.Equals(sink.DesktopPlayer?.EndpointId, defaultId)) { next.Add(sink); continue; }
                        try
                        {
                            next.Add(route.CreateDesktopSink(PcRoutingApi.SystemDefaultDeviceId));
                            changed = true;
                        }
                        catch (Exception ex)
                        {
                            ExceptionDiagnostics.Record("LocalAppOutputMirrors.OutputChange", ex);
                            changed = true;
                        }
                    }
                    if (!changed) continue;
                    await ReplaceLocalAsync(route, next.ToArray()).ConfigureAwait(false);
                }
            }
            catch (Exception ex) { ExceptionDiagnostics.Record("LocalAppOutputMirrors.OutputChange", ex); }
            finally { ReleaseChanges(); }
        });
    }


    private static string[] ResolveOutputs(string[] requested, bool strict)
    {
        return PcRoutingApi.ResolveOutputs(requested, strict);
    }

    private sealed class Sink(string id, IDisposable player)
    {
        internal readonly string Id = id;
        internal long DesktopReopenedAt { get; init; }
        internal int FailureReported, RecoveryStarted;
        internal readonly string? GainOutputId = CaptureForwardGainPreferences.PersistentOutputId(id);
#if SONICROUTE_PHONE
        internal AndroidPcmSource? Pcm { get; init; }
#endif
        internal DesktopMirrorPlayer? DesktopPlayer => Player as DesktopMirrorPlayer;
        internal readonly IDisposable Player = player;

        internal void Dispose()
        {
            try { Player.Dispose(); }
            catch (Exception ex) { ExceptionDiagnostics.Record("LocalAppOutputMirrors.DisposeOutput", ex); }
        }
    }

    private sealed partial class Route(int processId)
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Process _process = Process.GetProcessById(processId);
        private EventWaitHandle? _owner;
        private Sink[] _sinks = [];
        internal Sink[] Sinks => Volatile.Read(ref _sinks);
        internal bool HasExited => _process.HasExited;
        internal int ProcessId => processId;
        internal Task Capture { get; private set; } = Task.CompletedTask;

        internal async Task StartAsync(CancellationToken token)
        {
            // Keep the transaction's reservation alive until the capture and its renderers are stopped.
            _owner = new EventWaitHandle(false, EventResetMode.ManualReset, OwnerName(processId));
            _process.Exited += Exited;
            _process.EnableRaisingEvents = true;
            if (HasExited) throw new InvalidOperationException(L10n.T("Tray.AppUnavailable"));
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancelWait = token.Register(() => ready.TrySetCanceled());
            Capture = CaptureNativeAsync(() => ready.TrySetResult(true));
            var first = await Task.WhenAny(ready.Task, Capture).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            if (Capture.IsCompleted) throw new IOException(L10n.T("Tray.AppUnavailable"));
        }

        private void Exited(object? sender, EventArgs args)
        {
            try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        }

        internal async Task UpdateAsync(string[] desired, bool phoneOnly, bool allowSpeakerMute, bool register, CancellationToken token, PlaybackAppIdentity? authorized = null)
        {
            using var change = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
            var previous = Sinks;
            var staged = new List<Sink>();
            var next = new List<Sink>();
            bool concurrent = CanOpenTogether(desired, previous, phoneOnly);
            if (!concurrent || !register || previous.Length != 0 || desired.Length != 2 ||
                Ids.Equals(desired[0], desired[1])) authorized = null;
            using var revoke = authorized != null ? change.Token.Register(RevokeFirst) : default;
            try
            {
                if (concurrent)
                    await OpenTogetherAsync(desired, previous, staged, next, change, authorized).ConfigureAwait(false);
                else
                foreach (string id in desired)
                {
                    var existing = previous.FirstOrDefault(s => Ids.Equals(s.Id, id));
                    if (existing != null) { next.Add(existing); continue; }
#if SONICROUTE_PLUGINS
                    if (PluginHost.IsSink(id))
                    {
                        string? label = null;
                        try { label = _process.ProcessName; } catch { }
                        var key = GainAppKey ?? PlaybackAppIdentity.Read(ProcessId)?.Key;
                        var group = PcRoutingApi.Groups?.EffectGroup(SonicRoute.Core.Models.AudioGroup.StableKey(key));
                        var plugin = new Sink(id, new PluginSink(id, new("app:" + ProcessId, "app", label, group)));
                        staged.Add(plugin);
                        next.Add(plugin);
                        continue;
                    }
#endif
#if SONICROUTE_PHONE
                    if (AndroidOutputIdentity.IsPhoneOutput(id))
                    {
                        var pcm = new AndroidPcmSource();
                        var phone = PcRoutingApi.CreatePhonePcmPlayer(pcm, id, change.Token);
                        var sink = new Sink(id, phone) { Pcm = pcm };
                        staged.Add(sink);
                        phone.Failed += error =>
                        {
                            RecordAndPruneFailed(sink, error);
                            PcRoutingApi.PhonePlaybackFailed(phone.Device);
                        };
                        await phone.VerifyBeforePlaybackAsync(change.Token).ConfigureAwait(false);
                        phone.Play();
                        if (phone.Failure is { } error) throw error;
                        next.Add(sink);
                    }
                    else
                    {
                        var sink = CreateDesktopSink(id);
                        staged.Add(sink);
                        next.Add(sink);
                    }
#else
                    var sink = CreateDesktopSink(id);
                    staged.Add(sink);
                    next.Add(sink);
#endif
                }
                change.Token.ThrowIfCancellationRequested();
                if (Capture.IsCompleted) { await Capture.ConfigureAwait(false); throw new IOException(L10n.T("Tray.AppUnavailable")); }
                UpdateIsolation(phoneOnly, allowSpeakerMute);
                Replace(next.ToArray(), register, authorized, change.Token);
            }
            catch
            {
                if (authorized != null) RevokeFirst();
                foreach (var sink in staged) sink.Dispose();
                throw;
            }
        }

        // Only overlap explicit desktop additions. Aliases of a moving default,
        // replacement/removal, forwarding and isolation transitions use the existing path.
        private bool CanOpenTogether(string[] desired, Sink[] previous, bool phoneOnly)
        {
#if SONICROUTE_PLUGINS
            if (phoneOnly || PhoneOnly || desired.Any(PluginHost.IsSink) || desired.Length < previous.Length + 2 || desired.Any(PcRoutingApi.IsSystemDefault))
#else
            if (phoneOnly || PhoneOnly || desired.Length < previous.Length + 2 || desired.Any(PcRoutingApi.IsSystemDefault))
#endif
                return false;
#if SONICROUTE_PHONE
            if (HasWindowsSinks || desired.Any(AndroidOutputIdentity.IsPhoneOutput)) return false;
#endif
            return previous.All(s => s.DesktopPlayer is { Failure: null } player &&
                Ids.Equals(player.EndpointId, s.Id) && desired.Contains(s.Id, Ids));
        }

        private async Task OpenTogetherAsync(string[] desired, Sink[] previous, List<Sink> staged,
            List<Sink> next, CancellationTokenSource change, PlaybackAppIdentity? authorized)
        {
            // New workers open concurrently. Only a verified, explicitly requested
            // pair on a new route can receive private delivery before final commit.
            var lost = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnFailure(Exception error) => lost.TrySetResult(error);
            var pending = new List<Task>(desired.Length + 2) { Capture, lost.Task };
            try
            {
                foreach (string id in desired)
                {
                    change.Token.ThrowIfCancellationRequested();
                    var existing = previous.FirstOrDefault(s => Ids.Equals(s.Id, id));
                    if (existing != null) { next.Add(existing); continue; }
                    var (player, ready) = DesktopMirrorPlayer.BeginOpen(id, _measurement, change.Token, ownerPid: ProcessId);
                    pending.Add(ready);
                    Sink sink;
                    try { sink = BindDesktopSink(id, player, false); }
                    catch { player.Dispose(); throw; }
                    staged.Add(sink);
                    player.Failed += OnFailure;
                    if (player.Failure is { } failure) throw failure;
                    next.Add(sink);
                }
                while (pending.Count > 2)
                {
                    var done = await Task.WhenAny(pending).ConfigureAwait(false);
                    if (done == lost.Task) throw await lost.Task.ConfigureAwait(false);
                    await done.ConfigureAwait(false);
                    if (done == Capture) throw new IOException(L10n.T("Tray.AppUnavailable"));
                    if (authorized is { } grant && pending.Count == 4)
                    {
                        int index = pending.IndexOf(done) - 2;
                        var other = pending[3 - index];
                        if (!other.IsCompleted) OfferFirst(staged[index], grant, change.Token, other);
                    }
                    pending.Remove(done);
                }
                if (HasExited) throw new IOException(L10n.T("Tray.AppUnavailable"));
                foreach (var sink in next)
                    if (sink.DesktopPlayer!.Failure is { } error) throw error;
            }
            catch
            {
                change.Cancel();
                // Observe every outstanding ready task, never await a live capture here.
                pending.RemoveRange(0, 2);
                try { await Task.WhenAll(pending).ConfigureAwait(false); } catch { }
                throw;
            }
            finally
            {
                foreach (var sink in staged) sink.DesktopPlayer!.Failed -= OnFailure;
            }
        }

        internal Sink CreateDesktopSink(string id, bool reopening = false)
        {
            var player = new DesktopMirrorPlayer(PcRoutingApi.IsSystemDefault(id) ? null : id
                , _measurement, ownerPid: ProcessId
            );
            return BindDesktopSink(id, player, reopening);
        }

        private Sink BindDesktopSink(string id, DesktopMirrorPlayer player, bool reopening)
        {
            var sink = new Sink(id, player) { DesktopReopenedAt = reopening ? Stopwatch.GetTimestamp() : 0 };
            void Failed(Exception error)
            {
                if (Interlocked.Exchange(ref sink.FailureReported, 1) == 0) RecordAndPruneFailed(sink, error);
            }
            player.Failed += Failed;
            if (player.Failure is { } error) Failed(error);
            return sink;
        }

        partial void OnRouteStopped();

        private void RecordAndPruneFailed(Sink sink, Exception error)
        {
            if (AudioDiagnostics.IsExclusiveUseError(error))
                AudioDiagnostics.ReportSinkFlag(ProcessId, sink.Id, AudioDiagnosticFlags.DeviceInExclusiveUse, error.HResult);
            long failedAt = Stopwatch.GetTimestamp();
            _ = Task.Run(async () =>
            {
                ExceptionDiagnostics.Record("LocalAppOutputMirrors.Playback", error);
                if (sink.DesktopPlayer != null) await RecoverDesktopSinkAsync(sink, failedAt).ConfigureAwait(false);
                else await PruneFailed(sink).ConfigureAwait(false);
            });
        }

        private async Task RecoverDesktopSinkAsync(Sink failed, long failedAt)
        {
            if (Interlocked.Exchange(ref failed.RecoveryStarted, 1) != 0) return;

            bool Active() => Routes.TryGetValue(ProcessId, out var active) && ReferenceEquals(active, this)
                && !_stop.IsCancellationRequested && !Capture.IsCompleted;

            await Changes.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!Active() || !Sinks.Contains(failed)) return;
            }
            finally { Changes.Release(); }

            // Endpoint discovery and initialization can take hundreds of ms.
            // While staging, no packets can reach the replacement and other
            // processes can still change routes, retire or stop this capture.
            Sink? replacement = null;
            if (failed.DesktopReopenedAt == 0 || failedAt - failed.DesktopReopenedAt >= 5 * Stopwatch.Frequency)
            {
                try
                {
                    if (ResolveOutputs([failed.Id], strict: false).Length != 0)
                        replacement = CreateDesktopSink(failed.Id, reopening: true);
                }
                catch (Exception error) { ExceptionDiagnostics.Record("LocalAppOutputMirrors.ReopenDesktop", error); }
            }

            await Changes.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!Active()) return;
                var current = Sinks;
                int index = Array.IndexOf(current, failed);
                if (index < 0) return;
                if (replacement != null && Volatile.Read(ref replacement.FailureReported) == 0)
                {
                    var next = current.ToArray();
                    next[index] = replacement;
                    Replace(next);
                    replacement = null;
                }
                else
                    await ReplaceLocalAsync(this, current.Where(sink => !ReferenceEquals(sink, failed)).ToArray()).ConfigureAwait(false);
            }
            finally
            {
                ReleaseChanges();
                replacement?.Dispose();
            }
        }

        partial void UpdateIsolation(bool phoneOnly, bool allowSpeakerMute);
        partial void ReleaseIsolation();
        private IPcProcessSilenceLease? _silence;
        private CancellationTokenRegistration _invalidated;
        internal bool PhoneOnly => Volatile.Read(ref _silence) != null;
        internal bool MutedSpeaker { get; private set; }

        partial void UpdateIsolation(bool phoneOnly, bool allowSpeakerMute)
        {
            if (!phoneOnly) { ReleaseIsolation(); return; }
            if (PhoneOnly) return;
            var lease = PhoneMirrorIsolation.Acquire(ProcessId, allowSpeakerMute, out bool muteSpeaker);
            if (lease == null) throw new IOException(L10n.T(allowSpeakerMute ? "Phone.AppKeptOutput" : "Plugin.Isolation"));
            try
            {
                _invalidated = lease.Invalidated.Register(() => _ = PruneAsync((route, _) => route == this && _silence == lease));
                lease.Invalidated.ThrowIfCancellationRequested();
                MutedSpeaker = muteSpeaker;
                Volatile.Write(ref _silence, lease);
            }
            catch { _invalidated.Dispose(); lease.Dispose(); throw; }
        }

        partial void ReleaseIsolation()
        {
            if (!PhoneOnly) return;
            _invalidated.Dispose();
            Interlocked.Exchange(ref _silence, null)?.Dispose();
            MutedSpeaker = false;
        }
#if SONICROUTE_PHONE
        internal void ClearLocalIsolation() => ReleaseIsolation();
#endif

        internal Task PruneFailed(Sink sink) => PruneAsync((route, value) => route == this && ReferenceEquals(value, sink), recover: true);

        internal void Replace(Sink[] next, bool register = false, PlaybackAppIdentity? authorized = null,
            CancellationToken token = default)
        {
            var previous = PublishSinks(next, register, authorized, token);
            foreach (var sink in previous)
                if (!next.Contains(sink))
                {
#if SONICROUTE_PLUGINS
                    PluginHost.ReleaseDspStream((uint)HashCode.Combine(ProcessId, sink.Id));
#endif
                    sink.Dispose();
                }
        }


        internal async Task StopAsync()
        {
            ReleaseIsolation();
#if SONICROUTE_PHONE
            StopWindows();
#endif
            OnRouteStopped();
            _process.Exited -= Exited;
            _stop.Cancel();
            try { await Capture.ConfigureAwait(false); } catch (OperationCanceledException) { } catch (Exception ex) { Debug.WriteLine(ex); }
            Replace([]);
            _process.Dispose();
            _stop.Dispose();
            _owner?.Dispose();
        }
    }
}
