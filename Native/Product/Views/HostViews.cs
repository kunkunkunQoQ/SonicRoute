using System;
using System.IO;
using System.Threading.Tasks;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Product.Views;
using SonicRoute.Updates;

namespace SonicRoute.Native.Product;

internal sealed partial class ApplicationHost
{
    private MainWindowShell? mainView;
    private QuickPanelWindow? panelView;
    private ThemeBackgroundResources? _backgroundResources;
    private Endpoint[]? _previewOutputDevices;
    private int _outputTopologyRevision;
    private int _previewOutputRevision = -1;
    private bool _previewOutputsReading;
    internal ThemeBackgroundResources Backgrounds => _backgroundResources ??= new(_config);

    internal void RefreshBackgrounds()
    {
        panelView?.ApplyBackgroundSettings();
        ReleaseSharedBackgroundIfUnused();
        if (mainView is { IsVisible: true }) mainView.Invalidate();
    }

    internal void ReleaseMainBackground() => _backgroundResources?.ReleaseMain();

    internal void RefreshBackgroundPosition(bool shared)
    {
        if (shared) panelView?.InvalidateBackgroundPanels();
        if (mainView is { IsVisible: true }) mainView.Invalidate();
    }

    internal void ReleaseSharedBackgroundIfUnused()
    {
        if (_backgroundResources is { SharedPreviewVisible: false } backgrounds &&
            (panelView == null || !panelView.UsesSharedBackground))
            backgrounds.ReleaseShared();
    }

    internal SharedPanelBackgroundLayout? GetSharedBackgroundPreviewLayout()
    {
        int count = 0;
        if (_config.QuickPanelShowAllOutputVolumes)
        {
            ReadPreviewOutputs();
            if (_previewOutputDevices == null) return null;
            foreach (var endpoint in _previewOutputDevices)
                if (OutputVolumesPopupWindow.IncludesEndpoint(endpoint, _config)) count++;
        }
        return QuickPanelWindow.PreviewBackgroundLayout(_config, OutputVolumesPopupWindow.MeasureContentHeight(count));
    }

    private void ReadPreviewOutputs()
    {
        int revision = Volatile.Read(ref _outputTopologyRevision);
        if (_previewOutputsReading || _previewOutputRevision == revision) return;
        _previewOutputsReading = true;
        _previewOutputRevision = revision;
        _ = Task.Run(() =>
        {
            Endpoint[]? outputs = null;
            try { outputs = ProductAudio.Devices(Flow.Render); }
            catch (Exception error) { ExceptionDiagnostics.Record("Theme.PreviewOutputs", error); }
            TryPost(() =>
            {
                _previewOutputsReading = false;
                if (revision == Volatile.Read(ref _outputTopologyRevision))
                    _previewOutputDevices = outputs ?? _previewOutputDevices ?? [];
                InvalidateSharedBackgroundPreview();
            });
        });
    }

    internal bool SharedBackgroundPreviewVisible => _backgroundResources?.SharedPreviewVisible == true;

    internal void InvalidateSharedBackgroundPreview()
    {
        if (SharedBackgroundPreviewVisible && mainView is { IsVisible: true })
            mainView.Invalidate();
    }

    private OsdWindow? osdView;
    private IDisposable? osdDeadline, graphicsIdleRelease, switchDeadline;
    private long? graphicsHiddenAt;
    private int drawingGraceSeconds = 2;
    private long switchingSince;
    private bool panelDismissQueued;
    private bool micOsd;
    private string micOsdTitle = "", micOsdText = "";
    private bool? micOsdMuted;
    private long micRestoreVersion;

    internal string DataDirectory => _environment.DataDirectory;
    internal CandidateEnvironment EnvironmentInfo => _environment;
    internal UpdateService Updates => _updates;
    internal IReadOnlyDictionary<string, string> HotkeyStatuses => _automation.HotkeyStatuses;
    internal ProductAudio Audio => _audio;
    private readonly Dictionary<EndpointVolumeKey, int> _pendingEndpointMutes = new();
    private readonly Dictionary<string, int> _pendingAppMutes = new(StringComparer.Ordinal);
    private int _pendingGlobalMicMutes;

    internal long AppVolumeRevision { get; private set; }
    internal bool HasPendingVolume(AudioAppInfo app)
    {
        if (_pendingAppMutes.GetValueOrDefault(app.Identity) > 0) return true;
        if (PluginHost.IsSource(app)) return _groupVolumeWriter.HasPending(app.Identity);
        if (app.AudioGroupId is { } group) return _groupVolumeWriter.HasPending(group);
#if SONICROUTE_PHONE
        if (app.ExternalSourceId is { } source) return _externalVolumeWriter.HasPending(source);
#endif
        return !app.IsExternal && _volumeWriter.HasPending((int)app.ProcessId);
    }

