namespace SonicRoute.AndroidAudio;

internal enum AndroidManagedConnectionState { Unknown, Offline, Unauthorized, Connected, IdentityConflict, Removed, ManuallyDisconnected }

internal enum PhoneFeature { Device, Catalog, Outputs, Playback, Capture, Media, Volume, RouteTest, SharedScreen, VirtualDisplay, Clipboard, Files, SharingRequest }

internal sealed record AndroidManagedConnection(AndroidPhoneProfile? Profile, AndroidManagedConnectionState State, AndroidDevice? Device,
    AndroidDevice? Adb = null, AndroidDevice? App = null);

/// <summary>
/// The phone connection coordinator and live-target resolver. Raw ADB discovery
/// remains available to pairing; a saved device is a library reference, not a lease.
/// No periodic work is owned by this module.
/// </summary>
internal sealed class AndroidConnectionManager
{
    private readonly AndroidPhoneStore store;
    private readonly Func<AndroidDeviceDiscovery> discovery;
    private readonly Func<AndroidDevice, AndroidDevice, Action?>? migrate;
    private readonly SrapPhoneTransport? app;
    private readonly AdbClient? adb;
    private readonly Func<AndroidDevice, AndroidDevice, bool, Action?>? migrateApp;

    internal AndroidConnectionManager(AndroidPhoneStore store, Func<AndroidDeviceDiscovery> discovery,
        Func<AndroidDevice, AndroidDevice, Action?>? migrate = null, SrapPhoneTransport? app = null,
        AdbClient? adb = null, Func<AndroidDevice, AndroidDevice, bool, Action?>? migrateApp = null)
    {
        this.store = store;
        this.discovery = discovery;
        this.migrate = migrate;
        this.app = app;
        this.adb = adb;
        this.migrateApp = migrateApp;
    }

    private readonly Dictionary<(string ProfileId, AndroidDevice Attachment), CancellationTokenSource> _operationLifetimes = new();
    private readonly Dictionary<string, int> _retiring = new(StringComparer.Ordinal);
    internal long Revision => store.ManagementRevision;
    internal bool AllowsWifiAliasChallenge(AndroidDevice device)
    {
        if (store.IsRemoved(device) || store.HasConflictingIdentity(device) || IsRetiring(device)) return false;
        bool matched = false;
        foreach (var profile in store.Profiles)
        {
            if (!AndroidPhoneStore.OwnsDevice(profile, device)) continue;
            if (matched || profile.ManuallyDisconnected || profile.AdbBindingRevoked || profile.ConnectionPolicy == AndroidConnectionPolicy.AppOnly)
                return false;
            matched = true;
        }
        return true;
    }
    internal IReadOnlyList<AndroidDevice>? CurrentRaw => discovery().CurrentDevices;

    // Duplicate serials are unsafe even if the hardware property claims they match.
    // Distinct USB/Wi-Fi addresses may be aliases only with corroborating evidence.
    internal static bool IsAmbiguous(AndroidDevice device, IReadOnlyList<AndroidDevice> raw)
    {
        foreach (var other in raw)
        {
            if (other.State != "device" || other == device) continue;
            if (other.Serial == device.Serial && !AndroidDeviceIdentity.SameTransport(other, device)) return true;
            if (AndroidDeviceIdentity.StableKey(device) is not { } key || AndroidDeviceIdentity.StableKey(other) != key) continue;
            if (AndroidDeviceIdentity.ConflictingEvidence(device, other)) return true;
            if (!AndroidDeviceIdentity.SameTransport(device, other)
                && (device.IdentityFingerprint == null || other.IdentityFingerprint == null)) return true;
            if (!AndroidDeviceIdentity.SameTransport(device, other) && device.IsWifi == other.IsWifi
                && (!device.IsWifi || device.Serial.Contains("_adb-tls-connect", StringComparison.OrdinalIgnoreCase)
                    == other.Serial.Contains("_adb-tls-connect", StringComparison.OrdinalIgnoreCase))
                && device.WifiAliasProof?.Covers(device, other) != true) return true;
        }
        return false;
    }

