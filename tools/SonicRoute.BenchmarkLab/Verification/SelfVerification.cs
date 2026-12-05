using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Comparison;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Engine;
using SonicRoute.BenchmarkLab.Helpers;
using SonicRoute.BenchmarkLab.Reporting;
using SonicRoute.BenchmarkLab.Scenarios;
using SonicRoute.BenchmarkLab.Server;
using SonicRoute.BenchmarkLab.Storage;

namespace SonicRoute.BenchmarkLab.Verification;

public static class SelfVerification
{
    private static int _passed, _failed;
    private static HashSet<string>? _selectedFeatures;
    public static readonly string[] Features = { "cpu", "statistics", "sampling", "protocol", "latency", "stability", "capabilities", "jobs", "reports", "studio", "sandbox", "cleanup", "lifecycle" };
    private static bool Selected(string feature) => _selectedFeatures == null || _selectedFeatures.Contains(feature);

    private static void Check(bool valid, string name)
    {
        if (!valid) throw new InvalidOperationException(name);
        _passed++;
        Console.WriteLine("PASS " + name);
    }

    private static void Case(string feature, string name, Action action)
    {
        if (!Selected(feature)) return;
        try { action(); }
        catch (Exception error) { _failed++; Console.WriteLine("FAIL " + name + ": " + error.Message); }
    }

    private static ProcessMetricSummary Summary(double cpu = 100, double duration = 10, double memoryMb = 50) => new()
    {
        DurationSeconds = duration,
        SampleCount = 100,
        TotalCpuTimeMs = cpu,
        PrivateBytes = new() { Count = 100, Mean = memoryMb * 1024 * 1024, Max = memoryMb * 1024 * 1024 },
        PeakWorkingSetBytes = (long)(memoryMb * 1.2 * 1024 * 1024),
        ThreadCount = new() { Count = 100, Mean = 12, Max = 12 },
        HandleCount = new() { Count = 100, Mean = 100, Max = 100 }
    };

    private static ScenarioComparisonResult Compare(ProcessMetricSummary a, ProcessMetricSummary b) =>
        RegressionEvaluator.EvaluateScenario("fixture", "Fixture", a, b, 5, 10, 3);

    private static MetricComparisonResult Cpu(ScenarioComparisonResult result) =>
        result.MetricComparisons.Single(m => m.MetricName == "Total CPU Time");

    public static async Task<int> RunAllAsync(string? realSonicRouteExe = null, string? evidenceDirectory = null, string? features = null)
    {
        _selectedFeatures = features == null ? null : features.Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_selectedFeatures?.Any(f => !Features.Contains(f, StringComparer.OrdinalIgnoreCase)) == true)
            throw new ArgumentException("Unknown verify feature. Supported: " + string.Join(", ", Features));
        _passed = _failed = 0;
        Console.WriteLine("BenchmarkLab 2.0: protocol, sampling, latency, stability, jobs, reports, studio security, capabilities and owned native-process checks");

        Case("cpu", "CPU window normalization", () =>
        {
            var result = Compare(Summary(100, 10), Summary(200, 20));
            Check(Cpu(result).DeltaAbsolute == 0 && Cpu(result).Verdict == MetricVerdict.Stable, "unequal windows normalize CPU rates without changing raw totals");
            Check(result.CandidateSummary.TotalCpuTimeMs == 200, "raw CPU remains auditable");
        });

        Case("cpu", "Low CPU and zero baseline", () =>
        {
            var result = Compare(Summary(0), Summary(15.625));
            Check(Cpu(result).Verdict == MetricVerdict.Inconclusive && result.Verdict == OverallVerdict.Inconclusive, "sub-30ms change is inconclusive rather than a false stable pass");
            Check(!Cpu(result).DeltaPercentDefined && Cpu(result).Details.Contains("percentage undefined"), "zero baseline has no invented percentage");
            Check(Cpu(Compare(Summary(0), Summary(31))).Verdict == MetricVerdict.Regressed, "existing 30ms absolute gate is not raised to hide increases");
        });

        Case("statistics", "Real signals and round noise", () =>
        {
            var result = Compare(Summary(100), Summary(250));
            RegressionEvaluator.ApplyRoundEvidence(result, new[] { Summary(98), Summary(100), Summary(102) }, new[] { Summary(248), Summary(250), Summary(252) });
            Check(result.Verdict == OverallVerdict.RegressionDetected, "repeatable CPU regression remains detected with paired rounds");
            var memory = Compare(Summary(), Summary(memoryMb: 80));
            Check(memory.MetricComparisons.Single(m => m.MetricName == "Private Memory").Verdict == MetricVerdict.Regressed, "large memory regression remains detected");
            var jitter = Compare(Summary(166.67), Summary(233.33));
            RegressionEvaluator.ApplyRoundEvidence(jitter, new[] { Summary(100), Summary(300), Summary(100) }, new[] { Summary(300), Summary(100), Summary(300) });
            Check(Cpu(jitter).Verdict == MetricVerdict.Inconclusive, "contradictory paired rounds cannot be judged from the mean alone");
            var single = Compare(Summary(), Summary());
            RegressionEvaluator.ApplyRoundEvidence(single, new[] { Summary() }, new[] { Summary() });
            Check(single.Verdict == OverallVerdict.Inconclusive, "single round cannot establish repeatability");
        });

