using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using SonicRoute;
using SonicRoute.AirPlay;
using SonicRoute.AndroidAudio;
using SonicRoute.Core;
using SonicRoute.Core.Models;
using SonicRoute.Native.Product;
using SonicRoute.Native.Audio;
using SonicRoute.Native.Product.Views;

if (args is ["--adb-pairing", var pairingRoot])
{
    await CheckPhonePairingAsync(Path.GetFullPath(pairingRoot));
    Console.WriteLine("PASS 6 PhonePreview pairing checks with a loopback ADB daemon");
    return;
}

static async Task CheckPhonePairingAsync(string root)
{
    if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("Use an empty test directory.");
    Directory.CreateDirectory(root);
    Environment.SetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY", root);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var ct = deadline.Token;
    await using var server = new FakeAdbServer { WirelessPairing = true, FailNextPair = "Wrong pairing code" };
    using var phone = new PhonePreview(root, null!, new PlaybackFixtureThread(), new AppConfig(), adbFixture: new AdbSocketClient(server.EndPoint));
    const string address = "192.168.1.20:37000";
    var request = phone.CapturePairing();
    var stages = new List<string>();
    void Progress(AndroidPairingResult? result) => stages.Add(result == null ? "pair" : "connect");
    Task Pair(CancellationToken token, Action<AndroidPairingResult?> progress) =>
        phone.PairAsync(request, address, "012 345", new HashSet<string>(), true, progress, token);
    try { await Pair(ct, Progress); throw new Exception("Wrong code accepted"); }
    catch (IOException ex) when (AndroidError.TryGetCode(ex, out var code) && code == AndroidErrorCode.PairWrongPassword) { }
    Check(stages.SequenceEqual(["pair"]) && phone.Store.Profile.LastDevice == null, "rejected pairing has no admission");
    using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct))
    {
        try
        {
            await Pair(cancel.Token, paired => { if (paired != null) cancel.Cancel(); });
            throw new Exception("Cancellation ignored");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    }
    Check(phone.Store.Profile.LastDevice == null && !server.Requests.Any(r => r.StartsWith("host:connect:")),
        "cancel between pairing and connection leaves no saved device or connect request");
    stages.Clear();
    await Pair(ct, Progress);
    await phone.Store.FlushAsync();
    var profile = phone.Store.Profile;
    Check(stages.SequenceEqual(["pair", "connect"]) && profile.LastDevice?.HardwareId == "HW-FAKE-01"
        && phone.Connections.Get(profile.LastDevice).Adb?.State == "device", "retry completes and exposes the live ADB attachment");
    var persisted = new AndroidPhoneStore(phone.Store.FilePath, () => "Phone").Profile;
    Check(persisted.LastWirelessAddress == "192.168.1.20:41234" && persisted.LastDevice?.HardwareId == "HW-FAKE-01"
        && server.Requests.Where(r => r.StartsWith("host:connect:")).SequenceEqual(["host:connect:192.168.1.20:41234"]),
        "only the verified connect port is dialed and persisted");
    phone.Store.SetAdbWirelessPairingRequired(profile.Id, true, request.Management);
    Check(!phone.Store.Profile.AdbWirelessPairingRequired, "a previous reconnect failure cannot revoke fresh pairing");
    int attempts = server.Requests.Count(r => r.StartsWith("host:pair:"));
    try { await Pair(ct, Progress); throw new Exception("Old request was reused"); }
    catch (OperationCanceledException) { }
    Check(server.Requests.Count(r => r.StartsWith("host:pair:")) == attempts, "obsolete pairing is rejected before transmission");
}

if (args is ["--system-app", var appRoot])
{
    await SystemAppChecks.RunAsync(Path.GetFullPath(appRoot));
    return;
}

if (args is ["--frames"])
{
    CheckFrames();
    return;
}

if (args is ["--presentation", var presentationRoot])
{
    Environment.SetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY", Path.GetFullPath(presentationRoot));
    CheckPresentation();
    return;
}

if (args is ["--relay", var relayRoot])
{
    await CheckRelayAsync(relayRoot);
    return;
}

if (args is ["--probe-uri", var relayUri])
{
    Check(WindowsLinkRelayTransport.TryParseConnectionUri(relayUri, out var cfg), "parse sr-relay:// URI from relay.py");
    var probe = await WindowsLinkRelayTransport.ProbeAsync(cfg.Endpoint, cfg.Token, cfg.CertificateFingerprint, CancellationToken.None);
    Check(probe.Status == WindowsLinkRelayProbeStatus.Ok, $"C# probe against Python relay.py failed: {probe.Status}");
    string idA = new('1', 64), idB = new('2', 64);
    var tListen = WindowsLinkRelayTransport.ConnectAsync(cfg.Endpoint, cfg.Token, idB, idA, outgoing: false, CancellationToken.None, cfg.CertificateFingerprint);
    var tDial = WindowsLinkRelayTransport.ConnectAsync(cfg.Endpoint, cfg.Token, idA, idB, outgoing: true, CancellationToken.None, cfg.CertificateFingerprint);
    using var connListen = await tListen;
    using var connDial = await tDial;
    byte[] ping = "ping-from-csharp"u8.ToArray(), recv = new byte[ping.Length];
    await connDial.Stream.WriteAsync(ping);
    await connListen.Stream.ReadExactlyAsync(recv);
    Check(recv.SequenceEqual(ping), "cross-language C# <-> Python relay.py payload round-trip");
    Console.WriteLine($"PASS cross-language C# <-> Python relay.py (--init pinned self-signed cert + passphrase + probe {probe.LatencyMs}ms + full DIAL/LISTEN tunnel)");
    return;
}

if (args is ["--bluetooth", var bluetoothRoot])
{
    await BluetoothChecks.RunAsync(bluetoothRoot);
    return;
}

if (args.FirstOrDefault() == "--files")
{
    await WindowsFileChecks.RunAsync(args[1]);
    return;
}

if (args.FirstOrDefault() is "--receive-only" or "--receive-only-node")
{
    await CheckReceiveOnly(args);
    return;
}

if (args.FirstOrDefault() is "--system-audio" or "--system-audio-node")
{
    await CheckSystemAudioAsync(args);
    return;
}

if (args.Length is not (2 or 3 or 5 or 6) || args.Length == 6 && args[5] != "--mute-fixture-session")
    throw new ArgumentException("Supply a private output directory, AudioProbe, and optionally the source endpoint name followed by two receiver endpoint names.");

string root = Path.GetFullPath(args[0]);
if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
    throw new IOException("Use an empty test directory.");
Directory.CreateDirectory(root);
Environment.SetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY", Path.Combine(root, "config"));
Environment.SetEnvironmentVariable("SONICROUTE_CANDIDATE_METRICS", "1");
var leftConfig = new AppConfig();
var rightConfig = new AppConfig();
await using var fakeAdb = args.Length >= 5 ? new FakeAdbServer() : null;
using var phone = fakeAdb == null ? null : new PhonePreview(Path.Combine(root, "phone"), null!,
    new PlaybackFixtureThread(), rightConfig, adbFixture: new AdbSocketClient(fakeAdb.EndPoint));
if (phone != null)
{
    using var discovery = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    var device = (await phone.Discovery.ReadAsync(discovery.Token)).Single(item => item.State == "device");
    phone.Store.RememberDevice(device);
    phone.Connections.ObserveCurrent();
}
using var leftAudio = new ProductAudio();
using var rightAudio = new ProductAudio();
string leftPath = Path.Combine(root, "left");
string rightPath = Path.Combine(root, "right");
string receiverSettings = Path.Combine(rightPath, "android-audio.json");
var preferences = new AndroidAudioSettingsStore(receiverSettings);
await using var left = new WindowsLink(leftPath, leftAudio, leftConfig);
await using var right = new WindowsLink(rightPath, rightAudio, rightConfig, preferences);

CheckFrames();
await CheckPreferenceIdentityAsync(Path.Combine(root, "identity.json"));
Check(!left.Enabled && !right.Enabled && !left.Listening && !right.Listening, "default off");
left.Rename("Windows Link fixture A");
right.Rename("Windows Link fixture B");
await left.SetEnabledAsync(true);
await right.SetEnabledAsync(true);
await Task.WhenAll(left.FindAsync(), right.FindAsync());
await Until(() => left.Nearby.Any(device => device.Name == right.Name) &&
    right.Nearby.Any(device => device.Name == left.Name), "both IPv4 UDP discoveries");
var a = right.Nearby.Single(device => device.Name == left.Name);
var b = left.Nearby.Single(device => device.Name == right.Name);
Check(a.Id != b.Id, "distinct CNG identities");
Console.WriteLine($"PASS LAN discovery A={a.Endpoint} B={b.Endpoint}");

