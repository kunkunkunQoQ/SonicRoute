using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using static SonicRoute.AndroidAudio.SrapClient;

namespace SonicRoute.AndroidAudio;

internal sealed record SrapCapabilitySnapshot(long Revision, IReadOnlyDictionary<string, SrapCapability> Entries, long CatalogEpoch = 0)
{
    internal bool Allows(string id) => Entries.TryGetValue(id, out var value) && value.State == "available";
    internal AppCapturePermission? Capture { get; } = AppCapturePermission.Read(Entries);
}

internal sealed partial class SrapSession : IDisposable
{
    private readonly SslStream stream;
    private readonly string sessionId;
    private readonly Func<string, uint, CancellationToken, Task<SslStream>>? attachMediaChannel;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken token;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly SemaphoreSlim requestSlots = new(16, 16);
    private readonly ConcurrentDictionary<string, Channel<JsonElement>> requests = new();
    private long nextStream = -1;
    private long seq = -1;
    private int disposed;
    private SrapCapabilitySnapshot capabilities;
    private SrapCaptureTargets? captureTargets;
    private bool captureSilenced;
    internal MirrorAudioClock? MirrorAudio;
    internal SrapCapabilitySnapshot Capabilities => Volatile.Read(ref capabilities);
    internal SrapCaptureTargets? CaptureTargets => Volatile.Read(ref captureTargets);
    internal bool CaptureSilenced => Volatile.Read(ref captureSilenced);
    internal bool SupportsDynamicCaptureTargets => Capabilities.Capture?.SupportsDynamicTargets == true;
    internal bool CanPromptSharing => Capabilities.Entries.GetValueOrDefault("sharing.prompt") is
        { State: "available", Scope: "local_confirmation" };
    internal bool SupportsSharingTargets => Capabilities.Entries.TryGetValue("sharing.prompt", out var cap)
        && cap is { State: "available", Scope: "local_confirmation" } && cap.Limits?.GetValueOrDefault("targets") == "1";
    internal bool SupportsSharingStatus => Capabilities.Entries.TryGetValue("sharing.prompt", out var cap)
        && cap is { State: "available", Scope: "local_confirmation" } && cap.Limits?.GetValueOrDefault("status") == "1";
    internal bool SupportsSharingCancel => Capabilities.Entries.TryGetValue("sharing.prompt", out var cap)
        && cap is { State: "available", Scope: "local_confirmation" } && cap.Limits?.GetValueOrDefault("cancel") == "1";
    internal bool SupportsMirrorCreditFlow => Capabilities.Entries.TryGetValue("display.mirror", out var cap)
        && cap is { State: "available", Scope: "one_projection" }
        && (cap.Limits?.GetValueOrDefault("flow") == "credit_v1"
            || HasCsvToken(cap.Limits?.GetValueOrDefault("flows"), "credit_v1"));
    internal bool SupportsMirrorMediaV2 => attachMediaChannel != null
        && Capabilities.Entries.TryGetValue("display.mirror", out var cap)
        && cap is { State: "available", Scope: "one_projection" }
        && HasCsvToken(cap.Limits?.GetValueOrDefault("flows"), "media_v2");
    internal bool SupportsMirrorHevc => Capabilities.Entries.TryGetValue("display.mirror", out var cap)
        && cap is { State: "available", Scope: "one_projection" }
        && HasCsvToken(cap.Limits?.GetValueOrDefault("codecs"), "h265");
    internal bool SupportsMirrorSync => Capabilities.Entries.TryGetValue("display.mirror", out var cap)
        && cap is { State: "available", Scope: "one_projection" }
        && cap.Limits?.GetValueOrDefault("sync") == "1";
    internal bool SupportsMirrorAbr => Capabilities.Entries.TryGetValue("display.mirror", out var cap)
        && cap is { State: "available", Scope: "one_projection" }
        && cap.Limits?.GetValueOrDefault("abr") == "1";
    internal int MirrorMaxSide => Capabilities.Entries.TryGetValue("display.mirror", out var cap)
        && int.TryParse(cap.Limits?.GetValueOrDefault("maxSide"), out int ms) && ms is >= 480 and <= 2560
        ? ms : 1280;
    internal int MirrorFpsMax => Capabilities.Entries.TryGetValue("display.mirror", out var cap)
        && int.TryParse(cap.Limits?.GetValueOrDefault("fpsMax"), out int fps) && fps is >= 15 and <= 120
        ? fps : 60;
    internal SrapCapability? DisplayInputCapability => Capabilities.Entries.GetValueOrDefault("display.input");
    internal bool SupportsInputV2 => DisplayInputCapability is { State: "available", Scope: "mirror_display" } cap
        && HasCsvToken(cap.Limits?.GetValueOrDefault("protos"), SrapInputProtocol.ProtocolIdV2);
    internal bool SupportsInputHover => DisplayInputCapability is { State: "available", Scope: "mirror_display" } cap
        && cap.Limits?.GetValueOrDefault("hover") == "1";
    internal bool CanOpenDisplayInput(string? grant) =>
        DisplayInputCapability is { State: "available", Scope: "mirror_display" } cap
        && (cap.Limits?.GetValueOrDefault("proto") == SrapInputProtocol.ProtocolId
            || HasCsvToken(cap.Limits?.GetValueOrDefault("protos"), SrapInputProtocol.ProtocolIdV2))
        && (grant == null || cap.Limits?.GetValueOrDefault("grant") == grant);

