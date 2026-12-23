using System.Diagnostics;
using System.Net;
using System.Text.Json;
using SonicRoute.Core;

namespace SonicRoute.AndroidAudio;

public enum AndroidConnectionPolicy { Automatic, PreferAdb, PreferApp, AdbOnly, AppOnly }

public sealed record AndroidPhoneProfile(string Name, AndroidDevice? LastDevice, IReadOnlyList<AndroidApp> RetainedApps)
{
    internal Dictionary<string, JsonElement>? AdditionalFields { get; init; }
    public string ReceiveFolder { get; init; } = AndroidFileTransfer.Downloads;
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public IReadOnlyList<string> DisabledSmartVolumeApps { get; init; } = Array.Empty<string>();
    public IReadOnlyList<AndroidApp> QuickPanelApps { get; init; } = RetainedApps;
    public IReadOnlyList<AndroidOutputSink> OutputSinks { get; init; } = [AndroidOutputSink.DefaultSpeaker];
    public bool ManuallyDisconnected { get; init; }
    public string? LastWirelessAddress { get; init; }
    internal string? AppPublicKeySha256 { get; init; }
    internal string? LastAppAddress { get; init; }
    internal bool AppTrustRevoked { get; init; }
    public AndroidConnectionPolicy ConnectionPolicy { get; init; }
    internal bool PreferAppTransport => ConnectionPolicy is AndroidConnectionPolicy.PreferApp or AndroidConnectionPolicy.AppOnly;
    internal bool? DefaultSmartVolume { get; init; }
    public bool AdbBindingRevoked { get; init; }
    public bool AdbWirelessPairingRequired { get; init; }
    public bool CompatibilityReporting { get; init; }

    internal static string? WirelessAddress(string? serial) =>
        serial != null ? AndroidWirelessConnection.NormalizeEndpoint(serial) : null;

    internal AndroidPhoneProfile WithDevice(AndroidDevice device, string? wirelessAddress = null) => this with
    {
        LastDevice = device,
        LastWirelessAddress = (device.IsWifi ? WirelessAddress(device.Serial) ?? WirelessAddress(wirelessAddress) : null)
            ?? LastWirelessAddress ?? (LastDevice is { IsWifi: true } prior ? WirelessAddress(prior.Serial) : null),
        AdbWirelessPairingRequired = !(device.IsWifi && device.State == "device") && AdbWirelessPairingRequired
    };

    // An address is only a hint. Keep the selected phone's identity for the
    // handshake, including when an old USB-only record must rely on mDNS.
    internal AndroidDevice? WirelessReconnectTarget(bool discoverFromUsb)
    {
        if (LastDevice?.IsApp == true) return null;
        if (LastDevice is not { } saved || saved.IsWifi) return LastDevice;
        if ((!discoverFromUsb && LastWirelessAddress == null) || AndroidDeviceIdentity.StableKey(saved) == null) return null;
        return saved with { IsWifi = true, Serial = LastWirelessAddress ?? "",
            HardwareId = string.IsNullOrWhiteSpace(saved.HardwareId) ? saved.Serial : saved.HardwareId,
            State = "offline", TransportId = null, ConnectionTarget = null };
    }
}

internal sealed record AndroidSavedConnection(string Name, AndroidDevice Device, string Address);

/// <summary>Independent phone libraries and a persisted selection; no discovery or idle work.</summary>
public sealed partial class AndroidPhoneStore
{
    private readonly object _gate = new();
    private readonly Func<string>? _defaultName;
    private sealed record State(IReadOnlyList<AndroidPhoneProfile> Profiles, string SelectedId,
        IReadOnlyList<AndroidDevice>? RemovedDevices = null, IReadOnlyList<AndroidPhoneProfile>? RemovedProfiles = null,
        Dictionary<string, JsonElement>? AdditionalFields = null);
    private State _state;
    private Task _save = Task.CompletedTask;
    private bool _writing;
    private long _revision;
    private long _managementRevision, _selectionRevision;
    internal long SelectionRevision { get { lock (_gate) return _selectionRevision; } }
    private readonly Dictionary<string, long> _profileRevisions = new(StringComparer.Ordinal);
    private bool _loadedSafely = true;
    private bool _legacyFormat;
    internal long ManagementRevision { get { lock (_gate) return _managementRevision; } }
    internal bool IsProfileCurrentAt(string id, long revision)
    {
        lock (_gate) return revision >= _profileRevisions.GetValueOrDefault(id) && revision <= _managementRevision
            && _state.Profiles.Any(p => p.Id == id);
    }
    internal long LibraryRevision { get { lock (_gate) return _revision; } }
    internal bool HasUnresolvedRemovals { get { lock (_gate) return _state.RemovedDevices?.Any(d => AndroidDeviceIdentity.StableKey(d) == null) == true; } }
    public string FilePath { get; }
    public event Action? Changed;
    public event Action? DisplayNamesChanged;
    public event Action? OutputsChanged;
    public IReadOnlyList<AndroidPhoneProfile> Profiles { get { lock (_gate) return _state.Profiles; } }
    public AndroidPhoneProfile Profile { get { lock (_gate) return _state.Profiles.First(p => p.Id == _state.SelectedId); } }
    internal bool AppSmartVolumeEnabled => Profile.DefaultSmartVolume ?? true;

    public AndroidPhoneStore(string filePath) : this(filePath, null) { }

    public AndroidPhoneStore(string filePath, Func<string>? defaultName)
    {
        FilePath = Path.GetFullPath(filePath);
        _defaultName = defaultName;
        var draft = new AndroidPhoneProfile("", null, Array.Empty<AndroidApp>());
        _state = new(Array.AsReadOnly(new[] { draft }), draft.Id);
        string backup = FilePath + ".bak";
        bool hasPrimary = File.Exists(FilePath), hasBackup = File.Exists(backup);
        if (!hasPrimary && !hasBackup) return;
        _loadedSafely = false;
        if (hasPrimary && TryLoadState(FilePath, out var loaded, out bool legacy))
        {
            _state = loaded;
            _loadedSafely = true;
            _legacyFormat = legacy;
            return;
        }
        if (hasBackup && TryLoadState(backup, out loaded, out legacy))
        {
            // A backup can predate revocation of either channel. Keep preferences pending explicit recovery.
            _state = loaded with { Profiles = Array.AsReadOnly(loaded.Profiles.Select(p =>
                WithoutAppTrust(p) with { AdbBindingRevoked = p.LastDevice?.IsApp == false }).ToArray()) };
            _loadedSafely = true;
            _legacyFormat = legacy;
        }
    }

