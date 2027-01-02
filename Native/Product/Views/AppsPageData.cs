using System;
using System.Collections.Generic;
using System.Linq;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Ui;
#if SONICROUTE_PHONE
using SonicRoute.AndroidAudio;
#endif

namespace SonicRoute.Native.Product.Views;

// A worker reads audio state into detached collections. Selection generations,
// active drags and the decision to publish remain on the owning view thread.
internal static class AppsPageData
{
    private static readonly StringComparer IdCmp = StringComparer.OrdinalIgnoreCase;

    internal readonly record struct Snapshot(List<AudioAppInfo> Apps, Endpoint[] Outputs, Endpoint[] Inputs,
        string? DefaultOutput, string? RouteDefault, string? DefaultInput,
        Dictionary<string, int> Levels, Dictionary<string, string> MicRoutes, Dictionary<string, bool> Muted,
        Dictionary<string, (int Volume, bool Muted, bool Available)> Devices, int Volume, bool SelectedMuted,
        string NativeOutput, string NativeInput, string[] SelectedOutputs,
        Dictionary<string, MirrorGainState> Gains, AudioAppInfo? Selected);

    internal static Snapshot Read(ProductAudio audio, AppConfig config, ProductCurrentApp current, bool forceRead, bool firstPage,
        AudioAppInfo? selectedSnapshot, bool readMic, AudioGroup[] groupsAtRead, string? targetIdentity, bool autoSelectApp)
    {
        var read = new ProductAudio.AppRead();
        var apps = audio.Apps(forceRead, includeOfflineExternal: true, read: read);
        if (firstPage) NativeAppIconService.Prefetch(config, apps, panel: false);
        var winRender = read.Devices(Flow.Render);
        var outputs = audio.ViewOutputs(winRender);
        var outs = outputs.For(selectedSnapshot);
        var ins = readMic ? read.Devices(Flow.Capture) : Array.Empty<Endpoint>();
        long deviceRevision = DeviceNotificationHub.Revision;
        string? defRenderId = winRender.Length > 0 ? TryReadDefaultId(Flow.Render) : null;
        string? routeDefault = groupsAtRead.Length > 0 && winRender.Length > 0
            ? TryReadDefaultId(Flow.Render, Role.Multimedia) : null;
        string? defCaptureId = readMic && ins.Length > 0 ? TryReadDefaultId(Flow.Capture) : null;

        if (groupsAtRead.Length != 0) foreach (var app in apps) _ = audio.Groups.Key(app);
        if (groupsAtRead.Length > 0) apps.InsertRange(0, groupsAtRead.Select(AudioGroups.Node));
        var levels = new Dictionary<string, int>(StringComparer.Ordinal);
        var micRoutes = new Dictionary<string, string>(StringComparer.Ordinal);
        var mutedMap = new Dictionary<string, bool>(apps.Count, StringComparer.Ordinal);

        // Read shared device endpoint volumes & mute states
        var devVols = new Dictionary<string, (int Volume, bool Muted, bool Available)>(IdCmp);
        foreach (var ep in outs)
            if (PluginHost.IsSink(ep.Id)) ReadEndpointVolumeInto(audio, devVols, Flow.Render, ep.Id);
        ReadDeviceVolumes(Flow.Render, winRender, defRenderId, AudioService.SystemDefaultDeviceId);
        ReadDeviceVolumes(Flow.Capture, ins, defCaptureId, AudioService.SystemDefaultInputDeviceId);

        void ReadDeviceVolumes(Flow flow, Endpoint[] devices, string? defaultId, string alias)
        {
            if (devices.Length == 0) return;
            foreach (var ep in devices) ReadEndpointVolumeInto(audio, devVols, flow, ep.Id);
            // The alias and its Console endpoint represent the same slider. Resolve
            // the alias directly on an unobserved, changed or incomplete topology.
            if (defaultId != null && DeviceNotificationHub.Observed && deviceRevision == DeviceNotificationHub.Revision &&
                devVols.TryGetValue(DeviceNodeKey(flow, defaultId), out var value) && value.Available)
                devVols[DeviceNodeKey(flow, alias)] = value;
            else
                ReadEndpointVolumeInto(audio, devVols, flow, alias);
        }

        int vol = -1;
        bool muted = false;
        string natOut = AudioService.SystemDefaultDeviceId;
        string natIn = AudioService.SystemDefaultInputDeviceId;
        string[] selOuts = [AudioService.SystemDefaultDeviceId];
        var mirrorGains = new Dictionary<string, MirrorGainState>(IdCmp);

        var liveSelected = targetIdentity != null ? apps.FirstOrDefault(a => a.Identity == targetIdentity) : null;
        if (autoSelectApp && targetIdentity == null && apps.Count > 0)
        {
            // Auto-pick preferred app on first visit (current foreground/last app if present, else first stably sorted)
            var preferred = current.Current;
            liveSelected = preferred != null ? apps.FirstOrDefault(a => a.Identity == preferred.Identity) : null;
            liveSelected ??= FirstSelectable(apps, config, groupsAtRead);
            // Re-fetch phone outputs scoped for the auto-selected app if external
            if (liveSelected.IsExternal)
                outs = outputs.For(liveSelected);
        }

        var volumes = audio.PrepareViewVolumes(apps, read);
        foreach (var app in apps)
        {
            string identity = app.Identity;
            try
            {
                var volume = volumes.Read(app);
                mutedMap[identity] = volume.Muted;
                if (groupsAtRead.Length != 0 && volume.Count > 0) levels[identity] = volume.Percent;
                if (ReferenceEquals(app, liveSelected))
                {
                    vol = volume.Count > 0 ? volume.Percent : -1;
                    muted = volume.Muted;
                }
            }
            catch { mutedMap[identity] = false; }
            if (readMic && liveSelected?.AudioGroupId is { } selectedGroup &&
                !app.IsExternal && app.AudioGroupId == null && audio.Groups.For(app) is { Input: null } parent &&
                parent.Id == selectedGroup && audio.Groups.Member(app)?.Input == null)
            {
                try { micRoutes[identity] = audio.ReadDeviceRoute((int)app.ProcessId, Flow.Capture)
                        ?? AudioService.SystemDefaultInputDeviceId; }
                catch { /* A session can disappear during the snapshot. */ }
            }
        }

        if (liveSelected != null)
        {
            try
            {
                var selection = audio.ReadPlaybackSelection(liveSelected);
                natOut = selection.DisplayPrimary;
                selOuts = selection.Outputs;
                if (selOuts.Length == 0) selOuts = [natOut];
                foreach (string oid in selOuts)
                    mirrorGains[oid] = audio.GetMirrorGain(liveSelected, oid);
            }
            catch { }

            if (readMic && !liveSelected.IsExternal)
            {
                try
                {
                    string? persistedIn = audio.ReadRoute(liveSelected, Flow.Capture);
                    natIn = string.IsNullOrWhiteSpace(persistedIn) || AudioService.IsSystemDefault(persistedIn)
                        ? AudioService.SystemDefaultInputDeviceId
                        : AudioPolicyConfig.UnpackDeviceId(persistedIn);
                }
                catch { }
            }
        }

        return new(apps, outs, ins, defRenderId, routeDefault, defCaptureId, levels, micRoutes, mutedMap, devVols,
            vol, muted, natOut, natIn, selOuts, mirrorGains, liveSelected);
    }

