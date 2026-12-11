using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Comparison;
using SonicRoute.BenchmarkLab.Core;
using SonicRoute.BenchmarkLab.Engine;
using SonicRoute.BenchmarkLab.Helpers;
using SonicRoute.BenchmarkLab.Reporting;
using SonicRoute.BenchmarkLab.Scenarios;
using SonicRoute.BenchmarkLab.Server;
using SonicRoute.BenchmarkLab.Storage;

namespace SonicRoute.BenchmarkLab.Verification;

public static class SelfVerification
{
    private static int _passed, _failed;
    private static HashSet<string>? _selectedFeatures;
    public static readonly string[] Features = { "cpu", "statistics", "sampling", "protocol", "workflow", "latency", "stability", "capabilities", "jobs", "reports", "studio", "sandbox", "cleanup", "lifecycle" };
    private static bool Selected(string feature) => _selectedFeatures == null || _selectedFeatures.Contains(feature);

    private static void Check(bool valid, string name)
    {
        if (!valid) throw new InvalidOperationException(name);
        _passed++;
        Console.WriteLine("PASS " + name);
    }

    private static void Case(string feature, string name, Action action)
    {
        if (!Selected(feature)) return;
        try { action(); }
        catch (Exception error) { _failed++; Console.WriteLine("FAIL " + name + ": " + error.Message); }
    }

    private static ProcessMetricSummary Summary(double cpu = 100, double duration = 10, double memoryMb = 50) => new()
    {
        DurationSeconds = duration,
        SampleCount = 100,
        TotalCpuTimeMs = cpu,
        PrivateBytes = new() { Count = 100, Mean = memoryMb * 1024 * 1024, Max = memoryMb * 1024 * 1024 },
        PeakWorkingSetBytes = (long)(memoryMb * 1.2 * 1024 * 1024),
        ThreadCount = new() { Count = 100, Mean = 12, Max = 12 },
        HandleCount = new() { Count = 100, Mean = 100, Max = 100 }
    };

    private static ScenarioComparisonResult Compare(ProcessMetricSummary a, ProcessMetricSummary b) =>
        RegressionEvaluator.EvaluateScenario("fixture", "Fixture", a, b, 5, 10, 3);

    private static MetricComparisonResult Cpu(ScenarioComparisonResult result) =>
        result.MetricComparisons.Single(m => m.MetricName == "Total CPU Time");

    public static async Task<int> RunAllAsync(string? realSonicRouteExe = null, string? evidenceDirectory = null, string? features = null)
    {
        _selectedFeatures = features == null ? null : features.Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_selectedFeatures?.Any(f => !Features.Contains(f, StringComparer.OrdinalIgnoreCase)) == true)
            throw new ArgumentException("Unknown verify feature. Supported: " + string.Join(", ", Features));
        _passed = _failed = 0;
        Console.WriteLine("BenchmarkLab 2.1: protocol, sampling, latency, stability, jobs, reports, studio security, capabilities and owned native-process checks");

        Case("cpu", "CPU window normalization", () =>
        {
            var result = Compare(Summary(100, 10), Summary(200, 20));
            Check(Cpu(result).DeltaAbsolute == 0 && Cpu(result).Verdict == MetricVerdict.Inconclusive, "unequal windows normalize CPU rates without changing raw totals");
            Check(result.CandidateSummary.TotalCpuTimeMs == 200, "raw CPU remains auditable");
        });

        Case("cpu", "Low CPU and zero baseline", () =>
        {
            var result = Compare(Summary(0), Summary(15.625));
            Check(Cpu(result).Verdict == MetricVerdict.Inconclusive && result.Verdict == OverallVerdict.Inconclusive, "sub-30ms change is inconclusive rather than a false stable pass");
            Check(!Cpu(result).DeltaPercentDefined && Cpu(result).Details.Contains("percentage undefined"), "zero baseline has no invented percentage");
            Check(Cpu(Compare(Summary(0), Summary(31))).Verdict == MetricVerdict.Regressed, "existing 30ms absolute gate is not raised to hide increases");
        });

        Case("statistics", "Real signals and round noise", () =>
        {
            var result = Compare(Summary(100), Summary(250));
            RegressionEvaluator.ApplyRoundEvidence(result, new[] { Summary(98), Summary(100), Summary(102) }, new[] { Summary(248), Summary(250), Summary(252) });
            Check(result.Verdict == OverallVerdict.RegressionDetected, "repeatable CPU regression remains detected with paired rounds");
            var memory = Compare(Summary(), Summary(memoryMb: 80));
            Check(memory.MetricComparisons.Single(m => m.MetricName == "Private Memory").Verdict == MetricVerdict.Regressed, "large memory regression remains detected");
            var jitter = Compare(Summary(166.67), Summary(233.33));
            RegressionEvaluator.ApplyRoundEvidence(jitter, new[] { Summary(100), Summary(300), Summary(100) }, new[] { Summary(300), Summary(100), Summary(300) });
            Check(Cpu(jitter).Verdict == MetricVerdict.Inconclusive, "contradictory paired rounds cannot be judged from the mean alone");
            var single = Compare(Summary(), Summary());
            RegressionEvaluator.ApplyRoundEvidence(single, new[] { Summary() }, new[] { Summary() });
            Check(single.Verdict == OverallVerdict.Inconclusive, "single round cannot establish repeatability");
        });

        Case("statistics", "Paired and Welch intervals", () =>
        {
            var paired = RoundStatistics.Calculate(new double[] { 1, 2, 3 }, new double[] { 4, 5, 6 }, true);
            Check(paired.Lower95 == 3 && paired.Upper95 == 3 && paired.DegreesOfFreedom == 2, "constant paired differences have zero standard error");
            var independent = RoundStatistics.Calculate(new double[] { 1, 2, 3 }, new double[] { 2, 4, 6, 8 }, false);
            Check(Math.Abs(independent.StandardError - Math.Sqrt(2)) < 0.000001 && Math.Abs(independent.DegreesOfFreedom - 216.0 / 53) < 0.000001, "unequal historical sample sizes use Welch-Satterthwaite degrees of freedom");
            Check(RoundStatistics.Critical95(2.9) == 4.303 && RoundStatistics.Critical95(100) == 2.043, "fractional/large degrees of freedom use conservative table bounds");
        });

        Case("statistics", "Exact signed ranks, ties and zero differences", () =>
        {
            var unchanged = RoundStatistics.Calculate(new double[] { 8, 8, 8 }, new double[] { 8, 8, 8 }, true);
            Check(unchanged.NonParametricPValue == 1, "all-zero paired differences have exact signed-rank p=1");

            // The zero is discarded. The remaining average ranks are 1.5, 1.5, 3;
            // either tail has three extreme sign assignments out of eight total.
            var baseline = new double[] { 8, 8, 8, 8 };
            var candidate = new double[] { 8, 9, 7, 10 };
            var mixed = RoundStatistics.Calculate(baseline, candidate, true);
            var reversed = RoundStatistics.Calculate(candidate, baseline, true);
            Check(mixed.NonParametricPValue == 0.75 && reversed.NonParametricPValue == 0.75,
                "tied exact signed ranks discard zero differences and are invariant when the sides are exchanged");

            // Sixteen nonzero differences plus zeros exercise the exact-path boundary,
            // using a rank distribution whose only extreme assignments are all + and all -.
            var boundaryBaseline = new double[20];
            var boundaryCandidate = Enumerable.Repeat(3.0, 16).Concat(new double[4]).ToArray();
            var boundary = RoundStatistics.Calculate(boundaryBaseline, boundaryCandidate, true);
            Check(boundary.NonParametricPValue == 2.0 / 65536,
                "exact cutoff is based on nonzero pairs and preserves tied-rank extreme probability");
        });

