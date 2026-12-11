namespace SonicRoute.BenchmarkLab.Core;

public sealed class SamplingQuality
{
    public int RequestedIntervalMs { get; set; }
    public MetricStatistics IntervalsMs { get; set; } = new();
    public double? ObservedHz => IntervalsMs.Mean > 0 ? 1000 / IntervalsMs.Mean : null;
    public double? MeanAbsoluteIntervalErrorMs { get; set; }
    public double? SmallestPositiveCpuDeltaMs { get; set; }
    public double? CollectionSharePercent { get; set; }
    public int DelayedIntervalCount { get; set; }
    public double DelayedTimeFraction { get; set; }
    public double? FirstSampleOffsetMs { get; set; }
    public double? StopSampleOffsetMs { get; set; } // last capture minus requested stop; positive is late
    public List<string> Warnings { get; set; } = new();
    public bool SuitableForComparison { get; set; } = true;

    public static SamplingQuality Calculate(IReadOnlyList<ProcessSample> samples, int requestedIntervalMs, double? requestedStopElapsedMs = null)
    {
        int effectiveRequested = Math.Max(1, requestedIntervalMs);
        var result = new SamplingQuality { RequestedIntervalMs = effectiveRequested };
        if (samples == null || samples.Count < 3)
        {
            result.SuitableForComparison = false;
            result.Warnings.Add("Insufficient samples to evaluate interval stability.");
            return result;
        }

        double delayedThreshold = Math.Max(effectiveRequested * 1.75, effectiveRequested + 50.0);
        var scheduledIntervals = new List<double>(samples.Count - 1);
        double scheduledDuration = 0, totalDuration = 0, delayedDuration = 0;
        for (int i = 0; i < samples.Count - 1; i++)
        {
            double a = samples[i].ElapsedMs;
            double b = samples[i + 1].ElapsedMs;
            double delta = b - a;
            if (!double.IsFinite(a) || !double.IsFinite(b) || !double.IsFinite(delta) || delta <= 0)
            {
                result.SuitableForComparison = false;
                result.Warnings.Add("Insufficient or non-monotonic sample timestamps.");
                return result;
            }
            double cpuDelta = samples[i + 1].TotalCpuTimeMs - samples[i].TotalCpuTimeMs;
            if (cpuDelta > 0 && !(result.SmallestPositiveCpuDeltaMs <= cpuDelta))
                result.SmallestPositiveCpuDeltaMs = cpuDelta;
            totalDuration += delta;
            if (delta > delayedThreshold)
            {
                result.DelayedIntervalCount++;
                delayedDuration += delta;
            }

            bool isFinalInterval = i == samples.Count - 2;
            bool excludeStopTruncation = isFinalInterval && delta <= delayedThreshold
                && (samples[i + 1].IsTrailingShortSample
                    || (samples[i + 1].IsStopEndpointSample && delta < effectiveRequested * 0.95));
            if (!excludeStopTruncation)
            {
                scheduledIntervals.Add(delta);
                scheduledDuration += delta;
            }
        }

        if (!double.IsFinite(totalDuration) || totalDuration <= 0)
        {
            result.SuitableForComparison = false;
            result.Warnings.Add("Total sampling duration is invalid or non-positive.");
            return result;
        }

        // The final stop read can cover real observation time without representing timer cadence.
        result.IntervalsMs = MetricStatistics.Calculate(scheduledIntervals, scheduledDuration / 1000.0);
        if (scheduledIntervals.Count > 0)
            result.MeanAbsoluteIntervalErrorMs = scheduledIntervals.Average(t => Math.Abs(t - effectiveRequested));
        result.CollectionSharePercent = 100 * samples.Sum(s => s.CollectionDurationMs) / totalDuration;
        result.DelayedTimeFraction = Math.Clamp(delayedDuration / totalDuration, 0.0, 1.0);
        if (result.DelayedIntervalCount > 0)
            result.Warnings.Add($"{result.DelayedIntervalCount} sample gaps exceed {delayedThreshold:F0}ms; sampled peaks may be missed. Endpoint CPU remains cumulative.");
        if (result.DelayedTimeFraction > 0.20)
        {
            result.SuitableForComparison = false;
            result.Warnings.Add("Delayed gaps cover over 20% of the window; resource samples are unsuitable for a comparison gate.");
        }
        if (requestedStopElapsedMs is double stop && double.IsFinite(stop) && stop >= 0)
        {
            double firstOffset = samples[0].ElapsedMs;
            double stopOffset = samples[^1].ElapsedMs - stop;
            result.FirstSampleOffsetMs = firstOffset;
            result.StopSampleOffsetMs = stopOffset;
            if (firstOffset < 0 || firstOffset > delayedThreshold || Math.Abs(stopOffset) > delayedThreshold)
            {
                result.SuitableForComparison = false;
                result.Warnings.Add($"Capture window does not cover the requested boundaries within {delayedThreshold:F0}ms (start offset {firstOffset:F1}ms, stop offset {stopOffset:F1}ms).");
            }
        }
        return result;
    }
}