        Case("statistics", "Paired and Welch intervals", () =>
        {
            var paired = RoundStatistics.Calculate(new double[] { 1, 2, 3 }, new double[] { 4, 5, 6 }, true);
            Check(paired.Lower95 == 3 && paired.Upper95 == 3 && paired.DegreesOfFreedom == 2, "constant paired differences have zero standard error");
            var independent = RoundStatistics.Calculate(new double[] { 1, 2, 3 }, new double[] { 2, 4, 6, 8 }, false);
            Check(Math.Abs(independent.StandardError - Math.Sqrt(2)) < 0.000001 && Math.Abs(independent.DegreesOfFreedom - 216.0 / 53) < 0.000001, "unequal historical sample sizes use Welch-Satterthwaite degrees of freedom");
            Check(RoundStatistics.Critical95(2.9) == 4.303 && RoundStatistics.Critical95(100) == 2.043, "fractional/large degrees of freedom use conservative table bounds");
        });

        Case("latency", "Latency percentiles, jitter, histogram and provenance", () =>
        {
            var data = Enumerable.Range(1, 100).Select(x => (double)x).ToArray();
            var series = LatencySeries.FromSamples("Audio Loopback", "E2E", data, LatencyMeasurementMethod.DirectEndToEnd, droppedSamples: 5);
            Check(series.ValidSampleCount == 100 && series.DroppedSampleCount == 5, "tracks valid and dropped sample counts");
            Check(Math.Abs(series.P50 - 50.5) < 0.01 && Math.Abs(series.P90 - 90.1) < 0.01 && Math.Abs(series.P95 - 95.05) < 0.01 && Math.Abs(series.P99 - 99.01) < 0.01, "computes accurate P50/P90/P95/P99 percentiles");
            Check(Math.Abs(series.JitterMs - 1.0) < 0.001 && series.Histogram.Sum(b => b.Count) == 100, "computes exact jitter and complete histogram bins");
            var empty = LatencySeries.FromSamples("Empty", "None", Array.Empty<double>(), LatencyMeasurementMethod.DirectEndToEnd);
            Check(empty.Method == LatencyMeasurementMethod.Unmeasured && empty.ValidSampleCount == 0, "empty latency series is marked Unmeasured rather than zero latency");
        });

        Case("stability", "OLS linear regression leak slope & R2", () =>
        {
            var samples = Enumerable.Range(0, 11).Select(i => new ProcessSample { ElapsedMs = i * 1000.0, PrivateBytes = (50 + i * 2) * 1024L * 1024L }).ToArray();
            var agg = ProcessMetricSummary.Aggregate(samples, 10.0);
            double slopeMbPerSec = agg.PrivateBytes.LinearSlopePerSecond / (1024.0 * 1024.0);
            Check(Math.Abs(slopeMbPerSec - 2.0) < 0.001 && Math.Abs(agg.PrivateBytes.LinearSlopeR2 - 1.0) < 0.001, "OLS linear slope accurately detects 2 MB/s steady memory growth with R²=1");
        });

        Case("sampling", "Time weighted means, invalid reads, and gap quality", () =>
        {
            var bad = Summary(); bad.MeasurementValid = false; bad.MeasurementError = "Read denied";
            var result = Compare(bad, Summary());
            Check(result.Verdict == OverallVerdict.Inconclusive && result.MetricComparisons.Count == 0 && result.Notes.Contains("Read denied"), "read failure never becomes zero resource use or a pass");
            var samples = new[] { new ProcessSample { ElapsedMs = 0, PrivateBytes = 0 }, new ProcessSample { ElapsedMs = 100, PrivateBytes = 100 }, new ProcessSample { ElapsedMs = 1000, PrivateBytes = 100 } };
            var summary = ProcessMetricSummary.Aggregate(samples, 1);
            Check(Math.Abs(summary.PrivateBytes.Mean - 95) < 0.000001, "irregular resource samples are weighted by elapsed time");
            var quality = SamplingQuality.Calculate(samples, 200);
            Check(!quality.SuitableForComparison && quality.DelayedIntervalCount == 1 && Math.Abs(quality.DelayedTimeFraction - 0.9) < 0.000001, "large sample gaps invalidate gating");

            var trailingSamples = new[]
            {
                new ProcessSample { ElapsedMs = 0, PrivateBytes = 100 },
                new ProcessSample { ElapsedMs = 200, PrivateBytes = 100 },
                new ProcessSample { ElapsedMs = 400, PrivateBytes = 100 },
                new ProcessSample { ElapsedMs = 600, PrivateBytes = 100 },
                new ProcessSample { ElapsedMs = 800, PrivateBytes = 100 },
                new ProcessSample { ElapsedMs = 805, PrivateBytes = 100, IsTrailingShortSample = true, IsStopEndpointSample = true }
            };
            var trailingQuality = SamplingQuality.Calculate(trailingSamples, 200);
            Check(trailingQuality.SuitableForComparison && trailingQuality.IntervalsMs.Min >= 199.0 && Math.Abs(trailingQuality.IntervalsMs.Mean - 200.0) < 0.01,
                "SamplingQuality excludes trailing stop-endpoint short delta from IntervalsMs");
        });

