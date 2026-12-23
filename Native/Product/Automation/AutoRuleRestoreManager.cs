using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SonicRoute.Core;
using SonicRoute.Core.Compat;
using SonicRoute.Core.Interop;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal static class AutoRuleConditionEvaluator
{
    internal static bool EvaluateTimeWindow(string? startText, string? endText, TimeSpan localTime)
    {
        if (!TryParseTime(startText, out var start) || !TryParseTime(endText, out var end))
            return false;
        var current = new TimeSpan(localTime.Hours, localTime.Minutes, 0);
        if (start <= end)
            return current >= start && current <= end;
        // Overnight window (e.g. 22:00 -> 07:00)
        return current >= start || current <= end;
    }

    internal static bool TryParseTime(string? text, out TimeSpan result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        int colon = trimmed.IndexOf(':');
        if (colon <= 0 || colon >= trimmed.Length - 1) return false;
        if (!int.TryParse(trimmed.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out int h) ||
            !int.TryParse(trimmed.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int m))
            return false;
        if (h is < 0 or > 23 || m is < 0 or > 59) return false;
        result = new TimeSpan(h, m, 0);
        return true;
    }

    internal static bool EvaluateAll(
        IReadOnlyList<AutoRuleCondition>? conditions,
        Func<string, bool> isDeviceOnline,
        Func<string, bool> isProcessRunning,
        TimeSpan? localTimeOverride = null)
    {
        if (conditions == null || conditions.Count == 0) return true;
        TimeSpan? cachedNow = localTimeOverride;
        foreach (var cond in conditions)
        {
            if (cond == null) continue;
            switch (cond.Kind)
            {
                case AutoRuleConditionKind.Plugin:
#if SONICROUTE_PLUGINS
                    if (!PluginHost.Condition(cond.Target)) return false;
                    break;
#else
                    return false;
#endif
                case AutoRuleConditionKind.TimeWindow:
                    cachedNow ??= DateTime.Now.TimeOfDay;
                    if (!EvaluateTimeWindow(cond.StartTime, cond.EndTime, cachedNow.Value))
                        return false;
                    break;
                case AutoRuleConditionKind.DeviceOnline:
                    if (string.IsNullOrWhiteSpace(cond.Target) || !isDeviceOnline(cond.Target.Trim()))
                        return false;
                    break;
                case AutoRuleConditionKind.ProcessRunning:
                    if (string.IsNullOrWhiteSpace(cond.Target) || !isProcessRunning(cond.Target.Trim()))
                        return false;
                    break;
                default:
                    return false;
            }
        }
        return true;
    }
}

internal sealed class RestoreFieldValue
{
    public string Kind { get; set; } = "";
    public string Target { get; set; } = "";
    public string? StringValue { get; set; }
    public int? IntValue { get; set; }
    public bool? BoolValue { get; set; }

    public RestoreFieldValue Clone() => new()
    {
        Kind = Kind,
        Target = Target,
        StringValue = StringValue,
        IntValue = IntValue,
        BoolValue = BoolValue
    };
}

internal sealed class RestoreJournalEntry
{
    public string FieldKey { get; set; } = "";
    public RestoreFieldValue Baseline { get; set; } = new();
}

internal sealed class RestoreJournalDocument
{
    public int Version { get; set; } = 1;
    public int OwnerPid { get; set; }
    public long OwnerStartUtcTicks { get; set; }
    public List<RestoreJournalEntry> Entries { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(RestoreJournalDocument))]
[JsonSerializable(typeof(RestoreJournalEntry))]
[JsonSerializable(typeof(RestoreFieldValue))]
internal partial class AutoRestoreJson : JsonSerializerContext { }

