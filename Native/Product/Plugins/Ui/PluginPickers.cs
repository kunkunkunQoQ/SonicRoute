using System.Text.Json;
using SonicRoute.Native.Ui;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Product.Views;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginInput
{
    private void Activate(PluginHit h, float x, float y)
    {
        var n = h.Element;
        if (n.Data.Str("openPage") is { Length: > 0 } page) h.View.Client.OpenPage(page);
        var value = n.Value(h.View.Tree, h.Context);
        switch (n.Type)
        {
            case "dock_rail":
                if (n.Segments?.FirstOrDefault(s => s.Id == h.Region).Label is { } choice) h.Change(choice);
                break;
            case "settings_switch":
            case "checkbox":
            case "toggle": h.Change(value is "true" or "True" or "1" ? "false" : "true"); break;
            case "radio": h.Change(n.Data.Str("option", "true")); break;
            case "tabs":
            case "segmented":
                if (n.Data.Get("options") is { ValueKind: JsonValueKind.Array } items && items.GetArrayLength() is > 0 and <= 512)
                {
                    int i = Math.Clamp((int)(h.Local(x, y).X / h.Bounds.Width * items.GetArrayLength()), 0, items.GetArrayLength() - 1);
                    h.Change(items[i].ToString());
                }
                break;
            case "menu_button":
            case "select": Menu(h, n.Data.Get("options"), false); break;
            case "numeric":
                int min = (int)n.Data.Num("min", 0, -1000000, 1000000), max = (int)n.Data.Num("max", 100, -1000000, 1000000);
                if (max <= min) break;
                NumericSliderPopupWindow.ShowFor(h.Theme, window, h.Clip, n.Text, new(min, max, 1, 1, "", [min, max]),
                    (int)Math.Clamp(UiData.Number(value), min, max), v => { h.Change(UiData.F(v)); return v; }, false);
                break;
            case "search":
            case "text_input":
                bool multi = n.Data.Flag("multiline");
                int limit = Math.Clamp(n.Data.Int("maxLength", 4096), 1, 32768);
                if (!multi && window is IViewHostActions actions)
                    actions.StartInlineEdit("plugin." + h.ControlId, h.Clip, value, null, (s, _) => h.Change(s), selectAll: true, maxLength: limit);
                else
                {
                    _edit = new InlineEditHost();
                    _edit.Committed += (_, s, _) => h.Change(s);
                    _edit.Open(window, "plugin." + h.ControlId, value, h.Clip, 13, h.Theme.SurfaceBg, h.Theme.TextPrimary, selectAll: true, maxLength: limit, multiline: multi);
                }
                break;
            case "color_picker":
                ColorPickerWindow.Open(window, h.Theme, PluginSkin.Resolve(h.Theme, value, h.Theme.Accent), c => h.Change(c.ToHexRgb()));
                break;
            case "hotkey_recorder": h.View.Client.Host.HoldHotkeys(true); break;
            case "group_picker":
                var groups = h.View.Client.Host.Audio.Groups.All.Select(group => new UiMenuItem
                    { Text = group.Name, Click = () => h.Change(group.Id) }).ToList();
                if (groups.Count > 0) PopupMenuWindow.ShowAtRect(h.Theme, groups, window, h.Clip);
                break;
            case "folder_picker":
                if (NativeDialogs.BrowseFolder(window.Handle, h.View.Client.Title) is { } folder) h.Change(folder);
                break;
            case "file_picker":
                if (NativeDialogs.Open(window.Handle, "*.*|*.*", h.View.Client.Title) is { } path) h.Change(path);
                break;
            case "device_picker":
            case "app_picker":
                var host = h.View.Client.Host;
                _ = Task.Run(() =>
                {
                    try
                    {
                        IEnumerable<(string Label, string Key)> options = n.Type == "device_picker"
                            ? ProductAudio.Devices(Flow.Render).Concat(ProductAudio.Devices(Flow.Capture)).Select(d => (d.Name, d.Id))
                            : host.Audio.Apps(true).Select(a => (a.Label, n.Data.Flag("analysisTarget") ? PluginCapture.Target(a) ?? a.Identity : a.Identity));
                        var menu = options.Take(1024).Select(o => new UiMenuItem { Text = o.Label, Click = () => h.Change(o.Key) }).ToList();
                        host.TryPost(() => { if (menu.Count != 0 && h.Same(Focus) && window.IsVisible) PopupMenuWindow.ShowAtRect(h.Theme, menu, window, h.Clip); });
                    }
                    catch (Exception error) { Core.ExceptionDiagnostics.Record("Plugins.Picker", error); }
                });
                break;
        }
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
        if (menu.Count > 0) PopupMenuWindow.ShowAtRect(h.Theme, menu, window, h.Clip);
    }
}
