using System.Security.Cryptography;

namespace RoutingStudio;

internal static class WindowsCredentialStoreTest
{
    internal static int Run()
    {
        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var first = new UniVpnCredentialScope("test-domain", "vpn.example.test");
        var second = new UniVpnCredentialScope("Test-Domain", "vpn.example.test");
        string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        string updated = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        try
        {
            if (WindowsCredentialStore.Read(id, first) != null || WindowsCredentialStore.List(id).Length != 0)
                throw new InvalidOperationException("随机测试身份不应已有凭据。");
            WindowsCredentialStore.Write(id, first, password);
            WindowsCredentialStore.Write(id, second, updated);
            if (WindowsCredentialStore.Read(id, first) != password || WindowsCredentialStore.Read(id, second) != updated ||
                WindowsCredentialStore.List(id).Length != 2)
                throw new InvalidOperationException("密码未按认证域独立保存。");
            WindowsCredentialStore.Write(id, first, updated);
            if (WindowsCredentialStore.Read(id, first) != updated) throw new InvalidOperationException("密码更新未生效。");
            WindowsCredentialStore.Forget(id, first);
            if (WindowsCredentialStore.Read(id, first) != null || WindowsCredentialStore.List(id).Length != 1)
                throw new InvalidOperationException("忘记密码影响了其他认证配置。");
            return 4;
        }
        finally
        {
            WindowsCredentialStore.Forget(id, first);
            WindowsCredentialStore.Forget(id, second);
        }
    }
}
