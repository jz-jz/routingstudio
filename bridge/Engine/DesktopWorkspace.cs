using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Net;
using System.Text.Json;

namespace RoutingStudio;

internal sealed class RuleEntry
{
    public RuleKind Kind { get; set; }
    public string Target { get; set; }
    public string Port { get; set; }
    public string Policy { get; set; }
    public bool Enabled { get; set; } = true;
}

internal sealed record ExitCheckResult(string entry, string proxyIp, string localIp, string error, string checkedAt,
    string proxySource, string localSource);
internal sealed record LocalNetworkAddress(string name, string address);

internal sealed partial class DesktopWorkspace
{
    private static readonly TimeSpan MonitorInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MonitorTimeout = TimeSpan.FromSeconds(3);
    private const string RecoveryMessage = "网络接管资源尚未确认恢复，请点击「重试恢复」查看处理结果。";
    private readonly WorkspaceSettings settings;
    private readonly UniVpnCoordinator uniVpn = new();
    private readonly Dictionary<(string Host, int Port), UniVpnServerIdentity> uniVpnServers = new();
    private readonly HashSet<(string Host, int Port)> uniVpnServerChecks = new();
    private readonly string workspaceId;
    private readonly string recoveryDirectory;
    private readonly CancellationTokenSource shutdown = new();
    private ProxyEngine engine;
    private SystemCaptureSession capture;
    private CancellationTokenSource operation;
    private Task pending = Task.CompletedTask;
    private Task recoveryCheck = Task.CompletedTask;
    private Task captureObserver = Task.CompletedTask;
    private Task<bool> stopTask = Task.FromResult(true);
    private Task<bool> closeTask;
    private AggregateException recoveryFailure;
    private readonly List<SystemCaptureSession> recoverySessions = new();
    internal IReadOnlyList<NetworkRecoveryDiagnostic> RecoveryDetails { get; private set; } = [];
    private bool recovering;
    private bool closing;
    private bool stopping;
    private bool runtimePending;
    private readonly Dictionary<string, string> pendingPolicyChoices = new(StringComparer.Ordinal);
    private bool profileNeedsConfirmation;
    private Task exitProbe = Task.CompletedTask;
    private CancellationTokenSource exitCancellation;
    private CancellationTokenSource monitorCancellation;
    private Task monitorTask = Task.CompletedTask;
    private DateTime lastMonitorAttempt;
    private DateTime? lastMonitorSnapshot;

    internal Profile Profile { get; private set; }
    internal string ProfileIssue => profileNeedsConfirmation
        ? "Clash 分流配置待确认。请在「配置」重新预览，并确认导入。" : ProfileIssueWithOverrides;
    private string PolicyFingerprint => ClashSource is { } source
        ? $"{source}:{Profile.RoutingFingerprint ?? Profile.ContentFingerprint}" : null;
    internal string ClashSubscriptionName => Profile == null ? null : settings.ClashSubscriptionName;
    internal string CoreName => "RoutingStudio 自研核心";
    internal string CaptureMode => settings.CaptureMode;
        internal bool? EnableIpv6 => settings.EnableIpv6;
        internal bool? ConfiguredIpv6 => Profile?.ConfiguredIpv6;
        internal bool? EffectiveIpv6 => Running ? engine.AllowIpv6 : settings.EnableIpv6 ?? Profile?.ConfiguredIpv6;
    internal bool CaptureActive => capture?.Active == true;
    internal NativeTunCaptureStats CaptureStats => capture?.Stats;
    internal void SetCaptureMode(string mode)
    {
        if (!Idle) throw new InvalidDataException("请先停止代理，再更换流量接入模式。");
        settings.SetCaptureMode(mode);
        Validated = false;
    }
        internal void SetIpv6Enabled(bool? enabled)
        {
            settings.SetIpv6Enabled(enabled);
            runtimePending = Running;
            Validated = false;
        }
    internal string RulesPath { get; private set; }
    internal string RulesRestoreIssue { get; private set; }
    internal string RecoveryIssue => recoveryFailure == null ? null : RecoveryDetails.Count == 0 ? RecoveryMessage :
        new NetworkRecoveryReport(RecoveryDetails, []).RecoveryMessage + " 请点击「重试恢复」。";
    internal bool Dirty { get; private set; }
    internal bool PolicySelectionDirty => pendingPolicyChoices.Count != 0;
    internal bool PendingChanges => Running && (runtimePending || RuleChangesDirty || PolicySelectionDirty);
    internal PolicyGroupState[] PolicyGroups => Profile?.PolicyGroups(CurrentPolicyChoices()) ?? [];

    private IReadOnlyDictionary<string, string> CurrentPolicyChoices()
    {
        var choices = settings.PolicyChoices(PolicyFingerprint);
        foreach (var pair in pendingPolicyChoices) choices[pair.Key] = pair.Value;
        return choices;
    }

