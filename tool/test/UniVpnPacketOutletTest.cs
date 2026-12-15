using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RoutingStudio;

internal static class UniVpnPacketOutletTest
{
    private static readonly IPAddress Lease = IPAddress.Parse("192.0.2.88");
    private static readonly IPAddress AppA = IPAddress.Parse("192.0.2.10");
    private static readonly IPAddress AppB = IPAddress.Parse("192.0.2.11");
    private static readonly IPAddress Remote = IPAddress.Parse("198.51.100.99");
    private static readonly IPAddress Spoof = IPAddress.Parse("198.51.100.98");

    public static void Run()
    {
        VerifyAddressAndChecksums();
        VerifyPinnedFlowRetirement();
    }

    private static void VerifyAddressAndChecksums()
    {
        var clock = new Clock();
        var table = new UniVpnPacketOutlet.PacketMap(Lease, clock);
        var udp = Build(AppA, 51200, Remote, 53, false, [0x01, 0x77, 0x80], omitUdpChecksum: true);
        var original = udp.ToArray();
        Need(table.TranslateOutbound(udp) == NativeNatStatus.Success, "IPv4 UDP 可从省略校验和变为有效校验和");
        ushort first = Port(udp, 20);
        Need(IsAddress(udp, 12, Lease) && IsAddress(udp, 16, Remote) && Port(udp, 22) == 53 &&
            first >= 49152 && Valid(udp) && Port(udp, 26) != 0 &&
            udp.AsSpan(28).SequenceEqual(original.AsSpan(28)), "UDP 出站地址、端口、奇数字节校验与负载");
        Need(table.TranslateOutbound(original) == NativeNatStatus.Success && Port(original, 20) == first,
            "同五元组固定使用同一 NAT 端口");
        var others = new[]
        {
            Build(AppB,51200,Remote,53,false,[2]),
            Build(AppA,51201,Remote,53,false,[2]),
            Build(AppA,51200,Spoof,53,false,[2]),
            Build(AppA,51200,Remote,54,false,[2]),
            Build(AppA,51200,Remote,53,true,[],flags:2,seq:900)
        };
        var ports = new HashSet<ushort> { first };
        foreach (byte[] packet in others)
            Need(table.TranslateOutbound(packet) == NativeNatStatus.Success && ports.Add(Port(packet, 20)) && Valid(packet),
                "原五元组任一分量变化都得到独立 NAT 端口");

        var forged = new[]
        {
            Build(Spoof,53,Lease,first,false,[3]),
            Build(Remote,54,Lease,first,false,[3]),
            Build(Remote,53,AppA,first,false,[3]),
            Build(Remote,53,Lease,first,true,[],flags:0x12)
        };
        foreach (byte[] packet in forged)
        {
            byte[] before = packet.ToArray();
            Need(table.TranslateInbound(packet) != NativeNatStatus.Success && packet.AsSpan().SequenceEqual(before),
                "错误反向协议、地址或端口不能匹配，也不修改原包");
        }
        var udpr = Build(Remote, 53, Lease, first, false, [0x04, 0x07, 0xff]);
        Need(table.TranslateInbound(udpr) == NativeNatStatus.Success && IsAddress(udpr, 12, Remote) &&
            IsAddress(udpr, 16, AppA) && Port(udpr, 22) == 51200 && Valid(udpr), "UDP 反向恢复应用地址和端口");
        var corrupt = Build(Remote, 53, Lease, first, false, [7, 8, 9]);
        corrupt[28] ^= 1;
        Need(table.TranslateInbound(corrupt) == NativeNatStatus.PacketRejected, "坏传输校验和不能注入");

        ushort tcpPort = Port(others[4],20);
        var synAck=Build(Remote,53,Lease,tcpPort,true,[],flags:0x12,seq:700,ack:901);
        Need(table.TranslateInbound(synAck) == NativeNatStatus.Success &&
            IsAddress(synAck,16,AppA) && Port(synAck,22)==51200 && Valid(synAck) &&
            BinaryPrimitives.ReadUInt32BigEndian(synAck.AsSpan(28))==901, "TCP SYN-ACK 逆向校验和及确认号");
        var retrans = Build(AppA,51200,Remote,53,true,[],flags:2,seq:900);
        Need(table.TranslateOutbound(retrans) == NativeNatStatus.Success && Port(retrans,20)==tcpPort, "TCP SYN 重传");
        var conflict = Build(AppA,51200,Remote,53,true,[],flags:2,seq:901);
        Need(table.TranslateOutbound(conflict) == NativeNatStatus.FlowConflict, "活跃的同五元组不能被不同 SYN 劫持");

        clock.Advance(TimeSpan.FromMinutes(6));
        table.Prune();
        Need(table.TranslateInbound(Build(Remote,53,Lease,first,false,[1])) == NativeNatStatus.NoMapping, "UDP 过期");
        Need(table.TranslateInbound(Build(Remote,53,Lease,tcpPort,true,[1],flags:0x11))==NativeNatStatus.Success, "TCP FIN 返回且已建立 TCP 不按 UDP 超时");
        clock.Advance(TimeSpan.FromMinutes(3));
        Need(table.TranslateOutbound(Build(AppA,51200,Remote,53,true,[],flags:0x11))==NativeNatStatus.Success, "单向 FIN 保留半关闭");
        clock.Advance(TimeSpan.FromMinutes(3));
        table.Prune();
        Need(table.TranslateInbound(Build(Remote,53,Lease,tcpPort,true,[],flags:0x10))==NativeNatStatus.NoMapping, "双向 FIN 后超时回收");
        Need(table.TranslateOutbound(Build(AppA,51200,Remote,53,true,[],flags:0x10))==NativeNatStatus.TcpSynRequired,
            "旧 ACK 不重新创建映射");

        var max = Build(AppA,51001,Remote,53,false,new byte[1372]);
        Need(table.TranslateOutbound(max)==NativeNatStatus.Success && Valid(max), "1400 字节边界");
        Need(table.TranslateOutbound(Build(AppA,51002,Remote,53,false,new byte[1373]))==NativeNatStatus.PacketRejected,
            "拒绝 1401 字节 IPv4");
        var fragment = Build(AppA,51002,Remote,53,false,[1], ipFlags:0x2000);
        Need(table.TranslateOutbound(fragment)==NativeNatStatus.PacketRejected, "拒绝 IPv4 分片");
        Need(table.TranslateOutbound(new byte[40] {0x60,0,0,0,0,0,17,64,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0})
            ==NativeNatStatus.PacketRejected, "拒绝 IPv6");
        table.Clear();
        Need(table.TranslateInbound(Build(Remote,53,Lease,Port(max,20),false,[1]))==NativeNatStatus.NoMapping, "关闭清空映射");

        var other = new UniVpnPacketOutlet.PacketMap(IPAddress.Parse("192.0.2.89"), clock);
        var isolated = Build(AppA,51200,Remote,53,false,[1]);
        Need(other.TranslateOutbound(isolated)==NativeNatStatus.Success &&
            IsAddress(isolated,12,IPAddress.Parse("192.0.2.89")) &&
            table.TranslateInbound(Build(Remote,53,IPAddress.Parse("192.0.2.89"),Port(isolated,20),false,[2]))
            ==NativeNatStatus.PacketRejected, "每个会话隔离租用地址和映射");
    }

