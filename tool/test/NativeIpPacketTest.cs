using System;
using System.Net;
using System.Net.Sockets;

namespace RoutingStudio
{
    internal static class NativeIpPacketTest
    {
        // 地址使用文档网段；按 RFC 791、8200、9293 和 768 的字段布局固定报文字节。
        private const string Ipv4Udp = "4500001F1234400040113C63C0000201C633640230390035000B1ED0616263";
        private const string Ipv6Udp = "6A123456000D114020010DB800000000000000000000000120010DB8000000000000000000000002C00101BB000DD3980103050709";
        private const string Ipv4Tcp = "460000332345400040062948C0000201C633640201010000900101BB01020304F0E0D0C060181000A9A30000020405B4ABCDEF";
        private const string Ipv6Tcp = "6A1234560019064020010DB800000000000000000000000120010DB800000000000000000000000201BB9001F0000001000000025010200013FD0000DEADBEEF01";
        private const string RewrittenIpv4Udp = "4500001F123440004011B02CCB007109CB00716330390035000B9299616263";
        private const string RewrittenIpv6Udp = "6A123456000D114020010DB812340000000000000000000920010DB8567800000000000000000099C00101BB000D6A4D0103050709";
        private const string RewrittenIpv4Tcp = "460000332345400040069D11CB007109CB00716301010000900101BB01020304F0E0D0C0601810001D6D0000020405B4ABCDEF";
        private const string RewrittenIpv6Tcp = "6A1234560019064020010DB812340000000000000000000920010DB856780000000000000000009901BB9001F00000010000000250102000AAB10000DEADBEEF01";
        private const string ReplyIpv4Udp = "4500001F0000400040114E97C6336402C000020100353039000B16CC556677";
        private const string ReplyIpv6Udp = "60000000000B114020010DB800000000000000000000000220010DB800000000000000000000000101BBC001000B1640556677";
        private const string ReplyIpv4Tcp = "4500002B0000400040064E96C6336402C000020101BB90011020304050607080501880006C720000112233";
        private const string ReplyIpv6Tcp = "600000000017064020010DB800000000000000000000000220010DB8000000000000000000000001900101BBA1A2A3A40807060550301234E63A0002AABBCC";
        private const string UdpZeroPayload4 = "E334";
        private const string UdpZeroReply4 = "4500001E0000400040114E98C6336402C000020100353039000AFFFFE334";
        private const string UdpZeroPayload6 = "E2A8";
        private const string UdpZeroReply6 = "60000000000A114020010DB800000000000000000000000220010DB800000000000000000000000101BBC001000AFFFFE2A8";
        private const string Ipv4Syn = "450000281234400040063C65C0000201C6336402900101BB010203040000000050027210BBD80000";
        private const string ReplyIpv4SynAck = "450000280000400040064E99C6336402C000020101BB90011020304001020305501280006D770000";
        private const string ReplyIpv6EmptyUdp = "600000000008114020010DB800000000000000000000000220010DB800000000000000000000000101BBC0010008E2AC";
        private const string Ipv4TcpZeroChecksum = "4500002A0000400040064E97C6336402C000020101BB9001102030400102030550108000000000006D77";

        private static int checks;

        public static int Run()
        {
            checks = 0;
            Equal((ushort)0x220D, ReferenceChecksum(Bytes("0001F203F4F5F6F7")), "RFC 1071 校验和例");
            ReadVectors();
            RewriteVectors();
            NormalizeCapturedVectors();
            DecodeDivertIpv4Vectors();
            ResponseVectors();
            RejectInvalidPackets();
            RejectUnsupportedPackets();
            LengthBoundaries();
            return checks;
        }

        private static byte[] Bytes(string hex) => Convert.FromHexString(hex);

        private static void Equal<T>(T expected, T actual, string scenario)
        {
            if (!object.Equals(expected, actual))
                throw new Exception($"检查 {checks + 1} 失败：{scenario}。");
            checks++;
        }

        private static void WireEquals(string expected, byte[] actual, string scenario) =>
            Equal(true, actual.AsSpan().SequenceEqual(Bytes(expected)), scenario);

        private static void Status(NativeIpPacketStatus expected, ReadOnlySpan<byte> packet, string scenario)
        {
            Equal(expected, NativeIpPacket.Read(packet, out NativeIpPacketInfo result), scenario);
            if (expected != NativeIpPacketStatus.Success)
                Equal<IPAddress>(null, result.SourceAddress, "失败时不返回端点");
        }