    internal int? CoreProcessId => Running ? engine.ProcessId : null;
    internal bool CheckingExit => exitCancellation != null;
    internal ExitCheckResult ExitCheck { get; private set; }
    internal LocalNetworkAddress[] LocalAddresses { get; private set; } = [];
    internal LocalNetworkAddress[] LocalMachineAddresses { get; private set; } = [];
    internal string LocalNetworkIssue { get; private set; }
    internal ActiveConnection[] ActiveConnections { get; private set; } = [];
    internal string ConnectionsIssue { get; private set; }
    internal ObservableCollection<RuntimeLog> Logs { get; } = new();
    internal bool Running => engine != null && !stopping;
    internal bool Busy => recovering || closing || operation != null || stopping;
    internal bool CanCancel => !stopping && !closing && operation != null && !operation.IsCancellationRequested;
    internal bool Stopping => stopping;
    internal bool Idle => !Busy && !Running;
    internal bool CanStart => Idle && Profile != null && ProfileIssue == null &&
        RulesRestoreIssue == null && RecoveryIssue == null;
    internal bool Validated { get; private set; }
    internal string State { get; private set; } = "已停止";
    internal string Message { get; private set; } = "";
    internal bool Warning { get; private set; }
    internal bool UniVpnAutoImport => settings.UniVpnAutoImport;
    internal bool AutomaticUpdate => settings.AutomaticUpdate;
    internal void SetAutomaticUpdate(bool enabled) => settings.SetAutomaticUpdate(enabled);
    internal UniVpnGateway[] UniVpnGateways => settings.UniVpnGateways;
    internal bool UniVpnHasSessions => uniVpn.HasSessions;
    internal UniVpnConnectionState UniVpnState(UniVpnGateway gateway) => uniVpn.GetState(gateway);
    internal void SaveUniVpn(UniVpnGateway[] gateways, bool autoImport)
    {
        gateways = settings.MergeUniVpn(gateways);
        if (Running && !UniVpnGateways.SequenceEqual(gateways))
            throw new InvalidDataException("请先停止代理再更换 UniVPN 账号列表；运行中的规则可以直接热更新。");
        if (uniVpn.HasSessions && !UniVpnGateways.SequenceEqual(gateways))
            throw new InvalidDataException("请先断开 UniVPN 会话，再更换已保存的站点账号。");
        settings.SaveUniVpn(gateways, autoImport);
        Profile ??= gateways.Length > 0 ? RoutingStudio.Profile.ForUniVpn(gateways) : null;
        Profile?.SetUniVpn(gateways);
        runtimePending = Running;
        Validated = false;
        Log("info", "工作区", $"已保存 {gateways.Length} 个 UniVPN 站点，可在账号窗口发起本次认证。");
    }

    private UniVpnGateway SavedUniVpn(int index) => index >= 0 && index < UniVpnGateways.Length
        ? UniVpnGateways[index] : throw new InvalidDataException("该 UniVPN 站点已不存在，请重新打开列表。");

    internal void ConnectUniVpn(int index, string secret, string domain, string tlsName, bool onDemand = false)
    {
        UniVpnGateway gateway = SavedUniVpn(index);
        uniVpn.Connect(gateway, secret, string.IsNullOrWhiteSpace(domain) ? gateway.Host : domain.Trim(),
            string.IsNullOrWhiteSpace(tlsName) ? gateway.Host : tlsName.Trim(), onDemand);
    }

    internal UniVpnServerIdentity UniVpnServer(UniVpnGateway gateway) => uniVpnServers.GetValueOrDefault((gateway.Host, gateway.Port));
    internal bool UniVpnCheckingServer(UniVpnGateway gateway) => uniVpnServerChecks.Contains((gateway.Host, gateway.Port));