        Case("latency", "Calibrated digital marker onset and invalid timestamp rejection", () =>
        {
            // Independent 100 ns reference: exactly one second in a 3 MHz QPC domain.
            Check(WasapiAudioHarness.LoopbackPulseDetector.TryGetPacketStartQpc(0, 10_000_000, 3_003_000, 3_000_000, out long qpc)
                && qpc == 3_000_000 && !WasapiAudioHarness.LoopbackPulseDetector.TryGetPacketStartQpc(4, 10_000_000, 3_003_000, 3_000_000, out _),
                "QPC conversion uses the actual frequency and refuses timestamp errors");
            // Future-scheduled presentation timestamp (+15 ms ahead of nowQpc) must be accepted; >+250 ms rejected; DATA_DISCONTINUITY (1) allowed for QPC conversion (tracked separately)
            Check(WasapiAudioHarness.LoopbackPulseDetector.TryGetPacketStartQpc(0, 10_150_000, 10_000_000, 10_000_000, out long futQpc) && futQpc == 10_150_000
                && !WasapiAudioHarness.LoopbackPulseDetector.TryGetPacketStartQpc(0, 13_000_000, 10_000_000, 10_000_000, out _)
                && WasapiAudioHarness.LoopbackPulseDetector.TryGetPacketStartQpc(1, 10_000_000, 10_005_000, 10_000_000, out long discQpc) && discQpc == 10_000_000,
                "accepts valid future-scheduled QPC up to +200ms, rejects >+200ms, and separates DATA_DISCONTINUITY from TIMESTAMP_ERROR");

            // Quadrature chirp detector verification across sample rates, directions, polarity inversion, 10x gain attenuation, and noise/tone rejection
            foreach (int rate in new[] { 44100, 48000, 96000 })
            {
                LoopbackDetectionResult? RunChirp(float[] payload, int expectedDir, float gain = 1.0f, bool invert = false)
                {
                    var det = new WasapiAudioHarness.LoopbackPulseDetector.ChirpCorrelationDetector(rate, 10_000_000, 0.002f);
                    int pktFrames = rate / 100; // 10 ms packets
                    int quietPrefix = pktFrames * 2; // 20 ms quiet prefix -> exact onset at +20.000 ms (10_200_000)
                    var stream = new float[quietPrefix + payload.Length + pktFrames * 2];
                    for (int k = 0; k < payload.Length; k++)
                        stream[quietPrefix + k] = payload[k] * gain * (invert ? -1f : 1f);
                    ulong pos = 0;
                    for (int off = 0; off < stream.Length; off += pktFrames)
                    {
                        int cnt = Math.Min(pktFrames, stream.Length - off);
                        long pktQpc = 10_000_000 + (long)Math.Round(off * 10_000_000.0 / rate);
                        var res = det.PushPacket(stream.AsSpan(off, cnt), pos, pktQpc, 10_000_000, expectedDir, searchActive: true);
                        pos += (ulong)cnt;
                        if (res != null) return res;
                    }
                    return null;
                }
                var up = WasapiAudioHarness.BuildChirpWaveform(rate, +1, 0.15f);
                var dn = WasapiAudioHarness.BuildChirpWaveform(rate, -1, 0.15f);
                var tone1k = Enumerable.Range(0, up.Length).Select(k => (float)(0.15 * Math.Sin(2 * Math.PI * 1000.0 * k / rate))).ToArray();
                var hitUp = RunChirp(up, +1, gain: 0.10f, invert: true); // 10x attenuated AND polarity-inverted!
                var wrongDir = RunChirp(dn, +1);
                var falseTone = RunChirp(tone1k, 0);
                double errMs = hitUp != null ? Math.Abs((hitUp.OnsetQpc - 10_200_000) / 10_000.0) : 999;
                Check(hitUp != null && errMs < 0.15 && hitUp.CorrelationScore > 0.85 && wrongDir == null && falseTone == null,
                    $"chirp detector exact onset (<0.15ms, actual {errMs:F3}ms), 10x gain & polarity invariant, direction-orthogonal, rejects 1kHz tone at {rate} Hz");
            }
            // Signed skew + right-censored percentile boundary checks
            var signedSer = LatencySeries.FromSamples("SignedSkew", "SyncSkewSigned", [-4.0, -2.0, 2.0, 4.0], LatencyMeasurementMethod.OsProxy, allowNegative: true);
            Check(signedSer.ValidSampleCount == 4 && Math.Abs(signedSer.Mean) < 1e-6 && signedSer.Min == -4.0, "signed latency series retains negative values");
            var censoredSer = LatencySeries.FromSamples("Censored", "PairedDigitalOnsets", [50, 51, 52, 53, 54, 55, 56, 57, 58, 59], LatencyMeasurementMethod.OsProxy,
                droppedSamples: 2, timeoutCensoredCount: 2, observationWindowMs: 500, adjacentDeltasMs: [1, 1, 1, 1, 1, 1, 1, 1, 1]);
            Check(censoredSer.CensoredP95Exceeded && censoredSer.CensoredP99Exceeded && censoredSer.JitterAvailable && censoredSer.AdjacentPairCount == 9,
                "right-censored timeout flags CensoredP95/P99Exceeded and adjacent-pair jitter stays available");
            foreach (int rate in new[] { 44100, 48000, 96000 })
            {
                long? Detect(int hz)
                {
                    var detector = new WasapiAudioHarness.LoopbackPulseDetector.PulseToneVerifier(rate, 10_000_000, 0.012f);
                    long? onset = null;
                    int frames = rate / 100;
                    for (int packet = 0; packet < 4 && !onset.HasValue; packet++)
                    {
                        detector.BeginPacket((ulong)(packet * frames), (uint)frames, 10_000_000 + packet * 100_000);
                        for (int j = 0; j < frames && !onset.HasValue; j++)
                        {
                            var value = packet == 0 ? 0 : 0.04 * Math.Cos(2 * Math.PI * hz * (packet * frames + j) / rate);
                            onset = detector.PushFrame(value, (float)Math.Abs(value), 10_000_000 + packet * 100_000 + j * 10_000_000L / rate);
                        }
                    }
                    return onset;
                }
                Check(Detect(1000) == 10_100_000 && Detect(1700) == null, $"known 10 ms onset and off-frequency control, {rate} Hz");
            }
        });

        Case("statistics", "Missing data, instrument scope and round dispersion", () =>
        {
            var d = RoundDispersion.Calculate([0, 0, 0, 0, 100]);
            Check(d.OutlierFlag && d.Max == 100 && d.Mean == 20 && d.Median == 0, "zero-MAD excursion is flagged and retained");
            var series = LatencySeries.FromSamples("Miss", "Check", [10, 12], LatencyMeasurementMethod.OsProxy, 1);
            var encoded = JsonSerializer.SerializeToElement(series, BenchmarkJson.DefaultOptions);
            Check(!encoded.TryGetProperty("JitterMs", out _) && encoded.GetProperty("P50").GetDouble() == 11,
                "a missing observation cannot bridge adjacent samples");
            var noProcess = JsonSerializer.SerializeToElement(new ProcessMetricSummary(), BenchmarkJson.DefaultOptions);
            Check(!noProcess.TryGetProperty("TotalCpuTimeMs", out _) && !noProcess.TryGetProperty("PrivateBytes", out _),
                "host transport probes have no synthetic process counters");
            Check(ScenarioRegistry.GetById("target_absent") == ScenarioRegistry.GetById("rules_scaling_10")
                && !ScenarioRegistry.GetAll().Any(s => s.Id == "target_absent"), "one absent-target workload and a compatible alias");
            var fixture = Compare(Summary(100), Summary(300));
            var aa = new SuiteComparisonResult { Scenarios = [fixture], RegressionsSummary = ["fixture"], IsAaControl = true };
            ComparisonRunner.Invalidate(aa);
            Check(aa.OverallVerdict == OverallVerdict.Inconclusive && !aa.RegressionsSummary.Any()
                && fixture.MetricComparisons.All(m => m.Verdict == MetricVerdict.Inconclusive), "invalid comparisons clear all directional claims");
        });

