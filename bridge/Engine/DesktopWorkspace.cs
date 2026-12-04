using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Sockets;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Win32;
using YamlDotNet.Core;

namespace RoutingStudio;

internal sealed class RuleEntry
{
    public RuleKind Kind { get; set; }
    public string Target { get; set; }
    public string Port { get; set; }
    public string Policy { get; set; }
}

internal sealed record ExitCheckResult(string entry, string proxyIp, string localIp, string error, string checkedAt);

internal sealed class DesktopWorkspace : IDisposable
{
    private static readonly TimeSpan MonitorInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MonitorTimeout = TimeSpan.FromSeconds(3);
    private readonly WorkspaceSettings settings;
    private readonly string workspaceId;
    private readonly CancellationTokenSource shutdown = new();
    private ProxyEngine engine;
    private CancellationTokenSource operation;
    private Task pending = Task.CompletedTask;
    private bool stopping;
    private bool runtimePending;
    private bool profileNeedsConfirmation;
    private Task exitProbe = Task.CompletedTask;
    private CancellationTokenSource exitCancellation;
    private CancellationTokenSource monitorCancellation;
    private Task monitorTask = Task.CompletedTask;
    private DateTime lastMonitorAttempt;
    private DateTime? lastMonitorSnapshot;

    internal Profile Profile { get; private set; }
    internal string ProfileIssue => profileNeedsConfirmation
        ? "原 Clash 配置在上次确认后已变化。请重新预览并确认导入。" : Profile?.RuntimeIssue;
    internal string ClashSubscriptionName => Profile == null ? null : settings.ClashSubscriptionName;
    internal string CorePath { get; private set; }
    internal string RulesPath { get; private set; }
    internal string RulesRestoreIssue { get; private set; }
    internal bool Dirty { get; private set; }
    internal bool PendingChanges => Running && (runtimePending || Dirty);
    internal int? CoreProcessId => Running ? engine.ProcessId : null;
    internal bool CheckingExit => exitCancellation != null;
    internal ExitCheckResult ExitCheck { get; private set; }
    internal ActiveConnection[] ActiveConnections { get; private set; } = [];
    internal string ConnectionsIssue { get; private set; }
    internal ObservableCollection<RuntimeLog> Logs { get; } = new();
    internal bool Running => engine != null && !stopping;
    internal bool Busy => operation != null || stopping;
    internal bool CanCancel => operation != null && !operation.IsCancellationRequested;
    internal bool Stopping => stopping;
    internal bool Idle => !Busy && !Running;
    internal bool CanStart => Idle && Profile != null && ProfileIssue == null &&
        RulesRestoreIssue == null && CorePath != null;
    internal bool Validated { get; private set; }
    internal string State { get; private set; } = "已停止";
    internal string Message { get; private set; } = "";
    internal bool Warning { get; private set; }
    internal bool UniVpnAutoImport => settings.UniVpnAutoImport;
    internal UniVpnGateway[] UniVpnGateways => settings.UniVpnGateways;
    internal void SaveUniVpn(UniVpnGateway[] gateways, bool autoImport)
    {
        settings.SaveUniVpn(gateways, autoImport);
        Log("info", "工作区", $"已保存 {gateways.Length} 个 UniVPN 站点信息；当前版本不建立 UniVPN 隧道。");
    }

    internal void SetUniVpnUsername(int index, string username)
    {
        if (username == null || (username.Length > 0 && !UniVpnDiscovery.ValidUsername(username)))
            throw new InvalidDataException("用户名须为 1 到 128 个可见字符；留空可清除。");
        var gateways = UniVpnGateways.ToArray();
        if (index < 0 || index >= gateways.Length)
            throw new InvalidDataException("该 UniVPN 站点已不存在，请重新打开列表。");
        gateways[index] = gateways[index] with { Username = username.Length == 0 ? null : username };
        settings.SaveUniVpn(gateways, UniVpnAutoImport, false);
        Log("info", "工作区", "已更新 UniVPN 站点用户名，仅保存在当前工作区。");
    }
    internal ObservableCollection<RouteRule> Rules { get; } = new();
    internal ObservableCollection<ConnectionRecord> Connections { get; } = new();
    internal event Action Changed;

