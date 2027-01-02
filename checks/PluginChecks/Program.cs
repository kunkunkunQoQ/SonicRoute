using System.Diagnostics;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using SonicRoute;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Product;

if (Environment.GetEnvironmentVariable("SR_PLUGIN_PIPE") is { } pipeName)
{
    Console.Error.WriteLine("diagnostic-probe");
    if (pipeName == "sleep") { await Task.Delay(30000); return; }
    using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
    client.Connect(4000);
    string secret = Environment.GetEnvironmentVariable("PLUGIN_TEST_BAD") == "1" ? "bad" :
        Environment.GetEnvironmentVariable("SR_PLUGIN_TOKEN")!;
    if (Environment.GetEnvironmentVariable("PLUGIN_TEST_SCENARIO") == "split")
    {
        client.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new PluginFrame("hello", secret, Verb: "split"), PluginJson.Default.PluginFrame) + "\n"));
        using var initReader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
        var ack = await initReader.ReadLineAsync();
        if (ack == null || !ack.Contains("\"type\":\"split\"")) throw new IOException("missing split ack: " + ack);
        using var rx = new NamedPipeClientStream(".", pipeName + ".rx", PipeDirection.In, PipeOptions.CurrentUserOnly);
        rx.Connect(4000);
        using var reader = new StreamReader(rx, Encoding.UTF8);
        var hostFrame = await reader.ReadLineAsync();
        if (hostFrame != null && hostFrame.Contains("pong"))
            client.Write(Encoding.UTF8.GetBytes("""{"type":"heartbeat"}""" + "\n"));
        await Task.Delay(5000);
        return;
    }
    client.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new PluginFrame("hello", secret), PluginJson.Default.PluginFrame) + "\n"));
    if (Environment.GetEnvironmentVariable("PLUGIN_TEST_SCENARIO") == "frames")
    {
        string line = """{"type":"ui.register_view","id":"large","ui":{"root":{"type":"text"}}}""";
        await client.WriteAsync(Encoding.UTF8.GetBytes(line.PadRight(PluginWire.LargeLimit - 1) + "\n"));
        foreach (string kind in LargeMessages())
            await client.WriteAsync(PluginWire.Encode(new(kind, Text: new string('x', 40000))));
        await client.WriteAsync(Encoding.UTF8.GetBytes("""{"type":"heartbeat"}""".PadRight(32768) + "\n"));
    }
    else if (Environment.GetEnvironmentVariable("PLUGIN_TEST_SCENARIO") == "source") await SourceFixture.RunAsync(client);
    else if (Environment.GetEnvironmentVariable("PLUGIN_TEST_SCENARIO") != "crash") await Task.Delay(30000);
    return;
}
static string[] LargeMessages() => ["ui.set_view","ui.patch_state","dsp.automate","peer.publish","peer.send","peer.call","trigger","result","log","canvas.draw_list"];
string exe = Environment.ProcessPath!;
if (args is ["--parent", var pidFile])
{
    using var child = new PluginJob(PluginLaunch.For(exe), "sleep", "none");
    File.WriteAllText(pidFile, child.Pid.ToString());
    await Task.Delay(30000);
    return;
}
if (args is ["--sdk", var sdk, var sandboxDir])
{
    await SdkChecks.Run(sdk, sandboxDir);
    return;
}
string root = Path.GetFullPath(args.Single());
Environment.SetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY", Path.Combine(root, "profile"));
Environment.SetEnvironmentVariable("SONICROUTE_INSTANCE_ID", "PluginTests");
int count = 0;
void Check(bool ok, string name)
{
    if (!ok) throw new Exception("FAIL " + name);
    Console.WriteLine("PASS " + name);
    count++;
}
void Reject(Action act, string name)
{
    try { act(); }
    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
    { Check(true, name); return; }
    throw new Exception("Accepted " + name);
}
async Task Until(Func<bool> predicate, string name)
{
    for (int i = 0; i < 150 && !predicate(); ++i) await Task.Delay(50);
    Check(predicate(), name);
}
string At(string path) => Path.Combine(root, path);

var m = PluginFiles.Read(At("probe"));
Check(m.Id == "example.probe", "valid process manifest");
Check(ConfigurationFiles.IsManagedPath("Plugins/Full/state/test.pure.json") &&
    ConfigurationFiles.IsManagedPath("Plugins/Lite/enabled/test.pure") &&
    !ConfigurationFiles.IsManagedPath("Plugins/Full/state/../plugin.json") &&
    !ConfigurationFiles.IsManagedPath("Plugins/Full/state/aux.json") &&
    !ConfigurationFiles.IsManagedPath("Plugins/Lite/packages/abc.dll"), "configuration journal accepts plugin state only");
Check(PluginDrawList.ValidPath("M 1 1 Q 3 6 5 4 A 3 3 0 0 1 8 9 Z") &&
    !PluginDrawList.ValidPath("M 1 1 Z 0 0") && !PluginDrawList.ValidPath("M 0 0 Q NaN 0 1 2"), "bounded vector grammar");
var micView = JsonElement.Parse("""{"root":{"type":"meter","source":"capture:input"}}""");
Reject(() => new PluginUiTree(micView, true), "microphone requires explicit grant");
Check(new PluginUiTree(micView,true,true).AudioTargets.ContainsKey(new("capture:input")), "capture target registered");
var journal = new PluginDiagnostics();
for (int i=0; i<300; i++) journal.Add("entry-"+i);
Check(journal.Tail().Split('\n').Length == 256 && journal.Tail(1).EndsWith("entry-299"), "bounded plugin log");
string stack = new string('x', 40000) + "\n   at Example.Stack()";
journal.Add(stack);
Check(journal.Tail(1).EndsWith(stack) && journal.Tail(1, 320).Length < 330, "full diagnostic copy with bounded preview");
Reject(() => (m with { Entry = "run.cmd" }).Validate(), "no shell associations");
Reject(() => (m with { Api = 2 }).Validate(), "future version");
Reject(() => (m with { Id = "con.foo" }).Validate(), "Windows reserved names");
Reject(() => (m with { Permissions = ["control"] }).Validate(), "undeclared capability");
Reject(() => (m with { Nodes = [.. m.Nodes, m.Nodes[0]] }).Validate(), "duplicate nodes");
Reject(() => (m with { SettingsSchema = [new("x", "x", ["a", "b"], "c")] }).Validate(), "invalid default");
Reject(() => (m with { Runtime = "native_dsp" }).Validate(), "runtime mismatch");
using var host = new PluginHost(At("profile/Plugins/test"), new ProductAudio(), _ => Task.FromResult(new ControlReply("ok")));
foreach (var bad in new[] { "../outside", "x\\..\\outside", "/abs", "C:/x", "file:stream", "a./b", "nul", "COM1.txt", "x /y", "s//a" })
    Reject(() => PluginFiles.Resolve(root, bad), "unsafe path " + bad);
foreach (var entry in new[] { "../outside", "link" })
{
    string file = At("bad.srplugin");
    using (var archive = new ZipArchive(File.Create(file), ZipArchiveMode.Create))
    {
        var target = archive.CreateEntry(entry);
        if (entry == "link") target.ExternalAttributes = unchecked((int)0xA1FF0000);
        using var stream = target.Open();
        stream.WriteByte(1);
    }
    Reject(() => host.Files.Import(file), "zip " + entry);
    Check(!File.Exists(At("outside")) && !Directory.EnumerateDirectories(At("profile/Plugins/test"), ".import-*").Any(), "staging rollback");
}
if (Directory.Exists(At("junction"))) Reject(() => host.Files.Import(At("junction")), "NTFS junction");

using (var ring = new PluginRing())
{
    float[] data = new float[PluginRing.Capacity * 2];
    Array.Fill(data, 0.5f);
    Check(ring.Write(data, 0.5f) == PluginRing.Capacity && ring.Event.WaitOne(0) && ring.QueuedMs == PluginRing.Capacity / 48d,
        "full ring signals and reports queued audio");
    Check(ring.Write(data) == 0 && ring.Dropped == PluginRing.Capacity, "full ring drops without blocking");
    Check(ring.Read(data.AsSpan(0, 6)) == 3 && data[5] == .25f, "gain and partial read");
    Check(ring.Write([.1f,.2f,.3f,.4f,.5f,.6f]) == 3 && ring.Read(data) == PluginRing.Capacity && data[^1] == .6f, "wrap and order");
    Check(ring.Read(data) == 0, "empty");
    long dropsBeforePause = ring.Dropped;
    ring.Paused = true;
    Check(ring.Write(data) == 0 && ring.Dropped == dropsBeforePause, "backpressure pause does not inflate drops");
    ring.Paused = false;
    // SIMD wraparound + sanitizer edge cases across odd/unaligned frame counts
    foreach (int nFrames in new[] { 1, 3, 5, 7, 15, 16, 17, 33 })
    {
        float[] src = new float[nFrames * 2];
        for (int i = 0; i < src.Length; i++) src[i] = (i % 2 == 0 ? 1f : -1f) * (i + 1) / (src.Length + 1f);
        Check(ring.Write(src, 0.5f) == nFrames, "ring SIMD write len " + nFrames);
        float[] dst = new float[nFrames * 2];
        Check(ring.Read(dst) == nFrames && Enumerable.Range(0, src.Length).All(i => MathF.Abs(dst[i] - src[i] * 0.5f) < 1e-6f),
            "ring SIMD read len " + nFrames);
    }
    Check(ring.Write([float.NaN, float.PositiveInfinity, float.NegativeInfinity, 3.5f, -4.2f, 0.25f]) == 3, "ring write nonfinite/oob");
    float[] clean = new float[6];
    Check(ring.Read(clean) == 3 && clean[0] == 0f && clean[1] == 0f && clean[2] == 0f && clean[3] == 1f && clean[4] == -1f && clean[5] == 0.25f,
        "ring SIMD read sanitizes NaN/Inf and clamps [-1,1]");
    using var peer = MemoryMappedFile.OpenExisting(ring.Name);
    using var view = peer.CreateViewAccessor();
    ring.Write([.2f, .2f]);
    Check(view.ReadInt32(8) == 1 && view.ReadInt64(72) == ring.Dropped && view.ReadInt64(80) > 0 && view.ReadInt32(88) == 0,
        "ring extended header flags, drops, timestamp and state");
    ring.Paused = true;
    ring.Dry = true;
    ring.Write([.2f, .2f], gain: 0, silent: true);
    Check(view.ReadInt32(88) == 7, "ring state flags publish silent, paused and dry bits");
    ring.Paused = false;
    ring.Dry = false;
    view.Write(64, long.MaxValue);
    Reject(() => ring.Read(data), "untrusted cursor bound");
}
Environment.SetEnvironmentVariable("PLUGIN_TEST_SCENARIO", "split");
using (var wire = new PluginWire(PluginLaunch.For(exe)))
{
    using var timeout = new CancellationTokenSource(6000);
    await wire.AuthenticateAsync(timeout.Token);
    await wire.WriteAsync(new("pong"), timeout.Token);
    Check((await wire.ReadAsync(timeout.Token)).Type == "heartbeat", "split-pipe bidirectional handshake");
}
Environment.SetEnvironmentVariable("PLUGIN_TEST_SCENARIO", null);
(m with { Entry = "run.ps1", Interpreter = "pwsh" }).Validate();
(m with { Entry = "run.mjs" }).Validate();
Reject(() => (m with { Entry = "run.py", Interpreter = "pwsh" }).Validate(), "interpreter restricted to .ps1");
Check((m with { Entry = "run.ps1", Interpreter = "pwsh" }).NeedsConsent(m with { Entry = "run.ps1" }), "interpreter change requires consent");
Check(PluginLaunch.For(At("demo.ps1")) is { FallbackAnsi: true } psLaunch && psLaunch.Arguments.Contains("Bypass"), "PS5.1 bypasses policy and decodes ANSI fallback");
using (var wire = new PluginWire(PluginLaunch.For(exe)))
{
    await wire.AuthenticateAsync(default);
    Check(!wire.Job.Wait(0), "same SID and child PID handshake");
    try { await wire.AuthenticateAsync(default); throw new Exception("token reuse"); }
    catch (InvalidOperationException) { Check(true, "token consumed once"); }
}
async Task Script(string file, string code)
{
    (m with { Entry = file }).Validate();
    File.WriteAllText(At(file), code);
    using var wire = new PluginWire(PluginLaunch.For(At(file)), line => Console.WriteLine(line));
    using var timeout = new CancellationTokenSource(7000);
    await wire.AuthenticateAsync(timeout.Token);
    Check((await wire.ReadAsync(timeout.Token)).Type == "heartbeat", "script job and authenticated IPC " + file);
}
await Script("测试 entry.ps1", """
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $env:SR_PLUGIN_PIPE, [IO.Pipes.PipeDirection]::InOut)
    $pipe.Connect(4000)
    $writer = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false))
    $writer.WriteLine('{"type":"hello","token":"' + $env:SR_PLUGIN_TOKEN + '"}')
    $writer.WriteLine('{"type":"heartbeat"}')
    $writer.Flush()
    Start-Sleep 5
    """);
