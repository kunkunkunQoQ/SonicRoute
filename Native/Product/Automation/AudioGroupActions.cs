using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed partial class ProductAutomation
{
    private async Task<bool> ExecuteGroupAsync(AutoRuleStep step, ExecutionHistoryStep? detail, CancellationToken token)
    {
        var groups = audio.Groups;
        if (groups.Target(step.TargetApp) is not { } group)
        {
            if (detail != null) detail.Reason = "group_missing";
            await FeedbackAsync(FeedbackKind.Osd, L10n.T("Group.Title"), L10n.T("Group.Missing"), token);
            return false;
        }
        token.ThrowIfCancellationRequested();
        string id = group.Id;
        if (detail != null) { detail.TargetApp = group.Name; detail.TargetSourceId = group.Target; }
        var check = AudioGroups.Check.Gain;
        ControlReply? route = null;
        switch (step.Action)
        {
            case AutoRuleAction.SetAppVolume: groups.Level(id, step.Volume); break;
            case AutoRuleAction.AdjustAppVolume: groups.Level(id, delta: Math.Clamp(step.VolumeDelta, -100, 100)); break;
            case AutoRuleAction.ToggleAppMute: groups.Level(id, toggle: true); break;
            case AutoRuleAction.SetAppMute: groups.Level(id, mute: step.Muted); break;
            case AutoRuleAction.SetAppOutput:
            case AutoRuleAction.SetAppInput:
            case AutoRuleAction.CycleGroupOutput:
            case AutoRuleAction.CycleGroupInput:
                bool input = step.Action is AutoRuleAction.SetAppInput or AutoRuleAction.CycleGroupInput;
                string target = step.TargetDeviceId;
                if (step.Action is AutoRuleAction.CycleGroupOutput or AutoRuleAction.CycleGroupInput)
                {
                    var devices = input ? ProductAudio.Devices(Flow.Capture) : audio.RenderDevicesWithPhone(includePhoneCurrent: true);
                    var flow = input ? EDataFlow.eCapture : EDataFlow.eRender;
                    var list = devices.Where(d => config.IsDeviceShown(flow, d.PreferenceId)).ToArray();
                    if (list.Length == 0) { if (detail != null) detail.Reason = "device_unavailable"; return false; }
                    int current = Array.FindIndex(list, d => Same(d.Id, AudioGroups.Runtime(input ? group.Input : group.Output)));
                    target = list[(current + 1) % list.Length].Id;
                }
                if (string.IsNullOrWhiteSpace(target) || AudioGroup.IsTarget(target)) return false;
                check = input ? AudioGroups.Check.Recording : AudioGroups.Check.Playback;
                route = input ? await groups.SelectGroupInput(id, target).ConfigureAwait(false)
                    : await groups.Select(id, target, null).ConfigureAwait(false);
                if (detail != null) detail.TargetDeviceId = target;
                break;
            default: return false;
        }
        await groups.Completion.WaitAsync(token).ConfigureAwait(false);
        if (groups.Find(id) == null) return false;
        var status = groups.Status(id, check);
        if (route != null && !Success(route) && status.Success)
        {
            // Invalid combinations fail before any change. The previous healthy
            // status is not an acknowledgement of the newly requested route.
            if (detail != null) detail.Reason = "route_not_applied";
            host.TryPost(() => host.PublishOsd(group.Name, RouteFeedback.Notice(route.Text) ??
                L10n.T("Tray.AudioActionFailed"), success: false));
            return false;
        }
        if (detail != null)
        {
            detail.TotalTargets = status.Live + status.Unsupported + status.Failed;
            detail.SucceededTargets = status.Live;
            if (!status.Success) detail.Reason = status.Unsupported > 0 ? "unsupported" : "partial_failure";
        }
        if (!status.Success)
            host.TryPost(() => host.PublishOsd(group.Name, status.Text, success: false));
        return status.Success;
    }
}
