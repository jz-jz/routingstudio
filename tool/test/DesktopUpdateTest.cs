using System.Text;
using System.Text.Json;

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

        string name = "RoutingStudio-3.7.0-Windows-x64.msi";
        string hash = new string('a', 64);
        Check(DesktopUpdate.ReadChecksum(Encoding.UTF8.GetBytes(hash + "  " + name + "\r\n"), name) == hash, "读取精确附件校验");
        Reject(() => DesktopUpdate.ReadChecksum(Encoding.UTF8.GetBytes(hash + "  other.msi\n"), name), "拒绝校验文件名错配");
        Reject(() => DesktopUpdate.ReadChecksum(Encoding.UTF8.GetBytes(hash + "  " + name + "\nextra"), name), "拒绝多行校验注入");

        byte[] Metadata(string tag = "v3.7.0", string download = null, bool draft = false, bool duplicate = false, long size = 1234)
        {
            string prefix = "https://github.com/jz-jz/routingstudio/releases/download/v3.7.0/";
            var asset = new { name, state = "uploaded", size, browser_download_url = download ?? prefix + name, digest = "sha256:" + hash };
            var checksum = new { name = name + ".sha256", state = "uploaded", size = 120L,
                browser_download_url = prefix + name + ".sha256", digest = (string)null };
            return JsonSerializer.SerializeToUtf8Bytes(new { tag_name = tag, draft, prerelease = false,
                assets = duplicate ? new object[] { asset, asset, checksum } : new object[] { asset, checksum } });
        }
        var release = DesktopUpdate.ReadRelease(Metadata(), new Version(3, 6, 0));
        Check(release?.Version == new Version(3, 7, 0) && release.Name == name, "接受固定仓库的正式更新");
        Check(DesktopUpdate.ReadRelease(Metadata(), new Version(3, 7, 0)) == null, "相同版本不覆盖");
        Check(DesktopUpdate.ReadRelease(Metadata(), new Version(3, 8, 0)) == null, "旧发行版不能降级");
        Reject(() => DesktopUpdate.ReadRelease(Metadata(draft: true), new Version(3, 6, 0)), "拒绝草稿更新");
        Reject(() => DesktopUpdate.ReadRelease(Metadata(duplicate: true), new Version(3, 6, 0)), "拒绝同名重复资产");
        Reject(() => DesktopUpdate.ReadRelease(Metadata(size: 536870913), new Version(3, 6, 0)), "拒绝超大资产");
        Reject(() => DesktopUpdate.ReadRelease(Metadata(download: "https://example.com/" + name), new Version(3, 6, 0)), "拒绝外部附件");
        Reject(() => DesktopUpdate.ReadRelease(Metadata(tag: null), new Version(3, 6, 0)), "拒绝缺失发行标签");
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
        Check(StartupRegistration.IsOwned("\"C:\\Apps\\RoutingStudio.exe\"", "\"C:\\Apps\\RoutingStudio.exe\""), "启动项核对完整命令");
        Check(!StartupRegistration.IsOwned("\"C:\\Other\\RoutingStudio.exe\"", "\"C:\\Apps\\RoutingStudio.exe\""), "不删除其他目录的启动项");
        Check(!StartupRegistration.IsOwned(1, "\"C:\\Apps\\RoutingStudio.exe\""), "不覆盖非字符串启动值");
        Check(StartupRegistration.ForApplication(AppContext.BaseDirectory) != null, "独立桥接和缺失主 EXE 时仍能解析所属启动项");
        return count;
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