if (PluginLaunch.Python() == null)
{
    try { PluginLaunch.For(At("missing.py")); throw new Exception("missing Python"); }
    catch (FileNotFoundException ex) { Check(ex.Message.Contains("Python"), "missing interpreter reported before launch"); }
}
else await Script("测试 entry.py", """
    import os, json, time
    with open('\\\\.\\pipe\\' + os.environ['SR_PLUGIN_PIPE'], 'r+b', buffering=0) as pipe:
        pipe.write((json.dumps(dict(type='hello',token=os.environ['SR_PLUGIN_TOKEN'])) + '\n').encode())
        pipe.write(b'{"type":"heartbeat"}\n')
        time.sleep(5)
    """);
Environment.SetEnvironmentVariable("PLUGIN_TEST_SCENARIO", "frames");
using (var wire = new PluginWire(PluginLaunch.For(exe)))
{
    using var limit = new CancellationTokenSource(6000);
    await wire.AuthenticateAsync(limit.Token);
    Check((await wire.ReadAsync(limit.Token)).Type == "ui.register_view", "10 MiB view frame including LF");
    foreach (string kind in LargeMessages())
        Check(await wire.ReadAsync(limit.Token) is { Text.Length: 40000 } frame && frame.Type == kind, "large frame " + kind);
    try { await wire.ReadAsync(limit.Token); throw new Exception("oversized heartbeat"); }
    catch (InvalidDataException) { Check(true, "ordinary messages still limited to 32 KiB"); }
}
Environment.SetEnvironmentVariable("PLUGIN_TEST_SCENARIO", null);
Environment.SetEnvironmentVariable("PLUGIN_TEST_BAD", "1");
using (var wire = new PluginWire(PluginLaunch.For(exe)))
{
    try { await wire.AuthenticateAsync(default); throw new Exception("invalid secret"); }
    catch (UnauthorizedAccessException) { Check(true, "bad token rejected"); }
}
Environment.SetEnvironmentVariable("PLUGIN_TEST_BAD", null);
using (var parent = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
    ArgumentList = { "--parent", At("pid") } })!)
{
    await Until(() => File.Exists(At("pid")) && int.TryParse(File.ReadAllText(At("pid")), out _), "job child started");
    using var orphan = Process.GetProcessById(int.Parse(File.ReadAllText(At("pid"))));
    Check(!orphan.HasExited, "job child alive before parent death");
    parent.Kill();
    parent.WaitForExit();
    Check(orphan.WaitForExit(3000), "forced parent death terminates child without managed cleanup");
}

string archivePath = At("Probe.srplugin");
var uiProbe = m with { Permissions = [.. m.Permissions, "ui.page", "ui.visuals", "events.subscribe", "plugins.connect"] };
File.WriteAllText(At("probe/plugin.json"), JsonSerializer.Serialize(uiProbe,PluginJson.Default.PluginManifest));
ZipFile.CreateFromDirectory(At("probe"), archivePath);
try
{
    await host.ImportAsync(Enumerable.Repeat(archivePath, PluginHost.MaxImport + 1).ToArray());
    throw new Exception("Oversized batch accepted");
}
catch (InvalidDataException) { Check(host.Slots.Length == 0, "oversized batch rejected before copying"); }
var batch = await host.ImportAsync(At("profile"), archivePath, At("bad.srplugin"), At("gain"), At("probe"), exe);
Check(batch.Imported == 2 && batch.Failures.Length == 4 && batch.Failures[1].Contains("bad.srplugin") &&
    batch.Failures[2].Contains("probe"), "mixed package + folder batch isolates invalid, duplicate and unsupported items");
Check(host.Slots.Length == 2 && host.Slots.All(s => !s.Enabled && !s.Online) &&
    !Directory.EnumerateDirectories(At("profile/Plugins/test"), ".import-*").Any(), "batch disabled, no partial staging");
await host.RemoveAsync(host.Slots.Last());
var probe = host.Slots.Single();
const string sinkId = "plugin:example.probe/meter";
Check(!probe.Enabled && probe.Session == null && !Directory.Exists(host.Files.Data(m.Id)), "import disabled and no private data yet");
Reject(() => host.Files.Import(archivePath), "duplicate import");
await probe.SetAsync(true);
await Until(() => probe.Online && probe.Log == "Peak", "live registration and settings");
Check(PluginHost.Available(sinkId), "output node online");
Check(!PluginCapabilities.For(m with { Permissions = ["ui.visuals"] }).Features.Contains("osd.show") && PluginCapabilities.For(uiProbe).Features.Contains("osd.show") &&
    host.Notify(probe, "a\nb", 0) == "error: invalid_text" && host.Notify(probe, "OK", 100) == "ok" &&
    host.Notify(probe, "refresh", 800) == "ok" && host.Notify(probe, "OK", 1600) == "ok", "OSD permission, validation and rate limit");
var special = "a:雪,\n\\\"";
var jsonRequest = new PluginFrame("control", Verb:"apps", Args:[], Format:"json");
var large = JsonSerializer.Serialize(new[] { new PluginApp(2, special, new string('x', 40000), true, "app:2") }, PluginJson.Default.PluginAppArray);
var encoded = PluginWire.Encode(PluginHost.Reply(jsonRequest, large));
var payload = JsonElement.Parse(encoded).GetProperty("payload")[0];
Check(payload.GetProperty("process").GetString() == special && payload.GetProperty("label").GetString()!.Length == 40000 &&
    encoded.Count(b => b == 10) == 1, "large structured reply is one line and lossless");
Check(PluginHost.Reply(jsonRequest with { Verb = "default" }, "[1]").Payload!.Value.GetString() == "[1]" &&
    !PluginHost.Reply(jsonRequest, "error: denied").Ok &&
    JsonElement.Parse(PluginWire.Encode(new("reply",Text:new string('x',6500)))).GetProperty("text").GetString()!.Length == 6500 &&
    JsonElement.Parse(PluginWire.Encode(new("reply",Text:large))).GetProperty("text").GetString() == "error: overflow",
    "opaque IDs, errors, and bounded text replies");
Check(new PluginEvent(special, 50, true).Frame("volume").Payload!.Value.GetProperty("target").GetString() == special &&
    new PluginEvent(Bins:[.1f,.2f]).Frame("audio.fft").Payload!.Value.GetProperty("bins").GetArrayLength() == 2, "typed event fields");
var level = probe.Levels[sinkId];
Check(level.Volume(50).Percent == 50 && level.Gain == .5f && level.Volume(toggle: true).Muted && level.Gain == 0, "sink level and mute");
level.Volume(100, false);
Check(SavedPlaybackStore.TrySave(@"EXE:C:\Demo.exe", [sinkId], sinkId) &&
    SavedPlaybackStore.ReadAll().Values.Any(s => s.Outputs.SequenceEqual([sinkId])), "single plugin primary persists");
Check(await host.ControlAsync(m, new("control", Verb: "exit", Args: [])) == "error: denied", "control rejects host exit");
Check(!await PluginHost.InvokeAsync(new() { TargetApp = "plugin:example.probe/report", TargetDeviceId = "bad" }, default), "action argument allow list");
probe.Configure(m.SettingsSchema![0], "Frames");
await Until(() => probe.Log == "Frames", "hot configuration");
var appTap = m with { Permissions = [.. m.Permissions, "audio.apps", "audio.analysis"] };
appTap.Validate();
Check(PluginCapabilities.For(appTap).Features.Contains("audio.tap.group") &&
    !PluginCapabilities.For(m).Features.Contains("audio.tap.group"), "only extended grants advertise group taps");
Check(PluginUi.TapTarget(appTap, "windows:42") == ("app:42", "app") &&
    PluginUi.TapTarget(appTap, "group:mix") == ("group:mix", "group") &&
    PluginUi.TapTarget(m, "default").Kind == "default" && appTap.NeedsConsent(m), "extended taps require new consent for apps/groups");
Reject(() => PluginUi.TapTarget(m, "app:42"), "legacy sink cannot capture individual apps");
Reject(() => PluginUi.TapTarget(appTap, "capture:mic"), "app capture does not grant microphone");
Reject(() => PluginUi.TapTarget(appTap, "system"), "system capture is not a tap alias");
var leftMix = new PluginMixInput();
var rightMix = new PluginMixInput();
leftMix.Push([.25f, .5f, .25f, .5f], 50000);
rightMix.Push([.5f, .25f], 50000);
float[] combinedAudio = new float[4];
Check(leftMix.Add(combinedAudio, 49998) && rightMix.Add(combinedAudio, 49998) &&
    combinedAudio.SequenceEqual([.25f, .5f, .75f, .75f]) && !rightMix.Add(combinedAudio, 50000),
    "group tap aligns stereo blocks and never replays stale input");
Check(PluginSession.Compare(new("condition", Verb:"compare", Payload:JsonElement.Parse("""{"op":"gte","actual":10,"threshold":10}"""))) == true &&
    PluginSession.Compare(new("condition", Verb:"compare")) == null, "numeric automation condition checks inputs");
Check(PluginSession.ValidTypedPayload(JsonElement.Parse("""{"schema":"mix.level","version":1,"data":0.2}""")) &&
    !PluginSession.ValidTypedPayload(JsonElement.Parse("""{"schema":"mix.level","version":0}""")), "versioned peer data validates");
