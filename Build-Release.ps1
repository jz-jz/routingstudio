param(
    [string] $FlutterBundle = "$PSScriptRoot\build\windows\x64\runner\Release",
    [string] $OutputDirectory = "$PSScriptRoot\dist",
    [string] $Dotnet = 'dotnet',
    [string] $StagingDirectory = [IO.Path]::GetTempPath(),
    [string] $Feed
)

$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = [Console]::OutputEncoding = $OutputEncoding = [Text.UTF8Encoding]::new($false)
$env:DOTNET_ROLL_FORWARD = 'Major'
$root = (Get-Item -LiteralPath $PSScriptRoot).FullName
$project = Join-Path $root 'bridge\RoutingBridge.csproj'
$bundle = (Resolve-Path -LiteralPath $FlutterBundle).Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
$versionLine = Get-Content -LiteralPath (Join-Path $root 'pubspec.yaml') -Encoding UTF8 |
    Select-String -Pattern '^version: (\d+\.\d+\.\d+)(\+\d+)?$'
if ($versionLine.Count -ne 1) { throw 'pubspec.yaml must declare one release version.' }
$version = $versionLine.Matches[0].Groups[1].Value
$buildVersion = $version + $versionLine.Matches[0].Groups[2].Value
$appPath = [IO.Path]::Combine($bundle, 'RoutingStudio.exe')
if (![IO.File]::Exists($appPath) -or
    [Diagnostics.FileVersionInfo]::GetVersionInfo($appPath).ProductVersion -cne $buildVersion) {
    throw 'The Windows Flutter bundle does not match the requested release version.'
}

$stage = Join-Path (Resolve-Path -LiteralPath $StagingDirectory).Path ('rs-' + [guid]::NewGuid().ToString('N'))
$runtime = Join-Path $stage 'bundle'
$bridge = Join-Path $stage 'bridge-publish'
$name = "RoutingStudio-$version-Windows-x64.msi"
$target = Join-Path $output $name
if ((Test-Path -LiteralPath $target) -or (Test-Path -LiteralPath "$target.sha256")) {
    throw 'The release already exists; choose an empty output folder.'
}
$extraSource = if ($Feed) { @('--source', $Feed) } else { @() }
New-Item -ItemType Directory -Force $runtime, "$runtime\bridge", "$runtime\licenses", $output | Out-Null
Push-Location -LiteralPath $root
try {
    & $Dotnet tool restore
    if ($LASTEXITCODE) { throw 'WiX tool restore failed.' }
    & $Dotnet restore $project -r win-x64 --locked-mode -p:SelfContained=true @extraSource
    if ($LASTEXITCODE) { throw '.NET locked dependencies failed to restore.' }
    & $Dotnet publish $project --no-restore -c Release -r win-x64 --self-contained `
        -p:UseSharedCompilation=false -o $bridge
    if ($LASTEXITCODE) { throw 'Bridge build failed.' }

    foreach ($file in 'RoutingStudio.exe', 'flutter_windows.dll', 'file_selector_windows_plugin.dll') {
        Copy-Item -LiteralPath (Join-Path $bundle $file) -Destination $runtime
    }
    Copy-Item -LiteralPath (Join-Path $bundle 'data') -Destination $runtime -Recurse
    Get-ChildItem -LiteralPath $bridge -File | Where-Object Extension -In '.dll', '.exe', '.json' |
        Copy-Item -Destination "$runtime\bridge"
    Copy-Item -LiteralPath '.\README.md', '.\CONTRIBUTING.md', '.\LICENSE' -Destination $runtime
    $images = New-Item -ItemType Directory -Path "$runtime\docs\images"
    foreach ($image in 'windows-rules.png', 'windows-configuration.png', 'windows-proxy-addresses.png') {
        Copy-Item -LiteralPath (Join-Path '.\docs\images' $image) -Destination $images.FullName
    }
    Copy-Item -LiteralPath '.\licenses\YamlDotNet-LICENSE.txt' -Destination "$runtime\licenses"
    $assets = Get-Content -LiteralPath '.\bridge\obj\project.assets.json' -Raw -Encoding UTF8 | ConvertFrom-Json
    $pack = $assets.project.frameworks.'net10.0'.downloadDependencies |
        Where-Object name -EQ 'Microsoft.NETCore.App.Runtime.win-x64'
    $runtimeVersion = $pack.version.TrimStart('[').Split(',')[0]
    $packPath = Join-Path $assets.project.restore.packagesPath "microsoft.netcore.app.runtime.win-x64\$runtimeVersion"
    foreach ($notice in 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT') {
        Copy-Item -LiteralPath (Join-Path $packPath $notice) -Destination "$runtime\licenses\.NET-$notice"
    }
    if (!(Test-Path -LiteralPath "$runtime\data\app.so") -or
        !(Test-Path -LiteralPath "$runtime\bridge\RoutingBridge.exe") -or
        (Get-ChildItem -LiteralPath $runtime -Recurse -File | Where-Object {
            $_.Name -match 'workspace\.json|^preview-|^mihomo\.exe$' -or
            $_.Extension -in '.yaml', '.yml', '.pdb'
        })) {
        throw 'The runtime bundle is missing required files or contains local data.'
    }

    $stagedInstaller = Join-Path $stage $name
    & $Dotnet tool run wix build 'installer\RoutingStudio.wxs' -arch x64 `
        -d "Version=$version" -d "Bundle=$runtime" -pdbtype none `
        -intermediatefolder "$stage\obj" -o $stagedInstaller
    if ($LASTEXITCODE) { throw 'MSI build failed.' }
    Copy-Item -LiteralPath $stagedInstaller -Destination $target
    $hash = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$target.sha256", "$hash  $name`n", [Text.UTF8Encoding]::new($false))
    Get-Item -LiteralPath $target, "$target.sha256"
} finally {
    Pop-Location
}
