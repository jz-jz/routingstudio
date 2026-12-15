using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace RoutingStudio;

internal static class UniVpnCoordinatorTest
{
    // 44 字节的有效 IPv4/UDP 报文，生命周期用例只验证原样转发。
    private static readonly byte[] Packet = Convert.FromHexString(
        "4500002C000140004011B6BCC0000201C000020204D223280018F993726F7574696E672D6C6F6F706261636B");

    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        CancellationToken cancellation = deadline.Token;
        using var peer = new LoopbackGateway(cancellation);
        TimeSpan idle = TimeSpan.FromSeconds(1);
        await using var coordinator = new UniVpnCoordinator(idle, peer.OpenAsync);
        var first = new UniVpnGateway("127.0.0.1", peer.Port, "first", peer.Pin);
        var alias = first with { Host = "127.0.0.1." };
        var manual = first with { Username = "manual" };
        var rejecting = first with { Username = "rejecting" };
        var pending = first with { Username = "pending" };
        var armed = first with { Username = "armed" };
        const string secret = "local-credential-to-redact";

        Check(coordinator.GetState(first).status == "disconnected" && !coordinator.HasSessions,
            "未连接时没有会话");
        Reject<InvalidOperationException>(() => coordinator.SubmitOtp(first, "1234"), "未请求验证码不能提交");

        coordinator.Connect(first, secret, "test", "gateway.test", onDemand: true);
        Check(coordinator.GetState(alias) is { status: "armed", onDemand: true } && coordinator.HasSessions &&
            peer.AuthenticationCount == 0 && !coordinator.TryGetAuthenticatedSession(first, out _),
            "待命保护账号状态，但不建立连接");
        using var canceledCall = new CancellationTokenSource();
        Task<UniVpnSession> canceledWaiter = coordinator.EnsureConnectedAsync(first, canceledCall.Token);
        Task<UniVpnSession> one = coordinator.EnsureConnectedAsync(alias, cancellation);
        Task<UniVpnSession> two = coordinator.EnsureConnectedAsync(first, cancellation);
        await WaitForStateAsync(coordinator, first, "waitingOtp", cancellation);
        Check(peer.AuthenticationCount == 1 && coordinator.GetState(alias) is { needsOtp: true, onDemand: true },
            "并发首包合并为一次认证和验证码挑战");
        canceledCall.Cancel();
        try
        {
            await canceledWaiter;
            throw new InvalidOperationException("取消调用方必须结束该调用的等待");
        }
        catch (OperationCanceledException) when (canceledCall.IsCancellationRequested) { }
        coordinator.SubmitOtp(first, "123456");
        UniVpnSession[] joined = await Task.WhenAll(one, two);
        UniVpnSession session = joined[0];
        Check(session != null && session == joined[1] &&
            coordinator.TryGetAuthenticatedSession(alias, out UniVpnSession previous) && previous == session &&
            peer.AuthenticationCount == 1, "取消一个等待方不影响另一个等待方或共享会话");

        Check(coordinator.TryBeginTraffic(session), "已认证会话接受真实数据");
        await Task.Delay(idle + TimeSpan.FromMilliseconds(100), cancellation);
        Check(coordinator.GetState(first).authenticated, "在途数据完成前不会断开");
        await session.SendPacketAsync(Packet, cancellation);
        await peer.CheckPacketAsync(cancellation);
        coordinator.EndTraffic(session, transferred: true);
        await Task.Delay(TimeSpan.FromMilliseconds(200), cancellation);
        Check(coordinator.GetState(first).authenticated, "真实转发重置空闲期限");
        await WaitForStateAsync(coordinator, first, "armed", cancellation);
        Check(session.Completion.IsCompleted && !coordinator.TryGetAuthenticatedSession(first, out _) &&
            peer.AuthenticationCount == 1, "空闲只关闭通道并恢复待命");