        private static void ReadVectors()
        {
            ReadVector(Ipv4Udp, 4, 17, 20, 8, 3, "192.0.2.1", "198.51.100.2", 12345, 53);
            ReadVector(Ipv6Udp, 6, 17, 40, 8, 5, "2001:db8::1", "2001:db8::2", 49153, 443);
            NativeIpPacketInfo tcp4 = ReadVector(Ipv4Tcp, 4, 6, 24, 24, 3, "192.0.2.1", "198.51.100.2", 36865, 443);
            Equal(0x01020304u, tcp4.TcpSequenceNumber, "TCPv4 序列号");
            Equal(0xF0E0D0C0u, tcp4.TcpAcknowledgmentNumber, "TCPv4 确认号");
            Equal(NativeTcpFlags.Ack | NativeTcpFlags.Psh, tcp4.TcpFlags, "TCPv4 标志");
            Equal((ushort)4096, tcp4.TcpWindow, "TCPv4 窗口");
            NativeIpPacketInfo tcp6 = ReadVector(Ipv6Tcp, 6, 6, 40, 20, 5, "2001:db8::1", "2001:db8::2", 443, 36865);
            Equal(0xF0000001u, tcp6.TcpSequenceNumber, "TCPv6 序列号");
            Equal(2u, tcp6.TcpAcknowledgmentNumber, "TCPv6 确认号");
            Equal(NativeTcpFlags.Ack, tcp6.TcpFlags, "TCPv6 标志");
            Equal((ushort)8192, tcp6.TcpWindow, "TCPv6 窗口");
            byte[] tcpZero = Bytes(Ipv4TcpZeroChecksum);
            CheckWireChecksums(tcpZero, 4, 6, 20);
            Status(NativeIpPacketStatus.Success, tcpZero, "TCP 校验和计算结果可以在报文中直接写成零");
        }

        private static NativeIpPacketInfo ReadVector(string hex, int version, int protocol, int ipLength,
            int transportLength, int dataLength, string source, string destination, ushort srcPort, ushort dstPort)
        {
            byte[] packet = Bytes(hex);
            CheckWireChecksums(packet, version, protocol, ipLength);
            Equal(NativeIpPacketStatus.Success, NativeIpPacket.Read(packet, out NativeIpPacketInfo info), "解析固定报文");
            Equal(version, info.IpVersion, "IP 版本");
            Equal((ProtocolType)protocol, info.Protocol, "IP 协议号");
            Equal(IPAddress.Parse(source), info.SourceAddress, "源地址");
            Equal(IPAddress.Parse(destination), info.DestinationAddress, "目标地址");
            Equal(srcPort, info.SourcePort, "源端口");
            Equal(dstPort, info.DestinationPort, "目标端口");
            Equal(ipLength, info.IpHeaderLength, "IP 头长");
            Equal(transportLength, info.TransportHeaderLength, "传输头长");
            Equal(ipLength + transportLength, info.PayloadOffset, "载荷偏移");
            Equal(dataLength, info.PayloadLength, "载荷长");
            return info;
        }

        private static void RewriteVectors()
        {
            RewriteVector(Ipv4Udp, RewrittenIpv4Udp, 4, 17, 20);
            RewriteVector(Ipv6Udp, RewrittenIpv6Udp, 6, 17, 40);
            RewriteVector(Ipv4Tcp, RewrittenIpv4Tcp, 4, 6, 24);
            RewriteVector(Ipv6Tcp, RewrittenIpv6Tcp, 6, 6, 40);

            byte[] packet = Bytes(Ipv4Udp);
            packet[26] = packet[27] = 0;
            Status(NativeIpPacketStatus.Success, packet, "允许 IPv4 UDP 省略校验和");
            Equal(NativeIpPacketStatus.Success,
                NativeIpPacket.RewriteAddresses(packet, IPAddress.Parse("203.0.113.9"), IPAddress.Parse("203.0.113.99")),
                "改写 IPv4 省略校验和的包");
            WireEquals(RewrittenIpv4Udp, packet, "改写后补算 IPv4 UDP 校验和");

            packet = Bytes(Ipv4Udp);
            Equal(NativeIpPacketStatus.AddressFamilyMismatch,
                NativeIpPacket.RewriteAddresses(packet, IPAddress.Loopback, IPAddress.IPv6Loopback), "地址族不匹配");
            WireEquals(Ipv4Udp, packet, "地址族校验失败不修改报文");
            packet[^1] ^= 1;
            byte[] original = (byte[])packet.Clone();
            Equal(NativeIpPacketStatus.InvalidChecksum,
                NativeIpPacket.RewriteAddresses(packet, IPAddress.Loopback, IPAddress.Any), "改写前验证校验和");
            Equal(true, packet.AsSpan().SequenceEqual(original), "坏包保持原样");
        }

