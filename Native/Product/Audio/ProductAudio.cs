using System.Globalization;
using System.Runtime.InteropServices;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed record VolumeState(int Percent, bool Muted, int Count)
{
    internal int Maximum { get; init; } = 100;
}
internal sealed record AppSession(uint Pid, string? Process, string Label, bool Active);

internal sealed partial class ProductAudio : IDisposable
{
    private readonly ProductRouting _routing;
    internal ProductAudio() : this(new ProductRouting()) { }
    internal ProductAudio(ProductRouting routing) => _routing = routing;

    private readonly object _catalogGate = new();
    private readonly VolumeGroupCache _volumeGate = new();
    private IReadOnlyCollection<AudioAppInfo>? _apps;
    private AudioAppInfo[] _lastApps = [];
    private bool _appsSorted;
    private long _appsAt, _appsStartedUtc, _appsDevices, _appsSessions;
    private bool _disposed;
    private static readonly Guid Context = new("2CF052AA-46C6-4158-AEF3-C279D17FBC22");
    internal static Guid EventContext => Context;
    internal event Action? AudioChanged, GroupScalarsChanged;
    internal void NotifyGroupScalars() => GroupScalarsChanged?.Invoke();
    internal void PublishVolumeUpdates(List<VolumeUpdate> updates)
    {
        if (updates.Count == 0) return;
        if (updates.Exists(static update => update.Kind == VolumeTargetKind.App))
            Interlocked.Increment(ref _volumeRevision);
        VolumeChanged?.Invoke(updates);
    }
    internal void PublishVolumeUpdate(VolumeUpdate update)
    {
        if (update.Kind == VolumeTargetKind.App) Interlocked.Increment(ref _volumeRevision);
        VolumeChanged?.Invoke([update]);
    }
    internal void PublishExternalSessionVolume(VolumeUpdate update)
    {
        if (update.Kind == VolumeTargetKind.App && update.Flow == Flow.Render
            && update.Identity is { } id && id.StartsWith("windows:", StringComparison.Ordinal)
            && int.TryParse(id.AsSpan(8), out int pid)
            && Groups?.ControlsPlayback(pid) == true)
            return;
        PublishVolumeUpdate(update);
    }
#if SONICROUTE_PHONE
    internal ExternalAudioBridge? ExternalAudio
    {
        get => _routing.ExternalAudio;
        set => _routing.ExternalAudio = value;
    }
#endif
    internal AppConfig Config => _config ?? ConfigService.Load();
    internal AudioAppInfo[] CachedApps() => Volatile.Read(ref _lastApps);
    internal AudioGroups Groups { get; private set; } = null!;
    internal void Start(bool resident, AppConfig config, IMainThread owner)
    {
        _config = config;
        Groups = PcRoutingApi.Groups = new AudioGroups(this, config, owner);
        Groups.Start();
        if (resident) _routing.Start();
    }
    internal void NotifyAudioChanged() => AudioChanged?.Invoke();
    internal void InvalidateAppsCache()
    {
        lock (_catalogGate)
        {
            _apps = null;
            _appsAt = 0;
            Interlocked.Increment(ref _volumeRevision);
        }
        PluginDisplay.AppsChanged();
    }
    internal void InvalidateVolumeCache()
    {
        Interlocked.Increment(ref _volumeRevision);
        using var apartment = new MtaScope();
        lock (_volumeGate) _volumeGate.Clear();
    }

    // Callers of this presentation API only read the returned endpoint array.
    internal static Endpoint[] Devices(Flow flow) => AudioTopologyService.Read(flow).Items;

    internal static Endpoint? DefaultEndpoint(Flow flow)
    {
        using var apartment = new MtaScope();
        using var devices = new Endpoints();
        try
        {
            using var endpoint = devices.Default(flow, Role.Console);
            string id = Endpoints.Id(endpoint);
            try { return new(id, Endpoints.ReadName(endpoint)); }
            catch (COMException) { return new(id, ""); }
        }
        catch (COMException error) when (error.HResult == unchecked((int)0x80070490)) { return null; }
    }

    internal static string DefaultId(Flow flow, Role role = Role.Console)
    {
        using var apartment = new MtaScope();
        using var devices = new Endpoints();
        using var endpoint = devices.Default(flow, role);
        return Endpoints.Id(endpoint);
    }

