using SonicRoute.Core;
using SonicRoute.Native.Product;
using System.Text.Json;

internal static partial class Program
{
    private static void CheckWriterAndLifetime()
    {
        var demand = new ShellDemand();
        demand.SetForeground(true, true, true);
        demand.AddClipboard();
        demand.AddClipboard();
        demand.Start();
        demand.RemoveClipboard();
        demand.SetForeground(false, false, true);
        Check(demand.Requested.HasFlag(ShellInterest.Foreground | ShellInterest.Clipboard | ShellInterest.Device),
            "starting the resident host preserves other owners and the remaining clipboard lease");
        demand.SetForeground(false, false, false);
        Check(!demand.Requested.HasFlag(ShellInterest.Foreground) && demand.Requested.HasFlag(ShellInterest.Clipboard),
            "last foreground user releases only its own hook");
        demand.RemoveClipboard();
        Check(demand.Requested == ApplicationHost.ResidentInterest(ShellInterest.None),
            "last clipboard lease returns to resident signals");
        bool disposed = false;
        ShutdownStep.Run("Injected", () => throw new IOException("injected release failure"));
        ShutdownStep.Run("Next", () => disposed = true);
        Check(disposed, "a failed shutdown component cannot strand the following component");

        ClearConfigurationCache();
        var cfg = ConfigService.Load();
        string path = ConfigService.ConfigPath;
        var writer = typeof(ConfigService).GetField("_writeLock", StaticHidden)!.GetValue(null)!;
        using var ready = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var held = Task.Run(() =>
        {
            lock (writer) { ready.Set(); release.Wait(TimeSpan.FromSeconds(8)); }
        });
        var results = new List<ConfigService.WriteResult>();
        ConfigService.QueuedWriteCompleted += results.Add;
        try
        {
            Check(ready.Wait(TimeSpan.FromSeconds(3)), "fixture owns only the isolated writer gate");
            for (int i = 0; i < 100; i++)
            {
                cfg.AppNames["async"] = i.ToString();
                ConfigService.QueueSettings(cfg);
            }
            cfg.VolumeStep = 13;
            ConfigService.QueueSave(cfg);
            cfg.AppNames["async"] = "edited after capture";
            Check(!held.IsCompleted && ConfigService.HasUnsavedChanges && !ConfigService.PendingSaves.IsCompleted,
                "ordinary settings and a final drag return without waiting for storage");
            release.Set();
            held.GetAwaiter().GetResult();
            ConfigService.FlushPendingSaves();
            using var disk = JsonDocument.Parse(File.ReadAllBytes(path));
            Check(results is [{ Saved: true, Settings: true }] && !ConfigService.HasUnsavedChanges
                && disk.RootElement.GetProperty("AppNames").GetProperty("async").GetString() == "99"
                && disk.RootElement.GetProperty("VolumeStep").GetInt32() == 13,
                "one frozen settings receipt covers a coalesced burst and the last drag");

            ConfigService.WriteResult failed;
            using (var busy = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                cfg.VolumeStep = 8;
                ConfigService.QueueSettings(cfg);
                ConfigService.FlushPendingSaves();
                failed = results.Last();
                Check(!failed.Saved && ConfigService.HasUnsavedChanges && cfg.VolumeStep == 8,
                    "background failure leaves rollback to the owner");
                Check(ConfigService.RestoreFailedSettings(cfg, failed) && cfg.VolumeStep == 13
                    && !ConfigService.RestoreFailedSettings(cfg, failed),
                    "only the owner applies a failed settings generation once");
                cfg.VolumeStep = 6;
                ConfigService.QueueSettings(cfg);
                ConfigService.FlushPendingSaves();
                failed = results.Last();
            }
            cfg.VolumeStep = 15;
            ConfigService.QueueSettings(cfg);
            Check(!ConfigService.RestoreFailedSettings(cfg, failed) && cfg.VolumeStep == 15,
                "delayed failure cannot revert a later edit");
            ConfigService.FlushPendingSaves();
            Check(results.Last().Saved && results.Last().Version > failed.Version && !ConfigService.HasUnsavedChanges,
                "a later save clears the dirty state after storage recovery");
            lock (writer)
            {
                cfg.VolumeStep = 17;
                ConfigService.QueueSettings(cfg);
                cfg.VolumeStep = 18;
                Check(ConfigService.TryCommit(cfg), "critical transaction confirms an earlier queued edit");
            }
            ClearConfigurationCache();
            Check(ConfigService.Load().VolumeStep == 18 && ConfigService.PendingSaves.IsCompleted,
                "an immediate shutdown barrier preserves the confirmed version");
        }
        finally
        {
            release.Set();
            ConfigService.QueuedWriteCompleted -= results.Add;
        }
    }
}
