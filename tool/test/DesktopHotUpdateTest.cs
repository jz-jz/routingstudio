using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace RoutingStudio;

internal sealed partial class DesktopUpdate
{
    private static readonly HotWindowProcedure HotWindowProc = HotDefWindowProc;
    private const string CloseFixture = "ROUTINGSTUDIO_TEST_CLOSE_HANDOFF";

    internal static int RunHotUiChild(string mode)
    {
        if (mode == "close-pipe") return RunClosePipeClient();
        const string flutterClass = "FLUTTER_RUNNER_WIN32_WINDOW";
        IntPtr instance = HotGetModuleHandle(null);
        var windowClass = new HotWindowClass
        {
            Name = flutterClass, Instance = instance,
            Procedure = Marshal.GetFunctionPointerForDelegate(HotWindowProc)
        };
        if (HotRegisterClass(ref windowClass) == 0) return 2;

        bool hidden = mode is "hidden" or "hidden-with-overlay";
        uint style = 0x00cf0000u | (hidden ? 0u : 0x10000000u);
        IntPtr window = HotCreateWindow(0x08000000, flutterClass, "RoutingStudio handoff acceptance", style,
            -32000, -32000, 20, 20, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (window == IntPtr.Zero) return 3;
        IntPtr overlay = IntPtr.Zero;
        try
        {
            if (mode is "hidden-with-overlay" or "visible-with-overlay")
            {
                // 置顶的无主浮层排在 Flutter 窗口前，复现 MainWindowHandle 误选输入法浮层。
                overlay = HotCreateWindow(0x08000008, "STATIC", "RoutingStudio acceptance overlay", 0x10cf0000,
                    -32000, -32000, 20, 20, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
                if (overlay == IntPtr.Zero) return 4;
            }
            Console.WriteLine($"READY {overlay.ToInt64()}");
            if (mode == "hung") { Console.ReadLine(); return 0; }
            Task<int> completion = Task.Run(() =>
            {
                int exitCode = 0;
                if (mode == "close-owner")
                {
                    // 由界面进程实际创建连接代理，并显式转发测试命令及回复。
                    string root = Environment.GetEnvironmentVariable(CloseFixture)!;
                    using var client = StartHotChild(Path.Combine(root, "bridge", "RoutingBridge.exe"), "close-pipe", root);
                    Console.WriteLine(client.StandardOutput.ReadLine());
                    while (Console.ReadLine() is { } request)
                    {
                        client.StandardInput.WriteLine(request);
                        Console.WriteLine(client.StandardOutput.ReadLine());
                    }
                    client.StandardInput.Close();
                    client.WaitForExit();
                    exitCode = client.ExitCode;
                }
                else Console.ReadLine();
                HotPostMessage(window, 0x8001, UIntPtr.Zero, IntPtr.Zero);
                return exitCode;
            });
            while (HotGetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.Message == 0x8001) break;
                HotTranslateMessage(in message);
                HotDispatchMessage(in message);
            }
            return completion.GetAwaiter().GetResult();
        }
        finally
        {
            if (overlay != IntPtr.Zero) HotDestroyWindow(overlay);
            HotDestroyWindow(window);
        }
    }

    internal static async Task AssertHotUiLifecycleAsync()
    {
        foreach (string mode in new[] { "hidden", "hung", "visible", "exited", "hidden-with-overlay", "visible-with-overlay" })
        {
            string root = Directory.CreateTempSubdirectory("hot-ui-").FullName;
            var update = new DesktopUpdate(root, "3.8.0", automatic: false);
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true
            };
            start.ArgumentList.Add("--hot-ui-child");
            start.ArgumentList.Add(mode);
            using var candidate = Process.Start(start) ?? throw new IOException("候选窗口测试进程未启动。");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                string ready = await candidate.StandardOutput.ReadLineAsync(deadline.Token);
                if (ready == null || !ready.StartsWith("READY ", StringComparison.Ordinal) ||
                    !long.TryParse(ready.AsSpan(6), out long overlay))
                    throw new IOException("候选窗口测试进程未就绪。");
                if (mode is "hidden-with-overlay" or "visible-with-overlay")
                {
                    if (overlay == 0 || candidate.MainWindowHandle.ToInt64() != overlay)
                        throw new InvalidOperationException("回归环境应让 MainWindowHandle 先找到无主浮层。");
                }
                string nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                string destination = Directory.CreateDirectory(
                    Path.Combine(root, ".runtime", "versions", "3.8.1-" + nonce[..16])).FullName;
                var plan = new DesktopUpdatePlan { Target = root, Version = "3.8.1", Nonce = nonce };
                int commits = 0;
                var pending = new UiHandoff(plan, destination, candidate, Environment.ProcessId,
                    () => commits++, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                update.handoff = pending;
                Task confirmation = WaitForUiConfirmationAsync(pending, deadline.Token);
                if (mode == "exited")
                {
                    await candidate.StandardInput.WriteLineAsync("exit");
                    await candidate.WaitForExitAsync(deadline.Token);
                    await ExpectUiRejection(confirmation);
                }
                else if (mode is "hidden" or "hung" or "hidden-with-overlay")
                {
                    try
                    {
                        update.ConfirmHotUpdate(nonce, candidate.Id);
                        throw new InvalidOperationException($"未显示或无响应的 Flutter 窗口不能接管（{mode}）。");
                    }
                    catch (InvalidDataException) { }
                    await ExpectUiRejection(confirmation);
                }
                else
                {
                    update.ConfirmHotUpdate(nonce, candidate.Id);
                    await confirmation;
                    // 模拟确认回包丢失后的同事务重放，不能再次提交核心或版本指针。
                    update.ConfirmHotUpdate(nonce, candidate.Id);
                    if (commits != 1 || update.ActiveUiProcessId != candidate.Id ||
                        update.ReplacedUiProcessId != Environment.ProcessId ||
                        RuntimeLayout.CurrentDirectory(root) != destination)
                        throw new InvalidOperationException("响应窗口应只提交一次并明确旧界面身份。");
                    await candidate.StandardInput.WriteLineAsync("exit");
                    await candidate.WaitForExitAsync(deadline.Token);
                    if (update.ActiveUiProcessId != 0 || update.ReplacedUiProcessId != 0)
                        throw new InvalidOperationException("候选进程退出后不能继续要求旧窗口退出。");
                }
                if (mode is not ("visible" or "visible-with-overlay") &&
                    (commits != 0 || File.Exists(RuntimeLayout.Pointer(root)) ||
                    update.ReplacedUiProcessId != 0))
                    throw new InvalidOperationException("接管失败必须保留旧核心、指针和窗口。");
            }
            finally
            {
                if (!candidate.HasExited)
                {
                    await candidate.StandardInput.WriteLineAsync("exit");
                    try { await candidate.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
                    catch (TimeoutException) { candidate.Kill(); await candidate.WaitForExitAsync(); }
                }
            }
        }
        await AssertRetiredRuntimeCleanupAsync();
        await AssertCloseOwnershipAsync(successorExits: false);
        await AssertCloseOwnershipAsync(successorExits: true);
        Console.WriteLine("PASS 真实 Win32 子进程：隐藏窗口、无响应、确认前退出、可见接管、确认重放，以及置顶浮层下的隐藏拒绝和可见接管");
    }

    private static Process StartHotChild(string executable, string mode, string root)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add("--hot-ui-child");
        start.ArgumentList.Add(mode);
        start.Environment[CloseFixture] = root;
        return Process.Start(start) ?? throw new IOException("关闭权限测试子进程未启动。");
    }