    private static void VerifyPinnedFlowRetirement()
    {
        var clock = new Clock();
        var first = new FlowOwner(new UniVpnPacketOutlet.PacketMap(Lease, clock));
        var second = new FlowOwner(new UniVpnPacketOutlet.PacketMap(IPAddress.Parse("192.0.2.89"), clock));
        var bindings = new UniVpnPacketOutlet.OriginalFlows<FlowOwner>(
            static owner => owner.Stopping, static (owner, flow) => owner.Map.Contains(flow), clock);

        byte[] syn = Build(AppA, 51200, Remote, 443, true, [], flags: 2, seq: 1);
        Need(NativeIpPacket.Read(syn, out NativeIpPacketInfo info) == NativeIpPacketStatus.Success, "读入 TCP 首包");
        NativeNatFlow flow = UniVpnPacketOutlet.PacketMap.Flow(info);
        Need(bindings.CheckOwner(flow, first, out bool pinned) == NativeNatStatus.Success && !pinned,
            "新五元组允许第一次选路");
        Need(first.Map.TranslateOutbound(syn) == NativeNatStatus.Success, "首次选中的 NAT 表建立映射");
        bindings.Add(flow, first);
        Need(bindings.TryGet(flow, out FlowOwner chosen) && ReferenceEquals(first, chosen) &&
            bindings.CheckOwner(flow, first, out pinned) == NativeNatStatus.Success && pinned, "后续包沿用首次会话");
        Need(bindings.CheckOwner(flow, second, out pinned) == NativeNatStatus.FlowConflict && pinned,
            "同一五元组不能被另一会话抢占");

        byte[] other = Build(AppA, 51200, Remote, 444, true, [], flags: 2, seq: 1);
        Need(NativeIpPacket.Read(other, out NativeIpPacketInfo otherInfo) == NativeIpPacketStatus.Success,
            "读入不同远端端口的 TCP 首包");
        NativeNatFlow otherFlow = UniVpnPacketOutlet.PacketMap.Flow(otherInfo);
        Need(bindings.CheckOwner(otherFlow, second, out pinned) == NativeNatStatus.Success && !pinned,
            "另一五元组可独立选择第二个会话");
        Need(second.Map.TranslateOutbound(other) == NativeNatStatus.Success, "为第二会话建立映射");
        bindings.Add(otherFlow, second);

        // 先在真实报文路径观察到关闭，再由 worker 正式注销，拒绝时间不能因此延长。
        first.Stopping = true;
        Need(bindings.TryGet(flow, out chosen) && chosen == null, "断开时命中拒绝标记");
        Need(bindings.CheckOwner(flow, second, out pinned) == NativeNatStatus.FlowConflict && pinned,
            "第一会话收尾期间禁止改选第二会话");
        Need(bindings.TryGet(otherFlow, out chosen) && ReferenceEquals(second, chosen), "另一会话保持可用");
        clock.Advance(TimeSpan.FromSeconds(90));
        bindings.Retire(first);
        first.Map.Clear();
        bindings.Prune();
        Need(bindings.TryGet(flow, out chosen) && chosen == null, "清理 NAT 不会使尾包重新选路");
        clock.Advance(TimeSpan.FromSeconds(31));
        Need(!bindings.TryGet(flow, out _) &&
            bindings.CheckOwner(flow, second, out pinned) == NativeNatStatus.Success && !pinned,
            "拒绝窗口结束后该五元组才允许重新选路");

        bindings.Retire(second);
        Need(bindings.TryGet(otherFlow, out chosen) && chosen == null, "先注销 worker 也会留下拒绝标记");
        bindings.Clear();
        Need(!bindings.TryGet(otherFlow, out _), "整个出口关闭清空绑定");
    }