        private static void RewriteVector(string input, string expected, int version, int protocol, int ipLength)
        {
            byte[] packet = Bytes(input);
            IPAddress source = IPAddress.Parse(version == 4 ? "203.0.113.9" : "2001:db8:1234::9");
            IPAddress destination = IPAddress.Parse(version == 4 ? "203.0.113.99" : "2001:db8:5678::99");
            Equal(NativeIpPacketStatus.Success, NativeIpPacket.RewriteAddresses(packet, source, destination),
                "改写源和目标地址");
            WireEquals(expected, packet, "改写结果与固定报文逐字节相同");
            CheckWireChecksums(packet, version, protocol, ipLength);
        }

        private static void NormalizeCapturedVectors()
        {
            byte[] packet = Bytes(Ipv4Tcp); // 有 IPv4 选项和奇数载荷。
            SetWord(packet, 10, 0);
            SetWord(packet, 40, 0x1234); // 驱动卸载字段可以是非零的中间值。
            Status(NativeIpPacketStatus.InvalidChecksum, packet, "普通读取仍拒绝未完成校验和的包");
            Equal(NativeIpPacketStatus.Success, NativeIpPacket.NormalizeCapturedChecksums(packet, false, false, true),
                "重算 IPv4 头和 TCP 两个未完成字段");
            WireEquals(Ipv4Tcp, packet, "IPv4/TCP 重算结果与固定报文一致");
            CheckWireChecksums(packet, 4, 6, 24);
            Status(NativeIpPacketStatus.Success, packet, "归一化输出能严格读取");

            packet = Bytes(Ipv4TcpZeroChecksum);
            SetWord(packet, 36, 0xFFFF); // TCP 校验和的等价表示；驱动已标有效便不得改写。
            byte[] complete = (byte[])packet.Clone();
            SetWord(packet, 10, 0);
            Equal(NativeIpPacketStatus.Success, NativeIpPacket.NormalizeCapturedChecksums(packet, false, true, false),
                "仅需归一化 IPv4 头，忽略与 TCP 无关的 UDP 标志");
            Equal(true, packet.AsSpan().SequenceEqual(complete), "保留已经有效的 TCP 校验和原值");

            packet = Bytes(Ipv6Tcp);
            SetWord(packet, 56, 0);
            Equal(NativeIpPacketStatus.Success, NativeIpPacket.NormalizeCapturedChecksums(packet, true, false, true),
                "IPv6 TCP 只重算传输校验和");
            WireEquals(Ipv6Tcp, packet, "IPv6/TCP 重算结果与固定报文一致");
            CheckWireChecksums(packet, 6, 6, 40);

            packet = Bytes(UdpZeroReply6);
            SetWord(packet, 46, 0);
            Status(NativeIpPacketStatus.InvalidChecksum, packet, "普通读取拒绝 IPv6 UDP 零校验和");
            Equal(NativeIpPacketStatus.Success, NativeIpPacket.NormalizeCapturedChecksums(packet, false, true, false),
                "驱动未标有效时补算 IPv6 UDP 校验和");
            WireEquals(UdpZeroReply6, packet, "UDP 计算为零时按规范写 FFFF");
            CheckWireChecksums(packet, 6, 17, 40);

            packet = Bytes(Ipv4Udp);
            SetWord(packet, 26, 0);
            Status(NativeIpPacketStatus.Success, packet, "普通读取保留 IPv4 UDP 省略校验和语义");
            complete = (byte[])packet.Clone();
            Equal(NativeIpPacketStatus.Success, NativeIpPacket.NormalizeCapturedChecksums(packet, true, true, true),
                "可信出站标志未指示卸载时允许 IPv4 UDP 合法省略校验和");
            Equal(true, packet.AsSpan().SequenceEqual(complete), "不补写发送方有意省略的校验和");
            Equal(NativeIpPacketStatus.Success, NativeIpPacket.NormalizeCapturedChecksums(packet, true, true, false),
                "IPv4 UDP 在可信边界补算未完成字段");
            WireEquals(Ipv4Udp, packet, "保留 IPv4 校验和并恢复 UDP 校验和");

            packet = Bytes(Ipv4Tcp);
            packet[10] ^= 1;
            RejectCaptured(NativeIpPacketStatus.InvalidChecksum, packet, true, false, false,
                "TCP 未填不允许掩盖标为有效却错误的 IPv4 校验和");
            packet = Bytes(Ipv4Tcp);
            packet[^1] ^= 1;
            RejectCaptured(NativeIpPacketStatus.InvalidChecksum, packet, false, true, false,
                "IPv4 未填不允许掩盖标为有效却错误的 TCP 校验和");
            packet = Bytes(Ipv6Udp);
            packet[^1] ^= 1;
            RejectCaptured(NativeIpPacketStatus.InvalidChecksum, packet, false, false, true,
                "标为有效却错误的 UDP 校验和不重算");

            packet = Bytes(Ipv4Udp);
            packet[6] = 0x20;
            RejectCaptured(NativeIpPacketStatus.UnsupportedFragment, packet, false, false, false, "不归一化 IPv4 分片");
            packet = Bytes(Ipv6Udp);
            packet[6] = 44;
            RejectCaptured(NativeIpPacketStatus.UnsupportedFragment, packet, false, false, false, "不归一化 IPv6 分片");
            packet[6] = 60;
            RejectCaptured(NativeIpPacketStatus.UnsupportedIpv6Extension, packet, false, false, false, "不归一化 IPv6 扩展头");
            packet[6] = 58;
            RejectCaptured(NativeIpPacketStatus.UnsupportedTransport, packet, false, false, false, "不归一化非 TCP/UDP");
            packet = Bytes(Ipv6Udp);
            SetWord(packet, 44, 8);
            RejectCaptured(NativeIpPacketStatus.InvalidPacket, packet, false, false, false, "未完成的校验和不放宽 UDP 长度");
            packet = Bytes(Ipv6Tcp);
            packet[52] = 0xF0;
            RejectCaptured(NativeIpPacketStatus.InvalidPacket, packet, false, false, false, "未完成的校验和不放宽 TCP 偏移");
        }

