using System.Buffers.Binary;
using System.ComponentModel;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace RoutingStudio;

// https://github.com/basil00/WinDivert/blob/v2.2.2/include/windivert.h#L126
[StructLayout(LayoutKind.Explicit, Size = 80)]
internal struct NativeDivertAddress
{
    // x64 的 UINT32 位域依声明顺序从低位分配；NETWORK 联合体从偏移 16 开始。
    internal const uint Sniffed = 1u << 16, Outbound = 1u << 17, Loopback = 1u << 18,
        Impostor = 1u << 19, Ipv6 = 1u << 20, IpChecksum = 1u << 21,
        TcpChecksum = 1u << 22, UdpChecksum = 1u << 23;
    [FieldOffset(0)] internal long Timestamp;
    [FieldOffset(8)] internal uint Flags;
    [FieldOffset(16)] internal uint IfIdx;
    [FieldOffset(20)] internal uint SubIfIdx;

    internal readonly bool Has(uint value) => (Flags & value) != 0;
    internal readonly bool IsNetworkPacket => (Flags & 0xffff) == 0;

    internal readonly NativeDivertAddress WithValidatedChecksums(NativeIpPacketInfo info)
    {
        var address = this;
        address.Flags = (Flags & ~(IpChecksum | TcpChecksum | UdpChecksum)) |
            (info.IpVersion == 4 ? IpChecksum : 0) |
            (info.Protocol == ProtocolType.Tcp ? TcpChecksum : UdpChecksum);
        return address;
    }
}

internal readonly record struct NativeDivertMetadata(long Timestamp, uint IfIdx, uint SubIfIdx, uint Flags)
{
    internal int InterfaceIndex => checked((int)IfIdx);
    internal long Generation { get; init; }
    internal NativeNatFlow OriginalFlow { get; init; }

    internal bool MatchesReply(NativeIpPacketInfo reply) =>
        reply.Protocol == OriginalFlow.Protocol &&
        reply.SourceAddress.Equals(OriginalFlow.DestinationAddress) &&
        reply.SourcePort == OriginalFlow.DestinationPort &&
        reply.DestinationAddress.Equals(OriginalFlow.SourceAddress) &&
        reply.DestinationPort == OriginalFlow.SourcePort;
}

internal sealed class NativeDivertPacket(
    byte[] normalized, NativeIpPacketInfo info, NativeDivertAddress address, long generation)
{
    private int _reinjectStarted;
    internal ReadOnlyMemory<byte> Bytes => Normalized;
    internal NativeIpPacketInfo Info { get; } = info;
    internal NativeDivertMetadata Metadata { get; } =
        new(address.Timestamp, address.IfIdx, address.SubIfIdx, address.Flags)
        {
            Generation = generation,
            OriginalFlow = new NativeNatFlow(info.Protocol, info.SourceAddress, info.SourcePort,
                info.DestinationAddress, info.DestinationPort)
        };
    internal readonly byte[] Normalized = normalized;
    internal readonly NativeDivertAddress ReinjectAddress = address.WithValidatedChecksums(info);
    internal bool ClaimOriginal() => Interlocked.Exchange(ref _reinjectStarted, 1) == 0;
}

// 单包未通过或不能注入；捕获循环可丢弃该包，句柄并未整体失效。
internal sealed class NativeDivertPacketException(string message, Exception inner = null) : IOException(message, inner);

internal sealed class NativeDivertStartupException(NativeDivertDevice device, Exception startup, Exception cleanup)
    : AggregateException("WinDivert 启动失败且物理接管尚未确认恢复。", startup, cleanup)
{
    internal NativeDivertDevice Device { get; } = device;
}

internal readonly record struct NativeDivertDecodeCount(string Stage, string Status, int IpVersion,
    string Transport, int ChecksumBits, long Count);

internal sealed record NativeDivertReceiveSnapshot(long RecvSuccess, long Recv122, long RecvError,
    long InvalidLength, long InvalidNetworkEvent, long NotOutbound, long Loopback, long MissingIfIdx,
    long TunIfIdx, long DecodeRejected, long AddressFamilyMismatch, long QueueFull,
    NativeDivertDecodeCount[] DecodeCounts);

