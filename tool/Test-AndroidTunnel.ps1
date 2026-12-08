param(
    [Parameter(Mandatory)][string] $KotlinHome,
    [Parameter(Mandatory)][string] $JavaHome,
    [Parameter(Mandatory)][string] $AndroidJar
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$native = Join-Path $repo 'android/app/src/main/kotlin/com/routingstudio/routing_studio'
$out = Join-Path $repo "build/.tmp/android-tunnel-tests-$([Guid]::NewGuid().ToString('N'))"
$kotlinc = (Resolve-Path -LiteralPath (Join-Path $KotlinHome 'bin/kotlinc.bat')).Path
$java = (Resolve-Path -LiteralPath (Join-Path $JavaHome 'bin/java.exe')).Path
$android = (Resolve-Path -LiteralPath $AndroidJar).Path
$scope = Join-Path $native 'TunnelApps.kt'
$tunnel = Join-Path $native 'AndroidTunnel.kt'
$session = Join-Path $native 'TunnelSession.kt'
$lifecycle = Join-Path $native 'VpnServiceLifecycle.kt'
$uniVpn = Join-Path $native 'UniVpnSite.kt'
$profile = Join-Path $native 'AndroidRoutingProfile.kt'
$packet = Join-Path $native 'AndroidTunPacket.kt'
$dns = Join-Path $native 'AndroidTunDns.kt'
$egress = Join-Path $native 'AndroidTcpEgress.kt'
$engine = Join-Path $native 'AndroidNativeVpnEngine.kt'
$connections = Join-Path $native 'AndroidConnectionEvents.kt'
$service = Join-Path $native 'RoutingVpnService.kt'
$profileStore = Join-Path $native 'VpnProfileStore.kt'
$updates = Join-Path $native 'AppUpdates.kt'
$updatePolicy = Join-Path $native 'UpdateReleasePolicy.kt'
$updateProvider = Join-Path $native 'UpdatePackageProvider.kt'
$bootReceiver = Join-Path $native 'BootReceiver.kt'
$updateTest = Join-Path $PSScriptRoot 'test/AndroidAppUpdatePolicyTest.kt'
$appTest = Join-Path $PSScriptRoot 'test/AndroidTunnelAppsTest.kt'
$sessionTest = Join-Path $PSScriptRoot 'test/AndroidTunnelSessionTest.kt'
$serviceTest = Join-Path $PSScriptRoot 'test/AndroidVpnServiceLifecycleTest.kt'
$uniVpnTest = Join-Path $PSScriptRoot 'test/AndroidUniVpnSiteTest.kt'
$packetTest = Join-Path $PSScriptRoot 'test/AndroidPacketRoutingTest.kt'
$proxyTest = Join-Path $PSScriptRoot 'test/AndroidProxyRejectionTest.kt'
$testJar = Join-Path $out 'tests.jar'
$previousJavaHome = $env:JAVA_HOME

try {
    [void][IO.Directory]::CreateDirectory($out)
    $env:JAVA_HOME = (Resolve-Path -LiteralPath $JavaHome).Path
    & $kotlinc -Werror -jvm-target 17 -classpath $android $scope $tunnel $session $lifecycle `
        $profile $packet $dns $egress $engine $connections $service $profileStore $updates $updatePolicy $updateProvider $bootReceiver -d (Join-Path $out 'adapter.jar')
    if ($LASTEXITCODE) { throw 'Android tunnel adapter compilation failed.' }
    & $kotlinc -Werror -jvm-target 17 -classpath $android $scope $session $lifecycle $uniVpn $profile $packet $dns $egress $connections `
        $appTest $sessionTest $serviceTest $uniVpnTest $packetTest $proxyTest $updatePolicy $updateTest -include-runtime -d $testJar
    if ($LASTEXITCODE) { throw 'Android tunnel test compilation failed.' }
    & $java "-Djava.io.tmpdir=$out" -jar $testJar
    if ($LASTEXITCODE) { throw 'Android tunnel tests failed.' }
} finally {
    $env:JAVA_HOME = $previousJavaHome
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $out
}
