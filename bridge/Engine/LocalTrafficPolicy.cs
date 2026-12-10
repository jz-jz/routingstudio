using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace RoutingStudio;

// 这里的“本机”只指目标机器自身，不包含局域网或企业私网。
internal sealed class LocalTrafficPolicy
{
    private LocalNetworkAddress[] snapshot;
    private HashSet<IPAddress> addresses = [];

    internal void Update(LocalNetworkAddress[] current)
    {
        if (ReferenceEquals(snapshot, current)) return;
        addresses = current.Select(item => Normalize(IPAddress.Parse(item.address))).ToHashSet();
        snapshot = current;
    }

    internal bool IsMachineTarget(string host, string originalAddress = null)
    {
        if (originalAddress != null && IsMachineTarget(originalAddress)) return true;
        if (host == null) return false;
        host = host.TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(host, out var address)) return false;
        address = Normalize(address);
        return IPAddress.IsLoopback(address) || addresses.Contains(address);
    }

    internal static bool IsMulticastOrLimitedBroadcast(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6) return address.IsIPv6Multicast;
        Span<byte> bytes = stackalloc byte[4];
        address.TryWriteBytes(bytes, out _);
        return bytes[0] is >= 224 and <= 239 || address.Equals(IPAddress.Broadcast);
    }

    internal static bool MayBeDirectedBroadcast(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        Span<byte> bytes = stackalloc byte[4];
        address.TryWriteBytes(bytes, out _);
        // 最少有两个主机位。这里只排除不可能的地址，须与网卡的真实广播地址精确匹配。
        return (bytes[3] & 3) == 3;
    }

    internal static bool TryGetDirectedBroadcast(IPAddress address, int prefixLength, out IPAddress broadcast)
    {
        broadcast = null;
        // /31 的两个地址可用于点对点通信，/32 没有主机位。
        if (address.AddressFamily != AddressFamily.InterNetwork || prefixLength is < 1 or > 30)
            return false;
        Span<byte> bytes = stackalloc byte[4];
        address.TryWriteBytes(bytes, out _);
        uint value = BinaryPrimitives.ReadUInt32BigEndian(bytes) | (uint.MaxValue >> prefixLength);
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        broadcast = new IPAddress(bytes);
        return true;
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6
        ? address.MapToIPv4() : new IPAddress(address.GetAddressBytes());
}
