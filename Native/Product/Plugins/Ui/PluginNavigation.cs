using System.Text.Json;
using System.Text.Json.Serialization;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product;

// A local override only owns the properties the user actually changed.
internal sealed record PluginNavPreference(int? Order = null, string? Group = null, bool? Hidden = null)
{
    internal bool Valid => (Order is null or >= -999 and <= 999) &&
        (string.IsNullOrEmpty(Group) || Group.Length <= 32 && PluginManifest.Label(Group));
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
internal sealed record PluginNavPatch(string? Icon = null, string? Path = null, int? Order = null,
    string? Group = null, bool? Hidden = null, string? Badge = null, string? BadgeColor = null);

internal sealed record PluginNavigation(UiIcon Icon = UiIcon.Plugins, string[]? Path = null,
    int Order = 0, string Group = "", bool Hidden = false, string Badge = "", string BadgeColor = "@accent")
{
    internal PluginNavigation Patch(JsonElement data)
    {
        var patch = data.Deserialize(PluginJson.Default.PluginNavPatch) ?? throw new InvalidDataException();
        PluginManifest.Check(new PluginNavPreference(patch.Order, patch.Group, patch.Hidden).Valid &&
            (string.IsNullOrEmpty(patch.Badge) || patch.Badge.Length <= 6 && PluginManifest.Label(patch.Badge)) &&
            (patch.BadgeColor == null || patch.BadgeColor.Length <= 32) && (patch.Icon == null || patch.Path == null));
        var icon = Icon;
        var path = Path;
        if (patch.Icon is { } name)
        {
            PluginManifest.Check(name.Length is > 0 and <= 32 && char.IsAsciiLetter(name[0]) &&
                Enum.TryParse(name, true, out icon) && Enum.IsDefined(icon));
            path = null;
        }
        if (patch.Path is { } vector) path = ParsePath(vector);
        return new(icon, path, patch.Order ?? Order, patch.Group ?? Group, patch.Hidden ?? Hidden,
            patch.Badge ?? Badge, patch.BadgeColor ?? BadgeColor);
    }

    // Preflight the same bounded 24-DIP path dialect as canvas. Keep the
    // tokens with the view instead of polluting the process-wide icon cache.
    private static string[] ParsePath(string vector)
    {
        PluginManifest.Check(vector.Length <= 1024);
        var tokens = vector.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
        PluginManifest.Check(tokens.Length is >= 6 and <= 192 && tokens[0] == "M");
        bool drawn = false;
        for (int i = 0; i < tokens.Length;)
        {
            string op = tokens[i++];
            int count = op switch { "M" or "L" => 2, "C" => 6, "Z" => 0, _ => -1 };
            PluginManifest.Check(count >= 0 && i + count <= tokens.Length);
            drawn |= op is "L" or "C";
            for (int n = 0; n < count; n++)
                PluginManifest.Check(UiData.Number(tokens[i++], -1) is >= 0 and <= 24);
        }
        PluginManifest.Check(drawn);
        return tokens;
    }
}
