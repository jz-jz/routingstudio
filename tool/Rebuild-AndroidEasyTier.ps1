param(
    [Parameter(Mandatory)][string] $EasyTierSource,
    [Parameter(Mandatory)][string] $HickorySourceArchive,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][string] $WasmOpt,
    [Parameter(Mandatory)][string] $Protoc,
    [Parameter(Mandatory)][string] $ProtocGenGo,
    [string] $Cargo = 'cargo',
    [string] $CargoTargetDirectory,
    [switch] $Offline
)

$ErrorActionPreference = 'Stop'
$core = & (Join-Path $PSScriptRoot 'Get-AndroidCoreBuildSpec.ps1')
$pin = $core.EasyTier
$checkout = (Resolve-Path -LiteralPath $EasyTierSource).Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
if (Test-Path -LiteralPath $output) { throw 'OutputDirectory must be new.' }

$commit = git -C $checkout rev-parse HEAD
if ($LASTEXITCODE -or $commit -cne $pin.sourceCommit) {
    throw 'The EasyTier checkout does not match the release source commit.'
}
$dirty = git -C $checkout status --porcelain
if ($LASTEXITCODE -or $dirty) { throw 'The EasyTier source checkout must be clean.' }
$sourceEpoch = git -C $checkout show -s --format=%ct $commit
if ($LASTEXITCODE -or $sourceEpoch -cnotmatch '^\d+$') { throw 'Could not determine the source timestamp.' }

