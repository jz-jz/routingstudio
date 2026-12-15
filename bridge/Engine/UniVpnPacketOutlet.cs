using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace RoutingStudio;

internal sealed class UniVpnFlowException(string message, Exception inner = null) : IOException(message, inner);
internal sealed class UniVpnIpv4TargetException(string message, Exception inner = null) : IOException(message, inner);

internal sealed class UniVpnPacketOutlet : IAsyncDisposable
{
    // 这是本地限制，不是网关协商值；接入方的 TUN IPv4 MTU 应不大于此值。
    // https://github.com/Bruce-lhq/univpn-connect/blob/b66035ccbeec739bc4a079dc19ee8471e2d385d8/docs/protocol.md
    // https://github.com/howtomakeaname/univpn-cli/blob/6ed2340a86e4d128453bf42baa42a3dbce943935/docs/protocol.md
    internal const int Mtu = 1400;
    private const int ForcedLimit = 16384;
    private const int OriginalLimit = 65536;
    private const int IpUnicastInterface = 31;
    private static readonly TimeSpan Retirement = TimeSpan.FromMinutes(2);
    private static readonly ConditionalWeakTable<UniVpnSession, UniVpnPacketOutlet> ReceiveOwners = new();
    private readonly object _gate = new();
    private readonly Dictionary<UniVpnSession, Attachment> _attached = new();
    private readonly Dictionary<NativeNatFlow, ForcedFlow> _forced = new();
    private readonly OriginalFlows<Attachment> _original = new(
        static owner => owner.Stopping, static (owner, key) => owner.Map.Contains(key));
    private Task _disposal;

