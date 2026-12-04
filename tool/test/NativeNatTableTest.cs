using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;

namespace RoutingStudio;

internal static class NativeNatTableTest
{
    private const ushort FirstPort = 40000;
    private const ushort TcpPort = 15100;
    private const ushort UdpPort = 15101;
    private static readonly NativeNatBinding Binding4 = new(IPAddress.Parse("198.18.44.1"), IPAddress.Parse("198.18.44.3"), TcpPort, UdpPort);
    private static readonly NativeNatBinding Binding6 = new(IPAddress.Parse("fd00:1234:5678:1::1"), IPAddress.Parse("fd00:1234:5678:1::3"), TcpPort, UdpPort);
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(3);
    private static int checks;

    // RFC 字段布局的固定输入和预期输出，均使用文档地址或本测试的保留网段。
    private static readonly Vector[] Vectors =
    {
        new(4, ProtocolType.Tcp, 15100, 34000, 443,
            "450000281234400040063C4AC000020AC633641484D001BB01020304000000005002FF0039FE0000",
            "450000281234400040064473C6122C03C6122C019C403AFC01020304000000005002FF00F1750000",
            "450000281234400040064473C6122C01C6122C033AFC9C400A0B0C0D0102030550122000BA4D0000",
            "450000281234400040063C4AC6336414C000020A01BB84D00A0B0C0D010203055012200002D60000"),
        new(4, ProtocolType.Udp, 15101, 34001, 53,
            "450000211234400040113C46C000020AC633641484D10035000D85750102030405",
            "45000021123440004011446FC6122C03C6122C019C403AFD000D3B670102030405",
            "4500001F1234400040114471C6122C01C6122C033AFD9C40000BCDB4AABBCC",
            "4500001F1234400040113C48C6336414C000020A003584D1000B17C3AABBCC"),
        new(6, ProtocolType.Tcp, 15100, 34000, 443,
            "600000000014064020010DB800000000000000000000000A20010DB800000000000000000000001484D001BB01020304000000005002FF00CAC00000",
            "6000000000140640FD001234567800010000000000000003FD0012345678000100000000000000019C403AFC01020304000000005002FF000A3F0000",
            "6000000000140640FD001234567800010000000000000001FD0012345678000100000000000000033AFC9C400A0B0C0D0102030550122000D3160000",
            "600000000014064020010DB800000000000000000000001420010DB800000000000000000000000A01BB84D00A0B0C0D010203055012200093980000"),
        new(6, ProtocolType.Udp, 15101, 34001, 53,
            "60000000000D114020010DB800000000000000000000000A20010DB800000000000000000000001484D10035000D16380102030405",
            "60000000000D1140FD001234567800010000000000000003FD0012345678000100000000000000019C403AFD000D54300102030405",
            "60000000000B1140FD001234567800010000000000000001FD0012345678000100000000000000033AFD9C40000BE67DAABBCC",
            "60000000000B114020010DB800000000000000000000001420010DB800000000000000000000000A003584D1000BA885AABBCC")
    };

    public static int Run()
    {
        checks = 0;
        WireVectors();
        DirectionAndPacketRejections();
        FlowIsolation();
        AgingAndRelease();
        TcpTailUsesIndependentDeadline();
        ParallelAllocation();
        return checks;
    }

    private static NativeNatTable Table(ManualClock clock = null, ushort last = FirstPort) =>
        new(Binding4, Binding6, FirstPort, last, Idle, Grace, clock);

