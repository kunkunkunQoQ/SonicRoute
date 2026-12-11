using System.Diagnostics;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Helpers;

namespace SonicRoute.BenchmarkLab.Scenarios;

public abstract class BaseScenario : IBenchmarkScenario
{
    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Description { get; }
    public virtual TestCategory Category => TestCategory.Performance;
    public abstract BenchmarkModule Module { get; }
    public virtual DesktopImpactLevel DesktopImpact => DesktopImpactLevel.None;
    public virtual LatencyMeasurementMethod Methodology => LatencyMeasurementMethod.OsProxy;
    public virtual IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation" };
    public virtual IReadOnlyList<string> Tags => Array.Empty<string>();
    public virtual IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Standard, TestProfile.Full };
    public virtual bool RequiresTargetExecutable => true;
    public virtual IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "duration", Type = "number", DefaultValue = "12", Description = "稳态测量窗口时长（秒）" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "启动预热时长（秒）" }
    };

    public virtual double GetDurationSeconds(BenchmarkTier tier) => tier switch
    {
        BenchmarkTier.Quick => 3.0,
        BenchmarkTier.Standard => 12.0,
        BenchmarkTier.Endurance => 30.0,
        _ => 12.0
    };

    public virtual double GetWarmupSeconds(BenchmarkTier tier) => tier switch
    {
        BenchmarkTier.Quick => 1.5,
        BenchmarkTier.Standard => 3.0,
        BenchmarkTier.Endurance => 5.0,
        _ => 3.0
    };

    public virtual int GetDefaultIterations(TestProfile profile) => profile switch
    {
        TestProfile.Light => 5,
        TestProfile.Standard => 15,
        TestProfile.Full => 40,
        _ => 15
    };

    public virtual int GetDefaultConcurrency(TestProfile profile) => profile switch
    {
        TestProfile.Light => 2,
        TestProfile.Standard => 4,
        TestProfile.Full => 8,
        _ => 4
    };

    public virtual int GetDefaultLoadScale(TestProfile profile) => profile switch
    {
        TestProfile.Light => 2,
        TestProfile.Standard => 4,
        TestProfile.Full => 8,
        _ => 4
    };

    public abstract Task<ScenarioResult> RunAsync(BenchmarkContext context);

    protected double ResolveDuration(BenchmarkContext context) => context.CustomDurationSeconds ?? GetDurationSeconds(context.Tier);
    protected double ResolveWarmup(BenchmarkContext context) => context.CustomWarmupSeconds ?? GetWarmupSeconds(context.Tier);
    protected int ResolveIterations(BenchmarkContext context) => context.CustomIterations ?? GetDefaultIterations(context.Profile);
    protected int ResolveConcurrency(BenchmarkContext context) => context.CustomConcurrency ?? GetDefaultConcurrency(context.Profile);
    protected int ResolveLoadScale(BenchmarkContext context) => context.CustomLoadScale ?? GetDefaultLoadScale(context.Profile);

    protected ScenarioResult UnsupportedResult(BenchmarkContext context, string reason, params string[] missing) => new()
    {
        ScenarioId = Id,
        ScenarioName = Name,
        Category = Category,
        Module = Module,
        Methodology = LatencyMeasurementMethod.Unmeasured,
        ExecutionState = ScenarioExecutionState.Unsupported,
        TargetPath = context.TargetExecutable,
        Profile = context.Profile,
        Tier = context.Tier,
        Success = false,
        ErrorMessage = reason,
        MissingCapabilities = missing.ToList(),
        Metrics = new ProcessMetricSummary { MeasurementValid = false, MeasurementError = reason },
        Observations = new Dictionary<string, object> { ["UnsupportedReason"] = reason, ["MissingCapabilities"] = missing }
    };

    protected ScenarioResult BuildResult(
        BenchmarkContext context,
        double duration,
        double warmup,
        ProcessMetricSummary summary,
        IReadOnlyList<ProcessSample> timeseries,
        Dictionary<string, object> observations,
        bool success = true,
        string? errorMessage = null,
        LatencyReport? latency = null,
        StabilityReport? stability = null,
        ScenarioExecutionState? state = null) => new()
    {
        ScenarioId = Id,
        ScenarioName = Name,
        Category = Category,
        Module = Module,
        Methodology = Methodology,
        ExecutionState = state ?? (success ? ScenarioExecutionState.Completed : ScenarioExecutionState.Failed),
        TargetPath = context.TargetExecutable,
        Profile = context.Profile,
        Tier = context.Tier,
        DurationSeconds = summary.DurationSeconds,
        WarmupSeconds = warmup,
        Metrics = summary,
        Timeseries = timeseries,
        Latency = latency,
        Stability = stability,
        Observations = observations,
        Success = success,
        ErrorMessage = errorMessage
    };

    protected static ProcessMonitor LaunchWithLiveStream(
        BenchmarkContext context,
        string executable,
        string arguments,
        IDictionary<string, string>? env,
        bool measureStartupLatency = false,
        bool sampleSockets = false)
    {
        var monitor = ProcessMonitor.Launch(executable, arguments, environmentVariables: env,
            sampleIntervalMs: context.SampleIntervalMs, measureStartupLatency: measureStartupLatency, sampleSockets: sampleSockets);
        monitor.OnSample = context.OnLiveSample;
        return monitor;
    }

    protected static string SelfExecutablePath() => BenchmarkWorkerExecutable.Resolve();

    protected static async Task<ProcessMetricSummary> FinishResourceWindowAsync(
        ProcessMonitor monitor, SonicRouteSandbox sandbox, SonicRouteControlClient control,
        HostStatusSnapshot? gcStart, CancellationToken token)
    {
        // Do not include a potentially slow diagnostic IPC request in target OS counter samples.
        await monitor.StopSamplingAsync().ConfigureAwait(false);
        var gcEnd = await sandbox.TryProbeNativeStatusAsync(control, monitor, token).ConfigureAwait(false);
        var summary = await monitor.StopAsync().ConfigureAwait(false);
        SonicRouteSandbox.AttachGcTelemetry(summary, gcStart, gcEnd);
        if (summary.GcTelemetry?.Available == true)
            summary.ManagedMemoryNotes += " GC rate uses its own QPC midpoint interval. It includes status work and may differ from the OS window.";
        return summary;
    }

    protected static List<AudioEndpointDescriptor> PickSecondaryRenderEndpoints(List<AudioEndpointDescriptor> all, int maxCount = 2)
    {
        var renders = all.Where(e => e.Flow == "Render").ToList();
        if (renders.Count(e => e.IsDefaultMultimedia) != 1) return [];
        var nonDefault = renders.Where(e => !e.IsDefaultMultimedia)
            .OrderByDescending(e => e.IsVirtualHint) // Prefer virtual/secondary endpoints to avoid blasting speakers
            .ThenBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToList();
        return nonDefault;
    }
}

