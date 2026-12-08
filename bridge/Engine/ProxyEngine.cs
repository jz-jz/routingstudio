using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace RoutingStudio;

internal sealed class ConnectionRecord
{
    internal readonly DateTime Time = DateTime.Now;
    internal readonly string Target;
    internal readonly string Outlet;
    internal readonly string Problem;
    internal readonly string MatchedRule;
    internal readonly string Network;
    internal readonly string Host;
    internal readonly int Port;
    internal readonly string Process;

    internal ConnectionRecord(string target, string outlet, string problem, string matchedRule, string network, ProxyRequest request = null)
    {
        Target = target; Outlet = outlet; Problem = problem; MatchedRule = matchedRule; Network = network;
        Host = request?.Host; Port = request?.Port ?? 0; Process = request?.Process;
    }
}

internal sealed class ProxyEngine : IDisposable
{
    private sealed class Runtime(NativeRoutingPlan plan, ProxyEndpoints endpoints)
    {
        internal readonly NativeRoutingPlan Plan = plan;
        internal readonly ProxyEndpoints Endpoints = endpoints;
        internal readonly Dictionary<int, string> Applications = endpoints.Applications
            .ToDictionary(entry => entry.Value, entry => entry.Key);
    }

    private sealed class Ingress(int port)
    {
        internal readonly int Port = port;
        internal NativeProxyListener Listener;
        internal Runtime Draining;
    }

    private sealed record ListenerIssue(string Message, Exception Cause);

    private sealed class RouteInfo(Guid id, string network = "tcp")
    {
        internal readonly Guid Id = id;
        internal readonly string Network = network;
        internal NativeRouteDecision Decision;
        internal bool Connected;
        internal bool FailureRecorded;
        internal readonly string StartedAt = DateTime.Now.ToString("HH:mm:ss");
    }

    private sealed class TransparentFlow(ProxyEngine owner, Runtime current, CancellationTokenSource linked) : IDisposable
    {
        private readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Runtime Current => current;
        internal CancellationToken Token => linked.Token;
        internal Task Completion => done.Task;

        public void Dispose()
        {
            linked.Dispose();
            lock (owner.lifecycle)
            {
                owner.transparent.Remove(done.Task);
                done.SetResult();
            }
        }
    }

    private readonly object lifecycle = new();
    private readonly Dictionary<int, Ingress> listeners = new();
    private readonly ConcurrentDictionary<ProxyRequest, RouteInfo> routes = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentDictionary<Guid, ActiveConnection> active = new();
    private readonly ConcurrentQueue<ConnectionRecord> events = new();
    private readonly ConcurrentQueue<RuntimeLog> logs = new();
    private readonly HashSet<Ingress> retired = new();
    private readonly HashSet<Task> transparent = new();
    private readonly CancellationTokenSource transparentStop = new();
    private readonly ProxyEndpoints initialEndpoints;
    private Runtime runtime;
    private bool disposed, stopped;
    private ListenerIssue listenerIssue;
    private Task stopping;
    private Func<NativeRouteDecision, ProxyRequest, CancellationToken, Task<Stream>> uniVpnConnect;
    private int eventCount, logCount;

    internal ProxyEndpoints Endpoints => Volatile.Read(ref runtime)?.Endpoints ?? initialEndpoints;
    internal bool EndpointsKnown => true;
    internal int ProcessId => Environment.ProcessId;
    internal bool AllowIpv6 => Volatile.Read(ref runtime)?.Plan.AllowIpv6 ?? false;
    internal bool HasExited => Volatile.Read(ref disposed) || Volatile.Read(ref stopped) || Failure != null;
    internal string Failure => Volatile.Read(ref listenerIssue)?.Message;
    internal Exception ListenerFault => Volatile.Read(ref listenerIssue)?.Cause;

    internal Func<NativeRouteDecision, ProxyRequest, CancellationToken, Task<Stream>> UniVpnConnect
    {
        get => Volatile.Read(ref uniVpnConnect);
        set => Volatile.Write(ref uniVpnConnect, value);
    }