    private static bool VerifiedMatch(AndroidDevice saved, AndroidDevice live)
    {
        if (AndroidDeviceIdentity.ConflictingEvidence(saved, live)) return false;
        if (live.ConnectionTarget != null && live.HardwareId == null) return false;
        // Endpoint-only admissions are process-local (ConnectionTarget is not serialized).
        if (AndroidDeviceIdentity.StableKey(saved) == null)
            return saved.ConnectionTarget != null && saved.ConnectionTarget == live.ConnectionTarget
                && AndroidDeviceIdentity.SameTransport(saved, live);
        if (!AndroidDeviceIdentity.SamePhysicalDevice(saved, live)) return false;
        return saved.IdentityFingerprint == null || saved.IdentityFingerprint == live.IdentityFingerprint;
    }

    internal AndroidManagedConnection Get(AndroidDevice? requested, AndroidDevice? avoidTransport = null, bool preferVerifiedAdb = false)
    {
        if (requested == null) return new(null, AndroidManagedConnectionState.Unknown, null);
        if (IsRetiring(requested)) return new(null, AndroidManagedConnectionState.Removed, null);
        var profiles = store.Profiles.Where(p => AndroidPhoneStore.OwnsDevice(p, requested)).ToArray();
        if (profiles.Length != 1)
            return new(null, store.IsRemoved(requested) ? AndroidManagedConnectionState.Removed
                : profiles.Length > 1 ? AndroidManagedConnectionState.IdentityConflict : AndroidManagedConnectionState.Unknown, null);
        var profile = profiles[0]; var saved = profile.LastDevice!;
        if (store.IsRemoved(requested) || store.IsRemoved(saved)) return new(profile, AndroidManagedConnectionState.IdentityConflict, null);
        if (profile.ManuallyDisconnected) return new(profile, AndroidManagedConnectionState.ManuallyDisconnected, null);
        var boundApp = profile.ConnectionPolicy != AndroidConnectionPolicy.AdbOnly ? app?.Resolve(profile) : null;
        if (boundApp != null && (!saved.IsApp && boundApp.BoundAdbKey != AndroidDeviceIdentity.StableKey(saved)
            || app?.Session(boundApp) == null)) boundApp = null;
        if (saved.IsApp || profile.AdbBindingRevoked || profile.ConnectionPolicy == AndroidConnectionPolicy.AppOnly)
        {
            if (profile.AppTrustRevoked) return new(profile, AndroidManagedConnectionState.Unauthorized, null);
            return boundApp is { } attached ? new(profile, AndroidManagedConnectionState.Connected, attached, App: attached)
                : new(profile, AndroidManagedConnectionState.Offline, null);
        }
        if (AndroidDeviceIdentity.StableKey(requested) == null && AndroidDeviceIdentity.StableKey(saved) != null
            && (requested.ConnectionTarget == null || requested.ConnectionTarget != saved.ConnectionTarget
                || !AndroidDeviceIdentity.SameTransport(requested, saved)))
            return new(profile, AndroidManagedConnectionState.IdentityConflict, null);
        var raw = CurrentRaw;
        if (raw == null) return boundApp == null ? new(profile, AndroidManagedConnectionState.Unknown, null)
            : new(profile, AndroidManagedConnectionState.Connected, boundApp, App: boundApp);
        var matches = raw.Where(d => AndroidDeviceIdentity.MatchesSavedDevice(saved, d)).ToArray();
        var live = matches.Where(d => d.State == "device" && VerifiedMatch(saved, d)
            && !IsAmbiguous(d, raw) && !store.IsRemoved(d) && !store.HasConflictingIdentity(d))
            .OrderBy(d => AndroidDeviceIdentity.SameTransport(d, avoidTransport))
            .ThenByDescending(d => d.Serial == saved.Serial).ThenBy(d => d.IsWifi).ThenBy(d => d.Serial, StringComparer.Ordinal).FirstOrDefault();
        if (live != null) return new(profile, AndroidManagedConnectionState.Connected,
            !preferVerifiedAdb && profile.ConnectionPolicy == AndroidConnectionPolicy.PreferApp && boundApp != null ? boundApp : live, live, boundApp);
        if (boundApp != null) return new(profile, AndroidManagedConnectionState.Connected, boundApp, App: boundApp);
        if (matches.Any(d => d.State == "device" && store.IsRemoved(d))) return new(profile, AndroidManagedConnectionState.IdentityConflict, null);
        if (matches.Any(d => d.State == "device") || raw.Any(d => d.State == "device" && d.Serial == saved.Serial))
            return new(profile, AndroidManagedConnectionState.IdentityConflict, null);
        return new(profile, matches.Any(d => d.State == "unauthorized") ? AndroidManagedConnectionState.Unauthorized : AndroidManagedConnectionState.Offline, null);
    }