        private static void RejectCaptured(NativeIpPacketStatus expected, byte[] packet, bool ipValid, bool tcpValid,
            bool udpValid, string scenario)
        {
            byte[] before = (byte[])packet.Clone();
            Equal(expected, NativeIpPacket.NormalizeCapturedChecksums(packet, ipValid, tcpValid, udpValid), scenario);
            Equal(true, packet.AsSpan().SequenceEqual(before), "拒绝时不改写原包");
        }

        private static void DecodeDivertIpv4Vectors()
        {
            // 复用固定线缆报文，只替换捕获时的校验和字段。
            foreach (int badIpChecksum in new[] { 0, 0x1234 })
            {
                byte[] tcp = Bytes(Ipv4Tcp);
                SetWord(tcp, 10, badIpChecksum);
                VerifyDecoded(Ipv4Tcp, tcp, NativeDivertAddress.TcpChecksum | NativeDivertAddress.UdpChecksum,
                    6, 24, "保留已校验的 TCP，只补算 IPv4 头");
                SetWord(tcp, 40, 0x1234);
                VerifyDecoded(Ipv4Tcp, tcp, NativeDivertAddress.UdpChecksum,
                    6, 24, "补算 IPv4 头和未完成的 TCP 校验和");

                byte[] udp = Bytes(Ipv4Udp);
                SetWord(udp, 10, badIpChecksum);
                SetWord(udp, 26, badIpChecksum);
                VerifyDecoded(Ipv4Udp, udp, NativeDivertAddress.TcpChecksum,
                    17, 20, "补算 IPv4 头和未完成的 UDP 校验和");
            }

            RejectCorruptTransport(Ipv4Tcp, NativeDivertAddress.TcpChecksum, "TCP");
            RejectCorruptTransport(Ipv4Udp, NativeDivertAddress.UdpChecksum, "UDP");

            static NativeDivertAddress Outbound(uint transportFlags) => new()
            {
                Flags = NativeDivertAddress.Outbound | NativeDivertAddress.IpChecksum | transportFlags,
                IfIdx = 7
            };

            static void VerifyDecoded(string expected, byte[] packet, uint transportFlags, int protocol,
                int ipLength, string scenario)
            {
                Status(NativeIpPacketStatus.InvalidChecksum, packet, "普通 Read 拒绝捕获的坏 IPv4 头");
                Equal(true, NativeDivertDevice.TryDecode(packet, Outbound(transportFlags), 1, out var decoded), scenario);
                byte[] normalized = decoded.Bytes.ToArray();
                WireEquals(expected, normalized, "归一化结果逐字节保留预期报头和载荷");
                CheckWireChecksums(normalized, 4, protocol, ipLength);
                Status(NativeIpPacketStatus.Success, normalized, "归一化后通过普通严格 Read");
                Status(NativeIpPacketStatus.InvalidChecksum, packet, "原输入仍不能通过普通 Read");
            }

            static void RejectCorruptTransport(string wire, uint transportFlag, string protocol)
            {
                byte[] packet = Bytes(wire);
                packet[^1] ^= 1;
                Status(NativeIpPacketStatus.InvalidChecksum, packet, $"普通 Read 拒绝损坏的 {protocol} 载荷");
                SetWord(packet, 10, 0);
                Equal(false, NativeDivertDevice.TryDecode(packet, Outbound(transportFlag), 1, out var decoded),
                    $"补算 IPv4 头不能掩盖标为有效却已损坏的 {protocol} 载荷");
                Equal<NativeDivertPacket>(null, decoded, "失败时不返回待回注报文");
            }
        }

