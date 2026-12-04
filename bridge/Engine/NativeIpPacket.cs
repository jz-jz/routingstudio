using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace RoutingStudio
{
    internal enum NativeIpPacketStatus
    {
        Success,
        InvalidPacket,
        InvalidChecksum,
        UnsupportedIpVersion,
        UnsupportedTransport,
        UnsupportedFragment,
        UnsupportedIpv6Extension,
        UnsupportedIpv6Jumbogram,
        UnsupportedOptions,
        AddressFamilyMismatch,
        ProtocolMismatch,
        InvalidResponseParameters
    }

    [Flags]
    internal enum NativeTcpFlags : byte
    {
        Fin = 0x01,
        Syn = 0x02,
        Rst = 0x04,
        Psh = 0x08,
        Ack = 0x10,
        Urg = 0x20,
        Ece = 0x40,
        Cwr = 0x80
    }

    internal readonly struct NativeIpPacketInfo
    {
        internal int IpVersion { get; }
        internal ProtocolType Protocol { get; }
        internal IPAddress SourceAddress { get; }
        internal IPAddress DestinationAddress { get; }
        internal ushort SourcePort { get; }
        internal ushort DestinationPort { get; }
        internal int IpHeaderLength { get; }
        internal int TransportHeaderLength { get; }
        internal int PayloadOffset => IpHeaderLength + TransportHeaderLength;
        internal int PayloadLength { get; }
        internal uint TcpSequenceNumber { get; }
        internal uint TcpAcknowledgmentNumber { get; }
        internal NativeTcpFlags TcpFlags { get; }
        internal ushort TcpWindow { get; }
        internal ushort TcpUrgentPointer { get; }

        internal NativeIpPacketInfo(int ipVersion, ProtocolType protocol, int ipHeaderLength,
            int transportHeaderLength, int addressOffset, int addressLength, ReadOnlySpan<byte> packet)
        {
            IpVersion = ipVersion;
            Protocol = protocol;
            IpHeaderLength = ipHeaderLength;
            TransportHeaderLength = transportHeaderLength;
            PayloadLength = packet.Length - ipHeaderLength - transportHeaderLength;
            SourceAddress = new IPAddress(packet.Slice(addressOffset, addressLength));
            DestinationAddress = new IPAddress(packet.Slice(addressOffset + addressLength, addressLength));
            ReadOnlySpan<byte> transport = packet.Slice(ipHeaderLength);
            SourcePort = BinaryPrimitives.ReadUInt16BigEndian(transport);
            DestinationPort = BinaryPrimitives.ReadUInt16BigEndian(transport.Slice(2));
            bool tcp = protocol == ProtocolType.Tcp;
            TcpSequenceNumber = tcp ? BinaryPrimitives.ReadUInt32BigEndian(transport.Slice(4)) : 0;
            TcpAcknowledgmentNumber = tcp ? BinaryPrimitives.ReadUInt32BigEndian(transport.Slice(8)) : 0;
            TcpFlags = tcp ? (NativeTcpFlags)transport[13] : 0;
            TcpWindow = tcp ? BinaryPrimitives.ReadUInt16BigEndian(transport.Slice(14)) : (ushort)0;
            TcpUrgentPointer = tcp ? BinaryPrimitives.ReadUInt16BigEndian(transport.Slice(18)) : (ushort)0;
        }
    }

    internal static class NativeIpPacket
    {
        private const int Ipv4Minimum = 20;
        private const int Ipv6Header = 40;
        private const int TcpMinimum = 20;
        private const int UdpHeader = 8;
        private const int Ipv4ChecksumOffset = 10;
        private const byte ResponseHopLimit = 64;

        // 输入恰好包含一份 IP 报文，从版本字段开始；切片长度必须与 IP 长度字段一致。
        internal static NativeIpPacketStatus Read(ReadOnlySpan<byte> packet, out NativeIpPacketInfo info)
        {
            info = default;
            NativeIpPacketStatus status = ReadLayout(packet, out Layout layout);
            if (status == NativeIpPacketStatus.Success)
                info = new NativeIpPacketInfo(layout.Version, layout.Protocol, layout.IpHeaderLength,
                    layout.TransportHeaderLength, layout.AddressOffset, layout.AddressLength, packet);
            return status;
        }

        // 仅用于可信驱动捕获的出站包。false 表示相应字段未提供有效值，不能从包内容自行推断。
        // 成功后，解析和旁路回注都应使用同一份已验证的报文。
        internal static NativeIpPacketStatus NormalizeCapturedChecksums(Span<byte> packet,
            bool ipChecksumValid, bool tcpChecksumValid, bool udpChecksumValid)
        {
            var captured = new CapturedChecksums(ipChecksumValid, tcpChecksumValid, udpChecksumValid);
            NativeIpPacketStatus status = ReadLayout(packet, out Layout layout, captured);
            if (status != NativeIpPacketStatus.Success)
                return status;

            bool writeIpv4 = layout.Version == 4 && !captured.IpValid;
            bool writeTransport = !captured.TransportValid(layout.Protocol);
            if (!writeIpv4 && !writeTransport)
                return NativeIpPacketStatus.Success;

            WriteChecksums(packet, layout, writeIpv4, writeTransport);
            return ReadLayout(packet, out _);
        }

        // 每个地址必须与报文同族；失败时不修改报文字节。IPv6 作用域编号不在 IP 头中。
        internal static NativeIpPacketStatus RewriteAddresses(Span<byte> packet, IPAddress source, IPAddress destination) =>
            RewriteEndpoints(packet, source, null, destination, null);

        internal static NativeIpPacketStatus RewriteEndpoints(Span<byte> packet, IPAddress source, ushort sourcePort,
            IPAddress destination, ushort destinationPort) =>
            RewriteEndpoints(packet, source, (ushort?)sourcePort, destination, (ushort?)destinationPort);

        private static NativeIpPacketStatus RewriteEndpoints(Span<byte> packet, IPAddress source, ushort? sourcePort,
            IPAddress destination, ushort? destinationPort)
        {
            NativeIpPacketStatus status = ReadLayout(packet, out Layout layout);
            if (status != NativeIpPacketStatus.Success)
                return status;
            AddressFamily family = layout.Version == 4 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
            if (source.AddressFamily != family || destination.AddressFamily != family)
                return NativeIpPacketStatus.AddressFamilyMismatch;
            // TCP MD5/AO 覆盖伪头；重算普通 TCP 校验和无法更新认证值。
            if (layout.AuthenticatedTcp)
                return NativeIpPacketStatus.UnsupportedOptions;

            source.TryWriteBytes(packet.Slice(layout.AddressOffset, layout.AddressLength), out _);
            destination.TryWriteBytes(packet.Slice(layout.AddressOffset + layout.AddressLength, layout.AddressLength), out _);
            if (sourcePort.HasValue)
                Write16(packet, layout.IpHeaderLength, sourcePort.Value);
            if (destinationPort.HasValue)
                Write16(packet, layout.IpHeaderLength + 2, destinationPort.Value);
            WriteChecksums(packet, layout);
            return NativeIpPacketStatus.Success;
        }

        internal static NativeIpPacketStatus CreateUdpResponse(ReadOnlySpan<byte> request, ReadOnlySpan<byte> payload,
            out byte[] response)
        {
            NativeIpPacketStatus status = StartResponse(request, payload, ProtocolType.Udp, out response, out Layout layout);
            if (status != NativeIpPacketStatus.Success)
                return status;
            Write16(response, layout.IpHeaderLength + 4, (ushort)(UdpHeader + payload.Length));
            WriteChecksums(response, layout);
            return NativeIpPacketStatus.Success;
        }

        // 交换地址和端口。TCP 序列号、确认号、标志和窗口由调用方提供；响应不复制选项。
        internal static NativeIpPacketStatus CreateTcpResponse(ReadOnlySpan<byte> request, ReadOnlySpan<byte> payload,
            uint sequenceNumber, uint acknowledgmentNumber, NativeTcpFlags flags, ushort window, out byte[] response,
            ushort urgentPointer = 0)
        {
            if (urgentPointer != 0 && (flags & NativeTcpFlags.Urg) == 0)
            {
                response = null;
                return NativeIpPacketStatus.InvalidResponseParameters;
            }
            NativeIpPacketStatus status = StartResponse(request, payload, ProtocolType.Tcp, out response, out Layout layout);
            if (status != NativeIpPacketStatus.Success)
                return status;
            Span<byte> tcp = response.AsSpan(layout.IpHeaderLength);
            BinaryPrimitives.WriteUInt32BigEndian(tcp.Slice(4), sequenceNumber);
            BinaryPrimitives.WriteUInt32BigEndian(tcp.Slice(8), acknowledgmentNumber);
            tcp[12] = (byte)((TcpMinimum / 4) << 4);
            tcp[13] = (byte)flags;
            Write16(tcp, 14, window);
            Write16(tcp, 18, urgentPointer);
            WriteChecksums(response, layout);
            return NativeIpPacketStatus.Success;
        }

        private static NativeIpPacketStatus ReadLayout(ReadOnlySpan<byte> packet, out Layout layout,
            CapturedChecksums? captured = null)
        {
            layout = default;
            if (packet.IsEmpty)
                return NativeIpPacketStatus.InvalidPacket;

            int version = packet[0] >> 4;
            int ipLength;
            byte nextHeader;
            if (version == 4)
            {
                if (packet.Length < Ipv4Minimum)
                    return NativeIpPacketStatus.InvalidPacket;
                ipLength = (packet[0] & 0x0F) * 4;
                if (ipLength < Ipv4Minimum || ipLength > packet.Length || Read16(packet, 2) != packet.Length)
                    return NativeIpPacketStatus.InvalidPacket;
                if (captured?.IpValid != false && Checksum(Sum(packet.Slice(0, ipLength))) != 0)
                    return NativeIpPacketStatus.InvalidChecksum;
                ushort fragment = Read16(packet, 6);
                if ((fragment & 0x8000) != 0)
                    return NativeIpPacketStatus.InvalidPacket;
                if ((fragment & 0x3FFF) != 0)
                    return NativeIpPacketStatus.UnsupportedFragment; // 包含首片（MF）和后续片（偏移非零）。
                NativeIpPacketStatus optionStatus = ReadOptions(packet.Slice(Ipv4Minimum, ipLength - Ipv4Minimum),
                    false, out _);
                if (optionStatus != NativeIpPacketStatus.Success)
                    return optionStatus;
                nextHeader = packet[9];
            }
            else if (version == 6)
            {
                ipLength = Ipv6Header;
                if (packet.Length < ipLength)
                    return NativeIpPacketStatus.InvalidPacket;
                int length = Read16(packet, 4);
                nextHeader = packet[6];
                if (length != packet.Length - ipLength)
                    return length == 0 && nextHeader == 0 && packet.Length - ipLength > ushort.MaxValue
                        ? NativeIpPacketStatus.UnsupportedIpv6Jumbogram : NativeIpPacketStatus.InvalidPacket;
                if (nextHeader == 44)
                    return NativeIpPacketStatus.UnsupportedFragment;
                if (nextHeader is 0 or 43 or 50 or 51 or 60 or 135 or 139 or 140 or 253 or 254)
                    return NativeIpPacketStatus.UnsupportedIpv6Extension;
            }
            else
                return NativeIpPacketStatus.UnsupportedIpVersion;

            ReadOnlySpan<byte> transport = packet.Slice(ipLength);
            ProtocolType protocol = (ProtocolType)nextHeader;
            int transportLength;
            bool authenticated = false;
            if (protocol == ProtocolType.Tcp)
            {
                if (transport.Length < TcpMinimum)
                    return NativeIpPacketStatus.InvalidPacket;
                transportLength = (transport[12] >> 4) * 4;
                if (transportLength < TcpMinimum || transportLength > transport.Length)
                    return NativeIpPacketStatus.InvalidPacket;
                NativeIpPacketStatus optionStatus = ReadOptions(transport.Slice(TcpMinimum, transportLength - TcpMinimum),
                    true, out authenticated);
                if (optionStatus != NativeIpPacketStatus.Success)
                    return optionStatus;
            }
            else if (protocol == ProtocolType.Udp)
            {
                transportLength = UdpHeader;
                if (transport.Length < UdpHeader || Read16(transport, 4) != transport.Length)
                    return NativeIpPacketStatus.InvalidPacket;
            }
            else
                return NativeIpPacketStatus.UnsupportedTransport;

            var candidate = new Layout(version, ipLength, protocol, transportLength, authenticated);
            if (captured?.TransportValid(protocol) != false)
            {
                if (protocol == ProtocolType.Udp && Read16(transport, 6) == 0)
                {
                    // IPv4 UDP 的零值表示发送方省略校验和；IPv6 必须提供。
                    if (version == 6)
                        return NativeIpPacketStatus.InvalidChecksum;
                }
                else if (TransportChecksum(packet, candidate) != 0)
                    return NativeIpPacketStatus.InvalidChecksum;
            }
            layout = candidate;
            return NativeIpPacketStatus.Success;
        }

        private static NativeIpPacketStatus ReadOptions(ReadOnlySpan<byte> options, bool tcp, out bool authenticated)
        {
            authenticated = false;
            bool sourceRoute = false;
            int offset = 0;
            while (offset < options.Length)
            {
                byte kind = options[offset];
                if (kind == 0)
                {
                    if (options.Slice(offset).IndexOfAnyExcept((byte)0) >= 0)
                        return NativeIpPacketStatus.InvalidPacket;
                    break;
                }
                if (kind == 1)
                {
                    offset++;
                    continue;
                }
                if (options.Length - offset < 2)
                    return NativeIpPacketStatus.InvalidPacket;
                int length = options[offset + 1];
                if (length < 2 || length > options.Length - offset)
                    return NativeIpPacketStatus.InvalidPacket;
                if (tcp)
                {
                    bool invalid = kind switch
                    {
                        2 => length != 4,   // MSS
                        3 => length != 3,   // 窗口缩放
                        4 => length != 2,   // 允许 SACK
                        5 => length < 10 || (length - 2) % 8 != 0,
                        8 => length != 10,  // 时间戳
                        19 => length != 18, // TCP MD5
                        29 => length < 4,   // TCP AO
                        _ => false
                    };
                    if (invalid)
                        return NativeIpPacketStatus.InvalidPacket;
                    authenticated |= kind is 19 or 29;
                }
                else
                    sourceRoute |= kind is 131 or 137;

                offset += length;
            }
            // IPv4 源路由可改变应参与传输校验的最终目的地址。
            return sourceRoute ? NativeIpPacketStatus.UnsupportedOptions : NativeIpPacketStatus.Success;
        }

        private static NativeIpPacketStatus StartResponse(ReadOnlySpan<byte> request, ReadOnlySpan<byte> payload,
            ProtocolType protocol, out byte[] response, out Layout layout)
        {
            response = null;
            layout = default;
            NativeIpPacketStatus status = ReadLayout(request, out Layout received);
            if (status != NativeIpPacketStatus.Success)
                return status;
            if (received.Protocol != protocol)
                return NativeIpPacketStatus.ProtocolMismatch;
            if (received.AuthenticatedTcp)
                return NativeIpPacketStatus.UnsupportedOptions;

            bool ipv4 = received.Version == 4;
            int ipLength = ipv4 ? Ipv4Minimum : Ipv6Header;
            int transportLength = protocol == ProtocolType.Tcp ? TcpMinimum : UdpHeader;
            int overhead = transportLength + (ipv4 ? ipLength : 0);
            ushort sourcePort = Read16(request, received.IpHeaderLength);
            // UDP 源端口可以为零，表示没有可用于应答的端口。
            if (payload.Length > ushort.MaxValue - overhead || sourcePort == 0)
                return NativeIpPacketStatus.InvalidResponseParameters;

            layout = new Layout(received.Version, ipLength, protocol, transportLength, false);
            response = new byte[ipLength + transportLength + payload.Length];
            if (ipv4)
            {
                response[0] = 0x45;
                Write16(response, 2, (ushort)response.Length);
                // DF 置位，ID 为零；模块不生成分片。
                Write16(response, 6, 0x4000);
                response[8] = ResponseHopLimit;
                response[9] = (byte)protocol;
            }
            else
            {
                response[0] = 0x60;
                Write16(response, 4, (ushort)(transportLength + payload.Length));
                response[6] = (byte)protocol;
                response[7] = ResponseHopLimit;
            }
            int addressLength = layout.AddressLength;
            request.Slice(received.AddressOffset + addressLength, addressLength)
                .CopyTo(response.AsSpan(layout.AddressOffset));
            request.Slice(received.AddressOffset, addressLength)
                .CopyTo(response.AsSpan(layout.AddressOffset + addressLength));
            Write16(response, ipLength, Read16(request, received.IpHeaderLength + 2));
            Write16(response, ipLength + 2, sourcePort);
            payload.CopyTo(response.AsSpan(ipLength + transportLength));
            return NativeIpPacketStatus.Success;
        }

        private static void WriteChecksums(Span<byte> packet, Layout layout, bool writeIpv4 = true,
            bool writeTransport = true)
        {
            if (writeIpv4 && layout.Version == 4)
            {
                Write16(packet, Ipv4ChecksumOffset, 0);
                Write16(packet, Ipv4ChecksumOffset, Checksum(Sum(packet.Slice(0, layout.IpHeaderLength))));
            }
            if (!writeTransport)
                return;
            Write16(packet, layout.ChecksumOffset, 0);
            ushort checksum = TransportChecksum(packet, layout);
            // 在线路上 UDP 的 0000 表示没有校验和，计算结果为零时编码为 FFFF。
            Write16(packet, layout.ChecksumOffset,
                layout.Protocol == ProtocolType.Udp && checksum == 0 ? ushort.MaxValue : checksum);
        }

        private static ushort TransportChecksum(ReadOnlySpan<byte> packet, Layout layout)
        {
            ReadOnlySpan<byte> transport = packet.Slice(layout.IpHeaderLength);
            // 地址按网络字节序求和；非巨型 IPv6 报文也只有长度低 16 位非零。
            // 两种伪头的协议号都位于一个 16 位字的低字节，其他填充位为零。
            uint pseudo = Sum(packet.Slice(layout.AddressOffset, layout.AddressLength * 2))
                + (uint)transport.Length + (byte)layout.Protocol;
            return Checksum(pseudo + Sum(transport));
        }

        private static uint Sum(ReadOnlySpan<byte> bytes)
        {
            uint sum = 0;
            int i = 0;
            for (; i + 1 < bytes.Length; i += 2)
                sum += Read16(bytes, i);
            if (i < bytes.Length)
                sum += (uint)bytes[i] << 8;
            return sum;
        }

        private static ushort Checksum(uint sum)
        {
            while (sum >> 16 != 0)
                sum = (sum & 0xFFFF) + (sum >> 16);
            return unchecked((ushort)~sum);
        }

        private static ushort Read16(ReadOnlySpan<byte> bytes, int offset) =>
            BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset));

        private static void Write16(Span<byte> bytes, int offset, ushort value) =>
            BinaryPrimitives.WriteUInt16BigEndian(bytes.Slice(offset), value);

        private readonly record struct CapturedChecksums(bool IpValid, bool TcpValid, bool UdpValid)
        {
            internal bool TransportValid(ProtocolType protocol) => protocol == ProtocolType.Tcp ? TcpValid : UdpValid;
        }

        private readonly struct Layout
        {
            internal readonly int Version;
            internal readonly int IpHeaderLength;
            internal readonly ProtocolType Protocol;
            internal readonly int TransportHeaderLength;
            internal readonly bool AuthenticatedTcp;

            internal int AddressOffset => Version == 4 ? 12 : 8;
            internal int AddressLength => Version == 4 ? 4 : 16;
            internal int ChecksumOffset => IpHeaderLength + (Protocol == ProtocolType.Tcp ? 16 : 6);

            internal Layout(int version, int ipHeaderLength, ProtocolType protocol, int transportHeaderLength,
                bool authenticatedTcp)
            {
                Version = version;
                IpHeaderLength = ipHeaderLength;
                Protocol = protocol;
                TransportHeaderLength = transportHeaderLength;
                AuthenticatedTcp = authenticatedTcp;
            }
        }
    }
}
