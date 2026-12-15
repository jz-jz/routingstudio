using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace RoutingStudio;

internal sealed record NativeTunCaptureStats(long ReadPackets, long NatOutboundPackets, long NatReplyPackets,
    long RawAcceptedPackets, long RawInjectedPackets, long DnsReplies, long DroppedPackets,
    IReadOnlyDictionary<NativeIpPacketStatus, long> DroppedByPacketStatus,
    IReadOnlyDictionary<NativeNatStatus, long> DroppedByNatStatus)
{
    public NativeTunTcpStats Tcp { get; init; }
    public long SendRingDrops { get; init; }
    public long DivertReadPackets { get; init; }
    public long DivertPassedPackets { get; init; }
    public long DivertBroadcastPassedPackets { get; init; }
    public long TunScopedDatagrams { get; init; }
    public long DivertInjectedPackets { get; init; }
    public long DivertDriverDrops { get; init; }
    public long DivertInjectionDrops { get; init; }
    public NativeDivertReceiveSnapshot DivertReceive { get; init; }
}

// NAT 载荷字节数是实际注入的报文长度，包含可能的 TCP 重传。
internal sealed record NativeTunTcpStats(long Accepted, long RelayStarted, long RelayCompleted,
    long NatOutboundPayloadBytes, long NatReplyPayloadBytes, long NatOutboundFin, long NatReplyFin, long QueueDrops);

internal sealed record NativeTunHealthResult(bool? Ipv4, bool? Ipv6)
{
    internal bool Healthy => (Ipv4 == true || Ipv6 == true) && Ipv4 != false && Ipv6 != false;
}

internal sealed partial class NativeTunCapture : IAsyncDisposable
{
    internal NetworkRecoveryReport CleanupReport { get; private set; }
    private const int MaxFlows = 8192;
    private const int MaxWorkersPerKind = 512;
    private const int MaxQueuedPacketsPerFlow = 16;
    private const int MaxQueuedPacketBytes = 16 * 1024 * 1024;
    private const int PrefixLimit = 8192;
    private const int ChallengeSize = 16;
    private const int DnsPort = 53;
    private const int SendRingFull = 111;
    private const int UnicastInterfaceOption = 31;
    private const uint TunInterfaceMetric = 5000;
    private static readonly TimeSpan UdpIdle = TimeSpan.FromSeconds(75);
    // Relay 返回时 Windows 仍可能重传尚未确认的数据和 FIN；收尾从这里起最多保留两分钟。
    private static readonly TimeSpan TcpCloseGrace = TimeSpan.FromMinutes(2);
    private static readonly IPAddress Probe4 = IPAddress.Parse("198.19.247.4");
    private static readonly IPAddress Probe6 = IPAddress.Parse("fd7a:52a7:8b32:7300::4");
    private static readonly IPAddress PhysicalProbe4 = IPAddress.Parse("198.51.100.84");
    private static readonly IPAddress PhysicalProbe6 = IPAddress.Parse("2001:db8::84");

    private readonly NativeTunDevice device;
    private readonly ProxyEngine engine;
    private readonly Func<ReadOnlyMemory<byte>, ProxyRequest, CancellationToken, Task<bool>> rawPacket;
    private readonly Func<NativeDivertPacket, bool> isOwnEgress;
    private Func<NativeNatFlow, bool> rawTcpAlive;
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationToken token;
    private readonly TaskCompletionSource fatal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<NativeNatFlow, FlowState> flows = new();
    // 回包按实际 NAT 映射认领入口，不能因元组复用而取到新流的入站接口。
    private readonly ConditionalWeakTable<NativeNatEntry, FlowState> natOwners = new();
    private readonly ConcurrentDictionary<NativeNatFlow, Probe> probes = new();
    private readonly ConcurrentDictionary<NativeIpPacketStatus, long> droppedByPacket = new();
    private readonly ConcurrentDictionary<NativeNatStatus, long> droppedByNat = new();
    private readonly Dictionary<IPAddress, DnsNames> dnsNames = new();
    private readonly object dnsGate = new();
    private readonly object workersGate = new();
    private readonly object flowGate = new();
    private readonly object logsGate = new();
    private readonly object stopGate = new();
    private readonly Queue<RuntimeLog> logs = new();
    private readonly HashSet<Task> workers = new();
    private readonly List<Socket> sockets = new(4);
    private readonly List<string> firewall = new(4);
    private NativeNatTable nat;
    private NativeDivertDevice divert;
    private Task cancelling;
    private int relayWorkers;
    private int queuedPacketBytes;
    private long readPackets, natOutbound, natReplies, rawAccepted, rawInjected, dnsReplies, dropped;
    private long tcpAccepted, tcpRelayStarted, tcpRelayCompleted, tcpOutboundBytes, tcpReplyBytes;
    private long tcpOutboundFin, tcpReplyFin, tcpQueueDrops, sendRingDrops;
    private long divertRead, divertPassed, divertInjected, divertInjectionDrops;
    private long divertBroadcastPassed, tunScopedDatagrams;
    private readonly ushort probePort = (ushort)RandomNumberGenerator.GetInt32(49152, 65536);

    private enum PathKind { Pending, Nat, Raw, Denied }

    private sealed class FlowState(uint sequence, bool bypassRaw, NativeDivertMetadata? ingress, Probe localProbe)
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal bool TraceEncrypted;
        internal ProxyRequest Request;
        internal readonly uint Sequence = sequence;
        internal readonly bool BypassRaw = bypassRaw;
        internal readonly NativeDivertMetadata? Ingress = ingress;
        internal readonly Probe LocalProbe = localProbe;
        internal readonly Queue<(byte[] Packet, NativeIpPacketInfo Info)> Packets = new();
        internal volatile PathKind Path;
        internal long Last = Stopwatch.GetTimestamp();
        internal volatile bool Active;
        internal volatile bool PacketWorkerRunning;
        internal volatile NativeNatEntry ClosingTcp;
        internal UdpFlow Udp;

        internal void CloseTcp(NativeNatTable table, NativeNatEntry entry)
        {
            table.Release(entry);
            ClosingTcp = entry;
            Active = false;
        }

