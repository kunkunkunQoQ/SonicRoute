using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Scenarios;

namespace SonicRoute.BenchmarkLab.Comparison;

public enum MetricVerdict
{
    Stable,
    Improved,
    Regressed,
    Inconclusive,
    Unmeasured
}

public enum OverallVerdict
{
    Pass,
    RegressionDetected,
    Inconclusive
}

public sealed class MetricComparisonResult
{
    public string MetricName { get; set; } = string.Empty;
    public string MetricGroup { get; set; } = "Performance"; // Performance | Stability | Latency
    public string Unit { get; set; } = string.Empty;
    public double BaselineValue { get; set; }
    public double CandidateValue { get; set; }
    public double DeltaAbsolute { get; set; }
    public double DeltaPercent { get; set; }
    public bool DeltaPercentDefined { get; set; } = true;
    public double ThresholdPercent { get; set; }
    public double AbsoluteNoiseFloor { get; set; }
    public bool LowerIsBetter { get; set; } = true;
    public MetricVerdict Verdict { get; set; } = MetricVerdict.Stable;
    public string Details { get; set; } = string.Empty;
    public RoundEvidence? RoundEvidence { get; set; }
}

public sealed class ScenarioComparisonResult
{
    public string ScenarioId { get; set; } = string.Empty;
    public string ScenarioName { get; set; } = string.Empty;
    public string Category { get; set; } = "Performance";
    public string Module { get; set; } = "General";
    public bool Unsupported { get; set; }
    public string ExecutionState { get; set; } = "Completed";
    public ProcessMetricSummary BaselineSummary { get; set; } = new();
    public ProcessMetricSummary CandidateSummary { get; set; } = new();
    public bool LatencyEvidenceIncomplete { get; set; }
    public LatencyReport? BaselineLatency { get; set; }
    public LatencyReport? CandidateLatency { get; set; }
    public StabilityReport? BaselineStability { get; set; }
    public StabilityReport? CandidateStability { get; set; }
    public List<MetricComparisonResult> MetricComparisons { get; set; } = new();
    public OverallVerdict Verdict { get; set; } = OverallVerdict.Pass;
    public string Notes { get; set; } = string.Empty;
}

public sealed class SuiteComparisonResult
{
    public int SchemaVersion { get; set; } = 4;
    public MeasurementProtocol? Protocol { get; set; }
    public string ToolVersion { get; set; } = MeasurementProtocol.CurrentToolVersion;
    public string Profile { get; set; } = "Standard";
    public List<string> Categories { get; set; } = new();
    public DecisionReadiness? DecisionReadiness { get; set; }
    public DateTime? BaselineSavedUtc { get; set; }
    public double BaselineMaxAgeDays { get; set; } = 7;
    public string BaselineSha256 { get; set; } = string.Empty;
    public string CandidateSha256 { get; set; } = string.Empty;
    public Dictionary<string, string> BaselineFiles { get; set; } = new();
    public Dictionary<string, string> CandidateFiles { get; set; } = new();
    public bool IsAaControl { get; set; }
    public bool UsesStoredBaseline { get; set; }
    public bool SourceFilesUnchanged { get; set; } = true;
    public bool PartialResult { get; set; }
    public List<BenchmarkRunEvidence> Runs { get; set; } = new();
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string BaselineTarget { get; set; } = string.Empty;
    public string CandidateTarget { get; set; } = string.Empty;
    public string BaselineVersion { get; set; } = string.Empty;
    public string CandidateVersion { get; set; } = string.Empty;
    public int Rounds { get; set; }
    public SystemEnvironmentInfo Environment { get; set; } = SystemEnvironmentInfo.CaptureCurrent();
    public List<ScenarioComparisonResult> Scenarios { get; set; } = new();
    public Dictionary<string, List<ProcessMetricSummary>> BaselineRounds { get; set; } = new();
    public Dictionary<string, List<ProcessMetricSummary>> CandidateRounds { get; set; } = new();
    public OverallVerdict OverallVerdict { get; set; } = OverallVerdict.Pass;
    public List<string> RegressionsSummary { get; set; } = new();
    public List<string> ImprovementsSummary { get; set; } = new();
    public List<string> Limitations { get; set; } = new();
    public string ReportJsonPath { get; set; } = string.Empty;
    public string ReportHtmlPath { get; set; } = string.Empty;
    public string AiSummaryMdPath { get; set; } = string.Empty;
}

public sealed class BenchmarkRunEvidence
{
    public int Round { get; set; }
    public string Side { get; set; } = "";
    public int Order { get; set; }
    public ScenarioResult Result { get; set; } = new();
}