    private static bool TryLoadState(string path, out State loaded, out bool legacy)
    {
        loaded = default!;
        legacy = false;
        try
        {
            if (new FileInfo(path).Length > 32 * 1024 * 1024) return false;
            using var file = File.OpenRead(path);
            using var json = JsonDocument.Parse(file);
            int version = json.RootElement.GetProperty("Version").GetInt32();
            AndroidPhoneProfile[] profiles; string? selected;
            Dictionary<string, JsonElement>? additionalFields;
            IReadOnlyList<AndroidDevice>? removed = null;
            IReadOnlyList<AndroidPhoneProfile>? removedProfiles = null;
            if (version == 1)
            {
                var saved = json.RootElement.Deserialize(AndroidSettingsJsonContext.Default.LegacyFile);
                if (saved?.Apps == null) return false;
                additionalFields = saved.AdditionalFields;
                profiles = [LoadProfile(new(Guid.NewGuid().ToString("N"), saved.Name, saved.Device, saved.Apps, saved.DisabledSmartVolumePackages))];
                selected = profiles[0].Id;
            }
            else if (version is 2 or 3)
            {
                var saved = json.RootElement.Deserialize(AndroidSettingsJsonContext.Default.PhoneFile);
                if (saved?.Phones == null || saved.Phones.Length is < 1 or > 32) return false;
                profiles = saved.Phones.Select(p => LoadProfile(p, saved.AppSmartVolumeEnabled)).DistinctBy(p => p.Id).ToArray();
                additionalFields = saved.AdditionalFields;
                selected = saved.SelectedId;
                removed = Array.AsReadOnly((saved.RemovedDevices ?? []).Where(d => d != null && !string.IsNullOrWhiteSpace(d.Serial)
                    && d.Serial.Length <= 512 && (d.HardwareId?.Length ?? 0) <= 128)
                    .DistinctBy(d => (AndroidDeviceIdentity.Key(d), d.Serial)).ToArray());
                if (saved.RemovedProfiles is { Length: > 0 } archived)
                    removedProfiles = LoadRemovedProfiles(archived, saved.AppSmartVolumeEnabled);
            }
            else return false;
            loaded = new(Array.AsReadOnly(profiles), profiles.FirstOrDefault(p => p.Id == selected)?.Id ?? profiles[0].Id,
                removed, removedProfiles, additionalFields);
            legacy = version < 3;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException)
        { Trace.WriteLine("Phone library: " + ex.Message); return false; }
    }

    private static IReadOnlyList<AndroidPhoneProfile> LoadRemovedProfiles(SavedPhone[] saved, bool? legacyAppSmartVolume)
    {
        var profiles = new Dictionary<string, AndroidPhoneProfile>(StringComparer.Ordinal);
        foreach (var item in saved)
        {
            if (item?.Device is not { } device || string.IsNullOrWhiteSpace(device.Serial) || device.Serial.Length > 512
                || (device.HardwareId?.Length ?? 0) > 128) continue;
            try { var profile = WithoutAppTrust(LoadProfile(item, legacyAppSmartVolume)); profiles[profile.Id] = profile; }
            catch (ArgumentException ex) { Trace.WriteLine("Removed phone preferences: " + ex.Message); }
        }
        return Array.AsReadOnly(profiles.Values.ToArray());
    }
    private static AndroidPhoneProfile LoadProfile(SavedPhone saved, bool? legacyAppSmartVolume = null)
    {
        if (saved == null || string.IsNullOrEmpty(saved.Id) || saved.Id.Length > 128 || saved.Apps == null) throw new ArgumentException("Invalid phone library.");
        saved.AdditionalFields?.Remove("PcListenFingerprint");
        string? appFingerprint = NormalizeAppFingerprint(saved.AppPublicKeySha256);
        if (saved.Device is { IsApp: true } savedApp && (appFingerprint == null || savedApp.Serial != appFingerprint))
            throw new ArgumentException("Conflicting App identity in phone library.");
        if (saved.Device?.AndroidUserId is < 0 or > 21474) throw new ArgumentException("Invalid Android user in phone library.");
        var apps = saved.Apps.Take(1000).Where(a => a != null).DistinctBy(a => a.Package).ToArray();
        foreach (var app in apps) ValidateApp(app);
        var packages = apps.Select(a => a.Package).ToHashSet(StringComparer.Ordinal);
        return WithQuickPanelApps(new(CleanName(saved.Name), saved.Device, Array.AsReadOnly(apps))
        {
            Id = saved.Id,
            AdditionalFields = saved.AdditionalFields,
            AppPublicKeySha256 = appFingerprint,
            LastAppAddress = saved.LastAppAddress != null && System.Net.IPEndPoint.TryParse(saved.LastAppAddress, out var appAddress) && appAddress.Port > 0
                ? appAddress.ToString() : null,
            AppTrustRevoked = saved.AppTrustRevoked,
            ConnectionPolicy = saved.ConnectionPolicy is { } policy && Enum.IsDefined(policy) ? policy
                : saved.PreferAppTransport ? AndroidConnectionPolicy.PreferApp : AndroidConnectionPolicy.Automatic,
            // A legacy shared choice applies only to App identities already in this file.
            DefaultSmartVolume = saved.DefaultSmartVolume ?? (appFingerprint != null ? legacyAppSmartVolume : null),
            CompatibilityReporting = saved.CompatibilityReporting,
            AdbBindingRevoked = saved.AdbBindingRevoked,
            AdbWirelessPairingRequired = saved.AdbWirelessPairingRequired,
            ManuallyDisconnected = saved.ManuallyDisconnected,
            LastWirelessAddress = AndroidPhoneProfile.WirelessAddress(saved.LastWirelessAddress)
                ?? (saved.Device is { IsWifi: true } wifi ? AndroidPhoneProfile.WirelessAddress(wifi.Serial) : null),
            ReceiveFolder = AndroidFileTransfer.IsSharedPath(saved.ReceiveFolder) ? saved.ReceiveFolder! : AndroidFileTransfer.Downloads,
            DisabledSmartVolumeApps = Array.AsReadOnly((saved.DisabledSmartVolumePackages ?? []).Take(1000).Where(packages.Contains).Distinct(StringComparer.Ordinal).ToArray())
        });
    }
    private static string CleanName(string? value) => string.IsNullOrWhiteSpace(value) ? "" : value.Trim()[..Math.Min(value.Trim().Length, 64)];
    private static void ValidateApp(AndroidApp app)
    {
        AdbClient.ValidatePackage(app.Package);
        if (app.IconPng?.Length > 131072 || app.Name == null || app.Name.Length > 1024 || app.Uid < 0) throw new ArgumentException("Invalid phone application.");
    }
    public AndroidPhoneProfile? FindProfile(AndroidDevice device)
    {
        lock (_gate)
        {
            var matches = _state.Profiles.Where(p => OwnsDevice(p, device)).Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }
    }
    internal static bool OwnsDevice(AndroidPhoneProfile profile, AndroidDevice device) => device.IsApp
        ? profile.AppPublicKeySha256 == device.Serial && (device.BoundAdbKey == null ||
            profile.LastDevice is { IsApp: false } adb && AndroidDeviceIdentity.Key(adb) == device.BoundAdbKey)
        : AndroidDeviceIdentity.MatchesSavedDevice(profile.LastDevice, device) &&
            (AndroidDeviceIdentity.StableKey(profile.LastDevice) != null || AndroidDeviceIdentity.StableKey(device) == null ||
             SameLiveEndpoint(profile.LastDevice, device));

    private static bool SameLiveEndpoint(AndroidDevice? saved, AndroidDevice live) =>
        saved?.ConnectionTarget != null && live.ConnectionTarget == saved.ConnectionTarget && AndroidDeviceIdentity.SameTransport(saved, live);

