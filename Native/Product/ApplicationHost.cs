using System.Runtime.CompilerServices;
using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Updates;

namespace SonicRoute.Native.Product;

internal sealed partial class ApplicationHost : IDisposable, IMainThread
{
    private readonly CandidateEnvironment _environment;
    private readonly NativeApplicationWindow _window;
    private readonly ProductInstance _instance;
    private readonly FeedbackState _feedback = new();
    private readonly UpdateService _updates;
    private readonly AppConfig _config;
    internal AppConfig Config => _config;
    private long _events, _generation;
    private string _lastSignal = "";
    private volatile bool _disposed;
    private int _handoff;

    internal ApplicationHost(CandidateEnvironment environment, NativeApplicationWindow window, ProductInstance instance, AppConfig config)
    {
        _environment = environment;
        _window = window;
        _instance = instance;
        _updates = ProductProtocol.CreateUpdates(environment, (action, token) => OnOwner(() =>
        {
            token.ThrowIfCancellationRequested();
            action();
            return true;
        }));
        _config = config;
        SonicRoute.AndroidAudio.MirrorSyncPlanner.ConfigureSpreadMs(_config.MirrorSyncClusterSpreadMs);
        SonicRoute.LocalAppOutputMirrors.ApplyCaptureIsolationSetting(_config.ExperimentalMode && _config.ExperimentalEndpointLoopback);
        _window.CallbackError += HandleError;
        _window.Signal += OnSignal;
    }

    internal static AppConfig LoadSettings(bool isolated)
    {
        bool newProfile = !File.Exists(ConfigService.ConfigPath);
        AppConfig config = ConfigService.Load();
        if (isolated && newProfile && ConfigService.LoadWarning == null
            && Environment.GetEnvironmentVariable("SONICROUTE_DISABLE_DEFAULT_HOTKEYS") == "1")
        {
            // Isolated automated test runs can opt out of global hotkeys via env var;
            // interactive launches preserve WPF 1.36 default hotkeys and tray wheel.
            foreach (string action in HotkeyActions.All) config.Hotkeys[action] = "";
            config.TrayWheelPaused = true;
        }
        if (string.IsNullOrWhiteSpace(config.Language))
        {
            config.Language = HostStartup.DetectSystemLanguage();
            ConfigService.Save(config);
        }
        L10n.Instance.SetLanguage(config.Language);
        return config;
    }

    public bool TryPost(Action work) => _window.TryPost(work);
    public bool PostContinuation(Action work) => _window.PostContinuation(work);
    public IDisposable ScheduleOnce(TimeSpan delay, Action work) => _window.ScheduleOnce(delay, work);

    // Services can request foreground/clipboard monitoring before the pump starts.
    internal static ShellInterest ResidentInterest(ShellInterest current) =>
        current | ShellInterest.Power | ShellInterest.Session | ShellInterest.Theme | ShellInterest.Time | ShellInterest.Device;

    internal int Run(string[] args, string? selector, string? importMessage = null)
    {
        if (selector == null)
        {
            StartViews();
            if (ConfigService.LoadWarning is { } warning)
            {
                string key = warning.SavesBlocked ? "Config.LoadBlocked" : warning.RecoveredFields.Length > 0 ? "Config.FieldsRecovered"
                    : warning.UsedBackup ? "Config.CorruptRecovered" : "Config.CorruptDefaults";
                NativeDialogs.ShowWarning(_window.Handle, BuildIdentity.DisplayName,
                    string.Format(L10n.T(key), warning.PreservedPath ?? ConfigService.ConfigPath, string.Join(", ", warning.RecoveredFields)));
            }
            if (!_environment.IsIsolated)
            {
                RepairAutoStart();
                string help = L10n.T("Auto.ShortCliHelp");
                _ = Task.Run(() => RuleCommandLine.EnsureShortCommand(help));
            }
        }
        StartServices(selector == null);
        if (selector == null)
        {
#if SONICROUTE_PHONE
            RestoreFull();
#endif
            StartPlugins();
            _window.StartResidentInterests();

            switch (HostStartup.InitialView(_config, args))
            {
                case StartupView.Main: _feedback.Publish(FeedbackKind.OpenMain); break;
                case StartupView.QuickPanel: _feedback.Publish(FeedbackKind.TogglePanel); break;
            }
            if (importMessage != null)
                _window.TryPost(() => EnsureMainShell().ShowNotice(L10n.T(importMessage)));
        }
        _instance.Listen(ExecuteRuleAsync, ExecuteControlAsync);
        if (!_window.TryPost(() =>
        {
            if (selector == null) _ = _updates.StartAsync(Task.CompletedTask);
            _ = ProductProtocol.ConfirmUpdatedStartupAsync(() => _window.RequestExit(), _updates.ReadOutcome);
            if (selector != null) _ = RunTemporaryAsync(selector);
        })) throw new InvalidOperationException("Startup dispatch failed.");
        return _window.Run();
    }

