using System.Collections.Concurrent;
using System.Text.Json;
using SonicRoute.Core.Models;

namespace SonicRoute.Native.Product;

internal sealed record PluginPeerInfo(string Id, string Name, string Version, string[] Keys, string[] Actions);
internal sealed record PluginPeerAction(string Id, string Name, PluginField[] Fields);
internal sealed record PluginPeerDetail(string Id, string Name, string Version, string[] Keys, PluginPeerAction[] Actions);

internal sealed partial class PluginSession
{
    internal readonly ConcurrentDictionary<string, bool> Conditions = new();
    private readonly ConcurrentDictionary<string, JsonElement> _published = new();
    private int _publishedBytes;
    internal readonly ConcurrentDictionary<string, string[]> Choices = new();

    internal void UpdateNode(PluginFrame msg)
    {
        var node = slot.Manifest.Nodes.FirstOrDefault(n => n.Id == msg.Node);
        if (msg.Type == "condition" && node?.Kind == "automation_condition" && msg.Value is "true" or "false")
            Conditions[node.Id] = msg.Value == "true";
        else if (msg.Type == "choices" && node?.Fields.FirstOrDefault(f => f.Key == msg.Verb && f.Type == "string") is { } field &&
            msg.Args is { Length: <= 512 } items && items.All(s => PluginManifest.Label(s) && field.Accepts(s)))
            Choices[node.Id + "/" + field.Key] = items;
        else { Send(new("reply", Id: msg.Id, Text: "error: invalid_node")); return; }
        Send(new("reply", Id: msg.Id, Ok: true));
    }

    internal async Task<string> PeerAsync(PluginFrame msg, CancellationToken token)
    {
        if (!slot.Manifest.Grants.Contains("plugins.connect")) return "error: denied";
        if (msg.Type == "peer.list")
        {
            var peers = slot.Host.Slots
                .Where(s => s != slot && s.Session is { Online: true } && s.Manifest.Grants.Contains("plugins.connect"))
                .Select(s => new PluginPeerInfo(s.Manifest.Id, s.Manifest.Title, s.Manifest.Version,
                    s.Session!._published.Keys.Order(StringComparer.Ordinal).ToArray(),
                    s.Manifest.Nodes.Where(n => n.Kind == "automation_action" && n.Public).Select(n => n.Id).ToArray()))
                .ToArray();
            return JsonSerializer.Serialize(peers, PluginJson.Default.PluginPeerInfoArray);
        }
        if (msg.Type == "peer.describe")
        {
            var target = slot.Host.Slots.FirstOrDefault(s => s.Manifest.Id == msg.Value);
            if (target == null || target == slot || target.Session is not { Online: true } targetSession ||
                !target.Manifest.Grants.Contains("plugins.connect")) return "error: unavailable";
            var detail = new PluginPeerDetail(target.Manifest.Id, target.Manifest.Title, target.Manifest.Version,
                targetSession._published.Keys.Order(StringComparer.Ordinal).ToArray(),
                target.Manifest.Nodes.Where(n => n.Kind == "automation_action" && n.Public)
                    .Select(n => new PluginPeerAction(n.Id, n.Label, n.Fields)).ToArray());
            return JsonSerializer.Serialize(detail, PluginJson.Default.PluginPeerDetail);
        }
        if (!PluginManifest.Identifier(msg.Node)) return "error: denied";
        if (msg.Type == "peer.publish")
        {
            // Only the pipe reader publishes. Other sessions may read concurrently.
            int bytes = _publishedBytes + PayloadBytes(msg);
            if (_published.TryGetValue(msg.Node!, out var previous))
                bytes -= System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(previous).Length;
            bool removed = !msg.Payload.HasValue;
            if (removed) _published.TryRemove(msg.Node!, out _);
            else if (bytes > 32 * 1024 * 1024 || _published.Count >= 128 && !_published.ContainsKey(msg.Node!)) return "error: overflow";
            else _published[msg.Node!] = msg.Payload!.Value;
            _publishedBytes = bytes;
            string change = removed ? "remove" : "set";
            PluginUi.Publish("peer", change, slot.Manifest.Id + "/" + msg.Node, new(Target: slot.Manifest.Id, Change: change, Key: msg.Node));
            return "true";
        }
        var peer = slot.Host.Slots.FirstOrDefault(s => s.Manifest.Id == msg.Value);
        if (peer == null || peer == slot || peer.Session is not { Online:true } dest ||
            !peer.Manifest.Grants.Contains("plugins.connect")) return "error: unavailable";
        switch (msg.Type)
        {
            case "peer.get":
                return dest._published.TryGetValue(msg.Node!, out var state) ? state.GetRawText() : "error: missing";
            case "peer.send":
                return dest.Send(new("peer.message", Node: msg.Node, Value: slot.Manifest.Id, Payload: msg.Payload))
                    ? "true" : "error: busy";
            case "peer.call" when peer.Manifest.Nodes.FirstOrDefault(n => n.Kind == "automation_action" &&
                n.Public && n.Id == msg.Node) is { } action:
                var response = await dest.CallAsync(action, msg.Text ?? "", token, msg.Parameters, msg.Payload, slot.Manifest.Id).ConfigureAwait(false);
                return response.Ok ? response.Payload?.GetRawText() ?? "true" : "error: " + (response.Text ?? "failed");
            default: return "error: denied";
        }
    }
}

internal sealed class PluginRun(JsonElement? input)
{
    internal static readonly AsyncLocal<PluginRun?> Current = new();
    internal JsonElement? Payload = input;
    internal string? Reason;
}

internal sealed partial class PluginHost
{
    internal static bool Condition(string address)
    {
        if (Current is not { } host) return false;
        foreach (var (s, node) in host.Nodes("automation_condition"))
            if (s.Address(node) == address && s.Session?.Conditions.TryGetValue(node.Id, out bool value) == true) return value;
        return false;
    }

    internal static string[]? Candidates(string address, string key)
    {
        if (Current is not { } host) return null;
        foreach (var s in host.Slots)
            foreach (var n in s.Manifest.Nodes)
                if (s.Address(n) == address) return s.Session?.Choices.GetValueOrDefault(n.Id + "/" + key);
        return null;
    }
}
