using System.Text.Json;
using SonicRoute.Native.Ui;
using SonicRoute.Core;

namespace SonicRoute.Native.Product;

internal sealed partial class ApplicationHost
{
    internal NativeApplicationWindow PluginWindow => _window;
    internal Task<bool> OpenPluginPageAsync(string address, CancellationToken token = default) => OnOwner(() =>
    {
        if (_disposed || token.IsCancellationRequested ||
            PluginUi.Pages().FirstOrDefault(v => !v.Hidden && v.PageAddress == address) is not { } page) return false;
        panelView?.Hide();
        Views.TrayMenuController.Shared.CloseActive();
        EnsureMainShell().OpenExtension(page);
        return true;
    });
    internal Task<bool> OpenNativePageAsync(string tabName, CancellationToken token = default) => OnOwner(() =>
    {
        if (_disposed || token.IsCancellationRequested) return false;
        Views.MainNavTab? tab = tabName switch
        {
            "apps" => Views.MainNavTab.Apps,
#if SONICROUTE_PHONE
            "devices" => Views.MainNavTab.Devices,
#endif
            "hotkeys" => Views.MainNavTab.Hotkeys,
            "theme" => Views.MainNavTab.Theme,
            "settings" => Views.MainNavTab.Settings,
            "automation" => Views.MainNavTab.Automation,
            "plugins" => Views.MainNavTab.Plugins,
            "experimental" when _config.ExperimentalUnlocked && _config.ExperimentalMode => Views.MainNavTab.Experimental,
            _ => null
        };
        if (tab == null) return false;
        panelView?.Hide();
        Views.TrayMenuController.Shared.CloseActive();
        var shell = EnsureMainShell();
        shell.NavigateTo(tab.Value);
        shell.ShowMain(0);
        return true;
    });
    internal void PluginNavigationChanged(bool layout = true)
    {
        if (_disposed || mainView == null) return;
        if (layout) mainView.CheckExtension();
        if (mainView.IsVisible && !mainView.IsMinimized) mainView.Invalidate();
    }
    internal void PluginViewsChanged()
    {
        if (_disposed) return;
        mainView?.CheckExtension();
        RefreshViewThemes(notify: false);
        LayeredWindow.InvalidatePluginWindows();
    }
}

// All mutations, including native resource disposal, are serialized on the host STA.
// The session reader only posts bounded messages. No plugin can synchronously call the renderer.
internal sealed partial class PluginUi(PluginSlot slot, PluginSession? session)
{
    private static volatile PluginUi[]? _clients;
    internal static bool Active => _clients != null;
    private readonly Dictionary<string, PluginView> _views = [];
    private readonly SemaphoreSlim _pending = new(16);
    private bool _registered;
    private volatile bool _failed;
    internal ApplicationHost Host => slot.Host.Shell!;
    internal PluginSlot Slot => slot;
    private long Order => slot.Order;
    internal string Title => slot.Manifest.Title;
    internal bool HasMultipleUntitledPages => _views.Values.Count(v => v.Slot == "main.sidebar" && v.Tree.PageTitle.Length == 0) > 1;
    internal string DirectoryPath => slot.DirectoryPath;
    internal bool Online => !_failed && (session == null ? slot.Declaration == this : session.Online && slot.Session == session);
    internal bool Has(string permission) => slot.Manifest.Permissions.Contains(permission);
    internal void Send(PluginFrame frame) { if (Online) session?.Send(frame); }
    internal static bool ValidNavigationTarget(string? target)
    {
        if (string.IsNullOrEmpty(target)) return false;
        if (target.StartsWith("host:", StringComparison.Ordinal))
            return target[5..] is "apps" or "hotkeys" or "theme" or "settings" or "automation" or "plugins" or "experimental"
#if SONICROUTE_PHONE
                or "devices"
#endif
                ;
        if (target.StartsWith("plugin:", StringComparison.Ordinal))
        {
            int slash = target.IndexOf('/', 7);
            return slash > 7 && PluginManifest.Identifier(target[7..slash]) && PluginManifest.Identifier(target[(slash + 1)..]);
        }
        return false;
    }

    internal void OpenPage(string id)
    {
        if (!Online || string.IsNullOrEmpty(id)) return;
        if (id.StartsWith("host:", StringComparison.Ordinal))
        {
            _ = Host.OpenNativePageAsync(id[5..]);
            return;
        }
        if (id.StartsWith("plugin:", StringComparison.Ordinal))
        {
            int slash = id.IndexOf('/', 7);
            if (slash > 7) _ = Host.OpenPluginPageAsync($"plugin:{id[7..slash]}/@page/{id[(slash + 1)..]}");
            return;
        }
        if (_views.TryGetValue(id, out var v) && v.Slot == "main.sidebar" && !v.Hidden)
            _ = Host.OpenPluginPageAsync(v.PageAddress);
    }