    internal bool HasUniqueAppOwner(string profileId, string fingerprint)
    {
        lock (_gate) return _state.Profiles.Any(p => p.Id == profileId && p.AppPublicKeySha256 == fingerprint)
            && !_state.Profiles.Any(p => p.Id != profileId && p.AppPublicKeySha256 == fingerprint)
            && !(_state.RemovedProfiles ?? []).Any(p => p.AppPublicKeySha256 == fingerprint)
            && !(_state.RemovedDevices ?? []).Any(d => d.IsApp && d.Serial == fingerprint);
    }
    public string GetProfileDisplayName(AndroidPhoneProfile profile) => profile.Name.Length != 0
        ? profile.Name : _defaultName?.Invoke() ?? profile.LastDevice?.Name ?? "Android";
    public string GetDisplayName(AndroidDevice device) => FindProfile(device) is { } profile ? GetProfileDisplayName(profile) : device.Name;
    internal IReadOnlyList<AndroidSavedConnection> FindWirelessConnectionCandidates(IReadOnlyList<AndroidMdnsService> services,
        IReadOnlyList<AndroidDevice> connectedDevices)
    {
        if (services.Count == 0 && connectedDevices.Count == 0) return [];
        State state;
        lock (_gate) state = _state;

        var profiles = state.Profiles.Concat(state.RemovedProfiles ?? [])
            .Where(p => p.LastDevice is { } device && !string.IsNullOrWhiteSpace(device.Serial)).ToArray();
        var names = profiles.ToLookup(p => AndroidDeviceIdentity.Key(p.LastDevice!), StringComparer.OrdinalIgnoreCase);
        var wireless = profiles.Select(p => p.LastDevice!).Concat(state.RemovedDevices ?? []).Where(d => d.IsWifi).ToArray();
        var savedByIdentity = wireless.ToLookup(AndroidDeviceIdentity.Key, StringComparer.OrdinalIgnoreCase);
        var savedBySerial = wireless.ToLookup(d => d.Serial.TrimEnd('.'), StringComparer.OrdinalIgnoreCase);
        var found = new List<AndroidSavedConnection>();
        var seen = new HashSet<(string Identity, string Address)>();
        void AddCandidate(AndroidDevice device, string address)
        {
            if (!IPEndPoint.TryParse(address, out var endpoint) || endpoint.Port == 0) return;
            address = endpoint.ToString();
            string identity = AndroidDeviceIdentity.Key(device);
            if (!seen.Add((identity, address))) return;
            string name = names[identity].FirstOrDefault()?.Name ?? (string.IsNullOrWhiteSpace(device.Name) ? address : device.Name);
            found.Add(new(name, device, address));
        }

        // A ready ADB transport can supply the current address even when mDNS is silent or stale.
        foreach (var connected in connectedDevices)
        {
            if (!connected.IsWifi || connected.State != "device" || AndroidDeviceIdentity.StableKey(connected) is not { } key) continue;
            if (savedByIdentity[key].FirstOrDefault() is { } saved) AddCandidate(saved, connected.Serial);
        }
        foreach (var service in services)
        {
            if (AndroidDeviceIdentity.WirelessServiceIdentity(service) is not { } advertised) continue;
            var device = savedBySerial[advertised.Serial].FirstOrDefault()
                ?? savedBySerial[advertised.Serial + ".local"].FirstOrDefault()
                ?? savedByIdentity[AndroidDeviceIdentity.Key(advertised)].FirstOrDefault();
            if (device != null) AddCandidate(device, service.Address);
        }
        return found;
    }

    public bool IsSmartVolumeEnabled(AndroidDevice? device, string package)
    {
        lock (_gate)
        {
            var profile = device == null ? Profile : FindProfile(device);
            if (profile != null && profile.RetainedApps.Any(a => a.Package == package))
                return !profile.DisabledSmartVolumeApps.Contains(package, StringComparer.Ordinal);
            return profile?.DefaultSmartVolume ?? true;
        }
    }
    internal void SetAppSmartVolume(bool enabled) => ChangeProfile(null, p => p with { DefaultSmartVolume = enabled });
    public bool SelectProfile(string id)
    {
        bool found = false;
        Change(state => { found = state.Profiles.Any(p => p.Id == id); return found && state.SelectedId != id ? state with { SelectedId = id } : state; });
        return found;
    }
    public void Rename(string name) => ChangeProfile(null, p => p with { Name = CleanName(name) });
    internal bool RememberRecoveredAddress(string id, string address, Func<bool> stillCurrent)
    {
        bool accepted = false;
        ChangeProfile(id, profile =>
        {
            if (profile.ManuallyDisconnected || !stillCurrent()) return profile;
            accepted = true;
            return profile.LastWirelessAddress == address ? profile : profile with { LastWirelessAddress = address };
        });
        return accepted;
    }
    private static bool IsRemoved(State state, AndroidDevice device) =>
        state.RemovedDevices?.Any(d => AndroidDeviceIdentity.MatchesSavedDevice(d, device)) == true;
    public bool IsRemoved(AndroidDevice device) { lock (_gate) return IsRemoved(_state, device); }
    internal bool HasConflictingIdentity(AndroidDevice device)
    {
        lock (_gate) return _state.Profiles.Concat(_state.RemovedProfiles ?? []).Any(p => p.LastDevice is { } saved
            && AndroidDeviceIdentity.Key(saved) == AndroidDeviceIdentity.Key(device)
            && (AndroidDeviceIdentity.ConflictingEvidence(saved, device)
                || saved.IdentityFingerprint != null && device.IdentityFingerprint == null));
    }

    internal void MergeVerifiedAppAlias(string adbId, string appId, string fingerprint, long revision, bool keepAdbSettings,
        Action validate, Func<AndroidDevice, AndroidDevice, bool, Action?>? migrate)
    {
        Action? rollback = null;
        try { Change(state =>
        {
            validate();
            if (_revision != revision) throw new SrapException("stale_session");
            var target = state.Profiles.FirstOrDefault(p => p.Id == adbId);
            var source = state.Profiles.FirstOrDefault(p => p.Id == appId);
            if (target?.LastDevice is not { IsApp: false } adb || source?.LastDevice is not { IsApp: true } app
                || target.ManuallyDisconnected || source.ManuallyDisconnected || target.AdbBindingRevoked) throw new SrapException("stale_session");
            if (source.AppTrustRevoked) throw new SrapException("permission_lost");
            if (!SrapInvite.IsFingerprint(fingerprint) || NormalizeAppFingerprint(fingerprint) != fingerprint || target.AppPublicKeySha256 != null
                || source.AppPublicKeySha256 != fingerprint || app.Serial != fingerprint || adb.HardwareId == null
                || IsRemoved(state, adb) || IsRemoved(state, app)
                || state.Profiles.Where(p => p.Id != adbId && p.Id != appId).Concat(state.RemovedProfiles ?? [])
                    .Any(p => p.AppPublicKeySha256 == fingerprint || AndroidDeviceIdentity.MatchesSavedDevice(p.LastDevice, adb)))
                throw new SrapException("identity_conflict");
            var apps = target.RetainedApps.Concat(source.RetainedApps).DistinctBy(a => a.Package).ToArray();
            if (apps.Length > 1000) throw new SrapException("identity_conflict");
            var first = keepAdbSettings ? target : source;
            var second = keepAdbSettings ? source : target;
            var firstPackages = first.RetainedApps.Select(a => a.Package).ToHashSet(StringComparer.Ordinal);
            var disabled = first.DisabledSmartVolumeApps.Concat(second.DisabledSmartVolumeApps.Where(p => !firstPackages.Contains(p))).ToArray();
            var extensions = new Dictionary<string, JsonElement>(second.AdditionalFields ?? []);
            foreach (var entry in first.AdditionalFields ?? []) extensions[entry.Key] = entry.Value;
            var merged = WithQuickPanelApps(target with
            {
                AppPublicKeySha256 = fingerprint, LastAppAddress = source.LastAppAddress, AppTrustRevoked = false,
                Name = first.Name.Length != 0 ? first.Name : second.Name,
                ConnectionPolicy = first.ConnectionPolicy,
                CompatibilityReporting = first.CompatibilityReporting,
                DefaultSmartVolume = first.DefaultSmartVolume ?? second.DefaultSmartVolume,
                RetainedApps = Array.AsReadOnly(apps), DisabledSmartVolumeApps = Array.AsReadOnly(disabled),
                ReceiveFolder = first.ReceiveFolder != AndroidFileTransfer.Downloads ? first.ReceiveFolder : second.ReceiveFolder,
                AdditionalFields = extensions.Count == 0 ? null : extensions
            });
            rollback = migrate?.Invoke(app, adb, keepAdbSettings);
            validate();
            return state with { Profiles = Array.AsReadOnly(state.Profiles.Where(p => p.Id != appId)
                    .Select(p => p.Id == adbId ? merged : p).ToArray()),
                SelectedId = state.SelectedId == appId ? adbId : state.SelectedId };
        }, durable: true, management: true, beforeCommit: validate); }
        catch { rollback?.Invoke(); throw; }
    }

