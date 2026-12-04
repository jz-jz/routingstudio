param(
    [Parameter(Mandatory)][IO.Compression.ZipArchive] $Archive,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $NoticesSha256,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string] $PublicationVersion
)

$path = 'assets/routingstudio-licenses/THIRD-PARTY-NOTICES.txt'
$entries = @($Archive.Entries | Where-Object FullName -CEQ $path)
if ($entries.Count -ne 1 -or $entries[0].Length -le 0 -or $entries[0].Length -gt 4194304) {
    throw 'APK must contain one nonempty Android notices file up to 4 MiB.'
}
$stream = $entries[0].Open()
try { $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
finally { $stream.Dispose() }
if ($digest -ine $NoticesSha256) { throw 'APK notices do not match the reviewed SHA-256.' }

if ($PublicationVersion) {
    $heading = "RoutingStudio $PublicationVersion Android - Third-Party Notices"
    $source = "Corresponding Source: https://github.com/jz-jz/routingstudio/tree/v$PublicationVersion"
    $reader = [IO.StreamReader]::new($entries[0].Open(), [Text.UTF8Encoding]::new($false, $true), $false)
    try {
        if ($reader.ReadLine() -cne $heading -or $reader.ReadLine() -cne $source) {
            throw 'Public APK notices must identify the release and link to its tagged Corresponding Source.'
        }
    } finally { $reader.Dispose() }
}