    internal DesktopWorkspace(string settingsPath, string workspaceId)
    {
        this.workspaceId = workspaceId;
        try { settings = new WorkspaceSettings(settingsPath); }
        catch (Exception error) when (error is InvalidDataException || IsFileError(error))
        {
            settings = new WorkspaceSettings(settingsPath, false);
            Report("无法读取之前的工作区设置。可以重新导入配置。", true);
        }
        CorePath = new[]
        {
            settings.CorePath, Path.Combine(AppContext.BaseDirectory, "mihomo.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Clash Verge", "verge-mihomo.exe"),
            FindInstalledClashCore()
        }.FirstOrDefault(File.Exists);
        if (settings.ProfilePath != null)
        {
            Profile = ReadProfile(settings.ProfilePath);
            profileNeedsConfirmation = Profile != null && settings.ProfileFingerprint != null &&
                settings.ProfileFingerprint != Profile.ContentFingerprint;
            if (ProfileIssue != null)
                Report(ProfileIssue, true);
        }
        if (settings.RulesPath != null)
        {
            RouteRule[] restored = Profile == null ? null : ReadRules(settings.RulesPath);
            if (restored != null)
                ReplaceRules(restored, settings.RulesPath);
            else
            {
                RulesRestoreIssue = "未能恢复上次保存的规则。请重新打开规则文件后再启动。";
                Report(RulesRestoreIssue, true);
            }
        }
        Log("info", "工作区", "工作区已打开。连接监控仅包含本工作台代理的流量。");
        if (UniVpnGateways.Length > 0)
            Log("info", "工作区", $"已恢复 {UniVpnGateways.Length} 个 UniVPN 站点信息。");
    }

