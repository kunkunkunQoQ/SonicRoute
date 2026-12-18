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
                .Concat(members.Where(m => m.Value.Group.Id == group && m.Key.StartsWith("ext:plugin:", StringComparison.Ordinal))
                    .Select(m => m.Key[4..])).Distinct().Take(32).ToArray();
        }
        finally { Monitor.Exit(_levels); }
    }

    private void ReconcilePlugins(PluginHost plugins)
    {
        foreach (var source in plugins.Sources)
        {
            string key = "ext:" + source.Id;
            var (group, member) = _members.GetValueOrDefault(key);
            var pending = Direct(key);
            try
            {
                source.Group(group, member, pending);
                if (pending != null && group == null) FinishDirect(pending);
                _errors.TryRemove(key, out _);
            }
            catch (Exception ex) { _errors[key] = ex.Message; }
        }
    }
}
