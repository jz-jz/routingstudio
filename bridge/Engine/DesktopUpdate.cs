using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RoutingStudio;

internal sealed record DesktopUpdateState(string status, string currentVersion, string latestVersion,
    bool automatic, long bytes, long total, string error, bool ready)
{
    public bool busy => status is "checking" or "downloading" or "preparing" or "applying";
    public string message => status switch
    {
        "ready" => "更新已校验，可以立即热更新，已有连接继续保持。",
        "current" => "当前版本不低于最新正式版。",
        "preparing" => "正在校验新版界面与核心，现有连接继续运行。",
        "applying" => "正在切换新版界面与核心，已有连接继续保持。",
        _ => null
    };
}

// 首帧与网络恢复都通过后才核验更新；网络恢复失败时保留重试入口。
internal sealed class StartupMaintenance(Func<bool> networkBlocked, Func<Task> checkUpdates)
{
    private bool acknowledged;
    private Task verification;
    internal Task Completion { get; private set; } = Task.CompletedTask;
    internal bool Checked => verification?.IsCompletedSuccessfully == true;
    internal bool Busy => !Checked && !networkBlocked();

    internal void AfterRecovery(Task recovery, bool firstFrame = false)
    {
        acknowledged |= firstFrame;
        if (acknowledged && verification == null) Completion = CompleteAsync(recovery);
    }

    private async Task CompleteAsync(Task recovery)
    {
        await recovery;
        if (!networkBlocked()) await (verification ??= checkUpdates());
    }
}

internal sealed partial class DesktopUpdate : IAsyncDisposable
{
    internal const string Repository = "jz-jz/routingstudio";
    private const long PackageLimit = 512L * 1024 * 1024;
    private readonly string application;
    private Version current;
    private CancellationTokenSource cancellation;
    private Task operation = Task.CompletedTask;
    private Task recoveryCheck = Task.CompletedTask;
    private bool closing;
    private bool recoveryBlocked;
    private string prepared;
    internal DesktopUpdateState State { get; private set; }
    internal bool Busy => !operation.IsCompleted;
    internal bool Automatic => State.automatic;
    // 重验会临时清空旧结论，检查结束前不能把它当成已恢复。
    internal bool RecoveryBlocked => recoveryBlocked || !recoveryCheck.IsCompleted;
    internal bool CanRecheckRecovery => recoveryBlocked && !Busy && !closing;

    internal DesktopUpdate(string applicationDirectory, string currentVersion, bool automatic)
    {
        application = UpdateFiles.RegularDirectory(applicationDirectory);
        runtimeDirectory = RuntimeLayout.CurrentDirectory(application);
        current = ParseVersion(currentVersion.Split('+')[0]);
        State = new("idle", current.ToString(3), null, automatic, 0, 0, null, false);
    }

    internal void SetAutomatic(bool enabled) => State = State with { automatic = enabled };

    internal Task RecheckRecoveryAsync()
    {
        if (!CanRecheckRecovery)
            throw new InvalidDataException("当前没有需要重新核验的更新事务。");
        cancellation?.Dispose();
        cancellation = new();
        operation = recoveryCheck = RecheckRecoveryCoreAsync(cancellation.Token);
        return operation;
    }

    private async Task RecheckRecoveryCoreAsync(CancellationToken token)
    {
        string error = State.error;
        State = State with { status = "checking", error = null, ready = false };
        try
        {
            RuntimeLayout.VerifyCurrentDirectory(application, runtimeDirectory);
            if (abandonedHotDirectory != null)
            {
                if (abandonedHotProcess?.IsAlive == true)
                    throw new InvalidDataException("新版候选界面仍未退出。");
                if (Directory.Exists(abandonedHotDirectory))
                    await Task.Run(() => UpdateFiles.Recycle(abandonedHotDirectory), token);
                abandonedHotDirectory = null;
                abandonedHotProcess = null;
            }
            recoveryBlocked = false;
            await Task.Run(() => CleanupAbandonedAsync(), token).ConfigureAwait(false);
            if (!recoveryBlocked) State = State with { status = "idle", error = null };
            else State = State with { status = "error", error = error };
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception
            or ArgumentException or TimeoutException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            recoveryBlocked = true;
            State = State with { status = "error", automatic = false, error = error };
        }
    }

    internal void Check(bool download = false)
    {
        if (recoveryBlocked) throw new InvalidDataException("上次更新事务尚未安全恢复，已阻止再次更新。");
        if (closing || Busy) throw new InvalidDataException("请等待当前更新操作结束。");
        cancellation?.Dispose();
        cancellation = new();
        operation = CheckAsync(download || Automatic, cancellation.Token);
    }

    internal void Prepare() => Check(true);
    internal void Cancel() => cancellation?.Cancel();

