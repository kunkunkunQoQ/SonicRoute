using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using SonicRoute.BenchmarkLab.Core;

namespace SonicRoute.BenchmarkLab.Helpers;

public sealed class HostStatusSnapshot
{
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
    private string? _resolvedEdition;

    public SonicRouteControlClient(string instanceId, string executablePath)
    {
        _instanceId = instanceId;
        using (var identity = WindowsIdentity.GetCurrent())
            _userSid = identity.User?.Value ?? throw new InvalidOperationException("Unable to resolve current Windows user SID.");
        using (var current = Process.GetCurrentProcess())
            _sessionId = current.SessionId;

        string? description = null;
        try { description = FileVersionInfo.GetVersionInfo(executablePath).FileDescription; } catch { }
        _initialCandidates = description?.Contains("Legacy", StringComparison.OrdinalIgnoreCase) == true
            ? ["Legacy"]
            : description?.Contains("Lite", StringComparison.OrdinalIgnoreCase) == true
                ? ["Lite"]
                : ["Full", "Lite"];
    }

    public string? ResolvedEdition => _resolvedEdition;

    public async Task<(string Reply, double RoundTripMs)> SendControlAsync(int expectedPid, string verb, string[]? args, CancellationToken token, int timeoutMs = 5000)
    {
        byte[] requestBytes = Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { Verb = verb, Args = args ?? Array.Empty<string>() }));
        return await SendFramedAsync("SonicRoute.NativeControl.", expectedPid, requestBytes, token, timeoutMs).ConfigureAwait(false);
    }

    public async Task<(HostStatusSnapshot? Status, double RoundTripMs)> TryGetStatusAsync(int expectedPid, CancellationToken token, int timeoutMs = 3000)
    {
        try
        {
            var (reply, ms) = await SendControlAsync(expectedPid, "status", null, token, timeoutMs).ConfigureAwait(false);
            if (!reply.StartsWith('{')) return (null, ms);
            return (JsonSerializer.Deserialize<HostStatusSnapshot>(reply, BenchmarkJson.DefaultOptions), ms);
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
            return (JsonSerializer.Deserialize<MirrorStatusSnapshot>(reply, BenchmarkJson.DefaultOptions), ms);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return (null, 0); }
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
            var receipt = JsonSerializer.Deserialize<ExitReceiptSnapshot>(File.ReadAllText(path), BenchmarkJson.DefaultOptions);
            if (receipt == null) return null;
            if (expectedPid.HasValue && receipt.Pid != expectedPid.Value) return null;
            return receipt;
        }
        catch { return null; }
    }

    private async Task<(string Reply, double RoundTripMs)> SendFramedAsync(string pipePrefix, int expectedPid, byte[] request, CancellationToken token, int timeoutMs)
    {
        if (expectedPid > 0 && !IsProcessAlive(expectedPid))
            throw new InvalidOperationException($"Target process {expectedPid} exited before IPC request.");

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
        string[] candidates = _resolvedEdition != null ? [_resolvedEdition] : _initialCandidates;
        int sliceMs = candidates.Length == 1 ? 100 : 80;

        while (true)
        {
            timeoutToken.ThrowIfCancellationRequested();
            if (expectedPid > 0 && !IsProcessAlive(expectedPid))
                throw new InvalidOperationException($"Target process {expectedPid} exited while waiting for IPC pipe.");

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
