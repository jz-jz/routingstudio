#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string] $PrivateDirectory,
    [Parameter(Mandatory)][string] $JavaHome,
    [Parameter(Mandatory)][scriptblock] $Action,
    [switch] $Create
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw '正式签名输入使用 Windows 当前用户 DPAPI 保护。' }
$repo = (Get-Item -LiteralPath (Split-Path -Parent $PSScriptRoot)).FullName
$directory = Get-Item -LiteralPath $PrivateDirectory -Force
if (!$directory.PSIsContainer -or $directory.Name -cne '.private' -or
    ($directory.FullName.StartsWith($repo + '\', [StringComparison]::OrdinalIgnoreCase) -and
        $directory.FullName -ine (Join-Path $repo '.private'))) {
    throw '签名输入必须存于项目根部或源码目录外的 .private 目录。'
}
if ($directory.FullName -ieq (Join-Path $repo '.private')) {
    $null = & git -C $repo check-ignore --quiet -- .private/android-release-signing.p12
    if ($LASTEXITCODE -ne 0) { throw '项目内签名目录必须先被 Git 忽略。' }
}
for ($node = $directory; $null -ne $node; $node = $node.Parent) {
    if ($node.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '签名路径不能经过目录链接。' }
}
$keytool = (Get-Item -LiteralPath (Join-Path $JavaHome 'bin/keytool.exe')).FullName
$store = Join-Path $directory.FullName 'android-release-signing.p12'
$protectedPassword = Join-Path $directory.FullName 'android-release-signing-password.dpapi'
$alias = 'routingstudio'
$previousPassword = $env:ROUTINGSTUDIO_ANDROID_STORE_PASSWORD
$previousKeyPassword = $env:ROUTINGSTUDIO_ANDROID_KEY_PASSWORD
$clear = $null
try {
    if ($Create) {
        if ((Test-Path -LiteralPath $store) -or (Test-Path -LiteralPath $protectedPassword)) {
            throw '正式签名输入已存在，不生成或覆盖密钥。'
        }
        $clear = [Text.Encoding]::UTF8.GetBytes([Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)))
        $cipher = [Security.Cryptography.ProtectedData]::Protect($clear, $null,
            [Security.Cryptography.DataProtectionScope]::CurrentUser)
        [IO.File]::WriteAllBytes($protectedPassword, $cipher)
        $env:ROUTINGSTUDIO_ANDROID_STORE_PASSWORD = [Text.Encoding]::UTF8.GetString($clear)
        & $keytool -genkeypair -alias $alias -keystore $store -storetype PKCS12 `
            -storepass:env ROUTINGSTUDIO_ANDROID_STORE_PASSWORD -keyalg RSA -keysize 3072 `
            -sigalg SHA256withRSA -validity 10000 -dname 'CN=RoutingStudio Android, O=RoutingStudio' -noprompt
        if ($LASTEXITCODE) { throw '正式 Android 签名密钥生成失败；现有文件未覆盖。' }
    } else {
        foreach ($path in @($store, $protectedPassword)) {
            $file = Get-Item -LiteralPath $path -Force
            if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw '正式签名输入必须是普通文件。'
            }
        }
        $clear = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($protectedPassword), $null,
            [Security.Cryptography.DataProtectionScope]::CurrentUser)
        $env:ROUTINGSTUDIO_ANDROID_STORE_PASSWORD = [Text.Encoding]::UTF8.GetString($clear)
    }
    $env:ROUTINGSTUDIO_ANDROID_KEY_PASSWORD = $null
    $publicPem = & $keytool -exportcert -rfc -alias $alias -keystore $store -storepass:env ROUTINGSTUDIO_ANDROID_STORE_PASSWORD
    if ($LASTEXITCODE) { throw '无法读取正式签名证书。' }
    $certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::CreateFromPem(($publicPem -join "`n"))
    try {
        $signingInput = [pscustomobject]@{
            Keystore = $store
            KeyAlias = $alias
            SignerSha256 = $certificate.GetCertHashString([Security.Cryptography.HashAlgorithmName]::SHA256)
        }
        & $Action $signingInput
    } finally { $certificate.Dispose() }
} finally {
    if ($null -ne $clear) { [Security.Cryptography.CryptographicOperations]::ZeroMemory($clear) }
    $env:ROUTINGSTUDIO_ANDROID_STORE_PASSWORD = $previousPassword
    $env:ROUTINGSTUDIO_ANDROID_KEY_PASSWORD = $previousKeyPassword
}
