using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace RoutingStudio;

internal static class DesktopUpdateTest
{
    internal static int Run()
    {
        int count = 0;
        void Check(bool passed, string label)
        {
            if (!passed) throw new InvalidOperationException(label);
            count++;
        }
        void Reject(Action action, string label)
        {
            try { action(); }
            catch (InvalidDataException) { count++; return; }
            throw new InvalidOperationException(label);
        }

        Check(DesktopUpdate.ParseVersion("3.7.0") > DesktopUpdate.ParseVersion("3.6.99"), "按数值比较正式版本");
        foreach (string text in new[] { "", "v3.7.0", "3.7", "3.7.0.1", "03.7.0", "3.7.0-beta", "3.7.0\n" })
            Reject(() => DesktopUpdate.ParseVersion(text), "不接受异常版本：" + text);
        foreach (string path in new[] { "../workspace.json", "bridge/workspace/../RoutingBridge.dll", "/absolute",
            "bridge\\RoutingBridge.exe", "C:/Users/a", "bridge/name:stream", "data/CON", "data/name.", "data//app.so" })
            Reject(() => UpdateFiles.Child(Path.GetTempPath(), path), "拒绝不安全更新路径：" + path);
        string driveRoot = Path.GetPathRoot(Path.GetFullPath(AppContext.BaseDirectory))!;
        Check(UpdateFiles.RegularDirectory(driveRoot) == driveRoot, "磁盘根目录不会退化成当前盘相对路径");
        Check(UpdateFiles.Child(driveRoot, "RoutingStudio.exe") == Path.Combine(driveRoot, "RoutingStudio.exe"), "根目录子路径仍保持绝对路径");
        Check(!WindowsUpdatePackage.IsRuntimePath("bridge/workspace/workspace.json"), "用户工作区不能列入运行文件");
        Check(!WindowsUpdatePackage.IsRuntimePath("bridge/network-recovery/lease.json"), "恢复记录不能列入运行文件");
        Check(!WindowsUpdatePackage.IsRuntimePath("bridge/rogue.exe"), "不接受额外可执行入口");
        Check(!WindowsUpdatePackage.IsRuntimePath("bridge/clash.dll"), "不重新引入旧代理核心");
        foreach (string url in new[] { "http://github.com/jz-jz/routingstudio", "https://github.com.evil.example/a",
            "https://github.com:444/a", "https://evil@github.com/a", "https://github.com/a#fragment" })
            Check(!DesktopUpdate.AllowedDownloadUri(new Uri(url)), "拒绝非受信任下载地址");
        Check(DesktopUpdate.AllowedDownloadUri(new Uri("https://release-assets.githubusercontent.com/a?token=x")), "允许官方发行资产重定向");

        VerifyStartupMaintenance(Check).GetAwaiter().GetResult();
        VerifyReleaseMetadata(Check, Reject);
        using (var current = System.Diagnostics.Process.GetCurrentProcess())
        {
            long started = current.StartTime.ToUniversalTime().Ticks;
            Check(UpdateFiles.ProcessAlive(current.Id, started), "按启动时间确认当前进程身份");
            Check(!UpdateFiles.ProcessAlive(current.Id, started + 1), "不把复用的进程号认作原更新助手");
            UpdateFiles.WaitForProcess(current.Id, started + 1, TimeSpan.FromMilliseconds(100)).GetAwaiter().GetResult();
            Check(true, "不等待身份不符的进程");
        }
        var acknowledgment = new DesktopUpdatePlan { Stage = "owned-stage", Nonce = "owned-nonce",
            Phase = "armed", HelperPid = 123, HelperStarted = 456 };
        Check(DesktopUpdate.HelperAcknowledged(acknowledgment, "owned-stage", "owned-nonce", 123, 456), "接受所属助手的启动确认");
        Check(!DesktopUpdate.HelperAcknowledged(acknowledgment, "owned-stage", "other-nonce", 123, 456), "拒绝其他事务的启动确认");
        Check(!DesktopUpdate.HelperAcknowledged(acknowledgment, "owned-stage", "owned-nonce", 123, 457), "拒绝复用进程号的启动确认");
        acknowledgment.Phase = "awaiting-startup";
        Check(!DesktopUpdate.HelperAcknowledged(acknowledgment, "owned-stage", "owned-nonce", 123, 456), "父进程退出前不接受越阶段确认");
        VerifyConcurrentPlanSnapshots(Check, Reject);
        VerifyPortableMoveSharing(Check);
        VerifyRuntimePointerLayout(Check, Reject);
        VerifyRuntimePointerRecovery(Check);
        Check(StartupRegistration.IsOwned("\"C:\\Apps\\RoutingStudio.exe\"", "\"C:\\Apps\\RoutingStudio.exe\""), "启动项核对完整命令");
        Check(!StartupRegistration.IsOwned("\"C:\\Other\\RoutingStudio.exe\"", "\"C:\\Apps\\RoutingStudio.exe\""), "不删除其他目录的启动项");
        Check(!StartupRegistration.IsOwned(1, "\"C:\\Apps\\RoutingStudio.exe\""), "不覆盖非字符串启动值");
        Check(StartupRegistration.ForApplication(AppContext.BaseDirectory) != null, "独立桥接和缺失主 EXE 时仍能解析所属启动项");
        return count;
    }

