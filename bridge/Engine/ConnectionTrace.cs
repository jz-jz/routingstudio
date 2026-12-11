using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;

namespace RoutingStudio;

internal enum ConnectionTraceContent { Unknown, Plaintext, Encrypted }

internal sealed record ConnectionTraceHeaders(int ipVersion, string sourceAddress, string destinationAddress,
    int hopLimit, int ipHeaderLength, ushort? ipChecksum, string protocol, ushort sourcePort, ushort destinationPort,
    int transportHeaderLength, int payloadLength, ushort transportChecksum, uint? tcpSequence,
    uint? tcpAcknowledgment, string tcpFlags, ushort? tcpWindow, ushort? tcpUrgent, ushort? udpLength);

internal sealed record ConnectionTraceItem(long sequence, string direction, DateTimeOffset time, string kind,
    int length, int capturedLength, bool truncated, string content, string hex, string text,
    ConnectionTraceHeaders headers);

internal sealed record ConnectionTracePage(bool recording, bool ended, long dropped, long nextAfter,
    bool hasMore, ConnectionTraceItem[] items);

internal sealed class ConnectionTraceStore
{
    internal static ConnectionTraceStore Shared { get; } = new();

    private const int MaxItemBytes = 64 * 1024;
    private const int MaxFlowBytes = 256 * 1024;
    private const int MaxFlowItems = 256;
    private const int MaxTotalBytes = 32 * 1024 * 1024;
    private const int MaxTotalItems = 8192;
    private const int MaxFlows = 256;
    private const int MaxPageItems = 16;

    private sealed class Flow(Guid id)
    {
        internal readonly Guid Id = id;
        internal readonly Queue<LinkedListNode<Entry>> Items = new();
        internal volatile bool Recording;
        internal bool Ended;
        internal int Bytes;
        internal long Dropped;
        internal long InactiveSince;
    }

    private sealed record Entry(Flow Flow, long Sequence, DateTimeOffset Time, string Kind, string Direction,
        ConnectionTraceContent Content, int Length, byte[] Bytes, NativeIpPacketInfo? PacketInfo);

    private readonly ConcurrentDictionary<Guid, Flow> flows = new();
    private readonly LinkedList<Entry> timeline = new();
    private readonly object gate = new();
    private int totalBytes;
    private long sequence;
    private long inactiveOrder;

    internal bool SetEnabled(Guid flowId, bool enabled)
    {
        if (!enabled)
        {
            Deactivate(flowId, ended: false);
            return true;
        }
        lock (gate)
        {
            if (!flows.TryGetValue(flowId, out var flow))
            {
                if (flows.Count == MaxFlows)
                {
                    // 优先释放最早停录的连接，保留用户仍在记录的连接。
                    var oldest = flows.Values.Where(item => !item.Recording).MinBy(item => item.InactiveSince);
                    if (oldest == null) return false;
                    while (oldest.Items.Count != 0) Evict(oldest);
                    flows.TryRemove(oldest.Id, out _);
                }
                flow = new Flow(flowId);
                flows[flowId] = flow;
            }
            if (flow.Ended) return false;
            flow.Recording = true;
            return true;
        }
    }

    internal bool IsRecording(Guid flowId) => flows.TryGetValue(flowId, out var flow) && flow.Recording;

    internal void Complete(Guid flowId) => Deactivate(flowId, ended: true);

    private void Deactivate(Guid flowId, bool ended)
    {
        lock (gate)
        {
            if (!flows.TryGetValue(flowId, out var flow) || flow.Ended) return;
            flow.Recording = false;
            flow.Ended = ended;
            flow.InactiveSince = ++inactiveOrder;
        }
    }

    // 方向以应用为准。kind 为 packet 或 stream，direction 为 outbound 或 inbound。
    internal bool Record(Guid flowId, ReadOnlyMemory<byte> bytes, string kind, string direction,
        ConnectionTraceContent content = ConnectionTraceContent.Unknown, NativeIpPacketInfo? packetInfo = null)
    {
        if (bytes.IsEmpty || !flows.TryGetValue(flowId, out var flow) || !flow.Recording) return false;
        // 转发线程只尝试一次，遇到读取、停录或其他写入时丢弃记录。
        if (!Monitor.TryEnter(gate))
        {
            Interlocked.Increment(ref flow.Dropped);
            return false;
        }
        try
        {
            if (!flow.Recording) return false;
            int length = Math.Min(bytes.Length, MaxItemBytes);
            while (flow.Items.Count == MaxFlowItems || flow.Bytes + length > MaxFlowBytes) Evict(flow);
            while (timeline.Count == MaxTotalItems || totalBytes + length > MaxTotalBytes)
                Evict(timeline.First.Value.Flow);

            var item = new Entry(flow, ++sequence, DateTimeOffset.UtcNow, kind, direction, content,
                bytes.Length, bytes[..length].ToArray(), packetInfo);
            flow.Items.Enqueue(timeline.AddLast(item));
            flow.Bytes += length;
            totalBytes += length;
            return true;
        }
        finally
        {
            Monitor.Exit(gate);
        }
    }

