namespace SonicRoute.Native.Product;

// Discovery and authorization share the same catalog. Never infer access from a client request.
internal sealed record PluginCapabilities(string[] Permissions, string[] Slots, string[] Events,
    bool MultiPage, int MaxViews, int MaxNodes, int MaxCommands, int MaxFps, string[] Widgets, string[] Features)
{
    internal const int ViewLimit = 16, CommandLimit = 4096;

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

    private static readonly string[] Topics = ["app.session", "foreground", "device", "route", "volume", "mic.mute"];
    private static readonly string[] Analysis = ["audio.meter", "audio.fft"];
    private static readonly string[] Elements = [
        "row", "column", "grid", "stack", "split", "scroll", "box", "text", "icon", "image", "divider", "spacer",
        "button", "toggle", "slider", "knob", "segmented", "select", "text_input", "hotkey_recorder", "color_picker",
        "device_picker", "app_picker", "file_picker", "meter", "spectrum", "curve", "canvas",
        "card", "section_header", "badge", "progress", "accent_button", "secondary_button", "icon_button",
        "checkbox", "radio", "settings_switch", "volume_slider", "value_slider", "numeric", "search",
        "folder_picker", "group_picker", "menu_button", "tabs", "dock_rail", "reorder_list"
    ];
    internal static bool AllowsWidget(string type, bool analysis) =>
        Elements.Contains(type) && (analysis || type is not ("meter" or "spectrum"));

    internal static bool AllowsSlot(PluginManifest m, string slot) =>
        SlotsByName.TryGetValue(slot, out var permission) && m.Permissions.Contains(permission);

    internal static bool AllowsEvent(PluginManifest m, string topic) =>
        m.Permissions.Contains("events.subscribe") &&
        (Topics.Contains(topic) || (m.Permissions.Contains("audio.analysis") && Analysis.Contains(topic)));

    internal static PluginCapabilities For(PluginManifest m)
    {
        var slots = SlotsByName.Keys.Where(s => AllowsSlot(m, s)).ToArray();
        List<string> features = [];
        if (slots.Length != 0)
            features.AddRange(["ui.patch_state", "ui.styles", "ui.component_args", "canvas.draw_list", "canvas.bind", "canvas.dirty", "ui.shared_slots"]);
        if (m.Permissions.Contains("ui.visuals")) features.AddRange(["canvas.surface", "theme.override"]);
        if (m.Permissions.Contains("ui.modify_existing")) features.Add("hotkeys.register");
        if (AllowsSlot(m, "main.sidebar")) features.AddRange(["ui.sidebar", "ui.patch_nav", "ui.open_page"]);
        if (AllowsEvent(m, "audio.fft")) features.Add("audio.targets");
        if (m.Permissions.Contains("osd.show")) features.Add("osd.show");
        if (m.Permissions.Contains("events.subscribe")) features.Add("events.json");
        if (m.Grants.Contains("control.read") || m.Grants.Contains("control.write")) features.Add("control.json");
        if (m.Permissions.Contains("automation_action")) features.Add("action.parameters");
        if (m.Permissions.Contains("automation_trigger")) features.Add("trigger.typed");
#if SONICROUTE_PHONE
        if (m.Permissions.Contains("audio.analysis") || m.Permissions.Contains("audio_sink") || m.Grants.Contains("control.read"))
            features.Add("audio.external");
#endif
        if (m.Grants.Contains("control.read")) features.Add("group.read");
        if (m.Grants.Contains("control.write")) features.AddRange(["group.write", "run-rule"]);
        // Older clients use the legacy name in their handshake.
        return new(m.Permissions.Contains("control") ? [.. m.Grants, "control"] : m.Permissions,
            slots, Topics.Concat(Analysis).Where(t => AllowsEvent(m, t)).ToArray(),
            AllowsSlot(m, "main.sidebar"), ViewLimit, PluginUiTree.MaxNodes, CommandLimit, 0,
            slots.Length == 0 ? [] : Elements.Where(w => AllowsWidget(w, m.Permissions.Contains("audio.analysis"))).ToArray(),
            features.ToArray());
    }
}