    private async Task<DesktopUpdatePlan> CheckAsync(bool download, CancellationToken token, bool installing = false)
    {
        string stage = null;
        try
        {
            State = State with { status = installing ? "applying" : "checking", error = null,
                bytes = 0, total = 0, ready = false };
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(installing ? TimeSpan.FromSeconds(20) : TimeSpan.FromMinutes(10));
            using var client = CreateClient();
            byte[] json = await Read(client, new Uri("https://api.github.com/repos/" + Repository + "/releases/latest"),
                1024 * 1024, deadline.Token);
            var release = ReadRelease(json, current);
            if (release == null)
            {
                stage = prepared;
                prepared = null;
                State = State with { status = "current", latestVersion = null };
                return null;
            }
            string releaseVersion = release.Version.ToString(3);
            // 缓存只节省下载；复用和热更新前都必须重新核对正式发行版及其校验附件。
            string expected = null;
            if (prepared != null || download)
            {
                byte[] checksum = await Read(client, release.Checksum, 4096, deadline.Token);
                expected = ReadChecksum(checksum, release);
                deadline.Token.ThrowIfCancellationRequested();
            }
            if (prepared != null)
            {
                var existing = UpdateFiles.ReadPlan(prepared);
                if (MatchesPrepared(existing, release, expected))
                {
                    if (!installing)
                        State = State with { status = "ready", latestVersion = releaseVersion, ready = true,
                            bytes = release.Size, total = release.Size };
                    return existing;
                }
                string stale = prepared;
                prepared = null;
                await Task.Run(() => UpdateFiles.Recycle(stale));
            }
            State = State with { status = "available", latestVersion = releaseVersion, total = release.Size, ready = false };
            if (!download) return null;
            stage = UpdateFiles.NewStage(application);
            string msi = Path.Combine(stage, release.Name);
            State = State with { status = "downloading", ready = false };
            await Download(client, release.Download, msi, release.Size,
                count => State = State with { bytes = count }, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            State = State with { status = "preparing" };
            await Task.Run(() => UpdateFiles.VerifyHash(msi, expected), deadline.Token);
            string payload = Directory.CreateDirectory(Path.Combine(stage, "payload")).FullName;
            var files = await Task.Run(() => WindowsUpdatePackage.Extract(msi, payload, release.Version, deadline.Token), deadline.Token);
            var plan = new DesktopUpdatePlan
            {
                Target = application, Stage = stage, Version = release.Version.ToString(3),
                PriorVersion = current.ToString(3), Package = release.Name, PackageHash = expected,
                PackageSize = release.Size, Files = files, Nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                Phase = "prepared"
            };
            UpdateFiles.WritePlan(plan);
            prepared = stage;
            stage = null;
            State = State with { status = "ready", ready = true, bytes = release.Size };
            return plan;
        }
        catch (OperationCanceledException)
        {
            State = token.IsCancellationRequested
                ? State with { status = "idle", error = "更新操作已取消，当前版本未变更。", ready = false }
                : State with { status = "error", error = "更新核验超时，当前版本未变更。请重新检查更新。", ready = false };
        }
        catch (InvalidDataException)
        {
            if (stage == null && prepared != null)
            {
                stage = prepared;
                prepared = null;
            }
            State = State with { status = "error", error = "更新校验失败。请重新下载更新。", ready = false };
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException
            or JsonException or FormatException or Win32Exception or InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            State = State with { status = "error", error = "更新未完成，当前版本未变更。请检查网络、磁盘空间和目录权限后重试。",
                ready = false };
        }
        finally
        {
            if (stage != null)
            {
                try { await Task.Run(() => UpdateFiles.Recycle(stage)); }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
                { State = State with { error = "更新暂存未能回收，已保留供下次安全清理。" }; }
            }
        }
        return null;
    }

    internal static bool MatchesPrepared(DesktopUpdatePlan plan, Release release, string expected) =>
        release != null && plan.Phase == "prepared" && plan.Version == release.Version.ToString(3) &&
        plan.Package == release.Name && plan.PackageSize == release.Size && plan.PackageHash == expected;

    internal static bool HelperAcknowledged(DesktopUpdatePlan plan, string stage, string nonce, int pid, long started) =>
        plan.Stage == stage && plan.Nonce == nonce && plan.Phase == "armed" &&
        plan.HelperPid == pid && plan.HelperStarted == started;

    internal async Task CloseAsync()
    {
        closing = true;
        Cancel();
        await operation;
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        cancellation?.Dispose();
        if (prepared != null) await Task.Run(() => UpdateFiles.Recycle(prepared));
        prepared = null;
    }

    internal async Task CompleteStartupAsync(CancellationToken cancellation = default)
    {
        try { await CompleteStartupCoreAsync(cancellation); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception
            or ArgumentException or TimeoutException or JsonException or OperationCanceledException)
        {
            recoveryBlocked = true;
            State = State with { status = "error", automatic = false,
                error = "更新事务尚未确认完成，已保留备份并暂停再次更新。请正常退出后重新打开；仍失败时保留更新事务供修复。" };
        }
    }

    private async Task CompleteStartupCoreAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        RuntimeLayout.VerifyCurrentDirectory(application, runtimeDirectory);
        string marker = Path.Combine(application, ".routingstudio-update.json");
        if (!File.Exists(marker)) { await CleanupAbandonedAsync(); return; }
        UpdateFiles.RegularFile(marker);
        var pending = WorkspaceSettings.Read<UpdateStartupMarker>(marker, FileShare.Read | FileShare.Delete)
            ?? throw new InvalidDataException("更新启动记录无效。");
        var plan = UpdateFiles.ReadPlan(pending.Stage);
        if (plan.Target != application || plan.Nonce != pending.Nonce)
            throw new InvalidDataException("更新启动记录不属于当前工作台。");
        if (plan.Phase == "complete" || !UpdateFiles.ProcessAlive(plan.HelperPid, plan.HelperStarted,
            Path.Combine(plan.Stage, "payload", "bridge", "RoutingBridge.exe")))
        {
            await CleanupAbandonedAsync();
            return;
        }
        if (plan.Version != current.ToString(3) || plan.Phase != "awaiting-startup")
            throw new InvalidDataException("更新启动阶段与当前工作台不符。");
        WorkspaceSettings.Write(Path.Combine(plan.Stage, "ready.json"),
            new UpdateStartupMarker(plan.Stage, plan.Nonce));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        while (!timeout.IsCancellationRequested)
        {
            await Task.Delay(300, timeout.Token);
            plan = UpdateFiles.ReadPlan(pending.Stage);
            if (plan.Phase == "complete")
            {
                await UpdateFiles.WaitForProcess(plan.HelperPid, plan.HelperStarted, TimeSpan.FromSeconds(20));
                if (plan.Backup != null && Directory.Exists(plan.Backup)) await Task.Run(() => UpdateFiles.Recycle(plan.Backup));
                await Task.Run(() => UpdateFiles.Recycle(marker));
                await Task.Run(() => UpdateFiles.Recycle(plan.Stage));
                await CleanupAbandonedAsync();
                return;
            }
            if (plan.Phase == "rolled-back") return;
        }
        throw new TimeoutException("更新助手未确认事务提交。");
    }


