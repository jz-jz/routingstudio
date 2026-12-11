using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RoutingStudio;

internal sealed record ProxyRequest(string Host, int Port, string Process, int EntryPort, IPAddress OriginalAddress = null)
{
    internal string DialHost => OriginalAddress?.ToString() ?? Host;
    internal string[] ProcessAncestors { get; init; } = [];
    internal Guid FlowId { get; init; }
    internal bool HasRawPackets { get; init; }
    internal bool AllowProxyDomainResolution { get; init; }
    internal bool HasTrustedDomain => AllowProxyDomainResolution && !IPAddress.TryParse(Host, out _);
    internal string UniVpnDialHost => OriginalAddress is
        { AddressFamily: AddressFamily.InterNetworkV6, IsIPv4MappedToIPv6: false } &&
        HasTrustedDomain ? Host : DialHost;

    internal ProxyRequest WithSniffedHost(string host, bool tls) => this with
    {
        Host = host,
        // HTTP Host 只有与已核验 DNS 名称一致时才能替代原地址；TLS SNI 由握手解析确认。
        AllowProxyDomainResolution = tls || AllowProxyDomainResolution &&
            Host.TrimEnd('.').Equals(host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
    };
}
internal sealed record ProxyStreamEvent(Guid Id, ProxyRequest Request, long Uploaded, long Downloaded,
    bool Closed, string Problem);

internal sealed partial class NativeProxyListener : IAsyncDisposable
{
    // 自定义双工流可实现这个接口，让隧道在结束写入后继续读取。
    internal interface IWriteHalfClose
    {
        ValueTask ShutdownWriteAsync(CancellationToken cancellationToken);
    }

