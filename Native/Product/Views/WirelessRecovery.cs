#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;

namespace SonicRoute.Native.Product;

// Pairing and discovery contend for the same attachment. The claim and the
// active-attempt index must change under the same lock.
internal sealed class WirelessRecovery
{
    private readonly Dictionary<string, CancellationTokenSource> _attempts = new(StringComparer.Ordinal);
    private readonly HashSet<PairingClaim> _claims = [];

    internal sealed class PairingClaim(string host, string? repairId, string? guid)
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

    internal bool Begin(string key, AndroidPhoneProfile profile, string? address, CancellationTokenSource attempt,
        out bool duplicate)
    {
        lock (_attempts)
        {
            duplicate = false;
            if (_claims.Any(claim => claim.Matches(profile, address))) return false;
            duplicate = !_attempts.TryAdd(key, attempt);
            return !duplicate;
        }
    }

    internal bool Contains(string key) { lock (_attempts) return _attempts.ContainsKey(key); }
    internal void Finish(string key) { lock (_attempts) _attempts.Remove(key); }

    internal void Cancel(string key)
    {
        lock (_attempts)
            if (_attempts.TryGetValue(key, out var active)) active.Cancel();
    }

    internal void Claim(ref PairingClaim? claim, PairingClaim next, IEnumerable<AndroidPhoneProfile> profiles)
    {
        lock (_attempts)
        {
            if (claim != null) _claims.Remove(claim);
            _claims.Add(claim = next);
            foreach (var profile in profiles)
                if (next.Matches(profile, null) && profile.LastDevice is { } saved &&
                    _attempts.TryGetValue(AndroidDeviceIdentity.Key(saved), out var active)) active.Cancel();
        }
    }

    internal void Release(PairingClaim claim) { lock (_attempts) _claims.Remove(claim); }
}
#endif
