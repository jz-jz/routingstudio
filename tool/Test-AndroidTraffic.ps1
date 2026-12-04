param(
    [Parameter(Mandatory)][string] $Adb,
    [Parameter(Mandatory)][ValidateRange(1024, 65535)][int] $AdbPort,
    [Parameter(Mandatory)][ValidatePattern('^(emulator-[1-9]\d{3,4}|127\.0\.0\.1:[1-9]\d{3,4})$')][string] $Serial,
    [Parameter(Mandatory)][ValidateSet('baseline', 'connected', 'denied-domain', 'dual-outbound', 'disconnected')][string] $Phase
)

$ErrorActionPreference = 'Stop'
if ($AdbPort -eq 5037) { throw 'Use an isolated ADB server, not the default port.' }
$adbPath = (Resolve-Path -LiteralPath $Adb).Path
$target = @('-H', '127.0.0.1', '-P', "$AdbPort", '-s', $Serial)

function Invoke-Device([string[]] $ArgumentList) {
    & $adbPath @target @ArgumentList
    if ($LASTEXITCODE) { throw "Isolated device command $($ArgumentList[0]) failed ($LASTEXITCODE)." }
}

if ((Invoke-Device @('shell', 'getprop', 'ro.kernel.qemu')).Trim() -cne '1' -or
    (Invoke-Device @('shell', 'getprop', 'ro.hardware')).Trim() -cne 'ranchu') {
    throw 'The target is not an Android SDK emulator.'
}

function Read-TcpBytes([Net.Sockets.NetworkStream] $Stream, [int] $Length) {
    $buffer = [byte[]]::new($Length)
    $offset = 0
    while ($offset -lt $Length) {
        $read = $Stream.Read($buffer, $offset, $Length - $offset)
        if ($read -eq 0) { throw 'Local probe peer closed before delivering the expected bytes.' }
        $offset += $read
    }
    return ,$buffer
}

function Connect-TestRelay([Net.Sockets.NetworkStream] $Stream, [int] $Port) {
    $hello = Read-TcpBytes $Stream 2
    if ($hello[0] -ne 5 -or $hello[1] -eq 0 -or 0 -notin (Read-TcpBytes $Stream $hello[1])) {
        throw 'Expected an unauthenticated SOCKS5 greeting from the configured test node.'
    }
    $Stream.Write([byte[]]@(5, 0), 0, 2)
    $request = Read-TcpBytes $Stream 4
    if ($request[0] -ne 5 -or $request[1] -ne 1 -or $request[2] -ne 0) { throw 'Expected SOCKS5 CONNECT.' }
    switch ($request[3]) {
        1 { $destination = (Read-TcpBytes $Stream 4) -join '.' }
        3 {
            $size = (Read-TcpBytes $Stream 1)[0]
            $destination = [Text.Encoding]::ASCII.GetString((Read-TcpBytes $Stream $size))
        }
        default { throw 'Unexpected address type for the loopback fixture.' }
    }
    $portBytes = Read-TcpBytes $Stream 2
    if ($destination -cnotin @('10.0.2.2', 'routingstudio-probe.test') -or
        (256 * $portBytes[0] + $portBytes[1]) -ne $Port) { throw 'SOCKS5 target differs from the loopback fixture.' }
}