public sealed class IdleEmptyScenario : BaseScenario
{
    public override string Id => "idle_empty";
    public override string Name => "Idle Background (0 Rules)";
    public override string Description => "Measures background tray-resident idle CPU, Memory, GC, Handles, GDI/USER objects with zero automation rules.";
    public override BenchmarkModule Module => BenchmarkModule.General;
    public override IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Light, TestProfile.Standard, TestProfile.Full };
    public override IReadOnlyList<string> Tags => new[] { "idle", "tray", "cpu", "memory", "gc" };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double duration = ResolveDuration(context);
        double warmup = ResolveWarmup(context);

        context.Log($"[idle_empty] Starting target with 0 rules in sandbox {sandbox.InstanceId}...");
        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);

        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        context.Log($"[idle_empty] Measuring idle steady state for {duration:F1}s...");
        monitor.Start();
        await Task.Delay(TimeSpan.FromSeconds(duration), context.CancellationToken).ConfigureAwait(false);

        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        var exitReceipt = await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["SandboxEvidence"] = sandbox.CaptureEvidence(),
            ["RuleCount"] = 0,
            ["ExitReceipt"] = exitReceipt ?? (object)"unavailable"
        });
    }
}

public sealed class ColdWarmStartupScenario : BaseScenario
{
    internal static int PostReadyWindowMs(int interval) => Math.Max(600, interval * 3);
    public override string Id => "cold_warm_startup";
    public override IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Light, TestProfile.Standard, TestProfile.Full };
    public override string Name => "First vs Repeated Startup (fresh configuration)";
    public override string Description => "Measures time to verified RulePipe readiness for the first and repeated launches, each with a fresh isolated configuration. OS file-cache state is not controlled.";
    public override BenchmarkModule Module => BenchmarkModule.General;
    public override LatencyMeasurementMethod Methodology => LatencyMeasurementMethod.DirectEndToEnd;
    public override IReadOnlyList<string> Tags => new[] { "startup", "cold-start", "warm-start", "io" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "iterations", Type = "integer", DefaultValue = "4", Description = "新配置下的重复启动次数，系统缓存状态未知" }
    };

    public override int GetDefaultIterations(TestProfile profile) => profile switch
    {
        TestProfile.Light => 2,
        TestProfile.Standard => 4,
        TestProfile.Full => 8,
        _ => 4
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        int warmCount = Math.Max(1, ResolveIterations(context));
        double firstReadyMs = 0;
        double? firstInputIdleMs = null;
        var launches = new List<object>();
        bool everyLaunchVerified = true;
        var warmReadyMs = new List<double>();
        var warmInputIdleMs = new List<double>();
        ProcessMetricSummary? lastSummary = null;
        IReadOnlyList<ProcessSample> lastSamples = Array.Empty<ProcessSample>();

        // Each launch uses a fresh configuration. Reusing the binary may warm the OS file cache,
        // but neither the first nor the repeated launch verifies the cache state.
        for (int i = 0; i <= warmCount; i++)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            bool isFirst = i == 0;
            using var sandbox = new SonicRouteSandbox();
            var control = sandbox.CreateControlClient(context.TargetExecutable);

            using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables, measureStartupLatency: true);
            await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
            var reference = monitor.LaunchReference(Stopwatch.GetTimestamp(), ClockCheck.FileTimeNow(), out double readyMs);
            var controlStatus = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

            // Only the final repeat has a resource window. No sampler, extra sleeps
            // or diagnostic traffic precede the timed readiness response.
            if (i == warmCount)
            {
                monitor.Start();
                await Task.Delay(PostReadyWindowMs(context.SampleIntervalMs), context.CancellationToken).ConfigureAwait(false);
                lastSummary = await monitor.StopAsync().ConfigureAwait(false);
                lastSamples = monitor.Samples;
            }
            everyLaunchVerified &= !monitor.Process.HasExited;
            await monitor.WaitForStartupInputIdleAsync(300, context.CancellationToken).ConfigureAwait(false);
            double? inputIdleMs = monitor.StartupInputIdleMs;
            await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

            if (isFirst)
            {
                firstReadyMs = readyMs;
                firstInputIdleMs = inputIdleMs;
            }
            else
            {
                warmReadyMs.Add(readyMs);
                if (inputIdleMs.HasValue) warmInputIdleMs.Add(inputIdleMs.Value);
            }
            launches.Add(new
            {
                LaunchNumber = i + 1,
                FirstLaunch = isFirst,
                RulePipeReadyMs = readyMs,
                InputIdleProxyMs = inputIdleMs,
                NativeControlAvailable = controlStatus != null,
                TimingReference = reference,
                OsCounterSampleCount = lastSummary?.SampleCount,
                OsCounterWindowSeconds = lastSummary?.DurationSeconds,
                OsCounterWindowSuitable = lastSummary?.SamplingQuality?.SuitableForComparison,
                MeasurementError = lastSummary?.MeasurementError
            });
            context.Log($"[cold_warm_startup] {(isFirst ? "First launch" : $"Repeat #{i}")} RulePipe ready in {readyMs:F1} ms (NativeControl={(controlStatus != null)})");
        }

        var warmSeries = LatencySeries.FromSamples("Repeated Launch to RulePipe Ready", "Startup", warmReadyMs, LatencyMeasurementMethod.DirectEndToEnd,
            notes: "Timed from immediately before Process.Start to the verified isolated RulePipe response; each repeat uses fresh configuration and OS file-cache state is not measured.");
        var latency = new LatencyReport
        {
            PrimaryMetricName = warmSeries.Name,
            Series = new List<LatencySeries>
            {
                warmSeries,
                LatencySeries.FromSamples("First Launch to RulePipe Ready", "Startup", new[] { firstReadyMs },
                    LatencyMeasurementMethod.DirectEndToEnd,
                    notes: "One first-launch observation in this run. OS file-cache state is unknown; not a controlled cold-start sample."),
                LatencySeries.FromSamples("Repeated Startup to Input Idle (OS proxy)", "Startup", warmInputIdleMs,
                    LatencyMeasurementMethod.OsProxy, droppedSamples: warmCount - warmInputIdleMs.Count,
                    notes: "Successful WaitForInputIdle returns observed within the sample window. This does not establish a visible or rendered window.")
            },
            Caveats = new List<string>
            {
                "Every launch uses a new configuration directory. OS file cache is neither flushed nor verified; a repeated launch may benefit from caching.",
                "IPC readiness is the response to a verified isolated RulePipe request, not NativeControl startup or first rendered UI.",
                "Process resource statistics and timeseries represent the last repeated launch, after the verified replies. No controlled cold or warm OS cache is claimed."
            }
        };

        var observations = new Dictionary<string, object>
        {
            ["FirstLaunchReadyMs"] = Math.Round(firstReadyMs, 2),
            ["RepeatedLaunches"] = warmCount,
            ["RepeatedLaunchLatencySamples"] = warmSeries.ValidSampleCount,
            ["RepeatedLaunchP50Ms"] = Math.Round(warmSeries.P50, 2),
            ["RepeatedLaunchP90Ms"] = Math.Round(warmSeries.P90, 2),
            ["RepeatedLaunchP95Ms"] = Math.Round(warmSeries.P95, 2),
            ["RepeatedLaunchP99Ms"] = Math.Round(warmSeries.P99, 2),
            ["FirstLaunchInputIdleMeasured"] = firstInputIdleMs.HasValue,
            ["StartupCacheCondition"] = "fresh configuration per launch; OS file cache uncontrolled",
            ["ResourceSampleScope"] = "last repeated launch only",
            ["LaunchEvidence"] = launches
        };
        if (firstInputIdleMs.HasValue)
            observations["FirstLaunchInputIdleProxyMs"] = Math.Round(firstInputIdleMs.Value, 2);

        bool everyWindowSuitable = everyLaunchVerified && lastSummary is { MeasurementValid: true, SamplingQuality.SuitableForComparison: true };
        const string insufficient = "A launch exited early or the final post-ready resource window was unsuitable.";
        return BuildResult(context, lastSummary?.DurationSeconds ?? 0, 0, lastSummary ?? new ProcessMetricSummary { MeasurementValid = false },
            lastSamples, observations, success: everyWindowSuitable,
            errorMessage: everyWindowSuitable ? null : insufficient, latency: latency,
            state: everyWindowSuitable ? ScenarioExecutionState.Completed : ScenarioExecutionState.EvidenceInsufficient);
    }
}

