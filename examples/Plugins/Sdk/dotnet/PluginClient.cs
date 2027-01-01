using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace SonicRoute.PluginSdk;

// One connection per child. The receive loop runs independently of the handler
// so an action can await a correlated request on the same pipe.
public sealed class PluginClient
{
    private readonly SemaphoreSlim writes = new(1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> pending = new();
    private StreamWriter? writer;
    public JsonObject Configuration { get; private set; } = new();
    public JsonObject? Capabilities { get; private set; }

    public async Task SendAsync(JsonObject message, CancellationToken stop = default)
    {
        string line = message.ToJsonString();
        if (Encoding.UTF8.GetByteCount(line) >= 10 * 1024 * 1024) throw new InvalidDataException("frame too large");
        await writes.WaitAsync(stop);
        try { await (writer ?? throw new IOException("offline")).WriteLineAsync(line.AsMemory(), stop); }
        finally { writes.Release(); }
    }

    public async Task<JsonObject> RequestAsync(JsonObject request, CancellationToken stop = default)
    {
        string id = "r" + Guid.NewGuid().ToString("N");
        request["id"] = id;
        var result = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (pending.Count >= 64 || !pending.TryAdd(id, result)) throw new IOException("busy");
        try
        {
            await SendAsync(request, stop);
            return await result.Task.WaitAsync(TimeSpan.FromSeconds(5), stop);
        }
        finally { pending.TryRemove(id, out _); }
    }

    public async Task RunAsync(string[] nodes, Func<JsonObject, CancellationToken, Task> receive,
        CancellationToken stop = default)
    {
        static string Env(string key) => Environment.GetEnvironmentVariable("SR_PLUGIN_" + key)
            ?? throw new InvalidOperationException("Start through SonicRoute");
        using var pipe = new NamedPipeClientStream(".", Env("PIPE"), PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(4000, stop);
        using var input = new StreamReader(pipe, Encoding.UTF8, leaveOpen:true);
        using var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen:true) { AutoFlush = true, NewLine = "\n" };
        writer = output;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var token = lifetime.Token;
        var frames = System.Threading.Channels.Channel.CreateBounded<JsonObject>(64);
        await SendAsync(new() { ["type"]="hello", ["api"]=1, ["token"]=Env("TOKEN") }, token);
        Configuration = JsonNode.Parse(await input.ReadLineAsync(token) ?? throw new EndOfStreamException())!.AsObject();
        if ((string?)Configuration["type"] != "configure") throw new InvalidDataException();
        await SendAsync(new() { ["type"]="register", ["verb"]="host.describe",
            ["nodes"]=new JsonArray(nodes.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()) }, token);
        var ping = Ping();
        var handler = Handle();
        try
        {
            while (await input.ReadLineAsync(token) is string line)
            {
                var frame = JsonNode.Parse(line)!.AsObject();
                string? type = (string?)frame["type"];
                if (type == "shutdown") break;
                if (type == "pong") continue;
                if (type == "configure") Configuration = frame;
                if (type == "host.capabilities") Capabilities = frame["capabilities"]?.AsObject();
                if (type is "reply" or "ui.error" or "host.capabilities" && (string?)frame["id"] is string id &&
                    pending.TryGetValue(id, out var reply)) reply.TrySetResult(frame);
                else if (!frames.Writer.TryWrite(frame)) throw new IOException("handler backlog");
            }
        }
        finally
        {
            frames.Writer.TryComplete();
            lifetime.Cancel();
            foreach (var request in pending.Values) request.TrySetCanceled();
            writer = null;
            try { await Task.WhenAll(handler, ping); } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }

        async Task Ping()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
                while (await timer.WaitForNextTickAsync(token)) await SendAsync(new() { ["type"]="heartbeat" }, token);
            }
            finally { lifetime.Cancel(); }
        }
        async Task Handle()
        {
            try { await foreach (var frame in frames.Reader.ReadAllAsync(token)) await receive(frame, token); }
            finally { lifetime.Cancel(); }
        }
    }
}

// Single-reader sink. Read returns stereo frames, the destination is interleaved float32.
public sealed class AudioReader : IDisposable
{
    private readonly MemoryMappedFile map;
    private readonly MemoryMappedViewAccessor view;
    public EventWaitHandle Signal { get; }
    public AudioReader(JsonObject open)
    {
        map = MemoryMappedFile.OpenExisting((string)open["map"]!);
        try
        {
            view = map.CreateViewAccessor(0, 192 + 8192 * 8);
            if (view.ReadUInt32(0) != 0x31525253 || view.ReadInt32(4) != 8192) throw new InvalidDataException();
            Signal = EventWaitHandle.OpenExisting((string)open["signal"]!);
        }
        catch { view?.Dispose(); map.Dispose(); throw; }
    }
    public int Read(float[] samples)
    {
        long r = view.ReadInt64(128), w = view.ReadInt64(64);
        Thread.MemoryBarrier();
        if (r < 0 || w < r || w - r > 8192) throw new InvalidDataException();
        int count = Math.Min(samples.Length / 2, (int)(w - r));
        if (count == 0) return 0;
        int start = (int)(r & 8191), first = Math.Min(count, 8192 - start);
        view.ReadArray(192 + start * 8, samples, 0, first * 2);
        if (first < count) view.ReadArray(192, samples, first * 2, (count - first) * 2);
        Thread.MemoryBarrier();
        view.Write(128, r + count);
        return count;
    }
    public void Dispose() { Signal.Dispose(); view.Dispose(); map.Dispose(); }
}
