#Requires -Version 7.0
param(
    [string] $FlutterBundle = "$PSScriptRoot\build\windows\x64\runner\Release",
    [string] $OutputDirectory = "$PSScriptRoot\build\release\windows",
    [string] $Dotnet = 'dotnet',
    [string] $StagingDirectory = "$PSScriptRoot\build\.tmp",
    [string] $Feed
)

$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = [Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new($false)
$root = (Get-Item -LiteralPath $PSScriptRoot).FullName
$project = Join-Path $root 'bridge/RoutingBridge.csproj'
$bundle = (Resolve-Path -LiteralPath $FlutterBundle).Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$plan = & (Join-Path $root 'tool/Get-ReleasePlan.ps1') -Platform Windows
$name = $plan.WindowsInstaller
$target = Join-Path $output $name
if ((Test-Path -LiteralPath $target) -or (Test-Path -LiteralPath "$target.sha256")) {
    throw 'The release already exists; choose an empty output folder.'
}

$stagingRoot = [IO.Path]::TrimEndingDirectorySeparator(
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($StagingDirectory)
)
if (!$stagingRoot.StartsWith((Join-Path $root 'build') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw '打包暂存目录必须位于当前项目的 build 下。'
}
for ($parent = $stagingRoot; $parent -ine $root; $parent = [IO.Path]::GetDirectoryName($parent)) {
    $item = Get-Item -LiteralPath $parent -Force -ErrorAction SilentlyContinue
    if ($item -and (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
        throw '打包暂存路径不能经过文件或目录链接。'
    }
}
$stage = Join-Path $stagingRoot ([guid]::NewGuid().ToString('N'))
$runtime = Join-Path $stage 'runtime'
$bridge = Join-Path $stage 'bridge-publish'
$bridgeObj = Join-Path $stage 'bridge-obj'
$bridgeBin = Join-Path $stage 'bridge-bin'
$dotnetPaths = @("-p:BaseIntermediateOutputPath=$bridgeObj/", "-p:BaseOutputPath=$bridgeBin/")
$extraSource = if ($Feed) { @('--source', $Feed) } else { @() }
$previousRollForward = $env:DOTNET_ROLL_FORWARD
Push-Location -LiteralPath $root
try {
    $env:DOTNET_ROLL_FORWARD = 'Major'
    $packageDirectory = [IO.Directory]::CreateDirectory((Join-Path $stage 'release')).FullName
    & $Dotnet tool restore
    if ($LASTEXITCODE) { throw 'WiX tool restore failed.' }
    & $Dotnet restore $project -r win-x64 --locked-mode -p:Configuration=Release -p:SelfContained=true -p:PublishReadyToRun=true @dotnetPaths @extraSource
    if ($LASTEXITCODE) { throw '.NET locked dependencies failed to restore.' }
    & $Dotnet publish $project --no-restore -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true -p:UseSharedCompilation=false -o $bridge @dotnetPaths
    if ($LASTEXITCODE) { throw 'Bridge build failed.' }

    $export = @{
        FlutterBundle = $bundle
        BridgePublish = $bridge
        RestoreAssets = Join-Path $bridgeObj 'project.assets.json'
        OutputDirectory = $runtime
        InstallerPayload = $true
    }
    $payload = & (Join-Path $root 'tool/Export-WindowsPortable.ps1') @export

    $stagedInstaller = Join-Path $packageDirectory $name
    $wixArguments = @(
        'build', 'installer/RoutingStudio.wxs', '-arch', 'x64',
        '-d', "Version=$($plan.Version)", '-d', "Bundle=$runtime", '-pdbtype', 'none',
        '-intermediatefolder', (Join-Path $stage 'wix-obj'), '-o', $stagedInstaller
    )
    & $Dotnet tool run wix @wixArguments
    if ($LASTEXITCODE) { throw 'MSI build failed.' }
    $hash = (Get-FileHash -LiteralPath $stagedInstaller -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$stagedInstaller.sha256", "$hash  $name" + [char]10, [Text.UTF8Encoding]::new($false))
    & (Join-Path $root 'tool/Verify-WindowsRelease.ps1') -Directory $packageDirectory -InstallerName $name -ExpectedRuntimePaths $payload.RuntimePaths

    $null = [IO.Directory]::CreateDirectory($output)
    [IO.File]::Copy($stagedInstaller, $target, $false)
    [IO.File]::Copy("$stagedInstaller.sha256", "$target.sha256", $false)
    Get-Item -LiteralPath $target, "$target.sha256"
} finally {
    Pop-Location
    $env:DOTNET_ROLL_FORWARD = $previousRollForward
    & (Join-Path $root 'tool/Recycle-BuildStage.ps1') -Path $stage
}
