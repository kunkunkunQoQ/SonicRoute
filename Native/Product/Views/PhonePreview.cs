#if SONICROUTE_PHONE
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using SonicRoute.AirPlay;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class PhonePreview : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken token;
    private readonly SemaphoreSlim scans = new(1, 1);
    private readonly SemaphoreSlim refreshGate = new(1, 1);
    private readonly object operationsGate = new();
    private readonly Dictionary<string, CancellationTokenSource> recovering = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> probeTimestamps = new(StringComparer.Ordinal);
    private readonly Dictionary<IVirtualDisplayClient, DisplaySessionWatch> displayWatches = new();
    private readonly Func<AirPlayPreview?>? tryGetAirPlay;
    private readonly Func<BluetoothReceiver?>? tryGetBluetooth;
    private readonly IMainThread owner;
    private readonly AppConfig config;
    private Task? tracking;
    private CancellationTokenSource? trackingLifetime;
    private bool keepTracking;
    private bool pairingPageVisible;
    private bool AllowAdbDiscovery => Volatile.Read(ref pairingPageVisible) || Store.Profiles.Any(p =>
        p.LastDevice == null || !p.ManuallyDisconnected && !p.AdbBindingRevoked &&
        p.ConnectionPolicy != AndroidConnectionPolicy.AppOnly && p.LastDevice.IsApp == false);

    internal void SetPairingPageVisible(bool visible)
    {
        if (Volatile.Read(ref pairingPageVisible) == visible) return;
        Volatile.Write(ref pairingPageVisible, visible);
        UpdateTrackingDemand();
        if (visible) _ = RefreshInBackgroundAsync();
    }

    private void UpdateTrackingDemand()
    {
        lock (operationsGate)
        {
            if (AllowAdbDiscovery)
            {
                if (keepTracking || temporaryTrackers > 0) EnsureTracking();
            }
            else if (trackingLifetime != null)
            {
                var retiring = trackingLifetime;
                trackingLifetime = null;
                retiring.Cancel();
            }
        }
    }
    private int temporaryTrackers;
    private IReadOnlyList<AndroidDevice> lastOnline = [];
    private int closed;

    private readonly AdbTransportDiscovery adbDiscovery;
    private readonly AdbOperationAdapter adbOperations;
    private readonly SrapPhoneTransport appTransport;
    internal readonly SrapPcListening PcListening;
    internal IPhoneOperationPort Operations { get; }
    internal readonly AndroidAppCatalogCache Catalog;
    internal readonly AndroidPhoneStore Store;
    internal readonly AndroidAudioSettingsStore Settings;
    internal readonly AndroidDeviceDiscovery Discovery;
    internal readonly AndroidConnectionManager Connections;
    internal readonly AndroidAudioManager Sources;
    internal readonly PcToPhoneAudioManager Pc;
    internal readonly AndroidVirtualDisplayManager Displays;
    private AndroidFileTransfers? transfers;
    private readonly Dictionary<string, (AndroidDevice Device, Task Completion)> activeTransferDevices = new(StringComparer.Ordinal);
    internal AndroidFileTransfers Transfers
    {
        get
        {
            if (transfers == null)
            {
                transfers = new();
                transfers.Changed += OnTransferChanged;
            }
            return transfers;
        }
    }
    private readonly Dictionary<string, Queue<(string[] Paths, string Destination, string? PullFrom, CancellationToken Attachment)>> pendingTransfers = new(StringComparer.Ordinal);
    private readonly Lazy<PhoneClipboard> adbClipboard;
    internal PhoneClipboard Clipboard => adbClipboard.Value;
    internal PhoneClipboard? ActiveClipboard => adbClipboard.IsValueCreated ? adbClipboard.Value : null;
    internal event Action? Changed;
    internal event Action? AudioSourcesChanged;
    internal string? Error { get; private set; }

    internal PhonePreview(string root, NativeApplicationWindow shell, IMainThread owner, AppConfig config,
        Func<int, IPcProcessSilenceLease?>? silenceLocalProcess = null,
        Func<AirPlayPreview?>? tryGetAirPlay = null, AndroidAudioSettingsStore? settings = null,
        IAdbTransport? adbFixture = null, Func<BluetoothReceiver?>? tryGetBluetooth = null)
    {
        this.owner = owner;
        this.config = config;
        this.tryGetAirPlay = tryGetAirPlay;
        this.tryGetBluetooth = tryGetBluetooth;
        token = lifetime.Token;

        // ArbitratedAdbTransport is AOT-clean in SonicRoute.AndroidAudio and delegates to external adb.exe on 127.0.0.1:5037
        // when active (matching WPF AndroidAudioHost), falling back to DirectAdbTransport when no server is running.
        var adb = new AdbClient(new AndroidRuntimeBundle(Path.Combine(root, "PhoneRuntime")), adbFixture);
        adbDiscovery = new(adb)
        {
            ReconnectFailure = summary => ExceptionDiagnostics.Record("NativePhone.WirelessReconnect", new IOException(summary))
        };
        adbOperations = new(adb);

        string storePath = Path.Combine(root, "android-phone.json");
        MigrateLegacyPhoneStore(root, storePath);
        Store = new(storePath, () => L10n.T("Phone.DefaultName"));
        appTransport = new(Store, root);
        systemAdb = adb;
        PcListening = new(Store, appTransport) { PlaySystem = RunAppSystemAsync };
        Settings = settings ?? new(Path.Combine(root, "android-audio.json"));
        Discovery = new(adbDiscovery.ReadAsync);
        Connections = new(Store, () => Discovery, Settings.MigrateConnectionPreferences, appTransport, adb, Settings.MigrateConnectionPreferences);
        adb.AllowWifiAliasChallenge = Connections.AllowsWifiAliasChallenge;
        var directOperations = new SrapOperationAdapter(adbOperations, appTransport, Connections.IsCurrent, Connections.OperationToken);
        Operations = directOperations;
        Catalog = new(Path.Combine(root, "phone-app-catalog.json"), (target, cancel) => Operations.AppsAsync(target, cancel));
        Sources = new(() =>
        {
            var session = Operations.CreateCaptureSession(Settings.GetStreaming, key => Connections.Get(Connections.ResolveKey(key)).Adb);
            int paused = 0;
            session.Changed += state =>
            {
                bool silenced = state.State == CaptureState.Receiving && state.ErrorCode == AndroidErrorCode.AudioCaptureSilenced;
                if (Interlocked.Exchange(ref paused, silenced ? 1 : 0) == 0 && silenced)
                    owner.PostContinuation(() =>
                    {
                        if (closed == 0 && session.State.ErrorCode == AndroidErrorCode.AudioCaptureSilenced && owner is ApplicationHost host)
                            host.NotifyAndroidCaptureNotice("Phone.Err.AudioCaptureSilenced");
                    });
            };
            session.ResolveGroupLevel = static (device, app) =>
                AudioGroups.ExternalLevel(ExternalAudioPreference.AndroidKey(device, app.Package) ?? AndroidAudioSource.SourceId(device, app));
            session.SetMirrorGainResolver((device, app, id) =>
                ExternalAudioBridge.ResolveSavedMirrorGain(ExternalAudioPreference.AndroidKey(device, app.Package), id));
            return session;
        }, Settings,
            Store.IsSmartVolumeEnabled, Connections.IsCurrentAudioAttachment, token, Operations.AppCapture, Connections.OperationToken);
        Pc = adbOperations.CreatePcPlayback(silenceLocalProcess);
        Pc.AttachmentToken = Connections.OperationToken;
        Pc.OpenAppPlayback = directOperations.OpenAppPlaybackAsync;
        Pc.OutputsObserved += PublishObservedOutputs;
        Pc.DeviceDisconnected += OnPcPlaybackDisconnected;
        Displays = new(() => Operations.CreateDisplay(() => Settings));
        adbClipboard = new(() =>
        {
            var bridge = new PhoneClipboard(Operations.OpenClipboard, shell, owner, Path.Combine(root, "phone-clipboard.json"),
                Store.IsRemoved, d => SelectedAdb(d) is { } live && Operations.CanSyncClipboard(live) ? live : null,
                d => Store.FindProfile(d)?.LastDevice is { IsApp: false } last ? last : null);
            bridge.Changed += Notify;
            return bridge;
        });

        Sources.Changed += NotifyAudioSources;
        Sources.ResourcesRetired += QueueSourceReconciliation;
        Sources.CaptureInterrupted += OnPcPlaybackDisconnected;
        Discovery.Changed += Observe;
        Store.Changed += OnStoreChanged;
        Store.OutputsChanged += OnPlaybackDevicesChanged;
        Pc.Changed += Notify;
        Displays.ResourcesRetired += Notify;
        appTransport.Changed += OnAppTransportChanged;
        appTransport.SharingRequestStateChanged += OnSharingRequestStateChanged;
        AndroidCompatibilityLog.Configure(Store, attach: true);
        appTransport.Start();
    }

    internal CancellationToken Lifetime => token;

    internal enum AdbOfflineHint { None, WirelessDebuggingOff, EndpointUnreachable, HandshakeFailed }
    private readonly Dictionary<string, AdbOfflineHint> offlineHints = new(StringComparer.Ordinal);

    internal AdbOfflineHint GetOfflineHint(AndroidPhoneProfile profile)
    {
        if (profile.LastDevice is not { IsApp: false } || profile.ManuallyDisconnected
            || profile.AdbBindingRevoked || profile.AdbWirelessPairingRequired
            || profile.ConnectionPolicy == AndroidConnectionPolicy.AppOnly)
            return AdbOfflineHint.None;
        lock (offlineHints) return offlineHints.GetValueOrDefault(profile.Id);
    }

    private void ClearOfflineHint(string profileId)
    {
        lock (offlineHints) offlineHints.Remove(profileId);
    }

    private void RecordWirelessFailure(AndroidPhoneProfile profile, long revision, Exception error)
    {
        if (!Store.IsProfileCurrentAt(profile.Id, revision) || profile.LastDevice is not { } savedDevice
            || Connections.Get(savedDevice).Adb != null) return;
        if (!AndroidError.TryGetCode(error, out var code)) return;
        if (code == AndroidErrorCode.WifiTlsRejected && AndroidError.IsTrustConfirmed(error))
        {
            ClearOfflineHint(profile.Id);
            if (!profile.AdbWirelessPairingRequired)
                Store.SetAdbWirelessPairingRequired(profile.Id, true, revision);
            if (profile.LastDevice is { } saved) CancelRecovery(saved);
            QueueSourceReconciliation();
            return;
        }
        bool isWirelessProfile = profile.LastDevice is { IsApp: false } d && (d.IsWifi || profile.LastWirelessAddress != null);
        if (!isWirelessProfile || profile.ManuallyDisconnected || profile.AdbWirelessPairingRequired || profile.AdbBindingRevoked) return;
        AdbOfflineHint hint = code switch
        {
            AndroidErrorCode.WifiServiceMissing or AndroidErrorCode.DeviceNotConnectedWifiHint or AndroidErrorCode.ReconnectNoDeviceFound
                => AdbOfflineHint.WirelessDebuggingOff,
            AndroidErrorCode.WifiEndpointUnreachable => AdbOfflineHint.EndpointUnreachable,
            AndroidErrorCode.WifiHandshakeFailed => AdbOfflineHint.HandshakeFailed,
            _ => AdbOfflineHint.None
        };
        if (hint != AdbOfflineHint.None)
            lock (offlineHints) offlineHints[profile.Id] = hint;
    }

    internal Task<IReadOnlyList<AndroidMdnsService>> DiscoverSavedConnectionsAsync(CancellationToken cancel) =>
        adbDiscovery.DiscoverSavedAsync(cancel);

    internal Task WatchPairingAsync(Func<IReadOnlyList<AndroidMdnsService>, IReadOnlySet<string>, Task> discovered, CancellationToken cancel) =>
        adbDiscovery.WatchPairingAsync(discovered, cancel);

    internal static Task<IReadOnlyList<AndroidMdnsService>> DiscoverAppConnectionsAsync(CancellationToken cancel) =>
        SrapPhoneTransport.DiscoverAsync(cancel);

    internal async Task PairAppAsync(string invite, System.Net.IPEndPoint? selected, Action pending, CancellationToken cancel)
    {
        var device = await appTransport.PairAsync(invite, selected, pending, cancel).ConfigureAwait(false);
        await ProbeOutputsIfConnectedAsync([device], force: true, token: cancel).ConfigureAwait(false);
    }

    internal async Task PairNearbyAppAsync(AndroidMdnsService service,
        Func<string, CancellationToken, Task<bool>> confirmCode, CancellationToken cancel)
    {
        var device = await appTransport.PairNearbyAsync(service, confirmCode, cancel).ConfigureAwait(false);
        await ProbeOutputsIfConnectedAsync([device], force: true, token: cancel).ConfigureAwait(false);
    }

    private void OnAppTransportChanged()
    {
        if (token.IsCancellationRequested) return;
        ReconcileSharingStates();
        PruneDisconnectedAppMetadata();
        QueueSourceReconciliation();
        PcListening.Reconcile();
        ScheduleAdbToolsReconciliation();
        UpdatePlaybackConnections();
        Notify();
    }

    internal bool HasActivePlaybackConnections =>
        LocalAppOutputMirrors.HasPhoneOutputs || Sources.HasActiveWork || Displays.Count > 0 || Pc.HasActiveWork || !systemStreams.IsEmpty || PcListening.HasActiveWork ||
        tryGetAirPlay?.Invoke()?.Source != null;

    private static void MigrateLegacyPhoneStore(string root, string targetPath)
    {
        string legacyPath = Path.Combine(root, "android-phones.json");
        if (File.Exists(targetPath) || !File.Exists(legacyPath)) return;
        try
        {
            Directory.CreateDirectory(root);
            File.Copy(legacyPath, targetPath, overwrite: false);
            if (!File.Exists(targetPath + ".bak") && File.Exists(legacyPath + ".bak"))
                File.Copy(legacyPath + ".bak", targetPath + ".bak", overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ExceptionDiagnostics.Record("NativePhone.MigrateStore", ex);
        }
    }

    internal static string TranslateError(Exception? error)
    {
        if (error == null) return "";
        if (error is SrapException srap)
        {
            if (srap is { Code: "unavailable", WireReason: "no_verified_lan_endpoint" }) return L10n.T("Phone.AppLanUnreachable");
            string key = "Phone.Srap." + srap.Code;
            string message = L10n.T(key);
            return message == key ? L10n.T("Phone.SrapFailed") : message;
        }
        if (AndroidError.TryGetCode(error, out var code))
        {
            string key = "Phone.Err." + code;
            string translated = L10n.T(key);
            if (!string.Equals(translated, key, StringComparison.Ordinal)) return translated;
        }
        if (error is System.Security.Authentication.AuthenticationException) return L10n.T("Phone.SrapTlsRejected");
        if (error is FormatException) return L10n.T("Phone.SrapInvalidInvite");
        return error.Message ?? "";
    }

    internal void OnDeviceBroadcast()
    {
        if (Volatile.Read(ref closed) != 0) return;
        Discovery.RetirePendingScan();
        _ = RefreshInBackgroundAsync();
    }

    internal void StartTracking()
    {
        lock (operationsGate)
        {
            keepTracking = true;
            EnsureTracking();
        }
    }

    private void EnsureTracking()
    {
        if (Volatile.Read(ref closed) != 0 || trackingLifetime != null || !AllowAdbDiscovery) return;
        var lifetime = trackingLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var prior = tracking;
        tracking = Task.Run(async () =>
        {
            try
            {
                if (prior != null) await prior.ConfigureAwait(false);
                if (!lifetime.IsCancellationRequested) await TrackAsync(adbDiscovery, lifetime.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (operationsGate)
                {
                    if (ReferenceEquals(trackingLifetime, lifetime)) trackingLifetime = null;
                    lifetime.Dispose();
                }
            }
        });
    }

    private async Task TrackAsync(IPhoneTransportDiscovery transport, CancellationToken cancel)
    {
        try
        {
            await transport.TrackAsync(devices =>
            {
                Discovery.RetirePendingScan();
                _ = Volatile.Read(ref keepTracking) ? RefreshInBackgroundAsync() : RefreshSavedTransportsAsync(cancel);
            }, cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error) { Error = TranslateError(error); Notify(); }
    }

    internal async Task RefreshInBackgroundAsync(string? reconnectProfileId = null, CancellationToken reconnectToken = default)
    {
        try { await RefreshAsync(restore: true, reconnectProfileId, reconnectToken).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Error = TranslateError(error); Notify(); }
    }

    internal async Task RefreshAsync(bool restore = false, string? reconnectProfileId = null, CancellationToken reconnectToken = default)
    {
        if (!AllowAdbDiscovery) return;
        await scans.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var devices = await Discovery.ReadAsync(deadline.Token).ConfigureAwait(false);
            Error = DirectAdbTransport.UsbAccessError(devices, null) is { } accessError
                ? TranslateError(AndroidError.WithCode(new IOException(accessError.ToString()), accessError))
                : null;
            _ = ProbeOutputsIfConnectedAsync(devices, force: false, token: token);
            if (!restore) return;

            string? attemptedPhone = null;
            if (reconnectProfileId != null && !reconnectToken.IsCancellationRequested &&
                Store.Profile is { LastDevice: { IsApp: false } saved } selected && selected.Id == reconnectProfileId &&
                Connections.Get(saved).State == AndroidManagedConnectionState.Offline)
            {
                using var opening = CancellationTokenSource.CreateLinkedTokenSource(reconnectToken, deadline.Token);
                await RecoverMissingWirelessAsync(saved, devices, opening.Token, discoverFromUsb: true).ConfigureAwait(false);
                if (!reconnectToken.IsCancellationRequested) attemptedPhone = AndroidDeviceIdentity.StableKey(saved);
            }

            var restoreKeys = Settings.ExternalAudio.Where(p => p.Resume && p.App != null).Select(p => p.DeviceKey!)
                .Concat(Settings.GetSavedSources().Select(r => r.DeviceKey)).Distinct();
            foreach (string key in restoreKeys)
            {
                if (key == attemptedPhone || Connections.ResolveKey(key) != null) continue;
                var profile = Store.Profiles.FirstOrDefault(p => AndroidDeviceIdentity.StableKey(p.LastDevice) == key);
                if (profile?.LastDevice is { } lastDev)
                    await RecoverMissingWirelessAsync(lastDev, Discovery.Devices ?? devices, deadline.Token).ConfigureAwait(false);
            }
            QueueSourceReconciliation();
        }
        finally
        {
            scans.Release();
            ScheduleAdbToolsReconciliation();
            Notify();
        }
    }

    internal async Task<bool> RecoverMissingWirelessAsync(AndroidDevice? device, IReadOnlyList<AndroidDevice> devices, CancellationToken cancel,
        bool discoverFromUsb = false, string? advertisedAddress = null, Action? started = null)
    {
        if (cancel.IsCancellationRequested || device == null || device.IsApp || AndroidDeviceIdentity.StableKey(device) is not { } key
            || Connections.Get(device).Adb != null)
            return false;

        var profile = Store.FindProfile(device);
        if (profile == null || profile.ManuallyDisconnected || profile.AdbBindingRevoked || profile.AdbWirelessPairingRequired || profile.ConnectionPolicy == AndroidConnectionPolicy.AppOnly || Store.IsRemoved(device)
            || profile.WirelessReconnectTarget(discoverFromUsb) is not { } target)
            return false;

        long revision = Connections.Revision;
        long discoveryRevision = Discovery.RevisionOf(devices);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token, cancel);
        lock (recovering)
        {
            if (pairingClaims.Any(claim => claim.Matches(profile, advertisedAddress))) return false;
            if (!recovering.TryAdd(key, attempt))
            {
                if (advertisedAddress != null) adbDiscovery.OfferWirelessAddress(target, advertisedAddress);
                return false;
            }
        }
        Notify();
        try
        {
            attempt.Token.ThrowIfCancellationRequested();
            var pending = adbDiscovery.ReconnectAsync(target, advertisedAddress ?? profile.LastWirelessAddress, attempt.Token, devices,
                retryMissingIdentity: !HasActivePlaybackConnections, automatic: true, advertised: advertisedAddress != null);
            started?.Invoke();
            var result = await pending.ConfigureAwait(false);
            attempt.Token.ThrowIfCancellationRequested();
            if (!Store.IsProfileCurrentAt(profile.Id, revision) || Store.IsRemoved(device) || Store.IsRemoved(result.Device)
                || AndroidConnectionManager.IsAmbiguous(result.Device, result.Devices)
                || Store.FindProfile(device)?.ManuallyDisconnected != false)
                return false;
            attempt.Token.ThrowIfCancellationRequested();
            if (!await Discovery.PublishReconnectAsync(result, discoveryRevision,
                current => !attempt.IsCancellationRequested && Connections.AcceptRecovery(current, profile.Id, revision),
                attempt.Token).ConfigureAwait(false))
                return false;
            ClearOfflineHint(profile.Id);
            await ProbeOutputsIfConnectedAsync([result.Device], token: attempt.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (IOException ex) when (AndroidError.TryGetCode(ex, out _)) { if (!attempt.IsCancellationRequested) RecordWirelessFailure(profile, revision, ex); return false; }
        catch (Exception ex) { ExceptionDiagnostics.Record("NativePhone.WirelessRecovery", new IOException(ex.GetType().Name)); return false; }
        finally { lock (recovering) recovering.Remove(key); Notify(); }
    }

    internal void CancelRecovery(AndroidDevice device)
    {
        adbDiscovery.CancelReconnect(device);
        string key = AndroidDeviceIdentity.Key(device);
        lock (recovering)
        {
            if (recovering.TryGetValue(key, out var active)) active.Cancel();
        }
    }

    internal async Task<AndroidDevice?> ResolveOnlineDeviceAsync(AndroidDevice device, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (Connections.Resolve(device) is { } cached) return cached;
        if (device.IsApp || Store.FindProfile(device) is { ConnectionPolicy: AndroidConnectionPolicy.AppOnly } or { AdbBindingRevoked: true }) return null;
        using (var scan = CancellationTokenSource.CreateLinkedTokenSource(token, cancel))
        {
            scan.CancelAfter(TimeSpan.FromSeconds(5));
            try { await Discovery.ReadAsync(scan.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested && !token.IsCancellationRequested)
            { return Connections.Resolve(device); }
            catch (Exception ex) when (ex is IOException or SocketException)
            {
                if (Connections.Resolve(device) is { } published) return published;
                throw;
            }
        }
        cancel.ThrowIfCancellationRequested();
        var devices = Discovery.CurrentDevices;
        if (Connections.Resolve(device) is { } online) return online;
        if (devices != null) await RecoverMissingWirelessAsync(device, devices, cancel).ConfigureAwait(false);
        return Connections.Resolve(device);
    }

    internal async Task<AndroidDevice> ResolveOperationDeviceAsync(AndroidDevice device, AndroidErrorCode offlineCode, CancellationToken cancel = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancel);
        var initial = Connections.Get(device);
        if (initial.State is AndroidManagedConnectionState.Removed or AndroidManagedConnectionState.ManuallyDisconnected
            or AndroidManagedConnectionState.IdentityConflict)
            throw ConnectionError(initial.State, offlineCode);
        var online = await ResolveOnlineDeviceAsync(device, linked.Token).ConfigureAwait(false);
        var live = Connections.ForFeature(online, PhoneFeature.VirtualDisplay);
        linked.Token.ThrowIfCancellationRequested();
        if (live == null) throw ConnectionError(Connections.Get(device).State, offlineCode);
        if (!Connections.IsCurrent(live)) throw ConnectionError(Connections.Get(live).State, offlineCode);
        return live;
    }

    private static IOException ConnectionError(AndroidManagedConnectionState state, AndroidErrorCode offlineCode) =>
        state == AndroidManagedConnectionState.Removed
            ? AndroidError.WithCode(new IOException("This phone was removed."), AndroidErrorCode.PhoneRemovedAddFirst)
            : AndroidError.WithCode(new IOException("Device is offline or unverified."), offlineCode);

    internal async Task ProbeOutputsIfConnectedAsync(IEnumerable<AndroidDevice>? devices, bool force = false, CancellationToken token = default)
    {
        if (devices == null) return;
        long now = Environment.TickCount64;
        foreach (var device in devices.Select(d => Connections.ForFeature(d, PhoneFeature.Outputs)).OfType<AndroidDevice>().DistinctBy(AndroidDeviceIdentity.Key))
        {
            if (device.State != "device" || !Operations.CanListOutputs(device)
                || string.Equals(device.Serial, "offline-fixture", StringComparison.Ordinal)) continue;
            lock (probeTimestamps)
            {
                if (!force && probeTimestamps.TryGetValue(device.Serial, out long last) && now - last < 3000) continue;
                probeTimestamps[device.Serial] = now;
            }
            try
            {
                using var read = CancellationTokenSource.CreateLinkedTokenSource(this.token, token, Connections.OperationToken(device));
                var outputs = await Operations.OutputsAsync(device, read.Token).ConfigureAwait(false);
                PublishObservedOutputs(device, outputs);
            }
            catch
            {
                lock (probeTimestamps) probeTimestamps.Remove(device.Serial);
            }
        }
    }

    internal void OnPcPlaybackDisconnected(AndroidDevice device)
    {
        if (token.IsCancellationRequested || Store.IsRemoved(device)) return;
        if (device.IsApp)
        {
            Notify();
            return;
        }
        bool MayRecover() => Store.FindProfile(device) is { ManuallyDisconnected: false, AdbBindingRevoked: false, AdbWirelessPairingRequired: false } profile
            && profile.ConnectionPolicy != AndroidConnectionPolicy.AppOnly;
        if (!MayRecover()) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (!MayRecover()) return;
                var devices = await Discovery.ReadAsync(token).ConfigureAwait(false);
                if (Connections.Get(device).Adb is { } online)
                    await ProbeOutputsIfConnectedAsync([online], token: token).ConfigureAwait(false);
                else
                    await RecoverMissingWirelessAsync(device, devices, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { ExceptionDiagnostics.Record("NativePhone.PlaybackRecover", ex); }
        });
    }

    internal async Task DiscoverAndConnectAsync(string address, CancellationToken cancel, AndroidSavedConnection? saved = null,
        IReadOnlySet<string>? knownPairingAddresses = null)
    {
        long revision = Connections.Revision;
        long scan = Discovery.Revision;
        AndroidConnectionResult result;
        try
        {
            result = saved == null ? await adbDiscovery.ConnectAsync(address, cancel, knownPairingAddresses).ConfigureAwait(false)
                : await adbDiscovery.ReconnectAsync(saved.Device, saved.Address, cancel, advertised: true).ConfigureAwait(false);
        }
        catch (IOException ex) when (saved != null && AndroidError.TryGetCode(ex, out _))
        {
            if (!cancel.IsCancellationRequested && Store.FindProfile(saved.Device) is { } profile) RecordWirelessFailure(profile, revision, ex);
            throw;
        }
        await AcceptAsync(result, revision, scan, cancel).ConfigureAwait(false);
    }

    internal async Task RestoreUsbAsync(AndroidDevice chosen, CancellationToken cancel)
    {
        long revision = Connections.Revision;
        var devices = await Discovery.ReadAsync(cancel).ConfigureAwait(false);
        var live = devices.FirstOrDefault(d => d.State == "device" && !d.IsWifi && AndroidDeviceIdentity.Matches(chosen, d)
            && !AndroidConnectionManager.IsAmbiguous(d, devices) && Connections.Get(d).Adb == null);
        cancel.ThrowIfCancellationRequested();
        if (live == null) throw AndroidError.WithCode(new IOException("USB device is unavailable."), AndroidErrorCode.UsbReconnectHint);
        await AcceptAsync(new(live, devices), revision, Discovery.RevisionOf(devices), cancel, restoreAdbBinding: true).ConfigureAwait(false);
    }

    internal readonly record struct PairingRequest(long Management, long Selection, string? RepairId);
    internal PairingRequest CapturePairing(string? repairId = null) => new(Connections.Revision, Store.SelectionRevision, repairId);

    // Only the active handshake and connection claim a phone. An idle QR scan must not block recovery.
    private sealed class PairingClaim(string host, string? repairId, string? guid)
    {
        internal bool Matches(AndroidPhoneProfile profile, string? hint)
        {
            if (profile.Id == repairId) return true;
            if (profile.LastDevice is not { IsApp: false } device) return false;
            if (guid != null && device.HardwareId is { Length: > 0 } hardware &&
                AndroidWirelessConnection.MatchesGuid(guid + "." + AndroidWirelessConnection.ConnectType, "adb-" + hardware)) return true;
            return SameHost(hint) || SameHost(profile.LastWirelessAddress) || SameHost(device.Serial);
        }

        private bool SameHost(string? value) => value != null && AndroidWirelessConnection.NormalizeEndpoint(value) is { } endpoint
            && AndroidWirelessConnection.Host(endpoint) == host;
    }
    private readonly HashSet<PairingClaim> pairingClaims = [];

    internal Task PairAsync(PairingRequest request, string address, string code, IReadOnlySet<string> connects, bool verified,
        Action<AndroidPairingResult?> progress, CancellationToken cancel) =>
        PairAndConnectAsync(request, starting =>
        {
            starting(AndroidWirelessConnection.ValidateAddress(address));
            return adbDiscovery.PairCodeAsync(address, code, cancel, connects, verified);
        }, progress, cancel);

    internal Task PairAsync(PairingRequest request, AndroidQrPairing qr, Action<AndroidPairingResult?> progress, CancellationToken cancel) =>
        PairAndConnectAsync(request, starting => adbDiscovery.PairQrAsync(qr, starting, cancel), progress, cancel);

    internal Task RetryPairConnectionAsync(PairingRequest request, AndroidPairingResult result, CancellationToken cancel,
        string? connectionAddress = null) =>
        PairAndConnectAsync(request, _ => Task.FromResult(result), _ => { }, cancel, connectionAddress);

    private async Task PairAndConnectAsync(PairingRequest request, Func<Action<string>, Task<AndroidPairingResult>> pair,
        Action<AndroidPairingResult?> progress, CancellationToken cancel, string? connectionAddress = null)
    {
        PairingClaim? claim = null;
        bool Current() => !cancel.IsCancellationRequested && !token.IsCancellationRequested &&
            Store.SelectionRevision == request.Selection && Connections.Revision == request.Management;
        void Claim(string address, string? guid)
        {
            if (!Current()) throw new OperationCanceledException(cancel);
            var next = new PairingClaim(AndroidWirelessConnection.Host(address), request.RepairId, guid);
            var profiles = Store.Profiles;
            lock (recovering)
            {
                if (claim != null) pairingClaims.Remove(claim);
                pairingClaims.Add(claim = next);
                foreach (var profile in profiles)
                    if (next.Matches(profile, null) && profile.LastDevice is { } saved &&
                        recovering.TryGetValue(AndroidDeviceIdentity.Key(saved), out var active)) active.Cancel();
            }
        }
        try
        {
            var paired = await pair(address => { Claim(address, null); progress(null); }).ConfigureAwait(false);
            Claim(paired.Address, paired.Guid);
            progress(paired);
            long scan = Discovery.Revision;
            AndroidConnectionResult result;
            if (connectionAddress == null)
                result = await adbDiscovery.FinishPairingAsync(paired, cancel, Store.Profiles).ConfigureAwait(false);
            else
            {
                string endpoint = AndroidWirelessConnection.ValidateAddress(connectionAddress);
                if (AndroidWirelessConnection.Host(endpoint) != AndroidWirelessConnection.Host(paired.Address))
                    throw AndroidError.WithCode(new IOException("Wrong pairing host."), AndroidErrorCode.WifiIdentityConflict);
                result = await adbDiscovery.ConnectAsync(endpoint, cancel, new HashSet<string> { paired.Address }).ConfigureAwait(false);
                AndroidWirelessConnection.CheckPairedIdentity(paired, result.Device);
            }
            if (!Current()) throw new OperationCanceledException(cancel);
            var profile = Store.FindProfile(result.Device);
            if (profile?.ConnectionPolicy == AndroidConnectionPolicy.AppOnly)
                throw new IOException(L10n.T("Phone.ConnectionMode") + " · " + L10n.T("Phone.AppOnly"));
            if (request.RepairId != null && profile?.Id != request.RepairId)
                throw AndroidError.WithCode(new IOException("The selected phone does not match."), AndroidErrorCode.WifiIdentityConflict);
            await AcceptAsync(result, request.Management, scan, cancel, restoreAdbBinding: true, stillRequested: Current).ConfigureAwait(false);
        }
        finally
        {
            if (claim != null) lock (recovering) pairingClaims.Remove(claim);
        }
    }

    internal async Task ReconnectAsync(AndroidDevice device)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        await ReconnectSelectedDeviceAsync(deadline.Token).ConfigureAwait(false);
    }

    private readonly HashSet<string> connecting = new(StringComparer.Ordinal);

    internal string? PendingConnection(AndroidPhoneProfile profile)
    {
        lock (connecting) if (connecting.Contains(profile.Id)) return "Phone.ChannelConnecting";
        if (profile.LastDevice != null)
            lock (recovering) if (recovering.ContainsKey(AndroidDeviceIdentity.Key(profile.LastDevice))) return "Phone.ChannelRecovering";
        return appTransport.IsDialing(profile.Id) ? "Phone.ChannelRecovering" : null;
    }

    internal async Task<IReadOnlyList<AndroidDevice>> ReconnectSelectedDeviceAsync(CancellationToken cancel)
    {
        var selected = Store.Profile;
        lock (connecting) if (!connecting.Add(selected.Id)) throw new SrapException("busy");
        Notify();
        try { return await ReconnectProfileAsync(selected, cancel).ConfigureAwait(false); }
        finally { lock (connecting) connecting.Remove(selected.Id); Notify(); }
    }

    private async Task<IReadOnlyList<AndroidDevice>> ReconnectProfileAsync(AndroidPhoneProfile selected, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (selected.LastDevice == null) return [];
        if (selected.ManuallyDisconnected) Connections.SetDisconnected(selected.LastDevice, false);
        if (Store.Profile.Id != selected.Id) throw new OperationCanceledException(cancel);
        selected = Store.Profile;
        bool allowApp = selected.ConnectionPolicy != AndroidConnectionPolicy.AdbOnly &&
            selected.AppPublicKeySha256 != null && !selected.AppTrustRevoked;
        if (selected.ConnectionPolicy == AndroidConnectionPolicy.AppOnly || selected.LastDevice?.IsApp == true || selected.AdbBindingRevoked)
        {
            if (!allowApp) throw new SrapException("not_paired");
            return [await appTransport.ReconnectAsync(selected, cancel).ConfigureAwait(false)];
        }
        IReadOnlyList<AndroidDevice> devices;
        Exception? adbFailure = null;
        try { devices = await RefreshSelectedDeviceAsync(selected, Connections.Revision, cancel).ConfigureAwait(false); }
        catch (Exception ex) when (allowApp && ex is IOException or SocketException) { adbFailure = ex; devices = []; }
        cancel.ThrowIfCancellationRequested();
        if (Store.Profile.Id != selected.Id) throw new OperationCanceledException(cancel);
        if (allowApp && Connections.Get(selected.LastDevice).App == null)
        {
            try { await appTransport.ReconnectAsync(selected, cancel).ConfigureAwait(false); }
            catch (IOException) when (Connections.Get(selected.LastDevice).Adb != null) { }
        }
        var current = Store.Profile;
        if (current.Id != selected.Id) throw new OperationCanceledException(cancel);
        if (Connections.Resolve(current.LastDevice) == null)
        {
            if (adbFailure != null && AndroidError.TryGetCode(adbFailure, out _)) throw adbFailure;
            throw AndroidError.WithCode(new IOException("Device not found."), AndroidErrorCode.ReconnectNoDeviceFound);
        }
        return devices;
    }

    internal Task<IReadOnlyList<AndroidDevice>> RefreshSelectedDeviceAsync(CancellationToken cancel) =>
        Store.Profile.LastDevice?.IsApp == true || Store.Profile.AdbBindingRevoked || Store.Profile.ConnectionPolicy == AndroidConnectionPolicy.AppOnly ? ReconnectSelectedDeviceAsync(cancel) :
            RefreshSelectedDeviceAsync(Store.Profile, Connections.Revision, cancel);

    private async Task<IReadOnlyList<AndroidDevice>> RefreshSelectedDeviceAsync(AndroidPhoneProfile selected, long revision, CancellationToken cancel)
    {
        if (selected.LastDevice is not { } saved)
            return await Discovery.ReadAsync(cancel).ConfigureAwait(false);

        bool StillSelected() => Store.Profile is { AdbBindingRevoked: false } current &&
            current.Id == selected.Id && current.ConnectionPolicy != AndroidConnectionPolicy.AppOnly && Store.IsProfileCurrentAt(selected.Id, revision);
        await refreshGate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (!StillSelected()) return Discovery.Devices ?? [];
            IReadOnlyList<AndroidDevice> devices;
            long discoveryRevision = Discovery.Revision;
            try
            {
                devices = await Discovery.ReadAsync(cancel).ConfigureAwait(false);
                discoveryRevision = Discovery.RevisionOf(devices);
            }
            catch (Exception ex) when (ex is IOException or SocketException) { devices = []; }
            cancel.ThrowIfCancellationRequested();
            if (!StillSelected()) return devices;

            AndroidConnectionResult result;
            var ready = AndroidDeviceIdentity.FindOnlineDevice(saved, devices);
            if (ready is { IsWifi: false } && (!saved.IsWifi || AndroidDeviceIdentity.SamePhysicalDevice(saved, ready)))
            {
                result = await adbDiscovery.EnrichReadyResultAsync(new(ready, devices), !HasActivePlaybackConnections, cancel).ConfigureAwait(false);
            }
            else if (selected.WirelessReconnectTarget(discoverFromUsb: true) is { } target)
            {
                try
                {
                    result = await adbDiscovery.ReconnectAsync(target, selected.LastWirelessAddress, cancel, devices,
                        retryMissingIdentity: !HasActivePlaybackConnections).ConfigureAwait(false);
                }
                catch (IOException ex) when (AndroidError.TryGetCode(ex, out _))
                {
                    if (!cancel.IsCancellationRequested && StillSelected()) RecordWirelessFailure(selected, revision, ex);
                    throw;
                }
            }
            else return devices;
            cancel.ThrowIfCancellationRequested();
            if (!StillSelected()) return Discovery.Devices ?? devices;

            if (!await Discovery.PublishReconnectAsync(result, discoveryRevision,
                current => !cancel.IsCancellationRequested && Connections.Admit(current, revision, selected.Id, requireCurrent: true), cancel).ConfigureAwait(false))
                throw AndroidError.WithCode(new IOException("Device identity could not be verified."),
                    Connections.Get(saved).State == AndroidManagedConnectionState.IdentityConflict
                        ? AndroidErrorCode.WifiIdentityConflict : AndroidErrorCode.ReconnectNoDeviceFound);
            ClearOfflineHint(selected.Id);
            _ = ProbeOutputsIfConnectedAsync([result.Device], force: true, token: token);
            return Discovery.Devices ?? result.Devices;
        }
        finally
        {
            refreshGate.Release();
            Notify();
        }
    }

    private async Task AcceptAsync(AndroidConnectionResult result, long revision, long scan, CancellationToken cancel, bool restoreAdbBinding = false,
        Func<bool>? stillRequested = null)
    {
        // A track-devices notification can overtake a manual connection just as it can a reconnect.
        token.ThrowIfCancellationRequested();
        if (!await Discovery.PublishReconnectAsync(result, scan, current =>
            !token.IsCancellationRequested && !cancel.IsCancellationRequested &&
            Connections.Admit(current, revision, requireCurrent: true, restoreAdbBinding: restoreAdbBinding,
                stillRequested: () => !cancel.IsCancellationRequested && !token.IsCancellationRequested && stillRequested?.Invoke() != false), cancel).ConfigureAwait(false))
            throw AndroidError.WithCode(new IOException("The connection changed while this request was running."), AndroidErrorCode.ReconnectNoDeviceFound);
        _ = ProbeOutputsIfConnectedAsync([result.Device], force: true, token: token);
        Notify();
    }

    private List<AndroidDevice> CurrentAdbAliases(string profileId) =>
        (Discovery.CurrentDevices ?? []).Where(d => !d.IsApp && Connections.IsCurrent(d)
            && Store.FindProfile(d)?.Id == profileId).ToList();

    private async Task FinishRetirementAsync(IReadOnlyList<AndroidDevice> aliases)
    {
        try { await adbDiscovery.DisconnectOwnedWifiAsync(aliases).ConfigureAwait(false); }
        finally
        {
            Connections.CompleteRetirement(aliases);
            Notify();
        }
    }

    internal async Task<bool> DisconnectAsync(AndroidDevice device, bool unpair)
    {
        var channels = Connections.Get(device);
        if (channels.Profile is not { LastDevice: { } saved } profile) throw new SrapException("stale_session");
        var aliases = CurrentAdbAliases(profile.Id);
        aliases.Add(saved);
        if (channels.App != null) aliases.Add(channels.App);
        bool confirmed = unpair && await ForgetPeerAsync(channels.App).ConfigureAwait(false);
        Connections.BeginRetirement(aliases);
        try
        {
            Connections.SetDisconnected(saved, true);
            foreach (var alias in aliases) CancelRecovery(alias);
            if (unpair)
            {
                if (profile.AppPublicKeySha256 is { } pin) appTransport.RevokeTrust(profile.Id, pin);
                if (!saved.IsApp) Connections.SetAdbBindingRevoked(profile.Id, true);
            }
            appTransport.Close(profile.Id);
            await CleanupManagedPhoneAsync(aliases, removed: false).ConfigureAwait(false);
            await Store.FlushAsync().ConfigureAwait(false);
            if (unpair && channels.Adb != null)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                await adbDiscovery.UnpairAsync(channels.Adb, deadline.Token).ConfigureAwait(false);
            }
        }
        finally { await FinishRetirementAsync(aliases).ConfigureAwait(false); }
        return confirmed;
    }

    private async Task<bool> ForgetPeerAsync(AndroidDevice? device)
    {
        if (device == null || appTransport.Session(device) is not { } session ||
            session.Capabilities.Entries.GetValueOrDefault("trust.forgetSelf") is not { State: "available", Scope: "current_peer" }) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, session.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var reply = await session.RequestAsync("trust.forgetSelf", "trust.forgetSelf", new(), deadline.Token).ConfigureAwait(false);
            return reply.TryGetProperty("forgotten", out var forgotten) && forgotten.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
        { return false; }
    }

    internal async Task<bool> UnlinkAppAsync(string id, string pin)
    {
        var profile = Store.Profiles.FirstOrDefault(p => p.Id == id && p.AppPublicKeySha256 == pin)
            ?? throw new SrapException("stale_session");
        bool confirmed = await ForgetPeerAsync(appTransport.Resolve(profile)).ConfigureAwait(false);
        Connections.SelectAppTransport(id, pin, null);
        return confirmed;
    }

    internal async Task DetachAppAsync(string id, string pin)
    {
        var detached = Connections.DetachAppAlias(id, pin);
        QueueSourceReconciliation();
        ScheduleAdbToolsReconciliation();
        UpdatePlaybackConnections();
        await Store.FlushAsync().ConfigureAwait(false);
        Notify();
        if (detached != null)
        {
            _ = Task.Run(async () =>
            {
                try { await appTransport.ReconnectAsync(detached, token).ConfigureAwait(false); }
                catch { }
            }, CancellationToken.None);
        }
    }

    internal void SetPolicy(string id, AndroidConnectionPolicy mode)
    {
        Connections.SetConnectionPolicy(id, mode);
        if (mode == AndroidConnectionPolicy.AppOnly && Store.Profiles.FirstOrDefault(p => p.Id == id)?.LastDevice is { } saved)
            CancelRecovery(saved);
        QueueSourceReconciliation();
        ScheduleAdbToolsReconciliation();
        UpdatePlaybackConnections();
        Notify();
    }

    internal async Task UnlinkAdbAsync(string id)
    {
        var profile = Store.Profiles.FirstOrDefault(p => p.Id == id);
        if (profile?.LastDevice is not { IsApp: false } saved) return;
        var live = Connections.Get(saved).Adb;
        var aliases = CurrentAdbAliases(id);
        Connections.SetAdbBindingRevoked(id, true);
        CancelRecovery(saved);
        if (live != null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            try { await adbDiscovery.UnpairAsync(live, deadline.Token).ConfigureAwait(false); }
            finally { await adbDiscovery.DisconnectOwnedWifiAsync(aliases).ConfigureAwait(false); }
        }
        await Store.FlushAsync().ConfigureAwait(false);
    }

    internal async Task RemovePhoneAsync(string profileId)
    {
        IReadOnlyList<AndroidDevice> aliases;
        lock (operationsGate)
        {
            if (!Connections.Remove(profileId, out aliases)) return;
        }
        foreach (var alias in aliases) CancelRecovery(alias);
        Notify();
        try
        {
            await Task.WhenAll(CleanupManagedPhoneAsync(aliases, removed: true),
                ForgetDeviceToolsAsync(profileId, aliases)).ConfigureAwait(false);
        }
        finally { await FinishRetirementAsync(aliases).ConfigureAwait(false); }
        await Store.FlushAsync().ConfigureAwait(false);
    }

    private Task ForgetDeviceToolsAsync(string profileId, IReadOnlyList<AndroidDevice> aliases)
    {
        var cleanup = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!owner.PostContinuation(() =>
        {
            try
            {
                ClearQueuedTransfers(profileId);
                var transfer = activeTransferDevices.Remove(profileId, out var active) ? active.Completion : Task.CompletedTask;
                transfers?.Cancel(profileId);
                var preferences = aliases.Any(device => !device.IsApp) ? Clipboard.ForgetDevicesAsync(aliases) : Task.CompletedTask;
                cleanup.TrySetResult(Task.WhenAll(transfer, preferences));
            }
            catch (Exception error) { cleanup.TrySetException(error); }
        })) cleanup.TrySetException(new ObjectDisposedException(nameof(PhonePreview)));
        return cleanup.Task.Unwrap();
    }

    private async Task CleanupManagedPhoneAsync(IReadOnlyList<AndroidDevice> aliases, bool removed)
    {
        foreach (var alias in aliases.DistinctBy(AndroidDeviceIdentity.Key))
        {

            await Task.WhenAll(
                LocalAppOutputMirrors.PhoneRemovedAsync(alias),
                Sources.RemovePhoneAsync(alias),
                Displays.CloseDeviceAsync(alias),
                Pc.StopPhoneAsync(alias),
                tryGetAirPlay?.Invoke()?.Source?.PhoneRemovedAsync(alias) ?? Task.CompletedTask,
                tryGetBluetooth?.Invoke()?.PhoneRemovedAsync(alias) ?? Task.CompletedTask,
                PcRoutingApi.Phones?.Windows?.PhoneRemovedAsync(alias) ?? Task.CompletedTask
            ).ConfigureAwait(false);
        }
        if (removed)
            foreach (var alias in aliases.DistinctBy(AndroidDeviceIdentity.Key))
            {
                Settings.RetireExternalPhone(alias, true);
                Settings.ForgetPhoneRoutes(alias);
                await Catalog.ForgetAsync(alias).ConfigureAwait(false);
            }
        await Settings.FlushAsync().ConfigureAwait(false);
    }

    internal AndroidPhonePcmPlayer CreatePhonePcmPlayer(AndroidPcmSource pcm, string endpoint, CancellationToken cancel)
    {
        if (!AndroidOutputIdentity.TryParseDeviceId(endpoint, out string phoneKey, out string sink))
            throw AndroidError.WithCode(new IOException("Invalid device output."), AndroidErrorCode.InvalidPhoneOutputDevice);

        var device = Connections.ForFeature(Connections.ResolveKey(phoneKey), PhoneFeature.Playback)
            ?? throw AndroidError.WithCode(new IOException("Device is offline."), AndroidErrorCode.PhoneOffline);
        var profile = Store.FindProfile(device);
        if (device.IsApp && profile != null && SystemStream(profile.Id)?.Device.IsApp == true)
            throw new IOException(L10n.T("Phone.SystemBusy"));
        var sinks = profile?.OutputSinks is { Count: > 0 } configured
            ? AndroidOutputSink.NormalizeList(configured)
            : [AndroidOutputSink.DefaultSpeaker];
        bool valid = string.Equals(sink, AndroidOutputSink.Current.Key, StringComparison.OrdinalIgnoreCase)
            || sinks.Any(s => string.Equals(s.Key, sink, StringComparison.OrdinalIgnoreCase));
        if (!valid)
            throw AndroidError.WithCode(new IOException("Selected device output is disconnected."), AndroidErrorCode.SelectedPhoneOutputDisconnected);

        cancel.ThrowIfCancellationRequested();
        return Operations.CreatePlayback(device, pcm, sink, cancel,
            PublishObservedOutputs,
            Connections.OperationToken(device));
    }

    internal AndroidDevice? SelectedAdb(AndroidDevice device)
    {
        if (device.IsApp || Store.FindProfile(device)?.LastDevice is not { } saved ||
            Connections.Get(saved).Adb is not { } online || !Connections.IsCurrent(online)) return null;
        return online;
    }

    internal bool IsSelectedAdbAttachment(AndroidDevice device) =>
        SelectedAdb(device) is { } selected && AndroidDeviceIdentity.SameTransport(selected, device) && Connections.IsCurrent(device);

    private void ScheduleAdbToolsReconciliation()
    {
        if (ActiveClipboard == null && transfers == null) return;
        owner.TryPost(() =>
        {
            if (Volatile.Read(ref closed) != 0) return;
            ActiveClipboard?.Reconcile();
            if (activeTransferDevices.Count == 0) return;
            foreach (var (profile, transfer) in activeTransferDevices.ToArray())
            {
                if (IsSelectedAdbAttachment(transfer.Device)) continue;
                ClearQueuedTransfers(profile);
                transfers?.Cancel(profile);
            }
        });
    }

    internal int QueuedTransferCount(string profileId) => pendingTransfers.GetValueOrDefault(profileId)?.Count ?? 0;
    internal void ClearQueuedTransfers(string profileId) => pendingTransfers.Remove(profileId);

    // Enqueue and advance on the host owner. A closed view does not own accepted transfers.
    internal bool EnqueueTransfer(AndroidDevice device, string profileId, string[] paths, string destination, string? remoteFolder)
    {
        if (!IsSelectedAdbAttachment(device) || paths.Length == 0 || Connections.Get(device).Profile?.Id != profileId || Operations.FileRoot(device) == null ||
            remoteFolder == null && !Operations.CanWriteFiles(device)) return false;
        if (Transfers.Get(profileId)?.Phase != AndroidFilePhase.Running && QueuedTransferCount(profileId) == 0)
            return StartTransfer(device, paths, destination, remoteFolder);
        if (!pendingTransfers.TryGetValue(profileId, out var queue)) pendingTransfers.Add(profileId, queue = new());
        queue.Enqueue((paths, destination, remoteFolder, Connections.OperationToken(device)));
        return true;
    }

    private void OnTransferChanged(string profileId)
    {
        var phase = Transfers.Get(profileId)?.Phase;
        if (phase != AndroidFilePhase.Running)
            owner.PostContinuation(() =>
            {
                if (closed != 0) return;
                if (Transfers.Get(profileId)?.Phase != AndroidFilePhase.Running) activeTransferDevices.Remove(profileId);
                if (!pendingTransfers.TryGetValue(profileId, out var queue)) return;
                if (phase == AndroidFilePhase.Cancelled) { ClearQueuedTransfers(profileId); return; }
                if (Transfers.Get(profileId)?.Phase == AndroidFilePhase.Running) return;
                var last = Store.Profiles.FirstOrDefault(p => p.Id == profileId)?.LastDevice;
                var current = last == null ? null : Connections.Get(last);
                var next = queue.Dequeue();
                if (queue.Count == 0) ClearQueuedTransfers(profileId);
                if (next.Attachment.IsCancellationRequested || current?.Adb is not { } device || current.Profile?.Id != profileId ||
                    !StartTransfer(device, next.Paths, next.Destination, next.PullFrom))
                {
                    ClearQueuedTransfers(profileId);
                    Error = L10n.T("Tray.AudioActionFailed");
                    Notify();
                }
            });
        Notify();
    }

    internal bool StartTransfer(AndroidDevice device, IReadOnlyList<string> paths, string destination, string? remoteFolder)
    {
        if (!IsSelectedAdbAttachment(device)) return false;
        var current = Connections.Get(device);
        if (current.Profile == null || current.Adb is not { } confirmed || !AndroidDeviceIdentity.SameTransport(device, confirmed)
            || Operations.FileRoot(confirmed) == null ||
            remoteFolder == null && !Operations.CanWriteFiles(confirmed)) return false;
        try
        {
            bool accepted = Transfers.TryStart(current.Profile.Id, Operations.OpenFiles(confirmed), paths, destination, remoteFolder,
                () => IsSelectedAdbAttachment(confirmed), Connections.OperationToken(confirmed), out var completion);
            if (accepted) activeTransferDevices[current.Profile.Id] = (confirmed, completion);
            return accepted;
        }
        catch (SrapException) { return false; }
    }

    internal Task<AndroidApp> ResolveAdbAppAsync(AndroidDevice device, AndroidApp app) =>
        Connections.ResolveDisplayAppAsync(device, app,
            (selected, package, ct) => Operations.AppsAsync(selected, ct, [package]), token);

    internal Task OpenDisplayAsync(AndroidDevice device, AndroidApp app, int x, int y) =>
        app.IsDeviceAudio ? ShowMirrorAsync(device, x, y, token) : OpenAdbDisplayAsync(device, app, x, y, token);

    private async Task OpenAdbDisplayAsync(AndroidDevice device, AndroidApp app, int x, int y, CancellationToken cancel)
    {
        if (device.IsApp) throw new SrapException("unsupported");
        if (app.IsDeviceAudio)
            app = app with { Name = Store.GetDisplayName(device) };
        var resolved = await ResolveOperationDeviceAsync(device, AndroidErrorCode.DisplayPhoneNotConnected, cancel).ConfigureAwait(false);
        if (!AndroidConnectionManager.IsRequestedAdbDisplayAttachment(device, resolved)) throw new SrapException("stale_session");
        device = resolved;
        app = await ResolveAdbAppAsync(device, app).ConfigureAwait(false);

        var (clampedX, clampedY) = ClampWindowOriginToWorkArea(x, y);
        IVirtualDisplayClient display;
        lock (operationsGate)
        {
            if (!Connections.IsCurrent(device))
                throw ConnectionError(Connections.Get(device).State, AndroidErrorCode.DisplayPhoneNotConnected);
        }
        if (app.IsDeviceAudio && Connections.BoundAppForAudio(device) is { } boundApp && appTransport.Session(boundApp) is { } boundSession)
        {
            try { await boundSession.CloseScreenAsync(cancel).ConfigureAwait(false); }
            catch (Exception error) when (!cancel.IsCancellationRequested)
            {
                // CloseScreenAsync reports remote stop errors after the local viewer has released its resources.
                ExceptionDiagnostics.Record("NativePhone.CloseSharedScreenBeforeAdb", error);
            }
        }
        cancel.ThrowIfCancellationRequested();
        display = await Displays.OpenAsync(device, app, clampedX, clampedY, Connections.OperationToken(device)).ConfigureAwait(false);
        display.Activate();

        DisplaySessionWatch watch;
        bool created = false;
        lock (displayWatches)
        {
            if (!displayWatches.TryGetValue(display, out watch!))
            {
                watch = new DisplaySessionWatch(this, display, device, app);
                displayWatches.Add(display, watch);
                created = true;
            }
        }
        if (created) _ = WatchDisplayAsync(display, watch);
    }

    private async Task WatchDisplayAsync(IVirtualDisplayClient display, DisplaySessionWatch watch)
    {
        var interactive = display as InProcessVirtualDisplayClient;
        void InputDenied() => owner.PostContinuation(() =>
        {
            if (closed == 0 && interactive?.InputPermissionDenied == true && owner is ApplicationHost host)
                host.NotifyAndroidInputDenied();
        });
        if (interactive != null)
        {
            interactive.InputDenied += InputDenied;
            if (interactive.InputPermissionDenied) InputDenied();
        }
        try { await watch.WatchAsync().ConfigureAwait(false); }
        catch (Exception error) { ExceptionDiagnostics.Record("NativePhone.Display", error); }
        finally
        {
            if (interactive != null) interactive.InputDenied -= InputDenied;
            lock (displayWatches) displayWatches.Remove(display);
        }
    }

    internal async Task ReturnAndroidToPhoneAsync(AndroidDevice device, string package)
    {
        DisplaySessionWatch[] matching;
        lock (displayWatches)
            matching = displayWatches.Values.Where(w => w.Matches(device, package)).ToArray();
        await Task.WhenAll(matching.Select(w => w.StopReceivingAsync())).ConfigureAwait(false);
        await Displays.CloseApplicationAsync(device, package).ConfigureAwait(false);
        await Sources.RemoveApplicationAsync(device, package).ConfigureAwait(false);
    }

    private sealed class DisplaySessionWatch(PhonePreview owner, IVirtualDisplayClient client, AndroidDevice device, AndroidApp app)
    {
        private readonly object gate = new();
        private AndroidAudioSource? source;
        private Views.VirtualDisplayStatusWindow? statusWindow;
        private bool statusUpdateQueued;
        private VirtualDisplayState desired = client.State;
        private bool closed, dirty, running;
        private Task reconciliation = Task.CompletedTask;

        internal bool Matches(AndroidDevice targetDevice, string package) =>
            AndroidDeviceIdentity.Matches(device, targetDevice) && app.Package == package;
        private bool audioRestrictedNotified;

        internal async Task StopReceivingAsync()
        {
            Task pending;
            lock (gate)
            {
                closed = true;
                QueueStatusUpdateLocked();
                pending = QueueLocked();
            }
            await pending.ConfigureAwait(false);
        }

        internal async Task WatchAsync()
        {
            client.StateChanged += OnStateChanged;
            OnStateChanged(client.State);
            try { await client.Completion.ConfigureAwait(false); }
            catch (Exception error) { ExceptionDiagnostics.Record("NativePhone.DisplayClient", error); }
            finally
            {
                client.StateChanged -= OnStateChanged;
                Task pending;
                lock (gate)
                {
                    closed = true;
                    QueueStatusUpdateLocked();
                    pending = QueueLocked();
                }
                await pending.ConfigureAwait(false);
            }
        }

        private void OnStateChanged(VirtualDisplayState state)
        {
            lock (gate)
            {
                if (closed) return;
                desired = state;
                QueueStatusUpdateLocked();
                _ = QueueLocked();
            }
        }

        private void QueueStatusUpdateLocked()
        {
            if (!statusUpdateQueued) statusUpdateQueued = owner.owner.TryPost(UpdateStatusOnUi);
        }

        private void UpdateStatusOnUi()
        {
            VirtualDisplayState state;
            bool finished;
            lock (gate)
            {
                statusUpdateQueued = false;
                state = desired;
                finished = closed || Volatile.Read(ref owner.closed) != 0;
            }
            if (finished || state is not (VirtualDisplayState.OnPhone or VirtualDisplayState.Recovering or VirtualDisplayState.Missing))
            {
                CloseStatusOnUi();
                return;
            }
            if (client.WindowHandle == 0) return;
            if (statusWindow == null || statusWindow.IsDisposed)
                statusWindow = new Views.VirtualDisplayStatusWindow(client, owner.config, owner.owner);
            statusWindow.UpdateState(state);
        }

        internal void CloseStatusOnUi()
        {
            statusWindow?.Dispose();
            statusWindow = null;
        }

        private Task QueueLocked()
        {
            dirty = true;
            if (!running)
            {
                running = true;
                reconciliation = Task.Run(ReconcileAsync);
            }
            return reconciliation;
        }

        private async Task ReconcileAsync()
        {
            try
            {
                while (true)
                {
                    bool receive;
                    AndroidAudioSource? current;
                    lock (gate)
                    {
                        if (!dirty) { running = false; return; }
                        dirty = false;
                        receive = !closed && desired is VirtualDisplayState.Active or VirtualDisplayState.Starting or VirtualDisplayState.Unknown;
                        current = source;
                    }
                    try
                    {
                        if (!receive && current != null)
                        {
                            lock (gate) { if (ReferenceEquals(source, current)) source = null; }
                            await owner.Sources.ReleaseDisplayAudioAsync(current, app.Package).ConfigureAwait(false);
                        }
                        else if (receive && current == null)
                        {
                            var live = await owner.ResolveOperationDeviceAsync(device, AndroidErrorCode.PhoneOffline, owner.token).ConfigureAwait(false);
                            if (!AndroidConnectionManager.IsRequestedAdbDisplayAttachment(device, live)) throw new SrapException("stale_session");
                            AndroidAudioSource? added;
                            try
                            {
                                added = owner.Connections.ForFeature(live, PhoneFeature.Capture, app.Package)?.IsApp == true
                                    ? await owner.TryStartCooperativeAppCaptureAsync(live, app, displayOwned: true, owner.token).ConfigureAwait(false)
                                    : null;
                                added ??= await owner.Sources.AddAsync(live, app, keepPhoneAudio: false, displayOwned: true).ConfigureAwait(false);
                            }
                            catch (Exception adbError) when (AndroidError.TryGetCode(adbError, out var code) && code == AndroidErrorCode.AudioCapturePermissionDenied)
                            {
                                added = await owner.TryStartCooperativeAppCaptureAsync(live, app, displayOwned: true, owner.token).ConfigureAwait(false);
                                if (added == null)
                                {
                                    bool hasBoundApp = owner.Connections.BoundAppForAudio(live) != null;
                                    AndroidCompatibilityLog.Record(live, "audio", hasBoundApp ? "cooperative_app_suggested" : "adb_audio_restricted");
                                    if (!audioRestrictedNotified)
                                    {
                                        audioRestrictedNotified = true;
                                        owner.owner.PostContinuation(() =>
                                        {
                                            if (Volatile.Read(ref owner.closed) == 0 && owner.owner is ApplicationHost host)
                                                host.NotifyAndroidAudioRestricted(hasBoundApp);
                                        });
                                    }
                                    continue;
                                }
                            }
                            bool shouldReleaseImmediately;
                            lock (gate)
                            {
                                shouldReleaseImmediately = closed || desired is not (VirtualDisplayState.Active or VirtualDisplayState.Starting or VirtualDisplayState.Unknown);
                                if (!shouldReleaseImmediately) source = added;
                            }
                            if (shouldReleaseImmediately)
                                await owner.Sources.ReleaseDisplayAudioAsync(added, app.Package).ConfigureAwait(false);
                        }
                    }
                    catch (Exception error) when (AndroidError.TryGetCode(error, out var captureCode)
                        && captureCode is AndroidErrorCode.AudioCaptureSilenced or AndroidErrorCode.AudioCaptureUnavailable)
                    {
                        owner.owner.PostContinuation(() =>
                        {
                            if (Volatile.Read(ref owner.closed) == 0 && owner.owner is ApplicationHost host)
                                host.NotifyAndroidCaptureNotice("Phone.Err." + captureCode);
                        });
                    }
                    catch (Exception error)
                    {
                        ExceptionDiagnostics.Record("NativePhone.DisplayAudio", error);
                    }
                }
            }
            catch
            {
                lock (gate) running = false;
            }
        }
    }

    private static (int X, int Y) ClampWindowOriginToWorkArea(int screenX, int screenY)
    {
        nint monitor = MonitorFromPoint(new NativePt { X = screenX, Y = screenY }, 2 /*MONITOR_DEFAULTTONEAREST*/);
        if (monitor != 0)
        {
            var mi = new NativeMonitorInfo { CbSize = (uint)Marshal.SizeOf<NativeMonitorInfo>() };
            if (GetMonitorInfoW(monitor, ref mi))
            {
                int left = mi.RcWork.Left;
                int top = mi.RcWork.Top;
                int right = mi.RcWork.Right;
                int bottom = mi.RcWork.Bottom;
                int x = Math.Max(left, Math.Min(screenX - 210, right - 440));
                int y = Math.Max(top, Math.Min(screenY - 30, bottom - 790));
                return (Math.Max(left, x), Math.Max(top, y));
            }
        }
        return (screenX, screenY);
    }

    private void OnStoreChanged()
    {
        AndroidCompatibilityLog.Configure(Store);
        UpdateTrackingDemand();
        PcListening.Reconcile();
        Sources.SyncSmartVolume(Store.IsSmartVolumeEnabled);
        QueueSourceReconciliation();
        ScheduleAdbToolsReconciliation();
        Notify();
    }

    private void Observe()
    {
        if (token.IsCancellationRequested) return;
        try
        {
            Connections.ObserveCurrent();
            PruneDisconnectedAppMetadata();
            var cached = Discovery.CurrentDevices;
            if (cached != null)
            {
                UpdatePlaybackConnections();
                QueueSourceReconciliation();
                foreach (var profile in Store.Profiles)
                {
                    if (profile.LastDevice is { } dev)
                    {
                        var status = Connections.Get(dev);
                        if (status.Adb != null || profile.ManuallyDisconnected || profile.AdbWirelessPairingRequired
                            || profile.AdbBindingRevoked || profile.ConnectionPolicy == AndroidConnectionPolicy.AppOnly)
                            ClearOfflineHint(profile.Id);
                        if (status.Device == null && profile.OutputSinks.Count > 1)
                            Store.UpdateOutputs(dev, [AndroidOutputSink.DefaultSpeaker]);
                    }
                }
                foreach (var route in Pc.GetActiveRoutes())
                {
                    if (Connections.ResolveKey(route.PhoneKey) == null)
                        Pc.StopProcess(route.ProcessId, restorePreviousEndpoint: true);
                }
            }
        }
        catch (Exception error) { Error = TranslateError(error); }
        ScheduleAdbToolsReconciliation();
        Notify();
    }

    private void Notify()
    {
        if (Volatile.Read(ref closed) == 0) Changed?.Invoke();
    }

    private void NotifyAudioSources()
    {
        if (Volatile.Read(ref closed) != 0) return;
        AudioSourcesChanged?.Invoke();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        Store.Changed -= OnStoreChanged;
        AndroidCompatibilityLog.Detach(Store);
        Store.OutputsChanged -= OnPlaybackDevicesChanged;
        appTransport.Changed -= OnAppTransportChanged;
        appTransport.SharingRequestStateChanged -= OnSharingRequestStateChanged;
        Sources.Changed -= NotifyAudioSources;
        Sources.ResourcesRetired -= QueueSourceReconciliation;
        Sources.CaptureInterrupted -= OnPcPlaybackDisconnected;
        Sources.BeginShutdown();
        ClearAppMetadata();
        if (transfers != null) transfers.Changed -= OnTransferChanged;
        pendingTransfers.Clear();
        activeTransferDevices.Clear();
        lock (displayWatches)
            foreach (var watch in displayWatches.Values) watch.CloseStatusOnUi();
        ActiveClipboard?.Dispose();
        SetVisibleAdbProfile(null);
        StopWirelessWatch();
        lifetime.Cancel();
        Task.Run(async () =>
        {
            foreach (var stream in systemStreams.Values) stream.Stop();
            await PcListening.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(systemStreams.Values.Select(stream => stream.Ended)).ConfigureAwait(false);
            await appTransport.DisposeAsync().ConfigureAwait(false);
            if (transfers != null) await transfers.CloseAsync().ConfigureAwait(false);
            if (tracking != null) await tracking.ConfigureAwait(false);
            await WaitForSourceReconciliationAsync().ConfigureAwait(false);
            await Task.WhenAll(Displays.DisposeAsync().AsTask(), Sources.DisposeAsync().AsTask(), Pc.DisposeAsync().AsTask()).ConfigureAwait(false);
            await Store.FlushAsync().ConfigureAwait(false);
            await Settings.FlushAsync().ConfigureAwait(false);
            await adbOperations.DisposeAsync().ConfigureAwait(false);
        }).GetAwaiter().GetResult();
        lifetime.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePt { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRc { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMonitorInfo
    {
        public uint CbSize;
        public NativeRc RcMonitor, RcWork;
        public uint DwFlags;
    }

    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(NativePt pt, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(nint hMonitor, ref NativeMonitorInfo lpmi);
}

internal sealed partial class ApplicationHost
{
    internal void NotifyAndroidInputDenied() => NotifyAndroidCaptureNotice("Phone.InputPermissionDenied");

    internal void NotifyAndroidAudioRestricted(bool hasBoundApp) =>
        NotifyAndroidCaptureNotice(hasBoundApp ? "Phone.CooperativeAppAudioHint" : "Phone.Err.AudioCapturePermissionDenied");

    internal void NotifyAndroidCaptureNotice(string key)
    {
        string message = L10n.T(key);
        if (panelView?.IsVisible == true) panelView.ShowDeviceError(message);
        else if (mainView?.IsVisible == true) mainView.ShowNotice(message);
        else PublishOsd(L10n.T("Phone.AudioWindowTitle"), message, success: false);
    }

    private PhonePreview? phone;
    private AndroidAudioSettingsStore? externalAudioSettings;
    internal AndroidAudioSettingsStore ExternalAudioSettings => externalAudioSettings ??=
        new(Path.Combine(_environment.DataDirectory, "android-audio.json"));
    internal bool HasPhone => phone != null;
    internal bool HasAirPlay => airPlay != null;
    internal PhonePreview Phone
    {
        get
        {
            if (phone != null) return phone;
            var created = new PhonePreview(_environment.DataDirectory, _window, this, _config,
                _audio.ExternalAudio != null ? _audio.ExternalAudio.AcquireLocalSilenceLease : null,
                () => HasAirPlay ? AirPlay : null, ExternalAudioSettings,
                _environment.IsolatedAdbFixturePort() is { } port ? new AdbSocketClient(port) : null, () => Bluetooth);
            created.Changed += OnExternalSourcesChanged;
            created.AudioSourcesChanged += AutoRuleService.ExternalSessionsChanged;
            phone = created;
            EnsureExternalOutputTopology();
            return created;
        }
    }
    internal AirPlayPreview AirPlay
    {
        get
        {
            if (airPlay != null) return airPlay;
            var created = new AirPlayPreview(_environment.IsPackaged,
                (pcm, endpoint, cancel) => PcRoutingApi.CreatePhonePcmPlayer(pcm, endpoint, cancel),
                ExternalAudioSettings, _config, TryPost);
            created.Changed += OnExternalSourcesChanged;
            created.Changed += AutoRuleService.ExternalSessionsChanged;
            airPlay = created;
            EnsureExternalOutputTopology();
            return created;
        }
    }
    private AirPlayPreview? airPlay;

    private void OnExternalSourcesChanged()
    {
        _audio.Groups?.ExternalChanged();
        PluginUi.Snapshot("external");
        NotifyAudioVisualChanged();
    }

    private void NotifyExternalAudioChanged()
    {
        _audio.Groups?.ExternalChanged();
        PluginUi.Snapshot("external");
        NotifyAudioVisualChanged();
        AutoRuleService.ExternalSessionsChanged();
    }

    private IDisposable? externalOutputTopology;
    private void EnsureExternalOutputTopology()
    {
        if (!_resident || externalOutputTopology != null) return;
        try { externalOutputTopology = ProductAudio.WatchDevices(OnExternalOutputTopologyChanged); }
        catch (Exception error) { ExceptionDiagnostics.Record("ExternalAudio.WatchOutputs", error); }
    }

    private void OnExternalOutputTopologyChanged()
    {
        phone?.QueueSourceReconciliation(refreshRoutes: true);
        airPlay?.QueueOutputRecovery();
    }

    private void RestoreFull()
    {
        var settings = ExternalAudioSettings;
        bool hasSavedRoutes = settings.GetSavedSources().Length != 0 || settings.ExternalAudio.Any(p =>
            p.App != null && p.Resume || p.IsAirPlay && settings.AirPlayEnabled && p.Outputs.Any(AndroidOutputIdentity.IsPhoneOutput));

        string clipboardPath = Path.Combine(_environment.DataDirectory, "phone-clipboard.json");
        var preferences = File.Exists(clipboardPath) ? ClipboardPreferences.TryLoad(clipboardPath) : null;
        string phonePath = Path.Combine(_environment.DataDirectory, "android-phone.json");
        if (File.Exists(phonePath) || File.Exists(phonePath + ".bak"))
            _ = Task.Run(() =>
            {
                var visible = settings.ExternalAudio.Where(choice => choice.App != null && choice.Visible)
                    .Select(choice => choice.DeviceKey).ToHashSet(StringComparer.Ordinal);
                if (new AndroidPhoneStore(phonePath).Profiles.Any(p =>
                    p.ConnectionPolicy != AndroidConnectionPolicy.AdbOnly && p.AppPublicKeySha256 != null && !p.ManuallyDisconnected && !p.AppTrustRevoked ||
                    p.LastDevice is { IsApp: false } saved && AndroidDeviceIdentity.StableKey(saved) is { } key && visible.Contains(key)))
                    _window.TryPost(() => _ = Phone);
            });

        if (hasSavedRoutes || preferences is { Enabled.Length: > 0 } or { Archived.Length: > 0 })
        {
            var p = Phone;
            _window.TryPost(() =>
            {
                if (preferences is { Enabled.Length: > 0 } or { Archived.Length: > 0 }) p.Clipboard.Initialize(preferences);
                if (hasSavedRoutes || p.ActiveClipboard?.Enabled == true)
                {
                    p.StartTracking();
                    _ = p.RefreshInBackgroundAsync();
                }
            });
        }
        if (settings.AirPlayEnabled)
            _window.TryPost(() => _ = AirPlay.SetReceivingAsync(_config, enabled: true));
    }

    private void StopFull()
    {
        externalOutputTopology?.Dispose();
        if (phone != null)
        {
            phone.Changed -= OnExternalSourcesChanged;
            phone.AudioSourcesChanged -= AutoRuleService.ExternalSessionsChanged;
        }
        if (airPlay != null)
        {
            airPlay.Changed -= OnExternalSourcesChanged;
            airPlay.Changed -= AutoRuleService.ExternalSessionsChanged;
        }
        airPlay?.Dispose();
        phone?.Dispose();
        externalAudioSettings?.FlushAsync().GetAwaiter().GetResult();
        _audio.ExternalAudio?.Dispose();
        _audio.ExternalAudio = null;
    }

    private void FullSignal(ShellSignal signal)
    {
        if (signal.Kind == ShellSignalKind.Clipboard) phone?.ActiveClipboard?.OnClipboardChanged();
        if (signal.Kind is ShellSignalKind.Power or ShellSignalKind.Session) phone?.StartTracking();
    }
}
#endif
