param(
    [string] $Flutter = 'flutter',
    [switch] $BuildNativeTests
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$flutterCommand = (Get-Command $Flutter -CommandType Application | Select-Object -First 1).Source
Push-Location $repo
try {
    & (Join-Path $PSScriptRoot 'Invoke-PortableFlutterAot.ps1') -Build {
        & $flutterCommand build windows --release --no-pub
        if ($LASTEXITCODE) { throw 'The Windows Flutter build failed.' }
        if ($BuildNativeTests) {
            $targets = @(
                'routingstudio_windows_tray_test', 'routingstudio_windows_frame_test', 'routingstudio_windows_portable_test'
            )
            & cmake --build build/windows/x64 --config Release --target @targets
            if ($LASTEXITCODE) { throw 'The Windows native test targets failed to build.' }
        }
    }
} finally { Pop-Location }
