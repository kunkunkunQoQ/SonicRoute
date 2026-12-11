using System.Text.Json;

namespace SonicRoute.BenchmarkLab.Storage;

public sealed class HistoricalReportEntry
{
    public string Id { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public string Kind { get; set; } = "run"; // comparison | run
    public string Title { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string? Baseline { get; set; }
    public string Verdict { get; set; } = "measured";
    public string ReviewStatus { get; set; } = "pending";
    public DateTime TimestampUtc { get; set; }
    public int ScenarioCount { get; set; }
    public int RunCount { get; set; }
    public List<string> Categories { get; set; } = new();
    public string ReportHtmlPath { get; set; } = string.Empty;
    public string PrimaryJsonPath { get; set; } = string.Empty;
}

/// <summary>
/// Discovers and indexes historical BenchmarkLab reports across the benchmarks directory
/// for both CLI queries and Studio GUI History view.
/// </summary>
public static class ReportCatalog
{
    private const long MaxCatalogReadBytes = 50L * 1024 * 1024;

    public static List<HistoricalReportEntry> Scan(IEnumerable<string> roots, int maxEntries = 200)
    {
        var results = new List<HistoricalReportEntry>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawRoot in roots.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)))
        {
            string root = Path.GetFullPath(rawRoot);
            if (IsReparsePoint(root)) continue;

            IEnumerable<string> dirs;
            try
            {
                dirs = new[] { root }.Concat(Directory.EnumerateDirectories(root, "*", new EnumerationOptions
                {
                    MaxRecursionDepth = 3,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
                }));
            }
            catch { continue; }

            foreach (string dir in dirs)
            {
                if (!visited.Add(dir)) continue;
                var entry = TryReadDirectory(dir);
                if (entry != null) results.Add(entry);
            }
        }

