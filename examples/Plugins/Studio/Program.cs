using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using var pipe = new NamedPipeClientStream(".", Environment.GetEnvironmentVariable("SR_PLUGIN_PIPE")!,
    PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
await pipe.ConnectAsync(4000);
using var input = new StreamReader(pipe, Encoding.UTF8, leaveOpen:true);
using var output = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen:true) { AutoFlush = true };
void Send(Message m) => output.WriteLine(JsonSerializer.Serialize(m, Wire.Default.Message));
Send(new("hello", Token:Environment.GetEnvironmentVariable("SR_PLUGIN_TOKEN")));
Environment.SetEnvironmentVariable("SR_PLUGIN_TOKEN", null);
using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(4));
var tick = heartbeat.WaitForNextTickAsync().AsTask();
var line = input.ReadLineAsync();
bool running=false, registered=false, nav=false;
void ShowLive(bool live)
{
    running = live;
    if (nav) output.WriteLine(live
        ? """{"type":"ui.patch_nav","id":"studio","ui":{"badge":"LIVE"}}"""
        : """{"type":"ui.patch_nav","id":"studio","ui":{"badge":""}}""");
}
while (true)
{
    if (await Task.WhenAny(tick,line)==tick)
    {
        Send(new("heartbeat"));
        tick=heartbeat.WaitForNextTickAsync().AsTask();
        continue;
    }
    if (await line is not { } json) break;
    using var doc=JsonDocument.Parse(json);
    var msg=doc.RootElement;
    string Get(string key)=>msg.TryGetProperty(key,out var v)?v.ToString():"";
    switch (Get("type"))
    {
        case "configure" when !registered:
            registered=true;
            output.WriteLine("""{"type":"register","nodes":[],"verb":"host.describe"}""");
            output.WriteLine("""{"type":"theme.override","ui":{"accent":"#108C86","radius":12}}""");
            output.WriteLine("""{"type":"events.subscribe","nodes":["audio.meter"]}""");
            output.WriteLine("""{"type":"ui.set_view","id":"quick","ui":{"slot":"quickpanel.header","root":{"type":"meter"}}}""");
            output.WriteLine(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"view.json")).ReplaceLineEndings(""));
            output.WriteLine("""{"type":"canvas.draw_list","id":"studio","node":"art","ui":[{"op":"text","text":"LIVE   /   BGRA  +  D2D","color":"#FFFFFF"},{"op":"bezier","p":[148,20,160,-12,190,48,210,20],"color":"#58E4CB","stroke":3},{"op":"rect","y":36,"w":{"$bind":"peak","scale":220},"h":3,"color":"#58E4CB"}]}""");
            output.WriteLine("""{"type":"canvas.surface","id":"studio","node":"pixels","ui":{"width":96,"height":32}}""");
            break;
        case "host.capabilities":
            var caps = msg.GetProperty("capabilities");
            nav = caps.TryGetProperty("features", out var features) && features.EnumerateArray().Any(p => p.GetString() == "ui.patch_nav");
            if (running) ShowLive(true);
            if (caps.GetProperty("multiPage").GetBoolean() &&
                caps.GetProperty("permissions").EnumerateArray().Any(p => p.GetString() == "audio.analysis"))
                output.WriteLine("""
                    {"type":"ui.set_view","id":"analyzer","ui":{"slot":"main.sidebar","title":"FFT",
                    "nav":{"group":"Signal Studio","order":20,"path":"M 3 13 L 3 20 M 8 4 L 8 20 M 13 10 L 13 20 M 18 6 L 18 20 M 22 15 L 22 20","badge":"32","badgeColor":"@accent"},
                    "root":{"type":"column","gap":12,"children":[{"type":"text","text":"FFT   /   32 BANDS","style":{"fontSize":19,"fontWeight":700}},{"type":"spectrum","weight":1},{"type":"meter","height":20}]}}}
                    """.ReplaceLineEndings(""));
            break;
        case "canvas.surface":
            using (var map=MemoryMappedFile.OpenExisting(Get("map")))
            using (var writer=map.CreateViewAccessor())
                for (int y=0;y<32;y++)
                    for (int x=0;x<96;x++)
                        writer.Write((y*96+x)*4,0xff000000u | (uint)((x*2<<16) | ((230-y*4)<<8) | 192));
            output.WriteLine("""{"type":"canvas.surface","id":"studio","node":"pixels","ui":{"plane":0,"width":96,"height":32}}""");
            break;
        case "ui.resume" when Get("id")=="studio": ShowLive(true); break;
        case "ui.suspend" when Get("id")=="studio": ShowLive(false); break;
        case "ui.event" when Get("verb")=="onClick" && Get("node")=="reset":
            output.WriteLine("""{"type":"ui.patch_state","id":"studio","ui":{"gain0":50,"gain1":50,"gain2":50,"eq":"0.5,0.5,0.5,0.5,0.5"}}""");
            break;
        case "event" when running && Get("node")=="audio.meter":
            Send(new("ui.patch_state",Id:"studio",Ui:new(Get("value"),"PEAK   "+Get("value"))));
            break;
        case "ui.error": Send(new("log",Text:Get("id")+" "+Get("text"))); break;
        case "shutdown": return;
    }
    line=input.ReadLineAsync();
}
internal record Data(string peak,string message);
internal record Message(string Type,string? Token=null,string? Id=null,Data? Ui=null,string? Text=null);
[JsonSourceGenerationOptions(PropertyNamingPolicy=JsonKnownNamingPolicy.CamelCase,DefaultIgnoreCondition=JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Message))]
internal partial class Wire : JsonSerializerContext;