        Case("latency", "Latency percentiles, jitter, histogram and provenance", () =>
        {
            var data = Enumerable.Range(1, 100).Select(x => (double)x).ToArray();
            var series = LatencySeries.FromSamples("Audio Loopback", "E2E", data, LatencyMeasurementMethod.DirectEndToEnd, droppedSamples: 5);
            Check(series.ValidSampleCount == 100 && series.DroppedSampleCount == 5, "tracks valid and dropped sample counts");
            Check(Math.Abs(series.P50 - 50.5) < 0.01 && Math.Abs(series.P90 - 90.1) < 0.01 && Math.Abs(series.P95 - 95.05) < 0.01 && Math.Abs(series.P99 - 99.01) < 0.01, "computes accurate P50/P90/P95/P99 percentiles");
            Check(Math.Abs(series.JitterMs - 1.0) < 0.001 && series.Histogram.Sum(b => b.Count) == 100, "computes exact jitter and complete histogram bins");
            var empty = LatencySeries.FromSamples("Empty", "None", Array.Empty<double>(), LatencyMeasurementMethod.DirectEndToEnd);
            Check(empty.Method == LatencyMeasurementMethod.Unmeasured && empty.ValidSampleCount == 0, "empty latency series is marked Unmeasured rather than zero latency");
        });

        Case("latency", "Primary identity, round alignment and defensible tail comparison", () =>
        {
            static LatencyReport Series(double value = 30, int count = 24,
                LatencyMeasurementMethod method = LatencyMeasurementMethod.DirectEndToEnd,
                string clock = "LocalQpc", double? bound = null, string primary = "Marker")
                => new() { PrimaryMetricName = primary, Series =
                    [LatencySeries.FromSamples("Marker", "MeasuredStage", Enumerable.Repeat(value, count).ToArray(), method,
                        clockDomain: clock, clockUncertaintyMs: bound)] };
            static ScenarioComparisonResult CompareLatency(LatencyReport a, LatencyReport? b)
                => RegressionEvaluator.EvaluateScenario("latency-fixture", "Latency fixture", Summary(), Summary(),
                    rounds: 4, category: "Latency", baselineLatency: a, candidateLatency: b);
            static MetricComparisonResult Tail(ScenarioComparisonResult r)
                => r.MetricComparisons.Single(m => m.MetricName.StartsWith("Latency P95", StringComparison.Ordinal));
            static ScenarioResult[] Runs(params LatencyReport?[] reports)
                => reports.Select(r => new ScenarioResult { Latency = r, Metrics = Summary() }).ToArray();
            var a = Series();
            var differentMethod = Series(40, method: LatencyMeasurementMethod.OsProxy);
            var differentClock = Series(40, clock: "AnotherClock");
            var noPrimary = Series(40, primary: "Not measured here");
            Check(CompareLatency(a, differentMethod).LatencyEvidenceIncomplete &&
                CompareLatency(a, differentClock).LatencyEvidenceIncomplete &&
                CompareLatency(a, noPrimary).LatencyEvidenceIncomplete && noPrimary.PrimarySeries == null,
                "a same-named estimate, a different clock, and a secondary metric cannot substitute for primary latency");

            var roundSums = Enumerable.Range(0, 4).Select(_ => Summary()).ToArray();
            var missing = CompareLatency(a, Series());
            RegressionEvaluator.ApplyRoundEvidence(missing, roundSums, roundSums,
                baselineFullRuns: Runs(null, a, a, a), candidateFullRuns: Runs(a, a, a, null));
            Check(missing.MetricComparisons.Where(m => m.MetricName.StartsWith("Latency ", StringComparison.Ordinal))
                .All(m => m.Verdict == MetricVerdict.Inconclusive && m.RoundEvidence == null),
                "missing rounds retain their positions and cannot create a falsely matched pair");

            var low = CompareLatency(a, Series(30, 19));
            RegressionEvaluator.ApplyRoundEvidence(low, roundSums, roundSums,
                baselineFullRuns: Runs(a, a, a, a), candidateFullRuns: Runs(a, a, Series(30, 19), a));
            Check(Tail(low).Verdict == MetricVerdict.Inconclusive && Tail(low).RoundEvidence == null,
                "a nineteen-sample round does not acquire P95 decision evidence from pooled samples");
            var enough = CompareLatency(a, Series());
            RegressionEvaluator.ApplyRoundEvidence(enough, roundSums, roundSums,
                baselineFullRuns: Runs(a, a, a, a), candidateFullRuns: Runs(a, a, a, a));
            Check(Tail(enough).RoundEvidence?.CandidateCount == 4 && Tail(enough).Verdict == MetricVerdict.Stable,
                "complete comparable rounds still yield a valid P95 comparison");

            var x = Series(30, method: LatencyMeasurementMethod.CrossDeviceEstimated, clock: "CrossDeviceClockSynced", bound: 4);
            var y = Series(38, method: LatencyMeasurementMethod.CrossDeviceEstimated, clock: "CrossDeviceClockSynced", bound: 7);
            Check(Tail(CompareLatency(x, y)).AbsoluteNoiseFloor >= 11 &&
                CompareLatency(x, Series(method: LatencyMeasurementMethod.CrossDeviceEstimated, clock: "CrossDeviceClockSynced")).LatencyEvidenceIncomplete,
                "known cross-clock uncertainty raises the decision floor; unknown uncertainty is not zero");
            var pooled = ComparisonRunner.AggregateLatencyReports([Series(10), Series(100)]);
            Check(pooled?.PrimarySeries is { JitterMs: 0, ValidSampleCount: 48 } &&
                ComparisonRunner.AggregateLatencyReports([a, differentMethod])?.PrimarySeries == null,
                "pooling skips mixed provenance and does not invent cross-round jitter");
        });

        Case("sampling", "Terminal observation coverage and evidence boundary", () =>
        {
            var samples = new[] { 0, 200, 400, 800, 1000, 1200, 1400, 1600, 1800, 1999, 2019 }
                .Select(t => new ProcessSample { ElapsedMs = t, IsStopEndpointSample = t == 2019 }).ToArray();
            var q = SamplingQuality.Calculate(samples, 200);
            Check(q.SuitableForComparison && q.DelayedIntervalCount == 1 &&
                Math.Abs(q.DelayedTimeFraction - 400.0 / 2019.0) < 1e-10,
                "normal terminal sample contributes to observed coverage without adding a scheduling delay");
        });

        Case("stability", "OLS linear regression leak slope & R2", () =>
        {
            var samples = Enumerable.Range(0, 11).Select(i => new ProcessSample { ElapsedMs = i * 1000.0, PrivateBytes = (50 + i * 2) * 1024L * 1024L }).ToArray();
            var agg = ProcessMetricSummary.Aggregate(samples, 10.0);
            double slopeMbPerSec = agg.PrivateBytes.LinearSlopePerSecond / (1024.0 * 1024.0);
            Check(Math.Abs(slopeMbPerSec - 2.0) < 0.001 && Math.Abs(agg.PrivateBytes.LinearSlopeR2 - 1.0) < 0.001, "OLS linear slope accurately detects 2 MB/s steady memory growth with R²=1");
        });

