#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $FlutterBundle,
    [Parameter(Mandatory)][string] $BridgePublish,
    [Parameter(Mandatory)][string] $RestoreAssets,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $WinDivertInputDirectory,
    [switch] $InstallerPayload
)

$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)
[Console]::InputEncoding = [Console]::OutputEncoding = $OutputEncoding = $utf8

function Get-RegularItem {
    param([string] $Path, [switch] $Directory)

    $item = Get-Item -LiteralPath $Path -Force
    if (($Directory -and $item -isnot [IO.DirectoryInfo]) -or (!$Directory -and $item -isnot [IO.FileInfo])) {
        throw "路径类型不符：$Path"
    }
    # 文件的上一级从 Directory 取得，目录才使用 Parent。
    for ($entry = $item; $null -ne $entry;) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "打包路径不能经过重解析点：$($entry.FullName)"
        }
        $entry = if ($entry -is [IO.FileInfo]) { $entry.Directory } else { $entry.Parent }
    }
    $item
}

function Get-RuntimePack {
    param([string] $BridgeDirectory, [string] $AssetsFile)

    $config = Get-RegularItem (Join-Path $BridgeDirectory 'RoutingBridge.runtimeconfig.json')
    $runtime = (Get-Content -LiteralPath $config.FullName -Raw -Encoding UTF8 | ConvertFrom-Json).runtimeOptions
    $framework = @($runtime.includedFrameworks | Where-Object name -CEQ 'Microsoft.NETCore.App')
    if ($framework.Count -ne 1 -or $framework[0].version -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+\z') {
        throw '桥接发布必须包含明确版本的自包含 .NET 运行时。'
    }
    $assetItem = Get-RegularItem $AssetsFile
    $assets = Get-Content -LiteralPath $assetItem.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    $packs = @($assets.project.frameworks.'net10.0'.downloadDependencies |
        Where-Object name -CEQ 'Microsoft.NETCore.App.Runtime.win-x64')
    if ($packs.Count -ne 1 -or $packs[0].version.TrimStart('[').TrimEnd(']').Split(',')[0].Trim() -cne $framework[0].version) {
        throw '本轮还原的 Windows x64 .NET 运行时版本与桥接发布不一致。'
    }
    $packPath = Join-Path $assets.project.restore.packagesPath "microsoft.netcore.app.runtime.win-x64/$($framework[0].version)"
    (Get-RegularItem $packPath -Directory).FullName
}

