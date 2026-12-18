using System.Reflection;
using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Core.Models;

internal static partial class Program
{
    private static void Abcde()
    {
        string? isolated = Environment.GetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY");
        Check(!string.IsNullOrWhiteSpace(isolated) && Path.GetFullPath(isolated) == Path.GetDirectoryName(ConfigService.ConfigPath), "persistence fixture isolated before service initialization");
        Directory.CreateDirectory(isolated!);
        var gate = typeof(ConfigService).GetField("_writeLock", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var config = new AppConfig();
        int completed = 0; bool? outcome = null;
        Action<bool> saved = ok => { Interlocked.Increment(ref completed); outcome = ok; };
        ConfigService.SaveCompleted += saved;
        try
        {
            lock (gate)
            {
                for (int i = 0; i < 200; i++) { config.AppNames["fixture"] = i.ToString(); ConfigService.QueueSave(config); }
                config.AppNames["fixture"] = "mutated after capture";
            }
            ConfigService.FlushPendingSaves();
            AppConfig Disk() => JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigService.ConfigPath))!;
            Check(Disk().AppNames["fixture"] == "199", "queued saves keep the last independent collection snapshot");
            Check(completed <= 2 && outcome == true && ConfigService.PendingSaves.IsCompleted, "burst coalesces saves and leaves no worker pending");
            lock (gate)
            {
                ConfigService.QueueSave(new AppConfig { FixedAppName = "old pending" });
                Check(ConfigService.TrySave(new AppConfig { FixedAppName = "new synchronous" }), "critical synchronous save succeeds");
            }
            ConfigService.FlushPendingSaves();
            Check(Disk().FixedAppName == "new synchronous", "older pending save cannot overwrite a critical save");
            string source = Path.Combine(isolated!, "incoming.json");
            File.WriteAllText(source, "{\"FixedAppName\":\"imported\",\"FutureOption\":17,\"AutoRules\":[{\"Id\":\"archive\",\"Name\":\"Archived\",\"Enabled\":false}]}");
            byte[] before = File.ReadAllBytes(ConfigService.ConfigPath);
            var prepared = ConfigService.PrepareImport(source) ?? throw new InvalidOperationException("Import fixture rejected");
            using (var settings = JsonDocument.Parse(prepared))
                Check(!settings.RootElement.TryGetProperty("AutoRules", out _)
                    && settings.RootElement.GetProperty("FutureOption").GetInt32() == 17
                    && File.ReadAllText(source).Contains("Archived"),
                    "explicit settings import preserves the source archive and other fields without installing rules");
            Check(ConfigService.ReadPreparedConfig(prepared)?.FixedAppName == "imported"
                && File.ReadAllBytes(ConfigService.ConfigPath).SequenceEqual(before), "preparing and canceling an import leaves persisted configuration unchanged");
            foreach (bool reset in new[] { false, true })
            {
                string operation = reset ? "reset" : "import";
                string lastEdit = "edit before failed " + operation;
                lock (gate)
                {
                    ConfigService.QueueSave(new AppConfig { FixedAppName = lastEdit });
                    using var busy = File.Open(ConfigService.BackupPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    bool replaced = reset ? ConfigService.TryResetToDefault(out _) : ConfigService.ApplyImport(prepared);
                    Check(!replaced, "locked backup rejects " + operation);
                }
                ConfigService.FlushPendingSaves();
                Check(Disk().FixedAppName == lastEdit && ConfigService.Load().FixedAppName == lastEdit,
                    "failed " + operation + " preserves the edit already queued for writing");
            }
            lock (gate)
            {
                ConfigService.QueueSave(new AppConfig { FixedAppName = "obsolete before import" });
                Check(ConfigService.ApplyImport(prepared), "prepared import commits");
            }
            ConfigService.FlushPendingSaves();
            using (var doc = JsonDocument.Parse(File.ReadAllText(ConfigService.ConfigPath)))
                Check(doc.RootElement.GetProperty("FixedAppName").GetString() == "imported" && doc.RootElement.GetProperty("FutureOption").GetInt32() == 17,
                    "import fences pending saves and preserves unknown fields");
            byte[] importedBytes = File.ReadAllBytes(ConfigService.ConfigPath);
            using (var locked = new FileStream(ConfigService.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                ConfigService.QueueSave(new AppConfig { FixedAppName = "blocked save" });
                ConfigService.FlushPendingSaves();
                Check(outcome == false, "failed asynchronous save reports failure");
            }
            Check(File.ReadAllBytes(ConfigService.ConfigPath).SequenceEqual(importedBytes), "failed atomic save preserves all existing bytes");
            ConfigService.QueueSave(new AppConfig { FixedAppName = "recovered save" }); ConfigService.FlushPendingSaves();
            Check(outcome == true && Disk().FixedAppName == "recovered save", "later edits recover persistence after file contention");
            var actions = AutoActionDisplay.Groups.SelectMany(group => group.Actions).ToArray();
            // Wire IDs 39 and 40 are retired; validating only the count lets a reused ID slip through.
            var stableIds = Enumerable.Range(0, 39).Concat(new[] { 41, 42, 43 }).ToArray();
            Check(Enum.GetValues(typeof(AutoRuleAction)).Cast<AutoRuleAction>().Select(a => (int)a).SequenceEqual(stableIds)
                && (int)AutoRuleAction.CycleGroupOutput == 41 && (int)AutoRuleAction.CycleGroupInput == 42,
                "stable action IDs exclude retired values and preserve group routing IDs");
            Check(actions.Select(a => (int)a).OrderBy(id => id).SequenceEqual(stableIds),
                "display metadata covers every stable action ID exactly once");
            var oldHistory = JsonSerializer.Deserialize<ExecutionHistoryEntry>("{\"Steps\":[{\"Number\":1,\"Action\":0,\"Status\":\"success\"}]}")!;
            Check(oldHistory.Steps[0].TargetDeviceId == null && oldHistory.Steps[0].TotalTargets == null, "old execution history loads without optional target details");
            var rule = new AutoRule { Id = "metadata-test", Name = "metadata test" };
            AutoRuleStore.Save(rule);
            var first = AutoRuleStore.ReadDisplaySnapshot();
            Check(first.Fingerprints!.ContainsKey(rule.Id) && AutoRuleStore.ReadDisplaySnapshot(first.Revision).Rules == null, "unchanged rule revision skips list and fingerprint generation");
            string fingerprint = first.Fingerprints[rule.Id];
            rule.Name = "changed metadata"; AutoRuleStore.Save(rule);
            var second = AutoRuleStore.ReadDisplaySnapshot(first.Revision);
            Check(second.Fingerprints![rule.Id] != fingerprint, "rule edit invalidates cached display fingerprint");
            var unusualRules = new[] { new AutoRule { Id = "reserved-stem", Name = "NUL" },
                new AutoRule { Id = "long-stem", Name = new string('一', 250) } };
            foreach (var unusual in unusualRules)
            {
                AutoRuleStore.Save(unusual);
                Check(AutoRuleStore.Find(unusual.Id)?.Name == unusual.Name, "safe filename preserves display name: " + unusual.Id);
                AutoRuleStore.Delete(unusual.Id);
            }
#if NET10_0_OR_GREATER
            var once = new AutoRule
            {
                Id = "once-edit", Name = "Once before editor", Enabled = true,
                Trigger = AutoRuleTrigger.Schedule, ScheduleMode = 0, ScheduleTime = "12:34"
            };
            AutoRuleStore.Save(once);
            var draft = AutoRuleStore.Find(once.Id)!;
            Check(AutoRuleStore.ClaimScheduledRun(once, "2026-10-23 12:34") != null, "once fixture claimed");
            draft.Name = "Once after editor";
            AutoRuleStore.SaveEditedRule(draft);
            var stored = AutoRuleStore.Find(once.Id)!;
            Check(stored.Name == draft.Name && !stored.Enabled && stored.LastRunKey == "2026-10-23 12:34",
                "saving a stale editor does not re-enable a claimed once rule");

            var live = ConfigService.Load();
            var external = Disk();
            external.AppNames["other"] = "other edition";
            external.HiddenPanelApps.Add("external.exe");
            File.WriteAllText(ConfigService.ConfigPath, JsonSerializer.Serialize(external));
            live.FixedAppName = "local edit";
            Check(ConfigService.TryCommit(live) && Disk().FixedAppName == "local edit"
                && Disk().AppNames["other"] == "other edition", "different settings merge across editions");
            live.FixedAppName = "second local edit";
            Check(ConfigService.TryCommit(live) && Disk().AppNames["other"] == "other edition"
                && Disk().HiddenPanelApps.Contains("external.exe"),
                "a subsequent save still preserves the other edition's settings");
            byte[] beforeConflict = File.ReadAllBytes(ConfigService.ConfigPath);
            live.AppNames["local"] = "local edition";
            Check(!ConfigService.TryCommit(live, out bool sharedConflict) && sharedConflict
                && !live.AppNames.ContainsKey("local") && File.ReadAllBytes(ConfigService.ConfigPath).SequenceEqual(beforeConflict),
                "conflicting dictionary edit leaves the disk unchanged");
            live.HiddenPanelApps.Add("local.exe");
            Check(!ConfigService.TryCommit(live, out sharedConflict) && sharedConflict
                && !live.HiddenPanelApps.Contains("local.exe") && File.ReadAllBytes(ConfigService.ConfigPath).SequenceEqual(beforeConflict),
                "conflicting list edit leaves the disk unchanged");
#endif
            AutoRuleStore.Shutdown();
        }
        finally { ConfigService.FlushPendingSaves(); ConfigService.SaveCompleted -= saved; }
    }
}