        Case("sampling", "Time weighted means, invalid reads, and gap quality", () =>
        {
            var bad = Summary(); bad.MeasurementValid = false; bad.MeasurementError = "Read denied";
            var result = Compare(bad, Summary());
            Check(result.Verdict == OverallVerdict.Inconclusive && result.MetricComparisons.Count == 0 && result.Notes.Contains("Read denied"), "read failure never becomes zero resource use or a pass");
            var samples = new[] { new ProcessSample { ElapsedMs = 0, PrivateBytes = 0 }, new ProcessSample { ElapsedMs = 100, PrivateBytes = 100 }, new ProcessSample { ElapsedMs = 1000, PrivateBytes = 100 } };
            var summary = ProcessMetricSummary.Aggregate(samples, 1);
            Check(Math.Abs(summary.PrivateBytes.Mean - 95) < 0.000001, "irregular resource samples are weighted by elapsed time");
            var quality = SamplingQuality.Calculate(samples, 200);
            Check(!quality.SuitableForComparison && quality.DelayedIntervalCount == 1 && Math.Abs(quality.DelayedTimeFraction - 0.9) < 0.000001, "large sample gaps invalidate gating");

            var oneMiss = new[] { 0, 200, 400, 800, 1000, 1200, 1400, 1600, 1800, 2000 }
                .Select(t => new ProcessSample { ElapsedMs = t, IsStopEndpointSample = t == 2019 }).ToArray();
            var longWindow = SamplingQuality.Calculate(oneMiss, 200);
            Check(longWindow.DelayedIntervalCount == 1 && longWindow.SuitableForComparison
                && Math.Abs(longWindow.DelayedTimeFraction - 0.20) < 1e-9,
                "one missed 200ms sample is counted without failing the exact 20 percent boundary");
            var shortWindow = SamplingQuality.Calculate(oneMiss.Take(8).ToArray(), 200);
            Check(shortWindow.DelayedIntervalCount == 1 && !shortWindow.SuitableForComparison
                && Math.Abs(shortWindow.DelayedTimeFraction - 0.25) < 1e-9,
                "the same missed sample invalidates a shorter window when it covers more than 20 percent");

            var trailingSamples = new[]
            {
                new ProcessSample { ElapsedMs = 0, PrivateBytes = 100 },
                new ProcessSample { ElapsedMs = 200, PrivateBytes = 100 },
                new ProcessSample { ElapsedMs = 400, PrivateBytes = 100 },
                new ProcessSample { ElapsedMs = 600, PrivateBytes = 100 },
                new ProcessSample { ElapsedMs = 800, PrivateBytes = 100 },
                new ProcessSample { ElapsedMs = 805, PrivateBytes = 100, IsTrailingShortSample = true, IsStopEndpointSample = true }
            };
            var trailingQuality = SamplingQuality.Calculate(trailingSamples, 200);
            Check(trailingQuality.SuitableForComparison && trailingQuality.IntervalsMs.Min >= 199.0 && Math.Abs(trailingQuality.IntervalsMs.Mean - 200.0) < 0.01,
                "SamplingQuality excludes trailing stop-endpoint short delta from IntervalsMs");
        });

        using var scratch = new OwnedTestDirectory("Verify");
        string output = evidenceDirectory ?? scratch.DirectoryPath;
        Directory.CreateDirectory(output);

        Case("protocol", "Orthogonal Profile x Suite and legacy 1.2 mode compatibility", () =>
        {
            var lightPerf = new BenchmarkRunConfig { Profile = "light", Suites = new() { "performance" } };
            var (sc1, p1, _, o1, _) = BenchmarkExecutionService.ResolveRequest(lightPerf, preview: true);
            Check(p1 == TestProfile.Light && sc1.All(s => s.Category == TestCategory.Performance) && o1.Rounds == 1, "light + performance selects performance scenarios at light intensity");

            var fullAll = new BenchmarkRunConfig { Profile = "full", Suites = new() { "performance", "stability", "latency" } };
            var (sc2, p2, _, o2, _) = BenchmarkExecutionService.ResolveRequest(fullAll, preview: true);
            Check(p2 == TestProfile.Full && sc2.Any(s => s.Category == TestCategory.Performance) && sc2.Any(s => s.Category == TestCategory.Stability) && sc2.Any(s => s.Category == TestCategory.Latency), "full + performance,stability,latency combines all three categories");

            var latSingle = new BenchmarkRunConfig { Profile = "standard", Suites = new() { "latency" }, Scenarios = new() { "audio_forwarding_latency" } };
            var (sc3, p3, _, _, _) = BenchmarkExecutionService.ResolveRequest(latSingle, preview: true);
            Check(p3 == TestProfile.Standard && sc3.Count == 1 && sc3[0].Id == "audio_forwarding_latency", "single latency scenario selection works orthogonally");

            // Legacy 1.2 mode checks
            var legacyLight = new Dictionary<string, string> { ["mode"] = "light" }; TestModes.Apply(legacyLight);
            Check(legacyLight["rounds"] == "1" && legacyLight["scenario"].Split(',').Length == 2 && legacyLight["duration"] == "3", "legacy --mode light preserved");
            var legacyFull = new Dictionary<string, string> { ["mode"] = "full" }; TestModes.Apply(legacyFull);
            Check(legacyFull["scenario"].Split(',').Length == 11 && legacyFull["rounds"] == "7" && legacyFull["duration"] == "60", "legacy --mode full preserved");
        });

        Case("protocol", "Observed host conditions and scenario-local measurement versions", () =>
        {
            var now = SystemEnvironmentInfo.CaptureCurrent();
            var other = SystemEnvironmentInfo.CaptureCurrent();
            Check(now.IsCompatibleWith(other, out _) &&
                !now.IsCompatibleWith(JsonSerializer.Deserialize<SystemEnvironmentInfo>("{}"), out _),
                "recorded host matches itself; absent historical fields are not filled with the active host");
            other.TotalPhysicalMemoryMb++;
            Check(!now.IsCompatibleWith(other, out _), "different physical memory is not silently compared");
            other.TotalPhysicalMemoryMb = now.TotalPhysicalMemoryMb;
            now.PowerSource = "AC"; other.PowerSource = "Battery";
            Check(!now.IsCompatibleWith(other, out _), "AC and battery are not equivalent measurement conditions");
            other.PowerSource = "AC";
            now.HostLoadBeforeRun = new HostLoadObservation(250, 8);
            other.HostLoadBeforeRun = new HostLoadObservation(250, 55);
            Check(!now.IsCompatibleWith(other, out _) && SystemEnvironmentInfo.CalculateCpuBusy(10, 20, 10, 30, 50, 20) == 50
                && SystemEnvironmentInfo.CalculateCpuBusy(10, 20, 10, 9, 50, 20) == null,
                "host CPU is computed from busy/total deltas and an incompatible preflight cannot be ignored");
            var changed = MeasurementProtocol.Create([ScenarioRegistry.GetById("idle_empty")!], BenchmarkTier.Quick, 3, 200);
            var legacy = MeasurementProtocol.Create([ScenarioRegistry.GetById("idle_empty")!], BenchmarkTier.Quick, 3, 200);
            legacy.Scenarios["idle_empty"].Semantics = null;
            var unaffected = MeasurementProtocol.Create([ScenarioRegistry.GetById("tool_self_overhead")!], BenchmarkTier.Quick, 3, 200);
            var oldUnaffected = MeasurementProtocol.Create([ScenarioRegistry.GetById("tool_self_overhead")!], BenchmarkTier.Quick, 3, 200);
            Check(!changed.IsCompatibleWith(legacy) && changed.IsCompatibleWith(changed) && unaffected.IsCompatibleWith(oldUnaffected),
                "only changed scenario semantics invalidate otherwise identical historical evidence");
        });

