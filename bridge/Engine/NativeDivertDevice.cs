using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace RoutingStudio;

internal static class NativeDivertDevice
{
    // 2.2.2 的 dll/windivert.c 使用 WINDIVERT_DEVICE_NAME，其值在 include/windivert_device.h 中定义。
    private const string ServiceName = "WinDivert";
    private const int NetworkLayer = 0;
    private const uint LoadLibrarySearchSystem32 = 0x800;
    private const int ErrorServiceDoesNotExist = 1060;

    // 摘要由隔离测试从仓库的依赖锁读取，不从 DLL 所在目录读取。
    internal static void Probe(string dllPath, string expectedDllSha256, string expectedDriverSha256)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            RuntimeInformation.OSArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("WinDivert 探针需要 Windows x64 和 x64 测试进程。");
        if (Environment.GetEnvironmentVariable("CI") != "true" ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows")
            throw new InvalidOperationException("只允许在 GitHub 托管的 Windows CI 中调用 WinDivert 探针。");
        if (!NativeTunDevice.IsElevated)
            throw new Win32Exception(5, "WinDivert 探针需要管理员权限（Win32 5）。");
        if (!Path.IsPathFullyQualified(dllPath))
            throw new ArgumentException("请指定可信暂存目录内 WinDivert.dll 的绝对路径。", nameof(dllPath));
        dllPath = Path.GetFullPath(dllPath);
        string root = Path.GetPathRoot(dllPath)!;
        if (root.Length != 3 || root[1] != ':' || new DriveInfo(root).DriveType != DriveType.Fixed ||
            dllPath.AsSpan(root.Length).Contains(':') ||
            !string.Equals(Path.GetFileName(dllPath), "WinDivert.dll", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("WinDivert.dll 必须位于本地固定磁盘的可信暂存目录。", nameof(dllPath));

        var directory = new DirectoryInfo(Path.GetDirectoryName(dllPath)!);
        for (DirectoryInfo entry = directory; entry != null; entry = entry.Parent)
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"WinDivert 路径不能经过重解析点：{entry.FullName}");

        string driverPath = Path.Combine(directory.FullName, "WinDivert64.sys");
        // Stage 已按依赖锁校验驱动签名。这里复核两份文件的哈希，持有只读句柄至探针结束。
        using var dll = OpenVerifiedFile(dllPath, expectedDllSha256);
        using var driver = OpenVerifiedFile(driverPath, expectedDriverSha256);
        RequireFreshDriver();

        // 显式加载已校验的 DLL；其依赖仅从系统目录解析。
        using var library = LoadLibraryExW(dllPath, IntPtr.Zero, LoadLibrarySearchSystem32);
        if (library.IsInvalid) throw Win32Failure("加载 WinDivert.dll", Marshal.GetLastPInvokeError());
        var open = GetExport<OpenDelegate>(library, "WinDivertOpen");
        var close = GetExport<CloseDelegate>(library, "WinDivertClose");
        using var handle = new DivertHandle(close);
        handle.Open(open);
        handle.Dispose();
        if (handle.CloseError is int error)
            throw Win32Failure("WinDivertClose 关闭探针句柄", error);
    }

    private static FileStream OpenVerifiedFile(string path, string expectedSha256)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException($"WinDivert 仅允许普通文件：{path}");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), expectedSha256,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{Path.GetFileName(path)} 的 SHA-256 与官方依赖锁不符。");
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void RequireFreshDriver()
    {
        // Open 会复用已有驱动；因此已存在服务时不能证明本次暂存驱动可加载。
        using var manager = OpenSCManagerW(null, null, 1); // SC_MANAGER_CONNECT
        if (manager.IsInvalid) throw Win32Failure("查询 WinDivert 的服务控制管理器", Marshal.GetLastPInvokeError());
        using var service = OpenServiceW(manager, ServiceName, 4); // SERVICE_QUERY_STATUS
        if (!service.IsInvalid)
            throw new InvalidOperationException("托管测试机已有 WinDivert 服务，无法验证本次暂存驱动首次加载。");
        int error = Marshal.GetLastPInvokeError();
        if (error != ErrorServiceDoesNotExist)
            throw Win32Failure("检查是否已存在 WinDivert 服务", error);
    }

    private static T GetExport<T>(ModuleHandle library, string name) where T : Delegate
    {
        IntPtr address = GetProcAddress(library, name);
        if (address == IntPtr.Zero) throw Win32Failure($"解析 {name} 导出", Marshal.GetLastPInvokeError());
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    private static Win32Exception Win32Failure(string action, int error) =>
        new(error, $"{action}失败（Win32 {error}）：{new Win32Exception(error).Message}");

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate IntPtr OpenDelegate([MarshalAs(UnmanagedType.LPStr)] string filter,
        int layer, short priority, ulong flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate int CloseDelegate(IntPtr handle);

    private sealed class DivertHandle(CloseDelegate close) : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        internal int? CloseError { get; private set; }

        internal void Open(OpenDelegate open)
        {
            IntPtr value = open("false", NetworkLayer, 0, 0);
            if (value == new IntPtr(-1))
                throw Win32Failure("WinDivertOpen(\"false\", NETWORK, 0, 0) 加载并打开驱动",
                    Marshal.GetLastPInvokeError());
            SetHandle(value);
        }

        protected override bool ReleaseHandle()
        {
            if (close(handle) != 0) return true;
            CloseError = Marshal.GetLastPInvokeError();
            return false;
        }
    }

    private sealed class ModuleHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => FreeLibrary(handle);
    }

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ModuleHandle LoadLibraryExW(string path, IntPtr file, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(ModuleHandle module, [MarshalAs(UnmanagedType.LPStr)] string name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool FreeLibrary(IntPtr module);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManagerW(string machineName, string databaseName, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string name, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern bool CloseServiceHandle(IntPtr service);
}
