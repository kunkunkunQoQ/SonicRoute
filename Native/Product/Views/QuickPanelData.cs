using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Graphics;
using SonicRoute.Native.Ui;

namespace SonicRoute.Native.Product.Views;

internal sealed class PanelAppRow
{
    public required AudioAppInfo App;
    public PanelAppRow[]? Children;
    public AudioGroup? MemberOf;
    public required string Identity;
    public required string HitKey;
    public string? Initial;
    private string? _row, _mute, _expand, _slider;
    public string RowId => _row ??= "qp.row:" + HitKey;
    public string MuteId => _mute ??= "qp.appmute:" + HitKey;
    public string ExpandId => _expand ??= "qp.expand:" + HitKey;
    public string SliderId => _slider ??= "qp.appslider:" + HitKey;
    public int Pid;
    public bool IsExternal;
    public string DisplayName = "";
    public int Volume = 100;
    public bool Muted;
    public bool Available = true;
    public bool CanMeasurePeak => Available && !Muted;
    public float Peak;
    public float PaintedPeak;
    public bool PeakVisible;
#if SONICROUTE_PHONE
    public bool ExternalPeakTarget;
    public long PeakFrame;
    public float FramePeak;
#endif
    public bool Expanded;
    public string NativeOutputId = AudioService.SystemDefaultDeviceId;
    public Endpoint[] OutputDevices = [];
    public required HashSet<string> SelectedOutputs;
    public string? OutputAnchor;
    public string NativeInputId = AudioService.SystemDefaultInputDeviceId;
    public string? CachedOutputLabel;
#if SONICROUTE_PHONE
    public byte[]? ExternalIconBgra;
    public int ExtIconW, ExtIconH, ExtIconVer;
#endif
}

internal static class QuickPanelData
{
    private static readonly StringComparer IdCmp = StringComparer.OrdinalIgnoreCase;

    internal static void IndexPreviousRows(List<PanelAppRow> rows,
        Dictionary<string, (PanelAppRow Row, float Peak)> index)
    {
        index.Clear();
        // Multiple sources may share a preference identity. Preserve the original
        // first match for pending edits and last positive peak for smoothing.
        foreach (var row in rows)
        {
            if (!index.TryAdd(row.Identity, (row, row.Peak > 0f ? row.Peak : 0f)) && row.Peak > 0f)
                index[row.Identity] = (index[row.Identity].Row, row.Peak);
        }
    }

