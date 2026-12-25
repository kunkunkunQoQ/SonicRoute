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
    public string? SourceEndpoint { get; set; }
    public string? SinkEndpoints { get; set; }
    public bool SkipReferenceChain { get; set; }
    public bool ExperimentalEndpointLoopback { get; set; }
    public bool InSourceLoopback { get; set; }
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
        SourceEndpoint = options.SourceEndpoint,
        SinkEndpoints = options.SinkEndpoints,
        SkipReferenceChain = options.SkipReferenceChain,
        ExperimentalEndpointLoopback = options.ExperimentalEndpointLoopback,
        InSourceLoopback = options.InSourceLoopback,
        Capabilities = options.Capabilities,
        CancellationToken = token,
        LogMessage = options.Logger,
        OnLiveSample = options.OnLiveSample
    };

    internal static async Task<ScenarioResult> RunScenarioAsync(IBenchmarkScenario scenario, BenchmarkContext context)
    {
        var started = DateTime.UtcNow;
        int resolvedIterations = context.CustomIterations ?? scenario.GetDefaultIterations(context.Profile);
        double durationEstimate = (context.CustomWarmupSeconds ?? scenario.GetWarmupSeconds(context.Tier))
            + (context.CustomDurationSeconds ?? scenario.GetDurationSeconds(context.Tier));
        double iterationEstimate = scenario.Category == TestCategory.Latency
            ? resolvedIterations * 3.0 + 180.0
            : resolvedIterations * 1.0 + 120.0;
        int timeoutSec = context.ScenarioTimeoutSeconds
            ?? Math.Clamp((int)Math.Ceiling(Math.Max(durationEstimate * 4.0 + 120.0, iterationEstimate)), 120, 86400);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
        var runContext = context.WithCancellationToken(timeoutCts.Token);

        ScenarioResult result;
        try
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var check = context.Capabilities == null ? null
                : CapabilityDetector.EvaluateScenario(scenario, context.Capabilities, context.AllowDesktopInteraction);
            result = check is { Status: not "Supported" } ? new ScenarioResult
            {
                ScenarioId = scenario.Id, ScenarioName = scenario.Name, Methodology = scenario.Methodology,
                ExecutionState = ScenarioExecutionState.Unsupported, TargetPath = context.TargetExecutable,
                Profile = context.Profile, Tier = context.Tier, ErrorMessage = check.Reason,
                MissingCapabilities = check.MissingCapabilities
            } : await scenario.RunAsync(runContext).ConfigureAwait(false);
            timeoutCts.Token.ThrowIfCancellationRequested();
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

        context.CancellationToken.ThrowIfCancellationRequested();
        bool process = scenario.RequiresTargetExecutable || scenario.Id == "tool_self_overhead";
        var measured = result.Metrics;
        bool invalidWindow = process && (measured.SampleCount < 3 || measured.DurationSeconds < 0.5
            || measured.SamplingQuality?.SuitableForComparison != true || !measured.HasProcessCounters);
        if (measured.ProcessExitedDuringMeasurement || result.Stability?.CleanExitVerified == false)
        {
            result.Success = false;
            result.ExecutionState = ScenarioExecutionState.Failed;
            result.ErrorMessage ??= measured.ProcessExitedDuringMeasurement ? "Target exited during observation." : "Exit receipt reports leaked resources.";
        }
        if (result.Success && (!measured.MeasurementValid || invalidWindow || result.Stability is { CleanExitVerified: null }))
        {
            result.Success = false;
            result.ExecutionState = ScenarioExecutionState.EvidenceInsufficient;
            result.ErrorMessage ??= measured.MeasurementError ?? (result.Stability is { CleanExitVerified: null }
                ? "Missing or incomplete exit receipt." : "Missing counters or unsuitable sampling window.");
        }
        if (!result.Success)
        {
            measured.MeasurementValid = false;
            measured.MeasurementError ??= result.ErrorMessage ?? "Scenario workload was not verified.";
            if (result.ExecutionState == ScenarioExecutionState.Completed)
                result.ExecutionState = ScenarioExecutionState.Failed;
        }
        return result;
    }

    private static double? AllOrMissing(IEnumerable<double?> observations)
    {
        var data = observations.ToArray();
        return data.All(v => v.HasValue) ? data.Average() : null;
    }

    private static MetricStatistics Combine(IEnumerable<MetricStatistics> source)
    {
        var a = source.ToArray();
        if (a.Any(s => s.Count == 0)) return new();
        return new MetricStatistics
        {
            Count = a.Sum(s => s.Count), Mean = a.Average(s => s.Mean), Median = a.Average(s => s.Median),
            P90 = a.Average(s => s.P90), P95 = a.Average(s => s.P95), P99 = a.Average(s => s.P99),
            Min = a.Min(s => s.Min), Max = a.Max(s => s.Max),
            StartValue = a.Average(s => s.StartValue), EndValue = a.Average(s => s.EndValue),
            Delta = a.Average(s => s.Delta), TrendDelta = a.Average(s => s.TrendDelta),
            TrendPerSecond = a.Average(s => s.TrendPerSecond), LinearSlopePerSecond = a.Average(s => s.LinearSlopePerSecond),
            LinearSlopeR2 = a.Average(s => s.LinearSlopeR2), StandardDeviation = a.Average(s => s.StandardDeviation)
        };
    }

    public static ProcessMetricSummary AverageSummaries(IReadOnlyList<ProcessMetricSummary> summaries)
    {
        if (summaries == null || summaries.Count == 0)
            return new ProcessMetricSummary { MeasurementValid = false, MeasurementError = "No rounds." };
        if (summaries.Count == 1) return summaries[0];
        bool completeCounters = summaries.All(s => s.HasProcessCounters);
        var spread = completeCounters ? RoundDispersion.Describe(summaries) : null;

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

        var aggregatedSq = sqValid.Count == summaries.Count ? new SamplingQuality
        {
            RequestedIntervalMs = sqValid[0].RequestedIntervalMs,
            IntervalsMs = Combine(sqValid.Select(q => q.IntervalsMs)),
            MeanAbsoluteIntervalErrorMs = AllOrMissing(sqValid.Select(q => q.MeanAbsoluteIntervalErrorMs)),
            CollectionSharePercent = AllOrMissing(sqValid.Select(q => q.CollectionSharePercent)),
            FirstSampleOffsetMs = AllOrMissing(sqValid.Select(q => q.FirstSampleOffsetMs)),
            StopSampleOffsetMs = AllOrMissing(sqValid.Select(q => q.StopSampleOffsetMs)),
            SmallestPositiveCpuDeltaMs = sqValid.Where(q => q.SmallestPositiveCpuDeltaMs.HasValue).Select(q => q.SmallestPositiveCpuDeltaMs!.Value) is var cpuMins && cpuMins.Any() ? cpuMins.Min() : null,
            DelayedIntervalCount = sqValid.Sum(q => q.DelayedIntervalCount),
            DelayedTimeFraction = sqValid.Max(q => q.DelayedTimeFraction),
            SuitableForComparison = sqValid.All(q => q.SuitableForComparison),
            Warnings = sqValid.SelectMany(q => q.Warnings).Distinct().ToList()
        } : null;

        var result = new ProcessMetricSummary
        {
            DurationSeconds = summaries.Average(s => s.DurationSeconds),
            SamplingQuality = aggregatedSq,
            RoundDispersion = spread,
            HostBusyPercent = AllOrMissing(summaries.Select(s => s.HostBusyPercent)),
            ResourceMeanNotes = "Equal weight per round. Quantiles and SD are means of within-round statistics, extrema span all rounds. Counts are totals. See RoundDispersion for variation between rounds.",
            MeasurementValid = summaries.All(s => s.MeasurementValid && !s.ProcessExitedDuringMeasurement),
            MeasurementError = normalizedError,
            ProcessExitedDuringMeasurement = summaries.Any(s => s.ProcessExitedDuringMeasurement),
            SampleCount = summaries.Sum(s => s.SampleCount),
            TotalCpuTimeMs = summaries.Average(s => s.TotalCpuTimeMs),
            UserCpuTimeMs = summaries.Average(s => s.UserCpuTimeMs),
            KernelCpuTimeMs = summaries.Average(s => s.KernelCpuTimeMs),
            TotalCpuCycles = cpuCyclesValid.Count == summaries.Count ? (ulong)Math.Round(cpuCyclesValid.Average(c => (double)c)) : null,
            CpuPercentMachine = Combine(summaries.Select(s => s.CpuPercentMachine)),
            CpuPercentPerCore = Combine(summaries.Select(s => s.CpuPercentPerCore)),
            WorkingSetBytes = Combine(summaries.Select(s => s.WorkingSetBytes)),
            WindowMaxWorkingSetBytes = summaries.Max(s => s.WindowMaxWorkingSetBytes),
            PeakWorkingSetBytes = summaries.Max(s => s.PeakWorkingSetBytes),
            PrivateBytes = Combine(summaries.Select(s => s.PrivateBytes)),
            PrivateWorkingSetBytes = privWsValid.Count == summaries.Count ? Combine(privWsValid) : null,
            PageFaultDelta = (uint)Math.Round(summaries.Average(s => (double)s.PageFaultDelta)),
            ThreadCount = Combine(summaries.Select(s => s.ThreadCount)),
            HandleCount = Combine(summaries.Select(s => s.HandleCount)),
            GdiObjectCount = Combine(summaries.Select(s => s.GdiObjectCount)),
            UserObjectCount = Combine(summaries.Select(s => s.UserObjectCount)),
            IoReadBytesTotal = (ulong)Math.Round(summaries.Average(s => (double)s.IoReadBytesTotal)),
            IoWriteBytesTotal = (ulong)Math.Round(summaries.Average(s => (double)s.IoWriteBytesTotal)),
            IoReadOpsTotal = (ulong)Math.Round(summaries.Average(s => (double)s.IoReadOpsTotal)),
            IoWriteOpsTotal = (ulong)Math.Round(summaries.Average(s => (double)s.IoWriteOpsTotal)),
            MaxTcpSockets = tcpValid.Count == summaries.Count ? tcpValid.Max() : null,
            MaxUdpSockets = udpValid.Count == summaries.Count ? udpValid.Max() : null,
            StartupLatencyMs = AllOrMissing(summaries.Select(s => s.StartupLatencyMs)),
            ResponseLatencyMs = respValid.Count == summaries.Count ? respValid.Average() : null,
            MonitorSelfCpuTimeMs = AllOrMissing(summaries.Select(s => s.MonitorSelfCpuTimeMs)),
            SamplerReadOverheadMeanMs = summaries.Average(s => s.SamplerReadOverheadMeanMs),
            GcTelemetry = gcValid.Count == summaries.Count ? new GcTelemetrySummary
            {
                Available = true,
                Source = gcValid[0].Source,
                WindowSeconds = AllOrMissing(gcValid.Select(g => g.WindowSeconds)),
                BoundaryUncertaintyMs = gcValid.Max(g => g.BoundaryUncertaintyMs),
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
        if (gcValid.Count == summaries.Count)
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
            Environment = await SystemEnvironmentInfo.CapturePreflightAsync(token).ConfigureAwait(false)
        };
        suiteResult.Environment.BindDevices(options.Capabilities, protocol);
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
            suiteResult.IsAaControl = SameFiles(suiteResult.BaselineFiles, suiteResult.CandidateFiles);
            var measuredUtc = storedBaseline.Environment?.CapturedUtc ?? default;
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
                suiteResult, scenarios, storedBaseline.Rounds.ToDictionary(p => p.Key, p => BenchmarkRunner.AverageSummaries(p.Value)), candidateSummaries, options,
                storedBaseline.LatencyReports, storedBaseline.StabilityReports,
                storedBaseline.LatencyRounds, storedBaseline.StabilityRounds);

            bool schemaOk = storedBaseline.TargetFiles.TryGetValue("executable", out var hash)
                && hash.Length == 64 && hash.Equals(storedBaseline.ExeSha256, StringComparison.OrdinalIgnoreCase)
                && storedBaseline.SchemaVersion == 5 && storedBaseline.Environment?.Calibration?.Consistent == true
                && scenarios.All(s => storedBaseline.Rounds.TryGetValue(s.Id, out var rounds) && rounds.Count >= 3
                    && rounds.All(m => m.MeasurementValid && (RegressionEvaluator.IsEnvironmentProbeScenario(s.Id)
                        || (m.HasProcessCounters && m.SamplingQuality?.SuitableForComparison == true))));
            if (!suiteResult.Environment.IsCompatibleWith(storedBaseline.Environment, out _) || !schemaOk
                || !suiteResult.Protocol.IsCompatibleWith(storedBaseline.Protocol)
                || !BaselinePolicy.IsFresh(measuredUtc, DateTime.UtcNow, options.BaselineMaxAgeDays))
            {
                if (!BaselinePolicy.IsFresh(measuredUtc, DateTime.UtcNow, options.BaselineMaxAgeDays))
                    suiteResult.Limitations.Add($"Historical baseline timestamp {measuredUtc:O} exceeds the {options.BaselineMaxAgeDays} day freshness policy or is invalid/future-dated.");
                suiteResult.Limitations.Add("Historical baseline environment/protocol/tier/duration is incompatible or lacks complete round evidence; it is readable but not a valid regression gate.");
                Invalidate(suiteResult);
            }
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

        string primaryName = reports.All(r => string.Equals(r.PrimaryMetricName, reports[0].PrimaryMetricName, StringComparison.OrdinalIgnoreCase))
            ? reports[0].PrimaryMetricName : "";
        var poolingLimits = new List<string>();
        if (string.IsNullOrWhiteSpace(primaryName))
            poolingLimits.Add("Rounds do not agree on a primary metric. No substitute primary was selected.");
        var orderedNames = reports.SelectMany(r => r.Series.Select(s => s.Name)).Distinct().ToList();
        var aggregatedSeries = new List<LatencySeries>();

        foreach (string seriesName in orderedNames)
        {
            var matching = reports.SelectMany(r => r.Series).Where(s => s.Name == seriesName).ToList();
            if (matching.Count == 0) continue;
            var first = matching[0];
            if (matching.Count != reports.Count || matching.Any(s => !RegressionEvaluator.SameLatencyIdentity(first, s))
                || reports.Any(r => r.Series.Count(s => s.Name == seriesName) > 1)
                || matching.Any(s => s.SamplesMs.Count != s.ValidSampleCount))
            {
                poolingLimits.Add($"{seriesName}: rounds use different evidence or lack original samples. See individual rounds.");
                continue;
            }
            var allSamples = matching.SelectMany(s => s.SamplesMs).ToList();
            int totalDropped = matching.Sum(s => s.DroppedSampleCount);
            int totalCensored = matching.Sum(s => s.TimeoutCensoredCount);
            int totalAttempted = matching.Sum(s => s.AttemptedCount > 0 ? s.AttemptedCount : s.ValidSampleCount + s.DroppedSampleCount);
            var validOffsets = matching.Where(s => s.ClockOffsetMs.HasValue).Select(s => s.ClockOffsetMs!.Value).ToList();
            var validUnc = matching.Where(s => s.ClockUncertaintyMs.HasValue).Select(s => s.ClockUncertaintyMs!.Value).ToList();
            var validMeasUnc = matching.Where(s => s.MeasurementUncertaintyMs.HasValue).Select(s => s.MeasurementUncertaintyMs!.Value).ToList();

            var agg = LatencySeries.FromSamples(
                first.Name,
                first.Stage,
                allSamples,
                first.Method,
                totalDropped,
                first.ClockDomain,
                validOffsets.Count > 0 ? validOffsets.Average() : null,
                validUnc.Count == matching.Count ? validUnc.Max() : null,
                first.Notes,
                allowNegative: first.AllowNegativeValues,
                timeoutCensoredCount: totalCensored,
                observationWindowMs: first.ObservationWindowMs,
                measurementUncertaintyMs: validMeasUnc.Count > 0 ? validMeasUnc.Max() : null,
                attemptedCount: totalAttempted);
            // Consecutive observations do not span a process restart or a different round.
            long adjacencyCount = matching.Sum(s => (long)(s.AdjacentPairCount > 0 ? s.AdjacentPairCount : (s.JitterAvailable ? Math.Max(0, s.SamplesMs.Count - 1) : 0)));
            agg.CaptureFormat = first.CaptureFormat;
            agg.AdjacentPairCount = (int)Math.Min(int.MaxValue, adjacencyCount);
            agg.HasAdjacentSamples = adjacencyCount > 0;
            if (adjacencyCount > 0)
            {
                double weightedJitter = matching.Sum(s =>
                {
                    long pairs = s.AdjacentPairCount > 0 ? s.AdjacentPairCount : (s.JitterAvailable ? Math.Max(0, s.SamplesMs.Count - 1) : 0);
                    return pairs > 0 ? s.JitterMs * pairs : 0.0;
                });
                agg.JitterMs = weightedJitter / adjacencyCount;
            }
            agg.Notes = string.IsNullOrWhiteSpace(agg.Notes) ? "Jitter uses only within-round adjacent samples."
                : agg.Notes + " Jitter uses only within-round adjacent samples.";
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
            if (matchingStages.Any(s => s.Method != matchingStages[0].Method))
            {
                poolingLimits.Add($"{stageName}: stage methods differ across rounds.");
                continue;
            }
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

        var pooledSkewSeries = aggregatedSeries.FirstOrDefault(s => s.Stage == "SyncSkew" && s.ValidSampleCount > 0);
        var skews = reports.Where(r => r.MultiOutputSyncSkewMs.HasValue).Select(r => r.MultiOutputSyncSkewMs!.Value).ToList();
        var primary = aggregatedSeries.FirstOrDefault(s => s.Name == primaryName);

        return new LatencyReport
        {
            PrimaryMetricName = primaryName,
            Series = aggregatedSeries,
            Stages = stages,
            MultiOutputSyncSkewMs = pooledSkewSeries != null ? pooledSkewSeries.P50 : (skews.Count > 0 ? skews.Average() : null),
            BottleneckSummary = primary is { ValidSampleCount: > 0 }
                ? $"{primary.Name} (pooled {reports.Count} rounds, n={primary.ValidSampleCount}): P50={primary.P50:F2}ms, P95={primary.P95:F2}ms, P99={primary.P99:F2}ms, Jitter={primary.JitterLabel}."
                : "No consistent primary latency series was available to pool. See individual rounds.",
            UnmeasuredSegments = reports.SelectMany(r => r.UnmeasuredSegments).Distinct().ToList(),
            Caveats = reports.SelectMany(r => r.Caveats).Concat(poolingLimits).Distinct().ToList()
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
            PrivateBytesSlopeR2 = null, // No joint OLS fit across independent rounds
            HandleSlopePerMin = shortWindow ? 0 : Math.Round(reports.Average(r => r.HandleSlopePerMin), 2),
            ThreadSlopePerMin = shortWindow ? 0 : Math.Round(reports.Average(r => r.ThreadSlopePerMin), 2),
            GdiSlopePerMin = shortWindow || reports.Any(r => r.GdiSlopePerMin == null) ? null : reports.Average(r => r.GdiSlopePerMin),
            UserObjectSlopePerMin = shortWindow || reports.Any(r => r.UserObjectSlopePerMin == null) ? null : reports.Average(r => r.UserObjectSlopePerMin),
            ManagedHeapSlopeMbPerMin = (!shortWindow && heapSlopes.Count == reports.Count) ? Math.Round(heapSlopes.Average(), 4) : null,
            CleanExitVerified = cleanExits.Contains(false) ? false : cleanExits.Count == reports.Count ? true : null,
            LeakedComOwnersAtExit = comLeaks.Count == reports.Count ? comLeaks.Sum() : null,
            LeakedSubscriptionsAtExit = subLeaks.Count == reports.Count ? subLeaks.Sum() : null,
            LeakedMtaCookiesAtExit = mtaLeaks.Count == reports.Count ? mtaLeaks.Sum() : null,
            AudioCountersObserved = reports.All(r => r.AudioCountersObserved),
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

        var product = suite.Scenarios.Where(s => !RegressionEvaluator.IsEnvironmentProbeScenario(s.ScenarioId)).ToArray();
        suite.OverallVerdict = product.Length == 0 ? OverallVerdict.Inconclusive
            : anyRegression ? OverallVerdict.RegressionDetected
            : product.Any(s => s.Verdict == OverallVerdict.Inconclusive || s.Unsupported) ? OverallVerdict.Inconclusive
            : OverallVerdict.Pass;

        if (options.Rounds < 3)
            suite.Limitations.Add($"Executed {options.Rounds} round(s); 3+ rounds recommended for production regression gating to minimize background OS noise.");
        if (suite.UsesStoredBaseline)
            suite.Limitations.Add("Historical rounds are independent, not paired alternating measurements; host conditions may have changed since capture.");
        suite.Environment.VerifyDevices();
        bool unreliable = suite.Environment.Calibration?.Consistent != true || suite.Environment.AudioDevicesUnchanged == false;
        if (suite.Protocol == null || suite.Protocol.Scenarios.Keys.Any(SystemEnvironmentInfo.IsAudioScenario) && suite.Environment.AudioDeviceSha256 == null)
            unreliable = true;
        if (unreliable) suite.Limitations.Add("Clock calibration or endpoint continuity check failed.");
        if (suite.IsAaControl) suite.Limitations.Add("Identical payloads. A/A measures repeatability only.");
        if (unreliable || suite.IsAaControl || suite.PartialResult || options.Rounds < 3) Invalidate(suite);
    }

    internal static void Invalidate(SuiteComparisonResult suite)
    {
        suite.OverallVerdict = OverallVerdict.Inconclusive;
        suite.ImprovementsSummary.Clear();
        suite.RegressionsSummary.Clear();
        foreach (var scenario in suite.Scenarios)
        {
            scenario.Verdict = OverallVerdict.Inconclusive;
            foreach (var metric in scenario.MetricComparisons)
            {
                metric.Verdict = MetricVerdict.Inconclusive;
                metric.Details = "Descriptive difference only. See comparison limitations and round intervals.";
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
            result.Limitations.Add(error.Message);
            Invalidate(result);
        }
    }
}
