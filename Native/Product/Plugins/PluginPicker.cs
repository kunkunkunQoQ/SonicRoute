using System.Globalization;
using SonicRoute.Core.Models;
using SonicRoute.Native.Ui;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class AutomationPageView
{
    private readonly Dictionary<string, int> _parameterIndex = [];

    private void PluginPicker(D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiRect rect,
        bool trigger, string key, Action<string> select, AutoRuleStep? step = null)
    {
        var choices = new List<ComboChoice>();
        int split = key.Length > 7 ? key.IndexOf(':', 7) : -1;
        string address = split < 0 ? key : key[..split];
        string value = split < 0 ? "" : key[(split + 1)..];
        Dictionary<string, PluginNode> nodes = [];
        if (PluginHost.Current is { } host)
        {
            foreach (var (slot, node) in host.Nodes(trigger ? "automation_trigger" : "automation_action"))
            {
                string name = slot.Address(node);
                nodes[name] = node;
                string label = slot.Manifest.Title + " · " + node.Label;
                if (node.Parameter != null) label += " · " + node.Parameter.Label;
                choices.Add(new(name, label));
            }
            if (!trigger)
                foreach (var page in PluginUi.Sidebar())
                    choices.Add(new(page.PageAddress, L10n.T("Plugin.NavPages") + " · " + page.PageLabel));
        }
        if (nodes.TryGetValue(address, out var current) && current.Fields is { Length: > 0 } fields)
        {
            int index = Math.Clamp(_parameterIndex.GetValueOrDefault(id), 0, fields.Length - 1);
            var parameter = fields[index];
            var values = current.Parameters == null ? null : current.Arguments(value, step?.PluginParameters);
            if (values != null) value = values[parameter.Key];
            float width = parameter.Type == "bool" ? 46 : Math.Min(200, rect.Width * (values == null ? .4f : .3f));
            var box = new UiRect(rect.Right - width, rect.Y, width, rect.Height);
            rect = rect.Deflate(0, 0, width + 6, 0);
            if (values != null)
            {
                var fieldBox = rect with { X = rect.X + rect.Width * .55f, Width = rect.Width * .45f };
                rect = rect.Deflate(0, 0, fieldBox.Width + 6, 0);
                UiPrimitives.DrawComboBox(g, t, hit, id + ".field", fieldBox, parameter.Label, fontSize: 12);
                RegisterBtn(id + ".field", fieldBox, _editorViewport, hit, () =>
                    actions.ShowCombo(fieldBox, fields.Select(f => new ComboChoice(f.Key, f.Label + " · " + Display(f, values[f.Key]))).ToList(),
                        parameter.Key, c => { _parameterIndex[id] = Array.FindIndex(fields, f => f.Key == c.Key); actions.Invalidate(); }));
            }
            string tag = id + ".value." + parameter.Key;
            void Change(string next)
            {
                if (!parameter.Accepts(next)) actions.ShowNotice(L10n.T("Plugin.Invalid"));
                else if (values != null && step != null)
                {
                    values[parameter.Key] = next;
                    step.PluginParameters = values;
                    step.TargetDeviceId = values[fields[0].Key];
                }
                else select(PluginHost.Option(address, next));
                actions.Invalidate();
            }
            var candidates = PluginHost.Candidates(address, parameter.Key);
            Action click;
            if (parameter.Type == "bool")
            {
                UiPrimitives.DrawSwitch(g, t, hit, tag, box, value == "true", tooltip: parameter.Label);
                click = () => Change(value == "true" ? "false" : "true");
            }
            else if (parameter.Type == "string" && (parameter.Picker != null || candidates != null))
            {
                UiPrimitives.DrawComboBox(g, t, hit, tag, box, Display(parameter, value));
                click = () =>
                {
                    var host = actions.Host;
                    if (parameter.Picker is "file" or "folder")
                    {
                        var handle = actions.OwnerWindow.Handle;
                        var path = parameter.Picker == "file" ? NativeDialogs.Open(handle, "*.*|*.*", parameter.Label) :
                            NativeDialogs.BrowseFolder(handle, parameter.Label);
                        if (path != null) Change(path);
                        return;
                    }
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            IEnumerable<ComboChoice> items;
                            if (parameter.Picker is "device" or "capture")
                            {
                                var flow = parameter.Picker == "device" ? Flow.Render : Flow.Capture;
                                var devices = ProductAudio.Devices(flow);
                                PluginDisplay.RememberDevices(flow == Flow.Render ? devices : null, flow == Flow.Capture ? devices : null);
                                items = PluginDisplay.DeviceOptions(host.Config,
                                        flow == Flow.Render ? devices : [], flow == Flow.Capture ? devices : [],
                                        flow == Flow.Render ? "render" : "capture")
                                    .Select(o => new ComboChoice(o.Key, o.Label));
                            }
                            else
                            {
                                items = parameter.Picker switch
                                {
                                    "group" => host.Audio.Groups.All.Select(g => new ComboChoice(g.Id, g.Name)),
                                    "app" => host.Audio.Apps(true).Select(a => new ComboChoice(a.Identity, Core.AppDisplayName.Get(a, host.Config))),
                                    _ => (candidates ?? []).Select(v => new ComboChoice(v, v))
                                };
                            }
                            var list = items.ToList();
                            host.TryPost(() => { if (list.Count != 0) actions.ShowCombo(box, list, value, c => Change(c.Key)); });
                        }
                        catch (Exception e) { Core.ExceptionDiagnostics.Record("Plugins.Options", e); }
                    });
                };
            }
            else if (parameter.Type == "string")
            {
                UiPrimitives.DrawTextBox(g, t, hit, tag, box, value, parameter.Label, actions.ActiveInlineEditTag == tag);
                click = () => actions.StartInlineEdit(tag, box, value, null, (s, _) => Change(s), selectAll: true, maxLength: parameter.MaxLength ?? 128);
            }
            else
            {
                UiPrimitives.DrawComboBox(g, t, hit, tag, box, Display(parameter, value));
                click = () =>
                {
                    if (parameter.Type == "enum")
                        actions.ShowCombo(box, parameter.Choices.Select(s => new ComboChoice(s, s)).ToList(), value, c => Change(c.Key));
                    else
                        actions.ShowNumericCombo(box, parameter.Label, parameter.Range,
                            int.Parse(parameter.Accepts(value) ? value : parameter.Default, CultureInfo.InvariantCulture),
                            n => { Change(n.ToString(CultureInfo.InvariantCulture)); return n; });
                };
            }
            RegisterBtn(tag, box, _editorViewport, hit, click);
        }
        string caption = choices.FirstOrDefault(c => c.Key == address).Label ?? (key.Length == 0 ? L10n.T("Plugin.Pick") : key);
        UiPrimitives.DrawComboBox(g, t, hit, id, rect, caption, fontSize: 12f);
        RegisterBtn(id, rect, _editorViewport, hit, () =>
        {
            if (choices.Count == 0) actions.ShowNotice(L10n.T("History.Reason.plugin_unavailable"));
            else actions.ShowCombo(rect, choices, address, c =>
            {
                if (c.Key == address) return;
                _parameterIndex.Remove(id);
                var node = nodes.GetValueOrDefault(c.Key);
                if (step != null) step.PluginParameters = node?.Parameters == null ? null : node.Arguments(null, null);
                select(PluginHost.Option(c.Key, node?.Fields.FirstOrDefault()?.Default));
                actions.Invalidate();
            });
        });

        string Display(PluginField field, string text) => field.Type == "int" && field.Accepts(text)
            ? field.Range.Format(int.Parse(text, CultureInfo.InvariantCulture))
            : field.Picker != null
                ? PluginDisplay.ResolvePicker(field.Picker, text, actions.Config, actions.Host.Audio, actions.Host)
                : text;
    }
}
