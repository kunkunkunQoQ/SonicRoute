using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SonicRoute.BenchmarkLab.Scenarios;

namespace SonicRoute.BenchmarkLab.Core;

/// <summary>
/// Declarative JSON configuration file for repeatable AI &amp; human benchmark executions
/// (`--config benchmark.json`), shared between CLI and Studio GUI.
/// </summary>
public sealed class BenchmarkRunConfig
{
    public string Schema { get; set; } = "BenchmarkLab.Config.v2";
    public string Command { get; set; } = "run"; // run | compare
    public bool AaControl { get; set; }
    public string? Baseline { get; set; }
    public string? Candidate { get; set; }
    public string? Target { get; set; }

    public string Profile { get; set; } = "standard"; // light | standard | full | custom
    public List<string> Suites { get; set; } = new(); // performance | stability | latency | legacy suites
    public List<string> Features { get; set; } = new();
    public List<string> Scenarios { get; set; } = new();
    public string Module { get; set; } = "all";

    public int? Rounds { get; set; }
    public double? DurationSeconds { get; set; }
    public double? WarmupSeconds { get; set; }
    public int? SampleIntervalMs { get; set; }
    public int? Iterations { get; set; }
    public int? Concurrency { get; set; }
    public int? LoadScale { get; set; }
    public int? RuleCount { get; set; }
    public int? ScenarioTimeoutSeconds { get; set; }

    public string? TargetDeviceSerial { get; set; }
    public string? TargetHost { get; set; }
    public string? SourceEndpoint { get; set; }
    public string? SinkEndpoints { get; set; }
    public bool SkipReferenceChain { get; set; }
    public bool ExperimentalEndpointLoopback { get; set; }
    public bool InSourceLoopback { get; set; }
    public string? GenericArgs { get; set; }
    public bool AllowDesktopInteraction { get; set; }
    public bool ExportCsv { get; set; }
    public string? SaveBaseline { get; set; }
    public string? OutputDirectory { get; set; }

    public double ThresholdCpuPercent { get; set; } = 5.0;
    public double ThresholdMemPercent { get; set; } = 10.0;
    public double ThresholdLatencyPercent { get; set; } = 15.0;
    public double BaselineMaxAgeDays { get; set; } = 7.0;

