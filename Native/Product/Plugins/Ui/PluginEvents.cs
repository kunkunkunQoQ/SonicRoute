using System.Text.Json;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginUi
{
    private readonly Dictionary<int, (string Id, string Page)> _keys = [];
    private volatile string[] _topics = [];
    private volatile bool _jsonEvents;
    internal static bool Foreground => _clients?.Any(c => c._topics.Contains("foreground")) == true;
    internal static volatile bool Sessions;
    internal static bool WatchingGroups => _clients?.Any(c => c._topics.Contains("group")) == true;

    private void Register(string id, JsonElement data)
    {
        PluginManifest.Check(Has("ui.modify_existing") && PluginManifest.Identifier(id));
        int vk = data.Int("vk"), mods = data.Int("modifiers");
        PluginManifest.Check(vk == 0 || vk is >= 8 and <= 254 && mods is >= 1 and <= 15);
        string page = data.Str("page");
        PluginManifest.Check(page == "" || Has("ui.page") && PluginManifest.Identifier(page));
        foreach (var old in _keys.Where(p => p.Value.Id == id).ToArray())
        {
            Host.PluginWindow.UnregisterHotkey(old.Key);
            _keys.Remove(old.Key);
        }
        if (vk == 0) return;
        PluginManifest.Check(_keys.Count < 8);
        int key = 0x9000;
        while (key < 0x9100 && _clients!.Any(c => c._keys.ContainsKey(key))) key++;
        bool ok = key < 0x9100 && Host.PluginWindow.RegisterHotkey(key, (uint)mods | 0x4000, (uint)vk);
        if (ok) _keys[key] = (id, page);
        if (!ok && slot.Manifest.Ui != null) slot.Log = L10n.T("Plugin.HotkeyBusy");
        Send(new("hotkeys.result", Id: id, Ok: ok));
    }

    private void Subscribe(string[] topics, JsonElement targets, string? format)
    {
        PluginManifest.Check(Has("events.subscribe") && topics.Length <= 9 && format is null or "text" or "json");
        foreach (string topic in topics)
            PluginManifest.Check(PluginCapabilities.AllowsEvent(slot.Manifest, topic));
        if (targets.ValueKind != JsonValueKind.Undefined)
        {
            PluginManifest.Check(Has("audio.analysis") && targets.ValueKind == JsonValueKind.Array &&
                targets.GetArrayLength() is > 0 and <= 8);
            _targets = targets.EnumerateArray().Select(v => PluginCapture.Key(v.GetString() ?? "")).Distinct().ToArray();
        }
        else _targets = ["system"];
        _jsonEvents = format == "json";
        _topics = topics;
        InitialReading = true;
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
                if (c.Online && c._keys.TryGetValue((int)s.Value, out var key))
                {
                    if (key.Page.Length != 0) c.OpenPage(key.Page);
                    else if (c.Slot.Manifest.Ui != null) c.Invoke(key.Id);
                    c.Send(new("hotkey", Id: key.Id));
                    return true;
                }
        if (s.Kind == ShellSignalKind.Foreground) Publish("foreground", s.Window.ToString(), data: new(Hwnd: s.Window));
        if (s.Kind == ShellSignalKind.Device) Publish("device", s.Value.ToString(), data: new(Code: (long)s.Value));
        return false;
    }

    internal static void Volume(VolumeState state, string? key) =>
        Publish("volume", state.Percent + "," + (state.Muted ? "1" : "0"), key, new(key, state.Percent, state.Muted));

    internal static void Publish(string topic, string? value = null, string? context = null, PluginEvent data = default)
    {
        if (_clients is not { } clients) return;
        foreach (var c in clients)
            if (c._topics.Contains(topic))
                c.Send(c._jsonEvents ? data.Frame(topic) : new("event", Node: topic, Value: value, Text: context));
    }
}
