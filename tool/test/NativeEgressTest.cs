using System.Net;
using System.Net.Sockets;

namespace RoutingStudio;

// 单独和 NativeEgress.cs 编译；只使用真实回环对端，不启用系统出口策略。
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

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var udp = new UdpClient(endpoint);
        var server = ServeTruncatedAsync(udp, listener, cancellation);
        var answer = await ExchangeDnsAsync(query, question, endpoint, null, cancellation);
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
        var answer6 = await ExchangeDnsAsync(query6, q6, endpoint, null, cancellation);
        await udpServer;
        Check(ReadAddressAnswers(answer6, q6, out _).Single().Equals(IPAddress.Parse("2001:db8::42")), "UDP AAAA");

        var negativeServer = ServeReplyAsync(udp, request => Reply(request, 0x83), cancellation);
        var negative = await ExchangeDnsAsync(query, question, endpoint, null, cancellation);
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
        await RejectAsync<TimeoutException>(() => ExchangeDnsAsync(query, question, endpoint, null, cancellation), "DNS peer timeout");
        await dropped;
        using var cancelled = new CancellationTokenSource();
        var nextRequest = udp.ReceiveAsync(cancellation).AsTask();
        var interrupted = ExchangeDnsAsync(query, question, endpoint, null, cancelled.Token);
        await nextRequest;
        cancelled.Cancel();
        await RejectAsync<OperationCanceledException>(() => interrupted, "caller cancellation");
        await RejectAsync<InvalidOperationException>(() => QueryDnsAsync(query, null, cancellation), "DNS forwarder requires active binding");

        using var connected = await ConnectAsync("127.0.0.1", endpoint.Port, false, cancellation);
        using var accepted = await listener.AcceptSocketAsync(cancellation);
        Check(connected.Connected && accepted.Connected && connected.AddressFamily == AddressFamily.InterNetwork, "inactive IPv4 TCP");
        await RejectAsync<SocketException>(() => ConnectAsync("::1", endpoint.Port, false, cancellation), "IPv6 disabled");
        await RejectAsync<ArgumentOutOfRangeException>(() => ConnectAsync("127.0.0.1", 0, false, cancellation), "invalid port");
        Console.WriteLine("PASS: loopback TCP, DNS UDP/TCP fallback, ID/name/type checks, A/AAAA/CNAME, NXDOMAIN, malformed packets, timeout and cancellation");

        if (OperatingSystem.IsWindows())
        {
            await CheckBoundLoopbackAsync(AddressFamily.InterNetwork, cancellation);
            if (Socket.OSSupportsIPv6) await CheckBoundLoopbackAsync(AddressFamily.InterNetworkV6, cancellation);
            Console.WriteLine("PASS: Winsock unicast interface options on actual loopback TCP and DNS sockets");
        }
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
        using var listener = new TcpListener(address, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var udp = new UdpClient(endpoint);
        var question = new DnsQuestion("dns.example", A, Internet);
        var responder = ServeTruncatedAsync(udp, listener, cancellation);
        var answer = await ExchangeDnsAsync(BuildQuery(question), question, endpoint, binding, cancellation);
        await responder;
        Check(ReadAddressAnswers(answer, question, out _).Length == 1, "bound loopback resolver");
    }

    static async Task ServeTruncatedAsync(UdpClient udp, TcpListener listener, CancellationToken cancellation)
    {
        var request = await udp.ReceiveAsync(cancellation);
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
        using var stream = peer.GetStream();
        var length = new byte[2];
        await stream.ReadExactlyAsync(length.AsMemory(), cancellation);
        var wire = new byte[Read16(length, 0)];
        await stream.ReadExactlyAsync(wire.AsMemory(), cancellation);
        Check(wire.SequenceEqual(request.Buffer), "TCP retries the same query");
        byte[] alias = [5, (byte)'a', (byte)'l', (byte)'i', (byte)'a', (byte)'s', 0xC0, 16];
        var head = Reply(wire, 0x80, 2);
        var cname = Record(Cname, alias);
        var address = Record(A, [192, 0, 2, 42]);
        address[1] = checked((byte)(head.Length + 12));
        byte[] reply = [.. head, .. cname, .. address];
        Write16(length, 0, (ushort)reply.Length);
        await stream.WriteAsync(length.AsMemory(0, 1), cancellation);
        await stream.WriteAsync(length.AsMemory(1), cancellation);
        await stream.WriteAsync(reply.AsMemory(), cancellation);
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

    static async Task RejectAsync<T>(Func<Task> run, string label) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected rejection: " + label);
    }

    static void Check(bool valid, string label)
    {
        if (!valid) throw new InvalidOperationException("Unexpected result: " + label);
    }
}
