using System;
using System.Buffers.Binary;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RoutingStudio
{
    internal sealed record UniVpnConnectionOptions(
        string Host, int Port, string Username, string AuthDomain, string TlsServerName, string CertificateSha256 = null);

    internal sealed record UniVpnLease(IPAddress Address, IPAddress[] DnsServers);

    // 公开协议字段由项目独立编码；旧版网关在 FirstConnect 后改走 HTTPS 登录。
    // https://github.com/Bruce-lhq/univpn-connect/blob/main/docs/protocol.md
    // https://github.com/Bruce-lhq/univpn-connect/blob/main/native/openconnect/patches/0003-univpn-align-child-TLS-protocol-and-document-validat.patch
    // https://github.com/howtomakeaname/univpn-cli/blob/main/docs/protocol.md
    internal static class UniVpnProtocol
    {
        internal const byte Otp = 0x02, ControlKeepalive = 0x06, Revoked = 0x32;
        internal const byte DataKeepalive = 0x65, DataPacket = 0x66;
        internal const int PacketPrefix = 8;
        private const byte Hello = 0x00, Auth = 0x01, RequestAddress = 0x03, BindData = 0x64;
        private const int HeaderSize = 8, DomainSize = 256, TokenSize = 32;
        private const uint Magic = 0xc192a4d6;
        private static readonly UTF8Encoding Utf8 = new(false, true);

        internal readonly record struct Frame(byte Command, byte[] Payload);
        internal enum Generation { V1, Legacy }
        internal sealed record AddressAssignment(IPAddress Address, int PrefixLength, IPNetwork[] Routes,
            IPAddress[] DnsServers = null);

        internal static async Task<byte[]> AuthenticateAsync(
            Stream control, UniVpnConnectionOptions options, string password,
            Func<CancellationToken, Task<string>> requestOtp, CancellationToken cancellation, bool helloChecked = false)
        {
            if (!helloChecked && await CheckHelloAsync(control, options.AuthDomain, cancellation).ConfigureAwait(false) != Generation.V1)
                throw new NotSupportedException("此网关要求 UniVPN 旧版 HTTPS 登录。");

            byte[] credentials = BuildAuth(options, password);
            password = null;
            await WriteAndClearAsync(control, Auth, credentials, cancellation).ConfigureAwait(false);
            byte[] token = await ReadAuthAsync(control, true, cancellation).ConfigureAwait(false);
            if (token != null)
                return token;

            cancellation.ThrowIfCancellationRequested();
            string otp = await requestOtp(cancellation).WaitAsync(cancellation).ConfigureAwait(false);
            byte[] answer = BuildOtp(otp);
            otp = null;
            await WriteAndClearAsync(control, Otp, answer, cancellation).ConfigureAwait(false);
            return await ReadAuthAsync(control, false, cancellation).ConfigureAwait(false);
        }

        // 无账号的版本探测只发送 FirstConnect，不能发出密码或创建已认证会话。
        internal static async Task<Generation> CheckHelloAsync(Stream control, string domain, CancellationToken cancellation)
        {
            byte[] hello = BuildHello(domain);
            try
            {
                await control.WriteAsync(hello, cancellation).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(hello);
            }

            byte[] header = new byte[8];
            await control.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32BigEndian(header) == 0xfefcefbe &&
                BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4)) == Magic)
            {
                await control.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
                int size = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6));
                if (BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4)) != 0x1d || size is < 4 or > 4096)
                    throw new InvalidDataException("UniVPN 旧版握手响应无效。");
                byte[] legacy = new byte[size];
                try { await control.ReadExactlyAsync(legacy, cancellation).ConfigureAwait(false); }
                finally { CryptographicOperations.ZeroMemory(legacy); }
                return Generation.Legacy;
            }
            if (BinaryPrimitives.ReadUInt32BigEndian(header) != Magic || header[4] != 1 || header[5] != Hello ||
                BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6)) != 4)
                throw new InvalidDataException("UniVPN 握手帧头或协议版本无效。");
            byte[] reply = new byte[4];
            try
            {
                await control.ReadExactlyAsync(reply, cancellation).ConfigureAwait(false);
                if (BinaryPrimitives.ReadUInt32BigEndian(reply) != 0)
                    throw new NotSupportedException("网关未接受 UniVPN v1 握手。");
                return Generation.V1;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(reply);
            }

        }

        internal static async Task<AddressAssignment> RequestAddressAsync(
            Stream control, byte[] token, CancellationToken cancellation)
        {
            await WriteFrameAsync(control, RequestAddress, token, cancellation).ConfigureAwait(false);
            byte[] reply = await ReadReplyAsync(control, RequestAddress, cancellation).ConfigureAwait(false);
            try
            {
                return ParseAddress(reply);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(reply);
            }
        }

        internal static async Task BindDataAsync(Stream data, byte[] token, CancellationToken cancellation)
        {
            await WriteFrameAsync(data, BindData, token, cancellation).ConfigureAwait(false);
            byte[] reply = await ReadReplyAsync(data, BindData, cancellation).ConfigureAwait(false);
            try
            {
                if (reply.Length != 1 || reply[0] != 0)
                    throw new AuthenticationException("UniVPN 网关拒绝绑定数据通道。");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(reply);
            }
        }

        internal static Task WriteKeepaliveAsync(
            Stream control, byte[] token, uint elapsedMilliseconds, CancellationToken cancellation)
        {
            byte[] payload = new byte[TokenSize + sizeof(uint)];
            token.CopyTo(payload, 0);
            BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(TokenSize), elapsedMilliseconds);
            return WriteAndClearAsync(control, ControlKeepalive, payload, cancellation);
        }

        internal static async Task<Frame> ReadFrameAsync(Stream stream, CancellationToken cancellation)
        {
            byte[] header = new byte[HeaderSize];
            await stream.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32BigEndian(header) != Magic || header[4] != 1)
                throw new InvalidDataException("UniVPN 帧头或协议版本无效。");

            byte[] payload = new byte[BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6))];
            try
            {
                await stream.ReadExactlyAsync(payload, cancellation).ConfigureAwait(false);
                return new Frame(header[5], payload);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(payload);
                throw;
            }
        }

        internal static async Task WriteFrameAsync(
            Stream stream, byte command, ReadOnlyMemory<byte> payload, CancellationToken cancellation)
        {
            if (payload.Length > ushort.MaxValue)
                throw new ArgumentException("UniVPN 帧负载过长。", nameof(payload));

            int size = HeaderSize + payload.Length;
            byte[] frame = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                BinaryPrimitives.WriteUInt32BigEndian(frame, Magic);
                frame[4] = 1;
                frame[5] = command;
                BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(6), (ushort)payload.Length);
                payload.CopyTo(frame.AsMemory(HeaderSize));
                await stream.WriteAsync(frame.AsMemory(0, size), cancellation).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(frame.AsSpan(0, size));
                ArrayPool<byte>.Shared.Return(frame);
            }
        }

        internal static bool IsCompleteIPv4(ReadOnlySpan<byte> packet)
        {
            if (packet.Length < 20 || packet.Length > ushort.MaxValue - PacketPrefix || (packet[0] >> 4) != 4)
                return false;
            int headerLength = (packet[0] & 15) * 4;
            return headerLength >= 20 && headerLength <= packet.Length &&
                   BinaryPrimitives.ReadUInt16BigEndian(packet[2..]) == packet.Length;
        }

        private static async Task WriteAndClearAsync(
            Stream stream, byte command, byte[] payload, CancellationToken cancellation)
        {
            try
            {
                await WriteFrameAsync(stream, command, payload, cancellation).ConfigureAwait(false);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(payload);
            }
        }

        private static async Task<byte[]> ReadReplyAsync(
            Stream stream, byte command, CancellationToken cancellation)
        {
            Frame frame = await ReadFrameAsync(stream, cancellation).ConfigureAwait(false);
            if (frame.Command == command)
                return frame.Payload;
            CryptographicOperations.ZeroMemory(frame.Payload);
            throw new NotSupportedException("网关返回了此阶段不支持的 UniVPN 消息。");
        }

        private static async Task<byte[]> ReadAuthAsync(
            Stream stream, bool allowOtp, CancellationToken cancellation)
        {
            byte[] response = await ReadReplyAsync(stream, Auth, cancellation).ConfigureAwait(false);
            try
            {
                return ParseAuth(response, allowOtp);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(response);
            }
        }

        private static byte[] BuildHello(string domain)
        {
            int length = FieldLength(domain);
            if (length > DomainSize)
                throw new ArgumentException("UniVPN 认证域超过 256 个 UTF-8 字节。");
            byte[] bytes = new byte[340];
            Convert.FromHexString("FEFCEFBEC192A4D600000000001D0144").CopyTo(bytes, 0);
            Utf8.GetBytes(domain.AsSpan(), bytes.AsSpan(80, DomainSize));
            bytes[337] = 1;
            return bytes;
        }

        private static byte[] BuildAuth(UniVpnConnectionOptions options, string password)
        {
            int userSize = EscapedSize(options.Username), passSize = EscapedSize(password);
            // 稳定的本地管理单播地址，不声明已经通过设备登记或合规验证。
            byte[] input = Utf8.GetBytes(options.Username + "\0" + options.Host);
            string mac;
            try
            {
                Span<byte> hash = stackalloc byte[32];
                SHA256.HashData(input, hash);
                hash[0] = (byte)((hash[0] & 0xfc) | 2);
                mac = Convert.ToHexString(hash[..6]).Insert(4, "-").Insert(9, "-");
                CryptographicOperations.ZeroMemory(hash);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(input);
            }

            const int firstField = DomainSize + 4;
            int length = firstField + 12 + userSize + passSize + mac.Length;
            if (length > ushort.MaxValue)
                throw new ArgumentException("UniVPN 认证字段过长。");

            byte[] payload = new byte[length];
            try
            {
                Utf8.GetBytes(options.AuthDomain.AsSpan(), payload.AsSpan(0, DomainSize));
                int offset = firstField;
                WriteEscapedField(payload, ref offset, 1, options.Username, userSize);
                WriteEscapedField(payload, ref offset, 2, password, passSize);
                WriteTlvHeader(payload, ref offset, 3, mac.Length);
                Utf8.GetBytes(mac.AsSpan(), payload.AsSpan(offset));
                return payload;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(payload);
                throw;
            }
        }

        private static byte[] BuildOtp(string otp)
        {
            if (FieldLength(otp) > 32)
                throw new ArgumentException("UniVPN 验证码超过 32 个 UTF-8 字节。");
            byte[] payload = new byte[33];
            payload[0] = 1;
            Utf8.GetBytes(otp.AsSpan(), payload.AsSpan(1));
            return payload;
        }

        private static int FieldLength(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > ushort.MaxValue || value.Contains('\0'))
                throw new ArgumentException("UniVPN 认证字段为空、过长或包含 NUL。");
            try
            {
                return Utf8.GetByteCount(value);
            }
            catch (EncoderFallbackException)
            {
                throw new ArgumentException("UniVPN 认证字段不能编码为 UTF-8。");
            }
        }

        private static int EscapedSize(string value)
        {
            int size = FieldLength(value) + 1;
            foreach (char ch in value)
                if (ch is '%' or '&' or '+')
                    size += 2;
            return size;
        }

        private static void WriteEscapedField(
            Span<byte> payload, ref int offset, ushort type, string value, int size)
        {
            WriteTlvHeader(payload, ref offset, type, size);
            Span<byte> field = payload.Slice(offset, size);
            int read = Utf8.GetBytes(value.AsSpan(), field);
            int write = size - 1;
            field[write] = 0;
            while (read > 0)
            {
                byte item = field[--read];
                int escape = item switch { (byte)'%' => '5', (byte)'&' => '6', (byte)'+' => 'B', _ => 0 };
                if (escape != 0)
                {
                    field[--write] = (byte)escape;
                    field[--write] = (byte)'2';
                    field[--write] = (byte)'%';
                }
                else
                {
                    field[--write] = item;
                }
            }
            offset += size;
        }

        private static void WriteTlvHeader(Span<byte> payload, ref int offset, ushort type, int size)
        {
            BinaryPrimitives.WriteUInt16BigEndian(payload[offset..], type);
            BinaryPrimitives.WriteUInt16BigEndian(payload[(offset + 2)..], (ushort)size);
            offset += 4;
        }

        private static ReadOnlySpan<byte> ReadTlv(ReadOnlySpan<byte> payload, ref int offset, out ushort type)
        {
            if (payload.Length - offset < 4)
                throw new InvalidDataException("UniVPN TLV 头不完整。");
            type = BinaryPrimitives.ReadUInt16BigEndian(payload[offset..]);
            int length = BinaryPrimitives.ReadUInt16BigEndian(payload[(offset + 2)..]);
            offset += 4;
            if (length > payload.Length - offset)
                throw new InvalidDataException("UniVPN TLV 负载不完整。");
            ReadOnlySpan<byte> value = payload.Slice(offset, length);
            offset += length;
            return value;
        }

        private static byte[] ParseAuth(ReadOnlySpan<byte> payload, bool allowOtp)
        {
            if (payload.Length < 4)
                throw new InvalidDataException("UniVPN 认证结果不完整。");
            uint result = BinaryPrimitives.ReadUInt32BigEndian(payload);
            if (result is not (0 or 1) || (result == 1 && !allowOtp))
                throw new AuthenticationException("UniVPN 网关拒绝认证，或需要额外的认证步骤。");
            if (payload.Length < 8)
                throw new AuthenticationException("UniVPN 网关未返回受支持的认证结果。");

            int offset = 8;
            int tokenOffset = -1;
            bool challenge = false;
            while (offset < payload.Length)
            {
                ReadOnlySpan<byte> value = ReadTlv(payload, ref offset, out ushort type);
                if (result == 0 && type == 3 && tokenOffset < 0 && value.Length == TokenSize)
                    tokenOffset = offset - TokenSize;
                else if (result == 1 && type == 2 && !challenge && value.Length == 1 && value[0] == 1)
                    challenge = true;
                else
                    throw new NotSupportedException("网关返回未支持的认证、终端合规或其他安全要求。");
            }

            if (result == 0 && tokenOffset >= 0)
                return payload.Slice(tokenOffset, TokenSize).ToArray();
            if (challenge)
                return null;
            throw new AuthenticationException("UniVPN 网关未返回有效令牌或受支持的验证码挑战。");
        }

        private static AddressAssignment ParseAddress(ReadOnlySpan<byte> payload)
        {
            if (payload.Length < 4 || payload[0] != 0)
                throw new InvalidDataException("UniVPN 网关未提供虚拟 IPv4 地址。");
            int offset = 4;
            IPAddress address = null;
            int prefix = 0;
            var routes = new List<IPNetwork>();
            while (offset < payload.Length)
            {
                ReadOnlySpan<byte> value = ReadTlv(payload, ref offset, out ushort type);
                if (type == 1)
                {
                    if (address != null || value.Length != 5 || value[4] > 32 ||
                        value[0] is 0 or 127 or >= 224)
                        throw new InvalidDataException("UniVPN 分配的 IPv4 地址或前缀无效。");
                    address = new IPAddress(value[..4]);
                    prefix = value[4];
                }
                else if (type == 6)
                {
                    if (value.Length % 5 != 0)
                        throw new InvalidDataException("UniVPN 分流路由字段长度无效。");
                    for (int i = 0; i < value.Length; i += 5)
                    {
                        ReadOnlySpan<byte> entry = value.Slice(i, 5);
                        int bits = entry[4];
                        uint network = BinaryPrimitives.ReadUInt32BigEndian(entry);
                        uint hostMask = bits switch { 0 => uint.MaxValue, <= 32 => uint.MaxValue >> bits, _ => 0 };
                        if (bits > 32 || (network & hostMask) != 0)
                            throw new InvalidDataException("UniVPN 分流路由地址或前缀无效。");
                        routes.Add(new IPNetwork(new IPAddress(entry[..4]), bits));
                    }
                }
            }

            if (address == null)
                throw new InvalidDataException("UniVPN 分配响应缺少虚拟 IPv4 地址。");
            return new AddressAssignment(address, prefix, routes.ToArray());
        }
    }
}