    public static BenchmarkRunConfig Load(string path)
    {
        if (!CapabilityDetector.IsSafeLocalTargetPath(path))
            throw new ArgumentException("Unsafe configuration file path: " + path, nameof(path));
        if (!File.Exists(path)) throw new FileNotFoundException("Configuration file not found.", path);
        var opts = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };
        opts.Converters.Add(new JsonStringEnumConverter());
        return JsonSerializer.Deserialize<BenchmarkRunConfig>(File.ReadAllText(path), opts)
            ?? throw new ArgumentException("Invalid or empty benchmark configuration JSON.");
    }

    public string BuildCliCommand()
    {
        var parts = new List<string> { "SonicRoute.BenchmarkLab" };
        bool isCompare = string.Equals(Command, "compare", StringComparison.OrdinalIgnoreCase);
        parts.Add(isCompare ? "compare" : "run");

        if (isCompare)
        {
            if (AaControl) parts.Add("--aa");
            else if (!string.IsNullOrWhiteSpace(Baseline)) parts.AddRange(["--baseline", Quote(Baseline)]);
            if (!string.IsNullOrWhiteSpace(Candidate)) parts.AddRange(["--candidate", Quote(Candidate)]);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(Target)) parts.AddRange(["--target", Quote(Target)]);
        }

        if (!string.IsNullOrWhiteSpace(Profile)) parts.AddRange(["--profile", Quote(Profile.ToLowerInvariant())]);
        if (Suites is { Count: > 0 }) parts.AddRange(["--suite", Quote(string.Join(',', Suites))]);
        if (Features is { Count: > 0 }) parts.AddRange(["--feature", Quote(string.Join(',', Features))]);
        if (Scenarios is { Count: > 0 }) parts.AddRange(["--scenario", Quote(string.Join(',', Scenarios))]);
        if (!string.IsNullOrWhiteSpace(Module) && !Module.Equals("all", StringComparison.OrdinalIgnoreCase))
            parts.AddRange(["--module", Quote(Module)]);
        if (Rounds.HasValue) parts.AddRange(["--rounds", Rounds.Value.ToString(CultureInfo.InvariantCulture)]);
        if (DurationSeconds.HasValue) parts.AddRange(["--duration", DurationSeconds.Value.ToString(CultureInfo.InvariantCulture)]);
        if (WarmupSeconds.HasValue) parts.AddRange(["--warmup", WarmupSeconds.Value.ToString(CultureInfo.InvariantCulture)]);
        if (SampleIntervalMs.HasValue) parts.AddRange(["--interval", SampleIntervalMs.Value.ToString(CultureInfo.InvariantCulture)]);
        if (Iterations.HasValue) parts.AddRange(["--iterations", Iterations.Value.ToString(CultureInfo.InvariantCulture)]);
        if (Concurrency.HasValue) parts.AddRange(["--concurrency", Concurrency.Value.ToString(CultureInfo.InvariantCulture)]);
        if (LoadScale.HasValue) parts.AddRange(["--load-scale", LoadScale.Value.ToString(CultureInfo.InvariantCulture)]);
        if (RuleCount.HasValue) parts.AddRange(["--rule-count", RuleCount.Value.ToString(CultureInfo.InvariantCulture)]);
        if (ScenarioTimeoutSeconds.HasValue) parts.AddRange(["--timeout", ScenarioTimeoutSeconds.Value.ToString(CultureInfo.InvariantCulture)]);
        if (!string.IsNullOrWhiteSpace(TargetDeviceSerial)) parts.AddRange(["--device", Quote(TargetDeviceSerial)]);
        if (!string.IsNullOrWhiteSpace(TargetHost)) parts.AddRange(["--host", Quote(TargetHost)]);
        if (!string.IsNullOrWhiteSpace(SourceEndpoint)) parts.AddRange(["--source-endpoint", Quote(SourceEndpoint)]);
        if (!string.IsNullOrWhiteSpace(SinkEndpoints)) parts.AddRange(["--sink-endpoints", Quote(SinkEndpoints)]);
        if (SkipReferenceChain) parts.Add("--skip-reference-chain");
        if (ExperimentalEndpointLoopback) parts.Add("--endpoint-loopback");
        if (InSourceLoopback) parts.Add("--in-source-loopback");
        if (!string.IsNullOrWhiteSpace(GenericArgs)) parts.AddRange(["--args", Quote(GenericArgs)]);
        if (AllowDesktopInteraction) parts.Add("--allow-desktop-interaction");
        if (ExportCsv) parts.Add("--csv");
        if (!isCompare && !string.IsNullOrWhiteSpace(SaveBaseline)) parts.AddRange(["--save-baseline", Quote(SaveBaseline)]);
        if (!string.IsNullOrWhiteSpace(OutputDirectory)) parts.AddRange(["--output", Quote(OutputDirectory)]);
        if (isCompare)
        {
            if (Math.Abs(ThresholdCpuPercent - 5.0) > 1e-9) parts.AddRange(["--threshold-cpu", ThresholdCpuPercent.ToString(CultureInfo.InvariantCulture)]);
            if (Math.Abs(ThresholdMemPercent - 10.0) > 1e-9) parts.AddRange(["--threshold-mem", ThresholdMemPercent.ToString(CultureInfo.InvariantCulture)]);
            if (Math.Abs(ThresholdLatencyPercent - 15.0) > 1e-9) parts.AddRange(["--threshold-latency", ThresholdLatencyPercent.ToString(CultureInfo.InvariantCulture)]);
            if (Math.Abs(BaselineMaxAgeDays - 7.0) > 1e-9) parts.AddRange(["--baseline-max-age-days", BaselineMaxAgeDays.ToString(CultureInfo.InvariantCulture)]);
        }

        return string.Join(' ', parts);
    }

    private static string Quote(string v)
    {
        if (string.IsNullOrEmpty(v)) return "\"\"";
        bool needsQuotes = false;
        foreach (char c in v)
        {
            if (char.IsWhiteSpace(c) || c is '&' or '(' or ')' or '^' or '|' or ';' or '<' or '>' or '$' or '`' or '\'' or '"' or '%' or '!')
            {
                needsQuotes = true;
                break;
            }
        }
        if (!needsQuotes) return v;

        var sb = new StringBuilder(v.Length + 4);
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in v)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(c);
            }
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }
}