        Case("workflow", "Custom automation and truthful A/B estimates", () =>
        {
            var cfg = new BenchmarkRunConfig { Profile = "custom", Features = new() { "rule-load", "rule-command" },
                RuleCount = 17, Rounds = 2, Iterations = 5 };
            var (scenarios, profile, tier, options, _) =
                BenchmarkExecutionService.ResolveRequest(cfg, preview: true, isCompare: true);
            Check(scenarios.Select(s => s.Id).SequenceEqual(new[] { "rules_scaling_10", RuleCommandDispatchScenario.ScenarioId })
                && options.CustomRuleCount == 17 && options.CustomIterations == 5,
                "custom rule-load selects one configurable run and preserves explicit rule-command settings");
            var withOverride = new BenchmarkRunConfig { Profile = "custom", Features = new() { "rules" }, RuleCount = 17 };
            var withoutOverride = new BenchmarkRunConfig { Profile = "custom", Features = new() { "rules" } };
            Check(BenchmarkExecutionService.ResolveRequest(withOverride, preview: true).Scenarios.Select(s => s.Id)
                .SequenceEqual(new[] { "rules_scaling_10" })
                && BenchmarkExecutionService.ResolveRequest(withoutOverride, preview: true).Scenarios.Count == 3,
                "one count override collapses duplicate scale workloads but intact presets remain distinct");
            Check(!ScenarioRegistry.GetByCategories(new[] { TestCategory.Latency }, TestProfile.Full).Any(s => s.Id == RuleCommandDispatchScenario.ScenarioId)
                && scenarios[1].RequiredCapabilities.All(id => !id.StartsWith("audio_", StringComparison.Ordinal))
                && !BenchmarkPlan.RequiresDesktop(scenarios[1]),
                "native rule command is explicit-only and does not require a real audio endpoint or desktop permission");
            using var receipt = JsonDocument.Parse("""{"Source":"command","Succeeded":0,"Failed":1}""");
            using var unrelated = JsonDocument.Parse("""{"Source":"schedule","Succeeded":0,"Failed":1}""");
            using var success = JsonDocument.Parse("""{"Source":"command","Succeeded":1,"Failed":0}""");
            Check(RuleCommandDispatchScenario.IsExpectedCommandHistory(receipt.RootElement)
                && !RuleCommandDispatchScenario.IsExpectedCommandHistory(unrelated.RootElement)
                && !RuleCommandDispatchScenario.IsExpectedCommandHistory(success.RootElement),
                "only command history confirming the intentionally absent target is accepted");

            var probeOnly = ScenarioRegistry.GetById("tool_self_overhead")!;
            var desktop = ScenarioRegistry.GetById("fast_foreground_switch")!;
            var caps = new CapabilityReport { InteractiveDesktopAvailable = true, Capabilities = new()
            {
                new() { Id = "os_process_counters", Available = true },
                new() { Id = "sonic_route_isolation", Available = true }
            } };
            var estimate = BenchmarkPlan.Create(new[] { probeOnly, scenarios[1], desktop }, tier, options.Rounds,
                duration: 2, interval: 200, compare: true, historical: false, desktopAllowed: false, warmup: 1, profile: profile, capabilities: caps);
            var probeSteps = estimate.Runs.Where(step => step.ScenarioId == probeOnly.Id).ToArray();
            Check(probeSteps.Select(step => step.Side).SequenceEqual(new[] { "Baseline", "Candidate", "Candidate", "Baseline" }),
                "two comparison rounds alternate baseline and candidate order");
            Check(estimate.TargetLaunchCount == 0 && estimate.RunnableStepCount == 4 && estimate.BlockedStepCount == 8
                && estimate.MeasurementSeconds == 8 && Math.Abs(estimate.WarmupSeconds - 1.2) < 1e-6,
                "targetless probes count as runnable but unsupported and desktop-blocked slots do not inflate time or target counts");
        });

