param(
    [Parameter(Mandatory)][string] $Aar,
    [Parameter(Mandatory)][string] $KotlinHome,
    [Parameter(Mandatory)][string] $JavaHome,
    [Parameter(Mandatory)][string] $AndroidJar,
    [Parameter(Mandatory)][string] $FlutterJar,
    [Parameter(Mandatory)][string] $LifecycleJar
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$output = [IO.Directory]::CreateDirectory((Join-Path $repo 'build/android-binding-test')).FullName
$platform = Join-Path $repo 'android/app/src/main/kotlin/com/routingstudio/routing_studio'
$binding = Join-Path $repo 'android/engines/mihomo/android/MihomoVpnEngine.kt'
$kotlin = (Resolve-Path -LiteralPath $KotlinHome).Path
$java = (Resolve-Path -LiteralPath (Join-Path $JavaHome 'bin/java.exe')).Path
$android = (Resolve-Path -LiteralPath $AndroidJar).Path
$flutter = (Resolve-Path -LiteralPath $FlutterJar).Path
$lifecycle = (Resolve-Path -LiteralPath $LifecycleJar).Path
$libraryPath = Join-Path $output 'classes.jar'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Aar).Path)
try {
    $library = @($archive.Entries | Where-Object FullName -CEQ 'classes.jar')
    if ($library.Count -ne 1 -or $library[0].Length -eq 0) { throw 'Expected one Java binding JAR.' }
    [IO.Compression.ZipFileExtensions]::ExtractToFile($library[0], $libraryPath, $true)
    $expected = [ordered]@{
        'jni/arm64-v8a/libgojni.so' = 183
        'jni/x86_64/libgojni.so' = 62
    }
    foreach ($name in $expected.Keys) {
        $libs = @($archive.Entries | Where-Object FullName -CEQ $name)
        if ($libs.Count -ne 1) { throw "Expected one binding library: $name" }
        $stream = $libs[0].Open()
        try {
            $elf = [byte[]]::new(20)
            $read = 0
            while ($read -lt $elf.Length) {
                $count = $stream.Read($elf, $read, $elf.Length - $read)
                if ($count -eq 0) { throw "Truncated binding library: $name" }
                $read += $count
            }
            if (($elf[0..5] -join ',') -cne '127,69,76,70,2,1' -or
                $elf[16] -ne 3 -or $elf[17] -ne 0 -or $elf[18] -ne $expected[$name] -or $elf[19] -ne 0) {
                throw "Binding library is not a 64-bit ELF shared object for its declared ABI: $name"
            }
        } finally {
            $stream.Dispose()
        }
    }
} finally {
    $archive.Dispose()
}

& $java -cp (Join-Path $kotlin 'lib/*') org.jetbrains.kotlin.cli.jvm.K2JVMCompiler `
    -kotlin-home $kotlin -Werror -jvm-target 17 -classpath "$android;$flutter;$lifecycle;$libraryPath" `
    (Join-Path $platform 'TunnelApps.kt') (Join-Path $platform 'TunnelSession.kt') `
    (Join-Path $platform 'AndroidTunnel.kt') (Join-Path $platform 'VpnProfileStore.kt') `
    (Join-Path $platform 'VpnServiceLifecycle.kt') (Join-Path $platform 'RoutingVpnService.kt') `
    (Join-Path $platform 'UniVpnSite.kt') `
    (Join-Path $platform 'MainActivity.kt') `
    $binding -d (Join-Path $output 'binding-check.jar')
if ($LASTEXITCODE) { throw 'Kotlin did not compile against the generated Android binding.' }
Write-Output 'Generated binding verified: ARM64 + x86-64, Kotlin foreground service and Flutter activity.'
