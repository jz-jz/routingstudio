#Requires -Version 7.0

[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = [Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new($false)

if (!$IsWindows -or [Environment]::OSVersion.Version -lt [version]'10.0.19041') {
    throw 'Native Core 回环测试需要 Windows 10 2004 或更高版本。'
}
if (!(Test-Path -LiteralPath (Join-Path ([Environment]::SystemDirectory) 'curl.exe') -PathType Leaf)) {
    throw 'Native Core 回环测试需要 Windows 自带的 curl.exe。'
}

$testSources = @(
    'ClashYamlTest.cs'
    'DesktopUpdateTest.cs'
    'DesktopHotUpdateTest.cs'
    'NativeIpPacketTest.cs'
    'NativeNatTableTest.cs'
    'NativeProcessTreeTest.cs'
    'NativeTunCaptureTest.cs'
    'NativeDivertLifecycleTest.cs'
    'NativeEgressTest.cs'
    'NativeProxyListenerTest.cs'
    'NativeRoutingPlanTest.cs'
    'NativeProviderTest.cs'
    'SystemProxyLeaseTest.cs'
    'UniVpnProtocolChecks.cs'
    'DesktopLifecycleTest.cs'
    'UniVpnCoordinatorTest.cs'
    'UniVpnPacketOutletTest.cs'
    'DesktopRulePreferencesTest.cs'
    'ConnectionTraceStoreTest.cs'
    'LocalTrafficPolicyTest.cs'
    'HotCoreTest.cs'
    'WindowsCredentialStoreTest.cs'
    'RuntimePipeLineReaderTest.cs'
    'RuntimePipeLifecycleTest.cs'
)

$entrySource = @'
using System.Reflection;

namespace RoutingStudio;

internal static class NativeTestEntry
{
    private const BindingFlags StaticMethods = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    internal static async Task<int> Main(string[] args)
    {
        if (args is [NativeProcessTreeTest.ChildArgument])
            return NativeProcessTreeTest.RunChild();
        if (args is ["--runtime-exit-child"])
            return RuntimePipeLifecycleTest.RunChild();
        if (args is ["--hot-ui-child", var mode])
            return DesktopUpdate.RunHotUiChild(mode);

        (string Suite, Type Type, string Method)[] suites =
        [
            (nameof(ClashYamlTest), typeof(ClashYamlTest), nameof(ClashYamlTest.Run)),
            (nameof(DesktopUpdateTest), typeof(DesktopUpdateTest), nameof(DesktopUpdateTest.Run)),
            ("DesktopHotUpdateTest", typeof(DesktopUpdate), nameof(DesktopUpdate.AssertHotUiLifecycleAsync)),
            (nameof(NativeIpPacketTest), typeof(NativeIpPacketTest), nameof(NativeIpPacketTest.Run)),
            (nameof(NativeNatTableTest), typeof(NativeNatTableTest), nameof(NativeNatTableTest.Run)),
            (nameof(NativeProcessTreeTest), typeof(NativeProcessTreeTest), nameof(NativeProcessTreeTest.Run)),
            ("NativeTunCaptureTest", typeof(NativeTunCapture), nameof(NativeTunCapture.AssertCaptureInterfaceWriteContract)),
            ("NativeDivertLifecycleTest", typeof(NativeDivertDevice), nameof(NativeDivertDevice.AssertRecoveryLifecycleAsync)),
            ("NativeEgressTest", typeof(NativeEgress), "Main"),
            (nameof(NativeProxyListenerTest), typeof(NativeProxyListenerTest), "Main"),
            (nameof(NativeRoutingPlanTest), typeof(NativeRoutingPlanTest), "Main"),
            (nameof(NativeProviderTest), typeof(NativeProviderTest), nameof(NativeProviderTest.RunAsync)),
            ("SystemProxyLeaseTest", typeof(SystemProxyLease), "Main"),
            (nameof(UniVpnProtocolChecks), typeof(UniVpnProtocolChecks), nameof(UniVpnProtocolChecks.RunAsync)),
            (nameof(DesktopLifecycleTest), typeof(DesktopLifecycleTest), nameof(DesktopLifecycleTest.RunAsync)),
            (nameof(UniVpnCoordinatorTest), typeof(UniVpnCoordinatorTest), nameof(UniVpnCoordinatorTest.RunAsync)),
            (nameof(UniVpnPacketOutletTest), typeof(UniVpnPacketOutletTest), nameof(UniVpnPacketOutletTest.Run)),
            (nameof(DesktopRulePreferencesTest), typeof(DesktopRulePreferencesTest), nameof(DesktopRulePreferencesTest.RunAsync)),
            (nameof(ConnectionTraceStoreTest), typeof(ConnectionTraceStoreTest), nameof(ConnectionTraceStoreTest.Run)),
            (nameof(LocalTrafficPolicyTest), typeof(LocalTrafficPolicyTest), nameof(LocalTrafficPolicyTest.Run)),
            (nameof(HotCoreTest), typeof(HotCoreTest), nameof(HotCoreTest.RunAsync)),
            (nameof(WindowsCredentialStoreTest), typeof(WindowsCredentialStoreTest), nameof(WindowsCredentialStoreTest.Run)),
            (nameof(RuntimePipeLineReaderTest), typeof(RuntimePipeLineReaderTest), nameof(RuntimePipeLineReaderTest.RunAsync)),
            (nameof(RuntimePipeLifecycleTest), typeof(RuntimePipeLifecycleTest), nameof(RuntimePipeLifecycleTest.RunAsync))
        ];
        int failures = 0;
        foreach (var suite in suites)
        {
            Console.WriteLine($"RUN  {suite.Suite}");
            try
            {
                var entry = suite.Type.GetMethod(suite.Method, StaticMethods)
                    ?? throw new MissingMethodException(suite.Type.FullName, suite.Method);
                var parameters = entry.GetParameters();
                object[] arguments = parameters.Length switch
                {
                    0 => null,
                    1 when parameters[0].ParameterType == typeof(string[]) => [Array.Empty<string>()],
                    _ => throw new InvalidOperationException("不支持的测试入口参数。")
                };
                var result = entry.Invoke(null, arguments);
                if (result is Task task) await task;
                string count = result is int assertions ? $" ({assertions} assertions)" : "";
                Console.WriteLine($"PASS {suite.Suite}{count}");
            }
            catch (Exception error)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {suite.Suite}: {error.GetBaseException()}");
            }
        }
        if (failures == 0)
            Console.WriteLine($"PASS Native Core ({suites.Length} suites, .NET {Environment.Version})");
        return failures == 0 ? 0 : 1;
    }

}
'@

& (Join-Path $PSScriptRoot 'Invoke-NativeTestProject.ps1') -Suite NativeCore -TestSources $testSources -EntrySource $entrySource
