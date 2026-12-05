using System.Diagnostics;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Helpers;

namespace SonicRoute.BenchmarkLab.Scenarios;

/// <summary>
/// Comprehensive Stability scenarios covering long-running leak trends, high-frequency UI/window churn,
/// high-load scale stress, audio forwarding stability &amp; recovery, device/session churn, concurrent operations
/// &amp; cancellation, config/crash recovery, and Android reconnect stability.
/// </summary>
public abstract class BaseStabilityScenario : BaseScenario
{
    public override TestCategory Category => TestCategory.Stability;

    protected static StabilityReport BuildLeakSlopes(ProcessMetricSummary summary, StabilityReport report, ExitReceiptSnapshot? exitReceipt = null)
    {
        bool shortWindow = summary.DurationSeconds < 15.0 || summary.SampleCount < 15;
        report.ShortWindowUnreliable = shortWindow;

        if (shortWindow)
        {
            report.PrivateBytesSlopeMbPerMin = 0;
            report.PrivateBytesSlopeR2 = 0;
            report.HandleSlopePerMin = 0;
            report.ThreadSlopePerMin = 0;
            report.GdiSlopePerMin = 0;
            report.UserObjectSlopePerMin = 0;
            report.ManagedHeapSlopeMbPerMin = null;
            report.Timeline.Add(new StabilityEvent
            {
                ElapsedSeconds = summary.DurationSeconds,
                Severity = "Info",
                Kind = "LeakCheck",
                Message = $"Short measurement window ({summary.DurationSeconds:F1}s, {summary.SampleCount} samples < 15s/15 samples): per-minute leak slope extrapolation disabled (ShortWindowUnreliable=true)."
            });
        }
        else
        {
            report.PrivateBytesSlopeMbPerMin = Math.Round(summary.PrivateBytes.LinearSlopePerSecond * 60.0 / (1024.0 * 1024.0), 4);
            report.PrivateBytesSlopeR2 = Math.Round(summary.PrivateBytes.LinearSlopeR2, 3);
            report.HandleSlopePerMin = Math.Round(summary.HandleCount.LinearSlopePerSecond * 60.0, 2);
            report.ThreadSlopePerMin = Math.Round(summary.ThreadCount.LinearSlopePerSecond * 60.0, 2);
            report.GdiSlopePerMin = Math.Round(summary.GdiObjectCount.LinearSlopePerSecond * 60.0, 2);
            report.UserObjectSlopePerMin = Math.Round(summary.UserObjectCount.LinearSlopePerSecond * 60.0, 2);
            if (summary.GcTelemetry is { Available: true } gc && summary.DurationSeconds > 0)
                report.ManagedHeapSlopeMbPerMin = Math.Round((gc.EndManagedHeapBytes - gc.StartManagedHeapBytes) / summary.DurationSeconds * 60.0 / (1024.0 * 1024.0), 4);
        }

        if (summary.ProcessExitedDuringMeasurement && report.CrashCount == 0)
            report.CrashCount++;

        if (exitReceipt?.AfterServiceStop is { } rel)
        {
            report.LeakedComOwnersAtExit = rel.OwnedComInterfaces;
            report.LeakedSubscriptionsAtExit = rel.VolumeAndDeviceSubscriptions;
            report.LeakedMtaCookiesAtExit = rel.MtaUsageCookies;
            report.CleanExitVerified = rel.OwnedComInterfaces == 0 && rel.VolumeAndDeviceSubscriptions == 0 && rel.MtaUsageCookies == 0;
            report.Timeline.Add(new StabilityEvent
            {
                ElapsedSeconds = summary.DurationSeconds,
                Severity = report.CleanExitVerified == true ? "Info" : "Error",
                Kind = "LeakCheck",
                Message = $"ExitReceipt COM={rel.OwnedComInterfaces}, Subs={rel.VolumeAndDeviceSubscriptions}, MTA={rel.MtaUsageCookies}"
            });
        }
        return report;
    }
}

