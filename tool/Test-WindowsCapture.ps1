#Requires -Version 7.0

[CmdletBinding()]
param(
    [switch] $AllowNetworkChanges,
    [string] $WintunDllPath,
    [string] $WinDivertDllPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:CI -cne 'true' -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows') {
    throw '真实 TUN 测试仅允许 GitHub 托管的 Windows CI runner；拒绝本机和自托管 runner。'
}
if (!$AllowNetworkChanges.IsPresent) {
    throw '真实 TUN 测试需要显式传入 -AllowNetworkChanges。'
}
if (!$IsWindows -or [Environment]::OSVersion.Version -lt [version]'10.0.19041' -or
    [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw '真实 TUN 测试需要 Windows 10 2004 或更新版本的 x64 进程。'
}
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '真实 TUN 测试需要管理员令牌。'
    }
} finally {
    $identity.Dispose()
}
[Console]::InputEncoding = [Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new($false)

$root = Split-Path -Parent $PSScriptRoot
if (!(Test-Path -LiteralPath (Join-Path $root 'bridge/Engine/NativeTunCapture.cs') -PathType Leaf)) {
    throw 'NativeTunCapture.cs 尚未到位；本次没有执行真实 TUN 测试。'
}

if ([string]::IsNullOrWhiteSpace($WintunDllPath)) {
    throw '需要传入经 Stage-Wintun.ps1 验证的 -WintunDllPath。'
}
$driver = Get-Item -LiteralPath $WintunDllPath -Force
if ($driver.PSIsContainer -or $driver.Name -ine 'wintun.dll') {
    throw '-WintunDllPath 必须是 Wintun DLL 文件。'
}
for ($part = $driver; $null -ne $part;) {
    if ($part.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Wintun DLL 路径不能经过重解析点。'
    }
    $part = if ($part -is [IO.FileInfo]) { $part.Directory } else { $part.Parent }
}
$lockFile = Join-Path $root 'licenses/Wintun-0.14.1.lock.json'
$driverLock = Get-Content -LiteralPath $lockFile -Raw -Encoding utf8 | ConvertFrom-Json
if ((Get-FileHash -LiteralPath $driver.FullName -Algorithm SHA256).Hash -ine $driverLock.dll.sha256) {
    throw 'Wintun DLL SHA-256 与项目锁不符。'
}
$signature = Get-AuthenticodeSignature -LiteralPath $driver.FullName
if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
    $signature.SignerCertificate.GetNameInfo('SimpleName', $false) -cne $driverLock.dll.signer) {
    throw 'Wintun DLL 签名与项目锁不符。'
}

if ([string]::IsNullOrWhiteSpace($WinDivertDllPath)) {
    throw '需要传入经 Stage-WinDivert.ps1 验证的 -WinDivertDllPath。'
}
$divert = Get-Item -LiteralPath $WinDivertDllPath -Force
if ($divert.PSIsContainer -or $divert.Name -ine 'WinDivert.dll') {
    throw '-WinDivertDllPath 必须是 WinDivert DLL 文件。'
}
$divertLock = Get-Content -LiteralPath (Join-Path $root 'licenses/WinDivert-2.2.2.lock.json') -Raw -Encoding utf8 |
    ConvertFrom-Json

$entrySource = @'
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RoutingStudio;

