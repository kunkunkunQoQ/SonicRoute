using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace SonicRoute.AndroidAudio;

public sealed record SrapCaptureTargets(bool DeviceMedia, IReadOnlyList<string> AppKeys)
{
    public const int MaxApps = 32;
    public static readonly SrapCaptureTargets WholeDevice = new(true, Array.Empty<string>());

    public static SrapCaptureTargets ForApps(IEnumerable<string> packages)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (string pkg in packages)
        {
            if (string.IsNullOrEmpty(pkg) || pkg.Length > 255) throw new SrapException("invalid_argument");
            try { AdbClient.ValidatePackage(pkg); }
            catch (ArgumentException) { throw new SrapException("invalid_argument"); }
            if (seen.Add(pkg)) list.Add(pkg);
            if (list.Count > MaxApps) throw new SrapException("invalid_argument");
        }
        if (list.Count == 0) throw new SrapException("invalid_argument");
        return new(false, list.ToArray());
    }

    public bool ContainsApp(string package) =>
        !DeviceMedia && AppKeys.Contains(package, StringComparer.Ordinal);

    public bool SameTargets(SrapCaptureTargets? other) =>
        other != null && DeviceMedia == other.DeviceMedia &&
        AppKeys.Count == other.AppKeys.Count &&
        AppKeys.SequenceEqual(other.AppKeys, StringComparer.Ordinal);

    internal static SrapCaptureTargets? TryParse(JsonElement body)
    {
        string? mode = SrapClient.Text(body, "mode");
        if (mode == "device_media")
        {
            if (body.TryGetProperty("appKeys", out var emptyArr) &&
                (emptyArr.ValueKind != JsonValueKind.Array || emptyArr.GetArrayLength() != 0))
                return null;
            return WholeDevice;
        }
        if (mode != "apps" || !body.TryGetProperty("appKeys", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return null;
        int len = arr.GetArrayLength();
        if (len is < 1 or > MaxApps) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>(len);
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: >= 1 and <= 255 } pkg)
                return null;
            try { AdbClient.ValidatePackage(pkg); }
            catch (ArgumentException) { return null; }
            if (seen.Add(pkg)) list.Add(pkg);
        }
        return list.Count == 0 ? null : new(false, list.ToArray());
    }
}

internal sealed record AppCapturePermission(string? Package, string? Reason, string? Grant, bool PlayOnComputer = false,
    bool IsDeviceMedia = false, string? Label = null, bool SupportsDynamicTargets = false, bool Reusable = false)
{
    internal string? LocalSourceKey => IsDeviceMedia ? AndroidApp.DeviceAudioPackage : Package;

    internal bool AllowsPackage(string package) =>
        package == AndroidApp.DeviceAudioPackage
            ? IsDeviceMedia
            : SupportsDynamicTargets || string.Equals(Package, package, StringComparison.Ordinal);

    internal bool SameGrant(AppCapturePermission? other) =>
        other != null
        && Package == other.Package
        && Reason == other.Reason
        && Grant == other.Grant
        && PlayOnComputer == other.PlayOnComputer
        && IsDeviceMedia == other.IsDeviceMedia
        && SupportsDynamicTargets == other.SupportsDynamicTargets
        && Reusable == other.Reusable;

    internal static string?[] WithLocalPlayback(AndroidDevice source, IReadOnlyList<string?> desired)
    {
        var monitors = new List<string?>(desired.Count + 1);
        foreach (string? id in desired)
        {
            if (id == AndroidAudioSession.SourcePhoneOutputId) continue;
            if (AndroidOutputIdentity.TryParseDeviceId(id, out string key, out string sink) &&
                string.Equals(key, AndroidDeviceIdentity.Key(source), StringComparison.OrdinalIgnoreCase))
            {
                if (sink == AndroidOutputSink.Current.Key) continue;
                throw new SrapException("unsupported");
            }
            if (!monitors.Contains(id, StringComparer.OrdinalIgnoreCase)) monitors.Add(id);
        }
        if (monitors.Count == 0) throw new SrapException("unsupported");
        monitors.Add(AndroidAudioSession.SourcePhoneOutputId);
        return monitors.ToArray();
    }

    internal static AppCapturePermission? Read(IReadOnlyDictionary<string, SrapCapability> entries)
    {
        entries.TryGetValue("audio.capture.app", out var app);
        entries.TryGetValue("audio.capture.device", out var device);
        bool deviceMedia = device?.State == "available";
        if (deviceMedia && app?.State == "available") return null;
        var cap = deviceMedia ? device : app?.State == "available" ? app : null;
        if (cap == null)
        {
            var needed = app?.State == "needs_authorization" ? app : device?.State == "needs_authorization" ? device : null;
            return needed == null ? null : new(null, needed.Reason, null);
        }
        if (cap.Limits?.GetValueOrDefault("pcm") != SrapSession.PcmEncoding ||
            cap.Limits.GetValueOrDefault("mode") != "playback_capture") return null;
        string? grant = cap.Limits.GetValueOrDefault("grant");
        bool hasGrant = grant is { Length: > 0 and <= 20 } && grant.All(char.IsAsciiDigit);
        bool autoplay = hasGrant && cap.Limits.GetValueOrDefault("autoplay") == "pc_output_v1";
        if (deviceMedia)
        {
            if (cap.Scope != "device_media" || !hasGrant) return null;
            bool dynamicTargets = cap.Limits.GetValueOrDefault("targets") == "dynamic_multi_v1";
            bool reusable = cap.Limits.GetValueOrDefault("reusable") == "1";
            return new(null, null, grant, autoplay, true, null, dynamicTargets, reusable);
        }
        const string prefix = "other_app:";
        if (cap.Scope?.StartsWith(prefix, StringComparison.Ordinal) != true) return null;
        string package = cap.Scope[prefix.Length..];
        if (package.Length is < 1 or > 255) return null;
        try { AdbClient.ValidatePackage(package); }
        catch (ArgumentException) { return null; }
        string? rawLabel = cap.Limits.GetValueOrDefault("label")?.Trim();
        string? label = rawLabel is { Length: > 0 and <= 256 } && !rawLabel.Any(char.IsControl) ? rawLabel : null;
        return new(package, null, grant, autoplay, Label: label);
    }

    internal static void Require(AppCapturePermission? grant, AndroidApp app, bool keepPhoneAudio)
    {
        if (!keepPhoneAudio || grant == null) throw new SrapException("unsupported");
        if (app.IsDeviceAudio)
        {
            if (!grant.IsDeviceMedia) throw new SrapException("unsupported");
            return;
        }
        if (grant.SupportsDynamicTargets)
        {
            if (string.IsNullOrEmpty(app.Package) || app.Package.Length > 255)
                throw new SrapException("invalid_argument");
            try { AdbClient.ValidatePackage(app.Package); }
            catch (ArgumentException) { throw new SrapException("invalid_argument"); }
            return;
        }
        if (grant.Package == null || !string.Equals(grant.Package, app.Package, StringComparison.Ordinal))
            throw new SrapException("permission_required", grant.Reason);
    }
}

