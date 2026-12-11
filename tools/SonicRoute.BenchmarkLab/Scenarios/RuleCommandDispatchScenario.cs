using System.Diagnostics;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Core;

namespace SonicRoute.BenchmarkLab.Scenarios;

/// <summary>Exercises the Native RuleCommand endpoint without an audio fixture or a physical trigger.</summary>
public sealed class RuleCommandDispatchScenario : BaseLatencyScenario
{
    public const string ScenarioId = "rule_command_dispatch";
    private const string SeriesName = "RuleCommand to Flushed History (Absent Application)";

    public override string Id => ScenarioId;
    public override string Name => "Rule Command & Execution History";
    public override string Description => "Measures the native rule-command round trip, including the history flush, using an intentionally absent application. It does not measure audible changes, scheduled triggers or hotkeys.";
    public override BenchmarkModule Module => BenchmarkModule.Automation;
    // Explicit feature only: this is a different path from passive rule-scaling and real audio fixtures.
    public override IReadOnlyList<TestProfile> DefaultProfiles => Array.Empty<TestProfile>();
    public override IReadOnlyList<string> RequiredCapabilities => new[] { "os_process_counters", "sonic_route_isolation", "native_control_ipc" };
    public override IReadOnlyList<string> Tags => new[] { "rule", "automation", "ipc", "history" };
    public override IReadOnlyList<ScenarioParameterSpec> Parameters => new[]
    {
        new ScenarioParameterSpec { Name = "duration", Type = "number", DefaultValue = "12", Description = "Elapsed measurement window in seconds" },
        new ScenarioParameterSpec { Name = "warmup", Type = "number", DefaultValue = "3", Description = "Target warmup in seconds" },
        new ScenarioParameterSpec { Name = "iterations", Type = "integer", DefaultValue = "15", Description = "Number of explicit RuleCommand requests" }
    };

    public override async Task<ScenarioResult> RunAsync(BenchmarkContext context)
    {
        var token = context.CancellationToken;
        using var sandbox = new SonicRouteSandbox();
        var control = sandbox.CreateControlClient(context.TargetExecutable);
        // PopulateRules uses a random, absent SetAppVolume target. An absent
        // trigger app also prevents any unsolicited executions of this rule.
        sandbox.PopulateRules(1, triggerAppName: sandbox.MissingTarget);
        double warmup = ResolveWarmup(context);
        double window = ResolveDuration(context);
        int iterations = ResolveIterations(context);

        using var monitor = LaunchWithLiveStream(context, context.TargetExecutable, "", sandbox.EnvironmentVariables);
        await sandbox.VerifyReadyAsync(monitor, token).ConfigureAwait(false);
        await Task.Delay(TimeSpan.FromSeconds(warmup), token).ConfigureAwait(false);
        var before = await sandbox.TryProbeNativeStatusAsync(control, monitor, token).ConfigureAwait(false);
        if (before is null)
            return UnsupportedResult(context, "Requires the owned SonicRoute NativeControl endpoint.", "native_control_ipc");

        monitor.Start();
        var clock = Stopwatch.StartNew();
        var rtt = new List<double>(iterations);
        var replies = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < iterations; i++)
        {
            await WaitForSlotAsync(window * i / iterations, clock, token).ConfigureAwait(false);
            long sent = Stopwatch.GetTimestamp();
            string code = await sandbox.RequestRuleAsync(monitor, sandbox.LastRuleName, token).ConfigureAwait(false) ?? "(missing)";
            double elapsedMs = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
            replies[code] = replies.GetValueOrDefault(code) + 1;
            if (code == "step_failed") rtt.Add(elapsedMs);
        }
        await WaitForSlotAsync(window, clock, token).ConfigureAwait(false);
        var summary = await FinishResourceWindowAsync(monitor, sandbox, control, before, token).ConfigureAwait(false);
        await sandbox.ShutdownCleanlyAsync(control, monitor, token).ConfigureAwait(false);

        var history = sandbox.ReadHistory();
        int matching = history.Count(IsExpectedCommandHistory);
        // A code is not a receipt: without a matching persisted history set,
        // even otherwise plausible round-trip numbers are withheld as unmeasured.
        bool verified = rtt.Count == iterations && matching == iterations && history.Length == iterations;
        bool sufficient = verified && rtt.Count >= 3 && summary.MeasurementValid;
        var series = LatencySeries.FromSamples(SeriesName, "Automation", verified ? rtt : Array.Empty<double>(),
            Methodology, verified ? 0 : iterations,
            notes: "One BenchmarkLab monotonic clock: request to owned RuleCommand response after JSONL flush. This is an intentionally absent application and measures the verified failure path, not volume effectiveness.");
        var latency = new LatencyReport
        {
            PrimaryMetricName = SeriesName,
            Series = new() { series },
            UnmeasuredSegments = new() { "Successful volume change, scheduled trigger, global hotkey, and live application behavior." }
        };
        return BuildResult(context, summary.DurationSeconds, warmup, summary, monitor.Samples,
            new()
            {
                ["RequestedCommandCount"] = iterations,
                ["ReplyCodes"] = replies,
                ["ObservedStepFailedRttMs"] = rtt,
                ["CommandHistoryCount"] = matching,
                ["HistoryRecordCount"] = history.Length,
                ["ExpectedAbsentTargetOutcome"] = verified
            }, sufficient, sufficient ? null : "Expected absent-target replies, persisted command history, and at least three valid requests with process samples are required.",
            latency: latency, state: sufficient ? ScenarioExecutionState.Completed : ScenarioExecutionState.EvidenceInsufficient);
    }

    internal static bool IsExpectedCommandHistory(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object
        && entry.TryGetProperty("Source", out var source) && source.ValueKind == JsonValueKind.String && source.GetString() == "command"
        && entry.TryGetProperty("Succeeded", out var succeeded) && succeeded.ValueKind == JsonValueKind.Number && succeeded.TryGetInt32(out int successCount) && successCount == 0
        && entry.TryGetProperty("Failed", out var failed) && failed.ValueKind == JsonValueKind.Number && failed.TryGetInt32(out int failedCount) && failedCount == 1;

    private static async Task WaitForSlotAsync(double seconds, Stopwatch clock, CancellationToken token)
    {
        double remaining = seconds - clock.Elapsed.TotalSeconds;
        if (remaining > 0) await Task.Delay(TimeSpan.FromSeconds(remaining), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
    }
}
