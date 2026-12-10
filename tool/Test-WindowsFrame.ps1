#Requires -Version 7.0
param(
    [string] $NativeTestDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'build/windows/x64/native-tests/Release')
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$stage = Join-Path $repo ('build/.tmp/runtime-pointer-' + [guid]::NewGuid().ToString('N'))
try {
    & (Join-Path $NativeTestDirectory 'routingstudio_windows_frame_test.exe') $stage
    if ($LASTEXITCODE) { throw 'Windows 窗口与版本指针验收失败。' }
} finally {
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $stage
}