public sealed class EnduranceLeakTrendScenario : BaseStabilityScenario
{
    public override string Id => "endurance_leak_trend";
    public override string Name => "Endurance & Resource Leak Trend";
    public override string Description => "Sustained run computing OLS linear slopes (MB/min, handles/min, GDI/USER/min, managed heap) and periodic liveness probes.";
    public override BenchmarkModule Module => BenchmarkModule.General;
    public override IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Light, TestProfile.Standard, TestProfile.Full };
    public override IReadOnlyList<string> Tags => new[] { "stability", "endurance", "leak-trend" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "duration", Type = "number", DefaultValue = "25", Description = "耐久趋势观测时长（秒，>=15s 才计算外推斜率）" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "启动预热时长（秒）" },
        new ScenarioParameterSpec { Name = "rule-count", Type = "integer", DefaultValue = "10", Description = "加载的自动化规则数量" }
    };

    public override double GetDurationSeconds(BenchmarkTier tier) => tier switch
    {
        BenchmarkTier.Quick => 8.0,
        BenchmarkTier.Standard => 25.0,
        BenchmarkTier.Endurance => 60.0,
        _ => 25.0
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        sandbox.PopulateRules(context.CustomRuleCount ?? 10);
        double duration = ResolveDuration(context);
        double warmup = ResolveWarmup(context);

        var stability = new StabilityReport();
        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables, sampleSockets: true);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        monitor.Start();
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < duration && !context.CancellationToken.IsCancellationRequested)
        {
            double remaining = duration - sw.Elapsed.TotalSeconds;
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(2.0, Math.Max(0.2, remaining))), context.CancellationToken).ConfigureAwait(false);
            stability.TotalOperations++;
            if (monitor.Process.HasExited)
            {
                stability.CrashCount++;
                stability.FailedOperations++;
                stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = "Error", Kind = "Crash", Message = $"Target exited unexpectedly (code={monitor.Process.ExitCode})." });
                break;
            }
            if (sandbox.NativeControlAvailable)
            {
                var (st, _) = await control.TryGetStatusAsync(monitor.ProcessId, context.CancellationToken, 2000).ConfigureAwait(false);
                if (st != null) stability.SucceededOperations++;
                else
                {
                    stability.HangCount++;
                    stability.FailedOperations++;
                    stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = "Warning", Kind = "Hang", Message = "Liveness status probe timed out (>2000ms)." });
                }
            }
            else
            {
                try
                {
                    var code = await sandbox.RequestRuleAsync(monitor, "BenchPing_" + stability.TotalOperations, context.CancellationToken).ConfigureAwait(false);
                    if (code == "rule_not_found") stability.SucceededOperations++;
                    else
                    {
                        stability.FailedOperations++;
                        stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = "Warning", Kind = "Anomaly", Message = $"RulePipe liveness probe returned unexpected code: {code ?? "<null>"}." });
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (monitor.Process.HasExited) stability.CrashCount++;
                    else stability.HangCount++;
                    stability.FailedOperations++;
                    stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = "Warning", Kind = monitor.Process.HasExited ? "Crash" : "Hang", Message = "RulePipe liveness probe failed: " + ex.Message });
                    if (monitor.Process.HasExited) break;
                }
            }
        }

        var gcEnd = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        var summary = await monitor.StopAsync().ConfigureAwait(false);
        SonicRouteSandbox.AttachGcTelemetry(summary, gcStart, gcEnd);
        var exitReceipt = await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        BuildLeakSlopes(summary, stability, exitReceipt);

        bool ok = stability.CrashCount == 0 && stability.HangCount == 0 && stability.SuccessRatePercent >= 95.0 && (stability.CleanExitVerified ?? true);
        return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["SandboxEvidence"] = sandbox.CaptureEvidence(),
            ["ShortWindowUnreliable"] = stability.ShortWindowUnreliable,
            ["PrivateBytesTrendPerSec"] = summary.PrivateBytes.TrendPerSecond,
            ["PrivateBytesSlopeMbPerMin"] = stability.ShortWindowUnreliable ? (object)"unreliable_short_window" : stability.PrivateBytesSlopeMbPerMin,
            ["PrivateBytesSlopeR2"] = stability.ShortWindowUnreliable ? (object)"unreliable_short_window" : stability.PrivateBytesSlopeR2,
            ["HandleTrendPerSec"] = summary.HandleCount.TrendPerSecond,
            ["ThreadTrendPerSec"] = summary.ThreadCount.TrendPerSecond
        }, success: ok, errorMessage: ok ? null : "Crash, hang, low probe success rate, or exit resource leak detected during endurance run.", stability: stability);
    }
}

public sealed class WindowLifecycleStressScenario : BaseStabilityScenario
{
    public override string Id => "window_lifecycle_stress";
    public override string Name => "High-Frequency Window Open/Close Stress";
    public override string Description => "Repeatedly opens, closes, and toggles MainWindow, QuickPanel, and OSD to detect crashes, UI hangs, or GDI/USER/memory leaks.";
    public override BenchmarkModule Module => BenchmarkModule.Ui;
    public override DesktopImpactLevel DesktopImpact => DesktopImpactLevel.Window;
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "native_control_ipc", "desktop_interaction" };
    public override IReadOnlyList<string> Tags => new[] { "stability", "ui", "window-stress", "gdi-leak" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "iterations", Type = "integer", DefaultValue = "12", Description = "窗口开合与面板切换循环次数" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "启动预热时长（秒）" }
    };

    public override int GetDefaultIterations(TestProfile profile) => profile switch
    {
        TestProfile.Light => 4,
        TestProfile.Standard => 12,
        TestProfile.Full => 30,
        _ => 12
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        int cycles = Math.Max(2, ResolveIterations(context));
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double warmup = ResolveWarmup(context);

        var stability = new StabilityReport();
        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        if (gcStart == null)
        {
            monitor.Kill();
            monitor.WaitForExit(3000);
            return UnsupportedResult(context, "Requires SonicRoute 2.00+ NativeControl IPC.", "native_control_ipc");
        }

        monitor.Start();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < cycles && !context.CancellationToken.IsCancellationRequested; i++)
        {
            stability.TotalOperations++;
            if (monitor.Process.HasExited)
            {
                stability.CrashCount++;
                stability.FailedOperations++;
                stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = "Error", Kind = "Crash", Message = $"Exited on cycle {i + 1}" });
                break;
            }
            try
            {
                await control.SendControlAsync(monitor.ProcessId, "activate", null, context.CancellationToken).ConfigureAwait(false);
                bool shown = await WindowProbe.WaitForMainWindowAsync(monitor.Process, context.CancellationToken, 2500).ConfigureAwait(false);
                IntPtr hwnd = WindowProbe.FindMainWindow(monitor.ProcessId);
                bool responsive = hwnd != IntPtr.Zero && WindowProbe.IsWindowResponsive(hwnd, 1500);
                if (hwnd != IntPtr.Zero) WindowProbe.TryCloseWindow(hwnd);
                await WindowProbe.WaitForMainWindowHiddenAsync(monitor.Process, context.CancellationToken, 2500).ConfigureAwait(false);

                await control.SendControlAsync(monitor.ProcessId, "panel", null, context.CancellationToken).ConfigureAwait(false);
                await Task.Delay(120, context.CancellationToken).ConfigureAwait(false);
                await control.SendControlAsync(monitor.ProcessId, "panel", null, context.CancellationToken).ConfigureAwait(false);

                if (shown && responsive) stability.SucceededOperations++;
                else
                {
                    stability.FailedOperations++;
                    if (!responsive && shown) stability.HangCount++;
                    stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = "Warning", Kind = "Anomaly", Message = $"Cycle {i + 1}: shown={shown}, responsive={responsive}" });
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (monitor.Process.HasExited) stability.CrashCount++;
                stability.FailedOperations++;
                stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = "Error", Kind = monitor.Process.HasExited ? "Crash" : "Anomaly", Message = ex.Message });
                if (monitor.Process.HasExited) break;
            }
        }

        var gcEnd = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        var summary = await monitor.StopAsync().ConfigureAwait(false);
        SonicRouteSandbox.AttachGcTelemetry(summary, gcStart, gcEnd);
        var exitReceipt = await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        BuildLeakSlopes(summary, stability, exitReceipt);

        bool ok = stability.CrashCount == 0 && stability.HangCount == 0 && stability.SucceededOperations > 0 && stability.SuccessRatePercent >= 95.0 && (stability.CleanExitVerified ?? true);
        return BuildResult(context, sw.Elapsed.TotalSeconds, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["RequestedCycles"] = cycles,
            ["SucceededCycles"] = stability.SucceededOperations,
            ["GdiSlopePerMin"] = stability.GdiSlopePerMin,
            ["UserObjectSlopePerMin"] = stability.UserObjectSlopePerMin
        }, success: ok, errorMessage: ok ? null : "Window lifecycle stress detected crash, hang, or unconfirmed window cycles.", stability: stability);
    }
}