public static class RegressionEvaluator
{
    private const double CpuTimeNoiseFloorMs = 30.0;
    private const double MemoryNoiseFloorBytes = 2 * 1024 * 1024;
    private const int HandleNoiseFloor = 8;
    private const int ThreadNoiseFloor = 2;
    private const double LatencyNoiseFloorMs = 1.5;
    private const int MinLatencyRoundSamples = 3;
    private const int MinP95RoundSamples = 20;
    private const double MemorySlopeNoiseFloorMbPerMin = 0.5;
    private const string EnvironmentProbeNote = "EnvironmentProbe: observer, network or ADB diagnostics do not exercise a verified product workload; informational only and excluded from binary A/B regression gating.";

    public static bool IsEnvironmentProbeScenario(string scenarioId, ProcessMetricSummary? baseline = null, ProcessMetricSummary? candidate = null)
    {
        return scenarioId is "network_transport_latency" or "android_transport_latency"
            or "tool_self_overhead" or "android_session_perf" or "android_reconnect_stability";
    }

    public static ScenarioComparisonResult EvaluateScenario(
        string scenarioId,
        string scenarioName,
        ProcessMetricSummary baseline,
        ProcessMetricSummary candidate,
        double cpuThresholdPercent = 5.0,
        double memoryThresholdPercent = 10.0,
        int rounds = 1,
        string category = "Performance",
        string module = "General",
        LatencyReport? baselineLatency = null,
        LatencyReport? candidateLatency = null,
        StabilityReport? baselineStability = null,
        StabilityReport? candidateStability = null,
        double latencyThresholdPercent = 15.0)
    {
        var result = new ScenarioComparisonResult
        {
            ScenarioId = scenarioId,
            ScenarioName = scenarioName,
            Category = category,
            Module = module,
            BaselineSummary = baseline,
            CandidateSummary = candidate,
            BaselineLatency = baselineLatency,
            CandidateLatency = candidateLatency,
            BaselineStability = baselineStability,
            CandidateStability = candidateStability
        };

        bool isEnvProbe = IsEnvironmentProbeScenario(scenarioId);
        if (!baseline.MeasurementValid || baseline.ProcessExitedDuringMeasurement || (!isEnvProbe && (baseline.SampleCount < 3 || baseline.DurationSeconds < 0.5)))
        {
            result.Verdict = OverallVerdict.Inconclusive;
            result.ExecutionState = "EvidenceInsufficient";
            result.Notes = $"Baseline measurement invalid: {baseline.MeasurementError} (samples={baseline.SampleCount}, duration={baseline.DurationSeconds:F2}s).";
            return result;
        }

        if (!candidate.MeasurementValid || candidate.ProcessExitedDuringMeasurement || (!isEnvProbe && (candidate.SampleCount < 3 || candidate.DurationSeconds < 0.5)))
        {
            result.Verdict = OverallVerdict.Inconclusive;
            result.ExecutionState = "EvidenceInsufficient";
            result.Notes = $"Candidate measurement invalid: {candidate.MeasurementError} (samples={candidate.SampleCount}, duration={candidate.DurationSeconds:F2}s).";
            return result;
        }

        if (baseline.SamplingQuality?.SuitableForComparison == false || candidate.SamplingQuality?.SuitableForComparison == false)
        {
            result.Verdict = OverallVerdict.Inconclusive;
            result.ExecutionState = "EvidenceInsufficient";
            result.Notes = "Sampling gaps/invalid timestamps make resource evidence unsuitable for a comparison gate; inspect per-round sampling quality.";
            return result;
        }

        bool hasRegression = false;

        // Performance resource metrics (skip pure synthetic zero-process transport probes if PrivateBytes == 0 on both)
        bool hasProcessMetrics = baseline.PrivateBytes.Mean > 0 || candidate.PrivateBytes.Mean > 0 || baseline.TotalCpuTimeMs > 0 || candidate.TotalCpuTimeMs > 0;
        if (hasProcessMetrics)
        {
            var cpuComp = CompareMetric("Total CPU Time", "Performance", "ms",
                baseline.TotalCpuTimeMs, candidate.CpuTimePerSecondMs * baseline.DurationSeconds,
                cpuThresholdPercent, CpuTimeNoiseFloorMs, lowerIsBetter: true);
            result.MetricComparisons.Add(cpuComp);
            cpuComp.Details += $"; CPU normalized to {baseline.DurationSeconds:F3}s baseline window; raw A={baseline.TotalCpuTimeMs:F3}ms/{baseline.DurationSeconds:F3}s, B={candidate.TotalCpuTimeMs:F3}ms/{candidate.DurationSeconds:F3}s";
            if (ShouldForceCpuFloorInconclusive(cpuComp))
            {
                cpuComp.Verdict = MetricVerdict.Inconclusive;
                cpuComp.Details += "; change is below the 30ms absolute uncertainty guard and baseline threshold is below quantization floor; use longer windows/A-A controls";
            }
            if (cpuComp.Verdict == MetricVerdict.Regressed) hasRegression = true;

            var privMemComp = CompareMetric("Private Memory", "Performance", "MB",
                baseline.PrivateBytes.Mean / (1024 * 1024), candidate.PrivateBytes.Mean / (1024 * 1024),
                memoryThresholdPercent, MemoryNoiseFloorBytes / (1024 * 1024), lowerIsBetter: true);
            result.MetricComparisons.Add(privMemComp);
            if (privMemComp.Verdict == MetricVerdict.Regressed) hasRegression = true;

            if (baseline.PrivateWorkingSetBytes is { Count: > 0 } bPws && candidate.PrivateWorkingSetBytes is { Count: > 0 } cPws)
            {
                var pwsComp = CompareMetric("Private Working Set", "Performance", "MiB",
                    bPws.Mean / 1048576d, cPws.Mean / 1048576d,
                    memoryThresholdPercent, MemoryNoiseFloorBytes / 1048576d, lowerIsBetter: true);
                result.MetricComparisons.Add(pwsComp);
                if (pwsComp.Verdict == MetricVerdict.Regressed) hasRegression = true;
            }

            var peakWsComp = CompareMetric("Peak Working Set", "Performance", "MB",
                baseline.PeakWorkingSetBytes / (1024.0 * 1024.0), candidate.PeakWorkingSetBytes / (1024.0 * 1024.0),
                memoryThresholdPercent, MemoryNoiseFloorBytes / (1024.0 * 1024.0), lowerIsBetter: true);
            result.MetricComparisons.Add(peakWsComp);
            if (peakWsComp.Verdict == MetricVerdict.Regressed) hasRegression = true;

            if (baseline.WindowMaxWorkingSetBytes > 0 && candidate.WindowMaxWorkingSetBytes > 0)
            {
                var sampledPeak = CompareMetric("Window Max Working Set", "Performance", "MiB",
                    baseline.WindowMaxWorkingSetBytes / 1048576d, candidate.WindowMaxWorkingSetBytes / 1048576d,
                    memoryThresholdPercent, MemoryNoiseFloorBytes / 1048576d, lowerIsBetter: true);
                result.MetricComparisons.Add(sampledPeak);
                if (sampledPeak.Verdict == MetricVerdict.Regressed) hasRegression = true;
            }

            var handleComp = CompareMetric("Handle Count", "Performance", "handles",
                baseline.HandleCount.Mean, candidate.HandleCount.Mean,
                thresholdPercent: 15.0, absoluteNoiseFloor: HandleNoiseFloor, lowerIsBetter: true);
            result.MetricComparisons.Add(handleComp);
            if (handleComp.Verdict == MetricVerdict.Regressed) hasRegression = true;

            var threadComp = CompareMetric("Thread Count", "Performance", "threads",
                baseline.ThreadCount.Mean, candidate.ThreadCount.Mean,
                thresholdPercent: 20.0, absoluteNoiseFloor: ThreadNoiseFloor, lowerIsBetter: true);
            result.MetricComparisons.Add(threadComp);
            if (threadComp.Verdict == MetricVerdict.Regressed) hasRegression = true;

            if (baseline.StartupLatencyMs.HasValue && candidate.StartupLatencyMs.HasValue)
            {
                var startupComp = CompareMetric("Input-idle Proxy Latency", "Latency", "ms",
                    baseline.StartupLatencyMs.Value, candidate.StartupLatencyMs.Value,
                    thresholdPercent: 15.0, absoluteNoiseFloor: 50.0, lowerIsBetter: true);
                result.MetricComparisons.Add(startupComp);
                if (startupComp.Verdict == MetricVerdict.Regressed) hasRegression = true;
            }
        }

        // A secondary metric cannot substitute for an unavailable primary metric.
        bool expectsLatency = baselineLatency != null || candidateLatency != null
            || string.Equals(category, "Latency", StringComparison.OrdinalIgnoreCase);
        var (bLat, cLat) = ResolveMatchedLatencySeries(baselineLatency, candidateLatency);
        if (bLat != null && cLat != null)
        {
            double clockBound = (bLat.ClockUncertaintyMs ?? 0) + (cLat.ClockUncertaintyMs ?? 0);
            var p50Comp = CompareMetric($"Latency P50 ({bLat.Name})", "Latency", "ms", bLat.P50, cLat.P50, latencyThresholdPercent, Math.Max(LatencyNoiseFloorMs, clockBound), lowerIsBetter: true);
            var p95Comp = CompareMetric($"Latency P95 ({bLat.Name})", "Latency", "ms", bLat.P95, cLat.P95, latencyThresholdPercent, Math.Max(LatencyNoiseFloorMs * 1.5, clockBound), lowerIsBetter: true);
            var jitterComp = CompareMetric($"Latency Jitter ({bLat.Name})", "Latency", "ms", bLat.JitterMs, cLat.JitterMs, latencyThresholdPercent * 1.5, Math.Max(LatencyNoiseFloorMs, clockBound), lowerIsBetter: true);
            MetricComparisonResult[] latencyMetrics = bLat.JitterAvailable && cLat.JitterAvailable
                ? [p50Comp, p95Comp, jitterComp] : [p50Comp, p95Comp];
            result.MetricComparisons.AddRange(latencyMetrics);
            foreach (var metric in latencyMetrics)
            {
                int minimum = MinimumLatencySamples(metric.MetricName);
                if (bLat.ValidSampleCount < minimum || cLat.ValidSampleCount < minimum)
                {
                    metric.Verdict = MetricVerdict.Inconclusive;
                    metric.Details += $"; descriptive only; minimum {minimum} valid samples per round for this metric";
                }
                else if ((cLat.CensoredP95Exceeded && metric.MetricName.StartsWith("Latency P95", StringComparison.Ordinal))
                    || (cLat.PacketLossPercent - bLat.PacketLossPercent > 5.0 && metric.Verdict == MetricVerdict.Improved))
                {
                    // Prevent survivorship bias where higher timeout/drop rate hides slow tail samples.
                    metric.Verdict = MetricVerdict.Inconclusive;
                    metric.Details += $"; survivorship guard triggered (baseline loss {bLat.PacketLossPercent:F1}%, candidate loss {cLat.PacketLossPercent:F1}%, censored={cLat.TimeoutCensoredCount})";
                }
                if (metric.Verdict == MetricVerdict.Regressed) hasRegression = true;
            }
        }
        else if (expectsLatency)
        {
            result.LatencyEvidenceIncomplete = true;
            result.Notes = AppendNote(result.Notes,
                "Primary latency is missing, invalid, ambiguous or uses a different method, clock domain or unit. No secondary measurement substituted.");
        }

        // Stability comparisons
        if (baselineStability != null && candidateStability != null)
        {
            if (baselineStability.NonCanceledSuccessPercent is double baseSuccess && candidateStability.NonCanceledSuccessPercent is double candidateSuccess)
            {
                var srComp = CompareMetric("Operation Success Rate", "Stability", "%",
                    baseSuccess, candidateSuccess,
                    thresholdPercent: 2.0, absoluteNoiseFloor: 1.0, lowerIsBetter: false);
                srComp.Details += " Denominator excludes separately reported client cancellations.";
                result.MetricComparisons.Add(srComp);
                if (srComp.Verdict == MetricVerdict.Regressed) hasRegression = true;
            }

            if (!baselineStability.ShortWindowUnreliable && !candidateStability.ShortWindowUnreliable)
            {
                double rawBaseSlope = baselineStability.PrivateBytesSlopeMbPerMin;
                double rawCandSlope = candidateStability.PrivateBytesSlopeMbPerMin;
                // Negative memory slope indicates shrinking memory (GC/trim), not a leak; compare non-negative leak rates.
                var slopeComp = CompareMetric("Private Memory Slope", "Stability", "MB/min",
                    Math.Max(0.0, rawBaseSlope), Math.Max(0.0, rawCandSlope),
                    thresholdPercent: 25.0, absoluteNoiseFloor: MemorySlopeNoiseFloorMbPerMin, lowerIsBetter: true);
                if (rawBaseSlope < 0 || rawCandSlope < 0)
                    slopeComp.Details += $"; negative slope clamped to 0 leak rate (raw A={rawBaseSlope:F3}, B={rawCandSlope:F3} MB/min)";
                result.MetricComparisons.Add(slopeComp);
                if (slopeComp.Verdict == MetricVerdict.Regressed) hasRegression = true;
            }
        }

        if (rounds <= 1)
            result.Notes = AppendNote(result.Notes, "Single-round test: Results subject to system scheduling variance. Multi-round recommended for final verification.");

        if (isEnvProbe)
        {
            ApplyEnvironmentProbeInformationalClamp(result);
            result.Verdict = OverallVerdict.Inconclusive;
            return result;
        }

        result.Verdict = hasRegression ? OverallVerdict.RegressionDetected
            : result.LatencyEvidenceIncomplete || result.MetricComparisons.Count == 0 || result.MetricComparisons.Any(m => m.Verdict == MetricVerdict.Inconclusive)
                ? OverallVerdict.Inconclusive
                : OverallVerdict.Pass;
        return result;
    }