    private async Task CleanupAbandonedAsync()
    {
        await CleanupRetiredRuntimesAsync();
        if (!Directory.Exists(UpdateFiles.StagingRoot)) return;
        UpdateFiles.RegularDirectory(UpdateFiles.StagingRoot);
        string prefix = UpdateFiles.ApplicationId(application);
        foreach (string directory in Directory.EnumerateDirectories(UpdateFiles.StagingRoot))
        {
            if (!Regex.IsMatch(Path.GetFileName(directory), @"\A[a-f0-9]{48}\z") ||
                !Path.GetFileName(directory).StartsWith(prefix, StringComparison.Ordinal) || directory == prepared) continue;
            try
            {
                await Task.Run(() => UpdateFiles.RegularTree(directory));
                string planPath = Path.Combine(directory, "plan.json");
                if (!File.Exists(planPath))
                {
                    string ownerPath = Path.Combine(directory, "owner.json");
                    if (File.Exists(ownerPath))
                    {
                        var owner = WorkspaceSettings.Read<UpdateStageOwner>(UpdateFiles.RegularFile(ownerPath), FileShare.Read | FileShare.Delete);
                        if (owner?.Target != application) throw new InvalidDataException("更新暂存归属不符。");
                        if (UpdateFiles.ProcessAlive(owner.Pid, owner.Started)) continue;
                    }
                    else if (Directory.EnumerateFileSystemEntries(directory).Any())
                        throw new InvalidDataException("非空更新暂存缺少归属记录。");
                    await Task.Run(() => UpdateFiles.Recycle(directory));
                    continue;
                }
                var plan = UpdateFiles.ReadPlan(directory);
                if (plan.Target != application) throw new InvalidDataException("更新目标不符。");
                if (plan.HelperPid > 0 && UpdateFiles.ProcessAlive(plan.HelperPid, plan.HelperStarted,
                    Path.Combine(plan.Stage, "payload", "bridge", "RoutingBridge.exe")))
                {
                    recoveryBlocked = true;
                    State = State with { status = "error", error = "更新助手仍在运行，已暂停再次更新。" };
                    continue;
                }
                if (plan.Phase == "armed" && UpdateFiles.ProcessAlive(plan.BridgePid, plan.BridgeStarted))
                    continue;
                if (plan.Phase is "replacing" or "awaiting-startup" or "installing")
                {
                    // 本方法只在首帧和工作区恢复检查均通过后调用，可确认已实际启动的完整新版。
                    if (current.ToString(3) == plan.Version && (!plan.Installed ||
                        WindowsUpdatePackage.InstalledVersion(application) == plan.Version))
                    {
                        await Task.Run(() => UpdateFiles.VerifyInstalledPayload(plan));
                        plan.Phase = "complete";
                        UpdateFiles.WritePlan(plan);
                    }
                    else if (current.ToString(3) == plan.PriorVersion &&
                        (!plan.Installed || WindowsUpdatePackage.InstalledVersion(application) == plan.PriorVersion) &&
                        (plan.Backup == null || !Directory.Exists(plan.Backup)))
                    {
                        plan.Phase = "rolled-back";
                        UpdateFiles.WritePlan(plan);
                    }
                    else throw new InvalidDataException("更新中断后无法确认新旧版本的一致性。");
                }
                if (plan.Phase == "armed")
                {
                    if (current.ToString(3) != plan.PriorVersion) throw new InvalidDataException("更新前版本已经变化。");
                    plan.Phase = "rolled-back";
                    UpdateFiles.WritePlan(plan);
                }
                if (plan.Phase is not ("prepared" or "complete" or "rolled-back"))
                    throw new InvalidDataException("更新事务需要恢复，禁止覆盖备份。");
                if (plan.Phase == "rolled-back")
                {
                    State = State with { status = "error", automatic = false,
                        error = "上次更新未完成，已恢复旧版；本次启动暂停自动更新，可手动重试。" };
                    string candidate = Path.Combine(Directory.GetParent(application)!.FullName,
                        ".routingstudio-update-" + plan.Nonce[..16] + ".new");
                    if (Directory.Exists(candidate)) await Task.Run(() => UpdateFiles.Recycle(candidate));
                }
                if (plan.Phase == "complete" && plan.Backup != null && Directory.Exists(plan.Backup))
                    await Task.Run(() => UpdateFiles.Recycle(plan.Backup));
                string marker = Path.Combine(application, ".routingstudio-update.json");
                if (File.Exists(marker))
                {
                    var saved = WorkspaceSettings.Read<UpdateStartupMarker>(UpdateFiles.RegularFile(marker), FileShare.Read | FileShare.Delete);
                    if (saved?.Stage == plan.Stage && saved.Nonce == plan.Nonce) await Task.Run(() => UpdateFiles.Recycle(marker));
                }
                await Task.Run(() => UpdateFiles.Recycle(directory));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
                or ArgumentException or TimeoutException or JsonException or InvalidOperationException)
            {
                recoveryBlocked = true;
                State = State with { status = "error", automatic = false,
                    error = "存在尚未恢复的更新事务，已保留原文件和备份并阻止再次更新。" };
            }
        }
        await Task.CompletedTask;
    }

