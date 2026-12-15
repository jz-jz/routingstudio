using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Net.Sockets;
using System.ComponentModel;

namespace RoutingStudio;

internal enum CaptureStartupStage
{
    PhysicalInterface, RecoveryGuard, TunDevice, PhysicalCapture, TunChallenge, PhysicalChallenge, SystemProxy
}

// 启动边界只发布受控阶段和错误码；原异常仅保留给诊断与测试，不进入界面或内存日志。
internal sealed class CaptureStartupException(CaptureStartupStage stage, Exception cause)
    : IOException($"系统分流启动失败 · {StageLabel(stage)}：{FailureLabel(cause)}", cause)
{
    internal CaptureStartupStage Stage { get; } = stage;

    internal static string StageLabel(CaptureStartupStage value) => value switch
    {
        CaptureStartupStage.PhysicalInterface => "物理出口识别",
        CaptureStartupStage.RecoveryGuard => "网络恢复监护",
        CaptureStartupStage.TunDevice => "TUN 网卡与监听",
        CaptureStartupStage.PhysicalCapture => "WinDivert 物理接管",
        CaptureStartupStage.TunChallenge => "TUN 双向自检",
        CaptureStartupStage.PhysicalChallenge => "物理接口双向自检",
        CaptureStartupStage.SystemProxy => "系统代理接管",
        _ => "系统流量接入"
    };

    private static string FailureLabel(Exception value) => value switch
    {
        NativeDivertValidationException known => known.Message,
        SocketException socket => $"套接字错误 {socket.NativeErrorCode}。",
        Win32Exception windows => $"Windows 错误 {windows.NativeErrorCode}。",
        UnauthorizedAccessException => "权限不足，请检查管理员授权。",
        TimeoutException => "等待超时。",
        PlatformNotSupportedException => "当前系统或进程架构不受支持。",
        InvalidDataException => $"配置或校验未通过（HRESULT 0x{value.HResult:X8}）。",
        _ => $"操作未完成（HRESULT 0x{value.HResult:X8}）。"
    };
}

// 只管理本次接管的资源；每个底层组件仍负责自身失败时的收尾。
internal sealed class SystemCaptureSession : IAsyncDisposable
{
    // 与 licenses/WinDivert-2.2.2.lock.json 中安装包的 x64 文件一致。
    private const string DivertDllSha256 = "c1e060ee19444a259b2162f8af0f3fe8c4428a1c6f694dce20de194ac8d7d9a2";
    private const string DivertDriverSha256 = "8da085332782708d8767bcace5327a6ec7283c17cfb85e40b03cd2323a90ddc2";
    private readonly ProxyEngine engine;
    private readonly UniVpnCoordinator accounts;
    private readonly Dictionary<string, UniVpnGateway> gateways;
    private readonly UniVpnPacketOutlet outlets = new();
    private readonly CancellationTokenSource lifetime = new();
    private readonly TaskCompletionSource publication = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object lifecycle = new();
    private readonly ConditionalWeakTable<UniVpnSession, Task<Exception>> attachments = new();
    private readonly ConcurrentQueue<RuntimeLog> outletLogs = new();
    private NativeTunCapture capture;
    private SystemProxyLease guardian;
    private Task disposal;
    private bool physicalActive;
    private volatile bool active;
    internal NetworkRecoveryReport RecoveryReport { get; private set; }

    private SystemCaptureSession(ProxyEngine engine, UniVpnCoordinator accounts, UniVpnGateway[] gateways)
    {
        this.engine = engine;
        this.accounts = accounts;
        this.gateways = gateways.ToDictionary(Profile.UniVpnPolicy, StringComparer.Ordinal);
    }

    internal bool Active => active && !Completion.IsCompleted;
    internal Task Completion => capture?.Completion ?? Task.CompletedTask;
    internal NativeTunCaptureStats Stats => capture?.GetStats();
    internal bool TryReadLog(out RuntimeLog log)
    {
        if (outletLogs.TryDequeue(out log)) return true;
        if (capture != null) return capture.TryReadLog(out log);
        log = null;
        return false;
    }

