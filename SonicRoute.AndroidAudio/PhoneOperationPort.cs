namespace SonicRoute.AndroidAudio;

/// <summary>Reads attachments and listens for changes without admitting them to a profile.</summary>
internal interface IPhoneTransportDiscovery
{
    Task<IReadOnlyList<AndroidDevice>> ReadAsync(CancellationToken token);
    Task TrackAsync(Action<IReadOnlyList<AndroidDevice>> changed, CancellationToken token);
}

internal sealed class AdbTransportDiscovery(AdbClient adb) : IPhoneTransportDiscovery
{
    private readonly AndroidWirelessConnection _wireless = new(adb);

    public Task<IReadOnlyList<AndroidDevice>> ReadAsync(CancellationToken token) => adb.DevicesAsync(token, deduplicate: false);
    public Task TrackAsync(Action<IReadOnlyList<AndroidDevice>> changed, CancellationToken token) => adb.TrackDevicesAsync(changed, token);
    internal Task<AndroidConnectionResult> ConnectAsync(string address, CancellationToken token, IReadOnlySet<string>? knownPairingAddresses = null) =>
        _wireless.ConnectAsync(address, token, knownPairingAddresses);
    private sealed class PendingReconnect
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly WirelessReconnectAttempt Progress = new();
        internal readonly TaskCompletionSource<AndroidConnectionResult> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Waiters;
    }

    private readonly Dictionary<(string Key, string? Proof), PendingReconnect> _reconnects = [];
    internal Action<string>? ReconnectFailure { get; init; }

    internal bool OfferWirelessAddress(AndroidDevice device, string address)
    {
        lock (_reconnects)
        {
            if (!_reconnects.TryGetValue((AndroidDeviceIdentity.Key(device), device.IdentityFingerprint), out var pending)
                || pending.Completion.Task.IsCompleted || pending.Stop.IsCancellationRequested) return false;
            pending.Progress.LatestAddress = address;
            return true;
        }
    }

    internal void CancelReconnect(AndroidDevice device)
    {
        lock (_reconnects)
            if (_reconnects.TryGetValue((AndroidDeviceIdentity.Key(device), device.IdentityFingerprint), out var pending))
                pending.Stop.Cancel();
    }

    internal async Task<AndroidConnectionResult> ReconnectAsync(AndroidDevice device, string? address, CancellationToken token,
        IReadOnlyList<AndroidDevice>? devices = null, bool retryMissingIdentity = true, bool automatic = false, bool advertised = false)
    {
        token.ThrowIfCancellationRequested();
        if (AndroidDeviceIdentity.StableKey(device) is not { } identity)
            return await _wireless.ReconnectAsync(device, address, token, devices, retryMissingIdentity).ConfigureAwait(false);

        var key = (identity, device.IdentityFingerprint);
        PendingReconnect pending;
        bool start;
        lock (_reconnects)
        {
            start = !_reconnects.TryGetValue(key, out pending!) || pending.Completion.Task.IsCompleted || pending.Stop.IsCancellationRequested;
            if (start) _reconnects[key] = pending = new();
            if (advertised && address != null) pending.Progress.LatestAddress = address;
            ++pending.Waiters;
        }
        if (start) _ = RunAsync();
        try { return await pending.Completion.Task.WaitAsync(token).ConfigureAwait(false); }
        finally
        {
            lock (_reconnects)
            {
                if (--pending.Waiters == 0)
                {
                    if (_reconnects.GetValueOrDefault(key) == pending) _reconnects.Remove(key);
                    if (!pending.Completion.Task.IsCompleted) pending.Stop.Cancel();
                }
            }
        }

        async Task RunAsync()
        {
            try
            {
                var result = await _wireless.ReconnectAsync(device, address, pending.Stop.Token, devices,
                    retryMissingIdentity, pending.Progress).ConfigureAwait(false);
                pending.Stop.Token.ThrowIfCancellationRequested();
                pending.Completion.TrySetResult(result);
            }
            catch (OperationCanceledException) { pending.Completion.TrySetCanceled(); }
            catch (Exception ex)
            {
                pending.Completion.TrySetException(ex);
                _ = pending.Completion.Task.Exception;
                if (!pending.Stop.IsCancellationRequested)
                {
                    string outcome = AndroidError.TryGetCode(ex, out var code) ? code.ToString() : ex.GetType().Name;
                    ReconnectFailure?.Invoke($"trigger={(automatic ? "auto" : "manual")} {pending.Progress.Summary} result={outcome}");
                }
            }
            finally
            {
                lock (_reconnects)
                {
                    if (_reconnects.GetValueOrDefault(key) == pending) _reconnects.Remove(key);
                    pending.Stop.Dispose();
                }
            }
        }
    }
    internal Task<AndroidPairingResult> PairCodeAsync(string address, string code, CancellationToken token,
        IReadOnlySet<string>? knownConnectAddresses = null, bool skipConnectGuard = false) =>
        _wireless.PairCodeAsync(address, code, token, knownConnectAddresses, skipConnectGuard);
    internal Task<AndroidPairingResult> PairQrAsync(AndroidQrPairing qr, Action<string> starting, CancellationToken token) =>
        _wireless.PairQrAsync(qr, starting, token);
    private AndroidMdnsService[] _lastConnectServices = [];
    private long _lastConnectSeen;
    internal Task<AndroidConnectionResult> FinishPairingAsync(AndroidPairingResult pairing, CancellationToken token,
        IReadOnlyList<AndroidPhoneProfile> profiles)
    {
        var hints = Environment.TickCount64 - Volatile.Read(ref _lastConnectSeen) < 30000
            ? Volatile.Read(ref _lastConnectServices) : [];
        return _wireless.FinishPairingAsync(pairing, token, AndroidWirelessConnection.PairedEndpointHint(pairing, profiles, hints));
    }
    internal Task<AndroidConnectionResult> EnrichReadyResultAsync(AndroidConnectionResult result, bool retryMissingIdentity, CancellationToken token) =>
        _wireless.EnrichReadyResultAsync(result, retryMissingIdentity, token);
    internal Task UnpairAsync(AndroidDevice device, CancellationToken token) => _wireless.UnpairAsync(device, token);
    // Retirement can outlive the original endpoint. Never disconnect by address
    // or interfere with a shared daemon's transport.
    internal Task DisconnectOwnedWifiAsync(IEnumerable<AndroidDevice> aliases) =>
        Task.WhenAll(aliases.Where(d => d.IsWifi && !d.IsApp && d.ConnectionTarget is { } target
                && AdbTransportTarget.TryParse(target, out bool direct, out _) && direct)
            .DistinctBy(d => d.ConnectionTarget).Select(d => _wireless.DisconnectAsync(d, CancellationToken.None)));
    internal Task<IReadOnlyList<AndroidMdnsService>> DiscoverSavedAsync(CancellationToken token) =>
        AndroidMdnsDiscovery.DiscoverConnectionsAsync(token);
    internal Task WatchSavedAsync(Func<AndroidMdnsService, Task> discovered, CancellationToken token) =>
        AndroidMdnsDiscovery.WatchConnectionsAsync(discovered, token);
    internal async Task WatchPairingAsync(Func<IReadOnlyList<AndroidMdnsService>, IReadOnlySet<string>, Task> discovered, CancellationToken token)
    {
        // Register first so a refresh during the initial query cannot fall between query and browse.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var changes = AndroidMdnsDiscovery.WatchPairingEventsAsync(lifetime.Token).GetAsyncEnumerator();
        var next = changes.MoveNextAsync().AsTask();
        try
        {
            while (true)
            {
                using var scan = CancellationTokenSource.CreateLinkedTokenSource(token);
                var native = AndroidMdnsDiscovery.DiscoverPairingAsync(scan.Token);
                var backend = _wireless.ReadConnectionServicesAsync(scan.Token, externalOnly: true);
                var fresh = await native.ConfigureAwait(false);
                if (fresh.Any(AndroidWirelessConnection.IsPairingCodeService)) scan.Cancel();
                IReadOnlyList<AndroidMdnsService> cache;
                try { cache = await backend.ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { cache = []; }
                var combined = AndroidWirelessConnection.MergeServices(fresh, cache);
                var pairing = await AndroidWirelessConnection.VerifyPairingServicesAsync(combined, token).ConfigureAwait(false);
                var current = combined.Where(s => s.Type == AndroidWirelessConnection.ConnectType).ToArray();
                if (current.Length != 0)
                {
                    Volatile.Write(ref _lastConnectServices, current);
                    Volatile.Write(ref _lastConnectSeen, Environment.TickCount64);
                }
                var connects = current.Select(s => s.Address).ToHashSet(StringComparer.Ordinal);
                token.ThrowIfCancellationRequested();
                await discovered(pairing, connects).ConfigureAwait(false);
                if (!await next.ConfigureAwait(false)) break;
                next = changes.MoveNextAsync().AsTask();
            }
        }
        finally
        {
            lifetime.Cancel();
            try { await next.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }
}

/// <summary>Product operations consume an attachment resolved by the connection manager.</summary>
internal interface IPhoneOperationPort
{
    Task<IReadOnlyList<AndroidApp>> AppsAsync(AndroidDevice device, CancellationToken token, IReadOnlyList<string>? packages = null);
    Task<IReadOnlyList<AndroidOutputSink>> OutputsAsync(AndroidDevice device, CancellationToken token);
    Task<AndroidEncoderCatalog> EncodersAsync(AndroidDevice device, CancellationToken token);
    void InvalidateEncoders(AndroidDevice device);
    bool CanWatchMedia(AndroidDevice device);
    IPhoneMediaSession OpenMediaSession(AndroidDevice device);
    bool CanSyncClipboard(AndroidDevice device);
    IAndroidClipboardClient OpenClipboard(AndroidDevice device);
    IPhoneFileOperations OpenFiles(AndroidDevice device);
    string? FileRoot(AndroidDevice device);
    bool CanWriteFiles(AndroidDevice device);
    AndroidAudioSession CreateCaptureSession(Func<AndroidDevice, AndroidStreamSettings> settings, Func<string, AndroidDevice?> resolvePhone);
    IVirtualDisplayClient CreateDisplay(Func<AndroidAudioSettingsStore> settings);
    AndroidPhonePcmPlayer CreatePlayback(AndroidDevice device, AndroidPcmSource pcm, string sink, CancellationToken token,
        Action<AndroidDevice, IReadOnlyList<AndroidOutputSink>> outputsObserved, CancellationToken attachment);
    bool CanListApps(AndroidDevice device);
    long AppCatalogRevision(AndroidDevice device) => 0;
    void InvalidateAppCatalog(AndroidDevice device) { }
    bool CanListOutputs(AndroidDevice device);
    bool CanPlayPcm(AndroidDevice device);
    AppCapturePermission? AppCapture(AndroidDevice device) => null;
    SrapCaptureTargets? ActiveCaptureTargets(AndroidDevice device) => null;
    Task<SrapCaptureTargets> GetCaptureTargetsAsync(AndroidDevice device, CancellationToken token) => throw new SrapException("unsupported");
    Task<SrapCaptureTargets> SetCaptureTargetsAsync(AndroidDevice device, bool deviceMedia, IReadOnlyList<string> appKeys, string action, CancellationToken token) => throw new SrapException("unsupported");
    bool CanViewSharedScreen(AndroidDevice device) => false;
    bool NeedsScreenConsent(AndroidDevice device) => false;
    Task ViewSharedScreenAsync(AndroidDevice device, string title, CancellationToken token) => throw new SrapException("unsupported");
    bool CanControlVolume(AndroidDevice device);
    bool CanAdjustVolume(AndroidDevice device) => CanControlVolume(device);
    bool CanTestRoute(AndroidDevice device);
    Task<int> VolumeAsync(AndroidDevice device, int? percent, CancellationToken token);
    Task<string> TestRouteAsync(AndroidDevice device, string target, CancellationToken token);
}

internal interface IPhoneMediaSession
{
    event Action<AndroidConnectionQuality>? ConnectionQualityChanged;
    Task WatchAsync(AndroidDevice device, Action<AndroidMediaState> changed, CancellationToken token, bool measureLatency = true);
    Task SendAsync(string command, CancellationToken token);
    Task SeekAsync(string package, long positionMs, CancellationToken token);
}

internal interface IPhoneFileOperations
{
    Task<List<AndroidStorageFile>> ListAsync(string folder, CancellationToken token);
    Task<string> SendAsync(string path, string destination, CancellationToken token);
    Task<string> ReceiveAsync(string folder, string name, string destination, CancellationToken token);
}

internal sealed class AdbOperationAdapter(AdbClient adb) : IPhoneOperationPort, IAsyncDisposable
{
    private readonly VirtualDisplayRuntime _displayRuntime = new(adb);

    public Task<IReadOnlyList<AndroidApp>> AppsAsync(AndroidDevice device, CancellationToken token, IReadOnlyList<string>? packages = null) =>
        adb.AppsAsync(device, token, packages);
    public Task<IReadOnlyList<AndroidOutputSink>> OutputsAsync(AndroidDevice device, CancellationToken token) => adb.OutputsAsync(device, token);
    public Task<AndroidEncoderCatalog> EncodersAsync(AndroidDevice device, CancellationToken token) => adb.EncodersAsync(device, token);
    public void InvalidateEncoders(AndroidDevice device) => adb.InvalidateEncoders(device);
    public bool CanWatchMedia(AndroidDevice device) => !device.IsApp;
    public IPhoneMediaSession OpenMediaSession(AndroidDevice device) => new AndroidMediaSessionClient(adb);
    public bool CanSyncClipboard(AndroidDevice device) => !device.IsApp;
    public IAndroidClipboardClient OpenClipboard(AndroidDevice device) => OpenClipboard(device, null);
    internal IAndroidClipboardClient OpenClipboard(AndroidDevice device, Action? requireCurrent) => device.IsApp
        ? throw new SrapException("unsupported") : new AndroidClipboardClient(adb) { RequireCurrent = requireCurrent };
    public IPhoneFileOperations OpenFiles(AndroidDevice device) => OpenFiles(device, null);
    internal IPhoneFileOperations OpenFiles(AndroidDevice device, Action? requireCurrent) => device.IsApp
        ? throw new SrapException("unsupported") : new AndroidFileTransfer(adb, device.CommandTarget, requireCurrent, device.AndroidUserId);
    public string? FileRoot(AndroidDevice device) => device.IsApp ? null : AndroidFileTransfer.Storage;
    public bool CanWriteFiles(AndroidDevice device) => !device.IsApp;
    public AndroidAudioSession CreateCaptureSession(Func<AndroidDevice, AndroidStreamSettings> settings, Func<string, AndroidDevice?> resolvePhone) =>
        new(adb, settings, resolvePhone);
    public IVirtualDisplayClient CreateDisplay(Func<AndroidAudioSettingsStore> settings) => new InProcessVirtualDisplayClient(adb, _displayRuntime, settings);
    public AndroidPhonePcmPlayer CreatePlayback(AndroidDevice device, AndroidPcmSource pcm, string sink, CancellationToken token,
        Action<AndroidDevice, IReadOnlyList<AndroidOutputSink>> outputsObserved, CancellationToken attachment) =>
        new(adb, device, pcm, sink, token, outputsObserved, attachment);
    internal PcToPhoneAudioManager CreatePcPlayback(Func<int, IPcProcessSilenceLease?>? silenceLocalProcess) => new(adb, silenceLocalProcess);
    public bool CanListApps(AndroidDevice device) => !device.IsApp;
    public bool CanListOutputs(AndroidDevice device) => !device.IsApp;
    public bool CanPlayPcm(AndroidDevice device) => !device.IsApp;
    public bool CanControlVolume(AndroidDevice device) => CanReadVolume(device, default);
    internal bool CanReadVolume(AndroidDevice device, CancellationToken lease) => adb.MediaVolume.Readable(device, lease) == true;
    internal bool CanAdjustVolume(AndroidDevice device, CancellationToken lease) => adb.MediaVolume.CanAdjust(device, lease);
    public bool CanTestRoute(AndroidDevice device) => false;
    public Task<int> VolumeAsync(AndroidDevice device, int? percent, CancellationToken token) => VolumeAsync(device, percent, default, token);
    internal Task<int> VolumeAsync(AndroidDevice device, int? percent, CancellationToken lease, CancellationToken token) =>
        adb.MediaVolume.RunAsync(adb, device, percent, false, lease, token);
    public Task<string> TestRouteAsync(AndroidDevice device, string target, CancellationToken token) => throw new SrapException("unsupported");
    public ValueTask DisposeAsync() => adb.DisposeAsync();
}
