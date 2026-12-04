using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RoutingStudio;

internal record IpProbeResult(string Ip, string Error, string Source);

internal static class ExitIpDetection
{
    private const string TraceSource = "https://www.cloudflare.com/cdn-cgi/trace";
    private const int MaxResponseBytes = 4096;
    private const string TimeoutError = "检测服务超时";
    private static readonly TimeSpan SourceTimeout = TimeSpan.FromSeconds(2);
    private static readonly string[] Sources =
    [
        "https://api.ipify.org/",
        TraceSource,
        "https://checkip.amazonaws.com/"
    ];

    internal static async Task<IpProbeResult> ReadAsync(int port, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (port is < 0 or > IPEndPoint.MaxPort)
            throw new ArgumentOutOfRangeException(nameof(port));

        using var client = new HttpClient(CreateHandler(port)) { Timeout = Timeout.InfiniteTimeSpan };

        IpProbeResult result = null;
        foreach (string source in Sources)
        {
            cancellation.ThrowIfCancellationRequested();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(SourceTimeout);

            try
            {
                result = await ReadSourceAsync(client, source, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                result = new(null, TimeoutError, source);
            }
            catch (HttpRequestException error)
            {
                string issue = error.HttpRequestError switch
                {
                    HttpRequestError.NameResolutionError => "检测服务域名解析失败",
                    HttpRequestError.SecureConnectionError => "检测服务 TLS 握手或证书校验失败",
                    HttpRequestError.ProxyTunnelError => "代理隧道建立失败",
                    HttpRequestError.InvalidResponse or HttpRequestError.HttpProtocolError => "检测服务 HTTP 响应无效",
                    HttpRequestError.ResponseEnded => "检测服务响应提前中断",
                    _ when error.GetBaseException() is SocketException socket => DescribeSocketError(socket, port),
                    _ => "检测服务 HTTP 请求失败"
                };
                result = new(null, issue, source);
            }
            catch (IOException error)
            {
                string issue = error is HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded }
                    ? "检测服务响应提前中断"
                    : error.GetBaseException() is SocketException socket
                        ? DescribeSocketError(socket, port)
                        : "检测服务响应读取失败";
                result = new(null, issue, source);
            }

            if (deadline.IsCancellationRequested)
                result = new(null, TimeoutError, source);
            if (result.Error == null)
                break;
        }

        // 所有来源都失败时，错误类别与最后尝试的 URL 对应。
        cancellation.ThrowIfCancellationRequested();
        return result;
    }

    internal static SocketsHttpHandler CreateHandler(int port) => new()
    {
        UseProxy = port != 0,
        Proxy = port == 0 ? null : new WebProxy("127.0.0.1", port),
        ConnectCallback = port == 0 ? ConnectDirectAsync : null,
        AllowAutoRedirect = false,
        UseCookies = false,
        MaxResponseHeadersLength = 16,
        MaxResponseDrainSize = 0
    };

    private static async ValueTask<Stream> ConnectDirectAsync(SocketsHttpConnectionContext context, CancellationToken cancellation)
    {
        var destination = context.DnsEndPoint;
        var socket = await NativeEgress.ConnectAsync(destination.Host, destination.Port, allowIpv6: true, cancellation)
            .ConfigureAwait(false);
        return new NetworkStream(socket, ownsSocket: true);
    }

    private static async Task<IpProbeResult> ReadSourceAsync(HttpClient client, string source, CancellationToken cancellation)
    {
        using var response = await client.GetAsync(source, HttpCompletionOption.ResponseHeadersRead, cancellation)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return new(null, $"检测服务返回 HTTP {(int)response.StatusCode}", source);
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
            return new(null, "检测服务响应超过大小限制", source);

        using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        byte[] buffer = new byte[MaxResponseBytes + 1];
        int count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, cancellation).ConfigureAwait(false);
        if (count > MaxResponseBytes)
            return new(null, "检测服务响应超过大小限制", source);

        string ip = ParseIp(Encoding.UTF8.GetString(buffer, 0, count), source == TraceSource);
        return ip == null ? new(null, "检测服务未返回有效 IP", source) : new(ip, null, source);
    }

    private static string ParseIp(string response, bool trace)
    {
        if (trace)
        {
            using var lines = new StringReader(response);
            string field;
            do { field = lines.ReadLine(); }
            while (field != null && !field.StartsWith("ip=", StringComparison.Ordinal));
            if (field == null)
                return null;
            response = field[3..];
        }

        string value = response.Trim();
        if (value.AsSpan().IndexOfAnyExcept("0123456789abcdefABCDEF:.".AsSpan()) >= 0 ||
            !IPAddress.TryParse(value, out var address))
            return null;

        // IPAddress 允许缩写和非十进制 IPv4；服务应返回标准点分十进制地址。
        string ip = address.ToString();
        return address.AddressFamily == AddressFamily.InterNetwork && ip != value ? null : ip;
    }

    private static string DescribeSocketError(SocketException error, int port) => error.SocketErrorCode switch
    {
        SocketError.ConnectionReset => "检测连接被重置",
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => "检测连接域名解析失败",
        SocketError.ConnectionRefused => port == 0 ? "检测服务拒绝连接" : "本地代理拒绝连接",
        SocketError.NetworkUnreachable or SocketError.HostUnreachable => "检测连接的目标不可达",
        SocketError.TimedOut => "检测连接超时",
        _ => "检测连接失败"
    };
}