    internal static async Task<SystemCaptureSession> StartAsync(ProxyEngine engine, UniVpnCoordinator accounts,
        UniVpnGateway[] gateways, string recoveryDirectory, CancellationToken cancellation,
        IProgress<CaptureStartupStage> progress = null)
    {
        if (!NativeTunDevice.IsElevated)
            throw new UnauthorizedAccessException("系统分流需要 Windows 管理员授权，请重新以管理员身份打开 RoutingStudio。");
        var session = new SystemCaptureSession(engine, accounts, gateways);
        var stage = CaptureStartupStage.PhysicalInterface;
        try
        {
            progress?.Report(stage);
            cancellation.ThrowIfCancellationRequested();
            var physical = NativeEgress.ReadPhysicalInterface();
            NativeEgress.Activate(physical);
            session.physicalActive = true;
            stage = CaptureStartupStage.RecoveryGuard;
            progress?.Report(stage);
            SystemProxyLease guardian;
            try
            {
                guardian = await Task.Run(() => SystemProxyLease.Prepare(recoveryDirectory,
                    id => StartWatchdog(recoveryDirectory, id), cancellation), cancellation).ConfigureAwait(false);
            }
            catch (SystemProxyLease.PreparationRecoveryException error)
            {
                session.guardian = error.Lease;
                throw;
            }
            session.guardian = guardian;
            string nativeDirectory = Path.Combine(AppContext.BaseDirectory, "native");
            string driver = Path.Combine(nativeDirectory, "wintun.dll");
            string divertDll = Path.Combine(nativeDirectory, "WinDivert.dll");
            NativeTunCapture capture;
            stage = CaptureStartupStage.TunDevice;
            progress?.Report(stage);
            try
            {
                capture = await NativeTunCapture.StartAsync(driver, engine, session.RouteRawAsync, cancellation, guardian,
                    openDivert: async (index, token) =>
                    {
                        progress?.Report(CaptureStartupStage.PhysicalCapture);
                        try
                        {
                            return await NativeDivertDevice.StartAsync(divertDll, DivertDllSha256,
                                DivertDriverSha256, index, token).ConfigureAwait(false);
                        }
                        catch (Exception failure) when (failure is not OperationCanceledException)
                        {
                            throw new CaptureStartupException(CaptureStartupStage.PhysicalCapture, failure);
                        }
                    }, isOwnEgress: NativeEgress.MatchesOwnedOutbound, rawTcpAlive: session.outlets.HasLiveTcpFlow)
                    .ConfigureAwait(false);
            }
            catch (CaptureRollbackException error)
            {
                // 保留本次捕获句柄及真实清理结果，重试时重新核验，不能留下永久失败占位符。
                session.capture = error.Capture;
                throw;
            }
            session.capture = capture;
            stage = CaptureStartupStage.TunChallenge;
            progress?.Report(stage);
            var health = await capture.ProbeHealthAsync(cancellation).ConfigureAwait(false);
            if (!health.Healthy) throw new IOException("系统流量接入未通过双向自检。");
            stage = CaptureStartupStage.PhysicalChallenge;
            progress?.Report(stage);
            await capture.ProbePhysicalHealthAsync(physical, cancellation).ConfigureAwait(false);
            bool CaptureAlive() => !capture.Completion.IsCompleted && !engine.HasExited;
            if (!CaptureAlive()) throw new IOException("系统流量接入在启动完成前已中断。");
            stage = CaptureStartupStage.SystemProxy;
            progress?.Report(stage);
            // Windows 可能在写入代理租约后立即发来 CONNECT；先登记等待发布的入口。
            session.PrepareUniVpnGate();
            await Task.Run(() => guardian.Apply(engine.Endpoints.DefaultPort, cancellation, CaptureAlive), cancellation)
                .ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (!CaptureAlive()) throw new IOException("系统流量接入在启动完成前已中断。");
            return session;
        }
        catch (Exception failure)
        {
            Exception diagnosed = failure is CaptureStartupException or OperationCanceledException or AggregateException
                ? failure : new CaptureStartupException(stage, failure);
            try { await session.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup)
            {
                throw new CaptureStartupRecoveryException(session, diagnosed, session.RecoveryReport ??
                    new NetworkRecoveryReport([NetworkRecoveryDiagnostic.FromException(NetworkRecoveryStage.Capture, cleanup)], []));
            }
            if (ReferenceEquals(diagnosed, failure)) throw;
            throw diagnosed;
        }
    }