        private static void ResponseVectors()
        {
            UdpResponse(Ipv4Udp, "556677", ReplyIpv4Udp, 4);
            UdpResponse(Ipv6Udp, "556677", ReplyIpv6Udp, 6);
            UdpResponse(Ipv4Udp, UdpZeroPayload4, UdpZeroReply4, 4);
            UdpResponse(Ipv6Udp, UdpZeroPayload6, UdpZeroReply6, 6);
            UdpResponse(Ipv6Udp, "", ReplyIpv6EmptyUdp, 6);
            Equal(NativeIpPacketStatus.Success,
                NativeIpPacket.CreateTcpResponse(Bytes(Ipv4Tcp), Bytes("112233"), 0x10203040, 0x50607080,
                    NativeTcpFlags.Ack | NativeTcpFlags.Psh, 0x8000, out byte[] tcp4), "构造 TCPv4 响应");
            WireEquals(ReplyIpv4Tcp, tcp4, "TCPv4 响应字节");
            CheckWireChecksums(tcp4, 4, 6, 20);

            Equal(NativeIpPacketStatus.Success,
                NativeIpPacket.CreateTcpResponse(Bytes(Ipv6Tcp), Bytes("AABBCC"), 0xA1A2A3A4, 0x08070605,
                    NativeTcpFlags.Ack | NativeTcpFlags.Urg, 0x1234, out byte[] tcp6, 2), "构造 TCPv6 响应");
            WireEquals(ReplyIpv6Tcp, tcp6, "TCPv6 响应字节");
            CheckWireChecksums(tcp6, 6, 6, 40);

            Equal(NativeIpPacketStatus.Success,
                NativeIpPacket.CreateTcpResponse(Bytes(Ipv4Syn), ReadOnlySpan<byte>.Empty, 0x10203040, 0x01020305,
                    NativeTcpFlags.Syn | NativeTcpFlags.Ack, 0x8000, out byte[] synAck), "用调用方提供的序号构造无载荷 SYN-ACK");
            WireEquals(ReplyIpv4SynAck, synAck, "无载荷 SYN-ACK 字节");
            CheckWireChecksums(synAck, 4, 6, 20);

            Equal(NativeIpPacketStatus.ProtocolMismatch,
                NativeIpPacket.CreateUdpResponse(Bytes(Ipv4Tcp), ReadOnlySpan<byte>.Empty, out byte[] rejected),
                "UDP 构造器拒绝 TCP");
            Equal<byte[]>(null, rejected, "失败无响应");
            Equal(NativeIpPacketStatus.InvalidResponseParameters,
                NativeIpPacket.CreateTcpResponse(Bytes(Ipv4Tcp), ReadOnlySpan<byte>.Empty, 0, 0,
                    NativeTcpFlags.Ack, 0, out rejected, 2), "URG 未设置时拒绝非零紧急指针");
            Equal<byte[]>(null, rejected, "失败无响应");

            byte[] zeroPort = Bytes(Ipv4Udp);
            SetWord(zeroPort, 20, 0);
            SetWord(zeroPort, 26, 0);
            Status(NativeIpPacketStatus.Success, zeroPort, "UDP 源端口零是合法输入");
            Equal(NativeIpPacketStatus.InvalidResponseParameters,
                NativeIpPacket.CreateUdpResponse(zeroPort, ReadOnlySpan<byte>.Empty, out rejected), "源端口零不能回应");
            Equal<byte[]>(null, rejected, "失败无响应");
        }

