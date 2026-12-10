using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace RoutingStudio;

internal sealed partial class SystemProxyLease : IDisposable
{
    const string RecoveryFile = "system-proxy-lease.bin";
    const string FirewallRulePrefix = "RoutingStudio.TUN.";
    const int RecoveryVersion = 1;
    const int MaxRecoveryBytes = 256 * 1024;
    const uint Direct = 1, Manual = 2, AutoConfig = 4, AutoDetect = 8;
    const uint ManualFlags = Direct | Manual, AutoFlags = AutoConfig | AutoDetect;
    const uint FlagsOption = 1, ServerOption = 2, BypassOption = 3, PacOption = 4, FlagsUiOption = 10;
    const uint PerConnectionOption = 75, SettingsChangedOption = 39, RefreshOption = 37;
    const uint ProcessQueryLimitedAndSynchronize = 0x00101000;
    const uint DpapiNoUi = 1, ReplaceWriteThrough = 9;
    const int InvalidParameter = 87, InvalidInternetOption = 12009;
    const int NoSuchDeviceInstance = unchecked((int)0xE000020B);
    const uint RemoveDeviceFunction = 5;
    const int WintunInterfaceType = 53; // Wintun 0.14.1 INF 的 IF_TYPE_PROP_VIRTUAL。
    static readonly Guid NetworkDeviceClass = new("4d36e972-e325-11ce-bfc1-08002be10318");
    static readonly TimeSpan WatchdogStartTimeout = TimeSpan.FromSeconds(8);
    static readonly TimeSpan MutexTimeout = TimeSpan.FromSeconds(15);
    static readonly TimeSpan CrashResourceRecheckDelay = TimeSpan.FromSeconds(1);
    static readonly TimeSpan DeviceRemovalTimeout = TimeSpan.FromSeconds(3);

    readonly string journalPath;
    readonly string mutexName;
    readonly Guid id;
    readonly Process watchdog;
    EventWaitHandle stop;
    readonly bool preparationFailed;
    bool releasing, journalCleared, proxyWriteStarted;
    volatile bool tunHandlesClosed;

    internal sealed record FirewallRuleFingerprint(string Name, string ApplicationName, string LocalAddresses,
        string RemoteAddresses, string LocalPorts, int Protocol, int Direction, int Action, int Profiles, bool Enabled)
    {
        public override string ToString() => nameof(FirewallRuleFingerprint);
    }

    [Flags]
    internal enum FirewallRuleField
    {
        None = 0, Name = 1, ApplicationName = 2, LocalAddresses = 4, RemoteAddresses = 8,
        LocalPorts = 16, Protocol = 32, Direction = 64, Action = 128, Profiles = 256,
        Enabled = 512, RemotePorts = 1024, EdgeTraversal = 2048
    }

    sealed record Settings(uint Flags, string Server, string Bypass, string Pac)
    {
        public override string ToString() => nameof(Settings);
    }

    sealed record TunAdapterFingerprint(Guid InterfaceGuid, string DeviceInstanceId, ulong Luid);

    sealed record Journal(int Version, Guid Id, int OwnerPid, long OwnerStart, int Port, Settings Before,
        FirewallRuleFingerprint[] FirewallRules = null, TunAdapterFingerprint TunAdapter = null)
    {
        // Before 为 null 时只守护已登记的资源，还未授权写入 WinINet。
        public override string ToString() => nameof(Journal);
    }

    SystemProxyLease(string journalPath, string mutexName, Guid id, EventWaitHandle stop, Process watchdog,
        bool preparationFailed = false)
    {
        this.journalPath = journalPath;
        this.mutexName = mutexName;
        this.id = id;
        this.stop = stop;
        this.watchdog = watchdog;
        this.preparationFailed = preparationFailed;
    }

    internal sealed class PreparationRecoveryException(SystemProxyLease lease, Exception startupFailure, Exception cleanupFailure)
        : IOException("网络租约登记失败且尚未确认清理。", cleanupFailure)
    {
        internal SystemProxyLease Lease { get; } = lease;
        internal Exception StartupFailure { get; } = startupFailure;
    }

    internal static SystemProxyLease Acquire(int loopbackPort, string recoveryDirectory, Func<Guid, Process> startWatchdog,
        CancellationToken cancellation = default, Func<bool> captureAlive = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("系统代理租约仅支持 Windows。");
        if (loopbackPort is < 1 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(loopbackPort));
        ArgumentNullException.ThrowIfNull(startWatchdog);
        CheckCommit(cancellation, captureAlive);
        RecoverPrevious(recoveryDirectory, cancellation);
        var lease = Prepare(recoveryDirectory, startWatchdog, cancellation);
        try
        {
            lease.Apply(loopbackPort, cancellation, captureAlive);
            return lease;
        }
        catch (Exception failure)
        {
            try { lease.Dispose(); }
            catch (Exception cleanup)
            {
                throw new AggregateException("系统代理租约申请和恢复均失败。", failure, cleanup);
            }
            throw;
        }
    }

    // 只发布加密的待登记记录，等同用户的独立监护进程就绪；不读写 WinINet。
    internal static SystemProxyLease Prepare(string recoveryDirectory, Func<Guid, Process> startWatchdog,
        CancellationToken cancellation = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("网络资源守护仅支持 Windows。");
        ArgumentNullException.ThrowIfNull(startWatchdog);
        cancellation.ThrowIfCancellationRequested();
        string path = JournalPath(recoveryDirectory);
        string mutex = UserMutexName();
        return UnderMutex(mutex, () =>
        {
            AtRecoveryStage(NetworkRecoveryStage.LeaseJournal, () => EnsureRecoveryDirectory(path, create: true));
            var existing = AtRecoveryStage(NetworkRecoveryStage.LeaseJournal, () => ReadJournal(path));
            if (existing != null)
                throw new NetworkRecoveryException(NetworkRecoveryStage.LeaseJournal, "record_exists");
            int pid = Environment.ProcessId;
            using var process = OpenProcess(ProcessQueryLimitedAndSynchronize, false, (uint)pid);
            if (process.IsInvalid) throw LastError("打开系统代理租约所属进程");
            var pending = new Journal(RecoveryVersion, Guid.NewGuid(), pid, ReadStartTime(process), 0, null, []);
            using var ready = CreateSignal(pending.Id, "ready");
            var stop = CreateSignal(pending.Id, "stop");
            Process watchdog = null;
            bool prepared = false;
            try
            {
                WriteJournal(path, pending);
                watchdog = startWatchdog(pending.Id) ??
                    throw new InvalidOperationException("没有获取到网络资源监护进程。");
                int signal = WaitHandle.WaitAny([ready, cancellation.WaitHandle], WatchdogStartTimeout);
                cancellation.ThrowIfCancellationRequested();
                if (signal != 0 || watchdog.HasExited)
                    throw new IOException("网络资源监护进程未就绪。");
                var lease = new SystemProxyLease(path, mutex, pending.Id, stop, watchdog);
                prepared = true;
                return lease;
            }
            catch (Exception failure)
            {
                try { if (ReadJournal(path)?.Id == pending.Id) WriteJournal(path, null); }
                catch (Exception cleanup)
                {
                    // 仍须用原 ID 恢复；活着的 owner 不允许走上次租约恢复入口。
                    prepared = true;
                    throw new PreparationRecoveryException(
                        new SystemProxyLease(path, mutex, pending.Id, stop, watchdog, preparationFailed: true), failure, cleanup);
                }
                throw;
            }
            finally
            {
                if (!prepared)
                {
                    try { stop.Set(); }
                    finally
                    {
                        stop.Dispose();
                        watchdog?.Dispose();
                    }
                }
            }
        }, cancellation);
    }

