using System.Diagnostics;
using System.Text.Json;

namespace RoutingStudio;

internal static class NativeProcessTreeTest
{
    internal const string ChildArgument = "--process-tree-child";

    internal static int RunChild()
    {
        Console.WriteLine(JsonSerializer.Serialize(NativeProcessTree.Ancestors(Environment.ProcessId)));
        return 0;
    }

    internal static int Run()
    {
        if (NativeProcessTree.Ancestors(int.MaxValue).Length != 0)
            throw new InvalidOperationException("未知 PID 不应返回任何祖先。");

        string executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法确认原生测试宿主的 EXE 路径。");
        string command = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        // 用不同的真实父进程区分子进程自身、父进程和祖父进程。
        var start = new ProcessStartInfo(command,
            $"/d /q /v:off /c \"set /p ROUTINGSTUDIO_TEST_READY=&&\"%ROUTINGSTUDIO_TEST_EXE%\" {ChildArgument}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        start.Environment["ROUTINGSTUDIO_TEST_EXE"] = executable;
        using var parent = Process.Start(start) ?? throw new InvalidOperationException("无法启动测试父进程。");
        try
        {
            using var current = Process.GetCurrentProcess();
            if (!NativeProcessTree.IsChildOf(parent, current) || NativeProcessTree.IsChildOf(current, parent))
                throw new InvalidOperationException("只能把已核实的实际子进程归入本轮更新清理范围。");
            var output = parent.StandardOutput.ReadToEndAsync();
            // Windows 的创建时间可能同刻，等父进程的时间戳过去后再让它创建子进程。
            DateTime parentCreated = parent.StartTime.ToUniversalTime();
            if (!SpinWait.SpinUntil(() => DateTime.UtcNow > parentCreated, 2000))
                throw new TimeoutException("无法确认测试父进程和子进程的创建时间先后。");
            parent.StandardInput.WriteLine("ready");
            parent.StandardInput.Close();
            if (!parent.WaitForExit(15000)) throw new TimeoutException("进程树测试未在时限内结束。");
            if (parent.ExitCode != 0) throw new InvalidOperationException($"进程树子进程返回 {parent.ExitCode}。");

            var ancestors = JsonSerializer.Deserialize<string[]>(output.GetAwaiter().GetResult());
            if (ancestors.Length < 2 ||
                !string.Equals(ancestors[0], Path.GetFileName(command), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(ancestors[1], Path.GetFileName(executable), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("真实子进程应依次返回父进程和祖父进程的 EXE 文件名。");

            if (NativeProcessTree.Ancestors(parent.Id).Length != 0)
                throw new InvalidOperationException("已退出的进程不应返回祖先。");
            return 5;
        }
        finally
        {
            if (!parent.HasExited)
            {
                parent.Kill(entireProcessTree: true);
                parent.WaitForExit();
            }
        }
    }
}