var declined = left.PairAsync(b.Id);
await Until(() => left.Pairing != null && right.Pairing != null, "decline prompts");
right.Pairing!.Decision.TrySetResult(false);
try { await declined; throw new InvalidOperationException("Decline was accepted."); }
catch (Exception error) when (error is OperationCanceledException or IOException) { }
await Until(() => left.Pairing == null && right.Pairing == null, "decline cleanup");
Check(left.Devices.Length == 0 && right.Devices.Length == 0, "decline leaves no trust");
Console.WriteLine("PASS pair rejection leaves both profiles untrusted");

var pairA = left.PairAsync(b.Id);
var pairB = right.PairAsync(a.Id);
await Until(() => left.Pairing is { } x && right.Pairing is { } y && x.Code == y.Code, "simultaneous pairing agreement");
var first = left.Pairing!;
var second = right.Pairing!;
Check(first.Code.Length == 8 && first.Code.All(char.IsAsciiDigit), "eight decimal digits");
first.Decision.TrySetResult(true);
await Task.Delay(200);
Check(left.Connected(b.Id) == null && right.Connected(a.Id) == null, "one decision cannot authorize a peer");
second.Decision.TrySetResult(true);
try { await Task.WhenAll(pairA, pairB); } catch (IOException) { } // Losing simultaneous dial may end before the elected connection.
await Until(() => left.Connected(b.Id) != null && right.Connected(a.Id) != null, "one authenticated connection per side");
Check(left.Devices is [{ Route: WindowsLinkRoute.Lan }] && right.Devices is [{ Route: WindowsLinkRoute.Lan }],
    "one paired identity per side, reporting the actual LAN route");
Console.WriteLine("PASS simultaneous mTLS pairing, eight-digit compare, dual confirmation and persisted trust");

var remote = right.Connected(a.Id)!;
leftConfig.AppNames["AudioProbe"] = "Windows Link PCM fixture";
var outputEndpoints = ProductAudio.Devices(Flow.Render);
var testEndpoint = args.Length >= 3
    ? outputEndpoints.Single(item => item.Name.Contains(args[2], StringComparison.OrdinalIgnoreCase))
    : outputEndpoints.FirstOrDefault(item => item.Id == ProductAudio.DefaultId(Flow.Render, Role.Multimedia));
string fixtureDefault = ProductAudio.DefaultId(Flow.Render, Role.Multimedia);
if (args.Length >= 5) Check(testEndpoint?.Id != fixtureDefault, "choose a non-default source endpoint");
Console.WriteLine($"DETAIL source_endpoint={testEndpoint?.Name}; active={string.Join(" | ", outputEndpoints.Select(e => e.Name))}");
string[] fixtureOutputs = outputEndpoints.OrderByDescending(ep => ep.Name.Contains("Steam Streaming", StringComparison.OrdinalIgnoreCase))
    .ThenByDescending(ep => ep.Name.Contains("Sonar", StringComparison.OrdinalIgnoreCase)).Select(ep => ep.Id).Take(2).ToArray();