    // A paired App may have its own profile until a dual-channel proof permits migration
    // into an existing ADB profile. Endpoint, model and name are never identity evidence.
    internal AndroidPhoneProfile RegisterApp(string fingerprint, System.Net.IPEndPoint endpoint, long revision)
    {
        fingerprint = NormalizeAppFingerprint(fingerprint) ?? throw new SrapException("identity_conflict");
        AndroidPhoneProfile? added = null;
        Change(state =>
        {
            if (_managementRevision != revision) return state;
            var active = state.Profiles.Where(p => p.AppPublicKeySha256 == fingerprint).ToArray();
            var archived = (state.RemovedProfiles ?? []).Where(p => p.AppPublicKeySha256 == fingerprint).ToArray();
            if (active.Length + archived.Length > 1 || archived.Any(p => p.LastDevice?.IsApp != true)) return state;
            // Fresh App pairing authenticates the App peer, but cannot renew a revoked ADB alias.
            var revokedAlias = active.FirstOrDefault(p => p.AppTrustRevoked && p.LastDevice?.IsApp == false);
            var previous = active.FirstOrDefault(p => p != revokedAlias) ?? archived.FirstOrDefault()
                ?? state.Profiles.FirstOrDefault(p => p.LastDevice == null);
            if (state.Profiles.Count >= 32 && (previous == null || !state.Profiles.Contains(previous)))
                throw AndroidError.WithCode(new InvalidOperationException("Too many phones."), AndroidErrorCode.MaxSavedPhones);
            var saved = new AndroidDevice(fingerprint, "SonicRoute", "offline", true) { IsApp = true };
            var current = (previous ?? new("", null, [])) with
            {
                LastDevice = previous?.LastDevice is { IsApp: false } bound ? bound : saved,
                AppPublicKeySha256 = fingerprint, LastAppAddress = endpoint.ToString(),
                ManuallyDisconnected = false, AppTrustRevoked = false
            };
            var phones = state.Profiles.Contains(previous!)
                ? state.Profiles.Select(p => p.Id == current.Id ? current : p).ToArray()
                : state.Profiles.Append(current).ToArray();
            if (revokedAlias != null)
                phones = phones.Select(p => p.Id == revokedAlias.Id
                    ? p with { AppPublicKeySha256 = null, AppTrustRevoked = false, LastAppAddress = null } : p).ToArray();
            added = current;
            return state with
            {
                Profiles = Array.AsReadOnly(phones), SelectedId = current.Id,
                RemovedDevices = Array.AsReadOnly((state.RemovedDevices ?? []).Where(d => !AndroidDeviceIdentity.MatchesSavedDevice(saved, d)).ToArray()),
                RemovedProfiles = Array.AsReadOnly((state.RemovedProfiles ?? []).Where(p => p.Id != current.Id).ToArray())
            };
        }, durable: true, management: true);
        return added ?? throw new SrapException("identity_conflict");
    }

    internal void RememberAppAddress(string id, string fingerprint, System.Net.IPEndPoint endpoint)
    {
        string address = endpoint.ToString();
        ChangeProfile(id, p => p.AppPublicKeySha256 == fingerprint && !p.AppTrustRevoked && !p.ManuallyDisconnected
            && p.LastAppAddress != address ? p with { LastAppAddress = address } : p);
    }

    private static AndroidPhoneProfile WithoutAppTrust(AndroidPhoneProfile profile) => profile.AppPublicKeySha256 == null ? profile :
        profile with { AppTrustRevoked = true, LastAppAddress = null, ManuallyDisconnected = profile.LastDevice?.IsApp == true || profile.ManuallyDisconnected };

    internal void RevokeAppTrust(string id, string fingerprint) => Change(state =>
    {
        var phones = state.Profiles.Select(p => p.Id == id && p.AppPublicKeySha256 == fingerprint && !p.AppTrustRevoked
            ? WithoutAppTrust(p) : p).ToArray();
        return phones.SequenceEqual(state.Profiles) ? state : state with { Profiles = Array.AsReadOnly(phones) };
    }, durable: true, management: true);

    public void SetCompatibilityReporting(string id, bool enabled) =>
        ChangeProfile(id, profile => profile with { CompatibilityReporting = enabled }, durable: true);

    public void SetConnectionPolicy(string id, AndroidConnectionPolicy policy)
    {
        if (!Enum.IsDefined(policy)) throw new ArgumentOutOfRangeException(nameof(policy));
        ChangeManagementProfile(id, p => p with { ConnectionPolicy = policy });
    }

    internal void SetAdbBindingRevoked(string id, bool revoked) =>
        ChangeManagementProfile(id, p => p with { AdbBindingRevoked = revoked, AdbWirelessPairingRequired = !revoked && p.AdbWirelessPairingRequired });

    internal void SetAdbWirelessPairingRequired(string id, bool required, long? expectedRevision = null) => Change(state =>
    {
        if (expectedRevision is { } revision && !IsProfileCurrentAt(id, revision)) return state;
        var previous = state.Profiles.FirstOrDefault(p => p.Id == id);
        if (previous == null || previous.AdbWirelessPairingRequired == required) return state;
        var next = previous with { AdbWirelessPairingRequired = required };
        return state with { Profiles = Array.AsReadOnly(state.Profiles.Select(p => p.Id == id ? next : p).ToArray()) };
    }, durable: true, management: true);

    private void ChangeManagementProfile(string id, Func<AndroidPhoneProfile, AndroidPhoneProfile> update) =>
        Change(state =>
        {
            var previous = state.Profiles.SingleOrDefault(p => p.Id == id) ?? throw new SrapException("stale_session");
            var next = update(previous);
            return next == previous ? state : state with { Profiles = Array.AsReadOnly(state.Profiles.Select(p => p.Id == id
                ? next : p).ToArray()) };
        }, durable: true, management: true);

    internal void SetAppTransportPreference(string id, string fingerprint, bool? preferApp) => Change(state =>
    {
        var profile = state.Profiles.FirstOrDefault(p => p.Id == id);
        if (profile?.LastDevice is not { IsApp: false } || profile.AppPublicKeySha256 != fingerprint)
            throw new SrapException("stale_session");
        var next = preferApp is { } prefer
            ? profile with { ConnectionPolicy = prefer ? AndroidConnectionPolicy.PreferApp : AndroidConnectionPolicy.PreferAdb }
            : profile with { AppPublicKeySha256 = null, LastAppAddress = null, AppTrustRevoked = false };
        return next == profile ? state : state with { Profiles = Array.AsReadOnly(state.Profiles.Select(p => p.Id == id ? next : p).ToArray()) };
    }, durable: true, management: true);

