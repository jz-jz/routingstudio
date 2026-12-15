using System.Globalization;
using System.Net;
using System.Text;

namespace RoutingStudio;

internal sealed record UniVpnGateway(string Host, int Port, string Username = null, string CertificateSha256 = null,
    string PolicyId = null, UniVpnCredentialScope AutoScope = null);
internal sealed record UniVpnScan(bool Found, UniVpnGateway[] Gateways, bool Incomplete);

internal static class UniVpnDiscovery
{
    private const int ProfileLimit = 128;
    private const int ProfileSize = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static UniVpnScan Find() =>
        Find(Environment.GetEnvironmentVariable("APPDATA") ?? string.Empty);

    internal static UniVpnScan Find(string appData)
    {
        if (!Path.IsPathFullyQualified(appData) || appData.StartsWith(@"\\", StringComparison.Ordinal))
            return new(false, [], false);
        string client = Path.Combine(appData, "UniVPN");
        string config = Path.Combine(client, "config");
        if (!Directory.Exists(client))
            return new(false, [], false);
        try
        {
            if (IsLink(client) || !Directory.Exists(config) || IsLink(config))
                return new(true, [], true);
            string[] files = Directory.EnumerateFiles(config, "*.ini").Take(ProfileLimit + 1).ToArray();
            if (files.Length > ProfileLimit)
                return new(true, [], true);
            var gateways = new HashSet<UniVpnGateway>();
            bool incomplete = false;
            foreach (string file in files)
            {
                try
                {
                    var gateway = IsLink(file) ? null : ReadGateway(file);
                    if (gateway == null)
                        incomplete = true;
                    else
                        gateways.Add(gateway);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
                {
                    incomplete = true;
                }
            }
            return new(true, gateways.OrderBy(item => item.Host, StringComparer.Ordinal)
                .ThenBy(item => item.Port).ThenBy(item => item.Username, StringComparer.Ordinal).ToArray(), incomplete);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(true, [], true);
        }
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    internal static bool ValidUsername(string value) => value is { Length: > 0 and <= 128 } && !string.IsNullOrWhiteSpace(value) &&
        !value.Any(character => char.IsControl(character) || char.GetUnicodeCategory(character) == UnicodeCategory.Format);

    private static UniVpnGateway ReadGateway(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        Span<byte> bytes = stackalloc byte[4096];
        int count;
        while ((count = file.Read(bytes)) > 0)
        {
            if (buffer.Length + count > ProfileSize)
                return null;
            buffer.Write(bytes[..count]);
        }
        buffer.Position = 0;
        using var reader = new StreamReader(buffer, Utf8, detectEncodingFromByteOrderMarks: true);
        string host = null;
        string port = null;
        string username = null;
        string profileUser = null;
        bool duplicateUsername = false;
        bool duplicateProfileUser = false;
        bool global = false;
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.AsSpan().Trim();
            if (line.IsEmpty || line[0] is ';' or '#')
                continue;
            if (line[0] == '[')
            {
                global = line.Equals("[GLOBAL]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!global)
                continue;
            int equals = line.IndexOf('=');
            if (equals < 1)
                continue;
            var name = line[..equals].Trim();
            if (name.Equals("GatewayAddress", StringComparison.OrdinalIgnoreCase))
            {
                if (host != null) return null;
                host = line[(equals + 1)..].Trim().ToString();
            }
            else if (name.Equals("GatewayPort", StringComparison.OrdinalIgnoreCase))
            {
                if (port != null) return null;
                port = line[(equals + 1)..].Trim().ToString();
            }
            else if (name.Equals("UserName", StringComparison.OrdinalIgnoreCase))
            {
                duplicateUsername |= username != null;
                username = line[(equals + 1)..].Trim().ToString();
            }
            else if (name.Equals("ProfileUser", StringComparison.OrdinalIgnoreCase))
            {
                duplicateProfileUser |= profileUser != null;
                profileUser = line[(equals + 1)..].Trim().ToString();
            }
        }
        if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out int number) || number is < 1 or > 65535)
            return null;
        if (host == null || host.Length > 253 || host.Contains('%'))
            return null;
        bool useUsername = !string.IsNullOrEmpty(username);
        string account = useUsername ? username : profileUser;
        if ((useUsername ? duplicateUsername : duplicateProfileUser) || !ValidUsername(account))
            account = null;
        if (IPAddress.TryParse(host, out var address))
            return new(address.ToString(), number, account);
        return Uri.CheckHostName(host) == UriHostNameType.Dns && host.All(char.IsAscii)
            ? new(host.ToLowerInvariant(), number, account) : null;
    }
}