public sealed class RulesScalingScenario : BaseScenario
{
    private readonly int _defaultRuleCount;
    public RulesScalingScenario(int ruleCount) => _defaultRuleCount = ruleCount;

    public override string Id => $"rules_scaling_{_defaultRuleCount}";
    public override string Name => $"Rules Scaling ({_defaultRuleCount} Rules)";
    public override string Description => $"Measures resource changes, GC allocation, and scheduler overhead when {_defaultRuleCount} automation rules are loaded.";
    public override BenchmarkModule Module => BenchmarkModule.Automation;
    public override IReadOnlyList<TestProfile> DefaultProfiles => _defaultRuleCount switch
    {
        1 => new[] { TestProfile.Full },
        10 => new[] { TestProfile.Light, TestProfile.Standard, TestProfile.Full },
        _ => new[] { TestProfile.Standard, TestProfile.Full }
    };
    public override IReadOnlyList<string> Tags => new[] { "automation", "rules", "scaling" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "duration", Type = "number", DefaultValue = "12", Description = "稳态测量窗口时长（秒）" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "启动预热时长（秒）" },
        new ScenarioParameterSpec { Name = "rule-count", Type = "integer", DefaultValue = _defaultRuleCount.ToString(), Description = "覆盖加载的自动化规则数量" }
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        int count = context.CustomRuleCount ?? _defaultRuleCount;
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        sandbox.PopulateRules(count);
        double duration = ResolveDuration(context);
        double warmup = ResolveWarmup(context);

        context.Log($"[{Id}] Starting target with {count} rules...");
        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        monitor.Start();
        await Task.Delay(TimeSpan.FromSeconds(duration), context.CancellationToken).ConfigureAwait(false);

        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        bool verified = count == 0 || await sandbox.VerifyReloadAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["SandboxEvidence"] = sandbox.CaptureEvidence(),
            ["RuleCount"] = count,
            ["LastRuleVerifiedAfterWindow"] = verified
        }, success: verified, errorMessage: verified ? null : "Last configured rule did not resolve on the owned target.");
    }
}

public sealed class AppLifecycleChurnScenario : BaseScenario
{
    public override string Id => "app_lifecycle_churn";
    public override string Name => "App Lifecycle Churn (Process Start/Exit)";
    public override string Description => "Measures detection and automation event handling overhead when applications continuously launch and terminate.";
    public override BenchmarkModule Module => BenchmarkModule.Automation;
    public override IReadOnlyList<string> Tags => new[] { "automation", "process-churn", "wmi" };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        string probe = sandbox.CreateProbeExecutable();
        sandbox.PopulateRules(5, triggerAppName: Path.GetFileNameWithoutExtension(probe), triggerType: 1);
        double duration = ResolveDuration(context);
        double warmup = ResolveWarmup(context);

        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        monitor.Start();
        using var churnCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        var churnTask = DummyProcessHelper.SimulateProcessChurnAsync(probe, count: Math.Max(2, (int)(duration * 3)), delayMs: 300, churnCts.Token);

        int actualChurnCount = 0;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(duration), context.CancellationToken).ConfigureAwait(false);
        }
        finally
        {
            churnCts.Cancel();
            try { actualChurnCount = await churnTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        int executedRules = sandbox.ReadHistory().Length;

        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        bool ok = actualChurnCount > 0 && executedRules > 0;
        return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["SandboxEvidence"] = sandbox.CaptureEvidence(),
            ["ActualChurnCount"] = actualChurnCount,
            ["ConfirmedRuleExecutions"] = executedRules,
            ["ChurnRatePerSec"] = duration > 0 ? actualChurnCount / duration : 0,
            ["RuleCount"] = 5
        }, success: ok, errorMessage: ok ? null : "Owned churn or actual rule execution was not confirmed.");
    }
}

