param(
    [Parameter(Mandatory)][scriptblock] $Build
)

$ErrorActionPreference = 'Stop'
$configPath = Join-Path (Split-Path -Parent $PSScriptRoot) '.dart_tool/package_config.json'
if (!(Test-Path -LiteralPath $configPath -PathType Leaf)) { throw 'Run flutter pub get before building the release.' }
$original = [IO.File]::ReadAllBytes($configPath)
$config = [Text.Encoding]::UTF8.GetString($original).TrimStart([char]0xfeff) | ConvertFrom-Json
$appPackage = @($config.packages | Where-Object name -CEQ 'routing_studio')
if ($appPackage.Count -ne 1 -or !$appPackage[0].languageVersion) { throw 'Expected the RoutingStudio package configuration.' }
$registrantPackage = 'routingstudio_generated_registrant'
if ($config.packages.name -contains $registrantPackage) { throw 'The generated registrant package name is already in use.' }
$config.packages += [pscustomobject]@{
    name = $registrantPackage
    rootUri = 'flutter_build/'
    packageUri = ''
    languageVersion = $appPackage[0].languageVersion
}
$temporary = [Text.Encoding]::UTF8.GetBytes(($config | ConvertTo-Json -Depth 9) + "`n")
$temporaryHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($temporary))

[IO.File]::WriteAllBytes($configPath, $temporary)
try {
    & $Build
} finally {
    if ((Get-FileHash -LiteralPath $configPath).Hash -ceq $temporaryHash) {
        [IO.File]::WriteAllBytes($configPath, $original)
    } else {
        throw 'The Flutter package configuration changed during the build; run flutter pub get before retrying.'
    }
}