        using var scratch = new OwnedTestDirectory("Verify");
        string output = evidenceDirectory ?? scratch.DirectoryPath;
        Directory.CreateDirectory(output);

        Case("protocol", "Orthogonal Profile x Suite and legacy 1.2 mode compatibility", () =>
        {
            var lightPerf = new BenchmarkRunConfig { Profile = "light", Suites = new() { "performance" } };
            var (sc1, p1, _, o1, _) = BenchmarkExecutionService.ResolveRequest(lightPerf, preview: true);
            Check(p1 == TestProfile.Light && sc1.All(s => s.Category == TestCategory.Performance) && o1.Rounds == 1, "light + performance selects performance scenarios at light intensity");

            var fullAll = new BenchmarkRunConfig { Profile = "full", Suites = new() { "performance", "stability", "latency" } };
            var (sc2, p2, _, o2, _) = BenchmarkExecutionService.ResolveRequest(fullAll, preview: true);
            Check(p2 == TestProfile.Full && sc2.Any(s => s.Category == TestCategory.Performance) && sc2.Any(s => s.Category == TestCategory.Stability) && sc2.Any(s => s.Category == TestCategory.Latency), "full + performance,stability,latency combines all three categories");

            var latSingle = new BenchmarkRunConfig { Profile = "standard", Suites = new() { "latency" }, Scenarios = new() { "audio_forwarding_latency" } };
            var (sc3, p3, _, _, _) = BenchmarkExecutionService.ResolveRequest(latSingle, preview: true);
            Check(p3 == TestProfile.Standard && sc3.Count == 1 && sc3[0].Id == "audio_forwarding_latency", "single latency scenario selection works orthogonally");

            // Legacy 1.2 mode checks
            var legacyLight = new Dictionary<string, string> { ["mode"] = "light" }; TestModes.Apply(legacyLight);
            Check(legacyLight["rounds"] == "1" && legacyLight["scenario"].Split(',').Length == 3 && legacyLight["duration"] == "3", "legacy --mode light preserved");
            var legacyFull = new Dictionary<string, string> { ["mode"] = "full" }; TestModes.Apply(legacyFull);
            Check(legacyFull["scenario"].Split(',').Length == 12 && legacyFull["rounds"] == "7" && legacyFull["duration"] == "60", "legacy --mode full preserved");
        });

