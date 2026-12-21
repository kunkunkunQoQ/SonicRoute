using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Concentus;
using Concentus.Enums;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    private static int _checks;
    private static void Check(bool condition, string name) { if (!condition) throw new Exception("FAIL " + name); _checks++; Console.WriteLine("PASS " + name); }
    public static async Task<int> Main(string[] args)
    {
        if (args is ["--group-pcm"])
        {
            static float Read(float gain, float mirror, bool smart)
            {
                var source = new AndroidPcmSource { Volume = .8f, SmartVolume = smart, MirrorGain = mirror, GroupGain = gain };
                source.Write(Enumerable.Repeat(.125f, 4096).ToArray());
                var output = new byte[512 * sizeof(float)];
                source.Read(output, 0, output.Length);
                return MemoryMarshal.Cast<byte, float>(output)[256];
            }
            foreach (bool smart in new[] { false, true })
            {
                float baseline = Read(1, 1, smart);
                Check(baseline > 0 && Math.Abs(Read(.5f, 1, smart) - baseline * .5f) < .00001f, "single group gain on receiver");
                Check(Math.Abs(Read(.5f, 2, smart) - baseline) < .00001f, "independent mirror boost on receiver");
                Check(Read(0, 2, smart) == 0, "zero gain silences receiver");
            }
            return 0;
        }
        if (args is ["--live-current-output", var directory, var serial, var serverPort, var report])
        {
            await LiveCurrentOutputAsync(directory, serial, int.Parse(serverPort), report);
            return 0;
        }
        string? logRoot = args.Length >= 2 && args[0] is ("--decoder-settings" or "--android-hevc-start" or "--android-hevc-recovery" or "--gamepad-window" or "--airplay-window-modes") && args.Contains("--file-log") ? args[1] : null;
        if (logRoot != null) Directory.CreateDirectory(logRoot);
        using var fileLog = logRoot == null ? null : new StreamWriter(Path.Combine(logRoot, "console.log")) { AutoFlush = true };
        if (fileLog != null) { Console.SetOut(fileLog); Console.SetError(fileLog); }
        try
        {
            if (args is ["--live-adb-volume", var volumeRuntime, var volumeTrusted])
            { await LiveChannelsAsync(volumeRuntime, volumeTrusted, adbVolumeOnly: true); return 0; }
            if (args is ["--live-adb-fallback", var fallbackRuntime, var fallbackTrusted])
            { await LiveChannelsAsync(fallbackRuntime, fallbackTrusted, adbFallback: true); return 0; }
            if (args is ["--live-trusted-endpoint-soak", var runtime, var trusted, var address, var forSeconds]
                && System.Net.IPEndPoint.TryParse(address, out var endpoint) && int.TryParse(forSeconds, out int durationSeconds) && durationSeconds is >= 1 and <= 86400)
            { await LiveChannelsAsync(runtime, trusted, durationSeconds, endpoint: endpoint); return 0; }
            if (args is ["--live-network-transition", var knownRuntime, var knownTrusted, var lastAddress] && System.Net.IPEndPoint.TryParse(lastAddress, out var lastEndpoint))
            { await LiveChannelsAsync(knownRuntime, knownTrusted, monitorNetwork: true, endpoint: lastEndpoint); return 0; }
            if (args is ["--live-network-transition", var netRuntime, var netTrusted])
            { await LiveChannelsAsync(netRuntime, netTrusted, monitorNetwork: true); return 0; }
            if (args is ["--live-channel-media", var runtimeMedia, var trustedMedia])
            { await LiveChannelsAsync(runtimeMedia, trustedMedia, media: true); return 0; }
            if (args is ["--live-channel-soak", var runtimeSoak, var trustedSoak, var duration] && int.TryParse(duration, out int secondsSoak)
                && secondsSoak is >= 3 and <= 43200)
            { await LiveChannelsAsync(runtimeSoak, trustedSoak, secondsSoak); return 0; }
            if (args is ["--live-channels", var runtimeDirectory, var trustedDirectory])
            { await LiveChannelsAsync(runtimeDirectory, trustedDirectory); return 0; }
            if (args is ["--srap-ui-fixture", var uiDirectory]) { await SrapUiFixtureAsync(uiDirectory); return 0; }
            if (args is ["--srap-ui-sharing-fixture", var sharingUi]) { await SrapUiFixtureAsync(sharingUi, sharing: true); return 0; }
            if (args is ["--srap-paired-ui-ops", var operations]) { CheckPairedWindowOperations(operations); return 0; }
            if (args is ["--srap-stage2a", var fixtureDirectory]) { await SrapStage2ACheckAsync(fixtureDirectory); return 0; }
            if (args is ["--srap-stage2b", var aliasDirectory, var aliasVectors]) { await SrapAliasChecksAsync(aliasDirectory, aliasVectors); return 0; }
            if (args is ["--system-phone", var systemDir]) { await SystemPhoneChecksAsync(systemDir); return 0; }
            if (args is ["--srap-pcm", var pcmDirectory, var pcmVectors]) { await SrapPcmChecksAsync(pcmDirectory, pcmVectors); return 0; }
            if (args is ["--srap-pc-listen", var listenDirectory]) { await SrapPcListenChecksAsync(listenDirectory); return 0; }
            if (args is ["--pc-listen-wave", var waveDirectory, var ownerPid]) { await PcListenWaveAsync(waveDirectory, int.Parse(ownerPid)); return 0; }
            if (args is ["--pc-listen-audit"]) { await PcListenAuditAsync(); return 0; }
            if (args is ["--play-owned-wav"]) { await PlayOwnedFixtureWaveAsync(); return 0; }
            if (args is ["--pc-listen-meter-probe", var meterDirectory]) { await PcListenMeterProbeAsync(meterDirectory); return 0; }
            if (args is ["--srap-capture", var srapCaptureDirectory]) { await SrapCaptureChecksAsync(srapCaptureDirectory); return 0; }
            if (args is ["--wifi-alias-proof", var wifiProofDirectory]) { await WifiAliasPairChecksAsync(wifiProofDirectory); return 0; }
            if (args is ["--cooperative-compat", var coopDirectory]) { await CooperativeCompatChecksAsync(coopDirectory); return 0; }
            if (args is ["--srap-live-alias", var aliasData, var adbTransportId, var conflictPreference])
            { await SrapLiveAliasAsync(aliasData, adbTransportId, conflictPreference); return 0; }
            if (args is ["--srap-live-volume", var srapVolumeDirectory])
            { await RunWithTrustedPhoneAsync(srapVolumeDirectory, SrapVerifyVolumeStepAsync); return 0; }
            if (args is ["--srap-volume", var srapVolumeFixture]) { await SrapVolumeChecksAsync(srapVolumeFixture); return 0; }
            if (args is ["--srap-business", var businessDir, var businessVectors]) { await SrapBusinessVectorsAsync(businessDir, businessVectors); return 0; }
            if (args is ["--srap-browse-recovery", var browseDir]) { await SrapBrowseRecoveryAsync(browseDir); return 0; }
            if (args is ["--srap-media-state", var mediaDir, var mediaVectors]) { await SrapMediaStateFixtureAsync(mediaDir, mediaVectors); return 0; }
            if (args.Length is 2 or 3 && args[0] == "--srap-live-media")
            {
                string package = (args.Length == 2 ? "fixture" : args[2]) switch
                {
                    "fixture" or "fixture-control" => "org.sonicroute.app", "mt" => "bin.mt.plus", _ => throw new ArgumentException("Choose a supported test player.")
                };
                await RunWithTrustedPhoneAsync(args[1], async (s, ct) => {
                    await SrapVerifyMediaStateAsync(s, package, ct);
                    if (args.Length == 3 && args[2] == "fixture-control") await ControlOwnedMediaFixtureAsync(s, ct);
                });
                return 0;
            }
            if (args is ["--srap-stream-ownership", var streamDirectory, "screen"])
            { await SrapScreenOwnershipAsync(streamDirectory); return 0; }
            if (args.Length is 2 or 3 && args[0] == "--srap-live-soak")
            {
                int seconds = args.Length == 2 ? 180 : int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
                if (seconds is < 3 or > 43200) throw new ArgumentOutOfRangeException(nameof(seconds), "Choose 3 to 43200 seconds.");
                await RunWithTrustedPhoneAsync(args[1], (s, ct) => SrapVerifySoakAsync(s, seconds, ct), TimeSpan.FromSeconds(seconds + 45));
                return 0;
            }
            if (args is ["--srap-soak-check", var soakFixture]) { await SrapSoakFixtureAsync(soakFixture); return 0; }
            if (args is ["--srap-local-public-pin", var testProfile])
            {
                using var identity = new SrapIdentity(testProfile);
                Console.WriteLine(Convert.ToHexString(identity.Fingerprint));
                return 0;
            }
            if (args is ["--srap-nearby-vectors", var nearbyVectors])
            {
                var fields = File.ReadLines(nearbyVectors).Where(line => line.Contains('=')).Select(line => line.Split('=', 2))
                    .ToDictionary(pair => pair[0], pair => pair[1]);
                byte[] Bytes(string name)
                {
                    int[] ends = fields[name].Split("..").Select(v => Convert.ToInt32(v, 16)).ToArray();
                    return Enumerable.Range(ends[0], ends[1] - ends[0] + 1).Select(v => (byte)v).ToArray();
                }
                var transcript = SrapClient.NearbyTranscript(Bytes("inviteId"), Bytes("phoneNonce"), Bytes("pcNonce"),
                    Bytes("androidSpkiSha256"), Bytes("pcSpkiSha256"), int.Parse(fields["minor"]));
                Check(Convert.ToHexString(SrapClient.NearbyCommitment(Bytes("pcSpkiSha256"), Bytes("pcNonce"))) == fields["commitment"], "nearby nonce commitment");
                Check(transcript.Length == int.Parse(fields["transcriptBytes"]) &&
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(transcript)) == fields["transcriptSha256"], "nearby signed transcript");
                Check(SrapClient.NearbyCode(transcript) == fields["comparison"], "nearby eight digit comparison");
                return 0;
            }
            if (args is ["--srap-live-capture", var srapLiveCaptureDirectory])
            { await RunWithTrustedPhoneAsync(srapLiveCaptureDirectory, SrapVerifyCaptureAsync); return 0; }
            if (args is ["--srap-live-qq-icon", var iconDirectory, var expectedIcon, var receivedIcon])
            {
                await RunWithTrustedPhoneAsync(iconDirectory, async (session, ct) => {
                    const string package = "com.tencent.qqmusic";
                    if (expectedIcon.Length != 64 || !expectedIcon.All(char.IsAsciiHexDigitUpper)) throw new ArgumentException("Expected an Android SHA256.");
                    var reply = await session.RequestAsync("catalog.icon", "catalog.apps", new() { ["appKey"] = package }, ct);
                    var png = SrapOperationAdapter.ReadIcon(reply, package) ?? throw new InvalidDataException("Missing package icon.");
                    if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png)) != expectedIcon) throw new InvalidDataException("Launcher icon differs.");
                    using var output = new FileStream(receivedIcon, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await output.WriteAsync(png, ct);
                    Console.WriteLine($"PASS package={package} png48=matched sha256={expectedIcon}");
                }, TimeSpan.FromSeconds(12));
                return 0;
            }
            if (args is ["--srap-live-capture", var audioDirectory, var fixturePackage] && fixturePackage is "bin.mt.plus" or "cn.wenyu.bodian")
            { await RunWithTrustedPhoneAsync(audioDirectory, (s, ct) => SrapVerifyCaptureAsync(s, ct, fixturePackage)); return 0; }
            if (args is ["--srap-live-screen", var srapLiveScreenDirectory])
            { await RunWithTrustedPhoneAsync(srapLiveScreenDirectory, SrapVerifyScreenAsync); return 0; }
            if (args is ["--srap-screen-frames"]) { SrapScreenFramesCheck(); return 0; }
            if (args.Length is 2 or 3 && args[0] is "--srap-live-pcm" or "--srap-live-nearby" or "--srap-live-owned-player" or "--srap-live-nearby-player")
            { await SrapLivePcmAsync(args[1], args.Length == 3 ? args[2] : "current",
                args[0] is "--srap-live-nearby" or "--srap-live-nearby-player",
                args[0] is "--srap-live-owned-player" or "--srap-live-nearby-player"); return 0; }
            if (args is ["--srap-live", var liveDirectory]) { await SrapLiveAsync(liveDirectory); return 0; }
            if (args is ["--srap-live-revoke", var revokeDirectory]) { await SrapLiveRevokeAsync(revokeDirectory); return 0; }
            if (args is ["--gemini-android-contract", var output, var vectors])
            {
                await GeminiAndroidContractAsync(output, vectors);
                return 0;
            }
            if (args.Length > 0 && args[0] == "--airplay-listen") { await AirPlayLoopbackAsync(args.Contains("--prefer-hevc"), args.Contains("--require-code")); return 0; }
            if (args.Length > 0 && args[0] == "--airplay-phone-output") { await AirPlayPhoneOutputAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--airplay-eld-decode") { AirPlayEldFixture(args[1], args[2]); return 0; }
            if (args.Length > 0 && args[0] == "--airplay-window-modes") { await AirPlayWindowModesAsync(); return 0; }
            if (args is ["--android-file-directory"]) { await AndroidFileDirectoryAsync(); return 0; }
            if (args is ["--android-files-live", var adbFilesDirectory]) { await AndroidFilesLiveAsync(adbFilesDirectory); return 0; }
            if (args.Length > 0 && args[0] == "--decoder-settings") { await DecoderSettingsAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--audio-latency") { await AudioLatencyChecksAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--raw-pcm") { await RawPcmChecksAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--android-hevc-start") { await AndroidHevcStartAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--android-hevc-recovery") { await AndroidHevcStartAsync(args[1], checkResize: true); return 0; }
            if (args.Length > 0 && args[0] == "--gamepad-window") { await CheckGamepadProtocolAndZeroIdleWindowAsync(); return 0; }
            if (args is ["--display-control-queue"]) { await CheckDisplayControlQueueAsync(); return 0; }
            if (args.Length > 0 && args[0] == "--identity-review") { await IdentityReviewAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--display-concurrency") { await DisplayConcurrencyAsync(args[1], args.ElementAtOrDefault(2)); return 0; }
            if (args.Length > 0 && args[0] == "--idle-retirement") { await IdleRetirementAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--display-memory") { await DisplayMemoryAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--stream-performance")
            {
                if (args.Contains("--video-probe")) await StreamVideoProbeAsync(args[1]);
                else await StreamPerformanceAsync(args[1], args.Contains("--pcm-only"));
                return 0;
            }
            if (args is ["--wireless-reconnect-live", var phoneFile, var savedHost])
            { await CheckLiveWirelessReconnectAsync(phoneFile, System.Net.IPAddress.Parse(savedHost)); return 0; }
            if (args.Length > 0 && args[0] == "--pairing-fixes") { await PairingFixesAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--managed-connections") { await ManagedConnectionsAsync(args[1]); return 0; }
            if (args is ["--capture-restore", var captureDirectory]) { await CheckCaptureRestoreAsync(captureDirectory); return 0; }
            if (args.Length > 0 && args[0] == "--mdns-discovery") { await MdnsDiscoveryChecksAsync(args.Contains("--lan")); return 0; }
            if (args.Length > 0 && args[0] == "--default-output") { await DefaultOutputAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--self-impl-fixes") { await SelfImplementationFixesAsync(args[1]); return 0; }
            if (args is ["--direct-adb"]) { await CheckDirectAndArbitratedTransportAsync(); return 0; }
            if (args is ["--adb-wire"]) { await CheckAdbSocketClientAsync(); await CheckDirectAdbAsync(); return 0; }
            if (args is ["--socket-generation"]) { await CheckSocketGenerationAsync(); return 0; }
            if (args is ["--socket-generation-server", var port, var hardware]) { await RunSocketGenerationServerAsync(int.Parse(port), hardware); return 0; }
            if (args.Length > 0 && args[0] == "--stream-settings") { await StreamSettingsAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--encoder-catalog") { await EncoderCatalogAsync(args[1], args[2]); return 0; }
            if (args.Length > 0 && args[0] == "--device-audio") { await DeviceAudioAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--media-log-tail") { await MediaLogTailAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--output-latency-live") { await OutputLatencyLiveAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--output-startup") { await OutputStartupAsync(args[1]); return 0; }
            if (args.Length is >= 2 and <= 4 && args[0] == "--phone-sink-hardware")
            { await CheckPhoneSinkHardwareAsync(args[1], args.ElementAtOrDefault(2), args.ElementAtOrDefault(3)); return 0; }
            if (args.Length is 5 or 6 && args[0] == "--phone-route-switch-live")
            { await CheckPhoneRouteSwitchLiveAsync(args[1], args[2], args[3], args[4], args.ElementAtOrDefault(5)); return 0; }
            if (args.Length == 2 && args[0] == "--receive-mirrors") { await CheckAndroidReceiveMirrorsAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--explicit-output") { await ExplicitOutputAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--explicit-output-live") { await ExplicitOutputLiveAsync(args[1], args[2]); return 0; }
            if (args.Length > 0 && args[0] == "--output-switch-latency-live") { await ExplicitOutputLiveAsync(args[1], args[2], allowSilence: true); return 0; }
            if (args.Length > 0 && args[0] == "--device-actions") { await DeviceActionsAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--pc-to-phone-live") { await PcToPhoneLiveAsync(args); return 0; }
            if (args.Length > 0 && args[0] == "--phone-demand") { await PhoneDemandAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--current-integration") { await CurrentIntegrationAsync(args[1]); return 0; }
            if (args.Length > 0 && args[0] == "--package") { await PackageAsync(args); return 0; }
            if (args.Length > 0 && args[0] == "--media") { await MediaDeviceAsync(args); return 0; }
            if (args.Length > 0 && args[0] == "--catalog-retained") { await RetainedCatalogAsync(args); return 0; }
            if (args.Length > 0 && args[0] == "--connection-state") { await ConnectionStateAsync(args); return 0; }
            if (args.Length > 0 && args[0] == "--phone-library") { await PhoneLibraryAsync(args); return 0; }
            if (args.Length > 0 && args[0] is "--catalog" or "--live") { await DeviceAsync(args); return 0; }
            if (args.Length != 0) throw new ArgumentException("Unknown check or invalid arguments: " + args[0]);
            await ModulesAsync(); Console.WriteLine($"PASS {_checks} focused assertions"); return 0;
        }
        catch (Exception ex)
        {
            if (ex is SrapException { WireReason: { } reason } && reason.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                Console.Error.WriteLine("SRAP reason=" + reason);
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
    private static async Task PackageAsync(string[] args)
    {
        var adb = new AdbClient(Path.Combine(args[1], "AndroidRuntime"));
        new VirtualDisplayRuntime(adb).Validate();
        adb.ValidateCatalog();
        Check(!File.Exists(Path.Combine(adb.RuntimeDirectory, "adb.exe"))
            && !File.Exists(Path.Combine(adb.RuntimeDirectory, "AdbWinApi.dll"))
            && !File.Exists(Path.Combine(adb.RuntimeDirectory, "AdbWinUsbApi.dll"))
            && !File.Exists(Path.Combine(adb.RuntimeDirectory, "ADB-NOTICE.txt"))
            && !File.Exists(Path.Combine(adb.RuntimeDirectory, "scrcpy-server"))
            && !File.Exists(Path.Combine(adb.RuntimeDirectory, "VirtualDisplay", "scrcpy.exe"))
            && !File.Exists(Path.Combine(adb.RuntimeDirectory, "VirtualDisplay", "SDL2.dll")),
            "packaged catalog matches compiled runtime manifest without ADB/FFmpeg/SDL2/scrcpy binaries");
        string cmd = AdbVideoStreamTransport.BuildServerShellCommand("/data/local/tmp/sonicroute-video-server.jar",
            new VideoStreamOpenRequest(new AndroidDevice("offline-package-check", "Offline", "device", false),
                new AndroidApp("cn.test.app", "Offline", 123, "other"), "1234abcd", new VideoServerOptions()));
        Check(cmd.Contains("org.sonicroute.android.SonicRouteServer") && cmd.Contains("socket_prefix=sonicroute")
            && cmd.Contains("new_display") && cmd.Contains("start_app=cn.test.app"),
            "in-process video transport formats SonicRouteServer options cleanly without external binaries");
        await CheckVideoStage2Async();
        await File.WriteAllTextAsync(args[2], JsonSerializer.Serialize(new { Package = Path.GetFullPath(args[1]), Success = true,
            ManifestFiles = 1, DeviceAccess = false, Assertions = _checks }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PASS {_checks} package assertions; no phone access or capture.");
    }
    private static async Task ModulesAsync()
    {
        var devices = AdbClient.ParseDevices("List of devices attached\nadb-a._adb-tls-connect._tcp device model:Test_Phone\nusb unauthorized\nadb-e1868f06-7gMgqD (2)._adb-tls-connect._tcp device product:fuxi model:2211133C device:fuxi transport_id:56\n");
        await CheckPhoneManagementAsync();
        Check(devices.Count == 3 && devices[0].IsWifi && !devices[1].IsWifi && devices[1].State == "unauthorized"
            && devices[2].IsWifi && devices[2].State == "device"
            && devices[2].Serial == "adb-e1868f06-7gMgqD (2)._adb-tls-connect._tcp"
            && devices[2].Name == "2211133C" && devices[2].TransportId == "56"
            && AndroidDeviceIdentity.Key(devices[2]) == "device:e1868f06", "ADB Wi-Fi, mDNS collision suffix with spaces, and unauthorized states");
        bool rejected = false; try { AdbClient.ValidatePackage("cn.test.app;id"); } catch (ArgumentException) { rejected = true; }
        Check(rejected, "reject shell metacharacters in package");
        var pcm = new AndroidPcmSource();
        pcm.Write(new float[] { 1, -1, 0.5f, -0.5f }); pcm.Volume = 0.25f;
        byte[] read = new byte[16]; pcm.Read(read, 0, read.Length);
        Check(MemoryMarshal.Cast<byte, float>(read).SequenceEqual(new float[] { 0.25f, -0.25f, 0.125f, -0.125f }), "PCM applies only source volume");
        pcm.Write(new float[] { 1, 1 }); pcm.Volume = 0; pcm.Read(read, 0, 16);
        Check(read.All(b => b == 0), "source mute and underrun produce zero PCM");
        pcm.Volume = 1; pcm.Write(new float[24000]); pcm.Write(new float[24000]);
        Check(pcm.BufferedSamples <= 24000 && pcm.DroppedSamples > 0, "bounded queue trims stale latency");
        pcm.Clear(); Check(pcm.BufferedSamples == 0, "clear releases queued audio");
        CheckPcmWrapAndGain();
        await CheckAdbSocketClientAsync();
        await CheckDirectAdbAsync();
        await CheckVideoStage2Async();
        byte[] wire = BuildWire();
        var receiver = new ScrcpyOpusReceiver(); var decoded = new AndroidPcmSource(); int firstFrames = 0;
        try { await receiver.ReceiveAsync(new FragmentedStream(wire), decoded, () => firstFrames++, default); } catch (EndOfStreamException) { }
        Check(receiver.PacketsDecoded == 5 && firstFrames == 1, "fragmented scrcpy stream decodes five real Opus frames");
        Check(decoded.NonSilentSamplesWritten > 0 && decoded.SamplesWritten == (960 * 5 - 312) * 2, "Opus pre-skip and audible PCM");
        Check(receiver.LastTimestampUs == 80000, "microsecond timestamps preserved");
        var largeConfig = new byte[wire.Length + 8192];
        wire.AsSpan(0, 35).CopyTo(largeConfig);
        BinaryPrimitives.WriteUInt32BigEndian(largeConfig.AsSpan(12), 19 + 8192);
        wire.AsSpan(35).CopyTo(largeConfig.AsSpan(35 + 8192));
        var grown = new ScrcpyOpusReceiver();
        try { await grown.ReceiveAsync(new FragmentedStream(largeConfig), new(), () => { }, default); } catch (EndOfStreamException) { }
        Check(grown.PacketsDecoded == 5, "pooled packet storage grows for a valid large configuration and preserves decoding");
        var rebased = new ScrcpyOpusReceiver();
        try { await rebased.ReceiveAsync(new MemoryStream(BuildWire(true)), new(), () => { }, default); } catch (EndOfStreamException) { }
        Check(rebased.PacketsDecoded == 5 && rebased.TimestampDiscontinuities == 1, "Android clock rebase clears stale PCM without terminating capture");
        byte[] badSize = wire[..35].ToArray(); // codec + config header + 19-byte OpusHead
        using (var malformed = new MemoryStream())
        {
            malformed.Write(badSize); WritePacket(malformed, 100000, new byte[262145]);
            malformed.Position = 0; bool failed = false;
            try { await new ScrcpyOpusReceiver().ReceiveAsync(malformed, new(), () => { }, default); } catch (InvalidDataException) { failed = true; }
            Check(failed, "reject oversized packet before decode");
        }
        bool disabled = false;
        try { await new ScrcpyOpusReceiver().ReceiveAsync(new MemoryStream(new byte[4]), new(), () => { }, default); } catch (InvalidDataException) { disabled = true; }
        Check(disabled, "explicit server-disabled stream is a failure");
        int transports = 0, disposed = 0, players = 0;
        var device = new AndroidDevice("fake", "Test", "device", true); var app = new AndroidApp("cn.test.app", "Test", 123, "media");
        await using var session = new AndroidAudioSession(() => { transports++; return new FakeTransport(wire, () => disposed++); }, (_, _) => { players++; return new FakePlayer(); });
        await session.StartAsync(device, app);
        Check(session.State.State == CaptureState.Receiving && session.State.SourceId == "android:fake:cn.test.app:123", "external source identity is independent of PID");
        await session.StartAsync(device, app); Check(transports == 1, "repeated drop does not duplicate capture");
        session.SetVolume(24); Check(Math.Abs(session.Pcm!.Volume - 0.24f) < 0.001, "session gain updates PCM adapter");
        session.SetMute(true); Check(session.Pcm!.Volume == 0 && session.State.Muted, "mute preserves volume preference");
        session.SetMute(false); Check(Math.Abs(session.Pcm!.Volume - 0.24f) < 0.001, "unmute restores volume");
        await session.SetOutputAsync("test-endpoint"); Check(players == 2 && session.State.OutputId == "test-endpoint", "routing replaces only the external source renderer");
        await session.StopAsync(); Check(disposed == 1 && session.State.State == CaptureState.Idle && session.Pcm == null, "stop cancels stream and releases owned resources");
        await session.StartAsync(device, app); await session.StopAsync(); Check(transports == 2 && disposed == 2, "start-stop can be repeated without leaked transport");
        await session.StartAsync(device, app);
        await session.StartAsync(device with { Name = "Renamed phone" }, app);
        Check(transports == 3, "device identity uses serial rather than changing display metadata");
        await session.StartAsync(device, app with { Uid = 456 });
        Check(transports == 4 && disposed == 3 && session.State.SourceId == "android:fake:cn.test.app:456", "changed UID never reuses the previous capture");
        await session.StopAsync();
        await using var cleanup = new AndroidAudioSession(() => new FailingCleanupTransport(wire), (_, _) => new FakePlayer());
        await cleanup.StartAsync(device, app); await cleanup.StopAsync();
        Check(cleanup.State.State == CaptureState.Idle && cleanup.Pcm == null && cleanup.GetLog().Contains("Transport cleanup"), "transport cleanup failure still releases the PCM and session lifetime");
        int multiStarts = 0, multiStops = 0;
        var multiModes = new List<bool>();
        await using var multi = new AndroidAudioManager(() => new AndroidAudioSession(
            () => { multiStarts++; return new FakeTransport(wire, () => multiStops++, mode => multiModes.Add(mode)); }, (_, _) => new FakePlayer()));
        var first = await multi.AddAsync(device, app);
        var second = await multi.AddAsync(device, app with { Package = "cn.test.second", Uid = 124 });
        Check(ReferenceEquals(multi.FindSource(first.Id), first) && ReferenceEquals(multi.FindSource(second.Id), second)
            && multi.FindSource("missing-source") == null, "source identity lookup preserves independent targets and unknown identities");
        var stableSources = multi.Sources;
        first.Session.SetVolume(60);
        Check(ReferenceEquals(stableSources, multi.Sources) && stableSources[0].Session.State.Volume == 60,
            "source state updates reuse the registry snapshot and expose current state");
        int duplicateEvents = 0;
        void CountChange(AndroidAudioState _) => duplicateEvents++;
        first.Session.Changed += CountChange;
        first.Session.SetVolume(60); first.Session.SetMute(false);
        Check(duplicateEvents == 0, "unchanged gain controls do not notify UI or persistence subscribers");
        first.Session.SetVolume(100);
        first.Session.Changed -= CountChange;
        Check(multi.Sources.Count == 2 && multiStarts == 2 && multiStops == 0 && first.Session.State.State == CaptureState.Receiving,
            "adding a second application preserves the first independent capture");
        Check(!ReferenceEquals(first.Session.Pcm, second.Session.Pcm), "each application owns a distinct PCM queue");
        var duplicate = await multi.AddAsync(device, app, true, "another-output");
        Check(ReferenceEquals(first, duplicate) && multiStarts == 2 && first.Session.State.OutputId == null,
            "repeated multi-source drop preserves the existing stream and its route");
        first.Session.SetVolume(17); first.Session.SetMute(true);
        await first.Session.SetOutputAsync("first-output");
        Check(second.Session.Pcm!.Volume == 1 && !second.Session.State.Muted && second.Session.State.OutputId == null,
            "one application's volume mute and route do not change another");
        var switched = await multi.AddAsync(device, app, false, "ignored-new-output");
        Check(ReferenceEquals(multi.FindSource(first.Id), switched) && ReferenceEquals(multi.FindSource(second.Id), second),
            "replacing an audio mode publishes the new source to identity lookup without disturbing another app");
        Check(!ReferenceEquals(first, switched) && !switched.KeepPhoneAudio && multiModes.SequenceEqual(new[] { true, true, false })
            && multiStarts == 3 && multiStops == 1 && ReferenceEquals(multi.Sources[0], switched),
            "changing the drop zone reconnects only that app with the requested phone audio mode and stable position");
        Check(switched.Session.State.Volume == 17 && switched.Session.State.Muted && switched.Session.State.OutputId == "first-output"
            && second.Session.State.State == CaptureState.Receiving && ReferenceEquals(multi.Sources[1], second),
            "mode changes preserve the app's volume mute and output while another source continues");
        Check(ReferenceEquals(switched, await multi.AddAsync(device, app, false)) && multiStarts == 3,
            "repeating the same drop mode shares the existing connection");
        await multi.RemoveAsync(first.Id);
        Check(multi.FindSource(first.Id) == null && ReferenceEquals(multi.FindSource(second.Id), second),
            "removed identities disappear before their owned transport is released");
        Check(stableSources.Count == 2 && multi.Sources.Count == 1 && !ReferenceEquals(stableSources, multi.Sources),
            "source membership changes publish a new snapshot without mutating a previous reader's view");
        Check(multiStops == 2 && multi.Sources.Count == 1 && second.Session.State.State == CaptureState.Receiving,
            "exit releases only its selected source");
        var uidReplacement = await multi.AddAsync(device, second.App with { Uid = 456 });
        Check(multi.FindSource(second.Id) == null && ReferenceEquals(multi.FindSource(uidReplacement.Id), uidReplacement),
            "UID changes retire the old identity and publish the replacement");
        Check(multiStarts == 4 && multiStops == 3 && multi.Sources.Single().App.Uid == 456,
            "UID replacement affects only the matching package");
        await multi.StopAllAsync();
        Check(multi.FindSource(uidReplacement.Id) == null && multi.FindSource(first.Id) == null,
            "stop all clears the identity index together with source membership");
        Check(multi.Sources.Count == 0 && multiStops == 4, "stop all releases every independent source");
        await multi.StopAllAsync(); Check(multiStops == 4, "repeated stop all is idempotent");
        await using var pending = new AndroidAudioManager(() => new AndroidAudioSession(() => new PendingTransport(), (_, _) => new FakePlayer()));
        var pendingStart = pending.AddAsync(device, app);
        await pending.RemoveAsync(pending.Sources.Single().Id);
        bool cancelled = false; try { await pendingStart; } catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled && pending.Sources.Count == 0, "exit during startup cancels and joins only that source");
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new AndroidAudioManager(() => new AndroidAudioSession(() => new DelayedCleanupTransport(wire, releaseGate.Task), (_, _) => new FakePlayer()));
        var closingSource = await closing.AddAsync(device, app);
        var individualExit = closing.RemoveAsync(closingSource.Id);
        var applicationExit = closing.DisposeAsync().AsTask();
        Check(!applicationExit.IsCompleted, "application exit joins a source already removed from the visible registry");
        releaseGate.TrySetResult(); await Task.WhenAll(individualExit, applicationExit);
        Check(applicationExit.IsCompletedSuccessfully, "retiring sources finish cleanup before manager shutdown");
        int attempts = 0;
        await using var isolated = new AndroidAudioManager(() => new AndroidAudioSession(
            () => ++attempts == 1 ? new FakeTransport(wire, () => { }) : new RejectedTransport(), (_, _) => new FakePlayer()));
        var healthy = await isolated.AddAsync(device, app);
        bool newAppFailed = false; try { await isolated.AddAsync(device, app with { Package = "cn.test.rejected", Uid = 200 }); } catch (IOException) { newAppFailed = true; }
        Check(newAppFailed && healthy.Session.State.State == CaptureState.Receiving && isolated.Sources.Count == 2,
            "a failed new application leaves the existing capture running and exposes its own failed row");
        await VirtualDisplaysAsync(device, app);
        await PhoneSettingsAsync(device, app, wire);
        var playing = AndroidMediaState.Parse("{\"package\":\"cn.test.app\",\"title\":\"Track\",\"artist\":\"Artist\",\"playing\":true,\"actions\":50}");
        Check(playing.Playing && playing.CanToggle && playing.CanNext && playing.CanPrevious, "phone media actions expose the playing session controls");
        var concurrent = AndroidMediaState.Parse("{\"package\":\"cn.test.app\",\"title\":\"Track\",\"artist\":\"\",\"playing\":true,\"actions\":50,\"playingPackages\":[\"cn.test.app\",\"cn.test.second\",\"cn.test.app\"]}");
        Check(concurrent.PlayingPackages.SequenceEqual(new[] { "cn.test.app", "cn.test.second" }), "media protocol preserves distinct concurrently playing applications");
        Check(new AndroidConnectionQuality(20).SignalLevel == 4 && new AndroidConnectionQuality(60).SignalLevel == 4
            && new AndroidConnectionQuality(61).SignalLevel == 3 && new AndroidConnectionQuality(150).SignalLevel == 3
            && new AndroidConnectionQuality(151).SignalLevel == 2 && new AndroidConnectionQuality(300).SignalLevel == 2
            && new AndroidConnectionQuality(301).SignalLevel == 1 && new AndroidConnectionQuality(null).SignalLevel == 0,
            "connection signal decreases monotonically with measured RTT and clears on timeout");
        var paused = AndroidMediaState.Parse("{\"package\":\"cn.test.app\",\"title\":\"Track\",\"artist\":\"\",\"playing\":false,\"actions\":4}");
        Check(paused.CanToggle && !paused.CanNext && !paused.CanPrevious, "paused media enables only controls advertised by the phone");
        var timeline = AndroidMediaState.Parse("{\"package\":\"cn.test.app\",\"title\":\"Track\",\"artist\":\"Artist\",\"playing\":false,\"actions\":260,\"artwork\":\"AQID\",\"position\":211000,\"duration\":238000,\"speed\":1}");
        Check(timeline.CanSeek && timeline.CurrentPositionMs == 211000 && timeline.DurationMs == 238000
            && timeline.ArtworkPng!.SequenceEqual(new byte[] { 1, 2, 3 }), "media snapshot preserves artwork and paused playback timeline for seeking");
        string deltaLine = "{\"package\":\"cn.test.app\",\"title\":\"Track\",\"artist\":\"Artist\",\"playing\":true,\"actions\":260,\"position\":212000,\"duration\":238000}";
        var delta = AndroidMediaState.Parse(deltaLine, timeline);
        Check(ReferenceEquals(delta.ArtworkPng, timeline.ArtworkPng) && delta.PositionMs == 212000 && delta.Playing,
            "metadata-only events reuse the exact thumbnail while updating playback state");
        Check(AndroidMediaState.Parse(deltaLine.Replace("cn.test.app", "cn.test.other"), timeline).ArtworkPng == null
            && AndroidMediaState.Parse(deltaLine.Replace("\"position\"", "\"artwork\":\"\",\"position\""), timeline).ArtworkPng == null,
            "changing apps or explicitly clearing artwork cannot retain another track's thumbnail");
        Check(!(timeline with { DurationMs = 0 }).CanSeek, "unknown-duration media cannot offer a fabricated seek range");
        bool mediaError = false; try { AndroidMediaState.Parse("{\"error\":\"permission denied\"}"); } catch (IOException) { mediaError = true; }
        Check(mediaError, "media permission failures surface without fabricated track data");
        string mediaId = new string('a', 32);
        Check(AndroidMediaSessionClient.IsOwnedCommand("app_process / org.sonicroute.android.MediaSessionBridge " + mediaId, mediaId)
            && !AndroidMediaSessionClient.IsOwnedCommand("app_process / other.Bridge " + mediaId, mediaId)
            && !AndroidMediaSessionClient.IsOwnedCommand("org.sonicroute.android.MediaSessionBridge " + mediaId + "1", mediaId),
            "media cleanup matches only its exact helper and session id");
    }
    private static void CheckPcmWrapAndGain()
    {
        var pcm = new AndroidPcmSource();
        var expected = new Queue<float>();
        var random = new Random(311);
        long written = 0, consumed = 0, underflow = 0, nonSilent = 0;
        bool correct = true;
        for (int block = 0; block < 300; block++)
        {
            pcm.Volume = block % 3 == 0 ? 0 : block % 3 == 1 ? 0.35f : 1;
            pcm.HeaderGain = 2.3f;
            if (expected.Count < 4096)
            {
                float[] samples = new float[random.Next(32, 1200) * 2];
                for (int i = 0; i < samples.Length; i++)
                {
                    float value = i % 97 == 0 ? float.NaN : i % 101 == 0 ? float.PositiveInfinity
                        : i % 103 == 0 ? float.NegativeInfinity : (float)(random.NextDouble() * 4 - 2);
                    samples[i] = value; expected.Enqueue(value);
                    if (Math.Abs(value) > 0.0001f) nonSilent++;
                }
                written += samples.Length; pcm.Write(samples);
            }
            int requested = random.Next(32, 1600) * 2;
            byte[] read = Enumerable.Repeat((byte)0xcd, requested * sizeof(float) + 16).ToArray();
            int take = Math.Min(requested, expected.Count);
            pcm.Read(read, 8, requested * sizeof(float)); consumed += take; underflow += requested - take;
            var actual = MemoryMarshal.Cast<byte, float>(read.AsSpan(8, requested * sizeof(float)));
            float gain = pcm.Volume * pcm.HeaderGain;
            for (int i = 0; i < requested; i++)
            {
                float input = i < take ? expected.Dequeue() * gain : 0;
                float value = Math.Clamp(input, -1, 1);
                // Boosted playback uses the soft limiter above the 0.75 knee.
                if (gain > 1f)
                {
                    float u = (MathF.Abs(input) - 0.75f) * 4;
                    if (float.IsNaN(input)) value = 0;
                    else if (u > 0 && float.IsFinite(input))
                        value = MathF.CopySign(0.75f + 0.25f * (u / MathF.Sqrt(1 + u * u)), input);
                }
                correct &= actual[i].Equals(value);
            }
            correct &= read.AsSpan(0, 8).ToArray().All(b => b == 0xcd) && read.AsSpan(read.Length - 8).ToArray().All(b => b == 0xcd);
        }
        Check(correct && consumed > AndroidPcmSource.SampleRate * AndroidPcmSource.Channels,
            "PCM wraparound gain clipping mute NaN infinities offsets and underruns match scalar sample results");
        Check(pcm.SamplesWritten == written && pcm.SamplesConsumed == consumed && pcm.UnderflowSamples == underflow
            && pcm.NonSilentSamplesWritten == nonSilent && pcm.DroppedSamples == 0,
            "optimized PCM keeps sample diagnostics exact across multiple ring wraps");
    }
    private static async Task PhoneSettingsAsync(AndroidDevice device, AndroidApp app, byte[] wire)
    {
        string root = Path.Combine(AppContext.BaseDirectory, "settings-fixture-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "android-audio.json");
        var settings = new AndroidAudioSettingsStore(path);
        Check(settings.Get(app.Package) == new AndroidAppAudioSettings() && !File.Exists(path), "new phone settings start at full volume on system default without writing during load");
        Func<AndroidAudioSession> factory = () => new AndroidAudioSession(() => new FakeTransport(wire, () => { }), (_, _) => new FakePlayer());
        await using (var manager = new AndroidAudioManager(factory, settings))
        {
            var first = await manager.AddAsync(device, app, false);
            Check(first.Session.State.OutputId == null && first.Session.State.Volume == 100 && !first.KeepPhoneAudio,
                "new desktop-only phone source starts on system default independently of master output");
            first.Session.SetVolume(37); await first.Session.SetOutputAsync("saved-output");
            var second = await manager.AddAsync(device, app with { Package = "cn.test.settingssecond", Uid = 124 });
            Check(second.Session.State.Volume == 100 && second.Session.State.OutputId == null, "phone app preferences do not leak into another application");
        }
        await settings.FlushAsync();
        var restored = new AndroidAudioSettingsStore(path);
        Check(restored.Get(device, app.Package) == new AndroidAppAudioSettings(37, "saved-output"), "separate phone settings file survives a new store instance");
        await using (var manager = new AndroidAudioManager(factory, restored))
        {
            var first = await manager.AddAsync(device, app);
            Check(first.Session.State.Volume == 37 && first.Session.State.OutputId == "saved-output" && Math.Abs(first.Session.Pcm!.Volume - 0.37f) < 0.001,
                "newly created phone stream restores saved route and gain before reception");
            await first.Session.SetOutputAsync(null); first.Session.SetVolume(0);
            await manager.RemoveAsync(first.Id);
            var again = await manager.AddAsync(device, app);
            Check(again.Session.State.OutputId == null && again.Session.State.Volume == 0 && again.Session.Pcm!.Volume == 0,
                "explicit system-default selection and zero volume survive remove and re-add");
        }
        await restored.FlushAsync();
        Check(new AndroidAudioSettingsStore(path).Get(device, app.Package) == new AndroidAppAudioSettings(0, null), "system-default preference stays null after writing and reloading");
        string snapshot = File.ReadAllText(path);
        await restored.FlushAsync();
        Check(snapshot == File.ReadAllText(path) && !Directory.GetFiles(root, "*.tmp").Any(), "completed preference saves leave no temporary files or idle writes");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var orderedSettings = new AndroidAudioSettingsStore(Path.Combine(root, "concurrent.json"));
        await using var concurrent = new AndroidAudioManager(() =>
        {
            var session = new AndroidAudioSession(() => new FakeTransport(wire, () => { }), (_, _) => new FakePlayer());
            session.Changed += state =>
            {
                if (state.State == CaptureState.Receiving && state.Volume == 45)
                { entered.TrySetResult(); if (!release.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException("Fixture callback was not released."); }
            };
            return session;
        }, orderedSettings);
        var orderedSource = await concurrent.AddAsync(device, app);
        var older = Task.Run(() => orderedSource.Session.SetVolume(45));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            orderedSource.Session.SetVolume(67);
        }
        finally { release.Set(); }
        await older; await orderedSettings.FlushAsync();
        Check(orderedSource.Session.State.Volume == 67 && Math.Abs(orderedSource.Session.Pcm!.Volume - 0.67f) < 0.001f
            && new AndroidAudioSettingsStore(orderedSettings.FilePath).Get(device, app.Package).Volume == 67,
            "out-of-order source callbacks preserve current PCM gain and saved volume");
    }

    private static async Task MediaDeviceAsync(string[] args)
    {
        Trace.Listeners.Add(new TextWriterTraceListener(Console.Error)); Trace.AutoFlush = true;
        var adb = new AdbClient(args[1]);
        var device = (await adb.DevicesAsync(default)).FirstOrDefault(d => d.State == "device")
            ?? throw new IOException("No authorized phone; media device check not run.");
        var first = new TaskCompletionSource<AndroidMediaState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new AndroidMediaSessionClient(adb);
        var latency = new TaskCompletionSource<AndroidConnectionQuality>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ConnectionQualityChanged += quality => latency.TrySetResult(quality);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var watch = client.WatchAsync(device, state => first.TrySetResult(state), stop.Token);
        try
        {
            Task winner = await Task.WhenAny(first.Task, watch);
            if (winner == watch) await watch;
            var state = await first.Task.WaitAsync(stop.Token);
            var quality = device.IsWifi ? await latency.Task.WaitAsync(stop.Token) : null;
            if (quality != null)
            {
                Check(quality.RoundTripMs >= 0 && quality.SignalLevel is >= 1 and <= 4,
                    "existing phone connection responds to the matched latency ping without playback commands");
                Console.WriteLine($"CONNECTION RTT={quality.RoundTripMs:0.00}ms strength={quality.SignalLevel}/4");
            }
            Console.WriteLine($"MEDIA package={state.Package} title={state.Title} playing={state.Playing} actions={state.Actions} artwork={state.ArtworkPng?.Length ?? 0} position={state.PositionMs}/{state.DurationMs}");
            stop.Cancel();
            try { await watch; } catch (OperationCanceledException) { }
            string processes = await adb.RunAsync(default, "-s", device.Serial, "shell", "ps", "-A", "-o", "ARGS");
            Check(!processes.Contains("org.sonicroute.android.MediaSessionBridge"), "visible-panel metadata subscription ends and releases its remote helper");
            await File.WriteAllTextAsync(args[2], JsonSerializer.Serialize(new { Device = device, State = state, ConnectionQuality = quality, ControlsSent = 0,
                Scope = "Read metadata and callback connection; no playback or media key injected", Checks = _checks }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally { stop.Cancel(); try { await watch; } catch (OperationCanceledException) { } }
    }
    private static async Task VirtualDisplaysAsync(AndroidDevice device, AndroidApp app)
    {
        var clients = new List<FakeDisplay>();
        var displays = new AndroidVirtualDisplayManager(() => { var client = new FakeDisplay { ProcessId = clients.Count + 10000 }; clients.Add(client); return client; });
        var first = await displays.OpenAsync(device, app, -200, 50);
        Check(ReferenceEquals(first, await displays.OpenAsync(device, app, 900, 900)) && clients.Count == 1 && clients[0].X == -200,
            "repeated desktop drops reuse one independent window per app instead of spawning duplicates");
        await displays.OpenAsync(device, app with { Package = "cn.test.second", Uid = 124 }, 20, 30);
        Check(displays.Count == 2 && clients[1].X == 20 && clients[1].Y == 30, "distinct desktop apps keep separate windows at their requested location");
        Check(displays.FindApplication(10000)?.App.Package == app.Package
            && displays.FindApplication(10001)?.App.Package == "cn.test.second" && displays.FindApplication(9999) == null,
            "foreground viewer processes map to the exact phone application without process-name scans");
        clients[0].End.TrySetResult();
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!clients[0].Disposed && DateTime.UtcNow < deadline) await Task.Delay(5);
        Check(clients[0].Disposed && !clients[1].Disposed, "closing one virtual window releases only its own video client");
        await displays.DisposeAsync();
        Check(clients[1].Disposed && displays.Count == 0, "application shutdown joins every virtual display client");
        var pendingClient = new FakeDisplay { Pending = true };
        var pending = new AndroidVirtualDisplayManager(() => pendingClient);
        var starting = pending.OpenAsync(device, app, 0, 0);
        await pending.DisposeAsync();
        bool cancelled = false; try { await starting; } catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled && pendingClient.Disposed, "shutdown during virtual display startup cancels and cleans up its pending client");
        string cmd = AdbVideoStreamTransport.BuildServerShellCommand("/data/local/tmp/sonicroute-video-server.jar",
            new VideoStreamOpenRequest(device, app with { Name = "测试 Window \"title\"" }, "1234abcd", new VideoServerOptions()));
        Check(cmd.Contains("audio=false") && cmd.Contains(" new_display")
            && cmd.Contains("org.sonicroute.android.SonicRouteServer") && cmd.Contains("socket_prefix=sonicroute")
            && cmd.Contains("start_app=" + app.Package) && cmd.Contains("clipboard_autosync=false")
            && cmd.Contains("vd_system_decorations=false display_ime_policy=hide"),
            "virtual windows isolate video, target MIT SonicRouteServer, and destroy VD content when closed");
        Check(VirtualDisplayClient.IsOwnedServerCommand("app_process / org.sonicroute.android.SonicRouteServer 3.3.4 scid=1234abcd video=true", "1234abcd")
            && VirtualDisplayClient.IsOwnedServerCommand("app_process / com.genymobile.scrcpy.Server 3.3.4 scid=1234abcd video=true", "1234abcd")
            && !VirtualDisplayClient.IsOwnedServerCommand("app_process / org.sonicroute.android.SonicRouteServer 3.3.4 scid=1234abce", "1234abcd")
            && !VirtualDisplayClient.IsOwnedServerCommand("other.Process scid=1234abcd", "1234abcd")
            && !VirtualDisplayClient.IsOwnedServerCommand("org.sonicroute.android.SonicRouteServer scid=1234abcd0", "1234abcd"),
            "forced cleanup requires the exact owned server identity and cannot match another stream");
    }
    private sealed class FakeDisplay : IVirtualDisplayClient
    {
        internal readonly TaskCompletionSource End = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Pending, Disposed;
        internal int X, Y;
        public int ProcessId { get; init; }
        public Task Completion => End.Task;
        public async Task StartAsync(AndroidDevice device, AndroidApp app, int x, int y, CancellationToken token)
        { X = x; Y = y; if (Pending) await Task.Delay(Timeout.Infinite, token); }
        public void Activate() { }
        public ValueTask DisposeAsync() { Disposed = true; End.TrySetResult(); return ValueTask.CompletedTask; }
    }
    private static async Task DeviceAsync(string[] args)
    {
        string runtime = args[1], output = args[2];
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        var adb = new AdbClient(runtime); var devices = await adb.DevicesAsync(default);
        var device = devices.FirstOrDefault(d => d.State == "device") ?? throw new Exception("NOT TESTED: no authorized phone");
        var apps = await adb.AppsAsync(device, default);
        if (args[0] == "--catalog")
        {
            await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new { Device = device, Apps = apps }));
            Console.WriteLine($"CATALOG {apps.Count} apps, {apps.Count(a => a.IconPng?.Length > 0)} icons");
            foreach (var app in apps.Where(a => a.Package.Contains("bodian") || a.Package.Contains("cloudmusic") || a.Package.Contains("bili"))) Console.WriteLine($"{app.Name} {app.Package} UID={app.Uid}");
            return;
        }
        string package = args.Length > 3 ? args[3] : "cn.wenyu.bodian";
        int seconds = args.Length > 4 ? int.Parse(args[4]) : 120;
        var selected = apps.Single(a => a.Package == package);
        await using var session = new AndroidAudioSession(adb);
        session.Changed += state => Console.WriteLine($"STATE {state.State}: {state.Error}");
        session.SetVolume(30);
        var before = Process.GetCurrentProcess(); before.Refresh(); long startMemory = before.PrivateMemorySize64;
        var clock = Stopwatch.StartNew();
        AndroidPcmSource? pcm = null;
        Exception? failure = null;
        long packets = 0, clockRebases = 0;
        try
        {
        await session.StartAsync(device, selected, true);
        pcm = session.Pcm!;
        Console.WriteLine($"LIVE receiving {selected.Name}, UID={selected.Uid}, phone audio retained");
        for (int i = 0; i < seconds; i++)
        {
            await Task.Delay(1000);
            if (session.State.State != CaptureState.Receiving)
            { await Task.Delay(500); throw new Exception(session.State.Error ?? "Stream stopped: " + session.State.State); }
            if (i == 3) { session.SetVolume(20); session.SetMute(true); }
            if (i == 4) session.SetMute(false);
            if (i % 20 == 19) Console.WriteLine($"{i + 1}s packets={session.PacketsDecoded} nonSilent={pcm.NonSilentSamplesWritten} buffered={pcm.BufferedSamples}");
        }
        packets = session.PacketsDecoded;
        clockRebases = session.TimestampDiscontinuities;
        }
        catch (Exception ex) { failure = ex; }
        await session.StopAsync(); before.Refresh();
        var result = new { Device = device, Package = selected.Package, Uid = selected.Uid, ElapsedSeconds = clock.Elapsed.TotalSeconds,
            Success = failure == null, Error = failure?.Message, PacketsDecoded = packets, TimestampDiscontinuities = clockRebases, SamplesWritten = pcm?.SamplesWritten, NonSilentSamplesWritten = pcm?.NonSilentSamplesWritten,
            SamplesConsumed = pcm?.SamplesConsumed, DroppedSamples = pcm?.DroppedSamples, UnderflowSamples = pcm?.UnderflowSamples,
            MemoryStart = startMemory, MemoryEnd = before.PrivateMemorySize64, StateAfterStop = session.State.State.ToString(),
            Evidence = "Real phone -> scrcpy protocol -> managed Opus -> in-process PCM -> event-driven WASAPI consumption. Physical audibility and isolation against a second playing app not established by this probe.", Log = session.GetLog() };
        await File.WriteAllTextAsync(output, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine(session.GetLog());
        if (failure != null) throw failure;
        Console.WriteLine($"LIVE COMPLETE {packets} packets, {pcm?.NonSilentSamplesWritten} non-silent decoded samples, {pcm?.SamplesConsumed} samples consumed by WASAPI");
    }
    private static byte[] BuildWire(bool rebase = false)
    {
        using var output = new MemoryStream(); output.Write(Encoding.ASCII.GetBytes("opus"));
        byte[] header = new byte[19]; Encoding.ASCII.GetBytes("OpusHead").CopyTo(header, 0); header[8] = 1; header[9] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(10), 312); BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), 48000);
        WritePacket(output, 1UL << 63, header);
        using IOpusEncoder encoder = OpusCodecFactory.CreateEncoder(48000, 2, OpusApplication.OPUS_APPLICATION_AUDIO);
        float[] samples = new float[1920]; byte[] encoded = new byte[4000];
        for (int frame = 0; frame < 5; frame++)
        {
            for (int i = 0; i < 960; i++) { float value = (float)(0.2 * Math.Sin((frame * 960 + i) * 440 * 2 * Math.PI / 48000)); samples[i * 2] = samples[i * 2 + 1] = value; }
            int length = encoder.Encode(samples, 960, encoded, encoded.Length); WritePacket(output, (ulong)(rebase && frame == 3 ? 0 : frame * 20000), encoded[..length]);
        }
        return output.ToArray();
    }
    private static void WritePacket(Stream stream, ulong flags, byte[] payload)
    { byte[] header = new byte[12]; BinaryPrimitives.WriteUInt64BigEndian(header, flags); BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(8), payload.Length); stream.Write(header); stream.Write(payload); }
    private sealed class FragmentedStream(byte[] data) : MemoryStream(data)
    { public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(3, buffer.Length)], cancellationToken); }
    private sealed class HoldingStream(byte[] data) : MemoryStream(data)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { if (Position < Length) return await base.ReadAsync(buffer, cancellationToken); await Task.Delay(Timeout.Infinite, cancellationToken); return 0; }
    }
    private sealed class FakeTransport(byte[] data, Action disposed, Action<bool>? connected = null) : IAudioTransport
    {
        private Stream? _stream;
        public Task<Stream> ConnectAsync(AndroidDevice device, AndroidApp app, bool keepPhoneAudio, CancellationToken token)
        { connected?.Invoke(keepPhoneAudio); _stream = new HoldingStream(data); return Task.FromResult(_stream); }
        public ValueTask DisposeAsync() { _stream?.Dispose(); disposed(); return ValueTask.CompletedTask; }
    }
    private sealed class FakePlayer : IPcmPlayer { public void Play() { } public void Stop() { } public void Dispose() { } }
    private sealed class PendingTransport : IAudioTransport
    {
        public async Task<Stream> ConnectAsync(AndroidDevice device, AndroidApp app, bool keepPhoneAudio, CancellationToken token)
        { await Task.Delay(Timeout.Infinite, token); return Stream.Null; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class DelayedCleanupTransport(byte[] data, Task release) : IAudioTransport
    {
        private readonly Stream _stream = new HoldingStream(data);
        public Task<Stream> ConnectAsync(AndroidDevice device, AndroidApp app, bool keepPhoneAudio, CancellationToken token) => Task.FromResult(_stream);
        public async ValueTask DisposeAsync() { await release; _stream.Dispose(); }
    }
    private sealed class RejectedTransport : IAudioTransport
    {
        public Task<Stream> ConnectAsync(AndroidDevice device, AndroidApp app, bool keepPhoneAudio, CancellationToken token) => throw new IOException("simulated app rejection");
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class FailingCleanupTransport(byte[] data) : IAudioTransport
    {
        private readonly Stream _stream = new HoldingStream(data);
        public Task<Stream> ConnectAsync(AndroidDevice device, AndroidApp app, bool keepPhoneAudio, CancellationToken token) => Task.FromResult(_stream);
        public ValueTask DisposeAsync() { _stream.Dispose(); throw new IOException("simulated cleanup failure"); }
    }
}