public sealed class HighLoadScaleStressScenario : BaseStabilityScenario
{
    public override string Id => "high_load_scale_stress";
    public override string Name => "High-Load Multi-App, Sessions & Rules Stress";
    public override string Description => "Combines large rule sets, multiple concurrent WASAPI audio sessions, and rapid process churn under sustained load.";
    public override BenchmarkModule Module => BenchmarkModule.Automation;
    public override IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Full };
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "audio_render_endpoint" };
    public override IReadOnlyList<string> Tags => new[] { "stability", "scale", "stress", "rules", "sessions" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "duration", Type = "number", DefaultValue = "12", Description = "高负载持续时长（秒）" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "启动预热时长（秒）" },
        new ScenarioParameterSpec { Name = "concurrency", Type = "integer", DefaultValue = "4", Description = "并发隔离音频源进程数" },
        new ScenarioParameterSpec { Name = "rule-count", Type = "integer", DefaultValue = "100", Description = "加载的自动化规则数量" }
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        int ruleCount = context.CustomRuleCount ?? (context.Profile == TestProfile.Light ? 40 : context.Profile == TestProfile.Full ? 200 : 100);
        int audioWorkers = Math.Clamp(ResolveConcurrency(context), 2, 8);
        double duration = Math.Max(ResolveDuration(context), 5.0);
        double warmup = ResolveWarmup(context);

        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        sandbox.PopulateRules(ruleCount);

        var stability = new StabilityReport();
        var workers = new List<IsolatedAudioSourceHandle>();
        try
        {
            string selfExe = SelfExecutablePath();
            for (int i = 0; i < audioWorkers; i++)
                workers.Add(await IsolatedAudioSourceHandle.StartAsync(selfExe, (int)((duration + warmup + 15) * 1000), 0.0004f, token: context.CancellationToken).ConfigureAwait(false));

            using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
            await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
            await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
            var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

            monitor.Start();
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < duration && !context.CancellationToken.IsCancellationRequested)
            {
                stability.TotalOperations++;
                if (monitor.Process.HasExited)
                {
                    stability.CrashCount++;
                    stability.FailedOperations++;
                    break;
                }
                try
                {
                    if (sandbox.NativeControlAvailable)
                    {
                        var (apps, _) = await control.SendControlAsync(monitor.ProcessId, "apps", null, context.CancellationToken).ConfigureAwait(false);
                        var (devs, _) = await control.SendControlAsync(monitor.ProcessId, "devices", new[] { "render" }, context.CancellationToken).ConfigureAwait(false);
                        if (apps.StartsWith('[') && devs.StartsWith('[')) stability.SucceededOperations++;
                        else stability.FailedOperations++;
                    }
                    else
                    {
                        var code = await sandbox.RequestRuleAsync(monitor, "Missing_" + stability.TotalOperations, context.CancellationToken).ConfigureAwait(false);
                        if (code == "rule_not_found") stability.SucceededOperations++; else stability.FailedOperations++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (monitor.Process.HasExited) stability.CrashCount++;
                    stability.FailedOperations++;
                    stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = monitor.Process.HasExited ? "Error" : "Warning", Kind = monitor.Process.HasExited ? "Crash" : "Anomaly", Message = ex.Message });
                    if (monitor.Process.HasExited) break;
                }
                await Task.Delay(250, context.CancellationToken).ConfigureAwait(false);
            }

            var gcEnd = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
            var summary = await monitor.StopAsync().ConfigureAwait(false);
            SonicRouteSandbox.AttachGcTelemetry(summary, gcStart, gcEnd);
            var exitReceipt = await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
            BuildLeakSlopes(summary, stability, exitReceipt);

            bool ok = stability.CrashCount == 0 && !summary.ProcessExitedDuringMeasurement && stability.SuccessRatePercent >= 95.0 && (stability.CleanExitVerified ?? true);
            return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
            {
                ["RuleCount"] = ruleCount,
                ["ConcurrentAudioWorkers"] = audioWorkers,
                ["TotalOperations"] = stability.TotalOperations,
                ["SuccessRatePercent"] = Math.Round(stability.SuccessRatePercent, 2)
            }, success: ok, errorMessage: ok ? null : "High-load scale stress encountered failures or crash.", stability: stability);
        }
        finally
        {
            foreach (var w in workers) w.Dispose();
        }
    }
}

