namespace SonicRoute.Native.Product;

internal sealed partial class PluginSlot
{
    private volatile (string Id, PluginDsp Dsp)[] _instances = [];
    internal PluginEnvelope[] Automation => Manifest.Nodes.First(n => n.Kind == "audio_dsp").Automation ?? [];
    internal IEnumerable<PluginDsp> AllEffects()
    {
        if (Dsp is { } first) yield return first;
        foreach (var item in _instances) yield return item.Dsp;
    }

    internal void RecordFaults()
    {
        if (Dsp is { } main) LogFault(main, Manifest.Id);
        foreach (var item in _instances) LogFault(item.Dsp, item.Id);
    }

    internal PluginDsp? Instance(string? id) => id == null ? Dsp : _instances.FirstOrDefault(x => x.Id == id).Dsp;

    private bool ReleaseInstances()
    {
        var prior = _instances;
        _instances = [];
        foreach (var item in prior)
        {
            item.Dsp.Dispose();
            LogFault(item.Dsp, item.Id);
        }
        return prior.All(x => !x.Dsp.Bypassed);
    }

    internal void UpdateInstance(string id, PluginEffect? effect, bool save = true)
    {
        PluginManifest.Check(PluginManifest.Identifier(id) && Dsp != null && id != Manifest.Id);
        var existing = Instance(id);
        var config = State with { Approval = null };
        PluginDsp? next = null;
        if (effect != null)
        {
            PluginManifest.Check(effect.Id == id && effect.Order is >= -999 and <= 999 &&
                (existing != null || _instances.Length < 128) && (effect.Target?.StartsWith("capture:") != true ||
                    Manifest.Grants.Contains("audio.capture")));
            config = config with { Parameters = effect.Parameters, Target = effect.Target, Edge = effect.Edge,
                DspOrder = effect.Order, DspBypass = effect.Bypass };
            next = existing ?? new PluginDsp(PluginFiles.Resolve(DirectoryPath, Manifest.DspEntry ?? Manifest.Entry), config, Dsp, id);
        }
        try
        {
            if (existing == null) next?.Automate(Automation);
            var items = _instances.Where(p => p.Id != id).ToList();
            if (next != null) items.Add((id, next));
            if (save)
            {
                var states = (State.Instances ?? []).Where(p => p.Id != id).ToList();
                if (effect != null) states.Add(effect);
                var saved = State with { Approval = null, Instances = states.ToArray() };
                Files.Save(Manifest.Id, saved);
                State.Instances = saved.Instances;
            }
            next?.Bind(config);
            next?.Publish(config.Parameters);
            _instances = items.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
            if (save) Host.RefreshEffects();
        }
        catch { if (existing == null) next?.Dispose(); throw; }
        if (next == null && existing != null) { existing.Reset(); existing.Dispose(); LogFault(existing, id); }
    }
}
