using System.ComponentModel;

namespace RoutingStudio;

internal enum NetworkRecoveryStage
{
    LeaseJournal, LeaseOwner, Watchdog, SystemProxy, Firewall, TunAdapter, WinDivert,
    Capture, UniVpn, UniVpnOutlet
}

internal sealed record NetworkRecoveryDiagnostic(NetworkRecoveryStage Stage, string Code)
{
    internal static NetworkRecoveryDiagnostic FromException(NetworkRecoveryStage stage, Exception error) =>
        new(stage, error switch
        {
            Win32Exception windows => $"win32_{windows.NativeErrorCode}",
            TimeoutException => "timeout",
            UnauthorizedAccessException => "access_denied",
            InvalidDataException => "invalid_data",
            OperationCanceledException => "cancelled",
            _ => $"hresult_{error.HResult:X8}"
        });

    internal string Message => $"{StageLabel(Stage)} [{Code}]";

    private static string StageLabel(NetworkRecoveryStage stage) => stage switch
    {
        NetworkRecoveryStage.LeaseJournal => "网络租约记录",
        NetworkRecoveryStage.LeaseOwner => "网络租约所属进程",
        NetworkRecoveryStage.Watchdog => "网络恢复监护",
        NetworkRecoveryStage.SystemProxy => "系统代理",
        NetworkRecoveryStage.Firewall => "TUN 防火墙",
        NetworkRecoveryStage.TunAdapter => "TUN 网卡、路由及 DNS",
        NetworkRecoveryStage.WinDivert => "WinDivert 物理接管",
        NetworkRecoveryStage.Capture => "透明捕获",
        NetworkRecoveryStage.UniVpn => "UniVPN 会话",
        NetworkRecoveryStage.UniVpnOutlet => "UniVPN 出口",
        _ => "网络恢复"
    };
}

// Pending 只记录尚未核验的资源。运行故障仍可报告，但不阻止下次启动。
internal sealed class NetworkRecoveryReport(
    IEnumerable<NetworkRecoveryDiagnostic> pending, IEnumerable<NetworkRecoveryDiagnostic> runtimeFaults)
{
    internal IReadOnlyList<NetworkRecoveryDiagnostic> Pending { get; } = Array.AsReadOnly(pending.Distinct().ToArray());
    internal IReadOnlyList<NetworkRecoveryDiagnostic> RuntimeFaults { get; } = Array.AsReadOnly(runtimeFaults.Distinct().ToArray());
    internal bool Confirmed => Pending.Count == 0;
    internal string RecoveryMessage => Confirmed ? null :
        $"网络接管资源尚未确认恢复 · {string.Join("；", Pending.Select(issue => issue.Message))}。";
}

internal sealed class NetworkRecoveryException(NetworkRecoveryReport report) : IOException(report.RecoveryMessage)
{
    internal NetworkRecoveryException(NetworkRecoveryStage stage, string code)
        : this(new NetworkRecoveryReport([new(stage, code)], [])) { }

    internal NetworkRecoveryReport Report { get; } = report;
}

// 兼容旧工作区按 AggregateException 识别启动回滚失败的入口。
internal sealed class CaptureStartupRecoveryException(
    SystemCaptureSession session, Exception startupFailure, NetworkRecoveryReport report)
    : AggregateException(report.RecoveryMessage, new NetworkRecoveryException(report))
{
    internal SystemCaptureSession Session { get; } = session;
    internal Exception StartupFailure { get; } = startupFailure;
    internal NetworkRecoveryReport Report { get; } = report;
    public override string Message => Report.RecoveryMessage;
}
