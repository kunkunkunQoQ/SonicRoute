namespace SonicRoute.BenchmarkLab.Core;

public static class BaselinePolicy
{
    public static bool IsFresh(DateTime savedUtc, DateTime nowUtc, double maxAgeDays) => savedUtc != default
        && double.IsFinite(maxAgeDays) && maxAgeDays > 0
        && savedUtc <= nowUtc.AddMinutes(5) && nowUtc - savedUtc <= TimeSpan.FromDays(maxAgeDays);
}

public sealed class DecisionReadiness
{
    private static readonly HashSet<string> ShortWindowExemptScenarioIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "cold_warm_startup",
        "tool_self_overhead",
        "window_lifecycle_stress",
        "audio_device_churn_recovery",
        "concurrent_ops_cancellation",
        "config_crash_recovery",
        "android_reconnect_stability"
    };

    public bool RecommendedProtocolMet { get; set; }
    public int MinimumRounds { get; set; }
    public double ShortestWindowSeconds { get; set; }
    public List<string> Reasons { get; set; } = new();

    private static bool IsDurationBasedScenario(string scenarioId, ScenarioProtocol? protocol)
    {
        if (ShortWindowExemptScenarioIds.Contains(scenarioId))
            return false;
        if (protocol == null)
            return true;
        if (!double.IsFinite(protocol.DurationSeconds) || protocol.DurationSeconds <= 0)
            return false;
        if (string.Equals(protocol.Category, "Latency", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    public static DecisionReadiness Assess(Comparison.SuiteComparisonResult suite)
    {
        var result = new DecisionReadiness();
        var rounds = suite.BaselineRounds.Values.Concat(suite.CandidateRounds.Values).ToArray();
        result.MinimumRounds = rounds.Length > 0 ? rounds.Min(r => r.Count) : 0;
        var summaries = rounds.SelectMany(r => r).ToArray();

        var durationBasedSummaries = suite.BaselineRounds.Concat(suite.CandidateRounds)
            .Where(kvp => IsDurationBasedScenario(
                kvp.Key,
                suite.Protocol != null && suite.Protocol.Scenarios.TryGetValue(kvp.Key, out var sp) ? sp : null))
            .SelectMany(kvp => kvp.Value)
            .ToArray();

        result.ShortestWindowSeconds = durationBasedSummaries.Length > 0
            ? durationBasedSummaries.Min(s => s.DurationSeconds)
            : (summaries.Length > 0 ? summaries.Min(s => s.DurationSeconds) : 0);

        if (suite.Protocol == null) result.Reasons.Add("Missing measurement protocol.");
        if (suite.IsAaControl) result.Reasons.Add("A/A describes repeatability, not a product version decision.");
        if (suite.Scenarios.Any(s => !s.Unsupported && (!suite.BaselineRounds.ContainsKey(s.ScenarioId) || !suite.CandidateRounds.ContainsKey(s.ScenarioId))))
            result.Reasons.Add("Missing scenario rounds on one side.");
        if (result.MinimumRounds < 5) result.Reasons.Add("Fewer than five predeclared rounds per side; exploratory or smoke evidence.");
        if (durationBasedSummaries.Length > 0 && result.ShortestWindowSeconds < 29)
            result.Reasons.Add("Less than a 30-second requested window on duration-based scenarios (one-second scheduling tolerance).");
        if (suite.Protocol == null || suite.Protocol.Scenarios.Count == 0 || suite.Protocol.Scenarios.Any(s => IsDurationBasedScenario(s.Key, s.Value) && s.Value.WarmupSeconds < 1.5))
            result.Reasons.Add("Warmup below 1.5 seconds or missing.");
        if (!suite.SourceFilesUnchanged || suite.Runs.Any(r => !r.Result.Success && r.Result.ExecutionState != ScenarioExecutionState.Unsupported))
            result.Reasons.Add("Source identity or workload failed.");
        if (suite.Runs.Any(r => r.Result.ExecutionState == ScenarioExecutionState.Unsupported))
            result.Reasons.Add("One or more scenarios were unsupported in this environment.");
        if (summaries.Any(s => !s.MeasurementValid || s.SamplingQuality?.SuitableForComparison != true))
            result.Reasons.Add("Missing/unsuitable per-round measurement quality.");
        if (suite.OverallVerdict == Comparison.OverallVerdict.Inconclusive)
            result.Reasons.Add("Statistical result or historical comparability is inconclusive.");
        result.RecommendedProtocolMet = result.Reasons.Count == 0;
        return result;
    }
}
