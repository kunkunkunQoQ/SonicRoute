namespace SonicRoute.BenchmarkLab.Scenarios;

/// <summary>
/// Resolves both BenchmarkLab 2.0 orthogonal Profile (--profile) x Scope (--suite/--scenario)
/// and legacy 1.2 --mode / --feature selectors without breaking backward compatibility.
/// </summary>
public static class TestModes
{
    public static readonly IReadOnlyDictionary<string, string[]> Features = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["idle"] = new[] { "idle_empty" },
        ["startup"] = new[] { "cold_warm_startup", "startup_ui_latency" },
        ["rules"] = new[] { "rules_scaling_1", "rules_scaling_10", "rules_scaling_100" },
        ["rule-load"] = new[] { "rules_scaling_10" },
        ["rule-command"] = new[] { RuleCommandDispatchScenario.ScenarioId },
        ["process"] = new[] { "app_lifecycle_churn" },
        ["foreground"] = new[] { "fast_foreground_switch" },
        ["delay"] = new[] { "long_delay_step" },
        ["hotkeys"] = new[] { "rule_save_hotkeys" },
        ["schedule"] = new[] { "schedule_rule_churn" },
        ["window"] = new[] { "window_tray_transitions", "ui_rendering_interaction" },
        ["ui"] = new[] { "window_tray_transitions", "ui_rendering_interaction", "window_lifecycle_stress" },
        ["audio"] = new[] { "audio_session_device_mgmt", "volume_routing_latency", "audio_device_churn_recovery" },
        ["forwarding"] = new[] { "audio_forwarding_perf", "audio_forwarding_stability", "audio_forwarding_latency" },
        ["android"] = new[] { "android_session_perf", "android_reconnect_stability", "android_transport_latency" },
        ["network"] = new[] { "network_transport_latency" },
        ["stability"] = new[] { "endurance_leak_trend", "high_load_scale_stress", "concurrent_ops_cancellation", "config_crash_recovery" },
        ["endurance"] = new[] { "endurance_leak_trend" },
        ["self"] = new[] { "tool_self_overhead" }
    };

    public static TestProfile ResolveProfile(Dictionary<string, string> options)
    {
        if (options.TryGetValue("profile", out var profileText))
        {
            return profileText.Trim().ToLowerInvariant() switch
            {
                "light" => TestProfile.Light,
                "standard" => TestProfile.Standard,
                "full" => TestProfile.Full,
                "custom" => TestProfile.Custom,
                _ => throw new ArgumentException($"Unknown --profile '{profileText}'. Supported: light, standard, full, custom.")
            };
        }

        if (options.TryGetValue("mode", out var modeText))
        {
            return modeText.Trim().ToLowerInvariant() switch
            {
                "light" => TestProfile.Light,
                "full" => TestProfile.Full,
                "targeted" => TestProfile.Standard,
                _ => TestProfile.Standard
            };
        }

        if (options.TryGetValue("suite", out var suiteText))
        {
            string s = suiteText.Trim().ToLowerInvariant();
            if (s == "quick") return TestProfile.Light;
            if (s == "endurance") return TestProfile.Full;
        }

        return TestProfile.Standard;
    }

    public static BenchmarkTier ProfileToTier(TestProfile profile, string? suiteHint = null)
    {
        if (!string.IsNullOrWhiteSpace(suiteHint))
        {
            string s = suiteHint.Trim().ToLowerInvariant();
            if (s == "quick") return BenchmarkTier.Quick;
            if (s == "endurance") return BenchmarkTier.Endurance;
        }
        return profile switch
        {
            TestProfile.Light => BenchmarkTier.Quick,
            TestProfile.Full => BenchmarkTier.Endurance,
            _ => BenchmarkTier.Standard
        };
    }

    public static void Apply(Dictionary<string, string> options, bool isCompare = false)
    {
        // New orthogonal --profile handling (can freely combine with --suite performance,stability,latency and --scenario)
        if (options.ContainsKey("profile"))
        {
            if (options.ContainsKey("mode"))
                throw new ArgumentException("Use either --profile (v2.0) or legacy --mode, not both.");

            var profile = ResolveProfile(options);
            ApplyProfileDefaults(options, profile, isCompare);
            return;
        }

        // Legacy 1.2 --mode handling (preserved verbatim for backward compatibility)
        if (!options.TryGetValue("mode", out var mode))
        {
            if (options.ContainsKey("feature"))
                throw new ArgumentException("--feature requires --mode targeted or --profile (or use verify --feature for tool checks).");
            return;
        }

        mode = mode.ToLowerInvariant();
        if (mode is not ("targeted" or "light" or "full"))
            throw new ArgumentException("--mode must be targeted, light or full.");
        if (options.ContainsKey("suite") || options.ContainsKey("module"))
            throw new ArgumentException("Use either --mode or the --suite/--module selectors, not both.");
        if (mode != "targeted" && (options.ContainsKey("feature") || options.ContainsKey("scenario")))
            throw new ArgumentException("Custom --feature/--scenario selection belongs to --mode targeted (or use --profile).");

        if (mode == "targeted")
        {
            if (options.TryGetValue("feature", out var feature))
            {
                if (options.ContainsKey("scenario")) throw new ArgumentException("Choose --feature or --scenario, not both.");
                options["scenario"] = string.Join(',', ExpandConfiguredFeatureSpec(options, feature, "performance feature"));
            }
            else if (!options.ContainsKey("scenario"))
                throw new ArgumentException("Targeted mode requires --feature <names> or --scenario <ids>.");
        }
        else if (mode == "light")
        {
            options["scenario"] = "idle_empty,rules_scaling_10";
        }
        else
        {
            // Preserve each distinct classic workload once when legacy --mode full is invoked
            options["scenario"] = string.Join(',', ScenarioRegistry.LegacyDistinctIds);
        }

        options["suite"] = mode == "light" ? "quick" : "standard";
        options.TryAdd("rounds", mode == "light" ? "1" : mode == "full" ? "7" : "5");
        options.TryAdd("duration", mode == "light" ? "3" : mode == "full" ? "60" : "30");
        options.TryAdd("warmup", mode == "light" ? "2" : "5");
        if (mode == "full" && int.TryParse(options["rounds"], out int rounds) && rounds < 3)
            throw new ArgumentException("Full mode requires at least three rounds; use light for smoke testing.");
    }

    public static IReadOnlyList<string> ExpandFeatureSpec(string featureSpec, string label = "feature")
    {
        var items = featureSpec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Length == 0)
            throw new ArgumentException($"--feature requires at least one feature name. Supported: {string.Join(", ", Features.Keys)}");

        var ids = new List<string>();
        foreach (var item in items)
        {
            if (!Features.TryGetValue(item, out var mapped))
                throw new ArgumentException($"Unknown {label}: {item}. Supported: {string.Join(", ", Features.Keys)}");
            ids.AddRange(mapped);
        }
        return ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> ExpandConfiguredFeatureSpec(
        Dictionary<string, string> options, string feature, string label = "feature")
    {
        var ids = ExpandFeatureSpec(feature, label);
        if (!options.ContainsKey("rule-count")) return ids;
        // With one count override, the 1/10/100 presets produce precisely the
        // same workload. Keep one generic preset and the other distinct tests.
        return ids.Select(id => ScenarioRegistry.GetById(id) is RulesScalingScenario ? "rules_scaling_10" : id)
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static void ApplyProfileDefaults(Dictionary<string, string> options, TestProfile profile, bool isCompare)
    {
        if (options.TryGetValue("feature", out var feature) && !string.IsNullOrWhiteSpace(feature))
        {
            if (options.TryGetValue("scenario", out var existingScenario) && !string.IsNullOrWhiteSpace(existingScenario))
                throw new ArgumentException("Choose --feature or --scenario, not both.");
            options["scenario"] = string.Join(',', ExpandConfiguredFeatureSpec(options, feature));
        }

        // Only default rounds here; duration, warmup, iterations, concurrency, and load-scale fall back
        // to each scenario's own GetDurationSeconds/GetWarmupSeconds/GetDefault* overrides so scenario-specific
        // defaults (e.g. endurance_leak_trend 8/25/60s) are never clobbered by flat profile injections.
        switch (profile)
        {
            case TestProfile.Light:
                options.TryAdd("rounds", "1");
                break;
            case TestProfile.Standard:
                options.TryAdd("rounds", isCompare ? "3" : "2");
                break;
            case TestProfile.Full:
                options.TryAdd("rounds", isCompare ? "5" : "3");
                break;
            case TestProfile.Custom:
                options.TryAdd("rounds", isCompare ? "3" : "1");
                break;
        }
    }
}
