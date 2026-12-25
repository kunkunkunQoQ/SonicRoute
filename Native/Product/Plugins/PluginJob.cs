using System.Collections;
using System.IO.Pipes;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SonicRoute.Native.Product;

// PROC_THREAD_ATTRIBUTE_JOB_LIST assigns the job during CreateProcess, closing
// the parent-death window between a suspended launch and AssignProcessToJobObject.
internal sealed unsafe partial class PluginJob : IDisposable
{
    private readonly SafeFileHandle _job;
    private readonly SafeFileHandle _process;
    internal uint Pid { get; }

    private readonly AnonymousPipeServerStream? _errors;
    internal PluginJob(PluginLaunch launch, string pipe, string token, Action<string>? log = null)
    {
        _job = new(CreateJobObjectW(0, null), true);
        if (_job.IsInvalid) throw new Win32Exception();
        nuint bytes = 0;
        uint count = log == null ? 1u : 2u;
        InitializeProcThreadAttributeList(null, count, 0, &bytes);
        void* list = NativeMemory.Alloc(bytes);
        bool initialized = false;
        try
        {
            // JOBOBJECT_EXTENDED_LIMIT_INFORMATION on x64/arm64
            if (IntPtr.Size != 8) throw new PlatformNotSupportedException();
            byte* limits = stackalloc byte[144];
            new Span<byte>(limits, 144).Clear();
            *(uint*)(limits + 16) = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(_job, 9, limits, 144)) throw new Win32Exception();
            if (!InitializeProcThreadAttributeList(list, count, 0, &bytes)) throw new Win32Exception();
            initialized = true;
            nint job = _job.DangerousGetHandle();
            if (!UpdateProcThreadAttribute(list, 0, 0x2000D, &job, (nuint)sizeof(nint), null, null))
                throw new Win32Exception();

            var vars = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry pair in Environment.GetEnvironmentVariables())
                if (pair.Key is string key && pair.Value is string value && !key.StartsWith("SONICROUTE_", StringComparison.OrdinalIgnoreCase))
                    vars[key] = value;
            vars["SR_PLUGIN_PIPE"] = pipe;
            vars["SR_PLUGIN_TOKEN"] = token;
            string block = string.Join('\0', vars.Select(v => v.Key + "=" + v.Value)) + "\0\0";
            Startup startup = new() { Size = (uint)sizeof(Startup), Attributes = list };
            nint* handles = stackalloc nint[2];
            using var nul = log == null ? null : OpenNull();
            if (log != null)
            {
                _errors = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                startup.Flags = 0x100;
                startup.Input = startup.Output = handles[0] = nul!.DangerousGetHandle();
                startup.Error = handles[1] = _errors.ClientSafePipeHandle.DangerousGetHandle();
                if (!SetHandleInformation(handles[0], 1, 1) ||
                    !UpdateProcThreadAttribute(list, 0, 0x20002, handles, 2 * (nuint)sizeof(nint), null, null))
                    throw new Win32Exception();
            }
            Info info;
            fixed (char* file = launch.Executable, cwd = launch.Directory, environment = block,
                command = $"\"{launch.Executable}\"{launch.Arguments}\0".ToCharArray())
            {
                if (!CreateProcessW(file, command, 0, 0, log == null ? 0 : 1, 0x08080400, environment, cwd, &startup, &info))
                    throw new Win32Exception();
            }
            using var thread = new SafeFileHandle(info.Thread, true);
            _process = new(info.Process, true);
            Pid = info.Pid;
            if (_errors != null)
            {
                _errors.DisposeLocalCopyOfClientHandle();
                var stream = _errors;
                _ = Task.Run(() => PluginDiagnostics.ReadAsync(stream, log!, launch.FallbackAnsi));
            }
            GC.KeepAlive(_job);
        }
        catch { _job.Dispose(); _errors?.Dispose(); throw; }
        finally
        {
            if (initialized) DeleteProcThreadAttributeList(list);
            NativeMemory.Free(list);
        }
    }

    private static SafeFileHandle OpenNull()
    {
        fixed (char* name = "NUL") return new(CreateFileW(name, 0xc0000000, 3, 0, 3, 0, 0), true);
    }
    [LibraryImport("kernel32", SetLastError = true)]
    private static partial nint CreateFileW(char* file, uint access, uint share, nint sa, uint mode, uint attrs, nint template);

    internal bool Wait(int milliseconds) => WaitForSingleObject(_process, (uint)milliseconds) == 0;
    public void Dispose() { _job.Dispose(); _process.Dispose(); }

    [StructLayout(LayoutKind.Explicit, Size = 112)]
    private struct Startup
    {
        [FieldOffset(0)] internal uint Size;
        [FieldOffset(60)] internal uint Flags;
        [FieldOffset(80)] internal nint Input;
        [FieldOffset(88)] internal nint Output;
        [FieldOffset(96)] internal nint Error;
        [FieldOffset(104)] internal void* Attributes;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Info { internal nint Process, Thread; internal uint Pid, Tid; }

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetHandleInformation(nint handle, uint mask, uint flags);
    [LibraryImport("kernel32", SetLastError = true)]
    private static partial nint CreateJobObjectW(nint security, char* name);
    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeFileHandle job, int kind, void* data, uint size);
    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(void* list, uint count, uint flags, nuint* size);
    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(void* list, uint flags, nuint key, void* value, nuint size, void* old, nuint* returned);
    [LibraryImport("kernel32")]
    private static partial void DeleteProcThreadAttributeList(void* list);
    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessW(char* exe, char* cmd, nint process, nint thread, int inherit, uint flags,
        char* env, char* cwd, Startup* startup, Info* info);
    [LibraryImport("kernel32")]
    private static partial uint WaitForSingleObject(SafeFileHandle handle, uint timeout);
}
