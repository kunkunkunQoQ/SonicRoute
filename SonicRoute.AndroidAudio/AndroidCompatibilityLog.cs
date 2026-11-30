using System.Globalization;
using System.Text;

namespace SonicRoute.AndroidAudio;

/// <summary>Records bounded, predefined events. Only these fields leave the process in a diagnostic export.</summary>
internal static class AndroidCompatibilityLog
{
    private const int Capacity = 48;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Queue<Entry>> Reports = new(StringComparer.Ordinal);
    private static IReadOnlyList<AndroidPhoneProfile> profiles = [];
    private static AndroidPhoneStore? source;
    private static volatile bool active;
    private readonly record struct Entry(long Seconds, string Transport, string Feature, string Result);

    internal static void Configure(AndroidPhoneStore store, bool attach = false)
    {
        lock (Gate)
        {
            if (!attach && !ReferenceEquals(source, store)) return;
            var current = store.Profiles;
            if (ReferenceEquals(source, store) && ReferenceEquals(profiles, current)) return;
            if (!ReferenceEquals(source, store)) Reports.Clear();
            source = store;
            profiles = current;
            active = current.Any(p => p.CompatibilityReporting);
            if (!active) Reports.Clear();
            else if (Reports.Count != 0)
                foreach (var id in Reports.Keys.Where(id => !current.Any(p => p.Id == id && p.CompatibilityReporting)).ToArray())
                    Reports.Remove(id);
        }
    }

    internal static void Detach(AndroidPhoneStore store)
    {
        lock (Gate)
        {
            if (!ReferenceEquals(source, store)) return;
            active = false;
            Reports.Clear();
            profiles = [];
            source = null;
        }
    }

    private static string? ReportingOwner(AndroidDevice device)
    {
        if (!active) return null;
        AndroidPhoneProfile? match = null;
        foreach (var profile in profiles)
        {
            if (!AndroidPhoneStore.OwnsDevice(profile, device)) continue;
            if (match != null || !profile.CompatibilityReporting ||
                (device.IsApp ? profile.AppTrustRevoked : profile.AdbBindingRevoked)) return null;
            if (!device.IsApp && AndroidDeviceIdentity.StableKey(device) == null &&
                (device.ConnectionTarget == null || device.ConnectionTarget != profile.LastDevice?.ConnectionTarget)) return null;
            match = profile;
        }
        return match?.Id;
    }

    internal static void RecordHelper(AndroidDevice device, string line)
    {
        if (active && ReadHelperEvent(line) is { } update)
            Record(device, update.Feature, update.Result);
    }

    internal static (string Feature, string Result)? ReadHelperEvent(string line) => line switch
    {
        "[server] INFO: SR_COMPAT input accepted" => ("input", "accepted"),
        "[server] INFO: SR_COMPAT input rejected" => ("input", "rejected"),
        "[server] INFO: SR_COMPAT input permission_denied" => ("input", "permission_denied"),
        "[server] INFO: SR_COMPAT input display_unavailable" => ("input", "display_unavailable"),
        "[server] INFO: SR_COMPAT input api_unavailable" => ("input", "api_unavailable"),
        "[server] INFO: SR_COMPAT display mirror_manager" => ("display", "mirror_manager"),
        "[server] INFO: SR_COMPAT display mirror_surface" => ("display", "mirror_surface"),
        "[server] INFO: SR_COMPAT display virtual_basic" => ("display", "virtual_basic"),
        "[server] WARN: SR_COMPAT display unavailable" => ("display", "unavailable"),
        "[server] WARN: SR_COMPAT display resize_events_unavailable" => ("display", "resize_events_unavailable"),
        "[server] INFO: SR_COMPAT audio policy_capture" => ("audio", "policy_capture"),
        "[server] INFO: SR_COMPAT audio system_submix" => ("audio", "system_submix"),
        "[server] INFO: SR_COMPAT audio system_submix_mono" => ("audio", "system_submix_mono"),
        "[server] INFO: SR_COMPAT audio permission_denied" => ("audio", "permission_denied"),
        "[server] INFO: SR_COMPAT audio capture_silenced" => ("audio", "capture_silenced"),
        "[server] INFO: SR_COMPAT audio capture_resumed" => ("audio", "capture_resumed"),
        "[server] INFO: SR_COMPAT audio capture_unavailable" => ("audio", "capture_unavailable"),
        "[server] INFO: SR_COMPAT audio raw_pcm" => ("audio", "raw_pcm"),
        _ => null
    };

    internal static void Record(AndroidDevice device, string feature, string result)
    {
        if (!active) return;
        lock (Gate)
        {
            if (ReportingOwner(device) is not { } owner) return;
            if (!Reports.TryGetValue(owner, out var events)) Reports[owner] = events = new(Capacity);
            if (events.Count == Capacity) events.Dequeue();
            events.Enqueue(new(Environment.TickCount64 / 1000, Transport(device), feature, result));
        }
    }

    internal static string Transport(AndroidDevice device) => device.IsApp ? "app" : device.IsWifi ? "adb_wireless" : "adb_usb";

    internal static string Snapshot(AndroidDevice? device, bool connected, bool boundAppOnline = false, AndroidManagedConnection? channels = null)
    {
        Entry[] events;
        bool enabled;
        lock (Gate)
        {
            string? owner = device == null ? null : ReportingOwner(device);
            enabled = channels?.Profile?.CompatibilityReporting ?? (owner != null);
            events = owner != null && Reports.TryGetValue(owner, out var saved) ? saved.ToArray() : [];
        }
        long now = Environment.TickCount64 / 1000;
        var report = new StringBuilder("SonicRoute Android compatibility v1\n");
        report.Append("compatibility_reporting=").AppendLine(enabled ? "on" : "off");
        report.Append("transport=").Append(device == null ? "none" : Transport(device)).AppendLine();
        report.Append("connected=").AppendLine(connected ? "true" : "false");
        if (device is { IsApp: false })
            report.Append("bound_app_online=").AppendLine(boundAppOnline ? "true" : "false");
        if (channels?.Profile is { } profile)
        {
            report.Append("policy=").AppendLine(profile.ConnectionPolicy.ToString());
            report.Append("adb_online=").AppendLine(channels.Adb != null ? "true" : "false");
            report.Append("app_online=").AppendLine(channels.App != null ? "true" : "false");
        }
        foreach (var entry in events)
        {
            report.Append((now - entry.Seconds).ToString(CultureInfo.InvariantCulture))
                .Append("s ago ").Append(entry.Transport).Append(' ').Append(entry.Feature)
                .Append(' ').AppendLine(entry.Result);
        }
        return report.ToString();
    }
}
