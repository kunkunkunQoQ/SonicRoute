namespace SonicRoute.BenchmarkLab.Core;

public sealed class SamplingQuality
{
    public int RequestedIntervalMs { get; set; }
    public MetricStatistics IntervalsMs { get; set; } = new();
    public int DelayedIntervalCount { get; set; }
    public double DelayedTimeFraction { get; set; }
    public List<string> Warnings { get; set; } = new();
    public bool SuitableForComparison { get; set; } = true;

    public static SamplingQuality Calculate(IReadOnlyList<ProcessSample> samples, int requestedIntervalMs)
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
        var allIntervals = new double[samples.Count - 1];
        var scheduledIntervals = new List<double>(samples.Count - 1);
        for (int i = 0; i < allIntervals.Length; i++)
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
            allIntervals[i] = delta;

            bool isFinalInterval = i == allIntervals.Length - 1;
            bool excludeStopTruncation = delta <= delayedThreshold
                && (samples[i + 1].IsTrailingShortSample
                    || (isFinalInterval && samples[i + 1].IsStopEndpointSample && delta < effectiveRequested * 0.95));
            if (!excludeStopTruncation)
                scheduledIntervals.Add(delta);
        }

        double[] intervals = scheduledIntervals.Count > 0 ? scheduledIntervals.ToArray() : allIntervals;
        double total = intervals.Sum();
        if (!double.IsFinite(total) || total <= 0)
        {
            result.SuitableForComparison = false;
            result.Warnings.Add("Total sampling duration is invalid or non-positive.");
            return result;
        }

        result.IntervalsMs = MetricStatistics.Calculate(intervals, total / 1000.0);
        var delayed = intervals.Where(d => d > delayedThreshold).ToArray();
        result.DelayedIntervalCount = delayed.Length;
        result.DelayedTimeFraction = Math.Clamp(delayed.Sum() / total, 0.0, 1.0);
        if (delayed.Length > 0)
            result.Warnings.Add($"{delayed.Length} sample gaps exceed {delayedThreshold:F0}ms; sampled peaks may be missed. Endpoint CPU remains cumulative.");
        if (result.DelayedTimeFraction > 0.20)
        {
            result.SuitableForComparison = false;
            result.Warnings.Add("Delayed gaps cover over 20% of the window; resource samples are unsuitable for a comparison gate.");
        }
        return result;
    }
}