    internal void QueueAppVolume(AudioAppInfo app, int level, FeedbackKind failureFeedback = FeedbackKind.Osd)
    {
        ++AppVolumeRevision;
        string identity = app.Identity;
        var drag = _volumeDrag;
        Func<int, (bool, int)>? apply = null;
        if (drag != null || PluginHost.IsSource(app) || app.IsExternal)
            apply = value =>
            {
                var actual = _audio.Volume(app, level: value, drag: drag);
                return (actual.Count > 0, actual.Percent);
            };
        void Confirm(bool applied, int actual)
        {
            ++AppVolumeRevision;
            if (_disposed) return;
#if SONICROUTE_PHONE
            if (app.ExternalSourceId is { } id && id.StartsWith(WindowsLinkReceive.Prefix, StringComparison.Ordinal)
                && Windows?.FindSource(id) == null) return;
#endif
            if (!applied || actual < 0) ReportAudioWriteFailure(failureFeedback);
        }

        if (app.AudioGroupId is { } id)
        {
            if (_audio.Groups.Find(id) == null) return;
            if (_groupVolumeWriter.Enqueue(id, level, (_, _, applied, actual) => Confirm(applied, actual), apply) < 0)
                Confirm(false, -1);
            return;
        }
        int request = -1;
        if (PluginHost.IsSource(app))
            request = _groupVolumeWriter.Enqueue(identity, level, (_, _, applied, actual) => Confirm(applied, actual), apply);
        else
#if SONICROUTE_PHONE
        if (app.ExternalSourceId is { } source)
            request = _externalVolumeWriter.Enqueue(source, level, (_, _, applied, actual) => Confirm(applied, actual), apply);
        else
#endif
        if (!app.IsExternal && app.ProcessId > 0)
            request = _volumeWriter.Enqueue((int)app.ProcessId, level, (_, _, applied, actual) => Confirm(applied, actual), apply);
        if (request < 0) Confirm(false, -1);
    }

    private Task _panelAudioClicks = Task.CompletedTask;

