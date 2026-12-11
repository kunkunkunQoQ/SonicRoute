using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Comparison;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Scenarios;

namespace SonicRoute.BenchmarkLab.Reporting;

/// <summary>
/// Exports an allowlisted summary, not a copy of the local report or its review.
/// Only built-in labels, canonical states and selected numeric measurements can cross this boundary.
/// </summary>
internal static class ShareReportWriter
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly string[] Names = ["share-report.json", "share-report.md", "share-report.html"];
    private const string PrivacyNote = "Hardware and account details, paths, precise timestamps, binary hashes and free-text notes/reviews are omitted. This summary is not baseline evidence.";

    private static readonly string[] SafeLatencyLabels =
    [
        "Launch to RulePipe Ready", "Launch to WaitForInputIdle", "Launch to NativeControl Ready", "Launch to Tray Registered",
        "NativeControl Status IPC RTT", "Host window WM_NULL RTT",
        "MainWindow Activate to Visible HWND", "MainWindow First Open to Visible HWND", "MainWindow Warm Reopen to Visible HWND",
        "QuickPanel Control IPC Dispatch RTT", "QuickPanel First Open to Visible HWND", "QuickPanel Warm Reopen to Visible HWND",
        "OSD Control IPC Dispatch RTT",
        "Volume Control End-to-End Effective", "Volume request to first confirmed session readback",
        "Volume Audio-Plane Effective Latency", "Mute/Unmute Session Effective Latency", "Mute/Unmute Audio-Plane Effective Latency",
        "Coalesced Volume Queue + Flush", "Coalesced Volume Burst (15x Queue + Flush)",
        "Per-App Audio Route Switch + Verify", "Native Route Switch Audio-Plane Arrival",
        "Worker volume readback RTT", "Automation Rule Command Execution",
        "Audio Device Enumeration (render)", "Audio Session Enumeration (apps)",
        "Source to forwarded sink WASAPI onset", "Source Submit to Source Mix Loopback",
        "Source Submit to Forwarded Sink Loopback (Single)", "Forwarding Startup to First Audio",
        "Single-Output Loopback Latency Estimate", "Digital Loopback Estimate (Single Sink)",
        "Paired Digital Onsets (Single Sink)", "Stage1To2", "Stage1To8", "PairedDigitalOnsets", "StartupToFirstAudio",
        "Reference Direct Render->Loopback (Origin)", "Reference Direct Render->Loopback (Sink 1)", "Reference Direct Render->Loopback (Sink 2)", "ReferenceChain",
        "Route start to first capture callback", "Route creation to first capture callback",
        "Dispatch callback P99 (rolling product window)",
        "Capture Activation -> First PCM Packet", "PCM Capture -> Sink Queue Dispatch (P99)",
        "Multi-Output Loopback Onset Skew", "Multi-Output Signed Sync Skew (Sink 2 - Sink 1)", "Multi-Output Absolute Sync Skew (|Sink 2 - Sink 1|)",
        "SyncSkew", "SyncSkewSigned", "MultiSink1", "MultiSink2", "MultiSink3",
        "Forwarding Setup Control RTT", "ADB Shell RTT (USB)", "ADB Shell RTT (WiFi)", "AdbTransport",
        "Wi-Fi ICMP Network RTT", "TCP Reconnect Handshake (Loopback)",
        "960B Audio-Packet Stream RTT (Loopback)", "Warm Startup to IPC Ready", "Per-Sample Win32 Read Duration",
        "Startup", "StartupProxy", "ControlIPC", "UIThread", "UIWindow", "UIControl", "VolumeE2E", "VolumeAudio", "MuteAudio",
        "VolumeCoalesced", "Routing", "RoutingAudio", "Probe", "Automation", "Enumeration", "ControlSetup", "NetworkRTT",
        "TcpReconnect", "StreamPayloadRTT", "Sampler", "First Launch to RulePipe Ready", "Repeated Launch to RulePipe Ready",
        "Repeated Startup to Input Idle (OS proxy)",
        "960B Byte-Verified Payload RTT (Loopback)", "RuleCommand to Flushed History (Absent Application)"
    ];
    private static readonly string[] SafeMetricLabels =
    [
        "Total CPU Time", "CPU Cycles", "Private Memory", "Private Working Set", "Peak Working Set", "Window Max Working Set",
        "Handle Count", "Thread Count", "Input-idle Proxy Latency", "Operation Success Rate", "Private Memory Slope"
    ];

    private sealed record SharedReport(
        string Schema, string SourceReportSha256, string Kind, string Status, string Profile,
        int Rounds, bool PartialResult, bool SourceFilesUnchanged, bool? IsAaControl, bool? UsesStoredBaseline,
        string[] Categories, object? DecisionReadiness, SharedScenario[] Scenarios);
    private sealed record SharedScenario(
        string ScenarioId, string ScenarioName, string Category, string Module, int? Round,
        string ExecutionState, bool? Success, bool? Unsupported, string? Verdict,
        object? Metrics, object? BaselineMetrics, object? CandidateMetrics,
        object? Latency, object? BaselineLatency, object? CandidateLatency,
        object? Stability, object? BaselineStability, object? CandidateStability,
        object[]? MetricComparisons, object[]? RunIssues, Indicators Core);
    private sealed record Indicators(string CpuMs, string PrivateMemoryMb, string LatencyP50Ms, string Evidence, string StageTiming);

    internal static void Write(string source, string? outputDirectory, bool json)
    {
        CompactReportDigest digest;
        try
        {
            digest = AiSummaryFormatter.BuildCompactReportDigest(source, includeReview: false);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or JsonException or UnauthorizedAccessException)
        {
            // Unlike local report errors, share-mode diagnostics may be copied with its public output.
            throw new ArgumentException("Cannot read source evidence for the shared report. Inspect the original with local report summary.");
        }

        var shared = Project(digest);
        string reportJson = JsonSerializer.Serialize(shared, BenchmarkJson.DefaultOptions) + "\n";
        if (outputDirectory is null)
        {
            Console.Write(json ? reportJson : Markdown(shared, null));
            return;
        }

        if (!CapabilityDetector.IsSafeLocalTargetPath(outputDirectory))
            throw new ArgumentException("Use a safe, local directory for the shared report.");
        string directory = Path.GetFullPath(outputDirectory);
        try
        {
            ReviewPublisher.RejectLinks(directory);
            if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
                throw new ArgumentException("Use a fresh destination for the shared report; existing files are not overwritten.");
            Directory.CreateDirectory(directory);
            ReviewPublisher.RejectLinks(directory);
            WriteNew(directory, Names[0], reportJson);
            WriteNew(directory, Names[1], Markdown(shared, reportJson));
            WriteNew(directory, Names[2], Html(shared, reportJson));
        }
        catch (ArgumentException) { throw new ArgumentException("Use a fresh, unlinked local directory for the shared report; existing files are not overwritten."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ArgumentException("Cannot write the shared report. Check permissions and use a fresh local directory.");
        }

        string shareHash = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(reportJson))).ToLowerInvariant();
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                shared.Schema, shared.SourceReportSha256, ShareJsonSha256 = shareHash, Files = Names
            }, BenchmarkJson.DefaultOptions));
        else
            Console.WriteLine("Shared report written: " + string.Join(", ", Names));
    }

    private static void WriteNew(string directory, string name, string content)
    {
        string path = Path.Combine(directory, name);
        ReviewPublisher.RejectLinks(path);
        // Use CreateNew even after checking the directory; never overwrite evidence or another export.
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream, Utf8);
        writer.Write(content);
    }

    private static SharedReport Project(CompactReportDigest d)
    {
        var scenarioAliases = new Aliases("scenario");
        return new(
            "BenchmarkLab.ShareReport.v1", d.ReportSha256, d.Kind == "compare" ? "compare" : "run",
            Known(d.Scenarios.Count == 0 && d.Status is "MEASURED" or "PASS" ? "INCONCLUSIVE" : d.Status, "MEASURED", "PASS", "REGRESSION_DETECTED", "INCONCLUSIVE",
                "UNSUPPORTED", "EXECUTION_ERROR", "PARTIAL", "PARTIAL_CANCELED", "CANCELED"),
            EnumLabel<TestProfile>(d.Profile), d.Rounds, d.PartialResult, d.SourceFilesUnchanged,
            d.IsAaControl, d.UsesStoredBaseline, d.Categories.Select(EnumLabel<TestCategory>).Distinct().ToArray(),
            d.DecisionReadiness is { } r ? new { r.RecommendedProtocolMet, r.MinimumRounds, r.ShortestWindowSeconds } : null,
            d.Scenarios.Select(s => ProjectScenario(s, scenarioAliases)).ToArray());
    }

    private static SharedScenario ProjectScenario(CompactScenarioDigest s, Aliases scenarioAliases)
    {
        // Never return the raw scenario name or ID, even if its other fields look valid.
        var builtIn = ScenarioRegistry.GetById(s.ScenarioId ?? "");
        string id = builtIn?.Id ?? scenarioAliases.Label(s.ScenarioId);
        var latencyLabels = new Aliases("series", SafeLatencyLabels);
        var stageLabels = new Aliases("stage", SafeLatencyLabels);
        var metricLabels = new Aliases("metric", SafeMetricLabels);
        return new(id, builtIn?.Name ?? id, EnumLabel<TestCategory>(s.Category), EnumLabel<BenchmarkModule>(s.Module),
            s.Round, EnumLabel<ScenarioExecutionState>(s.ExecutionState), s.Success, s.Unsupported,
            s.Verdict == null ? null : EnumLabel<OverallVerdict>(s.Verdict),
            Metrics(s.Metrics), Metrics(s.BaselineMetrics), Metrics(s.CandidateMetrics),
            Latency(s.Latency, latencyLabels, stageLabels), Latency(s.BaselineLatency, latencyLabels, stageLabels),
            Latency(s.CandidateLatency, latencyLabels, stageLabels), Stability(s.Stability), Stability(s.BaselineStability),
            Stability(s.CandidateStability), s.MetricComparisons?.Select(m => Comparison(m, metricLabels)).ToArray(),
            s.RunIssues?.Select(r => (object)new
            {
                r.Round, Side = Known(r.Side, "Baseline", "Candidate"), ExecutionState = EnumLabel<ScenarioExecutionState>(r.ExecutionState),
                r.Success, SamplingQuality = Sampling(r.SamplingQuality)
            }).ToArray(), CoreIndicators(s, stageLabels));
    }

    private static Indicators CoreIndicators(CompactScenarioDigest s, Aliases stageLabels)
    {
        static string Value(double? value)
            => value is double n && double.IsFinite(n) ? n.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) : "—";
        static double? Measured(CompactMetricsDigest? m, Func<CompactMetricsDigest, double?> get)
            => m is { MeasurementValid: true, SampleCount: > 0 } ? get(m) : null;
        static string Pair(string? a, string? b)
            => (a ?? "—") + " → " + (b ?? "—");
        static string? LatencyP50(CompactLatencyDigest? l)
        {
            var t = l?.Series.FirstOrDefault(s => s.Name == l.PrimaryMetricName && s.ValidSampleCount > 0);
            if (t == null || t.Method == LatencyMeasurementMethod.Unmeasured || t.P50 is not double p50 || !double.IsFinite(p50)) return null;
            string margin = t.ClockUncertaintyMs is double u && double.IsFinite(u) && u >= 0 ? " ± " + Value(u) : "";
            return Value(t.P50) + margin + " (" + EnumLabel(t.Method) + ")";
        }

        bool compared = s.Verdict != null;
        string Cpu(CompactMetricsDigest? m) => Value(Measured(m, x => x.TotalCpuTimeMs));
        string Memory(CompactMetricsDigest? m) => Value(Measured(m, x => x.PrivateMemoryMeanMb));
        var currentMetrics = compared ? s.CandidateMetrics : s.Metrics;
        var currentLatency = compared ? s.CandidateLatency : s.Latency;
        var currentStability = compared ? s.CandidateStability : s.Stability;
        var flags = new List<string>();
        if (currentMetrics?.SamplingQuality?.SuitableForComparison == false) flags.Add("sampling unsuitable");
        if (currentMetrics?.MeasurementValid == false) flags.Add("invalid measurement");
        if (currentStability is { CrashCount: > 0 } c) flags.Add(c.CrashCount + " crash(es)");
        if (currentStability is { HangCount: > 0 } h) flags.Add(h.HangCount + " hang(s)");
        if (currentStability is { FailedOperations: > 0 } f) flags.Add(f.FailedOperations + " failed operation(s)");
        var stage = currentLatency?.Stages?.Where(t => t.MedianMs is double v && double.IsFinite(v)
            && t.Method != LatencyMeasurementMethod.Unmeasured).OrderByDescending(t => t.MedianMs).FirstOrDefault();
        // The largest reported median is descriptive; stages may overlap or use different clocks.
        string stageNote = stage == null ? "—" : stageLabels.Label(stage.StageName) + ": "
            + Value(stage.MedianMs) + " ms (" + EnumLabel(stage.Method) + ")";
        return new(
            compared ? Pair(Cpu(s.BaselineMetrics), Cpu(currentMetrics)) : Cpu(currentMetrics),
            compared ? Pair(Memory(s.BaselineMetrics), Memory(currentMetrics)) : Memory(currentMetrics),
            compared ? Pair(LatencyP50(s.BaselineLatency), LatencyP50(currentLatency)) : LatencyP50(currentLatency) ?? "—",
            flags.Count == 0 ? "—" : string.Join("; ", flags), stageNote);
    }

    private static object? Metrics(CompactMetricsDigest? m) => m == null ? null : m is not { MeasurementValid: true, SampleCount: > 0 }
        ? new { m.DurationSeconds, m.SampleCount, m.MeasurementValid, m.ProcessExitedDuringMeasurement, SamplingQuality = Sampling(m.SamplingQuality) }
        : new
    {
        m.DurationSeconds, m.SampleCount, m.MeasurementValid, m.ProcessExitedDuringMeasurement,
        m.TotalCpuTimeMs, m.UserCpuTimeMs, m.KernelCpuTimeMs, m.CpuTimePerSecondMs, m.TotalCpuCycles,
        m.CpuPercentPerCoreMean, m.CpuPercentPerCoreP95, m.CpuPercentMachineMean, m.PrivateMemoryMeanMb, m.PrivateMemoryMaxMb,
        m.PrivateWorkingSetMeanMb, m.PrivateWorkingSetMaxMb, m.WorkingSetMeanMb, m.PeakWorkingSetMb, m.WindowMaxWorkingSetMb, m.HandlesMean, m.ThreadsMean,
        m.GdiMean, m.UserObjMean, m.IoReadBytesTotal, m.IoWriteBytesTotal,
        m.MonitorSelfCpuTimeMs, m.SamplerReadOverheadMeanMs, m.StartupLatencyMs,
        GcTelemetry = m.GcTelemetry is { } gc ? new
        {
            gc.Available, Source = Known(gc.Source, "NativeControl.status", "Unmeasured"),
            gc.StartAllocatedBytes, gc.EndAllocatedBytes, gc.AllocatedDeltaBytes, gc.AllocatedBytesPerSecond,
            gc.StartManagedHeapBytes, gc.EndManagedHeapBytes, gc.LastGcHeapBytes, gc.Gen0CollectionsDelta,
            gc.Gen1CollectionsDelta, gc.Gen2CollectionsDelta, gc.UiMessagesDelta, gc.UiDispatchesDelta,
            gc.TimerFiresDelta, gc.SystemEventsDelta
        } : null,
        SamplingQuality = Sampling(m.SamplingQuality)
    };

    private static object? Sampling(CompactSamplingQualityDigest? q) => q == null ? null : new
    {
        q.SuitableForComparison, q.RequestedIntervalMs, q.MeanIntervalMs, q.MaxIntervalMs,
        q.DelayedIntervalCount, q.DelayedTimeFraction, q.FirstSampleOffsetMs, q.StopSampleOffsetMs
    };

    private static object? Latency(CompactLatencyDigest? d, Aliases series, Aliases stages) => d == null ? null : new
    {
        PrimaryMetricName = series.Label(d.PrimaryMetricName), d.MultiOutputSyncSkewMs,
        Series = d.Series.Select(s => new
        {
            Name = series.Label(s.Name), Stage = stages.Label(s.Stage), Method = EnumLabel(s.Method),
            ClockDomain = Known(s.ClockDomain, "LocalQpc", "CrossDeviceClockSynced", "Unmeasured", "QPC", "StopwatchQpc", "HostWallClock", "DeviceWallClock", "NotApplicable"),
            s.ClockOffsetMs, s.ClockUncertaintyMs, s.ValidSampleCount, s.DroppedSampleCount, s.PacketLossPercent,
            P50 = Delay(s, s.P50), P90 = Delay(s, s.P90), P95 = Delay(s, s.P95), P99 = Delay(s, s.P99),
            Mean = Delay(s, s.Mean), Min = Delay(s, s.Min), Max = Delay(s, s.Max),
            StdDev = Delay(s, s.StdDev), JitterMs = Delay(s, s.JitterMs)
        }).ToArray(),
        Stages = d.Stages?.Select(s => new
        {
            StageName = stages.Label(s.StageName), Method = EnumLabel(s.Method), s.MedianMs, s.P95Ms, s.P99Ms, s.MeanMs
        }).ToArray()
    };

    private static double? Delay(CompactLatencySeriesDigest s, double? value) =>
        s.ValidSampleCount > 0 && s.Method != LatencyMeasurementMethod.Unmeasured && value.HasValue && double.IsFinite(value.Value) ? value : null;

    private static object? Stability(CompactStabilityDigest? s) => s == null ? null : new
    {
        s.TotalOperations, s.SucceededOperations, s.FailedOperations, s.CanceledOperations, s.SuccessRatePercent,
        s.CrashCount, s.HangCount, s.RecoveryAttempts, s.RecoverySuccesses, s.PrivateBytesSlopeMbPerMin,
        s.PrivateBytesSlopeR2, s.HandleSlopePerMin, s.ThreadSlopePerMin, s.GdiSlopePerMin, s.UserObjectSlopePerMin,
        s.ManagedHeapSlopeMbPerMin, s.ShortWindowUnreliable, s.CleanExitVerified, s.LeakedComOwnersAtExit,
        s.LeakedSubscriptionsAtExit, s.LeakedMtaCookiesAtExit, s.AudioDiscontinuities, s.AudioOverflowFrames,
        s.AudioUnderrunCount, s.TotalTimelineEvents
    };

    private static object Comparison(CompactMetricComparisonDigest m, Aliases labels) => new
    {
        MetricName = SafeComparisonMetricName(m.MetricName, labels),
        MetricGroup = EnumLabel<TestCategory>(m.MetricGroup),
        Unit = Known(m.Unit, "ms", "MB", "MiB", "MB/min", "%", "handles", "threads", "cycles", "count"),
        m.BaselineValue, m.CandidateValue, m.DeltaAbsolute, m.DeltaPercent, m.DeltaPercentDefined, m.ThresholdPercent,
        Verdict = EnumLabel(m.Verdict),
        RoundEvidence = m.RoundEvidence is { } e ? new
        {
            Method = Known(e.Method, "paired-t", "welch-t"),
            e.BaselineCount, e.CandidateCount, e.MeanDifference, e.StandardError, e.DegreesOfFreedom,
            e.CriticalT, e.Lower95, e.Upper95, e.DecisionLimit
        } : null
    };

    private static string SafeComparisonMetricName(string? name, Aliases labels)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Unspecified";
        foreach (string prefix in new[] { "Latency P50 (", "Latency P95 (", "Latency Jitter (" })
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(')'))
            {
                string inner = name.Substring(prefix.Length, name.Length - prefix.Length - 1);
                string? safeInner = SafeLatencyLabels.FirstOrDefault(x => string.Equals(x, inner, StringComparison.OrdinalIgnoreCase));
                if (safeInner != null) return prefix + safeInner + ")";
            }
        }
        return labels.Label(name);
    }

    private static string Known(string? value, params string[] choices) =>
        choices.FirstOrDefault(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase)) ?? "Unknown";
    private static string EnumLabel<T>(string? value) where T : struct, Enum =>
        Enum.TryParse<T>(value, ignoreCase: true, out var parsed) ? EnumLabel(parsed) : "Unknown";
    private static string EnumLabel<T>(T value) where T : struct, Enum =>
        Enum.IsDefined(value) ? value.ToString() : "Unknown";

    private sealed class Aliases(string prefix, string[]? safeLabels = null)
    {
        private readonly Dictionary<string, string> labels = new(StringComparer.Ordinal);
        public string Label(string? source)
        {
            if (string.IsNullOrWhiteSpace(source)) return "Unspecified";
            string? known = safeLabels?.FirstOrDefault(x => string.Equals(x, source, StringComparison.OrdinalIgnoreCase));
            if (known != null) return known;
            if (!labels.TryGetValue(source, out string? label))
            {
                label = prefix + "-" + (labels.Count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                labels[source] = label;
            }
            return label;
        }
    }

    private static string Markdown(SharedReport r, string? json)
    {
        var b = new StringBuilder("# BenchmarkLab — Share-safe report\n\n");
        b.AppendLine(PrivacyNote).AppendLine()
            .AppendLine($"- Status: **{r.Status}**; kind: {r.Kind}; profile: {r.Profile}; rounds: {r.Rounds}.")
            .AppendLine($"- Source evidence SHA-256: `{r.SourceReportSha256}` (not the share file's SHA-256).")
            .AppendLine().AppendLine("Comparisons show baseline → candidate; — means not available. The largest reported stage median is descriptive, not a bottleneck attribution.").AppendLine()
            .AppendLine("| Scenario | Round | State / verdict | CPU ms | Private MB | Primary P50 ms | Issues | Largest stage median |")
            .AppendLine("| --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var s in r.Scenarios)
            b.AppendLine($"| {s.ScenarioId} | {s.Round?.ToString() ?? "—"} | {s.ExecutionState} / {s.Verdict ?? "—"} | {s.Core.CpuMs} | {s.Core.PrivateMemoryMb} | {s.Core.LatencyP50Ms} | {s.Core.Evidence} | {s.Core.StageTiming} |");
        if (json != null)
            b.AppendLine().AppendLine("<details><summary>Shared measurements</summary>").AppendLine()
                .AppendLine("~\u007e~json").Append(json).AppendLine("~\u007e~").AppendLine().AppendLine("</details>");
        return b.ToString();
    }

    private static string Html(SharedReport r, string json)
    {
        static string E(string? text) => WebUtility.HtmlEncode(text ?? "—");
        var b = new StringBuilder("""
            <!doctype html>
            <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
            <title>BenchmarkLab — Share-safe report</title><style>
            body{font:1rem system-ui;max-width:72rem;margin:2rem auto;padding:0 1rem}
            table{border-collapse:collapse}th,td{border:1px solid #98a2b3;padding:.3rem .6rem;text-align:left}
            pre{overflow:auto;padding:1rem;background:#eef2f6;color:#111827}code{overflow-wrap:anywhere}
            </style></head><body><main><h1>BenchmarkLab — Share-safe report</h1>
            """);
        b.Append("<p>").Append(E(PrivacyNote)).Append("</p>")
            .Append("<p>Status: <strong>").Append(E(r.Status)).Append("</strong>; kind: ").Append(E(r.Kind))
            .Append("; profile: ").Append(E(r.Profile)).Append("; rounds: ").Append(r.Rounds).Append(".</p>")
            .Append("<p>Source evidence SHA-256: <code>").Append(E(r.SourceReportSha256)).Append("</code> (not the share file's SHA-256).</p>")
            .Append("<p>Comparisons show baseline → candidate; — means not available. The largest reported stage median is descriptive, not a bottleneck attribution.</p>")
            .Append("<table><thead><tr><th>Scenario</th><th>Round</th><th>State / verdict</th><th>CPU ms</th><th>Private MB</th><th>Primary P50 ms</th><th>Issues</th><th>Largest stage median</th></tr></thead><tbody>");
        foreach (var s in r.Scenarios)
            b.Append("<tr><td>").Append(E(s.ScenarioId)).Append("</td><td>").Append(E(s.Round?.ToString()))
                .Append("</td><td>").Append(E(s.ExecutionState + " / " + (s.Verdict ?? "—")))
                .Append("</td><td>").Append(E(s.Core.CpuMs)).Append("</td><td>").Append(E(s.Core.PrivateMemoryMb))
                .Append("</td><td>").Append(E(s.Core.LatencyP50Ms)).Append("</td><td>").Append(E(s.Core.Evidence))
                .Append("</td><td>").Append(E(s.Core.StageTiming)).Append("</td></tr>");
        return b.Append("</tbody></table><details><summary>Shared measurements</summary><pre>")
            .Append(E(json)).Append("</pre></details></main></body></html>\n").ToString();
    }
}
