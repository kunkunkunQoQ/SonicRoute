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
        var adb = new AndroidDevice("ADB-COOP-01", "OPPO PFVM10", "device", true, HardwareId: "HW-COOP-01") { ConnectionTarget = "adb-1", AndroidUserId = 0 };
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

        var reporting = new AndroidPhoneStore(Path.Combine(directory, "reporting.json"));
        reporting.RememberDevice(adb);
        reporting.RememberDevice(otherAdb);
        string firstReport = reporting.FindProfile(adb)!.Id, secondReport = reporting.FindProfile(otherAdb)!.Id;
        AndroidCompatibilityLog.Configure(reporting, attach: true);
        reporting.Changed += () => AndroidCompatibilityLog.Configure(reporting);
        AndroidCompatibilityLog.Record(adb, "audio", "before_consent");
        Check(!AndroidCompatibilityLog.Snapshot(adb, true).Contains("before_consent"), "compatibility event capture defaults to off");
        reporting.SetCompatibilityReporting(firstReport, true);
        reporting.SetCompatibilityReporting(secondReport, true);
        AndroidCompatibilityLog.Record(adb, "audio", "first_only");
        AndroidCompatibilityLog.Record(otherAdb, "audio", "second_only");
        Check(AndroidCompatibilityLog.Snapshot(adb, true).Contains("first_only") && !AndroidCompatibilityLog.Snapshot(adb, true).Contains("second_only"),
            "each phone exports only its own enabled compatibility events");
        reporting.SetCompatibilityReporting(firstReport, false);
        AndroidCompatibilityLog.Record(adb, "audio", "while_disabled");
        reporting.SetCompatibilityReporting(firstReport, true);
        string emptied = AndroidCompatibilityLog.Snapshot(adb, true);
        Check(!emptied.Contains("first_only") && !emptied.Contains("while_disabled") && AndroidCompatibilityLog.Snapshot(otherAdb, true).Contains("second_only"),
            "disabling clears only this phone and records no events before re-enabling");
        reporting.SetCompatibilityReporting(firstReport, false);
        var reopened = new AndroidPhoneStore(reporting.FilePath);
        Check(!reopened.FindProfile(adb)!.CompatibilityReporting && reopened.FindProfile(otherAdb)!.CompatibilityReporting,
            "both compatibility reporting choices survive restart independently");
        AndroidCompatibilityLog.Detach(reporting);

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
                    ["playOnComputer"] = "true",
                    ["label"] = "音乐示例"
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
        Check(manager.IsCurrent(admittedApp) && manager.ForFeature(adb, PhoneFeature.Volume) == admittedApp &&
            manager.ForFeature(admittedApp, PhoneFeature.Clipboard) == adb, "both admitted channels serve their supported operations concurrently");
        Check(manager.ForFeature(adb, PhoneFeature.Capture, sharedPackage) == admittedApp &&
            manager.ForFeature(adb, PhoneFeature.Capture, "example.unshared") == adb, "capture selection checks the authorized package");
        await AdbVolumeChecksAsync(directory, store, discovery, appTransport, adb, ct);
        Check(manager.ForFeature(adb, PhoneFeature.SharedScreen) == adb,
            "a real ADB mirror is selectable when the App has no projection grant");
        async Task PublishScreenGrantAsync(int revision, bool granted, bool phoneInitiated = false)
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Updated() => changed.TrySetResult();
            liveSession.CapabilitiesChanged += Updated;
            try
            {
                var entries = (JsonArray)caps.DeepClone();
                if (granted)
                {
                    var limits = new JsonObject { ["codec"] = "h264", ["grant"] = "2" };
                    if (phoneInitiated) limits["autoview"] = "pc_viewer_v1";
                    entries.Add(new JsonObject { ["id"] = "display.mirror", ["state"] = "available",
                        ["scope"] = "one_projection", ["limits"] = limits });
                }
                await SrapClient.WriteAsync(remote, "capabilities", new() { ["capabilityRevision"] = revision,
                    ["entries"] = entries }, ct, session: sessionId);
                await changed.Task.WaitAsync(ct);
            }
            finally { liveSession.CapabilitiesChanged -= Updated; }
        }
        await PublishScreenGrantAsync(2, true);
        Check(manager.ForFeature(adb, PhoneFeature.SharedScreen) == admittedApp && manager.ForFeature(adb, PhoneFeature.VirtualDisplay) == adb,
            "Automatic uses explicitly authorized App mirroring while interactive virtual displays keep ADB");
        var currentAdb = manager.OperationToken(adb);
        manager.SetConnectionPolicy(profileId, AndroidConnectionPolicy.PreferAdb);
        Check(manager.ForFeature(adb, PhoneFeature.SharedScreen) == adb, "Prefer ADB routes a new full-device mirror to ADB even with an App grant");
        Check(manager.RequestedScreenSession(manager.Get(adb)) == null, "a local projection grant alone cannot initiate a viewer");
        await PublishScreenGrantAsync(3, true, phoneInitiated: true);
        Check(manager.RequestedScreenSession(manager.Get(adb)) == liveSession && manager.ForFeature(adb, PhoneFeature.SharedScreen) == adb,
            "Prefer ADB accepts a phone-initiated view on its authenticated App while PC-initiated mirroring selects ADB");
        Check(manager.ForFeature(adb, PhoneFeature.Capture, sharedPackage) == adb &&
            manager.ForFeature(adb, PhoneFeature.Volume) == admittedApp, "Prefer ADB allows an App-only volume control");
        manager.SetConnectionPolicy(profileId, AndroidConnectionPolicy.PreferApp);
        Check(manager.ForFeature(adb, PhoneFeature.SharedScreen) == admittedApp, "Prefer App uses its authorized mirror");
        await PublishScreenGrantAsync(4, false);
        Check(manager.ForFeature(adb, PhoneFeature.SharedScreen) == adb, "revoking projection changes new mirror selection to available ADB");
        Check(manager.ForFeature(adb, PhoneFeature.Capture, sharedPackage) == admittedApp &&
            manager.ForFeature(adb, PhoneFeature.Files) == adb && !currentAdb.IsCancellationRequested, "Prefer App preserves existing ADB work and files");
        manager.SetConnectionPolicy(profileId, AndroidConnectionPolicy.AppOnly);
        Check(manager.ForFeature(adb, PhoneFeature.SharedScreen) == null, "App Only never borrows ADB mirroring after grant revocation");
        await PublishScreenGrantAsync(5, true, phoneInitiated: true);
        Check(manager.ForFeature(adb, PhoneFeature.SharedScreen) == admittedApp && manager.ForFeature(adb, PhoneFeature.VirtualDisplay) == null,
            "App Only regains authorized view-only mirroring and cannot create interactive app displays");
        Check(currentAdb.IsCancellationRequested && !manager.IsCurrent(adb) && manager.OperationToken(adb).IsCancellationRequested &&
            manager.ForFeature(adb, PhoneFeature.Files) == null && manager.ForFeature(adb, PhoneFeature.Capture, "example.unshared") == null,
            "App Only cancels the ADB lease and cannot use it to capture an unshared package");
        manager.SetConnectionPolicy(profileId, AndroidConnectionPolicy.Automatic);
        Check(manager.IsCurrentAudioAttachment(admittedApp)
            && ReferenceEquals(manager.BoundAppForAudio(adb), admittedApp)
            && manager.HasCooperativeApp(store.Profile),
            "BoundAppForAudio and IsCurrentAudioAttachment admit verified bound App for cooperative audio");
        Check(ReferenceEquals(manager.ResolveCaptureKey(AndroidDeviceIdentity.StableKey(admittedApp)!), admittedApp)
            && ReferenceEquals(manager.ResolveCaptureKey(AndroidDeviceIdentity.StableKey(adb)!, "example.unshared"), adb),
            "saved App and ADB captures recover on their authorized transport");
        // Valid one-row grayscale PNGs exercise WIC's source-dimension limit independently of the output scaler.
        byte[] atLimit = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAEAAAAAABCAAAAAB7SjSgAAAAGklEQVR4nO3BAQ0AAADCoPdPbQ8HFAAAAHBvEAEAAWmM9GMAAAAASUVORK5CYII=");
        byte[] aboveLimit = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAEAEAAAABCAAAAACUiF+eAAAAGklEQVR4nO3BAQ0AAADCoPdPbQ8HFAAAAPBvEAIAAXV6XuIAAAAASUVORK5CYII=");
        Check(WicIconLoader.TryDecodePngToBgra32(atLimit, 48, 48, out _, out _, out _)
            && !WicIconLoader.TryDecodePngToBgra32(aboveLimit, 48, 48, out var rejected, out _, out _) && rejected.Length == 0,
            "WIC permits a 4096-pixel source and rejects 4097 before scaling");

        var adbOps = new AdbOperationAdapter(new AdbClient(Path.Combine(directory, "runtime")));
        var ops = new SrapOperationAdapter(adbOps, appTransport, manager.IsCurrent, manager.OperationToken);
        Check(!ops.CanListApps(admittedApp) && !ops.CanWriteFiles(admittedApp) && !ops.CanSyncClipboard(admittedApp),
            "catalog, files and clipboard cannot run on an App that lacks those handlers");
        Check(ops.AppCapture(admittedApp) is { LocalSourceKey: sharedPackage, Grant: "1", Label: "音乐示例" },
            "cooperative SrapOperationAdapter exposes AppCapture permission and optional localized label on bound App");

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
            appCapture: ops.AppCapture, attachmentToken: manager.OperationToken);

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

        // Live metadata enrichment updates localized name and icon without changing package identity or restarting audio
        string originalSourceId = appSource.Id;
        byte[] sampleIcon = [137, 80, 78, 71, 13, 10, 26, 10];
        bool metadataUpdated = audio.UpdateAppMetadata(admittedApp, new AndroidApp(sharedPackage, "抖音", 0, "media", sampleIcon));
        Check(metadataUpdated && appSource.Id == originalSourceId && appSource.App.Package == sharedPackage
            && appSource.App.Name == "抖音" && appSource.App.IconPng?.SequenceEqual(sampleIcon) == true,
            "UpdateAppMetadata enriches localized name and icon in place while preserving package identity");
        bool degraded = audio.UpdateAppMetadata(admittedApp, new AndroidApp(sharedPackage, sharedPackage, 0, "", null));
        Check(!degraded && appSource.App.Name == "抖音" && appSource.App.IconPng?.SequenceEqual(sampleIcon) == true,
            "UpdateAppMetadata never degrades resolved metadata back to package name or null icon");

        // Clean stop of app capture
        var removeApp = audio.RemoveAsync(appSource.Id);
        var stopReq = await ReadRequest("stream.stop");
        await Reply(stopReq, new() { ["streamId"] = 2, ["stopped"] = true });
        await removeApp;

        // Anti-duplicate display check via HasOpenDisplay
        await using var displays = new AndroidVirtualDisplayManager(() => new CooperativeFakeDisplayClient());
        await displays.OpenAsync(adb, AndroidApp.DeviceAudio, 100, 100, ct);
        Check(displays.HasOpenDisplay(admittedApp, AndroidApp.DeviceAudioPackage),
            "HasOpenDisplay recognizes an open interactive ADB mirror from the bound App handle");
        await displays.CloseDeviceAsync(admittedApp);
        Check(!displays.HasOpenDisplay(adb, AndroidApp.DeviceAudioPackage),
            "CloseDeviceAsync via bound App handle closes the interactive ADB mirror");

        var exclusiveSource = await audio.AddAsync(adb, AndroidApp.DeviceAudio, keepPhoneAudio: false);
        var exclusiveLease = exclusiveSource.Lifetime.Token;
        await displays.OpenAsync(adb, AndroidApp.DeviceAudio, 0, 0, manager.OperationToken(adb));
        manager.SetConnectionPolicy(profileId, AndroidConnectionPolicy.PreferApp);
        Check(!exclusiveLease.IsCancellationRequested && displays.HasOpenDisplay(adb) && audio.Sources.Count == 1,
            "a preference change preserves the admitted display and audio session");
        manager.SetConnectionPolicy(profileId, AndroidConnectionPolicy.AppOnly);
        Check(exclusiveLease.IsCancellationRequested && !displays.HasOpenDisplay(adb) && manager.IsCurrent(admittedApp),
            "App Only retires active ADB audio and display leases together while App stays admitted");
        await audio.SuspendUnavailableAsync(manager.IsCurrent);
        Check(audio.Sources.Count == 0 && adbStarts == adbStops, "the retired capture releases its transport exactly once");
        manager.SetConnectionPolicy(profileId, AndroidConnectionPolicy.Automatic);
        var formerToken = manager.OperationToken(admittedApp);
        manager.SetConnectionPolicy(profileId, AndroidConnectionPolicy.AdbOnly);
        Check(manager.ForFeature(adb, PhoneFeature.SharedScreen) == adb, "ADB Only selects the ADB mirror after retiring the App session");
        Check(manager.RequestedScreenSession(manager.Get(adb)) == null, "ADB Only suppresses an otherwise authorized remote App projection");
        Check(formerToken.IsCancellationRequested && manager.ForFeature(adb, PhoneFeature.Volume) == null &&
            manager.ForFeature(adb, PhoneFeature.Capture, sharedPackage) == adb && manager.IsCurrent(adb),
            "ADB Only retires a live authenticated App without disturbing ADB");
        manager.SetConnectionPolicy(profileId, AndroidConnectionPolicy.Automatic);
        var nextAccept = AcceptSrapFixtureAsync(listener, cert, identity.Fingerprint, Guid.NewGuid().ToString("N"), (JsonArray)caps.DeepClone(), ct);
        using var nextSession = await new SrapClient(identity).ConnectAsync(endpoint, serverPin, ct);
        using var nextRemote = await nextAccept;
        var nextApp = appTransport.Admit(store.Profile, nextSession);
        Check(!manager.IsCurrent(admittedApp) && manager.IsCurrent(nextApp) && !manager.OperationToken(nextApp).IsCancellationRequested,
            "restoring the App requires a fresh authenticated generation and cannot revive a stale handle");

        // A late automatic handshake must neither replace a newer paired attachment nor revoke its pin.
        foreach (bool remoteDenied in new[] { false, true })
        {
            appTransport.Close(profileId);
            var pendingReconnect = appTransport.ReconnectAsync(store.Profile, ct);
            using var delayed = await AcceptSrapFixtureAsync(listener, cert, identity.Fingerprint, null, [], ct);
            var newerAccept = AcceptSrapFixtureAsync(listener, cert, identity.Fingerprint, Guid.NewGuid().ToString("N"), (JsonArray)caps.DeepClone(), ct);
            using var newerSession = await new SrapClient(identity).ConnectAsync(endpoint, serverPin, ct);
            using var newerRemote = await newerAccept;
            var paired = store.RegisterApp(serverPin, endpoint, store.ManagementRevision);
            var newer = appTransport.Admit(paired, newerSession);
            if (remoteDenied)
                await SrapClient.WriteAsync(delayed, "event", new() { ["name"] = "session.error", ["error"] = "not_paired" }, ct);
            else
                await SrapClient.WriteAsync(delayed, "capabilities", new() { ["capabilityRevision"] = 1, ["entries"] = caps.DeepClone() }, ct,
                    session: Guid.NewGuid().ToString("N"));
            Check(ReferenceEquals(await pendingReconnect, newer) && manager.IsCurrent(newer) && !store.Profile.AppTrustRevoked,
                (remoteDenied ? "a stale not_paired reply" : "a late successful dial") + " preserves the newer authenticated connection");
        }

        // Revocation immediately invalidates cooperative audio attachment
        appTransport.RevokeTrust(profileId, serverPin);
        Check(!manager.IsCurrentAudioAttachment(nextApp) && manager.BoundAppForAudio(adb) == null,
            "revoking App trust immediately invalidates cooperative audio attachment");

        manager.SetConnectionPolicy(profileId, AndroidConnectionPolicy.AdbOnly);
        Check(manager.ForFeature(adb, PhoneFeature.Files) == adb && manager.ForFeature(adb, PhoneFeature.Volume) == null
            && !manager.IsCurrent(admittedApp), "ADB Only keeps ADB features after App revocation");
        manager.SetConnectionPolicy(profileId, AndroidConnectionPolicy.Automatic);
        var restoredApp = store.RegisterApp(serverPin, endpoint, store.ManagementRevision);
        await using var closingTransport = new SrapPhoneTransport(store, Path.Combine(directory, "client-identity"));
        var ending = closingTransport.ReconnectAsync(restoredApp, ct);
        using var shuttingDown = await AcceptSrapFixtureAsync(listener, cert, identity.Fingerprint, null, [], ct);
        await Task.WhenAll(closingTransport.DisposeAsync().AsTask(), closingTransport.DisposeAsync().AsTask()).WaitAsync(ct);
        try { await ending; throw new InvalidOperationException("Shutdown kept a dial alive"); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        Check(!closingTransport.IsDialing(restoredApp.Id), "concurrent shutdown callers await retirement of outstanding dials");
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
