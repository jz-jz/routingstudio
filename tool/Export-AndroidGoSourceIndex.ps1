param(
    [Parameter(Mandatory)][string] $CoreInventoryPath,
    [Parameter(Mandatory)][string] $OutputPath,
    [Parameter(Mandatory)][string] $Go,
    [switch] $Offline
)

$ErrorActionPreference = 'Stop'
$core = & (Join-Path $PSScriptRoot 'Get-AndroidCoreBuildSpec.ps1')
$inventory = Get-Content -LiteralPath $CoreInventoryPath -Raw -Encoding UTF8 | ConvertFrom-Json
$goPath = (Resolve-Path -LiteralPath $Go).Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
if (Test-Path -LiteralPath $output) { throw 'OutputPath must be new.' }

$arm64 = @($inventory.builds | Where-Object abi -CEQ 'arm64-v8a')
$x64 = @($inventory.builds | Where-Object abi -CEQ 'x86_64')
if ($inventory.builds.Count -ne 2 -or $arm64.Count -ne 1 -or $x64.Count -ne 1 -or
    $inventory.releaseVersion -cnotmatch '^\d+\.\d+\.\d+$' -or
    $inventory.localModule -cne $core.Module -or $inventory.localModuleVersion -cne $core.Version -or
    $arm64[0].goBuild.moduleChecksum -cne $core.Checksum -or $x64[0].goBuild.moduleChecksum -cne $core.Checksum) {
    throw 'Expected an APK core inventory for both architectures and the current source files.'
}
foreach ($build in $inventory.builds) {
    if ($build.apk -cne "RoutingStudio-$($inventory.releaseVersion)-Android-$($build.abi).apk" -or
        $build.apkSha256 -cnotmatch '^[a-fA-F0-9]{64}$') {
        throw 'Expected a verified split APK filename and SHA-256 for each architecture.'
    }
}
$dependencies = $arm64[0].goBuild.dependencies
if (!$dependencies.Count -or
    ($dependencies | ConvertTo-Json -Compress) -cne ($x64[0].goBuild.dependencies | ConvertTo-Json -Compress)) {
    throw 'The APK architectures do not contain the same Go dependencies.'
}

$sums = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
foreach ($record in Get-Content -LiteralPath (Join-Path $core.Source 'go.sum') -Encoding UTF8) {
    $name, $version, $sum = $record.Split(' ')
    $sums.Add("$name@$version", $sum)
}
$sourceInputs = [Collections.Generic.SortedDictionary[string,object]]::new([StringComparer]::Ordinal)
$easyTier = $core.EasyTier
$easyTierFound = $false
foreach ($dependency in $dependencies) {
    $module = $dependency.sourceModule
    $version = $dependency.sourceVersion
    $checksum = $dependency.goChecksum
    if ($module -ceq $easyTier.module) {
        if ($easyTierFound -or $version -cne $easyTier.version -or $checksum -cne $easyTier.checksum) {
            throw 'The EasyTier module differs from the rebuild lock.'
        }
        $easyTierFound = $true
        $version = $easyTier.sourceVersion
        $checksum = $easyTier.sourceChecksum
    }
    $selector = "$module@$version"
    if ($sums[$selector] -cne $checksum -or !$sums.ContainsKey("$selector/go.mod")) {
        throw 'A requested upstream source is not pinned by go.sum.'
    }
    $sourceInputs.Add($selector, @{
        Module = $module; Version = $version; Sum = $checksum; GoModSum = $sums["$selector/go.mod"]
    })
}
if (!$easyTierFound) { throw 'The APK core inventory does not include EasyTier.' }

$repo = Split-Path -Parent $PSScriptRoot
$scratch = [IO.Directory]::CreateDirectory((Join-Path $repo "build/android-source-index/$([Guid]::NewGuid().ToString('N'))")).FullName
foreach ($name in 'go.mod', 'go.sum') { Copy-Item -LiteralPath (Join-Path $core.Source $name) -Destination $scratch }
$saved = @{}
foreach ($name in 'GOWORK', 'GOPROXY', 'GONOPROXY', 'GOSUMDB', 'GOTOOLCHAIN') {
    $saved[$name] = [Environment]::GetEnvironmentVariable($name)
}
Push-Location $scratch
try {
    $env:GOWORK = 'off'
    if ($Offline) {
        $env:GOPROXY = 'off'
        $env:GONOPROXY = 'none'
        $env:GOSUMDB = 'off'
        $env:GOTOOLCHAIN = 'local'
    }
    $selectors = [string[]]@($sourceInputs.Keys)
    $raw = & $goPath mod download -json @selectors
    if ($LASTEXITCODE) { throw 'Could not resolve all pinned Go module sources.' }
    $json = '[' + (($raw -join "`n") -creplace '(?m)^\}\n\{', "},`n{") + ']'
    $downloaded = ConvertFrom-Json -InputObject $json -NoEnumerate
    & $goPath mod verify
    if ($LASTEXITCODE) { throw 'Cached Go source verification failed.' }
} finally {
    Pop-Location
    foreach ($entry in $saved.GetEnumerator()) {
        if ($null -eq $entry.Value) {
            Remove-Item -LiteralPath "Env:$($entry.Key)" -ErrorAction SilentlyContinue
        } else {
            [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
        }
    }
}

if ($downloaded.Count -ne $sourceInputs.Count) { throw 'Go did not resolve every indexed source.' }
$modules = @(foreach ($archive in $downloaded) {
    $selector = "$($archive.Path)@$($archive.Version)"
    $expected = $sourceInputs[$selector]
    if (!$expected -or $archive.Sum -cne $expected.Sum -or $archive.GoModSum -cne $expected.GoModSum) {
        throw 'Resolved source differs from go.sum.'
    }
    $proxyPath = [regex]::Replace($expected.Module, '[A-Z]', { param($letter) '!' + $letter.Value.ToLowerInvariant() })
    $proxyVersion = [regex]::Replace($expected.Version, '[A-Z]', { param($letter) '!' + $letter.Value.ToLowerInvariant() })
    [ordered]@{
        module = $expected.Module
        version = $expected.Version
        goChecksum = $expected.Sum
        goModChecksum = $expected.GoModSum
        sourceProxyUrl = "https://proxy.golang.org/$proxyPath/@v/$proxyVersion.zip"
    }
    [void]$sourceInputs.Remove($selector)
})
if ($sourceInputs.Count) { throw 'One or more pinned Go sources were not indexed.' }

$report = [ordered]@{
    scope = 'Go module sources only; not a complete corresponding-source offering or APK SBOM'
    releaseVersion = $inventory.releaseVersion
    apks = @($inventory.builds | Select-Object abi, apk, apkSha256)
    localModule = $core.Module
    localModuleVersion = $core.Version
    localModuleChecksum = $core.Checksum
    localSourceFiles = $core.Files
    easyTier = [ordered]@{
        repository = 'https://github.com/EasyTier/EasyTier'
        sourceCommit = $easyTier.sourceCommit
        rebuildScript = 'tool/Rebuild-AndroidEasyTier.ps1'
        rustInputs = $easyTier.rustInputs
        linkedModuleVersion = $easyTier.version
        linkedModuleChecksum = $easyTier.checksum
        wasmSha256 = $easyTier.wasmSha256
    }
    modules = $modules
}
$stream = [IO.File]::Open($output, 'CreateNew', 'Write', 'None')
try {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($report | ConvertTo-Json -Depth 8) + "`n")
    $stream.Write($bytes, 0, $bytes.Length)
} finally { $stream.Dispose() }
Write-Output $output
