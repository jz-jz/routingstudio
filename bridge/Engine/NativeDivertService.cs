using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace RoutingStudio;

// WinDivert 复用前的只读来源核验；此类没有安装、停止或删除服务的权限。
internal static class NativeDivertService
{
    private const string ServiceName = "WinDivert";
    private const uint ScManagerConnect = 1, ServiceQueryConfig = 1, ServiceQueryStatusAccess = 4;
    private const uint KernelDriver = 1, ServiceRunning = 4;
    private const int InsufficientBuffer = 122, ServiceDoesNotExist = 1060, ServiceMarkedForDelete = 1072;

    // true 只允许接已有设备（NO_INSTALL）；false 表示 SCM 和服务键均未找到。
    // 调用方持有不可写、不可删除共享的已核验 SYS 句柄，直到关闭 WinDivert。
    internal static bool VerifyExistingOrAbsent(FileStream verifiedSys, string expectedSha256)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("WinDivert 服务核验仅支持 Windows。");
        string expectedPath = NormalizeImagePath(verifiedSys.Name);
        VerifyHash(verifiedSys, expectedSha256);

        using var manager = OpenSCManagerW(null, null, ScManagerConnect);
        if (manager.IsInvalid) throw LastError("查询 WinDivert 服务管理器");
        using var service = OpenServiceW(manager, ServiceName, ServiceQueryConfig | ServiceQueryStatusAccess);
        if (service.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error is not (ServiceDoesNotExist or ServiceMarkedForDelete))
                throw new Win32Exception(error, "无法核对现有 WinDivert 服务。");

            // 官方 DLL 首次启动后会标记删除；SCM 未给出句柄时，也核对是否仍有服务键。
            // 这两种情况下不依赖服务状态：来源已核对也只允许 NO_INSTALL，由设备打开确认其存活。
            using var config = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\WinDivert", writable: false);
            if (config == null && error == ServiceDoesNotExist) return false;
            if (config?.GetValue("Type") is not int type ||
                config.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string image)
                throw new IOException("无法通过 WinDivert 服务键核对现有驱动来源。");
            VerifyServiceImage((uint)type, image, expectedPath);
            return true;
        }

        var configValues = ReadServiceConfig(service);
        VerifyServiceImage(configValues.Type, configValues.Image, expectedPath);
        if (!QueryServiceStatus(service, out var status)) throw LastError("查询 WinDivert 服务状态");
        if (status.Type != KernelDriver || status.State != ServiceRunning)
            throw new IOException("已有可信 WinDivert 服务未处于运行状态，不能复用。");
        return true;
    }

    internal static void VerifyVersion(ulong major, ulong minor)
    {
        // GetParam 公开接口返回主、次版本；补丁和签名版本由锁定 SYS 哈希约束。
        if (major != 2 || minor != 2)
            throw new InvalidDataException($"WinDivert 驱动接口版本为 {major}.{minor}，需要 2.2。");
    }

    private static void VerifyHash(FileStream file, string expectedSha256)
    {
        long position = file.Position;
        try
        {
            file.Position = 0;
            if (!Convert.ToHexString(SHA256.HashData(file)).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("WinDivert SYS 的 SHA-256 与锁定值不符。");
        }
        finally { file.Position = position; }
    }

    private static void VerifyServiceImage(uint type, string image, string expectedPath)
    {
        if (type != KernelDriver ||
            !string.Equals(NormalizeImagePath(image), expectedPath, StringComparison.OrdinalIgnoreCase))
            throw new IOException("现有 WinDivert 服务未指向本次锁定的驱动，拒绝复用。");
    }

    // SCM 以 NT 路径为主；只认本地绝对路径和明确的 Windows 系统目录写法，不解释服务参数。
    internal static string NormalizeImagePath(string image)
    {
        if (string.IsNullOrWhiteSpace(image)) throw new InvalidDataException("WinDivert 服务缺少驱动路径。");
        string path = image.Trim();
        if (path.Length > 1 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
        if (path.Contains('"')) throw new InvalidDataException("WinDivert 服务驱动路径包含不支持的参数。");
        if (path.StartsWith(@"\??\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];
        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), path[12..]);
        else if (path.StartsWith(@"%SystemRoot%\", StringComparison.OrdinalIgnoreCase))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), path[13..]);
        else if (path.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), path);

        string root = Path.GetPathRoot(path) ?? "";
        if (root.Length != 3 || root[1] != ':' || !Path.IsPathFullyQualified(path) ||
            path.AsSpan(2).Contains(':') || path.Contains('\0'))
            throw new InvalidDataException("WinDivert 服务驱动路径不是受支持的本地绝对路径。");
        return Path.GetFullPath(path);
    }

    private static (uint Type, string Image) ReadServiceConfig(ServiceHandle service)
    {
        if (QueryServiceConfigW(service, IntPtr.Zero, 0, out uint size))
            throw new IOException("WinDivert 服务未返回配置大小。");
        int error = Marshal.GetLastPInvokeError();
        if (error != InsufficientBuffer) throw new Win32Exception(error, "无法读取 WinDivert 服务配置。");
        var buffer = Marshal.AllocHGlobal(checked((int)size));
        try
        {
            if (!QueryServiceConfigW(service, buffer, size, out _)) throw LastError("读取 WinDivert 服务配置");
            var config = Marshal.PtrToStructure<ServiceConfig>(buffer);
            return (config.Type, Marshal.PtrToStringUni(config.Image));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static Win32Exception LastError(string operation)
    {
        int error = Marshal.GetLastPInvokeError();
        return new Win32Exception(error, $"{operation}失败（Win32 {error}）。");
    }

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceConfig
    {
        internal uint Type, StartType, ErrorControl;
        internal IntPtr Image, LoadOrderGroup;
        internal uint TagId;
        internal IntPtr Dependencies, StartName, DisplayName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        internal uint Type, State, AcceptedControls, Win32ExitCode, ServiceExitCode, Checkpoint, WaitHint;
    }

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManagerW(string machine, string database, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string service, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryServiceConfigW(ServiceHandle service, IntPtr config, uint size, out uint required);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryServiceStatus(ServiceHandle service, out ServiceStatus status);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern bool CloseServiceHandle(IntPtr service);
}
