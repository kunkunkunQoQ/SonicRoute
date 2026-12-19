using System.Text.Json;

namespace SonicRoute.Native.Product;

internal sealed record PluginApp(uint Pid, string? Process, string Label, bool Active, string? Target);
internal sealed record PluginGroupResult(string Id, string Operation);

internal readonly record struct PluginEvent(string? Target = null, int? Percent = null, bool? Muted = null,
    long? Pid = null, long? Hwnd = null, long? Code = null, float? Level = null, float[]? Bins = null, string? Change = null)
{
    internal PluginFrame Frame(string topic) => new("event", Node: topic,
        Payload: JsonSerializer.SerializeToElement(this, PluginJson.Default.PluginEvent));
}

internal sealed partial class PluginHost
{
    private long _nextOsd;

    // Called on the owner thread. A restarted child cannot reset the host budget.
    internal string Notify(PluginSlot slot, string? text, long now)
    {
        if (!slot.Manifest.Permissions.Contains("osd.show")) return "error: denied";
        if (!PluginManifest.Label(text)) return "error: invalid_text";
        if (now < _nextOsd || now < slot.NextOsd) return "error: throttled";
        _nextOsd = now + 500;
        slot.NextOsd = now + 1500;
        Shell?.PublishOsd(slot.Manifest.Title, text!);
        return "ok";
    }

    internal static PluginFrame Reply(PluginFrame request, string result)
    {
        bool ok = !result.StartsWith("error:", StringComparison.Ordinal);
        if (ok && request.Type.StartsWith("dsp.", StringComparison.Ordinal))
            return new("reply", Id: request.Id, Ok: true, Payload: JsonElement.Parse(result));
        if (!ok || request.Type != "control" || request.Format != "json")
            return new("reply", Id: request.Id, Text: result, Ok: ok && request.Type == "osd.show");
        // Parse only known JSON results. Endpoint IDs are opaque, even if they look like JSON.
        bool structured = request.Verb is "devices" or "apps" or "current" or "outputs-get" or "volume" or "mute" ||
            request.Verb == "group" && request.Args is ["list" or "status" or "create" or "delete" or "rename" or "add" or "remove", ..];
        var payload = structured ? JsonElement.Parse(result) :
            JsonSerializer.SerializeToElement(result, PluginJson.Default.String);
        return new("reply", Id: request.Id, Ok: true, Payload: payload);
    }
}
