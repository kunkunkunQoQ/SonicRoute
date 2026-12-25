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
        var parent = Dsp;
        PluginManifest.Check(PluginManifest.Identifier(id) && parent != null && id != Manifest.Id);
        var existing = Instance(id);
        PluginState config;
        PluginDsp? next = null;
        if (effect != null)
        {
            PluginManifest.Check(effect.Id == id && effect.Order is >= -999 and <= 999 &&
                (existing != null || _instances.Length < 128) &&
                (!PluginDsp.IsCaptureTarget(effect.Target) || Manifest.Grants.Contains("audio.capture")) &&
                effect.Parameters != null && effect.Parameters.Count <= 256 &&
                (!save || effect.Parameters.Count == parent!.Fields.Length &&
                    effect.Parameters.All(p => parent.Fields.Any(f => f.Key == p.Key && f.Accepts(p.Value)))));
            lock (State)
                config = State with
                {
                    Approval = null, Parameters = effect.Parameters, Target = effect.Target, Edge = effect.Edge,
                    DspOrder = effect.Order, DspBypass = effect.Bypass
                };
            next = existing ?? new PluginDsp(PluginFiles.Resolve(DirectoryPath, Manifest.DspEntry ?? Manifest.Entry), config, parent!, id);
        }
        else
        {
            lock (State) config = State with { Approval = null };
        }
        try
        {
            if (existing == null) next?.Automate(Automation);
            var items = _instances.Where(p => p.Id != id).ToList();
            if (next != null) items.Add((id, next));
            if (save)
            {
                lock (State)
                {
                    var states = (State.Instances ?? []).Where(p => p.Id != id).ToList();
                    if (effect != null) states.Add(effect);
                    var saved = State with { Approval = null, Instances = states.ToArray() };
                    Files.Save(Manifest.Id, saved);
                    State.Instances = saved.Instances;
                }
            }
            next?.Bind(config);
            if (next != null && (existing == null || ParametersChanged(existing, config.Parameters)))
                next.Publish(config.Parameters);
            _instances = items.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
            if (save) Host.RefreshEffects();
        }
        catch { if (existing == null) next?.Dispose(); throw; }
        if (next == null && existing != null) { existing.Reset(); existing.Dispose(); LogFault(existing, id); }
    }

    private static bool ParametersChanged(PluginDsp dsp, Dictionary<string, string>? next)
    {
        for (int i = 0; i < dsp.Fields.Length; i++)
        {
            var field = dsp.Fields[i];
            string value = next?.GetValueOrDefault(field.Key) ?? field.Default;
            if (!field.Accepts(value)) value = field.Default;
            if (dsp.Display(i) != value) return true;
        }
        return false;
    }
}