public sealed class FastForegroundSwitchScenario : BaseScenario
{
    public override string Id => "fast_foreground_switch";
    public override string Name => "Fast Foreground App Switch";
    public override string Description => "Measures CPU and memory stability during rapid foreground window changes.";
    public override BenchmarkModule Module => BenchmarkModule.Automation;
    public override DesktopImpactLevel DesktopImpact => DesktopImpactLevel.Foreground;
    public override IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Full };
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "desktop_interaction" };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        sandbox.PopulateRules(5, triggerAppName: "cmd.exe", triggerType: 2);
        double duration = ResolveDuration(context);
        double warmup = ResolveWarmup(context);

        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        monitor.Start();
        using var switchCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        var switchTask = DummyProcessHelper.SimulateForegroundSwitchesAsync(targetSwitches: Math.Max(4, (int)(duration * 2.5)), switchDelayMs: 400, switchCts.Token);

        var stats = new ForegroundSwitchStats();
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(duration), context.CancellationToken).ConfigureAwait(false);
        }
        finally
        {
            switchCts.Cancel();
            try { stats = await switchTask.ConfigureAwait(false); } catch { }
        }

        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        bool loadValid = stats.Requested > 0 && stats.Successful > 0 && sandbox.ReadHistory().Length > 0;
        return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["SandboxEvidence"] = sandbox.CaptureEvidence(),
            ["RequestedSwitches"] = stats.Requested,
            ["SuccessfulSwitches"] = stats.Successful,
            ["FailedSwitches"] = stats.Failed,
            ["SuccessRate"] = stats.SuccessRate,
            ["TriggerType"] = "AppSwitch",
            ["RuleCount"] = 5
        }, success: loadValid, errorMessage: loadValid ? null : $"Foreground switches blocked by Windows session policy (Requested={stats.Requested}, Successful={stats.Successful}).");
    }
}

public sealed class LongDelayStepScenario : BaseScenario
{
    public override string Id => "long_delay_step";
    public override string Name => "Long Delay Step Execution";
    public override string Description => "Measures scheduler timer overhead and resource stability with active delayed execution steps.";
    public override BenchmarkModule Module => BenchmarkModule.Automation;
    public override IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Full };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        const int delayMs = 2500;
        string probe = sandbox.CreateProbeExecutable();
        sandbox.PopulateRules(1, triggerAppName: Path.GetFileNameWithoutExtension(probe), triggerType: 1, delayMs: delayMs);
        double duration = Math.Max(ResolveDuration(context), 6.0);
        double warmup = ResolveWarmup(context);

        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        monitor.Start();
        using var holder = ProcessMonitor.Launch(probe, "__worker idle 2000", measureStartupLatency: false);
        bool triggered = !holder.Process.HasExited;
        await Task.Delay(TimeSpan.FromSeconds(duration), context.CancellationToken).ConfigureAwait(false);
        holder.Kill();

        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        var history = sandbox.ReadHistory();
        bool historyFound = history.Length > 0;
        long observedDelay = history.Select(e => e.TryGetProperty("ElapsedMs", out var elapsed) ? elapsed.GetInt64() : 0).DefaultIfEmpty().Max();
        bool ok = historyFound && observedDelay >= delayMs - 200;

        return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["SandboxEvidence"] = sandbox.CaptureEvidence(),
            ["DelayStepMs"] = delayMs,
            ["DelayedStepTriggered"] = triggered,
            ["HistoryRecorded"] = historyFound,
            ["ObservedDelayMs"] = observedDelay,
            ["DelayRealismVerified"] = ok
        }, success: ok, errorMessage: ok ? null : "Delayed execution was not confirmed in actual JSONL history.");
    }
}

public sealed class RuleSaveHotkeysScenario : BaseScenario
{
    public override string Id => "rule_save_hotkeys";
    public override string Name => "Rule Save & Hotkey Re-registration";
    public override string Description => "Measures disk I/O, FileSystemWatcher reaction, and hotkey unregister/register CPU time.";
    public override BenchmarkModule Module => BenchmarkModule.Hotkey;
    public override DesktopImpactLevel DesktopImpact => DesktopImpactLevel.GlobalHotkey;
    public override IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Full };
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "desktop_interaction" };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        sandbox.PopulateRules(4, triggerType: 0);
        double duration = ResolveDuration(context);
        double warmup = ResolveWarmup(context);

        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        monitor.Start();
        int modifications = 0;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < duration && !context.CancellationToken.IsCancellationRequested)
        {
            int keyIdx = 9 + (modifications % 4);
            sandbox.PopulateRules(4, triggerType: 0, hotkey: $"Ctrl+Alt+Shift+F{keyIdx}");
            modifications++;
            await Task.Delay(500, context.CancellationToken).ConfigureAwait(false);
        }

        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        bool reloadVerified = await sandbox.VerifyReloadAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["SandboxEvidence"] = sandbox.CaptureEvidence(),
            ["RuleReloadVerified"] = reloadVerified,
            ["PhysicalHotkeyOrTimerFiringVerified"] = false,
            ["RuleModificationCycles"] = modifications,
            ["ControlledKeys"] = "Ctrl+Alt+Shift+F9..F12"
        }, success: reloadVerified, errorMessage: reloadVerified ? null : "Latest rule reload was not confirmed after measurement.");
    }
}

public sealed class ScheduleRuleChurnScenario : BaseScenario
{
    public override string Id => "schedule_rule_churn";
    public override string Name => "Schedule Rules Churn & Rescheduling";
    public override string Description => "Measures AutoRuleScheduler timer queue management, cancellation, and rescheduling efficiency.";
    public override BenchmarkModule Module => BenchmarkModule.Automation;
    public override IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Full };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        sandbox.PopulateRules(5, triggerType: 4);
        double duration = ResolveDuration(context);
        double warmup = ResolveWarmup(context);

        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        monitor.Start();
        int updates = 0;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < duration && !context.CancellationToken.IsCancellationRequested)
        {
            sandbox.PopulateRules(5, triggerType: 4);
            updates++;
            await Task.Delay(600, context.CancellationToken).ConfigureAwait(false);
        }

        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        bool reloadVerified = await sandbox.VerifyReloadAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["SandboxEvidence"] = sandbox.CaptureEvidence(),
            ["RuleReloadVerified"] = reloadVerified,
            ["ScheduleUpdatesCount"] = updates
        }, success: reloadVerified, errorMessage: reloadVerified ? null : "Latest rule reload was not confirmed after measurement.");
    }
}

