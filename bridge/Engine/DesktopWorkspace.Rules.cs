namespace RoutingStudio;

internal sealed partial class DesktopWorkspace
{
    private const string UniVpnAliasSource = "univpn";
    private IReadOnlySet<string> pendingDisabledImportedRules;
    private string importedRulesRevision = Guid.NewGuid().ToString("N");
    private (Profile Profile, IReadOnlySet<string> Disabled, string Issue) importedRuleValidation;

    private string ClashSource => Profile?.FilePath is not { } path ? null :
        settings.ClashSubscriptionUid is { Length: > 0 } uid ? "clash:" + uid : "file:" + path.ToUpperInvariant();

    private IReadOnlySet<string> DisabledImportedRules =>
        pendingDisabledImportedRules ?? settings.DisabledImportedRules(ClashSource);

    internal bool ImportedRuleSelectionDirty => pendingDisabledImportedRules != null;
    internal bool RuleChangesDirty => Dirty || ImportedRuleSelectionDirty;
    internal string ImportedRulesRevision => Profile?.FilePath != null ? importedRulesRevision : null;
    internal int DisabledImportedRuleCount => Profile?.CountDisabledImportedRules(DisabledImportedRules) ?? 0;
    internal IEnumerable<RouteRule> CustomRules => Rules.Where(rule => rule.Kind != RuleKind.Fallback);
    internal string SelectedFallback => Rules.LastOrDefault(rule => rule.Kind == RuleKind.Fallback && rule.Enabled)?.Policy;
    internal string InheritedFallback => Profile?.InheritedFallback(DisabledImportedRules);

    private string ProfileIssueWithOverrides
    {
        get
        {
            var profile = Profile;
            if (profile != null && Rules.FirstOrDefault(rule => rule.Enabled &&
                !profile.Policies.Contains(rule.Policy)) is { } missing)
                return $"已启用的分流规则引用了缺少的出口「{missing.Policy}」，请重新选择出口或停用该规则。";
            if (profile?.RuntimeIssue == null) return null;
            var disabled = DisabledImportedRules;
            if (importedRuleValidation.Profile != profile || importedRuleValidation.Disabled != disabled)
                importedRuleValidation = (profile, disabled, profile.RuntimeIssueFor(disabled));
            return importedRuleValidation.Issue;
        }
    }

    internal ImportedRuleState[] ReadImportedRules(int offset, int limit, string revision = null)
    {
        if (revision != null && revision != ImportedRulesRevision)
            throw new InvalidDataException("Clash 配置已变化，请重新加载导入规则。");
        return ImportedRulesRevision == null ? [] : Profile.ReadRules(offset, limit, DisabledImportedRules);
    }

    internal void SetImportedRuleEnabled(string revision, int index, bool enabled)
    {
        if (ImportedRulesRevision is not { } current || revision != current ||
            index < 0 || index >= Profile.RuleCount)
            throw new InvalidDataException("Clash 配置已变化，请重新加载导入规则。");

        string id = Profile.ImportedRuleId(index);
        if (DisabledImportedRules.Contains(id) == !enabled) return;

        var disabled = new HashSet<string>(DisabledImportedRules, StringComparer.Ordinal);
        if (enabled) disabled.Remove(id);
        else disabled.Add(id);
        pendingDisabledImportedRules = disabled.SetEquals(settings.DisabledImportedRules(ClashSource)) ? null : disabled;
        Validated = false;
        Report("");
    }

    internal void SetRule(int index, RuleKind kind, string target, string port, string policy)
    {
        CheckRuleChange();
        if (kind == RuleKind.Fallback) throw new InvalidDataException("请在出口设置中选择默认出口。");
        int position = index == -1 ? -1 : CustomRulePosition(index);
        var previous = position == -1 ? null : Rules[position];
        if (!(previous is { Enabled: false } && previous.Policy == policy) &&
            !Profile.Policies.Contains(policy))
            throw new InvalidDataException("请选择配置中的出口。");

        var rule = new RouteRule(kind, target, port, policy, previous?.Enabled ?? true);
        if (position == -1) Rules.Add(rule);
        else Rules[position] = rule;
        MarkEdited();
        Report("");
    }

