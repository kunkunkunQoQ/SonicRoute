using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Scenarios;

namespace SonicRoute.BenchmarkLab.Reporting;

public static class ReviewPublisher
{
    public const string Schema = "BenchmarkLab.AIReview.v1";

    private static readonly HashSet<string> ValidSeverities = new(StringComparer.OrdinalIgnoreCase)
    {
        "info", "warning", "critical", "improvement"
    };

    public sealed class Author
    {
        public string Kind { get; set; } = "ai";
        public string Model { get; set; } = "";
    }

    public sealed class Finding
    {
        public string Title { get; set; } = "";
        public string Detail { get; set; } = "";
        public string? ScenarioId { get; set; }
        public string? Severity { get; set; } // Optional: info | warning | critical | improvement
        public string? EvidenceRef { get; set; } // Optional citation to metric/round/file (<=300 chars)
    }

    public sealed class Review
    {
        public string Schema { get; set; } = ReviewPublisher.Schema;
        public string ReportSha256 { get; set; } = "";
        public string Status { get; set; } = "pending";
        public Author Author { get; set; } = new();
        public string GeneratedUtc { get; set; } = "";
        public string Summary { get; set; } = "";
        public List<Finding> Findings { get; set; } = new();
        public List<string>? RootCauses { get; set; }
        public List<string>? OptimizationDirections { get; set; }
        public List<string>? RetestSuggestions { get; set; }
        public List<string> Limitations { get; set; } = new();
        public List<string> Recommendations { get; set; } = new();
    }

    public sealed record InputFile(string Name, string SHA256);
    public sealed record Revision(int Number, string RecordedUtc, string ReviewSha256, Review Review);
    public sealed record Published(string ReportHtml, string ReportUrl, string ReportMarkdown, string ReviewFile, string ReviewStatus, string ReportSha256, int Revisions, List<string> CsvFiles)
    {
        internal CompactReportDigest? Digest { get; init; }
    }
    internal sealed record Inputs(JsonElement Source, JsonElement? Metadata, JsonElement? Summary, string Name, List<InputFile> Files, string Digest)
    {
        private Comparison.SuiteComparisonResult? _comparison;
        private List<ScenarioResult>? _runs;
        internal Comparison.SuiteComparisonResult ComparisonResult => _comparison ??=
            Source.Deserialize<Comparison.SuiteComparisonResult>(BenchmarkJson.DefaultOptions)
            ?? throw new InvalidDataException("Invalid comparison report.");
        internal List<ScenarioResult> Evidence => _runs ??= Source.Deserialize<List<ScenarioResult>>(BenchmarkJson.DefaultOptions)
            ?? throw new InvalidDataException("Invalid single-run evidence.");
    }

