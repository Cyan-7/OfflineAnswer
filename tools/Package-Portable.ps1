param(
    [string]$Version = '',
    [ValidateSet('Full', '2B', '4B')][string]$Variant = 'Full',
    [bool]$IncludeVision = $true,
    [string]$OutputDir = (Join-Path (Split-Path $PSScriptRoot) 'dist'),
    [string]$SevenZip = 'D:\Program Files\7-Zip\7z.exe',
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot
$project = Join-Path $repoRoot 'src\OfflineAnswer.csproj'
$sourceRuntime = Join-Path $repoRoot '.offlineanswer'

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$csproj = Get-Content -LiteralPath $project -Raw
    $Version = [string]($csproj.Project.PropertyGroup.Version | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($Version)) { $Version = '0.0.0' }
}

$allModels = @(
    [ordered]@{ name = '2B'; file = 'Qwen3.5-2B-Q4_K_M.gguf'; mmproj = 'Qwen3.5-2B-mmproj-F16.gguf'; description = '轻量高速，约 1.3 GB'; context_size = 8192 },
    [ordered]@{ name = '4B'; file = 'Qwen3.5-4B-Q4_K_M.gguf'; mmproj = 'Qwen3.5-4B-mmproj-F16.gguf'; description = '准确率优先，约 2.7 GB'; context_size = 8192 }
)

$selectedModels = switch ($Variant) {
    '2B' { @($allModels[0]) }
    '4B' { @($allModels[1]) }
    default { $allModels }
}
$activeModelFile = if ($Variant -eq '2B') { $allModels[0].file } else { $allModels[1].file }

$stage = Join-Path ([IO.Path]::GetTempPath()) ("OfflineAnswer-Pkg-" + [guid]::NewGuid().ToString('N'))
$stageRuntime = Join-Path $stage '.offlineanswer'