    private static int RunClosePipeClient()
    {
        string root = Environment.GetEnvironmentVariable(CloseFixture)!;
        using var pipe = new NamedPipeClientStream(".", RuntimePipe.Name(Path.Combine(root, "workspace.json")),
            PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        pipe.Connect(5000);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, leaveOpen: true);
        Console.WriteLine("PIPE");
        while (Console.ReadLine() is { } request)
        {
            writer.WriteLine(request);
            Console.WriteLine(reader.ReadLine() ?? throw new IOException("关闭权限测试管道提前关闭。"));
        }
        return 0;
    }

    private static async Task AssertCloseOwnershipAsync(bool successorExits)
    {
        string root = Directory.CreateTempSubdirectory("hot-close-").FullName;
        string nonce = new('C', 64);
        string destination = Path.Combine(root, ".runtime", "versions", "3.8.1-" + nonce[..16]);
        string oldUi = Stage(root, "RoutingStudio.exe");
        string newUi = Stage(destination, "RoutingStudio.exe");
        Stage(Path.Combine(root, "bridge"), "RoutingBridge.exe");
        var update = new DesktopUpdate(root, "3.8.0", automatic: false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        await using var server = new RuntimePipe.Server(Path.Combine(root, "workspace.json"), (line, ownerImage) =>
        {
            using var request = JsonDocument.Parse(line);
            string error = null;
            bool close = request.RootElement.GetProperty("command").GetString() == "closeRuntime";
            if (close)
            {
                try { update.RequireRuntimeClose(ownerImage); }
                catch (InvalidDataException rejected) { error = rejected.Message; }
            }
            return Task.FromResult(new RuntimePipe.Response(JsonSerializer.Serialize(new { ownerImage, error }),
                Close: close && error == null));
        }, root);
        using var before = StartHotChild(oldUi, "close-owner", root);
        using var after = StartHotChild(newUi, "close-owner", root);
        try
        {
            await WaitReady(before);
            await WaitReady(after);
            var plan = new DesktopUpdatePlan { Target = root, Version = "3.8.1", Nonce = nonce };
            update.handoff = new UiHandoff(plan, destination, after, before.Id, () => { },
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            update.ConfirmHotUpdate(nonce, after.Id);
            update.handoff = null;
            if (update.InstallingHot || update.ReplacedUiProcessId != before.Id)
                throw new InvalidOperationException("测试未到达已提交但旧界面仍连接的状态。");
            // 即使请求填写新版 PID，宿主也只能使用真实管道对端的父映像。
            using var denied = await Close(before, after.Id);
            if (denied.RootElement.GetProperty("ownerImage").GetString() != oldUi ||
                denied.RootElement.GetProperty("error").ValueKind != JsonValueKind.String || server.ExitRequested.IsCompleted)
                throw new InvalidOperationException("被替换界面仍可关闭共享宿主。");
            if (successorExits)
            {
                after.StandardInput.Close();
                await after.WaitForExitAsync(token);
                if (after.ExitCode != 0 || update.ReplacedUiProcessId != 0 ||
                    RuntimeLayout.CurrentDirectory(root) != destination || server.ExitRequested.IsCompleted)
                    throw new InvalidOperationException("新版退出后应保留已提交版本及仍在运行的旧界面。");
            }
            using var accepted = await Close(successorExits ? before : after, after.Id);
            if (accepted.RootElement.GetProperty("ownerImage").GetString() != (successorExits ? oldUi : newUi) ||
                accepted.RootElement.GetProperty("error").ValueKind != JsonValueKind.Null)
                throw new InvalidOperationException("仍在接管的界面不能关闭共享宿主。");
            await server.ExitRequested.WaitAsync(token);
        }
        finally
        {
            before.StandardInput.Close();
            after.StandardInput.Close();
            foreach (var ui in new[] { before, after })
            {
                if (!ui.WaitForExit(2000))
                {
                    ui.Kill(entireProcessTree: true);
                    ui.WaitForExit();
                }
            }
        }
        if (before.ExitCode != 0 || after.ExitCode != 0)
            throw new InvalidOperationException("关闭权限测试的界面或连接代理未正常退出。");
        Console.WriteLine(successorExits
            ? "PASS 真实命名管道子进程：新版退出后旧界面恢复关闭权限，已提交指针保持新版"
            : "PASS 真实命名管道子进程：热交接提交后旧界面关闭被拒，新界面获准请求宿主退出");

        static string Stage(string directory, string name)
        {
            Directory.CreateDirectory(directory);
            string executable = Path.Combine(directory, name);
            File.Copy(Environment.ProcessPath!, executable);
            string assembly = typeof(DesktopUpdate).Assembly.Location;
            foreach (string source in new[] { assembly, Path.ChangeExtension(assembly, ".runtimeconfig.json"),
                Path.ChangeExtension(assembly, ".deps.json") })
                File.Copy(source, Path.Combine(directory, Path.GetFileName(source)));
            return executable;
        }

        async Task WaitReady(Process ui)
        {
            if (await ui.StandardOutput.ReadLineAsync(token) != "READY 0" ||
                await ui.StandardOutput.ReadLineAsync(token) != "PIPE")
                throw new IOException("关闭权限测试界面及其连接代理未就绪。");
        }

        async Task<JsonDocument> Close(Process ui, int claimedPid)
        {
            await ui.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { command = "closeRuntime", processId = claimedPid }));
            return JsonDocument.Parse(await ui.StandardOutput.ReadLineAsync(token) ?? throw new IOException("未收到关闭回复。"));
        }
    }