public sealed class AudioForwardingStabilityScenario : BaseStabilityScenario
{
    public override string Id => "audio_forwarding_stability";
    public override string Name => "Audio Capture Forwarding Stability & PID Restore";
    public override string Description => "Sustains capture forwarding, tracks overflows/underruns/discontinuities, verifies rollback on invalid endpoints, and tests AppPlaybackRestore across source restart.";
    public override BenchmarkModule Module => BenchmarkModule.Forwarding;
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "native_control_ipc", "process_loopback", "multi_audio_endpoints" };
    public override IReadOnlyList<string> Tags => new[] { "stability", "audio", "forwarding", "recovery", "dropouts" };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        var endpoints = context.Capabilities?.AudioEndpoints ?? WasapiAudioHarness.EnumerateEndpoints();
        var extras = PickSecondaryRenderEndpoints(endpoints, 2);
        if (extras.Count < 1)
            return UnsupportedResult(context, "Requires at least 2 active render endpoints.", "multi_audio_endpoints");

        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double duration = Math.Max(ResolveDuration(context), 6.0);
        double warmup = ResolveWarmup(context);
        string selfExe = SelfExecutablePath();
        // Copy worker to a dedicated stable path inside sandbox so AppPlaybackRestore recognizes the same executable after restart!
        string stableEmitter = sandbox.CreateProbeExecutable("SRAudio_");

        var stability = new StabilityReport();
        IsolatedAudioSourceHandle? source = null;
        try
        {
            using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
            await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
            await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
            var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
            if (gcStart == null)
            {
                monitor.Kill();
                return UnsupportedResult(context, "Requires SonicRoute 2.00+ NativeControl IPC.", "native_control_ipc");
            }

            source = await IsolatedAudioSourceHandle.StartAsync(stableEmitter, (int)((duration + 25) * 1000), 0.001f, token: context.CancellationToken).ConfigureAwait(false);
            const string sentinel = "@@SYSTEM_DEFAULT@@";
            var sw = Stopwatch.StartNew();

            var argsList = new List<string> { source.ProcessId.ToString(), sentinel, sentinel };
            argsList.AddRange(extras.Select(e => e.Id));

            stability.TotalOperations++;
            var (setReply, _) = await control.SendControlAsync(monitor.ProcessId, "outputs-set", argsList.ToArray(), context.CancellationToken).ConfigureAwait(false);
            if (setReply == "ok") stability.SucceededOperations++;
            else { stability.FailedOperations++; stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = "Error", Kind = "Anomaly", Message = "outputs-set failed: " + setReply }); }

            monitor.Start();
            await Task.Delay(TimeSpan.FromSeconds(duration * 0.6), context.CancellationToken).ConfigureAwait(false);
            var (midStatus, _) = await control.TryGetMirrorStatusAsync(monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);

            // Test rollback on invalid endpoint and re-verify existing active mirror remains intact
            stability.TotalOperations++;
            var (badReply, _) = await control.SendControlAsync(monitor.ProcessId, "outputs-set", new[] { source.ProcessId.ToString(), sentinel, sentinel, "{invalid-benchmark-endpoint}" }, context.CancellationToken).ConfigureAwait(false);
            var (afterBadStatus, _) = await control.TryGetMirrorStatusAsync(monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);
            bool rollbackOk = badReply.StartsWith("error:", StringComparison.OrdinalIgnoreCase)
                && afterBadStatus?.Active == true && afterBadStatus.Sinks.Count == extras.Count;
            if (rollbackOk) stability.SucceededOperations++; else stability.FailedOperations++;
            stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = rollbackOk ? "Info" : "Error", Kind = "Recovery", Message = $"Invalid endpoint rejected safely={badReply}, activeMirrorPreserved={afterBadStatus?.Active == true} (sinks={afterBadStatus?.Sinks.Count ?? 0})" });

            // Restart source app and verify AppPlaybackRestore restores mirror on new PID
            stability.TotalOperations++;
            stability.RecoveryAttempts++;
            int firstPid = source.ProcessId;
            source.Dispose();
            int secondWorkerLifetimeMs = Math.Clamp((int)((duration * 0.5 + 30.0) * 1000.0), 15000, 600000);
            source = await IsolatedAudioSourceHandle.StartAsync(stableEmitter, secondWorkerLifetimeMs, 0.001f, token: context.CancellationToken).ConfigureAwait(false);
            int secondPid = source.ProcessId;

            bool restored = false;
            var waitRestore = Stopwatch.StartNew();
            while (waitRestore.ElapsedMilliseconds < 5000 && !context.CancellationToken.IsCancellationRequested)
            {
                if (monitor.Process.HasExited)
                {
                    stability.CrashCount++;
                    break;
                }
                var (st, _) = await control.TryGetMirrorStatusAsync(monitor.ProcessId, secondPid, context.CancellationToken).ConfigureAwait(false);
                if (st?.Active == true && st.Sinks.Count == extras.Count) { restored = true; break; }
                await Task.Delay(150, context.CancellationToken).ConfigureAwait(false);
            }
            if (restored) { stability.RecoverySuccesses++; stability.SucceededOperations++; }
            else stability.FailedOperations++;
            stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = restored ? "Recovery" : "Warning", Kind = "Recovery", Message = $"PID change {firstPid}->{secondPid} mirror auto-restore={(restored ? "OK" : "NotObserved")}" });

            await Task.Delay(TimeSpan.FromSeconds(duration * 0.4), context.CancellationToken).ConfigureAwait(false);
            var (endStatus, _) = await control.TryGetMirrorStatusAsync(monitor.ProcessId, secondPid, context.CancellationToken).ConfigureAwait(false);
            if (monitor.Process.HasExited && stability.CrashCount == 0) stability.CrashCount++;

            // Accumulate audio buffer health counters
            foreach (var st in new[] { midStatus, endStatus }.Where(x => x != null))
            {
                stability.AudioDiscontinuities += st!.Discontinuities;
                stability.AudioOverflowFrames += st.Sinks.Sum(s => s.OverflowFrames);
                stability.AudioUnderrunCount += st.Sinks.Sum(s => s.EmptyAfterStart);
            }

            // Clean up saved multi-output selection before exit
            if (!monitor.Process.HasExited)
            {
                try { await control.SendControlAsync(monitor.ProcessId, "outputs-set", new[] { secondPid.ToString(), sentinel, sentinel }, CancellationToken.None, 3000).ConfigureAwait(false); } catch { }
            }
            var gcEnd = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
            var summary = await monitor.StopAsync().ConfigureAwait(false);
            SonicRouteSandbox.AttachGcTelemetry(summary, gcStart, gcEnd);
            var exitReceipt = await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
            BuildLeakSlopes(summary, stability, exitReceipt);

            bool ok = stability.CrashCount == 0 && !summary.ProcessExitedDuringMeasurement && midStatus?.Active == true && rollbackOk && restored && (stability.CleanExitVerified ?? true);
            return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
            {
                ["SinkCount"] = extras.Count,
                ["InvalidEndpointRollbackOk"] = rollbackOk,
                ["PidRestartRestoreVerified"] = restored,
                ["AudioDiscontinuities"] = stability.AudioDiscontinuities,
                ["AudioOverflowFrames"] = stability.AudioOverflowFrames,
                ["AudioUnderrunCount"] = stability.AudioUnderrunCount,
                ["MidMirrorStatus"] = midStatus ?? (object)"unavailable",
                ["PostRestoreMirrorStatus"] = endStatus ?? (object)"unavailable"
            }, success: ok, errorMessage: ok ? null : "Audio forwarding stability check detected failure or resource leak.", stability: stability);
        }
        finally
        {
            source?.Dispose();
        }
    }
}

