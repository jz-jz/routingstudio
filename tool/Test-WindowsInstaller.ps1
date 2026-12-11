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

$initialWorkspace = '{"DefaultPort":0,"Applications":{}}'

function Start-InstalledBridge([string] $Executable, [string] $State, [string] $Roaming) {
    $options = [Diagnostics.ProcessStartInfo]::new($Executable)
    $options.ArgumentList.Add($State)
    $options.WorkingDirectory = Split-Path -Parent $Executable
    $options.Environment['APPDATA'] = $Roaming
    $options.UseShellExecute = $false
    $options.CreateNoWindow = $true
    $options.RedirectStandardInput = $true
    $options.RedirectStandardOutput = $true
    $options.RedirectStandardError = $true
    $options.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $options.StandardOutputEncoding = [Text.Encoding]::UTF8
    [Diagnostics.Process]::Start($options)
}

function Test-InstalledBridge([string] $Executable, [string] $State, [string] $Roaming) {
    $bridge = Start-InstalledBridge $Executable $State $Roaming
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

function Invoke-InstalledBridge([Diagnostics.Process] $Bridge, [string] $Command, [string] $Value, [Nullable[bool]] $Enabled) {
    $request = @{ id = 1; command = $Command }
    if ($PSBoundParameters.ContainsKey('Value')) { $request.value = $Value }
    if ($PSBoundParameters.ContainsKey('Enabled')) { $request.enabled = [bool]$Enabled }
    $Bridge.StandardInput.WriteLine((ConvertTo-Json -InputObject $request -Compress))
    $Bridge.StandardInput.Flush()
    $line = $Bridge.StandardOutput.ReadLineAsync()
    if (!$line.Wait(10000) -or !$line.Result) { throw "No installed Bridge reply to '$Command'." }
    $reply = $line.Result | ConvertFrom-Json
    if ($reply.id -ne 1) { throw "Installed Bridge returned an unexpected reply to '$Command'." }
    if ($reply.error) { throw "Installed Bridge rejected '${Command}': $($reply.error)" }
    if (!$reply.state) { throw "Installed Bridge returned no state for '$Command'." }
    $reply.state
}

function Wait-InstalledBridgeState([Diagnostics.Process] $Bridge, [string] $Phase, [scriptblock] $Ready) {
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    do {
        $state = Invoke-InstalledBridge $Bridge state
        if ($state.recoveryIssue) { throw "Installed Bridge recovery failed during ${Phase}: $($state.recoveryIssue)" }
        if (& $Ready $state) { return }
        if ($state.busy -ne $true) { break }
        Start-Sleep -Milliseconds 200
    } while ($elapsed.Elapsed.TotalSeconds -lt 45)
    throw "Installed Bridge did not reach ${Phase}: status=$($state.status); busy=$($state.busy); running=$($state.running); capture=$($state.capture.mode)/$($state.capture.active); message=$($state.message)"
}

function Get-ServiceImageFullPath([string] $Path) {
    $pathName = $Path.Trim().Trim('"') -replace '^(?:\\\?\?\\|\\\\\?\\)', ''
    if ([IO.Path]::IsPathFullyQualified($pathName)) { [IO.Path]::GetFullPath($pathName) }
}

function Test-InstalledTun([string] $Executable, [string] $Directory, [string] $Roaming, [string] $Driver) {
    $serviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\WinDivert'
    if (Test-Path -LiteralPath $serviceKey) {
        throw 'WinDivert already exists before the installed TUN smoke test; refusing to use it.'
    }
    $profile = Join-Path $Directory 'direct.yaml'
    $statePath = Join-Path $Directory 'tun-workspace.json'
    [IO.File]::WriteAllText($profile, "rules:`n  - MATCH,DIRECT`n", [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText($statePath, $initialWorkspace, [Text.UTF8Encoding]::new($false))
    $bridge = Start-InstalledBridge $Executable $statePath $Roaming
    $failure = $null
    try {
        $null = $bridge.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        $null = Invoke-InstalledBridge $bridge completeUpdateStartup
        Wait-InstalledBridgeState $bridge 'initial recovery' { param($state) $state.busy -eq $false }
        $startup = Invoke-InstalledBridge $bridge setStartup -Enabled $true
        if ($startup.startup.enabled -ne $true) { throw '登录启动未正确登记。' }
        $disabled = Invoke-InstalledBridge $bridge setStartup -Enabled $false
        if ($disabled.startup.enabled -ne $false) { throw '登录启动未正确关闭。' }
        $null = Invoke-InstalledBridge $bridge setStartup -Enabled $true
        $null = Invoke-InstalledBridge $bridge profile $profile
        $null = Invoke-InstalledBridge $bridge confirmClashImport
        $null = Invoke-InstalledBridge $bridge setCaptureMode tun
        $null = Invoke-InstalledBridge $bridge start
        # 生产 Bridge 只有在内置 TUN 和物理 TCP/UDP 自检通过后才发布 capture.active。
        Wait-InstalledBridgeState $bridge 'healthy TUN startup' {
            param($state)
            $state.busy -eq $false -and $state.running -eq $true -and
                $state.capture.mode -ceq 'tun' -and $state.capture.active -eq $true
        }
        $image = Get-ItemPropertyValue -LiteralPath $serviceKey -Name ImagePath
        if ((Get-ServiceImageFullPath $image) -ine $Driver) {
            throw 'WinDivert SCM ImagePath does not match the MSI-installed SYS.'
        }
        Write-Host 'Installed Bridge TUN is active after physical TCP/UDP health; WinDivert ImagePath matches the installed SYS.'
        $null = Invoke-InstalledBridge $bridge stop
        Wait-InstalledBridgeState $bridge 'normal TUN stop' {
            param($state)
            $state.busy -eq $false -and $state.running -eq $false -and $state.capture.active -eq $false
        }
    } catch {
        $failure = $_
    } finally {
        try {
            try { $bridge.StandardInput.Close() }
            finally {
                if (!$bridge.WaitForExit(20000)) {
                    # 只终止本次 Bridge，不终止仍可能负责恢复的 watchdog。
                    $bridge.Kill()
                    if (!$bridge.WaitForExit(10000)) { throw 'The installed TUN Bridge could not be stopped after EOF.' }
                    throw 'The installed TUN Bridge did not exit normally after EOF.'
                }
            }
            if ($bridge.ExitCode -ne 0) { throw "The installed TUN Bridge exited with $($bridge.ExitCode) after EOF." }
        } catch {
            if ($failure) {
                throw [AggregateException]::new('Installed TUN test and Bridge shutdown both failed.',
                    [Exception[]]@($failure.Exception, $_.Exception))
            }
            throw
        } finally {
            $bridge.Dispose()
        }
    }
    if ($failure) { throw $failure }
    Write-Host 'Installed Bridge completed normal TUN stop and exited successfully after EOF.'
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
foreach ($test in @('routingstudio_windows_tray_test')) {
    & (Join-Path $NativeTestDirectory "$test.exe")
    if ($LASTEXITCODE) { throw "Windows native test failed: $test" }
}
& (Join-Path $PSScriptRoot 'Test-WindowsFrame.ps1') -NativeTestDirectory $NativeTestDirectory

$sandbox = Join-Path $repo "build/.tmp/installer-smoke-$([Guid]::NewGuid().ToString('N'))"
$installedDivertDriver = [IO.Path]::GetFullPath((Join-Path $target 'bridge/native/WinDivert64.sys'))
$startupName = 'RoutingStudio.' + [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
    [Text.Encoding]::UTF8.GetBytes($target.ToUpperInvariant()))).Substring(0, 16)

function Test-DriverPendingDeletion([string] $Driver) {
    $sessionManager = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'
    foreach ($name in 'PendingFileRenameOperations', 'PendingFileRenameOperations2') {
        $property = $sessionManager.PSObject.Properties[$name]
        if (!$property) { continue }
        [string[]] $operations = $property.Value
        for ($i = 0; $i -lt $operations.Count; $i += 2) {
            # 多字符串按源、目标成对排列；删除的目标为空，末尾空项也可能省略。
            if (($i + 1 -ge $operations.Count -or !$operations[$i + 1]) -and
                (Get-ServiceImageFullPath $operations[$i]) -ieq $Driver) { return $true }
        }
    }
    return $false
}

function Invoke-Installer([string] $Operation, [string] $LogName) {
    $log = Join-Path $sandbox $LogName
    $process = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32/msiexec.exe') `
        -ArgumentList "$Operation `"$msi`" /qn /norestart /L*v `"$log`"" -WindowStyle Hidden -Wait -PassThru
    try {
        $code = $process.ExitCode
        Write-Host "Windows Installer $Operation raw exit code: $code."
        $pendingDeletion = $false
        if ($Operation -ceq '/x') {
            $sysRemains = 'unknown'
            try {
                $sysRemains = Test-Path -LiteralPath $installedDivertDriver
                $pendingDeletion = Test-DriverPendingDeletion $installedDivertDriver
                Write-Host "MSI uninstall WinDivert64.sys: present=$sysRemains; pending reboot deletion=$pendingDeletion."
            } catch {
                Write-Host "MSI uninstall WinDivert64.sys: present=$sysRemains; pending reboot deletion=unknown."
                if ($code -eq 0) { throw }
            }
        }
        if ($code -ne 0) {
            try {
                if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 45 | Write-Host }
            } finally { throw "Windows Installer $Operation failed (exit $code)." }
        }
        if ($pendingDeletion) { throw 'Uninstall scheduled the installed WinDivert SYS for deletion at reboot.' }
    } finally { $process.Dispose() }
}

$failures = [Collections.Generic.List[System.Management.Automation.ErrorRecord]]::new()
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
        [IO.File]::WriteAllText($state, $initialWorkspace, [Text.UTF8Encoding]::new($false))
        Test-InstalledBridge -Executable $bridgePath -State $state -Roaming $roaming
        Test-InstalledTun -Executable $bridgePath -Directory $sandbox -Roaming $roaming -Driver $installedDivertDriver
    } catch {
        $failures.Add($_)
    } finally {
        # 不预先停止 WinDivert；这里测正常停止 TUN 后用户直接卸载的结果。
        try { Invoke-Installer '/x' 'uninstall.log' }
        catch { $failures.Add($_) }
    }

    if (!$failures.Count) {
        $run = Get-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -ErrorAction SilentlyContinue
        if ($null -ne $run -and $null -ne $run.PSObject.Properties[$startupName]) {
            throw '卸载后仍有本目录的登录启动登记。'
        }
        foreach ($relative in $verified.RuntimePaths) {
            if (Test-Path -LiteralPath (Join-Path $target $relative)) {
                throw "A packaged runtime file remains after uninstall: $relative"
            }
        }
        if ((Test-Path -LiteralPath $shortcut) -or
            $null -ne (Get-ItemPropertyValue -LiteralPath $registration -Name Installed -ErrorAction SilentlyContinue) -or
            (Get-Content -LiteralPath $state -Raw -Encoding UTF8) -cne $initialWorkspace) {
            throw 'Uninstall did not remove integration and preserve the workspace.'
        }
    }
} catch {
    $failures.Add($_)
} finally {
    try { & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $sandbox }
    catch { $failures.Add($_) }
}
if ($failures.Count -eq 1) { throw $failures[0] }
if ($failures.Count -gt 1) {
    throw [AggregateException]::new('Installed Windows smoke test or cleanup failed.',
        [Exception[]]@($failures | ForEach-Object Exception))
}
Write-Output 'Verified Windows native tests, per-user installation, installed Bridge TUN and uninstall with workspace retention.'
