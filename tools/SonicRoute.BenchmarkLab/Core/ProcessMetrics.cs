namespace SonicRoute.BenchmarkLab.Core;

public enum LatencyMeasurementMethod
{
    DirectEndToEnd,       // Real wall-clock / loopback end-to-end measurement in shared monotonic clock
    InProcessTimestamp,   // Software internal timestamp (e.g. SonicRoute MirrorMeasurement / HostStatus)
    OsProxy,              // OS proxy indicator (e.g. WaitForInputIdle, visible native HWND)
    CrossDeviceEstimated, // Cross-device measurement with clock offset + RTT/2 uncertainty bound
    Unmeasured            // Cannot be accurately measured in current environment
}

public enum ScenarioExecutionState
{
    Completed,            // Ran and met all workload verification checks
    Failed,               // Runtime/workload/process crash or verification failure
    Unsupported,          // Environment/target lacks required capability (NOT a pass!)
    NotRun,               // Excluded/not executed (e.g. canceled before reaching)
    EvidenceInsufficient  // Ran but insufficient valid samples or excessive noise/gaps
}

public sealed class ProcessSample
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public double ElapsedMs { get; set; }
    public double CollectionDurationMs { get; set; }

    public double TotalCpuTimeMs { get; set; }
    public double UserCpuTimeMs { get; set; }
    public double KernelCpuTimeMs { get; set; }
    public ulong? CpuCycles { get; set; }
    public bool IsTrailingShortSample { get; set; }
    public bool IsStopEndpointSample { get; set; }

    public double? InstantCpuPercentMachine { get; set; }
    public double? InstantCpuPercentPerCore { get; set; }

    public long WorkingSetBytes { get; set; }
    public long PeakWorkingSetBytes { get; set; }
    public long PrivateBytes { get; set; }
    public long? PrivateWorkingSetBytes { get; set; }
    public uint PageFaultCount { get; set; }

    public int ThreadCount { get; set; }
    public int HandleCount { get; set; }
    public int? GdiObjectCount { get; set; }
    public int? UserObjectCount { get; set; }

    public ulong IoReadBytes { get; set; }
    public ulong IoWriteBytes { get; set; }
    public ulong IoReadOps { get; set; }
    public ulong IoWriteOps { get; set; }

    public int? TcpSocketCount { get; set; }
    public int? UdpSocketCount { get; set; }

    public long? ManagedMemoryBytes { get; set; }
    public long? TotalAllocatedBytes { get; set; }
}

