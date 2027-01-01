namespace SonicRoute.Native.Product;

// One entry per wire verb. A missing predicate denies that direction. Query
// shapes take precedence over writes, including legacy dual-purpose verbs.
internal static class PluginCommands
{
    private sealed record Rule(Func<string[], bool>? Read, Func<string[], bool>? Write,
        string[]? ReadFeatures = null, string[]? WriteFeatures = null);
    private static bool Any(string[] args) => true;
    private static bool None(string[] args) => args.Length == 0;
    private static bool Status(string[] args) => args is [] or ["status"];
    private static readonly Dictionary<string, Rule> Rules = new(StringComparer.Ordinal)
    {
        ["status"] = new(Any, null, ["status"]),
        ["devices"] = new(Any, null, ["devices.format"]),
        ["apps"] = new(Any, null, ["apps.volume"]),
        ["current"] = new(Any, null),
        ["default"] = new(Any, null),
        ["outputs-get"] = new(Any, null),
        ["diagnostics"] = new(None, null, ["diagnostics"]),
        ["hotkeys"] = new(None, null, ["hotkeys"]),
        ["mirror-status"] = new(a => a.Length == 1, null, ["mirror.status"]),
        ["rules"] = new(a => a is [] or ["get", _] or ["history"] or ["history", _],
            a => a is ["enable" or "disable", _], ["rules", "rules.detail", "rules.history"], ["rules.toggle"]),
        ["auto-restore"] = new(a => a is [] or ["list"], a => a is ["release", _], ["auto.restore"], ["auto.restore"]),
        ["mic-mute"] = new(None, a => a is ["true" or "false" or "toggle"], ["mic.mute"], ["mic.mute"]),
        ["mirror-gain"] = new(a => a.Length == 2, a => a.Length == 4 || a is [_, _, "toggle"], ["mirror.gain"], ["mirror.gain"]),
        ["volume-links"] = new(a => a is [] or ["list"], a => a is ["clear", _] or ["set", _, _, _, ..],
            ["volume.links"], ["volume.links"]),
        ["route"] = new(a => a.Length == 2, Any),
        ["volume"] = new(a => a.Length == 2, Any),
        ["group"] = new(a => a is ["list"] or ["status", _],
            a => a is ["outputs", _, _, ..] or ["level" or "mute" or "rename" or "add" or "remove" or "input", _, _]
                or ["mirror", _, _, _, _] or ["create" or "delete", _],
            ["group.read"], ["group.write", "group.manage", "group.members", "group.input", "group.mirror"]),
        ["default-set"] = new(null, Any),
        ["mute"] = new(null, Any),
        ["outputs-set"] = new(null, Any),
        ["cycle-output"] = new(null, Any),
        ["run-rule"] = new(null, Any, null, ["run-rule"]),
#if SONICROUTE_PHONE
        ["bluetooth"] = new(Status, a => a is ["enable" or "disable" or "refresh"] or ["connect" or "disconnect", _]
            or ["auto-reconnect", _, "true" or "false"], ["control.cross_device"], ["control.cross_device"]),
        ["airplay"] = new(Status, a => a is ["enable" or "disable" or "disconnect"]),
        ["windows-link"] = new(Status, a => a is ["enable" or "disable"] or ["connect" or "disconnect", _]),
        ["phone"] = new(a => a is ["outputs"], a => a is ["stop-all"]),
#endif
    };

    internal static bool Allowed(PluginManifest manifest, PluginFrame msg)
    {
        if (msg.Verb == null || !Rules.TryGetValue(msg.Verb, out var rule) ||
            msg.Args is not { Length: <= 256 } args || args.Contains(null)) return false;
        return rule.Read?.Invoke(args) == true ? manifest.Grants.Contains("control.read") :
            rule.Write?.Invoke(args) == true && manifest.Grants.Contains("control.write");
    }

    internal static void Describe(string[] grants, List<string> features)
    {
        bool read = grants.Contains("control.read"), write = grants.Contains("control.write");
        if (!read && !write) return;
        features.Add("control.json");
        foreach (var rule in Rules.Values)
        {
            if (read && rule.ReadFeatures != null) features.AddRange(rule.ReadFeatures);
            if (write && rule.WriteFeatures != null) features.AddRange(rule.WriteFeatures);
        }
    }
}
