using System.Text.Json.Serialization;
using SonicRoute.Core.Compat;

namespace SonicRoute.Core.Models;

// The arrays are snapshots, replaced rather than edited in place.
public sealed record GroupForward(string Id, MirrorGainState Gain);
// One-shot handoff to normal device routing, including offline apps from old profiles.
public sealed record PendingPlaybackRoute(string Key, string Output, string? Input, GroupForward[]? Forwards);

public sealed record GroupMember(string Key, string Label)
{
    [JsonPropertyName("Output"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyOutput { get; init; }
    public string? Input { get; init; }
    public GroupForward[]? Forwards { get; init; }
}

public sealed record AudioGroup
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "";
    public string Icon { get; init; } = "♫";
    public string Color { get; init; } = "#5485EA";
    public int Volume { get; init; } = 100;
    public bool Muted { get; init; }
    public string? Output { get; init; }
    public string? Input { get; init; }
    public GroupForward[]? Forwards { get; init; }
    public GroupMember[] Members { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HideMembers { get; init; }
    [JsonIgnore] public string Target => "group:" + Id;

    public static bool IsTarget(string? id) => id?.Trim().StartsWith("group:", StringComparison.OrdinalIgnoreCase) == true;

    public static string? Device(string? id) => string.IsNullOrWhiteSpace(id) || IsTarget(id) ? null : id!.Trim();

    public IEnumerable<GroupForward> EffectiveForwards(GroupMember member) =>
        (member.Forwards ?? []).Concat(Forwards ?? []);

    public static GroupForward[]? Unique(GroupForward[]? outputs)
    {
        if (outputs == null) return null;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return outputs.Where(o => o != null && Device(o.Id) != null && used.Add(o.Id.Trim()))
            .Select(o => new GroupForward(o.Id.Trim(), o.Gain.MaximumVolumePercent == 0 ? MirrorGainState.Default : o.Gain)).ToArray();
    }

    public static string? StableKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key!.Length < 5) return null;
        if (string.IsNullOrWhiteSpace(key.Substring(4))) return null;
        if (key.StartsWith("ext:", StringComparison.Ordinal))
            return key.StartsWith("ext:airplay-source:name:", StringComparison.Ordinal) ? null : key;
        if (key.StartsWith("app:", StringComparison.OrdinalIgnoreCase)) return key.ToUpperInvariant();
        if (!key.StartsWith("exe:", StringComparison.OrdinalIgnoreCase)) return null;
        var path = key.Substring(4);
        try
        {
            // C:foo and \foo are not stable across working directories.
            if (Path.GetPathRoot(path) is not { Length: >= 3 }) return null;
            return "EXE:" + Path.GetFullPath(path).ToUpperInvariant();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { return null; }
    }

    public static AudioGroup[] Normalize(AudioGroup[]? source, List<PendingPlaybackRoute>? direct = null)
    {
        if (source == null || source.Length == 0) return [];
        var used = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<Guid>();
        var result = new List<AudioGroup>();
        foreach (var group in source)
        {
            if (group == null || string.IsNullOrWhiteSpace(group.Name) || !Guid.TryParse(group.Id, out var id)
                || id == Guid.Empty || !ids.Add(id)) continue;
            var members = new List<GroupMember>();
            foreach (var member in group.Members ?? [])
            {
                string? key = StableKey(member?.Key);
                if (member == null || key == null || !used.Add(key)) continue;
                if (Device(member.LegacyOutput) is { } output)
                {
                    direct?.Add(new(key, output, Device(member.Input), Unique(member.Forwards ?? group.Forwards)));
                    continue;
                }
                members.Add(member with { Key = key, Label = string.IsNullOrWhiteSpace(member.Label) ? key : member.Label.Trim(),
                    LegacyOutput = null, Input = Device(member.Input), Forwards = Unique(member.Forwards) });
            }
            result.Add(group with
            {
                Id = id.ToString("N"), Name = group.Name.Trim(), Volume = MathEx.Clamp(group.Volume, 0, 100),
                Icon = string.IsNullOrWhiteSpace(group.Icon) ? "♫" : group.Icon.Trim(),
                Color = group.Color is { Length: 7 } c && c[0] == '#' && c.Skip(1).All(Uri.IsHexDigit) ? c : "#5485EA",
                Output = Device(group.Output) ?? AudioService.SystemDefaultDeviceId, Input = Device(group.Input), Forwards = Unique(group.Forwards), Members = members.ToArray()
            });
        }
        return result.ToArray();
    }
}
