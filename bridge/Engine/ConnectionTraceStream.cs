using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace RoutingStudio;

// 仅包装已完成节点认证的应用流，不记录 HTTP/SOCKS/UniVPN 的认证握手。
internal sealed class ConnectionTraceStream(Stream inner, ProxyRequest request)
    : Stream, NativeProxyListener.IWriteHalfClose
{
    private bool encrypted = request.Port is 443 or 853;

    private void Record(ReadOnlyMemory<byte> bytes, string direction)
    {
        if (!ConnectionTraceStore.Shared.IsRecording(request.FlowId)) return;
        var content = Detect(bytes.Span, ref encrypted);
        ConnectionTraceStore.Shared.Record(request.FlowId, bytes, "stream", direction, content);
    }

    internal static ConnectionTraceContent Detect(ReadOnlySpan<byte> bytes, ref bool encrypted)
    {
        if (bytes.Length >= 3 && bytes[0] is >= 20 and <= 23 && bytes[1] == 3 && bytes[2] <= 4)
            encrypted = true;
        if (encrypted) return ConnectionTraceContent.Encrypted;
        if (bytes.IsEmpty) return ConnectionTraceContent.Unknown;
        // 不将二进制协议伪装成明文；原始字节始终可查。
        try
        {
            var text = new UTF8Encoding(false, true).GetString(bytes);
            return text.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t'))
                ? ConnectionTraceContent.Unknown : ConnectionTraceContent.Plaintext;
        }
        catch (DecoderFallbackException) { return ConnectionTraceContent.Unknown; }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int count = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (count > 0) Record(buffer[..count], "inbound");
        return count;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        Record(buffer, "outbound");
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int received = inner.Read(buffer, offset, count);
        if (received > 0) Record(buffer.AsMemory(offset, received), "inbound");
        return received;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        inner.Write(buffer, offset, count);
        Record(buffer.AsMemory(offset, count), "outbound");
    }

    public async ValueTask ShutdownWriteAsync(CancellationToken cancellationToken)
    {
        switch (inner)
        {
            case NativeProxyListener.IWriteHalfClose duplex:
                await duplex.ShutdownWriteAsync(cancellationToken).ConfigureAwait(false);
                break;
            case NetworkStream network:
                network.Socket.Shutdown(SocketShutdown.Send);
                break;
            case SslStream tls:
                await tls.ShutdownAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
                break;
            default: throw new InvalidOperationException("应用流未实现写半关闭。");
        }
    }

    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    public override ValueTask DisposeAsync() => inner.DisposeAsync();
    public override bool CanRead => inner.CanRead;
    public override bool CanWrite => inner.CanWrite;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
