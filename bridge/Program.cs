using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RoutingStudio;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
using var mutex = new Mutex(true, @"Local\RoutingStudio.Flutter.Windows", out bool first);
if (!first)
    return 2;
using var context = new BridgeContext();
SynchronizationContext.SetSynchronizationContext(context);
string statePath = args.Length == 1 ? Path.GetFullPath(args[0])
    : Path.Combine(AppContext.BaseDirectory, "workspace", "workspace.json");
using var workspace = new DesktopWorkspace(statePath);
var detectedClash = ClashVergeDiscovery.Find();
var detectedUniVpn = UniVpnDiscovery.Find();
bool uniVpnSaveFailed = false;
SyncUniVpn();
_ = Receive();
foreach (var work in context.Queue.GetConsumingEnumerable())
    work();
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
        await workspace.CancelAndWait();
        context.Queue.CompleteAdding();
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
            case "start": _ = workspace.Start(false); break;
            case "validate": _ = workspace.Start(true); break;
            case "stop": _ = workspace.StopRunning(); break;
            case "cancel": workspace.Cancel(); break;
            case "detectClash":
                detectedClash = ClashVergeDiscovery.Find();
                break;
            case "detectUniVpn":
                detectedUniVpn = UniVpnDiscovery.Find();
                SyncUniVpn();
                break;
            case "importUniVpn":
                var previousUniVpn = detectedUniVpn;
                detectedUniVpn = UniVpnDiscovery.Find();
                if (detectedUniVpn.Gateways.Length == 0 ||
                    !previousUniVpn.Gateways.SequenceEqual(detectedUniVpn.Gateways))
                    throw new InvalidDataException("UniVPN 站点已变化或当前不可读，请核对检测结果后重试。");
                workspace.SaveUniVpn(detectedUniVpn.Gateways, workspace.UniVpnAutoImport);
                uniVpnSaveFailed = false;
                break;
            case "setUniVpnAutoImport":
                bool enabled = request.GetProperty("enabled").GetBoolean();
                if (enabled)
                    detectedUniVpn = UniVpnDiscovery.Find();
                workspace.SaveUniVpn(enabled && detectedUniVpn.Gateways.Length > 0 && !detectedUniVpn.Incomplete
                    ? detectedUniVpn.Gateways : workspace.UniVpnGateways, enabled);
                uniVpnSaveFailed = false;
                break;
            case "importClash":
                RequireIdle();
                var shown = detectedClash;
                detectedClash = ClashVergeDiscovery.Find();
                if (shown == null || detectedClash == null ||
                    shown.Uid != detectedClash.Uid ||
                    !string.Equals(shown.Profile.FilePath, detectedClash.Profile.FilePath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Clash 配置已变化或不可读。请检查当前检测结果，再重新导入。");
                ImportProfile(detectedClash.Profile);
                break;
            case "profile":
                RequireIdle();
                if (workspace.ReadProfile(value) is not { } profile)
                    throw new InvalidDataException(workspace.Message);
                ImportProfile(profile);
                break;
            case "core":
                RequireIdle();
                if (!File.Exists(value))
                    throw new InvalidDataException("找不到选定的 Mihomo 核心。");
                workspace.ChooseCore(value);
                break;
            case "loadRules":
                RequireIdle();
                if (workspace.Dirty || workspace.Profile == null)
                    throw new InvalidDataException("请先导入配置并保存当前规则。");
                if (workspace.ReadRules(value) is { } rules)
                    workspace.LoadRules(rules, value);
                break;
            case "saveRules":
            case "exportRules":
                if (workspace.Profile == null || workspace.Busy)
                    throw new InvalidDataException("当前无法保存或导出规则。");
                if (command == "saveRules")
                    workspace.SaveRules(value ?? workspace.RulesPath ?? throw new InvalidDataException("请选择保存位置。"));
                else
                    workspace.ExportRules(value);
                break;
            case "setRule":
            case "remove":
            case "move":
                RequireIdle();
                if (workspace.Profile == null)
                    throw new InvalidDataException("请先导入配置。");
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
                RequireIdle();
                if (value != null && !Applications().Contains(value, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidDataException("该入口已不存在。");
                workspace.SetPort(value, request.GetProperty("port").GetInt32());
                workspace.Report("端口已保存。");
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

void ImportProfile(Profile profile)
{
    if (workspace.Rules.Any(rule => !profile.Policies.Contains(rule.Policy)))
        throw new InvalidDataException("新配置缺少现有规则使用的出口。请先保存，并移除不兼容的规则。");
    workspace.ApplyProfile(profile, false);
}

void RequireIdle()
{
    if (!workspace.Idle)
        throw new InvalidDataException("请先停止代理或等待操作结束。");
}

IEnumerable<string> Applications() => workspace.Rules.Where(rule => rule.Kind == RuleKind.Application)
    .Select(rule => rule.Target).Distinct(StringComparer.OrdinalIgnoreCase);

void Send(int id, string error)
{
    var payload = new
    {
        id, error, state = new
        {
            profile = workspace.Profile?.Name,
            detectedClash = detectedClash == null ? null : new
            {
                generated = detectedClash.Generated,
                issue = detectedClash.Profile.RuntimeIssue,
            },
            uniVpn = new
            {
                found = detectedUniVpn.Found,
                available = detectedUniVpn.Gateways.Length,
                incomplete = detectedUniVpn.Incomplete,
                saveFailed = uniVpnSaveFailed,
                autoImport = workspace.UniVpnAutoImport,
                gateways = workspace.UniVpnGateways.Select(item => new { host = item.Host, port = item.Port }),
            },
            issue = workspace.Profile?.RuntimeIssue,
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
            message = workspace.Message,
            warning = workspace.Warning,
            rules = workspace.Rules.Select(rule => new { kind = (int)rule.Kind, target = rule.Target, port = rule.Port, policy = rule.Policy }),
            addresses = Applications().Prepend(null).Select(key => new { key, port = workspace.GetPort(key) }),
            records = workspace.Connections.Select(record => new { time = record.Time.ToString("HH:mm:ss"), target = record.Target,
                outlet = record.Outlet, problem = record.Problem })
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
