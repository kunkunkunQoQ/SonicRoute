using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace SonicRoute.BenchmarkLab.Core;

public static class BenchmarkJson
{
    public static readonly JsonSerializerOptions DefaultOptions = Create(indented: true, htmlSafe: false, ignoreNulls: false);
    public static readonly JsonSerializerOptions CompactOptions = Create(indented: false, htmlSafe: false, ignoreNulls: false);
    public static readonly JsonSerializerOptions HtmlSafeOptions = Create(indented: false, htmlSafe: true, ignoreNulls: false);
    public static readonly JsonSerializerOptions CanonicalHashOptions = Create(indented: false, htmlSafe: false, ignoreNulls: true);

    private static JsonSerializerOptions Create(bool indented, bool htmlSafe, bool ignoreNulls)
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(info =>
        {
            // Keep zero when it was observed. Omit statistics that do not exist for this window.
            foreach (var property in info.Properties)
            {
                string name = property.Name;
                if (info.Type == typeof(ProcessMetricSummary) && name is not
                    ("DurationSeconds" or "PooledLatency" or "RoundDispersion" or "HostBusyPercent"
                     or "MonitorSelfCpuTimeMs" or "CounterReference" or "SampleCount" or "HasProcessCounters"
                     or "MeasurementValid" or "MeasurementError" or "ProcessExitedDuringMeasurement" or "SamplingQuality"))
                    property.ShouldSerialize = (o, _) => ((ProcessMetricSummary)o).HasProcessCounters;
                else if (info.Type == typeof(MetricStatistics) && name != "Count")
                    property.ShouldSerialize = (o, _) => ((MetricStatistics)o).Count > 0
                        && (name != "CoefficientOfVariation" || ((MetricStatistics)o).Mean != 0);
                else if (info.Type == typeof(GcTelemetrySummary) && name is not ("Available" or "Source"))
                    property.ShouldSerialize = (o, _) => ((GcTelemetrySummary)o).Available;
                else if (info.Type == typeof(LatencySeries))
                {
                    if (name is "Mean" or "Min" or "Max" or "P50" or "P90" or "P95" or "P99" or "StdDev")
                        property.ShouldSerialize = (o, _) => ((LatencySeries)o).ValidSampleCount > (name == "StdDev" ? 1 : 0);
                    if (name == "JitterMs") property.ShouldSerialize = (o, _) => ((LatencySeries)o).JitterAvailable;
                    if (name == "PacketLossPercent") property.ShouldSerialize = (o, _) =>
                        ((LatencySeries)o).ValidSampleCount + ((LatencySeries)o).DroppedSampleCount > 0;
                }
                else if (info.Type == typeof(StabilityReport))
                {
                    if (name.Contains("Slope")) property.ShouldSerialize = (o, _) => !((StabilityReport)o).ShortWindowUnreliable;
                    if (name == "SuccessRatePercent") property.ShouldSerialize = (o, _) => ((StabilityReport)o).TotalOperations > 0;
                    if (name is "AudioDiscontinuities" or "AudioOverflowFrames" or "AudioUnderrunCount")
                        property.ShouldSerialize = (o, _) => ((StabilityReport)o).AudioCountersObserved;
                }
            }
        });
        var opts = new JsonSerializerOptions
        {
            TypeInfoResolver = resolver,
            WriteIndented = indented,
            PropertyNameCaseInsensitive = true,
            Encoder = htmlSafe ? JavaScriptEncoder.Default : JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = ignoreNulls ? JsonIgnoreCondition.WhenWritingNull : JsonIgnoreCondition.Never,
            NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
        };
        opts.Converters.Add(new JsonStringEnumConverter());
        return opts;
    }

    public static string ResolveDefaultStateRoot(string? workspaceHint = null)
    {
        var envRoot = Environment.GetEnvironmentVariable("SONICROUTE_BENCHMARK_STATE_ROOT");
        if (!string.IsNullOrWhiteSpace(envRoot))
            return Path.GetFullPath(envRoot);

        // Prefer tool project root if running inside a repo checkout so state survives bin/ cleanups
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "SonicRoute.BenchmarkLab.csproj")))
                return Path.Combine(dir.FullName, "state");
            dir = dir.Parent;
        }

        if (!string.IsNullOrWhiteSpace(workspaceHint))
        {
            var candidate1 = Path.Combine(workspaceHint, "tools", "SonicRoute.BenchmarkLab");
            if (File.Exists(Path.Combine(candidate1, "SonicRoute.BenchmarkLab.csproj")))
                return Path.Combine(candidate1, "state");
            var candidate2 = Path.Combine(workspaceHint, "tools", "BenchmarkLab");
            if (File.Exists(Path.Combine(candidate2, "SonicRoute.BenchmarkLab.csproj")))
                return Path.Combine(candidate2, "state");
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            return Path.Combine(localAppData, "SonicRoute.BenchmarkLab", "state");

        return Path.Combine(AppContext.BaseDirectory, "state");
    }
}