public sealed class WindowTrayTransitionsScenario : BaseScenario
{
    public override string Id => "window_tray_transitions";
    public override string Name => "Window Open, Close & Tray Transitions";
    public override string Description => "Measures resource delta across Tray -> Main Window -> Close/Hide back to Tray (verifying OnHidden render resource release).";
    public override BenchmarkModule Module => BenchmarkModule.Ui;
    public override DesktopImpactLevel DesktopImpact => DesktopImpactLevel.Window;
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "desktop_interaction" };
    public override IReadOnlyList<string> Tags => new[] { "ui", "window", "tray", "d2d-release" };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double duration = Math.Max(ResolveDuration(context), 4.5);
        double warmup = ResolveWarmup(context);

        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        monitor.Start();
        double phaseSec = duration / 3.0;
        await Task.Delay(TimeSpan.FromSeconds(phaseSec), context.CancellationToken).ConfigureAwait(false);

        double trayEnd = monitor.WindowElapsedMs;
        var response = Stopwatch.StartNew();
        bool visible = false;

        if (sandbox.NativeControlAvailable)
        {
            await control.RequireOkAsync(monitor.ProcessId, "activate", null, context.CancellationToken).ConfigureAwait(false);
            visible = await WindowProbe.WaitForMainWindowAsync(monitor.Process, context.CancellationToken).ConfigureAwait(false);
        }
        else
        {
            Process? trigger = null;
            using var triggerJob = new ProcessJobObject();
            try
            {
                var psi = new ProcessStartInfo { FileName = context.TargetExecutable, Arguments = "--main", UseShellExecute = false, CreateNoWindow = true };
                foreach (var kvp in sandbox.EnvironmentVariables)
                {
                    if (string.IsNullOrEmpty(kvp.Value)) psi.Environment.Remove(kvp.Key);
                    else psi.Environment[kvp.Key] = kvp.Value;
                }
                trigger = Process.Start(psi);
                if (trigger != null && !triggerJob.AssignProcess(trigger) && !trigger.HasExited)
                    throw new InvalidOperationException("UI trigger could not be assigned to its cleanup Job.");
                visible = await WindowProbe.WaitForMainWindowAsync(monitor.Process, context.CancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (trigger != null) { try { if (!trigger.HasExited) { trigger.Kill(true); trigger.WaitForExit(1000); } } finally { trigger.Dispose(); } }
            }
        }
        response.Stop();
        if (visible) monitor.ResponseLatencyMs = response.Elapsed.TotalMilliseconds;
        double mainStart = monitor.WindowElapsedMs;

        await Task.Delay(TimeSpan.FromSeconds(phaseSec), context.CancellationToken).ConfigureAwait(false);
        double mainEnd = monitor.WindowElapsedMs;

        // Close/hide window back to tray and measure post-close resource release
        bool closedBackToTray = false;
        IntPtr mainHwnd = WindowProbe.FindMainWindow(monitor.ProcessId);
        if (mainHwnd != IntPtr.Zero && WindowProbe.TryCloseWindow(mainHwnd, monitor.ProcessId))
            closedBackToTray = await WindowProbe.WaitForMainWindowHiddenAsync(monitor.Process, context.CancellationToken).ConfigureAwait(false);
        double postCloseStart = monitor.WindowElapsedMs;

        await Task.Delay(TimeSpan.FromSeconds(phaseSec), context.CancellationToken).ConfigureAwait(false);
        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        bool ok = visible && closedBackToTray;
        string? errMsg = !visible
            ? "Main window was not observed."
            : !closedBackToTray
                ? "Main window did not close/hide back to tray."
                : null;

        return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["SandboxEvidence"] = sandbox.CaptureEvidence(),
            ["TransitionAction"] = "Tray->Main->Tray",
            ["VisibleNativeWindowConfirmed"] = visible,
            ["ClosedBackToTrayConfirmed"] = closedBackToTray,
            ["OpenResponseProxyMs"] = monitor.ResponseLatencyMs!,
            ["TrayPhase"] = Phase(monitor.Samples.Where(s => s.ElapsedMs <= trayEnd).ToArray()),
            ["MainPhase"] = Phase(monitor.Samples.Where(s => s.ElapsedMs >= mainStart && s.ElapsedMs <= mainEnd).ToArray()),
            ["PostCloseTrayPhase"] = Phase(monitor.Samples.Where(s => s.ElapsedMs >= postCloseStart).ToArray())
        }, success: ok, errorMessage: errMsg);
    }

    private static ProcessMetricSummary Phase(IReadOnlyList<ProcessSample> samples) => ProcessMetricSummary.Aggregate(samples,
        samples.Count > 1 ? (samples[^1].ElapsedMs - samples[0].ElapsedMs) / 1000 : 0);
}

public sealed class UiRenderingInteractionScenario : BaseScenario
{
    public override string Id => "ui_rendering_interaction";
    public override string Name => "UI Rendering, QuickPanel & OSD Resource Cost";
    public override string Description => "Exercises MainWindow, QuickPanel, OSD, and language refresh via NativeControl, measuring D2D/GDI/USER handles, CPU, memory, and UI dispatches.";
    public override BenchmarkModule Module => BenchmarkModule.Ui;
    public override DesktopImpactLevel DesktopImpact => DesktopImpactLevel.Window;
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "native_control_ipc", "desktop_interaction" };
    public override IReadOnlyList<string> Tags => new[] { "ui", "rendering", "quickpanel", "osd", "d2d" };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double duration = ResolveDuration(context);
        double warmup = ResolveWarmup(context);

        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        if (gcStart == null)
        {
            monitor.Kill();
            monitor.WaitForExit(3000);
            return UnsupportedResult(context, "Target does not expose SonicRoute 2.00+ NativeControl IPC required for UI interaction telemetry.", "native_control_ipc");
        }

        monitor.Start();
        int panelToggles = 0, osdTriggers = 0, windowActivations = 0, langSwitches = 0;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < duration && !context.CancellationToken.IsCancellationRequested)
        {
            await control.RequireOkAsync(monitor.ProcessId, "panel", null, context.CancellationToken).ConfigureAwait(false);
            panelToggles++;
            await Task.Delay(260, context.CancellationToken).ConfigureAwait(false);

            await control.RequireOkAsync(monitor.ProcessId, "osd", null, context.CancellationToken).ConfigureAwait(false);
            osdTriggers++;
            await Task.Delay(180, context.CancellationToken).ConfigureAwait(false);

            await control.RequireOkAsync(monitor.ProcessId, "panel", null, context.CancellationToken).ConfigureAwait(false);
            panelToggles++;
            await Task.Delay(220, context.CancellationToken).ConfigureAwait(false);

            if (windowActivations == 0 || panelToggles % 6 == 0)
            {
                await control.RequireOkAsync(monitor.ProcessId, "activate", null, context.CancellationToken).ConfigureAwait(false);
                windowActivations++;
                await Task.Delay(350, context.CancellationToken).ConfigureAwait(false);
                await control.RequireOkAsync(monitor.ProcessId, "language", new[] { langSwitches % 2 == 0 ? "zh-CN" : "en-US" }, context.CancellationToken).ConfigureAwait(false);
                langSwitches++;
                await Task.Delay(200, context.CancellationToken).ConfigureAwait(false);
                IntPtr hwnd = WindowProbe.FindMainWindow(monitor.ProcessId);
                if (!WindowProbe.TryCloseWindow(hwnd, monitor.ProcessId) ||
                    !await WindowProbe.WaitForMainWindowHiddenAsync(monitor.Process, context.CancellationToken).ConfigureAwait(false))
                    throw new InvalidOperationException("Owned main window was not observed closing.");
            }
        }

        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        var exitReceipt = await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["PanelToggles"] = panelToggles,
            ["OsdTriggers"] = osdTriggers,
            ["WindowActivations"] = windowActivations,
            ["LanguageSwitches"] = langSwitches,
            ["UiDispatchesDelta"] = summary.GcTelemetry?.UiDispatchesDelta!,
            ["UiMessagesDelta"] = summary.GcTelemetry?.UiMessagesDelta!,
            ["ExitReceipt"] = exitReceipt ?? (object)"unavailable"
        });
    }
}

