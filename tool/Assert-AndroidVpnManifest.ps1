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

$providers = [regex]::Matches($manifest, '(?m)^(?<indent> +)E: provider\b[^\n]*(?:\n\k<indent> +[^\n]*)*')
$updates = @($providers | Where-Object { $_.Value -cmatch 'android:name\([^)]*\)="(?:com\.routingstudio\.routing_studio)?\.UpdatePackageProvider"' })
if ($updates.Count -ne 1 -or
    $updates[0].Value -cnotmatch '(?m)android:exported\([^)]*\)=false$' -or
    $updates[0].Value -cnotmatch '(?m)android:grantUriPermissions\([^)]*\)=true$' -or
    $updates[0].Value -cnotmatch 'android:authorities\([^)]*\)="com\.routingstudio\.routing_studio\.updates"' -or
    $updates[0].Value -cnotmatch 'android:path\([^)]*\)="/update\.apk"' -or
    $updates[0].Value -cmatch 'android:path(?:Prefix|Pattern|AdvancedPattern)\(') {
    throw 'The update APK provider must be non-exported and grant access only to its fixed read-only APK URI.'
}

$receivers = [regex]::Matches($manifest, '(?m)^(?<indent> +)E: receiver\b[^\n]*(?:\n\k<indent> +[^\n]*)*')
$boot = @($receivers | Where-Object { $_.Value -cmatch 'android:name\([^)]*\)="(?:com\.routingstudio\.routing_studio)?\.BootReceiver"' })
if ($boot.Count -ne 1 -or $boot[0].Value -cnotmatch '(?m)android:exported\([^)]*\)=false$' -or
    $boot[0].Value -cnotmatch 'android:name\([^)]*\)="android\.intent\.action\.BOOT_COMPLETED"') {
    throw 'Boot recovery must use a non-exported BOOT_COMPLETED receiver.'
}
foreach ($permission in 'REQUEST_INSTALL_PACKAGES', 'RECEIVE_BOOT_COMPLETED') {
    if ($manifest -cnotmatch ('android:name\([^)]*\)="android\.permission\.' + $permission + '"')) {
        throw "Android maintenance permission is missing: $permission"
    }
}
