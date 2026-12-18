using System.Collections.Concurrent;
using System.Threading.Channels;

namespace SonicRoute.Native.Product;

internal sealed class PluginSession(PluginSlot slot)
{
    private readonly Channel<PluginFrame> _out = Channel.CreateBounded<PluginFrame>(64);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _pending = new();
    private readonly ConcurrentDictionary<string, PluginRing> _rings = new();
    private int _busy;
    private volatile bool _online;
    internal bool Online => _online;
    internal long Drops => _rings.Values.Sum(r => r.Dropped);
    internal bool Send(PluginFrame message) => _out.Writer.TryWrite(message);

    internal PluginRing Open(string node, string stream)
    {
        var ring = new PluginRing();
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

    internal async Task<bool> ActionAsync(PluginNode node, string value, CancellationToken token)
    {
        if (!Online || !Valid(node, value) || _pending.Count >= 32) return false;
        string id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        try
        {
            return Send(new("action", Id: id, Node: node.Id, Value: value)) &&
                await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        }
        catch (TimeoutException) { return false; }
        finally { _pending.TryRemove(id, out _); }
    }

    private static bool Valid(PluginNode node, string? value) => node.Parameter?.Choices.Contains(value) ?? string.IsNullOrEmpty(value);

    internal async Task RunAsync(string path, CancellationToken stop)
    {
        using var wire = new PluginWire(path);
        await wire.AuthenticateAsync(stop).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = lifetime.Token;
        lifetime.CancelAfter(5000);
        await wire.WriteAsync(new("configure", Settings: slot.Settings(), Data: slot.Files.Data(slot.Manifest.Id)), token).ConfigureAwait(false);
        var register = await wire.ReadAsync(token).ConfigureAwait(false);
        PluginManifest.Check(register.Type == "register" && register.Nodes != null &&
            slot.Manifest.Nodes.Select(n => n.Id).Order().SequenceEqual(register.Nodes.Order()));
        lifetime.CancelAfter(15000);
        var writer = WriteAsync();
        PluginUi? ui = null;
        try
        {
            _online = true;
            if (register.Verb == "host.describe") Describe(register.Id);
            slot.Host.Changed();
            long window = Environment.TickCount64;
            int count = 0;
            while (true)
            {
                var msg = await wire.ReadAsync(token).ConfigureAwait(false);
                if (Environment.TickCount64 - window > 1000) { window = Environment.TickCount64; count = 0; }
                if (++count > 128 || msg.Api != 1) throw new InvalidDataException();
                switch (msg.Type)
                {
                    case "host.describe":
                        Describe(msg.Id);
                        break;
                    case "heartbeat":
                        lifetime.CancelAfter(15000);
                        Send(new("pong"));
                        break;
                    case "log" when msg.Text is { Length: <= 512 }:
                        slot.Log = msg.Text;
                        break;
                    case "result" when msg.Id != null:
                        if (_pending.TryGetValue(msg.Id, out var reply)) reply.TrySetResult(msg.Ok);
                        break;
                    case "flow" when msg.Stream != null && msg.Value is "pause" or "resume":
                        if (_rings.TryGetValue(msg.Stream, out var ring)) ring.Paused = msg.Value == "pause";
                        break;
                    case "trigger" when slot.Manifest.Nodes.FirstOrDefault(n => n.Kind == "automation_trigger" && n.Id == msg.Node) is { } trigger
                        && Valid(trigger, msg.Value):
                        Dispatch(msg, () => slot.TriggerAsync(trigger, msg.Value, token));
                        break;
                    case "control" when slot.Manifest.Permissions.Contains("control") && msg.Verb != "run-rule"
                        && NativeCliClient.IsPublicSafeVerb(msg.Verb) && msg.Args is { Length: <= 32 } && !msg.Args.Contains(null):
                        Dispatch(msg, () => slot.Host.ControlAsync(msg));
                        break;
                    case "ui.set_view" or "ui.patch_state" or "ui.patch_nav" or "ui.remove_view" or "canvas.draw_list" or
                         "canvas.surface" or "theme.override" or "events.subscribe" or "hotkeys.register":
                        ui ??= new PluginUi(slot, this);
                        ui.Receive(msg);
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
            ui?.Disconnect();
            _out.Writer.TryComplete();
            lifetime.Cancel();
            foreach (var call in _pending.Values) call.TrySetResult(false);
            slot.Host.Changed();
            await writer.ConfigureAwait(false);
            if (stop.IsCancellationRequested)
            {
                using var timeout = new CancellationTokenSource(250);
                try { await wire.WriteAsync(new("shutdown"), timeout.Token).ConfigureAwait(false); wire.Job.Wait(500); }
                catch (Exception e) when (e is IOException or OperationCanceledException) { }
            }
        }

        void Describe(string? id)
        {
            PluginManifest.Check(id == null || PluginManifest.Identifier(id));
            Send(new("host.capabilities", Id: id, Ok: true, Capabilities: PluginCapabilities.For(slot.Manifest)));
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
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            Send(new("reply", Id: msg.Id, Text: "error: busy"));
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (!Online) return;
                string result = await action().ConfigureAwait(false);
                Send(new("reply", Id: msg.Id, Text: result.Length > 5000 ? "error: overflow" : result));
            }
            catch (Exception e) { Send(new("reply", Id: msg.Id, Text: "error: " + e.GetType().Name)); }
            finally { Volatile.Write(ref _busy, 0); }
        });
    }
}
