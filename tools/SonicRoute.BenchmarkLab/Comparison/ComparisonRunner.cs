using System.Diagnostics;
using System.Security.Cryptography;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Scenarios;
using SonicRoute.BenchmarkLab.Storage;

namespace SonicRoute.BenchmarkLab.Comparison;

public sealed class ExecutionOptions
{
    public TestProfile Profile { get; set; } = TestProfile.Standard;
    public BenchmarkTier Tier { get; set; } = BenchmarkTier.Standard;
    public int Rounds { get; set; } = 1;
    public double? CustomDurationSeconds { get; set; }
    public double? CustomWarmupSeconds { get; set; }
    public int? CustomIterations { get; set; }
    public int? CustomConcurrency { get; set; }
    public int? CustomLoadScale { get; set; }
    public int? CustomRuleCount { get; set; }
    public int? ScenarioTimeoutSeconds { get; set; }
    public int SampleIntervalMs { get; set; } = 200;
    public bool AllowDesktopInteraction { get; set; }
    public string? TargetDeviceSerial { get; set; }
    public string? TargetHost { get; set; }
    public double CpuThresholdPercent { get; set; } = 5.0;
    public double MemoryThresholdPercent { get; set; } = 10.0;
    public double LatencyThresholdPercent { get; set; } = 15.0;
    public double BaselineMaxAgeDays { get; set; } = 7.0;
    public CapabilityReport? Capabilities { get; set; }
    public Action<string>? Logger { get; set; }
    public Action<int, int, int, string, string, string>? OnProgress { get; set; } // completedSteps, totalSteps, round, scenarioId, side, phase
    public Action<ProcessSample>? OnLiveSample { get; set; }
}

public sealed class BenchmarkRunner
{
    public static Task<Dictionary<string, ProcessMetricSummary>> RunSuiteAsync(
        string targetPath,
        IReadOnlyList<IBenchmarkScenario> scenarios,
        BenchmarkTier tier,
        int rounds,
        double? customDurationSeconds,
        Action<string>? logger,
        CancellationToken token,
        List<ScenarioResult>? evidence = null,
        int sampleIntervalMs = 200,
        double? customWarmupSeconds = null)
    {
        var opts = new ExecutionOptions
        {
            Tier = tier,
            Rounds = rounds,
            CustomDurationSeconds = customDurationSeconds,
            CustomWarmupSeconds = customWarmupSeconds,
            SampleIntervalMs = sampleIntervalMs,
            Logger = logger
        };
        return RunSuiteAsync(targetPath, scenarios, opts, token, evidence);
    }

    public static async Task<Dictionary<string, ProcessMetricSummary>> RunSuiteAsync(
        string targetPath,
        IReadOnlyList<IBenchmarkScenario> scenarios,
        ExecutionOptions options,
        CancellationToken token,
        List<ScenarioResult>? evidence = null)
    {
        var resultsByScenario = new Dictionary<string, List<ProcessMetricSummary>>();
        var unsupportedScenarios = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int totalSteps = options.Rounds * scenarios.Count;
        int completedSteps = 0;

        for (int r = 1; r <= options.Rounds; r++)
        {
            options.Logger?.Invoke($"--- Running Target Round {r}/{options.Rounds} ---");

            foreach (var scenario in scenarios)
            {
                token.ThrowIfCancellationRequested();

                if (unsupportedScenarios.Contains(scenario.Id))
                {
                    completedSteps++;
                    options.OnProgress?.Invoke(completedSteps, totalSteps, r, scenario.Id, "Candidate", "Skipped");
                    continue;
                }

                options.OnProgress?.Invoke(completedSteps, totalSteps, r, scenario.Id, "Candidate", "Measuring");
                options.Logger?.Invoke($"Executing scenario '{scenario.Name}' [{scenario.Category}] (Profile={options.Profile})...");
                var context = CreateContext(targetPath, options, token);
                var scenarioResult = await RunScenarioAsync(scenario, context).ConfigureAwait(false);
                evidence?.Add(scenarioResult);

                if (scenarioResult.ExecutionState == ScenarioExecutionState.Unsupported)
                {
                    unsupportedScenarios.Add(scenario.Id);
                    options.Logger?.Invoke($"[{scenario.Id}] Marked Unsupported; skipping remaining rounds for this scenario.");
                }

                if (!resultsByScenario.ContainsKey(scenario.Id))
                    resultsByScenario[scenario.Id] = new List<ProcessMetricSummary>();
                resultsByScenario[scenario.Id].Add(scenarioResult.Metrics);

                completedSteps++;
                options.OnProgress?.Invoke(completedSteps, totalSteps, r, scenario.Id, "Candidate", "Cooldown");

                if (completedSteps < totalSteps)
                    await Task.Delay(500, token).ConfigureAwait(false);
            }
        }

        return resultsByScenario.ToDictionary(kvp => kvp.Key, kvp => AverageSummaries(kvp.Value));
    }

    internal static BenchmarkContext CreateContext(string targetPath, ExecutionOptions options, CancellationToken token) => new()
    {
        TargetExecutable = targetPath,
        Profile = options.Profile,
        Tier = options.Tier,
        CustomDurationSeconds = options.CustomDurationSeconds,
        CustomWarmupSeconds = options.CustomWarmupSeconds,
        CustomIterations = options.CustomIterations,
        CustomConcurrency = options.CustomConcurrency,
        CustomLoadScale = options.CustomLoadScale,
        CustomRuleCount = options.CustomRuleCount,
        ScenarioTimeoutSeconds = options.ScenarioTimeoutSeconds,
        SampleIntervalMs = options.SampleIntervalMs,
        AllowDesktopInteraction = options.AllowDesktopInteraction,
        TargetDeviceSerial = options.TargetDeviceSerial,
        TargetHost = options.TargetHost,
        Capabilities = options.Capabilities,
        CancellationToken = token,
        LogMessage = options.Logger,
        OnLiveSample = options.OnLiveSample
    };

