using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RoutingStudio;

public static class UniVpnProtocolChecks
{
    private const string LegacyMagic = "FEFCEFBEC192A4D6";
    private const uint LegacySessionId = 0x01020304;
    private const string TlsName = "gateway.test";
    private static readonly byte[] FakeSession = Convert.FromHexString(
        "0102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F20");
    private static readonly byte[] Packet = Convert.FromHexString(
        "450000140000000040010000C0000201C0000202");
    private static readonly byte[] TcpAck = Convert.FromHexString(
        "450000280001400040060000C0000201C000020204D201BB00000001000000015010010024420000");

    public static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken ct = timeout.Token;
        await VerifyTranscriptsAsync(ct);
        await VerifyRejectionsAsync(ct);
        await VerifyPhysicalDialRejectsLocalFallbackAsync(ct);
        await VerifyTlsFailureAsync(ct);
        await VerifyAuthenticationDeadlinesAsync(ct);
        await VerifyLegacyHelloAsync(ct);
        await VerifyLegacyLoginAsync(ct);
        await VerifyLegacyLeaseAsync(ct);
        VerifyShortPacketPadding();
        await VerifyPinnedTlsAndLegacySessionAsync(ct);
        await VerifyLegacyLeaseRevokedAsync(ct);
    }

    private static async Task VerifyAuthenticationDeadlinesAsync(CancellationToken ct)
    {
        using X509Certificate2 certificate = CreateLoopbackCertificate(DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1));
        string pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        TimeSpan networkTimeout = TimeSpan.FromSeconds(2);
        foreach (bool waitForOtp in new[] { false, true })
        {
            await WithLoopbackTlsAsync(certificate, async (socket, gateway, handshake, token) =>
            {
                var account = new UniVpnGateway("127.0.0.1", ((IPEndPoint)socket.RemoteEndPoint).Port, "deadline", pin);
                int attempts = 0;
                await using var coordinator = new UniVpnCoordinator(openSession: async (options, password, otp, deadline) =>
                {
                    Interlocked.Increment(ref attempts);
                    var (tls, _) = await UniVpnSession.AuthenticateTlsAsync(socket, TlsName, deadline, pin);
                    using (tls)
                    {
                        byte[] result = await UniVpnProtocol.AuthenticateAsync(tls, options, password, otp, deadline);
                        CryptographicOperations.ZeroMemory(result);
                        throw new InvalidOperationException("静默网关不应返回认证结果");
                    }
                }, authenticationTimeout: networkTimeout);

                coordinator.Connect(account, "loopback-test", "realm", TlsName, onDemand: waitForOtp);
                Task<UniVpnSession> remaining = coordinator.EnsureConnectedAsync(account, token);
                await handshake;
                // 收到了完整 Hello，服务端保持 TLS 连接，客户端只能靠自己的期限结束等待。
                await gateway.ReadExactlyAsync(new byte[340], token);
                if (waitForOtp)
                {
                    await gateway.WriteAsync(Convert.FromHexString("C192A4D60100000400000000"), token);
                    CryptographicOperations.ZeroMemory(await ReadWireAsync(gateway, 0x01, token));
                    await gateway.WriteAsync(Convert.FromHexString("C192A4D60101000D00000001000000000002000101"), token);
                    while (coordinator.GetState(account).status == "connecting")
                        await Task.Delay(10, token);
                    Check(coordinator.GetState(account).needsOtp, "等待网关验证码挑战");

                    using var quitter = CancellationTokenSource.CreateLinkedTokenSource(token);
                    Task<UniVpnSession> waiting = coordinator.EnsureConnectedAsync(account, quitter.Token);
                    quitter.Cancel();
                    await RejectAsync<OperationCanceledException>(() => waiting);
                    await Task.Delay(networkTimeout + TimeSpan.FromMilliseconds(200), token);
                    Check(coordinator.GetState(account) is { status: "waitingOtp", needsOtp: true } && !remaining.IsCompleted,
                        "人工等待可超过网关期限，单条流量取消不影响共享认证");

                    coordinator.SubmitOtp(account, "123456");
                    CryptographicOperations.ZeroMemory(await ReadWireAsync(gateway, 0x02, token));
                }

                Check(await remaining.WaitAsync(token) == null &&
                    coordinator.GetState(account) is { status: "failed", onDemand: false, error: "连接 UniVPN 网关超时。" },
                    waitForOtp ? "提交验证码后网关静默，认证退出并报告超时" : "TLS 后 Hello 静默，手动认证退出并报告超时");
                Check(await coordinator.EnsureConnectedAsync(account, token) == null && Volatile.Read(ref attempts) == 1,
                    "超时后不会重新发送已保存的密码");
            }, ct);
        }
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

    private static async Task VerifyLegacyHelloAsync(CancellationToken ct)
    {
        string response = LegacyMagic + "00FFFFFF001D0308" + new string('A', 776 * 2);
        using (var control = new Transcript(response, "1234"))
        {
            Check(await UniVpnProtocol.CheckHelloAsync(control, "realm", ct) == UniVpnProtocol.Generation.Legacy,
                "识别含 776 字节响应体的 Legacy 探测回复");
            byte[] tail = new byte[2];
            await control.ReadExactlyAsync(tail, ct);
            Check(tail.AsSpan().SequenceEqual(Convert.FromHexString("1234")), "探测只消耗声明的响应体");
            using MemoryStream wire = control.OpenWritten();
            Check(wire.Length == 340 &&
                wire.ToArray().AsSpan(0, 16).SequenceEqual(Convert.FromHexString(LegacyMagic + "00000000001D0144")),
                "无账号探测只发送一条 FirstConnect");
        }
        using (var wrongCommand = new Transcript(LegacyMagic + "00FFFFFF00060308"))
            await RejectAsync<InvalidDataException>(() => UniVpnProtocol.CheckHelloAsync(wrongCommand, "realm", ct));
        using (var oversized = new Transcript(LegacyMagic + "00FFFFFF001D1001"))
            await RejectAsync<InvalidDataException>(() => UniVpnProtocol.CheckHelloAsync(oversized, "realm", ct));
        using (var truncated = new Transcript(response[..^2]))
            await RejectAsync<EndOfStreamException>(() => UniVpnProtocol.CheckHelloAsync(truncated, "realm", ct));
    }

    private static async Task VerifyLegacyLoginAsync(CancellationToken ct)
    {
        var options = new UniVpnConnectionOptions("127.0.0.1", 8443, "u +&", "realm", TlsName);
        string success = "F0F0F0F000000000" + new string('0', 36 * 2) + "01020304";
        using (var control = new Transcript(success, new string('A', 34)))
        {
            Check(await UniVpnLegacyProtocol.AuthenticateAsync(control, options, "p+&%/é", ct) == LegacySessionId,
                "登录结果从偏移 44 读取网络字节序的会话 ID");
            Check(control.ReachedEof, "登录成功返回前读完超过 48 字节的响应并确认 EOF");
            using MemoryStream wire = control.OpenWritten();
            string[] lines = Encoding.ASCII.GetString(wire.ToArray()).Split("\r\n");
            string request = lines[0];
            const string prefix = "GET /netextension/netextensionlogin.html?SelectLanguage=0&UserName=u%20%2B%26" +
                "&Password=p%2B%26%25%2F%C3%A9&MacAddress=";
            const string suffix = "&SVN_Seco_AaA=1 HTTP/1.1";
            Check(request.StartsWith(prefix, StringComparison.Ordinal) && request.EndsWith(suffix, StringComparison.Ordinal) &&
                request.Length == prefix.Length + 12 + suffix.Length &&
                Convert.FromHexString(request.AsSpan(prefix.Length, 12)).Length == 6, "Legacy HTTPS GET 字段和转义");
            Check(lines.Contains("Host: 127.0.0.1:8443") && lines.Contains("Connection: close") &&
                lines[^1].Length == 0 && lines[^2].Length == 0, "Legacy 登录头与空行");
        }

        using (var denied = new Transcript("F0F0F0F0FFFFFFFF"))
            await RejectAsync<AuthenticationException>(() => UniVpnLegacyProtocol.AuthenticateAsync(denied, options, "p", ct));
        foreach (string invalidSession in new[] { "00000000", "FFFFFFFF" })
        {
            using var badToken = new Transcript(success[..^8] + invalidSession);
            await RejectAsync<AuthenticationException>(() => UniVpnLegacyProtocol.AuthenticateAsync(badToken, options, "p", ct));
        }
        using (var wrongMagic = new Transcript("485454502F312E31"))
            await RejectAsync<NotSupportedException>(() => UniVpnLegacyProtocol.AuthenticateAsync(wrongMagic, options, "p", ct));
        using (var truncated = new Transcript(success[..^2]))
            await RejectAsync<EndOfStreamException>(() => UniVpnLegacyProtocol.AuthenticateAsync(truncated, options, "p", ct));
    }

    private static byte[] LegacyLease()
    {
        byte[] body = new byte[212];
        Convert.FromHexString("C0000209FFFFFF00").CopyTo(body, 0);
        Convert.FromHexString("C000023500000000C6336435").CopyTo(body, 160);
        Convert.FromHexString("00000002C6336400FFFFFF0000000001CB007100FFFFFF0000000002").CopyTo(body, 184);
        return body;
    }

    private static async Task VerifyLegacyLeaseAsync(CancellationToken ct)
    {
        string lease = LegacyMagic + "01020304000300D4" + Convert.ToHexString(LegacyLease());
        const string aclHeader = LegacyMagic + "010203040006";
        const string following = LegacyMagic + "01020304000700020102";
        byte[] requests = Convert.FromHexString(aclHeader + "000400000000" + LegacyMagic + "0102030400030000");
        // 3412 的两个候选 13330 和 4660 都超过 4096；用同一长度字段验证两个实际边界。
        foreach (var (field, size, label) in new[]
        {
            ("0800", 8, "8 字节小端"),
            ("0008", 8, "8 字节大端"),
            ("3412", 4660, "4660 字节小端"),
            ("3412", 13330, "13330 字节大端")
        })
        {
            using var control = new Transcript(aclHeader + field, new string('A', size * 2), lease, following);
            CheckLease(await UniVpnLegacyProtocol.RequestLeaseAsync(control, LegacySessionId, ct));
            var next = await UniVpnLegacyProtocol.ReadFrameAsync(control, ct);
            Check(next.Command == 7 && next.Payload.AsSpan().SequenceEqual(Convert.FromHexString("0102")),
                label + " ACL 不吞掉租约后的下一帧");
            using MemoryStream wire = control.OpenWritten();
            Check(wire.ToArray().AsSpan().SequenceEqual(requests), label + " ACL、REQVIP 请求的顺序及线格式正确");
        }

        const string shortLeaseHeader = LegacyMagic + "01020304000300BB";
        string acl = aclHeader + "0008" + new string('A', 16);
        // 8 字节处的头只声明 187 字节；真正的租约帧在 2048 字节的 ACL 体之后。
        using (var embeddedShortLease = new Transcript(acl, shortLeaseHeader,
            new string('A', (2048 - 8 - 16) * 2), lease, following))
        {
            CheckLease(await UniVpnLegacyProtocol.RequestLeaseAsync(embeddedShortLease, LegacySessionId, ct));
            var next = await UniVpnLegacyProtocol.ReadFrameAsync(embeddedShortLease, ct);
            Check(next.Command == 7 && next.Payload.AsSpan().SequenceEqual(Convert.FromHexString("0102")),
                "跳过短候选的 187 字节假头，并保留真正租约后的下一帧");
        }
        using (var unexpected = new Transcript(LegacyMagic + "0102030400070000"))
            await RejectAsync<InvalidDataException>(() => UniVpnLegacyProtocol.RequestLeaseAsync(unexpected, LegacySessionId, ct));
        using (var wrongBoundary = new Transcript(aclHeader + "0008", new string('A', 2048 * 2), following))
            await RejectAsync<InvalidDataException>(() => UniVpnLegacyProtocol.RequestLeaseAsync(wrongBoundary, LegacySessionId, ct));
        using (var wrongBoundaryMagic = new Transcript(aclHeader + "0101", new string('A', 257 * 2),
            "00000000C192A4D601020304000300D4"))
            await RejectAsync<InvalidDataException>(() => UniVpnLegacyProtocol.RequestLeaseAsync(wrongBoundaryMagic, LegacySessionId, ct));
        using (var shortLease = new Transcript(acl, shortLeaseHeader, new string('0', 187 * 2)))
            await RejectAsync<EndOfStreamException>(() => UniVpnLegacyProtocol.RequestLeaseAsync(shortLease, LegacySessionId, ct));
        using (var shortAclHeader = new Transcript(aclHeader + "00"))
            await RejectAsync<EndOfStreamException>(() => UniVpnLegacyProtocol.RequestLeaseAsync(shortAclHeader, LegacySessionId, ct));
        using (var shortBoundary = new Transcript(acl, (LegacyMagic + "01020304000300D4")[..^2]))
            await RejectAsync<EndOfStreamException>(() => UniVpnLegacyProtocol.RequestLeaseAsync(shortBoundary, LegacySessionId, ct));
        using (var shortLongBoundary = new Transcript(aclHeader + "0008", new string('A', 2048 * 2),
            (LegacyMagic + "01020304000300D4")[..^2]))
            await RejectAsync<EndOfStreamException>(() => UniVpnLegacyProtocol.RequestLeaseAsync(shortLongBoundary, LegacySessionId, ct));
        using (var truncatedLease = new Transcript(acl, lease[..^2]))
            await RejectAsync<EndOfStreamException>(() => UniVpnLegacyProtocol.RequestLeaseAsync(truncatedLease, LegacySessionId, ct));

        using (var malformed = new Transcript("00000000C192A4D60102030400020000"))
            await RejectAsync<InvalidDataException>(() => UniVpnLegacyProtocol.ReadFrameAsync(malformed, ct));
        using (var truncated = new Transcript(LegacyMagic + "010203040002000201"))
            await RejectAsync<EndOfStreamException>(() => UniVpnLegacyProtocol.ReadFrameAsync(truncated, ct));
        using (var nonAcl = new Transcript(LegacyMagic + "0102030400021200" + new string('A', 36)))
            await RejectAsync<EndOfStreamException>(() => UniVpnLegacyProtocol.ReadFrameAsync(nonAcl, ct));
        using (var bigEndianAcl = new Transcript(LegacyMagic + "0102030400060004A1A2A3A4"))
        {
            var frame = await UniVpnLegacyProtocol.ReadFrameAsync(bigEndianAcl, ct);
            Check(frame.Command == 6 && frame.Payload.AsSpan().SequenceEqual(Convert.FromHexString("A1A2A3A4")),
                "普通 ACL 长度保留大端解释");
        }

        byte[] raw = LegacyLease();
        RejectLease(raw.AsSpan(0, 187), "租约固定部分被截断");
        RejectLease(raw.AsSpan(0, 211), "路由记录被截断");
        raw[187] = 3;
        RejectLease(raw, "路由计数与记录数量不符");
        raw[187] = 2;
        raw[4] = 0x7f;
        RejectLease(raw, "租约掩码不连续");
        raw[4] = 0xff;
        raw[191] = 1;
        RejectLease(raw, "路由网络地址含主机位");
        raw[191] = 0;
        raw[0] = 127;
        RejectLease(raw, "拒绝回环租约地址");
    }

    private static async Task VerifyLegacyLeaseRevokedAsync(CancellationToken ct)
    {
        const string revokedFrame = LegacyMagic + "0102030400080000";
        using (var revokedBeforeAcl = new Transcript(revokedFrame))
            await RejectAsync<AuthenticationException>(() => UniVpnLegacyProtocol.RequestLeaseAsync(revokedBeforeAcl, LegacySessionId, ct));

        using var revokedAfterAcl = new Transcript(LegacyMagic + "0102030400061200" + new string('A', 36), revokedFrame);
        await RejectAsync<AuthenticationException>(() => UniVpnLegacyProtocol.RequestLeaseAsync(revokedAfterAcl, LegacySessionId, ct));
    }

    private static void CheckLease(UniVpnProtocol.AddressAssignment lease)
    {
        Check(lease.Address.Equals(IPAddress.Parse("192.0.2.9")) && lease.PrefixLength == 24 &&
            lease.DnsServers.Select(static ip => ip.ToString()).SequenceEqual(new[] { "192.0.2.53", "198.51.100.53" }) &&
            lease.Routes.Select(static route => route.ToString()).SequenceEqual(new[] { "198.51.100.0/24", "203.0.113.0/24" }),
            "Legacy 租约 IPv4、掩码、DNS 与两条路由");
    }

    private static void RejectLease(ReadOnlySpan<byte> body, string scenario)
    {
        try { UniVpnLegacyProtocol.ParseLease(body); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("接受了无效 Legacy 租约：" + scenario);
    }

    private static void VerifyShortPacketPadding()
    {
        CheckPadding(Packet, 44);
        CheckPadding(TcpAck, 44);
        CheckPadding(Convert.FromHexString("460000220000000040110000C0000201C00002020101000004D20035000A1234AABB"), 42);
        byte[] boundary = new byte[41];
        TcpAck.CopyTo(boundary, 0);
        boundary[3] = 41;
        Check(UniVpnSession.PadShortPacket(boundary) == null, "长度 41 不需要补齐");
    }

    private static void CheckPadding(byte[] original, int expectedLength)
    {
        byte[] before = original.ToArray();
        byte[] padded = UniVpnSession.PadShortPacket(original);
        int oldHeader = (original[0] & 15) * 4;
        int newHeader = (padded[0] & 15) * 4;
        Check(padded.Length == expectedLength && UniVpnProtocol.IsCompleteIPv4(padded) &&
            BinaryPrimitives.ReadUInt16BigEndian(padded.AsSpan(2)) == expectedLength &&
            padded.AsSpan(20, oldHeader - 20).SequenceEqual(original.AsSpan(20, oldHeader - 20)) &&
            padded.AsSpan(oldHeader, newHeader - oldHeader).IndexOfAnyExcept((byte)1) == -1 &&
            padded.AsSpan(12, 8).SequenceEqual(original.AsSpan(12, 8)) && original.AsSpan().SequenceEqual(before),
            "补齐 IPv4 保留原选项和地址，且不修改输入");
        Check(SumWords(padded.AsSpan(0, newHeader)) % ushort.MaxValue == 0, "补齐后 IPv4 头校验和有效");

        ReadOnlySpan<byte> beforeTransport = original.AsSpan(oldHeader), afterTransport = padded.AsSpan(newHeader);
        if (original[9] != (byte)ProtocolType.Tcp)
        {
            Check(beforeTransport.SequenceEqual(afterTransport), "IPv4 补齐不改变 UDP 等传输头或数据");
            return;
        }

        int tcpHeader = (afterTransport[12] >> 4) * 4;
        Check(newHeader == 20 && tcpHeader == 24 && afterTransport[20..24].IndexOfAnyExcept((byte)1) == -1,
            "裸 TCP ACK 的 IPv4 头仍为 20 字节，TCP 头增加四个 NOP");
        Check(beforeTransport[..12].SequenceEqual(afterTransport[..12]) &&
            (beforeTransport[12] & 15) == (afterTransport[12] & 15) &&
            beforeTransport[13..16].SequenceEqual(afterTransport[13..16]) &&
            beforeTransport[18..20].SequenceEqual(afterTransport[18..20]) &&
            beforeTransport[20..].SequenceEqual(afterTransport[tcpHeader..]),
            "补齐保留 TCP ACK 的端口、序号、确认号、标志、窗口与空载荷");
        uint pseudo = SumWords(padded.AsSpan(12, 8)) + padded[9] + (uint)afterTransport.Length;
        Check((pseudo + SumWords(afterTransport)) % ushort.MaxValue == 0, "补齐后 TCP 校验和有效");
    }

    private static uint SumWords(ReadOnlySpan<byte> bytes)
    {
        uint sum = 0;
        for (int i = 0; i < bytes.Length; i += 2)
            sum += BinaryPrimitives.ReadUInt16BigEndian(bytes[i..]);
        return sum;
    }

    private static async Task VerifyPinnedTlsAndLegacySessionAsync(CancellationToken ct)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 valid = CreateLoopbackCertificate(now.AddDays(-1), now.AddDays(1));
        using X509Certificate2 expired = CreateLoopbackCertificate(now.AddDays(-3), now.AddDays(-2));
        string correctPin = valid.GetCertHashString(HashAlgorithmName.SHA256);
        byte[] wrong = Convert.FromHexString(correctPin);
        wrong[0] ^= 1;
        string wrongPin = Convert.ToHexString(wrong);
        string expiredPin = expired.GetCertHashString(HashAlgorithmName.SHA256);

        using var receivedTls = new MemoryStream();
        await WithLoopbackTlsAsync(valid, async (socket, server, serverHandshake, token) =>
        {
            var (client, _) = await UniVpnSession.AuthenticateTlsAsync(socket, TlsName, token, correctPin);
            using (client)
            {
                await serverHandshake;
                Check(client.IsEncrypted && server.IsEncrypted, "正确指纹建立真实 TLS");
                await VerifyShortTlsFramesAsync(client, server, receivedTls, token);
                await VerifyLegacySessionAsync(client, server, token);
            }
        }, ct, receivedTls);
        await VerifyCertificateRejectionAsync(valid, TlsName, null, UniVpnCertificateIssue.UntrustedRoot, ct);
        await VerifyCertificateRejectionAsync(valid, "different-gateway.test", null,
            UniVpnCertificateIssue.UntrustedRoot | UniVpnCertificateIssue.NameMismatch, ct);
        await VerifyCertificateRejectionAsync(valid, TlsName, wrongPin, UniVpnCertificateIssue.PinMismatch, ct);

        // 先确认对端确实能够呈现该过期证书；随后由生产校验拒绝同一个指纹。
        await WithLoopbackTlsAsync(expired, async (socket, _, serverHandshake, token) =>
        {
            using var client = new SslStream(new NetworkStream(socket, ownsSocket: true), false,
                (_, certificate, _, _) => certificate?.GetCertHashString(HashAlgorithmName.SHA256) == expiredPin);
            await client.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = TlsName,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, token);
            await serverHandshake;
        }, ct);
        await VerifyCertificateRejectionAsync(expired, TlsName, expiredPin, UniVpnCertificateIssue.TimeInvalid, ct);
    }

    private static async Task VerifyShortTlsFramesAsync(SslStream client, SslStream server,
        MemoryStream receivedTls, CancellationToken ct)
    {
        Check(server.SslProtocol == SslProtocols.Tls12, "回环对端使用可检查记录类型的 TLS 1.2");

        receivedTls.SetLength(0);
        byte[] aclBody = new byte[4];
        await UniVpnLegacyProtocol.WriteFrameAsync(client, LegacySessionId, UniVpnLegacyProtocol.Acl, aclBody, ct);
        await ReadLegacyWireAsync(server, "0102030400060004", aclBody, ct);
        CheckSingleTlsRecord(receivedTls, "20 字节 Legacy ACL");

        receivedTls.SetLength(0);
        await UniVpnProtocol.WriteFrameAsync(client, 0x03, FakeSession, ct);
        byte[] v1Body = await ReadWireAsync(server, 0x03, ct);
        Check(v1Body.AsSpan().SequenceEqual(FakeSession), "V1 REQVIP 保留线格式和负载");
        CheckSingleTlsRecord(receivedTls, "40 字节 V1 REQVIP");
    }

    private static void CheckSingleTlsRecord(MemoryStream receivedTls, string scenario)
    {
        // 比对实际 TCP 字节，不把一次 socket 读取等同于一条 TLS 记录。
        ReadOnlySpan<byte> wire = receivedTls.GetBuffer().AsSpan(0, (int)receivedTls.Length);
        Check(wire.Length > 5 && wire[0] == 0x17 && wire[1] == 3 && wire[2] == 3 &&
            BinaryPrimitives.ReadUInt16BigEndian(wire[3..]) == wire.Length - 5,
            scenario + " 必须只占一条完整的 TLS 应用数据记录");
    }

    private static X509Certificate2 CreateLoopbackCertificate(DateTimeOffset from, DateTimeOffset to)
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + TlsName, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(TlsName);
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 generated = request.CreateSelfSigned(from, to);
        // Schannel 不接受纯临时句柄。导入本用例自签证书的临时密钥容器，不安装信任证书或持久保留密钥。
        byte[] pfx = generated.Export(X509ContentType.Pkcs12);
        try { return X509CertificateLoader.LoadPkcs12(pfx, (string)null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    private static async Task VerifyCertificateRejectionAsync(X509Certificate2 certificate, string name, string pin,
        UniVpnCertificateIssue expected, CancellationToken ct)
    {
        await WithLoopbackTlsAsync(certificate, async (socket, server, serverHandshake, token) =>
        {
            var error = await RejectAsync<UniVpnCertificateException>(async () =>
            {
                var (candidate, _) = await UniVpnSession.AuthenticateTlsAsync(socket, name, token, pin);
                using (candidate) { }
            });
            Check(error.Issue == expected, $"证书故障应为 {expected}，实际为 {error.Issue}");

            try { await serverHandshake; }
            catch (AuthenticationException) { return; }
            catch (IOException) { return; }

            int read;
            try
            {
                read = await server.ReadAsync(new byte[1].AsMemory(), token);
            }
            catch (IOException readError) when (readError.InnerException is System.ComponentModel.Win32Exception)
            {
                // 服务端先完成握手时，Schannel 可能在第一次读取时才报告证书拒绝告警。
                return;
            }
            Check(read == 0, "客户端拒绝证书后，服务端不得收到任何解密应用数据");
        }, ct);
    }

    private static async Task WithLoopbackTlsAsync(X509Certificate2 certificate,
        Func<Socket, SslStream, Task, CancellationToken, Task> exchange, CancellationToken ct,
        MemoryStream receivedTls = null)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
        step.CancelAfter(TimeSpan.FromSeconds(8));
        CancellationToken token = step.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(listener.LocalEndpoint, token);
        using Socket peer = await listener.AcceptSocketAsync(token);
        using NetworkStream transport = receivedTls == null
            ? new NetworkStream(peer, ownsSocket: true) : new RecordingNetworkStream(peer, receivedTls);
        using var server = new SslStream(transport, leaveInnerStreamOpen: true);
        Task serverHandshake = server.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            EnabledSslProtocols = SslProtocols.Tls12
        }, token);
        try
        {
            await exchange(client, server, serverHandshake, token);
        }
        finally
        {
            client.Dispose();
            try { await serverHandshake; }
            catch (AuthenticationException) { }
            catch (IOException) { }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
        if (receivedTls != null)
        {
            // 握手失败时 SslStream 可能提早停止读包，继续从 TCP 读到关闭，覆盖迟到的记录。
            byte[] buffer = new byte[4096];
            while (await transport.ReadAsync(buffer.AsMemory(), token) != 0) { }
        }
    }

    private sealed class RecordingNetworkStream(Socket socket, MemoryStream receivedTls)
        : NetworkStream(socket, ownsSocket: true)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken);
            receivedTls.Write(buffer.Span[..read]);
            return read;
        }
    }

    private static async Task VerifyLegacySessionAsync(SslStream client, SslStream server, CancellationToken ct)
    {
        Task<UniVpnProtocol.AddressAssignment> request = UniVpnLegacyProtocol.RequestLeaseAsync(client, LegacySessionId, ct);
        await ReadLegacyWireAsync(server, "0102030400060004", Convert.FromHexString("00000000"), ct);
        // 对端在收到两个完整请求前不回任何帧，检验 ACL、REQVIP 确实先按顺序写入。
        await ReadLegacyWireAsync(server, "0102030400030000", Array.Empty<byte>(), ct);
        await server.WriteAsync(Convert.FromHexString(LegacyMagic + "0102030400061200" + new string('A', 36)), ct);
        await server.WriteAsync(Convert.FromHexString(LegacyMagic + "01020304000300D4" + Convert.ToHexString(LegacyLease())), ct);
        UniVpnProtocol.AddressAssignment lease = await request;
        CheckLease(lease);

        // 启动实际会话读写循环；生产物理拨号不接管回环测试地址。
        await using UniVpnSession session = OpenLegacySession(client, client, Array.Empty<byte>(), lease, LegacySessionId);
        Check(session.Lease.Address.Equals(lease.Address) && session.Lease.DnsServers.SequenceEqual(lease.DnsServers),
            "Legacy 租约进入实际会话");
        await session.SendPacketAsync(TcpAck, ct);
        byte[] outbound = Convert.FromHexString(
            "4500002C000140004006B6C7C0000201C000020204D201BB000000010000000160100100123C000001010101");
        await ReadLegacyWireAsync(server, "010203040002002C", outbound, ct);
        await server.WriteAsync(Convert.FromHexString(LegacyMagic + "0102030400070000"), ct);
        await server.WriteAsync(Convert.FromHexString(LegacyMagic + "0102030400020014" + Convert.ToHexString(Packet)), ct);
        Check((await session.ReceivePacketAsync(ct)).AsSpan().SequenceEqual(Packet), "Legacy 原始 IPv4 收包");
        await server.WriteAsync(Convert.FromHexString(LegacyMagic + "01020304000200160001" + Convert.ToHexString(Packet)), ct);
        Check((await session.ReceivePacketAsync(ct)).AsSpan().SequenceEqual(Packet), "Legacy 双字节前缀收包");
        await server.WriteAsync(Convert.FromHexString(LegacyMagic + "0102030400080000"), ct);
        Check(await session.Completion.WaitAsync(ct) is AuthenticationException, "Legacy 撤销终止会话");
        await RejectAsync<AuthenticationException>(() => session.SendPacketAsync(TcpAck, ct));
    }

    private static async Task ReadLegacyWireAsync(Stream stream, string expectedHeader, byte[] expectedBody,
        CancellationToken ct)
    {
        byte[] buffer = new byte[16 + expectedBody.Length];
        await stream.ReadExactlyAsync(buffer, ct);
        Check(buffer.AsSpan(0, 16).SequenceEqual(Convert.FromHexString(LegacyMagic + expectedHeader)) &&
            buffer.AsSpan(16).SequenceEqual(expectedBody), "Legacy 发送帧的会话 ID、命令、长度和内容");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern UniVpnSession OpenLegacySession(SslStream control, SslStream data, byte[] token,
        UniVpnProtocol.AddressAssignment address, uint legacySession);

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

    private static async Task<T> RejectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T error) { return error; }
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
        internal bool ReachedEof { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = _incoming.Read(buffer.Span[..Math.Min(buffer.Length, 3)]);
            if (count == 0 && !buffer.IsEmpty) ReachedEof = true;
            return ValueTask.FromResult(count);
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