public sealed class AudioSessionDeviceMgmtScenario : BaseScenario
{
    public override string Id => "audio_session_device_mgmt";
    public override string Name => "Audio Session & Device Enumeration Load";
    public override string Description => "Spawns multiple isolated WASAPI audio-source workers and exercises SonicRoute device/session enumeration, volume, and route reads.";
    public override BenchmarkModule Module => BenchmarkModule.Audio;
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "native_control_ipc", "audio_render_endpoint" };
    public override IReadOnlyList<string> Tags => new[] { "audio", "wasapi", "sessions", "devices" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "duration", Type = "number", DefaultValue = "12", Description = "稳态测量窗口时长（秒）" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "启动预热时长（秒）" },
        new ScenarioParameterSpec { Name = "load-scale", Type = "integer", DefaultValue = "4", Description = "并发隔离 WASAPI 音源进程数" }
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        int workerCount = Math.Clamp(ResolveLoadScale(context), 1, 12);
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double duration = ResolveDuration(context);
        double warmup = ResolveWarmup(context);

        var workers = new List<IsolatedAudioSourceHandle>();
        try
        {
            string selfExe = sandbox.CreateProbeExecutable();
            for (int i = 0; i < workerCount; i++)
                workers.Add(await IsolatedAudioSourceHandle.StartAsync(selfExe, (int)((duration + warmup + 15) * 1000), 0.0005f, token: context.CancellationToken).ConfigureAwait(false));

            using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
            await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
            var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
            if (gcStart == null)
            {
                monitor.Kill();
                monitor.WaitForExit(3000);
                return UnsupportedResult(context, "Target does not support SonicRoute 2.00+ NativeControl IPC.", "native_control_ipc");
            }

            monitor.Start();
            int deviceQueries = 0, appQueries = 0, volumeOps = 0, volumeOpsSucceeded = 0, detectedWorkerSessions = 0;
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < duration && !context.CancellationToken.IsCancellationRequested)
            {
                var (devices, _) = await control.SendControlAsync(monitor.ProcessId, "devices", new[] { "render" }, context.CancellationToken).ConfigureAwait(false);
                if (devices.StartsWith('[') && devices.Length > 2) deviceQueries++;
                var (appsJson, _) = await control.SendControlAsync(monitor.ProcessId, "apps", null, context.CancellationToken).ConfigureAwait(false);
                appQueries++;
                if (workers.Any(w => SonicRouteControlClient.HasSession(appsJson, w.ProcessId))) detectedWorkerSessions++;

                var targetWorker = workers[volumeOps % workers.Count];
                int vol = 40 + (volumeOps % 20);
                var (volReply, _) = await control.SendControlAsync(monitor.ProcessId, "volume", new[] { "render", targetWorker.ProcessId.ToString(), "level", vol.ToString() }, context.CancellationToken).ConfigureAwait(false);
                volumeOps++;
                if (VolumeRoutingLatencyScenario.IsVolumeWriteAccepted(volReply) && await targetWorker.ReadVolumeAsync(context.CancellationToken).ConfigureAwait(false) is { } actual && Math.Abs(actual.Percent - vol) <= 1)
                    volumeOpsSucceeded++;
                await Task.Delay(120, context.CancellationToken).ConfigureAwait(false);
            }

            var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
            await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

            return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
            {
                ["ActiveAudioWorkers"] = workerCount,
                ["DeviceQueries"] = deviceQueries,
                ["AppQueries"] = appQueries,
                ["VolumeOperations"] = volumeOps,
                ["VolumeOperationsSucceeded"] = volumeOpsSucceeded,
                ["WorkerSessionsObserved"] = detectedWorkerSessions > 0
            }, success: volumeOps > 0 && deviceQueries == volumeOps && appQueries == volumeOps && detectedWorkerSessions > 0 && volumeOpsSucceeded == volumeOps && workers.All(w => !w.HasExited));
        }
        finally
        {
            foreach (var w in workers) w.Dispose();
        }
    }
}

