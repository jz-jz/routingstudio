using System.Security.Cryptography;
using System.Text;

namespace RoutingStudio;

internal sealed record UniVpnCredentialState(string gatewayId, UniVpnCredentialScope[] saved, string error = null);

internal sealed partial class DesktopWorkspace
{
    // 缓存仅存定位信息，只有用户选择使用已保存密码时才会取出密码。
    private readonly Dictionary<string, UniVpnCredentialState> uniVpnCredentialStates = new(StringComparer.Ordinal);

    internal UniVpnCredentialState GetUniVpnCredentialState(UniVpnGateway gateway)
    {
        string id = UniVpnCredentialId(gateway);
        if (!UniVpnDiscovery.ValidUsername(gateway.Username)) return new(id, []);
        if (uniVpnCredentialStates.TryGetValue(id, out var state)) return state;
        try { state = new(id, WindowsCredentialStore.List(id)); }
        catch (InvalidDataException error) { state = new(id, [], error.Message); }
        uniVpnCredentialStates[id] = state;
        return state;
    }

    internal void ConnectUniVpnWithCredential(string expectedGateway, string secret,
        string domain, string tlsName, bool onDemand, bool remember, bool useSaved)
    {
        UniVpnGateway gateway = CredentialGateway(expectedGateway);
        UniVpnCredentialScope scope = CredentialScope(gateway, domain, tlsName);
        if (useSaved)
        {
            if (secret != null || remember)
                throw new ArgumentException("请选择使用已保存的密码，或输入网关登录密码。");

            // 凭据可能已在 Windows 凭据管理器中被移除，使用后重新检查保存状态。
            uniVpnCredentialStates.Remove(expectedGateway);
            secret = WindowsCredentialStore.Read(expectedGateway, scope) ??
                throw new InvalidDataException("此认证配置的已保存密码已不存在，请输入网关登录密码。");
        }

        uniVpn.Connect(gateway, secret, scope.domain, scope.tlsName, onDemand,
            remember ? password =>
            {
                uniVpnCredentialStates.Remove(expectedGateway);
                WindowsCredentialStore.Write(expectedGateway, scope, password);
            } : null);
    }

    internal void ForgetUniVpnPassword(string expectedGateway, string domain, string tlsName)
    {
        UniVpnGateway gateway = CredentialGateway(expectedGateway);
        WindowsCredentialStore.Forget(expectedGateway, CredentialScope(gateway, domain, tlsName));
        uniVpnCredentialStates.Remove(expectedGateway);
    }

    private UniVpnGateway CredentialGateway(string expectedGateway)
    {
        UniVpnGateway gateway = UniVpnGateways.FirstOrDefault(item => UniVpnCredentialId(item) == expectedGateway)
            ?? throw new InvalidDataException("UniVPN 站点已变化，请重新打开账号窗口。");
        if (!UniVpnDiscovery.ValidUsername(gateway.Username))
            throw new InvalidDataException("请先为该 UniVPN 站点填写有效用户名。");
        return gateway;
    }

    private static string UniVpnCredentialId(UniVpnGateway gateway)
    {
        string key = FormattableString.Invariant(
            $"{UniVpnCoordinator.NormalizeGatewayHost(gateway.Host)}\n{gateway.Port}\n{gateway.Username}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    private static UniVpnCredentialScope CredentialScope(UniVpnGateway gateway, string domain, string tlsName)
    {
        string authDomain = string.IsNullOrWhiteSpace(domain) ? gateway.Host : domain.Trim();
        string tls = string.IsNullOrWhiteSpace(tlsName) ? gateway.Host : tlsName.Trim();
        return new(authDomain, tls.ToLowerInvariant());
    }
}
