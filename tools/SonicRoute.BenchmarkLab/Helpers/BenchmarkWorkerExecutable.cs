namespace SonicRoute.BenchmarkLab.Helpers;

internal static class BenchmarkWorkerExecutable
{
    internal static string Resolve()
    {
        string assembly = typeof(BenchmarkWorkerExecutable).Assembly.Location;
        if (!string.IsNullOrEmpty(assembly))
        {
            string appHost = Path.ChangeExtension(assembly, ".exe");
            if (File.Exists(appHost))
                return appHost;
        }

        // A single-file distribution has no assembly location. Never dispatch
        // __worker to dotnet.exe itself when the CLI was invoked as dotnet <dll>.
        string? host = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(host) && File.Exists(host)
            && !string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase))
            return host;

        throw new InvalidOperationException(
            "BenchmarkLab worker executable not found. Keep SonicRoute.BenchmarkLab.exe beside its DLL, or launch a published apphost.");
    }
}