public sealed class AudioForwardingPerfScenario : BaseScenario
{
    public override string Id => "audio_forwarding_perf";
    public override string Name => "Audio Capture Forwarding (Single vs Multi-Output)";
    public override string Description => "Measures CPU, Private Memory, and GC allocation overhead of SonicRoute WASAPI process loopback capture forwarding across 1-sink vs 2-sink outputs.";
    public override BenchmarkModule Module => BenchmarkModule.Forwarding;
    public override LatencyMeasurementMethod Methodology => LatencyMeasurementMethod.InProcessTimestamp;
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "native_control_ipc", "process_loopback", "multi_audio_endpoints" };
    public override IReadOnlyList<string> Tags => new[] { "audio", "forwarding", "mirror", "multi-output", "loopback" };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        var endpoints = context.Capabilities?.AudioEndpoints ?? WasapiAudioHarness.EnumerateEndpoints();
        var extras = PickSecondaryRenderEndpoints(endpoints, 2);
        if (extras.Count < 1)
            return UnsupportedResult(context, "Requires at least 2 active Windows audio render endpoints (default + >=1 secondary).", "multi_audio_endpoints");

        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double duration = Math.Max(ResolveDuration(context), 4.0);
        double warmup = ResolveWarmup(context);

        long workerDurMs = Math.Clamp((long)((duration + warmup + 30) * 1000.0), 30_000L, 86_400_000L);
        using var source = await IsolatedAudioSourceHandle.StartAsync(sandbox.CreateProbeExecutable(), workerDurMs, 0.001f, token: context.CancellationToken).ConfigureAwait(false);
        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
        if (gcStart == null)
        {
            monitor.Kill();
            monitor.WaitForExit(3000);
            return UnsupportedResult(context, "Target does not support SonicRoute 2.00+ NativeControl IPC.", "native_control_ipc");
        }

        const string sentinel = "@@SYSTEM_DEFAULT@@";
        string pidStr = source.ProcessId.ToString();

        // Phase 1: Single forwarded extra sink (stabilize 1s before starting steady-state resource window)
        var (set1, _) = await control.SendControlAsync(monitor.ProcessId, "outputs-set", new[] { pidStr, sentinel, sentinel, extras[0].Id }, context.CancellationToken).ConfigureAwait(false);
        if (set1 != "ok")
        {
            await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);
            return BuildResult(context, 0, warmup, new ProcessMetricSummary { MeasurementValid = false, MeasurementError = set1 }, Array.Empty<ProcessSample>(),
                new Dictionary<string, object> { ["OutputsSetReply"] = set1 }, success: false, errorMessage: $"Failed to enable single-sink forwarding: {set1}");
        }
        await Task.Delay(1000, context.CancellationToken).ConfigureAwait(false);

        MirrorStatusSnapshot? singleStatus = null;
        MirrorStatusSnapshot? multiStatus = null;
        double splitMs = 0;
        bool dualTested = extras.Count >= 2;
        double? dualStartMs = null;
        bool dualRequested = dualTested;
        ProcessMetricSummary summary;

        try
        {
            monitor.Start();
            double half = duration / 2.0;
            await Task.Delay(TimeSpan.FromSeconds(half), context.CancellationToken).ConfigureAwait(false);
            (singleStatus, _) = await control.TryGetMirrorStatusAsync(monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);
            splitMs = monitor.WindowElapsedMs;

            // Phase 2: Dual forwarded extra sinks (if 2 secondary endpoints available)
            if (dualTested)
            {
                var (set2, _) = await control.SendControlAsync(monitor.ProcessId, "outputs-set", new[] { pidStr, sentinel, sentinel, extras[0].Id, extras[1].Id }, context.CancellationToken).ConfigureAwait(false);
                if (set2 == "ok")
                {
                    dualStartMs = monitor.WindowElapsedMs;
                    await Task.Delay(TimeSpan.FromSeconds(half), context.CancellationToken).ConfigureAwait(false);
                    (multiStatus, _) = await control.TryGetMirrorStatusAsync(monitor.ProcessId, source.ProcessId, context.CancellationToken).ConfigureAwait(false);
                }
                else
                {
                    dualTested = false;
                    await Task.Delay(TimeSpan.FromSeconds(half), context.CancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                await Task.Delay(TimeSpan.FromSeconds(half), context.CancellationToken).ConfigureAwait(false);
            }

            summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Cleanly retire mirrors before exit even on cancellation or error
            if (!monitor.Process.HasExited)
            {
                try { await control.SendControlAsync(monitor.ProcessId, "outputs-set", new[] { pidStr, sentinel, sentinel }, CancellationToken.None, 3000).ConfigureAwait(false); } catch { }
            }
        }
        var exitReceipt = await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        var snapshots = monitor.Samples;
        var singleSamples = snapshots.Where(s => !dualRequested || s.ElapsedMs <= splitMs).ToArray();
        var multiSamples = snapshots.Where(s => s.ElapsedMs >= dualStartMs).ToArray();
        bool activeVerified = !source.HasExited && MirrorTelemetry.ConfirmsSinks(singleStatus, [extras[0].Id])
            && (!dualRequested || (dualTested && MirrorTelemetry.ConfirmsSinks(multiStatus, extras.Select(e => e.Id))));

        return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["PhaseScope"] = "Stable sample interiors exclude route switch. Overall process counters include reconfiguration.",
            ["SingleSinkTarget"] = extras[0].Name,
            ["DualSinkTested"] = dualTested,
            ["SecondSinkTarget"] = dualTested ? extras[1].Name : "N/A (<2 secondary endpoints)",
            ["SingleSinkPhase"] = ProcessMetricSummary.Aggregate(singleSamples, singleSamples.Length > 1 ? (singleSamples[^1].ElapsedMs - singleSamples[0].ElapsedMs) / 1000.0 : 0),
            ["MultiSinkPhase"] = dualTested ? ProcessMetricSummary.Aggregate(multiSamples, multiSamples.Length > 1 ? (multiSamples[^1].ElapsedMs - multiSamples[0].ElapsedMs) / 1000.0 : 0) : null!,
            ["SingleMirrorStatus"] = singleStatus ?? (object)"unavailable",
            ["MultiMirrorStatus"] = multiStatus ?? (object)"not_tested",
            ["ExitReceipt"] = exitReceipt ?? (object)"unavailable"
        }, success: activeVerified, errorMessage: activeVerified ? null : "Process loopback forwarding did not report active PCM packets.");
    }
}

