namespace RoutingStudio;

// 启动回滚也须保留原捕获对象，供同一宿主重试清理；异常内容不直接发布到界面。
internal sealed class CaptureRollbackException(NativeTunCapture capture, Exception startup, Exception cleanup)
    : AggregateException("透明 TUN 启动失败且清理未完整完成。", startup, cleanup)
{
    internal NativeTunCapture Capture { get; } = capture;
}

internal sealed partial class NativeTunCapture
{
    internal void BeginStop()
    {
        if (Completion is { IsCompleted: false }) _ = RequestStopAsync();
    }

    internal NetworkRecoveryReport RecheckRecovery()
    {
        var pending = CleanupReport?.Pending.ToList() ??
            [new(NetworkRecoveryStage.Capture, "cleanup_unconfirmed")];
        if (Completion is { IsCompleted: false })
            pending.Add(new(NetworkRecoveryStage.Capture, "workers_running"));
        else if (CleanupReport != null)
            pending.RemoveAll(issue => issue.Stage == NetworkRecoveryStage.Capture);
        if (divert?.RecoveryConfirmed == true)
            pending.RemoveAll(issue => issue.Stage == NetworkRecoveryStage.WinDivert);
        else if (divert != null && !divert.ClosingTask.IsCompleted)
            pending.Add(new(NetworkRecoveryStage.WinDivert, "cleanup_pending"));
        return new(pending, CleanupReport?.RuntimeFaults ?? []);
    }

    internal async Task<NetworkRecoveryReport> RetryRecoveryAsync()
    {
        if (divert != null && !divert.RecoveryConfirmed)
        {
            try { await divert.DisposeAsync().ConfigureAwait(false); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or TimeoutException)
            {
                var report = RecheckRecovery();
                return new(report.Pending.Where(issue => issue.Stage != NetworkRecoveryStage.WinDivert)
                    .Append(NetworkRecoveryDiagnostic.FromException(NetworkRecoveryStage.WinDivert, error)),
                    report.RuntimeFaults);
            }
        }
        return RecheckRecovery();
    }
}
