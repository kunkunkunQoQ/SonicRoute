using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SonicRoute.BenchmarkLab.Core;

public sealed class ProcessMonitor : IDisposable
{
    private static readonly uint SizeOfMemEx = (uint)Marshal.SizeOf<NativeMethods.PROCESS_MEMORY_COUNTERS_EX>();
    private static readonly uint SizeOfMemEx2 = (uint)Marshal.SizeOf<NativeMethods.PROCESS_MEMORY_COUNTERS_EX2>();

    private static readonly string[] SandboxEscapeEnvVars =
    [
        "SONICROUTE_CANDIDATE_ROOT",
        "SONICROUTE_CANDIDATE_ID",
        "SONICROUTE_TEST_ADB_LOOPBACK_PORT"
    ];

    private readonly Process _process;
    private readonly int _processId;
    private IntPtr _processHandle;
    private readonly bool _ownsProcess;
    private readonly ProcessJobObject? _jobObject;
    private readonly int _sampleIntervalMs;
    private readonly bool _sampleSockets;
    private readonly List<ProcessSample> _samples = new();
    private readonly object _lock = new();
    private readonly object _nativeBufLock = new();

    private IntPtr _sysInfoBuf;
    private int _sysInfoBufSize;
    private byte[]? _socketBuf;
    private bool _useMemEx2 = true;

    private CancellationTokenSource? _cts;
    private Task? _monitorTask;
    private int _disposed;
    private string? _measurementError;
    private bool _exitedDuringMeasurement;
    private int _sampleIndex;
    private long _startupInputIdleBits = BitConverter.DoubleToInt64Bits(double.NaN);

    public int ProcessId => _processId;
    public Process Process => _process;
    public IReadOnlyList<ProcessSample> Samples { get { lock (_lock) return _samples.ToArray(); } }

    public double? StartupInputIdleMs
    {
        get
        {
            double val = BitConverter.Int64BitsToDouble(Volatile.Read(ref _startupInputIdleBits));
            return double.IsFinite(val) ? val : null;
        }
    }

    public double? StartupLatencyMs => StartupInputIdleMs;
    public double? ResponseLatencyMs { get; set; }
    public Action<ProcessSample>? OnSample { get; set; }

    private double _selfCpuStartMs;
    private double _selfCpuEndMs;

    private ProcessMonitor(Process process, bool ownsProcess, ProcessJobObject? jobObject, int sampleIntervalMs = 200, bool sampleSockets = false)
    {
        _process = process;
        _processId = process.Id;
        try { _processHandle = process.Handle; }
        catch { _processHandle = IntPtr.Zero; }
        _ownsProcess = ownsProcess;
        _jobObject = jobObject;
        _sampleIntervalMs = Math.Max(20, sampleIntervalMs);
        _sampleSockets = sampleSockets;
    }

    private void SetStartupInputIdleMs(double value) =>
        Volatile.Write(ref _startupInputIdleBits, BitConverter.DoubleToInt64Bits(value));

    public static ProcessMonitor Launch(
        string executablePath,
        string arguments = "",
        string? workingDirectory = null,
        IDictionary<string, string>? environmentVariables = null,
        int sampleIntervalMs = 200,
        bool measureStartupLatency = true,
        bool sampleSockets = false)
    {
        if (!File.Exists(executablePath))
            throw new FileNotFoundException($"Target executable not found: {executablePath}");

        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            Arguments = arguments,
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (environmentVariables != null)
        {
            bool hasSandboxDataDir = environmentVariables.Keys.Any(k =>
                string.Equals(k, "SONICROUTE_DATA_DIRECTORY", StringComparison.OrdinalIgnoreCase));

            if (hasSandboxDataDir)
            {
                foreach (string escapeVar in SandboxEscapeEnvVars)
                {
                    bool explicitlyProvided = environmentVariables.Keys.Any(k =>
                        string.Equals(k, escapeVar, StringComparison.OrdinalIgnoreCase));
                    if (!explicitlyProvided)
                        startInfo.Environment.Remove(escapeVar);
                }
            }

            foreach (var kvp in environmentVariables)
            {
                if (kvp.Value == null)
                    startInfo.Environment.Remove(kvp.Key);
                else
                    startInfo.Environment[kvp.Key] = kvp.Value;
            }
        }

        var jobObject = new ProcessJobObject();
        var sw = Stopwatch.StartNew();
        var process = new Process { StartInfo = startInfo };

        try
        {
            if (!process.Start()) throw new InvalidOperationException($"Failed to launch process: {executablePath}");
            if (!jobObject.AssignProcess(process))
                throw new InvalidOperationException("Target could not be assigned to the cleanup Job Object (or exited immediately).");
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
            jobObject.Dispose();
            throw;
        }

        var monitor = new ProcessMonitor(process, ownsProcess: true, jobObject, sampleIntervalMs, sampleSockets);

        if (measureStartupLatency)
        {
            // Non-blocking background probe so Launch() never stalls VerifyReadyAsync for up to 5000ms.
            try
            {
                var safeHandle = process.SafeHandle;
                bool addedRef = false;
                try
                {
                    safeHandle.DangerousAddRef(ref addedRef);
                    if (addedRef)
                    {
                        IntPtr rawHandle = safeHandle.DangerousGetHandle();
                        _ = Task.Run(() =>
                        {
                            try
                            {
                                if (NativeMethods.WaitForInputIdle(rawHandle, 5000) == 0)
                                    monitor.SetStartupInputIdleMs(sw.Elapsed.TotalMilliseconds);
                            }
                            catch { }
                            finally
                            {
                                safeHandle.DangerousRelease();
                            }
                        });
                    }
                }
                catch
                {
                    if (addedRef) safeHandle.DangerousRelease();
                }
            }
            catch { }
        }

        return monitor;
    }

