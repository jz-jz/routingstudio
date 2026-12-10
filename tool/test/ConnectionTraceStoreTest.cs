namespace RoutingStudio;

internal static class ConnectionTraceStoreTest
{
    public static int Run()
    {
        OptInAndStop();
        PreservesPacketHeadersAndOpaqueBytes();
        PaginatesAndEvictsOldRecords();
        LimitsBytesPerRecordAndAcrossFlows();
        AccountsForConcurrentWrites();
        return 5;
    }

    private static void OptInAndStop()
    {
        var store = new ConnectionTraceStore();
        var flow = Guid.NewGuid();
        var other = Guid.NewGuid();
        byte[] payload = "test message"u8.ToArray();
        Require(!store.Record(flow, payload, "stream", "outbound"), "默认关闭");
        Require(!store.Read(flow, 0).recording && store.Read(flow, 0).items.Length == 0, "没有历史报文");
        Require(store.SetEnabled(flow, true) && store.IsRecording(flow), "手动开始");
        Require(!store.Record(other, payload, "stream", "outbound"), "仅记录选中的连接");

        Require(store.Record(flow, payload, "stream", "outbound", ConnectionTraceContent.Plaintext),
            "记录开启后的流字节");
        payload[0] = (byte)'X';
        var first = store.Read(flow, 0).items.Single();
        Require(first.text == "test message" && first.hex.StartsWith("7465") && first.headers == null &&
            first.kind == "stream" && first.direction == "outbound", "流字节独立复制，不生成报文头");

        store.SetEnabled(flow, false);
        Require(!store.IsRecording(flow) && !store.Record(flow, payload, "stream", "inbound"),
            "停止后的数据不进入记录");
        Require(store.Read(flow, 0).items.Length == 1 && store.Read(flow, first.sequence).items.Length == 0,
            "停止后保留已记录数据");
        Require(store.SetEnabled(flow, true) && store.Record(flow, "future"u8.ToArray(), "stream", "inbound"),
            "重新开启后只记录新数据");
        store.Complete(flow);
        var closed = store.Read(flow, first.sequence);
        Require(!closed.recording && closed.ended && closed.items.Single().hex == "667574757265" && !store.SetEnabled(flow, true),
            "连接结束后可查看，也不能继续记录");
    }

    private static void PreservesPacketHeadersAndOpaqueBytes()
    {
        var store = new ConnectionTraceStore();
        var flow = Guid.NewGuid();
        store.SetEnabled(flow, true);

        const string udp4 = "4500001F1234400040113C63C0000201C633640230390035000B1ED0616263";
        byte[] udp = Convert.FromHexString(udp4);
        Require(store.Record(flow, udp, "packet", "outbound", ConnectionTraceContent.Plaintext),
            "记录合成 IPv4 UDP 报文");
        var first = store.Read(flow, 0).items.Single();
        Require(first.hex == udp4 && first.text == "abc" && first.kind == "packet" && first.length == udp.Length &&
            first.headers is { ipVersion: 4, sourceAddress: "192.0.2.1", destinationAddress: "198.51.100.2",
                hopLimit: 64, ipChecksum: 0x3C63, protocol: "udp", sourcePort: 12345, destinationPort: 53,
                payloadLength: 3, transportChecksum: 0x1ED0, udpLength: 11, tcpSequence: null },
            "UDP 报文保留原字节、真实报文头和载荷文本");

        const string tcp6 = "6A1234560019064020010DB800000000000000000000000120010DB800000000000000000000000201BB9001F0000001000000025010200013FD0000DEADBEEF01";
        byte[] tcp = Convert.FromHexString(tcp6);
        Require(NativeIpPacket.Read(tcp, out var info) == NativeIpPacketStatus.Success &&
            store.Record(flow, tcp, "packet", "inbound", ConnectionTraceContent.Encrypted, info),
            "记录合成 IPv6 TCP 报文");
        var second = store.Read(flow, first.sequence).items.Single();
        Require(second.hex == tcp6 && second.text == null && second.content == "encrypted" && second.direction == "inbound" &&
            second.headers is { ipVersion: 6, sourceAddress: "2001:db8::1", destinationAddress: "2001:db8::2",
                ipChecksum: null, protocol: "tcp", tcpSequence: 0xF0000001, tcpAcknowledgment: 2,
                tcpFlags: "Ack", tcpWindow: 8192, udpLength: null }, "加密报文保留真实 TCP 字段且不生成文本");
    }

    private static void PaginatesAndEvictsOldRecords()
    {
        var store = new ConnectionTraceStore();
        var flow = Guid.NewGuid();
        store.SetEnabled(flow, true);
        store.Record(flow, "removed"u8.ToArray(), "stream", "outbound");
        byte[] kept = "kept"u8.ToArray();
        for (int index = 0; index < 256; index++)
            store.Record(flow, kept, "stream", "outbound");

        var first = store.Read(flow, 0, limit: 100);
        var second = store.Read(flow, first.nextAfter);
        Require(first.items.Length == 16 && first.hasMore && first.dropped == 1 && first.items[0].sequence == 2,
            "逐流条数限制与丢失计数");
        Require(second.items.Length == 16 && second.items[0].sequence == first.nextAfter + 1 && second.hasMore,
            "游标严格从上一页最后一条之后读取");
        var tail = store.Read(flow, second.nextAfter);
        while (tail.hasMore) tail = store.Read(flow, tail.nextAfter);
        var empty = store.Read(flow, tail.nextAfter);
        Require(tail.nextAfter == 257 && empty.items.Length == 0 && empty.nextAfter == tail.nextAfter,
            "空页保留游标");
    }

    private static void LimitsBytesPerRecordAndAcrossFlows()
    {
        var store = new ConnectionTraceStore();
        var oldest = Guid.NewGuid();
        byte[] payload = new byte[64 * 1024 + 1];
        store.SetEnabled(oldest, true);
        store.Record(oldest, payload, "stream", "outbound");
        var truncated = store.Read(oldest, 0).items.Single();
        Require(truncated.truncated && truncated.length == 65537 && truncated.capturedLength == 65536 &&
            truncated.hex.Length == 131072, "保留单项原始长度并按字节截断");

        for (int index = 0; index < 4; index++)
            store.Record(oldest, payload, "stream", "outbound");
        Require(store.Read(oldest, 0).items.Length == 4 && store.Read(oldest, 0).dropped == 1, "逐流字节上限");
        for (int index = 0; index < 128; index++)
        {
            var flow = Guid.NewGuid();
            store.SetEnabled(flow, true);
            for (int record = 0; record < 4; record++)
                store.Record(flow, payload, "stream", "inbound");
        }
        var evicted = store.Read(oldest, 0);
        Require(evicted.recording && evicted.items.Length == 0 && evicted.dropped == 5, "全局字节上限淘汰最早数据");
    }

    private static void AccountsForConcurrentWrites()
    {
        var store = new ConnectionTraceStore();
        var flow = Guid.NewGuid();
        store.SetEnabled(flow, true);
        const int attempts = 256;
        byte[] payload = "data"u8.ToArray();
        Parallel.For(0, attempts, _ => store.Record(flow, payload, "stream", "outbound"));
        store.SetEnabled(flow, false);
        int saved = 0;
        var page = store.Read(flow, 0);
        while (true)
        {
            saved += page.items.Length;
            if (!page.hasMore) break;
            page = store.Read(flow, page.nextAfter);
        }
        Require(saved > 0 && saved + page.dropped == attempts, "竞争导致的丢弃纳入记录统计");
    }

    private static void Require(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException($"报文存储检查失败：{scenario}");
    }
}
