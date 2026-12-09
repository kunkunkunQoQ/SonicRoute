#if NET10_0_OR_GREATER
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SonicRoute.Core;

internal static partial class Program
{
    // Run in a fresh process with SONICROUTE_DATA_DIRECTORY pointing to an empty folder.
    private static void SharedProfileChecks(bool busy)
    {
        Directory.CreateDirectory(AppDataRoot.DirectoryPath);
        string path = ConfigService.ConfigPath;
        if (File.Exists(path)) throw new IOException("Expected an empty shared-profile fixture.");
        File.WriteAllText(path, """{"FixedAppName":"saved"}""");
        if (busy)
        {
            string key = @"Global\SonicRoute.Settings." + Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())));
            using var acquired = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                using var mutex = new Mutex(false, key);
                mutex.WaitOne();
                try { acquired.Set(); release.Wait(); } finally { mutex.ReleaseMutex(); }
            });
            holder.Start(); acquired.Wait();
            try
            {
                Check(ConfigService.Load().FixedAppName == "saved",
                    "cold start can read committed settings while sibling owns the writer lease");
            }
            finally { release.Set(); holder.Join(); }
            var owner = ConfigService.Load();
            owner.FixedAppName = "next";
            Check(ConfigService.TryCommit(owner), "commits resume after sibling releases the writer");
            return;
        }

        var live = ConfigService.Load();
        var external = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path))!;
        external.HiddenPanelApps.Add("sibling.exe");
        File.WriteAllText(path, JsonSerializer.Serialize(external));
        live.FixedAppName = "merged";
        Check(ConfigService.TryCommit(live), "disjoint sibling and local edits saved");
        live.FixedAppName = "uncommitted export edit";
        string saved = File.ReadAllText(path);
        var portable = JsonSerializer.Deserialize<AppConfig>(ConfigService.CaptureExportSnapshot())!;
        Check(portable.FixedAppName == live.FixedAppName && portable.HiddenPanelApps.Contains("sibling.exe"),
            "export contains sibling's persisted and owner's current fields");
        Check(File.ReadAllText(path) == saved && !live.HiddenPanelApps.Contains("sibling.exe"),
            "export is read-only and does not publish sibling data to live state");
        var colliding = JsonSerializer.Deserialize<AppConfig>(saved)!;
        colliding.FixedAppName = "sibling's new value";
        string changed = JsonSerializer.Serialize(colliding);
        File.WriteAllText(path, changed);
        bool conflict = false;
        try { _ = ConfigService.CaptureExportSnapshot(); } catch (IOException) { conflict = true; }
        Check(conflict && live.FixedAppName == "uncommitted export edit" && File.ReadAllText(path) == changed,
            "conflicting export fails closed without changing either owner's settings");
    }
}
#endif