        Task<UniVpnSession> reopening = coordinator.EnsureConnectedAsync(first, cancellation);
        await WaitForStateAsync(coordinator, first, "waitingOtp", cancellation);
        coordinator.SubmitOtp(alias, "123456");
        UniVpnSession reopened = await reopening;
        Check(reopened != null && reopened != session && peer.AuthenticationCount == 2,
            "下一次匹配流量使用本次会话凭据重新连接");
        await coordinator.DisconnectAsync(alias).WaitAsync(cancellation);
        Check(reopened.Completion.IsCompleted && await coordinator.EnsureConnectedAsync(first, cancellation) == null &&
            coordinator.GetState(first) is { status: "disconnected", onDemand: false },
            "显式断开关闭通道并取消按需");

        coordinator.Connect(manual, secret, "test", "gateway.test");
        await WaitForStateAsync(coordinator, manual, "authenticated", cancellation);
        await Task.Delay(idle + TimeSpan.FromMilliseconds(100), cancellation);
        Check(coordinator.GetState(manual) is { authenticated: true, onDemand: false } &&
            peer.AuthenticationCount == 3, "默认手动连接立即认证，不受空闲断开影响");
        bool wasActive = coordinator.TryGetAuthenticatedSession(manual, out UniVpnSession manualSession);
        coordinator.ClearCertificateFailure(manual);
        Check(wasActive && coordinator.TryGetAuthenticatedSession(manual, out var retained) && retained == manualSession,
            "清理证书故障时保留已认证会话");

        coordinator.Connect(rejecting, secret, "test", "gateway.test", onDemand: true);
        Check(await coordinator.EnsureConnectedAsync(rejecting, cancellation) == null &&
            coordinator.GetState(rejecting) is { status: "failed", onDemand: false, error: not null },
            "网关拒绝认证后暂停按需");
        var authenticationFailure = coordinator.GetState(rejecting);
        coordinator.ClearCertificateFailure(rejecting);
        Check(authenticationFailure.certificateIssue == null && coordinator.GetState(rejecting) == authenticationFailure,
            "清理证书故障时保留普通认证失败");
        for (int i = 0; i < 5; i++)
            Check(await coordinator.EnsureConnectedAsync(rejecting, cancellation) == null,
                "失败后匹配流量不能重新认证");
        Check(peer.AuthenticationCount == 4, "认证失败仅有一次凭据提交");

        coordinator.Connect(armed, secret, "test", "gateway.test", onDemand: true);
        coordinator.Connect(pending, secret, "test", "gateway.test", onDemand: true);
        Task<UniVpnSession> interrupted = coordinator.EnsureConnectedAsync(pending, cancellation);
        await WaitForStateAsync(coordinator, pending, "waitingOtp", cancellation);
        await coordinator.StopAsync().WaitAsync(cancellation);
        Check(await interrupted == null && !coordinator.HasSessions && peer.AuthenticationCount == 5 &&
            coordinator.GetState(pending).status == "disconnected" &&
            coordinator.GetState(rejecting).status == "disconnected" &&
            coordinator.GetState(manual).status == "disconnected" &&
            await coordinator.EnsureConnectedAsync(armed, cancellation) == null,
            "停止回收手动、失败、待命及等待验证码的账号");

        while (coordinator.TryReadLog(out RuntimeLog log))
            Check(!log.message.Contains(secret, StringComparison.Ordinal), "状态日志不泄漏密码");

