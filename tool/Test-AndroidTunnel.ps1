param(
    [Parameter(Mandatory)][string] $KotlinHome,
    [Parameter(Mandatory)][string] $JavaHome,
    [Parameter(Mandatory)][string] $AndroidJar
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$native = Join-Path $repo 'android/app/src/main/kotlin/com/routingstudio/routing_studio'
$out = [IO.Directory]::CreateDirectory((Join-Path $repo 'build/android-tunnel-tests')).FullName
$kotlinc = (Resolve-Path -LiteralPath (Join-Path $KotlinHome 'bin/kotlinc.bat')).Path
$java = (Resolve-Path -LiteralPath (Join-Path $JavaHome 'bin/java.exe')).Path
$android = (Resolve-Path -LiteralPath $AndroidJar).Path
$scope = Join-Path $native 'TunnelApps.kt'
$tunnel = Join-Path $native 'AndroidTunnel.kt'
$session = Join-Path $native 'TunnelSession.kt'
$lifecycle = Join-Path $native 'VpnServiceLifecycle.kt'
$uniVpn = Join-Path $native 'UniVpnSite.kt'
$appTest = Join-Path $PSScriptRoot 'test/AndroidTunnelAppsTest.kt'
$sessionTest = Join-Path $PSScriptRoot 'test/AndroidTunnelSessionTest.kt'
$serviceTest = Join-Path $PSScriptRoot 'test/AndroidVpnServiceLifecycleTest.kt'
$uniVpnTest = Join-Path $PSScriptRoot 'test/AndroidUniVpnSiteTest.kt'
$testJar = Join-Path $out 'tests.jar'
$previousJavaHome = $env:JAVA_HOME

try {
    $env:JAVA_HOME = (Resolve-Path -LiteralPath $JavaHome).Path
    & $kotlinc -Werror -jvm-target 17 -classpath $android $scope $tunnel $session -d (Join-Path $out 'adapter.jar')
    if ($LASTEXITCODE) { throw 'Android tunnel adapter compilation failed.' }
    & $kotlinc -Werror -jvm-target 17 $scope $session $lifecycle $uniVpn `
        $appTest $sessionTest $serviceTest $uniVpnTest -include-runtime -d $testJar
    if ($LASTEXITCODE) { throw 'Android tunnel test compilation failed.' }
    & $java -jar $testJar
    if ($LASTEXITCODE) { throw 'Android tunnel tests failed.' }
} finally {
    $env:JAVA_HOME = $previousJavaHome
}