function Assert-RebuildInput([string] $File, [string] $Expected) {
    if ((Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash -ine $Expected) {
        throw "EasyTier rebuild input does not match the lock: $(Split-Path -Leaf $File)"
    }
}

$rustInputs = $pin.rustInputs
$cargoPatch = Join-Path $core.Source $rustInputs.cargoLockPatch.file
$hickoryPatch = Join-Path $core.Source $rustInputs.hickory.patch.file
$hickoryArchive = (Resolve-Path -LiteralPath $HickorySourceArchive).Path
Assert-RebuildInput $cargoPatch $rustInputs.cargoLockPatch.sha256
Assert-RebuildInput $hickoryPatch $rustInputs.hickory.patch.sha256
Assert-RebuildInput $hickoryArchive $rustInputs.hickory.crateSha256

$wasmTool = (Resolve-Path -LiteralPath $WasmOpt).Path
$protobuf = (Resolve-Path -LiteralPath $Protoc).Path
$goPlugin = (Resolve-Path -LiteralPath $ProtocGenGo).Path
$rustVersion = & $Cargo '+1.95.0' --version
if ($LASTEXITCODE -or $rustVersion -cnotmatch '^cargo 1\.95\.0 ') { throw 'Cargo 1.95.0 is required.' }
$optVersion = & $wasmTool --version
if ($LASTEXITCODE -or $optVersion -cnotmatch '^wasm-opt version 131 ') { throw 'Binaryen 131 is required.' }
$protoVersion = & $protobuf --version
if ($LASTEXITCODE -or $protoVersion -cne 'libprotoc 35.1') { throw 'protoc 35.1 is required.' }
$pluginVersion = & $goPlugin --version
if ($LASTEXITCODE -or $pluginVersion -cnotmatch '^protoc-gen-go(?:\.exe)? v1\.36\.11$') {
    throw 'protoc-gen-go 1.36.11 is required.'
}

$repo = Split-Path -Parent $PSScriptRoot
$staging = Join-Path $repo "build/android-easytier-rebuild/$([Guid]::NewGuid().ToString('N'))"
try {
    [void][IO.Directory]::CreateDirectory($staging)
    $source = [IO.Directory]::CreateDirectory((Join-Path $staging 'source')).FullName
    $sourceArchive = Join-Path $staging 'easytier-source.tar'
    git -C $checkout -c core.autocrlf=false archive --format=tar "--output=$sourceArchive" $commit
    if ($LASTEXITCODE) { throw 'Could not export the pinned EasyTier sources.' }
    tar -xf $sourceArchive -C $source
    if ($LASTEXITCODE) { throw 'Could not extract the pinned EasyTier sources.' }
    $cargoLock = Join-Path $source 'Cargo.lock'
    Assert-RebuildInput $cargoLock $rustInputs.upstreamCargoLockSha256
    $sourcePrefix = [IO.Path]::GetRelativePath($repo, $source).Replace('\', '/')
    git -C $repo -c core.autocrlf=false -c core.longpaths=true apply --no-index --unidiff-zero --whitespace=error-all "--directory=$sourcePrefix" $cargoPatch
    if ($LASTEXITCODE) { throw 'Could not apply the pinned EasyTier Cargo lock patch.' }
    Assert-RebuildInput $cargoLock $rustInputs.cargoLockSha256

    $vendor = [IO.Directory]::CreateDirectory((Join-Path $source 'routingstudio-vendor')).FullName
    tar -xf $hickoryArchive -C $vendor
    if ($LASTEXITCODE) { throw 'Could not extract the pinned Hickory source.' }
    $hickorySource = Join-Path $vendor "hickory-proto-$($rustInputs.hickory.version)"
    $hickoryPrefix = [IO.Path]::GetRelativePath($repo, $hickorySource).Replace('\', '/')
    git -C $repo -c core.autocrlf=false -c core.longpaths=true apply --no-index --whitespace=error-all "--directory=$hickoryPrefix" $hickoryPatch
    if ($LASTEXITCODE) { throw 'Could not apply the pinned Hickory source patch.' }
    $hickoryOverride = 'patch.crates-io.hickory-proto.path="' + $hickorySource.Replace('\', '/') + '"'

    $overlay = [IO.Directory]::CreateDirectory((Join-Path $staging 'overlay')).FullName
    $target = if ($CargoTargetDirectory) {
        $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($CargoTargetDirectory)
    } else { Join-Path $staging 'target' }
    $cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $env:USERPROFILE '.cargo' }
    $cargoRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($cargoHome)
    $remapFlags = @(
        "--remap-path-prefix=$source=/workspace/EasyTier"
        foreach ($prefix in @($cargoRoot, $cargoRoot.Replace('\', '/')) | Select-Object -Unique) {
            "--remap-path-prefix=$prefix=/cargo"
        }
        foreach ($prefix in @($target, $target.Replace('\', '/')) | Select-Object -Unique) {
            "--remap-path-prefix=$prefix=/cargo-target"
        }
    )
    $saved = @{}
    foreach ($name in 'CARGO_TARGET_DIR', 'RUSTFLAGS', 'CARGO_ENCODED_RUSTFLAGS', 'PROTOC', 'SOURCE_DATE_EPOCH') {
        $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    }
    Push-Location $source
    try {
        $env:CARGO_TARGET_DIR = $target
        $env:RUSTFLAGS = $null
        $env:CARGO_ENCODED_RUSTFLAGS = $remapFlags -join [char]0x1f
        $env:PROTOC = $protobuf
        $env:SOURCE_DATE_EPOCH = $sourceEpoch
        $options = @('build', '--config', $hickoryOverride, '--locked', '--jobs', '2', '--release', '--target', 'wasm32-wasip1',
            '-p', 'easytier-core', '--no-default-features',
            '--features', 'management,proxy-smoltcp-stack,wasi-crypto-offload,aes-gcm,tcp-hole-punch')
        if ($Offline) { $options += '--offline' }
        & $Cargo '+1.95.0' @options
        if ($LASTEXITCODE) { throw 'The EasyTier WASI build failed.' }
    } finally {
        Pop-Location
        foreach ($setting in $saved.GetEnumerator()) {
            if ($null -eq $setting.Value) {
                Remove-Item -LiteralPath "Env:$($setting.Key)" -ErrorAction SilentlyContinue
            } else {
                [Environment]::SetEnvironmentVariable($setting.Key, $setting.Value)
            }
        }
    }

    $artifactDir = [IO.Directory]::CreateDirectory((Join-Path $overlay 'internal/artifact')).FullName
    $wasm = Join-Path $artifactDir 'easytier_core.wasm'
    & $wasmTool -O4 --enable-bulk-memory --enable-bulk-memory-opt --enable-nontrapping-float-to-int `
        (Join-Path $target 'wasm32-wasip1/release/easytier_core.wasm') -o $wasm
    if ($LASTEXITCODE) { throw 'Binaryen could not optimize the EasyTier WASM.' }
    $wasmHash = (Get-FileHash -LiteralPath $wasm).Hash.ToLowerInvariant()
    if ($wasmHash -cne $pin.wasmSha256) { throw 'Rebuilt EasyTier WASM does not match the release lock.' }

    $protoRoot = Join-Path $source 'easytier-proto/proto'
    $mappings = [ordered]@{
        annotations = 'easytier'; common = 'common'; core_config = 'core_config'; error = 'error'; acl = 'acl'
        peer_rpc = 'peer_rpc'; api_instance = 'api/instance'; api_config = 'api/config'
        api_manage = 'api/manage'; web = 'web'
    }
    $protocArgs = @("-I$protoRoot", "--plugin=protoc-gen-go=$goPlugin", "--go_out=$overlay", "--go_opt=module=$($pin.module)")
    foreach ($name in $mappings.Keys) { $protocArgs += "--go_opt=M$name.proto=$($pin.module)/proto/$($mappings[$name])" }
    foreach ($name in $mappings.Keys) { $protocArgs += Join-Path $protoRoot "$name.proto" }
    & $protobuf @protocArgs
    if ($LASTEXITCODE) { throw 'Could not generate Go protobuf bindings.' }

    $digest = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
    try {
        foreach ($name in $mappings.Keys | Where-Object { $_ -cne 'core_config' }) {
            $digest.AppendData([Text.Encoding]::UTF8.GetBytes("$name.proto`0"))
            $digest.AppendData([IO.File]::ReadAllBytes((Join-Path $protoRoot "$name.proto")))
            $digest.AppendData([byte[]]@(0))
        }
        $schemaHash = [Convert]::ToHexString($digest.GetHashAndReset()).ToLowerInvariant()
    } finally { $digest.Dispose() }

    function Write-Provenance([string] $File, [string] $Package, [string] $CommitName, [string] $HashName, [string] $Hash) {
        $code = "// Code generated by go generate; DO NOT EDIT.`n`npackage $Package`n`nconst (`n`t$CommitName = `"$commit`"`n`t$HashName = `"$Hash`"`n)`n"
        [IO.File]::WriteAllText($File, $code, [Text.UTF8Encoding]::new($false))
        gofmt -w $File
        if ($LASTEXITCODE) { throw 'Could not format the generated EasyTier provenance.' }
    }
    Write-Provenance (Join-Path $artifactDir 'provenance.go') 'artifact' 'Commit' 'SHA256' $wasmHash
    Write-Provenance (Join-Path $overlay 'proto/provenance.go') 'proto' 'EasyTierCommit' 'SchemaSHA256' $schemaHash

    $previousProxy = $env:GOPROXY
    $previousWorkspace = $env:GOWORK
    Push-Location $core.Source
    try {
        $env:GOWORK = 'off'
        if ($Offline) { $env:GOPROXY = 'off' }
        $download = go mod download -json "$($pin.module)@$($pin.sourceVersion)"
        if ($LASTEXITCODE) { throw 'Could not read the pinned upstream EasyTier module.' }
        $published = ($download -join "`n") | ConvertFrom-Json
        if ($published.Sum -cne $pin.sourceChecksum -or $published.GoModSum -cne $pin.goModChecksum) {
            throw 'The published EasyTier module differs from the source lock.'
        }
        $proxy = [IO.Directory]::CreateDirectory((Join-Path $staging 'proxy')).FullName
        & (Join-Path $PSScriptRoot 'New-AndroidEasyTierModule.ps1') -Pin $pin -Rebuild $overlay `
            -UpstreamZip $published.Zip -Proxy $proxy -CheckCache (Join-Path $staging 'check-cache')
    } finally {
        Pop-Location
        $env:GOPROXY = $previousProxy
        $env:GOWORK = $previousWorkspace
    }

    if (Test-Path -LiteralPath $output) { throw 'OutputDirectory must be new.' }
    foreach ($file in $pin.generatedFiles) {
        $destination = Join-Path $output $file
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $destination))
        [IO.File]::Copy((Join-Path $overlay $file), $destination, $false)
    }
    Write-Output $output
} finally {
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $staging
}
