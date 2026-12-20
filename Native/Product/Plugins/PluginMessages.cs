using System.Text.Json;

namespace SonicRoute.Native.Product;

internal sealed record PluginApp(uint Pid, string? Process, string Label, bool Active, string? Target,
    string? Path = null, string? WindowTitle = null, string? Group = null);
internal sealed record PluginStatus(string Version, string Edition, string Language, string? Render, string? Capture, string[] Online, string Theme, string Accent);
internal sealed record PluginRule(string Id, string Name, bool Enabled);
internal sealed record PluginWrite(string Operation, string Result, int? Succeeded = null);
internal sealed record PluginEndpoint(string Id, string Name, string Flow, string? RawName = null, bool Hidden = false);
internal sealed record PluginRouteInfo(string Target, string[] Outputs, string? Group);
internal sealed record PluginGroupResult(string Id, string Operation);

internal readonly record struct PluginEvent(string? Target = null, int? Percent = null, bool? Muted = null,
    long? Pid = null, long? Hwnd = null, long? Code = null, float? Level = null, float[]? Bins = null, string? Change = null,
    PluginEndpoint[]? Devices = null, PluginRouteInfo[]? Routes = null, string? Accent = null)
{
    internal PluginFrame Frame(string topic) => new("event", Node: topic,
        Payload: JsonSerializer.SerializeToElement(this, PluginJson.Default.PluginEvent));
}

internal sealed partial class PluginHost
{
    internal PluginApp DescribeApp(Core.Models.AudioAppInfo a, Core.AppConfig config)
    {
        string? path = a.AppIdentityKey?.StartsWith("exe:", StringComparison.OrdinalIgnoreCase) == true ? a.AppIdentityKey[4..] : null;
        string? title = null;
        if (!a.IsExternal && a.ProcessId > 0)
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById((int)a.ProcessId);
                title = p.MainWindowTitle;
                path ??= p.MainModule?.FileName;
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return new(a.ProcessId, a.ProcessName, Core.AppDisplayName.Get(a, config), a.HasActiveSession, PluginCapture.Target(a), path, title, _audio.Groups?.For(a)?.Id);
    }

    private long _nextOsd;
    private PluginSlot? _toastOwner;
    private IDisposable? _toastTimer;
    private string? _pendingToast;

    // Called on the owner thread. A restarted child cannot reset the host budget.
    internal string Notify(PluginSlot slot, string? text, long now)
    {
        if (!slot.Manifest.Permissions.Contains("osd.show")) return "error: denied";
        if (!PluginManifest.Label(text)) return "error: invalid_text";
        if (now < _nextOsd && _toastOwner != slot) return "error: throttled";
        _toastOwner = slot;
        _nextOsd = now + 500;
        if (now < slot.NextOsd && Shell != null)
        {
            _pendingToast = text;
            _toastTimer ??= Shell.ScheduleOnce(TimeSpan.FromMilliseconds(slot.NextOsd - now), () =>
            {
                _toastTimer = null;
                if (slot.Online && _toastOwner == slot && !_closed && _pendingToast != null)
                    Shell.PublishOsd(slot.Manifest.Title, _pendingToast);
            });
            return "ok";
        }
        _toastTimer?.Dispose();
        _toastTimer = null;
        slot.NextOsd = now + 80;
        Shell?.PublishOsd(slot.Manifest.Title, text!);
        return "ok";
    }

    internal static PluginFrame Reply(PluginFrame request, string result)
    {
        bool ok = !result.StartsWith("error:", StringComparison.Ordinal);
        if (ok && (request.Type.StartsWith("dsp.", StringComparison.Ordinal) || request.Type.StartsWith("peer.", StringComparison.Ordinal)
            || request.Type == "trigger" && request.Format == "json"))
            return new("reply", Id: request.Id, Ok: true, Payload: JsonElement.Parse(result));
        if (!ok || request.Type != "control" || request.Format != "json")
            return new("reply", Id: request.Id, Text: result, Ok: ok && request.Type == "osd.show");
        // Parse only known JSON results. Endpoint IDs are opaque, even if they look like JSON.
        bool structured = request.Verb is "rules" or "status" or "run-rule" or "devices" or "apps" or "current" or "outputs-get" or "volume" or "mute" ||
            request.Verb == "group" && request.Args is ["list" or "status" or "create" or "delete" or "rename" or "add" or "remove", ..];
        bool write = request.Verb is "default-set" or "outputs-set" or "cycle-output" ||
            request.Verb == "route" && request.Args?.Length > 2 || request.Verb == "group" && !structured;
        var payload = structured ? JsonElement.Parse(result) : write ?
            JsonSerializer.SerializeToElement(new PluginWrite(request.Verb!, result), PluginJson.Default.PluginWrite) :
            JsonSerializer.SerializeToElement(result, PluginJson.Default.String);
        return new("reply", Id: request.Id, Ok: true, Payload: payload);
    }
}