        Case("jobs", "Cross-process JobManager status, cancellation signaling, and normal-completion disposal", () =>
        {
            string? prevStateDir = Environment.GetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_DIR");
            Environment.SetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_DIR", Path.Combine(scratch.DirectoryPath, "jobs"));
            try
            {
                string jobId = JobManager.NewJobId("verify");
                using (var lease = JobManager.CreateJobCancellation(jobId, CancellationToken.None))
                {
                    var rec = new JobStatusRecord { JobId = jobId, Command = "run", State = JobState.Running, TotalSteps = 4, CompletedSteps = 2, CurrentScenario = "idle_empty", CurrentPhase = "Measuring" };
                    JobManager.SaveJob(rec);
                    var loaded = JobManager.LoadJob(jobId);
                    Check(loaded != null && loaded.ProgressPercent == 50.0 && loaded.ProcessAlive, "job status persists and reads back live progress");
                    var (signaled, _) = JobManager.RequestCancel(jobId);
                    Check(signaled && lease.Token.IsCancellationRequested, "JobManager.RequestCancel cleanly cancels active job token");
                }

                // Verify normal-completion disposal unconditionally cleans up kernel EventWaitHandle
                string normalJobId = JobManager.NewJobId("verify_dispose");
                string cancelEventName = JobManager.CancelEventName(normalJobId);
                using (var normalLease = JobManager.CreateJobCancellation(normalJobId, CancellationToken.None))
                {
                    Check(!normalLease.Token.IsCancellationRequested, "fresh job cancellation lease starts uncanceled");
                }
                bool stillOpenable = EventWaitHandle.TryOpenExisting(cancelEventName, out var leakedHandle);
                if (stillOpenable) leakedHandle?.Dispose();
                var (afterDisposeSignaled, _) = JobManager.RequestCancel(normalJobId);
                Check(!stillOpenable && !afterDisposeSignaled, "normal-completion Dispose releases kernel EventWaitHandle and unregisters cancel hook");
            }
            finally { Environment.SetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_DIR", prevStateDir); }
        });

        Case("reports", "Reports preserve uncertainty, CSV export, AI review immutability, and numeric ReportCatalog scan", () =>
        {
            string directory = Path.Combine(output, "review-workflow"); Directory.CreateDirectory(directory);
            var scenario = Compare(Summary(0), Summary(15.625)); scenario.ScenarioName = "<script>bad</script>";
            var suite = new SuiteComparisonResult
            {
                BaselineTarget = "A.exe", CandidateTarget = "B.exe", Rounds = 3,
                DecisionReadiness = new() { RecommendedProtocolMet = false, Reasons = new() { "Smoke only" } },
                OverallVerdict = OverallVerdict.Inconclusive,
                Scenarios = new() { scenario },
                Runs = new() { new() { Round = 1, Side = "Candidate", Result = new() { ScenarioId = "fixture", Success = false, ErrorMessage = "load missing", Observations = new() { ["Proof"] = false }, Timeseries = new[] { new ProcessSample { TotalCpuTimeMs = 12 } } } } }
            };
            JsonReporter.SaveComparisonReport(suite, directory);
            AiSummaryFormatter.SaveFiles(suite, directory);
            var pending = ReviewPublisher.Publish(directory, finalize: false, exportCsv: true);
            Check(pending.ReviewStatus == "pending" && File.Exists(pending.ReportHtml) && File.Exists(pending.ReportMarkdown) && pending.CsvFiles.Count >= 2, "report publishes offline HTML, Markdown, CSV, review template and context");
            string html = File.ReadAllText(pending.ReportHtml);
            Check(!html.Contains("<script>bad</script>") && html.Contains("\\u003Cscript\\u003E"), "HTML embeds JSON safely without XSS escape");
            Check(!html.Contains("src=\"app.js\"") && !html.Contains("href=\"style.css\""), "standalone HTML has zero external script/stylesheet links");

            bool rejected = false;
            try { ReviewPublisher.Publish(directory, finalize: true); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "finalize rejects pending review");

            var review = JsonSerializer.Deserialize<ReviewPublisher.Review>(File.ReadAllText(pending.ReviewFile))!;
            review.Status = "complete"; review.Author.Model = "QA fixture model"; review.GeneratedUtc = DateTime.UtcNow.ToString("O");
            review.Summary = "QA fixture: evidence is inconclusive.";
            review.Findings.Add(new() { Title = "Evidence", Detail = "No product gain.", ScenarioId = "fixture", Severity = "warning" });
            review.RootCauses = new() { "Synthetic verification fixture." };
            review.OptimizationDirections = new() { "None — verification fixture." };
            review.RetestSuggestions = new() { "Run real target with >=5 rounds." };
            review.Limitations.Add("Synthetic fixture.");
            File.WriteAllText(pending.ReviewFile, JsonSerializer.Serialize(review));

            var complete = ReviewPublisher.Publish(directory, finalize: true);
            Check(complete.ReviewStatus == "complete" && complete.Revisions == 1, "finalize embeds completed AI review with extended fields");
            Check(ReviewPublisher.Publish(directory, finalize: true).Revisions == 1, "idempotent finalize does not duplicate history");

            // ReportCatalog.Scan with numeric ExecutionState in comparison report.json
            string catalogDir = Path.Combine(scratch.DirectoryPath, "catalog-numeric-enum");
            Directory.CreateDirectory(catalogDir);
            const string numericCompareJson = """
            {
              "BaselineTarget": "A.exe",
              "CandidateTarget": "B.exe",
              "TimestampUtc": "2026-12-05T00:00:00Z",
              "OverallVerdict": 0,
              "Scenarios": [{ "ScenarioId": "idle_empty", "Category": 0, "Verdict": 0 }],
              "Runs": [
                { "Round": 1, "Side": "Candidate", "Result": { "ScenarioId": "idle_empty", "Success": false, "ExecutionState": 2 } },
                { "Round": 2, "Side": "Candidate", "Result": { "ScenarioId": "idle_empty", "Success": true, "ExecutionState": 0 } }
              ]
            }
            """;
            File.WriteAllText(Path.Combine(catalogDir, "report.json"), numericCompareJson);
            var scanned = ReportCatalog.Scan(new[] { scratch.DirectoryPath });
            var foundEntry = scanned.FirstOrDefault(e => string.Equals(Path.GetFullPath(e.Directory), Path.GetFullPath(catalogDir), StringComparison.OrdinalIgnoreCase));
            Check(foundEntry != null && foundEntry.Kind == "comparison" && foundEntry.Verdict == "inconclusive", "ReportCatalog.Scan parses numeric ExecutionState without crashing and downgrades Unsupported to inconclusive");

            // ReportCatalog.Scan with PartialResult + NotRun (3) and single-run EvidenceInsufficient (4)
            string partialDir = Path.Combine(scratch.DirectoryPath, "catalog-partial-notrun");
            Directory.CreateDirectory(partialDir);
            const string partialNotRunJson = """
            {
              "BaselineTarget": "A.exe",
              "CandidateTarget": "B.exe",
              "TimestampUtc": "2026-12-05T01:00:00Z",
              "PartialResult": true,
              "OverallVerdict": 2,
              "Scenarios": [{ "ScenarioId": "idle_empty", "Category": 0, "Verdict": 2 }],
              "Runs": [
                { "Round": 1, "Side": "Candidate", "Result": { "ScenarioId": "idle_empty", "Success": false, "ExecutionState": 3 } }
              ]
            }
            """;
            File.WriteAllText(Path.Combine(partialDir, "report.json"), partialNotRunJson);

            string insuffDir = Path.Combine(scratch.DirectoryPath, "catalog-run-insuff");
            Directory.CreateDirectory(insuffDir);
            File.WriteAllText(Path.Combine(insuffDir, "run_metadata.json"), """{"Target":"B.exe","TimestampUtc":"2026-12-05T02:00:00Z"}""");
            File.WriteAllText(Path.Combine(insuffDir, "run_summary.json"), "{}");
            File.WriteAllText(Path.Combine(insuffDir, "run_evidence.json"), """[{"ScenarioId":"volume_routing_latency","Category":2,"Success":false,"ExecutionState":4,"Metrics":{}}]""");

            var scanned2 = ReportCatalog.Scan(new[] { scratch.DirectoryPath });
            var partialEntry = scanned2.FirstOrDefault(e => string.Equals(Path.GetFullPath(e.Directory), Path.GetFullPath(partialDir), StringComparison.OrdinalIgnoreCase));
            var insuffEntry = scanned2.FirstOrDefault(e => string.Equals(Path.GetFullPath(e.Directory), Path.GetFullPath(insuffDir), StringComparison.OrdinalIgnoreCase));
            Check(partialEntry != null && partialEntry.Verdict == "partial", "ReportCatalog.Scan preserves PartialResult with NotRun (3) instead of escalating to error");
            Check(insuffEntry != null && insuffEntry.Verdict == "inconclusive", "ReportCatalog.Scan classifies single-run EvidenceInsufficient (4) as inconclusive instead of error");
        });

        Case("sandbox", "Stable rule IDs and real JSONL", () =>
        {
            using var sandbox = new SonicRouteSandbox();
            sandbox.PopulateRules(4, "example.exe", triggerType: 0);
            var first = Directory.GetFiles(Path.Combine(sandbox.SandboxPath, "Automation")).Order().Select(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.Clone()).ToArray();
            sandbox.PopulateRules(4, "example.exe", triggerType: 0, hotkey: "Ctrl+Alt+Shift+F10");
            var second = Directory.GetFiles(Path.Combine(sandbox.SandboxPath, "Automation")).Order().Select(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.Clone()).ToArray();
            Check(first.Select(r => r.GetProperty("Id").GetString()).SequenceEqual(second.Select(r => r.GetProperty("Id").GetString())), "saving rules retains identities");
            Check(second.Select(r => r.GetProperty("Hotkey").GetString()).Distinct().Count() == 4, "distinct controlled hotkeys");
            string history = Path.Combine(sandbox.SandboxPath, "ExecutionHistory", "Lite"); Directory.CreateDirectory(history);
            File.WriteAllText(Path.Combine(history, "recent.jsonl"), JsonSerializer.Serialize(new { RuleId = second[0].GetProperty("Id").GetString(), ElapsedMs = 2500 }) + "\n{incomplete");
            Check(sandbox.ReadHistory().Length == 1, "history reader ignores incomplete JSONL tail");
        });

        Case("cleanup", "Owned temporary cleanup", () =>
        {
            string owned;
            using (var directory = new OwnedTestDirectory("Fixture"))
            {
                owned = directory.DirectoryPath;
                File.WriteAllText(Path.Combine(owned, "temporary.txt"), "owned fixture");
            }
            Check(!Directory.Exists(owned), "temporary material is removed after owned lifetime");
            bool rejected = false;
            try { using var invalid = new OwnedTestDirectory("Fixture", name: "../escape"); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "directory traversal rejected");
        });

        if (Selected("studio"))
        {
            try
            {
                await VerifyStudioServerSecurityAsync(scratch.DirectoryPath).ConfigureAwait(false);
            }
            catch (Exception error) { _failed++; Console.WriteLine("FAIL studio security checks: " + error.Message); }
        }

        if (Selected("capabilities"))
        {
            try
            {
                var caps = await CapabilityDetector.DetectAsync(realSonicRouteExe).ConfigureAwait(false);
                Check(caps.Capabilities.Count >= 10 && caps.Scenarios.Count == ScenarioRegistry.GetAll().Count, "capability detector evaluates every registered scenario");
            }
            catch (Exception error) { _failed++; Console.WriteLine("FAIL capability checks: " + error.Message); }
        }

        if (Selected("lifecycle"))
        {
            try
            {
                string self = Environment.ProcessPath ?? Path.ChangeExtension(typeof(SelfVerification).Assembly.Location, ".exe");
                using (var monitor = ProcessMonitor.Launch(self, "__worker threads 2500", measureStartupLatency: false))
                {
                    monitor.Start();
                    await Task.Delay(1600).ConfigureAwait(false);
                    var metrics = await monitor.StopAsync().ConfigureAwait(false);
                    Check(metrics.MeasurementValid && metrics.SampleCount >= 7 && metrics.PrivateBytes.Mean > 0, "owned native process produces valid CPU/memory/handle samples");
                    Check(metrics.ThreadCount.Max - metrics.ThreadCount.Min >= 4, "native thread changes observed after Process.Refresh");
                    using var reference = Process.GetProcessById(monitor.ProcessId);
                    using (var attached = ProcessMonitor.Attach(monitor.ProcessId))
                    {
                        bool rejected = false; try { attached.Kill(); } catch (InvalidOperationException) { rejected = true; }
                        Check(rejected && !reference.HasExited, "attached processes cannot be killed by monitor API");
                    }
                    monitor.Dispose();
                    Check(reference.WaitForExit(1500), "disposing monitor terminates owned process");
                }

                // Live NativeMethods.CountProcessSockets verification against loopback TCP + UDP sockets
                using (var tcpListener = new TcpListener(IPAddress.Loopback, 0))
                using (var udpClient = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                {
                    tcpListener.Start();
                    byte[]? sockBuf = null;
                    var (tcpCount, udpCount) = NativeMethods.CountProcessSockets(Environment.ProcessId, ref sockBuf);
                    Check(tcpCount.HasValue && tcpCount.Value >= 1 && udpCount.HasValue && udpCount.Value >= 1,
                        "NativeMethods.CountProcessSockets observes active loopback TCP and UDP sockets without returning null");
                }
            }
            catch (Exception error) { _failed++; Console.WriteLine("FAIL lifecycle checks: " + error.Message); }
        }

        if (!string.IsNullOrWhiteSpace(realSonicRouteExe))
        {
            try
            {
                var result = await BenchmarkRunner.RunScenarioAsync(new IdleEmptyScenario(),
                    new BenchmarkContext { TargetExecutable = realSonicRouteExe, Tier = BenchmarkTier.Quick, CustomDurationSeconds = 1.0 }).ConfigureAwait(false);
                Check(result.Success && result.Observations.ContainsKey("SandboxEvidence"), "explicit real SonicRoute target confirms isolated readiness and measurement");
            }
            catch (Exception error) { _failed++; Console.WriteLine("FAIL explicit target: " + error); }
        }
        else Console.WriteLine("NOT TESTED actual SonicRoute (supply --target explicitly; no auto-discovered user application is started)");

        Console.WriteLine($"RESULT passed={_passed} failed={_failed} reportFixture={output}");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task VerifyStudioServerSecurityAsync(string workspaceRoot)
    {
        string? prevStateDir = Environment.GetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_DIR");
        string? prevBaselinesDir = Environment.GetEnvironmentVariable("SONICROUTE_BENCHMARK_BASELINES_DIR");
        string isolatedStateDir = Path.Combine(workspaceRoot, "studio-state", "jobs");
        string isolatedBaselinesDir = Path.Combine(workspaceRoot, "studio-state", "baselines");
        Directory.CreateDirectory(isolatedStateDir);
        Directory.CreateDirectory(isolatedBaselinesDir);
        Environment.SetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_DIR", isolatedStateDir);
        Environment.SetEnvironmentVariable("SONICROUTE_BENCHMARK_BASELINES_DIR", isolatedBaselinesDir);

        using var server = new StudioServer(port: 0, workspaceRoot: workspaceRoot);
        using var serverCts = new CancellationTokenSource();
        var serverTask = server.RunAsync(openBrowser: false, serverCts.Token, quiet: true);

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };

        // Wait until listener accepts GET /
        HttpResponseMessage? rootResp = null;
        for (int i = 0; i < 20; i++)
        {
            try
            {
                rootResp = await http.GetAsync("/").ConfigureAwait(false);
                break;
            }
            catch { await Task.Delay(50).ConfigureAwait(false); }
        }

        try
        {
            Check(rootResp != null && rootResp.StatusCode == HttpStatusCode.OK
                && rootResp.Headers.TryGetValues("X-Frame-Options", out var xfo) && xfo.Contains("DENY")
                && rootResp.Headers.TryGetValues("X-Content-Type-Options", out var xcto) && xcto.Contains("nosniff")
                && rootResp.Headers.TryGetValues("Content-Security-Policy", out _),
                "StudioServer GET / returns 200 with strict security headers");

            // Bad Host header -> 403
            using (var badHostReq = new HttpRequestMessage(HttpMethod.Get, "/api/scenarios"))
            {
                badHostReq.Headers.Host = $"evil.example:{server.Port}";
                badHostReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(badHostReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.Forbidden, "StudioServer rejects bad Host header with 403");
            }

            // Cross-site Origin & Sec-Fetch-Site -> 403
            using (var badOriginReq = new HttpRequestMessage(HttpMethod.Get, "/api/scenarios"))
            {
                badOriginReq.Headers.Add("Origin", "https://evil.example");
                badOriginReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(badOriginReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.Forbidden, "StudioServer rejects cross-site Origin header with 403");
            }

            using (var crossSiteReq = new HttpRequestMessage(HttpMethod.Get, "/api/scenarios"))
            {
                crossSiteReq.Headers.Add("Sec-Fetch-Site", "cross-site");
                crossSiteReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(crossSiteReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.Forbidden, "StudioServer rejects Sec-Fetch-Site: cross-site with 403");
            }

            // Missing token -> 401
            using (var noTokenResp = await http.GetAsync("/api/scenarios").ConfigureAwait(false))
            {
                Check(noTokenResp.StatusCode == HttpStatusCode.Unauthorized, "StudioServer rejects missing session token with 401");
            }

            // ?token= on POST -> 401 (only GET /api/events allows query token)
            using (var queryTokenPost = new HttpRequestMessage(HttpMethod.Post, $"/api/plan?token={Uri.EscapeDataString(server.SessionToken)}")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            })
            {
                using var resp = await http.SendAsync(queryTokenPost).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.Unauthorized, "StudioServer rejects ?token= query auth on POST with 401");
            }

            // /api/report?dir=C:\Windows traversal -> 403
            using (var travReq = new HttpRequestMessage(HttpMethod.Get, "/api/report?dir=" + Uri.EscapeDataString(@"C:\Windows")))
            {
                travReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(travReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.Forbidden, "StudioServer blocks /api/report path traversal outside allowed roots with 403");
            }

            // Valid GET /api/report returns 200 purely in-memory with ZERO disk writes
            string roReportDir = Path.Combine(workspaceRoot, "benchmarks", "studio-ro-check");
            Directory.CreateDirectory(roReportDir);
            File.WriteAllText(Path.Combine(roReportDir, "report.json"),
                """{"BaselineTarget":"A.exe","CandidateTarget":"B.exe","OverallVerdict":"Pass","Scenarios":[{"ScenarioId":"idle_empty","Category":"Performance","Verdict":"Pass"}],"Runs":[]}""");
            using (var roReq = new HttpRequestMessage(HttpMethod.Get, "/api/report?dir=" + Uri.EscapeDataString(roReportDir)))
            {
                roReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(roReq).ConfigureAwait(false);
                string roBody = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.OK
                    && roBody.Contains("\"ViewerSchemaVersion\"", StringComparison.Ordinal)
                    && !File.Exists(Path.Combine(roReportDir, "report-view.json"))
                    && !File.Exists(Path.Combine(roReportDir, "ai-review.json")),
                    "StudioServer GET /api/report serves read-only view JSON with zero disk writes");
            }

