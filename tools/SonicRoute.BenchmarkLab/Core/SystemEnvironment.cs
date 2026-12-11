using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SonicRoute.BenchmarkLab.Core;

public sealed class SystemEnvironmentInfo
{
    // Missing fields in historical JSON must remain unknown, not become this host.
    public string MachineName { get; set; } = "";
    public string OperatingSystem { get; set; } = "";
    public string OsVersion { get; set; } = "";
    public int OsBuild { get; set; }
    public string OsArchitecture { get; set; } = "";
    public string ProcessArchitecture { get; set; } = "";
    public string DotNetRuntime { get; set; } = "";
    public int LogicalProcessorCount { get; set; }
    public string CpuModel { get; set; } = "";
    public long TotalPhysicalMemoryMb { get; set; }
    public string? PowerSource { get; set; }
    public string? TargetEdition { get; set; }
    public string? AudioDeviceSha256 { get; set; }
    public bool? AudioDevicesUnchanged { get; set; }

    internal void BindDevices(CapabilityReport? capabilities, MeasurementProtocol protocol)
    {
        TargetEdition = capabilities?.Target?.Edition;
        if (capabilities != null && protocol.Scenarios.Keys.Any(IsAudioScenario))
            AudioDeviceSha256 = Fingerprint(capabilities.AudioEndpoints);
    }

    internal static bool IsAudioScenario(string id) => id.StartsWith("audio_", StringComparison.Ordinal)
        || id is "volume_routing_latency" or "high_load_scale_stress";

    internal void VerifyDevices()
    {
        if (AudioDeviceSha256 == null) return;
        try { AudioDevicesUnchanged = AudioDeviceSha256 == Fingerprint(Helpers.WasapiAudioHarness.EnumerateEndpoints()); }
        catch { AudioDevicesUnchanged = false; }
    }