    private static bool HasCsvToken(string? csv, string expected)
    {
        if (string.IsNullOrEmpty(csv)) return false;
        foreach (var part in csv.Split(','))
        {
            if (string.Equals(part.Trim(), expected, StringComparison.Ordinal)) return true;
        }
        return false;
    }
    internal bool CanPromptDisplayInput =>
        DisplayInputCapability is { State: "needs_authorization", Scope: "mirror_display" } cap
        && cap.Limits?.GetValueOrDefault("guide") == "1";
    internal long CatalogEpoch => Capabilities.CatalogEpoch;
    internal Task<string?> Completion { get; }
    internal event Action? CapabilitiesChanged;
    internal event Action? CaptureTargetsChanged;
    internal event Action<string, string, string?>? SharingRequestStateChanged;
    internal event Action<bool>? CaptureSilencedChanged;
    internal event Action? MediaChanged;
    internal event Action<JsonElement>? StreamEvent;
    internal event Action<string, long?>? RequestSent;
    internal CancellationToken Token => token;
    internal string PeerFingerprint { get; }
    internal SslProtocols Protocol { get; }
    internal TlsCipherSuite CipherSuite { get; }

    internal SrapSession(SslStream stream, string sessionId, (long Revision, IReadOnlyDictionary<string, SrapCapability> Capabilities) initial, int minor = 0,
        Func<string, uint, CancellationToken, Task<SslStream>>? attachMediaChannel = null)
    {
        this.stream = stream;
        this.sessionId = sessionId;
        this.attachMediaChannel = attachMediaChannel;
        this.minor = minor;
        using var peerKey = (stream.RemoteCertificate as X509Certificate2)?.GetECDsaPublicKey() ?? throw new SrapException("identity_conflict");
        PeerFingerprint = Convert.ToHexString(SHA256.HashData(peerKey.ExportSubjectPublicKeyInfo()));
        token = lifetime.Token;
        (Protocol, CipherSuite) = (stream.SslProtocol, stream.NegotiatedCipherSuite);
        capabilities = new(initial.Revision, initial.Capabilities);
        Completion = ReadLoopAsync();
    }

