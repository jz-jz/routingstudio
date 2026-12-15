using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace RoutingStudio;

internal static class NativeRoutingPlanTest
{
    const string Login = "local-test-user";
    const string Secret = "local-test-secret";
    const string Prefix = "HTTP/1.1 ";
    static readonly string Basic = Convert.ToBase64String(Encoding.UTF8.GetBytes(Login + ":" + Secret));

    static async Task Main(string[] args)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        if (args.SequenceEqual(new[] { "--source-validation" }))
        {
            await ValidateAsync(token);
            return;
        }
        if (args.SequenceEqual(new[] { "--unattributed" }))
        {
            await UnattributedAsync(token);
            return;
        }
        if (args.SequenceEqual(new[] { "--ipv4-only" }))
        {
            await ValidateAsync(token);
            await RunIpv4OnlyAsync(token);
            return;
        }
        if (args.SequenceEqual(new[] { "--univpn-domain" }))
        {
            await UniVpnDomainAsync(token);
            return;
        }
        if (args.SequenceEqual(new[] { "--transparent" }))
        {
            await ValidateAsync(token);
            await RunIpv4OnlyAsync(token);
            await TransparentAsync(token);
            return;
        }
        if (args.SequenceEqual(new[] { "--udp-relay" }))
        {
            await UdpRelayAsync(token);
            return;
        }
        if (args.SequenceEqual(new[] { "--original-address" }))
        {
            await OriginalDestinationAsync(token);
            await UdpRelayAsync(token);
            return;
        }
        await ConnectionSnapshotAsync(token);
        await ValidateAsync(token);
        await UniVpnDomainAsync(token);
        await RunIpv4OnlyAsync(token);
        await OriginalDestinationAsync(token);
        await DirectIpv6AlternativeAsync(token);
        await ApplicationProxyAsync(token);
        await ApplicationEntryIdentityAsync(token);
        await ApplicationFamilyIdentityAsync(token);
        await TransparentAsync(token);
        await UdpRelayAsync(token);
        await PolicySelectionAsync(token);
        await RunEngineAsync(token);
        await ObserverFaultAsync(token);
        Console.WriteLine("PASS: native plan, authenticated upstreams, reload, retired cancellation and observer failure.");
    }

    internal static async Task ConnectionSnapshotAsync(CancellationToken token)
    {
        using var engine = new ProxyEngine(Endpoints(1080));
        var first = new ProxyRequest("first.invalid", 443, "old.exe", 0)
            { FlowId = Guid.NewGuid(), ProcessAncestors = ["OLD.exe", "parent.exe"] };
        var decision = new NativeRouteDecision("A", "node", "Match") { Application = "Old.exe" };
        engine.ObserveRawPacket(first, decision, 1);
        var before = (await engine.ReadConnectionsAsync(token)).Single();
        var other = new NativeRouteDecision("DIRECT", "DIRECT", "Match");
        for (int i = 1; i <= 200; i++)
            engine.ObserveRawPacket(new ProxyRequest($"{i}.invalid", 443, "other.exe", 0)
                { FlowId = Guid.NewGuid() }, other, 1);
        engine.ObserveRawPacket(first, decision, 2);
        var recent = await engine.ReadConnectionsAsync(token);
        Check(recent.Select(row => row.host).SequenceEqual(Enumerable.Range(1, 200).Reverse().Select(i => $"{i}.invalid")),
            "实时列表只展示最近 200 条，旧连接更新流量不会插队");
        var midnight = ProxyEngine.RecentConnections([before with { startedAt = "23:59:59" },
            recent[1] with { startedAt = "00:00:00" }, recent[0] with { startedAt = "00:00:00" }]);
        Check(midnight.Select(row => row.host).SequenceEqual(["200.invalid", "199.invalid", "first.invalid"]),
            "跨午夜与同秒的连接按起始顺序展示");
        var json = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(midnight[0])).AsObject();
        Check(json["startedAt"].GetValue<string>() == "00:00:00" && !json.ContainsKey("StartOrder"),
            "序号仅供内部排序，连接时间展示格式不变");
        var outlets = engine.ReadApplicationOutlets(["old.exe", "OLD.exe", "parent.exe", "other.exe", "empty.exe"]);
        Check(outlets["OLD.exe"].SequenceEqual(["A[node]"]) && outlets["parent.exe"].SequenceEqual(["A[node]"]) &&
            outlets["other.exe"].Count == 200 && outlets["empty.exe"].Count == 0,
            "诊断包括展示范围外的连接，同一应用只计一次，并保留祖先进程归属");
    }

    static async Task ApplicationFamilyIdentityAsync(CancellationToken token)
    {
        var endpoints = Endpoints(ProxyEngine.AvailablePorts(1, new HashSet<int>())[0]);
        var plan = HotCorePlan.Parse("""
            {"ipv6":false,"rules":["PROCESS-NAME,OfficeClient.exe,DIRECT","MATCH,REJECT"]}
            """, endpoints);
        foreach (string child in new[] { "renderer.exe", "network-service.exe" })
        {
            var request = new ProxyRequest("shared-target.invalid", 443, child, 0)
                { ProcessAncestors = ["worker.exe", "OfficeClient.exe"] };
            var decision = await plan.SelectAsync(request, token);
            Check(decision.Outlet == "DIRECT" && decision.Application == "OfficeClient.exe" &&
                request.Process == child && decision.MappedApplication == null,
                "默认接入按进程树把不同子进程归为同一应用，无需应用专用端口");
            var rejected = await plan.SelectAsync(request with { Host = "::1" }, token);
            Check(rejected.OutletType == "reject" && rejected.Application == "OfficeClient.exe",
                "IPv6 拒绝记录保留所属应用");
        }
        var unrelated = await plan.SelectAsync(new("shared-target.invalid", 443, "other.exe", 0), token);
        Check(unrelated.Outlet == "REJECT" && unrelated.Application == null,
            "其他应用访问相同目标不冒认来源和出口");
        var compound = HotCorePlan.Parse("""
            {"rules":["AND,((OR,((PROCESS-NAME,OfficeClient.exe),(PROCESS-NAME,MeetingClient.exe))),(DST-PORT,443)),DIRECT","MATCH,REJECT"]}
            """, endpoints);
        var meeting = await compound.SelectAsync(new("shared-target.invalid", 443, "child.exe", 0)
            { ProcessAncestors = ["MeetingClient.exe"] }, token);
        Check(meeting.Application == "MeetingClient.exe" && meeting.Outlet == "DIRECT",
            "导入的嵌套进程规则也保留同一应用归属");
        Console.WriteLine("PASS: application families share identity through the default entry, nested rules and rejection.");
    }

    static async Task ApplicationEntryIdentityAsync(CancellationToken token)
    {
        using var firstExit = Server();
        using var secondExit = Server();
        using var socks = Server();
        int[] ports = ProxyEngine.AvailablePorts(3, new HashSet<int>());
        using var engine = new ProxyEngine(Endpoints(ports[0], ("office-client.exe", ports[1]), ("meeting-client.exe", ports[2])));
        await engine.SubmitAsync(Configuration(firstExit, secondExit, socks,
            $"IN-NAME,{ProxyEndpoints.ListenerName(ports[1])},A",
            $"IN-NAME,{ProxyEndpoints.ListenerName(ports[2])},B", "MATCH,REJECT"), false, token);
        using var first = await ConnectViaHttpAsync(ports[1], firstExit, "shared-target.invalid", true, token, prefetch: false);
        using var second = await ConnectViaHttpAsync(ports[2], secondExit, "shared-target.invalid", false, token, prefetch: false);
        var connections = await engine.ReadConnectionsAsync(token);
        Check(connections.Any(item => item.application == "office-client.exe" && item.outlet == "A") &&
            connections.Any(item => item.application == "meeting-client.exe" && item.outlet == "B"),
            "相同目标经不同应用入口仍分别保留配置应用和各自出口，不按域名猜归属");
        Check(connections.All(item => item.process == Path.GetFileName(Environment.ProcessPath)),
            "应用入口身份不能覆盖实际来源进程");
        var ipv6Rejected = await NativeRoutingPlan.Parse("""{"ipv6":false,"rules":["MATCH,DIRECT"]}""")
            .SelectAsync(new("::1", 443, "actual-middle.exe", ports[1]), token, "office-client.exe");
        Check(ipv6Rejected.OutletType == "reject" && ipv6Rejected.MappedApplication == "office-client.exe",
            "IPv6 失败也必须保留入口应用身份，不能从应用筛选中消失");
        var records = new List<ConnectionRecord>();
        while (engine.TryReadConnection(out var record)) records.Add(record);
        Check(records.Any(item => item.Application == "office-client.exe") &&
            records.Any(item => item.Application == "meeting-client.exe"),
            "实时连接和连接记录都保留应用入口身份");
        using var shared = await ClientAsync(ports[0], token);
        await SendAsync(shared.GetStream(), "CONNECT shared-target.invalid:443 HTTP/1.1\r\nHost: shared-target.invalid:443\r\n\r\n", token);
        await ExpectStatusAsync(shared.GetStream(), 403, token);
        Check(!firstExit.Pending() && !secondExit.Pending(), "默认入口不能冒认任何应用入口身份");
        Console.WriteLine("PASS: two application entries keep distinct policies and identity for the same target, actual process preserved.");
    }

    static async Task UniVpnDomainAsync(CancellationToken token)
    {
        var gateway = new UniVpnGateway("vpn.example.test", 443, "user");
        var profile = Profile.ForUniVpn([gateway]);
        string policy = Profile.UniVpnPolicy(gateway);
        int[] ports = ProxyEngine.AvailablePorts(3, new HashSet<int>());
        var endpoints = new ProxyEndpoints(ports[0], ports[1], new() { ["selected.exe"] = ports[2] });
        var ipv6 = new ProxyRequest("dual.example.test", 443, "selected.exe", 0, IPAddress.Parse("2001:db8::42"))
            { AllowProxyDomainResolution = true };
        var defaultPlan = NativeRoutingPlan.Parse(await profile.RuntimeConfigAsync([], endpoints, token));
        Check((await defaultPlan.SelectAsync(ipv6, token)).Outlet == "DIRECT",
            "导入 UniVPN 只增加可选出口，不产生全局 VPN 规则");
        var rules = new[] { new RouteRule(RuleKind.Application, "selected.exe", "", policy) };
        string configuration = await profile.RuntimeConfigAsync(rules, endpoints, token);
        var plan = NativeRoutingPlan.Parse(configuration);
        Check(NativeRoutingPlan.IsUniVpn(await plan.SelectAsync(ipv6, token)) &&
            (await plan.SelectAsync(ipv6 with { Process = "other.exe" }, token)).Outlet == "DIRECT",
            "仅指定应用使用 UniVPN，其余应用保留默认直连");
        var ipv4Only = JsonNode.Parse(configuration).AsObject();
        ipv4Only["ipv6"] = false;
        Check(NativeRoutingPlan.IsUniVpn(await NativeRoutingPlan.Parse(ipv4Only.ToJsonString()).SelectAsync(ipv6, token)),
            "IPv4 UniVPN 可使用可信域名，不因缓存 IPv6 地址而错误拒绝双栈站点");
        Check(ipv6.UniVpnDialHost == ipv6.Host &&
            ipv6.WithSniffedHost("DUAL.EXAMPLE.TEST.", false).UniVpnDialHost == "DUAL.EXAMPLE.TEST." &&
            ipv6.WithSniffedHost("different.example.test", false).UniVpnDialHost == ipv6.OriginalAddress.ToString() &&
            ipv6.WithSniffedHost("sni.example.test", true).UniVpnDialHost == "sni.example.test",
            "可信 DNS/SNI 域名可选择 A 记录，未核验 HTTP Host 不能替换原目标");
        Check((ipv6 with { OriginalAddress = IPAddress.Parse("192.0.2.42") }).UniVpnDialHost == "192.0.2.42" &&
            (ipv6 with { AllowProxyDomainResolution = false }).UniVpnDialHost == "2001:db8::42",
            "IPv4 目标保持原地址，无可信域名的 IPv6 不伪造目标");
        var blocked = JsonNode.Parse(configuration).AsObject();
        ((JsonArray)blocked["rules"]).Insert(0, "IP-CIDR6,2001:db8::/32,REJECT");
        Check((await NativeRoutingPlan.Parse(blocked.ToJsonString()).SelectAsync(ipv6, token)).Outlet == "REJECT",
            "域名转 IPv4 仍先执行原始 IPv6 CIDR 拒绝规则");
        try
        {
            await UniVpnPacketOutlet.ResolveIpv4Async("2001:db8::42", token);
            throw new Exception("纯 IPv6 字面目标被 IPv4 UniVPN 接受");
        }
        catch (UniVpnIpv4TargetException error) when (error.Message.Contains("univpn_ipv6_unsupported")) { }

        using var downstream = Server();
        using var engine = new ProxyEngine(endpoints);
        await engine.SubmitAsync(configuration, false, token);
        engine.UniVpnConnect = (_, _, _) => Task.FromException<Stream>(new UniVpnIpv4TargetException(
            "目标无可用 A 记录 [univpn_no_a_record]"));
        using (var client = await ClientAsync(Port(downstream), token))
        using (var accepted = await downstream.AcceptTcpClientAsync(token))
        {
            try { await engine.RelayTcpAsync(accepted.GetStream(), ipv6, token); throw new Exception("失败出口被伪装为成功"); }
            catch (UniVpnIpv4TargetException) { }
        }
        var failures = new List<RuntimeLog>();
        while (engine.TryReadLog(out var log))
            if (log.message.Contains("univpn_no_a_record")) failures.Add(log);
        Check(failures.Count == 1 && failures[0].host == ipv6.Host && failures[0].process == "selected.exe",
            "同一 TCP 出口故障只记录一次，并保留可操作错误码与快捷规则元数据");

        foreach (bool certificatePending in new[] { true, false })
        {
            var unavailable = new UniVpnOutletUnavailableException(certificatePending);
            engine.UniVpnConnect = (_, _, _) => Task.FromException<Stream>(
                new UniVpnOutletUnavailableException(certificatePending));
            using (var transparent = await ClientAsync(Port(downstream), token))
            using (var accepted = await downstream.AcceptTcpClientAsync(token))
            {
                try
                {
                    await engine.RelayTcpAsync(accepted.GetStream(), ipv6, token);
                    throw new Exception("不可用 UniVPN 出口接受了透明 TCP");
                }
                catch (UniVpnOutletUnavailableException expected) when (expected.CertificatePending == certificatePending) { }
            }

            var udp = ipv6 with { Host = "blocked-udp.invalid", OriginalAddress = IPAddress.Parse("192.0.2.42"),
                HasRawPackets = true, FlowId = Guid.NewGuid() };
            var udpDecision = await engine.SelectPacketAsync(udp, udp: true, token);
            Check(engine.IsUniVpn(udpDecision), "原始 UDP 命中与 TCP 相同的 UniVPN 出口");
            engine.RecordRawUniVpnUnavailable(udp, udpDecision, unavailable);

            using (var http = await ClientAsync(ports[2], token))
            {
                Stream wire = http.GetStream();
                await SendAsync(wire, "CONNECT blocked-http.invalid:443 HTTP/1.1\r\nHost: blocked-http.invalid:443\r\n\r\n", token);
                await ExpectStatusAsync(wire, 502, token);
                Check(await EofAsync(wire, token), "本地 HTTP 拒绝后关闭连接");
            }
            using (var socks = await ClientAsync(ports[2], token))
            {
                Stream wire = socks.GetStream();
                await wire.WriteAsync(new byte[] { 5, 1, 0 }, token);
                Check((await BytesAsync(wire, 2, token)).SequenceEqual(new byte[] { 5, 0 }), "本地 SOCKS 方法协商成功");
                await SocksRequestAsync(wire, "blocked-socks.invalid", token);
                Check((await BytesAsync(wire, 10, token))[1] == 1 && await EofAsync(wire, token),
                    "本地 SOCKS 拒绝不可用出口并关闭连接");
            }
        }

        await engine.StopProcessAsync();
        var warnings = new List<RuntimeLog>();
        while (engine.TryReadLog(out var log))
            if (log.level == "warning" && !log.message.StartsWith("无法确认来源进程：", StringComparison.Ordinal))
                warnings.Add(log);
        var records = new List<ConnectionRecord>();
        while (engine.TryReadConnection(out var record))
            records.Add(record);
        Check(warnings.Count == 2 &&
            warnings.Count(log => log.message.Contains("证书待确认", StringComparison.Ordinal)) == 1 &&
            warnings.Count(log => log.message.Contains("账号未认证", StringComparison.Ordinal)) == 1,
            "每个出口状态在透明 TCP/UDP、本地 HTTP/SOCKS 间仅提示一次。" +
            string.Join(" / ", warnings.Select(log => log.message)));
        foreach (bool certificatePending in new[] { true, false })
        {
            var reason = new UniVpnOutletUnavailableException(certificatePending).Message;
            var affected = records.Where(record => record.Problem == reason).ToArray();
            Check(affected.Length == 4 && affected.All(record => record.CertificatePending == certificatePending) &&
                affected.Select(record => record.Host).ToHashSet().SetEquals(
                    [ipv6.Host, "blocked-udp.invalid", "blocked-http.invalid", "blocked-socks.invalid"]) &&
                affected.Single(record => record.Network == "udp").Host == "blocked-udp.invalid",
                "四个入口的记录均保留目标、协议和实际失败原因");
        }

        if (Socket.OSSupportsIPv6)
        {
            using var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
            listener.Start();
            var direct = new ProxyRequest("::1", Port(listener), "other.exe", 0, IPAddress.IPv6Loopback);
            await using var stream = await defaultPlan.ConnectAsync(await defaultPlan.SelectAsync(direct, token), direct, token);
            using var peer = await listener.AcceptTcpClientAsync(token);
            await SendAsync(stream, "v6", token);
            Check(await TextAsync(peer.GetStream(), 2, token) == "v6", "UniVPN 导入不限制其他出口的真实 IPv6 连接");
        }

        string file = Path.Combine(AppContext.BaseDirectory, "ipv6-source.yml");
        const string yaml = "ipv6: false\nrules:\n  - MATCH,DIRECT\n";
        File.WriteAllText(file, yaml, new UTF8Encoding(false));
        var imported = new Profile(file, "ipv6-override");
        Check(imported.ConfiguredIpv6 == false &&
            !NativeRoutingPlan.Parse(await imported.RuntimeConfigAsync([], endpoints, token)).AllowIpv6 &&
            NativeRoutingPlan.Parse(await imported.RuntimeConfigAsync([], endpoints, token, enableIpv6: true)).AllowIpv6 &&
            File.ReadAllText(file, Encoding.UTF8) == yaml,
            "工作区可显式启用 IPv6，跟随模式仍尊重配置且不改原文件");
        var settings = new WorkspaceSettings(file + ".json");
        settings.SetIpv6Enabled(true);
        settings.SetAutomaticUpdate(true);
        Check(new WorkspaceSettings(file + ".json").EnableIpv6 == true,
            "IPv6 选择持久化且其他设置保存不会丢失它");
        settings.SetIpv6Enabled(null);
        Check(new WorkspaceSettings(file + ".json").EnableIpv6 == null, "可恢复跟随导入配置");
    }

    static async Task ValidateAsync(CancellationToken token)
    {
        foreach (string json in new[]
        {
            """{"rules":["RULE-SET,blocked,REJECT","MATCH,DIRECT"]}""",
            """{"rules":["OR,((DOMAIN,site.invalid),(GEOIP,CN)),REJECT","MATCH,DIRECT"]}""",
            """{"rules":["NETWORK,icmp,REJECT","MATCH,DIRECT"]}""",
            """{"rules":[],"rules":["MATCH,DIRECT"]}""",
            """{"rule-providers":[],"rules":["MATCH,DIRECT"]}""",
            """{"dns":{"enable":true},"rules":["MATCH,DIRECT"]}""",
            """{"mode":"global","rules":["MATCH,DIRECT"]}""",
            """{"ipv6":"false","rules":["MATCH,DIRECT"]}""",
            """{"ipv6":null,"rules":["MATCH,DIRECT"]}""",
            """{"proxies":[{"name":"X","type":"wireguard"}],"rules":["MATCH,DIRECT"]}""",
            """{"proxies":[{"name":"X","type":"univpn","server":"127.0.0.1"}],"rules":["MATCH,X"]}""",
            """{"proxies":[{"name":"X","type":"http","server":"127.0.0.1","port":80,"dialer-proxy":"Y"}]}""",
            """{"proxy-groups":[{"name":"a","type":"select","proxies":["DIRECT","b"]},{"name":"b","type":"select","proxies":["DIRECT","a"]}]}"""
        })
        {
            try { NativeRoutingPlan.Parse(json); throw new Exception("unsupported configuration accepted"); }
            catch (InvalidDataException) { }
            try { NativeRoutingPlan.SourceValidation(json); throw new Exception("unsupported source configuration accepted"); }
            catch (InvalidDataException) { }
        }

        const string source = """
            {"ipv6":false,"proxies":[{"name":"secure","type":"http","server":"upstream.invalid","port":443,"tls":true}],
             "rules":["PROCESS-NAME,curl.exe,secure","MATCH,DIRECT"]}
            """;
        NativeRoutingPlan.SourceValidation(source);
        var sourcePlan = NativeRoutingPlan.Parse(source, sourceValidation: true);
        Check((await sourcePlan.SelectAsync(new ProxyRequest("::1", 443, "curl.exe", 8080), token)).Outlet == "REJECT",
            "source preflight preserves IPv4-only policy");
        string foreignIngress = source[..^1] + """
            ,"mixed-port":7890,"allow-lan":true,"bind-address":"*","listeners":[
              {"name":"source-only","type":"http","listen":"0.0.0.0","port":7891}]}
            """;
        NativeRoutingPlan.SourceValidation(foreignIngress);
        try { NativeRoutingPlan.Parse(foreignIngress); throw new Exception("foreign ingress accepted as runtime configuration"); }
        catch (InvalidDataException) { }

        const string config = """
            {"rules":["DOMAIN,site.invalid,DIRECT","NOT,((PROCESS-NAME,myapp.exe)),DIRECT","MATCH,DIRECT"]}
            """;
        var plan = NativeRoutingPlan.Parse(config);
        var request = new ProxyRequest("site.invalid.", 443, null, 8080);
        Check((await plan.SelectAsync(request, token)).Outlet == "REJECT", "missing process before first matching rule");
        Check((await plan.SelectAsync(request, token, "myapp.exe")).Outlet == "DIRECT", "known app entry allows evaluation");
        plan = NativeRoutingPlan.Parse("""{"rules":["PROCESS-NAME,myapp.exe,DIRECT","MATCH,REJECT"]}""");
        Check((await plan.SelectAsync(request, token, "myapp.exe")).Outlet == "DIRECT", "mapped application matches when process unavailable");
        Check((await plan.SelectAsync(request with { Process = "other.exe" }, token, "myapp.exe")).Outlet == "REJECT",
            "actual process takes precedence over app entry mapping");
        Check((await NativeRoutingPlan.Parse("{}").SelectAsync(request, token)).Outlet == "REJECT", "no rule matches");
        plan = NativeRoutingPlan.Parse("""{"rules":["DOMAIN,bücher.invalid,REJECT","MATCH,DIRECT"]}""");
        Check((await plan.SelectAsync(request with { Host = "xn--bcher-kva.invalid." }, token)).Outlet == "REJECT",
            "IDN and trailing dot cannot bypass a domain rule");
        using var engine = new ProxyEngine(Endpoints(18081));
        try
        {
            await engine.SubmitAsync("""{"mixed-port":18082}""", true, token);
            throw new Exception("configuration claimed a different listener");
        }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS: unsupported configuration rejects and unidentified default process fails closed");
    }

    static async Task RunIpv4OnlyAsync(CancellationToken token)
    {
        using var origin4 = Server();
        using var origin6 = new TcpListener(IPAddress.IPv6Loopback, 0);
        origin6.Start();
        using var upstream = Server();
        int port = ProxyEngine.AvailablePorts(1, new HashSet<int>())[0];
        using var engine = new ProxyEngine(Endpoints(port));
        string config = new JsonObject
        {
            ["ipv6"] = false,
            ["proxies"] = new JsonArray(
                new JsonObject { ["name"] = "A", ["type"] = "http", ["server"] = "localhost", ["port"] = Port(upstream) },
                new JsonObject { ["name"] = "A6", ["type"] = "http", ["server"] = "::1", ["port"] = Port(origin6) }),
            ["rules"] = new JsonArray("DOMAIN,remote.invalid,A", "DOMAIN,node-ipv6.invalid,A6",
                "IP-CIDR6,::1/128,REJECT", "IP-CIDR,127.0.0.1/32,DIRECT", "MATCH,REJECT")
        }.ToJsonString();
        Check(await engine.SubmitAsync(config, false, token), "IPv4-only plan starts");

        using (var client = await ClientAsync(port, token))
        {
            string authority = $"localhost:{Port(origin4)}";
            await SendAsync(client.GetStream(), $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n", token);
            using var origin = await origin4.AcceptTcpClientAsync(token);
            await ExpectStatusAsync(client.GetStream(), 200, token);
            await SendAsync(origin.GetStream(), "4", token);
            Check(await TextAsync(client.GetStream(), 1, token) == "4", "local DNS and DIRECT dial over IPv4");
        }

        using (var tunnel = await ConnectViaHttpAsync(port, upstream, "remote.invalid", authenticated: false, token))
            Check(((IPEndPoint)tunnel.Peer.Client.RemoteEndPoint).Address.Equals(IPAddress.Loopback),
                "node host resolves over IPv4 and the remote CONNECT target retains its domain");

        foreach (string authority in new[] { $"[::1]:{Port(origin6)}", $"[::ffff:127.0.0.1]:{Port(origin4)}" })
        {
            using var client = await ClientAsync(port, token);
            await SendAsync(client.GetStream(), $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n", token);
            await ExpectStatusAsync(client.GetStream(), 403, token);
        }
        using (var client = await ClientAsync(port, token))
        {
            var wire = client.GetStream();
            await SendAsync(wire, "CONNECT node-ipv6.invalid:443 HTTP/1.1\r\nHost: node-ipv6.invalid:443\r\n\r\n", token);
            await ExpectStatusAsync(wire, 502, token);
        }
        Check(!origin6.Pending() && !origin4.Pending() && !upstream.Pending(), "disabled IPv6 did not dial or fall back");

        await engine.ReloadAsync("""{"ipv6":true,"rules":["MATCH,DIRECT"]}""", Endpoints(port), token, token);
        using (var client = await ClientAsync(port, token))
        {
            string authority = $"[::1]:{Port(origin6)}";
            await SendAsync(client.GetStream(), $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n", token);
            using var origin = await origin6.AcceptTcpClientAsync(token);
            await ExpectStatusAsync(client.GetStream(), 200, token);
            await SendAsync(origin.GetStream(), "6", token);
            Check(await TextAsync(client.GetStream(), 1, token) == "6", "explicit IPv6 remains usable when enabled");
        }
        Console.WriteLine("PASS: IPv4-only local DNS and egress, blocked literal IPv6, unchanged upstream domain, IPv6 re-enabled.");
    }

    static async Task UnattributedAsync(CancellationToken token)
    {
        // 在系统 TCP 表拒绝访问的沙箱里验证；实际套接字来源仍应留空。
        using var a = Server();
        using var b = Server();
        using var socks = Server();
        int[] ports = ProxyEngine.AvailablePorts(2, new HashSet<int>());
        using var engine = new ProxyEngine(Endpoints(ports[0], ("mapped.exe", ports[1])));
        await engine.SubmitAsync(Configuration(a, b, socks, "PROCESS-NAME,mapped.exe,A", "MATCH,DIRECT"), false, token);
        string authority = $"127.0.0.1:{Port(a)}";
        string request = $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n";
        using (var shared = await ClientAsync(ports[0], token))
        {
            await SendAsync(shared.GetStream(), request, token);
            await ExpectStatusAsync(shared.GetStream(), 403, token);
        }
        Check(!a.Pending(), "unknown default process did not use DIRECT");

        using var mapped = await ClientAsync(ports[1], token);
        await SendAsync(mapped.GetStream(), request, token);
        using var upstream = await a.AcceptTcpClientAsync(token);
        await VerifyUpstreamHttpAsync(upstream.GetStream(), authority, authenticated: true, token);
        await SendAsync(upstream.GetStream(), Prefix + "200 OK\r\n\r\n", token);
        await ExpectStatusAsync(mapped.GetStream(), 200, token);
        var active = (await engine.ReadConnectionsAsync(token)).Single();
        Check(active.process == null && active.outlet == "A" && active.matchedRule == "ProcessName(mapped.exe)",
            "mapped application routes without claiming a false source process");
        Console.WriteLine("PASS: real unknown-process default denied; known app entry uses A and reports null process.");
    }

    static async Task TransparentAsync(CancellationToken token)
    {
        const string config = """
            {"proxies":[{"name":"raw","type":"univpn"}],
             "rules":["DOMAIN,raw.invalid,raw","NETWORK,udp,DIRECT","MATCH,REJECT"]}
            """;
        var raw = new ProxyRequest("raw.invalid", 443, null, 0);
        var plan = NativeRoutingPlan.Parse(config);
        var decision = await plan.SelectAsync(raw, token);
        Check(NativeRoutingPlan.IsUniVpn(decision), "UniVPN node is selected");
        try
        {
            await using var ignored = await plan.ConnectAsync(decision, raw, token);
            throw new Exception("native plan directly dialed a UniVPN node");
        }
        catch (InvalidDataException error) when (error.Message.Contains("TUN")) { }

        using var callbackOrigin = Server();
        using var relayIngress = Server();
        using var udpOrigin = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var udpTarget = new ProxyRequest("127.0.0.1", ((IPEndPoint)udpOrigin.Client.LocalEndPoint).Port, null, 0);
        int port = ProxyEngine.AvailablePorts(1, new HashSet<int>())[0];
        using var engine = new ProxyEngine(Endpoints(port));
        await engine.SubmitAsync(config, false, token);
        using (var client = await ClientAsync(port, token))
        {
            await SendAsync(client.GetStream(), "CONNECT raw.invalid:443 HTTP/1.1\r\nHost: raw.invalid:443\r\n\r\n", token);
            await ExpectStatusAsync(client.GetStream(), 502, token);
        }

        int callbackCount = 0;
        engine.UniVpnConnect = async (selected, request, ct) =>
        {
            Check(engine.IsUniVpn(selected) && request.Host == raw.Host && request.Port == raw.Port,
                "callback retains route and target");
            Interlocked.Increment(ref callbackCount);
            return (await ClientAsync(Port(callbackOrigin), ct)).GetStream();
        };
        using (var client = await ClientAsync(port, token))
        {
            await SendAsync(client.GetStream(), "CONNECT raw.invalid:443 HTTP/1.1\r\nHost: raw.invalid:443\r\n\r\n", token);
            using var peer = await callbackOrigin.AcceptTcpClientAsync(token);
            await ExpectStatusAsync(client.GetStream(), 200, token);
            await SendAsync(peer.GetStream(), "callback", token);
            Check(await TextAsync(client.GetStream(), 8, token) == "callback", "HTTP listener uses UniVPN callback stream");
        }

        var selection = await engine.SelectPacketAsync(raw, udp: false, token);
        var udpSelection = await engine.SelectPacketAsync(udpTarget, udp: true, token);
        Check(engine.IsUniVpn(selection) && NativeRoutingPlan.IsDirect(udpSelection) &&
            (await engine.SelectPacketAsync(udpTarget, udp: false, token)).Outlet == "REJECT",
            "packet classification and NETWORK protocol rules");
        try
        {
            await engine.RelayUdpAsync(raw, new byte[] { 1 }, token);
            throw new Exception("UDP fell back to TCP or DIRECT");
        }
        catch (InvalidDataException error) when (error.Message.Contains("不支持 UDP")) { }
        Check(Volatile.Read(ref callbackCount) == 1, "UDP did not invoke the UniVPN callback");

        await engine.ReloadAsync("""{"rules":["MATCH,REJECT"]}""", Endpoints(port), token, token);
        using (var client = await ClientAsync(Port(relayIngress), token))
        using (var downstream = await relayIngress.AcceptTcpClientAsync(token))
        {
            var relay = engine.RelayTcpAsync(downstream.GetStream(), raw, token, selection);
            using var peer = await callbackOrigin.AcceptTcpClientAsync(token);
            var clientWire = client.GetStream();
            var peerWire = peer.GetStream();
            await SendAsync(clientWire, "up", token);
            Check(await TextAsync(peerWire, 2, token) == "up", "transparent data goes to the selected outlet");
            client.Client.Shutdown(SocketShutdown.Send);
            Check(await EofAsync(peerWire, token), "transparent upload FIN");
            await SendAsync(peerWire, "down", token);
            Check(await TextAsync(clientWire, 4, token) == "down", "transparent download after upload FIN");
            while (!(await engine.ReadConnectionsAsync(token)).Any(entry => entry.network == "tcp" &&
                entry.target == "raw.invalid:443" && entry.upload == 2 && entry.download == 4))
                await Task.Delay(5, token);
            peer.Client.Shutdown(SocketShutdown.Send);
            Check(await EofAsync(clientWire, token), "transparent download FIN");
            await relay.WaitAsync(token);
        }

        var exchange = engine.RelayUdpAsync(udpTarget, new byte[] { 1, 2, 3 }, token, udpSelection);
        var packet = await udpOrigin.ReceiveAsync(token);
        Check(packet.Buffer.SequenceEqual(new byte[] { 1, 2, 3 }), "single UDP request reached destination");
        using (var unrelated = new UdpClient(AddressFamily.InterNetwork))
            await unrelated.SendAsync(new byte[] { 9 }.AsMemory(), packet.RemoteEndPoint, token);
        await udpOrigin.SendAsync(new byte[] { 4, 5 }.AsMemory(), packet.RemoteEndPoint, token);
        Check((await exchange).SequenceEqual(new byte[] { 4, 5 }), "UDP accepted only the selected peer's reply");

        using (var client = new HttpClient(ExitIpDetection.CreateHandler(0)))
        {
            var request = client.GetStringAsync($"http://localhost:{Port(relayIngress)}/", token);
            using var peer = await relayIngress.AcceptTcpClientAsync(token);
            Check((await HeaderAsync(peer.GetStream(), token)).StartsWith("GET / HTTP/1.1\r\n"), "exit probe uses direct callback");
            await SendAsync(peer.GetStream(), Prefix + "200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK", token);
            Check(await request == "OK", "exit probe handler returned the loopback HTTP body");
        }

        // 客户端主动 RST 属于正常关闭：只保留连接记录，不写故障告警。
        using (var resetClient = await ClientAsync(Port(relayIngress), token))
        using (var resetDownstream = await relayIngress.AcceptTcpClientAsync(token))
        {
            var resetRelay = engine.RelayTcpAsync(resetDownstream.GetStream(), raw, token, selection);
            using var resetPeer = await callbackOrigin.AcceptTcpClientAsync(token);
            await SendAsync(resetClient.GetStream(), "hello", token);
            Check(await TextAsync(resetPeer.GetStream(), 5, token) == "hello", "客户端关闭前数据已到达出口");
            resetClient.Client.LingerState = new LingerOption(true, 0);
            resetClient.Client.Close(0);
            try { await resetRelay.WaitAsync(token); }
            catch (IOException) { }
        }
        var closeLogs = new List<RuntimeLog>();
        while (engine.TryReadLog(out var closeLog)) closeLogs.Add(closeLog);
        Check(closeLogs.All(entry => !entry.message.Contains("来源应用已关闭连接", StringComparison.Ordinal)),
            "客户端主动关闭连接不产生运行日志");

        using var waitingClient = await ClientAsync(Port(relayIngress), token);
        using var waitingDownstream = await relayIngress.AcceptTcpClientAsync(token);
        var pendingTcp = engine.RelayTcpAsync(waitingDownstream.GetStream(), raw, token, selection);
        using var waitingPeer = await callbackOrigin.AcceptTcpClientAsync(token);
        var pendingUdp = engine.RelayUdpAsync(udpTarget, new byte[] { 7 }, token, udpSelection);
        await udpOrigin.ReceiveAsync(token);
        await engine.StopProcessAsync().WaitAsync(TimeSpan.FromSeconds(3), token);
        await ExpectCanceledAsync(pendingTcp);
        await ExpectCanceledAsync(pendingUdp);
        Check(await EofAsync(waitingPeer.GetStream(), token) && (await engine.ReadConnectionsAsync(token)).Length == 0,
            "stop closes upstream and joins outstanding transparent TCP and UDP");

        var stopLogs = new List<RuntimeLog>();
        while (engine.TryReadLog(out var stopLog)) stopLogs.Add(stopLog);
        Check(stopLogs.All(entry => !entry.message.Contains("连接超时或已取消", StringComparison.Ordinal)),
            "正常停止导致的任务取消不能产生故障告警");

        var logs = new List<ConnectionRecord>();
        while (engine.TryReadConnection(out var entry)) logs.Add(entry);
        Check(logs.Any(entry => entry.Outlet == "raw" && entry.Network == "udp" && entry.Problem?.Contains("不支持 UDP") == true)
            && logs.Any(entry => entry.Outlet == "DIRECT" && entry.Network == "udp" && entry.Problem == null)
            && logs.Any(entry => entry.Outlet == "raw" && entry.Network == "tcp" && entry.Problem?.Contains("TUN") == true),
            "transport-specific rejection, success and missing TUN are recorded");
        Console.WriteLine("PASS: packet route snapshot, UniVPN callback for HTTP and transparent TCP, half-close, counts, UDP peer isolation, exit probe and stop.");
    }

    static async Task ExpectCanceledAsync(Task task)
    {
        try { await task; throw new Exception("flow did not cancel"); }
        catch (OperationCanceledException) { }
    }

    static async Task DirectIpv6AlternativeAsync(CancellationToken token)
    {
        using var origin = Server();
        var source = new ProxyRequest("localhost", Port(origin), null, 0, IPAddress.IPv6Loopback)
            { AllowProxyDomainResolution = true };
        var plan = NativeRoutingPlan.Parse("""{"ipv6":true,"rules":["MATCH,DIRECT"]}""");
        var decision = await plan.SelectAsync(source, token);
        await using (var stream = await plan.ConnectAsync(decision, source, token))
        using (var peer = await origin.AcceptTcpClientAsync(token))
        {
            string challenge = Guid.NewGuid().ToString("N");
            await SendAsync(stream, challenge, token);
            Check(await TextAsync(peer.GetStream(), challenge.Length, token) == challenge,
                "可信域名的 IPv6 连接失败后，同一 DIRECT 出口完成真实 IPv4 随机流量");
        }

        try
        {
            await using var unexpected = await plan.ConnectAsync(decision,
                source with { AllowProxyDomainResolution = false }, token);
            throw new Exception("未核验域名改变了 DIRECT 目标");
        }
        catch (DirectIpv6UnavailableException error) when (error.Message.Contains("direct_ipv6_unavailable")) { }
        Check(!origin.Pending(), "不可信 HTTP Host 不能触发 IPv4 重解析");

        var blockedOriginal = NativeRoutingPlan.Parse(
            """{"ipv6":true,"rules":["IP-CIDR6,::1/128,REJECT","MATCH,DIRECT"]}""");
        Check((await blockedOriginal.SelectAsync(source, token)).Outlet == "REJECT",
            "原始 IPv6 CIDR 拒绝先于备选地址处理");
        var blockedAlternative = NativeRoutingPlan.Parse(
            """{"ipv6":true,"rules":["IP-CIDR,127.0.0.0/8,REJECT","MATCH,DIRECT"]}""");
        try
        {
            await using var unexpected = await blockedAlternative.ConnectAsync(
                await blockedAlternative.SelectAsync(source, token), source, token);
            throw new Exception("IPv4 备选地址绕过 CIDR 拒绝");
        }
        catch (UnauthorizedAccessException error) when (error.Message.Contains("direct_alternative_rejected")) { }
        Check(!origin.Pending(), "被 IPv4 规则拒绝的备选目标没有建立连接");

        var mapped = NativeRoutingPlan.Parse(
            """{"ipv6":true,"rules":["PROCESS-NAME,selected.exe,DIRECT","MATCH,REJECT"]}""");
        var mappedDecision = await mapped.SelectAsync(source, token, "selected.exe");
        await using (var stream = await mapped.ConnectAsync(mappedDecision, source, token))
        using (var peer = await origin.AcceptTcpClientAsync(token))
        {
            await SendAsync(stream, "mapped", token);
            Check(await TextAsync(peer.GetStream(), 6, token) == "mapped", "备选 IPv4 保留应用入口映射");
        }
        Console.WriteLine("PASS: DIRECT IPv6 fallback, trusted domain, original/alternative CIDR and mapped application.");
    }

    static async Task OriginalDestinationAsync(CancellationToken token)
    {
        using var origin = Server();
        const string originalConfig = """
            {"ipv6":false,"rules":["DOMAIN,blocked.invalid,REJECT","IP-CIDR,127.0.0.1/32,no-resolve,DIRECT","MATCH,REJECT"]}
            """;
        var direct = NativeRoutingPlan.Parse(originalConfig);
        var request = new ProxyRequest("sniffed.invalid", Port(origin), null, 0, OriginalAddress: IPAddress.Loopback);
        var decision = await direct.SelectAsync(request, token);
        Check(decision.Outlet == "DIRECT", "IP-CIDR used the original address without resolving SNI");
        Check((await direct.SelectAsync(request with { Host = "blocked.invalid" }, token)).Outlet == "REJECT",
            "DOMAIN still uses SNI");
        Check((await direct.SelectAsync(request with { OriginalAddress = IPAddress.IPv6Loopback }, token)).Outlet == "REJECT",
            "a domain does not hide an IPv6 original target");
        await using (var stream = await direct.ConnectAsync(decision, request, token))
        using (var peer = await origin.AcceptTcpClientAsync(token))
        {
            await SendAsync(stream, "same-ip", token);
            Check(await TextAsync(peer.GetStream(), 7, token) == "same-ip", "DIRECT dialed the original endpoint");
        }

        var proxy = NativeRoutingPlan.Parse(new JsonObject
        {
            ["proxies"] = new JsonArray(Node("A", "http", origin, false)),
            ["rules"] = new JsonArray("MATCH,A")
        }.ToJsonString());
        var route = await proxy.SelectAsync(request, token);
        var connection = proxy.ConnectAsync(route, request, token);
        using (var peer = await origin.AcceptTcpClientAsync(token))
        {
            await VerifyUpstreamHttpAsync(peer.GetStream(), $"127.0.0.1:{request.Port}", authenticated: false, token);
            await SendAsync(peer.GetStream(), Prefix + "200 OK\r\n\r\n", token);
            await using var stream = await connection;
        }
        Console.WriteLine("PASS: transparent HTTP and DIRECT preserve the original destination while domain rules use SNI.");
    }

    static async Task ApplicationProxyAsync(CancellationToken token)
    {
        Check(NativeProxyListener.IsExplicitProxyPrefix("CONNECT application.invalid:443 HTTP/1.1\r\n"u8) &&
            !NativeProxyListener.IsExplicitProxyPrefix("GET HTTP://application.invalid/"u8) &&
            !NativeProxyListener.IsExplicitProxyPrefix("GET /path HTTP/1.1\r\nHost: application.invalid\r\n"u8),
            "TUN proxy classification distinguishes a tunnel request from an ordinary website request");
        Check(NativeProxyListener.IsExplicitProxyPrefix(new byte[] { 5, 1, 0 }) &&
            !NativeProxyListener.IsExplicitProxyPrefix(new byte[] { 5 }) &&
            !NativeProxyListener.IsExplicitProxyPrefix(new byte[] { 5, 0 }) &&
            !NativeProxyListener.IsExplicitProxyPrefix(new byte[] { 5, 10, 1 }),
            "SOCKS classification requires a complete nonempty method table");
        Check(!NativeProxyListener.IsExplicitProxyPrefix("GET http://application.invalid/ HTTP/1.1\r\n"u8),
            "absolute HTTP never changes a TUN connection's original destination");
        using var upstream = Server();
        using var downstream = Server();
        int port = ProxyEngine.AvailablePorts(1, new HashSet<int>())[0];
        using var engine = new ProxyEngine(Endpoints(port));
        var config = new JsonObject
        {
            ["ipv6"] = false,
            ["proxies"] = new JsonArray(Node("A", "http", upstream, false)),
            ["rules"] = new JsonArray("PROCESS-NAME,desktop.exe,A", "MATCH,REJECT")
        }.ToJsonString();
        await engine.SubmitAsync(config, false, token);
        var source = new ProxyRequest("192.0.2.10", 8888, "worker.exe", 0, IPAddress.Parse("192.0.2.10"))
            { ProcessAncestors = ["desktop.exe"] };
        using (var client = await ClientAsync(Port(downstream), token))
        using (var accepted = await downstream.AcceptTcpClientAsync(token))
        {
            var relay = engine.RelayTcpAsync(accepted.GetStream(), source, token, explicitProxy: true);
            await SendAsync(client.GetStream(),
                "CONNECT application.invalid:443 HTTP/1.1\r\nHost: application.invalid:443\r\n" +
                "Proxy-Authorization: Basic aW5ib3VuZA==\r\n\r\nhello", token);
            using var peer = await upstream.AcceptTcpClientAsync(token);
            await VerifyUpstreamHttpAsync(peer.GetStream(), "application.invalid:443", false, token);
            await SendAsync(peer.GetStream(), "HTTP/1.1 200 OK\r\n\r\n", token);
            await ExpectStatusAsync(client.GetStream(), 200, token);
            Check(await TextAsync(peer.GetStream(), 5, token) == "hello", "CONNECT header consumed, pipelined tunnel retained");
            await SendAsync(peer.GetStream(), "reply", token);
            Check(await TextAsync(client.GetStream(), 5, token) == "reply", "application tunnel receives real upstream bytes");
            var active = (await engine.ReadConnectionsAsync(token)).Single();
            Check(active.target == "application.invalid:443" && active.process == "worker.exe" &&
                active.application == "desktop.exe" && active.outlet == "A" &&
                active.matchedRule == "ProcessName(desktop.exe)",
                "child application uses parent rule and displays the final website target");
            var records = new List<ConnectionRecord>();
            while (engine.TryReadConnection(out var record)) records.Add(record);
            Check(records.Any(item => item.Application == "desktop.exe" && item.Process == "worker.exe" &&
                item.ProcessAncestors.Contains("desktop.exe")),
                "子进程的连接记录可按统一应用和真实进程查询");
            var applicationLogs = new List<RuntimeLog>();
            while (engine.TryReadLog(out var log)) applicationLogs.Add(log);
            Check(applicationLogs.Any(item => item.application == "desktop.exe" && item.process == "worker.exe"),
                "日志保留同一应用归属和真实来源");
            client.Client.Shutdown(SocketShutdown.Send);
            Check(await EofAsync(peer.GetStream(), token), "explicit proxy upload half close reaches upstream");
            peer.Client.Shutdown(SocketShutdown.Send);
            await relay.WaitAsync(token);
        }
        using (var client = await ClientAsync(Port(downstream), token))
        using (var accepted = await downstream.AcceptTcpClientAsync(token))
        {
            var relay = engine.RelayTcpAsync(accepted.GetStream(), source, token, explicitProxy: true);
            await SendAsync(client.GetStream(), "GET HTTP://application.invalid/path HTTP/1.1\r\n" +
                "Host: application.invalid\r\nProxy-Authorization: Basic aW5ib3VuZA==\r\n\r\n", token);
            using var peer = await upstream.AcceptTcpClientAsync(token);
            await VerifyUpstreamHttpAsync(peer.GetStream(), "application.invalid:80", false, token);
            await SendAsync(peer.GetStream(), "HTTP/1.1 200 OK\r\n\r\n", token);
            string forwarded = await HeaderAsync(peer.GetStream(), token);
            Check(forwarded.StartsWith("GET /path HTTP/1.1\r\n") && !forwarded.Contains("Proxy-Authorization"),
                "absolute HTTP rewritten to origin form without old proxy credentials");
            await SendAsync(peer.GetStream(), "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok", token);
            peer.Client.Shutdown(SocketShutdown.Send);
            await ExpectStatusAsync(client.GetStream(), 200, token);
            Check(await TextAsync(client.GetStream(), 2, token) == "ok", "absolute HTTP response delivered");
            await relay.WaitAsync(token);
        }
        using (var client = await ClientAsync(Port(downstream), token))
        using (var accepted = await downstream.AcceptTcpClientAsync(token))
        {
            var relay = engine.RelayTcpAsync(accepted.GetStream(), source, token, explicitProxy: true);
            await client.GetStream().WriteAsync(new byte[] { 5, 1, 0 }, token);
            Check((await BytesAsync(client.GetStream(), 2, token)).SequenceEqual(new byte[] { 5, 0 }),
                "old SOCKS greeting terminates at this proxy");
            await SocksRequestAsync(client.GetStream(), "application.invalid", token);
            using var peer = await upstream.AcceptTcpClientAsync(token);
            await VerifyUpstreamHttpAsync(peer.GetStream(), "application.invalid:443", false, token);
            await SendAsync(peer.GetStream(), "HTTP/1.1 200 OK\r\n\r\n", token);
            Check((await BytesAsync(client.GetStream(), 10, token))[1] == 0, "old SOCKS request accepted after selected outlet connects");
            await SendAsync(client.GetStream(), "socks", token);
            Check(await TextAsync(peer.GetStream(), 5, token) == "socks", "SOCKS handshake not forwarded inside the tunnel");
            await SendAsync(peer.GetStream(), "reply", token);
            Check(await TextAsync(client.GetStream(), 5, token) == "reply", "SOCKS tunnel receives upstream bytes");
            client.Client.Shutdown(SocketShutdown.Send);
            Check(await EofAsync(peer.GetStream(), token), "SOCKS upload half close reaches upstream");
            peer.Client.Shutdown(SocketShutdown.Send);
            await relay.WaitAsync(token);
        }
        var plan = NativeRoutingPlan.Parse(config);
        var ipv6 = source with { Host = "application.invalid", Port = 443, OriginalAddress = IPAddress.IPv6Loopback,
            AllowProxyDomainResolution = true };
        var decision = await plan.SelectAsync(ipv6, token);
        Check(decision.Outlet == "A", "IPv6 socket with known website domain still matches the application proxy");
        var connecting = plan.ConnectAsync(decision, ipv6, token);
        using (var peer = await upstream.AcceptTcpClientAsync(token))
        {
            await VerifyUpstreamHttpAsync(peer.GetStream(), "application.invalid:443", false, token);
            await SendAsync(peer.GetStream(), "HTTP/1.1 200 OK\r\n\r\n", token);
            await using var connected = await connecting;
            Check(((IPEndPoint)peer.Client.RemoteEndPoint).AddressFamily == AddressFamily.InterNetwork,
                "cached IPv6 website uses an IPv4 proxy socket with no local IPv6 dial");
        }
        Check((await plan.SelectAsync(ipv6 with { Host = "::1" }, token)).Outlet == "REJECT",
            "literal IPv6 target remains blocked");
        Check((await plan.SelectAsync(ipv6 with { AllowProxyDomainResolution = false }, token)).Outlet == "REJECT",
            "plain HTTP host cannot replace an IPv6 original destination");
        Check((await plan.SelectAsync(ipv6 with { ProcessAncestors = [] }, token)).Outlet == "REJECT",
            "unrelated worker does not inherit another application's rule");
        var blocked = JsonNode.Parse(config).AsObject();
        blocked["rules"] = new JsonArray("IP-CIDR6,::1/128,REJECT", "PROCESS-NAME,desktop.exe,A", "MATCH,REJECT");
        Check((await NativeRoutingPlan.Parse(blocked.ToJsonString()).SelectAsync(ipv6, token)).Outlet == "REJECT",
            "IPv6 destination reject rule remains effective when local IPv6 dialing is disabled");
        var inherited = JsonNode.Parse(config).AsObject();
        inherited["proxies"] = new JsonArray(Node("A", "http", upstream, true));
        inherited["rules"] = new JsonArray("PROCESS-NAME," + Path.GetFileName(Environment.ProcessPath) + ",A", "MATCH,REJECT");
        await engine.ReloadAsync(inherited.ToJsonString(), Endpoints(port), token, token);
        await CurlThroughAsync(port, "application.invalid", upstream, "parent-entry-ok", token);
        Console.WriteLine("PASS: application child rule, intercepted CONNECT/HTTP/SOCKS5, credential isolation and IPv4 proxy for cached IPv6 domain.");
    }

    static async Task UdpRelayAsync(CancellationToken token)
    {
        const string config = """
            {"proxies":[{"name":"raw","type":"univpn"}],
             "rules":["DOMAIN,raw.invalid,raw","NETWORK,udp,DIRECT","MATCH,REJECT"]}
            """;
        using var origin = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var foreign = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ProxyEngine.AvailablePorts(1, new HashSet<int>())[0];
        var target = new ProxyRequest("sniffed.invalid", ((IPEndPoint)origin.Client.LocalEndPoint).Port, null, 0,
            OriginalAddress: IPAddress.Loopback);
        using var engine = new ProxyEngine(Endpoints(port));
        await engine.SubmitAsync(config, false, token);
        var replies = Channel.CreateUnbounded<byte[]>();
        ValueTask Reply(ReadOnlyMemory<byte> packet, CancellationToken ct) => replies.Writer.WriteAsync(packet.ToArray(), ct);

        try
        {
            await using var ignored = await engine.OpenUdpRelayAsync(new ProxyRequest("raw.invalid", 443, null, 0), Reply, token);
            throw new Exception("unsupported UDP node opened a session");
        }
        catch (InvalidDataException error) when (error.Message.Contains("不支持 UDP")) { }

        var selected = await engine.SelectPacketAsync(target, udp: true, token);
        await using var relay = await engine.OpenUdpRelayAsync(target, Reply, token, selected);
        var entry = (await engine.ReadConnectionsAsync(token)).Single();
        Check(entry is { network: "udp", upload: 0, download: 0 }, "long UDP session is visible before traffic");

        await relay.SendAsync(new byte[] { 1, 2 }, token);
        var first = await origin.ReceiveAsync(token);
        await foreign.SendAsync(new byte[] { 99 }.AsMemory(), first.RemoteEndPoint, token);
        await origin.SendAsync(new byte[] { 3 }.AsMemory(), first.RemoteEndPoint, token);
        await origin.SendAsync(new byte[] { 4, 5 }.AsMemory(), first.RemoteEndPoint, token);
        var firstReply = await replies.Reader.ReadAsync(token);
        var secondReply = await replies.Reader.ReadAsync(token);
        Check(new[] { firstReply, secondReply }.Any(p => p.SequenceEqual(new byte[] { 3 })) &&
            new[] { firstReply, secondReply }.Any(p => p.SequenceEqual(new byte[] { 4, 5 })),
            "two datagrams after one send; unrelated peer ignored");

        await engine.ReloadAsync("""{"rules":["MATCH,REJECT"]}""", Endpoints(port), token, token);
        await relay.SendAsync(new byte[] { 6, 7, 8 }, token);
        var second = await origin.ReceiveAsync(token);
        Check(first.RemoteEndPoint.Equals(second.RemoteEndPoint) && second.Buffer.SequenceEqual(new byte[] { 6, 7, 8 }),
            "hot reload preserved the peer and source port");
        await origin.SendAsync(ReadOnlyMemory<byte>.Empty, second.RemoteEndPoint, token);
        Check((await replies.Reader.ReadAsync(token)).Length == 0, "empty datagrams do not indicate EOF");
        entry = (await engine.ReadConnectionsAsync(token)).Single();
        Check(entry is { upload: 5, download: 3 }, "traffic counters reflect actual datagram sizes");

        using var canceled = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using (var idle = await engine.OpenUdpRelayAsync(target, Reply, canceled.Token, selected))
        {
            canceled.Cancel();
            await idle.Completion.WaitAsync(TimeSpan.FromSeconds(3), token);
            await ExpectCanceledAsync(idle.SendAsync(new byte[] { 1 }, token).AsTask());
        }

        var problem = new IOException("deliberate callback fault");
        var failed = await engine.OpenUdpRelayAsync(target, (_, _) => ValueTask.FromException(problem), token, selected);
        await failed.SendAsync(new byte[] { 1 }, token);
        var failing = await origin.ReceiveAsync(token);
        await origin.SendAsync(new byte[] { 2 }.AsMemory(), failing.RemoteEndPoint, token);
        try { await failed.Completion.WaitAsync(token); throw new Exception("callback fault did not reach Completion"); }
        catch (InvalidOperationException error) when (ReferenceEquals(error.InnerException, problem)) { }
        try { await failed.DisposeAsync(); }
        catch (InvalidOperationException error) when (ReferenceEquals(error.InnerException, problem)) { }

        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var waiting = await engine.OpenUdpRelayAsync(target, async (_, ct) =>
        {
            callbackEntered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }, token, selected);
        await waiting.SendAsync(new byte[] { 1 }, token);
        var pending = await origin.ReceiveAsync(token);
        await origin.SendAsync(new byte[] { 2 }.AsMemory(), pending.RemoteEndPoint, token);
        await callbackEntered.Task.WaitAsync(token);
        await engine.StopProcessAsync().WaitAsync(TimeSpan.FromSeconds(3), token);
        Check(waiting.Completion.IsCompletedSuccessfully && relay.Completion.IsCompletedSuccessfully &&
            (await engine.ReadConnectionsAsync(token)).Length == 0, "engine drains both pending receive and callback");
        var closed = new List<RuntimeLog>();
        while (engine.TryReadLog(out var log)) closed.Add(log);
        Check(closed.Any(log => log.message.Contains("上行 5 / 下行 3 字节")) &&
            !closed.Any(log => log.message.Contains(problem.Message)), "final counters logged; callback exception text not leaked");
        Console.WriteLine("PASS: long-lived UDP socket, stable port across reload, multiple replies, byte counts, peer isolation and stop.");
    }

    static async Task PolicySelectionAsync(CancellationToken token)
    {
        using var a = Server();
        using var b = Server();
        using var c = Server();
        using var direct = Server();
        const string pick = "Pick";
        string folder = Path.Combine(AppContext.BaseDirectory, "policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string settingsPath = Path.Combine(folder, "workspace.json");
        string profilePath = Path.Combine(folder, "profile.yaml");
        string config = new JsonObject
        {
            ["proxies"] = new JsonArray(Node("A", "http", a, false), Node("B", "http", b, false), Node("C", "http", c, false)),
            ["proxy-groups"] = new JsonArray(new JsonObject
            {
                ["name"] = pick, ["type"] = "select", ["proxies"] = new JsonArray("DIRECT", "A", "B", "C")
            }),
            ["rules"] = new JsonArray("MATCH,Pick")
        }.ToJsonString();
        await File.WriteAllTextAsync(profilePath, config, Encoding.UTF8, token);

        var workspace = new DesktopWorkspace(settingsPath, "policy-fixture");
        var profile = new Profile(profilePath, "policy-fixture");
        try
        {
            workspace.SetCaptureMode("manual");
            workspace.ApplyProfile(profile, false, importedChoices: new Dictionary<string, string> { [pick] = "A" });
            Check(workspace.PolicyGroups.Single() is { selected: "A" } group && group.options[0] == "DIRECT",
                "imported policy choice is visible without changing the source order");
            await workspace.Start(false).WaitAsync(token);
            Check(workspace.Running && !workspace.CaptureActive, "manual policy fixture started: " + workspace.Message);
            int port = workspace.ActivePort(null);
            using var old = await ConnectViaHttpAsync(port, a, "127.0.0.1", authenticated: false, token,
                destinationPort: Port(direct));

            try
            {
                workspace.SetPolicySelection(pick, "missing");
                throw new InvalidOperationException("invalid choice accepted");
            }
            catch (InvalidDataException error) when (error.Message.Contains("不属于", StringComparison.Ordinal)) { }
            workspace.SetPolicySelection(pick, "B");
            Check(workspace.PolicySelectionDirty && workspace.PendingChanges && !workspace.Dirty &&
                new DesktopWorkspace(settingsPath, "policy-fixture").PolicyGroups.Single().selected == "A",
                "running selection is staged and not written before apply");
            using (await ConnectViaHttpAsync(port, a, "127.0.0.1", authenticated: false, token,
                destinationPort: Port(direct))) { }
            await workspace.ApplyChanges().WaitAsync(token);
            Check(workspace.Running && !workspace.PendingChanges, "saved choice is effective: " + workspace.Message);
            using (await ConnectViaHttpAsync(port, b, "127.0.0.1", authenticated: false, token,
                destinationPort: Port(direct))) { }
            await SendAsync(old.Client.GetStream(), "still A", token);
            Check(await TextAsync(old.Peer.GetStream(), 7, token) == "still A" && !direct.Pending(),
                "existing TCP stayed on A and the first DIRECT member was not dialed");

            Check(await workspace.StopRunning().WaitAsync(token), "stop policy fixture");
            workspace.SetPolicySelection(pick, "C");
            Check(workspace.PolicySelectionDirty && !workspace.Dirty && workspace.RulesPath == null,
                "only the policy choice is dirty while stopped");
            await workspace.Start(true).WaitAsync(token);
            Check(workspace.Validated && workspace.PolicySelectionDirty && !workspace.Running &&
                new DesktopWorkspace(settingsPath, "policy-fixture").PolicyGroups.Single().selected == "B",
                "validation does not save a staged policy choice");
            await workspace.Start(false).WaitAsync(token);
            Check(workspace.Running && !workspace.PolicySelectionDirty && workspace.RulesPath == null,
                "start saves a policy-only change without writing a rule file: " + workspace.Message);
            using (await ConnectViaHttpAsync(workspace.ActivePort(null), c, "127.0.0.1", authenticated: false, token,
                destinationPort: Port(direct))) { }
        }
        finally { Check(await workspace.CloseAsync().WaitAsync(token), "close policy fixture"); }

        var reopened = new DesktopWorkspace(settingsPath, "policy-fixture");
        try
        {
            Check(reopened.PolicyGroups.Single().selected == "C" && reopened.RulesPath == null,
                "policy-only start persists across workspace restart");
            Check(await File.ReadAllTextAsync(profilePath, Encoding.UTF8, token) == config,
                "policy changes never rewrite the source file");
            string otherPath = Path.Combine(folder, "other.yaml");
            var other = JsonNode.Parse(config).AsObject();
            other["ipv6"] = false;
            await File.WriteAllTextAsync(otherPath, other.ToJsonString(), Encoding.UTF8, token);
            var otherProfile = new Profile(otherPath, "policy-fixture");
            reopened.ApplyProfile(otherProfile, false);
            Check(reopened.PolicyGroups.Single() is { selected: null } defaults && defaults.options[0] == "DIRECT",
                "another fingerprint has an explicit default state and no inherited preference");
            reopened.ApplyProfile(otherProfile, false,
                importedChoices: new Dictionary<string, string> { [pick] = "stale" });
            await reopened.Start(false).WaitAsync(token);
            Check(!reopened.Running && reopened.Message.Contains("已选出口不属于", StringComparison.Ordinal) && !direct.Pending(),
                "a stale imported choice fails closed before any listener or DIRECT route is active");
        }
        finally { Check(await reopened.CloseAsync().WaitAsync(token), "close reopened policy fixture"); }
        Console.WriteLine("PASS: imported policy precedes DIRECT, apply changes new flows only, and start saves stopped choices.");
    }

    static async Task RunEngineAsync(CancellationToken token)
    {
        using var a = Server();
        using var b = Server();
        using var socks = Server();
        using var occupied = Server();
        int[] ports = ProxyEngine.AvailablePorts(3, new HashSet<int>());
        int shared = ports[0], prior = ports[1], replacement = ports[2];
        using var engine = new ProxyEngine(Endpoints(shared, ("original.exe", prior)));
        string original = Configuration(a, b, socks,
            $"IN-NAME,{ProxyEndpoints.ListenerName(prior)},A", "DOMAIN,preference.invalid,B",
            "DOMAIN,denied.invalid,REJECT", "DOMAIN-SUFFIX,socks.invalid,S", "PROCESS-NAME,curl.exe,A", "MATCH,B");
        string updated = Configuration(a, b, socks, $"IN-NAME,{ProxyEndpoints.ListenerName(replacement)},B", "MATCH,A");
        Check(await engine.SubmitAsync(original, false, token), "initial engine started");

        try
        {
            await engine.ReloadAsync(updated, Endpoints(shared, ("new.exe", replacement), ("taken.exe", Port(occupied))),
                token, token);
            throw new Exception("reload into occupied port succeeded");
        }
        catch (SocketException) { }
        Check(engine.Endpoints.Applications.ContainsKey("original.exe"), "old plan retained after failed activation");
        await RefusedAsync(replacement, token);

        await CurlThroughAsync(shared, "proc.invalid", a, "A", token);
        await HttpThroughAsync(shared, "preference.invalid.", b, "DOMAIN", token);
        await HttpThroughAsync(shared, "ordinary.invalid", b, "DEFAULT", token);
        using (var rejected = await ClientAsync(shared, token))
        {
            var wire = rejected.GetStream();
            await SendAsync(wire, "CONNECT denied.invalid:443 HTTP/1.1\r\nHost: denied.invalid:443\r\n\r\n", token);
            await ExpectStatusAsync(wire, 403, token);
        }
        Check(!a.Pending() && !b.Pending() && !socks.Pending(), "reject didn't open any outlet");
        await SocksAuthenticatedAsync(shared, socks, success: false, token);
        await SocksAuthenticatedAsync(shared, socks, success: true, token);

        using var old = await ConnectViaHttpAsync(prior, a, "retired.invalid", authenticated: true, token);
        using var handshaking = await ClientAsync(prior, token);
        var pendingWire = handshaking.GetStream();
        await pendingWire.WriteAsync(new byte[] { 5, 1, 0 }, token);
        Check((await BytesAsync(pendingWire, 2, token)).SequenceEqual(new byte[] { 5, 0 }), "old listener accepted pre-reload header");

        await engine.ReloadAsync(updated, Endpoints(shared, ("new.exe", replacement)), token, token);
        await RefusedAsync(prior, token);
        Check(engine.Endpoints.Applications["new.exe"] == replacement, "new endpoint published");
        using var current = await ConnectViaHttpAsync(replacement, b, "new.invalid", authenticated: false, token);
        using var retained = await ConnectViaHttpAsync(shared, a, "shared.invalid", authenticated: true, token,
            prefetch: false);

        await SocksRequestAsync(pendingWire, "still-old.invalid", token);
        using var pendingUpstream = await a.AcceptTcpClientAsync(token);
        await VerifyUpstreamHttpAsync(pendingUpstream.GetStream(), "still-old.invalid:443", authenticated: true, token);
        await SendAsync(pendingUpstream.GetStream(), Prefix + "200 OK\r\n\r\n", token);
        var socksReply = await BytesAsync(pendingWire, 10, token);
        Check(socksReply[1] == 0 && socksReply[3] == 1, "accepted old handshake and IPv4-mapped outbound bind");

        var (oldClient, oldPeer) = (old.Client.GetStream(), old.Peer.GetStream());
        await SendAsync(oldClient, "after-reload", token);
        old.Client.Client.Shutdown(SocketShutdown.Send);
        Check(await TextAsync(oldPeer, 12, token) == "after-reload" && await EofAsync(oldPeer, token),
            "old upload and client FIN reach A after reload");
        await SendAsync(oldPeer, "a-reply", token);
        Check(await TextAsync(oldClient, 7, token) == "a-reply", "old receives after its write half closed");

        var (newClient, newPeer) = (current.Client.GetStream(), current.Peer.GetStream());
        await SendAsync(newPeer, "b", token);
        current.Peer.Client.Shutdown(SocketShutdown.Send);
        Check(await TextAsync(newClient, 1, token) == "b" && await EofAsync(newClient, token), "upstream FIN reaches new client");
        await SendAsync(newClient, "back", token);
        Check(await TextAsync(newPeer, 4, token) == "back", "client upload still works after B's FIN");

        var active = await engine.ReadConnectionsAsync(token);
        Check(active.Any(entry => entry.host == "shared.invalid" && entry.port == 443), "实时连接保留结构化目标");
        Check(active.Any(entry => entry.target == "shared.invalid:443" && entry.upload == 0 && entry.download == 0),
            "idle established tunnel is visible");
        using var stopDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        stopDeadline.CancelAfter(TimeSpan.FromSeconds(3));
        await engine.StopProcessAsync().WaitAsync(stopDeadline.Token);
        Check(await EofAsync(pendingWire, token), "stop canceled the retired SOCKS client");
        Check(await EofAsync(oldClient, token), "stop canceled the retired HTTP client");
        Check(await EofAsync(newPeer, token), "stop canceled the replacement port's outbound stream");
        Check(await EofAsync(retained.Client.GetStream(), token), "stop canceled the unchanged port's inbound stream");
        Check((await engine.ReadConnectionsAsync(token)).Length == 0, "active entries cleared");

        var records = new List<ConnectionRecord>();
        var logs = new List<string>();
        var structuredLogs = new List<RuntimeLog>();
        while (engine.TryReadConnection(out var record)) records.Add(record);
        while (engine.TryReadLog(out var log)) { logs.Add(log.message); structuredLogs.Add(log); }
        Check(records.Any(record => record.Host == "proc.invalid" && record.Port == 80 &&
            string.Equals(record.Process, "curl.exe", StringComparison.OrdinalIgnoreCase)),
            "连接记录保留实际应用和目标，不依赖展示文本反向解析");
        Check(structuredLogs.Any(log => log.host == "proc.invalid" && log.port == 80 &&
            string.Equals(log.process, "curl.exe", StringComparison.OrdinalIgnoreCase)),
            "运行日志提供可用于快捷分流的结构化身份");
        Check(records.Any(record => record.Target == "proc.invalid:80" && record.MatchedRule == "ProcessName(curl.exe)" &&
            record.Outlet == "A"), "real curl process rule picked A");
        Check(records.Any(record => record.Target == "preference.invalid.:80" && record.Outlet == "B" &&
            record.MatchedRule == "DOMAIN,preference.invalid"), "domain rule picked B");
        Check(records.Any(record => record.Target == "ordinary.invalid:80" && record.Outlet == "B" &&
            record.MatchedRule == "Match"), "default picked B");
        Check(records.Any(record => record.Target == "denied.invalid:443" && record.Outlet == "REJECT" &&
            record.Problem != null), "deny event recorded");
        Check(records.Any(record => record.Target == "socks.invalid:443" && record.Problem?.Contains("认证失败") == true),
            "failed SOCKS auth has a safe reason");
        Check(!logs.Concat(records.SelectMany(record => new[] { record.Target, record.MatchedRule, record.Problem, record.Outlet }))
            .OfType<string>().Any(ContainsAuth), "no credentials in events or logs");
        Console.WriteLine("PASS: process/domain/default/deny, Basic and SOCKS auth, bind rollback, A/B reload, FIN and retired cancellation");
    }

    static async Task CurlThroughAsync(int port, string host, TcpListener a, string reply, CancellationToken token)
    {
        var options = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "curl.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in new[] { "-q", "-fsS", "--noproxy", "", "--proxy", $"http://127.0.0.1:{port}",
            "--proxy-header", "Proxy-Authorization: Basic aW5ib3VuZA==", $"http://{host}/test" })
            options.ArgumentList.Add(arg);
        using var curl = Process.Start(options);
        try
        {
            await ServeHttpAsync(a, host, reply, authenticated: true, token);
            string body = await curl.StandardOutput.ReadToEndAsync(token);
            await curl.WaitForExitAsync(token);
            Check(curl.ExitCode == 0 && body == reply, "curl received outcome from A");
        }
        finally { if (!curl.HasExited) curl.Kill(); }
    }

    static async Task HttpThroughAsync(int port, string host, TcpListener origin, string reply, CancellationToken token)
    {
        using var client = await ClientAsync(port, token);
        var wire = client.GetStream();
        await SendAsync(wire, $"GET http://{host}/test HTTP/1.1\r\nHost: {host}\r\n\r\n", token);
        await ServeHttpAsync(origin, host, reply, authenticated: false, token);
        await ExpectStatusAsync(wire, 200, token);
        Check(await TextAsync(wire, reply.Length, token) == reply, "ordinary HTTP result from selected outlet");
    }

    static async Task ServeHttpAsync(TcpListener origin, string host, string reply, bool authenticated,
        CancellationToken token)
    {
        using var peer = await origin.AcceptTcpClientAsync(token);
        var wire = peer.GetStream();
        await VerifyUpstreamHttpAsync(wire, host + ":80", authenticated, token);
        await SendAsync(wire, Prefix + "103 Early Hints\r\n\r\n" + Prefix + "201 Connected\r\n\r\n", token);
        string forwarded = await HeaderAsync(wire, token);
        Check(forwarded.StartsWith("GET /test HTTP/1.1\r\n") &&
            !forwarded.Contains("Proxy-Authorization", StringComparison.OrdinalIgnoreCase) && !ContainsAuth(forwarded),
            "proxy credentials not in destination request");
        await SendAsync(wire, Prefix + $"200 OK\r\nContent-Length: {reply.Length}\r\nConnection: close\r\n\r\n{reply}", token);
    }

    static async Task<Tunnel> ConnectViaHttpAsync(int port, TcpListener origin, string host, bool authenticated,
        CancellationToken token, bool prefetch = true, int destinationPort = 443)
    {
        var client = await ClientAsync(port, token);
        TcpClient peer = null;
        try
        {
            var wire = client.GetStream();
            string authority = $"{host}:{destinationPort}";
            await SendAsync(wire, $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n", token);
            peer = await origin.AcceptTcpClientAsync(token);
            var upstream = peer.GetStream();
            await VerifyUpstreamHttpAsync(upstream, authority, authenticated, token);
            await SendAsync(upstream, Prefix + "200 OK\r\n\r\n" + (prefetch ? "ready" : ""), token);
            await ExpectStatusAsync(wire, 200, token);
            if (prefetch) Check(await TextAsync(wire, 5, token) == "ready", "no upstream CONNECT preread bytes lost");
            return new Tunnel(client, peer);
        }
        catch { client.Dispose(); peer?.Dispose(); throw; }
    }

    static async Task VerifyUpstreamHttpAsync(Stream stream, string authority, bool authenticated, CancellationToken token)
    {
        string header = await HeaderAsync(stream, token);
        Check(header.StartsWith($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n"), "selected HTTP outlet target");
        Check(header.Contains($"Proxy-Authorization: Basic {Basic}\r\n") == authenticated &&
            !header.Contains("aW5ib3VuZA=="), "upstream Basic isolated from incoming proxy credential");
    }

    static async Task SocksAuthenticatedAsync(int port, TcpListener server, bool success, CancellationToken token)
    {
        using var client = await ClientAsync(port, token);
        var wire = client.GetStream();
        await SendAsync(wire, "CONNECT socks.invalid:443 HTTP/1.1\r\nHost: socks.invalid:443\r\n\r\n", token);
        using var peer = await server.AcceptTcpClientAsync(token);
        var upstream = peer.GetStream();
        Check((await BytesAsync(upstream, 3, token)).SequenceEqual(new byte[] { 5, 1, 2 }), "SOCKS auth is required upstream");
        await upstream.WriteAsync(new byte[] { 5, 2 }, token);
        var head = await BytesAsync(upstream, 2, token);
        Check(head[0] == 1 && await TextAsync(upstream, head[1], token) == Login, "SOCKS username at selected outlet");
        var length = (await BytesAsync(upstream, 1, token))[0];
        Check(await TextAsync(upstream, length, token) == Secret, "SOCKS secret at selected outlet");
        await upstream.WriteAsync(new byte[] { 1, success ? (byte)0 : (byte)1 }, token);
        if (success)
        {
            Check((await BytesAsync(upstream, 5, token)).SequenceEqual(new byte[] { 5, 1, 0, 3, 13 }) &&
                await TextAsync(upstream, 13, token) == "socks.invalid" &&
                (await BytesAsync(upstream, 2, token)).SequenceEqual(new byte[] { 1, 187 }), "SOCKS CONNECT address");
            await upstream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0, 42 }, token);
            await ExpectStatusAsync(wire, 200, token);
            Check((await BytesAsync(wire, 1, token))[0] == 42, "SOCKS upstream prefetched payload");
        }
        else await ExpectStatusAsync(wire, 502, token);
    }

    static async Task ObserverFaultAsync(CancellationToken token)
    {
        using var upstream = Server();
        int port = ProxyEngine.AvailablePorts(1, new HashSet<int>())[0];
        var bug = new IOException("trusted observer fixture failure");
        var listener = new NativeProxyListener(port, async (_, ct) => (await ClientAsync(Port(upstream), ct)).GetStream(),
            update => { if (update.Uploaded != 0) throw bug; });
        listener.Start();
        try
        {
            using var client = await ClientAsync(port, token);
            var wire = client.GetStream();
            await SendAsync(wire, "CONNECT observe.invalid:443 HTTP/1.1\r\nHost: observe.invalid:443\r\n\r\n", token);
            using var peer = await upstream.AcceptTcpClientAsync(token);
            await ExpectStatusAsync(wire, 200, token);
            await SendAsync(wire, "trigger", token);
            Check(await TextAsync(peer.GetStream(), 7, token) == "trigger", "actual forwarding before observer fault");
            try { await listener.Completion.WaitAsync(token); throw new Exception("observer bug swallowed"); }
            catch (InvalidOperationException error) when (ReferenceEquals(error.InnerException, bug)) { }
            Check(await EofAsync(peer.GetStream(), token) && listener.ActiveCount == 0, "failed observer still cleans up");
            await RefusedAsync(port, token);
        }
        finally
        {
            try { await listener.DisposeAsync(); }
            catch (InvalidOperationException error) when (ReferenceEquals(error.InnerException, bug)) { }
        }
        Console.WriteLine("PASS: trusted observer IOException surfaced as its original inner exception after stopping.");
    }

    static string Configuration(TcpListener a, TcpListener b, TcpListener socks, params string[] rules) =>
        new JsonObject
        {
            ["proxies"] = new JsonArray(Node("A", "http", a, true), Node("B", "http", b, false),
                Node("S", "socks5", socks, true)),
            ["rules"] = new JsonArray(rules.Select(rule => (JsonNode)JsonValue.Create(rule)).ToArray())
        }.ToJsonString();

    static JsonObject Node(string name, string type, TcpListener server, bool authenticated)
    {
        var node = new JsonObject { ["name"] = name, ["type"] = type, ["server"] = "127.0.0.1", ["port"] = Port(server) };
        if (authenticated) { node["username"] = Login; node["pass" + "word"] = Secret; }
        return node;
    }

    static bool ContainsAuth(string text) => text.Contains(Login) || text.Contains(Secret) || text.Contains(Basic);
    static ProxyEndpoints Endpoints(int port, params (string App, int Port)[] apps) =>
        new(port, 0, apps.ToDictionary(app => app.App, app => app.Port));
    static TcpListener Server()
    {
        var result = new TcpListener(IPAddress.Loopback, 0);
        result.Start();
        return result;
    }
    static int Port(TcpListener server) => ((IPEndPoint)server.LocalEndpoint).Port;

    static async Task<TcpClient> ClientAsync(int port, CancellationToken token)
    {
        var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        try { await client.ConnectAsync(IPAddress.Loopback, port, token); return client; }
        catch { client.Dispose(); throw; }
    }

    static async Task RefusedAsync(int port, CancellationToken token)
    {
        try { using var client = await ClientAsync(port, token); throw new Exception("inactive entrance accepted"); }
        catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused) { }
    }

    static async Task SocksRequestAsync(Stream stream, string host, CancellationToken token) =>
        await stream.WriteAsync(new byte[] { 5, 1, 0, 3, (byte)host.Length }.Concat(Encoding.ASCII.GetBytes(host))
            .Concat(new byte[] { 1, 187 }).ToArray(), token);
    static ValueTask SendAsync(Stream stream, string text, CancellationToken token) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(text), token);
    static async Task<bool> EofAsync(Stream stream, CancellationToken token) => await stream.ReadAsync(new byte[1], token) == 0;
    static async Task<byte[]> BytesAsync(Stream stream, int length, CancellationToken token)
    {
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token);
        return bytes;
    }
    static async Task<string> TextAsync(Stream stream, int length, CancellationToken token) =>
        Encoding.ASCII.GetString(await BytesAsync(stream, length, token));

    static async Task<string> HeaderAsync(Stream stream, CancellationToken token)
    {
        using var header = new MemoryStream();
        var one = new byte[1];
        while (header.Length < 32768)
        {
            await stream.ReadExactlyAsync(one, token);
            header.WriteByte(one[0]);
            if (header.Length >= 4 && header.GetBuffer().AsSpan((int)header.Length - 4, 4).SequenceEqual("\r\n\r\n"u8))
                return Encoding.ASCII.GetString(header.GetBuffer(), 0, (int)header.Length);
        }
        throw new InvalidOperationException("invalid HTTP test response");
    }

    static async Task ExpectStatusAsync(Stream wire, int status, CancellationToken token)
    {
        string header = await HeaderAsync(wire, token);
        Check(header.StartsWith(Prefix + status + " ") && !ContainsAuth(header) &&
            !header.Contains("Proxy-Authorization", StringComparison.OrdinalIgnoreCase), "local HTTP status " + status);
    }

    static void Check(bool condition, string failure)
    {
        if (!condition) throw new InvalidOperationException(failure);
    }

    sealed record Tunnel(TcpClient Client, TcpClient Peer) : IDisposable
    {
        public void Dispose() { Client.Dispose(); Peer.Dispose(); }
    }
}
