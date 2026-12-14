using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RoutingStudio;

internal static class NativeProxyListenerTest
{
    static readonly byte[] Ok = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"u8.ToArray();

    static async Task Main()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        await CurlHttpAsync(token);
        await ApplicationLocalHopAsync(token);
        await CurlIpv6ProcessAsync(token);
        await ConnectIpv6WithoutHostPortAsync(token);
        await ChunkedHttpAsync(token);
        await ReloadAndHalfCloseAsync(token);
        await SocksAsync(token);
        await ResetDirectionAsync(token);
        VerifyNormalCloseClassification();
        await PreserveFirstRelayFailureAsync(token);
        await RejectAndDisposeAsync(token);
        await DisposeDuringRelayAsync(token);
        Console.WriteLine("PASS: HTTP, SOCKS5, process attribution, byte counts, half-close, drain and cancellation.");
    }

    static void VerifyNormalCloseClassification()
    {
        foreach (string code in new[] { "client_read_reset", "client_read_eof", "client_write_reset" })
            Check(ProxyEngine.IsNormalClientCloseCode(code), "client close classified as normal: " + code);
        foreach (string code in new[] { "handshake_eof", "handshake_reset", "handshake_cancelled" })
            Check(ProxyEngine.IsNormalPreHandshakeCloseCode(code), "pre-handshake close classified as normal: " + code);
        Check(ProxyEngine.IsNormalShutdownProblem("连接超时或已取消", true) &&
            !ProxyEngine.IsNormalShutdownProblem("连接超时或已取消", false),
            "only stop-triggered cancellation is treated as normal shutdown");
        Check(ProxyEngine.IsNormalClientCloseProblem("来源应用已关闭连接 [client_write_reset]") &&
            ProxyEngine.IsNormalClientCloseProblem("来源应用已断开，无法回传数据 [client_write_reset]") &&
            ProxyEngine.IsNormalClientCloseProblem("来源侧 TCP 连接已重置 [client_read_reset]") &&
            !ProxyEngine.IsNormalClientCloseProblem("Windows 已中止 TCP 连接 [client_read_aborted]") &&
            !ProxyEngine.IsNormalClientCloseProblem("上游重置连接 [upstream_read_reset]"),
            "current and legacy client close wording stay out of warnings");
        foreach (string reason in new[] { "未匹配规则，拒绝连接", "无法确认来源进程，进程规则要求拒绝" })
            Check(!new ConnectionRecord("example.test:443", "REJECT", "规则拒绝连接", reason, "tcp").RuleMatched,
                "核心兜底拒绝不是命中规则");
        var stopped = new ConnectionRecord("example.test:443", "未选定出口", "连接超时或已取消", null, "tcp", stopping: true);
        var closed = new ConnectionRecord("example.test:443", "DIRECT", "来源应用已关闭连接", "Match", "tcp");
        var timeout = new ConnectionRecord("example.test:443", "DIRECT", "连接超时或已取消", "Match", "tcp");
        Check(stopped.ClosedNormally && !stopped.RuleMatched && stopped.MatchedRule == "尚未完成规则匹配" &&
            stopped.Problem == "代理停止，连接已关闭" && closed.ClosedNormally && closed.RuleMatched &&
            !timeout.ClosedNormally && timeout.RuleMatched, "关闭原因与规则命中应独立记录，真实超时不能被过滤");
        Check(NativeProxyListener.FailureCode(new IOException("本机中止",
            new SocketException((int)SocketError.ConnectionAborted))) == "transport_aborted" &&
            NativeProxyListener.FailureCode(new SocketException((int)SocketError.ConnectionReset)) == "transport_reset",
            "a local Winsock abort is distinct from a peer reset");
        using var engine = new ProxyEngine(new ProxyEndpoints(18080, 0, new Dictionary<string, int>()));
        Task stopping = engine.StopProcessAsync();
        Check(engine.IsStopping, "停止请求必须在异步入口首次执行前立即可见");
        stopping.GetAwaiter().GetResult();
        Console.WriteLine("PASS: client close wording, pre-handshake EOF and shutdown cancellation classification.");
    }

    static async Task ApplicationLocalHopAsync(CancellationToken token)
    {
        using var local = NewServer();
        using var curl = StartCurl("--noproxy", "", "--proxy", $"http://127.0.0.1:{Port(local)}",
            "http://route-diagnostic.invalid/");
        try
        {
            using var accepted = await local.AcceptTcpClientAsync(token);
            await ReadHeaderAsync(accepted.GetStream(), token);
            var hops = NativeProxyListener.ReadApplicationLocalHops("curl.exe");
            Check(hops.Any(hop => hop.endpoint == $"127.0.0.1:{Port(local)}" &&
                hop.process == Path.GetFileName(Environment.ProcessPath) && hop.managed && hop.connections == 1),
                "诊断必须用两端真实元组核对应用到本机中转的连接归属");
            Check(NativeProxyListener.ReadApplicationLocalHops("no-such-routing-application.exe").Length == 0,
                "不能把其他应用的回环连接归给被诊断应用");
            var all = NativeProxyListener.ReadApplicationLocalHops(
                new[] { "curl.exe", "no-such-routing-application.exe" });
            Check(all["curl.exe"].Any(hop => hop.endpoint == $"127.0.0.1:{Port(local)}") &&
                all["no-such-routing-application.exe"].Length == 0, "一次真实连接快照分别核对所有应用");
            Check(!NativeProxyListener.ReadApplicationLocalHops(Path.GetFileName(Environment.ProcessPath))
                .Any(hop => hop.process == "curl.exe"),
                "本机服务接受连接的一端不能误报为主动使用客户端代理");
            await accepted.GetStream().WriteAsync(Ok, token);
            await curl.WaitForExitAsync(token);
            Check(curl.ExitCode == 0, "只读诊断不能中断真实连接");
        }
        finally { if (!curl.HasExited) curl.Kill(); }
        Console.WriteLine("PASS: actual curl local-hop diagnosis, exact reverse tuple and no connection mutation.");
    }

    static async Task ConnectIpv6WithoutHostPortAsync(CancellationToken token)
    {
        using var origin = new TcpListener(IPAddress.IPv6Loopback, 0);
        origin.Start();
        int port = ((IPEndPoint)origin.LocalEndpoint).Port;
        using var proxy = new Fixture(async (request, ct) =>
        {
            Check(request.Host == "::1" && request.Port == port && request.FlowId != Guid.Empty,
                "IPv6 CONNECT keeps its target, port and flow identity");
            return new NetworkStream(await NativeEgress.ConnectAsync("::1", port, true, ct), ownsSocket: true);
        });
        using var client = await OpenAsync(proxy.Port, token);
        var wire = client.GetStream();
        await SendAsync(wire, $"CONNECT [::1]:{port} HTTP/1.1\r\nHost: [::1]\r\n\r\n", token);
        Check((await ReadHeaderAsync(wire, token)).StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
            "CONNECT Host without port inherits the CONNECT authority port");
        using var peer = await origin.AcceptTcpClientAsync(token);
        await SendAsync(wire, "ipv6", token);
        Check(await ReadTextAsync(peer.GetStream(), 4, token) == "ipv6", "actual IPv6 origin receives payload");
        await SendAsync(peer.GetStream(), "back", token);
        Check(await ReadTextAsync(wire, 4, token) == "back", "actual IPv6 origin returns payload");
        using var wrong = await OpenAsync(proxy.Port, token);
        await SendAsync(wrong.GetStream(), $"CONNECT [::1]:{port} HTTP/1.1\r\nHost: [::2]\r\n\r\n", token);
        Check((await ReadHeaderAsync(wrong.GetStream(), token)).StartsWith("HTTP/1.1 400", StringComparison.Ordinal),
            "different IPv6 Host remains rejected");
        Check(proxy.Requests.Count == 1, "mismatching Host must not open an upstream");
        Console.WriteLine("PASS: actual IPv6 CONNECT with omitted Host port, duplex bytes and mismatch rejection.");
    }

    static async Task CurlHttpAsync(CancellationToken token)
    {
        using var origin = NewServer();
        using var proxy = new Fixture((_, ct) => DialAsync(Port(origin), ct));
        using var curl = StartCurl("--noproxy", "", "--proxy", $"http://127.0.0.1:{proxy.Port}",
            "--proxy-header", "Proxy-Authorization: Basic dGVzdA==", "--header", "Connection: X-Transient, keep-alive",
            "--header", "X-Transient: remove", "--header", "X-End: retain", "--data-binary", "abc",
            "http://check.invalid:8080?name=%2f");
        try
        {
            using var peer = await origin.AcceptTcpClientAsync(token);
            var wire = peer.GetStream();
            string header = await ReadHeaderAsync(wire, token);
            Check(header.StartsWith("POST /?name=%2f HTTP/1.1\r\nHost: check.invalid:8080\r\n", StringComparison.Ordinal),
                "absolute target and Host");
            Check(header.Contains("\r\nConnection: close\r\n") && header.Contains("\r\nX-End: retain\r\n"),
                "HTTP close and end-to-end field");
            Check(!header.Contains("Proxy-", StringComparison.OrdinalIgnoreCase) && !header.Contains("X-Transient"),
                "proxy credentials and nominated field stripped");
            Check(await ReadTextAsync(wire, 3, token) == "abc", "fixed-length request body");
            await wire.WriteAsync(Ok, token);
            peer.Client.Shutdown(SocketShutdown.Send);

            string output = await curl.StandardOutput.ReadToEndAsync(token);
            string errors = await curl.StandardError.ReadToEndAsync(token);
            await curl.WaitForExitAsync(token);
            Check(curl.ExitCode == 0 && output == "OK", "curl response: " + errors);
            await proxy.DrainAsync(token);
            var request = proxy.Requests.Single();
            var closed = proxy.Closed.Single();
            Check(request.Host == "check.invalid" && request.Port == 8080 && request.Process == "curl.exe" &&
                request.EntryPort == proxy.Port && request.ProcessAncestors.Contains(Path.GetFileName(Environment.ProcessPath),
                    StringComparer.OrdinalIgnoreCase),
                $"external process and entry port: {request.Process} ({proxy.Opened.Single().Problem})");
            Check(closed.Problem == null && closed.Uploaded == Encoding.Latin1.GetByteCount(header) + 3 &&
                closed.Downloaded == Ok.Length, "real HTTP byte totals");
        }
        finally
        {
            if (!curl.HasExited) curl.Kill();
        }
        Console.WriteLine("PASS: real curl absolute-form HTTP, proxy headers, byte totals and curl.exe attribution");
    }

    static async Task CurlIpv6ProcessAsync(CancellationToken token)
    {
        using var ipv6 = new TcpListener(IPAddress.IPv6Loopback, 0);
        ipv6.Start();
        using var curl = StartCurl("--noproxy", "*", $"http://[::1]:{Port(ipv6)}/");
        try
        {
            using var peer = await ipv6.AcceptTcpClientAsync(token);
            var (name, problem) = NativeProxyListener.FindClientProcess(peer.Client);
            Check(name == "curl.exe" && problem == null, $"real IPv6 tuple attribution: {name} ({problem})");
            var wire = peer.GetStream();
            await ReadHeaderAsync(wire, token);
            await wire.WriteAsync(Ok, token);
            peer.Client.Shutdown(SocketShutdown.Send);
            Check(await curl.StandardOutput.ReadToEndAsync(token) == "OK", "IPv6 loopback curl response");
            await curl.WaitForExitAsync(token);
            Check(curl.ExitCode == 0, "IPv6 curl completed");
        }
        finally
        {
            if (!curl.HasExited) curl.Kill();
        }
        Console.WriteLine("PASS: separate IPv6 loopback socket attributed to curl.exe from its actual TCP tuple");
    }

    static Process StartCurl(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "curl.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (string arg in new[] { "-q", "--silent", "--show-error", "--fail" }.Concat(args))
            info.ArgumentList.Add(arg);
        return Process.Start(info);
    }

    static async Task ChunkedHttpAsync(CancellationToken token)
    {
        using var origin = NewServer();
        using var proxy = new Fixture((_, ct) => DialAsync(Port(origin), ct));
        using var client = await OpenAsync(proxy.Port, token);
        var wire = client.GetStream();
        await SendAsync(wire, "POST http://check.invalid/chunk HTTP/1.1\r\nHost: check.invalid\r\n" +
            "Transfer-Encoding: chunked\r\nTrailer: X-Trace\r\n\r", token);
        await Task.Delay(20, token);
        await SendAsync(wire, "\n3;x=test\r\nabc\r\n2\r\nde\r\n0\r\nX-Trace: x\r\n\r\n" +
            "GET /second HTTP/1.1\r\nHost: check.invalid\r\n\r\n", token);

        using var peer = await origin.AcceptTcpClientAsync(token);
        var upstream = peer.GetStream();
        string header = await ReadHeaderAsync(upstream, token);
        Check(header.Contains("\r\nTransfer-Encoding: chunked\r\n") && !header.Contains("Trailer:"), "reframed chunk header");
        const string chunks = "3\r\nabc\r\n2\r\nde\r\n0\r\n\r\n";
        Check(await ReadTextAsync(upstream, chunks.Length, token) == chunks, "valid chunk framing, no extensions or trailers");
        await upstream.WriteAsync(Ok, token);
        peer.Client.Shutdown(SocketShutdown.Send);
        Check(await ReadTextAsync(wire, Ok.Length, token) == Encoding.ASCII.GetString(Ok), "HTTP origin response");
        var buffer = new byte[1];
        Check(await upstream.ReadAsync(buffer, token) == 0, "pipelined request not sent upstream");
        await proxy.DrainAsync(token);
        Check(proxy.Closed.Single().Uploaded == header.Length + chunks.Length && proxy.Requests.Count == 1,
            "one HTTP transaction");
        Console.WriteLine("PASS: split header, chunked body and pipelined bytes kept out of the upstream");
    }

    static async Task ReloadAndHalfCloseAsync(CancellationToken token)
    {
        using var firstOrigin = NewServer();
        using var nextOrigin = NewServer();
        int selected = Port(firstOrigin);
        using var proxy = new Fixture((_, ct) => DialAsync(Volatile.Read(ref selected), ct));
        using var firstClient = await OpenAsync(proxy.Port, token);
        var oldWire = firstClient.GetStream();
        await SendAsync(oldWire, "CONNE", token);
        await Task.Delay(20, token);
        await SendAsync(oldWire, "CT alpha.invalid:443 HTTP/1.1\r\nHost: alpha.invalid:443\r\n\r\nold", token);
        Check((await ReadHeaderAsync(oldWire, token)).StartsWith("HTTP/1.1 200"), "CONNECT response");
        using var firstPeer = await firstOrigin.AcceptTcpClientAsync(token);
        var oldUpstream = firstPeer.GetStream();
        Check(await ReadTextAsync(oldUpstream, 3, token) == "old", "prefetched CONNECT payload");

        Volatile.Write(ref selected, Port(nextOrigin));
        using var nextClient = await OpenAsync(proxy.Port, token);
        var nextWire = nextClient.GetStream();
        await SendAsync(nextWire, "CONNECT beta.invalid:443 HTTP/1.1\r\nHost: beta.invalid:443\r\n\r\n", token);
        Check((await ReadHeaderAsync(nextWire, token)).StartsWith("HTTP/1.1 200"), "new CONNECT response");
        using var nextPeer = await nextOrigin.AcceptTcpClientAsync(token);
        var nextUpstream = nextPeer.GetStream();
        Check(proxy.Listener.ActiveCount == 2, "both connections counted");
        await using (var duplicate = new NativeProxyListener(proxy.Port, (_, ct) => DialAsync(Port(firstOrigin), ct), _ => { }))
        {
            try
            {
                duplicate.Start();
                throw new InvalidOperationException("second listener unexpectedly bound the same port");
            }
            catch (SocketException) { }
        }

        proxy.Listener.StopAccepting();
        proxy.Listener.StopAccepting();
        Check(!proxy.Listener.Completion.IsCompleted, "Completion waits for established flows");
        try
        {
            using var rejected = await OpenAsync(proxy.Port, token);
            throw new InvalidOperationException("removed listener still accepts");
        }
        catch (SocketException error)
        {
            Check(error.SocketErrorCode == SocketError.ConnectionRefused, "removed port refused a new client");
        }

        await SendAsync(oldWire, "!", token);
        firstClient.Client.Shutdown(SocketShutdown.Send);
        Check(await ReadTextAsync(oldUpstream, 1, token) == "!", "old flow stays on old route");
        Check(await oldUpstream.ReadAsync(new byte[1], token) == 0, "client FIN reaches origin");
        await SendAsync(oldUpstream, "reply", token);
        firstPeer.Client.Shutdown(SocketShutdown.Send);
        Check(await ReadTextAsync(oldWire, 5, token) == "reply" && await oldWire.ReadAsync(new byte[1], token) == 0,
            "origin replies after client FIN");

        await SendAsync(nextUpstream, "hi", token);
        nextPeer.Client.Shutdown(SocketShutdown.Send);
        Check(await ReadTextAsync(nextWire, 2, token) == "hi" && await nextWire.ReadAsync(new byte[1], token) == 0,
            "origin FIN reaches client");
        await SendAsync(nextWire, "after", token);
        nextClient.Client.Shutdown(SocketShutdown.Send);
        Check(await ReadTextAsync(nextUpstream, 5, token) == "after" &&
            await nextUpstream.ReadAsync(new byte[1], token) == 0, "client sends after origin FIN");
        await proxy.Listener.Completion.WaitAsync(token);
        Check(proxy.Listener.ActiveCount == 0 && proxy.Requests.Count == 2, "drain count and one dial per flow");
        var oldClosed = proxy.Closed.Single(update => update.Request.Host == "alpha.invalid");
        var newClosed = proxy.Closed.Single(update => update.Request.Host == "beta.invalid");
        Check(oldClosed.Problem == null && oldClosed.Uploaded == 4 && oldClosed.Downloaded == 5 &&
            newClosed.Problem == null && newClosed.Uploaded == 5 && newClosed.Downloaded == 2,
            "tunnel byte counts exclude the local handshake");
        Console.WriteLine("PASS: exclusive bind, same-port route change, active count, stop/drain and both FIN directions");
    }

    static async Task SocksAsync(CancellationToken token)
    {
        using var origin = NewServer();
        using var proxy = new Fixture((_, ct) => DialAsync(Port(origin), ct));
        foreach (var (address, expected) in new[]
        {
            (new byte[] { 3, 4, 116, 101, 115, 116 }, "test"),
            (new byte[] { 1, 127, 0, 0, 1 }, "127.0.0.1"),
            (new byte[] { 4 }.Concat(IPAddress.IPv6Loopback.GetAddressBytes()).ToArray(), "::1")
        })
        {
            using var client = await OpenAsync(proxy.Port, token);
            var wire = client.GetStream();
            await wire.WriteAsync(new byte[] { 5 }, token);
            await Task.Delay(20, token);
            await wire.WriteAsync(new byte[] { 1, 0, 5, 1, 0 }, token);
            await wire.WriteAsync(address.Concat(new byte[] { 1, 187, 42 }).ToArray(), token);
            Check((await ReadBytesAsync(wire, 2, token)).SequenceEqual(new byte[] { 5, 0 }), "anonymous SOCKS5 method");
            byte[] reply = await ReadBytesAsync(wire, 10, token);
            Check(reply[0] == 5 && reply[1] == 0 && reply[3] == 1, "SOCKS5 CONNECT reply");
            using var peer = await origin.AcceptTcpClientAsync(token);
            Check((await ReadBytesAsync(peer.GetStream(), 1, token))[0] == 42, "prefetched SOCKS payload");
            client.Client.Shutdown(SocketShutdown.Send);
            await peer.GetStream().WriteAsync(new byte[] { 43 }, token);
            peer.Client.Shutdown(SocketShutdown.Send);
            Check((await ReadBytesAsync(wire, 1, token))[0] == 43, "SOCKS return payload");
            Check(proxy.Requests.Last().Host == expected && proxy.Requests.Last().Port == 443, "SOCKS target preserved");
        }
        await proxy.DrainAsync(token);
        Check(proxy.Closed.Count == 3 && proxy.Closed.All(update =>
            update is { Uploaded: 1, Downloaded: 1, Problem: null }), "SOCKS event totals");
        Console.WriteLine("PASS: SOCKS5 domain, IPv4, IPv6 destinations and prefetched data");
    }

    static async Task ResetDirectionAsync(CancellationToken token)
    {
        foreach (var (resetClient, upstreamEndsFirst, expected) in new[]
        {
            (false, false, "upstream_read_reset"),
            (true, false, "client_read_reset"),
            (true, true, "upstream_eof_then_client_reset")
        })
        {
            using var origin = NewServer();
            using var proxy = new Fixture((_, ct) => DialAsync(Port(origin), ct));
            using var client = await OpenAsync(proxy.Port, token);
            var wire = client.GetStream();
            await SendAsync(wire, "CONNECT ssh.example.test:22 HTTP/1.1\r\nHost: ssh.example.test:22\r\n\r\n", token);
            Check((await ReadHeaderAsync(wire, token)).StartsWith("HTTP/1.1 200"), "reset test connected");
            using var peer = await origin.AcceptTcpClientAsync(token);
            var upstream = peer.GetStream();
            const string banner = "SSH-2.0-RoutingStudio-Test\r\n";
            await SendAsync(upstream, banner, token);
            Check(await ReadTextAsync(wire, banner.Length, token) == banner, "SSH banner forwarded before reset");
            await SendAsync(wire, banner, token);
            Check(await ReadTextAsync(upstream, banner.Length, token) == banner, "SSH client banner forwarded before reset");
            if (upstreamEndsFirst)
            {
                peer.Client.Shutdown(SocketShutdown.Send);
                Check(await wire.ReadAsync(new byte[1].AsMemory(), token) == 0, "upstream EOF forwarded before client reset");
            }
            // 完成双向传输后用真实 RST 结束指定一端。
            var reset = resetClient ? client : peer;
            reset.Client.LingerState = new LingerOption(true, 0);
            reset.Client.Close(0);
            await proxy.DrainAsync(token);
            Check(proxy.Closed.Single().Problem == expected, "RST classified as " + expected);
        }
        Console.WriteLine("PASS: SSH banner relay, TCP reset direction, and upstream EOF before client reset");
    }

    static async Task PreserveFirstRelayFailureAsync(CancellationToken token)
    {
        var clientRead = new TaskCompletionSource<int>();
        using var client = new RelayReadStream(cancellation =>
        {
            // 取消回调内同步完成读取，让两侧故障都能被收尾代码观察到。
            cancellation.Register(() => clientRead.SetException(
                new IOException("Test client reset", new SocketException((int)SocketError.ConnectionReset))));
            return new ValueTask<int>(clientRead.Task);
        });
        using var upstream = new RelayReadStream(_ => ValueTask.FromException<int>(new IOException("Test upstream read failure")));

        try
        {
            await NativeProxyListener.RelayStreamAsync(client, upstream, (_, _) => { }, token);
            throw new InvalidOperationException("relay unexpectedly succeeded");
        }
        catch (IOException error)
        {
            Check(clientRead.Task.IsFaulted && !token.IsCancellationRequested,
                "relay cancellation triggers the secondary client reset");
            string code = NativeProxyListener.FailureCode(error);
            Check(code == "upstream_read_io", "upstream read failure must survive secondary client reset, got " + code);
        }
        Console.WriteLine("PASS: the first upstream failure survives a secondary client reset during cancellation");
    }

    static async Task RejectAndDisposeAsync(CancellationToken token)
    {
        int refused;
        using (var reservation = NewServer()) refused = Port(reservation);
        using var proxy = new Fixture((_, ct) => DialAsync(refused, ct));
        foreach (var (fields, status) in new[]
        {
            ("Host: different.invalid\r\n", "400"),
            ("Host: check.invalid\r\nContent-Length: 1\r\nContent-Length: 1\r\n", "400"),
            ("Host: check.invalid\r\nContent-Length: 1\r\nTransfer-Encoding: chunked\r\n", "400"),
            ("Host: check.invalid\r\nTransfer-Encoding: chunked, gzip\r\n", "400"),
            ("Host: check.invalid\r\nX-Large: " + new string('x', 32768), "431"),
            ("Host: check.invalid\r\n", "502")
        })
        {
            using var client = await OpenAsync(proxy.Port, token);
            var wire = client.GetStream();
            string request = "GET http://check.invalid/ HTTP/1.1\r\n" + fields + "\r\n";
            if (status == "431") request = request[..32768];
            await SendAsync(wire, request, token);
            Check((await ReadHeaderAsync(wire, token)).StartsWith("HTTP/1.1 " + status), "HTTP rejection " + status);
        }

        foreach (var (request, status) in new[]
        {
            (new byte[] { 5, 3, 0, 1 }, (byte)7),
            (new byte[] { 5, 1, 0, 3, 3, 120, 47, 121 }, (byte)8)
        })
        {
            using var client = await OpenAsync(proxy.Port, token);
            var wire = client.GetStream();
            await wire.WriteAsync(new byte[] { 5, 1, 0 }, token);
            await ReadBytesAsync(wire, 2, token);
            await wire.WriteAsync(request, token);
            Check((await ReadBytesAsync(wire, 10, token))[1] == status, "SOCKS error code " + status);
        }
        Check(proxy.Requests.Count == 1, "malformed requests did not dial");
        using var timedOut = await OpenAsync(proxy.Port, token);
        var timeoutWire = timedOut.GetStream();
        await SendAsync(timeoutWire, "GET ", token);
        Check((await ReadHeaderAsync(timeoutWire, token)).StartsWith("HTTP/1.1 408"), "bounded header time");
        while (proxy.Listener.ActiveCount != 0) await Task.Delay(10, token);
        using var pending = await OpenAsync(proxy.Port, token);
        await SendAsync(pending.GetStream(), "CONNE", token);
        while (proxy.Listener.ActiveCount == 0) await Task.Delay(10, token);
        await proxy.Listener.DisposeAsync().AsTask().WaitAsync(token);
        Check(proxy.Listener.Completion.IsCompletedSuccessfully && proxy.Listener.ActiveCount == 0, "dispose drains pending I/O");
        foreach (string code in new[] { "http_host_mismatch", "http_bad_content_length", "http_ambiguous_framing",
            "http_bad_transfer_encoding", "http_header_too_large", "outbound_connect_refused", "socks_command_unsupported",
            "socks_bad_domain", "handshake_timeout", "listener_stopped" })
            Check(proxy.Closed.Any(update => update.Problem == code), "classified error " + code);
        Console.WriteLine("PASS: malformed/oversized/timed-out handshakes, refusal, safe failure codes and disposal");
    }

    static async Task DisposeDuringRelayAsync(CancellationToken token)
    {
        using var origin = NewServer();
        using var proxy = new Fixture((_, ct) => DialAsync(Port(origin), ct));
        using var client = await OpenAsync(proxy.Port, token);
        var wire = client.GetStream();
        await SendAsync(wire, "CONNECT alpha.invalid:443 HTTP/1.1\r\nHost: alpha.invalid:443\r\n\r\n", token);
        Check((await ReadHeaderAsync(wire, token)).StartsWith("HTTP/1.1 200"), "active tunnel before disposal");
        using var peer = await origin.AcceptTcpClientAsync(token);
        await proxy.Listener.DisposeAsync().AsTask().WaitAsync(token);
        Check(await wire.ReadAsync(new byte[1], token) == 0 &&
            await peer.GetStream().ReadAsync(new byte[1], token) == 0, "dispose closes both sockets");
        Check(proxy.Closed.Single().Problem == "listener_stopped" && proxy.Listener.ActiveCount == 0,
            "disposed tunnel has one terminal event");
        Console.WriteLine("PASS: dispose cancels an established relay and closes both sockets");
    }

    static TcpListener NewServer()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    static async Task<TcpClient> OpenAsync(int port, CancellationToken token)
    {
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    static async Task<Stream> DialAsync(int port, CancellationToken token) => (await OpenAsync(port, token)).GetStream();

    static ValueTask SendAsync(Stream stream, string message, CancellationToken token) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(message), token);

    static async Task<byte[]> ReadBytesAsync(Stream stream, int length, CancellationToken token)
    {
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    static async Task<string> ReadTextAsync(Stream stream, int length, CancellationToken token) =>
        Encoding.Latin1.GetString(await ReadBytesAsync(stream, length, token));

    static async Task<string> ReadHeaderAsync(Stream stream, CancellationToken token)
    {
        var header = new List<byte>();
        var next = new byte[1];
        do
        {
            await stream.ReadExactlyAsync(next, token);
            header.Add(next[0]);
            Check(header.Count <= 32768, "test received a complete header");
        } while (header.Count < 4 || header[^4] != 13 || header[^3] != 10 || header[^2] != 13 || header[^1] != 10);
        return Encoding.Latin1.GetString(header.ToArray());
    }

    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    sealed class RelayReadStream(Func<CancellationToken, ValueTask<int>> read) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            read(cancellationToken);
    }

    sealed class Fixture : IDisposable
    {
        public int Port { get; }
        public NativeProxyListener Listener { get; }
        public ConcurrentQueue<ProxyRequest> Requests { get; } = new();
        public ConcurrentQueue<ProxyStreamEvent> Opened { get; } = new();
        public ConcurrentQueue<ProxyStreamEvent> Closed { get; } = new();

        public Fixture(Func<ProxyRequest, CancellationToken, Task<Stream>> dial)
        {
            using (var reservation = NewServer()) Port = NativeProxyListenerTest.Port(reservation);
            Listener = new NativeProxyListener(Port, (request, token) =>
            {
                Requests.Enqueue(request);
                return dial(request, token);
            }, update =>
            {
                if (update.Closed) Closed.Enqueue(update);
                else if (update.Uploaded == 0 && update.Downloaded == 0) Opened.Enqueue(update);
            });
            Listener.Start();
        }

        public Task DrainAsync(CancellationToken token)
        {
            Listener.StopAccepting();
            return Listener.Completion.WaitAsync(token);
        }

        public void Dispose() => Listener.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
