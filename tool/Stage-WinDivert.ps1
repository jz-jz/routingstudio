#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $InputDirectory
)

$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)
[Console]::InputEncoding = [Console]::OutputEncoding = $OutputEncoding = $utf8

function Get-RegularDirectory {
    param([string] $Path)
    $item = Get-Item -LiteralPath $Path -Force
    if ($item -isnot [IO.DirectoryInfo]) { throw "不是目录：$Path" }
    for ($entry = $item; $null -ne $entry; $entry = $entry.Parent) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "WinDivert 暂存路径不能经过重解析点：$($entry.FullName)"
        }
    }
    $item
}

$repo = (Get-RegularDirectory (Split-Path -Parent $PSScriptRoot)).FullName
$lock = Get-Content -LiteralPath (Join-Path $repo 'licenses/WinDivert-2.2.2.lock.json') -Raw -Encoding UTF8 |
    ConvertFrom-Json
$recycleStage = Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1'
$uri = [uri]$lock.archive.url
if (!$uri.IsAbsoluteUri -or $uri.Scheme -cne 'https') {
    throw 'WinDivert 下载地址必须是绝对 HTTPS URL。'
}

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
$null = Get-RegularDirectory $build
$null = [IO.Directory]::CreateDirectory($tempRoot)
$null = Get-RegularDirectory $tempRoot
$null = Get-RegularDirectory ([IO.Path]::GetDirectoryName($output))
if (Get-Item -LiteralPath $output -Force -ErrorAction SilentlyContinue) {
    throw 'OutputDirectory 已存在，请指定新的暂存目录。'
}

$download = Join-Path $tempRoot "windivert-download-$([guid]::NewGuid().ToString('N'))"
$createdDownload = $false
$createdOutput = $false
$completed = $false
try {
    if ($InputDirectory) {
        # 本地评审复用已锁定的输入；逐文件散列和下方驱动签名仍须通过。
        $inputRoot = (Get-RegularDirectory $InputDirectory).FullName
        $null = New-Item -ItemType Directory -Path $output
        $createdOutput = $true
        $files = [ordered]@{}
        foreach ($file in $lock.dll, $lock.driver, $lock.license) {
            $source = Get-Item -LiteralPath (Join-Path $inputRoot $file.path) -Force
            if ($source -isnot [IO.FileInfo] -or
                ($source.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                (Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash -ine $file.sha256) {
                throw "WinDivert 本地输入未通过依赖锁校验：$($file.path)"
            }
            $null = Get-RegularDirectory $source.DirectoryName
            $target = Join-Path $output $file.path
            $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            [IO.File]::Copy($source.FullName, $target)
            if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ine $file.sha256) {
                throw "WinDivert 本地暂存文件的 SHA-256 与依赖锁不符：$($file.path)"
            }
            $files.Add($file.path, $target)
        }
    } else {
        try {
            $null = New-Item -ItemType Directory -Path $download
            $createdDownload = $true
            $archivePath = Join-Path $download $lock.archive.name
            # 保留官方 ZIP 文件名；下载或安全防护失败时直接终止。
            Invoke-WebRequest -Uri $uri -OutFile $archivePath -MaximumRedirection 4 -TimeoutSec 60
            $stream = [IO.File]::Open($archivePath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
            try {
                if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ine $lock.archive.sha256) {
                    throw 'WinDivert 官方 ZIP 的 SHA-256 与依赖锁不符。'
                }
                $stream.Position = 0
                $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read, $true)
                try {
                    $null = New-Item -ItemType Directory -Path $output
                    $createdOutput = $true
                    $files = [ordered]@{}
                    foreach ($file in $lock.dll, $lock.driver, $lock.license) {
                        $entry = $archive.GetEntry($file.entry)
                        if ($null -eq $entry) { throw "WinDivert ZIP 缺少已锁定文件：$($file.entry)" }
                        $target = Join-Path $output $file.path
                        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
                        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target)
                        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ine $file.sha256) {
                            throw "WinDivert 暂存文件的 SHA-256 与依赖锁不符：$($file.path)"
                        }
                        $files.Add($file.path, $target)
                    }
                } finally {
                    $archive.Dispose()
                }
            } finally {
                $stream.Dispose()
            }
        } finally {
            if ($createdDownload) { & $recycleStage -Path $download }
        }
    }

    # 只核验驱动的签名，不在暂存过程中载入驱动。
    $signature = Get-AuthenticodeSignature -LiteralPath $files[$lock.driver.path]
    if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
        $signature.SignerCertificate.Thumbprint -notin $lock.driver.signerThumbprints) {
        throw "WinDivert 驱动未通过锁定的 Authenticode 签名验证（状态：$($signature.Status)）。"
    }

    $completed = $true
    [pscustomobject]@{
        OutputDirectory = $output
        Files = $files
        Version = $lock.version
    }
} finally {
    if ($createdOutput -and !$completed) { & $recycleStage -Path $output }
}
