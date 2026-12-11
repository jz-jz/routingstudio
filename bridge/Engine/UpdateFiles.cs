using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;

namespace RoutingStudio;

internal static class UpdateFiles
{
    internal static string StagingRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RoutingStudio.Updates");

    internal static string ApplicationId(string application) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(application.ToUpperInvariant()))).ToLowerInvariant()[..16];

    internal static string NewStage(string application)
    {
        Directory.CreateDirectory(StagingRoot);
        RegularDirectory(StagingRoot);
        string path = Path.Combine(StagingRoot, ApplicationId(application) + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        try
        {
            Protect(path);
            WorkspaceSettings.Write(Path.Combine(path, "owner.json"), new UpdateStageOwner(application,
                Environment.ProcessId, Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks));
            return path;
        }
        catch
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Recycle(path);
            throw;
        }
    }

    internal static void Protect(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("更新目录保护仅支持 Windows。");
        // 高权限工作台下载的可执行内容不能由同用户的中完整性进程改写。
        using var identity = WindowsIdentity.GetCurrent();
        bool high = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        string label = high ? "HI" : "ME";
        string user = identity.User?.Value ?? throw new InvalidDataException("无法确认更新目录所属用户。");
        string security = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;" + user +
            ")S:(ML;OICI;NW;;;" + label + ")";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(security, 1,
                out IntPtr descriptor, out _))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (!SetFileSecurity(path, 0x80000014, descriptor)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { LocalFree(descriptor); }
    }

    internal static string Child(string root, string relative)
    {
        if (string.IsNullOrEmpty(relative) || relative.Contains('\\') || relative.StartsWith('/') ||
            relative.Split('/').Any(part => part.Length == 0 || part is "." or ".." ||
                part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Regex.IsMatch(part, @"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|\z)", RegexOptions.IgnoreCase)))
            throw new InvalidDataException("更新包包含无效路径。");
        string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string result = Path.GetFullPath(Path.Combine(parent, relative.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar;
        if (!result.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新包路径越界。");
        return result;
    }

    internal static string RegularDirectory(string path) => Regular(path, true);
    internal static string RegularFile(string path) => Regular(path, false);

    private static string Regular(string path, bool directory)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        FileSystemInfo item = directory ? new DirectoryInfo(full) : new FileInfo(full);
        if (!item.Exists || item.Attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new InvalidDataException("更新路径不存在或类型不符。");
        for (FileSystemInfo entry = item; entry != null;
            entry = entry is DirectoryInfo dir ? dir.Parent : ((FileInfo)entry).Directory)
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("更新路径不能经过重解析点。");
        return full;
    }

    internal static void RegularTree(string path)
    {
        RegularDirectory(path);
        foreach (string entry in Directory.EnumerateFileSystemEntries(path))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("更新目录中存在文件系统链接。");
            if ((attributes & FileAttributes.Directory) != 0) RegularTree(entry);
            else RegularFile(entry);
        }
    }

    internal static void VerifyHash(string path, string expected)
    {
        RegularFile(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        string actual = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actual), Encoding.ASCII.GetBytes(expected)))
            throw new InvalidDataException("更新文件 SHA-256 校验失败。");
    }

    internal static bool ProcessAlive(int pid, long started, string executable = null)
    {
        if (pid <= 0 || started <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            try
            {
                if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != started) return false;
                if (executable != null && !string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("更新助手进程归属不符。");
                return true;
            }
            catch (InvalidOperationException) when (process.HasExited) { return false; }
        }
        catch (ArgumentException) { return false; }
    }

    internal static void VerifyInstalledPayload(DesktopUpdatePlan plan)
    {
        RegularTree(plan.Target);
        WindowsUpdatePackage.AssertLayout(plan.Files.Select(file => file.Path).ToArray());
        foreach (var file in plan.Files)
        {
            string path = Child(plan.Target, file.Path);
            if (new FileInfo(path).Length != file.Size) throw new InvalidDataException("更新后的运行文件大小不符。");
            VerifyHash(path, file.Hash);
        }
    }

    internal static void VerifyPayload(DesktopUpdatePlan plan)
    {
        string payload = Path.Combine(plan.Stage, "payload");
        RegularTree(payload);
        WindowsUpdatePackage.AssertLayout(plan.Files.Select(file => file.Path).ToArray());
        var expected = new HashSet<string>(plan.Files.Select(file => file.Path), StringComparer.OrdinalIgnoreCase);
        var actual = Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(payload, file).Replace('\\', '/')).ToArray();
        if (actual.Length != expected.Count || actual.Any(file => !expected.Contains(file)))
            throw new InvalidDataException("更新运行文件清单不符。");
        foreach (var file in plan.Files)
        {
            string path = Child(payload, file.Path);
            if (new FileInfo(path).Length != file.Size) throw new InvalidDataException("更新运行文件大小不符。");
            VerifyHash(path, file.Hash);
        }
    }

    internal static void WritePlan(DesktopUpdatePlan plan) =>
        WorkspaceSettings.Write(Path.Combine(RegularDirectory(plan.Stage), "plan.json"), plan);

    internal static void MovePortableDirectory(string source, string destination)
    {
        const int SharingViolation = unchecked((int)0x80070020);
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (IOException error) when (error.HResult == SharingViolation &&
                deadline.Elapsed < TimeSpan.FromSeconds(5))
            {
                // 候选进程退出后仍可能有短暂共享占用，等文件系统释放后再交换目录。
                Thread.Sleep(50);
            }
        }
    }

    internal static DesktopUpdatePlan ReadPlan(string stage)
    {
        stage = RegularDirectory(stage);
        string root = RegularDirectory(StagingRoot);
        if (!string.Equals(Directory.GetParent(stage)?.FullName, root, StringComparison.OrdinalIgnoreCase) ||
            !Regex.IsMatch(Path.GetFileName(stage), @"\A[a-f0-9]{48}\z"))
            throw new InvalidDataException("更新事务不在受管目录内。");
        var plan = ReadPlanSnapshot(Path.Combine(stage, "plan.json"));
        if (plan.Stage != stage || plan.Files == null || plan.Files.Length is < 20 or > 2000 ||
            plan.Target == null || plan.PackageHash == null || plan.Nonce == null ||
            !Regex.IsMatch(plan.Nonce, @"\A[A-F0-9]{64}\z") ||
            !Regex.IsMatch(plan.PackageHash, @"\A[a-f0-9]{64}\z") ||
            plan.Package != "RoutingStudio-" + DesktopUpdate.ParseVersion(plan.Version).ToString(3) + "-Windows-x64.msi" ||
            plan.PackageSize is <= 0 or > 536870912)
            throw new InvalidDataException("更新事务记录格式无效。");
        plan.Target = Path.GetFullPath(plan.Target).TrimEnd(Path.DirectorySeparatorChar);
        if (!Path.GetFileName(stage).StartsWith(ApplicationId(plan.Target), StringComparison.Ordinal))
            throw new InvalidDataException("更新暂存与目标归属不符。");
        string targetParent = Directory.GetParent(plan.Target)?.FullName
            ?? throw new InvalidDataException("更新目标不能是磁盘根目录。");
        string expectedBackup = Path.Combine(RegularDirectory(targetParent),
            ".routingstudio-update-" + plan.Nonce[..16] + ".old");
        if (Directory.Exists(plan.Target)) RegularDirectory(plan.Target);
        else if (plan.Backup != expectedBackup || !Directory.Exists(expectedBackup) ||
            DesktopUpdate.ReadProductVersion(RegularDirectory(expectedBackup)) != DesktopUpdate.ParseVersion(plan.PriorVersion))
            throw new InvalidDataException("缺失更新目标且无法确认属于该事务的旧版备份。");
        if (plan.Target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            root.StartsWith(plan.Target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新目标与暂存目录不能包含彼此。");
        if (plan.Backup != null)
        {
            string expected = Path.Combine(Directory.GetParent(plan.Target)!.FullName,
                ".routingstudio-update-" + plan.Nonce[..16] + ".old");
            if (plan.Backup != expected) throw new InvalidDataException("更新备份路径无效。");
        }
        return plan;
    }

    internal static DesktopUpdatePlan ReadPlanSnapshot(string path)
    {
        // ReplaceFile 的短暂共享冲突或名称切换只重读快照；格式和事务校验不参与重试。
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException("更新事务记录必须是普通文件。");
                return WorkspaceSettings.Read<DesktopUpdatePlan>(path, FileShare.Read | FileShare.Delete)
                    ?? throw new InvalidDataException("更新事务记录为空。");
            }
            catch (IOException error) when (deadline.Elapsed < TimeSpan.FromMilliseconds(500) &&
                (error is FileNotFoundException || (error.HResult & 0xffff) is 32 or 33))
            {
                Thread.Sleep(10);
            }
        }
    }

    internal static async Task WaitForProcess(int pid, long started, TimeSpan timeout)
    {
        if (pid <= 0 || started <= 0) throw new InvalidDataException("更新进程身份无效。");
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (process)
        {
            try
            {
                if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != started) return;
            }
            catch (InvalidOperationException) when (process.HasExited) { return; }
            using var cancellation = new CancellationTokenSource(timeout);
            try { await process.WaitForExitAsync(cancellation.Token); }
            catch (OperationCanceledException) { throw new TimeoutException("工作台仍在退出，更新没有提交。"); }
        }
    }

    internal static void Recycle(string path)
    {
        bool directory = Directory.Exists(path);
        if (!directory && !File.Exists(path)) return;
        string full = directory ? RegularDirectory(path) : RegularFile(path);
        if (directory) RegularTree(full);
        var request = new ShellFileOperation
        {
            Operation = 3, From = full + '\0' + '\0',
            Flags = 0x0040 | 0x0010 | 0x0400 | 0x0004
        };
        int result = SHFileOperation(ref request);
        if (result != 0 || request.Aborted)
            throw new IOException("更新文件未能移入回收站，已保留原文件。");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileOperation
    {
        internal IntPtr Window;
        internal uint Operation;
        [MarshalAs(UnmanagedType.LPWStr)] internal string From;
        [MarshalAs(UnmanagedType.LPWStr)] internal string To;
        internal ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] internal bool Aborted;
        internal IntPtr Mappings;
        [MarshalAs(UnmanagedType.LPWStr)] internal string ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShellFileOperation operation);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text, uint revision,
        out IntPtr descriptor, out uint size);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileSecurity(string path, uint information, IntPtr descriptor);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr value);
}

internal sealed record UpdateStageOwner(string Target, int Pid, long Started);
