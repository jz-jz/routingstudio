using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;

namespace RoutingStudio;

internal sealed record ApplicationLocalHop(string endpoint, string process, int connections, bool managed);

internal sealed partial class NativeProxyListener
{
    private sealed record TcpOwner(IPEndPoint Local, IPEndPoint Remote, uint Pid, uint State);

    // 只读现有连接；不捕获回环报文，也不把中转程序的外部连接冒认成原应用。
    internal static ApplicationLocalHop[] ReadApplicationLocalHops(string application) =>
        ReadApplicationLocalHops([application])[application];

    internal static Dictionary<string, ApplicationLocalHop[]> ReadApplicationLocalHops(string[] applications)
    {
        var rows = ReadTcpOwners(AddressFamily.InterNetwork).Concat(ReadTcpOwners(AddressFamily.InterNetworkV6)).ToArray();
        var names = new Dictionary<uint, string>();
        var ancestors = new Dictionary<uint, string[]>();
        string Name(uint pid)
        {
            if (!names.TryGetValue(pid, out string name))
                names[pid] = name = ReadProcessImage(pid).Name;
            return name;
        }

        var result = applications.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(application => application,
            _ => new List<(IPEndPoint Endpoint, uint Pid, string Name)>(), StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.Where(row => row.State == 5 && IPAddress.IsLoopback(row.Remote.Address)))
        {
            // 连接表包含服务端接受的一端；只把本地主动连接到已确认监听端的流作为中转候选。
            if (rows.Any(other => other.State == 2 && other.Pid == row.Pid && Listens(other.Local, row.Local)))
                continue;
            var peer = rows.FirstOrDefault(other => other.State == 5 && other.Pid != row.Pid &&
                other.Local.Equals(row.Remote) && other.Remote.Equals(row.Local));
            if (peer == null || !rows.Any(other => other.State == 2 && other.Pid == peer.Pid &&
                Listens(other.Local, peer.Local))) continue;
            string peerName = Name(peer.Pid);
            if (peerName == null) continue;
            string name = Name(row.Pid);
            if (!ancestors.TryGetValue(row.Pid, out var parents))
                ancestors[row.Pid] = parents = NativeProcessTree.Ancestors(checked((int)row.Pid));
            foreach (var application in result.Keys)
            {
                if (!application.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                    !parents.Contains(application, StringComparer.OrdinalIgnoreCase)) continue;
                if (peerName.Equals(application, StringComparison.OrdinalIgnoreCase)) continue;
                result[application].Add((row.Remote, peer.Pid, peerName));
            }
        }
        return result.ToDictionary(pair => pair.Key, pair => pair.Value.GroupBy(hop => (hop.Endpoint, hop.Pid, hop.Name))
            .Select(group => new ApplicationLocalHop(group.Key.Endpoint.ToString(), group.Key.Name, group.Count(),
                group.Key.Pid == Environment.ProcessId)).ToArray(), StringComparer.OrdinalIgnoreCase);
    }

    private static bool Listens(IPEndPoint listener, IPEndPoint connection) =>
        listener.Port == connection.Port && (listener.Address.Equals(connection.Address) ||
            listener.Address.Equals(IPAddress.Any) || listener.Address.Equals(IPAddress.IPv6Any));

    private static TcpOwner[] ReadTcpOwners(AddressFamily family)
    {
        int size = 0;
        byte[] bytes = null;
        bool ipv6 = family == AddressFamily.InterNetworkV6;
        int rowSize = ipv6 ? 56 : 24;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            uint result = GetExtendedTcpTable(bytes, ref size, false, (int)family, 5, 0);
            if (result == 122 && size >= 4)
            {
                bytes = new byte[size];
                continue;
            }
            if (result != 0) throw new Win32Exception(checked((int)result));
            if (bytes == null || size < 4 || size > bytes.Length)
                throw new InvalidDataException("应用连接表长度无效。");
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
            if (count > (size - 4) / rowSize)
                throw new InvalidDataException("应用连接表行数无效。");
            var rows = new List<TcpOwner>();
            for (int index = 0; index < count; index++)
            {
                var row = bytes.AsSpan(4 + index * rowSize, rowSize);
                uint state = BinaryPrimitives.ReadUInt32LittleEndian(row[(ipv6 ? 48 : 0)..]);
                if (state is not (2 or 5)) continue;
                IPAddress local = ipv6 ? new(row[..16], BinaryPrimitives.ReadUInt32LittleEndian(row[16..])) :
                    new(row.Slice(4, 4));
                IPAddress remote = ipv6 ? new(row.Slice(24, 16), BinaryPrimitives.ReadUInt32LittleEndian(row[40..])) :
                    new(row.Slice(12, 4));
                rows.Add(new(new(local, BinaryPrimitives.ReadUInt16BigEndian(row[(ipv6 ? 20 : 8)..])),
                    new(remote, BinaryPrimitives.ReadUInt16BigEndian(row[(ipv6 ? 44 : 16)..])),
                    BinaryPrimitives.ReadUInt32LittleEndian(row[(rowSize - 4)..]), state));
            }
            return rows.ToArray();
        }
        throw new IOException("应用连接表正在变化，请重新诊断。");
    }
}