            // Malformed JSON -> 400
            using (var badJsonReq = new HttpRequestMessage(HttpMethod.Post, "/api/plan")
            {
                Content = new StringContent("{not-valid-json", Encoding.UTF8, "application/json")
            })
            {
                badJsonReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(badJsonReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.BadRequest, "StudioServer rejects malformed JSON with 400");
            }

            // UNC Baseline on POST /api/plan and POST /api/jobs/start -> 400 (never probes SMB)
            string selfExe = Environment.ProcessPath ?? Path.ChangeExtension(typeof(SelfVerification).Assembly.Location, ".exe");
            using (var uncPlanReq = new HttpRequestMessage(HttpMethod.Post, "/api/plan")
            {
                Content = new StringContent(JsonSerializer.Serialize(new BenchmarkRunConfig
                {
                    Command = "compare",
                    Baseline = @"\\evil.example\share\fake.exe",
                    Candidate = selfExe,
                    Scenarios = new() { "tool_self_overhead" }
                }), Encoding.UTF8, "application/json")
            })
            {
                uncPlanReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(uncPlanReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.BadRequest, "StudioServer POST /api/plan rejects UNC Baseline with 400");
            }

            using (var uncJobReq = new HttpRequestMessage(HttpMethod.Post, "/api/jobs/start")
            {
                Content = new StringContent(JsonSerializer.Serialize(new BenchmarkRunConfig
                {
                    Command = "compare",
                    Baseline = @"\\evil.example\share\fake.json",
                    Candidate = selfExe,
                    Scenarios = new() { "tool_self_overhead" },
                    Rounds = 1,
                    DurationSeconds = 1.0
                }), Encoding.UTF8, "application/json")
            })
            {
                uncJobReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(uncJobReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.BadRequest, "StudioServer POST /api/jobs/start rejects UNC Baseline JSON with 400");
            }