/// <summary>
/// Reference-counted rollback stack for overlapping Auto-Restore rules.
/// - Releasing the top-most owner restores its saved baseline immediately.
/// - Releasing a non-top owner transfers its saved baseline upward to the entry
///   directly above it so the active top rule is not clobbered, and the original
///   pre-rule baseline is still restored once the final rule ends.
/// </summary>
internal sealed class RuleRestoreStack
{
    private sealed class Frame(string ruleId, RestoreFieldValue baseline)
    {
        public string RuleId { get; } = ruleId;
        public RestoreFieldValue Baseline { get; set; } = baseline;
    }

    private readonly Dictionary<string, List<Frame>> _stacks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _ruleFields = new(StringComparer.Ordinal);

    internal bool HasActiveRule(string ruleId) => _ruleFields.ContainsKey(ruleId);
    internal bool IsEmpty => _stacks.Count == 0;
    internal string[] ActiveRuleIds() => _ruleFields.Keys.ToArray();
    internal string[] FieldsFor(string ruleId) => _ruleFields.TryGetValue(ruleId, out var set) ? set.ToArray() : [];

    internal void Capture(string ruleId, string fieldKey, RestoreFieldValue baseline)
    {
        if (string.IsNullOrWhiteSpace(ruleId) || string.IsNullOrWhiteSpace(fieldKey)) return;
        if (!_ruleFields.TryGetValue(ruleId, out var owned))
            _ruleFields[ruleId] = owned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Idempotent within the same active rule hold: preserve its first captured pre-rule baseline.
        if (!owned.Add(fieldKey)) return;

        if (!_stacks.TryGetValue(fieldKey, out var list))
            _stacks[fieldKey] = list = new List<Frame>(2);
        list.Add(new Frame(ruleId, baseline.Clone()));
    }

    internal List<(string FieldKey, RestoreFieldValue Value)> ReleaseRule(string ruleId)
    {
        var toRestore = new List<(string FieldKey, RestoreFieldValue Value)>();
        if (!_ruleFields.Remove(ruleId, out var owned)) return toRestore;

        foreach (string fieldKey in owned)
        {
            if (!_stacks.TryGetValue(fieldKey, out var list) || list.Count == 0) continue;
            int idx = list.FindIndex(f => string.Equals(f.RuleId, ruleId, StringComparison.Ordinal));
            if (idx < 0) continue;

            var removed = list[idx];
            bool wasTop = idx == list.Count - 1;
            list.RemoveAt(idx);

            if (wasTop)
            {
                toRestore.Add((fieldKey, removed.Baseline.Clone()));
            }
            else
            {
                // Transfer earlier baseline upward so when the overriding rule ends,
                // it restores the true original pre-rule value.
                list[idx].Baseline = removed.Baseline;
            }

            if (list.Count == 0) _stacks.Remove(fieldKey);
        }
        return toRestore;
    }

    /// <summary>Exports the bottom-most (original pre-rule) baseline for every active field.</summary>
    internal List<RestoreJournalEntry> ExportOriginalBaselines()
    {
        var entries = new List<RestoreJournalEntry>(_stacks.Count);
        foreach (var pair in _stacks)
        {
            if (pair.Value.Count == 0) continue;
            entries.Add(new RestoreJournalEntry
            {
                FieldKey = pair.Key,
                Baseline = pair.Value[0].Baseline.Clone()
            });
        }
        return entries;
    }

    internal List<(string FieldKey, RestoreFieldValue Value)> ReleaseAll()
    {
        var entries = ExportOriginalBaselines();
        _stacks.Clear();
        _ruleFields.Clear();
        return entries.Select(e => (e.FieldKey, e.Baseline)).ToList();
    }
}

internal static class AutoRuleRestoreManager
{
    private static readonly object Gate = new();
    private static readonly RuleRestoreStack Stack = new();
    private static readonly Dictionary<string, (AutoRuleTrigger Trigger, string TriggerApp)> ActiveTriggers = new(StringComparer.Ordinal);
    private static long _currentStartUtcTicks;

    private static string JournalPath => Path.Combine(
        AutoRuleStore.RulesDir,
        $"auto-restore-journal.{AppRuntimeIdentity.Current.CommandEdition}.json");