    private static async Task AssertRetiredRuntimeCleanupAsync()
    {
        string root = Directory.CreateTempSubdirectory("hot-retired-").FullName;
        var update = new DesktopUpdate(root, "3.8.0", automatic: false);
        string nonce = new('A', 64);
        string retired = Directory.CreateDirectory(Path.Combine(root, ".runtime", "versions",
            "3.7.0-" + nonce[..16])).FullName;
        string unowned = Directory.CreateDirectory(Path.Combine(root, ".runtime", "versions", "personal")).FullName;
        string current = Directory.CreateDirectory(Path.Combine(root, ".runtime", "versions",
            "3.8.0-" + new string('B', 16))).FullName;
        WorkspaceSettings.Write(Path.Combine(retired, ".routingstudio-runtime.json"),
            new RuntimeVersionOwner(root, "3.7.0", nonce));
        WorkspaceSettings.Write(Path.Combine(current, ".routingstudio-runtime.json"),
            new RuntimeVersionOwner(root, "3.8.0", new string('B', 64)));
        update.runtimeDirectory = current;
        await update.CleanupRetiredRuntimesAsync();
        if (Directory.Exists(retired) || !Directory.Exists(current) || !Directory.Exists(unowned))
            throw new InvalidOperationException("只应回收已退役且有明确归属的运行版本。");
        Console.WriteLine("PASS 已退役版本移入回收站，当前版本及无归属用户目录保留");
    }

