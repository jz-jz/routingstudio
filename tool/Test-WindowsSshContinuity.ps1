<#
.SYNOPSIS
使用 Windows OpenSSH 验收直连或回环 HTTP CONNECT 的 SSH 连续性。
.DESCRIPTION
使用调用者预先信任的 known_hosts 和指定密钥。远端需要 POSIX sh、sha256sum、
dd 与 /dev/zero。单个 SSH 会话完成认证、至少 90 秒无保活空闲、随机挑战、
双向各 1 MiB 的 SHA256 验证及正常 EOF。只返回含阶段、耗时和错误分类的结果对象。
.EXAMPLE
.\tool\Test-WindowsSshContinuity.ps1 -Host $sshHost -User $sshUser -IdentityFile $identityFile -EntryPort 0
.EXAMPLE
.\tool\Test-WindowsSshContinuity.ps1 -Host $sshHost -User $sshUser -IdentityFile $identityFile -EntryPort $httpPort
#>
#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][Alias('Host')]
    [ValidatePattern('\A(?:[A-Za-z0-9][A-Za-z0-9.-]*|[0-9A-Fa-f]*:[0-9A-Fa-f:.]+)\z')]
    [string] $SshHost,
    [Parameter(Mandatory)][ValidatePattern('\A[^\s\p{C}]+\z')][string] $User,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string] $IdentityFile,
    [ValidateNotNullOrEmpty()][string] $KnownHostsFile,
    [ValidateRange(1, 65535)][int] $Port = 22,
    [ValidateRange(0, 65535)][int] $EntryPort = 0,
    [ValidateRange(90, 3600)][int] $IdleSeconds = 90,
    [ValidateRange(1, 300)][int] $PhaseTimeoutSeconds = 30,
    [scriptblock] $OnIdle,
    [switch] $VerifyFixtureReverseForward
)

$ErrorActionPreference = 'Stop'
$result = [pscustomobject][ordered]@{
    Success = $false
    Mode = if ($EntryPort -eq 0) { 'Direct' } else { 'HttpConnect' }
    Phase = 'Setup'
    ErrorCode = $null
    ProxyHttpStatus = $null
    ConnectSeconds = $null
    SshBannerSeconds = $null
    AuthenticationSeconds = $null
    RequestedIdleSeconds = $IdleSeconds
    ObservedIdleSeconds = $null
    ChallengeVerified = $false
    UploadBytesVerified = 0
    DownloadBytesVerified = 0
    EofVerified = $false
    ExitCode = $null
    ElapsedSeconds = $null
}

if ($VerifyFixtureReverseForward) {
    if ($env:CI -cne 'true' -or $env:GITHUB_ACTIONS -cne 'true' -or
        $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows') {
        throw '回环反向转发验收仅在隔离 Windows runner 的 SSH fixture 中运行。'
    }
    $result | Add-Member -NotePropertyMembers @{
        ReverseForwardVerified = $false
        ReverseForwardReleased = $false
    }
}

$ssh = Join-Path $env:SystemRoot 'System32\OpenSSH\ssh.exe'
if (![IO.File]::Exists($ssh)) {
    $result.ErrorCode = 'WindowsOpenSshUnavailable'
    return $result
}
$identityPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($IdentityFile)
if (![IO.File]::Exists($identityPath)) {
    $result.ErrorCode = 'IdentityFileUnavailable'
    return $result
}
if ($KnownHostsFile) {
    $knownHostsPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($KnownHostsFile)
    if (![IO.File]::Exists($knownHostsPath)) {
        $result.ErrorCode = 'KnownHostsFileUnavailable'
        return $result
    }
}

$observed = @{
    ErrorRead = $null
    ConnectedAt = $null
    BannerAt = $null
    AuthenticatedAt = $null
    DiagnosticCode = $null
    ReversePort = 0
}

