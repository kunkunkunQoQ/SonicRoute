#if SONICROUTE_PHONE
using System.Net.NetworkInformation;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class PhonePreview
{
    private readonly object sourceRecoveryGate = new();
    private readonly Dictionary<string, (AndroidDevice Device, string? Grant)> captureAttempts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (AndroidDevice Device, string Grant)> phonePlaybackRequests = new(StringComparer.Ordinal);
    private Task sourceRecovery = Task.CompletedTask;
    private bool sourceRecoveryRunning, sourceRecoveryPending, sourceRoutesChanged;
    private readonly object wirelessWatchGate = new();
    private readonly Dictionary<string, (string Address, long Time)> wirelessAttempts = new(StringComparer.Ordinal);
    private AndroidDevice[] offlineWirelessPhones = [];
    private CancellationTokenSource? wirelessWatch;
    private Task wirelessWatchTask = Task.CompletedTask;
    private bool watchingWirelessNetwork;
    private string? visibleAdbProfile;
    private CancellationTokenSource? openingDevice;

    // UI thread. A visible saved phone has its own demand, independent of audio restoration.
    internal void SetVisibleAdbProfile(string? profileId)
    {
        if (Volatile.Read(ref visibleAdbProfile) == profileId) return;
        Volatile.Write(ref visibleAdbProfile, profileId);
        openingDevice?.Cancel();
        openingDevice?.Dispose();
        openingDevice = null;
        if (Volatile.Read(ref closed) != 0) return;
        QueueSourceReconciliation();
        if (profileId == null || Store.Profile is not { ManuallyDisconnected: false, AdbBindingRevoked: false, AdbWirelessPairingRequired: false,
            ConnectionPolicy: not AndroidConnectionPolicy.AppOnly, LastDevice: { IsApp: false } saved }
            || Connections.Get(saved).Adb != null) return;
        openingDevice = CancellationTokenSource.CreateLinkedTokenSource(token);
        _ = CheckVisiblePhoneAsync(profileId, saved, openingDevice.Token);
    }

    private async Task CheckVisiblePhoneAsync(string profileId, AndroidDevice saved, CancellationToken cancel)
    {
        try
        {
            using var scan = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            scan.CancelAfter(TimeSpan.FromSeconds(10));
            var devices = await Discovery.ReadAsync(scan.Token).ConfigureAwait(false);
            if (Store.Profile.Id == profileId && Connections.Get(saved).State == AndroidManagedConnectionState.Offline)
                await RecoverMissingWirelessAsync(saved, devices, cancel, discoverFromUsb: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ExceptionDiagnostics.Record("NativePhone.VisibleDiscovery", new IOException(error.GetType().Name)); }
    }

    private void QueueSourceReconciliation() => QueueSourceReconciliation(refreshRoutes: false);

    internal void QueueSourceReconciliation(bool refreshRoutes)
    {
        lock (sourceRecoveryGate)
        {
            if (token.IsCancellationRequested) return;
            sourceRecoveryPending = true;
            sourceRoutesChanged |= refreshRoutes;
            if (sourceRecoveryRunning) return;
            sourceRecoveryRunning = true;
            sourceRecovery = Task.Run(RestoreCaptureSourcesAsync);
        }
    }

    private Task WaitForSourceReconciliationAsync()
    {
        lock (sourceRecoveryGate) return sourceRecovery;
    }

    private async Task RestoreCaptureSourcesAsync()
    {
        while (true)
        {
            bool refreshRoutes;
            lock (sourceRecoveryGate)
            {
                if (token.IsCancellationRequested || !sourceRecoveryPending)
                {
                    sourceRecoveryRunning = false;
                    return;
                }
                sourceRecoveryPending = false;
                refreshRoutes = sourceRoutesChanged;
                sourceRoutesChanged = false;
            }
            try { await ReconcileCaptureSourcesAsync(refreshRoutes).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { ExceptionDiagnostics.Record("NativePhone.Resume", error); }
        }
    }

    private async Task ReconcileCaptureSourcesAsync(bool refreshRoutes)
    {
        StartRequestedScreenViewers();
        await StartPhoneRequestedPlaybackAsync().ConfigureAwait(false);
        SyncLiveAppCaptureTargets();
        foreach (var source in Sources.Sources)
            if (source.Device.IsApp && !source.App.IsDeviceAudio)
                EnqueueAppMetadataResolution(source.Device, source.App.Package);
        bool Current(AndroidDevice device) => Connections.IsCurrent(device) || !device.IsApp && Discovery.CurrentDevices == null &&
            Store.FindProfile(device) is { ManuallyDisconnected: false, AdbBindingRevoked: false, ConnectionPolicy: not AndroidConnectionPolicy.AppOnly };
        await Sources.SuspendUnavailableAsync(Current).ConfigureAwait(false);
        foreach (var (key, attempt) in captureAttempts.ToArray())
            if (!Current(attempt.Device))
                captureAttempts.Remove(key);

        var saved = Settings.ExternalAudio;
        var legacy = Settings.GetSavedSources();
        var keys = saved.Where(p => p.App != null && p.Resume).Select(p => p.DeviceKey!).Concat(legacy.Select(p => p.DeviceKey))
            .ToHashSet(StringComparer.Ordinal);
        var visible = Volatile.Read(ref visibleAdbProfile);
        UpdateWirelessWatch(Store.Profiles.Where(p => !p.ManuallyDisconnected && !p.AdbBindingRevoked && !p.AdbWirelessPairingRequired
            && p.ConnectionPolicy != AndroidConnectionPolicy.AppOnly
            && p.WirelessReconnectTarget(discoverFromUsb: p.Id == visible) != null
            && AndroidDeviceIdentity.StableKey(p.LastDevice) is { } key && (keys.Contains(key) || p.Id == visible)
            && Connections.Get(p.LastDevice) is { Adb: null, State: AndroidManagedConnectionState.Offline or AndroidManagedConnectionState.Connected })
            .Select(p => p.WirelessReconnectTarget(discoverFromUsb: p.Id == visible)!).ToArray());
        foreach (var choice in saved)
        {
            if (!choice.Resume || choice.App == null || Connections.ResolveCaptureKey(choice.DeviceKey!, choice.App.Package,
                allowApp: choice.Outputs.Contains(AndroidAudioSession.SourcePhoneOutputId)) is not { } online) continue;
            var live = Sources.Sources.FirstOrDefault(s => s.App.Package == choice.App.Package && AndroidDeviceIdentity.Matches(s.Device, online));
            if (live == null)
                await ResumeCaptureAsync(choice.Key, online, choice.App, choice.Outputs).ConfigureAwait(false);
            else if (refreshRoutes && PcRoutingApi.Groups?.OwnsPlayback("ext:" + choice.Key) != true &&
                live.Session.State.State == CaptureState.Receiving && live.Session.CanChangeActiveOutputs)
            {
                var available = ExternalAudioBridge.ResolveAvailableOutputs(choice.Outputs);
                if (!live.Session.CurrentSelection().ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(available))
                {
                    try
                    {
                        await live.Session.RestoreOutputsAsync(available, () =>
                            PcRoutingApi.Groups?.OwnsPlayback("ext:" + choice.Key) != true &&
                            ReferenceEquals(live, Sources.FindSource(live.Id)) &&
                            Settings.FindExternalAudio(choice.Key) is { Resume: true } current &&
                            ReferenceEquals(current.Outputs, choice.Outputs)).ConfigureAwait(false);
                    }
                    catch (Exception error) { ExceptionDiagnostics.Record("NativePhone.RestoreOutputs", error); }
                }
            }
        }

        // Older builds only wrote resume intent for explicit multi-output routes.
        foreach (var old in legacy)
        {
            string key = old.DeviceKey + "\n" + old.Package;
            if (Settings.FindExternalAudio(key) != null || Connections.ResolveCaptureKey(old.DeviceKey, old.Package,
                allowApp: old.Outputs.Contains(AndroidAudioSession.SourcePhoneOutputId)) is not { } online) continue;
            var app = old.Package == AndroidApp.DeviceAudioPackage ? AndroidApp.DeviceAudio
                : online.IsApp ? ResolveKnownAppMetadata(online, old.Package)
                : Store.FindProfile(online)?.RetainedApps.FirstOrDefault(item => item.Package == old.Package)
                    ?? new AndroidApp(old.Package, old.Package, -1, "");
            await ResumeCaptureAsync(key, online, app, old.Outputs).ConfigureAwait(false);
        }
    }

    private void SyncLiveAppCaptureTargets()
    {
        foreach (var source in Sources.Sources)
        {
            if (!source.Device.IsApp || source.Session.State.State == CaptureState.Failed) continue;
            if (appTransport.Session(source.Device)?.CaptureTargets is not { } liveTargets) continue;
            var (label, icon) = FormatAppCaptureTargetDisplay(source.Device, liveTargets);
            Sources.UpdateCaptureTargets(source, liveTargets, label, icon);
        }
    }

    private async Task StartPhoneRequestedPlaybackAsync()
    {
        var profiles = Store.Profiles;
        foreach (var id in phonePlaybackRequests.Keys.ToArray())
            if (!profiles.Any(p => p.Id == id && ReferenceEquals(appTransport.Resolve(p), phonePlaybackRequests[id].Device)))
                phonePlaybackRequests.Remove(id);
        foreach (var profile in profiles)
        {
            if (appTransport.Resolve(profile) is not { } device || !Connections.IsCurrentAudioAttachment(device)) continue;
            if (Operations.AppCapture(device) is not { PlayOnComputer: true, Grant: { } grant, LocalSourceKey: { } key } permission) continue;
            if (phonePlaybackRequests.TryGetValue(profile.Id, out var previous) && ReferenceEquals(previous.Device, device)
                && previous.Grant == grant) continue;
            var session = appTransport.Session(device);
            var activeAppSource = Sources.Sources.FirstOrDefault(source => AndroidDeviceIdentity.Matches(source.Device, device)
                && source.Device.IsApp && source.Session.State.State != CaptureState.Failed);
            if (activeAppSource != null)
            {
                phonePlaybackRequests[profile.Id] = (device, grant);
                continue;
            }
            try
            {
                var requestedTargets = session != null
                    ? (session.CaptureTargets ?? ConsumePendingAudioTargets(profile.Id, session))
                    : null;
                if (requestedTargets == null)
                {
                    requestedTargets = permission.IsDeviceMedia
                        ? SrapCaptureTargets.WholeDevice
                        : SrapCaptureTargets.ForApps([key]);
                }
                else if (!permission.SupportsDynamicTargets && !requestedTargets.DeviceMedia)
                {
                    requestedTargets = permission.IsDeviceMedia ? SrapCaptureTargets.WholeDevice : SrapCaptureTargets.ForApps([key]);
                }
                var app = requestedTargets.DeviceMedia
                    ? AndroidApp.DeviceAudio
                    : ResolveKnownAppMetadata(device, requestedTargets.AppKeys[0], permission.Label);
                if (!permission.SameGrant(Operations.AppCapture(device)) || !Connections.IsCurrentAudioAttachment(device)) continue;
                phonePlaybackRequests[profile.Id] = (device, grant);
                var preferences = Settings.FindExternalAudio(ExternalAudioPreference.AndroidKey(device, app.Package));
                var selected = preferences?.Outputs ?? Settings.Get(device, app.Package).ResumeOutputs ?? [null];
                var local = ExternalAudioBridge.ResolveAvailableOutputs(selected)
                    .Where(id => id != AndroidAudioSession.SourcePhoneOutputId && !AndroidOutputIdentity.IsPhoneOutput(id)).ToArray();
                if (!requestedTargets.DeviceMedia)
                    foreach (string pkg in requestedTargets.AppKeys) EnqueueAppMetadataResolution(device, pkg);
                var started = await Sources.PlayPhoneRequestAsync(device, app, local.Length == 0 ? [null] : local,
                    targetPackages: requestedTargets.DeviceMedia ? null : requestedTargets.AppKeys).ConfigureAwait(false);
                var (label, icon) = FormatAppCaptureTargetDisplay(device, requestedTargets);
                Sources.UpdateCaptureTargets(started, requestedTargets, label, icon);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { ExceptionDiagnostics.Record("NativePhone.StartSharedAudio", error); }
        }
    }

    private async Task ResumeCaptureAsync(string key, AndroidDevice online, AndroidApp app, string?[] outputs)
    {
        token.ThrowIfCancellationRequested();
        var grant = online.IsApp ? Operations.AppCapture(online) : null;
        if (online.IsApp && (grant == null || !grant.AllowsPackage(app.Package)
            || !outputs.Contains(AndroidAudioSession.SourcePhoneOutputId))) return;
        if (Sources.Sources.Any(s => AndroidDeviceIdentity.Matches(s.Device, online)
            && (s.App.Package == app.Package || s.App.IsDeviceAudio || app.IsDeviceAudio))) return;
        if (captureAttempts.TryGetValue(key, out var attempted) && AndroidDeviceIdentity.SameTransport(attempted.Device, online)
            && attempted.Grant == grant?.Grant) return;
        captureAttempts[key] = (online, grant?.Grant);
        if (online.IsApp && !app.IsDeviceAudio)
        {
            app = ResolveKnownAppMetadata(online, app.Package, grant?.Label, app.IconPng);
            EnqueueAppMetadataResolution(online, app.Package);
        }
        try { await Sources.ResumeAsync(online, app, ExternalAudioBridge.ResolveAvailableOutputs(outputs)).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception error) { ExceptionDiagnostics.Record("NativePhone.Resume", error); }
    }

    private void UpdateWirelessWatch(AndroidDevice[] offline, bool restart = false)
    {
        lock (wirelessWatchGate)
        {
            if (token.IsCancellationRequested || Volatile.Read(ref closed) != 0) return;
            offlineWirelessPhones = offline;
            bool needWatch = offline.Length != 0;
            if (watchingWirelessNetwork != needWatch)
            {
                watchingWirelessNetwork = needWatch;
                if (needWatch) NetworkChange.NetworkAddressChanged += OnRecoveryNetworkChanged;
                else NetworkChange.NetworkAddressChanged -= OnRecoveryNetworkChanged;
            }
            if (!needWatch || restart)
            {
                wirelessAttempts.Clear();
                wirelessWatch?.Cancel();
                wirelessWatch = null;
            }
            if (!needWatch || wirelessWatch != null) return;
            var lifetime = wirelessWatch = CancellationTokenSource.CreateLinkedTokenSource(token);
            var previous = wirelessWatchTask;
            wirelessWatchTask = Task.Run(async () =>
            {
                try
                {
                    await previous.ConfigureAwait(false);
                    if (!lifetime.IsCancellationRequested)
                        await adbDiscovery.WatchSavedAsync(s => OnWirelessAdvertisement(s, lifetime.Token), lifetime.Token)
                            .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception error) { ExceptionDiagnostics.Record("NativePhone.RecoveryDiscovery", error); }
                finally
                {
                    lock (wirelessWatchGate)
                    {
                        if (ReferenceEquals(wirelessWatch, lifetime)) wirelessWatch = null;
                        lifetime.Dispose();
                    }
                }
            });
        }
    }

    private void OnRecoveryNetworkChanged(object? sender, EventArgs args)
    {
        lock (wirelessWatchGate)
            if (watchingWirelessNetwork) UpdateWirelessWatch(offlineWirelessPhones, restart: true);
    }

    private async Task OnWirelessAdvertisement(AndroidMdnsService service, CancellationToken cancel)
    {
        if (cancel.IsCancellationRequested || Discovery.CurrentDevices is not { } devices) return;
        AndroidDevice? device;
        lock (wirelessWatchGate)
        {
            device = offlineWirelessPhones.FirstOrDefault(d => AndroidDeviceIdentity.MatchesWirelessService(d, service));
            if (device == null) return;
            if (adbDiscovery.OfferWirelessAddress(device, service.Address)) return;
            long now = Environment.TickCount64;
            string key = AndroidDeviceIdentity.Key(device);
            if (wirelessAttempts.TryGetValue(key, out var previous) && service.Address == previous.Address && now - previous.Time < 20000) return;
        }
        bool started = false;
        await RecoverMissingWirelessAsync(device, devices, cancel, discoverFromUsb: true, advertisedAddress: service.Address,
            started: () => started = true).ConfigureAwait(false);
        if (!started || cancel.IsCancellationRequested) return;
        lock (wirelessWatchGate)
            if (!cancel.IsCancellationRequested && offlineWirelessPhones.Contains(device))
                wirelessAttempts[AndroidDeviceIdentity.Key(device)] = (service.Address, Environment.TickCount64);
    }

    private void StopWirelessWatch()
    {
        Task watch;
        lock (wirelessWatchGate)
        {
            if (watchingWirelessNetwork) NetworkChange.NetworkAddressChanged -= OnRecoveryNetworkChanged;
            watchingWirelessNetwork = false;
            wirelessWatch?.Cancel();
            offlineWirelessPhones = [];
            watch = wirelessWatchTask;
        }
        watch.GetAwaiter().GetResult();
    }
}
#endif