    internal AndroidPhoneProfile? DetachAppAlias(string adbId, string fingerprint)
    {
        AndroidPhoneProfile? detached = null;
        Change(state =>
        {
            var profile = state.Profiles.FirstOrDefault(p => p.Id == adbId);
            if (profile?.LastDevice is not { IsApp: false } || profile.AppPublicKeySha256 != fingerprint)
                throw new SrapException("stale_session");
            var adbProfile = profile with
            {
                AppPublicKeySha256 = null,
                LastAppAddress = null,
                AppTrustRevoked = false,
                ConnectionPolicy = profile.ConnectionPolicy == AndroidConnectionPolicy.AppOnly
                    ? AndroidConnectionPolicy.Automatic : profile.ConnectionPolicy
            };
            var profiles = state.Profiles.Select(p => p.Id == adbId ? adbProfile : p).ToList();
            if (!profile.AppTrustRevoked)
            {
                if (profiles.Count >= 32)
                    throw AndroidError.WithCode(new InvalidOperationException("Too many phones."), AndroidErrorCode.MaxSavedPhones);
                if (!profiles.Any(p => p.AppPublicKeySha256 == fingerprint)
                    && !(state.RemovedProfiles ?? []).Any(p => p.AppPublicKeySha256 == fingerprint))
                {
                    var saved = new AndroidDevice(fingerprint, "SonicRoute", "offline", true) { IsApp = true };
                    detached = new AndroidPhoneProfile(profile.Name, saved, [])
                    {
                        AppPublicKeySha256 = fingerprint,
                        LastAppAddress = profile.LastAppAddress,
                        ManuallyDisconnected = false,
                        AppTrustRevoked = false,
                        CompatibilityReporting = profile.CompatibilityReporting,
                        DefaultSmartVolume = profile.DefaultSmartVolume
                    };
                    profiles.Add(detached);
                }
            }
            return state with { Profiles = Array.AsReadOnly(profiles.ToArray()) };
        }, durable: true, management: true);
        return detached;
    }

    private static string? NormalizeAppFingerprint(string? fingerprint) =>
        fingerprint?.Length == 64 && fingerprint.All(char.IsAsciiHexDigit) ? fingerprint.ToUpperInvariant() : null;

    // Only an explicit connection/add can restore a removed device. Discovery never does.
    public void RememberDevice(AndroidDevice device) => BindExplicit(device, null, null);

    // Admission is a single durable library transaction. The active profile wins over an
    // archived one; old preferences are copied before committing, never moved/deleted.
    internal bool BindExplicit(AndroidDevice device, string? expectedProfileId, long? expectedRevision,
        Func<AndroidDevice, AndroidDevice, Action?>? migrate = null, AndroidDevice? verifiedAlias = null,
        Func<bool>? stillCurrent = null, string? wirelessAddress = null, bool restoreAdbBinding = false)
    {
        bool accepted = false;
        var rollback = new List<Action>();
        void Migrate(AndroidDevice prior)
        {
            if (migrate?.Invoke(prior, device) is { } undo) rollback.Add(undo);
        }
        try { Change(state =>
        {
            if (expectedRevision is { } revision && (expectedProfileId == null
                    ? revision != _managementRevision : !IsProfileCurrentAt(expectedProfileId, revision))
                || stillCurrent?.Invoke() == false) return state;
            var active = state.Profiles.Where(p => p.LastDevice != null).ToArray();
            var current = expectedProfileId == null
                ? active.FirstOrDefault(p => AndroidDeviceIdentity.SamePhysicalDevice(p.LastDevice, device) || SameLiveEndpoint(p.LastDevice, device)
                    || ReferenceEquals(p.LastDevice, device))
                : active.FirstOrDefault(p => p.Id == expectedProfileId && (AndroidDeviceIdentity.MatchesSavedDevice(p.LastDevice, device)
                    || verifiedAlias != null && AndroidDeviceIdentity.SamePhysicalDevice(device, verifiedAlias)
                        && AndroidDeviceIdentity.MatchesSavedDevice(p.LastDevice, verifiedAlias)));
            if (expectedProfileId != null && current == null) return state;
            if (current?.AdbBindingRevoked == true && (!restoreAdbBinding || device.State != "device" || device.IsApp
                || device.ConnectionTarget == null || device.HardwareId == null || device.IdentityFingerprint == null
                || !AndroidDeviceIdentity.SamePhysicalDevice(current.LastDevice, device))) return state;
            if (current?.LastDevice?.IdentityFingerprint != null && device.IdentityFingerprint != current.LastDevice.IdentityFingerprint)
                return state;
            // A repeated hardware serial with contradictory evidence must never overwrite a library.
            if (HasConflictingIdentity(device)) return state;
            var preserved = (state.RemovedProfiles ?? []).Where(p => AndroidDeviceIdentity.SamePhysicalDevice(p.LastDevice, device)
                || SameLiveEndpoint(p.LastDevice, device)).ToArray();
            var matching = active.Where(p => p.Id == current?.Id || AndroidDeviceIdentity.SamePhysicalDevice(p.LastDevice, device)).ToArray();
            if (matching.Concat(preserved).Any(p => p.LastDevice?.IdentityFingerprint is { } proof && proof != device.IdentityFingerprint))
                return state;
            if (current != null && matching.Length == 1 && preserved.Length == 0 && !IsRemoved(state, device)
                && !current.ManuallyDisconnected && !current.AdbBindingRevoked && current.WithDevice(device, wirelessAddress) == current && state.SelectedId == current.Id)
            { accepted = true; return state; }
            var primary = current ?? matching.FirstOrDefault(p => p.Id == state.SelectedId) ?? matching.FirstOrDefault()
                ?? preserved.FirstOrDefault() ?? state.Profiles.FirstOrDefault(p => p.LastDevice == null)
                ?? new AndroidPhoneProfile("", null, []);
            if (active.Length >= 32 && matching.Length == 0) throw AndroidError.WithCode(new InvalidOperationException("最多可保存 32 台手机。"), AndroidErrorCode.MaxSavedPhones);
            var combined = new[] { primary }.Concat(matching).Concat(preserved).DistinctBy(p => p.Id).ToArray();
            var appAliases = combined.Select(p => p.AppPublicKeySha256).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            if (appAliases.Length > 1) return state;
            var appOwner = matching.FirstOrDefault(p => p.AppPublicKeySha256 != null && !p.AppTrustRevoked);
            bool appRevoked = appAliases.Length != 0 && (appOwner == null || combined.Any(p => p.AppTrustRevoked));
            if (primary.LastDevice is { } prior && AndroidDeviceIdentity.Key(prior) != AndroidDeviceIdentity.Key(device))
                Migrate(prior);
            foreach (var secondary in matching.Concat(preserved).Where(p => p.Id != primary.Id))
                if (secondary.LastDevice is { } alternate && AndroidDeviceIdentity.Key(alternate) != AndroidDeviceIdentity.Key(device)) Migrate(alternate);
            var connected = primary.WithDevice(device, wirelessAddress);
            var merged = WithQuickPanelApps(connected with {
                AdbBindingRevoked = !restoreAdbBinding && connected.AdbBindingRevoked,
                AdbWirelessPairingRequired = !device.IsWifi && connected.AdbWirelessPairingRequired,
                AppPublicKeySha256 = appAliases.FirstOrDefault(),
                AppTrustRevoked = appRevoked, LastAppAddress = appRevoked ? null : appOwner?.LastAppAddress,
                Name = primary.Name.Length != 0 ? primary.Name : combined.FirstOrDefault(p => p.Name.Length != 0)?.Name ?? "",
                LastWirelessAddress = connected.LastWirelessAddress ?? combined.Select(p => p.LastWirelessAddress).FirstOrDefault(a => a != null),
                DefaultSmartVolume = connected.DefaultSmartVolume ?? combined.Select(p => p.DefaultSmartVolume).FirstOrDefault(v => v.HasValue),
                ManuallyDisconnected = false,
                RetainedApps = Array.AsReadOnly(combined.SelectMany(p => p.RetainedApps).DistinctBy(a => a.Package).ToArray()),
                DisabledSmartVolumeApps = Array.AsReadOnly(combined.SelectMany(p => p.DisabledSmartVolumeApps).Distinct(StringComparer.Ordinal).ToArray()),
                ReceiveFolder = primary.ReceiveFolder != AndroidFileTransfer.Downloads ? primary.ReceiveFolder
                    : combined.FirstOrDefault(p => p.ReceiveFolder != AndroidFileTransfer.Downloads)?.ReceiveFolder ?? primary.ReceiveFolder
            });
            var profiles = active.Where(p => !matching.Any(m => m.Id == p.Id) || p.Id == merged.Id)
                .Select(p => p.Id == merged.Id ? merged : p).ToList();
            if (!profiles.Any(p => p.Id == merged.Id)) profiles.Add(merged);
            var removed = (state.RemovedDevices ?? []).Where(d => !AndroidDeviceIdentity.MatchesSavedDevice(d, device)).ToArray();
            var archived = (state.RemovedProfiles ?? []).Where(p => !preserved.Any(m => m.Id == p.Id)).ToArray();
            accepted = true;
            return state with { Profiles = Array.AsReadOnly(profiles.ToArray()), SelectedId = merged.Id,
                RemovedDevices = Array.AsReadOnly(removed), RemovedProfiles = Array.AsReadOnly(archived) };
        }, durable: true, management: true); }
        catch
        {
            for (int i = rollback.Count - 1; i >= 0; --i)
                try { rollback[i](); } catch (Exception ex) { Trace.WriteLine("Phone preference rollback (backup retained): " + ex.Message); }
            throw;
        }
        return accepted;
    }