    internal static async Task<ScenarioResult> RunScenarioAsync(IBenchmarkScenario scenario, BenchmarkContext context)
    {
        var started = DateTime.UtcNow;
        int timeoutSec = context.ScenarioTimeoutSeconds
            ?? Math.Clamp((int)Math.Ceiling(((context.CustomWarmupSeconds ?? scenario.GetWarmupSeconds(context.Tier))
                + (context.CustomDurationSeconds ?? scenario.GetDurationSeconds(context.Tier))) * 4.0 + 120.0), 120, 7200);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        var runContext = context.WithCancellationToken(timeoutCts.Token);

        ScenarioResult result;
        try
        {
            result = await scenario.RunAsync(runContext).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            result = new ScenarioResult
            {
                ScenarioId = scenario.Id,
                ScenarioName = scenario.Name,
                Category = scenario.Category,
                Module = scenario.Module,
                Methodology = scenario.Methodology,
                ExecutionState = ScenarioExecutionState.Failed,
                TargetPath = context.TargetExecutable,
                Profile = context.Profile,
                Tier = context.Tier,
                Success = false,
                ErrorMessage = $"Scenario '{scenario.Id}' timed out after {timeoutSec}s."
            };
        }
        catch (Exception error)
        {
            result = new ScenarioResult
            {
                ScenarioId = scenario.Id,
                ScenarioName = scenario.Name,
                Category = scenario.Category,
                Module = scenario.Module,
                Methodology = scenario.Methodology,
                ExecutionState = ScenarioExecutionState.Failed,
                TargetPath = context.TargetExecutable,
                Profile = context.Profile,
                Tier = context.Tier,
                Success = false,
                ErrorMessage = error.ToString()
            };
        }

        result.StartedUtc = started;
        result.CompletedUtc = DateTime.UtcNow;
        result.SampleIntervalMs = context.SampleIntervalMs;
        result.Category = scenario.Category;
        result.Module = scenario.Module;
        try
        {
            if (File.Exists(context.TargetExecutable))
                result.TargetVersion = FileVersionInfo.GetVersionInfo(context.TargetExecutable).FileVersion ?? "";
        }
        catch { }

        if (result.ExecutionState == ScenarioExecutionState.Unsupported)
        {
            result.Success = false;
            result.Metrics.MeasurementValid = false;
            return result;
        }

        if (!result.Metrics.MeasurementValid || result.Metrics.ProcessExitedDuringMeasurement || result.Metrics.SampleCount < 3 || result.Metrics.DurationSeconds < 0.5)
        {
            result.Success = false;
            if (result.ExecutionState == ScenarioExecutionState.Completed)
                result.ExecutionState = ScenarioExecutionState.EvidenceInsufficient;
            result.ErrorMessage ??= result.Metrics.MeasurementError ?? "Process exited or insufficient samples collected.";
        }
        if (!result.Success)
        {
            result.Metrics.MeasurementValid = false;
            result.Metrics.MeasurementError = result.ErrorMessage ?? "Scenario workload was not verified.";
            if (result.ExecutionState == ScenarioExecutionState.Completed)
                result.ExecutionState = ScenarioExecutionState.Failed;
        }
        return result;
    }