    internal async ValueTask ReceiveAsync(PluginFrame frame, CancellationToken token)
    {
        if (_failed) return;
        if (Host == null) throw new InvalidDataException();
        await _pending.WaitAsync(token).ConfigureAwait(false);
        if (!Host.TryPost(() =>
        {
            _pending.Release();
            if (!Online) return;
            try
            {
                Apply(frame);
            }
            catch (Exception ex)
            {
                slot.Log = ex.Message;
                Send(new("ui.error", Id: frame.Id, Text: "invalid_ui_request"));
            }
        })) throw new IOException();
    }

    internal void EnsureRegistered()
    {
        if (_registered) return;
        if (_clients == null) Host?.TrackPluginPreferences(true);
        _clients = (_clients ?? []).Append(this).OrderBy(c => c.Order).ToArray();
        _registered = true;
    }

    internal void Apply(PluginFrame f)
    {
        if (f.Type == "osd.show")
        {
            Send(PluginHost.Reply(f, slot.Host.Notify(slot, f.Text, Environment.TickCount64)));
            return;
        }
        EnsureRegistered();
        JsonElement data = f.Ui ?? default;
        string id = f.Id ?? "";
        switch (f.Type)
        {
            case "audio.tap":
                Tap(f);
                return;
            case "ui.confirm":
            case "ui.prompt":
            case "shell.open":
                Prompt(f);
                return;
            case "theme.override":
                PluginManifest.Check(Has("ui.visuals"));
                var tokens = PluginSkin.Parse(data);
                if (!tokens.ContainsKey("background") && _tokens != null && tokens.Count == _tokens.Count && tokens.All(p => _tokens.GetValueOrDefault(p.Key) == p.Value)) return;
                SetTokens(tokens);
                RebuildTheme();
                ThemeChanged("override", slot.Host.CurrentAccent, slot.Manifest.Id);
                Host?.PluginViewsChanged();
                return;
            case "events.subscribe":
                Subscribe(f, data);
                return;
            case "hotkeys.register":
                Register(id, data);
                return;
            case "ui.register_view":
            case "ui.set_view":
                string target = data.Str("slot");
                PluginManifest.Check(PluginManifest.Identifier(id) && PluginCapabilities.AllowsSlot(slot.Manifest, target) &&
                    (_views.ContainsKey(id) || _views.Count < PluginCapabilities.ViewLimit) &&
                    (PluginDeclaration.MultiViewSlot(target) || !_views.Values.Any(v => v.Id != id && v.Slot == target)));
                bool menuSlot = target is "tray.menu" or "canvas.context_menu" or "group.context_menu" or "device.context_menu" or "device.presets";
                var tree = new PluginUiTree(data, Has("audio.analysis"), Has("audio.capture"), allowMenuOnly: menuSlot);
                var next = new PluginView(this, id, target, tree);
                if (data.Get("menu") is { ValueKind: JsonValueKind.Array } menuSpec)
                {
                    PluginManifest.Check(menuSpec.GetArrayLength() <= 512);
                    next.MenuSpec = menuSpec;
                }
                if (data.Get("persist") is { ValueKind: JsonValueKind.Array } fields)
                {
                    next.Persist = fields.EnumerateArray().Select(p => p.GetString() ?? "").Distinct().ToArray();
                    PluginManifest.Check(next.Persist.All(PluginManifest.Identifier));
                    lock (slot.State)
                        if (slot.State.ViewState?.GetValueOrDefault(id) is { } saved)
                        {
                            try
                            {
                                tree.Patch(JsonSerializer.SerializeToElement(saved.Where(p => next.Persist.Contains(p.Key)).ToDictionary(),
                                    PluginJson.Default.DictionaryStringString));
                            }
                            catch (InvalidDataException) { slot.State.ViewState.Remove(id); }
                        }
                }
                next.Frames = session != null && data.Flag("frames");
                next.MinWidth = data.Num("minWidth", 24, 1, 4096);
                next.TrayShortcut = target == "main.sidebar" && Has("ui.modify_existing") && data.Flag("tray");
                if (data.Get("nav") is { ValueKind: not JsonValueKind.Undefined } nav)
                    next.PatchNavigation(nav, initial: true);
                if (_views.Remove(id, out var old)) old.Dispose();
                _views.Add(id, next);
                UpdateVisibilityFlags();
                _shared = null;
                Send(new("ui.suspend", Id: id));
                Host?.PluginViewsChanged();
                return;
        }
        PluginManifest.Check(_views.TryGetValue(id, out var view));
        switch (f.Type)
        {
            case "ui.remove_view":
                _views.Remove(id);
                _shared = null;
                view.Dispose();
                UpdateVisibilityFlags();
                Host?.PluginViewsChanged();
                return;
            case "ui.patch_state":
                var prior = view.Tree.Root;
                if (!view.Tree.Patch(data)) return;
                if (prior != view.Tree.Root) { view.ClearImages(); UpdateVisibilityFlags(); }
                slot.Persist(view);
                break;
            case "ui.scroll":
                var scroll = view.Tree.Root.Find(f.Node ?? "");
                PluginManifest.Check(scroll?.Type == "scroll");
                scroll.Scroll = data.Num("offset", 0, 0, 1e7f);
                break;
            case "ui.image_dirty":
                var image = view.Tree.Root.Find(f.Node ?? "") ?? view.Textures.GetValueOrDefault(f.Node ?? "");
                PluginManifest.Check(image?.Type == "image");
                image.Revision++;
                image.Image = null;
                if (image.Loading) view.ReleaseImage();
                image.Loading = false;
                break;
            case "ui.patch_nav":
                view.PatchNavigation(data);
                return;
            case "canvas.draw_list":
                if (!view.SetCommands(f.Node ?? "", data)) return;
                break;
            case "canvas.surface":
                PluginManifest.Check(Has("ui.visuals"));
                if (!view.UpdateSurface(f.Node ?? "", data)) return;
                break;
            default: throw new InvalidDataException();
        }
        view.Invalidate();
    }