    // 重复绑定返回同一个生命周期任务；注入回调由首次绑定确定。
    // 注入回调须响应取消，且只在其 ValueTask 完成前使用报文缓冲区。
    // 任务完成表示出口已退出；非空结果是退出原因，正常停止时为 null。
    internal Task<Exception> Attach(UniVpnSession session, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> inject)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(inject);
        lock (_gate)
        {
            ThrowIfClosing();
            if (_attached.TryGetValue(session, out Attachment existing))
                return existing.Worker;
            if (session.Completion.IsCompleted)
                throw new UniVpnFlowException("UniVPN 会话已结束。");

            if (!ReceiveOwners.TryAdd(session, this))
                throw new UniVpnFlowException("此 UniVPN 会话已有报文接收方，请先停止旧出口。");
            try
            {
                var attachment = new Attachment(this, session, inject);
                _attached.Add(session, attachment);
                return attachment.Start();
            }
            catch
            {
                _attached.Remove(session);
                ReceiveOwners.Remove(session);
                throw;
            }
        }
    }

    internal Task SendAsync(UniVpnSession session, ReadOnlyMemory<byte> raw, CancellationToken cancellation) =>
        GetAttachment(session).SendAsync(raw, cancellation);

    // true 表示已被代理出口认领。session 为 null 时须丢弃，不再走普通策略。
    internal bool TryGetForcedSession(ReadOnlySpan<byte> packet, out UniVpnSession session)
    {
        session = null;
        return NativeIpPacket.Read(packet, out NativeIpPacketInfo info) == NativeIpPacketStatus.Success &&
            TryGetForcedSession(info, out session);
    }

    internal bool TryGetForcedSession(NativeIpPacketInfo info, out UniVpnSession session)
    {
        session = null;
        if (info.IpVersion != 4 || info.Protocol != ProtocolType.Tcp)
            return false;

        lock (_gate)
        {
            ForcedFlow flow = FindForced(PacketMap.Flow(info));
            if (flow == null)
                return false;
            if (_disposal == null && flow.Owner is { Stopping: false } owner)
                session = owner.Session;
            return true;
        }
    }

    internal bool HasLiveTcpFlow(NativeNatFlow key)
    {
        lock (_gate)
        {
            if (_disposal != null) return false;
            ForcedFlow forced = FindForced(key);
            if (forced != null)
                return forced.Owner is { Stopping: false } owner && owner.Map.Contains(key);
            return _original.TryGet(key, out var original) && original != null;
        }
    }

    // 在代理强制流之后、首次策略选择之前查询。true/null 表示旧会话已关闭，丢包。
    internal bool TryGetOriginalSession(NativeIpPacketInfo info, out UniVpnSession session)
    {
        session = null;
        if (info.IpVersion != 4 || info.Protocol is not (ProtocolType.Tcp or ProtocolType.Udp))
            return false;
        lock (_gate)
        {
            if (!_original.TryGet(PacketMap.Flow(info), out Attachment owner))
                return false;
            if (_disposal == null && owner is { Stopping: false })
                session = owner.Session;
            return true;
        }
    }

    internal async Task<Stream> ConnectAsync(UniVpnSession session, string host, int port, IPAddress tunAddress,
        CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, ushort.MaxValue);
        ArgumentNullException.ThrowIfNull(tunAddress);
        if (tunAddress.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(tunAddress) ||
            tunAddress.Equals(IPAddress.Any))
            throw new ArgumentException("UniVPN 代理出口需要已就绪的 IPv4 TUN 源地址。", nameof(tunAddress));

        Attachment attachment = GetAttachment(session);
        attachment.Enter();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, attachment.Token);
            linked.Token.ThrowIfCancellationRequested();
            int tunIndex = FindTunIndex(tunAddress, out HashSet<IPAddress> localAddresses);
            IPAddress[] destinations = await ResolveIpv4Async(host, linked.Token).ConfigureAwait(false);
            SocketException failure = null;
            foreach (IPAddress destination in destinations)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (destination.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(destination) ||
                    localAddresses.Contains(destination))
                    continue;
                try
                {
                    return await DialAsync(attachment, tunAddress, tunIndex, destination, (ushort)port, linked.Token)
                        .ConfigureAwait(false);
                }
                catch (SocketException error) when (!linked.IsCancellationRequested)
                {
                    // 其他 A 记录仍走同一条认证会话，不能回落到物理拨号。
                    failure = error;
                }
            }
            throw failure ?? new SocketException((int)SocketError.AddressFamilyNotSupported);
        }
        catch (OperationCanceledException error) when (attachment.Token.IsCancellationRequested &&
            !cancellation.IsCancellationRequested)
        {
            throw new UniVpnFlowException("UniVPN 原始报文出口在代理拨号期间已停止。", error);
        }
        finally
        {
            attachment.Leave();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
            return new ValueTask(_disposal ??= Task.Run(DisposeCoreAsync));
    }

    internal static async Task<IPAddress[]> ResolveIpv4Async(string host, CancellationToken cancellation)
    {
        if (IPAddress.TryParse(host, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6 &&
            !address.IsIPv4MappedToIPv6)
            throw new UniVpnIpv4TargetException("所选 UniVPN 通道仅支持 IPv4；此目标只有 IPv6 地址且没有可信域名 [univpn_ipv6_unsupported]。");
        try
        {
            return await NativeEgress.ResolveTunnelIpv4Async(host, cancellation).ConfigureAwait(false);
        }
        catch (SocketException error) when (error.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        {
            throw new UniVpnIpv4TargetException("所选 UniVPN 通道仅支持 IPv4，目标域名没有可用的 A 记录；请核对 DNS 或使用支持 IPv6 的出口 [univpn_no_a_record]。", error);
        }
    }

    private async Task<Stream> DialAsync(Attachment attachment, IPAddress source, int tunIndex, IPAddress destination,
        ushort port, CancellationToken cancellation)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        CancellationTokenRegistration onStop = default;
        ForcedFlow route = null;
        bool connected = false;
        try
        {
            // 只绑定 TUN 接口，避免仅绑定源地址时被 Windows 选到其他出口。
            socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IpUnicastInterface,
                IPAddress.HostToNetworkOrder(tunIndex));
            socket.Bind(new IPEndPoint(source, 0));
            var local = (IPEndPoint)socket.LocalEndPoint;
            var flow = new NativeNatFlow(ProtocolType.Tcp, source, (ushort)local.Port, destination, port);
            route = ReserveForced(attachment, flow);
            onStop = attachment.Token.UnsafeRegister(static state => ((Socket)state).Dispose(), socket);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(destination, port), cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                var stream = new ForcedStream(socket, this, route, onStop);
                connected = true;
                return stream;
            }
            catch (ObjectDisposedException error) when (attachment.Token.IsCancellationRequested)
            {
                // 出口停止回调主动关闭的是这里拥有的套接字。
                throw new UniVpnFlowException("UniVPN 原始报文出口在代理拨号期间已停止。", error);
            }
            catch (SocketException error) when (attachment.Token.IsCancellationRequested &&
                error.SocketErrorCode is SocketError.OperationAborted or SocketError.NotSocket or SocketError.Interrupted)
            {
                throw new UniVpnFlowException("UniVPN 原始报文出口在代理拨号期间已停止。", error);
            }
        }
        finally
        {
            if (!connected)
            {
                onStop.Dispose();
                socket.Dispose();
                if (route != null)
                    RetireForced(route);
            }
        }
    }

    private static int FindTunIndex(IPAddress address, out HashSet<IPAddress> localAddresses)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("UniVPN 系统代理的 TUN 拨号仅支持 Windows。");
        int index = 0;
        localAddresses = new HashSet<IPAddress>();
        foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.Supports(NetworkInterfaceComponent.IPv4))
                continue;
            IPInterfaceProperties properties = adapter.GetIPProperties();
            foreach (UnicastIPAddressInformation item in properties.UnicastAddresses)
            {
                if (item.Address.AddressFamily == AddressFamily.InterNetwork)
                    localAddresses.Add(item.Address);
                if (!item.Address.Equals(address))
                    continue;
                int match = properties.GetIPv4Properties().Index;
                if (index != 0 && index != match)
                    throw new IOException("UniVPN 的 TUN 源地址同时出现在多个接口。");
                index = match;
            }
        }
        return index != 0 ? index : throw new IOException("UniVPN 未找到已就绪的 TUN 源地址。");
    }

    private Attachment GetAttachment(UniVpnSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate)
        {
            ThrowIfClosing();
            return _attached.TryGetValue(session, out Attachment attachment)
                ? attachment
                : throw new UniVpnFlowException("UniVPN 会话未绑定原始报文出口或出口已停止。");
        }
    }

    // 调用方持有出口的状态锁。
    private void ThrowIfClosing()
    {
        if (_disposal != null)
            throw new UniVpnFlowException("UniVPN 原始报文出口已停止。");
    }

    private static Exception DescribeSessionEnd(Exception error) =>
        error is ObjectDisposedException { ObjectName: nameof(UniVpnSession) }
            ? new UniVpnFlowException("UniVPN 认证会话已关闭。", error)
            : error;

    private NativeNatStatus TranslateOutbound(Attachment selected, Span<byte> packet, CancellationToken cancellation)
    {
        if (!PacketMap.Read(packet, out NativeIpPacketInfo info))
            return NativeNatStatus.PacketRejected;
        NativeNatFlow key = PacketMap.Flow(info);
        lock (_gate)
        {
            cancellation.ThrowIfCancellationRequested();
            if (_disposal != null || selected.Stopping)
                return NativeNatStatus.FlowClosing;
            ForcedFlow forced = FindForced(key);
            if (forced != null)
                return ReferenceEquals(forced.Owner, selected)
                    ? selected.Map.TranslateOutbound(packet, info) : NativeNatStatus.FlowConflict;

            NativeNatStatus ownership = _original.CheckOwner(key, selected, out bool pinned);
            if (ownership != NativeNatStatus.Success)
                return ownership;
            NativeNatStatus status = selected.Map.TranslateOutbound(packet, info);
            if (status == NativeNatStatus.Success && !pinned)
                _original.Add(key, selected);
            return status;
        }
    }

    private ForcedFlow FindForced(NativeNatFlow key)
    {
        if (!_forced.TryGetValue(key, out ForcedFlow flow))
            return null;
        if (flow.Owner != null || TimeProvider.System.GetElapsedTime(flow.RetiredAt) < Retirement)
            return flow;
        _forced.Remove(key);
        return null;
    }

    private ForcedFlow ReserveForced(Attachment attachment, NativeNatFlow key)
    {
        lock (_gate)
        {
            ThrowIfClosing();
            if (attachment.Stopping)
                throw new UniVpnFlowException("UniVPN 原始报文出口已停止。");
            if (_forced.Count >= ForcedLimit)
                PruneForced();
            if (_forced.Count >= ForcedLimit || FindForced(key) != null ||
                _original.TryGet(key, out _))
                throw new IOException("UniVPN 代理流达到容量上限或源端口仍在回收。");
            var route = new ForcedFlow(key, attachment);
            _forced.Add(key, route);
            return route;
        }
    }

    private void RetireForced(ForcedFlow flow)
    {
        lock (_gate)
            MarkRetired(flow);
    }

    private static void MarkRetired(ForcedFlow flow)
    {
        if (flow.Owner == null)
            return;
        flow.Owner.Map.Close(flow.Key);
        flow.Owner = null;
        // 已关闭的连接不再持有会话；短暂留拒绝标记，防止延迟尾包落到直连规则。
        flow.RetiredAt = TimeProvider.System.GetTimestamp();
    }

    private void PruneForced()
    {
        lock (_gate)
        {
            long now = TimeProvider.System.GetTimestamp();
            foreach (ForcedFlow flow in _forced.Values)
                if (flow.Owner == null && TimeProvider.System.GetElapsedTime(flow.RetiredAt, now) >= Retirement)
                    _forced.Remove(flow.Key);
        }
    }

    private void Unregister(Attachment attachment)
    {
        lock (_gate)
        {
            foreach (ForcedFlow flow in _forced.Values)
                if (ReferenceEquals(flow.Owner, attachment))
                    MarkRetired(flow);
            _original.Retire(attachment);
            _attached.Remove(attachment.Session);
            ReceiveOwners.Remove(attachment.Session);
        }
    }

    private async Task DisposeCoreAsync()
    {
        var workers = new List<Task>();
        lock (_gate)
        {
            foreach (Attachment attachment in _attached.Values)
                workers.Add(attachment.StopAsync());
        }
        await Task.WhenAll(workers).ConfigureAwait(false);
        lock (_gate)
        {
            _forced.Clear();
            _original.Clear();
        }
    }

    // 只存五元组和所有者；调用方串行化访问，映射存活仍由每个所有者的 NAT 表判断。
    internal sealed class OriginalFlows<T>(Func<T, bool> stopping, Func<T, NativeNatFlow, bool> hasFlow,
        TimeProvider clock = null) where T : class
    {
        private readonly Dictionary<NativeNatFlow, Entry> _flows = new();
        private readonly TimeProvider _clock = clock ?? TimeProvider.System;

        internal bool TryGet(NativeNatFlow key, out T owner) => TryGet(key, _clock.GetTimestamp(), out owner);

        internal NativeNatStatus CheckOwner(NativeNatFlow key, T selected, out bool pinned)
        {
            pinned = TryGet(key, out T owner);
            if (pinned)
                return owner != null && ReferenceEquals(owner, selected)
                    ? NativeNatStatus.Success : NativeNatStatus.FlowConflict;
            if (_flows.Count >= OriginalLimit)
                Prune();
            return _flows.Count >= OriginalLimit ? NativeNatStatus.PortPoolExhausted : NativeNatStatus.Success;
        }

        internal void Add(NativeNatFlow key, T owner) => _flows.Add(key, new Entry(owner));

        internal void Retire(T owner)
        {
            long now = _clock.GetTimestamp();
            foreach (Entry entry in _flows.Values)
                if (ReferenceEquals(entry.Owner, owner))
                    entry.Retire(now);
        }

        internal void Prune()
        {
            long now = _clock.GetTimestamp();
            foreach (NativeNatFlow key in _flows.Keys)
                TryGet(key, now, out _);
        }

        internal void Clear() => _flows.Clear();

        private bool TryGet(NativeNatFlow key, long now, out T owner)
        {
            owner = null;
            if (!_flows.TryGetValue(key, out Entry entry))
                return false;
            if (entry.Owner != null && stopping(entry.Owner))
                entry.Retire(now);
            owner = entry.Owner;
            if (owner != null ? hasFlow(owner, key) : _clock.GetElapsedTime(entry.RetiredAt, now) < Retirement)
                return true;
            _flows.Remove(key);
            owner = null;
            return false;
        }

        private sealed class Entry(T owner)
        {
            internal T Owner = owner;
            internal long RetiredAt;

            internal void Retire(long now)
            {
                Owner = null;
                RetiredAt = now;
            }
        }
    }

    private sealed class ForcedFlow(NativeNatFlow key, Attachment owner)
    {
        internal readonly NativeNatFlow Key = key;
        internal Attachment Owner = owner;
        internal long RetiredAt;
    }

    // NativeProxyListener 已对 NetworkStream 使用 Socket.Shutdown(Send) 保留读方向。
    private sealed class ForcedStream(Socket socket, UniVpnPacketOutlet owner, ForcedFlow route,
        CancellationTokenRegistration onStop) : NetworkStream(socket, ownsSocket: true)
    {
        private int _closed;

        protected override void Dispose(bool disposing)
        {
            if (!disposing || Interlocked.Exchange(ref _closed, 1) != 0)
            {
                base.Dispose(disposing);
                return;
            }
            try
            {
                onStop.Dispose();
                base.Dispose(true);
            }
            finally
            {
                owner.RetireForced(route);
            }
        }

        public override ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Attachment
    {
        private readonly UniVpnPacketOutlet _owner;
        private readonly Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> _inject;
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _gate = new();
        private Task _cancel;
        private int _operations;
        internal UniVpnSession Session { get; }
        internal CancellationToken Token { get; }
        internal PacketMap Map { get; }
        internal Task<Exception> Worker { get; private set; }
        internal bool Stopping => Token.IsCancellationRequested || Session.Completion.IsCompleted;

        internal Attachment(UniVpnPacketOutlet owner, UniVpnSession session,
            Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> inject)
        {
            _owner = owner;
            _inject = inject;
            Session = session;
            Token = _stop.Token;
            Map = new PacketMap(session.Lease.Address);
        }

        internal Task<Exception> Start() => Worker = Task.Run(RunAsync);

        internal void Enter()
        {
            lock (_gate)
            {
                if (Stopping)
                    throw new UniVpnFlowException("UniVPN 原始报文出口已停止。");
                _operations++;
            }
        }

        internal void Leave()
        {
            lock (_gate)
            {
                _operations--;
                if (_operations == 0 && _cancel != null)
                    _drained.TrySetResult();
            }
        }

        internal async Task SendAsync(ReadOnlyMemory<byte> raw, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (raw.Length > Mtu)
                throw new InvalidDataException($"UniVPN IPv4 报文超过 {Mtu} 字节，出口不分片。");
            Enter();
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, Token);
                byte[] packet = raw.ToArray();
                try
                {
                    linked.Token.ThrowIfCancellationRequested();
                    NativeNatStatus status = _owner.TranslateOutbound(this, packet, linked.Token);
                    if (status is NativeNatStatus.FlowClosing or NativeNatStatus.FlowConflict)
                        throw new UniVpnFlowException("UniVPN 报文会话已停止或该流已绑定到其他会话。");
                    if (status != NativeNatStatus.Success)
                        throw new InvalidDataException($"UniVPN 无法发送 IPv4 报文：{status}。");
                    try
                    {
                        await Session.SendPacketAsync(packet, linked.Token).ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException error) when (error.ObjectName == nameof(UniVpnSession))
                    {
                        throw new UniVpnFlowException("UniVPN 认证会话在发送期间已关闭。", error);
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(packet);
                }
            }
            catch (OperationCanceledException error) when (Token.IsCancellationRequested &&
                !cancellation.IsCancellationRequested)
            {
                throw new UniVpnFlowException("UniVPN 原始报文出口在发送期间已停止。", error);
            }
            finally
            {
                Leave();
            }
        }

        internal Task StopAsync()
        {
            _ = Cancel();
            return Worker;
        }

        private Task Cancel()
        {
            lock (_gate)
            {
                _cancel ??= _stop.CancelAsync();
                if (_operations == 0)
                    _drained.TrySetResult();
                return _cancel;
            }
        }

        private async Task<Exception> RunAsync()
        {
            Task receiver = ReceiveAsync();
            Task pruner = PruneAsync();
            Task first = await Task.WhenAny(receiver, pruner, Session.Completion).ConfigureAwait(false);
            try
            {
                await Task.WhenAll(Cancel(), receiver, pruner, _drained.Task).ConfigureAwait(false);
                return first == Session.Completion
                    ? DescribeSessionEnd(await Session.Completion.ConfigureAwait(false))
                    : null;
            }
            catch (OperationCanceledException error) when (Token.IsCancellationRequested &&
                error.CancellationToken == Token)
            {
                return Session.Completion.IsCompletedSuccessfully ? DescribeSessionEnd(Session.Completion.Result) : null;
            }
            catch (Exception error)
            {
                // 将接收、注入等路径的原始异常交给生命周期任务的观察者。
                return error;
            }
            finally
            {
                _owner.Unregister(this);
                Map.Clear();
                _stop.Dispose();
            }
        }

        private async Task ReceiveAsync()
        {
            while (true)
            {
                byte[] packet;
                try
                {
                    packet = await Session.ReceivePacketAsync(Token).ConfigureAwait(false);
                }
                catch (ObjectDisposedException error) when (error.ObjectName == nameof(UniVpnSession))
                {
                    throw new UniVpnFlowException("UniVPN 认证会话已关闭。", error);
                }
                try
                {
                    if (Map.TranslateInbound(packet) == NativeNatStatus.Success)
                    {
                        Token.ThrowIfCancellationRequested();
                        await _inject(packet, Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(packet);
                }
            }
        }

        private async Task PruneAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(Token).ConfigureAwait(false))
            {
                Map.Prune();
                _owner.PruneForced();
                lock (_owner._gate)
                    _owner._original.Prune();
            }
        }
    }

    // 这是网关租用地址的 NAT，和把报文改写给本地监听器的 NativeNatTable 分开。
    internal sealed class PacketMap
    {
        private const ushort FirstPort = 49152, LastPort = ushort.MaxValue;
        private static readonly TimeSpan TcpOpening = TimeSpan.FromMinutes(4);
        private static readonly TimeSpan TcpIdle = TimeSpan.FromMinutes(124);
        private static readonly TimeSpan UdpIdle = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan CloseGrace = TimeSpan.FromMinutes(2);
        private readonly object _gate = new();
        private readonly Dictionary<NativeNatFlow, Mapping> _flows = new();
        private readonly Dictionary<ushort, Mapping> _ports = new();
        private readonly TimeProvider _clock;
        private readonly IPAddress _lease;
        private ushort _nextPort = (ushort)RandomNumberGenerator.GetInt32(FirstPort, LastPort + 1);

        internal PacketMap(IPAddress lease, TimeProvider clock = null)
        {
            if (lease.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("UniVPN 出口仅接受 IPv4 租用地址。", nameof(lease));
            _lease = lease;
            _clock = clock ?? TimeProvider.System;
        }

        internal NativeNatStatus TranslateOutbound(Span<byte> packet)
        {
            if (!Read(packet, out NativeIpPacketInfo info))
                return NativeNatStatus.PacketRejected;
            return TranslateOutbound(packet, info);
        }

        internal NativeNatStatus TranslateOutbound(Span<byte> packet, NativeIpPacketInfo info)
        {
            if (_lease.Equals(info.DestinationAddress))
                return NativeNatStatus.PacketRejected;
            NativeNatFlow key = Flow(info);
            bool syn = (info.TcpFlags & (NativeTcpFlags.Syn | NativeTcpFlags.Ack | NativeTcpFlags.Fin | NativeTcpFlags.Rst))
                == NativeTcpFlags.Syn;
            lock (_gate)
            {
                long now = _clock.GetTimestamp();
                _flows.TryGetValue(key, out Mapping mapping);
                mapping = DropExpired(mapping, now);
                if (mapping != null)
                {
                    if (syn && mapping.Closing)
                        return NativeNatStatus.FlowClosing;
                    if (syn && mapping.InitialSequence != info.TcpSequenceNumber)
                        return NativeNatStatus.FlowConflict;
                    return Rewrite(packet, info, mapping, outbound: true, now);
                }

                if (info.Protocol == ProtocolType.Tcp && !syn)
                    return NativeNatStatus.TcpSynRequired;
                if (!FindPort(now, out ushort port))
                    return NativeNatStatus.PortPoolExhausted;
                mapping = new Mapping(key, port, info.TcpSequenceNumber, now);
                NativeNatStatus written = Rewrite(packet, info, mapping, outbound: true, now);
                if (written != NativeNatStatus.Success)
                    return written;
                _flows.Add(key, mapping);
                _ports.Add(port, mapping);
                _nextPort = NextPort(port);
                return NativeNatStatus.Success;
            }
        }

        internal NativeNatStatus TranslateInbound(Span<byte> packet)
        {
            if (!Read(packet, out NativeIpPacketInfo info) || !_lease.Equals(info.DestinationAddress))
                return NativeNatStatus.PacketRejected;
            lock (_gate)
            {
                long now = _clock.GetTimestamp();
                _ports.TryGetValue(info.DestinationPort, out Mapping mapping);
                mapping = DropExpired(mapping, now);
                if (mapping == null || mapping.Flow.Protocol != info.Protocol ||
                    mapping.Flow.DestinationPort != info.SourcePort ||
                    !mapping.Flow.DestinationAddress.Equals(info.SourceAddress))
                    return NativeNatStatus.NoMapping;
                return Rewrite(packet, info, mapping, outbound: false, now);
            }
        }

        internal static NativeNatFlow Flow(NativeIpPacketInfo info) => new(
            info.Protocol, info.SourceAddress, info.SourcePort, info.DestinationAddress, info.DestinationPort);

        internal bool Contains(NativeNatFlow key)
        {
            lock (_gate)
                return _flows.TryGetValue(key, out Mapping mapping) && DropExpired(mapping, _clock.GetTimestamp()) != null;
        }

        internal void Close(NativeNatFlow key)
        {
            lock (_gate)
            {
                if (_flows.TryGetValue(key, out Mapping mapping) && !mapping.Closing)
                {
                    mapping.Closing = true;
                    mapping.Last = _clock.GetTimestamp();
                }
            }
        }

        internal void Prune()
        {
            lock (_gate)
            {
                long now = _clock.GetTimestamp();
                foreach (Mapping mapping in _ports.Values)
                    DropExpired(mapping, now);
            }
        }

        internal void Clear()
        {
            lock (_gate)
            {
                _flows.Clear();
                _ports.Clear();
            }
        }

        internal static bool Read(ReadOnlySpan<byte> packet, out NativeIpPacketInfo info)
        {
            info = default;
            return packet.Length is >= 20 and <= Mtu && (packet[0] >> 4) == 4 &&
                NativeIpPacket.Read(packet, out info) == NativeIpPacketStatus.Success &&
                info.SourcePort != 0 && info.DestinationPort != 0;
        }

        private NativeNatStatus Rewrite(Span<byte> packet, NativeIpPacketInfo info, Mapping mapping, bool outbound, long now)
        {
            NativeNatFlow flow = mapping.Flow;
            NativeIpPacketStatus status = outbound
                ? NativeIpPacket.RewriteEndpoints(packet, _lease, mapping.Port, flow.DestinationAddress, flow.DestinationPort)
                : NativeIpPacket.RewriteEndpoints(packet, flow.DestinationAddress, flow.DestinationPort, flow.SourceAddress, flow.SourcePort);
            if (status != NativeIpPacketStatus.Success)
                return NativeNatStatus.PacketRejected;

            if (!mapping.Closing)
            {
                mapping.Last = now;
                if (flow.Protocol == ProtocolType.Tcp)
                {
                    NativeTcpFlags flags = info.TcpFlags;
                    if (!outbound && (flags & (NativeTcpFlags.Syn | NativeTcpFlags.Ack)) == (NativeTcpFlags.Syn | NativeTcpFlags.Ack) &&
                        info.TcpAcknowledgmentNumber == unchecked(mapping.InitialSequence + 1))
                        mapping.Established = true;
                    if ((flags & NativeTcpFlags.Fin) != 0)
                        mapping.Fins |= outbound ? 1 : 2;
                    mapping.Closing = (flags & NativeTcpFlags.Rst) != 0 || mapping.Fins == 3;
                }
            }
            return NativeNatStatus.Success;
        }

        private Mapping DropExpired(Mapping mapping, long now)
        {
            if (mapping == null)
                return null;
            TimeSpan timeout = mapping.Closing ? CloseGrace : mapping.Flow.Protocol == ProtocolType.Udp ? UdpIdle :
                mapping.Established ? TcpIdle : TcpOpening;
            if (_clock.GetElapsedTime(mapping.Last, now) < timeout)
                return mapping;
            _flows.Remove(mapping.Flow);
            _ports.Remove(mapping.Port);
            return null;
        }

        private bool FindPort(long now, out ushort port)
        {
            port = _nextPort;
            do
            {
                if (!_ports.TryGetValue(port, out Mapping mapping) || DropExpired(mapping, now) == null)
                    return true;
                port = NextPort(port);
            } while (port != _nextPort);
            return false;
        }

        private static ushort NextPort(ushort port) => port == LastPort ? FirstPort : (ushort)(port + 1);

        private sealed class Mapping(NativeNatFlow flow, ushort port, uint sequence, long now)
        {
            internal readonly NativeNatFlow Flow = flow;
            internal readonly ushort Port = port;
            internal readonly uint InitialSequence = sequence;
            internal long Last = now;
            internal int Fins;
            internal bool Established;
            internal bool Closing;
        }
    }
}

internal static partial class NativeEgress
{
    // A 查询仍通过物理 DNS 发送，返回的 IPv4 地址由隧道使用。
    internal static Task<IPAddress[]> ResolveTunnelIpv4Async(string host, CancellationToken cancellation)
    {
        var binding = Volatile.Read(ref current);
        if (binding == null && !IPAddress.TryParse(host, out _))
            throw new IOException("UniVPN 代理出口尚未配置物理 DNS，请先启用捕获或使用 IPv4 地址。");
        return ResolveAsync(host, allowIpv6: false, binding, cancellation);
    }
}
