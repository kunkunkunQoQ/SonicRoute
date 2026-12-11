using System.Text;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Core;

namespace SonicRoute.BenchmarkLab.Storage;

public sealed class StoredBaseline
{
    public int SchemaVersion { get; set; } = 5;
    public MeasurementProtocol? Protocol { get; set; }
    public string Profile { get; set; } = "";
    public string Tier { get; set; } = "";
    public int SampleIntervalMs { get; set; }
    public double? RequestedDurationSeconds { get; set; }
    public Dictionary<string, List<ProcessMetricSummary>> Rounds { get; set; } = new();
    public Dictionary<string, LatencyReport> LatencyReports { get; set; } = new();
    public Dictionary<string, StabilityReport> StabilityReports { get; set; } = new();
    public Dictionary<string, List<LatencyReport>> LatencyRounds { get; set; } = new();
    public Dictionary<string, List<StabilityReport>> StabilityRounds { get; set; } = new();
    public Dictionary<string, string> TargetFiles { get; set; } = new();
    public string Name { get; set; } = string.Empty;
    public DateTime SavedUtc { get; set; } = DateTime.UtcNow;
    public string TargetPath { get; set; } = string.Empty;
    public string ExeSha256 { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public SystemEnvironmentInfo Environment { get; set; } = new();
    public Dictionary<string, ProcessMetricSummary> Scenarios { get; set; } = new();
    public Dictionary<string, object> Metadata { get; set; } = new();
}

public static partial class BaselineStore
{
    public static string DefaultStoreDirectory
    {
        get
        {
            string? overrideDir = Environment.GetEnvironmentVariable("SONICROUTE_BENCHMARK_BASELINES_DIR");
            return !string.IsNullOrWhiteSpace(overrideDir)
                ? Path.GetFullPath(overrideDir)
                : Path.Combine(BenchmarkJson.ResolveDefaultStateRoot(), "baselines");
        }
    }

    public static void Save(string name, StoredBaseline baseline, string? customDir = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Baseline name cannot be empty.", nameof(name));

        string dir = customDir ?? DefaultStoreDirectory;
        Directory.CreateDirectory(dir);
        string safeName = SanitizeName(name);
        string path = Path.Combine(dir, $"{safeName}.json");

        if (File.Exists(path))
            throw new ArgumentException("Baseline capture already exists; choose a new immutable name: " + safeName);

        string json = JsonSerializer.Serialize(baseline, BenchmarkJson.DefaultOptions);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: false);
        }
        catch (IOException ex) when (File.Exists(path))
        {
            throw new ArgumentException("Baseline capture already exists; choose a new immutable name: " + safeName, ex);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static StoredBaseline? Load(string name, string? customDir = null, bool allowFilePath = true)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string trimmed = name.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            return null;

        string dir = customDir ?? DefaultStoreDirectory;
        string? path = null;

        if (TrySanitizeName(trimmed, out string safeName))
        {
            string storeCandidate = Path.Combine(dir, $"{safeName}.json");
            if (File.Exists(storeCandidate))
                path = storeCandidate;
        }

        if (path == null)
        {
            if (allowFilePath
                && trimmed.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                && CapabilityDetector.IsSafeLocalTargetPath(trimmed)
                && File.Exists(trimmed))
            {
                path = trimmed;
            }
            else
            {
                return null;
            }
        }

        try { return JsonSerializer.Deserialize<StoredBaseline>(File.ReadAllText(path), BenchmarkJson.DefaultOptions); }
        catch { return null; }
    }

    public static IReadOnlyList<StoredBaseline> ListAll(string? customDir = null)
    {
        string dir = customDir ?? DefaultStoreDirectory;
        var list = new List<StoredBaseline>();
        if (!Directory.Exists(dir)) return list;

        foreach (var file in Directory.GetFiles(dir, "*.json"))
        {
            try
            {
                var item = JsonSerializer.Deserialize<StoredBaseline>(File.ReadAllText(file), BenchmarkJson.DefaultOptions);
                if (item != null) list.Add(item);
            }
            catch { }
        }
        return list.OrderByDescending(b => b.SavedUtc).ToList();
    }

    public static bool Delete(string name, string? customDir = null)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string dir = customDir ?? DefaultStoreDirectory;
        string safeName = SanitizeName(name);
        string path = Path.Combine(dir, $"{safeName}.json");
        if (File.Exists(path)) { File.Delete(path); return true; }
        return false;
    }

    private static bool TrySanitizeName(string name, out string safe)
    {
        safe = Path.GetInvalidFileNameChars().Aggregate(name.Trim(), (curr, c) => curr.Replace(c, '_'));
        return !string.IsNullOrWhiteSpace(safe) && safe is not ("." or "..");
    }

    private static string SanitizeName(string name)
    {
        if (!TrySanitizeName(name, out string safe))
            throw new ArgumentException("Invalid baseline name: " + name, nameof(name));
        return safe;
    }
}
