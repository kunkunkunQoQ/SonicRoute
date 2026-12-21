using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;

namespace SonicRoute.AndroidAudio;

/// <summary>Owns the App transport's authenticated attachments, never device preferences or ADB authority.</summary>
internal sealed class SrapPhoneTransport : IAsyncDisposable
{
    private sealed class ConnectionAttempt
    {
        internal readonly TaskCompletionSource<AndroidDevice> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed record Attachment(AndroidDevice Device, string Fingerprint, SrapSession Session);
    private readonly AndroidPhoneStore store;
    private readonly Func<CancellationToken, IAsyncEnumerable<bool>> watchServices;
    private readonly Func<CancellationToken, Task<IReadOnlyList<AndroidMdnsService>>> discoverServices;
    private readonly Func<bool> hasDiscoveryInterface;
    private readonly Lazy<SrapIdentity> identity;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken token;
    private readonly SemaphoreSlim dialing = new(1, 1);
    private readonly object gate = new();
    // Serialize the short local trust/attachment commits. TLS, discovery and user confirmation run outside it.
    private readonly object admission = new();
    private readonly TaskCompletionSource shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long trustSnapshotRevision = -1;
    private readonly Dictionary<string, Attachment> online = new(StringComparer.Ordinal);
    private readonly HashSet<(string Id, string Fingerprint)> revoked = [];
    private readonly HashSet<Task> monitors = [];
    private readonly Channel<bool> wake = Channel.CreateBounded<bool>(1);
    private CancellationTokenSource? browsing;
    private Task? worker;
    private Task? browser;
    private long networkRevision;
    private HashSet<(string Id, string Pin, string? Address)> trustedProfiles = [];
    private bool started;
    private bool closed;
    private readonly Dictionary<string, ConnectionAttempt> attempts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> retries = new(StringComparer.Ordinal);
    private readonly HashSet<string> pendingRecovery = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Pin, long Expires)> interruptedMirrors = new(StringComparer.Ordinal);
    internal bool IsDialing(string id) { lock (gate) return attempts.ContainsKey(id); }
    internal event Action? Changed;
    internal event Action<string, SrapSession, string, string, string?>? SharingRequestStateChanged;

    internal SrapPhoneTransport(AndroidPhoneStore store, string directory,
        Func<CancellationToken, IAsyncEnumerable<bool>>? watchServices = null, Func<bool>? hasDiscoveryInterface = null,
        Func<CancellationToken, Task<IReadOnlyList<AndroidMdnsService>>>? discoverServices = null)
    {
        this.store = store;
        this.watchServices = watchServices ?? AndroidMdnsDiscovery.WatchAppsAsync;
        this.discoverServices = discoverServices ?? DiscoverAsync;
        this.hasDiscoveryInterface = hasDiscoveryInterface ?? AndroidMdnsDiscovery.HasDiscoveryInterface;
        identity = new(() => new(directory));
        token = lifetime.Token;
    }

    internal void Start()
    {
        lock (gate)
        {
            if (closed || started) return;
            started = true;
            store.Changed += StoreChanged;
        }
        StoreChanged();
    }

    internal AndroidDevice? Resolve(AndroidPhoneProfile profile)
    {
        if (profile.AppPublicKeySha256 is not { } pin || !store.HasUniqueAppOwner(profile.Id, pin)) return null;
        lock (gate)
            return profile.ConnectionPolicy != AndroidConnectionPolicy.AdbOnly && !profile.ManuallyDisconnected && !profile.AppTrustRevoked && online.TryGetValue(profile.Id, out var attachment)
                && profile.AppPublicKeySha256 == attachment.Fingerprint && !attachment.Session.Token.IsCancellationRequested
                ? attachment.Device : null;
    }

    internal SrapSession? Session(AndroidDevice device)
    {
        var profile = store.FindProfile(device);
        if (profile == null || profile.ConnectionPolicy == AndroidConnectionPolicy.AdbOnly || profile.ManuallyDisconnected || profile.AppTrustRevoked || !store.HasUniqueAppOwner(profile.Id, device.Serial)) return null;
        lock (gate)
            return online.TryGetValue(profile.Id, out var live) && ReferenceEquals(live.Device, device)
                && !live.Session.Token.IsCancellationRequested ? live.Session : null;
    }

    internal static Task<IReadOnlyList<AndroidMdnsService>> DiscoverAsync(CancellationToken token) =>
        AndroidMdnsDiscovery.DiscoverAppsAsync(token);