    internal void SetRuleEnabled(int index, bool enabled)
    {
        CheckRuleChange();
        int position = CustomRulePosition(index);
        var rule = Rules[position];
        if (rule.Enabled == enabled) return;
        if (enabled && !Profile.Policies.Contains(rule.Policy))
            throw new InvalidDataException(MissingRuleOutletIssue(rule));

        Rules[position] = new RouteRule(rule.Kind, rule.Target, rule.Port, rule.Policy, enabled);
        MarkEdited();
        Report("");
    }

    private string MissingRuleOutletIssue(RouteRule rule)
    {
        string[] policies = Profile.Policies;
        string available = string.Join("、", policies.Take(8));
        if (policies.Length > 8) available += $" 等 {policies.Length} 个";
        return $"规则「{rule.Target}」引用的出口「{rule.Policy}」不在当前配置中。请编辑规则并选择可用出口。当前可选：{available}";
    }

    internal void SetFallback(string policy)
    {
        CheckRuleChange();
        if (policy == SelectedFallback) return;
        if (policy != null && !Profile.Policies.Contains(policy))
            throw new InvalidDataException("请选择配置中的出口。");

        var fallback = policy == null ? null : new RouteRule(RuleKind.Fallback, "", "", policy);
        for (int position = Rules.Count - 1; position >= 0; position--)
            if (Rules[position].Kind == RuleKind.Fallback) Rules.RemoveAt(position);
        if (fallback != null) Rules.Add(fallback);
        MarkEdited();
        Report("");
    }

    internal void RemoveRule(int index) => Rules.RemoveAt(CustomRulePosition(index));

    internal void MoveRule(int index, int destination) =>
        Rules.Move(CustomRulePosition(index), CustomRulePosition(destination));

    private void CheckRuleChange()
    {
        if (Profile == null) throw new InvalidDataException("请先导入配置。");
        if (RulesRestoreIssue != null) throw new InvalidDataException(RulesRestoreIssue);
    }

    private int CustomRulePosition(int index)
    {
        for (int position = 0; position < Rules.Count; position++)
            if (Rules[position].Kind != RuleKind.Fallback && index-- == 0) return position;
        throw new InvalidDataException("该规则已不存在，请重新选择。");
    }

    internal bool SavePendingRules(string path = null)
    {
        if (path != null || Dirty) return SaveRules(path ?? RulesPath ?? settings.DefaultRulesPath);
        bool changed = PolicySelectionDirty || ImportedRuleSelectionDirty;
        if (!SaveRoutingSelections()) return false;
        if (changed) Report("规则已保存。");
        return true;
    }

    private bool SaveRoutingSelections()
    {
        if (!SavePolicySelections()) return false;
        if (!ImportedRuleSelectionDirty) return true;
        try
        {
            settings.SaveDisabledImportedRules(ClashSource, pendingDisabledImportedRules);
            pendingDisabledImportedRules = null;
            runtimePending = Running;
            return true;
        }
        catch (Exception error) when (IsFileError(error))
        {
            Report("无法保存 Clash 规则启停状态，请检查工作区权限。", true);
            return false;
        }
    }

    internal IReadOnlyDictionary<string, string> PolicyAliases
    {
        get
        {
            var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Profile == null) return aliases;
            var clashAliases = settings.PolicyAliases(ClashSource);
            var uniVpnAliases = settings.PolicyAliases(UniVpnAliasSource);
            if (clashAliases.Count == 0 && uniVpnAliases.Count == 0) return aliases;

            var gateways = UniVpnGateways.Select(RoutingStudio.Profile.UniVpnPolicy).ToHashSet(StringComparer.Ordinal);
            foreach (string policy in Profile.RenameablePolicies())
                if ((gateways.Contains(policy) ? uniVpnAliases : clashAliases).TryGetValue(policy, out string alias))
                    aliases.Add(policy, alias);
            return aliases;
        }
    }

    internal void SetPolicyAlias(string policy, string alias)
    {
        if (Profile == null || !Profile.RenameablePolicies().Contains(policy, StringComparer.Ordinal))
            throw new InvalidDataException("当前配置中没有这个可重命名的出口。");
        alias = (alias ?? "").Trim();
        if (!WorkspaceSettings.ValidPolicyAlias(alias))
            throw new InvalidDataException("出口别名最多 128 个字符且须为单行文本。");
        if (alias == policy) alias = "";
        string source = UniVpnGateways.Any(gateway => RoutingStudio.Profile.UniVpnPolicy(gateway) == policy)
            ? UniVpnAliasSource : ClashSource;
        settings.SavePolicyAlias(source, policy, alias);
        Changed?.Invoke();
    }
}