public sealed class MetricStatistics
{
    public int Count { get; set; }
    public double Mean { get; set; }
    public double Median { get; set; } // P50
    public double P90 { get; set; }
    public double P95 { get; set; }
    public double P99 { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    public double StartValue { get; set; }
    public double EndValue { get; set; }
    public double Delta { get; set; } // End - Start
    public double TrendDelta { get; set; } // Explicit endpoint delta (separate from OLS slope)
    public double TrendPerSecond { get; set; } // Endpoint rate of change per second
    public double LinearSlopePerSecond { get; set; } // OLS linear regression slope per second (0 when OLS not computed)
    public double LinearSlopeR2 { get; set; } // Coefficient of determination (0..1)
    public double StandardDeviation { get; set; }
    public double CoefficientOfVariation => Mean != 0 ? StandardDeviation / Math.Abs(Mean) : 0;

    public static MetricStatistics Calculate(IReadOnlyList<double> values, double durationSeconds)
    {
        if (values == null || values.Count == 0) return new MetricStatistics();

        var finite = values.Where(double.IsFinite).ToArray();
        if (finite.Length == 0) return new MetricStatistics();

        // Keep the time-ordered values for endpoints and sums; sort just one compact copy.
        var sorted = (double[])finite.Clone();
        Array.Sort(sorted);
        int count = sorted.Length;

        double mean = finite.Average();
        double min = sorted[0];
        double max = sorted[count - 1];
        double median = Percentile(sorted, 0.50);
        double p90 = Percentile(sorted, 0.90);
        double p95 = Percentile(sorted, 0.95);
        double p99 = Percentile(sorted, 0.99);

        double start = finite[0];
        double end = finite[count - 1];
        double delta = end - start;
        double trend = durationSeconds > 0 ? delta / durationSeconds : 0;

        double sumSq = finite.Sum(v => (v - mean) * (v - mean));
        double stdDev = count > 1 ? Math.Sqrt(sumSq / (count - 1)) : 0;

        return new MetricStatistics
        {
            Count = count,
            Mean = mean,
            Median = median,
            P90 = p90,
            P95 = p95,
            P99 = p99,
            Min = min,
            Max = max,
            StartValue = start,
            EndValue = end,
            Delta = delta,
            TrendDelta = delta,
            TrendPerSecond = trend,
            LinearSlopePerSecond = 0,
            LinearSlopeR2 = 0,
            StandardDeviation = stdDev
        };
    }

    public static MetricStatistics CalculateTimeWeighted(IReadOnlyList<ProcessSample> samples, Func<ProcessSample, double> selector, double seconds)
    {
        return CalculateTimeWeighted(samples, (Func<ProcessSample, double?>)(s =>
        {
            double v = selector(s);
            return double.IsFinite(v) ? (double?)v : null;
        }), seconds) ?? new MetricStatistics();
    }

    public static MetricStatistics? CalculateTimeWeighted(IReadOnlyList<ProcessSample> samples, Func<ProcessSample, double?> selector, double seconds)
    {
        if (samples == null || samples.Count == 0) return null;

        var validTimes = new List<double>(samples.Count);
        var validValues = new List<double>(samples.Count);
        for (int i = 0; i < samples.Count; i++)
        {
            double t = samples[i].ElapsedMs;
            double? v = selector(samples[i]);
            if (!double.IsFinite(t) || !v.HasValue || !double.IsFinite(v.Value)) continue;
            validTimes.Add(t);
            validValues.Add(v.Value);
        }

        // Missing GUI or private-WS reads can straddle a peak. Do not interpolate across a failed read.
        if (validValues.Count != samples.Count) return null;

        double effectiveSeconds = seconds > 0
            ? seconds
            : (validTimes.Count > 1 ? Math.Max(0, (validTimes[^1] - validTimes[0]) / 1000.0) : 0);

        var result = Calculate(validValues, effectiveSeconds);

        double area = 0, span = 0;
        for (int i = 1; i < validValues.Count; i++)
        {
            double delta = validTimes[i] - validTimes[i - 1];
            if (!double.IsFinite(delta) || delta <= 0) continue;
            area += (validValues[i - 1] + validValues[i]) * 0.5 * delta;
            span += delta;
        }
        if (span > 0)
        {
            double weightedMean = area / span;
            result.Mean = weightedMean;
            if (validValues.Count > 1)
            {
                // Time-weighted sample variance consistent with trapezoidal Mean.
                double wVarSum = 0, wSum = 0, wSqSum = 0;
                for (int i = 0; i < validValues.Count; i++)
                {
                    double w = 0;
                    if (i > 0)
                    {
                        double dPrev = validTimes[i] - validTimes[i - 1];
                        if (double.IsFinite(dPrev) && dPrev > 0) w += dPrev * 0.5;
                    }
                    if (i + 1 < validValues.Count)
                    {
                        double dNext = validTimes[i + 1] - validTimes[i];
                        if (double.IsFinite(dNext) && dNext > 0) w += dNext * 0.5;
                    }
                    double diff = validValues[i] - weightedMean;
                    wVarSum += w * diff * diff;
                    wSum += w;
                    wSqSum += w * w;
                }
                double denom = wSum - (wSum > 0 ? wSqSum / wSum : 0);
                result.StandardDeviation = denom > 1e-12 ? Math.Sqrt(Math.Max(0, wVarSum / denom)) : 0;
            }
        }

        // Compute true OLS linear regression slope (units/second) and R² whenever n >= 2
        if (validValues.Count >= 2)
        {
            var xs = new double[validTimes.Count];
            for (int i = 0; i < validTimes.Count; i++) xs[i] = validTimes[i] / 1000.0;
            var (slope, r2) = CalculateLinearRegression(xs, validValues);
            result.LinearSlopePerSecond = slope;
            result.LinearSlopeR2 = r2;
        }

        return result;
    }

    public static (double Slope, double R2) CalculateLinearRegression(IReadOnlyList<double> xs, IReadOnlyList<double> ys)
    {
        int n = Math.Min(xs.Count, ys.Count);
        if (n < 2) return (0, 0);

        double meanX = 0, meanY = 0;
        int valid = 0;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(xs[i]) || !double.IsFinite(ys[i])) continue;
            meanX += xs[i];
            meanY += ys[i];
            valid++;
        }
        if (valid < 2) return (0, 0);
        meanX /= valid;
        meanY /= valid;

        double sxx = 0, sxy = 0, syy = 0;
        for (int i = 0; i < n; i++)
        {
            if (!double.IsFinite(xs[i]) || !double.IsFinite(ys[i])) continue;
            double dx = xs[i] - meanX;
            double dy = ys[i] - meanY;
            sxx += dx * dx;
            sxy += dx * dy;
            syy += dy * dy;
        }
        if (sxx <= 1e-12) return (0, 0);
        double slope = sxy / sxx;
        double r2 = syy <= 1e-12 ? 0 : Math.Clamp((sxy * sxy) / (sxx * syy), 0, 1);
        return (slope, r2);
    }

    public static double Percentile(IReadOnlyList<double> sorted, double percentile)
    {
        if (sorted.Count == 0) return 0;
        if (sorted.Count == 1) return sorted[0];
        double index = Math.Clamp(percentile, 0, 1) * (sorted.Count - 1);
        int low = (int)Math.Floor(index);
        int high = (int)Math.Ceiling(index);
        if (low == high) return sorted[low];
        double fraction = index - low;
        return sorted[low] * (1.0 - fraction) + sorted[high] * fraction;
    }
}

