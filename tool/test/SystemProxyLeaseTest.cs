using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace RoutingStudio;

// 只测试内存转换和构建暂存目录的 ACL，不调用 WinINet、防火墙、DPAPI 或监护进程。
internal sealed partial class SystemProxyLease
{
    static void Main()
    {
        Check(IsFirewallRuleMissing(new FileNotFoundException()) &&
            IsFirewallRuleMissing(new COMException(null, unchecked((int)0x80070490))) &&
            !IsFirewallRuleMissing(new UnauthorizedAccessException()) &&
            !IsFirewallRuleMissing(new DirectoryNotFoundException()) &&
            !IsFirewallRuleMissing(new COMException(null, unchecked((int)0x800706BA))),
            "firewall interop recognizes only exact missing-rule HRESULTs");
        CheckFirewallOwnership();

        const uint UnrelatedFlag = 0x100;
        var before = new Settings(Direct | AutoConfig | AutoDetect | UnrelatedFlag,
            "http=old.example.invalid:80;https=old.example.invalid:81",
            "<local>;old.example.invalid", "https://old.example.invalid/proxy.pac");
        var applied = ForLease(before, 23456);
        Check(applied.Server == "http=127.0.0.1:23456;https=127.0.0.1:23456" &&
            applied.Flags == (ManualFlags | UnrelatedFlag) && applied.Bypass == "" &&
            applied.Pac == before.Pac, "lease options");
        Check(SameSettings(PlanRestore(before, applied, applied), before), "normal restore");
        Check(SameSettings(PlanRestore(before, applied, before), before), "recovery is idempotent");

        var userServer = applied with { Server = "user.example.invalid:8080" };
        Check(ReferenceEquals(PlanRestore(before, applied, userServer), userServer), "new server owns related settings");
        var userBypass = applied with { Bypass = "user.example.invalid" };
        var restored = PlanRestore(before, applied, userBypass);
        Check(restored.Bypass == userBypass.Bypass && restored.Server == before.Server &&
            restored.Flags == (Direct | UnrelatedFlag), "new bypass is retained without replaying old PAC flags");

        var userPac = applied with { Pac = "https://user.example.invalid/new.pac" };
        restored = PlanRestore(before, applied, userPac);
        Check(restored.Pac == userPac.Pac && restored.Bypass == before.Bypass &&
            restored.Server == before.Server && restored.Flags == (Direct | UnrelatedFlag), "new PAC is not rewritten or auto-enabled");
        var userFlags = userPac with { Flags = Direct | AutoConfig | UnrelatedFlag };
        restored = PlanRestore(before, applied, userFlags);
        Check(restored.Flags == userFlags.Flags && restored.Pac == userFlags.Pac &&
            restored.Server == before.Server, "independent flag changes retained");

        var initiallyUnset = new Settings(Direct, null, null, null);
        var local = ForLease(initiallyUnset, 1);
        Check(SameSettings(PlanRestore(initiallyUnset, local, local with { Bypass = null, Pac = "" }), initiallyUnset),
            "WinINet empty and absent strings");
        var partialApply = before with { Server = applied.Server };
        Check(SameSettings(PlanRestore(before, applied, partialApply), before), "crash after writing lease server");
        var partialRestore = applied with { Flags = before.Flags, Bypass = before.Bypass };
        Check(SameSettings(PlanRestore(before, applied, partialRestore), before), "crash before restoring original server");

        var pending = new Journal(RecoveryVersion, Guid.NewGuid(), 1122, 42, 23456, null);
        Check(ConvertJournal(pending) is { Before: null } pendingRead && pendingRead.Id == pending.Id,
            "pending journal cannot restore");
        var armed = pending with { Before = before };
        var decoded = ConvertJournal(armed);
        Check(decoded.Id == armed.Id && decoded.OwnerPid == armed.OwnerPid && decoded.OwnerStart == armed.OwnerStart &&
            decoded.Port == armed.Port && SameSettings(decoded.Before, before), "armed journal conversion");
        Check(!decoded.Before.ToString().Contains(".invalid", StringComparison.Ordinal) &&
            !decoded.ToString().Contains(".invalid", StringComparison.Ordinal), "no diagnostic interpolation of settings");
        RejectJournal(pending with { Version = RecoveryVersion + 1 });
        RejectJournal(pending with { Id = Guid.Empty });
        RejectJournal(pending with { OwnerStart = 0 });
        RejectJournal(pending with { Port = 0 });
        var adapterGuid = Guid.NewGuid();
        const ulong adapterLuid = (53UL << 48) | (123UL << 24);
        var intent = new TunAdapterFingerprint(adapterGuid, WintunInstanceId(adapterGuid), 0);
        var registered = intent with { Luid = adapterLuid };
        Check(ConvertJournal(pending with { TunAdapter = intent }).TunAdapter == intent &&
            ConvertJournal(pending with { TunAdapter = registered }).TunAdapter == registered,
            "Wintun intent and confirmed binding survive the journal round trip");
        RejectJournal(pending with { TunAdapter = intent with { DeviceInstanceId = WintunInstanceId(Guid.NewGuid()) } });
        Check(MatchesTunIdentity(intent, adapterGuid, 123, 53, null) &&
            MatchesTunIdentity(registered, adapterGuid, 123, 53, adapterLuid) &&
            !MatchesTunIdentity(registered, Guid.NewGuid(), 123, 53, adapterLuid) &&
            !MatchesTunIdentity(registered, adapterGuid, 124, 53, null) &&
            !MatchesTunIdentity(registered, adapterGuid, 123, 53, adapterLuid + 1),
            "Wintun removal identity rejects mismatched GUID and LUID");
        try { DecodeJournal("{"u8); throw new InvalidOperationException("malformed journal was accepted"); }
        catch (InvalidDataException) { }

        int pointer = IntPtr.Size;
        Check(Marshal.SizeOf<OptionList>() == (pointer == 8 ? 32 : 20) &&
            Marshal.OffsetOf<OptionList>(nameof(OptionList.Options)).ToInt32() == (pointer == 8 ? 24 : 16) &&
            Marshal.SizeOf<Option>() == (pointer == 8 ? 16 : 12) &&
            Marshal.OffsetOf<Option>(nameof(Option.Value)).ToInt32() == pointer &&
            Marshal.SizeOf<DataBlob>() == 2 * pointer, "Windows native layout");
        if (OperatingSystem.IsWindows())
        {
            var user = new SecurityIdentifier("S-1-5-21-1-2-3-1001");
            var other = new SecurityIdentifier("S-1-5-21-1-2-3-1002");
            var descriptor = new DirectorySecurity();
            SetUserOnlyAcl(descriptor, user, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
            CheckUserOnlyAcl(descriptor, user);
            descriptor.AddAccessRule(new FileSystemAccessRule(other, FileSystemRights.Read, AccessControlType.Allow));
            try
            {
                CheckUserOnlyAcl(descriptor, user);
                throw new InvalidOperationException("shared recovery ACL was accepted");
            }
            catch (UnauthorizedAccessException) { }

            // helper 的 finally 会回收整个构建暂存区，包括这里新建的目录。
            string path = JournalPath(Path.Combine(AppContext.BaseDirectory, $"recovery-acl-{Guid.NewGuid():N}"));
            Check(!EnsureRecoveryDirectory(path, create: false), "new recovery directory is absent");
            Check(EnsureRecoveryDirectory(path, create: true), "create recovery directory without stale attributes");
            var created = new DirectoryInfo(Path.GetDirectoryName(path)!);
            Check(created.Exists && (created.Attributes & FileAttributes.ReparsePoint) == 0,
                "fresh recovery directory exists and is not a reparse point");
            CheckUserOnlyAcl(created.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), UserSid());
            Check(EnsureRecoveryDirectory(path, create: false), "read back the existing recovery directory ACL");
            Console.WriteLine("PASS: fresh recovery directory and persisted current-user-only ACL");
        }
        Console.WriteLine("PASS: proxy ownership, partial recovery, journal conversion/redaction and native layouts");
    }

