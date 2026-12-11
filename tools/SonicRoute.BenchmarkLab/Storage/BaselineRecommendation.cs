using System.Diagnostics;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Comparison;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Scenarios;

namespace SonicRoute.BenchmarkLab.Storage;

/// <summary>Local UI suggestion, deliberately independent of raw evidence and filesystem paths.</summary>
public sealed record BaselineRecommendation(string Name, string Version, DateTime SavedUtc);

public static partial class BaselineStore
{
    private const int MinimumAutomaticRounds = 5;
    private const long MaxAutomaticBaselineBytes = 16L * 1024 * 1024;

    /// <summary>
    /// Finds a conservative local version comparison against a saved baseline. No benchmark is run,
    /// no report is promoted, and missing evidence never makes a candidate eligible.
    /// </summary>
    public static BaselineRecommendation? FindCompatible(
        string candidatePath, MeasurementProtocol protocol, SystemEnvironmentInfo environment,
        int candidateRounds, double maxAgeDays, string? customDir = null)
    {
        if (candidateRounds < MinimumAutomaticRounds || protocol?.Scenarios is not { Count: > 0 }
            || environment == null || !double.IsFinite(maxAgeDays) || maxAgeDays <= 0 || maxAgeDays > 36500
            || !protocol.Scenarios.All(pair => CanVerifyConditions(pair.Key, pair.Value)))
            return null;

        var candidateIdentity = TryReadVersionIdentity(candidatePath);
        if (candidateIdentity == null) return null;
        var dir = customDir ?? DefaultStoreDirectory;
        if (!IsRegularLocalPath(dir) || !Directory.Exists(dir)) return null;

        var now = DateTime.UtcNow;
        var compatible = new List<StoredBaseline>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
            {
                if (!IsRegularLocalPath(file)) continue;
                StoredBaseline? entry;
                try
                {
                    using var fileStream = File.OpenRead(file);
                    if (fileStream.Length is <= 0 or > MaxAutomaticBaselineBytes) continue;
                    entry = JsonSerializer.Deserialize<StoredBaseline>(fileStream, BenchmarkJson.DefaultOptions);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { continue; }

                if (entry == null || !TrySanitizeName(entry.Name ?? "", out string normalized)
                    || !string.Equals(entry.Name, normalized, StringComparison.Ordinal)
                    || !string.Equals(Path.GetFileNameWithoutExtension(file), entry.Name, StringComparison.OrdinalIgnoreCase)
                    || !IsComparableAutomatically(entry, protocol, environment, now, maxAgeDays, candidateIdentity.Value.Sha))
                    continue;
                compatible.Add(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        foreach (var baseline in compatible.OrderByDescending(b => b.SavedUtc).ThenBy(b => b.Name, StringComparer.Ordinal))
        {
            // Older BaselineLab snapshots did not save an authoritative edition. File path hints
            // and name heuristics are not evidence. Verify the recorded binary and its PE resources.
            var prior = TryReadVersionIdentity(baseline.TargetPath);
            if (prior == null || prior.Value.Edition != candidateIdentity.Value.Edition
                || !string.Equals(prior.Value.Sha, baseline.ExeSha256, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(prior.Value.Version, baseline.Version, StringComparison.OrdinalIgnoreCase))
                continue;

            if (baseline.TargetFiles is not { Count: > 0 }
                || !baseline.TargetFiles.TryGetValue("executable", out var priorExecutableHash)
                || !string.Equals(priorExecutableHash, baseline.ExeSha256, StringComparison.OrdinalIgnoreCase))
                continue;
            try { ComparisonRunner.VerifyFilesUnchanged(baseline.TargetPath, baseline.TargetFiles); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { continue; }

            return new(baseline.Name, baseline.Version, baseline.SavedUtc);
        }
        return null;
    }

    private static bool CanVerifyConditions(string id, ScenarioProtocol? requested)
    {
        if (requested == null || !requested.Isolated || requested.AllowDesktopInteraction
            || !string.IsNullOrEmpty(requested.TargetHost) || !string.IsNullOrEmpty(requested.TargetDeviceSerial)
            || !double.IsFinite(requested.WarmupSeconds) || requested.WarmupSeconds < 1.5
            || !double.IsFinite(requested.DurationSeconds)
            || (IsDurationBased(id, requested) && requested.DurationSeconds < 30))
            return false;
        var scenario = ScenarioRegistry.GetById(id);
        // Do not infer audio endpoints, phone or peer state from defaults in an old protocol.
        return scenario is { RequiresTargetExecutable: true, DesktopImpact: DesktopImpactLevel.None,
            Module: BenchmarkModule.General or BenchmarkModule.Automation } && id != "generic_process";
    }

    private static bool IsComparableAutomatically(
        StoredBaseline b, MeasurementProtocol protocol, SystemEnvironmentInfo environment, DateTime now,
        double maxAgeDays, string candidateSha)
    {
        if (b.SchemaVersion != 5 || !BaselinePolicy.IsFresh(b.Environment?.CapturedUtc ?? default, now, maxAgeDays)
            || b.Environment?.Calibration?.Consistent != true
            || b.Environment == null || !environment.IsCompatibleWith(b.Environment, out _)
            || b.Protocol == null || protocol.Revision != b.Protocol.Revision
            || !string.Equals(protocol.Profile, b.Protocol.Profile, StringComparison.Ordinal)
            || !protocol.IsCompatibleWith(b.Protocol)
            || b.ExeSha256 is not { Length: 64 } || !b.ExeSha256.All(Uri.IsHexDigit)
            || string.Equals(b.ExeSha256, candidateSha, StringComparison.OrdinalIgnoreCase)
            || b.Rounds == null || b.Scenarios == null)
            return false;
        foreach (var (id, request) in protocol.Scenarios)
        {
            if (!b.Rounds.TryGetValue(id, out var rounds) || rounds is not { Count: >= MinimumAutomaticRounds }
                || rounds.Any(s => !UsableRound(s, protocol.SampleIntervalMs)
                    || (IsDurationBased(id, request) && s.DurationSeconds < 29))
                || !b.Scenarios.TryGetValue(id, out var aggregate)
                || !UsableRound(aggregate, protocol.SampleIntervalMs))
                return false;
            if (request.Category == nameof(TestCategory.Latency)
                && (b.LatencyRounds == null || !b.LatencyRounds.TryGetValue(id, out var latency)
                    || latency == null || latency.Count != rounds.Count
                    || latency.Any(r => r?.PrimarySeries is not { ValidSampleCount: >= MinimumAutomaticRounds } p
                        || p.Method == LatencyMeasurementMethod.Unmeasured || !double.IsFinite(p.P50) || p.P50 < 0)))
                return false;
            if (request.Category == nameof(TestCategory.Stability)
                && (b.StabilityRounds == null || !b.StabilityRounds.TryGetValue(id, out var stability)
                    || stability == null || stability.Count != rounds.Count
                    || stability.Any(r => r is not { ShortWindowUnreliable: false })))
                return false;
        }
        return true;
    }

    private static bool IsDurationBased(string id, ScenarioProtocol request) =>
        !string.Equals(id, "cold_warm_startup", StringComparison.OrdinalIgnoreCase)
        && request.Category != nameof(TestCategory.Latency);

    private static bool UsableRound(ProcessMetricSummary? round, int interval) =>
        round is { MeasurementValid: true, ProcessExitedDuringMeasurement: false, SampleCount: >= 3,
            SamplingQuality.SuitableForComparison: true }
        && double.IsFinite(round.DurationSeconds) && round.DurationSeconds >= 0.5
        && round.SamplingQuality.RequestedIntervalMs == interval
        && round.CpuPercentPerCore is { Count: >= 2 } cpu && double.IsFinite(cpu.Mean) && cpu.Mean >= 0
        && round.PrivateBytes is { Count: >= 2 } mem && double.IsFinite(mem.Mean) && mem.Mean > 0;

    private static (string Edition, string Version, string Sha)? TryReadVersionIdentity(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase)
            || !IsRegularLocalPath(path) || !File.Exists(path))
            return null;
        try
        {
            var pe = FileVersionInfo.GetVersionInfo(path);
            string? edition = pe.FileDescription switch
            {
                "SonicRoute" => "Full",
                "SonicRoute Lite" => "Lite",
                _ => null
            };
            if (edition == null || !string.Equals(pe.ProductName, "SonicRoute", StringComparison.Ordinal)
                || !string.Equals(pe.OriginalFilename, "SonicRoute.dll", StringComparison.OrdinalIgnoreCase)
                || !Version.TryParse(pe.FileVersion, out var version) || version.Major < 2)
                return null;
            return (edition, pe.FileVersion!, ComparisonRunner.ComputeFileSha256(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static bool IsRegularLocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !CapabilityDetector.IsSafeLocalTargetPath(path))
            return false;
        try
        {
            for (string? p = Path.GetFullPath(path); p != null; p = Path.GetDirectoryName(p))
            {
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }
}