    internal static async Task VerifyStartupMaintenance(Action<bool, string> check)
    {
        int checks = 0;
        bool blocked = false;
        var verification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startup = new StartupMaintenance(() => blocked, () => { checks++; return verification.Task; });
        startup.AfterRecovery(Task.CompletedTask);
        check(!startup.Checked && startup.Busy && checks == 0, "网络就绪不能替代首帧确认");
        var network = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        startup.AfterRecovery(network.Task, firstFrame: true);
        check(!startup.Checked && checks == 0, "首帧只确认界面，不能跳过网络检查");
        blocked = true;
        network.SetResult();
        await startup.Completion;
        check(!startup.Checked && !startup.Busy && checks == 0, "恢复失败时不能启动，仍允许重试网络恢复");
        startup.AfterRecovery(Task.CompletedTask);
        await startup.Completion;
        check(!startup.Checked && !startup.Busy && checks == 0, "再次失败不核验更新");
        blocked = false;
        startup.AfterRecovery(Task.CompletedTask);
        startup.AfterRecovery(Task.CompletedTask, firstFrame: true);
        check(!startup.Checked && startup.Busy && checks == 1, "重试成功后只核验一次，核验期间不允许启动");
        verification.SetResult();
        await startup.Completion;
        startup.AfterRecovery(Task.CompletedTask);
        check(startup.Checked && !startup.Busy && checks == 1, "已核验的运行时不因后续网络恢复重复执行启动维护");
    }

