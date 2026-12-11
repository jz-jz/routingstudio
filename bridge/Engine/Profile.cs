using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RoutingStudio
{
    internal enum RuleKind { Application, Domain, AddressAndPort, Fallback }

    internal sealed class ProxyEndpoints
    {
        internal readonly int DefaultPort;
        internal readonly int ProbePort;
        internal readonly Dictionary<string, int> Applications;

        internal ProxyEndpoints(int defaultPort, int probePort, Dictionary<string, int> applications)
        {
            DefaultPort = defaultPort;
            ProbePort = probePort;
            Applications = applications;
        }

        internal static string ListenerName(int port) { return "app-" + port.ToString(CultureInfo.InvariantCulture); }
    }

    internal sealed class RouteRule
    {
        internal readonly RuleKind Kind;
        internal readonly string Target;
        internal readonly string Port;
        internal readonly string Policy;
        internal readonly string Text;
        internal readonly bool Enabled;

        internal RouteRule(RuleKind kind, string target, string port, string policy, bool enabled = true)
        {
            if (string.IsNullOrEmpty(policy) || policy.Any(char.IsControl) || policy.Contains(","))
                throw new ArgumentException("请选一个规则可用的节点或策略组。");

            Kind = kind;
            Policy = policy;
            Enabled = enabled;
            Target = target.Trim();
            Port = "";

            switch (kind)
            {
                case RuleKind.Application:
                    if (!Target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                        Target.Length <= 4 || Target.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                        Target.Contains(","))
                        throw new ArgumentException("请填写 Windows 进程名，例如 mstsc.exe。");
                    Text = "PROCESS-NAME," + Target + "," + Policy;
                    break;
                case RuleKind.Domain:
                    if (Target.Length == 0)
                        throw new ArgumentException("请填写域名，例如 example.com。");
                    string domain;
                    try { domain = new IdnMapping().GetAscii(Target.TrimEnd('.')).ToLowerInvariant(); }
                    catch (ArgumentException) { throw new ArgumentException("请填写有效域名，例如 example.com。"); }
                    if (Uri.CheckHostName(domain) != UriHostNameType.Dns ||
                        !Regex.IsMatch(domain, @"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$"))
                        throw new ArgumentException("请填写域名，例如 example.com。");
                    Target = domain;
                    Text = "DOMAIN-SUFFIX," + Target + "," + Policy;
                    break;
                case RuleKind.AddressAndPort:
                    IPAddress address;
                    string[] parts = Target.Split('/');
                    if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out address) || parts[0].Contains("%"))
                        throw new ArgumentException("请填写 IPv4、IPv6 或 CIDR 网段。");
                    int size = address.GetAddressBytes().Length * 8;
                    int prefix = size;
                    if (parts.Length == 2 && (!int.TryParse(parts[1], NumberStyles.None,
                        CultureInfo.InvariantCulture, out prefix) || prefix > size))
                        throw new ArgumentException("CIDR 前缀长度无效。");
                    ushort number;
                    if (!ushort.TryParse(port.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out number) || number == 0)
                        throw new ArgumentException("请输入 1 到 65535 的端口号。");
                    Target = address + "/" + prefix;
                    Port = number.ToString(CultureInfo.InvariantCulture);
                    Text = "AND,((" + (size == 32 ? "IP-CIDR," : "IP-CIDR6,") + Target +
                        ",no-resolve),(DST-PORT," + Port + "))," + Policy;
                    break;
                case RuleKind.Fallback:
                    if (Target.Length != 0 || port.Length != 0)
                        throw new ArgumentException("默认出口不接受匹配条件。");
                    Text = "MATCH," + Policy;
                    break;
                default:
                    throw new ArgumentOutOfRangeException("kind");
            }
        }
    }

    internal sealed record PolicyGroupState(string name, string[] options, string selected);
    internal sealed record ImportedRuleState(int index, string text, string policy, bool enabled);

    internal sealed class Profile
    {
        private readonly JsonObject root;
        private sealed record ImportedRule(string Id, string Text, int Occurrence, string Policy, bool IsMatch)
        {
            internal string DisplayText => Text.Length > 512 ? Text[..512] + "…" : Text;
        }

        private readonly ImportedRule[] importedRules;
        private readonly ImportedRule[] importedMatches;
        private readonly JsonObject runtimeBase = new();
        private readonly NativeProviderExpander providerExpander = new();
        internal readonly string Name;
        internal readonly string FilePath;
        internal readonly string ContentFingerprint;
        internal readonly string RoutingFingerprint;
        internal readonly string RuntimeIssue;
        private readonly string setupIssue;
        private readonly string[] sourcePolicies;
        private UniVpnGateway[] uniVpnGateways = Array.Empty<UniVpnGateway>();
        private readonly bool nativeProfile;
        private Dictionary<string, string[]> policyOptions = new(StringComparer.Ordinal);
        internal string[] Policies => sourcePolicies.Concat(uniVpnGateways.Select(UniVpnPolicy)).ToArray();
        internal int ClashOutletCount => sourcePolicies.Length - 2;
        internal readonly string[] ProxyProviderNames;
        internal int RuleCount => importedRules.Length;

        internal IEnumerable<string> ReadRules(int offset, int limit) =>
            importedRules.Skip(offset).Take(limit).Select(rule => rule.DisplayText);

        internal ImportedRuleState[] ReadRules(int offset, int limit, IReadOnlySet<string> disabled) =>
            importedRules.Skip(offset).Take(limit).Select((rule, index) =>
                new ImportedRuleState(offset + index, rule.DisplayText, rule.Policy, !disabled.Contains(rule.Id))).ToArray();

        internal string ImportedRuleId(int index) => importedRules[index].Id;

        internal int CountDisabledImportedRules(IReadOnlySet<string> disabled) =>
            disabled.Count == 0 ? 0 : importedRules.Count(rule => disabled.Contains(rule.Id));

        private IEnumerable<ImportedRule> EnabledImportedRules(IReadOnlySet<string> disabled) =>
            disabled is not { Count: > 0 } ? importedRules : importedRules.Where(rule => !disabled.Contains(rule.Id));

        private string ImplicitFallback => nativeProfile ? "DIRECT" : "REJECT";

        internal string InheritedFallback(IReadOnlySet<string> disabled) =>
            importedMatches.FirstOrDefault(rule => !disabled.Contains(rule.Id))?.Policy ?? ImplicitFallback;

        internal static string DisplayName(string name, string fallback) =>
            string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Contains("://") || name.Any(char.IsControl)
                ? fallback : name.Trim();

        internal Profile(string path, string workspaceId)
        {
            FilePath = Path.GetFullPath(path);
            Name = Path.GetFileName(FilePath);
            using (var file = File.OpenRead(FilePath))
            {
                if (file.Length > 4 * 1024 * 1024)
                    throw new InvalidDataException("配置超过 4 MiB。");
                using (var hash = SHA256.Create())
                    ContentFingerprint = Convert.ToBase64String(hash.ComputeHash(file));
                file.Position = 0;
                using (var reader = new StreamReader(file, new UTF8Encoding(false, true), true))
                    root = ClashYaml.Read(reader);
            }
            var occurrences = new Dictionary<string, (string Digest, int Count)>(StringComparer.Ordinal);
            importedRules = Sequence("rules").Select(node =>
            {
                if (node is not JsonValue scalar || !scalar.TryGetValue(out string text) || string.IsNullOrWhiteSpace(text))
                    throw new InvalidDataException("原配置的 rules 必须由规则字符串组成。");
                if (!occurrences.TryGetValue(text, out var seen))
                    seen = (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))), 0);
                int occurrence = seen.Count + 1;
                occurrences[text] = (seen.Digest, occurrence);
                // 按原始规则文本和同文出现次序标识，源配置插入其他规则不会移动覆盖。
                int firstSeparator = text.IndexOf(',');
                int lastSeparator = text.LastIndexOf(',');
                bool isMatch = firstSeparator >= 0 && text.AsSpan(0, firstSeparator).Trim().Equals("MATCH",
                    StringComparison.OrdinalIgnoreCase);
                string policy = lastSeparator < 0 ? null : text[(lastSeparator + 1)..].Trim();
                return new ImportedRule(seen.Digest + "." + occurrence.ToString(CultureInfo.InvariantCulture),
                    text, occurrence, policy, isMatch);
            }).ToArray();
            importedMatches = importedRules.Where(rule => rule.IsMatch).ToArray();

            var policies = new List<string> { "DIRECT", "REJECT" };
            foreach (string key in new[] { "proxies", "proxy-groups" })
            {
                foreach (JsonNode entry in Sequence(key))
                {
                    var mapping = entry as JsonObject;
                    string name = mapping == null ? null : Scalar(mapping, "name");
                    policies.Add(NativeRoutingPlan.ValidatePolicyName(name));
                }
            }
            sourcePolicies = policies.Distinct(StringComparer.Ordinal).ToArray();
            ProxyProviderNames = root["proxy-providers"] is JsonObject mappedProviders
                ? mappedProviders.Select(entry => DisplayName(entry.Key, "未命名提供器")).Take(50).ToArray()
                : Array.Empty<string>();
            try
            {
                PrepareRuntime();
                RoutingFingerprint = FingerprintRouting();
                policyOptions = ReadPolicyOptions(runtimeBase);
            }
            catch (InvalidDataException error) { setupIssue = RuntimeIssue = error.Message; }
            RuntimeIssue ??= ValidateImportedRules(null);
        }

        internal bool HasSameRouting(Profile other) =>
            ContentFingerprint == other.ContentFingerprint ||
            (RoutingFingerprint != null && RoutingFingerprint == other.RoutingFingerprint);

        private string FingerprintRouting()
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartArray();
                WriteRoutingNode(writer, runtimeBase);
                writer.WriteStartArray();
                foreach (var rule in importedRules)
                    writer.WriteStringValue(rule.Text);
                writer.WriteEndArray();
                writer.WriteEndArray();
            }
            return Convert.ToBase64String(SHA256.HashData(buffer.WrittenSpan));
        }

        private static void WriteRoutingNode(Utf8JsonWriter writer, JsonNode node)
        {
            // 映射键顺序不影响分流，但规则和策略组成员的列表顺序影响优先级。
            switch (node)
            {
                case JsonObject mapping:
                    writer.WriteStartObject();
                    foreach (var entry in mapping.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(entry.Key);
                        WriteRoutingNode(writer, entry.Value);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonArray sequence:
                    writer.WriteStartArray();
                    foreach (var item in sequence)
                        WriteRoutingNode(writer, item);
                    writer.WriteEndArray();
                    break;
                case null:
                    writer.WriteNullValue();
                    break;
                default:
                    node.WriteTo(writer);
                    break;
            }
        }

        private string ValidateImportedRules(IReadOnlySet<string> disabled)
        {
            try
            {
                var validation = runtimeBase.DeepClone().AsObject();
                validation["rules"] = new JsonArray(EnabledImportedRules(disabled)
                    .Select(rule => (JsonNode)JsonValue.Create(rule.Text)).ToArray());
                // 导入只验证提供器声明；启动或校验时展开，再严格编译完整计划。
                if (!NativeProviderExpander.ValidateSource(validation))
                    NativeRoutingPlan.Parse(Serialize(validation), sourceValidation: true);
                return null;
            }
            catch (InvalidDataException error) { return error.Message; }
        }

        internal string RuntimeIssueFor(IReadOnlySet<string> disabled) =>
            setupIssue ?? (RuntimeIssue == null || disabled is not { Count: > 0 } ? RuntimeIssue : ValidateImportedRules(disabled));

        private Profile(UniVpnGateway[] gateways)
        {
            nativeProfile = true;
            Name = "UniVPN 分流";
            root = new JsonObject();
            importedRules = [];
            importedMatches = [];
            sourcePolicies = ["DIRECT", "REJECT"];
            ProxyProviderNames = Array.Empty<string>();
            SetUniVpn(gateways);
        }

        internal static Profile ForUniVpn(UniVpnGateway[] gateways) => new(gateways);
        internal bool? ConfiguredIpv6 => RuntimeIssue == null ? root["ipv6"]?.GetValue<bool>() ?? true : null;

        internal bool HasPolicyGroup(string group) => Volatile.Read(ref policyOptions).ContainsKey(group);

        internal bool HasPolicyOption(string group, string option) =>
            Volatile.Read(ref policyOptions).TryGetValue(group, out string[] options) &&
            options.Contains(option, StringComparer.Ordinal);

        internal PolicyGroupState[] PolicyGroups(IReadOnlyDictionary<string, string> choices) =>
            Volatile.Read(ref policyOptions).Select(pair =>
                new PolicyGroupState(pair.Key, pair.Value, choices.GetValueOrDefault(pair.Key))).ToArray();

        internal IEnumerable<string> RenameablePolicies() =>
            Policies.Concat(Volatile.Read(ref policyOptions).Values.SelectMany(options => options))
                .Where(policy => policy is not ("DIRECT" or "REJECT")).Distinct(StringComparer.Ordinal);

        internal static string UniVpnPolicy(UniVpnGateway gateway)
            => "UniVPN · " + gateway.Host + ":" + gateway.Port + " · " +
                (gateway.PolicyId ?? UniVpnPolicyId(gateway));

        internal static string UniVpnPolicyId(UniVpnGateway gateway)
        {
            string identity = gateway.Host.TrimEnd('.').ToLowerInvariant() + "\n" + gateway.Port + "\n" + gateway.Username;
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..12];
        }

        internal void SetUniVpn(UniVpnGateway[] gateways)
        {
            if (gateways.Select(UniVpnPolicy).Any(sourcePolicies.Contains))
                throw new InvalidDataException("原配置含有与 UniVPN 出口重复的名称，请更名后重新导入。");
            uniVpnGateways = gateways.ToArray();
        }

        private JsonArray Sequence(string key)
        {
            if (root[key] == null)
                return new JsonArray();
            var sequence = root[key] as JsonArray;
            if (sequence == null)
                throw new InvalidDataException(key + " 必须是一个列表。");
            return sequence;
        }

        private void PrepareRuntime()
        {
            foreach (string key in new[] { "proxies", "proxy-groups", "hosts", "sub-rules", "geodata-mode",
                "geodata-loader", "geosite-matcher", "geox-url", "ipv6", "proxy-providers", "rule-providers" })
            {
                if (root[key] is JsonNode value)
                    runtimeBase.Add(key, value.DeepClone());
            }

            if (root["dns"] is JsonNode inputDns)
            {
                var dns = inputDns as JsonObject;
                if (dns == null)
                    throw new InvalidDataException("dns 必须是一个映射。");
                var safeDns = new JsonObject();
                foreach (var entry in dns.Where(entry => entry.Key != "listen"))
                    safeDns.Add(entry.Key, entry.Value?.DeepClone());
                runtimeBase.Add("dns", safeDns);
            }
        }

        internal async Task<string> RuntimeConfigAsync(IEnumerable<RouteRule> rules, ProxyEndpoints endpoints,
            CancellationToken cancellation, IReadOnlyDictionary<string, string> policyChoices = null, bool? enableIpv6 = null,
            IReadOnlySet<string> disabledImportedRules = null)
        {
            if (RuntimeIssueFor(disabledImportedRules) is { } issue)
                throw new InvalidDataException(issue);
            var result = runtimeBase.DeepClone().AsObject();
            if (enableIpv6.HasValue) result["ipv6"] = enableIpv6.Value;
            if (uniVpnGateways.Length > 0)
            {
                var nodes = result["proxies"] as JsonArray;
                if (nodes == null) result["proxies"] = nodes = new JsonArray();
                foreach (UniVpnGateway gateway in uniVpnGateways)
                    nodes.Add(new JsonObject { ["name"] = UniVpnPolicy(gateway), ["type"] = "univpn" });
            }
            result.Add("mixed-port", endpoints.DefaultPort);
            result.Add("allow-lan", false);
            result.Add("bind-address", "127.0.0.1");
            result.Add("mode", "rule");
            result.Add("find-process-mode", "strict");
            result.Add("log-level", "info");
            result.Add("profile", new JsonObject { ["store-selected"] = false, ["store-fake-ip"] = false });
            if (endpoints.Applications.Count > 0)
            {
                var listeners = new JsonArray(endpoints.Applications.Values.Select(port =>
                    (JsonNode)new JsonObject
                    {
                        ["name"] = ProxyEndpoints.ListenerName(port), ["type"] = "mixed",
                        ["listen"] = "127.0.0.1", ["port"] = port
                    }).ToArray());
                result.Add("listeners", listeners);
            }
            var enabledRules = rules.Where(rule => rule.Enabled).ToArray();
            var fallback = enabledRules.LastOrDefault(rule => rule.Kind == RuleKind.Fallback);
            var combined = new JsonArray(enabledRules.Where(rule => rule.Kind != RuleKind.Fallback)
                .Select(rule => (JsonNode)JsonValue.Create(
                rule.Kind == RuleKind.Application
                    ? "OR,((IN-NAME," + ProxyEndpoints.ListenerName(endpoints.Applications[rule.Target]) +
                        "),(PROCESS-NAME," + rule.Target + "))," + rule.Policy
                      : rule.Text)).ToArray());
            string probe = "AND,((IP-CIDR,127.0.0.1/32,no-resolve),(DST-PORT," + endpoints.ProbePort + ")),DIRECT";
            combined.Insert(0, JsonValue.Create(probe));
            bool hasMatch = false;
            foreach (var rule in EnabledImportedRules(disabledImportedRules))
            {
                // 保留首条 MATCH 的位置，避免改变其后原规则的优先级。
                combined.Add(!hasMatch && rule.IsMatch && fallback != null ? fallback.Text : rule.Text);
                hasMatch |= rule.IsMatch;
            }
            if (!hasMatch) combined.Add(fallback?.Text ?? "MATCH," + ImplicitFallback);
            result.Add("rules", combined);
            return await providerExpander.ExpandAsync(result,
                () => CompileWithChoices(result, endpoints, policyChoices), cancellation).ConfigureAwait(false);
        }

        private string CompileWithChoices(JsonObject result, ProxyEndpoints endpoints,
            IReadOnlyDictionary<string, string> choices)
        {
            // 先校验整个候选，再发布已确认的成员列表；无效的已选成员可据此在界面修正。
            string configuration = Serialize(result);
            NativeRoutingPlan.Parse(configuration).ValidateEndpoints(endpoints);
            var options = ReadPolicyOptions(result);
            Volatile.Write(ref policyOptions, options);
            if (choices == null || choices.Count == 0) return configuration;

            foreach (var choice in choices)
                if (!options.TryGetValue(choice.Key, out string[] members) || !members.Contains(choice.Value, StringComparer.Ordinal))
                    throw new InvalidDataException("已选出口不属于当前策略组，请重新选择后保存并应用。");

            foreach (var group in SelectGroups(result))
            {
                if (!choices.TryGetValue(Scalar(group, "name"), out string chosen)) continue;
                var members = (JsonArray)group["proxies"];
                int i = 0;
                while (members[i].GetValue<string>() != chosen) i++;
                if (i == 0) continue;
                JsonNode member = members[i];
                members.RemoveAt(i);
                members.Insert(0, member);
            }
            return Serialize(result);
        }

        private static Dictionary<string, string[]> ReadPolicyOptions(JsonObject config)
        {
            var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var group in SelectGroups(config))
            {
                string name = NativeRoutingPlan.ValidatePolicyName(Scalar(group, "name"));
                string[] options = group["proxies"] is JsonArray members
                    ? members.Select(item => NativeRoutingPlan.ValidatePolicyName(
                        item is JsonValue value && value.TryGetValue(out string option) ? option : null))
                        .Distinct(StringComparer.Ordinal).ToArray()
                    : Array.Empty<string>();
                if (!result.TryAdd(name, options))
                    throw new InvalidDataException("策略组名称重复。");
            }
            return result;
        }

        private static IEnumerable<JsonObject> SelectGroups(JsonObject config) =>
            config["proxy-groups"] is JsonArray groups
                ? groups.OfType<JsonObject>().Where(group => Scalar(group, "type") == "select")
                : Array.Empty<JsonObject>();

        private static string Scalar(JsonObject map, string key) =>
            map[key] is JsonValue value && value.TryGetValue(out string text) ? text : null;

        internal static string Export(IEnumerable<RouteRule> rules)
        {
            return Export(rules, []);
        }

        internal string ExportWithOverrides(IEnumerable<RouteRule> rules, IReadOnlySet<string> disabled) =>
            Export(rules, disabled.Count == 0 ? [] : importedRules.Where(rule => disabled.Contains(rule.Id)));

        private static string Export(IEnumerable<RouteRule> rules, IEnumerable<ImportedRule> disabled)
        {
            var enabledRules = rules.Where(rule => rule.Enabled).ToArray();
            var fallback = enabledRules.LastOrDefault(rule => rule.Kind == RuleKind.Fallback);
            string array = JsonSerializer.Serialize(enabledRules.Where(rule => rule.Kind != RuleKind.Fallback)
                .Select(rule => rule.Text).ToArray());
            var removals = disabled.GroupBy(rule => rule.Text, StringComparer.Ordinal)
                .Select(group => new object[] { group.Key, group.Select(rule => rule.Occurrence).ToArray() }).ToArray();
            string filter = removals.Length == 0 ? "" :
                "  const disabled = new Map(" + JsonSerializer.Serialize(removals) + ");\n" +
                "  const seen = new Map();\n" +
                "  config.rules = (config.rules || []).filter((rule) => {\n" +
                "    if (!disabled.has(rule)) return true;\n" +
                "    const occurrence = (seen.get(rule) || 0) + 1;\n" +
                "    seen.set(rule, occurrence);\n" +
                "    return !disabled.get(rule).includes(occurrence);\n" +
                "  });\n";
            string replaceFallback = fallback == null ? "" :
                "  const index = (config.rules || []).findIndex((rule) => /^\\s*MATCH\\s*,/i.test(rule));\n" +
                "  const fallback = " + JsonSerializer.Serialize(fallback.Text) + ";\n" +
                "  if (index < 0) (config.rules ||= []).push(fallback);\n" +
                "  else config.rules[index] = fallback;\n";
            return "function main(config) {\n" +
                filter +
                replaceFallback +
                "  config.rules = " + array + ".concat(config.rules || []);\n" +
                "  return config;\n}\n";
        }

        private static string Serialize(JsonObject map) => ClashYaml.Serialize(map);
    }
}
