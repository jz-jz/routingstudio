using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace RoutingStudio;

// Native Core 测试只使用真实回环对端，不启用系统出口策略。
internal static partial class NativeEgress
{
    static async Task Main(string[] args)
    {
        if (args.SequenceEqual(new[] { "--snapshot" }))
        {
            var snapshot = ReadPhysicalInterface();
            Check((snapshot.Index4 != 0) == (snapshot.Address4 != null) &&
                (snapshot.Index6 != 0) == (snapshot.Address6 != null) &&
                (snapshot.Index4 != 0 || snapshot.Index6 != 0), "physical snapshot");
            try
            {
                Activate(snapshot);
                Check(Volatile.Read(ref current) != null, "process policy stored");
            }
            finally { Deactivate(); }
            Check(Volatile.Read(ref current) == null, "process policy cleared");
            Console.WriteLine("PASS: read-only Windows physical interface snapshot");
            return;
        }

        CheckPhysicalRouteSelection();
        if (args is ["--route-selection"]) return;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var cancellation = deadline.Token;
        var question = new DnsQuestion("dns.example", A, Internet);
        var query = BuildQuery(question);
        Write16(query, 0, 0x1234);
        Check(ReadDnsQuestion(query) == question, "query question");
        byte[] malformedQuery = (byte[])query.Clone();
        malformedQuery[DnsHeaderSize] = 0xC0;
        malformedQuery[DnsHeaderSize + 1] = DnsHeaderSize;
        await RejectAsync<InvalidDataException>(() => Task.FromResult(ReadDnsQuestion(malformedQuery)), "self pointer");
        await RejectAsync<InvalidDataException>(() => Task.FromResult(ReadDnsQuestion(query[..^1])), "short question");
        await RejectAsync<InvalidDataException>(() => Task.FromResult(ReadDnsQuestion(new byte[65536])), "oversize query");

        var pair = BindDnsPair(IPAddress.Loopback);
        using var listener = pair.Tcp;
        using var udp = pair.Udp;
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        var server = ServeTruncatedAsync(udp, listener, cancellation);
        var answer = await ExchangeDnsAsync(query, question, endpoint, null, preferTcp: false, cancellation);
        await server;
        Check(Read16(answer, 0) == 0x1234 && Read16(query, 0) == 0x1234, "transaction ID restored without changing caller buffer");
        var addresses = ReadAddressAnswers(answer, question, out string alias);
        Check(addresses.SequenceEqual(new[] { IPAddress.Parse("192.0.2.42") }) && alias == null, "CNAME and compressed A");

        var q6 = new DnsQuestion(question.Name, Aaaa, Internet);
        var query6 = BuildQuery(q6);
        byte[] r6 = [.. Reply(query6, 0x80, 1), .. Record(Aaaa, IPAddress.Parse("2001:db8::42").GetAddressBytes())];
        var udpServer = ServeReplyAsync(udp, request =>
        {
            Write16(r6, 0, Read16(request, 0));
            return r6;
        }, cancellation);
        var answer6 = await ExchangeDnsAsync(query6, q6, endpoint, null, preferTcp: false, cancellation);
        await udpServer;
        Check(ReadAddressAnswers(answer6, q6, out _).Single().Equals(IPAddress.Parse("2001:db8::42")), "UDP AAAA");

        var negativeServer = ServeReplyAsync(udp, request => Reply(request, 0x83), cancellation);
        var negative = await ExchangeDnsAsync(query, question, endpoint, null, preferTcp: false, cancellation);
        await negativeServer;
        Check((negative[3] & 15) == 3 && ReadAddressAnswers(negative, question, out _).Length == 0, "NXDOMAIN preserved");
        var unrelated = Reply(BuildQuery(new DnsQuestion("unrelated.example", A, Internet)), 0x80);
        byte[] poisoned = [.. Reply(query, 0x80, 1), .. unrelated[DnsHeaderSize..^4], .. Record(A, [192, 0, 2, 9])[2..]];
        Check(ReadAddressAnswers(poisoned, question, out _).Length == 0, "unrelated answer ignored");
        byte[] cycle = [.. Reply(query, 0x80, 1), .. Record(Cname, [0xC0, DnsHeaderSize])];
        await RejectAsync<InvalidDataException>(() => Task.FromResult(ReadAddressAnswers(cycle, question, out _)), "CNAME cycle");
        byte[] badPointer = [.. Reply(query, 0x80, 1), .. Record(Cname, [0xFF, 0xFF])];
        await RejectAsync<InvalidDataException>(() => Task.FromResult(ReadAddressAnswers(badPointer, question, out _)), "pointer out of packet");
        await RejectAsync<InvalidDataException>(() => Task.FromResult(ReadAddressAnswers(answer[..^1], question, out _)), "short record");

        var dropped = udp.ReceiveAsync(cancellation).AsTask();
        var timeout = await RejectAsync<TimeoutException>(
            () => ExchangeDnsAsync(query, question, endpoint, null, preferTcp: false, cancellation), "DNS peer timeout");
        await dropped;
        Check(!listener.Pending(), "UDP timeout does not retry over TCP");
        Check(GetDnsAttempt(timeout) is { Transport: "UDP", ElapsedMilliseconds: > 0 } details &&
            details.Server.Equals(endpoint), "UDP timeout identifies actual upstream and attempt duration");
        using var cancelled = new CancellationTokenSource();
        var nextRequest = udp.ReceiveAsync(cancellation).AsTask();
        var interrupted = ExchangeDnsAsync(query, question, endpoint, null, preferTcp: false, cancelled.Token);
        await nextRequest;
        cancelled.Cancel();
        await RejectAsync<OperationCanceledException>(() => interrupted, "caller cancellation");
        await RejectAsync<InvalidOperationException>(() => QueryDnsAsync(query, null, preferTcp: true, cancellation),
            "DNS forwarder requires active binding");
        await CheckTcpOnlyDnsAsync(query, question, cancellation);

        using var connected = await ConnectAsync("127.0.0.1", endpoint.Port, false, cancellation);
        using var accepted = await listener.AcceptSocketAsync(cancellation);
        Check(connected.Connected && accepted.Connected && connected.AddressFamily == AddressFamily.InterNetwork, "inactive IPv4 TCP");
        Check(!MatchesOwnedOutbound(EgressFlow(ProtocolType.Tcp, (IPEndPoint)connected.LocalEndPoint, endpoint),
            System.Net.NetworkInformation.NetworkInterface.LoopbackInterfaceIndex, Stopwatch.GetTimestamp()),
            "ordinary socket without a physical binding is not registered");
        await RejectAsync<SocketException>(() => ConnectAsync("::1", endpoint.Port, false, cancellation), "IPv6 disabled");
        await RejectAsync<ArgumentOutOfRangeException>(() => ConnectAsync("127.0.0.1", 0, false, cancellation), "invalid port");
        Console.WriteLine("PASS: loopback TCP, direct TCP DNS without UDP, DNS UDP/TCP fallback, ID/name/type checks, A/AAAA/CNAME, NXDOMAIN, malformed packets, timeout and cancellation");

        if (OperatingSystem.IsWindows())
        {
            await CheckBoundLoopbackAsync(AddressFamily.InterNetwork, cancellation);
            if (Socket.OSSupportsIPv6) await CheckBoundLoopbackAsync(AddressFamily.InterNetworkV6, cancellation);
            Console.WriteLine("PASS: Winsock binding and exact live egress registration for TCP, UDP and DNS on loopback");
        }
    }

