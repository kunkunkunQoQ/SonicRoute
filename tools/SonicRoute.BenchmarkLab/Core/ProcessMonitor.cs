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
    private double _nextSocketMs;
    private readonly object _lifecycle = new();
    private HostTimes? _hostStart;
    private double? _hostBusy;
    private long _createdFileTime;
    private CounterCheck? _crossCheck;
    private long _launchQpc;
    private long _launchFileTime;
    public double LaunchElapsedMs => Stopwatch.GetElapsedTime(_launchQpc).TotalMilliseconds;

    public object LaunchReference(long now, long utc, out double elapsedMs)
    {
        elapsedMs = Stopwatch.GetElapsedTime(_launchQpc, now).TotalMilliseconds;
        bool valid = NativeMethods.GetProcessTimes(_processHandle, out long created, out _, out _, out _)
            && created > 0 && created <= utc;
        return new
        {
            QpcLaunchToReplyMs = elapsedMs,
            OsCreationToReplyMs = valid ? (utc - created) / 10000d : (double?)null,
            StartCallToOsCreationMs = valid ? (created - _launchFileTime) / 10000d : (double?)null,
            WallLaunchToReplyMs = (utc - _launchFileTime) / 10000d,
            Scope = "Independent Windows creation FILETIME to observed reply. Process.Start also includes parent-side creation time. UTC can step."
        };
    }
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
    [ThreadStatic] private static ProcessMonitor? _delivering;
    private void RejectCallbackReentry()
    {
        if (ReferenceEquals(_delivering, this))
            throw new InvalidOperationException("Schedule lifecycle changes after the sample callback returns.");
    }

    public Action<ProcessSample>? OnSample { get; set; }

    private double? _selfCpuStartMs;
    private double? _selfCpuEndMs;
    private double? _jobCpuStartMs;
    private double? _jobCpuEndMs;
    private uint? _jobTotalProcesses;
    private (int Pid, double CpuMs, long? PwsBytes)? _audioDgStart;
    private (int Pid, double CpuMs, long? PwsBytes)? _audioDgEnd;
    private Task? _inputIdleTask;
    private long _sampleOriginTicks;
    private long _stopRequestedTicks;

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
        long launch, wall;
        var process = new Process { StartInfo = startInfo };

        try
        {
            wall = ClockCheck.FileTimeNow();
            launch = Stopwatch.GetTimestamp();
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

        var monitor = new ProcessMonitor(process, ownsProcess: true, jobObject, sampleIntervalMs, sampleSockets) { _launchQpc = launch, _launchFileTime = wall };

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
                        monitor._inputIdleTask = Task.Run(() =>
                        {
                            try
                            {
                                if (NativeMethods.WaitForInputIdle(rawHandle, 5000) == 0)
                                    monitor.SetStartupInputIdleMs(monitor.LaunchElapsedMs);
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

    public double WindowElapsedMs => Stopwatch.GetElapsedTime(_sampleOriginTicks).TotalMilliseconds;

    internal async Task CompleteObservationAsync(CancellationToken token)
    {
        // Only short, operation-driven scenarios need a post-action resource observation.
        double remaining = Math.Max(550, 2.5 * _sampleIntervalMs) - WindowElapsedMs;
        if (remaining > 0) await Task.Delay((int)Math.Ceiling(remaining), token).ConfigureAwait(false);
    }

    internal async Task WaitForStartupInputIdleAsync(int maxWaitMs, CancellationToken token)
    {
        var task = _inputIdleTask;
        if (task == null || task.IsCompleted) return;
        try { await task.WaitAsync(TimeSpan.FromMilliseconds(Math.Max(10, maxWaitMs)), token).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    public void Start()
    {
        RejectCallbackReentry();
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_monitorTask != null) return;
            _cts = new CancellationTokenSource();
            _hostStart = HostTimes.Read();
            _selfCpuStartMs = GetCurrentProcessCpuMs();
            _jobCpuStartMs = _jobObject != null && _jobObject.TryReadAccounting(out double jCpu, out _, out _) ? jCpu : null;
            _audioDgStart = TrySampleAudioDg();
            _monitorTask = MonitorAndCaptureSelfCpuAsync(_cts.Token);
        }
    }

    internal async Task StopSamplingAsync()
    {
        RejectCallbackReentry();
        Task? running;
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            running = _monitorTask;
            if (_cts != null && !_cts.IsCancellationRequested)
            {
                Interlocked.CompareExchange(ref _stopRequestedTicks, Stopwatch.GetTimestamp(), 0);
                _cts.Cancel();
            }
        }
        if (running != null) await running.ConfigureAwait(false);
    }

    public async Task<ProcessMetricSummary> StopAsync()
    {
        await StopSamplingAsync().ConfigureAwait(false);
        double? selfCpuDelta = _selfCpuEndMs - _selfCpuStartMs;
        bool selfCpuAvailable = selfCpuDelta is >= 0;
        double? monitorSelfCpu = selfCpuAvailable ? selfCpuDelta : null;

        lock (_lock)
        {
            double duration = _samples.Count > 1
                ? (_samples[^1].ElapsedMs - _samples[0].ElapsedMs) / 1000.0
                : 0;

            var summary = ProcessMetricSummary.Aggregate(_samples, duration, monitorSelfCpu);
            long stopRequest = Volatile.Read(ref _stopRequestedTicks);
            long sampleOrigin = Volatile.Read(ref _sampleOriginTicks);
            double? requestedStopMs = stopRequest > 0 && sampleOrigin > 0
                ? Stopwatch.GetElapsedTime(sampleOrigin, stopRequest).TotalMilliseconds
                : null;
            summary.SamplingQuality = SamplingQuality.Calculate(_samples, _sampleIntervalMs, requestedStopMs);
            summary.HostBusyPercent = _hostBusy;
            summary.CounterReference = _crossCheck;
            if (_jobCpuStartMs.HasValue && _jobCpuEndMs.HasValue && _jobCpuEndMs.Value >= _jobCpuStartMs.Value)
            {
                summary.JobTotalCpuTimeMs = _jobCpuEndMs.Value - _jobCpuStartMs.Value;
                summary.JobTotalProcesses = _jobTotalProcesses;
            }
            if (_audioDgStart is { } dg0 && _audioDgEnd is { } dg1 && dg0.Pid == dg1.Pid && dg1.CpuMs >= dg0.CpuMs && duration > 0)
            {
                double dgDelta = dg1.CpuMs - dg0.CpuMs;
                summary.SharedAudioEngineCpuMs = dgDelta;
                summary.SharedAudioEngineCpuPercentMachine = dgDelta / (duration * 1000.0) * 100.0 / Environment.ProcessorCount;
                summary.SharedAudioEnginePrivateWorkingSetBytes = dg1.PwsBytes;
            }
            if (_crossCheck?.CounterReversal == true)
            {
                summary.SamplingQuality.SuitableForComparison = false;
                summary.SamplingQuality.Warnings.Add("Independent system snapshot contradicts the cumulative counters.");
            }
            if (_crossCheck == null) summary.SamplingQuality.Warnings.Add("Independent system counter snapshot unavailable.");
            if (_hostBusy >= 30) summary.SamplingQuality.Warnings.Add("Whole-host CPU >=30% in this window, including the target and workload.");
            if (!_sampleSockets)
                summary.NetworkIoNotes = "Socket sampling disabled for this scenario (enable sampleSockets: true for per-PID TCP/UDP counts via iphlpapi).";
            summary.StartupLatencyMs = StartupInputIdleMs;
            summary.ResponseLatencyMs = ResponseLatencyMs;
            summary.ProcessExitedDuringMeasurement = _exitedDuringMeasurement;
            summary.MeasurementError = _measurementError ?? summary.MeasurementError
                ?? (_exitedDuringMeasurement ? "Target exited during measurement."
                    : !summary.MeasurementValid ? "Insufficient process samples or observation time." : null);
            if (!selfCpuAvailable)
                summary.MonitorCpuNotes = "Unmeasured: BenchmarkLab process CPU endpoint unavailable.";
            summary.MeasurementValid = summary.MeasurementValid && _measurementError == null && !_exitedDuringMeasurement;
            if (!summary.MeasurementValid)
            {
                summary.SamplingQuality.SuitableForComparison = false;
                if (!string.IsNullOrWhiteSpace(summary.MeasurementError))
                    summary.SamplingQuality.Warnings.Add(summary.MeasurementError);
            }
            return summary;
        }
    }

    private static bool HasProcessExitedFast(IntPtr hProcess) =>
        NativeMethods.WaitForSingleObject(hProcess, 0) switch
        {
            NativeMethods.WAIT_OBJECT_0 => true,
            NativeMethods.WAIT_TIMEOUT => false,
            _ => throw new Win32Exception(Marshal.GetLastWin32Error(), "Process liveness check failed.")
        };

    private async Task MonitorAndCaptureSelfCpuAsync(CancellationToken token)
    {
        try { await MonitoringLoopAsync(token).ConfigureAwait(false); }
        finally
        {
            // Record once at the actual end, before summary work or delayed StopAsync callers.
            _selfCpuEndMs = GetCurrentProcessCpuMs();
            if (_jobObject != null && _jobObject.TryReadAccounting(out double jCpuEnd, out uint jProcs, out _))
            {
                _jobCpuEndMs = jCpuEnd;
                _jobTotalProcesses = jProcs;
            }
            _audioDgEnd = TrySampleAudioDg();
            _hostBusy = _hostStart?.BusyUntil(HostTimes.Read());
            if (!_exitedDuringMeasurement && _samples.Count > 0 && _createdFileTime > 0)
                _crossCheck = CounterCheck.Read(_processId, _createdFileTime, _samples[^1], _sampleOriginTicks);
        }
    }

    private async Task MonitoringLoopAsync(CancellationToken token)
    {
        IntPtr hProcess = _processHandle;
        if (hProcess == IntPtr.Zero)
        {
            try { hProcess = _processHandle = _process.Handle; }
            catch (Exception error) { _measurementError = error.Message; return; }
        }

        long loopStart = Stopwatch.GetTimestamp();
        Volatile.Write(ref _sampleOriginTicks, loopStart);
        bool hasPrevSample = false;
        double prevCpuTime = 0;
        double prevWallMs = 0;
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
        int processorCount,
        bool isFinalSample)
    {
        long readStarted = Stopwatch.GetTimestamp();

        // Capture GetProcessTimes and monotonic timestamp back-to-back to minimize wall/CPU skew.
        if (!NativeMethods.GetProcessTimes(hProcess, out _createdFileTime, out _, out long kernelTime, out long userTime))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CPU measurement failed.");
        long sampleTimestamp = Stopwatch.GetTimestamp();
        var sampleUtc = DateTime.UtcNow;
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
        // Tag ANY short interval (final stop endpoint OR post-stall catch-up) so 15.625 ms CPU quanta do not spike instant %.
        bool isShortTrailing = hasPrevSample && deltaWall < shortTrailingCutoffMs;

        // No instantaneous rate for the initial snapshot. Retain the actual tail
        // delta even for short intervals, which remain tagged for the distribution.
        double? cpuPercentPerCore = hasPrevSample && deltaWall > 0 && deltaCpu >= 0
            ? deltaCpu / deltaWall * 100.0 : null;
        double? cpuPercentMachine = cpuPercentPerCore / processorCount;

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

        int? ReadGui(uint kind)
        {
            uint value = NativeMethods.GetGuiResources(hProcess, kind);
            return value != 0 || Marshal.GetLastWin32Error() == 0 ? (int)value : null;
        }
        int? gdiObjects = ReadGui(NativeMethods.GR_GDIOBJECTS);
        int? userObjects = ReadGui(NativeMethods.GR_USEROBJECTS);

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
        if (_sampleSockets && (currentWallMs >= _nextSocketMs || isFinalSample))
        {
            var (t, u) = NativeMethods.CountProcessSockets(_processId, ref _socketBuf);
            tcpSockets = t;
            udpSockets = u;
            _nextSocketMs = currentWallMs + 1000;
        }


        var sample = new ProcessSample
        {
            TimestampUtc = sampleUtc,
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
        if (OnSample is { } callback)
        {
            var previous = _delivering;
            _delivering = this;
            try { callback(sample); } catch { }
            finally { _delivering = previous; }
        }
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

    internal static double? GetCurrentProcessCpuMs()
    {
        if (NativeMethods.GetProcessTimes((IntPtr)(-1), out _, out _, out long kernelTime, out long userTime))
            return (kernelTime + userTime) / 10000.0;
        return null;
    }

    private static (int Pid, double CpuMs, long? PwsBytes)? TrySampleAudioDg()
    {
        try
        {
            var procs = Process.GetProcessesByName("audiodg");
            try
            {
                if (procs.Length != 1) return null;
                int pid = procs[0].Id;
                IntPtr h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (h == IntPtr.Zero) return null;
                try
                {
                    if (!NativeMethods.GetProcessTimes(h, out _, out _, out long k, out long u)) return null;
                    long? pws = null;
                    if (NativeMethods.K32GetProcessMemoryInfo(h, out NativeMethods.PROCESS_MEMORY_COUNTERS_EX2 mem2, SizeOfMemEx2))
                        pws = (long)mem2.PrivateWorkingSetSize.ToUInt64();
                    return (pid, (k + u) / 10000.0, pws);
                }
                finally { NativeMethods.CloseHandle(h); }
            }
            finally { foreach (var p in procs) p.Dispose(); }
        }
        catch { return null; }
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
        catch { return false; }
    }

    public void Dispose()
    {
        RejectCallbackReentry();
        lock (_lifecycle)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        }

        try
        {
            if (_cts != null)
            {
                try { _cts.Cancel(); } catch { }
                try { _monitorTask?.GetAwaiter().GetResult(); } catch { }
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
