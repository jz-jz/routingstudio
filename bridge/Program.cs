using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RoutingStudio;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
string statePath = args.Length == 1 ? Path.GetFullPath(args[0])
    : Path.Combine(AppContext.BaseDirectory, "workspace", "workspace.json");
string workspaceId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(statePath.ToUpperInvariant())));
using var mutex = new Mutex(true, @"Local\RoutingStudio.Flutter.Windows." + workspaceId, out bool first);
if (!first)
    return 2;
using var context = new BridgeContext();
SynchronizationContext.SetSynchronizationContext(context);
using var workspace = new DesktopWorkspace(statePath, workspaceId);
var detectedClash = ClashVergeDiscovery.Find(workspaceId);
(Profile Profile, string DetectedUid, string SubscriptionName) clashPreview = default;
var detectedUniVpn = UniVpnDiscovery.Find();
bool uniVpnSaveFailed = false;
SyncUniVpn();
Task receiving = Receive();
foreach (var work in context.Queue.GetConsumingEnumerable())
    work();
receiving.GetAwaiter().GetResult();
return 0;

async Task Receive()
{
    try
    {
        while (await Task.Run(Console.ReadLine) is { } line)
            Reply(line);
    }
    finally
    {
        try { await workspace.CloseAsync(); }
        finally { context.Queue.CompleteAdding(); }
    }
}

