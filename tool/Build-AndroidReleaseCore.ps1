param([Parameter(Mandatory)][string] $EasyTierRebuild)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$core = & (Join-Path $PSScriptRoot 'Get-AndroidCoreBuildSpec.ps1')
$source = $core.Source
$pin = $core.EasyTier
$rebuild = (Resolve-Path -LiteralPath $EasyTierRebuild).Path
$output = [IO.Directory]::CreateDirectory((Join-Path $repo 'build')).FullName
$staging = Join-Path $output "android-release-core/$([Guid]::NewGuid().ToString('N'))"
try {
    [void][IO.Directory]::CreateDirectory($staging)
    $module = $core.Module
    $inputs = $core.Inputs
    $version = $core.Version
    $proxy = [IO.Directory]::CreateDirectory((Join-Path $staging 'proxy')).FullName
    $versionDir = [IO.Directory]::CreateDirectory((Join-Path $proxy "$module/@v")).FullName
    $artifactPath = Join-Path $output 'routingstudio-mihomo-release.aar'
    $stagedArtifact = Join-Path $staging 'routingstudio-mihomo-release.aar'

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::Open((Join-Path $versionDir "$version.zip"), [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $inputs) {
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive, (Join-Path $source $name), "$module@$version/$name"
            ) | Out-Null
        }
    } finally { $archive.Dispose() }
    Copy-Item -LiteralPath (Join-Path $source 'go.mod') -Destination (Join-Path $versionDir "$version.mod")
    [IO.File]::WriteAllText((Join-Path $versionDir "$version.info"), "{`"Version`":`"$version`",`"Time`":`"1970-01-01T00:00:00Z`"}")
    [IO.File]::WriteAllText((Join-Path $staging 'go.mod'), @"
module routingstudio.android/releasebuilder

go 1.27.4

require (
    $module $version
    golang.org/x/mobile v0.0.0-20261117202452-47699113848a
)
"@)
    Copy-Item -LiteralPath (Join-Path $source 'go.sum') -Destination (Join-Path $staging 'go.sum')

    $saved = @{}
    foreach ($name in 'GOPROXY', 'GONOSUMDB', 'GONOPROXY', 'GOWORK', 'GOFLAGS') {
        $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    }
    Push-Location $staging
    try {
        $upstream = $saved.GOPROXY
        if (!$upstream) {
            $upstream = go env GOPROXY
            if ($LASTEXITCODE) { throw 'Go is not available.' }
        }
        $env:GOWORK = 'off'
        $env:GOFLAGS = '-buildvcs=false'
        $sourceModule = go mod edit -json (Join-Path $source 'go.mod') | ConvertFrom-Json
        if ($LASTEXITCODE) { throw 'Could not read routing-core module metadata.' }
        $pinnedSource = @($sourceModule.Require | Where-Object { $_.Path -ceq $pin.module -and $_.Version -ceq $pin.sourceVersion })
        if ($pinnedSource.Count -ne 1 -or @($sourceModule.Replace | Where-Object { $_.Old.Path -ceq $pin.module }).Count) {
            throw 'The routing core and EasyTier release lock disagree.'
        }
        Push-Location $source
        try {
            $download = go mod download -json "$($pin.module)@$($pin.sourceVersion)"
            if ($LASTEXITCODE) { throw "Could not read the pinned upstream EasyTier module: $($download -join ' ')" }
            $published = ($download -join "`n") | ConvertFrom-Json
        } finally { Pop-Location }
        if ($published.Sum -cne $pin.sourceChecksum -or $published.GoModSum -cne $pin.goModChecksum) {
            throw 'The upstream EasyTier module does not match its source lock.'
        }
        & (Join-Path $PSScriptRoot 'New-AndroidEasyTierModule.ps1') -Pin $pin -Rebuild $rebuild `
            -UpstreamZip $published.Zip -Proxy $proxy -CheckCache (Join-Path $staging 'easytier-check')

        $env:GOPROXY = "$(([uri]$proxy).AbsoluteUri),$upstream"
        $env:GONOSUMDB = ((@($saved.GONOSUMDB, $module, $pin.module) | Where-Object { $_ }) -join ',')
        $env:GONOPROXY = 'none'
        foreach ($replacement in $sourceModule.Replace) {
            if (!$replacement.New.Version) { throw 'A release dependency may not use a local replacement.' }
            $old = $replacement.Old.Path
            if ($replacement.Old.Version) { $old += "@$($replacement.Old.Version)" }
            go mod edit "-replace=$old=$($replacement.New.Path)@$($replacement.New.Version)"
            if ($LASTEXITCODE) { throw 'Could not preserve a pinned routing-core replacement.' }
        }
        go mod edit "-replace=$($pin.module)@$($pin.sourceVersion)=$($pin.module)@$($pin.version)"
        if ($LASTEXITCODE) { throw 'Could not lock the rebuilt EasyTier module for Android.' }
        [IO.File]::AppendAllText((Join-Path $staging 'go.sum'),
            "$($pin.module) $($pin.version) $($pin.checksum)`n$($pin.module) $($pin.version)/go.mod $($pin.goModChecksum)`n")
        $localModule = go mod download -json $module
        if ($LASTEXITCODE) { throw 'Could not resolve the versioned Android release sources.' }
        $resolvedLocal = ($localModule -join "`n") | ConvertFrom-Json
        if ($resolvedLocal.Sum -cne $core.Checksum) { throw 'Versioned Android source archive does not match the source files.' }
        go mod verify
        if ($LASTEXITCODE) { throw 'Routing-core module verification failed.' }
        gomobile bind '-target=android/arm64,android/amd64' -androidapi 29 -tags 'cmfa,with_gvisor' `
            -trimpath '-ldflags=-s -w' -javapkg com.routingstudio.engine -o $stagedArtifact $module
        if ($LASTEXITCODE) { throw 'Android routing-core binding failed.' }
        Copy-Item -LiteralPath $stagedArtifact -Destination $artifactPath -Force
        Write-Output $artifactPath
    } finally {
        Pop-Location
        foreach ($entry in $saved.GetEnumerator()) {
            if ($null -eq $entry.Value) {
                Remove-Item -LiteralPath "Env:$($entry.Key)" -ErrorAction SilentlyContinue
            } else {
                [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
            }
        }
    }
} finally {
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $staging
}