    private void PrepareUniVpnGate() => engine.UniVpnConnect = ConnectUniVpnAsync;

    internal void Publish(CancellationToken cancellation)
    {
        lock (lifecycle)
        {
            cancellation.ThrowIfCancellationRequested();
            if (disposal != null || Completion.IsCompleted || engine.HasExited)
                throw new IOException("系统流量接入在发布前已结束。");
            active = true;
            publication.TrySetResult();
        }
    }

    private static Process StartWatchdog(string directory, Guid id)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };
        info.ArgumentList.Add("--watch-system-proxy");
        info.ArgumentList.Add(directory);
        info.ArgumentList.Add(id.ToString("D"));
        return Process.Start(info) ?? throw new IOException("无法启动系统代理恢复监护进程。");
    }

    private async Task<(UniVpnSession Session, NativeTunCapture Target)> FindSessionAsync(NativeRouteDecision decision,
        CancellationToken cancellation)
    {
        if (!gateways.TryGetValue(decision.Outlet, out UniVpnGateway gateway))
            throw new InvalidDataException("所选 UniVPN 账号已不存在。");
        Task<UniVpnSession> opening;
        lock (lifecycle)
        {
            RequireActiveCapture(cancellation);
            opening = accounts.EnsureConnectedAsync(gateway, cancellation);
        }
        UniVpnSession session = await opening.ConfigureAwait(false);
        if (session == null)
        {
            cancellation.ThrowIfCancellationRequested();
            UniVpnConnectionState state = accounts.GetState(gateway);
            if (state.certificateIssue != null)
                throw new UniVpnOutletUnavailableException(certificatePending: true);
            if (state.error != null)
                throw new InvalidDataException(state.error);
            throw new UniVpnOutletUnavailableException(certificatePending: false);
        }

        lock (lifecycle)
        {
            NativeTunCapture target = RequireActiveCapture(cancellation);
            if (!attachments.TryGetValue(session, out var worker))
            {
                try
                {
                    worker = outlets.Attach(session, (packet, token) => InjectUniVpnAsync(session, target, packet, token));
                }
                catch (IOException error) { worker = Task.FromResult<Exception>(error); }
                attachments.Add(session, worker);
                _ = ObserveOutletAsync(session, worker);
            }
            if (worker.IsCompleted)
                throw new IOException("此 UniVPN 会话的出口已停止，请重新连接此账号。");
            return (session, target);
        }
    }

    private NativeTunCapture RequireActiveCapture(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!active || capture.Completion.IsCompleted)
            throw new IOException("系统流量接入未就绪，不能绑定新的 UniVPN 出口。");
        return capture;
    }

    private async ValueTask InjectUniVpnAsync(UniVpnSession session, NativeTunCapture target,
        ReadOnlyMemory<byte> packet, CancellationToken cancellation)
    {
        if (!accounts.TryBeginTraffic(session)) return;
        bool received = false;
        try
        {
            await target.InjectAsync(packet, cancellation).ConfigureAwait(false);
            received = true;
        }
        finally
        {
            accounts.EndTraffic(session, received);
        }
    }

    private async Task SendUniVpnAsync(UniVpnSession session, ReadOnlyMemory<byte> packet, CancellationToken cancellation)
    {
        if (!accounts.TryBeginTraffic(session))
            throw new UniVpnFlowException("此 UniVPN 会话已停止。");
        bool sent = false;
        try
        {
            await outlets.SendAsync(session, packet, cancellation).ConfigureAwait(false);
            sent = true;
        }
        finally
        {
            accounts.EndTraffic(session, sent);
        }
    }

    private async Task ObserveOutletAsync(UniVpnSession session, Task<Exception> worker)
    {
        Exception failure;
        try { failure = await worker.ConfigureAwait(false); }
        catch (Exception error) { failure = error; }
        if (failure != null &&
            !(session.Completion.IsCompletedSuccessfully &&
                session.Completion.Result is ObjectDisposedException { ObjectName: nameof(UniVpnSession) }) &&
            !(lifetime.IsCancellationRequested && failure is OperationCanceledException or ObjectDisposedException))
            outletLogs.Enqueue(new RuntimeLog(DateTime.Now.ToString("HH:mm:ss"), "warning", "UniVPN 出口",
                "一个 UniVPN 会话的出口已停止，仅影响使用此会话的连接。"));
    }

    private async Task<Stream> ConnectUniVpnAsync(NativeRouteDecision decision, ProxyRequest request, CancellationToken cancellation)
    {
        await publication.Task.WaitAsync(cancellation).ConfigureAwait(false);
        var (session, target) = await FindSessionAsync(decision, cancellation).ConfigureAwait(false);
        return await outlets.ConnectAsync(session, request.UniVpnDialHost,
            request.Port, target.Address4, cancellation).ConfigureAwait(false);
    }

    private async Task<bool> RouteRawAsync(ReadOnlyMemory<byte> packet, ProxyRequest request, CancellationToken cancellation)
    {
        if (NativeIpPacket.Read(packet.Span, out NativeIpPacketInfo info) != NativeIpPacketStatus.Success)
            return true;
        // 启动自检不走 raw 路径；普通流在发布前不要把未就绪误判成拒绝。
        await publication.Task.WaitAsync(cancellation).ConfigureAwait(false);
        // 强制出口的内部 socket 优先于普通应用规则；旧会话关闭后也不能改走其他出口。
        if (outlets.TryGetForcedSession(info, out UniVpnSession session) ||
            outlets.TryGetOriginalSession(info, out session))
        {
            if (session != null)
            {
                await SendUniVpnAsync(session, packet, cancellation).ConfigureAwait(false);
                engine.ObserveRawPacket(request, null, info.PayloadLength);
            }
            return true;
        }
        // 普通 TCP 先交给透明监听器恢复域名并匹配规则，再以强制 socket 接入 UniVPN。
        // SYN 本身没有 TLS SNI，不能提前把它按 IP 匹配的默认出口发走。
        if (info.Protocol == ProtocolType.Tcp) return false;
        NativeRouteDecision decision = await engine.SelectPacketAsync(request, info.Protocol == ProtocolType.Udp, cancellation)
            .ConfigureAwait(false);
        if (!engine.IsUniVpn(decision)) return false;
        if (info.IpVersion != 4)
            throw new UniVpnIpv4TargetException("所选 UniVPN 通道仅支持 IPv4，不能承载原始 IPv6 数据报 [univpn_ipv6_unsupported]。");
        try
        {
            (session, _) = await FindSessionAsync(decision, cancellation).ConfigureAwait(false);
        }
        catch (UniVpnOutletUnavailableException unavailable)
        {
            engine.RecordRawUniVpnUnavailable(request, decision, unavailable);
            throw;
        }
        await SendUniVpnAsync(session, packet, cancellation).ConfigureAwait(false);
        engine.ObserveRawPacket(request, decision, info.PayloadLength);
        return true;
    }

    public ValueTask DisposeAsync()
    {
        lock (lifecycle)
        {
            active = false;
            publication.TrySetCanceled();
            // 立即标记捕获取消，再让后台做清理，避免核心先停而捕获仍提交新流。
            capture?.BeginStop();
            return new ValueTask(disposal ??= Task.Run(DisposeCoreAsync));
        }
    }

    private async Task DisposeCoreAsync()
    {
        var cleanup = new NetworkCleanup();
        cleanup.Try(lifetime.Cancel);
        cleanup.Try(() => engine.UniVpnConnect = null);
        // 先取消接入与所有会话，彼此独立的收尾同时进行；不等 VPN 退出后才停止捕获。
        Task<bool> captureStop = capture == null ? Task.FromResult(true) :
            cleanup.TryAsync(() => capture.DisposeAsync().AsTask());
        Task<bool> accountsStop = cleanup.TryAsync(accounts.StopAsync);
        Task<bool> outletsStop = cleanup.TryAsync(() => outlets.DisposeAsync().AsTask());
        cleanup.Try(() => guardian?.RestoreProxy());
        await Task.WhenAll(captureStop, accountsStop, outletsStop).ConfigureAwait(false);
        bool tunStopped = await captureStop.ConfigureAwait(false);
        var pending = new List<NetworkRecoveryDiagnostic>();
        var runtime = new List<NetworkRecoveryDiagnostic>();
        if (capture?.CleanupReport is { } report) pending.AddRange(report.Pending);
        else if (!tunStopped) pending.Add(new(NetworkRecoveryStage.Capture, "cleanup_unconfirmed"));
        try
        {
            guardian?.Dispose();
            if (guardian != null)
                pending.RemoveAll(item => item.Stage is NetworkRecoveryStage.TunAdapter or NetworkRecoveryStage.SystemProxy
                    or NetworkRecoveryStage.Firewall);
        }
        catch (NetworkRecoveryException error) { pending.AddRange(error.Report.Pending); }
        if (physicalActive && pending.Count == 0)
        {
            cleanup.Try(NativeEgress.Deactivate);
            physicalActive = false;
        }
        cleanup.Try(lifetime.Dispose);
        foreach (var error in cleanup.Failures)
            runtime.Add(NetworkRecoveryDiagnostic.FromException(NetworkRecoveryStage.Capture, error));
        RecoveryReport = new(pending, runtime);
        if (!RecoveryReport.Confirmed) throw new NetworkRecoveryException(RecoveryReport);
    }

    internal async Task<NetworkRecoveryReport> RetryRecoveryAsync()
    {
        if (disposal != null)
        {
            try { await disposal.ConfigureAwait(false); }
            catch (Exception) { /* 原收尾结果已保存；只重试仍由租约认领的资源。 */ }
        }
        if (RecoveryReport == null)
            return new([new(NetworkRecoveryStage.Capture, "cleanup_unconfirmed")], []);
        // 不能复制上次的 Capture/WinDivert 失败结论；收尾结束后依据当前句柄重新判断。
        var pending = RecoveryReport.Pending.ToList();
        if (capture != null)
        {
            pending.RemoveAll(item => item.Stage is NetworkRecoveryStage.Capture or NetworkRecoveryStage.WinDivert);
            pending.AddRange((await capture.RetryRecoveryAsync().ConfigureAwait(false)).Pending);
        }
        if (guardian != null)
        {
            pending.RemoveAll(item => item.Stage is
                NetworkRecoveryStage.LeaseJournal or NetworkRecoveryStage.LeaseOwner or NetworkRecoveryStage.Watchdog or
                NetworkRecoveryStage.SystemProxy or NetworkRecoveryStage.Firewall or NetworkRecoveryStage.TunAdapter);
            // 互斥等待和设备核验可能阻塞，不能占用处理状态查询与用户操作的消息线程。
            try { await Task.Run(guardian.Dispose).ConfigureAwait(false); }
            catch (NetworkRecoveryException error) { pending.AddRange(error.Report.Pending); }
        }
        if (physicalActive && pending.Count == 0)
        {
            NativeEgress.Deactivate();
            physicalActive = false;
        }
        return RecoveryReport = new(pending, RecoveryReport.RuntimeFaults);
    }
}

// 清理各阶段彼此独立；保留原始异常，直到安全的生命周期边界统一处理。
internal sealed class NetworkCleanup
{
    private readonly List<Exception> failures = new();
    internal bool Failed { get { lock (failures) return failures.Count != 0; } }
    internal IReadOnlyList<Exception> Failures { get { lock (failures) return failures.ToArray(); } }

    internal void Add(Exception error)
    {
        lock (failures)
            if (!failures.Contains(error)) failures.Add(error);
    }

    internal void Try(Action action)
    {
        try { action(); }
        catch (Exception error) { Add(error); }
    }

    internal async Task<bool> TryAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return true;
        }
        catch (Exception error) { Add(error); return false; }
    }

    internal AggregateException ToException(string message) => new(message, Failures);

    internal void ThrowIfFailed(string message)
    {
        if (Failed) throw ToException(message);
    }
}
