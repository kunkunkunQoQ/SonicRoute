using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using SonicRoute;
using SonicRoute.Core;
using SonicRoute.Native.Product;

internal static partial class Program
{
    private static void CheckNativeCli(string output)
    {
        // Verify public safe verb allowlist strictly excludes privileged/debug/exit verbs.
        foreach (string safe in new[]
        {
            "status", "devices", "apps", "current", "default", "default-set",
            "volume", "mute", "route", "outputs-get", "outputs-set", "cycle-output", "run-rule"
        })
            Check(NativeCliClient.IsPublicSafeVerb(safe), "native CLI allows safe verb " + safe);

        foreach (string blocked in new[]
        {
            "exit", "restart", "install", "language", "panel", "osd", "activate",
            "group", "observe", "outputs-clear-saved", "route-test", "windows-link"
        })
            Check(!NativeCliClient.IsPublicSafeVerb(blocked), "native CLI blocks privileged verb " + blocked);

        // Verify --json envelope formatting (scalars, errors, and JSON passthrough).
        using (var scalar = JsonDocument.Parse(NativeCliClient.FormatJsonReply("default-set", "ok")))
        {
            Check(scalar.RootElement.GetProperty("ok").GetBoolean() &&
                  scalar.RootElement.GetProperty("verb").GetString() == "default-set" &&
                  scalar.RootElement.GetProperty("result").GetString() == "ok",
                "native CLI --json wraps scalar replies in structured envelope");
        }
        using (var err = JsonDocument.Parse(NativeCliClient.FormatJsonReply("route", "error: invalid_arguments")))
        {
            Check(!err.RootElement.GetProperty("ok").GetBoolean() &&
                  err.RootElement.GetProperty("error").GetString() == "invalid_arguments",
                "native CLI --json wraps error replies in structured envelope");
        }
        using (var arr = JsonDocument.Parse(NativeCliClient.FormatJsonReply("devices", "[{\"Id\":\"dev1\",\"Name\":\"Speakers\"}]")))
        {
            Check(arr.RootElement.ValueKind == JsonValueKind.Array && arr.RootElement.GetArrayLength() == 1,
                "native CLI --json passes valid JSON payloads through unchanged");
        }

        // End-to-end fast native pipe round-trip using a randomized local fixture pipe.
        string fixtureEdition = "NativeCliFixture_" + Guid.NewGuid().ToString("N");
        string sid = WindowsIdentity.GetCurrent().User!.Value;
        string pipeName = $"SonicRoute.NativeControl.{fixtureEdition}.{Process.GetCurrentProcess().SessionId}.{sid}";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var exchange = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(timeout.Token);
            string rawReq = await RuleCommandFrame.ReadFrameAsync(server, timeout.Token);
            using var reqDoc = JsonDocument.Parse(rawReq);
            if (reqDoc.RootElement.GetProperty("Verb").GetString() != "mute")
                throw new Exception("Expected normalized mute verb, got: " + rawReq);
            var argsEl = reqDoc.RootElement.GetProperty("Args");
            if (argsEl.GetArrayLength() != 3 || argsEl[0].GetString() != "render" ||
                argsEl[1].GetString() != "default" || argsEl[2].GetString() != "toggle")
                throw new Exception("Unexpected mute args: " + rawReq);
            await RuleCommandFrame.WriteFrameAsync(server, "{\"Percent\":75,\"Muted\":true,\"Count\":1}", timeout.Token);
        });

        string captured = "";
        int exitCode = NativeCliClient.RunShortCommand(["mute", "--json"], [fixtureEdition], text => captured = text);
        exchange.GetAwaiter().GetResult();
        captured = captured.Trim();
        File.WriteAllText(Path.Combine(output, "native-cli-mute-json.txt"), captured);
        using var muteJson = JsonDocument.Parse(captured);
        Check(exitCode == 0 && muteJson.RootElement.GetProperty("Percent").GetInt32() == 75 &&
              muteJson.RootElement.GetProperty("Muted").GetBoolean(),
            "native CLI fast pipe client executes normalized safe verb and outputs valid JSON");
    }

    private static void CheckAudioDiagnostics(string output)
    {
        // 1. DrmSilenceDetector must prevent brief-silence and single-spike false positives.
        var drm = new DrmSilenceDetector();
        drm.ObservePacket(1000, silent: true);
        Check(!drm.EvaluateSessionPeak(2000, 0.5f, true) && !drm.Detected,
            "DRM detector ignores brief silence (< 2.5s) even with active session peak");
        Check(!drm.EvaluateSessionPeak(4000, 0.0f, true) && !drm.Detected,
            "DRM detector ignores sustained silence when session peak is quiet (paused/silent app)");
        Check(!drm.EvaluateSessionPeak(4200, 0.4f, true) && !drm.Detected,
            "DRM detector requires 2 spaced active peak confirmations before triggering");
        Check(!drm.EvaluateSessionPeak(4500, 0.4f, true) && !drm.Detected,
            "DRM detector enforces minimum confirmation spacing (800ms)");
        Check(drm.EvaluateSessionPeak(5100, 0.4f, true) && drm.Detected,
            "DRM detector triggers after sustained silence + 2 spaced active peak confirmations");
        Check(drm.ObservePacket(5200, silent: false) && !drm.Detected,
            "DRM detector clears immediately once non-silent loopback audio arrives");

        // 2. AudioDiagnostics structured flags, wire routing, and localized tooltip rendering.
        AudioDiagnostics.ResetForTests();
        const int fakePid = 424242;
        const string fakeEndpoint = "ep-exclusive-test";
        AudioDiagnostics.ReportProcessFlag(fakePid, AudioDiagnosticFlags.ProtectedProcessFallback, 5);
        AudioDiagnostics.ReportSinkFlag(fakePid, fakeEndpoint, AudioDiagnosticFlags.DeviceInExclusiveUse, AudioDiagnostics.AudclntEDeviceInUse);
        AudioDiagnostics.ReportSinkFlag(fakePid, fakeEndpoint, AudioDiagnosticFlags.ShortPeriodDegraded, periodStep: 1);
        var procFlags = AudioDiagnostics.GetProcessFlags(fakePid);
        var wireFlags = AudioDiagnostics.GetWireFlags(fakePid, fakeEndpoint, isForwardWire: true);
        Check(procFlags.HasFlag(AudioDiagnosticFlags.ProtectedProcessFallback) &&
              procFlags.HasFlag(AudioDiagnosticFlags.DeviceInExclusiveUse) &&
              procFlags.HasFlag(AudioDiagnosticFlags.ShortPeriodDegraded),
            "AudioDiagnostics aggregates process and sink diagnostic flags");
        Check(wireFlags.HasFlag(AudioDiagnosticFlags.DeviceInExclusiveUse) &&
              wireFlags.HasFlag(AudioDiagnosticFlags.ShortPeriodDegraded),
            "AudioDiagnostics reports sink-specific flags on forwarding wires");
        Check(!string.IsNullOrWhiteSpace(AudioDiagnostics.FormatShortBadge(wireFlags)) &&
              AudioDiagnostics.FormatTooltip(procFlags).Length > 20,
            "AudioDiagnostics formats localized badge and troubleshooting tooltip");

        // 3. Rate-limited catch counters + diagnostic log export.
        SonicRoute.Core.ExceptionDiagnostics.ResetCountersForTests();
        var comErr = new System.Runtime.InteropServices.COMException("device busy", AudioDiagnostics.AudclntEDeviceInUse);
        for (int i = 0; i < 25; i++)
            SonicRoute.Core.ExceptionDiagnostics.RecordRateLimited("Test.HighFreqCatch", comErr, logIntervalSeconds: 60);
        var snapshots = SonicRoute.Core.ExceptionDiagnostics.GetCounterSnapshots();
        Check(snapshots.Count == 1 && snapshots[0].Category == "Test.HighFreqCatch" && snapshots[0].TotalCount == 25,
            "ExceptionDiagnostics.RecordRateLimited aggregates high-frequency catch counts");

        string exportPath = Path.Combine(output, "diagnostics-export.log");
        SonicRoute.Core.ExceptionDiagnostics.ExportDiagnostics(exportPath, AudioDiagnostics.FormatRuntimeSummary());
        string exported = File.ReadAllText(exportPath, Encoding.UTF8);
        Check(exported.Contains("Test.HighFreqCatch", StringComparison.Ordinal) &&
              exported.Contains("count=25", StringComparison.Ordinal) &&
              exported.Contains("DeviceInExclusiveUse", StringComparison.Ordinal),
            "Diagnostic log export includes both rate-limited counters and active audio diagnostics");

        AudioDiagnostics.ResetForTests();
        SonicRoute.Core.ExceptionDiagnostics.ResetCountersForTests();
    }

    private static void CheckPhase3Capabilities(bool phone)
    {
        // --- Task 7: Auto-Restore rollback stack, Cooldown, AND Conditions, Single-Rule Share ---
        var stack = new RuleRestoreStack();
        stack.Capture("rule-a", "sys:out", new RestoreFieldValue { Kind = "sys:out", StringValue = "dev-orig" });
        // Idempotent duplicate capture keeps first baseline
        stack.Capture("rule-a", "sys:out", new RestoreFieldValue { Kind = "sys:out", StringValue = "dev-ignored" });
        stack.Capture("rule-b", "sys:out", new RestoreFieldValue { Kind = "sys:out", StringValue = "dev-a" });
        // Out-of-order release of bottom rule-a transfers original baseline upward without clobbering active rule-b
        var releasedA = stack.ReleaseRule("rule-a");
        Check(releasedA.Count == 0 && stack.HasActiveRule("rule-b"),
            "RuleRestoreStack out-of-order release preserves overriding rule and transfers baseline upward");
        var releasedB = stack.ReleaseRule("rule-b");
        Check(releasedB.Count == 1 && releasedB[0].FieldKey == "sys:out" && releasedB[0].Value.StringValue == "dev-orig" && stack.IsEmpty,
            "RuleRestoreStack final release restores original pre-rule baseline");

        // LIFO release order
        stack.Capture("r1", "sys:vol", new RestoreFieldValue { Kind = "sys:vol", IntValue = 70 });
        stack.Capture("r2", "sys:vol", new RestoreFieldValue { Kind = "sys:vol", IntValue = 40 });
        var lifo2 = stack.ReleaseRule("r2");
        var lifo1 = stack.ReleaseRule("r1");
        Check(lifo2.Count == 1 && lifo2[0].Value.IntValue == 40 && lifo1.Count == 1 && lifo1[0].Value.IntValue == 70,
            "RuleRestoreStack LIFO release restores intermediate then original baseline");

        // Cooldown enforcement
        AutoRuleService.ResetCooldownForTests();
        Check(AutoRuleService.TryConsumeCooldown("cd-rule", 2000, nowMsOverride: 10_000), "Cooldown allows initial trigger");
        Check(!AutoRuleService.TryConsumeCooldown("cd-rule", 2000, nowMsOverride: 11_500), "Cooldown suppresses trigger inside window");
        Check(AutoRuleService.TryConsumeCooldown("cd-rule", 2000, nowMsOverride: 12_000), "Cooldown allows trigger once elapsed");
        AutoRuleService.ResetCooldownForTests();

        // Preconditions (AND + overnight time window)
        var conds = new List<SonicRoute.Core.Models.AutoRuleCondition>
        {
            new() { Kind = SonicRoute.Core.Models.AutoRuleConditionKind.DeviceOnline, Target = "dev-headphones" },
            new() { Kind = SonicRoute.Core.Models.AutoRuleConditionKind.ProcessRunning, Target = "discord" },
            new() { Kind = SonicRoute.Core.Models.AutoRuleConditionKind.TimeWindow, StartTime = "22:00", EndTime = "07:00" }
        };
        Check(AutoRuleConditionEvaluator.EvaluateAll(conds,
                d => d == "dev-headphones", p => p == "discord", new TimeSpan(23, 30, 0)),
            "AutoRuleConditionEvaluator evaluates AND + overnight pre-midnight window");
        Check(AutoRuleConditionEvaluator.EvaluateAll(conds,
                d => d == "dev-headphones", p => p == "discord", new TimeSpan(2, 15, 0)),
            "AutoRuleConditionEvaluator evaluates overnight post-midnight window");
        Check(!AutoRuleConditionEvaluator.EvaluateAll(conds,
                d => d == "dev-headphones", p => p == "discord", new TimeSpan(14, 0, 0)),
            "AutoRuleConditionEvaluator rejects outside time window");
        Check(!AutoRuleConditionEvaluator.EvaluateAll(conds,
                d => false, p => p == "discord", new TimeSpan(23, 30, 0)),
            "AutoRuleConditionEvaluator enforces AND when device is offline");

        // Single-rule share (.srrule) AOT serialization + sanitization
        var shareRule = new SonicRoute.Core.Models.AutoRule
        {
            Id = "orig-id",
            Name = "Night Gaming",
            Enabled = true,
            Trigger = SonicRoute.Core.Models.AutoRuleTrigger.AppStart,
            TriggerApp = "game.exe",
            Hotkey = "Ctrl+Alt+G",
            LastRunKey = "2026-12-17",
            AutoRestoreOnEnd = true,
            CooldownMs = 3000,
            Conditions = conds,
            Actions =
            [
                new SonicRoute.Core.Models.AutoRuleStep { Action = SonicRoute.Core.Models.AutoRuleAction.SetSystemVolume, Volume = 35 }
            ]
        };
        string shareJson = AutoRuleStore.SerializeSingleRuleShare(shareRule);
        var imported = AutoRuleStore.ParseSingleRuleShare(shareJson, out bool hasExec);
        Check(!hasExec && imported.Enabled && imported.Id != shareRule.Id && imported.Hotkey == "" && imported.LastRunKey == "" &&
              imported.AutoRestoreOnEnd && imported.CooldownMs == 3000 && imported.Conditions?.Count == 3 && imported.Actions.Count == 1,
            "AutoRuleStore single-rule share round-trips extensions and clears host-bound fields");

        var execRule = new SonicRoute.Core.Models.AutoRule
        {
            Name = "Scripted Rule",
            Enabled = true,
            Trigger = SonicRoute.Core.Models.AutoRuleTrigger.Hotkey,
            Actions =
            [
                new SonicRoute.Core.Models.AutoRuleStep
                {
                    Action = SonicRoute.Core.Models.AutoRuleAction.RunPowerShell,
                    ProgramPaths = ["Write-Output 'hi'"]
                }
            ]
        };
        var importedExec = AutoRuleStore.ParseSingleRuleShare(AutoRuleStore.SerializeSingleRuleShare(execRule), out bool execFlag);
        Check(execFlag && !importedExec.Enabled, "AutoRuleStore disables imported rules containing executable/script steps");

        bool rejectedInvalid = false;
        try { AutoRuleStore.ParseSingleRuleShare("{\"format\":\"wrong\"}", out _); }
        catch (JsonException) { rejectedInvalid = true; }
        Check(rejectedInvalid, "AutoRuleStore rejects invalid single-rule share payloads");

        // --- Task 8: Multi-PID Process Tree Deduplication, AppIdentityKey Persistence, Short-Period Recovery ---
        var parents = new Dictionary<int, int>
        {
            [100] = 1,   // root browser process
            [101] = 100, // audio utility child
            [102] = 101, // grandchild
            [200] = 1,   // independent sibling
            [301] = 302, // synthetic cycle
            [302] = 301
        };
        bool DescendsFrom(int child, int ancestor)
        {
            int cur = child;
            for (int depth = 0; depth < 8 && parents.TryGetValue(cur, out int p); depth++)
            {
                if (p == ancestor) return true;
                cur = p;
            }
            return false;
        }
        var roots = ProcessTreeDeduplicator.SelectCaptureRoots([100, 101, 102, 200], DescendsFrom);
        Check(roots.Length == 2 && roots.Contains(100) && roots.Contains(200) && !roots.Contains(101) && !roots.Contains(102),
            "ProcessTreeDeduplicator keeps minimal root PIDs and eliminates covered child/grandchild duplicates");
        var cycleRoots = ProcessTreeDeduplicator.SelectCaptureRoots([301, 302], DescendsFrom);
        Check(cycleRoots.Length >= 1, "ProcessTreeDeduplicator handles cyclic parent maps safely");

        AppIdentityRouteRegistry.ClearAll();
        AppIdentityRouteRegistry.RecordRoute("exe:C:\\Apps\\browser.exe", ["ep-a", "ep-b"], "ep-a");
        var pidKeys = new Dictionary<int, string>
        {
            [100] = "exe:C:\\Apps\\browser.exe",
            [101] = "exe:C:\\Apps\\browser.exe",
            [200] = "exe:C:\\Apps\\other.exe"
        };
        Check(AppIdentityRouteRegistry.HasActiveRoutes &&
              AppIdentityRouteRegistry.TryGetActiveRoute("exe:C:\\Apps\\browser.exe", out var activeOutputs, out var activePref) &&
              activeOutputs.Length == 2 && activePref == "ep-a" &&
              AppIdentityRouteRegistry.FindSiblingPids("exe:C:\\Apps\\browser.exe", 100, [100, 101, 200], p => pidKeys.GetValueOrDefault(p)).SequenceEqual([101]),
            "AppIdentityRouteRegistry resolves siblings from live PIDs by AppIdentityKey");
        AppIdentityRouteRegistry.ForgetApp(pidKeys[100]);
        Check(!AppIdentityRouteRegistry.HasActiveRoutes &&
              !AppIdentityRouteRegistry.TryGetActiveRoute(pidKeys[101], out _, out _),
            "forgetting an app also clears the inherited route for its siblings");
        AppIdentityRouteRegistry.ClearAll();

        // Unified AppNames & AppIcons persistence keys with legacy fallback
        var cfg = new SonicRoute.Core.AppConfig();
        cfg.AppNames["app"] = "Legacy Name";
        cfg.AppNames["exe:C:\\DirA\\app.exe"] = "App Alpha";
        string legacyIcon = new string('b', 64) + ".png";
        string alphaIcon = new string('a', 64) + ".png";
        cfg.AppIcons["app"] = legacyIcon;
        cfg.AppIcons["exe:C:\\DirA\\app.exe"] = alphaIcon;
        var appA = new SonicRoute.Core.Models.AudioAppInfo { ProcessId = 1001, ProcessName = "app", AppIdentityKey = "exe:C:\\DirA\\app.exe", DisplayName = "app" };
        var appB = new SonicRoute.Core.Models.AudioAppInfo { ProcessId = 1002, ProcessName = "app", AppIdentityKey = "exe:D:\\DirB\\app.exe", DisplayName = "app" };
        Check(AppDisplayName.Get(appA, cfg) == "App Alpha" && AppDisplayName.Get(appB, cfg) == "Legacy Name",
            "AppDisplayName prefers AppIdentityKey and falls back to legacy ProcessName");
        Check(AppIconFiles.GetFileName(cfg, appA) == alphaIcon && AppIconFiles.GetFileName(cfg, appB) == legacyIcon,
            "AppIconFiles prefers AppIdentityKey and falls back to legacy ProcessName");

        // Short-period latency auto-recovery tracker
        var tracker = new SonicRoute.AndroidAudio.ShortPeriodRecoveryTracker();
        tracker.RecordDegraded(nowMs: 1_000);
        Check(!tracker.ObserveHealthyPlayback(nowMs: 1_000, periodStep: 1) &&
              !tracker.ObserveHealthyPlayback(nowMs: 31_000, periodStep: 1),
            "ShortPeriodRecoveryTracker waits full 60s stable window before probing");
        Check(tracker.ObserveHealthyPlayback(nowMs: 61_000, periodStep: 1),
            "ShortPeriodRecoveryTracker allows probe after 60s underrun-free stability");
        tracker.BeginProbe(nowMs: 61_000);
        // Rapid re-degradation within 120s doubles cooldown to 120s
        tracker.RecordDegraded(nowMs: 80_000);
        Check(tracker.RequiredStableSeconds >= 120 &&
              !tracker.ObserveHealthyPlayback(nowMs: 80_000, periodStep: 1) &&
              !tracker.ObserveHealthyPlayback(nowMs: 150_000, periodStep: 1) &&
              tracker.ObserveHealthyPlayback(nowMs: 201_000, periodStep: 1),
            "ShortPeriodRecoveryTracker applies exponential backoff on rapid re-degradation");

        // --- Task 9: Cross-Device Audio Source Selectors, Groups & External Triggers ---
        string btKey = "bluetooth-source:" + new string('A', 64);
        string winKey = "pc-link:" + new string('B', 64) + ":" + new string('C', 64);
        string apKey = "airplay-source:id:AABBCCDDEEFF";
        string andKey = "device:phone123\ncom.spotify.music";
        Check(SonicRoute.Core.Models.ExternalAudioSelectors.DetectCategory(btKey, btKey, btKey) == SonicRoute.Core.Models.ExternalAudioSelectors.Bluetooth &&
              SonicRoute.Core.Models.ExternalAudioSelectors.DetectCategory(winKey, winKey, winKey) == SonicRoute.Core.Models.ExternalAudioSelectors.WindowsLink &&
              SonicRoute.Core.Models.ExternalAudioSelectors.DetectCategory("airplay:receiver", apKey, "airplay:1") == SonicRoute.Core.Models.ExternalAudioSelectors.AirPlay &&
              SonicRoute.Core.Models.ExternalAudioSelectors.DetectCategory("android:com.spotify.music", andKey, "src1") == SonicRoute.Core.Models.ExternalAudioSelectors.Android,
            "ExternalAudioSelectors classifies all four cross-device audio source types");
        Check(SonicRoute.Core.Models.ExternalAudioSelectors.Matches(SonicRoute.Core.Models.ExternalAudioSelectors.Bluetooth, btKey, btKey, btKey) &&
              !SonicRoute.Core.Models.ExternalAudioSelectors.Matches(SonicRoute.Core.Models.ExternalAudioSelectors.Bluetooth, winKey, winKey, winKey) &&
              SonicRoute.Core.Models.ExternalAudioSelectors.Matches(SonicRoute.Core.Models.ExternalAudioSelectors.Any, winKey, winKey, winKey) &&
              SonicRoute.Core.Models.ExternalAudioSelectors.Matches("ext:" + btKey, btKey, btKey, btKey) &&
              SonicRoute.Core.Models.ExternalAudioSelectors.Matches("android:com.spotify.music", "android:com.spotify.music", andKey, "src1"),
            "ExternalAudioSelectors matches category wildcards and specific ext: identifiers accurately");
        Check(SonicRoute.Core.Models.AudioGroup.StableKey("ext:" + btKey) == "ext:" + btKey &&
              SonicRoute.Core.Models.AudioGroup.StableKey("ext:" + winKey) == "ext:" + winKey &&
              SonicRoute.Core.Models.AudioGroup.StableKey("ext:" + apKey) == "ext:" + apKey &&
              SonicRoute.Core.Models.AudioGroup.StableKey("ext:" + andKey) == "ext:" + andKey &&
              SonicRoute.Core.Models.AudioGroup.StableKey("ext:airplay-source:name:LivingRoom") == null,
            "AudioGroup.StableKey accepts all stable ext: cross-device keys and rejects name-only AirPlay");

        // ExternalAudioConnected single-rule share + AutoRestore release check
        var extRule = new SonicRoute.Core.Models.AutoRule
        {
            Id = "ext-rule-1",
            Name = "Bluetooth Desk Route",
            Enabled = true,
            Trigger = SonicRoute.Core.Models.AutoRuleTrigger.ExternalAudioConnected,
            TriggerApp = SonicRoute.Core.Models.ExternalAudioSelectors.Bluetooth,
            AutoRestoreOnEnd = true,
            CooldownMs = 1500,
            Actions =
            [
                new SonicRoute.Core.Models.AutoRuleStep
                {
                    Action = SonicRoute.Core.Models.AutoRuleAction.SetAppVolume,
                    TargetApp = SonicRoute.Core.Models.ExternalAudioSelectors.Bluetooth,
                    Volume = 75
                }
            ]
        };
        var importedExt = AutoRuleStore.ParseSingleRuleShare(AutoRuleStore.SerializeSingleRuleShare(extRule), out _);
        Check(importedExt.Trigger == SonicRoute.Core.Models.AutoRuleTrigger.ExternalAudioConnected &&
              importedExt.AutoRestoreOnEnd && importedExt.CooldownMs == 1500 &&
              importedExt.TriggerApp == SonicRoute.Core.Models.ExternalAudioSelectors.Bluetooth,
            "ExternalAudioConnected rule serializes and imports cleanly in " + (phone ? "Full" : "Lite"));

        AutoRuleRestoreManager.RegisterActiveRule(extRule);
        var noRelease = AutoRuleRestoreManager.FindActiveRulesToReleaseForExternalDisconnect(
            "android:com.spotify.music", andKey, "src1", static (a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase));
        var btRelease = AutoRuleRestoreManager.FindActiveRulesToReleaseForExternalDisconnect(
            btKey, btKey, btKey, static (a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase));
        Check(noRelease.Count == 0 && btRelease.Contains("ext-rule-1"),
            "AutoRuleRestoreManager releases ExternalAudioConnected rule only on matching external disconnect");
        AutoRuleRestoreManager.ReleaseRuleAsync("ext-rule-1", product: null).GetAwaiter().GetResult();
    }

    private static void CheckCommandRouting(string output) =>
        CheckCommandRoutingAsync(output).GetAwaiter().GetResult();

    private static async Task CheckCommandRoutingAsync(string output)
    {
        using var input=typeof(L10n).Assembly.GetManifestResourceStream("SonicRoute.Resources.RuleCommand.ps1")!;
        string script=new StreamReader(input).ReadToEnd();
        string prefix="EditionFixture"+Guid.NewGuid().ToString("N")+"_";
        foreach(string edition in new[]{"Full","Lite","Legacy","Store","StoreLite"}) script=script.Replace("'"+edition+"'","'"+prefix+edition+"'");
        string path=Path.Combine(output,"sr-fixture.ps1"); File.WriteAllText(path,script,new UTF8Encoding(true));
        foreach(string? option in new string?[]{null,"--lite","--full"})
        {
            string chosen=option=="--lite"?"Lite":"Full";
            string sid=WindowsIdentity.GetCurrent().User!.Value;
            // Listen before launching PowerShell. A cold host on a Windows runner can spend
            // longer starting up than the entire command exchange should take.
            using var timeout = new CancellationTokenSource();
            using var session = Process.GetCurrentProcess();
            string Pipe(string name) => $"SonicRoute.RuleCommand.{prefix}{name}.{session.SessionId}.{sid}";
            using var server = new NamedPipeServerStream(Pipe(chosen), PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var alternate = option == null ? new NamedPipeServerStream(Pipe("Lite"), PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous) : null;
            var connected = server.WaitForConnectionAsync(timeout.Token);
            var wrongPipe = alternate?.WaitForConnectionAsync(timeout.Token);
            var info = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", path })
                info.ArgumentList.Add(arg);
            if (option != null) info.ArgumentList.Add(option);
            info.ArgumentList.Add("fixture rule");
            using var process = Process.Start(info)!;
            var text = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            string label = "sr " + (option ?? "default");
            string phase = "PowerShell startup and pipe connection";
            try
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(45));
                var exited = process.WaitForExitAsync(timeout.Token);
                await Task.WhenAny(connected, wrongPipe ?? connected, exited);
                timeout.Token.ThrowIfCancellationRequested();
                if (wrongPipe?.IsCompletedSuccessfully == true)
                    throw new InvalidOperationException($"{label} connected to Lite instead of Full.");
                if (exited.IsCompleted && !connected.IsCompleted)
                    throw new InvalidOperationException($"{label} exited before connecting ({process.ExitCode}): {await error}");

                await connected;
                phase = "fixture request and response";
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                byte[] header = new byte[4];
                await server.ReadExactlyAsync(header, timeout.Token);
                byte[] expected = Encoding.UTF8.GetBytes("fixture rule");
                if (BitConverter.ToInt32(header) != expected.Length) throw new InvalidDataException("Wrong selector length");
                byte[] body = new byte[expected.Length];
                await server.ReadExactlyAsync(body, timeout.Token);
                if (!body.SequenceEqual(expected)) throw new InvalidDataException("Wrong command selector");
                byte[] reply = JsonSerializer.SerializeToUtf8Bytes(new { ExitCode = 0, RuleName = chosen });
                await server.WriteAsync(BitConverter.GetBytes(reply.Length), timeout.Token);
                await server.WriteAsync(reply, timeout.Token);

                phase = "PowerShell exit";
                await exited;
                string stdout = await text;
                File.WriteAllText(Path.Combine(output, "sr-" + (option ?? "default") + "-stdout.txt"), stdout);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"{label} exited with {process.ExitCode}: {await error}");
                using var response = JsonDocument.Parse(stdout);
                Check(response.RootElement.GetProperty("RuleName").GetString() == chosen && wrongPipe?.IsCompletedSuccessfully != true,
                    label + " routes to " + chosen + " using randomized local fixture pipes");
            }
            catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
            {
                throw new TimeoutException($"{label} timed out during {phase}.", ex);
            }
            finally
            {
                timeout.Cancel();
                if (!process.HasExited)
                {
                    process.Kill(true); // Only this check's own PowerShell child.
                    await process.WaitForExitAsync();
                }
            }
        }
    }
}
