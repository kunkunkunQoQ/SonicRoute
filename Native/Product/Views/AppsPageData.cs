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
        var apps = audio.Apps(forceRead, includeOfflineExternal: true);
        if (firstPage) NativeAppIconService.Prefetch(config, apps, panel: false);
        var winRender = ProductAudio.Devices(Flow.Render);
        var outs = audio.RenderDevicesWithPhone(selectedSnapshot, windows: winRender, includePhoneCurrent: true);
        var ins = readMic ? ProductAudio.Devices(Flow.Capture) : Array.Empty<Endpoint>();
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
        if (winRender.Length > 0)
        {
            ReadEndpointVolumeInto(audio, devVols, Flow.Render, AudioService.SystemDefaultDeviceId);
            foreach (var ep in winRender)
                ReadEndpointVolumeInto(audio, devVols, Flow.Render, ep.Id);
        }
        if (readMic && ins.Length > 0)
        {
            ReadEndpointVolumeInto(audio, devVols, Flow.Capture, AudioService.SystemDefaultInputDeviceId);
            foreach (var ep in ins)
                ReadEndpointVolumeInto(audio, devVols, Flow.Capture, ep.Id);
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
                outs = audio.RenderDevicesWithPhone(liveSelected, windows: winRender, includePhoneCurrent: true);
        }

        var volumes = audio.PrepareViewVolumes(apps);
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
        AudioAppInfo? first = null;
        bool tied = false;
        foreach (var app in apps)
        {
            if (app.AudioGroupId != null) continue;
            int order = first == null ? -1 : CompareApps(app, first, config);
            if (order == 0) tied = true;
            if (order >= 0) continue;
            first = app;
            tied = false;
        }
        // Group nodes are inserted in configured order. For equivalent app keys
        // preserve the original List.Sort tie behavior, including external sources.
        if (!tied) return first ?? apps[0];
        var preview = new List<AudioAppInfo>(apps);
        Sort(preview, config, groups);
        return preview.First(a => a.AudioGroupId == null);
    }

    internal static void Sort(List<AudioAppInfo> apps, AppConfig config, AudioGroup[] groups)
    {
        if (apps.Count < 2) return;
        apps.Sort((a, b) => a.AudioGroupId != null || b.AudioGroupId != null
            ? a.AudioGroupId == null ? 1 : b.AudioGroupId == null ? -1 :
                Array.FindIndex(groups, g => g.Id == a.AudioGroupId).CompareTo(Array.FindIndex(groups, g => g.Id == b.AudioGroupId))
            : CompareApps(a, b, config));
    }

    // Ignore transient session state so rows never jump during playback pauses.
    private static int CompareApps(AudioAppInfo a, AudioAppInfo b, AppConfig config)
    {
        int extCmp = a.IsExternal.CompareTo(b.IsExternal);
        if (extCmp != 0) return extCmp;
        int nameCmp = StringComparer.CurrentCultureIgnoreCase.Compare(AppDisplayName.Get(a, config), AppDisplayName.Get(b, config));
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
