using System.Text.Json;

namespace SonicRoute.Native.Product;

// Discovery and authorization share the same catalog. Never infer access from a client request.
internal sealed record PluginCapabilities(string[] Permissions, string[] Slots, string[] Events,
    bool MultiPage, int MaxViews, int MaxNodes, int MaxCommands, int MaxFps, string[] Widgets, string[] Features)
{
    internal const int ViewLimit = 64, CommandLimit = 16384;
    public Dictionary<string, int>? Versions { get; init; }
    public string[]? Missing { get; init; }
    public int MaxViewBytes => PluginWire.LargeLimit;

    private static readonly Dictionary<string, string> SlotsByName = new()
    {
        ["main.sidebar"] = "ui.page",
        ["main.header.actions"] = "ui.modify_existing",
        ["quickpanel.header"] = "ui.modify_existing",
        ["quickpanel.footer"] = "ui.modify_existing",
        ["quickpanel.app_row.trailing"] = "ui.modify_existing",
        ["canvas.node.overlay"] = "ui.modify_existing",
        ["canvas.wire.badge"] = "ui.modify_existing",
        ["canvas.context_menu"] = "ui.modify_existing",
        ["group.context_menu"] = "ui.modify_existing",
        ["device.context_menu"] = "ui.modify_existing",
        ["device.presets"] = "ui.modify_existing",
        ["tray.menu"] = "ui.modify_existing",
        ["hotkeys.register"] = "ui.modify_existing",
        ["main.backdrop"] = "ui.visuals",
        ["main.overlay"] = "ui.visuals",
        ["osd.replace"] = "ui.visuals"
    };

    internal static readonly string[] DeclarativeTopics = ["app.session", "foreground", "device", "route", "volume", "mic.mute", "group", "rule", "theme", "language", "preferences", "main", "quickpanel", "plugin", "external"];
    private static readonly string[] Topics = [.. DeclarativeTopics, "peer"];
    private static readonly string[] Analysis = ["audio.meter", "audio.fft"];
    private static readonly string[] Elements = [
        "row", "column", "grid", "stack", "split", "scroll", "box", "text", "icon", "image", "divider", "spacer",
        "button", "toggle", "slider", "knob", "segmented", "select", "text_input", "hotkey_recorder", "color_picker",
        "device_picker", "app_picker", "file_picker", "meter", "spectrum", "curve", "canvas",
        "card", "section_header", "badge", "progress", "accent_button", "secondary_button", "icon_button",
        "checkbox", "radio", "settings_switch", "volume_slider", "value_slider", "numeric", "search",
        "folder_picker", "group_picker", "menu_button", "tabs", "dock_rail", "reorder_list", "collapsible", "range_slider"
    ];
    internal static bool AllowsWidget(string type, bool analysis) =>
        Elements.Contains(type) && (analysis || type is not ("meter" or "spectrum"));

    internal static bool AllowsSlot(PluginManifest m, string slot) =>
        SlotsByName.TryGetValue(slot, out var permission) && m.Permissions.Contains(permission);

    internal static bool AllowsEvent(PluginManifest m, string topic) =>
        m.Permissions.Contains("events.subscribe") &&
        ((topic == "peer" ? m.Grants.Contains("plugins.connect") : Topics.Contains(topic)) ||
         (m.Permissions.Contains("audio.analysis") && Analysis.Contains(topic)) ||
         (topic == "dsp.telemetry" && m.Runtime == "hybrid"));

    internal static PluginCapabilities For(PluginManifest m, JsonElement? request = null)
    {
        var slots = SlotsByName.Keys.Where(s => AllowsSlot(m, s)).ToArray();
        List<string> features = ["host.negotiate", "runtime.declarative", "runtime.hybrid", "runtime.scripts", "wire.large_frames", "wire.split_pipe"];
        if (m.Runtime == "hybrid")
        {
            features.AddRange(["dsp.get", "dsp.set", "dsp.curve", "dsp.telemetry", "dsp.automate", "dsp.instances", "dsp.remove", "dsp.reset"]);
            if (m.Grants.Contains("control.read")) features.Add("dsp.targets");
            if (m.Permissions.Contains("events.subscribe")) features.Add("dsp.telemetry_push");
        }
        if (m.HasProcess && (m.Grants.Contains("control.read") || m.Grants.Contains("control.write")))
            features.Add("dsp.presets");
        if (slots.Length != 0)
            features.AddRange(["ui.register_view", "ui.patch_state", "ui.styles", "ui.component_args", "canvas.draw_list", "canvas.bind", "canvas.dirty", "ui.shared_slots", "ui.scroll", "ui.scroll_events", "ui.frame", "ui.resize", "ui.cursor", "ui.image_fit", "ui.persist", "ui.keyboard", "canvas.image", "ui.confirm", "ui.prompt", "ui.rich_menu", "ui.multi_slot", "ui.open_external_page", "ui.collapsible", "ui.range_slider", "ui.custom_reorder", "ui.dynamic_options", "ui.slider_step", "ui.slider_log", "ui.file_picker_options"]);
        if (m.Permissions.Contains("ui.visuals")) features.AddRange(["canvas.surface", "theme.override"]);
        if (m.Permissions.Contains("ui.modify_existing")) features.Add("hotkeys.register");
        if (AllowsSlot(m, "main.sidebar")) features.AddRange(["ui.sidebar", "ui.patch_nav", "ui.open_page"]);
        if (AllowsEvent(m, "audio.fft")) features.Add("audio.targets");
        if (m.Grants.Contains("audio.analysis")) features.AddRange(["audio.fft_config", "audio.fft_log", "audio.meter_stereo"]);
        if (m.Permissions.Contains("osd.show")) features.Add("osd.show");
        if (m.Permissions.Contains("events.subscribe")) features.AddRange(["events.json", "events.incremental"]);
        if (m.Grants.Contains("ui.shell")) features.Add("shell.open");
        if (m.Grants.Contains("plugins.connect")) features.AddRange(["peer.publish", "peer.get", "peer.send", "peer.call", "peer.list", "peer.describe"]);
        if (m.Grants.Contains("audio_sink")) features.AddRange(["audio.sink_meta", "audio.ring_telemetry", "audio.stream_mode", "audio.internal_sink"]);
        if (m.Grants.Contains("audio.background")) features.Add("audio.background");
        if (m.Grants.Contains("audio_sink") && m.Grants.Contains("audio.analysis")) features.Add("audio.tap");
        if (m.Grants.Contains("audio.capture")) features.Add("audio.capture");
        if (m.Grants.Contains("automation_condition")) features.Add("condition");
        if (m.Grants.Contains("automation_action")) features.AddRange(["choices","action.payload"]);
        if (m.Grants.Contains("control.read"))
            features.AddRange(["status", "rules", "rules.detail", "rules.history", "mirror.status", "mirror.gain", "volume.links", "mic.mute", "auto.restore", "diagnostics", "hotkeys", "devices.format", "apps.volume"]);
        if (m.Grants.Contains("control.write"))
            features.AddRange(["rules.toggle", "mirror.gain", "volume.links", "mic.mute", "auto.restore", "group.input", "group.mirror"]);
        if (m.Grants.Contains("control.read") || m.Grants.Contains("control.write")) features.Add("control.json");
        if (m.Permissions.Contains("automation_action")) features.Add("action.parameters");
        if (m.Permissions.Contains("automation_trigger")) features.Add("trigger.typed");
#if SONICROUTE_PHONE
        if (m.Permissions.Contains("audio.analysis") || m.Permissions.Contains("audio_sink") || m.Grants.Contains("control.read"))
            features.Add("audio.external");
        if (m.Grants.Contains("control.read") || m.Grants.Contains("control.write"))
            features.Add("control.cross_device");
#endif
        if (m.Grants.Contains("control.read")) features.Add("group.read");
        if (m.Grants.Contains("control.write")) features.AddRange(["group.write", "group.manage", "group.members", "run-rule"]);
        features = features.Distinct(StringComparer.Ordinal).ToList();
        var versions = features.ToDictionary(f => f, _ => 1);
        List<string>? missing = null;
        if (request?.Get("versions") is { ValueKind: not JsonValueKind.Undefined } requested)
        {
            PluginManifest.Check(requested.ValueKind == JsonValueKind.Object);
            var selected = new Dictionary<string, int>();
            int count = 0;
            foreach (var pair in requested.EnumerateObject())
            {
                PluginManifest.Check(++count <= 96 && PluginManifest.Identifier(pair.Name));
                int max = pair.Value.GetInt32();
                PluginManifest.Check(max > 0);
                if (versions.TryGetValue(pair.Name, out int supported)) selected.Add(pair.Name, Math.Min(supported, max));
            }
            versions = selected;
        }
        if (request?.Get("required") is { ValueKind: not JsonValueKind.Undefined } required)
        {
            PluginManifest.Check(required.ValueKind == JsonValueKind.Object);
            int count = 0;
            foreach (var pair in required.EnumerateObject())
            {
                int min = pair.Value.GetInt32();
                PluginManifest.Check(++count <= 96 && PluginManifest.Identifier(pair.Name) && min > 0);
                if (versions.GetValueOrDefault(pair.Name) < min) (missing ??= []).Add(pair.Name);
            }
        }
        // Older clients use the legacy name in their handshake.
        return new(m.Permissions.Contains("control") ? [.. m.Grants, "control"] : m.Permissions,
            slots, Topics.Concat(Analysis).Concat(["dsp.telemetry"]).Where(t => AllowsEvent(m, t)).ToArray(),
            AllowsSlot(m, "main.sidebar"), ViewLimit, PluginUiTree.MaxNodes, CommandLimit, 0,
            slots.Length == 0 ? [] : Elements.Where(w => AllowsWidget(w, m.Permissions.Contains("audio.analysis"))).ToArray(),
            features.ToArray()) { Versions = versions, Missing = missing?.ToArray() };
    }
}