    private static string FindInstalledClashCore()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Clash Verge";
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var entry = machine.OpenSubKey(uninstall);
                if (entry?.GetValue("InstallLocation") is not string installed)
                    continue;
                string directory = installed.Trim().Trim('"');
                if (Path.IsPathFullyQualified(directory))
                {
                    string path = Path.Combine(directory, "verge-mihomo.exe");
                    if (File.Exists(path))
                        return path;
                }
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }
        }
        return null;
    }

    internal void Poll()
    {
        if (!Running)
            return;
        DrainConnections();
        if (engine.HasExited)
        {
            operation?.Cancel();
            _ = StopRunning("代理核心意外退出。请在「配置」中校验后重启。", true);
            return;
        }
        if (monitorTask.IsCompleted && DateTime.UtcNow - lastMonitorAttempt >= MonitorInterval)
        {
            lastMonitorAttempt = DateTime.UtcNow;
            monitorTask = RefreshConnections(engine, monitorCancellation.Token);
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
            return new Profile(path, workspaceId);
        }
        catch (YamlException error) { Report($"配置解析失败，请检查第 {error.Start.Line} 行。", true); }
        catch (InvalidDataException error) { Report(error.Message, true); }
        catch (Exception error) when (IsFileError(error)) { Report("无法读取 Clash 配置。请检查文件位置、权限和编码。", true); }
        return null;
    }

    internal void ApplyProfile(Profile profile, bool reset, string subscriptionName = null)
    {
        runtimePending = Running;
        Profile = profile;
        profileNeedsConfirmation = false;
        Validated = false;
        settings.ProfilePath = profile.FilePath;
        settings.ProfileFingerprint = profile.ContentFingerprint;
        settings.ClashSubscriptionName = subscriptionName;
        if (reset)
            ReplaceRules(Array.Empty<RouteRule>(), null);
        Report(profile.RuntimeIssue ?? "已导入配置。", profile.RuntimeIssue != null);
        Remember();
    }

    internal void ChooseCore(string path)
    {
        CorePath = settings.CorePath = path;
        Validated = false;
        Report("已选择 Mihomo 核心。");
        Remember();
    }

    internal RouteRule[] ReadRules(string path)
    {
        try
        {
            RuleEntry[] entries = WorkspaceSettings.Read<RuleEntry[]>(path);
            if (entries == null || entries.Any(entry => entry == null || entry.Target == null ||
                entry.Port == null || !Profile.Policies.Contains(entry.Policy)))
                throw new InvalidDataException("规则文件无效，或引用了当前配置缺少的出口。");
            return entries.Select(entry => new RouteRule(entry.Kind, entry.Target, entry.Port, entry.Policy)).ToArray();
        }
        catch (InvalidDataException error) { Report(error.Message, true); }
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

    internal void MarkEdited()
    {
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
            WorkspaceSettings.Write(path, Rules.Select(rule => new RuleEntry
            {
                Kind = rule.Kind, Target = rule.Target, Port = rule.Port, Policy = rule.Policy
            }).ToArray());
            RulesPath = settings.RulesPath = path;
            Dirty = false;
            Report("规则已保存。");
            Remember();
            return true;
        }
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
            WorkspaceSettings.WriteText(path, RoutingStudio.Profile.Export(Rules));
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
        if (Dirty && !SaveRules(RulesPath ?? settings.DefaultRulesPath))
            return Task.CompletedTask;
        pending = ReloadCore();
        return pending;
    }

    private async Task ReloadCore()
    {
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
            string configuration = Profile.RuntimeConfig(rules, endpoints);
            using (var validation = new ProxyEngine(CorePath, endpoints, true))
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
        catch (Win32Exception) { Report("无法启动配置校验，原代理继续运行。请检查核心文件。", true); }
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

    private async Task ProbeExit(string application, int port)
    {
        using var cancellation = new CancellationTokenSource();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        exitCancellation = cancellation;
        ExitCheck = null;
        Log("info", "出口检测", "开始检测 " + (application ?? "默认入口") + "，访问 api.ipify.org。");
        Changed?.Invoke();
        try
        {
            var results = await Task.WhenAll(ReadExitIp(port, deadline.Token), ReadExitIp(0, deadline.Token));
            if (cancellation.IsCancellationRequested)
                return;
            ExitCheck = new ExitCheckResult(application ?? "默认入口", results[0].Ip, results[1].Ip,
                results[0].Error == null && results[1].Error == null ? null :
                string.Join("；", new[] { results[0].Error == null ? null : "代理入口：" + results[0].Error,
                    results[1].Error == null ? null : "本机当前网络：" + results[1].Error }.Where(message => message != null)),
                DateTime.Now.ToString("HH:mm:ss"));
            Log(results[0].Error == null ? "info" : "warning", "出口检测",
                results[0].Error == null ? "所选代理入口已获得出口 IP。" : "所选代理入口未能完成出口检测。");
            if (results[1].Error != null)
                Log("warning", "出口检测", "本机当前网络：" + results[1].Error);
        }
        finally
        {
            exitCancellation = null;
            Changed?.Invoke();
        }
    }

    private static async Task<(string Ip, string Error)> ReadExitIp(int port, CancellationToken cancellation)
    {
        using var client = new HttpClient(new HttpClientHandler
        {
            UseProxy = port != 0,
            Proxy = port == 0 ? null : new WebProxy("http://127.0.0.1:" + port, false),
            AllowAutoRedirect = false
        }) { MaxResponseContentBufferSize = 128 };
        try
        {
            string value = (await client.GetStringAsync("https://api.ipify.org/", cancellation)).Trim();
            if (!IPAddress.TryParse(value, out IPAddress address))
                return (null, "检测服务未返回有效 IP");
            return (address.ToString(), null);
        }
        catch (HttpRequestException error)
        {
            string issue = error.GetBaseException() is SocketException socket ? socket.SocketErrorCode switch
            {
                SocketError.ConnectionReset => "检测服务连接被重置，当前网络未能完成这次查询",
                SocketError.HostNotFound or SocketError.NoData => "检测服务域名解析失败",
                SocketError.ConnectionRefused => port == 0 ? "检测服务拒绝连接" : "本地代理入口拒绝连接，请检查代理是否运行",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable => "当前网络无法到达检测服务",
                _ => "网络连接失败，检测服务未返回出口 IP"
            } : error.HttpRequestError == HttpRequestError.SecureConnectionError
                ? "检测服务的 TLS 握手或证书校验失败" : "检测请求失败，服务未返回出口 IP";
            return (null, issue);
        }
        catch (OperationCanceledException) { return (null, "检测超时"); }
    }

    internal Task Start(bool check)
    {
        if ((RulesRestoreIssue ?? ProfileIssue) is { } issue)
            throw new InvalidDataException(issue);
        if (CanStart)
        {
            if (!check && Dirty && !SaveRules(RulesPath ?? settings.DefaultRulesPath))
                return Task.CompletedTask;
            pending = RunCore(check);
        }
        return pending;
    }

    private async Task RunCore(bool check)
    {
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        Validated = false;
        State = check ? "正在校验" : "正在启动";
        Report(check ? "正在检查配置语法和规则。" : "正在检查本地监听与代理转发。");
        RouteRule[] rules = Rules.ToArray();
        try
        {
            engine = await Task.Run(() => LaunchCore(rules, check, cancellation.Token));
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
            }
            Report(check ? "配置校验通过，可以启动代理。" : "代理已启动。从「代理地址」复制对应应用的地址。");
            if (!check && settings.ProfileFingerprint == null)
            {
                // 旧工作区没有指纹，以首次成功启动所使用的配置建立基线。
                settings.ProfileFingerprint = Profile.ContentFingerprint;
                Remember();
            }
        }
        catch (OperationCanceledException)
        {
            if (Running)
                await FinishStop("操作已取消。", false);
            else
                Stop("操作已取消。");
        }
        catch (InvalidDataException error) { Stop(error.Message, true); }
        catch (SocketException error) { Stop($"无法分配本地端口。Windows 错误 {error.NativeErrorCode}。", true); }
        catch (Win32Exception) { Stop("无法启动 Mihomo。请核对核心文件及系统架构。", true); }
        catch (Exception error) when (IsFileError(error)) { Stop("无法读取核心或写入工作区。请检查权限。", true); }
        finally
        {
            operation = null;
            Changed?.Invoke();
        }
    }

    private async Task<ProxyEngine> LaunchCore(RouteRule[] rules, bool check, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        ProxyEndpoints endpoints = settings.GetEndpoints(rules);
        if (!check)
        {
            ProxyEngine.CheckPort(endpoints.DefaultPort);
            foreach (int port in endpoints.Applications.Values)
                ProxyEngine.CheckPort(port);
        }
        string configuration = Profile.RuntimeConfig(rules, endpoints);
        cancellation.ThrowIfCancellationRequested();
        var candidate = new ProxyEngine(CorePath, endpoints, check);
        bool running = false;
        try
        {
            if (!await candidate.SubmitAsync(configuration, check, cancellation).ConfigureAwait(false) ||
                (!check && candidate.HasExited))
                throw new InvalidDataException(candidate.Failure ?? "核心提前退出，请检查 Mihomo 版本和配置。");
            running = !check;
            return running ? candidate : null;
        }
        finally
        {
            if (!running)
            {
                try { await candidate.StopProcessAsync().ConfigureAwait(false); }
                finally { candidate.Dispose(); }
            }
        }
    }

    internal void Cancel()
    {
        if (!CanCancel)
            return;
        operation.Cancel();
        State = "正在取消";
        Changed?.Invoke();
    }

    internal async Task CloseAsync()
    {
        shutdown.Cancel();
        Cancel();
        exitCancellation?.Cancel();
        monitorCancellation?.Cancel();
        try { await Task.WhenAll(pending, exitProbe, monitorTask); }
        finally
        {
            if (Running)
                await StopRunning();
        }
    }

    internal Task StopRunning(string reason = "代理已停止。已分配的地址可在下次启动时继续使用。", bool warning = false)
    {
        if (Running)
            pending = Task.WhenAll(pending, FinishStop(reason, warning));
        return pending;
    }

    private async Task FinishStop(string reason, bool warning)
    {
        stopping = true;
        exitCancellation?.Cancel();
        monitorCancellation?.Cancel();
        State = "正在停止";
        Report("正在关闭工作台的代理核心。");
        try
        {
            await engine.StopProcessAsync();
            DrainConnections(int.MaxValue);
        }
        finally
        {
            stopping = false;
            Stop(reason, warning);
        }
    }

    private void DrainConnections(int limit = 64)
    {
        for (int count = 0; count < limit && engine.TryReadLog(out RuntimeLog log); count++)
            AppendLog(log);
        for (int count = 0; count < limit && engine.TryReadConnection(out ConnectionRecord record); count++)
        {
            Connections.Insert(0, record);
            if (Connections.Count > 200)
                Connections.RemoveAt(200);
        }
    }

    private void Stop(string reason, bool warning = false)
    {
        if (engine != null)
        {
            monitorCancellation?.Cancel();
            DrainConnections();
            engine.Dispose();
            engine = null;
        }
        State = "已停止";
        runtimePending = false;
        ExitCheck = null;
        ActiveConnections = [];
        ConnectionsIssue = null;
        lastMonitorSnapshot = null;
        exitCancellation?.Cancel();
        Report(reason, warning);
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

    public void Dispose()
    {
        operation?.Cancel();
        exitCancellation?.Cancel();
        monitorCancellation?.Cancel();
        monitorCancellation?.Dispose();
        shutdown.Dispose();
        engine?.Dispose();
    }
}