    internal async Task<AndroidDevice> PairAsync(string text, IPEndPoint? selected, Action? pending, CancellationToken cancel, string? displayName = null)
    {
        using var invite = SrapInvite.Parse(text);
        using var effective = CancellationTokenSource.CreateLinkedTokenSource(cancel, token);
        await dialing.WaitAsync(effective.Token).ConfigureAwait(false);
        try
        {
            long revision = store.ManagementRevision;
            var endpoint = invite.Endpoint ?? selected;
            if (endpoint == null)
            {
                var candidates = (await DiscoverAsync(effective.Token).ConfigureAwait(false))
                    .Where(s => s.App?.Pairing == true && IPEndPoint.TryParse(s.Address, out _)).DistinctBy(s => s.App!.Instance).ToArray();
                if (candidates.Length != 1) throw new SrapException(candidates.Length == 0 ? "unavailable" : "busy");
                endpoint = IPEndPoint.Parse(candidates[0].Address);
            }
            var client = new SrapClient(identity.Value);
            var session = await client.PairAsync(endpoint, invite, displayName ?? "SonicRoute · " + Environment.MachineName, pending, effective.Token).ConfigureAwait(false);
            return RegisterPair(session, endpoint, revision, effective.Token);
        }
        finally { dialing.Release(); }
    }

    internal async Task<AndroidDevice> PairNearbyAsync(AndroidMdnsService service,
        Func<string, CancellationToken, Task<bool>> confirmCode, CancellationToken cancel, string? displayName = null)
    {
        if (service.Type != AndroidMdnsDiscovery.AppType || service.App?.Pairing != true
            || !IPEndPoint.TryParse(service.Address, out var endpoint) || !SrapInvite.IsUsableEndpoint(endpoint))
            throw new SrapException("target_unavailable");
        using var effective = CancellationTokenSource.CreateLinkedTokenSource(cancel, token);
        await dialing.WaitAsync(effective.Token).ConfigureAwait(false);
        try
        {
            long revision = store.ManagementRevision;
            var client = new SrapClient(identity.Value);
            var session = await client.PairNearbyAsync(endpoint, displayName ?? "SonicRoute · " + Environment.MachineName,
                confirmCode, effective.Token).ConfigureAwait(false);
            return RegisterPair(session, endpoint, revision, effective.Token);
        }
        finally { dialing.Release(); }
    }

    private AndroidDevice RegisterPair(SrapSession session, IPEndPoint endpoint, long revision, CancellationToken cancel)
    {
        try
        {
            lock (admission)
            {
                cancel.ThrowIfCancellationRequested();
                string pin = session.PeerFingerprint;
                var profile = store.RegisterApp(pin, endpoint, revision);
                lock (gate) revoked.Remove((profile.Id, pin));
                return AdmitCurrent(profile, session);
            }
        }
        catch { session.Dispose(); throw; }
    }

    internal Task<AndroidDevice> ReconnectAsync(AndroidPhoneProfile profile, CancellationToken cancel) =>
        ConnectProfileAsync(profile, explicitRequest: true, null, cancel);