    static void CheckPhysicalRouteSelection()
    {
        var primary = new PhysicalEgressInterface(AddressFamily.InterNetwork, 11, 101, 10, true);
        var secondary = new PhysicalEgressInterface(AddressFamily.InterNetwork, 12, 102, 10, true);
        var ipv6 = primary with { Family = AddressFamily.InterNetworkV6 };
        var address = IPAddress.Parse("192.0.2.53");
        var dns = new PhysicalDnsServer(address, primary);
        var dns6 = new PhysicalDnsServer(IPAddress.Parse("fe80::53%11"), ipv6);
        var binding = new Binding(new(primary.Index, ipv6.Index, null, null, [dns, dns6])
        {
            EgressInterfaces = [primary, secondary, ipv6]
        }, primary.Luid, ipv6.Luid);
        bool secondaryRemoved = false;

        uint Lookup(IntPtr luid, uint index, IntPtr source, in SockaddrInet destination, uint options,
            out RouteRow route, out SockaddrInet bestSource)
        {
            bool isSecondary = index == secondary.Index;
            route = new() { Index = index, Luid = isSecondary ? secondary.Luid : primary.Luid,
                PrefixLength = isSecondary ? (byte)25 : (byte)24 };
            bestSource = SockaddrInet.From(destination.Family == (ushort)AddressFamily.InterNetwork
                ? IPAddress.Parse("192.0.2.2") : IPAddress.Parse("fe80::2"));
            return isSecondary && secondaryRemoved ? 2u : 0u;
        }

        Check(SelectPeerRoute(address, binding, null, Lookup).Link == secondary,
            "普通拨号仍选择匹配目标的更长物理路由");
        Check(SelectPeerRoute(dns.Address, binding, dns.Link, Lookup).Link == primary &&
            SelectPeerRoute(dns6.Address, binding, dns6.Link, Lookup).Link == ipv6,
            "已配置的 DNS 保留物理网卡和地址族");

        secondaryRemoved = true;
        Check(SelectPeerRoute(address, binding, null, Lookup).Link == primary,
            "备用网卡返回 ERROR_FILE_NOT_FOUND 后仍使用可用主网卡");
        foreach (var unavailable in new[] { secondary, ipv6, primary with { Luid = 103 } })
        {
            try { SelectPeerRoute(address, binding, unavailable, Lookup); }
            catch (SocketException error) when (error.SocketErrorCode is
                SocketError.NetworkUnreachable or SocketError.AddressFamilyNotSupported)
            {
                continue;
            }
            throw new InvalidOperationException("DNS 的网卡移除、地址族不匹配或 LUID 变化时不得改走其他网卡。");
        }
        Console.WriteLine("PASS: 物理网卡移除与 DNS 接口绑定");
    }