            // Oversized body (>256 KB) -> 413
            using (var bigReq = new HttpRequestMessage(HttpMethod.Post, "/api/plan")
            {
                Content = new StringContent("{\"Profile\":\"" + new string('a', 300_000) + "\"}", Encoding.UTF8, "application/json")
            })
            {
                bigReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(bigReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.RequestEntityTooLarge, "StudioServer rejects oversized >256KB body with 413");
            }

            // /api/jobs/cancel (empty job id slice bug) -> 400 or 404 (never 500)
            using (var badCancelReq = new HttpRequestMessage(HttpMethod.Post, "/api/jobs/cancel"))
            {
                badCancelReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(badCancelReq).ConfigureAwait(false);
                Check(resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, "StudioServer handles /api/jobs/cancel cleanly with 400/404");
            }

            // Stored baseline lookup + drive-relative/CWD .json rejection on GET /api/baselines/{name}
            var storedBase = new StoredBaseline
            {
                Name = "studio_verify_base",
                TargetPath = selfExe,
                Version = "2.0.0",
                Profile = "Light",
                Scenarios = new() { ["tool_self_overhead"] = Summary(50, 2) },
                Rounds = new() { ["tool_self_overhead"] = new() { Summary(50, 2) } }
            };
            BaselineStore.Save(storedBase.Name, storedBase);