    private static void WireVectors()
    {
        var table = Table();
        foreach (Vector v in Vectors)
        {
            byte[] outbound = Bytes(v.Original);
            byte[] inbound = Bytes(v.Listener);
            WireChecksum(outbound);
            WireChecksum(inbound);

            NativeNatResult sent = table.TranslateOutbound(outbound, "browser.exe");
            Equal(NativeNatStatus.Success, sent.Status, "正向翻译");
            Equal(FirstPort, sent.Entry.NatPort, "四个地址族/协议端口池独立");
            Equal("browser.exe", sent.Entry.Process, "保留原进程");
            CheckFlow(sent.Entry.OriginalFlow, v);
            Equal(v.Rewritten, Convert.ToHexString(outbound), "正向输出与独立固定报文相同");
            WireChecksum(outbound);
            Equal(v.ListenerPort, GetWord(outbound, HeaderLength(outbound) + 2), "正向选中该协议的监听端口");

            NativeNatBinding binding = v.Version == 4 ? Binding4 : Binding6;
            Equal(true, table.TryGetByPeer(new IPEndPoint(binding.FakePeerAddress, FirstPort), v.Protocol, out NativeNatEntry accepted),
                "监听器按对端查表");
            Equal(sent.Entry, accepted, "按对端取回原映射对象");
            Equal(true, table.MarkActive(accepted), "首次认领");
            Equal(false, table.MarkActive(accepted), "重复认领失败");
            NativeNatResult received = table.TranslateInbound(inbound);
            Equal(NativeNatStatus.Success, received.Status, "反向翻译");
            Equal(accepted, received.Entry, "反向命中原映射");
            Equal(v.Restored, Convert.ToHexString(inbound), "反向输出与独立固定报文相同");
            WireChecksum(inbound);
        }
    }

    private static void CheckFlow(NativeNatFlow flow, Vector v)
    {
        bool ipv4 = v.Version == 4;
        Equal(v.Protocol, flow.Protocol, "原五元组协议");
        Equal(IPAddress.Parse(ipv4 ? "192.0.2.10" : "2001:db8::a"), flow.SourceAddress, "原源地址");
        Equal(v.SourcePort, flow.SourcePort, "原源端口");
        Equal(IPAddress.Parse(ipv4 ? "198.51.100.20" : "2001:db8::14"), flow.DestinationAddress, "原目标地址");
        Equal(v.DestinationPort, flow.DestinationPort, "原目标端口");
    }