    internal bool SetDefault(Flow flow, string endpoint, Role? role = null)
    {
        string id = AudioPolicyConfig.UnpackDeviceId(endpoint);
        if (!Devices(flow).Any(e => Same(e.Id, id))) throw new ArgumentException("Unknown endpoint for requested flow.");
        using var apartment = new MtaScope();
        lock (_volumeGate)
        {
            if (role.HasValue) { Endpoints.SetDefault(id, role.Value); return true; }
            string console = DefaultId(flow, Role.Console);
            Endpoints.SetDefault(id, Role.Console);
            try { Endpoints.SetDefault(id, Role.Multimedia); }
            catch
            {
                if (Same(DefaultId(flow, Role.Console), id)) Endpoints.SetDefault(console, Role.Console);
                throw;
            }
        }
        return true;
    }

    internal List<AudioAppInfo> Apps() => Apps(refresh: false);

    internal List<AudioAppInfo> Apps(bool refresh)
        => Apps(refresh, includeOfflineExternal: false);

    internal List<AudioAppInfo> Apps(bool refresh, bool includeOfflineExternal = false, bool includeExternal = true,
        AppRead? read = null)
    {
        List<AudioAppInfo> list = new(LocalApps(refresh, sorted: true, read: read));
        if (!includeExternal) return list;
#if SONICROUTE_PHONE
        ExternalAudio?.AppendExternalApps(list, includeOfflineExternal);
#endif
        if (PluginHost.Current is { } host)
            foreach (var source in host.Sources) list.Add(source.App());
        if (!includeOfflineExternal) Volatile.Write(ref _lastApps, list.ToArray());
        return list;
    }

#if SONICROUTE_PHONE
    // External events also update picker labels, but must not force a Windows
    // session scan or extend the lifetime of the local catalog.
    internal List<AudioAppInfo> ExternalEventApps()
    {
        var previous = CachedApps();
        List<AudioAppInfo> list = new(previous.Length);
        foreach (var app in previous)
            if (!app.IsExternal) list.Add(app);
        ExternalAudio?.AppendExternalApps(list, includeOffline: false);
        foreach (var app in previous)
            if (PluginHost.IsSource(app)) list.Add(app);
        // A concurrent full refresh owns its newer Windows and plugin labels.
        Interlocked.CompareExchange(ref _lastApps, list.ToArray(), previous);
        return list;
    }
#endif

    // Explicit Windows routes do not depend on menu order or external cards. Keep the
    // complete local snapshot for the panel, including all flows, labels and icons.
    internal AudioAppInfo? FindLocalApp(int pid)
    {
        if (pid <= 0) return null;
        var identity = PlaybackAppIdentity.Read(pid);
        var entries = LocalApps(refresh: identity == null, sorted: false, created: identity?.Created ?? 0);
        var app = entries.FirstOrDefault(a => !a.IsExternal && a.ProcessId == (uint)pid);
        if (identity != null && PlaybackAppIdentity.Read(pid) != identity)
            throw new InvalidOperationException(L10n.T("Ov.NoOutputSession"));
        return app;
    }

    private IReadOnlyCollection<AudioAppInfo> LocalApps(bool refresh, bool sorted, long created = 0, AppRead? read = null)
    {
        var concurrent = read != null && !refresh ? Volatile.Read(ref _readingApps) : null;
        lock (_catalogGate)
        {
            long devices = DeviceNotificationHub.Revision;
            long sessions = AudioTopologyService.SessionRevision;
            // Do not serve an entry from a previous owner of a recently recycled PID.
            if (refresh || _apps == null || Environment.TickCount64 - _appsAt >= 1000 || created > _appsStartedUtc ||
                _appsDevices != devices || _appsSessions != sessions)
            {
                long started = DateTime.UtcNow.ToFileTimeUtc();
                IReadOnlyCollection<AudioAppInfo> discovered;
                bool complete;
                read?.Begin(this);
                if (read != null) Volatile.Write(ref _readingApps, read);
                try { discovered = DiscoverApps(sorted, read, out complete); }
                finally { if (read != null) Volatile.Write(ref _readingApps, null); }
                // A device or session may change between the two flows. A view can
                // show the partial list, but it cannot establish absence or prune.
                if (!complete || devices != DeviceNotificationHub.Revision || sessions != AudioTopologyService.SessionRevision)
                    return discovered;
                read?.Publish(discovered);
                _apps = discovered;
                _appsSorted = sorted;
                _appsDevices = devices;
                _appsSessions = sessions;
                _appsStartedUtc = started;
                _appsAt = Environment.TickCount64;
                var livePids = new HashSet<int>(_apps.Count);
                foreach (var app in _apps) if (app.ProcessId > 0) livePids.Add((int)app.ProcessId);
                foreach (int routePid in LocalAppOutputMirrors.ActiveRouteProcessIds()) livePids.Add(routePid);
                AudioDiagnostics.PruneInactiveProcesses(livePids);
            }
            else if (concurrent != null)
                read!.Join(this, concurrent, _apps);
            if (sorted && !_appsSorted)
            {
                _apps = AudioAppCatalog.InDisplayOrder(_apps);
                _appsSorted = true;
            }
            return _apps;
        }
    }

