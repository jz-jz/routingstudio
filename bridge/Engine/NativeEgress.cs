using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace RoutingStudio;

// 某个地址族不可用时，该族的接口索引为 0、源地址为 null。
internal sealed record PhysicalNetworkInterface(
    int Index4, int Index6, IPAddress Address4, IPAddress Address6, IPAddress[] DnsServers);

internal static partial class NativeEgress
{
    const int UnicastInterfaceOption = 31;
    const int DnsHeaderSize = 12;
    const int MaxUdpDnsQuery = 1232;
    const int DnsPort = 53;
    const int MaxOwnedSockets = 16384;
    const ushort A = 1, Cname = 5, Aaaa = 28, Internet = 1;
    static Binding current;
    static readonly object ownedGate = new();
    static readonly Dictionary<(NativeNatFlow Flow, int InterfaceIndex), OwnedSocketRegistration> ownedSockets = new();
    static long pruneOwnedAt;

    internal sealed record Binding(PhysicalNetworkInterface Interface, ulong Luid4, ulong Luid6);
    sealed record Adapter(NetworkInterface Interface, IPInterfaceProperties Properties);
    internal readonly record struct DnsQuestion(string Name, ushort Type, ushort Class);
    readonly record struct Answer(DnsQuestion Question, IPAddress Address, string Alias);

    sealed class OwnedSocketRegistration((NativeNatFlow Flow, int InterfaceIndex) key, Socket socket, long registeredAt)
        : IDisposable
    {
        readonly WeakReference<Socket> reference = new(socket);
        internal long RegisteredAt => registeredAt;
        internal bool IsOpen => reference.TryGetTarget(out var owner) &&
            owner.SafeHandle is { IsClosed: false, IsInvalid: false };

        public void Dispose()
        {
            lock (ownedGate)
                if (ownedSockets.TryGetValue(key, out var latest) && ReferenceEquals(latest, this))
                    ownedSockets.Remove(key);
        }
    }

    // 仅查询原始出站元组；捕获时间必须是驱动记录的 QPC 时间，不是读取队列时的当前时间。
    internal static bool MatchesOwnedOutbound(NativeNatFlow flow, int interfaceIndex, long capturedAt)
    {
        if (interfaceIndex <= 0 || flow.Protocol is not (ProtocolType.Tcp or ProtocolType.Udp) ||
            flow.SourceAddress == null || flow.DestinationAddress == null)
            return false;
        var key = (flow with
        {
            SourceAddress = WithoutScope(flow.SourceAddress),
            DestinationAddress = WithoutScope(flow.DestinationAddress)
        }, interfaceIndex);
        lock (ownedGate)
        {
            if (!ownedSockets.TryGetValue(key, out var registration)) return false;
            if (registration.IsOpen) return capturedAt >= registration.RegisteredAt;
            ownedSockets.Remove(key);
            return false;
        }
    }

