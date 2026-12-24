using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Core;

namespace SonicRoute.BenchmarkLab.Helpers;

public sealed class HostStatusSnapshot
{
    public long RequestQpc { get; internal set; }
    public long ResponseQpc { get; internal set; }
    public bool CountersPresent { get; internal set; }
    public int Pid { get; set; }
    public string Edition { get; set; } = "";
    public bool Packaged { get; set; }
    public bool NativeAot { get; set; }
    public bool ReflectionJson { get; set; }
    public string DataDirectory { get; set; } = "";
    public long Window { get; set; }
    public bool TrayRegistered { get; set; }
    public long Messages { get; set; }
    public long TrayRegistrations { get; set; }
    public long Dispatches { get; set; }
    public int Deadlines { get; set; }
    public long TimerFires { get; set; }
    public int Hotkeys { get; set; }
    public long SystemEvents { get; set; }
    public string LastSignal { get; set; } = "";
    public string Language { get; set; } = "";
    public long Allocated { get; set; }
    public long ManagedHeap { get; set; }
    public long LastGcHeap { get; set; }
    public int Gen0 { get; set; }
    public int Gen1 { get; set; }
    public int Gen2 { get; set; }
    public long Generation { get; set; }
}

public sealed class MirrorSinkStatusSnapshot
{
    public string Endpoint { get; set; } = "";
    public long SubmittedFrames { get; set; }
    public long OverflowFrames { get; set; }
    public long EmptyAfterStart { get; set; }
    public double? FirstSignalMs { get; set; }
    public long NonSilentPacketFrames { get; set; }
}

public sealed class MirrorStatusSnapshot
{
    public int Pid { get; set; }
    public bool Active { get; set; }
    public bool EventDriven { get; set; }
    public long Packets { get; set; }
    public long CapturedFrames { get; set; }
    public long Discontinuities { get; set; }
    public double? FirstPacketMs { get; set; }
    public double? StartToFirstPacketMs { get; set; }
    public double? P99DispatchMs { get; set; }
    public long? DispatchAllocatedBytes { get; set; }
    public List<MirrorSinkStatusSnapshot> Sinks { get; set; } = new();
    public string? CapturePath { get; set; }
    public string? FallbackReason { get; set; }
    public int? SourceSampleRate { get; set; }
    public bool? NativeRatePassthrough { get; set; }
    public long? EndpointSwitches { get; set; }
    public long? AlignedHandoffs { get; set; }
    public long? SilentHandoffs { get; set; }
    public long? UnalignedFallbacks { get; set; }
    public long? PacedOverflowEvents { get; set; }
}

public sealed class AudioReleaseReceipt
{
    public int OwnedComInterfaces { get; set; }
    public int VolumeAndDeviceSubscriptions { get; set; }
    public int MtaUsageCookies { get; set; }
}

public sealed class ExitReceiptSnapshot
{
    public int Pid { get; set; }
    public AudioReleaseReceipt? AfterServiceStop { get; set; }
    public long ManagedBytesAllocated { get; set; }
    public DateTimeOffset Utc { get; set; }
}

/// <summary>
/// Direct named-pipe client for SonicRoute 2.00+ isolated NativeControl IPC
/// (`\\.\pipe\SonicRoute.NativeControl.{InstanceId}_{Edition}.{SessionId}.{UserSid}`).
/// Verifies server PID via GetNamedPipeServerProcessId to prevent cross-instance interference.
/// </summary>
public sealed class SonicRouteControlClient
{
    private const int MaxReplyFrameBytes = 256 * 1024;

    private readonly string _instanceId;
    private readonly string _userSid;
    private readonly int _sessionId;
    private readonly string[] _initialCandidates;
    private volatile string? _resolvedEdition;

