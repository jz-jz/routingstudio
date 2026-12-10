using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;

namespace RoutingStudio;

// 跨代际只传递 BCL 类型和显式 JSON 契约，不共享各版本的内部模型。
public static class HotCoreExports
{
    public const int Protocol = 1;

    public static object[] Create(int protocol, string configuration, int defaultPort, int probePort,
        Dictionary<string, int> applications,
        Func<string, bool, CancellationToken, Task<IPAddress[]>> resolve,
        Func<string, int, bool, CancellationToken, Task<Socket>> connect)
    {
        if (protocol != Protocol) throw new InvalidDataException("新版核心需要升级网络宿主，请正常退出后完成维护更新。");
        CoreHostNetwork.Resolve = resolve;
        CoreHostNetwork.Connect = connect;
        var plan = NativeRoutingPlan.Parse(configuration);
        plan.ValidateEndpoints(new(defaultPort, probePort, applications));
        async Task<string> Select(string json, string mappedApplication, bool udp, CancellationToken token)
        {
            var decision = await plan.SelectAsync(ReadRequest(json), token, mappedApplication, udp).ConfigureAwait(false);
            return JsonSerializer.Serialize(new { decision.Policy, decision.Outlet, decision.MatchedRule,
                decision.OutletType, decision.MappedApplication, decision.Application });
        }
        async Task<Stream> Connect(string decisionJson, string requestJson, CancellationToken token)
        {
            using var json = JsonDocument.Parse(decisionJson);
            var root = json.RootElement;
            var decision = new NativeRouteDecision(root.GetProperty("Policy").GetString(),
                root.GetProperty("Outlet").GetString(), root.GetProperty("MatchedRule").GetString())
            {
                OutletType = root.GetProperty("OutletType").GetString(),
                MappedApplication = root.GetProperty("MappedApplication").GetString()
            };
            try { return await plan.ConnectAsync(decision, ReadRequest(requestJson), token).ConfigureAwait(false); }
            catch (DirectIpv6UnavailableException error) { throw new InvalidDataException(error.Message, error); }
        }
        return [new Func<string, string, bool, CancellationToken, Task<string>>(Select),
            new Func<string, string, CancellationToken, Task<Stream>>(Connect), plan.AllowIpv6,
            typeof(HotCoreExports).Assembly.GetName().Version!.ToString(3)];
    }

    private static ProxyRequest ReadRequest(string value)
    {
        using var data = JsonDocument.Parse(value);
        var root = data.RootElement;
        string original = root.GetProperty("originalAddress").GetString();
        return new(root.GetProperty("host").GetString(), root.GetProperty("port").GetInt32(),
            root.GetProperty("process").GetString(), root.GetProperty("entryPort").GetInt32(),
            original == null ? null : IPAddress.Parse(original))
        {
            ProcessAncestors = root.GetProperty("ancestors").EnumerateArray().Select(item => item.GetString()).ToArray(),
            AllowProxyDomainResolution = root.GetProperty("allowProxyDomainResolution").GetBoolean()
        };
    }
}

internal static class CoreHostNetwork
{
    // 新核心必须复用宿主物理出口及 socket 归属登记，不能使用独立的静态网络状态。
    internal static Func<string, bool, CancellationToken, Task<IPAddress[]>> Resolve = NativeEgress.ResolveAsync;
    internal static Func<string, int, bool, CancellationToken, Task<Socket>> Connect = NativeEgress.ConnectAsync;
}

internal sealed class HotCorePlan
{
    private readonly Func<string, string, bool, CancellationToken, Task<string>> select;
    private readonly Func<string, string, CancellationToken, Task<Stream>> connect;
    private readonly AssemblyLoadContext context;
    internal bool AllowIpv6 { get; }
    internal string Version { get; }
    internal string AssemblyPath { get; }
    internal bool IsIsolated => context != null;

    private HotCorePlan(object[] api, AssemblyLoadContext context, string assemblyPath)
    {
        select = (Func<string, string, bool, CancellationToken, Task<string>>)api[0];
        connect = (Func<string, string, CancellationToken, Task<Stream>>)api[1];
        AllowIpv6 = (bool)api[2];
        Version = (string)api[3];
        this.context = context;
        AssemblyPath = assemblyPath;
    }

    internal static HotCorePlan Parse(string configuration, ProxyEndpoints endpoints, string path = null)
    {
        object[] arguments = [HotCoreExports.Protocol, configuration, endpoints.DefaultPort, endpoints.ProbePort,
            new Dictionary<string, int>(endpoints.Applications, StringComparer.OrdinalIgnoreCase),
            CoreHostNetwork.Resolve, CoreHostNetwork.Connect];
        if (path == null)
            return new(HotCoreExports.Create(HotCoreExports.Protocol, configuration, endpoints.DefaultPort,
                endpoints.ProbePort, (Dictionary<string, int>)arguments[4], CoreHostNetwork.Resolve, CoreHostNetwork.Connect), null, null);
        var context = new AssemblyLoadContext("RoutingStudio.Core." + Guid.NewGuid().ToString("N"), isCollectible: true);
        try
        {
            using var file = File.OpenRead(UpdateFiles.RegularFile(path));
            var assembly = context.LoadFromStream(file);
            var entry = assembly.GetType(typeof(HotCoreExports).FullName, throwOnError: true)
                .GetMethod(nameof(HotCoreExports.Create), BindingFlags.Public | BindingFlags.Static)
                ?? throw new InvalidDataException("新版核心缺少热更新入口。");
            return new((object[])entry.Invoke(null, arguments), context, Path.GetFullPath(path));
        }
        catch (TargetInvocationException error)
        {
            context.Unload();
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException!).Throw();
            throw;
        }
        catch { context.Unload(); throw; }
    }

    // 旧连接仍持有计划和流，CLR 会等这些引用自然释放后才完成代际卸载。
    ~HotCorePlan() { context?.Unload(); }

    internal async Task<NativeRouteDecision> SelectAsync(ProxyRequest request, CancellationToken token,
        string mappedApplication = null, bool udp = false)
    {
        string value = await select(RequestJson(request), mappedApplication, udp, token).ConfigureAwait(false);
        using var json = JsonDocument.Parse(value);
        var root = json.RootElement;
        return new(root.GetProperty("Policy").GetString(), root.GetProperty("Outlet").GetString(),
            root.GetProperty("MatchedRule").GetString())
        {
            OutletType = root.GetProperty("OutletType").GetString(),
            MappedApplication = root.GetProperty("MappedApplication").GetString(),
            // 协议 1 的旧核心未提供应用归属；升级过程中仍保留已知的入口身份。
            Application = root.TryGetProperty("Application", out var application)
                ? application.GetString() : mappedApplication
        };
    }

    internal Task<Stream> ConnectAsync(NativeRouteDecision decision, ProxyRequest request, CancellationToken token) =>
        connect(JsonSerializer.Serialize(new { decision.Policy, decision.Outlet, decision.MatchedRule,
            decision.OutletType, decision.MappedApplication }), RequestJson(request), token);

    private static string RequestJson(ProxyRequest request) => JsonSerializer.Serialize(new
    {
        host = request.Host, port = request.Port, process = request.Process, entryPort = request.EntryPort,
        originalAddress = request.OriginalAddress?.ToString(), ancestors = request.ProcessAncestors,
        allowProxyDomainResolution = request.AllowProxyDomainResolution
    });
}