public sealed class AudioDeviceChurnRecoveryScenario : BaseStabilityScenario
{
    public override string Id => "audio_device_churn_recovery";
    public override string Name => "Audio Route Switching & Session Churn Recovery";
    public override string Description => "Rapidly switches routes between available render endpoints, creates/destroys audio sessions, and verifies invalid-route recovery without affecting system defaults.";
    public override BenchmarkModule Module => BenchmarkModule.Audio;
    public override IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Full };
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "native_control_ipc", "audio_render_endpoint" };
    public override IReadOnlyList<string> Tags => new[] { "stability", "audio", "routing", "churn", "recovery" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "iterations", Type = "integer", DefaultValue = "15", Description = "路由切换与会话抖动循环次数" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "启动预热时长（秒）" }
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        var endpoints = (context.Capabilities?.AudioEndpoints ?? WasapiAudioHarness.EnumerateEndpoints())
            .Where(e => e.Flow == "Render").ToList();
        if (endpoints.Count == 0)
            return UnsupportedResult(context, "No active render endpoints detected.", "audio_render_endpoint");

        int iterations = Math.Max(4, ResolveIterations(context));
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double warmup = ResolveWarmup(context);
        var stability = new StabilityReport();

        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        if (gcStart == null)
        {
            monitor.Kill();
            monitor.WaitForExit(3000);
            return UnsupportedResult(context, "Requires SonicRoute 2.00+ NativeControl IPC.", "native_control_ipc");
        }

        var (defaultBefore, _) = await control.SendControlAsync(monitor.ProcessId, "default", new[] { "render", "multimedia" }, context.CancellationToken).ConfigureAwait(false);
        monitor.Start();
        var sw = Stopwatch.StartNew();

        for (int i = 0; i < iterations && !context.CancellationToken.IsCancellationRequested; i++)
        {
            if (monitor.Process.HasExited)
            {
                stability.CrashCount++;
                stability.FailedOperations++;
                stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = "Error", Kind = "Crash", Message = $"Target exited on route churn #{i + 1}." });
                break;
            }

            using var worker = await IsolatedAudioSourceHandle.StartAsync(SelfExecutablePath(), 8000, 0.0004f, token: context.CancellationToken).ConfigureAwait(false);
            string pidStr = worker.ProcessId.ToString();
            var targetEp = endpoints[i % endpoints.Count];

            stability.TotalOperations++;
            string r1 = "", r2 = "";
            bool routeSet = false;
            try
            {
                (r1, _) = await control.SendControlAsync(monitor.ProcessId, "route", new[] { pidStr, "render", targetEp.Id }, context.CancellationToken).ConfigureAwait(false);
                routeSet = r1 == "ok";
            }
            finally
            {
                if (routeSet && !monitor.Process.HasExited)
                {
                    try
                    {
                        (r2, _) = await control.SendControlAsync(monitor.ProcessId, "route", new[] { pidStr, "render", "default" }, CancellationToken.None, 3000).ConfigureAwait(false);
                    }
                    catch { r2 = "reset_failed"; }
                }
            }
            if (r1 == "ok" && r2 == "ok") stability.SucceededOperations++;
            else
            {
                stability.FailedOperations++;
                stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = "Warning", Kind = "Anomaly", Message = $"Route churn #{i + 1} failed: set={r1}, reset={r2}" });
            }

            // Inject invalid device error and verify recovery
            if (i % 3 == 0)
            {
                stability.TotalOperations++;
                stability.RecoveryAttempts++;
                var (bad, _) = await control.SendControlAsync(monitor.ProcessId, "outputs-set", new[] { pidStr, "{bad-ep}", "{bad-ep}" }, context.CancellationToken).ConfigureAwait(false);
                var (alive, _) = await control.TryGetStatusAsync(monitor.ProcessId, context.CancellationToken).ConfigureAwait(false);
                if (bad.StartsWith("error:", StringComparison.OrdinalIgnoreCase) && alive != null)
                {
                    stability.RecoverySuccesses++;
                    stability.SucceededOperations++;
                }
                else stability.FailedOperations++;
            }
        }

        var (defaultAfter, _) = await control.SendControlAsync(monitor.ProcessId, "default", new[] { "render", "multimedia" }, context.CancellationToken).ConfigureAwait(false);
        var gcEnd = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        var summary = await monitor.StopAsync().ConfigureAwait(false);
        SonicRouteSandbox.AttachGcTelemetry(summary, gcStart, gcEnd);
        var exitReceipt = await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        BuildLeakSlopes(summary, stability, exitReceipt);

        bool defaultPreserved = string.Equals(defaultBefore, defaultAfter, StringComparison.OrdinalIgnoreCase);
        bool ok = defaultPreserved && stability.CrashCount == 0 && !summary.ProcessExitedDuringMeasurement && stability.SuccessRatePercent >= 95.0 && (stability.CleanExitVerified ?? true);
        return BuildResult(context, sw.Elapsed.TotalSeconds, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["DefaultEndpointPreserved"] = defaultPreserved,
            ["EndpointsCycled"] = endpoints.Count,
            ["Iterations"] = iterations,
            ["SuccessRatePercent"] = Math.Round(stability.SuccessRatePercent, 2)
        }, success: ok, errorMessage: ok ? null : "Audio route churn recovery detected failures or default endpoint mutation.", stability: stability);
    }
}

