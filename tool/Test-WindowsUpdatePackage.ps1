#Requires -Version 7.0
param([Parameter(Mandatory)][string] $Installer)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$package = (Get-Item -LiteralPath $Installer -ErrorAction Stop).FullName
$plan = & (Join-Path $PSScriptRoot 'Get-ReleasePlan.ps1') -Platform Windows
if ([IO.Path]::GetFileName($package) -cne $plan.WindowsInstaller) { throw '更新包必须与当前源码版本一致。' }
$stage = Join-Path $repo ('build/.tmp/update-package-' + [Guid]::NewGuid().ToString('N'))
$entry = @'
namespace RoutingStudio;
internal static class NativeTestEntry
{
    internal static int Main(string[] args)
    {
        DesktopUpdateTest.VerifyReleasePackage(args[0], args[1], args[2]);
        Console.WriteLine("PASS 实际 MSI/CAB 更新接收、逐文件校验、工作区和未知文件保留、旧运行文件移除");
        return 0;
    }
}
'@
try {
    $payload = [IO.Directory]::CreateDirectory((Join-Path $stage 'payload')).FullName
    & (Join-Path $PSScriptRoot 'Invoke-NativeTestProject.ps1') -Suite NativeCore `
        -TestSources DesktopUpdateTest.cs -EntrySource $entry -EntryArguments @($package, $payload, $plan.Version)
} finally {
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $stage
}
