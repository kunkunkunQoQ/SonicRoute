using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SonicRoute.ReleasePerformance
{
    // Job accounting includes CPU used by helpers that exited between samples.
    public sealed class Job : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Job() : base(true)
        {
            SetHandle(CreateJobObject(IntPtr.Zero, null));
            if (IsInvalid) throw Error();
            var limits = new JobLimits { Basic = new BasicLimits { Flags = 0x2000 } }; // KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(this, 9, ref limits, Marshal.SizeOf<JobLimits>()))
            {
                var error = Error();
                Dispose();
                throw error;
            }
        }

        public Process Start(ProcessStartInfo start)
        {
            var environment = new StringBuilder();
            foreach (var key in start.Environment.Keys)
                environment.Append(key).Append('=').Append(start.Environment[key]).Append('\0');
            environment.Append('\0');
            IntPtr block = Marshal.StringToHGlobalUni(environment.ToString());
            var info = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
            var command = new StringBuilder("\"" + start.FileName + "\" " + start.Arguments);
            try
            {
                const uint suspendedUnicode = 4 | 0x400;
                if (!CreateProcess(start.FileName, command, IntPtr.Zero, IntPtr.Zero, false,
                    suspendedUnicode, block, start.WorkingDirectory, ref info, out var child))
                    throw Error();
                try
                {
                    if (!AssignProcessToJobObject(this, child.Process)) throw Error();
                    var process = Process.GetProcessById(child.Pid);
                    // Retain a handle so exit status survives the PID being removed from the process list.
                    _ = process.SafeHandle;
                    if (ResumeThread(child.Thread) != uint.MaxValue) return process;
                    process.Dispose();
                    throw Error();
                }
                catch
                {
                    TerminateProcess(child.Process, 1);
                    throw;
                }
                finally
                {
                    CloseHandle(child.Thread);
                    CloseHandle(child.Process);
                }
            }
            finally { Marshal.FreeHGlobal(block); }
        }

        public long[] Accounting()
        {
            if (!QueryAccounting(this, 1, out var info, Marshal.SizeOf<JobAccounting>(), IntPtr.Zero))
                throw Error();
            return new long[] { info.User + info.Kernel, info.Total, info.Active, info.Terminated };
        }

        public int[] ProcessIds()
        {
            for (int capacity = 8; capacity <= 4096; capacity *= 2)
            {
                int length = 8 + capacity * IntPtr.Size;
                IntPtr data = Marshal.AllocHGlobal(length);
                try
                {
                    if (QueryInformationJobObject(this, 3, data, length, IntPtr.Zero))
                    {
                        int[] ids = new int[Marshal.ReadInt32(data, 4)];
                        for (int i = 0; i < ids.Length; i++)
                            ids[i] = Marshal.ReadIntPtr(data, 8 + i * IntPtr.Size).ToInt32();
                        Array.Sort(ids);
                        return ids;
                    }
                    if (Marshal.GetLastWin32Error() != 234) throw Error();
                }
                finally { Marshal.FreeHGlobal(data); }
            }
            throw new InvalidOperationException("Job process list exceeded the sampling limit.");
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
        internal static Win32Exception Error() => new Win32Exception(Marshal.GetLastWin32Error());

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimits
        {
            public long ProcessTime, JobTime;
            public uint Flags;
            public UIntPtr MinWs, MaxWs;
            public uint ActiveLimit;
            public UIntPtr Affinity;
            public uint Priority, Scheduling;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobLimits
        {
            public BasicLimits Basic;
            public ulong Reads, Writes, OtherOps, ReadBytes, WrittenBytes, OtherBytes;
            public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobAccounting
        {
            public long User, Kernel, PeriodUser, PeriodKernel;
            public uint Faults, Total, Active, Terminated;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            public int Size;
            public IntPtr Reserved, Desktop, Title;
            public int X, Y, Width, Height, CharsX, CharsY, Fill, Flags;
            public short Show, ReservedSize;
            public IntPtr ReservedBytes, Input, Output, Error;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr Process, Thread;
            public int Pid, ThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(Job job, int kind, ref JobLimits limits, int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(Job job, int kind, IntPtr data, int size, IntPtr returned);
        [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
        private static extern bool QueryAccounting(Job job, int kind, out JobAccounting data, int size, IntPtr returned);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(Job job, IntPtr process);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcess(string file, StringBuilder command, IntPtr processAttributes,
            IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory,
            ref StartupInfo startup, out ProcessInformation process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll")]
        private static extern bool TerminateProcess(IntPtr process, uint exit);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
    }

    public sealed class Reading
    {
        public int Pid { get; set; }
        public string Name { get; set; }
        public long? StartUtcTicks { get; set; }
        public long? Cpu100ns { get; set; }
        public ulong? PrivateWorkingSetBytes { get; set; }
        public ulong? PrivateBytes { get; set; }
        public int? Threads { get; set; }
        public int? Handles { get; set; }
        public string Error { get; set; }
    }

    public static class Probe
    {
        public static Reading Sample(int pid)
        {
            var row = new Reading { Pid = pid };
            try
            {
                using var process = Process.GetProcessById(pid);
                row.Name = process.ProcessName;
                row.Threads = process.Threads.Count;
                using var handle = OpenProcess(0x1000, false, pid); // QUERY_LIMITED_INFORMATION
                if (handle.IsInvalid) throw Job.Error();
                if (!GetProcessTimes(handle, out long created, out _, out long kernel, out long user)) throw Job.Error();
                row.StartUtcTicks = DateTime.FromFileTimeUtc(created).Ticks;
                row.Cpu100ns = kernel + user;
                if (GetProcessHandleCount(handle, out int handles)) row.Handles = handles;
                uint size = (uint)Marshal.SizeOf<MemoryCounters>();
                if (K32GetProcessMemoryInfo(handle, out var memory, size))
                {
                    row.PrivateWorkingSetBytes = memory.PrivateWs.ToUInt64();
                    row.PrivateBytes = memory.PrivateCommit.ToUInt64();
                }
                else row.Error = "GetProcessMemoryInfo(EX2): " + Marshal.GetLastWin32Error();
            }
            catch (Exception error) when (error is ArgumentException || error is InvalidOperationException || error is Win32Exception)
            {
                row.Error = error is Win32Exception win32 ? "Win32: " + win32.NativeErrorCode : error.GetType().Name;
            }
            return row;
        }

        public static string VisibleView(int pid)
        {
            string title = null;
            EnumWindows((window, unused) =>
            {
                GetWindowThreadProcessId(window, out int owner);
                if (owner != pid || !IsWindowVisible(window) || IsIconic(window)) return true;
                var kind = new StringBuilder(128);
                GetClassName(window, kind, kind.Capacity);
                if (kind.ToString() != "SonicRoute.NativeUi.LayeredWindow") return true;
                var text = new StringBuilder(512);
                GetWindowText(window, text, text.Capacity);
                title = text.ToString();
                return false;
            }, IntPtr.Zero);
            return title;
        }

        public static string Control(string identity, string edition, int pid, string request, int timeoutMs)
        {
            using var user = WindowsIdentity.GetCurrent();
            using var process = Process.GetCurrentProcess();
            string name = $"SonicRoute.NativeControl.{identity}_{edition}.{process.SessionId}.{user.User.Value}";
            using var timer = new CancellationTokenSource(timeoutMs);
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            pipe.ConnectAsync(timer.Token).GetAwaiter().GetResult();
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int server) || server != pid)
                throw new InvalidOperationException("The isolated pipe does not belong to the measured process.");
            byte[] payload = Encoding.UTF8.GetBytes(request);
            pipe.WriteAsync(BitConverter.GetBytes(payload.Length), timer.Token).AsTask().GetAwaiter().GetResult();
            pipe.WriteAsync(payload, timer.Token).AsTask().GetAwaiter().GetResult();
            byte[] prefix = new byte[4];
            pipe.ReadExactlyAsync(prefix, timer.Token).AsTask().GetAwaiter().GetResult();
            int length = BitConverter.ToInt32(prefix);
            if (length < 1 || length > 256 * 1024) throw new InvalidOperationException("Invalid product reply.");
            byte[] reply = new byte[length];
            pipe.ReadExactlyAsync(reply, timer.Token).AsTask().GetAwaiter().GetResult();
            return Encoding.UTF8.GetString(reply);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryCounters
        {
            public uint Size, Faults;
            public UIntPtr PeakWs, Ws, PeakPaged, Paged, PeakNonPaged, NonPaged, Commit, PeakCommit, PrivateCommit, PrivateWs;
            public ulong SharedCommit;
        }

        private delegate bool EnumWindow(IntPtr window, IntPtr parameter);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, IntPtr parameter);
        [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr window, out int pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder text, int length);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool K32GetProcessMemoryInfo(SafeProcessHandle handle, out MemoryCounters data, uint size);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessHandleCount(SafeProcessHandle handle, out int handles);
        [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
    }
}
