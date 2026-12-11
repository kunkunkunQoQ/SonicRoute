using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SonicRoute.BenchmarkLab.Core;

internal static class NativeMethods
{
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetProcessTimes(
        IntPtr hProcess,
        out long lpCreationTime,
        out long lpExitTime,
        out long lpKernelTime,
        out long lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool QueryProcessCycleTime(
        IntPtr processHandle,
        out ulong cycleTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern uint WaitForSingleObject(
        IntPtr hHandle,
        uint dwMilliseconds);

    internal const uint WAIT_OBJECT_0 = 0x00000000;
    internal const uint WAIT_TIMEOUT = 0x00000102;
    internal const uint WAIT_FAILED = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    internal struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROCESS_MEMORY_COUNTERS_EX2
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
        public UIntPtr PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PROCESS_MEMORY_COUNTERS_EX
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool K32GetProcessMemoryInfo(
        IntPtr hProcess,
        out PROCESS_MEMORY_COUNTERS_EX counters,
        uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool K32GetProcessMemoryInfo(
        IntPtr hProcess,
        out PROCESS_MEMORY_COUNTERS_EX2 counters,
        uint size);

    [StructLayout(LayoutKind.Sequential)]
    internal struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetProcessIoCounters(
        IntPtr hProcess,
        out IO_COUNTERS lpIoCounters);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetProcessHandleCount(
        IntPtr hProcess,
        out uint pdwHandleCount);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);
    internal const uint GR_GDIOBJECTS = 0;
    internal const uint GR_USEROBJECTS = 1;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool SetInformationJobObject(
        SafeHandle hJob,
        int JobObjectInfoClass,
        IntPtr lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool AssignProcessToJobObject(SafeHandle hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern uint WaitForInputIdle(IntPtr hProcess, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    // Low-overhead thread counting (O(target threads) via NtGetNextThread, fallback to NtQuerySystemInformation)
    private const int SystemProcessInformation = 5;
    private const int STATUS_SUCCESS = 0;
    private const int STATUS_NO_MORE_ENTRIES = unchecked((int)0x8000001A);
    private const int STATUS_INFO_LENGTH_MISMATCH = unchecked((int)0xC0000004);
    private const uint THREAD_QUERY_LIMITED_INFORMATION = 0x0800;
    private const int MaxEnumeratedThreads = 8192;

    [DllImport("ntdll.dll")]
    internal static extern int NtGetNextThread(
        IntPtr processHandle,
        IntPtr threadHandle,
        uint desiredAccess,
        uint handleAttributes,
        uint flags,
        out IntPtr newThreadHandle);

    [DllImport("ntdll.dll")]
    internal static extern int NtQuerySystemInformation(
        int systemInformationClass,
        IntPtr systemInformation,
        uint systemInformationLength,
        out uint returnLength);

    public static int? GetProcessThreadCountFast(
        IntPtr processHandle,
        int pid,
        ref IntPtr reusableSysInfoBuf,
        ref int reusableSysInfoBufSize)
    {
        if (processHandle != IntPtr.Zero)
        {
            IntPtr current = IntPtr.Zero;
            int count = 0;
            bool succeeded = false;
            try
            {
                while (count < MaxEnumeratedThreads)
                {
                    int status = NtGetNextThread(
                        processHandle,
                        current,
                        THREAD_QUERY_LIMITED_INFORMATION,
                        0,
                        0,
                        out IntPtr next);

                    if (status == STATUS_SUCCESS)
                    {
                        if (current != IntPtr.Zero) CloseHandle(current);
                        current = next;
                        count++;
                    }
                    else if (status == STATUS_NO_MORE_ENTRIES)
                    {
                        succeeded = true;
                        break;
                    }
                    else
                    {
                        break;
                    }
                }

                // A truncated enumeration is not a thread count. Fall back to the system table.
            }
            catch
            {
                succeeded = false;
            }
            finally
            {
                if (current != IntPtr.Zero) CloseHandle(current);
            }

            if (succeeded && count > 0)
                return count;
        }

        return ReadSystemSnapshot(pid, ref reusableSysInfoBuf, ref reusableSysInfoBufSize)?.Threads;
    }

    // Retain a bounded size hint only. A short initial buffer causes another full system scan.
    private static int _snapshotBytes = 1024 * 1024;
    internal static SystemCounterSnapshot? ReadSystemSnapshot(int pid, ref IntPtr reusableSysInfoBuf, ref int reusableSysInfoBufSize)
    {
        if (IntPtr.Size != 8) return null;
        // Independent reference and thread enumeration fallback: NtQuerySystemInformation(SystemProcessInformation) reusing caller's unmanaged buffer.
        // x64 SYSTEM_PROCESS_INFORMATION layout:
        //   0x00 (0):  NextEntryOffset (4)
        //   0x04 (4):  NumberOfThreads (4)
        //   0x08 (8):  WorkingSetPrivateSize (8)
        //   0x10 (16): HardFaultCount (4), 0x14 (20): NumberOfThreadsHighWatermark (4)
        //   0x18 (24): CycleTime (8)
        //   0x20 (32): CreateTime (8)
        //   0x28 (40): UserTime (8)
        //   0x30 (48): KernelTime (8)
        //   0x38 (56): ImageName UNICODE_STRING (16: Length 2, MaxLength 2, pad 4, Buffer 8)
        //   0x48 (72): BasePriority (4), 0x4C (76): pad (4)
        //   0x50 (80): UniqueProcessId (8)
        int initialSize = Volatile.Read(ref _snapshotBytes);
        const int maxBufferSize = 64 * 1024 * 1024;

        try
        {
            if (reusableSysInfoBuf == IntPtr.Zero || reusableSysInfoBufSize < initialSize)
            {
                if (reusableSysInfoBuf != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(reusableSysInfoBuf);
                    reusableSysInfoBuf = IntPtr.Zero;
                    reusableSysInfoBufSize = 0;
                }
                reusableSysInfoBuf = Marshal.AllocHGlobal(initialSize);
                reusableSysInfoBufSize = initialSize;
            }

            uint returnLength = 0;
            int sysStatus = STATUS_INFO_LENGTH_MISMATCH;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                sysStatus = NtQuerySystemInformation(
                    SystemProcessInformation,
                    reusableSysInfoBuf,
                    (uint)reusableSysInfoBufSize,
                    out returnLength);

                if (sysStatus == STATUS_SUCCESS)
                    break;
                if (sysStatus != STATUS_INFO_LENGTH_MISMATCH)
                    return null;

                long needed = Math.Max((long)reusableSysInfoBufSize * 2L, (long)returnLength + 65536L);
                if (needed > maxBufferSize)
                    return null;

                int nextSize = (int)needed;
                Marshal.FreeHGlobal(reusableSysInfoBuf);
                reusableSysInfoBuf = IntPtr.Zero;
                reusableSysInfoBufSize = 0;
                reusableSysInfoBuf = Marshal.AllocHGlobal(nextSize);
                reusableSysInfoBufSize = nextSize;
            }

            if (sysStatus != STATUS_SUCCESS || returnLength == 0 || returnLength > reusableSysInfoBufSize)
                return null;
            Volatile.Write(ref _snapshotBytes, Math.Clamp((int)returnLength + 128 * 1024, 256 * 1024, 8 * 1024 * 1024));

            unsafe
            {
                byte* basePtr = (byte*)reusableSysInfoBuf.ToPointer();
                int validBytes = (int)returnLength;
                const int pidOffset = 80, minEntrySize = 256;
                int offset = 0;
                IntPtr targetPid = (IntPtr)pid;

                while (offset >= 0 && offset <= validBytes - minEntrySize)
                {
                    IntPtr entryPid = *(IntPtr*)(basePtr + offset + pidOffset);
                    if (entryPid == targetPid)
                    {
                        // Native x64 SYSTEM_PROCESS_INFORMATION, through OtherTransferCount.
                        byte* p = basePtr + offset;
                        uint extent = *(uint*)p;
                        if (extent != 0 && extent < minEntrySize) return null;
                        return new SystemCounterSnapshot(*(long*)(p + 32), *(long*)(p + 40), *(long*)(p + 48),
                            *(long*)(p + 144), *(long*)(p + 200), *(long*)(p + 8),
                            *(int*)(p + 4), *(int*)(p + 96), *(uint*)(p + 128),
                            *(long*)(p + 232), *(long*)(p + 240), *(ulong*)(p + 24));
                    }

                    uint nextEntryOffset = *(uint*)(basePtr + offset);
                    if (nextEntryOffset == 0 || nextEntryOffset > (uint)(validBytes - offset))
                        break;
                    offset += (int)nextEntryOffset;
                }
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    // TCP/UDP table per-PID active socket counting (IPv4 + IPv6, zero per-tick allocations with reused scratch buffer)
    internal const int AF_INET = 2;
    internal const int AF_INET6 = 23;
    internal const int TCP_TABLE_OWNER_PID_ALL = 5;
    internal const int UDP_TABLE_OWNER_PID = 1;
    private const uint NO_ERROR = 0;
    private const uint ERROR_FILE_NOT_FOUND = 2;
    private const uint ERROR_NOT_SUPPORTED = 50;
    private const uint ERROR_INVALID_PARAMETER = 87;
    private const uint ERROR_INSUFFICIENT_BUFFER = 122;
    private const uint ERROR_NO_DATA = 232;
    private const uint WSAEAFNOSUPPORT = 10047;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    internal static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int dwOutBufLen,
        bool sort,
        int ipVersion,
        int tblClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    internal static extern uint GetExtendedUdpTable(
        IntPtr pUdpTable,
        ref int dwOutBufLen,
        bool sort,
        int ipVersion,
        int tblClass,
        uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    internal struct MIB_TCPROW_OWNER_PID
    {
        public uint state;
        public uint localAddr;
        public uint localPort;
        public uint remoteAddr;
        public uint remotePort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct MIB_TCP6ROW_OWNER_PID
    {
        public fixed byte localAddr[16];
        public uint localScopeId;
        public uint localPort;
        public fixed byte remoteAddr[16];
        public uint remoteScopeId;
        public uint remotePort;
        public uint state;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MIB_UDPROW_OWNER_PID
    {
        public uint localAddr;
        public uint localPort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct MIB_UDP6ROW_OWNER_PID
    {
        public fixed byte localAddr[16];
        public uint localScopeId;
        public uint localPort;
        public uint owningPid;
    }

    internal static (int TcpSockets, int UdpSockets) CountProcessSockets(int pid)
    {
        byte[]? scratch = null;
        var (tcp, udp) = CountProcessSockets(pid, ref scratch);
        return (tcp ?? 0, udp ?? 0);
    }

    internal static (int? TcpCount, int? UdpCount) CountProcessSockets(int pid, ref byte[]? buffer)
    {
        uint targetPid = unchecked((uint)pid);

        int? tcp4 = CountProtocolSockets(isTcp: true, AF_INET, targetPid, ref buffer, out bool tcp4Unsupported);
        int? tcp6 = CountProtocolSockets(isTcp: true, AF_INET6, targetPid, ref buffer, out bool tcp6Unsupported);
        int? tcpTotal = CombineDualStackCounts(tcp4, tcp4Unsupported, tcp6, tcp6Unsupported);

        int? udp4 = CountProtocolSockets(isTcp: false, AF_INET, targetPid, ref buffer, out bool udp4Unsupported);
        int? udp6 = CountProtocolSockets(isTcp: false, AF_INET6, targetPid, ref buffer, out bool udp6Unsupported);
        int? udpTotal = CombineDualStackCounts(udp4, udp4Unsupported, udp6, udp6Unsupported);

        return (tcpTotal, udpTotal);
    }

    private static int? CombineDualStackCounts(int? v4, bool v4Unsupported, int? v6, bool v6Unsupported)
    {
        if (v4.HasValue && v6.HasValue) return v4.Value + v6.Value;
        if (v4.HasValue && v6Unsupported) return v4.Value;
        if (v6.HasValue && v4Unsupported) return v6.Value;
        return null;
    }

    private static unsafe int? CountProtocolSockets(bool isTcp, int addressFamily, uint targetPid, ref byte[]? buffer, out bool unsupported)
    {
        unsupported = false;
        const int maxBufferBytes = 32 * 1024 * 1024;
        const int defaultBufferBytes = 32 * 1024;

        try
        {
            if (buffer == null || buffer.Length < defaultBufferBytes)
                buffer = new byte[defaultBufferBytes];

            for (int attempt = 0; attempt < 5; attempt++)
            {
                int len = buffer.Length;
                uint status;
                fixed (byte* ptr = buffer)
                {
                    status = isTcp
                        ? GetExtendedTcpTable((IntPtr)ptr, ref len, false, addressFamily, TCP_TABLE_OWNER_PID_ALL, 0)
                        : GetExtendedUdpTable((IntPtr)ptr, ref len, false, addressFamily, UDP_TABLE_OWNER_PID, 0);

                    if (status == NO_ERROR)
                    {
                        if (len < 4) return null;
                        int validBytes = len > 0 ? Math.Min(len, buffer.Length) : buffer.Length;
                        uint rowCount = *(uint*)ptr;
                        int matched = 0;

                        if (isTcp && addressFamily == AF_INET)
                        {
                            int rowSize = sizeof(MIB_TCPROW_OWNER_PID);
                            uint maxRows = (uint)Math.Max(0, (validBytes - 4) / rowSize);
                            if (rowCount > maxRows) return null;
                            uint n = rowCount;
                            MIB_TCPROW_OWNER_PID* rows = (MIB_TCPROW_OWNER_PID*)(ptr + 4);
                            for (uint i = 0; i < n; i++)
                                if (rows[i].owningPid == targetPid) matched++;
                        }
                        else if (isTcp && addressFamily == AF_INET6)
                        {
                            int rowSize = sizeof(MIB_TCP6ROW_OWNER_PID);
                            uint maxRows = (uint)Math.Max(0, (validBytes - 4) / rowSize);
                            if (rowCount > maxRows) return null;
                            uint n = rowCount;
                            MIB_TCP6ROW_OWNER_PID* rows = (MIB_TCP6ROW_OWNER_PID*)(ptr + 4);
                            for (uint i = 0; i < n; i++)
                                if (rows[i].owningPid == targetPid) matched++;
                        }
                        else if (!isTcp && addressFamily == AF_INET)
                        {
                            int rowSize = sizeof(MIB_UDPROW_OWNER_PID);
                            uint maxRows = (uint)Math.Max(0, (validBytes - 4) / rowSize);
                            if (rowCount > maxRows) return null;
                            uint n = rowCount;
                            MIB_UDPROW_OWNER_PID* rows = (MIB_UDPROW_OWNER_PID*)(ptr + 4);
                            for (uint i = 0; i < n; i++)
                                if (rows[i].owningPid == targetPid) matched++;
                        }
                        else
                        {
                            int rowSize = sizeof(MIB_UDP6ROW_OWNER_PID);
                            uint maxRows = (uint)Math.Max(0, (validBytes - 4) / rowSize);
                            if (rowCount > maxRows) return null;
                            uint n = rowCount;
                            MIB_UDP6ROW_OWNER_PID* rows = (MIB_UDP6ROW_OWNER_PID*)(ptr + 4);
                            for (uint i = 0; i < n; i++)
                                if (rows[i].owningPid == targetPid) matched++;
                        }

                        return matched;
                    }
                }

                if (status == ERROR_INSUFFICIENT_BUFFER)
                {
                    long nextLen = Math.Max((long)len + 4096L, (long)buffer.Length * 2L);
                    if (nextLen <= 0 || nextLen > maxBufferBytes)
                        return null;
                    buffer = new byte[(int)nextLen];
                    continue;
                }

                if (status == ERROR_NO_DATA)
                    return 0;

                if (status == ERROR_NOT_SUPPORTED || status == ERROR_INVALID_PARAMETER
                    || status == ERROR_FILE_NOT_FOUND || status == WSAEAFNOSUPPORT)
                {
                    unsupported = true;
                    return null;
                }

                return null;
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    // Job Object Limits (x64 layout verified: BasicLimitInformation = 64B, IO_COUNTERS = 48B, 4x UIntPtr = 32B => 144B total)
    internal const int JobObjectBasicAccountingInformation = 1;
    internal const int JobObjectExtendedLimitInformation = 9;
    internal const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    internal const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool QueryInformationJobObject(
        SafeHandle hJob,
        int JobObjectInfoClass,
        out JOBOBJECT_BASIC_ACCOUNTING_INFORMATION lpJobObjectInfo,
        uint cbJobObjectInfoLength,
        out uint lpReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("avrt.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    internal static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    internal static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);

    [DllImport("winmm.dll")]
    internal static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    internal static extern uint timeEndPeriod(uint uPeriod);

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryLimit;
        public UIntPtr PeakJobMemoryLimit;
    }
}