    /// <summary>
    /// Returns the report-view.json payload purely in-memory without writing any files to disk.
    /// Reads existing report-view.json if present, or synthesizes the view document from source evidence.
    /// </summary>
    public static string BuildReadOnlyViewJson(string directory)
    {
        directory = TrimTrailingSlash(Path.GetFullPath(directory));
        if (!Directory.Exists(directory))
            throw new ArgumentException("Report directory does not exist: " + directory);
        RejectLinks(directory);

        var inputs = ReadInputs(directory);
        string reviewPath = Path.Combine(directory, "ai-review.json");
        string logPath = Path.Combine(directory, "ai-review-log.jsonl");

        Review review = new() { ReportSha256 = inputs.Digest };
        if (File.Exists(reviewPath))
        {
            RejectLinks(reviewPath);
            if (new FileInfo(reviewPath).Length > 200_000)
                throw new ArgumentException("ai-review.json exceeds 200 KB.");
            try
            {
                var parsed = JsonSerializer.Deserialize<Review>(File.ReadAllText(reviewPath, Encoding.UTF8), BenchmarkJson.DefaultOptions);
                if (parsed != null)
                {
                    Validate(parsed, inputs);
                    review = parsed;
                }
            }
            catch (ArgumentException) { throw; }
            catch (JsonException ex)
            {
                throw new ArgumentException("Invalid ai-review.json: " + ex.Message);
            }
        }

        string viewPath = Path.Combine(directory, "report-view.json");
        if (File.Exists(viewPath))
        {
            RejectLinks(viewPath);
            if (new FileInfo(viewPath).Length <= 50L * 1024 * 1024)
            {
                try
                {
                    string cachedText = File.ReadAllText(viewPath, Encoding.UTF8);
                    using var doc = JsonDocument.Parse(cachedText);
                    var root = doc.RootElement;
                    bool shaOk = root.ValueKind == JsonValueKind.Object
                        && root.TryGetProperty("ReportSha256", out var shaEl)
                        && shaEl.ValueKind == JsonValueKind.String
                        && string.Equals(shaEl.GetString(), inputs.Digest, StringComparison.OrdinalIgnoreCase);
                    bool stateOk = shaOk
                        && root.TryGetProperty("ReviewState", out var stateEl)
                        && stateEl.ValueKind == JsonValueKind.String
                        && string.Equals(stateEl.GetString(), review.Status, StringComparison.Ordinal);

                    if (stateOk)
                    {
                        bool reviewMatches = review.Status != "complete";
                        if (!reviewMatches
                            && root.TryGetProperty("Review", out var revEl)
                            && revEl.ValueKind == JsonValueKind.Object)
                        {
                            var cachedReview = revEl.Deserialize<Review>(BenchmarkJson.DefaultOptions);
                            if (cachedReview != null)
                            {
                                reviewMatches = string.Equals(
                                    ComputeCanonicalReviewHash(cachedReview),
                                    ComputeCanonicalReviewHash(review),
                                    StringComparison.OrdinalIgnoreCase);
                            }
                        }

                        if (reviewMatches)
                            return cachedText;
                    }
                }
                catch { /* Fall through to synthesize a fresh read-only view in-memory */ }
            }
        }

        var history = File.Exists(logPath) ? ReadHistory(logPath, inputs) : new List<Revision>();

        var document = new
        {
            ViewerSchemaVersion = 1,
            ReaderMode = true,
            SourceName = inputs.Name,
            Source = inputs.Source,
            Metadata = inputs.Metadata,
            Summary = inputs.Summary,
            Review = review.Status == "complete" ? review : null,
            ReviewState = review.Status,
            ReportSha256 = inputs.Digest,
            ReviewHistory = history
        };

        return JsonSerializer.Serialize(document, BenchmarkJson.DefaultOptions);
    }