        private static void UdpResponse(string request, string data, string expected, int version)
        {
            byte[] received = Bytes(request);
            Equal(NativeIpPacketStatus.Success, NativeIpPacket.CreateUdpResponse(received, Bytes(data), out byte[] reply),
                "构造 UDP 响应");
            WireEquals(expected, reply, "UDP 响应字节，包括计算为零时的 FFFF");
            WireEquals(request, received, "响应构造不修改请求");
            CheckWireChecksums(reply, version, 17, version == 4 ? 20 : 40);
        }

        private static void RejectInvalidPackets()
        {
            Status(NativeIpPacketStatus.InvalidPacket, ReadOnlySpan<byte>.Empty, "空报文");
            Status(NativeIpPacketStatus.UnsupportedIpVersion, Bytes("70"), "未知 IP 版本");
            Status(NativeIpPacketStatus.InvalidPacket, Bytes(Ipv4Udp).AsSpan(0, 19), "IPv4 头被截断");
            Status(NativeIpPacketStatus.InvalidPacket, Bytes(Ipv6Udp).AsSpan(0, 39), "IPv6 头被截断");
            Status(NativeIpPacketStatus.InvalidPacket, Bytes(Ipv4Udp).AsSpan(0, 30), "IPv4 载荷被截断");
            Status(NativeIpPacketStatus.InvalidPacket, Bytes(Ipv6Udp).AsSpan(0, 52), "IPv6 载荷被截断");
            Status(NativeIpPacketStatus.InvalidPacket, Bytes(Ipv4Udp + "00"), "拒绝 IPv4 尾随字节");
            Status(NativeIpPacketStatus.InvalidPacket, Bytes(Ipv6Udp + "00"), "拒绝 IPv6 尾随字节");

            Changed(Ipv4Udp, 0, 0x44, NativeIpPacketStatus.InvalidPacket, "IPv4 IHL 小于 20");
            Changed(Ipv4Udp, 0, 0x4F, NativeIpPacketStatus.InvalidPacket, "IPv4 IHL 大于整个包");
            Changed(Ipv4Udp, 8, 63, NativeIpPacketStatus.InvalidChecksum, "IPv4 头校验和错误");
            Changed(Ipv4Udp, 25, 7, NativeIpPacketStatus.InvalidPacket, "UDP 长度小于 UDP 头");
            Changed(Ipv6Udp, 45, 12, NativeIpPacketStatus.InvalidPacket, "UDP 长度小于 IP 载荷");
            Changed(Ipv6Udp, 45, 14, NativeIpPacketStatus.InvalidPacket, "UDP 长度大于 IP 载荷");
            Changed(Ipv6Udp, 45, 0, NativeIpPacketStatus.InvalidPacket, "普通 IPv6 UDP 长度不能为零");
            Changed(Ipv4Udp, 30, 0x64, NativeIpPacketStatus.InvalidChecksum, "IPv4 UDP 数据校验和错误");
            Changed(Ipv6Udp, 23, 0x55, NativeIpPacketStatus.InvalidChecksum, "IPv6 UDP 地址参与校验");
            Changed(Ipv4Tcp, 50, 0x11, NativeIpPacketStatus.InvalidChecksum, "IPv4 TCP 数据校验和错误");
            Changed(Ipv6Tcp, 64, 0x11, NativeIpPacketStatus.InvalidChecksum, "IPv6 TCP 数据校验和错误");
            Changed(Ipv6Tcp, 52, 0x40, NativeIpPacketStatus.InvalidPacket, "TCP 数据偏移小于 20");
            Changed(Ipv6Tcp, 52, 0xF0, NativeIpPacketStatus.InvalidPacket, "TCP 数据偏移越界");
            Changed(Ipv4Tcp, 45, 3, NativeIpPacketStatus.InvalidPacket, "拒绝不合法的 MSS 选项长度");

            byte[] ipv6Zero = Bytes(Ipv6Udp);
            SetWord(ipv6Zero, 46, 0);
            Status(NativeIpPacketStatus.InvalidChecksum, ipv6Zero, "IPv6 UDP 不允许零校验和");
            byte[] shortUdp = Bytes(Ipv6Udp).AsSpan(0, 47).ToArray();
            SetWord(shortUdp, 4, 7);
            Status(NativeIpPacketStatus.InvalidPacket, shortUdp, "UDP 头长度不足");

            byte[] invalidPadding = Bytes(Ipv4Tcp);
            invalidPadding[23] = 1;
            SetIpv4Checksum(invalidPadding, 24);
            Status(NativeIpPacketStatus.InvalidPacket, invalidPadding, "IPv4 选项结束后的填充必须为零");
            byte[] reserved = Bytes(Ipv4Udp);
            reserved[6] = 0x80;
            SetIpv4Checksum(reserved, 20);
            Status(NativeIpPacketStatus.InvalidPacket, reserved, "IPv4 保留分片位必须为零");
        }

