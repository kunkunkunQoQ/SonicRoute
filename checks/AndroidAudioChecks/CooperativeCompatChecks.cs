using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    private static async Task CooperativeCompatChecksAsync(string directory)
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        Directory.CreateDirectory(directory);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;

        // 1. SameBoundDevice & Matches invariants
        var adb = new AndroidDevice("ADB-COOP-01", "OPPO PFVM10", "device", true, HardwareId: "HW-COOP-01") { ConnectionTarget = "adb-1" };
        var otherAdb = new AndroidDevice("ADB-OTHER-02", "Xiaomi", "device", true, HardwareId: "HW-OTHER-02") { ConnectionTarget = "adb-2" };
        string samplePin = new string('a', 64);
        var unboundApp = new AndroidDevice(samplePin, "OPPO PFVM10", "device", true) { IsApp = true };
        var boundApp = unboundApp with { BoundAdbKey = AndroidDeviceIdentity.StableKey(adb) };
        Check(!AndroidDeviceIdentity.Matches(adb, unboundApp), "unbound App never matches an ADB device");
        Check(AndroidDeviceIdentity.SameBoundDevice(adb, boundApp) && AndroidDeviceIdentity.Matches(adb, boundApp)
            && AndroidDeviceIdentity.Matches(boundApp, adb), "bound App matches its bound ADB device symmetrically");
        Check(!AndroidDeviceIdentity.SameBoundDevice(otherAdb, boundApp) && !AndroidDeviceIdentity.Matches(otherAdb, boundApp),
            "bound App does not match a different ADB device");
        Check(!AndroidDeviceIdentity.SamePhysicalDevice(adb, boundApp) && !AndroidDeviceIdentity.MatchesSavedDevice(adb, boundApp),
            "SamePhysicalDevice and MatchesSavedDevice keep strict transport separation");

        // 2. AndroidOutputSink parses speaker, bluetooth, wired, and usb from AudioOutputBridge JSON
        using (var doc = JsonDocument.Parse("""
            [
              {"key":"speaker","kind":"speaker","id":1,"type":2,"name":"手机扬声器","address":""},
              {"key":"bt:AA:BB:CC:DD:EE:FF","kind":"bluetooth","id":8,"type":8,"name":"Earbuds","address":"AA:BB:CC:DD:EE:FF"},
              {"key":"wired:Wired_Headset","kind":"wired","id":12,"type":3,"name":"Wired Headset","address":""},
              {"key":"usb:USB_DAC","kind":"usb","id":15,"type":22,"name":"USB DAC","address":"card=1"}
            ]
            """))
        {
            var sinks = AndroidOutputSink.ParseList(doc.RootElement);
            Check(sinks.Count == 4
                && sinks.Any(s => s.Kind == AndroidOutputSinkKind.Wired && s.Key == "wired:Wired_Headset")
                && sinks.Any(s => s.Kind == AndroidOutputSinkKind.Usb && s.Key == "usb:USB_DAC"),
                "AndroidOutputSink.ParseList recognizes wired and USB outputs alongside speaker and Bluetooth");
        }

        // 3. Compatibility log recognizes system_submix_mono and exports bound_app_online
        Check(AndroidCompatibilityLog.ReadHelperEvent("[server] INFO: SR_COMPAT audio system_submix_mono") == ("audio", "system_submix_mono"),
            "AndroidCompatibilityLog parses system_submix_mono helper event");
        string snapBound = AndroidCompatibilityLog.Snapshot(adb, connected: true, boundAppOnline: true);
        Check(snapBound.Contains("transport=adb_wireless", StringComparison.Ordinal)
            && snapBound.Contains("bound_app_online=true", StringComparison.Ordinal),
            "compatibility snapshot records cooperative bound_app_online status for ADB devices");

        // 4. Cooperative connection admission, operation routing, anti-duplicate capture, anti-loopback, anti-duplicate display
        var store = new AndroidPhoneStore(Path.Combine(directory, "phones.json"));
        store.RememberDevice(adb);
        string profileId = store.Profile.Id;
        var discovery = new AndroidDeviceDiscovery(_ => Task.FromResult<IReadOnlyList<AndroidDevice>>([adb]));
        discovery.Publish([adb]);

        using var identity = new SrapIdentity(Path.Combine(directory, "client-identity"));
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = SrapFixtureCertificate(signer);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        string sessionId = Guid.NewGuid().ToString("N");
        string serverPin = Convert.ToHexString(SHA256.HashData(signer.ExportSubjectPublicKeyInfo()));
        const string sharedPackage = "com.example.music";

        JsonArray caps =
        [
            new JsonObject
            {
                ["id"] = "audio.capture.app",
                ["state"] = "available",
                ["scope"] = "other_app:" + sharedPackage,
                ["reason"] = "authorized",
                ["limits"] = new JsonObject
                {
                    ["mode"] = "playback_capture",
                    ["pcm"] = SrapSession.PcmEncoding,
                    ["grant"] = "1",
                    ["playOnComputer"] = "true"
                }
            },
            new JsonObject { ["id"] = "volume.device", ["state"] = "available" }
        ];

        var appProfile = store.RegisterApp(serverPin, endpoint, store.ManagementRevision);
        store.SelectProfile(profileId);
        store.MergeVerifiedAppAlias(profileId, appProfile.Id, serverPin, store.LibraryRevision, keepAdbSettings: true, () => { }, null);
        Check(store.Profile.AppPublicKeySha256 == serverPin, "store merges verified App alias onto ADB profile");

        var acceptTask = AcceptSrapFixtureAsync(listener, cert, identity.Fingerprint, sessionId, caps, ct);
        await using var appTransport = new SrapPhoneTransport(store, Path.Combine(directory, "client-identity"));
        using var liveSession = await new SrapClient(identity).ConnectAsync(endpoint, serverPin, ct);
        using var remote = await acceptTask;
        var admittedApp = appTransport.Admit(store.Profile, liveSession);
        var manager = new AndroidConnectionManager(store, () => discovery, app: appTransport);

        Check(manager.Resolve(adb) == adb && manager.IsCurrent(adb), "ADB stays primary when both channels are connected");
        Check(!manager.IsCurrent(admittedApp), "Stage 2B invariant preserved: IsCurrent(boundApp) stays false while ADB is primary");
        Check(manager.IsCurrentAudioAttachment(admittedApp)
            && ReferenceEquals(manager.BoundAppForAudio(adb), admittedApp)
            && manager.HasCooperativeApp(store.Profile),
            "BoundAppForAudio and IsCurrentAudioAttachment admit verified bound App for cooperative audio");

        var adbOps = new AdbOperationAdapter(new AdbClient(Path.Combine(directory, "runtime")));
        var ops = new SrapOperationAdapter(adbOps, appTransport, manager.IsCurrent, manager.IsCurrentAudioAttachment);
        Check(!ops.CanListApps(admittedApp) && !ops.CanWriteFiles(admittedApp) && !ops.CanSyncClipboard(admittedApp),
            "cooperative audio mode does not leak non-audio App operations while ADB is primary");
        Check(ops.AppCapture(admittedApp) is { LocalSourceKey: sharedPackage, Grant: "1" },
            "cooperative SrapOperationAdapter exposes AppCapture permission on bound App");

        async Task<JsonElement> ReadRequest(string op)
        {
            while (true)
            {
                var msg = await SrapClient.ReadAsync(remote, ct);
                var body = SrapClient.Body(msg);
                if (SrapClient.Text(msg, "type") == "cancel" && body.TryGetProperty("requestId", out _)) continue;
                if (SrapClient.Text(msg, "type") != "request" || SrapClient.Text(body, "op") != op)
                    throw new InvalidDataException("Expected " + op + ", got " + SrapClient.Text(body, "op"));
                return msg;
            }
        }
        Task Reply(JsonElement msg, JsonObject result) => SrapClient.WriteAsync(remote, "response",
            new() { ["status"] = "done", ["result"] = result }, ct, SrapClient.Text(msg, "id"), sessionId);
        async Task SendPcm(uint streamId, uint seq, ulong pos, byte[] samples)
        {
            var payload = new byte[12 + samples.Length];
            BinaryPrimitives.WriteUInt32BigEndian(payload, seq);
            BinaryPrimitives.WriteUInt64BigEndian(payload.AsSpan(4), pos);
            samples.CopyTo(payload, 12);
            await remote.WriteAsync(SrapProtocol.Encode(new(SrapFrameType.Data, streamId, payload)), ct);
        }

        // Anti-duplicate playback & displayOwned reuse across ADB <-> bound App
        byte[] wire = BuildWire(false);
        int adbStarts = 0, adbStops = 0;
        await using var audio = new AndroidAudioManager(
            () =>
            {
                var session = new AndroidAudioSession(
                    () => { adbStarts++; return new FakeTransport(wire, () => adbStops++); },
                    (_, _) => new FakePlayer(),
                    resolvePhone: key => key == AndroidDeviceIdentity.Key(adb) ? adb : null);
                session.AppSession = d => ops.AppCapture(d) != null ? liveSession : throw new SrapException("stale_session");
                return session;
            },
            settings: null,
            smartVolume: null,
            mayCapture: manager.IsCurrentAudioAttachment,
            lifetime: ct,
            appCapture: ops.AppCapture);

        var adbWhole = await audio.AddAsync(adb, AndroidApp.DeviceAudio, keepPhoneAudio: false);
        Check(adbStarts == 1 && adbStops == 0 && audio.Sources.Count == 1, "ADB whole-device capture starts cleanly");

        // Now start cooperative bound App capture for com.example.music -> must retire conflicting ADB whole-device capture!
        var appMusic = new AndroidApp(sharedPackage, "Music", 0, "media");
        var appStartTask = audio.AddAsync(admittedApp, appMusic, keepPhoneAudio: true);
        var beginReq = await ReadRequest("audio.capture.start");
        await Reply(beginReq, new() { ["streamId"] = 2, ["encoding"] = SrapSession.PcmEncoding, ["credit"] = 4 });
        var creditReq = await ReadRequest("audio.capture.credit");
        await Reply(creditReq, new() { ["streamId"] = 2, ["consumedPackets"] = 0 });
        await SendPcm(2, 0, 0, new byte[3840]);
        var appSource = await appStartTask;
        Check(adbStops == 1 && audio.Sources.Count == 1 && ReferenceEquals(audio.Sources[0], appSource),
            "starting cooperative bound App capture cleanly retires conflicting ADB capture without duplicate playback");

        // Opening an ADB display for the same package (with real UID) reuses the live bound App audio source!
        var adbMusicWithUid = new AndroidApp(sharedPackage, "Music", 10234, "media");
        var reused = await audio.AddAsync(adb, adbMusicWithUid, keepPhoneAudio: false, displayOwned: true);
        Check(ReferenceEquals(reused, appSource) && adbStarts == 1 && audio.Sources.Count == 1,
            "ADB displayOwned open reuses active cooperative bound App capture instead of opening a duplicate ADB capture");

        // Anti-loopback: routing a bound App capture back into the same phone's ADB output must be rejected!
        bool loopbackBlocked = false;
        try
        {
            await ((IMultiOutputAudioSession)appSource.Session).SetOutputsAsync(
                [AndroidOutputIdentity.FormatDeviceId(AndroidDeviceIdentity.Key(adb), "speaker"), AndroidAudioSession.SourcePhoneOutputId]);
        }
        catch (Exception ex) when (AndroidError.TryGetCode(ex, out var code) && code == AndroidErrorCode.SelectSourcePhoneOutput)
        {
            loopbackBlocked = true;
        }
        Check(loopbackBlocked, "same-phone loopback from bound App capture to bound ADB speaker output is blocked");

        // Clean stop of app capture
        var removeApp = audio.RemoveAsync(appSource.Id);
        var stopReq = await ReadRequest("stream.stop");
        await Reply(stopReq, new() { ["streamId"] = 2, ["stopped"] = true });
        await removeApp;

        // Anti-duplicate display check via HasOpenDisplay
        var fakeDisplay = new CooperativeFakeDisplayClient();
        await using var displays = new AndroidVirtualDisplayManager(() => fakeDisplay);
        await displays.OpenAsync(adb, AndroidApp.DeviceAudio, 100, 100, ct);
        Check(displays.HasOpenDisplay(admittedApp, AndroidApp.DeviceAudioPackage),
            "HasOpenDisplay recognizes an open interactive ADB mirror from the bound App handle");
        await displays.CloseDeviceAsync(admittedApp);
        Check(!displays.HasOpenDisplay(adb, AndroidApp.DeviceAudioPackage),
            "CloseDeviceAsync via bound App handle closes the interactive ADB mirror");

        // Revocation immediately invalidates cooperative audio attachment
        appTransport.RevokeTrust(profileId, serverPin);
        Check(!manager.IsCurrentAudioAttachment(admittedApp) && manager.BoundAppForAudio(adb) == null,
            "revoking App trust immediately invalidates cooperative audio attachment");

        Console.WriteLine("PASS cooperative ADB+App compatibility checks");
    }

    private sealed class CooperativeFakeDisplayClient : IVirtualDisplayClient
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion => _done.Task;
        public Task StartAsync(AndroidDevice device, AndroidApp app, int x, int y, CancellationToken token) => Task.CompletedTask;
        public void Activate() { }
        public ValueTask DisposeAsync() { _done.TrySetResult(); return ValueTask.CompletedTask; }
    }
}
