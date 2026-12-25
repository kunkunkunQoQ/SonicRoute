using System.Text.Json;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginPainter
{
    private static readonly float[] EqualWeights = new float[512];
    private static bool NativeControl(UiElement n) => n.Type switch
    {
        "card" or "section_header" or "badge" or "progress" or "accent_button" or "secondary_button" or
        "icon_button" or "checkbox" or "radio" or "settings_switch" or "volume_slider" or "value_slider" or
        "numeric" or "search" or "folder_picker" or "group_picker" or "menu_button" or "tabs" => true,
        "button" or "select" or "text_input" or "app_picker" or "device_picker" or "file_picker" or
        "slider" or "toggle" or "segmented" => !n.Data.Flag("vertical") && !n.Data.Flag("multiline") && n.Style.ValueKind == JsonValueKind.Undefined,
        _ => false
    };

    // The native primitives render into our frame. The plugin input map alone owns activation.
    private void DrawControl(UiElement n, UiRect r, string value, PluginStyle style, bool selected, string state)
    {
        var d = n.Data;
        var hit = input.Controls;
        string id = PluginHit.ControlKey(view, context, n.Id);
        float size = n.Style.Num("fontSize", 12.5f, 6, 128);
        bool hasIcon = Enum.TryParse<UiIcon>(d.Str("icon"), true, out var icon) && Enum.IsDefined(icon);
        float Slide(float target) => n.MotionFor(context).Position(target, state == "active" && n.Type.EndsWith("slider", StringComparison.Ordinal)
            ? 0 : input.Duration(n), input);
        string label = UiData.Substitute(n.Text, context);
        switch (n.Type)
        {
            case "card":
                UiPrimitives.DrawCard(g, t, r, n.Style.Num("radius", UiMetrics.CardCornerRadius), d.Flag("alt"), selected); break;
            case "section_header":
                UiPrimitives.DrawSettingsSectionHeader(g, t, r, hasIcon ? icon : UiIcon.Plugins, value); break;
            case "badge":
                UiPrimitives.DrawBadge(g, t, r, value, style.Bg.A > 0 ? style.Bg : t.NavSelected,
                    Color(n.Style.Str("color"), t.Accent), fontSize: size); break;
            case "accent_button":
                UiPrimitives.DrawAccentButton(g, t, hit, id, r, value, fontSize: size, radius: style.Radius, icon: hasIcon ? icon : null); break;
            case "button":
            case "secondary_button":
            case "menu_button":
                UiPrimitives.DrawSecondaryButton(g, t, hit, id, r, value, fontSize: size, active: selected,
                    radius: style.Radius, icon: hasIcon ? icon : null, danger: d.Flag("danger")); break;
            case "icon_button":
                UiPrimitives.DrawGhostIconButton(g, t, hit, id, r, hasIcon ? icon : UiIcon.Plugins, active: selected,
                    iconColor: style.Fg, tooltip: label, radius: style.Radius); break;
            case "checkbox": UiPrimitives.DrawCheckBox(g, t, hit, id, r, selected, label, size); break;
            case "radio": UiPrimitives.DrawRadioButton(g, t, hit, id, r, selected, label, size); break;
            case "settings_switch":
                UiPrimitives.DrawSettingsSwitchWithHint(g, t, hit, id, r, hasIcon ? icon : UiIcon.Plugins, label, d.Str("hint"),
                    selected, d.Flag("divider"), static () => { }, static (_, _, _, _, _) => { }, Slide(selected ? 1 : 0)); break;
            case "toggle":
                g.DrawText(label, r.Deflate(6, 0, 42, 0), style.Fg, size);
                UiPrimitives.DrawSwitch(g, t, hit, id, new(r.Right - 40, r.Y, 38, r.Height), selected, position: Slide(selected ? 1 : 0)); break;
            case "slider":
            case "volume_slider":
            case "value_slider":
            case "progress":
                var (min, max, _, log) = PluginInput.SliderRange(d);
                float amount = Slide(PluginInput.ValueToRatio(UiData.Number(value, min), min, max, log));
                if (n.Type == "progress")
                {
                    var bar = new UiRect(r.X, r.CenterY - 2, r.Width, 4);
                    g.FillRoundedRect(bar, 2, t.SliderBg);
                    if (amount > 0) g.FillRoundedRect(bar with { Width = r.Width * amount }, 2, Color(n.Style.Str("accent"), t.Accent));
                }
                else if (n.Type == "volume_slider")
                {
                    float peak = d.Num("peak", UiData.Number(view.Tree.State.GetValueOrDefault(d.Str("peak"), "0")), 0, 1);
                    UiPrimitives.DrawVolumeSlider(g, t, hit, id, r, amount, Math.Clamp(peak, 0, 1), d.Flag("muted"), peak > 0);
                }
                else UiPrimitives.DrawValueSlider(g, t, hit, id, r, amount);
                break;
            case "tabs":
            case "segmented":
                var segs = n.ResolveSegments(view.Tree);
                if (segs is not { Length: > 0 }) return;
                int index = Array.FindIndex(segs, s => s.Label == value);
                UiSegmentedSwitch.DrawTextSegments(g, t, hit, r, segs, EqualWeights.AsSpan(0, segs.Length),
                    index, fontSize: size, position: Slide(index));
                break;
            case "text_input":
            case "search":
                UiPrimitives.DrawTextBox(g, t, hit, id, r, value, d.Str("placeholder"), fontSize: size, search: n.Type == "search"); break;
            default:
                UiPrimitives.DrawComboBox(g, t, hit, id, r, value, fontSize: size); break;
        }
        _painted = true;
    }
}
