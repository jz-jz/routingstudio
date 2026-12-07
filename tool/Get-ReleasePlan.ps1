param(
    [string] $Repository = (Split-Path -Parent $PSScriptRoot),
    [ValidateSet('Windows', 'Combined')][string] $Platform = 'Windows'
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Repository).Path
$source = Get-Content -LiteralPath (Join-Path $root 'pubspec.yaml') -Raw -Encoding UTF8
$declaration = [regex]::Matches($source, '(?m)^version: (\d+\.\d+\.\d+)(?:\+([1-9]\d{0,9}))?\r?$')
if ($declaration.Count -ne 1) { throw 'pubspec.yaml must declare one release version.' }
$version = $declaration[0].Groups[1].Value
$build = $declaration[0].Groups[2].Value
$hasAndroid = $Platform -eq 'Combined'
if ($hasAndroid -and (
    !(Test-Path -LiteralPath (Join-Path $root 'android/app/build.gradle.kts') -PathType Leaf) -or
    !(Test-Path -LiteralPath (Join-Path $root 'android/app/src/main/kotlin/com/routingstudio/routing_studio/AndroidNativeVpnEngine.kt') -PathType Leaf))) {
    throw 'A combined release requires the Android app and first-party core source.'
}
if ($hasAndroid -and (!$build -or [long]$build -gt 2099996000)) {
    throw 'The Android release requires a build number within the split APK limits.'
}

$windowsInstaller = "RoutingStudio-$version-Windows-x64.msi"
$windowsAssets = @($windowsInstaller, "$windowsInstaller.sha256")
$androidAssets = @(if ($hasAndroid) {
    foreach ($abi in 'arm64-v8a', 'x86_64') {
        $apk = "RoutingStudio-$version-Android-$abi.apk"
        $apk
        "$apk.sha256"
    }
})

[pscustomobject]@{
    Tag = "v$version"
    Version = $version
    Build = if ($build) { [long]$build } else { $null }
    ProductVersion = if ($build) { "$version+$build" } else { $version }
    HasAndroid = $hasAndroid
    WindowsInstaller = $windowsInstaller
    WindowsAssets = $windowsAssets
    AndroidAssets = $androidAssets
    Assets = $windowsAssets + $androidAssets
}