function Test-Echo([string] $Scope, [string] $Mode, [int] $Port, [bool] $Expected,
    [switch] $ObserveRelay, [int] $ExpectedRelayPort = 17282) {
    $testId = [Guid]::NewGuid().ToString('N')
    $message = [Text.Encoding]::ASCII.GetBytes($testId)
    $app = "com.routingstudio.testprobe.$Scope/com.routingstudio.testprobe.AndroidTrafficProbe"
    $address = [Net.IPAddress]::Loopback
    $listener = $null
    $datagrams = $null
    $relayPorts = @(17282, 17283)
    $relays = [Collections.Generic.List[Net.Sockets.TcpListener]]::new()
    $relayPeer = $null
    $backendPeer = $null
    $received = $false
    try {
        if ($Mode -eq 'udp') {
            $datagrams = [Net.Sockets.UdpClient]::new([Net.IPEndPoint]::new($address, $Port))
            $incoming = $datagrams.ReceiveAsync()
        } else {
            $listener = [Net.Sockets.TcpListener]::new($address, $Port)
            $listener.Start()
            $incoming = $listener.AcceptTcpClientAsync()
        }
        if ($ObserveRelay) {
            $relayAccepts = @(foreach ($relayPort in $relayPorts) {
                $relay = [Net.Sockets.TcpListener]::new($address, $relayPort)
                $relays.Add($relay)
                $relay.Start()
                $relay.AcceptTcpClientAsync()
            })
        }
        $start = Invoke-Device @('shell', 'am', 'start', '-n', $app,
            '--es', 'mode', $Mode, '--es', 'nonce', $testId, '--ei', 'port', "$Port")
        if ($start -cmatch '^Error') { throw ($start -join "`n") }
        if ($ObserveRelay) {
            $accepts = [Threading.Tasks.Task[]](@($incoming) + $relayAccepts)
            $first = [Threading.Tasks.Task]::WaitAny($accepts, 6500)
            if ($first -eq 0) {
                $incoming.GetAwaiter().GetResult().Dispose()
                throw 'Traffic bypassed the configured SOCKS5 relay and reached the backend directly.'
            }
            if ($first -gt 0) {
                $relayPeer = $accepts[$first].GetAwaiter().GetResult()
                if (!$Expected) { throw 'Blocked traffic reached the configured SOCKS5 relay.' }
                if ($relayPorts[$first - 1] -ne $ExpectedRelayPort) {
                    throw "Probe $Scope reached the wrong SOCKS5 relay: $($relayPorts[$first - 1])."
                }
                $relayStream = $relayPeer.GetStream()
                $relayStream.ReadTimeout = 3500
                Connect-TestRelay $relayStream $Port
                $backendPeer = [Net.Sockets.TcpClient]::new()
                $backendPeer.Connect($address, $Port)
                $backStream = $backendPeer.GetStream()
                $backStream.ReadTimeout = 3500
                $relayStream.Write([byte[]]@(5, 0, 0, 1, 127, 0, 0, 1, 0, 0), 0, 10)
                $payload = Read-TcpBytes $relayStream $message.Length
                $backStream.Write($payload, 0, $payload.Length)
            }
        }
        if ((!$ObserveRelay -or $relayPeer) -and $incoming.Wait(6500)) {
            $connection = $incoming.GetAwaiter().GetResult()
            if (!$Expected) { if ($listener) { $connection.Dispose() }; throw 'Blocked traffic reached the loopback backend.' }
            if ($datagrams) {
                $received = [Text.Encoding]::ASCII.GetString($connection.Buffer) -ceq $testId
                $null = $datagrams.Send($message, $message.Length, $connection.RemoteEndPoint)
            } else {
                try {
                    $stream = $connection.GetStream()
                    $stream.ReadTimeout = 3500
                    $buffer = Read-TcpBytes $stream $message.Length
                    $received = [Text.Encoding]::ASCII.GetString($buffer) -ceq $testId
                    $stream.Write($message, 0, $message.Length)
                    if ($relayPeer) {
                        $reply = Read-TcpBytes $backStream $message.Length
                        $relayStream.Write($reply, 0, $reply.Length)
                    }
                } finally { $connection.Dispose() }
            }
        }
        $status = $null
        for ($attempt = 0; $attempt -lt 12 -and !$status; $attempt++) {
            $events = Invoke-Device @('logcat', '-d', '-v', 'raw', '-s', 'RoutingTrafficProbe:I', '*:S')
            $status = $events | Where-Object { $_ -cmatch "^$testId (?:ECHO|MISMATCH|NOT_FAKE_IP|IO_\w+)$" } | Select-Object -Last 1
            if (!$status) { Start-Sleep -Milliseconds 350 }
        }
        if (!$status -or ($Expected -and (!$received -or $status -cnotmatch ' ECHO$')) -or
            (!$Expected -and $status -cnotmatch ' IO_(?:SocketTimeoutException|ConnectException|SocketException|EOFException)$')) {
            throw "$Phase $Scope $Mode port $Port expected relay=$Expected; backend received=$received; probe reported: $status"
        }
        $via = if ($relayPeer) { " via SOCKS5 :$ExpectedRelayPort" } else { '' }
        "$Phase $Scope $Mode port ${Port}${via}: $($status.Split(' ')[1])"
    } finally {
        if ($backendPeer) { $backendPeer.Dispose() }
        if ($relayPeer) { $relayPeer.Dispose() }
        foreach ($relay in $relays) { $relay.Stop() }
        if ($listener) { $listener.Stop() }
        if ($datagrams) { $datagrams.Dispose() }
    }
}

switch ($Phase) {
    'baseline' {
        Test-Echo selected tcp 17280 $true
        Test-Echo selected udp 17280 $true
        Test-Echo selected tcp 17281 $true
        Test-Echo excluded tcp 17281 $true
    }
    'connected' {
        Test-Echo selected tcp 17280 $true
        Test-Echo selected udp 17280 $true
        Test-Echo selected domain 17281 $true -ObserveRelay
        Test-Echo selected tcp 17281 $false -ObserveRelay
        Test-Echo excluded tcp 17281 $true
    }
    'denied-domain' {
        Test-Echo selected tcp 17280 $true
        Test-Echo selected domain 17281 $false -ObserveRelay
        Test-Echo excluded domain 17281 $false -ObserveRelay
    }
    'dual-outbound' {
        Test-Echo selected domain 17281 $true -ObserveRelay -ExpectedRelayPort 17282
        Test-Echo excluded domain 17281 $true -ObserveRelay -ExpectedRelayPort 17283
        Test-Echo selected tcp 17281 $false -ObserveRelay
        Test-Echo excluded tcp 17281 $false -ObserveRelay
    }
    'disconnected' { Test-Echo selected tcp 17281 $true }
}
