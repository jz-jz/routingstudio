#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('NativeCore', 'WindowsCapture')][string] $Suite,
    [Parameter(Mandatory)][string] $EntrySource,
    [string[]] $TestSources = @(),
    [string[]] $EntryArguments = @(),
    [switch] $CompileOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repo = (Get-Item -LiteralPath (Split-Path -Parent $PSScriptRoot)).FullName
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$versions = @(& $dotnet --list-sdks | ForEach-Object {
    if ($_ -match '^(10\.0\.\d+) \[') { [version]$Matches[1] }
} | Sort-Object -Descending)
if ($LASTEXITCODE -ne 0 -or $versions.Count -eq 0) { throw '需要已安装的稳定版 .NET 10 SDK。' }

$build = Join-Path $repo 'build'
$temporary = Join-Path $build '.tmp'
foreach ($folder in @($build, $temporary)) {
    $item = Get-Item -LiteralPath $folder -Force -ErrorAction SilentlyContinue
    if ($null -eq $item) { $item = New-Item -Path $folder -ItemType Directory }
    if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Native 测试暂存路径不能经过重解析点。'
    }
}

$stage = Join-Path $temporary ($Suite + '-' + [Guid]::NewGuid().ToString('N'))
$utf8 = [Text.UTF8Encoding]::new($false)
$null = New-Item -Path $stage -ItemType Directory

function Invoke-TestDotnet([string[]] $Arguments) {
    $process = [Diagnostics.ProcessStartInfo]::new($dotnet)
    $process.WorkingDirectory = $stage
    $process.UseShellExecute = $false
    $process.Environment['DOTNET_CLI_HOME'] = Join-Path $stage 'cli'
    $process.Environment['DOTNET_NOLOGO'] = '1'
    $process.Environment['DOTNET_ADD_GLOBAL_TOOLS_TO_PATH'] = 'false'
    $process.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    $process.Environment['DOTNET_GENERATE_ASPNET_CERTIFICATE'] = 'false'
    $process.Environment['DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE'] = '1'
    $process.Environment['NUGET_PACKAGES'] = Join-Path $stage 'packages'
    $process.Environment['NUGET_HTTP_CACHE_PATH'] = Join-Path $stage 'nuget-http'
    $process.Environment['MSBUILDDISABLENODEREUSE'] = '1'
    $testTemp = [IO.Directory]::CreateDirectory((Join-Path $stage 'tmp')).FullName
    $process.Environment['TEMP'] = $process.Environment['TMP'] = $testTemp
    foreach ($argument in $Arguments) { $process.ArgumentList.Add($argument) }
    $child = [Diagnostics.Process]::Start($process)
    try {
        $child.WaitForExit()
        if ($child.ExitCode -ne 0) { throw "$Suite $($Arguments[0]) 失败，退出码 $($child.ExitCode)。" }
    } finally {
        $child.Dispose()
    }
}

try {
    $bridge = Join-Path $repo 'bridge'
    $sources = @(
        Get-ChildItem -LiteralPath $bridge -File -Filter '*.cs' |
            Where-Object Name -ne 'Program.cs' | ForEach-Object FullName
        Get-ChildItem -LiteralPath (Join-Path $bridge 'Engine') -File -Filter '*.cs' -Recurse |
            ForEach-Object FullName
        foreach ($file in $TestSources) {
            (Get-Item -LiteralPath (Join-Path $repo ('tool/test/' + $file)) -ErrorAction Stop).FullName
        }
    )
    $items = ($sources | ForEach-Object {
        '    <Compile Include="' + [Security.SecurityElement]::Escape($_) + '" />'
    }) -join [Environment]::NewLine
    $project = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <StartupObject>RoutingStudio.NativeTestEntry</StartupObject>
    <UseAppHost>true</UseAppHost>
    <ImplicitUsings>enable</ImplicitUsings>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <UseSharedCompilation>false</UseSharedCompilation>
    <DefineConstants>ROUTING_BRIDGE</DefineConstants>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Entry.cs" />
$items
  </ItemGroup>
</Project>
"@
    [IO.File]::WriteAllText((Join-Path $stage 'Tests.csproj'), $project, $utf8)
    [IO.File]::WriteAllText((Join-Path $stage 'Entry.cs'), $EntrySource, $utf8)
    [IO.File]::WriteAllText((Join-Path $stage 'global.json'),
        ('{"sdk":{"version":"' + $versions[0] + '","rollForward":"disable"}}'), $utf8)
    [IO.File]::WriteAllText((Join-Path $stage 'NuGet.Config'),
        '<configuration><packageSources><clear /></packageSources></configuration>', $utf8)

    Invoke-TestDotnet @('restore', 'Tests.csproj', '--configfile', 'NuGet.Config')
    if ($CompileOnly) {
        Invoke-TestDotnet @('build', 'Tests.csproj', '--configuration', 'Release', '--no-restore')
        Write-Host "$Suite 仅编译；没有执行测试。"
    } else {
        Invoke-TestDotnet (@('run', '--project', 'Tests.csproj', '--configuration', 'Release',
            '--no-restore', '--no-launch-profile', '--') + $EntryArguments)
    }
} finally {
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $stage
}