    internal static bool HasActiveRule(string ruleId)
    {
        lock (Gate) return Stack.HasActiveRule(ruleId);
    }

    internal static string[] ActiveRuleIds()
    {
        lock (Gate) return Stack.ActiveRuleIds();
    }

    internal static (string RuleId, string[] Fields)[] ActiveSnapshot()
    {
        lock (Gate)
        {
            return Stack.ActiveRuleIds().Select(id => (id, Stack.FieldsFor(id))).ToArray();
        }
    }

    internal static void RegisterActiveRule(AutoRule rule)
    {
        lock (Gate)
            ActiveTriggers[rule.Id] = (rule.Trigger, rule.TriggerApp ?? "");
    }

    internal static List<string> FindActiveRulesToReleaseForAppExit(string exitedProcessName, Func<string?, string, bool> matchApp)
    {
        var ids = new List<string>();
        lock (Gate)
        {
            foreach (var pair in ActiveTriggers)
            {
                if (pair.Value.Trigger == AutoRuleTrigger.AppStart &&
                    matchApp(pair.Value.TriggerApp, exitedProcessName))
                    ids.Add(pair.Key);
            }
        }
        return ids;
    }

    internal static List<string> FindActiveRulesToReleaseForExternalDisconnect(
        string processName,
        string? preferenceKey,
        string? sourceId,
        Func<string?, string, bool> matchApp)
    {
        var ids = new List<string>();
        lock (Gate)
        {
            foreach (var pair in ActiveTriggers)
            {
                if (pair.Value.Trigger == AutoRuleTrigger.ExternalAudioConnected &&
                    ExternalAudioSelectors.Matches(pair.Value.TriggerApp, processName, preferenceKey, sourceId))
                {
                    ids.Add(pair.Key);
                }
                else if (pair.Value.Trigger == AutoRuleTrigger.AppStart &&
                    (matchApp(pair.Value.TriggerApp, processName) ||
                     (ExternalAudioSelectors.IsExternalSelector(pair.Value.TriggerApp) &&
                      ExternalAudioSelectors.Matches(pair.Value.TriggerApp, processName, preferenceKey, sourceId))))
                {
                    ids.Add(pair.Key);
                }
            }
        }
        return ids;
    }

    internal static List<string> FindActiveRulesToReleaseForForegroundSwitch(string? currentForegroundName, Func<string?, string, bool> matchApp)
    {
        var ids = new List<string>();
        lock (Gate)
        {
            foreach (var pair in ActiveTriggers)
            {
                if (pair.Value.Trigger != AutoRuleTrigger.AppSwitch) continue;
                if (string.IsNullOrWhiteSpace(currentForegroundName) ||
                    !matchApp(pair.Value.TriggerApp, currentForegroundName))
                    ids.Add(pair.Key);
            }
        }
        return ids;
    }

    internal static List<string> FindActiveRulesRemovedOrDisabled(IReadOnlyList<AutoRule> currentActiveRules)
    {
        var validIds = new HashSet<string>(
            currentActiveRules.Where(r => r.Enabled && r.AutoRestoreOnEnd).Select(r => r.Id),
            StringComparer.Ordinal);
        var stale = new List<string>();
        lock (Gate)
        {
            foreach (string id in ActiveTriggers.Keys)
                if (!validIds.Contains(id)) stale.Add(id);
        }
        return stale;
    }

    internal static void CaptureBeforeStep(string ruleId, AutoRuleStep step, ProductAudio audio)
    {
        try
        {
            var captured = TryReadBaseline(step, audio);
            if (captured == null) return;
            List<RestoreJournalEntry> snapshot;
            lock (Gate)
            {
                Stack.Capture(ruleId, captured.Value.FieldKey, captured.Value.Value);
                snapshot = Stack.ExportOriginalBaselines();
            }
            PersistJournal(snapshot);
        }
        catch (Exception ex)
        {
            ExceptionDiagnostics.RecordRateLimited("AutoRestore.CaptureBaseline", ex);
        }
    }

