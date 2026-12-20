using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SonicRoute.Native.Product;

// No expression evaluator. Only a host input event or low-frequency bus event can invoke a declared action.
internal sealed record PluginDeclaration(JsonElement? Theme = null, JsonElement[]? Views = null,
    Dictionary<string, PluginFrame>? Actions = null, JsonElement[]? Hotkeys = null,
    Dictionary<string, string>? Events = null)
{
    private static bool ValidJsonPath(string? path)
    {
        if (path is not { Length: > 0 and <= 128 }) return false;
        foreach (var part in path.Split('.'))
            if (part.Length == 0 || !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                return false;
        return true;
    }

    internal static bool MultiViewSlot(string slot) => slot is "main.sidebar" or "tray.menu" or "canvas.context_menu"
        or "group.context_menu" or "device.context_menu" or "device.presets" or "main.header.actions"
        or "quickpanel.header" or "quickpanel.footer" or "quickpanel.app_row.trailing";

    internal void Validate(PluginManifest m)
    {
        PluginManifest.Check((Views?.Length ?? 0) <= PluginCapabilities.ViewLimit &&
            (Hotkeys?.Length ?? 0) <= 128 && (Actions?.Count ?? 0) <= 1024 && (Events?.Count ?? 0) <= 32 &&
            (Theme != null || Views?.Length > 0 || Hotkeys?.Length > 0 || Events?.Count > 0));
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
                (target == "main.sidebar" ? pages.Add(id) : MultiViewSlot(target) || slots.Add(target)));
            bool menuSlot = target is "tray.menu" or "canvas.context_menu" or "group.context_menu" or "device.context_menu";
            if (view.Get("menu") is { ValueKind: JsonValueKind.Array } menuSpec)
                PluginManifest.Check(menuSpec.GetArrayLength() <= 512);
            _ = new PluginUiTree(view, m.Permissions.Contains("audio.analysis"), m.Permissions.Contains("audio.capture"), allowMenuOnly: menuSlot);
            if (view.Get("nav") is { ValueKind: not JsonValueKind.Undefined } nav) _ = new PluginNavigation().Patch(nav);
        }
        foreach (var (key, action) in Actions ?? [])
            PluginManifest.Check(PluginManifest.Identifier(key) && action != null && action.Type switch
            {
                "control" => PluginHost.Allowed(m, action) && action.Format is null or "text" or "json" &&
                    action.Args!.Sum(s => s.Length) < PluginWire.LineLimit &&
                    (action.Node == null || PluginManifest.Identifier(action.Node)) &&
                    (action.Id == null || ids.Contains(action.Id)) &&
                    (action.Value == null || ValidJsonPath(action.Value)),
                "run-rule" => m.Grants.Contains("control.write") && PluginManifest.Label(action.Value),
                "openPage" => action.Value != null && (pages.Contains(action.Value) || PluginUi.ValidNavigationTarget(action.Value)),
                "osd.show" => m.Permissions.Contains("osd.show") && PluginManifest.Label(action.Text),
                "setState" => PluginManifest.Identifier(action.Node) && action.Value is { Length: <= 4096 } &&
                    (action.Id == null || ids.Contains(action.Id)),
                "sequence" => action.Args is { Length: >= 1 and <= 16 } && action.Args.All(a => a != null && Actions!.ContainsKey(a)),
                _ => false
            });
        // Reject cyclic or overly deep sequences statically.
        if (Actions != null)
        {
            foreach (var (key, action) in Actions)
                if (action.Type == "sequence") CheckSequence(key, Actions, [], 0);
        }
        if (Events != null)
        {
            PluginManifest.Check(m.Permissions.Contains("events.subscribe"));
            foreach (var (topic, actionKey) in Events)
                PluginManifest.Check(PluginCapabilities.DeclarativeTopics.Contains(topic) && Actions?.ContainsKey(actionKey) == true);
        }
        ids.Clear();
        foreach (var key in Hotkeys ?? [])
            PluginManifest.Check(m.Permissions.Contains("ui.modify_existing") && PluginManifest.Identifier(key.Str("id")) &&
                ids.Add(key.Str("id")) && key.Int("vk") is >= 8 and <= 254 && key.Int("modifiers") is >= 1 and <= 15 &&
                (key.Str("page") == "" ? Actions?.ContainsKey(key.Str("id")) == true : pages.Contains(key.Str("page"))));

        static void CheckSequence(string key, Dictionary<string, PluginFrame> all, HashSet<string> stack, int depth)
        {
            PluginManifest.Check(depth <= 4 && stack.Add(key));
            foreach (string step in all[key].Args!)
                if (all[step].Type == "sequence") CheckSequence(step, all, stack, depth + 1);
            stack.Remove(key);
        }
    }
}