    internal static void VerifyReleaseMetadata(Action<bool, string> Check, Action<Action, string> Reject)
    {
        string name = "RoutingStudio-3.7.0-Windows-x64.msi";
        string hash = new string('a', 64);
        Check(DesktopUpdate.ReadChecksum(Encoding.UTF8.GetBytes(hash + "  " + name + "\r\n"), name) == hash, "读取精确附件校验");
        Reject(() => DesktopUpdate.ReadChecksum(Encoding.UTF8.GetBytes(hash + "  other.msi\n"), name), "拒绝校验文件名错配");
        Reject(() => DesktopUpdate.ReadChecksum(Encoding.UTF8.GetBytes(hash + "  " + name + "\nextra"), name), "拒绝多行校验注入");

        byte[] Metadata(string tag = "v3.7.0", string download = null, bool draft = false, bool duplicate = false,
            long size = 1234, bool missingChecksum = false, bool missingPackage = false)
        {
            string prefix = "https://github.com/jz-jz/routingstudio/releases/download/v3.7.0/";
            var asset = new { name, state = "uploaded", size, browser_download_url = download ?? prefix + name, digest = "sha256:" + hash };
            var checksum = new { name = name + ".sha256", state = "uploaded", size = 120L,
                browser_download_url = prefix + name + ".sha256", digest = (string)null };
            return JsonSerializer.SerializeToUtf8Bytes(new { tag_name = tag, draft, prerelease = false,
                assets = missingPackage ? new object[] { checksum } : missingChecksum ? new object[] { asset } :
                    duplicate ? new object[] { asset, asset, checksum } : new object[] { asset, checksum } });
        }
        var release = DesktopUpdate.ReadRelease(Metadata(), new Version(3, 6, 0));
        Check(release?.Version == new Version(3, 7, 0) && release.Name == name, "接受固定仓库的正式更新");
        Check(DesktopUpdate.ReadRelease(Metadata(), new Version(3, 7, 0)) == null, "相同版本不覆盖");
        Check(DesktopUpdate.ReadRelease(Metadata(), new Version(3, 8, 0)) == null, "旧发行版不能降级");
        Reject(() => DesktopUpdate.ReadRelease(Metadata(draft: true), new Version(3, 6, 0)), "拒绝草稿更新");
        Reject(() => DesktopUpdate.ReadRelease(Metadata(missingPackage: true), new Version(3, 6, 0)), "拒绝安装包已撤回的发行版");
        Reject(() => DesktopUpdate.ReadRelease(Metadata(missingChecksum: true), new Version(3, 6, 0)), "拒绝校验附件已撤回的发行版");
        Reject(() => DesktopUpdate.ReadRelease(Metadata(duplicate: true), new Version(3, 6, 0)), "拒绝同名重复资产");
        Reject(() => DesktopUpdate.ReadRelease(Metadata(size: 536870913), new Version(3, 6, 0)), "拒绝超大资产");
        Reject(() => DesktopUpdate.ReadRelease(Metadata(download: "https://example.com/" + name), new Version(3, 6, 0)), "拒绝外部附件");
        Reject(() => DesktopUpdate.ReadRelease(Metadata(tag: null), new Version(3, 6, 0)), "拒绝缺失发行标签");
        var cached = new DesktopUpdatePlan { Phase = "prepared", Version = "3.7.0", Package = name,
            PackageHash = hash, PackageSize = 1234 };
        byte[] checksum = Encoding.UTF8.GetBytes(hash + "  " + name + "\n");
        string expected = DesktopUpdate.ReadChecksum(checksum, release);
        Check(DesktopUpdate.MatchesPrepared(cached, release, expected), "最新正式版与缓存完全一致时复用");
        Check(!DesktopUpdate.MatchesPrepared(cached, null, expected), "新版本撤回后缓存不再可安装");
        Check(!DesktopUpdate.MatchesPrepared(cached, release with { Size = 1235 }, expected), "同版本大小变化使缓存失效");
        Check(!DesktopUpdate.MatchesPrepared(cached, release with { Name = "other.msi" }, expected), "不同资产不复用");
        Check(!DesktopUpdate.MatchesPrepared(cached, release with { Version = new Version(3, 7, 1) }, expected), "不同版本不复用");
        byte[] changed = Encoding.UTF8.GetBytes(new string('b', 64) + "  " + name + "\n");
        Reject(() => DesktopUpdate.ReadChecksum(changed, release), "附件与发行摘要冲突时拒绝更新");
        var noDigest = release with { Digest = null };
        Check(!DesktopUpdate.MatchesPrepared(cached, noDigest, DesktopUpdate.ReadChecksum(changed, noDigest)),
            "即使发行摘要缺失，同名同大小的附件换包也使缓存失效");
        cached.Phase = "armed";
        Check(!DesktopUpdate.MatchesPrepared(cached, release, expected), "恢复事务不能当作待安装缓存");
    }

