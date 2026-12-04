param(
    [Parameter(Mandatory)] $Pin,
    [Parameter(Mandatory)][string] $Rebuild,
    [Parameter(Mandatory)][string] $UpstreamZip,
    [Parameter(Mandatory)][string] $Proxy,
    [Parameter(Mandatory)][string] $CheckCache
)

$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $CheckCache) { throw 'The EasyTier verification cache must be new.' }
$module = $Pin.module
$version = $Pin.version
$sourcePrefix = "$module@$($Pin.sourceVersion)/"
$localPrefix = "$module@$version/"
$wasm = Join-Path $Rebuild 'internal/artifact/easytier_core.wasm'
if ((Get-FileHash -LiteralPath $wasm -Algorithm SHA256).Hash -ine $Pin.wasmSha256) {
    throw 'The EasyTier WASM differs from the reviewed release rebuild.'
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$destination = [IO.Directory]::CreateDirectory((Join-Path $Proxy "$module/@v")).FullName
$rebuiltZip = Join-Path $destination "$version.zip"
$pending = [Collections.Generic.HashSet[string]]::new([string[]]$Pin.generatedFiles, [StringComparer]::Ordinal)
$upstream = [IO.Compression.ZipFile]::OpenRead($UpstreamZip)
try {
    $archive = [IO.Compression.ZipFile]::Open($rebuiltZip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entry in $upstream.Entries) {
            if (!$entry.FullName.StartsWith($sourcePrefix, [StringComparison]::Ordinal) -or !$entry.Name) {
                throw 'Unexpected entry in the published EasyTier module.'
            }
            $relative = $entry.FullName.Substring($sourcePrefix.Length)
            if ($pending.Remove($relative)) {
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                    $archive, (Join-Path $Rebuild $relative), "$localPrefix$relative"
                ) | Out-Null
                continue
            }
            $inputStream = $entry.Open()
            try {
                $outputStream = $archive.CreateEntry("$localPrefix$relative").Open()
                try { $inputStream.CopyTo($outputStream) }
                finally { $outputStream.Dispose() }
            } finally { $inputStream.Dispose() }
            if ($relative -ceq 'go.mod') {
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $destination "$version.mod"))
            }
        }
        if ($pending.Count) { throw 'The published EasyTier module is missing one or more rebuild inputs.' }
    } finally { $archive.Dispose() }
} finally { $upstream.Dispose() }
[IO.File]::WriteAllText((Join-Path $destination "$version.info"), "{`"Version`":`"$version`",`"Time`":`"1970-01-01T00:00:00Z`"}")

$checks = @{}
foreach ($name in 'GOMODCACHE', 'GOPROXY', 'GONOSUMDB', 'GONOPROXY') {
    $checks[$name] = [Environment]::GetEnvironmentVariable($name)
}
try {
    $env:GOMODCACHE = [IO.Directory]::CreateDirectory($CheckCache).FullName
    $env:GOPROXY = ([uri]$Proxy).AbsoluteUri
    $env:GONOSUMDB = $module
    $env:GONOPROXY = 'none'
    $download = go mod download -json "$module@$version"
    if ($LASTEXITCODE) { throw "Could not verify the rebuilt EasyTier module: $($download -join ' ')" }
    $verified = ($download -join "`n") | ConvertFrom-Json
    if ($verified.Sum -cne $Pin.checksum -or $verified.GoModSum -cne $Pin.goModChecksum) {
        throw 'The rebuilt EasyTier module does not match its release lock.'
    }
} finally {
    foreach ($check in $checks.GetEnumerator()) {
        if ($null -eq $check.Value) {
            Remove-Item -LiteralPath "Env:$($check.Key)" -ErrorAction SilentlyContinue
        } else {
            [Environment]::SetEnvironmentVariable($check.Key, $check.Value)
        }
    }
}
