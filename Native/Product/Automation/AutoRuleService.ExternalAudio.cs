using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SonicRoute.Core.Models;
using SonicRoute.Native.Product;

namespace SonicRoute;

public static partial class AutoRuleService
{
    internal sealed record ExternalSourceSnapshot(string Key, string ProcessName, string? PreferenceKey, string? SourceId);

    private static volatile bool _externalWatching;
    private static Dictionary<string, ExternalSourceSnapshot> _externalSources = new(StringComparer.OrdinalIgnoreCase);
    private static int _externalNotification;

    private static Dictionary<string, ExternalSourceSnapshot> CaptureExternalSources()
    {
        var map = new Dictionary<string, ExternalSourceSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in Product?.ExternalApps() ?? [])
        {
            if (!app.HasActiveSession || app.IsExternalOffline) continue;
            string? key = !string.IsNullOrWhiteSpace(app.ExternalPreferenceKey)
                ? app.ExternalPreferenceKey
                : !string.IsNullOrWhiteSpace(app.ExternalSourceId)
                    ? app.ExternalSourceId
                    : app.ProcessName;
            if (string.IsNullOrWhiteSpace(key)) continue;
            map[key!] = new ExternalSourceSnapshot(
                key!,
                app.ProcessName ?? key!,
                app.ExternalPreferenceKey,
                app.ExternalSourceId);
        }
        return map;
    }

    private static void RefreshExternalWatcher(bool active)
    {
        if (_externalWatching == active) return;
        _externalWatching = active;
        if (active)
        {
            _externalSources = CaptureExternalSources();
        }
        else
        {
            _externalSources.Clear();
        }
    }

    internal static void ExternalSessionsChanged()
    {
        var dispatcher = Product;
        if (!_externalWatching || _shuttingDown || dispatcher == null
            || Interlocked.Exchange(ref _externalNotification, 1) != 0) return;
        if (!dispatcher.TryPost(ReadExternalChanges)) Interlocked.Exchange(ref _externalNotification, 0);
    }

    private static void ReadExternalChanges()
    {
        Interlocked.Exchange(ref _externalNotification, 0);
        if (!_externalWatching || _shuttingDown) return;
        var now = CaptureExternalSources();
        var previous = _externalSources;
        _externalSources = now;

        var added = new List<ExternalSourceSnapshot>();
        foreach (var pair in now)
            if (!previous.ContainsKey(pair.Key)) added.Add(pair.Value);

        var removed = new List<ExternalSourceSnapshot>();
        foreach (var pair in previous)
            if (!now.ContainsKey(pair.Key)) removed.Add(pair.Value);

        if (added.Count == 0 && removed.Count == 0) return;

        foreach (var gone in removed)
        {
            foreach (string restoreId in AutoRuleRestoreManager.FindActiveRulesToReleaseForExternalDisconnect(
                         gone.ProcessName, gone.PreferenceKey, gone.SourceId, MatchApp))
                _ = AutoRuleRestoreManager.ReleaseRuleAsync(restoreId, Product);
        }

        var rules = GetWatchRules();
        var requests = new List<WatchRequest>();
        foreach (var rule in rules)
        {
            bool trigger = rule.Trigger switch
            {
                AutoRuleTrigger.ExternalAudioConnected => added.Any(s =>
                    ExternalAudioSelectors.Matches(rule.TriggerApp, s.ProcessName, s.PreferenceKey, s.SourceId)),
                AutoRuleTrigger.ExternalAudioDisconnected => removed.Any(s =>
                    ExternalAudioSelectors.Matches(rule.TriggerApp, s.ProcessName, s.PreferenceKey, s.SourceId)),
                AutoRuleTrigger.AppStart => added.Any(s =>
                    MatchApp(rule.TriggerApp, s.ProcessName) ||
                    (IsExternalTrigger(rule.TriggerApp) &&
                     ExternalAudioSelectors.Matches(rule.TriggerApp, s.ProcessName, s.PreferenceKey, s.SourceId))),
                AutoRuleTrigger.AppExit => removed.Any(s =>
                    MatchApp(rule.TriggerApp, s.ProcessName) ||
                    (IsExternalTrigger(rule.TriggerApp) &&
                     ExternalAudioSelectors.Matches(rule.TriggerApp, s.ProcessName, s.PreferenceKey, s.SourceId))),
                _ => false
            };
            if (trigger) requests.Add(new WatchRequest { Rule = rule, Revision = _watchRulesRevision });
        }
        if (requests.Count > 0) QueueWatchRules(requests);
    }
}
