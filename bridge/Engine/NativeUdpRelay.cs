using System.Buffers;
using System.Net.Sockets;

namespace RoutingStudio;

internal sealed class NativeUdpRelay : IAsyncDisposable
{
    internal const int MaxDatagramSize = 65507;

    private readonly Socket socket;
    private readonly CancellationTokenSource stop;
    private readonly CancellationToken lifetime;
    private readonly SemaphoreSlim sendGate = new(1);
    private readonly object lifecycle = new();
    private readonly Action<int, bool> count;
    private Task cancelling;

    internal NativeUdpRelay(Socket socket, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onReply,
        Action<int, bool> count, Action<Exception> onClosed, CancellationToken cancellation)
    {
        this.socket = socket;
        this.count = count;
        stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        lifetime = stop.Token;
        Completion = ReceiveAsync(onReply, onClosed);
    }

    // 回包串行交付。回调需遵守取消，且不能等待自身会话停止；内存仅在回调返回前有效。
    internal Task Completion { get; }

    internal async ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellation = default)
    {
        if (payload.Length > MaxDatagramSize) throw new InvalidDataException("UDP 请求超过支持的数据报大小。");
        lifetime.ThrowIfCancellationRequested();
        using var linked = cancellation.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(lifetime, cancellation) : null;
        var token = linked?.Token ?? lifetime;
        await sendGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            int sent = await socket.SendAsync(payload, SocketFlags.None, token).ConfigureAwait(false);
            if (sent != payload.Length) throw new IOException("UDP 请求未完整发送。");
            count(sent, true);
        }
        catch (ObjectDisposedException) when (lifetime.IsCancellationRequested)
        {
            throw new OperationCanceledException(lifetime);
        }
        finally { sendGate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        try { await RequestStop().ConfigureAwait(false); }
        finally { await Completion.ConfigureAwait(false); }
    }

    private Task RequestStop()
    {
        lock (lifecycle) return cancelling ??= stop.CancelAsync();
    }

    private async Task ReceiveAsync(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onReply, Action<Exception> onClosed)
    {
        const int maxReceive = ushort.MaxValue;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(maxReceive);
        Exception problem = null;
        try
        {
            while (true)
            {
                lifetime.ThrowIfCancellationRequested();
                int length = await socket.ReceiveAsync(buffer.AsMemory(0, maxReceive), SocketFlags.None, lifetime)
                    .ConfigureAwait(false);
                count(length, false);
                try { await onReply(buffer.AsMemory(0, length), lifetime).ConfigureAwait(false); }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
                catch (Exception error) { throw new InvalidOperationException("UDP 回包回调失败。", error); }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            problem = error;
            throw;
        }
        finally
        {
            try { await RequestStop().ConfigureAwait(false); }
            catch (Exception error)
            {
                problem ??= error;
                throw;
            }
            finally
            {
                socket.Dispose();
                // 回收前等待计数中的发送完成，避免关闭事件之后重新发布活动连接。
                await sendGate.WaitAsync().ConfigureAwait(false);
                sendGate.Release();
                stop.Dispose();
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                onClosed(problem);
            }
        }
    }
}
