using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace RoutingStudio;

internal static class RuntimePipeLineReaderTest
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const string LargeReplyRequest = """{"id":1,"command":"state"}""";

    internal static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        await ReadOnOpenPipeAsync(token);
        await ReadBoundariesAsync(token);
        await RelayLargeReplyAsync(token);
    }

    private static async Task ReadOnOpenPipeAsync(CancellationToken token)
    {
        string name = $"RoutingStudio.ReaderTest.{Guid.NewGuid():N}";
        const PipeOptions options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1,
            PipeTransmissionMode.Byte, options, 16384, 16384);
        using var sender = new NamedPipeClientStream(".", name, PipeDirection.Out, options);
        await Task.WhenAll(pipe.WaitForConnectionAsync(token), sender.ConnectAsync(token));
        var reader = new RuntimePipe.LineReader(pipe, StrictUtf8);

        // 写端收到答复前不会发下一条，短行必须在写端仍然打开时返回。
        await sender.WriteAsync("查询\r\n\n"u8.ToArray(), token);
        Equal("查询", await reader.ReadAsync(token), "打开管道上的短行");
        Equal("", await reader.ReadAsync(token), "同批次的空行");

        byte[] fragmented = Encoding.UTF8.GetBytes("已🛰\r\n");
        await sender.WriteAsync(fragmented.AsMemory(0, 5), token);
        using (var canceled = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            Task<string> pending = reader.ReadAsync(canceled.Token);
            if (pending.IsCompleted) throw new InvalidOperationException("未完成的行提前返回。");
            canceled.Cancel();
            try
            {
                await pending.WaitAsync(token);
                throw new InvalidOperationException("阻塞的读取没有响应取消。");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        await sender.WriteAsync(fragmented.AsMemory(5), token);
        Equal("已🛰", await reader.ReadAsync(token), "取消后从跨写入的字符继续");

        byte[] tooLong = new byte[RuntimePipe.MaximumMessageLength + 1];
        Array.Fill(tooLong, (byte)'x');
        Task writing = sender.WriteAsync(tooLong, token).AsTask();
        await RejectAsync(reader.ReadAsync(token).WaitAsync(token), "工作区消息超过长度限制。");
        await writing;
    }

    private static async Task ReadBoundariesAsync(CancellationToken token)
    {
        string splitCharacter = new string('a', 16 * 1024 - 1) + "🛰";
        string splitNewline = new string('b', 16 * 1024 - 1);
        using var fragmented = new MemoryStream(Encoding.UTF8.GetBytes(splitCharacter + "\n"));
        Equal(splitCharacter, await new RuntimePipe.LineReader(fragmented, StrictUtf8).ReadAsync(token),
            "UTF-8 字符跨缓冲区");
        using var crlf = new MemoryStream(Encoding.UTF8.GetBytes(splitNewline + "\r\n尾行\r"));
        var reader = new RuntimePipe.LineReader(crlf, StrictUtf8);
        Equal(splitNewline, await reader.ReadAsync(token), "CRLF 跨缓冲区");
        Equal("尾行", await reader.ReadAsync(token), "没有换行符的 EOF");
        Equal(null, await reader.ReadAsync(token), "EOF 后再次读取");

        string maximum = new('界', RuntimePipe.MaximumMessageLength - 1);
        using var limit = new MemoryStream(Encoding.UTF8.GetBytes(maximum + "\r\n"));
        Equal(maximum, await new RuntimePipe.LineReader(limit, StrictUtf8).ReadAsync(token), "恰好达到 UTF-16 长度限制");

        using var invalid = new MemoryStream([(byte)'a', (byte)'\n', 0xe4]);
        reader = new RuntimePipe.LineReader(invalid, StrictUtf8);
        Equal("a", await reader.ReadAsync(token), "后续无效字节不影响前一行");
        await RejectAsync(reader.ReadAsync(token), "工作区消息不是有效的 UTF-8。");
        using var console = new MemoryStream([0xe4, (byte)'\n']);
        Equal("\uFFFD", await new RuntimePipe.LineReader(console, new UTF8Encoding(false)).ReadAsync(token),
            "标准输入保留 UTF-8 替换行为");
    }

    private static async Task RelayLargeReplyAsync(CancellationToken token)
    {
        // 测试入口会回收暂存目录，安装布局中只有测试程序及其运行文件。
        string root = Path.Combine(Path.GetTempPath(), $"runtime-reply-{Guid.NewGuid():N}");
        string workspace = Path.Combine(root, "workspace.json");
        string stable = StageBridge(root);
        string previous = StageBridge(Path.Combine(root, ".runtime", "versions", "1.0.0-AAAAAAAAAAAAAAAA"));
        const string current = "2.0.0-BBBBBBBBBBBBBBBB";
        Directory.CreateDirectory(Path.Combine(root, ".runtime", "versions", current));
        File.WriteAllText(RuntimeLayout.Pointer(root), current, new UTF8Encoding(false));

        using var host = RuntimePipeLifecycleTest.StartChild(previous, workspace, root);
        try
        {
            Equal("READY", await host.StandardOutput.ReadLineAsync(token), "前一版宿主就绪");
            using var attach = RuntimePipeLifecycleTest.StartChild(stable, workspace, root);
            try
            {
                await attach.StandardInput.WriteLineAsync(LargeReplyRequest.AsMemory(), token);
                attach.StandardInput.Close();
                Equal(LargeReply(), await attach.StandardOutput.ReadLineAsync(token), "Attach 从前一版宿主转发超过 1 MiB 的完整 JSON 回复");
                await attach.WaitForExitAsync(token);
                if (attach.ExitCode != 0) throw new InvalidOperationException("Attach 未正常退出。");
            }
            finally
            {
                if (!attach.HasExited) attach.Kill(entireProcessTree: true);
            }
            host.StandardInput.Close();
            await host.WaitForExitAsync(token);
            if (host.ExitCode != 0) throw new InvalidOperationException("测试宿主未正常退出。");
        }
        finally
        {
            if (!host.HasExited) host.Kill(entireProcessTree: true);
        }
    }

    internal static async Task<int> RunReplyHostAsync(string workspace, string applicationRoot)
    {
        string response = LargeReply();
        await using var server = new RuntimePipe.Server(workspace, request =>
        {
            Equal(LargeReplyRequest, request, "测试宿主收到的请求");
            return Task.FromResult(new RuntimePipe.Response(response));
        }, applicationRoot);
        Console.WriteLine("READY");
        await Task.Run(Console.ReadLine);
        return 0;
    }

    private static string StageBridge(string directory)
    {
        string bridge = Directory.CreateDirectory(Path.Combine(directory, "bridge")).FullName;
        string executable = Path.Combine(bridge, "RoutingBridge.exe");
        File.Copy(Environment.ProcessPath!, executable);
        string assembly = typeof(RuntimePipeLineReaderTest).Assembly.Location;
        foreach (string source in new[] { assembly, Path.ChangeExtension(assembly, ".runtimeconfig.json"),
            Path.ChangeExtension(assembly, ".deps.json") })
            File.Copy(source, Path.Combine(bridge, Path.GetFileName(source)));
        return executable;
    }

    private static string LargeReply()
    {
        // 用合法的 JSON 错误回复测试传输，不依赖任何业务成功状态。
        return JsonSerializer.Serialize(new { id = 1, error = new string('x', RuntimePipe.MaximumMessageLength) });
    }

    private static async Task RejectAsync(Task<string> read, string expected)
    {
        try { await read; }
        catch (InvalidDataException error) when (error.Message == expected && error.InnerException is null) { return; }
        throw new InvalidOperationException("应使用通用错误拒绝无效的工作区消息。");
    }

    private static void Equal(string expected, string actual, string scenario)
    {
        if (expected != actual) throw new InvalidOperationException($"{scenario}的结果不符。");
    }
}
