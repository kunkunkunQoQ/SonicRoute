using System.Reflection;
using System.Text;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Comparison;
using SonicRoute.BenchmarkLab.Core;

namespace SonicRoute.BenchmarkLab.Reporting;

public static class HtmlReporter
{
    public static string SaveComparisonReport(SuiteComparisonResult result, string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        string path = Path.Combine(outputDir, "report.html");
        result.ReportHtmlPath = path;
        return SaveDocument(result, path);
    }

    public static string SaveRunReport(object evidence, object metadata, object summary, string outputDir) => SaveDocument(
        new { ViewerSchemaVersion = 1, SourceName = "run_evidence.json", Source = evidence, Metadata = metadata, Summary = summary },
        Path.Combine(outputDir, "report.html"));

    private static string SaveDocument(object data, string path)
    {
        File.WriteAllText(path, CreateDocument(data), new UTF8Encoding(false));
        return path;
    }

    internal static string CreateDocument(object data) => CreateDocumentFromSafeJson(JsonSerializer.Serialize(data, BenchmarkJson.HtmlSafeOptions));

    internal static string CreateDocumentFromSafeJson(string safeJson)
    {
        string html = ReadAsset("index.html")
            .Replace("<link rel=\"stylesheet\" href=\"style.css\">", "<style>" + ReadAsset("style.css") + "</style>")
            .Replace("<script src=\"data.js\"></script>", "<script>" + ReadAsset("data.js") + "</script>")
            .Replace("<script src=\"icons.js\"></script>", "<script>" + ReadAsset("icons.js") + "</script>")
            .Replace("<script src=\"charts.js\"></script>", "<script>" + ReadAsset("charts.js") + "</script>")
            .Replace("<script src=\"workspace.js\"></script>", "<script>" + ReadAsset("workspace.js") + "</script>")
            .Replace("<script src=\"app.js\"></script>", "<script>" + ReadAsset("app.js") + "</script>");
        // Insert evidence last, so its size cannot multiply intermediate template allocations.
        return html.Replace("<script id=\"report-data\" type=\"application/json\">null</script>",
            "<script id=\"report-data\" type=\"application/json\">" + safeJson + "</script>");
    }

    internal static string CreateStudioDocument(string apiToken)
    {
        string html = ReadAsset("studio.html")
            .Replace("<link rel=\"stylesheet\" href=\"style.css\">", "<style>" + ReadAsset("style.css") + "</style>")
            .Replace("<link rel=\"stylesheet\" href=\"studio.css\">", "<style>" + ReadAsset("studio.css") + "</style>")
            .Replace("\"__BENCHMARKLAB_API_TOKEN__\"", JsonSerializer.Serialize(apiToken, BenchmarkJson.HtmlSafeOptions))
            .Replace("<script src=\"data.js\"></script>", "<script>" + ReadAsset("data.js") + "</script>")
            .Replace("<script src=\"icons.js\"></script>", "<script>" + ReadAsset("icons.js") + "</script>")
            .Replace("<script src=\"charts.js\"></script>", "<script>" + ReadAsset("charts.js") + "</script>")
            .Replace("<script src=\"workspace.js\"></script>", "<script>" + ReadAsset("workspace.js") + "</script>")
            .Replace("<script src=\"studio.js\"></script>", "<script>" + ReadAsset("studio.js") + "</script>");
        return html;
    }

    internal static string ReadAsset(string file)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("BenchmarkViewer." + file)
            ?? throw new InvalidOperationException("Missing embedded viewer asset: " + file);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
