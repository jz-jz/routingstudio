param(
    [Parameter(Mandatory)][string] $KotlinHome,
    [Parameter(Mandatory)][string] $JavaHome,
    [Parameter(Mandatory)][string] $AndroidJar
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$native = Join-Path $repo 'android/app/src/main/kotlin/com/routingstudio/routing_studio'
$out = Join-Path $repo "build/.tmp/android-tunnel-tests-$([Guid]::NewGuid().ToString('N'))"
$java = (Resolve-Path -LiteralPath (Join-Path $JavaHome 'bin/java.exe')).Path
$compiler = Join-Path $KotlinHome 'bin/kotlinc.bat'
$compilerArguments = @()
if (Test-Path -LiteralPath $compiler -PathType Leaf) {
    $runtime = (Resolve-Path -LiteralPath (Join-Path $KotlinHome 'lib/kotlin-stdlib.jar')).Path
} else {
    # 复用 Gradle 9.1 已有的 Kotlin 编译器，不再安装第二套 Kotlin SDK。
    $null = Resolve-Path -LiteralPath (Join-Path $KotlinHome 'lib/kotlin-compiler-embeddable-2.2.0.jar')
    $runtime = (Resolve-Path -LiteralPath (Join-Path $KotlinHome 'lib/kotlin-stdlib-2.2.0.jar')).Path
    $compiler = $java
    $compilerArguments = @('-cp', (Join-Path $KotlinHome 'lib/*'), 'org.jetbrains.kotlin.cli.jvm.K2JVMCompiler', '-no-stdlib', '-no-reflect')
}
$android = (Resolve-Path -LiteralPath $AndroidJar).Path
$scope = Join-Path $native 'TunnelApps.kt'
$tunnel = Join-Path $native 'AndroidTunnel.kt'
$session = Join-Path $native 'TunnelSession.kt'
$lifecycle = Join-Path $native 'VpnServiceLifecycle.kt'
$uniVpn = Join-Path $native 'UniVpnSite.kt'
$uniVpnProtocol = Join-Path $native 'AndroidUniVpnProtocol.kt'
$uniVpnSession = Join-Path $native 'AndroidUniVpnSession.kt'
$uniVpnOutlet = Join-Path $native 'AndroidUniVpnOutlet.kt'
$profile = Join-Path $native 'AndroidRoutingProfile.kt'
$profileNetwork = Join-Path $native 'AndroidProfileNetwork.kt'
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
$uniVpnProtocolTest = Join-Path $PSScriptRoot 'test/AndroidUniVpnProtocolTest.kt'
$packetTest = Join-Path $PSScriptRoot 'test/AndroidPacketRoutingTest.kt'
$proxyTest = Join-Path $PSScriptRoot 'test/AndroidProxyRejectionTest.kt'
$testJar = Join-Path $out 'tests.jar'
$previousJavaHome = $env:JAVA_HOME

try {
    [void][IO.Directory]::CreateDirectory($out)
    $env:JAVA_HOME = (Resolve-Path -LiteralPath $JavaHome).Path
    & $compiler @compilerArguments -Werror -jvm-target 17 -classpath "$android;$runtime" $scope $tunnel $session $lifecycle `
        $uniVpn $uniVpnProtocol $uniVpnSession $uniVpnOutlet $profile $profileNetwork $packet $dns $egress $engine $connections $service $profileStore $updates $updatePolicy $updateProvider $bootReceiver -d (Join-Path $out 'adapter.jar')
    if ($LASTEXITCODE) { throw 'Android tunnel adapter compilation failed.' }
    & $compiler @compilerArguments -Werror -jvm-target 17 -classpath "$android;$runtime" $scope $session $lifecycle $uniVpn $profile $profileNetwork $packet $dns $egress $connections `
        $uniVpnProtocol $uniVpnSession $uniVpnOutlet $appTest $sessionTest $serviceTest $uniVpnTest $uniVpnProtocolTest $packetTest $proxyTest $updatePolicy $updateTest -d $testJar
    if ($LASTEXITCODE) { throw 'Android tunnel test compilation failed.' }
    & $java "-Djava.io.tmpdir=$out" -cp "$testJar;$runtime" com.routingstudio.routing_studio.AndroidTunnelAppsTestKt
    if ($LASTEXITCODE) { throw 'Android tunnel tests failed.' }
} finally {
    $env:JAVA_HOME = $previousJavaHome
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $out
}