    internal void SubmitPanelAudio(Action command)
    {
        Task previous = _panelAudioClicks;
        _panelAudioClicks = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            try { command(); }
            catch (Exception error)
            {
                ExceptionDiagnostics.Record("Native.PanelAudio", error);
                PostContinuation(ReportAudioWriteFailure);
            }
        });
    }

    internal long EndpointWriteRevision { get; private set; }
    internal bool GlobalMicMutePending => _pendingGlobalMicMutes > 0;
    internal bool EndpointVolumePending(string? id) => EndpointVolumePending(Flow.Render, id);
    internal bool EndpointVolumePending(Flow flow, string? id)
    {
        if (flow == Flow.Capture && _pendingGlobalMicMutes > 0) return true;
        if (id == null) return false;
        var key = new EndpointVolumeKey(flow, id);
        return _endpointVolumeWriter.HasPending(key) || _pendingEndpointMutes.GetValueOrDefault(key) > 0;
    }

    private static string ResolveEndpointWriteId(Flow flow, string? id, string? resolvedDefaultId)
    {
        if (!string.IsNullOrWhiteSpace(id) && !AudioService.IsSystemDefault(id)) return id;
        if (!string.IsNullOrWhiteSpace(resolvedDefaultId)) return resolvedDefaultId;
        return flow == Flow.Capture ? AudioService.SystemDefaultInputDeviceId : AudioService.SystemDefaultDeviceId;
    }

    internal void QueueEndpointVolume(string? id, int level, string? resolvedDefaultId = null) =>
        QueueEndpointVolume(Flow.Render, id, level, resolvedDefaultId);
    internal void QueueEndpointVolume(Flow flow, string? id, int level, string? resolvedDefaultId = null)
    {
        string targetId = ResolveEndpointWriteId(flow, id, resolvedDefaultId);
        ++EndpointWriteRevision;
        var drag = _volumeDrag;
        if (_endpointVolumeWriter.Enqueue(new(flow, targetId), level, (_, _, applied, _) =>
        {
            ++EndpointWriteRevision;
            if (!applied) ReportAudioWriteFailure();
        }, drag == null ? null : value =>
        {
            var actual = _audio.Volume(flow, targetId, level: value, drag: drag);
            return (actual.Count > 0, actual.Percent);
        }) < 0) ReportAudioWriteFailure();
    }

    internal void ToggleEndpointMute(Flow flow, string? endpointId, string? resolvedDefaultId = null,
        string? osdTitle = null, bool showOsd = false, FeedbackKind failureFeedback = FeedbackKind.Osd)
    {
        string targetId = ResolveEndpointWriteId(flow, endpointId, resolvedDefaultId);
        var key = new EndpointVolumeKey(flow, targetId);
        ++EndpointWriteRevision;
        _pendingEndpointMutes[key] = _pendingEndpointMutes.GetValueOrDefault(key) + 1;
        void FinishPending()
        {
            if (_pendingEndpointMutes.TryGetValue(key, out int count))
            {
                if (count <= 1) _pendingEndpointMutes.Remove(key);
                else _pendingEndpointMutes[key] = count - 1;
            }
            ++EndpointWriteRevision;
        }
        SubmitPanelAudio(() =>
        {
            try
            {
                var st = _audio.Volume(flow, targetId, 0, toggle: true);
                PostContinuation(() =>
                {
                    if (_disposed) return;
                    FinishPending();
                    if (showOsd && !string.IsNullOrEmpty(osdTitle))
                        PublishOsd(osdTitle, L10n.T(st.Muted ? "Qp.Muted" : "Qp.Unmuted"),
                            volume: st.Percent, muted: st.Muted, success: true);
                });
            }
            catch (Exception error)
            {
                ExceptionDiagnostics.Record("Native.ToggleEndpointMute", error);
                PostContinuation(() =>
                {
                    if (_disposed) return;
                    FinishPending();
                    ReportAudioWriteFailure(failureFeedback);
                });
            }
        });
    }

    internal void ToggleGlobalMicMute(bool showOsd = true, FeedbackKind failureFeedback = FeedbackKind.Osd)
    {
        ++EndpointWriteRevision;
        ++_pendingGlobalMicMutes;
        SubmitPanelAudio(() =>
        {
            try
            {
                bool muted = _audio.GlobalMicMute(null);
                PostContinuation(() =>
                {
                    if (_disposed) return;
                    if (_pendingGlobalMicMutes > 0) --_pendingGlobalMicMutes;
                    ++EndpointWriteRevision;
                    if (showOsd)
                        PublishOsd(L10n.T("Ov.MuteMic"), L10n.T(muted ? "Qp.MicMuted" : "Qp.MicUnmuted"),
                            muted: muted, success: true);
                });
            }
            catch (Exception error)
            {
                ExceptionDiagnostics.Record("Native.ToggleGlobalMicMute", error);
                PostContinuation(() =>
                {
                    if (_disposed) return;
                    if (_pendingGlobalMicMutes > 0) --_pendingGlobalMicMutes;
                    ++EndpointWriteRevision;
                    ReportAudioWriteFailure(failureFeedback);
                });
            }
        });
    }

    internal void ToggleAppMute(AudioAppInfo app, FeedbackKind failureFeedback = FeedbackKind.Osd)
    {
        string identity = app.Identity;
        ++AppVolumeRevision;
        _pendingAppMutes[identity] = _pendingAppMutes.GetValueOrDefault(identity) + 1;
        void FinishPending()
        {
            if (_pendingAppMutes.TryGetValue(identity, out int count))
            {
                if (count <= 1) _pendingAppMutes.Remove(identity);
                else _pendingAppMutes[identity] = count - 1;
            }
            ++AppVolumeRevision;
        }
        SubmitPanelAudio(() =>
        {
            try
            {
                var st = _audio.Volume(app, toggle: true);
                if (st.Count == 0) throw new InvalidOperationException(L10n.T("Tray.AudioActionFailed"));
                PostContinuation(() =>
                {
                    if (_disposed) return;
                    FinishPending();
                });
            }
            catch (Exception error)
            {
                ExceptionDiagnostics.Record("Native.ToggleAppMute", error);
                PostContinuation(() =>
                {
                    if (_disposed) return;
                    FinishPending();
                    ReportAudioWriteFailure(failureFeedback);
                });
            }
        });
    }

    internal void ToggleForwardMute(AudioAppInfo app, string sinkId, FeedbackKind failureFeedback = FeedbackKind.Osd)
    {
        ++AppVolumeRevision;
        SubmitPanelAudio(() =>
        {
            try
            {
                _audio.SetMirrorGain(app, sinkId, toggleMute: true);
                PostContinuation(() => { if (!_disposed) ++AppVolumeRevision; });
            }
            catch (Exception error)
            {
                ExceptionDiagnostics.Record("Native.ToggleForwardMute", error);
                PostContinuation(() =>
                {
                    if (_disposed) return;
                    ++AppVolumeRevision;
                    ReportAudioWriteFailure(failureFeedback);
                });
            }
        });
    }

    internal void ReportAudioWriteFailure() => ReportAudioWriteFailure(FeedbackKind.Osd);

    private void ReportAudioWriteFailure(FeedbackKind target)
    {
        if (_disposed) return;
        _feedback.Publish(target, BuildIdentity.DisplayName, L10n.T("Tray.AudioActionFailed"), success: false);
        NotifyAudioVisualChanged();
    }

    private VolumeDrag? _volumeDrag;
    private HashSet<VolumeDrag>? _settlingDrags;
    internal void BeginVolumeDrag()
    {
        if (_config.PlaybackVolumeLinks != null) _volumeDrag = new VolumeDrag();
    }

    private readonly record struct ForwardKey(AudioAppInfo App, string Sink, VolumeDrag? Drag)
    {
        public bool Equals(ForwardKey other) => App.Identity == other.App.Identity &&
            App.ExternalSourceId == other.App.ExternalSourceId && Drag == other.Drag &&
            StringComparer.OrdinalIgnoreCase.Equals(Sink, other.Sink);
        public override int GetHashCode() => HashCode.Combine(App.Identity, App.ExternalSourceId,
            StringComparer.OrdinalIgnoreCase.GetHashCode(Sink), Drag);
    }
    private CoalescedVolumeWriter<ForwardKey>? _forwardWriter;

    internal void QueueForwardVolume(AudioAppInfo app, string sink, int value, bool persist = true,
        FeedbackKind failureFeedback = FeedbackKind.Osd)
    {
        ++AppVolumeRevision;
        var drag = _volumeDrag;
        _forwardWriter ??= new(PostContinuation, ScheduleOnce, (key, level) =>
        {
            var result = _audio.SetMirrorGain(key.App, key.Sink, level, drag: key.Drag);
            return (result.VolumePercent == level, result.VolumePercent);
        });
        Func<int, (bool, int)> write = level =>
        {
            var result = _audio.SetMirrorGain(app, sink, level, persist: persist, drag: drag);
            return (result.VolumePercent == level, result.VolumePercent);
        };
        if (_forwardWriter.Enqueue(new(app, sink, drag), value, (_, _, ok, _) =>
        {
            ++AppVolumeRevision;
            if (!ok) ReportAudioWriteFailure(failureFeedback);
        }, write) < 0) ReportAudioWriteFailure(failureFeedback);
    }

    private void PostVolumeUpdate(List<VolumeUpdate> updates)
    {
        if (_disposed || updates.Count == 0) return;
        TryPost(() =>
        {
            if (_disposed) return;
            bool endpointChanged = false, appChanged = false;
            foreach (var update in updates)
            {
                if (update.Kind == VolumeTargetKind.Endpoint) endpointChanged = true;
                else appChanged = true;
            }
            if (endpointChanged) ++EndpointWriteRevision;
            if (appChanged) ++AppVolumeRevision;
            foreach (var update in updates)
            {
                if (panelView is { IsPanelOpen: true }) panelView.ConfirmVolume(update);
                if (PluginUi.Active) PluginUi.Volume(update.State, update.Identity ?? update.Output);
                mainView?.ConfirmVolume(update);
            }
        });
    }

    internal void FlushVolumeWrites()
    {
        _groupVolumeWriter.Flush();
        _volumeWriter.Flush();
        _endpointVolumeWriter.Flush();
#if SONICROUTE_PHONE
        _externalVolumeWriter.Flush();
#endif
        _forwardWriter?.Flush();
        if (_volumeDrag is not { } drag) return;
        _volumeDrag = null;
        (_settlingDrags ??= []).Add(drag);
        _ = SaveDragAsync(drag);
    }

    private async Task SaveDragAsync(VolumeDrag drag)
    {
        await Task.WhenAll(_volumeWriter.Completion, _endpointVolumeWriter.Completion, _groupVolumeWriter.Completion,
#if SONICROUTE_PHONE
            _externalVolumeWriter.Completion,
#endif
            _forwardWriter?.Completion ?? Task.CompletedTask).ConfigureAwait(false);
        PostContinuation(() =>
        {
            if (_settlingDrags?.Remove(drag) == true && drag.Save) ConfigService.QueueSave(_config);
        });
    }
    private void NotifyGroupScalars()
    {
        if (_disposed) return;
        _window.TryPost(() =>
        {
            if (_disposed) return;
            if (mainView is { IsVisible: true }) mainView.UpdateGroupScalars();
            if (panelView is { IsPanelOpen: true }) panelView.UpdateGroupScalars();
        });
    }

    internal void UpdateVisibleEndpointWatch()
    {
        bool watch = !_disposed && _resident &&
            (panelView is { IsPanelOpen: true } || mainView is { IsAppsCanvasVisible: true });
        _endpointWatcher?.SetActive(watch);
    }

    internal void NotifyAudioVisualChanged() => TryNotifyAudioVisualChanged();

    internal bool TryNotifyAudioVisualChanged()
    {
        if (PluginUi.Active) PluginUi.Snapshot("route");
        if (_disposed) return false;
        return _window.TryPost(() =>
        {
            if (_disposed) return;
            mainView?.ExternalRefresh();
            if (panelView is { IsPanelOpen: true })
            {
                panelView.RefreshFromHost();
                panelView.Invalidate();
            }
        });
    }

    private void StartViews()
    {
        Ui.LayeredWindow.VisibilityChanged += OnDrawingWindowVisibilityChanged;
        var palette = Ui.UiThemePalette.Resolve(_config);
        _pluginLanguage = L10n.CurrentLanguage;
        _pluginTheme = palette.IsDark ? "dark" : "light";
        _pluginAccent = palette.Accent.ToHexRgb();
        _feedback.Changed += ShowFeedback;
        L10n.Instance.PropertyChanged += RefreshLanguage;
        ConfigService.QueuedWriteCompleted += OnQueuedConfigSaved;
        if (ThemeBackgroundResources.HasStoredImages) Backgrounds.Clean();
    }

    private void StopViews()
    {
        Ui.LayeredWindow.VisibilityChanged -= OnDrawingWindowVisibilityChanged;
        _feedback.Changed -= ShowFeedback;
        L10n.Instance.PropertyChanged -= RefreshLanguage;
        ConfigService.QueuedWriteCompleted -= OnQueuedConfigSaved;
        ShutdownStep.Run("OsdTimer", () => osdDeadline?.Dispose());
        ShutdownStep.Run("GraphicsTimer", () => graphicsIdleRelease?.Dispose());
        ShutdownStep.Run("SwitchTimer", () => switchDeadline?.Dispose());
        ShutdownStep.Run("TrayMenu", TrayMenuController.Shared.CloseActive);
        ShutdownStep.Run("MainView", () => mainView?.Dispose());
        ShutdownStep.Run("Panel", () => panelView?.Dispose());
        ShutdownStep.Run("Osd", () => osdView?.Dispose());
        ShutdownStep.Run("Background", () => _backgroundResources?.Dispose());
    }

    private void OnQueuedConfigSaved(ConfigService.WriteResult result)
    {
        if (result.Saved) return;
        void ReportFailure()
        {
            if (_disposed) return;
            if (ConfigService.RestoreFailedSettings(_config, result)) ViewSettingsChanged();
            if (mainView is { IsVisible: true })
                mainView.ShowNotice(L10n.T(result.SharedConflict ? "Config.SharedConflict" : "Tray.SaveFailed"));
        }
        // Never wait for queue space on the writer itself. A synchronous
        // owner commit may be waiting for this batch to finish.
        if (!_window.TryPost(ReportFailure))
            _ = Task.Run(() => _window.PostContinuation(ReportFailure));
    }

    private readonly record struct PluginPreferenceSnapshot(
        KeyValuePair<string, string>[] DeviceNames,
        string[] HiddenOutputs,
        string[] HiddenInputs,
        KeyValuePair<string, string>[] AppNames,
        KeyValuePair<string, string>[] AppIcons);

    private string? _pluginLanguage;
    private string? _pluginTheme;
    private string? _pluginAccent;
    private PluginPreferenceSnapshot? _pluginPrefs;

    private PluginPreferenceSnapshot CapturePluginPreferences() => new(
        _config.DeviceNames.ToArray(),
        _config.HiddenOutputDevices.ToArray(),
        _config.HiddenInputDevices.ToArray(),
        _config.AppNames.ToArray(),
        _config.AppIcons.ToArray());

    private static bool SameMap(Dictionary<string, string> current, KeyValuePair<string, string>[] previous) =>
        current.Count == previous.Length && previous.All(p => current.TryGetValue(p.Key, out var value) && value == p.Value);

    private static bool SameList(List<string> current, string[] previous) =>
        current.Count == previous.Length && current.SequenceEqual(previous, StringComparer.OrdinalIgnoreCase);

    // Registration and settings changes both run on the owner thread.
    internal void TrackPluginPreferences(bool active) =>
        _pluginPrefs = active ? CapturePluginPreferences() : null;

    private void NotifyPluginPreferencesChanged()
    {
        if (!PluginUi.Active) return;
        var previous = _pluginPrefs;
        bool deviceChanged = previous == null
            || !SameMap(_config.DeviceNames, previous.Value.DeviceNames)
            || !SameList(_config.HiddenOutputDevices, previous.Value.HiddenOutputs)
            || !SameList(_config.HiddenInputDevices, previous.Value.HiddenInputs);
        bool appChanged = previous == null
            || !SameMap(_config.AppNames, previous.Value.AppNames)
            || !SameMap(_config.AppIcons, previous.Value.AppIcons);
        if (!deviceChanged && !appChanged) return;
        _pluginPrefs = CapturePluginPreferences();
        if (deviceChanged)
        {
            PluginUi.Snapshot("device", change: "preferences");
            PluginUi.Changed("preferences", "devices");
        }
        if (appChanged) PluginUi.Changed("preferences", "apps");
        Ui.LayeredWindow.InvalidatePluginWindows();
    }

    private void RefreshLanguage(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (_pluginLanguage != L10n.CurrentLanguage)
        {
            _pluginLanguage = L10n.CurrentLanguage;
            if (PluginHost.Current is { } plugins)
            {
                foreach (var slot in plugins.Slots)
                    if (slot.Session is { Online: true } session) session.Send(slot.Configuration());
                PluginUi.Changed("language", _pluginLanguage);
                if (PluginUi.Active) Ui.LayeredWindow.InvalidatePluginWindows();
            }
        }
        mainView?.ExternalRefresh();
        if (panelView is { IsPanelOpen: true })
        {
            panelView.RefreshData();
            panelView.Invalidate();
        }
    }

    internal Task<string> RunRule(string selector) => ExecuteRuleAsync(selector);
    internal bool RecordingHotkey => _window.CapturingHotkey;
    internal void HoldHotkeys(bool hold)
    {
        if (_window.CapturingHotkey == hold) return;
        _window.CapturingHotkey = hold;
        _automation.ReloadBindings();
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private string IsolatedAutoStartFlag => Path.Combine(_environment.DataDirectory, "autostart.enabled");

    internal bool AutoStartEnabled
    {
        get
        {
            if (_environment.IsIsolated) return File.Exists(IsolatedAutoStartFlag);
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            return PortableStartupRegistration.Read(name => key?.GetValue(name) as string);
        }
    }

    internal void SetAutoStart(bool enabled)
    {
        if (_environment.IsIsolated)
        {
            if (enabled) File.WriteAllText(IsolatedAutoStartFlag, "");
            else File.Delete(IsolatedAutoStartFlag);
            return;
        }
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        PortableStartupRegistration.Write(enabled, Environment.ProcessPath, (name, command) =>
        {
            if (command == null) key.DeleteValue(name, false);
            else key.SetValue(name, command);
        });
    }

    private void RepairAutoStart()
    {
        if (!_config.AutoStart || _environment.IsPackaged || _environment.IsIsolated || Environment.ProcessPath is not { } executable) return;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (key != null) PortableStartupRegistration.Repair(executable, name => key.GetValue(name) as string,
                (name, command) => key.SetValue(name, command!));
        }
        catch (Exception error) { ExceptionDiagnostics.Record("Startup.AutoStart", error); }
    }

    internal void ExitForUpdate() => _window.TryPost(() => _window.RequestExit());

    internal void RefreshViewThemes(bool notify = true)
    {
        var palette = Ui.UiThemePalette.Resolve(_config);
        string theme = palette.IsDark ? "dark" : "light";
        string accent = palette.Accent.ToHexRgb();
        Ui.LayeredWindow.RefreshVisibleThemes(() => palette);
        bool changed = _pluginTheme != null && (_pluginTheme != theme || _pluginAccent != accent);
        _pluginTheme = theme;
        _pluginAccent = accent;
        if (!notify) return;
        if (changed && PluginHost.Current is { } plugins)
            foreach (var slot in plugins.Slots)
                if (slot.Session is { Online: true } session) session.Send(slot.Configuration());
        if (PluginUi.Active) PluginUi.ThemeChanged(theme, accent);
    }

    internal void ViewSettingsChanged()
    {
        SonicRoute.AndroidAudio.MirrorSyncPlanner.ConfigureSpreadMs(_config.MirrorSyncClusterSpreadMs);
        SonicRoute.LocalAppOutputMirrors.ApplyCaptureIsolationSetting(_config.ExperimentalMode && _config.ExperimentalEndpointLoopback);
#if SONICROUTE_PHONE
        Windows?.Catalog.SettingsChanged();
#endif
        _automation?.ReloadSettings();
        NotifyPluginPreferencesChanged();
        mainView?.ApplySettings();
        panelView?.ApplyThemeAndSettings();
    }

    internal void AppIconsChanged()
    {
#if SONICROUTE_PHONE
        Windows?.Catalog.SettingsChanged();
#endif
        NotifyPluginPreferencesChanged();
        mainView?.AppIconsChanged();
        if (panelView is { IsVisible: true }) panelView.Invalidate();
    }

    internal void PanelGeometryChanged()
    {
        if (panelView is { IsPanelOpen: true }) panelView.ApplyConfiguredBounds();
        if (mainView is { IsVisible: true }) mainView.Invalidate();
    }

    internal void OpenProductMain() => _feedback.Publish(FeedbackKind.OpenMain);
