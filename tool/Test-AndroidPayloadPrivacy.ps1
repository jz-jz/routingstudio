$ErrorActionPreference = 'Stop'
$assert = Join-Path $PSScriptRoot 'Assert-AndroidPayloadPrivacy.ps1'
$utf8 = [Text.Encoding]::UTF8
$sensitive = 'C:/Users/release-fixture/Documents/project'

function Test-Entry([string] $Case, [string] $Name, [byte[]] $Contents, [bool] $Reject, [switch] $Gzip) {
    $memory = [IO.MemoryStream]::new()
    try {
        $writing = [IO.Compression.ZipArchive]::new($memory, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            $stream = $writing.CreateEntry($Name).Open()
            try {
                if ($Gzip) {
                    $compress = [IO.Compression.GZipStream]::new(
                        $stream, [IO.Compression.CompressionMode]::Compress, $true)
                    try { $compress.Write($Contents) } finally { $compress.Dispose() }
                } else { $stream.Write($Contents) }
            } finally { $stream.Dispose() }
        } finally { $writing.Dispose() }
        $memory.Position = 0
        $reading = [IO.Compression.ZipArchive]::new($memory, [IO.Compression.ZipArchiveMode]::Read, $true)
        try {
            $found = $false
            try { & $assert -Archive $reading }
            catch {
                if ($_.Exception.Message -notmatch '^Android APK entry #1 (?:includes|has) a Windows user directory' -or
                    $_.Exception.Message.Contains('release-fixture', [StringComparison]::Ordinal)) { throw }
                $found = $true
            }
            if ($found -ne $Reject) { throw "Unexpected privacy result: $Case" }
        } finally { $reading.Dispose() }
    } finally { $memory.Dispose() }
    "PASS: $Case"
}

Test-Entry 'clean metadata' 'assets/metadata.txt' $utf8.GetBytes('package:routing_studio/mobile_studio.dart') $false
Test-Entry 'personal path in names' "$sensitive/asset.txt" $utf8.GetBytes('content') $true
Test-Entry 'UTF-8 path in regular asset' 'assets/build.info' $utf8.GetBytes($sensitive) $true
Test-Entry 'escaped user path across read boundary' 'assets/build.info' `
    ($utf8.GetBytes(('x' * (64KB - 2)) + 'D:\\USERS\\release-fixture\\project')) $true
Test-Entry 'unaligned UTF-16 path across read boundary' 'resources.arsc' `
    ([byte[]](@(255) + [Text.Encoding]::Unicode.GetBytes(('x' * (32KB - 2)) + $sensitive))) $true
Test-Entry 'Windows user path in compressed Flutter notices' 'assets/flutter_assets/NOTICES.Z' `
    $utf8.GetBytes($sensitive) $true -Gzip
Test-Entry 'clean compressed Flutter notices' 'assets/flutter_assets/NOTICES.Z' `
    $utf8.GetBytes('Public third-party notices') $false -Gzip
