using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace RoutingStudio;

internal static class NativeProviderTest
{
    private static readonly ProxyEndpoints Endpoints = new(18080, 18081, new(StringComparer.Ordinal));

    internal static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        string folder = Path.Combine(AppContext.BaseDirectory, "providers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        await CheckTransportAsync(folder, timeout.Token);
        await CheckInvalidCacheAsync(folder, timeout.Token);
        await CheckNamesAsync(folder, timeout.Token);
    }

    private static async Task CheckTransportAsync(string folder, CancellationToken token)
    {
        const string secret = "fixture-private-provider-marker";
        var blocked = await ProfileAsync(folder, Provider("http://198.51.100.1/sub?token=" + secret), token);
        Check(blocked.RuntimeIssue?.Contains("必须使用 HTTPS", StringComparison.Ordinal) == true &&
            !blocked.RuntimeIssue.Contains(secret, StringComparison.Ordinal), "remote HTTP is blocked before downloading");
        var permitted = await ProfileAsync(folder, Provider("https://example.invalid/sub"), token);
        Check(permitted.RuntimeIssue == null, "HTTPS is allowed and import remains offline");

        using var feed = new TcpListener(IPAddress.Loopback, 0);
        using var other = new TcpListener(IPAddress.Loopback, 0);
        feed.Start();
        other.Start();
        var source = await ProfileAsync(folder, Provider($"http://127.0.0.1:{Port(feed)}/source", secret), token);
        var candidate = source.RuntimeConfigAsync([], Endpoints, token);
        string header = await ReplyAsync(feed, "302 Found", "", token,
            $"Location: http://127.0.0.1:{Port(other)}/redirect\r\n");
        await RejectAsync(candidate, "HTTP 302", secret);
        Check(header.Contains("Authorization: " + secret, StringComparison.OrdinalIgnoreCase) && !other.Pending(),
            "authorization reaches only the configured loopback provider and is not forwarded on redirect");
    }

    private static async Task CheckInvalidCacheAsync(string folder, CancellationToken token)
    {
        using var feed = new TcpListener(IPAddress.Loopback, 0);
        feed.Start();
        var source = await ProfileAsync(folder, Provider($"http://127.0.0.1:{Port(feed)}/nodes"), token);
        Check(source.RuntimeIssue == null && !feed.Pending(), "provider imports without download");
        var incomplete = source.RuntimeConfigAsync([], Endpoints, token);
        await ReplyAsync(feed, "200 OK", "proxies:\n- {name: Node, type: http, server: 127.0.0.1}\n", token);
        await RejectAsync(incomplete, "代理节点端口无效");
        var recovered = source.RuntimeConfigAsync([], Endpoints, token);
        await ReplyAsync(feed, "200 OK", "proxies:\n- {name: Node, type: http, server: 127.0.0.1, port: 18082}\n", token);
        var decision = await NativeRoutingPlan.Parse(await recovered).SelectAsync(new ProxyRequest("localhost", 80, null, 0), token);
        Check(decision.Outlet == "Node", "immediate retry consumes the corrected provider on the same Profile");
        await source.RuntimeConfigAsync([], Endpoints, token);
        Check(!feed.Pending(), "a valid expanded candidate remains cached");
    }

    private static async Task CheckNamesAsync(string folder, CancellationToken token)
    {
        foreach (string name in new[] { "https://example.invalid/private-node-marker", "unsafe\u0001name", new string('x', 129) })
        {
            var node = new JsonObject { ["name"] = name, ["type"] = "direct" };
            var group = new JsonObject { ["name"] = name, ["type"] = "select", ["proxies"] = new JsonArray("DIRECT") };
            foreach (var config in new[] { new JsonObject { ["proxies"] = new JsonArray(node) },
                new JsonObject { ["proxy-groups"] = new JsonArray(group) } })
                await RejectAsync(ProfileAsync(folder, config, token), "名称无效", name);
        }

        using var feed = new TcpListener(IPAddress.Loopback, 0);
        feed.Start();
        const string remoteName = "https://example.invalid/private-provider-node";
        var source = await ProfileAsync(folder, Provider($"http://127.0.0.1:{Port(feed)}/nodes"), token);
        var candidate = source.RuntimeConfigAsync([], Endpoints, token);
        var response = new JsonObject
        {
            ["proxies"] = new JsonArray(new JsonObject
                { ["name"] = remoteName, ["type"] = "http", ["server"] = "127.0.0.1", ["port"] = 18082 })
        };
        await ReplyAsync(feed, "200 OK", response.ToJsonString(), token);
        await RejectAsync(candidate, "名称无效", remoteName);
    }

    private static JsonObject Provider(string url, string authorization = null)
    {
        var definition = new JsonObject { ["type"] = "http", ["url"] = url, ["interval"] = 86400 };
        if (authorization != null)
            definition["header"] = new JsonObject { ["Authorization"] = authorization };
        return new JsonObject
        {
            ["proxy-providers"] = new JsonObject { ["feed"] = definition },
            ["proxy-groups"] = new JsonArray(new JsonObject
                { ["name"] = "Feed", ["type"] = "select", ["use"] = new JsonArray("feed") }),
            ["rules"] = new JsonArray("MATCH,Feed")
        };
    }

    private static async Task<Profile> ProfileAsync(string folder, JsonObject config, CancellationToken token)
    {
        string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".yaml");
        await File.WriteAllTextAsync(path, config.ToJsonString(), Encoding.UTF8, token);
        return new Profile(path, "provider-fixture");
    }

    private static async Task<string> ReplyAsync(TcpListener listener, string status, string body, CancellationToken token,
        string extra = "")
    {
        using var peer = await listener.AcceptTcpClientAsync(token);
        using var stream = peer.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, false, leaveOpen: true);
        var received = new StringBuilder();
        while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
            received.AppendLine(line);
        byte[] contents = Encoding.UTF8.GetBytes(body);
        string header = $"HTTP/1.1 {status}\r\nContent-Length: {contents.Length}\r\nConnection: close\r\n{extra}\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), token);
        await stream.WriteAsync(contents, token);
        return received.ToString();
    }

    private static async Task RejectAsync(Task task, string reason, string secret = null)
    {
        try
        {
            await task;
            throw new InvalidOperationException("invalid provider or policy name was accepted");
        }
        catch (InvalidDataException error)
        {
            Check(error.Message.Contains(reason, StringComparison.Ordinal) &&
                (secret == null || !error.Message.Contains(secret, StringComparison.Ordinal)),
                "failure is specific and does not echo the original name or URL");
        }
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