        internal bool TcpTailExpired(NativeNatTable table) => ClosingTcp is { } entry && !table.IsRetained(entry);
    }

    private sealed class UdpFlow
    {
        internal readonly Channel<byte[]> Datagrams = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait
        });
    }

    private sealed class Probe(byte[] challenge, bool local, int physicalIndex)
    {
        internal readonly byte[] Challenge = challenge;
        internal readonly bool Local = local;
        internal volatile bool Captured;

        internal bool MatchesIngress(NativeDivertMetadata? ingress) =>
            physicalIndex == 0 ? ingress == null : ingress?.IfIdx == (uint)physicalIndex;
    }

    private sealed class DnsNames
    {
        internal readonly Dictionary<string, long> Names = new(StringComparer.OrdinalIgnoreCase);
        internal long AmbiguousUntil;
    }

    private NativeTunCapture(NativeTunDevice device, ProxyEngine engine,
        Func<ReadOnlyMemory<byte>, ProxyRequest, CancellationToken, Task<bool>> rawPacket,
        Func<NativeDivertPacket, bool> isOwnEgress)
    {
        this.device = device;
        this.engine = engine;
        this.rawPacket = rawPacket;
        this.isOwnEgress = isOwnEgress;
        token = stopping.Token;
    }

    internal IPAddress Address4 => device.Address4;
    internal IPAddress Address6 => device.Address6;
    internal IPAddress VirtualDns4 => device.VirtualDns4;
    internal IPAddress FakePeer4 => device.FakePeer4;
    internal IPAddress FakePeer6 => device.FakePeer6;
    internal int InterfaceIndex => device.InterfaceIndex;
    internal Task Completion { get; private set; }

    internal static async Task<NativeTunCapture> StartAsync(string dllPath, ProxyEngine engine,
        Func<ReadOnlyMemory<byte>, ProxyRequest, CancellationToken, Task<bool>> rawPacket,
        CancellationToken startupCancellation, SystemProxyLease guardian = null,
        Func<int, CancellationToken, Task<NativeDivertDevice>> openDivert = null,
        Func<NativeDivertPacket, bool> isOwnEgress = null,
        Func<NativeNatFlow, bool> rawTcpAlive = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(rawPacket);
        if ((openDivert == null) != (isOwnEgress == null))
            throw new ArgumentException("物理流量捕获必须同时提供 WinDivert 工厂和出站套接字豁免。");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("透明 TUN 捕获仅支持 Windows。");
        var device = await NativeTunDevice.StartAsync(dllPath, startupCancellation, guardian).ConfigureAwait(false);
        NativeTunCapture capture = null;
        try
        {
            capture = new NativeTunCapture(device, engine, rawPacket, isOwnEgress) { rawTcpAlive = rawTcpAlive };
            capture.ConfigureOwnedInterface();
            var v4 = capture.OpenFamily(device.Address4, device.FakePeer4, startupCancellation, guardian);
            var v6 = capture.OpenFamily(device.Address6, device.FakePeer6, startupCancellation, guardian);
            capture.nat = new NativeNatTable(v4, v6, 1024, 65535, UdpIdle, TimeSpan.FromSeconds(8),
                tcpCloseGrace: TcpCloseGrace);
            startupCancellation.ThrowIfCancellationRequested();
            if (openDivert != null)
            {
                capture.divert = await openDivert(device.InterfaceIndex, startupCancellation).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("WinDivert 工厂没有返回捕获设备。");
                startupCancellation.ThrowIfCancellationRequested();
            }
            capture.Log("info", "虚拟 DNS 默认使用物理出口；其他 53 端口流量先判断 UniVPN 接管，未接管的 DNS 不走常规代理出口。");
            capture.Completion = Task.Run(capture.RunAsync);
            return capture;
        }
        catch (Exception failure)
        {
            // 工厂尚未返回时也可能已持有过滤器；保留设备以报告和重试真实关闭失败。
            if (failure is NativeDivertStartupException divertFailure)
                capture.divert = divertFailure.Device;
            else if (failure is CaptureStartupException { InnerException: NativeDivertStartupException startup })
                capture.divert = startup.Device;
            try
            {
                if (capture == null) await device.DisposeAsync().ConfigureAwait(false);
                else await capture.CleanupAsync().ConfigureAwait(false);
            }
            catch (Exception cleanup)
            {
                throw new CaptureRollbackException(capture, failure, cleanup);
            }
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private NativeNatBinding OpenFamily(IPAddress local, IPAddress peer, CancellationToken startup,
        SystemProxyLease guardian)
    {
        startup.ThrowIfCancellationRequested();
        Socket tcp = OpenListener(local, ProtocolType.Tcp);
        Socket udp = OpenListener(local, ProtocolType.Udp);
        var tcpPort = (ushort)((IPEndPoint)tcp.LocalEndPoint).Port;
        var udpPort = (ushort)((IPEndPoint)udp.LocalEndPoint).Port;
        AddFirewall(local, peer, tcpPort, ProtocolType.Tcp, guardian);
        startup.ThrowIfCancellationRequested();
        AddFirewall(local, peer, udpPort, ProtocolType.Udp, guardian);
        return new NativeNatBinding(local, peer, tcpPort, udpPort);
    }

    private Socket OpenListener(IPAddress local, ProtocolType protocol)
    {
        var socket = new Socket(local.AddressFamily,
            protocol == ProtocolType.Tcp ? SocketType.Stream : SocketType.Dgram, protocol);
        sockets.Add(socket);
        socket.ExclusiveAddressUse = true;
        socket.Bind(new IPEndPoint(local, 0));
        if (protocol == ProtocolType.Tcp) socket.Listen(128);
        return socket;
    }

    private async Task RunAsync()
    {
        var loops = sockets.Select(socket => Task.Run(() => socket.ProtocolType == ProtocolType.Tcp
            ? ListenTcpAsync(socket) : ListenUdpAsync(socket))).Append(Task.Run(ReadPacketsAsync))
            .Append(Task.Run(PruneAsync)).ToList();
        if (divert != null) loops.Add(Task.Run(ReadDivertPacketsAsync));
        Exception error = null;
        try
        {
            Task ended = await Task.WhenAny(loops.Append(fatal.Task)).ConfigureAwait(false);
            await ended.ConfigureAwait(false);
            if (!token.IsCancellationRequested) throw new IOException("透明 TUN 捕获循环意外结束。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception failure)
        {
            Log("error", "透明捕获循环异常，正在回收 TUN 资源。");
            error = failure;
        }
        finally
        {
            try { await RequestStopAsync().ConfigureAwait(false); }
            catch (Exception failure) { error ??= failure; }
            try { await Task.WhenAll(loops).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception failure) { error ??= failure; }

            Task[] pending;
            lock (workersGate) pending = workers.ToArray();
            try { await Task.WhenAll(pending).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception failure) { error ??= failure; }
            if (fatal.Task.IsFaulted) error ??= fatal.Task.Exception.InnerException;
            try { await CleanupAsync().ConfigureAwait(false); }
            catch (Exception cleanup)
            {
                error = error == null ? cleanup : new AggregateException("TUN 运行及清理失败。", error, cleanup);
            }
        }
        if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    private async Task CleanupAsync()
    {
        var errors = new List<Exception>();
        var pending = new List<NetworkRecoveryDiagnostic>();
        if (divert != null)
        {
            try { await divert.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error)
            {
                errors.Add(error);
                if (!divert.RecoveryConfirmed)
                    pending.Add(NetworkRecoveryDiagnostic.FromException(NetworkRecoveryStage.WinDivert, error));
            }
        }
        foreach (Socket socket in sockets) socket.Dispose();
        for (int i = firewall.Count - 1; i >= 0; i--)
        {
            try { RemoveFirewall(firewall[i]); }
            catch (Exception error)
            {
                errors.Add(error);
                pending.Add(NetworkRecoveryDiagnostic.FromException(NetworkRecoveryStage.Firewall, error));
            }
        }
        try { await device.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error)
        {
            errors.Add(error);
            pending.Add(NetworkRecoveryDiagnostic.FromException(NetworkRecoveryStage.TunAdapter, error));
        }
        finally { stopping.Dispose(); }
        CleanupReport = new(pending, []);
        if (errors.Count != 0) throw new AggregateException("透明 TUN 资源清理失败。", errors);
    }

    private Task RequestStopAsync()
    {
        lock (stopGate) return cancelling ??= stopping.CancelAsync();
    }

    public ValueTask DisposeAsync()
    {
        _ = RequestStopAsync();
        return new ValueTask(Completion);
    }

    private bool TryRunWorker(Func<Task> run, bool packetWorker = false)
    {
        lock (workersGate)
        {
            // 长连接占满名额时，已接入流仍需调度 ACK、数据和收尾报文。
            int running = packetWorker ? workers.Count - relayWorkers : relayWorkers;
            if (running >= MaxWorkersPerKind || token.IsCancellationRequested) return false;
            Task task = Task.Run(run);
            workers.Add(task);
            if (!packetWorker) relayWorkers++;
            _ = task.ContinueWith(completed =>
            {
                if (completed.IsFaulted)
                {
                    var error = completed.Exception.InnerException;
                    fatal.TrySetException(error);
                }
                lock (workersGate)
                {
                    workers.Remove(completed);
                    if (!packetWorker) relayWorkers--;
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return true;
        }
    }

    internal NativeTunCaptureStats GetStats() => new(
        Interlocked.Read(ref readPackets), Interlocked.Read(ref natOutbound), Interlocked.Read(ref natReplies),
        Interlocked.Read(ref rawAccepted), Interlocked.Read(ref rawInjected), Interlocked.Read(ref dnsReplies),
        Interlocked.Read(ref dropped), droppedByPacket.ToDictionary(), droppedByNat.ToDictionary())
    {
        Tcp = new(Interlocked.Read(ref tcpAccepted), Interlocked.Read(ref tcpRelayStarted),
            Interlocked.Read(ref tcpRelayCompleted), Interlocked.Read(ref tcpOutboundBytes),
            Interlocked.Read(ref tcpReplyBytes), Interlocked.Read(ref tcpOutboundFin), Interlocked.Read(ref tcpReplyFin),
            Interlocked.Read(ref tcpQueueDrops)),
        SendRingDrops = Interlocked.Read(ref sendRingDrops),
        DivertReadPackets = Interlocked.Read(ref divertRead),
        DivertPassedPackets = Interlocked.Read(ref divertPassed),
        DivertBroadcastPassedPackets = Interlocked.Read(ref divertBroadcastPassed),
        TunScopedDatagrams = Interlocked.Read(ref tunScopedDatagrams),
        DivertInjectedPackets = Interlocked.Read(ref divertInjected),
        DivertDriverDrops = divert?.DroppedPackets ?? 0,
        DivertInjectionDrops = Interlocked.Read(ref divertInjectionDrops),
        DivertReceive = divert?.Snapshot
    };

    internal bool TryReadLog(out RuntimeLog entry)
    {
        lock (logsGate) return logs.TryDequeue(out entry);
    }

    private void Log(string level, string message, ProxyRequest request = null)
    {
        lock (logsGate)
        {
            if (logs.Count == 200) logs.Dequeue();
            logs.Enqueue(new RuntimeLog(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                level, "透明接入", message, request?.Host, request?.Port ?? 0, request?.Process,
                request?.OriginalAddress?.ToString()));
        }
    }

    private void FlowFailure(string path, NativeNatFlow flow, Exception error)
    {
        Drop();
        // UniVPN 出口状态已由核心按实际出口记录；接入层只统计丢弃。
        if (error is UniVpnOutletUnavailableException) return;
        string problem = error switch
        {
            UniVpnIpv4TargetException known => known.Message,
            InvalidDataException known when known.Message.Contains("不支持 UDP", StringComparison.Ordinal)
                => "所选出口不支持 UDP",
            InvalidDataException known when known.Message.StartsWith("规则拒绝", StringComparison.Ordinal)
                => "路由规则拒绝",
            UnauthorizedAccessException => "访问被拒绝",
            TimeoutException or OperationCanceledException => "超时",
            SocketException socket when socket.SocketErrorCode is SocketError.HostUnreachable or SocketError.NetworkUnreachable
                => "目标不可达",
            SocketException socket when socket.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset
                => "目标拒绝或重置连接",
            SocketException => "套接字传输失败",
            System.Security.Authentication.AuthenticationException => "TLS 认证失败",
            InvalidDataException or ArgumentException => "数据、目标或出口配置无效",
            _ => "传输失败"
        };
        flows.TryGetValue(flow, out var state);
        string details = IsDns(flow) && NativeEgress.GetDnsAttempt(error) is { } attempt
            ? $"（上游 {attempt.Server}，{attempt.Transport}，尝试耗时 {attempt.ElapsedMilliseconds} ms）" : "";
        Log("warning", $"{path} {new IPEndPoint(flow.DestinationAddress, flow.DestinationPort)}：{problem}{details}。", state?.Request);
    }

    private void Drop(NativeIpPacketStatus status = NativeIpPacketStatus.Success)
    {
        Interlocked.Increment(ref dropped);
        if (status != NativeIpPacketStatus.Success) droppedByPacket.AddOrUpdate(status, 1, (_, count) => count + 1);
    }

    private void Drop(NativeNatResult result)
    {
        droppedByNat.AddOrUpdate(result.Status, 1, (_, count) => count + 1);
        Drop(result.PacketStatus);
    }

    private async Task<bool> WriteAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellation)
    {
        try
        {
            await device.WritePacketAsync(packet, cancellation).ConfigureAwait(false);
            return true;
        }
        catch (Win32Exception error) when (error.NativeErrorCode == SendRingFull)
        {
            Interlocked.Increment(ref sendRingDrops);
            Drop();
            return false;
        }
    }

    private static void CountTcpInjection(NativeIpPacketInfo info, ref long bytes, ref long fin)
    {
        if (info.Protocol != ProtocolType.Tcp) return;
        if (info.PayloadLength != 0) Interlocked.Add(ref bytes, info.PayloadLength);
        if ((info.TcpFlags & NativeTcpFlags.Fin) != 0) Interlocked.Increment(ref fin);
    }

    private async Task<bool> WriteReplyAsync(ReadOnlyMemory<byte> packet, FlowState flow,
        CancellationToken cancellation)
    {
        if (flow.Ingress is not { } ingress)
        {
            bool written = await WriteAsync(packet, cancellation).ConfigureAwait(false);
            if (written) RecordPacket(flow, packet, "inbound");
            return written;
        }
        try { await divert.InjectInboundAsync(packet, ingress, cancellation).ConfigureAwait(false); }
        catch (NativeDivertPacketException)
        {
            CountDivertInjectionDrop();
            return false;
        }
        Interlocked.Increment(ref divertInjected);
        RecordPacket(flow, packet, "inbound");
        return true;
    }

    private static void RecordPacket(FlowState flow, ReadOnlyMemory<byte> packet, string direction)
    {
        if (flow.BypassRaw || !ConnectionTraceStore.Shared.IsRecording(flow.Id)) return;
        if (NativeIpPacket.Read(packet.Span, out var info) != NativeIpPacketStatus.Success) return;
        if (flow.Request?.Port is 443 or 853) flow.TraceEncrypted = true;
        var content = ConnectionTraceStream.Detect(
            packet.Span[(info.IpHeaderLength + info.TransportHeaderLength)..], ref flow.TraceEncrypted);
        ConnectionTraceStore.Shared.Record(flow.Id, packet, "packet", direction, content, info);
    }

    private void CountDivertInjectionDrop()
    {
        Interlocked.Increment(ref divertInjectionDrops);
        Drop();
    }

    internal async Task InjectAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellation)
    {
        token.ThrowIfCancellationRequested();
        var status = NativeIpPacket.Read(packet.Span, out var info);
        if (status != NativeIpPacketStatus.Success) { Drop(status); return; }
        var reverse = new NativeNatFlow(info.Protocol, info.DestinationAddress, info.DestinationPort,
            info.SourceAddress, info.SourcePort);
        if (!flows.TryGetValue(reverse, out var flow) || flow.Path is not (PathKind.Raw or PathKind.Pending))
        {
            Drop();
            return;
        }
        Interlocked.Exchange(ref flow.Last, Stopwatch.GetTimestamp());
        if (flow.Ingress != null && info.IpVersion == 4 && info.Protocol == ProtocolType.Udp &&
            BinaryPrimitives.ReadUInt16BigEndian(packet.Span[(info.IpHeaderLength + 6)..]) == 0)
        {
            // IPv4 UDP 可缺省校验和；WinDivert 入站注入要求实算值。
            var normalized = packet.ToArray();
            status = NativeIpPacket.NormalizeCapturedChecksums(normalized, true, true, false);
            if (status != NativeIpPacketStatus.Success) { Drop(status); return; }
            packet = normalized;
        }
        if (await WriteReplyAsync(packet, flow, cancellation).ConfigureAwait(false))
        {
            Interlocked.Increment(ref rawInjected);
            engine.ObserveRawPacket(flow.Request, null, info.PayloadLength, inbound: true);
        }
    }

    private static NativeNatFlow Tuple(NativeIpPacketInfo info) =>
        new(info.Protocol, info.SourceAddress, info.SourcePort, info.DestinationAddress, info.DestinationPort);

    private async Task ReadPacketsAsync()
    {
        while (!token.IsCancellationRequested)
        {
            byte[] packet = await device.ReadPacketAsync(token).ConfigureAwait(false);
            Interlocked.Increment(ref readPackets);
            var status = NativeIpPacket.Read(packet, out var info);
            if (status != NativeIpPacketStatus.Success) { Drop(status); continue; }
            var incoming = nat.TranslateInbound(packet);
            if (incoming.Status == NativeNatStatus.Success)
            {
                if (!natOwners.TryGetValue(incoming.Entry, out var owner)) { Drop(); continue; }
                if (await WriteReplyAsync(packet, owner, token).ConfigureAwait(false))
                {
                    Interlocked.Increment(ref natReplies);
                    CountTcpInjection(info, ref tcpReplyBytes, ref tcpReplyFin);
                }
                continue;
            }
            if (incoming.Status != NativeNatStatus.NotListenerReply) { Drop(incoming); continue; }
            if (IsTunScopedDatagram(info, (uint)InterfaceIndex))
            {
                // 已选到虚拟接口的组播和广播属于该链路；物理接口上的发现报文另由 Windows 原生收发。
                Interlocked.Increment(ref tunScopedDatagrams);
                continue;
            }
            AdmitOutbound(packet, info, null);
        }
    }

    private async Task ReadDivertPacketsAsync()
    {
        while (!token.IsCancellationRequested)
        {
            var received = await divert.ReadPacketAsync(token).ConfigureAwait(false);
            Interlocked.Increment(ref divertRead);
            var ingress = received.Metadata;
            if (ingress.IfIdx == 0 || ingress.IfIdx > int.MaxValue || ingress.IfIdx == device.InterfaceIndex)
            { Drop(); continue; }
            try
            {
                if (isOwnEgress(received))
                {
                    await divert.ReinjectOriginalAsync(received, token).ConfigureAwait(false);
                    Interlocked.Increment(ref divertPassed);
                    continue;
                }
                if (divert.TryReinjectDirectedBroadcast(received, token))
                {
                    Interlocked.Increment(ref divertBroadcastPassed);
                    continue;
                }
            }
            catch (NativeDivertPacketException)
            {
                CountDivertInjectionDrop();
                continue;
            }
            // 设备侧已按捕获标志补齐缺失校验和，并用现有解析器严格核验。
            if (received.Bytes.Length > ushort.MaxValue) { Drop(NativeIpPacketStatus.InvalidPacket); continue; }
            AdmitOutbound(received.Bytes.ToArray(), received.Info, ingress);
        }
    }

    private static bool IsTunScopedDatagram(NativeIpPacketInfo info, uint interfaceIndex) =>
        LocalTrafficPolicy.IsMulticastOrLimitedBroadcast(info.DestinationAddress) ||
        info.Protocol == ProtocolType.Udp && NativeEgress.IsDirectedBroadcast(interfaceIndex, info.DestinationAddress);

    private void AdmitOutbound(byte[] packet, NativeIpPacketInfo info, NativeDivertMetadata? ingress)
    {
        var key = Tuple(info);
        probes.TryGetValue(key, out var probe);
        Probe localProbe = probe is { Local: true } && probe.MatchesIngress(ingress) ? probe : null;
        // TCP 即使发往虚拟 DNS，也要先让回调识别已绑到 UniVPN 会话的内部 socket。
        bool virtualDnsUdp = key.Protocol == ProtocolType.Udp && IsDns(key) &&
            key.DestinationAddress.Equals(VirtualDns4);
        bool syn = info.Protocol == ProtocolType.Tcp &&
            (info.TcpFlags & (NativeTcpFlags.Syn | NativeTcpFlags.Ack | NativeTcpFlags.Rst | NativeTcpFlags.Fin))
                == NativeTcpFlags.Syn;
        lock (flowGate)
        {
            flows.TryGetValue(key, out var state);
            if (syn && state is { PacketWorkerRunning: false } && state.TcpTailExpired(nat))
            {
                flows.TryRemove(new KeyValuePair<NativeNatFlow, FlowState>(key, state));
                state = null;
            }
            // 挑战完成后仅允许已接入的 TCP 流继续收尾，不能创建新的探针流。
            if (localProbe == null && IsProbeAddress(info.DestinationAddress) &&
                (state?.LocalProbe == null || syn || key.Protocol != ProtocolType.Tcp))
            { Drop(); return; }
            if (state == null)
            {
                if (info.Protocol == ProtocolType.Tcp && !syn || flows.Count >= MaxFlows) { Drop(); return; }
                state = new FlowState(info.TcpSequenceNumber, localProbe != null || virtualDnsUdp, ingress,
                    localProbe);
                if (!flows.TryAdd(key, state)) throw new InvalidOperationException("透明接入流登记重复。");
            }
            else
            {
                // 同一元组只固定一个入口。TUN 与物理包不能重复驱动 NAT 或改写返程接口。
                if (state.Ingress?.IfIdx != ingress?.IfIdx ||
                    state.Ingress?.SubIfIdx != ingress?.SubIfIdx ||
                    syn && info.TcpSequenceNumber != state.Sequence)
                { Drop(); return; }
                Interlocked.Exchange(ref state.Last, Stopwatch.GetTimestamp());
            }
            if (probe != null && (!probe.Local || localProbe != null && ReferenceEquals(localProbe, state.LocalProbe)))
                probe.Captured = true;
            EnqueuePacket(key, state, packet, info);
        }
    }

    private void EnqueuePacket(NativeNatFlow key, FlowState state, byte[] packet, NativeIpPacketInfo info)
    {
        // 每条流同一时刻只有一个消费者。选路、DNS 或 UniVPN TLS 背压只会影响这一条流。
        lock (state.Packets)
        {
            if (state.Path == PathKind.Denied) { Drop(); return; }
            if (state.Packets.Count >= MaxQueuedPacketsPerFlow ||
                Volatile.Read(ref queuedPacketBytes) + packet.Length > MaxQueuedPacketBytes)
            {
                if (key.Protocol == ProtocolType.Tcp) Interlocked.Increment(ref tcpQueueDrops);
                Drop();
                return;
            }
            Interlocked.Add(ref queuedPacketBytes, packet.Length);
            state.Packets.Enqueue((packet, info));
            if (state.PacketWorkerRunning) return;
            state.PacketWorkerRunning = true;
            if (TryRunWorker(() => DrainPacketsAsync(key, state), packetWorker: true)) return;
            state.PacketWorkerRunning = false;
            Interlocked.Add(ref dropped, state.Packets.Count);
            if (key.Protocol == ProtocolType.Tcp) Interlocked.Add(ref tcpQueueDrops, state.Packets.Count);
            foreach (var item in state.Packets) Interlocked.Add(ref queuedPacketBytes, -item.Packet.Length);
            state.Packets.Clear();
            if (state.Path == PathKind.Pending) flows.TryRemove(new KeyValuePair<NativeNatFlow, FlowState>(key, state));
        }
    }

    private async Task DrainPacketsAsync(NativeNatFlow key, FlowState state)
    {
        while (!token.IsCancellationRequested)
        {
            (byte[] Packet, NativeIpPacketInfo Info) item;
            lock (state.Packets)
            {
                if (!state.Packets.TryDequeue(out item))
                {
                    state.PacketWorkerRunning = false;
                    return;
                }
                Interlocked.Add(ref queuedPacketBytes, -item.Packet.Length);
            }
            if (state.Path == PathKind.Pending)
            {
                string[] ancestors = [];
                string process = state.BypassRaw ? null : FindProcess(key, out ancestors);
                string host = state.BypassRaw || IsDns(key) ? null : DomainFor(key.DestinationAddress);
                state.Request = new ProxyRequest(host ?? key.DestinationAddress.ToString(),
                    key.DestinationPort, process, 0, key.DestinationAddress)
                    { ProcessAncestors = ancestors, AllowProxyDomainResolution = host != null,
                        FlowId = state.Id, HasRawPackets = true };
                if (state.BypassRaw) state.Path = PathKind.Nat;
                else
                {
                    try
                    {
                        if (await rawPacket(item.Packet, state.Request, token).ConfigureAwait(false))
                        {
                            state.Path = PathKind.Raw;
                            Interlocked.Increment(ref rawAccepted);
                            RecordPacket(state, item.Packet, "outbound");
                            continue;
                        }
                        state.Path = PathKind.Nat;
                    }
                    catch (Exception error) when (IsFlowFailure(error) ||
                        error is OperationCanceledException && !token.IsCancellationRequested)
                    {
                        state.Path = PathKind.Denied;
                        FlowFailure("原始流量出口", key, error);
                        continue;
                    }
                }
            }
            else if (state.Path == PathKind.Raw)
            {
                try
                {
                    if (await rawPacket(item.Packet, state.Request, token).ConfigureAwait(false))
                    {
                        Interlocked.Increment(ref rawAccepted);
                        RecordPacket(state, item.Packet, "outbound");
                    }
                    else
                    {
                        state.Path = PathKind.Denied;
                        Drop();
                        Log("warning", $"原始流量出口 {new IPEndPoint(key.DestinationAddress, key.DestinationPort)}：原会话不再接收流量，未改走其他出口。");
                    }
                }
                catch (Exception error) when (IsFlowFailure(error) ||
                    error is OperationCanceledException && !token.IsCancellationRequested)
                { FlowFailure("原始流量出口", key, error); }
                if ((item.Info.TcpFlags & NativeTcpFlags.Rst) != 0)
                {
                    state.Path = PathKind.Denied;
                    if (flows.TryRemove(new KeyValuePair<NativeNatFlow, FlowState>(key, state)))
                        engine.EndRawFlow(state.Id);
                }
                continue;
            }

            if (state.Path != PathKind.Nat) { Drop(); continue; }
            if (key.Protocol == ProtocolType.Udp && IsDns(key))
            {
                await DnsDatagramAsync(item.Packet, item.Info, state).ConfigureAwait(false);
                continue;
            }
            if (!state.BypassRaw && key.Protocol == ProtocolType.Tcp && IsOwnAddress(key.DestinationAddress))
            { Drop(); continue; }
            byte[] tracePacket = ConnectionTraceStore.Shared.IsRecording(state.Id) ? item.Packet.ToArray() : null;
            var outbound = nat.TranslateOutbound(item.Packet, state.Request.Process, state.ClosingTcp);
            if (outbound.Status != NativeNatStatus.Success) { Drop(outbound); continue; }
            if (!ReferenceEquals(natOwners.GetOrAdd(outbound.Entry, state), state))
            { Drop(); continue; }
            if (await WriteAsync(item.Packet, token).ConfigureAwait(false))
            {
                Interlocked.Increment(ref natOutbound);
                CountTcpInjection(item.Info, ref tcpOutboundBytes, ref tcpOutboundFin);
                if (tracePacket != null) RecordPacket(state, tracePacket, "outbound");
            }
        }
    }

    private bool IsOwnAddress(IPAddress address) => address.Equals(Address4) || address.Equals(Address6);
    private static bool IsProbeAddress(IPAddress address) => address.Equals(Probe4) || address.Equals(Probe6) ||
        address.Equals(PhysicalProbe4) || address.Equals(PhysicalProbe6);
    private static bool IsDns(NativeNatFlow flow) => flow.DestinationPort == DnsPort;

    private bool TryGetCurrentNatOwner(NativeNatEntry entry, out FlowState owner) =>
        natOwners.TryGetValue(entry, out owner) && flows.TryGetValue(entry.OriginalFlow, out var current) &&
        ReferenceEquals(owner, current);

    private async Task ListenTcpAsync(Socket listener)
    {
        while (!token.IsCancellationRequested)
        {
            var client = await listener.AcceptAsync(token).ConfigureAwait(false);
            if (!TryRunWorker(() => HandleTcpAsync(client))) { client.Dispose(); Drop(); }
        }
    }

    private async Task HandleTcpAsync(Socket client)
    {
        using (client)
        {
            if (!nat.TryGetByPeer((IPEndPoint)client.RemoteEndPoint, ProtocolType.Tcp, out var entry) ||
                !TryGetCurrentNatOwner(entry, out var state) || !nat.MarkActive(entry))
            { Drop(); return; }
            NativeNatFlow key = entry.OriginalFlow;
            state.Active = true;
            Interlocked.Increment(ref tcpAccepted);
            bool engineRelay = false;
            try
            {
                client.NoDelay = true;
                using var stream = new NetworkStream(client, ownsSocket: false);
                if (IsProbeAddress(key.DestinationAddress))
                {
                    if (!probes.TryGetValue(key, out var probe) || !ReferenceEquals(probe, state.LocalProbe))
                    { Drop(); return; }
                    await EchoProbeAsync(stream, probe, token).ConfigureAwait(false);
                }
                else if (IsDns(key)) await DnsStreamAsync(stream, key).ConfigureAwait(false);
                else
                {
                    var (prefix, host) = await ReadPrefixAsync(stream, token).ConfigureAwait(false);
                    ProxyRequest request = host == null ? state.Request : state.Request.WithSniffedHost(host, prefix[0] == 22);
                    Interlocked.Increment(ref tcpRelayStarted);
                    engineRelay = true;
                    if (prefix.Length == 0)
                        await engine.RelayTcpAsync(stream, request, token).ConfigureAwait(false);
                    else
                    {
                        using var downstream = new PrefixStream(stream, client, prefix);
                        await engine.RelayTcpAsync(downstream, request, token,
                            explicitProxy: NativeProxyListener.IsExplicitProxyPrefix(prefix))
                            .ConfigureAwait(false);
                    }
                    Interlocked.Increment(ref tcpRelayCompleted);
                }
            }
            catch (Exception error) when (IsFlowFailure(error) || error is ArgumentException && IsDns(key))
            {
                // 核心已记录目标、规则和出口；此层只统计丢弃，避免同一故障再写一条泛化日志。
                if (engineRelay) Drop();
                else FlowFailure(IsDns(key) ? "TCP DNS" : "透明 TCP", key, error);
            }
            finally
            {
                // Relay 只结束用户态 I/O。保留原流向，后续 ACK 可进入 NAT 并送给 Windows TCP。
                state.CloseTcp(nat, entry);
            }
        }
    }

    private async Task ListenUdpAsync(Socket listener)
    {
        byte[] bytes = new byte[65535];
        EndPoint wildcard = new IPEndPoint(listener.AddressFamily == AddressFamily.InterNetwork
            ? IPAddress.Any : IPAddress.IPv6Any, 0);
        while (!token.IsCancellationRequested)
        {
            SocketReceiveFromResult received = await listener.ReceiveFromAsync(bytes.AsMemory(), SocketFlags.None,
                wildcard, token).ConfigureAwait(false);
            var peer = (IPEndPoint)received.RemoteEndPoint;
            if (!nat.TryGetByPeer(peer, ProtocolType.Udp, out var entry) ||
                !TryGetCurrentNatOwner(entry, out var state))
            { Drop(); continue; }
            var key = entry.OriginalFlow;
            if (IsProbeAddress(key.DestinationAddress))
            {
                // 不提前释放 NAT 条目；回显要先经 Wintun 读回，再从原物理入口注回。
                if (!probes.TryGetValue(key, out var probe) || !ReferenceEquals(probe, state.LocalProbe) ||
                    received.ReceivedBytes != ChallengeSize ||
                    !CryptographicOperations.FixedTimeEquals(bytes.AsSpan(0, ChallengeSize), probe.Challenge))
                { Drop(); continue; }
                if (await listener.SendToAsync(bytes.AsMemory(0, ChallengeSize), SocketFlags.None, peer, token)
                    .ConfigureAwait(false) != ChallengeSize) Drop();
                continue;
            }
            UdpFlow flow = Volatile.Read(ref state.Udp);
            if (flow == null)
            {
                if (!nat.MarkActive(entry)) { Drop(); continue; }
                flow = new UdpFlow();
                Volatile.Write(ref state.Udp, flow);
                state.Active = true;
                var started = flow;
                if (!TryRunWorker(() => HandleUdpAsync(listener, peer, entry, state, started)))
                {
                    nat.Release(entry);
                    flows.TryRemove(new KeyValuePair<NativeNatFlow, FlowState>(entry.OriginalFlow, state));
                    Drop();
                    continue;
                }
            }
            if (!flow.Datagrams.Writer.TryWrite(bytes.AsSpan(0, received.ReceivedBytes).ToArray())) Drop();
        }
    }

    private async Task HandleUdpAsync(Socket listener, IPEndPoint peer, NativeNatEntry entry, FlowState state, UdpFlow flow)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(UdpIdle);
        bool engineRelay = false;
        try
        {
            // NAT 流只选一次 UDP 本地出口，后续数据报共用同一出站套接字。
            var selected = await engine.SelectPacketAsync(state.Request, udp: true, lifetime.Token).ConfigureAwait(false);
            engineRelay = true;
            await using var relay = await engine.OpenUdpRelayAsync(state.Request, async (reply, cancellation) =>
            {
                try
                {
                    if (await listener.SendToAsync(reply, SocketFlags.None, peer, cancellation).ConfigureAwait(false) != reply.Length)
                        throw new IOException("透明 UDP 回包未完整送回 NAT 对端。");
                }
                catch (Exception error) when (IsFlowFailure(error))
                { FlowFailure("透明 UDP 回注", entry.OriginalFlow, error); }
                lifetime.CancelAfter(UdpIdle);
            }, lifetime.Token, selected).ConfigureAwait(false);
            while (!lifetime.IsCancellationRequested)
            {
                Task<byte[]> next = flow.Datagrams.Reader.ReadAsync(lifetime.Token).AsTask();
                if (await Task.WhenAny(next, relay.Completion).ConfigureAwait(false) == relay.Completion)
                {
                    lifetime.Cancel();
                    try { await next.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                    await relay.Completion.ConfigureAwait(false);
                    break;
                }
                await relay.SendAsync(await next.ConfigureAwait(false), lifetime.Token).ConfigureAwait(false);
                lifetime.CancelAfter(UdpIdle);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (IsFlowFailure(error))
        {
            // 出口会话已经记录目标、规则和错误；透明层只计数，不再重复报同一个失败。
            if (engineRelay) Drop();
            else FlowFailure("透明 UDP", entry.OriginalFlow, error);
        }
        finally
        {
            flow.Datagrams.Writer.TryComplete();
            nat.Release(entry);
            flows.TryRemove(new KeyValuePair<NativeNatFlow, FlowState>(entry.OriginalFlow, state));
        }
    }

    private static bool IsFlowFailure(Exception error) => error is IOException or SocketException or TimeoutException
        or InvalidDataException or UnauthorizedAccessException or System.Security.Authentication.AuthenticationException;

    private bool ShouldExpire(NativeNatFlow key, FlowState state, long now)
    {
        if (state.PacketWorkerRunning) return false;
        if (state.ClosingTcp != null) return state.TcpTailExpired(nat);
        if (state.Active) return false;
        // UniVPN 的内部 TCP 不经过监听器，握手、空闲和收尾都以所属出口的映射为准。
        if (key.Protocol == ProtocolType.Tcp && state.Path == PathKind.Raw && rawTcpAlive != null)
            return !rawTcpAlive(key);
        var timeout = key.Protocol == ProtocolType.Udp ? UdpIdle : TimeSpan.FromMinutes(15);
        return Stopwatch.GetElapsedTime(Interlocked.Read(ref state.Last), now) >= timeout;
    }

    private async Task PruneAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            nat.Prune();
            var now = Stopwatch.GetTimestamp();
            foreach (var pair in flows)
            {
                lock (flowGate)
                {
                    if (ShouldExpire(pair.Key, pair.Value, now) && flows.TryRemove(pair))
                        engine.EndRawFlow(pair.Value.Id);
                }
            }
            lock (dnsGate)
            {
                foreach (var pair in dnsNames)
                {
                    PruneNames(pair.Value, now);
                    if (pair.Value.Names.Count == 0 && pair.Value.AmbiguousUntil <= now) dnsNames.Remove(pair.Key);
                }
            }
        }
    }

    private async Task DnsDatagramAsync(byte[] packet, NativeIpPacketInfo info, FlowState flow)
    {
        try
        {
            var query = packet.AsMemory(info.PayloadOffset, info.PayloadLength);
            byte[] answer = await QueryDnsAsync(query, info.DestinationAddress, preferTcp: false, token).ConfigureAwait(false);
            // 过大的 UDP 回答提示客户端改用 TCP，避免生成无法完整交给 TUN 的分片。
            int max = Math.Min(512, Math.Max(0, 1400 - info.PayloadOffset));
            if (answer.Length > max)
            {
                int questionEnd = DnsQuestionEnd(answer);
                if (questionEnd > max) { Drop(); return; }
                answer = answer[..questionEnd];
                answer[2] |= 2;
                answer.AsSpan(6, 6).Clear();
            }
            var result = NativeIpPacket.CreateUdpResponse(packet, answer, out byte[] reply);
            if (result != NativeIpPacketStatus.Success) { Drop(result); return; }
            if (await WriteReplyAsync(reply, flow, token).ConfigureAwait(false))
                Interlocked.Increment(ref dnsReplies);
        }
        catch (Exception error) when (IsFlowFailure(error) || error is ArgumentException)
        { FlowFailure("UDP DNS", Tuple(info), error); }
    }

    private async Task DnsStreamAsync(Stream stream, NativeNatFlow flow)
    {
        var length = new byte[2];
        while (await stream.ReadAsync(length.AsMemory(0, 1), token).ConfigureAwait(false) != 0)
        {
            await stream.ReadExactlyAsync(length.AsMemory(1, 1), token).ConfigureAwait(false);
            int count = BinaryPrimitives.ReadUInt16BigEndian(length);
            if (count < 12) throw new InvalidDataException("TCP DNS 查询长度无效。");
            var query = new byte[count];
            await stream.ReadExactlyAsync(query, token).ConfigureAwait(false);
            byte[] answer = await QueryDnsAsync(query, flow.DestinationAddress, preferTcp: true, token).ConfigureAwait(false);
            BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)answer.Length));
            await stream.WriteAsync(length, token).ConfigureAwait(false);
            await stream.WriteAsync(answer, token).ConfigureAwait(false);
            Interlocked.Increment(ref dnsReplies);
        }
    }

    private async Task<byte[]> QueryDnsAsync(ReadOnlyMemory<byte> query, IPAddress destination, bool preferTcp,
        CancellationToken cancellation)
    {
        var question = NativeEgress.ReadDnsQuestion(query.Span);
        if (!engine.AllowIpv6 && question.Class == 1 && question.Type == 28)
            return EmptyDnsAnswer(query.Span);
        IPAddress server = destination.Equals(VirtualDns4) ? null : destination;
        byte[] answer = await NativeEgress.QueryDnsAsync(query, server, preferTcp, cancellation).ConfigureAwait(false);
        if (question.Class == 1 && question.Type is 1 or 28 && (answer[3] & 15) == 0)
        {
            IPAddress[] addresses = NativeEgress.ReadAddressAnswers(answer, question, out _);
            if (addresses.Length != 0) RememberDns(question.Name, addresses, AnswerTtl(answer));
        }
        return answer;
    }

    // 禁用 IPv6 时不向应用返回 AAAA，避免应用不断建立随后必然被拒绝的连接。
    private static byte[] EmptyDnsAnswer(ReadOnlySpan<byte> query)
    {
        byte[] answer = query[..DnsQuestionEnd(query)].ToArray();
        answer[2] = (byte)(0x80 | (query[2] & 1));
        answer[3] = 0x80;
        answer.AsSpan(6, 6).Clear();
        return answer;
    }

    private static int DnsQuestionEnd(ReadOnlySpan<byte> wire)
    {
        int offset = 12;
        SkipDnsName(wire, ref offset);
        return offset + 4 <= wire.Length ? offset + 4 : throw new InvalidDataException("DNS 问题字段不完整。");
    }

    private static void SkipDnsName(ReadOnlySpan<byte> wire, ref int offset)
    {
        while (offset < wire.Length)
        {
            int length = wire[offset++];
            if (length == 0) return;
            if ((length & 0xc0) == 0xc0 && offset < wire.Length)
            { offset++; return; }
            if (length > 63 || length > wire.Length - offset) break;
            offset += length;
        }
        throw new InvalidDataException("DNS 名称字段不完整。");
    }

    private static uint AnswerTtl(ReadOnlySpan<byte> wire)
    {
        int offset = DnsQuestionEnd(wire);
        int count = BinaryPrimitives.ReadUInt16BigEndian(wire[6..]);
        uint ttl = 300;
        for (int i = 0; i < count; i++)
        {
            SkipDnsName(wire, ref offset);
            if (offset + 10 > wire.Length) throw new InvalidDataException("DNS 回答字段不完整。");
            ttl = Math.Min(ttl, BinaryPrimitives.ReadUInt32BigEndian(wire[(offset + 4)..]));
            offset += 10 + BinaryPrimitives.ReadUInt16BigEndian(wire[(offset + 8)..]);
            if (offset > wire.Length) throw new InvalidDataException("DNS 回答记录长度无效。");
        }
        return ttl;
    }

    private void RememberDns(string name, IPAddress[] addresses, uint ttl)
    {
        if (ttl == 0) return;
        long now = Stopwatch.GetTimestamp();
        long expiration = now + ttl * Stopwatch.Frequency;
        lock (dnsGate)
        {
            foreach (IPAddress address in addresses)
            {
                if (!dnsNames.TryGetValue(address, out var names))
                {
                    if (dnsNames.Count >= 4096) continue;
                    dnsNames.Add(address, names = new DnsNames());
                }
                PruneNames(names, now);
                if (names.Names.Count >= 8 && !names.Names.ContainsKey(name))
                { names.AmbiguousUntil = Math.Max(names.AmbiguousUntil, expiration); continue; }
                names.Names[name] = expiration;
            }
        }
    }

    private static void PruneNames(DnsNames names, long now)
    {
        foreach (var entry in names.Names)
            if (entry.Value <= now) names.Names.Remove(entry.Key);
    }

    private string DomainFor(IPAddress address)
    {
        long now = Stopwatch.GetTimestamp();
        lock (dnsGate)
        {
            if (!dnsNames.TryGetValue(address, out var names)) return null;
            PruneNames(names, now);
            return names.AmbiguousUntil <= now && names.Names.Count == 1 ? names.Names.Keys.First() : null;
        }
    }

    internal async Task<NativeTunHealthResult> ProbeHealthAsync(CancellationToken cancellation)
    {
        await Task.WhenAll(
            ProbeAsync(new IPEndPoint(Probe4, probePort), ProtocolType.Tcp, true, cancellation),
            ProbeAsync(new IPEndPoint(Probe6, probePort), ProtocolType.Tcp, true, cancellation)).ConfigureAwait(false);
        return new NativeTunHealthResult(true, true);
    }

    internal async Task ProbePhysicalHealthAsync(PhysicalNetworkInterface physical, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(physical);
        cancellation.ThrowIfCancellationRequested();
        if (divert == null) throw new IOException("物理接入自检需要已启动的 WinDivert 捕获。");
        var families = new List<Task<IOException[]>>(2);
        if (physical.Index4 > 0 && physical.Address4 != null)
            families.Add(ProbePhysicalFamilyAsync(PhysicalProbe4, physical.Address4, physical.Index4, cancellation));
        if (physical.Index6 > 0 && physical.Address6 != null)
            families.Add(ProbePhysicalFamilyAsync(PhysicalProbe6, physical.Address6, physical.Index6, cancellation));
        if (families.Count == 0) throw new IOException("物理接入自检没有可用的源地址和接口。");

        var results = await Task.WhenAll(families).ConfigureAwait(false);
        var failures = results.SelectMany(result => result).ToArray();
        if (results.All(result => result.Length != 0))
            throw new IOException("物理接入未通过双向自检：" + string.Join("；", failures.Select(failure => failure.Message)),
                new AggregateException(failures));
        foreach (var failure in failures) Log("warning", failure.Message);
    }

    private async Task<IOException[]> ProbePhysicalFamilyAsync(IPAddress destination, IPAddress source, int index,
        CancellationToken cancellation)
    {
        var target = new IPEndPoint(destination, probePort);
        var checks = await Task.WhenAll(CheckAsync(ProtocolType.Tcp), CheckAsync(ProtocolType.Udp)).ConfigureAwait(false);
        return checks.Where(error => error != null).ToArray();

        async Task<IOException> CheckAsync(ProtocolType protocol)
        {
            try
            {
                await ProbeAsync(target, protocol, true, cancellation, source, index).ConfigureAwait(false);
                return null;
            }
            catch (Exception error) when (error is IOException or SocketException or TimeoutException)
            {
                string family = destination.AddressFamily == AddressFamily.InterNetwork ? "IPv4" : "IPv6";
                string transport = protocol == ProtocolType.Tcp ? "TCP" : "UDP";
                string code = error.GetBaseException() switch
                {
                    SocketException socket => $"Socket {(int)socket.SocketErrorCode}",
                    Win32Exception win32 => $"Win32 {win32.NativeErrorCode}",
                    var cause => $"HRESULT 0x{cause.HResult:X8}"
                };
                return new IOException($"物理双向自检 {family} {transport} 失败（{code}）。", error);
            }
        }
    }

    internal async Task<NativeTunHealthResult> ProbeHealthAsync(IPEndPoint echoTarget, ProtocolType protocol,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(echoTarget);
        if (IsProbeAddress(echoTarget.Address) || protocol is not (ProtocolType.Tcp or ProtocolType.Udp))
            throw new ArgumentException("请选择 TCP/UDP 回显目标；保留地址仅供内置探针。", nameof(echoTarget));
        await ProbeAsync(echoTarget, protocol, false, cancellation).ConfigureAwait(false);
        return echoTarget.AddressFamily == AddressFamily.InterNetwork ? new(true, null) : new(null, true);
    }

    private async Task ProbeAsync(IPEndPoint target, ProtocolType protocol, bool local, CancellationToken cancellation,
        IPAddress bindAddress = null, int physicalIndex = 0)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation, token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        bool ipv4 = target.AddressFamily == AddressFamily.InterNetwork;
        var source = bindAddress ?? (ipv4 ? Address4 : Address6);
        using var socket = new Socket(target.AddressFamily,
            protocol == ProtocolType.Tcp ? SocketType.Stream : SocketType.Dgram, protocol);
        if (physicalIndex != 0)
        {
            // 仅健康探针固定出口；保留文档地址的报文即使未被接管也不能越过首跳。
            socket.SetSocketOption(ipv4 ? SocketOptionLevel.IP : SocketOptionLevel.IPv6,
                (SocketOptionName)UnicastInterfaceOption, ipv4 ? IPAddress.HostToNetworkOrder(physicalIndex) : physicalIndex);
            socket.Ttl = 1;
        }
        socket.Bind(new IPEndPoint(source, 0));
        var tupleAddress = !ipv4 && source.ScopeId != 0 ? new IPAddress(source.GetAddressBytes()) : source;
        var key = new NativeNatFlow(protocol, tupleAddress, (ushort)((IPEndPoint)socket.LocalEndPoint).Port,
            target.Address, checked((ushort)target.Port));
        var probe = new Probe(RandomNumberGenerator.GetBytes(ChallengeSize), local, physicalIndex);
        if (!probes.TryAdd(key, probe)) throw new IOException("透明 TUN 探针元组已被占用。");
        string phase = "连接";
        try
        {
            await socket.ConnectAsync(target, deadline.Token).ConfigureAwait(false);
            phase = "挑战回显";
            byte[] answer = new byte[ChallengeSize];
            if (protocol == ProtocolType.Tcp)
            {
                using var stream = new NetworkStream(socket, ownsSocket: false);
                await stream.WriteAsync(probe.Challenge, deadline.Token).ConfigureAwait(false);
                await stream.ReadExactlyAsync(answer, deadline.Token).ConfigureAwait(false);
            }
            else
            {
                if (await socket.SendAsync(probe.Challenge.AsMemory(), SocketFlags.None, deadline.Token)
                    .ConfigureAwait(false) != ChallengeSize) throw new IOException("UDP 探针未完整发送。");
                byte[] datagram = new byte[ChallengeSize + 1];
                if (await socket.ReceiveAsync(datagram.AsMemory(), SocketFlags.None, deadline.Token)
                    .ConfigureAwait(false) != ChallengeSize) throw new IOException("UDP 探针回显长度不匹配。");
                datagram.AsSpan(0, ChallengeSize).CopyTo(answer);
            }
            if (!probe.Captured || !CryptographicOperations.FixedTimeEquals(answer, probe.Challenge))
                throw new IOException(physicalIndex == 0 ? $"透明 TUN {target.AddressFamily} 探针未经过捕获或回显不匹配。" :
                    "未从指定物理接口进入 WinDivert，或挑战回显不匹配。");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException(physicalIndex == 0 ? $"透明 TUN {target.AddressFamily} 双向探针超时。" :
                $"{phase}超时（{(probe.Captured ? "已" : "未")}从指定物理接口进入 WinDivert）。");
        }
        finally { probes.TryRemove(key, out _); }
    }

    private static async Task EchoProbeAsync(Stream stream, Probe probe, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var challenge = new byte[ChallengeSize];
        try
        {
            await stream.ReadExactlyAsync(challenge, deadline.Token).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(challenge, probe.Challenge))
                throw new IOException("透明 TUN 探针挑战不匹配。");
            await stream.WriteAsync(challenge, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw new TimeoutException("透明 TUN 探针未收到完整挑战。"); }
    }

    private static async Task<(byte[] Prefix, string Host)> ReadPrefixAsync(Stream stream, CancellationToken cancellation)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromMilliseconds(400));
        var bytes = new byte[PrefixLimit];
        int count = 0;
        string host = null;
        try
        {
            while (count < bytes.Length)
            {
                int read = await stream.ReadAsync(bytes.AsMemory(count), budget.Token).ConfigureAwait(false);
                if (read == 0) break;
                count += read;
                if (ReadDomain(bytes.AsSpan(0, count), out host)) break;
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && budget.IsCancellationRequested) { }
        return (bytes[..count], host);
    }

    private static bool ReadDomain(ReadOnlySpan<byte> bytes, out string host)
    {
        host = null;
        // SOCKS5 的方法表可能分段到达，不能仅凭版本字节接管任意二进制协议。
        if (bytes[0] == 5) return bytes.Length >= 2 && bytes.Length >= 2 + bytes[1];
        if (bytes[0] == 22)
        {
            Span<byte> handshake = stackalloc byte[PrefixLimit];
            int used = 0;
            while (bytes.Length >= 5)
            {
                if (bytes[0] != 22 || bytes[1] != 3) return true;
                int size = BinaryPrimitives.ReadUInt16BigEndian(bytes[3..]);
                if (size > handshake.Length - used) return true;
                if (size > bytes.Length - 5) return false;
                bytes.Slice(5, size).CopyTo(handshake[used..]);
                used += size;
                bytes = bytes[(size + 5)..];
                if (used < 4) continue;
                if (handshake[0] != 1) return true;
                int length = (handshake[1] << 16) | (handshake[2] << 8) | handshake[3];
                if (length > handshake.Length - 4) return true;
                if (length > used - 4) continue;
                host = TlsServerName(handshake.Slice(4, length));
                return true;
            }
            return false;
        }
        if (bytes[0] is < (byte)'A' or > (byte)'Z') return true;
        int first = bytes.IndexOf("\r\n"u8);
        if (first < 0) return false;
        if (!bytes[..first].EndsWith(" HTTP/1.1"u8) && !bytes[..first].EndsWith(" HTTP/1.0"u8)) return true;
        int end = bytes.IndexOf("\r\n\r\n"u8);
        if (end < 0) return false;
        bytes = bytes.Slice(first + 2, Math.Max(0, end + 2 - (first + 2)));
        while (!bytes.IsEmpty)
        {
            int line = bytes.IndexOf("\r\n"u8);
            if (line < 0) break;
            var field = bytes[..line];
            int colon = field.IndexOf((byte)':');
            if (colon > 0 && string.Equals(Encoding.ASCII.GetString(field[..colon]), "Host", StringComparison.OrdinalIgnoreCase))
            {
                if (host != null) { host = null; return true; }
                string value = Encoding.ASCII.GetString(field[(colon + 1)..]).Trim();
                if (value.IndexOfAny(['@', '/', '\\', '?', '#', ',', ' ', '\t']) >= 0 ||
                    !Uri.TryCreate("http://" + value, UriKind.Absolute, out var authority)) return true;
                host = DnsHost(authority.IdnHost);
                if (host == null) return true;
            }
            bytes = bytes[(line + 2)..];
        }
        return true;
    }

    private static string TlsServerName(ReadOnlySpan<byte> hello)
    {
        if (hello.Length < 35) return null;
        int offset = 35 + hello[34];
        if (offset + 2 > hello.Length) return null;
        offset += 2 + BinaryPrimitives.ReadUInt16BigEndian(hello[offset..]);
        if (offset >= hello.Length) return null;
        offset += 1 + hello[offset];
        if (offset + 2 > hello.Length) return null;
        int total = BinaryPrimitives.ReadUInt16BigEndian(hello[offset..]);
        if (total != hello.Length - offset - 2) return null;
        var extensions = hello[(offset + 2)..];
        string host = null;
        while (extensions.Length >= 4)
        {
            int type = BinaryPrimitives.ReadUInt16BigEndian(extensions);
            int size = BinaryPrimitives.ReadUInt16BigEndian(extensions[2..]);
            if (size > extensions.Length - 4) return null;
            var value = extensions.Slice(4, size);
            extensions = extensions[(size + 4)..];
            if (type != 0) continue;
            if (host != null || value.Length < 5 || BinaryPrimitives.ReadUInt16BigEndian(value) != value.Length - 2 ||
                value[2] != 0 || BinaryPrimitives.ReadUInt16BigEndian(value[3..]) != value.Length - 5) return null;
            host = DnsHost(Encoding.ASCII.GetString(value[5..]));
            if (host == null) return null;
        }
        return extensions.IsEmpty ? host : null;
    }

    private static string DnsHost(string value)
    {
        value = value.TrimEnd('.');
        if (value.Length is 0 or > 253 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')) ||
            Uri.CheckHostName(value) != UriHostNameType.Dns) return null;
        return value.ToLowerInvariant();
    }


    private static string FindProcess(NativeNatFlow flow, out string[] ancestors)
    {
        ancestors = [];
        bool ipv6 = flow.SourceAddress.AddressFamily == AddressFamily.InterNetworkV6;
        bool tcp = flow.Protocol == ProtocolType.Tcp;
        int family = (int)flow.SourceAddress.AddressFamily;
        int rowSize = tcp ? (ipv6 ? 56 : 24) : (ipv6 ? 28 : 12);
        int localAddress = tcp && !ipv6 ? 4 : 0;
        int localPort = ipv6 ? 20 : tcp ? 8 : 4;
        int remoteAddress = ipv6 ? 24 : 12;
        int remotePort = ipv6 ? 44 : 16;
        byte[] source = flow.SourceAddress.GetAddressBytes();
        byte[] destination = flow.DestinationAddress.GetAddressBytes();
        byte[] table = null;
        int size = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint result = tcp ? GetExtendedTcpTable(table, ref size, false, family, 4, 0)
                : GetExtendedUdpTable(table, ref size, false, family, 1, 0);
            if (result == 122 && size is >= 4 and <= 64 * 1024 * 1024)
            { table = new byte[size]; continue; }
            if (result != 0 || table == null || size < 4 || size > table.Length) return null;
            uint rows = BinaryPrimitives.ReadUInt32LittleEndian(table);
            if (rows > (size - 4) / rowSize) return null;
            uint owner = 0;
            for (int i = 0; i < rows; i++)
            {
                var row = table.AsSpan(4 + i * rowSize, rowSize);
                if (BinaryPrimitives.ReadUInt16BigEndian(row[localPort..]) != flow.SourcePort) continue;
                var address = row.Slice(localAddress, source.Length);
                if (!address.SequenceEqual(source) && (tcp || address.IndexOfAnyExcept((byte)0) >= 0)) continue;
                if (tcp && (!row.Slice(remoteAddress, destination.Length).SequenceEqual(destination) ||
                    BinaryPrimitives.ReadUInt16BigEndian(row[remotePort..]) != flow.DestinationPort)) continue;
                uint pid = BinaryPrimitives.ReadUInt32LittleEndian(row[(rowSize - 4)..]);
                if (pid == 0 || (owner != 0 && owner != pid)) return null;
                owner = pid;
            }
            if (owner is 0 or > int.MaxValue) return null;
            try
            {
                using var process = Process.GetProcessById((int)owner);
                string name = process.ProcessName + ".exe";
                ancestors = NativeProcessTree.Ancestors((int)owner);
                return name;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
            { return null; }
        }
        return null;
    }

    private void ConfigureOwnedInterface()
    {
        ulong luid = device.InterfaceLuid;
        Guid guid = device.InterfaceGuid;
        uint index = checked((uint)device.InterfaceIndex);
        if (luid == 0 || guid == Guid.Empty ||
            ConvertInterfaceIndexToLuid(index, out ulong indexed) != 0 || indexed != luid ||
            ConvertInterfaceLuidToGuid(in luid, out Guid actual) != 0 || actual != guid)
            throw new IOException("无法确认自有 RoutingStudio TUN 接口，未配置接口参数。");
        foreach (ushort family in new ushort[] { (ushort)AddressFamily.InterNetwork, (ushort)AddressFamily.InterNetworkV6 })
        {
            var row = new IpInterfaceRow { Family = family, Luid = luid };
            CheckWin32(GetIpInterfaceEntry(ref row), "查询自有 TUN 接口");
            if (row.Luid != luid || row.Index != index || row.Family != family)
                throw new IOException("TUN 接口身份变化，未配置接口参数。");
            row.PrepareCaptureUpdate();
            string version = family == (ushort)AddressFamily.InterNetwork ? "IPv4" : "IPv6";
            CheckWin32(SetIpInterfaceEntry(ref row), $"配置自有 TUN 接口的 {version} 收发模式、MTU 和跃点数");
            CheckWin32(GetIpInterfaceEntry(ref row), "复核自有 TUN 接口");
            if (row.Luid != luid || row.Index != index || row.Family != family ||
                row.WeakHostSend != 1 || row.WeakHostReceive != 1 || row.Mtu != 1400 ||
                row.UseAutomaticMetric != 0 || row.Metric != TunInterfaceMetric)
                throw new IOException("自有 RoutingStudio TUN 的收发模式、MTU 或跃点数未生效。");
        }
    }

    [SupportedOSPlatform("windows")]
    private void AddFirewall(IPAddress local, IPAddress peer, ushort port, ProtocolType protocol,
        SystemProxyLease guardian)
    {
        string name = $"RoutingStudio.TUN.{Guid.NewGuid():N}";
        string executable = Environment.ProcessPath ?? throw new IOException("无法确认透明监听器的 EXE 路径。");
        var fingerprint = new SystemProxyLease.FirewallRuleFingerprint(name, executable, local.ToString(),
            peer.ToString(), port.ToString(CultureInfo.InvariantCulture), (int)protocol,
            Direction: 1, Action: 1, Profiles: 0x7fffffff, Enabled: true);
        dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true));
        dynamic rules = null, rule = null;
        try
        {
            rules = policy.Rules;
            rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", throwOnError: true));
            rule.Name = fingerprint.Name;
            rule.ApplicationName = fingerprint.ApplicationName;
            rule.Protocol = fingerprint.Protocol;
            rule.LocalAddresses = fingerprint.LocalAddresses;
            rule.RemoteAddresses = fingerprint.RemoteAddresses;
            rule.LocalPorts = fingerprint.LocalPorts;
            rule.Direction = fingerprint.Direction;
            rule.Action = fingerprint.Action;
            rule.Profiles = fingerprint.Profiles;
            rule.EdgeTraversal = false;
            rule.Enabled = fingerprint.Enabled;
            // 先持久记录精确指纹，避免规则已写入但进程来不及登记就崩溃。
            guardian?.RecordFirewall(fingerprint);
            // 即使 COM 在提交后报错，正常收尾也按本次唯一名称清理。
            if (guardian == null) firewall.Add(name);
            rules.Add(rule);
        }
        finally
        {
            if (rule != null) Marshal.FinalReleaseComObject((object)rule);
            if (rules != null) Marshal.FinalReleaseComObject((object)rules);
            Marshal.FinalReleaseComObject((object)policy);
        }
    }

    private static void RemoveFirewall(string name)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true));
        dynamic rules = null;
        try
        {
            rules = policy.Rules;
            try { rules.Remove(name); }
            catch (COMException error) when ((uint)error.HResult is 0x80070002 or 0x80070490) { }
        }
        finally
        {
            if (rules != null) Marshal.FinalReleaseComObject((object)rules);
            Marshal.FinalReleaseComObject((object)policy);
        }
    }

    private static void CheckWin32(uint result, string action)
    {
        if (result != 0) throw new Win32Exception((int)result, $"{action}失败（Windows 错误 {result}）。");
    }

    // Windows SDK 10.0.26100 x64 的 MIB_IPINTERFACE_ROW 布局。
    [StructLayout(LayoutKind.Explicit, Size = 168)]
    private struct IpInterfaceRow
    {
        [FieldOffset(0)] internal ushort Family;
        [FieldOffset(8)] internal ulong Luid;
        [FieldOffset(16)] internal uint Index;
        [FieldOffset(42)] internal byte WeakHostSend;
        [FieldOffset(43)] internal byte WeakHostReceive;
        [FieldOffset(44)] internal byte UseAutomaticMetric;
        [FieldOffset(144)] internal uint SitePrefixLength;
        [FieldOffset(148)] internal uint Metric;
        [FieldOffset(152)] internal uint Mtu;

        internal void PrepareCaptureUpdate()
        {
            // IPv4 的 Get 可能返回非零前缀，但 Set 要求此字段为零；IPv6 保留读回值。
            if (Family == (ushort)AddressFamily.InterNetwork) SitePrefixLength = 0;
            // 应用可能绑定另一块网卡的本机源地址；自有 TUN 要能接管这类发包并回注应答。
            WeakHostSend = 1;
            WeakHostReceive = 1;
            Mtu = 1400;
            // 让 Windows 优先选物理网卡的同长度组播和广播路由。TUN 的单播 /1 仍比默认 /0 更具体。
            UseAutomaticMetric = 0;
            Metric = TunInterfaceMetric;
        }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetExtendedTcpTable([Out] byte[] table, ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool order, int family, int tableClass, uint reserved);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetExtendedUdpTable([Out] byte[] table, ref int size,
        [MarshalAs(UnmanagedType.Bool)] bool order, int family, int tableClass, uint reserved);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceIndexToLuid(uint index, out ulong luid);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceLuidToGuid(in ulong luid, out Guid guid);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIpInterfaceEntry(ref IpInterfaceRow row);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint SetIpInterfaceEntry(ref IpInterfaceRow row);

    private sealed class PrefixStream(NetworkStream inner, Socket socket, byte[] prefix) :
        Stream, NativeProxyListener.IWriteHalfClose
    {
        private int offset;
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        private int CopyPrefix(Span<byte> buffer)
        {
            int count = Math.Min(buffer.Length, prefix.Length - offset);
            prefix.AsSpan(offset, count).CopyTo(buffer);
            offset += count;
            return count;
        }

        public override int Read(byte[] buffer, int index, int count)
        {
            int copied = CopyPrefix(buffer.AsSpan(index, count));
            return copied != 0 ? copied : inner.Read(buffer, index, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            int copied = CopyPrefix(buffer.Span);
            return copied != 0 ? ValueTask.FromResult(copied) : inner.ReadAsync(buffer, cancellation);
        }

        public override void Write(byte[] buffer, int index, int count) => inner.Write(buffer, index, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellation = default) =>
            inner.WriteAsync(bytes, cancellation);
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellation) => inner.FlushAsync(cancellation);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public ValueTask ShutdownWriteAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            socket.Shutdown(SocketShutdown.Send);
            return ValueTask.CompletedTask;
        }
    }
}
