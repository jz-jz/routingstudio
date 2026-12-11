using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace RoutingStudio;

internal sealed record UniVpnCredentialScope(string domain, string tlsName);

internal static class WindowsCredentialStore
{
    private const uint Generic = 1;
    // LOCAL_MACHINE 表示本机的当前用户可跨登录会话使用，凭据不会漫游到其他设备。
    private const uint LocalMachinePersistence = 2;
    private const int NotFound = 1168;
    private const int MaxBlobSize = 2560;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static UniVpnCredentialScope[] List(string accountId)
    {
        string prefix = Prefix(accountId);
        if (!CredEnumerateW(prefix + "*", 0, out uint count, out IntPtr entries))
        {
            if (Marshal.GetLastWin32Error() == NotFound) return [];
            throw new InvalidDataException("无法读取 Windows 凭据管理器。");
        }

        try
        {
            var scopes = new List<UniVpnCredentialScope>();
            for (int index = 0; index < count; index++)
            {
                var entry = Marshal.PtrToStructure<Credential>(Marshal.ReadIntPtr(entries, index * IntPtr.Size));
                ClearBlob(entry);
                if (entry.Type == Generic && TryReadScope(entry.TargetName, prefix, out var scope))
                    scopes.Add(scope);
            }
            return scopes.OrderBy(scope => scope.domain, StringComparer.Ordinal)
                .ThenBy(scope => scope.tlsName, StringComparer.Ordinal).ToArray();
        }
        finally { CredFree(entries); }
    }

    internal static string Read(string accountId, UniVpnCredentialScope scope)
    {
        if (!CredReadW(Target(accountId, scope), Generic, 0, out IntPtr entry))
        {
            if (Marshal.GetLastWin32Error() == NotFound) return null;
            throw new InvalidDataException("无法读取 Windows 中已保存的 UniVPN 密码。");
        }

        var credential = Marshal.PtrToStructure<Credential>(entry);
        try
        {
            if (credential.BlobSize is 0 or > MaxBlobSize || credential.Blob == IntPtr.Zero)
                throw InvalidPassword();
            byte[] bytes = new byte[credential.BlobSize];
            try
            {
                Marshal.Copy(credential.Blob, bytes, 0, bytes.Length);
                string value = Utf8.GetString(bytes);
                if (value.Contains('\0')) throw InvalidPassword();
                return value;
            }
            catch (DecoderFallbackException) { throw InvalidPassword(); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally
        {
            ClearBlob(credential);
            CredFree(entry);
        }
    }

    internal static void Write(string accountId, UniVpnCredentialScope scope, string password)
    {
        byte[] bytes;
        try { bytes = Utf8.GetBytes(password); }
        catch (EncoderFallbackException) { throw new ArgumentException("网关登录密码包含无效字符。"); }
        GCHandle handle = default;
        try
        {
            if (bytes.Length is 0 or > MaxBlobSize || password.Contains('\0'))
                throw new ArgumentException("网关登录密码无法保存，请核对密码长度和字符。");
            handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            var credential = new Credential
            {
                Type = Generic,
                TargetName = Target(accountId, scope),
                Comment = "RoutingStudio UniVPN",
                BlobSize = (uint)bytes.Length,
                Blob = handle.AddrOfPinnedObject(),
                Persist = LocalMachinePersistence
            };
            if (!CredWriteW(ref credential, 0))
                throw new InvalidDataException("Windows 未能保存 UniVPN 密码。可取消勾选「记住密码」后重试。");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (handle.IsAllocated) handle.Free();
        }
    }

    internal static void Forget(string accountId, UniVpnCredentialScope scope)
    {
        if (!CredDeleteW(Target(accountId, scope), Generic, 0) && Marshal.GetLastWin32Error() != NotFound)
            throw new InvalidDataException("Windows 未能忘记已保存的 UniVPN 密码。");
    }

    private static string Prefix(string accountId) => $"RoutingStudio/UniVPN/{accountId}/";

    // 凭据目标名不区分大小写。用十六进制保留认证域原有的大小写，目标名内只有定位信息。
    private static string Target(string accountId, UniVpnCredentialScope scope) =>
        Prefix(accountId) + Convert.ToHexString(Utf8.GetBytes(scope.domain)) + "-" +
        Convert.ToHexString(Utf8.GetBytes(scope.tlsName));

    private static bool TryReadScope(string target, string prefix, out UniVpnCredentialScope scope)
    {
        scope = null;
        if (!target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var suffix = target.AsSpan(prefix.Length);
        int separator = suffix.IndexOf('-');
        if (separator <= 0 || separator == suffix.Length - 1) return false;
        try
        {
            scope = new(Utf8.GetString(Convert.FromHexString(suffix[..separator])),
                Utf8.GetString(Convert.FromHexString(suffix[(separator + 1)..])));
            return true;
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException)
        {
            return false;
        }
    }

    private static InvalidDataException InvalidPassword() =>
        new("已保存的 UniVPN 密码无法读取，请输入新密码。");

    private static void ClearBlob(Credential credential)
    {
        if (credential.Blob != IntPtr.Zero && credential.BlobSize is > 0 and <= MaxBlobSize)
            Marshal.Copy(new byte[credential.BlobSize], 0, credential.Blob, (int)credential.BlobSize);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes, TargetAlias, UserName;
    }

    [DllImport("Advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredEnumerateW(string filter, uint flags, out uint count, out IntPtr credentials);

    [DllImport("Advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("Advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredWriteW([In] ref Credential credential, uint flags);

    [DllImport("Advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("Advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(IntPtr buffer);
}
