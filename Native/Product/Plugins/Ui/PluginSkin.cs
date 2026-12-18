using System.Text.Json;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed class PluginSkin
{
    internal static PluginSkin? Current;
    internal readonly Dictionary<string, UiColor> Colors = [];
    internal string? Font;
    internal int? Opacity;
    internal float? Radius;
    internal UiColor Color(string key, UiColor fallback) => Colors.GetValueOrDefault(key, fallback);
    internal static Dictionary<string, string> Parse(JsonElement data)
    {
        PluginManifest.Check(data.ValueKind == JsonValueKind.Object);
        Dictionary<string, string> tokens = [];
        foreach (var p in data.EnumerateObject())
        {
            var value = p.Value.ToString();
            PluginManifest.Check(p.Name switch
            {
                "font" => PluginManifest.Label(value) && value.Length <= 64,
                "radius" => UiData.Number(value, -1) is >= 0 and <= 24,
                "opacity" => int.TryParse(value, out int n) && n is >= 20 and <= 100,
                "accent" or "surface.window" or "surface.bg" or "surface.card" or "surface.alt" or "text.primary"
                    or "text.secondary" or "border" or "accent.hover" or "accent.pressed" or "accent.disabled"
                    or "accent.peak" or "nav.hover" or "nav.selected" or "slider.bg" or "overlay"
                    or "text.onAccent" or "success" or "fail" => UiColor.TryParseHex(value, out _),
                _ => false
            });
            tokens[p.Name] = value;
        }
        return tokens;
    }
    internal void Merge(Dictionary<string, string> set)
    {
        foreach (var (key, value) in set)
            switch (key)
            {
                case "font": Font = value; break;
                case "radius": Radius = UiData.Number(value); break;
                case "opacity": Opacity = int.Parse(value); break;
                default: if (UiColor.TryParseHex(value, out var color)) Colors[key] = color; break;
            }
    }

    internal static UiColor Resolve(UiThemePalette t, string name, UiColor fallback) => name switch
    {
        "@accent" => t.Accent,
        "@accent.hover" => t.AccentHover,
        "@accent.pressed" => t.AccentPressed,
        "@accent.disabled" => t.AccentDisabled,
        "@accent.peak" => t.AccentPeak,
        "@nav.hover" => t.NavHover,
        "@nav.selected" => t.NavSelected,
        "@slider.bg" => t.SliderBg,
        "@overlay" => t.Overlay,
        "@text.primary" => t.TextPrimary,
        "@text.secondary" => t.TextSecondary,
        "@text.onAccent" => t.OnAccent,
        "@surface.bg" => t.SurfaceBg,
        "@surface.window" => t.WindowBg,
        "@surface.card" => t.SurfaceCard,
        "@surface.alt" => t.SurfaceAlt,
        "@border" => t.Border,
        "@success" => t.Success,
        "@fail" => t.Fail,
        _ => UiColor.TryParseHex(name, out var c) ? c : fallback
    };
}

internal sealed partial class PluginUi
{
    private Dictionary<string, string>? _tokens;
    internal bool CanMap => _views.Values.Count(v => v.Surface != null) < 2;
    private static void RebuildTheme()
    {
        PluginSkin? skin = null;
        if (_clients != null)
            foreach (var ui in _clients)
                if (ui.Online && ui._tokens is { Count: > 0 } tokens) (skin ??= new()).Merge(tokens);
        PluginSkin.Current = skin;
    }
}