        private static void Changed(string vector, int offset, byte value, NativeIpPacketStatus expected, string scenario)
        {
            byte[] packet = Bytes(vector);
            packet[offset] = value;
            Status(expected, packet, scenario);
        }

        private static void RejectUnsupportedPackets()
        {
            byte[] v4 = Bytes(Ipv4Udp);
            byte[] firstFragment = v4.AsSpan(0, 28).ToArray();
            SetWord(firstFragment, 2, firstFragment.Length);
            SetWord(firstFragment, 6, 0x2000);
            SetIpv4Checksum(firstFragment, 20);
            Status(NativeIpPacketStatus.UnsupportedFragment, firstFragment, "IPv4 首片");
            byte[] lastFragment = Insert(v4.AsSpan(0, 20).ToArray(), 20, v4.AsSpan(28).ToArray());
            SetWord(lastFragment, 2, lastFragment.Length);
            SetWord(lastFragment, 6, 1);
            SetIpv4Checksum(lastFragment, 20);
            Status(NativeIpPacketStatus.UnsupportedFragment, lastFragment, "IPv4 后续片");

            byte[] ipv6 = Bytes(Ipv6Udp);
            foreach (byte header in new byte[] { 0, 43, 44, 60 })
            {
                byte[] withExtension = Insert(ipv6, 40, Bytes("1100000000000000"));
                SetWord(withExtension, 4, withExtension.Length - 40);
                withExtension[6] = header;
                Status(header == 44 ? NativeIpPacketStatus.UnsupportedFragment : NativeIpPacketStatus.UnsupportedIpv6Extension,
                    withExtension, "IPv6 扩展头（含原子分片）");
            }
            Changed(Ipv6Udp, 6, 58, NativeIpPacketStatus.UnsupportedTransport, "拒绝把 ICMPv6 当 TCP/UDP");

            byte[] jumbo = new byte[40 + 65536];
            ipv6.AsSpan(0, 40).CopyTo(jumbo);
            SetWord(jumbo, 4, 0);
            jumbo[6] = 0;
            Bytes("1100C20400010000").CopyTo(jumbo, 40);
            Status(NativeIpPacketStatus.UnsupportedIpv6Jumbogram, jumbo, "IPv6 巨型报文");

            byte[] sourceRoute = Insert(Bytes(Ipv4Udp), 20, Bytes("830708C633640200"));
            sourceRoute[0] = 0x47;
            SetWord(sourceRoute, 2, sourceRoute.Length);
            SetIpv4Checksum(sourceRoute, 28);
            Status(NativeIpPacketStatus.UnsupportedOptions, sourceRoute, "IPv4 源路由选项");

            byte[] auth = Insert(Bytes(Ipv6Tcp), 60, Bytes("1D100102000000000000000000000000"));
            SetWord(auth, 4, auth.Length - 40);
            auth[52] = 0x90;
            SetWord(auth, 56, 0);
            SetWord(auth, 56, ReferenceTransport(auth, 6, 6, 40));
            Status(NativeIpPacketStatus.Success, auth, "读取带 TCP AO 的报文（校验普通 TCP 校验和）");
            byte[] before = (byte[])auth.Clone();
            Equal(NativeIpPacketStatus.UnsupportedOptions,
                NativeIpPacket.RewriteAddresses(auth, IPAddress.IPv6Loopback, IPAddress.IPv6Any), "拒绝改写 TCP AO");
            Equal(true, auth.AsSpan().SequenceEqual(before), "TCP AO 不可改写且字节保持不变");
            Equal(NativeIpPacketStatus.UnsupportedOptions,
                NativeIpPacket.CreateTcpResponse(auth, ReadOnlySpan<byte>.Empty, 0, 0, NativeTcpFlags.Ack, 0, out byte[] reply),
                "拒绝构造未经认证的 TCP AO 响应");
            Equal<byte[]>(null, reply, "失败无响应");
        }