    private static ILookup<string, PluginView>? _shared;
    internal static IEnumerable<PluginView> Shared(string name)
    {
        if (_clients == null) return [];
        _shared ??= _clients.SelectMany(c => c._views.Values).ToLookup(v => v.Slot);
        return _shared[name];
    }

    internal static PluginView? Find(string name)
    {
        if (_clients is { } clients)
            for (int i = clients.Length - 1; i >= 0; i--)
                if (clients[i].Online)
                    foreach (var view in clients[i]._views.Values)
                        if (view.Slot == name) return view;
        return null;
    }

    internal static IEnumerable<PluginView> Pages()
    {
        if (_clients != null)
            foreach (var ui in _clients)
                if (ui.Online)
                    foreach (var view in ui._views.Values)
                        if (view.Slot == "main.sidebar") yield return view;
    }

    // Order groups by their earliest page, preserving activation order on ties.
    internal static PluginView[] Sidebar() => Pages().Where(p => !p.Hidden).OrderBy(p => p.Order)
        .GroupBy(p => p.Group.Length == 0 ? p.NavigationId : "group/" + p.Group, StringComparer.Ordinal)
        .SelectMany(group => group).ToArray();

    internal void Disconnect() => Host?.PostContinuation(Detach);

    internal void FailRender(Exception error)
    {
        if (_failed) return;
        slot.Log = error.Message;
        Send(new("ui.error", Text: "render_failed"));
        _failed = true;
        Host?.PublishOsd(slot.Manifest.Title, L10n.T("Plugin.RenderFailedNotice"), success: false);
        // Remove input, theme and hotkeys after the active D2D frame unwinds.
        Disconnect();
    }

    internal void Detach()
    {
        if (!_registered) return;
        _registered = false;
        CloseActivePrompt();
        _actions?.Cancel();
        _actionQueue.Clear();
        _pendingChanges.Clear();
        _draining = false;
        _shared = null;
        _clients = _clients!.Where(c => c != this).ToArray();
        if (_clients.Length == 0)
        {
            _clients = null;
            Host?.TrackPluginPreferences(false);
        }
        foreach (var view in _views.Values) view.Dispose();
        _views.Clear();
        UpdateVisibilityFlags();
        foreach (var tap in _taps.Values) tap.Sink.Dispose();
        _taps.Clear();
        foreach (int key in _keys.Keys) Host?.PluginWindow.UnregisterHotkey(key);
        Host?.RefreshForegroundInterest();
        RebuildTheme();
        if (_tokens?.Count > 0) ThemeChanged("removed", slot.Host.CurrentAccent, slot.Manifest.Id);
        RefreshSessions();
        ResetExternalIfUnused();
        RefreshAnalysis();
        Host?.PluginViewsChanged();
    }

    internal static void Shutdown()
    {
        if (_clients is { } clients) foreach (var c in clients) c.Detach();
    }
}
