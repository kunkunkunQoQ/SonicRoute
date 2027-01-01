using System.Globalization;
using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed partial class ApplicationHost
{
    private readonly record struct EndpointVolumeKey(Flow Flow, string Id)
    {
        public bool Equals(EndpointVolumeKey other) => Flow == other.Flow && string.Equals(Id, other.Id, StringComparison.OrdinalIgnoreCase);
        public override int GetHashCode() => HashCode.Combine(Flow, StringComparer.OrdinalIgnoreCase.GetHashCode(Id));
    }

    private readonly ProductAudio _audio = new();
    private ViewRouteWrites? _viewRoutes;
    internal ViewRouteWrites ViewRoutes => _viewRoutes ??= new(_audio);
    internal ProductCurrentApp CurrentApp { get; private set; } = null!;
    private ProductAutomation _automation = null!;
    internal ProductAutomation? Automation => _automation;
    private CoalescedVolumeWriter<string> _groupVolumeWriter = null!;
    private CoalescedVolumeWriter _volumeWriter = null!;
    private CoalescedVolumeWriter<EndpointVolumeKey> _endpointVolumeWriter = null!;
    private VisibleEndpointWatcher? _endpointWatcher;
    private readonly object _deviceRefreshGate = new();
    private Task _deviceRefresh = Task.CompletedTask;
    private bool _deviceRefreshRunning, _deviceRefreshPending;
#if SONICROUTE_PHONE
    private CoalescedVolumeWriter<string> _externalVolumeWriter = null!;
#endif
    private bool _resident;

    private void StartServices(bool resident)
    {
        _resident = resident;
        CurrentApp = new(_audio, this, _feedback);
        _automation = new(this, _window, _config, _feedback, _audio);
        _volumeWriter = new(TryPost, ScheduleOnce, (pid, percent) =>
        {
            var state = _audio.Volume(Flow.Render, null, pid, level: percent);
            return (state.Count > 0, state.Percent);
        });
        _endpointVolumeWriter = new(PostContinuation, ScheduleOnce, (key, percent) =>
        {
            var actual = _audio.Volume(key.Flow, key.Id, level: percent);
            return (actual.Count > 0, actual.Percent);
        });
        _groupVolumeWriter = new(PostContinuation, ScheduleOnce, (id, percent) =>
        {
            var group = _audio.Groups;
            if (group.Find(id) == null) return (false, -1);
            var state = group.Level(id, percent);
            return (true, state.Percent);
        });
        _audio.VolumeChanged += PostVolumeUpdate;
        _audio.GroupScalarsChanged += NotifyGroupScalars;
        _audio.AudioChanged += NotifyAudioVisualChanged;
        PcRoutingApi.OutputsChanged += NotifyAudioVisualChanged;
        if (resident) _endpointWatcher = new VisibleEndpointWatcher(_audio.PublishVolumeUpdate);
#if SONICROUTE_PHONE
        _externalVolumeWriter = new(PostContinuation, ScheduleOnce, (sourceId, percent) =>
        {
            if (_audio.ExternalAudio is not { } bridge) return (false, -1);
            var actual = bridge.SetExternalVolume(sourceId, level: percent);
            return (actual.Count > 0, actual.Percent);
        });
        _audio.ExternalAudio = new ExternalAudioBridge(
            () => HasPhone ? Phone : null,
            () => Phone,
            () => HasAirPlay ? AirPlay : null,
            NotifyAudioVisualChanged, PrepareSavedPhoneOutputsAsync, resident ? ExternalAudioSettings : null);
#endif
        _audio.Start(resident, _config, this);
        _audio.Groups.Removed += _automation.ReloadBindings;
#if SONICROUTE_PHONE
        if (resident)
        {
            StartWindowsLink();
            Bluetooth = new BluetoothReceiver(ExternalAudioSettings, DataDirectory, NotifyExternalAudioChanged);
            if (_audio.ExternalAudio is { } bridge) bridge.Bluetooth = Bluetooth;
        }
#endif
        _automation.Start(resident);
        if (resident) { RefreshForegroundInterest(); CurrentApp.Refresh(); }
    }

    internal void HandleDeviceSignal()
    {
        DeviceNotificationHub.Invalidate();
        Interlocked.Increment(ref _outputTopologyRevision);
        _endpointWatcher?.InvalidateTopology();
        PluginDisplay.DevicesChanged();
        lock (_deviceRefreshGate)
        {
            _deviceRefreshPending = true;
            if (!_deviceRefreshRunning)
            {
                _deviceRefreshRunning = true;
                _deviceRefresh = Task.Run(RefreshAudioDevices);
            }
        }
#if SONICROUTE_PHONE
        phone?.OnDeviceBroadcast();
        Bluetooth?.QueueDiscovery();
#endif
    }

    private void RefreshAudioDevices()
    {
        while (true)
        {
            lock (_deviceRefreshGate)
            {
                if (!_deviceRefreshPending)
                {
                    _deviceRefreshRunning = false;
                    return;
                }
                _deviceRefreshPending = false;
            }
            try
            {
                _audio.InvalidateAppsCache();
                _audio.InvalidateVolumeCache();
                NotifyAudioVisualChanged();
            }
            catch (Exception error) { ExceptionDiagnostics.Record("Audio.RefreshDevices", error); }
        }
    }

    internal void RefreshForegroundInterest()
    {
        if (!_resident) return;
        bool demand = _window.UpdateForeground(_automation.NeedsForeground, CurrentApp.NeedsForeground, PluginUi.Foreground);
        CurrentApp.WatchHealth(demand, _window.Interest.HasFlag(ShellInterest.Foreground), RefreshForegroundInterest);
    }

    private void StopProducers()
    {
        _resident = false;
        if (_audio.Groups != null) _audio.Groups.Removed -= _automation.ReloadBindings;
        _audio.VolumeChanged -= PostVolumeUpdate;
        _audio.GroupScalarsChanged -= NotifyGroupScalars;
        _audio.AudioChanged -= NotifyAudioVisualChanged;
        PcRoutingApi.OutputsChanged -= NotifyAudioVisualChanged;
        ShutdownStep.Run("EndpointWatcher", () => _endpointWatcher?.Dispose());
        _endpointWatcher = null;
        ShutdownStep.Run("Automation", () => _automation?.Dispose());
        ShutdownStep.Run("CurrentApp", () => CurrentApp?.Dispose());
    }

    private void DrainAudioWrites()
    {
        ShutdownStep.Run("DeviceRefresh", () => _deviceRefresh.GetAwaiter().GetResult());
        ShutdownStep.Run("ViewRoutes", () => _viewRoutes?.Drain());
        ShutdownStep.Run("PanelClicks", () => _panelAudioClicks.GetAwaiter().GetResult());
        ShutdownStep.Run("ForwardVolumes", () => { _forwardWriter?.Dispose(); _forwardWriter?.Completion.GetAwaiter().GetResult(); });
        ShutdownStep.Run("EndpointVolumes", () => { _endpointVolumeWriter?.Dispose(); _endpointVolumeWriter?.Completion.GetAwaiter().GetResult(); });
        ShutdownStep.Run("GroupVolumes", () => { _groupVolumeWriter?.Dispose(); _groupVolumeWriter?.Completion.GetAwaiter().GetResult(); });
        ShutdownStep.Run("AppVolumes", () => { _volumeWriter?.Dispose(); _volumeWriter?.Completion.GetAwaiter().GetResult(); });
#if SONICROUTE_PHONE
        ShutdownStep.Run("ExternalVolumes", () => { _externalVolumeWriter?.Dispose(); _externalVolumeWriter?.Completion.GetAwaiter().GetResult(); });
#endif
        if (_volumeDrag?.Save == true || _settlingDrags?.Any(drag => drag.Save) == true)
            ConfigService.QueueSave(_config);
        _settlingDrags?.Clear();
    }

    private void BusinessSignal(ShellSignal signal)
    {
        if (signal.Kind == ShellSignalKind.Power && signal.Value == 18)
        {
            DeviceNotificationHub.Invalidate();
            WasapiRecovery.NotifyResume();
            _endpointWatcher?.InvalidateTopology();
        }
        if (_automation == null || !_resident) return;
        if (PluginUi.Active && PluginUi.Signal(signal)) return;
        if (signal.Kind == ShellSignalKind.Foreground) CurrentApp.OnForegroundChanged(signal.Window);
        if ((signal.Kind == ShellSignalKind.Power && signal.Value is 7 or 18)
            || (signal.Kind == ShellSignalKind.Session && signal.Value is 1 or 3 or 8))
        {
            RefreshForegroundInterest();
            CurrentApp.Refresh();
        }
        _automation.OnSignal(signal);
    }

    private async Task<ControlReply> BusinessCommandAsync(ControlRequest request)
    {
        switch (request.Verb)
        {
            case "run-rule" when request.Args is [var ruleSelector] && !string.IsNullOrWhiteSpace(ruleSelector):
                return new(await ExecuteRuleAsync(ruleSelector.Trim()));
            case "group" when _environment.IsIsolated:
                return await _audio.Groups.ControlAsync(request.Args);
            case "current" when request.Args.Length <= 1:
                int? foreground = request.Args.Length == 0 ? null : int.Parse(request.Args[0], CultureInfo.InvariantCulture);
                var app = await Task.Run(() => CurrentApp.Resolve(foreground));
                return new(app == null ? "null" : JsonSerializer.Serialize(
                    new AppSession(app.ProcessId, app.ProcessName, AppDisplayName.Get(app, _config), app.HasActiveSession), HostJson.Default.AppSession));
            case "route" when request.Args is [var targetPid, "render", var target]:
                return await CurrentApp.SelectOutputAsync(int.Parse(targetPid, CultureInfo.InvariantCulture),
                    target == "default" ? Core.AudioService.SystemDefaultDeviceId : target);
            case "outputs-set" when request.Args is [var outputPid, var preferred, .. var selected]:
                return await CurrentApp.SetOutputsAsync(int.Parse(outputPid, CultureInfo.InvariantCulture), preferred, selected);
            case "cycle-output" when request.Args.Length <= 1:
                int? pid = request.Args.Length == 0 ? null : int.Parse(request.Args[0], CultureInfo.InvariantCulture);
                return await await OnOwner(() => CurrentApp.CycleOutputAsync(pid, requiredPid: pid));
            case "output-state" when request.Args.Length == 0:
                var state = await OnOwner(() => CurrentApp.LastOutput);
                return new(state == null ? "null" : JsonSerializer.Serialize(state, HostJson.Default.OutputIntentState));
            case "volume-queue" when request.Args is [var process, var value]:
                int p = int.Parse(process, CultureInfo.InvariantCulture), level = int.Parse(value, CultureInfo.InvariantCulture);
                if (p < 1 || level is < 0 or > 100) return new("error: invalid_volume");
                int version = await OnOwner(() => _volumeWriter.Enqueue(p, level, (_, _, _, _) => { }));
                return new(version < 0 ? "error: volume_queue_busy" : version.ToString(CultureInfo.InvariantCulture));
            case "volume-flush" when request.Args.Length == 0:
                await await OnOwner(() => { _volumeWriter.Flush(); return _volumeWriter.Completion; });
                return new("ok");
            default:
                return await _automation.TryControlAsync(request) ?? await _audio.ExecuteAsync(request);
        }
    }

    private Task<string> ExecuteRuleAsync(string selector) => _disposed
        ? Task.FromResult(RuleCommandLine.EncodeResult(new() { ExitCode = 6, Code = "server_unavailable" }))
        : _automation.ExecuteRuleAsync(selector);
}
