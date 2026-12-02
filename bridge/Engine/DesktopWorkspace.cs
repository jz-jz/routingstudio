using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Sockets;
using Microsoft.Win32;
#if !ROUTING_BRIDGE
using Avalonia.Threading;
#endif
using YamlDotNet.Core;

namespace RoutingStudio;

internal sealed class RuleEntry
{
    public RuleKind Kind { get; set; }
    public string Target { get; set; }
    public string Port { get; set; }
    public string Policy { get; set; }
}

internal sealed class DesktopWorkspace : IDisposable
{
    private readonly WorkspaceSettings settings;
#if !ROUTING_BRIDGE
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
#endif
    private ProxyEngine engine;
    private CancellationTokenSource operation;
    private Task pending = Task.CompletedTask;
    private bool stopping;

    internal Profile Profile { get; private set; }
    internal string CorePath { get; private set; }
    internal string RulesPath { get; private set; }
    internal bool Dirty { get; private set; }
    internal bool Running => engine != null && !stopping;
    internal bool Busy => operation != null || stopping;
    internal bool CanCancel => operation != null && !operation.IsCancellationRequested;
    internal bool Stopping => stopping;
    internal bool Idle => !Busy && !Running;
    internal bool CanStart => Idle && Profile != null && Profile.RuntimeIssue == null && CorePath != null;
    internal bool Validated { get; private set; }
    internal string State { get; private set; } = "已停止";
    internal string Message { get; private set; } = "";
    internal bool Warning { get; private set; }
    internal bool UniVpnAutoImport => settings.UniVpnAutoImport;
    internal UniVpnGateway[] UniVpnGateways => settings.UniVpnGateways;
    internal void SaveUniVpn(UniVpnGateway[] gateways, bool autoImport) => settings.SaveUniVpn(gateways, autoImport);
    internal ObservableCollection<RouteRule> Rules { get; } = new();
    internal ObservableCollection<ConnectionRecord> Connections { get; } = new();
    internal event Action Changed;

    internal DesktopWorkspace(string settingsPath)
    {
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
            if (Profile != null)
            {
                if (Profile.RuntimeIssue != null)
                    Report(Profile.RuntimeIssue, true);
                if (settings.RulesPath != null)
                {
                    RouteRule[] restored = ReadRules(settings.RulesPath);
                    if (restored != null)
                        ReplaceRules(restored, settings.RulesPath);
                }
            }
        }
#if !ROUTING_BRIDGE
        timer.Tick += (_, _) => Poll();
#endif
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
            Stop("代理核心意外退出。请在「配置」中校验后重启。", true);
    }

    internal Profile ReadProfile(string path)
    {
        try
        {
            if (settings.IsSettingsFile(path))
                throw new InvalidDataException("请选择原始 Clash 配置文件。");
            return new Profile(path);
        }
        catch (YamlException error) { Report($"配置解析失败，请检查第 {error.Start.Line} 行。", true); }
        catch (InvalidDataException error) { Report(error.Message, true); }
        catch (Exception error) when (IsFileError(error)) { Report("无法读取 Clash 配置。请检查文件位置、权限和编码。", true); }
        return null;
    }

    internal void ApplyProfile(Profile profile, bool reset)
    {
        Profile = profile;
        Validated = false;
        settings.ProfilePath = profile.FilePath;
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
        ReplaceRules(rules, path);
        Report($"已打开 {rules.Length} 条规则。");
        Remember();
    }

    private void ReplaceRules(RouteRule[] rules, string path)
    {
        Rules.Clear();
        foreach (RouteRule rule in rules)
            Rules.Add(rule);
        RulesPath = settings.RulesPath = path;
        Dirty = false;
        Validated = false;
    }

    internal void MarkEdited()
    {
        Dirty = true;
        Validated = false;
        Changed?.Invoke();
    }

    internal bool SaveRules(string path)
    {
        if (!IndependentPath(path, false))
            return false;
        try
        {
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

    internal void ExportRules(string path)
    {
        if (!IndependentPath(path, true))
            return;
        try
        {
            WorkspaceSettings.WriteText(path, RoutingStudio.Profile.Export(Rules));
            Report("已导出 Clash 脚本。");
        }
        catch (Exception error) when (IsFileError(error)) { Report("导出失败。请检查目标目录是否可写。", true); }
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

    internal void SetPort(string name, int port)
    {
        settings.SetPort(name, port);
        Validated = false;
    }

    internal Task Start(bool check)
    {
        if (CanStart)
            pending = RunCore(check);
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
                Connections.Clear();
#if !ROUTING_BRIDGE
                timer.Start();
#endif
            }
            Report(check ? "配置校验通过，可以启动代理。" : "代理已启动。从「代理地址」复制对应应用的地址。");
        }
        catch (OperationCanceledException) { Stop("操作已取消。"); }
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
                candidate.Dispose();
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

    internal Task CancelAndWait()
    {
        Cancel();
        return pending;
    }

    internal Task StopRunning()
    {
        if (Running)
            pending = FinishStop();
        return pending;
    }

    private async Task FinishStop()
    {
#if !ROUTING_BRIDGE
        timer.Stop();
#endif
        stopping = true;
        State = "正在停止";
        Report("正在关闭工作台的代理核心。");
        try { await engine.StopProcessAsync(); }
        finally
        {
            stopping = false;
            Stop();
        }
    }

    private void DrainConnections()
    {
        for (int count = 0; count < 64 && engine.TryReadConnection(out ConnectionRecord record); count++)
        {
            Connections.Insert(0, record);
            if (Connections.Count > 200)
                Connections.RemoveAt(200);
        }
    }

    internal void Stop(string reason = "代理已停止。已分配的地址可在下次启动时继续使用。", bool warning = false)
    {
#if !ROUTING_BRIDGE
        timer.Stop();
#endif
        if (engine != null)
        {
            DrainConnections();
            engine.Dispose();
            engine = null;
        }
        State = "已停止";
        Report(reason, warning);
    }

    internal void Report(string message, bool warning = false)
    {
        Message = message;
        Warning = warning;
        Changed?.Invoke();
    }

    internal static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException;

    public void Dispose()
    {
#if !ROUTING_BRIDGE
        timer.Stop();
#endif
        operation?.Cancel();
        engine?.Dispose();
    }
}
