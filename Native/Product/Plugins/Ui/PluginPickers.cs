using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Ui;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Product.Views;

namespace SonicRoute.Native.Product;

internal static class PluginDisplay
{
    internal readonly record struct Devices(Dictionary<string, string> Names, List<string> Outputs, List<string> Inputs)
    {
        internal Devices(AppConfig config) : this(config.DeviceNames, config.HiddenOutputDevices, config.HiddenInputDevices) { }

        internal Devices Snapshot() => new(new(Names, Names.Comparer), new(Outputs), new(Inputs));

        internal bool IsDeviceShown(EDataFlow flow, string id) =>
            AppConfig.IsDeviceShown(flow, id, flow == EDataFlow.eCapture ? Inputs : Outputs);
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, string> _deviceNames = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<int, (string? IconKey, string? ProcessName)> _pidMeta = [];
    private static readonly HashSet<int> _pidLoading = [];
    private static int _deviceGeneration, _deviceSyncedGeneration = -1, _deviceLoading;
    private static int _appGeneration, _appSyncedGeneration = -1, _appLoading;

    internal static int DeviceGeneration => Volatile.Read(ref _deviceGeneration);

    internal static void DevicesChanged() => Interlocked.Increment(ref _deviceGeneration);

    internal static void AppsChanged()
    {
        Interlocked.Increment(ref _appGeneration);
        lock (Gate) _pidMeta.Clear();
    }

    internal static void RememberDevices(IEnumerable<Endpoint>? render, IEnumerable<Endpoint>? capture = null, int? generation = null)
    {
        int gen = generation ?? Volatile.Read(ref _deviceGeneration);
        lock (Gate)
        {
            if (render != null)
                foreach (var d in render) _deviceNames[d.Id] = d.Name;
            if (capture != null)
                foreach (var d in capture) _deviceNames[d.Id] = d.Name;
            if (render != null && capture != null && gen > _deviceSyncedGeneration)
                Volatile.Write(ref _deviceSyncedGeneration, gen);
        }
    }

    internal static List<(string Label, string Key)> DeviceOptions(
        AppConfig config, Endpoint[] render, Endpoint[] capture,
        string flow = "", bool includeHidden = false, bool includeDefault = false) =>
        DeviceOptions(new Devices(config), render, capture, flow, includeHidden, includeDefault);

    internal static List<(string Label, string Key)> DeviceOptions(
        Devices config, Endpoint[] render, Endpoint[] capture,
        string flow, bool includeHidden, bool includeDefault)
    {
        var list = new List<(string Label, string Key)>();
        bool wantRender = flow is "" or "all" or "render";
        bool wantCapture = flow is "" or "all" or "capture";
        void AddFlow(Flow kind, Endpoint[] devices)
        {
            var dataFlow = (EDataFlow)kind;
            if (includeDefault)
            {
                string defaultId = kind == Flow.Capture ? AudioService.SystemDefaultInputDeviceId : AudioService.SystemDefaultDeviceId;
                if (includeHidden || config.IsDeviceShown(dataFlow, defaultId))
                    list.Add((ProductAudio.SystemDefaultName(config.Names, kind), defaultId));
            }
            foreach (var d in devices)
                if (includeHidden || config.IsDeviceShown(dataFlow, d.PreferenceId))
                    list.Add((ProductAudio.DeviceName(config.Names, d.Id, d.Name), d.Id));
        }
        if (wantRender) AddFlow(Flow.Render, render);
        if (wantCapture) AddFlow(Flow.Capture, capture);
        return list;
    }

    internal static string ResolvePicker(string type, string value, AppConfig config, ProductAudio? audio, ApplicationHost? host = null, bool refresh = true) =>
        type switch
        {
            "device_picker" or "device" or "capture" => ResolveDevice(value, config, host, refresh),
            "app_picker" or "app" => ResolveApp(value, config, audio, host, refresh),
            "group_picker" or "group" => ResolveGroup(value, audio?.Groups),
            _ => value
        };

    internal static string ResolveDevice(string value, AppConfig config, ApplicationHost? host = null, bool refresh = true)
    {
        if (string.IsNullOrEmpty(value)) return value;
        if (string.Equals(value, AudioService.SystemDefaultDeviceId, StringComparison.OrdinalIgnoreCase))
            return ProductAudio.SystemDefaultName(config, Flow.Render);
        if (string.Equals(value, AudioService.SystemDefaultInputDeviceId, StringComparison.OrdinalIgnoreCase))
            return ProductAudio.SystemDefaultName(config, Flow.Capture);
        if (config.DeviceNames.TryGetValue(value, out var custom) && !string.IsNullOrWhiteSpace(custom))
            return custom;
        string unpacked = AudioPolicyConfig.UnpackDeviceId(value);
        if (!string.Equals(unpacked, value, StringComparison.OrdinalIgnoreCase) &&
            config.DeviceNames.TryGetValue(unpacked, out var unpackedAlias) && !string.IsNullOrWhiteSpace(unpackedAlias))
            return unpackedAlias;
        if (PluginHost.IsSink(value) && PluginHost.Current is { } plugins &&
            plugins.Nodes("audio_sink").FirstOrDefault(n => n.Slot.Address(n.Node) == value) is { Node: not null } sink)
            return sink.Node.Label;
        lock (Gate)
            if (_deviceNames.TryGetValue(unpacked, out var cached) && !string.IsNullOrWhiteSpace(cached))
                return cached;
        if (refresh && host != null && (unpacked.StartsWith('{') || unpacked.StartsWith(@"\\?\", StringComparison.Ordinal)) &&
            Volatile.Read(ref _deviceSyncedGeneration) != Volatile.Read(ref _deviceGeneration) &&
            Interlocked.CompareExchange(ref _deviceLoading, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    int generation = DeviceGeneration;
                    var render = ProductAudio.Devices(Flow.Render);
                    var capture = ProductAudio.Devices(Flow.Capture);
                    RememberDevices(render, capture, generation);
                    if (render.Length > 0 || capture.Length > 0)
                        host.TryPost(LayeredWindow.InvalidatePluginWindows);
                }
                catch (Exception e) { ExceptionDiagnostics.RecordRateLimited("Plugins.DeviceNames", e); }
                finally { Volatile.Write(ref _deviceLoading, 0); }
            });
        }
        return value;
    }

    internal static string ResolveApp(string value, AppConfig config, ProductAudio? audio, ApplicationHost? host = null, bool refresh = true)
    {
        if (string.IsNullOrEmpty(value)) return value;
        if (TryResolveApp(value, config, audio?.CachedApps() ?? [], audio?.Groups, out var resolved))
            return resolved;
        if (refresh && audio != null && host != null &&
            (value.StartsWith("windows:", StringComparison.Ordinal) || value.StartsWith("app:", StringComparison.Ordinal) ||
             value.StartsWith("ext:", StringComparison.Ordinal) || value.StartsWith("exe:", StringComparison.OrdinalIgnoreCase)) &&
            Volatile.Read(ref _appSyncedGeneration) != Volatile.Read(ref _appGeneration) &&
            Interlocked.CompareExchange(ref _appLoading, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                int generation = Volatile.Read(ref _appGeneration);
                try
                {
                    var apps = audio.Apps(false);
                    Volatile.Write(ref _appSyncedGeneration, generation);
                    if (apps.Count > 0) host.TryPost(LayeredWindow.InvalidatePluginWindows);
                }
                catch (Exception e) { ExceptionDiagnostics.RecordRateLimited("Plugins.AppNames", e); }
                finally { Volatile.Write(ref _appLoading, 0); }
            });
        }
        return value;
    }