#if SONICROUTE_PHONE
    internal void OpenPhoneManagement(string? profileId, bool airPlay) => EnsureMainShell().OpenPhoneDevice(profileId, airPlay);
    internal void OpenPhoneRepair(string? profileId) => EnsureMainShell().OpenPhoneRepair(profileId);
#endif
    internal void PreviewOsd() => _feedback.Publish(FeedbackKind.Osd, "📍", L10n.T("Exp.OsdPreview"));
    internal void PublishOsd(string title, string text, int? volume = null, bool? muted = null, bool? success = null) =>
        _feedback.Publish(FeedbackKind.Osd, title, text, volume, muted, success);
    internal bool IsOsdAdjusting => osdView?.IsAdjusting == true;
    internal bool IsPanelAdjusting => panelView?.IsAdjusting == true;
    internal void NotifyAdjustmentChanged()
    {
        mainView?.Invalidate();
        if (osdView?.IsAdjusting != true && micOsd)
            _window.TryPost(() =>
            {
                if (!_disposed && osdView?.IsAdjusting != true && micOsd && osdDeadline == null && switchingSince == 0)
                    ShowOsd(micOsdTitle, micOsdText, persistent: true, muted: micOsdMuted);
            });
    }
    internal void CancelOsdAdjust() => osdView?.CancelAdjust();
    internal void CancelPanelAdjust()
    {
        if (panelView?.IsAdjusting == true) panelView.CancelAdjustMode();
    }

    internal void BeginOsdAdjust()
    {
        osdView ??= new OsdWindow(_config, NotifyAdjustmentChanged);
        osdDeadline?.Dispose();
        osdDeadline = null;
        osdView.BeginAdjust(_window.Handle);
    }
    internal void BeginQuickPanelAdjust() => EnsureQuickPanel().BeginAdjust();

    private static IViewPage CreateMainPage(MainNavTab tab, IViewHostActions actions) => tab switch
    {
        MainNavTab.Apps => new AppsPageView(actions),
#if SONICROUTE_PHONE
        MainNavTab.Devices => new PhoneDevicePageView(actions),
#endif
        MainNavTab.Hotkeys => new HotkeysPageView(actions),
        MainNavTab.Theme => new ThemePageView(actions),
        MainNavTab.Settings => new SettingsPageView(actions),
        MainNavTab.Automation => new AutomationPageView(actions),
        MainNavTab.Plugins => new PluginsPageView(actions),
        MainNavTab.Experimental => new ExperimentalPageView(actions),
        _ => new AppsPageView(actions),
    };

    private MainWindowShell EnsureMainShell()
    {
        if (mainView == null || mainView.IsDisposed)
            mainView = new MainWindowShell(this, _config, CreateMainPage);
        return mainView;
    }

    private QuickPanelWindow EnsureQuickPanel()
    {
        if (panelView == null || panelView.IsDisposed)
            panelView = new QuickPanelWindow(this, _config, OpenProductMain, DismissPanel);
        return panelView;
    }

    private void ShowFeedback(HostFeedback feedback)
    {
        try
        {
            switch (feedback.Kind)
            {
                case FeedbackKind.OpenMain:
                    panelView?.Hide();
                    TrayMenuController.Shared.CloseActive();
                    EnsureMainShell().ShowMain(_window.Handle);
                    break;

                case FeedbackKind.TogglePanel:
                    if (panelView?.IsPanelOpen == true) { panelView.Hide(); break; }
                    goto case FeedbackKind.ShowPanel;

                case FeedbackKind.ShowPanel:
                    TrayMenuController.Shared.CloseActive();
                    EnsureQuickPanel().ShowQuickPanel();
                    break;

                case FeedbackKind.HidePanel:
                    panelView?.Hide();
                    break;

                case FeedbackKind.TrayMenu:
                    ShowTrayMenu();
                    break;

                case FeedbackKind.Osd:
                    switchDeadline?.Dispose();
                    switchDeadline = null;
                    switchingSince = 0;
                    ShowOsd(feedback.Title, feedback.Text, volume: feedback.Volume, muted: feedback.Muted);
                    break;

                case FeedbackKind.PanelWarning:
                    panelView?.ShowDeviceError(feedback.Text);
                    break;

                case FeedbackKind.AppsWarning:
                    if (mainView is { IsVisible: true }) mainView.ShowNotice(feedback.Text);
                    break;

                case FeedbackKind.OutputSilent:
                    // A panel selection can supersede a hotkey with a pending or persistent switching OSD.
                    switchDeadline?.Dispose();
                    switchDeadline = null;
                    if (switchingSince != 0)
                    {
                        switchingSince = 0;
                        osdView?.CancelFade();
                        if (micOsd) ShowOsd(micOsdTitle, micOsdText, persistent: true, muted: micOsdMuted);
                        else osdView?.Hide();
                    }
                    break;

                case FeedbackKind.OutputPending:
                    switchDeadline?.Dispose();
                    switchDeadline = null;
                    if (switchingSince != 0) ShowOsd(feedback.Title, feedback.Text, persistent: true);
                    else switchDeadline = _window.ScheduleOnce(TimeSpan.FromMilliseconds(45), () =>
                    {
                        switchDeadline = null;
                        switchingSince = Environment.TickCount64;
                        ShowOsd(feedback.Title, feedback.Text, persistent: true);
                    });
                    break;

                case FeedbackKind.OutputSettled:
                    switchDeadline?.Dispose();
                    switchDeadline = null;
                    long remaining = (switchingSince == 0 || feedback.Success == false)
                        ? 0
                        : 500 - (Environment.TickCount64 - switchingSince);
                    void Settle()
                    {
                        switchingSince = 0;
                        switchDeadline = null;
                        ShowOsd(feedback.Title, feedback.Text, muted: feedback.Muted, volume: feedback.Volume);
                    }
                    if (remaining > 0) switchDeadline = _window.ScheduleOnce(TimeSpan.FromMilliseconds(remaining), Settle);
                    else Settle();
                    break;

                case FeedbackKind.MicStatus:
                    ++micRestoreVersion;
                    micOsd = feedback.Text.Length != 0;
                    (micOsdTitle, micOsdText, micOsdMuted) = (feedback.Title, feedback.Text, feedback.Muted);
                    if (osdDeadline == null && switchingSince == 0 && osdView?.IsAdjusting != true)
                    {
                        if (micOsd) ShowOsd(micOsdTitle, micOsdText, persistent: true, muted: micOsdMuted);
                        else if (osdView is { IsVisible: true })
                            osdView.FadeTo(0, _config.OsdFadeOutMs, osdView.Hide);
                    }
                    break;
            }
        }
        catch (Exception error) { HandleError(error); }
    }

    private void DismissPanel()
    {
        if (panelView == null || !panelView.IsPanelOpen || panelView.IsPinned || panelView.HasOpenModal || panelDismissQueued)
            return;
        panelDismissQueued = true;
        _window.TryPost(() =>
        {
            panelDismissQueued = false;
            if (panelView is { IsPanelOpen: true, IsPinned: false, HasOpenModal: false }
                && ShellNative.GetForegroundWindow() != panelView.Handle)
            {
                panelView.Hide();
            }
        });
    }

    private void ShowOsd(string title, string text, bool persistent = false, bool? muted = null, int? volume = null)
    {
        if (osdView == null || osdView.IsDisposed) osdView = new OsdWindow(_config, NotifyAdjustmentChanged);
        osdDeadline?.Dispose();
        osdView.CancelFade();
        osdDeadline = null;
        bool wasVisible = osdView.IsVisible;
        bool animate = !wasVisible && _config.OsdFadeInMs > 0;
        byte alpha = animate ? (byte)24 : (wasVisible ? osdView.CurrentAlpha : (byte)255);
        if (!osdView.ShowOsd(_window.Handle, title, text, alpha, muted, volume) &&
            !osdView.ShowOsd(_window.Handle, title, text, alpha, muted, volume)) return;
        if (animate || alpha < 255) osdView.FadeTo(255, _config.OsdFadeInMs);
        if (!persistent) osdDeadline = _window.ScheduleOnce(TimeSpan.FromMilliseconds(1100), () =>
        {
            osdDeadline = null;
            if (micOsd)
            {
                long ver = micRestoreVersion;
                string restoreTitle = micOsdTitle;
                string restoreText = micOsdText;
                bool? restoreMuted = micOsdMuted;
                bool allPersistent = _config.MicMuteOsdPersistent;
                bool defaultPersistent = _config.MicMuteOsdDefaultInputPersistent;
                _ = Task.Run(() =>
                {
                    bool stillMuted = false;
                    bool readOk = true;
                    try
                    {
                        var devs = ProductAudio.Devices(Flow.Capture);
                        if (devs.Length > 0)
                        {
                            if (allPersistent && devs.All(d => _audio.Volume(Flow.Capture, d.Id).Muted))
                                stillMuted = true;
                            else if (defaultPersistent)
                            {
                                string? defId = ProductAudio.DefaultId(Flow.Capture, Role.Multimedia);
                                stillMuted = !string.IsNullOrEmpty(defId) &&
                                    devs.Any(d => d.Id.Equals(defId, StringComparison.OrdinalIgnoreCase)) &&
                                    _audio.Volume(Flow.Capture, defId).Muted;
                            }
                        }
                    }
                    catch { readOk = false; }
                    _window.TryPost(() =>
                    {
                        if (_disposed || ver != micRestoreVersion || osdDeadline != null || switchingSince != 0 || osdView?.IsAdjusting == true) return;
                        if (stillMuted || !readOk) ShowOsd(restoreTitle, restoreText, persistent: true, muted: restoreMuted);
                        else
                        {
                            micOsd = false;
                            osdView?.FadeTo(0, _config.OsdFadeOutMs, osdView.Hide);
                        }
                    });
                });
            }
            else
            {
                osdView?.FadeTo(0, _config.OsdFadeOutMs, osdView.Hide);
            }
        });
    }

    private void OnDrawingWindowVisibilityChanged(Ui.LayeredWindow window, bool shown)
    {
        if (_disposed) return;
        if (shown)
        {
            // Only the first window after a fully hidden interval teaches us
            // the reopen cadence. Popups within that session must not reset it.
            if (graphicsHiddenAt is long hidden)
                drawingGraceSeconds = DrawingGraceSeconds(Environment.TickCount64 - hidden);
            graphicsHiddenAt = null;
            return;
        }
        // Recheck visibility on the owner thread. A different window opening
        // must not prevent an old OSD or a minimized surface from retiring.
        if (Ui.LayeredWindow.HasDrawingWindows())
        {
            if (window == osdView || window.IsMinimized)
                ScheduleGraphicsRelease(2, ReleaseDrawingSession);
            return;
        }
        graphicsHiddenAt = Environment.TickCount64;
        ScheduleGraphicsRelease(drawingGraceSeconds, ReleaseDrawingSession);
    }

    // Give repeated short sessions one extra second beyond their last gap.
    // A gap outside this bounded window returns immediately to the idle policy.
    internal static int DrawingGraceSeconds(long gapMs) =>
        gapMs is >= 2000 and < 8000 ? Math.Min(8, (int)((gapMs + 999) / 1000) + 1) : 2;

    private void ScheduleGraphicsRelease(int seconds, Action release)
    {
        graphicsIdleRelease?.Dispose();
        try
        {
            graphicsIdleRelease = _window.ScheduleOnce(TimeSpan.FromSeconds(seconds), release);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            graphicsIdleRelease = null;
            HandleError(error);
        }
    }

    private void ReleaseDrawingSession()
    {
        graphicsIdleRelease = null;
        if (_disposed) return;
        osdView?.ReleaseIdleResources();
        Ui.LayeredWindow.ReleaseMinimizedGraphics();
        if (Ui.LayeredWindow.HasDrawingWindows(includeHiddenTargets: true)) return;
        Ui.D2dSharedContext.ReleaseDrawing();
        // Keep small decoded icons and text layouts for the original 25 s.
        ScheduleGraphicsRelease(25 - drawingGraceSeconds, ReleaseIdleGraphics);
    }

    private void ReleaseIdleGraphics()
    {
        graphicsIdleRelease = null;
        if (_disposed || Ui.LayeredWindow.HasDrawingWindows(includeHiddenTargets: true)) return;
        mainView?.ReleaseIdleResources();
        Ui.NativeAppIconService.ReleaseIdleResources();
        Ui.D2dSharedContext.ReleaseShared();
    }

    internal void SetTrayWheelPaused(bool paused)
    {
        bool previous = _config.TrayWheelPaused;
        if (paused == previous) return;
        if (!_automation.TryConfigureTrayWheel(paused))
        {
            _automation.TryConfigureTrayWheel(previous);
            PublishOsd(L10n.T("Tray.PauseWheel"), L10n.T("Tray.AudioActionFailed"), success: false);
            return;
        }
        _config.TrayWheelPaused = paused;
        if (!ConfigService.TryCommit(_config))
        {
            _automation.TryConfigureTrayWheel(_config.TrayWheelPaused);
            PublishOsd(L10n.T("Tray.PauseWheel"), L10n.T("Tray.SaveFailed"), success: false);
            return;
        }
        RefreshForegroundInterest();
        mainView?.ExternalRefresh();
    }

    private void ShowTrayMenu()
    {
        TrayMenuController.Shared.Show(
            this,
            _config,
            _window.Handle,
            _window.TrayMenuPoint,
            onOpenMain: OpenProductMain,
            onOpenPanel: () =>
            {
                if (panelView is { IsPanelOpen: true }) panelView.RequestFocus();
                else _feedback.Publish(FeedbackKind.ShowPanel);
            },
            onOpenUpdates: () => { OpenProductMain(); EnsureMainShell().OpenUpdateSettings(); },
            onExit: () => _window.RequestExit());
    }
}