    private static void DirectionAndPacketRejections()
    {
        var table = Table();
        Vector v = Vectors[0];
        byte[] packet = Bytes(v.Listener);
        NoChange(packet, table.TranslateInbound, NativeNatStatus.NoMapping, "正确反向端点但端口未知");
        Equal(NativeNatStatus.Success, table.TranslateOutbound(Bytes(v.Original)).Status, "建立前置映射");

        foreach (int offset in new[] { 15, 19, 21 })
        {
            packet = Bytes(v.Listener);
            packet[offset] ^= 1;
            RepairWireChecksum(packet);
            NoChange(packet, table.TranslateInbound, NativeNatStatus.NotListenerReply, "反向源 IP、目标 IP、监听端口都必须精确匹配");
        }
        packet = ChangeWord(v.Listener, 22, (ushort)(FirstPort + 1));
        NoChange(packet, table.TranslateInbound, NativeNatStatus.NoMapping, "匹配地址也不能重写未知反向端口");
        NoChange(Bytes(v.Listener), p => table.TranslateOutbound(p), NativeNatStatus.ReservedEndpoint, "反向包不会被正向方法重新建表");
        NoChange(Bytes(v.Rewritten), p => table.TranslateOutbound(p), NativeNatStatus.ReservedEndpoint, "改过的正向包不会被重新建表");
        Equal(false, table.TryGetByPeer(new IPEndPoint(Binding4.TunAddress, FirstPort), ProtocolType.Tcp, out _), "对端不能是 TUN 地址");
        Equal(false, table.TryGetByPeer(new IPEndPoint(Binding4.FakePeerAddress, FirstPort), ProtocolType.Udp, out _), "对端端口不跨协议命中");
        Equal(false, table.TryGetByPeer(new IPEndPoint(Binding6.FakePeerAddress, FirstPort), ProtocolType.Tcp, out _), "对端不跨地址族命中");

        packet = Bytes(v.Original);
        packet[33] = 0x10;
        RepairWireChecksum(packet);
        NoChange(packet, p => Table().TranslateOutbound(p), NativeNatStatus.TcpSynRequired, "未知 ACK 不建映射");
        packet[33] = 0x12;
        RepairWireChecksum(packet);
        NoChange(packet, p => Table().TranslateOutbound(p), NativeNatStatus.TcpSynRequired, "未知 SYN-ACK 不建映射");

        packet = Bytes(v.Original).AsSpan(0, 36).ToArray();
        SetWord(packet, 2, 36);
        SetWord(packet, 6, 0x2000);
        SetWord(packet, 10, 0);
        SetWord(packet, 10, ReferenceChecksum(packet.AsSpan(0, 20)));
        Equal(NativeIpPacketStatus.UnsupportedFragment,
            NoChange(packet, p => table.TranslateOutbound(p), NativeNatStatus.PacketRejected, "拒绝 IPv4 分片").PacketStatus, "保留分片的具体状态");
        byte[] ipv6 = Bytes(Vectors[2].Original);
        packet = new byte[ipv6.Length + 8];
        ipv6.AsSpan(0, 40).CopyTo(packet);
        ipv6.AsSpan(40).CopyTo(packet.AsSpan(48));
        SetWord(packet, 4, (ushort)(packet.Length - 40));
        packet[6] = 44;
        packet[40] = 6;
        Equal(NativeIpPacketStatus.UnsupportedFragment,
            NoChange(packet, table.TranslateInbound, NativeNatStatus.PacketRejected, "拒绝 IPv6 分片").PacketStatus, "保留 IPv6 分片状态");
        packet[6] = 60;
        Equal(NativeIpPacketStatus.UnsupportedIpv6Extension,
            NoChange(packet, table.TranslateInbound, NativeNatStatus.PacketRejected, "拒绝 IPv6 扩展头").PacketStatus, "保留扩展头状态");
        packet = Bytes(v.Original);
        packet[^1] ^= 1;
        Equal(NativeIpPacketStatus.InvalidChecksum,
            NoChange(packet, p => table.TranslateOutbound(p), NativeNatStatus.PacketRejected, "坏校验包不改写").PacketStatus, "保留校验错误");

        var ipv4Only = new NativeNatTable(Binding4, null, FirstPort, FirstPort, Idle, Grace);
        NoChange(ipv6, p => ipv4Only.TranslateOutbound(p), NativeNatStatus.FamilyNotConfigured, "禁用的地址族不分配");
    }

    private static void FlowIsolation()
    {
        var table = Table(last: FirstPort + 1);
        Vector tcp = Vectors[0];
        NativeNatEntry first = table.TranslateOutbound(Bytes(tcp.Original), "one.exe").Entry;
        Equal(first, table.TranslateOutbound(Bytes(tcp.Original), "ONE.EXE").Entry, "SYN 重传复用同一个映射");
        NoChange(Bytes(tcp.Original), p => table.TranslateOutbound(p, "other.exe"), NativeNatStatus.FlowConflict, "同五元组不可抢占已知进程");
        byte[] changedSequence = ChangeWord(tcp.Original, 26, 17);
        NoChange(changedSequence, p => table.TranslateOutbound(p), NativeNatStatus.FlowConflict, "同五元组不同起始序号不可复用");

        byte[] changedTarget = ChangeWord(tcp.Original, 22, 8443);
        NativeNatResult alternate = table.TranslateOutbound(changedTarget, "one.exe");
        Equal(NativeNatStatus.Success, alternate.Status, "相同源端口访问另一原目标仍能建表");
        Equal((ushort)(FirstPort + 1), alternate.Entry.NatPort, "不同目标不共享端口");
        byte[] reply2 = ChangeWord(tcp.Listener, 22, (ushort)(FirstPort + 1));
        Equal(alternate.Entry, table.TranslateInbound(reply2).Entry, "第二个流单独命中");
        Equal((ushort)8443, GetWord(reply2, 20), "第二个流回复来自自己的原目标端口");
        WireChecksum(reply2);
        NoChange(ChangeWord(tcp.Original, 20, 34999), p => table.TranslateOutbound(p), NativeNatStatus.PortPoolExhausted, "耗尽时不覆盖已有映射");

        byte[] localSource = Bytes(tcp.Original);
        Binding4.TunAddress.GetAddressBytes().CopyTo(localSource, 12);
        RepairWireChecksum(localSource);
        Equal(NativeNatStatus.Success, Table().TranslateOutbound(localSource).Status, "应用选用 TUN 源地址仍可翻译");

        NativeNatEntry ipv6 = table.TranslateOutbound(Bytes(Vectors[2].Original)).Entry;
        ipv6.OriginalFlow.SourceAddress.ScopeId = 23;
        Equal(ipv6, table.TranslateOutbound(Bytes(Vectors[2].Original)).Entry, "返回的地址不能改变表中的键");
    }