    internal ProxyEngine(ProxyEndpoints endpoints,
        Func<NativeRouteDecision, ProxyRequest, CancellationToken, Task<Stream>> uniVpnConnect = null)
    {
        initialEndpoints = CopyEndpoints(endpoints);
        this.uniVpnConnect = uniVpnConnect;
    }

    internal static int[] AvailablePorts(int count, ISet<int> excluded)
    {
        var reservations = new List<TcpListener>();
        try
        {
            for (int attempt = 0; reservations.Count < count && attempt < count + 64; attempt++)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
                listener.Start();
                int port = ((IPEndPoint)listener.LocalEndpoint).Port;
                if (excluded.Contains(port)) listener.Stop();
                else reservations.Add(listener);
            }
            if (reservations.Count != count) throw new SocketException((int)SocketError.AddressAlreadyInUse);
            return reservations.Select(item => ((IPEndPoint)item.LocalEndpoint).Port).ToArray();
        }
        finally
        {
            foreach (var listener in reservations) listener.Stop();
        }
    }

    internal static void CheckPort(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try { listener.Start(); }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            throw new InvalidDataException("本机端口已占用或被系统保留，请修改入口端口。", error);
        }
        finally { listener.Stop(); }
    }

    internal async Task<bool> SubmitAsync(string configuration, bool validate, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        NativeRoutingPlan candidate = NativeRoutingPlan.Parse(configuration);
        candidate.ValidateEndpoints(initialEndpoints);
        if (validate) return true;
        await ApplyAsync(new Runtime(candidate, initialEndpoints), start: true, cancellation, default).ConfigureAwait(false);
        AddLog("info", "自研 HTTP/SOCKS5 入口已监听；本地监听状态不代表系统流量已接入。");
        return true;
    }

    internal async Task ReloadAsync(string configuration, ProxyEndpoints endpoints, CancellationToken cancellation,
        CancellationToken shutdown)
    {
        shutdown.ThrowIfCancellationRequested();
        cancellation.ThrowIfCancellationRequested();
        NativeRoutingPlan candidate = NativeRoutingPlan.Parse(configuration);
        ProxyEndpoints snapshot = CopyEndpoints(endpoints);
        candidate.ValidateEndpoints(snapshot);
        await ApplyAsync(new Runtime(candidate, snapshot), start: false, cancellation, shutdown)
            .ConfigureAwait(false);
        AddLog("info", "路由计划已热更新，已有连接保持原出口，新连接使用新规则。");
    }

    private async Task ApplyAsync(Runtime candidate, bool start, CancellationToken cancellation, CancellationToken shutdown)
    {
        var opened = new List<Ingress>();
        var activation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var desired = candidate.Applications.Keys.Append(candidate.Endpoints.DefaultPort).ToHashSet();
        try
        {
            lock (lifecycle)
            {
                ObjectDisposedException.ThrowIf(disposed || stopping != null, this);
                if (Failure != null || start != (runtime == null))
                    throw new InvalidOperationException("当前路由引擎状态不能应用入口。");
                try
                {
                    foreach (int port in desired.Where(port => !listeners.ContainsKey(port)))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        shutdown.ThrowIfCancellationRequested();
                        var ingress = new Ingress(port);
                        ingress.Listener = new NativeProxyListener(port, async (request, token) =>
                        {
                            // 新入口即使先收到握手，也要等所有端口和计划一起提交后才能出站。
                            await activation.Task.WaitAsync(token).ConfigureAwait(false);
                            return await Connect(ingress, request, token).ConfigureAwait(false);
                        }, entry => Observe(port, entry));
                        opened.Add(ingress);
                        ingress.Listener.Start();
                    }
                    cancellation.ThrowIfCancellationRequested();
                    shutdown.ThrowIfCancellationRequested();
                }
                catch
                {
                    foreach (var ingress in opened) ingress.Listener.StopAccepting();
                    throw;
                }

                foreach (int port in listeners.Keys.Where(port => !desired.Contains(port)).ToArray())
                {
                    var ingress = listeners[port];
                    ingress.Draining = runtime;
                    ingress.Listener.StopAccepting();
                    listeners.Remove(port);
                    retired.Add(ingress);
                    _ = RetireAfterDrainAsync(ingress);
                }
                foreach (var ingress in opened) listeners.Add(ingress.Port, ingress);
                Volatile.Write(ref runtime, candidate);
                activation.SetResult();
            }
        }
        catch
        {
            await Task.WhenAll(opened.Select(DisposeIngressAsync)).ConfigureAwait(false);
            throw;
        }
        foreach (var ingress in opened) _ = WatchIngressAsync(ingress);
    }

    private async Task WatchIngressAsync(Ingress ingress)
    {
        try { await ingress.Listener.Completion.ConfigureAwait(false); }
        catch (Exception error) { MarkIngressFailure(ingress.Port, "入口内部错误", error); }
    }

    private async Task RetireAfterDrainAsync(Ingress ingress)
    {
        try { await WatchIngressAsync(ingress).ConfigureAwait(false); }
        finally
        {
            try { await DisposeIngressAsync(ingress).ConfigureAwait(false); }
            finally { lock (lifecycle) retired.Remove(ingress); }
        }
    }

    private async Task DisposeIngressAsync(Ingress ingress)
    {
        try { await ingress.Listener.DisposeAsync().ConfigureAwait(false); }
        // Completion 已保留原始异常。此处恢复的是引擎停机：让其他入口也能完成清理，并向工作台报告故障。
        catch (Exception error) when (ingress.Listener.Completion.IsFaulted)
        {
            MarkIngressFailure(ingress.Port, "入口内部错误", error);
        }
    }

    private void MarkIngressFailure(int port, string problem, Exception error = null)
    {
        string message = $"本地入口 {port} 停止：{problem}";
        if (Interlocked.CompareExchange(ref listenerIssue, new ListenerIssue(message, error), null) == null)
            AddLog("error", message);
    }

    private static ProxyEndpoints CopyEndpoints(ProxyEndpoints endpoints)
    {
        if (endpoints.DefaultPort is < 1 or > 65535 ||
            endpoints.Applications.Values.Any(port => port is < 1 or > 65535 || port == endpoints.DefaultPort) ||
            endpoints.Applications.Values.Distinct().Count() != endpoints.Applications.Count)
            throw new InvalidDataException("本地入口端口无效或重复。");
        return new(endpoints.DefaultPort, endpoints.ProbePort,
            new Dictionary<string, int>(endpoints.Applications, StringComparer.OrdinalIgnoreCase));
    }

    private async Task<Stream> Connect(Ingress ingress, ProxyRequest request, CancellationToken cancellation)
    {
        Runtime current;
        // 已退役入口保留其最后生效的快照；其余入口只在这里为每条连接取一次当前计划。
        lock (lifecycle) current = ingress.Draining ?? runtime;
        return await ConnectTcpAsync(current, request, routes[request], cancellation).ConfigureAwait(false);
    }

    private static Task<NativeRouteDecision> SelectAsync(Runtime current, ProxyRequest request, bool udp,
        CancellationToken cancellation)
    {
        current.Applications.TryGetValue(request.EntryPort, out string mappedApplication);
        return current.Plan.SelectAsync(request, cancellation, mappedApplication, udp);
    }

    internal bool IsUniVpn(NativeRouteDecision decision) => NativeRoutingPlan.IsUniVpn(decision);

    internal Task<NativeRouteDecision> SelectPacketAsync(ProxyRequest request, bool udp, CancellationToken cancellation) =>
        TrackTransparentAsync(async (current, token) =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var decision = await SelectAsync(current, request, udp, deadline.Token).ConfigureAwait(false);
            return decision with { PacketSelection = new(current.Plan, request, udp) };
        }, cancellation);

    // 下游流由调用方持有；本方法结束时调用方应关闭它。非 NetworkStream 的双工流需支持写半关闭。
    internal Task RelayTcpAsync(Stream downstream, ProxyRequest request, CancellationToken cancellation,
        NativeRouteDecision selected = null, bool explicitProxy = false) => TrackTransparentAsync(async (current, token) =>
    {
        var plan = PlanForPacket(current, request, selected, udp: false);
        var info = new RouteInfo(Guid.NewGuid()) { Decision = selected };
        var target = request;
        try
        {
            var counter = new object();
            long uploaded = 0, downloaded = 0;
            void Count(int count, bool upload)
            {
                lock (counter)
                {
                    if (upload) uploaded += count;
                    else downloaded += count;
                    PublishActive(target, info, uploaded, downloaded);
                }
            }
            if (explicitProxy)
            {
                await NativeProxyListener.RelayProxyAsync(downstream, request, async (parsed, ct) =>
                {
                    target = parsed;
                    return await ConnectTcpAsync(current, parsed, info, ct, plan).ConfigureAwait(false);
                }, Count, token).ConfigureAwait(false);
            }
            else
            {
                Stream connected;
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    connected = await ConnectTcpAsync(current, request, info, deadline.Token, plan).ConfigureAwait(false);
                }
                await using var upstream = connected;
                await NativeProxyListener.RelayStreamAsync(downstream, upstream, Count, token).ConfigureAwait(false);
            }
            return true;
        }
        catch (Exception error) when (IsFlowFailure(error))
        {
            if (!info.FailureRecorded) Record(target, info.Decision, Describe(error), info.Network);
            throw;
        }
        finally { active.TryRemove(info.Id, out _); }
    }, cancellation);

    // 只收选定目标的首个 UDP 回包。回包可能为空；拒绝、超时和取消以异常区分。
    internal Task<byte[]> RelayUdpAsync(ProxyRequest request, ReadOnlyMemory<byte> datagram, CancellationToken cancellation,
        NativeRouteDecision selected = null) => TrackTransparentAsync(async (current, token) =>
    {
        var plan = PlanForPacket(current, request, selected, udp: true);
        var info = new RouteInfo(Guid.NewGuid(), "udp") { Decision = selected };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (datagram.Length > NativeUdpRelay.MaxDatagramSize)
                throw new InvalidDataException("UDP 请求超过支持的数据报大小。");
            using var socket = await ConnectDirectUdpAsync(current, plan, request, info, deadline.Token).ConfigureAwait(false);
            PublishActive(request, info, 0, 0);
            int sent = await socket.SendAsync(datagram, SocketFlags.None, deadline.Token).ConfigureAwait(false);
            if (sent != datagram.Length) throw new IOException("UDP 请求未完整发送。");
            PublishActive(request, info, sent, 0);
            byte[] reply = new byte[65535];
            int received = await socket.ReceiveAsync(reply.AsMemory(), SocketFlags.None, deadline.Token).ConfigureAwait(false);
            PublishActive(request, info, sent, received);
            Record(request, info.Decision, null, info.Network);
            return reply[..received];
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            var timeout = new TimeoutException("UDP 出口等待回包超时。", error);
            Record(request, info.Decision, timeout.Message, info.Network);
            throw timeout;
        }
        catch (Exception error) when (IsFlowFailure(error))
        {
            Record(request, info.Decision, Describe(error), info.Network);
            throw;
        }
        finally { active.TryRemove(info.Id, out _); }
    }, cancellation);

    // cancellation 管整个会话；仅建立阶段有超时，闲置回收由 NAT 调用方管理。
    internal async Task<NativeUdpRelay> OpenUdpRelayAsync(ProxyRequest request,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onReply, CancellationToken cancellation,
        NativeRouteDecision selected = null)
    {
        ArgumentNullException.ThrowIfNull(onReply);
        var flow = BeginTransparent(cancellation);
        var info = new RouteInfo(Guid.NewGuid(), "udp") { Decision = selected };
        Socket socket = null;
        bool transferred = false;
        try
        {
            var token = flow.Token;
            var plan = PlanForPacket(flow.Current, request, selected, udp: true);
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    socket = await ConnectDirectUdpAsync(flow.Current, plan, request, info, deadline.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException error) when (!token.IsCancellationRequested && deadline.IsCancellationRequested)
                {
                    throw new TimeoutException("UDP 出口建立超时。", error);
                }
            }

            var counter = new object();
            long uploaded = 0, downloaded = 0;
            Record(request, info.Decision, null, info.Network);
            PublishActive(request, info, 0, 0);
            var relay = new NativeUdpRelay(socket, onReply, (count, upload) =>
            {
                lock (counter)
                {
                    if (upload) uploaded += count;
                    else downloaded += count;
                    PublishActive(request, info, uploaded, downloaded);
                }
            }, problem =>
            {
                active.TryRemove(info.Id, out _);
                if (problem != null)
                    Record(request, info.Decision, problem is InvalidOperationException
                        ? "UDP 回包回调失败" : Describe(problem), info.Network);
                AddLog(problem == null ? "info" : "warning",
                    $"UDP {request.Host}:{request.Port} · 转发已结束 · 上行 {uploaded} / 下行 {downloaded} 字节");
            }, token);
            _ = relay.Completion.ContinueWith(static (finished, state) =>
            {
                // 会话已记录故障，Completion 仍保留原异常；停机等公开的 Completion 完成后再释放会话。
                _ = finished.Exception;
                ((TransparentFlow)state).Dispose();
            }, flow, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            transferred = true;
            return relay;
        }
        catch (Exception error) when (IsFlowFailure(error))
        {
            Record(request, info.Decision, Describe(error), info.Network);
            throw;
        }
        finally
        {
            if (!transferred)
            {
                active.TryRemove(info.Id, out _);
                socket?.Dispose();
                flow.Dispose();
            }
        }
    }

    private static NativeRoutingPlan PlanForPacket(Runtime current, ProxyRequest request, NativeRouteDecision selected, bool udp)
    {
        if (selected == null) return current.Plan;
        if (selected.PacketSelection is not { } snapshot || snapshot.Request != request || snapshot.Udp != udp)
            throw new ArgumentException("透明转发必须使用同一请求和传输协议的选路结果。", nameof(selected));
        return snapshot.Plan;
    }

    private static async Task<Socket> ConnectDirectUdpAsync(Runtime current, NativeRoutingPlan plan, ProxyRequest request,
        RouteInfo info, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        info.Decision ??= await SelectAsync(current, request, udp: true, cancellation).ConfigureAwait(false);
        if (!NativeRoutingPlan.IsDirect(info.Decision))
            throw new InvalidDataException(info.Decision.Outlet == "REJECT" || info.Decision.OutletType == "reject"
                ? "规则拒绝 UDP 请求。" : "所选代理出口不支持 UDP，已拒绝请求。");
        try { return await NativeEgress.ConnectUdpAsync(request.DialHost, request.Port, plan.AllowIpv6, cancellation).ConfigureAwait(false); }
        catch (ArgumentException error) { throw new InvalidDataException("UDP 出站目标或地址作用域无效。", error); }
    }

    private async Task<T> TrackTransparentAsync<T>(Func<Runtime, CancellationToken, Task<T>> run, CancellationToken cancellation)
    {
        using var flow = BeginTransparent(cancellation);
        return await run(flow.Current, flow.Token).ConfigureAwait(false);
    }

    private TransparentFlow BeginTransparent(CancellationToken cancellation)
    {
        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposed || stopping != null, this);
            var current = runtime ?? throw new InvalidOperationException("自研路由引擎尚未启动。");
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, transparentStop.Token);
            var flow = new TransparentFlow(this, current, linked);
            transparent.Add(flow.Completion);
            return flow;
        }
    }

    private async Task<Stream> ConnectTcpAsync(Runtime current, ProxyRequest request, RouteInfo info,
        CancellationToken cancellation, NativeRoutingPlan plan = null)
    {
        plan ??= current.Plan;
        Stream stream = null;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            info.Decision ??= await SelectAsync(current, request, udp: false, cancellation).ConfigureAwait(false);
            if (IsUniVpn(info.Decision))
            {
                var connect = UniVpnConnect ?? throw new InvalidDataException("UniVPN 出口需要启用 TUN。");
                stream = await connect(info.Decision, request, cancellation).ConfigureAwait(false);
            }
            else stream = await plan.ConnectAsync(info.Decision, request, cancellation).ConfigureAwait(false);
            if (stream == null || !stream.CanRead || !stream.CanWrite)
                throw new InvalidOperationException("TCP 出口必须返回可读写的流。");
            cancellation.ThrowIfCancellationRequested();
            info.Connected = true;
            Record(request, info.Decision, null, info.Network);
            PublishActive(request, info, 0, 0);
            var connected = stream;
            stream = null;
            return connected;
        }
        catch (Exception error) when (IsFlowFailure(error))
        {
            Record(request, info.Decision, Describe(error), info.Network);
            info.FailureRecorded = true;
            throw;
        }
        finally
        {
            if (stream != null) await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static bool IsFlowFailure(Exception error) => error is IOException or SocketException or AuthenticationException
        or InvalidDataException or OperationCanceledException or UnauthorizedAccessException or TimeoutException;

    private static string Describe(Exception error) => error switch
    {
        OperationCanceledException => "连接超时或已取消",
        TimeoutException => "出口连接超时",
        UniVpnIpv4TargetException known => known.Message,
        DirectIpv6UnavailableException known => known.Message,
        SocketException socket => socket.SocketErrorCode switch
        {
            SocketError.HostNotFound or SocketError.NoData => "目标域名解析失败",
            SocketError.ConnectionRefused => "目标拒绝连接",
            SocketError.NetworkUnreachable or SocketError.HostUnreachable => "网络不可达",
            SocketError.TimedOut => "出口连接超时",
            SocketError.AddressFamilyNotSupported => "所选出口不支持目标地址族 [socket_address_family_unsupported]",
            _ => "网络连接失败"
        },
        AuthenticationException => "TLS 身份校验失败",
        UnauthorizedAccessException => "规则拒绝连接",
        InvalidDataException invalid => invalid.Message,
        _ => NativeProxyListener.FailureCode(error) switch
        {
            "client_read_reset" => "来源应用重置连接 [client_read_reset]",
            "client_write_reset" => "来源应用已断开，无法回传数据 [client_write_reset]",
            "upstream_read_reset" or "upstream_write_reset" =>
                "上游重置连接 [" + NativeProxyListener.FailureCode(error) + "]",
            string code => "出口连接中断（" + code + "）"
        }
    };

    private void Record(ProxyRequest request, NativeRouteDecision decision, string problem, string network)
    {
        string target = (request.Host.Contains(':') ? "[" + request.Host + "]" : request.Host) + ":" + request.Port;
        string outlet = decision == null ? "未选定出口" : decision.Policy == decision.Outlet
            ? decision.Outlet : decision.Policy + "[" + decision.Outlet + "]";
        string rule = decision?.MatchedRule ?? "尚未完成规则匹配";
        events.Enqueue(new ConnectionRecord(target, outlet, problem, rule, network, request));
        if (Interlocked.Increment(ref eventCount) > 256 && events.TryDequeue(out _)) Interlocked.Decrement(ref eventCount);
        AddLog(problem == null ? "info" : "warning", network + " " + target + " → " + outlet + " · " +
            (problem ?? "已建立出口") + " · " + rule + " · 来源 " + (request.Process ?? "未识别"), request);
    }

    private void Observe(int port, ProxyStreamEvent entry)
    {
        if (entry.Request == null)
        {
            if (entry.Problem?.StartsWith("listener_accept_", StringComparison.Ordinal) == true)
                MarkIngressFailure(port, entry.Problem);
            else if (entry.Problem != null)
                AddLog("warning", "握手未建立：" + entry.Problem);
            return;
        }
        if (entry.Closed)
        {
            active.TryRemove(entry.Id, out _);
            routes.TryRemove(entry.Request, out _);
            if (entry.Problem != null) AddLog("warning", "连接已结束：" + entry.Problem, entry.Request);
            return;
        }
        if (!routes.TryGetValue(entry.Request, out RouteInfo info))
        {
            if (!routes.TryAdd(entry.Request, new RouteInfo(entry.Id)))
                throw new InvalidOperationException("同一连接重复登记。");
            if (entry.Problem != null)
                AddLog("warning", "无法确认来源进程：" + entry.Problem);
        }
        else if (info.Connected)
            PublishActive(entry.Request, info, entry.Uploaded, entry.Downloaded);
    }

    private void PublishActive(ProxyRequest request, RouteInfo info, long uploaded, long downloaded)
    {
        string target = (request.Host.Contains(':') ? "[" + request.Host + "]" : request.Host) + ":" + request.Port;
        string outlet = info.Decision.Policy == info.Decision.Outlet ? info.Decision.Outlet :
            info.Decision.Policy + "[" + info.Decision.Outlet + "]";
        active[info.Id] = new ActiveConnection(info.Id.ToString("N"), request.Process, info.Network, target, outlet,
            info.Decision.MatchedRule, uploaded, downloaded, info.StartedAt, request.Host, request.Port);
    }

    internal Task<ActiveConnection[]> ReadConnectionsAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult(active.Values.OrderByDescending(entry => entry.startedAt).Take(200).ToArray());
    }

    private void AddLog(string level, string message, ProxyRequest request = null)
    {
        logs.Enqueue(new RuntimeLog(DateTime.Now.ToString("HH:mm:ss"), level, "自研路由核心", message,
            request?.Host, request?.Port ?? 0, request?.Process));
        if (Interlocked.Increment(ref logCount) > 256 && logs.TryDequeue(out _)) Interlocked.Decrement(ref logCount);
    }

    internal bool TryReadLog(out RuntimeLog entry)
    {
        if (!logs.TryDequeue(out entry)) return false;
        Interlocked.Decrement(ref logCount); return true;
    }

    internal bool TryReadConnection(out ConnectionRecord entry)
    {
        if (!events.TryDequeue(out entry)) return false;
        Interlocked.Decrement(ref eventCount); return true;
    }

    internal Task StopProcessAsync()
    {
        lock (lifecycle) return stopping ??= StopListeners();
    }

    private async Task StopListeners()
    {
        // 入口快照在 StopProcessAsync/Dispose 持有 lifecycle 时取得；退役连接也要主动取消。
        Ingress[] closing = listeners.Values.Concat(retired).ToArray();
        Task[] flows = transparent.ToArray();
        listeners.Clear();
        foreach (var ingress in closing) ingress.Listener.StopAccepting();
        try
        {
            await Task.WhenAll(closing.Select(DisposeIngressAsync).Concat(flows).Append(transparentStop.CancelAsync()))
                .ConfigureAwait(false);
        }
        finally
        {
            transparentStop.Dispose();
            active.Clear();
            routes.Clear();
            Volatile.Write(ref stopped, true);
        }
        AddLog("info", "自研代理入口已停止。");
    }

    public void Dispose()
    {
        Task stop;
        lock (lifecycle)
        {
            if (disposed) return;
            disposed = true;
            stop = stopping ??= StopListeners();
        }
        stop.GetAwaiter().GetResult();
    }
}