        await VerifyCertificateFailureAsync(peer, cancellation);
        await VerifyAutoConnectAsync(peer, cancellation);
    }

    private static async Task VerifyAutoConnectAsync(LoopbackGateway peer, CancellationToken cancellation)
    {
        var scope = new UniVpnCredentialScope("test", "gateway.test");
        var site = new UniVpnGateway("127.0.0.1", peer.Port, "first", peer.Pin);
        var path = Path.Combine(AppContext.BaseDirectory, "univpn-auto-settings.json");
        var settings = new WorkspaceSettings(path, readExisting: false);
        settings.SaveUniVpn([site with { AutoScope = scope }], true);
        Check(settings.UniVpnGateways.Single().AutoScope == null, "站点导入不能代替用户授权");
        settings.SetUniVpnAutoScope(settings.UniVpnGateways.Single(), scope);
        settings = new WorkspaceSettings(path);
        var gateway = settings.UniVpnGateways.Single();
        Check(gateway.AutoScope == scope && settings.MergeUniVpn([site]).Single().AutoScope == scope,
            "重开工作区和原站点重复导入保留已授权的认证域及 TLS 名称");
        Check(settings.MergeUniVpn([gateway with { Username = "other" }]).Single().AutoScope == null &&
            settings.MergeUniVpn([gateway with { CertificateSha256 = new string('A', 64) }]).Single().AutoScope == null &&
            settings.MergeUniVpn([gateway with { Host = "other.test" }]).Single().AutoScope == null,
            "更换账号、证书或网关不继承自动认证授权");

        await using var coordinator = new UniVpnCoordinator(openSession: peer.OpenAsync);
        int before = peer.AuthenticationCount, reads = 0;
        string ReadSaved()
        {
            Interlocked.Increment(ref reads);
            return "synthetic-password";
        }

        coordinator.ArmSaved(site, ReadSaved);
        Check(!coordinator.HasSessions && reads == 0, "未授权站点不待命、不读取密码");
        for (int round = 1; round <= 2; round++)
        {
            coordinator.ArmSaved(gateway, ReadSaved);
            Check(coordinator.GetState(gateway).status == "armed" && reads == round - 1 &&
                await coordinator.EnsureConnectedAsync(site with { Username = "other" }, cancellation) == null,
                "只在当前授权账号首次命中时读取凭据");
            var first = coordinator.EnsureConnectedAsync(site, cancellation);
            var second = coordinator.EnsureConnectedAsync(site, cancellation);
            await WaitForStateAsync(coordinator, site, "waitingOtp", cancellation);
            Check(!first.IsCompleted && !second.IsCompleted && reads == round && peer.AuthenticationCount == before + round,
                "并发命中只读一次密码，且每次重启仍须完成网关验证码");
            coordinator.SubmitOtp(site, "123456");
            var session = await first;
            Check(session != null && session == await second, "共享授权会话");
            await coordinator.StopAsync().WaitAsync(cancellation);
            Check(session.Completion.IsCompleted && await coordinator.EnsureConnectedAsync(site, cancellation) == null,
                "停止后清空旧会话和待命，不在后台重连");
        }

        coordinator.ArmSaved(gateway, () => null);
        Check(await coordinator.EnsureConnectedAsync(site, cancellation) == null &&
            coordinator.GetState(site).error.Contains("密码不存在") &&
            await coordinator.EnsureConnectedAsync(site, cancellation) == null && peer.AuthenticationCount == before + 2,
            "密码已移除时不访问网关、不循环重试");
        await coordinator.DisconnectAsync(site);

        var workspace = new DesktopWorkspace(settings, coordinator);
        workspace.SetCaptureMode("manual");
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        coordinator.ArmSaved(gateway with { Host = "127.0.0.1." }, () =>
        {
            reading.SetResult();
            resume.Wait(cancellation);
            return ReadSaved();
        });
        var waiting = coordinator.EnsureConnectedAsync(site, cancellation);
        await reading.Task.WaitAsync(cancellation);
        try
        {
            workspace.SetUniVpnAutoConnect(workspace.TestGatewayId, scope.domain, scope.tlsName, false);
            Check(workspace.UniVpnState(site).status == "disconnecting", "旧认证尚未退出");
            try
            {
                workspace.SetUniVpnAutoConnect(workspace.TestGatewayId, scope.domain, scope.tlsName, true);
                throw new InvalidOperationException("断开期间不能重新授权自动认证");
            }
            catch (InvalidDataException error) when (error.Message.Contains("正在断开")) { }
            Check(new WorkspaceSettings(path).UniVpnGateways.Single().AutoScope == null, "断开期间不能写回授权");
        }
        finally { resume.Set(); }
        await WaitForStateAsync(coordinator, site, "disconnected", cancellation);
        Check(await waiting == null && !coordinator.HasSessions && peer.AuthenticationCount == before + 2,
            "读取凭据期间撤销授权，旧回调也不得发起认证");
        int previousReads = reads;
        settings.SetUniVpnAutoScope(settings.UniVpnGateways.Single(), scope);
        coordinator.ArmSaved(settings.UniVpnGateways.Single(), ReadSaved);
        Check(coordinator.GetState(site).status == "armed" && reads == previousReads,
            "断开完成后可重新待命，命中前不读密码");
    }

    private static async Task VerifyCertificateFailureAsync(LoopbackGateway peer, CancellationToken cancellation)
    {
        const string password = "certificate-test-password";
        const string rawError = "internal-tls-diagnostic-test-marker";
        int openCount = 0;
        int authenticatedBefore = peer.AuthenticationCount;
        await using var coordinator = new UniVpnCoordinator(openSession: (options, suppliedPassword, requestOtp, token) =>
        {
            Interlocked.Increment(ref openCount);
            if (options.CertificateSha256 == peer.Pin)
                return peer.OpenAsync(options, suppliedPassword, requestOtp, token);

            // 注入含诊断及测试密码的底层异常，验证对外状态和日志只传递固定证书提示。
            return Task.FromException<UniVpnSession>(new UniVpnCertificateException(UniVpnCertificateIssue.PinMismatch,
                new AuthenticationException(rawError + " " + suppliedPassword)));
        });
        var confirmed = new UniVpnGateway("127.0.0.1", peer.Port, "certificate", peer.Pin);
        string wrongPin = (peer.Pin[0] == '0' ? "1" : "0") + peer.Pin[1..];
        var previous = confirmed with { CertificateSha256 = wrongPin };
        coordinator.Connect(previous, password, "test", "gateway.test", onDemand: true);

        Check(await coordinator.EnsureConnectedAsync(previous, cancellation) == null, "证书拒绝后没有会话");
        UniVpnConnectionState failed = coordinator.GetState(previous);
        Check(failed is { status: "failed", authenticated: false, needsOtp: false, onDemand: false,
                certificateIssue: nameof(UniVpnCertificateIssue.PinMismatch), error: not null } &&
            failed.error.Contains("指纹不符", StringComparison.Ordinal) &&
            !failed.error.Contains(rawError, StringComparison.Ordinal) &&
            !failed.error.Contains(password, StringComparison.Ordinal),
            "已保存指纹不匹配时，状态须记录证书分类和脱敏提示");
        for (int i = 0; i < 5; i++)
            Check(await coordinator.EnsureConnectedAsync(previous, cancellation) == null,
                "证书失败后，后续匹配流量不能重试认证");
        Check(Volatile.Read(ref openCount) == 1 && peer.AuthenticationCount == authenticatedBefore &&
            coordinator.GetState(previous) == failed, "证书失败只尝试一次并保留故障状态");

        coordinator.ClearCertificateFailure(confirmed);
        Check(coordinator.GetState(previous) is { status: "disconnected", error: null, certificateIssue: null } &&
            await coordinator.EnsureConnectedAsync(confirmed, cancellation) == null &&
            Volatile.Read(ref openCount) == 1 && peer.AuthenticationCount == authenticatedBefore,
            "清理证书故障后回到未连接，等待显式连接");
        coordinator.Connect(confirmed, password, "test", "gateway.test");
        Check(await coordinator.EnsureConnectedAsync(confirmed, cancellation) != null &&
            coordinator.GetState(confirmed) is { status: "authenticated", certificateIssue: null } &&
            Volatile.Read(ref openCount) == 2 && peer.AuthenticationCount == authenticatedBefore + 1,
            "显式连接使用新指纹并完成回环认证");

        int warnings = 0;
        while (coordinator.TryReadLog(out RuntimeLog log))
        {
            Check(!log.message.Contains(rawError, StringComparison.Ordinal) &&
                !log.message.Contains(password, StringComparison.Ordinal), "证书故障日志须隐藏底层异常和凭据");
            if (log.level == "warn" && log.message == failed.error) warnings++;
        }
        Check(warnings == 1, "协调器只记录一次脱敏证书故障");
    }

    private static async Task WaitForStateAsync(UniVpnCoordinator coordinator, UniVpnGateway gateway,
        string status, CancellationToken cancellation)
    {
        while (coordinator.GetState(gateway).status != status)
        {
            UniVpnConnectionState state = coordinator.GetState(gateway);
            if (state.status == "failed")
                throw new InvalidOperationException($"等待 {status} 时登录失败：{state.error}");
            try { await Task.Delay(10, cancellation); }
            catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
            {
                throw new TimeoutException($"账号 {gateway.Username} 等待 {status} 超时，当前为 {state.status}。", error);
            }
        }
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException(scenario);
    }

    private static void Reject<T>(Action action, string scenario) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException(scenario);
    }

    // 使用回环 TCP 验证会话生命周期；认证编码、验证码、绑定和数据仍通过实际协议收发。
    private sealed class LoopbackGateway : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentBag<SslStream> _peers = new();
        private readonly SemaphoreSlim _accept = new(1);
        private readonly CancellationToken _deadline;
        private int _count;
        private SslStream _lastData;

        internal LoopbackGateway(CancellationToken deadline)
        {
            _deadline = deadline;
            _listener.Start();
        }

        internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        internal string Pin { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        internal int AuthenticationCount => Volatile.Read(ref _count);

        internal async Task<UniVpnSession> OpenAsync(UniVpnConnectionOptions options, string password,
            Func<CancellationToken, Task<string>> requestOtp, CancellationToken cancellation)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _deadline);
            CancellationToken token = linked.Token;
            SslStream control = null, controlPeer = null, data = null, dataPeer = null;
            byte[] sessionToken = null;
            try
            {
                (control, controlPeer) = await OpenLoopbackAsync(options, token);
                Task controlReplies = ServeControlAsync(controlPeer, options.Username, token);
                Task<(byte[] Token, UniVpnProtocol.AddressAssignment Address)> login =
                    AuthenticateAsync(control, options, password, requestOtp, token);
                password = null;
                await Task.WhenAll(controlReplies, login);
                (sessionToken, UniVpnProtocol.AddressAssignment address) = await login;

                (data, dataPeer) = await OpenLoopbackAsync(options, token);
                await Task.WhenAll(UniVpnProtocol.BindDataAsync(data, sessionToken, token), ServeDataAsync(dataPeer, token));
                UniVpnSession session = CreateSession(control, data, sessionToken, address, 0);
                control = data = null;
                sessionToken = null;
                _lastData = dataPeer;
                _peers.Add(controlPeer);
                _peers.Add(dataPeer);
                controlPeer = dataPeer = null;
                return session;
            }
            finally
            {
                control?.Dispose();
                controlPeer?.Dispose();
                data?.Dispose();
                dataPeer?.Dispose();
                if (sessionToken != null) CryptographicOperations.ZeroMemory(sessionToken);
            }
        }

        private async Task<(SslStream Client, SslStream Server)> OpenLoopbackAsync(UniVpnConnectionOptions options,
            CancellationToken cancellation)
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Check(options.Host == "127.0.0.1" && options.Port == Port &&
                options.TlsServerName == "gateway.test" && options.CertificateSha256 == Pin, "透传网关和证书指纹");
            try
            {
                await _accept.WaitAsync(cancellation);
                try
                {
                    await socket.ConnectAsync(_listener.LocalEndpoint, cancellation);
                    Socket peer = await _listener.AcceptSocketAsync(cancellation);
                    return (new LoopbackStream(socket), new LoopbackStream(peer));
                }
                finally { _accept.Release(); }
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        private static async Task<(byte[], UniVpnProtocol.AddressAssignment)> AuthenticateAsync(
            SslStream control, UniVpnConnectionOptions options, string password,
            Func<CancellationToken, Task<string>> requestOtp, CancellationToken cancellation)
        {
            Task<byte[]> opening = UniVpnProtocol.AuthenticateAsync(control, options, password, requestOtp, cancellation);
            password = null;
            byte[] token = await opening;
            try { return (token, await UniVpnProtocol.RequestAddressAsync(control, token, cancellation)); }
            catch
            {
                CryptographicOperations.ZeroMemory(token);
                throw;
            }
        }

        private async Task ServeControlAsync(SslStream control, string username, CancellationToken cancellation)
        {
            await control.ReadExactlyAsync(new byte[340], cancellation);
            await UniVpnProtocol.WriteFrameAsync(control, 0x00, new byte[4], cancellation);
            await ReadCommandAsync(control, 0x01, cancellation);
            Interlocked.Increment(ref _count);
            if (username == "rejecting")
            {
                await UniVpnProtocol.WriteFrameAsync(control, 0x01, Convert.FromHexString("00000002"), cancellation);
                return;
            }
            if (username is "first" or "pending")
            {
                await UniVpnProtocol.WriteFrameAsync(control, 0x01,
                    Convert.FromHexString("00000001000000000002000101"), cancellation);
                await ReadCommandAsync(control, UniVpnProtocol.Otp, cancellation);
            }
            await UniVpnProtocol.WriteFrameAsync(control, 0x01,
                Convert.FromHexString("000000000000000000030020" + new string('1', 64)), cancellation);
            await ReadCommandAsync(control, 0x03, cancellation);
            await UniVpnProtocol.WriteFrameAsync(control, 0x03,
                Convert.FromHexString("0000000000010005C000020918"), cancellation);
        }

        private static async Task ServeDataAsync(SslStream data, CancellationToken cancellation)
        {
            await ReadCommandAsync(data, 0x64, cancellation);
            await UniVpnProtocol.WriteFrameAsync(data, 0x64, new byte[1], cancellation);
        }

        private static async Task ReadCommandAsync(SslStream stream, byte command, CancellationToken cancellation)
        {
            UniVpnProtocol.Frame frame = await UniVpnProtocol.ReadFrameAsync(stream, cancellation);
            CryptographicOperations.ZeroMemory(frame.Payload);
            Check(frame.Command == command, "收到预期的真实回环协议帧");
        }

        internal async Task CheckPacketAsync(CancellationToken cancellation)
        {
            UniVpnProtocol.Frame frame = await UniVpnProtocol.ReadFrameAsync(_lastData, cancellation);
            Check(frame.Command == UniVpnProtocol.DataPacket &&
                frame.Payload.AsSpan(UniVpnProtocol.PacketPrefix).SequenceEqual(Packet), "回环对端收到完整 IPv4 数据");
        }

        public void Dispose()
        {
            foreach (SslStream peer in _peers) peer.Dispose();
            _listener.Stop();
            _accept.Dispose();
        }

        // UniVpnSession 的传输类型为 SslStream；回环测试沿用其收发与关闭契约，无需安装本机测试证书。
        private sealed class LoopbackStream(NetworkStream stream) : SslStream(stream)
        {
            internal LoopbackStream(Socket socket) : this(new NetworkStream(socket, ownsSocket: true)) { }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                => stream.ReadAsync(buffer, cancellationToken);

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
                => stream.WriteAsync(buffer, cancellationToken);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
        private static extern UniVpnSession CreateSession(SslStream control, SslStream data, byte[] token,
            UniVpnProtocol.AddressAssignment address, uint legacySession);
    }
}

internal sealed partial class DesktopWorkspace
{
    // 只装配合成设置与已有协调器，不枚举本机网卡或凭据。
    internal DesktopWorkspace(WorkspaceSettings fixture, UniVpnCoordinator accounts)
    {
        settings = fixture;
        uniVpn = accounts;
    }

    internal string TestGatewayId => UniVpnCredentialId(UniVpnGateways.Single());
}
