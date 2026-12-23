using System.Globalization;
using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Core.Models;

namespace SonicRoute.Native.Product;

internal sealed partial class AudioGroups
{
    // Plugins pass a narrower verb whitelist before entering the shared group editor.
    internal async Task<ControlReply> ControlAsync(string[] args, bool json = false)
    {
        await Completion.ConfigureAwait(false);
        if (args is ["list"]) return new(JsonSerializer.Serialize(All, GroupJson.Default.AudioGroupArray));
        if (args is ["create", var name])
        {
            if (!ValidGroupLabel(name)) return new("error: invalid_name");
            var created = Create(name);
            await Completion.ConfigureAwait(false);
            return Result(created, created);
        }
        if (args.Length < 2 || Find(args[1]) is not { } group) return new("error: group_missing");
        var id = group.Id;
        switch (args)
        {
            case ["rename", _, var label]:
                if (!ValidGroupLabel(label)) return new("error: invalid_name");
                Change(id, g => g with { Name = label.Trim() });
                return Result(id);
            case ["add" or "remove", _, var source]:
                if (string.IsNullOrWhiteSpace(source)) return new("error: invalid_member");
                bool remove = args[0] == "remove";
                var saved = remove ? group.Members.FirstOrDefault(m => m.Key == source) : null;
                var app = saved != null ? new AudioAppInfo { ProcessId = 0, DisplayName = saved.Label } :
#if SONICROUTE_PLUGINS
                    audio.Apps(true).FirstOrDefault(a => PluginCapture.Target(a) == source);
#else
                    audio.Apps(true).FirstOrDefault(a => Key(a) == source);
#endif
                if (app == null || saved == null && Key(app) == null) return new("error: invalid_member");
                var reply = await SelectAppAsync(app, remove ? Default : group.Target, null, saved,
                    remove ? id : null).ConfigureAwait(false);
                return reply == null ? new("error: stale_route") : reply.Text == "ok" ? Result(id) : reply;
            case ["status", _]:
                var s = Status(id);
#if SONICROUTE_PLUGINS
                if (json) return new(JsonSerializer.Serialize(s, PluginJson.Default.GroupResult));
#endif
                return new($"live={s.Live} failed={s.Failed} unsupported={s.Unsupported} offline={s.Offline}");
            case ["level", _, var percent] when int.TryParse(percent, out int level) && level is >= 0 and <= 100:
                Level(id, level); break;
            case ["mute", _, var mute] when bool.TryParse(mute, out var mutedValue): Level(id, mute: mutedValue); break;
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
        return args[0] == "delete" ? Result(id) : new("ok");

        ControlReply Result(string groupId, string text = "ok") => new(
#if SONICROUTE_PLUGINS
            json ? JsonSerializer.Serialize(new PluginGroupResult(groupId, args[0]), PluginJson.Default.PluginGroupResult) :
#endif
            text);
    }

    private static bool ValidGroupLabel(string? s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 96 &&
        !s.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format);

    internal static AudioAppInfo Node(AudioGroup g) =>
        new() { ProcessId = 0, AudioGroupId = g.Id, DisplayName = g.Name, SourceLabel = L10n.T("Group.Title") };
}
