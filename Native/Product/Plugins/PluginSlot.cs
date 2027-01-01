using System.Diagnostics;
using SonicRoute.Core;
using SonicRoute.Core.Models;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginSlot
{
    internal readonly PluginHost Host;
    internal readonly PluginFiles Files;
    internal readonly PluginManifest Manifest;
    internal readonly PluginState State;
    internal readonly Dictionary<string, PluginLevel> Levels = [];
    internal readonly string DirectoryPath;
    private readonly string _digest;
    private CancellationTokenSource? _stop;
    private Task _worker = Task.CompletedTask;
    private static long _nextOrder;
    internal long Order { get; private set; }
    internal long NextOsd;
    internal int Restarts;
    internal volatile PluginSession? Session;
    internal volatile PluginUi? Declaration;
    internal TaskCompletionSource? Registered;
    internal volatile PluginDsp? Dsp;
    internal readonly PluginDiagnostics Journal = new();
    internal string Log { get => Journal.Latest; set => Journal.Add(value); }
    internal bool Enabled => State.Approval != null;
    internal bool Online => Manifest.HasProcess ? Session?.Online == true : Dsp != null || Declaration?.Online == true;
    internal string Address(PluginNode node) => "plugin:" + Manifest.Id + "/" + node.Id;

    internal PluginSlot(PluginHost host, string id, PluginState? restored = null)
    {
        Host = host;
        Files = host.Files;
        DirectoryPath = Files.Package(id);
        _digest = Files.Digest(id);
        Manifest = PluginFiles.Read(DirectoryPath);
        PluginManifest.Check(Manifest.Id == id);
        State = restored ?? Files.Load(id);
        PluginManifest.Check(State.Settings != null && State.Sources != null && State.Outputs != null);
        foreach (var node in Manifest.Nodes.Where(n => n.Kind == "audio_sink" && !n.Internal))
            Levels[Address(node)] = new(this, Address(node));
        var settings = State.Settings;
        foreach (var key in settings.Keys.ToArray())
            if (Manifest.SettingsSchema?.Any(f => f.Key == key && f.Accepts(settings[key])) != true) settings.Remove(key);
        foreach (var field in Manifest.SettingsSchema ?? []) settings.TryAdd(field.Key, field.Default);
        if (State.Approval != null && State.Approval != _digest) { State.Approval = null; Log = L10n.T("Plugin.Changed"); Save(); }
    }

    internal void Save() { lock (State) Files.Save(Manifest.Id, Dsp == null ? State : State with { Approval = null }); }
    internal Dictionary<string, string> Settings() { lock (State) return new(State.Settings); }

    internal void SetDspOrder(int order)
    {
        PluginManifest.Check(order is >= -999 and <= 999);
        int previous = State.DspOrder;
        if (previous == order) return;
        State.DspOrder = order;
        try { Save(); }
        catch { State.DspOrder = previous; throw; }
        Dsp?.Bind(State);
        Host.RefreshEffects();
    }

    internal void SetNavigation(string id, PluginNavPreference? preference)
    {
        PluginManifest.Check(Manifest.Permissions.Contains("ui.page") &&
            PluginManifest.Identifier(id) && preference?.Valid != false);
        lock (State)
        {
            var next = new Dictionary<string, PluginNavPreference>(State.Navigation ?? []);
            if (preference == null) next.Remove(id);
            else next[id] = preference;
            PluginManifest.Check(next.Count <= 128);
            Files.Save(Manifest.Id, State with { Navigation = next, Approval = Dsp == null ? State.Approval : null });
            State.Navigation = next;
        }
    }

    internal bool Configure(PluginField field, string value)
    {
        if (Dsp is { } dsp && dsp.Fields.FirstOrDefault(f => f.Key == field.Key) is { } parameter)
        {
            PluginManifest.Check(parameter.Accepts(value));
            lock (State)
            {
                var previous = State.Parameters;
                State.Parameters = new(previous ?? []) { [field.Key] = value };
                try { Save(); }
                catch { State.Parameters = previous; throw; }
                dsp.Publish(State.Parameters);
            }
            return false;
        }
        PluginManifest.Check(Manifest.SettingsSchema?.Any(f => f.Key == field.Key && f.Accepts(value)) == true);
        lock (State)
        {
            var previous = State.Settings[field.Key];
            State.Settings[field.Key] = value;
            try { Save(); }
            catch { State.Settings[field.Key] = previous; throw; }
        }
        if (Session is { Online: true } session && !session.Send(Configuration()))
            throw new IOException("Plugin busy");
        return Dsp != null;
    }

    internal PluginFrame Configuration() => new("configure", Settings: Settings(), Data: Files.Data(Manifest.Id),
        Edition: BuildIdentity.Edition, Version: BuildIdentity.ProductVersion, Language: L10n.CurrentLanguage,
        Theme: Host.CurrentTheme, Accent: Host.CurrentAccent);

    internal void Verify(string expected)
    {
        PluginManifest.Check(expected == _digest);
        Verify();
    }

    internal void Verify()
    {
        if (Files.Digest(Manifest.Id) != _digest) throw new IOException(L10n.T("Plugin.Changed"));
    }

    internal void InstallDriver()
    {
        if (Host.SafeMode || Manifest.DriverInstaller is not { } installer) throw new InvalidOperationException();
        Verify();
        string exe = PluginFiles.Resolve(DirectoryPath, installer);
        using var process = Process.Start(new ProcessStartInfo(exe)
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(exe)!
        });
    }

    // Called on the serialized management queue. Never hold a host lock while
    // waiting for a pipe reader, renderer or a native callback to drain.
    internal async Task SetAsync(bool enable, bool shutdown = false, long order = 0, bool restoring = false)
    {
        if (enable && Host.SafeMode) throw new InvalidOperationException(L10n.T("Plugin.SafeMode"));
        if (!Manifest.HasProcess && Online) PluginUi.Changed("plugin", "offline", Manifest.Id);
        StopWatching();
        if (Declaration is { } ui)
        {
            await Host.OnUiAsync(ui.Detach).ConfigureAwait(false);
            Declaration = null;
        }
        if (_stop != null)
        {
            _stop.Cancel();
            await _worker.ConfigureAwait(false);
            _stop.Dispose();
            _stop = null;
        }
        FlushView();
        if (Dsp is { } prior)
        {
            Dsp = null;
            Host.RefreshEffects();
            bool clean = ReleaseInstances();
            prior.Dispose();
            LogFault(prior, Manifest.Id);
            if (shutdown && clean && !prior.Bypassed && !State.Tripped) { State.Approval = _digest; Save(); }
        }
        if (shutdown) return;
        State.Tripped = false;
        State.LastError = null;
        State.Approval = null;
        Save();
        if (!enable) return;
        // A newly restored process already matched its approval on construction.
        // SuperviseAsync still hashes immediately before every child launch.
        if (!restoring || Manifest.Runtime != "process") Verify();
        Manifest.CheckCompatibility();
        var launch = Manifest.HasProcess ? PluginLaunch.For(PluginFiles.Resolve(DirectoryPath, Manifest.Entry), Manifest.Interpreter) : default;
        Files.Prepare(Manifest.Id);
        Journal.ClearLatest();
        Order = order != 0 ? order : Interlocked.Increment(ref _nextOrder);
        if (Manifest.HasDsp)
        {
            // Keep approval off disk while untrusted native code is loaded:
            // after a host crash this DLL cannot create a restart loop.
            if (!Manifest.Grants.Contains("audio.capture"))
            {
                lock (State)
                {
                    if (PluginDsp.IsCaptureTarget(State.Target)) State.Target = State.Edge = null;
                    State.Instances = State.Instances?.Where(i => !PluginDsp.IsCaptureTarget(i.Target)).ToArray();
                }
            }
            Dsp = new(PluginFiles.Resolve(DirectoryPath, Manifest.DspEntry ?? Manifest.Entry), State,
                packageDirectory: DirectoryPath, dataDirectory: Files.Data(Manifest.Id));
            try
            {
                Dsp.Automate(Automation);
                foreach (var effect in State.Instances ?? []) UpdateInstance(effect.Id, effect, false);
            }
            catch { ReleaseInstances(); Dsp.Dispose(); Dsp = null; throw; }
            State.Approval = _digest;
            if (!Manifest.HasProcess) { Watch(); Host.RefreshEffects(); PluginUi.Changed("plugin", "online", Manifest.Id); return; }
        }
        else
        {
            State.Approval = _digest;
            try
            {
                if (Manifest.Ui is { } declaration)
                {
                    Declaration = new(this, null);
                    await Host.OnUiAsync(() => Declaration.Attach(declaration)).ConfigureAwait(false);
                }
                Save();
                if (Manifest.Ui != null) { Watch(); PluginUi.Changed("plugin", "online", Manifest.Id); return; }
            }
            catch
            {
                State.Approval = null;
                if (Declaration is { } failed) { Declaration = null; await Host.OnUiAsync(failed.Detach).ConfigureAwait(false); }
                throw;
            }
        }
        _stop = new();
        _worker = SuperviseAsync(launch, _stop.Token);
        Watch();
    }

    private async Task SuperviseAsync(PluginLaunch launch, CancellationToken token)
    {
        int failures = 0;
        while (!token.IsCancellationRequested)
        {
            long start = Environment.TickCount64;
            try
            {
                Verify();
                Session = new(this);
                await Session.RunAsync(launch, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) return;
                lock (State) State.LastError = ex.GetType().Name + " " + ex.Message;
                Log = ex.ToString();
            }
            finally { Session = null; Registered?.TrySetCanceled(); }
            if (token.IsCancellationRequested) return;
            if (Environment.TickCount64 - start >= 60000) failures = 0;
            if (++failures >= 3)
            {
                // Hand off teardown onto the serialized management queue without blocking _worker
                // (SetAsync holds _manage while awaiting _worker, so awaiting ManageAsync here would deadlock).
                _ = Host.ManageAsync(() =>
                {
                    if (token.IsCancellationRequested || !Host.Slots.Contains(this)) return Task.CompletedTask;
                    lock (State)
                    {
                        State.Approval = null;
                        State.Tripped = true;
                    }
                    StopWatching();
                    if (Dsp is { } effect)
                    {
                        Dsp = null;
                        Host.RefreshEffects();
                        ReleaseInstances();
                        effect.Dispose();
                        LogFault(effect, Manifest.Id);
                    }
                    try { Save(); } catch (Exception ex) { ExceptionDiagnostics.Record("Plugins.Trip", ex); }
                    Host.Shell?.TryPost(() =>
                    {
                        Host.Shell.PublishOsd(Manifest.Title, L10n.T("Plugin.FusedNotice"), success: false);
                        Host.Shell.PluginViewsChanged();
                    });
                    return Task.CompletedTask;
                });
                return;
            }
            Interlocked.Increment(ref Restarts);
            try { await Task.Delay(failures * 500, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task<string> TriggerAsync(PluginNode node, string? value, CancellationToken token, System.Text.Json.JsonElement? payload = null, bool json = false)
    {
        string key = PluginHost.Option(Address(node), value);
        var run = PluginRun.Current.Value = new(payload);
        foreach (var rule in AutoRuleStore.ReadSnapshot().Rules ?? [])
        {
            token.ThrowIfCancellationRequested();
            if (rule.Enabled && rule.Trigger == AutoRuleTrigger.Plugin && rule.TriggerApp == key)
            {
                var outcome = await AutoRuleService.ExecutePluginAsync(rule, token).ConfigureAwait(false);
                if (json && (outcome.Busy || outcome.Canceled || outcome.Failed > 0))
                    return "error: " + (run.Reason ?? (outcome.Busy ? "busy" : outcome.Canceled ? "canceled" : "failed"));
            }
        }
        return json ? run.Payload?.GetRawText() ?? "null" : "ok";
    }
}