    public static ProcessMetricSummary AverageSummaries(IReadOnlyList<ProcessMetricSummary> summaries)
    {
        if (summaries == null || summaries.Count == 0)
            return new ProcessMetricSummary { MeasurementValid = false, MeasurementError = "No rounds." };
        if (summaries.Count == 1) return summaries[0];

        var gcValid = summaries.Where(s => s.GcTelemetry?.Available == true).Select(s => s.GcTelemetry!).ToList();
        var privWsValid = summaries.Where(s => s.PrivateWorkingSetBytes != null).Select(s => s.PrivateWorkingSetBytes!).ToList();
        var cpuCyclesValid = summaries.Where(s => s.TotalCpuCycles.HasValue).Select(s => s.TotalCpuCycles!.Value).ToList();
        var tcpValid = summaries.Where(s => s.MaxTcpSockets.HasValue).Select(s => s.MaxTcpSockets!.Value).ToList();
        var udpValid = summaries.Where(s => s.MaxUdpSockets.HasValue).Select(s => s.MaxUdpSockets!.Value).ToList();
        var respValid = summaries.Where(s => s.ResponseLatencyMs.HasValue).Select(s => s.ResponseLatencyMs!.Value).ToList();
        var sqValid = summaries.Where(s => s.SamplingQuality != null).Select(s => s.SamplingQuality!).ToList();

        string joinedError = string.Join("; ", summaries
            .Where(s => !s.MeasurementValid || s.ProcessExitedDuringMeasurement)
            .Select(s => string.IsNullOrWhiteSpace(s.MeasurementError) ? "Process exited." : s.MeasurementError)
            .Distinct());
        string? normalizedError = string.IsNullOrWhiteSpace(joinedError) ? null : joinedError;

        var aggregatedSq = new SamplingQuality
        {
            RequestedIntervalMs = sqValid.FirstOrDefault()?.RequestedIntervalMs ?? 200,
            IntervalsMs = sqValid.Count > 0 ? new MetricStatistics
            {
                Count = (int)Math.Round(sqValid.Average(q => q.IntervalsMs.Count)),
                Mean = sqValid.Average(q => q.IntervalsMs.Mean),
                Median = sqValid.Average(q => q.IntervalsMs.Median),
                P90 = sqValid.Average(q => q.IntervalsMs.P90),
                P95 = sqValid.Average(q => q.IntervalsMs.P95),
                P99 = sqValid.Average(q => q.IntervalsMs.P99),
                Min = sqValid.Min(q => q.IntervalsMs.Min),
                Max = sqValid.Max(q => q.IntervalsMs.Max)
            } : new MetricStatistics(),
            DelayedIntervalCount = sqValid.Sum(q => q.DelayedIntervalCount),
            DelayedTimeFraction = sqValid.Count > 0 ? sqValid.Average(q => q.DelayedTimeFraction) : 0,
            SuitableForComparison = summaries.All(s => s.SamplingQuality?.SuitableForComparison != false),
            Warnings = sqValid.SelectMany(q => q.Warnings).Distinct().ToList()
        };

        var result = new ProcessMetricSummary
        {
            DurationSeconds = summaries.Average(s => s.DurationSeconds),
            SamplingQuality = aggregatedSq,
            MeasurementValid = summaries.All(s => s.MeasurementValid && !s.ProcessExitedDuringMeasurement),
            MeasurementError = normalizedError,
            ProcessExitedDuringMeasurement = summaries.Any(s => s.ProcessExitedDuringMeasurement),
            SampleCount = (int)Math.Round(summaries.Average(s => s.SampleCount)),
            TotalCpuTimeMs = summaries.Average(s => s.TotalCpuTimeMs),
            UserCpuTimeMs = summaries.Average(s => s.UserCpuTimeMs),
            KernelCpuTimeMs = summaries.Average(s => s.KernelCpuTimeMs),
            TotalCpuCycles = cpuCyclesValid.Count > 0 ? (ulong)Math.Round(cpuCyclesValid.Average(c => (double)c)) : null,
            CpuPercentMachine = new MetricStatistics
            {
                Count = (int)Math.Round(summaries.Average(s => s.CpuPercentMachine.Count)),
                Mean = summaries.Average(s => s.CpuPercentMachine.Mean),
                Median = summaries.Average(s => s.CpuPercentMachine.Median),
                P90 = summaries.Average(s => s.CpuPercentMachine.P90),
                P95 = summaries.Average(s => s.CpuPercentMachine.P95),
                P99 = summaries.Average(s => s.CpuPercentMachine.P99),
                Min = summaries.Min(s => s.CpuPercentMachine.Min),
                Max = summaries.Max(s => s.CpuPercentMachine.Max),
                StandardDeviation = summaries.Average(s => s.CpuPercentMachine.StandardDeviation)
            },
            CpuPercentPerCore = new MetricStatistics
            {
                Count = (int)Math.Round(summaries.Average(s => s.CpuPercentPerCore.Count)),
                Mean = summaries.Average(s => s.CpuPercentPerCore.Mean),
                Median = summaries.Average(s => s.CpuPercentPerCore.Median),
                P90 = summaries.Average(s => s.CpuPercentPerCore.P90),
                P95 = summaries.Average(s => s.CpuPercentPerCore.P95),
                P99 = summaries.Average(s => s.CpuPercentPerCore.P99),
                Min = summaries.Min(s => s.CpuPercentPerCore.Min),
                Max = summaries.Max(s => s.CpuPercentPerCore.Max),
                StandardDeviation = summaries.Average(s => s.CpuPercentPerCore.StandardDeviation)
            },
            WorkingSetBytes = new MetricStatistics
            {
                Count = (int)Math.Round(summaries.Average(s => s.WorkingSetBytes.Count)),
                Mean = summaries.Average(s => s.WorkingSetBytes.Mean),
                Median = summaries.Average(s => s.WorkingSetBytes.Median),
                P90 = summaries.Average(s => s.WorkingSetBytes.P90),
                P95 = summaries.Average(s => s.WorkingSetBytes.P95),
                P99 = summaries.Average(s => s.WorkingSetBytes.P99),
                Min = summaries.Min(s => s.WorkingSetBytes.Min),
                Max = summaries.Max(s => s.WorkingSetBytes.Max),
                StandardDeviation = summaries.Average(s => s.WorkingSetBytes.StandardDeviation)
            },
            PeakWorkingSetBytes = summaries.Max(s => s.PeakWorkingSetBytes),
            WindowMaxWorkingSetBytes = summaries.Max(s => s.WindowMaxWorkingSetBytes),
            PrivateBytes = new MetricStatistics
            {
                Count = (int)Math.Round(summaries.Average(s => s.PrivateBytes.Count)),
                Mean = summaries.Average(s => s.PrivateBytes.Mean),
                Median = summaries.Average(s => s.PrivateBytes.Median),
                P90 = summaries.Average(s => s.PrivateBytes.P90),
                P95 = summaries.Average(s => s.PrivateBytes.P95),
                P99 = summaries.Average(s => s.PrivateBytes.P99),
                Min = summaries.Min(s => s.PrivateBytes.Min),
                Max = summaries.Max(s => s.PrivateBytes.Max),
                Delta = summaries.Average(s => s.PrivateBytes.Delta),
                TrendDelta = summaries.Average(s => s.PrivateBytes.TrendDelta),
                TrendPerSecond = summaries.Average(s => s.PrivateBytes.TrendPerSecond),
                LinearSlopePerSecond = summaries.Average(s => s.PrivateBytes.LinearSlopePerSecond),
                LinearSlopeR2 = 0, // Do not average R^2 across independent rounds
                StandardDeviation = summaries.Average(s => s.PrivateBytes.StandardDeviation)
            },
            PrivateWorkingSetBytes = privWsValid.Count > 0 ? new MetricStatistics
            {
                Count = (int)Math.Round(privWsValid.Average(m => m.Count)),
                Mean = privWsValid.Average(m => m.Mean),
                Median = privWsValid.Average(m => m.Median),
                P90 = privWsValid.Average(m => m.P90),
                P95 = privWsValid.Average(m => m.P95),
                P99 = privWsValid.Average(m => m.P99),
                Min = privWsValid.Min(m => m.Min),
                Max = privWsValid.Max(m => m.Max),
                Delta = privWsValid.Average(m => m.Delta),
                TrendDelta = privWsValid.Average(m => m.TrendDelta),
                TrendPerSecond = privWsValid.Average(m => m.TrendPerSecond),
                LinearSlopePerSecond = privWsValid.Average(m => m.LinearSlopePerSecond),
                StandardDeviation = privWsValid.Average(m => m.StandardDeviation)
            } : null,
            PageFaultDelta = (uint)Math.Round(summaries.Average(s => (double)s.PageFaultDelta)),
            ThreadCount = new MetricStatistics
            {
                Count = (int)Math.Round(summaries.Average(s => s.ThreadCount.Count)),
                Mean = summaries.Average(s => s.ThreadCount.Mean),
                Median = summaries.Average(s => s.ThreadCount.Median),
                P90 = summaries.Average(s => s.ThreadCount.P90),
                P95 = summaries.Average(s => s.ThreadCount.P95),
                P99 = summaries.Average(s => s.ThreadCount.P99),
                Min = summaries.Min(s => s.ThreadCount.Min),
                Max = summaries.Max(s => s.ThreadCount.Max),
                TrendPerSecond = summaries.Average(s => s.ThreadCount.TrendPerSecond),
                LinearSlopePerSecond = summaries.Average(s => s.ThreadCount.LinearSlopePerSecond),
                StandardDeviation = summaries.Average(s => s.ThreadCount.StandardDeviation)
            },
            HandleCount = new MetricStatistics
            {
                Count = (int)Math.Round(summaries.Average(s => s.HandleCount.Count)),
                Mean = summaries.Average(s => s.HandleCount.Mean),
                Median = summaries.Average(s => s.HandleCount.Median),
                P90 = summaries.Average(s => s.HandleCount.P90),
                P95 = summaries.Average(s => s.HandleCount.P95),
                P99 = summaries.Average(s => s.HandleCount.P99),
                Min = summaries.Min(s => s.HandleCount.Min),
                Max = summaries.Max(s => s.HandleCount.Max),
                TrendPerSecond = summaries.Average(s => s.HandleCount.TrendPerSecond),
                LinearSlopePerSecond = summaries.Average(s => s.HandleCount.LinearSlopePerSecond),
                StandardDeviation = summaries.Average(s => s.HandleCount.StandardDeviation)
            },
            GdiObjectCount = new MetricStatistics
            {
                Count = (int)Math.Round(summaries.Average(s => s.GdiObjectCount.Count)),
                Mean = summaries.Average(s => s.GdiObjectCount.Mean),
                Median = summaries.Average(s => s.GdiObjectCount.Median),
                P90 = summaries.Average(s => s.GdiObjectCount.P90),
                P95 = summaries.Average(s => s.GdiObjectCount.P95),
                P99 = summaries.Average(s => s.GdiObjectCount.P99),
                Min = summaries.Min(s => s.GdiObjectCount.Min),
                Max = summaries.Max(s => s.GdiObjectCount.Max),
                LinearSlopePerSecond = summaries.Average(s => s.GdiObjectCount.LinearSlopePerSecond),
                StandardDeviation = summaries.Average(s => s.GdiObjectCount.StandardDeviation)
            },
            UserObjectCount = new MetricStatistics
            {
                Count = (int)Math.Round(summaries.Average(s => s.UserObjectCount.Count)),
                Mean = summaries.Average(s => s.UserObjectCount.Mean),
                Median = summaries.Average(s => s.UserObjectCount.Median),
                P90 = summaries.Average(s => s.UserObjectCount.P90),
                P95 = summaries.Average(s => s.UserObjectCount.P95),
                P99 = summaries.Average(s => s.UserObjectCount.P99),
                Min = summaries.Min(s => s.UserObjectCount.Min),
                Max = summaries.Max(s => s.UserObjectCount.Max),
                LinearSlopePerSecond = summaries.Average(s => s.UserObjectCount.LinearSlopePerSecond),
                StandardDeviation = summaries.Average(s => s.UserObjectCount.StandardDeviation)
            },
            IoReadBytesTotal = (ulong)Math.Round(summaries.Average(s => (double)s.IoReadBytesTotal)),
            IoWriteBytesTotal = (ulong)Math.Round(summaries.Average(s => (double)s.IoWriteBytesTotal)),
            IoReadOpsTotal = (ulong)Math.Round(summaries.Average(s => (double)s.IoReadOpsTotal)),
            IoWriteOpsTotal = (ulong)Math.Round(summaries.Average(s => (double)s.IoWriteOpsTotal)),
            MaxTcpSockets = tcpValid.Count > 0 ? tcpValid.Max() : null,
            MaxUdpSockets = udpValid.Count > 0 ? udpValid.Max() : null,
            StartupLatencyMs = summaries.Any(s => s.StartupLatencyMs.HasValue) ? summaries.Where(s => s.StartupLatencyMs.HasValue).Average(s => s.StartupLatencyMs!.Value) : null,
            ResponseLatencyMs = respValid.Count > 0 ? respValid.Average() : null,
            MonitorSelfCpuTimeMs = summaries.Average(s => s.MonitorSelfCpuTimeMs),
            SamplerReadOverheadMeanMs = summaries.Average(s => s.SamplerReadOverheadMeanMs),
            GcTelemetry = gcValid.Count > 0 ? new GcTelemetrySummary
            {
                Available = true,
                Source = gcValid[0].Source,
                StartAllocatedBytes = (long)Math.Round(gcValid.Average(g => (double)g.StartAllocatedBytes)),
                EndAllocatedBytes = (long)Math.Round(gcValid.Average(g => (double)g.EndAllocatedBytes)),
                AllocatedBytesPerSecond = gcValid.Average(g => g.AllocatedBytesPerSecond),
                StartManagedHeapBytes = (long)Math.Round(gcValid.Average(g => (double)g.StartManagedHeapBytes)),
                EndManagedHeapBytes = (long)Math.Round(gcValid.Average(g => (double)g.EndManagedHeapBytes)),
                LastGcHeapBytes = (long)Math.Round(gcValid.Average(g => (double)g.LastGcHeapBytes)),
                Gen0CollectionsDelta = (int)Math.Round(gcValid.Average(g => g.Gen0CollectionsDelta)),
                Gen1CollectionsDelta = (int)Math.Round(gcValid.Average(g => g.Gen1CollectionsDelta)),
                Gen2CollectionsDelta = (int)Math.Round(gcValid.Average(g => g.Gen2CollectionsDelta)),
                UiMessagesDelta = (long)Math.Round(gcValid.Average(g => (double)g.UiMessagesDelta)),
                UiDispatchesDelta = (long)Math.Round(gcValid.Average(g => (double)g.UiDispatchesDelta)),
                TimerFiresDelta = (long)Math.Round(gcValid.Average(g => (double)g.TimerFiresDelta)),
                SystemEventsDelta = (long)Math.Round(gcValid.Average(g => (double)g.SystemEventsDelta))
            } : null
        };
        if (gcValid.Count > 0)
            result.ManagedMemoryNotes = $"Averaged across {gcValid.Count} round(s) via {gcValid[0].Source}: Allocated/s={result.GcTelemetry!.AllocatedBytesPerSecond / 1024.0:F1} KB/s, EndManagedHeap={result.GcTelemetry.EndManagedHeapBytes / 1048576.0:F2} MB.";
        return result;
    }
}