    internal AndroidDevice? Resolve(AndroidDevice? requested) => Get(requested).Device;
    // Select only before dispatch. A failed or uncertain command must never replay on the other channel.
    internal AndroidDevice? ForFeature(AndroidDevice? requested, PhoneFeature feature, string? package = null)
        => ForCurrentChannels(Get(requested), feature, package);

    internal AndroidDevice? ForCurrentChannels(AndroidManagedConnection channels, PhoneFeature feature, string? package = null)
    {
        if (channels.Device == null || feature == PhoneFeature.Device) return channels.Device;
        var session = channels.App == null ? null : app?.Session(channels.App);
        if (feature == PhoneFeature.Volume)
        {
            var volumeApp = session?.Capabilities.Allows("volume.device") == true ? channels.App : null;
            if (volumeApp != null && channels.Profile?.ConnectionPolicy != AndroidConnectionPolicy.PreferAdb) return volumeApp;
            return channels.Adb is { } target && adb?.MediaVolume.Readable(target, OperationToken(target)) == true ? target : volumeApp;
        }
        var adbTarget = feature is PhoneFeature.Catalog or PhoneFeature.Outputs or PhoneFeature.Playback or PhoneFeature.Capture
            or PhoneFeature.Media or PhoneFeature.SharedScreen or PhoneFeature.VirtualDisplay or PhoneFeature.Clipboard or PhoneFeature.Files ? channels.Adb : null;
        if (session == null) return adbTarget;
        var caps = session.Capabilities;
        bool supports = feature switch
        {
            PhoneFeature.Catalog => caps.Allows("catalog.apps"),
            PhoneFeature.Outputs => caps.Allows("audio.devices"),
            PhoneFeature.Playback => session.SupportsPcm,
            PhoneFeature.Capture => package == AndroidApp.DeviceMicPackage
                ? caps.MicCapture != null
                : caps.Capture?.LocalSourceKey is { } grant && (package == null || grant == package),
            PhoneFeature.Media => caps.Allows("media.control"),
            PhoneFeature.RouteTest => caps.Allows("audio.devices") && caps.Allows("audio.play") && caps.Allows("audio.route.owned"),
            PhoneFeature.SharedScreen => session.ScreenGrant != null,
            PhoneFeature.SharingRequest => caps.Entries.GetValueOrDefault("sharing.prompt") is { State: "available", Scope: "local_confirmation" },
            _ => false
        };
        if (!supports) return adbTarget;
        var policy = channels.Profile!.ConnectionPolicy;
        // A locally authorized capture already has an explicit source and permission. For other
        // overlapping features retain the full ADB path in Automatic (catalog includes UIDs).
        return adbTarget == null || policy == AndroidConnectionPolicy.PreferApp ||
            policy == AndroidConnectionPolicy.Automatic && feature is (PhoneFeature.Capture or PhoneFeature.SharedScreen) ? channels.App : adbTarget;
    }

    internal AndroidDevice? VolumeProbeTarget(AndroidManagedConnection channels)
    {
        if (adb == null || channels.Adb is not { AndroidUserId: >= 0 and <= 21474 } device) return null;
        if (channels.Profile?.ConnectionPolicy != AndroidConnectionPolicy.PreferAdb && channels.App is { } peer &&
            app?.Session(peer)?.Capabilities.Allows("volume.device") == true) return null;
        return adb.MediaVolume.HasRecentProbe(device, OperationToken(device)) ? null : device;
    }

    // An explicit projection sent by the phone has already selected its recipient and transport.
    // An exclusive policy still removes its App attachment before this decision.
    internal SrapSession? RequestedScreenSession(AndroidManagedConnection channels)
    {
        if (channels.App is not { } peer || app?.Session(peer) is not { ScreenGrant: { Length: > 0 and <= 20 } grant } session) return null;
        return grant.All(char.IsAsciiDigit) &&
            session.Capabilities.Entries.GetValueOrDefault("display.mirror")?.Limits?.GetValueOrDefault("autoview") == "pc_viewer_v1" ? session : null;
    }

    internal async Task ProbeVolumeAsync(AndroidDevice device, CancellationToken cancel)
    {
        var channels = Get(device);
        if (adb == null || VolumeProbeTarget(channels) != device) return;
        try { await adb.MediaVolume.RunAsync(adb, device, null, true, OperationToken(device), cancel).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or OperationCanceledException or System.Net.Sockets.SocketException) { }
    }

