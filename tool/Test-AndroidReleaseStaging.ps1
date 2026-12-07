param(
    [Parameter(Mandatory)][string] $UnsignedDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $NoticesSha256,
    [Parameter(Mandatory)][string] $BuildTools,
    [Parameter(Mandatory)][string] $JavaHome,
    [Parameter(Mandatory)][string] $ReadElf
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$unsigned = (Resolve-Path -LiteralPath $UnsignedDirectory).Path
$keytool = (Resolve-Path -LiteralPath (Join-Path $JavaHome 'bin/keytool.exe')).Path
$stage = Join-Path $PSScriptRoot 'Stage-AndroidRelease.ps1'
$sandbox = [IO.Directory]::CreateDirectory(
    (Join-Path $repo "build/android-stage-tests/$([Guid]::NewGuid().ToString('N'))")
).FullName
$store = Join-Path $sandbox 'disposable.p12'
$armName = 'app-arm64-v8a-release-unsigned.apk'
$arm = Join-Path $unsigned $armName
$x64Name = 'app-x86_64-release-unsigned.apk'
$x64 = Join-Path $unsigned $x64Name
$armHash = (Get-FileHash -LiteralPath $arm -Algorithm SHA256).Hash
$x64Hash = (Get-FileHash -LiteralPath $x64 -Algorithm SHA256).Hash
$previousStorePass = $env:ROUTINGSTUDIO_ANDROID_STORE_PASSWORD
$previousKeyPass = $env:ROUTINGSTUDIO_ANDROID_KEY_PASSWORD

function New-TestCertificate([string] $Alias, [string] $Subject) {
    & $keytool -genkeypair -alias $Alias -keyalg RSA -keysize 2048 -validity 30 -dname $Subject `
        -storetype PKCS12 -keystore $store -storepass:env ROUTINGSTUDIO_ANDROID_STORE_PASSWORD
    if ($LASTEXITCODE) { throw 'Test keystore generation failed.' }
    $pem = & $keytool -exportcert -rfc -alias $Alias -keystore $store -storepass:env ROUTINGSTUDIO_ANDROID_STORE_PASSWORD
    if ($LASTEXITCODE) { throw 'Test certificate export failed.' }
    $certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::CreateFromPem(($pem -join "`n"))
    try { $certificate.GetCertHashString([Security.Cryptography.HashAlgorithmName]::SHA256) }
    finally { $certificate.Dispose() }
}

function Confirm-Rejected([hashtable] $Options, [string] $Case, [string] $Message, [switch] $ExistingOutput) {
    try { & $stage @Options | Out-Null }
    catch {
        if ($_.Exception.Message -notmatch $Message) { throw }
        if (!$ExistingOutput -and (Test-Path -LiteralPath $Options.OutputDirectory)) {
            throw "A rejected release created the final output directory: $Case"
        }
        "Rejected correctly: $Case"
        return
    }
    throw "Invalid release accepted: $Case"
}

try {
    $env:ROUTINGSTUDIO_ANDROID_STORE_PASSWORD = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
    $env:ROUTINGSTUDIO_ANDROID_KEY_PASSWORD = $null
    $fingerprint = New-TestCertificate 'localtest' 'CN=RoutingStudio Test Only'
    $debugFingerprint = New-TestCertificate 'debugtest' 'CN=Android Debug,O=Android,C=US'
    $stagingOptions = @{
        UnsignedDirectory = $unsigned; OutputDirectory = "$sandbox/verified artifacts"
        Arm64Sha256 = $armHash; X64Sha256 = $x64Hash
        Keystore = $store; KeyAlias = 'localtest'; SignerSha256 = $fingerprint
        NoticesSha256 = $NoticesSha256
        BuildTools = $BuildTools; JavaHome = $JavaHome; ReadElf = $ReadElf
    }
    & $stage @stagingOptions
    $files = @(Get-ChildItem -LiteralPath $stagingOptions.OutputDirectory -Force -File)
    if ($files.Count -ne 4) { throw 'Successful staging must produce two APKs and their checksum files.' }
    $verified = ($files | Where-Object Name -CLike '*-Android-arm64-v8a.apk').FullName
    $verifiedHash = (Get-FileHash -LiteralPath $verified -Algorithm SHA256).Hash

    Confirm-Rejected $stagingOptions 'existing output not overwritten' 'OutputDirectory must be new' -ExistingOutput
    if ((Get-FileHash -LiteralPath $verified -Algorithm SHA256).Hash -cne $verifiedHash) {
        throw 'Previously staged APK changed.'
    }

    $invalid = $stagingOptions.Clone()
    $invalid.OutputDirectory = "$sandbox/wrong-checksum"
    $invalid.Arm64Sha256 = '0' * 64
    Confirm-Rejected $invalid 'unreviewed unsigned APK' 'checksum does not match the reviewed build'

    $invalid = $stagingOptions.Clone()
    $invalid.OutputDirectory = "$sandbox/wrong-signer"
    $invalid.SignerSha256 = '0' * 64
    Confirm-Rejected $invalid 'wrong certificate fingerprint' 'pinned non-debug'

    $invalid = $stagingOptions.Clone()
    $invalid.OutputDirectory = "$sandbox/wrong-notices"
    $invalid.NoticesSha256 = '0' * 64
    Confirm-Rejected $invalid 'unreviewed bundled notices' 'APK notices do not match the reviewed SHA-256'

    $invalid = $stagingOptions.Clone()
    $invalid.OutputDirectory = "$sandbox/debug-signer"
    $invalid.KeyAlias = 'debugtest'
    $invalid.SignerSha256 = $debugFingerprint
    Confirm-Rejected $invalid 'pinned debug certificate' 'pinned non-debug'

    $wrongAbi = [IO.Directory]::CreateDirectory("$sandbox/wrong ABI input").FullName
    Copy-Item -LiteralPath $arm -Destination (Join-Path $wrongAbi $armName)
    Copy-Item -LiteralPath $arm -Destination (Join-Path $wrongAbi $x64Name)
    $invalid = $stagingOptions.Clone()
    $invalid.OutputDirectory = "$sandbox/wrong-abi"
    $invalid.UnsignedDirectory = $wrongAbi
    $invalid.X64Sha256 = $armHash
    Confirm-Rejected $invalid 'second signed APK fails verification' 'version, launcher or ABI'

    if ((Get-FileHash -LiteralPath $arm -Algorithm SHA256).Hash -cne $armHash -or
        (Get-FileHash -LiteralPath $x64 -Algorithm SHA256).Hash -cne $x64Hash) {
        throw 'Staging modified the unsigned build.'
    }
    'Both unsigned input APKs remain unchanged.'
} finally {
    $env:ROUTINGSTUDIO_ANDROID_STORE_PASSWORD = $previousStorePass
    $env:ROUTINGSTUDIO_ANDROID_KEY_PASSWORD = $previousKeyPass
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $sandbox
}
