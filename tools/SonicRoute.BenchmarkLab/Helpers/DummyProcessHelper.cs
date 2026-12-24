using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SonicRoute.BenchmarkLab.Helpers;

public sealed class ForegroundSwitchStats
{
    public int Requested { get; set; }
    public int Successful { get; set; }
    public int Failed { get; set; }
    public double SuccessRate => Requested > 0 ? (double)Successful / Requested : 0;
}

internal static class DummyProcessHelper
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    public static async Task<int> SimulateProcessChurnAsync(string processName, int count, int delayMs, CancellationToken token)
    {
        int spawned = 0;
        for (int i = 0; i < count && !token.IsCancellationRequested; i++)
        {
            try
            {
                using var p = Core.ProcessMonitor.Launch(processName, "__worker idle 2000", measureStartupLatency: false);
                await Task.Delay(1500, token).ConfigureAwait(false);
                p.Kill();
                p.WaitForExit(1000);
                spawned++;
                await Task.Delay(delayMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
        return spawned;
    }

    public static async Task<ForegroundSwitchStats> SimulateForegroundSwitchesAsync(int targetSwitches, int switchDelayMs, CancellationToken token)
    {
        var stats = new ForegroundSwitchStats();
        Process? p1 = null;
        Process? p2 = null;
        using var job = new Core.ProcessJobObject();

        try
        {
            var psi1 = new ProcessStartInfo("cmd.exe", "/k title BenchmarkFocus1")
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Normal
            };
            var psi2 = new ProcessStartInfo("cmd.exe", "/k title BenchmarkFocus2")
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Normal
            };

            p1 = Process.Start(psi1);
            p2 = Process.Start(psi2);
            if (p1 != null && !job.AssignProcess(p1) && !p1.HasExited) throw new InvalidOperationException("Cannot own foreground helper.");
            if (p2 != null && !job.AssignProcess(p2) && !p2.HasExited) throw new InvalidOperationException("Cannot own foreground helper.");

            await Task.Delay(400, token).ConfigureAwait(false);

            if (p1 != null && p2 != null)
            {
                for (int i = 0; i < targetSwitches && !token.IsCancellationRequested; i++)
                {
                    var target = (i % 2 == 0) ? p1 : p2;
                    stats.Requested++;
                    try
                    {
                        target.Refresh();
                        if (!target.HasExited && target.MainWindowHandle != IntPtr.Zero)
                        {
                            SetForegroundWindow(target.MainWindowHandle);
                            await Task.Delay(80, token).ConfigureAwait(false);
                            IntPtr actualFg = GetForegroundWindow();
                            if (actualFg == target.MainWindowHandle) stats.Successful++;
                            else stats.Failed++;
                        }
                        else stats.Failed++;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch { stats.Failed++; }

                    int remainingDelay = Math.Max(50, switchDelayMs - 80);
                    await Task.Delay(remainingDelay, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            try { if (p1 != null && !p1.HasExited) p1.Kill(true); } catch { }
            try { if (p2 != null && !p2.HasExited) p2.Kill(true); } catch { }
            p1?.Dispose();
            p2?.Dispose();
        }
        return stats;
    }
}

/// <summary>
/// Manages an owned isolated WASAPI audio-source worker process (`__worker audio-source`)
/// with stdin/stdout command channel (PULSE, GETVOL, STOP) inside a Windows Job Object.
/// </summary>
public sealed class IsolatedAudioSourceHandle : IDisposable
{
    private readonly Process _process;
    private readonly Core.ProcessJobObject _job;
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private int _seqCounter;
    private int _disposed;

    public sealed record PulseEmission(long PredictedPlayoutQpc, long SubmitQpc, int Direction);

    public int ProcessId => _process.Id;
    public bool HasExited => _process.HasExited;
    public string ReadyDiagnostics { get; }

    private IsolatedAudioSourceHandle(Process process, Core.ProcessJobObject job, string readyDiagnostics)
    {
        _process = process;
        _job = job;
        ReadyDiagnostics = readyDiagnostics;
    }

    public static async Task<IsolatedAudioSourceHandle> StartAsync(
        string workerExecutable,
        long durationMs = 60000,
        float amplitude = 0.0004f,
        string? endpointId = null,
        CancellationToken token = default)
    {
        var args = $"__worker audio-source --duration {durationMs} --amplitude {amplitude.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        if (!string.IsNullOrWhiteSpace(endpointId)) args += $" --endpoint \"{endpointId}\"";

        var psi = new ProcessStartInfo
        {
            FileName = workerExecutable,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var job = new Core.ProcessJobObject();
        var process = new Process { StartInfo = psi };
        try
        {
            process.ErrorDataReceived += (_, _) => { }; // Drain stderr asynchronously to prevent pipe buffer deadlock
            if (!process.Start()) throw new InvalidOperationException("Failed to start isolated audio source worker.");
            process.BeginErrorReadLine();
            if (!job.AssignProcess(process)) throw new InvalidOperationException("Failed to assign audio source worker to Job Object.");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(6000);
            string? line = await process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
            string trimmed = line?.Trim() ?? "";
            if (!trimmed.Equals("READY", StringComparison.Ordinal) && !trimmed.StartsWith("READY ", StringComparison.Ordinal))
                throw new InvalidOperationException($"Audio source worker failed to initialize: {line ?? "<eof>"}");
            return new IsolatedAudioSourceHandle(process, job, trimmed);
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
            process.Dispose();
            job.Dispose();
            throw;
        }
    }

    public async Task<ILoopbackPulseProbe> CreateInProcessLoopbackProbeAsync(string endpointId, CancellationToken token)
    {
        var probe = new RemoteSourceLoopbackProbe(this, endpointId);
        await probe.InitializeAsync(token).ConfigureAwait(false);
        return probe;
    }

    internal async Task<string?> SendLoopbackCommandAsync(string commandLine, string okPrefix, string? errPrefix, int timeoutMs, CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0 || _process.HasExited) return null;
        await _ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _process.HasExited) return null;
            await _process.StandardInput.WriteLineAsync(commandLine).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync().ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(timeoutMs);
            while (true)
            {
                string? line = await _process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (line == null) return null;
                if (line.StartsWith(okPrefix, StringComparison.Ordinal)) return line;
                if (errPrefix != null && line.StartsWith(errPrefix, StringComparison.Ordinal)) return line;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (ObjectDisposedException) { return null; }
        finally { try { _ioGate.Release(); } catch (ObjectDisposedException) { } }
    }

    internal int NextSeq() => Interlocked.Increment(ref _seqCounter);

    private sealed class RemoteSourceLoopbackProbe : ILoopbackPulseProbe
    {
        private readonly IsolatedAudioSourceHandle _owner;
        private readonly string _endpointId;
        private bool _ready;

        public int? SampleRate => StreamDiagnostics?.SampleRate;
        public AudioStreamDiagnostics? StreamDiagnostics { get; private set; }
        public string? InitError { get; private set; }
        public long CapturedPackets { get; private set; }
        public int RejectedTimestampPackets { get; private set; }
        public int DiscontinuityPackets { get; private set; }
        public int SilentPackets { get; private set; }

        public RemoteSourceLoopbackProbe(IsolatedAudioSourceHandle owner, string endpointId)
        {
            _owner = owner;
            _endpointId = endpointId;
        }

        public async Task InitializeAsync(CancellationToken token)
        {
            int seq = _owner.NextSeq();
            string okPrefix = $"LB_READY {seq} ";
            string errPrefix = $"LB_ERR {seq} ";
            string? line = await _owner.SendLoopbackCommandAsync($"LB_INIT {seq} {_endpointId}", okPrefix, errPrefix, 5500, token).ConfigureAwait(false);
            if (line != null && line.StartsWith(okPrefix, StringComparison.Ordinal))
            {
                var p = line.Substring(okPrefix.Length).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 9
                    && int.TryParse(p[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int rate)
                    && int.TryParse(p[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int ch)
                    && int.TryParse(p[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int bits)
                    && uint.TryParse(p[4], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out uint buf)
                    && double.TryParse(p[5], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double defP)
                    && double.TryParse(p[6], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double minP)
                    && double.TryParse(p[7], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double lat))
                {
                    StreamDiagnostics = new AudioStreamDiagnostics(rate, ch, bits, p[3], buf, defP, minP, lat, p[8] == "1");
                    _ready = true;
                    return;
                }
            }
            InitError = line != null && line.StartsWith(errPrefix, StringComparison.Ordinal)
                ? line.Substring(errPrefix.Length)
                : "In-source loopback probe failed to initialize.";
        }

        public Task<bool> WaitReadyAsync(int timeoutMs = 4000, CancellationToken token = default) => Task.FromResult(_ready);

        public async Task<long> ArmAsync(long minQpc, int expectedDirection, CancellationToken token)
        {
            int seq = _owner.NextSeq();
            string okPrefix = $"LB_ARMED {seq} ";
            string? line = await _owner.SendLoopbackCommandAsync($"LB_ARM {seq} {minQpc} {expectedDirection}", okPrefix, null, 2000, token).ConfigureAwait(false);
            if (line != null && line.StartsWith(okPrefix, StringComparison.Ordinal)
                && long.TryParse(line.Substring(okPrefix.Length).Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long pkts))
            {
                CapturedPackets = pkts;
                return pkts;
            }
            return CapturedPackets;
        }

        public void Disarm() { }

        public async Task<LoopbackDetectionResult?> WaitForDetectionAsync(int timeoutMs, CancellationToken token)
        {
            int seq = _owner.NextSeq();
            string okPrefix = $"LB_DET {seq} ";
            string? line = await _owner.SendLoopbackCommandAsync($"LB_WAIT {seq} {timeoutMs}", okPrefix, null, timeoutMs + 2500, token).ConfigureAwait(false);
            if (line == null || !line.StartsWith(okPrefix, StringComparison.Ordinal)) return null;
            var p = line.Substring(okPrefix.Length).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 8)
            {
                if (long.TryParse(p[4], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long pkts)) CapturedPackets = pkts;
                if (int.TryParse(p[5], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int rej)) RejectedTimestampPackets = rej;
                if (int.TryParse(p[6], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int disc)) DiscontinuityPackets = disc;
                if (int.TryParse(p[7], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int sil)) SilentPackets = sil;
                if (p[0] != "NONE"
                    && long.TryParse(p[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long onset)
                    && double.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double corr)
                    && float.TryParse(p[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float amp)
                    && int.TryParse(p[3], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int dir))
                {
                    return new LoopbackDetectionResult(onset, corr, amp, dir);
                }
            }
            return null;
        }

        public void Dispose() { }
    }

    public async Task<long?> EmitPulseAsync(CancellationToken token)
    {
        var emitted = await EmitPulseDetailedAsync(0, token).ConfigureAwait(false);
        return emitted?.PredictedPlayoutQpc;
    }

    public async Task<PulseEmission?> EmitPulseDetailedAsync(int direction, CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0 || _process.HasExited) return null;
        await _ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _process.HasExited) return null;
            int seq = Interlocked.Increment(ref _seqCounter);
            int actualDir = direction != 0 ? (direction > 0 ? 1 : -1) : (seq % 2 == 0 ? -1 : 1);
            await _process.StandardInput.WriteLineAsync($"PULSE {seq} {actualDir}").ConfigureAwait(false);
            await _process.StandardInput.FlushAsync().ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(2000);
            string expectedPrefix = $"PULSE_TS {seq} ";
            while (true)
            {
                string? line = await _process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (line == null) return null;
                if (line.StartsWith(expectedPrefix, StringComparison.Ordinal))
                {
                    var parts = line.Substring(expectedPrefix.Length).Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 1 && long.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long playoutQpc))
                    {
                        long submitQpc = parts.Length >= 2 && long.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long sq) ? sq : playoutQpc;
                        int dirOut = parts.Length >= 3 && int.TryParse(parts[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int dv) ? dv : actualDir;
                        return new PulseEmission(playoutQpc, submitQpc, dirOut);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (ObjectDisposedException) { return null; }
        finally { try { _ioGate.Release(); } catch (ObjectDisposedException) { } }
    }

    public async Task<(long ReopenedQpc, string EndpointId)?> ReopenStreamAsync(CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0 || _process.HasExited) return null;
        await _ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _process.HasExited) return null;
            int seq = Interlocked.Increment(ref _seqCounter);
            await _process.StandardInput.WriteLineAsync($"REOPEN {seq}").ConfigureAwait(false);
            await _process.StandardInput.FlushAsync().ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(4000);
            string okPrefix = $"REOPENED {seq} ";
            string errReply = $"REOPEN_ERR {seq}";
            while (true)
            {
                string? line = await _process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (line == null || line.Equals(errReply, StringComparison.Ordinal)) return null;
                if (line.StartsWith(okPrefix, StringComparison.Ordinal))
                {
                    var rest = line.Substring(okPrefix.Length);
                    int sp = rest.IndexOf(' ');
                    if (sp > 0 && long.TryParse(rest.AsSpan(0, sp), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long qpc))
                        return (qpc, rest.Substring(sp + 1).Trim());
                    return null;
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (ObjectDisposedException) { return null; }
        finally { try { _ioGate.Release(); } catch (ObjectDisposedException) { } }
    }

    public async Task SetBaseAmplitudeAsync(float amplitude, CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0 || _process.HasExited) return;
        await _ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _process.HasExited) return;
            await _process.StandardInput.WriteLineAsync($"GAIN {amplitude.ToString(System.Globalization.CultureInfo.InvariantCulture)}").ConfigureAwait(false);
            await _process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch { }
        finally { try { _ioGate.Release(); } catch (ObjectDisposedException) { } }
    }

    public async Task<(int Percent, bool Muted)?> ReadVolumeAsync(CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0 || _process.HasExited) return null;
        await _ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _process.HasExited) return null;
            int seq = Interlocked.Increment(ref _seqCounter);
            await _process.StandardInput.WriteLineAsync($"GETVOL {seq}").ConfigureAwait(false);
            await _process.StandardInput.FlushAsync().ConfigureAwait(false);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(2000);
            string okPrefix = $"VOL {seq} ";
            string errReply = $"VOL_ERR {seq}";
            while (true)
            {
                string? line = await _process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (line == null) return null;
                if (line.Equals(errReply, StringComparison.Ordinal) || line.Equals("VOL_ERR", StringComparison.Ordinal))
                    return null;
                if (line.StartsWith(okPrefix, StringComparison.Ordinal))
                {
                    var parts = line.AsSpan(okPrefix.Length).ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int pct))
                        return (pct, parts[1] == "1");
                    return null;
                }
                // Discard stale/unmatched lines left over from any previous timed-out request.
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            try { _ioGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            if (!_process.HasExited)
            {
                try { _process.StandardInput.WriteLine("STOP"); _process.StandardInput.Close(); } catch { }
                if (!_process.WaitForExit(1500)) _process.Kill(true);
            }
        }
        catch { }
        try { _process.Dispose(); } catch { }
        try { _job.Dispose(); } catch { }
        try { _ioGate.Dispose(); } catch { }
    }
}
