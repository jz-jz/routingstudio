using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace RoutingStudio;

internal enum NativeNatStatus
{
    Success,
    PacketRejected,
    FamilyNotConfigured,
    ReservedEndpoint,
    NotListenerReply,
    NoMapping,
    TcpSynRequired,
    PortPoolExhausted,
    FlowClosing,
    FlowConflict
}

internal readonly record struct NativeNatResult(NativeNatStatus Status, NativeNatEntry Entry = null,
    NativeIpPacketStatus PacketStatus = NativeIpPacketStatus.Success);

internal sealed record NativeNatBinding(IPAddress TunAddress, IPAddress FakePeerAddress,
    ushort TcpListenerPort, ushort UdpListenerPort);

internal readonly record struct NativeNatFlow(ProtocolType Protocol, IPAddress SourceAddress, ushort SourcePort,
    IPAddress DestinationAddress, ushort DestinationPort);

internal sealed class NativeNatEntry
{
    private readonly NativeNatFlow original;

    internal ushort NatPort { get; }
    internal string Process { get; }
    internal int IpVersion { get; }
    internal ProtocolType Protocol => original.Protocol;

    // IPAddress 的作用域等属性可变，不能把表中用作键的地址实例交给调用方。
    internal NativeNatFlow OriginalFlow => original with
    {
        SourceAddress = new IPAddress(original.SourceAddress.GetAddressBytes()),
        DestinationAddress = new IPAddress(original.DestinationAddress.GetAddressBytes())
    };

    internal NativeNatEntry(NativeNatFlow original, int ipVersion, ushort natPort, string process)
    {
        this.original = original;
        IpVersion = ipVersion;
        NatPort = natPort;
        Process = process;
    }
}

internal sealed class NativeNatTable
{
    private readonly object gate = new();
    private readonly Dictionary<NativeNatFlow, Mapping> flows = new();
    private readonly Family ipv4;
    private readonly Family ipv6;
    private readonly ushort firstPort;
    private readonly ushort lastPort;
    private readonly TimeSpan inactiveTimeout;
    private readonly TimeSpan closeGrace;
    private readonly TimeSpan tcpCloseGrace;
    private readonly TimeProvider clock;

    // 绑定地址由 TUN 所属方从保留网段选定；传 null 可禁用一个地址族。
    // NAT 端口池按地址族和传输协议独立，端口范围两端均包含。
    internal NativeNatTable(NativeNatBinding ipv4, NativeNatBinding ipv6, ushort firstPort, ushort lastPort,
        TimeSpan inactiveTimeout, TimeSpan closeGrace, TimeProvider clock = null, TimeSpan? tcpCloseGrace = null)
    {
        if (ipv4 == null && ipv6 == null)
            throw new ArgumentException("至少需要配置一个地址族。");
        if (firstPort == 0 || lastPort < firstPort)
            throw new ArgumentOutOfRangeException(nameof(firstPort), "NAT 端口范围无效。");
        if (inactiveTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(inactiveTimeout));
        if (closeGrace <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(closeGrace));
        if (tcpCloseGrace is TimeSpan tcpGrace && tcpGrace <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(tcpCloseGrace));

        this.ipv4 = ipv4 == null ? null : new Family(ipv4, AddressFamily.InterNetwork, firstPort);
        this.ipv6 = ipv6 == null ? null : new Family(ipv6, AddressFamily.InterNetworkV6, firstPort);
        this.firstPort = firstPort;
        this.lastPort = lastPort;
        this.inactiveTimeout = inactiveTimeout;
        this.closeGrace = closeGrace;
        this.tcpCloseGrace = tcpCloseGrace ?? closeGrace;
        this.clock = clock ?? TimeProvider.System;
    }