    private static IReadOnlyCollection<AudioAppInfo> DiscoverApps(bool sorted, AppRead? read, out bool complete)
    {
        var catalog = new AudioAppCatalog();
        using var apartment = new MtaScope();
        using var devices = new Endpoints();
        bool Walk(Flow flow)
        {
            var snapshot = AudioTopologyService.Read(flow, devices);
            read?.RecordDevices(flow, snapshot);
            return AudioTopologyService.VisitSessions(devices, snapshot, (pid, state, control) =>
            {
                if (state == 2 || pid == 0) return;
#if SONICROUTE_PHONE
                if (flow == Flow.Render && string.Equals(catalog.ProcessName(pid), "svchost", StringComparison.OrdinalIgnoreCase)
                    && BluetoothEndpoints.IsWindowsMonitor(control))
                {
                    // This PID may still have a visible capture session.
                    if (pid <= int.MaxValue) read?.Playback((int)pid, control, "svchost");
                    return;
                }
#endif
                var app = catalog.Add(pid, state == 1, NativeAppNames.SessionLabel(Endpoints.DisplayName(control)));
                if (app == null) return;
                if (flow == Flow.Render && pid <= int.MaxValue) read?.Playback((int)pid, control, app.ProcessName);
                if (string.IsNullOrWhiteSpace(app.AppIdentityKey) && pid <= int.MaxValue)
                    app.AppIdentityKey = PlaybackAppIdentity.Read((int)pid)?.Key;
                if (string.IsNullOrWhiteSpace(app.IconPath))
                {
                    string? iconPath = Endpoints.IconPath(control);
                    if (!string.IsNullOrWhiteSpace(iconPath)) app.IconPath = iconPath;
                }
            });
        }
        complete = Walk(Flow.Render) & Walk(Flow.Capture);
        return sorted ? catalog.Sorted(NativeAppNames.ExecutableLabel) : catalog.Entries(NativeAppNames.ExecutableLabel);
    }

    internal static bool IsLocalQuickPanelApp(AudioAppInfo app, AppConfig config) =>
        !app.IsExternal && (app.ProcessName == null || !config.HiddenPanelApps.Contains(app.ProcessName, StringComparer.OrdinalIgnoreCase));

    internal static string QuickPanelLabel(AudioAppInfo app, AppConfig config) =>
        AppDisplayName.Get(app, config);

    internal Endpoint[] RenderDevicesWithPhone(AudioAppInfo? app = null, Endpoint[]? windows = null, bool includePhoneCurrent = false) =>
        ViewOutputs(windows ?? Devices(Flow.Render)).For(app, includePhoneCurrent);

    private static Endpoint[] WithPluginOutputs(Endpoint[] windows) => PluginHost.Current?.Outputs(windows) ?? windows;

#if SONICROUTE_PHONE
    internal ExternalAudioBridge.OutputCatalog ViewOutputs(Endpoint[] windows) => new(ExternalAudio, WithPluginOutputs(windows));
#else
    internal readonly struct OutputCatalog(Endpoint[] devices)
    {
        internal Endpoint[] For(AudioAppInfo? menuTarget, bool includeCurrent = true) => devices;
    }
    internal OutputCatalog ViewOutputs(Endpoint[] windows) => new(WithPluginOutputs(windows));
#endif

