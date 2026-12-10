using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace RoutingStudio;

// 界面只持有连接代理；关闭界面或更新界面不会再以 stdin EOF 停止网络宿主。
internal static partial class RuntimePipe
{
    internal const int ProtocolVersion = 1;
    internal const int MaximumMessageLength = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal sealed class LineReader(Stream stream, UTF8Encoding encoding)
    {
        private const int BufferSize = 16 * 1024;
        private readonly byte[] buffer = new byte[BufferSize];
        private readonly char[] decoded = new char[encoding.GetMaxCharCount(BufferSize)];
        private readonly Decoder decoder = encoding.GetDecoder();
        // 取消后若重新读取，保留已经收到的片段及其长度。
        private StringBuilder partialLine;
        private int offset, available;

        internal async Task<string> ReadAsync(CancellationToken token = default)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (offset == available)
                {
                    // 每次只取流当前可返回的字节，完整短行不等待下一次写入。
                    available = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                    offset = 0;
                }

                // UTF-8 多字节序列中不会出现换行字节，解码器保留分批到达的字符。
                int newline = Array.IndexOf(buffer, (byte)'\n', offset, available - offset);
                bool eof = available == 0;
                int end = newline < 0 ? available : newline;
                int count;
                try
                {
                    count = decoder.GetChars(buffer.AsSpan(offset, end - offset), decoded, flush: eof || newline >= 0);
                }
                catch (DecoderFallbackException)
                {
                    throw new InvalidDataException("工作区消息不是有效的 UTF-8。");
                }
                // 与原协议相同，限制的是解码后的 UTF-16 单元数，含换行前的回车。
                if (count > MaximumMessageLength - (partialLine?.Length ?? 0))
                    throw new InvalidDataException("工作区消息超过长度限制。");

                offset = newline < 0 ? available : newline + 1;
                if (newline < 0 && !eof)
                {
                    if (count != 0)
                        (partialLine ??= new StringBuilder()).Append(decoded, 0, count);
                    continue;
                }

                if (partialLine is null)
                    return eof && count == 0 ? null : new string(decoded.AsSpan(0, count).TrimEnd('\r'));
                string line = partialLine.Append(decoded, 0, count).ToString().TrimEnd('\r');
                partialLine = null;
                return line;
            }
        }
    }

    internal static string Name(string workspacePath)
    {
        ulong hash = 14695981039346656037;
        foreach (char value in Path.GetFullPath(workspacePath).ToUpperInvariant())
        {
            hash ^= value;
            hash = unchecked(hash * 1099511628211);
        }
        return $"RoutingStudio.Runtime.{Process.GetCurrentProcess().SessionId}.{hash:x16}";
    }

    internal static async Task<int> AttachAsync(string workspacePath, string applicationRoot)
    {
        try
        {
            applicationRoot = Path.GetFullPath(applicationRoot);
            if (!IsApplicationPeer(Environment.ProcessPath, applicationRoot, allowVersion: false)) return 3;
            using var pipe = new NamedPipeClientStream(".", Name(workspacePath), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.ConnectAsync(50).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                string runtimeDirectory = RuntimeLayout.CurrentDirectory(applicationRoot) ?? applicationRoot;
                string executable = BridgeExecutable(runtimeDirectory);
                if (!IsApplicationPeer(executable, applicationRoot, allowVersion: true)) return 3;
                var start = new ProcessStartInfo(executable)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(executable)
                };
                start.ArgumentList.Add("--serve");
                start.ArgumentList.Add(Path.GetFullPath(workspacePath));
                start.ArgumentList.Add("--runtime-root");
                start.ArgumentList.Add(applicationRoot);
                using var host = Process.Start(start) ?? throw new IOException("无法启动网络宿主。");
                await pipe.ConnectAsync(12000).ConfigureAwait(false);
            }
            using var hostProcess = VerifyPeer(pipe.SafePipeHandle, server: true, applicationRoot);
            using var standardInput = Console.OpenStandardInput();
            using var writer = new StreamWriter(pipe, Utf8, 16384, leaveOpen: true) { AutoFlush = true };
            // 标准输入延续 Console.In 的 UTF-8 替换行为，宿主管道仍严格校验。
            var input = new LineReader(standardInput, new UTF8Encoding(false));
            using var replies = new StreamReader(pipe, Utf8, detectEncodingFromByteOrderMarks: false,
                bufferSize: 16384, leaveOpen: true);
            while (await input.ReadAsync().ConfigureAwait(false) is { } request)
            {
                await writer.WriteLineAsync(request).ConfigureAwait(false);
                string response = await replies.ReadLineAsync().ConfigureAwait(false);
                if (response == null) return 3;
                await Console.Out.WriteLineAsync(response).ConfigureAwait(false);
                if (IsSuccessfulRuntimeClose(request, response))
                {
                    // 停止回复只证明网络收尾已开始；界面退出还须取得真实宿主的最终结果。
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    return await WaitForHostExitAsync(hostProcess, deadline.Token).ConfigureAwait(false);
                }
            }
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or
            JsonException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or
            System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // 命令和认证字段不得随异常原文进入控制台。
            return 3;
        }
    }

    internal static bool IsSuccessfulRuntimeClose(string request, string response)
    {
        using var sent = JsonDocument.Parse(request);
        if (!sent.RootElement.TryGetProperty("command", out var command) ||
            command.ValueKind != JsonValueKind.String || command.GetString() != "closeRuntime") return false;
        using var received = JsonDocument.Parse(response);
        return received.RootElement.GetProperty("error").ValueKind == JsonValueKind.Null;
    }

    internal static async Task<int> WaitForHostExitAsync(Process host, CancellationToken cancellation)
    {
        await host.WaitForExitAsync(cancellation).ConfigureAwait(false);
        return host.ExitCode;
    }

    private static string BridgeExecutable(string directory) => Path.Combine(directory, "bridge", "RoutingBridge.exe");

    private static bool IsApplicationPeer(string executable, string applicationRoot, bool allowVersion)
    {
        if (executable == null) return false;
        if (!string.Equals(executable, BridgeExecutable(applicationRoot), StringComparison.OrdinalIgnoreCase))
        {
            if (!allowVersion) return false;
            // 已在运行的宿主可以属于同一安装根的前一版，版本指针仅用于启动。
            string versions = Path.Combine(applicationRoot, ".runtime", "versions");
            if (Path.GetRelativePath(versions, executable).Split(Path.DirectorySeparatorChar)
                is not [var version, var bridge, var file] ||
                !string.Equals(bridge, "bridge", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(file, "RoutingBridge.exe", StringComparison.OrdinalIgnoreCase) ||
                !Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+-[A-F0-9]{16}\z", RegexOptions.CultureInvariant))
                return false;
        }

        try { UpdateFiles.RegularFile(executable); }
        catch (Exception error) when (error is InvalidDataException or IOException) { return false; }
        return true;
    }

    private static Process VerifyPeer(SafePipeHandle pipe, bool server, string applicationRoot)
    {
        uint id;
        bool found = server ? GetNamedPipeServerProcessId(pipe, out id) : GetNamedPipeClientProcessId(pipe, out id);
        if (!found) throw new UnauthorizedAccessException("无法核对本机工作区连接。");
        var peer = Process.GetProcessById(checked((int)id));
        try
        {
            if (peer.SessionId != Process.GetCurrentProcess().SessionId)
                throw new UnauthorizedAccessException("工作区连接的进程归属不符。");
            // 先持有真实进程句柄；宿主可能在关闭回复送达后立即退出，不能再靠 PID 查询退出码。
            _ = peer.SafeHandle;
            string executable = peer.MainModule?.FileName;
            bool trusted = applicationRoot == null
                ? string.Equals(executable, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
                : IsApplicationPeer(executable, applicationRoot, allowVersion: server);
            if (!trusted)
                throw new UnauthorizedAccessException("工作区连接的进程归属不符。");
            return peer;
        }
        catch { peer.Dispose(); throw; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    internal sealed record Response(string Text, bool Close = false);

    internal sealed class Server : IAsyncDisposable
    {
        private readonly string pipeName;
        private readonly Func<string, string, Task<Response>> respond;
        private readonly string applicationRoot;
        private readonly CancellationTokenSource shutdown = new();
        private readonly SemaphoreSlim slots = new(8);
        private readonly ConcurrentDictionary<int, NamedPipeServerStream> clients = new();
        private readonly ConcurrentDictionary<int, Task> workers = new();
        private readonly TaskCompletionSource exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task listening;
        private int sequence;

        internal Server(string workspacePath, Func<string, Task<Response>> respond, string applicationRoot = null)
            : this(workspacePath, (request, _) => respond(request), applicationRoot) { }

        internal Server(string workspacePath, Func<string, string, Task<Response>> respond, string applicationRoot)
        {
            pipeName = Name(workspacePath);
            this.respond = respond;
            this.applicationRoot = applicationRoot == null ? null : Path.GetFullPath(applicationRoot);
            listening = ListenAsync();
            _ = listening.ContinueWith(finished =>
            {
                if (finished.IsFaulted) exit.TrySetException(finished.Exception.InnerExceptions);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        internal Task ExitRequested => exit.Task;

        private async Task ListenAsync()
        {
            try
            {
                while (!shutdown.IsCancellationRequested)
                {
                    await slots.WaitAsync(shutdown.Token).ConfigureAwait(false);
                    NamedPipeServerStream pipe = null;
                    bool transferred = false;
                    try
                    {
                        pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 8,
                            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                            16384, 16384);
                        await pipe.WaitForConnectionAsync(shutdown.Token).ConfigureAwait(false);
                        using var peer = VerifyPeer(pipe.SafePipeHandle, server: false, applicationRoot);
                        // --attach 由 Flutter 或维护进程直接创建。保存管道对端的真实父映像，不信任请求自行填写的 PID。
                        string ownerImage = applicationRoot == null ? null : NativeProcessTree.ParentImage(peer);
                        int id = Interlocked.Increment(ref sequence);
                        clients[id] = pipe;
                        Task worker = ServeAsync(id, pipe, ownerImage);
                        workers[id] = worker;
                        _ = worker.ContinueWith(finished => { workers.TryRemove(id, out _); },
                            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        pipe = null;
                        transferred = true;
                    }
                    catch (Exception error) when (error is UnauthorizedAccessException or
                        System.ComponentModel.Win32Exception or ArgumentException or InvalidOperationException)
                    {
                        // 不接受其他程序冒充界面连接；拒绝单个连接不影响已运行的宿主。
                    }
                    finally
                    {
                        if (!transferred)
                        {
                            pipe?.Dispose();
                            slots.Release();
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            catch (IOException) when (shutdown.IsCancellationRequested) { }
        }

        private async Task ServeAsync(int id, NamedPipeServerStream pipe, string ownerImage)
        {
            bool close = false;
            try
            {
                using var writer = new StreamWriter(pipe, Utf8, 16384, leaveOpen: true) { AutoFlush = true };
                var input = new LineReader(pipe, Utf8);
                while (await input.ReadAsync(shutdown.Token).ConfigureAwait(false) is { } request)
                {
                    Response response = await respond(request, ownerImage).WaitAsync(shutdown.Token).ConfigureAwait(false);
                    close = response.Close;
                    await writer.WriteLineAsync(response.Text.AsMemory(), shutdown.Token).ConfigureAwait(false);
                    if (close) break;
                }
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (shutdown.IsCancellationRequested) { }
            catch (IOException) { }
            catch (InvalidDataException) { }
            finally
            {
                // 宿主接受退出后，即使客户端断开导致回复未送达，也继续退出。
                if (close) exit.TrySetResult();
                clients.TryRemove(id, out _);
                pipe.Dispose();
                slots.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await shutdown.CancelAsync().ConfigureAwait(false);
            foreach (var pipe in clients.Values) pipe.Dispose();
            await listening.ConfigureAwait(false);
            await Task.WhenAll(workers.Values).ConfigureAwait(false);
            slots.Dispose();
            shutdown.Dispose();
        }
    }
}