    // 仅接收原应用方向的报文。若调用方处理虚拟 DNS，先在表外分流。
    // 首包的 Process 随映射保留；后续包可以省略它。
    internal NativeNatResult TranslateOutbound(Span<byte> packet, string process = null, NativeNatEntry expected = null)
    {
        NativeIpPacketStatus parsed = NativeIpPacket.Read(packet, out NativeIpPacketInfo info);
        if (parsed != NativeIpPacketStatus.Success)
            return Rejected(parsed);
        Family family = GetFamily(info.IpVersion);
        if (family == null)
            return new NativeNatResult(NativeNatStatus.FamilyNotConfigured);
        Lane lane = family.GetLane(info.Protocol);
        if (family.FakePeer.Equals(info.SourceAddress) || family.FakePeer.Equals(info.DestinationAddress) ||
            family.Tun.Equals(info.DestinationAddress) ||
            (family.Tun.Equals(info.SourceAddress) && info.SourcePort == lane.ListenerPort))
            return new NativeNatResult(NativeNatStatus.ReservedEndpoint);

        var flow = new NativeNatFlow(info.Protocol, info.SourceAddress, info.SourcePort,
            info.DestinationAddress, info.DestinationPort);
        bool tcp = info.Protocol == ProtocolType.Tcp;
        bool initialSyn = (info.TcpFlags & (NativeTcpFlags.Syn | NativeTcpFlags.Ack | NativeTcpFlags.Rst | NativeTcpFlags.Fin))
            == NativeTcpFlags.Syn;

        lock (gate)
        {
            long now = clock.GetTimestamp();
            flows.TryGetValue(flow, out Mapping current);
            current = DropIfExpired(lane, current, now);
            // 收尾队列里可能还有旧 ACK，不能让它们命中已复用的五元组。
            if (expected != null && !ReferenceEquals(current?.Entry, expected))
                return new NativeNatResult(NativeNatStatus.NoMapping);
            if (current != null)
            {
                if (initialSyn && current.State == State.Closing)
                    return new NativeNatResult(NativeNatStatus.FlowClosing);
                if ((initialSyn && current.InitialSequence != info.TcpSequenceNumber) ||
                    (!string.IsNullOrEmpty(process) && !string.IsNullOrEmpty(current.Entry.Process) &&
                     !string.Equals(process, current.Entry.Process, StringComparison.OrdinalIgnoreCase)))
                    return new NativeNatResult(NativeNatStatus.FlowConflict);
                return Rewrite(packet, current, now, family.FakePeer, current.Entry.NatPort, family.Tun, lane.ListenerPort);
            }

            if (tcp && !initialSyn)
                return new NativeNatResult(NativeNatStatus.TcpSynRequired);
            if (!TryFindPort(lane, now, out ushort port))
                return new NativeNatResult(NativeNatStatus.PortPoolExhausted);

            NativeIpPacketStatus changed = NativeIpPacket.RewriteEndpoints(packet, family.FakePeer, port,
                family.Tun, lane.ListenerPort);
            if (changed != NativeIpPacketStatus.Success)
                return Rejected(changed);

            var entry = new NativeNatEntry(flow, info.IpVersion, port, process);
            var mapping = new Mapping(flow, entry, info.TcpSequenceNumber, now);
            flows.Add(flow, mapping);
            lane.Mappings.Add(port, mapping);
            lane.NextPort = NextPort(port);
            return new NativeNatResult(NativeNatStatus.Success, entry);
        }
    }

    // 仅翻译此地址族和协议的本地监听器到模拟对端的报文；未知端口不会回落到正向分配。
    internal NativeNatResult TranslateInbound(Span<byte> packet)
    {
        NativeIpPacketStatus parsed = NativeIpPacket.Read(packet, out NativeIpPacketInfo info);
        if (parsed != NativeIpPacketStatus.Success)
            return Rejected(parsed);
        Family family = GetFamily(info.IpVersion);
        if (family == null)
            return new NativeNatResult(NativeNatStatus.FamilyNotConfigured);
        Lane lane = family.GetLane(info.Protocol);
        if (!family.Tun.Equals(info.SourceAddress) || info.SourcePort != lane.ListenerPort ||
            !family.FakePeer.Equals(info.DestinationAddress))
            return new NativeNatResult(NativeNatStatus.NotListenerReply);

        lock (gate)
        {
            long now = clock.GetTimestamp();
            Mapping mapping = FindPort(lane, info.DestinationPort, now);
            if (mapping == null)
                return new NativeNatResult(NativeNatStatus.NoMapping);
            NativeNatFlow flow = mapping.Flow;
            return Rewrite(packet, mapping, now, flow.DestinationAddress, flow.DestinationPort,
                flow.SourceAddress, flow.SourcePort);
        }
    }

    // TCP 传入 accepted socket 的 RemoteEndPoint；UDP 传入收到报文时的对端。
    // 正在回收的映射只用于翻译尾包，不再交给新的监听器处理方。
    internal bool TryGetByPeer(IPEndPoint peer, ProtocolType protocol, out NativeNatEntry entry)
    {
        entry = null;
        Family family = peer.AddressFamily == AddressFamily.InterNetwork ? ipv4 : ipv6;
        if (family == null || (protocol != ProtocolType.Tcp && protocol != ProtocolType.Udp) ||
            !family.FakePeer.Equals(peer.Address))
            return false;
        lock (gate)
        {
            Mapping mapping = FindPort(family.GetLane(protocol), (ushort)peer.Port, clock.GetTimestamp());
            if (mapping == null || mapping.State == State.Closing)
                return false;
            entry = mapping.Entry;
            return true;
        }
    }

    // 仅首次认领成功。调用方必须在流结束后 Release；活跃映射没有空闲超时。
    internal bool MarkActive(NativeNatEntry entry)
    {
        lock (gate)
        {
            long now = clock.GetTimestamp();
            Mapping mapping = FindEntry(entry, now);
            if (mapping == null || mapping.State != State.Inactive)
                return false;
            mapping.State = State.Active;
            return true;
        }
    }

    // 映射在收尾期继续翻译 FIN/ACK 等尾包，但这些包不会延长保留期。
    internal bool Release(NativeNatEntry entry)
    {
        lock (gate)
        {
            long now = clock.GetTimestamp();
            Mapping mapping = FindEntry(entry, now);
            if (mapping == null || mapping.State == State.Closing)
                return false;
            mapping.State = State.Closing;
            mapping.Timestamp = now;
            return true;
        }
    }

