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
        await CurlIpv6ProcessAsync(token);
        await ChunkedHttpAsync(token);
        await ReloadAndHalfCloseAsync(token);
        await SocksAsync(token);
        await ResetDirectionAsync(token);
        await RejectAndDisposeAsync(token);
        await DisposeDuringRelayAsync(token);
        Console.WriteLine("PASS: HTTP, SOCKS5, process attribution, byte counts, half-close, drain and cancellation.");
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
        foreach (bool resetClient in new[] { false, true })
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
            // 完成双向传输后用真实 RST 结束指定一端，不能把两种故障都写成上传中断。
            var reset = resetClient ? client : peer;
            reset.Client.LingerState = new LingerOption(true, 0);
            reset.Client.Close(0);
            await proxy.DrainAsync(token);
            string expected = resetClient ? "client_read_reset" : "upstream_read_reset";
            Check(proxy.Closed.Single().Problem == expected, "RST classified as " + expected);
        }
        Console.WriteLine("PASS: real SSH banner relay and distinct client/upstream TCP reset diagnostics");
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
