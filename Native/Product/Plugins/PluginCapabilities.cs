namespace SonicRoute.Native.Product;

// Discovery and authorization share the same catalog. Never infer access from a client request.
internal sealed record PluginCapabilities(string[] Permissions, string[] Slots, string[] Events,
    bool MultiPage, int MaxViews, int MaxNodes, int MaxCommands, int MaxFps)
{
    internal const int ViewLimit = 16, CommandLimit = 512, FrameLimit = 60;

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
        ["tray.menu"] = "ui.modify_existing",
        ["hotkeys.register"] = "ui.modify_existing",
        ["main.backdrop"] = "ui.visuals",
        ["main.overlay"] = "ui.visuals",
        ["osd.replace"] = "ui.visuals"
    };

    private static readonly string[] Topics = ["app.session", "foreground", "device", "route", "volume", "mic.mute"];
    private static readonly string[] Analysis = ["audio.meter", "audio.fft"];

    internal static bool AllowsSlot(PluginManifest m, string slot) =>
        SlotsByName.TryGetValue(slot, out var permission) && m.Permissions.Contains(permission);

    internal static bool AllowsEvent(PluginManifest m, string topic) =>
        m.Permissions.Contains("events.subscribe") &&
        (Topics.Contains(topic) || (m.Permissions.Contains("audio.analysis") && Analysis.Contains(topic)));

    internal static PluginCapabilities For(PluginManifest m) => new(m.Permissions,
        SlotsByName.Keys.Where(s => AllowsSlot(m, s)).ToArray(),
        Topics.Concat(Analysis).Where(t => AllowsEvent(m, t)).ToArray(),
        AllowsSlot(m, "main.sidebar"), ViewLimit, PluginUiTree.MaxNodes, CommandLimit, FrameLimit);
}
