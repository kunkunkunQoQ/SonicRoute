using SonicRoute.BenchmarkLab.Core;

namespace SonicRoute.BenchmarkLab.Scenarios;

public sealed class BenchmarkPlan
{
    public string ToolVersion { get; set; } = MeasurementProtocol.CurrentToolVersion;
    public string Mode { get; set; } = "";
    public string Profile { get; set; } = "Standard";
    public List<string> Categories { get; set; } = new();
    public int Rounds { get; set; }
    /// <summary>Estimated runnable target launches including startup repeats and crash recovery. Excludes helper processes.</summary>
    public int TargetLaunchCount { get; set; }
    public int RunnableStepCount { get; set; }
    public int BlockedStepCount { get; set; }
    public double MeasurementSeconds { get; set; }
    public double WarmupSeconds { get; set; }
    public double CooldownSeconds { get; set; }
    public double PlannedSecondsExcludingStartupReadinessAndWorkloadOverruns => MeasurementSeconds + WarmupSeconds + CooldownSeconds;
    public bool DesktopInteractionRequired { get; set; }
    public bool DesktopInteractionAllowed { get; set; }
    public MeasurementProtocol Protocol { get; set; } = new();
    public List<PlannedRun> Runs { get; set; } = new();
    public List<ScenarioCapabilityStatus> Preconditions { get; set; } = new();
    public List<string> Warnings { get; set; } = new();

    public static bool RequiresDesktop(IBenchmarkScenario scenario) => scenario.DesktopImpact != DesktopImpactLevel.None;

