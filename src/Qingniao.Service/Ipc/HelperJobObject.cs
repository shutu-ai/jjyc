using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Qingniao.Service.Ipc;

/// <summary>
/// Job object 缝(M3A-T1):把已拉起的助手进程挂入 KILL_ON_JOB_CLOSE 的 Job object。服务进程死亡时 OS 关闭其全部句柄,
/// Job 随最后一个句柄关闭而终结,其中的助手进程被 OS 终止——孤儿兜底回收,不依赖服务自身的清理逻辑。
/// </summary>
public interface IJobObjectSupport
{
    /// <summary>
    /// 新建 KILL_ON_JOB_CLOSE 的 Job object 并把进程挂入;返回的「Job 所有权」在助手退出后由调用方释放
    /// (提前释放会终止仍在运行的助手:最后句柄关闭即终结 Job)。挂入失败返回 null(调用方降级为无 Job 并记 Warn);实现不得抛出。
    /// </summary>
    IDisposable? TryAssignProcessToKillOnCloseJob(SafeProcessHandle processHandle);
}

/// <summary>
/// <see cref="IJobObjectSupport"/> 的原生实现(kernel32,in-box):CreateJobObjectW(匿名)→
/// SetInformationJobObject(JobObjectExtendedLimitInformation,LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE)→
/// AssignProcessToJobObject。任何一步失败都以 null 报告(调用方降级为无 Job 并记 Warn,不阻断拉起)。
/// 返回的所有权包装在助手退出时释放;服务进程死亡时 OS 关闭其全部句柄,KILL_ON_JOB_CLOSE 随即终结孤儿助手(M3A-T1)。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsJobObjectSupport : IJobObjectSupport
{
    private const int JobObjectExtendedLimitInformation = 9; // JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation

    private const uint JobObjectLimitKillOnJobClose = 0x0000_2000;

    public IDisposable? TryAssignProcessToKillOnCloseJob(SafeProcessHandle processHandle)
    {
        try
        {
            return AssignToNewKillOnCloseJob(processHandle);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static IDisposable AssignToNewKillOnCloseJob(SafeProcessHandle processHandle)
    {
        var job = CreateJobObjectW(IntPtr.Zero, lpName: null);
        if (job.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObjectW 失败。");
        try
        {
            var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JobObjectLimitKillOnJobClose },
            };
            var length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            var pointer = Marshal.AllocHGlobal(length);
            try
            {
                Marshal.StructureToPtr(limits, pointer, fDeleteOld: false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, pointer, length))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject(KILL_ON_JOB_CLOSE) 失败。");
            }
            finally
            {
                Marshal.FreeHGlobal(pointer);
            }

            if (!AssignProcessToJobObject(job, processHandle))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "AssignProcessToJobObject 失败。");

            return new JobOwnership(job); // 所有权随助手退出释放;句柄未关时 KILL_ON_JOB_CLOSE 不会触发
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    /// <summary>Job 句柄的所有权包装:Dispose = 关闭句柄 = 最后一个句柄关闭时终结 Job 及其中进程。</summary>
    private sealed class JobOwnership(SafeJobHandle job) : IDisposable
    {
        public void Dispose() => job.Dispose();
    }

    /// <summary>Job object 句柄(BCL 无现成 SafeJobHandle,自行包装;CloseHandle 释放)。</summary>
    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle()
            : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags; // DWORD:声明为 long 会破坏后续 SIZE_T 字段的对齐
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeJobHandle CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeJobHandle hJob,
        int jobObjectInformationClass,
        IntPtr lpJobObjectInformation,
        int cbJobObjectInformationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle hJob, SafeProcessHandle hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