public sealed class ComparisonRunner
{
    public static Task<SuiteComparisonResult> RunComparisonAsync(
        string baselineTarget,
        string candidateTarget,
        IReadOnlyList<IBenchmarkScenario> scenarios,
        BenchmarkTier tier = BenchmarkTier.Standard,
        int rounds = 3,
        double? customDurationSeconds = null,
        double cpuThresholdPercent = 5.0,
        double memoryThresholdPercent = 10.0,
        Action<string>? logger = null,
        CancellationToken token = default,
        int sampleIntervalMs = 200,
        double? customWarmupSeconds = null,
        double baselineMaxAgeDays = 7)
    {
        var opts = new ExecutionOptions
        {
            Tier = tier,
            Rounds = rounds,
            CustomDurationSeconds = customDurationSeconds,
            CustomWarmupSeconds = customWarmupSeconds,
            CpuThresholdPercent = cpuThresholdPercent,
            MemoryThresholdPercent = memoryThresholdPercent,
            SampleIntervalMs = sampleIntervalMs,
            BaselineMaxAgeDays = baselineMaxAgeDays,
            Logger = logger
        };
        return RunComparisonAsync(baselineTarget, candidateTarget, scenarios, opts, token);
    }

    public static async Task<SuiteComparisonResult> RunComparisonAsync(
        string baselineTarget,
        string candidateTarget,
        IReadOnlyList<IBenchmarkScenario> scenarios,
        ExecutionOptions options,
        CancellationToken token = default)
    {
        var protocol = MeasurementProtocol.Create(scenarios, options.Tier, options.CustomDurationSeconds, options.SampleIntervalMs,
            options.CustomWarmupSeconds, options.Profile, options.CustomIterations, options.CustomConcurrency, options.CustomLoadScale);
        foreach (var sp in protocol.Scenarios.Values)
        {
            sp.RuleCount = options.CustomRuleCount;
            sp.AllowDesktopInteraction = options.AllowDesktopInteraction;
            sp.TargetDeviceSerial = options.TargetDeviceSerial;
            sp.TargetHost = options.TargetHost;
        }

        var suiteResult = new SuiteComparisonResult
        {
            BaselineTarget = baselineTarget,
            CandidateTarget = candidateTarget,
            Rounds = options.Rounds,
            Profile = options.Profile.ToString(),
            Categories = scenarios.Select(s => s.Category.ToString()).Distinct().ToList(),
            Protocol = protocol,
            Environment = SystemEnvironmentInfo.CaptureCurrent()
        };
        if (options.Rounds < 1 || scenarios.Count == 0)
            throw new ArgumentException("At least one round and one scenario are required.");

        suiteResult.CandidateSha256 = ComputeFileSha256(candidateTarget);
        suiteResult.CandidateFiles = CaptureTargetFiles(candidateTarget);

        var storedBaseline = BaselineStore.Load(baselineTarget);
        if (storedBaseline != null)
        {
            suiteResult.UsesStoredBaseline = true;
            suiteResult.BaselineSavedUtc = storedBaseline.SavedUtc;
            suiteResult.BaselineMaxAgeDays = options.BaselineMaxAgeDays;
            suiteResult.BaselineSha256 = storedBaseline.ExeSha256;
            suiteResult.BaselineFiles = storedBaseline.TargetFiles;
            options.Logger?.Invoke($"Loaded stored baseline '{baselineTarget}' (Saved on {storedBaseline.SavedUtc:yyyy-MM-dd HH:mm:ss} UTC).");
            suiteResult.BaselineVersion = storedBaseline.Version;
            suiteResult.CandidateVersion = GetFileVersion(candidateTarget);

            if (!suiteResult.Environment.IsCompatibleWith(storedBaseline.Environment, out string compatWarning))
            {
                options.Logger?.Invoke($"[WARNING] {compatWarning}");
                suiteResult.Limitations.Add(compatWarning);
            }

            var runs = new List<ScenarioResult>();
            Dictionary<string, ProcessMetricSummary> candidateSummaries;
            try
            {
                candidateSummaries = await BenchmarkRunner.RunSuiteAsync(candidateTarget, scenarios, options, token, runs).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                suiteResult.PartialResult = true;
                suiteResult.Limitations.Add("Historical baseline comparison canceled mid-execution; partial collected evidence is preserved and cannot pass regression gating.");
                candidateSummaries = runs.GroupBy(r => r.ScenarioId)
                    .ToDictionary(g => g.Key, g => BenchmarkRunner.AverageSummaries(g.Select(x => x.Metrics).ToList()));
            }

            suiteResult.BaselineRounds = storedBaseline.Rounds;
            suiteResult.CandidateRounds = runs.GroupBy(r => r.ScenarioId).ToDictionary(g => g.Key, g => g.Select(r => r.Metrics).ToList());
            var roundCounter = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            suiteResult.Runs = runs.Select((r, i) =>
            {
                int roundNum = roundCounter.TryGetValue(r.ScenarioId, out int prev) ? prev + 1 : 1;
                roundCounter[r.ScenarioId] = roundNum;
                return new BenchmarkRunEvidence { Side = "Candidate", Round = roundNum, Order = i + 1, Result = r };
            }).ToList();

            EvaluateComparison(
                suiteResult, scenarios, storedBaseline.Scenarios, candidateSummaries, options,
                storedBaseline.LatencyReports, storedBaseline.StabilityReports,
                storedBaseline.LatencyRounds, storedBaseline.StabilityRounds);

            bool schemaOk = storedBaseline.SchemaVersion is 3 or 4 or 5;
            if (!suiteResult.Environment.IsCompatibleWith(storedBaseline.Environment, out _) || !schemaOk
                || !suiteResult.Protocol.IsCompatibleWith(storedBaseline.Protocol)
                || !BaselinePolicy.IsFresh(storedBaseline.SavedUtc, DateTime.UtcNow, options.BaselineMaxAgeDays))
            {
                if (!BaselinePolicy.IsFresh(storedBaseline.SavedUtc, DateTime.UtcNow, options.BaselineMaxAgeDays))
                    suiteResult.Limitations.Add($"Historical baseline timestamp {storedBaseline.SavedUtc:O} exceeds the {options.BaselineMaxAgeDays} day freshness policy or is invalid/future-dated.");
                suiteResult.Limitations.Add("Historical baseline environment/protocol/tier/duration is incompatible or lacks complete round evidence; it is readable but not a valid regression gate.");
                suiteResult.OverallVerdict = OverallVerdict.Inconclusive;
                foreach (var result in suiteResult.Scenarios)
                {
                    result.Verdict = OverallVerdict.Inconclusive;
                    foreach (var metric in result.MetricComparisons) metric.Verdict = MetricVerdict.Inconclusive;
                }
                suiteResult.RegressionsSummary.Clear();
                suiteResult.ImprovementsSummary.Clear();
            }
            if (suiteResult.PartialResult) suiteResult.OverallVerdict = OverallVerdict.Inconclusive;
            FinalizeSourceIdentity(suiteResult, candidateTarget, suiteResult.CandidateFiles);
            suiteResult.DecisionReadiness = DecisionReadiness.Assess(suiteResult);
            return suiteResult;
        }

        if (!File.Exists(baselineTarget)) throw new FileNotFoundException($"Baseline executable not found: {baselineTarget}");
        if (!File.Exists(candidateTarget)) throw new FileNotFoundException($"Candidate executable not found: {candidateTarget}");

        suiteResult.BaselineVersion = GetFileVersion(baselineTarget);
        suiteResult.CandidateVersion = GetFileVersion(candidateTarget);
        suiteResult.BaselineSha256 = ComputeFileSha256(baselineTarget);
        suiteResult.BaselineFiles = CaptureTargetFiles(baselineTarget);
        suiteResult.IsAaControl = SameFiles(suiteResult.BaselineFiles, suiteResult.CandidateFiles);
        if (suiteResult.IsAaControl)
            suiteResult.Limitations.Add("A/A control: both executable SHA256 hashes match. Differences describe test repeatability, not a product optimization.");

        var baselineRounds = new Dictionary<string, List<ProcessMetricSummary>>();
        var candidateRounds = new Dictionary<string, List<ProcessMetricSummary>>();
        var unsupportedScenarios = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int totalSteps = options.Rounds * scenarios.Count * 2;
        int completedSteps = 0;

        try
        {
            for (int r = 1; r <= options.Rounds; r++)
            {
                bool baselineFirst = r % 2 != 0;
                string firstTarget = baselineFirst ? baselineTarget : candidateTarget;
                string secondTarget = baselineFirst ? candidateTarget : baselineTarget;
                string firstName = baselineFirst ? "Baseline" : "Candidate";
                string secondName = baselineFirst ? "Candidate" : "Baseline";

                options.Logger?.Invoke($"\n=== Round {r}/{options.Rounds} (Order: {firstName} -> {secondName}) ===");

                foreach (var scenario in scenarios)
                {
                    token.ThrowIfCancellationRequested();
                    if (unsupportedScenarios.Contains(scenario.Id))
                    {
                        completedSteps += 2;
                        options.OnProgress?.Invoke(completedSteps, totalSteps, r, scenario.Id, secondName, "Skipped");
                        continue;
                    }

                    options.OnProgress?.Invoke(completedSteps, totalSteps, r, scenario.Id, firstName, "Measuring");
                    var firstRes = await RunSingleSideAsync(firstTarget, baselineFirst ? baselineRounds : candidateRounds, scenario, options, token, suiteResult.Runs, r, firstName).ConfigureAwait(false);
                    completedSteps++;

                    if (firstRes.ExecutionState == ScenarioExecutionState.Unsupported)
                    {
                        unsupportedScenarios.Add(scenario.Id);
                        completedSteps++;
                        options.Logger?.Invoke($"[{scenario.Id}] Marked Unsupported on {firstName}; short-circuiting opposite side and remaining rounds.");
                        options.OnProgress?.Invoke(completedSteps, totalSteps, r, scenario.Id, secondName, "Skipped");
                        continue;
                    }

                    options.OnProgress?.Invoke(completedSteps, totalSteps, r, scenario.Id, secondName, "Cooldown");
                    await Task.Delay(1200, token).ConfigureAwait(false);

                    options.OnProgress?.Invoke(completedSteps, totalSteps, r, scenario.Id, secondName, "Measuring");
                    var secondRes = await RunSingleSideAsync(secondTarget, baselineFirst ? candidateRounds : baselineRounds, scenario, options, token, suiteResult.Runs, r, secondName).ConfigureAwait(false);
                    completedSteps++;

                    if (secondRes.ExecutionState == ScenarioExecutionState.Unsupported)
                    {
                        unsupportedScenarios.Add(scenario.Id);
                        options.Logger?.Invoke($"[{scenario.Id}] Marked Unsupported on {secondName}; short-circuiting remaining rounds.");
                    }
                }

                if (r < options.Rounds)
                    await Task.Delay(1500, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            suiteResult.PartialResult = true;
            suiteResult.Limitations.Add("Run canceled mid-execution; partial collected evidence is preserved and cannot pass regression gating.");
        }

        suiteResult.BaselineRounds = baselineRounds;
        suiteResult.CandidateRounds = candidateRounds;
        var avgBaseline = baselineRounds.ToDictionary(k => k.Key, v => BenchmarkRunner.AverageSummaries(v.Value));
        var avgCandidate = candidateRounds.ToDictionary(k => k.Key, v => BenchmarkRunner.AverageSummaries(v.Value));

        EvaluateComparison(suiteResult, scenarios, avgBaseline, avgCandidate, options);
        if (suiteResult.PartialResult) suiteResult.OverallVerdict = OverallVerdict.Inconclusive;
        FinalizeSourceIdentity(suiteResult, baselineTarget, suiteResult.BaselineFiles);
        FinalizeSourceIdentity(suiteResult, candidateTarget, suiteResult.CandidateFiles);
        suiteResult.DecisionReadiness = DecisionReadiness.Assess(suiteResult);
        return suiteResult;
    }

    private static async Task<ScenarioResult> RunSingleSideAsync(
        string targetPath,
        Dictionary<string, List<ProcessMetricSummary>> collector,
        IBenchmarkScenario scenario,
        ExecutionOptions options,
        CancellationToken token,
        List<BenchmarkRunEvidence> evidence,
        int round,
        string side)
    {
        var context = BenchmarkRunner.CreateContext(targetPath, options, token);
        var res = await BenchmarkRunner.RunScenarioAsync(scenario, context).ConfigureAwait(false);
        evidence.Add(new BenchmarkRunEvidence { Round = round, Side = side, Order = evidence.Count + 1, Result = res });
        if (!collector.ContainsKey(scenario.Id)) collector[scenario.Id] = new List<ProcessMetricSummary>();
        collector[scenario.Id].Add(res.Metrics);
        await Task.Delay(600, token).ConfigureAwait(false);
        return res;
    }

    public static LatencyReport? AggregateLatencyReports(IReadOnlyList<LatencyReport> reports)
    {
        if (reports == null || reports.Count == 0) return null;
        if (reports.Count == 1) return reports[0];

        string primaryName = reports[0].PrimaryMetricName;
        var orderedNames = reports.SelectMany(r => r.Series.Select(s => s.Name)).Distinct().ToList();
        var aggregatedSeries = new List<LatencySeries>();

        foreach (string seriesName in orderedNames)
        {
            var matching = reports.SelectMany(r => r.Series).Where(s => s.Name == seriesName).ToList();
            if (matching.Count == 0) continue;
            var first = matching[0];
            var allSamples = matching.SelectMany(s => s.SamplesMs).ToList();
            int totalDropped = matching.Sum(s => s.DroppedSampleCount);
            var validOffsets = matching.Where(s => s.ClockOffsetMs.HasValue).Select(s => s.ClockOffsetMs!.Value).ToList();
            var validUnc = matching.Where(s => s.ClockUncertaintyMs.HasValue).Select(s => s.ClockUncertaintyMs!.Value).ToList();

            var agg = LatencySeries.FromSamples(
                first.Name,
                first.Stage,
                allSamples,
                first.Method,
                totalDropped,
                first.ClockDomain,
                validOffsets.Count > 0 ? validOffsets.Average() : null,
                validUnc.Count > 0 ? validUnc.Average() : null,
                first.Notes);
            aggregatedSeries.Add(agg);
        }

        var stages = new List<LatencyStageBreakdown>();
        var stageNames = reports.SelectMany(r => r.Stages.Select(s => s.StageName)).Distinct().ToList();
        foreach (string stageName in stageNames)
        {
            var matchingSeries = aggregatedSeries.FirstOrDefault(s => s.Name == stageName);
            if (matchingSeries != null)
            {
                stages.Add(new LatencyStageBreakdown
                {
                    StageName = matchingSeries.Name,
                    Method = matchingSeries.Method,
                    MedianMs = matchingSeries.P50,
                    P95Ms = matchingSeries.P95,
                    P99Ms = matchingSeries.P99,
                    MeanMs = matchingSeries.Mean,
                    Notes = matchingSeries.Notes
                });
                continue;
            }
            var matchingStages = reports.SelectMany(r => r.Stages).Where(s => s.StageName == stageName).ToList();
            if (matchingStages.Count == 0) continue;
            var firstStage = matchingStages[0];
            stages.Add(new LatencyStageBreakdown
            {
                StageName = firstStage.StageName,
                Method = firstStage.Method,
                MedianMs = matchingStages.Any(s => s.MedianMs.HasValue) ? matchingStages.Where(s => s.MedianMs.HasValue).Average(s => s.MedianMs!.Value) : null,
                P95Ms = matchingStages.Any(s => s.P95Ms.HasValue) ? matchingStages.Where(s => s.P95Ms.HasValue).Average(s => s.P95Ms!.Value) : null,
                P99Ms = matchingStages.Any(s => s.P99Ms.HasValue) ? matchingStages.Where(s => s.P99Ms.HasValue).Average(s => s.P99Ms!.Value) : null,
                MeanMs = matchingStages.Any(s => s.MeanMs.HasValue) ? matchingStages.Where(s => s.MeanMs.HasValue).Average(s => s.MeanMs!.Value) : null,
                Notes = firstStage.Notes
            });
        }

        var skews = reports.Where(r => r.MultiOutputSyncSkewMs.HasValue).Select(r => r.MultiOutputSyncSkewMs!.Value).ToList();
        var primary = aggregatedSeries.FirstOrDefault(s => s.Name == primaryName) ?? aggregatedSeries.FirstOrDefault();

        return new LatencyReport
        {
            PrimaryMetricName = primaryName,
            Series = aggregatedSeries,
            Stages = stages,
            MultiOutputSyncSkewMs = skews.Count > 0 ? skews.Average() : null,
            BottleneckSummary = primary is { ValidSampleCount: > 0 }
                ? $"{primary.Name} (pooled {reports.Count} rounds, n={primary.ValidSampleCount}): P50={primary.P50:F2}ms, P95={primary.P95:F2}ms, P99={primary.P99:F2}ms, Jitter={primary.JitterMs:F2}ms."
                : reports[^1].BottleneckSummary,
            UnmeasuredSegments = reports.SelectMany(r => r.UnmeasuredSegments).Distinct().ToList(),
            Caveats = reports.SelectMany(r => r.Caveats).Distinct().ToList()
        };
    }

    public static StabilityReport? AggregateStabilityReports(IReadOnlyList<StabilityReport> reports)
    {
        if (reports == null || reports.Count == 0) return null;
        if (reports.Count == 1) return reports[0];

        bool shortWindow = reports.Any(r => r.ShortWindowUnreliable);
        var heapSlopes = reports.Where(r => r.ManagedHeapSlopeMbPerMin.HasValue).Select(r => r.ManagedHeapSlopeMbPerMin!.Value).ToList();
        var cleanExits = reports.Where(r => r.CleanExitVerified.HasValue).Select(r => r.CleanExitVerified!.Value).ToList();
        var comLeaks = reports.Where(r => r.LeakedComOwnersAtExit.HasValue).Select(r => r.LeakedComOwnersAtExit!.Value).ToList();
        var subLeaks = reports.Where(r => r.LeakedSubscriptionsAtExit.HasValue).Select(r => r.LeakedSubscriptionsAtExit!.Value).ToList();
        var mtaLeaks = reports.Where(r => r.LeakedMtaCookiesAtExit.HasValue).Select(r => r.LeakedMtaCookiesAtExit!.Value).ToList();

        return new StabilityReport
        {
            TotalOperations = reports.Sum(r => r.TotalOperations),
            SucceededOperations = reports.Sum(r => r.SucceededOperations),
            FailedOperations = reports.Sum(r => r.FailedOperations),
            CanceledOperations = reports.Sum(r => r.CanceledOperations),
            CrashCount = reports.Sum(r => r.CrashCount),
            HangCount = reports.Sum(r => r.HangCount),
            RecoveryAttempts = reports.Sum(r => r.RecoveryAttempts),
            RecoverySuccesses = reports.Sum(r => r.RecoverySuccesses),
            ShortWindowUnreliable = shortWindow,
            PrivateBytesSlopeMbPerMin = shortWindow ? 0 : Math.Round(reports.Average(r => r.PrivateBytesSlopeMbPerMin), 4),
            PrivateBytesSlopeR2 = 0, // Do not average R^2 across independent rounds
            HandleSlopePerMin = shortWindow ? 0 : Math.Round(reports.Average(r => r.HandleSlopePerMin), 2),
            ThreadSlopePerMin = shortWindow ? 0 : Math.Round(reports.Average(r => r.ThreadSlopePerMin), 2),
            GdiSlopePerMin = shortWindow ? 0 : Math.Round(reports.Average(r => r.GdiSlopePerMin), 2),
            UserObjectSlopePerMin = shortWindow ? 0 : Math.Round(reports.Average(r => r.UserObjectSlopePerMin), 2),
            ManagedHeapSlopeMbPerMin = (!shortWindow && heapSlopes.Count > 0) ? Math.Round(heapSlopes.Average(), 4) : null,
            CleanExitVerified = cleanExits.Count > 0 ? cleanExits.All(v => v) : null,
            LeakedComOwnersAtExit = comLeaks.Count > 0 ? comLeaks.Sum() : null,
            LeakedSubscriptionsAtExit = subLeaks.Count > 0 ? subLeaks.Sum() : null,
            LeakedMtaCookiesAtExit = mtaLeaks.Count > 0 ? mtaLeaks.Sum() : null,
            AudioDiscontinuities = reports.Sum(r => r.AudioDiscontinuities),
            AudioOverflowFrames = reports.Sum(r => r.AudioOverflowFrames),
            AudioUnderrunCount = reports.Sum(r => r.AudioUnderrunCount),
            Timeline = reports.SelectMany(r => r.Timeline).Take(200).ToList()
        };
    }

    private static void EvaluateComparison(
        SuiteComparisonResult suite,
        IReadOnlyList<IBenchmarkScenario> scenarios,
        Dictionary<string, ProcessMetricSummary> baselineSummaries,
        Dictionary<string, ProcessMetricSummary> candidateSummaries,
        ExecutionOptions options,
        Dictionary<string, LatencyReport>? storedBaselineLatency = null,
        Dictionary<string, StabilityReport>? storedBaselineStability = null,
        Dictionary<string, List<LatencyReport>>? storedBaselineLatencyRounds = null,
        Dictionary<string, List<StabilityReport>>? storedBaselineStabilityRounds = null)
    {
        bool anyRegression = false;

        foreach (var scenario in scenarios)
        {
            var bRuns = suite.Runs.Where(r => r.Side == "Baseline" && r.Result.ScenarioId == scenario.Id).Select(r => r.Result).ToList();
            var cRuns = suite.Runs.Where(r => r.Side == "Candidate" && r.Result.ScenarioId == scenario.Id).Select(r => r.Result).ToList();

            bool anyUnsupported = bRuns.Concat(cRuns).Any(r => r.ExecutionState == ScenarioExecutionState.Unsupported);
            if (anyUnsupported)
            {
                string reason = bRuns.Concat(cRuns).First(r => r.ExecutionState == ScenarioExecutionState.Unsupported).ErrorMessage ?? "Unsupported in current environment.";
                suite.Scenarios.Add(new ScenarioComparisonResult
                {
                    ScenarioId = scenario.Id,
                    ScenarioName = scenario.Name,
                    Category = scenario.Category.ToString(),
                    Module = scenario.Module.ToString(),
                    Unsupported = true,
                    ExecutionState = "Unsupported",
                    Verdict = OverallVerdict.Inconclusive,
                    Notes = "UNSUPPORTED: " + reason
                });
                suite.Limitations.Add($"[{scenario.Name}] UNSUPPORTED: {reason}");
                continue;
            }

            if (!baselineSummaries.TryGetValue(scenario.Id, out var bSummary) || !candidateSummaries.TryGetValue(scenario.Id, out var cSummary))
            {
                suite.Scenarios.Add(new ScenarioComparisonResult
                {
                    ScenarioId = scenario.Id,
                    ScenarioName = scenario.Name,
                    Category = scenario.Category.ToString(),
                    Module = scenario.Module.ToString(),
                    ExecutionState = "NotRun",
                    Verdict = OverallVerdict.Inconclusive,
                    Notes = "Scenario missing from one side; not a pass."
                });
                suite.Limitations.Add($"[{scenario.Name}] Missing scenario evidence.");
                continue;
            }

            var storedLatRounds = storedBaselineLatencyRounds?.GetValueOrDefault(scenario.Id);
            var storedStabRounds = storedBaselineStabilityRounds?.GetValueOrDefault(scenario.Id);

            var bLatList = storedLatRounds is { Count: > 0 }
                ? storedLatRounds
                : bRuns.Where(r => r.Latency != null).Select(r => r.Latency!).ToList();
            var cLatList = cRuns.Where(r => r.Latency != null).Select(r => r.Latency!).ToList();

            var bStabList = storedStabRounds is { Count: > 0 }
                ? storedStabRounds
                : bRuns.Where(r => r.Stability != null).Select(r => r.Stability!).ToList();
            var cStabList = cRuns.Where(r => r.Stability != null).Select(r => r.Stability!).ToList();

            var bLat = AggregateLatencyReports(bLatList) ?? storedBaselineLatency?.GetValueOrDefault(scenario.Id);
            var cLat = AggregateLatencyReports(cLatList);
            var bStab = AggregateStabilityReports(bStabList) ?? storedBaselineStability?.GetValueOrDefault(scenario.Id);
            var cStab = AggregateStabilityReports(cStabList);

            var scenarioResult = RegressionEvaluator.EvaluateScenario(
                scenario.Id, scenario.Name, bSummary, cSummary,
                options.CpuThresholdPercent, options.MemoryThresholdPercent, options.Rounds,
                scenario.Category.ToString(), scenario.Module.ToString(),
                bLat, cLat, bStab, cStab, options.LatencyThresholdPercent);

            if (scenarioResult.MetricComparisons.Count > 0)
            {
                RegressionEvaluator.ApplyRoundEvidence(
                    scenarioResult,
                    suite.BaselineRounds.GetValueOrDefault(scenario.Id) ?? new(),
                    suite.CandidateRounds.GetValueOrDefault(scenario.Id) ?? new(),
                    paired: !suite.UsesStoredBaseline,
                    bRuns, cRuns,
                    storedLatRounds, storedStabRounds);
            }

            suite.Scenarios.Add(scenarioResult);

            bool isEnvProbe = RegressionEvaluator.IsEnvironmentProbeScenario(scenario.Id, bSummary, cSummary);
            if (isEnvProbe)
            {
                suite.Limitations.Add($"[{scenario.Name}] Host-only EnvironmentProbe: recorded for diagnostics and excluded from binary A/B regression gating.");
                continue;
            }

            if (scenarioResult.Verdict == OverallVerdict.Inconclusive)
            {
                scenarioResult.Notes = string.Join("; ", new[] { scenarioResult.Notes }
                    .Concat(scenarioResult.MetricComparisons.Where(m => m.Verdict == MetricVerdict.Inconclusive).Select(m => m.MetricName + ": " + m.Details))
                    .Where(s => !string.IsNullOrEmpty(s)));
                suite.Limitations.Add($"[{scenario.Name}] {scenarioResult.Notes}");
            }
            else if (scenarioResult.Verdict == OverallVerdict.RegressionDetected)
            {
                anyRegression = true;
                foreach (var m in scenarioResult.MetricComparisons.Where(mc => mc.Verdict == MetricVerdict.Regressed))
                    suite.RegressionsSummary.Add($"[{scenario.Name}] {m.MetricName} {m.Details}");
            }

            foreach (var m in scenarioResult.MetricComparisons.Where(mc => mc.Verdict == MetricVerdict.Improved))
                suite.ImprovementsSummary.Add($"[{scenario.Name}] {m.MetricName} {m.Details}");
        }

        suite.OverallVerdict = suite.Scenarios.Count == 0 ? OverallVerdict.Inconclusive
            : anyRegression ? OverallVerdict.RegressionDetected
            : suite.Scenarios.Any(s => s.Verdict == OverallVerdict.Inconclusive || s.Unsupported) ? OverallVerdict.Inconclusive
            : OverallVerdict.Pass;

        if (options.Rounds < 3)
            suite.Limitations.Add($"Executed {options.Rounds} round(s); 3+ rounds recommended for production regression gating to minimize background OS noise.");
        if (suite.UsesStoredBaseline)
            suite.Limitations.Add("Historical rounds are independent, not paired alternating measurements; host conditions may have changed since capture.");
        if (suite.IsAaControl)
        {
            suite.ImprovementsSummary.Clear();
            if (suite.OverallVerdict == OverallVerdict.RegressionDetected)
            {
                suite.OverallVerdict = OverallVerdict.Inconclusive;
                suite.Limitations.Add("A/A showed a directional measurement difference. Investigate order/environment effects; identical bytes do not establish a product-version regression.");
            }
        }
    }

    private static string GetFileVersion(string path)
    {
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(path);
            return vi.FileVersion ?? vi.ProductVersion ?? "Unknown";
        }
        catch { return "Unknown"; }
    }

    public static string ComputeFileSha256(string path)
    {
        try
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(path);
            return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
        }
        catch (Exception error) { throw new IOException("Cannot bind benchmark to executable SHA256: " + path, error); }
    }

