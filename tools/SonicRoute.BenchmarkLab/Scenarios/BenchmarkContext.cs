using SonicRoute.BenchmarkLab.Core;

namespace SonicRoute.BenchmarkLab.Scenarios;

public enum BenchmarkTier
{
    Quick,
    Standard,
    Endurance
}

public enum TestProfile
{
    Light,
    Standard,
    Full,
    Custom
}

public enum TestCategory
{
    Performance,
    Stability,
    Latency
}

public enum BenchmarkModule
{
    All,
    General,
    Automation,
    Hotkey,
    Ui,
    Audio,
    Forwarding,
    Android,
    Network,
    Self
}

public enum DesktopImpactLevel
{
    None,
    Window,
    Foreground,
    GlobalHotkey
}

public sealed class ScenarioParameterSpec
{
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = "number"; // number | integer | string | boolean
    public string DefaultValue { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

public sealed class BenchmarkContext
{
    public string TargetExecutable { get; set; } = string.Empty;
    public TestProfile Profile { get; set; } = TestProfile.Standard;
    public BenchmarkTier Tier { get; set; } = BenchmarkTier.Standard;
    public double? CustomDurationSeconds { get; set; }
    public double? CustomWarmupSeconds { get; set; }
    public int? CustomIterations { get; set; }
    public int? CustomConcurrency { get; set; }
    public int? CustomLoadScale { get; set; }
    public int? CustomRuleCount { get; set; }
    public int? ScenarioTimeoutSeconds { get; set; }
    public int SampleIntervalMs { get; set; } = 200;
    public bool AllowDesktopInteraction { get; set; }
    public string? TargetDeviceSerial { get; set; }
    public string? TargetHost { get; set; }
    public string? SourceEndpoint { get; set; }
    public string? SinkEndpoints { get; set; }
    public bool SkipReferenceChain { get; set; }
    public bool ExperimentalEndpointLoopback { get; set; }
    public bool InSourceLoopback { get; set; }
    public CapabilityReport? Capabilities { get; set; }
    public CancellationToken CancellationToken { get; set; } = CancellationToken.None;
    public Dictionary<string, string> EnvironmentVariables { get; set; } = new();
    public Action<string>? LogMessage { get; set; }
    public Action<ProcessSample>? OnLiveSample { get; set; }

    public void Log(string message) => LogMessage?.Invoke(message);

    internal BenchmarkContext WithCancellationToken(CancellationToken token) => new()
    {
        TargetExecutable = TargetExecutable,
        Profile = Profile,
        Tier = Tier,
        CustomDurationSeconds = CustomDurationSeconds,
        CustomWarmupSeconds = CustomWarmupSeconds,
        CustomIterations = CustomIterations,
        CustomConcurrency = CustomConcurrency,
        CustomLoadScale = CustomLoadScale,
        CustomRuleCount = CustomRuleCount,
        ScenarioTimeoutSeconds = ScenarioTimeoutSeconds,
        SampleIntervalMs = SampleIntervalMs,
        AllowDesktopInteraction = AllowDesktopInteraction,
        TargetDeviceSerial = TargetDeviceSerial,
        TargetHost = TargetHost,
        SourceEndpoint = SourceEndpoint,
        SinkEndpoints = SinkEndpoints,
        SkipReferenceChain = SkipReferenceChain,
        ExperimentalEndpointLoopback = ExperimentalEndpointLoopback,
        InSourceLoopback = InSourceLoopback,
        Capabilities = Capabilities,
        CancellationToken = token,
        EnvironmentVariables = EnvironmentVariables,
        LogMessage = LogMessage,
        OnLiveSample = OnLiveSample
    };
}

public sealed class ScenarioResult
{
    public DateTime StartedUtc { get; set; }
    public DateTime CompletedUtc { get; set; }
    public int SampleIntervalMs { get; set; }
    public string ScenarioId { get; set; } = string.Empty;
    public string ScenarioName { get; set; } = string.Empty;
    public TestCategory Category { get; set; } = TestCategory.Performance;
    public BenchmarkModule Module { get; set; } = BenchmarkModule.General;
    public LatencyMeasurementMethod Methodology { get; set; } = LatencyMeasurementMethod.OsProxy;
    public ScenarioExecutionState ExecutionState { get; set; } = ScenarioExecutionState.Completed;
    public string TargetPath { get; set; } = string.Empty;
    public string TargetVersion { get; set; } = string.Empty;
    public TestProfile Profile { get; set; } = TestProfile.Standard;
    public BenchmarkTier Tier { get; set; }
    public double DurationSeconds { get; set; }
    public double WarmupSeconds { get; set; }
    public ProcessMetricSummary Metrics { get; set; } = new();
    public LatencyReport? Latency { get; set; }
    public StabilityReport? Stability { get; set; }
    public IReadOnlyList<ProcessSample> Timeseries { get; set; } = Array.Empty<ProcessSample>();
    public Dictionary<string, object> Observations { get; set; } = new();
    public bool Success { get; set; } = true;
    public string? ErrorMessage { get; set; }
    public List<string> MissingCapabilities { get; set; } = new();
}

public interface IBenchmarkScenario
{
    string Id { get; }
    string Name { get; }
    string Description { get; }
    TestCategory Category { get; }
    BenchmarkModule Module { get; }
    DesktopImpactLevel DesktopImpact { get; }
    LatencyMeasurementMethod Methodology { get; }
    IReadOnlyList<string> RequiredCapabilities { get; }
    IReadOnlyList<string> Tags { get; }
    IReadOnlyList<ScenarioParameterSpec> Parameters { get; }
    IReadOnlyList<TestProfile> DefaultProfiles => new[] { TestProfile.Standard, TestProfile.Full };
    bool RequiresTargetExecutable => true;

    double GetDurationSeconds(BenchmarkTier tier);
    double GetWarmupSeconds(BenchmarkTier tier) => 2.0;
    int GetDefaultIterations(TestProfile profile) => profile switch
    {
        TestProfile.Light => 5,
        TestProfile.Standard => 15,
        TestProfile.Full => 40,
        _ => 15
    };
    int GetDefaultConcurrency(TestProfile profile) => profile switch
    {
        TestProfile.Light => 2,
        TestProfile.Standard => 4,
        TestProfile.Full => 8,
        _ => 4
    };
    int GetDefaultLoadScale(TestProfile profile) => profile switch
    {
        TestProfile.Light => 2,
        TestProfile.Standard => 4,
        TestProfile.Full => 8,
        _ => 4
    };

    Task<ScenarioResult> RunAsync(BenchmarkContext context);
}
