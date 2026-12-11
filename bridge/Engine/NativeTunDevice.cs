using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace RoutingStudio;

internal sealed class NativeTunDevice : IAsyncDisposable
{
    internal const string TunnelType = "RoutingStudio";
    internal const int InterfaceType = 53;
    private const string MutexName = @"Global\RoutingStudio.NativeTunDevice";
    private const uint RingCapacity = 4 * 1024 * 1024;
    private const int MaxPacketSize = 65535;
    private const int ErrorNoMoreItems = 259;
    private const int ErrorNotFound = 1168;
    private const int FileNotFound = 2;
    private const int InvalidParameter = 87;
    private const string WintunAmd64Sha256 = "E5DA8447DC2C320EDC0FC52FA01885C103DE8C118481F683643CACC3220DAFCE";

    internal IPAddress Address4 { get; } = IPAddress.Parse("198.19.247.1");
    internal IPAddress Address6 { get; } = IPAddress.Parse("fd7a:52a7:8b32:7300::1");
    // 虚拟 DNS 和 NAT 对端只用于包处理，不分配给本机地址。
    internal IPAddress VirtualDns4 { get; } = IPAddress.Parse("198.19.247.2");
    internal IPAddress FakePeer4 { get; } = IPAddress.Parse("198.19.247.3");
    internal IPAddress FakePeer6 { get; } = IPAddress.Parse("fd7a:52a7:8b32:7300::3");
    internal IPAddress DnsAddress => VirtualDns4;
    internal int InterfaceIndex { get; private set; }
    internal ulong InterfaceLuid => luid;
    internal Guid InterfaceGuid => adapterGuid;
    internal static string AdapterAlias(Guid id) => $"{TunnelType}-{id:N}";

    private readonly object gate = new();
    private readonly ManualResetEvent stop = new(false);
    private readonly SemaphoreSlim reader = new(1, 1);
    private readonly TaskCompletionSource<NativeTunDevice> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<UnicastRow> addresses = new(2);
    private readonly List<RouteRow> routes = new(4);
    private bool closing;
    private IntPtr library;
    private TunApi api;
    private IntPtr adapter;
    private Guid requestedGuid;
    private Guid adapterGuid;
    private ulong luid;
    private IntPtr session;
    private WaitHandle readEvent;

    private NativeTunDevice() { }

