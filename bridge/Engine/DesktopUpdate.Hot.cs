using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace RoutingStudio;

internal sealed partial class DesktopUpdate
{
    private sealed record UiHandoff(DesktopUpdatePlan Plan, string Directory, Process Process, int PreviousProcessId,
        Action CommitCore, TaskCompletionSource Confirmation);
    private sealed record UiProcess(int Id, long Started)
    {
        internal bool IsAlive => UpdateFiles.ProcessAlive(Id, Started);
    }
    private sealed record CommittedUi(string Nonce, UiProcess Successor, int PreviousProcessId);
    private sealed record RuntimeVersionOwner(string Target, string Version, string Nonce);

    private UiHandoff handoff;
    private CommittedUi committedUi;
    private string runtimeDirectory;
    private string abandonedHotDirectory;
    private UiProcess abandonedHotProcess;
    internal int ActiveUiProcessId => committedUi?.Successor.IsAlive == true ? committedUi.Successor.Id : 0;
    internal int ReplacedUiProcessId => ActiveUiProcessId == 0 ? 0 : committedUi.PreviousProcessId;
    internal bool InstallingHot => handoff != null || State.status == "applying";

    internal void RequireRuntimeClose(string ownerImage)
    {
        if (InstallingHot) throw new InvalidDataException("新版界面正在确认，请稍后退出。");
        if (ownerImage == null) throw new InvalidDataException("无法核对退出请求的进程归属。");
        // 新版仍在接管时，旧界面只能分离连接；若新版退出，仍在运行的旧界面可以正常关闭。
        if (ActiveUiProcessId != 0 &&
            string.Equals(Path.GetFileName(ownerImage), "RoutingStudio.exe", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(ownerImage, Path.Combine(runtimeDirectory, "RoutingStudio.exe"),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("此界面已被替换，请在当前版本界面退出工作台。");
    }

    internal void InstallHot(DesktopWorkspace workspace, int uiProcessId)
    {
        if (Busy || prepared == null || !State.ready)
            throw new InvalidDataException("请先下载并校验更新。");
        using var ui = Process.GetProcessById(uiProcessId);
        string executable = ui.MainModule?.FileName;
        RuntimeLayout.VerifyCurrentDirectory(application, runtimeDirectory);
        if (!string.Equals(executable, Path.Combine(runtimeDirectory ?? application, "RoutingStudio.exe"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新发起程序不属于当前运行版本。");
        cancellation?.Dispose();
        cancellation = new();
        operation = InstallHotAsync(workspace, uiProcessId, cancellation.Token);
    }

    private async Task InstallHotAsync(DesktopWorkspace workspace, int previousProcessId, CancellationToken cancellation)
    {
        string destination = null;
        UiProcess candidate = null;
        bool committed = false, destinationCreated = false;
        try
        {
            var plan = await CheckAsync(download: false, cancellation, installing: true);
            if (plan == null) return;
            destination = Path.Combine(application, ".runtime", "versions", plan.Version + "-" + plan.Nonce[..16]);
            await Task.Run(() =>
            {
                UpdateFiles.VerifyPayload(plan);
                if (Directory.Exists(destination)) throw new InvalidDataException("候选版本目录已存在，请重新下载更新。");
                Directory.CreateDirectory(destination);
                destinationCreated = true;
                UpdateFiles.RegularDirectory(destination);
                UpdateFiles.Protect(destination);
                WorkspaceSettings.Write(Path.Combine(destination, ".routingstudio-runtime.json"),
                    new RuntimeVersionOwner(application, plan.Version, plan.Nonce));
                foreach (var entry in plan.Files)
                {
                    cancellation.ThrowIfCancellationRequested();
                    string source = Path.Combine(plan.Stage, "payload", entry.Path);
                    string target = Path.Combine(destination, entry.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(source, target, overwrite: false);
                    UpdateFiles.VerifyHash(target, entry.Hash);
                }
            }, cancellation);
            string core = UpdateFiles.RegularFile(Path.Combine(destination, "bridge", "RoutingBridge.dll"));
            Action commit = await workspace.PrepareCoreUpdateAsync(core, cancellation);
            cancellation.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(Path.Combine(destination, "RoutingStudio.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = destination
            };
            start.ArgumentList.Add("--runtime-root");
            start.ArgumentList.Add(application);
            start.ArgumentList.Add("--update-nonce");
            start.ArgumentList.Add(plan.Nonce);
            using var process = Process.Start(start) ?? throw new IOException("新版界面未能启动。");
            candidate = new(process.Id, process.StartTime.ToUniversalTime().Ticks);
            var pending = new UiHandoff(plan, destination, process, previousProcessId, commit,
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            handoff = pending;
            try
            {
                await WaitForUiConfirmationAsync(pending, cancellation);
                committed = true;
            }
            finally
            {
                handoff = null;
                if (!committed && !process.HasExited)
                {
                    // 只结束候选窗口，连接代理随标准输入关闭自行退出。
                    process.Kill();
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            string stage = prepared;
            prepared = null;
            await Task.Run(() => UpdateFiles.Recycle(stage));
            await CleanupRetiredRuntimesAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            State = State with { status = "ready", ready = true, error = "已取消热更新，当前界面与连接继续运行。" };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            InvalidOperationException or ArgumentException or Win32Exception or TimeoutException or OperationCanceledException or
            System.Reflection.ReflectionTypeLoadException or TypeLoadException or MissingMethodException or BadImageFormatException)
        {
            string stage = prepared;
            prepared = null;
            State = State with { status = "error", ready = false,
                error = committed ? "新版已生效，更新暂存尚未回收。" :
                    "热更新未完成，当前界面与连接继续运行。请重新下载后重试。" };
            if (stage != null)
            {
                try { await Task.Run(() => UpdateFiles.Recycle(stage)); }
                catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
                {
                    State = State with { error = "热更新未完成，原下载暂存未能回收。请重新下载后重试。" };
                }
            }
        }
        finally
        {
            if (!committed && destinationCreated && Directory.Exists(destination))
            {
                try
                {
                    RuntimeLayout.VerifyCurrentDirectory(application, runtimeDirectory);
                    if (candidate?.IsAlive == true)
                        throw new InvalidDataException("新版候选界面仍未退出。");
                    await Task.Run(() => UpdateFiles.Recycle(destination));
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
                {
                    abandonedHotDirectory = destination;
                    abandonedHotProcess = candidate;
                    recoveryBlocked = true;
                    State = State with { status = "error", automatic = false, ready = false,
                        error = "更新目录或版本指针尚未确认恢复，文件已保留，当前连接继续运行。" };
                }
            }
        }
    }

    private async Task CleanupRetiredRuntimesAsync()
    {
        string versions = Path.Combine(application, ".runtime", "versions");
        if (!Directory.Exists(versions)) return;
        UpdateFiles.RegularDirectory(versions);
        foreach (string directory in Directory.EnumerateDirectories(versions))
        {
            if (string.Equals(directory, runtimeDirectory, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(directory, abandonedHotDirectory, StringComparison.OrdinalIgnoreCase)) continue;
            string marker = Path.Combine(directory, ".routingstudio-runtime.json");
            // 只回收本程序登记的版本，不碰未登记的用户目录或历史手工文件。
            if (!File.Exists(marker)) continue;
            var owner = WorkspaceSettings.Read<RuntimeVersionOwner>(UpdateFiles.RegularFile(marker),
                FileShare.Read | FileShare.Delete);
            if (owner?.Target != application || owner.Nonce == null ||
                !System.Text.RegularExpressions.Regex.IsMatch(owner.Nonce, @"\A[A-F0-9]{64}\z") ||
                Path.GetFileName(directory) != owner.Version + "-" + owner.Nonce[..16])
                throw new InvalidDataException("旧运行版本的归属记录不符，文件已保留。");
            if (RuntimeDirectoryInUse(directory)) continue;
            await Task.Run(() => UpdateFiles.Recycle(directory));
        }
    }

    private static bool RuntimeDirectoryInUse(string directory)
    {
        string prefix = directory + Path.DirectorySeparatorChar;
        using var currentProcess = Process.GetCurrentProcess();
        foreach (string name in new[] { "RoutingStudio", "RoutingBridge" })
            foreach (var process in Process.GetProcessesByName(name))
                using (process)
                {
                    try
                    {
                        if (process.SessionId != currentProcess.SessionId) continue;
                        if (!NativeProcessTree.TryReadLiveImage(process.Id, out string image) ||
                            image?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
                            return true;
                    }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    catch (Win32Exception) { return true; } // 无法核对占用时保留文件，不能猜测已退出。
                }
        return false;
    }

    private static async Task WaitForUiConfirmationAsync(UiHandoff pending, CancellationToken cancellation)
    {
        var confirmation = pending.Confirmation;
        // 从开始写入指针到提交核心期间，超时和取消不能提前改变事务结果。
        using var timeout = new Timer(_ =>
        {
            lock (confirmation) confirmation.TrySetException(new TimeoutException("新版界面未及时确认。"));
        }, null, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);
        using var cancelled = cancellation.Register(() =>
        {
            lock (confirmation) confirmation.TrySetCanceled(cancellation);
        });
        using var observeExit = new CancellationTokenSource();
        Task exited = pending.Process.WaitForExitAsync(observeExit.Token);
        if (await Task.WhenAny(confirmation.Task, exited) == exited)
        {
            lock (confirmation)
                confirmation.TrySetException(new IOException("新版界面在接管前已退出。"));
        }
        await observeExit.CancelAsync();
        await confirmation.Task;
    }

    internal void ConfirmHotUpdate(string nonce, int processId)
    {
        // 回包丢失时可用同一事务重试，避免重复写指针或切换核心。
        if (committedUi is { } previous && previous.Nonce == nonce &&
            previous.Successor.Id == processId && previous.Successor.IsAlive)
            return;
        var pending = handoff ?? throw new InvalidDataException("此次界面更新确认已失效。");
        if (pending.Plan.Nonce != nonce || pending.Process.Id != processId || pending.Process.HasExited)
            throw new InvalidDataException("新版界面身份未通过核验。");
        lock (pending.Confirmation)
        {
            if (pending.Confirmation.Task.IsCompleted) throw new InvalidDataException("此次更新确认已超时或取消。");
            if (ResponsiveFlutterWindow(processId) == IntPtr.Zero)
            {
                var error = new InvalidDataException("新版窗口尚未显示或未响应，当前窗口继续运行。");
                pending.Confirmation.TrySetException(error);
                throw error;
            }
            var successor = new UiProcess(processId, pending.Process.StartTime.ToUniversalTime().Ticks);
            RuntimeLayout.VerifyCurrentDirectory(application, runtimeDirectory);
            string pointer = RuntimeLayout.Pointer(application);
            string previousName = runtimeDirectory == null ? null : Path.GetFileName(runtimeDirectory);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(pointer)!);
                WorkspaceSettings.WriteText(pointer, Path.GetFileName(pending.Directory));
                if (pending.Process.HasExited) throw new InvalidDataException("新版窗口在完成确认前已退出。");
                pending.CommitCore();
            }
            catch (Exception failure)
            {
                try
                {
                    if (previousName == null) UpdateFiles.Recycle(pointer);
                    else WorkspaceSettings.WriteText(pointer, previousName);
                }
                finally { pending.Confirmation.TrySetException(failure); }
                throw;
            }
            runtimeDirectory = pending.Directory;
            current = ParseVersion(pending.Plan.Version);
            State = State with { status = "current", currentVersion = pending.Plan.Version, ready = false, error = null };
            committedUi = new(nonce, successor, pending.PreviousProcessId);
            pending.Confirmation.TrySetResult();
        }
    }

    internal static IntPtr ResponsiveFlutterWindow(int processId)
    {
        const string flutterClass = "FLUTTER_RUNNER_WIN32_WINDOW";
        var name = new StringBuilder(flutterClass.Length + 2);
        IntPtr window = IntPtr.Zero;
        // 输入法浮层也可能是候选进程的可见顶层窗口，必须按窗口类确认 Flutter。
        EnumWindows((candidate, _) =>
        {
            GetWindowThreadProcessId(candidate, out uint owner);
            if (owner != processId || !IsWindowVisible(candidate) ||
                GetClassName(candidate, name, name.Capacity) != flutterClass.Length ||
                !string.Equals(name.ToString(), flutterClass, StringComparison.Ordinal))
                return true;
            window = candidate;
            return false;
        }, IntPtr.Zero);
        return window != IntPtr.Zero && SendMessageTimeout(window, 0, UIntPtr.Zero, IntPtr.Zero,
            2, 500, out _) != IntPtr.Zero ? window : IntPtr.Zero;
    }

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool WindowEnumerator(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(WindowEnumerator callback, IntPtr parameter);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam,
        uint flags, uint milliseconds, out UIntPtr result);
}
