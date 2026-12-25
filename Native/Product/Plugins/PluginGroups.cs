namespace SonicRoute.Native.Product;

internal sealed partial class AudioGroups
{
    internal string? EffectGroup(string? key) => key != null && _members.TryGetValue(key, out var m) ? m.Group.Id : null;

    internal string[]? AnalysisMembers(string group)
    {
        if (!Monitor.TryEnter(_levels)) return null;
        try
        {
            var members = _members;
            return _live.Values.Where(s => s.Flow == SonicRoute.Native.Audio.Flow.Render &&
                    members.TryGetValue(s.Key, out var m) && m.Group.Id == group)
                .Select(s => "app:" + s.Pid)
                .Concat(members.Where(m => m.Value.Group.Id == group)
                    .Select(m => ExternalTarget(m.Key)).OfType<string>()).Distinct().ToArray();
        }
        finally { Monitor.Exit(_levels); }

        static string? ExternalTarget(string key)
        {
            if (key.StartsWith("ext:plugin:", StringComparison.Ordinal)) return key[4..];
#if SONICROUTE_PHONE
            if (key.StartsWith("ext:", StringComparison.Ordinal)) return PluginExternal.AnalysisKey(key);
#endif
            return null;
        }
    }

    private void ReconcilePlugins(PluginHost? plugins)
    {
        HashSet<string>? live = null;
        if (plugins != null)
        {
            foreach (var source in plugins.Sources)
            {
                string key = "ext:" + source.Id;
                (live ??= new(Ids)).Add(key);
                var (group, member) = _members.GetValueOrDefault(key);
                var pending = Direct(key);
                try
                {
                    source.Group(group, member, pending);
                    if (pending != null && group == null) FinishDirect(pending);
                    if (group != null) _errors[key] = "";
                    else _errors.TryRemove(key, out _);
                }
                catch (Exception ex) { _errors[key] = ex.Message; }
            }
        }
        foreach (string key in _errors.Keys)
            if (key.StartsWith("ext:plugin:", StringComparison.OrdinalIgnoreCase) && (live == null || !live.Contains(key)))
                _errors.TryRemove(key, out _);
    }
}
