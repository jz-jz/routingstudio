using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace RoutingStudio;

internal sealed class UpdateCandidateProcess(Process process, SafeFileHandle job) : IDisposable
{
    internal bool HasExited => process.HasExited;

    internal static UpdateCandidateProcess Start(string target)
    {
        const uint createSuspended = 4;
        var job = CreateJobObject(IntPtr.Zero, null);
        try
        {
            if (job.IsInvalid) throw LastError();
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
            string executable = Path.Combine(target, "RoutingStudio.exe");
            if (!CreateProcess(executable, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, false,
                createSuspended, IntPtr.Zero, target, ref startup, out var started))
                throw LastError();
            using var handle = new SafeProcessHandle(started.Process, ownsHandle: true);
            using var thread = new SafeWaitHandle(started.Thread, ownsHandle: true);
            Process candidate = null;
            try
            {
                // 在执行第一条指令前加入作业，界面退出后仍能清理它启动的桥接和宿主。
                if (!AssignProcessToJobObject(job, handle)) throw LastError();
                candidate = Process.GetProcessById(started.Id);
                _ = candidate.SafeHandle;
                if (ResumeThread(thread) == uint.MaxValue) throw LastError();
                return new UpdateCandidateProcess(candidate, job);
            }
            catch
            {
                candidate?.Dispose();
                if (!TerminateProcess(handle, 1)) throw LastError();
                uint wait = WaitForSingleObject(handle, 15000);
                if (wait == 258) throw new TimeoutException("未能关闭启动失败的更新候选。");
                if (wait != 0) throw LastError();
                throw;
            }
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }

    internal void Stop()
    {
        if (ActiveProcesses() == 0) return;
        if (!TerminateJobObject(job, 1)) throw LastError();
        var deadline = Stopwatch.StartNew();
        while (ActiveProcesses() != 0)
        {
            if (deadline.Elapsed >= TimeSpan.FromSeconds(15))
                throw new TimeoutException("新版界面或桥接尚未退出，保留升级备份。");
            Thread.Sleep(25);
        }
    }

    private uint ActiveProcesses()
    {
        const int basicAccounting = 1;
        if (!QueryInformationJobObject(job, basicAccounting, out var info, Marshal.SizeOf<Accounting>(), IntPtr.Zero))
            throw LastError();
        return info.ActiveProcesses;
    }

    public void Dispose()
    {
        process.Dispose();
        job.Dispose();
    }

    private static Win32Exception LastError() => new(Marshal.GetLastPInvokeError());

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        internal int Size;
        internal IntPtr Reserved, Desktop, Title;
        internal uint X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        internal ushort ShowWindow, ReservedSize;
        internal IntPtr ReservedData, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal IntPtr Process, Thread;
        internal int Id, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        internal long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
        internal uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string executable, IntPtr arguments,
        IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint flags, IntPtr environment, string currentDirectory, ref StartupInfo startup, out ProcessInformation information);

    [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeWaitHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass,
        out Accounting information, int size, IntPtr returned);
}