    public SonicRouteControlClient(string instanceId, string executablePath)
    {
        _instanceId = instanceId;
        using (var identity = WindowsIdentity.GetCurrent())
            _userSid = identity.User?.Value ?? throw new InvalidOperationException("Unable to resolve current Windows user SID.");
        using (var current = Process.GetCurrentProcess())
            _sessionId = current.SessionId;

        string? description = null;
        try { description = FileVersionInfo.GetVersionInfo(executablePath).FileDescription; } catch { }
        string fileName = Path.GetFileName(executablePath);
        _initialCandidates = description?.Contains("Legacy", StringComparison.OrdinalIgnoreCase) == true
            || fileName.Contains("Legacy", StringComparison.OrdinalIgnoreCase)
            ? ["Legacy"]
            : description?.Contains("Lite", StringComparison.OrdinalIgnoreCase) == true
                || fileName.Contains("Lite", StringComparison.OrdinalIgnoreCase)
                ? ["Lite"]
                : string.Equals(description?.Trim(), "SonicRoute", StringComparison.OrdinalIgnoreCase)
                    ? ["Full"]
                    : ["Full", "Lite"];
    }

    public string? ResolvedEdition => _resolvedEdition;

    public async Task<(string Reply, double RoundTripMs)> SendControlAsync(int expectedPid, string verb, string[]? args, CancellationToken token, int timeoutMs = 5000)
    {
        byte[] requestBytes = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { Verb = verb, Args = args ?? Array.Empty<string>() }));
        return await SendFramedAsync("SonicRoute.NativeControl.", expectedPid, requestBytes, token, timeoutMs).ConfigureAwait(false);
    }

    internal async Task RequireOkAsync(int pid, string verb, string[]? args, CancellationToken token)
    {
        var (reply, _) = await SendControlAsync(pid, verb, args, token).ConfigureAwait(false);
        if (reply != "ok") throw new InvalidDataException($"{verb} was not acknowledged: {reply}");
    }

    internal async Task<double?> MeasureRouteChangeAsync(Process target, string pid, string endpoint, CancellationToken token)
    {
        var (original, _) = await SendControlAsync(target.Id, "route", [pid, "render"], token).ConfigureAwait(false);
        if (original.StartsWith("error:", StringComparison.OrdinalIgnoreCase)) return null;
        string restoreTarget = string.IsNullOrWhiteSpace(original) ? "default" : original.Trim();
        if (restoreTarget.Equals(endpoint, StringComparison.OrdinalIgnoreCase)) return null;
        long start = Stopwatch.GetTimestamp();
        try
        {
            var (set, _) = await SendControlAsync(target.Id, "route", [pid, "render", endpoint], token).ConfigureAwait(false);
            var (read, _) = await SendControlAsync(target.Id, "route", [pid, "render"], token).ConfigureAwait(false);
            return set == "ok" && read.Equals(endpoint, StringComparison.OrdinalIgnoreCase)
                ? Stopwatch.GetElapsedTime(start).TotalMilliseconds : null;
        }
        finally
        {
            // A canceled write may have reached the server even without an acknowledgement.
            if (target.HasExited)
                throw new InvalidOperationException("Host exited before the isolated worker route could be verified.");
            var (reset, _) = await SendControlAsync(target.Id, "route", [pid, "render", restoreTarget], CancellationToken.None, 3000).ConfigureAwait(false);
            var (read, _) = await SendControlAsync(target.Id, "route", [pid, "render"], CancellationToken.None, 3000).ConfigureAwait(false);
            bool restored = reset == "ok" && (read.Equals(restoreTarget, StringComparison.OrdinalIgnoreCase)
                || (restoreTarget == "default" && string.IsNullOrWhiteSpace(read)));
            if (!restored)
                throw new InvalidOperationException("Isolated worker route restoration was not confirmed.");
        }
    }

    internal static bool HasSession(string json, int pid)
    {
        if (!json.StartsWith('[')) return false;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray().Any(e => e.TryGetProperty("Pid", out var id) && id.TryGetInt32(out int value)
            && value == pid && e.TryGetProperty("Active", out var active) && active.ValueKind == JsonValueKind.True);
    }

    public async Task<(HostStatusSnapshot? Status, double RoundTripMs)> TryGetStatusAsync(int expectedPid, CancellationToken token, int timeoutMs = 3000)
    {
        try
        {
            long start = Stopwatch.GetTimestamp();
            var (reply, ms) = await SendControlAsync(expectedPid, "status", null, token, timeoutMs).ConfigureAwait(false);
            if (!reply.StartsWith('{')) return (null, ms);
            long end = Stopwatch.GetTimestamp();
            using var doc = JsonDocument.Parse(reply);
            var status = doc.RootElement.Deserialize<HostStatusSnapshot>(BenchmarkJson.DefaultOptions);
            if (status == null || expectedPid <= 0 || status.Pid != expectedPid) return (null, ms);
            status.RequestQpc = start;
            status.ResponseQpc = end;
            status.CountersPresent = HasFields(doc.RootElement, "Pid", "Allocated", "ManagedHeap", "LastGcHeap",
                "Gen0", "Gen1", "Gen2", "Messages", "Dispatches", "TimerFires", "SystemEvents");
            return (status, ms);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return (null, 0); }
    }

    public async Task<(MirrorStatusSnapshot? Status, double RoundTripMs)> TryGetMirrorStatusAsync(int expectedPid, int sourcePid, CancellationToken token, int timeoutMs = 3000)
    {
        try
        {
            var (reply, ms) = await SendControlAsync(expectedPid, "mirror-status", new[] { sourcePid.ToString() }, token, timeoutMs).ConfigureAwait(false);
            if (!reply.StartsWith('{')) return (null, ms);
            return (ParseMirrorStatus(reply, sourcePid), ms);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return (null, 0); }
    }

    internal static MirrorStatusSnapshot? ParseMirrorStatus(string json, int expectedSourcePid)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!HasFields(root, "Pid", "Active", "Packets", "CapturedFrames", "Discontinuities", "Sinks"))
            return null;
        var snapshot = root.Deserialize<MirrorStatusSnapshot>(BenchmarkJson.DefaultOptions);
        if (snapshot == null || expectedSourcePid <= 0 || snapshot.Pid != expectedSourcePid || snapshot.Sinks == null
            || snapshot.Packets < 0 || snapshot.CapturedFrames < 0 || snapshot.Discontinuities < 0)
            return null;

        var sinks = root.EnumerateObject().Single(p => p.Name.Equals("Sinks", StringComparison.OrdinalIgnoreCase)).Value;
        if (sinks.ValueKind != JsonValueKind.Array) return null;
        for (int i = 0; i < snapshot.Sinks.Count; i++)
        {
            if (!HasFields(sinks[i], "Endpoint", "SubmittedFrames", "OverflowFrames", "EmptyAfterStart", "NonSilentPacketFrames")
                || snapshot.Sinks[i] is not { Endpoint.Length: > 0, SubmittedFrames: >= 0, OverflowFrames: >= 0, EmptyAfterStart: >= 0, NonSilentPacketFrames: >= 0 })
                return null;
        }
        return snapshot;
    }

    private static bool HasFields(JsonElement item, params string[] fields)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;
        var names = item.EnumerateObject().Select(p => p.Name).ToArray();
        var unique = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return unique.Count == names.Length && fields.All(unique.Contains);
    }

    public async Task<(bool Ok, double ReadyMs, HostStatusSnapshot? Status)> WaitForControlReadyAsync(Process monitorProcess, CancellationToken token, int timeoutMs = 15000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs && !token.IsCancellationRequested)
        {
            if (monitorProcess.HasExited) return (false, sw.Elapsed.TotalMilliseconds, null);
            var (status, _) = await TryGetStatusAsync(monitorProcess.Id, token, 500).ConfigureAwait(false);
            if (status != null && status.Pid == monitorProcess.Id)
                return (true, sw.Elapsed.TotalMilliseconds, status);
            await Task.Delay(50, token).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        return (false, sw.Elapsed.TotalMilliseconds, null);
    }

    public async Task<bool> TryRequestCleanExitAsync(Process monitorProcess, CancellationToken token, int waitMs = 6000)
    {
        try
        {
            if (monitorProcess.HasExited) return true;
            var (reply, _) = await SendControlAsync(monitorProcess.Id, "exit", null, token, 3000).ConfigureAwait(false);
            if (reply == "ok")
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(waitMs);
                try
                {
                    await monitorProcess.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    return monitorProcess.HasExited;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { }
        return false;
    }

    public static ExitReceiptSnapshot? ReadExitReceipt(string sandboxPath, int? expectedPid = null)
    {
        string path = Path.Combine(sandboxPath, "last-exit.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!HasFields(doc.RootElement, "Pid", "AfterServiceStop") ||
                !HasFields(doc.RootElement.EnumerateObject().Single(p => p.Name.Equals("AfterServiceStop", StringComparison.OrdinalIgnoreCase)).Value,
                    "OwnedComInterfaces", "VolumeAndDeviceSubscriptions", "MtaUsageCookies")) return null;
            var receipt = doc.RootElement.Deserialize<ExitReceiptSnapshot>(BenchmarkJson.DefaultOptions);
            if (receipt == null) return null;
            if (expectedPid.HasValue && receipt.Pid != expectedPid.Value) return null;
            return receipt;
        }
        catch { return null; }
    }

    private async Task<(string Reply, double RoundTripMs)> SendFramedAsync(string pipePrefix, int expectedPid, byte[] request, CancellationToken token, int timeoutMs)
    {
        if (expectedPid <= 0) throw new ArgumentOutOfRangeException(nameof(expectedPid));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(timeoutMs);

        byte[] lengthPrefix = BitConverter.GetBytes(request.Length);
        var sw = Stopwatch.StartNew();

        using var pipe = await ConnectPipeAsync(pipePrefix, expectedPid, timeout.Token).ConfigureAwait(false);
        if (!NativeMethods.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid != expectedPid)
            throw new InvalidDataException($"Control pipe server PID {pid} does not match expected owned PID {expectedPid}.");

        await pipe.WriteAsync(lengthPrefix, timeout.Token).ConfigureAwait(false);
        await pipe.WriteAsync(request, timeout.Token).ConfigureAwait(false);
        await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);

        byte[] prefix = new byte[4];
        await pipe.ReadExactlyAsync(prefix, timeout.Token).ConfigureAwait(false);
        int size = BitConverter.ToInt32(prefix);
        if (size < 1 || size > MaxReplyFrameBytes)
            throw new InvalidDataException($"Invalid IPC reply size: {size} (max {MaxReplyFrameBytes}).");
        byte[] reply = new byte[size];
        await pipe.ReadExactlyAsync(reply, timeout.Token).ConfigureAwait(false);
        sw.Stop();
        return (Encoding.UTF8.GetString(reply), sw.Elapsed.TotalMilliseconds);
    }

    private async Task<NamedPipeClientStream> ConnectPipeAsync(string pipePrefix, int expectedPid, CancellationToken timeoutToken)
    {
        string[] candidates = _resolvedEdition is string known ? [known] : _initialCandidates;
        int sliceMs = candidates.Length == 1 ? 20 : 15;

        bool retry = false;
        while (true)
        {
            timeoutToken.ThrowIfCancellationRequested();
            if (retry && !IsProcessAlive(expectedPid))
                throw new InvalidOperationException($"Target process {expectedPid} exited while waiting for IPC pipe.");

            retry = true;
            foreach (string candidate in candidates)
            {
                string name = $"{pipePrefix}{_instanceId}_{candidate}.{_sessionId}.{_userSid}";
                var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    await pipe.ConnectAsync(sliceMs, timeoutToken).ConfigureAwait(false);
                    _resolvedEdition ??= candidate;
                    return pipe;
                }
                catch (TimeoutException) { pipe.Dispose(); }
                catch { pipe.Dispose(); throw; }
            }
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch { return false; }
    }
}
