using System.Globalization;
using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Core.Models;

namespace SonicRoute.Native.Product;

internal sealed partial class AudioGroups
{
    // Only the existing isolated candidate control pipe exposes these test operations.
    // Ordinary sr commands continue to enter through saved automation rules.
    internal async Task<ControlReply> ControlAsync(string[] args, bool json = false)
    {
        await Completion.ConfigureAwait(false);
        if (args is ["list"]) return new(JsonSerializer.Serialize(All, GroupJson.Default.AudioGroupArray));
        if (args is ["create", var name])
        {
            var created = Create(name);
            await Completion.ConfigureAwait(false);
            return new(created);
        }
        if (args.Length < 2 || Find(args[1]) is not { } group) return new("error: group_missing");
        var id = group.Id;
        switch (args)
        {
            case ["status", _]:
                var s = Status(id);
                if (json) return new(JsonSerializer.Serialize(s, PluginJson.Default.GroupResult));
                return new($"live={s.Live} failed={s.Failed} unsupported={s.Unsupported} offline={s.Offline}");
            case ["level", _, var percent] when int.TryParse(percent, out int level) && level is >= 0 and <= 100:
                Level(id, level); break;
            case ["mute", _, var mute]: Level(id, mute: bool.Parse(mute)); break;
            case ["input", _, var device]:
                return await SelectGroupInput(id, device);
            case ["outputs", _, var primary, .. var extras]: return await Select(id, primary, [primary, .. extras]);
            case ["mirror", _, var sink, var vol, var muted]:
                if (StableOutput(sink) is not { } stable) return new("error: " + L10n.T("Group.UnstableOutput"));
                if (!int.TryParse(vol, NumberStyles.Integer, CultureInfo.InvariantCulture, out int percentValue) || !bool.TryParse(muted, out bool muteValue))
                    return new("error: invalid_group_command");
                if (OriginalForward(group, null, stable) && (percentValue != 100 || muteValue))
                    return new("error: " + L10n.T("Group.OriginalGain"));
                if (group.Forwards?.Any(f => Ids.Equals(f.Id, stable)) != true) return new("error: missing_forward");
                var applied = audio.SetMirrorGain(Node(group), sink, percentValue, muteValue);
                if (applied.VolumePercent != Math.Clamp(percentValue, 0, applied.MaximumVolumePercent) ||
                    applied.Muted != muteValue) return new("error: gain_not_applied");
                break;
            case ["delete", _]: Delete(id); break;
            default: return new("error: invalid_group_command");
        }
        await Completion.ConfigureAwait(false);
        if (args[0] != "delete")
        {
            var status = Status(id, args[0] == "mirror" ? Check.Playback : Check.Gain);
            if (!status.Success) return new("error: " + status.Text);
        }
        return new("ok");
    }

    internal static AudioAppInfo Node(AudioGroup g) =>
        new() { ProcessId = 0, AudioGroupId = g.Id, DisplayName = g.Name, SourceLabel = L10n.T("Group.Title") };
}