    private static void AgingAndRelease()
    {
        var clock = new ManualClock();
        var table = Table(clock);
        Vector tcp = Vectors[0], udp = Vectors[1];
        var peer = new IPEndPoint(Binding4.FakePeerAddress, FirstPort);
        NativeNatEntry active = table.TranslateOutbound(Bytes(tcp.Original)).Entry;
        NativeNatEntry idle = table.TranslateOutbound(Bytes(udp.Original)).Entry;
        Equal(true, table.MarkActive(active), "认领 TCP");
        clock.Advance(Idle - TimeSpan.FromTicks(1));
        Equal(0, table.Prune(), "未到临界点不回收");
        Equal(idle, table.TranslateOutbound(Bytes(udp.Original)).Entry, "UDP 活动刷新空闲期限");
        clock.Advance(Idle);
        Equal(1, table.Prune(), "在空闲期限精确回收 UDP");
        Equal(false, table.TryGetByPeer(peer, ProtocolType.Udp, out _), "过期 UDP 对端消失");
        Equal(true, table.TryGetByPeer(peer, ProtocolType.Tcp, out NativeNatEntry retained), "活跃 TCP 跨空闲期限保留");
        Equal(active, retained, "仍是同一条活跃连接");

        Equal(true, table.Release(active), "释放后进入收尾期");
        Equal(false, table.TryGetByPeer(peer, ProtocolType.Tcp, out _), "收尾期不再交给新的监听器");
        Equal(false, table.MarkActive(active), "不能重新认领收尾中的映射");
        NoChange(Bytes(tcp.Original), p => table.TranslateOutbound(p), NativeNatStatus.FlowClosing, "收尾期拒绝同五元组新 SYN");
        NoChange(ChangeWord(tcp.Original, 20, 34999), p => table.TranslateOutbound(p), NativeNatStatus.PortPoolExhausted, "收尾占用端口");
        clock.Advance(Grace - TimeSpan.FromTicks(1));
        byte[] fin = Bytes(tcp.Listener);
        fin[33] = 0x11;
        RepairWireChecksum(fin);
        Equal(active, table.TranslateInbound(fin).Entry, "保留期最后一刻仍翻译 FIN");
        byte[] ack = Bytes(tcp.Original);
        ack[33] = 0x10;
        RepairWireChecksum(ack);
        Equal(active, table.TranslateOutbound(ack).Entry, "收尾仍翻译原应用的 ACK");
        Equal(false, table.Release(active), "多次释放不能延长保留期");
        clock.Advance(TimeSpan.FromTicks(1));
        Equal(1, table.Prune(), "尾包不会延长收尾期");
        NoChange(Bytes(tcp.Listener), table.TranslateInbound, NativeNatStatus.NoMapping, "回收后尾包无映射");
        Equal(false, table.MarkActive(active), "过期对象不能认领");

        NativeNatEntry replacement = table.TranslateOutbound(Bytes(tcp.Original)).Entry;
        Equal(active.NatPort, replacement.NatPort, "端口可重用");
        Equal(false, ReferenceEquals(active, replacement), "重用端口也分配新映射对象");
        Equal(false, table.Release(active), "旧对象不能关闭复用端口的新映射");
        clock.Advance(Idle);
        Equal(false, table.TryGetByPeer(peer, ProtocolType.Tcp, out _), "查询时也会淘汰过期映射");
        Equal(0, table.Prune(), "按需回收也移去正向索引");
    }

