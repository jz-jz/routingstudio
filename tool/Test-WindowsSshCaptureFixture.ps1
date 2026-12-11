#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ipaddress] $PhysicalAddress,
    [ipaddress] $SyntheticHost = '198.51.100.83',
    [ValidateRange(1, 65535)][int] $SyntheticPort = 47283
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Start-FixtureProcess {
    param([string] $Executable, [string[]] $Arguments)
    $start = [Diagnostics.ProcessStartInfo]::new($Executable)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardError = $start.RedirectStandardOutput = $true
    # OpenSSH 子进程的临时文件也只允许落在本轮目录。
    $start.Environment['TEMP'] = $stage
    $start.Environment['TMP'] = $stage
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    return [Diagnostics.Process]::Start($start)
}

function Stop-FixtureProcess {
    param([Diagnostics.Process] $Process)
    if ($null -eq $Process) { return }
    try {
        if (!$Process.HasExited) { $Process.Kill($true) }
        if (!$Process.WaitForExit(5000)) { throw 'Process stop timed out.' }
    } finally {
        $Process.Dispose()
    }
}

function Invoke-FixtureSetup {
    param([string] $Executable, [string[]] $Arguments)
    $child = Start-FixtureProcess $Executable $Arguments
    try {
        # 初始化输出直接丢弃。父进程仅收到清洗后的阶段错误。
        $stdout = $child.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null)
        $stderr = $child.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        if (!$child.WaitForExit(10000) -or $child.ExitCode -ne 0) {
            throw 'Setup command failed.'
        }
        $null = [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($stdout, $stderr), 5000)
    } finally {
        Stop-FixtureProcess $child
    }
}

