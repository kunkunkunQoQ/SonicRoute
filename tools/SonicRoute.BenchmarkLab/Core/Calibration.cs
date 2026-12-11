using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SonicRoute.BenchmarkLab.Core;

internal sealed record SystemCounterSnapshot(long Created, long User, long Kernel, long WorkingSet, long Private,
    long PrivateWorkingSet, int Threads, int Handles, uint Faults, long Read, long Written, ulong Cycles);

// Differences, never offsets applied to the result. The reference is taken after the last
// measured read, outside both the target and the observer CPU windows.
public sealed record CounterCheck(double SeparationMs, double CpuDeltaMs, long WorkingSetDeltaBytes,
    long PrivateDeltaBytes, long? PrivateWorkingSetDeltaBytes, int ThreadsDelta, int HandlesDelta,
    long FaultsDelta, long ReadDeltaBytes, long WriteDeltaBytes, double? CyclesDelta)
{
    public string Reference => "NtQuerySystemInformation(SystemProcessInformation) minus last Win32 sample, same PID and creation FILETIME. Sequential reads include real intervening activity.";
    public bool CounterReversal => CpuDeltaMs < -0.0001 || ReadDeltaBytes < 0 || WriteDeltaBytes < 0 || FaultsDelta < 0;

    internal static CounterCheck? Read(int pid, long created, ProcessSample last, long origin)
    {
        IntPtr buffer = IntPtr.Zero;
        int size = 0;
        try
        {
            var r = NativeMethods.ReadSystemSnapshot(pid, ref buffer, ref size);
            if (r == null || r.Created != created || r.Threads <= 0 || r.Handles < 0 || r.Private < 0 || r.WorkingSet < 0) return null;
            return new(Stopwatch.GetElapsedTime(origin).TotalMilliseconds - last.ElapsedMs,
                (r.User + r.Kernel) / 10000d - last.TotalCpuTimeMs, r.WorkingSet - last.WorkingSetBytes,
                r.Private - last.PrivateBytes, r.PrivateWorkingSet - last.PrivateWorkingSetBytes,
                r.Threads - last.ThreadCount, r.Handles - last.HandleCount, (long)r.Faults - last.PageFaultCount,
                r.Read - (long)last.IoReadBytes, r.Written - (long)last.IoWriteBytes,
                last.CpuCycles.HasValue ? (double)r.Cycles - last.CpuCycles.Value : null);
        }
        finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); }
    }
}

public sealed record ClockCheck(long QpcFrequencyHz, double SmallestObservedStepUs, double QpcElapsedMs,
    double TickCountElapsedMs, double PreciseWallElapsedMs, double? NominalSystemIncrementMs,
    double[] DelayOvershootMs, double? ObserverCpuMs, long ObserverPrivateBytes)
{
    public double TickDisagreementMs => QpcElapsedMs - TickCountElapsedMs;
    public double WallDisagreementMs => QpcElapsedMs - PreciseWallElapsedMs;
    public string Scope => "Three 85 ms waits without a target. QPC vs coarse uptime and precise UTC. Scheduler overshoot and observer CPU are observations, not compensation or absolute accuracy.";
    public bool Consistent => QpcFrequencyHz > 0 && QpcElapsedMs > 0 && Math.Abs(TickDisagreementMs) <= 2 * (NominalSystemIncrementMs ?? 16) + 2
        && Math.Abs(WallDisagreementMs) <= 5;

    [DllImport("kernel32.dll")] private static extern void GetSystemTimePreciseAsFileTime(out long value);
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimeAdjustment(out uint adjustment, out uint increment, out bool disabled);
    internal static long FileTimeNow() { GetSystemTimePreciseAsFileTime(out long value); return value; }

    internal static async Task<ClockCheck> MeasureAsync(CancellationToken token)
    {
        long prev = Stopwatch.GetTimestamp(), min = long.MaxValue;
        for (int i = 0; i < 1024; i++)
        {
            long current = Stopwatch.GetTimestamp();
            if (current > prev) min = Math.Min(min, current - prev);
            prev = current;
        }
        double? increment = GetSystemTimeAdjustment(out _, out var step, out _) ? step / 10000d : null;
        using var self = Process.GetCurrentProcess();
        long memory = self.PrivateMemorySize64;
        var excess = new double[3];
        double? startCpu = ProcessMonitor.GetCurrentProcessCpuMs();
        long wall = FileTimeNow(), uptime = Environment.TickCount64, start = Stopwatch.GetTimestamp();
        for (int i = 0; i < excess.Length; i++)
        {
            long t = Stopwatch.GetTimestamp();
            await Task.Delay(85, token).ConfigureAwait(false);
            excess[i] = Stopwatch.GetElapsedTime(t).TotalMilliseconds - 85;
        }
        double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long ticks = Environment.TickCount64 - uptime;
        double utc = (FileTimeNow() - wall) / 10000d;
        return new(Stopwatch.Frequency, min * 1e6 / Stopwatch.Frequency, elapsed, ticks, utc, increment,
            excess, ProcessMonitor.GetCurrentProcessCpuMs() - startCpu, memory);
    }
}

internal readonly record struct HostTimes(ulong Idle, ulong Kernel, ulong User)
{
    public static HostTimes? Read() => SystemEnvironmentInfo.GetSystemTimes(out var idle, out var kernel, out var user)
        ? new(idle, kernel, user) : null;
    public double? BusyUntil(HostTimes? end) => end is { } b
        ? SystemEnvironmentInfo.CalculateCpuBusy(Idle, Kernel, User, b.Idle, b.Kernel, b.User) : null;
}