    internal void SetDisconnected(AndroidDevice device, bool disconnected) => Change(state =>
    {
        var profiles = state.Profiles.Select(p => OwnsDevice(p, device)
            && p.ManuallyDisconnected != disconnected ? p with { ManuallyDisconnected = disconnected } : p).ToArray();
        return profiles.SequenceEqual(state.Profiles) ? state : state with { Profiles = Array.AsReadOnly(profiles) };
    }, durable: true, management: true);
    public void ObserveDevices(IReadOnlyList<AndroidDevice> devices) => Change(state => Upsert(state,
        devices.Where(d => d.State == "device" && !IsRemoved(state, d)
            && !state.Profiles.Any(p => AndroidDeviceIdentity.Key(p.LastDevice ?? d) == AndroidDeviceIdentity.Key(d)
                && AndroidDeviceIdentity.ConflictingEvidence(p.LastDevice, d))), select: false));
    internal void ObserveManagedDevices(IReadOnlyList<AndroidDevice> devices, long revision, Func<bool> stillCurrent) => Change(state =>
    {
        if (revision != _managementRevision || !stillCurrent()) return state;
        return Upsert(state, devices.Where(d => !IsRemoved(state, d)), select: false);
    });
    public bool RemoveDevice(string profileId, IReadOnlyList<AndroidDevice>? aliases = null)
    {
        bool removed = false;
        Change(state =>
        {
            var profile = state.Profiles.FirstOrDefault(p => p.Id == profileId);
            if (profile?.LastDevice is not { } device) return state;
            var known = (aliases ?? []).Where(d => AndroidDeviceIdentity.MatchesSavedDevice(device, d)).Append(device)
                .Select(d => d with { HardwareId = device.HardwareId ?? d.HardwareId, Name = "", State = "offline", TransportId = null }).ToArray();
            var ignored = Array.AsReadOnly((state.RemovedDevices ?? []).Concat(known).DistinctBy(d => (AndroidDeviceIdentity.Key(d), d.Serial)).ToArray());
            var archived = Array.AsReadOnly((state.RemovedProfiles ?? []).Where(p => p.Id != profileId
                && !AndroidDeviceIdentity.MatchesSavedDevice(p.LastDevice, device)).ToArray());
            var remaining = state.Profiles.Where(p => p.Id != profileId).ToArray();
            if (remaining.Length == 0) remaining = [new("", null, Array.Empty<AndroidApp>())];
            removed = true;
            return state with { Profiles = Array.AsReadOnly(remaining),
                SelectedId = state.SelectedId == profileId ? remaining[0].Id : state.SelectedId, RemovedDevices = ignored, RemovedProfiles = archived };
        }, durable: true, management: true);
        return removed;
    }
    private static State Upsert(State state, IEnumerable<AndroidDevice> devices, bool select)
    {
        var profiles = state.Profiles.ToList(); string selected = state.SelectedId; bool changed = false;
        var observed = devices.Where(d => !profiles.Any(p => p.AdbBindingRevoked && OwnsDevice(p, d))).ToArray();
        // Upgrade old endpoint-only records before deduplicating the live transports.
        // Otherwise an mDNS entry arriving before the matching IP entry could create a second library.
        for (int i = 0; i < profiles.Count; ++i)
        {
            var previous = profiles[i].LastDevice;
            var alias = observed.FirstOrDefault(d => d.HardwareId != null && SameLiveEndpoint(previous, d));
            if (alias != null && profiles[i].LastDevice != alias) { profiles[i] = profiles[i].WithDevice(alias); changed = true; }
        }
        foreach (var device in AndroidDeviceIdentity.Distinct(observed))
        {
            int index = profiles.FindIndex(p => AndroidDeviceIdentity.SamePhysicalDevice(p.LastDevice, device)
                || SameLiveEndpoint(p.LastDevice, device) || ReferenceEquals(p.LastDevice, device));
            if (index < 0) index = profiles.FindIndex(p => p.LastDevice == null);
            AndroidPhoneProfile next;
            if (index < 0)
            {
                if (profiles.Count >= 32) throw AndroidError.WithCode(new InvalidOperationException("最多可保存 32 台手机。"), AndroidErrorCode.MaxSavedPhones);
                next = new AndroidPhoneProfile("", null, Array.Empty<AndroidApp>()).WithDevice(device);
                profiles.Add(next); changed = true;
            }
            else
            {
                next = profiles[index].WithDevice(device);
                if (next != profiles[index]) { profiles[index] = next; changed = true; }
            }
            if (select && selected != next.Id) { selected = next.Id; changed = true; }
        }
        foreach (var group in profiles.Where(p => AndroidDeviceIdentity.StableKey(p.LastDevice) != null).GroupBy(p => AndroidDeviceIdentity.Key(p.LastDevice!), StringComparer.Ordinal)
            .Where(g => g.Count() > 1 && !g.Any(a => g.Any(b => AndroidDeviceIdentity.ConflictingEvidence(a.LastDevice, b.LastDevice)))).ToArray())
        {
            var primary = group.FirstOrDefault(p => p.Id == selected) ?? group.First();
            var apps = group.OrderByDescending(p => p.Id == primary.Id).SelectMany(p => p.RetainedApps).DistinctBy(a => a.Package).ToArray();
            var disabledSmart = group.SelectMany(p => p.DisabledSmartVolumeApps).Distinct(StringComparer.Ordinal).ToArray();
            var merged = WithQuickPanelApps(primary with { Name = primary.Name.Length == 0 ? group.FirstOrDefault(p => p.Name.Length != 0)?.Name ?? "" : primary.Name,
                LastWirelessAddress = primary.LastWirelessAddress ?? group.Select(p => p.LastWirelessAddress).FirstOrDefault(a => a != null),
                DefaultSmartVolume = primary.DefaultSmartVolume ?? group.Select(p => p.DefaultSmartVolume).FirstOrDefault(v => v.HasValue),
                RetainedApps = Array.AsReadOnly(apps), DisabledSmartVolumeApps = Array.AsReadOnly(disabledSmart) });
            profiles[profiles.FindIndex(p => p.Id == primary.Id)] = merged;
            profiles.RemoveAll(p => p.Id != primary.Id && group.Any(member => member.Id == p.Id));
            changed = true;
        }
        return changed ? state with { Profiles = Array.AsReadOnly(profiles.ToArray()), SelectedId = selected } : state;
    }
    public void Retain(AndroidApp app) => RetainMany([app]);
    public void RetainMany(IReadOnlyList<AndroidApp> apps)
    {
        foreach (var app in apps) ValidateApp(app);
        if (apps.Count == 0) return;
        ChangeProfile(null, p =>
        {
            if (apps.Count == 1) return p.RetainedApps.Any(a => a.Package == apps[0].Package) ? p
                : p with { RetainedApps = Array.AsReadOnly(p.RetainedApps.Append(apps[0]).ToArray()) };
            var packages = p.RetainedApps.Select(a => a.Package).ToHashSet(StringComparer.Ordinal);
            var added = apps.Where(app => packages.Add(app.Package)).ToArray();
            return added.Length == 0 ? p : p with { RetainedApps = Array.AsReadOnly(p.RetainedApps.Concat(added).ToArray()) };
        });
    }
    public void Remove(string package) => ChangeProfile(null, p => !p.RetainedApps.Any(a => a.Package == package) ? p
        : p with { RetainedApps = Array.AsReadOnly(p.RetainedApps.Where(a => a.Package != package).ToArray()),
            DisabledSmartVolumeApps = p.DisabledSmartVolumeApps.Contains(package)
                ? Array.AsReadOnly(p.DisabledSmartVolumeApps.Where(a => a != package).ToArray()) : p.DisabledSmartVolumeApps });