public sealed class ConcurrentOpsCancellationScenario : BaseStabilityScenario
{
    public override string Id => "concurrent_ops_cancellation";
    public override string Name => "Concurrent Operations, Cancellation & Resource Cleanup";
    public override string Description => "Fires parallel NativeControl and RuleCommand IPC requests, rapid repeated/conflicting volume queues, and mid-flight cancellations, then verifies zero COM/MTA/subscription leaks on exit.";
    public override BenchmarkModule Module => BenchmarkModule.General;
    public override IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Light, TestProfile.Standard, TestProfile.Full };
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "native_control_ipc" };
    public override IReadOnlyList<string> Tags => new[] { "stability", "concurrency", "cancellation", "cleanup" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "concurrency", Type = "integer", DefaultValue = "4", Description = "并发工作线程数" },
        new ScenarioParameterSpec { Name = "iterations", Type = "integer", DefaultValue = "15", Description = "每线程并发请求轮数" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "启动预热时长（秒）" }
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        int concurrency = Math.Clamp(ResolveConcurrency(context), 2, 12);
        int roundsPerWorker = Math.Max(4, ResolveIterations(context));
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        sandbox.PopulateRules(10);
        double warmup = ResolveWarmup(context);
        var stability = new StabilityReport();

        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        if (gcStart == null)
        {
            monitor.Kill();
            monitor.WaitForExit(3000);
            return UnsupportedResult(context, "Requires SonicRoute 2.00+ NativeControl IPC.", "native_control_ipc");
        }

        monitor.Start();
        var sw = Stopwatch.StartNew();
        int totalOps = 0, succeededOps = 0, failedOps = 0, canceledOps = 0;

        var tasks = Enumerable.Range(0, concurrency).Select(workerIdx => Task.Run(async () =>
        {
            for (int i = 0; i < roundsPerWorker && !context.CancellationToken.IsCancellationRequested; i++)
            {
                Interlocked.Increment(ref totalOps);
                try
                {
                    if ((workerIdx + i) % 5 == 0)
                    {
                        // Deliberate rapid timeout/cancellation mid-flight test
                        using var shortCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
                        shortCts.CancelAfter(1);
                        try
                        {
                            await control.SendControlAsync(monitor.ProcessId, "apps", null, shortCts.Token, 1000).ConfigureAwait(false);
                            Interlocked.Increment(ref succeededOps);
                        }
                        catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
                        {
                            Interlocked.Increment(ref canceledOps);
                            Interlocked.Increment(ref succeededOps);
                        }
                    }
                    else if ((workerIdx + i) % 3 == 0)
                    {
                        var (reply, _) = await control.SendControlAsync(monitor.ProcessId, "devices", new[] { "render" }, context.CancellationToken).ConfigureAwait(false);
                        if (reply.StartsWith('[')) Interlocked.Increment(ref succeededOps); else Interlocked.Increment(ref failedOps);
                    }
                    else
                    {
                        var (st, _) = await control.TryGetStatusAsync(monitor.ProcessId, context.CancellationToken).ConfigureAwait(false);
                        if (st != null && st.Pid == monitor.ProcessId) Interlocked.Increment(ref succeededOps); else Interlocked.Increment(ref failedOps);
                    }
                }
                catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) { break; }
                catch { Interlocked.Increment(ref failedOps); }
            }
        }, context.CancellationToken)).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
        context.CancellationToken.ThrowIfCancellationRequested();

        if (monitor.Process.HasExited)
        {
            stability.CrashCount++;
            stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = "Error", Kind = "Crash", Message = $"Target exited unexpectedly during concurrent stress (code={monitor.Process.ExitCode})." });
        }

        // Ensure minimum 0.6s window for valid ProcessMonitor sampling
        if (sw.Elapsed.TotalSeconds < 0.7) await Task.Delay(700, context.CancellationToken).ConfigureAwait(false);

        stability.TotalOperations = totalOps;
        stability.SucceededOperations = succeededOps;
        stability.FailedOperations = failedOps;
        stability.CanceledOperations = canceledOps;

        var gcEnd = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        var summary = await monitor.StopAsync().ConfigureAwait(false);
        SonicRouteSandbox.AttachGcTelemetry(summary, gcStart, gcEnd);
        var exitReceipt = await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        BuildLeakSlopes(summary, stability, exitReceipt);

        bool ok = !summary.ProcessExitedDuringMeasurement && stability.CrashCount == 0 && stability.SuccessRatePercent >= 95.0 && (stability.CleanExitVerified ?? true);
        return BuildResult(context, sw.Elapsed.TotalSeconds, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["Concurrency"] = concurrency,
            ["TotalOperations"] = totalOps,
            ["CanceledIntentional"] = canceledOps,
            ["SuccessRatePercent"] = Math.Round(stability.SuccessRatePercent, 2),
            ["CleanExitVerified"] = stability.CleanExitVerified ?? (object)"unavailable"
        }, success: ok, errorMessage: ok ? null : "Concurrent IPC stress or clean exit COM leak check failed.", stability: stability);
    }
}