    internal static (Endpoint[] Render, Endpoint[] Capture, string? DefaultId,
        int Volume, bool Muted, Dictionary<string, bool> CaptureMuted, List<PanelAppRow> Rows)
        Read(ProductAudio audio, AppConfig config, bool firstPage, bool needOutputName, bool includeInputs,
            string? expandedId, string? panelOutputSnapshot)
    {
        Endpoint[] render = [];
        Endpoint[] allRenderWithPhone = [];
        Endpoint[] capture = [];
        string? defId = null;
        int masterVol = 100;
        bool masterMute = false;
        var nextCaptureMuted = new Dictionary<string, bool>(IdCmp);
        var newRows = new List<PanelAppRow>();

        try
        {
            var read = new ProductAudio.AppRead(config);
            var apps = audio.Apps(refresh: false, includeOfflineExternal: true, read: read);
            if (firstPage) NativeAppIconService.Prefetch(config, apps, panel: true);
            render = read.Devices(Flow.Render);
            var outputs = audio.ViewOutputs(render);
            allRenderWithPhone = outputs.For(null);
            defId = render.Length > 0 ? ProductAudio.DefaultId(Flow.Render) : null;
            string? validPanelId = panelOutputSnapshot != null && render.Any(d => IdCmp.Equals(d.Id, panelOutputSnapshot))
                ? panelOutputSnapshot : defId;
            string? targetEndpoint = config.PanelChangeSystemDefault ? defId : validPanelId;
            try
            {
                var mv = audio.Volume(Flow.Render, targetEndpoint, 0);
                masterVol = mv.Percent;
                masterMute = mv.Muted;
            }
            catch { }

            // Live capture mute state always synced to match WPF QuickPanelModernWindow
            try
            {
                capture = read.Devices(Flow.Capture);
                foreach (var d in capture)
                    nextCaptureMuted[d.Id] = audio.Volume(Flow.Capture, d.Id).Muted;
            }
            catch { }

            var volumes = audio.PrepareViewVolumes(apps, read, config);
            foreach (var app in apps)
            {
                if (!app.IsExternal && !ProductAudio.IsLocalQuickPanelApp(app, config))
                    continue;
#if SONICROUTE_PHONE
                if (app.IsExternal && !PluginHost.IsSource(app) && audio.ExternalAudio?.IsQuickPanelSourceVisible(app, config) != true)
                    continue;
#endif

                int pid = checked((int)app.ProcessId);
                string label = ProductAudio.QuickPanelLabel(app, config);

                int vol = 0;
                bool muted = false;
                bool avail = !app.IsExternalOffline;
                try
                {
                    var vs = volumes.Read(app);
                    if (vs.Percent < 0)
                    {
                        avail = false;
                        vol = 0;
                    }
                    else
                    {
                        vol = vs.Percent;
                        muted = vs.Muted;
                    }
                }
                catch
                {
                    avail = false;
                    vol = 0;
                }

                string identity = app.Identity;
                bool expanded = string.Equals(expandedId, identity, StringComparison.Ordinal);
                string nativeOut = AudioService.SystemDefaultDeviceId;
                HashSet<string> selectedOuts = new(IdCmp);
                string nativeIn = AudioService.SystemDefaultInputDeviceId;

                if (expanded || needOutputName)
                {
                    try
                    {
                        var selection = audio.ReadPlaybackSelection(app);
                        nativeOut = selection.DisplayPrimary;
                        selectedOuts.UnionWith(selection.Outputs);
                    }
                    catch { }
                }
                if (selectedOuts.Count == 0) selectedOuts.Add(nativeOut);

                if (expanded && includeInputs && !app.IsExternal)
                {
                    try
                    {
                        string? persistedIn = audio.ReadRoute(app, Flow.Capture);
                        nativeIn = string.IsNullOrWhiteSpace(persistedIn) || AudioService.IsSystemDefault(persistedIn)
                            ? AudioService.SystemDefaultInputDeviceId
                            : AudioPolicyConfig.UnpackDeviceId(persistedIn);
                    }
                    catch { }
                }

                var outputDevices = app.IsExternal ? outputs.For(app) : allRenderWithPhone;
                string? outLabel = needOutputName ? ResolveDeviceDisplayName(audio, config, outputDevices, nativeOut) : null;

                newRows.Add(new PanelAppRow
                {
                    App = app,
                    Identity = identity,
                    HitKey = Uri.EscapeDataString(app.ExternalSourceId ?? identity),
                    Pid = pid,
                    IsExternal = app.IsExternal,
                    DisplayName = label,
                    Volume = vol,
                    Muted = muted,
                    Available = avail,
                    Expanded = expanded,
                    NativeOutputId = nativeOut,
                    OutputDevices = outputDevices,
                    SelectedOutputs = selectedOuts,
                    NativeInputId = nativeIn,
                    CachedOutputLabel = outLabel,
                });
            }
            ProjectGroups(audio, config, newRows, allRenderWithPhone);
        }
        catch { }

        return (render, capture, defId, masterVol, masterMute, nextCaptureMuted, newRows);
    }

    private static void ProjectGroups(ProductAudio audio, AppConfig config, List<PanelAppRow> rows, Endpoint[] devices)
    {
        var groups = audio.Groups;
        var snapshot = groups.All;
        if (snapshot.Length == 0) return;
        var byGroup = new Dictionary<string, List<PanelAppRow>>();
        var ungrouped = new List<PanelAppRow>();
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
            string identity = node.Identity;
            var primary = AudioGroups.Runtime(group.Output) ?? group.Output ?? AudioService.SystemDefaultDeviceId;
            rows.Add(new PanelAppRow
            {
                App = node, Identity = identity, HitKey = Uri.EscapeDataString(identity),
                DisplayName = group.Name, Volume = group.Volume, Muted = group.Muted,
                NativeOutputId = primary, OutputDevices = devices, SelectedOutputs = AudioGroups.OutputSet(group).ToHashSet(IdCmp),
                NativeInputId = group.Input ?? AudioService.SystemDefaultInputDeviceId,
                CachedOutputLabel = ResolveDeviceDisplayName(audio, config, devices, primary),
                Children = children.ToArray()
            });
            if (!group.HideMembers) rows.AddRange(children);
        }
        rows.AddRange(ungrouped);
    }

    internal static string ResolveDeviceDisplayName(ProductAudio audio, AppConfig config, Endpoint[] devices, string? deviceId)
    {
        if (string.IsNullOrEmpty(deviceId) || AudioService.IsSystemDefault(deviceId))
            return L10n.T("Dev.SystemDefaultOut");
        if (audio.Groups.Target(deviceId) is { } group) return audio.Groups.Label(group);
        if (config.DeviceNames.TryGetValue(deviceId, out string? custom) && !string.IsNullOrWhiteSpace(custom))
            return custom;
        var found = devices.FirstOrDefault(d => IdCmp.Equals(d.Id, deviceId));
        return found?.Name ?? L10n.T("Dev.Unknown");
    }
}
