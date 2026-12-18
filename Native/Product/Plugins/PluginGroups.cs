namespace SonicRoute.Native.Product;

internal sealed partial class AudioGroups
{
    internal string? EffectGroup(string? key) => key != null && _members.TryGetValue(key, out var m) ? m.Group.Id : null;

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