        private static void LengthBoundaries()
        {
            foreach (int version in new[] { 4, 6 })
            {
                int ipLength = version == 4 ? 20 : 40;
                int ipv4Overhead = version == 4 ? 20 : 0;
                foreach (int protocol in new[] { 6, 17 })
                {
                    int transportLength = protocol == 6 ? 20 : 8;
                    int max = ushort.MaxValue - ipv4Overhead - transportLength;
                    byte[] request = Bytes((version, protocol) switch
                    {
                        (4, 6) => Ipv4Tcp, (4, 17) => Ipv4Udp, (6, 6) => Ipv6Tcp, _ => Ipv6Udp
                    });
                    byte[] data = new byte[max + 1];
                    Array.Fill(data, (byte)0xFF);
                    Equal(NativeIpPacketStatus.Success, Build(data.AsSpan(0, max), out byte[] response), "接受最大载荷");
                    Equal(ipLength + transportLength + max, response.Length, "最大响应总长");
                    CheckWireChecksums(response, version, protocol, ipLength);
                    Equal(true, response.AsSpan(ipLength + transportLength).SequenceEqual(data.AsSpan(0, max)), "最大奇数载荷原样复制");
                    Equal(NativeIpPacketStatus.InvalidResponseParameters, Build(data, out response), "拒绝超长载荷");
                    Equal<byte[]>(null, response, "超限无响应");

                    NativeIpPacketStatus Build(ReadOnlySpan<byte> payload, out byte[] reply) =>
                        protocol == 6
                            ? NativeIpPacket.CreateTcpResponse(request, payload, 0, 0, NativeTcpFlags.Ack, 1000, out reply)
                            : NativeIpPacket.CreateUdpResponse(request, payload, out reply);
                }
            }
        }

        private static byte[] Insert(byte[] packet, int offset, byte[] extra)
        {
            var result = new byte[packet.Length + extra.Length];
            packet.AsSpan(0, offset).CopyTo(result);
            extra.CopyTo(result, offset);
            packet.AsSpan(offset).CopyTo(result.AsSpan(offset + extra.Length));
            return result;
        }

        private static void SetWord(Span<byte> bytes, int offset, int value)
        {
            bytes[offset] = (byte)(value / 256);
            bytes[offset + 1] = (byte)(value % 256);
        }

        private static void SetIpv4Checksum(Span<byte> packet, int ipLength)
        {
            SetWord(packet, 10, 0);
            SetWord(packet, 10, ReferenceChecksum(packet.Slice(0, ipLength)));
        }

        private static void CheckWireChecksums(byte[] packet, int version, int protocol, int ipLength)
        {
            if (version == 4)
                Equal((ushort)0, ReferenceChecksum(packet.AsSpan(0, ipLength)), "独立校验 IPv4 头");
            Equal((ushort)0, ReferenceTransport(packet, version, protocol, ipLength), "独立校验传输伪头与载荷");
        }

        // 显式拼装 RFC 伪头；不调用生产代码的字段读取、序列化或求和。
        private static ushort ReferenceTransport(byte[] packet, int version, int protocol, int ipLength)
        {
            int length = packet.Length - ipLength;
            int prefix = version == 4 ? 12 : 40;
            var bytes = new byte[prefix + length];
            if (version == 4)
            {
                Array.Copy(packet, 12, bytes, 0, 8);
                bytes[9] = (byte)protocol;
                SetWord(bytes, 10, length);
            }
            else
            {
                Array.Copy(packet, 8, bytes, 0, 32);
                SetWord(bytes, 32, length / 65536);
                SetWord(bytes, 34, length % 65536);
                bytes[39] = (byte)protocol;
            }
            Array.Copy(packet, ipLength, bytes, prefix, length);
            return ReferenceChecksum(bytes);
        }

        // 分别累加偶数和奇数位置的字节，再用模 65535 的方法折叠进位。
        private static ushort ReferenceChecksum(ReadOnlySpan<byte> bytes)
        {
            long high = 0, low = 0;
            for (int i = 0; i < bytes.Length; i++)
            {
                if (i % 2 == 0) high += bytes[i];
                else low += bytes[i];
            }
            long sum = 256 * high + low;
            return sum == 0 ? ushort.MaxValue : (ushort)(65534 - (sum - 1) % 65535);
        }
    }
}
