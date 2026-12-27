param([string]$ExpectedVersion)

$ErrorActionPreference = 'Stop'
[xml]$project = Get-Content -LiteralPath "$PSScriptRoot/../src/OfflineAnswer.csproj" -Raw
$version = [string]$project.Project.PropertyGroup.Version
if ($version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
    throw "Invalid project version: $version"
}
if ($ExpectedVersion -and $ExpectedVersion -notin @($version, "v$version")) {
    throw "Requested version '$ExpectedVersion' does not match project version '$version'."
}
return $version