    static async Task CheckTcpOnlyDnsAsync(byte[] query, DnsQuestion question, CancellationToken cancellation)
    {
        var pair = BindDnsPair(IPAddress.Loopback);
        using var listener = pair.Tcp;
        using var udp = pair.Udp;
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        var responder = ServeTcpReplyAsync(listener, cancellation);
        var answer = await ExchangeDnsAsync(query, question, endpoint, null, preferTcp: true, cancellation);
        await responder;
        Check(Read16(answer, 0) == 0x1234 && Read16(query, 0) == 0x1234 &&
            ReadDnsQuestion(query) == question &&
            ReadAddressAnswers(answer, question, out _).Single().Equals(IPAddress.Parse("192.0.2.42")),
            "direct TCP DNS returns the correct answer and restores the caller ID");
        Check(udp.Available == 0, "direct TCP DNS never sends a UDP datagram");

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var interrupted = ExchangeDnsAsync(query, question, endpoint, null, preferTcp: true, caller.Token);
        using var peer = await listener.AcceptTcpClientAsync(cancellation);
        using var stream = peer.GetStream();
        await ReadTcpQueryAsync(stream, cancellation);
        caller.Cancel();
        await RejectAsync<OperationCanceledException>(() => interrupted, "caller cancellation while waiting for TCP DNS reply");
        Check(udp.Available == 0, "cancelled TCP DNS never sends a UDP datagram");
    }