internal static partial class NativeDivertService
{
    internal static async Task AssertCrossDirectoryReuseAsync(string sourceDll, string dllHash, string driverHash)
    {
        string sourceDriver = Path.Combine(Path.GetDirectoryName(sourceDll)!, "WinDivert64.sys");
        string stage = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(sourceDll)!,
            "reuse-" + Guid.NewGuid().ToString("N"))).FullName;
        string candidateDll = Path.Combine(stage, "WinDivert.dll");
        string candidateDriver = Path.Combine(stage, "WinDivert64.sys");
        File.Copy(sourceDll, candidateDll);
        File.Copy(sourceDriver, candidateDriver);
        using (var candidate = new FileStream(candidateDriver, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            bool existing = VerifyExistingOrAbsent(candidate, driverHash, out var actual);
            using (actual)
            {
                if (!existing || actual == null || !actual.Name.Equals(sourceDriver, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("没有证明新目录复用了原目录的同版真实驱动。");
            }
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (var device = await NativeDivertDevice.StartAsync(candidateDll, dllHash, driverHash, 1, deadline.Token))
        {
            AssertImageLocked(sourceDriver);
        }
        // 此副本未被内核映射，因此可独立证明共享锁来自校验流，且关闭后会释放。
        string leasePath = Path.Combine(stage, "lease.sys");
        File.Copy(sourceDriver, leasePath);
        using (var lease = VerifyServiceImage(KernelDriver, leasePath, NormalizeImagePath(sourceDriver), driverHash))
        {
            if (lease == null) throw new IOException("异目录来源没有返回保留句柄。");
            AssertImageLocked(leasePath);
        }
        File.Move(leasePath, leasePath + ".released");
        string corruptPath = Path.Combine(stage, "corrupt.sys");
        File.Copy(sourceDriver, corruptPath);
        using (var corrupt = new FileStream(corruptPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            int value = corrupt.ReadByte();
            corrupt.Position = 0;
            corrupt.WriteByte((byte)(value ^ 1));
        }
        bool rejected = false;
        try { using var invalid = VerifyServiceImage(KernelDriver, corruptPath, NormalizeImagePath(sourceDriver), driverHash); }
        catch (NativeDivertValidationException error) when (error.Reason == NativeDivertRejection.Fingerprint) { rejected = true; }
        if (!rejected) throw new IOException("异目录驱动哈希不符时未拒绝复用。");
        File.Move(corruptPath, corruptPath + ".released");
        // 全部副本保留在本轮驱动暂存中，由外层 finally 验证服务归属后统一回收。
        Console.WriteLine("PASS WinDivert 异目录同哈希真实复用、版本核验、只读不可删除句柄及异常释放");
    }

    private static void AssertImageLocked(string path)
    {
        bool writeBlocked = false, moveBlocked = false;
        try { using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete); }
        catch (IOException) { writeBlocked = true; }
        string moved = path + ".must-not-move";
        bool movedUnexpectedly = false;
        try
        {
            File.Move(path, moved);
            movedUnexpectedly = true;
        }
        catch (IOException) { moveBlocked = true; }
        finally { if (movedUnexpectedly) File.Move(moved, path); }
        if (!writeBlocked || !moveBlocked) throw new IOException("WinDivert 来源句柄未阻止写入或替换。");
    }
}

internal sealed partial class SystemProxyLease
{
    internal static bool TestJournalCleared(string directory)
    {
        string path = JournalPath(directory);
        var marker = new FileInfo(path);
        // 生产恢复以原子替换留下零字节标记，不保留任何加密恢复内容。
        return (!marker.Exists || marker.Length == 0) && !File.Exists(path + ".next");
    }

    internal static bool TestJournalArmed(string directory, int ownerPid) =>
        ReadJournal(JournalPath(directory)) is { Before: not null } record && record.OwnerPid == ownerPid;

    internal static FirewallRuleFingerprint[] TestRegisteredFirewallRules(string directory, int ownerPid) =>
        ReadJournal(JournalPath(directory)) is { Before: not null, FirewallRules: { Length: 4 } rules } record &&
        record.OwnerPid == ownerPid
            ? rules
            : throw new IOException("Capture 的加密记录未登记本次四条防火墙规则和代理租约。");

    internal static object TestFirewallItem(object rules, string name) => ((FirewallRules)rules).Item(name);
    internal static void TestFirewallAdd(object rules, object rule) => ((FirewallRules)rules).Add(rule);
    internal static void TestFirewallRemove(object rules, string name) => ((FirewallRules)rules).Remove(name);

    internal static int TestProductFirewallCount(object rules)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var iterator = (IEnumVARIANT)((FirewallRules)rules).NewEnum;
        var values = new object[1];
        int count = 0;
        try
        {
            while (true)
            {
                int status = iterator.Next(1, values, IntPtr.Zero);
                if (status == 1) return count;
                if (status != 0) throw new IOException($"枚举防火墙规则失败（状态 {status}）。");
                object item = values[0];
                try
                {
                    if (((string)((dynamic)item).Name).StartsWith(FirewallRulePrefix, StringComparison.Ordinal)) count++;
                }
                finally { Marshal.FinalReleaseComObject(item); }
            }
        }
        finally { Marshal.FinalReleaseComObject(iterator); }
    }

    internal static string CaptureTestFingerprint()
    {
        var settings = ReadSettings();
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(new object[]
        {
            settings.Flags, settings.Server, settings.Bypass, settings.Pac
        });
        try { return Convert.ToHexString(SHA256.HashData(data)); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}

internal static partial class NativeEgress
{
    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestRoute2(IntPtr luid, uint index, in SockaddrInet source, in SockaddrInet destination,
        uint options, out RouteRow route, out SockaddrInet bestSource);

    internal static void AssertCaptureRoute(IPAddress target, IPAddress source, int expectedIndex)
    {
        var (error, index) = ReadCaptureRoute(target, source);
        if (error != 0 || index != expectedIndex)
            throw new IOException($"Windows 未为测试源地址选中 TUN 路由，未发包（状态 {error}）。");
    }

    internal static (uint Status, uint InterfaceIndex) ReadCaptureRoute(IPAddress target, IPAddress source)
    {
        SockaddrInet from = TestSocketAddress(source), to = TestSocketAddress(target);
        uint error = GetBestRoute2(IntPtr.Zero, 0, in from, in to, 0, out var route, out _);
        return (error, route.Index);
    }

    private static SockaddrInet TestSocketAddress(IPAddress address)
    {
        SocketAddress native = new IPEndPoint(address, 0).Serialize();
        Span<byte> bytes = stackalloc byte[28];
        bytes.Clear();
        for (int i = 0; i < native.Size; i++) bytes[i] = native[i];
        return MemoryMarshal.Read<SockaddrInet>(bytes);
    }

    internal static bool TestHasRoutes(int index)
    {
        if (index == 0) return false;
        CheckWin32(GetIpForwardTable2(0, out IntPtr table));
        try
        {
            int rows = Marshal.ReadInt32(table), size = Marshal.SizeOf<RouteRow>();
            for (int i = 0; i < rows; i++)
                if (Marshal.PtrToStructure<RouteRow>(IntPtr.Add(table, 8 + i * size)).Index == index) return true;
            return false;
        }
        finally { FreeMibTable(table); }
    }

    internal static string TestDescribeCaptureAdapter(Guid id)
    {
        uint guidStatus = ConvertInterfaceGuidToLuid(in id, out ulong luid);
        if (guidStatus != 0) return $"guidStatus={guidStatus}";
        var row = new InterfaceRow { Luid = luid };
        uint layerStatus = GetIfEntry2(ref row);
        var v4 = new IpInterfaceRow { Luid = luid, Family = (ushort)AddressFamily.InterNetwork };
        uint v4Status = GetIpInterfaceEntry(ref v4);
        var v6 = new IpInterfaceRow { Luid = luid, Family = (ushort)AddressFamily.InterNetworkV6 };
        uint v6Status = GetIpInterfaceEntry(ref v6);
        return $"luid={luid} layerStatus={layerStatus} layerIndex={row.Index} layerType={row.Type} " +
            $"operStatus={row.OperStatus} v4Status={v4Status} v6Status={v6Status}";
    }
}

internal sealed partial class NativeTunCapture
{
    // TCP 流只由捕获到的初始 SYN 创建；精确匹配原五元组和实际 NAT 路径。
    internal bool TestObservedNatTcp(IPEndPoint source, IPEndPoint destination) =>
        flows.TryGetValue(new NativeNatFlow(ProtocolType.Tcp, source.Address, checked((ushort)source.Port),
            destination.Address, checked((ushort)destination.Port)), out var state) && state.Path == PathKind.Nat;

    internal bool TestObservedSshNat(IPAddress destination, int port) =>
        flows.Any(pair => pair.Key.Protocol == ProtocolType.Tcp &&
            pair.Key.DestinationAddress.Equals(destination) && pair.Key.DestinationPort == port &&
            pair.Value.Path == PathKind.Nat);

    internal bool TestObservedUdp(IPEndPoint source, IPEndPoint destination, int? physicalIndex)
    {
        var key = new NativeNatFlow(ProtocolType.Udp, source.Address, checked((ushort)source.Port),
            destination.Address, checked((ushort)destination.Port));
        if (!flows.TryGetValue(key, out var state)) return false;
        return physicalIndex is int index
            ? state.Ingress is { } ingress && ingress.InterfaceIndex == index && ingress.OriginalFlow == key
            : state.Ingress == null;
    }
}

internal sealed class NativeTestEntry
{
    private static readonly IPAddress Target4 = IPAddress.Parse("198.51.100.83");
    private static readonly IPAddress Target6 = IPAddress.Parse("2001:db8::83");
    private const int TcpPort = 47281, UdpPort = 47282, SshPort = 47283, StunPort = 19302;
    private const string ConnectHost = "capture-site.test";
    private const int ConnectPort = 8443;
    private const uint StunCookie = 0x2112A442;
    private const string LeaseReady = "LEASE_READY ";
    private const string CaptureReady = "CAPTURE_READY";
    private static readonly string NormalLease = Path.Combine(AppContext.BaseDirectory, "test-lease-normal");
    private static readonly string CrashLease = Path.Combine(AppContext.BaseDirectory, "test-lease-crash");
    private static readonly string CaptureCrashLease = Path.Combine(AppContext.BaseDirectory, "test-capture-crash");
    private TcpListener tcpEcho;
    private readonly UdpClient udpEcho = new(new IPEndPoint(IPAddress.Loopback, 0));
    private NativeTunCapture capture;

    internal static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() ||
            new[] { "CI", "GITHUB_ACTIONS" }.Any(name => Environment.GetEnvironmentVariable(name) != "true") ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" || !NativeTunDevice.IsElevated)
            throw new InvalidOperationException("拒绝在 GitHub 管理员 Windows runner 以外运行真实 Capture。");

        if (args is ["--watch-system-proxy", string directory, string id] &&
            (directory == NormalLease || directory == CrashLease || directory == CaptureCrashLease) &&
            Guid.TryParse(id, out Guid leaseId))
            return SystemProxyLease.RunWatchdog(directory, leaseId);
        if (args is ["--lease-child", string portText, "--allow-network-changes"] &&
            int.TryParse(portText, out int port) && port is > 0 and <= ushort.MaxValue)
        {
            int watchdogPid = 0;
            using var lease = SystemProxyLease.Acquire(port, CrashLease, id => StartWatchdog(CrashLease, id, out watchdogPid));
            Console.WriteLine(LeaseReady + watchdogPid);
            Console.Out.Flush();
            await Task.Delay(TimeSpan.FromMinutes(1));
            return 0;
        }
        if (args is ["--capture-child", string childDll, string childDivertDll, string childDivertDllSha256,
            string childDivertDriverSha256, "--allow-network-changes"])
        {
            await RunCaptureChildAsync(childDll, childDivertDll, childDivertDllSha256, childDivertDriverSha256);
            return 0;
        }
        if (args is not [string dll, "--windivert-probe", string divertDll, string divertDllSha256,
            string divertDriverSha256, "--allow-network-changes", string sshFixture, string powershell])
            throw new ArgumentException("缺少 Capture DLL、WinDivert 锁定参数或显式授权参数。");

        Console.WriteLine("RUN WinDivert 官方驱动可用性：保持默认防护，Open(false) 后关闭");
        NativeDivertDevice.Probe(divertDll, divertDllSha256, divertDriverSha256,
            () => NativeDivertService.AssertCrossDirectoryReuseAsync(divertDll, divertDllSha256, divertDriverSha256)
                .GetAwaiter().GetResult());
        Console.WriteLine("PASS WinDivert 驱动可加载且探针句柄已关闭；此项不验收流量转发");
        await VerifyProxyLeaseAsync();
        var failures = new List<Exception>();
        try { await VerifyCaptureRestartAsync(dll, divertDll, divertDllSha256, divertDriverSha256); }
        catch (Exception error) { failures.Add(error); }
        try { await new NativeTestEntry().RunAsync(dll, divertDll, divertDllSha256, divertDriverSha256, sshFixture, powershell); }
        catch (Exception error) { failures.Add(error); }
        try { await VerifyCaptureCrashAsync(dll, divertDll, divertDllSha256, divertDriverSha256); }
        catch (Exception error) { failures.Add(error); }
        if (failures.Count != 0) throw new AggregateException("Windows Capture CI 验收失败。", failures);
        Console.WriteLine("PASS Windows Capture 全部验收");
        return 0;
    }

    private static async Task VerifyCaptureRestartAsync(string dll, string divertDll, string dllHash, string driverHash)
    {
        Console.WriteLine("RUN 同一进程真实 TUN 连续启停与资源复核");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        string before = SystemProxyLease.CaptureTestFingerprint();
        for (int round = 1; round <= 3; round++)
        {
            if (CaptureAdapter() != null || ProductFirewallRules() != 0)
                throw new IOException("连续启动前仍有本产品网卡或防火墙规则。");
            var elapsed = Stopwatch.StartNew();
            var physical = NativeEgress.ReadPhysicalInterface();
            NativeEgress.Activate(physical);
            try
            {
                int[] ports = ProxyEngine.AvailablePorts(2, new HashSet<int>());
                using var engine = new ProxyEngine(new ProxyEndpoints(ports[0], ports[1], new Dictionary<string, int>()));
                await engine.SubmitAsync("""{"rules":["MATCH,DIRECT"]}""", validate: false, deadline.Token);
                int watchdogPid = 0;
                using var guardian = SystemProxyLease.Prepare(NormalLease,
                    id => StartWatchdog(NormalLease, id, out watchdogPid), deadline.Token);
                using var watchdog = OpenWatchdogObserver(watchdogPid);
                await using (var owned = await NativeTunCapture.StartAsync(dll, engine,
                    (_, _, _) => Task.FromResult(false), deadline.Token, guardian,
                    openDivert: (index, token) => NativeDivertDevice.StartAsync(divertDll, dllHash, driverHash, index, token),
                    isOwnEgress: NativeEgress.MatchesOwnedOutbound))
                {
                    if (!(await owned.ProbeHealthAsync(deadline.Token)).Healthy)
                        throw new IOException("连续启动的 TUN 双向挑战失败。");
                    await owned.ProbePhysicalHealthAsync(physical, deadline.Token);
                    guardian.Apply(engine.Endpoints.DefaultPort, deadline.Token, () => !owned.Completion.IsCompleted);
                    AssertLeaseApplied(NormalLease, before, Environment.ProcessId);
                    guardian.RestoreProxy();
                    // 与生产关闭顺序一致，先取消接入，再并行等待接入和核心收尾。
                    var captureStop = owned.DisposeAsync().AsTask();
                    await Task.WhenAll(captureStop, engine.StopProcessAsync()).WaitAsync(deadline.Token);
                }
                guardian.Dispose();
                await AssertLeaseRestoredAsync(NormalLease, before, watchdog);
                if (CaptureAdapter() != null || ProductFirewallRules() != 0)
                    throw new IOException("连续停止后仍有本产品网卡或防火墙规则。");
                Console.WriteLine($"PASS TUN 启停第 {round}/3 轮，{elapsed.ElapsedMilliseconds} ms；系统代理、网卡与防火墙均复核");
            }
            finally { NativeEgress.Deactivate(); }
        }
    }

    private static async Task RunCaptureChildAsync(string dll, string divertDll, string divertDllSha256,
        string divertDriverSha256)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var token = deadline.Token;
        int[] ports = ProxyEngine.AvailablePorts(2, new HashSet<int>());
        using var engine = new ProxyEngine(new ProxyEndpoints(ports[0], ports[1], new Dictionary<string, int>()));
        await engine.SubmitAsync("""{"rules":["MATCH,DIRECT"]}""", validate: false, token);
        string before = SystemProxyLease.CaptureTestFingerprint();
        var physical = NativeEgress.ReadPhysicalInterface();
        NativeEgress.Activate(physical);
        try
        {
            int watchdogPid = 0;
            using var guardian = SystemProxyLease.Prepare(CaptureCrashLease,
                id => StartWatchdog(CaptureCrashLease, id, out watchdogPid), token);
            await using var owned = await NativeTunCapture.StartAsync(dll, engine, (_, _, _) => Task.FromResult(false), token,
                guardian, openDivert: (tunIndex, ct) => NativeDivertDevice.StartAsync(divertDll, divertDllSha256,
                    divertDriverSha256, tunIndex, ct), isOwnEgress: NativeEgress.MatchesOwnedOutbound);
            try
            {
                var health = await owned.ProbeHealthAsync(token);
                if (!health.Healthy) throw new IOException("Capture 未通过健康检查。");
                await owned.ProbePhysicalHealthAsync(physical, token);
            }
            catch
            {
                // 子进程的标准输出只用于健康握手；失败摘要写到继承的标准错误。
                DumpCaptureDiagnostics("capture-child", owned, includeMessages: false);
                throw;
            }
            if (SystemProxyLease.CaptureTestFingerprint() != before)
                throw new IOException("Prepare 阶段提前修改了系统代理。");
            guardian.Apply(engine.Endpoints.DefaultPort, token, () => !owned.Completion.IsCompleted);
            if (!Guid.TryParse(CaptureAdapter()?.Id, out Guid adapter) || adapter == Guid.Empty)
                throw new IOException("未找到本次 Capture 的网卡 GUID。");
            Console.WriteLine($"{CaptureReady} {watchdogPid} {owned.InterfaceIndex} {adapter:D}");
            Console.Out.Flush();
            if (await Task.WhenAny(owned.Completion, Task.Delay(TimeSpan.FromMinutes(1))) == owned.Completion)
            {
                await owned.Completion;
                throw new IOException("Capture 在等候父进程终止期间提前结束。");
            }
        }
        finally { NativeEgress.Deactivate(); }
    }

    private static async Task VerifyCaptureCrashAsync(string dll, string divertDll, string divertDllSha256,
        string divertDriverSha256)
    {
        Console.WriteLine("RUN 带 guardian 的真实 Capture 崩溃回收");
        if (CaptureAdapter() != null || ProductFirewallRules() != 0)
            throw new IOException("已有产品网卡或规则，拒绝启动新的崩溃测试。");
        string before = SystemProxyLease.CaptureTestFingerprint();
        var start = Self("--capture-child", dll, divertDll, divertDllSha256, divertDriverSha256, "--allow-network-changes");
        start.RedirectStandardOutput = true;
        using var child = Process.Start(start) ?? throw new IOException("无法启动 Capture 所属子进程。");
        var errors = new List<Exception>();
        Guid adapter = Guid.Empty;
        int index = 0;
        Process watchdog = null;
        int? watchdogExit = null;
        string[] names = [];
        SystemProxyLease.FirewallRuleFingerprint[] registered = [];
        var beforeKill = new Dictionary<string, FirewallObservation>();
        string adapterBeforeKill = null;
        FirewallObservation modified = null, unrelated = null;
        bool killed = false;
        try
        {
            string ready = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(40));
            if (ready?.Split(' ') is not [CaptureReady, string pid, string networkIndex, string identity] ||
                !int.TryParse(pid, out int watchdogPid) || watchdogPid <= 0 || watchdogPid == child.Id ||
                watchdogPid == Environment.ProcessId || !int.TryParse(networkIndex, out index) || index <= 0 ||
                !Guid.TryParse(identity, out adapter) || adapter == Guid.Empty || child.HasExited)
                throw new IOException("未收到实际 Capture 和 guardian 的健康握手。");
            watchdog = OpenWatchdogObserver(watchdogPid);
            AssertLeaseApplied(CaptureCrashLease, before, child.Id);
            registered = SystemProxyLease.TestRegisteredFirewallRules(CaptureCrashLease, child.Id);
            names = registered.Select(rule => rule.Name).ToArray();
            if (!SystemProxyLease.IsTunAdapterPresent(adapter) || !NativeEgress.TestHasRoutes(index) ||
                ProductFirewallRules() != 4 || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 4 ||
                names.Any(name => ObserveFirewall(name)?.Fingerprint.Enabled != true))
                throw new IOException("崩溃前未观测到本次 adapter、routes 和四条已登记的活动规则。");
            modified = DisableFirewallForTest(names[0]);
            unrelated = AddUnrelatedFirewallForTest();
        }
        catch (Exception error) { errors.Add(error); }

        Diagnose("记录终止前网卡", () => adapterBeforeKill = DescribeAdapter(index, adapter));
        foreach (string name in names)
            Diagnose("记录终止前自有规则", () => beforeKill[name] = ObserveFirewall(name));
        using (watchdog)
        {
            try
            {
                if (child.HasExited) throw new IOException("Capture 所属进程在父进程执行 Kill 前已退出。");
                child.Kill(entireProcessTree: false);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                killed = true;
            }
            catch (Exception error) { errors.Add(error); }
            try { await AssertLeaseRestoredAsync(CaptureCrashLease, before, watchdog); }
            catch (Exception error) { errors.Add(error); }
            Diagnose("读取 Capture watchdog 退出码", () => { if (watchdog?.HasExited == true) watchdogExit = watchdog.ExitCode; });
        }
        try
        {
            await AssertCaptureGoneAsync(adapter, index);
            if (adapter != Guid.Empty && killed)
            {
                Console.WriteLine("RUN Capture 崩溃后：验证物理 HTTPS 不再被残留过滤句柄接管");
                // 不重开 WinDivert。若崩溃子进程的过滤器仍接管物理出站，新连接无法转发。
                NativeEgress.Activate(NativeEgress.ReadPhysicalInterface());
                try { await ReadDirectHttpsAsync(CancellationToken.None); }
                finally { NativeEgress.Deactivate(); }
                Console.WriteLine("PASS Capture 崩溃后：物理 HTTPS 能直接收发");
            }
        }
        catch (Exception error) { errors.Add(error); }
        try
        {
            int leaked = names.Count(name => name != modified?.Fingerprint.Name && ObserveFirewall(name) != null);
            if (leaked != 0) throw new IOException($"Capture 崩溃后仍残留 {leaked} 条未修改的自有防火墙规则。");
        }
        catch (Exception error) { errors.Add(error); }
        try
        {
            if (modified == null || unrelated == null ||
                ObserveFirewall(modified.Fingerprint.Name) != modified || ObserveFirewall(unrelated.Fingerprint.Name) != unrelated ||
                ProductFirewallRules() != 2)
                throw new IOException("watchdog 没有原样保留被修改的规则和未登记的同前缀规则。");
        }
        catch (Exception error) { errors.Add(error); }
        finally
        {
            if (errors.Count != 0)
            {
                Diagnose("watchdog 退出", () => Console.Error.WriteLine($"[DIAG watchdog] exit={watchdogExit?.ToString() ?? "not-observed"}"));
                Diagnose("终止前网卡", () => Console.Error.WriteLine($"[DIAG adapter before-kill] {adapterBeforeKill ?? "not-observed"}"));
                ReportAdapter("崩溃回收", index, adapter);
                for (int i = 0; i < registered.Length; i++)
                {
                    var expected = registered[i];
                    ReportRegisteredFirewall(i + 1, expected, beforeKill);
                }
                ReportProtectedFirewall("已修改", modified);
                ReportProtectedFirewall("未登记", unrelated);
            }
            // 只清测试故意留下且指纹仍相同的两条规则，不替 watchdog 清除它应清理的规则。
            foreach (var fixture in new[] { modified, unrelated })
            {
                try { RemoveFirewallFixture(fixture); }
                catch (Exception error)
                {
                    errors.Add(error);
                    ReportProtectedFirewall("测试对照规则清理失败", fixture);
                }
            }
        }
        if (errors.Count != 0) throw new AggregateException("Capture 崩溃恢复或防火墙归属验收失败。", errors);
        Console.WriteLine("PASS Capture 子进程崩溃：物理 HTTPS 恢复；网卡、路由和三条自有规则回收；修改及无关规则原样保留；代理和 journal 恢复");
    }

    private static async Task AssertCaptureGoneAsync(Guid adapter, int index)
    {
        long start = Stopwatch.GetTimestamp();
        do
        {
            bool adapterRemains = SystemProxyLease.IsTunAdapterPresent(adapter) || CaptureAdapter() != null;
            bool routesRemain = NativeEgress.TestHasRoutes(index);
            if (!adapterRemains && !routesRemain) return;
            if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(20))
                throw new IOException($"Capture 回收超时：网卡残留={adapterRemains}，路由残留={routesRemain}。");
            await Task.Delay(250);
        } while (true);
    }

    private static async Task VerifyProxyLeaseAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string before = SystemProxyLease.CaptureTestFingerprint();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int watchdogPid = 0;
        Process watchdog = null;
        try
        {
            using var lease = SystemProxyLease.Acquire(port, NormalLease,
                id => StartWatchdog(NormalLease, id, out watchdogPid), deadline.Token);
            watchdog = OpenWatchdogObserver(watchdogPid);
            AssertLeaseApplied(NormalLease, before, Environment.ProcessId);
        }
        finally
        {
            using (watchdog) await AssertLeaseRestoredAsync(NormalLease, before, watchdog);
        }
        Console.WriteLine("PASS 系统代理租约正常恢复并清除加密记录");

        var childStart = Self("--lease-child", port.ToString(), "--allow-network-changes");
        childStart.RedirectStandardOutput = true;
        using var child = Process.Start(childStart) ?? throw new IOException("无法启动租约测试子进程。");
        watchdog = null;
        try
        {
            string ready = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (ready == null || !ready.StartsWith(LeaseReady, StringComparison.Ordinal) ||
                !int.TryParse(ready.AsSpan(LeaseReady.Length), out watchdogPid) || watchdogPid <= 0 ||
                watchdogPid == child.Id || watchdogPid == Environment.ProcessId || child.HasExited)
                throw new IOException("租约子进程未完成真实 watchdog 握手。");
            watchdog = OpenWatchdogObserver(watchdogPid);
            AssertLeaseApplied(CrashLease, before, child.Id);
        }
        finally
        {
            // 只终止本次启动的租约所属进程，监护进程必须存活并自行恢复。
            using (watchdog)
            {
                try
                {
                    if (!child.HasExited) child.Kill(entireProcessTree: false);
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally { await AssertLeaseRestoredAsync(CrashLease, before, watchdog); }
            }
        }
        Console.WriteLine("PASS 租约所属进程被终止后，独立 watchdog 恢复系统代理并清除加密记录");
    }

    private static ProcessStartInfo Self(params string[] args)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath)
        {
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    private static Process StartWatchdog(string directory, Guid id, out int pid)
    {
        var watchdog = Process.Start(Self("--watch-system-proxy", directory, id.ToString("D")))
            ?? throw new IOException("无法启动测试 watchdog。");
        pid = watchdog.Id;
        return watchdog;
    }

    private static Process OpenWatchdogObserver(int pid)
    {
        var observer = Process.GetProcessById(pid);
        try
        {
            // guardian 持有其启动对象；测试在 watchdog 存活时打开独立句柄，持有至退出码核对完毕。
            _ = observer.SafeHandle;
            if (observer.HasExited)
                throw new IOException("测试打开观察句柄前 watchdog 已退出。");
            return observer;
        }
        catch
        {
            observer.Dispose();
            throw;
        }
    }

    private static void AssertLeaseApplied(string directory, string before, int owner)
    {
        if (SystemProxyLease.CaptureTestFingerprint() == before || !SystemProxyLease.TestJournalArmed(directory, owner))
            throw new IOException("代理租约未生效，或当前应用对应的加密恢复记录未就绪。");
    }

    private static async Task AssertLeaseRestoredAsync(string directory, string before, Process watchdog)
    {
        if (watchdog != null)
        {
            await watchdog.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (watchdog.ExitCode != 0) throw new IOException("代理 watchdog 未成功退出。");
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            while (!SystemProxyLease.TestJournalCleared(directory) || SystemProxyLease.CaptureTestFingerprint() != before)
                await Task.Delay(100, deadline.Token);
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        { throw new TimeoutException("系统代理未恢复原指纹或加密恢复记录未清空。", error); }
    }

    private async Task RunAsync(string dll, string divertDll, string divertDllSha256, string divertDriverSha256,
        string sshFixture, string powershell)
    {
        using var time = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        using var echoDatagrams = udpEcho;
        CancellationToken token = time.Token;
        if (CaptureAdapter() != null || ProductFirewallRules() != 0)
            throw new InvalidOperationException("已存在产品 TUN 网卡或规则，拒绝接管现有资源。");
        if (NetworkInterface.GetAllNetworkInterfaces().SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Any(item => item.Address.Equals(Target4) || item.Address.Equals(Target6)))
            throw new InvalidOperationException("合成回显目标是本机地址，无法验证 TUN。");

        var physical = NativeEgress.ReadPhysicalInterface();
        if (physical.Address4 == null)
            throw new InvalidOperationException("runner 没有可显式绑定的物理 IPv4 地址。");
        CaptureSshFixture ssh = null;
        // 物理出口启用后不允许拨号到回环地址；仍由本机回显端接收生产出站连接。
        using var echoConnections = tcpEcho = new TcpListener(physical.Address4, 0);
        IPAddress[] stunAddresses;
        using (var dns = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            dns.CancelAfter(TimeSpan.FromSeconds(10));
            stunAddresses = await Dns.GetHostAddressesAsync("stun.l.google.com", AddressFamily.InterNetwork, dns.Token);
        }
        var stun = new IPEndPoint(stunAddresses.FirstOrDefault(IsPublicIpv4)
            ?? throw new IOException("STUN 服务没有可用的公网 IPv4 地址。"), StunPort);
        string before = SystemProxyLease.CaptureTestFingerprint();
        var errors = new List<Exception>();
        int index = 0;
        Guid adapterIdentity = Guid.Empty;
        bool physicalActive = false;
        try
        {
            ssh = await CaptureSshFixture.StartAsync(sshFixture, powershell, physical.Address4, token);
            tcpEcho.Start();
            int echoPort = ((IPEndPoint)tcpEcho.LocalEndpoint).Port;
            var ports = ProxyEngine.AvailablePorts(2, new HashSet<int> { echoPort, TcpPort, UdpPort, SshPort, ssh.ProxyPort });
            using var engine = new ProxyEngine(new ProxyEndpoints(ports[0], ports[1], new Dictionary<string, int>()));
            try
            {
                string processRule = $"AND,((PROCESS-NAME,curl.exe),(IP-CIDR,{Target4}/32,no-resolve),(DST-PORT,{TcpPort}))";
                // 真正发包的是 curl.exe；只有它继承测试宿主的进程名规则，才会匹配此出口。
                string parentRule = $"AND,((PROCESS-NAME,{Path.GetFileName(Environment.ProcessPath)})," +
                    $"(DOMAIN,{ConnectHost}),(DST-PORT,{ConnectPort}))";
                string stunRule = $"AND,((NETWORK,udp),(IP-CIDR,{stun.Address}/32,no-resolve),(DST-PORT,{StunPort}))";
                string sshRule = $"AND,((PROCESS-NAME,ssh.exe),(IP-CIDR,{Target4}/32,no-resolve),(DST-PORT,{SshPort}))";
                var ancestors = NativeProcessTree.Ancestors(Environment.ProcessId);
                var runnerControl = new[] { "Runner.Worker.exe", "Runner.Listener.exe" }
                    .Where(name => ancestors.Contains(name, StringComparer.OrdinalIgnoreCase))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (runnerControl.Count == 0)
                    throw new IOException("未核验到本次 GitHub runner 的控制进程祖先。");
                var rules = new JsonArray(parentRule + ",ci-connect", processRule + ",ci-curl", stunRule + ",DIRECT",
                    sshRule + ",ci-ssh", $"IP-CIDR,{Target4}/32,ci-echo", $"IP-CIDR6,{Target6}/128,ci-echo");
                foreach (string name in runnerControl)
                    rules.Add($"AND,((PROCESS-NAME,{name}),(NETWORK,tcp),(DST-PORT,443)),DIRECT");
                rules.Add("MATCH,REJECT");
                Console.WriteLine($"[CI CONTROL] Verified runner HTTPS owners: {string.Join(", ", runnerControl)}");
                var plan = new JsonObject
                {
                    ["proxies"] = new JsonArray(EchoProxy("ci-echo", physical.Address4, echoPort),
                        EchoProxy("ci-curl", physical.Address4, echoPort),
                        EchoProxy("ci-connect", physical.Address4, echoPort),
                        EchoProxy("ci-ssh", physical.Address4, ssh.ProxyPort)),
                    ["rules"] = rules
                };
                await engine.SubmitAsync(plan.ToJsonString(), validate: false, token);
                // 代理租约已单独恢复；公网 HTTPS 由生产物理出口直连，无需添加分流规则。
                NativeEgress.Activate(physical);
                physicalActive = true;
                var ownedHttps = new ConcurrentDictionary<NativeNatFlow, byte>();
                var abortFlow = new TaskCompletionSource<NativeNatFlow>(TaskCreationOptions.RunContinuationsAsynchronously);
                var socketClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var resetMatched = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                capture = await NativeTunCapture.StartAsync(dll, engine, (packet, request, ct) =>
                    {
                        // PROCESS-NAME 也会匹配祖先；测试子进程不得继承 runner 控制出口。
                        for (int i = 0; i < request.ProcessAncestors.Length; i++)
                            if (runnerControl.Contains(request.ProcessAncestors[i]))
                                request.ProcessAncestors[i] = "";
                        return RouteRawAsync(packet, request, ct);
                    }, token,
                    openDivert: (tunIndex, ct) => NativeDivertDevice.StartAsync(divertDll, divertDllSha256,
                        divertDriverSha256, tunIndex, ct),
                    isOwnEgress: packet =>
                    {
                        var flow = packet.Metadata.OriginalFlow;
                        bool abort = (packet.Info.TcpFlags & NativeTcpFlags.Rst) != 0 &&
                            abortFlow.Task.IsCompletedSuccessfully && abortFlow.Task.Result == flow;
                        // 确保测试观察的是套接字已经关闭后才处理的物理 RST。
                        if (abort && !socketClosed.Task.Wait(TimeSpan.FromSeconds(3))) return false;
                        bool owned = NativeEgress.MatchesOwnedOutbound(packet);
                        if (abort) resetMatched.TrySetResult(owned);
                        if (owned && flow.Protocol == ProtocolType.Tcp && flow.DestinationPort == 443)
                            ownedHttps.TryAdd(flow, 0);
                        return owned;
                    });
                index = capture.InterfaceIndex;
                var adapter = CaptureAdapter() ?? throw new IOException("启动后未观察到产品网卡。");
                adapterIdentity = Guid.Parse(adapter.Id);
                var properties = adapter.GetIPProperties();
                var v4 = properties.GetIPv4Properties();
                var v6 = properties.GetIPv6Properties();
                if (adapter.OperationalStatus != OperationalStatus.Up || v4.Index != index || v6.Index != index ||
                    ProductFirewallRules() != 4)
                    throw new IOException("未观察到本次启动的双栈 TUN 网卡及四条监听规则。");
                if (SystemProxyLease.CaptureTestFingerprint() != before)
                    throw new IOException("独立 Capture 启动时系统代理指纹发生变化。");

                var health = await capture.ProbeHealthAsync(token);
                if (!health.Healthy || health.Ipv4 != true || health.Ipv6 != true)
                    throw new IOException("Capture 内置双栈探针未通过。");
                Console.WriteLine("PASS Capture 内置双栈探针");
                await capture.ProbePhysicalHealthAsync(physical, token);
                Console.WriteLine("PASS Capture 内置物理 TCP/UDP 随机挑战");
                await VerifyOwnedHttpsAsync(ownedHttps, token);
                using (var abort = await NativeEgress.ConnectAsync("api.ipify.org", 443, false, token))
                {
                    var source = (IPEndPoint)abort.LocalEndPoint;
                    var destination = (IPEndPoint)abort.RemoteEndPoint;
                    abortFlow.SetResult(new(ProtocolType.Tcp, source.Address, (ushort)source.Port,
                        destination.Address, (ushort)destination.Port));
                    var beforeAbort = capture.GetStats();
                    abort.Close(0);
                    socketClosed.SetResult();
                    if (!await resetMatched.Task.WaitAsync(TimeSpan.FromSeconds(8), token))
                        throw new IOException("已关闭自有套接字的物理 RST 丢失出口归属。");
                    for (int i = 0; i < 40 && capture.GetStats().DivertPassedPackets == beforeAbort.DivertPassedPackets; i++)
                        await Task.Delay(50, token);
                    var after = capture.GetStats();
                    if (after.DivertPassedPackets == beforeAbort.DivertPassedPackets ||
                        after.DivertInjectionDrops != beforeAbort.DivertInjectionDrops)
                        throw new IOException("已关闭自有套接字的物理 RST 未通过 WinDivert 回送。");
                    Console.WriteLine("PASS WinDivert 自有 TCP 套接字关闭后的物理 RST");
                }
                await ExerciseAsync("IPv4", Target4, capture.Address4, v4.Mtu, token);
                await ExerciseAsync("IPv6", Target6, capture.Address6, v6.Mtu, token);
                await VerifyCurlAsync(engine, processRule, "ci-curl", token);
                await VerifyCurlAsync(engine, processRule, "ci-curl", token, absoluteOrigin: true);
                await VerifyStunAsync(engine, stun, stunRule, token);
                await ExerciseAsync("绑定物理 IPv4", Target4, physical.Address4, v4.Mtu, token, physicalIndex: physical.Index4);
                var beforeSsh = capture.GetStats();
                await ssh.RunAsync(async ct =>
                {
                    // 已认证的 SSH 进入空闲后重载规则，原连接必须继续使用已建立的出口。
                    var changed = (JsonObject)plan.DeepClone();
                    changed["rules"].AsArray().Insert(0, sshRule + ",REJECT");
                    await engine.ReloadAsync(changed.ToJsonString(), engine.Endpoints, ct, token);
                    var next = await engine.SelectPacketAsync(new(Target4.ToString(), SshPort, "ssh.exe", 0, Target4),
                        udp: false, ct);
                    if (next.Outlet != "REJECT")
                        throw new IOException("SSH 空闲期间提交的新规则没有对新连接生效。");
                    Console.WriteLine("PASS SSH 空闲期间新规则已生效，原会话继续验收");
                }, token);
                await engine.ReloadAsync(plan.ToJsonString(), engine.Endpoints, token, token);
                var afterSsh = capture.GetStats();
                if (!capture.TestObservedSshNat(Target4, SshPort) ||
                    afterSsh.NatOutboundPackets <= beforeSsh.NatOutboundPackets ||
                    afterSsh.NatReplyPackets <= beforeSsh.NatReplyPackets)
                    throw new IOException("真实 SSH 虽已结束，但未证实本次 TUN/NAT 双向路径。");
                AssertRuleRecord(engine, $"{Target4}:{SshPort}", "tcp", sshRule, "ci-ssh");
                Console.WriteLine("PASS 真实 OpenSSH 经 TUN/NAT：90 秒无保活、随机挑战、双向各 1 MiB SHA256、EOF、进程选路和捕获回注");
                Console.WriteLine("RUN 真实捕获 TCP 空闲 40 秒后继续双向传输，不启用保活");
                await ProbeTcpAsync(Target4, physical.Address4, 127, token, TimeSpan.FromSeconds(40));
                await ProbeTcpAsync(Target6, capture.Address6, 127, token, TimeSpan.FromSeconds(40));
                Console.WriteLine("PASS 绑定物理 IPv4 与 TUN IPv6 长连接空闲超过 32 秒后仍能完整收发和半关闭");
                await VerifyVirtualDnsAsync(engine, plan, token);
                await VerifyCurlAsync(engine, parentRule, "ci-connect", token, throughLegacyProxy: true);
                await VerifyCurlAsync(engine, parentRule, "ci-connect", token, throughLegacyProxy: true, socksProxy: true);
                if (capture.Completion.IsCompleted)
                    throw new IOException("验证期间 Capture 提前退出。", capture.Completion.Exception);
            }
            catch (Exception failure)
            {
                errors.Add(failure);
                ReportCaptureFailure(capture, engine, index);
            }
            finally
            {
                if (capture != null)
                {
                    try
                    {
                        await capture.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
                        await capture.Completion;
                    }
                    catch (Exception cleanup)
                    {
                        errors.Add(cleanup);
                        ReportAdapter("正常停止失败", index, adapterIdentity);
                    }
                }
            }
        }
        catch (Exception failure) { errors.Add(failure); }
        finally
        {
            try
            {
                // 网卡身份消失意味着它不再持有接口地址或 DNS；单独核对路由及规则。
                if (index != 0) await AssertCaptureGoneAsync(adapterIdentity, index);
                if (CaptureAdapter() != null || NativeEgress.TestHasRoutes(index) || ProductFirewallRules() != 0)
                    throw new IOException("停止后仍有本次 Capture 创建的网卡、路由或入站规则。");
                if (physicalActive && (capture == null || capture.Completion.IsCompleted))
                    NativeEgress.Deactivate();
                if (SystemProxyLease.CaptureTestFingerprint() != before)
                    throw new IOException("停止后系统代理指纹与启动前不一致。");
            }
            catch (Exception cleanup)
            {
                errors.Add(cleanup);
                ReportAdapter("正常停止回收检查", index);
            }
            if (ssh != null)
            {
                try { await ssh.DisposeAsync(); }
                catch (Exception cleanup) { errors.Add(cleanup); }
            }
        }
        if (errors.Count != 0)
            throw new AggregateException("真实 Capture 验证或回收失败。", errors);
        Console.WriteLine("PASS Windows Capture 正常停止：网卡、路由和入站规则已回收，系统代理指纹未变。");
    }

    private static JsonObject EchoProxy(string name, IPAddress address, int port) =>
        new() { ["name"] = name, ["type"] = "http", ["server"] = address.ToString(), ["port"] = port };

    private sealed class CaptureSshFixture : IAsyncDisposable
    {
        private readonly Process process;
        private readonly Task<string> diagnostics;
        private bool probeFailed;
        internal int ProxyPort { get; private set; }

        private CaptureSshFixture(Process process)
        {
            this.process = process;
            diagnostics = process.StandardError.ReadToEndAsync();
        }

        internal static async Task<CaptureSshFixture> StartAsync(string script, string powershell, IPAddress physical,
            CancellationToken token)
        {
            var start = new ProcessStartInfo(powershell)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-File", script,
                "-PhysicalAddress", physical.ToString(), "-SyntheticHost", Target4.ToString(),
                "-SyntheticPort", SshPort.ToString() }) start.ArgumentList.Add(argument);
            var fixture = new CaptureSshFixture(Process.Start(start) ?? throw new IOException("SSH 验收服务未启动。"));
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(90));
                string line = await fixture.process.StandardOutput.ReadLineAsync(deadline.Token);
                if (line?.Split(' ') is not ["SSH_FIXTURE_READY", var port] ||
                    !int.TryParse(port, out int value) || value is < 1 or > 65535)
                {
                    string phase = line != null && System.Text.RegularExpressions.Regex.IsMatch(line,
                        @"\ASSH_FIXTURE_FAILURE [A-Za-z0-9_-]+ [A-Za-z0-9_.]+\z") ? " " + line : "";
                    throw new IOException("SSH 验收服务未返回有效准备结果。" + phase);
                }
                fixture.ProxyPort = value;
                return fixture;
            }
            catch (Exception failure)
            {
                try { await fixture.DisposeAsync(); }
                catch (Exception cleanup) { throw new AggregateException("SSH 验收准备及收尾均未完成。", failure, cleanup); }
                throw;
            }
        }

        internal async Task RunAsync(Func<CancellationToken, Task> onIdle, CancellationToken token)
        {
            string phase = "Control", code = "RunFailed";
            Console.WriteLine($"[SSH_CAPTURE_RUN_BEGIN] {DateTimeOffset.UtcNow:O}");
            try
            {
                await process.StandardInput.WriteLineAsync("RUN");
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(150));
                string line = await process.StandardOutput.ReadLineAsync(deadline.Token);
                bool idleReported = line == "SSH_FIXTURE_IDLE";
                if (idleReported)
                {
                    phase = "IdleRuleReload";
                    code = "IdleRuleReloadFailed";
                    await onIdle(deadline.Token);
                    line = await process.StandardOutput.ReadLineAsync(deadline.Token);
                }
                const string prefix = "SSH_FIXTURE_RESULT ";
                if (line == null || !line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    code = "MissingResult";
                    throw new IOException("SSH 验收服务未返回连续性结果。");
                }
                phase = "Result";
                code = "InvalidResult";
                using var document = JsonDocument.Parse(line[prefix.Length..]);
                var result = document.RootElement;
                bool clientVerified = result.GetProperty("ProbeSuccess").GetBoolean();
                string relayClosure = ReadResultLabel(result, "RelayClosure", "Invalid");
                if (clientVerified)
                    Console.WriteLine($"[SSH_CLIENT_VERIFIED] IdleSeconds={result.GetProperty("ObservedIdleSeconds").GetDouble():F3} " +
                        $"Challenge={result.GetProperty("ChallengeVerified").GetBoolean()} " +
                        $"UploadBytes={result.GetProperty("UploadBytesVerified").GetInt32()} " +
                        $"DownloadBytes={result.GetProperty("DownloadBytesVerified").GetInt32()} " +
                        $"EOF={result.GetProperty("EofVerified").GetBoolean()} ExitCode={result.GetProperty("ExitCode").GetInt32()} " +
                        $"RelayClosure={relayClosure}");
                phase = ReadResultLabel(result, "Phase", "Unknown");
                code = ReadResultLabel(result, "ErrorCode", "InvalidResult");
                probeFailed = !result.GetProperty("Success").GetBoolean();
                bool reverseVerified = result.TryGetProperty("ReverseForwardVerified", out var verified) &&
                    verified.GetBoolean();
                bool reverseReleased = result.TryGetProperty("ReverseForwardReleased", out var released) &&
                    released.GetBoolean();
                if (!idleReported || probeFailed || !clientVerified ||
                    relayClosure is not ("Complete" or "ServerResetAfterSshComplete") ||
                    !reverseVerified || !reverseReleased ||
                    result.GetProperty("ObservedIdleSeconds").GetDouble() < 90 ||
                    !result.GetProperty("ChallengeVerified").GetBoolean() ||
                    result.GetProperty("UploadBytesVerified").GetInt32() != 1048576 ||
                    result.GetProperty("DownloadBytesVerified").GetInt32() != 1048576 ||
                    !result.GetProperty("EofVerified").GetBoolean() || result.GetProperty("ExitCode").GetInt32() != 0)
                    throw new IOException("真实 OpenSSH 经 TUN 的空闲、数据校验、反向转发或退出结果未通过：" + phase + "/" + code);
                Console.WriteLine("PASS SSH 反向转发：空闲后双向随机挑战，退出后原端口释放");
                code = "None";
            }
            catch (OperationCanceledException)
            {
                code = token.IsCancellationRequested ? "CaptureCancelled" : "ResultTimeout";
                throw;
            }
            finally { Console.WriteLine($"[SSH_CAPTURE_RUN_END] {DateTimeOffset.UtcNow:O} Phase={phase} ErrorCode={code}"); }
        }

        private static string ReadResultLabel(JsonElement result, string field, string fallback) =>
            result.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is string text &&
            System.Text.RegularExpressions.Regex.IsMatch(text, @"\A[A-Za-z][A-Za-z0-9]{0,47}\z") ? text : fallback;

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!process.HasExited)
                {
                    await process.StandardInput.WriteLineAsync("STOP");
                    process.StandardInput.Close();
                    try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)); }
                    catch (TimeoutException) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
                }
                string cleanupDiagnostic = await diagnostics;
                // 协议中的 1 也表示已报告的探测失败；清理失败会另写 stderr。
                if (process.ExitCode != 0 &&
                    !(process.ExitCode == 1 && probeFailed && cleanupDiagnostic.Length == 0))
                    throw new IOException("SSH 验收服务未正常收尾，退出码 " + process.ExitCode + "。");
            }
            finally { process.Dispose(); }
        }
    }

    private static bool IsPublicIpv4(IPAddress address)
    {
        byte[] ip = address.GetAddressBytes();
        return ip.Length == 4 && ip[0] is > 0 and < 224 and not (10 or 127) &&
            !(ip[0] == 100 && ip[1] is >= 64 and <= 127) &&
            !(ip[0] == 169 && ip[1] == 254) && !(ip[0] == 172 && ip[1] is >= 16 and <= 31) &&
            !(ip[0] == 192 && (ip[1] == 168 || (ip[1] == 0 && ip[2] is 0 or 2))) &&
            !(ip[0] == 198 && (ip[1] is 18 or 19 || (ip[1] == 51 && ip[2] == 100))) &&
            !(ip[0] == 203 && ip[1] == 0 && ip[2] == 113);
    }

    private async Task VerifyOwnedHttpsAsync(ConcurrentDictionary<NativeNatFlow, byte> ownedHttps,
        CancellationToken cancellation)
    {
        Console.WriteLine("RUN WinDivert 自有 TCP 出口：Capture 活跃期间直连 ipify HTTPS");
        long before = capture.GetStats().DivertPassedPackets;
        NativeNatFlow? connection = null;
        await ReadDirectHttpsAsync(cancellation, flow => connection = flow);
        long passed = capture.GetStats().DivertPassedPackets - before;
        // DNS 或其他连接的放行计数不能替代本次 HTTPS 套接字的真实登记匹配。
        if (connection is not { } flow || !ownedHttps.ContainsKey(flow) || passed <= 0)
            throw new IOException($"ipify HTTPS 已响应，但未证明本次 TCP 套接字走自有出口（WinDivert 放行增量 {passed}）。");
        Console.WriteLine($"PASS WinDivert 自有 TCP 出口：HTTPS 返回公网 IP，匹配本次套接字（放行增量 {passed}）");
    }

    private static async Task ReadDirectHttpsAsync(CancellationToken cancellation, Action<NativeNatFlow> observe = null)
    {
        using var scenario = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        scenario.CancelAfter(TimeSpan.FromSeconds(12));
        CancellationToken token = scenario.Token;
        using var handler = ExitIpDetection.CreateHandler(0);
        if (observe != null)
        {
            var connectDirect = handler.ConnectCallback;
            handler.ConnectCallback = async (context, ct) =>
            {
                // 原样使用生产直连拨号，只记录完成连接的套接字两端。
                var stream = (NetworkStream)await connectDirect(context, ct);
                var source = (IPEndPoint)stream.Socket.LocalEndPoint;
                var destination = (IPEndPoint)stream.Socket.RemoteEndPoint;
                observe(new NativeNatFlow(ProtocolType.Tcp, source.Address, checked((ushort)source.Port),
                    destination.Address, checked((ushort)destination.Port)));
                return stream;
            };
        }
        using var client = new HttpClient(handler, disposeHandler: false);
        using var response = await client.GetAsync("https://api.ipify.org/", HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        using var body = await response.Content.ReadAsStreamAsync(token);
        byte[] buffer = new byte[65];
        int length = await body.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        string value = Encoding.UTF8.GetString(buffer, 0, length).Trim();
        if (length == buffer.Length || !IPAddress.TryParse(value, out var address) ||
            (address.AddressFamily == AddressFamily.InterNetwork
                ? address.ToString() != value || !IsPublicIpv4(address)
                : address.ScopeId != 0 || (address.GetAddressBytes()[0] & 0xe0) != 0x20))
            throw new IOException("ipify HTTPS 未返回有效公网 IP。");

    }

    private async Task VerifyCurlAsync(ProxyEngine engine, string rule, string outlet, CancellationToken cancellation,
        bool throughLegacyProxy = false, bool socksProxy = false, bool absoluteOrigin = false)
    {
        string label = absoluteOrigin ? "源站绝对地址 HTTP 保持原始目标" :
            socksProxy ? "旧 SOCKS5 代理改按最终目标选路并继承父进程规则" :
            throughLegacyProxy ? "旧 HTTP 代理 CONNECT 改按最终目标选路并继承父进程规则" : "真实 curl.exe 进程规则";
        Console.WriteLine($"RUN TUN {label}");
        string capturedEndpoint = new IPEndPoint(Target4, TcpPort).ToString();
        string authority = throughLegacyProxy ? $"{ConnectHost}:{ConnectPort}" : capturedEndpoint;
        string resource = throughLegacyProxy ? "/capture-connect" : "/capture-process";
        if (absoluteOrigin) resource = $"http://origin-virtual.test:{TcpPort}/capture-process";
        NativeEgress.AssertCaptureRoute(Target4, capture.Address4, capture.InterfaceIndex);
        using var scenario = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        scenario.CancelAfter(TimeSpan.FromSeconds(12));
        CancellationToken token = scenario.Token;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "curl.exe"))
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
        };
        foreach (string arg in new[] { "-q", "-fsS", "--noproxy", throughLegacyProxy ? "" : "*",
            "--proxy", throughLegacyProxy ? $"{(socksProxy ? "socks5h" : "http")}://{capturedEndpoint}" : "", "--max-time", "10",
            "--interface", capture.Address4.ToString(), "--http1.1" })
            start.ArgumentList.Add(arg);
        if (throughLegacyProxy && !socksProxy) start.ArgumentList.Add("--proxytunnel");
        if (absoluteOrigin)
        {
            start.ArgumentList.Add("--request-target");
            start.ArgumentList.Add(resource);
            start.ArgumentList.Add("--header");
            start.ArgumentList.Add($"Host: origin-virtual.test:{TcpPort}");
            start.ArgumentList.Add("--header");
            start.ArgumentList.Add("Authorization: Bearer origin-only-test");
        }
        start.ArgumentList.Add($"http://{authority}{(absoluteOrigin ? "/capture-process" : resource)}");
        using var curl = Process.Start(start) ?? throw new IOException("无法启动真实 curl.exe。");
        try
        {
            Task<string> output = curl.StandardOutput.ReadToEndAsync(token);
            Task<string> error = curl.StandardError.ReadToEndAsync(token);
            await Task.WhenAll(ServeCurlAsync(), curl.WaitForExitAsync(token), output, error);
            if (curl.ExitCode != 0 || output.Result != "curl-ok")
                throw new IOException($"curl 未从本机测试出口返回预期结果（退出码 {curl.ExitCode}）。");
            AssertRuleRecord(engine, absoluteOrigin ? $"origin-virtual.test:{TcpPort}" : authority, "tcp", rule, outlet);
        }
        finally
        {
            if (!curl.HasExited) curl.Kill(entireProcessTree: false);
            await curl.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Console.WriteLine($"PASS TUN {label}：上游目标、双向传输和选路记录符合预期");

        async Task ServeCurlAsync()
        {
            using var peer = await tcpEcho.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            await ConfirmConnectAsync(stream, authority, token);
            // 握手后必须直接收到隧道内容；旧代理的 CONNECT 不得再作为负载透传。
            string request = await ReadHttpHeaderAsync(stream, token);
            if (!request.StartsWith($"GET {resource} HTTP/1.1\r\n", StringComparison.Ordinal))
                throw new IOException("未收到经过透明出口的 curl HTTP 请求。");
            if (absoluteOrigin && !request.Contains("Authorization: Bearer origin-only-test\r\n", StringComparison.Ordinal))
                throw new IOException("源站认证信息没有保持在原始目标连接内。");
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 7\r\nConnection: close\r\n\r\ncurl-ok"u8.ToArray(), token);
            peer.Client.Shutdown(SocketShutdown.Send);
        }
    }

    private async Task VerifyVirtualDnsAsync(ProxyEngine engine, JsonObject plan, CancellationToken cancellation)
    {
        Console.WriteLine("RUN TUN 虚拟 DNS：双栈基线，热更新禁用 IPv6 后验证 AAAA NODATA 和 A");
        var destination = new IPEndPoint(capture.VirtualDns4, 53);
        NativeEgress.AssertCaptureRoute(destination.Address, capture.Address4, capture.InterfaceIndex);
        using var scenario = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        scenario.CancelAfter(TimeSpan.FromSeconds(20));
        CancellationToken token = scenario.Token;
        using var client = new UdpClient(new IPEndPoint(capture.Address4, 0));
        client.Connect(destination);
        var bound = (IPEndPoint)client.Client.LocalEndPoint;
        await QueryAsync(28);
        plan["ipv6"] = false;
        await engine.ReloadAsync(plan.ToJsonString(), engine.Endpoints, token, cancellation);
        await QueryAsync(28, expectNoData: true);
        await QueryAsync(1);
        if (!capture.TestObservedUdp(bound, destination, physicalIndex: null))
            throw new IOException("未在 TUN 上观察到虚拟 DNS 查询的实际五元组。");
        Console.WriteLine("PASS TUN 虚拟 DNS：同一双栈域名的 AAAA 改为 NOERROR 空答复，A 仍返回公网 IPv4");

        async Task QueryAsync(ushort type, bool expectNoData = false)
        {
            // 双栈域名先验收非空 AAAA，避免真实上游本来无记录时误判禁用策略已生效。
            ReadOnlySpan<byte> name = "\u0003www\u0006google\u0003com\0"u8;
            var query = new byte[12 + name.Length + 4];
            RandomNumberGenerator.Fill(query.AsSpan(0, 2));
            query[2] = 1;
            query[5] = 1;
            name.CopyTo(query.AsSpan(12));
            BinaryPrimitives.WriteUInt16BigEndian(query.AsSpan(query.Length - 4), type);
            query[^1] = 1;
            var question = NativeEgress.ReadDnsQuestion(query);

            await client.SendAsync(query.AsMemory(), token);
            UdpReceiveResult received = await client.ReceiveAsync(token);
            byte[] reply = received.Buffer;
            if (!received.RemoteEndPoint.Equals(destination) || reply.Length < 12 ||
                !reply.AsSpan(0, 2).SequenceEqual(query.AsSpan(0, 2)) || (reply[2] & 0x82) != 0x80 ||
                (reply[3] & 0x0f) != 0)
                throw new IOException($"虚拟 DNS 回包来源、事务号或 NOERROR 状态不符（QTYPE={type}）。");
            IPAddress[] answers = NativeEgress.ReadAddressAnswers(reply, question, out _);
            if (expectNoData)
            {
                if (answers.Length != 0 || reply.Length != query.Length ||
                    reply.AsSpan(6, 6).IndexOfAnyExcept((byte)0) >= 0 ||
                    !reply.AsSpan(12).SequenceEqual(query.AsSpan(12)))
                    throw new IOException("禁用 IPv6 后，AAAA 未返回保留原问题的合法 NODATA。");
            }
            else if (type == 1 ? !answers.Any(IsPublicIpv4) : !answers.Any(address => address.AddressFamily == AddressFamily.InterNetworkV6))
                throw new IOException($"虚拟 DNS 未返回可用地址（QTYPE={type}）。");
        }
    }

    private async Task VerifyStunAsync(ProxyEngine engine, IPEndPoint target, string rule,
        CancellationToken cancellation)
    {
        Console.WriteLine("RUN UDP NAT：公网 STUN，两次绑定请求复用同一应用套接字");
        NativeEgress.AssertCaptureRoute(target.Address, capture.Address4, capture.InterfaceIndex);
        using var scenario = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        scenario.CancelAfter(TimeSpan.FromSeconds(16));
        CancellationToken token = scenario.Token;
        var before = capture.GetStats();
        try
        {
            using var app = new UdpClient(new IPEndPoint(capture.Address4, 0));
            app.Connect(target);
            var local = (IPEndPoint)app.Client.LocalEndPoint;
            var first = await BindAsync();
            var second = await BindAsync();
            if (!first.Equals(second) || !local.Equals(app.Client.LocalEndPoint))
                throw new IOException("两次 STUN 请求的应用端口或公网映射发生变化。");

            NativeTunCaptureStats after;
            do
            {
                after = capture.GetStats();
                if (after.RawAcceptedPackets != before.RawAcceptedPackets || after.RawInjectedPackets != before.RawInjectedPackets)
                    throw new IOException("STUN 进入了原始包路径，不能计为 UDP NAT。");
                if (after.NatOutboundPackets >= before.NatOutboundPackets + 2 &&
                    after.NatReplyPackets >= before.NatReplyPackets + 2) break;
                await Task.Delay(10, token);
            } while (true);
            AssertRuleRecord(engine, target.ToString(), "udp", rule, "DIRECT");

            async Task<IPEndPoint> BindAsync()
            {
                var request = new byte[20];
                BinaryPrimitives.WriteUInt16BigEndian(request, 0x0001);
                BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4), StunCookie);
                RandomNumberGenerator.Fill(request.AsSpan(8));
                if (await app.SendAsync(request.AsMemory(), token) != request.Length)
                    throw new IOException("STUN 请求未完整发送。");
                UdpReceiveResult reply = await app.ReceiveAsync(token);
                if (!reply.RemoteEndPoint.Equals(target)) throw new IOException("STUN 回包来源不符。");
                return ReadStunReply(reply.Buffer, request.AsSpan(8));
            }
        }
        catch (OperationCanceledException error) when (!cancellation.IsCancellationRequested && scenario.IsCancellationRequested)
        { throw new TimeoutException("公网 STUN 双向 UDP NAT 超时，未通过验收。", error); }
        Console.WriteLine("PASS UDP NAT：双向计数增加，两次真实 STUN 响应及映射通过校验");
    }

    private static IPEndPoint ReadStunReply(ReadOnlySpan<byte> reply, ReadOnlySpan<byte> transaction)
    {
        if (reply.Length < 20 || (reply.Length & 3) != 0 || BinaryPrimitives.ReadUInt16BigEndian(reply) != 0x0101 ||
            BinaryPrimitives.ReadUInt16BigEndian(reply[2..]) != reply.Length - 20 ||
            BinaryPrimitives.ReadUInt32BigEndian(reply[4..]) != StunCookie || !reply.Slice(8, 12).SequenceEqual(transaction))
            throw new IOException("STUN 响应头、长度、魔数或事务号不符。");
        IPEndPoint mapped = null;
        int pos = 20;
        Span<byte> bytes = stackalloc byte[4];
        while (pos < reply.Length)
        {
            int kind = BinaryPrimitives.ReadUInt16BigEndian(reply[pos..]);
            int size = BinaryPrimitives.ReadUInt16BigEndian(reply[(pos + 2)..]);
            pos += 4;
            int padded = (size + 3) & ~3;
            if (padded > reply.Length - pos) throw new IOException("STUN 属性越界。");
            if (kind == 0x0020)
            {
                if (mapped != null || size != 8 || reply[pos] != 0 || reply[pos + 1] != 1)
                    throw new IOException("STUN IPv4 XOR-MAPPED-ADDRESS 无效。");
                int port = BinaryPrimitives.ReadUInt16BigEndian(reply[(pos + 2)..]) ^ (int)(StunCookie >> 16);
                if (port == 0) throw new IOException("STUN 映射端口无效。");
                uint address = BinaryPrimitives.ReadUInt32BigEndian(reply[(pos + 4)..]) ^ StunCookie;
                BinaryPrimitives.WriteUInt32BigEndian(bytes, address);
                mapped = new IPEndPoint(new IPAddress(bytes), port);
            }
            pos += padded;
        }
        return mapped ?? throw new IOException("STUN 响应没有 IPv4 XOR 映射。");
    }

    private static void AssertRuleRecord(ProxyEngine engine, string target, string network, string rule, string outlet)
    {
        var records = new List<ConnectionRecord>();
        while (engine.TryReadConnection(out ConnectionRecord entry))
        {
            if (entry.Target == target && entry.Network == network && entry.MatchedRule == rule &&
                entry.Outlet == outlet && entry.Problem == null) return;
            records.Add(entry);
        }
        Diagnose("规则记录不匹配", () =>
        {
            Console.Error.WriteLine($"[DIAG route] expected network={network} target={target} rule={rule} outlet={outlet}");
            foreach (var record in records.TakeLast(20)) ReportConnection(record);
        });
        throw new IOException("产品连接记录未证实预期的规则和出口。");
    }

    private async Task<bool> RouteRawAsync(ReadOnlyMemory<byte> packet, ProxyRequest request, CancellationToken token)
    {
        var status = NativeIpPacket.Read(packet.Span, out var info);
        if (status != NativeIpPacketStatus.Success || info.Protocol != ProtocolType.Udp ||
            info.DestinationPort != UdpPort || !IsTestDestination(info.DestinationAddress))
            return false;
        if (request.Port != UdpPort || request.Host != info.DestinationAddress.ToString())
            throw new InvalidDataException("Capture UDP 回调未保留原始目标。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var relay = new UdpClient(AddressFamily.InterNetwork);
        relay.Connect((IPEndPoint)udpEcho.Client.LocalEndPoint);
        await relay.SendAsync(packet.Slice(info.PayloadOffset, info.PayloadLength), deadline.Token);
        byte[] reply = (await relay.ReceiveAsync(deadline.Token)).Buffer;
        if (NativeIpPacket.CreateUdpResponse(packet.Span, reply, out byte[] response) != NativeIpPacketStatus.Success)
            throw new IOException("不能构造 UDP 回显响应。");
        await capture.InjectAsync(response, deadline.Token);
        return true;
    }

    private async Task ExerciseAsync(string label, IPAddress target, IPAddress source, int mtu, CancellationToken token,
        int? physicalIndex = null)
    {
        Console.WriteLine($"RUN  {label} TCP NAT / UDP 捕获回注");
        if (physicalIndex != null)
        {
            // 带源地址的路由查询不代表已绑定 socket 的实际发包路径，以 Capture 观测验收。
            Diagnose("物理源地址路由查询", () =>
            {
                var (status, routeIndex) = NativeEgress.ReadCaptureRoute(target, source);
                Console.Error.WriteLine($"[DIAG route] status={status} routeIndex={routeIndex} tunIndex={capture.InterfaceIndex}; 以实际发包和 Capture 观测验收");
            });
        }
        else NativeEgress.AssertCaptureRoute(target, source, capture.InterfaceIndex);
        var before = capture.GetStats();
        int maxUdp = mtu - (target.AddressFamily == AddressFamily.InterNetwork ? 20 : 40) - 8;
        if (mtu < (target.AddressFamily == AddressFamily.InterNetwork ? 576 : 1280) || mtu > ushort.MaxValue)
            throw new IOException("TUN MTU 不在有效范围。");
        await ProbeTcpAsync(target, source, checked(mtu * 64 + 31), token);
        await ProbeUdpAsync(target, source, 19, token, physicalIndex);
        await ProbeUdpAsync(target, source, maxUdp, token, physicalIndex);
        var after = capture.GetStats();
        if (after.NatOutboundPackets <= before.NatOutboundPackets || after.NatReplyPackets <= before.NatReplyPackets ||
            after.RawAcceptedPackets <= before.RawAcceptedPackets || after.RawInjectedPackets <= before.RawInjectedPackets)
            throw new IOException("回显虽已返回，但产品捕获计数未证实预期路径。");
        Console.WriteLine($"PASS {label} TCP NAT（大流与半关闭）/ UDP 捕获回注（小报文与 MTU 边界）");
    }

    private async Task ProbeTcpAsync(IPAddress target, IPAddress source, int length, CancellationToken cancellation,
        TimeSpan idle = default)
    {
        using var scenario = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        scenario.CancelAfter(TimeSpan.FromSeconds(12) + idle);
        CancellationToken token = scenario.Token;
        byte[] payload = Payload(length);
        string clientStage = "bind", echoStage = "accept";
        string clientLocal = null, echoRemote = null;
        bool? connectMatched = null;
        int clientSent = 0, clientRead = 0, echoSent = 0, echoRead = 0;
        long started = Stopwatch.GetTimestamp();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task clientTask = DriveClient(), echoTask = ServeEcho();
        try { await Task.WhenAll(clientTask, echoTask); }
        catch
        {
            Diagnose("TCP 阶段", () =>
            {
                Console.Error.WriteLine($"[DIAG TCP] elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} " +
                    $"source={clientLocal ?? source.ToString()} target={new IPEndPoint(target, TcpPort)} expectedBytes={length}");
                Console.Error.WriteLine($"[DIAG TCP client] stage={clientStage} written={clientSent} read={clientRead} {TaskOutcome(clientTask)}");
                Console.Error.WriteLine($"[DIAG TCP echo] stage={echoStage} peer={echoRemote ?? "-"} " +
                    $"connectMatched={connectMatched?.ToString() ?? "not-read"} written={echoSent} read={echoRead} {TaskOutcome(echoTask)}");
            });
            throw;
        }

        async Task DriveClient()
        {
            using var client = new TcpClient(target.AddressFamily);
            client.Client.Bind(new IPEndPoint(source, 0));
            clientLocal = client.Client.LocalEndPoint.ToString();
            clientStage = "connect";
            await client.ConnectAsync(target, TcpPort, token);
            var bound = (IPEndPoint)client.Client.LocalEndPoint;
            clientLocal = bound.ToString();
            if (!bound.Address.Equals(source) || bound.Port == 0)
                throw new IOException("TCP 客户端实际绑定地址或端口与用例不符。");
            var stream = client.GetStream();
            if (idle > TimeSpan.Zero)
            {
                await connected.Task.WaitAsync(token);
                clientStage = "idle-without-keepalive";
                await Task.Delay(idle, token);
            }
            clientStage = "write-request";
            await stream.WriteAsync(payload, token);
            clientSent = length;
            clientStage = "send-FIN";
            client.Client.Shutdown(SocketShutdown.Send);
            var reply = new byte[length];
            clientStage = "read-reply";
            await ReadCountedAsync(stream, reply, count => clientRead = count, token);
            clientStage = "compare-reply";
            if (!reply.AsSpan().SequenceEqual(payload))
                throw new IOException("TCP 大流回显或反向 FIN 检查失败。");
            clientStage = "wait-reply-FIN";
            if (await stream.ReadAsync(new byte[1], token) != 0)
                throw new IOException("TCP 大流回显或反向 FIN 检查失败。");
            clientStage = "verify-capture";
            if (!capture.TestObservedNatTcp(bound, new IPEndPoint(target, TcpPort)))
                throw new IOException($"Capture 未观察到该 TCP 五元组的 NAT 流：{bound} 到 {new IPEndPoint(target, TcpPort)}。");
            clientStage = "complete";
        }

        async Task ServeEcho()
        {
            using var peer = await tcpEcho.AcceptTcpClientAsync(token);
            var stream = peer.GetStream();
            echoRemote = peer.Client.RemoteEndPoint.ToString();
            echoStage = "read-CONNECT";
            await ConfirmConnectAsync(stream, new IPEndPoint(target, TcpPort).ToString(), token, matched =>
            {
                connectMatched = matched;
                if (matched) echoStage = "write-CONNECT-200";
            });
            connected.TrySetResult();
            var request = new byte[length];
            echoStage = "read-request";
            await ReadCountedAsync(stream, request, count => echoRead = count, token);
            echoStage = "compare-request";
            if (!request.AsSpan().SequenceEqual(payload))
                throw new IOException("回显端未收到完整 TCP 数据或应用的发送半关闭。");
            echoStage = "wait-request-FIN";
            if (await stream.ReadAsync(new byte[1], token) != 0)
                throw new IOException("回显端未收到完整 TCP 数据或应用的发送半关闭。");
            echoStage = "write-reply";
            await stream.WriteAsync(request, token);
            echoSent = length;
            echoStage = "send-FIN";
            peer.Client.Shutdown(SocketShutdown.Send);
            echoStage = "complete";
        }
    }

    private static async Task ReadCountedAsync(Stream stream, byte[] data, Action<int> onRead, CancellationToken token)
    {
        int total = 0;
        while (total < data.Length)
        {
            int count = await stream.ReadAsync(data.AsMemory(total), token);
            if (count == 0) throw new EndOfStreamException();
            total += count;
            onRead(total);
        }
    }

    private static async Task ConfirmConnectAsync(Stream stream, string authority, CancellationToken token,
        Action<bool> onCheck = null)
    {
        string header = await ReadHttpHeaderAsync(stream, token);
        bool matched = header.StartsWith($"CONNECT {authority} HTTP/1.1\r\n", StringComparison.Ordinal);
        onCheck?.Invoke(matched);
        if (!matched)
            throw new IOException($"透明 TCP 出口没有向上游请求预期目标 {authority}。");
        await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), token);
    }

    private static async Task<string> ReadHttpHeaderAsync(Stream stream, CancellationToken token)
    {
        var header = new StringBuilder();
        var one = new byte[1];
        while (header.Length < 4096)
        {
            await stream.ReadExactlyAsync(one, token);
            header.Append((char)one[0]);
            if (header.Length >= 4 && header[^4] == '\r' && header[^3] == '\n' &&
                header[^2] == '\r' && header[^1] == '\n') return header.ToString();
        }
        throw new IOException("测试出口收到的 HTTP 请求头超长。");
    }

    private async Task ProbeUdpAsync(IPAddress target, IPAddress source, int length, CancellationToken cancellation,
        int? physicalIndex)
    {
        using var scenario = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        scenario.CancelAfter(TimeSpan.FromSeconds(8));
        CancellationToken token = scenario.Token;
        byte[] payload = Payload(length);
        await Task.WhenAll(DriveClient(), ServeEcho());

        async Task DriveClient()
        {
            using var client = new UdpClient(target.AddressFamily);
            client.Client.Bind(new IPEndPoint(source, 0));
            if (target.AddressFamily == AddressFamily.InterNetwork) client.DontFragment = true;
            var destination = new IPEndPoint(target, UdpPort);
            client.Connect(destination);
            var bound = (IPEndPoint)client.Client.LocalEndPoint;
            if (!bound.Address.Equals(source) || bound.Port == 0)
                throw new IOException("UDP 客户端实际绑定地址或端口与用例不符。");
            await client.SendAsync(payload.AsMemory(), token);
            UdpReceiveResult reply = await client.ReceiveAsync(token);
            if (!reply.Buffer.AsSpan().SequenceEqual(payload) ||
                !reply.RemoteEndPoint.Equals(destination))
                throw new IOException("UDP 回显内容或回注端点不符。");
            if (!capture.TestObservedUdp(bound, destination, physicalIndex))
                throw new IOException($"Capture 未观察到该 UDP 五元组的预期接口和入口：{bound} 到 {destination}。");
        }

        async Task ServeEcho()
        {
            UdpReceiveResult request = await udpEcho.ReceiveAsync(token);
            if (!request.Buffer.AsSpan().SequenceEqual(payload))
                throw new IOException("回显端没有收到完整 UDP 请求。");
            await udpEcho.SendAsync(request.Buffer.AsMemory(), request.RemoteEndPoint, token);
        }
    }

    private static NetworkInterface CaptureAdapter() => NetworkInterface.GetAllNetworkInterfaces()
        .SingleOrDefault(nic => Guid.TryParse(nic.Id, out Guid id) &&
            (nic.Name.Equals(NativeTunDevice.AdapterAlias(id), StringComparison.OrdinalIgnoreCase) ||
             nic.Name.Equals(NativeTunDevice.TunnelType, StringComparison.OrdinalIgnoreCase)) &&
            SystemProxyLease.IsTunAdapterPresent(id));

    private static void Diagnose(string stage, Action write)
    {
        try { write(); }
        catch (Exception error)
        {
            // 诊断失败也不能替换正在传播的测试异常。
            try { Console.Error.WriteLine($"[DIAG unavailable] {stage}: {error.GetType().Name} 0x{error.HResult:X8}"); }
            catch (Exception) { }
        }
    }

    private static string TaskOutcome(Task task)
    {
        Exception failure = task.Exception?.GetBaseException();
        string error = failure is SocketException socket ? $" socket={socket.SocketErrorCode}/{socket.NativeErrorCode}" :
            failure != null ? $" error={failure.GetType().Name}/0x{failure.HResult:X8}" : "";
        return $"status={task.Status}{error}";
    }

    private static void ReportAdapter(string stage, int index, Guid identity = default) =>
        Diagnose("读取本次 TUN 网卡", () => Console.Error.WriteLine($"[DIAG adapter {stage}] {DescribeAdapter(index, identity)}"));

    private static string DescribeAdapter(int index, Guid identity)
    {
        var adapter = CaptureAdapter();
        if (identity == Guid.Empty && adapter != null) identity = Guid.Parse(adapter.Id);
        string presence = $"expectedGuid={identity:D} expectedIndex={index} " +
            $"routesPresent={NativeEgress.TestHasRoutes(index)} state={NativeEgress.TestDescribeCaptureAdapter(identity)}";
        if (adapter == null) return presence + " adapter=absent";
        var properties = adapter.GetIPProperties();
        var v4 = properties.GetIPv4Properties();
        var v6 = properties.GetIPv6Properties();
        return presence + $" actualGuid={adapter.Id} status={adapter.OperationalStatus} " +
            $"v4Index={v4?.Index} v4Mtu={v4?.Mtu} v6Index={v6?.Index} v6Mtu={v6?.Mtu} " +
            $"addresses=[{string.Join(",", properties.UnicastAddresses.Select(address => $"{address.Address}/{address.PrefixLength}"))}]";
    }

    private static void ReportRegisteredFirewall(int slot, SystemProxyLease.FirewallRuleFingerprint expected,
        Dictionary<string, FirewallObservation> beforeKill) => Diagnose($"读取已登记规则 #{slot}", () =>
    {
        string before = beforeKill.TryGetValue(expected.Name, out var observed)
            ? FirewallFields(expected, observed) : "not-observed";
        string after = FirewallFields(expected, ObserveFirewall(expected.Name));
        Console.Error.WriteLine($"[DIAG firewall registered #{slot}] beforeKillFields={before} afterWatchdogFields={after}");
    });

    private static void ReportProtectedFirewall(string role, FirewallObservation expected) => Diagnose($"读取保护样本 {role}", () =>
    {
        var after = expected == null ? null : ObserveFirewall(expected.Fingerprint.Name);
        string result = expected == null ? "not-prepared" : after == null ? "missing" :
            after == expected ? "unchanged" : "changed";
        string fields = expected == null ? "not-observed" : FirewallFields(expected.Fingerprint, after);
        Console.Error.WriteLine($"[DIAG firewall protected] sample={role} result={result} fields={fields}");
    });

    private static string FirewallFields(SystemProxyLease.FirewallRuleFingerprint expected, FirewallObservation actual) =>
        actual == null ? "absent" : SystemProxyLease.GetFirewallRuleDifferences(
            expected, actual.Fingerprint, actual.RemotePorts, actual.EdgeTraversal).ToString();

    private static void ReportCaptureFailure(NativeTunCapture capture, ProxyEngine engine, int index)
    {
        ReportAdapter("Capture 失败", index);
        if (capture != null)
            DumpCaptureDiagnostics("capture", capture);
        ReportLogs("engine", engine.TryReadLog);
        Diagnose("读取真实路由记录", () =>
        {
            var records = new List<ConnectionRecord>();
            while (records.Count < 256 && engine.TryReadConnection(out ConnectionRecord entry)) records.Add(entry);
            Console.Error.WriteLine($"[DIAG route] records={records.Count}");
            foreach (var entry in records.TakeLast(20)) ReportConnection(entry);
        });
    }

    private static void DumpCaptureDiagnostics(string source, NativeTunCapture capture, bool includeMessages = true)
    {
        Diagnose("读取 Capture 计数", () =>
            Console.Error.WriteLine($"[DIAG {source}] completion={TaskOutcome(capture.Completion)} stats={JsonSerializer.Serialize(capture.GetStats())}"));
        ReportLogs(source, capture.TryReadLog, includeMessages);
    }

    private delegate bool ReadLog(out RuntimeLog entry);

    private static void ReportLogs(string source, ReadLog read, bool includeMessages = true) => Diagnose($"读取 {source} 运行日志", () =>
    {
        var logs = new List<RuntimeLog>();
        while (logs.Count < 200 && read(out RuntimeLog entry)) logs.Add(entry);
        foreach (var entry in logs.TakeLast(25))
            Console.Error.WriteLine($"[DIAG {source}] {entry.time} {entry.level}" +
                (includeMessages ? $": {entry.message}" : ""));
    });

    private static void ReportConnection(ConnectionRecord entry) =>
        Console.Error.WriteLine($"[DIAG route] network={entry.Network} target={entry.Target} rule={entry.MatchedRule} " +
            $"outlet={entry.Outlet} problem={entry.Problem ?? "-"}");

    private sealed record FirewallObservation(SystemProxyLease.FirewallRuleFingerprint Fingerprint,
        string RemotePorts, bool EdgeTraversal);

    private static FirewallObservation ObserveFirewall(string name) =>
        WithFirewallRules(rules => ObserveFirewall(rules, name));

    private static FirewallObservation ObserveFirewall(object rules, string name)
    {
        object entry;
        try { entry = SystemProxyLease.TestFirewallItem(rules, name); }
        catch (Exception error) when (unchecked((uint)error.HResult) is 0x80070002 or 0x80070490) { return null; }
        try
        {
            dynamic rule = entry;
            return new FirewallObservation(
                new SystemProxyLease.FirewallRuleFingerprint((string)rule.Name, (string)rule.ApplicationName,
                    (string)rule.LocalAddresses, (string)rule.RemoteAddresses, (string)rule.LocalPorts,
                    (int)rule.Protocol, (int)rule.Direction, (int)rule.Action, (int)rule.Profiles, (bool)rule.Enabled),
                (string)rule.RemotePorts, (bool)rule.EdgeTraversal);
        }
        finally { ReleaseCom(entry); }
    }

    private static FirewallObservation DisableFirewallForTest(string name) => WithFirewallRules(rules =>
    {
        object entry = SystemProxyLease.TestFirewallItem(rules, name);
        try { ((dynamic)entry).Enabled = false; }
        finally { ReleaseCom(entry); }
        var modified = ObserveFirewall(rules, name);
        return modified?.Fingerprint.Enabled == false
            ? modified : throw new IOException("防火墙未确认测试规则已修改。");
    });

    private static FirewallObservation AddUnrelatedFirewallForTest() => WithFirewallRules(rules =>
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        string name = $"RoutingStudio.TUN.{Guid.NewGuid():N}";
        dynamic rule = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FWRule", throwOnError: true));
        try
        {
            // 同前缀但不登记，且禁用的回环规则，不开放新的入站路径。
            rule.Name = name;
            rule.ApplicationName = Environment.ProcessPath;
            rule.Protocol = (int)ProtocolType.Tcp;
            rule.LocalAddresses = "127.0.0.1";
            rule.RemoteAddresses = "127.0.0.1";
            rule.LocalPorts = "1";
            rule.Direction = 1;
            rule.Action = 1;
            rule.Profiles = int.MaxValue;
            rule.Enabled = false;
            SystemProxyLease.TestFirewallAdd(rules, (object)rule);
        }
        finally { ReleaseCom((object)rule); }
        var unrelated = ObserveFirewall(rules, name);
        return unrelated?.Fingerprint.Enabled == false
            ? unrelated : throw new IOException("未观察到新建的无关防火墙测试规则。");
    });

    private static void RemoveFirewallFixture(FirewallObservation fixture)
    {
        if (fixture == null) return;
        WithFirewallRules(rules =>
        {
            string name = fixture.Fingerprint.Name;
            if (ObserveFirewall(rules, name) != fixture) return false;
            SystemProxyLease.TestFirewallRemove(rules, name);
            if (ObserveFirewall(rules, name) != null) throw new IOException("本次测试规则未被清理。");
            return true;
        });
    }

    private static int ProductFirewallRules() => WithFirewallRules(SystemProxyLease.TestProductFirewallCount);

    private static T WithFirewallRules<T>(Func<object, T> run)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true));
        object rules = null;
        try
        {
            rules = policy.Rules;
            return run(rules);
        }
        finally
        {
            if (rules != null) ReleaseCom(rules);
            ReleaseCom((object)policy);
        }
    }

    private static void ReleaseCom(object item)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        Marshal.FinalReleaseComObject(item);
    }

    private static bool IsTestDestination(IPAddress address) => address.Equals(Target4) || address.Equals(Target6);
    private static byte[] Payload(int size) => Enumerable.Range(0, size).Select(i => (byte)(i % 251)).ToArray();
}
'@

$entryArguments = @($driver.FullName, '--windivert-probe', $divert.FullName, $divertLock.dll.sha256,
    $divertLock.driver.sha256, '--allow-network-changes',
    (Join-Path $PSScriptRoot 'Test-WindowsSshCaptureFixture.ps1'), (Get-Process -Id $PID).Path)
& (Join-Path $PSScriptRoot 'Invoke-NativeTestProject.ps1') -Suite WindowsCapture -EntrySource $entrySource -EntryArguments $entryArguments