    private static async Task ExpectUiRejection(Task confirmation)
    {
        try { await confirmation; }
        catch (Exception error) when (error is InvalidDataException or IOException) { return; }
        throw new InvalidOperationException("候选失败应及时取消交接。");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HotWindowClass
    {
        internal uint Style;
        internal IntPtr Procedure;
        internal int ClassExtra, WindowExtra;
        internal IntPtr Instance, Icon, Cursor, Background, MenuName;
        [MarshalAs(UnmanagedType.LPWStr)] internal string Name;
    }

    private delegate IntPtr HotWindowProcedure(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct HotMessage
    {
        internal IntPtr Window;
        internal uint Message;
        internal UIntPtr WParam;
        internal IntPtr LParam;
        internal uint Time;
        internal int X, Y;
        internal uint Private;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern IntPtr HotGetModuleHandle(string name);
    [DllImport("user32.dll", EntryPoint = "RegisterClassW")]
    private static extern ushort HotRegisterClass(ref HotWindowClass windowClass);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern IntPtr HotDefWindowProc(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr HotCreateWindow(uint extendedStyle, string windowClass, string title, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")]
    private static extern int HotGetMessage(out HotMessage message, IntPtr window, uint minimum, uint maximum);
    [DllImport("user32.dll", EntryPoint = "TranslateMessage")]
    private static extern bool HotTranslateMessage(in HotMessage message);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern IntPtr HotDispatchMessage(in HotMessage message);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool HotPostMessage(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "DestroyWindow")]
    private static extern bool HotDestroyWindow(IntPtr window);
}
