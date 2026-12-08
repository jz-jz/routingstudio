using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RoutingStudio;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
if (args.Length == 3 && args[0] == "--watch-system-proxy" && Guid.TryParse(args[2], out Guid leaseId))
    return SystemProxyLease.RunWatchdog(args[1], leaseId);
if (args is ["--apply-update", var updatePlan]) return DesktopUpdate.RunHelper(updatePlan);
string applicationDirectory = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))!.FullName;
if (args is ["--remove-startup"])
{
    var registration = StartupRegistration.ForApplication(applicationDirectory);
    if (registration.Enabled) registration.SetEnabled(false);
    return 0;
}
if (args.Length > 1) return 2;
string statePath = args.Length == 1 ? Path.GetFullPath(args[0])
    : Path.Combine(AppContext.BaseDirectory, "workspace", "workspace.json");
string workspaceId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(statePath.ToUpperInvariant())));
using var mutex = new Mutex(true, @"Local\RoutingStudio.Flutter.Windows." + workspaceId, out bool first);
if (!first)
    return 2;
using var context = new BridgeContext();
SynchronizationContext.SetSynchronizationContext(context);
var workspace = new DesktopWorkspace(statePath, workspaceId);
var updates = new DesktopUpdate(applicationDirectory,
    typeof(DesktopWorkspace).Assembly.GetName().Version!.ToString(3), workspace.AutomaticUpdate);
var startupRegistration = StartupRegistration.ForApplication(applicationDirectory);
bool maintenanceReady = false, maintenanceAcknowledged = false, installOnExit = false;
int applicationPid = 0;
Task maintenanceTask = Task.CompletedTask;
using var maintenanceLifetime = new CancellationTokenSource();
var detectedClash = ClashVergeDiscovery.Find(workspaceId);
(Profile Profile, string DetectedUid, string SubscriptionName, IReadOnlyDictionary<string, string> PolicySelections) clashPreview = default;
var detectedUniVpn = UniVpnDiscovery.Find();
bool uniVpnSaveFailed = false;
SyncUniVpn();
Task<int> receiving = Receive();
foreach (var work in context.Queue.GetConsumingEnumerable())
    work();
return receiving.GetAwaiter().GetResult();