function Read-SshDiagnostics {
    while ($observed.ErrorRead -and $observed.ErrorRead.IsCompleted) {
        $line = $observed.ErrorRead.GetAwaiter().GetResult()
        if ($null -eq $line) {
            $observed.ErrorRead = $null
            return
        }
        $observed.ErrorRead = $process.StandardError.ReadLineAsync()
        # 只提取阶段和固定错误码，认证行及原始错误文本不会进入结果或日志。
        switch -Regex ($line) {
            '^debug1: Connection established\.$' {
                $observed.ConnectedAt = $clock.Elapsed.TotalSeconds
            }
            '^RS_SSH_PROXY_CONNECTED (2[0-9]{2})$' {
                $observed.ConnectedAt = $clock.Elapsed.TotalSeconds
                $result.ProxyHttpStatus = [int]$Matches[1]
            }
            '^debug1: Remote protocol version ' {
                $observed.BannerAt = $clock.Elapsed.TotalSeconds
            }
            '^Authenticated to .+ using |^debug1: Authentication succeeded' {
                $observed.AuthenticatedAt = $clock.Elapsed.TotalSeconds
            }
            '^Allocated port ([0-9]{1,5}) for remote forward ' {
                if ([int]$Matches[1] -le 65535) { $observed.ReversePort = [int]$Matches[1] }
            }
            'remote port forwarding failed' { $observed.DiagnosticCode = 'ReverseForwardDenied' }
            '^RS_SSH_PROXY_FAILURE (Proxy[A-Za-z]+)(?: ([1-5][0-9]{2}))?$' {
                $observed.DiagnosticCode = $Matches[1]
                if ($Matches[2]) { $result.ProxyHttpStatus = [int]$Matches[2] }
            }
            'Host key verification failed|REMOTE HOST IDENTIFICATION HAS CHANGED|No .+ host key is known' {
                $observed.DiagnosticCode = 'HostKeyVerificationFailed'
            }
            '^(?!debug[0-9]:).*Permission denied \(' {
                $observed.DiagnosticCode = 'AuthenticationDenied'
            }
            'Could not resolve hostname' { $observed.DiagnosticCode = 'HostResolutionFailed' }
            'Connection refused' { $observed.DiagnosticCode = 'ConnectionRefused' }
            'Connection reset' { $observed.DiagnosticCode = 'ConnectionReset' }
            'Connection aborted|Software caused connection abort' { $observed.DiagnosticCode = 'ConnectionAborted' }
            'Connection timed out|Operation timed out' { $observed.DiagnosticCode = 'ConnectionTimeout' }
            'No route to host|Network is unreachable' { $observed.DiagnosticCode = 'NetworkUnreachable' }
            'no matching .+ found|Bad packet length|Corrupted MAC|message authentication code incorrect' {
                $observed.DiagnosticCode = 'SshTransportError'
            }
        }
    }
}

function Wait-SshOperation {
    param(
        [Parameter(Mandatory)][Threading.Tasks.Task] $Operation,
        [int] $Seconds = $PhaseTimeoutSeconds,
        [switch] $AllowTimeout
    )
    $deadline = $clock.Elapsed.TotalSeconds + $Seconds
    while ($true) {
        Read-SshDiagnostics
        if ($Operation.IsCompleted) { return $true }
        $remaining = [int][Math]::Ceiling(($deadline - $clock.Elapsed.TotalSeconds) * 1000)
        if ($remaining -le 0) {
            if ($AllowTimeout) { return $false }
            throw [TimeoutException]::new()
        }

        $waiting = [Threading.Tasks.Task[]]@($Operation)
        if ($observed.ErrorRead) { $waiting += $observed.ErrorRead }
        $null = [Threading.Tasks.Task]::WaitAny($waiting, $remaining)
    }
}

# 先等待挑战，再用 stdin 的 EOF 分隔上传数据。远端先回复上传摘要，再下发定长数据。
$remoteScript = @'
if ! command -v sha256sum >/dev/null 2>&1 ||
   ! command -v dd >/dev/null 2>&1 ||
   ! test -r /dev/zero; then
    printf "RS_SSH_MISSING_TOOLS\n"
    exit 69
fi
printf "RS_SSH_READY\n"
IFS= read -r challenge || exit 74
printf "RS_SSH_REPLY %s\n" "$challenge"
sha256sum -b || exit 74
exec dd if=/dev/zero bs=65536 count=16 2>/dev/null
'@

