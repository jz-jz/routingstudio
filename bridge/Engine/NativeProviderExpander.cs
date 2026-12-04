using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace RoutingStudio;

internal sealed class NativeProviderExpander
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private const int MaxProviders = 32;
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ExpansionTimeout = TimeSpan.FromSeconds(20);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // 实例只属于一个已导入的 Profile；只缓存解析结果，不复制或持久化下载地址和认证头。
    private readonly Dictionary<string, (JsonArray Nodes, DateTimeOffset Expires)> cache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim fetchGate = new(1);

    internal static bool ValidateSource(JsonObject config)
    {
        if (config.TryGetPropertyValue("rule-providers", out JsonNode ruleProviders) &&
            ruleProviders is not JsonObject { Count: 0 })
            throw new InvalidDataException("自研核心暂不支持外部规则提供器。");
        var providers = Providers(config);
        if (providers.Count > MaxProviders)
            throw new InvalidDataException("节点提供器数量超过限制。");

        foreach (var entry in providers)
        {
            if (string.IsNullOrWhiteSpace(entry.Key) || entry.Value is not JsonObject provider)
                throw new InvalidDataException("节点提供器必须是带名称的映射。");
            switch (Text(provider["type"]))
            {
                case "inline":
                    OnlyFields(provider, "type", "payload", "path");
                    ReadNodes(provider["payload"]);
                    break;
                case "http":
                    OnlyFields(provider, "type", "url", "interval", "header", "path");
                    ReadUri(provider);
                    ReadInterval(provider);
                    using (var sample = new HttpRequestMessage()) AddHeaders(provider, sample);
                    break;
                default:
                    throw new InvalidDataException("节点提供器仅支持 inline 或 HTTP(S)，不能读取外部本地文件。");
            }
        }

        foreach (var (group, members) in Groups(config))
        {
            if (Text(group["type"]) != "select" || members.Count == 0)
                throw new InvalidDataException("节点提供器只能用于带有效 use 的 select 策略组。");
            foreach (JsonNode item in members)
            {
                string name = Text(item);
                if (name == null || !providers.ContainsKey(name))
                    throw new InvalidDataException("策略组引用了未定义的节点提供器。");
            }
        }
        return providers.Count != 0;
    }

    internal async Task<string> ExpandAsync(JsonObject config, Func<string> validate, CancellationToken cancellation)
    {
        var providers = Providers(config);
        if (providers.Count == 0) return validate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(ExpansionTimeout);
        bool allowIpv6 = config["ipv6"] is not JsonValue ipv6 || !ipv6.TryGetValue(out bool enabled) || enabled;
        try
        {
            await fetchGate.WaitAsync(deadline.Token).ConfigureAwait(false);
            try
            {
                await ExpandGroupsAsync(config, providers, allowIpv6, deadline.Token).ConfigureAwait(false);
                deadline.Token.ThrowIfCancellationRequested();
                return validate();
            }
            catch
            {
                // 同一个候选的下载和完整计划校验持有同一把锁，失败的候选不会留在缓存中。
                cache.Clear();
                throw;
            }
            finally { fetchGate.Release(); }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new InvalidDataException("展开节点提供器超时。");
        }
    }

    private async Task ExpandGroupsAsync(JsonObject config, JsonObject providers, bool allowIpv6,
        CancellationToken cancellation)
    {
        var nodes = config["proxies"] as JsonArray;
        if (nodes == null)
        {
            if (config.ContainsKey("proxies")) throw new InvalidDataException("代理节点必须是列表。");
            config["proxies"] = nodes = new JsonArray();
        }
        var names = new HashSet<string>(nodes.OfType<JsonObject>().Select(node => Text(node["name"])), StringComparer.Ordinal);
        var expanded = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (group, sources) in Groups(config))
        {
            var members = group["proxies"] as JsonArray;
            if (members == null)
            {
                if (group.ContainsKey("proxies")) throw new InvalidDataException("策略组成员必须是列表。");
                group["proxies"] = members = new JsonArray();
            }
            var included = new HashSet<string>(members.Select(Text), StringComparer.Ordinal);
            foreach (JsonNode source in sources)
            {
                cancellation.ThrowIfCancellationRequested();
                string name = Text(source);
                if (!expanded.TryGetValue(name, out string[] added))
                {
                    JsonArray loaded = await LoadAsync(name, (JsonObject)providers[name], allowIpv6, cancellation)
                        .ConfigureAwait(false);
                    added = new string[loaded.Count];
                    for (int i = 0; i < added.Length; i++)
                    {
                        added[i] = Text(((JsonObject)loaded[i])["name"]);
                        if (!names.Add(added[i])) throw new InvalidDataException("订阅节点名称与已有节点重复。");
                        nodes.Add(loaded[i].DeepClone());
                    }
                    expanded.Add(name, added);
                }
                foreach (string outlet in added)
                    if (included.Add(outlet)) members.Add(outlet);
            }
            group.Remove("use");
        }
        config.Remove("proxy-providers");
    }

    private async Task<JsonArray> LoadAsync(string name, JsonObject provider, bool allowIpv6, CancellationToken cancellation)
    {
        if (Text(provider["type"]) == "inline") return ReadNodes(provider["payload"]);
        if (cache.TryGetValue(name, out var stored) && stored.Expires > DateTimeOffset.UtcNow)
            return stored.Nodes;
        JsonArray nodes = await FetchAsync(provider, allowIpv6, cancellation).ConfigureAwait(false);
        cache[name] = (nodes, DateTimeOffset.UtcNow.AddSeconds(ReadInterval(provider)));
        return nodes;
    }

    private static async Task<JsonArray> FetchAsync(JsonObject provider, bool allowIpv6, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(FetchTimeout);
        var token = deadline.Token;
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            MaxResponseHeadersLength = 16,
            MaxResponseDrainSize = 0,
            ConnectCallback = async (context, ct) =>
            {
                var peer = context.DnsEndPoint;
                var socket = await NativeEgress.ConnectAsync(peer.Host, peer.Port, allowIpv6, ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
        }) { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Get, ReadUri(provider));
        AddHeaders(provider, request);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidDataException($"节点提供器下载失败（HTTP {(int)response.StatusCode}）。");
            if (response.Content.Headers.ContentLength > MaxBytes)
                throw new InvalidDataException("节点提供器响应超过 4 MiB。");

            using Stream stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var saved = new MemoryStream();
            byte[] bytes = new byte[16 * 1024];
            try
            {
                int read;
                while ((read = await stream.ReadAsync(bytes.AsMemory(), token).ConfigureAwait(false)) != 0)
                {
                    if (saved.Length + read > MaxBytes)
                        throw new InvalidDataException("节点提供器响应超过 4 MiB。");
                    saved.Write(bytes, 0, read);
                }
                using var reader = new StringReader(StrictUtf8.GetString(saved.GetBuffer(), 0, (int)saved.Length));
                JsonObject result = ClashYaml.Read(reader);
                return ReadNodes(result["proxies"]);
            }
            finally
            {
                Array.Clear(bytes);
                saved.GetBuffer().AsSpan(0, (int)saved.Length).Clear();
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new InvalidDataException("节点提供器下载超时。");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or DecoderFallbackException)
        {
            // 网络异常可能包含带凭据的 URL，不保留异常消息或内部对象。
            throw new InvalidDataException("节点提供器下载失败或响应编码无效。");
        }
    }

    private static JsonObject Providers(JsonObject config)
    {
        if (!config.TryGetPropertyValue("proxy-providers", out JsonNode value)) return new JsonObject();
        return value as JsonObject ?? throw new InvalidDataException("节点提供器必须是映射。");
    }

    private static IEnumerable<(JsonObject Group, JsonArray Uses)> Groups(JsonObject config)
    {
        if (config["proxy-groups"] is not JsonArray groups) yield break;
        foreach (JsonNode node in groups)
            if (node is JsonObject group && group.TryGetPropertyValue("use", out JsonNode use))
                yield return (group, use as JsonArray ?? throw new InvalidDataException("策略组 use 必须是列表。"));
    }

    private static JsonArray ReadNodes(JsonNode data)
    {
        if (data is not JsonArray { Count: > 0 } nodes)
            throw new InvalidDataException("节点提供器必须包含非空节点列表。");
        foreach (JsonNode item in nodes)
            if (item is not JsonObject node || Text(node["type"]) is not ("http" or "socks5"))
                throw new InvalidDataException("节点提供器目前只支持带名称的 HTTP 或 SOCKS5 节点。");
            else NativeRoutingPlan.ValidatePolicyName(Text(node["name"]));
        return nodes;
    }

    private static Uri ReadUri(JsonObject provider)
    {
        if (!Uri.TryCreate(Text(provider["url"]), UriKind.Absolute, out Uri uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("节点提供器下载地址必须是有效的 HTTP(S) URL，且不能含用户信息或片段。");
        if (uri.Scheme == Uri.UriSchemeHttp &&
            (!IPAddress.TryParse(uri.IdnHost.Trim('[', ']'), out IPAddress address) || !IPAddress.IsLoopback(address)))
            throw new InvalidDataException("远程节点提供器必须使用 HTTPS；仅允许回环 IP 使用 HTTP。");
        return uri;
    }

    private static int ReadInterval(JsonObject provider) => !provider.ContainsKey("interval") ? 3600 :
        provider["interval"] is JsonValue value && value.TryGetValue(out int seconds) && seconds is > 0 and <= 604800
            ? seconds : throw new InvalidDataException("节点提供器刷新间隔必须为 1 至 604800 秒。");

    private static void AddHeaders(JsonObject provider, HttpRequestMessage request)
    {
        if (!provider.TryGetPropertyValue("header", out JsonNode header)) return;
        if (header is not JsonObject headers) throw new InvalidDataException("节点提供器请求头必须是映射。");
        foreach (var entry in headers)
        {
            if (entry.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                entry.Key.Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
                entry.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                entry.Key.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("节点提供器不能覆盖连接或代理控制头。");
            string[] values = entry.Value is JsonArray array ? array.Select(Text).ToArray() : [Text(entry.Value)];
            if (values.Length == 0 || values.Any(value => value == null || value.Any(char.IsControl)) ||
                !request.Headers.TryAddWithoutValidation(entry.Key, values))
                throw new InvalidDataException("节点提供器含有无效请求头。");
        }
    }

    private static string Text(JsonNode data) =>
        data is JsonValue value && value.TryGetValue(out string text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static void OnlyFields(JsonObject map, params string[] allowed)
    {
        if (map.Any(entry => !allowed.Contains(entry.Key, StringComparer.Ordinal)))
            throw new InvalidDataException("节点提供器含有自研核心尚不支持的设置。");
    }
}