    internal void MoveRetainedApp(string profileId, string package, string anchorPackage, bool after) => ChangeProfile(profileId, profile =>
    {
        if (package == anchorPackage) return profile;
        int source = -1, anchor = -1;
        for (int i = 0; i < profile.RetainedApps.Count && (source < 0 || anchor < 0); i++)
        {
            string candidate = profile.RetainedApps[i].Package;
            if (candidate == package) source = i;
            else if (candidate == anchorPackage) anchor = i;
        }
        if (source < 0 || anchor < 0) return profile;
        int destination = anchor + (after ? 1 : 0);
        if (source < destination) destination--;
        if (source == destination) return profile;

        var apps = profile.RetainedApps.ToList();
        var moved = apps[source];
        apps.RemoveAt(source);
        apps.Insert(destination, moved);
        return profile with { RetainedApps = apps.AsReadOnly() };
    });

    internal void SetReceiveFolder(string profileId, string folder)
    {
        AndroidFileTransfer.ValidateFolder(folder);
        ChangeProfile(profileId, p => p.ReceiveFolder == folder ? p : p with { ReceiveFolder = folder });
    }

    public void SetSmartVolume(string package, bool enabled)
    {
        AdbClient.ValidatePackage(package);
        ChangeProfile(null, p => !p.RetainedApps.Any(a => a.Package == package) || enabled == !p.DisabledSmartVolumeApps.Contains(package) ? p
            : p with { DisabledSmartVolumeApps = Array.AsReadOnly(enabled
                ? p.DisabledSmartVolumeApps.Where(a => a != package).ToArray() : p.DisabledSmartVolumeApps.Append(package).ToArray()) });
    }
    private static AndroidPhoneProfile WithQuickPanelApps(AndroidPhoneProfile profile) =>
        profile with { QuickPanelApps = profile.RetainedApps };
    public void UpdateMetadata(IReadOnlyList<AndroidApp> apps) => UpdateMetadataCore(null, apps);
    internal void RememberAppIcon(AndroidDevice device, AndroidApp app, CancellationToken attachment)
    {
        if (!device.IsApp || attachment.IsCancellationRequested || app.IconPng is not { Length: > 0 and <= 16384 } png ||
            FindProfile(device) is not { } owner || !owner.RetainedApps.Any(a => a.Package == app.Package)) return;
        ChangeProfile(owner.Id, profile =>
        {
            if (attachment.IsCancellationRequested || profile.AppTrustRevoked || profile.ManuallyDisconnected ||
                !OwnsDevice(profile, device)) return profile;
            for (int i = 0; i < profile.RetainedApps.Count; i++)
            {
                var kept = profile.RetainedApps[i];
                if (kept.Package != app.Package) continue;
                if (png.AsSpan().SequenceEqual(kept.IconPng)) return profile;
                var apps = profile.RetainedApps.ToArray();
                apps[i] = kept with { IconPng = png };
                return profile with { RetainedApps = Array.AsReadOnly(apps) };
            }
            return profile;
        });
    }

