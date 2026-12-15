using System.Security.Cryptography;
using System.Text;

namespace RoutingStudio;

internal sealed record UniVpnCredentialState(string gatewayId, UniVpnCredentialScope[] saved, string error = null,
    UniVpnCredentialScope autoScope = null, bool autoConnectSupported = true);

internal sealed partial class DesktopWorkspace
{
    // 仅缓存凭据定位信息。自动认证只在实际命中已授权的出口时读取密码。
    private readonly Dictionary<string, UniVpnCredentialState> uniVpnCredentialStates = new(StringComparer.Ordinal);

    internal UniVpnCredentialState GetUniVpnCredentialState(UniVpnGateway gateway)
    {
        string id = UniVpnCredentialId(gateway);
        if (!UniVpnDiscovery.ValidUsername(gateway.Username)) return new(id, []);
        if (!uniVpnCredentialStates.TryGetValue(id, out var state))
        {
            try { state = new(id, WindowsCredentialStore.List(id)); }
            catch (InvalidDataException error) { state = new(id, [], error.Message); }
            uniVpnCredentialStates[id] = state;
        }
        return state with { autoScope = gateway.AutoScope };
    }

    internal void SetUniVpnAutoConnect(string expectedGateway, string domain, string tlsName, bool enabled)
    {
        UniVpnGateway gateway = CredentialGateway(expectedGateway);
        if (string.IsNullOrWhiteSpace(domain) || string.IsNullOrWhiteSpace(tlsName))
            throw new InvalidDataException("请选择已保存的 UniVPN 认证配置。");
        var scope = CredentialScope(gateway, domain, tlsName);
        if (enabled)
        {
            if (uniVpn.GetState(gateway).status == "disconnecting")
                throw new InvalidDataException("此 UniVPN 账号正在断开，请稍后再开启自动认证。");
            if (gateway.AutoScope != null && gateway.AutoScope != scope)
                throw new InvalidDataException("请先关闭当前认证配置的自动认证。");
            uniVpnCredentialStates.Remove(expectedGateway);
            var state = GetUniVpnCredentialState(gateway);
            if (!state.saved.Contains(scope))
                throw new InvalidDataException(state.error ?? "此认证配置尚未保存密码，请先记住密码。");
            settings.SetUniVpnAutoScope(gateway, scope);
            if (CaptureActive) ArmUniVpn(gateway with { AutoScope = scope });
        }
        else
        {
            if (gateway.AutoScope != scope)
                throw new InvalidDataException("自动认证配置已变化，请重新打开账号窗口。");
            DisableUniVpnAutoConnect(gateway);
        }
    }

    private void ArmUniVpn(UniVpnGateway gateway)
    {
        if (gateway.AutoScope is not { } scope) return;
        string id = UniVpnCredentialId(gateway);
        uniVpn.ArmSaved(gateway, () => UniVpnGateways.Contains(gateway) ? WindowsCredentialStore.Read(id, scope) : null);
    }

    private void DisableUniVpnAutoConnect(UniVpnGateway gateway)
    {
        _ = uniVpn.DisconnectAsync(gateway, automaticOnly: true);
        settings.SetUniVpnAutoScope(gateway, null);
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
        var scope = CredentialScope(gateway, domain, tlsName);
        if (gateway.AutoScope == scope) DisableUniVpnAutoConnect(gateway);
        WindowsCredentialStore.Forget(expectedGateway, scope);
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
