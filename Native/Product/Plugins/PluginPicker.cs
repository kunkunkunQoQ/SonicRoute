using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class AutomationPageView
{
    private void PluginPicker(D2dTarget g, UiThemePalette t, UiHitMap hit, string id, UiRect rect,
        bool trigger, string key, Action<string> select)
    {
        var choices = new List<ComboChoice>();
        if (PluginHost.Current is { } host)
        {
            foreach (var (slot, node) in host.Nodes(trigger ? "automation_trigger" : "automation_action"))
            {
                string label = slot.Manifest.Title + " · " + node.Label;
                if (node.Parameter is not { } field) choices.Add(new(slot.Address(node), label));
                else foreach (string value in field.Choices)
                    choices.Add(new(PluginHost.Option(slot.Address(node), value), label + " · " + field.Name + " " + value));
            }
        }
        string caption = choices.FirstOrDefault(c => c.Key == key).Label ?? (key.Length == 0 ? L10n.T("Plugin.Pick") : key);
        UiPrimitives.DrawComboBox(g, t, hit, id, rect, caption, fontSize: 12f);
        RegisterBtn(id, rect, _editorViewport, hit, () =>
        {
            if (choices.Count == 0) actions.ShowNotice(L10n.T("History.Reason.plugin_unavailable"));
            else actions.ShowCombo(rect, choices, key, c => { select(c.Key); actions.Invalidate(); });
        });
    }
}