    // Only app playback pickers use this list. Device enumeration, system defaults,
    // input routing and group output pickers stay physical.
    internal Endpoint[] AppOutputChoices(AudioAppInfo? app, Endpoint[] devices)
    {
        var targets = Groups.TargetsFor(app);
        return targets.Length == 0 ? devices : [.. devices, .. targets.Select(g => new Endpoint(g.Target, Groups.Label(g)))];
    }

    internal static bool VisitAll(Endpoints devices, Flow flow, Action<uint,uint,Com> visit)
        => AudioTopologyService.VisitSessions(devices, flow, visit);

    internal string? ReadRoute(int pid, Flow flow) =>
        flow == Flow.Render && Groups is { Any: true } && Groups.For(new AudioAppInfo { ProcessId = (uint)pid }) is { } g
            ? g.Target : ReadDeviceRoute(pid, flow);

    internal string? ReadDeviceRoute(int pid, Flow flow) => flow == Flow.Render
        ? _routing.ReadPlaybackRoute(pid, includeSelection: false, out _)
        : PcRoutingApi.GetPersistedEndpoint(pid, (EDataFlow)flow);

    internal HashSet<string> ReadPlaybackSelection(int pid, out string? primary)
    {
        if (Groups is { Any: true } && Groups.TryAppOutputs(new AudioAppInfo { ProcessId = (uint)pid }, out var logical))
        {
            primary = logical[0];
            return logical.ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        primary = _routing.ReadPlaybackRoute(pid, includeSelection: true, out var selected);
        return selected!;
    }

    internal string? ReadRoute(AudioAppInfo app, Flow flow)
    {
        if (app.AudioGroupId is { } id && Groups.Find(id) is { } group)
            return flow == Flow.Render ? AudioGroups.Runtime(group.Output) ?? group.Output : group.Input;
        if (flow == Flow.Render && Groups?.For(app) is { } target) return target.Target;
        if (flow == Flow.Capture && Groups?.SharedMic(app) is { } mic) return mic.Target;
        if (!app.IsExternal) return ReadDeviceRoute(checked((int)app.ProcessId), flow);
        if (PluginHost.IsSource(app)) return flow == Flow.Render ? PluginHost.Find(app)?.Outputs.FirstOrDefault() : null;
#if SONICROUTE_PHONE
        if (flow == Flow.Render && ExternalAudio != null)
            return ExternalAudio.GetExternalOutputs(app).FirstOrDefault();
#endif
        return null;
    }

    internal readonly record struct PlaybackSelection(string? Primary, string[] Outputs)
    {
        internal string DisplayPrimary => string.IsNullOrWhiteSpace(Primary) || AudioService.IsSystemDefault(Primary)
            ? AudioService.SystemDefaultDeviceId : AudioPolicyConfig.UnpackDeviceId(Primary);
    }

    internal string[] GetSelectedOutputs(AudioAppInfo app) => ReadPlaybackSelection(app).Outputs;

    internal PlaybackSelection ReadPlaybackSelection(AudioAppInfo app)
    {
        if (app.AudioGroupId is { } id && Groups.Find(id) is { } group)
        {
            var outputs = AudioGroups.OutputSet(group);
            return new(group.Output == null ? null : outputs[0], outputs);
        }
        if (Groups != null && Groups.TryAppOutputs(app, out var logical)) return new(logical[0], logical);
        if (!app.IsExternal)
        {
            // Mirror sinks may precede the primary in the set. Keep the policy result
            // from the same read instead of inferring it from enumeration order.
            var primary = _routing.ReadPlaybackRoute(checked((int)app.ProcessId), true, out var selected);
            return new(primary, selected!.ToArray());
        }
#if SONICROUTE_PHONE
        if (!PluginHost.IsSource(app) && ExternalAudio is { } bridge)
        {
            var outputs = bridge.GetExternalOutputs(app);
            return new(outputs.FirstOrDefault(), outputs);
        }
#endif
        var plugin = PluginHost.Find(app)?.Outputs;
        return new(plugin?.FirstOrDefault(), plugin ?? [AudioService.SystemDefaultDeviceId]);
    }

    internal static bool SupportsMirrorVolumeLimit(AudioAppInfo app, string sinkId)
    {
        if (app.IsExternalOffline || string.IsNullOrWhiteSpace(sinkId)) return false;
        if (app.AudioGroupId != null || PluginHost.IsSource(app)) return true;
        if (!app.IsExternal)
            return app.ProcessId is > 0 and <= int.MaxValue && LocalAppOutputMirrors.HasSink((int)app.ProcessId, sinkId);
#if SONICROUTE_PHONE
        return !Same(sinkId, SonicRoute.AndroidAudio.AndroidAudioSession.SourcePhoneOutputId)
            && PcRoutingApi.Phones?.FindSession(app.ExternalSourceId) is SonicRoute.AndroidAudio.IMultiOutputAudioSession;
#else
        return false;
#endif
    }

    internal MirrorGainState GetMirrorGain(AudioAppInfo app, string sinkId)
    {
        if (AudioGroup.IsTarget(sinkId)) return MirrorGainState.Default;
        if (app.AudioGroupId != null || Groups?.Member(app) != null)
        {
            if (AudioGroups.StableOutput(sinkId) is not { } id) return MirrorGainState.Default;
            var outputs = app.AudioGroupId != null ? Groups.Find(app.AudioGroupId)?.Forwards : Groups.Member(app)?.Forwards;
            return outputs?.FirstOrDefault(f => Same(f.Id, id))?.Gain ?? MirrorGainState.Default;
        }
        if (PluginHost.IsSource(app)) return PluginHost.Find(app)?.Gain(sinkId) ?? MirrorGainState.Default;
        if (string.IsNullOrWhiteSpace(sinkId)) return MirrorGainState.Default;
        if (!app.IsExternal && app.ProcessId is > 0 and <= int.MaxValue)
            return LocalAppOutputMirrors.GetSinkGain((int)app.ProcessId, sinkId);
#if SONICROUTE_PHONE
        if (app.IsExternal && ExternalAudio is { } bridge) return bridge.GetMirrorGain(app, sinkId);
#endif
        return MirrorGainState.Default;
    }

    internal MirrorGainState SetMirrorGain(AudioAppInfo app, string sinkId, int? volumePercent = null, bool? muted = null,
        bool toggleMute = false, int? maximumVolumePercent = null, bool persist = true, VolumeDrag? drag = null)
    {
        bool write = volumePercent.HasValue || muted.HasValue || toggleMute || maximumVolumePercent.HasValue;
        if (maximumVolumePercent == null && AppLinks(app) is { } selection &&
            AudioGroups.StableOutput(sinkId) is { } stable && selection.Contains(stable, StringComparer.OrdinalIgnoreCase))
        {
            var result = LinkedApp(app, selection, stable, volumePercent, muted, 0, toggleMute, drag);
            return new(result.Percent, result.Muted, result.Maximum);
        }
        var applied = WriteMirror(app, sinkId, volumePercent, muted, toggleMute, maximumVolumePercent, persist, drag);
        if (write && !string.IsNullOrWhiteSpace(sinkId))
            PublishVolumeUpdate(VolumeUpdate.Forward(app.Identity, sinkId,
                new(applied.VolumePercent, applied.Muted, 1) { Maximum = applied.MaximumVolumePercent }));
        return applied;
    }

    private MirrorGainState WriteMirror(AudioAppInfo app, string sinkId, int? volumePercent, bool? muted,
        bool toggleMute, int? maximumVolumePercent, bool persist, VolumeDrag? drag = null)
    {
        if (Groups?.For(app) != null)
            return Groups.ChangeGain(app, sinkId, volumePercent, muted, toggleMute, maximumVolumePercent)
                ?? throw new InvalidOperationException(L10n.T("Ov.CurrentUnavailable"));
        if (string.IsNullOrWhiteSpace(sinkId)) return MirrorGainState.Default;
        if (!app.IsExternal && app.ProcessId is > 0 and <= int.MaxValue)
            return LocalAppOutputMirrors.SetSinkGain((int)app.ProcessId, sinkId, volumePercent, muted, toggleMute,
                maximumVolumePercent, persist, drag);
#if SONICROUTE_PHONE
        if (!PluginHost.IsSource(app) && app is { IsExternal: true, IsExternalOffline: false } && ExternalAudio is { } bridge)
            return bridge.SetMirrorGain(app, sinkId, volumePercent, muted, toggleMute, maximumVolumePercent, persist, drag);
#endif
        return PluginHost.Find(app)?.SetGain(sinkId, volumePercent, muted, toggleMute, maximumVolumePercent) ?? MirrorGainState.Default;
    }

    internal bool SetRoute(int pid, Flow flow, string? endpoint)
    {
        if (flow == Flow.Capture && Groups is { Any: true } && AudioGroups.Key(pid) is { } key &&
            Groups.SelectInput(key, endpoint ?? Core.AudioService.SystemDefaultInputDeviceId))
        {
            Groups.Completion.GetAwaiter().GetResult();
            string? requested = AudioGroup.IsTarget(endpoint) ? Groups.Target(endpoint)?.Input : endpoint;
            if (AudioGroup.IsTarget(endpoint) && requested == null) return false;
            if (AudioService.IsSystemDefault(requested)) requested = null;
            return string.IsNullOrEmpty(Groups.Error(key, AudioGroups.Check.Recording)) &&
                string.Equals(ReadDeviceRoute(pid, flow), requested, StringComparison.OrdinalIgnoreCase);
        }
        if (AudioGroup.IsTarget(endpoint)) return false;
        var result = PcRoutingApi.ApplyEndpoint(pid, (EDataFlow)flow, endpoint);
        if (!result.Success) throw new COMException(result.Message, result.HResult);
        NotifyAudioChanged();
        return true;
    }

    internal Task<ControlReply> SelectOutputAsync(int pid, string target)
        => _routing.SelectOutputAsync(pid, target);

    internal Task<ControlReply> SetExternalOutputsAsync(AudioAppInfo app, string[] outputs, string? preferred = null)
    {
        if (PluginHost.Find(app) is { } source)
            return source.SelectAsync(app, Groups, outputs, preferred ?? outputs.FirstOrDefault() ?? AudioService.SystemDefaultDeviceId);
#if SONICROUTE_PHONE
        if (!PluginHost.IsSource(app) && ExternalAudio != null)
            return ExternalAudio.SetExternalOutputsAsync(app, outputs, preferred);
#endif
        return Task.FromResult(new ControlReply("error: external_unavailable"));
    }

    internal bool ResetRoutes()
    {
        using var apartment = new MtaScope();
        using var reset = RouteCoordinator.TryBeginReset();
        if (reset == null || !AppPlaybackRestore.ClearAsync().GetAwaiter().GetResult()) return false;
#if SONICROUTE_PHONE
        ExternalAudio?.StopAllPcToPhone(restorePreviousEndpoint: true);
#endif
        LocalAppOutputMirrors.ClearAllAsync().GetAwaiter().GetResult();
        using var policy = new Policy();
        try
        {
            policy.ClearAll();
            InvalidateAppsCache();
            NotifyAudioChanged();
            return true;
        }
        catch (COMException)
        {
            var pids = Apps().Where(a => !a.IsExternal && a.ProcessId > 0).Select(app => (int)app.ProcessId).ToHashSet();
            foreach (var process in System.Diagnostics.Process.GetProcesses())
                using (process) if (process.Id > 0) pids.Add(process.Id);

            foreach (int pid in pids)
                foreach (Flow flow in new[] { Flow.Render, Flow.Capture })
                    PcRoutingApi.ApplyEndpoint(pid, (EDataFlow)flow, null);
            InvalidateAppsCache();
            NotifyAudioChanged();
            // A per-process fallback cannot confirm routes of applications that have exited.
            return false;
        }
    }

    internal VolumeState Volume(AudioAppInfo app, int? level = null, bool? mute = null, int delta = 0,
        bool toggle = false, VolumeDrag? drag = null)
    {
        bool write = level.HasValue || mute.HasValue || delta != 0 || toggle;
        if (write && AppLinks(app) is { } selection)
            return LinkedApp(app, selection, null, level, mute, delta, toggle, drag);
        var result = Primary(app, level, mute, delta, toggle);
        if (write && result.Count > 0)
            PublishVolumeUpdate(VolumeUpdate.App(app.Identity, result));
        return result;
    }

    private VolumeState Primary(AudioAppInfo app, int? level = null, bool? mute = null, int delta = 0, bool toggle = false, VolumeState? known = null)
    {
        if (app.AudioGroupId is { } id) return Groups.LevelCore(id, level, mute, delta, toggle);
        if (PluginHost.IsSource(app)) return PluginHost.Find(app)?.Volume(level, mute, delta, toggle) ?? new(0, true, 0);
#if SONICROUTE_PHONE
        if (app.IsExternal)
        {
            if (ExternalAudio == null) throw new InvalidOperationException("No active external audio session.");
            if (level == null && !mute.HasValue && delta == 0 && !toggle)
                return ExternalAudio.ReadExternalVolume(app);
            return ExternalAudio.SetExternalVolume(app.ExternalSourceId, level, mute, delta, toggle, notify: false);
        }
#endif
        return VolumeCore(Flow.Render, null, checked((int)app.ProcessId), level, mute, delta, toggle, out _, known);
    }

    internal VolumeState Volume(Flow flow, string? endpoint, int pid = 0, int? level = null,
        bool? mute = null, int delta = 0, bool toggle = false, VolumeDrag? drag = null)
    {
        bool write = level.HasValue || mute.HasValue || delta != 0 || toggle;
        if (flow == Flow.Render && pid == 0 && PluginHost.IsSink(endpoint))
        {
            if (PluginHost.Current is { } plugins)
                foreach (var slot in plugins.Slots)
                    if (slot.Online && slot.Levels.TryGetValue(endpoint!, out var output))
                    {
                        var sinkResult = output.Volume(level, mute, delta, toggle);
                        if (write) PublishVolumeUpdate(VolumeUpdate.Endpoint(Flow.Render, endpoint!, sinkResult));
                        return sinkResult;
                    }
            throw new IOException(L10n.T("Ov.CurrentUnavailable"));
        }
        if (flow == Flow.Render && _config?.PlaybackVolumeLinks is { } links && write)
        {
            if (pid > 0 && HasAppLinks) return Volume(new AudioAppInfo { ProcessId = (uint)pid }, level, mute, delta, toggle, drag);
            if (pid == 0 && links.GetValueOrDefault(SystemScope) is { Length: > 1 } selection)
                return LinkedEndpoints(selection, endpoint, level, mute, delta, toggle, drag);
        }
        var result = VolumeCore(flow, endpoint, pid, level, mute, delta, toggle, out string? resolvedEndpoint);
        if (write && result.Count > 0)
        {
            if (pid > 0) PublishVolumeUpdate(VolumeUpdate.App("windows:" + pid, result, flow));
            else if (!string.IsNullOrEmpty(resolvedEndpoint)) PublishVolumeUpdate(VolumeUpdate.Endpoint(flow, resolvedEndpoint, result));
        }
        return result;
    }

    private VolumeState VolumeCore(Flow flow, string? endpoint, int pid, int? level, bool? mute, int delta, bool toggle,
        out string? resolvedEndpoint, VolumeState? known = null)
    {
        resolvedEndpoint = null;
        if (pid < 0) throw new ArgumentOutOfRangeException(nameof(pid));
        using var apartment = new MtaScope();
        if (pid > 0 && Groups != null && Groups.TryVolume(pid, flow, level, mute, delta, toggle, out var groupVolume))
            return groupVolume;
        lock (_volumeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (pid == 0)
            {
                using var devices = new Endpoints();
                string? explicitId = string.IsNullOrEmpty(endpoint) || Core.AudioService.IsSystemDefault(endpoint)
                    ? null : AudioPolicyConfig.UnpackDeviceId(endpoint);
                using var device = explicitId == null ? devices.Default(flow, Role.Console) : devices.Open(explicitId);
                resolvedEndpoint = explicitId ?? Endpoints.Id(device);
                using var volume = Endpoints.Activate(device, Endpoints.VolumeInterface);
                return Change([volume], true, level, mute, delta, toggle);
            }
            var group = GetGroup(pid, flow);
            try { return Change(group.Sources, false, level, mute, delta, toggle, known); }
            catch (COMException)
            {
                // Retry discovery/read without repeating an already applied relative change.
                _volumeGate.Remove(pid, flow);
                throw;
            }
        }
    }

    private static VolumeState Change(IReadOnlyList<Com> sources, bool endpoint, int? level, bool? mute, int delta, bool toggle, VolumeState? known = null)
    {
        if (sources.Count == 0) throw new InvalidOperationException("No active session for this process and flow.");
        var first = sources[0];
        var before = known == null ? Endpoints.ReadVolume(first, endpoint) : (Level: known.Percent / 100f, known.Muted);
        int percent = known?.Percent ?? (int)Math.Round(before.Level * 100);
        if (level == null && !mute.HasValue && delta == 0 && !toggle) return new(percent, before.Muted, sources.Count);
        float requested = Math.Clamp(level ?? percent + delta, 0, 100) / 100f;
        int applied = 0;
        foreach (var source in sources)
        {
            try
            {
                if (level.HasValue || delta != 0) Endpoints.SetVolume(source, endpoint, requested, Context);
                if (mute.HasValue || toggle) Endpoints.SetMute(source, endpoint, mute ?? !before.Muted, Context);
                applied++;
            }
            catch (COMException) when (!endpoint && sources.Count > 1) { }
        }
        if (applied == 0) throw new InvalidOperationException("Every volume write failed.");
        var actual = Endpoints.ReadVolume(first, endpoint);
        return new((int)Math.Round(actual.Level * 100), actual.Muted, applied);
    }

    private VolumeGroup GetGroup(int pid, Flow flow)
    {
        if (_volumeGate.Find(pid, flow) is { IsFresh: true } existing) return existing;
        _volumeGate.Remove(pid, flow);
        var group = new VolumeGroup(pid);
        try
        {
            using var devices = new Endpoints();
            group.Complete = VisitAll(devices, flow, (p, state, control) =>
            {
                if (p == pid && state != 2) group.Sources.Add(control.Query(Endpoints.SimpleVolume));
            });
        }
        catch { group.Dispose(); throw; }
        _volumeGate.Add(group, flow);
        return group;
    }

    internal static Endpoint[] CheckedMicrophones(Endpoint[] devices, bool complete)
    {
        if (!complete) throw new InvalidOperationException("Incomplete capture endpoint enumeration.");
        return devices;
    }

    internal static Endpoint[] Microphones()
    {
        var snapshot = AudioTopologyService.Read(Flow.Capture, force: true);
        return CheckedMicrophones(snapshot.Items, snapshot.Current);
    }

    internal bool GlobalMicMute(bool? set) => GlobalMicMute(set, out _);

    internal bool GlobalMicMute(bool? set, out int verifiedCount)
    {
        bool target;
        List<VolumeUpdate> updates = [];
        try
        {
            lock (_volumeGate)
            {
                var devices = Microphones();
                if (devices.Length == 0) throw new InvalidOperationException("No capture endpoints.");
                target = set ?? !devices.All(d => VolumeCore(Flow.Capture, d.Id, 0, null, null, 0, false, out _).Muted);
                Exception? failure = null;
                foreach (var d in devices)
                {
                    try
                    {
                        var applied = VolumeCore(Flow.Capture, d.Id, 0, null, target, 0, false, out string? resolved);
                        updates.Add(VolumeUpdate.Endpoint(Flow.Capture, resolved ?? d.Id, applied));
                    }
                    catch (Exception error) { failure ??= error; }
                }
                if (failure != null) throw new InvalidOperationException("One or more microphone writes failed.", failure);
                var final = Microphones();
                if (final.Length != devices.Length || devices.Any(d => !final.Any(f => Same(f.Id, d.Id))) ||
                    !final.All(d => VolumeCore(Flow.Capture, d.Id, 0, null, null, 0, false, out _).Muted == target))
                    throw new InvalidOperationException("Microphone state changed during operation.");
                verifiedCount = final.Length;
            }
        }
        finally
        {
            PublishVolumeUpdates(updates);
        }
        if (PluginUi.Active) PluginUi.Publish("mic.mute", target ? "true" : "false", data: new(Muted: target));
        return target;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        StopRoutes();
        ReleaseResources();
    }

    internal void StopRoutes()
    {
        ShutdownStep.Run("Routing", _routing.StopRequests);
        ShutdownStep.Run("Groups", () => Groups?.Dispose());
        if (ReferenceEquals(PcRoutingApi.Groups, Groups)) PcRoutingApi.Groups = null;
        _routing.Dispose();
    }

    internal void ReleaseResources()
    {
        ShutdownStep.Run("Observation", StopObservation);
        using var apt = new MtaScope();
        lock (_volumeGate)
        {
            _disposed = true;
            _volumeGate.Clear();
        }
    }
}
