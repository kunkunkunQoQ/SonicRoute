using System.Globalization;
using System.Text;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Comparison;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Scenarios;

namespace SonicRoute.BenchmarkLab.Reporting;

public static class CsvExporter
{
    private const string Crlf = "\r\n";

    public static List<string> ExportFromDirectory(string reportDirectory)
    {
        string dir = Path.GetFullPath(reportDirectory);
        return ExportInputs(dir, ReviewPublisher.ReadInputsForDigest(dir));
    }

    internal static List<string> ExportInputs(string normalizedDir, ReviewPublisher.Inputs inputs)
    {
        var written = new List<string>();
        string csvDir = Path.Combine(normalizedDir, "csv");
        RejectLinks(csvDir);
        Directory.CreateDirectory(csvDir);
        RejectLinks(csvDir);
        List<(int Order, int Round, string Side, ScenarioResult Result)> tuples;
        if (inputs.Name == "report.json")
        {
            var suite = inputs.ComparisonResult;
            tuples = suite.Runs.Select(r => (r.Order, r.Round, r.Side, r.Result)).ToList();
            written.Add(WriteComparisonSummaryCsv(suite, Path.Combine(csvDir, "comparison_summary.csv")));
        }
        else
        {
            var results = inputs.Evidence;
            var perScenarioRound = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            tuples = new List<(int Order, int Round, string Side, ScenarioResult Result)>(results.Count);
            for (int idx = 0; idx < results.Count; idx++)
            {
                var r = results[idx];
                string key = r.ScenarioId ?? "";
                int round = perScenarioRound.TryGetValue(key, out int prev) ? prev + 1 : 1;
                perScenarioRound[key] = round;
                tuples.Add((idx + 1, round, "Candidate", r));
            }

        }
        if (tuples.Count > 0)
        {
            written.Add(WriteRunsCsv(tuples, Path.Combine(csvDir, "runs_summary.csv")));
            written.Add(WriteTimeseriesCsv(tuples, Path.Combine(csvDir, "timeseries.csv")));
            ExportExtendedTables(tuples, csvDir, written);
        }

        return written.Where(p => !string.IsNullOrEmpty(p)).ToList();
    }

    private static void ExportExtendedTables(
        List<(int Order, int Round, string Side, ScenarioResult Result)> tuples,
        string csvDir,
        List<string> written)
    {
        AddIfWritten(written, WriteLatencySamplesCsv(tuples, Path.Combine(csvDir, "latency_samples.csv")));
        AddIfWritten(written, WriteLatencySummaryCsv(tuples, Path.Combine(csvDir, "latency_summary.csv")));
        AddIfWritten(written, WriteLatencyStagesCsv(tuples, Path.Combine(csvDir, "latency_stages.csv")));
        AddIfWritten(written, WriteStabilitySummaryCsv(tuples, Path.Combine(csvDir, "stability_summary.csv")));
        AddIfWritten(written, WriteStabilityTimelineCsv(tuples, Path.Combine(csvDir, "stability_timeline.csv")));
    }

    private static void AddIfWritten(List<string> list, string path)
    {
        if (!string.IsNullOrEmpty(path)) list.Add(path);
    }

