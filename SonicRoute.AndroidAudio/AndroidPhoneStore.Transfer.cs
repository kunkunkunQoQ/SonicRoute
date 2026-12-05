using System.Text.Json;

namespace SonicRoute.AndroidAudio;

public sealed partial class AndroidPhoneStore
{
    internal sealed record TransferPhone(string? MatchKey, SavedPhone Preferences);
    internal sealed record TransferLibrary(string SelectedId, TransferPhone[] Phones);

    internal byte[] CaptureTransfer()
    {
        lock (_gate)
        {
            if (!_loadedSafely) throw new IOException("The phone library could not be loaded.");
            var library = new TransferLibrary(_state.SelectedId,
                _state.Profiles.Select(profile => new TransferPhone(MatchKey(profile), PortableProfile(profile))).ToArray());
            return JsonSerializer.SerializeToUtf8Bytes(library, AndroidSettingsJsonContext.Default.TransferLibrary);
        }
    }

    private static string? MatchKey(AndroidPhoneProfile profile) => AndroidDeviceIdentity.StableKey(profile.LastDevice)
        ?? (profile.AppPublicKeySha256 is { } fingerprint ? "app:" + fingerprint : null);

    private static SavedPhone PortableProfile(AndroidPhoneProfile profile) =>
        new(profile.Id, profile.Name, null, profile.RetainedApps.ToArray(), profile.DisabledSmartVolumeApps.ToArray(), profile.ReceiveFolder)
        {
            CompatibilityReporting = profile.CompatibilityReporting,
            ConnectionPolicy = profile.ConnectionPolicy,
            DefaultSmartVolume = profile.DefaultSmartVolume
        };

    internal static TransferLibrary ReadTransfer(JsonElement source)
    {
        var library = source.Deserialize(AndroidSettingsJsonContext.Default.TransferLibrary);
        if (library?.Phones is not { Length: > 0 and <= 32 }) throw new JsonException("Invalid portable phone library.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var phones = new List<TransferPhone>();
        foreach (var item in library.Phones)
        {
            if (item?.Preferences is not { } phone || !ids.Add(phone.Id)
                || item.MatchKey is { } key && !AndroidAudioSettingsStore.IsSavedPhoneKey(key))
                throw new JsonException("Invalid phone profile in configuration.");
            // Never parse identity/address/trust fields as part of a portable profile.
            var sanitized = PortableProfile(LoadProfile(new SavedPhone(phone.Id, phone.Name, null, phone.Apps,
                phone.DisabledSmartVolumePackages, phone.ReceiveFolder)
            {
                ConnectionPolicy = phone.ConnectionPolicy,
                CompatibilityReporting = phone.CompatibilityReporting,
                DefaultSmartVolume = phone.DefaultSmartVolume
            }));
            phones.Add(new(item.MatchKey, sanitized));
        }
        return library with { Phones = phones.ToArray() };
    }

    internal static byte[] ApplyTransfer(TransferLibrary imported, string path)
    {
        // A historical library can still carry this PC's only copy of pairing settings.
        string legacyPath = Path.Combine(Path.GetDirectoryName(path)!, "android-phones.json");
        string localPath = File.Exists(path) || File.Exists(path + ".bak") ? path : legacyPath;
        var local = new AndroidPhoneStore(localPath);
        if (!local._loadedSafely) throw new IOException("Existing phone bindings could not be read.");
        bool hasLocal = File.Exists(localPath) || File.Exists(localPath + ".bak");
        var remaining = hasLocal ? local._state.Profiles.ToList() : [];
        var reservedIds = remaining.Select(profile => profile.Id).ToHashSet(StringComparer.Ordinal);
        var profiles = new List<AndroidPhoneProfile>();
        string? selected = null;
        foreach (var item in imported.Phones)
        {
            var preferences = LoadProfile(item.Preferences);
            // Only a unique existing stable binding, or the same already unbound profile, can be reused.
            var matches = remaining.Where(profile => item.MatchKey != null && item.MatchKey == MatchKey(profile)).Take(2).ToArray();
            var existing = matches.Length == 1 ? matches[0] : remaining.FirstOrDefault(p =>
                p.Id == preferences.Id && p.LastDevice == null && p.AppPublicKeySha256 == null && !p.AdbBindingRevoked && !p.AppTrustRevoked);
            AndroidPhoneProfile next;
            if (existing == null)
            {
                string id = reservedIds.Add(preferences.Id) ? preferences.Id : Guid.NewGuid().ToString("N");
                next = preferences with { Id = id };
            }
            else
            {
                remaining.Remove(existing);
                next = WithQuickPanelApps(existing with
                {
                    Name = preferences.Name,
                    RetainedApps = preferences.RetainedApps,
                    DisabledSmartVolumeApps = preferences.DisabledSmartVolumeApps,
                    ReceiveFolder = preferences.ReceiveFolder,
                    ConnectionPolicy = preferences.ConnectionPolicy,
                    CompatibilityReporting = preferences.CompatibilityReporting,
                    DefaultSmartVolume = preferences.DefaultSmartVolume
                });
            }
            profiles.Add(next);
            if (preferences.Id == imported.SelectedId) selected = next.Id;
        }
        profiles.AddRange(remaining);
        if (profiles.Count > 32) throw new InvalidDataException("The merged phone library exceeds its 32-profile limit.");
        var result = new PhoneFile(3, selected ?? profiles[0].Id, profiles.Select(SaveProfile).ToArray(),
            local._state.RemovedDevices?.ToArray(), local._state.RemovedProfiles?.Select(SaveProfile).ToArray())
        { AdditionalFields = local._state.AdditionalFields };
        return JsonSerializer.SerializeToUtf8Bytes(result, AndroidSettingsJsonContext.Default.PhoneFile);
    }
}