try {
    $null = New-Item -ItemType Directory -Force $stage

    # Build clean Release binaries into isolated staging dir (never touching live workspace runtime).
    & (Join-Path $PSScriptRoot 'Publish-App.ps1') -Configuration Release -TargetRoot $stage -Version $Version -SkipKill -KeepRollback:$false
    if ($LASTEXITCODE -ne 0) {
        throw "Staging publish failed with exit code $LASTEXITCODE."
    }

    # Explicit resource manifest copy.
    foreach ($dir in @('engine-13045', 'knowledge', 'licenses')) {
        $srcDir = Join-Path $sourceRuntime $dir
        if (-not (Test-Path -LiteralPath $srcDir)) {
            throw "Required resource directory missing: $srcDir"
        }
        Copy-Item -LiteralPath $srcDir -Destination (Join-Path $stageRuntime $dir) -Recurse -Force
    }
    if (-not (Test-Path -LiteralPath (Join-Path $stageRuntime 'engine-13045\llama-server.exe'))) {
        throw 'Missing engine-13045\llama-server.exe in staged package.'
    }

    $readmeSrc = Join-Path $sourceRuntime '使用说明.md'
    if (Test-Path -LiteralPath $readmeSrc) {
        Copy-Item -LiteralPath $readmeSrc -Destination (Join-Path $stageRuntime '使用说明.md') -Force
    }

    $null = New-Item -ItemType Directory -Force (Join-Path $stage 'library')
    $stageModelsDir = New-Item -ItemType Directory -Force (Join-Path $stageRuntime 'model')
    $modelManifest = @()

    foreach ($m in $selectedModels) {
        $modelSrc = Join-Path $sourceRuntime (Join-Path 'model' $m.file)
        if (-not (Test-Path -LiteralPath $modelSrc)) {
            throw "Declared model file missing: $modelSrc"
        }
        $info = Get-Item -LiteralPath $modelSrc
        if (-not $DryRun) {
            Copy-Item -LiteralPath $modelSrc -Destination (Join-Path $stageModelsDir.FullName $m.file) -Force
        }
        $entry = [ordered]@{
            file   = $m.file
            length = $info.Length
        }
        if (-not $DryRun) {
            $entry.sha256 = (Get-FileHash -LiteralPath (Join-Path $stageModelsDir.FullName $m.file) -Algorithm SHA256).Hash
        }
        $modelManifest += $entry

        if ($IncludeVision) {
            $mmprojSrc = Join-Path $sourceRuntime (Join-Path 'model' $m.mmproj)
            if (-not (Test-Path -LiteralPath $mmprojSrc)) {
                throw "Model $($m.file) declares vision support but projector is missing: $mmprojSrc"
            }
            $pInfo = Get-Item -LiteralPath $mmprojSrc
            if (-not $DryRun) {
                Copy-Item -LiteralPath $mmprojSrc -Destination (Join-Path $stageModelsDir.FullName $m.mmproj) -Force
            }
            $pEntry = [ordered]@{
                file   = $m.mmproj
                length = $pInfo.Length
            }
            if (-not $DryRun) {
                $pEntry.sha256 = (Get-FileHash -LiteralPath (Join-Path $stageModelsDir.FullName $m.mmproj) -Algorithm SHA256).Hash
            }
            $modelManifest += $pEntry
        }
    }

    # Generate clean default config (no personal keys, endpoints, or hotkeys).
    $defaultConfig = [ordered]@{
        answer_hotkey     = 'Ctrl+Alt+B'
        screenshot_hotkey = 'Ctrl+Alt+S'
        online_mode       = $false
        online_base_url   = 'https://api.deepseek.com'
        online_model      = 'deepseek-flash'
        online_vision     = $false
        allow_local_http  = $false
        gpu_mode          = 'auto'
        exit_hotkey       = 'Ctrl+Alt+Shift+X'
        restart_hotkey    = 'Ctrl+Alt+Shift+R'
        retrieval_enabled = $true
        show_inference_dot = $true
        threads           = 0
        active_model      = $activeModelFile
        models            = @($selectedModels | ForEach-Object {
            [ordered]@{
                name         = $_.name
                file         = $_.file
                description  = $_.description
                context_size = $_.context_size
            }
        })
    }
    $defaultConfig | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $stage 'config.json') -Encoding UTF8

    $entryHash = (Get-FileHash -LiteralPath (Join-Path $stageRuntime 'OfflineAnswer.dll') -Algorithm SHA256).Hash
    $pkgManifest = [ordered]@{
        version          = $Version
        variant          = $Variant
        include_vision   = $IncludeVision
        built_at         = [DateTimeOffset]::Now.ToString('o')
        entry_dll_sha256 = $entryHash
        models           = $modelManifest
    }
    $pkgManifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $stageRuntime 'package-manifest.json') -Encoding UTF8

    # Strict pre-pack audit.
    $forbidden = @()
    $forbidden += @(Get-ChildItem -LiteralPath $stage -Recurse -Include '*.pdb', '*.log' -ErrorAction SilentlyContinue | Where-Object { $_ })
    $forbidden += @(Get-ChildItem -LiteralPath $stageRuntime -Filter 'Microsoft.UI.Xaml*' -ErrorAction SilentlyContinue | Where-Object { $_ })
    if ($forbidden.Count -gt 0) {
        throw "Forbidden files detected in staged package: $($forbidden.FullName -join ', ')"
    }
    foreach ($badDir in @('temp', 'library-cache')) {
        if (Test-Path -LiteralPath (Join-Path $stageRuntime $badDir)) {
            throw "Unexpected runtime cache directory in staged package: $badDir"
        }
    }
    if (-not (Test-Path -LiteralPath (Join-Path $stageRuntime 'Avalonia.Base.dll'))) {
        throw 'Staged package is missing Avalonia.Base.dll.'
    }

    if ($DryRun) {
        Write-Host "DryRun audit passed for v$Version ($Variant, Vision=$IncludeVision). Models: $($modelManifest.Count), EntrySHA256=$entryHash"
        return
    }

    $null = New-Item -ItemType Directory -Force $OutputDir
    $visionSuffix = if ($IncludeVision) { '' } else { '-NoVision' }
    $archiveName = "OfflineAnswer-Portable-v$Version-$Variant$visionSuffix.zip"
    $archive = Join-Path $OutputDir $archiveName
    $stagedZip = Join-Path $OutputDir ("OfflineAnswer-$([guid]::NewGuid().ToString('N')).zip")

    Push-Location $stage
    try {
        & $SevenZip a -tzip -mx=0 $stagedZip 'OfflineAnswer.exe' 'config.json' 'library\' '.offlineanswer\'
        if ($LASTEXITCODE -ne 0) { throw 'Failed to build portable zip.' }
        & $SevenZip t -tzip $stagedZip
        if ($LASTEXITCODE -ne 0) { throw 'Portable zip verification failed.' }
        [IO.File]::Move($stagedZip, $archive, $true)
        Get-Item -LiteralPath $archive | Select-Object FullName, Length
    }
    finally {
        Pop-Location
        if (Test-Path -LiteralPath $stagedZip -PathType Leaf) { Remove-Item -LiteralPath $stagedZip }
    }
}
finally {
    if (Test-Path -LiteralPath $stage) {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}
