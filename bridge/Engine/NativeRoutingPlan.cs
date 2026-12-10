using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RoutingStudio;

internal sealed record NativeRouteDecision(string Policy, string Outlet, string MatchedRule)
{
    internal string OutletType { get; init; }
    internal string MappedApplication { get; init; }
    internal string Application { get; init; }
    internal NativePacketSelection PacketSelection { get; init; }
}

internal sealed record NativePacketSelection(HotCorePlan Plan, ProxyRequest Request, bool Udp);

internal sealed class DirectIpv6UnavailableException(string message, Exception inner) : IOException(message, inner);

internal sealed class NativeRoutingPlan
{
    private sealed class Node
    {
        internal string Name;
        internal string Type;
        internal string Server;
        internal int Port;
        internal bool Tls;
        internal string ServerName;
        internal string Username;
        internal string Password;
    }

    private sealed record Rule(string Policy, string Description, Condition Condition);
    private sealed record Condition(string Kind, string[] Values, Condition[] Children);
    private readonly Dictionary<string, Node> nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string[]> groups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> exits = new(StringComparer.Ordinal);
    private readonly Rule[] rules;
    private readonly HashSet<string> processApplications;
    private readonly bool allowIpv6;
    private readonly int? declaredDefaultPort;
    private readonly HashSet<int> declaredAppPorts;

    private NativeRoutingPlan(JsonObject config, int? defaultPort, HashSet<int> appPorts)
    {
        allowIpv6 = !config.ContainsKey("ipv6") ||
            (config["ipv6"] is JsonValue ipv6 && ipv6.TryGetValue(out bool enabled)
                ? enabled : throw Invalid("ipv6 必须为布尔值"));
        declaredDefaultPort = defaultPort;
        declaredAppPorts = appPorts;
        foreach (JsonNode entry in ReadArray(config, "proxies"))
        {
            if (entry is not JsonObject map) throw Invalid("代理节点必须是映射");
            var node = new Node { Name = ValidatePolicyName(Required(map, "name")), Type = Required(map, "type") };
            if (node.Name is "DIRECT" or "REJECT" || nodes.ContainsKey(node.Name))
                throw Invalid("节点名称重复或使用了保留名称");
            if (node.Type is not ("http" or "socks5" or "direct" or "reject" or "univpn"))
                throw Invalid("自研核心尚未实现此配置中的节点协议，不能启动后绕过该节点");
            if (node.Type is "http" or "socks5")
            {
                OnlyFields(map, "代理节点", "name", "type", "server", "port", "tls", "sni", "skip-cert-verify",
                    "username", "password", "udp");
                node.Server = HostName(Required(map, "server"));
                node.Port = ReadPort(map, "port");
                node.Tls = Boolean(map, "tls");
                string sni = Optional(map, "sni");
                if (sni != null && !node.Tls)
                    throw Invalid("上游 SNI 必须是开启 TLS 后使用的有效服务器名");
                node.ServerName = sni == null ? node.Server : HostName(sni);
                if (Boolean(map, "skip-cert-verify"))
                    throw Invalid("自研核心不接受关闭上游 TLS 身份校验");
                if (Boolean(map, "udp"))
                    throw Invalid("本地入口只支持 TCP，不能启用上游 UDP 转发");
                node.Username = Optional(map, "username");
                node.Password = Optional(map, "password");
                if ((node.Username == null) != (node.Password == null))
                    throw Invalid("代理节点的用户名和密码必须同时提供");
                if (node.Username != null && (node.Type == "http" && node.Username.Contains(':') ||
                    node.Type == "socks5" && (Encoding.UTF8.GetByteCount(node.Username) is < 1 or > 255 ||
                        Encoding.UTF8.GetByteCount(node.Password) is < 1 or > 255)))
                    throw Invalid("上游认证字段不符合所选协议");
            }
            else OnlyFields(map, "代理节点", "name", "type");
            nodes.Add(node.Name, node);
        }
        foreach (JsonNode entry in ReadArray(config, "proxy-groups"))
        {
            if (entry is not JsonObject map) throw Invalid("策略组必须是映射");
            OnlyFields(map, "策略组", "name", "type", "proxies");
            string name = ValidatePolicyName(Required(map, "name"));
            if (name is "DIRECT" or "REJECT" || nodes.ContainsKey(name) || groups.ContainsKey(name))
                throw Invalid("策略组名称重复或使用了保留名称");
            if (Required(map, "type") != "select")
                throw Invalid("自研核心尚未实现此策略组类型，请先明确选择一个出口");
            string[] members = ReadArray(map, "proxies").Select(item => ValidatePolicyName(Text(item, "策略组成员"))).ToArray();
            if (members.Length == 0) throw Invalid("策略组没有可选出口");
            groups.Add(name, members);
        }
        foreach (string group in groups.Keys)
            Resolve(group, new HashSet<string>(StringComparer.Ordinal));
        rules = ReadArray(config, "rules").Select(item => CompileRule(Text(item, "规则"))).ToArray();
        foreach (Rule rule in rules) Resolve(rule.Policy, new HashSet<string>(StringComparer.Ordinal));
        processApplications = rules.SelectMany(rule => ProcessNames(rule.Condition))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // 源配置只预检会影响实际选路的内容；本应用生成入口配置后，再由 Parse 和 ValidateEndpoints 校验。
    internal static void SourceValidation(string configuration) => Parse(configuration, sourceValidation: true);

    internal static NativeRoutingPlan Parse(string configuration, bool sourceValidation = false)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(configuration, documentOptions: new() { MaxDepth = 64, AllowDuplicateProperties = false })
                as JsonObject ?? throw Invalid("运行配置必须是一个对象");
        }
        catch (JsonException) { throw Invalid("运行配置 JSON 无效或含有重复字段"); }

