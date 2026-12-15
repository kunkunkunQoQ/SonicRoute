using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
#if SONICROUTE_NATIVE_PC
using AudioService = SonicRoute.Native.Product.PcRoutingApi;
using PhoneRoutingHost = SonicRoute.Native.Product.PcRoutingApi;
using ApplicationAudio = SonicRoute.Native.Product.PcRoutingApi;
using SonicRoute.Native.Product;
#else
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
#endif
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Core.Compat;
#if SONICROUTE_PHONE
using System.Buffers;
#endif
using AudioPolicyConfig = SonicRoute.Core.Interop.AudioPolicyConfig;

#if SONICROUTE_PHONE && !SONICROUTE_NATIVE_PC
using PhoneRoutingHost = SonicRoute.AndroidAudioHost;
#endif

namespace SonicRoute;

// The app's original output belongs to Windows. One process loopback capture feeds all additional outputs.
internal static partial class LocalAppOutputMirrors
{
    private static readonly SemaphoreSlim Changes = new(1, 1);
    private static readonly ConcurrentDictionary<int, Route> Routes = new();
    private static readonly StringComparer Ids = StringComparer.OrdinalIgnoreCase;
    private static IDisposable? _deviceWatch;
#if SONICROUTE_PHONE && !SONICROUTE_NATIVE_PC
    private static IDisposable? _defaultWatch;
#endif
    private static int _refreshQueued;
    private static readonly CancellationTokenSource Shutdown = new();

    internal static bool HasActiveRoutes => !Routes.IsEmpty;
#if SONICROUTE_IDLE_WORKING_SET_TRIM
    internal static bool HasActiveOrChangingRoutes => Changes.CurrentCount == 0 || HasActiveRoutes;
#endif

    private static string OwnerName(int pid) =>
#if SONICROUTE_NATIVE_PC
        PcRoutingApi.MirrorOwnerName(pid);
#else
        @"Local\SonicRoute.AudioMirror." + pid;
#endif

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
#if SONICROUTE_NATIVE_PC
                _deviceWatch ??= ProductAudio.WatchDevices(QueueRefresh);
#elif SONICROUTE_PHONE
                _deviceWatch ??= DefaultOutputNotifications.SubscribeTopology(QueueRefresh, includeDefaultChanged: false);
#else
                _deviceWatch ??= WasapiDeviceLease.ObserveDefaultOutput(new DeviceEvents());
#endif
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
#if SONICROUTE_PHONE && !SONICROUTE_NATIVE_PC
                    if (HasSystemDefaultMirror()) _defaultWatch ??= DefaultOutputNotifications.Subscribe(QueueRefresh);
#endif
                    ApplicationAudio.NotifyRouteChanged(route.ProcessId);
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

    private static bool HasSystemDefaultMirror() =>
        Routes.Values.Any(route => route.Sinks.Any(sink => AudioService.IsSystemDefault(sink.Id)));

