param(
    [Parameter(Mandatory)][string] $EasyTierModule,
    [Parameter(Mandatory)][string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$core = & (Join-Path $PSScriptRoot 'Get-AndroidCoreBuildSpec.ps1')
$source = (Resolve-Path -LiteralPath $EasyTierModule).Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'OutputDirectory must be new.' }

$metadata = go mod edit -json (Join-Path $source 'go.mod')
if ($LASTEXITCODE) { throw 'Could not read the replacement EasyTier module.' }
$module = ($metadata -join "`n") | ConvertFrom-Json
if ($module.Module.Path -cne $core.EasyTier.module -or
    !(Test-Path -LiteralPath (Join-Path $source 'internal/artifact/easytier_core.wasm') -PathType Leaf)) {
    throw 'Provide an EasyTier Go source module with its generated WASM.'
}

$staging = Join-Path $repo "build/android-relink/$([Guid]::NewGuid().ToString('N'))"
try {
    [void][IO.Directory]::CreateDirectory($staging)
    foreach ($name in $core.Inputs) {
        Copy-Item -LiteralPath (Join-Path $core.Source $name) -Destination $staging
    }
    $artifact = 'routingstudio-mihomo-dev.aar'
    $stagedArtifact = Join-Path $staging $artifact

    $saved = @{}
    foreach ($name in 'GOWORK', 'GOFLAGS') {
        $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    }
    Push-Location $staging
    try {
        $env:GOWORK = 'off'
        $env:GOFLAGS = '-buildvcs=false'
        go mod edit "-replace=$($core.EasyTier.module)=$source"
        if ($LASTEXITCODE) { throw 'Could not select the replacement EasyTier source module.' }
        gomobile bind '-target=android/arm64,android/amd64' -androidapi 29 -tags 'cmfa,with_gvisor' `
            -trimpath -javapkg com.routingstudio.engine -o $stagedArtifact .
        if ($LASTEXITCODE) { throw 'Could not build the relinked Android development core.' }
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

    if (Test-Path -LiteralPath $output) { throw 'OutputDirectory must be new.' }
    [void][IO.Directory]::CreateDirectory($output)
    $destination = Join-Path $output $artifact
    [IO.File]::Copy($stagedArtifact, $destination, $false)
    Write-Output $destination
} finally {
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $staging
}