    private async Task RunTemporaryAsync(string selector)
    {
        try
        {
            string result = await ExecuteRuleAsync(selector);
            await _instance.DrainTemporaryClientsAsync();
            _window.RequestExit(Program.WriteRule(result));
        }
        catch (Exception error) { HandleError(error); _window.RequestExit(8); }
    }

    private void OnSignal(ShellSignal signal)
    {
        ++_events;
        _lastSignal = signal.Kind.ToString();
        switch (signal.Kind)
        {
            case ShellSignalKind.Activated:
            case ShellSignalKind.MainWindow: _feedback.Publish(FeedbackKind.OpenMain); break;
            case ShellSignalKind.QuickPanel: _feedback.Publish(FeedbackKind.TogglePanel); break;
            case ShellSignalKind.TrayMenu: _feedback.Publish(FeedbackKind.TrayMenu); break;
            case ShellSignalKind.Power when signal.Value is 7 or 10 or 18 or 0x8013:
            case ShellSignalKind.Session when signal.Value is 1 or 3 or 8:
                if (Ui.LayeredWindow.RefreshAcrylicAvailability(_config.AcrylicEnabled))
                    RefreshViewThemes(notify: false);
                // Only the backdrop subscribes to PBT_POWERSETTINGCHANGE. Its initial
                // notification and saver toggles must not start phone discovery.
                if (signal is { Kind: ShellSignalKind.Power, Value: 0x8013 }) return;
                break;
            case ShellSignalKind.Theme:
                Ui.LayeredWindow.ResetAcrylicAvailability();
                RefreshViewThemes();
                break;
        }
        BusinessSignal(signal);
#if SONICROUTE_PHONE
        FullSignal(signal);
#endif
    }

    private static void HandleError(Exception error) => ExceptionDiagnostics.Record("NativeHost.Callback", error);