    internal static async Task ReleaseRuleAsync(string ruleId, ProductAutomation? product)
    {
        List<(string FieldKey, RestoreFieldValue Value)> toRestore;
        List<RestoreJournalEntry> remaining;
        lock (Gate)
        {
            ActiveTriggers.Remove(ruleId);
            toRestore = Stack.ReleaseRule(ruleId);
            remaining = Stack.ExportOriginalBaselines();
        }
        PersistJournal(remaining);
        if (toRestore.Count == 0 || product == null) return;
        await ApplyRestoreListAsync(toRestore, product).ConfigureAwait(false);
    }

    internal static async Task RestoreAllOnShutdownAsync(ProductAutomation? product)
    {
        List<(string FieldKey, RestoreFieldValue Value)> toRestore;
        lock (Gate)
        {
            ActiveTriggers.Clear();
            toRestore = Stack.ReleaseAll();
        }
        DeleteJournal();
        if (toRestore.Count == 0 || product == null) return;
        try { await ApplyRestoreListAsync(toRestore, product).ConfigureAwait(false); }
        catch (Exception ex) { ExceptionDiagnostics.RecordRateLimited("AutoRestore.ShutdownRestore", ex); }
    }

    /// <summary>
    /// Cleans up and safely restores audio baselines left behind by an abnormal process exit.
    /// </summary>
    internal static async Task RecoverResidueAsync(ProductAutomation product)
    {
        string path = JournalPath;
        if (!File.Exists(path)) return;
        RestoreJournalDocument? doc = null;
        try
        {
            string raw = File.ReadAllText(path, Encoding.UTF8);
            doc = JsonSerializer.Deserialize(raw, AutoRestoreJson.Default.RestoreJournalDocument);
        }
        catch (Exception ex)
        {
            ExceptionDiagnostics.RecordRateLimited("AutoRestore.ReadResidue", ex);
            DeleteJournal();
            return;
        }

        if (doc == null || doc.Entries == null || doc.Entries.Count == 0)
        {
            DeleteJournal();
            return;
        }

        // Only restore if the previous owner is definitely gone (never interfere with a live process).
        if (doc.OwnerPid > 0 && doc.OwnerPid != Environment.ProcessId && IsSameProcessAlive(doc.OwnerPid, doc.OwnerStartUtcTicks))
            return;

        DeleteJournal();
        AutoRuleScheduler.Log($"检测到上次异常退出残留的自动恢复快照（{doc.Entries.Count} 项），正在恢复原状态。");
        var list = doc.Entries
            .Where(e => e != null && !string.IsNullOrWhiteSpace(e.FieldKey) && e.Baseline != null)
            .Select(e => (e.FieldKey, e.Baseline))
            .ToList();
        if (list.Count > 0)
            await ApplyRestoreListAsync(list, product).ConfigureAwait(false);
    }

