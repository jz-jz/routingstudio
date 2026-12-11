using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RoutingStudio;

internal static class HotCoreTest
{
    internal static Task RunAsync() => VerifyCandidateAsync(typeof(HotCoreExports).Assembly.Location);

    internal static async Task VerifyCandidateAsync(string candidateAssembly)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var target = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        int port = ((IPEndPoint)target.LocalEndpoint).Port;
        int entryPort = ProxyEngine.AvailablePorts(1, new HashSet<int>())[0];
        var endpoints = new ProxyEndpoints(entryPort, 0, new Dictionary<string, int>());
        using var engine = new ProxyEngine(endpoints);
        await engine.SubmitAsync("""{"rules":["MATCH,DIRECT"]}""", false, token);
        var accepted = new List<Task>();
        async Task Echo(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                byte[] data = new byte[128];
                while (await stream.ReadAsync(data, token) is > 0 and var count)
                    await stream.WriteAsync(data.AsMemory(0, count), token);
            }
        }
        async Task<TcpClient> Open()
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, entryPort, token);
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                $"CONNECT 127.0.0.1:{port} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n\r\n"), token);
            var upstream = await target.AcceptTcpClientAsync(token);
            accepted.Add(Echo(upstream));
            byte[] response = new byte[39];
            using var header = new MemoryStream();
            while (!Encoding.ASCII.GetString(header.ToArray()).EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                int count = await client.GetStream().ReadAsync(response.AsMemory(0, 1), token);
                if (count == 0) throw new IOException("CONNECT 未建立。");
                header.Write(response, 0, count);
            }
            if (!Encoding.ASCII.GetString(header.ToArray()).StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
                throw new InvalidOperationException("CONNECT 未通过。");
            return client;
        }
        async Task Challenge(TcpClient client, string challenge)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(challenge), answer = new byte[bytes.Length];
            await client.GetStream().WriteAsync(bytes, token);
            await client.GetStream().ReadExactlyAsync(answer, token);
            if (!bytes.SequenceEqual(answer)) throw new InvalidOperationException("代际切换后挑战不一致。");
        }
        try
        {
            using var existing = await Open();
            await Challenge(existing, "before");
            Guid flow = Guid.Parse((await engine.ReadConnectionsAsync(token)).Single().id);
            if (!ConnectionTraceStore.Shared.SetEnabled(flow, true))
                throw new InvalidOperationException("连接报文未能开启。");
            var prepared = await engine.PrepareCoreAsync(candidateAssembly, token);
            if (!prepared.IsIsolated) throw new InvalidOperationException("升级必须加载独立核心代码，不能只重载配置。");
            prepared.Commit(engine);
            await Challenge(existing, "existing-after");
            var trace = ConnectionTraceStore.Shared.Read(flow, 0);
            if (!trace.items.Any(item => item.text == "existing-after") ||
                trace.items.Any(item => item.text?.Contains("CONNECT", StringComparison.Ordinal) == true))
                throw new InvalidOperationException("只应记录开启后的应用字节，不能混入代理握手。");
            using var latest = await Open();
            await Challenge(latest, "new-after");
            var active = await engine.ReadConnectionsAsync(token);
            if (active.Length != 2 || engine.HasExited) throw new InvalidOperationException("热更新丢失已有连接。");
            // 升级后的配置重载继续使用候选核心，不能退回内置旧代码。
            await engine.ReloadAsync("""{"rules":["MATCH,DIRECT"]}""", endpoints, token, token);
            await Challenge(existing, "existing-after-reload");
            latest.Dispose();
            existing.Dispose();
            await Task.WhenAll(accepted).WaitAsync(token);
        }
        finally { target.Stop(); }
    }
}
