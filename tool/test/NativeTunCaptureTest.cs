using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace RoutingStudio;

internal sealed partial class NativeTunCapture
{
    internal static async Task AssertCaptureInterfaceWriteContract()
    {
        if (ReadDomain(new byte[] { 5 }, out _) || ReadDomain(new byte[] { 5, 2, 0 }, out _) ||
            !ReadDomain(new byte[] { 5, 2, 0, 2 }, out _))
            throw new InvalidOperationException("透明代理嗅探必须等完整 SOCKS5 方法表到达。");

        if (Marshal.SizeOf<IpInterfaceRow>() != 168 ||
            Marshal.OffsetOf<IpInterfaceRow>(nameof(IpInterfaceRow.UseAutomaticMetric)).ToInt32() != 44 ||
            Marshal.OffsetOf<IpInterfaceRow>(nameof(IpInterfaceRow.SitePrefixLength)).ToInt32() != 144 ||
            Marshal.OffsetOf<IpInterfaceRow>(nameof(IpInterfaceRow.Metric)).ToInt32() != 148 ||
            Marshal.OffsetOf<IpInterfaceRow>(nameof(IpInterfaceRow.Mtu)).ToInt32() != 152)
            throw new InvalidOperationException("TUN 接口记录布局与 Windows SDK x64 不一致。");

        foreach (var family in new[] { AddressFamily.InterNetwork, AddressFamily.InterNetworkV6 })
        {
            // Windows 的 GetIpInterfaceEntry 可以为 IPv4 和 IPv6 返回同一个非零前缀值。
            var row = new IpInterfaceRow
            {
                Family = (ushort)family, Luid = 21, Index = 7, SitePrefixLength = 64,
                UseAutomaticMetric = 1, Metric = 5
            };
            row.PrepareCaptureUpdate();
            uint expectedPrefix = family == AddressFamily.InterNetwork ? 0u : 64u;
            if (row.SitePrefixLength != expectedPrefix || row.Family != (ushort)family ||
                row.Luid != 21 || row.Index != 7 || row.WeakHostSend != 1 || row.WeakHostReceive != 1 || row.Mtu != 1400)
                throw new InvalidOperationException($"TUN 的 {family} 接口更新记录不符合 Windows 写入契约。");
            if (row.UseAutomaticMetric != 0 || row.Metric != TunInterfaceMetric)
                throw new InvalidOperationException($"TUN 的 {family} 同前缀路由不能沿用自动网卡跃点数。");
        }

        foreach (var (target, port) in new (string, ushort)[]
        {
            ("224.0.0.251", 5353), ("ff02::fb", 5353),
            ("224.0.0.252", 5355), ("ff02::1:3", 5355),
            ("239.255.255.250", 1900), ("ff02::c", 1900),
            ("255.255.255.255", 137)
        })
        {
            if (!IsTunScopedDatagram(ReadDiscoveryDatagram(target, port), 0))
                throw new InvalidOperationException($"{target} 不应进入 TUN 单播中继。");
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var gateway = new UniVpnGateway("gateway.example.test", 443, "rdp-user");
        var profile = Profile.ForUniVpn([gateway]);
        var rule = new RouteRule(RuleKind.Application, "mstsc.exe", "", Profile.UniVpnPolicy(gateway));
        var endpoints = new ProxyEndpoints(10808, 10809, new() { ["mstsc.exe"] = 10810 });
        var plan = NativeRoutingPlan.Parse(await profile.RuntimeConfigAsync([rule], endpoints, deadline.Token));
        foreach (string target in new[] { "192.168.11.105", "10.0.0.9", "fd00::5" })
        {
            var info = ReadDiscoveryDatagram(target, 3389);
            var request = new ProxyRequest(target, info.DestinationPort, "mstsc.exe", 0, info.DestinationAddress)
                { HasRawPackets = true };
            if (IsTunScopedDatagram(info, 0) ||
                !NativeRoutingPlan.IsUniVpn(await plan.SelectAsync(request, deadline.Token, udp: true)) ||
                !NativeRoutingPlan.IsUniVpn(await plan.SelectAsync(request, deadline.Token)))
                throw new InvalidOperationException("私网 RDP 单播必须继续匹配 UniVPN 迁移规则。");
        }

        AssertRawTcpLifetime();
        await AssertEstablishedTcpForwardingAtRelayLimitAsync(deadline.Token);
        await AssertPrefixReadKeepsSocketUsableAsync(deadline.Token);
    }

    private static void AssertRawTcpLifetime()
    {
        var clock = new UniVpnPacketOutletTest.Clock();
        var lease = IPAddress.Parse("192.0.2.88");
        var app = IPAddress.Parse("192.0.2.10");
        var remote = IPAddress.Parse("198.51.100.99");
        var key = new NativeNatFlow(ProtocolType.Tcp, app, 51200, remote, 22);
        var map = new UniVpnPacketOutlet.PacketMap(lease, clock);
        var capture = new NativeTunCapture(null, null, null, null) { rawTcpAlive = map.Contains };
        using var stopping = capture.stopping;
        var state = new FlowState(900, false, null, null) { Path = PathKind.Raw, Last = 0 };
        ushort port = 0;
        void Outbound(NativeTcpFlags flags)
        {
            var packet = UniVpnPacketOutletTest.Build(app, 51200, remote, 22, true, [], (byte)flags, 900);
            if (map.TranslateOutbound(packet) != NativeNatStatus.Success)
                throw new InvalidOperationException("UniVPN TCP 出站映射失效。");
            port = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(20));
        }
        void Inbound(NativeTcpFlags flags)
        {
            var packet = UniVpnPacketOutletTest.Build(remote, 22, lease, port, true, [], (byte)flags, 700, 901);
            if (map.TranslateInbound(packet) != NativeNatStatus.Success)
                throw new InvalidOperationException("UniVPN TCP 返程映射失效。");
        }
        void Check(int minutes, bool expired, string reason)
        {
            clock.Advance(TimeSpan.FromMinutes(minutes));
            long now = (long)(clock.GetElapsedTime(0).TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
            if (capture.ShouldExpire(key, state, now) != expired)
                throw new InvalidOperationException(reason);
        }

        Outbound(NativeTcpFlags.Syn);
        Check(4, true, "半开 TCP 不应沿用已连接空闲时间。");
        Outbound(NativeTcpFlags.Syn);
        Inbound(NativeTcpFlags.Syn | NativeTcpFlags.Ack);
        Check(16, false, "已建立的 SSH 空闲 16 分钟不应被接入层提前回收。");
        Outbound(NativeTcpFlags.Ack);
        Check(16, false, "SSH 出站保活后仍可接收回包。");
        Inbound(NativeTcpFlags.Ack);
        Check(123, false, "SSH 返程保活应刷新空闲时间。");
        Check(1, true, "空闲 124 分钟后应同步回收。");

        Outbound(NativeTcpFlags.Syn);
        Inbound(NativeTcpFlags.Syn | NativeTcpFlags.Ack);
        Inbound(NativeTcpFlags.Fin | NativeTcpFlags.Ack);
        Check(16, false, "单向 FIN 后仍允许半关闭传输。");
        Outbound(NativeTcpFlags.Fin | NativeTcpFlags.Ack);
        Check(1, false, "双 FIN 的收尾期应保留。");
        Check(1, true, "双向 FIN 后应按出口收尾期回收。");
        Outbound(NativeTcpFlags.Syn);
        Inbound(NativeTcpFlags.Syn | NativeTcpFlags.Ack);
        Inbound(NativeTcpFlags.Rst);
        Check(2, true, "远端 RST 后不应长期占用捕获流。");
        Outbound(NativeTcpFlags.Syn);
        Inbound(NativeTcpFlags.Syn | NativeTcpFlags.Ack);
        map.Clear();
        Check(0, true, "出口关闭应同步回收内部 TCP。");

        state.PacketWorkerRunning = true;
        Check(0, false, "不能回收仍在处理报文的流。");
        state.PacketWorkerRunning = false;
        long second = System.Diagnostics.Stopwatch.Frequency;
        var udp = key with { Protocol = ProtocolType.Udp };
        if (capture.ShouldExpire(udp, state, 74 * second) || !capture.ShouldExpire(udp, state, 75 * second))
            throw new InvalidOperationException("Raw UDP 仍按 75 秒回收。");
        state.Path = PathKind.Nat;
        if (capture.ShouldExpire(key, state, 899 * second) || !capture.ShouldExpire(key, state, 900 * second))
            throw new InvalidOperationException("未激活的普通 TCP 仍按 15 分钟回收。");
        state.Active = true;
        Check(0, false, "不能回收活跃的普通 TCP 中继。");
    }

    private static async Task AssertEstablishedTcpForwardingAtRelayLimitAsync(CancellationToken cancellation)
    {
        byte[] syn = Convert.FromHexString("450000281234400040063C4AC000020AC633641484D001BB01020304000000005002FF0039FE0000");
        if (NativeIpPacket.CreateTcpResponse(syn, [], 1, 0x01020305, NativeTcpFlags.Ack, 4096, out byte[] ack)
                != NativeIpPacketStatus.Success ||
            NativeIpPacket.Read(ack, out var info) != NativeIpPacketStatus.Success)
            throw new InvalidOperationException("TCP ACK 测试报文无效。");

        var releaseRelays = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var forwarded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capture = new NativeTunCapture(null, null, (_, _, _) =>
        {
            forwarded.TrySetResult();
            return Task.FromResult(true);
        }, null);
        using var stopping = capture.stopping;
        capture.flows[Tuple(info)] = new FlowState(info.TcpSequenceNumber, false, null, null) { Path = PathKind.Raw };

        try
        {
            for (int i = 0; i < MaxWorkersPerKind; i++)
                if (!capture.TryRunWorker(() => releaseRelays.Task))
                    throw new InvalidOperationException("未能占满连接处理名额。");
            if (capture.TryRunWorker(() => releaseRelays.Task))
                throw new InvalidOperationException("连接处理超过名额上限。");

            capture.AdmitOutbound(ack, info, null);
            if (capture.GetStats().Tcp.QueueDrops != 0)
                throw new InvalidOperationException("连接处理满载时，已建立 TCP 流的 ACK 被丢弃。");
            await forwarded.Task.WaitAsync(cancellation);
        }
        finally
        {
            releaseRelays.TrySetResult();
            Task[] running;
            lock (capture.workersGate) running = capture.workers.ToArray();
            await Task.WhenAll(running);
        }
    }

    private static async Task AssertPrefixReadKeepsSocketUsableAsync(CancellationToken cancellation)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, cancellation);
            using var server = await listener.AcceptTcpClientAsync(cancellation);
            // SSH 由客户端先发送 banner；预读超时后，后续读取仍必须可用。
            var (prefix, host) = await ReadPrefixAsync(server.GetStream(), cancellation);
            if (prefix.Length != 0 || host != null)
                throw new InvalidOperationException("无数据时不应产生嗅探前缀。");
            await client.GetStream().WriteAsync("SSH-2.0-client\r\n"u8.ToArray(), cancellation);
            var (banner, _) = await ReadPrefixAsync(server.GetStream(), cancellation);
            if (!banner.AsSpan().SequenceEqual("SSH-2.0-client\r\n"u8))
                throw new InvalidOperationException("预读取消后 socket 读取失败。");
        }
        finally { listener.Stop(); }
    }

    private static NativeIpPacketInfo ReadDiscoveryDatagram(string target, ushort port)
    {
        var destination = IPAddress.Parse(target);
        bool ipv4 = destination.AddressFamily == AddressFamily.InterNetwork;
        byte[] packet = new byte[(ipv4 ? 20 : 40) + 8 + 1];
        int ipHeader = ipv4 ? 20 : 40;
        if (ipv4)
        {
            packet[0] = 0x45;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)packet.Length);
            packet[8] = 255;
            packet[9] = (byte)ProtocolType.Udp;
            IPAddress.Parse("192.0.2.2").TryWriteBytes(packet.AsSpan(12), out _);
            destination.TryWriteBytes(packet.AsSpan(16), out _);
        }
        else
        {
            packet[0] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), (ushort)(packet.Length - ipHeader));
            packet[6] = (byte)ProtocolType.Udp;
            packet[7] = 255;
            IPAddress.Parse("2001:db8::2").TryWriteBytes(packet.AsSpan(8), out _);
            destination.TryWriteBytes(packet.AsSpan(24), out _);
        }
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(ipHeader), 49152);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(ipHeader + 2), port);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(ipHeader + 4), (ushort)(packet.Length - ipHeader));
        if (NativeIpPacket.NormalizeCapturedChecksums(packet, false, false, false) != NativeIpPacketStatus.Success ||
            NativeIpPacket.Read(packet, out var info) != NativeIpPacketStatus.Success)
            throw new InvalidOperationException("发现测试报文无效。");
        return info;
    }
}
