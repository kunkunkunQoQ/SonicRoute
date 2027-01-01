using System.Globalization;
using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed record PluginMicMute(bool Muted, int Count, int MutedCount);
internal sealed record PluginRuleStepSummary(int Action, string? TargetApp, string? TargetDeviceId, int? Volume, bool? Muted, bool HasScript = false);
internal sealed record PluginRuleDetail(string Id, string Name, bool Enabled, int Trigger, string? TriggerApp, string? Hotkey,
    bool AutoRestore, bool ActiveRestore, PluginRuleStepSummary[] Steps);
internal sealed record PluginAutoRestoreEntry(string RuleId, string[] Fields);
internal sealed record PluginHotkeyInfo(string Id, string Configured, string Active, bool Conflict);
#if SONICROUTE_PHONE
internal sealed record PluginBluetoothDevice(string Key, string Name, string State, bool Available, bool AutoReconnect);
internal sealed record PluginBluetoothStatus(bool Supported, bool Enabled, bool DiscoveryFailed, PluginBluetoothDevice[] Devices);
internal sealed record PluginAirPlayStatus(bool Enabled, string Stage, string? Name, string? Sender, string? SenderId,
    bool Mirroring, bool MirrorAudioUnavailable, bool Topmost, bool Fullscreen, string? Title, string? Artist,
    string? AudioCodec, int? AudioSampleRate, int? AudioBits, string? VideoCodec);
internal sealed record PluginWindowsLinkPeer(string Id, string Name, string Route, bool Connected, bool Paused);
internal sealed record PluginWindowsLinkStatus(bool Enabled, bool Listening, string Name, bool RelayConfigured, string RelayHealth,
    bool FileSharingEnabled, PluginWindowsLinkPeer[] Peers);
internal sealed record PluginPhoneOutput(string Id, string Name);
#endif

internal sealed partial class PluginHost
{
    private AudioAppInfo? ResolveTargetApp(string selector)
    {
        if (string.IsNullOrWhiteSpace(selector)) return null;
        if (AudioGroup.IsTarget(selector))
            return _audio.Groups.Target(selector) is { } grp ? AudioGroups.Node(grp) : null;
        if (selector.StartsWith("app:", StringComparison.Ordinal) && uint.TryParse(selector.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out uint apid) && apid > 0)
            return _audio.Apps(false).FirstOrDefault(a => !a.IsExternal && a.ProcessId == apid) ?? new AudioAppInfo { ProcessId = apid };
        if (uint.TryParse(selector, NumberStyles.None, CultureInfo.InvariantCulture, out uint pid) && pid > 0)
            return _audio.Apps(false).FirstOrDefault(a => !a.IsExternal && a.ProcessId == pid) ?? new AudioAppInfo { ProcessId = pid };
        return _audio.Apps(false).FirstOrDefault(a =>
            string.Equals(PluginCapture.Target(a), selector, StringComparison.Ordinal) ||
            string.Equals(a.ExternalSourceId, selector, StringComparison.Ordinal) ||
            string.Equals(a.Identity, selector, StringComparison.Ordinal));
    }