    private static void VerifyPortableMoveSharing(Action<bool, string> check)
    {
        string source = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "sharing-source")).FullName;
        string destination = Path.Combine(AppContext.BaseDirectory, "sharing-destination");
        File.WriteAllText(Path.Combine(source, "workspace.txt"), "工作区保留");
        const uint readDirectory = 0x80000000;
        const int openDirectory = 0x02000000;
        using var occupied = OpenDirectory(source, readDirectory, FileShare.Read | FileShare.Write, IntPtr.Zero,
            FileMode.Open, openDirectory, IntPtr.Zero);
        if (occupied.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        bool sharingViolation = false;
        try { Directory.Move(source, destination); }
        catch (IOException error) when (error.HResult == unchecked((int)0x80070020)) { sharingViolation = true; }
        check(sharingViolation, "目录仍被 Windows 句柄占用时，立即交换会失败");
        using var release = new Timer(_ => occupied.Dispose(), null, 180, Timeout.Infinite);
        UpdateFiles.MovePortableDirectory(source, destination);
        check(!Directory.Exists(source) && File.ReadAllText(Path.Combine(destination, "workspace.txt")) == "工作区保留",
            "共享占用释放后完成原目录交换并保留工作区");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true,
        SetLastError = true)]
    private static extern SafeFileHandle OpenDirectory(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    private static void VerifyRuntimePointerLayout(Action<bool, string> check, Action<Action, string> reject)
    {
        const string candidate = "3.8.0-0123456789ABCDEF";
        string application = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "pointer-layout")).FullName;
        string pointer = RuntimeLayout.Pointer(application);
        string runtime = Path.GetDirectoryName(pointer)!;
        string versions = Path.Combine(runtime, "versions");
        string CreateVersion(string name)
        {
            string directory = Path.Combine(versions, name);
            string bridge = Directory.CreateDirectory(Path.Combine(directory, "bridge")).FullName;
            File.WriteAllBytes(Path.Combine(directory, "RoutingStudio.exe"), []);
            File.WriteAllBytes(Path.Combine(bridge, "RoutingBridge.dll"), []);
            return directory;
        }

        check(RuntimeLayout.CoreAssembly(application) == null, "没有受管目录时使用原版");
        File.WriteAllText(runtime, "");
        reject(() => RuntimeLayout.CoreAssembly(application), "受管目录被普通文件占用时拒绝回退");
        File.Move(runtime, runtime + ".file");
        Directory.CreateDirectory(runtime);
        check(RuntimeLayout.CoreAssembly(application) == null, "受管目录存在但指针缺失时使用原版");
        Directory.CreateDirectory(pointer);
        reject(() => RuntimeLayout.CoreAssembly(application), "指针不能是目录");
        Directory.Move(pointer, pointer + ".directory");

        string current = CreateVersion(candidate);
        string executable = Path.Combine(current, "RoutingStudio.exe");
        string bridge = Path.Combine(current, "bridge");
        string core = Path.Combine(bridge, "RoutingBridge.dll");
        foreach (string invalid in new[] { "3.8-0123456789ABCDEF", "3..0-0123456789ABCDEF", "3.A.0-0123456789ABCDEF",
            "3.8.0.1-0123456789ABCDEF", "３.8.0-0123456789ABCDEF", "3.8.0-0123456789ABCDE-" })
        {
            CreateVersion(invalid);
            File.WriteAllText(pointer, invalid);
            reject(() => RuntimeLayout.CoreAssembly(application), "即使目标目录存在也拒绝错误版本名 " + invalid);
        }
        foreach (string invalid in new[] { "", "\r\n", candidate.ToLowerInvariant(), candidate + "\nextra",
            candidate + new string('\n', 83) })
        {
            File.WriteAllText(pointer, invalid);
            reject(() => RuntimeLayout.CoreAssembly(application), "拒绝空指针、错误后缀、多行内容或超长指针");
        }
        File.WriteAllText(pointer, candidate, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        reject(() => RuntimeLayout.CoreAssembly(application), "拒绝 UTF-8 BOM");
        File.WriteAllText(pointer, candidate + "\r\n");
        check(RuntimeLayout.CurrentDirectory(application) == current && RuntimeLayout.CoreAssembly(application) == core,
            "从合法 ASCII 指针解析真实目录和入口");
        RuntimeLayout.VerifyCurrentDirectory(application, current);
        using (var locked = new FileStream(pointer, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try { RuntimeLayout.CoreAssembly(application); throw new InvalidOperationException("锁定指针不得回退"); }
            catch (IOException error) when ((error.HResult & 0xffff) == 32) { check(true, "显式报告指针的共享冲突"); }
        }
        if (OperatingSystem.IsWindows())
        {
            var pointerFile = new FileInfo(pointer);
            var deniedAcl = pointerFile.GetAccessControl(AccessControlSections.Access);
            byte[] originalAcl = deniedAcl.GetSecurityDescriptorBinaryForm();
            var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
            deniedAcl.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read, AccessControlType.Deny));
            try
            {
                pointerFile.SetAccessControl(deniedAcl);
                bool readDenied = false;
                try { using var probe = File.OpenRead(pointer); }
                catch (UnauthorizedAccessException) { readDenied = true; }
                if (readDenied)
                {
                    try { RuntimeLayout.CoreAssembly(application); throw new InvalidOperationException("无权读取的指针不得回退"); }
                    catch (UnauthorizedAccessException) { check(true, "显式报告指针拒绝访问"); }
                }
                else Console.WriteLine("SKIP 指针 ACL 检查，测试文件的拒读规则未生效。");
            }
            finally
            {
                // 显式标记访问规则已变更，否则 SetAccessControl 不会写回原 ACL。
                var restoredAcl = new FileSecurity();
                restoredAcl.SetSecurityDescriptorBinaryForm(originalAcl, AccessControlSections.Access);
                pointerFile.SetAccessControl(restoredAcl);
            }
            check(RuntimeLayout.CoreAssembly(application) == core, "还原 ACL 后同一个指针重新可读");
        }

        File.Move(core, core + ".file");
        reject(() => RuntimeLayout.CoreAssembly(application), "核心入口缺失时拒绝回退");
        Directory.CreateDirectory(core);
        reject(() => RuntimeLayout.VerifyCurrentDirectory(application, current), "核心入口不能是目录");
        Directory.Move(core, core + ".directory");
        File.Move(core + ".file", core);
        File.Move(executable, executable + ".file");
        Directory.CreateDirectory(executable);
        reject(() => RuntimeLayout.CoreAssembly(application), "界面入口不能是目录");
        Directory.Move(executable, executable + ".directory");
        File.Move(executable + ".file", executable);
        Directory.Move(bridge, bridge + ".directory");
        File.WriteAllText(bridge, "");
        reject(() => RuntimeLayout.CoreAssembly(application), "桥接受管目录不能是普通文件");
        File.Move(bridge, bridge + ".file");
        Directory.Move(bridge + ".directory", bridge);
        Directory.Move(versions, versions + ".directory");
        File.WriteAllText(versions, "");
        reject(() => RuntimeLayout.CoreAssembly(application), "版本受管目录不能是普通文件");
        File.Move(versions, versions + ".file");
        Directory.Move(versions + ".directory", versions);

        File.Move(pointer, pointer + ".file");
        try { File.CreateSymbolicLink(pointer, pointer + ".file"); }
        catch (IOException error) when ((error.HResult & 0xffff) == 1314)
        {
            Console.WriteLine("SKIP 指针链接检查，当前用户没有创建符号链接的权限。");
            return;
        }
        reject(() => RuntimeLayout.CurrentDirectory(application), "拒绝指向普通文件的指针链接");
        File.Move(pointer + ".file", pointer + ".moved");
        reject(() => RuntimeLayout.CurrentDirectory(application), "悬空指针链接不得回退");

        Directory.Move(runtime, runtime + ".moved");
        Directory.CreateSymbolicLink(runtime, runtime + ".missing");
        reject(() => RuntimeLayout.CurrentDirectory(application), "受管目录是悬空链接时不得回退");
    }

    private static void VerifyRuntimePointerRecovery(Action<bool, string> check)
    {
        string application = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "runtime-pointer")).FullName;
        var updates = new DesktopUpdate(application, "3.7.0", true);
        try
        {
            const string candidate = "3.8.0-0123456789ABCDEF";
            string pointer = RuntimeLayout.Pointer(application);
            Directory.CreateDirectory(Path.Combine(application, ".runtime", "versions", candidate));
            WorkspaceSettings.WriteText(pointer, candidate);
            updates.CompleteStartupAsync().GetAwaiter().GetResult();
            check(updates.RecoveryBlocked && !updates.Automatic, "运行过程中出现指向另一版本的指针应阻止后续更新");
            updates.RecheckRecoveryAsync().GetAwaiter().GetResult();
            check(updates.RecoveryBlocked && updates.State.status == "error", "即使没有遗留暂存，实际指针错误也不得解除恢复阻塞");
            UpdateFiles.Recycle(pointer);
            var recheck = updates.RecheckRecoveryAsync();
            check(updates.RecoveryBlocked || recheck.IsCompleted, "重验结束前不能提前放行代理启动");
            recheck.GetAwaiter().GetResult();
            check(!updates.RecoveryBlocked && updates.State.status == "idle", "运行版本和指针一致后可以解除恢复阻塞");
        }
        finally { updates.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    private static void VerifyConcurrentPlanSnapshots(Action<bool, string> check, Action<Action, string> reject)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "update-plan-snapshot.json");
        var plan = new DesktopUpdatePlan { Phase = new string('a', 10000) };
        WorkspaceSettings.Write(path, plan);
        using var start = new ManualResetEventSlim();
        var writer = Task.Run(() =>
        {
            start.Wait();
            for (int i = 0; i < 200; i++) WorkspaceSettings.Write(path, plan);
        });
        int reads = 0;
        start.Set();
        while (!writer.IsCompleted || reads < 1000)
        {
            var snapshot = UpdateFiles.ReadPlanSnapshot(path);
            if (snapshot.Phase != plan.Phase) throw new InvalidOperationException("更新快照不完整。");
            reads++;
        }
        writer.GetAwaiter().GetResult();
        check(true, "真实并发替换期间只读取完整更新快照");

        using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try { UpdateFiles.ReadPlanSnapshot(path); throw new InvalidOperationException("持续锁定应失败。"); }
            catch (IOException error) when ((error.HResult & 0xffff) == 32)
            { check(timer.Elapsed >= TimeSpan.FromMilliseconds(500) && timer.Elapsed < TimeSpan.FromSeconds(3), "持续占用在预算内明确失败"); }
        }
        File.WriteAllText(path, "{broken", Encoding.UTF8);
        reject(() => UpdateFiles.ReadPlanSnapshot(path), "损坏的更新 JSON 不作为替换窗口重试");
        File.WriteAllText(path, "null", Encoding.UTF8);
        reject(() => UpdateFiles.ReadPlanSnapshot(path), "空更新记录不能读取成功");
        reject(() => UpdateFiles.ReadPlanSnapshot(AppContext.BaseDirectory), "更新记录不能是目录");
    }

    // 仅由发行 CI 传入真实构建的 MSI；此检查只读展开，不启动安装器或写入网络。
    internal static void VerifyReleasePackage(string installer, string emptyDestination, string version)
    {
        var files = WindowsUpdatePackage.Extract(installer, emptyDestination, DesktopUpdate.ParseVersion(version), CancellationToken.None);
        WindowsUpdatePackage.AssertLayout(files.Select(file => file.Path).ToArray());
        if (files.Any(file => file.Path.Contains("workspace", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("发行包携带了工作区。");
        foreach (var file in files) UpdateFiles.VerifyHash(UpdateFiles.Child(emptyDestination, file.Path), file.Hash);

        string stage = Directory.GetParent(emptyDestination)!.FullName;
        if (Path.GetFileName(emptyDestination) != "payload")
            throw new InvalidDataException("实际 MSI 回归需要独立 stage/payload 目录。");
        string old = Directory.CreateDirectory(Path.Combine(stage, "old")).FullName;
        string candidate = Directory.CreateDirectory(Path.Combine(stage, "candidate")).FullName;
        foreach (var file in files)
        {
            string copy = UpdateFiles.Child(old, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(UpdateFiles.Child(emptyDestination, file.Path), copy);
        }
        string obsolete = "bridge/Obsolete.Runtime.dll";
        byte[] obsoleteBytes = Encoding.UTF8.GetBytes("以前版本已登记的运行文件，仅用于验证清单更新。");
        File.WriteAllBytes(UpdateFiles.Child(old, obsolete), obsoleteBytes);
        string obsoleteHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(obsoleteBytes)).ToLowerInvariant();
        var manifest = files.Select(file => file.Hash + "  " + file.Path)
            .Append(obsoleteHash + "  " + obsolete);
        File.WriteAllLines(Path.Combine(old, "SHA256SUMS"), manifest, new UTF8Encoding(false));
        byte[] unknown = Encoding.UTF8.GetBytes("用户自行保存在目录中的 DLL，不能按扩展名删除。");
        File.WriteAllBytes(Path.Combine(old, "bridge", "user-helper.dll"), unknown);
        string workspace = Directory.CreateDirectory(Path.Combine(old, "bridge", "workspace")).FullName;
        File.WriteAllText(Path.Combine(workspace, "rules.json"), "{\"user\":\"preserve\"}", new UTF8Encoding(false));
        Directory.CreateDirectory(Path.Combine(old, "user-empty-directory"));
        DesktopUpdate.CopyPortableCandidate(new DesktopUpdatePlan { Target = old, Stage = stage, Files = files }, candidate);
        if (File.Exists(UpdateFiles.Child(candidate, obsolete)) ||
            !File.ReadAllBytes(Path.Combine(candidate, "bridge", "user-helper.dll")).SequenceEqual(unknown) ||
            File.ReadAllText(Path.Combine(candidate, "bridge", "workspace", "rules.json"), Encoding.UTF8) != "{\"user\":\"preserve\"}" ||
            !Directory.Exists(Path.Combine(candidate, "user-empty-directory")) ||
            File.ReadAllText(Path.Combine(candidate, "SHA256SUMS"), Encoding.UTF8).Contains("user-helper.dll", StringComparison.Ordinal))
            throw new InvalidOperationException("便携更新未精确保留用户内容或移除旧运行文件。");
    }
}