void Reply(string line)
{
    int id = 0;
    try
    {
        using var data = JsonDocument.Parse(line);
        var request = data.RootElement;
        id = request.GetProperty("id").GetInt32();
        string command = request.GetProperty("command").GetString();
        string value = request.TryGetProperty("value", out JsonElement element) ? element.GetString() : null;
        workspace.Poll();
        switch (command)
        {
            case "state": break;
            case "applications":
                Send(id, null, applications: ApplicationDiscovery.Find());
                return;
            case "start": _ = workspace.Start(false); break;
            case "apply":
                RequireAvailable();
                if (!workspace.Running)
                    throw new InvalidDataException("请先启动代理，或保存规则后启动。");
                _ = workspace.ApplyChanges();
                break;
            case "checkExit": workspace.CheckExit(value); break;
            case "validate": _ = workspace.Start(true); break;
            case "stop": RequireAvailable(); _ = workspace.StopRunning(); break;
            case "cancel": workspace.Cancel(); break;
            case "detectClash":
                clashPreview = default;
                detectedClash = ClashVergeDiscovery.Find(workspaceId);
                break;
            case "detectUniVpn":
                RequireAvailable();
                detectedUniVpn = UniVpnDiscovery.Find();
                SyncUniVpn();
                break;
            case "importUniVpn":
                RequireAvailable();
                var previousUniVpn = detectedUniVpn;
                detectedUniVpn = UniVpnDiscovery.Find();
                if (detectedUniVpn.Incomplete)
                    throw new InvalidDataException("UniVPN 站点检测不完整，已保存的站点未变更。请重新检测后再导入。");
                if (detectedUniVpn.Gateways.Length == 0 || previousUniVpn.Incomplete ||
                    !previousUniVpn.Gateways.SequenceEqual(detectedUniVpn.Gateways))
                    throw new InvalidDataException("UniVPN 站点已变化或当前不可读，请核对检测结果后重试。");
                workspace.SaveUniVpn(detectedUniVpn.Gateways, workspace.UniVpnAutoImport);
                uniVpnSaveFailed = false;
                break;
            case "setUniVpnAutoImport":
                RequireAvailable();
                bool enabled = request.GetProperty("enabled").GetBoolean();
                if (enabled)
                    detectedUniVpn = UniVpnDiscovery.Find();
                workspace.SaveUniVpn(enabled && detectedUniVpn.Gateways.Length > 0 && !detectedUniVpn.Incomplete
                    ? detectedUniVpn.Gateways : workspace.UniVpnGateways, enabled);
                uniVpnSaveFailed = false;
                break;
            case "setUniVpnUsername":
                RequireAvailable();
                workspace.SetUniVpnUsername(request.GetProperty("index").GetInt32(),
                    request.GetProperty("username").GetString());
                break;
            case "importClash":
                RequireAvailable();
                clashPreview = default;
                var shown = detectedClash;
                detectedClash = ClashVergeDiscovery.Find(workspaceId);
                if (shown == null || detectedClash == null ||
                    shown.Uid != detectedClash.Uid ||
                    !string.Equals(shown.Profile.FilePath, detectedClash.Profile.FilePath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Clash 配置已变化或不可读。请检查当前检测结果，再重新导入。");
                CheckClashRules(detectedClash.Profile);
                clashPreview = (detectedClash.Profile, detectedClash.Uid, detectedClash.SubscriptionName);
                break;
            case "profile":
                RequireAvailable();
                clashPreview = default;
                if (workspace.ReadProfile(value) is not { } profile)
                    throw new InvalidDataException(workspace.Message);
                CheckClashRules(profile);
                clashPreview = (profile, null, null);
                break;
            case "discardClashImport":
                clashPreview = default;
                break;
            case "confirmClashImport":
                RequireAvailable();
                var pending = clashPreview;
                clashPreview = default;
                if (pending.Profile == null)
                    throw new InvalidDataException("预览已失效，请重新选择 Clash 配置。");
                Profile current;
                if (pending.DetectedUid != null)
                {
                    detectedClash = ClashVergeDiscovery.Find(workspaceId);
                    current = detectedClash?.Uid == pending.DetectedUid &&
                        detectedClash.SubscriptionName == pending.SubscriptionName ? detectedClash.Profile : null;
                }
                else
                    current = workspace.ReadProfile(pending.Profile.FilePath);
                if (current == null ||
                    !string.Equals(current.FilePath, pending.Profile.FilePath, StringComparison.OrdinalIgnoreCase) ||
                    current.ContentFingerprint != pending.Profile.ContentFingerprint)
                    throw new InvalidDataException("Clash 配置已变化或不可读。请重新预览后导入。");
                CheckClashRules(current);
                workspace.ApplyProfile(current, false, pending.SubscriptionName);
                break;
            case "readClashRules":
                const int pageSize = 50;
                int offset = request.GetProperty("offset").GetInt32();
                if (workspace.Profile is not { } imported || offset < 0 || offset >= imported.RuleCount)
                    throw new InvalidDataException("当前配置没有这一页规则。");
                Send(id, null, imported.ReadRules(offset, pageSize));
                return;
            case "core":
                RequireIdle();
                if (!File.Exists(value))
                    throw new InvalidDataException("找不到选定的 Mihomo 核心。");
                workspace.ChooseCore(value);
                break;
            case "loadRules":
                RequireAvailable();
                if (workspace.Dirty || workspace.Profile == null)
                    throw new InvalidDataException("请先导入配置并保存当前规则。");
                if (workspace.ReadRules(value) is not { } rules)
                    throw new InvalidDataException(workspace.Message);
                workspace.LoadRules(rules, value);
                break;
            case "saveRules":
            case "exportRules":
                if (workspace.Profile == null || workspace.Busy)
                    throw new InvalidDataException("当前无法保存或导出规则。");
                if (command == "saveRules")
                {
                    if (!workspace.SaveRules(value ?? workspace.RulesPath ?? Path.Combine(Path.GetDirectoryName(statePath), "rules.json")))
                        throw new InvalidDataException(workspace.Message);
                    if (workspace.Running)
                        _ = workspace.ApplyChanges();
                }
                else if (!workspace.ExportRules(value))
                    throw new InvalidDataException(workspace.Message);
                break;
            case "setRule":
            case "remove":
            case "move":
                RequireAvailable();
                if (workspace.Profile == null)
                    throw new InvalidDataException("请先导入配置。");
                if (workspace.RulesRestoreIssue != null)
                    throw new InvalidDataException(workspace.RulesRestoreIssue);
                int index = request.GetProperty("index").GetInt32();
                if (command == "setRule")
                {
                    var input = request.GetProperty("rule");
                    string policy = input.GetProperty("policy").GetString();
                    if (!workspace.Profile.Policies.Contains(policy))
                        throw new InvalidDataException("请选择配置中的出口。");
                    var rule = new RouteRule((RuleKind)input.GetProperty("kind").GetInt32(),
                        input.GetProperty("target").GetString(), input.GetProperty("port").GetString(), policy);
                    if (index == -1)
                        workspace.Rules.Add(rule);
                    else
                        workspace.Rules[index] = rule;
                }
                else if (command == "remove")
                    workspace.Rules.RemoveAt(index);
                else
                    workspace.Rules.Move(index, request.GetProperty("destination").GetInt32());
                workspace.MarkEdited();
                workspace.Report("");
                break;
            case "setPort":
                RequireAvailable();
                if (value != null && !Applications().Contains(value, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidDataException("该入口已不存在。");
                workspace.SetPort(value, request.GetProperty("port").GetInt32());
                workspace.Report(workspace.Running ? "端口已保存，点击「保存并应用」更新运行入口。" : "端口已保存。");
                break;
            default: throw new InvalidDataException("未知的工作区操作。");
        }
        Send(id, null);
    }
    catch (Exception error) when (error is InvalidDataException or ArgumentException or SocketException or JsonException
        or KeyNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException)
    {
        string message = error is InvalidDataException or ArgumentException ? error.Message :
            error is SocketException ? "端口无法绑定，请检查是否已被占用。" : "操作失败，请检查请求和文件权限。";
        Send(id, message);
    }
}

void SyncUniVpn()
{
    uniVpnSaveFailed = false;
    if (!workspace.UniVpnAutoImport || detectedUniVpn.Gateways.Length == 0 || detectedUniVpn.Incomplete)
        return;
    try
    {
        workspace.SaveUniVpn(detectedUniVpn.Gateways, true);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
        uniVpnSaveFailed = true;
    }
}

void CheckClashRules(Profile profile)
{
    if (workspace.Rules.Any(rule => !profile.Policies.Contains(rule.Policy)))
        throw new InvalidDataException("新配置缺少现有规则使用的出口。请先保存，并移除不兼容的规则。");
}

void RequireIdle()
{
    if (!workspace.Idle)
        throw new InvalidDataException("更换核心程序需要先停止代理；规则和配置可以热更新。");
}

void RequireAvailable()
{
    if (workspace.Busy)
        throw new InvalidDataException("请等待当前操作结束，或取消正在进行的校验与更新。");
}

IEnumerable<string> Applications() => workspace.Rules.Where(rule => rule.Kind == RuleKind.Application)
    .Select(rule => rule.Target).Distinct(StringComparer.OrdinalIgnoreCase);

void Send(int id, string error, IEnumerable<string> importedRules = null, DesktopApplication[] applications = null)
{
    var (monitoringConnections, connectionsStale) = workspace.ConnectionFreshness();
    var payload = new
    {
        id, error, importedRules, applications, state = new
        {
            profile = workspace.Profile?.Name,
            clash = workspace.Profile == null ? null : new
            {
                subscriptionName = workspace.ClashSubscriptionName,
                ruleCount = workspace.Profile.RuleCount,
                rulePreview = workspace.Profile.ReadRules(0, 3),
                proxyProviderNames = workspace.Profile.ProxyProviderNames,
            },
            detectedClash = detectedClash == null ? null : new
            {
                generated = detectedClash.Generated,
                issue = detectedClash.Profile.RuntimeIssue,
            },
            clashImportPreview = clashPreview.Profile == null ? null : new
            {
                rules = clashPreview.Profile.RuleCount,
                subscriptionName = clashPreview.SubscriptionName,
                outlets = clashPreview.Profile.Policies.Count(policy => policy is not ("DIRECT" or "REJECT")),
                issue = clashPreview.Profile.RuntimeIssue,
            },
            uniVpn = new
            {
                found = detectedUniVpn.Found,
                available = detectedUniVpn.Gateways.Length,
                incomplete = detectedUniVpn.Incomplete,
                saveFailed = uniVpnSaveFailed,
                autoImport = workspace.UniVpnAutoImport,
                missingUsernameCount = workspace.UniVpnGateways.Count(item => item.Username == null),
                gateways = workspace.UniVpnGateways.Select(item => new { host = item.Host, port = item.Port, username = item.Username }),
            },
            issue = workspace.ProfileIssue,
            rulesRestoreIssue = workspace.RulesRestoreIssue,
            core = Path.GetFileName(workspace.CorePath),
            policies = workspace.Profile?.Policies ?? Array.Empty<string>(),
            hasRuleFile = workspace.RulesPath != null,
            status = workspace.State,
            running = workspace.Running,
            busy = workspace.Busy,
            canCancel = workspace.CanCancel,
            canStart = workspace.CanStart,
            validated = workspace.Validated,
            dirty = workspace.Dirty,
            pendingChanges = workspace.PendingChanges,
            coreProcessId = workspace.CoreProcessId,
            checkingExit = workspace.CheckingExit,
            exitCheck = workspace.ExitCheck,
            activeConnections = workspace.ActiveConnections,
            connectionsIssue = workspace.ConnectionsIssue,
            monitoringConnections,
            connectionsStale,
            logs = workspace.Logs,
            message = workspace.Message,
            warning = workspace.Warning,
            rules = workspace.Rules.Select(rule => new { kind = (int)rule.Kind, target = rule.Target, port = rule.Port, policy = rule.Policy }),
            addresses = Applications().Prepend(null).Select(key => new { key, port = workspace.GetPort(key), activePort = workspace.ActivePort(key) }),
            records = workspace.Connections.Select(record => new { time = record.Time.ToString("HH:mm:ss"), target = record.Target,
                outlet = record.Outlet, problem = record.Problem, matchedRule = record.MatchedRule })
        }
    };
    Console.WriteLine(JsonSerializer.Serialize(payload));
}

sealed class BridgeContext : SynchronizationContext, IDisposable
{
    internal readonly BlockingCollection<Action> Queue = new();
    public override void Post(SendOrPostCallback callback, object state) => Queue.Add(() => callback(state));
    public void Dispose() => Queue.Dispose();
}