    private async Task<AndroidDevice> ConnectProfileAsync(AndroidPhoneProfile profile, bool explicitRequest,
        Func<Task<IReadOnlyList<AndroidMdnsService>>>? discover, CancellationToken cancel)
    {
        ConnectionAttempt attempt;
        bool owner;
        lock (gate)
        {
            if (closed) throw new ObjectDisposedException(nameof(SrapPhoneTransport));
            owner = !attempts.TryGetValue(profile.Id, out attempt!);
            if (owner)
            {
                attempts.Add(profile.Id, attempt = new());
                monitors.RemoveWhere(task => task.IsCompleted);
                monitors.Add(attempt.Finished.Task);
            }
        }
        if (!owner) return await attempt.Result.Task.WaitAsync(cancel).ConfigureAwait(false);
        using var effective = CancellationTokenSource.CreateLinkedTokenSource(cancel, token);
        effective.CancelAfter(TimeSpan.FromSeconds(16));
        var pin = profile.AppPublicKeySha256;
        bool Allowed(AndroidPhoneProfile? p) => p is { LastDevice: not null, AppTrustRevoked: false }
            && p.AppPublicKeySha256 == pin && pin != null && store.HasUniqueAppOwner(p.Id, pin)
            && p.ConnectionPolicy != AndroidConnectionPolicy.AdbOnly &&
            (!p.ManuallyDisconnected || explicitRequest && profile.ManuallyDisconnected);
        AndroidPhoneProfile? Current() => store.Profiles.FirstOrDefault(p => p.Id == profile.Id);
        void Validate() { if (!Allowed(Current())) { try { effective.Cancel(); } catch (ObjectDisposedException) { } } }
        store.Changed += Validate;
        try
        {
            long revision = store.ManagementRevision;
            var current = Current();
            if (!Allowed(current)) throw new SrapException("not_paired");
            if (Resolve(current!) is { } live) attempt.Result.SetResult(live);
            else
            {
                Changed?.Invoke();
                var (session, endpoint) = await DialAsync(current!, revision, discover, effective.Token).ConfigureAwait(false);
                try
                {
                    lock (admission)
                    {
                        effective.Token.ThrowIfCancellationRequested();
                        var active = Current();
                        if (!Allowed(active)) throw new SrapException("stale_session");
                        if (Resolve(active!) is { } newer)
                        {
                            session.Dispose();
                            attempt.Result.SetResult(newer);
                        }
                        else
                        {
                            if (!store.IsProfileCurrentAt(profile.Id, revision)) throw new SrapException("stale_session");
                            if (active!.ManuallyDisconnected) store.SetDisconnected(active.LastDevice!, false);
                            var device = AdmitCurrent(active, session);
                            store.RememberAppAddress(active.Id, pin!, endpoint);
                            attempt.Result.SetResult(device);
                        }
                    }
                }
                catch { session.Dispose(); throw; }
            }
        }
        catch (Exception error)
        {
            var current = Current();
            if (!cancel.IsCancellationRequested && current != null && Allowed(current) && Resolve(current) is { } newer)
                attempt.Result.TrySetResult(newer);
            else attempt.Result.TrySetException(error);
        }
        finally
        {
            store.Changed -= Validate;
            lock (gate) attempts.Remove(profile.Id);
            try { Changed?.Invoke(); }
            finally { attempt.Finished.TrySetResult(); }
        }
        return await attempt.Result.Task.ConfigureAwait(false);
    }

    internal void Close(string id, bool reconnect = false)
    {
        Attachment? attachment;
        lock (gate)
        {
            interruptedMirrors.Remove(id);
            online.Remove(id, out attachment);
        }
        if (attachment != null)
        {
            attachment.Session.Dispose();
            Changed?.Invoke();
        }
        if (reconnect) Signal();
    }

    internal void RevokeTrust(string id, string fingerprint)
    {
        lock (admission) RevokeCurrentTrust(id, fingerprint);
    }

    private void RevokeCurrentTrust(string id, string fingerprint)
    {
        Attachment? removed = null;
        lock (gate)
        {
            revoked.Add((id, fingerprint));
            interruptedMirrors.Remove(id);
            if (online.TryGetValue(id, out var live) && live.Fingerprint == fingerprint) online.Remove(id, out removed);
        }
        removed?.Session.Dispose();
        try { store.RevokeAppTrust(id, fingerprint); }
        finally { if (removed != null) Changed?.Invoke(); }
    }

    internal Task BindAliasAsync(SrapSession session, string pin, string profileId, SrapAdbAttachment attachment,
        Action validate, Action<Action> commit, CancellationToken cancel) =>
        session.BindAdbAliasAsync(identity.Value, pin, profileId, attachment.OpenForwardAsync, validate, commit, cancel);

    internal AndroidDevice Admit(AndroidPhoneProfile profile, SrapSession session)
    {
        lock (admission) return AdmitCurrent(profile, session);
    }