    // 收尾中的映射仍为原流保留端口，但不能被新的监听器认领。
    internal bool IsRetained(NativeNatEntry entry)
    {
        lock (gate) return FindEntry(entry, clock.GetTimestamp()) != null;
    }

    internal int Prune()
    {
        lock (gate)
        {
            long now = clock.GetTimestamp();
            int removed = 0;
            // .NET 的 Dictionary 支持在枚举时调用 Remove。
            foreach (Mapping mapping in flows.Values)
                if (DropIfExpired(GetFamily(mapping.Entry.IpVersion).GetLane(mapping.Flow.Protocol), mapping, now) == null)
                    removed++;
            return removed;
        }
    }

    private Family GetFamily(int ipVersion) => ipVersion == 4 ? ipv4 : ipv6;

    private static NativeNatResult Rejected(NativeIpPacketStatus status) =>
        new(NativeNatStatus.PacketRejected, PacketStatus: status);

    private static NativeNatResult Rewrite(Span<byte> packet, Mapping mapping, long now, IPAddress source,
        ushort sourcePort, IPAddress destination, ushort destinationPort)
    {
        NativeIpPacketStatus changed = NativeIpPacket.RewriteEndpoints(packet, source, sourcePort, destination, destinationPort);
        if (changed != NativeIpPacketStatus.Success)
            return Rejected(changed);
        if (mapping.State == State.Inactive)
            mapping.Timestamp = now;
        return new NativeNatResult(NativeNatStatus.Success, mapping.Entry);
    }

    private Mapping FindEntry(NativeNatEntry entry, long now)
    {
        Family family = GetFamily(entry.IpVersion);
        if (family == null)
            return null;
        Lane lane = family.GetLane(entry.Protocol);
        if (!lane.Mappings.TryGetValue(entry.NatPort, out Mapping mapping) || !ReferenceEquals(mapping.Entry, entry))
            return null;
        return DropIfExpired(lane, mapping, now);
    }

    private Mapping FindPort(Lane lane, ushort port, long now) =>
        lane.Mappings.TryGetValue(port, out Mapping mapping) ? DropIfExpired(lane, mapping, now) : null;

    private Mapping DropIfExpired(Lane lane, Mapping mapping, long now)
    {
        if (mapping == null || mapping.State == State.Active ||
            clock.GetElapsedTime(mapping.Timestamp, now) < (mapping.State == State.Closing
                ? (mapping.Flow.Protocol == ProtocolType.Tcp ? tcpCloseGrace : closeGrace) : inactiveTimeout))
            return mapping;
        flows.Remove(mapping.Flow);
        lane.Mappings.Remove(mapping.Entry.NatPort);
        return null;
    }

    private ushort NextPort(ushort port) => port == lastPort ? firstPort : (ushort)(port + 1);

    private bool TryFindPort(Lane lane, long now, out ushort port)
    {
        port = lane.NextPort;
        do
        {
            if (FindPort(lane, port, now) == null)
                return true;
            port = NextPort(port);
        } while (port != lane.NextPort);
        return false;
    }

    private enum State { Inactive, Active, Closing }

    private sealed class Mapping(NativeNatFlow flow, NativeNatEntry entry, uint initialSequence, long now)
    {
        internal readonly NativeNatFlow Flow = flow;
        internal readonly NativeNatEntry Entry = entry;
        internal readonly uint InitialSequence = initialSequence;
        internal long Timestamp = now;
        internal State State;
    }

    private sealed class Lane(ushort listenerPort, ushort firstPort)
    {
        internal readonly ushort ListenerPort = listenerPort;
        internal readonly Dictionary<ushort, Mapping> Mappings = new();
        internal ushort NextPort = firstPort;
    }

    private sealed class Family
    {
        internal readonly IPAddress Tun;
        internal readonly IPAddress FakePeer;
        private readonly Lane tcp;
        private readonly Lane udp;

        internal Family(NativeNatBinding binding, AddressFamily expected, ushort firstPort)
        {
            if (!Matches(binding.TunAddress, expected) || !Matches(binding.FakePeerAddress, expected) ||
                binding.TunAddress.Equals(binding.FakePeerAddress) || binding.TcpListenerPort == 0 ||
                binding.UdpListenerPort == 0)
                throw new ArgumentException("NAT 绑定地址或监听端口无效。", nameof(binding));
            Tun = new IPAddress(binding.TunAddress.GetAddressBytes());
            FakePeer = new IPAddress(binding.FakePeerAddress.GetAddressBytes());
            tcp = new Lane(binding.TcpListenerPort, firstPort);
            udp = new Lane(binding.UdpListenerPort, firstPort);
        }

        internal Lane GetLane(ProtocolType protocol) => protocol == ProtocolType.Tcp ? tcp : udp;

        private static bool Matches(IPAddress address, AddressFamily family) =>
            address != null && address.AddressFamily == family &&
            (family == AddressFamily.InterNetwork || (!address.IsIPv4MappedToIPv6 && address.ScopeId == 0));
    }
}
