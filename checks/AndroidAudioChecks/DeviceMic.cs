using System.Text.Json;
using SonicRoute.AndroidAudio;

internal static partial class Program
{
    private static async Task DeviceMicAsync(string output)
    {
        Directory.CreateDirectory(output);
        var device = new AndroidDevice("scope-one", "One", "device", false, "hardware-one");
        var music = new AndroidApp("cn.test.music", "Music", 1001, "media");
        var whole = AndroidApp.DeviceAudio;
        var mic = AndroidApp.DeviceMic;
        Check(mic.IsDeviceMic && !whole.IsDeviceMic && !(music with { Uid = -1 }).IsDeviceMic
            && !(mic with { Uid = 5 }).IsDeviceMic && mic.Package == AndroidApp.DeviceMicPackage
            && AndroidApp.DeviceMicPackage != AndroidApp.DeviceAudioPackage,
            "phone microphone requires the exact reserved identity and its own source key");

        // Wire contract: direct microphone capture, raw PCM, no playback duplication, no UID filter.
        string micOptions = ScrcpyAdbTransport.CaptureOptions(mic, false);
        Check(micOptions.Contains("audio_dup=false") && micOptions.Contains("audio_mix_mode=uid")
            && !micOptions.Contains("audio_target_packages"),
            "microphone capture skips the UID filter and never duplicates playback");
        Check(micOptions == ScrcpyAdbTransport.CaptureOptions(mic, true),
            "microphone capture ignores the keepPhoneAudio flag entirely");

        string micCmd = ScrcpyAdbTransport.BuildServerShellCommand("/data/local/tmp/runtime.jar", "01020304",
            mic, true, new(), 10);
        Check(micCmd.Contains("audio_source=mic") && micCmd.Contains("audio_codec=raw")
            && micCmd.Contains("audio_dup=false") && !micCmd.Contains("audio_codec=opus"),
            "phone mic streams over ADB as uncompressed PCM for minimum latency");
        // Regression guards: the existing playback sources keep their contracts.
        string appCmd = ScrcpyAdbTransport.BuildServerShellCommand("/data/local/tmp/runtime.jar", "01020304",
            music, true, new(), 10);
        string wholeCmd = ScrcpyAdbTransport.BuildServerShellCommand("/data/local/tmp/runtime.jar", "01020304",
            whole, false, new(), 10);
        Check(appCmd.Contains("audio_source=playback") && appCmd.Contains("audio_target_packages=1001 "),
            "application playback capture is unchanged by the microphone source");
        Check(wholeCmd.Contains("audio_source=output") && !wholeCmd.Contains("audio_source=mic"),
            "whole-phone capture keeps its playback source contract");

        // Virtual-cable pairing: only virtual groups pair, real endpoints never match.
        List<(string Id, string Name)> render =
        [
            ("r1", "CABLE Input (VB-Audio Virtual Cable)"),
            ("r2", "SonicRoute Virtual Microphone"),
            ("r3", "扬声器 (Realtek(R) Audio)"),
            ("r4", "VoiceMeeter Input (VB-Audio VoiceMeeter VAIO)"),
        ];
        List<(string Id, string Name)> capture =
        [
            ("c1", "CABLE Output (VB-Audio Virtual Cable)"),
            ("c2", "SonicRoute Virtual Microphone"),
            ("c3", "麦克风 (Realtek(R) Audio)"),
            ("c4", "VoiceMeeter Output (VB-Audio VoiceMeeter VAIO)"),
        ];
        var pairs = VirtualMicTargets.Match(render, capture);
        Check(pairs.Count == 3, "virtual loopback pairs pair up and real device twins never match");
        Check(pairs[0].RenderId == "r2" && pairs[0].CaptureId == "c2",
            "the self-owned SonicRoute driver pair is preferred first");
        Check(pairs.Any(p => p.RenderId == "r1" && p.CaptureId == "c1")
            && pairs.Any(p => p.RenderId == "r4" && p.CaptureId == "c4"),
            "VB-CABLE and VoiceMeeter loopbacks remain usable fallbacks");
        Check(VirtualMicTargets.Match(
            [("r1", "Steam Streaming Speakers")], [("c1", "Steam Streaming Microphone")]).Count == 0,
            "non-loopback virtual endpoints (Steam streaming) are never paired");
        Check(VirtualMicTargets.Match(
            [("r1", "扬声器 (UU远程虚拟音频设备)")], [("c1", "麦克风阵列 (UU远程虚拟音频设备)")]).Count == 0,
            "remote-desktop virtual audio (UU远程) is never paired: its render side plays to the loudspeakers");
        Check(VirtualMicTargets.Match(
            [("r1", "扬声器 (Steam Streaming Microphone)")], [("c1", "麦克风 (Steam Streaming Microphone)")]).Count == 0,
            "same-named non-loopback virtual twins (Steam streaming) are never paired");

        // SRAP app-channel mic grant parsing.
        var micEntry = new SrapCapability("available", null, "phone_mic", new Dictionary<string, string>
        {
            ["pcm"] = SrapSession.PcmEncoding, ["mode"] = "mic_capture", ["grant"] = "42"
        });
        var badMode = micEntry with { Limits = new Dictionary<string, string> { ["pcm"] = SrapSession.PcmEncoding, ["mode"] = "playback_capture", ["grant"] = "42" } };
        var noGrant = micEntry with { Limits = new Dictionary<string, string> { ["pcm"] = SrapSession.PcmEncoding, ["mode"] = "mic_capture" } };
        Check(AppCapturePermission.ReadMic(new Dictionary<string, SrapCapability> { ["audio.capture.mic"] = micEntry })
                is { IsDeviceMic: true, Grant: "42" }
            && AppCapturePermission.ReadMic(new Dictionary<string, SrapCapability> { ["audio.capture.mic"] = badMode }) == null
            && AppCapturePermission.ReadMic(new Dictionary<string, SrapCapability> { ["audio.capture.mic"] = noGrant }) == null
            && AppCapturePermission.ReadMic(new Dictionary<string, SrapCapability>()) == null,
            "the SRAP mic grant is a distinct capability and never matches playback capture");
        var micGrant = AppCapturePermission.ReadMic(new Dictionary<string, SrapCapability> { ["audio.capture.mic"] = micEntry })!;
        Check(micGrant.LocalSourceKey == AndroidApp.DeviceMicPackage && micGrant.SameGrant(micGrant)
            && !micGrant.SameGrant(AppCapturePermission.Read(new Dictionary<string, SrapCapability>())),
            "the mic grant maps to the reserved device-mic identity");

        // Manager coexistence: the mic session has its own AudioRecord and runs beside playback capture.
        byte[] wire = BuildWire();
        int starts = 0, stops = 0;
        await using var manager = new AndroidAudioManager(() => new AndroidAudioSession(
            () => { starts++; return new FakeTransport(wire, () => stops++); }, (_, _) => new FakePlayer()));
        var wholeSession = await manager.AddAsync(device, whole, false);
        var micSession = await manager.AddAsync(device, mic, false, outputId: "r2");
        Check(manager.Sources.Count == 2 && ReferenceEquals(manager.FindSource(wholeSession.Id), wholeSession)
            && ReferenceEquals(manager.FindSource(micSession.Id), micSession)
            && wholeSession.Session.State.State == CaptureState.Receiving
            && micSession.Session.State.State == CaptureState.Receiving,
            "phone microphone streams beside whole-phone playback without stopping it");
        // SmartVolume is a playback loudness limiter that attenuates 12–22 dB; mic capture must stay at unity.
        Check(!micSession.Session.State.SmartVolume && wholeSession.Session.State.SmartVolume,
            "phone microphone capture never uses the playback loudness limiter");
        manager.SyncSmartVolume((_, _) => true);
        Check(!micSession.Session.State.SmartVolume,
            "a smart-volume preference cannot re-enable the limiter for microphone capture");
        var micAgain = await manager.AddAsync(device, mic, false, outputId: "r2");
        Check(ReferenceEquals(micAgain, micSession) && starts == 2,
            "repeated microphone drops reuse the same live capture");
        var appSession = await manager.AddAsync(device, music, false);
        Check(manager.FindSource(micSession.Id) == micSession && manager.FindSource(wholeSession.Id) == null
            && appSession.Session.State.State == CaptureState.Receiving,
            "ordinary app capture still releases whole-phone audio and never touches the mic stream");
        await manager.RemoveApplicationAsync(device, AndroidApp.DeviceMicPackage);
        Check(manager.FindSource(micSession.Id) == null && manager.FindSource(appSession.Id) == appSession,
            "stopping the phone microphone leaves other streams running");

        await File.WriteAllTextAsync(Path.Combine(output, "device-mic-summary.json"), JsonSerializer.Serialize(new
        { Assertions = _checks, RealAdb = false, ProductStarted = false,
            Scope = "mic identity, capture options, ADB command line, virtual-cable pairing, session coexistence" },
            new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"PASS {_checks} device mic assertions; no phone access.");
    }
}
