using System.Text.Json;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed record PluginPreset(string Name, PluginEffect[] Chain,
    Dictionary<string, PluginEffect[]>? Instances = null);

internal sealed partial class PluginHost
{
    // All operations run on the management queue. A preset can never start a DLL.
    internal PluginPreset[] Presets()
    {
        string path = Files.Presets;
        if (!File.Exists(path)) return [];
        return ReadPresets(path);
    }

    private static PluginPreset[] ReadPresets(string path)
    {
        PluginFiles.Safe(path);
        PluginManifest.Check(new FileInfo(path).Length <= 8 * 1024 * 1024);
        var presets = JsonSerializer.Deserialize(File.ReadAllBytes(path), PluginJson.Default.PluginPresetArray);
        PluginManifest.Check(presets is { Length: <= 256 } && presets.All(p => p != null &&
            PluginManifest.Label(p.Name) && p.Chain is { Length: > 0 } && p.Chain.All(e => e != null &&
            PluginManifest.Identifier(e.Id) && e.Order is >= -999 and <= 999 &&
            e.Target?.Length is not > 4096 && e.Edge?.Length is not > 4096 &&
            e.Parameters is { Count: <= 256 } && e.Parameters.All(k => PluginManifest.Identifier(k.Key) && k.Value is { Length: <= 128 })) &&
            p.Chain.Select(e => e.Id).Distinct().Count() == p.Chain.Length &&
            (p.Instances == null || p.Instances.Count <= 256 && p.Instances.All(kv =>
                PluginManifest.Identifier(kv.Key) && kv.Value is { Length: <= 128 } &&
                kv.Value.All(inst => inst != null && PluginManifest.Identifier(inst.Id) && inst.Id != kv.Key &&
                    inst.Order is >= -999 and <= 999 &&
                    inst.Target?.Length is not > 4096 && inst.Edge?.Length is not > 4096 &&
                    inst.Parameters is { Count: <= 256 } && inst.Parameters.All(k => PluginManifest.Identifier(k.Key) && k.Value is { Length: <= 128 })) &&
                kv.Value.Select(inst => inst.Id).Distinct().Count() == kv.Value.Length))));
        return presets;
    }

    internal void ExportPreset(string name, string path)
    {
        PluginManifest.Check(path.EndsWith(".srpreset", StringComparison.OrdinalIgnoreCase));
        PluginFiles.Safe(path);
        var preset = Presets().Single(p => p.Name == name);
        var bytes = JsonSerializer.SerializeToUtf8Bytes([preset], PluginJson.Default.PluginPresetArray);
        ConfigurationFiles.WriteAtomic(path, s => s.Write(bytes));
    }

    internal string ImportPreset(string path)
    {
        PluginManifest.Check(path.EndsWith(".srpreset", StringComparison.OrdinalIgnoreCase));
        var incoming = ReadPresets(path);
        var list = Presets().ToList();
        PluginManifest.Check(incoming.Length == 1 && list.Count < 256);
        var preset = incoming[0];
        // Import stores data only. Applying still requires an explicit Load
        // against the currently enabled DSPs and their capture permissions.
        string name = preset.Name;
        for (int i = 2; list.Any(p => p.Name == name); ++i)
            name = preset.Name[..Math.Min(86, preset.Name.Length)] + $" ({i})";
        list.Add(preset with { Name = name });
        WritePresets(list);
        return name;
    }

    internal void SavePreset(string name, bool remove = false)
    {
        PluginManifest.Check(PluginManifest.Label(name));
        var list = Presets().Where(p => p.Name != name).ToList();
        if (!remove)
        {
            var ordered = OrderedEffects().ToArray();
            var chain = ordered.Select(s => s.Snapshot()).ToArray();
            PluginManifest.Check(chain.Length > 0 && list.Count < 256);
            var instances = new Dictionary<string, PluginEffect[]>(StringComparer.Ordinal);
            foreach (var slot in ordered)
            {
                if (slot.State.Instances is { Length: > 0 } extra)
                {
                    instances[slot.Manifest.Id] = extra.Select(e =>
                    {
                        var live = slot.Instance(e.Id);
                        return live == null ? e : e with
                        {
                            Parameters = live.Fields.Select((f, i) => (f.Key, V: live.Display(i))).ToDictionary(x => x.Key, x => x.V)
                        };
                    }).ToArray();
                }
            }
            list.Add(new(name, chain, instances));
        }
        WritePresets(list);
    }

    private void WritePresets(List<PluginPreset> list)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(list.ToArray(), PluginJson.Default.PluginPresetArray);
        PluginManifest.Check(bytes.Length <= 8 * 1024 * 1024);
        ConfigurationFiles.WriteAtomic(Files.Presets, s => s.Write(bytes));
    }

    internal void RestorePreset(string name)
    {
        var preset = Presets().Single(p => p.Name == name);
        var effects = OrderedEffects().ToDictionary(s => s.Manifest.Id);
        // Allow subset restore: every DSP required by the preset must be loaded,
        // while additional unrelated loaded DSPs remain untouched.
        if (preset.Chain.Any(e => !effects.ContainsKey(e.Id)))
            throw new InvalidDataException(L10n.T("Plugin.PresetMismatch"));
        CommitChain(preset.Chain.Select(e => (effects[e.Id], e)), preset.Instances);
    }

    internal void MoveEffect(string source, string anchor, bool after)
    {
        var slots = OrderedEffects().ToList();
        var moving = slots.Single(s => s.Manifest.Id == source);
        slots.Remove(moving);
        int index = slots.FindIndex(s => s.Manifest.Id == anchor);
        PluginManifest.Check(index >= 0);
        slots.Insert(index + (after ? 1 : 0), moving);
        CommitChain(slots.Select((s, i) => (s, s.Snapshot() with { Order = i })).Where(p => p.s.State.DspOrder != p.Item2.Order));
    }

    private void CommitChain(IEnumerable<(PluginSlot Slot, PluginEffect Next)> changes,
        Dictionary<string, PluginEffect[]>? instances = null)
    {
        Stack<(PluginSlot Slot, PluginEffect Old, PluginEffect[]? OldInstances)> undo = [];
        try
        {
            foreach (var (slot, next) in changes)
            {
                var old = slot.Snapshot();
                var oldInstances = slot.State.Instances?.ToArray();
                slot.SetEffect(next);
                undo.Push((slot, old, oldInstances));
                if (instances != null)
                {
                    var desired = instances.GetValueOrDefault(slot.Manifest.Id) ?? [];
                    var existingIds = (slot.State.Instances ?? []).Select(i => i.Id).ToArray();
                    foreach (string id in existingIds)
                        if (!desired.Any(d => d.Id == id)) slot.UpdateInstance(id, null);
                    foreach (var item in desired)
                        slot.UpdateInstance(item.Id, item);
                }
            }
        }
        catch
        {
            foreach (var (slot, old, oldInstances) in undo)
            {
                slot.SetEffect(old);
                if (instances != null)
                {
                    var currentIds = (slot.State.Instances ?? []).Select(i => i.Id).ToArray();
                    foreach (string id in currentIds)
                        if (oldInstances == null || !oldInstances.Any(o => o.Id == id)) slot.UpdateInstance(id, null);
                    foreach (var prev in oldInstances ?? []) slot.UpdateInstance(prev.Id, prev);
                }
            }
            throw;
        }
        finally { RefreshEffects(); }
    }
}
