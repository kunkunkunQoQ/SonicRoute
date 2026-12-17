using System.Reflection;
using SonicRoute.BenchmarkLab.Scenarios;

namespace SonicRoute.BenchmarkLab.Core;

public sealed class MeasurementProtocol
{
    public const string CurrentRevision = "benchmarklab-2.2-calibrated-v4";
    public static string CurrentToolVersion { get; } = ResolveToolVersion();

    private static string ResolveToolVersion()
    {
        var asm = typeof(MeasurementProtocol).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            var clean = (plus > 0 ? info[..plus] : info).Trim();
            if (!string.IsNullOrWhiteSpace(clean))
                return clean;
        }
        var ver = asm.GetName().Version;
        return ver != null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "2.2.0";
    }

    public string Revision { get; set; } = "";
    public string Profile { get; set; } = "";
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
        Revision = CurrentRevision,
        Profile = profile.ToString(),
        Tier = tier.ToString(),
        Categories = scenarios.Select(s => s.Category.ToString()).Distinct().ToList(),
        SampleIntervalMs = interval,
        Scenarios = scenarios.ToDictionary(s => s.Id, s => new ScenarioProtocol
        {
            Category = s.Category.ToString(),
            Methodology = s.Methodology.ToString(),
            Semantics = ScenarioSemantics(s.Id),
            DurationSeconds = s.Id == "cold_warm_startup" ? ColdWarmStartupScenario.PostReadyWindowMs(interval) / 1000d
                : EffectiveDuration(s.Id, duration ?? s.GetDurationSeconds(tier), duration.HasValue),
            WarmupSeconds = s.Id switch
            {
                "cold_warm_startup" or "network_transport_latency" or "android_transport_latency" => 0,
                "tool_self_overhead" => 0.3,
                _ => warmup ?? s.GetWarmupSeconds(tier)
            },
            Iterations = Math.Max(MinimumOperations(s.Id), iterations ?? s.GetDefaultIterations(profile)),
            Concurrency = s.Id switch
            {
                "concurrent_ops_cancellation" => Math.Clamp(concurrency ?? s.GetDefaultConcurrency(profile), 2, 12),
                "high_load_scale_stress" => Math.Clamp(concurrency ?? s.GetDefaultConcurrency(profile), 2, 8),
                _ => concurrency ?? s.GetDefaultConcurrency(profile)
            },
            LoadScale = loadScale ?? s.GetDefaultLoadScale(profile),
            RuleCount = ruleCount,
            AllowDesktopInteraction = allowDesktopInteraction,
            TargetDeviceSerial = targetDeviceSerial,
            TargetHost = targetHost,
            Arguments = s is GenericProcessScenario generic ? generic.Arguments : "",
            Isolated = s.Id != "generic_process"
        })
    };

    private static double EffectiveDuration(string id, double seconds, bool custom) => id switch
    {
        "tool_self_overhead" => Math.Clamp(seconds, 2, custom ? 600 : 15),
        "audio_forwarding_perf" => Math.Max(4, seconds),
        "audio_forwarding_stability" or "long_delay_step" => Math.Max(6, seconds),
        "high_load_scale_stress" => Math.Max(5, seconds),
        "window_tray_transitions" => Math.Max(4.5, seconds),
        "config_crash_recovery" => Math.Clamp(seconds, 1.2, 5),
        _ => seconds
    };

    private static int MinimumOperations(string id) => id switch
    {
        "network_transport_latency" => 8,
        "android_transport_latency" or "android_reconnect_stability" or "volume_routing_latency" => 5,
        "audio_forwarding_latency" or "audio_device_churn_recovery" or "concurrent_ops_cancellation" => 4,
        "startup_ui_latency" => 3,
        "window_lifecycle_stress" => 2,
        _ => 1
    };

    public bool IsCompatibleWith(MeasurementProtocol? historical)
    {
        if (historical == null) return false;
        bool revisionOk = Revision == CurrentRevision && Revision == historical.Revision && !string.IsNullOrEmpty(Profile) && Profile == historical.Profile;
        if (!revisionOk) return false;
        return Tier == historical.Tier
            && SampleIntervalMs == historical.SampleIntervalMs
            && Scenarios is { Count: > 0 }
            && historical.Scenarios != null
            && Scenarios.All(entry => historical.Scenarios.TryGetValue(entry.Key, out var prior)
                && entry.Value != null
                && prior != null
                // The scenario id alone does not identify its measurement method.
                // Compare these labels even for legacy protocols that omitted newer controls.
                && SameRecordedLabel(entry.Value.Category, prior.Category)
                && SameRecordedLabel(entry.Value.Methodology, prior.Methodology)
                && string.Equals(entry.Value.Semantics, prior.Semantics, StringComparison.Ordinal)
                && Math.Abs(entry.Value.DurationSeconds - prior.DurationSeconds) < 1e-6
                && Math.Abs(entry.Value.WarmupSeconds - prior.WarmupSeconds) < 1e-6
                && entry.Value.Arguments == prior.Arguments
                && entry.Value.Isolated == prior.Isolated
                && (
                    entry.Value.Iterations == prior.Iterations
                    && entry.Value.Concurrency == prior.Concurrency
                    && entry.Value.LoadScale == prior.LoadScale
                    && entry.Value.RuleCount == prior.RuleCount
                    && entry.Value.AllowDesktopInteraction == prior.AllowDesktopInteraction
                    && string.Equals(entry.Value.TargetDeviceSerial ?? "", prior.TargetDeviceSerial ?? "", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(entry.Value.TargetHost ?? "", prior.TargetHost ?? "", StringComparison.OrdinalIgnoreCase)));
    }

    private static string? ScenarioSemantics(string id) => id switch
    {
        "cold_warm_startup" => "fresh-profile-rule-reply-post-ready-v3",
        "idle_empty" or "target_absent" or "endurance_leak_trend" => "pre-diagnostic-process-window-v2",
        _ when id.StartsWith("rules_scaling_", StringComparison.Ordinal) => "pre-diagnostic-process-window-v2",
        "audio_forwarding_latency" => "calibrated-chirp-qpc-staged-v6",
        "android_transport_latency" or "network_transport_latency" => "bounded-transport-evidence-v2",
        "startup_ui_latency" => "owner-ipc-and-wm-null-v3",
        _ => "calibrated-window-v3"
    };

    private static bool SameRecordedLabel(string? actual, string? historical) =>
        !string.IsNullOrWhiteSpace(actual) && string.Equals(actual, historical, StringComparison.Ordinal);
}

public sealed class ScenarioProtocol
{
    // Deserializing an absent label must not invent compatibility evidence.
    public string Category { get; set; } = "";
    public string Methodology { get; set; } = "";
    public string? Semantics { get; set; }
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
