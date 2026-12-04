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
    internal sealed class UniVpnSession : IAsyncDisposable
    {
        private readonly SslStream _control;
        private readonly SslStream _data;
        private readonly byte[] _token;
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
            SslStream control, SslStream data, byte[] token, UniVpnProtocol.AddressAssignment address)
        {
            _control = control;
            _data = data;
            _token = token;
            // 已公开验证的地址分配没有 DNS 字段；由接入方明确配置。
            Lease = new UniVpnLease(address.Address, Array.Empty<IPAddress>());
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
                    options.Host, options.Port, options.TlsServerName, physical, cancellation)
                    .ConfigureAwait(false);
                Task<byte[]> authentication = UniVpnProtocol.AuthenticateAsync(
                    control, options, password, requestOtp, cancellation);
                password = null;
                token = await authentication.ConfigureAwait(false);
                UniVpnProtocol.AddressAssignment address = await UniVpnProtocol.RequestAddressAsync(
                    control, token, cancellation).ConfigureAwait(false);

                // 数据通道复用相同物理网卡和控制通道的对端 IP；TLS 仍校验原服务名。
                (data, _) = await OpenTlsAsync(peer.Address.ToString(), peer.Port, options.TlsServerName,
                    physical, cancellation).ConfigureAwait(false);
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
            string host, int port, string tlsServerName, NativeEgress.Binding physical, CancellationToken cancellation)
        {
            Socket socket = await NativeEgress.ConnectAsync(host, port, allowIpv6: true, physical, cancellation)
                .ConfigureAwait(false);
            return await AuthenticateTlsAsync(socket, tlsServerName, cancellation).ConfigureAwait(false);
        }

        internal static async Task<(SslStream Stream, IPEndPoint Peer)> AuthenticateTlsAsync(
            Socket socket, string tlsServerName, CancellationToken cancellation)
        {
            SslStream tls = null;
            try
            {
                var peer = (IPEndPoint)socket.RemoteEndPoint;
                socket.NoDelay = true;
                tls = new SslStream(new NetworkStream(socket, ownsSocket: true));
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = tlsServerName,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.Online
                }, cancellation).ConfigureAwait(false);
                return (tls, peer);
            }
            catch
            {
                if (tls != null)
                    tls.Dispose();
                else
                    socket.Dispose();
                throw;
            }
        }

        private async Task<Exception> FinishAsync()
        {
            try
            {
                await Task.WhenAll(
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
                    await UniVpnProtocol.WriteFrameAsync(_data, command, payload, combined.Token)
                        .ConfigureAwait(false);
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