var fixture = new ProcessStartInfo(Path.GetFullPath(args[1]))
{
    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, CreateNoWindow = true
};
fixture.ArgumentList.Add("--source");
fixture.ArgumentList.Add("512");
if (testEndpoint != null) fixture.ArgumentList.Add(testEndpoint.Id);
using var tone = Process.Start(fixture) ?? throw new IOException("Could not start AudioProbe.");
try
{
    Check(await tone.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)) == "READY", "WASAPI render started");
    remote.SelectCatalog(true);
    await Until(() => remote.Apps.Any(app => app.Name == "Windows Link PCM fixture" && app.CanCapture), "render-ready fixture appears in Quick Panel catalog");
    var app = remote.Apps.Single(app => app.Name == "Windows Link PCM fixture");
    Check(app.CanCapture, "capture capability");
    int changes = 0;
    void Changed() => Interlocked.Increment(ref changes);
    right.SourcesChanged += Changed;
    using var receiverBridge = new ExternalAudioBridge(() => phone, () => phone ?? throw new InvalidOperationException(), () => null, Changed,
        preferences: preferences)
        { Windows = right };
    rightAudio.ExternalAudio = receiverBridge;
    var original = leftAudio.Apps().Single(audio => audio.ProcessId == tone.Id);
    var originalVolume = leftAudio.Volume(original);
    var originalOutput = leftAudio.GetSelectedOutputs(original);
    try
    {
        await remote.StartReceivingAsync(app, shared: false);
        throw new InvalidOperationException("Exclusive mode would have altered an unverified source.");
    }
    catch (WindowsLinkException error) when (error.Result == WindowsLinkResult.ExclusiveUnavailable) { }
    Check(!right.Sources.Any() && !SonicRoute.LocalAppOutputMirrors.HasActiveRoutes
        && rightAudio.Apps(includeOfflineExternal: true, refresh: false).All(item => !item.IsExternal)
        && preferences.ExternalAudio.Count == 0, "catalog and rejected requests leave no app card or preference");

    await SonicRoute.LocalAppOutputMirrors.SetExtraOutputsAsync(tone.Id, [AudioService.SystemDefaultDeviceId]);
    await Until(() => SonicRoute.LocalAppOutputMirrors.Status(tone.Id).CapturedFrames > 0, "local mirror captures independently");
    var existingCapture = SonicRoute.LocalAppOutputMirrors.Status(tone.Id);
    var selectedWithMirror = leftAudio.GetSelectedOutputs(original);
    var firstStart = remote.StartReceivingAsync(app, shared: true);
    Check(ReferenceEquals(firstStart, remote.StartReceivingAsync(app, shared: true)), "repeat start shares completion even while pending");
    await firstStart;
    var sink = right.Sources.Single();
    var card = rightAudio.Apps(includeOfflineExternal: true, refresh: false).Single(item => item.IsExternal);
    Check(card.ProcessId == 0 && card.ExternalSourceId == sink.Id && card.ExternalPreferenceKey == sink.PreferenceKey &&
        card.Label == app.Name && card.SourceLabel!.Contains(remote.Name, StringComparison.Ordinal)
        && rightAudio.Apps().Count(item => item.Identity == card.Identity) == 1, "one live card in both product app snapshots with no local PID");
    Check(rightAudio.ReadRoute(card, Flow.Capture) == null, "the external card has no native microphone");
    Check((receiverBridge.GetPhoneOutputs(card).Length > 0) == (phone != null),
        "the external card exposes only connected phone targets");
    Check(rightAudio.Apps().Any(item => item.ProcessId == tone.Id), "the fixture local process remains separately visible");
    await Until(() => receiverBridge.GetExternalIcon(card) is { Width: > 0, Height: > 0 }, "real application icon reaches the common bridge");
    remote.SelectCatalog(false);
    leftConfig.AppNames["AudioProbe"] = "Windows Link updated PCM fixture";
    left.Catalog.SettingsChanged();
    await Until(() => rightAudio.Apps().Any(item => item.ExternalSourceId == sink.Id && item.Label == "Windows Link updated PCM fixture"),
        "active source name updates with its companion hidden");
    leftConfig.AppNames["AudioProbe"] = app.Name;
    left.Catalog.SettingsChanged();
    await Until(() => rightAudio.Apps().Any(item => item.ExternalSourceId == sink.Id && item.Label == app.Name),
        "active source retains its session through metadata changes");
    rightConfig.HiddenPanelApps.Add(card.ProcessName!);
    Check(!receiverBridge.IsQuickPanelSourceVisible(card, rightConfig) && rightAudio.Apps().Any(item => item.Identity == card.Identity),
        "existing visibility control hides the panel row while preserving the Apps entry");
    rightConfig.HiddenPanelApps.Clear();
    Console.WriteLine("PASS shared app catalog identity, visibility, source metadata, real icon and capability filtering");
    var pcm = sink.Playback.Pcm ?? throw new InvalidOperationException("Receiver output not ready.");
    var warmup = Stopwatch.StartNew();
    float maxPeak = 0;
    while (warmup.Elapsed < TimeSpan.FromSeconds(2) && maxPeak <= 0.0001f)
    {
        maxPeak = Math.Max(maxPeak, receiverBridge.ReadPeak(sink.Id).Peak);
        await Task.Delay(30);
    }
    var captured = SonicRoute.LocalAppOutputMirrors.Status(tone.Id);
    Console.WriteLine($"DETAIL source_volume={originalVolume.Percent} mute={originalVolume.Muted} source_peak={leftAudio.ReadPeaks([tone.Id]).GetValueOrDefault(tone.Id):F6} captured={captured.CapturedFrames} wrote={pcm.SamplesWritten} read={pcm.SamplesConsumed} signal={pcm.NonSilentSamplesWritten} raw_peak={pcm.LastPeak:F6} meter_peak={maxPeak:F6}");
    Check(pcm.SamplesWritten > 0 && pcm.SamplesConsumed > 0 && pcm.NonSilentSamplesWritten > 0 && maxPeak > 0.0001f,
        "real non-silent PCM arrives, feeds WASAPI and updates the receiver meter");
    Check(receiverBridge.ReadPeak(sink.Id, consume: false).Peak > 0 && receiverBridge.ReadPeak(sink.Id).Peak > 0,
        "the canvas does not consume the quick panel's meter data");
    if (args.Length >= 5)
    {
        foreach (string name in args[3..5])
        {
            var selectedEndpoint = outputEndpoints.Single(item => item.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
            Check(selectedEndpoint.Id != testEndpoint?.Id && selectedEndpoint.Id != fixtureDefault,
                "choose a distinct non-default receive endpoint");
            float before = await WindowsLinkRenderChecks.MeasureToneAsync(selectedEndpoint.Id, 250);
            Check(before < 0.0005f, $"{selectedEndpoint.Name} already carries the source tone before routing: {before:F6}");
            var applied = await rightAudio.SetExternalOutputsAsync(card, [selectedEndpoint.Id], selectedEndpoint.Id);
            Check(applied.Text == "ok", $"{selectedEndpoint.Name}: {applied.Text}");
            float active = await WindowsLinkRenderChecks.MeasureToneAsync(selectedEndpoint.Id, 700);
            Console.WriteLine($"DETAIL receiver_endpoint={selectedEndpoint.Name}; before400Hz={before:F6}; active400Hz={active:F6}");
            if (active < 0.0005f) Console.WriteLine(WindowsLinkRenderChecks.DescribePlayback(selectedEndpoint.Id));
            Check(active >= 0.0005f && right.Sources.Single().Stream == sink.Stream,
                "known PCM reaches the selected non-default endpoint without reconnecting");
            bool isolateSession = args.Length == 6 && name == args[4];
            if (isolateSession)
            {
                bool originalMute = WindowsLinkRenderChecks.FixtureSessionMute(selectedEndpoint.Id, true);
                try
                {
                    float after = await WindowsLinkRenderChecks.MeasureToneAsync(selectedEndpoint.Id, 650);
                    Console.WriteLine($"DETAIL receiver_endpoint={selectedEndpoint.Name}; unrelatedSessionMuted400Hz={after:F6}; sourcePeak={pcm.LastPeak:F6}; consumed={pcm.SamplesConsumed}");
                    if (after < 0.0005f) Console.WriteLine(WindowsLinkRenderChecks.DescribePlayback(selectedEndpoint.Id));
                    Check(after >= 0.0005f, "the Windows Link stream uses a separate render session");
                    Check(WindowsLinkRenderChecks.FixtureSessionMute(selectedEndpoint.Id), "the unrelated session remains muted");
                }
                finally { WindowsLinkRenderChecks.FixtureSessionMute(selectedEndpoint.Id, originalMute); }
            }
        }
        Check((await rightAudio.SetExternalOutputsAsync(card, [AudioService.SystemDefaultDeviceId])).Text == "ok",
            "return to the initial route before running the rest of the suite");
        Console.WriteLine("PASS non-default sender and live switching between two explicit receiver endpoints, verified by endpoint loopback");
    }
    if (fakeAdb != null && phone != null)
    {
        string speaker = receiverBridge.GetPhoneOutputs(card, includeCurrent: true).Single(endpoint =>
            AndroidOutputIdentity.TryParseDeviceId(endpoint.Id, out _, out var key) && key == "speaker").Id;
        string systemDefault = AudioService.SystemDefaultDeviceId;
        bool PhoneHasSound(int offset = 0)
        {
            byte[] data = fakeAdb.ReceivedFor("speaker");
            if (data.Length - offset < 2) return false;
            return MemoryMarshal.Cast<byte, short>(data.AsSpan(offset)).ContainsAnyExceptInRange((short)-32, (short)32);
        }
        var mirror = await rightAudio.SetExternalOutputsAsync(card, [systemDefault, speaker], systemDefault);
        Check(mirror.Text == "ok", "attach the verified ADB speaker as an additional output: " + mirror.Text);
        await Until(() => PhoneHasSound(), "the existing ADB playback helper receives Windows Link PCM");
        var single = await rightAudio.SetExternalOutputsAsync(card, [speaker], speaker);
        Check(single.Text == "ok" && rightAudio.ReadRoute(card, Flow.Render) == speaker,
            "the confirmed ADB speaker can be the sole receiver output: " + single.Text);
        int offset = fakeAdb.ReceivedFor("speaker").Length & ~1;
        await Until(() => PhoneHasSound(offset), "the ADB speaker continues to receive signal after the handoff");
        fakeAdb.DropSink("speaker");
        await Until(() => rightAudio.ReadRoute(card, Flow.Render) == systemDefault && right.Sources.Single().Stream == sink.Stream,
            "loss of the ADB output falls back to local playback and keeps the Windows stream");
        await rightAudio.SetExternalOutputsAsync(card, [systemDefault]);
        Console.WriteLine("PASS connected ADB speaker selection, real forwarded PCM, Windows+ADB mirrors, and local fallback");
    }
    await WindowsFileChecks.MeasureAsync(root, left, left.Connected(b.Id)!, right, a.Id, pcm);
    Check(sink.Card().Identity != original.Identity, "local and remote identities are distinct");
    Check(captured.FirstPacketMs == existingCapture.FirstPacketMs && captured.CapturedFrames >= existingCapture.CapturedFrames,
        "existing process capture is reused for the network stream");
    Check(leftAudio.Volume(original) == originalVolume &&
        leftAudio.GetSelectedOutputs(original).SequenceEqual(selectedWithMirror), "shared mode preserves source audio controls");
    await SonicRoute.LocalAppOutputMirrors.ClearAsync(tone.Id);
    Check(SonicRoute.LocalAppOutputMirrors.Status(tone.Id).Active && leftAudio.GetSelectedOutputs(original).SequenceEqual(originalOutput),
        "removing the local mirror preserves the network stream");
    int beforeChanges = changes;
    Check(rightAudio.Volume(card, level: 38).Percent == 38 &&
        receiverBridge.SetExternalVolume(sink.Id, mute: true).Muted &&
        rightAudio.Volume(card) is { Percent: 38, Muted: true } && pcm.Volume == 0f && changes > beforeChanges,
        "both volume paths use shared PCM and broadcast readback");
    Check(leftAudio.Volume(original) == originalVolume, "receiver controls do not affect the source");
    var output = ProductAudio.DefaultEndpoint(SonicRoute.Native.Audio.Flow.Render);
    if (output != null)
    {
        Check((await receiverBridge.SetExternalOutputAsync(sink.Card(), output.Id)).Text == "ok",
            "receiver can select a local playback endpoint");
        var extra = outputEndpoints.FirstOrDefault(item => item.Id != output.Id);
        if (extra != null)
        {
            Check((await receiverBridge.SetExternalOutputsAsync(sink.Card(), [AudioService.SystemDefaultDeviceId, extra.Id])).Text == "ok",
                "receiver can select two local playback outputs");
            Console.WriteLine("PASS receiver selects two real WASAPI playback endpoints");
        }
        Check((await receiverBridge.SetExternalOutputsAsync(sink.Card(), [AudioService.SystemDefaultDeviceId])).Text == "ok",
            "receiver returns to system default");
    }
    receiverBridge.SetExternalVolume(sink.Id, level: 100, mute: false);
    if (!originalVolume.Muted)
    {
        try
        {
            leftAudio.Volume(original, mute: true);
            await Task.Delay(600);
            float mutedPeak = receiverBridge.ReadPeak(sink.Id).Peak;
            Console.WriteLine($"DETAIL peak_with_fixture_session_muted={mutedPeak:F6}");
            Check(mutedPeak == 0f, "on this system session mute also silences the process capture");
        }
        finally { leftAudio.Volume(original, mute: originalVolume.Muted); }
        Check(leftAudio.Volume(original).Muted == originalVolume.Muted, "fixture session mute restored");
        await Until(() => receiverBridge.ReadPeak(sink.Id).Peak > 0.0001f, "the same capture recovers after fixture mute restoration", 3);
    }
    await remote.StartReceivingAsync(app, shared: true);
    Check(right.Sources.Count() == 1, "repeat drag reuses the same stream");
    Console.WriteLine("PASS real WASAPI source → shared ProcessCapture → TLS PCM → confirmed WASAPI playback, receiver meter and independent gain");

    Check(fixtureOutputs.Length == 2, "this fixture requires two available renderers");
    string primary = fixtureOutputs[1], extraOutput = fixtureOutputs[0];
    Check((await rightAudio.SetExternalOutputsAsync(card, fixtureOutputs, primary)).Text == "ok" &&
        rightAudio.ReadRoute(card, Flow.Render) == primary, "explicit primary wins even when the selected extra is first");
    Check(rightAudio.GetSelectedOutputs(card).ToHashSet().SetEquals(fixtureOutputs) &&
        ReferenceEquals(pcm, sink.Playback.Pcm) && right.Sources.Single().Stream == sink.Stream,
        "two WASAPI routes share the single PCM receive stream");
    beforeChanges = changes;
    Check(ProductAudio.SupportsMirrorVolumeLimit(card, extraOutput) &&
        rightAudio.SetMirrorGain(card, extraOutput, volumePercent: 180, muted: true, maximumVolumePercent: 120)
            is { VolumePercent: 120, Muted: true, MaximumVolumePercent: 120 } &&
        rightAudio.GetMirrorGain(card, extraOutput) is { VolumePercent: 120, Muted: true, MaximumVolumePercent: 120 } &&
        !rightAudio.Volume(card).Muted && pcm.Volume == 1f && changes > beforeChanges,
        "independent extra gain, mute, volume cap and product-state notification");
    Check((await rightAudio.SetExternalOutputsAsync(card, [primary, "{missing-windows-link-renderer}"])).Text.StartsWith("error:") &&
        (await rightAudio.SetExternalOutputsAsync(card, ["android-out:invalid"])).Text.StartsWith("error:") &&
        rightAudio.ReadRoute(card, Flow.Render) == primary && rightAudio.GetSelectedOutputs(card).ToHashSet().SetEquals(fixtureOutputs),
        "failed route and disallowed relay leave the live selection untouched");
    Check((await rightAudio.SetExternalOutputsAsync(card, [primary])).Text == "ok" &&
        rightAudio.GetSelectedOutputs(card).SequenceEqual([primary]), "removing a mirror leaves primary playback active");
    Check((await rightAudio.SetExternalOutputsAsync(card, fixtureOutputs, primary)).Text == "ok" &&
        rightAudio.GetMirrorGain(card, extraOutput).Muted, "readding a mirror restores its gain");
    _ = rightAudio.Volume(card, level: 38, mute: true);
    await preferences.FlushAsync();
    var reloaded = new AndroidAudioSettingsStore(receiverSettings);
    var saved = reloaded.FindExternalAudio(card.Identity);
    Check(saved is { Visible: false, Resume: false, Volume: 38, Muted: true } &&
        saved.Outputs.SequenceEqual([primary, extraOutput]), "volume, mute and primary plus extra order persisted to disk");
    Console.WriteLine("PASS confirmed primary, shared two-endpoint PCM, failed-route rollback and persisted mirror controls");

    await receiverBridge.StopExternalSourceAsync(sink.Card());
    await Until(() => !right.Sources.Any() && !SonicRoute.LocalAppOutputMirrors.HasActiveRoutes, "exit releases stream and capture");
    Check(sink.Playback.State.State == CaptureState.Idle && pcm.BufferedSamples == 0 &&
        !rightAudio.Apps(includeOfflineExternal: true, refresh: false).Any(item => item.IsExternal),
        "exit releases PCM buffers and removes the app from both UI data sources");
    Check(left.Connected(b.Id) != null && right.Connected(a.Id) != null, "exit preserves peer link");
    Console.WriteLine("PASS external source exit releases capture and preserves PC connection");

    await remote.StartReceivingAsync(app, shared: true);
    var resumed = right.Sources.Single();
    Check(resumed.PreferenceKey == sink.PreferenceKey && resumed.Id != sink.Id && resumed.Stream != sink.Stream &&
        right.FindSource(sink.Id) == null && receiverBridge.ReadExternalVolume(sink.Card()).Percent == -1,
        "retransfer preserves the app key and retires its old session address");
    Check(rightAudio.Volume(resumed.Card()) is { Percent: 38, Muted: true } &&
        rightAudio.ReadRoute(resumed.Card(), Flow.Render) == primary &&
        rightAudio.GetMirrorGain(resumed.Card(), extraOutput) is { VolumePercent: 120, Muted: true, MaximumVolumePercent: 120 },
        "retransfer restores route and gains");
    var staleWrite = await rightAudio.SetExternalOutputsAsync(card, [AudioService.SystemDefaultDeviceId]);
    await receiverBridge.StopExternalSourceAsync(card);
    Check(staleWrite.Text.StartsWith("error:") && ReferenceEquals(right.Sources.Single(), resumed) &&
        rightAudio.ReadRoute(resumed.Card(), Flow.Render) == primary, "stale route request and stale exit cannot affect new playback");
    Console.WriteLine("PASS saved volume and multi-output restore, unique stream IDs and stale control rejection");
    await left.DisconnectAsync(b.Id);
    await Until(() => !right.Sources.Any() && right.Connected(a.Id) == null &&
        !SonicRoute.LocalAppOutputMirrors.HasActiveRoutes, "disconnect releases active stream");
    await Task.WhenAll(left.FindAsync(), right.FindAsync());
    Check(left.Connected(b.Id) == null && right.Connected(a.Id) == null && left.Devices.Single().Paused,
        "manual disconnect prevents discovery-triggered reconnect");
    await left.ConnectAsync(b.Id);
    await Until(() => right.Connected(a.Id) != null, "manual resume");
    Check(leftAudio.Volume(original) == originalVolume, "source still in its original mute state");
    Console.WriteLine("PASS active disconnect cleanup, no forced reconnect and manual resume");

    var afterReconnect = right.Connected(a.Id)!;
    afterReconnect.SelectCatalog(true);
    await Until(() => afterReconnect.Apps.Any(candidate => candidate.Name == app.Name && candidate.CanCapture), "catalog is republished after reconnect");
    leftConfig.HiddenPanelApps.Add("AudioProbe");
    Check(ConfigService.TrySave(leftConfig), "save isolated hidden-app preference");
    left.Catalog.SettingsChanged();
    await Until(() => afterReconnect.Apps.All(candidate => candidate.Name != app.Name), "hidden Quick Panel app disappears");
    leftConfig.HiddenPanelApps.Remove("AudioProbe");
    Check(ConfigService.TrySave(leftConfig), "restore isolated hidden-app preference");
    left.Catalog.SettingsChanged();
    await Until(() => afterReconnect.Apps.Any(candidate => candidate.Name == app.Name && candidate.CanCapture), "visible app reappears without polling");
    var visible = afterReconnect.Apps.Single(candidate => candidate.Name == app.Name);
    Check(visible.Application == app.Application, "application identity survives hiding and showing");
    await afterReconnect.StartReceivingAsync(visible, shared: true);
    var oldConnectionSource = right.Sources.Single();
    afterReconnect.Abort();
    await Until(() => !right.Sources.Any() && oldConnectionSource.Playback.State.State == CaptureState.Idle,
        "abrupt socket abort retires playback");
    await Until(() => right.Connected(a.Id) is { } peer && !ReferenceEquals(peer, afterReconnect), "automatic recovery after socket abort", 16);
    Check(!right.Sources.Any(), "trusted reconnection does not start a stream");
    var recovered = right.Connected(a.Id)!;
    recovered.SelectCatalog(true);
    await Until(() => recovered.Apps.Any(candidate => candidate.Name == app.Name && candidate.CanCapture), "catalog after automatic recovery");
    await recovered.StartReceivingAsync(recovered.Apps.Single(candidate => candidate.Name == app.Name), shared: true);
    var oldProcessSource = right.Sources.Single();
    await tone.StandardInput.WriteLineAsync("exit");
    await tone.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    await Until(() => !right.Sources.Any() && oldProcessSource.Playback.State.State == CaptureState.Idle
        && !recovered.Apps.Any(candidate => candidate.Name == app.Name), "application process exit clears the active stream and catalog row");
    using var replacement = Process.Start(fixture) ?? throw new IOException("Could not restart AudioProbe.");
    try
    {
        Check(await replacement.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)) == "READY", "replacement WASAPI tone");
        await Until(() => recovered.Apps.Any(candidate => candidate.Name == app.Name && candidate.CanCapture), "restarted source application");
        var newProcess = recovered.Apps.Single(candidate => candidate.Name == app.Name);
        Check(newProcess.Application == oldProcessSource.App.Application && newProcess.Instance != oldProcessSource.App.Instance,
            "same executable has the same app key and a fresh process instance");
        await recovered.StartReceivingAsync(newProcess, shared: true);
        var newSource = right.Sources.Single();
        Check(newSource.PreferenceKey == oldProcessSource.PreferenceKey &&
            rightAudio.Volume(newSource.Card()) is { Percent: 38, Muted: true }, "fresh process recovers the same preferences");
        await right.SetEnabledAsync(false);
        await Until(() => !right.Sources.Any() && !right.Listening && newSource.Playback.State.State == CaptureState.Idle
            && !SonicRoute.LocalAppOutputMirrors.HasActiveRoutes, "feature shutdown with an active stream");
        Check(leftAudio.Volume(leftAudio.Apps().Single(item => item.ProcessId == replacement.Id)) == originalVolume,
            "receiver shutdown does not change the source app");
        await right.SetEnabledAsync(true);
        await Until(() => right.Connected(a.Id) is { }, "reconnect after enabling");
        var again = right.Connected(a.Id)!;
        again.SelectCatalog(true);
        await Until(() => again.Apps.Any(candidate => candidate.Name == app.Name && candidate.CanCapture), "feature reenabled catalog");
        await again.StartReceivingAsync(again.Apps.Single(candidate => candidate.Name == app.Name), shared: true);
        await left.DisposeAsync();
        await Until(() => right.Connected(a.Id) == null && !right.Sources.Any() &&
            !SonicRoute.LocalAppOutputMirrors.HasActiveRoutes, "source runtime exits with active stream");
    }
    finally
    {
        if (!replacement.HasExited) await replacement.StandardInput.WriteLineAsync("exit");
        await replacement.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
    Console.WriteLine("PASS abrupt network loss, process restart, feature shutdown and active-stream cleanup on host exit");
}
finally
{
    if (!tone.HasExited)
    {
        await tone.StandardInput.WriteLineAsync("exit");
        await tone.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }
}

