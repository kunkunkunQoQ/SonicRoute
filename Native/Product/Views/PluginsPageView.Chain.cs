using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class PluginsPageView
{
    private const string Grip = "plugins.grip/";
    private readonly UiVerticalReorder<string> _reorder = new();
    private string _preset = "";
    public bool NeedsAnimationTick => _reorder.NeedsScrollTick(_scroll, _viewport);
    public bool TickAnimation(long now, float elapsedSeconds) => _reorder.TickScroll(_scroll, _viewport, elapsedSeconds);

    private void EditChain(PluginHost host, Action edit) =>
        Work(() => host.ManageAsync(() => { edit(); return Task.CompletedTask; }));

    private float Chain(D2dTarget g, UiThemePalette t, UiHitMap hit, PluginHost host, float x, float y, float w)
    {
        _reorder.ClearRows();
        var slots = host.OrderedEffects().ToArray();
        if (slots.Length == 0) return y;
        var card = new UiRect(x, y, w, 94 + slots.Length * 42);
        UiPrimitives.DrawCard(g, t, card);
        var head = new UiRect(x + 12, y + 8, w - 24, 30);
        var name = new UiRect(head.Right - Math.Min(300, w * .53f), head.Y, Math.Min(300, w * .53f) - 104, 30);
        g.DrawText(L10n.T("Plugin.Chain"), head with { Width = name.X - head.X - 6 }, t.TextPrimary, 14, 600);
        const string edit = "plugins.preset";
        UiPrimitives.DrawTextBox(g, t, hit, edit, name, _preset, L10n.T("Plugin.Preset"), focused: actions.ActiveInlineEditTag == edit, fontSize: 12, enabled: !_busy);
        hit.DescribeControl(edit, name, L10n.T("Plugin.Preset"), UiAccessibleRole.TextBox, null, !_busy);
        _clicks[edit] = () => actions.StartInlineEdit(edit, name, _preset,
            text => { _preset = text.Trim(); actions.Invalidate(); },
            (text, _) => { _preset = text.Trim(); actions.Invalidate(); },
            maxLength: 48);
        void Button(int i, string key, UiIcon icon, Action action, bool enabled = true)
        {
            UiPrimitives.DrawGhostIconButton(g, t, hit, key, new(head.Right - 100 + i * 34, y + 8, 30, 30),
                icon, enabled: enabled && !_busy, tooltip: L10n.T(key));
            if (enabled) _clicks[key] = action;
        }
        Button(0, "Plugin.SavePreset", UiIcon.Plus, () => { if (_preset.Length > 0) EditChain(host, () => host.SavePreset(_preset)); }, _preset != "");
        Button(1, "Plugin.LoadPreset", UiIcon.Templates, () =>
        {
            PluginPreset[] options = [];
            Work(() => host.ManageAsync(() => { options = host.Presets(); return Task.CompletedTask; }), completed: () =>
            {
                if (options.Length == 0) { actions.ShowNotice(L10n.T("Plugin.Preset")); return; }
                actions.ShowCombo(name, options.Select(p => new ComboChoice(p.Name, p.Name)).ToArray(), _preset,
                    c => { _preset = c.Key; EditChain(host, () => host.RestorePreset(c.Key)); });
            });
        });
        Button(2, "Plugin.DeletePreset", UiIcon.Delete, () =>
        {
            if (_preset.Length > 0 && NativeDialogs.Confirm(actions.OwnerWindow.Handle, L10n.T("Plugin.DeletePreset"), _preset))
                EditChain(host, () => host.SavePreset(_preset, remove: true));
        }, _preset != "");

        const string filter = "SonicRoute DSP (*.srpreset)|*.srpreset";
        var import = new UiRect(head.X, head.Bottom + 6, Math.Min(180, (head.Width - 8) / 2), 30);
        var export = import.Offset(import.Width + 8, 0);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "plugins.preset.in", import, L10n.T("Plugin.PresetIn"), !_busy, 12);
        UiPrimitives.DrawSecondaryButton(g, t, hit, "plugins.preset.out", export, L10n.T("Plugin.PresetOut"), !_busy && _preset != "", 12);
        _clicks["plugins.preset.in"] = () =>
        {
            if (NativeDialogs.Open(actions.OwnerWindow.Handle, filter) is not { } file) return;
            string imported = "";
            Work(() => host.ManageAsync(() => { imported = host.ImportPreset(file); return Task.CompletedTask; }),
                completed: () => _preset = imported);
        };
        if (_preset != "") _clicks["plugins.preset.out"] = () =>
        {
            if (NativeDialogs.Save(actions.OwnerWindow.Handle, filter, "srpreset") is { } file)
                EditChain(host, () => host.ExportPreset(_preset, file));
        };
        float top = import.Bottom + 8;
        foreach (var slot in slots)
        {
            string id = slot.Manifest.Id;
            var row = new UiRect(head.X, top, head.Width, 38);
            top += 42;
            _reorder.AddRow(id, row, _scroll.Offset);
            if (row.Bottom < _viewport.Y || row.Y > _viewport.Bottom) continue;
            UiPrimitives.DrawGhostIconButton(g, t, hit, Grip + id, new(row.X, row.Y + 4, 28, 30), UiIcon.Grip,
                enabled: !_busy && slots.Length > 1, tooltip: L10n.T("Auto.DragOrder"));
            var dsp = slot.Dsp;
            bool bypass = slot.State.DspBypass;
            var text = row.Deflate(34, 0, 56, 0);
            var target = FormatDspTarget(host, slot.State.Target, slot.State.Edge);
            string label = slot.Manifest.Title + (dsp == null ? "" :
                $"   ·   {L10n.T("Plugin.Latency")} {dsp.Latency / 48d:F2} ms   ·   {L10n.T("Plugin.Time")} {dsp.LastMs:F3} ms");
            g.DrawText(label, text with { Height = 19 }, _reorder.IsSource(id) ? t.Accent : t.TextPrimary, 12, 600);
            g.DrawText(target, text.Deflate(0, 19, 0, 0), t.TextSecondary, 11);
            hit.DescribeText(Grip + id + ".info", text, label + " · " + target);
            Switch(g, t, hit, "plugins.effect/" + id, new(row.Right - 42, row.Y + 4, 42, 30),
                !bypass && dsp?.Bypassed == false && slot.Online, L10n.T("Plugin.Effect") + " · " + slot.Manifest.Title,
                () => EditChain(host, () => slot.SetEffect(slot.Snapshot() with { Bypass = !bypass })),
                available: dsp?.Bypassed == false && slot.Online);
            _reorder.DrawInsertionLine(g, t, id, row, 2);
        }
        return card.Bottom + 10;
    }
}
