using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace RoutingStudio;

internal static class DesktopRulePreferencesTest
{
    private const string Duplicate = "DOMAIN,duplicate.example,Office";
    private const string Unsupported = "UNSUPPORTED,legacy.example,Office";

    internal static async Task RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("routing-rule-preferences-").FullName;
        string source = Path.Combine(directory, "clash-verge.yaml");
        string state = Path.Combine(directory, "workspace.json");
        string rulesFile = Path.Combine(directory, "rules.json");
        await VerifyDraftsAsync(directory);
        VerifyJsonSize(directory);
        VerifyUniVpnOutletIdentity(directory);
        await VerifyUniVpnSurvivesProfileApplyAsync(directory);
        await VerifyProfileConfirmationAsync(directory);
        WriteProfile(source, Duplicate, Unsupported, Duplicate, "MATCH,DIRECT");

        var workspace = new DesktopWorkspace(state, "rule-preferences");
        workspace.SetCaptureMode("manual");
        Profile profile = workspace.ReadProfile(source);
        workspace.ApplyProfile(profile, false, "测试订阅", subscriptionUid: "subscription-a");
        string revision = workspace.ImportedRulesRevision;
        Require(workspace.ProfileIssue != null, "不支持的原规则应阻止启动。");
        workspace.SetImportedRuleEnabled(revision, 1, false);
        workspace.SetImportedRuleEnabled(revision, 2, false);
        workspace.SetImportedRuleEnabled(revision, 3, false);
        Require(workspace.ProfileIssue == null && workspace.RuleChangesDirty, "停用后应按剩余规则进行配置校验。");
        Require(workspace.SavePendingRules() && !File.Exists(rulesFile), "只切换导入规则时不应创建自建规则文件。");
        Require(File.ReadAllText(source).Contains(Unsupported, StringComparison.Ordinal), "原 YAML 不应被修改。");

        WorkspaceSettings.WriteText(rulesFile, """
            [{"Kind":0,"Target":"mstsc.exe","Port":"","Policy":"Office"},
             {"Kind":1,"Target":"custom.example","Port":"","Policy":"DIRECT"}]
            """);
        workspace.LoadRules(workspace.ReadRules(rulesFile), rulesFile);
        Require(workspace.Rules.All(rule => rule.Enabled), "旧 JSON 省略启用状态时应全部启用。");
        workspace.SetRuleEnabled(0, false);
        workspace.SetRule(0, RuleKind.Application, "mstsc.exe", "", "Selected");
        workspace.Rules.Move(0, 1);
        workspace.MarkEdited();
        Require(workspace.SavePendingRules(), "自建规则状态和顺序应可保存。");
        workspace.SetPolicyAlias("Office", "办公出口");
        workspace.SetPolicyAlias("Selected", "办公策略");
        Reject(() => workspace.SetPolicyAlias("DIRECT", "新直连"));
        Reject(() => workspace.SetPolicyAlias("REJECT", "新拒绝"));

        var restored = new DesktopWorkspace(state, "rule-preferences");
        Require(restored.Rules.Select(rule => (rule.Target, rule.Enabled)).SequenceEqual(
            new[] { ("custom.example", true), ("mstsc.exe", false) }), "重启应恢复顺序，编辑不能重新启用规则。");
        Require(restored.PolicyAliases["Office"] == "办公出口" && restored.PolicyAliases["Selected"] == "办公策略",
            "重启后应恢复出口和策略组别名。");
        Require(restored.ReadImportedRules(0, 4).Select(rule => rule.enabled)
            .SequenceEqual(new[] { true, false, false, false }), "重启后只应恢复对应规则的停用状态。");