// The TLS reader only validates and enqueues complete packets. The receiver grants
// new credit after writing PCM into the existing playback source.
internal sealed class SrapPcmCapture(SrapSession session, AndroidApp app, IReadOnlyList<string>? targetPackages = null)
{
    private const int Window = SrapPcmOutput.Window;
    private const int Header = 12;
    private readonly Channel<ReadOnlyMemory<byte>> packets = Channel.CreateBounded<ReadOnlyMemory<byte>>(
        new BoundedChannelOptions(Window) { SingleReader = true, SingleWriter = true });
    private readonly object gate = new();
    private readonly AppCapturePermission? expected = session.Capabilities.Capture;
    private readonly string capability = app.IsDeviceAudio || session.Capabilities.Capture?.SupportsDynamicTargets == true
        ? "audio.capture.device" : "audio.capture.app";
    private CancellationTokenSource? run;
    private HashSet<uint>? canceledBeforeStart = [];
    private Exception? failure;
    private uint streamId;
    private ulong received, position, permitted;
    private long consumed;
    private bool stopping;
    internal long PacketsDecoded => Interlocked.Read(ref consumed);
    internal bool StopConfirmed { get; private set; }
    internal event Action<bool>? CaptureSilencingChanged;

    internal async Task ReceiveAsync(AndroidPcmSource pcm, Action firstFrame, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, session.Token);
        run = lifetime;
        var ct = lifetime.Token;
        IDisposable? data = null;
        MirrorAudioClock? clock = null;
        void OnSilenced(bool silenced) => CaptureSilencingChanged?.Invoke(silenced);
        session.CapabilitiesChanged += Recheck;
        session.StreamEvent += OnEvent;
        session.CaptureSilencedChanged += OnSilenced;
        try
        {
            AppCapturePermission.Require(expected, app, true);
            Recheck();
            if (session.CaptureSilenced) OnSilenced(true);
            ct.ThrowIfCancellationRequested();
            var parameters = new JsonObject
            {
                ["encoding"] = SrapSession.PcmEncoding, ["keepPhoneAudio"] = true
            };
            if (targetPackages is { Count: > 0 })
            {
                if (expected?.SupportsDynamicTargets != true) throw new SrapException("unsupported");
                var validated = SrapCaptureTargets.ForApps(targetPackages);
                var array = new JsonArray();
                foreach (string pkg in validated.AppKeys) array.Add((JsonNode?)JsonValue.Create(pkg));
                parameters["appKeys"] = array;
            }
            else if (app.IsDeviceAudio) parameters["scope"] = "device_media";
            else parameters["appKey"] = app.Package;
            var result = await session.RequestAsync("audio.capture.start", capability, parameters, ct).ConfigureAwait(false);
            if (!result.TryGetProperty("streamId", out var field) || !field.TryGetUInt32(out uint id) || id == 0 || (id & 1) != 0)
                throw new SrapException("invalid_argument");
            // A new receiver owns the ID only after registration. On collision do
            // not stop the previous owner's stream. No credit has been sent.
            data = session.ExpectData(id, OnData);
            lock (gate)
            {
                streamId = id;
                if (canceledBeforeStart!.Contains(id)) FailLocked("canceled");
                canceledBeforeStart = null;
            }
            if (SrapClient.Text(result, "encoding") != SrapSession.PcmEncoding
                || !result.TryGetProperty("credit", out var count) || !count.TryGetInt32(out int credit) || credit != Window)
                throw new SrapException("invalid_argument");
            Recheck();
            ct.ThrowIfCancellationRequested();
            await GrantAsync(0, ct).ConfigureAwait(false);
            clock = new MirrorAudioClock(id, pcm);
            Volatile.Write(ref session.MirrorAudio, clock);
            var samples = new float[SrapPcmOutput.MaxStereoFrames * AndroidPcmSource.Channels];
            pcm.HeaderGain = 1f;
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            while (true)
            {
                if (!packets.Reader.TryRead(out var packet))
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(8));
                    try { packet = await packets.Reader.ReadAsync(idle.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new SrapException("timeout"); }
                    finally { idle.CancelAfter(Timeout.InfiniteTimeSpan); }
                }
                ct.ThrowIfCancellationRequested();
                int sampleCount = (packet.Length - Header) / sizeof(short);
                ScrcpyRawPcmReceiver.ConvertPcm16LeToFloat(packet.Span[Header..], samples.AsSpan(0, sampleCount));
                pcm.Write(samples.AsSpan(0, sampleCount));
                long next = Interlocked.Increment(ref consumed);
                if (next == 1) firstFrame();
                if (next % (Window / 2) == 0) await GrantAsync((ulong)next, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (Volatile.Read(ref failure) is { } reason) { throw reason; }
        finally
        {
            if (clock != null)
            {
                Interlocked.CompareExchange(ref session.MirrorAudio, null, clock);
                clock.Reset();
            }
            lock (gate) stopping = true;
            session.CapabilitiesChanged -= Recheck;
            session.StreamEvent -= OnEvent;
            session.CaptureSilencedChanged -= OnSilenced;
            try
            {
                if (streamId != 0 && !session.Token.IsCancellationRequested)
                {
                    using var confirm = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await session.StopPcmAsync(streamId, confirm.Token).ConfigureAwait(false); StopConfirmed = true; }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or ChannelClosedException)
                    {
                        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                        if (!session.Token.IsCancellationRequested)
                            try { await session.StopTrackAsync(streamId, cancel.Token).ConfigureAwait(false); }
                            catch (Exception) { session.Dispose(); }
                    }
                }
            }
            finally { data?.Dispose(); }
        }
    }

    private async Task GrantAsync(ulong acknowledged, CancellationToken token)
    {
        var result = await session.RequestAsync("audio.capture.credit", capability, new()
        {
            ["streamId"] = streamId, ["consumedPackets"] = acknowledged
        }, token, beforeWrite: () => { lock (gate) permitted = acknowledged + Window; }).ConfigureAwait(false);
        if (!result.TryGetProperty("streamId", out var id) || !id.TryGetUInt32(out uint stream) || stream != streamId
            || !result.TryGetProperty("consumedPackets", out var count) || !count.TryGetUInt64(out ulong echoed) || echoed != acknowledged)
            throw new SrapException("invalid_argument");
    }

    private void OnData(ReadOnlyMemory<byte> payload)
    {
        lock (gate)
        {
            if (stopping || failure != null || run!.IsCancellationRequested) return;
            int bytes = payload.Length - Header;
            if (bytes is < SrapPcmOutput.FrameBytes or > SrapPcmOutput.MaxStereoFrames * SrapPcmOutput.FrameBytes
                || bytes % SrapPcmOutput.FrameBytes != 0 || received >= permitted
                || BinaryPrimitives.ReadUInt32BigEndian(payload.Span) != received
                || BinaryPrimitives.ReadUInt64BigEndian(payload.Span[4..]) != position
                || !packets.Writer.TryWrite(payload))
            {
                FailLocked("invalid_argument");
                return;
            }
            received++;
            position += (uint)(bytes / SrapPcmOutput.FrameBytes);
        }
    }

    private void OnEvent(JsonElement body)
    {
        if (SrapClient.Text(body, "name") != "stream.canceled" || !body.TryGetProperty("streamId", out var val)
            || !val.TryGetUInt32(out uint id) || id == 0 || (id & 1) != 0) return;
        lock (gate)
        {
            if (id == streamId) FailLocked("canceled");
            else if (canceledBeforeStart != null && canceledBeforeStart.Add(id) && canceledBeforeStart.Count > 16)
                FailLocked("invalid_argument");
        }
    }

    private void Recheck()
    {
        if (expected == null || !expected.SameGrant(session.Capabilities.Capture))
            lock (gate) FailLocked("permission_lost");
    }

    private void FailLocked(string code)
    {
        if (stopping || failure != null) return;
        Volatile.Write(ref failure, new SrapException(code));
        _ = run!.CancelAsync();
    }
}