    // The owner sorts the published list. A first selection only needs the minimum.
    internal static AudioAppInfo FirstSelectable(List<AudioAppInfo> apps, AppConfig config, AudioGroup[] groups)
    {
        if (apps.Count == 1) return apps[0];
        AppSortKey first = default;
        bool tied = false;
        foreach (var app in apps)
        {
            if (app.AudioGroupId != null) continue;
            var key = new AppSortKey(app, config, groups);
            int order = first.App == null ? -1 : CompareApps(key, first);
            if (order == 0) tied = true;
            if (order >= 0) continue;
            first = key;
            tied = false;
        }
        // Group nodes are inserted in configured order. For equivalent app keys
        // preserve the original List.Sort tie behavior, including external sources.
        if (!tied) return first.App ?? apps[0];
        var preview = new List<AudioAppInfo>(apps);
        Sort(preview, config, groups);
        return preview.First(a => a.AudioGroupId == null);
    }

    internal static void Sort(List<AudioAppInfo> apps, AppConfig config, AudioGroup[] groups)
    {
        if (apps.Count < 2) return;
        // Keep keys local to this culture/configuration. Most lists fit on the stack.
        SmallSortBuffer local = default;
        Span<AppSortKey> keys = apps.Count <= 16 ? ((Span<AppSortKey>)local)[..apps.Count] : new AppSortKey[apps.Count];
        for (int i = 0; i < keys.Length; i++) keys[i] = new(apps[i], config, groups);
        keys.Sort(CompareApps);
        for (int i = 0; i < keys.Length; i++) apps[i] = keys[i].App;
    }

    [System.Runtime.CompilerServices.InlineArray(16)]
    private struct SmallSortBuffer { private AppSortKey _first; }

    private readonly struct AppSortKey
    {
        internal readonly AudioAppInfo App;
        internal readonly int GroupOrder;
        internal readonly string? Name;

        internal AppSortKey(AudioAppInfo app, AppConfig config, AudioGroup[] groups)
        {
            App = app;
            GroupOrder = int.MaxValue;
            if (app.AudioGroupId == null)
                Name = AppDisplayName.Get(app, config);
            else
            {
                GroupOrder = -1;
                for (int i = 0; i < groups.Length; i++)
                    if (groups[i].Id == app.AudioGroupId) { GroupOrder = i; break; }
            }
        }
    }

    // Ignore transient session state so rows never jump during playback pauses.
    private static int CompareApps(AppSortKey left, AppSortKey right)
    {
        var a = left.App;
        var b = right.App;
        if (a.AudioGroupId != null || b.AudioGroupId != null) return left.GroupOrder.CompareTo(right.GroupOrder);
        int extCmp = a.IsExternal.CompareTo(b.IsExternal);
        if (extCmp != 0) return extCmp;
        int nameCmp = string.Compare(left.Name, right.Name, StringComparison.CurrentCultureIgnoreCase);
        if (nameCmp != 0) return nameCmp;
        int procCmp = StringComparer.OrdinalIgnoreCase.Compare(a.ProcessName ?? "", b.ProcessName ?? "");
        if (procCmp != 0) return procCmp;
        return StringComparer.OrdinalIgnoreCase.Compare(a.Identity, b.Identity);
    }

    private static string? TryReadDefaultId(Flow flow, Role role = Role.Console)
    {
        try { return ProductAudio.DefaultId(flow, role); }
        catch { return null; }
    }

    private static void ReadEndpointVolumeInto(ProductAudio audio, Dictionary<string, (int Volume, bool Muted, bool Available)> map, Flow flow, string endpointId)
    {
        string key = DeviceNodeKey(flow, endpointId);
        try
        {
            var st = audio.Volume(flow, endpointId, 0);
            map[key] = (st.Percent, st.Muted, true);
        }
        catch
        {
            map[key] = (0, false, false);
        }
    }

    internal static string DeviceNodeKey(Flow flow, string id) =>
        (flow == Flow.Capture ? "capture:" : "render:") + id;
}
