using System.Collections;
using System.IO;
using System.Reflection;
using System.Text.Json;
using SonicRoute.Core;

internal static partial class Program
{
    private static void ClearConfigurationCache()
    {
        ConfigService.FlushPendingSaves();
        foreach (string name in new[] { "_cache", "_publishedSnapshot", "<LoadWarning>k__BackingField" })
            typeof(ConfigService).GetField(name, StaticHidden)!.SetValue(null, null);
        typeof(ConfigService).GetField("_savesBlocked", StaticHidden)!.SetValue(null, false);
    }

    private static void CheckConfiguration()
    {
        string path = ConfigService.ConfigPath; Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Check(path.Contains("isolated-data"), "configuration tests are isolated from user settings");
        var fields = typeof(AppConfig).GetProperties().Where(p =>
            !p.IsDefined(typeof(System.Text.Json.Serialization.JsonExtensionDataAttribute)) &&
            (typeof(IDictionary).IsAssignableFrom(p.PropertyType) || typeof(IList).IsAssignableFrom(p.PropertyType))).ToArray();
        File.WriteAllText(path, "{" + string.Join(",", fields.Select(p => "\"" + p.Name + "\":null")) + "}");
        var cfg = ConfigService.Load();
        Check(cfg.AdditionalFields == null && fields.Length > 0 && fields.All(p => (p.GetValue(cfg) == null) ==
            (p.Name is nameof(AppConfig.CaptureForwardGains)
                or nameof(AppConfig.PendingPlaybackRoutes) or nameof(AppConfig.PlaybackVolumeLinks))),
            "explicit-null configuration collections follow their required and optional contracts");
        cfg.Hotkeys["action"] = "Ctrl+F24"; cfg.DeviceNames["device"] = "first";
        Check(ConfigService.TrySave(cfg), "normalized configuration saves successfully");
        string first = File.ReadAllText(path);
        cfg.DeviceNames["device"] = "second";
        Check(ConfigService.TrySave(cfg) && File.ReadAllText(ConfigService.BackupPath) == first,
            "saving retains the complete previous configuration in an atomic .bak");
        string second = File.ReadAllText(path);
        File.Delete(ConfigService.BackupPath); Directory.CreateDirectory(ConfigService.BackupPath);
        cfg.DeviceNames["device"] = "third";
        Check(!ConfigService.TrySave(cfg) && File.ReadAllText(path) == second,
            "a backup failure prevents overwriting the current configuration");
        Directory.Delete(ConfigService.BackupPath);
        Check(ConfigService.TrySave(cfg), "saving recovers when the backup destination becomes available");
        File.WriteAllText(path, "{broken-json"); ClearConfigurationCache(); cfg = ConfigService.Load();
        var notice = ConfigService.LoadWarning ?? throw new Exception("Expected configuration recovery notice");
        Check(notice.UsedBackup && !notice.SavesBlocked && cfg.DeviceNames["device"] == "second",
            "corrupt primary configuration restores the last valid backup");
        Check(File.Exists(notice.PreservedPath) && File.ReadAllText(notice.PreservedPath!) == "{broken-json"
            && File.ReadAllText(path) == second,
            "corrupt bytes are quarantined and the last valid backup is restored on disk");
        Check(ConfigService.TrySave(cfg) && File.Exists(ConfigService.BackupPath), "saving recovered settings keeps the backup available");
        File.Delete(ConfigService.BackupPath); File.WriteAllText(path, "null"); ClearConfigurationCache();
        cfg = ConfigService.Load(); notice = ConfigService.LoadWarning!;
        Check(notice != null && !notice.UsedBackup && File.ReadAllText(notice.PreservedPath!) == "null" && cfg.Hotkeys.Count == 0,
            "a JSON null root is quarantined and default settings are explicitly reported");
        Check(ConfigService.TrySave(cfg), "safe defaults save only after the damaged original is preserved");
        string lockedOriginal = File.ReadAllText(path);
        using (var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            ClearConfigurationCache(); cfg = ConfigService.Load();
            Check(ConfigService.LoadWarning?.SavesBlocked == true && !ConfigService.TrySave(cfg),
                "an unreadable original blocks writes instead of silently losing settings");
        }
        Check(File.ReadAllText(path) == lockedOriginal, "failed preservation leaves original bytes unchanged");
        ClearConfigurationCache(); cfg = ConfigService.Load();
        File.WriteAllText(path, "{bad-again"); ClearConfigurationCache();
        int before = Directory.GetFiles(Path.GetDirectoryName(path)!, "config.json.corrupt-*").Length;
        var loads = Enumerable.Range(0, 6).Select(_ => Task.Run(ConfigService.Load)).ToArray();
        Task.WaitAll(loads);
        Check(loads.All(t => ReferenceEquals(t.Result, loads[0].Result))
            && Directory.GetFiles(Path.GetDirectoryName(path)!, "config.json.corrupt-*").Length == before + 1,
            "concurrent first loads publish one cache and preserve a corrupt file exactly once");
        cfg = ConfigService.Load(); Check(ConfigService.TrySave(cfg), "recovered configuration remains writable after concurrent loading");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "import.json"), "{\"Hotkeys\":null,\"DeviceNames\":{\"test\":null}}");
        byte[] prepared = ConfigService.PrepareImport(Path.Combine(Path.GetDirectoryName(path)!, "import.json"))!;
        var imported = ConfigService.ReadPreparedConfig(prepared)!;
        Check(imported.Hotkeys != null && imported.DeviceNames["test"] == "", "import preview normalizes null collections and null mapping values");
        Check(ConfigService.ApplyImport(prepared) && ConfigService.Load().Hotkeys != null,
            "import commit and reload retain null-safe settings and back up the previous configuration");
        cfg = ConfigService.Load(); cfg.DeviceNames["queued"] = "queued-save"; ConfigService.QueueSave(cfg); ConfigService.FlushPendingSaves();
        using var saved = JsonDocument.Parse(File.ReadAllText(path));
        Check(saved.RootElement.GetProperty("DeviceNames").GetProperty("queued").GetString() == "queued-save"
            && File.Exists(ConfigService.BackupPath), "coalesced background saves also retain a backup");
    }
}