await using var restarted = new WindowsLink(leftPath, leftAudio, leftConfig);
await restarted.RestoreAsync();
await Until(() => restarted.Connected(b.Id) != null && right.Connected(a.Id) != null, "automatic reconnect after restart", 12);
await restarted.ForgetAsync(b.Id);
await Until(() => right.Devices.Length == 0 && restarted.Devices.Length == 0, "unpair on both sides");
await restarted.SetEnabledAsync(false);
await right.SetEnabledAsync(false);
Check(!restarted.Listening && !right.Listening, "listener stopped");
Console.WriteLine("PASS restart restores key and trust, unpair revokes both copies, off stops listeners");

static async Task CheckSystemAudioAsync(string[] args)
{
    string root = Path.GetFullPath(args[1]);
    if (args[0] == "--system-audio")
    {
        var output = ProductAudio.Devices(Flow.Render).Single(device => device.Name.Contains(args[3], StringComparison.OrdinalIgnoreCase));
        using var tone = Start(Path.GetFullPath(args[2]), "--source", "512", output.Id);
        try
        {
            Check(await tone.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)) == "READY", "sibling WASAPI source");
            // Both Windows Link instances are in the child. The tone is its sibling, so
            // self-process exclusion suppresses the received render without suppressing the fixture.
            using var runner = Start(Environment.ProcessPath!, "--system-audio-node", root, output.Id);
            string log = await runner.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(40));
            await runner.WaitForExitAsync();
            Console.Write(log);
            Check(runner.ExitCode == 0, "whole-system audio fixture");
        }
        finally
        {
            if (!tone.HasExited) await tone.StandardInput.WriteLineAsync("exit");
            await tone.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        return;
    }

    Environment.SetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY", Path.Combine(root, "config"));
    using var sourceAudio = new ProductAudio();
    using var sinkAudio = new ProductAudio();
    var settings = new AndroidAudioSettingsStore(Path.Combine(root, "receive", "audio.json"));
    await using var source = new WindowsLink(Path.Combine(root, "send"), sourceAudio, new AppConfig());
    await using var sink = new WindowsLink(Path.Combine(root, "receive"), sinkAudio, new AppConfig(), settings);
    string suffix = Guid.NewGuid().ToString("N")[..8];
    source.Rename("Whole system source " + suffix);
    sink.Rename("Whole system sink " + suffix);
    await source.SetEnabledAsync(true);
    await sink.SetEnabledAsync(true);
    await sink.FindAsync();
    var candidate = sink.Nearby.Single(item => item.Name == source.Name);
    var pair = sink.PairAsync(candidate.Id);
    await Until(() => sink.Pairing is { } first && source.Pairing is { } second && first.Code == second.Code, "system source pairing");
    sink.Pairing!.Decision.SetResult(true);
    source.Pairing!.Decision.SetResult(true);
    await pair;
    var peer = sink.Connected(candidate.Id)!;
    peer.SelectCatalog(true);
    await Until(() => peer.Apps is [{ DeviceAudio: true, CanCapture: true }, ..], "whole-system entry leads Windows catalog");
    var device = peer.Apps[0];
    var key = ExternalAudioPreference.WindowsKey(peer.Id, device.Application);
    settings.RememberExternalAudio(new(key, device.Name, null, 52, false, [args[2]], Visible: true, Resume: false));
    await peer.StartReceivingAsync(device, shared: true);
    var stream = sink.Sources.Single();
    using var bridge = new ExternalAudioBridge(() => null, () => throw new InvalidOperationException(), () => null, () => { })
        { Windows = sink };
    await Until(() => stream.Playback.Pcm!.NonSilentSamplesWritten > 0, "whole-system native PCM");
    Check(stream.App.DeviceAudio && stream.Card().ExternalSourceId == stream.Id && stream.Playback.State.Volume == 52
        && bridge.GetExternalGlyph(stream.Card()) == WindowsLinkUi.DeviceIcon,
        "whole-system route reuses external audio identity, saved volume and the device panel glyph");
    await peer.StopReceivingAsync(stream, notify: true);
    Check(!sink.Sources.Any() && sink.Connected(candidate.Id) == peer, "exit system source leaves link ready");

    var mute = new Dictionary<string, bool> { ["normal"] = false, ["muted"] = true };
    var endpoints = new SonicRoute.SourceSpeakerLeases(_ => (null, false), id => (mute[id], true), (id, value) => { mute[id] = value; return true; });
    using (var normal = endpoints.AcquireEndpoint("normal"))
    using (var alreadyMuted = endpoints.AcquireEndpoint("muted"))
        Check(normal != null && alreadyMuted != null && mute.Values.All(value => value), "endpoint leases cover unmuted and previously muted outputs");
    Check(!mute["normal"] && mute["muted"], "releasing system endpoint leases restores the exact previous mute state");
    IDisposable? exclusive = null;
    await Until(() => (exclusive = source.ReserveCapture(systemExclusive: true)) != null, "system stop releases sender reservation");
    using (exclusive)
        Check(source.ReserveCapture(systemExclusive: false) == null, "exclusive system capture cannot duplicate other sends");
    Console.WriteLine("PASS real excluded-tree system PCM over paired TLS, shared routing, saved volume, exit and isolated exclusive mute restoration");

    static Process Start(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, CreateNoWindow = true
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new IOException("Could not start the isolated audio fixture.");
    }
}