    static void CheckFirewallOwnership()
    {
        var expected = new FirewallRuleFingerprint("RoutingStudio.TUN." + Guid.NewGuid().ToString("N"),
            @"C:\fixture\RoutingBridge.exe", "2001:db8::1", "2001:db8::3", "23456", 6, 1, 1, int.MaxValue, true);
        var canonical = expected with
        {
            ApplicationName = @"c:\FIXTURE\RoutingBridge.exe",
            LocalAddresses = "2001:0DB8:0:0:0:0:0:1/128",
            RemoteAddresses = "2001:DB8::3/FFFF:FFFF:FFFF:FFFF:FFFF:FFFF:FFFF:FFFF",
            Profiles = 7
        };
        Check(MatchesFirewallRule(expected, canonical, "*", false) &&
            MatchesFirewallRule(expected, canonical with { RemoteAddresses = "2001:db8::3-2001:0db8::3" }, null, false),
            "equivalent single-host IPv6 forms keep the firewall rule owned");

        var expected4 = expected with { LocalAddresses = "192.0.2.1", RemoteAddresses = "192.0.2.3" };
        Check(MatchesFirewallRule(expected4, expected4 with
            { LocalAddresses = "192.0.2.1/255.255.255.255", RemoteAddresses = "192.0.2.3/32" }, "", false),
            "equivalent single-host IPv4 forms keep the firewall rule owned");

        foreach (string changed in new[] { "*", "LocalSubnet", "2001:db8::3/127", "2001:db8::3-2001:db8::4",
            "2001:db8::3,2001:db8::4", "2001:db8::3,2001:db8::3", "2001:db8::3%2",
            "2001:db8::3/ffff:ffff:ffff:ffff:ffff:ffff:ffff:fffe" })
            Check(GetFirewallRuleDifferences(expected, canonical with { RemoteAddresses = changed }, "*", false) ==
                FirewallRuleField.RemoteAddresses, "changed firewall address is excluded from ownership");

        Check(GetFirewallRuleDifferences(expected, canonical with { Enabled = false }, "*", false) ==
            FirewallRuleField.Enabled, "an intentionally disabled fixture remains modified");
        Check(GetFirewallRuleDifferences(expected, canonical with { Name = "RoutingStudio.TUN.unregistered" }, "*", false) ==
            FirewallRuleField.Name, "an unregistered rule with the same prefix is not owned");
        Check(GetFirewallRuleDifferences(expected, canonical with { LocalPorts = "23456-23457" }, "443", true) ==
            (FirewallRuleField.LocalPorts | FirewallRuleField.RemotePorts | FirewallRuleField.EdgeTraversal),
            "other modified firewall fields remain excluded");
    }

    static Journal ConvertJournal(Journal data)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(data);
        try { return DecodeJournal(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    static void RejectJournal(Journal data)
    {
        try { ConvertJournal(data); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("invalid journal was accepted");
    }

    static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("Unexpected result: " + label);
    }
}
