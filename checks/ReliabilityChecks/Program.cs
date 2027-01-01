using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Core.Compat;

internal static partial class Program
{
    private static int _checks;
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags StaticHidden = BindingFlags.Static | BindingFlags.NonPublic;
    private static void Check(bool ok, string name)
    { if (!ok) throw new InvalidOperationException("FAIL " + name); ++_checks; Console.WriteLine("PASS " + name); }

    public static int Main(string[] args)
    {
        string output = Path.GetFullPath(args[0]); Directory.CreateDirectory(output);
        Environment.SetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY", Path.Combine(output, "isolated-data"));
        SetErrorMode(3); // Suppress OS error boxes in this test process and its helpers only.
        if (args.Length > 1 && args[1] == "--fatal-probe")
        {
            ExceptionDiagnostics.InstallProcessHandlers();
            var thread = new Thread(() => throw new InvalidOperationException("synthetic-fatal-probe"));
            thread.Start(); thread.Join(); return 5;
        }
        using var log = new StreamWriter(Path.Combine(output, "console.log")) { AutoFlush = true };
        Console.SetOut(log); Console.SetError(log);
        try
        {
            if (args.Length > 1 && args[1].StartsWith("--restart-", StringComparison.Ordinal)) return RestartHelper(output, args);
            CheckConfiguration();
            CheckCaptureIsolation();
            CheckViewRefresh();
            CheckPlaybackSelection();
            CheckViewVolumes();
            CheckRoutingSafety();
            CheckTopology();
            CheckWriterAndLifetime();
            CheckViewBoundaries();
            CheckDiagnostics(output); CheckRestart(output);
            File.WriteAllText(Path.Combine(output, "reliability.json"), JsonSerializer.Serialize(new
            { Success = true, Assertions = _checks, ProductStartup = false, RealPhone = false, UserKeys = false,
                RealAudioWrites = false, UserProcessesStopped = false }));
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void Pump(Task task) => task.GetAwaiter().GetResult();

    private static ProcessStartInfo HelperStart(string output, string mode, string extra = "")
    {
        var start = new ProcessStartInfo(AppInfo.ExecutablePath!) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add(output);
        start.ArgumentList.Add(mode);
        foreach (var value in extra.Split(' ', StringSplitOptions.RemoveEmptyEntries)) start.ArgumentList.Add(value);
        return start;
    }

    [DllImport("kernel32.dll")] private static extern uint SetErrorMode(uint mode);
}
