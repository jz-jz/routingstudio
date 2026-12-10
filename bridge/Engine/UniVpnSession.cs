using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace RoutingStudio
{
    [Flags]
    internal enum UniVpnCertificateIssue
    {
        None = 0, Missing = 1, UntrustedRoot = 2, ChainInvalid = 4, NameMismatch = 8, TimeInvalid = 16, PinMismatch = 32
    }

    internal sealed class UniVpnCertificateException(UniVpnCertificateIssue issue, Exception cause)
        : AuthenticationException(Describe(issue), cause)
    {
        internal UniVpnCertificateIssue Issue => issue;

        private static string Describe(UniVpnCertificateIssue issue) => issue switch
        {
            _ when issue.HasFlag(UniVpnCertificateIssue.PinMismatch) =>
                "UniVPN 网关证书与已固定的指纹不符。请检查网关，并通过可信渠道重新核对完整 SHA-256 指纹。",
            _ when issue.HasFlag(UniVpnCertificateIssue.TimeInvalid) =>
                "UniVPN 网关证书已过期或尚未生效。请核对系统时间，并联系网关管理员更新证书。",
            _ when issue.HasFlag(UniVpnCertificateIssue.Missing) =>
                "UniVPN 网关未提供服务器证书，无法确认网关身份。",
            _ when issue.HasFlag(UniVpnCertificateIssue.UntrustedRoot) &&
                issue.HasFlag(UniVpnCertificateIssue.NameMismatch) =>
                "UniVPN 网关证书不受系统信任，且 TLS 服务名不匹配。请检查网关，通过可信渠道核对证书指纹后确认信任。",
            _ when issue.HasFlag(UniVpnCertificateIssue.UntrustedRoot) =>
                "UniVPN 网关证书不受系统信任。请检查网关，通过可信渠道核对证书指纹后确认信任。",
            _ when issue.HasFlag(UniVpnCertificateIssue.NameMismatch) =>
                "UniVPN TLS 服务名与网关证书不匹配。请检查网关证书及认证设置中的 TLS 服务名。",
            _ => "UniVPN 网关证书链或吊销状态校验失败。请检查网关证书及当前网络。"
        };
    }

    internal sealed class UniVpnSession : IAsyncDisposable
    {
        private readonly SslStream _control;
        private readonly SslStream _data;
        private readonly byte[] _token;
        private readonly uint _legacySession;
        private readonly CancellationTokenSource _stop = new();
        private readonly CancellationToken _lifetime;
        private readonly SemaphoreSlim _dataWriter = new(1);
        private readonly Channel<byte[]> _packets = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(128) { SingleWriter = true });
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task<Exception> _completion;
        private Exception _terminal;

        internal UniVpnLease Lease { get; }
        internal int PrefixLength { get; }
        internal IReadOnlyList<IPNetwork> Routes { get; }
        internal Task<Exception> Completion => _completion;

        private UniVpnSession(
            SslStream control, SslStream data, byte[] token, UniVpnProtocol.AddressAssignment address, uint legacySession = 0)
        {
            _control = control;
            _data = data;
            _token = token;
            _legacySession = legacySession;
            Lease = new UniVpnLease(address.Address, address.DnsServers ?? Array.Empty<IPAddress>());
            PrefixLength = address.PrefixLength;
            Routes = Array.AsReadOnly(address.Routes);
            _lifetime = _stop.Token;
            _completion = FinishAsync();
        }

        internal static async Task<UniVpnSession> ConnectAsync(
            UniVpnConnectionOptions options, string password,
            Func<CancellationToken, Task<string>> requestOtp, CancellationToken cancellation)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);
            ArgumentException.ThrowIfNullOrWhiteSpace(options.TlsServerName);
            ArgumentOutOfRangeException.ThrowIfLessThan(options.Port, 1);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(options.Port, 65535);
            ArgumentNullException.ThrowIfNull(requestOtp);
            ArgumentException.ThrowIfNullOrEmpty(password);

            SslStream control = null, data = null;
            byte[] token = null;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                var physical = NativeEgress.CapturePhysicalBinding();
                (control, IPEndPoint peer) = await OpenTlsAsync(
                    options.Host, options.Port, options.TlsServerName, physical, cancellation, options.CertificateSha256)
                    .ConfigureAwait(false);
                UniVpnProtocol.Generation generation = await UniVpnProtocol.CheckHelloAsync(control, options.AuthDomain, cancellation)
                    .ConfigureAwait(false);
                if (generation == UniVpnProtocol.Generation.Legacy)
                {
                    byte[] identity = control.RemoteCertificate.GetCertHash(HashAlgorithmName.SHA256);
                    control.Dispose();
                    control = null;
                    (control, _) = await OpenTlsAsync(peer.Address.ToString(), peer.Port, options.TlsServerName,
                        physical, cancellation, options.CertificateSha256).ConfigureAwait(false);
                    RequireSameIdentity(identity, control);
                    uint sessionId = await UniVpnLegacyProtocol.AuthenticateAsync(control, options, password, cancellation)
                        .ConfigureAwait(false);
                    password = null;
                    control.Dispose();
                    control = null;
                    (control, _) = await OpenTlsAsync(peer.Address.ToString(), peer.Port, options.TlsServerName,
                        physical, cancellation, options.CertificateSha256).ConfigureAwait(false);
                    RequireSameIdentity(identity, control);
                    var legacyAddress = await UniVpnLegacyProtocol.RequestLeaseAsync(control, sessionId, cancellation).ConfigureAwait(false);
                    var legacy = new UniVpnSession(control, control, Array.Empty<byte>(), legacyAddress, sessionId);
                    control = null;
                    legacy.ThrowIfStopped();
                    return legacy;
                }
                Task<byte[]> authentication = UniVpnProtocol.AuthenticateAsync(
                    control, options, password, requestOtp, cancellation, helloChecked: true);
                password = null;
                token = await authentication.ConfigureAwait(false);
                UniVpnProtocol.AddressAssignment address = await UniVpnProtocol.RequestAddressAsync(
                    control, token, cancellation).ConfigureAwait(false);

                // 数据通道复用相同物理网卡和控制通道的对端 IP；TLS 仍校验原服务名。
                (data, _) = await OpenTlsAsync(peer.Address.ToString(), peer.Port, options.TlsServerName,
                    physical, cancellation, options.CertificateSha256).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(
                    control.RemoteCertificate.GetCertHash(HashAlgorithmName.SHA256),
                    data.RemoteCertificate.GetCertHash(HashAlgorithmName.SHA256)))
                    throw new AuthenticationException("UniVPN 两条 TLS 通道的网关身份不一致。");

                await UniVpnProtocol.BindDataAsync(data, token, cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                var session = new UniVpnSession(control, data, token, address);
                control = data = null;
                token = null;
                session.ThrowIfStopped();
                return session;
            }
            finally
            {
                if (token != null)
                    CryptographicOperations.ZeroMemory(token);
                try
                {
                    data?.Dispose();
                }
                finally
                {
                    control?.Dispose();
                }
            }
        }

        internal Task SendPacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellation)
        {
            if (!UniVpnProtocol.IsCompleteIPv4(packet.Span))
                throw new ArgumentException("UniVPN 仅接受长度完整的 IPv4 包。", nameof(packet));

            byte[] padded = PadShortPacket(packet.Span);
            if (padded != null) packet = padded;
            if (_legacySession != 0)
                return SendDataFrameAsync((byte)UniVpnLegacyProtocol.Data, packet, cancellation);
            byte[] payload = new byte[UniVpnProtocol.PacketPrefix + packet.Length];
            packet.CopyTo(payload.AsMemory(UniVpnProtocol.PacketPrefix));
            return SendDataFrameAsync(UniVpnProtocol.DataPacket, payload, cancellation);
        }

        internal async Task<byte[]> ReceivePacketAsync(CancellationToken cancellation)
        {
            ThrowIfStopped();
            byte[] packet;
            try
            {
                packet = await _packets.Reader.ReadAsync(cancellation).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                ThrowIfStopped();
                throw;
            }
            Exception error = Volatile.Read(ref _terminal);
            if (error != null)
            {
                CryptographicOperations.ZeroMemory(packet);
                ExceptionDispatchInfo.Throw(error);
            }
            return packet;
        }

        public async ValueTask DisposeAsync()
        {
            Stop(new ObjectDisposedException(nameof(UniVpnSession)));
            await _completion.ConfigureAwait(false);
        }

        private static async Task<(SslStream Stream, IPEndPoint Peer)> OpenTlsAsync(
            string host, int port, string tlsServerName, NativeEgress.Binding physical, CancellationToken cancellation,
            string certificateSha256 = null)
        {
            Socket socket = await NativeEgress.ConnectAsync(host, port, allowIpv6: true, physical, cancellation)
                .ConfigureAwait(false);
            return await AuthenticateTlsAsync(socket, tlsServerName, cancellation, certificateSha256).ConfigureAwait(false);
        }

        internal static async Task<(SslStream Stream, IPEndPoint Peer)> AuthenticateTlsAsync(
            Socket socket, string tlsServerName, CancellationToken cancellation, string certificateSha256 = null)
        {
            SslStream tls = null;
            UniVpnCertificateIssue certificateIssue = UniVpnCertificateIssue.None;
            try
            {
                var peer = (IPEndPoint)socket.RemoteEndPoint;
                socket.NoDelay = true;
                byte[] pin = certificateSha256 == null ? null : Convert.FromHexString(certificateSha256);
                if (pin != null && pin.Length != 32) throw new ArgumentException("UniVPN 证书指纹必须为 SHA-256。");
                tls = new SslStream(new NetworkStream(socket, ownsSocket: true), false, (_, certificate, chain, errors) =>
                    {
                        certificateIssue = UniVpnCertificateIssue.None;
                        if (certificate == null)
                        {
                            certificateIssue = UniVpnCertificateIssue.Missing;
                            return false;
                        }
                        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                        DateTime now = DateTime.UtcNow;
                        if (now < leaf.NotBefore.ToUniversalTime() || now > leaf.NotAfter.ToUniversalTime())
                            certificateIssue |= UniVpnCertificateIssue.TimeInvalid;
                        if (pin != null)
                        {
                            if (!CryptographicOperations.FixedTimeEquals(pin, leaf.GetCertHash(HashAlgorithmName.SHA256)))
                                certificateIssue |= UniVpnCertificateIssue.PinMismatch;
                        }
                        else
                        {
                            if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
                                certificateIssue |= UniVpnCertificateIssue.NameMismatch;
                            if ((errors & SslPolicyErrors.RemoteCertificateChainErrors) != 0)
                                certificateIssue |= chain != null && chain.ChainStatus.Any(status =>
                                    (status.Status & (X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)) != 0)
                                    ? UniVpnCertificateIssue.UntrustedRoot : UniVpnCertificateIssue.ChainInvalid;
                        }
                        // 未固定指纹时保持系统校验；固定后仍严格检查指纹和有效期。
                        return certificateIssue == UniVpnCertificateIssue.None &&
                            (pin != null || errors == SslPolicyErrors.None);
                    });
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = tlsServerName,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.Online
                }, cancellation).ConfigureAwait(false);
                return (tls, peer);
            }
            catch (Exception error)
            {
                if (tls != null)
                    tls.Dispose();
                else
                    socket.Dispose();
                if (error is AuthenticationException && certificateIssue != UniVpnCertificateIssue.None)
                    throw new UniVpnCertificateException(certificateIssue, error);
                throw;
            }
        }

        private async Task<Exception> FinishAsync()
        {
            try
            {
                if (_legacySession != 0)
                    await Task.WhenAll(RunWorkerAsync(ReadLegacyAsync), RunWorkerAsync(SendLegacyKeepalivesAsync)).ConfigureAwait(false);
                else await Task.WhenAll(
                    RunWorkerAsync(ReadControlAsync),
                    RunWorkerAsync(ReadDataAsync),
                    RunWorkerAsync(SendControlKeepalivesAsync),
                    RunWorkerAsync(SendDataKeepalivesAsync)).ConfigureAwait(false);
            }
            finally
            {
                await _closed.Task.ConfigureAwait(false);
                while (_packets.Reader.TryRead(out byte[] packet))
                    CryptographicOperations.ZeroMemory(packet);
                CryptographicOperations.ZeroMemory(_token);
                _stop.Dispose();
            }
            return Volatile.Read(ref _terminal);
        }

        private static void RequireSameIdentity(byte[] expected, SslStream stream)
        {
            if (!CryptographicOperations.FixedTimeEquals(expected, stream.RemoteCertificate.GetCertHash(HashAlgorithmName.SHA256)))
                throw new AuthenticationException("UniVPN 两条 TLS 通道的网关身份不一致。");
        }

        private async Task ReadLegacyAsync()
        {
            while (true)
            {
                var frame = await UniVpnLegacyProtocol.ReadFrameAsync(_control, _lifetime).ConfigureAwait(false);
                try
                {
                    if (frame.Command == UniVpnLegacyProtocol.Keepalive) continue;
                    if (frame.Command == UniVpnLegacyProtocol.Revoked)
                        throw new AuthenticationException("UniVPN 网关已撤销会话。");
                    if (frame.Command != UniVpnLegacyProtocol.Data)
                        throw new NotSupportedException("UniVPN 旧版网关发来不支持的运行期消息。");
                    int prefix = UniVpnProtocol.IsCompleteIPv4(frame.Payload) ? 0 : 2;
                    if (frame.Payload.Length < prefix || !UniVpnProtocol.IsCompleteIPv4(frame.Payload.AsSpan(prefix)))
                        throw new InvalidDataException("UniVPN 旧版数据报文无效。");
                    byte[] packet = frame.Payload.AsSpan(prefix).ToArray();
                    try { await _packets.Writer.WriteAsync(packet, _lifetime).ConfigureAwait(false); }
                    catch { CryptographicOperations.ZeroMemory(packet); throw; }
                }
                finally { CryptographicOperations.ZeroMemory(frame.Payload); }
            }
        }

        private async Task SendLegacyKeepalivesAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            while (await timer.WaitForNextTickAsync(_lifetime).ConfigureAwait(false))
                await SendDataFrameAsync((byte)UniVpnLegacyProtocol.Keepalive, ReadOnlyMemory<byte>.Empty, _lifetime).ConfigureAwait(false);
        }

        // 部分网关丢弃不超过 40 字节的 IP 包。裸 ACK 增加 TCP NOP，其余短包增加 IP NOP，不改应用数据。
        internal static byte[] PadShortPacket(ReadOnlySpan<byte> packet)
        {
            if (packet.Length > 40) return null;
            int oldHeader = (packet[0] & 15) * 4;
            int padding = ((41 - packet.Length + 3) / 4) * 4;
            byte[] result = new byte[packet.Length + padding];
            bool bareTcp = packet.Length == 40 && oldHeader == 20 && packet[9] == 6 && packet[32] >> 4 == 5;
            int ipHeader = oldHeader;
            if (bareTcp)
            {
                packet.CopyTo(result);
                result.AsSpan(40, 4).Fill(1);
                result[32] = (byte)((6 << 4) | (result[32] & 15));
                result[36] = result[37] = 0;
                uint tcpSum = 6 + 24;
                for (int i = 12; i < 20; i += 2) tcpSum += BinaryPrimitives.ReadUInt16BigEndian(result.AsSpan(i));
                for (int i = 20; i < result.Length; i += 2) tcpSum += BinaryPrimitives.ReadUInt16BigEndian(result.AsSpan(i));
                while (tcpSum > ushort.MaxValue) tcpSum = (tcpSum & 0xffff) + (tcpSum >> 16);
                BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(36), (ushort)~tcpSum);
            }
            else
            {
                packet[..oldHeader].CopyTo(result);
                result.AsSpan(oldHeader, padding).Fill(1);
                packet[oldHeader..].CopyTo(result.AsSpan(oldHeader + padding));
                ipHeader += padding;
                result[0] = (byte)(0x40 | (ipHeader / 4));
            }
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(2), (ushort)result.Length);
            result[10] = result[11] = 0;
            uint sum = 0;
            for (int i = 0; i < ipHeader; i += 2) sum += BinaryPrimitives.ReadUInt16BigEndian(result.AsSpan(i));
            while (sum > ushort.MaxValue) sum = (sum & 0xffff) + (sum >> 16);
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(10), (ushort)~sum);
            return result;
        }

        private async Task RunWorkerAsync(Func<Task> worker)
        {
            try
            {
                await worker().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                // 任一通道终止时，正常取消其余工作。
            }
            catch (Exception error)
            {
                // 后台通道的原始错误交给下一次发送或接收。
                Stop(error);
            }
        }

        private async Task ReadControlAsync()
        {
            while (true)
            {
                UniVpnProtocol.Frame frame = await UniVpnProtocol.ReadFrameAsync(_control, _lifetime)
                    .ConfigureAwait(false);
                CryptographicOperations.ZeroMemory(frame.Payload);
                switch (frame.Command)
                {
                    case UniVpnProtocol.ControlKeepalive:
                        break;
                    case UniVpnProtocol.Revoked:
                        throw new AuthenticationException("UniVPN 网关已撤销会话。");
                    case UniVpnProtocol.Otp:
                        throw new AuthenticationException("UniVPN 网关要求重新认证，旧会话已关闭。");
                    default:
                        throw new NotSupportedException("UniVPN 网关发来不支持的运行期控制消息。");
                }
            }
        }

        private async Task ReadDataAsync()
        {
            while (true)
            {
                UniVpnProtocol.Frame frame = await UniVpnProtocol.ReadFrameAsync(_data, _lifetime)
                    .ConfigureAwait(false);
                if (frame.Command == UniVpnProtocol.DataKeepalive && frame.Payload.Length == 0)
                    continue;
                if (frame.Command != UniVpnProtocol.DataPacket ||
                    frame.Payload.Length < UniVpnProtocol.PacketPrefix ||
                    !UniVpnProtocol.IsCompleteIPv4(frame.Payload.AsSpan(UniVpnProtocol.PacketPrefix)))
                {
                    CryptographicOperations.ZeroMemory(frame.Payload);
                    throw new InvalidDataException("UniVPN 数据通道返回了无效帧或不完整的 IPv4 包。");
                }

                byte[] packet = frame.Payload.AsSpan(UniVpnProtocol.PacketPrefix).ToArray();
                CryptographicOperations.ZeroMemory(frame.Payload);
                try
                {
                    await _packets.Writer.WriteAsync(packet, _lifetime).ConfigureAwait(false);
                }
                catch
                {
                    CryptographicOperations.ZeroMemory(packet);
                    throw;
                }
            }
        }

        private async Task SendControlKeepalivesAsync()
        {
            long start = Stopwatch.GetTimestamp();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            while (await timer.WaitForNextTickAsync(_lifetime).ConfigureAwait(false))
            {
                uint elapsed = unchecked((uint)(long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                await UniVpnProtocol.WriteKeepaliveAsync(_control, _token, elapsed, _lifetime)
                    .ConfigureAwait(false);
            }
        }

        private async Task SendDataKeepalivesAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(_lifetime).ConfigureAwait(false))
                await SendDataFrameAsync(UniVpnProtocol.DataKeepalive, ReadOnlyMemory<byte>.Empty, _lifetime)
                    .ConfigureAwait(false);
        }

        private async Task SendDataFrameAsync(
            byte command, ReadOnlyMemory<byte> payload, CancellationToken cancellation)
        {
            ThrowIfStopped();
            using var combined = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _lifetime);
            try
            {
                await _dataWriter.WaitAsync(combined.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                ThrowIfStopped();
                throw;
            }

            try
            {
                ThrowIfStopped();
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    if (_legacySession != 0)
                        await UniVpnLegacyProtocol.WriteFrameAsync(_data, _legacySession, command, payload, combined.Token).ConfigureAwait(false);
                    else
                        await UniVpnProtocol.WriteFrameAsync(_data, command, payload, combined.Token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    // 写入中断可能只发出半帧，此通道不能再发送下一帧。
                    Stop(error is OperationCanceledException && cancellation.IsCancellationRequested
                        ? new IOException("UniVPN 发送中断，数据通道已关闭。", error)
                        : error);
                    if (error is not OperationCanceledException || !cancellation.IsCancellationRequested)
                        ThrowIfStopped();
                    throw;
                }
            }
            finally
            {
                _dataWriter.Release();
            }
        }

        private void ThrowIfStopped()
        {
            Exception error = Volatile.Read(ref _terminal);
            if (error != null)
                ExceptionDispatchInfo.Throw(error);
        }

        private void Stop(Exception error)
        {
            if (Interlocked.CompareExchange(ref _terminal, error, null) != null)
                return;
            try
            {
                using (_data)
                using (_control)
                {
                    _packets.Writer.TryComplete(error);
                    _stop.Cancel();
                }
            }
            finally
            {
                _closed.TrySetResult();
            }
        }
    }
}