    internal static PhysicalNetworkInterface ReadPhysicalInterface()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("物理出口绑定仅支持 Windows。");
        var adapters = new Dictionary<(AddressFamily, int), Adapter>();
        foreach (NetworkInterface item in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (item.OperationalStatus != OperationalStatus.Up || item.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;
            var adapter = new Adapter(item, item.GetIPProperties());
            int v4 = Index(adapter, AddressFamily.InterNetwork), v6 = Index(adapter, AddressFamily.InterNetworkV6);
            if (v4 > 0) adapters.Add((AddressFamily.InterNetwork, v4), adapter);
            if (v6 > 0) adapters.Add((AddressFamily.InterNetworkV6, v6), adapter);
        }

        var defaults = new List<(AddressFamily Family, Adapter Adapter, ulong Metric)>();
        var interfaces = new Dictionary<uint, InterfaceRow>();
        CheckWin32(GetIpForwardTable2(0, out IntPtr table));
        try
        {
            int count = Marshal.ReadInt32(table);
            int size = Marshal.SizeOf<RouteRow>();
            // MIB_IPFORWARD_TABLE2 首条记录按 NET_LUID 的八字节对齐。
            for (int i = 0; i < count; i++)
            {
                var route = Marshal.PtrToStructure<RouteRow>(IntPtr.Add(table, 8 + i * size));
                var family = (AddressFamily)route.Destination.Family;
                if (route.Loopback != 0 || route.ValidLifetime == 0 ||
                    !adapters.TryGetValue((family, (int)route.Index), out var adapter))
                    continue;
                bool isDefault = route.PrefixLength == 0;
                if (!isDefault)
                {
                    var destination = route.Destination.ToAddress();
                    // 默认分流可以从全零前缀开始；这里只排除不会充当出口的本地或组播范围。
                    if (IPAddress.IsLoopback(destination) || destination.Equals(IPAddress.Broadcast) ||
                        destination.IsIPv6Multicast || (destination.IsIPv6LinkLocal && route.PrefixLength >= 10) ||
                        (family == AddressFamily.InterNetwork && destination.GetAddressBytes()[0] is >= 224 and <= 239))
                        continue;
                }
                if (!interfaces.TryGetValue(route.Index, out var row))
                {
                    row = ReadInterface((int)route.Index);
                    interfaces.Add(route.Index, row);
                }
                if (row.Luid != route.Luid)
                    throw new IOException("Windows 路由接口已变化，请重新读取物理出口。");
                if (row.OperStatus != 1) continue;
                if (!IsPhysical(row))
                {
                    // 普通虚拟网桥的直连子网不参与默认出口；隧道和其余非物理路由无法安全归属。
                    if (isDefault || row.Type is (uint)NetworkInterfaceType.Ppp or (uint)NetworkInterfaceType.Tunnel ||
                        !IsAdapterSubnet(route, adapter))
                        throw new IOException("活动 VPN 或虚拟网卡存在出口路由冲突，无法安全确认物理出口。");
                    continue;
                }
                if (!isDefault) continue;
                var ip = new IpInterfaceRow { Family = (ushort)family, Luid = row.Luid };
                CheckWin32(GetIpInterfaceEntry(ref ip));
                if (ip.Connected != 0 && ip.DisableDefaultRoutes == 0)
                    defaults.Add((family, adapter, (ulong)route.Metric + ip.Metric));
            }
        }
        finally { FreeMibTable(table); }

        var exit4 = DefaultAdapter(defaults, AddressFamily.InterNetwork);
        var exit6 = DefaultAdapter(defaults, AddressFamily.InterNetworkV6);
        if (exit4 != null && exit6 != null && exit4.Interface.Id != exit6.Interface.Id)
            throw new IOException("IPv4 和 IPv6 默认出口属于不同网卡，无法选取单一物理出口。");
        var exit = exit4 ?? exit6 ?? throw new IOException("Windows 没有可用的物理默认出口。");
        var address4 = SourceAddress(exit, AddressFamily.InterNetwork);
        var address6 = SourceAddress(exit, AddressFamily.InterNetworkV6);
        if ((exit4 != null && address4 == null) || (exit6 != null && address6 == null))
            throw new IOException("物理默认出口缺少已就绪的源地址。");
        int index4 = address4 == null ? 0 : Index(exit, AddressFamily.InterNetwork);
        int index6 = address6 == null ? 0 : Index(exit, AddressFamily.InterNetworkV6);
        var dns = exit.Properties.DnsAddresses.Where(s => IsUnicast(s) &&
            (s.AddressFamily == AddressFamily.InterNetwork ? index4 != 0 : index6 != 0)).Distinct().ToArray();
        return new(index4, index6, address4, address6, dns);
    }

    internal static void Activate(PhysicalNetworkInterface physical)
    {
        var binding = ValidateBinding(physical);
        if (Interlocked.CompareExchange(ref current, binding, null) != null)
            throw new InvalidOperationException("物理出口策略已启用。");
    }

    // 启动 TUN 前也可认证：只读取并验证物理出口，不写入全局状态或系统路由。
    internal static Binding CapturePhysicalBinding() =>
        Volatile.Read(ref current) ?? ValidateBinding(ReadPhysicalInterface());

    private static Binding ValidateBinding(PhysicalNetworkInterface physical)
    {
        EnsureWindows();
        ArgumentNullException.ThrowIfNull(physical);
        ArgumentNullException.ThrowIfNull(physical.DnsServers);
        ulong luid4 = CaptureInterface(physical.Index4, physical.Address4, AddressFamily.InterNetwork);
        ulong luid6 = CaptureInterface(physical.Index6, physical.Address6, AddressFamily.InterNetworkV6);
        if (luid4 == 0 && luid6 == 0)
            throw new ArgumentException("物理出口没有可用地址族。", nameof(physical));
        if (physical.DnsServers.Any(s => !IsUnicast(s) ||
            (s.AddressFamily == AddressFamily.InterNetwork ? luid4 == 0 : luid6 == 0) ||
            (s.IsIPv6LinkLocal && s.ScopeId != 0 && s.ScopeId != physical.Index6)))
            throw new ArgumentException("物理 DNS 快照包含不可用地址。", nameof(physical));
        var servers = physical.DnsServers.Select(s => s.AddressFamily == AddressFamily.InterNetwork ? s :
            new IPAddress(s.GetAddressBytes(), s.ScopeId)).Distinct().ToArray();
        return new Binding(physical with { DnsServers = servers }, luid4, luid6);
    }

    internal static void Deactivate() => Interlocked.Exchange(ref current, null);

    internal static Task<Socket> ConnectAsync(string host, int port, bool allowIpv6, CancellationToken cancellation) =>
        ConnectAsync(host, port, allowIpv6, SocketType.Stream, Volatile.Read(ref current), cancellation);

