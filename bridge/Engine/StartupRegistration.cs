using Microsoft.Win32;
using System.Security.Cryptography;
using System.Text;

namespace RoutingStudio;

internal sealed class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string name;
    private readonly string command;
    private readonly string executable;

    private StartupRegistration(string directory)
    {
        string root = UpdateFiles.RegularDirectory(directory);
        executable = Path.Combine(root, "RoutingStudio.exe");
        name = "RoutingStudio." + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(root.ToUpperInvariant())))[..16];
        command = "\"" + executable + "\"";
    }

    internal static StartupRegistration ForApplication(string directory) => new(directory);

    // 注册项与此目录绑定；Windows 的启动应用设置仍可以另外停用它。
    internal bool Enabled
    {
        get
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("登录启动仅支持 Windows。");
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, false);
            return IsOwned(key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames), command);
        }
    }

    internal void SetEnabled(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("登录启动仅支持 Windows。");
        if (enabled)
        {
            if (command.Length > 260) throw new InvalidDataException("当前程序路径过长，Windows 登录启动不支持该路径。");
            UpdateFiles.RegularFile(executable);
        }
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
        var previous = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (previous != null && !IsOwned(previous, command))
            throw new InvalidDataException("此启动项已被其他设置修改，未覆盖或删除它。");
        if (enabled) key.SetValue(name, command, RegistryValueKind.String);
        else if (previous != null) key.DeleteValue(name, false);
        key.Flush();
    }

    internal static bool IsOwned(object existing, string expected) =>
        existing is string text && string.Equals(text, expected, StringComparison.Ordinal);
}
