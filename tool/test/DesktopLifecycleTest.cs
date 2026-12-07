using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
            VerifyUniVpnImportPreservesTrust();
            VerifyStartupCancellation(context, deadline.Token);
            VerifyUnpublishedPacketCancellation(context, deadline.Token);
            VerifyStop(context, null, deadline.Token);
            VerifyStop(context, new TimeoutException("测试注入：等待代理恢复超时。"), deadline.Token);
            VerifyStop(context, new IOException("测试注入：恢复代理失败。"), deadline.Token);
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    });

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
            Check(stop.Result == (failure == null), "STOP 成功必须取决于恢复结果");
            CheckLoopbackClosed(port, cancellation);

            if (failure == null)
                Check(workspace.CanStart && workspace.RecoveryIssue == null, "普通 STOP 后可以重新启动");
            else
            {
                Check(workspace.RecoveryIssue != null && workspace.Warning && !workspace.CanStart &&
                    RecoveryFailure(workspace).Flatten().InnerExceptions.Contains(failure),
                    "恢复失败保持独立状态并保留原始异常，禁止再次启动");
                var issue = workspace.RecoveryIssue;
                workspace.Report("测试：普通状态更新。");
                Check(workspace.RecoveryIssue == issue && !workspace.CanStart, "普通状态更新不会清掉恢复失败");
            }

            var close = workspace.CloseAsync();
            Pump(context, close, cancellation);
            Check(close.Result == (failure == null), "EOF 收尾沿用已确认的恢复结果");
        }
        finally
        {
            recovery.TrySetResult();
            Pump(context, workspace.CloseAsync(), cancellation);
        }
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
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "disposal")]
    private static extern ref Task Disposal(SystemCaptureSession capture);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "DisposeCoreAsync")]
    private static extern Task DisposeCoreAsync(SystemCaptureSession capture);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "RouteRawAsync")]
    private static extern Task<bool> RouteRawAsync(SystemCaptureSession capture, ReadOnlyMemory<byte> packet,
        ProxyRequest request, CancellationToken cancellation);
}