    private static string WriteComparisonSummaryCsv(SuiteComparisonResult suite, string path)
    {
        var sb = new StringBuilder();
        AppendRow(sb,
            "ScenarioId", "ScenarioName", "Category", "ExecutionState", "MetricGroup", "MetricName", "Unit",
            "BaselineValue", "CandidateValue", "DeltaAbsolute", "DeltaPercent", "Verdict",
            "Lower95", "Upper95", "DecisionLimit", "Notes");

        foreach (var sc in suite.Scenarios)
        {
            if (sc.MetricComparisons.Count == 0)
            {
                string verdict = !string.IsNullOrWhiteSpace(sc.ExecutionState)
                    ? sc.ExecutionState
                    : (sc.Unsupported ? "Unsupported" : sc.Verdict.ToString());
                AppendRow(sb,
                    EscText(sc.ScenarioId), EscText(sc.ScenarioName), EscText(sc.Category), EscText(verdict),
                    EscText(sc.Category), EscText("(Scenario Status)"), "",
                    "", "", "", "", EscText(verdict),
                    "", "", "", EscText(sc.Notes));
                continue;
            }

            foreach (var m in sc.MetricComparisons)
            {
                AppendRow(sb,
                    EscText(sc.ScenarioId), EscText(sc.ScenarioName), EscText(sc.Category), EscText(sc.ExecutionState),
                    EscText(m.MetricGroup), EscText(m.MetricName), EscText(m.Unit),
                    Fmt(m.BaselineValue), Fmt(m.CandidateValue), Fmt(m.DeltaAbsolute),
                    m.DeltaPercentDefined ? Fmt(m.DeltaPercent) : "",
                    EscText(m.Verdict.ToString()),
                    m.RoundEvidence != null ? Fmt(m.RoundEvidence.Lower95) : "",
                    m.RoundEvidence != null ? Fmt(m.RoundEvidence.Upper95) : "",
                    m.RoundEvidence != null ? Fmt(m.RoundEvidence.DecisionLimit) : "",
                    EscText(m.Details));
            }
        }

        WriteAtomicUtf8Bom(path, sb.ToString());
        return path;
    }

    private static string WriteRunsCsv(List<(int Order, int Round, string Side, ScenarioResult Result)> runs, string path)
    {
        var sb = new StringBuilder();
        AppendRow(sb,
            "Order", "Round", "Side", "ScenarioId", "Category", "ExecutionState", "Success",
            "DurationSeconds", "TotalCpuTimeMs", "CpuMsPerSec", "TotalCpuCycles",
            "PrivateMemMeanMB", "PrivateWorkingSetMeanMB", "WorkingSetMeanMB", "PeakWorkingSetMB", "WindowMaxWorkingSetMB",
            "HandlesMean", "ThreadsMean", "GdiMean", "UserObjMean", "MonitorSelfCpuMs",
            "PrimaryLatencyP50Ms", "PrimaryLatencyP95Ms", "StabilitySuccessRatePct", "ErrorMessage");

        foreach (var (order, round, side, r) in runs)
        {
            var m = r.Metrics;
            var ps = r.Latency?.PrimarySeries;
            long windowMaxWs = m.WindowMaxWorkingSetBytes;
            string Counter(double value) => m.HasProcessCounters ? Fmt(value) : "";
            AppendRow(sb,
                FmtInt(order), FmtInt(round), EscText(side), EscText(r.ScenarioId),
                EscText(r.Category.ToString()), EscText(r.ExecutionState.ToString()), r.Success ? "true" : "false",
                Fmt(m.DurationSeconds), Counter(m.TotalCpuTimeMs), Counter(m.CpuTimePerSecondMs),
                m.TotalCpuCycles.HasValue ? m.TotalCpuCycles.Value.ToString(CultureInfo.InvariantCulture) : "",
                Counter(m.PrivateBytes.Mean / 1048576.0),
                m.PrivateWorkingSetBytes is { Count: > 0 } pws ? Fmt(pws.Mean / 1048576.0) : "",
                Counter(m.WorkingSetBytes.Mean / 1048576.0),
                Counter(m.PeakWorkingSetBytes / 1048576.0), Counter(windowMaxWs / 1048576.0),
                Counter(m.HandleCount.Mean), Counter(m.ThreadCount.Mean), m.GdiObjectCount.Count > 0 ? Fmt(m.GdiObjectCount.Mean) : "", m.UserObjectCount.Count > 0 ? Fmt(m.UserObjectCount.Mean) : "",
                FmtNullable(m.MonitorSelfCpuTimeMs),
                ps is { ValidSampleCount: > 0 } ? Fmt(ps.P50) : "",
                ps is { ValidSampleCount: > 0 } ? Fmt(ps.P95) : "",
                r.Stability is { TotalOperations: > 0 } ? Fmt(r.Stability.SuccessRatePercent) : "",
                EscText(r.ErrorMessage));
        }

        WriteAtomicUtf8Bom(path, sb.ToString());
        return path;
    }