    public static ProcessMonitor Attach(int processId, int sampleIntervalMs = 200, bool sampleSockets = false)
    {
        var process = Process.GetProcessById(processId);
        return new ProcessMonitor(process, ownsProcess: false, jobObject: null, sampleIntervalMs, sampleSockets);
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_monitorTask != null) return;

        _selfCpuStartMs = GetCurrentProcessCpuMs();
        _cts = new CancellationTokenSource();
        _monitorTask = MonitoringLoopAsync(_cts.Token);
    }

    public async Task<ProcessMetricSummary> StopAsync()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_cts != null && !_cts.IsCancellationRequested)
            _cts.Cancel();

        if (_monitorTask != null)
        {
            try { await _monitorTask.ConfigureAwait(false); } catch { }
        }

        _selfCpuEndMs = GetCurrentProcessCpuMs();
        double monitorSelfCpu = Math.Max(0, _selfCpuEndMs - _selfCpuStartMs);

        lock (_lock)
        {
            double duration = _samples.Count > 1
                ? (_samples[^1].ElapsedMs - _samples[0].ElapsedMs) / 1000.0
                : 0;

            var summary = ProcessMetricSummary.Aggregate(_samples, duration, monitorSelfCpu);
            summary.SamplingQuality = SamplingQuality.Calculate(_samples, _sampleIntervalMs);
            if (!_sampleSockets)
                summary.NetworkIoNotes = "Socket sampling disabled for this scenario (enable sampleSockets: true for per-PID TCP/UDP counts via iphlpapi).";
            summary.StartupLatencyMs = StartupInputIdleMs;
            summary.ResponseLatencyMs = ResponseLatencyMs;
            summary.ProcessExitedDuringMeasurement = _exitedDuringMeasurement;
            summary.MeasurementError = _measurementError;
            summary.MeasurementValid = summary.MeasurementValid && _measurementError == null && !_exitedDuringMeasurement;
            return summary;
        }
    }

    private static bool HasProcessExitedFast(IntPtr hProcess) =>
        NativeMethods.WaitForSingleObject(hProcess, 0) == NativeMethods.WAIT_OBJECT_0;

    private async Task MonitoringLoopAsync(CancellationToken token)
    {
        IntPtr hProcess = _processHandle;
        if (hProcess == IntPtr.Zero)
        {
            try { hProcess = _processHandle = _process.Handle; }
            catch (Exception error) { _measurementError = error.Message; return; }
        }

        long loopStart = Stopwatch.GetTimestamp();
        bool hasPrevSample = false;
        double prevCpuTime = 0;
        double prevWallMs = 0;
        double prevCpuPerCore = 0;
        double prevCpuMachine = 0;
        int processorCount = Environment.ProcessorCount;
        double nextDueMs = _sampleIntervalMs;

        try
        {
            if (HasProcessExitedFast(hProcess))
            {
                _exitedDuringMeasurement = true;
                return;
            }

            Sample(
                hProcess,
                loopStart,
                ref hasPrevSample,
                ref prevCpuTime,
                ref prevWallMs,
                ref prevCpuPerCore,
                ref prevCpuMachine,
                processorCount,
                isFinalSample: false);

            while (!token.IsCancellationRequested)
            {
                double nowMs = Stopwatch.GetElapsedTime(loopStart).TotalMilliseconds;
                while (nextDueMs <= nowMs + 1.0)
                    nextDueMs += _sampleIntervalMs;

                int delayMs = Math.Max(1, (int)Math.Round(nextDueMs - nowMs));
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                nextDueMs += _sampleIntervalMs;

                if (HasProcessExitedFast(hProcess))
                {
                    _exitedDuringMeasurement = true;
                    break;
                }

                Sample(
                    hProcess,
                    loopStart,
                    ref hasPrevSample,
                    ref prevCpuTime,
                    ref prevWallMs,
                    ref prevCpuPerCore,
                    ref prevCpuMachine,
                    processorCount,
                    isFinalSample: false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { _measurementError = error.Message; }
        finally
        {
            try
            {
                if (_measurementError == null && !_exitedDuringMeasurement)
                {
                    if (HasProcessExitedFast(hProcess))
                    {
                        _exitedDuringMeasurement = true;
                    }
                    else
                    {
                        Sample(
                            hProcess,
                            loopStart,
                            ref hasPrevSample,
                            ref prevCpuTime,
                            ref prevWallMs,
                            ref prevCpuPerCore,
                            ref prevCpuMachine,
                            processorCount,
                            isFinalSample: true);
                    }
                }
            }
            catch (Exception error)
            {
                _measurementError ??= error.Message;
            }
            finally
            {
                FreeSysInfoBuffer();
            }
        }
    }

    private void Sample(
        IntPtr hProcess,
        long loopStartTimestamp,
        ref bool hasPrevSample,
        ref double prevCpuTime,
        ref double prevWallMs,
        ref double prevCpuPerCore,
        ref double prevCpuMachine,
        int processorCount,
        bool isFinalSample)
    {
        long readStarted = Stopwatch.GetTimestamp();

        // Capture GetProcessTimes and monotonic timestamp back-to-back to minimize wall/CPU skew.
        if (!NativeMethods.GetProcessTimes(hProcess, out _, out _, out long kernelTime, out long userTime))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CPU measurement failed.");
        long sampleTimestamp = Stopwatch.GetTimestamp();
        double currentWallMs = Stopwatch.GetElapsedTime(loopStartTimestamp, sampleTimestamp).TotalMilliseconds;

        ulong? cpuCycles = NativeMethods.QueryProcessCycleTime(hProcess, out ulong rawCycles) ? rawCycles : null;

        double deltaWall = currentWallMs - prevWallMs;
        if (isFinalSample && hasPrevSample && deltaWall <= 0.001)
            return; // Avoid non-monotonic or zero-width final trailing interval

        double userMs = userTime / 10000.0;
        double kernelMs = kernelTime / 10000.0;
        double totalCpuMs = userMs + kernelMs;

        double deltaCpu = totalCpuMs - prevCpuTime;
        double shortTrailingCutoffMs = Math.Min(_sampleIntervalMs * 0.85, Math.Max(_sampleIntervalMs * 0.25, 32.0));
        bool isShortTrailing = isFinalSample && hasPrevSample && deltaWall < shortTrailingCutoffMs;

        double cpuPercentPerCore = 0;
        double cpuPercentMachine = 0;
        if (hasPrevSample && deltaWall > 0)
        {
            if (isShortTrailing)
            {
                // Avoid artificial >1000% quantum spikes on sub-quarter-interval trailing sample.
                cpuPercentPerCore = prevCpuPerCore;
                cpuPercentMachine = prevCpuMachine;
            }
            else
            {
                cpuPercentPerCore = Math.Max(0, (deltaCpu / deltaWall) * 100.0);
                cpuPercentMachine = cpuPercentPerCore / processorCount;
                prevCpuPerCore = cpuPercentPerCore;
                prevCpuMachine = cpuPercentMachine;
            }
        }

        prevCpuTime = totalCpuMs;
        prevWallMs = currentWallMs;
        hasPrevSample = true;

        long workingSet = 0, peakWorkingSet = 0, privateBytes = 0;
        long? privateWorkingSet = null;
        uint pageFaults = 0;

        bool memOk = false;
        if (_useMemEx2)
        {
            if (NativeMethods.K32GetProcessMemoryInfo(hProcess, out NativeMethods.PROCESS_MEMORY_COUNTERS_EX2 mem2, SizeOfMemEx2))
            {
                workingSet = (long)mem2.WorkingSetSize.ToUInt64();
                peakWorkingSet = (long)mem2.PeakWorkingSetSize.ToUInt64();
                privateBytes = (long)mem2.PrivateUsage.ToUInt64();
                privateWorkingSet = (long)mem2.PrivateWorkingSetSize.ToUInt64();
                pageFaults = mem2.PageFaultCount;
                memOk = true;
            }
            else
            {
                _useMemEx2 = false;
            }
        }

        if (!memOk)
        {
            if (NativeMethods.K32GetProcessMemoryInfo(hProcess, out NativeMethods.PROCESS_MEMORY_COUNTERS_EX mem, SizeOfMemEx))
            {
                workingSet = (long)mem.WorkingSetSize.ToUInt64();
                peakWorkingSet = (long)mem.PeakWorkingSetSize.ToUInt64();
                privateBytes = (long)mem.PrivateUsage.ToUInt64();
                pageFaults = mem.PageFaultCount;
            }
            else
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Memory measurement failed; zero is not a valid substitute.");
            }
        }

        if (!NativeMethods.GetProcessHandleCount(hProcess, out uint handleCount))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Handle measurement failed.");

        int gdiObjects = (int)NativeMethods.GetGuiResources(hProcess, NativeMethods.GR_GDIOBJECTS);
        int userObjects = (int)NativeMethods.GetGuiResources(hProcess, NativeMethods.GR_USEROBJECTS);

        if (!NativeMethods.GetProcessIoCounters(hProcess, out NativeMethods.IO_COUNTERS io))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "I/O measurement failed.");

        int? fastThreads;
        lock (_nativeBufLock)
        {
            fastThreads = NativeMethods.GetProcessThreadCountFast(hProcess, _processId, ref _sysInfoBuf, ref _sysInfoBufSize);
        }
        if (!fastThreads.HasValue)
            throw new InvalidOperationException("Thread count measurement failed.");
        int threadCount = fastThreads.Value;

        int? tcpSockets = null, udpSockets = null;
        if (_sampleSockets && (_sampleIndex % 5 == 0))
        {
            var (t, u) = NativeMethods.CountProcessSockets(_processId, ref _socketBuf);
            tcpSockets = t;
            udpSockets = u;
        }
        _sampleIndex++;

        var sample = new ProcessSample
        {
            TimestampUtc = DateTime.UtcNow,
            ElapsedMs = currentWallMs,
            CollectionDurationMs = Stopwatch.GetElapsedTime(readStarted).TotalMilliseconds,
            TotalCpuTimeMs = totalCpuMs,
            UserCpuTimeMs = userMs,
            KernelCpuTimeMs = kernelMs,
            CpuCycles = cpuCycles,
            IsTrailingShortSample = isShortTrailing,
            IsStopEndpointSample = isFinalSample,
            InstantCpuPercentMachine = cpuPercentMachine,
            InstantCpuPercentPerCore = cpuPercentPerCore,
            WorkingSetBytes = workingSet,
            PeakWorkingSetBytes = peakWorkingSet,
            PrivateBytes = privateBytes,
            PrivateWorkingSetBytes = privateWorkingSet,
            PageFaultCount = pageFaults,
            ThreadCount = threadCount,
            HandleCount = (int)handleCount,
            GdiObjectCount = gdiObjects,
            UserObjectCount = userObjects,
            IoReadBytes = io.ReadTransferCount,
            IoWriteBytes = io.WriteTransferCount,
            IoReadOps = io.ReadOperationCount,
            IoWriteOps = io.WriteOperationCount,
            TcpSocketCount = tcpSockets,
            UdpSocketCount = udpSockets,
            ManagedMemoryBytes = null
        };

        lock (_lock) _samples.Add(sample);
        try { OnSample?.Invoke(sample); } catch { }
    }

    private void FreeSysInfoBuffer()
    {
        lock (_nativeBufLock)
        {
            if (_sysInfoBuf != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_sysInfoBuf);
                _sysInfoBuf = IntPtr.Zero;
                _sysInfoBufSize = 0;
            }
        }
    }

    private static double GetCurrentProcessCpuMs()
    {
        if (NativeMethods.GetProcessTimes((IntPtr)(-1), out _, out _, out long kernelTime, out long userTime))
            return (kernelTime + userTime) / 10000.0;
        return 0;
    }

    public void Kill()
    {
        if (!_ownsProcess) throw new InvalidOperationException("Only processes launched and owned by this monitor can be terminated.");
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch { }
    }

    public bool WaitForExit(int timeoutMilliseconds)
    {
        try { return _process.WaitForExit(timeoutMilliseconds); }
        catch { return true; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try
        {
            if (_cts != null)
            {
                try { _cts.Cancel(); } catch { }
                try { _monitorTask?.Wait(2000); } catch { }
                try { _cts.Dispose(); } catch { }
            }
        }
        finally
        {
            if (_ownsProcess)
            {
                try
                {
                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                        _process.WaitForExit(3000);
                    }
                }
                catch { }
            }
            try { _process.Dispose(); } catch { }
            try { _jobObject?.Dispose(); } catch { }
            FreeSysInfoBuffer();
        }
        GC.SuppressFinalize(this);
    }
}
