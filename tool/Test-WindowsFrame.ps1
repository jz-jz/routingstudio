#Requires -Version 7.0
param(
    [string] $NativeTestDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) 'build/windows/x64/native-tests/Release')
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$stage = Join-Path $repo ('build/.tmp/runtime-pointer-' + [guid]::NewGuid().ToString('N'))
$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $NativeTestDirectory 'routingstudio_windows_frame_test.exe'))
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $start.RedirectStandardError = $true
# 窗口和指针测试不需要提权，必须取得真实子进程退出码后再回收目录。
$start.Environment['__COMPAT_LAYER'] = 'RunAsInvoker'
$start.ArgumentList.Add($stage)
$process = $null
try {
    $process = [Diagnostics.Process]::Start($start)
    $output = $process.StandardOutput.ReadToEndAsync()
    $errorOutput = $process.StandardError.ReadToEndAsync()
    if (!$process.WaitForExit(30000)) { throw 'Windows 窗口与版本指针验收超时。' }
    Write-Output ($output.GetAwaiter().GetResult())
    if ($process.ExitCode) {
        throw "Windows 窗口与版本指针验收失败（退出码 0x$($process.ExitCode.ToString('X8'))）：$($errorOutput.GetAwaiter().GetResult())"
    }
} finally {
    if ($process) {
        if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
        $process.Dispose()
    }
    & (Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1') -Path $stage
}