internal sealed partial class NativeDivertDevice : IAsyncDisposable
{
    // 2.2.2 的 dll/windivert.c 使用 WINDIVERT_DEVICE_NAME，其值在 include/windivert_device.h 中定义。
    private const string ServiceName = "WinDivert";
    private const int NetworkLayer = 0;
    // WinDivert 2.2.2 公开头文件：NO_INSTALL=0x0010，版本 GetParam 参数为 3/4。
    private const ulong NoInstall = 0x0010;
    private const int VersionMajor = 3, VersionMinor = 4;
    private const uint LoadLibrarySearchSystem32 = 0x800;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorNoData = 232, ErrorOperationAborted = 995, ErrorInvalidHandle = 6;
    private const int ErrorInsufficientBuffer = 122, ErrorHostUnreachable = 1232;
    private const int ShutdownBoth = 3;
    private const int MaximumPacketSize = 40 + 0xffff, ReceiveCapacity = 256;
    private enum DecodeStage { Read, Normalize, ReadAfterNormalize, NormalizeMissingUdp, ReadAfterMissingUdp }
    private const int DecodeFamilies = 3, DecodeTransports = 3, ChecksumCombinations = 8;
    private static readonly DecodeStage[] DecodeStages = Enum.GetValues<DecodeStage>();
    private static readonly NativeIpPacketStatus[] DecodeStatuses = Enum.GetValues<NativeIpPacketStatus>();
    private static readonly object OpenGate = new();
    // 未确认关闭的设备必须继续持有 DLL、驱动文件与原始句柄，供恢复重试。
    private static NativeDivertDevice activeDevice;
    private static long nextGeneration;
    private readonly long _generation = Interlocked.Increment(ref nextGeneration);
    private readonly uint _tunInterfaceIndex;
    private readonly VerifiedModule _files;
    private readonly DivertHandle _handle;
    private readonly IntPtr _nativeHandle;
    private readonly ReceiveDelegate _receive;
    private readonly SendDelegate _send;
    private readonly ShutdownDelegate _shutdown;
    private readonly Channel<NativeDivertPacket> _packets = Channel.CreateBounded<NativeDivertPacket>(
        new BoundedChannelOptions(ReceiveCapacity) { SingleWriter = true });
    private readonly TaskCompletionSource _readerEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _sendGate = new();
    private readonly object _closeGate = new();
    private Task _closingTask;
    private volatile bool _closing;
    private volatile bool _resourcesReleased;
    private Exception _receiveFailure;
    private long _dropped;
    private long _recvSuccess, _recv122, _recvError, _invalidLength, _invalidNetworkEvent;
    private long _notOutbound, _loopback, _missingIfIdx, _tunIfIdx, _decodeRejected, _addressFamilyMismatch, _queueFull;
    // IP 只分未知、IPv4、IPv6；传输只分其它、TCP、UDP；不保存任何报文或端点。
    private readonly long[,,,,] _decodeCounts = new long[DecodeStages.Length, DecodeStatuses.Length,
        DecodeFamilies, DecodeTransports, ChecksumCombinations];

    internal long DroppedPackets => Interlocked.Read(ref _dropped);

    internal NativeDivertReceiveSnapshot Snapshot => new(
        Interlocked.Read(ref _recvSuccess), Interlocked.Read(ref _recv122), Interlocked.Read(ref _recvError),
        Interlocked.Read(ref _invalidLength), Interlocked.Read(ref _invalidNetworkEvent),
        Interlocked.Read(ref _notOutbound), Interlocked.Read(ref _loopback), Interlocked.Read(ref _missingIfIdx),
        Interlocked.Read(ref _tunIfIdx), Interlocked.Read(ref _decodeRejected),
        Interlocked.Read(ref _addressFamilyMismatch), Interlocked.Read(ref _queueFull), GetDecodeCounts());

    private NativeDivertDecodeCount[] GetDecodeCounts()
    {
        var result = new List<NativeDivertDecodeCount>();
        foreach (DecodeStage stage in DecodeStages)
        foreach (NativeIpPacketStatus status in DecodeStatuses)
        for (int family = 0; family < DecodeFamilies; family++)
        for (int transport = 0; transport < DecodeTransports; transport++)
        for (int bits = 0; bits < ChecksumCombinations; bits++)
        {
            long count = Interlocked.Read(ref _decodeCounts[(int)stage, (int)status, family, transport, bits]);
            if (count != 0)
                result.Add(new NativeDivertDecodeCount(stage.ToString(), status.ToString(),
                    family switch { 1 => 4, 2 => 6, _ => 0 },
                    transport switch { 1 => "Tcp", 2 => "Udp", _ => "Other" }, bits, count));
        }
        return result.ToArray();
    }