            using (var getBaseReq = new HttpRequestMessage(HttpMethod.Get, "/api/baselines/studio_verify_base"))
            {
                getBaseReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(getBaseReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.OK, "StudioServer GET /api/baselines/{name} returns 200 for stored baseline");
            }

            using (var badBaseReq = new HttpRequestMessage(HttpMethod.Get, "/api/baselines/C%3Astudio_verify_base.json"))
            {
                badBaseReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(badBaseReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.BadRequest, "StudioServer GET /api/baselines/{name} rejects drive-relative path with 400");
            }

            // Stored-baseline compare POST /api/jobs/start (202) + concurrent single-active-job lock (409) + cancel
            var jobCfgJson = JsonSerializer.Serialize(new BenchmarkRunConfig
            {
                Command = "compare",
                Baseline = "studio_verify_base",
                Candidate = selfExe,
                Profile = "light",
                Scenarios = new() { "tool_self_overhead" },
                Rounds = 1,
                DurationSeconds = 3.0,
                WarmupSeconds = 0
            });
            string? startedJobId = null;
            using (var startReq1 = new HttpRequestMessage(HttpMethod.Post, "/api/jobs/start")
            {
                Content = new StringContent(jobCfgJson, Encoding.UTF8, "application/json")
            })
            {
                startReq1.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp1 = await http.SendAsync(startReq1).ConfigureAwait(false);
                string body1 = await resp1.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (resp1.StatusCode == HttpStatusCode.Accepted)
                {
                    using var doc = JsonDocument.Parse(body1);
                    if (doc.RootElement.TryGetProperty("jobId", out var jid)) startedJobId = jid.GetString();
                }
                Check(resp1.StatusCode == HttpStatusCode.Accepted && !string.IsNullOrEmpty(startedJobId),
                    "StudioServer POST /api/jobs/start accepts stored baseline name in compare mode with 202");
            }