    internal static bool IsRequestedAdbDisplayAttachment(AndroidDevice requested, AndroidDevice resolved) =>
        !requested.IsApp && !resolved.IsApp && (requested.ConnectionTarget == null ||
            requested.ConnectionTarget == resolved.ConnectionTarget && AndroidDeviceIdentity.SameTransport(requested, resolved));

    internal async Task<AndroidApp> ResolveDisplayAppAsync(AndroidDevice device, AndroidApp app,
        Func<AndroidDevice, string, CancellationToken, Task<IReadOnlyList<AndroidApp>>> readPackage, CancellationToken token)
    {
        if (device.IsApp) throw new SrapException("unsupported");
        if (app.IsDeviceAudio || app.Uid != 0) return app;
        var profile = store.FindProfile(device);
        AdbClient.ValidatePackage(app.Package);
        if (profile is not { LastDevice.IsApp: false } || device.ConnectionTarget == null &&
            (profile.AppPublicKeySha256 != null || device.TransportId == null && AndroidDeviceIdentity.StableKey(device) == null))
            throw AndroidError.WithCode(new IOException("Refresh the ADB app catalog."), AndroidErrorCode.DisplayAppUidChanged);
        void CheckAttachment()
        {
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(device) || store.FindProfile(device) is not { } current || current.Id != profile.Id ||
                current.AppPublicKeySha256 != profile.AppPublicKeySha256 || current.AppPublicKeySha256 is { } fingerprint &&
                (current.AppTrustRevoked || !store.HasUniqueAppOwner(current.Id, fingerprint)))
                throw new SrapException("stale_session");
        }
        CheckAttachment();
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(token, OperationToken(device));
        var entries = await readPackage(device, app.Package, scope.Token).ConfigureAwait(false);
        CheckAttachment();
        if (entries.Count != 1 || entries[0].Package != app.Package || entries[0].Uid <= 0)
            throw AndroidError.WithCode(new IOException("Refresh the ADB app catalog."), AndroidErrorCode.DisplayAppUidChanged);
        // The interactive client still verifies this UID again at launch.
        return app with { Uid = entries[0].Uid };
    }
    internal AndroidDevice? VerifiedAdbForDisplay(AndroidDevice device)
    {
        return device.IsApp && IsCurrent(device) ? Get(device).Adb : null;
    }
    internal AndroidDevice? ResolveKey(string key) => ResolveFeatureKey(key, PhoneFeature.Device);

    internal AndroidDevice? ResolveFeatureKey(string key, PhoneFeature feature, string? package = null)
    {
        var owners = store.Profiles.Where(p => p.LastDevice != null && (AndroidDeviceIdentity.Key(p.LastDevice) == key
            || !p.AppTrustRevoked && p.AppPublicKeySha256 is { } pin && key == "app:" + pin && store.HasUniqueAppOwner(p.Id, pin)))
            .Take(2).ToArray();
        return owners.Length == 1 ? ForFeature(owners[0].LastDevice, feature, package) : null;
    }
    internal IReadOnlyList<AndroidDevice> OnlineDevices => store.Profiles.Select(p => Resolve(p.LastDevice)).OfType<AndroidDevice>().ToArray();

    internal AndroidDevice? ResolveCaptureKey(string key, string? package = null, bool allowApp = true)
    {
        var selected = ResolveFeatureKey(key, PhoneFeature.Capture, package);
        if (!key.StartsWith("app:", StringComparison.Ordinal))
            return selected?.IsApp == true && !allowApp ? Get(selected).Adb : selected;
        var bound = BoundAppForAudio(selected);
        return bound != null && AndroidDeviceIdentity.StableKey(bound) == key ? bound : null;
    }

    internal bool IsCurrent(AndroidDevice device)
    {
        var admission = Get(device);
        if (device.IsApp) return ReferenceEquals(admission.App, device);
        // An active USB lease remains valid when another verified alias is selected for new work.
        return admission.Adb != null && admission.Profile?.LastDevice is { } saved
            && CurrentRaw is { } raw && raw.Any(d => d.State == "device" && AndroidDeviceIdentity.SameTransport(device, d)
                && device.ConnectionTarget == d.ConnectionTarget
                && VerifiedMatch(saved, d) && !IsAmbiguous(d, raw) && !store.IsRemoved(d) && !store.HasConflictingIdentity(d));
    }

    internal AndroidDevice? BoundAppForAudio(AndroidDevice? device)
    {
        var target = Get(device).App;
        return device?.IsApp == true && !ReferenceEquals(device, target) ? null : target;
    }

    internal bool IsCurrentAudioAttachment(AndroidDevice device) => IsCurrent(device);

    internal bool HasCooperativeApp(AndroidPhoneProfile? profile) => Get(profile?.LastDevice) is { Adb: not null, App: not null };

    internal bool AcceptRecovery(AndroidConnectionResult result, string profileId, long expectedRevision)
    {
        bool StillCurrent() => store.IsProfileCurrentAt(profileId, expectedRevision) && ReferenceEquals(result.Devices, CurrentRaw)
            && IsCurrent(result.Device) && store.FindProfile(result.Device)?.Id == profileId;
        string? endpoint = result.Device.IsWifi ? AndroidPhoneProfile.WirelessAddress(result.Device.Serial)
            ?? AndroidPhoneProfile.WirelessAddress(result.WirelessAddress) : null;
        return endpoint == null ? StillCurrent() : store.RememberRecoveredAddress(profileId, endpoint, StillCurrent);
    }

    internal bool CanBindApp(AndroidDevice device) => app?.Session(device)?.Capabilities.Allows(SrapSession.AliasCapability) == true;

    internal async Task BindAppAsync(string adbId, AndroidDevice adbDevice, string appId, AndroidDevice appDevice,
        bool keepAdbSettings, CancellationToken cancel)
    {
        if (adb == null || app == null || !AdbClient.SupportsAliasForward(adbDevice)) throw new SrapException("unsupported");
        var session = app.Session(appDevice) ?? throw new SrapException("stale_session");
        long revision = store.LibraryRevision;
        long capabilityRevision = session.Capabilities.Revision;
        await using var attachment = await adb.CaptureAliasAttachmentAsync(adbDevice, cancel).ConfigureAwait(false);
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        void Validate()
        {
            if (Get(adbDevice).State == AndroidManagedConnectionState.IdentityConflict) throw new SrapException("identity_conflict");
            if (revision != store.LibraryRevision || capabilityRevision != session.Capabilities.Revision || !attachment.IsConnected || !IsCurrent(adbDevice)
                || store.FindProfile(adbDevice)?.Id != adbId || store.FindProfile(appDevice)?.Id != appId
                || !ReferenceEquals(app.Session(appDevice), session)) throw new SrapException("stale_session");
        }
        void Lost() { try { scope.Cancel(); } catch (ObjectDisposedException) { } }
        void OnChange()
        {
            try { Validate(); }
            catch (SrapException) { Lost(); }
        }
        var source = discovery();
        source.Changed += OnChange;
        store.Changed += OnChange;
        attachment.Disconnected += Lost;
        try
        {
            Validate();
            scope.CancelAfter(TimeSpan.FromSeconds(70));
            string? scopeUid = session.Capabilities.Entries.GetValueOrDefault(SrapSession.AliasCapability)?.Limits?.GetValueOrDefault("appUid");
            if (scopeUid != null)
            {
                if (!int.TryParse(scopeUid, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int reportedUid)
                    || reportedUid <= 0 || await adb.ResolveUidAsync(adbDevice, "org.sonicroute.app", scope.Token).ConfigureAwait(false) != reportedUid)
                    throw new SrapException("identity_conflict");
            }
            else
            {
                // Legacy App peers cannot attest their user scope. A single installed Android user is unambiguous.
                string users = await adb.RunAsync(scope.Token, "-s", adbDevice.CommandTarget, "shell", "pm", "list", "users").ConfigureAwait(false);
                var entries = users.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (entries.Length != 2 || entries[0] != "Users:" || !entries[1].StartsWith("UserInfo{0:", StringComparison.Ordinal))
                    throw new SrapException("unsupported");
            }
            Validate();
            await app.BindAliasAsync(session, appDevice.Serial, adbId, attachment, Validate,
                check => store.MergeVerifiedAppAlias(adbId, appId, appDevice.Serial, revision, keepAdbSettings, check, migrateApp),
                scope.Token).ConfigureAwait(false);
        }
        catch (SrapException ex) when (ex.Code == "canceled" && !cancel.IsCancellationRequested) { Validate(); throw; }
        finally
        {
            attachment.Disconnected -= Lost;
            store.Changed -= OnChange;
            source.Changed -= OnChange;
        }
        Revoke(appId);
    }

    internal void SelectAppTransport(string id, string fingerprint, bool? preferApp)
    {
        store.SetAppTransportPreference(id, fingerprint, preferApp);
        if (preferApp == null) app?.Close(id);
    }

    internal void SetConnectionPolicy(string id, AndroidConnectionPolicy policy)
    {
        store.SetConnectionPolicy(id, policy);
        if (policy == AndroidConnectionPolicy.AppOnly) Revoke(id);
        if (policy == AndroidConnectionPolicy.AdbOnly) app?.Close(id);
    }

    internal void SetAdbBindingRevoked(string id, bool revoked)
    {
        store.SetAdbBindingRevoked(id, revoked);
        if (revoked) Revoke(id);
    }

    internal CancellationToken OperationToken(AndroidDevice device)
    {
        if (device.IsApp) return IsCurrent(device) && app?.Session(device) is { } session ? session.Token : new CancellationToken(true);
        var profile = Get(device).Profile;
        if (profile == null) return new CancellationToken(true);
        lock (_operationLifetimes)
        {
            if (!IsCurrent(device)) return new CancellationToken(true);
            var key = (profile.Id, device);
            if (!_operationLifetimes.TryGetValue(key, out var lifetime))
                _operationLifetimes[key] = lifetime = new();
            return lifetime.Token;
        }
    }

    internal CancellationToken AudioOperationToken(AndroidDevice device) => OperationToken(device);

    private void Revoke(string profileId) => RetireOperations((id, _) => id == profileId);

    private void RetireOperations(Func<string, AndroidDevice, bool> retire)
    {
        List<CancellationTokenSource> expired = [];
        lock (_operationLifetimes)
        {
            foreach (var pair in _operationLifetimes.Where(p => retire(p.Key.ProfileId, p.Key.Attachment)).ToArray())
            {
                _operationLifetimes.Remove(pair.Key);
                expired.Add(pair.Value);
            }
        }
        foreach (var lifetime in expired)
            using (lifetime) lifetime.Cancel();
    }

    internal bool AwaitingDiscovery(AndroidDevice device) =>
        CurrentRaw == null && Get(device) is { Profile: not null, State: AndroidManagedConnectionState.Unknown };

    private static IEnumerable<string> RetirementKeys(AndroidDevice device) =>
        [AndroidDeviceIdentity.Key(device), (device.IsApp ? "app-serial:" : "serial:") + device.Serial];
    private bool IsRetiring(AndroidDevice device)
    { lock (_retiring) return RetirementKeys(device).Any(_retiring.ContainsKey); }
    internal void BeginRetirement(IEnumerable<AndroidDevice> aliases)
    {
        lock (_retiring)
            foreach (string key in aliases.SelectMany(RetirementKeys).Distinct(StringComparer.Ordinal))
                _retiring[key] = _retiring.GetValueOrDefault(key) + 1;
    }
    internal void CompleteRetirement(IEnumerable<AndroidDevice> aliases)
    {
        lock (_retiring)
            foreach (string key in aliases.SelectMany(RetirementKeys).Distinct(StringComparer.Ordinal))
                if (_retiring.TryGetValue(key, out int count))
                {
                    if (count == 1) _retiring.Remove(key);
                    else _retiring[key] = count - 1;
                }
    }

    internal void ObserveCurrent()
    {
        var raw = CurrentRaw;
        if (raw == null) return;
        RetireOperations((_, device) => !IsCurrent(device));
        long revision = Revision;
        var profiles = store.Profiles;
        var safe = raw.Where(d => d.State == "device" && !IsRetiring(d) && !IsAmbiguous(d, raw) && !store.IsRemoved(d) && !store.HasConflictingIdentity(d)
            && AndroidDeviceIdentity.StableKey(d) != null
            && (d.ConnectionTarget == null || d.HardwareId != null)
            && ((!d.IsWifi && !store.HasUnresolvedRemovals && !profiles.Any(p => p.LastDevice != null && AndroidDeviceIdentity.StableKey(p.LastDevice) == null))
                || profiles.Any(p => AndroidDeviceIdentity.SamePhysicalDevice(p.LastDevice, d)))
            && !profiles.Any(p => p.LastDevice is { } saved && (
                // Endpoint-only legacy settings require an explicit rebind; passive
                // enrichment cannot silently resurrect archived preferences.
                saved.Serial == d.Serial && AndroidDeviceIdentity.StableKey(saved) == null
                || AndroidDeviceIdentity.Key(saved) == AndroidDeviceIdentity.Key(d) && !VerifiedMatch(saved, d))))
            .GroupBy(AndroidDeviceIdentity.Key, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(d => profiles.Any(p => AndroidDeviceIdentity.SamePhysicalDevice(p.LastDevice, d)
                && p.LastDevice!.Serial == d.Serial)).ThenBy(d => d.IsWifi).ThenBy(d => d.Serial, StringComparer.Ordinal).First()).ToArray();
        store.ObserveManagedDevices(safe, revision, () => ReferenceEquals(raw, CurrentRaw));
    }

    internal bool Admit(AndroidConnectionResult result, long expectedRevision, string? expectedProfileId = null, bool requireCurrent = false, bool restoreAdbBinding = false)
    {
        var live = result.Device;
        if (live.State != "device" || IsRetiring(live) || IsAmbiguous(live, result.Devices)
            || live.ConnectionTarget != null && live.HardwareId == null
            || !result.Devices.Any(d => d.State == "device" && AndroidDeviceIdentity.SameTransport(d, live))) return false;
        AndroidDevice? alias = null;
        string? selected = expectedProfileId;
        if (expectedProfileId == null && AndroidDeviceIdentity.StableKey(live) != null)
        {
            var unresolved = store.Profiles.Where(p => p.LastDevice != null && AndroidDeviceIdentity.StableKey(p.LastDevice) == null)
                .Select(p => (Profile: p, Alias: result.Devices.FirstOrDefault(d => d.State == "device"
                    && p.LastDevice!.ConnectionTarget != null && p.LastDevice.ConnectionTarget == d.ConnectionTarget
                    && AndroidDeviceIdentity.SameTransport(d, p.LastDevice) && AndroidDeviceIdentity.SamePhysicalDevice(d, live)
                    && !IsAmbiguous(d, result.Devices)))).Where(x => x.Alias != null).ToArray();
            if (unresolved.Length > 1) return false;
            if (unresolved.Length == 1) { expectedProfileId = unresolved[0].Profile.Id; alias = unresolved[0].Alias; }
        }
        return store.BindExplicit(live, expectedProfileId, expectedRevision, migrate, alias,
            requireCurrent ? () => ReferenceEquals(result.Devices, CurrentRaw) && !IsRetiring(live)
                && (selected == null || store.Profile.Id == selected) : null, result.WirelessAddress, restoreAdbBinding);
    }

    internal bool Remove(string profileId, out IReadOnlyList<AndroidDevice> aliases)
    {
        var profile = store.Profiles.FirstOrDefault(p => p.Id == profileId);
        var saved = profile?.LastDevice;
        if (saved == null) { aliases = []; return false; }
        // Capture all verified aliases for both tombstones and owned-session cleanup.
        aliases = saved.IsApp ? [saved] : (CurrentRaw ?? discovery().Devices ?? []).Where(d => VerifiedMatch(saved, d)
            || saved.ConnectionTarget != null && AndroidDeviceIdentity.SameTransport(saved, d)).Append(saved).Distinct().ToArray();
        if (!saved.IsApp && profile?.AppPublicKeySha256 is { } pin && store.HasUniqueAppOwner(profileId, pin))
        {
            var appOnly = new AndroidDevice(pin, saved.Name, "offline", true) { IsApp = true };
            aliases = app?.Resolve(profile) is { } bound ? [.. aliases, bound, appOnly] : [.. aliases, appOnly];
        }
        BeginRetirement(aliases);
        if (!saved.IsApp) discovery().RetirePendingScan();
        try
        {
            if (!store.RemoveDevice(profileId, aliases)) { CompleteRetirement(aliases); return false; }
        }
        catch { CompleteRetirement(aliases); throw; }
        Revoke(profileId);
        return true;
    }

    internal void SetDisconnected(AndroidDevice device, bool value)
    {
        if (value && !device.IsApp) discovery().RetirePendingScan();
        store.SetDisconnected(device, value);
        if (value && store.FindProfile(device) is { } profile) Revoke(profile.Id);
    }
}
