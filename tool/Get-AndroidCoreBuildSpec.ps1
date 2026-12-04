$source = Join-Path (Split-Path -Parent $PSScriptRoot) 'android/engines/mihomo'
$inputs = @('easytier-release.json', 'engine_android.go', 'go.mod', 'go.sum', 'profile.go', 'quick_rule.go', 'scope.go')
$files = foreach ($name in $inputs) {
    [ordered]@{
        file = $name
        sha256 = (Get-FileHash -LiteralPath (Join-Path $source $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}
$sourceHashes = foreach ($file in $files) { $file.sha256.ToUpperInvariant() }
$fingerprint = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
    [Text.Encoding]::UTF8.GetBytes($sourceHashes -join "`n")
)).ToLowerInvariant()
$module = 'routingstudio.android/mihomo'
$version = "v0.0.0-rs.$($fingerprint.Substring(0, 20))"
$members = [Collections.Generic.SortedDictionary[string,string]]::new([StringComparer]::Ordinal)
foreach ($file in $files) { $members.Add("$module@$version/$($file.file)", $file.sha256) }
$summary = foreach ($entry in $members.GetEnumerator()) { "$($entry.Value)  $($entry.Key)`n" }
$checksum = 'h1:' + [Convert]::ToBase64String(
    [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($summary -join ''))
)

[pscustomobject]@{
    Source = $source
    Inputs = $inputs
    Files = @($files)
    EasyTier = Get-Content -LiteralPath (Join-Path $source 'easytier-release.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    Module = $module
    Version = $version
    Checksum = $checksum
}