    internal static bool IsElevated
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            if (!GetTokenInformation(identity.AccessToken, 20, out int elevated, sizeof(int), out _))
                throw LastError("读取 Windows 进程权限");
            return elevated != 0;
        }
    }

    internal static Task<NativeTunDevice> StartAsync(string dllPath, CancellationToken cancellation,
        SystemProxyLease guardian = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            throw new PlatformNotSupportedException("原生 TUN 需要 Windows 10 版本 2004 或更高版本。");
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("当前发行的官方 Wintun 驱动只支持 Windows x64。");
        if (!IsElevated)
            throw new UnauthorizedAccessException("启动 RoutingStudio TUN 需要以管理员身份运行。");
        if (!Path.IsPathFullyQualified(dllPath))
            throw new ArgumentException("请指定 wintun.dll 的绝对路径。", nameof(dllPath));
        dllPath = Path.GetFullPath(dllPath);
        if (!File.Exists(dllPath))
            throw new FileNotFoundException("找不到可信安装包中的 wintun.dll。", dllPath);

        var device = new NativeTunDevice();
        // Windows Mutex 只能由取得它的线程释放；持有至路由和适配器清理结束。
        var owner = new Thread(() => device.Run(dllPath, cancellation, guardian)) { IsBackground = true };
        owner.Start();
        return device.started.Task;
    }

    private void Run(string dllPath, CancellationToken cancellation, SystemProxyLease guardian)
    {
        Exception failure = null;
        bool ready = false;
        try
        {
            using var exclusive = new Mutex(false, MutexName);
            bool acquired;
            try { acquired = exclusive.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                throw new InvalidOperationException("已有 RoutingStudio 实例在使用原生 TUN。");
            try
            {
                Configure(dllPath, cancellation, guardian);
                cancellation.ThrowIfCancellationRequested();
                ready = true;
                started.SetResult(this);
                stop.WaitOne();
            }
            catch (Exception error) { failure = error; }
            finally
            {
                BeginClose();
                reader.Wait();
                try { Cleanup(ref failure, guardian); }
                finally { exclusive.ReleaseMutex(); }
            }
        }
        catch (Exception error) { AddFailure(ref failure, error); }
        finally
        {
            BeginClose();
            stop.Dispose();
            if (!ready)
            {
                if (failure is OperationCanceledException && cancellation.IsCancellationRequested)
                    started.SetCanceled(cancellation);
                else
                    started.SetException(failure!);
                stopped.SetResult();
            }
            else if (failure != null) stopped.SetException(failure);
            else stopped.SetResult();
        }
    }

    private void Configure(string dllPath, CancellationToken cancellation, SystemProxyLease guardian)
    {
        cancellation.ThrowIfCancellationRequested();
        Guid requested = Guid.NewGuid();
        string alias = AdapterAlias(requested);
        // 独立别名避免退役接口占名，也避免 Wintun 在创建时重命名现有设备。
        if (NetworkInterface.GetAllNetworkInterfaces().Any(nic =>
            string.Equals(nic.Name, alias, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("本次 TUN 网卡名称已占用，未创建或重命名设备。");

        // 只从指定的已验证路径加载；依赖搜索限于 DLL 目录与 Windows 系统目录。
        using (var dll = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            // 校验到加载结束保持句柄打开，阻止另一个进程在此期间改写或替换该文件。
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(dll)), WintunAmd64Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("wintun.dll 与官方 Wintun 0.14.1 amd64 的 SHA-256 不匹配。");
            cancellation.ThrowIfCancellationRequested();
            library = LoadLibraryExW(dllPath, IntPtr.Zero, 0x00000100 | 0x00000800);
            if (library == IntPtr.Zero) throw LastError("加载 wintun.dll");
        }
        api = new TunApi(library);
        cancellation.ThrowIfCancellationRequested();
        // 先落盘本次随机 GUID；原进程在 WintunCreateAdapter 内退出，守护器也有精确的清理依据。
        guardian?.RecordTunAdapterIntent(requested);
        cancellation.ThrowIfCancellationRequested();
        requestedGuid = requested;
        adapter = api.Create(alias, TunnelType, in requested);
        if (adapter == IntPtr.Zero) throw LastError("创建 RoutingStudio 网卡");

        api.GetLuid(adapter, out luid);
        Check(ConvertInterfaceLuidToGuid(in luid, out adapterGuid), "读取新网卡 GUID");
        Check(ConvertInterfaceLuidToIndex(in luid, out uint index), "读取新网卡索引");
        Check(ConvertInterfaceIndexToLuid(index, out ulong indexLuid), "核对新网卡索引");
        Check(ConvertInterfaceAliasToLuid(alias, out ulong aliasLuid), "核对新网卡名称");
        if (adapterGuid != requested || index == 0 || indexLuid != luid || aliasLuid != luid)
            throw new InvalidOperationException("无法确认 RoutingStudio 网卡为本次创建，未配置网络。");
        InterfaceIndex = checked((int)index);
        guardian?.RecordTunAdapter(adapterGuid, luid);

        cancellation.ThrowIfCancellationRequested();
        session = api.Start(adapter, RingCapacity);
        if (session == IntPtr.Zero) throw LastError("开启 RoutingStudio 收发会话");
        var signal = api.GetReadEvent(session);
        if (signal == IntPtr.Zero || signal == new IntPtr(-1))
            throw new IOException("Wintun 未提供有效的收包事件。");
        readEvent = new BorrowedWaitHandle(signal);

        var ipv4 = AddAddress(Address4, 29, cancellation);
        var ipv6 = AddAddress(Address6, 125, cancellation);
        WaitForAddresses(ipv4, ipv6, cancellation);
        AddRoute(IPAddress.Any, cancellation);
        AddRoute(IPAddress.Parse("128.0.0.0"), cancellation);
        AddRoute(IPAddress.IPv6Any, cancellation);
        AddRoute(IPAddress.Parse("8000::"), cancellation);
        cancellation.ThrowIfCancellationRequested();
        var dns = new DnsSettings { Version = 1, Flags = 0x2 | 0x8, NameServer = DnsAddress.ToString() };
        Check(SetInterfaceDnsSettings(adapterGuid, in dns), "设置 RoutingStudio 网卡 DNS");
    }

    private UnicastRow AddAddress(IPAddress address, byte prefix, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        InitializeUnicastIpAddressEntry(out var row);
        row.Address = SocketAddress.From(address);
        row.Luid = luid;
        row.PrefixOrigin = row.SuffixOrigin = 1; // 手动配置。
        row.PrefixLength = prefix;
        row.SkipAsSource = 0;
        Check(CreateUnicastIpAddressEntry(in row), $"配置 TUN 地址 {address}");
        addresses.Add(row);
        return row;
    }

    private void WaitForAddresses(UnicastRow ipv4, UnicastRow ipv6, CancellationToken cancellation)
    {
        // 两个地址同时进行重复检测，均就绪后再接管默认路由。
        long start = Stopwatch.GetTimestamp();
        bool ready4, ready6;
        do
        {
            cancellation.ThrowIfCancellationRequested();
            ready4 = AddressReady(ref ipv4, Address4);
            ready6 = AddressReady(ref ipv6, Address6);
            if (ready4 && ready6) return;
        } while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(8) && !cancellation.WaitHandle.WaitOne(80));
        cancellation.ThrowIfCancellationRequested();
        throw new IOException($"TUN 地址 {(ready4 ? Address6 : Address4)} 未在等待时间内就绪。");
    }

    private static bool AddressReady(ref UnicastRow row, IPAddress address)
    {
        Check(GetUnicastIpAddressEntry(ref row), $"查询 TUN 地址 {address}");
        if (row.DadState is 0 or 2 or 3)
            throw new IOException($"TUN 地址 {address} 无效、冲突或不可用。");
        return row.DadState == 4; // Preferred
    }

    private void AddRoute(IPAddress prefix, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        InitializeIpForwardEntry(out var row);
        row.Luid = luid;
        row.Destination = new AddressPrefix { Address = SocketAddress.From(prefix), PrefixLength = 1 };
        row.NextHop = SocketAddress.From(prefix.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any);
        row.SitePrefixLength = 0;
        row.Metric = 0;
        row.Protocol = 3; // MIB_IPPROTO_NETMGMT
        row.Loopback = row.Autoconfigure = row.Publish = row.Immortal = 0;
        Check(CreateIpForwardEntry2(in row), $"添加 TUN 路由 {prefix}/1");
        routes.Add(row);
    }

    internal async Task<byte[]> ReadPacketAsync(CancellationToken cancellation)
    {
        lock (gate)
        {
            ThrowIfClosing();
            if (!reader.Wait(0))
                throw new InvalidOperationException("RoutingStudio TUN 只支持一个收包循环。");
        }
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (stop.WaitOne(0)) throw new ObjectDisposedException(nameof(NativeTunDevice));
                IntPtr packet = api.Receive(session, out uint size);
                if (packet != IntPtr.Zero)
                {
                    try
                    {
                        if (size is 0 or > MaxPacketSize)
                            throw new IOException($"Wintun 收包长度无效：{size}。");
                        var bytes = new byte[size];
                        Marshal.Copy(packet, bytes, 0, bytes.Length);
                        return bytes;
                    }
                    finally { api.ReleaseReceive(session, packet); }
                }
                int error = Marshal.GetLastPInvokeError();
                if (error != ErrorNoMoreItems) throw NativeError(error, "读取 TUN 数据包");

                // Wintun 拥有 readEvent；关闭会话前，专属线程会先等待此收包循环退出。
                await Task.Run(() => WaitHandle.WaitAny([stop, cancellation.WaitHandle, readEvent])).ConfigureAwait(false);
            }
        }
        finally { reader.Release(); }
    }

    internal Task WritePacketAsync(ReadOnlyMemory<byte> packet, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (packet.Length is 0 or > MaxPacketSize || (packet.Span[0] >> 4) is not (4 or 6))
            throw new ArgumentException("TUN 写入需要有效长度的 IPv4 或 IPv6 包。", nameof(packet));
        lock (gate)
        {
            ThrowIfClosing();
            cancellation.ThrowIfCancellationRequested();
            byte[] bytes = packet.ToArray();
            IntPtr buffer = api.AllocateSend(session, (uint)bytes.Length);
            if (buffer == IntPtr.Zero) throw LastError("申请 TUN 发送缓冲区");
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            api.Send(session, buffer);
        }
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        BeginClose();
        return new ValueTask(stopped.Task);
    }

    private void BeginClose()
    {
        lock (gate)
        {
            if (closing) return;
            closing = true;
            stop.Set();
        }
    }

    private void ThrowIfClosing()
    {
        if (closing) throw new ObjectDisposedException(nameof(NativeTunDevice));
    }

    private void Cleanup(ref Exception failure, SystemProxyLease guardian)
    {
        if (routes.Count != 0 || addresses.Count != 0)
        {
            uint status = ConvertInterfaceGuidToLuid(in adapterGuid, out ulong currentLuid);
            if (status == 0 && currentLuid == luid)
            {
                for (int i = routes.Count - 1; i >= 0; i--)
                {
                    var row = routes[i];
                    RecordRemovalError(ref failure, DeleteIpForwardEntry2(in row), "删除 RoutingStudio 网卡路由");
                }
                for (int i = addresses.Count - 1; i >= 0; i--)
                {
                    var row = addresses[i];
                    RecordRemovalError(ref failure, DeleteUnicastIpAddressEntry(in row), "删除 RoutingStudio 网卡地址");
                }
            }
            else if (status == 0 || !InterfaceAbsent(status))
                AddFailure(ref failure, new IOException("清理时无法核对 RoutingStudio 网卡身份，未按索引删除网络配置。"));
        }

        readEvent?.Dispose();
        if (session != IntPtr.Zero) api.End(session);
        if (adapter != IntPtr.Zero)
        {
            // Wintun 删除本次创建的设备，设备的 DNS 配置随之失效；不删除共享驱动。
            api.Close(adapter);
        }
        if (library != IntPtr.Zero && !FreeLibrary(library))
            AddFailure(ref failure, LastError("卸载本进程的 wintun.dll"));

        if (guardian != null)
        {
            // 生产租约在句柄关闭后核验设备实例；迟到的 PnP 移除可由同一租约重试。
            guardian.MarkTunHandlesClosed();
        }
        else if (requestedGuid != Guid.Empty)
        {
            // 无守护器时也要核验并移除关闭句柄后仍存在的本次设备。
            try { SystemProxyLease.RecoverClosedTunAdapter(requestedGuid, luid); }
            catch (Exception error)
            {
                AddFailure(ref failure, error);
            }
        }
    }

    private static bool InterfaceAbsent(uint result) => result is FileNotFound or ErrorNotFound or InvalidParameter;

    private static void RecordRemovalError(ref Exception failure, uint result, string action)
    {
        if (result is not (0 or FileNotFound or ErrorNotFound))
            AddFailure(ref failure, NativeError((int)result, action));
    }

    private static void AddFailure(ref Exception failure, Exception error)
    {
        failure = failure == null ? error :
            new AggregateException("TUN 运行或关闭阶段发生多项故障。", failure, error);
    }

    private static void Check(uint result, string action)
    {
        if (result != 0) throw NativeError((int)result, action);
    }

    private static Win32Exception LastError(string action) => NativeError(Marshal.GetLastPInvokeError(), action);
    private static Win32Exception NativeError(int result, string action) =>
        new(result, $"{action}失败（Windows 错误 {result}：{new Win32Exception(result).Message}）。");

    private sealed class BorrowedWaitHandle : WaitHandle
    {
        internal BorrowedWaitHandle(IntPtr signal) => SafeWaitHandle = new SafeWaitHandle(signal, ownsHandle: false);
    }

    // SOCKADDR_INET 是 28 字节的联合体，按 4 字节对齐；IP 地址使用网络字节序。
    [StructLayout(LayoutKind.Explicit, Size = 28)]
    private struct SocketAddress
    {
        [FieldOffset(0)] internal ushort Family;
        [FieldOffset(4)] private uint v4;
        [FieldOffset(8)] private uint v6a;
        [FieldOffset(12)] private uint v6b;
        [FieldOffset(16)] private uint v6c;
        [FieldOffset(20)] private uint v6d;

        internal static SocketAddress From(IPAddress address)
        {
            byte[] bytes = address.GetAddressBytes();
            return bytes.Length == 4
                ? new SocketAddress { Family = 2, v4 = BinaryPrimitives.ReadUInt32LittleEndian(bytes) }
                : new SocketAddress
                {
                    Family = 23,
                    v6a = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4)),
                    v6b = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4)),
                    v6c = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8, 4)),
                    v6d = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12, 4))
                };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicastRow
    {
        internal SocketAddress Address;
        internal ulong Luid;
        internal uint Index, PrefixOrigin, SuffixOrigin, ValidLifetime, PreferredLifetime;
        internal byte PrefixLength, SkipAsSource;
        internal uint DadState, ScopeId;
        internal long CreationTimeStamp;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AddressPrefix
    {
        internal SocketAddress Address;
        internal byte PrefixLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RouteRow
    {
        internal ulong Luid;
        internal uint Index;
        internal AddressPrefix Destination;
        internal SocketAddress NextHop;
        internal byte SitePrefixLength;
        internal uint ValidLifetime, PreferredLifetime, Metric, Protocol;
        internal byte Loopback, Autoconfigure, Publish, Immortal;
        internal uint Age, Origin;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DnsSettings
    {
        internal uint Version;
        internal ulong Flags;
        internal IntPtr Domain;
        [MarshalAs(UnmanagedType.LPWStr)] internal string NameServer;
        internal IntPtr SearchList;
        internal uint RegistrationEnabled, RegisterAdapterName, EnableLlmnr, QueryAdapterName;
        internal IntPtr ProfileNameServer;
    }

    private sealed class TunApi(IntPtr module)
    {
        internal readonly CreateAdapter Create = Export<CreateAdapter>(module, "WintunCreateAdapter");
        internal readonly CloseHandle Close = Export<CloseHandle>(module, "WintunCloseAdapter");
        internal readonly GetAdapterLuid GetLuid = Export<GetAdapterLuid>(module, "WintunGetAdapterLUID");
        internal readonly StartSession Start = Export<StartSession>(module, "WintunStartSession");
        internal readonly CloseHandle End = Export<CloseHandle>(module, "WintunEndSession");
        internal readonly ReadWaitEvent GetReadEvent = Export<ReadWaitEvent>(module, "WintunGetReadWaitEvent");
        internal readonly ReceivePacket Receive = Export<ReceivePacket>(module, "WintunReceivePacket");
        internal readonly CompletePacket ReleaseReceive = Export<CompletePacket>(module, "WintunReleaseReceivePacket");
        internal readonly AllocatePacket AllocateSend = Export<AllocatePacket>(module, "WintunAllocateSendPacket");
        internal readonly CompletePacket Send = Export<CompletePacket>(module, "WintunSendPacket");

        private static T Export<T>(IntPtr module, string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(module, name));
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode, SetLastError = true)]
    private delegate IntPtr CreateAdapter(string name, string type, in Guid requested);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void CloseHandle(IntPtr handle);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void GetAdapterLuid(IntPtr adapter, out ulong luid);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
    private delegate IntPtr StartSession(IntPtr adapter, uint capacity);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr ReadWaitEvent(IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
    private delegate IntPtr ReceivePacket(IntPtr session, out uint size);
    [UnmanagedFunctionPointer(CallingConvention.Winapi, SetLastError = true)]
    private delegate IntPtr AllocatePacket(IntPtr session, uint size);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void CompletePacket(IntPtr session, IntPtr packet);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryExW(string file, IntPtr reserved, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(IntPtr module);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind,
        out int information, int length, out int required);

    [DllImport("iphlpapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint ConvertInterfaceAliasToLuid(string alias, out ulong luid);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceLuidToGuid(in ulong luid, out Guid guid);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceGuidToLuid(in Guid guid, out ulong luid);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceLuidToIndex(in ulong luid, out uint index);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceIndexToLuid(uint index, out ulong luid);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void InitializeUnicastIpAddressEntry(out UnicastRow row);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint CreateUnicastIpAddressEntry(in UnicastRow row);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetUnicastIpAddressEntry(ref UnicastRow row);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint DeleteUnicastIpAddressEntry(in UnicastRow row);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void InitializeIpForwardEntry(out RouteRow row);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint CreateIpForwardEntry2(in RouteRow row);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint DeleteIpForwardEntry2(in RouteRow row);
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint SetInterfaceDnsSettings(Guid guid, in DnsSettings settings);
}