var slow = new PluginSession(probe);
for (int i = 0; i < 32; i++) slow.Send(new("event", Node: "rule"));
for (int i = 0; i < 64; i++) slow.Send(new("event", Node: "volume", Text: "device", Value: i.ToString()));
Check(slow.Merged == 63 && slow.Backlog == 33, "congested volume snapshots coalesce by target");
for (int i = 0; i < 32; i++) slow.Send(new("event", Node: "rule"));
Check(slow.Backlog == 48 && slow.Rejected == 17 && slow.Send(new("reply", Id:"ok")) &&
    slow.Send(new("close", Stream:"a")) && slow.Send(new("pong")), "critical pipe frames retain queue capacity");
var session = probe.Session!;
PluginUiChecks.Run(probe,session,Check,Reject);
var pcm = session.Open("meter", "fixture");
pcm.Write([.1f,.2f,.3f,.4f]);
using (var map = MemoryMappedFile.OpenExisting(pcm.Name))
using (var access = map.CreateViewAccessor())
    await Until(() => access.ReadInt64(128) == 2, "cross-process PCM read");
var step = new AutoRuleStep { Action = AutoRuleAction.Plugin, TargetApp = "plugin:example.probe/report", TargetDeviceId = "Audio" };
Check(await PluginHost.InvokeAsync(step, default) && probe.Log == "Frames 2", "action ACK and plugin log");
var keyed = step.Clone();
keyed.PluginParameters = new() { ["prefix"] = "音:🎧,", ["scope"] = "Hello" };
Check(await PluginHost.InvokeAsync(keyed, default) && probe.Log == "音:🎧,Hello!", "multiple typed arguments on real pipe");
keyed.PluginParameters["notify"] = "bad";
Check(!await PluginHost.InvokeAsync(keyed, default), "invalid secondary parameter rejected before dispatch");
session.Close("fixture");
#if SONICROUTE_PHONE
var sourceKey = "device:demo\ncom.example";
var member = new GroupMember("ext:" + sourceKey, "demo");
var bus = new AudioGroup { Name = "bus", Members = [member] };
using (var groups = new AudioGroups(new ProductAudio(), new AppConfig { AudioGroups = [bus] }, null!))
{
    PcRoutingApi.Groups = groups;
    var target = PluginCapture.Target(new AudioAppInfo { ProcessId = 0, ExternalSourceId = "android:temp", ExternalPreferenceKey = sourceKey })!;
    Check(target == "ext:device:demo%0Acom.example" && PluginCapture.Key(target) == target, "external key escapes Android separator");
    Check(groups.AnalysisMembers(bus.Id) is [var input] && input == target, "group subscribes to the same external PCM tap");
    using var tap = new PluginCapture(target);
    PluginCapture.Attach(new() { [target] = tap });
    var receiver = new SonicRoute.AirPlay.AirPlayAudioOutput("receiver", () => {}, () => {},
        (_,_,_) => throw new Exception("unexpected hardware"), _ => throw new Exception("unexpected default"), default,
        preferenceKey: sourceKey, resolveGroupLevel: AudioGroups.ExternalLevel);
    try
    {
        await receiver.StartConfirmedAsync(default, sinkId);
        receiver.Write([.6f,.4f,.8f,.2f], 48000);
        var mixed = new float[PluginAnalysis.Size];
        tap.Mix(mixed);
        Check(mixed[^1] == .5f, "passive external analysis before fan-out");
        for (int i = 0; i < 30 && probe.Log != "Frames 4"; i++)
        {
            await Task.Delay(15);
            await PluginHost.InvokeAsync(step, default);
        }
        Check(probe.Log == "Frames 4", "Full receiver PCM to live plugin process without a renderer");
    }
    finally { await receiver.DisposeAsync(); PluginCapture.Attach(null); PcRoutingApi.Groups = null; }
}
#else
Reject(() => PluginCapture.Key("ext:demo"), "Lite excludes external analysis");
#endif
await probe.SetAsync(true);
await Until(() => probe.Session != session && probe.Online && probe.Log == "Frames", "single-plugin restart");
Check(PluginUi.Find("osd.replace")==null,"detached session immediately loses OSD takeover");
PluginUi.Shutdown();
Check(!PluginUi.Active && PluginSkin.Current==null,"shutdown clears slots and theme overrides");
var storage = Path.Combine(host.Files.Data(m.Id), "keep.txt");
File.WriteAllText(storage, "private");
void WriteVersion(PluginManifest next) => File.WriteAllText(At("probe/plugin.json"), JsonSerializer.Serialize(next, PluginJson.Default.PluginManifest));
WriteVersion(uiProbe with { Version = "2" });
probe.ToggleLock();
var locked = await host.ImportAsync(At("probe"));
Check(locked.Imported == 0 && locked.Failures.Length == 1 && probe.Online && host.Files.Load(m.Id).VersionLocked,
    "version lock survives reload and blocks a live replacement");
probe.ToggleLock();
var upgraded = await host.ImportAsync(At("probe"));
probe = host.Slots.Single();
Check(upgraded is { Imported: 1, Consent.Length: 0 } && probe.Online && probe.Manifest.Version == "2" &&
    probe.Settings()["mode"] == "Frames" && File.ReadAllText(storage) == "private", "live upgrade preserves settings and private data");
WriteVersion(uiProbe with { Version = "3", Entry = "bad.exe" });
File.WriteAllText(At("probe/bad.exe"), "invalid executable");
var failed = await host.ImportAsync(At("probe"));
File.Delete(At("probe/bad.exe"));
await Until(() => probe.Online && host.Slots.Single() == probe && failed.Failures.Length == 1, "failed launch restores previous live package");
WriteVersion(uiProbe with { Version = "4", Permissions = [.. uiProbe.Permissions, "control.read"] });
var ask = await host.ImportAsync(At("probe"));
probe = host.Slots.Single();
Check(ask.Consent.Single() == probe && !probe.Enabled && !probe.Online && probe.Settings()["mode"] == "Frames", "expanded grants require fresh consent");
await probe.SetAsync(true);
await Until(() => probe.Online, "approved upgrade starts");
var read = probe.Manifest;
var write = read with { Permissions = [.. uiProbe.Permissions, "control.write"] };
var legacy = uiProbe with { Permissions = [.. uiProbe.Permissions, "control"] };
bool Allows(PluginManifest manifest, string verb, params string[] arguments) =>
    PluginHost.Allowed(manifest, new("control", Verb:verb, Args:arguments));
string counters = probe.Session!.Diagnostics();
Check(counters.Contains("CPU ") && counters.Contains("IPC ") && counters.Contains("MiB") &&
    !session.Diagnostics().Contains("CPU "), "only the current live session reads process and queue counters");
Check(PluginCapabilities.For(read).Features.Contains("rules.history") && !PluginCapabilities.For(write).Features.Contains("rules.history")
    && PluginCapabilities.For(write).Features.Contains("rules.toggle") && !PluginCapabilities.For(read).Features.Contains("rules.toggle"),
    "feature discovery uses command grant direction");
Check(!write.NeedsConsent(legacy) && write.NeedsConsent(read) && (read with { Runtime = "native_dsp" }).NeedsConsent(read),
    "legacy control migrates and runtime switch needs consent");
Check(Allows(read, "volume", "render", "default") && !Allows(read, "volume", "render", "default", "level", "1") &&
    Allows(read, "route", "1", "render") && !Allows(read, "route", "1", "render", "default") && !Allows(read, "mute", "render", "1"),
    "read grants cannot change audio through mixed verbs");
Check(Allows(read,"group","list") && !Allows(write,"group","list") && Allows(write,"group","outputs","g","d") &&
    Allows(write,"group","level","g","20") && Allows(write,"group","mute","g","true") && !Allows(read,"group","mute","g","true") &&
    Allows(legacy,"group","delete","g") && !Allows(read,"group","delete","g") && Allows(write,"group","create","g") &&
    Allows(write,"group","add","g","app:1") && !Allows(write,"group","add","g") &&
    !Allows(legacy,"save-rule","x") && !Allows(read,"run-rule","x"), "group and rule allow lists");
Check(Allows(read,"rules") && Allows(read,"status") && !Allows(write,"rules") && !Allows(read,"default-set","render","x","console"),
    "rules and status require read, role writes require write");
Check(Allows(read,"rules","get","r1") && Allows(read,"rules","history") && Allows(write,"rules","enable","r1") && !Allows(read,"rules","enable","r1") &&
    Allows(read,"mirror-status","app:1") && !Allows(read,"mirror-status") &&
    Allows(read,"mirror-gain","a","b") && Allows(write,"mirror-gain","a","b","level","50") && Allows(write,"mirror-gain","a","b","toggle") && !Allows(read,"mirror-gain","a","b","toggle") &&
    Allows(read,"volume-links") && Allows(write,"volume-links","set","a","b","c") && Allows(write,"volume-links","clear","a") && !Allows(read,"volume-links","clear","a") &&
    Allows(read,"mic-mute") && Allows(write,"mic-mute","toggle") && Allows(write,"mic-mute","true") && !Allows(read,"mic-mute","toggle") &&
    Allows(read,"auto-restore") && Allows(write,"auto-restore","release","r1") && !Allows(read,"auto-restore","release","r1") &&
    Allows(read,"diagnostics") && Allows(read,"hotkeys") &&
    Allows(write,"group","input","g","d") && Allows(write,"group","mirror","g","d","level","50"),
    "P2 read/write control allow lists");
#if SONICROUTE_PHONE
Check(Allows(read,"bluetooth") && Allows(write,"bluetooth","connect","00:11") && Allows(write,"bluetooth","auto-reconnect","00:11","true") && !Allows(read,"bluetooth","connect","00:11") &&
    Allows(read,"airplay") && Allows(write,"airplay","enable") &&
    Allows(read,"windows-link") && Allows(write,"windows-link","enable") && Allows(write,"windows-link","connect","peer1") &&
    Allows(read,"phone","outputs") && Allows(write,"phone","stop-all"), "Full cross-device allow lists");
var wlJson = await host.ControlAsync(read, new("control", Verb:"windows-link", Args:[]));
var apJson = await host.ControlAsync(read, new("control", Verb:"airplay", Args:[]));
Check(!wlJson.Contains("relayToken", StringComparison.OrdinalIgnoreCase) && !wlJson.Contains("relayCertFingerprint", StringComparison.OrdinalIgnoreCase) &&
    !wlJson.Contains("sharedFolders", StringComparison.OrdinalIgnoreCase) && !wlJson.Contains("relayEndpoint", StringComparison.OrdinalIgnoreCase) &&
    !apJson.Contains("\"code\"", StringComparison.OrdinalIgnoreCase) && !apJson.Contains("artwork", StringComparison.OrdinalIgnoreCase),
    "cross-device snapshots redact secrets and pairing codes");
#else
Check(!Allows(read,"bluetooth") && !Allows(read,"airplay") && !Allows(read,"windows-link") && !Allows(read,"phone","outputs"),
    "Lite excludes cross-device controls");