        Case("jobs", "Cross-process JobManager status, cancellation signaling, and normal-completion disposal", () =>
        {
            string? prevStateDir = Environment.GetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_DIR");
            Environment.SetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_DIR", Path.Combine(scratch.DirectoryPath, "jobs"));
            try
            {
                string jobId = JobManager.NewJobId("verify");
                using (var lease = JobManager.CreateJobCancellation(jobId, CancellationToken.None))
                {
                    var rec = new JobStatusRecord { JobId = jobId, Command = "run", State = JobState.Running, TotalSteps = 4, CompletedSteps = 2, CurrentScenario = "idle_empty", CurrentPhase = "Measuring" };
                    JobManager.SaveJob(rec);
                    var loaded = JobManager.LoadJob(jobId);
                    Check(loaded != null && loaded.ProgressPercent == 50.0 && loaded.ProcessAlive, "job status persists and reads back live progress");
                    var (signaled, _) = JobManager.RequestCancel(jobId);
                    Check(signaled && lease.Token.IsCancellationRequested, "JobManager.RequestCancel cleanly cancels active job token");
                }

                // Verify normal-completion disposal unconditionally cleans up kernel EventWaitHandle
                string normalJobId = JobManager.NewJobId("verify_dispose");
                string cancelEventName = JobManager.CancelEventName(normalJobId);
                using (var normalLease = JobManager.CreateJobCancellation(normalJobId, CancellationToken.None))
                {
                    Check(!normalLease.Token.IsCancellationRequested, "fresh job cancellation lease starts uncanceled");
                }
                bool stillOpenable = EventWaitHandle.TryOpenExisting(cancelEventName, out var leakedHandle);
                if (stillOpenable) leakedHandle?.Dispose();
                var (afterDisposeSignaled, _) = JobManager.RequestCancel(normalJobId);
                Check(!stillOpenable && !afterDisposeSignaled, "normal-completion Dispose releases kernel EventWaitHandle and unregisters cancel hook");
            }
            finally { Environment.SetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_DIR", prevStateDir); }
        });

        Case("reports", "Reports preserve uncertainty, CSV export, AI review immutability, and numeric ReportCatalog scan", () =>
        {
            string directory = Path.Combine(output, "review-workflow"); Directory.CreateDirectory(directory);
            var scenario = Compare(Summary(0), Summary(15.625)); scenario.ScenarioName = "<script>bad</script>";
            var suite = new SuiteComparisonResult
            {
                BaselineTarget = "A.exe", CandidateTarget = "B.exe", Rounds = 3,
                DecisionReadiness = new() { RecommendedProtocolMet = false, Reasons = new() { "Smoke only" } },
                OverallVerdict = OverallVerdict.Inconclusive,
                Scenarios = new() { scenario },
                Runs = new() { new() { Round = 1, Side = "Candidate", Result = new() { ScenarioId = "fixture", Success = false, ErrorMessage = "load missing", Observations = new() { ["Proof"] = false }, Timeseries = new[] { new ProcessSample { TotalCpuTimeMs = 12 } } } } }
            };
            JsonReporter.SaveComparisonReport(suite, directory);
            AiSummaryFormatter.SaveFiles(suite, directory);
            var pending = ReviewPublisher.Publish(directory, finalize: false, exportCsv: true);
            Check(pending.ReviewStatus == "pending" && File.Exists(pending.ReportHtml) && File.Exists(pending.ReportMarkdown) && pending.CsvFiles.Count >= 2, "report publishes offline HTML, Markdown, CSV, review template and context");
            string html = File.ReadAllText(pending.ReportHtml);
            Check(!html.Contains("<script>bad</script>") && html.Contains("\\u003Cscript\\u003E"), "HTML embeds JSON safely without XSS escape");
            Check(!html.Contains("src=\"app.js\"") && !html.Contains("href=\"style.css\""), "standalone HTML has zero external script/stylesheet links");

            bool rejected = false;
            try { ReviewPublisher.Publish(directory, finalize: true); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "finalize rejects pending review");

            var review = JsonSerializer.Deserialize<ReviewPublisher.Review>(File.ReadAllText(pending.ReviewFile))!;
            review.Status = "complete"; review.Author.Model = "QA fixture model"; review.GeneratedUtc = DateTime.UtcNow.ToString("O");
            review.Summary = "QA fixture: evidence is inconclusive.";
            review.Findings.Add(new() { Title = "Evidence", Detail = "No product gain.", ScenarioId = "fixture", Severity = "warning" });
            review.RootCauses = new() { "Synthetic verification fixture." };
            review.OptimizationDirections = new() { "None — verification fixture." };
            review.RetestSuggestions = new() { "Run real target with >=5 rounds." };
            review.Limitations.Add("Synthetic fixture.");
            File.WriteAllText(pending.ReviewFile, JsonSerializer.Serialize(review));

            var complete = ReviewPublisher.Publish(directory, finalize: true);
            Check(complete.ReviewStatus == "complete" && complete.Revisions == 1, "finalize embeds completed AI review with extended fields");
            Check(ReviewPublisher.Publish(directory, finalize: true).Revisions == 1, "idempotent finalize does not duplicate history");

            // ReportCatalog.Scan with numeric ExecutionState in comparison report.json
            string catalogDir = Path.Combine(scratch.DirectoryPath, "catalog-numeric-enum");
            Directory.CreateDirectory(catalogDir);
            const string numericCompareJson = """
            {
              "BaselineTarget": "A.exe",
              "CandidateTarget": "B.exe",
              "TimestampUtc": "2026-12-05T00:00:00Z",
              "OverallVerdict": 0,
              "Scenarios": [{ "ScenarioId": "idle_empty", "Category": 0, "Verdict": 0 }],
              "Runs": [
                { "Round": 1, "Side": "Candidate", "Result": { "ScenarioId": "idle_empty", "Success": false, "ExecutionState": 2 } },
                { "Round": 2, "Side": "Candidate", "Result": { "ScenarioId": "idle_empty", "Success": true, "ExecutionState": 0 } }
              ]
            }
            """;
            File.WriteAllText(Path.Combine(catalogDir, "report.json"), numericCompareJson);
            var scanned = ReportCatalog.Scan(new[] { scratch.DirectoryPath });
            var foundEntry = scanned.FirstOrDefault(e => string.Equals(Path.GetFullPath(e.Directory), Path.GetFullPath(catalogDir), StringComparison.OrdinalIgnoreCase));
            Check(foundEntry != null && foundEntry.Kind == "comparison" && foundEntry.Verdict == "inconclusive", "ReportCatalog.Scan parses numeric ExecutionState without crashing and downgrades Unsupported to inconclusive");

            // ReportCatalog.Scan with PartialResult + NotRun (3) and single-run EvidenceInsufficient (4)
            string partialDir = Path.Combine(scratch.DirectoryPath, "catalog-partial-notrun");
            Directory.CreateDirectory(partialDir);
            const string partialNotRunJson = """
            {
              "BaselineTarget": "A.exe",
              "CandidateTarget": "B.exe",
              "TimestampUtc": "2026-12-05T01:00:00Z",
              "PartialResult": true,
              "OverallVerdict": 2,
              "Scenarios": [{ "ScenarioId": "idle_empty", "Category": 0, "Verdict": 2 }],
              "Runs": [
                { "Round": 1, "Side": "Candidate", "Result": { "ScenarioId": "idle_empty", "Success": false, "ExecutionState": 3 } }
              ]
            }
            """;
            File.WriteAllText(Path.Combine(partialDir, "report.json"), partialNotRunJson);

            string insuffDir = Path.Combine(scratch.DirectoryPath, "catalog-run-insuff");
            Directory.CreateDirectory(insuffDir);
            File.WriteAllText(Path.Combine(insuffDir, "run_metadata.json"), """{"Target":"B.exe","TimestampUtc":"2026-12-05T02:00:00Z"}""");
            File.WriteAllText(Path.Combine(insuffDir, "run_summary.json"), "{}");
            File.WriteAllText(Path.Combine(insuffDir, "run_evidence.json"), """[{"ScenarioId":"volume_routing_latency","Category":2,"Success":false,"ExecutionState":4,"Metrics":{}}]""");

            var scanned2 = ReportCatalog.Scan(new[] { scratch.DirectoryPath });
            var partialEntry = scanned2.FirstOrDefault(e => string.Equals(Path.GetFullPath(e.Directory), Path.GetFullPath(partialDir), StringComparison.OrdinalIgnoreCase));
            var insuffEntry = scanned2.FirstOrDefault(e => string.Equals(Path.GetFullPath(e.Directory), Path.GetFullPath(insuffDir), StringComparison.OrdinalIgnoreCase));
            Check(partialEntry != null && partialEntry.Verdict == "partial", "ReportCatalog.Scan preserves PartialResult with NotRun (3) instead of escalating to error");
            Check(insuffEntry != null && insuffEntry.Verdict == "inconclusive", "ReportCatalog.Scan classifies single-run EvidenceInsufficient (4) as inconclusive instead of error");
        });

        Case("sandbox", "Stable rule IDs and real JSONL", () =>
        {
            using var sandbox = new SonicRouteSandbox();
            sandbox.PopulateRules(4, "example.exe", triggerType: 0);
            var first = Directory.GetFiles(Path.Combine(sandbox.SandboxPath, "Automation")).Order().Select(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.Clone()).ToArray();
            sandbox.PopulateRules(4, "example.exe", triggerType: 0, hotkey: "Ctrl+Alt+Shift+F10");
            var second = Directory.GetFiles(Path.Combine(sandbox.SandboxPath, "Automation")).Order().Select(f => JsonDocument.Parse(File.ReadAllText(f)).RootElement.Clone()).ToArray();
            Check(first.Select(r => r.GetProperty("Id").GetString()).SequenceEqual(second.Select(r => r.GetProperty("Id").GetString())), "saving rules retains identities");
            Check(second.Select(r => r.GetProperty("Hotkey").GetString()).Distinct().Count() == 4, "distinct controlled hotkeys");
            string history = Path.Combine(sandbox.SandboxPath, "ExecutionHistory", "Lite"); Directory.CreateDirectory(history);
            File.WriteAllText(Path.Combine(history, "recent.jsonl"), JsonSerializer.Serialize(new { RuleId = second[0].GetProperty("Id").GetString(), ElapsedMs = 2500 }) + "\n{incomplete");
            Check(sandbox.ReadHistory().Length == 1, "history reader ignores incomplete JSONL tail");
        });

        Case("cleanup", "Owned temporary cleanup", () =>
        {
            string owned;
            using (var directory = new OwnedTestDirectory("Fixture"))
            {
                owned = directory.DirectoryPath;
                File.WriteAllText(Path.Combine(owned, "temporary.txt"), "owned fixture");
            }
            Check(!Directory.Exists(owned), "temporary material is removed after owned lifetime");
            bool rejected = false;
            try { using var invalid = new OwnedTestDirectory("Fixture", name: "../escape"); } catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "directory traversal rejected");
        });

        if (Selected("studio"))
        {
            try
            {
                await VerifyStudioServerSecurityAsync(scratch.DirectoryPath).ConfigureAwait(false);
            }
            catch (Exception error) { _failed++; Console.WriteLine("FAIL studio security checks: " + error.Message); }
        }

        if (Selected("capabilities"))
        {
            try
            {
                var caps = await CapabilityDetector.DetectAsync(realSonicRouteExe).ConfigureAwait(false);
                Check(caps.Capabilities.Count >= 10 && caps.Scenarios.Count == ScenarioRegistry.GetAll().Count, "capability detector evaluates every registered scenario");
            }
            catch (Exception error) { _failed++; Console.WriteLine("FAIL capability checks: " + error.Message); }
        }