    private static string WriteTimeseriesCsv(List<(int Order, int Round, string Side, ScenarioResult Result)> runs, string path)
    {
        var sb = new StringBuilder();
        AppendRow(sb,
            "Order", "Round", "Side", "ScenarioId", "ElapsedMs", "TotalCpuTimeMs", "InstantCpuPerCorePct",
            "InstantCpuMachinePct", "PrivateBytes", "PrivateWorkingSetBytes", "WorkingSetBytes", "Handles", "Threads", "GdiObjects", "UserObjects",
            "IoReadBytes", "IoWriteBytes", "CollectionDurationMs");

        foreach (var (order, round, side, r) in runs)
        {
            foreach (var s in r.Timeseries)
            {
                AppendRow(sb,
                    FmtInt(order), FmtInt(round), EscText(side), EscText(r.ScenarioId),
                    Fmt(s.ElapsedMs), Fmt(s.TotalCpuTimeMs), FmtNullable(s.InstantCpuPercentPerCore),
                    FmtNullable(s.InstantCpuPercentMachine),
                    s.PrivateBytes.ToString(CultureInfo.InvariantCulture),
                    s.PrivateWorkingSetBytes.HasValue ? s.PrivateWorkingSetBytes.Value.ToString(CultureInfo.InvariantCulture) : "",
                    s.WorkingSetBytes.ToString(CultureInfo.InvariantCulture),
                    FmtInt(s.HandleCount), FmtInt(s.ThreadCount), FmtNullable(s.GdiObjectCount), FmtNullable(s.UserObjectCount),
                    s.IoReadBytes.ToString(CultureInfo.InvariantCulture),
                    s.IoWriteBytes.ToString(CultureInfo.InvariantCulture),
                    Fmt(s.CollectionDurationMs));
            }
        }

        WriteAtomicUtf8Bom(path, sb.ToString());
        return path;
    }

    private static string WriteLatencySamplesCsv(List<(int Order, int Round, string Side, ScenarioResult Result)> runs, string path)
    {
        bool any = runs.Any(x => x.Result.Latency?.Series.Any(s => s.SamplesMs.Count > 0) == true);
        if (!any) return "";

        var sb = new StringBuilder();
        AppendRow(sb, "Order", "Round", "Side", "ScenarioId", "SeriesName", "Stage", "Method", "ClockDomain", "SampleIndex", "LatencyMs");
        foreach (var (order, round, side, r) in runs)
        {
            if (r.Latency == null) continue;
            foreach (var series in r.Latency.Series)
            {
                for (int i = 0; i < series.SamplesMs.Count; i++)
                {
                    AppendRow(sb,
                        FmtInt(order), FmtInt(round), EscText(side), EscText(r.ScenarioId),
                        EscText(series.Name), EscText(series.Stage), EscText(series.Method.ToString()),
                        EscText(series.ClockDomain), FmtInt(i + 1), Fmt(series.SamplesMs[i]));
                }
            }
        }

        WriteAtomicUtf8Bom(path, sb.ToString());
        return path;
    }

