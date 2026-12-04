param(
    [Parameter(Mandatory)][string] $Sdk,
    [Parameter(Mandatory)][string] $JavaHome
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$tools = (Resolve-Path -LiteralPath (Join-Path $Sdk 'build-tools/36.0.0')).Path
$android = (Resolve-Path -LiteralPath (Join-Path $Sdk 'platforms/android-36/android.jar')).Path
$jdk = (Resolve-Path -LiteralPath $JavaHome).Path
$out = [IO.Directory]::CreateDirectory((Join-Path $repo 'build/android-traffic-probes')).FullName
$classes = [IO.Directory]::CreateDirectory((Join-Path $out 'classes')).FullName
$dex = Join-Path $out 'probe-dex.zip'
$key = Join-Path $out 'probe-debug.keystore'
$source = Join-Path $PSScriptRoot 'test/AndroidTrafficProbe.java'
$previousJavaHome = $env:JAVA_HOME
$env:JAVA_HOME = $jdk

function Invoke-Checked([string] $Executable, [string[]] $ArgumentList) {
    & $Executable @ArgumentList
    if ($LASTEXITCODE) { throw "$(Split-Path -Leaf $Executable) failed ($LASTEXITCODE)." }
}

try {
    Invoke-Checked "$jdk/bin/javac.exe" @('--release', '8', '-encoding', 'UTF-8', '-Werror',
        '-cp', $android, '-d', $classes, $source)
    $class = Join-Path $classes 'com/routingstudio/testprobe/AndroidTrafficProbe.class'
    Invoke-Checked "$tools/d8.bat" @('--min-api', '29', '--lib', $android, '--output', $dex, $class)

    if (!(Test-Path -LiteralPath $key)) {
        Invoke-Checked "$jdk/bin/keytool.exe" @('-genkeypair', '-keystore', $key,
            '-storepass', 'android', '-keypass', 'android', '-alias', 'androiddebugkey',
            '-keyalg', 'RSA', '-keysize', '2048', '-validity', '3650', '-dname', 'CN=Local Emulator Test')
    }

    foreach ($scope in 'selected', 'excluded') {
        $manifest = Join-Path $out "$scope.xml"
        Set-Content -LiteralPath $manifest -Encoding UTF8 -Value @"
<manifest xmlns:android="http://schemas.android.com/apk/res/android"
    package="com.routingstudio.testprobe.$scope" android:versionCode="1">
    <uses-permission android:name="android.permission.INTERNET" />
    <application android:allowBackup="false" android:label="Probe $scope">
        <activity android:name="com.routingstudio.testprobe.AndroidTrafficProbe" android:exported="true">
            <intent-filter>
                <action android:name="android.intent.action.MAIN" />
                <category android:name="android.intent.category.LAUNCHER" />
            </intent-filter>
        </activity>
    </application>
</manifest>
"@
        $unsigned = Join-Path $out "$scope-unsigned.apk"
        $aligned = Join-Path $out "$scope-aligned.apk"
        $apk = Join-Path $out "probe-$scope.apk"
        Invoke-Checked "$tools/aapt2.exe" @('link', '-I', $android, '--manifest', $manifest,
            '--min-sdk-version', '29', '--target-sdk-version', '36', '-o', $unsigned)
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $compiled = [IO.Compression.ZipFile]::OpenRead($dex)
        try {
            $package = [IO.Compression.ZipFile]::Open($unsigned, [IO.Compression.ZipArchiveMode]::Update)
            try {
                $inputStream = $compiled.GetEntry('classes.dex').Open()
                $outputStream = $package.CreateEntry('classes.dex').Open()
                try { $inputStream.CopyTo($outputStream) }
                finally { $inputStream.Dispose(); $outputStream.Dispose() }
            } finally { $package.Dispose() }
        } finally { $compiled.Dispose() }
        Invoke-Checked "$tools/zipalign.exe" @('-f', '4', $unsigned, $aligned)
        Invoke-Checked "$tools/apksigner.bat" @('sign', '--ks', $key, '--ks-pass', 'pass:android',
            '--key-pass', 'pass:android', '--out', $apk, $aligned)
        Invoke-Checked "$tools/apksigner.bat" @('verify', $apk)
        Write-Output $apk
    }
} finally {
    $env:JAVA_HOME = $previousJavaHome
}