$start = [Diagnostics.ProcessStartInfo]::new($ssh)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
$start.StandardInputEncoding = [Text.Encoding]::ASCII
# Latin-1 保留每个字节值，让同一个读取器解析控制行和二进制下载。
$start.StandardOutputEncoding = [Text.Encoding]::Latin1
$start.StandardErrorEncoding = [Text.Encoding]::UTF8
foreach ($argument in @(
    '-v', '-T', '-F', 'NUL', '-i', $identityPath, '-l', $User, '-p', [string]$Port,
    '-o', 'IdentitiesOnly=yes', '-o', 'BatchMode=yes', '-o', 'StrictHostKeyChecking=yes',
    '-o', 'UpdateHostKeys=no', '-o', 'ConnectionAttempts=1', '-o', "ConnectTimeout=$PhaseTimeoutSeconds",
    '-o', 'ServerAliveInterval=0', '-o', 'TCPKeepAlive=no', '-o', 'Compression=no'
)) {
    $start.ArgumentList.Add($argument)
}
if ($KnownHostsFile) {
    $start.ArgumentList.Add('-o')
    $start.ArgumentList.Add('UserKnownHostsFile="' + $knownHostsPath.Replace('\', '/').Replace('%', '%%') + '"')
    $start.ArgumentList.Add('-o')
    $start.ArgumentList.Add('GlobalKnownHostsFile=none')
}
if ($EntryPort -gt 0) {
    $pwshPath = (Join-Path $PSHOME 'pwsh.exe').Replace('%', '%%')
    $proxyPath = (Join-Path $PSScriptRoot 'Connect-SshProxy.ps1').Replace('%', '%%')
    $proxy = '"' + $pwshPath + '" -NoLogo -NoProfile -NonInteractive -File "' + $proxyPath +
        '" -EntryPort ' + $EntryPort + ' -Destination %h -Port %p -TimeoutSeconds ' + $PhaseTimeoutSeconds
    $start.ArgumentList.Add('-o')
    $start.ArgumentList.Add('ProxyCommand=' + $proxy)
}
$start.ArgumentList.Add('--')
$start.ArgumentList.Add($SshHost)
$start.ArgumentList.Add("sh -c '$($remoteScript.Replace("`r`n", "`n"))'")

$stage = Join-Path (Split-Path -Parent $PSScriptRoot) ('build/.tmp/ssh-continuity-' + [Guid]::NewGuid().ToString('N'))
$process = $null
$reverseListener = $null
$clock = [Diagnostics.Stopwatch]::new()
try {
    $null = New-Item -ItemType Directory -Path $stage
    if ($VerifyFixtureReverseForward) {
        $reverseListener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
        $reverseListener.Start()
        $start.ArgumentList.Insert(0, "127.0.0.1:0:127.0.0.1:$($reverseListener.LocalEndpoint.Port)")
        $start.ArgumentList.Insert(0, '-R')
        $start.ArgumentList.Insert(0, 'ExitOnForwardFailure=yes')
        $start.ArgumentList.Insert(0, '-o')
    }
    $result.Phase = 'Connect'
    $clock.Start()
    $process = [Diagnostics.Process]::Start($start)
    $observed.ErrorRead = $process.StandardError.ReadLineAsync()
    $stdin = $process.StandardInput.BaseStream
    $stdout = $process.StandardOutput

    $read = $stdout.ReadLineAsync()
    $null = Wait-SshOperation $read
    $line = $read.GetAwaiter().GetResult()
    if ($null -eq $line) {
        $result.ErrorCode = 'ConnectionClosed'
        return $result
    }
    $result.Phase = 'RemoteReady'
    if ($line -cne 'RS_SSH_READY') {
        $result.ErrorCode = if ($line -ceq 'RS_SSH_MISSING_TOOLS') { 'RemoteToolsUnavailable' }
                            else { 'UnexpectedRemoteOutput' }
        return $result
    }

    $result.Phase = 'Idle'
    $idleStart = $clock.Elapsed.TotalSeconds
    $read = $stdout.ReadLineAsync()
    if ($OnIdle) { $null = & $OnIdle }
    $idleInterrupted = Wait-SshOperation $read -Seconds $IdleSeconds -AllowTimeout
    $result.ObservedIdleSeconds = [Math]::Round($clock.Elapsed.TotalSeconds - $idleStart, 3)
    if ($idleInterrupted) {
        $result.ErrorCode = if ($null -eq $read.GetAwaiter().GetResult()) { 'ConnectionClosed' }
                            else { 'UnexpectedRemoteOutput' }
        return $result
    }
    if ($VerifyFixtureReverseForward) {
        $result.Phase = 'ReverseForward'
        if (!$observed.ReversePort) {
            $result.ErrorCode = 'ReverseForwardNotConfirmed'
            return $result
        }
        $outside = [Net.Sockets.TcpClient]::new()
        $inside = $null
        try {
            $dial = $outside.ConnectAsync([Net.IPAddress]::Loopback, $observed.ReversePort)
            $null = Wait-SshOperation $dial -Seconds 5
            $null = $dial.GetAwaiter().GetResult()
            $accept = $reverseListener.AcceptTcpClientAsync()
            $null = Wait-SshOperation $accept -Seconds 5
            $inside = $accept.GetAwaiter().GetResult()
            foreach ($path in @(@($outside, $inside), @($inside, $outside))) {
                $nonce = [Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
                $sent = $path[0].GetStream().WriteAsync($nonce, 0, $nonce.Length)
                $null = Wait-SshOperation $sent -Seconds 5
                $null = $sent.GetAwaiter().GetResult()
                $received = [byte[]]::new($nonce.Length)
                $receive = $path[1].GetStream().ReadExactlyAsync(
                    $received, 0, $received.Length, [Threading.CancellationToken]::None).AsTask()
                $null = Wait-SshOperation $receive -Seconds 5
                $null = $receive.GetAwaiter().GetResult()
                if ([Convert]::ToHexString($nonce) -cne [Convert]::ToHexString($received)) {
                    $result.ErrorCode = 'ReverseForwardChallengeMismatch'
                    return $result
                }
            }
        } finally {
            if ($inside) { $inside.Dispose() }
            $outside.Dispose()
        }
        $result.ReverseForwardVerified = $true
    }
    $result.Phase = 'Challenge'
    $challenge = [Guid]::NewGuid().ToString('N')
    $challengeBytes = [Text.Encoding]::ASCII.GetBytes($challenge + "`n")
    $write = $stdin.WriteAsync($challengeBytes, 0, $challengeBytes.Length)
    $null = Wait-SshOperation $write
    $null = $write.GetAwaiter().GetResult()
    $flush = $stdin.FlushAsync()
    $null = Wait-SshOperation $flush
    $null = $flush.GetAwaiter().GetResult()
    $null = Wait-SshOperation $read
    $line = $read.GetAwaiter().GetResult()
    if ($line -cne "RS_SSH_REPLY $challenge") {
        $result.ErrorCode = if ($null -eq $line) { 'ConnectionClosed' } else { 'ChallengeMismatch' }
        return $result
    }
    $result.ChallengeVerified = $true

    $result.Phase = 'Upload'
    $payloadSize = 1MB
    $upload = [Security.Cryptography.RandomNumberGenerator]::GetBytes($payloadSize)
    $uploadHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($upload))
    $write = $stdin.WriteAsync($upload, 0, $upload.Length)
    $null = Wait-SshOperation $write
    $null = $write.GetAwaiter().GetResult()
    $process.StandardInput.Close()
    $read = $stdout.ReadLineAsync()
    $null = Wait-SshOperation $read
    $line = $read.GetAwaiter().GetResult()
    if ($null -eq $line -or $line -notmatch '\A([a-fA-F0-9]{64})[ \t]+\*?-\z' -or $Matches[1] -ne $uploadHash) {
        $result.ErrorCode = if ($null -eq $line) { 'ConnectionClosed' } else { 'UploadHashMismatch' }
        return $result
    }
    $result.UploadBytesVerified = $payloadSize

    $result.Phase = 'Download'
    $download = [char[]]::new($payloadSize)
    $read = $stdout.ReadBlockAsync($download, 0, $download.Length)
    $null = Wait-SshOperation $read
    if ($read.GetAwaiter().GetResult() -ne $payloadSize) {
        $result.ErrorCode = 'DownloadTruncated'
        return $result
    }
    $downloadHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::Latin1.GetBytes($download)))
    $expectedHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]::new($payloadSize)))
    if ($downloadHash -cne $expectedHash) {
        $result.ErrorCode = 'DownloadHashMismatch'
        return $result
    }
    $result.DownloadBytesVerified = $payloadSize

    $result.Phase = 'Eof'
    $read = $stdout.ReadAsync([char[]]::new(1), 0, 1)
    $null = Wait-SshOperation $read
    if ($read.GetAwaiter().GetResult() -ne 0) {
        $result.ErrorCode = 'UnexpectedTrailingOutput'
        return $result
    }
    $result.EofVerified = $true
    $null = Wait-SshOperation ($process.WaitForExitAsync())
    $result.ExitCode = $process.ExitCode
    if ($result.ExitCode -ne 0) {
        $result.ErrorCode = 'SshExitFailure'
        return $result
    }
    if ($VerifyFixtureReverseForward) {
        $result.Phase = 'ReverseForwardRelease'
        $releasedAt = $clock.Elapsed.TotalSeconds + 8
        $network = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties()
        while ($network.GetActiveTcpListeners() | Where-Object {
                $_.Address.Equals([Net.IPAddress]::Loopback) -and $_.Port -eq $observed.ReversePort
            }) {
            if ($clock.Elapsed.TotalSeconds -ge $releasedAt) {
                $result.ErrorCode = 'ReverseForwardPortStillBound'
                return $result
            }
            Start-Sleep -Milliseconds 100
        }
        $result.ReverseForwardReleased = $true
    }
    $result.Phase = 'Complete'
    $result.Success = $true
    return $result
} catch [TimeoutException] {
    $result.ErrorCode = 'PhaseTimeout'
    return $result
} catch [IO.IOException] {
    $result.ErrorCode = 'ConnectionIoError'
    return $result
} catch [ComponentModel.Win32Exception] {
    $result.ErrorCode = 'SshStartFailed'
    return $result
} finally {
    try {
        if ($reverseListener) { $reverseListener.Stop() }
        if ($process) {
            # stdout 先关闭时让 ssh 写完最终诊断和退出码，再结束仍在运行的子进程。
            if (!$process.WaitForExit(1000)) {
                if (!$process.HasExited) { $process.Kill($true) }
                $null = $process.WaitForExit(3000)
            } elseif ($null -eq $result.ExitCode) {
                $result.ExitCode = $process.ExitCode
            }
            Read-SshDiagnostics
            $process.Dispose()
        }
        if ($null -ne $observed.ConnectedAt) {
            $result.ConnectSeconds = [Math]::Round($observed.ConnectedAt, 3)
            if ($null -ne $observed.BannerAt) {
                $result.SshBannerSeconds = [Math]::Round($observed.BannerAt - $observed.ConnectedAt, 3)
            }
        }
        if ($null -ne $observed.AuthenticatedAt -and $null -ne $observed.ConnectedAt) {
            $result.AuthenticationSeconds = [Math]::Round($observed.AuthenticatedAt - $observed.ConnectedAt, 3)
        }
        if ($result.Phase -eq 'Connect' -and $null -ne $observed.ConnectedAt) {
            $result.Phase = if ($null -ne $observed.AuthenticatedAt) { 'RemoteReady' }
                            elseif ($null -ne $observed.BannerAt) { 'Authenticate' }
                            else { 'Handshake' }
        }
        if ($observed.DiagnosticCode -and $result.ErrorCode -in @(
                'ConnectionClosed', 'ConnectionIoError', 'PhaseTimeout', 'DownloadTruncated', 'SshExitFailure'
            )) {
            $result.ErrorCode = $observed.DiagnosticCode
        }
        $result.ElapsedSeconds = [Math]::Round($clock.Elapsed.TotalSeconds, 3)
        if (Test-Path -LiteralPath $stage) {
            $result | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $stage 'result.json') -Encoding UTF8
        }
    } finally {
        & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $stage
    }
}
