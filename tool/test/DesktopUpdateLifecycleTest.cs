using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace RoutingStudio;

internal static class DesktopUpdateLifecycleTest
{
    internal static async Task<int> Run(string[] args)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            throw new InvalidOperationException("真实更新事务仅在隔离托管 Windows runner 验收。");
        if (args is ["worker", var target, var package, var appPid])
            return PrepareHelper(target, package, int.Parse(appPid));
        if (args.Length < 3) throw new ArgumentException("需要新包、独立验收目录和至少一个固定旧包。");
        foreach (string baseline in args.Skip(2))
            foreach (bool installed in new[] { false, true })
                foreach (bool crash in new[] { false, true })
                    await Scenario(args[0], baseline, args[1], installed, crash);
        return 0;
    }

    private static int PrepareHelper(string target, string package, int applicationPid)
    {
        Console.Error.WriteLine("UPDATE prepare: opening application and protecting stage");
        using var application = Process.GetProcessById(applicationPid);
        string stage = UpdateFiles.NewStage(target);
        Console.WriteLine(stage);
        Console.Error.WriteLine("UPDATE prepare: extracting package");
        string payload = Directory.CreateDirectory(Path.Combine(stage, "payload")).FullName;
        Version version = DesktopUpdate.ParseVersion(Path.GetFileName(package).Split('-')[1]);
        var files = WindowsUpdatePackage.Extract(package, payload, version, CancellationToken.None);
        string name = Path.GetFileName(package);
        File.Copy(package, Path.Combine(stage, name));
        Console.Error.WriteLine("UPDATE prepare: verifying version and installation state");
        var plan = new DesktopUpdatePlan
        {
            Target = target, Stage = stage, Files = files, Version = version.ToString(3),
            PriorVersion = DesktopUpdate.ReadProductVersion(target).ToString(3), Package = name,
            PackageHash = Hash(package), PackageSize = new FileInfo(package).Length,
            Nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Phase = "armed",
            ApplicationPid = applicationPid, ApplicationStarted = application.StartTime.ToUniversalTime().Ticks,
            BridgePid = Environment.ProcessId, BridgeStarted = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks,
            Installed = WindowsUpdatePackage.IsInstalled(target)
        };
        UpdateFiles.WritePlan(plan);
        Console.Error.WriteLine("UPDATE prepare: starting helper");
        using var helper = Start(Path.Combine(payload, "bridge", "RoutingBridge.exe"), "--apply-update", Path.Combine(stage, "plan.json"));
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(8))
        {
            if (helper.HasExited) throw new IOException("实际更新助手未能启动。");
            if (DesktopUpdate.HelperAcknowledged(UpdateFiles.ReadPlan(stage), stage, plan.Nonce,
                helper.Id, helper.StartTime.ToUniversalTime().Ticks))
            {
                Console.Error.WriteLine("UPDATE prepare: helper acknowledged");
                return 0;
            }
            Thread.Sleep(50);
        }
        throw new TimeoutException("实际更新助手未确认启动。");
    }

    private static async Task Scenario(string package, string baseline, string root, bool installed, bool crash)
    {
        string label = (installed ? "installed" : "portable") + (crash ? "-rollback" : "-commit");
        Version baselineVersion = DesktopUpdate.ParseVersion(Path.GetFileName(baseline).Split('-')[1]);
        Version releaseVersion = DesktopUpdate.ParseVersion(Path.GetFileName(package).Split('-')[1]);
        Console.WriteLine($"RUN  {baselineVersion.ToString(3)} → {releaseVersion.ToString(3)} {label}");
        string scenario = Directory.CreateDirectory(Path.Combine(root, baselineVersion.ToString(3), label)).FullName;
        string target = Directory.CreateDirectory(Path.Combine(scenario, "app")).FullName;
        string updateStage = null;
        Process old = null;
        Process worker = null;
        try
        {
            if (installed) WindowsUpdatePackage.Install(baseline, target);
            else
            {
                try { WindowsUpdatePackage.Extract(baseline, target, baselineVersion, CancellationToken.None); }
                catch (InvalidDataException error) when (baselineVersion == new Version(3, 6, 0) &&
                    error.Message == "更新桥接版本不符。" && DesktopUpdate.ReadProductVersion(target) == baselineVersion &&
                    FileVersionInfo.GetVersionInfo(Path.Combine(target, "bridge", "RoutingBridge.exe")).ProductVersion!.StartsWith("1.0.0", StringComparison.Ordinal))
                {
                    // 固定旧版包已按公开散列核验；仅旧 bridge 元数据缺失，不放宽生产更新入口。
                }
            }
            if (DesktopUpdate.ReadProductVersion(target) != baselineVersion)
                throw new IOException($"验收基线不是实际 {baselineVersion.ToString(3)} 程序。");
            WriteManifest(target);
            string workspace = Directory.CreateDirectory(Path.Combine(target, "bridge", "workspace")).FullName;
            const string settings = "{\"DefaultPort\":0,\"Applications\":{},\"CaptureMode\":\"manual\"}";
            File.WriteAllText(Path.Combine(workspace, "workspace.json"), settings, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(target, "user-preserve.txt"), "保留用户内容", new UTF8Encoding(false));
            old = Start(Path.Combine(target, "RoutingStudio.exe"));
            await WaitWindow(old);
            worker = StartWorker(target, package, old.Id);
            updateStage = await worker.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            if (worker.ExitCode != 0 || string.IsNullOrEmpty(updateStage)) throw new IOException("更新准备工作进程失败。");
            var armed = UpdateFiles.ReadPlan(updateStage);
            using var helper = Process.GetProcessById(armed.HelperPid);
            // 助手由工作进程启动，须在其退出前持有句柄，才能可靠读取退出码。
            _ = helper.SafeHandle;
            IntPtr oldWindow = await WaitWindow(old);
            if (!PostMessage(oldWindow, 0x0010, IntPtr.Zero, IntPtr.Zero))
                throw new IOException("无法请求旧窗口正常退出。");
            Console.WriteLine($"UPDATE 已向旧版 Flutter 窗口发送关闭消息，基线={baselineVersion.ToString(3)}，场景={label}");
            try { await old.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (TimeoutException error)
            {
                throw new TimeoutException($"旧版 Flutter 窗口未正常退出，基线={baselineVersion.ToString(3)}，场景={label}。", error);
            }
            bool crashed = false;
            var deadline = Stopwatch.StartNew();
            while (!helper.HasExited && deadline.Elapsed < TimeSpan.FromSeconds(150))
            {
                if (crash && !crashed)
                {
                    foreach (var process in TargetProcesses(target, "RoutingStudio"))
                    {
                        using (process)
                        {
                            if (process.Id == old.Id) continue;
                            // 模拟界面崩溃，由更新助手负责回收本轮桥接和网络宿主。
                            process.Kill();
                            await process.WaitForExitAsync();
                            crashed = true;
                        }
                    }
                }
                await Task.Delay(20);
            }
            if (!helper.HasExited) throw new TimeoutException("真实更新事务未在验收期限内结束。");
            if (crash && (!crashed || helper.ExitCode != 1) || !crash && helper.ExitCode != 0)
                throw new IOException($"更新助手提交/回滚结果不符，退出码={helper.ExitCode}，阶段={ReadUpdateStatus(updateStage)}。");
            Version expected = crash ? baselineVersion : releaseVersion;
            Version actual = DesktopUpdate.ReadProductVersion(target);
            bool settingsMatch = File.ReadAllText(Path.Combine(workspace, "workspace.json"), Encoding.UTF8) == settings;
            bool userMatch = File.ReadAllText(Path.Combine(target, "user-preserve.txt"), Encoding.UTF8) == "保留用户内容";
            if (actual != expected || !settingsMatch || !userMatch)
            {
                throw new IOException($"{label}：版本={actual}/{expected}，设置一致={settingsMatch}，用户文件一致={userMatch}，阶段={ReadUpdateStatus(updateStage)}。");
            }
            await WaitTargetWindow(target);
            Console.WriteLine("PASS " + label + "：实际 GUI 启动确认、版本、工作区与未知文件保留");
        }
        finally
        {
            if (worker != null)
            {
                if (!worker.HasExited) { worker.Kill(true); worker.WaitForExit(10000); }
                worker.Dispose();
            }
            if (updateStage != null && File.Exists(Path.Combine(updateStage, "plan.json")))
            {
                var pending = UpdateFiles.ReadPlan(updateStage);
                if (old is { HasExited: false } && pending.Phase == "armed")
                {
                    // 旧窗口尚在时助手不具备替换条件；先终止本轮助手，再关闭旧窗口，避免清理竞态。
                    foreach (var helper in TargetProcesses(Path.Combine(updateStage, "payload", "bridge"), "RoutingBridge"))
                        using (helper)
                        {
                            if (!helper.HasExited) helper.Kill(true);
                            if (!helper.WaitForExit(10000)) throw new IOException("本轮准备助手未退出，保留验收目录。");
                        }
                }
            }
            foreach (var process in TargetProcesses(target, "RoutingStudio"))
                using (process)
                {
                    if (!process.HasExited)
                    {
                        IntPtr window = DesktopUpdate.ResponsiveFlutterWindow(process.Id);
                        if (window != IntPtr.Zero) PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero);
                    }
                    if (!process.WaitForExit(15000)) { process.Kill(true); process.WaitForExit(10000); }
                }
            old?.Dispose();
            if (updateStage != null && Directory.Exists(updateStage))
            {
                if (File.Exists(Path.Combine(updateStage, "plan.json")))
                {
                    var plan = UpdateFiles.ReadPlan(updateStage);
                    if (UpdateFiles.ProcessAlive(plan.HelperPid, plan.HelperStarted))
                        throw new IOException("更新助手仍活跃，保留事务供恢复。");
                    if (plan.Backup != null && Directory.Exists(plan.Backup)) UpdateFiles.Recycle(plan.Backup);
                }
                UpdateFiles.Recycle(updateStage);
            }
            if (installed)
            {
                Uninstall(package);
                Uninstall(baseline);
            }
        }
    }

    private static string ReadUpdateStatus(string stage)
    {
        var result = File.Exists(Path.Combine(stage, "plan.json")) ? UpdateFiles.ReadPlan(stage) : null;
        return $"{result?.Phase ?? "cleaned"}/{result?.Failure ?? "none"}";
    }

    private static Process Start(string executable, params string[] args)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false,
            CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable)! };
        foreach (string argument in args) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("无法启动验收进程。");
    }

    private static Process StartWorker(string target, string package, int pid)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "worker", target, package, pid.ToString() })
            start.ArgumentList.Add(argument);
        var process = Process.Start(start) ?? throw new IOException("无法启动更新准备验收。");
        _ = process.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError());
        return process;
    }

    private static Process[] TargetProcesses(string target, string name)
    {
        var matches = new List<Process>();
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                if (!process.HasExited && string.Equals(process.MainModule?.FileName, Path.Combine(target, name + ".exe"),
                    StringComparison.OrdinalIgnoreCase)) { matches.Add(process); continue; }
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode is 87 or 299 || process.HasExited) { }
            process.Dispose();
        }
        return matches.ToArray();
    }

    private static async Task<IntPtr> WaitWindow(Process process)
    {
        var clock = Stopwatch.StartNew();
        while (!process.HasExited && clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            IntPtr window = DesktopUpdate.ResponsiveFlutterWindow(process.Id);
            if (window != IntPtr.Zero) return window;
            await Task.Delay(50);
        }
        throw new IOException("真实工作台未能打开窗口。");
    }

    private static async Task WaitTargetWindow(string target)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            foreach (var process in TargetProcesses(target, "RoutingStudio"))
                using (process)
                    if (!process.HasExited && DesktopUpdate.ResponsiveFlutterWindow(process.Id) != IntPtr.Zero) return;
            await Task.Delay(50);
        }
        throw new IOException("更新后未重新打开预期版本的工作台。");
    }

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
    }

    private static void WriteManifest(string target) => File.WriteAllLines(Path.Combine(target, "SHA256SUMS"),
        Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Select(path =>
            Hash(path) + "  " + Path.GetRelativePath(target, path).Replace('\\', '/')).ToArray(), new UTF8Encoding(false));

    private static void Uninstall(string package)
    {
        using var process = Start(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), "/x", package, "/qn", "/norestart");
        if (!process.WaitForExit(90000) || process.ExitCode is not (0 or 1605))
            throw new IOException("更新验收安装项未能正常卸载。");
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
