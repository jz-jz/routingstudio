using System.ComponentModel;

namespace RoutingStudio;

internal sealed record ApplicationRouteDiagnosis(string application, string policy, string checkedAt,
    bool enabled, bool running, string captureMode, bool captureActive, bool pendingChanges, bool connectionsFresh, int activeConnections,
    int selectedOutletConnections, string[] observedOutlets, ApplicationLocalHop[] localHops, string issue = null,
    int index = 0, int activePort = 0);

internal sealed partial class DesktopWorkspace
{
    internal ApplicationRouteDiagnosis RouteDiagnosis { get; private set; }
    internal ApplicationRouteDiagnosis[] ApplicationRoutes { get; private set; } = [];
    internal bool CheckingApplicationRoute { get; private set; }
    private Task applicationRouteCheck = Task.CompletedTask;
    private DateTime lastApplicationRouteCheck;
    private string diagnosedApplication;

    private void InvalidateApplicationRoutes()
    {
        RouteDiagnosis = null;
        ApplicationRoutes = [];
        lastApplicationRouteCheck = DateTime.MinValue;
    }

    internal Task DiagnoseApplicationRouteAsync(int index)
    {
        int position = CustomRulePosition(index);
        RouteRule rule = Rules[position];
        if (rule.Kind != RuleKind.Application)
            throw new InvalidDataException("应用分流诊断需要选择应用进程规则。");
        diagnosedApplication = rule.Target;
        RouteDiagnosis = null;
        return RefreshApplicationRoutesAsync(force: true);
    }

    internal Task RefreshApplicationRoutesAsync(bool force = false)
    {
        if (CheckingApplicationRoute) return applicationRouteCheck;
        if (!force && DateTime.UtcNow - lastApplicationRouteCheck < TimeSpan.FromSeconds(5))
            return Task.CompletedTask;
        var rules = CustomRules.Select((rule, index) => (Rule: rule, Index: index))
            .Where(item => item.Rule.Kind == RuleKind.Application).ToArray();
        lastApplicationRouteCheck = DateTime.UtcNow;
        if (rules.Length == 0)
        {
            InvalidateApplicationRoutes();
            return Task.CompletedTask;
        }
        CheckingApplicationRoute = true;
        return applicationRouteCheck = RefreshApplicationRoutesCoreAsync(rules);
    }

    private async Task RefreshApplicationRoutesCoreAsync((RouteRule Rule, int Index)[] rules)
    {
        string issue = null;
        Dictionary<string, ApplicationLocalHop[]> hops = null;
        try
        {
            string[] applications = rules.Where(item => item.Rule.Enabled).Select(item => item.Rule.Target)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            hops = await Task.Run(() => applications.Length == 0
                ? new Dictionary<string, ApplicationLocalHop[]>(StringComparer.OrdinalIgnoreCase)
                : NativeProxyListener.ReadApplicationLocalHops(applications));
        }
        catch (Exception error) when (error is Win32Exception or IOException)
        {
            issue = error is Win32Exception windows
                ? $"无法读取应用连接归属（Windows 错误 {windows.NativeErrorCode}），不能据此判断没有连接。"
                : "无法读取应用连接归属，请重新检查。";
        }
        finally { CheckingApplicationRoute = false; }
        // 用户在检查期间编辑规则时，不能把旧条件的结果贴到新规则上。
        if (!rules.SequenceEqual(CustomRules.Select((rule, index) => (Rule: rule, Index: index))
            .Where(item => item.Rule.Kind == RuleKind.Application)))
        {
            InvalidateApplicationRoutes();
            return;
        }
        var (fresh, _) = ConnectionFreshness();
        string checkedAt = DateTime.Now.ToString("HH:mm:ss");
        ApplicationRoutes = rules.Select(item =>
        {
            RouteRule rule = item.Rule;
            var connections = ActiveConnections.Where(connection =>
                string.Equals(connection.process, rule.Target, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(connection.application, rule.Target, StringComparison.OrdinalIgnoreCase) ||
                connection.processAncestors?.Contains(rule.Target, StringComparer.OrdinalIgnoreCase) == true).ToArray();
            return new ApplicationRouteDiagnosis(rule.Target, rule.Policy, checkedAt,
                rule.Enabled, Running, CaptureMode, CaptureActive, PendingChanges, fresh, connections.Length,
                connections.Count(connection => connection.outlet == rule.Policy ||
                    connection.outlet.StartsWith(rule.Policy + "[", StringComparison.Ordinal)),
                connections.Select(connection => connection.outlet).Distinct(StringComparer.Ordinal).ToArray(),
                hops?.GetValueOrDefault(rule.Target) ?? [], rule.Enabled ? issue : null, item.Index, ActivePort(rule.Target));
        }).ToArray();
        RouteDiagnosis = ApplicationRoutes.FirstOrDefault(item => item.application == diagnosedApplication);
        Changed?.Invoke();
    }
}
