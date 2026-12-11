namespace SonicRoute.BenchmarkLab.Scenarios;

public static class ScenarioRegistry
{
    private static readonly object _sync = new();
    private static readonly Dictionary<string, IBenchmarkScenario> _scenarios = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> _order = new();

    public static readonly string[] LegacyDistinctIds =
    {
        "idle_empty", "rules_scaling_1", "rules_scaling_10", "rules_scaling_100",
        "app_lifecycle_churn", "fast_foreground_switch", "long_delay_step",
        "rule_save_hotkeys", "schedule_rule_churn", "window_tray_transitions", "endurance_leak_trend"
    };

    static ScenarioRegistry()
    {
        // Performance (classic + expanded SonicRoute 2.01 coverage)
        Register(new ColdWarmStartupScenario());
        Register(new IdleEmptyScenario());
        Register(new RulesScalingScenario(1));
        Register(new RulesScalingScenario(10));
        Register(new RulesScalingScenario(100));

        Register(new AppLifecycleChurnScenario());
        Register(new FastForegroundSwitchScenario());
        Register(new LongDelayStepScenario());
        Register(new RuleSaveHotkeysScenario());
        Register(new ScheduleRuleChurnScenario());
        Register(new WindowTrayTransitionsScenario());
        Register(new UiRenderingInteractionScenario());
        Register(new AudioSessionDeviceMgmtScenario());
        Register(new AudioForwardingPerfScenario());
        Register(new AndroidSessionPerfScenario());
        Register(new ToolSelfOverheadScenario());
        Register(new GenericProcessScenario());

        // Stability
        Register(new EnduranceLeakTrendScenario());
        Register(new WindowLifecycleStressScenario());
        Register(new HighLoadScaleStressScenario());
        Register(new AudioForwardingStabilityScenario());
        Register(new AudioDeviceChurnRecoveryScenario());
        Register(new ConcurrentOpsCancellationScenario());
        Register(new ConfigCrashRecoveryScenario());
        Register(new AndroidReconnectStabilityScenario());

        // Latency
        Register(new StartupUiLatencyScenario());
        Register(new VolumeRoutingLatencyScenario());
        Register(new RuleCommandDispatchScenario());
        Register(new AudioForwardingLatencyScenario());
        Register(new AndroidTransportLatencyScenario());
        Register(new NetworkTransportLatencyScenario());
    }

    public static void Register(IBenchmarkScenario scenario)
    {
        lock (_sync)
        {
            if (!_scenarios.ContainsKey(scenario.Id)) _order.Add(scenario.Id);
            _scenarios[scenario.Id] = scenario;
        }
    }

    public static IBenchmarkScenario? GetById(string id)
    {
        if (id.Equals("target_absent", StringComparison.OrdinalIgnoreCase)) id = "rules_scaling_10";
        lock (_sync)
            return _scenarios.TryGetValue(id, out var scenario) ? scenario : null;
    }

    public static IReadOnlyList<IBenchmarkScenario> GetAll()
    {
        lock (_sync)
            return _order.Select(id => _scenarios[id]).ToList();
    }

    public static IReadOnlyList<IBenchmarkScenario> GetByCategories(
        IReadOnlyCollection<TestCategory> categories,
        TestProfile profile,
        BenchmarkModule moduleFilter = BenchmarkModule.All,
        bool includeDesktop = false,
        bool includeExternalHardware = false)
    {
        var snapshot = GetAll();
        bool effectiveIncludeHardware = includeExternalHardware || moduleFilter == BenchmarkModule.Android;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<IBenchmarkScenario>();

        foreach (var cat in categories.Distinct())
        {
            var eligible = snapshot.Where(s =>
                s.Category == cat
                && (s.DefaultProfiles.Count > 0 || moduleFilter == BenchmarkModule.Self && s.Module == BenchmarkModule.Self)
                && !string.Equals(s.Id, "generic_process", StringComparison.OrdinalIgnoreCase)
                && (includeDesktop || s.DesktopImpact == DesktopImpactLevel.None)
                && (effectiveIncludeHardware || !RequiresExternalHardware(s))).ToList();

            IEnumerable<IBenchmarkScenario> selected;
            if (moduleFilter != BenchmarkModule.All)
            {
                var modMatches = eligible.Where(s => s.Module == moduleFilter).ToList();
                if (profile is TestProfile.Light or TestProfile.Standard)
                {
                    var profileMatches = modMatches.Where(s => s.DefaultProfiles.Contains(profile)).ToList();
                    selected = profileMatches.Count > 0 ? profileMatches : modMatches;
                }
                else
                {
                    selected = modMatches;
                }
            }
            else if (profile is TestProfile.Light or TestProfile.Standard)
            {
                selected = eligible.Where(s => s.DefaultProfiles.Contains(profile));
            }
            else
            {
                selected = eligible;
            }

            foreach (var s in selected)
            {
                if (seen.Add(s.Id)) list.Add(s);
            }
        }

        return list;
    }