    public static void ApplyRoundEvidence(
        ScenarioComparisonResult result,
        IReadOnlyList<ProcessMetricSummary> baseline,
        IReadOnlyList<ProcessMetricSummary> candidate,
        bool paired = true,
        IReadOnlyList<ScenarioResult>? baselineFullRuns = null,
        IReadOnlyList<ScenarioResult>? candidateFullRuns = null,
        IReadOnlyList<LatencyReport>? storedBaselineLatencyRounds = null,
        IReadOnlyList<StabilityReport>? storedBaselineStabilityRounds = null)
    {
        bool isEnvProbe = IsEnvironmentProbeScenario(result.ScenarioId, result.BaselineSummary, result.CandidateSummary);

        foreach (var metric in result.MetricComparisons)
        {
            Func<ProcessMetricSummary, double>? selector = metric.MetricName switch
            {
                "Total CPU Time" => s => s.CpuTimePerSecondMs * result.BaselineSummary.DurationSeconds,
                "Private Memory" => s => s.PrivateBytes.Mean / (1024 * 1024),
                "Private Working Set" => s => s.PrivateWorkingSetBytes is { Count: > 0 } p ? p.Mean / 1048576d : double.NaN,
                "Window Max Working Set" => s => s.WindowMaxWorkingSetBytes > 0 ? s.WindowMaxWorkingSetBytes / 1048576d : double.NaN,
                "Peak Working Set" => s => s.PeakWorkingSetBytes / (1024.0 * 1024.0),
                "Handle Count" => s => s.HandleCount.Mean,
                "Thread Count" => s => s.ThreadCount.Mean,
                "Input-idle Proxy Latency" => s => s.StartupLatencyMs ?? double.NaN,
                _ => null
            };

            double[]? aValues = null;
            double[]? bValues = null;

            if (selector != null)
            {
                if ((paired && baseline.Count != candidate.Count) || baseline.Count < 3 || candidate.Count < 3)
                {
                    metric.Verdict = MetricVerdict.Inconclusive;
                    metric.Details += "; fewer than three matched rounds, repeatability not established";
                    continue;
                }
                if (baseline.Concat(candidate).Any(s => !s.MeasurementValid || s.ProcessExitedDuringMeasurement || s.SamplingQuality?.SuitableForComparison == false))
                {
                    metric.Verdict = MetricVerdict.Inconclusive;
                    metric.Details += "; missing round measurement";
                    continue;
                }
                aValues = baseline.Select(selector).ToArray();
                bValues = candidate.Select(selector).ToArray();
            }
            else if (metric.MetricGroup == "Latency")
            {
                // Keep nulls in their original round position. Removing them can pair A round 1 with B round 2.
                var baseLatList = storedBaselineLatencyRounds is { Count: > 0 }
                    ? storedBaselineLatencyRounds.Cast<LatencyReport?>().ToArray()
                    : baselineFullRuns?.Select(r => r.Latency).ToArray();
                var candLatList = candidateFullRuns?.Select(r => r.Latency).ToArray();

                if (baseLatList == null || candLatList == null
                    || baseLatList.Length != baseline.Count || candLatList.Length != candidate.Count
                    || (paired && baseLatList.Length != candLatList.Length) || baseLatList.Length < 3 || candLatList.Length < 3)
                {
                    metric.Verdict = MetricVerdict.Inconclusive;
                    metric.Details += "; latency evidence is missing for one or more declared rounds";
                    continue;
                }
                Func<LatencySeries, double> latSel = metric.MetricName.StartsWith("Latency P50", StringComparison.Ordinal) ? s => s.P50
                    : metric.MetricName.StartsWith("Latency P95", StringComparison.Ordinal) ? s => s.P95
                    : s => s.JitterMs;
                string? targetSeriesName = ExtractLatencySeriesName(metric.MetricName);
                var (expectedBaseline, expectedCandidate) = ResolveMatchedLatencySeries(result.BaselineLatency, result.CandidateLatency);
                var aSeries = baseLatList.Select(l => ReadComparablePrimary(l, expectedBaseline, targetSeriesName)).ToArray();
                var bSeries = candLatList.Select(l => ReadComparablePrimary(l, expectedCandidate, targetSeriesName)).ToArray();
                int minimum = MinimumLatencySamples(metric.MetricName);
                if (aSeries.Concat(bSeries).Any(s => s == null || s.ValidSampleCount < minimum
                    || (metric.MetricName.StartsWith("Latency Jitter", StringComparison.Ordinal) && !s.JitterAvailable)))
                {
                    metric.Verdict = MetricVerdict.Inconclusive;
                    metric.Details += $"; each round must record the same primary method and at least {minimum} valid samples";
                    continue;
                }
                double baselineBound = aSeries.Max(s => s!.ClockUncertaintyMs ?? 0);
                double candidateBound = bSeries.Max(s => s!.ClockUncertaintyMs ?? 0);
                metric.AbsoluteNoiseFloor = Math.Max(metric.AbsoluteNoiseFloor, baselineBound + candidateBound);
                aValues = aSeries.Select(s => latSel(s!)).ToArray();
                bValues = bSeries.Select(s => latSel(s!)).ToArray();
            }
            else if (metric.MetricGroup == "Stability")
            {
                var baseStabList = storedBaselineStabilityRounds is { Count: > 0 }
                    ? storedBaselineStabilityRounds
                    : baselineFullRuns?.Select(r => r.Stability).Where(s => s != null).Cast<StabilityReport>().ToList();
                var candStabList = candidateFullRuns?.Select(r => r.Stability).Where(s => s != null).Cast<StabilityReport>().ToList();

                if (baseStabList == null || candStabList == null || baseStabList.Count != baseline.Count || candStabList.Count != candidate.Count || (paired && baseStabList.Count != candStabList.Count) || baseStabList.Count < 3 || candStabList.Count < 3)
                {
                    metric.Verdict = MetricVerdict.Inconclusive;
                    metric.Details += "; fewer than three matched rounds, repeatability not established";
                    continue;
                }
                Func<StabilityReport, double>? stabSel = metric.MetricName switch
                {
                    "Operation Success Rate" => s => s.NonCanceledSuccessPercent ?? double.NaN,
                    "Private Memory Slope" => s => s.ShortWindowUnreliable ? double.NaN : Math.Max(0.0, s.PrivateBytesSlopeMbPerMin),
                    _ => null
                };
                if (stabSel == null)
                {
                    metric.Verdict = MetricVerdict.Inconclusive;
                    metric.Details += "; unsupported stability round selector";
                    continue;
                }
                aValues = baseStabList.Select(stabSel).ToArray();
                bValues = candStabList.Select(stabSel).ToArray();
            }
            else
            {
                if (baseline.Count < 3 || candidate.Count < 3)
                {
                    metric.Verdict = MetricVerdict.Inconclusive;
                    metric.Details += "; fewer than three matched rounds";
                }
                continue;
            }

            if (aValues.Concat(bValues).Any(d => !double.IsFinite(d)))
            {
                metric.Verdict = MetricVerdict.Inconclusive;
                metric.Details += "; missing round measurement";
                continue;
            }

            double uncertainty = metric.AbsoluteNoiseFloor > 0
                ? metric.AbsoluteNoiseFloor
                : metric.MetricName switch
                {
                    "Total CPU Time" => CpuTimeNoiseFloorMs,
                    "Private Memory" or "Peak Working Set" or "Window Max Working Set" => 2.0,
                    "Handle Count" => HandleNoiseFloor,
                    "Thread Count" => ThreadNoiseFloor,
                    "Operation Success Rate" => 1.0,
                    "Private Memory Slope" => MemorySlopeNoiseFloorMbPerMin,
                    _ when metric.MetricGroup == "Latency" => LatencyNoiseFloorMs,
                    _ => 50.0
                };

            double baseMean = aValues.Average();
            double candMean = bValues.Average();
            double mean = candMean - baseMean;

            metric.BaselineValue = baseMean;
            metric.CandidateValue = candMean;
            metric.DeltaAbsolute = mean;
            metric.DeltaPercentDefined = metric.BaselineValue > 0.0001;
            metric.DeltaPercent = metric.DeltaPercentDefined ? mean / metric.BaselineValue * 100.0 : 0.0;
            metric.AbsoluteNoiseFloor = uncertainty;

            var recomputed = CompareMetric(metric.MetricName, metric.MetricGroup, metric.Unit,
                metric.BaselineValue, metric.CandidateValue, metric.ThresholdPercent, uncertainty, metric.LowerIsBetter);
            metric.Verdict = recomputed.Verdict;
            metric.Details = recomputed.Details;

            if (metric.MetricName == "Total CPU Time")
            {
                metric.Details += $"; CPU normalized to {result.BaselineSummary.DurationSeconds:F3}s baseline window; raw A={result.BaselineSummary.TotalCpuTimeMs:F3}ms/{result.BaselineSummary.DurationSeconds:F3}s, B={result.CandidateSummary.TotalCpuTimeMs:F3}ms/{result.CandidateSummary.DurationSeconds:F3}s";
                if (ShouldForceCpuFloorInconclusive(metric))
                {
                    metric.Verdict = MetricVerdict.Inconclusive;
                    metric.Details += "; change is below the 30ms absolute uncertainty guard and baseline threshold is below quantization floor";
                }
            }

            var interval = RoundStatistics.Calculate(aValues, bValues, paired);
            metric.RoundEvidence = interval;
            string nonParamNote = interval.NonParametricPValue.HasValue
                ? $", HL={interval.HodgesLehmannShift:F3}, p={interval.NonParametricPValue.Value:F3}"
                : "";
            string outlierNote = interval.OutlierWarning ? ", [outlier detected >3.5 modified-Z]" : "";
            metric.Details += $"; {interval.Method} rounds A={aValues.Length}, B={bValues.Length}, delta mean={mean:F3}, 95% descriptive interval=[{interval.Lower95:F3}, {interval.Upper95:F3}] {metric.Unit}{nonParamNote}{outlierNote}";

            double limit = Math.Max(uncertainty, Math.Abs(metric.BaselineValue) * metric.ThresholdPercent / 100.0);
            interval.DecisionLimit = limit;

            double effLower = metric.LowerIsBetter ? interval.Lower95 : -interval.Upper95;
            double effUpper = metric.LowerIsBetter ? interval.Upper95 : -interval.Lower95;
            bool overlapsGate = metric.Verdict switch
            {
                MetricVerdict.Regressed => effLower <= limit,
                MetricVerdict.Improved => effUpper >= -limit,
                MetricVerdict.Stable => effLower < -limit || effUpper > limit,
                _ => false
            };
            if (overlapsGate) metric.Verdict = MetricVerdict.Inconclusive;
        }

        if (isEnvProbe)
        {
            ApplyEnvironmentProbeInformationalClamp(result);
            result.Verdict = OverallVerdict.Inconclusive;
            return;
        }

        result.Verdict = result.MetricComparisons.Any(m => m.Verdict == MetricVerdict.Regressed) ? OverallVerdict.RegressionDetected
            : result.LatencyEvidenceIncomplete || result.MetricComparisons.Count == 0 || result.MetricComparisons.Any(m => m.Verdict == MetricVerdict.Inconclusive) ? OverallVerdict.Inconclusive : OverallVerdict.Pass;
    }

