using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SonicRoute.BenchmarkLab.Comparison;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Reporting;
using SonicRoute.BenchmarkLab.Scenarios;
using SonicRoute.BenchmarkLab.Storage;

namespace SonicRoute.BenchmarkLab.Engine;

public sealed class ExecutionOutcome
{
    public int ExitCode { get; set; }
    public string Status { get; set; } = "MEASURED";
    public string JobId { get; set; } = string.Empty;
    public string OutputDirectory { get; set; } = string.Empty;
    public string ReportHtmlPath { get; set; } = string.Empty;
    public string ReportMarkdownPath { get; set; } = string.Empty;
    public string PrimaryJsonPath { get; set; } = string.Empty;
    public string ReviewFilePath { get; set; } = string.Empty;
    public List<string> CsvFiles { get; set; } = new();
    public int CompletedCount { get; set; }
    public int FailedCount { get; set; }
    public int UnsupportedCount { get; set; }
    public object? Summary { get; set; }
    [JsonIgnore]
    public string? AiSummaryMarkdown { get; set; }
    [JsonIgnore]
    public string? AiSummaryJson { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Single shared execution engine used by BOTH CLI (`Program.cs`) and Visual Studio GUI (`StudioServer.cs`).
/// Handles config normalization, capability checks, planning, execution, live progress streaming,
/// partial-result preservation on cancel/failure, baseline storage, and report publication.
/// </summary>
public static class BenchmarkExecutionService
{
    public static (IReadOnlyList<IBenchmarkScenario> Scenarios, TestProfile Profile, BenchmarkTier Tier, ExecutionOptions ExecOptions, string ResolvedSuite)
        ResolveRequest(BenchmarkRunConfig config, bool preview = false, bool isCompare = false, CapabilityReport? capabilities = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        ValidateConfigRanges(config);

        var opts = ToOptionDictionary(config);
        TestModes.Apply(opts, isCompare: isCompare);

        var profile = TestModes.ResolveProfile(opts);
        string suiteName = opts.GetValueOrDefault("suite", opts.ContainsKey("profile") ? "performance" : "standard");
        string? scenarioCsv = opts.GetValueOrDefault("scenario");
        string moduleStr = opts.GetValueOrDefault("module", "all");

        if (!Enum.TryParse<BenchmarkModule>(moduleStr, true, out var module) || !Enum.IsDefined(module))
            throw new ArgumentException("Unknown module: " + moduleStr);

        bool allowDesktop = config.AllowDesktopInteraction || opts.ContainsKey("allow-desktop-interaction");
        bool explicitAndroidRequest = module == BenchmarkModule.Android || !string.IsNullOrWhiteSpace(config.TargetDeviceSerial);
        bool includeHardware = explicitAndroidRequest;

        IReadOnlyList<IBenchmarkScenario> scenarios;
        if (!string.IsNullOrWhiteSpace(scenarioCsv))
        {
            var list = new List<IBenchmarkScenario>();
            foreach (string id in scenarioCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var found = ScenarioRegistry.GetById(id) ?? throw new ArgumentException($"Unknown scenario ID: '{id}'.");
                if (list.Any(s => s.Id.Equals(found.Id, StringComparison.OrdinalIgnoreCase)))
                    continue; // Legacy target_absent is an alias of the identical 10-rule load.
                list.Add(found);
            }
            scenarios = list;
        }
        else
        {
            scenarios = ScenarioRegistry.GetScenariosForSuite(suiteName, module, profile, includeDesktop: allowDesktop, includeExternalHardware: includeHardware);
        }

        if (scenarios.Count == 0) throw new ArgumentException("No scenarios match the request.");
        if (!preview && !allowDesktop && scenarios.Any(BenchmarkPlan.RequiresDesktop))
            throw new ArgumentException("Selected scenarios include UI/foreground/global-hotkey activity. Select background-only scenarios or explicitly pass --allow-desktop-interaction.");

        scenarios = scenarios.Select(s => s.Id == "generic_process" ? new GenericProcessScenario(config.GenericArgs ?? "") : s).ToArray();

        int rounds = config.Rounds ?? (opts.TryGetValue("rounds", out var rs) && int.TryParse(rs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rp) ? rp : (isCompare ? 3 : 1));
        if (rounds < 1 || rounds > 1000) throw new ArgumentException("--rounds must be between 1 and 1000.");

        int interval = config.SampleIntervalMs ?? 200;
        if (interval < 20 || interval > 1000) throw new ArgumentException("--interval must be from 20 to 1000 milliseconds.");

        double? duration = config.DurationSeconds ?? (opts.TryGetValue("duration", out var ds) && double.TryParse(ds, NumberStyles.Float, CultureInfo.InvariantCulture, out var dp) ? dp : null);
        double? warmup = config.WarmupSeconds ?? (opts.TryGetValue("warmup", out var ws) && double.TryParse(ws, NumberStyles.Float, CultureInfo.InvariantCulture, out var wp) ? wp : null);
        int? iterations = config.Iterations ?? (opts.TryGetValue("iterations", out var its) && int.TryParse(its, NumberStyles.Integer, CultureInfo.InvariantCulture, out var itp) ? itp : null);
        int? concurrency = config.Concurrency ?? (opts.TryGetValue("concurrency", out var cs) && int.TryParse(cs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cp) ? cp : null);
        int? loadScale = config.LoadScale ?? (opts.TryGetValue("load-scale", out var ls) && int.TryParse(ls, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lp) ? lp : null);

        var tier = TestModes.ProfileToTier(profile, suiteName);
        var execOpts = new ExecutionOptions
        {
            Profile = profile,
            Tier = tier,
            Rounds = rounds,
            CustomDurationSeconds = duration,
            CustomWarmupSeconds = warmup,
            CustomIterations = iterations,
            CustomConcurrency = concurrency,
            CustomLoadScale = loadScale,
            CustomRuleCount = config.RuleCount,
            ScenarioTimeoutSeconds = config.ScenarioTimeoutSeconds,
            SampleIntervalMs = interval,
            AllowDesktopInteraction = allowDesktop,
            TargetDeviceSerial = config.TargetDeviceSerial,
            TargetHost = config.TargetHost,
            SourceEndpoint = config.SourceEndpoint,
            SinkEndpoints = config.SinkEndpoints,
            SkipReferenceChain = config.SkipReferenceChain,
            ExperimentalEndpointLoopback = config.ExperimentalEndpointLoopback,
            InSourceLoopback = config.InSourceLoopback,
            CpuThresholdPercent = config.ThresholdCpuPercent,
            MemoryThresholdPercent = config.ThresholdMemPercent,
            LatencyThresholdPercent = config.ThresholdLatencyPercent,
            BaselineMaxAgeDays = config.BaselineMaxAgeDays
        };

        return (scenarios, profile, tier, execOpts, suiteName);
    }

    public static async Task<BenchmarkPlan> BuildPlanAsync(
        BenchmarkRunConfig config,
        bool detectCapabilities = true,
        CancellationToken token = default,
        string? workspaceRoot = null)
    {
        bool isCompare = string.Equals(config.Command, "compare", StringComparison.OrdinalIgnoreCase)
            || config.AaControl || !string.IsNullOrWhiteSpace(config.Baseline) || !string.IsNullOrWhiteSpace(config.Candidate);
        var (scenarios, profile, tier, opts, _) = ResolveRequest(config, preview: true, isCompare: isCompare);

        bool historical = !config.AaControl && !string.IsNullOrWhiteSpace(config.Baseline)
            && BaselineStore.Load(config.Baseline) != null;

        string? probeTarget = isCompare ? config.Candidate : config.Target;
        CapabilityReport? caps = null;
        if (detectCapabilities)
        {
            caps = await CapabilityDetector.DetectAsync(
                probeTarget,
                workspaceRoot: workspaceRoot,
                allowDesktopInteraction: opts.AllowDesktopInteraction,
                token: token, discoverTargets: false, requested: scenarios).ConfigureAwait(false);

            if (isCompare && !config.AaControl && !historical
                && !string.IsNullOrWhiteSpace(config.Baseline)
                && CapabilityDetector.IsSafeLocalTargetPath(config.Baseline)
                && File.Exists(config.Baseline))
            {
                CombineBaselineCapabilities(caps, CapabilityDetector.InspectTarget(config.Baseline), opts.AllowDesktopInteraction);
            }

            ConstrainAndroidSelection(scenarios, caps, opts);
        }

        return BenchmarkPlan.Create(scenarios, tier, opts.Rounds, opts.CustomDurationSeconds, opts.SampleIntervalMs,
            isCompare, historical, opts.AllowDesktopInteraction, opts.CustomWarmupSeconds,
            profile, opts.CustomIterations, opts.CustomConcurrency, opts.CustomLoadScale, caps,
            opts.CustomRuleCount, opts.TargetDeviceSerial, opts.TargetHost);
    }

    public static async Task<ExecutionOutcome> ExecuteRunAsync(
        BenchmarkRunConfig config,
        Action<string>? logger,
        bool emitProgressJsonl,
        CancellationToken parentToken,
        string? explicitJobId = null,
        string? workspaceRoot = null)
    {
        var (scenarios, profile, tier, execOpts, _) = ResolveRequest(config, preview: false, isCompare: false);
        string target = config.Target?.Trim() ?? string.Empty;
        bool hasTarget = !string.IsNullOrWhiteSpace(target);
        if (!hasTarget)
        {
            if (scenarios.Any(s => s.RequiresTargetExecutable))
                throw new ArgumentException("Missing required option '--target <path>'.");
            if (!string.IsNullOrWhiteSpace(config.SaveBaseline))
                throw new ArgumentException("Option '--save-baseline' requires '--target <path>'.");
        }
        else
        {
            if (!CapabilityDetector.IsSafeLocalTargetPath(target))
                throw new ArgumentException("Unsafe target executable path: " + target);
            if (!File.Exists(target))
                throw new FileNotFoundException("Target not found.", target);
            ValidateGenericProcessSafety(scenarios, target, "target");
        }

        string jobId = explicitJobId ?? JobManager.NewJobId("run");
        string outputDir = !string.IsNullOrWhiteSpace(config.OutputDirectory)
            ? Path.GetFullPath(config.OutputDirectory)
            : Path.Combine(Environment.CurrentDirectory, "benchmarks", jobId);
        using var outputLease = AcquireOutputDirectory(outputDir);

        var job = new JobStatusRecord
        {
            JobId = jobId,
            Command = "run",
            State = JobState.Running,
            Target = target,
            Profile = profile.ToString(),
            Suites = config.Suites is { Count: > 0 } ? config.Suites : scenarios.Select(s => s.Category.ToString()).Distinct().ToList(),
            Scenarios = scenarios.Select(s => s.Id).ToList(),
            OutputDirectory = outputDir,
            CliCommand = config.BuildCliCommand(),
            TotalRounds = execOpts.Rounds,
            TotalSteps = execOpts.Rounds * scenarios.Count,
            CurrentPhase = "Preparing"
        };
        using var jobCts = JobManager.CreateJobCancellation(jobId, parentToken);
        JobManager.SaveJob(job);
        var token = jobCts.Token;
        var evidence = new List<ScenarioResult>();

        try
        {
            execOpts.Capabilities = await CapabilityDetector.DetectAsync(
                hasTarget ? target : null,
                workspaceRoot: workspaceRoot,
                allowDesktopInteraction: execOpts.AllowDesktopInteraction,
                token: token, discoverTargets: false, requested: scenarios).ConfigureAwait(false);

            ConstrainAndroidSelection(scenarios, execOpts.Capabilities, execOpts);

            execOpts.Logger = msg =>
            {
                JobManager.AppendLog(job, $"[{DateTime.UtcNow:HH:mm:ss}] {msg}");
                logger?.Invoke(msg);
                JobManager.PublishEvent("job_log", new { jobId, message = msg, timestampUtc = DateTime.UtcNow });
            };
            execOpts.OnProgress = (done, total, round, scId, side, phase) =>
            {
                double pct = 0;
                JobManager.MutateAndSave(job, j =>
                {
                    j.CompletedSteps = done;
                    j.TotalSteps = total;
                    j.CurrentRound = round;
                    j.CurrentScenario = scId;
                    j.CurrentSide = side;
                    j.CurrentPhase = phase;
                    pct = j.ProgressPercent;
                });
                if (emitProgressJsonl)
                    Console.Error.WriteLine(JsonSerializer.Serialize(new { type = "progress", jobId, done, total, percent = pct, round, scenario = scId, side, phase, utc = DateTime.UtcNow }, BenchmarkJson.CompactOptions));
            };
            execOpts.OnLiveSample = sample =>
            {
                var point = new LiveMetricPoint
                {
                    TimestampUtc = sample.TimestampUtc,
                    ElapsedSeconds = Math.Round(sample.ElapsedMs / 1000.0, 2),
                    CpuPercentPerCore = sample.InstantCpuPercentPerCore is double cpu ? Math.Round(cpu, 2) : null,
                    PrivateMb = Math.Round(sample.PrivateBytes / 1048576.0, 2),
                    WorkingSetMb = Math.Round(sample.WorkingSetBytes / 1048576.0, 2),
                    Handles = sample.HandleCount,
                    Threads = sample.ThreadCount
                };
                JobManager.UpdateLatest(job, point);
                JobManager.PublishEvent("live_sample", new { jobId, scenario = job.CurrentScenario, metric = point });
            };

            var targetFiles = hasTarget ? ComparisonRunner.CaptureTargetFiles(target) : new Dictionary<string, string>();
            var startedUtc = DateTime.UtcNow;
            var observedEnvironment = await SystemEnvironmentInfo.CapturePreflightAsync(token).ConfigureAwait(false);
            var protocol = MeasurementProtocol.Create(scenarios, tier, execOpts.CustomDurationSeconds, execOpts.SampleIntervalMs,
                execOpts.CustomWarmupSeconds, profile, execOpts.CustomIterations, execOpts.CustomConcurrency, execOpts.CustomLoadScale);
            PopulateProtocolExtras(protocol, execOpts.CustomRuleCount, execOpts.AllowDesktopInteraction, execOpts.TargetDeviceSerial, execOpts.TargetHost);
            observedEnvironment.BindDevices(execOpts.Capabilities, protocol);
            if (observedEnvironment.HostLoadBeforeRun is { BusyCpuPercent: >= 30 } load)
                execOpts.Logger?.Invoke($"[WARNING] Whole-host CPU was {load.BusyCpuPercent:F1}% during the {load.WindowMs:F0} ms preflight; the run will retain all samples.");
            bool canceled = false;

            Dictionary<string, ProcessMetricSummary> summaries;
            try
            {
                summaries = await BenchmarkRunner.RunSuiteAsync(target, scenarios, execOpts, token, evidence).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                canceled = true;
                summaries = evidence.GroupBy(e => e.ScenarioId).ToDictionary(g => g.Key, g => BenchmarkRunner.AverageSummaries(g.Select(x => x.Metrics).ToList()));
            }

            foreach (var group in evidence.GroupBy(r => r.ScenarioId))
            {
                var reports = group.Select(r => r.Latency).OfType<LatencyReport>().ToList();
                if (reports.Count < 2 || reports.Count != group.Count()) continue;
                var aggregate = summaries[group.Key];
                aggregate.PooledLatency = ComparisonRunner.AggregateLatencyReports(reports);
                if (aggregate.PooledLatency?.PrimarySeries != null && reports.All(r => r.PrimarySeries?.ValidSampleCount > 0))
                {
                    aggregate.RoundDispersion ??= new();
                    aggregate.RoundDispersion["PrimaryP50Ms"] = RoundDispersion.Calculate(reports.Select(r => r.PrimarySeries!.P50));
                }
            }

            // Always persist collected evidence (including partial results on cancellation!)
            JobManager.MutateAndSave(job, j => j.CurrentPhase = "Reporting");

            string summaryPath = Path.Combine(outputDir, "run_summary.json");
            string evidencePath = Path.Combine(outputDir, "run_evidence.json");
            string metaPath = Path.Combine(outputDir, "run_metadata.json");
            using (var stream = File.Open(summaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, summaries, BenchmarkJson.CompactOptions);
            using (var stream = File.Open(evidencePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, evidence, BenchmarkJson.CompactOptions);

            observedEnvironment.VerifyDevices();

            bool sourceFilesUnchanged = true;
            string? sourceError = null;
            if (hasTarget)
            {
                try { ComparisonRunner.VerifyFilesUnchanged(target, targetFiles); }
                catch (Exception error) when (error is IOException or InvalidDataException)
                {
                    sourceFilesUnchanged = false;
                    sourceError = error.Message;
                }
            }

            var metadata = new
            {
                SchemaVersion = 5,
                ToolVersion = MeasurementProtocol.CurrentToolVersion,
                JobId = jobId,
                Profile = profile.ToString(),
                Categories = scenarios.Select(s => s.Category.ToString()).Distinct().ToList(),
                Protocol = protocol,
                TimestampUtc = startedUtc,
                Target = target,
                TargetVersion = execOpts.Capabilities.Target?.Version,
                TargetEdition = execOpts.Capabilities.Target?.Edition,
                TargetFiles = targetFiles,
                SourceFilesUnchanged = sourceFilesUnchanged,
                SourceError = sourceError,
                PartialResult = canceled,
                Tier = tier.ToString(),
                RequestedDurationSeconds = execOpts.CustomDurationSeconds,
                SampleIntervalMs = execOpts.SampleIntervalMs,
                Rounds = execOpts.Rounds,
                Environment = observedEnvironment
            };
            using (var stream = File.Open(metaPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, metadata, BenchmarkJson.CompactOptions);

            var published = ReviewPublisher.Publish(outputDir, finalize: false, exportCsv: config.ExportCsv, buildDigest: true);

            int completedCount = evidence.Count(r => r.Success && r.ExecutionState == ScenarioExecutionState.Completed);
            int unsupportedCount = evidence.Count(r => r.ExecutionState == ScenarioExecutionState.Unsupported);
            int evidenceInsufficientCount = evidence.Count(r => !r.Success && r.ExecutionState == ScenarioExecutionState.EvidenceInsufficient);
            int failedCount = evidence.Count(r => !r.Success && r.ExecutionState is not (ScenarioExecutionState.Unsupported or ScenarioExecutionState.EvidenceInsufficient));

            bool anyHardFailure = !sourceFilesUnchanged || failedCount > 0;
            bool allUnsupported = evidence.Count > 0 && unsupportedCount == evidence.Count;
            bool badSampling = observedEnvironment.AudioDevicesUnchanged == false || unsupportedCount > 0 || observedEnvironment.Calibration?.Consistent == false || evidenceInsufficientCount > 0 || evidence.Any(r => r.Success && r.Metrics.SamplingQuality?.SuitableForComparison == false);

            int exitCode;
            string status;
            JobState finalState;
            if (anyHardFailure)
            {
                exitCode = 3;
                status = "EXECUTION_ERROR";
                finalState = JobState.Failed;
            }
            else if (canceled)
            {
                exitCode = 130;
                status = evidence.Count > 0 ? "PARTIAL_CANCELED" : "CANCELED";
                finalState = evidence.Count > 0 ? JobState.Partial : JobState.Canceled;
            }
            else if (evidence.Count == 0)
            {
                exitCode = 3;
                status = "EXECUTION_ERROR";
                finalState = JobState.Failed;
            }
            else if (allUnsupported)
            {
                exitCode = 5;
                status = "UNSUPPORTED";
                finalState = JobState.Completed;
            }
            else if (badSampling)
            {
                exitCode = 4;
                status = "INCONCLUSIVE";
                finalState = JobState.Completed;
            }
            else
            {
                exitCode = 0;
                status = "MEASURED";
                finalState = JobState.Completed;
                if (!string.IsNullOrWhiteSpace(config.SaveBaseline) && hasTarget)
                {
                    var validEvidence = evidence.Where(r => r.ExecutionState != ScenarioExecutionState.Unsupported).ToList();
                    var validRounds = validEvidence.GroupBy(r => r.ScenarioId)
                        .ToDictionary(g => g.Key, g => g.Select(r => r.Metrics).ToList());
                    var validScenarios = validRounds.ToDictionary(kv => kv.Key, kv => BenchmarkRunner.AverageSummaries(kv.Value));
                    var latRounds = validEvidence.Where(r => r.Latency != null)
                        .GroupBy(r => r.ScenarioId)
                        .ToDictionary(g => g.Key, g => g.Select(r => r.Latency!).ToList());
                    var stabRounds = validEvidence.Where(r => r.Stability != null)
                        .GroupBy(r => r.ScenarioId)
                        .ToDictionary(g => g.Key, g => g.Select(r => r.Stability!).ToList());

                    var stored = new StoredBaseline
                    {
                        SchemaVersion = 5,
                        Protocol = protocol,
                        Profile = profile.ToString(),
                        Tier = tier.ToString(),
                        RequestedDurationSeconds = execOpts.CustomDurationSeconds,
                        SampleIntervalMs = execOpts.SampleIntervalMs,
                        TargetFiles = targetFiles,
                        Rounds = validRounds,
                        LatencyRounds = latRounds,
                        StabilityRounds = stabRounds,
                        LatencyReports = latRounds.ToDictionary(kv => kv.Key, kv => ComparisonRunner.AggregateLatencyReports(kv.Value)!),
                        StabilityReports = stabRounds.ToDictionary(kv => kv.Key, kv => ComparisonRunner.AggregateStabilityReports(kv.Value)!),
                        Name = config.SaveBaseline,
                        TargetPath = target,
                        ExeSha256 = ComparisonRunner.ComputeFileSha256(target),
                        Version = execOpts.Capabilities.Target?.Version ?? "",
                        Environment = observedEnvironment,
                        Scenarios = validScenarios
                    };
                    BaselineStore.Save(config.SaveBaseline, stored);
                    execOpts.Logger?.Invoke($"[Baseline Saved] '{config.SaveBaseline}' saved to baseline store.");
                }
            }

            JobManager.MutateAndSave(job, j =>
            {
                j.State = finalState;
                if (!canceled && j.TotalSteps > 0) j.CompletedSteps = j.TotalSteps;
                j.CompletedUtc = DateTime.UtcNow;
                j.CurrentPhase = "Done";
                j.ExitCode = exitCode;
                j.Verdict = status;
                j.ErrorMessage = !sourceFilesUnchanged ? sourceError : (evidence.Count == 0 && !canceled ? "No scenario evidence collected." : null);
                j.ReportHtmlPath = published.ReportHtml;
            });

            object runOutcomeSummary;
            try { runOutcomeSummary = published.Digest ?? AiSummaryFormatter.BuildCompactReportDigest(outputDir); }
            catch { runOutcomeSummary = summaries; }

            return new ExecutionOutcome
            {
                ExitCode = exitCode,
                Status = status,
                JobId = jobId,
                OutputDirectory = outputDir,
                ReportHtmlPath = published.ReportHtml,
                ReportMarkdownPath = published.ReportMarkdown,
                PrimaryJsonPath = summaryPath,
                ReviewFilePath = published.ReviewFile,
                CsvFiles = published.CsvFiles,
                CompletedCount = completedCount,
                FailedCount = failedCount,
                UnsupportedCount = unsupportedCount,
                Summary = runOutcomeSummary,
                ErrorMessage = !sourceFilesUnchanged ? sourceError : (evidence.Count == 0 && !canceled ? "No scenario evidence collected." : null)
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            bool anyEvidence = evidence.Count > 0;
            JobManager.MutateAndSave(job, j =>
            {
                j.State = anyEvidence ? JobState.Partial : JobState.Canceled;
                j.ExitCode = 130;
                j.Verdict = anyEvidence ? "PARTIAL_CANCELED" : "CANCELED";
                j.CurrentPhase = "Done";
                j.CompletedUtc = DateTime.UtcNow;
            });
            throw;
        }
        catch (Exception ex)
        {
            JobManager.MutateAndSave(job, j =>
            {
                j.State = JobState.Failed;
                j.ExitCode = 3;
                j.Verdict = "EXECUTION_ERROR";
                j.ErrorMessage = ex.Message;
                j.CurrentPhase = "Failed";
                j.CompletedUtc = DateTime.UtcNow;
            });
            throw;
        }
    }

    public static async Task<ExecutionOutcome> ExecuteCompareAsync(
        BenchmarkRunConfig config,
        Action<string>? logger,
        bool emitProgressJsonl,
        CancellationToken parentToken,
        string? explicitJobId = null,
        string? workspaceRoot = null)
    {
        var (scenarios, profile, tier, execOpts, _) = ResolveRequest(config, preview: false, isCompare: true);
        string candidate = config.Candidate ?? throw new ArgumentException("Missing required option '--candidate <path>'.");
        string baseline = config.AaControl ? candidate : (config.Baseline ?? throw new ArgumentException("Missing required option '--baseline <path|name>'."));
        if (!CapabilityDetector.IsSafeLocalTargetPath(candidate))
            throw new ArgumentException("Unsafe candidate executable path: " + candidate);
        if (!File.Exists(candidate)) throw new FileNotFoundException("Candidate not found.", candidate);

        var storedBaseline = config.AaControl ? null : BaselineStore.Load(baseline);
        if (storedBaseline == null)
        {
            if (!CapabilityDetector.IsSafeLocalTargetPath(baseline))
                throw new ArgumentException("Unsafe baseline path or unknown stored baseline: " + baseline);
            if (!File.Exists(baseline))
                throw new FileNotFoundException($"Baseline executable or stored baseline not found: {baseline}", baseline);
        }

        ValidateGenericProcessSafety(scenarios, candidate, "candidate");
        if (storedBaseline == null && File.Exists(baseline))
            ValidateGenericProcessSafety(scenarios, baseline, "baseline");

        string jobId = explicitJobId ?? JobManager.NewJobId("compare");
        string outputDir = !string.IsNullOrWhiteSpace(config.OutputDirectory)
            ? Path.GetFullPath(config.OutputDirectory)
            : Path.Combine(Environment.CurrentDirectory, "benchmarks", jobId);
        using var outputLease = AcquireOutputDirectory(outputDir);

        var job = new JobStatusRecord
        {
            JobId = jobId,
            Command = "compare",
            State = JobState.Running,
            Baseline = baseline,
            Target = candidate,
            Profile = profile.ToString(),
            Suites = config.Suites is { Count: > 0 } ? config.Suites : scenarios.Select(s => s.Category.ToString()).Distinct().ToList(),
            Scenarios = scenarios.Select(s => s.Id).ToList(),
            OutputDirectory = outputDir,
            CliCommand = config.BuildCliCommand(),
            TotalRounds = execOpts.Rounds,
            TotalSteps = execOpts.Rounds * scenarios.Count * (storedBaseline != null ? 1 : 2),
            CurrentPhase = "Preparing"
        };
        using var jobCts = JobManager.CreateJobCancellation(jobId, parentToken);
        JobManager.SaveJob(job);
        var token = jobCts.Token;
        SuiteComparisonResult? result = null;

        try
        {
            execOpts.Capabilities = await CapabilityDetector.DetectAsync(
                candidate,
                workspaceRoot: workspaceRoot,
                allowDesktopInteraction: execOpts.AllowDesktopInteraction,
                token: token, discoverTargets: false, requested: scenarios).ConfigureAwait(false);

            if (!config.AaControl && storedBaseline == null && File.Exists(baseline))
                CombineBaselineCapabilities(execOpts.Capabilities, CapabilityDetector.InspectTarget(baseline), execOpts.AllowDesktopInteraction);

            ConstrainAndroidSelection(scenarios, execOpts.Capabilities, execOpts);

            execOpts.Logger = msg =>
            {
                JobManager.AppendLog(job, $"[{DateTime.UtcNow:HH:mm:ss}] {msg}");
                logger?.Invoke(msg);
                JobManager.PublishEvent("job_log", new { jobId, message = msg, timestampUtc = DateTime.UtcNow });
            };
            execOpts.OnProgress = (done, total, round, scId, side, phase) =>
            {
                double pct = 0;
                JobManager.MutateAndSave(job, j =>
                {
                    j.CompletedSteps = done;
                    j.TotalSteps = total;
                    j.CurrentRound = round;
                    j.CurrentScenario = scId;
                    j.CurrentSide = side;
                    j.CurrentPhase = phase;
                    pct = j.ProgressPercent;
                });
                if (emitProgressJsonl)
                    Console.Error.WriteLine(JsonSerializer.Serialize(new { type = "progress", jobId, done, total, percent = pct, round, scenario = scId, side, phase, utc = DateTime.UtcNow }, BenchmarkJson.CompactOptions));
            };
            execOpts.OnLiveSample = sample =>
            {
                var point = new LiveMetricPoint
                {
                    TimestampUtc = sample.TimestampUtc,
                    ElapsedSeconds = Math.Round(sample.ElapsedMs / 1000.0, 2),
                    CpuPercentPerCore = sample.InstantCpuPercentPerCore is double cpu ? Math.Round(cpu, 2) : null,
                    PrivateMb = Math.Round(sample.PrivateBytes / 1048576.0, 2),
                    WorkingSetMb = Math.Round(sample.WorkingSetBytes / 1048576.0, 2),
                    Handles = sample.HandleCount,
                    Threads = sample.ThreadCount
                };
                JobManager.UpdateLatest(job, point);
                JobManager.PublishEvent("live_sample", new { jobId, scenario = job.CurrentScenario, side = job.CurrentSide, metric = point });
            };

            result = await ComparisonRunner.RunComparisonAsync(baseline, candidate, scenarios, execOpts, token).ConfigureAwait(false);

            JobManager.MutateAndSave(job, j => j.CurrentPhase = "Reporting");

            result.ReportHtmlPath = Path.Combine(outputDir, "report.html");
            result.AiSummaryMdPath = Path.Combine(outputDir, "ai-summary.md");
            string reportJsonPath = JsonReporter.SaveComparisonReport(result, outputDir);
            var published = ReviewPublisher.Publish(outputDir, finalize: false, exportCsv: config.ExportCsv, buildDigest: true);

            int completedCount = result.Runs.Count(r => r.Result.Success && r.Result.ExecutionState == ScenarioExecutionState.Completed);
            int unsupportedCount = result.Runs.Count(r => r.Result.ExecutionState == ScenarioExecutionState.Unsupported);
            int evidenceInsufficientCount = result.Runs.Count(r => !r.Result.Success && r.Result.ExecutionState == ScenarioExecutionState.EvidenceInsufficient);
            int failedCount = result.Runs.Count(r => !r.Result.Success && r.Result.ExecutionState is not (ScenarioExecutionState.Unsupported or ScenarioExecutionState.EvidenceInsufficient));

            bool anyFailed = !result.SourceFilesUnchanged || failedCount > 0;
            bool allUnsupported = result.Scenarios.Count > 0 && result.Scenarios.All(s => s.Unsupported);
            int exitCode;
            string status;
            JobState finalState;

            if (anyFailed)
            {
                exitCode = 3;
                status = "EXECUTION_ERROR";
                finalState = JobState.Failed;
            }
            else if (result.PartialResult)
            {
                exitCode = 130;
                status = result.Runs.Count > 0 ? "PARTIAL" : "CANCELED";
                finalState = result.Runs.Count > 0 ? JobState.Partial : JobState.Canceled;
            }
            else if (allUnsupported)
            {
                exitCode = 5;
                status = "UNSUPPORTED";
                finalState = JobState.Completed;
            }
            else
            {
                finalState = JobState.Completed;
                (exitCode, status) = result.OverallVerdict switch
                {
                    OverallVerdict.Pass when evidenceInsufficientCount > 0 => (4, "INCONCLUSIVE"),
                    OverallVerdict.Pass => (0, "PASS"),
                    OverallVerdict.RegressionDetected => (1, "REGRESSION_DETECTED"),
                    OverallVerdict.Inconclusive => (4, "INCONCLUSIVE"),
                    _ => (3, "EXECUTION_ERROR")
                };
            }

            JobManager.MutateAndSave(job, j =>
            {
                j.State = finalState;
                if (!result.PartialResult && j.TotalSteps > 0) j.CompletedSteps = j.TotalSteps;
                j.CompletedUtc = DateTime.UtcNow;
                j.CurrentPhase = "Done";
                j.ExitCode = exitCode;
                j.Verdict = status;
                j.ReportHtmlPath = published.ReportHtml;
            });

            object compareOutcomeSummary;
            try { compareOutcomeSummary = published.Digest ?? AiSummaryFormatter.BuildCompactReportDigest(outputDir); }
            catch
            {
                compareOutcomeSummary = new
                {
                    result.OverallVerdict,
                    result.Profile,
                    result.Rounds,
                    result.IsAaControl,
                    result.UsesStoredBaseline,
                    result.PartialResult,
                    ScenarioCount = result.Scenarios.Count,
                    Regressions = result.RegressionsSummary,
                    Improvements = result.ImprovementsSummary
                };
            }

            return new ExecutionOutcome
            {
                ExitCode = exitCode,
                Status = status,
                JobId = jobId,
                OutputDirectory = outputDir,
                ReportHtmlPath = published.ReportHtml,
                ReportMarkdownPath = published.ReportMarkdown,
                PrimaryJsonPath = reportJsonPath,
                ReviewFilePath = published.ReviewFile,
                CsvFiles = published.CsvFiles,
                CompletedCount = completedCount,
                FailedCount = failedCount,
                UnsupportedCount = unsupportedCount,
                Summary = compareOutcomeSummary,
                AiSummaryMarkdown = File.ReadAllText(result.AiSummaryMdPath),
                AiSummaryJson = File.ReadAllText(Path.Combine(outputDir, "ai-summary.json"))
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            bool anyEvidence = result?.Runs.Count > 0;
            JobManager.MutateAndSave(job, j =>
            {
                j.State = anyEvidence ? JobState.Partial : JobState.Canceled;
                j.ExitCode = 130;
                j.Verdict = anyEvidence ? "PARTIAL" : "CANCELED";
                j.CurrentPhase = "Done";
                j.CompletedUtc = DateTime.UtcNow;
            });
            throw;
        }
        catch (Exception ex)
        {
            JobManager.MutateAndSave(job, j =>
            {
                j.State = JobState.Failed;
                j.ExitCode = 3;
                j.Verdict = "EXECUTION_ERROR";
                j.ErrorMessage = ex.Message;
                j.CurrentPhase = "Failed";
                j.CompletedUtc = DateTime.UtcNow;
            });
            throw;
        }
    }

    private static void ValidateConfigRanges(BenchmarkRunConfig config)
    {
        if (config.Rounds.HasValue && (config.Rounds.Value < 1 || config.Rounds.Value > 1000))
            throw new ArgumentException("Rounds must be an integer between 1 and 1000.");
        if (config.DurationSeconds.HasValue && (!double.IsFinite(config.DurationSeconds.Value) || config.DurationSeconds.Value < 0.5 || config.DurationSeconds.Value > 86400))
            throw new ArgumentException("DurationSeconds must be finite and between 0.5 and 86400.");
        if (config.WarmupSeconds.HasValue && (!double.IsFinite(config.WarmupSeconds.Value) || config.WarmupSeconds.Value < 0 || config.WarmupSeconds.Value > 3600))
            throw new ArgumentException("WarmupSeconds must be finite and between 0 and 3600.");
        if (config.SampleIntervalMs.HasValue && (config.SampleIntervalMs.Value < 20 || config.SampleIntervalMs.Value > 1000))
            throw new ArgumentException("SampleIntervalMs must be between 20 and 1000.");
        if (config.Iterations.HasValue && (config.Iterations.Value < 1 || config.Iterations.Value > 10000))
            throw new ArgumentException("Iterations must be between 1 and 10000.");
        if (config.Concurrency.HasValue && (config.Concurrency.Value < 1 || config.Concurrency.Value > 64))
            throw new ArgumentException("Concurrency must be between 1 and 64.");
        if (config.LoadScale.HasValue && (config.LoadScale.Value < 1 || config.LoadScale.Value > 100))
            throw new ArgumentException("LoadScale must be between 1 and 100.");
        if (config.RuleCount.HasValue && (config.RuleCount.Value < 0 || config.RuleCount.Value > 5000))
            throw new ArgumentException("RuleCount must be between 0 and 5000.");
        if (config.ScenarioTimeoutSeconds.HasValue && (config.ScenarioTimeoutSeconds.Value < 5 || config.ScenarioTimeoutSeconds.Value > 86400))
            throw new ArgumentException("ScenarioTimeoutSeconds must be between 5 and 86400.");
        if (!double.IsFinite(config.ThresholdCpuPercent) || config.ThresholdCpuPercent <= 0 || config.ThresholdCpuPercent > 1000)
            throw new ArgumentException("ThresholdCpuPercent must be finite and > 0 (up to 1000).");
        if (!double.IsFinite(config.ThresholdMemPercent) || config.ThresholdMemPercent <= 0 || config.ThresholdMemPercent > 1000)
            throw new ArgumentException("ThresholdMemPercent must be finite and > 0 (up to 1000).");
        if (!double.IsFinite(config.ThresholdLatencyPercent) || config.ThresholdLatencyPercent <= 0 || config.ThresholdLatencyPercent > 1000)
            throw new ArgumentException("ThresholdLatencyPercent must be finite and > 0 (up to 1000).");
        if (!double.IsFinite(config.BaselineMaxAgeDays) || config.BaselineMaxAgeDays < 0.01 || config.BaselineMaxAgeDays > 3650)
            throw new ArgumentException("BaselineMaxAgeDays must be finite and between 0.01 and 3650.");
    }

    private static void ValidateGenericProcessSafety(IReadOnlyList<IBenchmarkScenario> scenarios, string executablePath, string role)
    {
        if (!scenarios.Any(s => s.Id.Equals("generic_process", StringComparison.OrdinalIgnoreCase)))
            return;

        var info = CapabilityDetector.InspectTarget(executablePath);
        if (info.IsSonicRoute)
            throw new ArgumentException($"Refusing to run unisolated 'generic_process' against SonicRoute {role} '{Path.GetFileName(executablePath)}': generic_process would touch production %LocalAppData%\\SonicRoute or collide with running instances. Use isolated SonicRoute scenarios instead.");
    }

    private static void ConstrainAndroidSelection(
        IReadOnlyList<IBenchmarkScenario> scenarios, CapabilityReport capabilities, ExecutionOptions opts)
    {
        if (!scenarios.Any(s => s.RequiredCapabilities.Contains("adb_device", StringComparer.OrdinalIgnoreCase))) return;
        var cap = capabilities.Capabilities.FirstOrDefault(x => x.Id == "adb_device");
        if (cap == null || !cap.Available) return;

        var devices = capabilities.Android.Devices.Where(d => d.IsAuthorized).ToArray();
        var requested = opts.TargetDeviceSerial;
        if (string.IsNullOrWhiteSpace(requested) && devices.Length == 1)
        {
            opts.TargetDeviceSerial = devices[0].Serial;
            return;
        }
        if (!string.IsNullOrWhiteSpace(requested)
            && devices.Any(d => string.Equals(d.Serial, requested, StringComparison.Ordinal)))
            return;

        cap.Available = false;
        cap.Details = string.IsNullOrWhiteSpace(requested)
            ? "Multiple Android devices are authorized. Select a specific device before running this specialty."
            : "The selected Android device is not currently authorized.";
    }

    private static void CombineBaselineCapabilities(CapabilityReport candidateCaps, TargetBinaryInfo baselineInfo, bool allowDesktopInteraction)
    {
        foreach (var cap in candidateCaps.Capabilities)
        {
            bool baselineAvailable = cap.Id switch
            {
                "sonic_route_isolation" => baselineInfo.SupportsIsolation,
                "native_control_ipc" => baselineInfo.SupportsNativeControlLikely,
                "phone_edition" => baselineInfo.SupportsPhoneFeatures,
                _ => true
            };
            if (!baselineAvailable)
            {
                cap.Available = false;
                cap.Details = $"{cap.Details} [AND baseline '{baselineInfo.FileName}' ({baselineInfo.Edition} v{baselineInfo.Version}) lacks {cap.Id}]";
            }
        }

        candidateCaps.Scenarios.Clear();
        foreach (var scenario in ScenarioRegistry.GetAll())
            candidateCaps.Scenarios.Add(CapabilityDetector.EvaluateScenario(scenario, candidateCaps, allowDesktopInteraction));
    }

    private static void PopulateProtocolExtras(
        MeasurementProtocol protocol,
        int? ruleCount,
        bool allowDesktopInteraction,
        string? targetDeviceSerial,
        string? targetHost)
    {
        foreach (var sp in protocol.Scenarios.Values)
        {
            sp.RuleCount = ruleCount;
            sp.AllowDesktopInteraction = allowDesktopInteraction;
            sp.TargetDeviceSerial = targetDeviceSerial;
            sp.TargetHost = targetHost;
        }
    }

    private static Dictionary<string, string> ToOptionDictionary(BenchmarkRunConfig config)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        bool isLegacyQuickOrEnduranceSuite = string.IsNullOrWhiteSpace(config.Profile)
            && config.Suites is { Count: 1 }
            && config.Suites[0].Trim().ToLowerInvariant() is "quick" or "endurance";

        if (!string.IsNullOrWhiteSpace(config.Profile))
            d["profile"] = config.Profile;
        else if (!isLegacyQuickOrEnduranceSuite)
            d["profile"] = "standard";

        if (config.Suites is { Count: > 0 }) d["suite"] = string.Join(',', config.Suites);
        if (config.Features is { Count: > 0 }) d["feature"] = string.Join(',', config.Features);
        if (config.Scenarios is { Count: > 0 }) d["scenario"] = string.Join(',', config.Scenarios);
        if (!string.IsNullOrWhiteSpace(config.Module)) d["module"] = config.Module;
        if (config.Rounds.HasValue) d["rounds"] = config.Rounds.Value.ToString(CultureInfo.InvariantCulture);
        if (config.DurationSeconds.HasValue) d["duration"] = config.DurationSeconds.Value.ToString(CultureInfo.InvariantCulture);
        if (config.WarmupSeconds.HasValue) d["warmup"] = config.WarmupSeconds.Value.ToString(CultureInfo.InvariantCulture);
        if (config.Iterations.HasValue) d["iterations"] = config.Iterations.Value.ToString(CultureInfo.InvariantCulture);
        if (config.Concurrency.HasValue) d["concurrency"] = config.Concurrency.Value.ToString(CultureInfo.InvariantCulture);
        if (config.LoadScale.HasValue) d["load-scale"] = config.LoadScale.Value.ToString(CultureInfo.InvariantCulture);
        if (config.RuleCount.HasValue) d["rule-count"] = config.RuleCount.Value.ToString(CultureInfo.InvariantCulture);
        if (config.AllowDesktopInteraction) d["allow-desktop-interaction"] = "true";
        return d;
    }

    private static FileStream AcquireOutputDirectory(string path)
    {
        CreateFreshOutputDirectory(path);
        var marker = Path.Combine(path, ".benchmarklab-running");
        var lease = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        try
        {
            if (Directory.EnumerateFileSystemEntries(path).Any(f => !f.Equals(marker, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Output directory acquired by another job.");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    public static void CreateFreshOutputDirectory(string path)
    {
        if (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any())
            throw new ArgumentException("Use a fresh output directory; existing evidence is not overwritten.");
        Directory.CreateDirectory(path);
    }
}