async Task<int> Receive()
{
    bool inputFailed = false;
    bool recovered = false;
    bool updateLaunchFailed = false;
    bool updateCleanupFailed = false;
    try
    {
        workspace.BeginRecoveryCheck();
        while (await Task.Run(Console.ReadLine) is { } line)
            Reply(line);
    }
    catch (Exception)
    {
        // IPC 进程边界仅返回状态码；异常可能包含请求或系统代理信息。
        inputFailed = true;
    }
    finally
    {
        maintenanceLifetime.Cancel();
        try { recovered = await workspace.CloseAsync(); }
        catch (Exception) { recovered = false; }
        try
        {
            await maintenanceTask;
            await updates.CloseAsync();
            if (recovered && !inputFailed && installOnExit) updates.LaunchPrepared(applicationPid);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or System.ComponentModel.Win32Exception)
        { updateLaunchFailed = true; }
        finally
        {
            try { await updates.DisposeAsync(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { updateCleanupFailed = true; }
            finally { context.Queue.CompleteAdding(); }
        }
    }
    return !recovered ? 3 : updateLaunchFailed ? 4 : updateCleanupFailed ? 5 : inputFailed ? 1 : 0;
}

async Task CompleteMaintenance()
{
    try
    {
        await workspace.RecoveryCheck;
        if (workspace.RecoveryIssue != null) return;
        await updates.CompleteStartupAsync(maintenanceLifetime.Token);
        if (!maintenanceLifetime.IsCancellationRequested && !updates.RecoveryBlocked && updates.Automatic) updates.Check();
    }
    finally { maintenanceReady = true; }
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
            case "completeUpdateStartup":
                if (!maintenanceAcknowledged)
                {
                    maintenanceAcknowledged = true;
                    maintenanceTask = CompleteMaintenance();
                }
                break;
            case "checkUpdate":
                RequireAvailable();
                updates.Check();
                break;
            case "downloadUpdate":
                RequireAvailable();
                updates.Prepare();
                break;
            case "cancelUpdate": updates.Cancel(); break;
            case "setAutomaticUpdate":
                RequireAvailable();
                bool automatic = request.GetProperty("enabled").GetBoolean();
                workspace.SetAutomaticUpdate(automatic);
                updates.SetAutomatic(automatic);
                if (automatic && !updates.Busy) updates.Check();
                break;
            case "setStartup":
                RequireAvailable();
                startupRegistration.SetEnabled(request.GetProperty("enabled").GetBoolean());
                break;
            case "installUpdate":
                RequireAvailable();
                if (request.TryGetProperty("automatic", out var automaticInstall) && automaticInstall.GetBoolean() &&
                    (!workspace.Idle || workspace.UniVpnHasSessions || workspace.CheckingExit ||
                        workspace.UniVpnGateways.Any(workspace.UniVpnCheckingServer)))
                    throw new InvalidDataException("存在正在使用的连接或检测，自动更新等待下次空闲。");
                if (workspace.Dirty || workspace.PolicySelectionDirty || clashPreview.Profile != null)
                    throw new InvalidDataException("请先保存规则并处理配置预览，再重启更新。");
                if (workspace.RecoveryIssue != null)
                    throw new InvalidDataException(workspace.RecoveryIssue);
                if (!updates.State.ready || updates.Busy)
                    throw new InvalidDataException("请先完成更新下载和校验。");
                applicationPid = request.GetProperty("processId").GetInt32();
                installOnExit = true;
                break;
            case "applications":
                Send(id, null, applications: ApplicationDiscovery.Find());
                return;
            case "start": RequireAvailable(); _ = workspace.Start(false); break;
            case "apply":
                RequireAvailable();
                if (!workspace.Running)
                    throw new InvalidDataException("请先启动代理，或保存规则后启动。");
                _ = workspace.ApplyChanges();
                break;
            case "checkExit": workspace.CheckExit(value); break;
            case "checkNetwork": workspace.CheckLocalNetwork(); break;
            case "setCaptureMode":
                RequireAvailable();
                workspace.SetCaptureMode(value);
                break;
            case "setIpv6Enabled":
                RequireAvailable();
                var ipv6 = request.GetProperty("enabled");
                workspace.SetIpv6Enabled(ipv6.ValueKind == JsonValueKind.Null ? null : ipv6.GetBoolean());
                break;
            case "validate": RequireAvailable(); _ = workspace.Start(true); break;
            case "stop": _ = workspace.StopRunning(); break;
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
            case "connectUniVpn":
                RequireAvailable();
                workspace.ConnectUniVpn(request.GetProperty("index").GetInt32(), request.GetProperty("secret").GetString(),
                    request.GetProperty("domain").GetString(), request.GetProperty("tlsName").GetString(),
                    request.TryGetProperty("onDemand", out var onDemand) && onDemand.GetBoolean());
                break;
            case "inspectUniVpn":
                RequireAvailable();
                _ = workspace.InspectUniVpn(request.GetProperty("index").GetInt32());
                break;
            case "trustUniVpnCertificate":
                RequireAvailable();
                workspace.TrustUniVpnCertificate(request.GetProperty("index").GetInt32(), request.GetProperty("sha256").GetString());
                break;
            case "submitUniVpnOtp":
                workspace.SubmitUniVpnOtp(request.GetProperty("index").GetInt32(), request.GetProperty("code").GetString());
                break;
            case "disconnectUniVpn":
                _ = workspace.DisconnectUniVpn(request.GetProperty("index").GetInt32());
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
                clashPreview = (detectedClash.Profile, detectedClash.Uid, detectedClash.SubscriptionName,
                    detectedClash.PolicySelections);
                break;
            case "profile":
                RequireAvailable();
                clashPreview = default;
                if (workspace.ReadProfile(value) is not { } profile)
                    throw new InvalidDataException(workspace.Message);
                CheckClashRules(profile);
                clashPreview = (profile, null, null, null);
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
                        detectedClash.SubscriptionName == pending.SubscriptionName &&
                        detectedClash.PolicySelections.Count == pending.PolicySelections.Count &&
                        detectedClash.PolicySelections.All(pair => pending.PolicySelections.GetValueOrDefault(pair.Key) == pair.Value)
                        ? detectedClash.Profile : null;
                }
                else
                    current = workspace.ReadProfile(pending.Profile.FilePath);
                if (current == null ||
                    !string.Equals(current.FilePath, pending.Profile.FilePath, StringComparison.OrdinalIgnoreCase) ||
                    current.ContentFingerprint != pending.Profile.ContentFingerprint)
                    throw new InvalidDataException("Clash 配置已变化或不可读。请重新预览后导入。");
                CheckClashRules(current);
                workspace.ApplyProfile(current, false, pending.SubscriptionName, pending.PolicySelections);
                break;
            case "setPolicySelection":
                RequireAvailable();
                workspace.SetPolicySelection(request.GetProperty("group").GetString(),
                    request.GetProperty("policy").GetString());
                break;
            case "readClashRules":
                const int pageSize = 50;
                int offset = request.GetProperty("offset").GetInt32();
                if (workspace.Profile is not { } imported || offset < 0 || offset >= imported.RuleCount)
                    throw new InvalidDataException("当前配置没有这一页规则。");
                Send(id, null, imported.ReadRules(offset, pageSize));
                return;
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
                RequireAvailable();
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
            case "quickRoute":
                RequireAvailable();
                var quick = request.GetProperty("rule");
                workspace.SetQuickRule((RuleKind)quick.GetProperty("kind").GetInt32(),
                    quick.GetProperty("target").GetString(), quick.GetProperty("policy").GetString());
                if (!workspace.SaveRules(workspace.RulesPath ?? Path.Combine(Path.GetDirectoryName(statePath), "rules.json")))
                    throw new InvalidDataException(workspace.Message);
                if (workspace.Running) _ = workspace.ApplyChanges();
                else workspace.Report("快捷规则已保存，下次启动生效。");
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
    if (!workspace.UniVpnAutoImport || workspace.UniVpnHasSessions || detectedUniVpn.Gateways.Length == 0 || detectedUniVpn.Incomplete)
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

void RequireAvailable()
{
    if (!maintenanceReady || updates.RecoveryBlocked || installOnExit)
        throw new InvalidDataException(updates.State.error ?? "正在检查更新恢复状态，请稍候。");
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
            update = updates.State,
            updateExitRequested = installOnExit,
            updateRecoveryBlocked = updates.RecoveryBlocked,
            startup = StartupState(),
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
                gateways = workspace.UniVpnGateways.Select(item => new
                    { host = item.Host, port = item.Port, username = item.Username,
                        certificateSha256 = item.CertificateSha256, serverIdentity = workspace.UniVpnServer(item),
                        checkingServer = workspace.UniVpnCheckingServer(item),
                        policy = Profile.UniVpnPolicy(item), connection = workspace.UniVpnState(item) }),
            },
            issue = workspace.ProfileIssue,
            rulesRestoreIssue = workspace.RulesRestoreIssue,
            recoveryIssue = workspace.RecoveryIssue,
            core = workspace.CoreName,
            capture = new
            {
                mode = workspace.CaptureMode, active = workspace.CaptureActive,
                ipv6Override = workspace.EnableIpv6, configuredIpv6 = workspace.ConfiguredIpv6,
                effectiveIpv6 = workspace.EffectiveIpv6,
                receivedPackets = workspace.CaptureStats?.ReadPackets ?? 0,
                returnedPackets = (workspace.CaptureStats?.NatReplyPackets ?? 0) +
                    (workspace.CaptureStats?.RawInjectedPackets ?? 0),
                droppedPackets = workspace.CaptureStats?.DroppedPackets ?? 0
            },
            policies = workspace.Profile?.Policies ?? Array.Empty<string>(),
            policyGroups = workspace.PolicyGroups,
            hasRuleFile = workspace.RulesPath != null,
            status = !maintenanceReady ? "正在检查更新恢复" : updates.RecoveryBlocked ? "更新恢复待处理" :
                installOnExit ? "正在准备重启更新" : workspace.State,
            running = workspace.Running,
            busy = workspace.Busy || !maintenanceReady || updates.RecoveryBlocked || installOnExit,
            canCancel = workspace.CanCancel,
            canStart = workspace.CanStart && maintenanceReady && !updates.RecoveryBlocked && !installOnExit,
            validated = workspace.Validated,
            dirty = workspace.Dirty || workspace.PolicySelectionDirty,
            policySelectionDirty = workspace.PolicySelectionDirty,
            pendingChanges = workspace.PendingChanges,
            coreProcessId = workspace.CoreProcessId,
            checkingExit = workspace.CheckingExit,
            exitCheck = workspace.ExitCheck,
            network = new { localAddresses = workspace.LocalAddresses, issue = workspace.LocalNetworkIssue },
            activeConnections = workspace.ActiveConnections,
            connectionsIssue = workspace.ConnectionsIssue,
            monitoringConnections,
            connectionsStale,
            logs = workspace.Logs,
            message = workspace.RecoveryIssue ?? workspace.Message,
            warning = workspace.RecoveryIssue != null || workspace.Warning,
            rules = workspace.Rules.Select(rule => new { kind = (int)rule.Kind, target = rule.Target, port = rule.Port, policy = rule.Policy }),
            addresses = Applications().Prepend(null).Select(key => new { key, port = workspace.GetPort(key), activePort = workspace.ActivePort(key) }),
            records = workspace.Connections.Select(record => new { time = record.Time.ToString("HH:mm:ss"), target = record.Target,
                outlet = record.Outlet, problem = record.Problem, matchedRule = record.MatchedRule,
                host = record.Host, port = record.Port, process = record.Process })
        }
    };
    Console.WriteLine(JsonSerializer.Serialize(payload));
}

object StartupState()
{
    try { return new { enabled = startupRegistration.Enabled,
        available = File.Exists(Path.Combine(applicationDirectory, "RoutingStudio.exe")), error = (string)null }; }
    catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or IOException)
    { return new { enabled = false, available = false, error = "无法读取 Windows 登录启动设置，请检查当前用户权限。" }; }
}

sealed class BridgeContext : SynchronizationContext, IDisposable
{
    internal readonly BlockingCollection<Action> Queue = new();
    public override void Post(SendOrPostCallback callback, object state) => Queue.Add(() => callback(state));
    public void Dispose() => Queue.Dispose();
}
