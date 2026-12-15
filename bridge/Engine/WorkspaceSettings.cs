using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace RoutingStudio
{
    internal sealed class WorkspaceSettings
    {
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly IReadOnlySet<string> NoDisabledRules = new HashSet<string>(StringComparer.Ordinal);
        private static readonly IReadOnlyDictionary<string, string> NoAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly string path;
        private SettingsData data;

        internal WorkspaceSettings(string path, bool readExisting = true)
        {
            this.path = path;
            data = readExisting && File.Exists(path) ? Read<SettingsData>(path) : new SettingsData
            {
                Applications = new Dictionary<string, int>()
            };
            if (data == null || data.Applications == null)
                throw new InvalidDataException("工作区设置文件格式有误。");
            if (data.PolicySelections == null || data.PolicySelections.Values.Any(selection =>
                selection?.Imported == null || selection.Saved == null))
                throw new InvalidDataException("工作区策略组选择格式有误。");
            if (data.DisabledImportedRules == null || data.DisabledImportedRules.Values.Any(rules => rules == null) ||
                data.PolicyAliases == null || data.PolicyAliases.Values.Any(aliases => aliases == null ||
                    aliases.Values.Any(alias => string.IsNullOrWhiteSpace(alias) || !ValidPolicyAlias(alias))))
                throw new InvalidDataException("工作区规则覆盖或出口别名格式有误。");
            foreach (var choices in data.PolicySelections.Values)
                foreach (var entry in choices.Imported.Concat(choices.Saved))
                {
                    NativeRoutingPlan.ValidatePolicyName(entry.Key);
                    NativeRoutingPlan.ValidatePolicyName(entry.Value);
                }

            var ports = new HashSet<int>();
            if (data.DefaultPort != 0 && (!ValidPort(data.DefaultPort) || !ports.Add(data.DefaultPort)))
                throw new InvalidDataException("工作区设置包含无效的默认端口。");
            var applications = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in data.Applications)
            {
                if (string.IsNullOrWhiteSpace(entry.Key) || applications.ContainsKey(entry.Key) ||
                    !ValidPort(entry.Value) || !ports.Add(entry.Value))
                    throw new InvalidDataException("工作区设置包含无效或重复的应用端口。");
                applications.Add(entry.Key, entry.Value);
            }
            data.Applications = applications;
            if (data.CaptureMode is not ("tun" or "manual"))
                throw new InvalidDataException("工作区流量接入模式无效。");
            if ((data.UniVpnGateways ?? []).Any(gateway => gateway.PolicyId is { } id &&
                (id.Length != 12 || id.Any(character => character is not (>= '0' and <= '9' or >= 'A' and <= 'F')))))
                throw new InvalidDataException("工作区 UniVPN 出口标识无效。");
        }

        internal string ProfilePath { get { return data.ProfilePath; } set { data.ProfilePath = value; } }
        internal string ProfileFingerprint { get => data.ProfileFingerprint; set => data.ProfileFingerprint = value; }
        internal string ProfileRoutingFingerprint { get => data.ProfileRoutingFingerprint; set => data.ProfileRoutingFingerprint = value; }
        internal string ClashSubscriptionName { get => data.ClashSubscriptionName; set => data.ClashSubscriptionName = value; }
        internal string ClashSubscriptionUid { get => data.ClashSubscriptionUid; set => data.ClashSubscriptionUid = value; }
        internal string RulesPath { get { return data.RulesPath; } set { data.RulesPath = value; } }
        internal string DefaultRulesPath => Path.Combine(Path.GetDirectoryName(path), "rules.json");
        internal bool UniVpnAutoImport => data.UniVpnAutoImport;
        internal string CaptureMode => data.CaptureMode;
        internal bool? EnableIpv6 => data.EnableIpv6;
        internal bool AutomaticUpdate => data.AutomaticUpdate;

        internal void SetAutomaticUpdate(bool enabled)
        {
            SettingsData updated = data.Copy();
            updated.AutomaticUpdate = enabled;
            Save(updated);
        }

        internal Dictionary<string, string> PolicyChoices(string fingerprint)
        {
            var choices = new Dictionary<string, string>(StringComparer.Ordinal);
            if (fingerprint == null || !data.PolicySelections.TryGetValue(fingerprint, out var selection))
                return choices;
            foreach (var pair in selection.Imported.Concat(selection.Saved))
                choices[NativeRoutingPlan.ValidatePolicyName(pair.Key)] = NativeRoutingPlan.ValidatePolicyName(pair.Value);
            return choices;
        }

        internal void ImportPolicyChoices(string fingerprint, IReadOnlyDictionary<string, string> imported,
            string confirmedLegacyFingerprint = null)
        {
            if (fingerprint == null) return;
            // 只把旧的内容级设置迁入恢复时已确认的订阅或文件。
            var existing = data.PolicySelections.GetValueOrDefault(fingerprint)
                ?? (confirmedLegacyFingerprint == null ? null : data.PolicySelections.GetValueOrDefault(confirmedLegacyFingerprint))
                ?? new SavedPolicyChoices();
            data.PolicySelections[fingerprint] = imported == null ? existing : new()
            {
                Imported = new(imported, StringComparer.Ordinal),
                Saved = existing.Saved
            };
        }

        internal void SavePolicyChoices(string fingerprint, IReadOnlyDictionary<string, string> changes)
        {
            SettingsData updated = data.Copy();
            var existing = updated.PolicySelections.GetValueOrDefault(fingerprint) ?? new();
            var saved = new Dictionary<string, string>(existing.Saved, StringComparer.Ordinal);
            foreach (var pair in changes) saved[pair.Key] = pair.Value;
            updated.PolicySelections[fingerprint] = new() { Imported = existing.Imported, Saved = saved };
            Save(updated);
        }

        internal IReadOnlySet<string> DisabledImportedRules(string source) =>
            source != null && data.DisabledImportedRules.TryGetValue(source, out var rules) ? rules : NoDisabledRules;

        internal void SaveDisabledImportedRules(string source, IReadOnlySet<string> disabled)
        {
            SettingsData updated = data.Copy();
            if (disabled.Count == 0) updated.DisabledImportedRules.Remove(source);
            else updated.DisabledImportedRules[source] = new HashSet<string>(disabled, StringComparer.Ordinal);
            Save(updated);
        }

        internal IReadOnlyDictionary<string, string> PolicyAliases(string source) =>
            source != null && data.PolicyAliases.TryGetValue(source, out var aliases) ? aliases : NoAliases;

        internal void SavePolicyAlias(string source, string policy, string alias)
        {
            SettingsData updated = data.Copy();
            var aliases = new Dictionary<string, string>(PolicyAliases(source), StringComparer.Ordinal);
            if (alias.Length == 0) aliases.Remove(policy);
            else aliases[policy] = alias;
            if (aliases.Count == 0) updated.PolicyAliases.Remove(source);
            else updated.PolicyAliases[source] = aliases;
            Save(updated);
        }

        internal static bool ValidPolicyAlias(string alias) => alias.Length <= 128 && !alias.Any(char.IsControl);

        internal void SetCaptureMode(string mode)
        {
            if (mode is not ("tun" or "manual"))
                throw new InvalidDataException("请选择系统分流或仅本地入口。");
            SettingsData updated = data.Copy();
            updated.CaptureMode = mode;
            Save(updated);
        }

        internal void SetIpv6Enabled(bool? enabled)
        {
            SettingsData updated = data.Copy();
            updated.EnableIpv6 = enabled;
            Save(updated);
        }
        internal UniVpnGateway[] UniVpnGateways => data.UniVpnGateways ?? Array.Empty<UniVpnGateway>();

        internal void SetUniVpnAutoScope(UniVpnGateway gateway, UniVpnCredentialScope scope)
        {
            int index = Array.IndexOf(UniVpnGateways, gateway);
            if (index < 0) throw new InvalidDataException("UniVPN 站点已变化，请重新打开账号窗口。");
            SettingsData updated = data.Copy();
            updated.UniVpnGateways = UniVpnGateways.ToArray();
            updated.UniVpnGateways[index] = gateway with { AutoScope = scope };
            Save(updated);
        }

        internal void SaveUniVpn(UniVpnGateway[] gateways, bool autoImport, bool preserveMissingUsername = true)
        {
            gateways = MergeUniVpn(gateways, preserveMissingUsername);
            if (UniVpnAutoImport == autoImport && UniVpnGateways.SequenceEqual(gateways))
                return;
            SettingsData updated = data.Copy();
            updated.UniVpnAutoImport = autoImport;
            updated.UniVpnGateways = gateways;
            Save(updated);
        }

        internal UniVpnGateway[] MergeUniVpn(UniVpnGateway[] gateways, bool preserveMissingUsername = true)
        {
            var merged = gateways.Select(gateway =>
            {
                string host = UniVpnCoordinator.NormalizeGatewayHost(gateway.Host);
                var sameSite = UniVpnGateways.Where(saved =>
                    UniVpnCoordinator.NormalizeGatewayHost(saved.Host) == host && saved.Port == gateway.Port).ToArray();
                var previous = sameSite.FirstOrDefault(saved => saved.Username == gateway.Username);
                if (previous == null && sameSite.Length == 1 &&
                    (gateway.Username == null || sameSite[0].Username == null) &&
                    gateways.Count(item => UniVpnCoordinator.NormalizeGatewayHost(item.Host) == host &&
                        item.Port == gateway.Port) == 1)
                    previous = sameSite[0];
                string username = preserveMissingUsername && gateway.Username == null ? previous?.Username : gateway.Username;
                string certificate = gateway.CertificateSha256 ?? previous?.CertificateSha256;
                return gateway with
                {
                    Host = previous?.Host ?? gateway.Host,
                    Username = username,
                    CertificateSha256 = certificate,
                    // 导入站点不授予自动认证权限；更换账号或网关信任后须重新授权。
                    AutoScope = previous != null && previous.Username == username && previous.CertificateSha256 == certificate
                        ? previous.AutoScope : null,
                    PolicyId = gateway.PolicyId ?? (previous == null ? null :
                        previous.PolicyId ?? Profile.UniVpnPolicyId(previous))
                };
            }).ToArray();
            if (merged.GroupBy(gateway => (UniVpnCoordinator.NormalizeGatewayHost(gateway.Host),
                gateway.Port, Username: gateway.Username ?? "")).Any(group => group.Count() > 1))
                throw new InvalidDataException("同一 UniVPN 网关不能重复保存相同账号，请使用已有站点。");

            // 先保留所有旧标识，避免改名后重导入旧账号时抢占已有规则引用。
            var reserved = UniVpnGateways.Select(gateway => gateway.PolicyId ?? Profile.UniVpnPolicyId(gateway))
                .Concat(merged.Where(gateway => gateway.PolicyId != null).Select(gateway => gateway.PolicyId))
                .ToHashSet(StringComparer.Ordinal);
            var assigned = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < merged.Length; index++)
            {
                var gateway = merged[index];
                string id = gateway.PolicyId;
                if (id == null)
                {
                    id = Profile.UniVpnPolicyId(gateway);
                    while (reserved.Contains(id))
                        id = Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
                    reserved.Add(id);
                }
                if (!assigned.Add(id))
                    throw new InvalidDataException("UniVPN 出口标识重复，请检查已保存的站点。");
                merged[index] = gateway with { PolicyId = id };
            }
            return merged;
        }

        internal bool IsSettingsFile(string file) { return string.Equals(path, file, StringComparison.OrdinalIgnoreCase); }
        internal int GetPort(string application)
        {
            if (application == null)
                return data.DefaultPort;
            int port;
            return data.Applications.TryGetValue(application, out port) ? port : 0;
        }

        internal void SetPort(string application, int port, int activePort)
        {
            if (!ValidPort(port))
                throw new ArgumentException("代理端口须在 1024 到 65535 之间。");
            if (GetPort(application) == port)
                return;
            if (port == data.DefaultPort || data.Applications.ContainsValue(port))
                throw new ArgumentException("该端口已经分配给工作台的其他入口。");
            if (port != activePort)
                ProxyEngine.CheckPort(port);
            SettingsData updated = data.Copy();
            if (application == null)
                updated.DefaultPort = port;
            else
                updated.Applications[application] = port;
            Save(updated);
        }

        internal ProxyEndpoints GetEndpoints(IEnumerable<RouteRule> rules, int probePort = 0, bool persist = true)
        {
            var applications = rules.Where(rule => rule.Kind == RuleKind.Application).ToArray();
            var active = applications.Where(rule => rule.Enabled)
                .Select(rule => rule.Target).Distinct(StringComparer.OrdinalIgnoreCase);
            string[] missing = applications.Select(rule => rule.Target).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(name => !data.Applications.ContainsKey(name)).ToArray();
            int missingDefault = data.DefaultPort == 0 ? 1 : 0;
            var used = new HashSet<int>(data.Applications.Values) { data.DefaultPort, probePort };
            int[] ports = ProxyEngine.AvailablePorts(missing.Length + missingDefault + 1, used);
            var resolved = data;
            if (missingDefault == 1 || missing.Length > 0)
            {
                resolved = data.Copy();
                if (missingDefault == 1)
                    resolved.DefaultPort = ports[1];
                for (int index = 0; index < missing.Length; index++)
                    resolved.Applications.Add(missing[index], ports[index + 1 + missingDefault]);
                if (persist) Save(resolved);
            }
            return new ProxyEndpoints(resolved.DefaultPort, probePort == 0 ? ports[0] : probePort,
                active.ToDictionary(name => name, name => resolved.Applications[name], StringComparer.OrdinalIgnoreCase));
        }

        internal void Save()
        {
            Save(data);
        }

        private void Save(SettingsData updated)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            Write(path, updated);
            data = updated;
        }

        private static void CheckJsonSize(long bytes)
        {
            if (bytes > 1024 * 1024)
                throw new InvalidDataException("文件超过 1 MiB。");
        }

        internal static T Read<T>(string path, FileShare share = FileShare.Read)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, share))
            {
                CheckJsonSize(file.Length);
                using (var reader = new StreamReader(file, Utf8, true))
                {
                    try { return JsonSerializer.Deserialize<T>(reader.ReadToEnd()); }
                    catch (JsonException error)
                    {
                        throw new InvalidDataException("JSON 无法读取，请检查文件格式与字符编码。", error);
                    }
                }
            }
        }

        internal static void Write<T>(string path, T value)
        {
            WriteText(path, JsonSerializer.Serialize(value));
        }

        internal static void WriteRules(string path, RuleEntry[] rules)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(rules);
            CheckJsonSize(bytes.Length);
            WriteBytes(path, bytes);
        }

        internal static void WriteText(string path, string text) => WriteBytes(path, Utf8.GetBytes(text));

        private static void WriteBytes(string path, byte[] bytes)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                if (File.Exists(path))
                    File.Replace(temporary, path, null);
                else
                    File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }

        private static bool ValidPort(int port) { return port >= 1024 && port <= 65535; }
    }

    internal sealed class SavedPolicyChoices
    {
        public Dictionary<string, string> Imported { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Saved { get; set; } = new(StringComparer.Ordinal);
    }

    internal sealed class SettingsData
    {
        public string ProfilePath { get; set; }
        public string ProfileFingerprint { get; set; }
        public string ProfileRoutingFingerprint { get; set; }
        public string RulesPath { get; set; }
        public int DefaultPort { get; set; }
        public Dictionary<string, int> Applications { get; set; }
        public bool UniVpnAutoImport { get; set; }
        public bool AutomaticUpdate { get; set; }
        public string ClashSubscriptionName { get; set; }
        public string ClashSubscriptionUid { get; set; }
        public UniVpnGateway[] UniVpnGateways { get; set; }
        public Dictionary<string, SavedPolicyChoices> PolicySelections { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>> DisabledImportedRules { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, string>> PolicyAliases { get; set; } = new(StringComparer.Ordinal);
        public string CaptureMode { get; set; } = "tun";
        public bool? EnableIpv6 { get; set; }

        internal SettingsData Copy()
        {
            var copy = (SettingsData)MemberwiseClone();
            copy.Applications = new Dictionary<string, int>(Applications, StringComparer.OrdinalIgnoreCase);
            copy.PolicySelections = new Dictionary<string, SavedPolicyChoices>(PolicySelections, StringComparer.Ordinal);
            copy.DisabledImportedRules = new(DisabledImportedRules, StringComparer.Ordinal);
            copy.PolicyAliases = new(PolicyAliases, StringComparer.Ordinal);
            return copy;
        }
    }
}
