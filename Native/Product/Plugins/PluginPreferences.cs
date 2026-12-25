using System.Text.Json;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginSlot
{
    private int _dirty;
    internal void Persist(PluginView view, string? changedKey = null)
    {
        if (view.Persist.Length == 0 || view.Disposed || !view.Client.Online) return;
        if (changedKey != null && !view.Persist.Contains(changedKey)) return;
        var snapshot = view.Tree.State.Where(p => view.Persist.Contains(p.Key)).ToDictionary();
        lock (State)
        {
            State.ViewState ??= [];
            if (State.ViewState.Where(x => x.Key != view.Id).SelectMany(x => x.Value).Concat(snapshot)
                .Sum(p => (long)p.Key.Length + p.Value.Length) > 524288)
            {
                Log = "ViewState limit exceeded";
                view.Client.Send(new("ui.error", Id: view.Id, Text: "view_state_overflow"));
                return;
            }
            if (snapshot.Count == 0) State.ViewState.Remove(view.Id);
            else State.ViewState[view.Id] = snapshot;
        }
        if (Interlocked.Exchange(ref _dirty, 1) == 0)
            _ = FlushAsync();
    }

    private async Task FlushAsync()
    {
        await Task.Delay(250).ConfigureAwait(false);
        try { await Host.ManageAsync(() => { if (Host.Slots.Contains(this)) FlushView(); return Task.CompletedTask; }).ConfigureAwait(false); }
        catch (Exception e) { Log = e.Message; }
    }

    private void FlushView()
    {
        if (Interlocked.Exchange(ref _dirty, 0) != 0) Save();
    }
}

// A portable backup is never an executable approval or a development directory.
internal sealed record PluginPreferences(string Id, Dictionary<string,string> Settings,
    Dictionary<string,string>? Parameters, int Order, Dictionary<string, PluginNavPreference>? Navigation,
    PluginEffect[]? Instances = null, bool DspBypass = false, Dictionary<string, Dictionary<string, string>>? ViewState = null)
{
    internal static byte[] Export()
    {
        var files = new PluginFiles(ApplicationHost.PluginPath);
        PluginFiles.Safe(files.Packages);
        var items = new List<PluginPreferences>();
        if (Directory.Exists(files.Packages))
            foreach (string path in Directory.EnumerateDirectories(files.Packages))
            {
                string id = Path.GetFileName(path);
                if (!PluginManifest.Identifier(id)) continue;
                var state = files.Load(id);
                items.Add(new(id, state.Settings, state.Parameters, state.DspOrder, state.Navigation, state.Instances, state.DspBypass, state.ViewState));
            }
        return JsonSerializer.SerializeToUtf8Bytes(items.ToArray(), PluginJson.Default.PluginPreferencesArray);
    }

    internal static void Validate(PluginPreferences[] items)
    {
        PluginManifest.Check(items != null && items.Length <= 512);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in items)
        {
            PluginManifest.Check(p != null && PluginManifest.Identifier(p.Id) && seen.Add(p.Id) &&
                p.Order is >= -999 and <= 999 &&
                p.Settings is { Count: <= 256 } && p.Settings.All(kv => kv.Key != null && kv.Value != null) &&
                (p.Parameters == null || p.Parameters.Count <= 256 &&
                    p.Parameters.All(k => PluginManifest.Identifier(k.Key) && k.Value is { Length: <= 128 })) &&
                (p.Navigation == null || p.Navigation.Count <= 128 &&
                    p.Navigation.All(v => PluginManifest.Identifier(v.Key) && v.Value?.Valid == true)));
            if (p.ViewState is { } views)
            {
                PluginManifest.Check(views.Count <= PluginCapabilities.ViewLimit);
                long totalChars = 0;
                foreach (var (viewId, dict) in views)
                {
                    PluginManifest.Check(PluginManifest.Identifier(viewId) && dict != null && dict.Count <= 4096);
                    foreach (var (k, v) in dict)
                    {
                        PluginManifest.Check(PluginManifest.Identifier(k) && v is { Length: <= 32768 });
                        totalChars += k.Length + v.Length;
                        PluginManifest.Check(totalChars <= 524288);
                    }
                }
            }
            if (p.Instances is { } effects)
            {
                PluginManifest.Check(effects.Length <= 128 && effects.All(f => f != null && PluginManifest.Identifier(f.Id) &&
                    f.Id != p.Id && f.Order is >= -999 and <= 999 &&
                    f.Target?.Length is not > 4096 && f.Edge?.Length is not > 4096 &&
                    f.Parameters is { Count: <= 256 } && f.Parameters.All(k => PluginManifest.Identifier(k.Key) && k.Value is { Length: <= 128 })) &&
                    effects.DistinctBy(f => f.Id).Count() == effects.Length);
            }
        }
    }

    internal static void Restore(PluginPreferences[] items, Dictionary<string, byte[]?> changes)
    {
        Validate(items);
        var files = new PluginFiles(ApplicationHost.PluginPath);
        foreach (var p in items)
        {
            if (!Directory.Exists(files.Package(p.Id))) continue;
            var manifest = PluginFiles.Read(files.Package(p.Id));
            var state = files.Load(p.Id);
            foreach (var f in manifest.SettingsSchema ?? [])
                if (p.Settings.TryGetValue(f.Key, out var text) && f.Accepts(text)) state.Settings[f.Key] = text;
            if (p.Instances is { } effects)
                PluginManifest.Check(effects.All(f => !(PluginDsp.IsCaptureTarget(f.Target) && !manifest.Grants.Contains("audio.capture"))));
            state.Instances = p.Instances;
            state.Parameters = p.Parameters;
            state.DspOrder = p.Order;
            state.DspBypass = p.DspBypass;
            state.Navigation = p.Navigation;
            state.ViewState = p.ViewState;
            state.Approval = null;
            state.WatchSource = false;
            state.Tripped = false;
            state.LastError = null;
            string root = "Plugins/" + BuildIdentity.Edition;
            changes.Add(root + "/state/" + p.Id + ".json", JsonSerializer.SerializeToUtf8Bytes(state, PluginJson.Default.PluginState));
            changes.Add(root + "/enabled/" + p.Id, null);
        }
    }
}