$repo = (Get-RegularItem (Split-Path -Parent $PSScriptRoot) -Directory).FullName
$build = Join-Path $repo 'build'
$provider = $drive = $null
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory, [ref]$provider, [ref]$drive)
if ($provider.Name -ne 'FileSystem') { throw 'OutputDirectory 必须是文件系统路径。' }
$output = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($output))
$buildPrefix = $build + [IO.Path]::DirectorySeparatorChar
if (!$output.StartsWith($buildPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputDirectory 必须位于当前项目的 build 目录之下。'
}
foreach ($part in $output.Substring($buildPrefix.Length).Split([IO.Path]::DirectorySeparatorChar)) {
    if ($part -match '[ .]\z' -or $part.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) {
        throw 'OutputDirectory 包含不安全的 Windows 路径段。'
    }
}
$null = Get-RegularItem ([IO.Path]::GetDirectoryName($output)) -Directory
if (Get-Item -LiteralPath $output -Force -ErrorAction SilentlyContinue) {
    throw 'OutputDirectory 已存在，请指定尚未创建的目录。'
}

$bundle = (Get-RegularItem $FlutterBundle -Directory).FullName
$bridge = (Get-RegularItem $BridgePublish -Directory).FullName
foreach ($source in $bundle, $bridge) {
    $sourcePrefix = $source.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    if ($output.StartsWith($sourcePrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'OutputDirectory 不能位于构建输入目录内。'
    }
}
$plan = & (Join-Path $PSScriptRoot 'Get-ReleasePlan.ps1') -Platform Windows
$app = Get-RegularItem (Join-Path $bundle 'RoutingStudio.exe')
if ($app.VersionInfo.ProductVersion -cne $plan.ProductVersion) {
    throw "RoutingStudio.exe 版本不符：应为 $($plan.ProductVersion)。"
}

$pack = Get-RuntimePack $bridge $RestoreAssets
$checkPayload = Join-Path $PSScriptRoot 'Assert-WindowsPayloadPrivacy.ps1'
$recycleStage = Join-Path $PSScriptRoot 'Recycle-BuildStage.ps1'
$tempRoot = [IO.Directory]::CreateDirectory((Join-Path $build '.tmp')).FullName
$null = Get-RegularItem $tempRoot -Directory
$driverStage = Join-Path $tempRoot "windows-drivers-$([guid]::NewGuid().ToString('N'))"
$created = $false
$completed = $false
try {
    $wintun = $null
    try {
        $wintun = & (Join-Path $PSScriptRoot 'Stage-Wintun.ps1') -OutputDirectory $driverStage
        $winDivert = & (Join-Path $PSScriptRoot 'Stage-WinDivert.ps1') -OutputDirectory (Join-Path $driverStage 'windivert') `
            -InputDirectory $WinDivertInputDirectory
        $files = [ordered]@{}
        foreach ($relative in (& $checkPayload -Layout)) {
            $source = if ($wintun.Files.Contains($relative)) {
                $wintun.Files[$relative]
            } elseif ($winDivert.Files.Contains($relative)) {
                $winDivert.Files[$relative]
            } elseif ($relative -clike 'bridge/*') {
                Join-Path $bridge $relative.Substring(7)
            } elseif ($relative -clike 'licenses/.NET-*') {
                Join-Path $pack $relative.Substring('licenses/.NET-'.Length)
            } elseif ($relative -ceq 'LICENSE' -or $relative -clike 'licenses/*') {
                Join-Path $repo $relative
            } else {
                Join-Path $bundle $relative
            }
            $files.Add($relative, (Get-RegularItem $source).FullName)
        }
        foreach ($file in Get-ChildItem -LiteralPath $bridge -File -Force -Filter '*.dll') {
            $files.Add("bridge/$($file.Name)", (Get-RegularItem $file.FullName).FullName)
        }
        & $checkPayload -RelativePaths @($files.Keys)

        $null = New-Item -ItemType Directory -Path $output
        $created = $true
        foreach ($entry in $files.GetEnumerator()) {
            $target = Join-Path $output $entry.Key
            $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            [IO.File]::Copy($entry.Value, $target)
        }
    } finally {
        if ($null -ne $wintun) { & $recycleStage -Path $wintun.OutputDirectory }
    }
    $runtimePaths = @(& $checkPayload -Directory $output -PassThru)
    if (!$InstallerPayload) {
        $sourceCommit = & git -C $repo rev-parse --verify HEAD
        if ($LASTEXITCODE -ne 0 -or $sourceCommit -cnotmatch '\A[a-f0-9]{40}\z') {
            throw '无法核验便携包来源的 40 位 Git HEAD。'
        }
        $sourceChanges = @(& git --no-optional-locks -C $repo status --porcelain=v1 --untracked-files=normal)
        if ($LASTEXITCODE -ne 0) {
            throw '无法核验便携包来源工作区是否包含未提交差异。'
        }
        $sourceLabel = if ($sourceChanges.Count) {
            '本地未发布构建：工作区含未提交差异，以下 HEAD 仅为源码基线，不代表本包的完整对应源码。'
        } else {
            '本包对应的完整应用源码：'
        }
        $instructions = @"
RoutingStudio $($plan.ProductVersion) · Windows x64 · 免安装版

$sourceLabel
Git HEAD：$sourceCommit
https://github.com/jz-jz/routingstudio/tree/$sourceCommit

请保留整个文件夹并双击 RoutingStudio.exe。DLL、data 和 bridge 是必需运行文件，不需要安装开发 SDK。
Windows 需要 Microsoft Visual C++ x64 运行库；缺失时请从微软官方安装：https://aka.ms/vs/17/release/vc_redist.x64.exe
使用 RoutingStudio 自研分流和网关认证。随包的 Wintun 提供虚拟网卡，许可见 licenses/Wintun-Prebuilt-LICENSE.txt。
随包的 WinDivert 是按 LGPLv3 分发的抓包组件；原许可与重链接说明见 licenses/WinDivert-2.2.2-LICENSE.txt 和 licenses/WinDivert-2.2.2-SOURCE.md。

1. 在「配置」预览本机 Clash 配置或手动选文件，核对摘要后确认导入。
2. 在「规则」选择应用、添加网站并指定出口，点击「保存并启动」。
3. 默认「系统分流 · TUN」需要管理员权限。确认系统分流就绪后，应用流量会自动进入规则，无需逐个填写代理地址。
4. 在「连接」核对实际应用、目标、命中规则、出口和上下行字节。只有本工作台实际处理的流量才会显示。
5. 运行中修改规则、配置或端口后，点击「保存并应用」。已有连接保持原出口，新连接使用新规则。

高级模式「仅本地入口」需要在目标应用中手动配置「代理地址」页提供的 HTTP/SOCKS5 地址；监听成功不表示系统分流已启用。
「检测出口 IP」会通过所选入口和本机当前网络分别访问 ipify，失败时尝试 Cloudflare 和 Amazon 的 IP 检测服务；相应网站会看到请求的公网 IP。
命中 DIRECT 时，两边可能相同；网络失败会显示具体原因，不会伪造 IP。
UniVPN 站点可补填用户名后发起网关认证。勾选「记住密码」后，密码由当前用户的 Windows 凭据管理器保存，可在账号窗口更新或忘记；验证码和票据不持久化。网关认证成功只表示隧道建立；系统流量是否接入请查看独立状态。
如需在停止后再启动时自动认证，请为该站点的已保存认证配置授权。启动 TUN 后，只有流量命中该出口才会重新登录；仍按网关要求确认验证码或证书。
UniVPN 当前覆盖 Legacy/v1 的 IPv4 通道；具体网关兼容性以真实认证结果为准。纯 IPv6 目标请使用支持 IPv6 的直连或代理出口。HTTP/SOCKS5 出口只支持 TCP，不支持的配置会明确拒绝。

最小化或关闭窗口时，若托盘可用，程序会在后台继续运行。单击或双击托盘图标、再次打开程序可恢复窗口。
完全退出可在「配置」点击「退出程序」，或使用托盘右键菜单「退出 RoutingStudio」。未保存的规则会请求确认。
首次保存规则直接存入 bridge/workspace，不必额外选文件。连接日志只保存在内存中。
自建规则与 Clash 导入规则均可单独启停，保存后保持内容与顺序；出口别名仅影响显示。日志支持级别过滤并与搜索叠加。
连接报文默认不记录；在连接详情中手动开始后，仅采集后续数据且有内存上限。HTTPS 展示 TLS 密文，不解密，不自动保存到磁盘。
常规界面和路由核心更新可在连接期间应用，新连接使用新版，已有连接自然结束。升级网络宿主接口或驱动仍需一次维护重启；首次迁入常驻宿主也需正常退出并重新打开。
SHA256SUMS 校验发布文件，不包含清单自身、运行后生成的工作区和核心缓存。移动时请一起保留个人工作区。
"@
        [IO.File]::WriteAllText((Join-Path $output '使用说明.txt'), $instructions + [char]10, $utf8)
        $checksums = foreach ($relative in ($runtimePaths + '使用说明.txt' | Sort-Object)) {
            $hash = (Get-FileHash -LiteralPath (Join-Path $output $relative) -Algorithm SHA256).Hash.ToLowerInvariant()
            "$hash  $relative"
        }
        [IO.File]::WriteAllText((Join-Path $output 'SHA256SUMS'), ($checksums -join [char]10) + [char]10, $utf8)
    }
    $completed = $true
    [pscustomobject]@{
        OutputDirectory = $output
        FileCount = $runtimePaths.Count + $(if (!$InstallerPayload) { 2 } else { 0 })
        RuntimePaths = $runtimePaths
    }
} finally {
    if ($created -and !$completed) { & $recycleStage -Path $output }
}
