using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SonicRoute.BenchmarkLab.Core;

public static class BenchmarkJson
{
    public static readonly JsonSerializerOptions DefaultOptions = Create(indented: true, htmlSafe: false, ignoreNulls: false);
    public static readonly JsonSerializerOptions CompactOptions = Create(indented: false, htmlSafe: false, ignoreNulls: false);
    public static readonly JsonSerializerOptions HtmlSafeOptions = Create(indented: false, htmlSafe: true, ignoreNulls: false);
    public static readonly JsonSerializerOptions CanonicalHashOptions = Create(indented: false, htmlSafe: false, ignoreNulls: true);

    private static JsonSerializerOptions Create(bool indented, bool htmlSafe, bool ignoreNulls)
    {
        var opts = new JsonSerializerOptions
        {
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
