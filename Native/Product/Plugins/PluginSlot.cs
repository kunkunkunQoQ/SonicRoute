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
    internal volatile PluginSession? Session;
    internal volatile PluginUi? Declaration;
    internal TaskCompletionSource? Registered;
    internal volatile PluginDsp? Dsp;
    internal volatile string Log = "";
    internal bool Enabled => State.Approval != null;
    internal bool Online => Manifest.HasProcess ? Session?.Online == true : Dsp != null || Declaration?.Online == true;
    internal string Address(PluginNode node) => "plugin:" + Manifest.Id + "/" + node.Id;

    internal PluginSlot(PluginHost host, string id)
    {
        Host = host;
        Files = host.Files;
        DirectoryPath = Files.Package(id);
        _digest = Files.Digest(id);
        Manifest = PluginFiles.Read(DirectoryPath);
        PluginManifest.Check(Manifest.Id == id);
        State = Files.Load(id);
        PluginManifest.Check(State.Settings != null && State.Sources != null && State.Outputs != null);
        foreach (var node in Manifest.Nodes.Where(n => n.Kind == "audio_sink"))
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
        if (Session is { Online: true } session && !session.Send(new("configure", Settings: Settings(), Data: Files.Data(Manifest.Id))))
            throw new IOException("Plugin busy");
        return Dsp != null;
    }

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
    internal async Task SetAsync(bool enable, bool shutdown = false, long order = 0)
    {
        if (enable && Host.SafeMode) throw new InvalidOperationException(L10n.T("Plugin.SafeMode"));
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
        if (Dsp is { } prior)
        {
            Dsp = null;
            Host.RefreshEffects();
            prior.Dispose();
            if (shutdown && !prior.Bypassed && !State.Tripped) { State.Approval = _digest; Save(); }
        }
        if (shutdown) return;
        State.Tripped = false;
        State.LastError = null;
        State.Approval = null;
        Save();
        if (!enable) return;
        Verify();
        Files.Prepare(Manifest.Id);
        Log = "";
        Order = order != 0 ? order : Interlocked.Increment(ref _nextOrder);
        if (Manifest.HasDsp)
        {
            // Keep approval off disk while untrusted native code is loaded:
            // after a host crash this DLL cannot create a restart loop.
            Dsp = new(PluginFiles.Resolve(DirectoryPath, Manifest.DspEntry ?? Manifest.Entry), State);
            State.Approval = _digest;
            if (!Manifest.HasProcess) { Host.RefreshEffects(); return; }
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
                if (Manifest.Ui != null) return;
            }
            catch
            {
                State.Approval = null;
                if (Declaration is { } failed) { Declaration = null; await Host.OnUiAsync(failed.Detach).ConfigureAwait(false); }
                throw;
            }
        }
        string path = PluginFiles.Resolve(DirectoryPath, Manifest.Entry);
        _stop = new();
        _worker = SuperviseAsync(path, _stop.Token);
    }

    private async Task SuperviseAsync(string path, CancellationToken token)
    {
        int failures = 0;
        while (!token.IsCancellationRequested)
        {
            long start = Environment.TickCount64;
            try
            {
                Verify();
                Session = new(this);
                await Session.RunAsync(path, token).ConfigureAwait(false);
            }
            catch (Exception ex) { if (!token.IsCancellationRequested) State.LastError = ex.GetType().Name + " " + ex.Message; }
            finally { Session = null; Registered?.TrySetCanceled(); }
            if (token.IsCancellationRequested) return;
            if (Environment.TickCount64 - start >= 60000) failures = 0;
            if (++failures >= 3)
            {
                State.Approval = null;
                State.Tripped = true;
                if (Dsp is { } effect)
                {
                    Dsp = null;
                    Host.RefreshEffects();
                    effect.Dispose();
                }
                try { Save(); } catch (Exception ex) { ExceptionDiagnostics.Record("Plugins.Trip", ex); }
                return;
            }
            try { await Task.Delay(failures * 500, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task<string> TriggerAsync(PluginNode node, string? value, CancellationToken token)
    {
        string key = PluginHost.Option(Address(node), value);
        foreach (var rule in AutoRuleStore.ReadSnapshot().Rules ?? [])
        {
            token.ThrowIfCancellationRequested();
            if (rule.Enabled && rule.Trigger == AutoRuleTrigger.Plugin && rule.TriggerApp == key)
                await AutoRuleService.ExecutePluginAsync(rule, token).ConfigureAwait(false);
        }
        return "ok";
    }
}
