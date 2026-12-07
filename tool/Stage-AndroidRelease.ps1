param(
    [Parameter(Mandatory)][string] $UnsignedDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $Arm64Sha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $X64Sha256,
    [Parameter(Mandatory)][string] $Keystore,
    [Parameter(Mandatory)][string] $KeyAlias,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $SignerSha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $NoticesSha256,
    [Parameter(Mandatory)][string] $BuildTools,
    [Parameter(Mandatory)][string] $JavaHome,
    [Parameter(Mandatory)][string] $ReadElf
)

$ErrorActionPreference = 'Stop'
if (!$env:ROUTINGSTUDIO_ANDROID_STORE_PASSWORD) {
    throw 'Set ROUTINGSTUDIO_ANDROID_STORE_PASSWORD in the signing process before staging.'
}

$repo = Split-Path -Parent $PSScriptRoot
$pubspec = Get-Content -LiteralPath (Join-Path $repo 'pubspec.yaml') -Raw -Encoding UTF8
$version = [regex]::Match($pubspec, '(?m)^version: (\d+\.\d+\.\d+)\+([1-9]\d{0,9})\r?$')
if (!$version.Success -or [long]$version.Groups[2].Value -gt 2099996000) {
    throw 'pubspec.yaml must specify an Android release version and a base build number within the ABI limits.'
}
$versionName = $version.Groups[1].Value
$versionCode = [int]$version.Groups[2].Value
$unsigned = (Resolve-Path -LiteralPath $UnsignedDirectory).Path
$tools = (Resolve-Path -LiteralPath $BuildTools).Path
$jdk = (Resolve-Path -LiteralPath $JavaHome).Path
$store = (Resolve-Path -LiteralPath $Keystore).Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$parent = Get-Item -LiteralPath ([IO.Path]::GetDirectoryName($output)) -Force
if (!$parent.PSIsContainer -or ($parent.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    (Test-Path -LiteralPath $output)) {
    throw 'OutputDirectory must be new and its parent must be an existing regular directory.'
}
$signer = (Resolve-Path -LiteralPath (Join-Path $tools 'apksigner.bat')).Path
$zipalign = (Resolve-Path -LiteralPath (Join-Path $tools 'zipalign.exe')).Path
$keytool = (Resolve-Path -LiteralPath (Join-Path $jdk 'bin/keytool.exe')).Path
$packages = @(
    @{ Abi = 'arm64-v8a'; Hash = $Arm64Sha256 }
    @{ Abi = 'x86_64'; Hash = $X64Sha256 }
)
$previousJavaHome = $env:JAVA_HOME
$env:JAVA_HOME = $jdk
$staging = Join-Path $repo "build/.tmp/android-stage-$([Guid]::NewGuid().ToString('N'))"

try {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    foreach ($package in $packages) {
        $abi = $package.Abi
        $source = Get-Item -LiteralPath (Join-Path $unsigned "app-$abi-release-unsigned.apk") -Force
        if ($source.PSIsContainer -or ($source.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Expected a regular unsigned release file: $abi"
        }
        $package.Path = $source.FullName
        $package.Stream = [IO.File]::Open($source.FullName, 'Open', 'Read', 'Read')
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($package.Stream))
        if ($hash -ne $package.Hash) { throw "Unsigned APK checksum does not match the reviewed build: $abi" }
        $package.Stream.Position = 0
        $archive = [IO.Compression.ZipArchive]::new($package.Stream, [IO.Compression.ZipArchiveMode]::Read, $true)
        try {
            & (Join-Path $PSScriptRoot 'Assert-AndroidEmbeddedNotices.ps1') -Archive $archive -NoticesSha256 $NoticesSha256
        } finally { $archive.Dispose() }
        $nativeSource = if ($package.Path.StartsWith('\\')) { '\\?\UNC\' + $package.Path.Substring(2) } else { '\\?\' + $package.Path }
        & $zipalign -c -P 16 4 $nativeSource
        if ($LASTEXITCODE) { throw "Unsigned APK is not aligned: $abi" }
        $null = & $signer verify $package.Path 2>&1
        if (!$LASTEXITCODE) { throw "Gradle input must not already be signed: $abi" }
    }

    $pem = & $keytool -exportcert -rfc -alias $KeyAlias -keystore $store `
        -storepass:env ROUTINGSTUDIO_ANDROID_STORE_PASSWORD
    if ($LASTEXITCODE) { throw 'Could not read the certificate for the requested signing alias.' }
    $certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::CreateFromPem(($pem -join "`n"))
    try {
        $fingerprint = $certificate.GetCertHashString([Security.Cryptography.HashAlgorithmName]::SHA256)
        if ($fingerprint -ne $SignerSha256 -or $certificate.Subject -match '(?:^|,\s*)CN=Android Debug(?:,|$)') {
            throw 'The selected key does not match the pinned non-debug signing certificate.'
        }
    } finally { $certificate.Dispose() }

    $pending = [IO.Directory]::CreateDirectory((Join-Path $staging 'apks')).FullName
    $keyPass = @()
    if ($env:ROUTINGSTUDIO_ANDROID_KEY_PASSWORD) {
        $keyPass = @('--key-pass', 'env:ROUTINGSTUDIO_ANDROID_KEY_PASSWORD')
    }
    foreach ($package in $packages) {
        $name = "RoutingStudio-$versionName-Android-$($package.Abi).apk"
        $signed = Join-Path $pending $name
        & $signer sign --ks $store --ks-key-alias $KeyAlias --ks-pass env:ROUTINGSTUDIO_ANDROID_STORE_PASSWORD `
            @keyPass --v4-signing-enabled false --out $signed $package.Path
        if ($LASTEXITCODE) { throw "Could not sign $name. No release directory was created." }
        $hash = (Get-FileHash -LiteralPath $signed -Algorithm SHA256).Hash.ToLowerInvariant()
        [IO.File]::WriteAllText("$signed.sha256", "$hash  $name`n")
    }

    & (Join-Path $PSScriptRoot 'Verify-AndroidRelease.ps1') -Directory $pending -VersionName $versionName `
        -VersionCode $versionCode -SignerSha256 $SignerSha256 -NoticesSha256 $NoticesSha256 `
        -BuildTools $tools -ReadElf $ReadElf
    if ([IO.Path]::GetDirectoryName($pending) -ne $staging -or
        [IO.Path]::GetDirectoryName($output) -ne $parent.FullName) {
        throw 'Release staging paths escaped the build or requested output directory.'
    }
    for ($node = Get-Item -LiteralPath $pending -Force; $node.FullName -ine $repo; $node = $node.Parent) {
        if ($node.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Release staging must not pass through a directory link.'
        }
    }
    [IO.Directory]::Move($pending, $output)
    Write-Output $output
} finally {
    foreach ($package in $packages) {
        if ($package.Stream) { $package.Stream.Dispose() }
    }
    $env:JAVA_HOME = $previousJavaHome
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $staging
}
