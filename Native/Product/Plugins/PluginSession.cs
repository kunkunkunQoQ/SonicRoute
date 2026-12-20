using System.Collections.Concurrent;
using System.Threading.Channels;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginSession(PluginSlot slot)
{
    private readonly Channel<PluginFrame> _out = Channel.CreateBounded<PluginFrame>(64);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PluginFrame>> _pending = new();
    private readonly ConcurrentDictionary<string, PluginRing> _rings = new();
    private readonly int[] _active = new int[4];
    private volatile bool _online;
    internal bool Online => _online;
    internal bool Congested => _out.Reader.Count >= 32;
    internal long Drops => _rings.Values.Sum(r => r.Dropped);
    internal string Diagnostics()
    {
        var rings = _rings.Values;
        string text = $"{L10n.T("Plugin.Drops")}  {rings.Sum(r => r.Dropped)}";
        foreach (var stage in rings.GroupBy(r => r.Node))
        {
            var node = slot.Manifest.Nodes.First(n => n.Id == stage.Key);
            text += $"\n{node.Label}  ·  {L10n.T("Plugin.Queue")}  {stage.Max(r => r.QueuedMs):F2} ms  ·  " +
                $"{L10n.T("Plugin.Time")}  {stage.Max(r => r.TransferMs):F3} ms  ·  {L10n.T("Plugin.Drops")}  {stage.Sum(r => r.Dropped)}";
        }
        return text;
    }
    internal bool Send(PluginFrame message) => _out.Writer.TryWrite(message);

    internal PluginRing Open(string node, string stream)
    {
        var ring = new PluginRing { Node = node };
        if (_rings.TryAdd(stream, ring))
        {
            if (Send(new("open", Node: node, Stream: stream, Map: ring.Name, Signal: ring.Signal))) return ring;
            _rings.TryRemove(stream, out _);
        }
        ring.Dispose();
        throw new IOException("Plugin stream unavailable");
    }

    internal void Close(string stream)
    {
        if (!_rings.TryRemove(stream, out var ring)) return;
        Send(new("close", Stream: stream));
        ring.Dispose();
    }

    internal async Task<PluginFrame> CallAsync(PluginNode node, string value, CancellationToken token,
        Dictionary<string, string>? saved = null, System.Text.Json.JsonElement? payload = null, string? sender = null)
    {
        if (!Online || _pending.Count >= 64) return new("result", Text:"busy");
        Dictionary<string, string>? parameters = null;
        if (node.Parameters is { } fields)
        {
            parameters = node.Arguments(value, saved);
            if (fields.Any(f => !f.Accepts(parameters[f.Key]))) return new("result", Text:"invalid_arguments");
            value = parameters[fields[0].Key];
        }
        else if (!Valid(node, value)) return new("result", Text:"invalid_arguments");
        string id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<PluginFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        try
        {
            if (!Send(new("action", Id: id, Node: node.Id, Value: value, Parameters: parameters, Payload: payload, Verb: sender)))
                return new("result", Text: "busy");
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        }
        catch (TimeoutException) { return new("result", Text: "timeout"); }
        finally { _pending.TryRemove(id, out _); }
    }

    internal static bool Valid(PluginNode node, string? value) => node.Parameter?.Accepts(value) ?? string.IsNullOrEmpty(value);

    internal async Task RunAsync(string path, CancellationToken stop)
    {
        using var wire = new PluginWire(path, line => slot.Log = line);
        await wire.AuthenticateAsync(stop).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = lifetime.Token;
        lifetime.CancelAfter(5000);
        await wire.WriteAsync(slot.Configuration(), token).ConfigureAwait(false);
        var register = await wire.ReadAsync(token).ConfigureAwait(false);
        PluginManifest.Check(register.Type == "register" && register.Nodes != null &&
            (slot.Manifest.Nodes.Select(n => n.Id).Order().SequenceEqual(register.Nodes.Order()) ||
            slot.Manifest.HasDsp && slot.Manifest.Nodes.Where(n => n.Kind != "audio_dsp").Select(n => n.Id).Order().SequenceEqual(register.Nodes.Order())));
        lifetime.CancelAfter(15000);
        var writer = WriteAsync();
        PluginUi? ui = null;
        try
        {
            _online = true;
            PluginUi.Changed("plugin", "online", slot.Manifest.Id);
            if (slot.Manifest.HasDsp) slot.Host.RefreshEffects();
            slot.Registered?.TrySetResult();
            if (register.Verb == "host.describe") Describe(register);
            slot.Host.Changed();
            long window = Environment.TickCount64;
            int count = 0;
            while (true)
            {
                var msg = await wire.ReadAsync(token).ConfigureAwait(false);
                if (Environment.TickCount64 - window > 1000) { window = Environment.TickCount64; count = 0; }
                if (msg.Api != 1 || msg.Type is not ("canvas.draw_list" or "canvas.surface" or "ui.patch_state") && ++count > 128)
                    throw new InvalidDataException();
                switch (msg.Type)
                {
                    case "host.describe":
                        Describe(msg);
                        break;
                    case "heartbeat":
                        lifetime.CancelAfter(15000);
                        Send(new("pong"));
                        break;
                    case "log" when msg.Text is { Length: <= 512 }:
                        slot.Log = msg.Text;
                        break;
                    case "result" when msg.Id != null:
                        if (_pending.TryGetValue(msg.Id, out var reply)) reply.TrySetResult(msg);
                        break;
                    case "flow" when msg.Stream != null && msg.Value is "pause" or "resume":
                        if (_rings.TryGetValue(msg.Stream, out var ring)) ring.Paused = msg.Value == "pause";
                        break;
                    case "condition" or "choices":
                        UpdateNode(msg);
                        break;
                    case "peer.publish" or "peer.get" or "peer.send" or "peer.call":
                        Dispatch(msg, () => PeerAsync(msg, token));
                        break;
                    case "trigger" when slot.Manifest.Nodes.FirstOrDefault(n => n.Kind == "automation_trigger" && n.Id == msg.Node) is { } trigger
                        && Valid(trigger, msg.Value):
                        Dispatch(msg, () => slot.TriggerAsync(trigger, msg.Value, token, msg.Payload, msg.Format == "json"));
                        break;
                    case "trigger":
                        Send(new("reply", Id: msg.Id, Text: "error: invalid_trigger"));
                        break;
                    case "control":
                        Dispatch(msg, () => slot.Host.ControlAsync(slot.Manifest, msg, token));
                        break;
                    case "dsp.get" or "dsp.set" or "dsp.curve" or "dsp.targets" or "dsp.telemetry" or "dsp.automate" or "dsp.instances" or "dsp.remove":
                        Dispatch(msg, () => slot.Host.DspAsync(slot, this, msg, token));
                        break;
                    case "audio.tap" or "ui.scroll" or "ui.confirm" or "shell.open" or "ui.image_dirty" or "osd.show" or "ui.register_view" or "ui.set_view" or "ui.patch_state" or "ui.patch_nav" or "ui.remove_view" or "canvas.draw_list" or
                         "canvas.surface" or "theme.override" or "events.subscribe" or "hotkeys.register":
                        ui ??= new PluginUi(slot, this);
                        await ui.ReceiveAsync(msg, token).ConfigureAwait(false);
                        break;
                    case string extension when extension.StartsWith("window.", StringComparison.Ordinal):
                        Send(new("ui.error", Id: msg.Id, Text: "unsupported_extension"));
                        break;
                    default: throw new InvalidDataException("Unexpected plugin message");
                }
            }
        }
        finally
        {
            _online = false;
            PluginUi.Changed("plugin", "offline", slot.Manifest.Id);
            if (slot.Manifest.HasDsp) slot.Host.RefreshEffects();
            ui?.Disconnect();
            _out.Writer.TryComplete();
            lifetime.Cancel();
            foreach (var call in _pending.Values) call.TrySetResult(new("result", Text:"offline"));
            slot.Host.Changed();
            await writer.ConfigureAwait(false);
            if (stop.IsCancellationRequested)
            {
                using var timeout = new CancellationTokenSource(250);
                try { await wire.WriteAsync(new("shutdown"), timeout.Token).ConfigureAwait(false); wire.Job.Wait(500); }
                catch (Exception e) when (e is IOException or OperationCanceledException) { }
            }
        }

        void Describe(PluginFrame request)
        {
            PluginManifest.Check(request.Id == null || PluginManifest.Identifier(request.Id));
            try
            {
                var caps = PluginCapabilities.For(slot.Manifest, request.Ui);
                Send(new("host.capabilities", Id: request.Id, Ok: caps.Missing == null, Capabilities: caps));
            }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException or ArgumentException or FormatException)
            {
                Send(new("host.capabilities", Id: request.Id, Text: "invalid_versions"));
            }
        }

        async Task WriteAsync()
        {
            try
            {
                await foreach (var message in _out.Reader.ReadAllAsync(token).ConfigureAwait(false))
                    await wire.WriteAsync(message, token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or InvalidDataException) { lifetime.Cancel(); }
        }
    }

    // Reading must keep running while a triggered rule waits for its own action result.
    private void Dispatch(PluginFrame msg, Func<Task<string>> action)
    {
        int lane = msg.Type switch { "trigger" => 0, "control" => 1, "dsp.get" or "dsp.set" or "dsp.curve" or "dsp.targets" or "dsp.telemetry" or "dsp.automate" or "dsp.instances" or "dsp.remove" => 2, _ => 3 };
        if (Interlocked.Increment(ref _active[lane]) > (lane == 2 ? 1 : 4))
        {
            Interlocked.Decrement(ref _active[lane]);
            Send(new("reply", Id: msg.Id, Text: "error: busy"));
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (!Online) return;
                string result = await action().ConfigureAwait(false);
                Send(PluginHost.Reply(msg, result));
            }
            catch (Exception e) { Send(new("reply", Id: msg.Id, Text: "error: " + e.GetType().Name)); }
            finally { Interlocked.Decrement(ref _active[lane]); }
        });
    }
}