public sealed class ConfigCrashRecoveryScenario : BaseStabilityScenario
{
    public override string Id => "config_crash_recovery";
    public override string Name => "Config/Rule Churn, Malformed Rule & Crash Recovery";
    public override string Description => "Tests rapid config/rule writes, malformed automation rule resilience, and unexpected termination (kill) followed by clean restart recovery in an isolated sandbox.";
    public override BenchmarkModule Module => BenchmarkModule.General;
    public override IReadOnlyList<string> Tags => new[] { "stability", "config", "crash-recovery" };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double warmup = ResolveWarmup(context);
        var stability = new StabilityReport();

        // Phase 1: Launch, perform rapid valid config + rule churn, inject a malformed automation rule JSON, then simulate hard crash (Kill).
        // Note: Corrupting config.json itself is intentionally NOT done in headless (DesktopImpact=None) mode because SonicRoute Native AOT
        // shows a blocking Win32 MessageBoxW warning before opening RulePipe/NativeControl; AutoRuleStore recovers corrupt rule JSON headlessly.
        using (var first = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables))
        {
            await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
            await sandbox.VerifyReadyAsync(first, context.CancellationToken).ConfigureAwait(false);
            await sandbox.TryProbeNativeStatusAsync(control, first, context.CancellationToken).ConfigureAwait(false);

            for (int i = 0; i < 6; i++)
            {
                stability.TotalOperations++;
                sandbox.WriteConfig(new
                {
                    Language = "en-US",
                    AutoStart = false,
                    AutoStartStore = false,
                    StartMinimized = true,
                    StartPanelOnStart = false,
                    AutoCheckUpdates = false,
                    ThemeMode = i % 2 == 0 ? "light" : "dark",
                    Accent = "blue",
                    ExperimentalMode = true,
                    ExecutionHistoryEnabled = true,
                    BackgroundPollingFallbackEnabled = false,
                    TrayWheelPaused = true,
                    Hotkeys = new Dictionary<string, string>()
                });
                sandbox.PopulateRules(5 + i);
                stability.SucceededOperations++;
                await Task.Delay(80, context.CancellationToken).ConfigureAwait(false);
            }

            // Inject a malformed automation rule JSON alongside valid rules before hard kill
            sandbox.WriteRawRuleFile("Benchmark_Corrupt_Rule.json", "{corrupt-json");
            stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = warmup, Severity = "Warning", Kind = "Crash", Message = "Completed rapid config/rule writes, injected malformed Automation\\Benchmark_Corrupt_Rule.json, and simulated hard termination (Process.Kill)." });
            first.Kill();
            first.WaitForExit(3000);
        }

        // Phase 2: Reset readiness state and relaunch in same sandbox to verify clean mutex/pipe/rule recovery on new PID
        sandbox.ResetReadiness();
        stability.TotalOperations++;
        stability.RecoveryAttempts++;
        var recoverSw = Stopwatch.StartNew();
        using var recovered = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        recovered.Start();
        bool recoveredReady = false;
        bool validRuleVerified = false;
        try
        {
            await sandbox.VerifyReadyAsync(recovered, context.CancellationToken).ConfigureAwait(false);
            recoveredReady = true;
            stability.RecoverySuccesses++;
            stability.SucceededOperations++;

            // Verify a valid sibling rule still loads and dispatches cleanly despite the malformed rule file
            stability.TotalOperations++;
            string? ruleCode = await sandbox.RequestRuleAsync(recovered, sandbox.LastRuleName, context.CancellationToken).ConfigureAwait(false);
            validRuleVerified = ruleCode is "ok" or "step_failed";
            if (validRuleVerified) stability.SucceededOperations++;
            else
            {
                stability.FailedOperations++;
                stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = recoverSw.Elapsed.TotalSeconds, Severity = "Error", Kind = "Anomaly", Message = $"Post-recovery valid sibling rule check returned unexpected code: {ruleCode ?? "<null>"}." });
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (recovered.Process.HasExited) stability.CrashCount++;
            stability.FailedOperations++;
            stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = recoverSw.Elapsed.TotalSeconds, Severity = "Error", Kind = "Recovery", Message = "Post-crash recovery failed: " + ex.Message });
        }
        double recoveryMs = recoverSw.Elapsed.TotalMilliseconds;
        stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = recoverSw.Elapsed.TotalSeconds, Severity = recoveredReady && validRuleVerified ? "Recovery" : "Error", Kind = "Recovery", Message = $"Post-crash relaunch ready in {recoveryMs:F1}ms (ready={recoveredReady}, validRule={validRuleVerified})." });

        // Hold brief post-recovery observation window
        await Task.Delay(TimeSpan.FromSeconds(Math.Max(1.2, Math.Min(ResolveDuration(context), 5.0))), context.CancellationToken).ConfigureAwait(false);
        var gcEnd = await sandbox.TryProbeNativeStatusAsync(control, recovered, context.CancellationToken).ConfigureAwait(false);
        var summary = await recovered.StopAsync().ConfigureAwait(false);
        var exitReceipt = await sandbox.ShutdownCleanlyAsync(control, recovered, context.CancellationToken).ConfigureAwait(false);
        BuildLeakSlopes(summary, stability, exitReceipt);

        bool ok = recoveredReady && validRuleVerified && stability.CrashCount == 0 && !summary.ProcessExitedDuringMeasurement && (stability.CleanExitVerified ?? true);
        return BuildResult(context, summary.DurationSeconds, warmup, summary, recovered.Samples, new Dictionary<string, object>
        {
            ["PostCrashRecoveryMs"] = Math.Round(recoveryMs, 2),
            ["PostCrashRecoveryVerified"] = recoveredReady,
            ["MalformedRuleInjected"] = true,
            ["ValidRuleVerifiedAfterRecovery"] = validRuleVerified,
            ["ConfigFileExists"] = File.Exists(Path.Combine(sandbox.SandboxPath, "config.json")),
            ["NativeControlAfterRecovery"] = gcEnd != null,
            ["CorruptConfigDialogCaveat"] = "Corrupt config.json triggers SonicRoute's intentional blocking pre-IPC warning dialog; headless recovery exercises malformed automation rule JSON + rapid valid config/rule writes + hard-kill restart."
        }, success: ok, errorMessage: ok ? null : "Post-crash / malformed-rule recovery or clean shutdown failed.", stability: stability);
    }
}