    private NativeDivertDevice(VerifiedModule files, DivertHandle handle, uint tunInterfaceIndex,
        ReceiveDelegate receive, SendDelegate send, ShutdownDelegate shutdown)
    {
        _files = files;
        _handle = handle;
        _nativeHandle = handle.DangerousGetHandle();
        _tunInterfaceIndex = tunInterfaceIndex;
        _receive = receive;
        _send = send;
        _shutdown = shutdown;
    }

    // 摘要由隔离测试从仓库的依赖锁读取，不从 DLL 所在目录读取。
    internal static void Probe(string dllPath, string expectedDllSha256, string expectedDriverSha256,
        Action whileOpen = null)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            RuntimeInformation.OSArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("WinDivert 探针需要 Windows x64 和 x64 测试进程。");
        if (Environment.GetEnvironmentVariable("CI") != "true" ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows")
            throw new InvalidOperationException("只允许在 GitHub 托管的 Windows CI 中调用 WinDivert 探针。");
        using var files = LoadVerifiedModule(dllPath, expectedDllSha256, expectedDriverSha256);
        using var handle = new DivertHandle(GetExport<CloseDelegate>(files.Library, "WinDivertClose"));
        lock (OpenGate)
        {
            RequireFreshDriver();
            handle.Open(GetExport<OpenDelegate>(files.Library, "WinDivertOpen"), "false", 0);
        }
        // 隔离回归在旧目录句柄存活期间打开新目录，不能依赖关闭后驱动恰好仍在。
        whileOpen?.Invoke();
        handle.Dispose();
        if (handle.CloseError is int error)
            throw Win32Failure("WinDivertClose 关闭探针句柄", error);
    }