    private static void TcpTailUsesIndependentDeadline()
    {
        var clock = new ManualClock();
        var tcpGrace = TimeSpan.FromMinutes(2);
        var table = new NativeNatTable(Binding4, Binding6, FirstPort, FirstPort, Idle, Grace, clock,
            tcpCloseGrace: tcpGrace);
        Vector tcp = Vectors[0], udp = Vectors[1];
        NativeNatEntry oldTcp = table.TranslateOutbound(Bytes(tcp.Original)).Entry;
        NativeNatEntry oldUdp = table.TranslateOutbound(Bytes(udp.Original)).Entry;
        Equal(true, table.MarkActive(oldTcp), "监听器认领 TCP");
        Equal(true, table.MarkActive(oldUdp), "监听器认领 UDP");
        Equal(true, table.Release(oldTcp), "Relay 结束时 TCP 进入收尾");
        Equal(true, table.Release(oldUdp), "UDP 按原期限回收");
        clock.Advance(TimeSpan.FromSeconds(12));

        Equal(false, table.IsRetained(oldUdp), "延长 TCP 收尾不影响 UDP");
        Equal(true, table.IsRetained(oldTcp), "跨过 UDP 期限及原用例时间仍保留 TCP");
        byte[] ack = Bytes(tcp.Original);
        ack[33] = 0x10;
        RepairWireChecksum(ack);
        Equal(oldTcp, table.TranslateOutbound((byte[])ack.Clone(), expected: oldTcp).Entry, "Relay 结束后原 ACK 仍发给旧映射");
        byte[] fin = Bytes(tcp.Listener);
        fin[33] = 0x11;
        RepairWireChecksum(fin);
        Equal(oldTcp, table.TranslateInbound(fin).Entry, "Relay 结束后旧 FIN 重传仍回注");
        NoChange(ChangeWord(tcp.Original, 20, 34999), p => table.TranslateOutbound(p),
            NativeNatStatus.PortPoolExhausted, "尚未确认的尾包期间不复用端口");
        clock.Advance(tcpGrace - TimeSpan.FromSeconds(12));
        Equal(false, table.IsRetained(oldTcp), "ACK 或 FIN 重传不延长硬截止期限");

        var replacement = table.TranslateOutbound(Bytes(tcp.Original)).Entry;
        Equal(oldTcp.NatPort, replacement.NatPort, "截止后可以复用原端口");
        NoChange(ack, p => table.TranslateOutbound(p, expected: oldTcp), NativeNatStatus.NoMapping,
            "旧队列中的 ACK 不能命中复用的新映射");
    }

    private static void ParallelAllocation()
    {
        var table = Table(last: FirstPort + 3);
        Vector tcp = Vectors[0];
        var results = new NativeNatResult[24];
        Parallel.For(0, results.Length, i =>
        {
            byte[] packet = ChangeWord(tcp.Original, 20, (ushort)(34000 + i));
            results[i] = table.TranslateOutbound(packet);
        });

        var ports = new HashSet<ushort>();
        foreach (NativeNatResult result in results)
        {
            if (result.Status == NativeNatStatus.Success)
                Equal(true, ports.Add(result.Entry.NatPort), "并发分配不能产生相同端口");
            else
                Equal(NativeNatStatus.PortPoolExhausted, result.Status, "并发超额返回耗尽");
        }
        Equal(4, ports.Count, "四个槽位全部可用");
    }

    private delegate NativeNatResult Translate(Span<byte> packet);

