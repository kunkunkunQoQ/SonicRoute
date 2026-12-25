using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed partial class ApplicationHost
{
    internal bool PluginSafeMode { get; init; }
    internal static string PluginPath => Path.Combine(AppDataRoot.DirectoryPath, "Plugins", BuildIdentity.Edition);
    internal PluginHost Plugins => PluginHost.Current ?? new PluginHost(PluginPath, _audio, ExecuteControlAsync, this, PluginSafeMode);
    private void StartPlugins()
    {
        if (PluginSafeMode) return;
        try
        {
            string directory = Path.Combine(PluginPath, "enabled");
            if (!Directory.Exists(directory)) return;
            PluginFiles.Safe(directory);
            if (Directory.EnumerateFiles(directory).Any()) _ = Plugins.RestoreAsync();
        }
        catch (Exception e) { ExceptionDiagnostics.Record("Plugins.Start", e); }
    }
}

internal sealed record PluginImport(int Imported, string[] Failures, PluginSlot[] Consent);

internal sealed partial class PluginHost : IDisposable
{
    internal static volatile PluginHost? Current;
    internal readonly PluginFiles Files;
    internal readonly ApplicationHost? Shell;
    internal readonly bool SafeMode;
    private readonly ProductAudio _audio;
    internal ProductAudio Audio => _audio;
    internal AppConfig Config => Shell?.Config ?? _audio.Config;
    internal string CurrentTheme => Ui.UiThemePalette.IsDarkTheme(Config.ThemeMode) ? "dark" : "light";
    internal string CurrentAccent => Ui.UiThemePalette.Resolve(Config).Accent.ToHexRgb();
    private readonly Func<string, Task<ControlReply>> _control;
    private readonly SemaphoreSlim _manage = new(1);
    private readonly object _graph = new();
    internal volatile PluginSlot[] Slots = [];
    internal volatile PluginSource[] Sources = [];
    internal volatile PluginDsp[] Effects = [];
    private volatile bool _closed;
    private readonly CancellationTokenSource _closing = new();
    internal Task OnUiAsync(Action action)
    {
        if (_closed) return Task.CompletedTask;
        if (Shell == null) { action(); return Task.CompletedTask; }
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Shell.TryPost(() =>
        {
            try { if (!_closed) action(); done.TrySetResult(); }
            catch (Exception e) { done.TrySetException(e); }
        })) throw new IOException(L10n.T("Plugin.ImportBusy"));
        return done.Task.WaitAsync(_closing.Token);
    }
    private bool _loaded;
    internal volatile string Error = "";

    internal PluginHost(string path, ProductAudio audio, Func<string, Task<ControlReply>> control, ApplicationHost? shell = null, bool safeMode = false)
    {
        SafeMode = safeMode;
        Shell = shell;
        Files = new(path);
        _audio = audio;
        _control = control;
        Current = this;
    }

    internal Task ManageAsync(Func<Task> work) => Task.Run(async () =>
    {
        await _manage.WaitAsync().ConfigureAwait(false);
        try { if (!_closed) await work().ConfigureAwait(false); }
        finally { _manage.Release(); }
    });

    internal Task RestoreAsync(bool browse = false) => ManageAsync(async () =>
    {
        if (_loaded || SafeMode && !browse) return;
        try
        {
            Files.CleanStaleImports();
            PluginFiles.Safe(Files.Packages);
            if (!Directory.Exists(Files.Packages)) return;
            foreach (string dir in browse ? Directory.EnumerateDirectories(Files.Packages) : Directory.EnumerateFiles(Files.Enabled).OrderBy(File.GetLastWriteTimeUtc).ToArray())
            {
                string id = Path.GetFileName(dir);
                try
                {
                    if (!PluginManifest.Identifier(id) || Slots.Any(s => s.Manifest.Id == id)) continue;
                    if (!browse && Files.Load(id).Approval == null) continue;
                    var slot = new PluginSlot(this, id);
                    Slots = [.. Slots, slot];
                    if (!SafeMode && slot.Enabled) await slot.SetAsync(true).ConfigureAwait(false);
                }
                catch (Exception e) { Error = id + " " + e.Message; }
            }
            _loaded = browse;
        }
        catch (Exception e) { Error = e.Message; }
    });

    internal Task RemoveAsync(PluginSlot slot, bool deleteData = false) => ManageAsync(async () =>
    {
        if (!Slots.Contains(slot)) return;
        await slot.SetAsync(false).ConfigureAwait(false);
        Files.RemovePackage(slot.Manifest.Id);
        if (deleteData) Files.RemoveData(slot.Manifest.Id);
        Slots = Slots.Where(s => s != slot).ToArray();
    });

    internal Task ClearDataAsync(PluginSlot slot) => ManageAsync(() =>
    {
        if (!Slots.Contains(slot)) return Task.CompletedTask;
        if (slot.Enabled || slot.Online) throw new IOException(L10n.T("Plugin.ImportBusy"));
        Files.ClearPrivateData(slot.Manifest.Id);
        return Task.CompletedTask;
    });

    internal static bool Allowed(PluginManifest manifest, PluginFrame msg)
    {
        if (msg.Args is not { Length: <= 256 } args || args.Contains(null)) return false;
        string? permission = msg.Verb switch
        {
            "status" or "devices" or "apps" or "current" or "default" or "outputs-get" => "control.read",
            "diagnostics" or "hotkeys" when args.Length == 0 => "control.read",
            "mirror-status" when args.Length == 1 => "control.read",
            "rules" when args is [] or ["get", _] or ["history"] or ["history", _] => "control.read",
            "rules" when args is ["enable" or "disable", _] => "control.write",
            "auto-restore" when args is [] or ["list"] => "control.read",
            "auto-restore" when args is ["release", _] => "control.write",
            "mic-mute" when args.Length == 0 => "control.read",
            "mic-mute" when args is ["true" or "false" or "toggle"] => "control.write",
            "mirror-gain" when args.Length == 2 => "control.read",
            "mirror-gain" when args.Length == 4 || args is [_, _, "toggle"] => "control.write",
            "volume-links" when args is [] or ["list"] => "control.read",
            "volume-links" when args is ["clear", _] or ["set", _, _, _, ..] => "control.write",
            "route" or "volume" when args.Length == 2 => "control.read",
            "group" when args is ["list"] or ["status", _] => "control.read",
            "group" when args is ["outputs", _, _, ..] or ["level" or "mute" or "rename" or "add" or "remove" or "input", _, _]
                or ["mirror", _, _, _, _] or ["create" or "delete", _] => "control.write",
            "default-set" or "mute" or "volume" or "route" or "outputs-set" or "cycle-output" or "run-rule" => "control.write",
#if SONICROUTE_PHONE
            "bluetooth" when args is [] or ["status"] => "control.read",
            "bluetooth" when args is ["enable" or "disable" or "refresh"] or ["connect" or "disconnect", _] or ["auto-reconnect", _, "true" or "false"] => "control.write",
            "airplay" when args is [] or ["status"] => "control.read",
            "airplay" when args is ["enable" or "disable" or "disconnect"] => "control.write",
            "windows-link" when args is [] or ["status"] => "control.read",
            "windows-link" when args is ["enable" or "disable"] or ["connect" or "disconnect", _] => "control.write",
            "phone" when args is ["outputs"] => "control.read",
            "phone" when args is ["stop-all"] => "control.write",
#endif
            _ => null
        };
        return permission != null && manifest.Grants.Contains(permission);
    }

    internal async Task<string> ControlAsync(PluginManifest manifest, PluginFrame msg, CancellationToken token = default)
    {
        if (_closed || !Allowed(manifest, msg)) return "error: denied";
        token.ThrowIfCancellationRequested();
        bool json = msg.Format == "json";
        if (msg.Format is not (null or "text" or "json")) return "error: invalid_format";
        if (await TryExtendedControlAsync(msg, json, token).ConfigureAwait(false) is { } extended) return extended;
        if (msg.Verb == "status" && msg.Args is [])
            return JsonSerializer.Serialize(new PluginStatus(BuildIdentity.ProductVersion, BuildIdentity.Edition,
                L10n.CurrentLanguage, ProductAudio.DefaultEndpoint(Flow.Render)?.Id, ProductAudio.DefaultEndpoint(Flow.Capture)?.Id,
                Slots.Where(s => s.Online).Select(s => s.Manifest.Id).ToArray(), CurrentTheme, CurrentAccent), PluginJson.Default.PluginStatus);
        if (msg.Verb == "group") return (await _audio.Groups.ControlAsync(msg.Args!, json).ConfigureAwait(false)).Text;
        if (msg.Verb == "apps" && msg.Args is { Length: <= 1 } args)
        {
            int offset = 0;
            if (args.Length != 0 && (!int.TryParse(args[0], System.Globalization.CultureInfo.InvariantCulture, out offset) || offset < 0))
                return "error: invalid_offset";
            var apps = _audio.Apps().Skip(offset);
            var config = Config;
            var volumes = json ? _audio.SnapshotSessionVolumes() : null;
            var titles = json ? SnapshotWindowTitles() : null;
            return json ? JsonSerializer.Serialize(apps.Select(a => DescribeApp(a, config, volumes, titles)).ToArray(), PluginJson.Default.PluginAppArray) :
                JsonSerializer.Serialize(apps.Select(a => new AppSession(a.ProcessId, a.ProcessName, AppDisplayName.Get(a, config), a.HasActiveSession)).ToArray(),
                    AudioJson.Default.AppSessionArray);
        }
        if (msg.Verb == "run-rule")
        {
            if (msg.Args is not [var selector] || RuleCommandLine.SelectRule(selector.Trim(),
                AutoRuleStore.ReadSnapshot().Rules ?? [], out _) is not { Enabled: true } rule) return "error: unavailable";
            var result = await AutoRuleService.ExecutePluginAsync(rule, token).ConfigureAwait(false);
            return result.Busy ? "error: busy" : result.Canceled ? "error: canceled" :
                result.Failed > 0 || result.Succeeded == 0 ? "error: failed" : json ?
                    JsonSerializer.Serialize(new PluginWrite("run-rule", rule.Id, result.Succeeded), PluginJson.Default.PluginWrite) : "ok";
        }
        var request = new ControlRequest(msg.Verb!, msg.Args!);
        return (await _control(JsonSerializer.Serialize(request, HostJson.Default.ControlRequest)).ConfigureAwait(false)).Text;
    }

    internal static string Option(string id, string? value) => string.IsNullOrEmpty(value) ? id : id + ":" + value;
    internal IEnumerable<(PluginSlot Slot, PluginNode Node)> Nodes(string kind)
    {
        foreach (var slot in Slots)
            if (slot.Session?.Online == true)
                foreach (var node in slot.Manifest.Nodes)
                    if (node.Kind == kind) yield return (slot, node);
    }

    internal static async Task<bool> InvokeAsync(AutoRuleStep step, CancellationToken token)
    {
        if (Current is not { } host) return false;
        if (PluginRun.Current.Value is { } context) context.Reason = null;
        if (step.TargetApp?.Contains("/@page/", StringComparison.Ordinal) == true)
            return host.Shell != null && await host.Shell.OpenPluginPageAsync(step.TargetApp, token).ConfigureAwait(false);
        foreach (var (slot, node) in host.Nodes("automation_action"))
            if (slot.Address(node) == step.TargetApp && slot.Session is { } session)
                {
                    var run = PluginRun.Current.Value;
                    var result = await session.CallAsync(node, step.TargetDeviceId, token, step.PluginParameters, run?.Payload).ConfigureAwait(false);
                    if (run != null)
                    {
                        run.Reason = result.Ok ? null : result.Text?[..Math.Min(result.Text.Length, 512)];
                        if (result.Payload != null) run.Payload = result.Payload;
                    }
                    return result.Ok;
                }
        return false;
    }

    internal IEnumerable<PluginSlot> OrderedEffects() => Slots.Where(s => s.Dsp != null)
        .OrderBy(s => s.State.DspOrder).ThenBy(s => s.Manifest.Id, StringComparer.Ordinal);

    internal void RefreshEffects()
    {
        lock (_graph) Effects = OrderedEffects().Where(s => s.Online).SelectMany(s => s.AllEffects()).OrderBy(d => d.Order).ToArray();
    }

    internal static void ReleaseDspStream(long stream)
    {
        if (Current?.Effects is not { Length: > 0 } effects) return;
        foreach (var effect in effects) effect.ReleaseStream(stream);
    }

    internal static bool IsSink(string? id) => id?.StartsWith("plugin:", StringComparison.Ordinal) == true;
    internal static bool Available(string id) => Current?.Nodes("audio_sink").Any(n => !n.Node.Internal && n.Slot.Address(n.Node) == id) == true;
    internal static bool IsSource(AudioAppInfo? app) => app?.ExternalSourceId?.StartsWith("plugin:", StringComparison.Ordinal) == true;
    internal static PluginSource? Find(AudioAppInfo app) => Current?.Sources.FirstOrDefault(s => s.Id == app.ExternalSourceId);

    internal Endpoint[] Outputs(Endpoint[] windows)
    {
        if (!Slots.Any(s => s.Online && s.Levels.Count != 0)) return windows;
        return [.. windows, .. Nodes("audio_sink").Where(n => !n.Node.Internal).Select(n => new Endpoint(n.Slot.Address(n.Node), n.Node.Label))];
    }

    internal void Changed()
    {
        lock (_graph)
        {
            var previous = Sources;
            var next = new List<PluginSource>();
            if (!_closed)
                foreach (var (slot, node) in Nodes("audio_source"))
                {
                    if (slot.Session is not { Online: true } session) continue;
                    var existing = previous.FirstOrDefault(s => s.Session == session && s.Id == slot.Address(node));
                    try { next.Add(existing ?? new PluginSource(slot, node, session)); }
                    catch (Exception ex) { slot.Log = ex.Message; }
                }
            Sources = next.ToArray();
#if SONICROUTE_PHONE
            PluginExternal.Refresh();
#endif
            foreach (var old in previous.Except(next)) old.Dispose();
            if (_closed) return;
            foreach (var source in next)
                if (_audio.Groups?.OwnsPlayback("ext:" + source.Id) != true) source.Refresh();
        }
        _ = PruneAsync();
        async Task PruneAsync()
        {
            try
            {
                await LocalAppOutputMirrors.PrunePluginsAsync().ConfigureAwait(false);
                if (_closed) return;
                AppPlaybackRestore.RefreshDevices();
                _audio.Groups?.TopologyChanged();
                _audio.NotifyAudioChanged();
            }
            catch (Exception e) { ExceptionDiagnostics.Record("Plugins.Routes", e); }
        }
    }

    internal void ReleaseIfIdle()
    {
        if (!_manage.Wait(0)) return;
        try
        {
            if (Current != this || !SafeMode && Slots.Any(s => s.Enabled || s.Online)) return;
            _closed = true;
            Current = null;
        }
        finally { _manage.Release(); }
    }

    public void Dispose()
    {
        _closed = true;
        _closing.Cancel();
        Current = null;
        Changed();
        _manage.Wait();
        try { Task.WhenAll(Slots.Select(s => s.SetAsync(false, shutdown: true))).GetAwaiter().GetResult(); }
        catch (Exception e) { ExceptionDiagnostics.Record("Plugins.Stop", e); }
        finally { _manage.Release(); }
    }
}
