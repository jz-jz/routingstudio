param([Parameter(Mandatory)][string[]] $XmlTree)

$manifest = $XmlTree -join "`n"
$services = [regex]::Matches($manifest, '(?m)^(?<indent> +)E: service\b[^\n]*(?:\n\k<indent> +[^\n]*)*')
$vpnServices = @($services | Where-Object {
    $_.Value -cmatch 'android:name\([^)]*\)="android\.net\.VpnService"'
})
if ($vpnServices.Count -ne 1) {
    throw 'Expected exactly one Android VPN service.'
}

$vpn = $vpnServices[0].Value
if ($vpn -cnotmatch 'android:name\([^)]*\)="(?:com\.routingstudio\.routing_studio)?\.RoutingVpnService"' -or
    $vpn -cnotmatch 'android:permission\([^)]*\)="android\.permission\.BIND_VPN_SERVICE"' -or
    $vpn -cnotmatch 'android:process\([^)]*\)=":vpn"' -or
    $vpn -cnotmatch '(?m)android:exported\([^)]*\)=false$' -or
    $vpn -cnotmatch '(?m)android:foregroundServiceType\([^)]*\)=(?:0x0*400|1024)$') {
    throw 'The Android VPN service must be permission-protected, non-exported, and run in its own foreground process.'
}

$alwaysOn = [regex]::Matches($vpn, '(?m)^(?<indent> +)E: meta-data\b[^\n]*(?:\n\k<indent> +[^\n]*)*') |
    Where-Object { $_.Value -cmatch 'android:name\([^)]*\)="android\.net\.VpnService\.SUPPORTS_ALWAYS_ON"' }
if (@($alwaysOn).Count -ne 1 -or $alwaysOn[0].Value -cnotmatch '(?m)android:value\([^)]*\)=false$') {
    throw 'The Android VPN service must explicitly disable Always-on VPN.'
}