static async Task CheckReceiveOnly(string[] args)
{
    bool receiver = args[0] == "--receive-only-node";
    string root = Path.GetFullPath(args[1]);
    string suffix = receiver ? args[2] : Guid.NewGuid().ToString("N");
    string senderName = "PCM sender " + suffix;
    string receiverName = "PCM receiver " + suffix;
    string localName = receiver ? receiverName : senderName;
    string configPath = Path.Combine(root, localName);
    Directory.CreateDirectory(configPath);
    Environment.SetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY", configPath);
    if (receiver)
    {
        _ = ProcessLoopbackSupport.ReportUnavailable(new COMException("Simulated unsupported include mode", unchecked((int)0x80070032)),
            excludeProcessTree: false);
        Check(ProcessLoopbackSupport.CanAttempt(excludeProcessTree: true), "failure in the include mode leaves exclude mode eligible");
        var unavailable = new EntryPointNotFoundException("Simulated missing process loopback export");
        Check(ProcessLoopbackSupport.IsUnsupported(unavailable), "capture failure must disable only the capture direction");
        _ = ProcessLoopbackSupport.ReportUnavailable(unavailable, excludeProcessTree: false);
        Check(!ProcessLoopbackSupport.CanAttempt() && !ProcessLoopbackSupport.CanAttempt(excludeProcessTree: true),
            "missing loopback export disables both modes in the receiver process");
    }
    var config = new AppConfig();
    config.AppNames["AudioProbe"] = "Receive-only tone";
    using var audio = new ProductAudio();
    await using var node = new WindowsLink(configPath, audio, config);
    node.Rename(localName);
    await node.SetEnabledAsync(true);
    if (receiver)
    {
        Console.WriteLine("READY");
        await Until(() => node.Pairing?.Name == senderName, "receive-only pairing prompt");
        node.Pairing!.Decision.TrySetResult(true);
        await Until(() => node.Devices is [{ Connected: true }], "receive-only authenticated peer");
        var peer = node.Connected(node.Devices.Single().Id)!;
        peer.SelectCatalog(true);
        await Until(() => peer.Apps.Any(app => app.Name == "Receive-only tone" && app.CanCapture), "eligible remote tone");
        await peer.StartReceivingAsync(peer.Apps.Single(app => app.Name == "Receive-only tone"), shared: true);
        var sink = node.Sources.Single();
        await Until(() => sink.Playback.Pcm is { NonSilentSamplesWritten: > 0, SamplesConsumed: > 0 }, "real WASAPI consumption without local capture");
        Console.WriteLine("PLAYED");
        await Task.Run(Console.ReadLine).WaitAsync(TimeSpan.FromSeconds(10));
        return;
    }

    using var child = Launch(Environment.ProcessPath!, "--receive-only-node", root, suffix);
    try
    {
        Check(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(6)) == "READY", "receiver listening without capture");
        await node.FindAsync();
        await Until(() => node.Nearby.Any(peer => peer.Name == receiverName), "receive-only discovery");
        var other = node.Nearby.Single(peer => peer.Name == receiverName);
        var pair = node.PairAsync(other.Id);
        await Until(() => node.Pairing?.Name == receiverName, "sender pairing prompt");
        node.Pairing!.Decision.TrySetResult(true);
        await pair.WaitAsync(TimeSpan.FromSeconds(8));
        var remote = node.Connected(other.Id)!;
        remote.SelectCatalog(true);

        var toneArgs = new List<string> { "--source", "512" };
        if (args.Length == 4)
            toneArgs.Add(ProductAudio.Devices(Flow.Render).Single(ep =>
                ep.Name.Contains(args[3], StringComparison.OrdinalIgnoreCase)).Id);
        using var tone = Launch(Path.GetFullPath(args[2]), toneArgs.ToArray());
        try
        {
            Check(await tone.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(6)) == "READY", "playback fixture");
            await Until(() => remote.Apps.Any(app => app.Name == "Receive-only tone"), "receive-only catalog");
            Check(remote.Apps.All(app => !app.CanCapture), "receive-only peer does not advertise capture");
            Check(await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(9)) == "PLAYED", "receive-only peer rendered the tone");
            Console.WriteLine("PASS two authenticated processes with local capture explicitly unavailable on the receiving PC still discover, pair and render non-silent remote audio");
        }
        finally { await Finish(tone); }
    }
    finally { await Finish(child); }

    static Process Launch(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true, CreateNoWindow = true
        };
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("Could not start the fixture.");
    }

    static async Task Finish(Process process)
    {
        process.StandardInput.Close();
        if (process.WaitForExit(3500)) return;
        process.Kill();
        await process.WaitForExitAsync();
    }
}

