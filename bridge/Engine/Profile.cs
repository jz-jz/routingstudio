using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
#if NET10_0_OR_GREATER
using System.Text.Json;
#else
using System.Web.Script.Serialization;
#endif
using YamlDotNet.RepresentationModel;

namespace RoutingStudio
{
    internal enum RuleKind { Application, Domain, AddressAndPort }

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

        internal RouteRule(RuleKind kind, string target, string port, string policy)
        {
            if (string.IsNullOrEmpty(policy) || policy.Any(char.IsControl) || policy.Contains(","))
                throw new ArgumentException("请选一个规则可用的节点或策略组。");

            Kind = kind;
            Policy = policy;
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
                default:
                    throw new ArgumentOutOfRangeException("kind");
            }
        }
    }

    internal sealed class Profile
    {
        private readonly YamlMappingNode root;
        private readonly YamlSequenceNode importedRules;
        private readonly YamlMappingNode runtimeBase = new YamlMappingNode();
        internal readonly string Name;
        internal readonly string FilePath;
        internal readonly string ContentFingerprint;
        internal readonly string RuntimeIssue;
        internal readonly string[] Policies;
        internal readonly string[] ProxyProviderNames;
        internal int RuleCount { get { return importedRules.Children.Count; } }

        internal IEnumerable<string> ReadRules(int offset, int limit) =>
            importedRules.Children.Skip(offset).Take(limit).Select(rule =>
            {
                string text = ((YamlScalarNode)rule).Value;
                return text.Length > 512 ? text.Substring(0, 512) + "…" : text;
            });

        internal static string DisplayName(string name, string fallback) =>
            string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Contains("://") || name.Any(char.IsControl)
                ? fallback : name.Trim();

        internal Profile(string path, string workspaceId)
        {
            FilePath = Path.GetFullPath(path);
            Name = Path.GetFileName(FilePath);
            var stream = new YamlStream();
            using (var file = File.OpenRead(FilePath))
            {
                if (file.Length > 4 * 1024 * 1024)
                    throw new InvalidDataException("配置超过 4 MiB。");
                using (var hash = SHA256.Create())
                    ContentFingerprint = Convert.ToBase64String(hash.ComputeHash(file));
                file.Position = 0;
                using (var reader = new StreamReader(file, new UTF8Encoding(false, true), true))
                    stream.Load(reader);
            }
            if (stream.Documents.Count != 1 || !(stream.Documents[0].RootNode is YamlMappingNode))
                throw new InvalidDataException("需要一个 Clash YAML 或 JSON 配置。");

            root = (YamlMappingNode)stream.Documents[0].RootNode;
            importedRules = Sequence("rules");
            if (importedRules.Children.Any(node => !(node is YamlScalarNode) ||
                string.IsNullOrWhiteSpace(((YamlScalarNode)node).Value)))
                throw new InvalidDataException("原配置的 rules 必须由规则字符串组成。");

            var policies = new List<string> { "DIRECT", "REJECT" };
            foreach (string key in new[] { "proxies", "proxy-groups" })
            {
                foreach (YamlNode entry in Sequence(key))
                {
                    var mapping = entry as YamlMappingNode;
                    string name = mapping == null ? null : Scalar(mapping, "name");
                    if (string.IsNullOrWhiteSpace(name))
                        throw new InvalidDataException("节点或策略组缺少名称。");
                    policies.Add(name);
                }
            }
            Policies = policies.Distinct(StringComparer.Ordinal).ToArray();
            ProxyProviderNames = root.Children.TryGetValue(new YamlScalarNode("proxy-providers"), out var providers) &&
                providers is YamlMappingNode mappedProviders
                ? mappedProviders.Children.Keys.Select(key =>
                    DisplayName((key as YamlScalarNode)?.Value, "未命名提供器")).Take(50).ToArray()
                : Array.Empty<string>();
            try { PrepareRuntime(workspaceId); }
            catch (InvalidDataException error) { RuntimeIssue = error.Message; }
        }

        private YamlSequenceNode Sequence(string key)
        {
            YamlNode value;
            if (!root.Children.TryGetValue(new YamlScalarNode(key), out value))
                return new YamlSequenceNode();
            var sequence = value as YamlSequenceNode;
            if (sequence == null)
                throw new InvalidDataException(key + " 必须是一个列表。");
            return sequence;
        }

        private void PrepareRuntime(string workspaceId)
        {
            foreach (string key in new[] { "proxies", "proxy-groups", "hosts", "sub-rules", "geodata-mode",
                "geodata-loader", "geosite-matcher", "geox-url", "ipv6" })
            {
                YamlNode value;
                if (root.Children.TryGetValue(new YamlScalarNode(key), out value))
                    runtimeBase.Add(key, value);
            }

            AddProviders(runtimeBase, "proxy-providers", workspaceId);
            AddProviders(runtimeBase, "rule-providers", workspaceId);
            YamlNode inputDns;
            if (root.Children.TryGetValue(new YamlScalarNode("dns"), out inputDns))
            {
                var dns = inputDns as YamlMappingNode;
                if (dns == null)
                    throw new InvalidDataException("dns 必须是一个映射。");
                var safeDns = new YamlMappingNode();
                foreach (var entry in dns.Children.Where(entry => entry.Key.ToString() != "listen"))
                    safeDns.Add(entry.Key, entry.Value);
                runtimeBase.Add("dns", safeDns);
            }
        }

        internal string RuntimeConfig(IEnumerable<RouteRule> rules, ProxyEndpoints endpoints)
        {
            if (RuntimeIssue != null)
                throw new InvalidDataException(RuntimeIssue);
            var result = new YamlMappingNode(runtimeBase.Children);
            result.Add("mixed-port", endpoints.DefaultPort.ToString(CultureInfo.InvariantCulture));
            result.Add("allow-lan", new YamlScalarNode("false"));
            result.Add("bind-address", "127.0.0.1");
            result.Add("mode", "rule");
            result.Add("find-process-mode", "strict");
            result.Add("log-level", "info");
            result.Add("profile", new YamlMappingNode { { "store-selected", "false" }, { "store-fake-ip", "false" } });
            if (endpoints.Applications.Count > 0)
            {
                var listeners = new YamlSequenceNode(endpoints.Applications.Values.Select(port =>
                    new YamlMappingNode
                    {
                        { "name", ProxyEndpoints.ListenerName(port) }, { "type", "mixed" },
                        { "listen", "127.0.0.1" }, { "port", port.ToString(CultureInfo.InvariantCulture) }
                    }));
                result.Add("listeners", listeners);
            }
            var combined = new YamlSequenceNode(rules.Select(rule => new YamlScalarNode(
                rule.Kind == RuleKind.Application
                    ? "OR,((IN-NAME," + ProxyEndpoints.ListenerName(endpoints.Applications[rule.Target]) +
                        "),(PROCESS-NAME," + rule.Target + "))," + rule.Policy
                    : rule.Text)));
            string probe = "AND,((IP-CIDR,127.0.0.1/32,no-resolve),(DST-PORT," + endpoints.ProbePort + ")),DIRECT";
            combined.Children.Insert(0, new YamlScalarNode(probe));
            foreach (YamlNode rule in importedRules)
                combined.Add(rule);
            if (!importedRules.Children.Any(rule => ((YamlScalarNode)rule).Value.StartsWith("MATCH,", StringComparison.OrdinalIgnoreCase)))
                combined.Add("MATCH,REJECT");
            result.Add("rules", combined);
            return Serialize(result);
        }

        private void AddProviders(YamlMappingNode result, string key, string workspaceId)
        {
            YamlNode value;
            if (!root.Children.TryGetValue(new YamlScalarNode(key), out value))
                return;
            var providers = value as YamlMappingNode;
            if (providers == null)
                throw new InvalidDataException(key + " 必须是一个映射。");

            var normalized = new YamlMappingNode();
            foreach (var entry in providers.Children)
            {
                var provider = entry.Value as YamlMappingNode;
                string type = provider == null ? null : Scalar(provider, "type");
                if (type != "inline" && type != "http")
                    throw new InvalidDataException("仅支持内联或 HTTP(S) 节点和规则提供器。可以查看原规则；要启动，请改用不依赖外部本地文件的配置。");
                var scoped = new YamlMappingNode();
                foreach (var setting in provider.Children.Where(setting => setting.Key.ToString() != "path"))
                    scoped.Add(setting.Key, setting.Value);
                if (type == "http")
                {
                    Uri url;
                    if (!Uri.TryCreate(Scalar(provider, "url"), UriKind.Absolute, out url) ||
                        (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
                        throw new InvalidDataException("HTTP 节点或规则集缺少有效的下载地址。");
                    using (var hash = SHA256.Create())
                    {
                        // 缓存按工作区和提供器内容隔离，认证头只参与哈希。
                        string identity = workspaceId + "\n" + key + "\n" + entry.Key + "\n" + Serialize(scoped);
                        string fingerprint = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", "");
                        scoped.Add("path", "providers/" + fingerprint + ".yaml");
                    }
                }
                normalized.Add(entry.Key, scoped);
            }
            result.Add(key, normalized);
        }

        private static string Scalar(YamlMappingNode map, string key)
        {
            YamlNode value;
            return map.Children.TryGetValue(new YamlScalarNode(key), out value) && value is YamlScalarNode
                ? ((YamlScalarNode)value).Value : null;
        }

        internal static string Export(IEnumerable<RouteRule> rules)
        {
#if NET10_0_OR_GREATER
            string array = JsonSerializer.Serialize(rules.Select(rule => rule.Text).ToArray());
#else
            string array = new JavaScriptSerializer().Serialize(rules.Select(rule => rule.Text).ToArray());
#endif
            return "function main(config) {\n" +
                "  config.rules = " + array + ".concat(config.rules || []);\n" +
                "  return config;\n}\n";
        }

        private static string Serialize(YamlMappingNode map)
        {
            using (var output = new StringWriter(CultureInfo.InvariantCulture))
            {
                new YamlStream(new YamlDocument(map)).Save(output);
                return output.ToString();
            }
        }
    }
}