    private AndroidDevice AdmitCurrent(AndroidPhoneProfile profile, SrapSession session)
    {
        var current = store.Profiles.FirstOrDefault(p => p.Id == profile.Id);
        if (current?.LastDevice == null || current.AppPublicKeySha256 is not { } pin || pin != profile.AppPublicKeySha256
            || pin != session.PeerFingerprint || !store.HasUniqueAppOwner(current.Id, pin)
            || current.ConnectionPolicy == AndroidConnectionPolicy.AdbOnly || current.AppTrustRevoked || current.ManuallyDisconnected || session.Token.IsCancellationRequested)
            throw new SrapException("stale_session");
        if (!current.LastDevice.IsApp && session.Capabilities.Entries.GetValueOrDefault(SrapSession.AliasCapability)?.Limits?
                .GetValueOrDefault("appUid") is { } appUid
            && (!int.TryParse(appUid, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int uid)
                || uid <= 0 || uid / 100_000 != (current.LastDevice.AndroidUserId ?? 0)))
            throw new SrapException("identity_conflict");
        var device = new AndroidDevice(pin, current.LastDevice.Name, "device", true)
        {
            IsApp = true, ConnectionTarget = Guid.NewGuid().ToString("N"),
            BoundAdbKey = current.LastDevice.IsApp ? null : AndroidDeviceIdentity.Key(current.LastDevice)
        };
        var attachment = new Attachment(device, current.AppPublicKeySha256!, session);
        string profileId = current.Id;
        void OnSharingState(string kind, string state, string? reason) =>
            SharingRequestStateChanged?.Invoke(profileId, session, kind, state, reason);
        Attachment? prior;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            token.ThrowIfCancellationRequested();
            if (revoked.Contains((current.Id, attachment.Fingerprint))) throw new SrapException("not_paired");
            online.Remove(current.Id, out prior);
            online.Add(current.Id, attachment);
            session.CapabilitiesChanged += OnCapabilities;
            session.CaptureTargetsChanged += OnCapabilities;
            session.SharingRequestStateChanged += OnSharingState;
            monitors.RemoveWhere(t => t.IsCompleted);
            monitors.Add(Task.Run(() => MonitorAsync(current.Id, attachment, OnSharingState)));
        }
        prior?.Session.Dispose();
        // An operation racing admission can only use the attachment if the current
        // persisted profile also admits it. Close a retired attachment immediately.
        if (store.FindProfile(device) is not { ManuallyDisconnected: false, AppTrustRevoked: false } saved
            || Resolve(saved) != device)
        {
            session.Dispose();
            throw new SrapException("stale_session");
        }
        Changed?.Invoke();
        return device;
    }

    private void OnCapabilities() => Changed?.Invoke();

    internal bool TakeMirrorRecovery(string id, AndroidDevice device)
    {
        lock (gate)
        {
            if (!interruptedMirrors.TryGetValue(id, out var pending) || !online.TryGetValue(id, out var current) ||
                !ReferenceEquals(current.Device, device) || current.Session.Token.IsCancellationRequested) return false;
            bool valid = current.Fingerprint == pending.Pin && Environment.TickCount64 < pending.Expires &&
                current.Session.ScreenGrant == null;
            // A replacement session can advertise the prompt in a later capability update.
            if (valid && !current.Session.CanPromptSharing) return false;
            interruptedMirrors.Remove(id);
            return valid;
        }
    }

    private async Task MonitorAsync(string id, Attachment attachment, Action<string, string, string?> onSharingState)
    {
        try
        {
            string? error = await attachment.Session.Completion.ConfigureAwait(false);
            lock (admission)
            {
                lock (gate)
                {
                    if (!online.TryGetValue(id, out var current) || !ReferenceEquals(current, attachment)) return;
                    online.Remove(id);
                    if (attachment.Session.InterruptedMirror && error is null or "io_failure" or "timeout")
                        interruptedMirrors[id] = (attachment.Fingerprint, Environment.TickCount64 + 45_000);
                    else if (error is not (null or "io_failure" or "timeout")) interruptedMirrors.Remove(id);
                }
                if (error == "permission_lost")
                {
                    try { RevokeCurrentTrust(id, attachment.Fingerprint); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { System.Diagnostics.Trace.WriteLine("Failed to persist revoked SRAP trust."); }
                }
            }
            Changed?.Invoke();
            Signal();
        }
        finally
        {
            attachment.Session.CapabilitiesChanged -= OnCapabilities;
            attachment.Session.CaptureTargetsChanged -= OnCapabilities;
            attachment.Session.SharingRequestStateChanged -= onSharingState;
        }
    }

    private async Task<(SrapSession Session, IPEndPoint Endpoint)> DialAsync(AndroidPhoneProfile profile, long revision,
        Func<Task<IReadOnlyList<AndroidMdnsService>>>? discovery, CancellationToken cancel)
    {
        string fingerprint = profile.AppPublicKeySha256!;
        lock (gate)
            if (revoked.Contains((profile.Id, fingerprint))) throw new SrapException("not_paired");
        var client = new SrapClient(identity.Value);
        IPEndPoint? last = profile.LastAppAddress == null ? null : IPEndPoint.Parse(profile.LastAppAddress);
        if (last?.Port > 0 && await TryEndpoint(last).ConfigureAwait(false) is { } direct) return (direct, last);
        // The first browse is shared by multiple profiles. Cancel only this dial's wait.
        var candidates = await (discovery?.Invoke().WaitAsync(cancel) ?? discoverServices(cancel)).ConfigureAwait(false);
        // A fresh announcement can arrive after the saved port failed during startup.
        // Prefer a changed port on that host, then retry the advertised old port once.
        foreach (var endpoint in candidates.Take(16).Select(c => IPEndPoint.TryParse(c.Address, out var address) ? address : null)
            .OfType<IPEndPoint>().Where(e => e.Port > 0).Distinct()
            .OrderBy(e => !e.Address.Equals(last?.Address)).ThenBy(e => e.Equals(last)).Take(8))
            if (await TryEndpoint(endpoint).ConfigureAwait(false) is { } session) return (session, endpoint);
        if (profile.LastDevice != null)
            AndroidCompatibilityLog.Record(profile.LastDevice, "app_connection", "no_verified_lan_endpoint");
        throw new SrapException("unavailable", "no_verified_lan_endpoint");

        async Task<SrapSession?> TryEndpoint(IPEndPoint endpoint)
        {
            try { return await client.ConnectAsync(endpoint, fingerprint, cancel).ConfigureAwait(false); }
            catch (SrapException error) when (error.Code == "not_paired" || error.Code == "permission_lost" && error.PeerRevoked)
            {
                lock (admission)
                    if (store.IsProfileCurrentAt(profile.Id, revision) && Resolve(profile) == null)
                        RevokeCurrentTrust(profile.Id, fingerprint);
                throw;
            }
            catch (Exception error) when (!cancel.IsCancellationRequested
                && error is SocketException or IOException or AuthenticationException or OperationCanceledException)
            { return null; }
        }
    }

    private bool Eligible(AndroidPhoneProfile profile) => profile.ConnectionPolicy != AndroidConnectionPolicy.AdbOnly && profile.LastDevice != null && profile.AppPublicKeySha256 is { } pin
        && !profile.ManuallyDisconnected && !profile.AppTrustRevoked && store.HasUniqueAppOwner(profile.Id, pin);

    private void StoreChanged()
    {
        // Store validation can call Session() while holding the library lock. Never read the store under gate.
        long revision = store.LibraryRevision;
        var trusted = store.Profiles.Where(Eligible).Select(p => (p.Id, Pin: p.AppPublicKeySha256!, p.LastAppAddress)).ToHashSet();
        Attachment[] retire;
        lock (gate)
        {
            if (closed || !started || revision < trustSnapshotRevision) return;
            trustSnapshotRevision = revision;
            if (trustedProfiles.SetEquals(trusted)) return;
            trustedProfiles = trusted;
            foreach (var id in interruptedMirrors.Keys.ToArray())
                if (!trusted.Any(p => p.Id == id && p.Pin == interruptedMirrors[id].Pin)) interruptedMirrors.Remove(id);
            foreach (var (id, retry) in retries)
                if (!trusted.Any(p => p.Id == id)) retry.Cancel();
            var retiredIds = online.Where(pair => !trusted.Any(p => p.Id == pair.Key && p.Pin == pair.Value.Fingerprint))
                .Select(pair => pair.Key).ToArray();
            retire = retiredIds.Select(id => online[id]).ToArray();
            foreach (var id in retiredIds) online.Remove(id);
            if (trusted.Count != 0 && browsing == null)
            {
                browsing = CancellationTokenSource.CreateLinkedTokenSource(token);
                StartBrowseLocked();
                worker ??= Task.Run(RestoreAsync);
                NetworkChange.NetworkAddressChanged += NetworkChanged;
            }
            else if (trusted.Count == 0 && browsing != null)
            {
                NetworkChange.NetworkAddressChanged -= NetworkChanged;
                browsing.Cancel();
                browsing.Dispose();
                browsing = null;
            }
        }
        foreach (var attachment in retire) attachment.Session.Dispose();
        if (retire.Length != 0) Changed?.Invoke();
        Signal();
    }

    private void NetworkChanged(object? sender, EventArgs e) => OnNetworkAddressChanged();

    internal void OnNetworkAddressChanged()
    {
        Attachment[] connected;
        lock (gate)
        {
            if (closed || browsing == null) return;
            networkRevision++;
            connected = online.Values.ToArray();
            if (browser == null && hasDiscoveryInterface()) StartBrowseLocked();
        }
        Signal();
        foreach (var item in connected) _ = item.Session.CheckDisplayAfterNetworkChangeAsync();
    }

    private void StartBrowseLocked()
    {
        var active = browsing!.Token;
        long revision = networkRevision;
        browser = Task.Run(() => BrowseAsync(active, revision));
        monitors.RemoveWhere(task => task.IsCompleted);
        monitors.Add(browser);
    }

    private void Signal() => wake.Writer.TryWrite(true);

    private async Task BrowseAsync(CancellationToken cancel, long revision)
    {
        try
        {
            await foreach (var _ in watchServices(cancel).ConfigureAwait(false)) Signal();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or SocketException or NetworkInformationException or EntryPointNotFoundException)
        { System.Diagnostics.Trace.WriteLine("SRAP DNS-SD browse ended: " + error.GetType().Name); }
        finally
        {
            lock (gate)
            {
                if (!closed && browsing != null && browsing.Token == cancel)
                {
                    browser = null;
                    // A real network event can race a failing registration. Retry
                    // at most once for that event, even if registration fails again.
                    if (revision != networkRevision && hasDiscoveryInterface()) StartBrowseLocked();
                }
            }
        }
    }

    private async Task RestoreAsync()
    {
        try
        {
            await foreach (var _ in wake.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                var missing = store.Profiles.Where(p => Eligible(p) && Resolve(p) == null).ToArray();
                var discovery = new Lazy<Task<IReadOnlyList<AndroidMdnsService>>>(() => discoverServices(token));
                foreach (var profile in missing)
                {
                    lock (gate)
                    {
                        if (closed) return;
                        if (retries.ContainsKey(profile.Id)) pendingRecovery.Add(profile.Id);
                        else StartRestoreLocked(profile, discovery);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void StartRestoreLocked(AndroidPhoneProfile profile, Lazy<Task<IReadOnlyList<AndroidMdnsService>>>? discovery)
    {
        var retry = CancellationTokenSource.CreateLinkedTokenSource(token);
        retries.Add(profile.Id, retry);
        monitors.RemoveWhere(t => t.IsCompleted);
        monitors.Add(Task.Run(() => RestoreProfileAsync(profile, discovery, retry)));
    }

    private async Task RestoreProfileAsync(AndroidPhoneProfile saved, Lazy<Task<IReadOnlyList<AndroidMdnsService>>>? firstDiscovery,
        CancellationTokenSource retry)
    {
        try
        {
            // A late notification gets one final fresh lookup, never another retry burst.
            foreach (int delay in new[] { 0, 2, 8 })
            {
                if (delay > 0 && firstDiscovery == null) break;
                if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), retry.Token).ConfigureAwait(false);
                lock (gate) pendingRecovery.Remove(saved.Id);
                var profile = store.Profiles.FirstOrDefault(p => p.Id == saved.Id);
                if (profile == null || !Eligible(profile) || Resolve(profile) != null) return;
                try
                {
                    await ConnectProfileAsync(profile, false, delay == 0 && firstDiscovery != null ? () => firstDiscovery.Value : null, retry.Token).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException
                    or System.Security.Cryptography.CryptographicException or OperationCanceledException) { }
            }
        }
        catch (OperationCanceledException) when (retry.IsCancellationRequested) { }
        finally
        {
            lock (gate)
            {
                retries.Remove(saved.Id);
                if (pendingRecovery.Remove(saved.Id) && firstDiscovery != null && !closed && !retry.IsCancellationRequested)
                    StartRestoreLocked(saved, null);
            }
            if (retry.IsCancellationRequested && !token.IsCancellationRequested && store.Profiles.Any(p => p.Id == saved.Id && Eligible(p))) Signal();
            retry.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (closed) return new(shutdown.Task);
            closed = true;
        }
        _ = CompleteShutdownAsync();
        return new(shutdown.Task);
    }

    private async Task CompleteShutdownAsync()
    {
        try
        {
            store.Changed -= StoreChanged;
            lifetime.Cancel();
            Attachment[] retired;
            Task[] waiting;
            lock (gate)
            {
                if (browsing != null) NetworkChange.NetworkAddressChanged -= NetworkChanged;
                retired = online.Values.ToArray();
                online.Clear();
                waiting = [.. monitors, worker ?? Task.CompletedTask];
            }
            foreach (var attachment in retired) attachment.Session.Dispose();
            // Each admitted owner completes its result when the canceled dial has released its session.
            // Faulted dial results are already delivered to their callers.
            await Task.WhenAll(waiting).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await dialing.WaitAsync().ConfigureAwait(false);
            browsing?.Dispose();
            if (identity.IsValueCreated) identity.Value.Dispose();
            lifetime.Dispose();
            shutdown.TrySetResult();
        }
        catch (Exception error) { shutdown.TrySetException(error); }
    }
}