#endif
var psRule = new AutoRule { Name = "Exec Script", Enabled = false, Trigger = AutoRuleTrigger.Hotkey };
psRule.SetSteps([new AutoRuleStep { Action = AutoRuleAction.RunPowerShell, ProgramPaths = ["Write-Host secret"] }]);
AutoRuleStore.Save(psRule);
var callerRule = new AutoRule { Name = "Calls Script", Enabled = false, Trigger = AutoRuleTrigger.Hotkey };
callerRule.SetSteps([new AutoRuleStep { Action = AutoRuleAction.ExecuteRule, TargetRuleId = psRule.Id }]);
AutoRuleStore.Save(callerRule);
var benignRule = new AutoRule { Name = "Benign", Enabled = false, Trigger = AutoRuleTrigger.Hotkey };
benignRule.SetSteps([new AutoRuleStep { Action = AutoRuleAction.ToggleSystemMute }]);
AutoRuleStore.Save(benignRule);
var psDetail = await host.ControlAsync(read, new("control", Verb:"rules", Args:["get", psRule.Id]));
Check(!psDetail.Contains("Write-Host secret") && psDetail.Contains("\"hasScript\":true"), "rules get omits PowerShell script body");
Check(await host.ControlAsync(write, new("control", Verb:"rules", Args:["enable", psRule.Id])) == "error: denied_executable_rule" &&
    await host.ControlAsync(write, new("control", Verb:"rules", Args:["enable", callerRule.Id])) == "error: denied_executable_rule" &&
    await host.ControlAsync(write, new("control", Verb:"rules", Args:["enable", benignRule.Id])) == "ok" &&
    await host.ControlAsync(write, new("control", Verb:"rules", Args:["disable", benignRule.Id])) == "ok",
    "rules enable blocks executable and transitive executable rules");
AutoRuleStore.Delete(callerRule.Id);
AutoRuleStore.Delete(psRule.Id);
AutoRuleStore.Delete(benignRule.Id);
Check(PluginHost.Reply(new("control", Verb:"default-set", Format:"json"),"ok").Payload?.GetProperty("operation").GetString()=="default-set",
    "structured successful write");
var negotiated = PluginCapabilities.For(read, JsonElement.Parse("""
    {"versions":{"ui.register_view":3,"group.members":1},"required":{"group.members":1}}
    """));
Check(negotiated.Versions!["ui.register_view"] == 1 && negotiated.Missing is ["group.members"] &&
    !negotiated.Features.Contains("group.members"), "version negotiation cannot elevate permission");
var pureDir = Directory.CreateDirectory(At("pure")).FullName;
File.WriteAllText(Path.Combine(pureDir, "plugin.json"), """
    {"api":1,"id":"test.pure","name":"Skin","version":"1","runtime":"declarative",
     "permissions":["ui.page","ui.visuals","osd.show"],
     "ui":{"theme":{"accent":"#22CC88"},"actions":{"show":{"type":"osd.show","text":"Ready"}},
           "views":[{"id":"home","slot":"main.sidebar","persist":["keep"],"root":{"type":"button","text":"Hi","onClick":"show"}}]}}
    """);
await host.ImportAsync(pureDir);
var pure = host.Slots.Single(s => s.Manifest.Id == "test.pure");
Reject(() => (pure.Manifest with { Permissions = ["ui.page","ui.visuals"] }).Validate(), "declarative action requires explicit grant");
await pure.SetAsync(true);
pure.Declaration!.Invoke("show");
Check(pure.Online && pure.Dsp == null && pure.Session == null && PluginSkin.Current != null &&
    PluginUi.Pages().Single().Id == "home" && pure.NextOsd != 0, "pure JSON page, skin and OSD without child");
Check(PluginUi.ExpandTemplate("Vol:$value|$context|$state.keep", PluginUi.Pages().Single(), "80", "app:1") == "Vol:80|app:1|" &&
    PluginUi.ExpandTemplate("End:$state.keep.", PluginUi.Pages().Single(), "", "") == "End:." &&
    PluginUi.ExtractJsonPath("""{"a":{"b":["x","ok"]}}""", "a.b.1") == "ok", "declarative interpolation, trailing dot and JSON path extraction");
pure.Declaration.Apply(new("ui.patch_state", Id: "home", Ui: JsonElement.Parse("""{"keep":"42"}""")));
Check(PluginUi.ExpandTemplate("Value=$state.keep. Done", PluginUi.Pages().Single(), "", "") == "Value=42. Done",
    "declarative $state.<key>. preserves trailing period");
pure.Declaration.Apply(new("ui.patch_state", Id: "home", Ui: JsonElement.Parse("""{"keep":null}""")));
// Declarative async sequence + control queue test (without throwing or losing order)
var seqDir = Directory.CreateDirectory(At("seq")).FullName;
File.WriteAllText(Path.Combine(seqDir, "plugin.json"), """
    {"api":1,"id":"test.seq","name":"Seq","version":"1","runtime":"declarative",
     "permissions":["ui.page","control.read"],
     "ui":{"actions":{
            "q1":{"type":"control","verb":"status","args":[],"format":"json","node":"ver","value":"version"},
            "s2":{"type":"setState","node":"done","value":"yes:$state.ver."},
            "run":{"type":"sequence","args":["q1","s2"]}},
           "views":[{"id":"main","slot":"main.sidebar","root":{"type":"button","text":"Run","onClick":"run"}}]}}
    """);
await host.ImportAsync(seqDir);
var seqSlot = host.Slots.Single(s => s.Manifest.Id == "test.seq");
await seqSlot.SetAsync(true);
seqSlot.Declaration!.Invoke("run");
await Until(() => PluginUi.Pages().FirstOrDefault(p => p.Client.Slot == seqSlot)?.Tree.State.GetValueOrDefault("done") == $"yes:{BuildIdentity.ProductVersion}.",
    "declarative sequence + control executes cleanly and chains state");
await host.RemoveAsync(seqSlot, deleteData: true);
var cyclicDecl = new PluginDeclaration(Actions: new() {
    ["a"] = new("sequence", Args: ["b"]),
    ["b"] = new("sequence", Args: ["a"])
});
Reject(() => cyclicDecl.Validate(pure.Manifest), "declarative rejects cyclic sequence");
Reject(() => new PluginDeclaration(Actions: new() { ["s"] = new("osd.show", Text: "x") }, Events: new() { ["audio.fft"] = "s" })
    .Validate(pure.Manifest with { Permissions = ["ui.page", "ui.visuals", "osd.show", "events.subscribe", "audio.analysis"] }),
    "declarative events disallow high-frequency audio.fft");
new PluginDeclaration(Actions: new() { ["s"] = new("osd.show", Text: "x") }, Events: new() { ["volume"] = "s" })
    .Validate(pure.Manifest with { Permissions = ["ui.page", "ui.visuals", "osd.show", "events.subscribe"] });
Check(true, "declarative events allow low-frequency volume");
pure.Declaration.Apply(new("ui.patch_state",Id:"home",Ui:JsonElement.Parse("""{"keep":"音 🎧","omit":"temporary"}""")));
await pure.SetAsync(true);
Check(PluginUi.Pages().Single().Tree.State is { Count:1 } savedView && savedView["keep"]=="音 🎧", "only declared state survives hot restart");
Check(pure.State.SourceDirectory == pureDir && !pure.State.WatchSource, "directory hot reload is opt-in");
pure.ToggleWatch();
File.WriteAllText(Path.Combine(pureDir, "plugin.json"), JsonSerializer.Serialize(
    pure.Manifest with { Version = "2" }, PluginJson.Default.PluginManifest));
await Until(() => host.Slots.Any(s => s.Manifest.Id == "test.pure" && s.Manifest.Version == "2" && s.Online),
    "directory changes stage and reload the same authorized package");
pure = host.Slots.Single(s => s.Manifest.Id == "test.pure");
Check(PluginUi.Pages().Single().Tree.State.GetValueOrDefault("keep") == "音 🎧", "hot reload retains declared state");
await host.RemoveAsync(pure);
Check(PluginSkin.Current == null && !PluginUi.Active, "pure plugin detaches synchronously");
Check(Path.GetFullPath(ApplicationHost.PluginPath).StartsWith(At("profile") + Path.DirectorySeparatorChar,
    StringComparison.OrdinalIgnoreCase), "preference test uses isolated profile");
var portable = new PluginFiles(ApplicationHost.PluginPath);
var imported = portable.Import(At("probe"));
var portableState = portable.Load(imported.Id);
portableState.Settings["mode"] = "Frames";
portableState.DspBypass = true;
portableState.ViewState = new() { ["home"] = new() { ["tab"] = "eq" } };
portableState.Approval = portable.Digest(imported.Id);
portableState.SourceDirectory = "private-source";
portable.Save(imported.Id, portableState);
var exported = PluginPreferences.Export();
Check(!Encoding.UTF8.GetString(exported).Contains("private-source") &&
    !Encoding.UTF8.GetString(exported).Contains(portableState.Approval), "portable preferences exclude paths and approval");
portableState.Settings.Clear();
portableState.DspBypass = false;
portableState.ViewState = null;
portable.Save(imported.Id, portableState);
var replacements = new Dictionary<string, byte[]?>();
PluginPreferences.Restore(JsonSerializer.Deserialize(exported, PluginJson.Default.PluginPreferencesArray)!, replacements);
ConfigurationFiles.Apply(replacements);
Check(portable.Load(imported.Id) is { Approval:null, DspBypass:true } restoredPlugin && restoredPlugin.Settings["mode"] == "Frames" &&
    restoredPlugin.ViewState?["home"]["tab"] == "eq" && !File.Exists(Path.Combine(portable.Enabled, imported.Id)),
    "transaction restores plugin settings, DspBypass and ViewState without enabling code");
var overflowPrefs = new[] { new PluginPreferences(imported.Id, [], null, 0, null,
    ViewState: new() { ["v"] = new() { ["big"] = new string('z', 530000) } }) };
Reject(() => PluginPreferences.Restore(overflowPrefs, new Dictionary<string, byte[]?>()), "oversized ViewState rejected on restore");
using (var catalog = new AudioGroups(new ProductAudio(), new AppConfig(), new TestOwner()))
{
    string groupId = JsonElement.Parse((await catalog.ControlAsync(["create","Test"], true)).Text).GetProperty("id").GetString()!;
    Check((await catalog.ControlAsync(["rename",groupId,"  "])).Text.StartsWith("error:") &&
        (await catalog.ControlAsync(["rename",groupId,"New"])).Text == "ok" && catalog.Find(groupId)?.Name == "New",
        "validated group create and rename with JSON id");
    Check((await catalog.ControlAsync(["remove",groupId,""])).Text.StartsWith("error:") &&
        (await catalog.ControlAsync(["delete",groupId])).Text == "ok" && catalog.Find(groupId) == null, "group member validation and delete");
}
var fixtureDir = Directory.CreateDirectory(At("source")).FullName;
foreach (var file in Directory.EnumerateFiles(AppContext.BaseDirectory))
    if (!file.EndsWith(".exe") || file == exe) File.Copy(file, Path.Combine(fixtureDir, Path.GetFileName(file)));
string manifest = Path.Combine(fixtureDir, "plugin.json");
File.WriteAllText(manifest, JsonSerializer.Serialize(new PluginManifest(1, "test.generator", "Input", "1", "process",
    Path.GetFileName(exe), ["audio_source", "control", "plugins.connect", "ui.page"], [new("in", "audio_source", "Input")]), PluginJson.Default.PluginManifest));