    public static bool IsCategorySuiteSpec(string suiteSpec)
    {
        if (string.IsNullOrWhiteSpace(suiteSpec)) return false;
        var tokens = suiteSpec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tokens.Length > 0 && tokens.All(t => t.ToLowerInvariant() is "performance" or "perf" or "stability" or "stab" or "latency" or "lat" or "all");
    }

    public static List<TestCategory> ParseCategorySuiteSpec(string suiteSpec)
    {
        var cats = new List<TestCategory>();
        foreach (string token in suiteSpec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (token.ToLowerInvariant())
            {
                case "performance" or "perf": cats.Add(TestCategory.Performance); break;
                case "stability" or "stab": cats.Add(TestCategory.Stability); break;
                case "latency" or "lat": cats.Add(TestCategory.Latency); break;
                case "all":
                    cats.Add(TestCategory.Performance);
                    cats.Add(TestCategory.Stability);
                    cats.Add(TestCategory.Latency);
                    break;
                default:
                    throw new ArgumentException($"Unknown test category/suite: '{token}'.");
            }
        }
        return cats.Distinct().ToList();
    }

    public static IReadOnlyList<IBenchmarkScenario> GetScenariosForSuite(
        string suiteName,
        BenchmarkModule moduleFilter = BenchmarkModule.All,
        TestProfile profile = TestProfile.Standard,
        bool includeDesktop = false,
        bool includeExternalHardware = false)
    {
        if (IsCategorySuiteSpec(suiteName))
            return GetByCategories(ParseCategorySuiteSpec(suiteName), profile, moduleFilter, includeDesktop, includeExternalHardware);

        List<IBenchmarkScenario> scenarios = suiteName.Trim().ToLowerInvariant() switch
        {
            "automation" or "optimization" => Pick("idle_empty", "rules_scaling_10", "rules_scaling_100", "app_lifecycle_churn", "fast_foreground_switch", "long_delay_step", "rule_save_hotkeys", "schedule_rule_churn").ToList(),
            "quick" => Pick("idle_empty", "rules_scaling_10").ToList(),
            "endurance" => Pick("idle_empty", "rules_scaling_100", "endurance_leak_trend").ToList(),
            "standard" => Pick("idle_empty", "rules_scaling_1", "rules_scaling_10", "rules_scaling_100", "app_lifecycle_churn", "window_tray_transitions").ToList(),
            _ => throw new ArgumentException($"Unknown suite '{suiteName}'. Use performance, stability, latency, all (comma-combinable) or legacy quick, standard, endurance, automation.")
        };

        if (!includeDesktop)
            scenarios = scenarios.Where(s => s.DesktopImpact == DesktopImpactLevel.None).ToList();

        bool effectiveIncludeHardware = includeExternalHardware || moduleFilter == BenchmarkModule.Android;
        if (!effectiveIncludeHardware)
            scenarios = scenarios.Where(s => !RequiresExternalHardware(s)).ToList();

        if (moduleFilter != BenchmarkModule.All)
            scenarios = scenarios.Where(s => s.Module == moduleFilter).ToList();

        return scenarios;
    }

    private static bool RequiresExternalHardware(IBenchmarkScenario scenario) =>
        scenario.RequiredCapabilities.Any(c => string.Equals(c, "adb_device", StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<IBenchmarkScenario> Pick(params string[] ids)
    {
        lock (_sync)
            return ids.Select(id => _scenarios.TryGetValue(id, out var s) ? s : null).Where(s => s != null).Cast<IBenchmarkScenario>().ToList();
    }
}
