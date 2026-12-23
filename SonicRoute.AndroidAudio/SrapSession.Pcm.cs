using System.Buffers;
using System.Text.Json;

namespace SonicRoute.AndroidAudio;

internal sealed partial class SrapSession
{
    internal const string PcmEncoding = "s16le-48000-stereo-v1";
    private SrapPcmOutput? pcmOutput;
    internal bool SupportsPcm
    {
        get
        {
            var snapshot = Capabilities;
            return snapshot.Allows("audio.route.owned") && snapshot.Entries.TryGetValue("audio.play", out var play)
                && play is { State: "available", Scope: "owned_track" } && play.Limits?.GetValueOrDefault("pcm") == PcmEncoding;
        }
    }

    internal uint AllocateStreamId()
    {
        long id = Interlocked.Add(ref nextStream, 2);
        return id is > 0 and <= uint.MaxValue ? (uint)id : throw new SrapException("busy");
    }

    internal void RegisterPcm(SrapPcmOutput output)
    {
        if (!SupportsPcm) throw new SrapException("unsupported");
        if (Interlocked.CompareExchange(ref pcmOutput, output, null) != null) throw new SrapException("busy");
    }
    internal void RetirePcm(SrapPcmOutput output) => Interlocked.CompareExchange(ref pcmOutput, null, output);

    internal async Task StartPcmAsync(uint id, string target, CancellationToken token, string? listenRequest = null)
    {
        if (!SupportsPcm) throw new SrapException("unsupported");
        var parameters = new System.Text.Json.Nodes.JsonObject { ["streamId"] = id, ["targetKey"] = target, ["encoding"] = PcmEncoding };
        if (listenRequest != null) parameters["listenRequest"] = listenRequest;
        var response = await RequestAsync("audio.play.start", "audio.play", parameters, token).ConfigureAwait(false);
        if (!response.TryGetProperty("streamId", out var streamField) || !streamField.TryGetUInt32(out uint echoed) || echoed != id
            || SrapClient.Text(response, "encoding") != PcmEncoding || !response.TryGetProperty("credit", out var credit)
            || !credit.TryGetInt32(out int count) || count != SrapPcmOutput.Window) throw new SrapException("invalid_argument");
    }

    internal async Task StopPcmAsync(uint id, CancellationToken token)
    {
        var result = await RequestAsync("stream.stop", null, new() { ["streamId"] = id }, token).ConfigureAwait(false);
        if (!result.TryGetProperty("streamId", out var number) || !number.TryGetUInt32(out uint value) || value != id
            || !result.TryGetProperty("stopped", out var stopped) || stopped.ValueKind != JsonValueKind.True)
            throw new SrapException("io_failure");
    }

    internal async Task<SrapCaptureTargets> GetCaptureTargetsAsync(CancellationToken token)
    {
        var result = await RequestAsync("audio.capture.targets.get", "audio.capture.device", new(), token).ConfigureAwait(false);
        var parsed = SrapCaptureTargets.TryParse(result) ?? throw new SrapException("invalid_argument");
        Volatile.Write(ref captureTargets, parsed);
        return parsed;
    }

    internal async Task<SrapCaptureTargets> SetCaptureTargetsAsync(bool deviceMedia, IReadOnlyList<string> appKeys, string action, CancellationToken token)
    {
        if (!SupportsDynamicCaptureTargets) throw new SrapException("unsupported");
        if (action is not ("replace" or "add" or "remove")) throw new SrapException("invalid_argument");
        var parameters = new System.Text.Json.Nodes.JsonObject
        {
            ["mode"] = deviceMedia ? "device_media" : "apps",
            ["action"] = action
        };
        if (deviceMedia)
        {
            if (action != "replace" || appKeys.Count != 0) throw new SrapException("invalid_argument");
        }
        else
        {
            var validated = SrapCaptureTargets.ForApps(appKeys);
            var arr = new System.Text.Json.Nodes.JsonArray();
            foreach (string pkg in validated.AppKeys) arr.Add((System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(pkg));
            parameters["appKeys"] = arr;
        }
        var result = await RequestAsync("audio.capture.targets.set", "audio.capture.device", parameters, token).ConfigureAwait(false);
        var parsed = SrapCaptureTargets.TryParse(result) ?? throw new SrapException("invalid_argument");
        Volatile.Write(ref captureTargets, parsed);
        CaptureTargetsChanged?.Invoke();
        return parsed;
    }

    internal async Task RequestSharingAsync(string kind, SrapCaptureTargets? targets, CancellationToken token)
    {
        if (kind is not ("screen" or "audio")) throw new SrapException("invalid_argument");
        var parameters = new System.Text.Json.Nodes.JsonObject { ["kind"] = kind };
        if (kind == "audio" && targets != null && SupportsSharingTargets)
        {
            parameters["mode"] = targets.DeviceMedia ? "device_media" : "apps";
            if (!targets.DeviceMedia)
            {
                var validated = SrapCaptureTargets.ForApps(targets.AppKeys);
                var arr = new System.Text.Json.Nodes.JsonArray();
                foreach (string pkg in validated.AppKeys) arr.Add((System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(pkg));
                parameters["appKeys"] = arr;
            }
        }
        var result = await RequestAsync("sharing.request", "sharing.prompt", parameters, token).ConfigureAwait(false);
        if (SrapClient.Text(result, "kind") != kind || SrapClient.Text(result, "state") != "awaiting_local_consent")
            throw new SrapException("invalid_argument");
    }

    internal async Task<bool> CancelSharingAsync(string kind, CancellationToken token)
    {
        if (kind is not ("screen" or "audio")) throw new SrapException("invalid_argument");
        if (!SupportsSharingCancel) return false;
        var result = await RequestAsync("sharing.cancel", "sharing.prompt", new() { ["kind"] = kind }, token).ConfigureAwait(false);
        if (SrapClient.Text(result, "kind") != kind
            || !result.TryGetProperty("canceled", out var canceled)
            || canceled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new SrapException("invalid_argument");
        return canceled.ValueKind == JsonValueKind.True;
    }

    internal async Task WriteDataFrameAsync(uint streamId, ReadOnlyMemory<byte> payload, CancellationToken cancel)
    {
        if (payload.Length is < 1 or > SrapProtocol.MaxPayload) throw new SrapException("invalid_argument");
        int length = SrapProtocol.HeaderSize + payload.Length;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            SrapProtocol.WriteHeader(buffer, SrapFrameType.Data, streamId, payload.Length);
            payload.CopyTo(buffer.AsMemory(SrapProtocol.HeaderSize));
            await writeGate.WaitAsync(cancel).ConfigureAwait(false);
            try { await stream.WriteAsync(buffer.AsMemory(0, length), cancel).ConfigureAwait(false); }
            catch { Dispose(); throw; }
            finally { writeGate.Release(); }
        }
        finally
        {
            buffer.AsSpan(0, length).Clear();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
