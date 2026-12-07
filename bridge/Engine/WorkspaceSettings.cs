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
        }

        internal string ProfilePath { get { return data.ProfilePath; } set { data.ProfilePath = value; } }
        internal string ProfileFingerprint { get => data.ProfileFingerprint; set => data.ProfileFingerprint = value; }
        internal string ClashSubscriptionName { get => data.ClashSubscriptionName; set => data.ClashSubscriptionName = value; }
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

        internal void ImportPolicyChoices(string fingerprint, IReadOnlyDictionary<string, string> imported)
        {
            if (fingerprint == null || imported == null) return;
            var existing = data.PolicySelections.GetValueOrDefault(fingerprint) ?? new();
            data.PolicySelections[fingerprint] = new()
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

        internal UniVpnGateway[] MergeUniVpn(UniVpnGateway[] gateways, bool preserveMissingUsername = true) =>
            gateways.Select(gateway =>
            {
                var previous = UniVpnGateways.Where(saved => saved.Host == gateway.Host && saved.Port == gateway.Port).ToArray();
                return previous.Length == 1 ? gateway with
                {
                    Username = preserveMissingUsername && gateway.Username == null ? previous[0].Username : gateway.Username,
                    CertificateSha256 = gateway.CertificateSha256 ?? previous[0].CertificateSha256
                } : gateway;
            }).ToArray();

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

        internal ProxyEndpoints GetEndpoints(IEnumerable<RouteRule> rules, int probePort = 0)
        {
            var active = rules.Where(rule => rule.Kind == RuleKind.Application)
                .Select(rule => rule.Target).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            string[] missing = active.Where(name => !data.Applications.ContainsKey(name)).ToArray();
            int missingDefault = data.DefaultPort == 0 ? 1 : 0;
            var used = new HashSet<int>(data.Applications.Values) { data.DefaultPort, probePort };
            int[] ports = ProxyEngine.AvailablePorts(missing.Length + missingDefault + 1, used);
            if (missingDefault == 1 || missing.Length > 0)
            {
                SettingsData updated = data.Copy();
                if (missingDefault == 1)
                    updated.DefaultPort = ports[1];
                for (int index = 0; index < missing.Length; index++)
                    updated.Applications.Add(missing[index], ports[index + 1 + missingDefault]);
                Save(updated);
            }
            return new ProxyEndpoints(data.DefaultPort, probePort == 0 ? ports[0] : probePort,
                active.ToDictionary(name => name, name => data.Applications[name], StringComparer.OrdinalIgnoreCase));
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

        internal static T Read<T>(string path, FileShare share = FileShare.Read)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, share))
            {
                if (file.Length > 1024 * 1024)
                    throw new InvalidDataException("文件超过 1 MiB。");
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

        internal static void WriteText(string path, string text)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] bytes = Utf8.GetBytes(text);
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
        public string RulesPath { get; set; }
        public int DefaultPort { get; set; }
        public Dictionary<string, int> Applications { get; set; }
        public bool UniVpnAutoImport { get; set; }
        public bool AutomaticUpdate { get; set; }
        public string ClashSubscriptionName { get; set; }
        public UniVpnGateway[] UniVpnGateways { get; set; }
        public Dictionary<string, SavedPolicyChoices> PolicySelections { get; set; } = new(StringComparer.Ordinal);
        public string CaptureMode { get; set; } = "tun";
        public bool? EnableIpv6 { get; set; }

        internal SettingsData Copy()
        {
            var copy = (SettingsData)MemberwiseClone();
            copy.Applications = new Dictionary<string, int>(Applications, StringComparer.OrdinalIgnoreCase);
            copy.PolicySelections = new Dictionary<string, SavedPolicyChoices>(PolicySelections, StringComparer.Ordinal);
            return copy;
        }
    }
}
