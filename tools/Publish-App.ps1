param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$TargetRoot = (Split-Path $PSScriptRoot),
    [string]$Version = '',
    [switch]$SkipKill
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot
$project = Join-Path $repoRoot 'src\OfflineAnswer.csproj'
$resolvedTarget = [IO.Path]::GetFullPath($TargetRoot).TrimEnd('\')
$runtime = Join-Path $resolvedTarget '.offlineanswer'
$launcherPath = Join-Path $resolvedTarget 'OfflineAnswer.exe'
$Version = & "$PSScriptRoot/Get-ReleaseVersion.ps1" $Version

$stageRoot = Join-Path ([IO.Path]::GetTempPath()) ("OfflineAnswer-Stage-" + [guid]::NewGuid().ToString('N'))
$stageRuntime = Join-Path $stageRoot '.offlineanswer'
$stageLauncher = Join-Path $stageRoot 'OfflineAnswer.exe'
$rollbackRoot = Join-Path $stageRoot 'previous'
$keepDirs = @('engine-13045', 'model', 'knowledge', 'library', 'library-cache', 'logs', 'licenses', 'temp')
$keepFiles = @('使用说明.md', 'update-state.json', 'update-mirrors.json', 'runtime-profile.json', 'log-upload.json', 'log-upload-state.json')
$restoreFailed = $false

try {
    $null = New-Item -ItemType Directory -Force $stageRuntime

    $publishArgs = @(
        'publish', $project,
        '-c', $Configuration,
        '-r', 'win-x64',
        '--self-contained', 'true',
        '--artifacts-path', (Join-Path $stageRoot 'artifacts'),
        '-o', $stageRuntime,
        '--nologo'
    )
    if ($Configuration -eq 'Release') {
        $publishArgs += @('-p:DebugType=None', '-p:DebugSymbols=false')
    }

    Write-Host "Publishing OfflineAnswer v$Version ($Configuration) to staging -> $stageRuntime"
    & dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    $sdkRoot = if ($env:DOTNET_ROOT -and (Test-Path -LiteralPath $env:DOTNET_ROOT)) {
        $env:DOTNET_ROOT
    } else {
        Split-Path (Get-Command dotnet).Source
    }
    $hostModelDll = Get-ChildItem "$sdkRoot\sdk" -Recurse -Filter 'Microsoft.NET.HostModel.dll' -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch 'net472' } |
        Sort-Object FullName -Descending |
        Select-Object -First 1
    if (-not $hostModelDll) {
        throw 'Could not locate Microsoft.NET.HostModel.dll in the .NET SDK.'
    }

    $apphostTemplate = Get-ChildItem "$sdkRoot\packs\Microsoft.NETCore.App.Host.win-x64" -Recurse -Filter 'apphost.exe' -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending |
        Select-Object -First 1
    if (-not $apphostTemplate) {
        throw 'Could not locate apphost.exe template in the .NET SDK.'
    }

    $stageRuntimeExe = Join-Path $stageRuntime 'OfflineAnswer.exe'
    $stageRuntimeDll = Join-Path $stageRuntime 'OfflineAnswer.dll'
    if (-not (Test-Path -LiteralPath $stageRuntimeExe)) {
        throw "Expected staged runtime executable not found: $stageRuntimeExe"
    }

    Add-Type -Path $hostModelDll.FullName
    [Microsoft.NET.HostModel.AppHost.HostWriter]::CreateAppHost(
        $apphostTemplate.FullName,
        $stageLauncher,
        '.offlineanswer\OfflineAnswer.dll',
        $true,
        $stageRuntimeExe,
        $false
    )

    # Verify staged output before touching target directory.
    foreach ($required in @($stageLauncher, $stageRuntimeExe, $stageRuntimeDll, (Join-Path $stageRuntime 'Avalonia.Base.dll'))) {
        if (-not (Test-Path -LiteralPath $required)) {
            throw "Staged publish verification failed: missing $required"
        }
    }
    if ($Configuration -eq 'Release') {
        $pdbs = @(Get-ChildItem -LiteralPath $stageRuntime -Filter '*.pdb' -Recurse -ErrorAction SilentlyContinue)
        if ($pdbs.Count -gt 0) {
            throw "Staged Release publish unexpectedly contains PDB files: $($pdbs.Name -join ', ')"
        }
    }
    $legacyWinUi = @(Get-ChildItem -LiteralPath $stageRuntime -Filter 'Microsoft.UI.Xaml*' -ErrorAction SilentlyContinue)
    if ($legacyWinUi.Count -gt 0) {
        throw "Staged publish unexpectedly contains legacy WinUI artifacts: $($legacyWinUi.Name -join ', ')"
    }

    $entryHash = (Get-FileHash -LiteralPath $stageRuntimeDll -Algorithm SHA256).Hash
    $launcherHash = (Get-FileHash -LiteralPath $stageLauncher -Algorithm SHA256).Hash
    $manifest = [ordered]@{
        version          = $Version
        configuration    = $Configuration
        built_at         = [DateTimeOffset]::Now.ToString('o')
        entry_dll_sha256 = $entryHash
        launcher_sha256  = $launcherHash
    }
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $stageRuntime 'build-manifest.json') -Encoding UTF8

    # Stop ONLY processes executing from the specified TargetRoot.
    if (-not $SkipKill) {
        $runtimePrefix = $runtime + '\'
        $targets = Get-CimInstance Win32_Process | Where-Object {
            ($_.Name -in @('OfflineAnswer.exe', 'llama-server.exe')) -and
            $_.ExecutablePath -and
            ([string]::Equals($_.ExecutablePath, $launcherPath, [StringComparison]::OrdinalIgnoreCase) -or
             $_.ExecutablePath.StartsWith($runtimePrefix, [StringComparison]::OrdinalIgnoreCase))
        }
        foreach ($proc in $targets) {
            $p = Get-Process -Id $proc.ProcessId -ErrorAction SilentlyContinue
            if ($p) {
                $null = $p.CloseMainWindow()
                if (-not $p.WaitForExit(1500)) {
                    Stop-Process -Id $proc.ProcessId -Force -ErrorAction SilentlyContinue
                }
            }
        }
        if ($targets) { Start-Sleep -Milliseconds 300 }
    }

    # A transaction snapshot is needed only while replacing an installed runtime.
    $hasRollback = $false
    if (Test-Path -LiteralPath $runtime) {
        $rollbackRuntime = Join-Path $rollbackRoot '.offlineanswer'
        $null = New-Item -ItemType Directory -Force $rollbackRuntime
        if (Test-Path -LiteralPath $launcherPath) {
            Copy-Item -LiteralPath $launcherPath -Destination (Join-Path $rollbackRoot 'OfflineAnswer.exe') -Force
        }
        Get-ChildItem -LiteralPath $runtime -Force | Where-Object {
            ($_.PSIsContainer -and $_.Name -notin $keepDirs) -or
            (-not $_.PSIsContainer -and $_.Name -notin $keepFiles)
        } | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $rollbackRuntime $_.Name) -Recurse -Force
        }
        $hasRollback = $true
    }

    try {
        $null = New-Item -ItemType Directory -Force $resolvedTarget
        $null = New-Item -ItemType Directory -Force $runtime

        # Remove old app artifacts while preserving data directories and 使用说明.md.
        Get-ChildItem -LiteralPath $runtime -Force | Where-Object {
            ($_.PSIsContainer -and $_.Name -notin $keepDirs) -or
            (-not $_.PSIsContainer -and $_.Name -notin $keepFiles)
        } | ForEach-Object {
            Remove-Item -LiteralPath $_.FullName -Recurse -Force
        }

        Copy-Item -Path (Join-Path $stageRuntime '*') -Destination $runtime -Recurse -Force
        Copy-Item -LiteralPath $stageLauncher -Destination $launcherPath -Force

        # Verify the actual double-click entry point while rollback is still available.
        foreach ($file in @($stageLauncher, $stageRuntimeExe, $stageRuntimeDll)) {
            $installed = Join-Path $resolvedTarget ([IO.Path]::GetRelativePath($stageRoot, $file))
            if ((Get-FileHash -LiteralPath $installed).Hash -ne (Get-FileHash -LiteralPath $file).Hash) {
                throw "Installed file differs from staged build: $installed"
            }
        }
    }
    catch {
        if ($hasRollback -and (Test-Path -LiteralPath $rollbackRoot)) {
            Write-Warning "Swap failed; restoring previous version from $rollbackRoot"
            $restoreFailed = $true
            $rollbackRuntime = Join-Path $rollbackRoot '.offlineanswer'
            if (Test-Path -LiteralPath (Join-Path $rollbackRoot 'OfflineAnswer.exe')) {
                Copy-Item -LiteralPath (Join-Path $rollbackRoot 'OfflineAnswer.exe') -Destination $launcherPath -Force
            }
            if (Test-Path -LiteralPath $rollbackRuntime) {
                Copy-Item -Path (Join-Path $rollbackRuntime '*') -Destination $runtime -Recurse -Force
            }
            $restoreFailed = $false
        }
        throw
    }

    Get-Item -LiteralPath $launcherPath | Select-Object FullName, Length, LastWriteTime
    Write-Host "Publish succeeded: v$Version ($entryHash)"
}
finally {
    if ($restoreFailed) {
        Write-Warning "Restore failed. Recovery files retained at $rollbackRoot"
    } elseif (Test-Path -LiteralPath $stageRoot) {
        Remove-Item -LiteralPath $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
