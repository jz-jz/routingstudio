#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string] $Directory,
    [Parameter(Mandatory)][ValidatePattern('\ARoutingStudio-\d+\.\d+\.\d+-Windows-x64\.msi\z')]
    [string] $InstallerName,
    [string[]] $ExpectedRuntimePaths,
    [switch] $PassThru
)

$ErrorActionPreference = 'Stop'
$Directory = (Resolve-Path -LiteralPath $Directory).Path
$children = @(Get-ChildItem -LiteralPath $Directory -Force)
if ($children.Count -ne 2 -or @($children | Where-Object {
    $_.PSIsContainer -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
    $_.Length -le 0 -or $_.Name -cnotin @($InstallerName, "$InstallerName.sha256")
}).Count) {
    throw 'Expected only the Windows installer and its SHA-256 file.'
}
$path = [IO.Path]::Combine($Directory, $InstallerName)
$checksum = (Get-Content -LiteralPath "$path.sha256" -Raw -Encoding UTF8).TrimEnd([char]13, [char]10)
$actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
if ($checksum -cne "$actual  $InstallerName") {
    throw 'Installer checksum or checksum filename differs.'
}

function Invoke-MsiMember($Object, [string] $Name, [Reflection.BindingFlags] $Operation, [object[]] $Arguments) {
    $Object.GetType().InvokeMember($Name, $Operation, $null, $Object, $Arguments)
}

function Get-MsiRows([string] $Query, [int] $ColumnCount) {
    $view = Invoke-MsiMember $database OpenView $invoke @($Query)
    try {
        $null = Invoke-MsiMember $view Execute $invoke @($null)
        while ($record = Invoke-MsiMember $view Fetch $invoke @()) {
            try {
                ,@(foreach ($column in 1..$ColumnCount) { Invoke-MsiMember $record StringData $read @($column) })
            } finally {
                $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($record)
            }
        }
    } finally {
        try { $null = Invoke-MsiMember $view Close $invoke @() }
        finally { $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($view) }
    }
}

function Get-MsiTargetName([string] $Name) {
    $Name.Split(':', 2)[0] -replace '^.*\|', ''
}

function Get-MsiRelativePath([string] $FileName, [string] $DirectoryId) {
    $parts = [Collections.Generic.List[string]]::new()
    $parts.Add((Get-MsiTargetName $FileName))
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    while ($DirectoryId -cne 'INSTALLFOLDER') {
        if (!$DirectoryId -or !$seen.Add($DirectoryId) -or !$directories.ContainsKey($DirectoryId)) {
            throw 'The MSI file table contains an entry outside INSTALLFOLDER.'
        }
        $directoryRow = $directories[$DirectoryId]
        $targetName = Get-MsiTargetName $directoryRow[1]
        if ($targetName -cne '.') { $parts.Insert(0, $targetName) }
        $DirectoryId = $directoryRow[0]
    }
    $parts -join '/'
}

$invoke = [Reflection.BindingFlags]::InvokeMethod
$read = [Reflection.BindingFlags]::GetProperty
$installer = [Activator]::CreateInstance([type]::GetTypeFromProgID('WindowsInstaller.Installer'))
$database = $summary = $null
try {
    $database = Invoke-MsiMember $installer OpenDatabase $invoke @($path, 0)
    $summary = Invoke-MsiMember $database SummaryInformation $read @(0)
    if ((Invoke-MsiMember $summary Property $read @(7)) -notlike 'x64;*') {
        throw 'Installer is not Windows x64.'
    }
    $properties = @{}
    foreach ($row in (Get-MsiRows 'SELECT `Property`, `Value` FROM `Property`' 2)) {
        $properties.Add($row[0], $row[1])
    }
    $versionFromName = [regex]::Match($InstallerName, '\d+\.\d+\.\d+').Value
    if ($properties.ProductName -cne 'RoutingStudio' -or
        $properties.ProductVersion -cne $versionFromName -or $properties.ContainsKey('ALLUSERS')) {
        throw 'Installer name, version or per-user installation scope differs.'
    }

    $directories = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
    foreach ($row in (Get-MsiRows 'SELECT `Directory`, `Directory_Parent`, `DefaultDir` FROM `Directory`' 3)) {
        $directories.Add($row[0], @($row[1], $row[2]))
    }
    if (!$directories.ContainsKey('INSTALLFOLDER') -or $directories['INSTALLFOLDER'][0] -cne 'LocalAppDataFolder' -or
        (Get-MsiTargetName $directories['INSTALLFOLDER'][1]) -cne 'RoutingStudio') {
        throw 'The MSI must install under the current user local application data.'
    }
    $query = 'SELECT `File`.`FileName`, `Component`.`Directory_` FROM `File`, `Component` ' +
        'WHERE `File`.`Component_` = `Component`.`Component`'
    $paths = @(foreach ($row in (Get-MsiRows $query 2)) { Get-MsiRelativePath $row[0] $row[1] })
} finally {
    foreach ($entry in $summary, $database, $installer) {
        if ($null -ne $entry) { $null = [Runtime.InteropServices.Marshal]::ReleaseComObject($entry) }
    }
}
& (Join-Path $PSScriptRoot 'Assert-WindowsPayloadPrivacy.ps1') -RelativePaths $paths
if ($ExpectedRuntimePaths -and (Compare-Object -ReferenceObject $ExpectedRuntimePaths -DifferenceObject $paths -CaseSensitive)) {
    throw 'The packaged file paths differ from the verified runtime inventory.'
}
if ($PassThru) {
    [pscustomobject]@{ Sha256 = $actual; RuntimePaths = $paths }
} else {
    Write-Output "Verified $InstallerName ($($paths.Count) runtime files, $actual)."
}
