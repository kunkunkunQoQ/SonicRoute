using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using SonicRoute.Core;
using SonicRoute.Core.Interop;
using SonicRoute.Native.Audio;

namespace SonicRoute.Native.Product;

internal sealed record DeviceEntry(
    string Id,
    string Name,
    [property: JsonPropertyName("rawName")] string RawName,
    [property: JsonPropertyName("hidden")] bool Hidden,
    [property: JsonPropertyName("sampleRate"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? SampleRate = null,
    [property: JsonPropertyName("channels"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Channels = null,
    [property: JsonPropertyName("bitsPerSample"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? BitsPerSample = null);

[JsonSerializable(typeof(Endpoint[]))]
[JsonSerializable(typeof(DeviceEntry[]))]
[JsonSerializable(typeof(AppSession[]))]
[JsonSerializable(typeof(VolumeState))]
internal partial class AudioJson : JsonSerializerContext { }

internal sealed partial class ProductAudio
{
    internal static string DeviceName(AppConfig config, string id, string rawName) =>
        DeviceName(config.DeviceNames, id, rawName);

    internal static string DeviceName(Dictionary<string, string> names, string id, string rawName) =>
        names.TryGetValue(id, out var custom) && !string.IsNullOrWhiteSpace(custom) ? custom : rawName;

    internal static string SystemDefaultName(AppConfig config, Flow flow) => SystemDefaultName(config.DeviceNames, flow);

    internal static string SystemDefaultName(Dictionary<string, string> names, Flow flow)
    {
        string id = flow == Flow.Capture ? AudioService.SystemDefaultInputDeviceId : AudioService.SystemDefaultDeviceId;
        return DeviceName(names, id, L10n.T(flow == Flow.Capture ? "Dev.SystemDefaultIn" : "Dev.SystemDefaultOut"));
    }

    internal static DeviceEntry DescribeDevice(Endpoint device, Flow flow, AppConfig config) =>
        new(device.Id, DeviceName(config, device.Id, device.Name), device.Name,
            !config.IsDeviceShown((EDataFlow)flow, device.PreferenceId),
            device.SampleRate, device.Channels, device.BitsPerSample);

    internal static DeviceEntry[] DescribeDevices(Endpoint[] devices, Flow flow, AppConfig config) =>
        devices.Select(d => DescribeDevice(d, flow, config)).ToArray();
    private static Flow ParseFlow(string value) => value switch
    {
        "render" => Flow.Render, "capture" => Flow.Capture, _ => throw new ArgumentException("Expected render or capture.")
    };
    private static int Pid(string value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int pid) && pid > 0
        ? pid : throw new ArgumentException("Invalid PID.");
    private static Role ParseRole(string role) => role switch
    {
        "console" => Role.Console, "multimedia" => Role.Multimedia, "communications" => Role.Communications,
        _ => throw new ArgumentException("Invalid endpoint role.")
    };

    internal Task<ControlReply> ExecuteAsync(ControlRequest command)
    {
        if (command.Verb is "outputs-get" or "outputs-set" or "mirror-status" or "outputs-clear-saved")
            return _routing.ExecuteAsync(command);
        return Task.Run(() => new ControlReply(Execute(command)));
    }

    private string Execute(ControlRequest command)
    {
        string[] args = command.Args;
        switch (command.Verb)
        {
            case "devices" when args.Length <= 1:
                var deviceFlow = args.Length == 0 ? Flow.Render : ParseFlow(args[0]);
                return JsonSerializer.Serialize(DescribeDevices(Devices(deviceFlow), deviceFlow, Config), AudioJson.Default.DeviceEntryArray);
            case "apps" when args.Length <= 1:
                int offset = args.Length == 0 ? 0 : int.Parse(args[0], CultureInfo.InvariantCulture);
                if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
                var appConfig = Config;
                return JsonSerializer.Serialize(Apps().Skip(offset).Take(40).Select(a =>
                    new AppSession(a.ProcessId, a.ProcessName, AppDisplayName.Get(a, appConfig), a.HasActiveSession)).ToArray(), AudioJson.Default.AppSessionArray);
            case "default" when args.Length <= 2:
                Flow defaultFlow = args.Length == 0 ? Flow.Render : ParseFlow(args[0]);
                Role defaultRole = args.Length < 2 ? Role.Multimedia : ParseRole(args[1]);
                return DefaultId(defaultFlow, defaultRole);
            case "default-set" when args.Length is 2 or 3:
                SetDefault(ParseFlow(args[0]), args[1], args.Length == 3 ? ParseRole(args[2]) : null);
                return "ok";
            case "route" when args is [var pid, var routeFlow]:
                return ReadRoute(Pid(pid), ParseFlow(routeFlow)) ?? "default";
            case "route" when args is [var idText, "capture", var destination]:
                return SetRoute(Pid(idText), Flow.Capture, destination == "default" ? null : destination)
                    ? "ok" : "error: route_not_applied";
            case "volume" when args.Length is 2 or 4:
                var direction = ParseFlow(args[0]);
                string target = args[1];
                int process = int.TryParse(target, out int number) ? Pid(target) : 0;
                string? endpoint = process == 0 && target != "default" ? target : null;
                int? level = null; bool? muted = null;
                if (args.Length == 4)
                {
                    if (args[2] == "level" && int.TryParse(args[3], out int value) && value is >= 0 and <= 100) level = value;
                    else if (args[2] == "mute" && bool.TryParse(args[3], out bool flag)) muted = flag;
                    else throw new ArgumentException("Expected level 0..100 or mute true/false.");
                }
                return JsonSerializer.Serialize(Volume(direction, endpoint, process, level, muted), AudioJson.Default.VolumeState);
            case "mute" when args.Length is 2 or 3:
                var muteDirection = ParseFlow(args[0]);
                string muteTarget = args[1];
                int muteProcess = int.TryParse(muteTarget, out _) ? Pid(muteTarget) : 0;
                string? muteEndpoint = muteProcess == 0 && !string.Equals(muteTarget, "default", StringComparison.OrdinalIgnoreCase) ? muteTarget : null;
                bool desiredMute;
                if (args.Length == 2 || args[2].Equals("toggle", StringComparison.OrdinalIgnoreCase))
                    desiredMute = !Volume(muteDirection, muteEndpoint, muteProcess).Muted;
                else if (bool.TryParse(args[2], out bool parsedMute))
                    desiredMute = parsedMute;
                else if (args[2].Equals("on", StringComparison.OrdinalIgnoreCase) || args[2] == "1")
                    desiredMute = true;
                else if (args[2].Equals("off", StringComparison.OrdinalIgnoreCase) || args[2] == "0")
                    desiredMute = false;
                else
                    throw new ArgumentException("Expected true, false, or toggle.");
                return JsonSerializer.Serialize(Volume(muteDirection, muteEndpoint, muteProcess, null, desiredMute), AudioJson.Default.VolumeState);
            case "observe" when args is [var f, var subject]:
                BeginObservation(ParseFlow(f), subject);
                return "ok";
            case "notifications" when args.Length == 0:
                return Volatile.Read(ref _notifications).ToString(CultureInfo.InvariantCulture);
            case "unobserve" when args.Length == 0: StopObservation(); return "ok";
            default: return "error: unknown_command";
        }
    }
}
