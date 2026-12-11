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
        WriteAtomic(reportPath, result);
        return reportPath;
    }

    private static void WriteAtomic(string path, SuiteComparisonResult result)
    {
        string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Open(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(stream, result, BenchmarkJson.CompactOptions);
            File.Move(tempPath, path);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }
}
