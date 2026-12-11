#Requires -Version 7.0
param([Parameter(Mandatory)][string] $Installer)

$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsWindows() -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted') {
    throw '实际更新、安装与回滚仅在隔离 GitHub 托管 Windows runner 验收。'
}
$repo = Split-Path -Parent $PSScriptRoot
$stage = Join-Path $repo ('build/.tmp/update-lifecycle-' + [Guid]::NewGuid().ToString('N'))
$package = (Get-Item -LiteralPath $Installer -ErrorAction Stop).FullName
$entry = @'
namespace RoutingStudio;
internal static class NativeTestEntry
{
    internal static Task<int> Main(string[] args) => DesktopUpdateLifecycleTest.Run(args);
}
'@
try {
    $null = [IO.Directory]::CreateDirectory($stage)
    $baselineHashes = [ordered]@{
        '3.6.0' = '96e4f95267667542be6d6be518d4a1904a1d4480951ce110582de1412a294fe7'
        '3.8.1' = '34d390cee94b3df18271bc367c3508c2280d45c8a4135d0d6cd9f02a0e9d37c2'
    }
    $baselines = foreach ($baselineEntry in $baselineHashes.GetEnumerator()) {
        $version = $baselineEntry.Key
        $name = "RoutingStudio-$version-Windows-x64.msi"
        $baseline = Join-Path $stage $name
        Invoke-WebRequest -Uri "https://github.com/jz-jz/routingstudio/releases/download/v$version/$name" `
            -OutFile $baseline -TimeoutSec 90
        if ((Get-FileHash -LiteralPath $baseline -Algorithm SHA256).Hash -ine $baselineEntry.Value) {
            throw "固定旧版 $version 的安装包散列不符。"
        }
        $baseline
    }
    $arguments = @($package, $stage) + $baselines
    & (Join-Path $PSScriptRoot 'Invoke-NativeTestProject.ps1') -Suite NativeCore `
        -TestSources DesktopUpdateLifecycleTest.cs -EntrySource $entry -EntryArguments $arguments
} finally {
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $stage
}
