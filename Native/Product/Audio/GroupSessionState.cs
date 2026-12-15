using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace SonicRoute.Native.Product;

// GetSessionIdentifier is shared by independent processes. The local recovery
// journal must match the particular WASAPI instance in the same process lifetime.
// Never put a raw instance token, PID, or session history in portable settings.
internal readonly record struct GroupSessionOwner(int Pid, long Created);
internal readonly record struct GroupSessionId(string Legacy, string Exact, GroupSessionOwner Owner)
{
    internal static GroupSessionId Create(string key, int pid, long created, string stable, string instance)
    {
        ArgumentException.ThrowIfNullOrEmpty(instance);
        string prefix = key + "|Render|";
        string token = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{created:X16}:{instance}")));
        return new(prefix + stable, prefix + "sr2:" + token, new(pid, created));
    }

    // Match only after the complete scan: enumeration order cannot decide which
    // of two siblings gets a legacy (pre-instance) recovery record.
    internal static bool BindRecovery(Dictionary<string, GroupLevel> saved, HashSet<string> recovering,
        IEnumerable<GroupSessionId> sessions, Func<GroupSessionOwner, bool> running)
    {
        if (recovering.Count == 0) return false;
        var current = sessions.ToLookup(id => id.Legacy);
        bool changed = false;
        foreach (var entries in saved.ToLookup(pair => pair.Value.Legacy ?? pair.Key))
        {
            var family = current[entries.Key];
            foreach (var (id, level) in entries)
            {
                if (!recovering.Contains(id) || family.Any(session => session.Exact == id)) continue;
                // A temporarily unavailable session can return later even
                // when its same-app siblings are already visible. Keep the
                // exact record while its original process is still alive.
                if (level.Owner is { } owner)
                {
                    // A second instance in the very same process does not
                    // prove this instance has retired either.
                    if (running(owner)) continue;
                }
                else if (!family.Any()) continue;
                // A departed sibling, including a re-used PID, must not donate
                // its volume or mute to a replacement. Old logs have no per-
                // instance identity; only a 1:1 match can be migrated safely.
                saved.Remove(id);
                recovering.Remove(id);
                changed = true;
                if (level.Legacy != null || entries.Count() != 1 || family.Count() != 1) continue;
                var target = family.First();
                if (level.LegacyWritten is not { } written || target.Owner.Created <= 0 || target.Owner.Created >= written)
                    continue;
                if (saved.TryAdd(target.Exact, level with { Legacy = entries.Key, Owner = target.Owner, LegacyWritten = null }))
                    recovering.Add(target.Exact);
            }
        }
        return changed;
    }
}

internal sealed record GroupLevel(string Key, float Base, bool Muted, float Applied, bool AppliedMute, float Gain,
    float? BeforeWrite = null, bool? BeforeMute = null, string? Legacy = null, GroupSessionOwner? Owner = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? LegacyWritten = null)
{
    internal static bool Same(float a, float b) => Math.Abs(a - b) < .00005f;

    internal static GroupLevel Plan(string key, GroupSessionId address, GroupLevel? prior, bool recovering,
        float actual, bool muted, float gain, bool suppress, int? level = null, bool? mute = null,
        int delta = 0, bool toggle = false)
    {
        // A write-ahead entry can be found either before the COM write or
        // after it. A foreign mixer instead writes the effective level.
        float original = actual;
        bool personalMute = muted;
        if (prior != null)
        {
            // Restoration removes its record only after the last COM write.
            // A crash in that gap can leave Base in Windows even when an
            // earlier gain transition recorded a different BeforeWrite.
            if (Same(actual, prior.Applied) || recovering && (Same(actual, prior.Base) ||
                prior.BeforeWrite is { } before && Same(actual, before)))
                original = prior.Base;
            else if (prior.Gain > 0)
                original = Math.Clamp(actual / prior.Gain, 0f, 1f);
            // At zero gain there is no inverse: a nonzero edit is the new base.
            if (muted == prior.AppliedMute || recovering && muted == (prior.BeforeMute ?? prior.Muted))
                personalMute = prior.Muted;
        }
        if (level.HasValue || delta != 0)
            original = Math.Clamp(level / 100f ?? original + delta / 100f, 0, 1);
        if (mute.HasValue || toggle) personalMute = mute ?? !personalMute;
        return new(key, original, personalMute, original * gain, personalMute || suppress, gain, Legacy: address.Legacy, Owner: address.Owner);
    }
}