    internal static bool TryResolveApp(string value, AppConfig config, IReadOnlyList<AudioAppInfo> apps, AudioGroups? groups, out string label)
    {
        if (config.AppNames.TryGetValue(value, out var alias) && !string.IsNullOrWhiteSpace(alias))
        {
            label = alias;
            return true;
        }
        if (AudioGroup.IsTarget(value) && groups?.Target(value) is { } group)
        {
            label = group.Name;
            return true;
        }
        uint pid = value.StartsWith("windows:", StringComparison.Ordinal) && uint.TryParse(value.AsSpan(8), out uint w) ? w
            : value.StartsWith("app:", StringComparison.Ordinal) && uint.TryParse(value.AsSpan(4), out uint a) ? a : 0;
        for (int i = 0; i < apps.Count; i++)
        {
            var app = apps[i];
            if (string.Equals(app.Identity, value, StringComparison.Ordinal) ||
                string.Equals(PluginCapture.Target(app), value, StringComparison.Ordinal) ||
                string.Equals(app.AppIdentityKey, value, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(app.ExternalPreferenceKey, value, StringComparison.Ordinal) ||
                string.Equals(app.ExternalSourceId, value, StringComparison.Ordinal) ||
                pid > 0 && !app.IsExternal && app.ProcessId == pid)
            {
                label = AppDisplayName.Get(app, config);
                return true;
            }
        }
        if (value.StartsWith("plugin:", StringComparison.Ordinal) && PluginHost.Current is { } plugins &&
            plugins.Sources.FirstOrDefault(s => s.Id == value) is { } source)
        {
            label = AppDisplayName.Get(source.App(), config);
            return true;
        }
        if (value.StartsWith("ext:", StringComparison.Ordinal))
        {
            string raw = value[4..].Replace("%0A", "\n", StringComparison.OrdinalIgnoreCase)
                .Replace("%25", "%", StringComparison.OrdinalIgnoreCase);
            if (raw.StartsWith("plugin:", StringComparison.Ordinal) && PluginHost.Current is { } p &&
                p.Sources.FirstOrDefault(s => s.Id == raw) is { } extSource)
            {
                label = AppDisplayName.Get(extSource.App(), config);
                return true;
            }
            string extName = AppDisplayName.Get(raw, "", config);
            if (extName.Length > 0)
            {
                label = extName;
                return true;
            }
        }
        string direct = AppDisplayName.Get(value, "", config);
        if (direct.Length > 0)
        {
            label = direct;
            return true;
        }
        label = value;
        return false;
    }

    internal static string ResolveGroup(string value, AudioGroups? groups)
    {
        if (string.IsNullOrEmpty(value) || groups == null) return value;
        return (AudioGroup.IsTarget(value) ? groups.Target(value) : groups.Find(value))?.Name ?? value;
    }

    internal static NativeAppIconService.IconBitmap? GetAppIcon(int pid, AppConfig config, ProductAudio? audio, Action onReady)
    {
        if (pid <= 0) return null;
        string? iconPath = null, processName = null, iconKey = null;
        if (audio?.CachedApps().FirstOrDefault(a => !a.IsExternal && a.ProcessId == (uint)pid) is { } app)
        {
            iconPath = app.IconPath;
            processName = app.ProcessName;
            iconKey = app.IconKey ?? app.PersistenceKey;
        }
        else if (config.AppIcons.Count > 0)
        {
            bool resolve = false;
            lock (Gate)
            {
                if (_pidMeta.TryGetValue(pid, out var meta)) (iconKey, processName) = meta;
                else if (_pidLoading.Add(pid)) resolve = true;
            }
            if (resolve)
            {
                var icons = new Dictionary<string, string>(config.AppIcons, config.AppIcons.Comparer);
                _ = Task.Run(() =>
                {
                    string? key = null, proc = null;
                    try
                    {
                        key = PlaybackAppIdentity.Read(pid)?.Key;
                        if (NativeAppIconService.TryResolveProcessPath(pid) is { Length: > 0 } exe)
                            proc = Path.GetFileNameWithoutExtension(exe);
                    }
                    catch { }
                    lock (Gate)
                    {
                        _pidLoading.Remove(pid);
                        if (_pidMeta.Count >= 64) _pidMeta.Clear();
                        _pidMeta[pid] = (key, proc);
                    }
                    if (AppIconFiles.GetFileNameFromIcons(icons, key, proc) != null) onReady();
                });
            }
        }
        return NativeAppIconService.GetAppIcon(config, pid, iconPath, processName, onReady, iconKey);
    }
}

internal sealed partial class PluginInput
{
    private void Activate(PluginHit h, float x, float y)
    {
        var n = h.Element;
        if (n.Data.Str("openPage") is { Length: > 0 } page) h.View.Client.OpenPage(page);
        var value = n.Value(h.View.Tree, h.Context);
        switch (n.Type)
        {
            case "collapsible" when h.Region == "@collapse":
                if (n.Bind != "") h.Change(n.IsExpanded(h.View.Tree, h.Context) ? "false" : "true");
                else { n.Expanded = !n.Expanded; h.Event("change", n.Expanded ? "true" : "false"); window.Invalidate(); }
                break;
            case "dock_rail":
                if (n.ResolveSegments(h.View.Tree)?.FirstOrDefault(s => s.Id == h.Region).Label is { } choice) h.Change(choice);
                break;
            case "settings_switch":
            case "checkbox":
            case "toggle": h.Change(value is "true" or "True" or "1" ? "false" : "true"); break;
            case "radio": h.Change(n.Data.Str("option", "true")); break;
            case "tabs":
            case "segmented":
                if (n.ResolveSegments(h.View.Tree) is { Length: > 0 and <= 512 } segItems)
                {
                    int i = Math.Clamp((int)(h.Local(x, y).X / h.Bounds.Width * segItems.Length), 0, segItems.Length - 1);
                    h.Change(segItems[i].Label);
                }
                break;
            case "menu_button":
            case "select":
                if (n.ResolveDynamicOptions(h.View.Tree) is { } dynOptions)
                    DynamicMenu(h, dynOptions);
                else
                    Menu(h, n.Data.Get("options"), false);
                break;
            case "numeric":
                int min = (int)n.Data.Num("min", 0, -1000000, 1000000), max = (int)n.Data.Num("max", 100, -1000000, 1000000);
                if (max <= min) break;
                ShowPopup(() => NumericSliderPopupWindow.ShowFor(h.Theme, window, h.Clip, n.Text, new(min, max, 1, 1, "", [min, max]),
                    (int)Math.Clamp(UiData.Number(value), min, max), v => { h.Change(UiData.F(v)); return v; }, false));
                break;
            case "search":
            case "text_input":
                bool multi = n.Data.Flag("multiline");
                int limit = Math.Clamp(n.Data.Int("maxLength", 4096), 1, 32768);
                if (!multi && window is IViewHostActions actions)
                    actions.StartInlineEdit("plugin." + h.ControlId, h.Clip, value, null, (s, _) => h.Change(s), selectAll: true, maxLength: limit);
                else
                {
                    _edit?.Dispose();
                    _edit = new InlineEditHost();
                    _edit.Committed += (_, s, _) => h.Change(s);
                    _edit.Open(window, "plugin." + h.ControlId, value, h.Clip, 13, h.Theme.SurfaceBg, h.Theme.TextPrimary, selectAll: true, maxLength: limit, multiline: multi);
                }
                break;
            case "color_picker":
                ShowPopup(() => ColorPickerWindow.Open(window, h.Theme, PluginSkin.Resolve(h.Theme, value, h.Theme.Accent), c => h.Change(c.ToHexRgb())));
                break;
            case "hotkey_recorder": h.View.Client.Host.HoldHotkeys(true); break;
            case "group_picker":
                var groups = h.View.Client.Host.Audio.Groups.All.Select(group => new UiMenuItem
                    { Text = group.Name, Checked = group.Id == value, Click = () => h.Change(group.Id) }).ToList();
                if (groups.Count > 0) ShowPopup(() => PopupMenuWindow.ShowAtRect(h.Theme, groups, window, h.Clip));
                break;
            case "folder_picker":
                if (RunModal(() => NativeDialogs.BrowseFolder(window.Handle, h.View.Client.Title)) is { } folder) h.Change(folder);
                break;
            case "file_picker":
            {
                string filter = SanitizeFileFilter(n.Data.Str("filter"));
                string ext = SanitizeDefaultExt(n.Data.Str("defaultExt"));
                string? path = RunModal(() => n.Data.Flag("save")
                    ? NativeDialogs.Save(window.Handle, filter, ext, h.View.Client.Title)
                    : NativeDialogs.Open(window.Handle, filter, h.View.Client.Title));
                if (path != null) h.Change(path);
                break;
            }
            case "device_picker":
            case "app_picker":
                var host = h.View.Client.Host;
                bool devicePicker = n.Type == "device_picker";
                var devices = devicePicker ? new PluginDisplay.Devices(host.Config).Snapshot() : default;
                var names = devicePicker ? null : new Dictionary<string, string>(host.Config.AppNames, host.Config.AppNames.Comparer);
                string flow = n.Data.Str("flow");
                bool includeHidden = n.Data.Flag("includeHidden");
                bool includeDefault = n.Data.Flag("includeDefault");
                bool analysisTarget = n.Data.Flag("analysisTarget");
                _ = Task.Run(() =>
                {
                    try
                    {
                        List<UiMenuItem> menu;
                        if (devicePicker)
                        {
                            bool wantRender = flow is "" or "all" or "render";
                            bool wantCapture = flow is "" or "all" or "capture";
                            int devGen = PluginDisplay.DeviceGeneration;
                            var render = wantRender ? ProductAudio.Devices(Flow.Render) : [];
                            var capture = wantCapture ? ProductAudio.Devices(Flow.Capture) : [];
                            PluginDisplay.RememberDevices(wantRender ? render : null, wantCapture ? capture : null, devGen);
                            var renderItems = wantRender ? PluginDisplay.DeviceOptions(devices, render, [], "render", includeHidden, includeDefault) : [];
                            var captureItems = wantCapture ? PluginDisplay.DeviceOptions(devices, [], capture, "capture", includeHidden, includeDefault) : [];
                            menu = new(renderItems.Count + captureItems.Count + 1);
                            foreach (var o in renderItems.Take(1024))
                                menu.Add(new() { Text = o.Label, Checked = string.Equals(o.Key, value, StringComparison.OrdinalIgnoreCase), Click = () => h.Change(o.Key) });
                            if (renderItems.Count > 0 && captureItems.Count > 0 && menu.Count < 1024)
                                menu.Add(UiMenuItem.Separator());
                            foreach (var o in captureItems.Take(Math.Max(0, 1024 - menu.Count)))
                                menu.Add(new() { Text = o.Label, Checked = string.Equals(o.Key, value, StringComparison.OrdinalIgnoreCase), Click = () => h.Change(o.Key) });
                        }
                        else
                        {
                            menu = host.Audio.Apps(true).Take(1024).Select(a =>
                            {
                                string key = analysisTarget ? PluginCapture.Target(a) ?? a.Identity : a.Identity;
                                return new UiMenuItem
                                {
                                    Text = AppDisplayName.GetFromNames(a, names!),
                                    Checked = string.Equals(key, value, StringComparison.OrdinalIgnoreCase),
                                    Click = () => h.Change(key)
                                };
                            }).ToList();
                        }
                        host.TryPost(() => { if (menu.Count != 0 && h.Same(Focus) && window.IsVisible) ShowPopup(() => PopupMenuWindow.ShowAtRect(h.Theme, menu, window, h.Clip)); });
                    }
                    catch (Exception error) { ExceptionDiagnostics.Record("Plugins.Picker", error); }
                });
                break;
        }
    }
    internal static string SanitizeFileFilter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 256 || raw.Any(char.IsControl)) return "*.*|*.*";
        string[] parts = raw.Split('|');
        if (parts.Length < 2 || parts.Length % 2 != 0 || parts.Any(string.IsNullOrWhiteSpace)) return "*.*|*.*";
        return raw;
    }

    internal static string SanitizeDefaultExt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string trimmed = raw.Trim().TrimStart('.');
        return trimmed.Length is > 0 and <= 16 && trimmed.All(char.IsAsciiLetterOrDigit) ? trimmed : "";
    }

    private void DynamicMenu(PluginHit h, string[] options)
    {
        if (options.Length == 0) return;
        string current = h.Element.Value(h.View.Tree, h.Context);
        var menu = new List<UiMenuItem>(options.Length);
        foreach (string item in options)
        {
            if (!PluginManifest.Label(item)) continue;
            string captured = item;
            menu.Add(new()
            {
                Text = captured,
                Checked = string.Equals(captured, current, StringComparison.Ordinal),
                Click = () => h.Change(captured)
            });
        }
        if (menu.Count > 0) ShowPopup(() => PopupMenuWindow.ShowAtRect(h.Theme, menu, window, h.Clip));
    }

    private void Menu(PluginHit h, JsonElement options, bool context)
    {
        if (options.ValueKind != JsonValueKind.Array || options.GetArrayLength() is 0 or > 512) return;
        int budget = 1024;
        List<UiMenuItem> Build(JsonElement items, int depth)
        {
            var list = new List<UiMenuItem>();
            foreach (var item in items.EnumerateArray())
            {
                if (--budget < 0) break;
                if (item.Flag("separator")) { list.Add(UiMenuItem.Separator()); continue; }
                string label = item.ValueKind == JsonValueKind.String ? item.ToString() : item.Str("label");
                if (!PluginManifest.Label(label)) continue;
                var children = item.Get("items");
                var value = item.Str("value", label);
                list.Add(new()
                {
                    Text = label, Enabled = !item.Flag("disabled"), Checked = item.Flag("checked"),
                    Icon = Enum.TryParse<UiIcon>(item.Str("icon"), true, out var icon) && Enum.IsDefined(icon) ? icon : null,
                    SubItems = depth < 6 && children.ValueKind == JsonValueKind.Array ? Build(children, depth + 1) : null,
                    Click = () => { if (context) h.Event("menu", value); else h.Change(value); }
                });
            }
            return list;
        }
        var menu = Build(options, 0);
        if (menu.Count > 0) ShowPopup(() => PopupMenuWindow.ShowAtRect(h.Theme, menu, window, h.Clip));
    }
}
