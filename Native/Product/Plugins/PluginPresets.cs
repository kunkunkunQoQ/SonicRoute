using System.Text.Json;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed record PluginPreset(string Name, PluginEffect[] Chain);

internal sealed partial class PluginHost
{
    // All operations run on the management queue. A preset can never start a DLL.
    internal PluginPreset[] Presets()
    {
        string path = Files.Presets;
        PluginFiles.Safe(path);
        if (!File.Exists(path)) return [];
        PluginManifest.Check(new FileInfo(path).Length <= 8 * 1024 * 1024);
        var presets = JsonSerializer.Deserialize(File.ReadAllBytes(path), PluginJson.Default.PluginPresetArray);
        PluginManifest.Check(presets is { Length: <= 256 } && presets.All(p => p != null &&
            PluginManifest.Label(p.Name) && p.Chain is { Length: > 0 } && p.Chain.All(e => e != null &&
            PluginManifest.Identifier(e.Id) && e.Target?.Length is not > 4096 && e.Edge?.Length is not > 4096) &&
            p.Chain.Select(e => e.Id).Distinct().Count() == p.Chain.Length));
        return presets;
    }

    internal void SavePreset(string name, bool remove = false)
    {
        PluginManifest.Check(PluginManifest.Label(name));
        var list = Presets().Where(p => p.Name != name).ToList();
        if (!remove)
        {
            var chain = OrderedEffects().Select(s => s.Snapshot()).ToArray();
            PluginManifest.Check(chain.Length > 0 && list.Count < 256);
            list.Add(new(name, chain));
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(list.ToArray(), PluginJson.Default.PluginPresetArray);
        PluginManifest.Check(bytes.Length <= 8 * 1024 * 1024);
        ConfigurationFiles.WriteAtomic(Files.Presets, s => s.Write(bytes));
    }

    internal void RestorePreset(string name)
    {
        var preset = Presets().Single(p => p.Name == name);
        var effects = OrderedEffects().ToDictionary(s => s.Manifest.Id);
        if (effects.Count != preset.Chain.Length || preset.Chain.Any(e => !effects.ContainsKey(e.Id)))
            throw new InvalidDataException(L10n.T("Plugin.PresetMismatch"));
        CommitChain(preset.Chain.Select(e => (effects[e.Id], e)));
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

    private void CommitChain(IEnumerable<(PluginSlot Slot, PluginEffect Next)> changes)
    {
        Stack<(PluginSlot Slot, PluginEffect Old)> undo = [];
        try
        {
            foreach (var (slot, next) in changes)
            {
                var old = slot.Snapshot();
                slot.SetEffect(next);
                undo.Push((slot, old));
            }
        }
        catch
        {
            foreach (var (slot, old) in undo) slot.SetEffect(old);
            throw;
        }
        finally { RefreshEffects(); }
    }
}