    private static string? Fingerprint(IEnumerable<Helpers.AudioEndpointDescriptor> endpoints)
    {
        var keys = endpoints.Where(e => e.Flow == "Render")
            .Select(e => $"{e.Id}|{e.IsDefaultMultimedia}|{e.IsDefaultCommunications}|{e.IsVirtualHint}")
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return keys.Length == 0 ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join("\n", keys))));
    }

    public ClockCheck? Calibration { get; set; }
    public HostLoadObservation? HostLoadBeforeRun { get; set; }
    public bool SupportsProcessLoopback => OsBuild >= 19041;
    public DateTime CapturedUtc { get; set; }

    public static SystemEnvironmentInfo CaptureCurrent() => new()
    {
        MachineName = System.Environment.MachineName,
        OperatingSystem = RuntimeInformation.OSDescription,
        OsVersion = System.Environment.OSVersion.Version.ToString(),
        OsBuild = System.Environment.OSVersion.Version.Build,
        OsArchitecture = RuntimeInformation.OSArchitecture.ToString(),
        ProcessArchitecture = RuntimeInformation.ProcessArchitecture.ToString(),
        DotNetRuntime = RuntimeInformation.FrameworkDescription,
        LogicalProcessorCount = System.Environment.ProcessorCount,
        CpuModel = GetCpuModelName(),
        TotalPhysicalMemoryMb = GetTotalMemoryMb(),
        PowerSource = GetPowerSource(),
        CapturedUtc = DateTime.UtcNow
    };

    public static async Task<SystemEnvironmentInfo> CapturePreflightAsync(CancellationToken token)
    {
        var info = CaptureCurrent();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var start = HostTimes.Read();
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            info.Calibration = await ClockCheck.MeasureAsync(token).ConfigureAwait(false);
            if (start.HasValue)
            {
                double? cpu = start.Value.BusyUntil(HostTimes.Read());
                if (cpu.HasValue)
                    info.HostLoadBeforeRun = new HostLoadObservation(
                        System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, cpu.Value);
            }
        }
        return info;
    }

    internal static double? CalculateCpuBusy(ulong idle0, ulong kernel0, ulong user0, ulong idle1, ulong kernel1, ulong user1)
    {
        if (idle1 < idle0 || kernel1 < kernel0 || user1 < user0) return null;
        double total = (double)(kernel1 - kernel0) + (user1 - user0);
        double idle = idle1 - idle0;
        return total > 0 && idle <= total ? 100.0 * (total - idle) / total : null;
    }

    private static string? GetPowerSource()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !GetSystemPowerStatus(out var status)) return null;
        return status.AcLineStatus switch { 0 => "Battery", 1 => "AC", _ => null };
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out PowerStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        public byte AcLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public uint BatteryLifeTime, BatteryFullLifeTime;
    }

    private static string GetCpuModelName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("ProcessorNameString") is string val && !string.IsNullOrWhiteSpace(val))
                return val.Trim();
        }
        catch { }
        return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "Unknown Windows CPU";
    }

    private static long GetTotalMemoryMb()
    {
        try
        {
            var status = new NativeMethods.MEMORYSTATUSEX
            {
                dwLength = (uint)Marshal.SizeOf<NativeMethods.MEMORYSTATUSEX>()
            };
            if (NativeMethods.GlobalMemoryStatusEx(ref status) && status.ullTotalPhys > 0)
                return (long)(status.ullTotalPhys / (1024UL * 1024UL));
        }
        catch { }

        return 0;
    }

    public bool HasKnownIdentity()
        => !string.IsNullOrWhiteSpace(MachineName) && !string.IsNullOrWhiteSpace(OsVersion)
            && OsBuild > 0 && !string.IsNullOrWhiteSpace(OsArchitecture) && !string.IsNullOrWhiteSpace(ProcessArchitecture)
            && LogicalProcessorCount > 0 && !string.IsNullOrWhiteSpace(CpuModel) && CpuModel != "Unknown Windows CPU"
            && TotalPhysicalMemoryMb > 0;

    public bool IsCompatibleWith(SystemEnvironmentInfo? other, out string reason)
    {
        if (other == null || !HasKnownIdentity() || !other.HasKnownIdentity())
        {
            reason = "Current or historical hardware/OS identity is incomplete.";
            return false;
        }
        if (!string.Equals(OsVersion, other.OsVersion, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(ProcessArchitecture, other.ProcessArchitecture, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(MachineName, other.MachineName, StringComparison.OrdinalIgnoreCase))
        {
            reason = "Machine, OS version or measurement-process architecture differs from the historical baseline.";
            return false;
        }
        if (TargetEdition != null && TargetEdition != other.TargetEdition ||
            AudioDeviceSha256 != null && (AudioDeviceSha256 != other.AudioDeviceSha256 || other.AudioDevicesUnchanged != true))
        {
            reason = "SonicRoute editions or render endpoint/default-device identities differ or were not verified.";
            return false;
        }
        if (LogicalProcessorCount != other.LogicalProcessorCount)
        {
            reason = $"CPU logical core mismatch: current={LogicalProcessorCount}, baseline={other.LogicalProcessorCount}. CPU % normalization will skew.";
            return false;
        }
        if (!string.Equals(OsArchitecture, other.OsArchitecture, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"OS architecture mismatch: current={OsArchitecture}, baseline={other.OsArchitecture}.";
            return false;
        }
        if (!string.Equals(CpuModel, other.CpuModel, StringComparison.OrdinalIgnoreCase))
        {
            reason = $"CPU model differs: current='{CpuModel}', baseline='{other.CpuModel}'. Absolute timings not directly comparable.";
            return false;
        }
        if (TotalPhysicalMemoryMb != other.TotalPhysicalMemoryMb
            || (!string.IsNullOrWhiteSpace(DotNetRuntime) && !string.IsNullOrWhiteSpace(other.DotNetRuntime)
                && !string.Equals(DotNetRuntime, other.DotNetRuntime, StringComparison.OrdinalIgnoreCase)))
        {
            reason = "Physical memory capacity or the measurement runtime differs.";
            return false;
        }
        if (PowerSource != null && other.PowerSource != null && PowerSource != other.PowerSource)
        {
            reason = "The current and historical runs use different AC/Battery conditions.";
            return false;
        }
        if (HostLoadBeforeRun is { } currentLoad && other.HostLoadBeforeRun is { } oldLoad
            && Math.Abs(currentLoad.BusyCpuPercent - oldLoad.BusyCpuPercent) >= 20
            && Math.Max(currentLoad.BusyCpuPercent, oldLoad.BusyCpuPercent) >= 30)
        {
            reason = "Short preflight CPU windows differ substantially; repeat under similar background load.";
            return false;
        }
        reason = "Recorded host conditions are compatible; short preflight does not establish no interference.";
        return true;
    }
}

public sealed record HostLoadObservation(double WindowMs, double BusyCpuPercent);