    public static BenchmarkPlan Create(
        IReadOnlyList<IBenchmarkScenario> scenarios,
        BenchmarkTier tier,
        int rounds,
        double? duration,
        int interval,
        bool compare,
        bool historical,
        bool desktopAllowed,
        double? warmup = null,
        TestProfile profile = TestProfile.Standard,
        int? iterations = null,
        int? concurrency = null,
        int? loadScale = null,
        CapabilityReport? capabilities = null,
        int? ruleCount = null,
        string? targetDeviceSerial = null,
        string? targetHost = null)
    {
        var protocol = MeasurementProtocol.Create(scenarios, tier, duration, interval, warmup, profile, iterations, concurrency, loadScale);
        foreach (var sp in protocol.Scenarios.Values)
        {
            sp.RuleCount = ruleCount;
            sp.AllowDesktopInteraction = desktopAllowed;
            sp.TargetDeviceSerial = targetDeviceSerial;
            sp.TargetHost = targetHost;
        }

        var result = new BenchmarkPlan
        {
            Mode = !compare ? "run" : historical ? "historical" : "alternating",
            Profile = profile.ToString(),
            Categories = scenarios.Select(s => s.Category.ToString()).Distinct().ToList(),
            Rounds = rounds,
            Protocol = protocol,
            DesktopInteractionAllowed = desktopAllowed,
            DesktopInteractionRequired = scenarios.Any(RequiresDesktop)
        };

        var preconditionById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (capabilities != null)
        {
            foreach (var scenario in scenarios)
            {
                var status = CapabilityDetector.EvaluateScenario(scenario, capabilities, desktopAllowed);
                if (status.Status == "Supported" && RequiresDesktop(scenario) && !desktopAllowed)
                {
                    status.Status = "RequiresFlag";
                    status.Reason = "Desktop activity requires --allow-desktop-interaction.";
                }
                result.Preconditions.Add(status);
                preconditionById.Add(scenario.Id, status.Status);
                if (status.Status == "Unsupported")
                    result.Warnings.Add($"Scenario '{scenario.Id}' will be marked UNSUPPORTED: {status.Reason}");
            }
        }

        for (int round = 1; round <= rounds; round++)
        {
            foreach (var scenario in scenarios)
            {
                string[] sides = !compare || historical
                    ? new[] { "Candidate" }
                    : round % 2 == 1 ? new[] { "Baseline", "Candidate" } : new[] { "Candidate", "Baseline" };
                foreach (string side in sides)
                    result.Runs.Add(new PlannedRun
                    {
                        Order = result.Runs.Count + 1,
                        Round = round,
                        Side = side,
                        ScenarioId = scenario.Id,
                        Category = scenario.Category.ToString(),
                        Methodology = scenario.Methodology.ToString(),
                        RequiresTargetExecutable = scenario.RequiresTargetExecutable,
                        PreconditionStatus = preconditionById.GetValueOrDefault(scenario.Id,
                            RequiresDesktop(scenario) && !desktopAllowed ? "RequiresFlag" : "NotChecked"),
                        DurationSeconds = protocol.Scenarios[scenario.Id].DurationSeconds,
                        WarmupSeconds = protocol.Scenarios[scenario.Id].WarmupSeconds,
                        Iterations = protocol.Scenarios[scenario.Id].Iterations
                    });
            }
        }

        var runnable = result.Runs.Where(r => r.PreconditionStatus is not ("Unsupported" or "RequiresFlag")).ToArray();
        result.RunnableStepCount = runnable.Length;
        result.BlockedStepCount = result.Runs.Count - runnable.Length;
        result.TargetLaunchCount = runnable.Where(r => r.RequiresTargetExecutable).Sum(r => r.ScenarioId switch
        {
            "cold_warm_startup" => r.Iterations + 1,
            "config_crash_recovery" => 2,
            _ => 1
        });
        result.MeasurementSeconds = runnable.Sum(r => r.DurationSeconds);
        result.WarmupSeconds = runnable.Sum(r => r.WarmupSeconds);
        // Align cooldown estimate with actual delays in BenchmarkRunner (0.5s between steps)
        // and ComparisonRunner (0.6s after each side, 1.2s between A/B sides, 1.5s between rounds).
        result.CooldownSeconds = !compare || historical
            ? Math.Max(0, runnable.Length - 1) * 0.5
            : runnable.Length == 0 ? 0 : runnable.Length * 0.6 + runnable.Length / 2 * 1.2 + Math.Max(0, rounds - 1) * 1.5;

        if (result.BlockedStepCount > 0)
            result.Warnings.Add($"{result.BlockedStepCount} planned slots cannot run with the current preconditions and are excluded from the time and target estimates.");
        if (ruleCount.HasValue && scenarios.Count(s => s is RulesScalingScenario) > 1)
            result.Warnings.Add("A single --rule-count overrides every selected rules_scaling_* scenario. Select --feature rule-load or one scenario to measure the custom count once.");
        if (runnable.Any(r => r.PreconditionStatus == "NotChecked"))
            result.Warnings.Add("Some preconditions were not checked; the estimate assumes those slots can run.");
        if (rounds < 3) result.Warnings.Add("Fewer than three rounds: smoke evidence only; repeatability is not established.");
        else if (rounds < 5) result.Warnings.Add("Three/four rounds are exploratory; five or more predeclared rounds are recommended for a final decision.");
        if (protocol.Scenarios.Values.Any(s => s.WarmupSeconds < 2)) result.Warnings.Add("Warmup below two seconds may retain startup/JIT work; inspect readiness and do not describe it as cold-start latency.");
        if (protocol.Scenarios.Values.Any(s => s.Category == "Performance" && s.DurationSeconds < 10)) result.Warnings.Add("Short measurement windows cannot establish low idle CPU overhead; use longer windows and A/A controls.");
        if (protocol.Scenarios.Values.Any(s => s.DurationSeconds * 1000 < interval * 2)) result.Warnings.Add("Requested duration may yield fewer than three samples; reduce interval or lengthen the window.");
        if (result.DesktopInteractionRequired && !desktopAllowed) result.Warnings.Add("Execution requires --allow-desktop-interaction for the selected scenarios; preview starts no processes.");
        if (scenarios.Any(s => s.Id == "generic_process")) result.Warnings.Add("Generic targets follow their own startup behavior and are not isolated from user data or audio.");
        result.Warnings.Add("Time estimate excludes process startup/readiness, cleanup and workload overruns. No target is launched by plan.");
        return result;
    }
}

public sealed class PlannedRun
{
    public int Order { get; set; }
    public int Round { get; set; }
    public string Side { get; set; } = "";
    public string ScenarioId { get; set; } = "";
    public string Category { get; set; } = "Performance";
    public string Methodology { get; set; } = "";
    public bool RequiresTargetExecutable { get; set; }
    public string PreconditionStatus { get; set; } = "NotChecked";
    public double DurationSeconds { get; set; }
    public double WarmupSeconds { get; set; }
    public int Iterations { get; set; }
}
