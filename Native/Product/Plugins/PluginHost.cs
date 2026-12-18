using System.Text.Json;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed partial class ApplicationHost
{
    internal bool PluginSafeMode { get; init; }
    private static string PluginPath => Path.Combine(AppDataRoot.DirectoryPath, "Plugins", BuildIdentity.Edition);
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

internal sealed record PluginImport(int Imported, string[] Failures);

internal sealed class PluginHost : IDisposable
{
    internal static volatile PluginHost? Current;
    internal readonly PluginFiles Files;
    internal readonly ApplicationHost? Shell;
    internal readonly bool SafeMode;
    private readonly ProductAudio _audio;
    private readonly Func<string, Task<ControlReply>> _control;
    private readonly SemaphoreSlim _manage = new(1);
    private readonly object _graph = new();
    internal volatile PluginSlot[] Slots = [];
    internal volatile PluginSource[] Sources = [];
    internal volatile PluginDsp[] Effects = [];
    private volatile bool _closed;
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

    internal const int MaxImport = 64;

    internal async Task<PluginImport> ImportAsync(params string[] paths)
    {
        if (paths.Length > MaxImport)
            throw new InvalidDataException(string.Format(L10n.T("Plugin.ImportLimit"), MaxImport));
        var failures = new List<string>();
        var added = new List<PluginSlot>();
        await ManageAsync(() =>
        {
            foreach (string path in paths)
            {
                if (_closed) break;
                try
                {
                    var manifest = Files.Import(path);
                    added.Add(new PluginSlot(this, manifest.Id));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
                    or JsonException or ArgumentException or NotSupportedException)
                {
                    var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                    string reason = e is JsonException ? L10n.T("Plugin.Invalid") : e.Message;
                    failures.Add($"{name}  ·  {reason[..Math.Min(240, reason.Length)]}");
                }
            }
            if (added.Count > 0) Slots = [.. Slots, .. added];
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        return new(added.Count, failures.ToArray());
    }

    internal Task RemoveAsync(PluginSlot slot) => ManageAsync(async () =>
    {
        if (!Slots.Contains(slot)) return;
        await slot.SetAsync(false).ConfigureAwait(false);
        Files.RemovePackage(slot.Manifest.Id);
        Slots = Slots.Where(s => s != slot).ToArray();
    });

    internal async Task<string> ControlAsync(PluginFrame msg)
    {
        if (_closed || msg.Verb is not ("devices" or "apps" or "current" or "default" or "default-set" or "mute"
            or "volume" or "route" or "outputs-get" or "outputs-set" or "cycle-output")) return "error: denied";
        var request = new ControlRequest(msg.Verb, msg.Args!);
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
        foreach (var (slot, node) in host.Nodes("automation_action"))
            if (slot.Address(node) == step.TargetApp && slot.Session is { } session)
                return await session.ActionAsync(node, step.TargetDeviceId, token).ConfigureAwait(false);
        return false;
    }

    internal void RefreshEffects() => Effects = Slots.Select(s => s.Dsp).OfType<PluginDsp>().ToArray();

    internal static bool IsSink(string? id) => id?.StartsWith("plugin:", StringComparison.Ordinal) == true;
    internal static bool Available(string id) => Current?.Nodes("audio_sink").Any(n => n.Slot.Address(n.Node) == id) == true;
    internal static bool IsSource(AudioAppInfo? app) => app?.ExternalSourceId?.StartsWith("plugin:", StringComparison.Ordinal) == true;
    internal static PluginSource? Find(AudioAppInfo app) => Current?.Sources.FirstOrDefault(s => s.Id == app.ExternalSourceId);

    internal Endpoint[] Outputs(Endpoint[] windows)
    {
        if (!Slots.Any(s => s.Online && s.Levels.Count != 0)) return windows;
        return [.. windows, .. Nodes("audio_sink").Select(n => new Endpoint(n.Slot.Address(n.Node), n.Node.Label))];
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
        Current = null;
        Changed();
        _manage.Wait();
        try { Task.WhenAll(Slots.Select(s => s.SetAsync(false, shutdown: true))).GetAwaiter().GetResult(); }
        catch (Exception e) { ExceptionDiagnostics.Record("Plugins.Stop", e); }
        finally { _manage.Release(); }
    }
}