    private static bool ContainsExecutableAction(AutoRule target, IReadOnlyList<AutoRule> all)
    {
        var byId = all.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<AutoRule>();
        queue.Enqueue(target);
        visited.Add(target.Id);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            foreach (var step in cur.CloneSteps())
            {
                if (step.Action is AutoRuleAction.RunPowerShell or AutoRuleAction.LaunchProgram) return true;
                if (step.Action == AutoRuleAction.ExecuteRule && !string.IsNullOrWhiteSpace(step.TargetRuleId) &&
                    visited.Add(step.TargetRuleId) && byId.TryGetValue(step.TargetRuleId, out var child))
                    queue.Enqueue(child);
            }
        }
        return false;
    }

    private async Task<string?> TryExtendedControlAsync(PluginFrame msg, bool json, CancellationToken token)
    {
        var args = msg.Args!;
        switch (msg.Verb)
        {
            case "rules":
                return await HandleRulesAsync(args, json, token).ConfigureAwait(false);
            case "mirror-status":
                return await HandleMirrorStatusAsync(args).ConfigureAwait(false);
            case "mirror-gain":
                return HandleMirrorGain(args);
            case "volume-links":
                return await HandleVolumeLinksAsync(args, json).ConfigureAwait(false);
            case "mic-mute":
                return HandleMicMute(args, json);
            case "auto-restore":
                return await HandleAutoRestoreAsync(args, json).ConfigureAwait(false);
            case "diagnostics":
                return JsonSerializer.Serialize(AudioDiagnostics.Snapshot(), PluginJson.Default.DiagnosticsSnapshot);
            case "hotkeys":
                return await HandleHotkeysAsync().ConfigureAwait(false);
#if SONICROUTE_PHONE
            case "bluetooth":
                return await HandleBluetoothAsync(args, json).ConfigureAwait(false);
            case "airplay":
                return await HandleAirPlayAsync(args, json).ConfigureAwait(false);
            case "windows-link":
                return await HandleWindowsLinkAsync(args, json).ConfigureAwait(false);
            case "phone":
                return HandlePhone(args, json);
#endif
            default:
                return null;
        }
    }

    private async Task<string> HandleRulesAsync(string[] args, bool json, CancellationToken token)
    {
        var rules = AutoRuleStore.ReadSnapshot().Rules ?? [];
        var activeRestore = AutoRuleRestoreManager.ActiveRuleIds().ToHashSet(StringComparer.Ordinal);
        if (args.Length == 0)
            return JsonSerializer.Serialize(rules.Select(r => new PluginRule(r.Id, r.Name, r.Enabled,
                (int)r.Trigger, r.CloneSteps().Count, r.AutoRestoreOnEnd, activeRestore.Contains(r.Id))).ToArray(),
                PluginJson.Default.PluginRuleArray);
        if (args is ["get", var selector])
        {
            var rule = RuleCommandLine.SelectRule(selector.Trim(), rules, out _);
            if (rule == null) return "error: unavailable";
            var steps = rule.CloneSteps().Select(s => new PluginRuleStepSummary(
                (int)s.Action, s.TargetApp, s.TargetDeviceId, s.Volume, s.Muted,
                HasScript: s.Action == AutoRuleAction.RunPowerShell && s.ProgramPaths.Count > 0)).ToArray();
            return JsonSerializer.Serialize(new PluginRuleDetail(rule.Id, rule.Name, rule.Enabled,
                (int)rule.Trigger, rule.TriggerApp, rule.Hotkey, rule.AutoRestoreOnEnd, activeRestore.Contains(rule.Id), steps),
                PluginJson.Default.PluginRuleDetail);
        }
        if (args is ["history"] or ["history", _])
        {
            int limit = 20;
            if (args.Length == 2 && (!int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 50))
                return "error: invalid_limit";
            var store = AutoRuleService.GetHistoryStore();
            if (store == null) return "[]";
            var recent = await store.ReadRecentAsync(token).ConfigureAwait(false);
            return JsonSerializer.Serialize(recent.Take(limit).ToArray(), PluginJson.Default.ExecutionHistoryEntryArray);
        }
        if (args is ["enable" or "disable", var target])
        {
            bool enable = args[0] == "enable";
            var all = AutoRuleStore.LoadAll();
            var rule = RuleCommandLine.SelectRule(target.Trim(), all, out _);
            if (rule == null) return "error: unavailable";
            if (enable && !rule.Enabled && ContainsExecutableAction(rule, all))
                return "error: denied_executable_rule";
            if (rule.Enabled != enable)
            {
                var updated = rule.Clone();
                updated.Enabled = enable;
                AutoRuleStore.Save(updated);
                Shell?.TryPost(() => Shell.ViewSettingsChanged());
            }
            return json ? JsonSerializer.Serialize(new PluginWrite("rules." + args[0], rule.Id), PluginJson.Default.PluginWrite) : "ok";
        }
        return "error: invalid_arguments";
    }

    private async Task<string> HandleMirrorStatusAsync(string[] args)
    {
        if (args.Length != 1) return "error: invalid_arguments";
        string raw = args[0];
        int pid = 0;
        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out int directPid) && directPid > 0)
            pid = directPid;
        else if (raw.StartsWith("app:", StringComparison.OrdinalIgnoreCase) && int.TryParse(raw.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out int appPid) && appPid > 0)
            pid = appPid;
        else if (raw.StartsWith("windows:", StringComparison.OrdinalIgnoreCase) && int.TryParse(raw.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out int winPid) && winPid > 0)
            pid = winPid;
        else if (ResolveTargetApp(raw) is { IsExternal: false, ProcessId: > 0 } app)
            pid = (int)app.ProcessId;
        if (pid <= 0) return "error: unavailable";
        var reply = await _audio.ExecuteAsync(new("mirror-status", [pid.ToString(CultureInfo.InvariantCulture)])).ConfigureAwait(false);
        return reply.Text;
    }

    private string HandleMirrorGain(string[] args)
    {
        var app = ResolveTargetApp(args[0]);
        if (app == null || string.IsNullOrWhiteSpace(args[1])) return "error: unavailable";
        string sink = args[1];
        if (args.Length == 2)
        {
            var current = _audio.GetMirrorGain(app, sink);
            return JsonSerializer.Serialize(current, PluginJson.Default.MirrorGainState);
        }
        int? level = null;
        bool? muted = null;
        bool toggle = false;
        if (args.Length == 3 && args[2].Equals("toggle", StringComparison.OrdinalIgnoreCase))
            toggle = true;
        else if (args.Length == 4 && args[2] == "level" && int.TryParse(args[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int lv) && lv is >= 0 and <= 100)
            level = lv;
        else if (args.Length == 4 && args[2] == "mute" && bool.TryParse(args[3], out bool m))
            muted = m;
        else if (args.Length == 4 && int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pct) && pct is >= 0 and <= 100 && bool.TryParse(args[3], out bool m2))
        {
            level = pct;
            muted = m2;
        }
        else return "error: invalid_arguments";

        var applied = _audio.SetMirrorGain(app, sink, level, muted, toggle);
        return JsonSerializer.Serialize(applied, PluginJson.Default.MirrorGainState);
    }

    private async Task<string> HandleVolumeLinksAsync(string[] args, bool json)
    {
        var config = Config;
        if (args.Length == 0 || args is ["list"])
        {
            Dictionary<string, string[]>? snapshot = null;
            await OnUiAsync(() =>
            {
                snapshot = config.PlaybackVolumeLinks?.ToDictionary(k => k.Key, v => v.Value.ToArray(), StringComparer.OrdinalIgnoreCase)
                    ?? new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            }).ConfigureAwait(false);
            return JsonSerializer.Serialize(snapshot ?? new(StringComparer.OrdinalIgnoreCase), PluginJson.Default.DictionaryStringStringArray);
        }
        if (args is ["clear", var clearScope])
        {
            if (string.IsNullOrWhiteSpace(clearScope)) return "error: invalid_scope";
            bool saved = true;
            await OnUiAsync(() =>
            {
                if (config.PlaybackVolumeLinks != null && config.PlaybackVolumeLinks.Remove(clearScope))
                {
                    if (config.PlaybackVolumeLinks.Count == 0) config.PlaybackVolumeLinks = null;
                    saved = ConfigService.TryCommit(config);
                    if (saved) Shell?.ViewSettingsChanged();
                }
            }).ConfigureAwait(false);
            if (!saved) return "error: save_failed";
            return json ? JsonSerializer.Serialize(new PluginWrite("volume-links.clear", clearScope), PluginJson.Default.PluginWrite) : "ok";
        }
        if (args is ["set", var scope, .. var outputs] && outputs.Length is >= 2 and <= 32)
        {
            if (string.IsNullOrWhiteSpace(scope) || scope.Length > 512) return "error: invalid_scope";
            var clean = outputs.Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => o.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (clean.Length < 2) return "error: invalid_outputs";
            bool saved = true;
            await OnUiAsync(() =>
            {
                config.PlaybackVolumeLinks ??= new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
                config.PlaybackVolumeLinks[scope] = clean;
                saved = ConfigService.TryCommit(config);
                if (saved) Shell?.ViewSettingsChanged();
            }).ConfigureAwait(false);
            if (!saved) return "error: save_failed";
            return json ? JsonSerializer.Serialize(new PluginWrite("volume-links.set", scope), PluginJson.Default.PluginWrite) : "ok";
        }
        return "error: invalid_arguments";
    }

    internal static PluginMicMute ReadMicMute(Endpoint[] mics, Func<string, bool> read)
    {
        int muted = mics.Count(d => read(d.Id));
        return new(mics.Length > 0 && muted == mics.Length, mics.Length, muted);
    }

    private string HandleMicMute(string[] args, bool json)
    {
        try
        {
            PluginMicMute state;
            if (args.Length == 0)
                state = ReadMicMute(ProductAudio.Microphones(), id => _audio.Volume(Flow.Capture, id).Muted);
            else
            {
                bool? target = args[0] switch { "true" => true, "false" => false, "toggle" => null, _ => throw new ArgumentException() };
                bool muted = _audio.GlobalMicMute(target, out int count);
                state = new(muted, count, muted ? count : 0);
            }
            return json ? JsonSerializer.Serialize(state, PluginJson.Default.PluginMicMute) : state.Muted ? "true" : "false";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            ExceptionDiagnostics.RecordRateLimited("Plugins.MicMute", ex);
            return args.Length == 0 ? "error: mic_state_unavailable" : "error: mic_write_unverified";
        }
    }

    private async Task<string> HandleAutoRestoreAsync(string[] args, bool json)
    {
        if (args.Length == 0 || args is ["list"])
        {
            var entries = AutoRuleRestoreManager.ActiveSnapshot().Select(x => new PluginAutoRestoreEntry(x.RuleId, x.Fields)).ToArray();
            return JsonSerializer.Serialize(entries, PluginJson.Default.PluginAutoRestoreEntryArray);
        }
        if (args is ["release", var ruleId])
        {
            if (string.IsNullOrWhiteSpace(ruleId) || !AutoRuleRestoreManager.HasActiveRule(ruleId))
                return "error: unavailable";
            await AutoRuleRestoreManager.ReleaseRuleAsync(ruleId, Shell?.Automation).ConfigureAwait(false);
            return json ? JsonSerializer.Serialize(new PluginWrite("auto-restore.release", ruleId), PluginJson.Default.PluginWrite) : "ok";
        }
        return "error: invalid_arguments";
    }

    private async Task<string> HandleHotkeysAsync()
    {
        var list = new List<PluginHotkeyInfo>();
        await OnUiAsync(() =>
        {
            var config = Config;
            var statuses = Shell?.HotkeyStatuses ?? new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string action in HotkeyActions.All)
            {
                if (!config.ExperimentalMic && action is HotkeyActions.ActSwitchInput or HotkeyActions.ActSwitchAllInput) continue;
                string configured = config.Hotkeys.TryGetValue(action, out var v) ? v : HotkeyActions.Defaults.GetValueOrDefault(action, "");
                string active = statuses.GetValueOrDefault(action, "");
                bool conflict = !string.IsNullOrWhiteSpace(configured) && string.IsNullOrEmpty(active);
                list.Add(new(action, configured, active, conflict));
            }
            foreach (var rule in AutoRuleStore.ReadSnapshot().Rules ?? [])
            {
                if (!rule.Enabled || rule.Trigger != AutoRuleTrigger.Hotkey || string.IsNullOrWhiteSpace(rule.Hotkey)) continue;
                string key = AutoRuleService.HotkeyPrefix + rule.Id;
                string active = statuses.GetValueOrDefault(key, "");
                list.Add(new(key, rule.Hotkey, active, string.IsNullOrEmpty(active)));
            }
        }).ConfigureAwait(false);
        return JsonSerializer.Serialize(list.ToArray(), PluginJson.Default.PluginHotkeyInfoArray);
    }

