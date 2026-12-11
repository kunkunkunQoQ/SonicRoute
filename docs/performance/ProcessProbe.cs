using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace SonicRoute.ReleasePerformance
{
    // Job accounting includes CPU used by helpers that exited between samples.
    // Written in C# 5 compatible syntax so Add-Type works on both Windows PowerShell 5.1 (.NET 4.8) and PowerShell 7+.
    public sealed class Job : SafeHandleZeroOrMinusOneIsInvalid
    {
        public Job() : base(true)
        {
            SetHandle(CreateJobObject(IntPtr.Zero, null));
            if (IsInvalid) throw Error();
            JobLimits limits = new JobLimits();
            limits.Basic = new BasicLimits { Flags = 0x2000 }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(this, 9, ref limits, Marshal.SizeOf(typeof(JobLimits))))
            {
                Win32Exception error = Error();
                Dispose();
                throw error;
            }
        }

        public Process Start(ProcessStartInfo start)
        {
            List<string> keys = new List<string>();
            foreach (string key in start.EnvironmentVariables.Keys)
            {
                keys.Add(key);
            }
            // Win32 CREATE_UNICODE_ENVIRONMENT requires case-insensitive sorted environment blocks.
            keys.Sort(StringComparer.OrdinalIgnoreCase);

            StringBuilder environment = new StringBuilder();
            for (int i = 0; i < keys.Count; i++)
            {
                string key = keys[i];
                string val = start.EnvironmentVariables[key];
                if (val == null) val = string.Empty;
                environment.Append(key).Append('=').Append(val).Append('\0');
            }
            environment.Append('\0');

            IntPtr block = Marshal.StringToHGlobalUni(environment.ToString());
            StartupInfo info = new StartupInfo();
            info.Size = Marshal.SizeOf(typeof(StartupInfo));
            string argsText = start.Arguments ?? string.Empty;
            StringBuilder command = new StringBuilder(
                string.IsNullOrEmpty(argsText)
                    ? "\"" + start.FileName + "\""
                    : "\"" + start.FileName + "\" " + argsText);
            try
            {
                const uint suspendedUnicode = 4 | 0x400; // CREATE_SUSPENDED | CREATE_UNICODE_ENVIRONMENT
                ProcessInformation child;
                if (!CreateProcess(start.FileName, command, IntPtr.Zero, IntPtr.Zero, false,
                    suspendedUnicode, block, start.WorkingDirectory, ref info, out child))
                    throw Error();
                try
                {
                    if (!AssignProcessToJobObject(this, child.Process)) throw Error();
                    Process process = Process.GetProcessById(child.Pid);
                    // Retain a handle so exit status survives the PID being removed from the process list.
                    IntPtr retained = process.Handle;
                    if (retained == IntPtr.Zero) throw Error();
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

        public void AssignExistingProcess(Process process)
        {
            if (process == null) throw new ArgumentNullException("process");
            if (!AssignProcessToJobObject(this, process.Handle)) throw Error();
        }

        public long[] Accounting()
        {
            JobAccounting info;
            if (!QueryAccounting(this, 1, out info, Marshal.SizeOf(typeof(JobAccounting)), IntPtr.Zero))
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
                        int count = Marshal.ReadInt32(data, 4);
                        int[] ids = new int[count];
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

        protected override bool ReleaseHandle()
        {
            return CloseHandle(handle);
        }

        internal static Win32Exception Error()
        {
            return new Win32Exception(Marshal.GetLastWin32Error());
        }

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
        public ulong? WorkingSetBytes { get; set; }
        public ulong? PeakWorkingSetBytes { get; set; }
        public uint? PageFaultCount { get; set; }
        public int? Threads { get; set; }
        public int? Handles { get; set; }
        public uint? GdiObjects { get; set; }
        public uint? UserObjects { get; set; }
        public ulong? IoReadBytes { get; set; }
        public ulong? IoWriteBytes { get; set; }
        public string Error { get; set; }
    }

    public static class Probe
    {
        public static Reading Sample(int pid)
        {
            Reading row = new Reading { Pid = pid };
            try
            {
                // Pin process handle first so PID reuse cannot corrupt handle-based queries.
                using (SafeProcessHandle handle = OpenProcess(0x1000, false, pid)) // PROCESS_QUERY_LIMITED_INFORMATION
                {
                    if (handle.IsInvalid) throw Job.Error();

                    long created, exited, kernel, user;
                    if (!GetProcessTimes(handle, out created, out exited, out kernel, out user)) throw Job.Error();
                    row.StartUtcTicks = DateTime.FromFileTimeUtc(created).Ticks;
                    row.Cpu100ns = kernel + user;

                    StringBuilder imageBuf = new StringBuilder(512);
                    int imageLen = imageBuf.Capacity;
                    if (QueryFullProcessImageName(handle, 0, imageBuf, ref imageLen) && imageLen > 0)
                    {
                        row.Name = Path.GetFileNameWithoutExtension(imageBuf.ToString(0, imageLen));
                    }

                    int handles;
                    if (GetProcessHandleCount(handle, out handles)) row.Handles = handles;

                    uint gdi = GetGuiResources(handle, 0);
                    uint userObjs = GetGuiResources(handle, 1);
                    if (gdi != 0 || Marshal.GetLastWin32Error() == 0) row.GdiObjects = gdi;
                    if (userObjs != 0 || Marshal.GetLastWin32Error() == 0) row.UserObjects = userObjs;

                    IoCounters io;
                    if (GetProcessIoCounters(handle, out io))
                    {
                        row.IoReadBytes = io.ReadTransferCount;
                        row.IoWriteBytes = io.WriteTransferCount;
                    }

                    MemoryCountersEx2 memory = new MemoryCountersEx2();
                    uint sizeEx2 = (uint)Marshal.SizeOf(typeof(MemoryCountersEx2));
                    memory.Size = sizeEx2;
                    if (K32GetProcessMemoryInfoEx2(handle, ref memory, sizeEx2))
                    {
                        row.PrivateWorkingSetBytes = memory.PrivateWs.ToUInt64();
                        row.PrivateBytes = memory.PrivateCommit.ToUInt64();
                        row.WorkingSetBytes = memory.Ws.ToUInt64();
                        row.PeakWorkingSetBytes = memory.PeakWs.ToUInt64();
                        row.PageFaultCount = memory.Faults;
                    }
                    else
                    {
                        int errEx2 = Marshal.GetLastWin32Error();
                        MemoryCountersEx fallback = new MemoryCountersEx();
                        uint sizeEx = (uint)Marshal.SizeOf(typeof(MemoryCountersEx));
                        fallback.Size = sizeEx;
                        if (K32GetProcessMemoryInfoEx(handle, ref fallback, sizeEx))
                        {
                            row.PrivateBytes = fallback.PrivateCommit.ToUInt64();
                            row.WorkingSetBytes = fallback.Ws.ToUInt64();
                            row.PeakWorkingSetBytes = fallback.PeakWs.ToUInt64();
                            row.PageFaultCount = fallback.Faults;
                        }
                        row.Error = "GetProcessMemoryInfo(EX2): " + errEx2;
                    }

                    try
                    {
                        using (Process process = Process.GetProcessById(pid))
                        {
                            if (string.IsNullOrEmpty(row.Name)) row.Name = process.ProcessName;
                            row.Threads = process.Threads.Count;
                        }
                    }
                    catch
                    {
                        // Leave Threads null if the process exited or denied thread snapshot access.
                    }
                }
            }
            catch (Exception error)
            {
                Win32Exception win32 = error as Win32Exception;
                if (win32 != null) row.Error = "Win32: " + win32.NativeErrorCode;
                else if (error is ArgumentException || error is InvalidOperationException) row.Error = error.GetType().Name;
                else throw;
            }
            return row;
        }

        public static bool HasNotificationArea()
        {
            return FindWindow("Shell_TrayWnd", null) != IntPtr.Zero;
        }

        public static long[] HostTimes()
        {
            long idle, kernel, user;
            if (!GetSystemTimes(out idle, out kernel, out user)) throw Job.Error();
            return new long[] { idle, kernel, user };
        }

        public static string[] VisibleViews(int pid)
        {
            List<string> titles = new List<string>();
            EnumWindows(delegate(IntPtr window, IntPtr unused)
            {
                int owner;
                GetWindowThreadProcessId(window, out owner);
                if (owner != pid || !IsWindowVisible(window) || IsIconic(window)) return true;
                StringBuilder kind = new StringBuilder(128);
                GetClassName(window, kind, kind.Capacity);
                if (kind.ToString() != "SonicRoute.NativeUi.LayeredWindow") return true;
                StringBuilder text = new StringBuilder(512);
                GetWindowText(window, text, text.Capacity);
                titles.Add(text.ToString());
                return true;
            }, IntPtr.Zero);
            titles.Sort(StringComparer.Ordinal);
            return titles.ToArray();
        }

        public static string VisibleView(int pid)
        {
            string[] views = VisibleViews(pid);
            if (views.Length == 0) return null;
            // Prefer QuickPanel or MainWindow over companion panels when multiple views are open so primary view checks are deterministic.
            for (int i = 0; i < views.Length; i++)
            {
                if (views[i].IndexOf(" v", StringComparison.Ordinal) >= 0) return views[i];
            }
            for (int i = 0; i < views.Length; i++)
            {
                if (views[i] != "设备面板" && views[i] != "Device panel") return views[i];
            }
            return views[0];
        }

        public static int CloseVisibleViews(int pid)
        {
            int posted = 0;
            const uint WM_CLOSE = 0x0010;
            EnumWindows(delegate(IntPtr window, IntPtr unused)
            {
                int owner;
                GetWindowThreadProcessId(window, out owner);
                if (owner != pid || !IsWindowVisible(window)) return true;
                StringBuilder kind = new StringBuilder(128);
                GetClassName(window, kind, kind.Capacity);
                if (kind.ToString() != "SonicRoute.NativeUi.LayeredWindow") return true;
                if (PostMessage(window, WM_CLOSE, IntPtr.Zero, IntPtr.Zero)) posted++;
                return true;
            }, IntPtr.Zero);
            return posted;
        }

        public static string Control(string identity, string edition, int pid, string request, int timeoutMs)
        {
            string name;
            using (WindowsIdentity user = WindowsIdentity.GetCurrent())
            using (Process process = Process.GetCurrentProcess())
            {
                name = string.Format("SonicRoute.NativeControl.{0}_{1}.{2}.{3}", identity, edition, process.SessionId, user.User.Value);
            }

            Stopwatch deadline = Stopwatch.StartNew();
            using (NamedPipeClientStream pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                pipe.Connect(timeoutMs);
                int server;
                if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out server) || server != pid)
                    throw new InvalidOperationException("The isolated pipe does not belong to the measured process.");

                byte[] payload = Encoding.UTF8.GetBytes(request);
                byte[] lengthPrefix = BitConverter.GetBytes(payload.Length);
                WriteExact(pipe, lengthPrefix, RemainingMs(deadline, timeoutMs));
                WriteExact(pipe, payload, RemainingMs(deadline, timeoutMs));

                byte[] prefix = new byte[4];
                ReadExact(pipe, prefix, RemainingMs(deadline, timeoutMs));
                int length = BitConverter.ToInt32(prefix, 0);
                if (length < 1 || length > 256 * 1024) throw new InvalidOperationException("Invalid product reply.");
                byte[] reply = new byte[length];
                ReadExact(pipe, reply, RemainingMs(deadline, timeoutMs));
                return Encoding.UTF8.GetString(reply);
            }
        }

        private static int RemainingMs(Stopwatch sw, int timeoutMs)
        {
            int rem = timeoutMs - (int)sw.ElapsedMilliseconds;
            if (rem <= 0) throw new TimeoutException("Control pipe operation timed out.");
            return rem;
        }

        private static void WriteExact(NamedPipeClientStream pipe, byte[] buffer, int timeoutMs)
        {
            IAsyncResult ar = pipe.BeginWrite(buffer, 0, buffer.Length, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                throw new TimeoutException("Control pipe write timed out.");
            pipe.EndWrite(ar);
        }

        private static void ReadExact(NamedPipeClientStream pipe, byte[] buffer, int timeoutMs)
        {
            int offset = 0;
            Stopwatch sw = Stopwatch.StartNew();
            while (offset < buffer.Length)
            {
                int rem = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (rem <= 0) throw new TimeoutException("Control pipe read timed out.");
                IAsyncResult ar = pipe.BeginRead(buffer, offset, buffer.Length - offset, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(rem))
                    throw new TimeoutException("Control pipe read timed out.");
                int read = pipe.EndRead(ar);
                if (read <= 0) throw new EndOfStreamException("Control pipe closed before reply completed.");
                offset += read;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryCountersEx2
        {
            public uint Size, Faults;
            public UIntPtr PeakWs, Ws, PeakPaged, Paged, PeakNonPaged, NonPaged, Commit, PeakCommit, PrivateCommit, PrivateWs;
            public ulong SharedCommit;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryCountersEx
        {
            public uint Size, Faults;
            public UIntPtr PeakWs, Ws, PeakPaged, Paged, PeakNonPaged, NonPaged, Commit, PeakCommit, PrivateCommit;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        private delegate bool EnumWindow(IntPtr window, IntPtr parameter);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string windowName);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindow callback, IntPtr parameter);
        [DllImport("user32.dll")] private static extern int GetWindowThreadProcessId(IntPtr window, out int pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder text, int length);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", SetLastError = true)] private static extern uint GetGuiResources(SafeProcessHandle process, uint uiFlags);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", SetLastError = true)] private static extern bool K32GetProcessMemoryInfoEx2(SafeProcessHandle handle, ref MemoryCountersEx2 data, uint size);
        [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", SetLastError = true)] private static extern bool K32GetProcessMemoryInfoEx(SafeProcessHandle handle, ref MemoryCountersEx data, uint size);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle handle, out long created, out long exited, out long kernel, out long user);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessHandleCount(SafeProcessHandle handle, out int handles);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessIoCounters(SafeProcessHandle handle, out IoCounters counters);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageName(SafeProcessHandle handle, int flags, StringBuilder exeName, ref int size);
        [DllImport("kernel32.dll")] private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
    }
}