await host.ImportAsync(fixtureDir);
var generator = host.Slots.Last();
const string sourceId = "plugin:test.generator/in";
generator.State.Sources[sourceId] = new([sinkId], 100, false, []);
Environment.SetEnvironmentVariable("PLUGIN_TEST_SCENARIO", "source");
await generator.SetAsync(true);
try { await Until(() => generator.Online && generator.Log == "ok" && host.Sources.Length == 1, "source and control after high-rate peer traffic"); }
catch { Console.WriteLine(generator.Journal.Tail(6, 180)); throw; }
Check(generator.Journal.Tail().Contains(new string('L',40000)), "long log frame delivered intact");
PluginUiChecks.Hover(generator);
await Until(() => generator.Log.StartsWith("hover "), "hover frames received through the plugin pipe");
Check(generator.Log == "hover enter/zone/4,5,20,20,enterA|leave/zone/36,5,20,20,leaveA|" +
    "enter/zone/4,5,20,20,zoneIn|leave/zone/4,5,20,20,zoneOut|" +
    "enter/zone/4,5,20,20,enterA|leave/zone/22,5,20,20,leaveA|" +
    "enter/zone/6,7,20,20,enterA|leave/zone/6,7,20,20,leaveA|" +
    "enter/rail/3,9,8,64,peek|leave/rail/3,9,8,64,done", "hover transitions: " + generator.Log);
var source = host.Sources.Single();
Check(source.App().IsExternal && source.App().ExternalPreferenceKey == sourceId && source.Outputs[0] == sinkId, "stable external source identity");
await Task.Delay(300);
var post = new PluginFrame("peer.publish", Node:"state", Payload:JsonElement.Parse("""{"name":"🎧"}"""));
Check(await generator.Session!.PeerAsync(post,default) == "true" &&
    await probe.Session!.PeerAsync(new("peer.get", Value:generator.Manifest.Id, Node:"state"),default) == post.Payload!.Value.GetRawText() &&
    await generator.Session.PeerAsync(new("peer.call", Value:probe.Manifest.Id, Node:"report"),default) == "error: denied",
    "peer state and private action isolation");
var peerListJson = await probe.Session!.PeerAsync(new("peer.list"), default);
var peerDescJson = await probe.Session!.PeerAsync(new("peer.describe", Value: generator.Manifest.Id), default);
Check(peerListJson.Contains(generator.Manifest.Id) && peerDescJson.Contains("\"state\""), "peer.list and peer.describe discovery");
// Peer call cycle & depth guard
Check(host.EnterPeerCall("a", "b", out _) &&
    !host.EnterPeerCall("b", "a", out var directErr) && directErr == "cycle" &&
    host.EnterPeerCall("b", "c", out _) &&
    !host.EnterPeerCall("c", "a", out var transErr) && transErr == "cycle",
    "peer.call direct and transitive cycle guard");
host.ExitPeerCall("b", "c");
host.ExitPeerCall("a", "b");
Check(host.EnterPeerCall("b", "a", out _), "peer.call releases guard after completion");
host.ExitPeerCall("b", "a");
// Verify manifest metadata, compatibility checks, internal sink, dev-junk filter, stale import cleanup & DescribeApp
var metaManifest = m with
{
    Description = "Audio probe",
    Descriptions = new() { ["zh-CN"] = "音频探针" },
    Author = "SonicRoute",
    Homepage = "https://github.com/kunkunkunQoQ/SonicRoute",
    MinHostVersion = "2.20",
    Editions = [BuildIdentity.Edition],
    Arch = "any"
};
metaManifest.Validate();
metaManifest.CheckCompatibility();
Check(metaManifest.Summary is "音频探针" or "Audio probe", "manifest localized description metadata");
Reject(() => (metaManifest with { Homepage = "http://insecure.example" }).Validate(), "reject non-https homepage");
Reject(() => (metaManifest with { Editions = ["Unknown"] }).Validate(), "reject unknown edition");
Reject(() => (metaManifest with { Arch = "x86" }).Validate(), "reject unsupported arch");
Reject(() => (metaManifest with { MinHostVersion = "99.0" }).CheckCompatibility(), "reject future minHostVersion");
Reject(() => (metaManifest with { Editions = [BuildIdentity.Edition == "Full" ? "Lite" : "Full"] }).CheckCompatibility(), "reject mismatched edition");
Reject(() => (metaManifest with { Arch = PluginManifest.CurrentArch == "x64" ? "arm64" : "x64" }).CheckCompatibility(), "reject mismatched arch");
// Internal audio_sink hidden from Outputs/Available, accepted by allowInternal PluginSink
var internalSinkManifest = m with
{
    Id = "test.internal",
    Nodes = [new("tap", "audio_sink", "Tap", Internal: true)],
    Permissions = ["audio_sink"]
};
internalSinkManifest.Validate();
Reject(() => (internalSinkManifest with { Nodes = [new("src", "audio_source", "Src", Internal: true)], Permissions = ["audio_source"] }).Validate(),
    "internal flag restricted to audio_sink");
// Dev-junk exclusion & stale .import-* cleanup
var devDir = Directory.CreateDirectory(At("devjunk")).FullName;
Directory.CreateDirectory(Path.Combine(devDir, ".git"));
File.WriteAllText(Path.Combine(devDir, ".git", "HEAD"), "ref: refs/heads/main");
Directory.CreateDirectory(Path.Combine(devDir, "__pycache__"));
File.WriteAllBytes(Path.Combine(devDir, "__pycache__", "a.pyc"), [1, 2, 3]);
File.WriteAllText(Path.Combine(devDir, "scratch.tmp"), "tmp");
Directory.CreateDirectory(Path.Combine(devDir, "bin"));
File.Copy(At("probe/Probe.exe"), Path.Combine(devDir, "bin", "Probe.exe"));
File.WriteAllText(Path.Combine(devDir, "plugin.json"), JsonSerializer.Serialize(
    internalSinkManifest with { Entry = "bin/Probe.exe" }, PluginJson.Default.PluginManifest));
var stagedDev = host.Files.Stage(devDir, out var devStagePath);
try
{
    Check(stagedDev.Id == "test.internal" &&
        File.Exists(Path.Combine(devStagePath, "bin", "Probe.exe")) &&
        !Directory.Exists(Path.Combine(devStagePath, ".git")) &&
        !Directory.Exists(Path.Combine(devStagePath, "__pycache__")) &&
        !File.Exists(Path.Combine(devStagePath, "scratch.tmp")),
        "directory import strips dev junk while preserving bin/ entry");
}
finally { PluginFiles.Discard(devStagePath); }
var staleTemp = Directory.CreateDirectory(Path.Combine(At("profile/Plugins/test"), ".import-staleorphan")).FullName;
File.WriteAllText(Path.Combine(staleTemp, "x.txt"), "leftover");
host.Files.CleanStaleImports();
Check(!Directory.Exists(staleTemp), "startup cleans stale .import-* directories");
// DescribeApp + SnapshotWindowTitles without Process.MainModule
var selfTitles = PluginHost.SnapshotWindowTitles();
var selfApp = host.DescribeApp(new AudioAppInfo { ProcessId = (uint)Environment.ProcessId, ProcessName = "PluginChecks", HasActiveSession = true }, new AppConfig(), null, selfTitles);
Check(!string.IsNullOrEmpty(selfApp.Path) && selfApp.Path!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase),
    "DescribeApp resolves executable path via QueryFullProcessImageNameW");
await Until(() => generator.Journal.Tail().Contains("diagnostic-probe"), "stderr redirected to bounded journal");
Check(await PluginHost.InvokeAsync(step, default) && probe.Log == "Frames 1", "source to sink through two real processes");
Check(source.Volume(60, true, 0, false) is { Percent: 60, Muted: true }, "source volume and mute");
var playbackLevels = new Dictionary<int, ProductAudio.PlaybackLevel> { [42] = new(38, false, 2) };
Check(host.DescribeApp(new AudioAppInfo { ProcessId = 42, AppIdentityKey = "exe:demo.exe" }, new AppConfig(), playbackLevels)
    is { Volume: 38, Muted: false } &&
    host.DescribeApp(new AudioAppInfo { ProcessId = 43, AppIdentityKey = "exe:mic.exe" }, new AppConfig(), playbackLevels)
    is { Volume: null, Muted: null } &&
    host.DescribeApp(source.App(), new AppConfig(), playbackLevels) is { Volume: 60, Muted: true },
    "JSON apps preserve playback levels, missing playback and separate plugin sources");
Check(source.SetGain(sinkId, 71, true, false, 100) is { VolumePercent: 71, Muted: true }, "edge volume and mute");
Check(PluginHost.ReadMicMute([new("m1", "M1"), new("m2", "M2")], id => id == "m1")
    is { Count: 2, MutedCount: 1, Muted: false }, "mixed microphone snapshot");