    public void UpdateMetadata(AndroidDevice device, IReadOnlyList<AndroidApp> apps)
    {
        string? id = FindProfile(device)?.Id;
        if (id != null) UpdateMetadataCore(id, apps);
    }
    public bool UpdateOutputs(AndroidDevice device, IReadOnlyList<AndroidOutputSink>? outputs)
    {
        var normalized = NormalizeOutputs(outputs);
        bool updated = false;
        lock (_gate)
        {
            int index = _state.Profiles.ToList().FindIndex(p => OwnsDevice(p, device));
            if (index < 0) return false;
            var previous = _state.Profiles[index];
            if (previous.OutputSinks.SequenceEqual(normalized)) return false;
            var profiles = _state.Profiles.ToArray();
            profiles[index] = previous with { OutputSinks = normalized };
            _state = _state with { Profiles = Array.AsReadOnly(profiles) };
            updated = true;
        }
        if (updated)
        {
            OutputsChanged?.Invoke();
            Changed?.Invoke();
        }
        return updated;
    }
    private static IReadOnlyList<AndroidOutputSink> NormalizeOutputs(IReadOnlyList<AndroidOutputSink>? outputs) =>
        AndroidOutputSink.NormalizeList(outputs);
    private void UpdateMetadataCore(string? id, IReadOnlyList<AndroidApp> apps)
    {
        foreach (var app in apps) ValidateApp(app);
        var current = apps.ToDictionary(a => a.Package, StringComparer.Ordinal);
        ChangeProfile(id, p =>
        {
            var updated = p.RetainedApps.Select(a =>
            {
                if (!current.TryGetValue(a.Package, out var nextApp)) return a;
                // SRAP's launcher catalog supplies a label. UID and category are reported by ADB.
                if (nextApp.Uid == 0 && string.IsNullOrEmpty(nextApp.Category) && nextApp.PlatformCategory == -1)
                    nextApp = nextApp with { Uid = a.Uid, Category = a.Category, PlatformCategory = a.PlatformCategory };
                if (a.IconPng != null && (nextApp.IconPng is not { Length: > 0 } || a.IconPng.AsSpan().SequenceEqual(nextApp.IconPng)))
                    nextApp = nextApp with { IconPng = a.IconPng };
                return nextApp;
            }).ToArray();
            bool same = updated.Zip(p.RetainedApps).All(pair => pair.First.Package == pair.Second.Package
                && pair.First.Name == pair.Second.Name && pair.First.Uid == pair.Second.Uid
                && pair.First.Category == pair.Second.Category && pair.First.PlatformCategory == pair.Second.PlatformCategory
                && (ReferenceEquals(pair.First.IconPng, pair.Second.IconPng)
                    || (pair.First.IconPng ?? []).AsSpan().SequenceEqual(pair.Second.IconPng ?? [])));
            return same ? p : p with { RetainedApps = Array.AsReadOnly(updated) };
        });
    }
    private void ChangeProfile(string? id, Func<AndroidPhoneProfile, AndroidPhoneProfile> change, bool durable = false) => Change(state =>
    {
        int index = state.Profiles.ToList().FindIndex(p => p.Id == (id ?? state.SelectedId));
        if (index < 0) return state;
        var previous = state.Profiles[index]; var next = change(previous);
        if (next == previous) return state;
        if (!ReferenceEquals(next.RetainedApps, previous.RetainedApps))
            next = WithQuickPanelApps(next);
        var profiles = state.Profiles.ToArray(); profiles[index] = next;
        return state with { Profiles = Array.AsReadOnly(profiles) };
    }, durable: durable);
    private void Change(Func<State, State> change, bool durable = false, bool management = false, Action? beforeCommit = null)
    {
        bool namesChanged;
        bool outputsChanged;
        lock (_gate)
        {
            if (!_loadedSafely) throw new IOException("Phone library could not be loaded; the original file has been preserved.");
            var next = change(_state); if (next == _state) return;
            if (durable)
            {
                BackupBeforeMigration();
                WriteState(next, beforeCommit);
            }
            namesChanged = !ReferenceEquals(next.Profiles, _state.Profiles)
                && (next.Profiles.Count != _state.Profiles.Count
                    || next.Profiles.Any(p => _state.Profiles.FirstOrDefault(previous => previous.Id == p.Id)?.Name != p.Name));
            outputsChanged = namesChanged || (!ReferenceEquals(next.Profiles, _state.Profiles)
                && next.Profiles.Any(p =>
                {
                    var prev = _state.Profiles.FirstOrDefault(previous => previous.Id == p.Id);
                    return prev == null || (prev.LastDevice == null) != (p.LastDevice == null)
                        || !prev.OutputSinks.SequenceEqual(p.OutputSinks);
                }));
            if (management)
            {
                ++_managementRevision;
                foreach (var previous in _state.Profiles)
                    if (!next.Profiles.Any(p => p.Id == previous.Id)) _profileRevisions.Remove(previous.Id);
                foreach (var profile in next.Profiles)
                    if (!ReferenceEquals(profile, _state.Profiles.FirstOrDefault(p => p.Id == profile.Id)))
                        _profileRevisions[profile.Id] = _managementRevision;
            }
            if (next.SelectedId != _state.SelectedId) ++_selectionRevision;
            _state = next; ++_revision;
            if (!durable && !_writing) { _writing = true; _save = Task.Run(SaveAsync); }
        }
        Notify(Changed);
        if (namesChanged) Notify(DisplayNamesChanged);
        if (outputsChanged) Notify(OutputsChanged);
    }
    private static void Notify(Action? listeners)
    {
        if (listeners == null) return;
        foreach (Action listener in listeners.GetInvocationList())
            try { listener(); } catch (Exception ex) { Trace.WriteLine("Phone library notification: " + ex.Message); }
    }
    private async Task SaveAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(150).ConfigureAwait(false);
                lock (_gate) { WriteState(_state); _writing = false; return; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { lock (_gate) _writing = false; Trace.WriteLine("Save phone library: " + ex.Message); }
    }
    public Task FlushAsync() { lock (_gate) return _save; }
    private void BackupBeforeMigration()
    {
        string backup = FilePath + ".pre-connection-management.bak";
        if (File.Exists(FilePath) && !File.Exists(backup))
            AtomicFile.Write(backup, stream => { using var original = File.OpenRead(FilePath); original.CopyTo(stream); });
    }
    private void WriteState(State state, Action? beforeCommit = null)
    {
        if (_legacyFormat) BackupBeforeMigration();
        var saved = new PhoneFile(3, state.SelectedId, state.Profiles.Select(SaveProfile).ToArray(), state.RemovedDevices?.ToArray(),
            state.RemovedProfiles?.Select(SaveProfile).ToArray()) { AdditionalFields = state.AdditionalFields };
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        AtomicFile.BackupBeforeWrite(FilePath);
        AtomicFile.Write(FilePath, stream => JsonSerializer.Serialize(stream, saved, AndroidSettingsJsonContext.Default.PhoneFile), beforeCommit);
        _legacyFormat = false;
    }
    private static SavedPhone SaveProfile(AndroidPhoneProfile profile) => new(profile.Id, profile.Name, profile.LastDevice,
        profile.RetainedApps.ToArray(), profile.DisabledSmartVolumeApps.ToArray(), profile.ReceiveFolder, profile.ManuallyDisconnected, profile.LastWirelessAddress)
        {
            AdditionalFields = profile.AdditionalFields, AppPublicKeySha256 = profile.AppPublicKeySha256,
            LastAppAddress = profile.LastAppAddress, AppTrustRevoked = profile.AppTrustRevoked, PreferAppTransport = profile.PreferAppTransport,
            CompatibilityReporting = profile.CompatibilityReporting, ConnectionPolicy = profile.ConnectionPolicy, DefaultSmartVolume = profile.DefaultSmartVolume, AdbBindingRevoked = profile.AdbBindingRevoked, AdbWirelessPairingRequired = profile.AdbWirelessPairingRequired
        };
    internal sealed record LegacyFile(int Version, string Name, AndroidDevice? Device, AndroidApp[] Apps, string[]? DisabledSmartVolumePackages = null)
    {
        [System.Text.Json.Serialization.JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
    }
    internal sealed record SavedPhone(string Id, string Name, AndroidDevice? Device, AndroidApp[] Apps, string[]? DisabledSmartVolumePackages = null, string? ReceiveFolder = null, bool ManuallyDisconnected = false, string? LastWirelessAddress = null)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? AppPublicKeySha256 { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? LastAppAddress { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool AppTrustRevoked { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool CompatibilityReporting { get; set; }
        public bool PreferAppTransport { get; set; }
        public AndroidConnectionPolicy? ConnectionPolicy { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public bool? DefaultSmartVolume { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool AdbBindingRevoked { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool AdbWirelessPairingRequired { get; set; }
        [System.Text.Json.Serialization.JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
    }
    internal sealed record PhoneFile(int Version, string SelectedId, SavedPhone[] Phones, AndroidDevice[]? RemovedDevices = null,
        SavedPhone[]? RemovedProfiles = null)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public bool? AppSmartVolumeEnabled { get; set; }
        [System.Text.Json.Serialization.JsonExtensionData]
        public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
    }
}