    internal static Task<NativeDivertDevice> StartAsync(string dllPath, string expectedDllSha256,
        string expectedDriverSha256, int tunInterfaceIndex, CancellationToken cancellation)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tunInterfaceIndex);
        // 只有启动会进线程池；同步 Recv 由专属线程承担。
        return Task.Run(() => Start(dllPath, expectedDllSha256, expectedDriverSha256,
            (uint)tunInterfaceIndex, cancellation), cancellation);
    }

    private static NativeDivertDevice Start(string dllPath, string dllHash, string driverHash, uint tunInterfaceIndex,
        CancellationToken cancellation)
    {
        VerifiedModule files = LoadVerifiedModule(dllPath, dllHash, driverHash);
        DivertHandle handle = null;
        NativeDivertDevice device = null;
        bool readerStarted = false;
        try
        {
            var library = files.Library;
            var receive = GetExport<ReceiveDelegate>(library, "WinDivertRecv");
            var send = GetExport<SendDelegate>(library, "WinDivertSend");
            var shutdown = GetExport<ShutdownDelegate>(library, "WinDivertShutdown");
            var getParam = GetExport<GetParamDelegate>(library, "WinDivertGetParam");
            handle = new DivertHandle(GetExport<CloseDelegate>(library, "WinDivertClose"));
            lock (OpenGate)
            {
                cancellation.ThrowIfCancellationRequested();
                if (activeDevice != null)
                    throw new InvalidOperationException("RoutingStudio 已有 WinDivert 物理接管句柄。");
                bool existing = NativeDivertService.VerifyExistingOrAbsent(files.Driver, driverHash, out var existingSys);
                files.ExistingDriver = existingSys;
                handle.Open(GetExport<OpenDelegate>(library, "WinDivertOpen"), BuildFilter(tunInterfaceIndex),
                    existing ? NoInstall : 0);
                device = new NativeDivertDevice(files, handle, tunInterfaceIndex, receive, send, shutdown);
                activeDevice = device;
                NativeDivertService.VerifyVersion(handle.GetParam(getParam, VersionMajor),
                    handle.GetParam(getParam, VersionMinor));
            }
            cancellation.ThrowIfCancellationRequested();
            new Thread(device.ReadLoop) { IsBackground = true, Name = "RoutingStudio WinDivert receive" }.Start();
            readerStarted = true;
            return device;
        }
        catch (Exception failure)
        {
            if (device == null)
            {
                try { handle?.Dispose(); }
                finally { files.Dispose(); }
            }
            else RollbackStartup(device, failure, readerStarted);
            throw;
        }
    }

    private static void RollbackStartup(NativeDivertDevice device, Exception failure, bool readerStarted)
    {
        if (!readerStarted) device._readerEnded.TrySetResult();
        try { device.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        catch (Exception cleanup)
        {
            if (!device.RecoveryConfirmed)
                throw new NativeDivertStartupException(device, failure, cleanup);
            throw new AggregateException("WinDivert 启动及收尾报告失败。", failure, cleanup);
        }
    }

    // https://reqrypt.org/windivert-doc.html#filter_language
    // IPv4/IPv6 DHCP 在单播续租时仍须通过。组播和有限广播留给 Windows；定向广播按捕获接口的实时前缀判断。
    // 2.2.2 的 DSL 只允许否定单个测试，DHCP 端口对须用等价的逐项不等式。
    internal static string BuildFilter(uint tunInterfaceIndex)
    {
        ArgumentOutOfRangeException.ThrowIfZero(tunInterfaceIndex);
        string index = tunInterfaceIndex.ToString(CultureInfo.InvariantCulture);
        return $"outbound and !loopback and ifIdx != {index} and (tcp or udp) and " +
            "(not ip or (ip.DstAddr != 255.255.255.255 and " +
            "(ip.DstAddr < 127.0.0.0 or ip.DstAddr > 127.255.255.255) and " +
            "(ip.DstAddr < 224.0.0.0 or ip.DstAddr > 239.255.255.255))) and " +
            "(not ipv6 or (ipv6.DstAddr != ::1 and ipv6.DstAddr < ff00::)) and " +
            "(not udp or ((udp.SrcPort != 68 or udp.DstPort != 67) and " +
            "(udp.SrcPort != 67 or udp.DstPort != 68) and " +
            "(udp.SrcPort != 546 or udp.DstPort != 547) and (udp.SrcPort != 547 or udp.DstPort != 546)))";
    }

    internal async ValueTask<NativeDivertPacket> ReadPacketAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            ThrowIfReceiveStopped();
            NativeDivertPacket packet = await _packets.Reader.ReadAsync(cancellation).ConfigureAwait(false);
            ThrowIfReceiveStopped();
            return packet;
        }
        catch (ChannelClosedException error) when (error.InnerException != null)
        {
            ExceptionDispatchInfo.Throw(error.InnerException);
            throw;
        }
        catch (ChannelClosedException error)
        {
            throw new IOException("WinDivert 物理接管已停止。", error);
        }
    }

    internal ValueTask ReinjectOriginalAsync(NativeDivertPacket packet, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(packet);
        cancellation.ThrowIfCancellationRequested();
        if (!NativeEgress.MatchesOwnedOutbound(packet.Metadata.OriginalFlow, packet.Metadata.InterfaceIndex,
            packet.Metadata.Timestamp))
            throw new NativeDivertPacketException("原包已没有有效的自有物理套接字登记。");
        ReinjectCaptured(packet, cancellation);
        return ValueTask.CompletedTask;
    }

    internal bool TryReinjectDirectedBroadcast(NativeDivertPacket packet, CancellationToken cancellation)
    {
        if (packet.Info.Protocol != ProtocolType.Udp ||
            !NativeEgress.IsDirectedBroadcast(packet.Metadata.IfIdx, packet.Info.DestinationAddress))
            return false;
        // 保留源地址、端口与负载，由 Windows 现有的本地 /32 路由选网卡。
        ReinjectCaptured(packet, cancellation);
        return true;
    }

    private void ReinjectCaptured(NativeDivertPacket packet, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (packet.Metadata.Generation != _generation)
            throw new ArgumentException("物理原包不属于本次 WinDivert 接管。", nameof(packet));
        if (!packet.ClaimOriginal())
            throw new InvalidOperationException("同一个 WinDivert 原包不能重复回送。");
        // 同一优先级不会再次截获；回送原报文，只修正了必要的校验和。
        SendPacket(packet.Normalized, packet.ReinjectAddress, cancellation);
    }

    internal ValueTask InjectInboundAsync(ReadOnlyMemory<byte> reply, NativeDivertMetadata metadata,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (metadata.Generation != _generation || metadata.IfIdx == 0 || metadata.IfIdx == _tunInterfaceIndex ||
            (metadata.Flags & (0xffffu | NativeDivertAddress.Outbound | NativeDivertAddress.Loopback))
            != NativeDivertAddress.Outbound)
            throw new ArgumentException("入站回包缺少本次物理出站流的接口元数据。", nameof(metadata));
        if (NativeIpPacket.Read(reply.Span, out NativeIpPacketInfo info) != NativeIpPacketStatus.Success ||
            (info.IpVersion == 6) != ((metadata.Flags & NativeDivertAddress.Ipv6) != 0) ||
            !metadata.MatchesReply(info) ||
            (info.Protocol == ProtocolType.Udp &&
                BinaryPrimitives.ReadUInt16BigEndian(reply.Span[(info.IpHeaderLength + 6)..]) == 0))
            throw new InvalidDataException("WinDivert 入站回包未匹配原流，或结构及校验和无效。");

        // 出站过滤器不捕获这里的入站回包；接口索引来自该流原包，而不是默认物理网卡。
        var address = new NativeDivertAddress
        {
            Timestamp = metadata.Timestamp,
            IfIdx = metadata.IfIdx,
            SubIfIdx = metadata.SubIfIdx,
            Flags = info.IpVersion == 6 ? NativeDivertAddress.Ipv6 : 0
        }.WithValidatedChecksums(info);
        SendPacket(reply.ToArray(), address, cancellation);
        return ValueTask.CompletedTask;
    }

    private void ReadLoop()
    {
        Exception failure = null;
        try
        {
            byte[] buffer = new byte[MaximumPacketSize];
            while (!_closing)
            {
                if (_receive(_nativeHandle, buffer, (uint)buffer.Length, out uint count, out var address) == 0)
                {
                    int error = Marshal.GetLastPInvokeError();
                    if (_closing && error is ErrorNoData or ErrorOperationAborted or ErrorInvalidHandle)
                        break;
                    // WinDivertRecv 文档：122 表示此包大于缓冲区，不表示捕获句柄失效。
                    if (error == ErrorInsufficientBuffer)
                    {
                        CountDrop(ref _recv122);
                        continue;
                    }
                    Interlocked.Increment(ref _recvError);
                    throw Win32Failure("接收 WinDivert 物理报文", error);
                }
                Interlocked.Increment(ref _recvSuccess);
                if (_closing) break;
                if (count == 0 || count > buffer.Length)
                {
                    Interlocked.Increment(ref _invalidLength);
                    throw new InvalidDataException("WinDivert NETWORK ABI 返回了无效的报文长度或事件。");
                }
                if (!address.IsNetworkPacket)
                {
                    Interlocked.Increment(ref _invalidNetworkEvent);
                    throw new InvalidDataException("WinDivert NETWORK ABI 返回了无效的报文长度或事件。");
                }
                if (!address.Has(NativeDivertAddress.Outbound)) CountDrop(ref _notOutbound);
                else if (address.Has(NativeDivertAddress.Loopback)) CountDrop(ref _loopback);
                else if (address.IfIdx == 0) CountDrop(ref _missingIfIdx);
                else if (address.IfIdx == _tunInterfaceIndex) CountDrop(ref _tunIfIdx);
                else if (!TryDecode(buffer.AsSpan(0, (int)count), address, _generation, _decodeCounts,
                    out NativeDivertPacket packet, out bool familyMismatch))
                {
                    if (familyMismatch) CountDrop(ref _addressFamilyMismatch);
                    else CountDrop(ref _decodeRejected);
                }
                else if (!_packets.Writer.TryWrite(packet)) CountDrop(ref _queueFull);
            }
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            Volatile.Write(ref _receiveFailure, failure);
            _packets.Writer.TryComplete(failure);
            _readerEnded.TrySetResult();
            CompleteRecovery();
            if (failure != null) _ = BeginClose();
        }
    }

    private void CountDrop(ref long reason)
    {
        Interlocked.Increment(ref reason);
        Interlocked.Increment(ref _dropped);
    }

    private void ThrowIfReceiveStopped()
    {
        if (!_closing) return;
        if (Volatile.Read(ref _receiveFailure) is { } error)
            ExceptionDispatchInfo.Throw(error);
        throw new IOException("WinDivert 物理接管已停止。");
    }

    internal static bool TryDecode(ReadOnlySpan<byte> captured, NativeDivertAddress address, long generation,
        out NativeDivertPacket packet)
    {
        if (!address.IsNetworkPacket || !address.Has(NativeDivertAddress.Outbound) ||
            address.Has(NativeDivertAddress.Loopback) || address.IfIdx == 0)
        {
            packet = null;
            return false;
        }
        return TryDecode(captured, address, generation, null, out packet, out _);
    }

    private static bool TryDecode(ReadOnlySpan<byte> captured, NativeDivertAddress address, long generation,
        long[,,,,] counts, out NativeDivertPacket packet, out bool familyMismatch)
    {
        packet = null;
        familyMismatch = false;
        int family = 0, transport = 0, bits = 0;
        if (counts != null && !captured.IsEmpty)
        {
            family = (captured[0] >> 4) switch { 4 => 1, 6 => 2, _ => 0 };
            int protocol = family == 1 ? 9 : family == 2 ? 6 : -1;
            if (protocol >= 0 && protocol < captured.Length)
                transport = captured[protocol] switch { 6 => 1, 17 => 2, _ => 0 };
            // 仅保留三个驱动声明的有效位：IPv4=1、TCP=2、UDP=4。
            bits = (int)((address.Flags >> 21) & 7);
        }

        void Count(DecodeStage stage, NativeIpPacketStatus status)
        {
            if (counts != null)
                Interlocked.Increment(ref counts[(int)stage, (int)status, family, transport, bits]);
        }

        var status = NativeIpPacket.Read(captured, out NativeIpPacketInfo info);
        Count(DecodeStage.Read, status);
        if (status is not (NativeIpPacketStatus.Success or NativeIpPacketStatus.InvalidChecksum))
            return false;
        byte[] normalized = captured.ToArray();
        if (status == NativeIpPacketStatus.InvalidChecksum)
        {
            // WinDivert 2.2.2 从 NDIS 发送卸载位推导 IPChecksum，未实算 IPv4 头。
            // 仅在已核对的物理出站副本上补算 IPv4 头；传输层为有效时仍严格验算。
            status = NativeIpPacket.NormalizeCapturedChecksums(normalized, ipChecksumValid: false,
                tcpChecksumValid: address.Has(NativeDivertAddress.TcpChecksum),
                udpChecksumValid: address.Has(NativeDivertAddress.UdpChecksum));
            Count(DecodeStage.Normalize, status);
            if (status != NativeIpPacketStatus.Success) return false;
            status = NativeIpPacket.Read(normalized, out info);
            Count(DecodeStage.ReadAfterNormalize, status);
            if (status != NativeIpPacketStatus.Success)
                return false;
        }

        // IPv4 UDP 的零值可以通过严格 Read，但表示未填写，不能以“已校验”标志回送。
        if (info.Protocol == ProtocolType.Udp &&
            BinaryPrimitives.ReadUInt16BigEndian(normalized.AsSpan(info.IpHeaderLength + 6)) == 0)
        {
            status = NativeIpPacket.NormalizeCapturedChecksums(normalized, ipChecksumValid: false,
                tcpChecksumValid: true, udpChecksumValid: false);
            Count(DecodeStage.NormalizeMissingUdp, status);
            if (status != NativeIpPacketStatus.Success) return false;
            status = NativeIpPacket.Read(normalized, out info);
            Count(DecodeStage.ReadAfterMissingUdp, status);
            if (status != NativeIpPacketStatus.Success)
                return false;
        }
        familyMismatch = (info.IpVersion == 6) != address.Has(NativeDivertAddress.Ipv6);
        if (familyMismatch)
            return false;
        packet = new NativeDivertPacket(normalized, info, address, generation);
        return true;
    }

    private void SendPacket(byte[] packet, NativeDivertAddress address, CancellationToken cancellation)
    {
        lock (_sendGate)
        {
            cancellation.ThrowIfCancellationRequested();
            if (_closing) throw new IOException("WinDivert 物理接管已停止。");
            System.Diagnostics.Debug.Assert(
                NativeIpPacket.Read(packet, out NativeIpPacketInfo verified) == NativeIpPacketStatus.Success &&
                (verified.Protocol != ProtocolType.Udp ||
                 BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(verified.IpHeaderLength + 6)) != 0),
                "WinDivertSend 的报文必须已填写并通过校验和检查。");
            if (_send(_nativeHandle, packet, (uint)packet.Length, out uint sent, in address) == 0)
            {
                int error = Marshal.GetLastPInvokeError();
                cancellation.ThrowIfCancellationRequested();
                if (_closing && error is ErrorNoData or ErrorOperationAborted or ErrorInvalidHandle)
                    throw new IOException("WinDivert 物理接管已停止。");
                // 官方 Send 将 impostor 的 TTL/HopLimit 耗尽报告成 1232，只影响此包。
                if (error == ErrorHostUnreachable)
                    throw new NativeDivertPacketException("WinDivert 无法注入此报文（Win32 1232）。",
                        new Win32Exception(error));
                throw Win32Failure("注入 WinDivert 报文", error);
            }
            if (sent != (uint)packet.Length)
                throw new InvalidOperationException("WinDivertSend 返回成功，但注入长度与报文不一致。");
        }
    }

    public ValueTask DisposeAsync() => new(BeginClose());
    internal bool RecoveryConfirmed => _resourcesReleased;
    internal Task ClosingTask => _closingTask ?? Task.CompletedTask;

    private Task BeginClose()
    {
        lock (_closeGate)
        {
            _closing = true;
            if (RecoveryConfirmed) return Task.CompletedTask;
            if (_closingTask == null || _closingTask.IsCompleted)
                _closingTask = CloseCoreAsync();
            return _closingTask;
        }
    }

    private async Task CloseCoreAsync()
    {
        int? shutdownError = null;
        try
        {
            if (!_handle.IsClosed && _shutdown(_nativeHandle, ShutdownBoth) == 0)
            {
                shutdownError = Marshal.GetLastPInvokeError();
                // 正常情况下 Shutdown 唤醒接收线程；失败时关闭句柄以撤下过滤器并中断接收。
                lock (_sendGate) _handle.TryClose();
            }
            // 关闭句柄后接收线程通常立即退出；驱动异常时不能让停止永久等待。
            await _readerEnded.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            _packets.Writer.TryComplete();
            while (_packets.Reader.TryRead(out _)) { }
        }
        finally
        {
            try
            {
                lock (_sendGate) _handle.TryClose();
            }
            finally { CompleteRecovery(); }
        }
        if (_handle.CloseError is int closeError)
            throw Win32Failure("WinDivertClose 关闭物理接管句柄", closeError);
        if (shutdownError is int error)
            throw Win32Failure("WinDivertShutdown 停止物理接管", error);
    }

    private void CompleteRecovery()
    {
        lock (_closeGate)
        {
            if (_resourcesReleased || !_readerEnded.Task.IsCompleted ||
                !_handle.IsClosed || _handle.CloseError != null) return;
            // 接收线程已离开原生调用且句柄确实关闭后，才能卸载 DLL 和解除独占。
            _files.Dispose();
            lock (OpenGate)
                if (ReferenceEquals(activeDevice, this)) activeDevice = null;
            _resourcesReleased = true;
        }
    }

    private static VerifiedModule LoadVerifiedModule(string dllPath, string expectedDllSha256, string expectedDriverSha256)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            RuntimeInformation.OSArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("WinDivert 物理接管需要 Windows x64 和 x64 进程。");
        if (!NativeTunDevice.IsElevated)
            throw new Win32Exception(5, "WinDivert 需要管理员权限（Win32 5）。");
        if (!Path.IsPathFullyQualified(dllPath))
            throw new ArgumentException("请指定可信暂存目录内 WinDivert.dll 的绝对路径。", nameof(dllPath));
        dllPath = Path.GetFullPath(dllPath);
        string root = Path.GetPathRoot(dllPath)!;
        if (root.Length != 3 || root[1] != ':' || new DriveInfo(root).DriveType != DriveType.Fixed ||
            dllPath.AsSpan(root.Length).Contains(':') ||
            !string.Equals(Path.GetFileName(dllPath), "WinDivert.dll", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("WinDivert.dll 必须位于本地固定磁盘的可信暂存目录。", nameof(dllPath));

        var directory = new DirectoryInfo(Path.GetDirectoryName(dllPath)!);
        for (DirectoryInfo entry = directory; entry != null; entry = entry.Parent)
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"WinDivert 路径不能经过重解析点：{entry.FullName}");

        string driverPath = Path.Combine(directory.FullName, "WinDivert64.sys");
        // Stage 校验签名；运行时复核两份锁定哈希，持有只读句柄直到关闭。
        FileStream dll = null, driver = null;
        ModuleHandle library = null;
        try
        {
            dll = OpenVerifiedFile(dllPath, expectedDllSha256);
            driver = OpenVerifiedFile(driverPath, expectedDriverSha256);
            library = LoadLibraryExW(dllPath, IntPtr.Zero, LoadLibrarySearchSystem32);
            if (library.IsInvalid) throw Win32Failure("加载 WinDivert.dll", Marshal.GetLastPInvokeError());
            return new VerifiedModule(dll, driver, library);
        }
        catch
        {
            library?.Dispose();
            driver?.Dispose();
            dll?.Dispose();
            throw;
        }
    }

    private sealed class VerifiedModule(FileStream dll, FileStream driver, ModuleHandle library) : IDisposable
    {
        internal FileStream Driver { get; } = driver;
        internal FileStream ExistingDriver { get; set; }
        internal ModuleHandle Library { get; } = library;

        public void Dispose()
        {
            try { Library.Dispose(); }
            finally
            {
                try { ExistingDriver?.Dispose(); }
                finally
                {
                    try { Driver.Dispose(); }
                    finally { dll.Dispose(); }
                }
            }
        }
    }

    private static FileStream OpenVerifiedFile(string path, string expectedSha256)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException($"WinDivert 仅允许普通文件：{path}");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), expectedSha256,
                    StringComparison.OrdinalIgnoreCase))
                throw new NativeDivertValidationException(NativeDivertRejection.Fingerprint);
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void RequireFreshDriver()
    {
        // Open 会复用已有驱动；因此已存在服务时不能证明本次暂存驱动可加载。
        using var manager = OpenSCManagerW(null, null, 1); // SC_MANAGER_CONNECT
        if (manager.IsInvalid) throw Win32Failure("查询 WinDivert 的服务控制管理器", Marshal.GetLastPInvokeError());
        using var service = OpenServiceW(manager, ServiceName, 4); // SERVICE_QUERY_STATUS
        if (!service.IsInvalid)
            throw new InvalidOperationException("托管测试机已有 WinDivert 服务，无法验证本次暂存驱动首次加载。");
        int error = Marshal.GetLastPInvokeError();
        if (error != ErrorServiceDoesNotExist)
            throw Win32Failure("检查是否已存在 WinDivert 服务", error);
    }

    private static T GetExport<T>(ModuleHandle library, string name) where T : Delegate
    {
        IntPtr address = GetProcAddress(library, name);
        if (address == IntPtr.Zero) throw Win32Failure($"解析 {name} 导出", Marshal.GetLastPInvokeError());
        return Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    private static Win32Exception Win32Failure(string action, int error) =>
        new(error, $"{action}失败（Win32 {error}）：{new Win32Exception(error).Message}");

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate IntPtr OpenDelegate([MarshalAs(UnmanagedType.LPStr)] string filter,
        int layer, short priority, ulong flags);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate int CloseDelegate(IntPtr handle);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate int ReceiveDelegate(IntPtr handle, [Out] byte[] packet, uint packetLength, out uint received,
        out NativeDivertAddress address);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate int SendDelegate(IntPtr handle, [In] byte[] packet, uint packetLength, out uint sent,
        in NativeDivertAddress address);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate int ShutdownDelegate(IntPtr handle, int how);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl, SetLastError = true)]
    private delegate int GetParamDelegate(IntPtr handle, int param, out ulong value);

    private sealed class DivertHandle(CloseDelegate close) : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        internal int? CloseError { get; private set; }

        internal bool TryClose()
        {
            if (IsClosed || IsInvalid) return CloseError == null;
            if (close(handle) == 0)
            {
                CloseError = Marshal.GetLastPInvokeError();
                return false;
            }
            CloseError = null;
            SetHandleAsInvalid();
            Dispose();
            return true;
        }

        internal void Open(OpenDelegate open, string filter, ulong flags)
        {
            IntPtr value = open(filter, NetworkLayer, 0, flags);
            if (value == new IntPtr(-1) || value == IntPtr.Zero)
                throw Win32Failure("WinDivertOpen 打开 NETWORK 句柄",
                    Marshal.GetLastPInvokeError());
            SetHandle(value);
        }

        internal ulong GetParam(GetParamDelegate get, int param)
        {
            if (get(handle, param, out ulong value) == 0)
                throw Win32Failure("WinDivertGetParam 核验驱动版本", Marshal.GetLastPInvokeError());
            return value;
        }

        protected override bool ReleaseHandle()
        {
            if (close(handle) != 0) return true;
            CloseError = Marshal.GetLastPInvokeError();
            return false;
        }
    }

    private sealed class ModuleHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => FreeLibrary(handle);
    }

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ModuleHandle LoadLibraryExW(string path, IntPtr file, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(ModuleHandle module, [MarshalAs(UnmanagedType.LPStr)] string name);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool FreeLibrary(IntPtr module);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManagerW(string machineName, string databaseName, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string name, uint access);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern bool CloseServiceHandle(IntPtr service);
}
