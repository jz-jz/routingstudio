using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace RoutingStudio;

internal static class DesktopLifecycleTest
{
    public static Task RunAsync() => Task.Run(() =>
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var context = new LoopContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            VerifyStartupDiagnostics();
            VerifyUniVpnImportPreservesTrust();
            VerifyQuickRules(context, deadline.Token);
            VerifyStartupCancellation(context, deadline.Token);
            VerifyUnpublishedPacketCancellation(context, deadline.Token);
            VerifyUniVpnPublicationGate(context, deadline.Token);
            VerifyFreshRecovery(context, deadline.Token);
            VerifyRecoveryKeepsMessageLoopResponsive(context, deadline.Token);
            VerifyRepeatedStartStop(context, deadline.Token);
            Pump(context, VerifyCancelledTransparentAdmissionAsync(), deadline.Token);
            VerifyStop(context, null, deadline.Token);
            VerifyStop(context, new TimeoutException("测试注入：等待代理恢复超时。"), deadline.Token);
            VerifyStop(context, new IOException("测试注入：恢复代理失败。"), deadline.Token);
            VerifyStop(context, new NetworkRecoveryException(NetworkRecoveryStage.SystemProxy, "test_unconfirmed"), deadline.Token);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    });

    private static async Task VerifyCancelledTransparentAdmissionAsync()
    {
        using var engine = new ProxyEngine(new ProxyEndpoints(18080, 18081, new Dictionary<string, int>()));
        await engine.StopProcessAsync();
        var cancelled = new CancellationToken(canceled: true);
        var request = new ProxyRequest("127.0.0.1", 22, "ssh.exe", 0, IPAddress.Loopback);
        try { await engine.RelayTcpAsync(Stream.Null, request, cancelled); }
        catch (OperationCanceledException error) when (error.CancellationToken == cancelled) { return; }
        throw new InvalidOperationException("捕获在关闭时投递的已取消 TCP 连接须按取消结束。");
    }

    private static void VerifyQuickRules(LoopContext context, CancellationToken cancellation)
    {
        var (workspace, _) = CreateManualWorkspace();
        try
        {
            workspace.Rules.Add(new RouteRule(RuleKind.Domain, "example.test", "", "REJECT"));
            workspace.Rules.Add(new RouteRule(RuleKind.Domain, "api.example.test", "", "REJECT"));
            workspace.SetQuickRule(RuleKind.Domain, "API.EXAMPLE.TEST.", "DIRECT");
            Check(workspace.Rules.Count == 2 && workspace.Rules[0].Target == "api.example.test" &&
                workspace.Rules[0].Policy == "DIRECT" && workspace.Rules[1].Target == "example.test",
                "快捷域名规则规范化、去重并优先于宽泛规则");
            workspace.SetQuickRule(RuleKind.Application, "App.exe", "REJECT");
            workspace.SetQuickRule(RuleKind.Application, "app.EXE", "DIRECT");
            Check(workspace.Rules.Count == 3 && workspace.Rules[0].Policy == "DIRECT" &&
                workspace.Rules.Count(rule => rule.Kind == RuleKind.Application) == 1,
                "快捷应用规则忽略大小写去重，不删除其他规则");
            RouteRule[] before = workspace.Rules.ToArray();
            foreach (var invalid in new[] {
                (RuleKind.Domain, "example.test,MATCH", "DIRECT"),
                (RuleKind.Application, "../App.exe", "DIRECT"),
                (RuleKind.Domain, "example.test", "missing"),
                (RuleKind.AddressAndPort, "192.0.2.1", "DIRECT") })
            {
                bool rejected = false;
                try { workspace.SetQuickRule(invalid.Item1, invalid.Item2, invalid.Item3); }
                catch (ArgumentException) { rejected = true; }
                catch (InvalidDataException) { rejected = true; }
                Check(rejected && workspace.Rules.SequenceEqual(before), "无效快捷条件不修改规则");
            }
            Check(workspace.Dirty && !workspace.Running, "快捷编辑不擅自启动代理或网络接入");
        }
        finally { Pump(context, workspace.CloseAsync(), cancellation); }
    }

    private static void VerifyStartupDiagnostics()
    {
        const string privateDetail = "https://example.invalid/private?token=fixture-secret C:\\private\\workspace";
        foreach (var stage in Enum.GetValues<CaptureStartupStage>())
        {
            var original = new IOException(privateDetail);
            var diagnosed = new CaptureStartupException(stage, original);
            string visible = DesktopWorkspace.StartupError(diagnosed);
            Check(diagnosed.Stage == stage && ReferenceEquals(diagnosed.InnerException, original),
                "启动诊断保留真实阶段和原异常供测试核查");
            Check(visible.StartsWith("系统分流启动失败 · ") && visible.Contains("HRESULT") &&
                !visible.Contains("fixture-secret") && !visible.Contains("C:\\private") && !visible.Contains("https://"),
                "界面和内存日志只显示受控阶段和错误码，不暴露任意异常原文");
        }
        var timeout = new CaptureStartupException(CaptureStartupStage.TunChallenge, new TimeoutException(privateDetail));
        Check(DesktopWorkspace.StartupError(timeout).Contains("TUN 双向自检：等待超时"),
            "网卡建立后的双向自检超时具有可识别阶段");
        var windows = new CaptureStartupException(CaptureStartupStage.PhysicalCapture,
            new System.ComponentModel.Win32Exception(5, privateDetail));
        Check(DesktopWorkspace.StartupError(windows).Contains("WinDivert 物理接管：Windows 错误 5") &&
            !DesktopWorkspace.StartupError(windows).Contains("fixture-secret"), "Windows 驱动失败仅发布数字错误码");
        foreach (var rejection in Enum.GetValues<NativeDivertRejection>())
        {
            var cause = new NativeDivertValidationException(rejection);
            var diagnosed = new CaptureStartupException(CaptureStartupStage.PhysicalCapture, cause);
            Check(DesktopWorkspace.StartupError(diagnosed).Contains(cause.Message), "安全驱动拒绝原因可见");
        }
        try { NativeDivertService.VerifyVersion(2, 1); }
        catch (NativeDivertValidationException mismatch) when (mismatch.Reason == NativeDivertRejection.Version)
        {
            Check(DesktopWorkspace.StartupError(new CaptureStartupException(CaptureStartupStage.PhysicalCapture, mismatch))
                .Contains("需要 WinDivert 2.2"), "真实版本核验失败能显示兼容要求");
            return;
        }
        throw new InvalidOperationException("WinDivert 不兼容版本未被拒绝。");
    }

    private static void VerifyUniVpnImportPreservesTrust()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "univpn-import-settings.json");
        string pin = new string('A', 64);
        var saved = new WorkspaceSettings(path, false);
        saved.SaveUniVpn([new("vpn.example.com", 443, "fixture-user", pin)], true);
        // 再次自动发现只提供站点，不能抹掉已核对的证书或手填用户名。
        saved.SaveUniVpn([new("vpn.example.com", 443)], true);
        var reopened = new WorkspaceSettings(path);
        Check(reopened.UniVpnGateways is [{ Username: "fixture-user" }] &&
            reopened.UniVpnGateways[0].CertificateSha256 == pin, "重复导入保留账号与该站点的证书固定");
        reopened.SaveUniVpn([new("other.example.com", 443, "fixture-user")], true);
        Check(reopened.UniVpnGateways[0].CertificateSha256 == null, "证书固定不能继承到另一个网关");
    }

    private static void VerifyStartupCancellation(LoopContext context, CancellationToken cancellation)
    {
        var (workspace, port) = CreateManualWorkspace();
        Action resumeStartup = null;
        try
        {
            var startup = workspace.Start(false);
            // 后台监听已启动；暂扣消息线程的续体，让取消发生在候选资源发布前。
            resumeStartup = context.Queue.Take(cancellation);
            ConnectLoopback(port, cancellation);
            Check(workspace.CanCancel && !workspace.Running, "启动等待发布时仍可取消");
            workspace.Poll();
            workspace.Cancel();
            Check(!workspace.CanCancel && workspace.State == "正在取消", "轮询后取消命令仍可到达");

            var resume = resumeStartup;
            resumeStartup = null;
            resume();
            Pump(context, startup, cancellation);
            Check(!workspace.Running && !workspace.CaptureActive && workspace.CanStart &&
                workspace.RecoveryIssue == null, "取消后不发布运行状态，且回滚可以确认");
            CheckLoopbackClosed(port, cancellation);
        }
        finally
        {
            resumeStartup?.Invoke();
            Pump(context, workspace.CloseAsync(), cancellation);
        }
    }

    private static void VerifyUnpublishedPacketCancellation(LoopContext context, CancellationToken cancellation)
    {
        using var engine = new ProxyEngine(new ProxyEndpoints(18080, 0, new Dictionary<string, int>()));
        var accounts = new UniVpnCoordinator();
        var session = NewCapture(engine, accounts, []);
        using var captureStop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        try
        {
            // 合法的 IPv4 UDP 单报文，只进入真实的 raw 回调；没有创建或模拟 TUN。
            byte[] packet = Convert.FromHexString("4500001D0001000040118E7DC000020AC6336414C00001BB00090000A5");
            Check(NativeIpPacket.Read(packet, out var info) == NativeIpPacketStatus.Success &&
                info.Protocol == ProtocolType.Udp, "发布等待使用有效的应用 UDP 报文");
            var request = new ProxyRequest(info.DestinationAddress.ToString(), info.DestinationPort,
                null, 0, info.DestinationAddress);
            var queued = RouteRawAsync(session, packet, request, captureStop.Token);
            Check(!queued.IsCompleted && !session.Active, "未发布的 UDP 报文等待，不提前选路或拒绝");
            captureStop.Cancel();
            try { Pump(context, queued, cancellation); }
            catch (OperationCanceledException error) when (error.CancellationToken == captureStop.Token) { }
            Check(queued.IsCanceled && !session.Active, "捕获取消释放等待，不依赖随后发布");
        }
        finally
        {
            captureStop.Cancel();
            Pump(context, session.DisposeAsync().AsTask(), cancellation);
            Pump(context, accounts.DisposeAsync().AsTask(), cancellation);
        }
    }

    private static void VerifyUniVpnPublicationGate(LoopContext context, CancellationToken cancellation)
    {
        using var engine = new ProxyEngine(new ProxyEndpoints(18080, 0, new Dictionary<string, int>()));
        var accounts = new UniVpnCoordinator(openSession: (_, _, _, _) =>
            throw new InvalidOperationException("发布等待和回滚不得发起认证"));
        var request = new ProxyRequest("gateway-fixture.example", 443, null, 0);
        var decision = new NativeRouteDecision("univpn", "unconfigured-fixture", "Match") { OutletType = "univpn" };

        var pendingPublish = NewCapture(engine, accounts, []);
        try
        {
            PrepareUniVpnGate(pendingPublish);
            using var client = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var cancelled = engine.UniVpnConnect(decision, request, client.Token);
            var waiting = engine.UniVpnConnect(decision, request, cancellation);
            Check(!cancelled.IsCompleted && !waiting.IsCompleted && !pendingPublish.Active,
                "系统代理指向监听后，发布前的 UniVPN 请求仍等待，不提前查找账号");

            client.Cancel();
            try { Pump(context, cancelled, cancellation); }
            catch (OperationCanceledException error) when (error.CancellationToken == client.Token) { }
            Check(cancelled.IsCanceled && !waiting.IsCompleted, "单个连接取消不影响其他待发布连接");

            // 仅释放真实发布闸门；空站点使请求在进入认证前明确失败，不需要 TUN 或网关。
            Publication(pendingPublish).SetResult();
            try { Pump(context, waiting, cancellation); }
            catch (InvalidDataException error) when (error.Message == "所选 UniVPN 账号已不存在。") { }
            Check(waiting.IsFaulted && waiting.Exception.InnerException is InvalidDataException,
                "发布后原请求继续相同 UniVPN 出口，不回退直连");
        }
        finally
        {
            Pump(context, pendingPublish.DisposeAsync().AsTask(), cancellation);
        }

        var rollback = NewCapture(engine, accounts, []);
        try
        {
            PrepareUniVpnGate(rollback);
            var waiting = engine.UniVpnConnect(decision, request, cancellation);
            var disposed = rollback.DisposeAsync().AsTask();
            try { Pump(context, waiting, cancellation); }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
            Pump(context, disposed, cancellation);
            Check(waiting.IsCanceled && engine.UniVpnConnect == null && !accounts.HasSessions,
                "发布失败或停止释放等待并撤销监听回调，不残留认证任务");
        }
        finally
        {
            Pump(context, rollback.DisposeAsync().AsTask(), cancellation);
            Pump(context, accounts.DisposeAsync().AsTask(), cancellation);
        }
    }

    private static void VerifyStop(LoopContext context, Exception failure, CancellationToken cancellation)
    {
        var (workspace, port) = CreateManualWorkspace();
        var recovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Pump(context, workspace.Start(false), cancellation);
            var engine = Engine(workspace);
            Check(workspace.Running && workspace.CaptureMode == "manual" && !workspace.CaptureActive,
                "运行的是真实手动代理入口");
            ConnectLoopback(port, cancellation);

            // 重现入口存在但监控尚未初始化的时间窗，不访问系统代理、驱动或真实会话。
            var monitor = MonitorCancellation(workspace);
            MonitorCancellation(workspace) = null;
            using (var starting = new CancellationTokenSource())
            {
                Operation(workspace) = starting;
                try
                {
                    workspace.Poll();
                    workspace.Cancel();
                    Check(starting.IsCancellationRequested, "监控未初始化时的轮询不拦截取消");
                }
                finally
                {
                    Operation(workspace) = null;
                    MonitorCancellation(workspace) = monitor;
                }
            }

            // 此会话从未启动过 TUN。只在工作区的收尾边界注入延迟或异常。
            var unpublished = NewCapture(engine, Accounts(workspace), []);
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                try
                {
                    unpublished.Publish(cancelled.Token);
                    throw new InvalidOperationException("已取消的捕获不应发布");
                }
                catch (OperationCanceledException)
                {
                    Check(!unpublished.Active && engine.UniVpnConnect == null, "取消后未发布捕获或接入回调");
                }
            }
            Disposal(unpublished) = CompleteDisposalAsync(unpublished, recovery.Task);
            Capture(workspace) = unpublished;

            var stop = workspace.StopRunning();
            Check(workspace.Stopping && !stop.IsCompleted && ReferenceEquals(stop, workspace.StopRunning()),
                "STOP 立即返回，重复 STOP 共用尚未完成的任务");
            context.Queue.Take(cancellation)();
            Check(!stop.IsCompleted, "收尾任务未完成时不能提前确认 STOP");

            if (failure == null) recovery.SetResult();
            else recovery.SetException(failure);
            Pump(context, stop, cancellation);
            bool blocked = failure is NetworkRecoveryException;
            Check(stop.Result == !blocked, "STOP 仅在资源恢复未确认时阻止再次启动");
            CheckLoopbackClosed(port, cancellation);

            if (!blocked)
                Check(workspace.CanStart && workspace.RecoveryIssue == null, "普通 STOP 后可以重新启动");
            else
            {
                Check(workspace.RecoveryIssue != null && workspace.Warning && !workspace.CanStart &&
                    RecoveryFailure(workspace).Flatten().InnerExceptions.Contains(failure),
                    "恢复失败保持独立状态并保留原始异常，禁止再次启动");
                var issue = workspace.RecoveryIssue;
                workspace.Report("测试：普通状态更新。");
                Check(workspace.RecoveryIssue == issue && !workspace.CanStart, "普通状态更新不会清掉恢复失败");
                Pump(context, workspace.RetryRecoveryAsync(), cancellation);
                Check(workspace.RecoveryIssue == null && workspace.CanStart,
                    "重试依据已经完成的真实收尾结果恢复可启动状态");
                Pump(context, workspace.Start(false), cancellation);
                ConnectLoopback(port, cancellation);
                Pump(context, workspace.StopRunning(), cancellation);
                Check(workspace.CanStart && workspace.RecoveryIssue == null, "恢复后实际再次启动并停止本地代理入口");
            }

            var close = workspace.CloseAsync();
            Pump(context, close, cancellation);
            Check(close.Result, "EOF 收尾沿用重试后已确认的恢复结果");
        }
        finally
        {
            recovery.TrySetResult();
            Pump(context, workspace.CloseAsync(), cancellation);
        }
    }

    private static void VerifyFreshRecovery(LoopContext context, CancellationToken cancellation)
    {
        using var engine = new ProxyEngine(new ProxyEndpoints(18080, 0, new Dictionary<string, int>()));
        var accounts = new UniVpnCoordinator();
        var session = NewCapture(engine, accounts, []);
        var capture = NewNativeCapture(null, engine, (_, _, _) => Task.FromResult(false), _ => false);
        var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            SessionCapture(session) = capture;
            SetCaptureCompletion(capture, Task.CompletedTask);
            SetCaptureCleanup(capture, new([], []));
            SetSessionRecovery(session, new([new(NetworkRecoveryStage.Capture, "old_failure")], []));
            var retry = session.RetryRecoveryAsync();
            Pump(context, retry, cancellation);
            Check(retry.Result.Confirmed, "旧捕获错误由当前完成状态重新核验，不永久复制失败标记");

            SetCaptureCompletion(capture, worker.Task);
            SetSessionRecovery(session, new([new(NetworkRecoveryStage.Capture, "old_failure")], []));
            retry = session.RetryRecoveryAsync();
            Pump(context, retry, cancellation);
            Check(!retry.Result.Confirmed &&
                retry.Result.Pending.Any(item => item.Stage == NetworkRecoveryStage.Capture && item.Code == "workers_running"),
                "捕获任务仍在运行时不能提前宣称恢复");

            worker.SetResult();
            SetSessionRecovery(session, new([new(NetworkRecoveryStage.SystemProxy, "unverified")], []));
            retry = session.RetryRecoveryAsync();
            Pump(context, retry, cancellation);
            Check(!retry.Result.Confirmed && retry.Result.Pending.Any(item => item.Stage == NetworkRecoveryStage.SystemProxy),
                "没有原租约核验句柄时不清除未确认的系统资源");
            var rollback = new CaptureRollbackException(capture, new IOException("startup"), new IOException("cleanup"));
            Check(ReferenceEquals(rollback.Capture, capture), "启动回滚保留原捕获对象用于恢复，不丢失资源归属");

            var retiring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SetCaptureCompletion(capture, retiring.Task);
            var stop = session.DisposeAsync().AsTask();
            try
            {
                Check(CaptureCancellation(capture).IsCancellationRequested && !stop.IsCompleted,
                    "停止请求返回前先取消捕获，后台清理不能留下继续向已停止核心提交连接的窗口");
            }
            finally { retiring.TrySetResult(); }
            Pump(context, stop, cancellation);
        }
        finally
        {
            worker.TrySetResult();
            SessionCapture(session) = null;
            CaptureCancellation(capture).Dispose();
            Pump(context, session.DisposeAsync().AsTask(), cancellation);
            Pump(context, accounts.DisposeAsync().AsTask(), cancellation);
        }
    }

    private static void VerifyRecoveryKeepsMessageLoopResponsive(LoopContext context, CancellationToken cancellation)
    {
        using var engine = new ProxyEngine(new ProxyEndpoints(18080, 0, new Dictionary<string, int>()));
        var accounts = new UniVpnCoordinator();
        var session = NewCapture(engine, accounts, []);
        string mutexName = @"Local\RoutingStudio.RecoveryTest." + Guid.NewGuid().ToString("N");
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset);
        using var lease = NewLease(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid() + ".missing"),
            mutexName, Guid.NewGuid(), stop, null, true);
        int holderTimedOut = 0;
        Exception holderFailure = null;
        var owner = new Thread(() =>
        {
            try
            {
                using var mutex = new Mutex(false, mutexName);
                mutex.WaitOne();
                try
                {
                    held.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(2)))
                        Interlocked.Exchange(ref holderTimedOut, 1);
                }
                finally { mutex.ReleaseMutex(); }
            }
            catch (Exception error) { holderFailure = error; held.Set(); }
        }) { IsBackground = true };
        owner.Start();
        try
        {
            held.Wait(cancellation);
            if (holderFailure != null) throw holderFailure;
            // 原租约没有登记任何系统资源；只用本用例的真实互斥锁制造恢复等待。
            Disposal(session) = Task.CompletedTask;
            SessionGuardian(session) = lease;
            SetSessionRecovery(session, new([new(NetworkRecoveryStage.Watchdog, "waiting")], []));
            var retry = session.RetryRecoveryAsync();
            Check(Volatile.Read(ref holderTimedOut) == 0 && !retry.IsCompleted,
                "恢复等待互斥锁时须立即返回，不能阻塞消息线程到锁等待结束");
            bool heartbeat = false;
            context.Post(_ => heartbeat = true, null);
            context.Queue.Take(cancellation)();
            Check(heartbeat && !retry.IsCompleted, "恢复期间消息线程仍可处理状态查询");
            release.Set();
            Pump(context, retry, cancellation);
            Check(retry.Result.Confirmed, "互斥锁释放后按原租约完成核验，不保留旧失败");
        }
        finally
        {
            release.Set();
            if (!owner.Join(3000)) throw new TimeoutException("测试互斥锁线程未结束。");
            SessionGuardian(session) = null;
            Pump(context, session.DisposeAsync().AsTask(), cancellation);
            Pump(context, accounts.DisposeAsync().AsTask(), cancellation);
        }
    }

    private static void VerifyRepeatedStartStop(LoopContext context, CancellationToken cancellation)
    {
        var (workspace, port) = CreateManualWorkspace();
        var elapsed = Stopwatch.StartNew();
        try
        {
            for (int round = 0; round < 12; round++)
            {
                Pump(context, workspace.Start(false), cancellation);
                Check(workspace.Running && workspace.CaptureMode == "manual", "连续启动使用真实 manual 回环入口");
                var clients = new List<TcpClient>();
                try
                {
                    for (int count = 0; count < 12; count++)
                    {
                        var client = new TcpClient();
                        clients.Add(client);
                        client.ConnectAsync(IPAddress.Loopback, port, cancellation).AsTask().GetAwaiter().GetResult();
                    }
                    Pump(context, workspace.StopRunning(), cancellation);
                    Check(!workspace.Running && workspace.CanStart && workspace.RecoveryIssue == null,
                        "带待握手连接停止后端口释放且允许立即重启");
                    Check(!workspace.Logs.Any(log => log.level == "warning" &&
                        log.message.Contains("listener_stopped", StringComparison.Ordinal)),
                        "用户正常停止产生的连接取消不误报为网络故障");
                    ProxyEngine.CheckPort(port);
                }
                finally { foreach (var client in clients) client.Dispose(); }
            }
            Console.WriteLine($"PASS 12 次连续 manual 启停，每次 12 条待握手回环连接，总耗时 {elapsed.ElapsedMilliseconds} ms");
        }
        finally { Pump(context, workspace.CloseAsync(), cancellation); }
    }

    private static async Task CompleteDisposalAsync(SystemCaptureSession capture, Task recovery)
    {
        try { await recovery.ConfigureAwait(false); }
        finally { await DisposeCoreAsync(capture).ConfigureAwait(false); }
    }

    private static (DesktopWorkspace Workspace, int Port) CreateManualWorkspace()
    {
        int port = ProxyEngine.AvailablePorts(1, new HashSet<int>())[0];
        string id = "desktop-lifecycle-" + Guid.NewGuid().ToString("N");
        // 固定手动模式、端口与指纹，工作区无需创建文件，也不执行上次系统代理恢复。
        var workspace = new DesktopWorkspace(Path.Combine(Path.GetTempPath(), id, "workspace.json"), id);
        var data = Data(Settings(workspace));
        data.CaptureMode = "manual";
        data.DefaultPort = port;
        data.ProfileFingerprint = id;
        SetProfile(workspace, Profile.ForUniVpn([]));
        return (workspace, port);
    }

    private static void ConnectLoopback(int port, CancellationToken cancellation)
    {
        using var client = new TcpClient();
        client.ConnectAsync(IPAddress.Loopback, port, cancellation).AsTask().GetAwaiter().GetResult();
    }

    private static void CheckLoopbackClosed(int port, CancellationToken cancellation)
    {
        try { ConnectLoopback(port, cancellation); }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused) { return; }
        throw new InvalidOperationException("关闭后仍能连接回环代理入口");
    }

    private static void Pump(LoopContext context, Task task, CancellationToken cancellation)
    {
        while (!task.IsCompleted)
            if (context.Queue.TryTake(out var work, 20, cancellation)) work();
        task.GetAwaiter().GetResult();
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition) throw new InvalidOperationException(scenario);
    }

    private sealed class LoopContext : SynchronizationContext, IDisposable
    {
        internal readonly BlockingCollection<Action> Queue = new();

        public override void Post(SendOrPostCallback callback, object state) => Queue.Add(() => callback(state));
        public void Dispose() => Queue.Dispose();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "settings")]
    private static extern ref WorkspaceSettings Settings(DesktopWorkspace workspace);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "data")]
    private static extern ref SettingsData Data(WorkspaceSettings settings);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Profile")]
    private static extern void SetProfile(DesktopWorkspace workspace, Profile profile);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "engine")]
    private static extern ref ProxyEngine Engine(DesktopWorkspace workspace);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "uniVpn")]
    private static extern ref UniVpnCoordinator Accounts(DesktopWorkspace workspace);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "operation")]
    private static extern ref CancellationTokenSource Operation(DesktopWorkspace workspace);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "monitorCancellation")]
    private static extern ref CancellationTokenSource MonitorCancellation(DesktopWorkspace workspace);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "recoveryFailure")]
    private static extern ref AggregateException RecoveryFailure(DesktopWorkspace workspace);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "capture")]
    private static extern ref SystemCaptureSession Capture(DesktopWorkspace workspace);
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern SystemCaptureSession NewCapture(ProxyEngine engine, UniVpnCoordinator accounts,
        UniVpnGateway[] gateways);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "PrepareUniVpnGate")]
    private static extern void PrepareUniVpnGate(SystemCaptureSession session);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "publication")]
    private static extern ref TaskCompletionSource Publication(SystemCaptureSession session);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "disposal")]
    private static extern ref Task Disposal(SystemCaptureSession capture);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DisposeCoreAsync")]
    private static extern Task DisposeCoreAsync(SystemCaptureSession capture);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RouteRawAsync")]
    private static extern Task<bool> RouteRawAsync(SystemCaptureSession capture, ReadOnlyMemory<byte> packet,
        ProxyRequest request, CancellationToken cancellation);
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern NativeTunCapture NewNativeCapture(NativeTunDevice device, ProxyEngine engine,
        Func<ReadOnlyMemory<byte>, ProxyRequest, CancellationToken, Task<bool>> raw,
        Func<NativeDivertPacket, bool> owned);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_Completion")]
    private static extern void SetCaptureCompletion(NativeTunCapture capture, Task completion);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_CleanupReport")]
    private static extern void SetCaptureCleanup(NativeTunCapture capture, NetworkRecoveryReport report);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "capture")]
    private static extern ref NativeTunCapture SessionCapture(SystemCaptureSession session);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "guardian")]
    private static extern ref SystemProxyLease SessionGuardian(SystemCaptureSession session);
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern SystemProxyLease NewLease(string journalPath, string mutexName, Guid id,
        EventWaitHandle stop, Process watchdog, bool preparationFailed);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "set_RecoveryReport")]
    private static extern void SetSessionRecovery(SystemCaptureSession session, NetworkRecoveryReport report);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "stopping")]
    private static extern ref CancellationTokenSource CaptureCancellation(NativeTunCapture capture);
}