    private static void ReleaseChanges()
    {
        try
        {
            ReleaseUnusedPhoneWatch();
#if SONICROUTE_PHONE && !SONICROUTE_NATIVE_PC
            if (!HasSystemDefaultMirror()) DisposeWatch(ref _defaultWatch);
#endif
            if (_deviceWatch != null && (Routes.IsEmpty
#if SONICROUTE_NATIVE_PC && SONICROUTE_PHONE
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
#if SONICROUTE_NATIVE_PC && SONICROUTE_PHONE
            if (route.HasWindowsSinks) route.ClearLocalIsolation();
            else
#endif
            {
                await RemoveAsync(route).ConfigureAwait(false);
                return;
            }
        }
        route.Replace(retained);
        ApplicationAudio.NotifyRouteChanged(route.ProcessId);
    }

    private static async Task RemoveAsync(Route route)
    {
        Routes.TryRemove(route.ProcessId, out _);
        await route.StopAsync().ConfigureAwait(false);
        ApplicationAudio.NotifyRouteChanged(route.ProcessId);
    }

    private static async Task RetireAfterCaptureAsync(Route route)
    {
        try { await route.Capture.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ExceptionDiagnostics.Record("LocalAppOutputMirrors.Capture", ex); }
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
#if SONICROUTE_NATIVE_PC
                            currentDefaultId = ProductAudio.DefaultId(SonicRoute.Native.Audio.Flow.Render, SonicRoute.Native.Audio.Role.Multimedia);
#else
                            using var devices = new WasapiDeviceLease.Enumerator();
                            using var defaultLease = devices.TryDefault(Role.Multimedia);
                            currentDefaultId = defaultLease?.Device.State == DeviceState.Active
                                && defaultLease.Device.DataFlow == DataFlow.Render
                                ? defaultLease.Device.ID : null;
#endif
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
                        if (!AudioService.IsSystemDefault(sink.Id)) { next.Add(sink); continue; }
                        string? defaultId = CurrentDefaultId();
                        if (defaultId == null) { changed = true; continue; }
                        if (Ids.Equals(sink.DesktopPlayer?.EndpointId, defaultId)) { next.Add(sink); continue; }
                        try
                        {
                            next.Add(route.CreateDesktopSink(AudioService.SystemDefaultDeviceId));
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

#if !SONICROUTE_PHONE && !SONICROUTE_NATIVE_PC
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class DeviceEvents : IMMNotificationClient
    {
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string id)
        {
            if (flow == DataFlow.Render && role == Role.Multimedia && HasSystemDefaultMirror())
                QueueRefresh();
        }
        public void OnDeviceStateChanged(string id, DeviceState state) => QueueRefresh();
        public void OnDeviceRemoved(string id) => QueueRefresh();
        public void OnDeviceAdded(string id) { }
        public void OnPropertyValueChanged(string id, PropertyKey key) { }
    }
#endif

    private static string[] ResolveOutputs(string[] requested, bool strict)
    {
#if SONICROUTE_NATIVE_PC
        return PcRoutingApi.ResolveOutputs(requested, strict);
#else
        using var devices = new WasapiDeviceLease.Enumerator();
        // Mirror destinations are explicit selections. Changes to the primary route do not remove them.
        var selected = new HashSet<string>(Ids);
        foreach (string id in requested)
        {
            bool systemDefault = AudioService.IsSystemDefault(id);
            string physical = systemDefault ? AudioService.SystemDefaultDeviceId : AudioPolicyConfig.UnpackDeviceId(id);
            if (!systemDefault && ApplicationAudio.IsPhoneOutputDevice(physical)) { selected.Add(physical); continue; }
            try
            {
                using var lease = systemDefault ? devices.TryDefault(Role.Multimedia) : devices.GetDevice(physical);
                var device = lease?.Device;
                if (device == null || device.State != DeviceState.Active || device.DataFlow != DataFlow.Render)
                    throw new IOException(L10n.T("Ov.CurrentUnavailable"));
                selected.Add(systemDefault ? AudioService.SystemDefaultDeviceId : device.ID);
            }
            catch (Exception ex) when (!strict && (ex is COMException or IOException)) { }
        }
        return selected.ToArray();
#endif
    }

    private sealed class Sink(string id, IDisposable player)
    {
        internal readonly string Id = id;
        internal long DesktopReopenedAt { get; init; }
        internal int FailureReported, RecoveryStarted;
#if SONICROUTE_NATIVE_PC
        internal readonly string? GainOutputId = CaptureForwardGainPreferences.PersistentOutputId(id);
#endif
#if SONICROUTE_PHONE
        internal AndroidPcmSource? Pcm { get; init; }
        internal DesktopMirrorPlayer? DesktopPlayer => Player as DesktopMirrorPlayer;
#else
        internal DesktopMirrorPlayer DesktopPlayer => (DesktopMirrorPlayer)Player;
#endif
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
#if SONICROUTE_NATIVE_PC
            Capture = CaptureNativeAsync(() => ready.TrySetResult(true));
#else
            Capture = LocalProcessAudioCapture.CaptureAsync(processId, Push, () => ready.TrySetResult(true), _stop.Token);
#endif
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
#if SONICROUTE_NATIVE_PC
            bool concurrent = CanOpenTogether(desired, previous, phoneOnly);
            if (!concurrent || !register || previous.Length != 0 || desired.Length != 2 ||
                Ids.Equals(desired[0], desired[1])) authorized = null;
            using var revoke = authorized != null ? change.Token.Register(RevokeFirst) : default;
#endif
            try
            {
#if SONICROUTE_NATIVE_PC
                if (concurrent)
                    await OpenTogetherAsync(desired, previous, staged, next, change, authorized).ConfigureAwait(false);
                else
#endif
                foreach (string id in desired)
                {
                    var existing = previous.FirstOrDefault(s => Ids.Equals(s.Id, id));
                    if (existing != null) { next.Add(existing); continue; }
#if SONICROUTE_PHONE
                    if (AndroidOutputIdentity.IsPhoneOutput(id))
                    {
                        var pcm = new AndroidPcmSource();
                        var phone = PhoneRoutingHost.CreatePhonePcmPlayer(pcm, id, change.Token);
                        var sink = new Sink(id, phone) { Pcm = pcm };
                        staged.Add(sink);
                        phone.Failed += error =>
                        {
                            RecordAndPruneFailed(sink, error);
                            PhoneRoutingHost.PhonePlaybackFailed(phone.Device);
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
#if SONICROUTE_NATIVE_PC
                if (authorized != null) RevokeFirst();
#endif
                foreach (var sink in staged) sink.Dispose();
                throw;
            }
        }

#if SONICROUTE_NATIVE_PC
        // Only overlap explicit desktop additions. Aliases of a moving default,
        // replacement/removal, forwarding and isolation transitions use the existing path.
        private bool CanOpenTogether(string[] desired, Sink[] previous, bool phoneOnly)
        {
            if (phoneOnly || desired.Length < previous.Length + 2 || desired.Any(AudioService.IsSystemDefault))
                return false;
#if SONICROUTE_PHONE
            if (PhoneOnly || HasWindowsSinks || desired.Any(AndroidOutputIdentity.IsPhoneOutput)) return false;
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
                    var (player, ready) = DesktopMirrorPlayer.BeginOpen(id, _measurement, change.Token);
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
#endif

        internal Sink CreateDesktopSink(string id, bool reopening = false)
        {
            var player = new DesktopMirrorPlayer(AudioService.IsSystemDefault(id) ? null : id
#if SONICROUTE_NATIVE_PC
                , _measurement
#endif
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
#if SONICROUTE_NATIVE_PC
            if (player.Failure is { } error) Failed(error);
#endif
            return sink;
        }

        partial void OnRouteStopped();

        private void RecordAndPruneFailed(Sink sink, Exception error)
        {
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
#if SONICROUTE_NATIVE_PC && SONICROUTE_PHONE
        internal void ClearLocalIsolation() => ReleaseIsolation();
#endif

        internal Task PruneFailed(Sink sink) => PruneAsync((route, value) => route == this && ReferenceEquals(value, sink), recover: true);

        internal void Replace(Sink[] next, bool register = false, PlaybackAppIdentity? authorized = null,
            CancellationToken token = default)
        {
#if SONICROUTE_NATIVE_PC
            var previous = PublishSinks(next, register, authorized, token);
#else
            var previous = Interlocked.Exchange(ref _sinks, next);
            if (register) Routes[ProcessId] = this;
#endif
            foreach (var sink in previous) if (!next.Contains(sink)) sink.Dispose();
        }

#if !SONICROUTE_NATIVE_PC
        private void Push(ReadOnlyMemory<byte> packet)
        {
            var outputs = Sinks;
            if (outputs.Length == 0) return;
#if SONICROUTE_PHONE
            bool hasPhone = false;
            foreach (var sink in outputs)
            {
                if (sink.DesktopPlayer is { } desktop) desktop.Write(packet);
                else if (sink.Pcm != null) hasPhone = true;
            }
            if (!hasPhone) return;
            var data = MemoryMarshal.Cast<byte, short>(packet.Span);
            float[] scratch = ArrayPool<float>.Shared.Rent(data.Length);
            try
            {
                var floats = scratch.AsSpan(0, data.Length);
                for (int i = 0; i < data.Length; i++) floats[i] = data[i] * (1f / 32768);
                var metrics = AndroidPcmSource.Measure(floats);
                foreach (var sink in outputs) sink.Pcm?.WriteMeasured(floats, metrics);
            }
            finally { ArrayPool<float>.Shared.Return(scratch); }
#else
            foreach (var sink in outputs) sink.DesktopPlayer.Write(packet);
#endif
        }
#endif

        internal async Task StopAsync()
        {
            ReleaseIsolation();
#if SONICROUTE_NATIVE_PC && SONICROUTE_PHONE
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