        if (Selected("lifecycle"))
        {
            try
            {
                string self = BenchmarkWorkerExecutable.Resolve();
                using (var monitor = ProcessMonitor.Launch(self, "__worker threads 2500", measureStartupLatency: false))
                {
                    monitor.Start();
                    await Task.Delay(1600).ConfigureAwait(false);
                    var metrics = await monitor.StopAsync().ConfigureAwait(false);
                    Check(metrics.MeasurementValid && metrics.SampleCount >= 7 && metrics.PrivateBytes.Mean > 0, "owned native process produces valid CPU/memory/handle samples");
                    if (Environment.Is64BitProcess)
                        Check(metrics.CounterReference is { CounterReversal: false, SeparationMs: >= 0 }
                            && monitor.Samples[0].InstantCpuPercentPerCore == null, "independent process snapshot and an undefined initial CPU rate");
                    Check(metrics.ThreadCount.Max - metrics.ThreadCount.Min >= 4, "native thread changes observed after Process.Refresh");
                    using var reference = Process.GetProcessById(monitor.ProcessId);
                    using (var attached = ProcessMonitor.Attach(monitor.ProcessId))
                    {
                        bool rejected = false; try { attached.Kill(); } catch (InvalidOperationException) { rejected = true; }
                        Check(rejected && !reference.HasExited, "attached processes cannot be killed by monitor API");
                    }
                    monitor.Dispose();
                    Check(reference.WaitForExit(1500), "disposing monitor terminates owned process");
                }

                // Live NativeMethods.CountProcessSockets verification against loopback TCP + UDP sockets
                using (var tcpListener = new TcpListener(IPAddress.Loopback, 0))
                using (var udpClient = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                {
                    tcpListener.Start();
                    byte[]? sockBuf = null;
                    var (tcpCount, udpCount) = NativeMethods.CountProcessSockets(Environment.ProcessId, ref sockBuf);
                    Check(tcpCount.HasValue && tcpCount.Value >= 1 && udpCount.HasValue && udpCount.Value >= 1,
                        "NativeMethods.CountProcessSockets observes active loopback TCP and UDP sockets without returning null");
                }
            }
            catch (Exception error) { _failed++; Console.WriteLine("FAIL lifecycle checks: " + error.Message); }
        }

        if (!string.IsNullOrWhiteSpace(realSonicRouteExe))
        {
            try
            {
                var result = await BenchmarkRunner.RunScenarioAsync(new IdleEmptyScenario(),
                    new BenchmarkContext { TargetExecutable = realSonicRouteExe, Tier = BenchmarkTier.Quick, CustomDurationSeconds = 1.0 }).ConfigureAwait(false);
                Check(result.Success && result.Observations.ContainsKey("SandboxEvidence"), "explicit real SonicRoute target confirms isolated readiness and measurement");
            }
            catch (Exception error) { _failed++; Console.WriteLine("FAIL explicit target: " + error); }
        }
        else Console.WriteLine("NOT TESTED actual SonicRoute (supply --target explicitly; no auto-discovered user application is started)");

        Console.WriteLine($"RESULT passed={_passed} failed={_failed} reportFixture={output}");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task VerifyStudioServerSecurityAsync(string workspaceRoot)
    {
        string? prevStateDir = Environment.GetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_DIR");
        string? prevBaselinesDir = Environment.GetEnvironmentVariable("SONICROUTE_BENCHMARK_BASELINES_DIR");
        string isolatedStateDir = Path.Combine(workspaceRoot, "studio-state", "jobs");
        string isolatedBaselinesDir = Path.Combine(workspaceRoot, "studio-state", "baselines");
        Directory.CreateDirectory(isolatedStateDir);
        Directory.CreateDirectory(isolatedBaselinesDir);
        Environment.SetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_DIR", isolatedStateDir);
        Environment.SetEnvironmentVariable("SONICROUTE_BENCHMARK_BASELINES_DIR", isolatedBaselinesDir);

        using var server = new StudioServer(port: 0, workspaceRoot: workspaceRoot);
        using var serverCts = new CancellationTokenSource();
        var serverTask = server.RunAsync(openBrowser: false, serverCts.Token, quiet: true);

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl), Timeout = TimeSpan.FromSeconds(10) };

        // Wait until listener accepts GET /
        HttpResponseMessage? rootResp = null;
        for (int i = 0; i < 20; i++)
        {
            try
            {
                rootResp = await http.GetAsync("/").ConfigureAwait(false);
                break;
            }
            catch { await Task.Delay(50).ConfigureAwait(false); }
        }

