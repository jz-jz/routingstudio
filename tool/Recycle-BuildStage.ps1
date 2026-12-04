param([Parameter(Mandatory)][string] $Path)

$ErrorActionPreference = 'Stop'
$repo = (Get-Item -LiteralPath (Split-Path -Parent $PSScriptRoot)).FullName
$buildRoot = [IO.Path]::Combine($repo, 'build')
$candidate = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
if (!$candidate.StartsWith($buildRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw '只能回收当前项目 build 下的临时子目录。'
}
if (!(Test-Path -LiteralPath $candidate)) { return }
$stage = Get-Item -LiteralPath $candidate -Force
if (!$stage.PSIsContainer) { throw '临时构建路径必须是目录。' }
for ($ancestor = $stage; $ancestor.FullName -ine $repo; $ancestor = $ancestor.Parent) {
    if ($ancestor.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw '不能通过目录链接回收构建文件。'
    }
}
Add-Type -AssemblyName Microsoft.VisualBasic
[Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory(
    $stage.FullName,
    [Microsoft.VisualBasic.FileIO.UIOption]::OnlyErrorDialogs,
    [Microsoft.VisualBasic.FileIO.RecycleOption]::SendToRecycleBin
)
if (Test-Path -LiteralPath $candidate) { throw '临时构建目录未完整移入回收站。' }
