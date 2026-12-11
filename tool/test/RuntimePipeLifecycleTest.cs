using System.Diagnostics;
using System.IO.Pipes;
using System.Text;

namespace RoutingStudio;

internal static class RuntimePipeLifecycleTest
{
    private const string TestWorkspaceVariable = "ROUTING_STUDIO_RUNTIME_PIPE_TEST_WORKSPACE";
    private const string TestRootVariable = "ROUTING_STUDIO_RUNTIME_PIPE_TEST_ROOT";

    internal static int RunChild()
    {
        if (Environment.GetEnvironmentVariable(TestWorkspaceVariable) is { } workspace)
        {
            string root = Environment.GetEnvironmentVariable(TestRootVariable)!;
            bool stable = string.Equals(Environment.ProcessPath, Path.Combine(root, "bridge", "RoutingBridge.exe"),
                StringComparison.OrdinalIgnoreCase);
            return (stable ? RuntimePipe.AttachAsync(workspace, root) : RuntimePipeLineReaderTest.RunReplyHostAsync(workspace, root))
                .GetAwaiter().GetResult();
        }
        Console.WriteLine("READY");
        Console.ReadLine();
        return 5;
    }

    internal static Process StartChild(string executable = null, string workspace = null, string applicationRoot = null)
    {
        var start = new ProcessStartInfo(executable ?? Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add("--runtime-exit-child");
        if (workspace != null)
        {
            start.Environment[TestWorkspaceVariable] = workspace;
            start.Environment[TestRootVariable] = applicationRoot;
        }
        return Process.Start(start) ?? throw new InvalidOperationException("管道测试子进程未启动。");
    }

    internal static async Task RunAsync()
    {
        if (!RuntimePipe.IsSuccessfulRuntimeClose("""{"command":"closeRuntime"}""", """{"error":null}""") ||
            RuntimePipe.IsSuccessfulRuntimeClose("""{"command":"closeRuntime"}""", """{"error":"recovery"}""") ||
            RuntimePipe.IsSuccessfulRuntimeClose("""{"command":"closeRuntimeForRecovery"}""", """{"error":null}""") ||
            RuntimePipe.IsSuccessfulRuntimeClose("""{"command":"state"}""", """{"error":null}"""))
            throw new InvalidOperationException("只在正常退出已获接受后等待宿主最终结果。");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await WaitForHostExitAsync(deadline.Token);
        await CloseAfterDisconnectAsync(deadline.Token);
        Console.WriteLine("PASS 常驻宿主最终退出等待、失败退出码透传及断连退出");
    }

    private static async Task WaitForHostExitAsync(CancellationToken token)
    {
        using var host = StartChild();
        try
        {
            if (await host.StandardOutput.ReadLineAsync(token) != "READY")
                throw new InvalidOperationException("退出测试子进程未就绪。");
            using var observed = Process.GetProcessById(host.Id);
            _ = observed.SafeHandle;
            Task<int> result = RuntimePipe.WaitForHostExitAsync(observed, token);
            if (result.IsCompleted) throw new InvalidOperationException("宿主未结束时不能确认退出成功。");
            await host.StandardInput.WriteLineAsync("finish");
            if (await result != 5) throw new InvalidOperationException("宿主最终清理失败必须传回界面。");
        }
        finally
        {
            if (!host.HasExited) host.Kill(entireProcessTree: true);
        }
    }

    private static async Task CloseAfterDisconnectAsync(CancellationToken token)
    {
        string workspace = Path.Combine(Path.GetTempPath(), $"runtime-close-{Guid.NewGuid():N}.json");
        const string request = """{"id":1,"command":"closeRuntime"}""";
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new RuntimePipe.Server(workspace, async line =>
        {
            received.SetResult(line);
            await disconnected.Task.WaitAsync(token);
            return new RuntimePipe.Response("""{"id":1,"error":null}""", Close: true);
        });

        using (var client = new NamedPipeClientStream(".", RuntimePipe.Name(workspace), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await client.ConnectAsync(token);
            await client.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), token);
            if (await received.Task.WaitAsync(token) != request)
                throw new InvalidOperationException("测试宿主未收到关闭请求。");
        }

        // 等客户端确实关闭管道后才让宿主写关闭回复。
        disconnected.SetResult();
        await server.ExitRequested.WaitAsync(token);
    }
}
