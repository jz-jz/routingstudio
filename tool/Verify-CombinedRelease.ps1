param(
    [Parameter(Mandatory)][string] $Directory,
    [Parameter(Mandatory)][ValidatePattern('^v\d+\.\d+\.\d+$')][string] $Tag,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $WindowsSha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $Arm64Sha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $X64Sha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $AndroidSignerSha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $NoticesSha256,
    [Parameter(Mandatory)][string] $BuildTools,
    [Parameter(Mandatory)][string] $ReadElf,
    [Parameter(Mandatory)][string] $Go
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$plan = & (Join-Path $PSScriptRoot 'Get-ReleasePlan.ps1') -Platform Combined
if ($Tag -cne $plan.Tag) {
    throw 'The draft tag must match the version in the current Android and Windows checkout.'
}
$download = (Resolve-Path -LiteralPath $Directory).Path
$children = @(Get-ChildItem -LiteralPath $download -Force)
if ($children.Count -ne $plan.Assets.Count -or @($children | Where-Object {
    $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $_.Length -le 0 -or $_.Name -cnotin $plan.Assets
}).Count) {
    throw 'Expected exactly the Windows installer, the two Android APKs, and their SHA-256 files.'
}

$expectedHashes = @{
    $plan.WindowsInstaller = $WindowsSha256
    "RoutingStudio-$($plan.Version)-Android-arm64-v8a.apk" = $Arm64Sha256
    "RoutingStudio-$($plan.Version)-Android-x86_64.apk" = $X64Sha256
}
$staging = [IO.Directory]::CreateDirectory(
    (Join-Path $repo "build/.tmp/combined-release-$([Guid]::NewGuid().ToString('N'))")
).FullName
try {
    $windows = [IO.Directory]::CreateDirectory((Join-Path $staging 'windows')).FullName
    $android = [IO.Directory]::CreateDirectory((Join-Path $staging 'android')).FullName
    foreach ($name in $plan.Assets) {
        $platform = if ($name -cin $plan.WindowsAssets) { $windows } else { $android }
        $copy = Join-Path $platform $name
        [IO.File]::Copy((Join-Path $download $name), $copy, $false)
        if ($expectedHashes.ContainsKey($name) -and (Get-FileHash -LiteralPath $copy).Hash -ine $expectedHashes[$name]) {
            throw "Draft asset differs from the reviewed local artifact: $name"
        }
    }

    & (Join-Path $PSScriptRoot 'Verify-WindowsRelease.ps1') -Directory $windows -InstallerName $plan.WindowsInstaller
    & (Join-Path $PSScriptRoot 'Verify-AndroidRelease.ps1') -Directory $android -VersionName $plan.Version `
        -VersionCode $plan.Build -SignerSha256 $AndroidSignerSha256 -NoticesSha256 $NoticesSha256 `
        -BuildTools $BuildTools -ReadElf $ReadElf -Go $Go -RejectTestSigner -RequirePublicationNotices
    Write-Output "Verified the six reviewed draft assets for $Tag. No release was published."
} finally {
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $staging
}