    public static Dictionary<string, string> CaptureTargetFiles(string executable)
    {
        string full = Path.GetFullPath(executable), directory = Path.GetDirectoryName(full)!;
        string stem = Path.Combine(directory, Path.GetFileNameWithoutExtension(full));
        var files = new Dictionary<string, string> { ["executable"] = ComputeFileSha256(full) };
        foreach (string suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
            if (File.Exists(stem + suffix)) files["entry" + suffix] = ComputeFileSha256(stem + suffix);
        if (File.Exists(full + ".config")) files["exe.config"] = ComputeFileSha256(full + ".config");
        string description = FileVersionInfo.GetVersionInfo(full).FileDescription ?? "";
        if (description.Contains("SonicRoute", StringComparison.OrdinalIgnoreCase))
            foreach (var file in Directory.EnumerateFiles(directory, "*.dll"))
                files[Path.GetFileName(file)] = ComputeFileSha256(file);
        return files;
    }

    private static bool SameFiles(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(entry => b.TryGetValue(entry.Key, out var hash) && hash == entry.Value);

    public static void VerifyFilesUnchanged(string executable, Dictionary<string, string> expected)
    {
        if (!SameFiles(expected, CaptureTargetFiles(executable)))
            throw new InvalidDataException("Benchmark target or its local managed payload changed while running; do not use this evidence.");
    }

    private static void FinalizeSourceIdentity(SuiteComparisonResult result, string target, Dictionary<string, string> files)
    {
        try { VerifyFilesUnchanged(target, files); }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            result.SourceFilesUnchanged = false;
            result.OverallVerdict = OverallVerdict.Inconclusive;
            result.Limitations.Add(error.Message);
            foreach (var scenario in result.Scenarios)
            {
                scenario.Verdict = OverallVerdict.Inconclusive;
                foreach (var metric in scenario.MetricComparisons) metric.Verdict = MetricVerdict.Inconclusive;
            }
            result.ImprovementsSummary.Clear();
            result.RegressionsSummary.Clear();
        }
    }
}