    private sealed class FlowOwner(UniVpnPacketOutlet.PacketMap map)
    {
        internal readonly UniVpnPacketOutlet.PacketMap Map = map;
        internal bool Stopping;
    }

    private static bool IsAddress(byte[] p, int offset, IPAddress addr) => p.AsSpan(offset,4).SequenceEqual(addr.GetAddressBytes());
    private static ushort Port(byte[] p, int offset) => BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(offset,2));
    private static void Put(byte[] p,int offset,ushort n) => BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(offset,2),n);
    internal static byte[] Build(IPAddress src, ushort sport, IPAddress dst, ushort dport, bool tcp, byte[] payload,
        byte flags=0, uint seq=0, uint ack=0, bool omitUdpChecksum=false, ushort ipFlags=0x4000)
    {
        int l4=tcp ? 20 : 8;
        var p=new byte[20+l4+payload.Length];
        p[0]=0x45; p[8]=64; p[9]=(byte)(tcp ? 6 : 17);
        Put(p,2,(ushort)p.Length); Put(p,6,ipFlags);
        src.GetAddressBytes().CopyTo(p,12);
        dst.GetAddressBytes().CopyTo(p,16);
        Put(p,20,sport); Put(p,22,dport);
        if (tcp)
        {
            BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(24),seq);
            BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(28),ack);
            p[32]=0x50;
            p[33]=flags;
            Put(p,34,65535);
        }
        else Put(p,24,(ushort)(p.Length-20));
        payload.CopyTo(p,20+l4);
        Put(p,10,CheckSum(p.AsSpan(0,20)));
        if (!omitUdpChecksum)
        {
            ushort sum=CheckSum(PseudoDatagram(p));
            Put(p,tcp?36:26,!tcp && sum==0 ? ushort.MaxValue : sum);
        }
        return p;
    }

    // 独立的逐字节基准，不调用生产 NativeIpPacket 的校验函数。
    private static ushort CheckSum(ReadOnlySpan<byte> p)
    {
        int s=0;
        for(int i=0;i<p.Length;i++)
        {
            s+=p[i] << ((i&1)==0 ? 8 : 0);
            s=(s&65535)+(s>>16);
        }
        return (ushort)(65535-s);
    }

    private static byte[] PseudoDatagram(byte[] p)
    {
        var combined=new byte[12+p.Length-20];
        p.AsSpan(12,8).CopyTo(combined);
        combined[9]=p[9];
        Put(combined,10,(ushort)(p.Length-20));
        p.AsSpan(20).CopyTo(combined.AsSpan(12));
        return combined;
    }

    private static bool Valid(byte[] packet) =>
        CheckSum(packet.AsSpan(0,20))==0 && CheckSum(PseudoDatagram(packet))==0;
    private static void Need(bool condition,string error)
    {
        if(!condition) throw new InvalidOperationException(error);
    }

    internal sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance(TimeSpan elapsed) => _ticks += elapsed.Ticks;
    }
}
