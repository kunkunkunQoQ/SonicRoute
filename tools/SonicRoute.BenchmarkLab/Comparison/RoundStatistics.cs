using SonicRoute.BenchmarkLab.Core;

namespace SonicRoute.BenchmarkLab.Comparison;

public sealed class RoundEvidence
{
    public string Method { get; set; } = "";
    public int BaselineCount { get; set; }
    public int CandidateCount { get; set; }
    public double MeanDifference { get; set; }
    public double StandardError { get; set; }
    public double DegreesOfFreedom { get; set; }
    public double CriticalT { get; set; }
    public double Lower95 { get; set; }
    public double Upper95 { get; set; }
    public double DecisionLimit { get; set; }
    public double BaselineIqr { get; set; }
    public double CandidateIqr { get; set; }
    public double BaselineMad { get; set; }
    public double CandidateMad { get; set; }
    public double HodgesLehmannShift { get; set; }
    public double? NonParametricPValue { get; set; }
    public bool OutlierWarning { get; set; }
    public string Notes { get; set; } = "Descriptive per-metric interval; assumes independent rounds and does not correct for multiple comparisons or establish causality.";
}

public static class RoundStatistics
{
    public static RoundEvidence Calculate(IReadOnlyList<double> a, IReadOnlyList<double> b, bool paired)
    {
        if (a.Count < 3 || b.Count < 3 || (paired && a.Count != b.Count)
            || a.Concat(b).Any(v => !double.IsFinite(v)))
            throw new ArgumentException("At least three valid rounds on each side are required; paired counts must match.");

        double mean = b.Average() - a.Average();
        double variance, df;
        double[]? pairedDifferences = null;
        if (paired)
        {
            pairedDifferences = a.Zip(b, (x, y) => y - x).ToArray();
            variance = SampleVariance(pairedDifferences) / pairedDifferences.Length;
            df = pairedDifferences.Length - 1;
        }
        else
        {
            double va = SampleVariance(a) / a.Count, vb = SampleVariance(b) / b.Count;
            variance = va + vb;
            double denominator = va * va / (a.Count - 1) + vb * vb / (b.Count - 1);
            df = denominator > 0 ? variance * variance / denominator : Math.Min(a.Count, b.Count) - 1;
        }
        double t = Critical95(df), error = Math.Sqrt(variance);

        var (baseIqr, baseMad, baseOutlier) = ComputeRobustDispersion(a);
        var (candIqr, candMad, candOutlier) = ComputeRobustDispersion(b);
        double hlShift = paired
            ? ComputePairedHodgesLehmann(pairedDifferences!)
            : ComputeUnpairedHodgesLehmann(a, b);
        double nonParamP = paired
            ? ComputeWilcoxonSignedRankTwoSidedP(pairedDifferences!)
            : ComputeMannWhitneyTwoSidedP(a, b);

        return new RoundEvidence
        {
            Method = paired ? "paired-t" : "welch-t",
            BaselineCount = a.Count,
            CandidateCount = b.Count,
            MeanDifference = mean,
            StandardError = error,
            DegreesOfFreedom = df,
            CriticalT = t,
            Lower95 = mean - t * error,
            Upper95 = mean + t * error,
            BaselineIqr = baseIqr,
            CandidateIqr = candIqr,
            BaselineMad = baseMad,
            CandidateMad = candMad,
            HodgesLehmannShift = hlShift,
            NonParametricPValue = nonParamP,
            OutlierWarning = baseOutlier || candOutlier
        };
    }