public sealed class AndroidReconnectStabilityScenario : BaseStabilityScenario
{
    public override string Id => "android_reconnect_stability";
    public override string Name => "Android Host ADB Stability Probe (Idle SonicRoute)";
    public override string Description => "Probes repeated host ADB shell commands with stdout sentinel verification alongside an isolated idle SonicRoute Full process.";
    public override BenchmarkModule Module => BenchmarkModule.Android;
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "phone_edition", "adb_device" };
    public override IReadOnlyList<string> Tags => new[] { "stability", "android", "adb", "reconnect" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "iterations", Type = "integer", DefaultValue = "15", Description = "ADB 探测循环次数" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "启动预热时长（秒）" },
        new ScenarioParameterSpec { Name = "device", Type = "string", DefaultValue = "", Description = "指定已授权 ADB 设备序列号" }
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        var adb = context.Capabilities?.Android ?? await AndroidProbe.ProbeAdbAsync(context.CancellationToken).ConfigureAwait(false);
        var device = !string.IsNullOrWhiteSpace(context.TargetDeviceSerial)
            ? adb.Devices.FirstOrDefault(d => d.Serial.Equals(context.TargetDeviceSerial, StringComparison.OrdinalIgnoreCase) && d.IsAuthorized)
            : adb.Devices.FirstOrDefault(d => d.IsAuthorized);

        if (device == null)
            return UnsupportedResult(context, "No authorized Android device detected on local ADB (127.0.0.1:5037).", "adb_device");

        var targetInfo = CapabilityDetector.InspectTarget(context.TargetExecutable);
        if (!targetInfo.SupportsPhoneFeatures)
            return UnsupportedResult(context, $"Target edition '{targetInfo.Edition}' lacks phone support.", "phone_edition");

        int iterations = Math.Max(5, ResolveIterations(context));
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double warmup = ResolveWarmup(context);
        var stability = new StabilityReport();

        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables, sampleSockets: true);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        monitor.Start();
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < iterations && !context.CancellationToken.IsCancellationRequested; i++)
        {
            stability.TotalOperations++;
            if (monitor.Process.HasExited)
            {
                stability.CrashCount++;
                stability.FailedOperations++;
                stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = "Error", Kind = "Crash", Message = $"Target exited during ADB probe #{i + 1} (code={monitor.Process.ExitCode})." });
                break;
            }
            var (ok, _, output) = await AndroidProbe.ExecuteAdbShellAsync(device.Serial, $"echo BENCH_OK_{i}", 2000, context.CancellationToken).ConfigureAwait(false);
            if (ok && output.Contains("BENCH_OK", StringComparison.Ordinal)) stability.SucceededOperations++;
            else
            {
                stability.FailedOperations++;
                stability.Timeline.Add(new StabilityEvent { ElapsedSeconds = sw.Elapsed.TotalSeconds, Severity = "Warning", Kind = "Drop", Message = $"ADB probe #{i + 1} failed or missing BENCH_OK sentinel (output='{output}')." });
            }
            await Task.Delay(250, context.CancellationToken).ConfigureAwait(false);
        }

        var gcEnd = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        var summary = await monitor.StopAsync().ConfigureAwait(false);
        SonicRouteSandbox.AttachGcTelemetry(summary, gcStart, gcEnd);
        var exitReceipt = await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        BuildLeakSlopes(summary, stability, exitReceipt);

        bool pass = stability.SuccessRatePercent >= 95.0 && stability.CrashCount == 0 && !summary.ProcessExitedDuringMeasurement && (stability.CleanExitVerified ?? true);
        return BuildResult(context, sw.Elapsed.TotalSeconds, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["ProbeScope"] = "Host ADB transport stability probe alongside isolated idle SonicRoute Full process",
            ["AndroidSerial"] = device.Serial,
            ["AndroidTransport"] = device.Transport,
            ["SuccessRatePercent"] = Math.Round(stability.SuccessRatePercent, 2)
        }, success: pass, errorMessage: pass ? null : "Android host ADB stability probe dropped >5% of requests or target process exited/leaked.", stability: stability);
    }
}
