using SonicRoute.BenchmarkLab.Scenarios;

namespace SonicRoute.BenchmarkLab.Core;

public sealed class MeasurementProtocol
{
    public const string CurrentRevision = "benchmarklab-2.0-unified-v1";
    public const string LegacyRevision12 = "benchmarklab-1.2-timeweighted-v1";

    public string Revision { get; set; } = CurrentRevision;
    public string Profile { get; set; } = "Standard";
    public string Tier { get; set; } = "";
    public List<string> Categories { get; set; } = new();
    public int SampleIntervalMs { get; set; }
    public Dictionary<string, ScenarioProtocol> Scenarios { get; set; } = new();

    public static MeasurementProtocol Create(
        IReadOnlyList<IBenchmarkScenario> scenarios,
        BenchmarkTier tier,
        double? duration,
        int interval,
        double? warmup = null,
        TestProfile profile = TestProfile.Standard,
        int? iterations = null,
        int? concurrency = null,
        int? loadScale = null,
        int? ruleCount = null,
        bool allowDesktopInteraction = false,
        string? targetDeviceSerial = null,
        string? targetHost = null) => new()
    {
        Profile = profile.ToString(),
        Tier = tier.ToString(),
        Categories = scenarios.Select(s => s.Category.ToString()).Distinct().ToList(),
        SampleIntervalMs = interval,
        Scenarios = scenarios.ToDictionary(s => s.Id, s => new ScenarioProtocol
        {
            Category = s.Category.ToString(),
            Methodology = s.Methodology.ToString(),
            DurationSeconds = duration ?? s.GetDurationSeconds(tier),
            WarmupSeconds = warmup ?? s.GetWarmupSeconds(tier),
            Iterations = iterations ?? s.GetDefaultIterations(profile),
            Concurrency = concurrency ?? s.GetDefaultConcurrency(profile),
            LoadScale = loadScale ?? s.GetDefaultLoadScale(profile),
            RuleCount = ruleCount,
            AllowDesktopInteraction = allowDesktopInteraction,
            TargetDeviceSerial = targetDeviceSerial,
            TargetHost = targetHost,
            Arguments = s is GenericProcessScenario generic ? generic.Arguments : "",
            Isolated = s.Id != "generic_process"
        })
    };

    public bool IsCompatibleWith(MeasurementProtocol? historical)
    {
        if (historical == null) return false;
        bool revisionOk = Revision == historical.Revision
            || (Revision == CurrentRevision && historical.Revision == LegacyRevision12);
        if (!revisionOk) return false;
        return Tier == historical.Tier
            && SampleIntervalMs == historical.SampleIntervalMs
            && Scenarios.All(entry => historical.Scenarios.TryGetValue(entry.Key, out var prior)
                && Math.Abs(entry.Value.DurationSeconds - prior.DurationSeconds) < 1e-6
                && Math.Abs(entry.Value.WarmupSeconds - prior.WarmupSeconds) < 1e-6
                && entry.Value.Arguments == prior.Arguments
                && entry.Value.Isolated == prior.Isolated
                && (historical.Revision == LegacyRevision12 || (
                    entry.Value.Iterations == prior.Iterations
                    && entry.Value.Concurrency == prior.Concurrency
                    && entry.Value.LoadScale == prior.LoadScale
                    && entry.Value.RuleCount == prior.RuleCount
                    && entry.Value.AllowDesktopInteraction == prior.AllowDesktopInteraction
                    && string.Equals(entry.Value.TargetDeviceSerial ?? "", prior.TargetDeviceSerial ?? "", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(entry.Value.TargetHost ?? "", prior.TargetHost ?? "", StringComparison.OrdinalIgnoreCase))));
    }
}

public sealed class ScenarioProtocol
{
    public string Category { get; set; } = "Performance";
    public string Methodology { get; set; } = "OsCounter";
    public double DurationSeconds { get; set; }
    public double WarmupSeconds { get; set; }
    public int Iterations { get; set; }
    public int Concurrency { get; set; }
    public int LoadScale { get; set; }
    public int? RuleCount { get; set; }
    public bool AllowDesktopInteraction { get; set; }
    public string? TargetDeviceSerial { get; set; }
    public string? TargetHost { get; set; }
    public string Arguments { get; set; } = "";
    public bool Isolated { get; set; }
}
