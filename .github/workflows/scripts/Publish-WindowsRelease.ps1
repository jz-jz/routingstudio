#Requires -Version 7.0
param(
    [Parameter(Mandatory)][ValidatePattern('\Av\d+\.\d+\.\d+\z')][string] $Tag,
    [switch] $DraftOnly
)

$ErrorActionPreference = 'Stop'
if (-not [OperatingSystem]::IsWindows() -or $env:GITHUB_ACTIONS -cne 'true' -or
    $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or
    $env:GITHUB_REF -cne 'refs/heads/main' -or !$env:GH_TOKEN) {
    throw 'Windows publishing requires a manual main run on a GitHub-hosted Windows runner.'
}
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../..')).Path
$tool = Join-Path $repo 'tool'
$plan = & (Join-Path $tool 'Get-ReleasePlan.ps1') -Platform Windows
$commit = & git -C $repo rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $commit -cnotmatch '\A[a-f0-9]{40}\z' -or
    $commit -cne $env:GITHUB_SHA -or $Tag -cne $plan.Tag) {
    throw 'The requested release tag and checked-out main commit must match the run.'
}
$apiRepo = "repos/$env:GITHUB_REPOSITORY"
$apiHeaders = @{
    Authorization = "Bearer $env:GH_TOKEN"
    'X-GitHub-Api-Version' = '2022-11-28'
}
$notes = @(
    'Windows x64 MSI 与 SHA-256。包含自研 HTTP/SOCKS5 分流和 Wintun TUN 接入，随包提供官方 Wintun 和 WinDivert 组件。安装器自身未签名。联合发行须在本机完成 Android APK 签名、上传及六项资产校验后公开。'
    'MIT 仅适用于 RoutingStudio 自有源码。WinDivert 2.2.2-A 按 LGPLv3 分发，其 DLL、SYS、原许可和取源重链接说明随 MSI 提供；不附上游 ZIP。'
    "完整应用对应源码及构建脚本：https://github.com/$env:GITHUB_REPOSITORY/tree/$commit"
    "WinDivert 对应源码及重链接说明：https://github.com/$env:GITHUB_REPOSITORY/blob/$commit/licenses/WinDivert-2.2.2-SOURCE.md"
    'UniVPN 支持 Legacy 与 v1 IPv4 协议路径，提供手动与按需连接；兼容性以本次发行记录的实际验收范围为准。'
) -join [char]10
$checksumName = "$($plan.WindowsInstaller).sha256"

function Read-GitHubJson([string[]] $Arguments) {
    $json = & gh api @Arguments
    if ($LASTEXITCODE -ne 0) { throw 'The GitHub release API request failed.' }
    ,(($json -join [char]10) | ConvertFrom-Json -NoEnumerate)
}

function Test-ReleaseTag {
    $refs = Read-GitHubJson @("$apiRepo/git/matching-refs/tags/$Tag")
    $reference = @($refs | Where-Object ref -CEQ "refs/tags/$Tag")
    if (!$reference.Count) { return $false }

    # 解析实际的 tag 对象，不以 release 标题或默认分支代替提交来源。
    $object = $reference[0].object
    while ($object.type -ceq 'tag') {
        $object = (Read-GitHubJson @("$apiRepo/git/tags/$($object.sha)")).object
    }
    if ($object.type -cne 'commit' -or $object.sha -cne $commit) {
        throw "Tag $Tag already points to another commit. It will not be changed."
    }
    return $true
}

function Get-DraftNotes([string] $Sha256) {
    $notes + [char]10 + [char]10 + "<!-- routingstudio-windows commit=$commit sha256=$Sha256 -->"
}

function Get-ManagedDraftHash($Draft) {
    $prefix = [regex]::Escape($notes + [char]10 + [char]10 + "<!-- routingstudio-windows commit=$commit sha256=")
    $stamp = [regex]::Match([string]$Draft.body, "\A$prefix([a-f0-9]{64}) -->\z")
    if ($Draft.tag_name -cne $Tag -or !$Draft.draft -or !$stamp.Success) {
        throw 'The existing release is published or is not a managed Windows draft for this commit.'
    }
    $stamp.Groups[1].Value
}

