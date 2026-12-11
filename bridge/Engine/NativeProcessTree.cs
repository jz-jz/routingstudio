using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RoutingStudio;

internal static class NativeProcessTree
{
    private const int MaxDepth = 16;
    private const uint QueryAndSynchronize = 0x00101000;
    private const int AccessDenied = 5;
    private const int InvalidParameter = 87;
    private const int InsufficientBuffer = 122;
    private const int NotFound = 1168;
    private const int StatusAccessDenied = unchecked((int)0xC0000022);
    private const int StatusProcessIsTerminating = unchecked((int)0xC000010A);
    private static readonly int BasicInformationSize = Marshal.SizeOf<ProcessBasicInformation>();

    internal static string ParentImage(Process child)
    {
        int status = NtQueryInformationProcess(child.SafeHandle, 0, out ProcessBasicInformation info,
            BasicInformationSize, out _);
        if (status is StatusAccessDenied or StatusProcessIsTerminating || child.HasExited) return null;
        if (status != 0)
            throw new InvalidOperationException($"读取管道连接的父进程失败（NTSTATUS 0x{status:X8}）。");
        try
        {
            using var parent = Process.GetProcessById(checked((int)info.ParentProcessId));
            // 核对创建时间，排除父 PID 已被复用的情况。
            return IsChildOf(child, parent) ? parent.MainModule?.FileName : null;
        }
        catch (ArgumentException) { return null; }
        catch (Win32Exception error) when (error.NativeErrorCode is AccessDenied or InvalidParameter or NotFound) { return null; }
    }

    internal static string[] Ancestors(int processId)
    {
        if (processId <= 0) return [];
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("进程树查询仅支持 Windows。");

        var names = new List<string>();
        StringBuilder image = null;
        uint pid = (uint)processId;
        long childCreated = long.MaxValue;

        for (int depth = 0; depth <= MaxDepth && pid != 0; depth++)
        {
            using var process = OpenProcess(QueryAndSynchronize, false, pid);
            if (process.IsInvalid)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error is AccessDenied or InvalidParameter or NotFound) break;
                throw new Win32Exception(error);
            }
            if (!GetProcessTimes(process, out long created, out _, out _, out _))
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == AccessDenied || HasExited(process)) break;
                throw new Win32Exception(error);
            }

            // 父进程必须严格早于已确认的子进程；等时也无法排除 PID 复用。
            if (created >= childCreated || HasExited(process)) break;
            if (depth != 0)
            {
                image ??= new StringBuilder(1024);
                if (!TryReadImage(process, image)) break;
                names.Add(Path.GetFileName(image.ToString()));
                if (depth == MaxDepth) break;
            }

            // 从同一个句柄取父 PID，不拼接按 PID 二次查询的结果。
            int status = NtQueryInformationProcess(process, 0, out ProcessBasicInformation info,
                BasicInformationSize, out _);
            if (status != 0)
            {
                if (status is StatusAccessDenied or StatusProcessIsTerminating || HasExited(process)) break;
                throw new InvalidOperationException($"读取父进程 PID 失败（NTSTATUS 0x{status:X8}）。");
            }
            pid = checked((uint)info.ParentProcessId);
            childCreated = created;
        }
        return names.ToArray();
    }

    internal static bool IsChildOf(Process child, Process parent)
    {
        if (child.HasExited) return false;
        if (!GetProcessTimes(child.SafeHandle, out long created, out _, out _, out _) ||
            !GetProcessTimes(parent.SafeHandle, out long parentCreated, out _, out _, out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        int status = NtQueryInformationProcess(child.SafeHandle, 0, out ProcessBasicInformation info,
            BasicInformationSize, out _);
        if (status != 0)
        {
            if (status == StatusProcessIsTerminating || child.HasExited) return false;
            throw new InvalidOperationException($"核对更新子进程失败（NTSTATUS 0x{status:X8}）。");
        }
        // 调用方持有父进程句柄；即使父进程已退出，也可排除其 PID 被复用的情况。
        return info.ParentProcessId == (nuint)parent.Id && created > parentCreated;
    }

    internal static bool TryReadLiveImage(int processId, out string path)
    {
        path = null;
        // 查询可执行文件路径不需要读取提权进程的模块或内存。
        using var process = OpenProcess(QueryAndSynchronize, false, checked((uint)processId));
        if (process.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error is InvalidParameter or NotFound) return true;
            throw new Win32Exception(error);
        }
        var image = new StringBuilder(1024);
        if (TryReadImage(process, image))
        {
            path = image.ToString();
            return true;
        }
        return HasExited(process);
    }

    private static bool TryReadImage(SafeProcessHandle process, StringBuilder image)
    {
        int size = image.Capacity;
        if (QueryFullProcessImageName(process, 0, image, ref size)) return !HasExited(process);

        int error = Marshal.GetLastPInvokeError();
        if (error == InsufficientBuffer)
        {
            image.EnsureCapacity(32768);
            size = image.Capacity;
            if (QueryFullProcessImageName(process, 0, image, ref size)) return !HasExited(process);
            error = Marshal.GetLastPInvokeError();
        }
        if (error == AccessDenied || HasExited(process)) return false;
        throw new Win32Exception(error);
    }

    private static bool HasExited(SafeProcessHandle process) => WaitForSingleObject(process, 0) switch
    {
        0 => true,
        258 => false,
        _ => throw new Win32Exception(Marshal.GetLastPInvokeError())
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        internal nint Reserved1;
        internal nint PebAddress;
        internal nint Reserved2;
        internal nint Reserved3;
        internal nuint ProcessId;
        internal nuint ParentProcessId;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited,
        out long kernel, out long user);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", ExactSpelling = true,
        CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image,
        ref int size);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int informationClass,
        out ProcessBasicInformation information, int size, out int returnedSize);
}