    internal async Task InspectUniVpn(int index)
    {
        UniVpnGateway gateway = SavedUniVpn(index);
        var key = (gateway.Host, gateway.Port);
        if (!uniVpnServerChecks.Add(key)) return;
        try
        {
            var identity = await UniVpnServerProbe.InspectAsync(gateway, shutdown.Token);
            uniVpnServers[key] = identity;
            // 身份恢复与无账号协议探测分开判断，认证域不同不能继续锁住已修复的证书状态。
            if (gateway.CertificateSha256 == null ? identity.certificateTrusted :
                string.Equals(gateway.CertificateSha256, identity.certificateSha256, StringComparison.OrdinalIgnoreCase) &&
                DateTime.UtcNow >= DateTime.Parse(identity.validFrom, null, System.Globalization.DateTimeStyles.RoundtripKind) &&
                DateTime.UtcNow <= DateTime.Parse(identity.validTo, null, System.Globalization.DateTimeStyles.RoundtripKind))
                uniVpn.ClearCertificateFailure(gateway);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        finally
        {
            uniVpnServerChecks.Remove(key);
            Changed?.Invoke();
        }
    }

    internal void TrustUniVpnCertificate(int index, string sha256)
    {
        UniVpnGateway gateway = SavedUniVpn(index);
        if (uniVpn.GetState(gateway).status is "armed" or "connecting" or "waitingOtp" or "authenticated" or "disconnecting")
            throw new InvalidDataException("请先断开此 UniVPN 账号，再确认网关证书。");
        UniVpnServerIdentity identity = UniVpnServer(gateway);
        if (identity == null || identity.error != null || identity.protocol == null || sha256 != identity.certificateSha256 ||
            DateTime.UtcNow < DateTime.Parse(identity.validFrom, null, System.Globalization.DateTimeStyles.RoundtripKind) ||
            DateTime.UtcNow > DateTime.Parse(identity.validTo, null, System.Globalization.DateTimeStyles.RoundtripKind))
            throw new InvalidDataException("请重新检查网关，并确认当前有效证书的完整 SHA-256 指纹。");
        var gateways = UniVpnGateways.ToArray();
        gateways[index] = gateway with { CertificateSha256 = sha256 };
        settings.SaveUniVpn(gateways, UniVpnAutoImport);
        Profile?.SetUniVpn(gateways);
        uniVpn.ClearCertificateFailure(gateway);
    }

    internal void SubmitUniVpnOtp(int index, string code) => uniVpn.SubmitOtp(SavedUniVpn(index), code);

    internal Task DisconnectUniVpn(int index)
    {
        var gateway = SavedUniVpn(index);
        var disconnect = uniVpn.DisconnectAsync(gateway);
        if (gateway.AutoScope != null) settings.SetUniVpnAutoScope(gateway, null);
        return disconnect;
    }

    internal void SetUniVpnUsername(int index, string username)
    {
        if (Running) throw new InvalidDataException("请先停止代理，再修改 UniVPN 出口账号。");
        if (username == null || (username.Length > 0 && !UniVpnDiscovery.ValidUsername(username)))
            throw new InvalidDataException("用户名须为 1 到 128 个可见字符；留空可清除。");
        var gateways = UniVpnGateways.ToArray();
        if (index < 0 || index >= gateways.Length)
            throw new InvalidDataException("该 UniVPN 站点已不存在，请重新打开列表。");
        if (uniVpn.GetState(gateways[index]).status is "armed" or "connecting" or "waitingOtp" or "authenticated" or "disconnecting")
            throw new InvalidDataException("请先断开此 UniVPN 账号，再修改用户名。");
        var gateway = gateways[index];
        gateways[index] = gateway with
        {
            Username = username.Length == 0 ? null : username,
            // 补填或更改用户名不能让已经保存的规则、默认出口和别名失去引用。
            PolicyId = gateway.PolicyId ?? RoutingStudio.Profile.UniVpnPolicyId(gateway)
        };
        settings.SaveUniVpn(gateways, UniVpnAutoImport, false);
        Profile?.SetUniVpn(gateways);
        runtimePending = Running;
        Validated = false;
        Log("info", "工作区", "已更新 UniVPN 站点用户名，仅保存在当前工作区。");
    }
    internal ObservableCollection<RouteRule> Rules { get; } = new();
    internal ObservableCollection<ConnectionRecord> Connections { get; } = new();
    internal event Action Changed;

    internal DesktopWorkspace(string settingsPath, string workspaceId)
    {
        this.workspaceId = workspaceId;
        recoveryDirectory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath))!, "network-recovery");
        try { settings = new WorkspaceSettings(settingsPath); }
        catch (Exception error) when (error is InvalidDataException || IsFileError(error))
        {
            settings = new WorkspaceSettings(settingsPath, false);
            Report("无法读取之前的工作区设置。可以重新导入配置。", true);
        }
        if (settings.ProfilePath != null)
        {
            Profile = ReadProfile(settings.ProfilePath);
            profileNeedsConfirmation = Profile != null &&
                (settings.ProfileRoutingFingerprint is { } routing
                    ? routing != Profile.RoutingFingerprint
                    : settings.ProfileFingerprint is { } content && content != Profile.ContentFingerprint);
            if (Profile != null && !profileNeedsConfirmation)
                settings.ImportPolicyChoices(PolicyFingerprint, null, settings.ProfileFingerprint ?? Profile.ContentFingerprint);
            if (ProfileIssue != null)
                Report(ProfileIssue, true);
        }
        if (Profile == null && UniVpnGateways.Length > 0 && settings.ProfilePath == null)
            Profile = RoutingStudio.Profile.ForUniVpn(UniVpnGateways);
        if (settings.RulesPath != null)
        {
            RouteRule[] restored = Profile == null ? null : ReadRules(settings.RulesPath, restoring: true);
            if (restored != null)
                ReplaceRules(restored, settings.RulesPath);
            else
            {
                RulesRestoreIssue = "未能恢复上次保存的规则。请重新打开规则文件后再启动。";
                Report(RulesRestoreIssue, true);
            }
        }
        ReadLocalAddresses();
        Log("info", "工作区", "工作区已打开。连接监控仅包含本工作台代理的流量。");
        if (UniVpnGateways.Length > 0)
            Log("info", "工作区", $"已恢复 {UniVpnGateways.Length} 个 UniVPN 站点信息。");
    }


    internal void BeginRecoveryCheck()
    {
        if (recovering) return;
        recovering = true;
        State = "正在检查网络恢复";
        recoveryCheck = ConfirmPreviousRecoveryAsync();
    }

    internal Task RecoveryCheck => recoveryCheck;

    private async Task ConfirmPreviousRecoveryAsync()
    {
        var cleanup = new NetworkCleanup();
        await cleanup.TryAsync(() => Task.Run(() => SystemProxyLease.RecoverPrevious(recoveryDirectory)));
        RecordRecoveryFailure(cleanup);
        State = RecoveryIssue == null ? "已停止" : "恢复未确认";
        recovering = false;
        Changed?.Invoke();
    }

    internal Task RetryRecoveryAsync()
    {
        if (!Idle) throw new InvalidDataException("请等待当前操作结束后再恢复网络。");
        recovering = true;
        State = "正在恢复网络";
        return recoveryCheck = RetryRecoveryCoreAsync();
    }

    private async Task RetryRecoveryCoreAsync()
    {
        // IPC 先返回恢复中的状态，资源核验不在命令分发栈上同步等待。
        await Task.Yield();
        var cleanup = new NetworkCleanup();
        var elapsed = Stopwatch.StartNew();
        try
        {
            foreach (var session in recoverySessions.ToArray())
            {
                try
                {
                    var report = await session.RetryRecoveryAsync();
                    if (report.Confirmed) recoverySessions.Remove(session);
                    else cleanup.Add(new NetworkRecoveryException(report));
                }
                catch (Exception error) { cleanup.Add(new NetworkRecoveryException(new(
                    [NetworkRecoveryDiagnostic.FromException(NetworkRecoveryStage.Capture, error)], []))); }
            }
            if (recoverySessions.Count == 0)
                await cleanup.TryAsync(() => Task.Run(() => SystemProxyLease.RecoverPrevious(recoveryDirectory)));
            recoveryFailure = null;
            RecoveryDetails = [];
            RecordRecoveryFailure(cleanup);
            State = RecoveryIssue == null ? "已停止" : "恢复未确认";
            if (RecoveryIssue == null) Report("网络恢复已确认，可以重新启动代理。");
            else Report(RecoveryIssue, true);
            Log(RecoveryIssue == null ? "info" : "warning", "网络恢复",
                $"本次核验耗时 {elapsed.ElapsedMilliseconds} ms，{(RecoveryIssue == null ? "已确认恢复" : "仍有资源待确认")}。");
        }
        finally { recovering = false; Changed?.Invoke(); }
    }

    internal void Poll()
    {
        while (uniVpn.TryReadLog(out RuntimeLog log))
            AppendLog(log);
        if (capture != null)
            while (capture.TryReadLog(out RuntimeLog captureLog)) AppendLog(captureLog);
        if (!Running)
            return;
        DrainConnections();
        if (capture != null && capture.Completion.IsCompleted)
        {
            _ = StopRunning("系统流量接入已中断，正在恢复本应用接管的网络设置。请检查运行日志后重试。", true);
            return;
        }
        if (engine.HasExited)
        {
            _ = StopRunning("代理核心意外退出。请在「配置」中校验后重启。", true);
            return;
        }
        if (monitorCancellation is { IsCancellationRequested: false } monitor &&
            monitorTask.IsCompleted && DateTime.UtcNow - lastMonitorAttempt >= MonitorInterval)
        {
            lastMonitorAttempt = DateTime.UtcNow;
            monitorTask = RefreshConnections(engine, monitor.Token);
        }
    }

    private async Task RefreshConnections(ProxyEngine current, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(MonitorTimeout);
        try
        {
            ActiveConnection[] connections = await current.ReadConnectionsAsync(deadline.Token);
            if (!cancellation.IsCancellationRequested && engine == current && Running)
            {
                ActiveConnections = connections;
                lastMonitorSnapshot = DateTime.UtcNow;
                ConnectionsIssue = null;
            }
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException
            or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            if (!cancellation.IsCancellationRequested && engine == current && Running)
            {
                const string issue = "实时连接列表暂时无法读取；代理继续运行，可查看连接记录和运行日志。";
                if (ConnectionsIssue != issue)
                    Log("warning", "连接监控", issue);
                ConnectionsIssue = issue;
            }
        }
        finally { Changed?.Invoke(); }
    }

    internal (bool Fresh, bool Stale) ConnectionFreshness()
    {
        if (!Running || lastMonitorSnapshot is not { } snapshot)
            return (false, false);
        bool stale = ConnectionsIssue != null || DateTime.UtcNow - snapshot >= MonitorInterval + MonitorTimeout;
        return (!stale, stale);
    }

    internal Profile ReadProfile(string path)
    {
        try
        {
            path = Path.GetFullPath(path);
            if (settings.IsSettingsFile(path))
                throw new InvalidDataException("请选择原始 Clash 配置文件。");
            var profile = new Profile(path, workspaceId);
            profile.SetUniVpn(UniVpnGateways);
            return profile;
        }
        catch (InvalidDataException error) { Report(error.Message, true); }
        catch (Exception error) when (IsFileError(error)) { Report("无法读取 Clash 配置。请检查文件位置、权限和编码。", true); }
        return null;
    }

    internal void CheckClashRules(Profile profile, bool reset = false)
    {
        if (PolicySelectionDirty)
            throw new InvalidDataException("请先保存当前策略组选择，再导入其他配置。");
        if (ImportedRuleSelectionDirty)
            throw new InvalidDataException("请先保存当前 Clash 规则的启停修改，再导入其他配置。");
        // Clash 导入结果只包含原配置出口；当前工作区的 UniVPN 账号仍需作为可选出口参与规则校验。
        profile.SetUniVpn(UniVpnGateways);
        if (!reset && Rules.Any(rule => rule.Enabled && !profile.Policies.Contains(rule.Policy)))
            throw new InvalidDataException("新配置缺少现有规则使用的出口。请在「规则」中调整或停用相关规则并保存。");
    }

    internal void ApplyProfile(Profile profile, bool reset, string subscriptionName = null,
        IReadOnlyDictionary<string, string> importedChoices = null, string subscriptionUid = null)
    {
        // 预览后仍可能编辑策略组或规则，确认时必须重新检查。
        CheckClashRules(profile, reset);
        // 同一个已确认的文件从手动入口重导时，保留其原订阅归属和规则覆盖。
        if (subscriptionUid == null && !profileNeedsConfirmation && Profile?.HasSameRouting(profile) == true &&
            string.Equals(Profile.FilePath, profile.FilePath, StringComparison.OrdinalIgnoreCase))
        {
            subscriptionUid = settings.ClashSubscriptionUid;
            subscriptionName = settings.ClashSubscriptionName;
        }
        InvalidateApplicationRoutes();
        runtimePending = Running;
        Profile = profile;
        importedRulesRevision = Guid.NewGuid().ToString("N");
        profileNeedsConfirmation = false;
        Validated = false;
        settings.ProfilePath = profile.FilePath;
        settings.ProfileFingerprint = profile.ContentFingerprint;
        settings.ProfileRoutingFingerprint = profile.RoutingFingerprint;
        settings.ClashSubscriptionName = subscriptionName;
        settings.ClashSubscriptionUid = subscriptionUid;
        settings.ImportPolicyChoices(PolicyFingerprint, importedChoices);
        if (reset)
            ReplaceRules(Array.Empty<RouteRule>(), null);
        var issue = ProfileIssue;
        Report(issue ?? "已导入配置。", issue != null);
        Remember();
    }

    internal void SetPolicySelection(string group, string policy)
    {
        if (Profile == null) throw new InvalidDataException("请先导入配置。");
        NativeRoutingPlan.ValidatePolicyName(group);
        NativeRoutingPlan.ValidatePolicyName(policy);
        if (!Profile.HasPolicyGroup(group))
            throw new InvalidDataException("当前配置中没有这个 select 策略组。");
        if (!Profile.HasPolicyOption(group, policy))
            throw new InvalidDataException("所选出口不属于当前策略组；订阅组请先校验配置以加载成员。");
        var saved = settings.PolicyChoices(PolicyFingerprint);
        if (saved.GetValueOrDefault(group) == policy) pendingPolicyChoices.Remove(group);
        else pendingPolicyChoices[group] = policy;
        Validated = false;
        Changed?.Invoke();
    }

    private bool SavePolicySelections()
    {
        if (!PolicySelectionDirty) return true;
        try
        {
            settings.SavePolicyChoices(PolicyFingerprint, pendingPolicyChoices);
            pendingPolicyChoices.Clear();
            runtimePending = Running;
            return true;
        }
        catch (Exception error) when (IsFileError(error))
        {
            Report("无法保存策略组选择，请检查工作区权限。", true);
            return false;
        }
    }


    internal RouteRule[] ReadRules(string path, bool restoring = false)
    {
        try
        {
            RuleEntry[] entries = WorkspaceSettings.Read<RuleEntry[]>(path);
            if (entries == null || entries.Any(entry => entry == null || entry.Target == null ||
                entry.Port == null || (!restoring && entry.Enabled && !Profile.Policies.Contains(entry.Policy))))
                throw new InvalidDataException("规则文件无效，或引用了当前配置缺少的出口。");
            return entries.Select(entry => new RouteRule(entry.Kind, entry.Target, entry.Port, entry.Policy, entry.Enabled)).ToArray();
        }
        catch (InvalidDataException error) { Report(error.Message, true); }
        catch (ArgumentException error) { Report(error.Message, true); }
        catch (Exception error) when (IsFileError(error)) { Report("无法读取规则文件。请检查文件位置、权限和编码。", true); }
        return null;
    }

    internal void LoadRules(RouteRule[] rules, string path)
    {
        runtimePending = Running;
        ReplaceRules(rules, path);
        Report($"已打开 {rules.Length} 条规则。");
        Remember();
    }

    private void ReplaceRules(RouteRule[] rules, string path)
    {
        if (path != null)
            path = Path.GetFullPath(path);
        Rules.Clear();
        foreach (RouteRule rule in rules)
            Rules.Add(rule);
        RulesPath = settings.RulesPath = path;
        RulesRestoreIssue = null;
        Dirty = false;
        Validated = false;
    }

    internal void SetQuickRule(RuleKind kind, string target, string policy)
    {
        if (Profile == null) throw new InvalidDataException("请先导入配置。");
        if (RulesRestoreIssue != null) throw new InvalidDataException(RulesRestoreIssue);
        if (kind is not (RuleKind.Application or RuleKind.Domain))
            throw new InvalidDataException("快捷分流仅支持应用进程或域名。");
        if (!Profile.Policies.Contains(policy)) throw new InvalidDataException("请选择配置中的出口。");
        var rule = new RouteRule(kind, target, "", policy);
        // 相同条件只保留最新选择；置顶后不会被已有的宽泛规则遮蔽。
        for (int index = Rules.Count - 1; index >= 0; index--)
            if (Rules[index].Kind == rule.Kind &&
                string.Equals(Rules[index].Target, rule.Target, StringComparison.OrdinalIgnoreCase))
                Rules.RemoveAt(index);
        Rules.Insert(0, rule);
        MarkEdited();
    }

    internal void MarkEdited()
    {
        InvalidateApplicationRoutes();
        Dirty = true;
        runtimePending = Running;
        Validated = false;
        Changed?.Invoke();
    }

    internal bool SaveRules(string path)
    {
        if (RulesRestoreIssue != null)
        {
            Report(RulesRestoreIssue, true);
            return false;
        }
        try
        {
            path = Path.GetFullPath(path);
            if (!IndependentPath(path, false))
                return false;
            WorkspaceSettings.WriteRules(path, Rules.Select(rule => new RuleEntry
            {
                Kind = rule.Kind, Target = rule.Target, Port = rule.Port, Policy = rule.Policy, Enabled = rule.Enabled
            }).ToArray());
            RulesPath = settings.RulesPath = path;
            if (!SaveRoutingSelections()) return false;
            settings.Save();
            Dirty = false;
            Report("规则已保存。");
            return true;
        }
        catch (InvalidDataException error) { Report(error.Message, true); }
        catch (Exception error) when (IsFileError(error)) { Report("保存失败。请检查目标目录是否可写。", true); }
        return false;
    }

    internal bool ExportRules(string path)
    {
        try
        {
            path = Path.GetFullPath(path);
            if (!IndependentPath(path, true))
                return false;
            WorkspaceSettings.WriteText(path, Profile.ExportWithOverrides(Rules, DisabledImportedRules));
            Report("已导出 Clash 脚本。");
            return true;
        }
        catch (Exception error) when (IsFileError(error)) { Report("导出失败。请检查目标目录是否可写。", true); }
        return false;
    }

    private bool IndependentPath(string path, bool exporting)
    {
        if (settings.IsSettingsFile(path) || string.Equals(path, Profile.FilePath, StringComparison.OrdinalIgnoreCase) ||
            (exporting && string.Equals(path, RulesPath, StringComparison.OrdinalIgnoreCase)))
        {
            Report("请选择独立的目标文件。", true);
            return false;
        }
        return true;
    }

    private void Remember()
    {
        try { settings.Save(); }
        catch (Exception error) when (IsFileError(error)) { Report("无法写入工作区设置。请检查便携目录是否可写。", true); }
    }

    internal int GetPort(string name) => settings.GetPort(name);
    internal int ActivePort(string name) => !Running || !engine.EndpointsKnown ? 0 : name == null ? engine.Endpoints.DefaultPort :
        engine.Endpoints.Applications.TryGetValue(name, out int port) ? port : 0;

    internal void SetPort(string name, int port)
    {
        if (name == null && Running && CaptureMode == "tun" && port != GetPort(null))
            throw new InvalidDataException("系统分流运行时默认入口保持固定；规则和应用入口支持热更新。更改默认端口请先停止代理。");
        settings.SetPort(name, port, ActivePort(name));
        runtimePending = Running;
        Validated = false;
    }

    internal Task ApplyChanges()
    {
        if (!Running || Busy)
            return pending;
        if (!engine.EndpointsKnown)
            throw new InvalidDataException("无法确认当前运行配置，请先停止代理，再重新启动。");
        runtimePending = true;
        if (!SavePendingRules())
            return Task.CompletedTask;
        pending = ReloadCore();
        return pending;
    }

    private async Task ReloadCore()
    {
        InvalidateApplicationRoutes();
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        State = "正在热更新";
        Report("正在校验并应用配置，代理继续运行。");
        try
        {
            RouteRule[] rules = Rules.ToArray();
            ProxyEndpoints endpoints = settings.GetEndpoints(rules, engine.Endpoints.ProbePort);
            var activePorts = new HashSet<int>(engine.Endpoints.Applications.Values) { engine.Endpoints.DefaultPort };
            foreach (int port in endpoints.Applications.Values.Prepend(endpoints.DefaultPort).Where(port => !activePorts.Contains(port)))
                ProxyEngine.CheckPort(port);
            var profile = Profile;
            string configuration = await profile.RuntimeConfigAsync(rules, endpoints, cancellation.Token,
                settings.PolicyChoices(PolicyFingerprint), settings.EnableIpv6, DisabledImportedRules);
            using (var validation = new ProxyEngine(endpoints))
            {
                if (!await validation.SubmitAsync(configuration, true, cancellation.Token))
                    throw new InvalidDataException(validation.Failure ?? "新配置校验失败，当前代理继续使用原配置。");
            }
            cancellation.Token.ThrowIfCancellationRequested();
            await engine.ReloadAsync(configuration, endpoints, cancellation.Token, shutdown.Token);
            runtimePending = false;
            Validated = true;
            exitCancellation?.Cancel();
            ExitCheck = null;
            Report("配置已热更新，新连接按新规则分流；已有连接继续保持。");
        }
        catch (OperationCanceledException) { Report(Running ? "已取消热更新，原代理继续运行。" : "核心已退出，热更新已取消。", true); }
        catch (InvalidDataException error)
        {
            if (Running && !engine.EndpointsKnown)
            {
                exitCancellation?.Cancel();
                ExitCheck = null;
            }
            Report(error.Message, true);
        }
        catch (SocketException) { Report("新入口端口无法绑定，原代理继续运行。请更换端口后重新应用。", true); }
        catch (ObjectDisposedException) when (!Running) { Report("核心已退出，请检查后重新启动代理。", true); }
        catch (Exception error) when (IsFileError(error)) { Report("无法保存或读取新配置，原代理继续运行。", true); }
        finally
        {
            State = Stopping ? "正在停止" : Running ? "运行中" : "已停止";
            operation = null;
            Changed?.Invoke();
        }
    }

    internal void CheckExit(string application)
    {
        int port = ActivePort(application);
        if (port == 0 || Busy || CheckingExit)
            throw new InvalidDataException("请先启动这个代理入口，并等待当前操作完成。");
        exitProbe = ProbeExit(application, port);
    }

    internal void CheckLocalNetwork()
    {
        if (Busy || CheckingExit)
            throw new InvalidDataException("请等待当前操作或网络检测完成。");
        exitProbe = ProbeExit(null, 0);
    }

    private async Task ProbeExit(string application, int port)
    {
        using var cancellation = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        exitCancellation = cancellation;
        ExitCheck = null;
        ReadLocalAddresses();
        Log("info", "出口检测", "开始检测网络出口，依次使用 ipify、Cloudflare 和 Amazon HTTPS 检测服务。");
        Changed?.Invoke();
        try
        {
            Task<IpProbeResult> local = ExitIpDetection.ReadAsync(0, deadline.Token);
            Task<IpProbeResult> proxy = port == 0 ? Task.FromResult(new IpProbeResult(null, null, null))
                : ExitIpDetection.ReadAsync(port, deadline.Token);
            var results = await Task.WhenAll(proxy, local);
            if (cancellation.IsCancellationRequested)
                return;
            ExitCheck = new ExitCheckResult(port == 0 ? "本机网络" : application ?? "默认入口", results[0].Ip, results[1].Ip,
                results[0].Error == null && results[1].Error == null ? null :
                string.Join("；", new[] { results[0].Error == null ? null : "代理入口：" + results[0].Error,
                    results[1].Error == null ? null : "本机当前网络：" + results[1].Error }.Where(message => message != null)),
                DateTime.Now.ToString("HH:mm:ss"), results[0].Source, results[1].Source);
            if (port != 0)
                Log(results[0].Error == null ? "info" : "warning", "出口检测",
                    results[0].Error == null ? "所选代理入口已获得出口 IP。" : "所选代理入口未能完成出口检测。");
            if (results[1].Error != null)
                Log("warning", "出口检测", "本机当前网络：" + results[1].Error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            ExitCheck = new ExitCheckResult(port == 0 ? "本机网络" : application ?? "默认入口", null, null,
                "网络检测超时，请检查网络后重试。", DateTime.Now.ToString("HH:mm:ss"), null, null);
        }
        finally
        {
            exitCancellation = null;
            Changed?.Invoke();
        }
    }

    private void ReadLocalAddresses()
    {
        try
        {
            LocalMachineAddresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(network => network.OperationalStatus == OperationalStatus.Up &&
                    network.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(network => network.GetIPProperties().UnicastAddresses
                    .Where(item => !IPAddress.IsLoopback(item.Address) &&
                        item.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                    .Select(item => new LocalNetworkAddress(network.Name, item.Address.ToString())))
                .ToArray();
            LocalAddresses = LocalMachineAddresses.Where(item => !IPAddress.Parse(item.address).IsIPv6LinkLocal).ToArray();
            LocalNetworkIssue = null;
        }
        catch (NetworkInformationException)
        {
            LocalAddresses = [];
            LocalMachineAddresses = [];
            LocalNetworkIssue = "系统未能读取本机网络接口。";
        }
    }

    internal Task Start(bool check)
    {
        if ((RecoveryIssue ?? RulesRestoreIssue ?? ProfileIssue) is { } issue)
            throw new InvalidDataException(issue);
        if (recovering) throw new InvalidDataException("正在检查上一次系统代理是否已恢复。");
        if (CanStart)
        {
            if (!check && !SavePendingRules())
                return Task.CompletedTask;
            pending = RunCore(check);
        }
        return pending;
    }

    private async Task RunCore(bool check)
    {
        InvalidateApplicationRoutes();
        var elapsed = Stopwatch.StartNew();
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        Validated = false;
        State = check ? "正在校验" : "正在启动";
        Report(check ? "正在检查配置语法和规则。" : "正在检查本地监听与代理转发。");
        RouteRule[] rules = Rules.ToArray();
        ProxyEngine candidate = null;
        SystemCaptureSession candidateCapture = null;
        try
        {
            bool useTun = !check && CaptureMode == "tun";
            var choices = CurrentPolicyChoices();
            var disabled = DisabledImportedRules;
            candidate = await Task.Run(() => LaunchCore(rules, choices, disabled, check, cancellation.Token));
            if (useTun)
            {
                var progress = new Progress<CaptureStartupStage>(stage =>
                {
                    if (ReferenceEquals(operation, cancellation) && !cancellation.IsCancellationRequested && !stopping)
                        Report($"正在{CaptureStartupException.StageLabel(stage)}。");
                });
                candidateCapture = await Task.Run(() => SystemCaptureSession.StartAsync(candidate, uniVpn,
                    UniVpnGateways, recoveryDirectory, cancellation.Token, progress), cancellation.Token);
            }
            cancellation.Token.ThrowIfCancellationRequested();
            State = check ? "已停止" : "运行中";
            Validated = check;
            if (!check)
            {
                runtimePending = false;
                ExitCheck = null;
                Connections.Clear();
                ActiveConnections = [];
                ConnectionsIssue = null;
                lastMonitorSnapshot = null;
                monitorCancellation?.Dispose();
                monitorCancellation = new CancellationTokenSource();
                lastMonitorAttempt = DateTime.MinValue;
                engine = candidate;
                capture = candidateCapture;
                if (capture != null)
                {
                    foreach (var gateway in UniVpnGateways) ArmUniVpn(gateway);
                    capture.Publish(cancellation.Token);
                    if (!capture.Active) throw new IOException("系统流量接入在发布时已结束。");
                    captureObserver = ObserveCaptureAsync(capture);
                }
            }
            Report(check ? "自研核心已完成配置校验。" : useTun
                ? "系统流量接入已通过双向自检，新连接按当前规则分流。"
                : "仅本地代理入口已运行；此高级模式不会接管系统流量。");
            Log("info", "代理启停", $"{(check ? "校验" : "启动")}完成，耗时 {elapsed.ElapsedMilliseconds} ms。");
            if (!check && Profile.RoutingFingerprint != null && settings.ProfileRoutingFingerprint == null)
            {
                // 旧工作区的字节指纹已通过启动校验，可安全记录新的分流指纹。
                settings.ProfileFingerprint ??= Profile.ContentFingerprint;
                settings.ProfileRoutingFingerprint = Profile.RoutingFingerprint;
                Remember();
            }
        }
        catch (Exception error)
        {
            // 启动尚未发布时由这里回滚；已发布后也先摘除句柄，避免第二条路径重复关闭。
            engine = null;
            capture = null;
            var cleanup = new NetworkCleanup();
            if (error is CaptureStartupRecoveryException startupRecovery)
            {
                recoverySessions.Add(startupRecovery.Session);
                cleanup.Add(new NetworkRecoveryException(startupRecovery.Report));
            }
            await ReleaseRuntimeAsync(candidateCapture, candidate, cleanup);
            await cleanup.TryAsync(() => captureObserver);
            captureObserver = Task.CompletedTask;
            cleanup.Try(() => monitorCancellation?.Dispose());
            monitorCancellation = null;
            if (cleanup.Failed) cleanup.Add(error);
            RecordRecoveryFailure(cleanup);
            bool cancelled = error is OperationCanceledException && cancellation.IsCancellationRequested;
            ReportStopped(cancelled ? "操作已取消。" : StartupError(error), !cancelled);
        }
        finally
        {
            operation = null;
            Changed?.Invoke();
        }
    }

    private async Task ObserveCaptureAsync(SystemCaptureSession session)
    {
        try { await session.Completion; }
        catch (Exception)
        {
            // 关闭捕获时会再次等待同一个 Completion，并在恢复结果中保留该异常。
        }
        if (capture == session && !stopping && !closing)
            _ = StopRunning("系统流量接入已中断。请检查运行日志后重试。", true);
    }

    internal static string StartupError(Exception error) => error switch
    {
        CaptureStartupException startup => startup.Message,
        InvalidDataException or PlatformNotSupportedException => error.Message,
        SocketException socket => $"无法分配本地端口。Windows 错误 {socket.NativeErrorCode}。",
        Win32Exception windows => $"Windows 无法完成系统流量接入，错误 {windows.NativeErrorCode}。",
        UnauthorizedAccessException => "无法启动系统流量接入，请确认应用已获得管理员授权且工作区权限正确。",
        TimeoutException => "等待系统流量接入超时，请检查工作区是否正在恢复或被其他实例占用。",
        _ => "无法启动代理或系统流量接入，请检查工作区和运行日志。"
    };

    private async Task<ProxyEngine> LaunchCore(RouteRule[] rules, IReadOnlyDictionary<string, string> choices,
        IReadOnlySet<string> disabled, bool check, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        ProxyEndpoints endpoints = settings.GetEndpoints(rules, persist: !check);
        if (!check)
        {
            ProxyEngine.CheckPort(endpoints.DefaultPort);
            foreach (int port in endpoints.Applications.Values)
                ProxyEngine.CheckPort(port);
        }
        var profile = Profile;
        string configuration = await profile.RuntimeConfigAsync(rules, endpoints, cancellation,
            choices, settings.EnableIpv6, disabled).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        var candidate = new ProxyEngine(endpoints);
        candidate.UseCoreAssembly(coreAssemblyPath);
        try
        {
            if (!await candidate.SubmitAsync(configuration, check, cancellation).ConfigureAwait(false) ||
                (!check && candidate.HasExited))
                throw new InvalidDataException(candidate.Failure ?? "自研代理入口未能完成启动。");
            if (!check) return candidate;
        }
        catch (Exception failure)
        {
            var rollback = new NetworkCleanup();
            await ReleaseRuntimeAsync(null, candidate, rollback, log: false).ConfigureAwait(false);
            if (rollback.Failed)
            {
                rollback.Add(failure);
                throw rollback.ToException("代理入口启动失败且未能完整关闭。");
            }
            throw;
        }
        var cleanup = new NetworkCleanup();
        await ReleaseRuntimeAsync(null, candidate, cleanup, log: false).ConfigureAwait(false);
        cleanup.ThrowIfFailed("配置校验入口未能完整关闭。");
        return null;
    }

    internal void Cancel()
    {
        if (!CanCancel)
            return;
        var cleanup = new NetworkCleanup();
        cleanup.Try(operation.Cancel);
        RecordRecoveryFailure(cleanup);
        State = "正在取消";
        Changed?.Invoke();
    }

    internal Task<bool> CloseAsync() => closeTask ??= CloseCoreAsync();

    private async Task<bool> CloseCoreAsync()
    {
        closing = true;
        var cleanup = new NetworkCleanup();
        cleanup.Try(shutdown.Cancel);
        // 即使正在启动、只有探测任务或此前的停止失败，也走同一个异步收尾入口。
        await cleanup.TryAsync(() => StopRunning());
        await cleanup.TryAsync(() => recoveryCheck);
        await cleanup.TryAsync(() => uniVpn.DisposeAsync().AsTask());
        cleanup.Try(() => monitorCancellation?.Dispose());
        cleanup.Try(shutdown.Dispose);
        RecordRecoveryFailure(cleanup);
        return RecoveryIssue == null;
    }

    internal Task<bool> StopRunning(string reason = "代理已停止。已分配的地址可在下次启动时继续使用。", bool warning = false)
    {
        if (!stopTask.IsCompleted) return stopTask;
        if (engine == null && capture == null && operation == null && !uniVpn.HasSessions &&
            exitProbe.IsCompletedSuccessfully && monitorTask.IsCompletedSuccessfully)
            return Task.FromResult(RecoveryIssue == null);
        stopping = true;
        State = "正在停止";
        Report("正在关闭工作台的代理核心。");
        return stopTask = FinishStop(reason, warning);
    }

    private async Task<bool> FinishStop(string reason, bool warning)
    {
        var elapsed = Stopwatch.StartNew();
        // 先让 IPC 返回“正在停止”，不会在消息线程等待互斥锁或监护进程。
        await Task.Yield();
        var cleanup = new NetworkCleanup();
        cleanup.Try(() => operation?.Cancel());
        cleanup.Try(() => exitCancellation?.Cancel());
        cleanup.Try(() => monitorCancellation?.Cancel());
        await cleanup.TryAsync(() => pending);
        var closingCapture = capture;
        var closingEngine = engine;
        capture = null;
        engine = null;
        await ReleaseRuntimeAsync(closingCapture, closingEngine, cleanup);
        await cleanup.TryAsync(() => captureObserver);
        captureObserver = Task.CompletedTask;
        await cleanup.TryAsync(uniVpn.StopAsync);
        await cleanup.TryAsync(() => exitProbe);
        await cleanup.TryAsync(() => monitorTask);
        exitProbe = monitorTask = Task.CompletedTask;
        cleanup.Try(() => monitorCancellation?.Dispose());
        monitorCancellation = null;
        RecordRecoveryFailure(cleanup);
        stopping = false;
        ReportStopped(reason, warning);
        Log(RecoveryIssue == null ? "info" : "warning", "代理启停",
            $"停止{(RecoveryIssue == null ? "完成" : "后恢复待确认")}，耗时 {elapsed.ElapsedMilliseconds} ms。");
        return RecoveryIssue == null;
    }

    private async Task ReleaseRuntimeAsync(SystemCaptureSession closingCapture, ProxyEngine closingEngine,
        NetworkCleanup cleanup, bool log = true)
    {
        // 捕获先同步接收取消信号，之后与核心并行收尾，避免停止过程中继续提交新流。
        Task captureStop = closingCapture == null ? Task.CompletedTask : ReleaseCaptureAsync(closingCapture, cleanup);
        // 及时取消入口与透明转发，避免捕获收尾等待仍在拨号或认证的旧连接。
        Task<bool> engineStop = closingEngine == null ? Task.FromResult(true) :
            cleanup.TryAsync(closingEngine.StopProcessAsync);
        await captureStop;
        if (closingEngine == null) return;
        await engineStop;
        if (log) cleanup.Try(() => DrainConnections(closingEngine, int.MaxValue));
        await cleanup.TryAsync(() => Task.Run(closingEngine.Dispose));
    }

    private async Task ReleaseCaptureAsync(SystemCaptureSession closingCapture, NetworkCleanup cleanup)
    {
        try { await closingCapture.DisposeAsync(); }
        catch (Exception error)
        {
            var report = error is NetworkRecoveryException recovery ? recovery.Report : closingCapture.RecoveryReport ??
                new([NetworkRecoveryDiagnostic.FromException(NetworkRecoveryStage.Capture, error)], []);
            if (report.Confirmed) cleanup.Add(error);
            else
            {
                if (!recoverySessions.Contains(closingCapture)) recoverySessions.Add(closingCapture);
                cleanup.Add(new AggregateException(error, new NetworkRecoveryException(report)));
            }
        }
        cleanup.Try(() =>
        {
            while (closingCapture.TryReadLog(out RuntimeLog entry)) AppendLog(entry);
        });
    }

    private void DrainConnections() => DrainConnections(engine, 64);

    private void DrainConnections(ProxyEngine source, int limit)
    {
        for (int count = 0; count < limit && source.TryReadLog(out RuntimeLog log); count++)
            AppendLog(log);
        for (int count = 0; count < limit && source.TryReadConnection(out ConnectionRecord record); count++)
        {
            Connections.Insert(0, record);
            if (Connections.Count > 200)
                Connections.RemoveAt(200);
        }
    }

    private void RecordRecoveryFailure(NetworkCleanup cleanup)
    {
        if (!cleanup.Failed) return;
        var diagnostics = cleanup.ToException("").Flatten().InnerExceptions.OfType<NetworkRecoveryException>()
            .SelectMany(error => error.Report.Pending).Distinct().ToArray();
        if (diagnostics.Length == 0)
        {
            // 监控、探测或会话故障不等于网卡、代理或防火墙尚未恢复。
            foreach (var error in cleanup.Failures)
                Log("warning", "运行收尾", NetworkRecoveryDiagnostic.FromException(NetworkRecoveryStage.Capture, error).Message);
            return;
        }
        if (recoveryFailure != null) cleanup.Add(recoveryFailure);
        recoveryFailure = cleanup.ToException(RecoveryMessage);
        RecoveryDetails = RecoveryDetails.Concat(diagnostics).Distinct().ToArray();
        if (!Running && !stopping) State = "恢复未确认";
        Message = RecoveryIssue;
        Warning = true;
    }

    private void ReportStopped(string reason, bool warning)
    {
        InvalidateApplicationRoutes();
        State = stopping ? "正在停止" : RecoveryIssue == null ? "已停止" : "恢复未确认";
        runtimePending = false;
        ExitCheck = null;
        ActiveConnections = [];
        ConnectionsIssue = null;
        lastMonitorSnapshot = null;
        Report(RecoveryIssue ?? reason, warning || RecoveryIssue != null);
    }

    internal void Report(string message, bool warning = false)
    {
        Message = message;
        Warning = warning;
        if (message.Length > 0)
            Log(warning ? "warning" : "info", "工作区", message);
        Changed?.Invoke();
    }

    private void Log(string level, string source, string message) =>
        AppendLog(new RuntimeLog(DateTime.Now.ToString("HH:mm:ss"), level, source, message));

    private void AppendLog(RuntimeLog entry)
    {
        Logs.Insert(0, entry);
        if (Logs.Count > 200)
            Logs.RemoveAt(200);
    }

    internal static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException;
}