    private static bool IsSameProcessAlive(int pid, long expectedStartUtcTicks)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited) return false;
            return expectedStartUtcTicks == 0 || Math.Abs(proc.StartTime.ToUniversalTime().Ticks - expectedStartUtcTicks) < TimeSpan.TicksPerSecond * 2;
        }
        catch { return false; }
    }

    private static (string FieldKey, RestoreFieldValue Value)? TryReadBaseline(AutoRuleStep step, ProductAudio audio)
    {
        switch (step.Action)
        {
            case AutoRuleAction.SetSystemOutput:
            {
                string current = ProductAudio.DefaultId(Flow.Render);
                return ("sys:out", new RestoreFieldValue { Kind = "sys:out", StringValue = current });
            }
            case AutoRuleAction.SetSystemInput:
            {
                string current = ProductAudio.DefaultId(Flow.Capture);
                return ("sys:in", new RestoreFieldValue { Kind = "sys:in", StringValue = current });
            }
            case AutoRuleAction.SetSystemVolume:
            case AutoRuleAction.AdjustSystemVolume:
            {
                var st = audio.Volume(Flow.Render, null, 0);
                if (st.Count <= 0) return null;
                return ("sys:vol", new RestoreFieldValue { Kind = "sys:vol", IntValue = st.Percent });
            }
            case AutoRuleAction.SetSystemMute:
            case AutoRuleAction.ToggleSystemMute:
            {
                var st = audio.Volume(Flow.Render, null, 0);
                if (st.Count <= 0) return null;
                return ("sys:mute", new RestoreFieldValue { Kind = "sys:mute", BoolValue = st.Muted });
            }
            case AutoRuleAction.SetGlobalMicMute:
            case AutoRuleAction.ToggleGlobalMicMute:
            {
                var mics = ProductAudio.Devices(Flow.Capture);
                if (mics.Length == 0) return null;
                bool allMuted = mics.All(d => audio.Volume(Flow.Capture, d.Id).Muted);
                return ("sys:mic_mute", new RestoreFieldValue { Kind = "sys:mic_mute", BoolValue = allMuted });
            }
            case AutoRuleAction.SetPlaybackDeviceVolume:
            case AutoRuleAction.AdjustPlaybackDeviceVolume:
            {
                if (string.IsNullOrWhiteSpace(step.TargetDeviceId)) return null;
                var st = audio.Volume(Flow.Render, step.TargetDeviceId, 0);
                if (st.Count <= 0) return null;
                string key = "dev:vol:" + step.TargetDeviceId;
                return (key, new RestoreFieldValue { Kind = "dev:vol", Target = step.TargetDeviceId, IntValue = st.Percent });
            }
            case AutoRuleAction.SetPlaybackDeviceMute:
            case AutoRuleAction.TogglePlaybackDeviceMute:
            {
                if (string.IsNullOrWhiteSpace(step.TargetDeviceId)) return null;
                var st = audio.Volume(Flow.Render, step.TargetDeviceId, 0);
                if (st.Count <= 0) return null;
                string key = "dev:mute:" + step.TargetDeviceId;
                return (key, new RestoreFieldValue { Kind = "dev:mute", Target = step.TargetDeviceId, BoolValue = st.Muted });
            }
            case AutoRuleAction.SetMicrophoneMute:
            case AutoRuleAction.ToggleMicrophoneMute:
            {
                if (string.IsNullOrWhiteSpace(step.TargetDeviceId)) return null;
                var st = audio.Volume(Flow.Capture, step.TargetDeviceId, 0);
                if (st.Count <= 0) return null;
                string key = "mic:mute:" + step.TargetDeviceId;
                return (key, new RestoreFieldValue { Kind = "mic:mute", Target = step.TargetDeviceId, BoolValue = st.Muted });
            }
            case AutoRuleAction.SetDefaultInputVolume:
            case AutoRuleAction.AdjustDefaultInputVolume:
            {
                var st = audio.Volume(Flow.Capture, null, 0);
                if (st.Count <= 0) return null;
                return ("def_in:vol", new RestoreFieldValue { Kind = "def_in:vol", IntValue = st.Percent });
            }
            case AutoRuleAction.SetDefaultInputMute:
            case AutoRuleAction.ToggleDefaultInputMute:
            {
                var st = audio.Volume(Flow.Capture, null, 0);
                if (st.Count <= 0) return null;
                return ("def_in:mute", new RestoreFieldValue { Kind = "def_in:mute", BoolValue = st.Muted });
            }
            case AutoRuleAction.SetAppVolume:
            case AutoRuleAction.AdjustAppVolume:
            case AutoRuleAction.SetAppMute:
            case AutoRuleAction.ToggleAppMute:
            case AutoRuleAction.SetAppOutput:
            case AutoRuleAction.SetAppInput:
            {
                if (string.IsNullOrWhiteSpace(step.TargetApp) || AudioGroup.IsTarget(step.TargetApp)) return null;
                var app = FindAppByName(audio, step.TargetApp);
                if (app == null) return null;
                string targetKey = step.TargetApp.Trim();
                if (step.Action is AutoRuleAction.SetAppVolume or AutoRuleAction.AdjustAppVolume)
                {
                    var st = audio.Volume(app);
                    if (st.Count <= 0) return null;
                    return ("app:vol:" + targetKey, new RestoreFieldValue { Kind = "app:vol", Target = targetKey, IntValue = st.Percent });
                }
                if (step.Action is AutoRuleAction.SetAppMute or AutoRuleAction.ToggleAppMute)
                {
                    var st = audio.Volume(app);
                    if (st.Count <= 0) return null;
                    return ("app:mute:" + targetKey, new RestoreFieldValue { Kind = "app:mute", Target = targetKey, BoolValue = st.Muted });
                }
                Flow flow = step.Action == AutoRuleAction.SetAppInput ? Flow.Capture : Flow.Render;
                string? current = audio.ReadRoute(app, flow);
                string def = flow == Flow.Capture ? AudioService.SystemDefaultInputDeviceId : AudioService.SystemDefaultDeviceId;
                string kind = flow == Flow.Capture ? "app:in" : "app:out";
                return (kind + ":" + targetKey, new RestoreFieldValue { Kind = kind, Target = targetKey, StringValue = string.IsNullOrWhiteSpace(current) ? def : current });
            }
            default:
                return null;
        }
    }

    private static AudioAppInfo? FindAppByName(ProductAudio audio, string name)
    {
        var apps = audio.Apps();
#if SONICROUTE_PHONE
        if (ExternalAudioSelectors.IsExternalSelector(name))
        {
            var ext = apps.FirstOrDefault(a => a.IsExternal && a.HasActiveSession && !a.IsExternalOffline &&
                ExternalAudioSelectors.Matches(name, a.ProcessName, a.ExternalPreferenceKey, a.ExternalSourceId));
            if (ext != null) return ext;
        }
#endif
        string clean = Path.GetFileName(name.Trim());
        if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) clean = clean[..^4];
        bool Matches(string? v) => string.Equals(v, clean, StringComparison.OrdinalIgnoreCase) || string.Equals(v, name, StringComparison.OrdinalIgnoreCase);
        return apps.FirstOrDefault(a => Matches(a.ProcessName)) ?? apps.FirstOrDefault(a => Matches(a.Label));
    }

    private static async Task ApplyRestoreListAsync(List<(string FieldKey, RestoreFieldValue Value)> items, ProductAutomation product)
    {
        foreach (var (_, item) in items)
        {
            try
            {
                var step = ToRestoreStep(item);
                if (step != null)
                    await product.ExecuteStepAsync(step, detail: null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ExceptionDiagnostics.RecordRateLimited("AutoRestore.Apply", ex);
            }
        }
    }

    private static AutoRuleStep? ToRestoreStep(RestoreFieldValue item) => item.Kind switch
    {
        "sys:out" when !string.IsNullOrWhiteSpace(item.StringValue) =>
            new AutoRuleStep { Action = AutoRuleAction.SetSystemOutput, TargetDeviceId = item.StringValue! },
        "sys:in" when !string.IsNullOrWhiteSpace(item.StringValue) =>
            new AutoRuleStep { Action = AutoRuleAction.SetSystemInput, TargetDeviceId = item.StringValue! },
        "sys:vol" when item.IntValue.HasValue =>
            new AutoRuleStep { Action = AutoRuleAction.SetSystemVolume, Volume = Math.Clamp(item.IntValue.Value, 0, 100) },
        "sys:mute" when item.BoolValue.HasValue =>
            new AutoRuleStep { Action = AutoRuleAction.SetSystemMute, Muted = item.BoolValue.Value },
        "sys:mic_mute" when item.BoolValue.HasValue =>
            new AutoRuleStep { Action = AutoRuleAction.SetGlobalMicMute, Muted = item.BoolValue.Value },
        "dev:vol" when !string.IsNullOrWhiteSpace(item.Target) && item.IntValue.HasValue =>
            new AutoRuleStep { Action = AutoRuleAction.SetPlaybackDeviceVolume, TargetDeviceId = item.Target, Volume = Math.Clamp(item.IntValue.Value, 0, 100) },
        "dev:mute" when !string.IsNullOrWhiteSpace(item.Target) && item.BoolValue.HasValue =>
            new AutoRuleStep { Action = AutoRuleAction.SetPlaybackDeviceMute, TargetDeviceId = item.Target, Muted = item.BoolValue.Value },
        "mic:mute" when !string.IsNullOrWhiteSpace(item.Target) && item.BoolValue.HasValue =>
            new AutoRuleStep { Action = AutoRuleAction.SetMicrophoneMute, TargetDeviceId = item.Target, Muted = item.BoolValue.Value },
        "def_in:vol" when item.IntValue.HasValue =>
            new AutoRuleStep { Action = AutoRuleAction.SetDefaultInputVolume, Volume = Math.Clamp(item.IntValue.Value, 0, 100) },
        "def_in:mute" when item.BoolValue.HasValue =>
            new AutoRuleStep { Action = AutoRuleAction.SetDefaultInputMute, Muted = item.BoolValue.Value },
        "app:vol" when !string.IsNullOrWhiteSpace(item.Target) && item.IntValue.HasValue =>
            new AutoRuleStep { Action = AutoRuleAction.SetAppVolume, TargetApp = item.Target, Volume = Math.Clamp(item.IntValue.Value, 0, 100) },
        "app:mute" when !string.IsNullOrWhiteSpace(item.Target) && item.BoolValue.HasValue =>
            new AutoRuleStep { Action = AutoRuleAction.SetAppMute, TargetApp = item.Target, Muted = item.BoolValue.Value },
        "app:out" when !string.IsNullOrWhiteSpace(item.Target) && !string.IsNullOrWhiteSpace(item.StringValue) =>
            new AutoRuleStep { Action = AutoRuleAction.SetAppOutput, TargetApp = item.Target, TargetDeviceId = item.StringValue! },
        "app:in" when !string.IsNullOrWhiteSpace(item.Target) && !string.IsNullOrWhiteSpace(item.StringValue) =>
            new AutoRuleStep { Action = AutoRuleAction.SetAppInput, TargetApp = item.Target, TargetDeviceId = item.StringValue! },
        _ => null
    };

    private static void PersistJournal(List<RestoreJournalEntry> entries)
    {
        try
        {
            if (entries.Count == 0)
            {
                DeleteJournal();
                return;
            }
            if (_currentStartUtcTicks == 0)
            {
                try { using var p = Process.GetCurrentProcess(); _currentStartUtcTicks = p.StartTime.ToUniversalTime().Ticks; }
                catch { _currentStartUtcTicks = DateTime.UtcNow.Ticks; }
            }
            var doc = new RestoreJournalDocument
            {
                Version = 1,
                OwnerPid = Environment.ProcessId,
                OwnerStartUtcTicks = _currentStartUtcTicks,
                Entries = entries
            };
            Directory.CreateDirectory(AutoRuleStore.RulesDir);
            string json = JsonSerializer.Serialize(doc, AutoRestoreJson.Default.RestoreJournalDocument);
            AutoRuleStore.WriteTextAtomically(JournalPath, json);
        }
        catch (Exception ex)
        {
            ExceptionDiagnostics.RecordRateLimited("AutoRestore.PersistJournal", ex);
        }
    }

    private static void DeleteJournal()
    {
        try
        {
            string path = JournalPath;
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            ExceptionDiagnostics.RecordRateLimited("AutoRestore.DeleteJournal", ex);
        }
    }
}