    internal static int RunHelper(string planPath)
    {
        DesktopUpdatePlan plan = null;
        string candidate = null;
        UpdateCandidateProcess launched = null;
        uint transaction = 0;
        bool renamed = false, parentsExited = false, recoveringInterrupted = false;
        try
        {
            plan = UpdateFiles.ReadPlan(Path.GetDirectoryName(Path.GetFullPath(planPath)));
            if (!string.Equals(planPath, Path.Combine(plan.Stage, "plan.json"), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar),
                    Path.Combine(plan.Stage, "payload", "bridge"), StringComparison.OrdinalIgnoreCase) ||
                plan.Phase is not ("armed" or "replacing" or "awaiting-startup" or "installing" or "recovery-required")) return 2;
            using var mutex = new Mutex(true, @"Local\RoutingStudio.Update." +
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plan.Target.ToUpperInvariant()))), out bool owner);
            if (!owner) return 2;
            if (plan.HelperPid > 0 && plan.HelperPid != Environment.ProcessId &&
                UpdateFiles.ProcessAlive(plan.HelperPid, plan.HelperStarted,
                    Path.Combine(plan.Stage, "payload", "bridge", "RoutingBridge.exe"))) return 2;
            recoveringInterrupted = plan.Phase != "armed";
            plan.HelperPid = Environment.ProcessId;
            plan.HelperStarted = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
            UpdateFiles.WritePlan(plan);
            UpdateFiles.WaitForProcess(plan.ApplicationPid, plan.ApplicationStarted, TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
            UpdateFiles.WaitForProcess(plan.BridgePid, plan.BridgeStarted, TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
            parentsExited = true;
            if (recoveringInterrupted) return RecoverInterrupted(plan) ? 0 : 1;
            UpdateFiles.VerifyPayload(plan);
            UpdateFiles.VerifyHash(Path.Combine(plan.Stage, plan.Package), plan.PackageHash);
            if (ReadProductVersion(plan.Target) != ParseVersion(plan.PriorVersion))
                throw new InvalidDataException("待更新版本已经变化。");
            if (plan.Installed != WindowsUpdatePackage.IsInstalled(plan.Target))
                throw new InvalidDataException("安装状态已经变化。");
            if (plan.Installed)
            {
                plan.Phase = "installing";
                UpdateFiles.WritePlan(plan);
                transaction = WindowsUpdatePackage.BeginTransaction();
                WindowsUpdatePackage.Install(Path.Combine(plan.Stage, plan.Package), plan.Target);
            }
            else
            {
                string suffix = ".routingstudio-update-" + plan.Nonce[..16];
                string parent = Directory.GetParent(plan.Target)?.FullName
                    ?? throw new InvalidDataException("更新目录不能是磁盘根目录。");
                candidate = Path.Combine(parent, suffix + ".new");
                plan.Backup = Path.Combine(parent, suffix + ".old");
                if (Directory.Exists(candidate) || Directory.Exists(plan.Backup))
                    throw new InvalidDataException("更新事务目录已经存在。");
                Directory.CreateDirectory(candidate);
                CopyPortableCandidate(plan, candidate);
                plan.Phase = "replacing";
                UpdateFiles.WritePlan(plan);
                UpdateFiles.MovePortableDirectory(plan.Target, plan.Backup);
                renamed = true;
                try { UpdateFiles.MovePortableDirectory(candidate, plan.Target); }
                catch { UpdateFiles.MovePortableDirectory(plan.Backup, plan.Target); renamed = false; throw; }
                candidate = null;
            }
            if (ReadProductVersion(plan.Target) != ParseVersion(plan.Version))
                throw new InvalidDataException("更新后的程序版本不符。");
            plan.Phase = "awaiting-startup";
            UpdateFiles.WritePlan(plan);
            WorkspaceSettings.Write(Path.Combine(plan.Target, ".routingstudio-update.json"),
                new UpdateStartupMarker(plan.Stage, plan.Nonce));
            launched = UpdateCandidateProcess.Start(plan.Target);
            var timer = Stopwatch.StartNew();
            string acknowledgment = Path.Combine(plan.Stage, "ready.json");
            while (timer.Elapsed < TimeSpan.FromSeconds(90))
            {
                if (launched.HasExited) throw new IOException("新版工作台未完成启动。");
                if (File.Exists(acknowledgment))
                {
                    UpdateFiles.RegularFile(acknowledgment);
                    var accepted = WorkspaceSettings.Read<UpdateStartupMarker>(acknowledgment, FileShare.Read | FileShare.Delete);
                    if (accepted?.Nonce != plan.Nonce || accepted.Stage != plan.Stage)
                        throw new InvalidDataException("新版启动确认不匹配。");
                    if (transaction != 0)
                    {
                        WindowsUpdatePackage.EndTransaction(true);
                        WindowsUpdatePackage.Close(transaction);
                        transaction = 0;
                    }
                    plan.Phase = "complete";
                    UpdateFiles.WritePlan(plan);
                    return 0;
                }
                Thread.Sleep(200);
            }
            throw new TimeoutException("新版工作台未确认启动。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
            or InvalidOperationException or TimeoutException or JsonException or FormatException or ArgumentException or KeyNotFoundException)
        {
            string failure = UpdateFailure(plan?.Phase, error);
            Console.Error.WriteLine($"UPDATE failed: {failure}");
            if (plan == null) return 1;
            plan.Failure = failure;
            if (recoveringInterrupted)
            {
                plan.Phase = "recovery-required";
                UpdateFiles.WritePlan(plan);
                return 1;
            }
            string rollbackStep = "stop-candidate";
            try
            {
                launched?.Stop();
                rollbackStep = "rollback-msi";
                if (transaction != 0) { WindowsUpdatePackage.EndTransaction(false); WindowsUpdatePackage.Close(transaction); transaction = 0; }
                if (renamed)
                {
                    // 暂存目录可能在其他磁盘；目录交换必须留在目标程序的同级目录。
                    string failed = Path.Combine(Directory.GetParent(plan.Target)!.FullName,
                        ".routingstudio-update-" + plan.Nonce[..16] + ".new");
                    rollbackStep = "move-candidate";
                    UpdateFiles.MovePortableDirectory(plan.Target, failed);
                    rollbackStep = "restore-backup";
                    try { UpdateFiles.MovePortableDirectory(plan.Backup, plan.Target); }
                    catch { UpdateFiles.MovePortableDirectory(failed, plan.Target); throw; }
                    plan.Backup = null;
                }
                rollbackStep = "finish-rollback";
                plan.Phase = "rolled-back";
                UpdateFiles.WritePlan(plan);
                string marker = Path.Combine(plan.Target, ".routingstudio-update.json");
                if (File.Exists(marker)) UpdateFiles.Recycle(marker);
                if (parentsExited)
                    using (Process.Start(new ProcessStartInfo(Path.Combine(plan.Target, "RoutingStudio.exe"))
                        { UseShellExecute = false, WorkingDirectory = plan.Target })) { }
            }
            catch (Exception recovery) when (recovery is IOException or UnauthorizedAccessException
                or Win32Exception or InvalidOperationException or TimeoutException)
            {
                plan.Failure = UpdateFailure(rollbackStep, recovery);
                Console.Error.WriteLine($"UPDATE rollback failed: {plan.Failure}");
                plan.Phase = "recovery-required";
                UpdateFiles.WritePlan(plan);
            }
            return 1;
        }
        finally
        {
            if (transaction != 0) { WindowsUpdatePackage.EndTransaction(false); WindowsUpdatePackage.Close(transaction); }
            launched?.Dispose();
            if (candidate != null && Directory.Exists(candidate)) UpdateFiles.Recycle(candidate);
        }
    }

    private static string UpdateFailure(string step, Exception error)
    {
        int code = error is Win32Exception win32 ? win32.NativeErrorCode : error.HResult;
        return $"{step}/{error.GetType().Name}/0x{code:X8}";
    }

    private static bool RecoverInterrupted(DesktopUpdatePlan plan)
    {
        // 手工恢复只回到已核验的旧版，不重新执行安装或默认继续新一轮更新。
        foreach (string name in new[] { "RoutingStudio", "RoutingBridge" })
            foreach (var process in Process.GetProcessesByName(name))
                using (process)
                {
                    if (process.Id == Environment.ProcessId || process.HasExited) continue;
                    string path = process.MainModule?.FileName;
                    if (path != null && path.StartsWith(plan.Target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        plan.Phase = "recovery-required";
                        UpdateFiles.WritePlan(plan);
                        return false;
                    }
                }
        if (plan.Installed)
        {
            if (!Directory.Exists(plan.Target) || ReadProductVersion(plan.Target).ToString(3) != plan.PriorVersion ||
                WindowsUpdatePackage.InstalledVersion(plan.Target) != plan.PriorVersion)
            {
                plan.Phase = "recovery-required";
                UpdateFiles.WritePlan(plan);
                return false;
            }
        }
        else if (plan.Backup != null && Directory.Exists(plan.Backup))
        {
            UpdateFiles.RegularTree(plan.Backup);
            ReadOldRuntime(plan.Backup);
            if (ReadProductVersion(plan.Backup).ToString(3) != plan.PriorVersion)
                throw new InvalidDataException("恢复备份的版本不符。");
            if (!Directory.Exists(plan.Target)) UpdateFiles.MovePortableDirectory(plan.Backup, plan.Target);
            else
            {
                if (ReadProductVersion(plan.Target).ToString(3) != plan.Version)
                {
                    plan.Phase = "recovery-required";
                    UpdateFiles.WritePlan(plan);
                    return false;
                }
                string displaced = Path.Combine(Directory.GetParent(plan.Target)!.FullName,
                    ".routingstudio-update-" + plan.Nonce[..16] + ".new");
                UpdateFiles.MovePortableDirectory(plan.Target, displaced);
                try { UpdateFiles.MovePortableDirectory(plan.Backup, plan.Target); }
                catch { UpdateFiles.MovePortableDirectory(displaced, plan.Target); throw; }
            }
            plan.Backup = null;
        }
        else if (!Directory.Exists(plan.Target) || ReadProductVersion(plan.Target).ToString(3) != plan.PriorVersion)
        {
            plan.Phase = "recovery-required";
            UpdateFiles.WritePlan(plan);
            return false;
        }
        if (ReadProductVersion(plan.Target).ToString(3) != plan.PriorVersion)
            throw new InvalidDataException("恢复后版本不符。");
        plan.Phase = "rolled-back";
        plan.Failure = null;
        UpdateFiles.WritePlan(plan);
        string marker = Path.Combine(plan.Target, ".routingstudio-update.json");
        if (File.Exists(marker))
        {
            var pending = WorkspaceSettings.Read<UpdateStartupMarker>(UpdateFiles.RegularFile(marker), FileShare.Read | FileShare.Delete);
            if (pending?.Stage == plan.Stage && pending.Nonce == plan.Nonce) UpdateFiles.Recycle(marker);
        }
        using var reopened = Process.Start(new ProcessStartInfo(Path.Combine(plan.Target, "RoutingStudio.exe"))
            { UseShellExecute = false, WorkingDirectory = plan.Target });
        return reopened != null;
    }

    internal static void CopyPortableCandidate(DesktopUpdatePlan plan, string candidate)
    {
        UpdateFiles.RegularTree(plan.Target);
        UpdateFiles.VerifyPayload(plan);
        var previous = ReadOldRuntime(plan.Target);
        var incoming = new HashSet<string>(plan.Files.Select(file => file.Path), StringComparer.OrdinalIgnoreCase);
        foreach (string directory in Directory.EnumerateDirectories(plan.Target, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(UpdateFiles.Child(candidate, Path.GetRelativePath(plan.Target, directory).Replace('\\', '/')));
        foreach (string source in Directory.EnumerateFiles(plan.Target, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(plan.Target, source).Replace('\\', '/');
            if (previous.Contains(relative) || relative is "SHA256SUMS" or ".routingstudio-update.json") continue;
            if (incoming.Contains(relative)) throw new InvalidDataException("新版运行文件与未登记的用户文件重名，更新已停止。");
            Copy(source, UpdateFiles.Child(candidate, relative));
        }
        foreach (var file in plan.Files)
            Copy(UpdateFiles.Child(Path.Combine(plan.Stage, "payload"), file.Path), UpdateFiles.Child(candidate, file.Path));
        string sums = string.Join("\n", plan.Files.OrderBy(item => item.Path, StringComparer.Ordinal)
            .Select(item => item.Hash + "  " + item.Path)) + "\n";
        WorkspaceSettings.WriteText(Path.Combine(candidate, "SHA256SUMS"), sums);
        UpdateFiles.RegularTree(candidate);
    }

    internal static HashSet<string> ReadOldRuntime(string directory)
    {
        string manifest = UpdateFiles.RegularFile(Path.Combine(directory, "SHA256SUMS"));
        if (new FileInfo(manifest).Length > 1024 * 1024) throw new InvalidDataException("旧运行文件清单过大。");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lines = File.ReadAllLines(manifest, new UTF8Encoding(false, true));
        if (lines.Length is < 20 or > 2000) throw new InvalidDataException("旧运行文件清单无效。");
        foreach (string line in lines)
        {
            if (line.Length < 67 || !Regex.IsMatch(line[..64], @"\A[a-f0-9]{64}\z") || line.Substring(64, 2) != "  ")
                throw new InvalidDataException("旧运行文件清单格式无效。");
            string relative = line[66..];
            if ((!WindowsUpdatePackage.IsRuntimePath(relative) && relative != "使用说明.txt") || !names.Add(relative))
                throw new InvalidDataException("旧运行文件清单包含重复或非运行文件。");
            UpdateFiles.VerifyHash(UpdateFiles.Child(directory, relative), line[..64]);
        }
        WindowsUpdatePackage.AssertLayout(names.Where(name => name != "使用说明.txt").ToArray());
        return names;
    }

    private static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, false);
    }

    internal static Version ReadProductVersion(string directory) =>
        ParseVersion((FileVersionInfo.GetVersionInfo(UpdateFiles.RegularFile(Path.Combine(directory, "RoutingStudio.exe")))
            .ProductVersion ?? "").Split('+')[0]);

    internal static Version ParseVersion(string text)
    {
        if (!Regex.IsMatch(text, @"\A(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})\z") ||
            !Version.TryParse(text, out var version))
            throw new InvalidDataException("发行版本格式不受支持。");
        return version;
    }

    internal sealed record Release(Version Version, string Name, long Size, Uri Download, Uri Checksum, string Digest);
    internal static Release ReadRelease(byte[] bytes, Version current)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
            throw new InvalidDataException("更新源不是正式发行版。");
        string tag = root.GetProperty("tag_name").GetString()!;
        if (tag == null || !tag.StartsWith('v')) throw new InvalidDataException("发行标签格式错误。");
        var version = ParseVersion(tag[1..]);
        if (version <= current) return null;
        string name = "RoutingStudio-" + version.ToString(3) + "-Windows-x64.msi";
        var assets = root.GetProperty("assets").EnumerateArray().ToArray();
        JsonElement Find(string file)
        {
            var matches = assets.Where(asset => asset.GetProperty("name").GetString() == file).ToArray();
            if (matches.Length != 1 || matches[0].GetProperty("state").GetString() != "uploaded")
                throw new InvalidDataException("发行附件缺失、重复或尚未上传。");
            return matches[0];
        }
        var package = Find(name);
        var checksum = Find(name + ".sha256");
        long size = package.GetProperty("size").GetInt64();
        if (size is <= 0 or > PackageLimit || checksum.GetProperty("size").GetInt64() is <= 0 or > 4096)
            throw new InvalidDataException("发行附件体积无效。");
        Uri Asset(JsonElement asset, string file)
        {
            string expected = "https://github.com/" + Repository + "/releases/download/" + tag + "/" + file;
            if (asset.GetProperty("browser_download_url").GetString() != expected)
                throw new InvalidDataException("发行附件来源不匹配。");
            return new Uri(expected);
        }
        string digest = package.TryGetProperty("digest", out var hash) && hash.ValueKind == JsonValueKind.String ? hash.GetString() : null;
        if (digest != null && !Regex.IsMatch(digest, @"\Asha256:[a-f0-9]{64}\z"))
            throw new InvalidDataException("发行摘要格式无效。");
        return new(version, name, size, Asset(package, name), Asset(checksum, name + ".sha256"), digest);
    }

    internal static string ReadChecksum(byte[] bytes, Release release)
    {
        string expected = ReadChecksum(bytes, release.Name);
        if (release.Digest != null && release.Digest != "sha256:" + expected)
            throw new InvalidDataException("发行包的校验信息不一致。");
        return expected;
    }

    internal static string ReadChecksum(byte[] bytes, string name)
    {
        string value = new UTF8Encoding(false, true).GetString(bytes).TrimEnd('\r', '\n');
        if (!Regex.IsMatch(value, @"\A[a-f0-9]{64}  " + Regex.Escape(name) + @"\z"))
            throw new InvalidDataException("校验文件格式或附件名称不一致。");
        return value[..64];
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RoutingStudio-Updater/1.0");
        return client;
    }

    internal static bool AllowedDownloadUri(Uri uri) =>
        uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        (uri.Host is "api.github.com" or "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com");

    private static async Task<HttpResponseMessage> Get(HttpClient client, Uri uri, CancellationToken cancellation)
    {
        for (int hop = 0; hop < 6; hop++)
        {
            if (!AllowedDownloadUri(uri)) throw new InvalidDataException("更新下载地址不受信任。");
            var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location == null) throw new InvalidDataException("更新重定向缺少地址。");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                continue;
            }
            try { response.EnsureSuccessStatusCode(); }
            catch { response.Dispose(); throw; }
            return response;
        }
        throw new InvalidDataException("更新下载重定向过多。");
    }

    private static async Task<byte[]> Read(HttpClient client, Uri uri, int maximum, CancellationToken token)
    {
        using var response = await Get(client, uri, token);
        if (response.Content.Headers.ContentLength is > 0 && response.Content.Headers.ContentLength > maximum)
            throw new InvalidDataException("更新元数据过大。");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        using var result = new MemoryStream();
        byte[] buffer = new byte[8192];
        for (int count; (count = await input.ReadAsync(buffer, token)) != 0;)
        {
            if (result.Length + count > maximum) throw new InvalidDataException("更新元数据过大。");
            result.Write(buffer, 0, count);
        }
        return result.ToArray();
    }

    private static async Task Download(HttpClient client, Uri uri, string destination, long expected,
        Action<long> progress, CancellationToken token)
    {
        using var response = await Get(client, uri, token);
        if (response.Content.Headers.ContentLength is { } length && length != expected)
            throw new InvalidDataException("下载长度与发行记录不一致。");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        byte[] buffer = new byte[65536];
        long received = 0;
        for (int count; (count = await input.ReadAsync(buffer, token)) != 0;)
        {
            received += count;
            if (received > expected) throw new InvalidDataException("发行包超过登记大小。");
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            progress(received);
        }
        if (received != expected) throw new InvalidDataException("发行包下载不完整。");
        await output.FlushAsync(token);
        output.Flush(true);
    }
}

internal sealed record UpdateStartupMarker(string Stage, string Nonce);
internal sealed record UpdatePayloadFile(string Path, long Size, string Hash);
internal sealed class DesktopUpdatePlan
{
    public string Target { get; set; }
    public string Stage { get; set; }
    public string Version { get; set; }
    public string PriorVersion { get; set; }
    public string Package { get; set; }
    public string PackageHash { get; set; }
    public long PackageSize { get; set; }
    public UpdatePayloadFile[] Files { get; set; }
    public string Nonce { get; set; }
    public string Phase { get; set; }
    public string Failure { get; set; }
    public bool Installed { get; set; }
    public int ApplicationPid { get; set; }
    public long ApplicationStarted { get; set; }
    public int BridgePid { get; set; }
    public long BridgeStarted { get; set; }
    public int HelperPid { get; set; }
    public long HelperStarted { get; set; }
    public string Backup { get; set; }
}
