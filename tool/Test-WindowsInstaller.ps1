#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string] $Directory,
    [Parameter(Mandatory)][ValidatePattern('^RoutingStudio-\d+\.\d+\.\d+-Windows-x64\.msi$')]
    [string] $InstallerName,
    [string] $NativeTestDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'build/windows/x64/native-tests/Release')
)

$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsWindows() -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or !$env:RUNNER_TEMP) {
    throw 'The installer smoke test runs only on a disposable GitHub-hosted Windows runner.'
}

function Test-InstalledBridge([string] $Executable, [string] $State, [string] $Roaming) {
    $options = [Diagnostics.ProcessStartInfo]::new($Executable)
    $options.ArgumentList.Add($State)
    $options.WorkingDirectory = Split-Path -Parent $Executable
    $options.Environment['APPDATA'] = $Roaming
    $options.UseShellExecute = $false
    $options.CreateNoWindow = $true
    $options.RedirectStandardInput = $true
    $options.RedirectStandardOutput = $true
    $options.RedirectStandardError = $true
    $options.StandardOutputEncoding = [Text.Encoding]::UTF8
    $bridge = [Diagnostics.Process]::Start($options)
    try {
        $output = $bridge.StandardOutput.ReadLineAsync()
        $stderr = $bridge.StandardError.ReadToEndAsync()
        $bridge.StandardInput.WriteLine('{"id":1,"command":"state"}')
        $bridge.StandardInput.Close()
        if (!$output.Wait(10000) -or !$bridge.WaitForExit(10000)) {
            throw 'The installed bridge did not answer and exit after EOF.'
        }
        if ($bridge.ExitCode -ne 0 -or !$output.Result) {
            throw "The installed bridge exited with $($bridge.ExitCode): $($stderr.GetAwaiter().GetResult())"
        }
        $reply = $output.Result | ConvertFrom-Json
        if ($reply.id -ne 1 -or $reply.error -or $reply.state.running -ne $false -or $reply.state.profile) {
            throw 'The installed bridge did not report an idle, unconfigured workspace.'
        }
    } finally {
        if (!$bridge.HasExited) { $bridge.Kill($true); $bridge.WaitForExit() }
        $bridge.Dispose()
    }
}

$repo = Split-Path -Parent $PSScriptRoot
$plan = & (Join-Path $PSScriptRoot 'Get-ReleasePlan.ps1') -Platform Windows
if ($InstallerName -cne $plan.WindowsInstaller) { throw 'The installer must match the checked-out version.' }

$target = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'RoutingStudio'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'RoutingStudio.lnk'
$registration = 'HKCU:\Software\RoutingStudio'
if ((Test-Path -LiteralPath $target) -or (Test-Path -LiteralPath $shortcut) -or
    (Test-Path -LiteralPath $registration)) {
    throw 'RoutingStudio already exists on the runner; refusing to modify it.'
}
$verified = & (Join-Path $PSScriptRoot 'Verify-WindowsRelease.ps1') -Directory $Directory -InstallerName $InstallerName -PassThru
$msi = (Resolve-Path -LiteralPath (Join-Path $Directory $InstallerName)).Path
foreach ($test in 'routingstudio_windows_tray_test', 'routingstudio_windows_frame_test') {
    & (Join-Path $NativeTestDirectory "$test.exe")
    if ($LASTEXITCODE) { throw "Windows native test failed: $test" }
}

$sandbox = Join-Path $repo "build/.tmp/installer-smoke-$([Guid]::NewGuid().ToString('N'))"

function Invoke-Installer([string] $Operation, [string] $LogName) {
    $log = Join-Path $sandbox $LogName
    $process = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32/msiexec.exe') `
        -ArgumentList "$Operation `"$msi`" /qn /norestart /L*v `"$log`"" -WindowStyle Hidden -Wait -PassThru
    try {
        if ($process.ExitCode -ne 0) {
            if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 45 | Write-Host }
            throw "Windows Installer $Operation failed (exit $($process.ExitCode))."
        }
    } finally { $process.Dispose() }
}

try {
    $null = [IO.Directory]::CreateDirectory($sandbox)
    Invoke-Installer '/i' 'install.log'
    try {
        $payload = @( & (Join-Path $PSScriptRoot 'Assert-WindowsPayloadPrivacy.ps1') -Directory $target -PassThru )
        if (Compare-Object -ReferenceObject $verified.RuntimePaths -DifferenceObject $payload -CaseSensitive) {
            throw 'The installed files differ from the MSI runtime inventory.'
        }

        $application = Join-Path $target 'RoutingStudio.exe'
        $bridgePath = Join-Path $target 'bridge/RoutingBridge.exe'
        if ((Get-Item -LiteralPath $application).VersionInfo.ProductVersion -cne $plan.ProductVersion) {
            throw 'The installed application version differs from pubspec.yaml.'
        }
        $shell = New-Object -ComObject WScript.Shell
        if (!(Test-Path -LiteralPath $shortcut -PathType Leaf) -or
            $shell.CreateShortcut($shortcut).TargetPath -ine $application -or
            (Get-ItemPropertyValue -LiteralPath $registration -Name Installed) -ne 1) {
            throw 'The installed shortcut or per-user registration is incorrect.'
        }
        # 在隔离桌面上运行从本次 MSI 安装出的真实程序。
        & (Join-Path $NativeTestDirectory 'routingstudio_windows_portable_test.exe') $application
        if ($LASTEXITCODE) { throw 'The installed Windows application failed native startup or relaunch.' }

        $roaming = [IO.Directory]::CreateDirectory((Join-Path $sandbox 'roaming')).FullName
        $workspace = [IO.Directory]::CreateDirectory((Join-Path $target 'bridge/workspace')).FullName
        $state = Join-Path $workspace 'workspace.json'
        $stateText = '{"DefaultPort":0,"Applications":{}}'
        [IO.File]::WriteAllText($state, $stateText, [Text.UTF8Encoding]::new($false))
        Test-InstalledBridge -Executable $bridgePath -State $state -Roaming $roaming
    } finally {
        Invoke-Installer '/x' 'uninstall.log'
    }

    foreach ($relative in $verified.RuntimePaths) {
        if (Test-Path -LiteralPath (Join-Path $target $relative)) {
            throw "A packaged runtime file remains after uninstall: $relative"
        }
    }
    if ((Test-Path -LiteralPath $shortcut) -or
        $null -ne (Get-ItemPropertyValue -LiteralPath $registration -Name Installed -ErrorAction SilentlyContinue) -or
        (Get-Content -LiteralPath $state -Raw -Encoding UTF8) -cne $stateText) {
        throw 'Uninstall did not remove integration and preserve the workspace.'
    }
    Write-Output 'Verified Windows native tests, per-user installation, bridge startup and uninstall with workspace retention.'
} finally {
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $sandbox
}