    public static Published Publish(string directory, bool finalize = false, bool exportCsv = false, bool buildDigest = false)
    {
        directory = TrimTrailingSlash(Path.GetFullPath(directory));
        if (!Directory.Exists(directory))
            throw new ArgumentException("Report directory does not exist: " + directory);
        RejectLinks(directory);

        var inputs = ReadInputs(directory);
        string reviewPath = Path.Combine(directory, "ai-review.json");
        string logPath = Path.Combine(directory, "ai-review-log.jsonl");

        Review review;
        if (!File.Exists(reviewPath))
        {
            if (finalize)
                throw new ArgumentException("AI review is missing. Run report --input first, then write ai-review.json.");
            review = new() { ReportSha256 = inputs.Digest };
        }
        else
        {
            RejectLinks(reviewPath);
            if (new FileInfo(reviewPath).Length > 200_000)
                throw new ArgumentException("ai-review.json exceeds 200 KB.");
            try
            {
                review = JsonSerializer.Deserialize<Review>(File.ReadAllText(reviewPath, Encoding.UTF8), BenchmarkJson.DefaultOptions)
                    ?? throw new JsonException("Deserialized null review.");
            }
            catch (JsonException ex)
            {
                throw new ArgumentException("Invalid ai-review.json: " + ex.Message);
            }
        }

        Validate(review, inputs);
        if (finalize && review.Status != "complete")
            throw new ArgumentException("AI review is pending. Write the summary and set Status=complete before finalizing.");

        var history = ReadHistory(logPath, inputs);
        string canonicalHash = ComputeCanonicalReviewHash(review);
        string legacyHash = ComputeLegacyReviewHash(review);
        if (review.Status == "complete"
            && (history.Count == 0 || (history[^1].ReviewSha256 != canonicalHash && history[^1].ReviewSha256 != legacyHash)))
        {
            history.Add(new(history.Count + 1, DateTime.UtcNow.ToString("O"), canonicalHash, review));
        }

        var context = new
        {
            Schema = "BenchmarkLab.ReviewContext.v1",
            ReportSha256 = inputs.Digest,
            SourceFiles = inputs.Files,
            ReviewFile = "ai-review.json",
            FinalizeCommand = "SonicRoute.BenchmarkLab report --input \"" + directory + "\" --finalize --json",
            Instructions = "AI: read compact digest (`report --input <dir> --summary --json`) or source evidence (`report.json` or `run_evidence.json` + `run_metadata.json` + `run_summary.json`), write `ai-review.json` directly, preserve `ReportSha256`, fill actual `Author.Model`, `GeneratedUtc` (UTC ISO-8601 with Z or +00:00), `Summary`, `Findings` (with optional `Severity`: info|warning|critical|improvement, `ScenarioId`, `EvidenceRef` <=300 chars), optional `RootCauses`/`OptimizationDirections`/`RetestSuggestions`, `Limitations`, and `Recommendations`, set `Status=\"complete\"`, then finalize. Never modify raw measurements, replace rule verdicts, or claim A/A/synthetic/smoke/unsupported runs as product improvement."
        };

        var document = new
        {
            ViewerSchemaVersion = 1,
            ReaderMode = true,
            SourceName = inputs.Name,
            Source = inputs.Source,
            Metadata = inputs.Metadata,
            Summary = inputs.Summary,
            Review = review.Status == "complete" ? review : null,
            ReviewState = review.Status,
            ReportSha256 = inputs.Digest,
            ReviewHistory = history
        };

        string viewJson = JsonSerializer.Serialize(document, BenchmarkJson.HtmlSafeOptions);
        string html = HtmlReporter.CreateDocumentFromSafeJson(viewJson);

        // Verify measurement immutability before writing any derived output
        foreach (var file in inputs.Files)
        {
            using var stream = File.OpenRead(Path.Combine(directory, file.Name));
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(file.SHA256, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Measurements changed during report generation; no report was published.");
        }

        WriteAtomic(Path.Combine(directory, "review-context.json"), JsonSerializer.Serialize(context, BenchmarkJson.DefaultOptions));
        if (!File.Exists(reviewPath))
            WriteAtomic(reviewPath, JsonSerializer.Serialize(review, BenchmarkJson.DefaultOptions));
        if (history.Count > 0)
            WriteAtomic(logPath, string.Join('\n', history.Select(r => JsonSerializer.Serialize(r, BenchmarkJson.CompactOptions))) + "\n");
        WriteAtomic(Path.Combine(directory, "report-view.json"), viewJson);

        // Generate unified Markdown + AI summary JSON alongside HTML/JSON (no silent failure swallowing)
        string mdPath = Path.Combine(directory, "report.md");
        WriteUnifiedMarkdown(directory, inputs, review.Status == "complete" ? review : null, mdPath);

        var csvFiles = exportCsv ? CsvExporter.ExportInputs(directory, inputs) : new List<string>();

        string htmlPath = Path.Combine(directory, "report.html");
        WriteAtomic(htmlPath, html);
        return new Published(htmlPath, new Uri(htmlPath).AbsoluteUri, mdPath, reviewPath, review.Status, inputs.Digest, history.Count, csvFiles)
        {
            Digest = buildDigest ? AiSummaryFormatter.BuildCompactReportDigest(directory, inputs, review, review.Status) : null
        };
    }

    internal static Inputs ReadInputsForDigest(string directory)
    {
        directory = TrimTrailingSlash(Path.GetFullPath(directory));
        if (!Directory.Exists(directory))
            throw new ArgumentException("Report directory does not exist: " + directory);
        RejectLinks(directory);
        return ReadInputs(directory);
    }

    internal static (Review? Review, string Status) ReadReviewForDigest(string directory, Inputs inputs)
    {
        string reviewPath = Path.Combine(directory, "ai-review.json");
        if (!File.Exists(reviewPath)) return (null, "missing");

        try
        {
            RejectLinks(reviewPath);
            if (new FileInfo(reviewPath).Length > 200_000) return (null, "invalid");
            var review = JsonSerializer.Deserialize<Review>(File.ReadAllText(reviewPath, Encoding.UTF8), BenchmarkJson.DefaultOptions);
            if (review == null) return (null, "invalid");
            if (!string.Equals(review.ReportSha256, inputs.Digest, StringComparison.OrdinalIgnoreCase))
                return (null, "stale");
            Validate(review, inputs);
            return (review, review.Status);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or IOException or UnauthorizedAccessException)
        {
            // Broken review annotations must not hide or alter the underlying measurement digest.
            return (null, "invalid");
        }
    }

    private static void WriteUnifiedMarkdown(string directory, Inputs inputs, Review? review, string mdPath)
    {
        string aiMdPath = Path.Combine(directory, "ai-summary.md");
        string aiJsonPath = Path.Combine(directory, "ai-summary.json");

        if (inputs.Name == "report.json")
        {
            var suite = inputs.ComparisonResult;
            var (md, summaryJson) = AiSummaryFormatter.Generate(suite, directory, review);
            WriteAtomic(mdPath, md);
            WriteAtomic(aiMdPath, md);
            WriteAtomic(aiJsonPath, summaryJson);
        }
        else
        {
            var evidence = inputs.Evidence;
            string target = inputs.Metadata?.TryGetProperty("Target", out var t) == true && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            string? profile = inputs.Metadata?.TryGetProperty("Profile", out var p) == true && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            int? rounds = inputs.Metadata?.TryGetProperty("Rounds", out var r) == true && r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out int rv) ? rv : null;
            bool partial = inputs.Metadata?.TryGetProperty("PartialResult", out var pr) == true && pr.ValueKind == JsonValueKind.True;
            bool unchanged = !(inputs.Metadata?.TryGetProperty("SourceFilesUnchanged", out var su) == true && su.ValueKind == JsonValueKind.False);
            var env = inputs.Metadata?.TryGetProperty("Environment", out var e) == true
                ? e.Deserialize<SystemEnvironmentInfo>(BenchmarkJson.DefaultOptions) ?? new()
                : new SystemEnvironmentInfo();

            var (md, summaryJson) = AiSummaryFormatter.GenerateSingleRun(
                target, evidence, env, directory, review, profile, rounds, partial, unchanged);
            WriteAtomic(mdPath, md);
            WriteAtomic(aiMdPath, md);
            WriteAtomic(aiJsonPath, summaryJson);
        }
    }