    // 必须在 Rules.Add 前成功返回，确保提交后立即退出也能恢复。
    internal void RecordFirewall(FirewallRuleFingerprint rule)
    {
        if (!ValidFirewallRule(rule)) throw new ArgumentException("无效的本次 TUN 防火墙规则指纹。", nameof(rule));
        UnderMutex(mutexName, () =>
        {
            var journal = ReadOwnedJournal();
            var rules = journal.FirewallRules ?? [];
            var existing = rules.SingleOrDefault(item => SameFirewallName(item.Name, rule.Name));
            if (existing == rule) return true;
            if (existing != null) throw new InvalidOperationException("同名防火墙规则已登记不同的指纹。");
            WriteJournal(journalPath, journal with { FirewallRules = [.. rules, rule] });
            return true;
        });
    }

    // Wintun 0.14.1 在支持的 Windows 上以 RequestedGUID 作为 SwDevice 实例 ID。
    internal void RecordTunAdapterIntent(Guid requestedGuid)
    {
        if (requestedGuid == Guid.Empty) throw new ArgumentException("TUN 网卡 GUID 不能为空。", nameof(requestedGuid));
        UnderMutex(mutexName, () =>
        {
            var journal = ReadOwnedJournal();
            if (journal.TunAdapter != null) throw new InvalidOperationException("本次启动已登记 TUN 网卡。");
            var intent = new TunAdapterFingerprint(requestedGuid, WintunInstanceId(requestedGuid), 0);
            using var devices = OpenDeviceSet();
            if (TryOpenDevice(devices, intent, out _) || NativeEgress.MapInterfaceGuidToLuid(requestedGuid) != null)
                throw new IOException("TUN 网卡 GUID 或设备实例已存在，不能登记为本次创建。");
            WriteJournal(journalPath, journal with { TunAdapter = intent });
            return true;
        });
    }

    internal void RecordTunAdapter(Guid interfaceGuid, ulong luid)
    {
        if (luid == 0) throw new ArgumentException("TUN 网卡 LUID 不能为空。", nameof(luid));
        UnderMutex(mutexName, () =>
        {
            var journal = ReadOwnedJournal();
            if (journal.TunAdapter is not { } intent || intent.InterfaceGuid != interfaceGuid ||
                (intent.Luid != 0 && intent.Luid != luid))
                throw new IOException("TUN 网卡与启动前登记的身份不一致。");
            var created = intent with { Luid = luid };
            using var devices = OpenDeviceSet();
            if (!TryOpenDevice(devices, created, out var device) || NativeEgress.MapInterfaceGuidToLuid(interfaceGuid) != luid)
                throw new IOException("无法核对已创建的 TUN 网卡身份。");
            VerifyTunAdapter(devices, ref device, created, luid);
            WriteJournal(journalPath, journal with { TunAdapter = created });
            return true;
        });
    }

    internal void MarkTunHandlesClosed() => tunHandlesClosed = true;

    // 正常停止先还原代理，但把防火墙/网卡记录留给监护，直到捕获确实停止。
    internal void RestoreProxy()
    {
        if (Volatile.Read(ref stop) == null) return;
        WithRecoveryMutex(mutexName, () =>
        {
            if (journalCleared) return;
            var journal = ReadCurrentForRelease();
            if (journal?.Before != null)
            {
                if (proxyWriteStarted) AtRecoveryStage(NetworkRecoveryStage.SystemProxy, () => RecoverProxy(journal));
                WriteJournal(journalPath, journal with { Before = null });
            }
        });
    }

    // 透明接入健康、回环监听可用之后才接管 WinINet。
    internal void Apply(int loopbackPort, CancellationToken cancellation = default, Func<bool> captureAlive = null)
    {
        if (loopbackPort is < 1 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(loopbackPort));
        CheckCommit(cancellation, captureAlive);
        UnderMutex(mutexName, () =>
        {
            var journal = ReadOwnedJournal();
            if (journal.Before != null) throw new InvalidOperationException("系统代理接管已提交。");
            EnsurePerUserSettings();
            var before = ReadSettings();
            var applied = ForLease(before, loopbackPort);
            CheckCommit(cancellation, captureAlive);
            WriteJournal(journalPath, journal with { Port = loopbackPort, Before = before });
            Settings current;
            try
            {
                current = ReadSettings();
                if (!SameSettings(current, before))
                    throw new IOException("系统代理设置在申请租约期间发生了变化。");
                CheckCommit(cancellation, captureAlive);
                EnsureWatchdog();
            }
            catch (Exception failure)
            {
                // 尚未调用 WinINet 写入：退回仅守护防火墙的记录。
                try { WriteJournal(journalPath, journal); }
                catch (Exception cleanup)
                {
                    throw new AggregateException("未提交系统代理，且未能退回待登记记录。", failure, cleanup);
                }
                throw;
            }

            proxyWriteStarted = true;
            if (WriteSettings(current, applied)) NotifySettingsChanged();
            if (!SameSettings(ReadSettings(), applied))
                throw new IOException("Windows 未确认系统代理租约设置。");
            CheckCommit(cancellation, captureAlive);
            EnsureWatchdog();
            return true;
        }, cancellation);
    }

    Journal ReadOwnedJournal()
    {
        EnsureWatchdog();
        if (releasing) throw new InvalidOperationException("网络资源租约正在释放。");
        var journal = ReadJournal(journalPath);
        if (journal?.Id != id) throw new IOException("网络资源守护记录已变化。");
        return journal;
    }