    static async Task CheckBoundLoopbackAsync(AddressFamily family, CancellationToken cancellation)
    {
        bool ipv4 = family == AddressFamily.InterNetwork;
        var address = ipv4 ? IPAddress.Loopback : IPAddress.IPv6Loopback;
        int index = ipv4 ? System.Net.NetworkInformation.NetworkInterface.LoopbackInterfaceIndex :
            System.Net.NetworkInformation.NetworkInterface.IPv6LoopbackInterfaceIndex;
        CheckWin32(ConvertInterfaceIndexToLuid((uint)index, out ulong luid));
        var binding = ipv4 ? new Binding(new(index, 0, address, null, []), luid, 0) :
            new Binding(new(0, index, null, address, []), 0, luid);
        var pair = BindDnsPair(address);
        using var listener = pair.Tcp;
        using var udp = pair.Udp;
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        var question = new DnsQuestion("dns.example", A, Internet);
        var responder = ServeTruncatedAsync(udp, listener, cancellation, index);
        var answer = await ExchangeDnsAsync(BuildQuery(question), question, endpoint, binding, preferTcp: false,
            cancellation, binding.EgressInterfaces.Single());
        await responder;
        Check(ReadAddressAnswers(answer, question, out _).Length == 1, "bound loopback resolver");

        using (var tcp = OpenPeerSocket(ref endpoint, SocketType.Stream, binding, out var tcpRegistration))
        using (tcpRegistration)
        {
            var tcpFlow = EgressFlow(ProtocolType.Tcp, (IPEndPoint)tcp.LocalEndPoint, endpoint);
            Check(!tcp.Connected && MatchesOwnedOutbound(tcpFlow, index, Stopwatch.GetTimestamp()),
                "TCP already bound and registered before the first SYN");
            await tcp.ConnectAsync(endpoint, cancellation);
            using var accepted = await listener.AcceptSocketAsync(cancellation);
            Check(MatchesOwnedOutbound(tcpFlow, index, Stopwatch.GetTimestamp()),
                "connected TCP remains registered without a global activation");
            var staleCapture = tcpRegistration.RegisteredAt - 1;
            tcp.Dispose();
            long tail = Stopwatch.GetTimestamp();
            Check(MatchesOwnedOutbound(tcpFlow, index, tail, NativeTcpFlags.Fin | NativeTcpFlags.Ack) &&
                MatchesOwnedOutbound(tcpFlow, index, tail, NativeTcpFlags.Rst) &&
                MatchesOwnedOutbound(tcpFlow, index, tail, NativeTcpFlags.Ack),
                "Windows TCP teardown is still owned after the socket handle closes");
            Check(!MatchesOwnedOutbound(tcpFlow, index, tail, NativeTcpFlags.Ack, payloadLength: 1) &&
                !MatchesOwnedOutbound(tcpFlow, index, staleCapture, NativeTcpFlags.Rst) &&
                !MatchesOwnedOutbound(tcpFlow, index + 1, tail, NativeTcpFlags.Rst),
                "closed TCP does not exempt payload, older captures or another interface");
            Check(!MatchesOwnedOutbound(tcpFlow, index, tail, NativeTcpFlags.Syn) &&
                !MatchesOwnedOutbound(tcpFlow, index, tail, NativeTcpFlags.Ack),
                "a new TCP handshake and its subsequent packets are no longer owned");
        }

        using var datagram = OpenPeerSocket(ref endpoint, SocketType.Dgram, binding, out var registration);
        using var udpRegistration = registration;
        var local = (IPEndPoint)datagram.LocalEndPoint;
        var flow = EgressFlow(ProtocolType.Udp, local, endpoint);
        long originalCapture = Stopwatch.GetTimestamp();
        Check(MatchesOwnedOutbound(flow, index, originalCapture), "UDP registered before connect/send");
        Check(!MatchesOwnedOutbound(flow, index + 1, originalCapture) &&
            !MatchesOwnedOutbound(flow with { Protocol = ProtocolType.Tcp }, index, originalCapture) &&
            !MatchesOwnedOutbound(flow with { SourcePort = 1 }, index, originalCapture) &&
            !MatchesOwnedOutbound(flow with { DestinationPort = 1 }, index, originalCapture) &&
            !MatchesOwnedOutbound(flow with { SourceAddress = ipv4 ? IPAddress.Parse("127.0.0.2") : IPAddress.Parse("::2") },
                index, originalCapture) &&
            !MatchesOwnedOutbound(flow with { DestinationAddress = ipv4 ? IPAddress.Parse("127.0.0.2") : IPAddress.Parse("::2") },
                index, originalCapture) &&
            !MatchesOwnedOutbound(EgressFlow(ProtocolType.Udp, endpoint, local), index, originalCapture),
            "interface, protocol, both endpoint addresses and ports, and packet direction must match");
        await datagram.ConnectAsync(endpoint, cancellation);
        byte[] response = new byte[1];
        for (byte value = 1; value <= 2; value++)
        {
            await datagram.SendAsync(new byte[] { value }.AsMemory(), SocketFlags.None, cancellation);
            var request = await udp.ReceiveAsync(cancellation);
            Check(request.RemoteEndPoint.Equals(local) && request.Buffer.SequenceEqual(new byte[] { value }),
                "live UDP uses the registered source port on every send");
            await udp.SendAsync(request.Buffer.AsMemory(), request.RemoteEndPoint, cancellation);
            int received = await datagram.ReceiveAsync(response.AsMemory(), SocketFlags.None, cancellation);
            Check(received == 1 && response[0] == value && MatchesOwnedOutbound(flow, index, Stopwatch.GetTimestamp()),
                "multiple UDP replies do not retire or broaden the outbound entry");
        }

        datagram.Dispose();
        using var replacement = OpenSocket(family, SocketType.Dgram, binding.EgressInterfaces.Single());
        replacement.ExclusiveAddressUse = true;
        replacement.Bind(local);
        Check(!MatchesOwnedOutbound(flow, index, Stopwatch.GetTimestamp()),
            "closed UDP cannot exempt a different socket reusing the exact source port");
        using var replacementRegistration = RegisterBoundSocket(replacement, endpoint, index);
        udpRegistration.Dispose();
        Check(!MatchesOwnedOutbound(flow, index, originalCapture) &&
            MatchesOwnedOutbound(flow, index, Stopwatch.GetTimestamp()),
            "new registration rejects old queued packets and survives previous generation cleanup");
    }

