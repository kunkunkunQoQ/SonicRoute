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

    internal static bool? Compare(PluginFrame msg)
    {
        if (msg.Verb != "compare") return msg.Value switch { "true" => true, "false" => false, _ => null };
        if (msg.Payload is not { ValueKind: JsonValueKind.Object } p ||
            p.Get("actual") is not { ValueKind: JsonValueKind.Number } actual ||
            p.Get("threshold") is not { ValueKind: JsonValueKind.Number } threshold ||
            !actual.TryGetDouble(out double a) || !threshold.TryGetDouble(out double b) ||
            !double.IsFinite(a) || !double.IsFinite(b)) return null;
        return p.Str("op") switch { "gt" => a > b, "gte" => a >= b, "lt" => a < b, "lte" => a <= b, "eq" => a == b, _ => null };
    }

    internal static bool ValidTypedPayload(JsonElement? payload) =>
        payload is { ValueKind: JsonValueKind.Object } p && PluginManifest.Identifier(p.Str("schema")) &&
        p.Get("version") is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out int version) && version > 0 &&
        p.Get("data").ValueKind != JsonValueKind.Undefined;

    internal void UpdateNode(PluginFrame msg)
    {
        var node = slot.Manifest.Nodes.FirstOrDefault(n => n.Id == msg.Node);
        if (msg.Type == "condition" && node?.Kind == "automation_condition" && Compare(msg) is bool result)
            Conditions[node.Id] = result;
        else if (msg.Type == "choices" && node?.Fields.FirstOrDefault(f => f.Key == msg.Verb && f.Type == "string") is { } field &&
            msg.Args is { Length: <= 512 } items && items.All(s => PluginManifest.Label(s) && field.Accepts(s)))
            Choices[node.Id + "/" + field.Key] = items;
        else { Send(new("reply", Id: msg.Id, Text: "error: invalid_node")); return; }
        Send(new("reply", Id: msg.Id, Ok: true));
    }

    internal async Task<string> PeerAsync(PluginFrame msg, CancellationToken token)
    {
        if (!slot.Manifest.Grants.Contains("plugins.connect")) return "error: denied";
        if (msg.Format == "typed" && msg.Type is "peer.publish" or "peer.send" or "peer.call" &&
            !ValidTypedPayload(msg.Payload)) return "error: invalid_payload";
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
            string change = removed ? "remove" : "publish";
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
                if (!slot.Host.EnterPeerCall(slot.Manifest.Id, peer.Manifest.Id, out string? guardError))
                    return "error: " + guardError;
                try
                {
                    var response = await dest.CallAsync(action, msg.Text ?? "", token, msg.Parameters, msg.Payload, slot.Manifest.Id).ConfigureAwait(false);
                    return response.Ok ? response.Payload?.GetRawText() ?? "true" : "error: " + (response.Text ?? "failed");
                }
                finally { slot.Host.ExitPeerCall(slot.Manifest.Id, peer.Manifest.Id); }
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
    private readonly object _peerCallGate = new();
    private readonly Dictionary<string, List<string>> _peerCalls = new(StringComparer.Ordinal);

    internal bool EnterPeerCall(string caller, string callee, out string? error)
    {
        lock (_peerCallGate)
        {
            // Detect direct or transitive cycle in the active cross-plugin wait-for graph,
            // and bound total transitive chain depth to prevent pipe deadlocks.
            if (caller == callee || HasPath(callee, caller))
            {
                error = "cycle";
                return false;
            }
            int outgoing = LongestFrom(callee, new Dictionary<string, int>(StringComparer.Ordinal));
            int incoming = MaxDepthTo(caller);
            if (incoming + outgoing + 1 > 8)
            {
                error = "max_depth";
                return false;
            }
            if (!_peerCalls.TryGetValue(caller, out var list)) _peerCalls[caller] = list = [];
            list.Add(callee);
            error = null;
            return true;
        }

        bool HasPath(string start, string target)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { start };
            var queue = new Queue<string>();
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                string cur = queue.Dequeue();
                if (!_peerCalls.TryGetValue(cur, out var nexts)) continue;
                foreach (var n in nexts)
                {
                    if (n == target) return true;
                    if (visited.Add(n)) queue.Enqueue(n);
                }
            }
            return false;
        }

        int LongestFrom(string node, Dictionary<string, int> memo)
        {
            if (memo.TryGetValue(node, out int cached)) return cached;
            if (!_peerCalls.TryGetValue(node, out var nexts) || nexts.Count == 0)
                return memo[node] = 0;
            memo[node] = 0; // Guard against impossible cycles while computing.
            int best = 0;
            foreach (var n in nexts)
            {
                int d = 1 + LongestFrom(n, memo);
                if (d > best) best = d;
            }
            return memo[node] = best;
        }

        int MaxDepthTo(string target)
        {
            // Active graph is guaranteed acyclic; compute longest path to target in O(V+E).
            var memo = new Dictionary<string, int>(StringComparer.Ordinal) { [target] = 0 };
            int ToTarget(string node)
            {
                if (memo.TryGetValue(node, out int cached)) return cached;
                if (!_peerCalls.TryGetValue(node, out var nexts) || nexts.Count == 0)
                    return memo[node] = -1;
                memo[node] = -1;
                int best = -1;
                foreach (var n in nexts)
                {
                    int d = ToTarget(n);
                    if (d >= 0 && d + 1 > best) best = d + 1;
                }
                return memo[node] = best;
            }

            int longest = 0;
            foreach (var start in _peerCalls.Keys)
            {
                int d = ToTarget(start);
                if (d > longest) longest = d;
            }
            return longest;
        }
    }

    internal void ExitPeerCall(string caller, string callee)
    {
        lock (_peerCallGate)
        {
            if (_peerCalls.TryGetValue(caller, out var list))
            {
                list.Remove(callee);
                if (list.Count == 0) _peerCalls.Remove(caller);
            }
        }
    }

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