        return results
            .OrderByDescending(r => r.TimestampUtc)
            .Take(Math.Max(1, maxEntries))
            .ToList();
    }

    public static HistoricalReportEntry? TryReadDirectory(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || IsReparsePoint(dir))
            return null;

        string compareJson = Path.Combine(dir, "report.json");
        string runEvidence = Path.Combine(dir, "run_evidence.json");
        string runMeta = Path.Combine(dir, "run_metadata.json");
        string runSummary = Path.Combine(dir, "run_summary.json");
        string reviewFile = Path.Combine(dir, "ai-review.json");
        string htmlPath = Path.Combine(dir, "report.html");

        bool isCompare = File.Exists(compareJson);
        bool isRun = !isCompare && File.Exists(runEvidence) && File.Exists(runMeta) && File.Exists(runSummary);
        if (!isCompare && !isRun) return null;

        var entry = new HistoricalReportEntry
        {
            Id = Path.GetFileName(dir),
            Directory = dir,
            Kind = isCompare ? "comparison" : "run",
            ReportHtmlPath = File.Exists(htmlPath) && !IsReparsePoint(htmlPath) ? htmlPath : "",
            PrimaryJsonPath = isCompare ? compareJson : runEvidence,
            TimestampUtc = Directory.GetLastWriteTimeUtc(dir)
        };

        try
        {
            if (isCompare)
            {
                if (!IsSafeReadableFile(compareJson)) return null;
                using var doc = JsonDocument.Parse(File.ReadAllText(compareJson));
                var root = doc.RootElement;
                entry.Target = root.TryGetProperty("CandidateTarget", out var ct) && ct.ValueKind == JsonValueKind.String ? ct.GetString() ?? "" : "";
                entry.Baseline = root.TryGetProperty("BaselineTarget", out var bt) && bt.ValueKind == JsonValueKind.String ? bt.GetString() : null;
                entry.Title = $"{Path.GetFileName(entry.Baseline ?? "Baseline")} vs {Path.GetFileName(entry.Target)}";
                if (root.TryGetProperty("TimestampUtc", out var ts) && ts.TryGetDateTime(out var dt)) entry.TimestampUtc = dt;
                if (root.TryGetProperty("Scenarios", out var sc) && sc.ValueKind == JsonValueKind.Array)
                {
                    entry.ScenarioCount = sc.GetArrayLength();
                    foreach (var s in sc.EnumerateArray())
                    {
                        string cs = ReadCategory(s);
                        if (!entry.Categories.Contains(cs)) entry.Categories.Add(cs);
                    }
                }
                if (root.TryGetProperty("Runs", out var rn) && rn.ValueKind == JsonValueKind.Array) entry.RunCount = rn.GetArrayLength();
                if (root.TryGetProperty("OverallVerdict", out var ov))
                    entry.Verdict = ReadOverallVerdict(ov);

                bool sourceChanged = root.TryGetProperty("SourceFilesUnchanged", out var su) && su.ValueKind == JsonValueKind.False;
                bool isPartial = root.TryGetProperty("PartialResult", out var pr) && pr.ValueKind == JsonValueKind.True;
                bool isAa = root.TryGetProperty("IsAaControl", out var aa) && aa.ValueKind == JsonValueKind.True;

                bool anyFailed = false;
                bool anyNonComplete = false;
                if (root.TryGetProperty("Runs", out var runsArr) && runsArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var r in runsArr.EnumerateArray())
                    {
                        if (!r.TryGetProperty("Result", out var res) || res.ValueKind != JsonValueKind.Object) continue;
                        if (IsHardFailureRun(res)) anyFailed = true;
                        else if (IsNonErrorIncompleteState(ReadExecutionState(res)) || HasUnsuitableSampling(res)) anyNonComplete = true;
                    }
                }

                if (sourceChanged || anyFailed)
                    entry.Verdict = "error";
                else if (isPartial)
                    entry.Verdict = "partial";
                else if (entry.Verdict != "regression" && (entry.RunCount == 0 || entry.ScenarioCount == 0 || anyNonComplete))
                    entry.Verdict = "inconclusive";

                if (isAa && entry.Verdict == "regression")
                    entry.Verdict = "inconclusive";
            }
            else
            {
                if (!IsSafeReadableFile(runMeta) || !IsSafeReadableFile(runEvidence)) return null;
                using var metaDoc = JsonDocument.Parse(File.ReadAllText(runMeta));
                var meta = metaDoc.RootElement;
                entry.Target = meta.TryGetProperty("Target", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
                entry.Title = string.IsNullOrWhiteSpace(entry.Target) ? entry.Id : Path.GetFileName(entry.Target);
                if (meta.TryGetProperty("TimestampUtc", out var ts) && ts.TryGetDateTime(out var dt)) entry.TimestampUtc = dt;
                bool isPartial = meta.TryGetProperty("PartialResult", out var pr) && pr.ValueKind == JsonValueKind.True;
                bool sourceChanged = meta.TryGetProperty("SourceFilesUnchanged", out var su) && su.ValueKind == JsonValueKind.False;

                using var evDoc = JsonDocument.Parse(File.ReadAllText(runEvidence));
                if (evDoc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var items = evDoc.RootElement.EnumerateArray().ToList();
                    entry.RunCount = items.Count;
                    var ids = new HashSet<string>();
                    bool anyFail = false;
                    bool anyInconclusive = meta.TryGetProperty("Environment", out var env) && env.ValueKind == JsonValueKind.Object
                        && ((env.TryGetProperty("AudioDevicesUnchanged", out var devices) && devices.ValueKind == JsonValueKind.False)
                            || (env.TryGetProperty("Calibration", out var clock) && clock.ValueKind == JsonValueKind.Object
                                && clock.TryGetProperty("Consistent", out var ok) && ok.ValueKind == JsonValueKind.False));
                    int unsupCount = 0;
                    int notRunCount = 0;
                    foreach (var item in items)
                    {
                        if (item.TryGetProperty("ScenarioId", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { } s) ids.Add(s);
                        string cs = ReadCategory(item);
                        if (!entry.Categories.Contains(cs)) entry.Categories.Add(cs);

                        string? execState = ReadExecutionState(item);
                        if (IsUnsupportedState(execState))
                            unsupCount++;
                        else if (string.Equals(execState, "NotRun", StringComparison.OrdinalIgnoreCase))
                        {
                            notRunCount++;
                            anyInconclusive = true;
                        }
                        else if (string.Equals(execState, "EvidenceInsufficient", StringComparison.OrdinalIgnoreCase))
                            anyInconclusive = true;
                        else if (IsHardFailureRun(item))
                            anyFail = true;
                        else if (HasUnsuitableSampling(item))
                            anyInconclusive = true;
                    }
                    entry.ScenarioCount = ids.Count;
                    entry.Verdict = (sourceChanged || anyFail) ? "error"
                        : isPartial ? "partial"
                        : (items.Count > 0 && unsupCount == items.Count) ? "unsupported"
                        : (items.Count > 0 && notRunCount == items.Count) ? "notrun"
                        : (items.Count == 0 || unsupCount > 0 || anyInconclusive) ? "inconclusive"
                        : "measured";
                }
            }

            if (IsSafeReadableFile(reviewFile))
            {
                using var rev = JsonDocument.Parse(File.ReadAllText(reviewFile));
                if (rev.RootElement.TryGetProperty("Status", out var st) && st.ValueKind == JsonValueKind.String && st.GetString() is { } sv)
                    entry.ReviewStatus = sv;
            }
        }
        catch { return null; }

        if (entry.Categories.Count == 0) entry.Categories.Add("Performance");
        return entry;
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    private static bool IsSafeReadableFile(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                return false;
            return new FileInfo(path).Length <= MaxCatalogReadBytes;
        }
        catch { return false; }
    }

    private static bool IsNonErrorIncompleteState(string? state) =>
        string.Equals(state, "Unsupported", StringComparison.OrdinalIgnoreCase)
        || string.Equals(state, "NotRun", StringComparison.OrdinalIgnoreCase)
        || string.Equals(state, "EvidenceInsufficient", StringComparison.OrdinalIgnoreCase);

    private static bool IsHardFailureRun(JsonElement res)
    {
        string? state = ReadExecutionState(res);
        if (IsNonErrorIncompleteState(state)) return false;
        if (string.Equals(state, "Failed", StringComparison.OrdinalIgnoreCase)) return true;
        return res.TryGetProperty("Success", out var ok) && ok.ValueKind == JsonValueKind.False;
    }

    private static bool HasUnsuitableSampling(JsonElement res) =>
        res.TryGetProperty("Metrics", out var m) && m.ValueKind == JsonValueKind.Object
        && m.TryGetProperty("SamplingQuality", out var sq) && sq.ValueKind == JsonValueKind.Object
        && sq.TryGetProperty("SuitableForComparison", out var suit) && suit.ValueKind == JsonValueKind.False;

    internal static string? ReadExecutionState(JsonElement element)
    {
        if (!element.TryGetProperty("ExecutionState", out var st))
            return null;
        return st.ValueKind switch
        {
            JsonValueKind.Number when st.TryGetInt32(out int num) => num switch
            {
                0 => "Completed",
                1 => "Failed",
                2 => "Unsupported",
                3 => "NotRun",
                4 => "EvidenceInsufficient",
                _ => "Completed"
            },
            JsonValueKind.String => st.GetString(),
            _ => null
        };
    }

    private static bool IsUnsupportedState(string? state) =>
        string.Equals(state, "Unsupported", StringComparison.OrdinalIgnoreCase);

    private static string ReadCategory(JsonElement element)
    {
        if (!element.TryGetProperty("Category", out var c))
            return "Performance";
        return c.ValueKind switch
        {
            JsonValueKind.Number when c.TryGetInt32(out int num) => num switch
            {
                1 => "Stability",
                2 => "Latency",
                _ => "Performance"
            },
            JsonValueKind.String => c.GetString() ?? "Performance",
            _ => "Performance"
        };
    }

    private static string ReadOverallVerdict(JsonElement ov)
    {
        if (ov.ValueKind == JsonValueKind.Number && ov.TryGetInt32(out int ovi))
            return ovi switch { 0 => "pass", 1 => "regression", _ => "inconclusive" };

        if (ov.ValueKind == JsonValueKind.String)
        {
            string normalized = (ov.GetString() ?? "").Trim().Replace("_", "").Replace("-", "").ToLowerInvariant();
            return normalized switch
            {
                "pass" => "pass",
                "regression" or "regressiondetected" => "regression",
                "error" or "executionerror" => "error",
                "partial" => "partial",
                "unsupported" => "unsupported",
                _ => "inconclusive"
            };
        }
        return "inconclusive";
    }
}
