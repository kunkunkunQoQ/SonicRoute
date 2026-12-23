using System.Globalization;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PluginsPageView
{
    private UiRect NavigationSettings(D2dTarget g, UiThemePalette t, UiHitMap hit, PluginView[] pages, UiRect row)
    {
        float groupWidth = Math.Min(180, row.Width * .28f);
        var order = new UiRect(row.Right - 170, row.Y, 78, 30);
        var group = new UiRect(order.X - groupWidth - 8, row.Y, groupWidth, 30);
        var title = row with { Width = group.X - row.X - 8 };
        string groupLabel = L10n.T("Group.Title"), orderLabel = L10n.T("Plugin.NavOrder");
        g.DrawText(L10n.T("Plugin.NavPages"), title, t.TextPrimary, 12, 600);
        g.DrawText(groupLabel, group, t.TextSecondary, 12);
        g.DrawText(orderLabel, order, t.TextSecondary, 12);
        row = row.Offset(0, 28);
        foreach (var page in pages)
        {
            string key = "plugins/" + page.NavigationId + "/";
            var slot = page.Client.Slot;
            string name = page.Tree.PageTitle is { Length: > 0 } label ? label : page.PageLabel;
            void Save(PluginNavPreference? next)
            {
                if (_busy || page.Disposed || !page.Client.Online) return;
                Work(() => slot.Host.ManageAsync(() =>
                {
                    slot.SetNavigation(page.Id, next);
                    actions.Host.TryPost(() => actions.Host.PluginNavigationChanged());
                    return Task.CompletedTask;
                }), slot);
            }

            var caption = title with { Y = row.Y };
            var groupBox = group with { Y = row.Y };
            var orderBox = order with { Y = row.Y };
            g.DrawText(name, caption, t.TextPrimary, 12.5f);
            if (page.Hidden) hit.DescribeText(key + "name", caption, name);
            else
            {
                hit.Add(key + "name", caption, UiCursorKind.Hand, page.PageLabel);
                hit.Describe(key + "name", page.PageLabel, UiAccessibleRole.Button);
                _clicks[key + "name"] = () => page.Client.OpenPage(page.Id);
            }
            string groupId = key + "group";
            UiPrimitives.DrawTextBox(g, t, hit, groupId, groupBox, page.Group, groupLabel,
                focused: actions.ActiveInlineEditTag == groupId, fontSize: 12, enabled: !_busy);
            _clicks[groupId] = () => actions.StartInlineEdit(groupId, groupBox, page.Group, null, (text, _) =>
            {
                if (text.Trim() != page.Group) Save((page.Preference ?? new()) with { Group = text.Trim() });
            }, selectAll: true, maxLength: 32);

            string orderId = key + "order";
            string number = page.Order.ToString(CultureInfo.InvariantCulture);
            UiPrimitives.DrawComboBox(g, t, hit, orderId, orderBox, number, enabled: !_busy);
            hit.DescribeControl(orderId, orderBox, $"{orderLabel} · {name} · {number}", UiAccessibleRole.ComboBox, null, !_busy);
            _clicks[orderId] = () => actions.ShowNumericCombo(orderBox, orderLabel, new(-999, 999, 1, 1, "", [-999, 0, 999]),
                page.Order, n =>
                {
                    if (_busy) return page.Order;
                    if (n != page.Order) Save((page.Preference ?? new()) with { Order = n });
                    return n;
                });
            Switch(g, t, hit, key + "show", new(row.Right - 82, row.Y, 42, 30), !page.Hidden,
                L10n.T("Plugin.NavShow") + " · " + name, () => Save((page.Preference ?? new()) with { Hidden = !page.Hidden }));
            UiPrimitives.DrawGhostIconButton(g, t, hit, key + "reset", new(row.Right - 30, row.Y, 30, 30),
                UiIcon.Reset, enabled: !_busy && page.Preference != null, tooltip: L10n.T("Th.ResetShort") + " · " + name);
            _clicks[key + "reset"] = () => Save(null);
            row = row.Offset(0, 38);
        }
        return row;
    }
}