static async Task Until(Func<bool> check, string label, int seconds = 8)
{
    var timer = Stopwatch.StartNew();
    while (!check())
    {
        if (timer.Elapsed.TotalSeconds >= seconds) throw new TimeoutException(label);
        await Task.Delay(30);
    }
}

static void Check(bool condition, string detail)
{
    if (!condition) throw new InvalidOperationException(detail);
}

static async Task CheckPreferenceIdentityAsync(string path)
{
    string firstDevice = new('A', 64), secondDevice = new('B', 64);
    string firstApp = new('C', 64), secondApp = new('D', 64);
    string first = ExternalAudioPreference.WindowsKey(firstDevice, firstApp);
    string sameAppOnAnotherDevice = ExternalAudioPreference.WindowsKey(secondDevice, firstApp);
    string sameNameOnSameDevice = ExternalAudioPreference.WindowsKey(firstDevice, secondApp);
    var store = new AndroidAudioSettingsStore(path);
    var airPlay = ExternalAudioPreference.AirPlayKey(firstDevice, "Same name");
    var androidApp = new AndroidApp("fixture.same", "Same name", 0, "");
    string android = "app:" + firstDevice + "\n" + androidApp.Package;
    store.RememberExternalAudio(new(first, "Same name", null, 21, false, [null], Visible: false, Resume: false));
    store.RememberExternalAudio(new(sameAppOnAnotherDevice, "Same name", null, 42, true, [null], Visible: false, Resume: false));
    store.RememberExternalAudio(new(sameNameOnSameDevice, "Same name", null, 63, false, [null], Visible: false, Resume: false));
    store.RememberExternalAudio(new(airPlay, "Same name", null, 84, false, [null]));
    store.RememberExternalAudio(new(android, "Same name", androidApp, 96, false, [null]));
    await store.FlushAsync();
    var read = new AndroidAudioSettingsStore(path);
    Check(read.ExternalAudio.Count == 5 && read.FindExternalAudio(first) is { Volume: 21, IsAirPlay: false } &&
        read.FindExternalAudio(sameAppOnAnotherDevice) is { Volume: 42, Muted: true } &&
        read.FindExternalAudio(sameNameOnSameDevice) is { Volume: 63 } &&
        read.FindExternalAudio(airPlay) is { Volume: 84, IsAirPlay: true } &&
        read.FindExternalAudio(android) is { Volume: 96, App: not null } &&
        ExternalAudioPreference.WindowsKey(firstDevice, firstApp.ToLowerInvariant()) == first,
        "same-name apps and peer identities stay independent on disk across Windows, Android and AirPlay");
    Console.WriteLine("PASS preference identity and cross-source JSON round-trip");

    read.UpdateExternalAudio(first, choice => choice with { Outputs = ["offline-output"] });
    var renderers = new Dictionary<string, FixtureRenderer>();
    await using var playback = new AirPlayAudioOutput("Same name", () => { }, () => { }, (pcm, endpoint, _) =>
    {
        if (endpoint == "offline-output") throw new IOException("Fixture endpoint did not activate.");
        return renderers[endpoint ?? "default"] = new FixtureRenderer(pcm);
    }, _ => new CancellationTokenSource(), CancellationToken.None, read, first);
    await playback.StartConfirmedAsync(CancellationToken.None);
    playback.RememberPlayback();
    Check(playback.State is { Volume: 21, OutputId: null } && renderers["default"].Active &&
        read.FindExternalAudio(first)?.Outputs.SequenceEqual(["offline-output"]) == true,
        "confirmed startup falls back from a failed saved output without forgetting the saved route");
    var multi = (IMultiOutputAudioSession)playback;
    await playback.SetConfirmedOutputsAsync([null, "extra"], null);
    multi.SetMirrorGain("extra", volumePercent: 47);
    playback.Write(Enumerable.Repeat(0.25f, 480).ToArray(), AndroidPcmSource.SampleRate);
    Check(renderers["default"].Pcm is { NonSilentSamplesWritten: 480, MirrorGain: 1f } &&
        renderers["extra"].Pcm is { NonSilentSamplesWritten: 480, MirrorGain: 0.47f } &&
        renderers["default"].Pcm.Volume == renderers["extra"].Pcm.Volume,
        "single supplied PCM packet feeds the existing primary and independent-gain mirror");
    multi.SetMirrorGain("extra", muted: true);
    Check(renderers["extra"].Pcm.MirrorGain == 0 && renderers["default"].Pcm.MirrorGain == 1f,
        "muting a fixture extra applies only to its PCM renderer");
    await playback.DisposeAsync();
    Check(renderers.Values.All(output => !output.Active), "disposal releases all fixture playback outputs");
    await read.FlushAsync();
    Console.WriteLine("PASS isolated renderer fallback, PCM fanout, independent mirror mute and resource disposal");
}

