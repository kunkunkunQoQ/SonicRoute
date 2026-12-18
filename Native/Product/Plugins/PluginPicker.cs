using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class AutomationPageView
{
    private void PluginPicker(D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiRect rect,
        bool trigger, string key, Action<string> select)
    {
        var choices = new List<ComboChoice>();
        int split = !trigger && key.Length > 7 ? key.IndexOf(':', 7) : -1;
        string address = split < 0 ? key : key[..split];
        string value = split < 0 ? "" : key[(split + 1)..];
        Dictionary<string, PluginField> fields = [];
        if (PluginHost.Current is { } host)
        {
            foreach (var (slot, node) in host.Nodes(trigger ? "automation_trigger" : "automation_action"))
            {
                string label = slot.Manifest.Title + " · " + node.Label;
                var name = slot.Address(node);
                if (node.Parameter is not { } field) choices.Add(new(name, label));
                else if (trigger)
                    foreach (string option in field.Choices)
                        choices.Add(new(PluginHost.Option(name, option), label + " · " + field.Label + " " + option));
                else
                {
                    fields[name] = field;
                    choices.Add(new(name, label + " · " + field.Label));
                }
            }
            if (!trigger)
                foreach (var page in PluginUi.Sidebar())
                    choices.Add(new(page.PageAddress, L10n.T("Plugin.NavPages") + " · " + page.PageLabel));
        }
        if (fields.TryGetValue(address, out var parameter))
        {
            float width = parameter.Type == "bool" ? 46 : Math.Min(200, rect.Width * .4f);
            var box = new UiRect(rect.Right - width, rect.Y, width, rect.Height);
            rect = rect.Deflate(0, 0, width + 6, 0);
            string tag = id + ".value";
            void Change(string next)
            {
                if (parameter.Accepts(next)) select(PluginHost.Option(address, next));
                else actions.ShowNotice(L10n.T("Plugin.Invalid"));
                actions.Invalidate();
            }
            Action click;
            if (parameter.Type == "bool")
            {
                UiPrimitives.DrawSwitch(g, t, hit, tag, box, value == "true", tooltip: parameter.Label);
                click = () => Change(value == "true" ? "false" : "true");
            }
            else if (parameter.Type == "string")
            {
                UiPrimitives.DrawTextBox(g, t, hit, tag, box, value, parameter.Label, actions.ActiveInlineEditTag == tag);
                click = () => actions.StartInlineEdit(tag, box, value, null, (s, _) => Change(s), selectAll: true, maxLength: parameter.MaxLength ?? 128);
            }
            else
            {
                UiPrimitives.DrawComboBox(g, t, hit, tag, box, value);
                click = () =>
                {
                    if (parameter.Type == "enum")
                        actions.ShowCombo(box, parameter.Choices.Select(s => new ComboChoice(s, s)).ToList(), value, c => Change(c.Key));
                    else
                    {
                        int min = parameter.Min ?? 0, max = parameter.Max ?? 100;
                        actions.ShowNumericCombo(box, parameter.Label, new(min, max, 1, 1, "", [min, max]),
                            int.Parse(parameter.Accepts(value) ? value : parameter.Default, System.Globalization.CultureInfo.InvariantCulture),
                            n => { Change(n.ToString(System.Globalization.CultureInfo.InvariantCulture)); return n; });
                    }
                };
            }
            RegisterBtn(tag, box, _editorViewport, hit, click);
        }
        string caption = choices.FirstOrDefault(c => c.Key == address).Label ?? (key.Length == 0 ? L10n.T("Plugin.Pick") : key);
        UiPrimitives.DrawComboBox(g, t, hit, id, rect, caption, fontSize: 12f);
        RegisterBtn(id, rect, _editorViewport, hit, () =>
        {
            if (choices.Count == 0) actions.ShowNotice(L10n.T("History.Reason.plugin_unavailable"));
            else actions.ShowCombo(rect, choices, address, c => { if (c.Key != address) select(PluginHost.Option(c.Key, fields.GetValueOrDefault(c.Key)?.Default)); actions.Invalidate(); });
        });
    }
}