    private Task<T> OnOwner<T>(Func<T> action)
    {
        var reply = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_window.TryPost(() =>
        {
            try { reply.TrySetResult(action()); }
            catch (Exception e) { reply.TrySetException(e); }
        })) reply.TrySetException(new InvalidOperationException("Host is busy or closing."));
        return reply.Task;
    }

    private HostStatus Status() => new(Environment.ProcessId, _environment.Edition, _environment.IsPackaged,
        !RuntimeFeature.IsDynamicCodeSupported, JsonSerializer.IsReflectionEnabledByDefault, _environment.DataDirectory,
        _window.Handle, _window.TrayRegistered, _window.MessageCount, _window.TrayRegistrationCount, _window.DispatchCount, _window.DeadlineCount, _window.TimerCount, _window.HotkeyCount, _events, _lastSignal, _config.Language, _feedback.Last,
        GC.GetTotalAllocatedBytes(true), GC.GetTotalMemory(false), GC.GetGCMemoryInfo().HeapSizeBytes,
        GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), _generation);

    private async Task<ControlReply> ExecuteControlAsync(string frame)
    {
        if (_disposed) return new("error: host_closing");
        try
        {
            var request = JsonSerializer.Deserialize(frame, HostJson.Default.ControlRequest);
            if (request?.Args == null || request.Verb == null) return new("error: invalid_arguments");
            if (!_environment.IsIsolated && !NativeCliClient.IsPublicSafeVerb(request.Verb))
                return new("error: isolated_only");
            if (request.Verb is "exit" or "restart" or "install" && ProductProtocol.TransactionActive())
                return new("error: update_in_progress");
            switch (request.Verb)
            {
                case "status" when request.Args.Length == 0:
                    return new(JsonSerializer.Serialize(await OnOwner(Status), HostJson.Default.HostStatus));
                case "language" when request.Args is [var language]:
                    return new(await OnOwner(() =>
                    {
                        if (!L10n.SupportedLanguages.Any(x => string.Equals(x.Code, language, StringComparison.OrdinalIgnoreCase)))
                            return "error: unknown_language";
                        string previous = _config.Language;
                        _config.Language = language;
                        if (!ConfigService.TrySave(_config)) { _config.Language = previous; return "error: save_failed"; }
                        L10n.Instance.SetLanguage(language);
                        ++_generation;
                        return "ok";
                    }));
                case "panel" when request.Args.Length == 0:
                    await OnOwner(() => { _feedback.Publish(FeedbackKind.TogglePanel); return true; });
                    return new("ok");
                case "osd" when request.Args.Length == 0:
                    await OnOwner(() => { PreviewOsd(); return true; });
                    return new("ok");
                case "activate" when request.Args.Length == 0:
                    await OnOwner(() => { _feedback.Publish(FeedbackKind.OpenMain); return true; });
                    return new("ok");
                case "exit" when request.Args.Length == 0:
                    return await HandoffAsync(() => Task.FromResult(true));
                case "restart" when request.Args.Length == 0:
                    return await HandoffAsync(ProductProtocol.RestartAsync);
                case "install" when request.Args is [var manifest]:
                    return await HandoffAsync(() => ProductProtocol.InstallCachedAsync(_environment, manifest));
                default: return await BusinessCommandAsync(request);
            }
        }
        catch (Exception e) { HandleError(e); return new("error: " + e.Message); }
    }

    private async Task<ControlReply> HandoffAsync(Func<Task<bool>> prepare)
    {
        if (Interlocked.CompareExchange(ref _handoff, 1, 0) != 0) return new("error: handoff_in_progress");
        bool ready = false;
        try
        {
            ready = await prepare();
            return ready ? new("ok", () => _window.RequestExit()) : new("error: handoff_failed");
        }
        finally { if (!ready) Volatile.Write(ref _handoff, 0); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _window.Signal -= OnSignal;
        _window.CallbackError -= HandleError;
        ShutdownStep.Run("Ingress", _instance.StopListening);
        ShutdownStep.Run("Views", StopViews);
        ShutdownStep.Run("Updates", _updates.Dispose);
        ShutdownStep.Run("Producers", StopProducers);
        ShutdownStep.Run("PendingWrites", DrainAudioWrites);
        // Group reconciliation and last writes can still need the live sinks.
        ShutdownStep.Run("AudioRoutes", () => Task.Run(_audio.StopRoutes).GetAwaiter().GetResult());
        ShutdownStep.Run("PluginUi", PluginUi.Shutdown);
        ShutdownStep.Run("Plugins", () => PluginHost.Current?.Dispose());
#if SONICROUTE_PHONE
        ShutdownStep.Run("Bluetooth", () => Bluetooth?.Dispose());
        ShutdownStep.Run("WindowsLink", StopWindowsLink);
        ShutdownStep.Run("Full", StopFull);
#endif
        ShutdownStep.Run("Rules", AutoRuleStore.Shutdown);
        ShutdownStep.Run("Settings", () =>
        {
            ConfigService.FlushPendingSaves();
            if (ConfigService.HasUnsavedChanges)
                HandleError(new IOException("The last configuration write failed during shutdown."));
        });
        ShutdownStep.Run("Audio", () => Task.Run(_audio.ReleaseResources).GetAwaiter().GetResult());
        ShutdownStep.Run("Graphics", Ui.D2dSharedContext.ReleaseShared);
        if (_environment.IsIsolated && Environment.GetEnvironmentVariable("SONICROUTE_CANDIDATE_METRICS") == "1")
        {
            var released = new AudioRelease(Native.Audio.Com.Owners, Native.Audio.Subscription.Active, Native.Audio.MtaLifetime.Active);
            var receipt = new ExitReceipt(Environment.ProcessId, released, GC.GetTotalAllocatedBytes(true), DateTimeOffset.UtcNow);
            File.WriteAllBytes(Path.Combine(_environment.Root, "last-exit.json"),
                JsonSerializer.SerializeToUtf8Bytes(receipt, HostJson.Default.ExitReceipt));
        }
    }
}
