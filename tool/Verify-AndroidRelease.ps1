[CmdletBinding(DefaultParameterSetName = 'Split')]
param(
    [Parameter(Mandatory)][string] $Directory,
    [Parameter(Mandatory, ParameterSetName = 'Split')]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string] $VersionName,
    [Parameter(Mandatory, ParameterSetName = 'Universal')]
    [ValidatePattern('^RoutingStudio-\d+\.\d+\.\d+-Android\.apk$')]
    [string] $ApkName,
    [Parameter(Mandatory)][ValidateRange(1, 2100000000)][int] $VersionCode,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $SignerSha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string] $NoticesSha256,
    [Parameter(Mandatory)][string] $BuildTools,
    [Parameter(Mandatory)][string] $ReadElf,
    [Parameter(Mandatory)][string] $Go,
    [string] $CoreInventoryPath,
    [switch] $RejectTestSigner,
    [switch] $RequirePublicationNotices
)

$ErrorActionPreference = 'Stop'
$directoryPath = (Resolve-Path -LiteralPath $Directory).Path
$buildToolsPath = (Resolve-Path -LiteralPath $BuildTools).Path
$readElfPath = (Resolve-Path -LiteralPath $ReadElf).Path
$goPath = (Resolve-Path -LiteralPath $Go).Path
$signer = Join-Path $buildToolsPath 'apksigner.bat'
$aapt = Join-Path $buildToolsPath 'aapt2.exe'
$core = & (Join-Path $PSScriptRoot 'Get-AndroidCoreBuildSpec.ps1')
$easyTier = $core.EasyTier
$rawModule = & $goPath mod edit -json (Join-Path $core.Source 'go.mod')
if ($LASTEXITCODE) { throw 'Could not read the Android routing-core module lock.' }
$goModule = ($rawModule -join "`n") | ConvertFrom-Json
$lockedVersions = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
foreach ($required in $goModule.Require) { $lockedVersions.Add($required.Path, $required.Version) }
$lockedSums = [Collections.Generic.HashSet[string]]::new(
    [string[]](Get-Content -LiteralPath (Join-Path $core.Source 'go.sum') -Encoding UTF8),
    [StringComparer]::Ordinal
)
[void]$lockedSums.Add("$($easyTier.module) $($easyTier.version) $($easyTier.checksum)")
$lockedReplacements = @($goModule.Replace | Where-Object { $_ }) + @{
    Old = @{ Path = $easyTier.module; Version = $easyTier.sourceVersion }
    New = @{ Path = $easyTier.module; Version = $easyTier.version }
}
$inventory = [Collections.Generic.List[object]]::new()
$inventoryOutput = if ($CoreInventoryPath) {
    $path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($CoreInventoryPath)
    $releasePrefix = [IO.Path]::TrimEndingDirectorySeparator($directoryPath) + [IO.Path]::DirectorySeparatorChar
    if ($path.StartsWith($releasePrefix, [StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $path)) {
        throw 'CoreInventoryPath must be new and outside the APK release directory.'
    }
    $path
}

if ($PSCmdlet.ParameterSetName -eq 'Universal') {
    $VersionName = [regex]::Match($ApkName, '\d+\.\d+\.\d+').Value
    $artifacts = @(@{ Name = $ApkName; Code = $VersionCode; Abis = @('arm64-v8a', 'x86_64') })
} else {
    if ($VersionCode -gt 2099996000) { throw 'The base version code leaves no room for the Flutter ABI offset.' }
    $artifacts = @(
        @{ Name = "RoutingStudio-$VersionName-Android-arm64-v8a.apk"; Code = $VersionCode + 2000; Abis = @('arm64-v8a') }
        @{ Name = "RoutingStudio-$VersionName-Android-x86_64.apk"; Code = $VersionCode + 4000; Abis = @('x86_64') }
    )
}
$expected = @(foreach ($artifact in $artifacts) { $artifact.Name; "$($artifact.Name).sha256" })
$children = @(Get-ChildItem -LiteralPath $directoryPath -Force)
if ($children.Count -ne $expected.Count -or
    @($children | Where-Object {
        $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        $_.Name -cnotin $expected
    }).Count) {
    throw "Expected exactly these release files: $($expected -join ', ')."
}

Add-Type -AssemblyName System.IO.Compression.FileSystem

function Read-CoreDependencies([string] $Binary, [string] $Abi) {
    $json = & $goPath version -m -json $Binary
    if ($LASTEXITCODE) { throw "Could not read Go build metadata: $Abi" }
    $info = ($json -join "`n") | ConvertFrom-Json
    $architecture = if ($Abi -ceq 'arm64-v8a') { 'arm64' } else { 'amd64' }
    $settings = @{}
    foreach ($setting in $info.Settings) { $settings[$setting.Key] = $setting.Value }
    if ($info.GoVersion -cne "go$($goModule.Go)" -or
        $settings.GOOS -cne 'android' -or $settings.GOARCH -cne $architecture -or
        $settings.'-trimpath' -cne 'true' -or $settings.'-tags' -cne 'cmfa,with_gvisor') {
        throw "Routing core toolchain, target or build options differ from the release: $Abi"
    }
    $local = @($info.Deps | Where-Object Path -CEQ $core.Module)
    if ($local.Count -ne 1 -or $local[0].Replace -or $local[0].Version -cne $core.Version -or
        $local[0].Sum -cne $core.Checksum) {
        throw "Routing core must match the current versioned source without local module paths: $Abi"
    }
    $embeddedEasyTier = @($info.Deps | Where-Object Path -CEQ $easyTier.module)
    if ($embeddedEasyTier.Count -ne 1 -or $embeddedEasyTier[0].Version -cne $easyTier.sourceVersion -or
        $embeddedEasyTier[0].Replace.Path -cne $easyTier.module -or
        $embeddedEasyTier[0].Replace.Version -cne $easyTier.version -or
        $embeddedEasyTier[0].Replace.Sum -cne $easyTier.checksum) {
        throw "Routing core does not contain the pinned EasyTier release rebuild: $Abi"
    }

    $dependencies = foreach ($module in $info.Deps) {
        if ($module.Path -ceq $core.Module) { continue }
        if (!$lockedVersions.ContainsKey($module.Path) -or $lockedVersions[$module.Path] -cne $module.Version) {
            throw "Routing-core dependency version differs from go.mod: $Abi"
        }
        $replacement = @($lockedReplacements | Where-Object {
            $_.Old.Path -ceq $module.Path -and (!$_.Old.Version -or $_.Old.Version -ceq $module.Version)
        })
        $effective = $module
        if ($module.Replace) {
            $effective = $module.Replace
            if ($replacement.Count -ne 1 -or $effective.Path -cne $replacement[0].New.Path -or
                $effective.Version -cne $replacement[0].New.Version) {
                throw "Routing-core dependency replacement differs from the release locks: $Abi"
            }
        } elseif ($replacement.Count) {
            throw "Routing-core dependency is missing its release replacement: $Abi"
        }
        if (!$effective.Version -or !$lockedSums.Contains("$($effective.Path) $($effective.Version) $($effective.Sum)")) {
            throw "Routing-core dependency is not pinned by the release locks: $Abi"
        }
        [ordered]@{
            importModule = $module.Path
            importVersion = $module.Version
            sourceModule = $effective.Path
            sourceVersion = $effective.Version
            goChecksum = $effective.Sum
        }
    }
    [ordered]@{ toolchain = $info.GoVersion; moduleChecksum = $local[0].Sum; dependencies = @($dependencies) }
}

function Test-ReleaseApk([string] $Name, [int] $Code, [string[]] $Abis) {
    $apk = Join-Path $directoryPath $Name
    $nativeApk = if ($apk.StartsWith('\\')) { '\\?\UNC\' + $apk.Substring(2) } else { '\\?\' + $apk }
    $actual = (Get-FileHash -LiteralPath $apk -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksum = (Get-Content -LiteralPath "$apk.sha256" -Raw -Encoding UTF8).TrimEnd("`r", "`n")
    if ($checksum -cne "$actual  $Name") { throw "APK checksum or checksum filename differs: $Name" }

    $signature = & $signer verify --verbose --print-certs -Werr $apk
    if ($LASTEXITCODE -ne 0) { throw 'Android APK signature verification failed.' }
    if ($RejectTestSigner -and ($signature -match '^Signer #\d+ certificate DN: .*CN=RoutingStudio Test Only(?:,|$)')) {
        throw 'A local test certificate cannot be used for a public release.'
    }
    $certificates = @($signature | Select-String -Pattern '^Signer #\d+ certificate SHA-256 digest: ([a-fA-F0-9]{64})$')
    if ($certificates.Count -ne 1 -or
        $certificates[0].Matches[0].Groups[1].Value -ne $SignerSha256 -or
        ($signature -match '^Signer #\d+ certificate DN: .*CN=Android Debug(?:,|$)') -or
        -not ($signature -cmatch '^Verified using v(?:2|3(?:\.1)?) scheme \(APK Signature Scheme v[23](?:\.1)?\): true$')) {
        throw 'APK must have a v2 or v3 signature from the pinned release certificate.'
    }
    & (Join-Path $buildToolsPath 'zipalign.exe') -c -P 16 4 $nativeApk
    if ($LASTEXITCODE -ne 0) { throw 'APK ZIP entries do not satisfy 16 KiB native alignment.' }

    $badging = & $aapt dump badging $nativeApk
    if ($LASTEXITCODE -ne 0) { throw 'Android APK metadata could not be read.' }
    $package = "package: name='com.routingstudio.routing_studio' versionCode='$Code' versionName='$VersionName'"
    $nativeCode = "native-code: '$($Abis -join "' '")'"
    if (-not ($badging | Where-Object { $_.StartsWith("$package ", [StringComparison]::Ordinal) }) -or
        -not ($badging -cmatch "^launchable-activity: name='com\.routingstudio\.routing_studio\.MainActivity'") -or
        $nativeCode -cnotin $badging) {
        throw "APK package, version, launcher or ABI does not match the release: $Name"
    }
    if ($badging -cmatch '^application-debuggable$|^uses-permission[^:]*: name=''android.permission.QUERY_ALL_PACKAGES''') {
        throw 'APK is debuggable or requests broad package visibility.'
    }

    $manifest = & $aapt dump xmltree --file AndroidManifest.xml $nativeApk
    if ($LASTEXITCODE -ne 0) { throw 'Android APK manifest could not be read.' }
    if ($manifest -cmatch '^ +A: http://schemas\.android\.com/apk/res/android:(?:testOnly|debuggable)\([^)]*\)=true$') {
        throw 'The manifest marks the APK as debuggable or test-only.'
    }
    if (-not ($manifest -cmatch '^ +A: https?://schemas\.android\.com/apk/res/android:allowBackup\([^)]*\)=false$')) {
        throw 'The app must disable backup of its private routing configuration.'
    }
    & (Join-Path $PSScriptRoot 'Assert-AndroidVpnManifest.ps1') -XmlTree $manifest

    $archive = [IO.Compression.ZipFile]::OpenRead($apk)
    $libraryPath = $null
    try {
        $noticeOptions = @{ Archive = $archive; NoticesSha256 = $NoticesSha256 }
        if ($RequirePublicationNotices) { $noticeOptions.PublicationVersion = $VersionName }
        & (Join-Path $PSScriptRoot 'Assert-AndroidEmbeddedNotices.ps1') @noticeOptions
        $requiredEntries = @('classes.dex') + @(foreach ($abi in $Abis) {
            foreach ($libraryName in 'libflutter.so', 'libapp.so', 'libgojni.so') { "lib/$abi/$libraryName" }
        })
        foreach ($required in $requiredEntries) {
            $entries = @($archive.Entries | Where-Object { $_.FullName -ceq $required })
            if ($entries.Count -ne 1 -or $entries[0].Length -eq 0) { throw "Missing or invalid APK entry: $required" }
        }
        $payloads = $archive.Entries.FullName -cmatch '(?i)\.(?:aab|apk|jks|keystore|key|pem|pkcs12|pfx|p12|log|ya?ml|zip)$|(?:^|/)(?:workspace\.json|local\.properties|key\.properties|\.env(?:\.[^/]+)?)$'
        if ($payloads) { throw 'APK contains a nested package, configuration, log or credential file.' }
        & (Join-Path $PSScriptRoot 'Assert-AndroidPayloadPrivacy.ps1') -Archive $archive

        $libraryPath = [IO.Path]::GetTempFileName()
        foreach ($library in @($archive.Entries | Where-Object { $_.FullName -cmatch '^lib/[^/]+/[^/]+\.so$' })) {
            $abi = $library.FullName.Split('/')[1]
            if ($abi -cnotin $Abis) { throw "Unexpected native architecture: $($library.FullName)" }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($library, $libraryPath, $true)
            $elf = & $readElfPath --file-header --program-headers --section-headers --wide $libraryPath
            $expectedMachine = if ($abi -ceq 'arm64-v8a') { 'AArch64' } else { 'Advanced Micro Devices X86-64|AMD x86-64' }
            if ($LASTEXITCODE -ne 0 -or -not ($elf -cmatch '^\s*Class:\s+ELF64$') -or
                -not ($elf -cmatch "^\s*Machine:\s+(?:$expectedMachine)$")) {
                throw "Native machine type does not match APK entry: $($library.FullName)"
            }
            $loads = @($elf | Where-Object { $_ -cmatch '^\s*LOAD\s+' })
            if (!$loads.Count -or @($loads | Where-Object {
                $_ -cnotmatch '\s0x([0-9a-fA-F]+)\s*$' -or [Convert]::ToUInt64($Matches[1], 16) -lt 16384
            }).Count) { throw "Native LOAD segment is not 16 KiB aligned: $($library.FullName)" }
            if ($library.Name -ceq 'libgojni.so' -and ($elf -cmatch '\s\.(?:z?debug_[^\s]+|symtab)\s')) {
                throw "Routing core contains debug symbols: $($library.FullName)"
            }
            if ($library.Name -ceq 'libgojni.so') {
                $build = Read-CoreDependencies -Binary $libraryPath -Abi $abi
                if ($inventoryOutput) {
                    $inventory.Add([ordered]@{
                        apk = $Name
                        apkSha256 = $actual
                        abi = $abi
                        nativeSha256 = (Get-FileHash -LiteralPath $libraryPath -Algorithm SHA256).Hash.ToLowerInvariant()
                        goBuild = $build
                    })
                }
            }
        }
    } finally {
        $archive.Dispose()
        if ($libraryPath) { [IO.File]::Delete($libraryPath) }
    }
    Write-Output "Verified $Name (version code $Code, SHA-256 $actual)."
}

foreach ($artifact in $artifacts) {
    Test-ReleaseApk -Name $artifact.Name -Code $artifact.Code -Abis $artifact.Abis
}
if ($inventoryOutput) {
    $report = [ordered]@{
        scope = 'Go build metadata from the Android routing library only; not a complete APK SBOM'
        releaseVersion = $VersionName
        embeddedNoticesSha256 = $NoticesSha256.ToLowerInvariant()
        localModule = $core.Module
        localModuleVersion = $core.Version
        localSourceFiles = $core.Files
        easyTierRelease = $easyTier
        builds = $inventory.ToArray()
    }
    $stream = [IO.File]::Open($inventoryOutput, 'CreateNew', 'Write', 'None')
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($report | ConvertTo-Json -Depth 8) + "`n")
        $stream.Write($bytes, 0, $bytes.Length)
    } finally { $stream.Dispose() }
    Write-Output $inventoryOutput
}
