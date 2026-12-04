using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RoutingStudio;

public static class UniVpnProtocolChecks
{
    private static readonly byte[] FakeSession = Convert.FromHexString(
        "0102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F20");
    private static readonly byte[] Packet = Convert.FromHexString(
        "450000140000000040010000C0000201C0000202");

    public static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken ct = timeout.Token;
        await VerifyTranscriptsAsync(ct);
        await VerifyRejectionsAsync(ct);
        await VerifyPhysicalDialRejectsLocalFallbackAsync(ct);
        await VerifyTlsFailureAsync(ct);
    }

    private static async Task VerifyTranscriptsAsync(CancellationToken ct)
    {
        var options = new UniVpnConnectionOptions("127.0.0.1", 443, "u", "realm", "gateway.test");
        using var control = new Transcript(
            "C192A4D60100000400000000",
            "C192A4D60101000D00000001000000000002000101",
            "C192A4D60101002C000000000000000000030020" + Convert.ToHexString(FakeSession),
            "C192A4D6010300160000000000010005C00002091800060005C633640018");
        int prompts = 0;
        byte[] token = await UniVpnProtocol.AuthenticateAsync(control, options, "p&+%", _ =>
        {
            prompts++;
            return Task.FromResult("123456");
        }, ct);
        try
        {
            Check(prompts == 1, "验证码只请求一次");
            var assignment = await UniVpnProtocol.RequestAddressAsync(control, token, ct);
            Check(assignment.Address.Equals(IPAddress.Parse("192.0.2.9")) && assignment.PrefixLength == 24,
                "已分配地址及前缀");
            Check(assignment.Routes.Length == 1 && assignment.Routes[0].ToString() == "198.51.100.0/24",
                "已下发路由");
            await UniVpnProtocol.WriteKeepaliveAsync(control, token, 123, ct);

            using MemoryStream wire = control.OpenWritten();
            byte[] hello = new byte[340];
            await wire.ReadExactlyAsync(hello, ct);
            Check(hello.AsSpan(0, 16).SequenceEqual(Convert.FromHexString("FEFCEFBEC192A4D600000000001D0144")) &&
                hello.AsSpan(16, 64).IndexOfAnyExcept((byte)0) == -1 &&
                Encoding.UTF8.GetString(hello, 80, 5) == "realm" &&
                hello.AsSpan(85, 251).IndexOfAnyExcept((byte)0) == -1 &&
                hello.AsSpan(336).SequenceEqual(new byte[] { 0, 1, 0, 0 }), "FirstConnect 格式");
            byte[] auth = await ReadWireAsync(wire, 0x01, ct);
            Check(Encoding.UTF8.GetString(auth, 0, 5) == "realm" &&
                auth.AsSpan(260, 10).SequenceEqual(Convert.FromHexString("0001000275000002000B")) &&
                auth.AsSpan(270, 11).SequenceEqual(Encoding.ASCII.GetBytes("p%26%2B%25\0")) &&
                auth.AsSpan(281, 4).SequenceEqual(Convert.FromHexString("0003000E")), "认证字段和转义");
            byte[] otp = await ReadWireAsync(wire, 0x02, ct);
            Check(otp.Length == 33 && otp[0] == 1 && Encoding.ASCII.GetString(otp, 1, 6) == "123456" &&
                otp.AsSpan(7).IndexOfAnyExcept((byte)0) == -1, "验证码布局");
            CryptographicOperations.ZeroMemory(auth);
            CryptographicOperations.ZeroMemory(otp);
            Check((await ReadWireAsync(wire, 0x03, ct)).AsSpan().SequenceEqual(FakeSession), "地址请求令牌");
            byte[] alive = await ReadWireAsync(wire, 0x06, ct);
            Check(alive.AsSpan(0, 32).SequenceEqual(FakeSession) &&
                BinaryPrimitives.ReadUInt32BigEndian(alive.AsSpan(32)) == 123, "控制保活布局");
            Check(wire.Position == wire.Length, "没有多余控制报文");

            string packetFrame = "C192A4D60166001C0000000000000000" + Convert.ToHexString(Packet);
            using var data = new Transcript("C192A4D60164000100", "C192A4D601650000", packetFrame);
            await UniVpnProtocol.BindDataAsync(data, token, ct);
            var heartbeat = await UniVpnProtocol.ReadFrameAsync(data, ct);
            Check(heartbeat.Command == 0x65 && heartbeat.Payload.Length == 0, "空负载数据保活");
            var received = await UniVpnProtocol.ReadFrameAsync(data, ct);
            Check(received.Command == 0x66 && received.Payload.AsSpan(8).SequenceEqual(Packet) &&
                UniVpnProtocol.IsCompleteIPv4(received.Payload.AsSpan(8)), "接收完整内层 IPv4");
            await UniVpnProtocol.WriteFrameAsync(data, 0x66, received.Payload, ct);
            using MemoryStream dataWire = data.OpenWritten();
            Check((await ReadWireAsync(dataWire, 0x64, ct)).AsSpan().SequenceEqual(FakeSession), "数据绑定令牌");
            Check((await ReadWireAsync(dataWire, 0x66, ct)).AsSpan().SequenceEqual(received.Payload),
                "发送完整内层 IPv4");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(token);
        }
    }

    private static async Task VerifyRejectionsAsync(CancellationToken ct)
    {
        const string hello = "C192A4D60100000400000000";
        var options = new UniVpnConnectionOptions("127.0.0.1", 443, "u", "realm", "gateway.test");
        Func<CancellationToken, Task<string>> unexpectedOtp =
            _ => throw new InvalidOperationException("此认证响应不应触发验证码输入");

        using (var control = new Transcript(hello,
            "C192A4D601010031000000000000000000030020" + Convert.ToHexString(FakeSession) + "0099000101"))
        {
            await RejectAsync<NotSupportedException>(() => UniVpnProtocol.AuthenticateAsync(
                control, options, "p", unexpectedOtp, ct));
        }

        using (var control = new Transcript(hello,
            "C192A4D60101000D00000001000000000002000102"))
        {
            await RejectAsync<NotSupportedException>(() => UniVpnProtocol.AuthenticateAsync(
                control, options, "p", unexpectedOtp, ct));
        }

        using (var control = new Transcript("C192A4D6010300160000000000010005C00002091800060005C633640118"))
            await RejectAsync<InvalidDataException>(() => UniVpnProtocol.RequestAddressAsync(control, FakeSession, ct));
        using (var data = new Transcript("C192A4D60164000101"))
            await RejectAsync<AuthenticationException>(() => UniVpnProtocol.BindDataAsync(data, FakeSession, ct));
        using (var truncated = new Transcript("C192A4D60166000A00"))
            await RejectAsync<EndOfStreamException>(() => UniVpnProtocol.ReadFrameAsync(truncated, ct));
        Check(!UniVpnProtocol.IsCompleteIPv4(Packet.AsSpan(1)), "拒绝截断 IPv4");
        Check(!UniVpnProtocol.IsCompleteIPv4(Convert.FromHexString("450000190000000040010000C0000201C0000202")),
            "拒绝总长度不符的 IPv4");
    }

    private static async Task VerifyPhysicalDialRejectsLocalFallbackAsync(CancellationToken ct)
    {
        var physical = new NativeEgress.Binding(new PhysicalNetworkInterface(0, 0, null, null, []), 0, 0);
        await RejectAsync<ArgumentException>(() => NativeEgress.ConnectAsync(
            "127.0.0.1", 443, allowIpv6: true, physical, ct));
        await RejectAsync<SocketException>(() => NativeEgress.ConnectAsync(
            "gateway.invalid", 443, allowIpv6: true, physical, ct));
    }

    private static async Task VerifyTlsFailureAsync(CancellationToken ct)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        // 只向测试回环对端建立 TCP，验证生产 TLS 握手；不向会话拨号器添加回环例外。
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(listener.LocalEndpoint, ct);
        await Task.WhenAll(RejectTlsAtPeerAsync(listener, ct),
            RejectAsync<AuthenticationException>(() => UniVpnSession.AuthenticateTlsAsync(
                socket, "gateway.test", ct)));
    }

    private static async Task RejectTlsAtPeerAsync(TcpListener listener, CancellationToken ct)
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(ct);
        using NetworkStream stream = client.GetStream();
        byte[] record = new byte[5];
        await stream.ReadExactlyAsync(record, ct);
        Check(record[0] == 0x16 && record[1] == 0x03, "第一个外层报文是 TLS ClientHello");
        byte[] hello = new byte[BinaryPrimitives.ReadUInt16BigEndian(record.AsSpan(3))];
        await stream.ReadExactlyAsync(hello, ct);
        Check(hello[0] == 1, "TLS ClientHello 握手类型");
        await stream.WriteAsync(Convert.FromHexString("15030300020228"), ct);
        byte[] next = new byte[1];
        int read = await stream.ReadAsync(next, ct);
        Check(read == 0 || next[0] == 0x15, "TLS 握手失败后未发送 UniVPN 认证");
    }

    private static async Task<byte[]> ReadWireAsync(Stream stream, byte command, CancellationToken ct)
    {
        byte[] header = new byte[8];
        await stream.ReadExactlyAsync(header, ct);
        Check(header.AsSpan(0, 5).SequenceEqual(Convert.FromHexString("C192A4D601")) &&
            header[5] == command, "输出预期帧头");
        byte[] bytes = new byte[(header[6] << 8) | header[7]];
        await stream.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    private static async Task RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException("未拒绝无效输入：" + typeof(T).Name);
    }

    private static void Check(bool result, string scenario)
    {
        if (!result)
            throw new InvalidOperationException("验证失败：" + scenario);
    }

    // 固定线协议输入与独立输出；该离线用例不代表已连通网关。
    private sealed class Transcript : Stream
    {
        private readonly MemoryStream _incoming;
        private readonly MemoryStream _outgoing = new();

        internal Transcript(params string[] hex) =>
            _incoming = new MemoryStream(Convert.FromHexString(string.Concat(hex)));

        internal MemoryStream OpenWritten() => new(_outgoing.ToArray());

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(_incoming.Read(buffer.Span[..Math.Min(buffer.Length, 3)]));
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _outgoing.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _incoming.Dispose();
                _outgoing.Dispose();
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
