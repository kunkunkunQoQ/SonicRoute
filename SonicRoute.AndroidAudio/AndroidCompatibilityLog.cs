using System.Globalization;
using System.Text;

namespace SonicRoute.AndroidAudio;

/// <summary>Records bounded, predefined events. Only these fields leave the process in a diagnostic export.</summary>
internal static class AndroidCompatibilityLog
{
    private const int Capacity = 48;
    private static readonly object Gate = new();
    private static readonly Queue<Entry> Entries = new(Capacity);
    private readonly record struct Entry(long Seconds, string Transport, string Feature, string Result);

    internal static void RecordHelper(AndroidDevice device, string line)
    {
        if (ReadHelperEvent(line) is { } update)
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
        "[server] INFO: SR_COMPAT audio capture_unavailable" => ("audio", "capture_unavailable"),
        "[server] INFO: SR_COMPAT audio raw_pcm" => ("audio", "raw_pcm"),
        _ => null
    };

    internal static void Record(AndroidDevice device, string feature, string result)
    {
        var entry = new Entry(Environment.TickCount64 / 1000, Transport(device), feature, result);
        lock (Gate)
        {
            if (Entries.Count == Capacity) Entries.Dequeue();
            Entries.Enqueue(entry);
        }
    }

    internal static string Transport(AndroidDevice device) => device.IsApp ? "app" : device.IsWifi ? "adb_wireless" : "adb_usb";

    internal static string Snapshot(AndroidDevice? device, bool connected, bool boundAppOnline = false)
    {
        Entry[] events;
        lock (Gate) events = Entries.ToArray();
        long now = Environment.TickCount64 / 1000;
        var report = new StringBuilder("SonicRoute Android compatibility v1\n");
        report.Append("transport=").Append(device == null ? "none" : Transport(device)).AppendLine();
        report.Append("connected=").AppendLine(connected ? "true" : "false");
        if (device is { IsApp: false })
            report.Append("bound_app_online=").AppendLine(boundAppOnline ? "true" : "false");
        foreach (var entry in events)
        {
            report.Append((now - entry.Seconds).ToString(CultureInfo.InvariantCulture))
                .Append("s ago ").Append(entry.Transport).Append(' ').Append(entry.Feature)
                .Append(' ').AppendLine(entry.Result);
        }
        return report.ToString();
    }
}
