using System.Buffers.Binary;
using System.Buffers;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace RoutingStudio;

// 依据公开 Legacy 线格式独立实现，不嵌入第三方客户端或业务核心。
// https://github.com/NixaVulpi/UniSpoke/blob/main/docs/protocol.md
internal static class UniVpnLegacyProtocol
{
    internal const ushort Data = 2, RequestAddress = 3, Acl = 6, Keepalive = 7, Revoked = 8;
    internal readonly record struct Frame(ushort Command, byte[] Payload);

    internal static async Task<uint> AuthenticateAsync(Stream tls, UniVpnConnectionOptions options,
        string password, CancellationToken cancellation)
    {
        byte[] request = BuildLogin(options, password);
        password = null;
        try { await tls.WriteAsync(request, cancellation).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(request); }

        byte[] response = new byte[48];
        try
        {
            await tls.ReadExactlyAsync(response.AsMemory(0, 8), cancellation).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32BigEndian(response) != 0xf0f0f0f0)
                throw new NotSupportedException("UniVPN 旧版网关未返回受支持的登录结果。");
            if (BinaryPrimitives.ReadInt32BigEndian(response.AsSpan(4)) < 0)
                throw new AuthenticationException("UniVPN 网关拒绝认证，或需要额外的认证步骤。");
            await tls.ReadExactlyAsync(response.AsMemory(8), cancellation).ConfigureAwait(false);
            uint session = BinaryPrimitives.ReadUInt32BigEndian(response.AsSpan(44));
            if (session is 0 or uint.MaxValue)
                throw new AuthenticationException("UniVPN 网关未返回受支持的认证结果。");
            // 登录回应以连接关闭结束，可能长于 UID 所在的前 48 字节。
            // 必须读完后再关闭；提前丢弃未读数据可能让 TCP 复位并使网关撤销刚建立的会话。
            byte[] tail = new byte[4096];
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                int total = response.Length, count;
                while ((count = await tls.ReadAsync(tail, deadline.Token).ConfigureAwait(false)) != 0)
                {
                    total += count;
                    if (total > 65536) throw new InvalidDataException("UniVPN 登录回应过长。");
                }
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new TimeoutException("UniVPN 登录回应未在限定时间内结束。");
            }
            finally { CryptographicOperations.ZeroMemory(tail); }
            return session;
        }
        finally { CryptographicOperations.ZeroMemory(response); }
    }

    private static byte[] BuildLogin(UniVpnConnectionOptions options, string password)
    {
        // 旧版设备要求 GET；请求仅在经验证的 TLS 流中发送，绝不交给 HTTP 日志或重定向处理。
        string mac = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(options.Username + "\0" + options.Host)))[..12];
        string authority = new UriBuilder("https", options.Host, options.Port).Uri.Authority;
        return Encoding.ASCII.GetBytes("GET /netextension/netextensionlogin.html?SelectLanguage=0&UserName=" +
            Uri.EscapeDataString(options.Username) + "&Password=" + Uri.EscapeDataString(password) +
            "&MacAddress=" + mac + "&SVN_Seco_AaA=1 HTTP/1.1\r\n" +
            "Accept: */*\r\nAccept-Language: zh-cn\r\n" +
            "User-Agent: Mozilla/4.0 (compatible; MSIE 6.0; NT 5.1; SV1)\r\n" +
            "OS=Windows64\r\nHost: " + authority + "\r\nConnection: close\r\n\r\n");
    }

    internal static async Task<UniVpnProtocol.AddressAssignment> RequestLeaseAsync(
        Stream stream, uint session, CancellationToken cancellation)
    {
        await WriteFrameAsync(stream, session, Acl, new byte[4], cancellation).ConfigureAwait(false);
        // ACL 回包存在两种长度字节序。顺序发送两个独立请求，以后续 REQVIP 的真实帧边界消除歧义，
        // 不能用“长度是否超过 4096”猜测，否则短 ACL 会被误读成几千字节并一直等到网关关闭。
        await WriteFrameAsync(stream, session, RequestAddress, ReadOnlyMemory<byte>.Empty, cancellation).ConfigureAwait(false);
        byte[] header = new byte[16];
        await stream.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
        if (HasHeader(header, Revoked)) throw new AuthenticationException("UniVPN 网关已撤销会话。");
        if (!HasHeader(header, Acl)) throw new InvalidDataException("UniVPN 网关未返回有效的访问策略响应。");
        int big = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(14));
        int little = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14));
        int shorter = Math.Min(big, little), longer = Math.Max(big, little);
        byte[] boundary = new byte[longer + 16];
        try
        {
            await stream.ReadExactlyAsync(boundary.AsMemory(0, shorter + 16), cancellation).ConfigureAwait(false);
            int offset = shorter;
            if (HasHeader(boundary.AsSpan(offset, 16), Revoked))
                throw new AuthenticationException("UniVPN 网关已撤销会话。");
            if (!IsLeaseHeader(boundary.AsSpan(offset, 16)) && shorter != longer)
            {
                await stream.ReadExactlyAsync(boundary.AsMemory(shorter + 16, longer - shorter), cancellation).ConfigureAwait(false);
                offset = longer;
            }
            if (HasHeader(boundary.AsSpan(offset, 16), Revoked))
                throw new AuthenticationException("UniVPN 网关已撤销会话。");
            if (!IsLeaseHeader(boundary.AsSpan(offset, 16)))
                throw new InvalidDataException("UniVPN 访问策略与地址分配响应的帧边界无效。");
            int size = BinaryPrimitives.ReadUInt16BigEndian(boundary.AsSpan(offset + 14));
            byte[] lease = new byte[size];
            try
            {
                await stream.ReadExactlyAsync(lease, cancellation).ConfigureAwait(false);
                return ParseLease(lease);
            }
            finally { CryptographicOperations.ZeroMemory(lease); }
        }
        finally { CryptographicOperations.ZeroMemory(boundary); }
    }

    private static bool HasHeader(ReadOnlySpan<byte> header, ushort command) =>
        BinaryPrimitives.ReadUInt32BigEndian(header) == 0xfefcefbe &&
        BinaryPrimitives.ReadUInt32BigEndian(header[4..]) == 0xc192a4d6 &&
        BinaryPrimitives.ReadUInt16BigEndian(header[12..]) == command;

    private static bool IsLeaseHeader(ReadOnlySpan<byte> header) => HasHeader(header, RequestAddress) &&
        BinaryPrimitives.ReadUInt16BigEndian(header[14..]) >= 188;

    internal static async Task<Frame> ReadFrameAsync(Stream stream, CancellationToken cancellation)
    {
        byte[] header = new byte[16];
        await stream.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
        if (BinaryPrimitives.ReadUInt32BigEndian(header) != 0xfefcefbe ||
            BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4)) != 0xc192a4d6)
            throw new InvalidDataException("UniVPN 旧版帧头无效。");
        ushort command = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(12));
        int size = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(14));
        // 已知旧版 ACL 回包的长度使用小端，其他消息仍使用网络字节序。
        if (command == Acl && size > 4096 && BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14)) <= 4096)
            size = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14));
        byte[] payload = new byte[size];
        try
        {
            await stream.ReadExactlyAsync(payload, cancellation).ConfigureAwait(false);
            return new(command, payload);
        }
        catch { CryptographicOperations.ZeroMemory(payload); throw; }
    }

    internal static async Task WriteFrameAsync(Stream stream, uint session, ushort command,
        ReadOnlyMemory<byte> payload, CancellationToken cancellation)
    {
        if (payload.Length > ushort.MaxValue) throw new ArgumentException("UniVPN 帧负载过长。");
        int size = 16 + payload.Length;
        byte[] frame = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            BinaryPrimitives.WriteUInt32BigEndian(frame, 0xfefcefbe);
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), 0xc192a4d6);
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8), session);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(12), command);
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(14), (ushort)payload.Length);
            payload.CopyTo(frame.AsMemory(16));
            // 完整短帧一次交给 TLS，避免主动把头和负载拆成独立记录。
            await stream.WriteAsync(frame.AsMemory(0, size), cancellation).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frame.AsSpan(0, size));
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    internal static UniVpnProtocol.AddressAssignment ParseLease(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 188) throw new InvalidDataException("UniVPN 旧版地址分配不完整。");
        if (payload[0] is 0 or 127 or >= 224) throw new InvalidDataException("UniVPN 分配的 IPv4 地址无效。");
        int prefix = Prefix(payload[4..8]);
        uint count = BinaryPrimitives.ReadUInt32BigEndian(payload[184..]);
        if (count > 1024 || payload.Length < 188 + 12 * count)
            throw new InvalidDataException("UniVPN 旧版分流路由不完整。");
        var routes = new List<IPNetwork>((int)count);
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> entry = payload.Slice(188 + 12 * i, 12);
            int bits = Prefix(entry[4..8]);
            uint ip = BinaryPrimitives.ReadUInt32BigEndian(entry);
            uint host = bits == 0 ? uint.MaxValue : uint.MaxValue >> bits;
            if ((ip & host) != 0) throw new InvalidDataException("UniVPN 分流路由不是网络地址。");
            routes.Add(new IPNetwork(new IPAddress(entry[..4]), bits));
        }
        var dns = new List<IPAddress>(3);
        for (int i = 0; i < 3; i++)
        {
            ReadOnlySpan<byte> address = payload.Slice(160 + 4 * i, 4);
            if (BinaryPrimitives.ReadUInt32BigEndian(address) != 0) dns.Add(new IPAddress(address));
        }
        return new(new IPAddress(payload[..4]), prefix, routes.ToArray(), dns.ToArray());
    }

    private static int Prefix(ReadOnlySpan<byte> mask)
    {
        uint bits = BinaryPrimitives.ReadUInt32BigEndian(mask);
        uint host = ~bits;
        if ((host & (host + 1)) != 0) throw new InvalidDataException("UniVPN IPv4 掩码不连续。");
        return System.Numerics.BitOperations.PopCount(bits);
    }
}
