#Requires -Version 7.0
[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName='Manual')]
param(
    [Parameter(ParameterSetName='Manual')][switch]$Packages,
    [Parameter(ParameterSetName='AfterPack', Mandatory)][string]$ReplacedBy
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$targets = @()
$dist = Join-Path $root 'dist'
$pattern = '^OfflineAnswer-(((App|Update)-v(?<v>\d+\.\d+\.\d+)|v(?<v>\d+\.\d+\.\d+)-win-x64-NoModel|Portable-v(?<v>\d+\.\d+\.\d+)-(2B|4B|Full)(-NoVision)?)\.zip|Setup-v(?<v>\d+\.\d+\.\d+)-win-x64\.exe)$'
if ($ReplacedBy) {
    # Only retire older builds of the same variant in the default output folder.
    $new = Get-Item -LiteralPath $ReplacedBy
    if ($new.DirectoryName -ne $dist -or !$new.Length -or $new.Name -notmatch $pattern) { return }
    $version = [version]$Matches.v
    $variant = $new.Name.Replace($Matches.v, '*')
} else {
    $targets += 'src/bin', 'src/obj', 'tests/Regression/bin', 'tests/Regression/obj'
}
if (($Packages -or $ReplacedBy) -and (Test-Path -LiteralPath $dist)) {
    foreach ($file in Get-ChildItem -LiteralPath $dist -File) {
        if ($file.Name -match $pattern) {
            if ($ReplacedBy -and ($file.Name.Replace($Matches.v, '*') -ne $variant -or [version]$Matches.v -ge $version)) { continue }
        } elseif (!$Packages -or $file.Name -ne 'update-manifest.json') {
            continue
        }
        $targets += "dist/$($file.Name)"
    }
}

foreach ($relative in $targets) {
    $path = $root
    foreach ($part in $relative.Split('/')) {
        $path = Join-Path $path $part
        if ((Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue).LinkType) {
            throw "Refusing to clean through a link: $path"
        }
    }
    if (!(Test-Path -LiteralPath $path)) { continue }
    $tracked = git -C $root ls-files -- $relative
    if ($LASTEXITCODE -ne 0 -or $tracked) { throw "Cannot verify untracked output: $path" }
    if ($PSCmdlet.ShouldProcess($path, 'Delete generated output')) {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
