param(
    [string]$OutputDir = (Join-Path (Split-Path $PSScriptRoot) 'dist'),
    [string]$Tag = 'engine-13045',
    [string]$EngineDirName = 'engine-13045',
    [bool]$UpdateManifest = $true
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$repoRoot = Split-Path $PSScriptRoot
$engineDir = Join-Path $repoRoot ".offlineanswer\$EngineDirName"
$serverExe = Join-Path $engineDir 'llama-server.exe'

if (-not (Test-Path -LiteralPath $engineDir)) {
    throw "Inference engine directory not found: $engineDir"
}
if (-not (Test-Path -LiteralPath $serverExe)) {
    throw "Required engine executable missing: $serverExe"
}

$forbidden = @(Get-ChildItem -LiteralPath $engineDir -Recurse -Include '*.pdb', '*.log', '*.gguf' -ErrorAction SilentlyContinue | Where-Object { $_ })
if ($forbidden.Count -gt 0) {
    throw "Forbidden files detected in engine directory: $($forbidden.FullName -join ', ')"
}

$assetName = "$EngineDirName-win-x64.zip"
$null = New-Item -ItemType Directory -Force $OutputDir
$zipPath = Join-Path $OutputDir $assetName

if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}

$resolvedSource = [IO.Path]::GetFullPath($engineDir).TrimEnd('\') + '\'
$zip = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    Get-ChildItem -LiteralPath $engineDir -Recurse -File -Force | Sort-Object FullName | ForEach-Object {
        $relative = $_.FullName.Substring($resolvedSource.Length).Replace('\', '/')
        $null = [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip,
            $_.FullName,
            $relative,
            [System.IO.Compression.CompressionLevel]::Optimal)
    }
}
finally {
    $zip.Dispose()
}

$zipInfo = Get-Item -LiteralPath $zipPath
$sha256 = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()

if ($UpdateManifest) {
    $manifestPath = Join-Path $PSScriptRoot 'engine-manifest.json'
    $manifest = [ordered]@{
        name   = $EngineDirName
        tag    = $Tag
        asset  = $assetName
        sha256 = $sha256
        size   = $zipInfo.Length
    }
    $utf8NoBom = [Text.UTF8Encoding]::new($false)
    [IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 4), $utf8NoBom)
    Write-Host "Manifest: $manifestPath"
}

Write-Host "Engine zip: $zipPath ($([math]::Round($zipInfo.Length / 1MB, 2)) MB)"
Write-Host "SHA-256:    $sha256"
Write-Host ""
Write-Host "Next step (one-time upload on GitHub):"
Write-Host "  Create a GitHub Pre-release with tag '$Tag' (DO NOT mark it as Latest Release)"
Write-Host "  and attach: $zipPath"