    private static (LatencySeries? Baseline, LatencySeries? Candidate) ResolveMatchedLatencySeries(
        LatencyReport? baselineLatency, LatencyReport? candidateLatency)
    {
        var a = ReadComparablePrimary(baselineLatency, null, baselineLatency?.PrimaryMetricName);
        var b = ReadComparablePrimary(candidateLatency, a, baselineLatency?.PrimaryMetricName);
        return a != null && b != null ? (a, b) : (null, null);
    }

    internal static bool SameLatencyIdentity(LatencySeries a, LatencySeries b) =>
        string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)
        && a.Method == b.Method && string.Equals(a.CaptureFormat, b.CaptureFormat, StringComparison.Ordinal)
        && (a.Stage != "PairedDigitalOnsets" || !string.IsNullOrEmpty(a.CaptureFormat))
        && !string.IsNullOrWhiteSpace(a.Unit) && string.Equals(a.Unit, b.Unit, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(a.Stage) && string.Equals(a.Stage, b.Stage, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(a.ClockDomain) && string.Equals(a.ClockDomain, b.ClockDomain, StringComparison.OrdinalIgnoreCase);

    private static LatencySeries? ReadComparablePrimary(LatencyReport? report, LatencySeries? expected, string? expectedName)
    {
        if (report == null || string.IsNullOrWhiteSpace(expectedName)
            || !string.Equals(report.PrimaryMetricName, expectedName, StringComparison.OrdinalIgnoreCase))
            return null;
        var matches = report.Series.Where(s => string.Equals(s.Name, expectedName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1) return null;
        var s = matches[0];
        if (s.ValidSampleCount <= 0 || s.Method == LatencyMeasurementMethod.Unmeasured
            || !SameLatencyIdentity(s, s) || (expected != null && !SameLatencyIdentity(expected, s))
            || !double.IsFinite(s.P50) || s.P50 < 0 || !double.IsFinite(s.P95) || s.P95 < s.P50
            || !double.IsFinite(s.JitterMs) || s.JitterMs < 0
            || (s.ClockUncertaintyMs is double uncertainty && (!double.IsFinite(uncertainty) || uncertainty < 0))
            || (s.Method == LatencyMeasurementMethod.CrossDeviceEstimated && s.ClockUncertaintyMs == null)) return null;
        return s;
    }

    private static int MinimumLatencySamples(string metricName) =>
        metricName.StartsWith("Latency P95", StringComparison.Ordinal) ? MinP95RoundSamples : MinLatencyRoundSamples;

    private static string? ExtractLatencySeriesName(string metricName)
    {
        int open = metricName.IndexOf('(');
        int close = metricName.LastIndexOf(')');
        if (open >= 0 && close > open + 1)
            return metricName[(open + 1)..close];
        return null;
    }

    private static bool ShouldForceCpuFloorInconclusive(MetricComparisonResult cpuComp) =>
        cpuComp.Verdict == MetricVerdict.Stable
        && Math.Abs(cpuComp.DeltaAbsolute) <= CpuTimeNoiseFloorMs
        && Math.Abs(cpuComp.BaselineValue) * cpuComp.ThresholdPercent / 100.0 < CpuTimeNoiseFloorMs;

    private static void ApplyEnvironmentProbeInformationalClamp(ScenarioComparisonResult result)
    {
        foreach (var metric in result.MetricComparisons)
        {
            metric.Verdict = MetricVerdict.Inconclusive;
            if (!metric.Details.Contains("EnvironmentProbe", StringComparison.Ordinal))
                metric.Details += "; [EnvironmentProbe: host-only probe, informational only, excluded from binary A/B regression gate]";
        }
        result.Notes = AppendNote(result.Notes, EnvironmentProbeNote);
    }

    private static string AppendNote(string existing, string addition)
    {
        if (string.IsNullOrWhiteSpace(existing)) return addition;
        if (existing.Contains(addition, StringComparison.Ordinal)) return existing;
        return existing + "; " + addition;
    }

    private static MetricComparisonResult CompareMetric(
        string name,
        string group,
        string unit,
        double baselineVal,
        double candidateVal,
        double thresholdPercent,
        double absoluteNoiseFloor,
        bool lowerIsBetter = true)
    {
        double deltaAbs = candidateVal - baselineVal;
        bool percentageDefined = baselineVal > 0.0001;
        double deltaPct = percentageDefined ? (deltaAbs / baselineVal) * 100.0 : 0.0;
        double fmtPct = Math.Abs(deltaPct) < 1e-12 ? 0.0 : deltaPct;
        double fmtAbs = Math.Abs(deltaAbs) < 1e-12 ? 0.0 : deltaAbs;

        MetricVerdict verdict;
        if (Math.Abs(deltaAbs) <= absoluteNoiseFloor)
        {
            verdict = MetricVerdict.Stable;
        }
        else if (!percentageDefined)
        {
            double effectiveDelta = lowerIsBetter ? deltaAbs : -deltaAbs;
            verdict = effectiveDelta > 0 ? MetricVerdict.Regressed : MetricVerdict.Improved;
        }
        else
        {
            double effectiveDeltaPct = lowerIsBetter ? deltaPct : -deltaPct;
            if (effectiveDeltaPct > thresholdPercent) verdict = MetricVerdict.Regressed;
            else if (effectiveDeltaPct < -thresholdPercent) verdict = MetricVerdict.Improved;
            else verdict = MetricVerdict.Stable;
        }

        string details = verdict switch
        {
            MetricVerdict.Regressed => $"Regression: changed by {fmtPct:+0.0;-0.0;0.0}% (threshold is {thresholdPercent:0}%)",
            MetricVerdict.Improved => $"Improvement: changed by {fmtPct:+0.0;-0.0;0.0}%",
            MetricVerdict.Stable => $"Within noise margin ({fmtPct:+0.0;-0.0;0.0}%, delta={fmtAbs:+0.00;-0.00;0.00} {unit})",
            _ => "Uncertain"
        };
        if (!percentageDefined)
        {
            string baseDesc = baselineVal < -0.0001 ? $"baseline is negative ({baselineVal:0.00} {unit})" : "baseline is zero";
            details = $"{verdict}: {baseDesc}; percentage undefined; absolute delta={fmtAbs:+0.00;-0.00;0.00} {unit} (noise floor {absoluteNoiseFloor:0.00} {unit})";
        }

        return new MetricComparisonResult
        {
            MetricName = name,
            MetricGroup = group,
            Unit = unit,
            BaselineValue = baselineVal,
            CandidateValue = candidateVal,
            DeltaAbsolute = deltaAbs,
            DeltaPercent = deltaPct,
            DeltaPercentDefined = percentageDefined,
            ThresholdPercent = thresholdPercent,
            AbsoluteNoiseFloor = absoluteNoiseFloor,
            LowerIsBetter = lowerIsBetter,
            Verdict = verdict,
            Details = details
        };
    }
}