internal sealed partial class PluginUi
{
    private readonly Queue<Func<Task>> _actionQueue = new();
    private readonly Dictionary<string, Func<Task>> _pendingChanges = [];
    private bool _draining;
    private CancellationTokenSource? _actions;

    internal void Attach(PluginDeclaration ui)
    {
        try
        {
            foreach (var view in ui.Views ?? []) Apply(new("ui.set_view", Id: view.Str("id"), Ui: view));
            if (ui.Theme is { } theme) Apply(new("theme.override", Ui: theme));
            foreach (var key in ui.Hotkeys ?? []) Apply(new("hotkeys.register", Id: key.Str("id"), Ui: key));
            if (ui.Events is { Count: > 0 } events)
            {
                _topics = events.Keys.ToArray();
                Host?.RefreshForegroundInterest();
                RefreshSessions();
            }
        }
        catch { Detach(); throw; }
    }

    internal static string ExpandTemplate(string template, PluginView? view, string? value, string? context)
    {
        if (!template.Contains('$')) return template;
        var sb = new StringBuilder(template.Length + 16);
        for (int i = 0; i < template.Length; i++)
        {
            if (template[i] != '$') { sb.Append(template[i]); continue; }
            var tail = template.AsSpan(i);
            if (tail.StartsWith("$value", StringComparison.Ordinal)) { sb.Append(value ?? ""); i += 5; }
            else if (tail.StartsWith("$context", StringComparison.Ordinal)) { sb.Append(context ?? ""); i += 7; }
            else if (tail.StartsWith("$state.", StringComparison.Ordinal))
            {
                int start = i + 7, end = start;
                while (end < template.Length && (char.IsAsciiLetterLower(template[end]) || char.IsAsciiDigit(template[end]) || template[end] is '-' or '_' or '.')) end++;
                string key = template[start..end];
                if (key.Length > 0)
                {
                    sb.Append(view?.Tree.State.GetValueOrDefault(key) ?? "");
                    i = end - 1;
                }
                else sb.Append('$');
            }
            else sb.Append('$');
        }
        return sb.ToString();
    }

