param(
    [Parameter(Mandatory)][string] $Gradle,
    [Parameter(Mandatory)][string] $NoticesFile,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $NoticesSha256,
    [string] $CoreArchive,
    [string] $GradleInitScript,
    [switch] $Offline
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$gradleCommand = (Get-Command $Gradle -CommandType Application).Source

$notices = Get-Item -LiteralPath $NoticesFile -Force
if ($notices.PSIsContainer -or ($notices.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $notices.Length -le 0 -or $notices.Length -gt 4194304) {
    throw 'Expected a regular, nonempty Android notices file up to 4 MiB.'
}
$noticeBytes = [IO.File]::ReadAllBytes($notices.FullName)
if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($noticeBytes)) -ine $NoticesSha256) {
    throw 'Android notices do not match the reviewed SHA-256.'
}
$noticeAssets = Join-Path $repo "build/android-notice-assets/$([Guid]::NewGuid().ToString('N'))"

$arguments = @('--no-daemon', '--console=plain', '--no-watch-fs', '--max-workers=2',
    '-Ptarget-platform=android-arm64,android-x64', '-Psplit-per-abi=true',
    "-Proutingstudio-release-notice-assets=$noticeAssets")
if ($CoreArchive) { $arguments += "-Proutingstudio-release-core=$((Resolve-Path -LiteralPath $CoreArchive).Path)" }
if ($GradleInitScript) { $arguments += @('--init-script', (Resolve-Path -LiteralPath $GradleInitScript).Path) }
if ($Offline) { $arguments += '--offline' }
Push-Location (Join-Path $repo 'android')
try {
    $licenseDirectory = [IO.Directory]::CreateDirectory((Join-Path $noticeAssets 'routingstudio-licenses')).FullName
    [IO.File]::WriteAllBytes((Join-Path $licenseDirectory 'THIRD-PARTY-NOTICES.txt'), $noticeBytes)
    & (Join-Path $PSScriptRoot 'Invoke-PortableFlutterAot.ps1') -Build {
        & $gradleCommand @arguments ':app:assembleRelease'
        if ($LASTEXITCODE) { throw 'The Android APK build failed.' }
    }
} finally {
    Pop-Location
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $noticeAssets
}
