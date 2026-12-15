using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product.Views;

internal sealed partial class QuickPanelWindow
{
    internal void UpdateGroupScalars()
    {
        if (IsDisposed) return;
        foreach (var row in _rows)
        {
            if (_host.Audio.Groups.Find(row.App.AudioGroupId) is not { } group) continue;
            if (!_host.HasPendingVolume(row.App)) row.Volume = group.Volume;
            row.Muted = group.Muted;
        }
        Invalidate();
    }

    private void ProjectGroups(List<AppRowState> rows, Endpoint[] devices)
    {
        var groups = _host.Audio.Groups;
        var snapshot = groups.All;
        if (snapshot.Length == 0) return;
        var byGroup = new Dictionary<string, List<AppRowState>>();
        var ungrouped = new List<AppRowState>();
        foreach (var row in rows)
        {
            var group = groups.For(row.App);
            if (group == null) { ungrouped.Add(row); continue; }
            if (!byGroup.TryGetValue(group.Id, out var children)) byGroup.Add(group.Id, children = []);
            children.Add(row);
            row.MemberOf = group;
        }
        rows.Clear();
        foreach (var group in snapshot)
        {
            if (!byGroup.TryGetValue(group.Id, out var children)) continue;
            var node = AudioGroups.Node(group);
            var primary = AudioGroups.Runtime(group.Output) ?? group.Output ?? AudioService.SystemDefaultDeviceId;
            rows.Add(new AppRowState
            {
                App = node, Identity = node.Identity, HitKey = Uri.EscapeDataString(node.Identity),
                DisplayName = group.Name, Volume = group.Volume, Muted = group.Muted,
                NativeOutputId = primary, OutputDevices = devices, SelectedOutputs = AudioGroups.OutputSet(group).ToHashSet(IdCmp),
                NativeInputId = group.Input ?? AudioService.SystemDefaultInputDeviceId,
                CachedOutputLabel = ResolveDeviceDisplayName(devices, primary),
                Children = children.ToArray()
            });
            if (!group.HideMembers) rows.AddRange(children);
        }
        rows.AddRange(ungrouped);
    }

    // The existing visible panel meter already owns all needed session meters.
    // Duplicated visible children use the same cached scalar, never a second capture.
    private bool GroupPeaks()
    {
        bool changed = false;
        foreach (var row in _rows)
        {
            if (row.Children == null || !row.PeakVisible || !row.CanMeasurePeak) continue;
            float max = 0;
            foreach (var child in row.Children)
            {
                if (!child.CanMeasurePeak) continue;
                if (!child.IsExternal) max = Math.Max(max, _peakMeter?.Read(child.Pid) ?? 0);
#if SONICROUTE_PHONE
                // ReadExternalPeaks already consumed visible children. Reuse
                // exactly this frame, not the smoothed/previous display value.
                else if (child.PeakFrame == _peakFrame) max = Math.Max(max, child.FramePeak);
                else if (_host.Audio.ExternalAudio is { } bridge)
                {
                    // Hidden rows did not consume; preserve the main view's hold window.
                    var (active, peak) = bridge.ReadPeak(child.App.ExternalSourceId, consume: false);
                    max = Math.Max(max, peak);
                    _externalPeakSampling |= active;
                }
#endif
            }
            changed |= UpdateRowPeak(row, row.Volume == 0 ? 0 : max);
            _localPeakDecay |= row.Peak > 0f;
        }
        return changed;
    }
}
