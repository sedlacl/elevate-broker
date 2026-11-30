using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ElevateBroker;

static partial class Native
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryInformationProcess(SafeProcessHandle process, int infoClass,
        ref ProcessBasicInformation info, int length, out int returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true, EntryPoint = "CreateJobObjectW")]
    private static partial nint CreateJobObject(nint attributes, nint name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int infoClass,
        ref JobObjectExtendedLimitInformation info, int length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, SafeProcessHandle process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateJobObject(nint job, uint exitCode);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public nint ExitStatus;
        public nint PebBaseAddress;
        public nint AffinityMask;
        public nint BasePriority;
        public nint UniqueProcessId;
        public nint InheritedFromUniqueProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    private const int JobObjectExtendedLimitInformationClass = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    public static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static uint GetClientProcessId(SafePipeHandle pipe) =>
        GetNamedPipeClientProcessId(pipe, out var pid) ? pid : 0;

    static int GetParentProcessId(SafeProcessHandle process)
    {
        var info = new ProcessBasicInformation();
        int status = NtQueryInformationProcess(process, 0, ref info, Marshal.SizeOf<ProcessBasicInformation>(), out _);
        return status == 0 ? (int)info.InheritedFromUniqueProcessId : 0;
    }

    /// <summary>"claude(123) → pwsh(456) → elevate-broker(789)", oldest ancestor first.</summary>
    public static string DescribeProcessChain(uint pid)
    {
        var parts = new List<string>();
        int current = (int)pid;
        DateTime? childStart = null;
        for (int depth = 0; depth < 6 && current > 4; depth++)
        {
            try
            {
                using var p = Process.GetProcessById(current);
                var start = p.StartTime;
                // A parent that started after its child is a reused PID, not the real parent.
                if (childStart is DateTime cs && start > cs)
                    break;
                parts.Add($"{p.ProcessName}({current})");
                childStart = start;
                current = GetParentProcessId(p.SafeHandle);
            }
            catch (Exception) when (depth > 0)
            {
                break;
            }
            catch (Exception)
            {
                parts.Add($"?({current})");
                break;
            }
        }
        parts.Reverse();
        return string.Join(" → ", parts);
    }

    /// <summary>A job object that kills every process in it when it is closed or terminated.</summary>
    public sealed class Job : IDisposable
    {
        nint _handle;

        public Job()
        {
            _handle = CreateJobObject(0, 0);
            if (_handle == 0)
                throw new Win32Exception();
            var info = new JobObjectExtendedLimitInformation();
            info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
            if (!SetInformationJobObject(_handle, JobObjectExtendedLimitInformationClass, ref info,
                    Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
                throw new Win32Exception();
        }

        public void Assign(Process process)
        {
            if (!AssignProcessToJobObject(_handle, process.SafeHandle))
                throw new Win32Exception();
        }

        public void Terminate()
        {
            if (_handle != 0)
                TerminateJobObject(_handle, 1);
        }

        public void Dispose()
        {
            if (_handle != 0)
            {
                CloseHandle(_handle);
                _handle = 0;
            }
        }
    }
}