        var settings = new WorkspaceSettings(state);
        var endpoints = settings.GetEndpoints(restored.Rules);
        int appPort = settings.GetPort("mstsc.exe");
        Require(appPort > 0 && endpoints.Applications.Count == 0, "停用应用规则后应保留已分配端口但不监听。");
        var prepared = await restored.Profile.RuntimeConfigAsync(restored.Rules, endpoints, CancellationToken.None,
            disabledImportedRules: settings.DisabledImportedRules("clash:subscription-a"));
        using (var reader = new StringReader(prepared))
        {
            var activeRules = ((JsonArray)ClashYaml.Read(reader)["rules"]).Select(rule => rule.GetValue<string>()).ToArray();
            Require(activeRules.Skip(1).SequenceEqual(new[] { "DOMAIN-SUFFIX,custom.example,DIRECT", Duplicate, "MATCH,REJECT" }),
                "计划应保留启用规则的顺序和原出口身份，并在停用 MATCH 后显式拒绝未匹配流量。");
        }
        Require(!prepared.Contains("办公", StringComparison.Ordinal), "别名不能进入运行配置。");
        string script = restored.Profile.ExportWithOverrides(restored.Rules, settings.DisabledImportedRules("clash:subscription-a"));
        Require(!script.Contains("mstsc.exe", StringComparison.Ordinal) && !script.Contains("办公", StringComparison.Ordinal) &&
            script.Contains("[\"" + Duplicate + "\",[2]]", StringComparison.Ordinal), "导出应过滤同文规则的指定重复序号。");
        restored.SetRuleEnabled(1, true);
        Require(settings.GetEndpoints(restored.Rules).Applications["mstsc.exe"] == appPort, "重新启用时应复用保存的端口。");

        WriteProfile(source, "DOMAIN,new.example,Office", Duplicate, Duplicate, Duplicate, "MATCH,Office");
        Profile refreshed = restored.ReadProfile(source);
        restored.ApplyProfile(refreshed, false, "更新后订阅", subscriptionUid: "subscription-a");
        Require(restored.ReadImportedRules(0, 5).Select(rule => rule.enabled)
            .SequenceEqual(new[] { true, true, false, true, true }), "新规则、第三次重复和改动后的 MATCH 应默认启用。");
        Require(restored.PolicyAliases["Office"] == "办公出口", "带同一 UID 的订阅刷新应保留别名。");
        Reject(() => restored.SetImportedRuleEnabled(revision, 0, false));
        Reject(() => restored.ReadImportedRules(0, 1, revision));

        restored.SetPolicySelection("Selected", "DIRECT");
        Require(restored.SavePendingRules(), "应保存原订阅的策略组选择。");
        restored.ApplyProfile(restored.ReadProfile(source), false);
        restored = new DesktopWorkspace(state, "rule-preferences");
        Require(restored.DisabledImportedRuleCount == 1 && restored.PolicyAliases["Office"] == "办公出口" &&
            restored.PolicyGroups.Single().selected == "DIRECT", "手动重导同一订阅文件并重启后应保留三类覆盖。");

        restored.ApplyProfile(refreshed, false, "同名源文件", new Dictionary<string, string> { ["Selected"] = "Office" },
            subscriptionUid: "subscription-b");
        restored = new DesktopWorkspace(state, "rule-preferences");
        Require(restored.DisabledImportedRuleCount == 0 && restored.PolicyAliases.Count == 0 &&
            restored.PolicyGroups.Single().selected == "Office", "即使源文件和内容相同，不同 UID 的覆盖也应隔离。");
        restored.ApplyProfile(refreshed, false, "返回原订阅", subscriptionUid: "subscription-a");
        Require(restored.PolicyGroups.Single().selected == "DIRECT", "应恢复原订阅自己的策略组选择。");
        restored.SetPolicyAlias("Office", "");
        Require(!restored.PolicyAliases.ContainsKey("Office") && restored.PolicyAliases["Selected"] == "办公策略",
            "清空别名应只恢复指定出口的原名。");

        var gateway = new UniVpnGateway("vpn.example", 443, "fixture-user");
        string vpn = Profile.UniVpnPolicy(gateway);
        restored.SaveUniVpn([gateway], false);
        Require(restored.Profile.Policies.Contains(vpn), "混合配置应包含尚未认证的 UniVPN 账号。");
        restored.SetFallback(vpn);
        restored.SetRule(-1, RuleKind.Domain, "after-default.example", "", "Office");
        restored.MoveRule(2, 0);
        restored.RemoveRule(1);
        Require(restored.CustomRules.Select(rule => rule.Target).SequenceEqual(new[] { "after-default.example", "mstsc.exe" }),
            "默认出口不应占用自定义规则的位置或影响编辑操作。");
        Reject(() => restored.RemoveRule(2));
        Reject(() => restored.SetFallback("missing"));
        Require(restored.SavePendingRules(), "默认出口应随分流规则保存。");