    internal Task<JsonElement> RequestAsync(string op, string? capability, JsonObject parameters, CancellationToken cancel,
        string? routeTarget = null, Action? beforeWrite = null)
        => routeTarget == null && beforeWrite == null &&
            (op is "audio.devices.list" or "catalog.list" or "catalog.icon" or "volume.get" or "display.start" or "display.next" or "display.credit" or "display.sync"
                or "display.input.open" or "display.input.prompt" or "display.recover" or "display.timing"
                or "audio.listen.offer" or "audio.listen.status" or "audio.capture.targets.get" ||
             op == "media.get")
            ? ReadWithFreshCapabilitiesAsync(op, capability, parameters, cancel)
            : RequestOnceAsync(op, capability, parameters, cancel, routeTarget, beforeWrite);

    private async Task<JsonElement> ReadWithFreshCapabilitiesAsync(string op, string? capability, JsonObject parameters, CancellationToken cancel)
    {
        long before = Capabilities.Revision;
        try { return await RequestOnceAsync(op, capability, parameters, cancel, null, null).ConfigureAwait(false); }
        catch (SrapException ex) when (ex is { Code: "stale_session", WireReason: "capability_revision_mismatch" })
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChange() => changed.TrySetResult();
            CapabilitiesChanged += OnChange;
            try
            {
                if (Capabilities.Revision <= before)
                {
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(token, cancel);
                    try { await changed.Task.WaitAsync(TimeSpan.FromSeconds(2), stop.Token).ConfigureAwait(false); }
                    catch (TimeoutException) { throw new SrapException("stale_session", "capability_revision_mismatch"); }
                }
            }
            finally { CapabilitiesChanged -= OnChange; }
            return await RequestOnceAsync(op, capability, (JsonObject)parameters.DeepClone(), cancel, null, null).ConfigureAwait(false);
        }
    }

    private async Task<JsonElement> RequestOnceAsync(string op, string? capability, JsonObject parameters, CancellationToken cancel,
        string? routeTarget, Action? beforeWrite)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel, token);
        if (op != "display.next")
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
        if (!await requestSlots.WaitAsync(0, deadline.Token).ConfigureAwait(false)) throw new SrapException("busy");
        string id = RequestId();
        var channel = Channel.CreateBounded<JsonElement>(new BoundedChannelOptions(2) { SingleReader = true, SingleWriter = true });
        requests[id] = channel;
        bool sent = false;
        try
        {
            var current = Capabilities;
            if (capability != null && !current.Allows(capability)) throw new SrapException("unsupported");
            await WriteAsync("request", new()
            {
                ["op"] = op, ["capabilityRevision"] = current.Revision, ["params"] = parameters
            }, id, deadline.Token, beforeWrite).ConfigureAwait(false);
            sent = true;
            var body = await channel.Reader.ReadAsync(deadline.Token).ConfigureAwait(false);
            string? status = Text(body, "status");
            if (status == "error") throw Error(body);
            if (status == "done" && routeTarget == null && body.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object)
                return result;
            if (status != "pending" || routeTarget == null) throw new SrapException("invalid_argument");
            var routed = await channel.Reader.ReadAsync(deadline.Token).ConfigureAwait(false);
            if (Text(routed, "name") != "audio.routed" || Text(routed, "targetKey") != routeTarget)
                throw new SrapException("invalid_argument");
            if (Text(routed, "error") != null) throw Error(routed);
            if (!routed.TryGetProperty("verified", out var verified) || verified.ValueKind != JsonValueKind.True
                || Text(routed, "actualKey") is not { Length: > 0 } actual || (routeTarget != "current" && actual != routeTarget))
                throw new SrapException("unavailable");
            var after = Capabilities;
            if (!after.Allows("audio.route.owned") || !after.Allows("audio.play")) throw new SrapException("permission_lost");
            return routed;
        }
        catch (ChannelClosedException ex)
        {
            throw ex.InnerException as SrapException ?? new SrapException("stale_session");
        }
        catch (OperationCanceledException) when (sent && !token.IsCancellationRequested)
        {
            // Bound cancel independently of a caller that has already withdrawn its request.
            using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(token);
            cleanup.CancelAfter(TimeSpan.FromSeconds(1));
            try { await WriteAsync("cancel", new() { ["requestId"] = id }, null, cleanup.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { Dispose(); }
            if (!cancel.IsCancellationRequested && deadline.IsCancellationRequested && !token.IsCancellationRequested)
                throw new SrapException("timeout", "request_deadline");
            throw;
        }
        finally
        {
            requests.TryRemove(id, out _);
            requestSlots.Release();
        }
    }

    internal Task<JsonElement> ReadVolumeAsync(CancellationToken token) =>
        RequestAsync("volume.get", "volume.device", new() { ["scope"] = "system_media" }, token);
    internal Task<JsonElement> SetVolumeAsync(int percent, CancellationToken token) =>
        RequestAsync("volume.set", "volume.device", new() { ["scope"] = "system_media", ["percent"] = Math.Clamp(percent, 0, 100) }, token);
    internal bool CanSetVolumeIndex => Capabilities.Entries.TryGetValue("volume.device", out var cap)
        && cap.State == "available" && cap.Limits?.GetValueOrDefault("indexWrite") == "1";
    internal Task<JsonElement> SetVolumeIndexAsync(int index, CancellationToken token)
    {
        if (!CanSetVolumeIndex) throw new SrapException("unsupported");
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(index));
        return RequestAsync("volume.set", "volume.device", new() { ["scope"] = "system_media", ["streamIndex"] = index }, token);
    }
    internal Task<JsonElement> SetTrackVolumeAsync(uint id, int percent, bool mute, CancellationToken token) =>
        RequestAsync("volume.set", "audio.play", new() { ["scope"] = "owned_track", ["streamId"] = id, ["trackGainPercent"] = percent, ["trackMuted"] = mute }, token);

    internal async Task<uint> StartTrackAsync(string target, CancellationToken token)
    {
        uint id = AllocateStreamId();
        try
        {
            var result = await RequestAsync("audio.play.start", "audio.play", new() { ["streamId"] = id, ["targetKey"] = target }, token).ConfigureAwait(false);
            if (!result.TryGetProperty("streamId", out var echoed) || !echoed.TryGetInt64(out long value) || value != id)
                throw new SrapException("invalid_argument");
            return (uint)id;
        }
        catch
        {
            if (!Token.IsCancellationRequested)
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                try { await StopTrackAsync((uint)id, stop.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ChannelClosedException or ObjectDisposedException) { Dispose(); }
            }
            throw;
        }
    }

    internal Task<JsonElement> RouteTrackAsync(uint id, string target, CancellationToken token) =>
        RequestAsync("audio.route.set", "audio.route.owned", new() { ["streamId"] = id, ["targetKey"] = target, ["scope"] = "owned_track" }, token, target);

    internal Task<JsonElement> AckDisplayCreditAsync(uint streamId, long consumedFrames, CancellationToken token) =>
        RequestAsync("display.credit", "display.mirror", new() { ["streamId"] = streamId, ["consumedFrames"] = consumedFrames }, token);

    internal Task<JsonElement> RequestDisplaySyncAsync(uint streamId, CancellationToken token) =>
        RequestAsync("display.sync", "display.mirror", new() { ["streamId"] = streamId }, token);

    internal Task<SslStream> AttachMediaChannelAsync(string mediaToken, uint streamId, CancellationToken cancel) =>
        attachMediaChannel != null
            ? attachMediaChannel(mediaToken, streamId, cancel)
            : Task.FromException<SslStream>(new SrapException("unsupported"));

    internal async Task<(uint InputStreamId, string Engine, int DisplayWidth, int DisplayHeight, int Rotation, int MaxPointers, string KeysMode, string Protocol)> OpenRemoteInputAsync(
        uint displayStreamId, uint inputStreamId, CancellationToken token)
    {
        string requestedProtocol = SupportsInputV2 ? SrapInputProtocol.ProtocolIdV2 : SrapInputProtocol.ProtocolId;
        var result = await RequestAsync("display.input.open", "display.input", new()
        {
            ["displayStreamId"] = displayStreamId,
            ["inputStreamId"] = inputStreamId,
            ["protocol"] = requestedProtocol
        }, token).ConfigureAwait(false);
        if (result.TryGetProperty("inputStreamId", out var echoed) &&
            (echoed.ValueKind != JsonValueKind.Number || !echoed.TryGetUInt32(out uint actual) || actual != inputStreamId))
            throw new SrapException("invalid_argument");
        string engine = Text(result, "engine") ?? "a11y";
        int dw = result.TryGetProperty("displayWidth", out var dwEl) && dwEl.TryGetInt32(out int dwv) ? dwv : 0;
        int dh = result.TryGetProperty("displayHeight", out var dhEl) && dhEl.TryGetInt32(out int dhv) ? dhv : 0;
        int rot = result.TryGetProperty("rotation", out var rEl) && rEl.TryGetInt32(out int rv) ? rv : 0;
        int maxPtrs = result.TryGetProperty("maxPointers", out var pEl) && pEl.TryGetInt32(out int pv) ? pv : 1;
        string keysMode = Text(result, "keys") ?? "nav";
        string negotiatedProtocol = Text(result, "protocol") ?? requestedProtocol;
        return (inputStreamId, engine, dw, dh, rot, maxPtrs, keysMode, negotiatedProtocol);
    }

    internal Task<JsonElement> CloseRemoteInputAsync(uint inputStreamId, CancellationToken token) =>
        RequestAsync("display.input.close", null, new() { ["inputStreamId"] = inputStreamId }, token);

    internal Task<JsonElement> PromptRemoteInputAsync(CancellationToken token) =>
        RequestAsync("display.input.prompt", null, new(), token);

    internal async Task StopTrackAsync(uint id, CancellationToken token)
    {
        // Android releases a session-owned stream on cancel even after capability loss.
        await WriteAsync("cancel", new() { ["streamId"] = id }, null, token).ConfigureAwait(false);
    }

    private async Task WriteAsync(string type, JsonObject body, string? id, CancellationToken cancel, Action? beforeWrite = null)
    {
        await writeGate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            beforeWrite?.Invoke();
            if (type == "request" && RequestSent is { } trace && body["op"] is JsonValue op)
                trace(op.GetValue<string>(), body["capabilityRevision"]?.GetValue<long>());
            await SrapClient.WriteAsync(stream, type, body, cancel, id, sessionId,
                sensitive: body["op"]?.GetValue<string>() == "display.clipboard").ConfigureAwait(false);
        }
        catch { Dispose(); throw; } // A partially written TLS message cannot be safely resumed.
        finally { writeGate.Release(); }
    }

    private async Task<string?> ReadLoopAsync()
    {
        string? fault = null;
        try
        {
            while (true)
            {
                var frame = await SrapProtocol.ReadAsync(stream, token).ConfigureAwait(false) ?? throw new EndOfStreamException();
                if (frame.Type == SrapFrameType.Data)
                {
                    DeliverData(frame);
                    continue;
                }
                using var document = SrapProtocol.ParseControl(frame);
                var message = document.RootElement.Clone();
                if (Text(message, "session") != sessionId) throw new SrapException("stale_session");
                var body = Body(message);
                switch (Text(message, "type"))
                {
                    case "capabilities":
                        var update = SrapProtocol.ReadCapabilities(body);
                        if (update.Revision > Capabilities.Revision)
                        {
                            var previous = Capabilities;
                            bool sameCatalog = SameCatalogCapability(
                                previous.Entries.GetValueOrDefault("catalog.apps"),
                                update.Capabilities.GetValueOrDefault("catalog.apps"));
                            Volatile.Write(ref capabilities, new SrapCapabilitySnapshot(update.Revision, update.Capabilities,
                                previous.CatalogEpoch + (sameCatalog ? 0 : 1)));
                            if (Capabilities.Capture == null)
                            {
                                Volatile.Write(ref captureTargets, null);
                                if (Volatile.Read(ref captureSilenced))
                                {
                                    Volatile.Write(ref captureSilenced, false);
                                    CaptureSilencedChanged?.Invoke(false);
                                }
                            }
                            Volatile.Read(ref aliasExchange)?.Fail(Capabilities.Allows(AliasCapability) ? "stale_session" : "permission_lost");
                            CapabilitiesChanged?.Invoke();
                        }
                        break;
                    case "response":
                        var binding = Volatile.Read(ref aliasExchange);
                        if (binding != null && Text(message, "id") == binding.Id) binding.Response(body);
                        else Publish(Text(message, "id"), body);
                        break;
                    case "event":
                        if (!message.TryGetProperty("seq", out var value) || !value.TryGetInt64(out long next) || next <= seq)
                            throw new SrapException("invalid_argument");
                        seq = next;
                        string? name = Text(body, "name");
                        if (name == "session.error") throw Error(body);
                        StreamEvent?.Invoke(body);
                        if (name == "audio.routed") Publish(Text(body, "requestId"), body);
                        if (name == "media.changed") MediaChanged?.Invoke();
                        if (name == "audio.capture.targets.changed" && SrapCaptureTargets.TryParse(body) is { } parsedTargets)
                        {
                            Volatile.Write(ref captureTargets, parsedTargets);
                            CaptureTargetsChanged?.Invoke();
                        }
                        if (name == "sharing.request.state" && Text(body, "kind") is ("audio" or "screen")
                            && Text(body, "state") is { Length: > 0 } sharingState)
                        {
                            SharingRequestStateChanged?.Invoke(Text(body, "kind")!, sharingState, Text(body, "reason"));
                        }
                        if (name == "audio.capture.silenced" && body.TryGetProperty("silenced", out var silencedField)
                            && silencedField.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            bool nowSilenced = silencedField.ValueKind == JsonValueKind.True;
                            if (Volatile.Read(ref captureSilenced) != nowSilenced)
                            {
                                Volatile.Write(ref captureSilenced, nowSilenced);
                                CaptureSilencedChanged?.Invoke(nowSilenced);
                            }
                        }
                        if (name == "alias.bind.proof") Volatile.Read(ref aliasExchange)?.Proof(body);
                        break;
                    default:
                        throw new SrapException("invalid_argument");
                }
            }
        }
        catch (SrapException ex) { fault = ex.Code == "permission_lost" && !ex.PeerRevoked ? "stale_session" : ex.Code; }
        catch (InvalidDataException) { fault = "invalid_argument"; }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        finally
        {
            foreach (var pending in requests.Values) pending.Writer.TryComplete(new SrapException(fault ?? "stale_session"));
            Dispose();
        }
        return fault;
    }

    private void Publish(string? id, JsonElement body)
    {
        if (id == null || !Guid.TryParseExact(id, "D", out var guid) || guid.ToString("D") != id)
            throw new SrapException("invalid_argument");
        if (requests.TryGetValue(id, out var target) && !target.Writer.TryWrite(body))
            throw new SrapException("invalid_argument");
    }

    private static bool SameCatalogCapability(SrapCapability? left, SrapCapability? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left == null || right == null) return false;
        if (left.State != right.State || left.Reason != right.Reason || left.Scope != right.Scope) return false;
        int leftCount = left.Limits?.Count ?? 0, rightCount = right.Limits?.Count ?? 0;
        if (leftCount != rightCount) return false;
        if (leftCount == 0) return true;
        foreach (var (k, v) in left.Limits!)
            if (!right.Limits!.TryGetValue(k, out var other) || other != v) return false;
        return true;
    }

    internal bool InterruptedMirror { get; private set; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        InterruptedMirror = ScreenPresentation.Frames > 0;
        lifetime.Cancel();
        stream.Dispose();
        lifetime.Dispose();
    }
}