    private static Inputs ReadInputs(string directory)
    {
        var files = new List<InputFile>();
        JsonElement Read(string name)
        {
            string path = Path.Combine(directory, name);
            if (!File.Exists(path)) throw new ArgumentException("Required report evidence is missing: " + name);
            RejectLinks(path);
            byte[] bytes = File.ReadAllBytes(path);
            files.Add(new(name, Hash(bytes)));
            int offset = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? 3 : 0;
            try { using var parsed = JsonDocument.Parse(bytes.AsMemory(offset)); return parsed.RootElement.Clone(); }
            catch (JsonException ex) { throw new ArgumentException("Invalid evidence " + name + ": " + ex.Message); }
        }

        JsonElement source;
        JsonElement? metadata = null, summary = null;
        string sourceName;
        if (File.Exists(Path.Combine(directory, "report.json")))
        {
            source = Read(sourceName = "report.json");
            if (source.ValueKind != JsonValueKind.Object
                || !source.TryGetProperty("Scenarios", out var scenarios) || scenarios.ValueKind != JsonValueKind.Array
                || !source.TryGetProperty("Runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("report.json must contain original comparison Scenarios and Runs.");
            }
        }
        else
        {
            source = Read(sourceName = "run_evidence.json");
            metadata = Read("run_metadata.json");
            summary = Read("run_summary.json");
            if (source.ValueKind != JsonValueKind.Array
                || metadata.Value.ValueKind != JsonValueKind.Object
                || summary.Value.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Single-target report requires evidence array, metadata object and summary object.");
            }
        }

        string digest = Hash(Encoding.UTF8.GetBytes(string.Join('\n', files.Select(f => f.Name + ":" + f.SHA256))));
        return new(source, metadata, summary, sourceName, files, digest);
    }

    private static void Validate(Review review, Inputs inputs)
    {
        if (!string.Equals(review.Schema, Schema, StringComparison.Ordinal))
            throw new ArgumentException($"AI review schema mismatch: expected '{Schema}', got '{review.Schema}'.");
        if (!string.Equals(review.ReportSha256, inputs.Digest, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"AI review ReportSha256 mismatch: expected '{inputs.Digest}', got '{review.ReportSha256}'. Preserve original evidence; do not reuse a review from another report.");

        review.ReportSha256 = inputs.Digest;
        if (review.Status is not ("pending" or "complete"))
            throw new ArgumentException("Review Status must be 'pending' or 'complete'.");
        if (review.Status == "pending") return;

        if (review.Author == null || !string.Equals(review.Author.Kind, "ai", StringComparison.Ordinal))
            throw new ArgumentException("Review must name its AI author with Author.Kind = 'ai'.");
        Text(review.Author.Model, "Author.Model", 120);
        Text(review.Summary, "Summary", 6000);

        string? gen = review.GeneratedUtc?.Trim();
        bool hasExplicitUtcSuffix = !string.IsNullOrEmpty(gen)
            && (gen.EndsWith("Z", StringComparison.OrdinalIgnoreCase) || gen.EndsWith("+00:00", StringComparison.Ordinal));
        if (!hasExplicitUtcSuffix || gen!.Length > 100
            || !DateTimeOffset.TryParse(gen, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var generated)
            || generated.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("GeneratedUtc must be an actual UTC ISO-8601 timestamp with explicit 'Z' or '+00:00' suffix.");
        }

        if (review.Findings == null || review.Findings.Count > 24)
            throw new ArgumentException("Findings must contain at most 24 items.");

        var ids = inputs.Source.ValueKind == JsonValueKind.Array
            ? inputs.Source.EnumerateArray().Select(r => r.TryGetProperty("ScenarioId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null).ToHashSet()
            : inputs.Source.GetProperty("Scenarios").EnumerateArray().Select(s => s.TryGetProperty("ScenarioId", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null).ToHashSet();

        foreach (var finding in review.Findings)
        {
            if (finding == null) throw new ArgumentException("Finding cannot be null.");
            Text(finding.Title, "Finding.Title", 180);
            Text(finding.Detail, "Finding.Detail", 2000);
            if (string.IsNullOrWhiteSpace(finding.ScenarioId))
            {
                finding.ScenarioId = null;
            }
            else if (!ids.Contains(finding.ScenarioId))
            {
                throw new ArgumentException("Review references unknown scenario: " + finding.ScenarioId);
            }
            if (!string.IsNullOrWhiteSpace(finding.Severity))
            {
                string normalizedSeverity = finding.Severity.Trim().ToLowerInvariant();
                if (!ValidSeverities.Contains(normalizedSeverity))
                    throw new ArgumentException($"Finding.Severity '{finding.Severity}' is invalid. Supported: info, warning, critical, improvement.");
                finding.Severity = normalizedSeverity;
            }
            if (finding.EvidenceRef != null && finding.EvidenceRef.Length > 300)
                throw new ArgumentException("Finding.EvidenceRef exceeds 300 characters.");
        }

        foreach (var (values, name) in new[]
        {
            (review.Limitations, "Limitations"),
            (review.Recommendations, "Recommendations"),
            (review.RootCauses, "RootCauses"),
            (review.OptimizationDirections, "OptimizationDirections"),
            (review.RetestSuggestions, "RetestSuggestions")
        })
        {
            if (values == null)
            {
                if (name is "Limitations" or "Recommendations") throw new ArgumentException(name + " cannot be null.");
                continue;
            }
            if (values.Count > 20) throw new ArgumentException(name + " must contain at most 20 items.");
            foreach (string value in values) Text(value, name, 1500);
        }
    }

    private static List<Revision> ReadHistory(string path, Inputs inputs)
    {
        var result = new List<Revision>();
        if (!File.Exists(path)) return result;
        RejectLinks(path);
        if (new FileInfo(path).Length > 16_000_000)
            throw new ArgumentException("Review history is too large; preserve and archive it explicitly.");

        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            Revision revision;
            try
            {
                revision = JsonSerializer.Deserialize<Revision>(line, BenchmarkJson.DefaultOptions)
                    ?? throw new JsonException("Deserialized null revision.");
            }
            catch (JsonException ex)
            {
                throw new ArgumentException("Invalid review history; existing report retained: " + ex.Message);
            }

            if (revision.Review == null)
                throw new ArgumentException("Missing review in history.");
            Validate(revision.Review, inputs);

            string canonicalHash = ComputeCanonicalReviewHash(revision.Review);
            string legacyHash = ComputeLegacyReviewHash(revision.Review);
            bool hashMatches = string.Equals(revision.ReviewSha256, canonicalHash, StringComparison.OrdinalIgnoreCase)
                || string.Equals(revision.ReviewSha256, legacyHash, StringComparison.OrdinalIgnoreCase);

            if (revision.Number != result.Count + 1 || revision.Review.Status != "complete" || !hashMatches)
                throw new ArgumentException("Review history is inconsistent; preserve it for inspection.");
            result.Add(revision);
        }
        return result;
    }

    private static string ComputeCanonicalReviewHash(Review review) =>
        Hash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(review, BenchmarkJson.CanonicalHashOptions)));

    private static string ComputeLegacyReviewHash(Review review) =>
        Hash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(review)));

    private static void Text(string? value, string field, int max)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > max)
            throw new ArgumentException(field + " is missing or exceeds " + max + " characters.");
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static string TrimTrailingSlash(string path) =>
        path.Length > 3 ? path.TrimEnd('\\', '/') : path;

    internal static void RejectLinks(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            if ((Directory.Exists(current) || File.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Linked report paths are not supported: " + current);
    }

    private static void WriteAtomic(string path, string content)
    {
        RejectLinks(path);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(temporary, content, new UTF8Encoding(false)); File.Move(temporary, path, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