    const int MaxHttpHeader = 32 * 1024;
    const int MaxChunkLine = 4096;
    const int MaxTrailers = 16 * 1024;
    static readonly TimeSpan HeaderTimeout = TimeSpan.FromSeconds(10);
    static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);
    static readonly byte[] HeaderEnd = "\r\n\r\n"u8.ToArray();
    static readonly byte[] LineEnd = "\r\n"u8.ToArray();
    static readonly byte[] HttpConnected = "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();
    static readonly byte[] LastChunk = "0\r\n\r\n"u8.ToArray();
    static readonly HashSet<string> HopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Proxy-Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "Proxy-Authentication-Info", "TE", "Trailer", "Transfer-Encoding", "Upgrade"
    };

    readonly object lifecycle = new();
    readonly TcpListener listener;
    readonly Func<ProxyRequest, CancellationToken, Task<Stream>> connect;
    readonly Action<ProxyStreamEvent> observe;
    readonly CancellationTokenSource stop = new();
    readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    bool started, acceptingStopped;
    int activeCount;
    Task disposal;

    public NativeProxyListener(int port, Func<ProxyRequest, CancellationToken, Task<Stream>> connect,
        Action<ProxyStreamEvent> observe)
    {
        ArgumentNullException.ThrowIfNull(connect);
        ArgumentNullException.ThrowIfNull(observe);
        listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        this.connect = connect;
        this.observe = observe;
    }

    public int ActiveCount => Volatile.Read(ref activeCount);

    public Task Completion => completion.Task;

    public void Start()
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposal != null, this);
            if (started || acceptingStopped)
                throw new InvalidOperationException("The proxy listener cannot be started again.");
            listener.Start();
            started = true;
            _ = AcceptAsync(stop.Token);
        }
    }

    public void StopAccepting()
    {
        lock (lifecycle)
        {
            if (acceptingStopped) return;
            acceptingStopped = true;
            listener.Stop();
            if (!started) completion.TrySetResult();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (lifecycle)
            return new ValueTask(disposal ??= StopAsync());
    }

    async Task StopAsync()
    {
        StopAccepting();
        try
        {
            await stop.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            try { await Completion.ConfigureAwait(false); }
            finally { stop.Dispose(); }
        }
    }

    async Task AcceptAsync(CancellationToken token)
    {
        var active = new HashSet<Task>();
        Exception failure = null;
        try
        {
            while (true)
            {
                ValueTask<TcpClient> pending;
                lock (lifecycle)
                {
                    if (acceptingStopped) break;
                    pending = listener.AcceptTcpClientAsync(token);
                }
                var client = await pending.ConfigureAwait(false);
                lock (lifecycle)
                {
                    if (acceptingStopped)
                    {
                        client.Dispose();
                        break;
                    }
                    Interlocked.Increment(ref activeCount);
                }
                active.RemoveWhere(static task => task.IsCompletedSuccessfully);
                active.Add(TrackAsync(client, token));
            }
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException or OperationCanceledException)
        {
            bool report;
            lock (lifecycle)
            {
                report = !acceptingStopped;
                StopAccepting();
            }
            if (report)
            {
                try { Publish(new ProxyStreamEvent(Guid.NewGuid(), null, 0, 0, true, Describe("listener_accept", error))); }
                catch (ObserverFailure observerError) { failure = observerError; }
            }
        }
        catch (Exception error)
        {
            StopAccepting();
            failure = error;
        }
        finally
        {
            if (failure != null)
            {
                try { await stop.CancelAsync().ConfigureAwait(false); }
                catch (Exception cancelError) { failure = new AggregateException(failure, cancelError); }
            }
            try { await Task.WhenAll(active).ConfigureAwait(false); }
            catch (Exception error) { failure ??= error; }
            if (failure == null) completion.TrySetResult();
            else completion.TrySetException(failure);
        }
    }

    async Task TrackAsync(TcpClient client, CancellationToken token)
    {
        try { await HandleAsync(client, Guid.NewGuid(), token).ConfigureAwait(false); }
        catch (Exception error)
        {
            // 未知内部异常使入口不再可信；停止接受、取消其他连接，原异常由 Completion 返回。
            StopAccepting();
            try { await stop.CancelAsync().ConfigureAwait(false); }
            catch (Exception cancelError) { throw new AggregateException(error, cancelError); }
            throw;
        }
        finally { Interlocked.Decrement(ref activeCount); }
    }

    async Task HandleAsync(TcpClient client, Guid id, CancellationToken token)
    {
        var traffic = new Traffic(id, Publish);
        var protocol = Protocol.Unknown;
        var phase = "handshake";
        string problem = null;
        bool observerFailed = false;
        Stream upstream = null;
        NetworkStream downstream = null;
        try
        {
            downstream = client.GetStream();
            var reader = new WireReader(downstream);
            var (process, processProblem) = FindClientProcess(client.Client, out var ancestors);
            Destination destination;
            HttpRequest http = null;
            using (var header = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                header.CancelAfter(HeaderTimeout);
                try
                {
                    var first = await reader.TakeAsync(1, header.Token, consume: false).ConfigureAwait(false);
                    if (first.Span[0] == 5)
                    {
                        protocol = Protocol.SocksGreeting;
                        await NegotiateSocksAsync(reader, downstream, header.Token).ConfigureAwait(false);
                        protocol = Protocol.SocksRequest;
                        destination = await ReadSocksAsync(reader, header.Token).ConfigureAwait(false);
                    }
                    else if (first.Span[0] < 0x20 || first.Span[0] >= 0x7f)
                    {
                        throw new ProxyFailure("protocol_unrecognized");
                    }
                    else
                    {
                        protocol = Protocol.Http;
                        http = ParseHttp(await reader.ReadDelimitedAsync(HeaderEnd, MaxHttpHeader,
                            "http_header_too_large", header.Token).ConfigureAwait(false));
                        destination = http.Destination;
                    }
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && header.IsCancellationRequested)
                {
                    throw new ProxyFailure("handshake_timeout", 408);
                }
            }

            traffic.Start(new ProxyRequest(destination.Host, destination.Port, process,
                ((IPEndPoint)client.Client.LocalEndPoint).Port) { ProcessAncestors = ancestors, FlowId = id }, processProblem);
            phase = "outbound_connect";
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(ConnectTimeout);
                try
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    upstream = await connect(traffic.Request, deadline.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
                {
                    throw new ProxyFailure("outbound_connect_timeout", 504, 6);
                }
            }
            if (upstream == null || !upstream.CanRead || !upstream.CanWrite)
                throw new ProxyFailure("outbound_stream_not_duplex", 502);

            phase = "handshake_reply";
            if (protocol == Protocol.SocksRequest)
                await downstream.WriteAsync(SocksReply(0, (upstream as NetworkStream)?.Socket.LocalEndPoint as IPEndPoint),
                    token).ConfigureAwait(false);
            else if (http.IsTunnel)
                await downstream.WriteAsync(HttpConnected, token).ConfigureAwait(false);

            phase = "relay";
            await RelayAsync(reader.ReadAsync, downstream, upstream, http, reader, traffic.Add, token).ConfigureAwait(false);
        }
        catch (ObserverFailure)
        {
            observerFailed = true;
            throw;
        }
        catch (Exception error) when (IsConnectionFailure(error))
        {
            // 连接和委托失败只发稳定分类，避免转出请求或凭据。
            problem = token.IsCancellationRequested && error is OperationCanceledException
                ? "listener_stopped" : Describe(phase, error);
            if (!token.IsCancellationRequested && downstream != null && phase is "handshake" or "outbound_connect")
                await ReplyFailureAsync(downstream, protocol, phase, error, token).ConfigureAwait(false);
        }
        finally
        {
            client.Dispose();
            if (upstream != null)
            {
                try { await upstream.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error) when (IsConnectionFailure(error))
                {
                    problem ??= Describe("outbound_dispose", error);
                }
            }
            if (!observerFailed) traffic.Close(problem);
        }
    }

    static async Task NegotiateSocksAsync(WireReader reader, Stream downstream, CancellationToken token)
    {
        var greeting = await reader.TakeAsync(2, token).ConfigureAwait(false);
        var methods = await reader.TakeAsync(greeting.Span[1], token).ConfigureAwait(false);
        bool noAuth = methods.Span.Contains((byte)0);
        await downstream.WriteAsync(new byte[] { 5, noAuth ? (byte)0 : (byte)255 }, token).ConfigureAwait(false);
        if (!noAuth)
            throw new ProxyFailure("socks_auth_unsupported");
    }

    static async Task<Destination> ReadSocksAsync(WireReader reader, CancellationToken token)
    {
        var header = await reader.TakeAsync(4, token).ConfigureAwait(false);
        if (header.Span[0] != 5 || header.Span[2] != 0)
            throw new ProxyFailure("socks_bad_request");
        if (header.Span[1] != 1)
            throw new ProxyFailure("socks_command_unsupported", socks: 7);

        string host;
        switch (header.Span[3])
        {
            case 1:
            case 4:
                var address = await reader.TakeAsync(header.Span[3] == 1 ? 4 : 16, token).ConfigureAwait(false);
                host = new IPAddress(address.Span).ToString();
                break;
            case 3:
                int size = (await reader.TakeAsync(1, token).ConfigureAwait(false)).Span[0];
                var name = await reader.TakeAsync(size, token).ConfigureAwait(false);
                if (!TryHost(Encoding.Latin1.GetString(name.Span), out host))
                    throw new ProxyFailure("socks_bad_domain", socks: 8);
                break;
            default:
                throw new ProxyFailure("socks_address_unsupported", socks: 8);
        }
        int port = BinaryPrimitives.ReadUInt16BigEndian((await reader.TakeAsync(2, token).ConfigureAwait(false)).Span);
        if (port == 0)
            throw new ProxyFailure("socks_bad_port");
        return new Destination(host, port);
    }

    static byte[] SocksReply(byte status, IPEndPoint bound = null)
    {
        // 委托返回封装流时没有可见的出站绑定地址。
        var bindAddress = bound?.Address ?? IPAddress.Any;
        if (bindAddress.IsIPv4MappedToIPv6) bindAddress = bindAddress.MapToIPv4();
        byte[] address = bindAddress.GetAddressBytes();
        var reply = new byte[6 + address.Length];
        reply[0] = 5;
        reply[1] = status;
        reply[3] = address.Length == 4 ? (byte)1 : (byte)4;
        address.CopyTo(reply, 4);
        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(4 + address.Length), (ushort)(bound?.Port ?? 0));
        return reply;
    }

    static async Task ReplyFailureAsync(Stream stream, Protocol protocol, string phase, Exception error,
        CancellationToken token)
    {
        byte[] reply;
        if (protocol == Protocol.Http)
        {
            int status = error is ProxyFailure failure ? failure.HttpStatus : phase == "handshake" ? 400 :
                error is UnauthorizedAccessException ? 403 :
                error is TimeoutException || SocketCode(error) == SocketError.TimedOut ? 504 : 502;
            string reason = status switch
            {
                403 => "Forbidden",
                408 => "Request Timeout",
                431 => "Request Header Fields Too Large",
                502 => "Bad Gateway",
                504 => "Gateway Timeout",
                _ => "Bad Request"
            };
            reply = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n");
        }
        else if (protocol == Protocol.SocksRequest)
        {
            int status = error is ProxyFailure failure ? failure.SocksStatus :
                error is UnauthorizedAccessException ? 2 : error is TimeoutException ? 6 : SocketCode(error) switch
            {
                SocketError.AccessDenied => 2,
                SocketError.NetworkUnreachable => 3,
                SocketError.HostUnreachable or SocketError.HostNotFound or SocketError.NoData => 4,
                SocketError.ConnectionRefused => 5,
                SocketError.TimedOut => 6,
                _ => 1
            };
            reply = SocksReply((byte)status);
        }
        else return;

        using var replyDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        replyDeadline.CancelAfter(TimeSpan.FromSeconds(2));
        try { await stream.WriteAsync(reply, replyDeadline.Token).ConfigureAwait(false); }
        catch (IOException) { }
        catch (OperationCanceledException) { }
    }

    static HttpRequest ParseHttp(ReadOnlyMemory<byte> block)
    {
        string[] lines = Encoding.Latin1.GetString(block.Span[..^4]).Split("\r\n", StringSplitOptions.None);
        string[] request = lines[0].Split(' ');
        if (request.Length != 3 || !IsToken(request[0]) || request[1].Length == 0 ||
            request[1].Any(c => c <= ' ' || c >= 0x7f || c is '#' or '\\') ||
            request[2] is not ("HTTP/1.0" or "HTTP/1.1"))
            throw new ProxyFailure("http_bad_request_line");

        string method = request[0], target = request[1], version = request[2];
        bool tunnel = method == "CONNECT";
        var headers = new List<(string Name, string Value)>();
        var removed = new HashSet<string>(HopHeaders, StringComparer.OrdinalIgnoreCase);
        string hostHeader = null;
        long? length = null;
        bool chunked = false;
        foreach (string line in lines.Skip(1))
        {
            var (name, value) = ParseField(line);
            switch (name.ToLowerInvariant())
            {
                case "host":
                    if (hostHeader != null)
                        throw new ProxyFailure("http_duplicate_host");
                    hostHeader = value;
                    break;
                case "content-length":
                    if (length.HasValue || !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture,
                            out long parsed) || parsed < 0)
                        throw new ProxyFailure("http_bad_content_length");
                    length = parsed;
                    break;
                case "transfer-encoding":
                    if (chunked || !value.Equals("chunked", StringComparison.OrdinalIgnoreCase) || version != "HTTP/1.1")
                        throw new ProxyFailure("http_bad_transfer_encoding");
                    chunked = true;
                    break;
                case "connection":
                case "proxy-connection":
                    foreach (string entry in value.Split(','))
                    {
                        string option = entry.Trim(' ', '\t');
                        if (!IsToken(option))
                            throw new ProxyFailure("http_bad_connection_header");
                        if (option.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                            option.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                            option.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                            throw new ProxyFailure("http_connection_framing");
                        removed.Add(option);
                    }
                    break;
                default:
                    headers.Add((name, value));
                    break;
            }
        }
        if ((chunked && length.HasValue) || (tunnel && (chunked || length.GetValueOrDefault() != 0)))
            throw new ProxyFailure("http_ambiguous_framing");
        if (hostHeader == null && version == "HTTP/1.1")
            throw new ProxyFailure("http_missing_host");

        if (tunnel)
        {
            var connectTarget = ParseAuthority(target, true);
            if (hostHeader != null && ParseAuthority(hostHeader, false, connectTarget.Port) != connectTarget)
                throw new ProxyFailure("http_host_mismatch");
            return new HttpRequest(connectTarget, null, 0, false);
        }

        Destination fromHost = hostHeader == null ? null : ParseAuthority(hostHeader, false);
        Destination destination;
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            int end = target.IndexOfAny(new[] { '/', '?' }, 7);
            destination = ParseAuthority(end < 0 ? target[7..] : target[7..end], false);
            target = end < 0 ? "/" : target[end] == '?' ? "/" + target[end..] : target[end..];
        }
        else if (target.StartsWith('/') || (method == "OPTIONS" && target == "*"))
        {
            destination = fromHost ?? throw new ProxyFailure("http_missing_host");
        }
        else throw new ProxyFailure("http_target_unsupported");

        if (fromHost != null && destination != fromHost)
            throw new ProxyFailure("http_host_mismatch");

        var forwarded = new StringBuilder().Append(method).Append(' ').Append(target).Append(' ')
            .Append(version).Append("\r\nHost: ");
        if (destination.Host.Contains(':'))
            forwarded.Append('[').Append(destination.Host).Append(']');
        else
            forwarded.Append(destination.Host);
        if (destination.Port != 80)
            forwarded.Append(':').Append(destination.Port.ToString(CultureInfo.InvariantCulture));
        forwarded.Append("\r\nConnection: close\r\n");
        if (length.HasValue)
            forwarded.Append("Content-Length: ").Append(length.Value.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        if (chunked)
            forwarded.Append("Transfer-Encoding: chunked\r\n");
        foreach (var (name, value) in headers)
            if (!removed.Contains(name))
                forwarded.Append(name).Append(": ").Append(value).Append("\r\n");
        return new HttpRequest(destination, Encoding.Latin1.GetBytes(forwarded.Append("\r\n").ToString()),
            length.GetValueOrDefault(), chunked);
    }

    static (string Name, string Value) ParseField(string line)
    {
        int colon = line.IndexOf(':');
        if (colon <= 0 || !IsToken(line[..colon]) ||
            line[(colon + 1)..].Any(c => c != '\t' && (c < ' ' || c == 0x7f)))
            throw new ProxyFailure("http_bad_header");
        return (line[..colon], line[(colon + 1)..].Trim(' ', '\t'));
    }

    static bool IsToken(string value) => value.Length != 0 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c == 0x60 || "!#$%&'*+-.^_|~".Contains(c));

    static Destination ParseAuthority(string authority, bool requirePort, int defaultPort = 80)
    {
        string host, portText = null;
        if (authority.StartsWith('['))
        {
            int close = authority.IndexOf(']');
            if (close <= 1 || authority.AsSpan(1, close - 1).Contains('%') ||
                !IPAddress.TryParse(authority.AsSpan(1, close - 1), out var address) ||
                address.AddressFamily != AddressFamily.InterNetworkV6)
                throw new ProxyFailure("http_bad_authority");
            host = address.ToString();
            if (close + 1 < authority.Length)
            {
                if (authority[close + 1] != ':')
                    throw new ProxyFailure("http_bad_authority");
                portText = authority[(close + 2)..];
            }
        }
        else
        {
            int colon = authority.IndexOf(':');
            if (!TryHost(colon < 0 ? authority : authority[..colon], out host))
                throw new ProxyFailure("http_bad_authority");
            if (colon >= 0) portText = authority[(colon + 1)..];
        }
        int port = defaultPort;
        if (portText == null && requirePort)
            throw new ProxyFailure("http_bad_port");
        if (portText != null)
        {
            if (!ushort.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed == 0)
                throw new ProxyFailure("http_bad_port");
            port = parsed;
        }
        return new Destination(host, port);
    }

    static bool TryHost(string value, out string host)
    {
        host = null;
        if (value.Length is 0 or > 254) return false;
        if (IPAddress.TryParse(value, out var ip))
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != value) return false;
            host = value;
            return true;
        }

        // DNS 绝对域名的尾点保留，以免改变委托的解析行为。
        string dns = value.EndsWith('.') ? value[..^1] : value;
        if (dns.Length > 253) return false;
        foreach (string label in dns.Split('.'))
        {
            if (label.Length is 0 or > 63 || !char.IsAsciiLetterOrDigit(label[0]) ||
                !char.IsAsciiLetterOrDigit(label[^1]) || label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                return false;
        }
        host = value.ToLowerInvariant();
        return true;
    }


    // 绝对地址 HTTP 也可发给普通源站；不能仅凭请求格式改变其原始目标。
    internal static bool IsExplicitProxyPrefix(ReadOnlySpan<byte> prefix) =>
        prefix.StartsWith("CONNECT "u8) ||
        prefix.Length >= 2 && prefix[0] == 5 && prefix[1] != 0 &&
            prefix.Length >= 2 + prefix[1];

    // 接管显式代理请求时复用入口协议解析，不能将旧代理地址当成网站目标。
    internal static async Task RelayProxyAsync(Stream downstream, ProxyRequest source,
        Func<ProxyRequest, CancellationToken, Task<Stream>> connect, Action<int, bool> count,
        CancellationToken token)
    {
        var reader = new WireReader(downstream);
        bool replied = false;
        string phase = "handshake";
        var protocol = Protocol.Unknown;
        try
        {
            HttpRequest http = null;
            Destination destination;
            using (var header = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                header.CancelAfter(HeaderTimeout);
                var first = await reader.TakeAsync(1, header.Token, consume: false).ConfigureAwait(false);
                if (first.Span[0] == 5)
                {
                    protocol = Protocol.SocksGreeting;
                    await NegotiateSocksAsync(reader, downstream, header.Token).ConfigureAwait(false);
                    protocol = Protocol.SocksRequest;
                    destination = await ReadSocksAsync(reader, header.Token).ConfigureAwait(false);
                }
                else
                {
                    protocol = Protocol.Http;
                    http = ParseHttp(await reader.ReadDelimitedAsync(HeaderEnd, MaxHttpHeader,
                        "http_header_too_large", header.Token).ConfigureAwait(false));
                    destination = http.Destination;
                }
            }
            var target = source with
            {
                Host = destination.Host, Port = destination.Port, OriginalAddress = null
            };
            phase = "outbound_connect";
            Stream connected;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(ConnectTimeout);
                connected = await connect(target, deadline.Token).ConfigureAwait(false);
            }
            await using var upstream = connected;
            if (protocol == Protocol.SocksRequest)
                await downstream.WriteAsync(SocksReply(0), token).ConfigureAwait(false);
            else if (http.IsTunnel)
                await downstream.WriteAsync(HttpConnected, token).ConfigureAwait(false);
            replied = true;
            await RelayAsync(reader.ReadAsync, downstream, upstream, http, reader, count, token).ConfigureAwait(false);
        }
        catch (Exception error) when (IsConnectionFailure(error))
        {
            if (!replied) await ReplyFailureAsync(downstream, protocol, phase, error, token).ConfigureAwait(false);
            throw;
        }
    }

    internal static Task RelayStreamAsync(Stream client, Stream upstream, Action<int, bool> count,
        CancellationToken cancellation) =>
        RelayAsync(client.ReadAsync, client, upstream, null, null, count, cancellation);

    static async Task RelayAsync(Func<Memory<byte>, CancellationToken, ValueTask<int>> readClient, Stream client,
        Stream upstream, HttpRequest http, WireReader reader, Action<int, bool> count, CancellationToken token)
    {
        bool tunnel = http == null || http.IsTunnel;
        int upstreamEof = 0;
        using var relay = CancellationTokenSource.CreateLinkedTokenSource(token);
        var upload = RunLegAsync("upload", async () =>
        {
            if (tunnel)
            {
                try { await PumpAsync(readClient, upstream, count, true, relay.Token).ConfigureAwait(false); }
                catch (ProxyFailure error) when (error.Code == "client_read_reset" && Volatile.Read(ref upstreamEof) != 0)
                {
                    // 上游 EOF 已被观察到，记录随后到达的来源侧 RST。
                    throw new ProxyFailure("upstream_eof_then_client_reset");
                }
                await ShutdownWriteAsync(upstream, relay.Token).ConfigureAwait(false);
            }
            else
                await SendHttpAsync(reader, upstream, http, count, relay.Token).ConfigureAwait(false);
        });
        var download = RunLegAsync("download", async () =>
        {
            await PumpAsync(upstream.ReadAsync, client, count, false, relay.Token).ConfigureAwait(false);
            Volatile.Write(ref upstreamEof, 1);
            await ShutdownWriteAsync(client, relay.Token).ConfigureAwait(false);
        });

        var first = await Task.WhenAny(upload, download).ConfigureAwait(false);
        if (!first.IsCompletedSuccessfully || (!tunnel && first == download))
            await relay.CancelAsync().ConfigureAwait(false);
        try { await Task.WhenAll(upload, download).ConfigureAwait(false); }
        catch (ProxyFailure) when (first.IsFaulted)
        {
            // 两侧都已结束，保留触发取消的转发故障。
            await first.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!tunnel && download.IsCompletedSuccessfully && !token.IsCancellationRequested)
        {
            // 源站可能不等完整请求体就返回最终响应并关闭连接。
        }
    }

    static async Task RunLegAsync(string phase, Func<Task> action)
    {
        try { await action().ConfigureAwait(false); }
        catch (Exception error) when (IsConnectionFailure(error) && error is not (ProxyFailure or OperationCanceledException))
        {
            throw new ProxyFailure(Describe(phase, error));
        }
    }

    static async ValueTask ShutdownWriteAsync(Stream stream, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (stream)
        {
            case IWriteHalfClose duplex:
                await duplex.ShutdownWriteAsync(token).ConfigureAwait(false);
                break;
            case NetworkStream network:
                network.Socket.Shutdown(SocketShutdown.Send);
                break;
            case SslStream tls:
                await tls.ShutdownAsync().WaitAsync(token).ConfigureAwait(false);
                break;
            default:
                throw new ProxyFailure("upstream_half_close_unsupported");
        }
    }

    static async Task PumpAsync(Func<Memory<byte>, CancellationToken, ValueTask<int>> read, Stream destination,
        Action<int, bool> count, bool upload, CancellationToken token)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            while (true)
            {
                int length;
                try { length = await read(buffer, token).ConfigureAwait(false); }
                catch (Exception error) when (IsConnectionFailure(error) && error is not (ProxyFailure or OperationCanceledException))
                {
                    throw new ProxyFailure(Describe(upload ? "client_read" : "upstream_read", error));
                }
                if (length == 0) break;
                await WriteAsync(destination, buffer.AsMemory(0, length), count, upload, token).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    static async Task SendHttpAsync(WireReader reader, Stream upstream, HttpRequest http, Action<int, bool> count,
        CancellationToken token)
    {
        await WriteAsync(upstream, http.Header, count, true, token).ConfigureAwait(false);
        if (!http.Chunked && http.Length == 0) return;

        byte[] buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            if (!http.Chunked)
            {
                await CopyBodyAsync(reader, upstream, buffer, http.Length, count, token).ConfigureAwait(false);
                return;
            }

            while (true)
            {
                string line = await ReadHttpLineAsync(reader, MaxChunkLine, token).ConfigureAwait(false);
                int semicolon = line.IndexOf(';');
                string size = semicolon < 0 ? line : line[..semicolon].TrimEnd(' ', '\t');
                if (!long.TryParse(size, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long length) ||
                    length < 0)
                    throw new ProxyFailure("http_bad_chunk_size");
                if (length == 0)
                {
                    await DiscardTrailersAsync(reader, token).ConfigureAwait(false);
                    // 只发送新连接的分块边界；扩展和尾部字段不跨连接转发。
                    await WriteAsync(upstream, LastChunk, count, true, token).ConfigureAwait(false);
                    return;
                }

                await WriteAsync(upstream, Encoding.ASCII.GetBytes(length.ToString("x", CultureInfo.InvariantCulture) + "\r\n"),
                    count, true, token).ConfigureAwait(false);
                await CopyBodyAsync(reader, upstream, buffer, length, count, token).ConfigureAwait(false);
                await ReadHttpLineAsync(reader, 2, token).ConfigureAwait(false);
                await WriteAsync(upstream, LineEnd, count, true, token).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    static async Task DiscardTrailersAsync(WireReader reader, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HeaderTimeout);
        int remaining = MaxTrailers;
        try
        {
            string line;
            while ((line = await ReadHttpLineAsync(reader, Math.Min(remaining, MaxChunkLine), deadline.Token)
                    .ConfigureAwait(false)).Length != 0)
            {
                remaining -= line.Length + 2;
                var (name, _) = ParseField(line);
                if (name.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) || HopHeaders.Contains(name))
                    throw new ProxyFailure("http_bad_trailer");
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProxyFailure("http_chunk_metadata_timeout");
        }
    }

    static async Task<string> ReadHttpLineAsync(WireReader reader, int limit, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HeaderTimeout);
        try
        {
            var block = await reader.ReadDelimitedAsync(LineEnd, limit, "http_chunk_metadata_invalid",
                deadline.Token).ConfigureAwait(false);
            string line = Encoding.Latin1.GetString(block.Span[..^2]);
            if (line.Any(c => c != '\t' && (c < ' ' || c == 0x7f)))
                throw new ProxyFailure("http_bad_chunk_metadata");
            return line;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new ProxyFailure("http_chunk_metadata_timeout");
        }
    }

    static async Task CopyBodyAsync(WireReader reader, Stream upstream, byte[] buffer, long length,
        Action<int, bool> add, CancellationToken token)
    {
        while (length > 0)
        {
            int count = await reader.ReadAsync(buffer.AsMemory(0, (int)Math.Min(length, buffer.Length)), token)
                .ConfigureAwait(false);
            if (count == 0) throw new ProxyFailure("http_incomplete_body");
            await WriteAsync(upstream, buffer.AsMemory(0, count), add, true, token).ConfigureAwait(false);
            length -= count;
        }
    }

    static async ValueTask WriteAsync(Stream destination, ReadOnlyMemory<byte> bytes, Action<int, bool> count, bool upload,
        CancellationToken token)
    {
        try { await destination.WriteAsync(bytes, token).ConfigureAwait(false); }
        catch (Exception error) when (IsConnectionFailure(error) && error is not (ProxyFailure or OperationCanceledException))
        {
            throw new ProxyFailure(Describe(upload ? "upstream_write" : "client_write", error));
        }
        count(bytes.Length, upload);
    }

    static bool IsConnectionFailure(Exception error) => error is IOException or SocketException or
        AuthenticationException or OperationCanceledException or InvalidDataException or UnauthorizedAccessException or TimeoutException;

    internal static string FailureCode(Exception error) => Describe("transport", error);

    internal static bool IsUniVpnOutletUnavailableCode(string code) =>
        code is "univpn_certificate_pending" or "univpn_account_not_authenticated";

    static string Describe(string phase, Exception error) => error switch
    {
        ProxyFailure failure => failure.Code,
        UniVpnOutletUnavailableException unavailable => unavailable.CertificatePending
            ? "univpn_certificate_pending" : "univpn_account_not_authenticated",
        OperationCanceledException => phase + "_cancelled",
        EndOfStreamException => phase + "_eof",
        AuthenticationException => phase + "_tls",
        TimeoutException => phase + "_timeout",
        UnauthorizedAccessException => phase + "_denied",
        InvalidDataException => phase + "_invalid_response",
        _ => SocketCode(error) switch
        {
            SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => phase + "_dns",
            SocketError.ConnectionRefused => phase + "_refused",
            SocketError.ConnectionReset => phase + "_reset",
            SocketError.ConnectionAborted => phase + "_aborted",
            SocketError.AccessDenied => phase + "_denied",
            SocketError.HostUnreachable or SocketError.NetworkUnreachable => phase + "_unreachable",
            SocketError.TimedOut => phase + "_timeout",
            _ => phase + (error is IOException or SocketException ? "_io" : "_failed")
        }
    };

    static SocketError? SocketCode(Exception error) => (error as SocketException ??
        (error as IOException)?.InnerException as SocketException)?.SocketErrorCode;

    void Publish(ProxyStreamEvent update)
    {
        try { observe(update); }
        catch (Exception error) { throw new ObserverFailure(error); }
    }

    sealed class ObserverFailure(Exception cause) : InvalidOperationException("连接监测回调违反内部契约。", cause) { }

    internal static (string Name, string Problem) FindClientProcess(Socket socket) => FindClientProcess(socket, out _);

    static (string Name, string Problem) FindClientProcess(Socket socket, out string[] ancestors)
    {
        ancestors = [];
        if (!OperatingSystem.IsWindows()) return (null, "process_table_unsupported");
        var client = (IPEndPoint)socket.RemoteEndPoint;
        var proxy = (IPEndPoint)socket.LocalEndPoint;
        if (client.Address.IsIPv4MappedToIPv6 && proxy.Address.IsIPv4MappedToIPv6)
        {
            client = new IPEndPoint(client.Address.MapToIPv4(), client.Port);
            proxy = new IPEndPoint(proxy.Address.MapToIPv4(), proxy.Port);
        }
        if (client.AddressFamily != proxy.AddressFamily) return (null, "process_tuple_family_mismatch");

        bool ipv6 = client.AddressFamily == AddressFamily.InterNetworkV6;
        int family = (int)client.AddressFamily;
        int rowSize = ipv6 ? 56 : 24;
        int localAddress = ipv6 ? 0 : 4, localPort = ipv6 ? 20 : 8;
        int remoteAddress = ipv6 ? 24 : 12, remotePort = ipv6 ? 44 : 16;
        var clientIp = client.Address.GetAddressBytes();
        var proxyIp = proxy.Address.GetAddressBytes();
        const int ownerPidConnections = 4, insufficientBuffer = 122;
        int size = 0;
        byte[] bytes = null;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            uint result = GetExtendedTcpTable(bytes, ref size, false, family, ownerPidConnections, 0);
            if (result == insufficientBuffer && size >= 4)
            {
                bytes = new byte[size];
                continue;
            }
            if (result != 0) return (null, result == 5 ? "process_table_denied" : "process_table_failed");
            if (bytes == null || size < 4 || size > bytes.Length) return (null, "process_table_invalid");
            uint rows = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (rows > (size - 4) / rowSize) return (null, "process_table_invalid");

            // 查调用方持有的连接：表内本地端是客户端，远端是监听器。
            for (int i = 0; i < rows; i++)
            {
                var row = bytes.AsSpan(4 + i * rowSize, rowSize);
                uint pid = BinaryPrimitives.ReadUInt32LittleEndian(row[(rowSize - 4)..]);
                if (pid != 0 && row.Slice(localAddress, clientIp.Length).SequenceEqual(clientIp) &&
                    BinaryPrimitives.ReadUInt16BigEndian(row[localPort..]) == client.Port &&
                    row.Slice(remoteAddress, proxyIp.Length).SequenceEqual(proxyIp) &&
                    BinaryPrimitives.ReadUInt16BigEndian(row[remotePort..]) == proxy.Port &&
                    (!ipv6 || (BinaryPrimitives.ReadUInt32BigEndian(row[16..]) == client.Address.ScopeId &&
                        BinaryPrimitives.ReadUInt32BigEndian(row[40..]) == proxy.Address.ScopeId)))
                {
                    var identity = ReadProcessImage(pid);
                    if (identity.Name != null) ancestors = NativeProcessTree.Ancestors(checked((int)pid));
                    return identity;
                }
            }
            return (null, "process_connection_not_found");
        }
        return (null, "process_table_changed");
    }

    static (string Name, string Problem) ReadProcessImage(uint pid)
    {
        const uint queryLimitedInformation = 0x1000;
        using var handle = OpenProcess(queryLimitedInformation, false, pid);
        if (handle.IsInvalid)
            return (null, ProcessProblem(Marshal.GetLastPInvokeError()));

        var path = new StringBuilder(1024);
        int length = path.Capacity;
        if (!QueryFullProcessImageName(handle, 0, path, ref length))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != 122) return (null, ProcessProblem(error));
            path.EnsureCapacity(32768);
            length = path.Capacity;
            if (!QueryFullProcessImageName(handle, 0, path, ref length))
                return (null, ProcessProblem(Marshal.GetLastPInvokeError()));
        }
        return (Path.GetFileName(path.ToString()), null);
    }

    static string ProcessProblem(int error) => error switch
    {
        5 => "process_access_denied",
        6 or 87 or 1168 => "process_exited",
        _ => "process_query_failed"
    };

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    static extern uint GetExtendedTcpTable([Out] byte[] table, ref int size, [MarshalAs(UnmanagedType.Bool)] bool order,
        int ipVersion, int tableClass, uint reserved);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref int size);

    enum Protocol { Unknown, Http, SocksGreeting, SocksRequest }

    sealed record Destination(string Host, int Port);

    sealed record HttpRequest(Destination Destination, byte[] Header, long Length, bool Chunked)
    {
        public bool IsTunnel => Header == null;
    }

    sealed class ProxyFailure(string code, int http = 400, byte socks = 1) : IOException(code)
    {
        public string Code => Message;
        public int HttpStatus => http;
        public byte SocksStatus => socks;
    }

    sealed class Traffic(Guid id, Action<ProxyStreamEvent> emit)
    {
        readonly object events = new();
        long uploaded, downloaded;
        public ProxyRequest Request { get; private set; }

        public void Start(ProxyRequest request, string problem)
        {
            Request = request;
            emit(new ProxyStreamEvent(id, Request, 0, 0, false, problem));
        }

        public void Add(int count, bool upload)
        {
            lock (events)
            {
                if (upload) uploaded += count;
                else downloaded += count;
                emit(new ProxyStreamEvent(id, Request, uploaded, downloaded, false, null));
            }
        }

        // 解析失败还没有目标，终态事件的 Request 为空。
        public void Close(string problem) => emit(new ProxyStreamEvent(id, Request, uploaded, downloaded, true, problem));
    }

    sealed class WireReader(Stream stream)
    {
        readonly byte[] buffer = new byte[MaxHttpHeader];
        int start, end;

        public async ValueTask<ReadOnlyMemory<byte>> TakeAsync(int count, CancellationToken token, bool consume = true)
        {
            token.ThrowIfCancellationRequested();
            while (end - start < count)
                await ReadMoreAsync(token).ConfigureAwait(false);
            return Slice(count, consume);
        }

        public async ValueTask<ReadOnlyMemory<byte>> ReadDelimitedAsync(byte[] delimiter, int limit,
            string tooLarge, CancellationToken token)
        {
            int scan = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int available = Math.Min(end - start, limit);
                if (available >= delimiter.Length)
                {
                    int index = buffer.AsSpan(start + scan, available - scan).IndexOf(delimiter);
                    if (index >= 0) return Slice(scan + index + delimiter.Length, true);
                    scan = available - delimiter.Length + 1;
                }
                if (available == limit) throw new ProxyFailure(tooLarge, 431);
                await ReadMoreAsync(token).ConfigureAwait(false);
            }
        }

        public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(destination.Length, end - start);
            if (count == 0) return stream.ReadAsync(destination, token);
            Slice(count, true).CopyTo(destination);
            return ValueTask.FromResult(count);
        }

        ReadOnlyMemory<byte> Slice(int count, bool consume)
        {
            var result = buffer.AsMemory(start, count);
            if (consume) start += count;
            return result;
        }

        async ValueTask ReadMoreAsync(CancellationToken token)
        {
            if (end == buffer.Length || start == end)
            {
                buffer.AsSpan(start, end - start).CopyTo(buffer);
                end -= start;
                start = 0;
            }
            int count = await stream.ReadAsync(buffer.AsMemory(end), token).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException();
            end += count;
        }
    }
}