    private static NativeNatResult NoChange(byte[] packet, Translate translate, NativeNatStatus expected, string description)
    {
        byte[] original = (byte[])packet.Clone();
        NativeNatResult result = translate(packet);
        Equal(expected, result.Status, description);
        Equal<NativeNatEntry>(null, result.Entry, "拒绝时无映射输出");
        Equal(true, packet.AsSpan().SequenceEqual(original), "拒绝不改字节");
        return result;
    }

    private static byte[] Bytes(string hex) => Convert.FromHexString(hex);

    private static byte[] ChangeWord(string hex, int offset, ushort value)
    {
        byte[] packet = Bytes(hex);
        SetWord(packet, offset, value);
        RepairWireChecksum(packet);
        return packet;
    }

    private static ushort GetWord(byte[] bytes, int offset) => (ushort)(bytes[offset] * 256 + bytes[offset + 1]);

    private static void SetWord(byte[] bytes, int offset, ushort value)
    {
        bytes[offset] = (byte)(value / 256);
        bytes[offset + 1] = (byte)(value % 256);
    }

    private static int HeaderLength(byte[] packet) => packet[0] >> 4 == 4 ? (packet[0] & 15) * 4 : 40;

    private static void RepairWireChecksum(byte[] packet)
    {
        bool ipv4 = packet[0] >> 4 == 4;
        int header = HeaderLength(packet);
        if (ipv4)
        {
            SetWord(packet, 10, 0);
            SetWord(packet, 10, ReferenceChecksum(packet.AsSpan(0, header)));
        }
        bool udp = packet[ipv4 ? 9 : 6] == 17;
        int checksumOffset = header + (udp ? 6 : 16);
        SetWord(packet, checksumOffset, 0);
        ushort checksum = PseudoHeaderChecksum(packet, ipv4, header);
        SetWord(packet, checksumOffset, checksum == 0 && udp ? ushort.MaxValue : checksum);
    }

    private static void WireChecksum(byte[] packet)
    {
        bool ipv4 = packet[0] >> 4 == 4;
        int header = HeaderLength(packet);
        if (ipv4) Equal((ushort)0, ReferenceChecksum(packet.AsSpan(0, header)), "独立验证 IPv4 头校验和");
        Equal((ushort)0, PseudoHeaderChecksum(packet, ipv4, header), "独立验证传输伪头校验和");
    }

    private static ushort PseudoHeaderChecksum(byte[] packet, bool ipv4, int header)
    {
        int prefixLength = ipv4 ? 12 : 40;
        int length = packet.Length - header;
        var pseudo = new byte[prefixLength + length];
        Array.Copy(packet, ipv4 ? 12 : 8, pseudo, 0, ipv4 ? 8 : 32);
        SetWord(pseudo, ipv4 ? 10 : 34, (ushort)length);
        pseudo[ipv4 ? 9 : 39] = packet[ipv4 ? 9 : 6];
        Array.Copy(packet, header, pseudo, prefixLength, length);
        return ReferenceChecksum(pseudo);
    }

    // 独立拼装伪头，使用模 65535 折叠；不调用生产重写器计算期望值。
    private static ushort ReferenceChecksum(ReadOnlySpan<byte> bytes)
    {
        long sum = 0;
        for (int i = 0; i < bytes.Length; i++)
            sum += bytes[i] * (i % 2 == 0 ? 256 : 1);
        return sum == 0 ? ushort.MaxValue : (ushort)(65534 - (sum - 1) % 65535);
    }

    private static void Equal<T>(T expected, T actual, string reason)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"检查 {checks + 1} 失败：{reason}。");
        checks++;
    }

    private sealed record Vector(int Version, ProtocolType Protocol, ushort ListenerPort, ushort SourcePort, ushort DestinationPort,
        string Original, string Rewritten, string Listener, string Restored);

    private sealed class ManualClock : TimeProvider
    {
        private long now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => now;
        internal void Advance(TimeSpan elapsed) => now += elapsed.Ticks;
    }
}