public sealed class AndroidSessionPerfScenario : BaseScenario
{
    public override string Id => "android_session_perf";
    public override string Name => "Isolated Full host alongside ADB probes";
    public override string Description => "Measures host resources during independent ADB echo probes. Does not establish a SonicRoute media session.";
    public override BenchmarkModule Module => BenchmarkModule.Android;
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "phone_edition", "adb_device" };
    public override IReadOnlyList<string> Tags => new[] { "android", "adb", "phone", "full-only" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "duration", Type = "number", DefaultValue = "12", Description = "稳态测量窗口时长（秒）" },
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
            return UnsupportedResult(context, "No authorized Android device detected on local ADB (127.0.0.1:5037). Connect a USB/Wi-Fi debugging device and re-run.", "adb_device");

        var targetInfo = CapabilityDetector.InspectTarget(context.TargetExecutable);
        if (!targetInfo.SupportsPhoneFeatures)
            return UnsupportedResult(context, $"Target edition '{targetInfo.Edition}' does not include Android/phone modules (Full edition required).", "phone_edition");

        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        double duration = ResolveDuration(context);
        double warmup = ResolveWarmup(context);

        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables, sampleSockets: true);
        await sandbox.VerifyReadyAsync(monitor, context.CancellationToken).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        var gcStart = await sandbox.TryProbeNativeStatusAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        monitor.Start();
        int adbProbesOk = 0, adbProbesFail = 0;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < duration && !context.CancellationToken.IsCancellationRequested)
        {
            var (ok, _, output) = await AndroidProbe.ExecuteAdbShellAsync(device.Serial, "echo sr_bench", 1500, context.CancellationToken).ConfigureAwait(false);
            if (ok && output.Trim() == "sr_bench") adbProbesOk++; else adbProbesFail++;
            await Task.Delay(500, context.CancellationToken).ConfigureAwait(false);
        }

        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, gcStart, context.CancellationToken).ConfigureAwait(false);
        await sandbox.ShutdownCleanlyAsync(control, monitor, context.CancellationToken).ConfigureAwait(false);

        return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>
        {
            ["AndroidSerial"] = device.Serial,
            ["AndroidTransport"] = device.Transport,
            ["AndroidModel"] = device.Model,
            ["AdbHealthProbesOk"] = adbProbesOk,
            ["AdbHealthProbesFailed"] = adbProbesFail,
            ["Note"] = "Interactive screen-mirror/audio-projection consent on Android requires on-device user confirmation; this measures Full host baseline with active authorized ADB device."
        }, success: adbProbesOk > 0 && adbProbesFail == 0);
    }
}

public sealed class ToolSelfOverheadScenario : BaseScenario
{
    public override string Id => "tool_self_overhead";
    public override string Name => "BenchmarkLab Self-Overhead Calibration";
    public override string Description => "Calibrates BenchmarkLab's own sampling CPU, memory, and per-sample Win32 API collection latency against a zero-work idle worker.";
    public override BenchmarkModule Module => BenchmarkModule.Self;
    public override IReadOnlyList<TestProfile> DefaultProfiles => Array.Empty<TestProfile>();
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters" };
    public override IReadOnlyList<string> Tags => new[] { "self", "calibration", "overhead" };
    public override bool RequiresTargetExecutable => false;

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        double duration = context.CustomDurationSeconds.HasValue
            ? Math.Clamp(context.CustomDurationSeconds.Value, 2.0, 600.0)
            : Math.Clamp(GetDurationSeconds(context.Tier), 2.0, 15.0);
        string selfExe = SelfExecutablePath();
        using var worker = LaunchWithLiveStream(context, selfExe, $"__worker idle {(int)((duration + 4) * 1000)}", null, measureStartupLatency: false);
        await Task.Delay(300, context.CancellationToken).ConfigureAwait(false);

        using var selfProc = Process.GetCurrentProcess();
        long selfMemBefore = selfProc.PrivateMemorySize64;
        worker.Start();
        await Task.Delay(TimeSpan.FromSeconds(duration), context.CancellationToken).ConfigureAwait(false);
        var summary = await worker.StopAsync().ConfigureAwait(false);
        worker.Kill();
        selfProc.Refresh();
        long selfMemAfter = selfProc.PrivateMemorySize64;

        var readTimes = worker.Samples.Select(s => s.CollectionDurationMs).ToArray();
        var readSeries = LatencySeries.FromSamples("Per-Sample Win32 Read Duration", "Sampler", readTimes, LatencyMeasurementMethod.DirectEndToEnd,
            notes: "Wall-clock time for one ProcessMonitor.Sample() collection cycle. Includes steady Win32 reads, excluding optional network table scans. It excludes sample storage, live streaming callbacks and report aggregation.");

        return BuildResult(context, duration, 0.3, summary, worker.Samples, new Dictionary<string, object>
        {
            ["ToolSelfCpuTotalMs"] = summary.MonitorSelfCpuTimeMs!,
            ["ToolSelfCpuMsPerSec"] = (summary.MonitorSelfCpuTimeMs / summary.DurationSeconds)!,
            ["ToolSelfPrivateMemoryMb"] = Math.Round(selfMemAfter / 1024.0 / 1024.0, 2),
            ["ToolSelfPrivateMemoryDeltaKb"] = Math.Round((selfMemAfter - selfMemBefore) / 1024.0, 1),
            ["PerSampleReadP50Ms"] = Math.Round(readSeries.P50, 3),
            ["PerSampleReadP90Ms"] = Math.Round(readSeries.P90, 3),
            ["PerSampleReadP95Ms"] = Math.Round(readSeries.P95, 3),
            ["PerSampleReadP99Ms"] = Math.Round(readSeries.P99, 3),
            ["PerSampleReadValidCount"] = readSeries.ValidSampleCount,
            ["PerSampleReadMaxMs"] = Math.Round(readSeries.Max, 3),
            ["SampleIntervalMs"] = context.SampleIntervalMs
        }, latency: new LatencyReport { PrimaryMetricName = readSeries.Name, Series = new List<LatencySeries> { readSeries } });
    }
}

public sealed class GenericProcessScenario : BaseScenario
{
    private readonly string _args;
    public string Arguments => _args;
    public GenericProcessScenario(string args = "") => _args = args;

    public override string Id => "generic_process";
    public override string Name => "Generic Process Benchmark";
    public override string Description => "Measures CPU, Memory, Threads, Handles, GDI/USER objects, and I/O for any generic Windows executable.";
    public override BenchmarkModule Module => BenchmarkModule.General;
    public override IReadOnlyList<TestProfile> DefaultProfiles => Array.Empty<TestProfile>();
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "duration", Type = "number", DefaultValue = "12", Description = "稳态测量窗口时长（秒）" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "启动预热时长（秒）" },
        new ScenarioParameterSpec { Name = "args", Type = "string", DefaultValue = "", Description = "传递给通用目标进程的命令行参数" }
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        double duration = ResolveDuration(context);
        double warmup = ResolveWarmup(context);

        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, _args, context.EnvironmentVariables);
        await Task.Delay(TimeSpan.FromSeconds(warmup), context.CancellationToken).ConfigureAwait(false);
        monitor.Start();
        await Task.Delay(TimeSpan.FromSeconds(duration), context.CancellationToken).ConfigureAwait(false);
        var summary = await monitor.StopAsync().ConfigureAwait(false);
        monitor.Kill();

        return BuildResult(context, duration, warmup, summary, monitor.Samples, new Dictionary<string, object>());
    }
}
