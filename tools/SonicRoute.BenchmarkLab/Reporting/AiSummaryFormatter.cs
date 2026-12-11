using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SonicRoute.BenchmarkLab.Comparison;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Scenarios;

namespace SonicRoute.BenchmarkLab.Reporting;

public sealed class AiSummaryData
{
    public string Kind { get; set; } = "compare"; // compare | run
    public string Status { get; set; } = "PASS";
    public string Baseline { get; set; } = string.Empty;
    public string Candidate { get; set; } = string.Empty;
    public string Profile { get; set; } = string.Empty;
    public List<string> Categories { get; set; } = new();
    public int Rounds { get; set; }
    public DecisionReadiness? DecisionReadiness { get; set; }
    public string CpuModel { get; set; } = string.Empty;
    public int Cores { get; set; }
    public List<string> Regressions { get; set; } = new();
    public List<string> Improvements { get; set; } = new();
    public List<string> StableMetrics { get; set; } = new();
    public List<string> UnsupportedScenarios { get; set; } = new();
    public List<string> Caveats { get; set; } = new();
    public string ReportJson { get; set; } = string.Empty;
    public string ReportHtml { get; set; } = string.Empty;
    public string ReportMarkdown { get; set; } = string.Empty;
    public string SummaryKind { get; set; } = "rule-generated";
    public string ReviewFile { get; set; } = string.Empty;
    public string ReviewContextFile { get; set; } = string.Empty;
    public string FinalizeCommand { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewStatus { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewModel { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewSummary { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CompletedScenarios { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FailedScenarios { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? UnsupportedCount { get; set; }
}

public sealed class CompactReportDigest
{
    public string Schema { get; set; } = "BenchmarkLab.CompactDigest.v1";
    public string Kind { get; set; } = "run"; // compare | run
    public string Directory { get; set; } = string.Empty;
    public string ReportSha256 { get; set; } = string.Empty;
    public string ReviewStatus { get; set; } = "missing";
    public string Status { get; set; } = string.Empty;
    public string Profile { get; set; } = string.Empty;
    public List<string> Categories { get; set; } = new();
    public int Rounds { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsAaControl { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? UsesStoredBaseline { get; set; }

    public bool PartialResult { get; set; }
    public bool SourceFilesUnchanged { get; set; } = true;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Target { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Baseline { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Candidate { get; set; }

    public CompactEnvironmentDigest Environment { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DecisionReadiness? DecisionReadiness { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? RegressionsSummary { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ImprovementsSummary { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Limitations { get; set; }

    public List<CompactScenarioDigest> Scenarios { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactReviewDigest? Review { get; set; }
}

public sealed class CompactEnvironmentDigest
{
    public string MachineName { get; set; } = string.Empty;
    public string OperatingSystem { get; set; } = string.Empty;
    public int OsBuild { get; set; }
    public string CpuModel { get; set; } = string.Empty;
    public int LogicalProcessorCount { get; set; }
    public long TotalPhysicalMemoryMb { get; set; }
}

public sealed class CompactScenarioDigest
{
    public string ScenarioId { get; set; } = string.Empty;
    public string ScenarioName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string Module { get; set; } = string.Empty;
    public string ExecutionState { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Round { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Success { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Unsupported { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Verdict { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorMessage { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Notes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactMetricsDigest? Metrics { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactMetricsDigest? BaselineMetrics { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactMetricsDigest? CandidateMetrics { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactLatencyDigest? Latency { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactLatencyDigest? BaselineLatency { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactLatencyDigest? CandidateLatency { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactStabilityDigest? Stability { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactStabilityDigest? BaselineStability { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactStabilityDigest? CandidateStability { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CompactMetricComparisonDigest>? MetricComparisons { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CompactRunIssueDigest>? RunIssues { get; set; }
}

public sealed class CompactMetricsDigest
{
    public double? DurationSeconds { get; set; }
    public int SampleCount { get; set; }
    public bool MeasurementValid { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MeasurementError { get; set; }

    public bool ProcessExitedDuringMeasurement { get; set; }
    public double? TotalCpuTimeMs { get; set; }
    public double? UserCpuTimeMs { get; set; }
    public double? KernelCpuTimeMs { get; set; }
    public double? CpuTimePerSecondMs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? TotalCpuCycles { get; set; }

    public double? CpuPercentPerCoreMean { get; set; }
    public double? CpuPercentPerCoreP95 { get; set; }
    public double? CpuPercentMachineMean { get; set; }
    public double? PrivateMemoryMeanMb { get; set; }
    public double? PrivateMemoryMaxMb { get; set; }
    public double? PrivateWorkingSetMeanMb { get; set; }
    public double? PrivateWorkingSetMaxMb { get; set; }
    public double? WorkingSetMeanMb { get; set; }
    public double? PeakWorkingSetMb { get; set; }
    public double? WindowMaxWorkingSetMb { get; set; }
    public double? HandlesMean { get; set; }
    public double? ThreadsMean { get; set; }
    public double? GdiMean { get; set; }
    public double? UserObjMean { get; set; }
    public ulong? IoReadBytesTotal { get; set; }
    public ulong? IoWriteBytesTotal { get; set; }
    public double? MonitorSelfCpuTimeMs { get; set; }
    public double? SamplerReadOverheadMeanMs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? StartupLatencyMs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GcTelemetrySummary? GcTelemetry { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactSamplingQualityDigest? SamplingQuality { get; set; }
}

public sealed class CompactSamplingQualityDigest
{
    public bool SuitableForComparison { get; set; }
    public int RequestedIntervalMs { get; set; }
    public double MeanIntervalMs { get; set; }
    public double MaxIntervalMs { get; set; }
    public int DelayedIntervalCount { get; set; }
    public double DelayedTimeFraction { get; set; }
    public double? FirstSampleOffsetMs { get; set; }
    public double? StopSampleOffsetMs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Warnings { get; set; }
}

public sealed class CompactLatencyDigest
{
    public string PrimaryMetricName { get; set; } = string.Empty;
    public List<CompactLatencySeriesDigest> Series { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CompactLatencyStageDigest>? Stages { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? MultiOutputSyncSkewMs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BottleneckSummary { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? UnmeasuredSegments { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Caveats { get; set; }
}

public sealed class CompactLatencySeriesDigest
{
    public string Name { get; set; } = string.Empty;
    public string Stage { get; set; } = string.Empty;
    public LatencyMeasurementMethod Method { get; set; }
    public string ClockDomain { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ClockOffsetMs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ClockUncertaintyMs { get; set; }

    public int ValidSampleCount { get; set; }
    public int DroppedSampleCount { get; set; }
    public double? PacketLossPercent { get; set; }
    public double? P50 { get; set; }
    public double? P90 { get; set; }
    public double? P95 { get; set; }
    public double? P99 { get; set; }
    public double? Mean { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public double? StdDev { get; set; }
    public double? JitterMs { get; set; }
}

public sealed class CompactLatencyStageDigest
{
    public string StageName { get; set; } = string.Empty;
    public LatencyMeasurementMethod Method { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? MedianMs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? P95Ms { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? P99Ms { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? MeanMs { get; set; }
}

public sealed class CompactStabilityDigest
{
    public int TotalOperations { get; set; }
    public int SucceededOperations { get; set; }
    public int FailedOperations { get; set; }
    public int CanceledOperations { get; set; }
    public double? SuccessRatePercent { get; set; }
    public int CrashCount { get; set; }
    public int HangCount { get; set; }
    public int RecoveryAttempts { get; set; }
    public int RecoverySuccesses { get; set; }
    public double? PrivateBytesSlopeMbPerMin { get; set; }
    public double? PrivateBytesSlopeR2 { get; set; }
    public double? HandleSlopePerMin { get; set; }
    public double? ThreadSlopePerMin { get; set; }
    public double? GdiSlopePerMin { get; set; }
    public double? UserObjectSlopePerMin { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ManagedHeapSlopeMbPerMin { get; set; }

    public bool ShortWindowUnreliable { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CleanExitVerified { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LeakedComOwnersAtExit { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LeakedSubscriptionsAtExit { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LeakedMtaCookiesAtExit { get; set; }

    public long? AudioDiscontinuities { get; set; }
    public long? AudioOverflowFrames { get; set; }
    public long? AudioUnderrunCount { get; set; }
    public int TotalTimelineEvents { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CompactStabilityAnomalyDigest>? Anomalies { get; set; }
}

public sealed class CompactStabilityAnomalyDigest
{
    public double ElapsedSeconds { get; set; }
    public string Severity { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class CompactMetricComparisonDigest
{
    public string MetricName { get; set; } = string.Empty;
    public string MetricGroup { get; set; } = string.Empty;
    public string Unit { get; set; } = string.Empty;
    public double BaselineValue { get; set; }
    public double CandidateValue { get; set; }
    public double DeltaAbsolute { get; set; }
    public double DeltaPercent { get; set; }
    public bool DeltaPercentDefined { get; set; }
    public double ThresholdPercent { get; set; }
    public MetricVerdict Verdict { get; set; }
    public string Details { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactRoundEvidenceDigest? RoundEvidence { get; set; }
}

public sealed class CompactRoundEvidenceDigest
{
    public string Method { get; set; } = string.Empty;
    public int BaselineCount { get; set; }
    public int CandidateCount { get; set; }
    public double MeanDifference { get; set; }
    public double StandardError { get; set; }
    public double DegreesOfFreedom { get; set; }
    public double CriticalT { get; set; }
    public double Lower95 { get; set; }
    public double Upper95 { get; set; }
    public double DecisionLimit { get; set; }
}

public sealed class CompactRunIssueDigest
{
    public int Round { get; set; }
    public string Side { get; set; } = string.Empty;
    public string ExecutionState { get; set; } = string.Empty;
    public bool Success { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorMessage { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CompactSamplingQualityDigest? SamplingQuality { get; set; }
}

public sealed class CompactReviewDigest
{
    public string Status { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string GeneratedUtc { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public int FindingsCount { get; set; }
}

public static class AiSummaryFormatter
{
    public static (string Markdown, string Json) Generate(
        SuiteComparisonResult result,
        string outputDir,
        ReviewPublisher.Review? review = null)
    {
        string normalizedDir = TrimTrailingSlash(Path.GetFullPath(outputDir));
        bool anyFailedRun = !result.SourceFilesUnchanged || result.Runs.Any(r => IsHardFailure(r.Result));
        bool allUnsupported = result.Scenarios.Count > 0 && result.Scenarios.All(s => s.Unsupported);

        var summaryData = new AiSummaryData
        {
            Kind = "compare",
            Status = anyFailedRun ? "EXECUTION_ERROR"
                : result.PartialResult ? "PARTIAL"
                : allUnsupported ? "UNSUPPORTED"
                : result.OverallVerdict switch
                {
                    OverallVerdict.Pass => "PASS",
                    OverallVerdict.RegressionDetected => "REGRESSION_DETECTED",
                    _ => "INCONCLUSIVE"
                },
            Baseline = Path.GetFileName(result.BaselineTarget) + (!string.IsNullOrEmpty(result.BaselineVersion) ? $" ({result.BaselineVersion})" : ""),
            Candidate = Path.GetFileName(result.CandidateTarget) + (!string.IsNullOrEmpty(result.CandidateVersion) ? $" ({result.CandidateVersion})" : ""),
            Profile = result.Profile,
            Categories = new List<string>(result.Categories),
            Rounds = result.Rounds,
            DecisionReadiness = result.DecisionReadiness,
            CpuModel = result.Environment.CpuModel,
            Cores = result.Environment.LogicalProcessorCount,
            Regressions = new List<string>(result.RegressionsSummary),
            Improvements = new List<string>(result.ImprovementsSummary),
            UnsupportedScenarios = result.Scenarios.Where(s => s.Unsupported).Select(s => $"{s.ScenarioId}: {s.Notes}").ToList(),
            Caveats = new List<string>(result.Limitations),
            ReportJson = Path.Combine(normalizedDir, "report.json"),
            ReportHtml = Path.Combine(normalizedDir, "report.html"),
            ReportMarkdown = Path.Combine(normalizedDir, "report.md"),
            ReviewFile = Path.Combine(normalizedDir, "ai-review.json"),
            ReviewContextFile = Path.Combine(normalizedDir, "review-context.json"),
            FinalizeCommand = "SonicRoute.BenchmarkLab report --input \"" + normalizedDir + "\" --finalize --json",
            CompletedScenarios = result.Scenarios.Count(s => !s.Unsupported && s.ExecutionState == "Completed"),
            FailedScenarios = result.Runs.Count(r => IsHardFailure(r.Result)),
            UnsupportedCount = result.Scenarios.Count(s => s.Unsupported)
        };

        if (summaryData.DecisionReadiness is { } readiness)
        {
            foreach (string reason in readiness.Reasons)
                summaryData.Caveats.Add("Decision protocol: " + reason);
        }

        summaryData.Caveats = summaryData.Caveats
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        int stableCount = result.Scenarios.SelectMany(s => s.MetricComparisons).Count(mc => mc.Verdict == MetricVerdict.Stable);
        if (stableCount > 0)
            summaryData.StableMetrics.Add($"{stableCount} 项指标（CPU、内存、句柄、延迟等）在预设噪声容限内保持平稳");

        if (review is { Status: "complete" })
        {
            summaryData.SummaryKind = "ai-finalized";
            summaryData.ReviewStatus = review.Status;
            summaryData.ReviewModel = review.Author.Model;
            summaryData.ReviewSummary = review.Summary;
        }

        var sb = new StringBuilder();
        string statusIcon = summaryData.Status switch
        {
            "PASS" => "🟢 PASS (本次未检出超阈值退化)",
            "REGRESSION_DETECTED" => "🔴 REGRESSION (检测到性能/延迟/稳定性退化)",
            "EXECUTION_ERROR" => "🔴 EXECUTION_ERROR (执行失败；查看逐轮证据)",
            "PARTIAL" => "🟠 PARTIAL (任务中断，保留部分测量结果)",
            "UNSUPPORTED" => "⚪ UNSUPPORTED (所选场景当前环境均不支持)",
            _ => "🟡 INCONCLUSIVE (证据不足、负载未确认、波动未收敛或存在不支持场景)"
        };

        sb.AppendLine($"# SonicRoute BenchmarkLab 2.0 对比报告: {statusIcon}");
        sb.AppendLine();
        sb.AppendLine($"- **对比目标**: `{summaryData.Baseline}` → `{summaryData.Candidate}` ({summaryData.Rounds} 轮，{(result.IsAaControl ? "A/A 对照" : result.UsesStoredBaseline ? "历史基线，非交替" : "A/B 交替")})");
        sb.AppendLine($"- **强度与范围**: Profile=`{result.Profile}` | Categories=`{string.Join(", ", result.Categories)}`");
        sb.AppendLine($"- **宿主环境**: {summaryData.CpuModel} ({summaryData.Cores} 逻辑核) | {result.Environment.OperatingSystem}");
        if (summaryData.DecisionReadiness is { } dr)
            sb.AppendLine($"- **推荐决策协议**: {(dr.RecommendedProtocolMet ? "已满足（不证明因果）" : "尚未满足；不得只凭 PASS 宣称最终性能通过")}");
        sb.AppendLine();

        if (summaryData.Regressions.Count > 0)
        {
            sb.AppendLine("## ⚠️ 性能 / 延迟 / 稳定性退化项");
            foreach (var reg in summaryData.Regressions) sb.AppendLine($"- **{reg}**");
            sb.AppendLine();
        }

        if (summaryData.Improvements.Count > 0)
        {
            sb.AppendLine("## ⚡ 显著改善项");
            foreach (var imp in summaryData.Improvements) sb.AppendLine($"- {imp}");
            sb.AppendLine();
        }

        if (summaryData.UnsupportedScenarios.Count > 0)
        {
            sb.AppendLine("## ⚪ 环境不支持场景（非通过）");
            foreach (var u in summaryData.UnsupportedScenarios) sb.AppendLine($"- `{u}`");
            sb.AppendLine();
        }

        sb.AppendLine("## 📊 场景对比明细");
        sb.AppendLine("| 场景 | 类别 | 状态 | CPU ms/s (A → B) | 私有内存 MB (A → B) | 延迟 P50/P95 ms (A → B) | 稳定性成功率 / 泄漏斜率 (A → B) |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
        foreach (var sc in result.Scenarios)
        {
            bool hasBoth = !sc.Unsupported && sc.BaselineSummary.HasProcessCounters && sc.CandidateSummary.HasProcessCounters;
            string cpu = !hasBoth ? "—" : $"{sc.BaselineSummary.CpuTimePerSecondMs:F2} → {sc.CandidateSummary.CpuTimePerSecondMs:F2}";
            string mem = !hasBoth ? "—" : $"{sc.BaselineSummary.PrivateBytes.Mean / 1048576.0:F1} → {sc.CandidateSummary.PrivateBytes.Mean / 1048576.0:F1}";
            string lat = sc.Unsupported ? "—" : FormatComparisonLatencyCell(sc.BaselineLatency, sc.CandidateLatency);
            string stab = sc.Unsupported ? "—" : FormatComparisonStabilityCell(sc.BaselineStability, sc.CandidateStability);
            sb.AppendLine($"| `{EscapeMdCell(sc.ScenarioId)}` | {EscapeMdCell(sc.Category)} | {EscapeMdCell(sc.ExecutionState + "/" + sc.Verdict)} | {EscapeMdCell(cpu)} | {EscapeMdCell(mem)} | {EscapeMdCell(lat)} | {EscapeMdCell(stab)} |");
        }
        sb.AppendLine();

        if (summaryData.Caveats.Count > 0)
        {
            sb.AppendLine("## ℹ️ 测试限制与说明");
            foreach (var c in summaryData.Caveats) sb.AppendLine($"- {c}");
            sb.AppendLine();
        }

        if (review is { Status: "complete" })
            AppendReviewMarkdown(sb, review);

        sb.AppendLine("## 📁 产物路径");
        sb.AppendLine($"- 结构化数据: `file:///{summaryData.ReportJson.Replace('\\', '/')}`");
        sb.AppendLine($"- 离线 HTML 报告: `file:///{summaryData.ReportHtml.Replace('\\', '/')}`");

        string markdown = sb.ToString();
        string json = JsonSerializer.Serialize(summaryData, BenchmarkJson.DefaultOptions);
        return (markdown, json);
    }

    public static (string Markdown, string Json) GenerateSingleRun(
        string target,
        IReadOnlyList<ScenarioResult> evidence,
        SystemEnvironmentInfo env,
        string outputDir,
        ReviewPublisher.Review? review = null,
        string? profile = null,
        int? rounds = null,
        bool partialResult = false,
        bool sourceFilesUnchanged = true)
    {
        string normalizedDir = TrimTrailingSlash(Path.GetFullPath(outputDir));
        int completedCount = evidence.Count(e => e.Success);
        int failedCount = evidence.Count(IsHardFailure);
        int unsupportedCount = evidence.Count(e => e.ExecutionState == ScenarioExecutionState.Unsupported);
        bool allUnsupported = evidence.Count > 0 && unsupportedCount == evidence.Count;
        bool badSampling = evidence.Any(e => e.Success && e.Metrics.SamplingQuality?.SuitableForComparison == false);
        bool anyInconclusive = evidence.Count == 0 || badSampling || env.Calibration?.Consistent == false || env.AudioDevicesUnchanged == false
            || evidence.Any(e => e.ExecutionState is ScenarioExecutionState.EvidenceInsufficient or ScenarioExecutionState.NotRun or ScenarioExecutionState.Unsupported);

        string status = partialResult ? (evidence.Count > 0 ? "PARTIAL_CANCELED" : "CANCELED")
            : (!sourceFilesUnchanged || failedCount > 0) ? "EXECUTION_ERROR"
            : allUnsupported ? "UNSUPPORTED"
            : anyInconclusive ? "INCONCLUSIVE"
            : "MEASURED";

        var caveats = new List<string>();
        if (partialResult) caveats.Add("Run canceled mid-execution; partial evidence preserved.");
        if (!sourceFilesUnchanged) caveats.Add("Target binary or managed payload changed during measurement.");
        if (badSampling) caveats.Add("One or more scenarios had delayed sampling gaps covering >20% of the measurement window.");
        foreach (var e in evidence)
        {
            if (e.Metrics.SamplingQuality?.Warnings is { Count: > 0 } warns)
                foreach (string w in warns) caveats.Add($"[{e.ScenarioId}] {w}");
            if (e.Stability?.ShortWindowUnreliable == true)
                caveats.Add($"[{e.ScenarioId}] Stability slope window is short; trend is directional only, not proven leak.");
        }
        caveats = caveats.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal).ToList();

        var categories = evidence.Select(e => e.Category.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int inferredRounds = rounds ?? (evidence.Count > 0 ? evidence.GroupBy(e => e.ScenarioId).Max(g => g.Count()) : 0);

        var summaryData = new AiSummaryData
        {
            Kind = "run",
            Status = status,
            Candidate = Path.GetFileName(target),
            Profile = profile ?? evidence.FirstOrDefault()?.Profile.ToString() ?? "Standard",
            Categories = categories,
            Rounds = inferredRounds,
            CpuModel = env.CpuModel,
            Cores = env.LogicalProcessorCount,
            UnsupportedScenarios = evidence.Where(e => e.ExecutionState == ScenarioExecutionState.Unsupported)
                .Select(e => $"{e.ScenarioId}: {e.ErrorMessage ?? "Unsupported"}").Distinct().ToList(),
            Caveats = caveats,
            ReportJson = Path.Combine(normalizedDir, "run_evidence.json"),
            ReportHtml = Path.Combine(normalizedDir, "report.html"),
            ReportMarkdown = Path.Combine(normalizedDir, "report.md"),
            ReviewFile = Path.Combine(normalizedDir, "ai-review.json"),
            ReviewContextFile = Path.Combine(normalizedDir, "review-context.json"),
            FinalizeCommand = "SonicRoute.BenchmarkLab report --input \"" + normalizedDir + "\" --finalize --json",
            CompletedScenarios = completedCount,
            FailedScenarios = failedCount,
            UnsupportedCount = unsupportedCount
        };

        if (review is { Status: "complete" })
        {
            summaryData.SummaryKind = "ai-finalized";
            summaryData.ReviewStatus = review.Status;
            summaryData.ReviewModel = review.Author.Model;
            summaryData.ReviewSummary = review.Summary;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# SonicRoute BenchmarkLab 2.0 单目标测试报告 ({status})");
        sb.AppendLine();
        sb.AppendLine($"- **待测目标**: `{target}`");
        sb.AppendLine($"- **强度与范围**: Profile=`{summaryData.Profile}` | Categories=`{string.Join(", ", categories)}` | Rounds={inferredRounds}");
        sb.AppendLine($"- **宿主环境**: {env.CpuModel} ({env.LogicalProcessorCount} 逻辑核) | {env.OperatingSystem}");
        sb.AppendLine($"- **总场景执行次数**: {evidence.Count}（成功 {completedCount} / 失败 {failedCount} / 不支持 {unsupportedCount}）");
        sb.AppendLine();

        sb.AppendLine("## 性能、稳定性与延迟汇总");
        sb.AppendLine("| 场景 | 类别 | 状态 | CPU ms/s | 私有内存 MB | 句柄 | 主要延迟 (P50/P95/方法) | 稳定性成功率 / 泄漏斜率 |");
        sb.AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var r in evidence)
        {
            bool isUnsupported = r.ExecutionState == ScenarioExecutionState.Unsupported;
            var m = r.Metrics;
            var ps = r.Latency?.PrimarySeries;
            string cpu = isUnsupported || !m.HasProcessCounters ? "—" : $"{m.CpuTimePerSecondMs:F2}";
            string mem = isUnsupported || !m.HasProcessCounters ? "—" : $"{m.PrivateBytes.Mean / 1048576.0:F1}";
            string handles = isUnsupported || !m.HasProcessCounters ? "—" : $"{m.HandleCount.Mean:F0}";
            string lat = !isUnsupported && ps is { ValidSampleCount: > 0 } ? $"{ps.P50:F2} / {ps.P95:F2} ms ({ps.Method})" : "—";
            string stab = isUnsupported ? "—" : FormatStabilityValue(r.Stability);
            sb.AppendLine($"| `{EscapeMdCell(r.ScenarioId)}` | {EscapeMdCell(r.Category.ToString())} | {EscapeMdCell(r.ExecutionState.ToString())} | {cpu} | {mem} | {handles} | {EscapeMdCell(lat)} | {EscapeMdCell(stab)} |");
        }
        sb.AppendLine();

        if (caveats.Count > 0)
        {
            sb.AppendLine("## ℹ️ 测试限制与说明");
            foreach (var c in caveats) sb.AppendLine($"- {c}");
            sb.AppendLine();
        }

        if (review is { Status: "complete" })
            AppendReviewMarkdown(sb, review);

        sb.AppendLine("## 📁 产物路径");
        sb.AppendLine($"- 原始证据: `file:///{summaryData.ReportJson.Replace('\\', '/')}`");
        sb.AppendLine($"- 离线 HTML 报告: `file:///{summaryData.ReportHtml.Replace('\\', '/')}`");

        string markdown = sb.ToString();
        string json = JsonSerializer.Serialize(summaryData, BenchmarkJson.DefaultOptions);
        return (markdown, json);
    }

    public static string GenerateSingleRunMarkdown(
        string target,
        IReadOnlyList<ScenarioResult> evidence,
        SystemEnvironmentInfo env,
        string outputDir,
        ReviewPublisher.Review? review = null) =>
        GenerateSingleRun(target, evidence, env, outputDir, review).Markdown;

    public static void AppendReviewMarkdown(StringBuilder sb, ReviewPublisher.Review review)
    {
        sb.AppendLine("## 🤖 AI 分析总结");
        sb.AppendLine($"> 模型: `{review.Author.Model}` | 生成时间: `{review.GeneratedUtc}`");
        sb.AppendLine();
        sb.AppendLine(review.Summary);
        sb.AppendLine();

        if (review.Findings.Count > 0)
        {
            sb.AppendLine("### 关键发现");
            foreach (var f in review.Findings)
            {
                string sev = !string.IsNullOrWhiteSpace(f.Severity) ? $"[{f.Severity.ToUpperInvariant()}] " : "";
                string sc = !string.IsNullOrWhiteSpace(f.ScenarioId) ? $" (`{f.ScenarioId}`)" : "";
                string evRef = !string.IsNullOrWhiteSpace(f.EvidenceRef) ? $" *(证据: `{f.EvidenceRef}`)*" : "";
                sb.AppendLine($"- {sev}**{f.Title}**{sc}: {f.Detail}{evRef}");
            }
            sb.AppendLine();
        }

        if (review.RootCauses is { Count: > 0 })
        {
            sb.AppendLine("### 可能根因");
            foreach (string item in review.RootCauses) sb.AppendLine($"- {item}");
            sb.AppendLine();
        }

        if (review.OptimizationDirections is { Count: > 0 })
        {
            sb.AppendLine("### 优化方向");
            foreach (string item in review.OptimizationDirections) sb.AppendLine($"- {item}");
            sb.AppendLine();
        }

        if (review.RetestSuggestions is { Count: > 0 })
        {
            sb.AppendLine("### 建议复测");
            foreach (string item in review.RetestSuggestions) sb.AppendLine($"- {item}");
            sb.AppendLine();
        }

        if (review.Limitations.Count > 0)
        {
            sb.AppendLine("### 测量限制");
            foreach (string item in review.Limitations) sb.AppendLine($"- {item}");
            sb.AppendLine();
        }

        if (review.Recommendations.Count > 0)
        {
            sb.AppendLine("### 行动建议");
            foreach (string item in review.Recommendations) sb.AppendLine($"- {item}");
            sb.AppendLine();
        }
    }

    public static CompactReportDigest BuildCompactReportDigest(string directory, bool includeReview = true)
    {
        string normalizedDir = TrimTrailingSlash(Path.GetFullPath(directory));
        var inputs = ReviewPublisher.ReadInputsForDigest(normalizedDir);
        var (existingReview, reviewStatus) = includeReview
            ? ReviewPublisher.ReadReviewForDigest(normalizedDir, inputs)
            : (null, "omitted");

        return BuildCompactReportDigest(normalizedDir, inputs, existingReview, reviewStatus);
    }

    internal static CompactReportDigest BuildCompactReportDigest(string normalizedDir, ReviewPublisher.Inputs inputs,
        ReviewPublisher.Review? existingReview, string reviewStatus)
    {
        var digest = new CompactReportDigest
        {
            Directory = normalizedDir,
            ReportSha256 = inputs.Digest,
            ReviewStatus = reviewStatus
        };

        if (existingReview is { Status: "complete" })
        {
            digest.Review = new CompactReviewDigest
            {
                Status = existingReview.Status,
                Model = existingReview.Author.Model,
                GeneratedUtc = existingReview.GeneratedUtc,
                Summary = existingReview.Summary,
                FindingsCount = existingReview.Findings.Count
            };
        }

        if (inputs.Name == "report.json")
        {
            var suite = inputs.ComparisonResult;

            bool anyFailed = !suite.SourceFilesUnchanged || suite.Runs.Any(r => IsHardFailure(r.Result));
            bool allUnsupported = suite.Scenarios.Count > 0 && suite.Scenarios.All(s => s.Unsupported);

            digest.Kind = "compare";
            digest.Status = anyFailed ? "EXECUTION_ERROR"
                : suite.PartialResult ? "PARTIAL"
                : allUnsupported ? "UNSUPPORTED"
                : suite.OverallVerdict switch
                {
                    OverallVerdict.Pass => "PASS",
                    OverallVerdict.RegressionDetected => "REGRESSION_DETECTED",
                    _ => "INCONCLUSIVE"
                };
            digest.Profile = suite.Profile;
            digest.Categories = suite.Categories;
            digest.Rounds = suite.Rounds;
            digest.IsAaControl = suite.IsAaControl;
            digest.UsesStoredBaseline = suite.UsesStoredBaseline;
            digest.PartialResult = suite.PartialResult;
            digest.SourceFilesUnchanged = suite.SourceFilesUnchanged;
            digest.Baseline = FormatTargetLabel(suite.BaselineTarget, suite.BaselineVersion, suite.BaselineSha256);
            digest.Candidate = FormatTargetLabel(suite.CandidateTarget, suite.CandidateVersion, suite.CandidateSha256);
            digest.Environment = BuildCompactEnv(suite.Environment);
            digest.DecisionReadiness = suite.DecisionReadiness;
            digest.RegressionsSummary = suite.RegressionsSummary.Count > 0 ? suite.RegressionsSummary : null;
            digest.ImprovementsSummary = suite.ImprovementsSummary.Count > 0 ? suite.ImprovementsSummary : null;
            var lims = suite.Limitations.Where(l => !string.IsNullOrWhiteSpace(l)).Distinct(StringComparer.Ordinal).ToList();
            digest.Limitations = lims.Count > 0 ? lims : null;

            foreach (var sc in suite.Scenarios)
            {
                var runIssues = suite.Runs
                    .Where(r => string.Equals(r.Result.ScenarioId, sc.ScenarioId, StringComparison.OrdinalIgnoreCase)
                        && (!r.Result.Success || r.Result.Metrics.SamplingQuality?.SuitableForComparison == false))
                    .Select(r => new CompactRunIssueDigest
                    {
                        Round = r.Round,
                        Side = r.Side,
                        ExecutionState = r.Result.ExecutionState.ToString(),
                        Success = r.Result.Success,
                        ErrorMessage = NullIfEmpty(r.Result.ErrorMessage ?? r.Result.Metrics.MeasurementError),
                        SamplingQuality = BuildCompactSamplingQuality(r.Result.Metrics.SamplingQuality)
                    })
                    .ToList();

                digest.Scenarios.Add(new CompactScenarioDigest
                {
                    ScenarioId = sc.ScenarioId,
                    ScenarioName = sc.ScenarioName,
                    Category = sc.Category,
                    Module = sc.Module,
                    ExecutionState = sc.ExecutionState,
                    Unsupported = sc.Unsupported ? true : null,
                    Verdict = sc.Verdict.ToString(),
                    Notes = NullIfEmpty(sc.Notes),
                    BaselineMetrics = sc.Unsupported ? null : BuildCompactMetrics(sc.BaselineSummary),
                    CandidateMetrics = sc.Unsupported ? null : BuildCompactMetrics(sc.CandidateSummary),
                    BaselineLatency = BuildCompactLatency(sc.BaselineLatency),
                    CandidateLatency = BuildCompactLatency(sc.CandidateLatency),
                    BaselineStability = BuildCompactStability(sc.BaselineStability),
                    CandidateStability = BuildCompactStability(sc.CandidateStability),
                    MetricComparisons = sc.MetricComparisons.Count > 0
                        ? sc.MetricComparisons.Select(BuildCompactMetricComparison).ToList()
                        : null,
                    RunIssues = runIssues.Count > 0 ? runIssues : null
                });
            }
        }
        else
        {
            var evidence = inputs.Evidence;
            string target = GetJsonString(inputs.Metadata, "Target") ?? "";
            string profile = GetJsonString(inputs.Metadata, "Profile") ?? evidence.FirstOrDefault()?.Profile.ToString() ?? "Standard";
            int rounds = GetJsonInt(inputs.Metadata, "Rounds") ?? (evidence.Count > 0 ? evidence.GroupBy(e => e.ScenarioId).Max(g => g.Count()) : 0);
            bool partial = GetJsonBool(inputs.Metadata, "PartialResult") ?? false;
            bool unchanged = GetJsonBool(inputs.Metadata, "SourceFilesUnchanged") ?? true;
            var env = inputs.Metadata.HasValue && inputs.Metadata.Value.TryGetProperty("Environment", out var envEl)
                ? envEl.Deserialize<SystemEnvironmentInfo>(BenchmarkJson.DefaultOptions) ?? new()
                : new SystemEnvironmentInfo();

            bool anyHardFail = !unchanged || evidence.Any(IsHardFailure);
            bool allUnsupported = evidence.Count > 0 && evidence.All(e => e.ExecutionState == ScenarioExecutionState.Unsupported);
            bool badSampling = evidence.Any(e => e.Success && e.Metrics.SamplingQuality?.SuitableForComparison == false);
            bool anyInconclusive = evidence.Count == 0 || badSampling || env.Calibration?.Consistent == false || env.AudioDevicesUnchanged == false
            || evidence.Any(e => e.ExecutionState is ScenarioExecutionState.EvidenceInsufficient or ScenarioExecutionState.NotRun or ScenarioExecutionState.Unsupported);

            digest.Kind = "run";
            digest.Status = partial ? (evidence.Count > 0 ? "PARTIAL_CANCELED" : "CANCELED")
                : anyHardFail ? "EXECUTION_ERROR"
                : allUnsupported ? "UNSUPPORTED"
                : anyInconclusive ? "INCONCLUSIVE"
                : "MEASURED";
            digest.Profile = profile;
            digest.Categories = evidence.Select(e => e.Category.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            digest.Rounds = rounds;
            digest.PartialResult = partial;
            digest.SourceFilesUnchanged = unchanged;
            digest.Target = target;
            digest.Environment = BuildCompactEnv(env);

            var perScenarioRound = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in evidence)
            {
                int round = perScenarioRound.TryGetValue(r.ScenarioId, out int prev) ? prev + 1 : 1;
                perScenarioRound[r.ScenarioId] = round;

                digest.Scenarios.Add(new CompactScenarioDigest
                {
                    ScenarioId = r.ScenarioId,
                    ScenarioName = r.ScenarioName,
                    Category = r.Category.ToString(),
                    Module = r.Module.ToString(),
                    ExecutionState = r.ExecutionState.ToString(),
                    Round = round,
                    Success = r.Success,
                    Unsupported = r.ExecutionState == ScenarioExecutionState.Unsupported ? true : null,
                    ErrorMessage = NullIfEmpty(r.ErrorMessage ?? r.Metrics.MeasurementError),
                    Metrics = r.ExecutionState == ScenarioExecutionState.Unsupported ? null : BuildCompactMetrics(r.Metrics),
                    Latency = BuildCompactLatency(r.Latency),
                    Stability = BuildCompactStability(r.Stability)
                });
            }
        }

        return digest;
    }

    public static string FormatCompactDigestText(CompactReportDigest digest)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"BenchmarkLab Compact Digest ({digest.Kind.ToUpperInvariant()}) — Status: {digest.Status}");
        sb.AppendLine($"Directory:    {digest.Directory}");
        sb.AppendLine($"ReportSha256: {digest.ReportSha256} | Review: {digest.ReviewStatus}");
        sb.AppendLine($"Profile:      {digest.Profile} | Categories: [{string.Join(", ", digest.Categories)}] | Rounds: {digest.Rounds}");
        if (string.Equals(digest.Kind, "compare", StringComparison.OrdinalIgnoreCase))
            sb.AppendLine($"Comparison:   {digest.Baseline} -> {digest.Candidate}");
        else
            sb.AppendLine($"Target:       {(string.IsNullOrEmpty(digest.Target) ? "(host / probe — no target executable)" : digest.Target)}");
        sb.AppendLine($"Host:         {digest.Environment.CpuModel} ({digest.Environment.LogicalProcessorCount} cores) | {digest.Environment.OperatingSystem}");

        if (digest.RegressionsSummary is { Count: > 0 })
        {
            sb.AppendLine("Regressions:");
            foreach (string r in digest.RegressionsSummary) sb.AppendLine("  - " + r);
        }
        if (digest.ImprovementsSummary is { Count: > 0 })
        {
            sb.AppendLine("Improvements:");
            foreach (string i in digest.ImprovementsSummary) sb.AppendLine("  - " + i);
        }

        sb.AppendLine($"Scenarios ({digest.Scenarios.Count}):");
        foreach (var sc in digest.Scenarios)
        {
            string roundSuffix = sc.Round.HasValue ? $" r{sc.Round}" : "";
            string verdictText = !string.IsNullOrEmpty(sc.Verdict) ? $"/{sc.Verdict}" : "";
            string err = !string.IsNullOrEmpty(sc.ErrorMessage) ? $" err=\"{sc.ErrorMessage}\"" : "";
            if (digest.Kind == "compare" && sc.BaselineMetrics != null && sc.CandidateMetrics != null)
            {
                sb.AppendLine($"  - {sc.ScenarioId} [{sc.Category}] {sc.ExecutionState}{verdictText}: CPU {sc.BaselineMetrics.CpuTimePerSecondMs:F2}->{sc.CandidateMetrics.CpuTimePerSecondMs:F2} ms/s, Mem {sc.BaselineMetrics.PrivateMemoryMeanMb:F1}->{sc.CandidateMetrics.PrivateMemoryMeanMb:F1} MB{err}");
            }
            else if (sc.Metrics != null)
            {
                sb.AppendLine($"  - {sc.ScenarioId}{roundSuffix} [{sc.Category}] {sc.ExecutionState}: CPU {sc.Metrics.CpuTimePerSecondMs:F2} ms/s, Mem {sc.Metrics.PrivateMemoryMeanMb:F1} MB, Handles {sc.Metrics.HandlesMean:F0}{err}");
            }
            else
            {
                sb.AppendLine($"  - {sc.ScenarioId}{roundSuffix} [{sc.Category}] {sc.ExecutionState}{verdictText}{err}");
            }
        }
        return sb.ToString().TrimEnd();
    }

    public static void SaveFiles(SuiteComparisonResult result, string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        var (md, json) = Generate(result, outputDir);
        string mdPath = Path.Combine(outputDir, "ai-summary.md");
        string reportMdPath = Path.Combine(outputDir, "report.md");
        string jsonPath = Path.Combine(outputDir, "ai-summary.json");
        WriteAtomic(mdPath, md);
        WriteAtomic(reportMdPath, md);
        WriteAtomic(jsonPath, json);
        result.AiSummaryMdPath = mdPath;
    }

    private static CompactEnvironmentDigest BuildCompactEnv(SystemEnvironmentInfo env) => new()
    {
        MachineName = env.MachineName,
        OperatingSystem = env.OperatingSystem,
        OsBuild = env.OsBuild,
        CpuModel = env.CpuModel,
        LogicalProcessorCount = env.LogicalProcessorCount,
        TotalPhysicalMemoryMb = env.TotalPhysicalMemoryMb
    };

    private static CompactMetricsDigest? BuildCompactMetrics(ProcessMetricSummary m) => !m.HasProcessCounters
        ? (m.SampleCount > 0 && m.HasCpuTime ? new CompactMetricsDigest
        {
            DurationSeconds = m.DurationSeconds > 0 ? Round3(m.DurationSeconds) : null,
            SampleCount = m.SampleCount, MeasurementValid = m.MeasurementValid, MeasurementError = m.MeasurementError,
            ProcessExitedDuringMeasurement = m.ProcessExitedDuringMeasurement,
            TotalCpuTimeMs = Round3(m.TotalCpuTimeMs),
            CpuTimePerSecondMs = m.DurationSeconds > 0 ? Round3(m.CpuTimePerSecondMs) : null
        } : null)
        : new()
    {
        DurationSeconds = Round3(m.DurationSeconds),
        SampleCount = m.SampleCount,
        MeasurementValid = m.MeasurementValid,
        MeasurementError = NullIfEmpty(m.MeasurementError),
        ProcessExitedDuringMeasurement = m.ProcessExitedDuringMeasurement,
        TotalCpuTimeMs = Round3(m.TotalCpuTimeMs),
        UserCpuTimeMs = Round3(m.UserCpuTimeMs),
        KernelCpuTimeMs = Round3(m.KernelCpuTimeMs),
        CpuTimePerSecondMs = Round3(m.CpuTimePerSecondMs),
        TotalCpuCycles = m.TotalCpuCycles,
        CpuPercentPerCoreMean = Round2(m.CpuPercentPerCore.Mean),
        CpuPercentPerCoreP95 = Round2(m.CpuPercentPerCore.P95),
        CpuPercentMachineMean = Round3(m.CpuPercentMachine.Mean),
        PrivateMemoryMeanMb = Round2(m.PrivateBytes.Mean / 1048576.0),
        PrivateMemoryMaxMb = Round2(m.PrivateBytes.Max / 1048576.0),
        PrivateWorkingSetMeanMb = m.PrivateWorkingSetBytes is { Count: > 0 } pws ? Round2(pws.Mean / 1048576.0) : null,
        PrivateWorkingSetMaxMb = m.PrivateWorkingSetBytes is { Count: > 0 } pwsMax ? Round2(pwsMax.Max / 1048576.0) : null,
        WorkingSetMeanMb = Round2(m.WorkingSetBytes.Mean / 1048576.0),
        PeakWorkingSetMb = Round2(m.PeakWorkingSetBytes / 1048576.0),
        WindowMaxWorkingSetMb = Round2(m.WindowMaxWorkingSetBytes / 1048576.0),
        HandlesMean = Round1(m.HandleCount.Mean),
        ThreadsMean = Round1(m.ThreadCount.Mean),
        GdiMean = m.GdiObjectCount.Count > 0 ? Round1(m.GdiObjectCount.Mean) : null,
        UserObjMean = m.UserObjectCount.Count > 0 ? Round1(m.UserObjectCount.Mean) : null,
        IoReadBytesTotal = m.IoReadBytesTotal,
        IoWriteBytesTotal = m.IoWriteBytesTotal,
        MonitorSelfCpuTimeMs = m.MonitorSelfCpuTimeMs is double self ? Round3(self) : null,
        SamplerReadOverheadMeanMs = Round3(m.SamplerReadOverheadMeanMs),
        StartupLatencyMs = m.StartupLatencyMs.HasValue ? Round2(m.StartupLatencyMs.Value) : null,
        GcTelemetry = m.GcTelemetry is { Available: true } ? m.GcTelemetry : null,
        SamplingQuality = BuildCompactSamplingQuality(m.SamplingQuality)
    };

    private static CompactSamplingQualityDigest? BuildCompactSamplingQuality(SamplingQuality? q)
    {
        if (q == null) return null;
        return new CompactSamplingQualityDigest
        {
            SuitableForComparison = q.SuitableForComparison,
            RequestedIntervalMs = q.RequestedIntervalMs,
            MeanIntervalMs = Round2(q.IntervalsMs.Mean),
            MaxIntervalMs = Round2(q.IntervalsMs.Max),
            DelayedIntervalCount = q.DelayedIntervalCount,
            DelayedTimeFraction = Round4(q.DelayedTimeFraction),
            FirstSampleOffsetMs = q.FirstSampleOffsetMs is double start ? Round2(start) : null,
            StopSampleOffsetMs = q.StopSampleOffsetMs is double stop ? Round2(stop) : null,
            Warnings = q.Warnings.Count > 0 ? q.Warnings : null
        };
    }

    private static CompactLatencyDigest? BuildCompactLatency(LatencyReport? l)
    {
        if (l == null) return null;
        return new CompactLatencyDigest
        {
            PrimaryMetricName = l.PrimaryMetricName,
            Series = l.Series.Select(s => new CompactLatencySeriesDigest
            {
                Name = s.Name,
                Stage = s.Stage,
                Method = s.Method,
                ClockDomain = s.ClockDomain,
                ClockOffsetMs = s.ClockOffsetMs.HasValue ? Round3(s.ClockOffsetMs.Value) : null,
                ClockUncertaintyMs = s.ClockUncertaintyMs.HasValue ? Round3(s.ClockUncertaintyMs.Value) : null,
                ValidSampleCount = s.ValidSampleCount,
                DroppedSampleCount = s.DroppedSampleCount,
                PacketLossPercent = s.ValidSampleCount + s.DroppedSampleCount > 0 ? Round2(s.PacketLossPercent) : null,
                P50 = s.ValidSampleCount > 0 ? Round3(s.P50) : null,
                P90 = s.ValidSampleCount > 0 ? Round3(s.P90) : null,
                P95 = s.ValidSampleCount > 0 ? Round3(s.P95) : null,
                P99 = s.ValidSampleCount > 0 ? Round3(s.P99) : null,
                Mean = s.ValidSampleCount > 0 ? Round3(s.Mean) : null,
                Min = s.ValidSampleCount > 0 ? Round3(s.Min) : null,
                Max = s.ValidSampleCount > 0 ? Round3(s.Max) : null,
                StdDev = s.ValidSampleCount > 1 ? Round3(s.StdDev) : null,
                JitterMs = s.JitterAvailable ? Round3(s.JitterMs) : null
            }).ToList(),
            Stages = l.Stages.Count > 0
                ? l.Stages.Select(st => new CompactLatencyStageDigest
                {
                    StageName = st.StageName,
                    Method = st.Method,
                    MedianMs = st.MedianMs.HasValue ? Round3(st.MedianMs.Value) : null,
                    P95Ms = st.P95Ms.HasValue ? Round3(st.P95Ms.Value) : null,
                    P99Ms = st.P99Ms.HasValue ? Round3(st.P99Ms.Value) : null,
                    MeanMs = st.MeanMs.HasValue ? Round3(st.MeanMs.Value) : null
                }).ToList()
                : null,
            MultiOutputSyncSkewMs = l.MultiOutputSyncSkewMs.HasValue ? Round3(l.MultiOutputSyncSkewMs.Value) : null,
            BottleneckSummary = NullIfEmpty(l.BottleneckSummary),
            UnmeasuredSegments = l.UnmeasuredSegments.Count > 0 ? l.UnmeasuredSegments : null,
            Caveats = l.Caveats.Count > 0 ? l.Caveats : null
        };
    }

    private static CompactStabilityDigest? BuildCompactStability(StabilityReport? s)
    {
        if (s == null) return null;
        var anomalies = s.Timeline
            .Where(ev => !string.Equals(ev.Severity, "Info", StringComparison.OrdinalIgnoreCase))
            .Take(20)
            .Select(ev => new CompactStabilityAnomalyDigest
            {
                ElapsedSeconds = Round2(ev.ElapsedSeconds),
                Severity = ev.Severity,
                Kind = ev.Kind,
                Message = ev.Message
            })
            .ToList();

        return new CompactStabilityDigest
        {
            TotalOperations = s.TotalOperations,
            SucceededOperations = s.SucceededOperations,
            FailedOperations = s.FailedOperations,
            CanceledOperations = s.CanceledOperations,
            SuccessRatePercent = s.TotalOperations > 0 ? Round2(s.SuccessRatePercent) : null,
            CrashCount = s.CrashCount,
            HangCount = s.HangCount,
            RecoveryAttempts = s.RecoveryAttempts,
            RecoverySuccesses = s.RecoverySuccesses,
            PrivateBytesSlopeMbPerMin = s.ShortWindowUnreliable ? null : Round4(s.PrivateBytesSlopeMbPerMin),
            PrivateBytesSlopeR2 = s.ShortWindowUnreliable || s.PrivateBytesSlopeR2 == null ? null : Round4(s.PrivateBytesSlopeR2.Value),
            HandleSlopePerMin = s.ShortWindowUnreliable ? null : Round3(s.HandleSlopePerMin),
            ThreadSlopePerMin = s.ShortWindowUnreliable ? null : Round3(s.ThreadSlopePerMin),
            GdiSlopePerMin = s.ShortWindowUnreliable || s.GdiSlopePerMin == null ? null : Round3(s.GdiSlopePerMin.Value),
            UserObjectSlopePerMin = s.ShortWindowUnreliable || s.UserObjectSlopePerMin == null ? null : Round3(s.UserObjectSlopePerMin.Value),
            ManagedHeapSlopeMbPerMin = s.ManagedHeapSlopeMbPerMin.HasValue ? Round4(s.ManagedHeapSlopeMbPerMin.Value) : null,
            ShortWindowUnreliable = s.ShortWindowUnreliable,
            CleanExitVerified = s.CleanExitVerified,
            LeakedComOwnersAtExit = s.LeakedComOwnersAtExit,
            LeakedSubscriptionsAtExit = s.LeakedSubscriptionsAtExit,
            LeakedMtaCookiesAtExit = s.LeakedMtaCookiesAtExit,
            AudioDiscontinuities = s.AudioCountersObserved ? s.AudioDiscontinuities : null,
            AudioOverflowFrames = s.AudioCountersObserved ? s.AudioOverflowFrames : null,
            AudioUnderrunCount = s.AudioCountersObserved ? s.AudioUnderrunCount : null,
            TotalTimelineEvents = s.Timeline.Count,
            Anomalies = anomalies.Count > 0 ? anomalies : null
        };
    }

    private static CompactMetricComparisonDigest BuildCompactMetricComparison(MetricComparisonResult m) => new()
    {
        MetricName = m.MetricName,
        MetricGroup = m.MetricGroup,
        Unit = m.Unit,
        BaselineValue = Round4(m.BaselineValue),
        CandidateValue = Round4(m.CandidateValue),
        DeltaAbsolute = Round4(m.DeltaAbsolute),
        DeltaPercent = Round3(m.DeltaPercent),
        DeltaPercentDefined = m.DeltaPercentDefined,
        ThresholdPercent = m.ThresholdPercent,
        Verdict = m.Verdict,
        Details = m.Details,
        RoundEvidence = m.RoundEvidence == null ? null : new CompactRoundEvidenceDigest
        {
            Method = m.RoundEvidence.Method,
            BaselineCount = m.RoundEvidence.BaselineCount,
            CandidateCount = m.RoundEvidence.CandidateCount,
            MeanDifference = Round4(m.RoundEvidence.MeanDifference),
            StandardError = Round4(m.RoundEvidence.StandardError),
            DegreesOfFreedom = Round2(m.RoundEvidence.DegreesOfFreedom),
            CriticalT = Round3(m.RoundEvidence.CriticalT),
            Lower95 = Round4(m.RoundEvidence.Lower95),
            Upper95 = Round4(m.RoundEvidence.Upper95),
            DecisionLimit = Round4(m.RoundEvidence.DecisionLimit)
        }
    };

    private static string FormatComparisonLatencyCell(LatencyReport? bLatReport, LatencyReport? cLatReport)
    {
        var bLat = bLatReport?.PrimarySeries;
        var cLat = cLatReport?.PrimarySeries;
        bool hasB = bLat is { ValidSampleCount: > 0 };
        bool hasC = cLat is { ValidSampleCount: > 0 };
        if (!hasB && !hasC) return "—";
        string bPart = hasB ? $"{bLat!.P50:F2}/{bLat.P95:F2}" : "—";
        string cPart = hasC ? $"{cLat!.P50:F2}/{cLat.P95:F2}" : "—";
        var method = hasC ? cLat!.Method : bLat!.Method;
        return $"{bPart} → {cPart} ({method})";
    }

    private static string FormatComparisonStabilityCell(StabilityReport? bStab, StabilityReport? cStab)
    {
        if (bStab == null && cStab == null) return "—";
        string bPart = FormatStabilityValue(bStab);
        string cPart = FormatStabilityValue(cStab);
        return $"{bPart} → {cPart}";
    }

    private static string FormatStabilityValue(StabilityReport? s)
    {
        if (s == null) return "—";
        string slope = s.ShortWindowUnreliable ? "—" : $"{s.PrivateBytesSlopeMbPerMin:+0.00;-0.00;0.00} MB/min";
        if (s.TotalOperations > 0)
            return $"{s.SuccessRatePercent:F1}% / {slope}";
        return s.PrivateBytesSlopeR2 == null || s.ShortWindowUnreliable ? slope : $"{slope} (R²={s.PrivateBytesSlopeR2:F2})";
    }

    private static string FormatTargetLabel(string target, string version, string sha)
    {
        string name = string.IsNullOrWhiteSpace(target) ? "Unknown" : Path.GetFileName(target);
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(version)) parts.Add("v" + version);
        if (!string.IsNullOrWhiteSpace(sha)) parts.Add(sha.Length > 12 ? sha[..12] : sha);
        return parts.Count > 0 ? $"{name} ({string.Join(", ", parts)})" : name;
    }

    private static string EscapeMdCell(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Replace("|", "/").Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
    }

    private static string TrimTrailingSlash(string path) =>
        path.Length > 3 ? path.TrimEnd('\\', '/') : path;

    private static bool IsHardFailure(ScenarioResult r) =>
        !r.Success
        && r.ExecutionState is not (ScenarioExecutionState.Unsupported
            or ScenarioExecutionState.EvidenceInsufficient
            or ScenarioExecutionState.NotRun);

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
    private static double Round1(double v) => double.IsFinite(v) ? Math.Round(v, 1) : 0;
    private static double Round2(double v) => double.IsFinite(v) ? Math.Round(v, 2) : 0;
    private static double Round3(double v) => double.IsFinite(v) ? Math.Round(v, 3) : 0;
    private static double Round4(double v) => double.IsFinite(v) ? Math.Round(v, 4) : 0;

    private static string? GetJsonString(JsonElement? el, string prop) =>
        el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int? GetJsonInt(JsonElement? el, string prop) =>
        el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)
            ? n
            : null;

    private static bool? GetJsonBool(JsonElement? el, string prop) =>
        el.HasValue && el.Value.ValueKind == JsonValueKind.Object && el.Value.TryGetProperty(prop, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
            ? v.GetBoolean()
            : null;

    private static void WriteAtomic(string path, string content)
    {
        string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(false));
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }
}
