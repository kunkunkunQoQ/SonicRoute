using System.Text.Json;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginUi
{
    private readonly Dictionary<int, string> _keys = [];
    private volatile string[] _topics = [];
    internal static bool Foreground => _clients?.Any(c => c._topics.Contains("foreground")) == true;
    internal static volatile bool Sessions;

    private void Register(string id, JsonElement data)
    {
        PluginManifest.Check(Has("ui.modify_existing") && PluginManifest.Identifier(id));
        int vk = data.Int("vk"), mods = data.Int("modifiers");
        PluginManifest.Check(vk == 0 || vk is >= 8 and <= 254 && mods is >= 1 and <= 15);
        foreach (var old in _keys.Where(p => p.Value == id).ToArray())
        {
            Host.PluginWindow.UnregisterHotkey(old.Key);
            _keys.Remove(old.Key);
        }
        if (vk == 0) return;
        PluginManifest.Check(_keys.Count < 8);
        int key = 0x9000;
        while (key < 0x9100 && _clients!.Any(c => c._keys.ContainsKey(key))) key++;
        bool ok = key < 0x9100 && Host.PluginWindow.RegisterHotkey(key, (uint)mods | 0x4000, (uint)vk);
        if (ok) _keys[key] = id;
        Send(new("hotkeys.result", Id: id, Ok: ok));
    }

    private void Subscribe(string[] topics)
    {
        PluginManifest.Check(Has("events.subscribe") && topics.Length <= 8);
        foreach (string topic in topics)
            PluginManifest.Check(PluginCapabilities.AllowsEvent(slot.Manifest, topic));
        _topics = topics;
        Host.RefreshForegroundInterest();
        RefreshSessions();
        RefreshAnalysis();
    }

    private static void RefreshSessions()
    {
        bool enabled = _clients?.Any(c => c._topics.Contains("app.session")) == true;
        if (enabled == Sessions) return;
        Sessions = enabled;
        AppPlaybackRestore.EnsureWatchingActiveIdentities();
    }

    internal static bool Signal(ShellSignal s)
    {
        if (_clients == null) return false;
        if (s.Kind == ShellSignalKind.Hotkey)
            foreach (var c in _clients)
                if (c.Online && c._keys.TryGetValue((int)s.Value, out var id))
                {
                    c.Send(new("hotkey", Id: id));
                    return true;
                }
        if (s.Kind == ShellSignalKind.Foreground) Publish("foreground", s.Window.ToString());
        if (s.Kind == ShellSignalKind.Device) Publish("device", s.Value.ToString());
        return false;
    }

    internal static void Volume(VolumeState state, string? key) =>
        Publish("volume", state.Percent + "," + (state.Muted ? "1" : "0"), key);

    internal static void Publish(string topic, string? value = null, string? context = null)
    {
        if (_clients is not { } clients) return;
        foreach (var c in clients)
            if (c._topics.Contains(topic))
                c.Send(new("event", Node: topic, Value: value, Text: context));
    }
}
