using System.ComponentModel;
using System.Runtime.InteropServices;

namespace RoutingStudio;

internal sealed partial class NativeDivertDevice
{
    // 只对资源边界注入关闭失败与阻塞接收；不加载 WinDivert、不创建设备或改写网络。
    internal static async Task AssertRecoveryLifecycleAsync()
    {
        int closes = 0;
        var startup = RecoveryFixture(
            _ =>
            {
                if (Interlocked.Increment(ref closes) > 1) return 1;
                Marshal.SetLastPInvokeError(5);
                return 0;
            },
            (IntPtr _, byte[] packet, uint length, out uint received, out NativeDivertAddress address) =>
            {
                received = 0;
                address = default;
                return 0;
            });
        var original = new InvalidDataException("启动版本核验失败。");
        try
        {
            try
            {
                RollbackStartup(startup, original, readerStarted: false);
                throw new InvalidOperationException("启动回滚关闭失败不能被当作成功。");
            }
            catch (NativeDivertStartupException error)
            {
                RequireRecovery(ReferenceEquals(error.Device, startup) &&
                    ReferenceEquals(error.InnerExceptions[0], original) &&
                    error.InnerExceptions[1] is Win32Exception { NativeErrorCode: 5 },
                    "回滚必须同时保留原始失败、关闭错误和可重试设备。");
            }
            RequireRecovery(!startup.RecoveryConfirmed && !startup._files.Library.IsClosed &&
                ReferenceEquals(activeDevice, startup), "关闭失败不能释放模块或解除接管独占。");
            await startup.DisposeAsync();
            RequireRecovery(startup.RecoveryConfirmed && activeDevice == null &&
                startup._files.Library.IsClosed && closes == 2, "重试必须真正关闭原句柄后解除启动阻止。");
            await startup.DisposeAsync();
            RequireRecovery(closes == 2, "确认恢复后重复停止不能再次关闭原句柄。");
        }
        finally { await startup.DisposeAsync(); }

        using var receiving = new ManualResetEventSlim();
        using var finishReceive = new ManualResetEventSlim();
        closes = 0;
        var blocked = RecoveryFixture(
            _ => { Interlocked.Increment(ref closes); return 1; },
            (IntPtr _, byte[] packet, uint length, out uint received, out NativeDivertAddress address) =>
            {
                receiving.Set();
                finishReceive.Wait();
                received = 0;
                address = default;
                Marshal.SetLastPInvokeError(ErrorOperationAborted);
                return 0;
            });
        var reader = new Thread(blocked.ReadLoop) { IsBackground = true };
        reader.Start();
        try
        {
            RequireRecovery(receiving.Wait(TimeSpan.FromSeconds(5)), "接收线程未进入测试原生边界。");
            try
            {
                await blocked.DisposeAsync();
                throw new InvalidOperationException("接收线程未退出时必须报告恢复超时。");
            }
            catch (TimeoutException) { }
            RequireRecovery(blocked._handle.IsClosed && !blocked.RecoveryConfirmed &&
                !blocked._files.Library.IsClosed && ReferenceEquals(activeDevice, blocked),
                "关闭超时必须保留原生模块和独占，不能在线程存活时卸载。");
            finishReceive.Set();
            await blocked._readerEnded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            RequireRecovery(reader.Join(TimeSpan.FromSeconds(5)) && blocked.RecoveryConfirmed,
                "接收线程迟到退出后应自行完成恢复。");
            await blocked.DisposeAsync();
            RequireRecovery(blocked.RecoveryConfirmed && blocked._files.Library.IsClosed &&
                activeDevice == null && closes == 1, "迟到的接收退出应完成恢复，且不能重复关闭句柄。");
        }
        finally
        {
            finishReceive.Set();
            reader.Join(TimeSpan.FromSeconds(5));
            await blocked.DisposeAsync();
        }
        Console.WriteLine("PASS WinDivert 启动关闭失败保留归属、原句柄重试、停止超时模块保留及迟到恢复");
    }

    private static NativeDivertDevice RecoveryFixture(CloseDelegate close, ReceiveDelegate receive)
    {
        string directory = Directory.CreateTempSubdirectory("divert-recovery-").FullName;
        string dll = Path.Combine(directory, "module-input.dat");
        string driver = Path.Combine(directory, "driver-input.dat");
        File.WriteAllBytes(dll, [1]);
        File.WriteAllBytes(driver, [2]);
        var library = LoadLibraryExW(Path.Combine(Environment.SystemDirectory, "kernel32.dll"),
            IntPtr.Zero, LoadLibrarySearchSystem32);
        if (library.IsInvalid) throw new Win32Exception(Marshal.GetLastPInvokeError());
        var files = new VerifiedModule(File.OpenRead(dll), File.OpenRead(driver), library);
        var handle = new DivertHandle(close);
        handle.Open((_, _, _, _) => new IntPtr(123), "false", 0);
        var device = new NativeDivertDevice(files, handle, 1, receive,
            (IntPtr _, byte[] packet, uint length, out uint sent, in NativeDivertAddress address) =>
            { sent = length; return 1; }, (_, _) => 1);
        lock (OpenGate)
        {
            if (activeDevice != null) throw new InvalidOperationException("生命周期用例不能覆盖既有接管。");
            activeDevice = device;
        }
        return device;
    }

    private static void RequireRecovery(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