        try
        {
            Check(rootResp != null && rootResp.StatusCode == HttpStatusCode.OK
                && rootResp.Headers.TryGetValues("X-Frame-Options", out var xfo) && xfo.Contains("DENY")
                && rootResp.Headers.TryGetValues("X-Content-Type-Options", out var xcto) && xcto.Contains("nosniff")
                && rootResp.Headers.TryGetValues("Content-Security-Policy", out _),
                "StudioServer GET / returns 200 with strict security headers");

            // Bad Host header -> 403
            using (var badHostReq = new HttpRequestMessage(HttpMethod.Get, "/api/scenarios"))
            {
                badHostReq.Headers.Host = $"evil.example:{server.Port}";
                badHostReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(badHostReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.Forbidden, "StudioServer rejects bad Host header with 403");
            }

            // Cross-site Origin & Sec-Fetch-Site -> 403
            using (var badOriginReq = new HttpRequestMessage(HttpMethod.Get, "/api/scenarios"))
            {
                badOriginReq.Headers.Add("Origin", "https://evil.example");
                badOriginReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(badOriginReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.Forbidden, "StudioServer rejects cross-site Origin header with 403");
            }

            using (var crossSiteReq = new HttpRequestMessage(HttpMethod.Get, "/api/scenarios"))
            {
                crossSiteReq.Headers.Add("Sec-Fetch-Site", "cross-site");
                crossSiteReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(crossSiteReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.Forbidden, "StudioServer rejects Sec-Fetch-Site: cross-site with 403");
            }

            // Missing token -> 401
            using (var noTokenResp = await http.GetAsync("/api/scenarios").ConfigureAwait(false))
            {
                Check(noTokenResp.StatusCode == HttpStatusCode.Unauthorized, "StudioServer rejects missing session token with 401");
            }

            // ?token= on POST -> 401 (only GET /api/events allows query token)
            using (var queryTokenPost = new HttpRequestMessage(HttpMethod.Post, $"/api/plan?token={Uri.EscapeDataString(server.SessionToken)}")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            })
            {
                using var resp = await http.SendAsync(queryTokenPost).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.Unauthorized, "StudioServer rejects ?token= query auth on POST with 401");
            }

            // /api/report?dir=C:\Windows traversal -> 403
            using (var travReq = new HttpRequestMessage(HttpMethod.Get, "/api/report?dir=" + Uri.EscapeDataString(@"C:\Windows")))
            {
                travReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(travReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.Forbidden, "StudioServer blocks /api/report path traversal outside allowed roots with 403");
            }

            // Valid GET /api/report returns 200 purely in-memory with ZERO disk writes
            string roReportDir = Path.Combine(workspaceRoot, "benchmarks", "studio-ro-check");
            Directory.CreateDirectory(roReportDir);
            File.WriteAllText(Path.Combine(roReportDir, "report.json"),
                """{"BaselineTarget":"A.exe","CandidateTarget":"B.exe","OverallVerdict":"Pass","Scenarios":[{"ScenarioId":"idle_empty","Category":"Performance","Verdict":"Pass"}],"Runs":[]}""");
            using (var roReq = new HttpRequestMessage(HttpMethod.Get, "/api/report?dir=" + Uri.EscapeDataString(roReportDir)))
            {
                roReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(roReq).ConfigureAwait(false);
                string roBody = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.OK
                    && roBody.Contains("\"ViewerSchemaVersion\"", StringComparison.Ordinal)
                    && !File.Exists(Path.Combine(roReportDir, "report-view.json"))
                    && !File.Exists(Path.Combine(roReportDir, "ai-review.json")),
                    "StudioServer GET /api/report serves read-only view JSON with zero disk writes");
            }

            // Malformed JSON -> 400
            using (var badJsonReq = new HttpRequestMessage(HttpMethod.Post, "/api/plan")
            {
                Content = new StringContent("{not-valid-json", Encoding.UTF8, "application/json")
            })
            {
                badJsonReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(badJsonReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.BadRequest, "StudioServer rejects malformed JSON with 400");
            }

            // UNC Baseline on POST /api/plan and POST /api/jobs/start -> 400 (never probes SMB)
            string selfExe = BenchmarkWorkerExecutable.Resolve();
            using (var uncPlanReq = new HttpRequestMessage(HttpMethod.Post, "/api/plan")
            {
                Content = new StringContent(JsonSerializer.Serialize(new BenchmarkRunConfig
                {
                    Command = "compare",
                    Baseline = @"\\evil.example\share\fake.exe",
                    Candidate = selfExe,
                    Scenarios = new() { "tool_self_overhead" }
                }), Encoding.UTF8, "application/json")
            })
            {
                uncPlanReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(uncPlanReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.BadRequest, "StudioServer POST /api/plan rejects UNC Baseline with 400");
            }

            using (var uncJobReq = new HttpRequestMessage(HttpMethod.Post, "/api/jobs/start")
            {
                Content = new StringContent(JsonSerializer.Serialize(new BenchmarkRunConfig
                {
                    Command = "compare",
                    Baseline = @"\\evil.example\share\fake.json",
                    Candidate = selfExe,
                    Scenarios = new() { "tool_self_overhead" },
                    Rounds = 1,
                    DurationSeconds = 1.0
                }), Encoding.UTF8, "application/json")
            })
            {
                uncJobReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(uncJobReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.BadRequest, "StudioServer POST /api/jobs/start rejects UNC Baseline JSON with 400");
            }

            // Oversized body (>256 KB) -> 413
            using (var bigReq = new HttpRequestMessage(HttpMethod.Post, "/api/plan")
            {
                Content = new StringContent("{\"Profile\":\"" + new string('a', 300_000) + "\"}", Encoding.UTF8, "application/json")
            })
            {
                bigReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(bigReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.RequestEntityTooLarge, "StudioServer rejects oversized >256KB body with 413");
            }

            // /api/jobs/cancel (empty job id slice bug) -> 400 or 404 (never 500)
            using (var badCancelReq = new HttpRequestMessage(HttpMethod.Post, "/api/jobs/cancel"))
            {
                badCancelReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(badCancelReq).ConfigureAwait(false);
                Check(resp.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, "StudioServer handles /api/jobs/cancel cleanly with 400/404");
            }

            // Stored baseline lookup + drive-relative/CWD .json rejection on GET /api/baselines/{name}
            var storedBase = new StoredBaseline
            {
                Name = "studio_verify_base",
                TargetPath = selfExe,
                Version = "2.0.0",
                Profile = "Light",
                Scenarios = new() { ["tool_self_overhead"] = Summary(50, 2) },
                Rounds = new() { ["tool_self_overhead"] = new() { Summary(50, 2) } }
            };
            BaselineStore.Save(storedBase.Name, storedBase);

            using (var getBaseReq = new HttpRequestMessage(HttpMethod.Get, "/api/baselines/studio_verify_base"))
            {
                getBaseReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(getBaseReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.OK, "StudioServer GET /api/baselines/{name} returns 200 for stored baseline");
            }

            using (var badBaseReq = new HttpRequestMessage(HttpMethod.Get, "/api/baselines/C%3Astudio_verify_base.json"))
            {
                badBaseReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(badBaseReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.BadRequest, "StudioServer GET /api/baselines/{name} rejects drive-relative path with 400");
            }

            // Stored-baseline compare POST /api/jobs/start (202) + concurrent single-active-job lock (409) + cancel
            var jobCfgJson = JsonSerializer.Serialize(new BenchmarkRunConfig
            {
                Command = "compare",
                Baseline = "studio_verify_base",
                Candidate = selfExe,
                Profile = "light",
                Scenarios = new() { "tool_self_overhead" },
                Rounds = 1,
                DurationSeconds = 3.0,
                WarmupSeconds = 0
            });
            string? startedJobId = null;
            using (var startReq1 = new HttpRequestMessage(HttpMethod.Post, "/api/jobs/start")
            {
                Content = new StringContent(jobCfgJson, Encoding.UTF8, "application/json")
            })
            {
                startReq1.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp1 = await http.SendAsync(startReq1).ConfigureAwait(false);
                string body1 = await resp1.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (resp1.StatusCode == HttpStatusCode.Accepted)
                {
                    using var doc = JsonDocument.Parse(body1);
                    if (doc.RootElement.TryGetProperty("jobId", out var jid)) startedJobId = jid.GetString();
                }
                Check(resp1.StatusCode == HttpStatusCode.Accepted && !string.IsNullOrEmpty(startedJobId),
                    "StudioServer POST /api/jobs/start accepts stored baseline name in compare mode with 202");
            }

            using (var startReq2 = new HttpRequestMessage(HttpMethod.Post, "/api/jobs/start")
            {
                Content = new StringContent(jobCfgJson, Encoding.UTF8, "application/json")
            })
            {
                startReq2.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp2 = await http.SendAsync(startReq2).ConfigureAwait(false);
                string body2 = await resp2.Content.ReadAsStringAsync().ConfigureAwait(false);
                Check(resp2.StatusCode == HttpStatusCode.Conflict && body2.Contains(startedJobId ?? "", StringComparison.Ordinal),
                    "StudioServer enforces single-active-job lock with 409 Conflict");
            }

            if (!string.IsNullOrEmpty(startedJobId))
            {
                bool canceledOk = false;
                for (int attempt = 0; attempt < 15; attempt++)
                {
                    using var cancelReq = new HttpRequestMessage(HttpMethod.Post, $"/api/jobs/{Uri.EscapeDataString(startedJobId)}/cancel");
                    cancelReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                    using var cancelResp = await http.SendAsync(cancelReq).ConfigureAwait(false);
                    if (cancelResp.StatusCode == HttpStatusCode.OK) { canceledOk = true; break; }
                    await Task.Delay(100).ConfigureAwait(false);
                }
                Check(canceledOk, "StudioServer POST /api/jobs/{id}/cancel safely cancels active job");
            }

            // Valid GET /api/scenarios & GET /api/capabilities -> 200
            using (var scReq = new HttpRequestMessage(HttpMethod.Get, "/api/scenarios"))
            {
                scReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(scReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.OK, "StudioServer GET /api/scenarios returns 200 with valid token");
            }

            using (var capReq = new HttpRequestMessage(HttpMethod.Get, "/api/capabilities"))
            {
                capReq.Headers.Add("X-BenchmarkLab-Token", server.SessionToken);
                using var resp = await http.SendAsync(capReq).ConfigureAwait(false);
                Check(resp.StatusCode == HttpStatusCode.OK, "StudioServer GET /api/capabilities returns 200 with valid token");
            }
        }
        finally
        {
            rootResp?.Dispose();
            serverCts.Cancel();
            await Task.WhenAny(serverTask, Task.Delay(5000)).ConfigureAwait(false);
            Environment.SetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_DIR", prevStateDir);
            Environment.SetEnvironmentVariable("SONICROUTE_BENCHMARK_BASELINES_DIR", prevBaselinesDir);
        }
    }

    public static async Task<int> RunWorkerAsync(string[] args)
    {
        string mode = args.ElementAtOrDefault(0) ?? "idle";
        if (mode.Equals("audio-source", StringComparison.OrdinalIgnoreCase))
            return WasapiAudioHarness.RunAudioSourceWorker(args.Skip(1).ToArray());

        int duration = int.TryParse(args.ElementAtOrDefault(1), out int parsed) ? Math.Clamp(parsed, 1, 600_000) : 2000;
        if (mode == "threads")
        {
            await Task.Delay(350).ConfigureAwait(false);
            using var done = new ManualResetEventSlim();
            var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() => done.Wait()) { IsBackground = true }).ToArray();
            foreach (var thread in threads) thread.Start();
            await Task.Delay(650).ConfigureAwait(false);
            done.Set();
            foreach (var thread in threads) thread.Join();
            await Task.Delay(Math.Max(1, duration - 1000)).ConfigureAwait(false);
        }
        else if (mode == "cpu")
        {
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < duration) Thread.SpinWait(1000);
        }
        else await Task.Delay(duration).ConfigureAwait(false);
        return 0;
    }
}