    private void Evict(Flow flow)
    {
        var node = flow.Items.Dequeue();
        timeline.Remove(node);
        flow.Bytes -= node.Value.Bytes.Length;
        totalBytes -= node.Value.Bytes.Length;
        Interlocked.Increment(ref flow.Dropped);
    }

    internal ConnectionTracePage Read(Guid flowId, long after, int limit = MaxPageItems)
    {
        limit = Math.Clamp(limit, 1, MaxPageItems);
        Entry[] items;
        bool recording, ended;
        long dropped;
        lock (gate)
        {
            if (!flows.TryGetValue(flowId, out var flow))
                return new ConnectionTracePage(false, false, 0, after, false, []);
            items = flow.Items.Select(node => node.Value).Where(item => item.Sequence > after)
                .Take(limit + 1).ToArray();
            recording = flow.Recording;
            ended = flow.Ended;
            dropped = Interlocked.Read(ref flow.Dropped);
        }
        bool hasMore = items.Length > limit;
        if (hasMore) items = items[..limit];
        // 格式化和解码在锁外执行，转发线程只复制有界字节。
        return new ConnectionTracePage(recording, ended, dropped, items.Length == 0 ? after : items[^1].Sequence,
            hasMore, Array.ConvertAll(items, Describe));
    }

    private static ConnectionTraceItem Describe(Entry item)
    {
        ReadOnlySpan<byte> bytes = item.Bytes;
        bool packet = item.Kind == "packet";
        var headers = packet ? DescribePacket(item, bytes) : null;
        string text = null;
        if (item.Content == ConnectionTraceContent.Plaintext && (!packet || headers != null))
        {
            var payload = packet ? bytes[(headers.ipHeaderLength + headers.transportHeaderLength)..] : bytes;
            var readable = new StringBuilder();
            foreach (char character in Encoding.UTF8.GetString(payload))
                readable.Append(char.IsControl(character) && character is not ('\n' or '\r' or '\t') ? '.' : character);
            text = readable.ToString();
        }

        return new ConnectionTraceItem(item.Sequence, item.Direction, item.Time, item.Kind, item.Length,
            bytes.Length, bytes.Length != item.Length,
            item.Content switch
            {
                ConnectionTraceContent.Plaintext => "plaintext",
                ConnectionTraceContent.Encrypted => "encrypted",
                _ => "unknown"
            },
            Convert.ToHexString(bytes), text, headers);
    }

    private static ConnectionTraceHeaders DescribePacket(Entry item, ReadOnlySpan<byte> bytes)
    {
        var info = item.PacketInfo.GetValueOrDefault();
        if (!item.PacketInfo.HasValue && NativeIpPacket.Read(bytes, out info) != NativeIpPacketStatus.Success)
            return null;

        bool ipv4 = info.IpVersion == 4;
        bool tcp = info.Protocol == ProtocolType.Tcp;
        var transport = bytes[info.IpHeaderLength..];
        return new ConnectionTraceHeaders(info.IpVersion, info.SourceAddress.ToString(), info.DestinationAddress.ToString(),
            bytes[ipv4 ? 8 : 7], info.IpHeaderLength, ipv4 ? Read16(bytes[10..]) : null, tcp ? "tcp" : "udp",
            info.SourcePort, info.DestinationPort, info.TransportHeaderLength, info.PayloadLength,
            Read16(transport[(tcp ? 16 : 6)..]), tcp ? info.TcpSequenceNumber : null,
            tcp ? info.TcpAcknowledgmentNumber : null, tcp ? info.TcpFlags.ToString() : null,
            tcp ? info.TcpWindow : null, tcp ? info.TcpUrgentPointer : null,
            tcp ? null : Read16(transport[4..]));
    }

    private static ushort Read16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16BigEndian(bytes);
}