    void EnsureWatchdog()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref stop) == null, this);
        if (watchdog.HasExited) throw new IOException("网络资源监护进程已退出。");
    }

    static void CheckCommit(CancellationToken cancellation, Func<bool> captureAlive)
    {
        cancellation.ThrowIfCancellationRequested();
        if (captureAlive?.Invoke() == false)
            throw new IOException("系统流量接入已中断，不能提交代理租约。");
    }

    internal static void RecoverPrevious(string recoveryDirectory, CancellationToken cancellation = default)
    {
        if (!OperatingSystem.IsWindows()) return;
        string path = JournalPath(recoveryDirectory);
        WithRecoveryMutex(UserMutexName(), () =>
        {
            if (EnsureRecoveryDirectory(path, create: false)) RecoverPreviousRecord(path);
        }, cancellation);
    }

    static void RecoverPreviousRecord(string path)
    {
        var previous = ReadJournal(path);
        if (previous == null) return;
        AtRecoveryStage(NetworkRecoveryStage.LeaseOwner, () =>
        {
            using var owner = OpenOwner(previous);
            if (owner != null && !owner.WaitOne(0))
                throw new NetworkRecoveryException(NetworkRecoveryStage.LeaseOwner, "owner_active");
        });
        Recover(path, previous, ownerExited: true);
    }

    public void Dispose()
    {
        if (Volatile.Read(ref stop) == null) return;
        WithRecoveryMutex(mutexName, () =>
        {
            var signal = stop;
            if (signal == null) return;
            releasing = true;
            if (!journalCleared)
            {
                var current = ReadCurrentForRelease();
                if (current != null)
                    Recover(journalPath, current, ownerExited: false, proxyWriteStarted, tunHandlesClosed);
                journalCleared = true;
            }

            // 只有在资源和记录均已核验后才通知监护。失败时保留两个句柄供同一租约重试。
            AtRecoveryStage(NetworkRecoveryStage.Watchdog, () =>
            {
                if (!signal.Set()) throw new NetworkRecoveryException(NetworkRecoveryStage.Watchdog, "stop_signal_failed");
            });
            Volatile.Write(ref stop, null);
            signal.Dispose();
            watchdog?.Dispose();
        });
    }

    Journal ReadCurrentForRelease()
    {
        var journal = ReadJournal(journalPath);
        if (journal?.Id == id || (journal == null && preparationFailed)) return journal;
        throw new NetworkRecoveryException(NetworkRecoveryStage.LeaseJournal,
            journal == null ? "record_missing" : "record_changed");
    }

    // 子命令只接收目录和随机 ID。退出码 1 表示恢复失败，保留加密记录供下次处理。
    internal static int RunWatchdog(string recoveryDirectory, Guid leaseId)
    {
        if (!OperatingSystem.IsWindows() || leaseId == Guid.Empty) return 1;
        try
        {
            string path = JournalPath(recoveryDirectory);
            string mutex = UserMutexName();
            if (!EnsureRecoveryDirectory(path, create: false)) return 0;
            var journal = ReadJournal(path);
            if (journal?.Id != leaseId) return 0;
            using var owner = OpenOwner(journal);
            if (owner != null && !owner.WaitOne(0))
            {
                if (EventWaitHandle.TryOpenExisting(SignalName(leaseId, "stop"), out var stop))
                {
                    // 活着的 owner 发出正常停止信号时，资源和记录已经清理。
                    using (stop)
                    {
                        if (EventWaitHandle.TryOpenExisting(SignalName(leaseId, "ready"), out var ready))
                            using (ready) ready.Set();
                        if (WaitHandle.WaitAny([owner, stop]) == 1) return 0;
                    }
                }
                else owner.WaitOne();
            }
            WithRecoveryMutex(mutex, () =>
            {
                var current = ReadJournal(path);
                if (current?.Id == leaseId) Recover(path, current, ownerExited: true);
            });
            return 0;
        }
        catch (Exception)
        {
            // 子命令边界只返回状态码，不能把系统代理、PAC 或异常内容写到 IPC/控制台。
            return 1;
        }
    }

    static void WithRecoveryMutex(string mutexName, Action action, CancellationToken cancellation = default) =>
        AtRecoveryStage(NetworkRecoveryStage.LeaseJournal,
            () => UnderMutex(mutexName, () => { action(); return true; }, cancellation));

    static void AtRecoveryStage(NetworkRecoveryStage stage, Action action) =>
        AtRecoveryStage(stage, () => { action(); return true; });

    static T AtRecoveryStage<T>(NetworkRecoveryStage stage, Func<T> action)
    {
        try { return action(); }
        catch (Exception error) when (error is not (NetworkRecoveryException or OperationCanceledException))
        {
            throw new NetworkRecoveryException(new NetworkRecoveryReport(
                [NetworkRecoveryDiagnostic.FromException(stage, error)], []));
        }
    }

    static bool TryRecover(List<NetworkRecoveryDiagnostic> pending, NetworkRecoveryStage stage, Action action)
    {
        try
        {
            AtRecoveryStage(stage, action);
            return true;
        }
        catch (NetworkRecoveryException error)
        {
            pending.AddRange(error.Report.Pending);
            return false;
        }
    }

    static void Recover(string path, Journal journal, bool ownerExited, bool restoreProxy = true, bool tunClosed = false)
    {
        var pending = new List<NetworkRecoveryDiagnostic>();
        var remaining = journal;
        if (journal.Before != null && (!restoreProxy ||
            TryRecover(pending, NetworkRecoveryStage.SystemProxy, () => RecoverProxy(journal))))
            remaining = remaining with { Before = null };
        if (journal.FirewallRules is { Length: > 0 } firewall)
        {
            var failed = new List<FirewallRuleFingerprint>();
            for (int index = firewall.Length - 1; index >= 0; index--)
            {
                var rule = firewall[index];
                if (!TryRecover(pending, NetworkRecoveryStage.Firewall, () =>
                    {
                        if (ownerExited && index == firewall.Length - 1)
                        {
                            // 父进程可能在防火墙服务提交最后一次 Rules.Add 时退出。
                            try { RecoverFirewallRule(rule); }
                            finally { Thread.Sleep(CrashResourceRecheckDelay); }
                        }
                        RecoverFirewallRule(rule);
                    }))
                    failed.Add(rule);
            }
            if (failed.Count != firewall.Length)
            {
                failed.Reverse();
                remaining = remaining with { FirewallRules = [.. failed] };
            }
        }
        if (journal.TunAdapter is { } adapter &&
            TryRecover(pending, NetworkRecoveryStage.TunAdapter, () => RecoverTunAdapter(adapter, ownerExited, tunClosed)))
            remaining = remaining with { TunAdapter = null };

        // 分阶段保留失败项；重试时不要再碰已经交还给用户的资源。
        if (pending.Count == 0 || remaining != journal)
            TryRecover(pending, NetworkRecoveryStage.LeaseJournal,
                () => WriteJournal(path, pending.Count == 0 ? null : remaining));
        if (pending.Count != 0) throw new NetworkRecoveryException(new NetworkRecoveryReport(pending, []));
    }

    static string WintunInstanceId(Guid id) => @"SWD\WINTUN\" + id.ToString("B").ToUpperInvariant();

    static void RecoverTunAdapter(TunAdapterFingerprint expected, bool ownerExited, bool tunClosed)
    {
        if (!ownerExited && !tunClosed)
            throw new NetworkRecoveryException(NetworkRecoveryStage.TunAdapter, "handles_not_closed");

        ulong? active = NativeEgress.FindPresentInterfaceLuid(expected.InterfaceGuid, expected.Luid);
        using var devices = OpenDeviceSet();
        bool found = TryOpenDevice(devices, expected, out var device);
        if (!found && active == null && ownerExited && expected.Luid == 0)
        {
            // WintunCreateAdapter 可能已提交 SwDevice 创建请求，父进程在取得 LUID 前退出。
            Thread.Sleep(CrashResourceRecheckDelay);
            active = NativeEgress.FindPresentInterfaceLuid(expected.InterfaceGuid, expected.Luid);
            found = TryOpenDevice(devices, expected, out device);
        }
        if (!found)
        {
            if (active != null) ConfirmTunAdapterRemoved(expected);
            return;
        }

        // 只对重新核验过的精确 devnode 发 DIF_REMOVE，不卸载驱动包、不遍历或清理其他设备。
        try
        {
            VerifyTunAdapter(devices, ref device, expected, active);
            var remove = new RemoveDeviceParameters {
                HeaderSize = 2 * sizeof(uint), Function = RemoveDeviceFunction, Scope = 1
            };
            if (!SetupDiSetClassInstallParamsW(devices, ref device, in remove, (uint)Marshal.SizeOf<RemoveDeviceParameters>()) ||
                !SetupDiCallClassInstaller(RemoveDeviceFunction, devices, ref device))
                throw LastError("移除本次 Wintun 设备");
        }
        catch (Win32Exception error) when (DeviceInstanceMissing(error.NativeErrorCode))
        {
            // WintunCloseAdapter 后 PnP 仍可能正在移除设备，由下面的查询确认结果。
        }
        finally { devices.Dispose(); }
        ConfirmTunAdapterRemoved(expected);
    }

    internal static void RecoverClosedTunAdapter(Guid requestedGuid, ulong luid) =>
        AtRecoveryStage(NetworkRecoveryStage.TunAdapter, () => RecoverTunAdapter(
            new TunAdapterFingerprint(requestedGuid, WintunInstanceId(requestedGuid), luid),
            ownerExited: false, tunClosed: true));

    internal static bool IsTunAdapterPresent(Guid id) =>
        IsTunAdapterPresent(new TunAdapterFingerprint(id, WintunInstanceId(id), 0));

    static bool IsTunAdapterPresent(TunAdapterFingerprint expected)
    {
        if (NativeEgress.FindPresentInterfaceLuid(expected.InterfaceGuid, expected.Luid) != null) return true;
        using var check = OpenDeviceSet();
        return TryOpenDevice(check, expected, out _);
    }

    static void ConfirmTunAdapterRemoved(TunAdapterFingerprint expected)
    {
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (!IsTunAdapterPresent(expected)) return;
            if (Stopwatch.GetElapsedTime(started) >= DeviceRemovalTimeout)
                throw new NetworkRecoveryException(NetworkRecoveryStage.TunAdapter, "removal_unconfirmed");
            Thread.Sleep(100);
        }
    }

    static bool DeviceInstanceMissing(int error) => error is NoSuchDeviceInstance or 1168 or 2;

    static SafeDeviceSet OpenDeviceSet()
    {
        var devices = SetupDiCreateDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
        if (!devices.IsInvalid) return devices;
        int error = Marshal.GetLastWin32Error();
        devices.Dispose();
        throw SystemError("打开 TUN 设备信息集", error);
    }

    static bool TryOpenDevice(SafeDeviceSet devices, TunAdapterFingerprint expected, out DeviceInfo device)
    {
        device = new DeviceInfo { Size = (uint)Marshal.SizeOf<DeviceInfo>() };
        if (SetupDiOpenDeviceInfoW(devices, expected.DeviceInstanceId, IntPtr.Zero, 0, ref device)) return true;
        int error = Marshal.GetLastWin32Error();
        if (DeviceInstanceMissing(error)) return false;
        throw SystemError("查询本次 Wintun 设备实例", error);
    }

    static void VerifyTunAdapter(SafeDeviceSet devices, ref DeviceInfo device, TunAdapterFingerprint expected, ulong? active)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Wintun 设备核验仅支持 Windows。");
        var hardwareIds = new byte[1024];
        if (device.ClassGuid != NetworkDeviceClass)
            throw new NetworkRecoveryException(NetworkRecoveryStage.TunAdapter, "identity_mismatch");
        if (!SetupDiGetDeviceRegistryPropertyW(devices, ref device, 1 /* SPDRP_HARDWAREID */,
            out uint registryType, hardwareIds, (uint)hardwareIds.Length, out uint size))
            throw LastError("核对本次 Wintun 硬件 ID");
        if (registryType != 7 /* REG_MULTI_SZ */ || size > hardwareIds.Length || (size & 1) != 0 ||
            !Encoding.Unicode.GetString(hardwareIds, 0, (int)size).Split('\0')
                .Any(value => string.Equals(value, "Wintun", StringComparison.OrdinalIgnoreCase)))
            throw new NetworkRecoveryException(NetworkRecoveryStage.TunAdapter, "identity_mismatch");
        using var key = SetupDiOpenDevRegKey(devices, ref device, 1 /* DICS_FLAG_GLOBAL */, 0, 2 /* DIREG_DRV */, 1 /* KEY_QUERY_VALUE */);
        if (key.IsInvalid) throw LastError("读取本次 Wintun 设备身份");
        using var settings = RegistryKey.FromHandle(key);
        if (settings.GetValue("NetCfgInstanceId") is not string id || !Guid.TryParse(id, out Guid actual) ||
            settings.GetValue("NetLuidIndex") is not int index || settings.GetValue("*IfType") is not int type ||
            !MatchesTunIdentity(expected, actual, index, type, active))
            throw new NetworkRecoveryException(NetworkRecoveryStage.TunAdapter, "identity_mismatch");
    }

    static bool MatchesTunIdentity(TunAdapterFingerprint expected, Guid actual, int index, int type, ulong? active)
    {
        if (actual != expected.InterfaceGuid || index is <= 0 or > 0xFFFFFF || type != WintunInterfaceType)
            return false;
        ulong luid = ((ulong)(uint)type << 48) | ((ulong)(uint)index << 24);
        return (expected.Luid == 0 || expected.Luid == luid) && (active == null || active == luid);
    }

    static void RecoverProxy(Journal journal)
    {
        EnsurePerUserSettings();
        var current = ReadSettings();
        var restored = PlanRestore(journal.Before, ForLease(journal.Before, journal.Port), current);
        bool wrote = WriteSettings(current, restored, recovering: true);
        NotifySettingsChanged();
        if (wrote && !RestoredOwnedFields(current, restored, ReadSettings()))
            throw new NetworkRecoveryException(NetworkRecoveryStage.SystemProxy, "restore_unconfirmed");
    }

    static bool ValidFirewallRule(FirewallRuleFingerprint rule) => rule?.Name != null &&
        rule.Name.StartsWith(FirewallRulePrefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(rule.Name[FirewallRulePrefix.Length..], "N", out Guid nameId) && nameId != Guid.Empty &&
        !string.IsNullOrEmpty(rule.ApplicationName) && Path.IsPathFullyQualified(rule.ApplicationName) &&
        IPAddress.TryParse(rule.LocalAddresses, out var local) &&
        IPAddress.TryParse(rule.RemoteAddresses, out var remote) && local.AddressFamily == remote.AddressFamily &&
        ushort.TryParse(rule.LocalPorts, NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) && port > 0 &&
        rule.Protocol is 6 or 17 && rule.Direction == 1 && rule.Action == 1 &&
        rule.Profiles is > 0 && (rule.Profiles == int.MaxValue || (rule.Profiles & ~7) == 0) && rule.Enabled;

    static bool SameFirewallName(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    // 归属判断和测试诊断共用同一比较器；结果只有字段名，不包含规则内容。
    internal static FirewallRuleField GetFirewallRuleDifferences(FirewallRuleFingerprint expected,
        FirewallRuleFingerprint actual, string remotePorts, bool edgeTraversal)
    {
        var fields = FirewallRuleField.None;
        if (!SameFirewallName(expected.Name, actual.Name)) fields |= FirewallRuleField.Name;
        if (!string.Equals(expected.ApplicationName, actual.ApplicationName, StringComparison.OrdinalIgnoreCase))
            fields |= FirewallRuleField.ApplicationName;
        if (!SameFirewallAddress(expected.LocalAddresses, actual.LocalAddresses)) fields |= FirewallRuleField.LocalAddresses;
        if (!SameFirewallAddress(expected.RemoteAddresses, actual.RemoteAddresses)) fields |= FirewallRuleField.RemoteAddresses;
        if (!string.Equals(expected.LocalPorts, actual.LocalPorts, StringComparison.Ordinal)) fields |= FirewallRuleField.LocalPorts;
        if (expected.Protocol != actual.Protocol) fields |= FirewallRuleField.Protocol;
        if (expected.Direction != actual.Direction) fields |= FirewallRuleField.Direction;
        if (expected.Action != actual.Action) fields |= FirewallRuleField.Action;
        if (expected.Profiles != actual.Profiles &&
            !(expected.Profiles is 7 or int.MaxValue && actual.Profiles is 7 or int.MaxValue))
            fields |= FirewallRuleField.Profiles;
        if (expected.Enabled != actual.Enabled) fields |= FirewallRuleField.Enabled;
        if (!string.IsNullOrEmpty(remotePorts) && remotePorts != "*") fields |= FirewallRuleField.RemotePorts;
        if (edgeTraversal) fields |= FirewallRuleField.EdgeTraversal;
        return fields;
    }

    static bool MatchesFirewallRule(FirewallRuleFingerprint expected, FirewallRuleFingerprint actual,
        string remotePorts, bool edgeTraversal) =>
        GetFirewallRuleDifferences(expected, actual, remotePorts, edgeTraversal) == FirewallRuleField.None;

    static bool SameFirewallAddress(string expected, string actual)
    {
        var value = actual.AsSpan().Trim();
        if (value.IsEmpty || value.Contains(',') || !IPAddress.TryParse(expected, out var address)) return false;
        int suffix = value.IndexOfAny('/', '-');
        var host = suffix < 0 ? value : value[..suffix].Trim();
        if (!IPAddress.TryParse(host, out var observed) || !address.Equals(observed)) return false;
        if (suffix < 0) return true;
        var end = value[(suffix + 1)..].Trim();
        // 只接受同一单地址的完整前缀、全一掩码或首尾相同的范围；列表和较宽范围均不归本次所有。
        if (value[suffix] == '-') return IPAddress.TryParse(end, out var last) && address.Equals(last);
        bool ipv4 = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;
        if (end.SequenceEqual(ipv4 ? "32" : "128")) return true;
        return IPAddress.TryParse(end, out var mask) && mask.AddressFamily == address.AddressFamily &&
            (ipv4 || mask.ScopeId == 0) && mask.GetAddressBytes().All(part => part == byte.MaxValue);
    }

    static void RecoverFirewallRule(FirewallRuleFingerprint expected)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("防火墙恢复仅支持 Windows。");
        dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: true));
        FirewallRules rules = null;
        try
        {
            rules = (FirewallRules)(object)policy.Rules;
            if (!HasOwnedFirewallRule(rules, expected)) return;
            try { rules.Remove(expected.Name); }
            catch (Exception error) when (IsFirewallRuleMissing(error)) { }
            if (HasOwnedFirewallRule(rules, expected))
                throw new NetworkRecoveryException(NetworkRecoveryStage.Firewall, "removal_unconfirmed");
        }
        finally
        {
            if (rules != null) Marshal.FinalReleaseComObject(rules);
            Marshal.FinalReleaseComObject((object)policy);
        }
    }

    // COM interop 会把 ERROR_FILE_NOT_FOUND 映射为 FileNotFoundException。
    internal static bool IsFirewallRuleMissing(Exception error) =>
        (uint)error.HResult is 0x80070002 or 0x80070490;

    [SupportedOSPlatform("windows")]
    static bool HasOwnedFirewallRule(FirewallRules rules, FirewallRuleFingerprint expected)
    {
        var iterator = (IEnumVARIANT)rules.NewEnum;
        var values = new object[1];
        int matches = 0;
        bool owned = false;
        try
        {
            while (true)
            {
                int status = iterator.Next(1, values, IntPtr.Zero);
                if (status == 1)
                {
                    if (owned && matches > 1)
                        throw new NetworkRecoveryException(NetworkRecoveryStage.Firewall, "ownership_ambiguous");
                    return owned;
                }
                if (status != 0) throw SystemError("枚举防火墙规则", status);
                object item = values[0];
                try
                {
                    dynamic rule = item;
                    string name = rule.Name;
                    if (!SameFirewallName(name, expected.Name)) continue;
                    // Remove 只接受名称；仅在同名规则中仍有原指纹时，重名才会阻止恢复。
                    matches++;
                    if (owned) continue;
                    int protocol = rule.Protocol;
                    if (protocol != expected.Protocol) continue; // 其他协议的端口属性可能不可读。
                    owned = MatchesFirewallRule(expected, new FirewallRuleFingerprint(name, (string)rule.ApplicationName,
                        (string)rule.LocalAddresses, (string)rule.RemoteAddresses, (string)rule.LocalPorts,
                        protocol, (int)rule.Direction, (int)rule.Action, (int)rule.Profiles, (bool)rule.Enabled),
                        (string)rule.RemotePorts, (bool)rule.EdgeTraversal);
                }
                finally { Marshal.FinalReleaseComObject(item); }
            }
        }
        finally { Marshal.FinalReleaseComObject(iterator); }
    }

    // 使用 Windows SDK netfw.h 的 INetFwRules 方法顺序，直接取得其 IEnumVARIANT。
    [ComImport, Guid("9C4C6277-5027-441E-AFAE-CA1F542DA009")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface FirewallRules
    {
        int Count { get; }
        void Add([MarshalAs(UnmanagedType.Interface)] object rule);
        void Remove([MarshalAs(UnmanagedType.BStr)] string name);
        [return: MarshalAs(UnmanagedType.Interface)]
        object Item([MarshalAs(UnmanagedType.BStr)] string name);
        object NewEnum { [return: MarshalAs(UnmanagedType.IUnknown)] get; }
    }

    static Settings ForLease(Settings before, int port)
    {
        string endpoint = "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture);
        return before with { Flags = (before.Flags & ~AutoFlags) | ManualFlags,
            Server = $"http={endpoint};https={endpoint}", Bypass = "" };
    }

    static Settings PlanRestore(Settings before, Settings applied, Settings current)
    {
        // 新代理地址出现后，旧租约不再改任何字段。标志和绕过列表都依附于当前代理。
        if (!SameText(current.Server, applied.Server)) return current;
        bool bypassOwned = SameText(current.Bypass, applied.Bypass);
        uint flags = current.Flags;
        if (current.Flags == applied.Flags)
        {
            flags = (flags & ~ManualFlags) | (before.Flags & ManualFlags);
            // 新 PAC 或绕过配置出现时，不重新启用历史自动代理。
            if (bypassOwned && SameText(current.Pac, applied.Pac))
                flags = (flags & ~AutoFlags) | (before.Flags & AutoFlags);
        }
        return current with { Flags = flags, Server = before.Server, Bypass = bypassOwned ? before.Bypass : current.Bypass };
    }

    static bool RestoredOwnedFields(Settings prior, Settings planned, Settings observed) =>
        ((prior.Flags ^ planned.Flags) & (planned.Flags ^ observed.Flags)) == 0 &&
        (SameText(prior.Server, planned.Server) || SameText(planned.Server, observed.Server)) &&
        (SameText(prior.Bypass, planned.Bypass) || SameText(planned.Bypass, observed.Bypass));

    static bool SameSettings(Settings left, Settings right) =>
        left.Flags == right.Flags && SameText(left.Server, right.Server) &&
        SameText(left.Bypass, right.Bypass) && SameText(left.Pac, right.Pac);

    // WinINet 读取缺失字符串时可返回 null 或空字符串，两者的有效设置相同。
    static bool SameText(string left, string right) =>
        string.Equals(left ?? "", right ?? "", StringComparison.Ordinal);

    static string JournalPath(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("恢复目录必须是绝对路径。", nameof(directory));
        string fullPath = Path.GetFullPath(directory);
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("恢复目录必须位于本地 workspace。", nameof(directory));
        return Path.Combine(fullPath, RecoveryFile);
    }

    [SupportedOSPlatform("windows")]
    static string UserMutexName()
        => @"Global\RoutingStudio.SystemProxyLease." + UserSid().Value;

    [SupportedOSPlatform("windows")]
    static SecurityIdentifier UserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User;
    }

    static bool EnsureRecoveryDirectory(string path, bool create)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("系统代理租约仅支持 Windows。");
        var folder = new DirectoryInfo(Path.GetDirectoryName(path));
        var user = UserSid();
        if (!folder.Exists)
        {
            if (!create) return false;
            if (folder.Parent?.Exists != true)
                throw new DirectoryNotFoundException("代理恢复目录的 workspace 父目录不存在。");
            var security = new DirectorySecurity();
            SetUserOnlyAcl(security, user, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
            folder.Create(security);
            folder.Refresh();
        }
        if ((folder.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("代理恢复目录不能使用目录链接。");
        CheckUserOnlyAcl(folder.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), user);
        return true;
    }

    [SupportedOSPlatform("windows")]
    static void SetUserOnlyAcl(FileSystemSecurity security, SecurityIdentifier user, InheritanceFlags inherit)
    {
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            inherit, PropagationFlags.None, AccessControlType.Allow));
    }

    [SupportedOSPlatform("windows")]
    static void CheckUserOnlyAcl(FileSystemSecurity security, SecurityIdentifier user)
    {
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        if (!security.AreAccessRulesProtected || !user.Equals(security.GetOwner(typeof(SecurityIdentifier))) ||
            rules.Count != 1 || rules[0] is not FileSystemAccessRule rule ||
            !user.Equals(rule.IdentityReference) || rule.AccessControlType != AccessControlType.Allow ||
            rule.FileSystemRights != FileSystemRights.FullControl)
            throw new UnauthorizedAccessException("代理恢复目录或文件的 ACL 不是当前 Windows 用户专用。");
    }

    static T UnderMutex<T>(string mutexName, Func<T> action, CancellationToken cancellation = default)
    {
        using var mutex = new Mutex(false, mutexName);
        try
        {
            int signal = cancellation.CanBeCanceled
                ? WaitHandle.WaitAny([mutex, cancellation.WaitHandle], MutexTimeout)
                : mutex.WaitOne(MutexTimeout) ? 0 : WaitHandle.WaitTimeout;
            if (signal == 1) cancellation.ThrowIfCancellationRequested();
            if (signal == WaitHandle.WaitTimeout) throw new TimeoutException("等待系统代理租约锁超时。");
        }
        catch (AbandonedMutexException)
        {
            // 上一进程在临界区退出；系统已将互斥锁交给当前线程。
        }
        try
        {
            cancellation.ThrowIfCancellationRequested();
            return action();
        }
        finally { mutex.ReleaseMutex(); }
    }

    static string SignalName(Guid id, string kind) => $@"Local\RoutingStudio.SystemProxyLease.{id:N}.{kind}";

    static EventWaitHandle CreateSignal(Guid id, string kind)
    {
        var result = new EventWaitHandle(false, EventResetMode.ManualReset, SignalName(id, kind), out bool created);
        if (created) return result;
        result.Dispose();
        throw new IOException("系统代理监护信号已被占用。");
    }

    sealed class ProcessWaitHandle : WaitHandle
    {
        internal ProcessWaitHandle(SafeWaitHandle handle) { SafeWaitHandle = handle; }
    }

    static ProcessWaitHandle OpenOwner(Journal journal)
    {
        var process = OpenProcess(ProcessQueryLimitedAndSynchronize, false, (uint)journal.OwnerPid);
        if (process.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            process.Dispose();
            if (error == InvalidParameter) return null;
            throw SystemError("检查系统代理租约所属进程", error);
        }
        bool transferred = false;
        try
        {
            if (ReadStartTime(process) != journal.OwnerStart) return null;
            var wait = new ProcessWaitHandle(process);
            transferred = true;
            return wait;
        }
        finally { if (!transferred) process.Dispose(); }
    }

    static long ReadStartTime(SafeWaitHandle process)
    {
        if (!GetProcessTimes(process, out long started, out _, out _, out _))
            throw LastError("读取系统代理租约所属进程的创建时间");
        return started;
    }

    static void EnsurePerUserSettings()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("系统代理租约仅支持 Windows。");
        using var policy = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Policies\Microsoft\Windows\CurrentVersion\Internet Settings", writable: false);
        if (policy?.GetValue("ProxySettingsPerUser") is 0)
            throw new InvalidOperationException("组策略要求使用计算机范围的代理设置，不能申请当前用户租约。");
    }

    static Settings ReadSettings()
    {
        var values = new Option[] { new(FlagsUiOption), new(ServerOption), new(BypassOption), new(PacOption) };
        int error = QueryOptions(values, out uint failedOption);
        if (failedOption == 0 && error is InvalidParameter or InvalidInternetOption)
        {
            FreeStrings(values);
            values = [new(FlagsOption), new(ServerOption), new(BypassOption), new(PacOption)];
            error = QueryOptions(values, out _);
        }
        try
        {
            if (error != 0) throw SystemError("读取当前用户 WinINet 代理设置", error);
            return new(values[0].Value.Number, Marshal.PtrToStringUni(values[1].Value.Text),
                Marshal.PtrToStringUni(values[2].Value.Text), Marshal.PtrToStringUni(values[3].Value.Text));
        }
        finally { FreeStrings(values); }
    }

    static int QueryOptions(Option[] values, out uint failedOption)
    {
        var pin = GCHandle.Alloc(values, GCHandleType.Pinned);
        try
        {
            var list = new OptionList(values.Length, pin.AddrOfPinnedObject());
            uint size = list.Size;
            bool ok = InternetQueryOptionW(IntPtr.Zero, PerConnectionOption, ref list, ref size);
            int error = ok ? 0 : Marshal.GetLastWin32Error();
            failedOption = list.OptionError;
            return error;
        }
        finally { pin.Free(); }
    }

    static void FreeStrings(Option[] values)
    {
        for (int i = 1; i < values.Length; i++)
            if (values[i].Value.Text != IntPtr.Zero) GlobalFree(values[i].Value.Text);
    }

    static bool WriteSettings(Settings current, Settings next, bool recovering = false)
    {
        var values = new List<Option>(3);
        try
        {
            // 应用时先写自有服务器以识别归属；恢复时最后释放它。
            if (current.Flags != next.Flags && recovering) values.Add(new(FlagsOption, next.Flags));
            if (!recovering && !SameText(current.Server, next.Server)) values.Add(new(ServerOption, next.Server));
            if (!SameText(current.Bypass, next.Bypass)) values.Add(new(BypassOption, next.Bypass));
            if (recovering && !SameText(current.Server, next.Server)) values.Add(new(ServerOption, next.Server));
            if (current.Flags != next.Flags && !recovering) values.Add(new(FlagsOption, next.Flags));
            if (values.Count == 0) return false;
            var options = values.ToArray();
            var pin = GCHandle.Alloc(options, GCHandleType.Pinned);
            try
            {
                var list = new OptionList(options.Length, pin.AddrOfPinnedObject());
                if (!InternetSetOptionsW(IntPtr.Zero, PerConnectionOption, ref list, list.Size))
                    throw LastError("写入当前用户 WinINet 代理设置");
                return true;
            }
            finally { pin.Free(); }
        }
        finally
        {
            foreach (var item in values)
                if (item.Id != FlagsOption && item.Value.Text != IntPtr.Zero)
                    Marshal.ZeroFreeGlobalAllocUnicode(item.Value.Text);
        }
    }

    static void NotifySettingsChanged()
    {
        if (!InternetSetOptionW(IntPtr.Zero, SettingsChangedOption, IntPtr.Zero, 0))
            throw LastError("通知 WinINet 代理设置变更");
        if (!InternetSetOptionW(IntPtr.Zero, RefreshOption, IntPtr.Zero, 0))
            throw LastError("刷新 WinINet 代理设置");
    }

    static Journal ReadJournal(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("系统代理租约仅支持 Windows。");
        FileStream stream;
        try
        {
            RefuseFileLink(path);
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        using (stream)
        {
            CheckUserOnlyAcl(stream.GetAccessControl(), UserSid());
            if (stream.Length == 0) return null;
            if (stream.Length > MaxRecoveryBytes) throw InvalidJournal();
            var encrypted = new byte[(int)stream.Length];
            stream.ReadExactly(encrypted);
            var plain = TransformDpapi(encrypted, protect: false);
            try { return DecodeJournal(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
    }

    static Journal DecodeJournal(ReadOnlySpan<byte> plain)
    {
        Journal data;
        try { data = JsonSerializer.Deserialize<Journal>(plain); }
        catch (JsonException) { throw InvalidJournal(); }
        if (data == null || data.Version != RecoveryVersion || data.Id == Guid.Empty ||
            data.OwnerPid <= 0 || data.OwnerStart <= 0 || data.Port is < 0 or > ushort.MaxValue ||
            (data.Port == 0 && (data.Before != null || data.FirewallRules == null)) ||
            (data.FirewallRules is { } firewall && (firewall.Any(rule => !ValidFirewallRule(rule)) ||
                firewall.Select(rule => rule.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != firewall.Length)) ||
            (data.TunAdapter is { } adapter && (adapter.InterfaceGuid == Guid.Empty ||
                !string.Equals(adapter.DeviceInstanceId, WintunInstanceId(adapter.InterfaceGuid), StringComparison.OrdinalIgnoreCase))))
            throw InvalidJournal();
        return data;
    }

    static void WriteJournal(string path, Journal data)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("系统代理租约仅支持 Windows。");
        byte[] encrypted = [];
        if (data != null)
        {
            var plain = JsonSerializer.SerializeToUtf8Bytes(data);
            try { encrypted = TransformDpapi(plain, protect: true); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        string stage = path + ".next";
        var user = UserSid();
        var security = new FileSecurity();
        SetUserOnlyAcl(security, user, InheritanceFlags.None);
        // 同一目录内发布，确保监护进程只见完整记录；落盘内容只有加密数据或空标记。
        try { RefuseFileLink(stage); }
        catch (FileNotFoundException) { }
        using (var stream = new FileInfo(stage).Create(FileMode.OpenOrCreate, FileSystemRights.FullControl,
            FileShare.None, bufferSize: 4096, FileOptions.WriteThrough, security))
        {
            CheckUserOnlyAcl(stream.GetAccessControl(), user);
            stream.SetLength(0);
            stream.Write(encrypted);
            stream.Flush(flushToDisk: true);
        }
        if (!MoveFileExW(stage, path, ReplaceWriteThrough)) throw LastError("发布系统代理恢复记录");
    }

    static void RefuseFileLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("代理恢复记录不能使用文件链接。");
    }

    static byte[] TransformDpapi(byte[] bytes, bool protect)
    {
        if (bytes.Length is 0 or > MaxRecoveryBytes) throw InvalidJournal();
        var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        DataBlob output = default;
        try
        {
            var input = new DataBlob { Size = bytes.Length, Data = pin.AddrOfPinnedObject() };
            // 未设置 LOCAL_MACHINE，DPAPI 使用当前 Windows 用户；禁止弹出 UI。
            bool ok = protect
                ? CryptProtectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, DpapiNoUi, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, DpapiNoUi, out output);
            if (!ok) throw LastError("处理 DPAPI 系统代理恢复记录");
            if (output.Size is <= 0 or > MaxRecoveryBytes) throw InvalidJournal();
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            pin.Free();
            if (output.Data != IntPtr.Zero)
            {
                if (!protect && output.Size is > 0 and <= MaxRecoveryBytes)
                    Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                LocalFree(output.Data);
            }
        }
    }

    static InvalidDataException InvalidJournal() => new("系统代理恢复记录无效。");
    static Win32Exception LastError(string operation) => SystemError(operation, Marshal.GetLastWin32Error());
    static Win32Exception SystemError(string operation, int error) => new(error, $"{operation}失败（Windows 错误 {error}）。");

    [StructLayout(LayoutKind.Explicit)]
    struct OptionValue
    {
        [FieldOffset(0)] internal uint Number;
        [FieldOffset(0)] internal IntPtr Text;
        [FieldOffset(0)] internal System.Runtime.InteropServices.ComTypes.FILETIME Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Option
    {
        internal uint Id;
        internal OptionValue Value;
        internal Option(uint id) { Id = id; Value = default; }
        internal Option(uint id, uint value) : this(id) { Value.Number = value; }
        internal Option(uint id, string value) : this(id) { Value.Text = Marshal.StringToHGlobalUni(value ?? ""); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct OptionList
    {
        internal uint Size;
        internal IntPtr Connection;
        internal uint OptionCount, OptionError;
        internal IntPtr Options;

        internal OptionList(int count, IntPtr options)
        {
            Size = (uint)Marshal.SizeOf<OptionList>();
            // NULL 是当前用户 WinINet 的默认 LAN 配置，不改具名 RAS/VPN 连接。
            Connection = IntPtr.Zero;
            OptionCount = (uint)count;
            OptionError = 0;
            Options = options;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DataBlob
    {
        internal int Size;
        internal IntPtr Data;
    }

    sealed class SafeDeviceSet : SafeHandleZeroOrMinusOneIsInvalid
    {
        private SafeDeviceSet() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => SetupDiDestroyDeviceInfoList(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DeviceInfo
    {
        internal uint Size;
        internal Guid ClassGuid;
        internal uint DevInst;
        internal IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RemoveDeviceParameters
    {
        internal uint HeaderSize, Function, Scope, HwProfile;
    }

    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    static extern SafeDeviceSet SetupDiCreateDeviceInfoList(IntPtr classGuid, IntPtr parent);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr devices);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiOpenDeviceInfoW(SafeDeviceSet devices, string instance, IntPtr parent, uint flags, ref DeviceInfo device);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceRegistryPropertyW(SafeDeviceSet devices, ref DeviceInfo device, uint property,
        out uint type, [Out] byte[] buffer, uint bufferSize, out uint requiredSize);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    static extern SafeRegistryHandle SetupDiOpenDevRegKey(SafeDeviceSet devices, ref DeviceInfo device, uint scope,
        uint profile, uint keyType, uint access);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool SetupDiSetClassInstallParamsW(SafeDeviceSet devices, ref DeviceInfo device,
        in RemoveDeviceParameters parameters, uint size);
    [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool SetupDiCallClassInstaller(uint function, SafeDeviceSet devices, ref DeviceInfo device);

    [DllImport("wininet.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool InternetQueryOptionW(IntPtr internet, uint option, ref OptionList settings, ref uint size);
    [DllImport("wininet.dll", EntryPoint = "InternetSetOptionW", ExactSpelling = true, SetLastError = true)]
    static extern bool InternetSetOptionsW(IntPtr internet, uint option, ref OptionList settings, uint size);
    [DllImport("wininet.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool InternetSetOptionW(IntPtr internet, uint option, IntPtr value, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern IntPtr GlobalFree(IntPtr memory);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    static extern SafeWaitHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool GetProcessTimes(SafeWaitHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool MoveFileExW(string source, string destination, uint flags);
    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool CryptProtectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);
    [DllImport("crypt32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, uint flags, out DataBlob output);
}
