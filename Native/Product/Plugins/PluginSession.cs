using System.Collections.Concurrent;
using System.Threading.Channels;

namespace SonicRoute.Native.Product;

internal sealed partial class PluginSession(PluginSlot slot)
{
    private readonly record struct Envelope(PluginFrame? Frame, byte[]? Data, (string Topic, string? Target)? Key = null);
    private readonly Channel<Envelope> _out = Channel.CreateBounded<Envelope>(64);
    private Dictionary<(string, string?), PluginFrame>? _latest;
    private long _rejected, _merged;
    internal int Backlog => _out.Reader.Count;
    internal long Rejected => Interlocked.Read(ref _rejected);
    internal long Merged => Interlocked.Read(ref _merged);
    private CancellationTokenSource? _lifetime;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PluginFrame>> _pending = new();
    private readonly ConcurrentDictionary<string, PluginRing> _rings = new();
    private readonly int[] _active = new int[4];
    private volatile bool _online;
    internal bool Online => _online;
    internal bool Congested => _out.Reader.Count >= 32;
    internal long Drops => _rings.Values.Sum(r => r.Dropped);
    private uint _pid;
    private long _sampleAt;
    private double _cpuMs;
    private string _resources = "";

    // Only called from an expanded plugin card. Reuse its existing refresh.
    private string Resources()
    {
        long now = Environment.TickCount64;
        if (!Online || _pid == 0) return "";
        if (_sampleAt != 0 && now - _sampleAt < 900) return _resources;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)_pid);
            double cpu = process.TotalProcessorTime.TotalMilliseconds;
            string percent = _sampleAt == 0 || now - _sampleAt > 3000 ? "—" :
                $"{Math.Clamp((cpu - _cpuMs) * 100 / (now - _sampleAt) / Environment.ProcessorCount, 0, 100):F2}%";
            _resources = $"  ·  PID {_pid}  ·  CPU {percent}  ·  RAM {process.WorkingSet64 / 1048576d:F1} MiB";
            _cpuMs = cpu;
            _sampleAt = now;
            return _resources;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return ""; }
    }

    internal string Diagnostics()
    {
        var rings = _rings.Values;
        string text = $"{L10n.T("Plugin.Drops")}  {rings.Sum(r => r.Dropped)}";
        text += Resources() + $"\nIPC  {Backlog}/64  ·  {L10n.T("Plugin.Rejected")} {Rejected}  ·  {L10n.T("Plugin.Merged")} {Merged}";
        if (slot.Restarts > 0) text += $"  ·  {L10n.T("Plugin.Restart")} {slot.Restarts}";
        foreach (var stage in rings.GroupBy(r => r.Node))
        {
            var node = slot.Manifest.Nodes.First(n => n.Id == stage.Key);
            text += $"\n{node.Label}  ·  {L10n.T("Plugin.Queue")}  {stage.Max(r => r.QueuedMs):F2} ms  ·  " +
                $"{L10n.T("Plugin.Time")}  {stage.Max(r => r.TransferMs):F3} ms  ·  {L10n.T("Plugin.Drops")}  {stage.Sum(r => r.Dropped)}";
        }
        foreach (var ring in rings)
            if (ring.CaptureState != null)
                text += $"\n{ring.Node}  ·  {ring.CaptureState}  ·  {L10n.T("Plugin.Recovery")} {ring.Retries}";
        return text;
    }
    private int _queuedBytes;
    private static int PayloadBytes(PluginFrame message) => message.Payload is { } data
        ? System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(data).Length : 0;
    internal bool Send(PluginFrame message)
    {
        // Preserve FIFO order for open/reply and close/reopen. Never block PCM
        // or the owner window. Coalesce only replaceable snapshots under load.
        if (Enqueue(message)) return true;
        Interlocked.Increment(ref _rejected);
        if (message.Type is "close" or "reply" or "host.capabilities" or "pong")
        {
            // A saturated critical lane cannot maintain stream ownership.
            // A supervised reconnect releases every ring and outstanding call.
            try { _ = Volatile.Read(ref _lifetime)?.CancelAsync(); } catch (ObjectDisposedException) { }
        }
        return false;
    }

    private bool Enqueue(PluginFrame message)
    {
        bool critical = message.Type is "close" or "open" or "reply" or "action" or "host.capabilities" or "pong" or "configure" or "ui.error";
        if (!critical && Congested)
        {
            if (message.Type == "event" && message.Node is "volume" or "audio.meter" or "audio.fft")
            {
                string? target = message.Payload is { ValueKind: System.Text.Json.JsonValueKind.Object } obj &&
                    obj.TryGetProperty("target", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
                    ? value.GetString() : message.Text;
                var key = (message.Node, target);
                lock (_out)
                {
                    _latest ??= [];
                    if (_latest.ContainsKey(key))
                    {
                        _latest[key] = message;
                        Interlocked.Increment(ref _merged);
                        return true;
                    }
                    if (Backlog >= 48 || !_out.Writer.TryWrite(new(null, null, key))) return false;
                    _latest.Add(key, message);
                    return true;
                }
            }
            if (Backlog >= 48) return false;
        }
        if (PayloadBytes(message) <= PluginWire.LineLimit) return _out.Writer.TryWrite(new(message, null));
        // Check the forwarded frame including its envelope and escaping before it reaches another plugin's writer.
        byte[] data;
        try { data = PluginWire.Encode(message); }
        catch (InvalidDataException) { return false; }
        if (Interlocked.Add(ref _queuedBytes, data.Length) <= 32 * 1024 * 1024 && _out.Writer.TryWrite(new(null, data))) return true;
        Interlocked.Add(ref _queuedBytes, -data.Length);
        return false;
    }

    internal PluginRing Open(string node, string stream, PluginStreamMeta? meta = null, bool allowDryToggle = false)
    {
        var ring = new PluginRing { Node = node, AllowDryToggle = allowDryToggle, Dry = meta?.Dry ?? false };
        if (_rings.TryAdd(stream, ring))
        {
            var payload = meta == null ? (System.Text.Json.JsonElement?)null :
                System.Text.Json.JsonSerializer.SerializeToElement(meta, PluginJson.Default.PluginStreamMeta);
            if (Send(new("open", Node: node, Stream: stream, Map: ring.Name, Signal: ring.Signal, Payload: payload))) return ring;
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

    internal async Task RunAsync(PluginLaunch launch, CancellationToken stop)
    {
        using var wire = new PluginWire(launch, line => slot.Log = line);
        await wire.AuthenticateAsync(stop).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Volatile.Write(ref _lifetime, lifetime);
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
            _pid = wire.Job.Pid;
            _online = true;
            PluginUi.Changed("plugin", "online", slot.Manifest.Id);
            if (slot.Manifest.HasDsp) slot.Host.RefreshEffects();
            slot.Registered?.TrySetResult();
            if (register.Verb == "host.describe") Describe(register);
            slot.Host.Changed();
            long window = Environment.TickCount64;
            int count = 0, burst = 0;
            long slice = window;
            while (true)
            {
                var msg = await wire.ReadAsync(token).ConfigureAwait(false);
                if (Environment.TickCount64 - window > 1000) { window = Environment.TickCount64; count = 0; }
                if (msg.Api != 1) throw new InvalidDataException();
                if (msg.Type is "dsp.set" or "dsp.get" or "dsp.telemetry" or "dsp.curve" or "dsp.reset" or "osd.show" or
                    "peer.send" or "peer.publish" or "peer.get" or "peer.list" or "peer.describe" or "result" or "trigger")
                {
                    // Pace bursts at the pipe, without a timer while idle or an unbounded work queue.
                    if (msg.Id != null && Congested) await _out.Writer.WaitToWriteAsync(token).ConfigureAwait(false);
                    if (++burst >= 64)
                    {
                        long delay = slice + 16 - Environment.TickCount64;
                        if (delay > 0) await Task.Delay((int)delay, token).ConfigureAwait(false);
                        slice = Environment.TickCount64;
                        burst = 0;
                    }
                }
                else if (msg.Type is not ("canvas.draw_list" or "canvas.surface" or "ui.patch_state") && ++count > 128)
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
                    case "log" when msg.Text != null:
                        slot.Log = msg.Text;
                        break;
                    case "result" when msg.Id != null:
                        if (_pending.TryGetValue(msg.Id, out var reply)) reply.TrySetResult(msg);
                        break;
                    case "flow" when msg.Stream != null && msg.Value is "pause" or "resume" or "dry" or "wet":
                        if (_rings.TryGetValue(msg.Stream, out var ring))
                        {
                            if (msg.Value is "pause" or "resume")
                            {
                                ring.Paused = msg.Value == "pause";
                                if (msg.Id != null) Send(new("reply", Id: msg.Id, Ok: true, Text: "ok"));
                            }
                            else if (msg.Value == "wet" || ring.AllowDryToggle)
                            {
                                ring.Dry = msg.Value == "dry";
                                if (msg.Id != null) Send(new("reply", Id: msg.Id, Ok: true, Text: "ok"));
                            }
                            else if (msg.Id != null)
                                Send(new("reply", Id: msg.Id, Text: "error: denied"));
                        }
                        else if (msg.Id != null) Send(new("reply", Id: msg.Id, Text: "error: unavailable"));
                        break;
                    case "condition" or "choices":
                        UpdateNode(msg);
                        break;
                    case "peer.publish" or "peer.get" or "peer.send" or "peer.list" or "peer.describe":
                        await RespondAsync(msg, () => PeerAsync(msg, token)).ConfigureAwait(false);
                        break;
                    case "peer.call":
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
                    case "dsp.get" or "dsp.curve" or "dsp.targets" or "dsp.telemetry" or "dsp.instances" or "dsp.presets":
                        Dispatch(msg, () => slot.Host.DspAsync(slot, this, msg, token));
                        break;
                    case "dsp.set" or "dsp.automate" or "dsp.remove" or "dsp.reset" or "dsp.preset.save" or "dsp.preset.load" or "dsp.preset.delete":
                        // Preserve the final fader value and ordering. Stop must not wait for the management lock.
                        await RespondAsync(msg, () => slot.Host.DspAsync(slot, this, msg, token)).WaitAsync(token).ConfigureAwait(false);
                        break;
                    case "audio.tap" or "ui.scroll" or "ui.confirm" or "ui.prompt" or "shell.open" or "ui.image_dirty" or "osd.show" or "ui.register_view" or "ui.set_view" or "ui.patch_state" or "ui.patch_nav" or "ui.remove_view" or "canvas.draw_list" or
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
            Volatile.Write(ref _lifetime, null);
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
                {
                    if (message.Key is { } key)
                    {
                        PluginFrame? latest;
                        lock (_out) _latest!.Remove(key, out latest);
                        await wire.WriteAsync(latest!, token).ConfigureAwait(false);
                    }
                    else if (message.Data is { } data)
                    {
                        Interlocked.Add(ref _queuedBytes, -data.Length);
                        await wire.WriteBytesAsync(data, token).ConfigureAwait(false);
                    }
                    else await wire.WriteAsync(message.Frame!, token).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or InvalidDataException) { lifetime.Cancel(); }
        }
    }

    // Reading must keep running while a triggered rule waits for its own action result.
    private void Dispatch(PluginFrame msg, Func<Task<string>> action)
    {
        int lane = msg.Type switch { "trigger" => 0, "control" => 1, string t when t.StartsWith("dsp.", StringComparison.Ordinal) => 3, _ => 2 };
        if (Interlocked.Increment(ref _active[lane]) > 4)
        {
            Interlocked.Decrement(ref _active[lane]);
            Send(new("reply", Id: msg.Id, Text: "error: busy"));
            return;
        }
        _ = Task.Run(async () =>
        {
            try { await RespondAsync(msg, action).ConfigureAwait(false); }
            finally { Interlocked.Decrement(ref _active[lane]); }
        });
    }

    private async Task RespondAsync(PluginFrame msg, Func<Task<string>> action)
    {
        try
        {
            if (!Online) return;
            string result = await action().ConfigureAwait(false);
            // Leave room for correlated replies, stream changes and heartbeats during fire-and-forget bursts.
            if (msg.Id != null || !Congested) Send(PluginHost.Reply(msg, result));
        }
        catch (Exception e) { Send(new("reply", Id: msg.Id, Text: "error: " + e.GetType().Name)); }
    }
}