        OnlyFields(root, "运行配置", "proxies", "proxy-groups", "rules", "proxy-providers", "rule-providers",
            "hosts", "sub-rules", "dns", "ipv6", "listeners", "mixed-port", "allow-lan", "bind-address",
            "mode", "find-process-mode", "log-level", "profile");
        foreach (string field in new[] { "proxy-providers", "rule-providers", "hosts", "sub-rules", "dns" })
            if (root.TryGetPropertyValue(field, out JsonNode value) && value is not JsonObject { Count: 0 })
                throw Invalid("自研核心尚未支持此运行配置中的提供器、子规则、主机映射或自定义 DNS");
        if (Optional(root, "mode") is not (null or "rule"))
            throw Invalid("自研核心不支持此规则模式");
        if (root["profile"] != null)
        {
            if (root["profile"] is not JsonObject profile) throw Invalid("运行配置 profile 必须是映射");
            OnlyFields(profile, "运行配置 profile", "store-selected", "store-fake-ip");
            if (Boolean(profile, "store-selected") || Boolean(profile, "store-fake-ip"))
                throw Invalid("自研核心不支持持久化策略组选项或虚拟地址");
        }
        if (sourceValidation) return new(root, null, null);

        if (Boolean(root, "allow-lan") || Optional(root, "bind-address") is not (null or "127.0.0.1") ||
            Optional(root, "find-process-mode") is not (null or "strict") ||
            Optional(root, "log-level") is not (null or "info"))
            throw Invalid("自研核心不支持此监听范围、进程模式或日志设置");
        int? defaultPort = root.ContainsKey("mixed-port") ? ReadPort(root, "mixed-port") : null;
        HashSet<int> appPorts = root.ContainsKey("listeners") ? new() : null;
        foreach (JsonNode entry in ReadArray(root, "listeners"))
        {
            if (entry is not JsonObject listener) throw Invalid("本地入口配置必须是映射");
            OnlyFields(listener, "本地入口", "type", "listen", "name", "port");
            int port = ReadPort(listener, "port");
            if (Required(listener, "type") != "mixed" || Required(listener, "listen") != "127.0.0.1" ||
                Required(listener, "name") != ProxyEndpoints.ListenerName(port) ||
                port == defaultPort || !appPorts.Add(port))
                throw Invalid("本地入口只支持已命名的 IPv4 回环混合监听");
        }
        return new(root, defaultPort, appPorts);
    }

    internal void ValidateEndpoints(ProxyEndpoints endpoints)
    {
        if (declaredDefaultPort is int port && port != endpoints.DefaultPort ||
            declaredAppPorts != null && !declaredAppPorts.SetEquals(endpoints.Applications.Values))
            throw Invalid("运行配置中的入口和实际分配的端口不一致");
    }

    private static IEnumerable<string> ProcessNames(Condition condition) =>
        (condition.Kind == "PROCESS-NAME" ? condition.Values : [])
            .Concat(condition.Children.SelectMany(ProcessNames));

    private bool BlocksIpv6(string host) => !allowIpv6 && IPAddress.TryParse(host, out var address) &&
        address.AddressFamily == AddressFamily.InterNetworkV6;

    internal bool AllowIpv6 => allowIpv6;
    internal static bool IsUniVpn(NativeRouteDecision decision) => decision.OutletType == "univpn";
    internal static bool IsDirect(NativeRouteDecision decision) => decision.OutletType == "direct";

    internal async Task<NativeRouteDecision> SelectAsync(ProxyRequest request, CancellationToken cancellation,
        string mappedApplication = null, bool udp = false)
    {
        cancellation.ThrowIfCancellationRequested();
        string process = request.Process ?? mappedApplication;
        // 按已核实的进程树归入配置的应用；不按目标域名推断应用，也不覆盖真实来源进程。
        string application = mappedApplication ?? (processApplications.Contains(request.Process)
            ? request.Process : request.ProcessAncestors.FirstOrDefault(processApplications.Contains));
        if (processApplications.Count != 0 && process == null)
            return new("REJECT", "REJECT", "无法确认来源进程，进程规则要求拒绝");

        string host = request.Host.TrimEnd('.');
        IPAddress[] resolved = null;
        async Task<bool> Match(Condition condition)
        {
            string value = condition.Values.FirstOrDefault();
            switch (condition.Kind)
            {
                case "MATCH": return true;
                case "DOMAIN": return host.Equals(value, StringComparison.OrdinalIgnoreCase);
                case "DOMAIN-SUFFIX": return host.Equals(value, StringComparison.OrdinalIgnoreCase) ||
                    host.EndsWith("." + value, StringComparison.OrdinalIgnoreCase);
                case "DOMAIN-KEYWORD": return host.Contains(value, StringComparison.OrdinalIgnoreCase);
                case "PROCESS-NAME": return string.Equals(process, value, StringComparison.OrdinalIgnoreCase) ||
                    request.ProcessAncestors.Contains(value, StringComparer.OrdinalIgnoreCase);
                case "IN-NAME": return mappedApplication != null && value == ProxyEndpoints.ListenerName(request.EntryPort);
                case "DST-PORT": return request.Port == int.Parse(value);
                case "NETWORK": return value.Equals(udp ? "udp" : "tcp", StringComparison.OrdinalIgnoreCase);
                case "IP-CIDR":
                case "IP-CIDR6":
                    IPAddress[] addresses;
                    if (request.OriginalAddress is IPAddress original) addresses = [original];
                    else if (IPAddress.TryParse(request.Host, out IPAddress literal)) addresses = [literal];
                    else if (condition.Values.Contains("no-resolve", StringComparer.OrdinalIgnoreCase)) return false;
                    else
                    {
                        if (resolved == null)
                        {
                            try
                            {
                                resolved = await CoreHostNetwork.Resolve(request.Host, allowIpv6, cancellation)
                                    .ConfigureAwait(false);
                            }
                            catch (ArgumentException error)
                            {
                                throw new InvalidDataException("规则解析的目标或地址作用域无效。", error);
                            }
                        }
                        addresses = resolved;
                    }
                    IPNetwork network = IPNetwork.Parse(value);
                    return addresses.Any(network.Contains);
                case "AND":
                    foreach (Condition child in condition.Children)
                        if (!await Match(child).ConfigureAwait(false)) return false;
                    return true;
                case "OR":
                    foreach (Condition child in condition.Children)
                        if (await Match(child).ConfigureAwait(false)) return true;
                    return false;
                case "NOT": return !await Match(condition.Children[0]).ConfigureAwait(false);
                default: throw new InvalidOperationException("规则编译契约被破坏。");
            }
        }
        foreach (Rule rule in rules)
            if (await Match(rule.Condition).ConfigureAwait(false))
            {
                string outlet = exits.GetValueOrDefault(rule.Policy, rule.Policy);
                string type = outlet switch
                {
                    "DIRECT" => "direct",
                    "REJECT" => "reject",
                    _ => nodes[outlet].Type
                };
                if (BlocksIpv6(request.DialHost) && !CanProxyDomain(request, type))
                    return new("REJECT", "REJECT", rule.Description + " · IPv6 已禁用，拒绝显式 IPv6 目标")
                        { OutletType = "reject", MappedApplication = mappedApplication, Application = application };
                return new(rule.Policy, outlet, rule.Description)
                    { OutletType = type, MappedApplication = mappedApplication, Application = application };
            }
        return new("REJECT", "REJECT", "未匹配规则，拒绝连接")
            { OutletType = "reject", MappedApplication = mappedApplication, Application = application };
    }

    internal async Task<Stream> ConnectAsync(NativeRouteDecision decision, ProxyRequest target, CancellationToken cancellation)
    {
        if (BlocksIpv6(target.DialHost) && !CanProxyDomain(target, decision.OutletType))
            throw new UnauthorizedAccessException("IPv6 已禁用，拒绝显式 IPv6 目标");
        if (decision.Outlet == "REJECT" || nodes.TryGetValue(decision.Outlet, out Node rejected) && rejected.Type == "reject")
            throw new UnauthorizedAccessException("规则拒绝连接");
        Node node = decision.Outlet == "DIRECT" ? null : nodes[decision.Outlet];
        if (node?.Type == "univpn")
            throw Invalid("UniVPN 出口必须通过 TUN 接入");
        bool direct = node == null || node.Type == "direct";
        string dialHost = direct ? target.DialHost : node.Server;
        if (BlocksIpv6(dialHost))
            throw Invalid("IPv6 已禁用，不能连接显式 IPv6 上游");
        // 节点协议仍接收原目标域名；IPv4 限制作用于本地拨号，不改变上游自己的解析。
        Socket socket;
        try
        {
            socket = direct
                ? await ConnectDirectAsync(decision, target, cancellation).ConfigureAwait(false)
                : await CoreHostNetwork.Connect(dialHost, node.Port, allowIpv6, cancellation).ConfigureAwait(false);
        }
        catch (ArgumentException error) { throw new InvalidDataException("出站目标或地址作用域无效。", error); }
        Stream stream = null;
        try
        {
            socket.NoDelay = true;
            stream = new NetworkStream(socket, ownsSocket: true);
            if (direct) return stream;
            if (node.Tls)
            {
                var tls = new SslStream(stream, leaveInnerStreamOpen: false);
                stream = tls;
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = node.ServerName,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, cancellation).ConfigureAwait(false);
            }
            // 已核验 DNS 或 TLS SNI 可经 IPv4 代理解析；其余请求仍保留原始目标。
            var peer = target.OriginalAddress == null || BlocksIpv6(target.DialHost) && CanProxyDomain(target, node.Type)
                ? target : target with { Host = target.DialHost };
            if (node.Type == "http") await ConnectHttp(stream, node, peer, cancellation).ConfigureAwait(false);
            else await ConnectSocks(stream, node, peer, cancellation).ConfigureAwait(false);
            return stream;
        }
        catch
        {
            if (stream != null) await stream.DisposeAsync().ConfigureAwait(false);
            else socket.Dispose();
            throw;
        }
    }

    private static bool CanProxyDomain(ProxyRequest target, string type) =>
        target.AllowProxyDomainResolution && (type is "http" or "socks5" or "univpn") && !IPAddress.TryParse(target.Host, out _);

    private async Task<Socket> ConnectDirectAsync(NativeRouteDecision decision, ProxyRequest target,
        CancellationToken cancellation)
    {
        try
        {
            return await CoreHostNetwork.Connect(target.DialHost, target.Port, allowIpv6, cancellation)
                .ConfigureAwait(false);
        }
        catch (SocketException error) when (allowIpv6 && target.OriginalAddress is
            { AddressFamily: AddressFamily.InterNetworkV6, IsIPv4MappedToIPv6: false } &&
            error.SocketErrorCode is SocketError.AddressFamilyNotSupported or SocketError.NetworkUnreachable or
                SocketError.HostUnreachable or SocketError.AddressNotAvailable or SocketError.ConnectionRefused or
                SocketError.TimedOut)
        {
            string ipv6Failure = error.SocketErrorCode.ToString();
            if (!target.HasTrustedDomain)
                throw new DirectIpv6UnavailableException(
                    $"IPv6 拨号失败（{ipv6Failure}），且没有可信域名可解析 IPv4 [direct_ipv6_unavailable]", error);

            // 仅在原始 IPv6 拨号失败后尝试同一 DIRECT 出口；不信任任意 HTTP Host。
            IPAddress[] alternatives;
            try
            {
                alternatives = await CoreHostNetwork.Resolve(target.Host, false, cancellation).ConfigureAwait(false);
            }
            catch (SocketException dns) when (dns.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
            {
                throw new DirectIpv6UnavailableException(
                    $"IPv6 拨号失败（{ipv6Failure}），域名没有可用的 A 记录（{dns.SocketErrorCode}） [direct_no_ipv4_alternative]",
                    new AggregateException(error, dns));
            }
            catch (Exception dns) when (dns is SocketException or IOException or InvalidDataException or TimeoutException)
            {
                string dnsFailure = dns switch
                {
                    SocketException socket => socket.SocketErrorCode.ToString(),
                    TimeoutException => "超时",
                    InvalidDataException => "响应无效",
                    _ => dns.InnerException is SocketException transport ? transport.SocketErrorCode.ToString() : "传输失败"
                };
                throw new DirectIpv6UnavailableException(
                    $"IPv6 拨号失败（{ipv6Failure}），A 记录查询失败（{dnsFailure}） [direct_ipv4_dns_failed]",
                    new AggregateException(error, dns));
            }

            SocketException failure = null;
            foreach (IPAddress address in alternatives)
            {
                // 原 IPv6 已完成选路；替代 IPv4 也必须通过原规则，不能绕过 CIDR 拒绝或改走其他出口。
                var alternative = target with { OriginalAddress = address };
                var selected = await SelectAsync(alternative, cancellation, decision.MappedApplication).ConfigureAwait(false);
                if (!IsDirect(selected) || selected.Outlet != decision.Outlet)
                    throw new UnauthorizedAccessException(
                        $"IPv6 拨号失败（{ipv6Failure}），IPv4 备选目标不符合原 DIRECT 出口规则 [direct_alternative_rejected]", error);
                try
                {
                    return await CoreHostNetwork.Connect(address.ToString(), target.Port, false, cancellation)
                        .ConfigureAwait(false);
                }
                catch (SocketException rejected) { failure = rejected; }
            }
            throw new DirectIpv6UnavailableException(
                $"IPv6 拨号失败（{ipv6Failure}），同一出口的 IPv4 备选也未连通（{failure.SocketErrorCode}） [direct_alternatives_unreachable]",
                new AggregateException(error, failure));
        }
    }

    private static async Task ConnectHttp(Stream stream, Node node, ProxyRequest target, CancellationToken cancellation)
    {
        byte[] request = HttpConnectRequest(node, target);
        try { await stream.WriteAsync(request, cancellation).ConfigureAwait(false); }
        finally { Array.Clear(request); }

        // 只消费握手响应；同一 TCP 包里的首段隧道数据必须留给转发。
        byte[] reply = new byte[16384];
        int remaining = reply.Length;
        while (true)
        {
            int length = 0;
            do
            {
                if (remaining-- == 0) throw Invalid("上游代理响应头超过限制");
                await stream.ReadExactlyAsync(reply.AsMemory(length++, 1), cancellation).ConfigureAwait(false);
            } while (length < 4 || !reply.AsSpan(length - 4, 4).SequenceEqual("\r\n\r\n"u8));

            int end = reply.AsSpan(0, length).IndexOf("\r\n"u8);
            var status = reply.AsSpan(0, end);
            if (status.Length < 12 ||
                !(status[..9].SequenceEqual("HTTP/1.1 "u8) || status[..9].SequenceEqual("HTTP/1.0 "u8)) ||
                status.Length > 12 && status[12] != (byte)' ' ||
                !Utf8Parser.TryParse(status.Slice(9, 3), out int code, out int consumed) ||
                consumed != 3 || status[9] is < (byte)'1' or > (byte)'5')
                throw Invalid("上游代理返回无效的 HTTP 状态");
            if (code is >= 200 and < 300) return;
            if (code is >= 100 and < 200 && code != 101) continue;
            throw Invalid(code == 407 ? "上游代理认证失败" :
                "上游代理拒绝连接（HTTP " + code.ToString(CultureInfo.InvariantCulture) + "）");
        }
    }

    private static byte[] HttpConnectRequest(Node node, ProxyRequest target)
    {
        string host = target.Host.Contains(':') ? "[" + target.Host + "]" : target.Host;
        string authority = host + ":" + target.Port.ToString(CultureInfo.InvariantCulture);
        byte[] prefix = Encoding.ASCII.GetBytes("CONNECT " + authority + " HTTP/1.1\r\nHost: " + authority + "\r\n");
        if (node.Username == null) return [.. prefix, 13, 10];

        int userBytes = Encoding.UTF8.GetByteCount(node.Username);
        byte[] credentials = new byte[userBytes + 1 + Encoding.UTF8.GetByteCount(node.Password)];
        try
        {
            Encoding.UTF8.GetBytes(node.Username, credentials);
            credentials[userBytes] = (byte)':';
            Encoding.UTF8.GetBytes(node.Password, credentials.AsSpan(userBytes + 1));
            ReadOnlySpan<byte> auth = "Proxy-Authorization: Basic "u8;
            int offset = prefix.Length + auth.Length;
            int encodedLength = Base64.GetMaxEncodedToUtf8Length(credentials.Length);
            byte[] request = new byte[offset + encodedLength + 4];
            prefix.CopyTo(request, 0);
            auth.CopyTo(request.AsSpan(prefix.Length));
            Base64.EncodeToUtf8(credentials, request.AsSpan(offset, encodedLength), out _, out _);
            "\r\n\r\n"u8.CopyTo(request.AsSpan(offset + encodedLength));
            return request;
        }
        finally { Array.Clear(credentials); }
    }

    private static async Task ConnectSocks(Stream stream, Node node, ProxyRequest target, CancellationToken cancellation)
    {
        bool auth = node.Username != null;
        await stream.WriteAsync(new byte[] { 5, 1, auth ? (byte)2 : (byte)0 }, cancellation).ConfigureAwait(false);
        byte[] answer = new byte[2];
        await stream.ReadExactlyAsync(answer, cancellation).ConfigureAwait(false);
        if (answer[0] != 5 || answer[1] != (auth ? 2 : 0)) throw new InvalidDataException("上游 SOCKS5 认证方式不受支持");
        if (auth)
        {
            byte[] user = Encoding.UTF8.GetBytes(node.Username);
            byte[] password = Encoding.UTF8.GetBytes(node.Password);
            byte[] credential = null;
            try
            {
                if (user.Length is < 1 or > 255 || password.Length is < 1 or > 255)
                    throw new InvalidDataException("SOCKS5 账号字段长度不受支持");
                credential = new byte[user.Length + password.Length + 3];
                credential[0] = 1;
                credential[1] = (byte)user.Length;
                user.CopyTo(credential, 2);
                credential[2 + user.Length] = (byte)password.Length;
                password.CopyTo(credential, 3 + user.Length);
                await stream.WriteAsync(credential, cancellation).ConfigureAwait(false);
            }
            finally
            {
                Array.Clear(user); Array.Clear(password);
                if (credential != null) Array.Clear(credential);
            }
            await stream.ReadExactlyAsync(answer, cancellation).ConfigureAwait(false);
            if (answer[0] != 1 || answer[1] != 0) throw new InvalidDataException("上游代理认证失败");
        }
        byte type;
        byte[] address;
        if (IPAddress.TryParse(target.Host, out IPAddress ip))
        {
            address = ip.GetAddressBytes();
            type = ip.AddressFamily == AddressFamily.InterNetwork ? (byte)1 : (byte)4;
        }
        else
        {
            byte[] host = Encoding.ASCII.GetBytes(new System.Globalization.IdnMapping().GetAscii(target.Host));
            if (host.Length is < 1 or > 255) throw new InvalidDataException("目标域名长度超出 SOCKS5 限制");
            type = 3; address = new byte[host.Length + 1]; address[0] = (byte)host.Length; host.CopyTo(address, 1);
        }
        byte[] request = new byte[address.Length + 6];
        request[0] = 5; request[1] = 1; request[2] = 0; request[3] = type;
        address.CopyTo(request, 4);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(request.Length - 2), (ushort)target.Port);
        await stream.WriteAsync(request, cancellation).ConfigureAwait(false);
        byte[] prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, cancellation).ConfigureAwait(false);
        if (prefix[0] != 5 || prefix[2] != 0 || prefix[1] != 0) throw new InvalidDataException("上游 SOCKS5 拒绝连接");
        int size;
        if (prefix[3] is 1 or 4) size = prefix[3] == 1 ? 4 : 16;
        else if (prefix[3] == 3)
        {
            await stream.ReadExactlyAsync(answer.AsMemory(0, 1), cancellation).ConfigureAwait(false);
            size = answer[0];
            if (size == 0) throw Invalid("上游 SOCKS5 返回空域名");
        }
        else throw new InvalidDataException("上游 SOCKS5 返回未知地址类型");
        await stream.ReadExactlyAsync(new byte[size + 2], cancellation).ConfigureAwait(false);
    }

    private string Resolve(string policy, HashSet<string> path)
    {
        if (policy is "DIRECT" or "REJECT" || nodes.ContainsKey(policy)) return policy;
        if (exits.TryGetValue(policy, out string exit)) return exit;
        if (!groups.TryGetValue(policy, out string[] members)) throw Invalid("规则引用了不存在的出口");
        if (path.Count >= 32 || !path.Add(policy)) throw Invalid("策略组存在循环引用或嵌套过深");
        exit = Resolve(members[0], path);
        foreach (string member in members.Skip(1)) Resolve(member, path);
        path.Remove(policy);
        exits.Add(policy, exit);
        return exit;
    }

    private Rule CompileRule(string text)
    {
        string[] parts = Split(text);
        if (parts.Length < 2) throw Invalid("规则缺少类型或出口");
        string policy = ValidatePolicyName(parts[^1]);
        Condition condition = CompileCondition(string.Join(',', parts[..^1]), 0);
        string description = condition.Kind switch
        {
            "DOMAIN-SUFFIX" => "DomainSuffix(" + condition.Values[0] + ")",
            "PROCESS-NAME" => "ProcessName(" + condition.Values[0] + ")",
            "MATCH" => "Match",
            _ => string.Join(',', parts[..^1])
        };
        return new(policy, description, condition);
    }

    private static Condition CompileCondition(string text, int depth)
    {
        if (depth > 32) throw Invalid("组合规则嵌套过深");
        text = text.Trim();
        if (text.StartsWith('(') && text.EndsWith(')')) text = text[1..^1];
        string[] parts = Split(text);
        string kind = parts[0].ToUpperInvariant();
        if (kind is "AND" or "OR" or "NOT")
        {
            if (parts.Length != 2 || !parts[1].StartsWith('(') || !parts[1].EndsWith(')')) throw Invalid("组合规则格式无效");
            Condition[] children = Split(parts[1][1..^1]).Select(child => CompileCondition(child, depth + 1)).ToArray();
            if (children.Length == 0 || kind == "NOT" && children.Length != 1) throw Invalid("组合规则条件数量无效");
            return new(kind, [], children);
        }
        string[] values = parts[1..];
        if (kind == "MATCH")
        {
            if (values.Length != 0) throw Invalid("默认规则格式无效");
        }
        else if (kind is "IP-CIDR" or "IP-CIDR6")
        {
            if (values.Length is < 1 or > 2 || values.Length == 2 && values[1] != "no-resolve" ||
                !IPNetwork.TryParse(values[0], out IPNetwork network) ||
                network.BaseAddress.AddressFamily != (kind == "IP-CIDR" ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6))
                throw Invalid("IP 网段规则格式无效");
        }
        else if (kind == "DST-PORT")
        {
            if (values.Length != 1 || !int.TryParse(values[0], out int port) || port is < 1 or > 65535)
                throw Invalid("目标端口规则格式无效");
        }
        else if (kind is "DOMAIN" or "DOMAIN-SUFFIX" or "DOMAIN-KEYWORD" or "PROCESS-NAME" or "IN-NAME" or "NETWORK")
        {
            if (values.Length != 1 || values[0].Length == 0) throw Invalid("规则匹配条件缺失");
            if (kind == "NETWORK" && !values[0].Equals("tcp", StringComparison.OrdinalIgnoreCase) &&
                !values[0].Equals("udp", StringComparison.OrdinalIgnoreCase))
                throw Invalid("自研核心只支持 TCP 和 UDP 网络规则");
            if (kind is "DOMAIN" or "DOMAIN-SUFFIX")
                values[0] = HostName(values[0]).TrimEnd('.');
            if (kind == "DOMAIN-KEYWORD" && values[0].Any(c => !char.IsAscii(c)))
                throw Invalid("域名关键词必须使用 ASCII");
        }
        else throw Invalid("自研核心尚未实现配置中的规则类型，不能忽略后启动");
        return new(kind, values, []);
    }

    private static string[] Split(string text)
    {
        var result = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth < 0) throw Invalid("规则括号不匹配");
            else if (text[i] == ',' && depth == 0) { result.Add(text[start..i].Trim()); start = i + 1; }
        }
        if (depth != 0) throw Invalid("规则括号不匹配");
        result.Add(text[start..].Trim());
        return result.ToArray();
    }

    internal static string ValidatePolicyName(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(char.IsControl) ||
            value.Contains("://", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal) ||
            value.StartsWith("http:", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("https:", StringComparison.OrdinalIgnoreCase))
            throw Invalid("代理节点或策略组名称无效，不能使用 URL、控制字符或超过 128 个字符");
        return value;
    }

    private static void OnlyFields(JsonObject map, string context, params string[] allowed)
    {
        if (map.Any(entry => !allowed.Contains(entry.Key, StringComparer.Ordinal)))
            throw Invalid(context + "含有自研核心不支持的配置项");
    }

    private static string HostName(string value)
    {
        if (IPAddress.TryParse(value, out IPAddress address)) return address.ToString();
        if (Uri.CheckHostName(value) != UriHostNameType.Dns || value.EndsWith("..", StringComparison.Ordinal))
            throw Invalid("配置中的域名或 IP 地址无效");
        try { return new IdnMapping().GetAscii(value); }
        catch (ArgumentException) { throw Invalid("配置中的域名无效"); }
    }

    private static JsonArray ReadArray(JsonObject map, string key) => !map.TryGetPropertyValue(key, out JsonNode value)
        ? [] : value as JsonArray ?? throw Invalid("配置列表字段类型无效");
    private static string Text(JsonNode value, string field) => value is JsonValue scalar && scalar.TryGetValue(out string text)
        && !string.IsNullOrWhiteSpace(text) && !text.Any(char.IsControl) ? text : throw Invalid(field + "必须是非空文本");
    private static string Required(JsonObject map, string key) => Text(map[key], key);
    private static string Optional(JsonObject map, string key) => map[key] == null ? null :
        map[key] is JsonValue value && value.TryGetValue(out string text) && !text.Any(char.IsControl)
            ? text : throw Invalid("配置文本字段类型无效");
    private static bool Boolean(JsonObject map, string key) => map[key] == null ? false :
        map[key] is JsonValue value && value.TryGetValue(out bool flag) ? flag : throw Invalid("配置布尔字段类型无效");
    private static int ReadPort(JsonObject map, string key) => map[key] is JsonValue value && value.TryGetValue(out int port)
        && port is > 0 and <= 65535 ? port : throw Invalid("代理节点端口无效");
    private static InvalidDataException Invalid(string message) => new(message + "。");
}
