param(
    [Parameter(Mandatory)][string] $Directory,
    [Parameter(Mandatory)]
    [ValidatePattern('^RoutingStudio-\d+\.\d+\.\d+-Windows-x64\.msi$')]
    [string] $InstallerName
)

$ErrorActionPreference = 'Stop'
$Directory = (Resolve-Path -LiteralPath $Directory).Path
$children = @(Get-ChildItem -LiteralPath $Directory -Force)
if ($children.Count -ne 2 -or
    @($children | Where-Object { $_.PSIsContainer -or $_.Name -cnotin @($InstallerName, "$InstallerName.sha256") }).Count) {
    throw 'Expected only the Windows installer and its SHA-256 file.'
}

$path = [IO.Path]::Combine($Directory, $InstallerName)
$checksum = (Get-Content -LiteralPath "$path.sha256" -Raw -Encoding UTF8).TrimEnd("`r", "`n")
$actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
if ($checksum -cne "$actual  $InstallerName") {
    throw 'Installer checksum or checksum filename differs.'
}

function Invoke-MsiMember($Object, [string] $Name, [Reflection.BindingFlags] $Operation, [object[]] $Arguments) {
    $Object.GetType().InvokeMember($Name, $Operation, $null, $Object, $Arguments)
}

$invoke = [Reflection.BindingFlags]::InvokeMethod
$read = [Reflection.BindingFlags]::GetProperty
$installer = [Activator]::CreateInstance([type]::GetTypeFromProgID('WindowsInstaller.Installer'))
$database = Invoke-MsiMember $installer OpenDatabase $invoke @($path, 0)
$summary = Invoke-MsiMember $database SummaryInformation $read @(0)
$platform = Invoke-MsiMember $summary Property $read @(7)
if ($platform -notlike 'x64;*') { throw 'Installer is not Windows x64.' }
$propertiesView = Invoke-MsiMember $database OpenView $invoke @('SELECT `Property`, `Value` FROM `Property`')
$null = Invoke-MsiMember $propertiesView Execute $invoke @($null)
$properties = @{}
while ($record = Invoke-MsiMember $propertiesView Fetch $invoke @()) {
    $properties[(Invoke-MsiMember $record StringData $read @(1))] = Invoke-MsiMember $record StringData $read @(2)
}
$versionFromName = [regex]::Match($InstallerName, '\d+\.\d+\.\d+').Value
if ($properties.ProductName -cne 'RoutingStudio' -or
    $properties.ProductVersion -cne $versionFromName -or $properties.ContainsKey('ALLUSERS')) {
    throw 'Installer name, version or per-user installation scope differs.'
}
$view = Invoke-MsiMember $database OpenView $invoke @('SELECT `FileName` FROM `File`')
$null = Invoke-MsiMember $view Execute $invoke @($null)
$files = while ($record = Invoke-MsiMember $view Fetch $invoke @()) {
    (Invoke-MsiMember $record StringData $read @(1)) -replace '^.*\|', ''
}
foreach ($required in 'RoutingStudio.exe', 'RoutingBridge.exe', 'flutter_windows.dll', 'file_selector_windows_plugin.dll', 'app.so', 'LICENSE') {
    if ($required -notin $files) { throw "Missing runtime file: $required" }
}
if ($files -match '\.(?:ya?ml|zip|pdb|key|pem)$|^workspace\.json$|^preview-|^mihomo\.exe$') {
    throw 'Installer contains a configuration, workspace, archive, symbol or credential file.'
}
Write-Output "Verified $InstallerName ($($files.Count) files, $actual)."