            using (var startReq2 = new HttpRequestMessage(HttpMethod.Post, "/api/jobs/start")
            {
                Content = new StringContent(jobCfgJson, Encoding.UTF8, "application/json")
            })
            {
                startReq2.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp2 = await http.SendAsync(startReq2).ConfigureAwait(false);
                string body2 = await resp2.Content.ReadAsStringAsync().ConfigureAwait(false);
                Check(resp2.StatusCode == HttpStatusCode.Conflict && body2.Contains(startedJobId ?? "", StringComparison.Ordinal),
                    "StudioServer enforces single-active-job lock with 409 Conflict");
            }

            if (!string.IsNullOrEmpty(startedJobId))
            {
                bool canceledOk = false;
                for (int attempt = 0; attempt < 15; attempt++)
                {
                    using var cancelReq = new HttpRequestMessage(HttpMethod.Post, $"/api/jobs/{Uri.EscapeDataString(startedJobId)}/cancel");
                    cancelReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                    using var cancelResp = await http.SendAsync(cancelReq).ConfigureAwait(false);
                    if (cancelResp.StatusCode == HttpStatusCode.OK) { canceledOk = true; break; }
                    await Task.Delay(100).ConfigureAwait(false);
                }
                Check(canceledOk, "StudioServer POST /api/jobs/{id}/cancel safely cancels active job");
            }

            // Valid GET /api/scenarios & GET /api/capabilities -> 200
            using (var scReq = new HttpRequestMessage(HttpMethod.Get, "/api/scenarios"))
            {
                scReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(scReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.OK, "StudioServer GET /api/scenarios returns 200 with valid token");
            }

            using (var capReq = new HttpRequestMessage(HttpMethod.Get, "/api/capabilities"))
            {
                capReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(capReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.OK, "StudioServer GET /api/capabilities returns 200 with valid token");
            }
        }
        finally
        {
            rootResp?.Dispose();
            serverCts.Cancel();
            await Task.WhenAny(serverTask, Task.Delay(5000)).ConfigureAwait(false);
            Environment.SetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_DIR", prevStateDir);
            Environment.SetEnvironmentVariable("SONICROUTE_BENCHMARK_BASELINES_DIR", prevBaselinesDir);
        }
    }

    public static async Task<int> RunWorkerAsync(string[] args)
    {
        string mode = args.ElementAtOrDefault(0) ?? "idle";
        if (mode.Equals("audio-source", StringComparison.OrdinalIgnoreCase))
            return WasapiAudioHarness.RunAudioSourceWorker(args.Skip(1).ToArray());

        int duration = int.TryParse(args.ElementAtOrDefault(1), out int parsed) ? Math.Clamp(parsed, 1, 60000) : 2000;
        if (mode == "threads")
        {
            await Task.Delay(350).ConfigureAwait(false);
            using var done = new ManualResetEventSlim();
            var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() => done.Wait()) { IsBackground = true }).ToArray();
            foreach (var thread in threads) thread.Start();
            await Task.Delay(650).ConfigureAwait(false);
            done.Set();
            foreach (var thread in threads) thread.Join();
            await Task.Delay(Math.Max(1, duration - 1000)).ConfigureAwait(false);
        }
        else if (mode == "cpu")
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < duration) Thread.SpinWait(1000);
        }
        else await Task.Delay(duration).ConfigureAwait(false);
        return 0;
    }
}