public sealed class LatencyHistogramBin
{
    public double LowerMs { get; set; }
    public double UpperMs { get; set; }
    public int Count { get; set; }
}

public sealed class LatencySeries
{
    public string Name { get; set; } = string.Empty;
    public string Stage { get; set; } = "EndToEnd";
    public string Unit { get; set; } = "ms";
    public LatencyMeasurementMethod Method { get; set; } = LatencyMeasurementMethod.DirectEndToEnd;
    public string ClockDomain { get; set; } = "LocalQpc"; // LocalQpc | CrossDeviceClockSynced | Unmeasured
    public string? CaptureFormat { get; set; }
    public double? ClockOffsetMs { get; set; }
    public double? ClockUncertaintyMs { get; set; }
    public string Notes { get; set; } = string.Empty;
    public string? ConfidenceNote { get; set; }

    public int ValidSampleCount { get; set; }
    public int DroppedSampleCount { get; set; }
    public int AttemptedCount { get; set; }
    public int TimeoutCensoredCount { get; set; }
    public double? ObservationWindowMs { get; set; }
    public bool CensoredP95Exceeded { get; set; }
    public bool CensoredP99Exceeded { get; set; }
    public bool AllowNegativeValues { get; set; }
    public double P50 { get; set; }
    public double P90 { get; set; }
    public double P95 { get; set; }
    public double P99 { get; set; }
    public double Mean { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    public double StdDev { get; set; }
    public double? MeanCi95Lower { get; set; }
    public double? MeanCi95Upper { get; set; }
    public double? MedianCi95Lower { get; set; }
    public double? MedianCi95Upper { get; set; }
    public double? MeasurementUncertaintyMs { get; set; }
    public double? DriftSlopeMsPerMin { get; set; }
    public double? DriftPpm { get; set; }
    public double? DriftR2 { get; set; }
    public bool? HasAdjacentSamples { get; set; }
    public int AdjacentPairCount { get; set; }
    internal string JitterLabel => JitterAvailable ? $"{JitterMs:F2} ms" : "unavailable";
    public bool JitterAvailable => AdjacentPairCount > 0 || ((HasAdjacentSamples ?? ValidSampleCount >= 2) && DroppedSampleCount == 0);
    public double JitterMs { get; set; } // Mean absolute difference between consecutive matched samples
    public double PacketLossPercent { get; set; }
    public List<LatencyHistogramBin> Histogram { get; set; } = new();
    public List<double> SamplesMs { get; set; } = new();

    public static LatencySeries FromSamples(
        string name,
        string stage,
        IReadOnlyList<double> samplesMs,
        LatencyMeasurementMethod method,
        int droppedSamples = 0,
        string clockDomain = "LocalQpc",
        double? clockOffsetMs = null,
        double? clockUncertaintyMs = null,
        string notes = "",
        bool allowNegative = false,
        int timeoutCensoredCount = 0,
        double? observationWindowMs = null,
        IReadOnlyList<double>? adjacentDeltasMs = null,
        double? measurementUncertaintyMs = null,
        int? attemptedCount = null)
    {
        int invalidCount = 0;
        var valid = new List<double>(samplesMs?.Count ?? 0);
        if (samplesMs != null)
        {
            foreach (double v in samplesMs)
            {
                if (double.IsFinite(v) && (allowNegative || v >= 0)) valid.Add(v);
                else invalidCount++;
            }
        }

        int totalDropped = Math.Max(0, droppedSamples) + invalidCount;
        int censored = Math.Max(0, Math.Min(timeoutCensoredCount, totalDropped));
        int totalAttempted = attemptedCount.HasValue
            ? Math.Max(attemptedCount.Value, valid.Count + totalDropped)
            : valid.Count + totalDropped;
        string? confidenceNote = valid.Count switch
        {
            0 => "No valid latency samples collected.",
            1 => "Single observation: percentile fields repeat the sole value and do not estimate a latency distribution.",
            < 10 => $"Small sample size (N={valid.Count}): P90, P95 and P99 are descriptive interpolations with high uncertainty.",
            < 20 => $"Small sample size (N={valid.Count}): P95 and P99 tail percentiles have high uncertainty (recommend N>=20 for P95, N>=100 for P99).",
            < 100 => $"Moderate sample size (N={valid.Count}): P99 tail percentile has elevated uncertainty (recommend N>=100 for stable P99).",
            _ => null
        };
        if (censored > 0 && observationWindowMs.HasValue)
        {
            string censorMsg = $"{censored} right-censored timeout(s) exceeded {observationWindowMs.Value:F0} ms observation window; uncensored percentiles describe surviving samples only.";
            confidenceNote = string.IsNullOrWhiteSpace(confidenceNote) ? censorMsg : confidenceNote + " " + censorMsg;
        }

        var series = new LatencySeries
        {
            Name = name,
            Stage = stage,
            Method = valid.Count == 0 ? LatencyMeasurementMethod.Unmeasured : method,
            ClockDomain = clockDomain,
            ClockOffsetMs = clockOffsetMs,
            ClockUncertaintyMs = clockUncertaintyMs,
            Notes = notes,
            ConfidenceNote = confidenceNote,
            ValidSampleCount = valid.Count,
            DroppedSampleCount = totalDropped,
            AttemptedCount = totalAttempted,
            TimeoutCensoredCount = censored,
            ObservationWindowMs = observationWindowMs,
            AllowNegativeValues = allowNegative,
            MeasurementUncertaintyMs = measurementUncertaintyMs,
            SamplesMs = valid
        };

        if (totalAttempted > 0) series.PacketLossPercent = (double)totalDropped / totalAttempted * 100.0;

        if (valid.Count == 0) return series;

        var sorted = valid.OrderBy(v => v).ToList();
        series.Min = sorted[0];
        series.Max = sorted[^1];
        series.Mean = valid.Average();
        series.P50 = MetricStatistics.Percentile(sorted, 0.50);
        series.P90 = MetricStatistics.Percentile(sorted, 0.90);
        series.P95 = MetricStatistics.Percentile(sorted, 0.95);
        series.P99 = MetricStatistics.Percentile(sorted, 0.99);
        series.StdDev = valid.Count > 1
            ? Math.Sqrt(valid.Sum(v => (v - series.Mean) * (v - series.Mean)) / (valid.Count - 1))
            : 0;

        // 95% confidence interval for mean (Student-t) and median (exact binomial order statistic)
        if (valid.Count >= 3)
        {
            double tCrit = Comparison.RoundStatistics.Critical95(valid.Count - 1);
            double halfWidth = tCrit * series.StdDev / Math.Sqrt(valid.Count);
            series.MeanCi95Lower = series.Mean - halfWidth;
            series.MeanCi95Upper = series.Mean + halfWidth;
        }
        if (valid.Count >= 6)
        {
            // Normal approximation to binomial(n, 0.5) order statistics (exact enough for n>=6, clamped to bounds)
            double margin = 1.959964 * Math.Sqrt(valid.Count) * 0.5;
            int loIdx = Math.Clamp((int)Math.Floor(valid.Count * 0.5 - margin), 0, valid.Count - 1);
            int hiIdx = Math.Clamp((int)Math.Ceiling(valid.Count * 0.5 + margin) - 1, 0, valid.Count - 1);
            series.MedianCi95Lower = sorted[loIdx];
            series.MedianCi95Upper = sorted[hiIdx];
        }

        // Right-censored percentile boundary check: treat TimeoutCensoredCount as > ObservationWindowMs
        if (censored > 0 && observationWindowMs.HasValue)
        {
            int survivalN = valid.Count + censored;
            double rank95 = 0.95 * (survivalN - 1);
            double rank99 = 0.99 * (survivalN - 1);
            series.CensoredP95Exceeded = Math.Ceiling(rank95) >= valid.Count;
            series.CensoredP99Exceeded = Math.Ceiling(rank99) >= valid.Count;
        }

        if (adjacentDeltasMs != null)
        {
            var finiteAdj = adjacentDeltasMs.Where(d => double.IsFinite(d) && d >= 0).ToArray();
            series.AdjacentPairCount = finiteAdj.Length;
            series.HasAdjacentSamples = finiteAdj.Length > 0;
            series.JitterMs = finiteAdj.Length > 0 ? finiteAdj.Average() : 0;
        }
        else if (valid.Count > 1)
        {
            double deltaSum = 0;
            for (int i = 1; i < valid.Count; i++) deltaSum += Math.Abs(valid[i] - valid[i - 1]);
            series.JitterMs = deltaSum / (valid.Count - 1);
            if (totalDropped == 0)
                series.AdjacentPairCount = valid.Count - 1;
        }

        series.Histogram = BuildHistogram(sorted, Math.Clamp(sorted.Count / 3, 5, 16));
        return series;
    }

    private static List<LatencyHistogramBin> BuildHistogram(List<double> sorted, int binCount)
    {
        var bins = new List<LatencyHistogramBin>();
        if (sorted.Count == 0) return bins;
        double min = sorted[0], max = sorted[^1];
        if (max - min < 1e-6)
        {
            bins.Add(new LatencyHistogramBin { LowerMs = min, UpperMs = max, Count = sorted.Count });
            return bins;
        }
        double width = (max - min) / binCount;
        for (int i = 0; i < binCount; i++)
        {
            double lo = min + i * width;
            double hi = i == binCount - 1 ? max : min + (i + 1) * width;
            bins.Add(new LatencyHistogramBin { LowerMs = Math.Round(lo, 3), UpperMs = Math.Round(hi, 3), Count = 0 });
        }
        foreach (double v in sorted)
        {
            int idx = (int)Math.Floor((v - min) / width);
            if (idx >= binCount) idx = binCount - 1;
            if (idx < 0) idx = 0;
            bins[idx].Count++;
        }
        return bins;
    }
}

public sealed class LatencyStageBreakdown
{
    public string StageName { get; set; } = string.Empty;
    public LatencyMeasurementMethod Method { get; set; } = LatencyMeasurementMethod.InProcessTimestamp;
    public double? MedianMs { get; set; }
    public double? P95Ms { get; set; }
    public double? P99Ms { get; set; }
    public double? MeanMs { get; set; }
    public string Notes { get; set; } = string.Empty;
}

public sealed class LatencyReport
{
    public string PrimaryMetricName { get; set; } = string.Empty;
    public List<LatencySeries> Series { get; set; } = new();
    public List<LatencyStageBreakdown> Stages { get; set; } = new();
    public double? MultiOutputSyncSkewMs { get; set; }
    public string? BottleneckSummary { get; set; }
    public List<string> UnmeasuredSegments { get; set; } = new();
    public List<string> Caveats { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public LatencySeries? PrimarySeries
    {
        get
        {
            if (string.IsNullOrWhiteSpace(PrimaryMetricName)) return null;
            var selected = Series.Where(s => string.Equals(s.Name, PrimaryMetricName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            return selected.Length == 1 ? selected[0] : null;
        }
    }
}

public sealed class StabilityEvent
{
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public double ElapsedSeconds { get; set; }
    public string Severity { get; set; } = "Info"; // Info | Warning | Error | Recovery
    public string Kind { get; set; } = string.Empty; // Anomaly | Crash | Hang | Recovery | Drop | LeakCheck
    public string Message { get; set; } = string.Empty;
}

public sealed class StabilityReport
{
    public int TotalOperations { get; set; }
    public int SucceededOperations { get; set; }
    public int FailedOperations { get; set; }
    public int CanceledOperations { get; set; }
    public int CrashCount { get; set; }
    public int HangCount { get; set; }
    public int RecoveryAttempts { get; set; }
    public int RecoverySuccesses { get; set; }
    public double? NonCanceledSuccessPercent => TotalOperations > CanceledOperations
        ? 100d * SucceededOperations / (TotalOperations - CanceledOperations) : null;
    public double SuccessRatePercent => TotalOperations > 0 ? (double)SucceededOperations / TotalOperations * 100.0 : 0;

    public double PrivateBytesSlopeMbPerMin { get; set; }
    public double? PrivateBytesSlopeR2 { get; set; }
    public double HandleSlopePerMin { get; set; }
    public double ThreadSlopePerMin { get; set; }
    public double? GdiSlopePerMin { get; set; }
    public double? UserObjectSlopePerMin { get; set; }
    public double? ManagedHeapSlopeMbPerMin { get; set; }
    public bool ShortWindowUnreliable { get; set; }

    public bool? CleanExitVerified { get; set; }
    public int? LeakedComOwnersAtExit { get; set; }
    public int? LeakedSubscriptionsAtExit { get; set; }
    public int? LeakedMtaCookiesAtExit { get; set; }

    public bool AudioCountersObserved { get; set; }
    public long AudioDiscontinuities { get; set; }
    public long AudioOverflowFrames { get; set; }
    public long AudioUnderrunCount { get; set; }

    public List<StabilityEvent> Timeline { get; set; } = new();
}

public sealed class GcTelemetrySummary
{
    public bool Available { get; set; }
    public string Source { get; set; } = "Unmeasured"; // NativeControl.status | Unmeasured
    public long StartAllocatedBytes { get; set; }
    public long EndAllocatedBytes { get; set; }
    public long AllocatedDeltaBytes => Math.Max(0, EndAllocatedBytes - StartAllocatedBytes);
    public double? WindowSeconds { get; set; }
    public double? BoundaryUncertaintyMs { get; set; }
    public double AllocatedBytesPerSecond { get; set; }
    public long StartManagedHeapBytes { get; set; }
    public long EndManagedHeapBytes { get; set; }
    public long LastGcHeapBytes { get; set; }
    public int Gen0CollectionsDelta { get; set; }
    public int Gen1CollectionsDelta { get; set; }
    public int Gen2CollectionsDelta { get; set; }
    public long UiMessagesDelta { get; set; }
    public long UiDispatchesDelta { get; set; }
    public long TimerFiresDelta { get; set; }
    public long SystemEventsDelta { get; set; }
}

public sealed record RoundDispersion(int Rounds, double Mean, double Median, double Min, double Max,
    double SampleSd, double Mad, double? Mean95HalfWidth, bool OutlierFlag)
{
    internal static RoundDispersion Calculate(IEnumerable<double> observations)
    {
        var a = observations.Where(double.IsFinite).Order().ToArray();
        if (a.Length == 0) return new(0, 0, 0, 0, 0, 0, 0, null, false);
        double mean = a.Average();
        double sd = a.Length > 1 ? Math.Sqrt(a.Sum(x => (x - mean) * (x - mean)) / (a.Length - 1)) : 0;
        var (_, mad, flag) = Comparison.RoundStatistics.ComputeRobustDispersion(a);
        return new(a.Length, mean, MetricStatistics.Percentile(a, 0.5), a[0], a[^1], sd, mad,
            a.Length < 3 ? null : Comparison.RoundStatistics.Critical95(a.Length - 1) * sd / Math.Sqrt(a.Length), flag);
    }

    internal static Dictionary<string, RoundDispersion> Describe(IReadOnlyList<ProcessMetricSummary> rounds)
    {
        var dict = new Dictionary<string, RoundDispersion>
        {
            ["CpuMsPerSecond"] = Calculate(rounds.Select(r => r.CpuTimePerSecondMs)),
            ["MeanWorkingSetMiB"] = Calculate(rounds.Select(r => r.WorkingSetBytes.Mean / 1048576)),
            ["MeanPrivateMiB"] = Calculate(rounds.Select(r => r.PrivateBytes.Mean / 1048576)),
            ["MeanThreads"] = Calculate(rounds.Select(r => r.ThreadCount.Mean)),
            ["MeanHandles"] = Calculate(rounds.Select(r => r.HandleCount.Mean))
        };
        if (rounds.All(r => r.PrivateWorkingSetBytes is { Count: > 0 }))
            dict["MeanPrivateWorkingSetMiB"] = Calculate(rounds.Select(r => r.PrivateWorkingSetBytes!.Mean / 1048576));
        return dict;
    }
}

public sealed class ProcessMetricSummary
{
    public double DurationSeconds { get; set; }
    public int SampleCount { get; set; }
    public SamplingQuality? SamplingQuality { get; set; }
    public string ResourceMeanNotes { get; set; } = "Resource means use trapezoidal time weighting; percentiles/dispersion describe collected samples, peaks may miss activity between samples.";

    // Monotonic, ground-truth cumulative CPU time
    private double? _totalCpuTimeMs;
    public double TotalCpuTimeMs { get => _totalCpuTimeMs ?? 0; set => _totalCpuTimeMs = value; }
    internal bool HasCpuTime => _totalCpuTimeMs.HasValue;
    public double UserCpuTimeMs { get; set; }
    public double KernelCpuTimeMs { get; set; }
    public ulong? TotalCpuCycles { get; set; }

    public MetricStatistics CpuPercentMachine { get; set; } = new();
    public MetricStatistics CpuPercentPerCore { get; set; } = new();

    public MetricStatistics WorkingSetBytes { get; set; } = new();
    public long WindowMaxWorkingSetBytes { get; set; }
    public long PeakWorkingSetBytes { get; set; }
    public MetricStatistics PrivateBytes { get; set; } = new();
    public MetricStatistics? PrivateWorkingSetBytes { get; set; }
    public uint PageFaultDelta { get; set; }

    public MetricStatistics ThreadCount { get; set; } = new();
    public MetricStatistics HandleCount { get; set; } = new();
    public MetricStatistics GdiObjectCount { get; set; } = new();
    public MetricStatistics UserObjectCount { get; set; } = new();

    public ulong IoReadBytesTotal { get; set; }
    public ulong IoWriteBytesTotal { get; set; }
    public ulong IoReadOpsTotal { get; set; }
    public ulong IoWriteOpsTotal { get; set; }

    public int? MaxTcpSockets { get; set; }
    public int? MaxUdpSockets { get; set; }
    public string NetworkIoNotes { get; set; } = "Per-PID TCP/UDP active socket counts via iphlpapi; byte-level per-PID network counters require elevated ETW unless measured on tool-owned transport.";

    public GcTelemetrySummary? GcTelemetry { get; set; }
    public string ManagedMemoryNotes { get; set; } = "Unmeasured: External process; managed GC requires NativeControl IPC (SonicRoute 2.00+) or in-proc profiler.";

    public double? StartupLatencyMs { get; set; }
    public double? ResponseLatencyMs { get; set; }

    // Benchmark tool self-overhead calibration & process tree / shared audio engine attribution
    public double? JobTotalCpuTimeMs { get; set; }
    public uint? JobTotalProcesses { get; set; }
    public double? SharedAudioEngineCpuMs { get; set; }
    public double? SharedAudioEngineCpuPercentMachine { get; set; }
    public long? SharedAudioEnginePrivateWorkingSetBytes { get; set; }
    public LatencyReport? PooledLatency { get; set; }
    public Dictionary<string, RoundDispersion>? RoundDispersion { get; set; }
    public double? HostBusyPercent { get; set; }
    public CounterCheck? CounterReference { get; set; }
    public bool HasProcessCounters => WorkingSetBytes.Count > 0 && PrivateBytes.Count > 0;
    public double? MonitorSelfCpuTimeMs { get; set; }
    public double SamplerReadOverheadMeanMs { get; set; }
    public string MonitorCpuNotes { get; set; } = "Whole BenchmarkLab process CPU during measurement, including workload generation; SamplerReadOverheadMeanMs isolates per-sample Win32 API read cost.";
    public string StartupLatencyNotes { get; set; } = "WaitForInputIdle proxy only; does not establish a visible, rendered or data-ready window.";
    public bool MeasurementValid { get; set; } = true;
    public string? MeasurementError { get; set; }
    public bool ProcessExitedDuringMeasurement { get; set; }
    public double CpuTimePerSecondMs => RoundDispersion?.GetValueOrDefault("CpuMsPerSecond")?.Mean
        ?? (DurationSeconds > 0 ? TotalCpuTimeMs / DurationSeconds : 0);

    public static ProcessMetricSummary Aggregate(IReadOnlyList<ProcessSample> samples, double durationSeconds, double? monitorSelfCpuMs = null)
    {
        if (samples == null || samples.Count == 0)
        {
            return new ProcessMetricSummary
            {
                DurationSeconds = durationSeconds,
                MeasurementValid = false,
                MeasurementError = "No samples collected.",
                MonitorSelfCpuTimeMs = monitorSelfCpuMs
            };
        }

        var first = samples[0];
        var last = samples[^1];

        double totalCpu = Math.Max(0, last.TotalCpuTimeMs - first.TotalCpuTimeMs);
        double userCpu = Math.Max(0, last.UserCpuTimeMs - first.UserCpuTimeMs);
        double kernelCpu = Math.Max(0, last.KernelCpuTimeMs - first.KernelCpuTimeMs);

        // Cycle time is optional; internal successful reads do not cover missing endpoints.
        ulong? totalCpuCycles = samples.Count > 1 && first.CpuCycles is ulong firstCycles
            && last.CpuCycles is ulong lastCycles && lastCycles >= firstCycles
            ? lastCycles - firstCycles : null;
        string? measurementError = ValidateCumulativeCounters(samples, durationSeconds);

        var workingSetStats = MetricStatistics.CalculateTimeWeighted(samples, s => (double)s.WorkingSetBytes, durationSeconds);
        long windowMaxWs = samples.Max(s => s.WorkingSetBytes);
        long peakWs = samples.Max(s => s.PeakWorkingSetBytes);


        ulong ioReadTotal = last.IoReadBytes >= first.IoReadBytes ? last.IoReadBytes - first.IoReadBytes : 0;
        ulong ioWriteTotal = last.IoWriteBytes >= first.IoWriteBytes ? last.IoWriteBytes - first.IoWriteBytes : 0;
        ulong ioReadOps = last.IoReadOps >= first.IoReadOps ? last.IoReadOps - first.IoReadOps : 0;
        ulong ioWriteOps = last.IoWriteOps >= first.IoWriteOps ? last.IoWriteOps - first.IoWriteOps : 0;
        uint pageFaultDelta = last.PageFaultCount >= first.PageFaultCount ? last.PageFaultCount - first.PageFaultCount : 0;

        var tcpCounts = samples.Where(s => s.TcpSocketCount.HasValue).Select(s => s.TcpSocketCount!.Value).ToArray();
        var udpCounts = samples.Where(s => s.UdpSocketCount.HasValue).Select(s => s.UdpSocketCount!.Value).ToArray();

        return new ProcessMetricSummary
        {
            DurationSeconds = durationSeconds,
            MeasurementValid = measurementError == null,
            MeasurementError = measurementError,
            SampleCount = samples.Count,
            TotalCpuTimeMs = totalCpu,
            UserCpuTimeMs = userCpu,
            KernelCpuTimeMs = kernelCpu,
            TotalCpuCycles = totalCpuCycles,
            CpuPercentMachine = CpuStatistics(samples, durationSeconds, totalCpu, Environment.ProcessorCount),
            CpuPercentPerCore = CpuStatistics(samples, durationSeconds, totalCpu, 1),
            WorkingSetBytes = workingSetStats,
            WindowMaxWorkingSetBytes = windowMaxWs,
            PeakWorkingSetBytes = peakWs,
            PrivateBytes = MetricStatistics.CalculateTimeWeighted(samples, s => (double)s.PrivateBytes, durationSeconds),
            PrivateWorkingSetBytes = MetricStatistics.CalculateTimeWeighted(
                samples,
                s => s.PrivateWorkingSetBytes.HasValue ? (double?)s.PrivateWorkingSetBytes.Value : null,
                durationSeconds),
            PageFaultDelta = pageFaultDelta,
            ThreadCount = MetricStatistics.CalculateTimeWeighted(samples, s => (double)s.ThreadCount, durationSeconds),
            HandleCount = MetricStatistics.CalculateTimeWeighted(samples, s => (double)s.HandleCount, durationSeconds),
            GdiObjectCount = MetricStatistics.CalculateTimeWeighted(samples, s => (double?)s.GdiObjectCount, durationSeconds) ?? new MetricStatistics(),
            UserObjectCount = MetricStatistics.CalculateTimeWeighted(samples, s => (double?)s.UserObjectCount, durationSeconds) ?? new MetricStatistics(),
            IoReadBytesTotal = ioReadTotal,
            IoWriteBytesTotal = ioWriteTotal,
            IoReadOpsTotal = ioReadOps,
            IoWriteOpsTotal = ioWriteOps,
            MaxTcpSockets = tcpCounts.Length > 0 ? tcpCounts.Max() : null,
            MaxUdpSockets = udpCounts.Length > 0 ? udpCounts.Max() : null,
            MonitorSelfCpuTimeMs = monitorSelfCpuMs,
            SamplerReadOverheadMeanMs = samples.Average(s => s.CollectionDurationMs)
        };
    }

    private static string? ValidateCumulativeCounters(IReadOnlyList<ProcessSample> samples, double durationSeconds)
    {
        if (samples.Count < 3 || !double.IsFinite(durationSeconds) || durationSeconds < 0.5)
            return "Insufficient process samples or observation time.";
        for (int i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            if (!double.IsFinite(sample.ElapsedMs))
                return $"Invalid process sample timestamp at index {i}.";
            if (!double.IsFinite(sample.TotalCpuTimeMs) || sample.TotalCpuTimeMs < 0
                || !double.IsFinite(sample.UserCpuTimeMs) || sample.UserCpuTimeMs < 0
                || !double.IsFinite(sample.KernelCpuTimeMs) || sample.KernelCpuTimeMs < 0)
                return $"Invalid cumulative CPU counter at sample index {i}.";
            if (i == 0) continue;
            if (sample.CpuCycles is { } cycles && samples[i - 1].CpuCycles is { } previousCycles && cycles < previousCycles)
                return $"CPU cycle counter moved backward at sample index {i}.";
            var previous = samples[i - 1];
            if (sample.ElapsedMs <= previous.ElapsedMs)
                return $"Non-monotonic process sample timestamp at index {i}.";
            if (sample.TotalCpuTimeMs < previous.TotalCpuTimeMs || sample.UserCpuTimeMs < previous.UserCpuTimeMs
                || sample.KernelCpuTimeMs < previous.KernelCpuTimeMs)
                return $"Cumulative CPU counter moved backward at sample index {i}; delta is not reliable.";
            if (sample.IoReadBytes < previous.IoReadBytes || sample.IoWriteBytes < previous.IoWriteBytes
                || sample.IoReadOps < previous.IoReadOps || sample.IoWriteOps < previous.IoWriteOps
                || sample.PageFaultCount < previous.PageFaultCount)
                return $"Cumulative I/O or page-fault counter moved backward at sample index {i}; delta is not reliable.";
        }
        return null;
    }

    private static MetricStatistics CpuStatistics(IReadOnlyList<ProcessSample> samples, double seconds, double cpuMs, int cores)
    {
        var eligible = samples.Skip(1).Where(s => !s.IsTrailingShortSample).ToArray();
        if (eligible.Length == 0) eligible = samples.Skip(1).ToArray();
        var values = eligible.Select(s => cores == 1 ? s.InstantCpuPercentPerCore : s.InstantCpuPercentMachine).OfType<double>().ToArray();
        var result = MetricStatistics.Calculate(values, seconds);
        double cumulativeMean = seconds > 0 ? cpuMs / (seconds * 1000) * 100 / cores : 0;
        result.Mean = cumulativeMean;
        if (values.Length > 1)
        {
            double sumSq = values.Sum(v => (v - cumulativeMean) * (v - cumulativeMean));
            result.StandardDeviation = Math.Sqrt(sumSq / (values.Length - 1));
        }
        return result;
    }
}