    internal static Task<Socket> ConnectAsync(string host, int port, bool allowIpv6, Binding physical,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(physical);
        return ConnectAsync(host, port, allowIpv6, SocketType.Stream, physical, cancellation);
    }

    internal static Task<Socket> ConnectUdpAsync(string host, int port, bool allowIpv6, CancellationToken cancellation) =>
        ConnectAsync(host, port, allowIpv6, SocketType.Dgram, Volatile.Read(ref current), cancellation);

    static async Task<Socket> ConnectAsync(string host, int port, bool allowIpv6, SocketType type, Binding binding,
        CancellationToken cancellation)
    {
        if (port is < 1 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(port));
        var addresses = await ResolveAsync(host, allowIpv6, binding, cancellation).ConfigureAwait(false);
        SocketError failure = SocketError.HostUnreachable;
        foreach (var address in addresses)
        {
            cancellation.ThrowIfCancellationRequested();
            var endpoint = new IPEndPoint(WithInterfaceScope(address, binding), port);
            Socket socket = null;
            OwnedSocketRegistration registration = null;
            bool connected = false;
            try
            {
                socket = OpenPeerSocket(endpoint, type, binding, out registration);
                await socket.ConnectAsync(endpoint, cancellation).ConfigureAwait(false);
                connected = true;
                return socket;
            }
            catch (SocketException ex) { failure = ex.SocketErrorCode; }
            finally
            {
                if (!connected)
                {
                    registration?.Dispose();
                    socket?.Dispose();
                }
            }
        }
        throw new SocketException((int)failure);
    }

    // 路由规则可复用此解析入口；启用后只使用已保存的物理 DNS。
    internal static Task<IPAddress[]> ResolveAsync(string host, bool allowIpv6, CancellationToken cancellation) =>
        ResolveAsync(host, allowIpv6, Volatile.Read(ref current), cancellation);

    static async Task<IPAddress[]> ResolveAsync(string host, bool allowIpv6, Binding binding, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(host);
        if (IPAddress.TryParse(host, out var literal))
        {
            if (literal.IsIPv4MappedToIPv6) literal = literal.MapToIPv4();
            if (!IsUnicast(literal, allowLoopback: binding == null))
                throw new ArgumentException("拨号目标必须是可用的单播地址。", nameof(host));
            if ((literal.AddressFamily == AddressFamily.InterNetworkV6 && !allowIpv6) ||
                (binding != null && InterfaceIndex(binding, literal.AddressFamily) == 0))
                throw new SocketException((int)SocketError.AddressFamilyNotSupported);
            return [literal];
        }
        string ascii;
        try { ascii = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(host); }
        catch (ArgumentException) { throw new ArgumentException("无效的拨号主机名。", nameof(host)); }
        if (Uri.CheckHostName(ascii) != UriHostNameType.Dns)
            throw new ArgumentException("无效的拨号主机名。", nameof(host));
        if (binding == null)
        {
            var addresses = await Dns.GetHostAddressesAsync(ascii,
                allowIpv6 ? AddressFamily.Unspecified : AddressFamily.InterNetwork, cancellation).ConfigureAwait(false);
            var usable = addresses.Where(address => IsUnicast(address, allowLoopback: true)).ToArray();
            return usable.Length != 0 ? usable : throw new SocketException((int)SocketError.HostNotFound);
        }

        bool ask4 = binding.Interface.Index4 != 0, ask6 = allowIpv6 && binding.Interface.Index6 != 0;
        if (!ask4 && !ask6) throw new SocketException((int)SocketError.AddressFamilyNotSupported);
        string name = ascii.TrimEnd('.');
        var lookups = new List<Task<(IPAddress[] Addresses, Exception Failure)>>(2);
        if (ask4) lookups.Add(LookupAsync(name, A, binding, cancellation));
        if (ask6) lookups.Add(LookupAsync(name, Aaaa, binding, cancellation));
        var results = await Task.WhenAll(lookups).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        var found = results.SelectMany(result => result.Addresses).Distinct().ToArray();
        if (found.Length != 0) return found;
        throw results.Select(result => result.Failure).FirstOrDefault(error => error != null)
            ?? new SocketException((int)SocketError.HostNotFound);
    }