#if SONICROUTE_PHONE
    private async Task<string> HandleBluetoothAsync(string[] args, bool json)
    {
        var bt = Shell?.Bluetooth;
        if (bt == null) return "error: unavailable";
        if (args.Length == 0 || args is ["status"])
        {
            var status = new PluginBluetoothStatus(BluetoothReceiver.IsSupported, bt.Enabled, bt.DiscoveryFailed,
                bt.Devices.Select(d => new PluginBluetoothDevice(d.Key, d.Name, d.State.ToString().ToLowerInvariant(), d.Available, d.AutoReconnect)).ToArray());
            return JsonSerializer.Serialize(status, PluginJson.Default.PluginBluetoothStatus);
        }
        switch (args)
        {
            case ["enable"]: bt.SetEnabled(true); break;
            case ["disable"]: bt.SetEnabled(false); break;
            case ["refresh"]: bt.RefreshDeviceList(); break;
            case ["connect", var key]: bt.Connect(key); break;
            case ["disconnect", var key]: await bt.DisconnectAsync(key).ConfigureAwait(false); break;
            case ["auto-reconnect", var key, var flag] when bool.TryParse(flag, out bool auto):
                if (!bt.SetAutoReconnect(key, auto)) return "error: unavailable";
                break;
            default: return "error: invalid_arguments";
        }
        return json ? JsonSerializer.Serialize(new PluginWrite("bluetooth." + args[0], "ok"), PluginJson.Default.PluginWrite) : "ok";
    }

    private async Task<string> HandleAirPlayAsync(string[] args, bool json)
    {
        if (Shell == null) return "error: unavailable";
        if (args.Length == 0 || args is ["status"])
        {
            PluginAirPlayStatus? info = null;
            await OnUiAsync(() =>
            {
                var ap = Shell.HasAirPlay ? Shell.AirPlay : null;
                var st = ap?.Status;
                bool enabled = ap?.Enabled ?? Shell.ExternalAudioSettings.AirPlayEnabled;
                info = new PluginAirPlayStatus(
                    enabled,
                    (st?.Stage ?? SonicRoute.AirPlay.AirPlayStage.Off).ToString().ToLowerInvariant(),
                    st?.Name, st?.Sender, st?.SenderId,
                    st?.Mirroring ?? false, st?.MirrorAudioUnavailable ?? false,
                    st?.Topmost ?? false, st?.Fullscreen ?? false,
                    st?.Metadata?.Title, st?.Metadata?.Artist,
                    st?.AudioCodec, st?.AudioSampleRate, st?.AudioBits, st?.VideoCodec);
            }).ConfigureAwait(false);
            return info == null ? "error: unavailable" : JsonSerializer.Serialize(info, PluginJson.Default.PluginAirPlayStatus);
        }
        Task? pending = null;
        string? err = null;
        await OnUiAsync(() =>
        {
            switch (args)
            {
                case ["enable"]: pending = Shell.AirPlay.SetReceivingAsync(Config, enabled: true); break;
                case ["disable"]: if (Shell.HasAirPlay) pending = Shell.AirPlay.SetReceivingAsync(Config, enabled: false); break;
                case ["disconnect"]: if (Shell.HasAirPlay) Shell.AirPlay.Disconnect(); break;
                default: err = "error: invalid_arguments"; break;
            }
        }).ConfigureAwait(false);
        if (err != null) return err;
        if (pending != null) await pending.ConfigureAwait(false);
        return json ? JsonSerializer.Serialize(new PluginWrite("airplay." + args[0], "ok"), PluginJson.Default.PluginWrite) : "ok";
    }

    private async Task<string> HandleWindowsLinkAsync(string[] args, bool json)
    {
        var wl = Shell?.Windows;
        if (wl == null) return "error: unavailable";
        if (args.Length == 0 || args is ["status"])
        {
            // Never expose RelayEndpoint, RelayToken, RelayCertFingerprint, SharedFolders, or pairing codes.
            var info = new PluginWindowsLinkStatus(
                wl.Enabled, wl.Listening, wl.Name, wl.RelayConfigured, wl.RelayHealth.ToString().ToLowerInvariant(),
                wl.FileSharingEnabled,
                wl.Devices.Select(d => new PluginWindowsLinkPeer(d.Id, d.Name, d.Route.ToString().ToLowerInvariant(), d.Connected, d.Paused)).ToArray());
            return JsonSerializer.Serialize(info, PluginJson.Default.PluginWindowsLinkStatus);
        }
        switch (args)
        {
            case ["enable"]: await wl.SetEnabledAsync(true).ConfigureAwait(false); break;
            case ["disable"]: await wl.SetEnabledAsync(false).ConfigureAwait(false); break;
            case ["connect", var id]: await wl.ConnectAsync(id).ConfigureAwait(false); break;
            case ["disconnect", var id]: await wl.DisconnectAsync(id).ConfigureAwait(false); break;
            default: return "error: invalid_arguments";
        }
        return json ? JsonSerializer.Serialize(new PluginWrite("windows-link." + args[0], "ok"), PluginJson.Default.PluginWrite) : "ok";
    }

    private string HandlePhone(string[] args, bool json)
    {
        var bridge = _audio.ExternalAudio;
        if (bridge == null) return "error: unavailable";
        if (args is ["outputs"])
        {
            var list = bridge.GetPhoneOutputs(includeCurrent: true).Select(e => new PluginPhoneOutput(e.Id, e.Name)).ToArray();
            return JsonSerializer.Serialize(list, PluginJson.Default.PluginPhoneOutputArray);
        }
        if (args is ["stop-all"])
        {
            int stopped = bridge.StopAllPcToPhone(restorePreviousEndpoint: true);
            return json
                ? JsonSerializer.Serialize(new PluginWrite("phone.stop-all", "ok", stopped), PluginJson.Default.PluginWrite)
                : stopped.ToString(CultureInfo.InvariantCulture);
        }
        return "error: invalid_arguments";
    }
#endif
}