$stage = $null
$sshd = $null
$sshdOutput = $null
$relay = $null
$failure = $null
$failureType = $null
$ready = $false
$exitCode = 0
$phase = 'RunnerGuard'
try {
    if (!$IsWindows -or $env:CI -cne 'true' -or $env:GITHUB_ACTIONS -cne 'true' -or
        $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
        [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
        throw [PlatformNotSupportedException]::new('SSH fixture requires a GitHub-hosted Windows x64 runner.')
    }
    if ($PhysicalAddress.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or
        $SyntheticHost.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or
        $PhysicalAddress.Equals([ipaddress]::Any) -or [ipaddress]::IsLoopback($PhysicalAddress) -or
        $SyntheticHost.Equals([ipaddress]::Any) -or [ipaddress]::IsLoopback($SyntheticHost) -or
        $PhysicalAddress.Equals($SyntheticHost)) {
        throw [ArgumentException]::new('SSH fixture requires distinct physical and synthetic IPv4 addresses.')
    }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        if ($identity.IsSystem -or !$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw [UnauthorizedAccessException]::new('SSH fixture requires the elevated, non-SYSTEM runner account.')
        }
        $runnerSid = $identity.User
        $runnerUser = $identity.Name.Split('\')[-1].ToLowerInvariant()
        if ($runnerUser -notmatch '\A[a-z0-9_.-]+\z') {
            throw 'SSH fixture could not identify the local runner account.'
        }
    } finally {
        $identity.Dispose()
    }

    $phase = 'Stage'
    # 解包和生成密钥前先限制目录 ACL，继承给全部临时文件。
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner($runnerSid)
    foreach ($sid in @($runnerSid, [Security.Principal.SecurityIdentifier]::new('S-1-5-18'),
            [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $sid, 'FullControl', 'ContainerInherit, ObjectInherit', 'None', 'Allow'))
    }
    $stagePath = Join-Path (Split-Path -Parent $PSScriptRoot) ('build/.tmp/ssh-capture-' + [guid]::NewGuid().ToString('N'))
    $stage = (New-Item -ItemType Directory -Path $stagePath).FullName
    Set-Acl -LiteralPath $stage -AclObject $acl

    $phase = 'Download'
    $archive = Join-Path $stage 'OpenSSH-Win64.zip'
    $url = 'https://github.com/PowerShell/Win32-OpenSSH/releases/download/10.4.0.0p1-Preview/OpenSSH-Win64.zip'
    Invoke-WebRequest -Uri $url -OutFile $archive -TimeoutSec 60
    $phase = 'VerifyArchive'
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine
        'b67ff8becd203502190ec42ac7787c24c2cd3325ed7700485fe7a1c83d2a7957') {
        throw 'OpenSSH fixture archive hash mismatch.'
    }
    Expand-Archive -LiteralPath $archive -DestinationPath $stage
    $bin = Join-Path $stage 'OpenSSH-Win64'
    $keygen = Join-Path $bin 'ssh-keygen.exe'
    $server = Join-Path $bin 'sshd.exe'
    $hostKey = Join-Path $stage 'host_ed25519'
    $clientKey = Join-Path $stage 'client_ed25519'
    $authorized = Join-Path $stage 'authorized_keys'
    $knownHosts = Join-Path $stage 'known_hosts'
    $authority = "${SyntheticHost}:$SyntheticPort"

    $phase = 'CreateKeys'
    Invoke-FixtureSetup $keygen @('-q', '-t', 'ed25519', '-N', '', '-C', 'fixture-host', '-f', $hostKey)
    Invoke-FixtureSetup $keygen @('-q', '-t', 'ed25519', '-N', '', '-C', 'fixture-client', '-f', $clientKey)
    $clientPublic = [IO.File]::ReadAllText($clientKey + '.pub').Trim()
    $hostPublic = [IO.File]::ReadAllText($hostKey + '.pub').Trim()
    # 本轮密钥只开放回环反向转发，其他授权限制由 restrict 和 sshd 配置保留。
    $clientOptions = 'restrict,port-forwarding,permitlisten="127.0.0.1:*"'
    Set-Content -LiteralPath $authorized -Value "$clientOptions $clientPublic" -Encoding ascii
    $hostName = if ($SyntheticPort -eq 22) { "$SyntheticHost" } else { "[$SyntheticHost]:$SyntheticPort" }
    Set-Content -LiteralPath $knownHosts -Value "$hostName $hostPublic" -Encoding ascii

    $phase = 'LocateGitBash'
    $git = (Get-Command git.exe -CommandType Application -TotalCount 1).Source
    # 只沿已选 Git 的目录向上查找，用同一目录中的 Git 启动器和 Bash 确认安装根。
    $bash = $null
    for ($directory = [IO.FileInfo]::new($git).Directory; $null -ne $directory; $directory = $directory.Parent) {
        $candidate = Join-Path $directory.FullName 'bin\bash.exe'
        if ([IO.File]::Exists((Join-Path $directory.FullName 'cmd\git.exe')) -and [IO.File]::Exists($candidate)) {
            $bash = $candidate
            break
        }
    }
    if (!$bash) {
        throw [IO.DirectoryNotFoundException]::new('Git for Windows root was not found above the selected Git.')
    }
    $phase = 'ConfigureShell'
    $probe = Join-Path $stage 'continuity.sh'
    $wrapper = Join-Path $stage 'continuity.cmd'
    # 与客户端使用相同的探测协议，固定执行该脚本。
    $probeBody = @'
export PATH=/usr/bin:/bin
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
    [IO.File]::WriteAllText($probe, $probeBody.Replace("`r`n", "`n") + "`n")
    [IO.File]::WriteAllLines($wrapper, @(
        '@echo off'
        'set "BASH_ENV="'
        ('"' + $bash + '" --noprofile --norc "' + $probe.Replace('\', '/') + '"')
        'exit /b %ERRORLEVEL%'
    ))

    $phase = 'ConfigureSshd'
    # 取可用高端口。启动后还要核对监听进程就是本次 sshd。
    $reservation = [Net.Sockets.TcpListener]::new([ipaddress]::Loopback, 0)
    try {
        $reservation.Start()
        $sshdPort = $reservation.LocalEndpoint.Port
    } finally {
        $reservation.Stop()
    }
    $config = Join-Path $stage 'sshd_config'
    $pidFile = Join-Path $stage 'sshd.pid'
    @"
AddressFamily inet
ListenAddress 127.0.0.1
Port $sshdPort
HostKey "$($hostKey.Replace('\', '/'))"
AuthorizedKeysFile "$($authorized.Replace('\', '/'))"
PidFile "$($pidFile.Replace('\', '/'))"
StrictModes yes
AllowUsers $runnerUser
AuthenticationMethods publickey
PubkeyAuthentication yes
PasswordAuthentication no
KbdInteractiveAuthentication no
AllowTcpForwarding remote
PermitListen 127.0.0.1:*
GatewayPorts no
AllowAgentForwarding no
AllowStreamLocalForwarding no
X11Forwarding no
PermitTTY no
PermitUserRC no
TCPKeepAlive no
ClientAliveInterval 0
ForceCommand call "$wrapper"
"@ | Set-Content -LiteralPath $config -Encoding utf8NoBOM
    Invoke-FixtureSetup $server @('-t', '-e', '-f', $config)

    $phase = 'StartSshd'
    $sshd = Start-FixtureProcess $server @('-D', '-e', '-f', $config)
    $sshdOutput = [Threading.Tasks.Task]::WhenAll(
        $sshd.StandardOutput.BaseStream.CopyToAsync([IO.Stream]::Null),
        $sshd.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null))
    $readyDeadline = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        if ($sshd.HasExited -or $readyDeadline.Elapsed.TotalSeconds -ge 15) {
            throw 'Fixture sshd did not begin listening.'
        }
        $listener = Get-NetTCPConnection -LocalAddress '127.0.0.1' -LocalPort $sshdPort -State Listen `
            -OwningProcess $sshd.Id -ErrorAction SilentlyContinue
        if ($listener) { break }
        Start-Sleep -Milliseconds 100
    }

    $phase = 'StartRelay'
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public sealed class SshCaptureFixtureRelay : IDisposable
{
    public sealed class Direction
    {
        public string Stage { get; internal set; } = "Pending";
        public long Bytes { get; internal set; }
        public bool Eof { get; internal set; }
        public string ExceptionType { get; internal set; }
        public string SocketError { get; internal set; }
        public int? NativeErrorCode { get; internal set; }
    }

    private readonly TcpListener listener;
    private readonly CancellationTokenSource stop = new();
    private bool acknowledgedBackendReset;
    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
    public Task<bool> Completion { get; }
    public Direction Upload { get; } = new();
    public Direction Download { get; } = new();

    public SshCaptureFixtureRelay(IPAddress physical, string authority, int sshdPort)
    {
        listener = new TcpListener(physical, 0);
        listener.Start(1);
        Completion = RelayAsync(authority, sshdPort, stop.Token);
    }

    private async Task<bool> RelayAsync(string authority, int sshdPort, CancellationToken cancellation)
    {
        using var peer = await listener.AcceptTcpClientAsync(cancellation);
        using var inbound = peer.GetStream();
        using var sshd = new TcpClient(AddressFamily.InterNetwork);
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        handshake.CancelAfter(TimeSpan.FromSeconds(10));
        var header = new byte[4096];
        int length = 0;
        while (length < header.Length)
        {
            if (await inbound.ReadAsync(header.AsMemory(length, 1), handshake.Token) == 0)
                return false;
            length++;
            if (length < 4 || header[length - 4] != 13 || header[length - 3] != 10 ||
                header[length - 2] != 13 || header[length - 1] != 10) continue;
            break;
        }
        string request = Encoding.ASCII.GetString(header, 0, length);
        if (!request.EndsWith("\r\n\r\n", StringComparison.Ordinal) ||
            !request.StartsWith($"CONNECT {authority} HTTP/1.1\r\n", StringComparison.Ordinal))
        {
            await inbound.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), handshake.Token);
            return false;
        }

        await sshd.ConnectAsync(IPAddress.Loopback, sshdPort, handshake.Token);
        using var destination = sshd.GetStream();
        await inbound.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection Established\r\n\r\n"), handshake.Token);
        using var pipeStop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var upload = PumpAsync(inbound, destination, sshd.Client, Upload, pipeStop.Token);
        var download = PumpAsync(destination, inbound, peer.Client, Download, pipeStop.Token);
        // 半关闭阶段失败也给另一方向排空机会；只有读写故障才中止对方。
        var first = await Task.WhenAny(upload, download);
        if (first.IsFaulted && (first == upload ? Upload : Download).Stage != "Shutdown") pipeStop.Cancel();
        await Task.WhenAll(upload, download);
        return true;
    }

    private static async Task PumpAsync(Stream source, Stream target, Socket socket, Direction state,
        CancellationToken cancellation)
    {
        var buffer = new byte[65536];
        try
        {
            while (true)
            {
                state.Stage = "Read";
                int size = await source.ReadAsync(buffer.AsMemory(), cancellation);
                if (size == 0) break;
                state.Stage = "Write";
                await target.WriteAsync(buffer.AsMemory(0, size), cancellation);
                state.Bytes += size;
            }
            state.Eof = true;
            state.Stage = "Shutdown";
            socket.Shutdown(SocketShutdown.Send);
            state.Stage = "Complete";
        }
        catch (Exception error)
        {
            var detail = error.GetBaseException();
            state.ExceptionType = detail.GetType().Name;
            if (detail is SocketException socketError)
            {
                state.SocketError = socketError.SocketErrorCode.ToString();
                state.NativeErrorCode = socketError.NativeErrorCode;
            }
            throw;
        }
    }

    public void Cancel() => stop.Cancel();

    public bool AcknowledgeBackendResetAfterSshComplete(long verifiedUploadBytes, long verifiedDownloadBytes)
    {
        // Completion 在两方向均退出、两边 socket 已释放后才结束。只确认这一次已验证会话的读尾复位。
        if (Completion.Exception is not { InnerExceptions.Count: 1 } failure ||
            !IsBackendReset(failure.InnerExceptions[0]) || stop.IsCancellationRequested ||
            Download is not { Stage: "Read", SocketError: "ConnectionReset", NativeErrorCode: 10054 } ||
            verifiedUploadBytes <= 0 || verifiedDownloadBytes <= 0 ||
            Upload.Bytes < verifiedUploadBytes || Download.Bytes < verifiedDownloadBytes)
            return false;
        // 上传必须已干净结束，或仅因另一方向的复位被取消了等待下一次读。
        if (Upload is not ({ Stage: "Complete", Eof: true } or
            { Stage: "Read", ExceptionType: nameof(OperationCanceledException) or nameof(TaskCanceledException) }))
            return false;
        acknowledgedBackendReset = true;
        return true;
    }

    private static bool IsBackendReset(Exception error) => error.GetBaseException() is
        SocketException { SocketErrorCode: SocketError.ConnectionReset, NativeErrorCode: 10054 };

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
        try { Completion.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        catch (Exception error) when (acknowledgedBackendReset && IsBackendReset(error)) { }
        finally { stop.Dispose(); }
    }
}
'@
    $relay = [SshCaptureFixtureRelay]::new($PhysicalAddress, $authority, $sshdPort)
    [Console]::Out.WriteLine("SSH_FIXTURE_READY $($relay.Port)")
    [Console]::Out.Flush()
    $ready = $true

    $phase = 'Control'
    $command = [Console]::In.ReadLine()
    if ($command -ceq 'RUN') {
        try {
            $result = & (Join-Path $PSScriptRoot 'Test-WindowsSshContinuity.ps1') `
                -SshHost "$SyntheticHost" -Port $SyntheticPort -User $runnerUser -IdentityFile $clientKey `
                -KnownHostsFile $knownHosts -EntryPort 0 -IdleSeconds 90 -VerifyFixtureReverseForward -OnIdle {
                    [Console]::Out.WriteLine('SSH_FIXTURE_IDLE')
                    [Console]::Out.Flush()
                }
            if ($result -isnot [pscustomobject]) {
                $result = [pscustomobject]@{
                    Success = $false
                    Phase = 'FixtureProbe'
                    ErrorCode = 'UnexpectedPowerShellOutput'
                }
            }
        } catch {
            $result = [pscustomobject]@{
                Success = $false
                Phase = 'FixtureProbe'
                ErrorCode = 'ProbeExecutionFailed'
            }
        }
        $probeSuccess = [bool]$result.Success
        $relayClosure = 'Failed'
        if (!$probeSuccess) { $relay.Cancel() }
        try {
            $relayed = $relay.Completion.WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
            if ($probeSuccess -and $relayed) {
                $relayClosure = 'Complete'
            } elseif ($probeSuccess) {
                $result.Success = $false
                $result.Phase = 'FixtureRelay'
                $result.ErrorCode = 'RelayHandshakeRejected'
            }
        } catch {
            if ($_.Exception.GetBaseException() -is [TimeoutException]) {
                # 超时后先取消并等两个方向退出，再对外报告稳定的诊断。
                $relay.Cancel()
                try { $null = $relay.Completion.GetAwaiter().GetResult() } catch {
                    # 取消后每个方向的终止结果已记录在 RelayUpload/RelayDownload。
                }
                if ($probeSuccess) {
                    $result.Success = $false
                    $result.Phase = 'FixtureRelay'
                    $result.ErrorCode = 'RelayCompletionTimeout'
                }
            } elseif ($probeSuccess -and $relay.AcknowledgeBackendResetAfterSshComplete(
                    $result.UploadBytesVerified, $result.DownloadBytesVerified)) {
                $relayClosure = 'ServerResetAfterSshComplete'
            } elseif ($probeSuccess) {
                $result.Success = $false
                $result.Phase = 'FixtureRelay'
                if ($relay.Upload.SocketError) {
                    $result.ErrorCode = "RelayUpload$($relay.Upload.Stage)$($relay.Upload.SocketError)$($relay.Upload.NativeErrorCode)"
                } elseif ($relay.Download.SocketError) {
                    $result.ErrorCode = "RelayDownload$($relay.Download.Stage)$($relay.Download.SocketError)$($relay.Download.NativeErrorCode)"
                } else {
                    $result.ErrorCode = 'RelayPumpFailed'
                }
            }
        }
        $result | Add-Member -NotePropertyMembers @{
            ProbeSuccess = $probeSuccess
            RelayClosure = $relayClosure
            RelayUpload = $relay.Upload
            RelayDownload = $relay.Download
        }
        [Console]::Out.WriteLine('SSH_FIXTURE_RESULT ' + ($result | ConvertTo-Json -Compress -Depth 4))
        [Console]::Out.Flush()
        if (!$result.Success) { $exitCode = 1 }
        $phase = 'Control'
        $command = [Console]::In.ReadLine()
    }
    if ($null -ne $command -and $command -cne 'STOP') {
        throw 'Unexpected fixture control message.'
    }
} catch {
    $failure = $phase
    $failureType = $_.Exception.GetBaseException().GetType().Name
} finally {
    try {
        if ($relay) { $relay.Dispose() }
    } catch {
        if (!$failure) {
            $failure = 'RelayCleanup'
            $failureType = $_.Exception.GetBaseException().GetType().Name
        }
    } finally {
        try {
            Stop-FixtureProcess $sshd
            if ($sshdOutput) { $null = $sshdOutput.Wait(5000) }
        } catch {
            if (!$failure) {
                $failure = 'SshdCleanup'
                $failureType = $_.Exception.GetBaseException().GetType().Name
            }
        } finally {
            try {
                if ($stage) { & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $stage }
            } catch {
                if (!$failure) {
                    $failure = 'StageCleanup'
                    $failureType = $_.Exception.GetBaseException().GetType().Name
                }
            }
        }
    }
}
if ($failure) {
    $failureLine = "SSH_FIXTURE_FAILURE $failure $failureType"
    # READY 之前父进程读 stdout，之后留给既定的 RESULT 协议。
    if ($ready) { [Console]::Error.WriteLine($failureLine) }
    else { [Console]::Out.WriteLine($failureLine); [Console]::Out.Flush() }
    exit 1
}
exit $exitCode
