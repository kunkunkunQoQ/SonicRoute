using System.Text.Json;

namespace SonicRoute.Native.Product;

// No expression evaluator. Only a host input event can invoke a declared action.
internal sealed record PluginDeclaration(JsonElement? Theme = null, JsonElement[]? Views = null,
    Dictionary<string, PluginFrame>? Actions = null, JsonElement[]? Hotkeys = null)
{
    internal void Validate(PluginManifest m)
    {
        PluginManifest.Check((Views?.Length ?? 0) <= PluginCapabilities.ViewLimit &&
            (Hotkeys?.Length ?? 0) <= 128 && (Actions?.Count ?? 0) <= 1024 &&
            (Theme != null || Views?.Length > 0 || Hotkeys?.Length > 0));
        if (Theme is { } theme)
        {
            PluginManifest.Check(m.Permissions.Contains("ui.visuals"));
            _ = PluginSkin.Parse(theme);
        }
        HashSet<string> ids = [], slots = [], pages = [];
        foreach (var view in Views ?? [])
        {
            string id = view.Str("id"), target = view.Str("slot");
            PluginManifest.Check(PluginManifest.Identifier(id) && ids.Add(id) && PluginCapabilities.AllowsSlot(m, target) &&
                (target == "main.sidebar" ? pages.Add(id) : slots.Add(target)));
            _ = new PluginUiTree(view, m.Permissions.Contains("audio.analysis"), m.Permissions.Contains("audio.capture"));
            if (view.Get("nav") is { ValueKind: not JsonValueKind.Undefined } nav) _ = new PluginNavigation().Patch(nav);
        }
        foreach (var (key, action) in Actions ?? [])
            PluginManifest.Check(PluginManifest.Identifier(key) && action != null && action.Type switch
            {
                "control" => PluginHost.Allowed(m, action) && action.Format is null or "text" or "json" &&
                    action.Args!.Sum(s => s.Length) < PluginWire.LineLimit &&
                    (action.Node == null || PluginManifest.Identifier(action.Node)),
                "run-rule" => m.Grants.Contains("control.write") && PluginManifest.Label(action.Value),
                "openPage" => pages.Contains(action.Value!),
                "osd.show" => m.Permissions.Contains("osd.show") && PluginManifest.Label(action.Text),
                _ => false
            });
        ids.Clear();
        foreach (var key in Hotkeys ?? [])
            PluginManifest.Check(m.Permissions.Contains("ui.modify_existing") && PluginManifest.Identifier(key.Str("id")) &&
                ids.Add(key.Str("id")) && key.Int("vk") is >= 8 and <= 254 && key.Int("modifiers") is >= 1 and <= 15 &&
                (key.Str("page") == "" ? Actions?.ContainsKey(key.Str("id")) == true : pages.Contains(key.Str("page"))));
    }
}

internal sealed partial class PluginUi
{
    private bool _executing;
    private Action? _lastChange;
    private CancellationTokenSource? _actions;

    internal void Attach(PluginDeclaration ui)
    {
        try
        {
            foreach (var view in ui.Views ?? []) Apply(new("ui.set_view", Id: view.Str("id"), Ui: view));
            if (ui.Theme is { } theme) Apply(new("theme.override", Ui: theme));
            foreach (var key in ui.Hotkeys ?? []) Apply(new("hotkeys.register", Id: key.Str("id"), Ui: key));
        }
        catch { Detach(); throw; }
    }

    internal void Invoke(string key, PluginView? view = null, string? value = null, string? context = null, bool change = false)
    {
        if (!Online || slot.Manifest.Ui?.Actions?.GetValueOrDefault(key) is not { } action) return;
        string Expand(string s) => s switch { "$value" => value ?? "", "$context" => context ?? "", _ => s };
        switch (action.Type)
        {
            case "openPage": OpenPage(action.Value!); break;
            case "osd.show": Apply(action with { Text = Expand(action.Text!) }); break;
            default:
                if (_executing)
                {
                    if (change) _lastChange = () => Invoke(key, view, value, context, true);
                    return;
                }
                var token = (_actions ??= new()).Token;
                _executing = true;
                var msg = action.Type == "run-rule" ? new PluginFrame("control", Verb: "run-rule", Args: [action.Value!]) :
                    action with { Args = action.Args!.Select(Expand).ToArray() };
                _ = Task.Run(async () =>
                {
                    string result;
                    try { result = Online ? await slot.Host.ControlAsync(slot.Manifest, msg, token).ConfigureAwait(false) : ""; }
                    catch (Exception e) { result = "error: " + e.Message; }
                    Host.PostContinuation(() =>
                    {
                        _executing = false;
                        if (!Online) return;
                        if (result.StartsWith("error:", StringComparison.Ordinal)) slot.Log = result;
                        else if (view is { Disposed: false } && msg.Node != null)
                        {
                            try { view.Tree.Set(msg.Node, result); slot.Persist(view); view.Invalidate(); }
                            catch (InvalidDataException e) { slot.Log = e.Message; }
                        }
                        var latest = _lastChange;
                        _lastChange = null;
                        latest?.Invoke();
                    });
                });
                break;
        }
    }
}
