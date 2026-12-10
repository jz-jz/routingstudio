using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RoutingStudio;

internal sealed partial class DesktopUpdate
{
    private static readonly HotWindowProcedure HotWindowProc = HotDefWindowProc;

    internal static int RunHotUiChild(string mode)
    {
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
            _ = Task.Run(() => { Console.ReadLine(); HotPostMessage(window, 0x8001, UIntPtr.Zero, IntPtr.Zero); });
            while (HotGetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                if (message.Message == 0x8001) break;
                HotTranslateMessage(in message);
                HotDispatchMessage(in message);
            }
            return 0;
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
        Console.WriteLine("PASS 真实 Win32 子进程：隐藏窗口、无响应、确认前退出、可见接管、确认重放，以及置顶浮层下的隐藏拒绝和可见接管");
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
