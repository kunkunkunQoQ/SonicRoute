using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SonicRoute.BenchmarkLab.Core;

internal sealed class ProcessJobObject : IDisposable
{
    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle(IntPtr handle) : base(ownsHandle: true)
        {
            SetHandle(handle);
        }

        protected override bool ReleaseHandle() => NativeMethods.CloseHandle(handle);
    }

    private readonly SafeJobHandle _jobHandle;
    private int _disposed;

    public ProcessJobObject(string? name = null)
    {
        IntPtr rawHandle = NativeMethods.CreateJobObject(IntPtr.Zero, name);
        if (rawHandle == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create Windows Job Object.");

        _jobHandle = new SafeJobHandle(rawHandle);
        try
        {
            var info = new NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new NativeMethods.JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = NativeMethods.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };

            unsafe
            {
                uint length = (uint)sizeof(NativeMethods.JOBOBJECT_EXTENDED_LIMIT_INFORMATION);
                if (!NativeMethods.SetInformationJobObject(
                    _jobHandle,
                    NativeMethods.JobObjectExtendedLimitInformation,
                    (IntPtr)(&info),
                    length))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to set Job Object extended limit information.");
                }
            }
        }
        catch
        {
            _jobHandle.Dispose();
            throw;
        }
    }

    public bool AssignProcess(Process process)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (process.HasExited) return false;
        try { return NativeMethods.AssignProcessToJobObject(_jobHandle, process.Handle); }
        catch { return false; }
    }

    public bool TryReadAccounting(out double totalCpuMs, out uint totalProcesses, out uint activeProcesses)
    {
        totalCpuMs = 0;
        totalProcesses = 0;
        activeProcesses = 0;
        if (Volatile.Read(ref _disposed) != 0 || _jobHandle.IsInvalid || _jobHandle.IsClosed)
            return false;
        try
        {
            uint len = (uint)Marshal.SizeOf<NativeMethods.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>();
            if (!NativeMethods.QueryInformationJobObject(
                _jobHandle,
                NativeMethods.JobObjectBasicAccountingInformation,
                out var info,
                len,
                out _))
                return false;
            totalCpuMs = (info.TotalUserTime + info.TotalKernelTime) / 10000.0;
            totalProcesses = info.TotalProcesses;
            activeProcesses = info.ActiveProcesses;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _jobHandle.Dispose();
        }
    }
}
