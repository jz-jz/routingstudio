#Requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'Directory')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Directory')][string] $Directory,
    [Parameter(ParameterSetName = 'Directory')][switch] $PassThru,
    [Parameter(Mandatory, ParameterSetName = 'MsiInventory')][string[]] $RelativePaths,
    [Parameter(Mandatory, ParameterSetName = 'Layout')][switch] $Layout
)

$ErrorActionPreference = 'Stop'
$wintunLock = Join-Path $PSScriptRoot '../licenses/Wintun-0.14.1.lock.json'
$wintun = Get-Content -LiteralPath $wintunLock -Raw -Encoding UTF8 | ConvertFrom-Json
$winDivertLock = Join-Path $PSScriptRoot '../licenses/WinDivert-2.2.2.lock.json'
$winDivert = Get-Content -LiteralPath $winDivertLock -Raw -Encoding UTF8 | ConvertFrom-Json
$lockedFiles = @($wintun.dll, $wintun.license, $winDivert.dll, $winDivert.driver, $winDivert.license)
$bridgeDllPattern = '\Abridge/[A-Za-z0-9][A-Za-z0-9._-]*\.dll\z'
$fixed = @(
    'RoutingStudio.exe', 'flutter_windows.dll', 'file_selector_windows_plugin.dll',
    'data/app.so', 'data/icudtl.dat',
    'data/flutter_assets/AssetManifest.bin', 'data/flutter_assets/FontManifest.json',
    'data/flutter_assets/NativeAssetsManifest.json', 'data/flutter_assets/NOTICES.Z',
    'data/flutter_assets/fonts/MaterialIcons-Regular.otf',
    'data/flutter_assets/shaders/ink_sparkle.frag', 'data/flutter_assets/shaders/stretch_effect.frag',
    'bridge/RoutingBridge.exe', 'bridge/RoutingBridge.deps.json', 'bridge/RoutingBridge.runtimeconfig.json',
    'bridge/createdump.exe',
    'LICENSE', 'licenses/.NET-LICENSE.TXT', 'licenses/.NET-THIRD-PARTY-NOTICES.TXT',
    'licenses/WinDivert-2.2.2-SOURCE.md'
) + $lockedFiles.path
$requiredDlls = @(
    'bridge/RoutingBridge.dll', 'bridge/coreclr.dll',
    'bridge/hostfxr.dll', 'bridge/hostpolicy.dll'
)
if ($Layout) { return $fixed }

function Assert-RuntimePaths([string[]] $Paths) {
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($relative in $Paths) {
        if (!$seen.Add($relative) -or ($relative -cnotin $fixed -and (
            $relative -cnotmatch $bridgeDllPattern -or
            $relative -match 'mihomo|clash|univpn|wintun|windivert'
        ))) {
            throw 'Windows payload contains a duplicate path or a file outside the runtime layout.'
        }
    }
    foreach ($expected in ($fixed + $requiredDlls)) {
        if ($expected -cnotin $Paths) { throw "Windows payload is missing $expected." }
    }
}

if ($PSCmdlet.ParameterSetName -eq 'MsiInventory') {
    Assert-RuntimePaths $RelativePaths
    return
}