        var reopened = new DesktopWorkspace(state, "rule-preferences");
        Require(reopened.SelectedFallback == vpn && reopened.InheritedFallback == "Office", "应恢复默认出口覆盖和配置原值。");
        endpoints = settings.GetEndpoints(reopened.Rules);
        var activeDisabled = settings.DisabledImportedRules("clash:subscription-a");
        prepared = await reopened.Profile.RuntimeConfigAsync(reopened.Rules, endpoints, CancellationToken.None,
            disabledImportedRules: activeDisabled);
        var plan = NativeRoutingPlan.Parse(prepared);
        var unmatched = new ProxyRequest("unmatched.example", 443, "other.exe", endpoints.DefaultPort);
        var chosen = await plan.SelectAsync(unmatched, CancellationToken.None);
        Require(chosen.Outlet == vpn && chosen.OutletType == "univpn" && chosen.MatchedRule == "Match",
            "未命中的连接应选中 UniVPN 默认出口，不能回落到 DIRECT。");
        Require((await plan.SelectAsync(unmatched with { Host = "duplicate.example" }, CancellationToken.None)).Outlet == "Office",
            "选定默认出口后，原导入匹配的顺序和出口应保留。");
        Require((await plan.SelectAsync(unmatched with { Host = "after-default.example" }, CancellationToken.None)).Outlet == "Office",
            "排在默认出口之后保存的自定义条件仍应优先匹配。");
        Require((await plan.SelectAsync(unmatched with { Host = "192.168.20.50", Port = 3389, Process = "mstsc.exe" },
            CancellationToken.None)).Policy == "Selected", "已匹配的局域网 RDP 继续使用原规则。");
        reopened.SetFallback(null);
        Require(reopened.SelectedFallback == null && reopened.SavePendingRules(), "应能恢复跟随配置。");
        prepared = await reopened.Profile.RuntimeConfigAsync(reopened.Rules, endpoints, CancellationToken.None,
            disabledImportedRules: activeDisabled);
        Require((await NativeRoutingPlan.Parse(prepared).SelectAsync(unmatched, CancellationToken.None)).Outlet == "Office",
            "恢复跟随配置后应再次使用 Clash 原默认出口。");
        await VerifyLoopbackApplyAsync(directory);
    }

    internal static async Task VerifyDraftsAsync(string directory)
    {
        var folder = Directory.CreateDirectory(Path.Combine(directory, "drafts")).FullName;
        string source = Path.Combine(folder, "profile.yaml");
        string state = Path.Combine(folder, "workspace.json");
        WriteProfile(source, Unsupported, "MATCH,Selected");
        var workspace = new DesktopWorkspace(state, "drafts");
        workspace.SetCaptureMode("manual");
        workspace.ApplyProfile(workspace.ReadProfile(source), false,
            importedChoices: new Dictionary<string, string> { ["Selected"] = "Removed" });
        string revision = workspace.ImportedRulesRevision;
        byte[] saved = File.ReadAllBytes(state);
        var preview = workspace.ReadProfile(source);

        workspace.SetImportedRuleEnabled(revision, 0, false);
        Reject(() => workspace.CheckClashRules(preview));
        await workspace.Start(true);
        Require(!workspace.Validated && workspace.Message.Contains("已选出口不属于", StringComparison.Ordinal),
            "停用不支持的导入规则后，校验应指出原策略组成员已失效。");
        workspace.SetImportedRuleEnabled(revision, 0, true);
        workspace.CheckClashRules(preview);
        workspace.SetPolicySelection("Selected", "DIRECT");
        Reject(() => workspace.CheckClashRules(preview));
        Reject(() => workspace.ApplyProfile(preview, false));
        Require(workspace.ImportedRulesRevision == revision && workspace.PolicySelectionDirty &&
            workspace.PolicyGroups.Single().selected == "DIRECT", "预览后修改了选择，确认导入不能清空草稿。");

        workspace.SetImportedRuleEnabled(revision, 0, false);
        workspace.SetRule(-1, RuleKind.Application, "draft.exe", "", "Selected");
        await workspace.Start(true);
        Require(workspace.Validated && !workspace.Running && workspace.Dirty &&
            workspace.PolicySelectionDirty && workspace.ImportedRuleSelectionDirty,
            "校验应使用修正后的策略组、规则启停和自建规则，但不提交草稿：" + workspace.Message);
        Require(File.ReadAllBytes(state).SequenceEqual(saved) && !File.Exists(Path.Combine(folder, "rules.json")) &&
            workspace.GetPort(null) == 0 && workspace.GetPort("draft.exe") == 0,
            "校验成功或失败都不能写回工作区，也不能保留临时端口。");

        Require(workspace.SavePendingRules(), "应允许显式保存已校验的草稿。");
        workspace.ApplyProfile(preview, false);
        var reopened = new DesktopWorkspace(state, "drafts");
        Require(reopened.PolicyGroups.Single().selected == "DIRECT" && reopened.DisabledImportedRuleCount == 1 &&
            reopened.CustomRules.Single().Target == "draft.exe" && reopened.GetPort("draft.exe") == 0,
            "保存后可重导并恢复三类修改，不能一并保存校验端口。");
        reopened.SetPolicySelection("Selected", "Office");
        reopened.SetPolicySelection("Selected", "DIRECT");
        reopened.CheckClashRules(preview);
    }

    internal static void VerifyJsonSize(string directory)
    {
        const int limit = 1024 * 1024;
        string path = Path.Combine(directory, "limit.json");
        string source = Path.Combine(directory, "limit.yaml");
        WriteProfile(source, "MATCH,DIRECT");
        var workspace = new DesktopWorkspace(Path.Combine(directory, "limit-state.json"), "limit");
        workspace.SetCaptureMode("manual");
        workspace.ApplyProfile(workspace.ReadProfile(source), false);
        workspace.SetRule(-1, RuleKind.Application, "a.exe", "", "DIRECT");
        Require(workspace.SaveRules(path), "初始规则应可保存。");

        // 数组去掉一个括号后，每项恰好占一个对象加一个分隔符；用进程名补齐余数。
        int entrySize = (int)new FileInfo(path).Length - 1;
        int count = Math.DivRem(limit - 1, entrySize, out int padding);
        for (int i = 1; i < count; i++) workspace.Rules.Add(workspace.Rules[0]);
        string target = new string('x', padding) + "a.exe";
        workspace.SetRule(0, RuleKind.Application, target, "", "DIRECT");
        Require(workspace.SavePendingRules() && new FileInfo(path).Length == limit, "正好 1 MiB 的规则应可保存。");
        workspace.SetRule(0, RuleKind.Application, "x" + target, "", "DIRECT");
        Require(!workspace.SavePendingRules() && workspace.Dirty && workspace.Message.Contains("超过 1 MiB", StringComparison.Ordinal),
            "超限 1 字节应保留草稿并明确提示大小限制。");
        Require(workspace.ReadRules(path)?.First().Target == target, "超限不能覆盖仍可读取的旧规则。");
        string export = Path.Combine(directory, "large.js");
        WorkspaceSettings.WriteText(export, new string('x', limit + 1));
        Require(new FileInfo(export).Length > limit, "普通文本导出不应受规则文件上限影响。");
    }

    private static async Task VerifyLoopbackApplyAsync(string directory)
    {
        string source = Path.Combine(directory, "loopback.yaml");
        WriteProfile(source, "IP-CIDR,127.0.0.1/32,no-resolve,REJECT", "MATCH,DIRECT");
        var workspace = new DesktopWorkspace(Path.Combine(directory, "loopback-workspace.json"), "rule-loopback");
        workspace.SetCaptureMode("manual");
        workspace.ApplyProfile(workspace.ReadProfile(source), false);
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        int originPort = ((IPEndPoint)origin.LocalEndpoint).Port;
        try
        {
            await workspace.Start(false);
            int proxyPort = workspace.ActivePort(null);
            Require(proxyPort != 0, "仅本地入口应就绪。");
            Require(!await ConnectsAsync(proxyPort, originPort), "启用的导入规则应拒绝这条回环连接。");

            workspace.SetImportedRuleEnabled(workspace.ImportedRulesRevision, 0, false);
            Require(!await ConnectsAsync(proxyPort, originPort), "未保存应用前应继续采用原规则。");
            await workspace.ApplyChanges();
            Require(!workspace.PendingChanges && await ConnectsAsync(proxyPort, originPort),
                "热应用应保留同一个本地入口，并让停用后的规则对新连接生效。");
        }
        finally { await workspace.StopRunning(); }
    }

    private static void VerifyUniVpnOutletIdentity(string directory)
    {
        string identity = Directory.CreateDirectory(Path.Combine(directory, "univpn-identity")).FullName;
        string state = Path.Combine(identity, "workspace.json");
        // 真实旧版工作区格式：没有 PolicyId，先保存缺用户名站点的规则。
        WorkspaceSettings.WriteText(state, """
            {"Applications":{},"CaptureMode":"manual","UniVpnGateways":[{"Host":"vpn.example","Port":443}]}
            """);
        var workspace = new DesktopWorkspace(state, "univpn-identity");
        string policy = Profile.UniVpnPolicy(workspace.UniVpnGateways.Single());
        workspace.SetRule(-1, RuleKind.Domain, "office.example", "", policy);
        workspace.SetFallback(policy);
        workspace.SetPolicyAlias(policy, "办公出口");
        Require(workspace.SavePendingRules(), "缺用户名的 UniVPN 站点应能先保存分流规则和默认出口。");

        foreach (string username in new[] { "first-user", "", "renamed-user" })
        {
            workspace.SetUniVpnUsername(0, username);
            Require(Profile.UniVpnPolicy(workspace.UniVpnGateways.Single()) == policy &&
                workspace.Profile.Policies.Contains(policy), "补填、更改或清除用户名不能改变既有出口标识。");
        }
        var reopened = new DesktopWorkspace(state, "univpn-identity");
        Require(reopened.RulesRestoreIssue == null && reopened.SelectedFallback == policy &&
            reopened.CustomRules.Single().Policy == policy && reopened.PolicyAliases[policy] == "办公出口",
            "重开工作区后，规则、默认出口及别名必须继续引用同一 UniVPN 站点。");
        reopened.SaveUniVpn([new("vpn.example", 443)], true);
        Require(Profile.UniVpnPolicy(reopened.UniVpnGateways.Single()) == policy &&
            reopened.UniVpnGateways.Single().Username == "renamed-user", "再次导入不能丢失稳定标识和已填用户名。");

        var multiple = new WorkspaceSettings(Path.Combine(identity, "multiple.json"), false);
        multiple.SaveUniVpn([new("same.example", 443, "first")], true);
        string first = Profile.UniVpnPolicy(multiple.UniVpnGateways.Single());
        multiple.SaveUniVpn([new("same.example", 443, "second"), new("same.example", 443, "first")], true);
        Require(multiple.UniVpnGateways.Select(Profile.UniVpnPolicy).Distinct().Count() == 2 &&
            Profile.UniVpnPolicy(multiple.UniVpnGateways.Single(gateway => gateway.Username == "first")) == first,
            "同一网关的多个账号必须有独立标识，导入顺序变化不改变原账号。");

        var renamed = new DesktopWorkspace(Path.Combine(identity, "renamed.json"), "univpn-renamed");
        renamed.SetCaptureMode("manual");
        renamed.SaveUniVpn([new("same.example", 443, "first")], true);
        string original = Profile.UniVpnPolicy(renamed.UniVpnGateways.Single());
        renamed.SetRule(-1, RuleKind.Domain, "retained.example", "", original);
        renamed.SetFallback(original);
        renamed.SetPolicyAlias(original, "原出口");
        Require(renamed.SavePendingRules(), "改名前应保存真实规则引用。");
        renamed.SetUniVpnUsername(0, "renamed");
        renamed.SaveUniVpn([new("same.example", 443, "first"), new("same.example", 443, "renamed")], true);
        Require(renamed.UniVpnGateways.Select(Profile.UniVpnPolicy).Distinct().Count() == 2 &&
            Profile.UniVpnPolicy(renamed.UniVpnGateways.Single(gateway => gateway.Username == "renamed")) == original &&
            Profile.UniVpnPolicy(renamed.UniVpnGateways.Single(gateway => gateway.Username == "first")) != original,
            "改名后重导入旧账号不能生成重复标识，也不能抢占已保存的规则。");
        renamed.SaveUniVpn([new("SAME.EXAMPLE.", 443, "renamed"), new("same.example", 443, "first")], true);
        var renamedReopened = new DesktopWorkspace(Path.Combine(identity, "renamed.json"), "univpn-renamed");
        Require(renamedReopened.RulesRestoreIssue == null && renamedReopened.SelectedFallback == original &&
            renamedReopened.CustomRules.Single().Policy == original && renamedReopened.PolicyAliases[original] == "原出口" &&
            Profile.UniVpnPolicy(renamedReopened.UniVpnGateways.Single(gateway => gateway.Username == "renamed")) == original,
            "重导入顺序和主机名大小写变化不能改变出口身份，重开后规则和别名仍应保留。");
        string beforeDuplicate = File.ReadAllText(Path.Combine(identity, "renamed.json"));
        Reject(() => renamedReopened.SetUniVpnUsername(0, "first"));
        Require(File.ReadAllText(Path.Combine(identity, "renamed.json")) == beforeDuplicate &&
            renamedReopened.UniVpnGateways[0].Username == "renamed",
            "同网关重复账号必须在保存前拒绝，不能改写磁盘和当前账号。");

        var switched = new WorkspaceSettings(Path.Combine(identity, "switched.json"), false);
        switched.SaveUniVpn([new("vpn.example", 443, "alice")], true);
        string alice = Profile.UniVpnPolicy(switched.UniVpnGateways.Single());
        switched.SaveUniVpn([new("vpn.example", 443, "bob")], true);
        Require(Profile.UniVpnPolicy(switched.UniVpnGateways.Single()) != alice,
            "自动检测到另一个已知账号时，不能把原账号出口及其规则引用移交过去。");
        switched.SaveUniVpn([new("vpn.example", 443)], true);
        Require(switched.UniVpnGateways.Single().Username == "bob", "缺用户名的重新导入应保留用户已填账号。");
        Reject(() => switched.SaveUniVpn([new("VPN.EXAMPLE.", 443, "bob"), new("vpn.example", 443, "bob")], true));

        var missing = new DesktopWorkspace(Path.Combine(identity, "missing.json"), "univpn-missing");
        missing.SetCaptureMode("manual");
        missing.SaveUniVpn([new("vpn.example", 443, "alice")], true);
        missing.SetRule(-1, RuleKind.Domain, "old-account.example", "", Profile.UniVpnPolicy(missing.UniVpnGateways.Single()));
        missing.SaveUniVpn([new("vpn.example", 443, "bob")], true);
        Require(missing.ProfileIssue?.Contains("缺少的出口", StringComparison.Ordinal) == true && !missing.CanStart,
            "检测账号变更后应明确提示旧规则缺少出口，不能静默绑定其他账号或显示可以启动。");
        missing.SetRuleEnabled(0, false);
        Require(missing.ProfileIssue == null && missing.CanStart, "停用失效规则后应立即解除对应启动阻止。");

        string missingPolicy = Profile.UniVpnPolicy(missing.UniVpnGateways.Single());
        try
        {
            missing.SetRuleEnabled(0, true);
            throw new InvalidOperationException("缺少出口的规则不应被启用。");
        }
        catch (InvalidDataException error)
        {
            Require(error.Message.Contains("old-account.example", StringComparison.Ordinal) &&
                error.Message.Contains(missingPolicy, StringComparison.Ordinal) &&
                error.Message.Contains("当前可选", StringComparison.Ordinal),
                "缺出口错误应包含规则、原出口和当前可选出口。");
        }
    }

    private static async Task VerifyUniVpnSurvivesProfileApplyAsync(string directory)
    {
        string folder = Directory.CreateDirectory(Path.Combine(directory, "univpn-profile-apply")).FullName;
        string state = Path.Combine(folder, "workspace.json");
        string source = Path.Combine(folder, "clash.yaml");
        WriteProfile(source, "MATCH,DIRECT");

        var workspace = new DesktopWorkspace(state, "univpn-profile-apply");
        workspace.SetCaptureMode("manual");
        var gateway = new UniVpnGateway("vpn.example", 443, "fixture-user");
        workspace.SaveUniVpn([gateway], false);
        string policy = Profile.UniVpnPolicy(workspace.UniVpnGateways.Single());
        workspace.SetRule(-1, RuleKind.Application, "Feishu.exe", "", policy);
        workspace.SetRuleEnabled(0, false);
        Require(workspace.SavePendingRules(), "导入前应能保存停用的 UniVPN 应用规则。");

        // 模拟 Clash 自动检测直接构造的 Profile；它不经过 DesktopWorkspace.ReadProfile。
        workspace.ApplyProfile(new Profile(source, "univpn-profile-apply"), false);
        Require(workspace.Profile.Policies.Contains(policy), "导入 Clash 后必须保留工作区已有的 UniVPN 出口。");
        workspace.SetRuleEnabled(0, true);
        Require(workspace.SavePendingRules(), "导入 Clash 后应能重新启用已保存的 UniVPN 规则。");

        // 用户退出再打开时，Clash Profile 和自定义规则分别恢复；两者都必须保留同一稳定 UniVPN 出口。
        var reopened = new DesktopWorkspace(state, "univpn-profile-apply");
        Require(reopened.Profile.Policies.Contains(policy) && reopened.CustomRules.Single().Enabled,
            "重开工作区后，已启用的 Feishu 规则仍应引用可用的 UniVPN 出口。");
        reopened.SetRuleEnabled(0, false);
        reopened.SetRuleEnabled(0, true);
        Require(reopened.SavePendingRules(), "重开工作区后应能再次停用并启用同一条 UniVPN 规则。");

        ProxyEndpoints endpoints = new WorkspaceSettings(state).GetEndpoints(reopened.Rules);
        string prepared = await reopened.Profile.RuntimeConfigAsync(reopened.Rules, endpoints, CancellationToken.None);
        var selected = await NativeRoutingPlan.Parse(prepared).SelectAsync(
            new ProxyRequest("accounts.feishu.cn", 443, "Feishu.exe", endpoints.DefaultPort), CancellationToken.None);
        Require(selected.Outlet == policy && selected.OutletType == "univpn",
            "导入 Clash 并重开工作区后，重新启用的应用规则必须真实选中原 UniVPN 出口。");
    }

    private static async Task VerifyProfileConfirmationAsync(string directory)
    {
        string folder = Directory.CreateDirectory(Path.Combine(directory, "profile-confirmation")).FullName;
        string source = Path.Combine(folder, "clash-verge.yaml");
        string state = Path.Combine(folder, "workspace.json");
        const string original = """
            mixed-port: 7890
            log-level: info
            proxies:
              - {name: Office, type: direct}
            proxy-groups:
              - {name: Selected, type: select, proxies: [Office, DIRECT]}
            rules:
              - DOMAIN,office.example,Office
              - MATCH,Selected
            """;
        const string rewritten = """
            # Clash 重写了自己的监听设置和 YAML 格式。
            log-level: warning
            mixed-port: 7899
            proxy-groups:
              - {proxies: [Office, DIRECT], type: select, name: Selected}
            proxies:
              - {type: direct, name: Office}
            rules:
              - DOMAIN,office.example,Office
              - MATCH,Selected
            """;
        WorkspaceSettings.WriteText(source, original);
        var workspace = new DesktopWorkspace(state, "profile-confirmation");
        workspace.SetCaptureMode("manual");
        var confirmed = workspace.ReadProfile(source);
        workspace.ApplyProfile(confirmed, false, "测试订阅", subscriptionUid: "profile-confirmation");
        workspace.SetPolicySelection("Selected", "DIRECT");
        workspace.SetRule(-1, RuleKind.Domain, "local.example", "", "Office");
        Require(workspace.SavePendingRules(), "应保存选中的策略组成员及依赖原出口的分流规则。");

        // 旧版本只有原始字节指纹，首次成功启动应为原配置迁移分流指纹。
        var oldSettings = WorkspaceSettings.Read<SettingsData>(state);
        oldSettings.ProfileRoutingFingerprint = null;
        oldSettings.PolicySelections = new() { [confirmed.ContentFingerprint] = new() { Saved = new() { ["Selected"] = "DIRECT" } } };
        WorkspaceSettings.Write(state, oldSettings);
        var legacy = new DesktopWorkspace(state, "profile-confirmation");
        await legacy.Start(false);
        Require(legacy.Running && new WorkspaceSettings(state).ProfileRoutingFingerprint == confirmed.RoutingFingerprint,
            "确认过的旧工作区应在正常启动后补记分流指纹。");
        Require(await legacy.CloseAsync(), "manual 宿主应正常恢复入口。");

        WorkspaceSettings.WriteText(source, rewritten);
        var reopened = new DesktopWorkspace(state, "profile-confirmation");
        Require(reopened.Profile.ContentFingerprint != confirmed.ContentFingerprint &&
            reopened.Profile.HasSameRouting(confirmed) && reopened.CanStart &&
            reopened.PolicyGroups.Single().selected == "DIRECT",
            "监听设置、注释和映射字段顺序变化后应保留确认状态和策略选择。");
        await reopened.Start(false);
        Require(reopened.Running, "无分流变化时应真正启动 manual 入口。");
        Require(await reopened.CloseAsync(), "manual 宿主应正常退出。");

        WorkspaceSettings.WriteText(source, rewritten.Replace("[Office, DIRECT]", "[DIRECT, Office]", StringComparison.Ordinal));
        var changed = new DesktopWorkspace(state, "profile-confirmation");
        Require(!changed.Profile.HasSameRouting(confirmed) && !changed.CanStart,
            "策略成员顺序发生变化时应重新确认。");
        Reject(() => changed.Start(false));

        WorkspaceSettings.WriteText(source, "rules:\n  - MATCH,DIRECT\n");
        var missing = new DesktopWorkspace(state, "profile-confirmation");
        Require(!missing.CanStart && missing.RulesRestoreIssue == null && missing.CustomRules.Single().Policy == "Office",
            "出口移除后应保留已保存的规则，方便用户修复。");
        missing.SetRuleEnabled(0, false);
        Require(missing.SavePendingRules(), "应允许停用指向已移除出口的规则。");
        missing.ApplyProfile(missing.Profile, false, "测试订阅", subscriptionUid: "profile-confirmation");
        Require(new DesktopWorkspace(state, "profile-confirmation").CanStart,
            "确认实际变更并保留已修复的规则后应恢复启动。");
    }

    private static async Task<bool> ConnectsAsync(int proxyPort, int originPort)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxyPort, timeout.Token);
        using var wire = client.GetStream();
        string authority = $"127.0.0.1:{originPort}";
        await wire.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n"),
            timeout.Token);
        using var reader = new StreamReader(wire, Encoding.ASCII);
        string status = await reader.ReadLineAsync(timeout.Token);
        if (status?.StartsWith("HTTP/1.1 200 ", StringComparison.Ordinal) == true) return true;
        Require(status?.StartsWith("HTTP/1.1 403 ", StringComparison.Ordinal) == true,
            "预期代理返回 200 或规则拒绝的 403，实际：" + status);
        return false;
    }

    private static void WriteProfile(string path, params string[] rules) => WorkspaceSettings.WriteText(path, """
        proxies:
          - name: Office
            type: direct
        proxy-groups:
          - name: Selected
            type: select
            proxies: [Office, DIRECT]
        rules:
        """ + "\n" + string.Concat(rules.Select(rule => "  - " + rule + "\n")));

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("预期该操作被拒绝。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
