using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RoutingStudio;

internal sealed record UniVpnServerIdentity(string certificateSha256, string subject, string issuer,
    string validFrom, string validTo, string tlsServerName, bool certificateTrusted, string protocol, string error);

internal static class UniVpnServerProbe
{
    internal static async Task<UniVpnServerIdentity> InspectAsync(UniVpnGateway gateway, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        UniVpnServerIdentity identity = null;
        try
        {
            using var socket = await NativeEgress.ConnectAsync(gateway.Host, gateway.Port, true, deadline.Token).ConfigureAwait(false);
            using var stream = new SslStream(new NetworkStream(socket, ownsSocket: false), false,
                (_, certificate, _, errors) =>
                {
                    if (certificate == null) return false;
                    using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                    identity = new(leaf.GetCertHashString(HashAlgorithmName.SHA256), leaf.Subject, leaf.Issuer,
                        leaf.NotBefore.ToUniversalTime().ToString("O"), leaf.NotAfter.ToUniversalTime().ToString("O"),
                        leaf.GetNameInfo(X509NameType.DnsName, false), errors == SslPolicyErrors.None, null,
                        DateTime.UtcNow < leaf.NotBefore.ToUniversalTime() || DateTime.UtcNow > leaf.NotAfter.ToUniversalTime()
                            ? "网关证书已过期或尚未生效，不能确认信任。" : null);
                    // 探测连接没有任何凭据入口，只允许读取证书和无账号的版本握手。
                    return true;
                });
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = gateway.Host, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.Online
            }, deadline.Token).ConfigureAwait(false);
            var generation = await UniVpnProtocol.CheckHelloAsync(stream, gateway.Host, deadline.Token).ConfigureAwait(false);
            return identity with { protocol = generation == UniVpnProtocol.Generation.V1 ? "v1" : "legacy" };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or SocketException or AuthenticationException or NotSupportedException or
            OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            string issue = error switch
            {
                OperationCanceledException => "网关检查超时，请确认当前网络可达。",
                NotSupportedException or InvalidDataException => "网关未接受当前支持的 UniVPN 协议。",
                _ => "网关连接或 TLS 检查失败。"
            };
            return identity == null ? new(null, null, null, null, null, null, false, null, issue) : identity with { error = issue };
        }
    }
}
