using System.Text;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Comparison;
using SonicRoute.BenchmarkLab.Core;

namespace SonicRoute.BenchmarkLab.Reporting;

public static class JsonReporter
{
    public static string SaveComparisonReport(SuiteComparisonResult result, string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        string reportPath = Path.Combine(outputDir, "report.json");
        result.ReportJsonPath = reportPath;
        string json = JsonSerializer.Serialize(result, BenchmarkJson.DefaultOptions);
        WriteAtomic(reportPath, json);
        return reportPath;
    }

    private static void WriteAtomic(string path, string content)
    {
        string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(false));
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }
}