    private static string WriteLatencySummaryCsv(List<(int Order, int Round, string Side, ScenarioResult Result)> runs, string path)
    {
        bool any = runs.Any(x => x.Result.Latency?.Series.Count > 0);
        if (!any) return "";

        var sb = new StringBuilder();
        AppendRow(sb,
            "Order", "Round", "Side", "ScenarioId", "PrimaryMetricName", "SeriesName", "Stage", "Method", "ClockDomain",
            "ValidSampleCount", "DroppedSampleCount", "PacketLossPercent",
            "P50Ms", "P90Ms", "P95Ms", "P99Ms", "MeanMs", "MinMs", "MaxMs", "StdDevMs", "JitterMs",
            "ClockOffsetMs", "ClockUncertaintyMs", "MultiOutputSyncSkewMs", "Notes");

        foreach (var (order, round, side, r) in runs)
        {
            if (r.Latency == null) continue;
            foreach (var series in r.Latency.Series)
            {
                bool hasSamples = series.ValidSampleCount > 0;
                AppendRow(sb,
                    FmtInt(order), FmtInt(round), EscText(side), EscText(r.ScenarioId),
                    EscText(r.Latency.PrimaryMetricName), EscText(series.Name), EscText(series.Stage),
                    EscText(series.Method.ToString()), EscText(series.ClockDomain),
                    FmtInt(series.ValidSampleCount), FmtInt(series.DroppedSampleCount), Fmt(series.PacketLossPercent),
                    hasSamples ? Fmt(series.P50) : "",
                    hasSamples ? Fmt(series.P90) : "",
                    hasSamples ? Fmt(series.P95) : "",
                    hasSamples ? Fmt(series.P99) : "",
                    hasSamples ? Fmt(series.Mean) : "",
                    hasSamples ? Fmt(series.Min) : "",
                    hasSamples ? Fmt(series.Max) : "",
                    series.ValidSampleCount > 1 ? Fmt(series.StdDev) : "",
                    series.JitterAvailable ? Fmt(series.JitterMs) : "",
                    FmtNullable(series.ClockOffsetMs), FmtNullable(series.ClockUncertaintyMs),
                    FmtNullable(r.Latency.MultiOutputSyncSkewMs), EscText(series.Notes));
            }
        }

        WriteAtomicUtf8Bom(path, sb.ToString());
        return path;
    }

    private static string WriteLatencyStagesCsv(List<(int Order, int Round, string Side, ScenarioResult Result)> runs, string path)
    {
        bool any = runs.Any(x => x.Result.Latency?.Stages.Count > 0);
        if (!any) return "";

        var sb = new StringBuilder();
        AppendRow(sb, "Order", "Round", "Side", "ScenarioId", "StageName", "Method", "MedianMs", "P95Ms", "P99Ms", "MeanMs", "Notes");
        foreach (var (order, round, side, r) in runs)
        {
            if (r.Latency == null) continue;
            foreach (var stage in r.Latency.Stages)
            {
                AppendRow(sb,
                    FmtInt(order), FmtInt(round), EscText(side), EscText(r.ScenarioId),
                    EscText(stage.StageName), EscText(stage.Method.ToString()),
                    FmtNullable(stage.MedianMs), FmtNullable(stage.P95Ms), FmtNullable(stage.P99Ms), FmtNullable(stage.MeanMs),
                    EscText(stage.Notes));
            }
        }

        WriteAtomicUtf8Bom(path, sb.ToString());
        return path;
    }

