using System.Text.Json;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

internal sealed class PluginSkin
{
    internal static PluginSkin? Current;
    internal readonly Dictionary<string, UiColor> Colors = [];
    internal string? Font, MonoFont;
    internal NativeAppIconService.IconBitmap? Background;
    internal static void Backdrop(D2dTarget g, UiRect area, float radius)
    {
        if (Current?.Background is not { } image) return;
        nint layer = g.PushRoundedLayer(area, radius, allocateLayer: true);
        try { g.DrawBgraBitmap(image.BgraPixels, image.BgraPixels, image.Width, image.Height, area); }
        finally { if (layer != 0) g.PopRoundedLayer(layer); }
    }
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
                "priority" => int.TryParse(value, out _),
                "enabled" => bool.TryParse(value, out _),
                "background" => value.Length is > 0 and <= 512,
                "font" or "monoFont" => PluginManifest.Label(value) && value.Length <= 64,
                "radius" => UiData.Number(value, -1) is >= 0 and <= 24,
                "opacity" => int.TryParse(value, out int n) && n is >= 20 and <= 100,
                "accent" or "surface.window" or "surface.bg" or "surface.card" or "surface.alt" or "text.primary"
                    or "text.secondary" or "border" or "accent.hover" or "accent.pressed" or "accent.disabled"
                    or "accent.peak" or "accent.iconInk" or "nav.hover" or "nav.selected" or "slider.bg" or "overlay"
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
                case "monoFont": MonoFont = value; break;
                case "font": Font = value; break;
                case "radius": Radius = UiData.Number(value); break;
                case "opacity": Opacity = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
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
        "@accent.iconInk" => t.AccentIconInk,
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
    private NativeAppIconService.IconBitmap? _backgroundImage;
    private void SetTokens(Dictionary<string,string> tokens)
    {
        _tokens = tokens;
        _backgroundImage = null;
        if (!tokens.TryGetValue("background", out var source) || string.Equals(tokens.GetValueOrDefault("enabled"),"false",StringComparison.OrdinalIgnoreCase)) return;
        _ = Task.Run(() =>
        {
            try
            {
                var image = ReadImage(source, 2048);
                Host.TryPost(() =>
                {
                    if (!Online || _tokens != tokens) return;
                    _backgroundImage = image;
                    RebuildTheme();
                    Host.PluginViewsChanged();
                });
            }
            catch (Exception ex) { slot.Log = ex.Message; }
        });
    }
    internal bool CanMap(PluginView owner, int width, int height) =>
        (long)width * height + _views.Values.Where(v => v != owner && v.Surface != null)
            .Sum(v => (long)v.Surface!.Width * v.Surface.Height) <= 67_108_864;
    private static void RebuildTheme()
    {
        PluginSkin? skin = null;
        if (_clients != null)
            foreach (var ui in _clients.OrderBy(c => int.TryParse(c._tokens?.GetValueOrDefault("priority"), out int p) ? p : 0))
                if (ui.Online && ui._tokens is { Count: > 0 } tokens &&
                    !string.Equals(tokens.GetValueOrDefault("enabled"), "false", StringComparison.OrdinalIgnoreCase))
                {
                    (skin ??= new()).Merge(tokens);
                    if (ui._backgroundImage != null) skin.Background = ui._backgroundImage;
                }
        PluginSkin.Current = skin;
    }
}
