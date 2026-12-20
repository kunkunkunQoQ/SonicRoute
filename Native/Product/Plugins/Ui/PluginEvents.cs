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
        PluginManifest.Check(_keys.Count < 128);
        int key = 0x9000;
        while (key < 0x9100 && _clients!.Any(c => c._keys.ContainsKey(key))) key++;
        bool ok = key < 0x9100 && Host.PluginWindow.RegisterHotkey(key, (uint)mods | 0x4000, (uint)vk);
        if (ok) _keys[key] = (id, page);
        if (!ok && slot.Manifest.Ui != null) slot.Log = L10n.T("Plugin.HotkeyBusy");
        Send(new("hotkeys.result", Id: id, Ok: ok));
    }

    private bool _background;
    private int _hz = 20;
    private uint _cursor;
    private long _due;
    private long _telemetryDue;
    private int _telemetryReading;
    private string? _telemetryStream;
    private string? _lastTelemetry;
    internal void ResetTelemetryCache() => _lastTelemetry = null;
    private readonly Dictionary<string, long> _sent = [];

    private void Subscribe(PluginFrame f, JsonElement data)
    {
        var topics = f.Nodes ?? [];
        bool incremental = f.Verb is "add" or "remove";
        PluginManifest.Check(Has("events.subscribe") && f.Format is null or "text" or "json" &&
            f.Verb is null or "add" or "remove" or "replace" && topics.All(t => PluginCapabilities.AllowsEvent(slot.Manifest, t)));
        var targets = data.Get("targets");
        var inputs = incremental ? _targets : ["system"];
        if (targets.ValueKind != JsonValueKind.Undefined)
        {
            PluginManifest.Check(Has("audio.analysis") && targets.ValueKind == JsonValueKind.Array && targets.GetArrayLength() > 0);
            inputs = targets.EnumerateArray().Select(v => PluginCapture.Key(v.GetString() ?? "")).Distinct().ToArray();
            PluginManifest.Check(Has("audio.capture") || !inputs.Any(k => k.StartsWith("capture:", StringComparison.Ordinal)));
        }
        bool background = incremental && data.Get("background").ValueKind == JsonValueKind.Undefined ? _background : data.Flag("background");
        PluginManifest.Check(!background || Has("audio.background") && Has("audio.analysis"));
        _profile = AnalysisTarget.Parse("", data, incremental ? _profile : null);
        if (data.Get("stream") is { ValueKind: not JsonValueKind.Undefined } streamEl)
        {
            string? stream = streamEl.ValueKind == JsonValueKind.Null ? null : streamEl.GetString();
            PluginManifest.Check(stream == null || PluginManifest.Identifier(stream));
            _telemetryStream = stream;
        }
        else if (!incremental) _telemetryStream = null;
        _background = background;
        _hz = Math.Clamp(data.Int("hz", incremental ? _hz : 20), 1, 240);
        _targets = inputs;
        _sent.Clear();
        _due = _telemetryDue = 0;
        _lastTelemetry = null;
        if (!incremental || f.Format != null) _jsonEvents = f.Format == "json";
        _topics = (f.Verb switch { "add" => _topics.Union(topics), "remove" => _topics.Except(topics), _ => topics.Distinct() }).ToArray();
        InitialReading = true;
        Host?.RefreshForegroundInterest();
        RefreshSessions();
        if (topics.Contains("external")) Snapshot("external");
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
        if (s.Kind == ShellSignalKind.Foreground) PublishForeground(s.Window);
        if (s.Kind == ShellSignalKind.Device) Snapshot("device", (long)s.Value);
        return false;
    }

    internal static void Volume(VolumeState state, string? key) =>
        Publish("volume", state.Percent + "," + (state.Muted ? "1" : "0"), key, new(key, state.Percent, state.Muted));

    internal static void Publish(string topic, string? value = null, string? context = null, PluginEvent data = default)
    {
        if (_clients is not { } clients) return;
        foreach (var c in clients)
        {
            if (!c.Online || !c._topics.Contains(topic)) continue;
            if ((topic is "theme" or "plugin" or "peer") && data.Target == c.Slot.Manifest.Id) continue;
            if (topic == "peer" && !c.Has("plugins.connect")) continue;
            if (c.Slot.Manifest.Ui?.Events is { } bindings && bindings.TryGetValue(topic, out var actionKey))
            {
                var client = c;
                client.Host?.PostContinuation(() => client.Invoke(actionKey, value: value, context: context ?? data.Target));
                continue;
            }
            c.Send(c._jsonEvents ? data.Frame(topic) : new("event", Node: topic, Value: value, Text: context));
        }
    }
}