try
{
    PluginHost.ReadMicMute([new("m1", "M1")], _ => throw new InvalidOperationException("unavailable"));
    Check(false, "unreadable microphone must not report unmuted");
}
catch (InvalidOperationException) { Check(true, "unreadable microphone propagates failure"); }
int lookups = 0;
var changes = new TestDeviceWatch();
using (var followDefault = new PluginAnalysis(null, changes.Listen, () => { Interlocked.Increment(ref lookups); return null; }))
{
    followDefault.Update(new(), new() { ["plugin:bg/a"] = [] }, 0);
    Check(changes.Notice == null, "plugin-only taps need no endpoint watcher");
    followDefault.Update(new(), new() { ["default"] = [] }, 0);
    await Until(() => Volatile.Read(ref lookups) == 1, "initial default endpoint lookup");
    changes.Notice!.OnDefaultDeviceChanged(0, 0, 0);
    await Until(() => Volatile.Read(ref lookups) == 2, "Core Audio default switch without device broadcast");
    followDefault.Update(new(), new() { ["plugin:bg/a"] = [] }, 0);
    Check(changes.Notice == null && !followDefault.WorkerStarted, "last endpoint tap releases watch without analysis worker");
    followDefault.Update(new(), new() { ["default"] = [] }, 0);
}
Check(changes.Notice == null, "analysis teardown releases endpoint watch");
int starts = 0;
using (var recovery = new PluginCapture("device:fixture", token =>
{
    if (Interlocked.Increment(ref starts) < 4) throw new IOException("offline fixture");
    token.WaitHandle.WaitOne();
}))
{
    await Until(() => starts == 3 && recovery.Health == "offline", "capture retries are bounded");
    recovery.DeviceChanged();
    await Until(() => starts == 4 && recovery.Recoveries == 3, "device notification resumes existing capture");
}
var mix = new AudioGroup { Name = "mix", Output = sinkId };
var mixConfig = new AppConfig { AudioGroups = [mix] };
using (var groups = new AudioGroups(new ProductAudio(), mixConfig, new TestOwner()))
{
    var sourceApp = source.App();
    var priorOutputs = source.Outputs;
    using (File.Open(At("profile/Plugins/test/state/test.generator.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        try
        {
            await source.SelectAsync(sourceApp, groups, [sinkId], sinkId);
            Check(false, "locked route must fail");
        }
        catch (IOException)
        {
            Check(ReferenceEquals(priorOutputs, source.Outputs), "failed persistence keeps the previous plugin route");
        }
    }
    var joined = await groups.ControlAsync(["add", mix.Id, sourceId], true);
    await groups.Completion;
    var mixStatus = groups.Status(mix.Id);
    Check(joined.Text.Contains("\"operation\":\"add\"") && groups.For(sourceApp)?.Id == mix.Id &&
        mixStatus.Live == 1 && mixStatus.Offline == 0 && mixStatus.Failed == 0,
        "live plugin source joins the group and reports Live status");

    // Keep live playback on the fixture sink. The remove command targets the
    // system default, which may not exist on an offline Windows runner.
    var directReply = await source.SelectAsync(sourceApp, groups, [sinkId], sinkId);
    Check(directReply.Text == "ok" && groups.For(sourceApp) == null &&
        source.Outputs is [sinkId] && mixConfig.PendingPlaybackRoutes == null,
        "live plugin source leaves the group and resumes direct playback on the plugin sink");
    var rejoined = await groups.ControlAsync(["add", mix.Id, sourceId], true);
    Check(rejoined.Text.Contains("\"operation\":\"add\"") && groups.For(sourceApp)?.Id == mix.Id,
        "plugin source rejoins before disconnecting");
    await generator.SetAsync(false);
    Check(host.Sources.Length == 0, "source removed");
    const string memberKey = "ext:" + sourceId;
    var left = await groups.ControlAsync(["remove", mix.Id, memberKey], true);
    await groups.Completion;
    Check(left.Text.Contains("\"operation\":\"remove\"") && groups.For(sourceApp) == null &&
        mixConfig.PendingPlaybackRoutes is [{ Key: memberKey, Output: AudioService.SystemDefaultDeviceId }],
        "saved member key leaves the group with default playback pending for reconnect");
}
Environment.SetEnvironmentVariable("PLUGIN_TEST_SCENARIO", "crash");
await generator.SetAsync(true);
await Until(() => !generator.Enabled && !File.Exists(Path.Combine(host.Files.Enabled, "test.generator")), "three real child crashes trip");
Environment.SetEnvironmentVariable("PLUGIN_TEST_SCENARIO", null);
var rule = new AutoRule { Name = "Plugin ready", Enabled = true, Trigger = AutoRuleTrigger.Plugin,
    TriggerApp = "plugin:example.probe/ready" };
rule.SetSteps([new AutoRuleStep { Action = AutoRuleAction.Plugin, TargetApp = step.TargetApp, TargetDeviceId = "Hello" }]);
AutoRuleStore.Save(rule);
await probe.SetAsync(true);
// Probe writes its log before the action result releases the rule's reentrancy guard.
await Until(() => probe.Online && probe.Log == "Hello!" && !SonicRoute.AutoRuleService.IsRunning(rule.Id), "plugin event runs stored rule and completes action on same pipe");
Check(await host.ControlAsync(write, new("control", Verb:"run-rule", Args:[rule.Id])) == "ok" &&
    await host.ControlAsync(write, new("control", Verb:"run-rule", Args:["absent"])) == "error: unavailable", "existing rules only");
await probe.SetAsync(false);
Check(!PluginHost.Available("plugin:example.probe/meter") && !await PluginHost.InvokeAsync(step, default), "disabled node unavailable");
Check(host.Files.Load(m.Id).Settings["mode"] == "Frames", "settings persist independently");
string config = At("transfer.srconfig");
ConfigurationTransfer.Export(config, new AppConfig(), []);
string export = File.ReadAllText(config);
Check(!export.Contains("Probe.exe") && !export.Contains("approval") && export.Contains("example.probe/ready") && !export.Contains("settingsSchema"), "configuration excludes plugins");
File.AppendAllText(Path.Combine(probe.DirectoryPath, "plugin.json"), " ");
Reject(probe.Verify, "modified approved package rejected");
Check(m.SettingsSchema![0].Type == "enum", "legacy choices default to enum");
var typed = JsonSerializer.Deserialize("""
    {"api":1,"id":"test.fields","name":"Fields","version":"1","runtime":"process","entry":"Probe.exe",
     "permissions":["audio_sink"],"nodes":[{"id":"out","kind":"audio_sink","name":"Output"}],
     "settingsSchema":[{"key":"active","name":"Active","type":"bool","default":false},
        {"key":"level","name":"Level","type":"int","min":-10,"max":10,"default":-2},
        {"key":"tag","name":"Tag","type":"string","maxLength":4,"default":""},
        {"key":"channel","name":"Channel","type":"enum","choices":["L","R"],"default":"L"}]}
    """, PluginJson.Default.PluginManifest)!;
typed.Validate();
var fields = typed.SettingsSchema!;
foreach (var field in fields)
{
    var action = new PluginNode("edit", "automation_action", "Edit", field);
    (typed with { Permissions = ["automation_action"], Nodes = [action] }).Validate();
    (typed with { Permissions = ["automation_trigger"], Nodes = [action with { Kind = "automation_trigger" }] }).Validate();
    Check(PluginSession.Valid(action, field.Default) && !PluginSession.Valid(action, "invalid\n"), "action schema " + field.Type);
}
Check(fields[0].Default == "false" && fields[0].Accepts("true") && !fields[0].Accepts("0"), "boolean default and validation");
var multi = new PluginNode("edit", "automation_action", "Edit", Parameters:fields);
var multiManifest = typed with { Permissions = ["automation_action"], Nodes = [multi] };
multiManifest.Validate();
Reject(() => (multiManifest with { Nodes = [multi with { Parameter = fields[0] }] }).Validate(), "ambiguous parameter schema");
Reject(() => (multiManifest with { Nodes = [multi with { Parameters = [fields[0],fields[0]] }] }).Validate(), "duplicate action keys");
var arguments = multi.Arguments("true", null);
var actionStep = new AutoRuleStep { Action = AutoRuleAction.Plugin, PluginParameters = arguments };
var clonedStep = actionStep.Clone().ToPersisted();
arguments["tag"] = "x:y";
Check(clonedStep.PluginParameters!["active"] == "true" && clonedStep.PluginParameters["tag"] == "" &&
    clonedStep.PluginParameters["level"] == "-2", "rule clone preserves keyed defaults and legacy first value");
Check((fields[1] with { Scale = 10, Unit = "dB" }).Range.Format(-2) == "-0.2 dB", "fixed point display only");
Reject(() => (fields[1] with { Scale = 0 }).Validate(), "invalid display scale");
Check(fields[1].Default == "-2" && fields[1].Accepts("-10") && fields[1].Accepts("10") &&
    !fields[1].Accepts("11") && !fields[1].Accepts("0.5"), "integer range and canonical wire format");
Check(fields[2].Accepts("标签") && !fields[2].Accepts("12345") && !fields[2].Accepts("x\n"), "text field bounds");
Reject(() => (fields[1] with { Min = 11 }).Validate(), "inverted range");
Reject(() => (fields[0] with { Type = "script" }).Validate(), "unknown field type");
Reject(() => (typed with { Driver = "Setup.exe" }).Validate(), "driver requires explicit permission");
var driver = typed with { Driver = "Setup.exe", Permissions = ["audio_sink", "driver_installer"] };
driver.Validate();
Check(driver.DriverInstaller == "Setup.exe", "driver path alias");
Reject(() => (driver with { Installer = "other.exe" }).Validate(), "ambiguous installer paths");
var typedDir = Directory.CreateDirectory(At("fields")).FullName;
File.WriteAllText(Path.Combine(typedDir, "plugin.json"), JsonSerializer.Serialize(typed, PluginJson.Default.PluginManifest));
File.Copy(At("probe/Probe.exe"), Path.Combine(typedDir, "Probe.exe"));
await host.ImportAsync(typedDir);
var edited = host.Slots.Last();
edited.Configure(fields[0], "true");
edited.Configure(fields[1], "7");
edited.Configure(fields[2], "标签");
edited.Configure(fields[3], "R");
Reject(() => edited.Configure(fields[1], "11"), "invalid control value refused");
var restored = new PluginSlot(host, typed.Id).Settings();
Check(restored["active"] == "true" && restored["level"] == "7" && restored["tag"] == "标签" &&
    restored["channel"] == "R", "all field types survive reopening");
host.Files.Prepare(typed.Id);
var keep = Path.Combine(host.Files.Data(typed.Id), "keep.txt");
File.WriteAllText(keep, "private");
await host.RemoveAsync(edited);
Check(!host.Slots.Contains(edited) && !Directory.Exists(edited.DirectoryPath) && File.Exists(keep), "remove only installed package");
await host.ImportAsync(typedDir);
Check(!host.Slots.Last().Enabled && host.Slots.Last().Settings()["level"] == "-2", "reimport disabled with defaults");
await host.ImportAsync(At("gain"));
var gain = host.Slots.Last();
gain.State.Target = "ext:test";
await gain.SetAsync(true);
float[] audio = [.5f, -.5f];
gain.Dsp!.Apply(audio, 5);
Check(audio[0] == .25f && audio[1] == -.25f, "C ABI in-place processing");
var activeDsp = gain.Dsp;
Check(activeDsp.Fields[0].Range.Format(50) == "0.5 x", "DSP exports scale and unit");
var otherDir = Directory.CreateDirectory(At("second-gain")).FullName;
File.Copy(At("gain/Gain.dll"), Path.Combine(otherDir, "Gain.dll"));
File.WriteAllText(Path.Combine(otherDir, "plugin.json"), JsonSerializer.Serialize(gain.Manifest with { Id = "second.gain" }, PluginJson.Default.PluginManifest));
await host.ImportAsync(otherDir);
var other = host.Slots.Last();
other.State.Target = gain.State.Target;
await other.SetAsync(true);
other.SetDspOrder(-1);
Check(host.Effects.SequenceEqual([other.Dsp!,activeDsp]) && host.Files.Load(other.Manifest.Id).DspOrder == -1, "persisted chain order");
// Test multi-instance preset save + subset restore when an extra unrelated DSP is loaded
gain.UpdateInstance("sub1", gain.Snapshot() with { Id = "sub1", Target = "device:sub-dev", Order = 5, Bypass = false });
host.SavePreset("both");
host.ExportPreset("both", At("share.srpreset"));
string importedPreset = host.ImportPreset(At("share.srpreset"));
Check(importedPreset == "both (2)" && host.Presets().Length == 2, "shared DSP preset roundtrip preserves existing names");
host.SavePreset(importedPreset, remove:true);
host.MoveEffect(other.Manifest.Id, gain.Manifest.Id, true);
other.SetEffect(other.Snapshot() with { Bypass = true });
gain.UpdateInstance("sub1", gain.Snapshot() with { Id = "sub1", Target = "device:sub-dev", Order = 9, Bypass = true });
Check(host.Effects[0] == activeDsp && !other.Dsp!.Matches("ext:test", null, null), "drag reorder and bypass without DLL reload");
// Add an unrelated 3rd DSP and verify subset restore still works without PresetMismatch
var thirdDir = Directory.CreateDirectory(At("third-gain")).FullName;
File.Copy(At("gain/Gain.dll"), Path.Combine(thirdDir, "Gain.dll"));
File.WriteAllText(Path.Combine(thirdDir, "plugin.json"), JsonSerializer.Serialize(gain.Manifest with { Id = "third.gain" }, PluginJson.Default.PluginManifest));
await host.ImportAsync(thirdDir);
var third = host.Slots.Last();
third.State.Target = "device:unrelated";
await third.SetAsync(true);
host.RestorePreset("both");
Check(host.Effects[0] == other.Dsp && other.Dsp!.Matches("ext:test", null, null) &&
    gain.State.Instances?.SingleOrDefault(i => i.Id == "sub1") is { Order: 5, Bypass: false } &&
    third.Dsp!.Matches("device:unrelated", null, "unrelated"),
    "preset restores order, bypass and multi-instances as subset with extra DSP loaded");
// Verify PluginEffects.MatchesSource / MatchesEdge allow fast-path for unrelated apps/edges
Check(!PluginEffects.MatchesSource(host.Effects, "exe:unrelated.exe", null) &&
    !PluginEffects.MatchesEdge(host.Effects, "exe:unrelated.exe", null, "device:other-dev") &&
    PluginEffects.MatchesSource(host.Effects, "ext:test", null) &&
    PluginEffects.MatchesEdge(host.Effects, "exe:unrelated.exe", null, "unrelated"),
    "PluginEffects route matching isolates unrelated routes for audio fast-path");
await host.RemoveAsync(third, deleteData: true);
gain.UpdateInstance("sub1", null);
// Verify 0-instance preset removes extra instances added after saving
host.SavePreset("clean_zero");
gain.UpdateInstance("temp_sub", gain.Snapshot() with { Id = "temp_sub", Target = "device:tmp", Order = 2, Bypass = false });
Check(gain.State.Instances?.Length == 1, "temp child instance added");
host.RestorePreset("clean_zero");
Check((gain.State.Instances?.Length ?? 0) == 0, "0-instance preset cleanly removes later-added child instances");
host.SavePreset("clean_zero", remove: true);
host.SavePreset("both", remove: true);
// Verify ClearDataAsync refuses while enabled/online and succeeds after disable
bool clearBlocked = false;
try { await host.ClearDataAsync(gain); } catch (IOException) { clearBlocked = true; }
Check(clearBlocked, "ClearDataAsync refuses to delete data of enabled/online plugin");
// Audit regression tests: version normalization, case-insensitive capture guard, UpdateInstance param validation,
// mirror-status control, journal ClearLatest, diamond DAG peer depth, PluginPreferences validation
Check(PluginManifest.TryParseVersion("2.20", out var v2) && PluginManifest.TryParseVersion("2.20.0", out var v3) && v2 == v3,
    "TryParseVersion normalizes 2-part and 3-part versions equally");
Check(PluginDsp.IsCaptureTarget("CAPTURE:mic") && PluginDsp.IsCaptureTarget("capture:mic") && !PluginDsp.IsCaptureTarget("device:mic"),
    "IsCaptureTarget matches case-insensitively");
Reject(() => gain.SetEffect(gain.Snapshot() with { Target = "CAPTURE:mic" }), "SetEffect blocks uppercase CAPTURE: target without audio.capture");
Reject(() => gain.UpdateInstance("sub_cap", gain.Snapshot() with { Id = "sub_cap", Target = "CAPTURE:mic" }), "UpdateInstance blocks uppercase CAPTURE: target without audio.capture");
Reject(() => gain.UpdateInstance("sub_bad", gain.Snapshot() with { Id = "sub_bad", Parameters = new() { ["gain"] = "999", ["invert"] = "false" } }), "UpdateInstance rejects out-of-range parameters");
Reject(() => gain.UpdateInstance("sub_unk", gain.Snapshot() with { Id = "sub_unk", Parameters = new() { ["unknown"] = "1", ["invert"] = "false" } }), "UpdateInstance rejects unknown parameters");
gain.Journal.Add("audit-line-1");
gain.Journal.Add("audit-line-2");
gain.Journal.ClearLatest();
Check(gain.Journal.Latest == "" && gain.Journal.Tail().Contains("audit-line-2"), "Journal.ClearLatest clears Latest while keeping history");
var mirrorRead = m with { Permissions = [.. m.Permissions, "control.read"] };
var mirrorAppJson = await host.ControlAsync(mirrorRead, new("control", Verb: "mirror-status", Args: ["app:" + Environment.ProcessId]));
var mirrorPidJson = await host.ControlAsync(mirrorRead, new("control", Verb: "mirror-status", Args: [Environment.ProcessId.ToString()]));
Check(!mirrorAppJson.StartsWith("error:") && mirrorAppJson.Contains("\"Pid\":") &&
    !mirrorPidJson.StartsWith("error:") && mirrorPidJson.Contains("\"Pid\":"),
    "mirror-status executes directly via ProductAudio without isolated_only block");
Check(!host.EnterPeerCall("p0", "p0", out var selfErr) && selfErr == "cycle", "EnterPeerCall rejects self-cycle");
for (int i = 0; i < 7; i++) Check(host.EnterPeerCall("p" + i, "p" + (i + 1), out _), "peer chain step " + i);
Check(host.EnterPeerCall("p0", "p7", out _), "diamond shortcut edge accepted");
Check(host.EnterPeerCall("p7", "p8", out _), "diamond longest chain reaches exact depth 8");
Check(!host.EnterPeerCall("p8", "p9", out var depthErr) && depthErr == "max_depth", "diamond DAG enforces max_depth 8 despite shortcut");
host.ExitPeerCall("p7", "p8");
host.ExitPeerCall("p0", "p7");
for (int i = 6; i >= 0; i--) host.ExitPeerCall("p" + i, "p" + (i + 1));
Reject(() => PluginPreferences.Validate([new("dup.a", [], null, 0, null), new("DUP.A", [], null, 0, null)]),
    "PluginPreferences.Validate rejects case-insensitive duplicate IDs before restart");
Reject(() => PluginPreferences.Validate([new("ok.a", [], null, 0, null, [new("c1", new string('x', 5000), null, 0, false, [])])]),
    "PluginPreferences.Validate rejects oversized instance target");
#if SONICROUTE_PHONE
var relLevel = AudioGroups.ExternalLevel("release-test");
Check(relLevel.Release != null, "ExternalLevel wires Release callback for non-grouped external teardown");
relLevel.Release!.Invoke();
#endif
#if SONICROUTE_PHONE
var external = new SonicRoute.AndroidAudio.AndroidPcmSource { GroupLevel = AudioGroups.ExternalLevel("test") };
float[] dry = [.8f,.8f];
external.Write(dry);
Check(external.LastPeak == .2f && dry[0] == .8f, "external DSP chain runs once and preserves dry decoder buffer");
other.State.Edge = "only";
await other.SetAsync(true);
external.OutputId = "other";
external.Write(dry);
Check(external.LastPeak == .4f, "DSP on one external edge cannot affect a sibling");
external.OutputId = "only";
external.Write(dry);
Check(external.LastPeak == .2f, "source and selected output effects compose");
#endif
other.SetDspOrder(1);
Check(host.Effects.SequenceEqual([activeDsp, other.Dsp!]) && activeDsp == gain.Dsp, "hot DSP order without reload");
await host.RemoveAsync(other);
var hybridPath = Directory.CreateDirectory(At("hybrid")).FullName;
foreach (var item in Directory.EnumerateFiles(At("probe"))) File.Copy(item, Path.Combine(hybridPath, Path.GetFileName(item)));
File.Copy(At("gain/Gain.dll"), Path.Combine(hybridPath,"Gain.dll"));
var combined = m with { Id = "test.hybrid", Runtime = "hybrid", DspEntry = "Gain.dll",
    Nodes = [.. m.Nodes, new("fx","audio_dsp","Gain")], Permissions = [.. m.Permissions, "audio_dsp"] };
File.WriteAllText(Path.Combine(hybridPath, "plugin.json"),JsonSerializer.Serialize(combined,PluginJson.Default.PluginManifest));
await host.ImportAsync(hybridPath);
var hybrid = host.Slots.Single(s => s.Manifest.Id == combined.Id);
await hybrid.SetAsync(true);
await Until(() => hybrid.Online && host.Effects.Contains(hybrid.Dsp!), "hybrid process registers alongside own DSP");
var patch = new PluginFrame("dsp.set", Parameters: new() { ["gain"]="25" }, Ui: JsonElement.Parse("""{"bypass":true,"order":-2}"""));
var changed = await host.DspAsync(hybrid, hybrid.Session!, patch, default);
Check(PluginHost.Reply(patch, changed).Ok && host.Effects.First() == hybrid.Dsp && hybrid.State.DspBypass &&
    hybrid.Dsp!.Display(0) == "25" && host.Files.Load(combined.Id).Approval == null, "hybrid DSP patch with crash guard");
Check(await host.DspAsync(hybrid,hybrid.Session!,patch with { Node="foreign" },default) == "error: denied" &&
    JsonElement.Parse(await host.DspAsync(hybrid,hybrid.Session!,new("dsp.curve"),default))[1].GetSingle() == .25f &&
    await host.DspAsync(hybrid,hybrid.Session!,new("dsp.reset"),default) == "true",
    "own DSP only, native curve readback and dsp.reset");
var hybridPresetRead = hybrid.Manifest with { Permissions = [.. hybrid.Manifest.Permissions, "control.read", "control.write"] };
var hybridPresetSlot = hybrid;
Check(await host.DspAsync(hybridPresetSlot, hybrid.Session!, new("dsp.presets"), default) == "error: denied", "dsp.presets requires control.read");
var extra = patch with { Stream = "monitor", Ui = JsonElement.Parse("""{"bypass":false,"order":3}""") };
await host.DspAsync(hybrid,hybrid.Session!,extra,default);
var monitor = hybrid.Instance("monitor")!;
Check(monitor != hybrid.Dsp && host.Effects.Contains(monitor) && host.Files.Load(combined.Id).Instances?.Length == 1,
    "independent DSP instance ordered and persisted");
Reject(() => monitor.Automate([new("gain", [[0,1],[0,2]])]),"reject nonmonotonic envelope");
Reject(() => monitor.Automate([new("gain", [[0,1],[1,102]])]),"reject envelope outside exported limits");
await host.DspAsync(hybrid,hybrid.Session!,new("dsp.automate",Stream:"monitor",
    Ui:JsonElement.Parse("""[{"key":"gain","points":[[0,40],[500,40]]}]""")),default);
float[] block = [.5f,.5f];
monitor.Apply(block,2);
Check(Math.Abs(block[0]-.2f)<.0001f && hybrid.Dsp!.Display(0)=="25" &&
    JsonElement.Parse(monitor.Readback(false,0))[0].GetInt32()==40, "automation and readback isolated from main DSP");
Check(await host.DspAsync(hybrid,hybrid.Session!,new("dsp.remove",Stream:"monitor"),default)=="true" &&
    !host.Effects.Contains(monitor), "instance removal detaches only one stream");
await host.RemoveAsync(hybrid);
Check(host.Effects.SequenceEqual([activeDsp]) && hybrid.Session == null, "hybrid stops both halves");
Check(activeDsp.Fields is [{ Key: "gain" }, { Type: "bool" }] && activeDsp.Preview is { IsValueCreated: false },
    "DLL metadata creates native fields without sampling hidden curves");
Check(await activeDsp.Preview!.Value is [0f, .5f], "native response curve");
Reject(() => gain.Configure(activeDsp.Fields[0], "101"), "reject out of range DSP parameter");
Check(!gain.Configure(activeDsp.Fields[0], "25") && gain.Dsp == activeDsp && await activeDsp.Preview!.Value is [0f, .25f],
    "hot snapshot changes curve without reloading DLL");
var unaligned = Enumerable.Repeat(.5f, 4100).ToArray();
activeDsp.Apply(unaligned.AsSpan(1, 4098), 5);
Check(!activeDsp.Bypassed && unaligned[0] == .5f && unaligned[^1] == .5f && unaligned[1..^1].All(f => f == .125f),
    "64-byte aligned multi-block processing with unaligned input and stereo tail");
gain.Configure(activeDsp.Fields[1], "true");
activeDsp.Apply(audio, 5);
Check(audio[0] == .25f && audio[1] == -.25f, "boolean parameter reaches callback");
await gain.SetAsync(true);
Check(gain.Dsp!.Display(0) == "25" && gain.Dsp.Display(1) == "true", "parameters retained on restart");
Check(host.Files.Load(gain.Manifest.Id).Approval == null, "DLL crash restart guard");
await gain.SetAsync(false, shutdown: true);
Check(host.Files.Load(gain.Manifest.Id).Approval != null, "healthy DSP authorization restored on clean exit");
await gain.SetAsync(false);
foreach (int stream in new[] { 0, 1, 2 })
{
    using var dsp = new PluginDsp(At("gain/Fault.dll"), new() { Target = "group:test", Edge = "device" });
    Check(PluginEffects.Delay([dsp], null, "group:test", "device") == 144 &&
        PluginEffects.Delay([dsp], null, "group:test", "other") == 0, "bound latency only");
    dsp.Apply(audio, stream);
    Check(dsp.Bypassed && audio[0] == .25f && PluginEffects.Delay([dsp], null, "group:test", "device") == 0,
        "dry fallback for nonfinite / overrun / error " + stream);
}
// Lifecycle.dll: sr_set_paths_v1 before sr_init_v1, pooled sr_telemetry_v1, soft vs hard overrun tolerance, sr_shutdown_v1
var lifeDataDir = Directory.CreateDirectory(At("life-data")).FullName;
using (var life = new PluginDsp(At("gain/Lifecycle.dll"), new(), packageDirectory: At("gain"), dataDirectory: lifeDataDir))
{
    Check(File.Exists(Path.Combine(lifeDataDir, "init_paths.txt")) &&
        File.ReadAllText(Path.Combine(lifeDataDir, "init_paths.txt")) == At("gain"),
        "sr_set_paths_v1 injects package and data paths before sr_init_v1");
    for (int t = 1; t <= 30; t++)
    {
        var tel = JsonElement.Parse(life.Readback(false, 0));
        if (tel.GetProperty("paths").GetInt32() != 1 || tel.GetProperty("calls").GetInt32() != t)
            throw new Exception("telemetry mismatch at " + t);
    }
    Check(true, "pooled sr_telemetry_v1 stable across 30 readbacks");
    // 2 consecutive soft overruns (~3ms) drop wet block without permanent bypass
    float[] dryCheck = [.4f, -.4f];
    life.Apply(dryCheck, 10);
    Check(!life.Bypassed && dryCheck[0] == .4f, "1st soft overrun dry-falls-back without bypass");
    life.Apply(dryCheck, 10);
    Check(!life.Bypassed && dryCheck[0] == .4f, "2nd soft overrun dry-falls-back without bypass");
    // Clean block resets soft overrun streak
    life.Apply(dryCheck, 0);
    Check(!life.Bypassed && MathF.Abs(dryCheck[0] - .2f) < 1e-6f, "clean block processes and resets soft overrun counter");
    // 3 consecutive soft overruns permanently bypass
    dryCheck = [.4f, -.4f];
    life.Apply(dryCheck, 10);
    life.Apply(dryCheck, 10);
    Check(!life.Bypassed, "2 overruns after reset still not bypassed");
    life.Apply(dryCheck, 10);
    Check(life.Bypassed && life.FaultReason == "deadline" && dryCheck[0] == .4f, "3 consecutive soft overruns permanently bypass");
}
Check(File.Exists(Path.Combine(lifeDataDir, "shutdown_ok.txt")) &&
    File.ReadAllText(Path.Combine(lifeDataDir, "shutdown_ok.txt")) == "clean",
    "sr_shutdown_v1 invoked before FreeLibrary");
using (var hardLife = new PluginDsp(At("gain/Lifecycle.dll"), new(), packageDirectory: At("gain"), dataDirectory: lifeDataDir))
{
    float[] hardBuf = [.4f, -.4f];
    hardLife.Apply(hardBuf, 11);
    Check(hardLife.Bypassed && hardLife.FaultReason == "deadline" && hardBuf[0] == .4f,
        "hard overrun (>=15ms) bypasses immediately on first call");
}
Directory.CreateDirectory(At("stall"));
File.Copy(At("gain/Fault.dll"), At("stall/Fault.dll"));
File.WriteAllText(At("stall/plugin.json"), File.ReadAllText(At("gain/plugin.json"))
    .Replace("example.gain", "test.stall").Replace("Gain.dll", "Fault.dll"));
await host.ImportAsync(At("stall"));
var stalled = host.Slots.Last();
await stalled.SetAsync(true);
var callback = stalled.Dsp!;
using (var entered = new EventWaitHandle(false, EventResetMode.ManualReset))
{
    var run = Task.Run(() => callback.Apply(audio, entered.SafeWaitHandle.DangerousGetHandle().ToInt64()));
    Check(entered.WaitOne(3000), "native callback entered");
    await stalled.SetAsync(false, shutdown: true);
    Check(!run.IsCompleted && callback.Bypassed && host.Files.Load(stalled.Manifest.Id).Approval == null,
        "stalled DLL retained without next-start authorization");
    Reject(() => new PluginDsp(Path.Combine(stalled.DirectoryPath, "Fault.dll"), new()).Dispose(),
        "reinitializing quarantined DLL refused");
    await run;
}
// Verify quarantining a child DSP instance protects parent Dispose from calling sr_shutdown_v1 / FreeLibrary
Directory.CreateDirectory(At("stall-child"));
File.Copy(At("gain/Fault.dll"), At("stall-child/Fault.dll"));
var childFaultPath = At("stall-child/Fault.dll");
var parentDsp = new PluginDsp(childFaultPath, new());
var childDsp = new PluginDsp(childFaultPath, new(), parentDsp, "sub");
using (var childEntered = new EventWaitHandle(false, EventResetMode.ManualReset))
{
    var childRun = Task.Run(() => childDsp.Apply(audio, childEntered.SafeWaitHandle.DangerousGetHandle().ToInt64()));
    Check(childEntered.WaitOne(3000), "child DSP callback entered");
    childDsp.Dispose();
    Check(PluginDsp.IsQuarantined(childFaultPath), "stalled child DSP quarantines DLL path");
    parentDsp.Dispose();
    Check(!childRun.IsCompleted && PluginDsp.IsQuarantined(childFaultPath), "parent DSP skips FreeLibrary/shutdown while child callback is quarantined");
    await childRun;
}
Directory.CreateDirectory(At("broken"));
File.WriteAllBytes(At("broken/Probe.exe"), [0,1,2]);
File.Copy(At("probe/plugin.json"), At("broken/plugin.json"));
File.WriteAllText(At("broken/plugin.json"), File.ReadAllText(At("broken/plugin.json")).Replace(m.Id, "example.broken"));
await host.ImportAsync(At("broken"));
var failing = host.Slots.Last();
await failing.SetAsync(true);
// The discovery marker is removed after the atomic state replacement has finished.
await Until(() => !failing.Enabled && !File.Exists(Path.Combine(host.Files.Enabled, failing.Manifest.Id)),
    "three launch failures persistently trip");
var trip = host.Files.Load(failing.Manifest.Id);
Check(trip.Approval == null && trip.Tripped && !string.IsNullOrEmpty(trip.LastError), "tripped state and error survive reopening");
await failing.SetAsync(false);
Check(!host.Files.Load(failing.Manifest.Id).Tripped, "manual disable clears trip indicator");
using (var safe = new PluginHost(At("safe"), new ProductAudio(), _ => throw new Exception(), safeMode: true))
{
    foreach (var id in new[] { safe.Files.Import(archivePath).Id, safe.Files.Import(At("gain")).Id })
        safe.Files.Save(id, new() { Approval = safe.Files.Digest(id) });
    await safe.RestoreAsync();
    Check(safe.Slots.Length == 0, "safe startup skips discovery");
    await safe.RestoreAsync(browse: true);
    Check(safe.Slots.Length == 2 && safe.Slots.All(s => s.Enabled && s.Session == null && s.Dsp == null),
        "safe browsing loads neither approved EXE nor DLL");
    foreach (var slot in safe.Slots)
    {
        try { await slot.SetAsync(true); throw new Exception("safe mode allowed restart"); }
        catch (InvalidOperationException) { }
        Check(safe.Files.Load(slot.Manifest.Id).Approval != null, "safe mode preserves approval " + slot.Manifest.Id);
        await slot.SetAsync(false);
        Check(safe.Files.Load(slot.Manifest.Id).Approval == null, "safe mode permits recovery " + slot.Manifest.Id);
    }
}
string listing = """
    {"id":"demo","name":"Demo","summary":"Test","repo":"https://github.com/example/Plugins","category":"utilities",
     "runtime":"process","editions":["Lite","Full"],"minHostVersion":"2.20","permissions":["control.read"],
     "releases":[{"version":"1.3","arch":"any","url":"https://github.com/example/Plugins/releases/download/demo-v1.3/Demo.srplugin",
       "sha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}]}
    """;
var asset = PluginCatalog.Parse(JsonElement.Parse(listing), "demo")!.Assets.Single();
Check(asset.IsNewer("1.2") && !asset.IsNewer("1.3.0"), "catalog version comparison");
Reject(() => PluginCatalog.Parse(JsonElement.Parse(listing.Replace("example/Plugins/releases", "other/Plugins/releases")), "demo"),
    "catalog rejects foreign release repository");
Reject(() => asset.CheckManifest(m), "catalog refuses a different package identity");
Reject(() => asset.CheckManifest(m with { Id = "demo", Version = "1.3", Permissions = ["control.write"] }),
    "catalog refuses permissions not listed");
Console.WriteLine($"PASS {count} offline plugin checks");

if (Environment.GetEnvironmentVariable("SR_VERIFY_PLUGIN_CATALOG") is { Length: > 0 } registry)
{
    using var sandbox = new PluginHost(At("catalog"), new ProductAudio(), _ => throw new Exception(), safeMode:true);
    var entries = await PluginCatalog.BrowseAsync(default);
    foreach (var id in new[] { "audio.replay", "endpoint.mirror.tap" })
    {
        var file = Path.Combine(registry, "plugins", id, "entry.json");
        var known = PluginCatalog.Parse(JsonElement.Parse(File.ReadAllBytes(file)), id)!.Assets[0];
        var live = entries.Single(e => e.Id == id).Assets[0];
        Check(known.Digest == live.Digest && known.Url == live.Url, "local and remote asset agree " + id);
        var importedPackage = await PluginCatalog.DownloadAsync(sandbox, live, default);
        Check(importedPackage.Imported == 1 && sandbox.Slots.Single(s => s.Manifest.Id == id) is { Enabled:false, Online:false },
            "verified official package imported without activation " + id + " v" + live.Version);
    }
}

sealed class TestDeviceWatch : IDisposable
{
    internal SonicRoute.Native.Audio.Notice? Notice;
    internal IDisposable Listen(Action changed)
    {
        if (Notice != null) throw new InvalidOperationException("duplicate subscription");
        Notice = new(changed);
        return this;
    }
    public void Dispose() { Notice?.Stop(); Notice = null; }
}

sealed class TestOwner : IMainThread
{
    public bool TryPost(Action work) => false;
    public bool PostContinuation(Action work) => false;
    public IDisposable ScheduleOnce(TimeSpan delay, Action work) => throw new InvalidOperationException();
}
