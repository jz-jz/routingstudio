using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace RoutingStudio;

internal sealed partial class NativeTunCapture
{
    internal static void AssertCaptureInterfaceWriteContract()
    {
        if (Marshal.SizeOf<IpInterfaceRow>() != 168 ||
            Marshal.OffsetOf<IpInterfaceRow>(nameof(IpInterfaceRow.SitePrefixLength)).ToInt32() != 144 ||
            Marshal.OffsetOf<IpInterfaceRow>(nameof(IpInterfaceRow.Mtu)).ToInt32() != 152)
            throw new InvalidOperationException("TUN 接口记录布局与 Windows SDK x64 不一致。");

        foreach (var family in new[] { AddressFamily.InterNetwork, AddressFamily.InterNetworkV6 })
        {
            // Windows 的 GetIpInterfaceEntry 可以为 IPv4 和 IPv6 返回同一个非零前缀值。
            var row = new IpInterfaceRow { Family = (ushort)family, Luid = 21, Index = 7, SitePrefixLength = 64 };
            row.PrepareCaptureUpdate();
            uint expectedPrefix = family == AddressFamily.InterNetwork ? 0u : 64u;
            if (row.SitePrefixLength != expectedPrefix || row.Family != (ushort)family ||
                row.Luid != 21 || row.Index != 7 || row.WeakHostSend != 1 || row.WeakHostReceive != 1 || row.Mtu != 1400)
                throw new InvalidOperationException($"TUN 的 {family} 接口更新记录不符合 Windows 写入契约。");
        }
    }
}
