#Requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string] $OutputDirectory)

$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)
[Console]::InputEncoding = [Console]::OutputEncoding = $OutputEncoding = $utf8

function Get-RegularItem {
    param([string] $Path, [switch] $Directory)
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -ne $Directory.IsPresent) { throw "路径类型不符：$Path" }
    for ($entry = $item; $null -ne $entry;) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Wintun 暂存路径不能经过重解析点：$($entry.FullName)"
        }
        $entry = if ($entry -is [IO.FileInfo]) { $entry.Directory } else { $entry.Parent }
    }
    $item
}

function Receive-WintunArchive {
    param([uri] $Uri, [string] $ExpectedHash, [string] $CachePath, [string] $TempRoot)
    if (!$Uri.IsAbsoluteUri -or $Uri.Scheme -cne 'https') {
        throw 'Wintun 下载地址必须是绝对 HTTPS URL。'
    }
    $download = Join-Path $TempRoot "wintun-download-$([guid]::NewGuid().ToString('N'))"
    $created = $false
    try {
        $null = New-Item -ItemType Directory -Path $download
        $created = $true
        $zip = Join-Path $download 'wintun.zip'
        $handler = [Net.Http.HttpClientHandler]::new()
        # 使用系统 TLS 验证，仅接受锁定的官方地址，不跟随重定向。
        $handler.AllowAutoRedirect = $false
        $client = [Net.Http.HttpClient]::new($handler)
        try {
            $client.Timeout = [TimeSpan]::FromSeconds(60)
            $client.MaxResponseContentBufferSize = 4MB
            [IO.File]::WriteAllBytes($zip, $client.GetByteArrayAsync($Uri).GetAwaiter().GetResult())
        } finally {
            $client.Dispose()
        }
        if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ine $ExpectedHash) {
            throw '下载的 Wintun ZIP 的 SHA-256 与许可锁不符。'
        }
        $cacheDir = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($CachePath)).FullName
        $null = Get-RegularItem $cacheDir -Directory
        try {
            [IO.File]::Move($zip, $CachePath)
        } catch [IO.IOException] {
            # 并行暂存可能已先写入同一缓存；调用方仍会验证实际读取的文件。
            if (!(Test-Path -LiteralPath $CachePath -PathType Leaf)) { throw }
        }
    } finally {
        if ($created) { & $recycleStage -Path $download }
    }
}

$repo = (Get-RegularItem (Split-Path -Parent $PSScriptRoot) -Directory).FullName
$lockFile = Get-RegularItem (Join-Path $repo 'licenses/Wintun-0.14.1.lock.json')
$lock = Get-Content -LiteralPath $lockFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
$recycleStage = Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1'

$provider = $drive = $null
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory, [ref]$provider, [ref]$drive)
if ($provider.Name -ne 'FileSystem') { throw 'OutputDirectory 必须是文件系统路径。' }
$output = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($output))
$build = Join-Path $repo 'build'
$tempRoot = Join-Path $build '.tmp'
$stagePrefix = $tempRoot + [IO.Path]::DirectorySeparatorChar
if (!$output.StartsWith($stagePrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputDirectory 必须位于当前项目的 build/.tmp 之下。'
}
foreach ($part in $output.Substring($stagePrefix.Length).Split([IO.Path]::DirectorySeparatorChar)) {
    if ($part -match '[ .]\z' -or $part.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) {
        throw 'OutputDirectory 包含不安全的 Windows 路径段。'
    }
}
$null = [IO.Directory]::CreateDirectory($build)
$null = Get-RegularItem $build -Directory
$null = [IO.Directory]::CreateDirectory($tempRoot)
$tempRoot = (Get-RegularItem $tempRoot -Directory).FullName
$null = Get-RegularItem ([IO.Path]::GetDirectoryName($output)) -Directory
if (Get-Item -LiteralPath $output -Force -ErrorAction SilentlyContinue) {
    throw 'OutputDirectory 已存在，请指定新的暂存目录。'
}

$archivePath = Join-Path $repo $lock.archive.cachePath
if (!(Test-Path -LiteralPath $archivePath)) {
    Receive-WintunArchive -Uri $lock.archive.url -ExpectedHash $lock.archive.sha256 -CachePath $archivePath -TempRoot $tempRoot
}
$archiveItem = Get-RegularItem $archivePath
$stream = [IO.File]::Open($archiveItem.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
$created = $false
$completed = $false
try {
    if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ine $lock.archive.sha256) {
        throw 'Wintun 官方 ZIP 的 SHA-256 与许可锁不符。'
    }
    # 在同一个只读句柄上解包，且只提取锁定的 DLL 和许可。
    $stream.Position = 0
    $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read, $true)
    try {
        $null = New-Item -ItemType Directory -Path $output
        $created = $true
        $files = [ordered]@{}
        foreach ($file in $lock.dll, $lock.license) {
            $entry = $archive.GetEntry($file.entry)
            if ($null -eq $entry) { throw "Wintun ZIP 缺少已锁定文件：$($file.entry)" }
            $target = Join-Path $output $file.path
            $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target)
            if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ine $file.sha256) {
                throw "Wintun 暂存文件的 SHA-256 与许可锁不符：$($file.path)"
            }
            $files.Add($file.path, $target)
        }
    } finally {
        $archive.Dispose()
    }

    $signature = Get-AuthenticodeSignature -LiteralPath $files[$lock.dll.path]
    if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
        $signature.SignerCertificate.GetNameInfo('SimpleName', $false) -cne $lock.dll.signer) {
        throw "Wintun DLL 的 Authenticode 必须为 $($lock.dll.signer) / Valid（实测状态：$($signature.Status)）。"
    }

    $completed = $true
    # 覆盖层由调用方加入文件清单，并在使用后交给现有回收脚本。
    [pscustomobject]@{
        OutputDirectory = $output
        Files = $files
        Version = $lock.version
    }
} finally {
    $stream.Dispose()
    if ($created -and !$completed) {
        & $recycleStage -Path $output
    }
}
