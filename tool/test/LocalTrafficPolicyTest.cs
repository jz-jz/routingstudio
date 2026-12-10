using System.Net;

namespace RoutingStudio;

internal static class LocalTrafficPolicyTest
{
    internal static int Run()
    {
        var policy = new LocalTrafficPolicy();
        policy.Update([new("LAN", "192.168.1.10"), new("IPv6", "2001:db8::10")]);
        string[] local = ["127.0.0.1", "127.37.4.5", "::1", "::ffff:127.0.0.1",
            "localhost", "api.localhost", "localhost.", "192.168.1.10", "2001:db8::10"];
        string[] remote = ["192.168.1.20", "10.0.0.5", "172.16.1.10", "fd00::5", "2001:db8::20", "example.com",
            "192.168.1.255", "224.0.0.251", "ff02::fb", "255.255.255.255"];
        if (local.Any(host => !policy.IsMachineTarget(host)) || remote.Any(host => policy.IsMachineTarget(host)))
            throw new InvalidOperationException("只允许过滤本机目标，局域网与企业网必须保留。");
        if (!policy.IsMachineTarget("self.example.test", "192.168.1.10") ||
            policy.IsMachineTarget("rdp.example.test", "192.168.1.20"))
            throw new InvalidOperationException("真实目标为本机才过滤，远程桌面的私网地址仍须展示。");
        policy.Update([new("LAN", "192.168.1.20")]);
        if (policy.IsMachineTarget("192.168.1.10") || !policy.IsMachineTarget("192.168.1.20"))
            throw new InvalidOperationException("本机地址更新后过滤未刷新。");
        (string Address, int PrefixLength, string Expected)[] prefixes =
        [
            ("192.168.20.42", 20, "192.168.31.255"),
            ("192.168.20.42", 24, "192.168.20.255"),
            ("192.168.20.42", 26, "192.168.20.63"),
            ("192.168.20.42", 31, null),
            ("192.168.20.42", 32, null),
            ("fd00::42", 64, null)
        ];
        foreach (var (address, prefixLength, expected) in prefixes)
        {
            bool found = LocalTrafficPolicy.TryGetDirectedBroadcast(IPAddress.Parse(address), prefixLength, out var broadcast);
            if (found != (expected != null) || (found && !broadcast.Equals(IPAddress.Parse(expected))))
                throw new InvalidOperationException($"定向广播必须按接口地址的 /{prefixLength} 前缀计算。");
        }
        return local.Length + remote.Length + 2 + prefixes.Length;
    }
}