    private static string WriteStabilitySummaryCsv(List<(int Order, int Round, string Side, ScenarioResult Result)> runs, string path)
    {
        bool any = runs.Any(x => x.Result.Stability != null);
        if (!any) return "";

        var sb = new StringBuilder();
        AppendRow(sb,
            "Order", "Round", "Side", "ScenarioId",
            "TotalOperations", "SucceededOperations", "FailedOperations", "CanceledOperations", "SuccessRatePercent",
            "CrashCount", "HangCount", "RecoveryAttempts", "RecoverySuccesses",
            "PrivateBytesSlopeMbPerMin", "PrivateBytesSlopeR2",
            "HandleSlopePerMin", "ThreadSlopePerMin", "GdiSlopePerMin", "UserObjectSlopePerMin", "ManagedHeapSlopeMbPerMin",
            "ShortWindowUnreliable", "CleanExitVerified",
            "LeakedComOwnersAtExit", "LeakedSubscriptionsAtExit", "LeakedMtaCookiesAtExit",
            "AudioDiscontinuities", "AudioOverflowFrames", "AudioUnderrunCount");

        foreach (var (order, round, side, r) in runs)
        {
            var st = r.Stability;
            if (st == null) continue;
            AppendRow(sb,
                FmtInt(order), FmtInt(round), EscText(side), EscText(r.ScenarioId),
                FmtInt(st.TotalOperations), FmtInt(st.SucceededOperations), FmtInt(st.FailedOperations), FmtInt(st.CanceledOperations),
                st.TotalOperations > 0 ? Fmt(st.SuccessRatePercent) : "",
                FmtInt(st.CrashCount), FmtInt(st.HangCount), FmtInt(st.RecoveryAttempts), FmtInt(st.RecoverySuccesses),
                st.ShortWindowUnreliable ? "" : Fmt(st.PrivateBytesSlopeMbPerMin), st.ShortWindowUnreliable ? "" : FmtNullable(st.PrivateBytesSlopeR2),
                st.ShortWindowUnreliable ? "" : Fmt(st.HandleSlopePerMin), st.ShortWindowUnreliable ? "" : Fmt(st.ThreadSlopePerMin), st.ShortWindowUnreliable ? "" : FmtNullable(st.GdiSlopePerMin), st.ShortWindowUnreliable ? "" : FmtNullable(st.UserObjectSlopePerMin),
                FmtNullable(st.ManagedHeapSlopeMbPerMin),
                st.ShortWindowUnreliable ? "true" : "false",
                st.CleanExitVerified.HasValue ? (st.CleanExitVerified.Value ? "true" : "false") : "",
                st.LeakedComOwnersAtExit.HasValue ? FmtInt(st.LeakedComOwnersAtExit.Value) : "",
                st.LeakedSubscriptionsAtExit.HasValue ? FmtInt(st.LeakedSubscriptionsAtExit.Value) : "",
                st.LeakedMtaCookiesAtExit.HasValue ? FmtInt(st.LeakedMtaCookiesAtExit.Value) : "",
                st.AudioCountersObserved ? st.AudioDiscontinuities.ToString(CultureInfo.InvariantCulture) : "",
                st.AudioCountersObserved ? st.AudioOverflowFrames.ToString(CultureInfo.InvariantCulture) : "",
                st.AudioCountersObserved ? st.AudioUnderrunCount.ToString(CultureInfo.InvariantCulture) : "");
        }

        WriteAtomicUtf8Bom(path, sb.ToString());
        return path;
    }

    private static string WriteStabilityTimelineCsv(List<(int Order, int Round, string Side, ScenarioResult Result)> runs, string path)
    {
        bool any = runs.Any(x => x.Result.Stability?.Timeline.Count > 0);
        if (!any) return "";

        var sb = new StringBuilder();
        AppendRow(sb, "Order", "Round", "Side", "ScenarioId", "TimestampUtc", "ElapsedSeconds", "Severity", "Kind", "Message");
        foreach (var (order, round, side, r) in runs)
        {
            if (r.Stability == null) continue;
            foreach (var ev in r.Stability.Timeline)
            {
                AppendRow(sb,
                    FmtInt(order), FmtInt(round), EscText(side), EscText(r.ScenarioId),
                    EscText(ev.TimestampUtc.ToString("O", CultureInfo.InvariantCulture)),
                    Fmt(ev.ElapsedSeconds), EscText(ev.Severity), EscText(ev.Kind), EscText(ev.Message));
            }
        }

        WriteAtomicUtf8Bom(path, sb.ToString());
        return path;
    }

    private static void AppendRow(StringBuilder sb, params string[] fields)
    {
        sb.Append(string.Join(',', fields));
        sb.Append(Crlf);
    }

    private static string FmtInt(int v) => v.ToString(CultureInfo.InvariantCulture);

    private static string Fmt(double v) => double.IsFinite(v) ? v.ToString("0.####", CultureInfo.InvariantCulture) : "";

    private static string FmtNullable(double? v) => v.HasValue ? Fmt(v.Value) : "";

    private static string EscText(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        string v = value;
        char first = v[0];
        if (first is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n')
            v = "'" + v;
        if (v.IndexOfAny(['"', ',', '\n', '\r']) >= 0)
            return "\"" + v.Replace("\"", "\"\"") + "\"";
        return v;
    }

    private static void RejectLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
        {
            if ((Directory.Exists(current) || File.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                throw new ArgumentException("Linked report paths are not supported: " + current);
            }
        }
    }

    private static void WriteAtomicUtf8Bom(string path, string content)
    {
        RejectLinks(path);
        string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }
}