function Get-DraftAssetMap([long] $Id) {
    $pages = Read-GitHubJson @('--paginate', '--slurp', "$apiRepo/releases/$Id/assets?per_page=100")
    $byName = @{}
    foreach ($page in $pages) {
        foreach ($asset in $page) {
            if ($asset.name -cnotin $plan.WindowsAssets -or $asset.state -cne 'uploaded' -or
                $asset.size -le 0 -or $byName.ContainsKey($asset.name)) {
                throw 'The draft has unexpected, duplicate or incomplete assets. No asset will be replaced.'
            }
            $byName.Add($asset.name, $asset)
        }
    }
    if ($byName.ContainsKey($checksumName) -and !$byName.ContainsKey($plan.WindowsInstaller)) {
        throw 'The draft contains a checksum without its installer.'
    }
    $byName
}

function Save-DraftAsset($Asset, [string] $Destination) {
    $headers = $apiHeaders.Clone()
    $headers.Accept = 'application/octet-stream'
    $null = Invoke-WebRequest -Uri "$env:GITHUB_API_URL/$apiRepo/releases/assets/$($Asset.id)" -Headers $headers -OutFile $Destination
}

function Assert-InstallerHash([string] $Path, [string] $Expected) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ine $Expected) {
        throw 'The installer does not match the SHA-256 recorded for this Windows draft.'
    }
}

$comparison = Read-GitHubJson @("$apiRepo/compare/$($commit)...main?per_page=1")
if ($comparison.status -cnotin @('identical', 'ahead') -or $comparison.merge_base_commit.sha -cne $commit) {
    throw 'The checked-out commit is no longer in the history of main.'
}
$ci = Read-GitHubJson @("$apiRepo/actions/workflows/ci.yml/runs?branch=main&event=push&head_sha=$commit&per_page=1")
if (!$ci.workflow_runs.Count -or $ci.workflow_runs[0].head_sha -cne $commit -or
    $ci.workflow_runs[0].status -cne 'completed' -or $ci.workflow_runs[0].conclusion -cne 'success') {
    throw 'Wait for successful main CI on the exact release commit.'
}

