#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateRange(1, 65535)][int] $EntryPort,
    [Parameter(Mandatory)][ValidatePattern('\A(?:[A-Za-z0-9][A-Za-z0-9.-]*|[0-9A-Fa-f]*:[0-9A-Fa-f:.]+)\z')]
    [string] $Destination,
    [Parameter(Mandatory)][ValidateRange(1, 65535)][int] $Port,
    [Parameter(Mandatory)][ValidateRange(1, 300)][int] $TimeoutSeconds
)

$ErrorActionPreference = 'Stop'
try {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

public static class SshContinuityProxy
{
    public static async Task<string> Relay(int entryPort, string destination, int port, int timeoutSeconds)
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        using var handshake = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, false);
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, entryPort, handshake.Token);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return "ProxyEntryRefused";
        }

        using var stream = client.GetStream();
        var host = destination.Contains(":") ? $"[{destination}]" : destination;
        var authority = $"{host}:{port}";
        var request = Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n");
        await stream.WriteAsync(request.AsMemory(), handshake.Token);

        // 响应头后可能紧跟 SSH banner，只读取 CONNECT 头。
        var header = new byte[16384];
        for (var i = 0; i < header.Length; i++)
        {
            if (await stream.ReadAsync(header.AsMemory(i, 1), handshake.Token) == 0)
                return "ProxyClosedBeforeConnect";
            if (i < 3 || header[i - 3] != 13 || header[i - 2] != 10 ||
                header[i - 1] != 13 || header[i] != 10) continue;

            var status = Regex.Match(Encoding.ASCII.GetString(header, 0, i + 1),
                @"\AHTTP/1\.[01] ([1-5][0-9]{2})(?: |\r\n)");
            if (!status.Success) return "ProxyInvalidResponse";
            var statusCode = status.Groups[1].Value;
            if (statusCode[0] != '2') return "ProxyRejected " + statusCode;

            Console.Error.WriteLine("RS_SSH_PROXY_CONNECTED " + statusCode);
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            var upload = input.CopyToAsync(stream);
            var download = stream.CopyToAsync(output);
            if (await Task.WhenAny(upload, download) == upload)
            {
                await upload;
                if (!download.IsCompleted) client.Client.Shutdown(SocketShutdown.Send);
                // ssh 退出后其管道会关闭。给对端留出收尾时间，避免孤儿代理无限等待。
                await download.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else
            {
                await download;
            }
            return null;
        }
        return "ProxyHeaderTooLarge";
    }
}
'@
    $failure = [SshContinuityProxy]::Relay($EntryPort, $Destination, $Port, $TimeoutSeconds).GetAwaiter().GetResult()
} catch {
    # stderr 只发送固定分类，防止进程异常暴露目标或认证信息。
    $failure = switch ($_.Exception.GetBaseException()) {
        { $_ -is [OperationCanceledException] -or $_ -is [TimeoutException] } { 'ProxyTimeout'; break }
        { $_ -is [Net.Sockets.SocketException] -and $_.SocketErrorCode -eq [Net.Sockets.SocketError]::ConnectionReset } {
            'ProxyReset'
            break
        }
        { $_ -is [IO.IOException] -or $_ -is [Net.Sockets.SocketException] } { 'ProxyIoError'; break }
        default { 'ProxyInternalError' }
    }
}
if ($failure) {
    [Console]::Error.WriteLine('RS_SSH_PROXY_FAILURE ' + $failure)
    exit 1
}