static void CheckPresentation()
{
    string[] locales = ["de-DE", "en-US", "es-ES", "fr-FR", "ja-JP", "ko-KR", "ru-RU", "zh-CN", "zh-TW"];
    string[] keys = ["ConnectedLan", "ConnectedRelay", "PairOnLan", "NonePaired", "RelayOff", "RelayConfigured",
        "RelayReady", "RelayStatusCertError", "RelayStatusAuthFailed", "RelayStatusUnreachable",
        "RelayHelp", "RelayEndpoint", "RelayToken", "RelayTokenPlaceholder",
        "RelayShowKey", "RelayHideKey", "RelayPasteLink", "RelayCopyLink",
        "RelayLinkApplied", "RelayLinkCopied", "RelayPasteInvalid",
        "RelayPinnedCert", "RelayClearPin", "RelayTest", "RelayTesting",
        "RelayTestOk", "RelayTestUnreachable", "RelayTestCertUntrusted", "RelayTestCertMismatch", "RelayTestKeyRejected",
        "RelaySync", "RelaySyncing", "RelaySyncAccepted", "RelaySyncAcceptedMany", "RelaySyncDeclined",
        "RelaySyncUnsupported", "RelaySyncNoPeers", "RelayOfferTitle", "RelayOfferDesc",
        "RelayOfferAccept", "RelayOfferDecline",
        "RelaySave", "RelayClear", "RelayRestart", "RelayInvalidAddress", "RelayInvalidKey"];
    var pc = new WindowsLinkDevice("fixture", "Fixture PC", WindowsLinkRoute.None, Paused: false);
    var lan = pc with { Route = WindowsLinkRoute.Lan };
    var relay = pc with { Route = WindowsLinkRoute.Relay };
    var paused = pc with { Paused = true };
    Check(!pc.Connected && !paused.Connected && lan.Connected && relay.Connected, "route controls connected state");
    foreach (string locale in locales)
    {
        L10n.Instance.SetLanguage(locale);
        using var stream = typeof(WindowsLinkUi).Assembly.GetManifestResourceStream("SonicRoute.Resources.WindowsLink." + locale + ".json");
        using var translations = JsonDocument.Parse(stream ?? throw new InvalidDataException("Missing Windows Link locale " + locale));
        foreach (string key in keys.Select(key => "WindowsLink." + key))
        {
            var translation = translations.RootElement.GetProperty(key).GetString();
            Check(!string.IsNullOrWhiteSpace(translation) && L10n.T(key) == translation, "localized key: " + locale + " " + key);
        }
        Check(WindowsLinkUi.ConnectionStatus(lan) == L10n.T("WindowsLink.ConnectedLan") &&
            WindowsLinkUi.ConnectionStatus(relay) == L10n.T("WindowsLink.ConnectedRelay") &&
            WindowsLinkUi.ConnectionStatus(lan) != WindowsLinkUi.ConnectionStatus(relay), "distinct connected routes: " + locale);
        Check(WindowsLinkUi.ConnectionStatus(pc) == L10n.T("Phone.Disconnected") &&
            WindowsLinkUi.ConnectionStatus(paused) == L10n.T("WindowsLink.Paused"), "offline and manual pause: " + locale);
        Check(WindowsLinkUi.ConnectionStatus(pc, DeviceConnectionState.Connecting) == L10n.T("Phone.ChannelConnecting") &&
            WindowsLinkUi.ConnectionStatus(relay, DeviceConnectionState.Disconnecting) == L10n.T("Bluetooth.Disconnecting"),
            "pending action takes precedence over route: " + locale);
    }
    Console.WriteLine("PASS Windows Link routes, paused and pending states, and relay setup strings for all nine locales");
}

static void CheckFrames()
{
    var frame = new byte[WindowsLinkProtocol.HeaderSize];
    frame[0] = (byte)WindowsLinkMessage.Pcm;
    Guid.NewGuid().TryWriteBytes(frame.AsSpan(1, 16));
    BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(17), 3840);
    Check(WindowsLinkProtocol.Header(frame).Length == 3840, "valid PCM");
    Invalid(3);
    Invalid(WindowsLinkProtocol.MaxPcm + 4);
    Invalid(-1);
    BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(17), 3840);
    frame.AsSpan(1, 16).Clear();
    Invalid(3840);
    frame[0] = (byte)WindowsLinkMessage.Heartbeat;
    BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(17), 0);
    Check(WindowsLinkProtocol.Header(frame) == (WindowsLinkMessage.Heartbeat, Guid.Empty, 0), "zero-length control heartbeat");
    Invalid(1);
    Guid.NewGuid().TryWriteBytes(frame.AsSpan(1, 16));
    Invalid(0);
    frame[0] = (byte)WindowsLinkMessage.RelayOffer;
    BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(17), 128);
    Check(WindowsLinkProtocol.Header(frame).Kind == WindowsLinkMessage.RelayOffer, "valid relay offer frame");
    Invalid(1025);
    frame[0] = (byte)WindowsLinkMessage.RelayOfferReply;
    BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(17), 1);
    Check(WindowsLinkProtocol.Header(frame).Kind == WindowsLinkMessage.RelayOfferReply, "valid relay offer reply frame");
    Invalid(0);
    Invalid(2);
    frame.AsSpan(1, 16).Clear();
    Invalid(1);
    Check(WindowsLinkProtocol.ReadAdvertisement("not a Windows Link packet"u8) == null, "unrecognized UDP ignored");
    Console.WriteLine("PASS protocol frame size, PCM alignment, stream binding and discovery filtering");

    void Invalid(int length)
    {
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(17), length);
        try { _ = WindowsLinkProtocol.Header(frame); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid frame accepted.");
    }
}