$tagExists = Test-ReleaseTag
$releasePages = Read-GitHubJson @('--paginate', '--slurp', "$apiRepo/releases?per_page=100")
$matches = @(foreach ($page in $releasePages) { $page | Where-Object tag_name -CEQ $Tag })
if ($matches.Count -gt 1) { throw 'More than one release matches this tag.' }
$draft = $matches | Select-Object -First 1
$buildDirectory = Join-Path $repo 'build/release/windows'
$verificationStage = Join-Path $repo "build/.tmp/windows-release-$([guid]::NewGuid().ToString('N'))"
$utf8 = [Text.UTF8Encoding]::new($false)
try {
    $candidate = $buildDirectory
    $candidateHash = (Get-FileHash -LiteralPath (Join-Path $candidate $plan.WindowsInstaller)).Hash.ToLowerInvariant()
    if ($draft) {
        $priorHash = Get-ManagedDraftHash $draft
        if (!$tagExists) { throw 'The existing draft has no verified source tag.' }
        $prior = Get-DraftAssetMap $draft.id
        if ($prior.ContainsKey($plan.WindowsInstaller)) {
            # WiX 不保证重新构建的 MSI 字节相同；重跑验证草稿里原先登记的包。
            $candidate = [IO.Directory]::CreateDirectory((Join-Path $verificationStage 'resume')).FullName
            $candidateHash = $priorHash
            $msi = Join-Path $candidate $plan.WindowsInstaller
            Save-DraftAsset $prior[$plan.WindowsInstaller] $msi
            Assert-InstallerHash $msi $candidateHash
            if ($prior.ContainsKey($checksumName)) {
                Save-DraftAsset $prior[$checksumName] "$msi.sha256"
            } else {
                [IO.File]::WriteAllText("$msi.sha256", "$candidateHash  $($plan.WindowsInstaller)" + [char]10, $utf8)
            }
        }
    }

    # 测试安装的程序和原生测试不需要发布令牌。
    $token = $env:GH_TOKEN
    try {
        $env:GH_TOKEN = $null
        & (Join-Path $tool 'Test-WindowsInstaller.ps1') -Directory $candidate -InstallerName $plan.WindowsInstaller
    } finally {
        $env:GH_TOKEN = $token
    }

    if (!(Test-ReleaseTag)) {
        if ($draft) { throw 'The draft source tag disappeared during verification.' }
        $null = Read-GitHubJson @('--method', 'POST', "$apiRepo/git/refs", '-f', "ref=refs/tags/$Tag", '-f', "sha=$commit")
    }
    if (!(Test-ReleaseTag)) { throw 'The verified tag could not be read back.' }

    $body = Get-DraftNotes $candidateHash
    if (!$draft) {
        $draft = Read-GitHubJson @(
            '--method', 'POST', "$apiRepo/releases", '-f', "tag_name=$Tag", '-f', "target_commitish=$commit",
            '-f', "name=RoutingStudio $Tag", '-f', "body=$body", '-F', 'draft=true'
        )
    } else {
        $draft = Read-GitHubJson @("$apiRepo/releases/$($draft.id)")
        if ((Get-ManagedDraftHash $draft) -cne $priorHash) { throw 'The draft changed during verification.' }
        if ($candidateHash -cne $priorHash) {
            if ((Get-DraftAssetMap $draft.id).Count) { throw 'The empty draft acquired assets during verification.' }
            # 创建草稿后、上传前失败时，可以给同提交的空草稿登记本次实测散列。
            $draft = Read-GitHubJson @('--method', 'PATCH', "$apiRepo/releases/$($draft.id)", '-f', "body=$body")
        }
    }
    $id = $draft.id
    if ((Get-ManagedDraftHash $draft) -cne $candidateHash) {
        throw 'The release draft does not match the verified Windows installer.'
    }

    $assets = Get-DraftAssetMap $id
    foreach ($name in $plan.WindowsAssets) {
        if ($assets.ContainsKey($name)) { continue }
        $upload = "https://uploads.github.com/$apiRepo/releases/$id/assets?name=$([Uri]::EscapeDataString($name))"
        $file = Join-Path $candidate $name
        $null = Invoke-RestMethod -Uri $upload -Method Post -Headers $apiHeaders -ContentType 'application/octet-stream' -InFile $file
    }

    $verified = [IO.Directory]::CreateDirectory((Join-Path $verificationStage 'download')).FullName
    $assets = Get-DraftAssetMap $id
    if ($assets.Count -ne $plan.WindowsAssets.Count) { throw 'The draft does not have the exact Windows asset pair.' }
    foreach ($name in $plan.WindowsAssets) {
        Save-DraftAsset $assets[$name] (Join-Path $verified $name)
    }
    Assert-InstallerHash (Join-Path $verified $plan.WindowsInstaller) $candidateHash
    & (Join-Path $tool 'Verify-WindowsRelease.ps1') -Directory $verified -InstallerName $plan.WindowsInstaller

    $draft = Read-GitHubJson @("$apiRepo/releases/$id")
    $latestAssets = Get-DraftAssetMap $id
    if ((Get-ManagedDraftHash $draft) -cne $candidateHash -or !(Test-ReleaseTag) -or
        $latestAssets.Count -ne $plan.WindowsAssets.Count -or
        @($plan.WindowsAssets | Where-Object { $assets[$_].id -ne $latestAssets[$_].id }).Count) {
        throw 'The draft, assets or source tag changed during verification.'
    }
    if ($DraftOnly) {
        Write-Output "Verified private draft $($draft.html_url) from $commit; awaiting locally signed Android APKs and combined verification."
        return
    }
    $published = Read-GitHubJson @('--method', 'PATCH', "$apiRepo/releases/$id", '-F', 'draft=false')
    if ($published.draft -or $published.tag_name -cne $Tag -or $published.id -ne $id) {
        throw 'GitHub did not confirm publication of the verified Windows release.'
    }
    Write-Output "Published $($published.html_url) from $commit."
} finally {
    & (Join-Path $tool 'Recycle-BuildStage.ps1') -Path $verificationStage
}
