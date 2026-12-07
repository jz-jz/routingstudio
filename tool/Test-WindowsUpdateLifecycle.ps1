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
    $baseline = Join-Path $stage 'RoutingStudio-3.6.0-Windows-x64.msi'
    Invoke-WebRequest -Uri 'https://github.com/jz-jz/routingstudio/releases/download/v3.6.0/RoutingStudio-3.6.0-Windows-x64.msi' `
        -OutFile $baseline -TimeoutSec 90
    if ((Get-FileHash -LiteralPath $baseline -Algorithm SHA256).Hash -ine
        '96e4f95267667542be6d6be518d4a1904a1d4480951ce110582de1412a294fe7') {
        throw '固定旧版安装包散列不符。'
    }
    & (Join-Path $PSScriptRoot 'Invoke-NativeTestProject.ps1') -Suite NativeCore `
        -TestSources DesktopUpdateLifecycleTest.cs -EntrySource $entry -EntryArguments @($package, $baseline, $stage)
} finally {
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $stage
}