    internal static string? ExtractJsonPath(string json, string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var cur = doc.RootElement;
            foreach (var segment in path.Split('.'))
            {
                if (cur.ValueKind == JsonValueKind.Object)
                {
                    if (!cur.TryGetProperty(segment, out cur)) return null;
                }
                else if (cur.ValueKind == JsonValueKind.Array &&
                    int.TryParse(segment, NumberStyles.None, CultureInfo.InvariantCulture, out int index) &&
                    index >= 0 && index < cur.GetArrayLength())
                {
                    cur = cur[index];
                }
                else return null;
            }
            return cur.ValueKind switch
            {
                JsonValueKind.String => cur.GetString() ?? "",
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Null => "",
                _ => cur.GetRawText()
            };
        }
        catch (JsonException) { return null; }
    }

    internal void Invoke(string key, PluginView? view = null, string? value = null, string? context = null, bool change = false)
    {
        if (!Online || slot.Manifest.Ui?.Actions?.GetValueOrDefault(key) is not { } action) return;
        if (action.Type is "openPage" or "osd.show" or "setState")
        {
            ExecuteLocalDeclarative(action, view, value, context);
            return;
        }
        Func<Task> work = () => ExecuteDeclarativeAsync(key, view, value, context, (_actions ??= new()).Token, 0);
        if (change)
        {
            _pendingChanges[key] = work;
        }
        else
        {
            if (_actionQueue.Count >= 16) { slot.Log = "Declarative action queue full"; return; }
            _actionQueue.Enqueue(work);
        }
        if (!_draining) _ = DrainDeclarativeAsync();
    }

    private async Task DrainDeclarativeAsync()
    {
        _draining = true;
        try
        {
            while (Online)
            {
                Func<Task>? next = null;
                if (_actionQueue.Count > 0) next = _actionQueue.Dequeue();
                else if (_pendingChanges.Count > 0)
                {
                    var first = _pendingChanges.First();
                    _pendingChanges.Remove(first.Key);
                    next = first.Value;
                }
                if (next == null) break;
                try { await next().ConfigureAwait(true); }
                catch (OperationCanceledException) { break; }
                catch (Exception e) { slot.Log = e.Message; }
            }
        }
        finally { _draining = false; }
    }

    private PluginView? TargetView(PluginFrame action, PluginView? current) =>
        action.Id != null ? _views.GetValueOrDefault(action.Id) : current ?? _views.Values.FirstOrDefault(v => !v.Disposed);

    private bool ExecuteLocalDeclarative(PluginFrame action, PluginView? view, string? value, string? context)
    {
        var target = TargetView(action, view);
        switch (action.Type)
        {
            case "openPage":
                OpenPage(action.Value!);
                return true;
            case "osd.show":
            {
                string text = ExpandTemplate(action.Text!, target, value, context);
                if (PluginManifest.Label(text)) Apply(action with { Text = text });
                return true;
            }
            case "setState":
            {
                if (target is { Disposed: false } && action.Node != null)
                {
                    string next = ExpandTemplate(action.Value ?? "", target, value, context);
                    try { target.Tree.Set(action.Node, next); slot.Persist(target); target.Invalidate(); }
                    catch (InvalidDataException e) { slot.Log = e.Message; return false; }
                }
                return true;
            }
            default: return false;
        }
    }

    private async Task<bool> ExecuteDeclarativeAsync(string key, PluginView? view, string? value, string? context, CancellationToken token, int depth)
    {
        if (!Online || token.IsCancellationRequested || depth > 4 || slot.Manifest.Ui?.Actions?.GetValueOrDefault(key) is not { } action)
            return false;
        if (action.Type is "openPage" or "osd.show" or "setState")
            return ExecuteLocalDeclarative(action, view, value, context);
        if (action.Type == "sequence")
        {
            foreach (string step in action.Args ?? [])
                if (!await ExecuteDeclarativeAsync(step, view, value, context, token, depth + 1).ConfigureAwait(true))
                    return false;
            return true;
        }
        var target = TargetView(action, view);
        var msg = action.Type == "run-rule"
            ? new PluginFrame("control", Verb: "run-rule", Args: [ExpandTemplate(action.Value!, target, value, context)])
            : action with { Args = action.Args!.Select(a => ExpandTemplate(a, target, value, context)).ToArray() };
        string result;
        try
        {
            result = await Task.Run(() => Online ? slot.Host.ControlAsync(slot.Manifest, msg, token) : Task.FromResult(""), token).ConfigureAwait(false);
        }
        catch (Exception e) { result = "error: " + e.Message; }
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Host.PostContinuation(() =>
        {
            if (!Online) { done.TrySetResult(false); return; }
            if (result.StartsWith("error:", StringComparison.Ordinal))
            {
                slot.Log = result;
                done.TrySetResult(false);
                return;
            }
            if (target is { Disposed: false } && msg.Node != null)
            {
                string bound = action.Value != null ? ExtractJsonPath(result, action.Value) ?? "" : result;
                if (bound.Length > 32768) bound = bound[..32768];
                try { target.Tree.Set(msg.Node, bound); slot.Persist(target); target.Invalidate(); }
                catch (InvalidDataException e) { slot.Log = e.Message; done.TrySetResult(false); return; }
            }
            done.TrySetResult(true);
        });
        return await done.Task.ConfigureAwait(true);
    }
}