static async Task CheckRelayAsync(string relayRoot)
{
    // 1. Shorthand endpoint normalization, passphrase derivation, and sr-relay:// URI round-trip
    Check(WindowsLinkRelayTransport.TryNormalizeEndpoint("relay.example.com", out string ep1) && ep1 == "relay.example.com:41443", "default port");
    Check(WindowsLinkRelayTransport.TryNormalizeEndpoint("https://relay.example.com:443/", out string ep2) && ep2 == "relay.example.com:443", "strip scheme and slash");
    Check(WindowsLinkRelayTransport.TryNormalizeEndpoint("[2001:db8::1]", out string ep3) && ep3 == "[2001:db8::1]:41443", "default IPv6 port");
    Check(!WindowsLinkRelayTransport.TryNormalizeEndpoint("user@relay.example.com:443", out _), "reject userinfo");
    Check(!WindowsLinkRelayTransport.TryNormalizeEndpoint("relay.example.com/path", out _), "reject path");

    string legacyHex = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    byte[] derivedHex = new byte[32];
    WindowsLinkRelayTransport.DeriveWireSecret(legacyHex, derivedHex);
    Check(derivedHex.SequenceEqual(Convert.FromHexString(legacyHex)), "legacy 64-hex exact decode");

    string passphrase = "my-home-relay-2026";
    byte[] derivedPhrase = new byte[32];
    WindowsLinkRelayTransport.DeriveWireSecret(passphrase, derivedPhrase);
    byte[] expectedPhrase = SHA256.HashData([.. "SonicRoute-WLR1-Secret\0"u8, .. Encoding.UTF8.GetBytes(passphrase)]);
    Check(derivedPhrase.SequenceEqual(expectedPhrase), "passphrase SHA-256 derivation matches Python relay.py");
    Check(!WindowsLinkRelayTransport.IsValidToken("short"), "reject <8 char passphrase");
    Check(!WindowsLinkRelayTransport.IsValidToken("bad\npassphrase"), "reject control char in passphrase");

    string sampleFp = new('A', 64);
    string uri = WindowsLinkRelayTransport.FormatConnectionUri("203.0.113.10:41443", "my relay #1", sampleFp);
    Check(WindowsLinkRelayTransport.TryParseConnectionUri(uri, out var parsed)
        && parsed.Endpoint == "203.0.113.10:41443"
        && parsed.Token == "my relay #1"
        && parsed.CertificateFingerprint == sampleFp, "sr-relay:// round-trip with spaces and #");
    Console.WriteLine("PASS relay endpoint normalization, passphrase KDF parity, and sr-relay:// URI round-trip");

    // 2. Real local Windows Schannel TLS loopback probe with pinned self-signed cert
    using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var req = new CertificateRequest("CN=127.0.0.1", ecdsa, HashAlgorithmName.SHA256);
    var san = new SubjectAlternativeNameBuilder();
    san.AddIpAddress(IPAddress.Loopback);
    req.CertificateExtensions.Add(san.Build());
    using var rawCert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(2));
    // Re-import into UserKeySet so Windows Schannel can use the server private key handle.
    using var cert = X509CertificateLoader.LoadPkcs12(rawCert.Export(X509ContentType.Pfx), null,
        X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    string certFp = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
    string wrongFp = (certFp[0] == '0' ? "1" : "0") + certFp[1..];

    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    using var serverStop = new CancellationTokenSource(TimeSpan.FromSeconds(25));

    var serverTask = Task.Run(async () =>
    {
        while (!serverStop.IsCancellationRequested)
        {
            TcpClient accepted;
            try { accepted = await listener.AcceptTcpClientAsync(serverStop.Token); }
            catch { break; }
            _ = Task.Run(async () =>
            {
                using (accepted)
                using (var ssl = new SslStream(accepted.GetStream(), leaveInnerStreamOpen: false))
                {
                    try
                    {
                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert }, serverStop.Token);
                        byte[] header = new byte[101];
                        await ssl.ReadExactlyAsync(header, serverStop.Token);
                        if (header.AsSpan(0, 4).SequenceEqual("WLR1"u8) && header[4] == 3
                            && CryptographicOperations.FixedTimeEquals(header.AsSpan(69, 32), derivedPhrase))
                        {
                            await ssl.WriteAsync(new byte[] { 1 }, serverStop.Token);
                        }
                    }
                    catch { }
                }
            });
        }
    });

    try
    {
        string loopbackEp = $"127.0.0.1:{port}";
        var ok = await WindowsLinkRelayTransport.ProbeAsync(loopbackEp, passphrase, certFp, serverStop.Token);
        Check(ok.Status == WindowsLinkRelayProbeStatus.Ok && ok.LatencyMs >= 1, $"pinned self-signed probe ok ({ok.Status})");

        var wrongKey = await WindowsLinkRelayTransport.ProbeAsync(loopbackEp, "wrong-passphrase", certFp, serverStop.Token);
        Check(wrongKey.Status == WindowsLinkRelayProbeStatus.KeyRejected, $"wrong key rejected ({wrongKey.Status})");

        var badPin = await WindowsLinkRelayTransport.ProbeAsync(loopbackEp, passphrase, wrongFp, serverStop.Token);
        Check(badPin.Status == WindowsLinkRelayProbeStatus.CertificateMismatch, $"wrong pin rejected ({badPin.Status})");

        var noPin = await WindowsLinkRelayTransport.ProbeAsync(loopbackEp, passphrase, null, serverStop.Token);
        Check(noPin.Status == WindowsLinkRelayProbeStatus.CertificateUntrusted, $"unpinned self-signed rejected ({noPin.Status})");
        Console.WriteLine("PASS pinned self-signed TLS probe (Ok, KeyRejected, CertificateMismatch, CertificateUntrusted)");

        // 3. End-to-end WindowsLink hot-reload (LAN stays connected!) + encrypted peer relay sync
        string root = Path.GetFullPath(relayRoot);
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(root);
        Environment.SetEnvironmentVariable("SONICROUTE_DATA_DIRECTORY", Path.Combine(root, "config"));
        using var leftAudio = new ProductAudio();
        using var rightAudio = new ProductAudio();
        string leftDir = Path.Combine(root, "left");
        string rightDir = Path.Combine(root, "right");
        await using var left = new WindowsLink(leftDir, leftAudio, new AppConfig());
        await using var right = new WindowsLink(rightDir, rightAudio, new AppConfig());
        left.Rename("Relay Host A");
        right.Rename("Relay Peer B");
        await left.SetEnabledAsync(true);
        await right.SetEnabledAsync(true);
        await Task.WhenAll(left.FindAsync(), right.FindAsync());
        await Until(() => left.Nearby.Any(d => d.Name == right.Name) && right.Nearby.Any(d => d.Name == left.Name), "LAN discovery");

        var b = left.Nearby.Single(d => d.Name == right.Name);
        var pairTask = left.PairAsync(b.Id);
        await Until(() => left.Pairing != null && right.Pairing != null, "pairing cards");
        left.Pairing!.Decision.TrySetResult(true);
        right.Pairing!.Decision.TrySetResult(true);
        await pairTask.WaitAsync(TimeSpan.FromSeconds(8));

        var lanPeerBefore = left.Connected(b.Id);
        Check(lanPeerBefore != null && !lanPeerBefore.Relayed && lanPeerBefore.RemoteSupportsRelaySync, "paired over LAN with RelaySyncCapability");

        // Hot-reload relay on Left: LAN peer MUST stay the exact same uninterrupted instance!
        await left.SetRelayAsync(loopbackEp, passphrase, certFp);
        Check(ReferenceEquals(left.Connected(b.Id), lanPeerBefore), "SetRelayAsync hot-reloaded without dropping LAN session");
        Check(left.RelayEndpoint == loopbackEp && left.RelayCertFingerprint == certFp, "Left saved relay with cert pin");
        Check(left.FormatRelayConnectionUri() == WindowsLinkRelayTransport.FormatConnectionUri(loopbackEp, passphrase, certFp), "Left formats sr-relay:// URI");

        // Sync relay config from Left to Right: Right accepts
        var syncTask = left.SyncRelayToPeersAsync();
        await Until(() => right.RelayOffer != null, "Right received relay sync offer");
        Check(right.RelayOffer!.Offer.Endpoint == loopbackEp && right.RelayOffer.Offer.CertificateFingerprint == certFp, "Right sees exact offered endpoint and cert pin");
        right.RelayOffer.Decision.TrySetResult(true);
        var summary = await syncTask.WaitAsync(TimeSpan.FromSeconds(10));
        Check(summary.Accepted == 1 && summary.Declined == 0 && summary.SinglePeerName == right.Name, "Left confirmed Right accepted sync");
        Check(right.RelayConfigured && right.RelayEndpoint == loopbackEp && right.RelayCertFingerprint == certFp, "Right saved synced relay settings");
        Check(ReferenceEquals(left.Connected(b.Id), lanPeerBefore), "LAN session stayed uninterrupted after Right accepted relay");

        // Verify windows-link.json persistence round-trip with DPAPI-encrypted RelayToken and RelayCertFingerprint
        string rightConfigFile = Path.Combine(rightDir, "windows-link.json");
        string persistedRawJson = File.ReadAllText(rightConfigFile);
        Check(!persistedRawJson.Contains(passphrase, StringComparison.Ordinal) &&
            persistedRawJson.Contains(WindowsLinkSecretStorage.Prefix, StringComparison.Ordinal),
            "windows-link.json stores RelayToken encrypted with DPAPI (never plaintext)");
        var reloadedRight = WindowsLinkProtocol.Load(rightConfigFile, requireValid: true);
        Check(reloadedRight.RelayEndpoint == loopbackEp && reloadedRight.RelayToken == passphrase && reloadedRight.RelayCertFingerprint == certFp,
            "windows-link.json persisted endpoint, DPAPI passphrase, and cert pin");

        // Verify legacy plaintext RelayToken migrates automatically to DPAPI on load
        string legacyPath = Path.Combine(root, "legacy-windows-link.json");
        var legacySettings = new WindowsLinkSettings(true, "Legacy PC", [], loopbackEp, passphrase, certFp);
        File.WriteAllBytes(legacyPath, JsonSerializer.SerializeToUtf8Bytes(legacySettings, WindowsLinkJson.Default.WindowsLinkSettings));
        Check(File.ReadAllText(legacyPath).Contains(passphrase, StringComparison.Ordinal), "legacy fixture starts with plaintext token");
        var migrated = WindowsLinkProtocol.Load(legacyPath, requireValid: true);
        Check(migrated.RelayToken == passphrase && migrated.RelayEndpoint == loopbackEp && !migrated.FileSharingEnabled,
            "legacy plaintext config loads seamlessly with FileSharingEnabled defaulting to false");
        string migratedRawJson = File.ReadAllText(legacyPath);
        Check(!migratedRawJson.Contains(passphrase, StringComparison.Ordinal) &&
            migratedRawJson.Contains(WindowsLinkSecretStorage.Prefix, StringComparison.Ordinal),
            "legacy plaintext RelayToken auto-migrated to DPAPI on disk");

        // Sync again with a new endpoint and verify Right declining leaves Right untouched
        await left.SetRelayAsync("relay.example.com", "another-passphrase", null);
        var declineTask = left.SyncRelayToPeersAsync();
        await Until(() => right.RelayOffer != null, "Right received second offer");
        right.RelayOffer!.Decision.TrySetResult(false);
        var declinedSummary = await declineTask.WaitAsync(TimeSpan.FromSeconds(10));
        Check(declinedSummary.Declined == 1 && declinedSummary.Accepted == 0, "Left saw Right decline");
        Check(right.RelayEndpoint == loopbackEp && right.RelayCertFingerprint == certFp, "Decline preserved Right's previous relay settings");

        // Hot-clear relay on Left and verify LAN is still alive
        await left.SetRelayAsync(null, null, null);
        Check(!left.RelayConfigured && ReferenceEquals(left.Connected(b.Id), lanPeerBefore), "Removing relay preserved active LAN session");
        Console.WriteLine("PASS WindowsLink hot-reload, encrypted LAN relay sync (accept & decline), and persistence round-trip");
    }
    finally
    {
        serverStop.Cancel();
        listener.Stop();
        try { await serverTask; } catch { }
    }
}

internal sealed class FixtureRenderer(AndroidPcmSource pcm) : IPcmPlayer
{
    internal AndroidPcmSource Pcm { get; } = pcm;
    internal bool Active { get; private set; }
    public void Play() => Active = true;
    public void Stop() => Active = false;
    public void Dispose() => Stop();
}

internal sealed class PlaybackFixtureThread : IMainThread
{
    public bool TryPost(Action work) { work(); return true; }
    public bool PostContinuation(Action work) => TryPost(work);
    public IDisposable ScheduleOnce(TimeSpan delay, Action work) =>
        new Timer(static action => ((Action)action!)(), work, delay, Timeout.InfiniteTimeSpan);
}
