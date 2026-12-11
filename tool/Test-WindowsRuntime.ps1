#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string] $Bridge,
    [Parameter(Mandatory)][string] $Application
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$exe = (Get-Item -LiteralPath $Bridge).FullName
$ui = (Get-Item -LiteralPath $Application).FullName
$stage = Join-Path $repo ('build/.tmp/runtime-ipc-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($stage)
$state = Join-Path $stage 'workspace.json'
$appData = Join-Path $stage 'roaming'
$utf8 = [Text.UTF8Encoding]::new($false)
$clients = [Collections.Generic.List[Diagnostics.Process]]::new()
$hostProcess = $null
$hostExpectedPath = $exe
$started = [DateTime]::UtcNow
function Open-Client([string] $Executable = $exe) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    $start.StandardInputEncoding = $start.StandardOutputEncoding = $utf8
    $start.Environment['APPDATA'] = $appData
    $start.ArgumentList.Add('--attach')
    $start.ArgumentList.Add($state)
    $process = [Diagnostics.Process]::Start($start)
    $clients.Add($process)
    $process
}
function Send-Command($Client, [string] $Command, [hashtable] $InputArguments = @{}) {
    $requestFields = @{id=1;command=$Command}
    foreach ($key in $InputArguments.Keys) { $requestFields[$key] = $InputArguments[$key] }
    $request = $requestFields | ConvertTo-Json -Compress
    $Client.StandardInput.WriteLine($request)
    $line = $Client.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(20)).GetAwaiter().GetResult()
    if (!$line) { throw 'IPC 没有返回应答。' }
    $answer = $line | ConvertFrom-Json
    if ($answer.error) { throw 'IPC 命令未通过。' }
    $answer.state
}
function Wait-State($Client, [scriptblock] $Condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds(10)
    do {
        $snapshot = Send-Command $Client 'state'
        if (& $Condition $snapshot) { return $snapshot }
        Start-Sleep -Milliseconds 25
    } while ([DateTime]::UtcNow -lt $deadline)
    throw '隔离 manual 工作区没有完成预期状态转换。'
}
try {
    $clash = [IO.Directory]::CreateDirectory((Join-Path $appData 'io.github.clash-verge-rev.clash-verge-rev')).FullName
    $profile = Join-Path $clash 'clash-verge.yaml'
    $rules = Join-Path $stage 'rules.json'
    [IO.File]::WriteAllText($profile, "rules:`n  - MATCH,DIRECT`n", $utf8)
    $oldHash = [Convert]::ToBase64String([Convert]::FromHexString((Get-FileHash -LiteralPath $profile).Hash))
    [IO.File]::AppendAllText($profile, "log-level: warning`n", $utf8)
    [IO.File]::WriteAllText((Join-Path $clash 'profiles.yaml'), "current: runtime-check`nitems:`n  - uid: runtime-check`n    type: local`n", $utf8)
    $vpnPolicy = 'UniVPN · gateway.example:443 · 0123456789AB'
    [IO.File]::WriteAllText($rules, (@(
        @{Kind=0; Target='curl.exe'; Port=''; Policy='DIRECT'; Enabled=$true}
        @{Kind=0; Target='pwsh.exe'; Port=''; Policy='REJECT'; Enabled=$true}
        @{Kind=1; Target='office.example'; Port=''; Policy=$vpnPolicy; Enabled=$true}
    ) | ConvertTo-Json -Compress), $utf8)
    [IO.File]::WriteAllText($state, (@{
        Applications=@{}; CaptureMode='manual'; AutomaticUpdate=$false; UniVpnAutoImport=$false
        ProfilePath=$profile; ProfileFingerprint=$oldHash; RulesPath=$rules
        UniVpnGateways=@(@{Host='gateway.example'; Port=443; PolicyId='0123456789AB'})
    } | ConvertTo-Json -Depth 4 -Compress), $utf8)
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $first = Open-Client
    $initial = Send-Command $first 'state'
    $elapsed = $clock.ElapsedMilliseconds
    if ($initial.capture.mode -cne 'manual' -or !$initial.runtime.persistent) { throw '测试未使用显式 manual 常驻宿主。' }
    $hostProcess = [Diagnostics.Process]::GetProcessById([int]$initial.runtime.hostProcessId)
    $null = $hostProcess.SafeHandle
    $first.StandardInput.Close()
    if (!$first.WaitForExit(5000) -or $first.ExitCode -ne 0 -or $hostProcess.HasExited) { throw '分离界面错误地结束了宿主。' }
    $second = Open-Client
    $reattached = Send-Command $second 'state'
    if ($reattached.runtime.hostProcessId -ne $hostProcess.Id) { throw '重新接入未复用原宿主。' }
    $null = Send-Command $second 'completeUpdateStartup'
    $blocked = Wait-State $second { param($s) !$s.busy -and !$s.discovering }
    if ($blocked.canStart -or !$blocked.issue -or !$blocked.detectedClash) {
        throw '旧版指纹不匹配时应等待确认，并可预览检测到的配置。'
    }
    $preview = Send-Command $second 'importClash'
    if (!$preview.clashImportPreview -or $preview.clashImportPreview.outlets -ne 0) {
        throw '自动预览应保留工作区的 UniVPN 规则，出口数量只统计 Clash 配置。'
    }
    [IO.File]::AppendAllText($profile, "# 预览期间仅重写了文件注释。`n", $utf8)
    $confirmed = Send-Command $second 'confirmClashImport'
    if (!$confirmed.canStart -or @($confirmed.rules | Where-Object policy -CEQ $vpnPolicy).Count -ne 1) {
        throw '确认导入后应保留原 UniVPN 规则并恢复启动。'
    }
    $null = Send-Command $second 'start'
    $null = Wait-State $second { param($s) $s.running -and !$s.busy }
    $null = Send-Command $second 'checkApplicationRoutes'
    $diagnosed = Wait-State $second { param($s) !$s.checkingApplicationRoute -and @($s.applicationRoutes).Count -eq 2 }
    if (@($diagnosed.applicationRoutes | Where-Object { $_.activePort -le 0 -or $_.captureMode -cne 'manual' }).Count) {
        throw '全部应用诊断没有返回各自的真实活动入口。'
    }
    if (@($diagnosed.applicationRoutes.application) -cnotcontains 'curl.exe' -or
        @($diagnosed.applicationRoutes.application) -cnotcontains 'pwsh.exe') {
        throw '全部应用诊断漏掉了某个应用。'
    }
    $null = Send-Command $second 'diagnoseApplicationRoute' @{index=1}
    $selected = Wait-State $second {
        param($s) !$s.checkingApplicationRoute -and $s.applicationRouteDiagnosis.application -ceq 'pwsh.exe'
    }
    if ($selected.applicationRouteDiagnosis.policy -cne 'REJECT') { throw '单条检查使用了其他应用的规则。' }
    $null = Send-Command $second 'stop'
    $null = Wait-State $second { param($s) !$s.running -and !$s.busy -and $s.canStart -and !$s.recoveryIssue }
    $closed = Send-Command $second 'closeRuntime'
    $second.StandardInput.Close()
    $clientExited = $second.WaitForExit(35000)
    $hostExited = $hostProcess.WaitForExit(5000)
    if (!$clientExited -or !$hostExited -or $second.ExitCode -ne 0 -or $hostProcess.ExitCode -ne 0) {
        $clientCode = if ($clientExited) { $second.ExitCode } else { 'running' }
        $hostCode = if ($hostExited) { $hostProcess.ExitCode } else { 'running' }
        throw "确认停止后 IPC 或宿主未正常退出：proxy=$clientCode，host=$hostCode。"
    }
    Write-Output "PASS 常驻 IPC：首个状态 ${elapsed}ms；界面分离、原宿主重接和确认停止均通过；manual 模式，未修改系统网络。"
    Write-Output 'PASS 最终自包含宿主：启动、全部应用检查、各自活动入口、单条诊断和停止后可重启；未启用 TUN。'
    Write-Output 'PASS Clash 自动预览及重新确认：保留 UniVPN 规则，预览期间仅改注释仍可确认，并能启动 manual 入口。'

    # 使用真实构建二进制的两套受管运行目录，核验重开后宿主的实际模块路径。
    $hostProcess.Dispose()
    $hostProcess = $null
    $runtimeRoot = Join-Path $stage 'application'
    $stableBridge = Join-Path $runtimeRoot 'bridge'
    $candidate = Join-Path $runtimeRoot '.runtime/versions/3.8.1-0123456789ABCDEF'
    foreach ($directory in @($stableBridge, (Join-Path $candidate 'bridge'))) {
        $null = [IO.Directory]::CreateDirectory($directory)
        foreach ($inputFile in Get-ChildItem -LiteralPath (Split-Path -Parent $exe) -Force) {
            if ($inputFile.Name -eq 'workspace') { continue }
            Copy-Item -LiteralPath $inputFile.FullName -Destination $directory -Recurse
        }
    }
    Copy-Item -LiteralPath $ui -Destination (Join-Path $runtimeRoot 'RoutingStudio.exe')
    Copy-Item -LiteralPath $ui -Destination (Join-Path $candidate 'RoutingStudio.exe')
    [IO.File]::WriteAllText((Join-Path $runtimeRoot '.runtime/current-ui.txt'),
        '3.8.1-0123456789ABCDEF', $utf8)
    $hostExpectedPath = Join-Path $candidate 'bridge/RoutingBridge.exe'
    [IO.File]::AppendAllText($profile, "mixed-port: 7899`n", $utf8)
    $restarted = Open-Client (Join-Path $stableBridge 'RoutingBridge.exe')
    $snapshot = Send-Command $restarted 'state'
    $hostProcess = [Diagnostics.Process]::GetProcessById([int]$snapshot.runtime.hostProcessId)
    $null = $hostProcess.SafeHandle
    if ($hostProcess.MainModule.FileName -ine $hostExpectedPath -or
        $snapshot.capture.mode -cne 'manual') {
        throw '维护重开未启动指针目录的真正新版宿主。'
    }
    $null = Send-Command $restarted 'completeUpdateStartup'
    $confirmed = Wait-State $restarted { param($s) !$s.busy }
    if (!$confirmed.canStart) { throw '仅 Clash 监听端口变化后，重开应保留已确认的配置。' }
    $null = Send-Command $restarted 'closeRuntime'
    $restarted.StandardInput.Close()
    if (!$restarted.WaitForExit(15000) -or $restarted.ExitCode -ne 0 -or
        !$hostProcess.WaitForExit(5000) -or $hostProcess.ExitCode -ne 0) {
        throw '新版宿主未完成真实退出。'
    }
    Write-Output 'PASS 维护重开：稳定入口启动受管新版 RoutingBridge.exe，保留原 manual 工作区并完成正常退出。'
} finally {
    foreach ($client in $clients) {
        if (!$client.HasExited) { $client.Kill($true); $null = $client.WaitForExit(3000) }
        $client.Dispose()
    }
    if ($hostProcess) {
        if (!$hostProcess.HasExited -and $hostProcess.StartTime.ToUniversalTime() -ge $started -and
            $hostProcess.MainModule.FileName -ieq $hostExpectedPath) {
            $hostProcess.Kill($true)
            $null = $hostProcess.WaitForExit(3000)
        }
        $hostProcess.Dispose()
    }
    & (Join-Path $repo 'tool/Recycle-BuildStage.ps1') -Path $stage
}