    static async Task<(IPAddress[] Addresses, Exception Failure)> LookupAsync(
        string name, ushort type, Binding binding, CancellationToken cancellation)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            for (int hop = 0; hop < 16; hop++)
            {
                if (!visited.Add(name)) throw InvalidDns();
                var question = new DnsQuestion(name, type, Internet);
                var response = await QueryDnsCoreAsync(BuildQuery(question), question, null, binding, deadline.Token)
                    .ConfigureAwait(false);
                int code = response[3] & 15;
                if (code == 3) return ([], null);
                if (code != 0) throw new IOException("物理 DNS 服务器未能完成查询。");
                var addresses = ReadAddressAnswers(response, question, out string alias);
                if (addresses.Length > 0) return (addresses, null);
                if (alias == null) return ([], null);
                name = alias;
            }
            throw InvalidDns();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or SocketException)
        {
            return ([], ex);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return ([], new TimeoutException("物理 DNS 解析超过总时限。"));
        }
    }

    // originalServer 仅传 Router 已确认的非虚拟 DNS 目标；留空时使用启用前保存的物理 DNS。
    internal static Task<byte[]> QueryDnsAsync(
        ReadOnlyMemory<byte> query, IPAddress originalServer, CancellationToken cancellation)
    {
        var binding = Volatile.Read(ref current) ?? throw new InvalidOperationException("物理出口策略尚未启用。");
        if (originalServer != null && (!IsUnicast(originalServer) || InterfaceIndex(binding, originalServer.AddressFamily) == 0))
            throw new ArgumentException("DNS 目标必须是物理出口可用的单播地址。", nameof(originalServer));
        if (query.Length > ushort.MaxValue) throw InvalidDns();
        var packet = query.ToArray();
        var question = ReadDnsQuestion(packet);
        return QueryDnsCoreAsync(packet, question, originalServer, binding, cancellation);
    }

    internal static DnsQuestion ReadDnsQuestion(ReadOnlySpan<byte> query)
    {
        if (query.Length is < DnsHeaderSize or > ushort.MaxValue ||
            (Read16(query, 2) & 0xFA4F) != 0 || Read16(query, 4) != 1 ||
            Read16(query, 6) != 0 || Read16(query, 8) != 0)
            throw InvalidDns();
        int offset = DnsHeaderSize;
        var question = ReadQuestion(query, ref offset);
        ReadRecords(query, offset, null);
        return question;
    }

    // 只返回问题对应的 IN A/AAAA；别名链缺少终点时由调用方决定是否再查。
    internal static IPAddress[] ReadAddressAnswers(ReadOnlySpan<byte> response, DnsQuestion question, out string unresolvedAlias)
    {
        unresolvedAlias = null;
        if (question.Class != Internet || question.Type is not (A or Aaaa))
            throw new ArgumentException("只支持从 IN A/AAAA 回答提取地址。", nameof(question));
        if (!MatchResponse(response, response.Length >= 2 ? Read16(response, 0) : (ushort)0, question, out int offset) ||
            (response[2] & 2) != 0)
            throw InvalidDns();
        var answers = new List<Answer>();
        ReadRecords(response, offset, answers);
        if ((response[3] & 15) == 3) return [];
        if ((response[3] & 15) != 0) throw new IOException("DNS 回答包含服务错误。");
        string name = question.Name;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int hop = 0; hop < 16 && visited.Add(name); hop++)
        {
            var matching = answers.Where(rr => rr.Question.Class == Internet &&
                string.Equals(rr.Question.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
            var addresses = matching.Where(rr => rr.Question.Type == question.Type && rr.Address != null && IsUnicast(rr.Address))
                .Select(rr => rr.Address).Distinct().ToArray();
            var aliases = matching.Where(rr => rr.Alias != null).Select(rr => rr.Alias)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (aliases.Length == 0)
            {
                if (addresses.Length == 0 && hop != 0) unresolvedAlias = name;
                return addresses;
            }
            if (aliases.Length != 1 || addresses.Length != 0 || aliases[0].Length == 0) throw InvalidDns();
            name = aliases[0];
        }
        throw InvalidDns();
    }

    static async Task<byte[]> QueryDnsCoreAsync(byte[] query, DnsQuestion question, IPAddress originalServer,
        Binding binding, CancellationToken cancellation)
    {
        // 只对传输失败换服务器；NXDOMAIN、NODATA 等最终答案原样交还 Router。
        var servers = originalServer != null ? [originalServer] : binding.Interface.DnsServers;
        if (servers.Length == 0) throw new IOException("物理出口没有配置可用的 DNS 服务器。");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        Exception failure = null;
        for (int i = 0; i < servers.Length; i++)
        {
            try
            {
                var endpoint = new IPEndPoint(WithInterfaceScope(servers[i], binding), DnsPort);
                var response = await ExchangeDnsAsync(query, question, endpoint, binding, budget.Token).ConfigureAwait(false);
                // SERVFAIL、NOTIMP、REFUSED 可尝试快照中下一台；最后一台仍返回它的真实状态码。
                if (i == servers.Length - 1 || (response[3] & 15) is not (2 or 4 or 5)) return response;
                failure = new IOException("物理 DNS 服务器未能完成查询。");
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or InvalidDataException or SocketException)
            {
                failure = ex is SocketException socketError ? new SocketException(socketError.ErrorCode) : ex;
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new TimeoutException("物理 DNS 查询超过总时限。");
            }
        }
        cancellation.ThrowIfCancellationRequested();
        throw failure;
    }

    static async Task<byte[]> ExchangeDnsAsync(byte[] query, DnsQuestion question, IPEndPoint endpoint,
        Binding binding, CancellationToken cancellation)
    {
        ushort originalId = Read16(query, 0);
        // 对外使用随机 ID，连通的 UDP 套接字同时约束源地址和端口。
        ushort id = (ushort)RandomNumberGenerator.GetInt32(ushort.MaxValue + 1);
        var wire = (byte[])query.Clone();
        Write16(wire, 0, id);
        try
        {
            byte[] response = null;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            attempt.CancelAfter(TimeSpan.FromSeconds(2));
            if (wire.Length <= MaxUdpDnsQuery)
            {
                using var udp = OpenPeerSocket(endpoint, SocketType.Dgram, binding, out var udpRegistration);
                using var ownedUdp = udpRegistration;
                await udp.ConnectAsync(endpoint, attempt.Token).ConfigureAwait(false);
                if (await udp.SendAsync(wire.AsMemory(), SocketFlags.None, attempt.Token).ConfigureAwait(false) != wire.Length)
                    throw new IOException("未能发送完整的 DNS 数据报。");
                var datagram = new byte[ushort.MaxValue];
                while (true)
                {
                    int length = await udp.ReceiveAsync(datagram.AsMemory(), SocketFlags.None, attempt.Token).ConfigureAwait(false);
                    if (!MatchResponse(datagram.AsSpan(0, length), id, question, out int offset)) continue;
                    if ((datagram[2] & 2) == 0)
                    {
                        response = datagram.AsSpan(0, length).ToArray();
                        ReadRecords(response, offset, null);
                    }
                    break;
                }
            }
            if (response == null)
            {
                attempt.CancelAfter(TimeSpan.FromSeconds(2));
                using var tcp = OpenPeerSocket(endpoint, SocketType.Stream, binding, out var tcpRegistration);
                using var ownedTcp = tcpRegistration;
                var frame = new byte[wire.Length + 2];
                Write16(frame, 0, (ushort)wire.Length);
                wire.CopyTo(frame, 2);
                await tcp.ConnectAsync(endpoint, attempt.Token).ConfigureAwait(false);
                using var stream = new NetworkStream(tcp);
                await stream.WriteAsync(frame.AsMemory(), attempt.Token).ConfigureAwait(false);
                await stream.ReadExactlyAsync(frame.AsMemory(0, 2), attempt.Token).ConfigureAwait(false);
                int length = Read16(frame, 0);
                if (length < DnsHeaderSize) throw InvalidDns();
                response = new byte[length];
                await stream.ReadExactlyAsync(response.AsMemory(), attempt.Token).ConfigureAwait(false);
                if (!MatchResponse(response, id, question, out int offset) || (response[2] & 2) != 0)
                    throw InvalidDns();
                ReadRecords(response, offset, null);
            }
            Write16(response, 0, originalId);
            return response;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("物理 DNS 服务器响应超时。");
        }
    }

    static byte[] BuildQuery(DnsQuestion question)
    {
        using var stream = new MemoryStream();
        var header = new byte[DnsHeaderSize];
        header[2] = 1; // 请求递归。
        header[5] = 1;
        stream.Write(header);
        foreach (string label in question.Name.Split('.'))
        {
            if (label.Length is < 1 or > 63 || label.Any(ch => ch is < (char)33 or > (char)126 or '\\')) throw InvalidDns();
            stream.WriteByte((byte)label.Length);
            foreach (char ch in label) stream.WriteByte((byte)ch);
        }
        if (stream.Length - DnsHeaderSize > 254) throw InvalidDns();
        stream.WriteByte(0);
        Span<byte> tail = stackalloc byte[4];
        Write16(tail, 0, question.Type);
        Write16(tail, 2, question.Class);
        stream.Write(tail);
        return stream.ToArray();
    }

    static bool MatchResponse(ReadOnlySpan<byte> packet, ushort id, DnsQuestion question, out int offset)
    {
        offset = DnsHeaderSize;
        if (packet.Length is < DnsHeaderSize or > ushort.MaxValue ||
            Read16(packet, 0) != id || (Read16(packet, 2) & 0xF840) != 0x8000 || Read16(packet, 4) != 1)
            return false;
        var actual = ReadQuestion(packet, ref offset);
        return actual.Type == question.Type && actual.Class == question.Class &&
            string.Equals(actual.Name, question.Name, StringComparison.OrdinalIgnoreCase);
    }

    static DnsQuestion ReadQuestion(ReadOnlySpan<byte> packet, ref int offset)
    {
        string name = ReadName(packet, ref offset);
        int tail = Advance(packet, ref offset, 4);
        ushort type = Read16(packet, tail), @class = Read16(packet, tail + 2);
        if (type == 0 || @class == 0) throw InvalidDns();
        return new(name, type, @class);
    }

    static void ReadRecords(ReadOnlySpan<byte> packet, int offset, List<Answer> answers)
    {
        int answerCount = Read16(packet, 6);
        int count = answerCount + Read16(packet, 8) + Read16(packet, 10);
        for (int i = 0; i < count; i++)
        {
            string name = ReadName(packet, ref offset);
            int fields = Advance(packet, ref offset, 10);
            ushort type = Read16(packet, fields), @class = Read16(packet, fields + 2);
            int length = Read16(packet, fields + 8);
            int data = Advance(packet, ref offset, length);
            IPAddress address = null;
            string alias = null;
            if (@class == Internet && type is A or Aaaa)
            {
                if (length != (type == A ? 4 : 16)) throw InvalidDns();
                if (answers != null && i < answerCount) address = new IPAddress(packet.Slice(data, length));
            }
            else if (type == Cname)
            {
                alias = ReadName(packet, ref data);
                if (data != offset) throw InvalidDns();
            }
            if (answers != null && i < answerCount && (address != null || alias != null))
                answers.Add(new(new DnsQuestion(name, type, @class), address, alias));
        }
        if (offset != packet.Length) throw InvalidDns();
    }

    static string ReadName(ReadOnlySpan<byte> packet, ref int offset)
    {
        // 每次跳转只能向前出现过的位置跳，防止环；展开后的名字包括根标签最多 255 字节。
        Span<char> name = stackalloc char[1020];
        int used = 0, expanded = 1, cursor = offset, encodedEnd = -1, jumps = 0, limit = packet.Length;
        while (true)
        {
            int start = Advance(packet[..limit], ref cursor, 1);
            byte size = packet[start];
            if (size == 0) break;
            if ((size & 0xC0) == 0xC0)
            {
                int next = ((size & 0x3F) << 8) | packet[Advance(packet[..limit], ref cursor, 1)];
                if (next < DnsHeaderSize || next >= start || ++jumps > 128) throw InvalidDns();
                if (encodedEnd == -1) encodedEnd = cursor;
                limit = start;
                cursor = next;
                continue;
            }
            if (size > 63 || (expanded += size + 1) > 255) throw InvalidDns();
            if (used != 0) name[used++] = '.';
            int label = Advance(packet[..limit], ref cursor, size);
            foreach (byte ch in packet.Slice(label, size))
            {
                // 按 DNS 展示格式转义标签内的分隔符和二进制字节，避免名字比对歧义。
                if (ch is < 33 or > 126 or (byte)'.' or (byte)'\\')
                {
                    name[used++] = '\\';
                    name[used++] = (char)('0' + ch / 100);
                    name[used++] = (char)('0' + ch / 10 % 10);
                    name[used++] = (char)('0' + ch % 10);
                }
                else name[used++] = (char)ch;
            }
        }
        offset = encodedEnd == -1 ? cursor : encodedEnd;
        return new string(name[..used]);
    }

    static int Advance(ReadOnlySpan<byte> packet, ref int offset, int count)
    {
        if (offset > packet.Length - count) throw InvalidDns();
        int start = offset;
        offset += count;
        return start;
    }

    static ushort Read16(ReadOnlySpan<byte> packet, int offset) => BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
    static void Write16(Span<byte> packet, int offset, ushort value) => BinaryPrimitives.WriteUInt16BigEndian(packet[offset..], value);
    static InvalidDataException InvalidDns() => new("DNS 报文格式、大小或问题不符合协议。");

    static Socket OpenPeerSocket(IPEndPoint peer, SocketType type, Binding binding, out OwnedSocketRegistration registration)
    {
        var socket = OpenSocket(peer.AddressFamily, type, binding);
        registration = null;
        if (binding == null) return socket;
        try
        {
            var source = peer.AddressFamily == AddressFamily.InterNetwork ? binding.Interface.Address4 : binding.Interface.Address6;
            socket.ExclusiveAddressUse = true;
            socket.Bind(new IPEndPoint(WithInterfaceScope(source, binding), 0));
            registration = RegisterBoundSocket(socket, peer, InterfaceIndex(binding, peer.AddressFamily));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    static OwnedSocketRegistration RegisterBoundSocket(Socket socket, IPEndPoint peer, int interfaceIndex)
    {
        var local = (IPEndPoint)socket.LocalEndPoint;
        var flow = new NativeNatFlow(socket.ProtocolType, new IPAddress(local.Address.GetAddressBytes()), (ushort)local.Port,
            new IPAddress(peer.Address.GetAddressBytes()), (ushort)peer.Port);
        var key = (flow, interfaceIndex);
        lock (ownedGate)
        {
            long now = Stopwatch.GetTimestamp();
            if (now >= pruneOwnedAt)
            {
                foreach (var pair in ownedSockets)
                    if (!pair.Value.IsOpen) ownedSockets.Remove(pair.Key);
                pruneOwnedAt = now + 5 * Stopwatch.Frequency;
            }
            if (ownedSockets.TryGetValue(key, out var previous))
            {
                if (previous.IsOpen) throw new IOException("物理出口的套接字元组已登记。");
            }
            else if (ownedSockets.Count >= MaxOwnedSockets)
                throw new IOException("物理出口的套接字登记已满。");

            var registration = new OwnedSocketRegistration(key, socket, now);
            ownedSockets[key] = registration;
            return registration;
        }
    }

    // 包内 IPv6 地址没有 ScopeId；链路本地地址通过键中的接口索引区分。
    static IPAddress WithoutScope(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0
            ? new IPAddress(address.GetAddressBytes()) : address;

    static Socket OpenSocket(AddressFamily family, SocketType type, Binding binding)
    {
        var socket = new Socket(family, type, type == SocketType.Stream ? ProtocolType.Tcp : ProtocolType.Udp);
        if (binding == null) return socket;
        bool bound = false;
        try
        {
            int index = InterfaceIndex(binding, family);
            if (index == 0) throw new SocketException((int)SocketError.AddressFamilyNotSupported);
            ulong expected = family == AddressFamily.InterNetwork ? binding.Luid4 : binding.Luid6;
            if (ConvertInterfaceIndexToLuid((uint)index, out ulong actual) != 0 || actual != expected)
                throw new IOException("已保存的物理网卡不可用，请停止隧道后重新读取出口。");
            // Winsock 的 IPv4 选项使用网络字节序，IPv6 选项使用主机字节序。
            bool ipv4 = family == AddressFamily.InterNetwork;
            socket.SetSocketOption(ipv4 ? SocketOptionLevel.IP : SocketOptionLevel.IPv6,
                (SocketOptionName)UnicastInterfaceOption, ipv4 ? IPAddress.HostToNetworkOrder(index) : index);
            bound = true;
            return socket;
        }
        finally { if (!bound) socket.Dispose(); }
    }

    static IPAddress WithInterfaceScope(IPAddress address, Binding binding)
    {
        if (binding == null || !address.IsIPv6LinkLocal) return address;
        int index = binding.Interface.Index6;
        if (address.ScopeId != 0 && address.ScopeId != index)
            throw new ArgumentException("IPv6 链路本地地址的作用域与物理出口不一致。");
        return address.ScopeId == index ? address : new IPAddress(address.GetAddressBytes(), index);
    }

    static int InterfaceIndex(Binding binding, AddressFamily family) =>
        family == AddressFamily.InterNetwork ? binding.Interface.Index4 : binding.Interface.Index6;

    static bool IsUnicast(IPAddress address, bool allowLoopback = false)
    {
        if (address == null || (!allowLoopback && IPAddress.IsLoopback(address))) return false;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return !address.Equals(IPAddress.IPv6Any) && !address.IsIPv6Multicast && !address.IsIPv4MappedToIPv6;
        Span<byte> bytes = stackalloc byte[4];
        address.TryWriteBytes(bytes, out _);
        return bytes[0] is > 0 and < 224;
    }

    static int Index(Adapter adapter, AddressFamily family) => !adapter.Interface.Supports(
        family == AddressFamily.InterNetwork ? NetworkInterfaceComponent.IPv4 : NetworkInterfaceComponent.IPv6) ? 0 :
        family == AddressFamily.InterNetwork ? adapter.Properties.GetIPv4Properties().Index : adapter.Properties.GetIPv6Properties().Index;

    [SupportedOSPlatform("windows")]
    static IPAddress SourceAddress(Adapter adapter, AddressFamily family) => adapter.Properties.UnicastAddresses
        .Where(item => item.Address.AddressFamily == family &&
            item.DuplicateAddressDetectionState is DuplicateAddressDetectionState.Preferred or DuplicateAddressDetectionState.Deprecated &&
            IsUnicast(item.Address))
        .OrderBy(item => item.DuplicateAddressDetectionState != DuplicateAddressDetectionState.Preferred)
        .ThenBy(item => item.Address.IsIPv6LinkLocal)
        .Select(item => item.Address).FirstOrDefault();

    static Adapter DefaultAdapter(List<(AddressFamily Family, Adapter Adapter, ulong Metric)> defaults, AddressFamily family)
    {
        var routes = defaults.Where(r => r.Family == family).OrderBy(r => r.Metric).ToArray();
        if (routes.Length == 0) return null;
        var best = routes[0];
        if (routes.Any(r => r.Metric == best.Metric && r.Adapter.Interface.Id != best.Adapter.Interface.Id))
            throw new IOException("Windows 存在同优先级的物理默认出口，无法安全选取网卡。");
        return best.Adapter;
    }

    static bool IsAdapterSubnet(RouteRow route, Adapter adapter)
    {
        var prefix = route.Destination.ToAddress();
        int bits = route.PrefixLength;
        var prefixBytes = prefix.GetAddressBytes();
        if (!route.NextHop.ToAddress().GetAddressBytes().All(b => b == 0)) return false;
        if (bits == prefixBytes.Length * 8)
            return adapter.Properties.UnicastAddresses.Any(item =>
                item.Address.GetAddressBytes().AsSpan().SequenceEqual(prefixBytes) ||
                (bits == 32 && IsBroadcast(item, prefixBytes)));
        foreach (var item in adapter.Properties.UnicastAddresses)
        {
            if (item.Address.AddressFamily != prefix.AddressFamily || item.PrefixLength != bits) continue;
            var bytes = item.Address.GetAddressBytes();
            if (bytes.AsSpan(0, bits / 8).SequenceEqual(prefixBytes.AsSpan(0, bits / 8)) &&
                (bits % 8 == 0 || (bytes[bits / 8] ^ prefixBytes[bits / 8]) >> (8 - bits % 8) == 0))
                return true;
        }
        return false;
    }

    static bool IsBroadcast(UnicastIPAddressInformation item, byte[] prefix)
    {
        if (item.Address.AddressFamily != AddressFamily.InterNetwork || item.PrefixLength >= 31) return false;
        uint host = uint.MaxValue >> item.PrefixLength;
        return (BinaryPrimitives.ReadUInt32BigEndian(item.Address.GetAddressBytes()) | host) ==
            BinaryPrimitives.ReadUInt32BigEndian(prefix);
    }

    static ulong CaptureInterface(int index, IPAddress address, AddressFamily family)
    {
        if (index == 0 && address == null) return 0;
        if (index <= 0 || !IsUnicast(address) || address.AddressFamily != family)
            throw new ArgumentException("物理出口快照的接口索引和源地址必须成对提供。");
        var row = ReadInterface(index);
        if (!IsPhysical(row) || row.OperStatus != 1)
            throw new IOException("已保存的出口不再是活动的物理网卡，可能存在 VPN 冲突。");
        return row.Luid;
    }

    static bool IsPhysical(InterfaceRow row) => (row.Flags & 3) == 1 &&
        row.Type is not ((uint)NetworkInterfaceType.Ppp or (uint)NetworkInterfaceType.Loopback or (uint)NetworkInterfaceType.Tunnel);

    static InterfaceRow ReadInterface(int index)
    {
        var row = new InterfaceRow { Index = (uint)index };
        CheckWin32(GetIfEntry2(ref row));
        return row;
    }

    static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("物理出口绑定仅支持 Windows。");
    }

    static void CheckWin32(uint result)
    {
        if (result != 0) throw new IOException($"无法读取 Windows 物理出口信息（错误 {result}）。");
    }

    // 以下布局取自 Windows SDK netioapi.h；只声明实际使用的字段，保留本机结构大小。
    [StructLayout(LayoutKind.Explicit, Size = 28)]
    struct SockaddrInet
    {
        [FieldOffset(0)] internal ushort Family;
        [FieldOffset(4)] uint v4;
        [FieldOffset(8)] uint v60;
        [FieldOffset(12)] uint v61;
        [FieldOffset(16)] uint v62;
        [FieldOffset(20)] uint v63;

        internal IPAddress ToAddress()
        {
            if (Family == (ushort)AddressFamily.InterNetwork) return new IPAddress(v4);
            Span<byte> bytes = stackalloc byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, v60);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[4..], v61);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[8..], v62);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes[12..], v63);
            return new IPAddress(bytes);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 104)]
    struct RouteRow
    {
        [FieldOffset(0)] internal ulong Luid;
        [FieldOffset(8)] internal uint Index;
        [FieldOffset(12)] internal SockaddrInet Destination;
        [FieldOffset(40)] internal byte PrefixLength;
        [FieldOffset(44)] internal SockaddrInet NextHop;
        [FieldOffset(76)] internal uint ValidLifetime;
        [FieldOffset(84)] internal uint Metric;
        [FieldOffset(92)] internal byte Loopback;
    }

    [StructLayout(LayoutKind.Explicit, Size = 1352)]
    struct InterfaceRow
    {
        [FieldOffset(0)] internal ulong Luid;
        [FieldOffset(8)] internal uint Index;
        [FieldOffset(1128)] internal uint Type;
        [FieldOffset(1152)] internal byte Flags;
        [FieldOffset(1156)] internal uint OperStatus;
    }

    [StructLayout(LayoutKind.Explicit, Size = 168)]
    struct IpInterfaceRow
    {
        [FieldOffset(0)] internal ushort Family;
        [FieldOffset(8)] internal ulong Luid;
        [FieldOffset(148)] internal uint Metric;
        [FieldOffset(156)] internal byte Connected;
        [FieldOffset(166)] internal byte DisableDefaultRoutes;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    static extern uint GetIpForwardTable2(ushort family, out IntPtr table);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    static extern void FreeMibTable(IntPtr memory);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    static extern uint GetIfEntry2(ref InterfaceRow row);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    static extern uint GetIpInterfaceEntry(ref IpInterfaceRow row);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    static extern uint ConvertInterfaceIndexToLuid(uint index, out ulong luid);
}