$root = Get-Item -LiteralPath $Directory -Force
if (!$root.PSIsContainer -or ($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'The Windows payload must be a regular directory.'
}
$items = @(Get-ChildItem -LiteralPath $root.FullName -Force -Recurse)
foreach ($item in $items) {
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Windows payload contains a filesystem link.'
    }
}
$files = @($items | Where-Object { !$_.PSIsContainer })
$paths = @($files | ForEach-Object { [IO.Path]::GetRelativePath($root.FullName, $_.FullName).Replace('\', '/') })
Assert-RuntimePaths $paths
foreach ($item in $items | Where-Object PSIsContainer) {
    $prefix = [IO.Path]::GetRelativePath($root.FullName, $item.FullName).Replace('\', '/') + '/'
    if (!($paths | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) })) {
        throw 'Windows payload contains a directory outside the runtime layout.'
    }
}

$sensitiveText = [regex]::new(
    '(?i)(?:[a-z]:[\\/]+(?:Users|Documents and Settings)[\\/]+[^\\/\x00-\x1f]{1,120}[\\/]' +
    '|-----BEGIN (?:[A-Z]+ )*PRIVATE KEY(?: BLOCK)?-----' +
    '|\b(?:ghp_[A-Z0-9]{30,}|github_pat_[A-Z0-9_]{45,}|(?:AKIA|ASIA)[A-Z0-9]{16})\b' +
    '|\b(?:https?|socks5)://[^/\x00-\x20:@]+:[^/\x00-\x20:@]+@' +
    '|\b(?:ss|vmess|vless|trojan|hysteria2)://[A-Z0-9+/_=-]{12,})'
)

function Assert-PrivateBytes([byte[]] $Bytes, [string] $Relative) {
    $found = $sensitiveText.IsMatch([Text.Encoding]::Latin1.GetString($Bytes))
    foreach ($offset in 0, 1) {
        $length = ($Bytes.Length - $offset) -band -2
        if (!$found -and $length -gt 0) {
            $found = $sensitiveText.IsMatch([Text.Encoding]::Unicode.GetString($Bytes, $offset, $length))
        }
    }
    if ($found) { throw "Windows payload contains a private path or credential pattern: $Relative" }
}

for ($i = 0; $i -lt $files.Count; $i++) {
    $bytes = [IO.File]::ReadAllBytes($files[$i].FullName)
    $relative = $paths[$i]
    $lockedFile = $lockedFiles | Where-Object path -CEQ $relative
    if ($lockedFile -and [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)) -ine $lockedFile.sha256) {
        throw "Windows payload contains a driver file or notice that differs from the source lock: $relative"
    }
    # 官方 DLL 保留上游的 PDB 构建路径；只有该路径上通过锁定哈希的原件可跳过隐私扫描。
    if ($relative -ceq $wintun.dll.path) { continue }
    Assert-PrivateBytes $bytes $relative
    if ($relative -ceq 'data/flutter_assets/NOTICES.Z') {
        $compressed = [IO.MemoryStream]::new($bytes)
        try {
            $gzip = [IO.Compression.GZipStream]::new($compressed, [IO.Compression.CompressionMode]::Decompress, $true)
            $expanded = [IO.MemoryStream]::new()
            try {
                $gzip.CopyTo($expanded)
                Assert-PrivateBytes $expanded.ToArray() $paths[$i]
            } finally {
                $expanded.Dispose()
                $gzip.Dispose()
            }
        } finally {
            $compressed.Dispose()
        }
    }
}

# 桥接程序集和运行时诊断程序必须与自包含发布生成的依赖清单逐项一致。
try {
    $deps = Get-Content -LiteralPath (Join-Path $root.FullName 'bridge/RoutingBridge.deps.json') -Raw -Encoding UTF8 |
        ConvertFrom-Json -AsHashtable
} catch {
    throw 'The bridge dependency manifest is not valid JSON.'
}
$runtimeTarget = $deps.runtimeTarget.name
if ($runtimeTarget -cnotmatch '\A\.NETCoreApp,Version=v[0-9]+\.[0-9]+/win-x64\z' -or
    !$deps.targets.Contains($runtimeTarget)) {
    throw 'The bridge dependency manifest does not describe a Windows x64 runtime.'
}
$declared = @(foreach ($library in $deps.targets[$runtimeTarget].Values) {
    foreach ($entry in (@($library.runtime.Keys) + @($library.native.Keys))) {
        if ($entry) { 'bridge/' + [IO.Path]::GetFileName($entry) }
    }
})
$runtimeDependencies = @($paths | Where-Object { $_ -cmatch $bridgeDllPattern -or $_ -ceq 'bridge/createdump.exe' })
if (!$declared.Count -or (Compare-Object -ReferenceObject $declared -DifferenceObject $runtimeDependencies -CaseSensitive)) {
    throw 'The bridge runtime files do not match the self-contained dependency manifest.'
}
if ($PassThru) { $paths }