    private static double SampleVariance(IReadOnlyList<double> values)
    {
        double mean = values.Average();
        return values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1);
    }

    internal static (double Iqr, double Mad, bool HasOutlier) ComputeRobustDispersion(IReadOnlyList<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        double q1 = MetricStatistics.Percentile(sorted, 0.25);
        double med = MetricStatistics.Percentile(sorted, 0.50);
        double q3 = MetricStatistics.Percentile(sorted, 0.75);
        double iqr = q3 - q1;

        var absDevs = sorted.Select(v => Math.Abs(v - med)).OrderBy(v => v).ToArray();
        double mad = MetricStatistics.Percentile(absDevs, 0.50);

        bool outlier = false;
        if (mad > 1e-12)
        {
            // Iglewicz & Hoaglin modified Z-score > 3.5: 0.6745 * |x - med| / MAD > 3.5  <=>  |x - med| > (3.5 / 0.6745) * MAD
            double bound = (3.5 / 0.6745) * mad;
            outlier = sorted.Any(v => Math.Abs(v - med) > bound);
        }
        else if (iqr > 1e-12)
        {
            double bound = 3.5 * iqr;
            outlier = sorted.Any(v => Math.Abs(v - med) > bound);
        }

        else if (sorted.Length >= 4)
            outlier = sorted.Any(v => Math.Abs(v - med) > 1e-12);
        return (iqr, mad, outlier);
    }

    private static double ComputePairedHodgesLehmann(IReadOnlyList<double> diffs)
    {
        int n = diffs.Count;
        var walsh = new List<double>(n * (n + 1) / 2);
        for (int i = 0; i < n; i++)
        {
            for (int j = i; j < n; j++)
                walsh.Add((diffs[i] + diffs[j]) * 0.5);
        }
        walsh.Sort();
        return MetricStatistics.Percentile(walsh, 0.50);
    }

    private static double ComputeUnpairedHodgesLehmann(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        var pairwise = new List<double>(a.Count * b.Count);
        for (int i = 0; i < a.Count; i++)
        {
            for (int j = 0; j < b.Count; j++)
                pairwise.Add(b[j] - a[i]);
        }
        pairwise.Sort();
        return MetricStatistics.Percentile(pairwise, 0.50);
    }

    private static double ComputeWilcoxonSignedRankTwoSidedP(IReadOnlyList<double> diffs)
    {
        var nonZero = diffs.Where(d => Math.Abs(d) > 1e-12).ToArray();
        int m = nonZero.Length;
        if (m == 0) return 1.0;

        var ordered = nonZero
            .Select((val, idx) => (Abs: Math.Abs(val), Sign: val > 0 ? 1 : -1, Idx: idx))
            .OrderBy(x => x.Abs)
            .ToArray();

        double[] ranks = new double[m];
        double tieSum = 0;
        int pos = 0;
        while (pos < m)
        {
            int end = pos + 1;
            while (end < m && Math.Abs(ordered[end].Abs - ordered[pos].Abs) <= 1e-12) end++;
            int count = end - pos;
            double avgRank = (pos + 1 + end) * 0.5;
            for (int k = pos; k < end; k++) ranks[k] = avgRank;
            if (count > 1) tieSum += (double)count * count * count - count;
            pos = end;
        }

        double wPlus = 0, totalRank = 0;
        for (int i = 0; i < m; i++)
        {
            totalRank += ranks[i];
            if (ordered[i].Sign > 0) wPlus += ranks[i];
        }
        double obsMinW = Math.Min(wPlus, totalRank - wPlus);

        if (m <= 16)
        {
            // Midranks are integers or half-integers, so doubling gives exact DP indices.
            // Repeated ranks still represent separate observations/sign choices.
            int twiceTotal = (int)(2 * totalRank);
            int twiceObserved = (int)(2 * obsMinW);
            Span<int> ways = stackalloc int[twiceTotal + 1];
            ways.Clear();
            ways[0] = 1;
            int max = 0;
            foreach (double rank in ranks)
            {
                int step = (int)(2 * rank);
                for (int sum = max; sum >= 0; sum--)
                    ways[sum + step] += ways[sum];
                max += step;
            }

            int extreme = 0;
            for (int sum = 0; sum <= twiceTotal; sum++)
                if (Math.Min(sum, twiceTotal - sum) <= twiceObserved)
                    extreme += ways[sum];

            return (double)extreme / (1 << m);
        }

        double meanW = m * (m + 1.0) / 4.0;
        double varW = (m * (m + 1.0) * (2.0 * m + 1.0) - tieSum * 0.5) / 24.0;
        if (varW <= 1e-12) return 1.0;
        double z = Math.Max(0.0, Math.Abs(wPlus - meanW) - 0.5) / Math.Sqrt(varW);
        return Math.Clamp(Erfc(z / Math.Sqrt(2.0)), 0.0, 1.0);
    }

    private static double ComputeMannWhitneyTwoSidedP(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        int nA = a.Count, nB = b.Count;
        int n = nA + nB;

        var pooled = new (double Val, bool IsB)[n];
        for (int i = 0; i < nA; i++) pooled[i] = (a[i], false);
        for (int j = 0; j < nB; j++) pooled[nA + j] = (b[j], true);
        Array.Sort(pooled, (x, y) => x.Val.CompareTo(y.Val));

        double[] ranks = new double[n];
        double tieSum = 0;
        int pos = 0;
        while (pos < n)
        {
            int end = pos + 1;
            while (end < n && Math.Abs(pooled[end].Val - pooled[pos].Val) <= 1e-12) end++;
            int count = end - pos;
            double avgRank = (pos + 1 + end) * 0.5;
            for (int k = pos; k < end; k++) ranks[k] = avgRank;
            if (count > 1) tieSum += (double)count * count * count - count;
            pos = end;
        }

        double rB = 0;
        for (int i = 0; i < n; i++)
        {
            if (pooled[i].IsB) rB += ranks[i];
        }

        if (n <= 24)
        {
            // Exact distribution of 2 * R_B over all C(n, nB) subsets of the actual (possibly tied) ranks
            int[] twoRanks = ranks.Select(r => (int)Math.Round(r * 2.0)).ToArray();
            int maxSum = twoRanks.OrderByDescending(x => x).Take(nB).Sum();
            var dp = new double[nB + 1, maxSum + 1];
            dp[0, 0] = 1.0;
            int currentMax = 0;
            for (int i = 0; i < n; i++)
            {
                int w = twoRanks[i];
                int kLim = Math.Min(i + 1, nB);
                for (int k = kLim; k >= 1; k--)
                {
                    int sLim = Math.Min(currentMax, maxSum - w);
                    for (int s = sLim; s >= 0; s--)
                    {
                        double ways = dp[k - 1, s];
                        if (ways > 0) dp[k, s + w] += ways;
                    }
                }
                currentMax = Math.Min(maxSum, currentMax + w);
            }

            double meanTwoRB = nB * (n + 1.0);
            double obsDiff = Math.Abs(rB * 2.0 - meanTwoRB);
            double totalWays = 0, extremeWays = 0;
            for (int s = 0; s <= maxSum; s++)
            {
                double ways = dp[nB, s];
                if (ways <= 0) continue;
                totalWays += ways;
                if (Math.Abs(s - meanTwoRB) >= obsDiff - 1e-9) extremeWays += ways;
            }
            return totalWays > 0 ? Math.Clamp(extremeWays / totalWays, 0.0, 1.0) : 1.0;
        }

        double uB = rB - nB * (nB + 1.0) * 0.5;
        double meanU = nA * nB * 0.5;
        double varU = (nA * nB / 12.0) * ((n + 1.0) - tieSum / ((double)n * (n - 1.0)));
        if (varU <= 1e-12) return 1.0;
        double z = Math.Max(0.0, Math.Abs(uB - meanU) - 0.5) / Math.Sqrt(varU);
        return Math.Clamp(Erfc(z / Math.Sqrt(2.0)), 0.0, 1.0);
    }

    // Abramowitz & Stegun 7.1.26 approximation for erfc(x), x >= 0 (max error ~1.5e-7)
    private static double Erfc(double x)
    {
        if (x < 0) return 2.0 - Erfc(-x);
        double t = 1.0 / (1.0 + 0.3275911 * x);
        double poly = t * (0.254829592
            + t * (-0.284496736
            + t * (1.421413741
            + t * (-1.453152027
            + t * 1.061405429))));
        return poly * Math.Exp(-x * x);
    }

    internal static double Critical95(double df)
    {
        double[] table = { 0, 12.707, 4.303, 3.183, 2.777, 2.571, 2.447, 2.365, 2.307, 2.263,
            2.229, 2.201, 2.179, 2.161, 2.145, 2.132, 2.120, 2.110, 2.102, 2.094, 2.086,
            2.080, 2.074, 2.069, 2.064, 2.060, 2.056, 2.052, 2.049, 2.046, 2.043 };
        return table[(int)Math.Clamp(Math.Floor(df), 1, 30)];
    }
}
