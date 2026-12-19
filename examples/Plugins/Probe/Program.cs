using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using var pipe = new NamedPipeClientStream(".", Environment.GetEnvironmentVariable("SR_PLUGIN_PIPE")!,
    PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
await pipe.ConnectAsync(4000);
using var input = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
using var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
void Send(Message m) => output.WriteLine(JsonSerializer.Serialize(m, Wire.Default.Message));
Send(new("hello", Token: Environment.GetEnvironmentVariable("SR_PLUGIN_TOKEN")));
Environment.SetEnvironmentVariable("SR_PLUGIN_TOKEN", null);
var readers = new Dictionary<string, CancellationTokenSource>();
string mode = "Peak";
long frames = 0;
float peak = 0;
bool registered = false;
using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(4));
var tick = heartbeat.WaitForNextTickAsync().AsTask();
var line = input.ReadLineAsync();
while (true)
{
    if (await Task.WhenAny(tick, line) == tick)
    {
        Send(new("heartbeat"));
        tick = heartbeat.WaitForNextTickAsync().AsTask();
        continue;
    }
    if (await line is not { } json) break;
    using var doc = JsonDocument.Parse(json);
    var msg = doc.RootElement;
    string Get(string key) => msg.GetProperty(key).GetString()!;
    switch (Get("type"))
    {
        case "configure":
            mode = msg.GetProperty("settings").GetProperty("mode").GetString()!;
            if (!registered)
            {
                Send(new("register", Nodes: ["meter", "report", "ready"]));
                Send(new("trigger", Node: "ready"));
                registered = true;
            }
            Send(new("log", Text: mode));
            break;
        case "open":
            var stop = new CancellationTokenSource();
            readers.Add(Get("stream"), stop);
            string name = Get("map"), signal = Get("signal");
            _ = Task.Run(() => Read(name, signal, stop.Token));
            break;
        case "close":
            if (readers.Remove(Get("stream"), out var closing)) closing.Cancel();
            break;
        case "action":
            string text = Get("value") == "Hello" ? "Hello!" : mode == "Peak" ? $"Peak {peak:F4}" : $"Frames {frames}";
            if (msg.TryGetProperty("parameters", out var argsMap))
            {
                text = argsMap.GetProperty("prefix").GetString() + text;
                if (argsMap.GetProperty("notify").GetString() == "true") Send(new("osd.show", Text: text));
            }
            Send(new("log", Text: text));
            Send(new("result", Id: Get("id"), Ok: true));
            break;
        case "shutdown":
            foreach (var reader in readers.Values) reader.Cancel();
            return;
    }
    line = input.ReadLineAsync();
}

void Read(string map, string signal, CancellationToken token)
{
    using var memory = MemoryMappedFile.OpenExisting(map);
    using var view = memory.CreateViewAccessor();
    using var data = EventWaitHandle.OpenExisting(signal);
    WaitHandle[] wait = [data, token.WaitHandle];
    long r = 0;
    while (WaitHandle.WaitAny(wait) == 0)
    {
        long end = view.ReadInt64(64);
        Thread.MemoryBarrier();
        float maximum = 0;
        for (; r < end; r++)
        {
            long offset = 192 + (r & 8191) * 8;
            maximum = Math.Max(maximum, Math.Max(Math.Abs(view.ReadSingle(offset)), Math.Abs(view.ReadSingle(offset + 4))));
            Interlocked.Increment(ref frames);
        }
        peak = maximum;
        Thread.MemoryBarrier();
        view.Write(128, r);
    }
}

internal record Message(string Type, int Api = 1, string? Token = null, string[]? Nodes = null, string? Node = null,
    string? Id = null, string? Text = null, bool Ok = false);
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Message))]
internal partial class Wire : JsonSerializerContext;