    static NativeNatFlow EgressFlow(ProtocolType protocol, IPEndPoint local, IPEndPoint peer) =>
        new(protocol, local.Address, (ushort)local.Port, peer.Address, (ushort)peer.Port);

    static (TcpListener Tcp, UdpClient Udp) BindDnsPair(IPAddress address)
    {
        // 两种协议的动态端口保留区间不同；从非动态端口区间申请真实的双协议测试入口。
        SocketException last = null;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            var endpoint = new IPEndPoint(address, Random.Shared.Next(1024, 49152));
            var udp = new UdpClient(address.AddressFamily);
            var tcp = new TcpListener(endpoint);
            try
            {
                udp.Client.Bind(endpoint);
                tcp.Start();
                return (tcp, udp);
            }
            catch (SocketException error) when (error.SocketErrorCode is SocketError.AccessDenied or SocketError.AddressAlreadyInUse)
            {
                tcp.Stop();
                udp.Dispose();
                last = error;
            }
        }
        throw last;
    }

    static async Task ServeTruncatedAsync(UdpClient udp, TcpListener listener, CancellationToken cancellation,
        int ownedInterface = 0)
    {
        var request = await udp.ReceiveAsync(cancellation);
        if (ownedInterface != 0)
            Check(MatchesOwnedOutbound(EgressFlow(ProtocolType.Udp, request.RemoteEndPoint, (IPEndPoint)udp.Client.LocalEndPoint),
                ownedInterface, Stopwatch.GetTimestamp()), "physical DNS UDP sends on a registered socket");
        var wrongId = Reply(request.Buffer, 0x80, 1);
        wrongId[0] ^= 1;
        await udp.SendAsync(wrongId.AsMemory(), request.RemoteEndPoint, cancellation);
        var wrongName = Reply(request.Buffer, 0x80, 1);
        wrongName[DnsHeaderSize + 1] ^= 1;
        await udp.SendAsync(wrongName.AsMemory(), request.RemoteEndPoint, cancellation);
        var wrongType = Reply(request.Buffer, 0x80, 1);
        Write16(wrongType, wrongType.Length - 4, Aaaa);
        await udp.SendAsync(wrongType.AsMemory(), request.RemoteEndPoint, cancellation);
        var truncated = Reply(request.Buffer, 0x80, 2);
        truncated[2] |= 2;
        await udp.SendAsync(truncated.AsMemory(), request.RemoteEndPoint, cancellation);

        using var peer = await listener.AcceptTcpClientAsync(cancellation);
        if (ownedInterface != 0)
            Check(MatchesOwnedOutbound(EgressFlow(ProtocolType.Tcp, (IPEndPoint)peer.Client.RemoteEndPoint, (IPEndPoint)listener.LocalEndpoint),
                ownedInterface, Stopwatch.GetTimestamp()), "physical DNS TCP fallback connects on a registered socket");
        using var stream = peer.GetStream();
        var wire = await ReadTcpQueryAsync(stream, cancellation);
        Check(wire.SequenceEqual(request.Buffer), "TCP retries the same query");
        byte[] alias = [5, (byte)'a', (byte)'l', (byte)'i', (byte)'a', (byte)'s', 0xC0, 16];
        var head = Reply(wire, 0x80, 2);
        var cname = Record(Cname, alias);
        var address = Record(A, [192, 0, 2, 42]);
        address[1] = checked((byte)(head.Length + 12));
        byte[] reply = [.. head, .. cname, .. address];
        var length = new byte[2];
        Write16(length, 0, (ushort)reply.Length);
        await stream.WriteAsync(length.AsMemory(0, 1), cancellation);
        await stream.WriteAsync(length.AsMemory(1), cancellation);
        await stream.WriteAsync(reply.AsMemory(), cancellation);
    }

    static async Task ServeTcpReplyAsync(TcpListener listener, CancellationToken cancellation)
    {
        using var peer = await listener.AcceptTcpClientAsync(cancellation);
        using var stream = peer.GetStream();
        var wire = await ReadTcpQueryAsync(stream, cancellation);
        byte[] reply = [.. Reply(wire, 0x80, 1), .. Record(A, [192, 0, 2, 42])];
        var length = new byte[2];
        Write16(length, 0, (ushort)reply.Length);
        await stream.WriteAsync(length.AsMemory(), cancellation);
        await stream.WriteAsync(reply.AsMemory(), cancellation);
    }

    static async Task<byte[]> ReadTcpQueryAsync(Stream stream, CancellationToken cancellation)
    {
        var length = new byte[2];
        await stream.ReadExactlyAsync(length.AsMemory(), cancellation);
        var wire = new byte[Read16(length, 0)];
        await stream.ReadExactlyAsync(wire.AsMemory(), cancellation);
        return wire;
    }

    static async Task ServeReplyAsync(UdpClient udp, Func<byte[], byte[]> answer, CancellationToken cancellation)
    {
        var request = await udp.ReceiveAsync(cancellation);
        await udp.SendAsync(answer(request.Buffer).AsMemory(), request.RemoteEndPoint, cancellation);
    }

    static byte[] Reply(byte[] request, byte status, ushort answerCount = 0)
    {
        var response = (byte[])request.Clone();
        response[2] |= 0x80;
        response[3] = status;
        Write16(response, 6, answerCount);
        return response;
    }

    static byte[] Record(ushort type, byte[] data)
    {
        byte[] record = [0xC0, DnsHeaderSize, 0, 0, 0, (byte)Internet, 0, 0, 0, 30, 0, 0, .. data];
        Write16(record, 2, type);
        Write16(record, 10, (ushort)data.Length);
        return record;
    }

    static async Task<T> RejectAsync<T>(Func<Task> run, string label) where T : Exception
    {
        try { await run(); }
        catch (T error) { return error; }
        throw new InvalidOperationException("Expected rejection: " + label);
    }

    static void Check(bool valid, string label)
    {
        if (!valid) throw new InvalidOperationException("Unexpected result: " + label);
    }
}
