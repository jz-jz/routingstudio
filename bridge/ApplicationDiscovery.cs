using System.ComponentModel;
using System.Diagnostics;

internal sealed record DesktopApplication(string Name, string Process);

internal static class ApplicationDiscovery
{
    internal static DesktopApplication[] Find()
    {
        var applications = new Dictionary<string, DesktopApplication>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                string executable;
                try
                {
                    if (process.MainWindowHandle == IntPtr.Zero)
                        continue;
                    executable = process.ProcessName + ".exe";
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException)
                {
                    continue;
                }
                string description = null;
                try { description = process.MainModule?.FileVersionInfo.FileDescription; }
                catch (Win32Exception)
                {
                    // 已取得可用的进程名，读取描述失败不影响规则选择。
                }
                catch (InvalidOperationException) { continue; }
                applications.TryAdd(executable, new DesktopApplication(
                    string.IsNullOrWhiteSpace(description) ? executable : description, executable));
            }
        }
        return applications.Values.OrderBy(application => application.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}
