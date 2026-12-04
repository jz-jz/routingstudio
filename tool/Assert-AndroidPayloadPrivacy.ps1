param(
    [Parameter(Mandatory)][IO.Compression.ZipArchive] $Archive
)

$ErrorActionPreference = 'Stop'
$pathPattern = [regex]::new(
    '[a-z]:[\\/]{1,16}(?:Users|Documents and Settings)[\\/]{1,16}[^\\/\x00-\x1f]{1,120}[\\/]',
    [Text.RegularExpressions.RegexOptions]::IgnoreCase -bor [Text.RegularExpressions.RegexOptions]::CultureInvariant
)
$chunkSize = 64KB
$overlapSize = 512
$buffer = [byte[]]::new($chunkSize + $overlapSize)

function Assert-StreamPrivacy([IO.Stream] $Stream, [long] $Limit, [int] $EntryNumber) {
    $overlap = 0
    $total = 0L
    while (($count = $Stream.Read($buffer, $overlap, $chunkSize)) -gt 0) {
        $total += $count
        if ($total -gt $Limit) { throw "Android APK entry #$EntryNumber exceeds its privacy scan limit." }
        $length = $count + $overlap
        $matched = $pathPattern.IsMatch([Text.Encoding]::Latin1.GetString($buffer, 0, $length))
        foreach ($offset in 0, 1) {
            $utf16Length = ($length - $offset) -band -2
            if (!$matched -and $utf16Length -gt 0) {
                $matched = $pathPattern.IsMatch([Text.Encoding]::Unicode.GetString($buffer, $offset, $utf16Length))
            }
        }
        if ($matched) { throw "Android APK entry #$EntryNumber includes a Windows user directory." }
        $overlap = [Math]::Min($overlapSize, $length)
        [Array]::Copy($buffer, $length - $overlap, $buffer, 0, $overlap)
    }
}

$entryNumber = 0
foreach ($entry in $Archive.Entries) {
    $entryNumber++
    if ($pathPattern.IsMatch($entry.FullName)) {
        throw "Android APK entry #$entryNumber has a Windows user directory in its name."
    }
    $stream = $entry.Open()
    try {
        Assert-StreamPrivacy -Stream $stream -Limit $entry.Length -EntryNumber $entryNumber
    } finally { $stream.Dispose() }
    if ($entry.FullName -ceq 'assets/flutter_assets/NOTICES.Z') {
        $compressed = $entry.Open()
        try {
            $decoded = [IO.Compression.GZipStream]::new($compressed, [IO.Compression.CompressionMode]::Decompress, $true)
            try {
                Assert-StreamPrivacy -Stream $decoded -Limit 32MB -EntryNumber $entryNumber
            } finally { $decoded.Dispose() }
        } finally { $compressed.Dispose() }
    }
}
