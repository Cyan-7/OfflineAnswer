param(
    [string]$Version = '',
    [string]$Repository = '',
    [switch]$IncludeEngine,
    [bool]$IncludeFullInstaller = $true,
    [bool]$IncludeNoModelZip = $true,
    [switch]$BuildSetupExe,
    [string[]]$Mirrors = @(),
    [string]$SigningKeyPath = '',
    [string]$Notes = '',
    [string]$OutputDir = (Join-Path (Split-Path $PSScriptRoot) 'dist'),
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$repoRoot = Split-Path $PSScriptRoot
$sourceRuntime = Join-Path $repoRoot '.offlineanswer'
$Version = & "$PSScriptRoot/Get-ReleaseVersion.ps1" $Version

if ([string]::IsNullOrWhiteSpace($Repository)) {
    try {
        $origin = (& git -C $repoRoot remote get-url origin 2>$null)
        if ($LASTEXITCODE -eq 0 -and $origin) {
            if ($origin -match 'github\.com[:/](?<owner>[^/\s]+)/(?<repo>[^/\s]+?)(?:\.git)?/?$') {
                $Repository = "$($Matches.owner)/$($Matches.repo)"
            }
        }
    }
    catch { }
}
if ([string]::IsNullOrWhiteSpace($Repository)) {
    $Repository = 'Cyan-7/OfflineAnswer'
}

function New-CleanZipFromDirectory([string]$SourceDir, [string]$ZipPath) {
    if (Test-Path -LiteralPath $ZipPath) {
        Remove-Item -LiteralPath $ZipPath -Force
    }
    $resolvedSource = [IO.Path]::GetFullPath($SourceDir).TrimEnd('\') + '\'
    $zip = [System.IO.Compression.ZipFile]::Open($ZipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        Get-ChildItem -LiteralPath $SourceDir -Recurse -File -Force | Sort-Object FullName | ForEach-Object {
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
}

function Assert-NoForbiddenFiles([string]$StageDir, [bool]$ForbidConfigAndLibrary) {
    if (Test-Path -LiteralPath (Join-Path $StageDir 'OfflineAnswer-FieldTest')) {
        throw 'Private field-test opt-in and recorded samples must never be packaged for release.'
    }
    $forbidden = @()
    $forbidden += @(Get-ChildItem -LiteralPath $StageDir -Recurse -Include '*.pdb', '*.log', '*.gguf' -ErrorAction SilentlyContinue | Where-Object { $_ })
    $runtimeDir = Join-Path $StageDir '.offlineanswer'
    if (Test-Path -LiteralPath $runtimeDir) {
        if (Test-Path -LiteralPath (Join-Path $runtimeDir 'runtime-profile.json')) {
            throw 'Machine-specific runtime profiles must stay local.'
        }
        $forbidden += @(Get-ChildItem -LiteralPath $runtimeDir -Filter 'Microsoft.UI.Xaml*' -ErrorAction SilentlyContinue | Where-Object { $_ })
        foreach ($badDir in @('model', 'temp', 'logs', 'library-cache', 'library')) {
            if (Test-Path -LiteralPath (Join-Path $runtimeDir $badDir)) {
                throw "Unexpected runtime directory in staged package: .offlineanswer\$badDir"
            }
        }
    }
    if ($ForbidConfigAndLibrary) {
        foreach ($badRoot in @('config.json', 'library')) {
            if (Test-Path -LiteralPath (Join-Path $StageDir $badRoot)) {
                throw "Update package must NOT include $badRoot."
            }
        }
    }
    if ($forbidden.Count -gt 0) {
        throw "Forbidden files detected in staged package: $($forbidden.FullName -join ', ')"
    }
    if (-not (Test-Path -LiteralPath (Join-Path $runtimeDir 'OfflineAnswer.dll'))) {
        throw 'Staged package is missing .offlineanswer\OfflineAnswer.dll.'
    }
}

function Resolve-IsccPath {
    if (-not [string]::IsNullOrWhiteSpace($env:ISCC_PATH) -and (Test-Path -LiteralPath $env:ISCC_PATH)) {
        return $env:ISCC_PATH
    }
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }
    foreach ($candidate in @(
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe'
    )) {
        if (Test-Path -LiteralPath $candidate) {
            return $candidate
        }
    }
    return $null
}

$script:ExcludedRuntimeTopDirs = [System.Collections.Generic.HashSet[string]]::new(
    [string[]]@('model', 'library', 'logs', 'library-cache', 'temp', 'engine-13045', 'knowledge', 'licenses'),
    [System.StringComparer]::OrdinalIgnoreCase)

$script:ExcludedRuntimeTopFiles = [System.Collections.Generic.HashSet[string]]::new(
    [string[]]@(
        'OfflineAnswer.exe',
        'OfflineAnswer.dll',
        'OfflineAnswer.deps.json',
        'OfflineAnswer.runtimeconfig.json',
        'build-manifest.json',
        'AppLogo.ico',
        'AppLogo.png',
        'Markdig-LICENSE.txt',
        '使用说明.md',
        'update-state.json',
        'runtime-profile.json',
        'log-upload.json',
        'log-upload-state.json',
        'pending-gpu-loads.json',
        'update-mirrors.json'
    ),
    [System.StringComparer]::OrdinalIgnoreCase)

$script:AppLayerTopFiles = @(
    'OfflineAnswer.exe',
    'OfflineAnswer.dll',
    'OfflineAnswer.deps.json',
    'OfflineAnswer.runtimeconfig.json',
    'build-manifest.json',
    'AppLogo.ico',
    'AppLogo.png',
    'Markdig-LICENSE.txt',
    '使用说明.md'
)

function Get-RuntimeDepsHash([string]$RuntimeDir) {
    if (-not (Test-Path -LiteralPath $RuntimeDir)) {
        return ''
    }
    $resolvedRoot = [IO.Path]::GetFullPath($RuntimeDir).TrimEnd('\') + '\'
    $entries = [System.Collections.Generic.List[object]]::new()

    Get-ChildItem -LiteralPath $RuntimeDir -Force | ForEach-Object {
        if ($_.PSIsContainer) {
            if ($script:ExcludedRuntimeTopDirs.Contains($_.Name)) {
                return
            }
            Get-ChildItem -LiteralPath $_.FullName -Recurse -File -Force | ForEach-Object {
                $rel = $_.FullName.Substring($resolvedRoot.Length).Replace('\', '/').ToLowerInvariant()
                $sha = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
                $entries.Add([pscustomobject]@{ Path = $rel; Sha256 = $sha })
            }
        } else {
            if ($script:ExcludedRuntimeTopFiles.Contains($_.Name)) {
                return
            }
            $rel = $_.FullName.Substring($resolvedRoot.Length).Replace('\', '/').ToLowerInvariant()
            $sha = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            $entries.Add([pscustomobject]@{ Path = $rel; Sha256 = $sha })
        }
    }

    if ($entries.Count -eq 0) {
        return ''
    }

    # Match UpdatePackageVerifier.ComputeRuntimeHash on every build locale.
    $entries.Sort([Comparison[object]]{ param($a, $b) [string]::CompareOrdinal($a.Path, $b.Path) })
    $sb = [System.Text.StringBuilder]::new($entries.Count * 96)
    foreach ($item in $entries) {
        [void]$sb.Append($item.Path).Append(':').Append($item.Sha256).Append("`n")
    }
    $sha256 = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes($sb.ToString())
        $hashBytes = $sha256.ComputeHash($bytes)
        return ([System.BitConverter]::ToString($hashBytes).Replace('-', '')).ToLowerInvariant()
    }
    finally {
        $sha256.Dispose()
    }
}

$workRoot = Join-Path ([IO.Path]::GetTempPath()) ("OfflineAnswer-Release-" + [guid]::NewGuid().ToString('N'))
$baseStage = Join-Path $workRoot 'base'
$updateStage = Join-Path $workRoot 'update'
$appStage = Join-Path $workRoot 'app'
$installerStage = Join-Path $workRoot 'installer'

try {
    $null = New-Item -ItemType Directory -Force $baseStage

    # Build clean Release binaries once into isolated staging directory.
    & (Join-Path $PSScriptRoot 'Publish-App.ps1') -Configuration Release -TargetRoot $baseStage -Version $Version -SkipKill
    if ($LASTEXITCODE -ne 0) {
        throw "Staging publish failed with exit code $LASTEXITCODE."
    }

    # Copy shared lightweight runtime text/data assets.
    $baseRuntime = Join-Path $baseStage '.offlineanswer'
    foreach ($dir in @('knowledge', 'licenses')) {
        $srcDir = Join-Path $sourceRuntime $dir
        if (-not (Test-Path -LiteralPath $srcDir)) {
            throw "Required resource directory missing: $srcDir"
        }
        Copy-Item -LiteralPath $srcDir -Destination (Join-Path $baseRuntime $dir) -Recurse -Force
    }
    $readmeSrc = Join-Path $sourceRuntime '使用说明.md'
    if (Test-Path -LiteralPath $readmeSrc) {
        Copy-Item -LiteralPath $readmeSrc -Destination (Join-Path $baseRuntime '使用说明.md') -Force
    }

    # 1) Build routine update stage (no config.json, no library/, no model/; engine optional).
    $null = New-Item -ItemType Directory -Force $updateStage
    Copy-Item -Path (Join-Path $baseStage '*') -Destination $updateStage -Recurse -Force
    if ($IncludeEngine) {
        $engineSrc = Join-Path $sourceRuntime 'engine-13045'
        if (-not (Test-Path -LiteralPath (Join-Path $engineSrc 'llama-server.exe'))) {
            throw "Missing engine-13045\llama-server.exe at $engineSrc"
        }
        Copy-Item -LiteralPath $engineSrc -Destination (Join-Path $updateStage '.offlineanswer\engine-13045') -Recurse -Force
    }
    Assert-NoForbiddenFiles -StageDir $updateStage -ForbidConfigAndLibrary $true

    # 1b) Build lightweight app-only update stage when engine is not bundled.
    $runtimeHash = ''
    if (-not $IncludeEngine) {
        $runtimeHash = Get-RuntimeDepsHash -RuntimeDir (Join-Path $updateStage '.offlineanswer')
        if ([string]::IsNullOrWhiteSpace($runtimeHash)) {
            throw 'Computed runtime_hash for update stage is empty.'
        }
        $appRuntime = Join-Path $appStage '.offlineanswer'
        $null = New-Item -ItemType Directory -Force $appRuntime
        Copy-Item -LiteralPath (Join-Path $updateStage 'OfflineAnswer.exe') -Destination (Join-Path $appStage 'OfflineAnswer.exe') -Force
        foreach ($fileName in $script:AppLayerTopFiles) {
            $srcFile = Join-Path $updateStage ".offlineanswer\$fileName"
            if (Test-Path -LiteralPath $srcFile) {
                Copy-Item -LiteralPath $srcFile -Destination (Join-Path $appRuntime $fileName) -Force
            }
        }
        foreach ($dirName in @('knowledge', 'licenses')) {
            $srcDir = Join-Path $updateStage ".offlineanswer\$dirName"
            if (Test-Path -LiteralPath $srcDir) {
                Copy-Item -LiteralPath $srcDir -Destination (Join-Path $appRuntime $dirName) -Recurse -Force
            }
        }
        Assert-NoForbiddenFiles -StageDir $appStage -ForbidConfigAndLibrary $true
    }

    # 2) Optional first-time GitHub installer stage (includes engine-13045 & clean config.json, no model/).
    $needInstallerStage = $IncludeFullInstaller -or $BuildSetupExe
    if ($needInstallerStage) {
        $null = New-Item -ItemType Directory -Force $installerStage
        Copy-Item -Path (Join-Path $baseStage '*') -Destination $installerStage -Recurse -Force
        $engineSrc = Join-Path $sourceRuntime 'engine-13045'
        if (-not (Test-Path -LiteralPath (Join-Path $engineSrc 'llama-server.exe'))) {
            throw "Missing engine-13045\llama-server.exe at $engineSrc"
        }
        Copy-Item -LiteralPath $engineSrc -Destination (Join-Path $installerStage '.offlineanswer\engine-13045') -Recurse -Force
        $null = New-Item -ItemType Directory -Force (Join-Path $installerStage 'library')

        $defaultConfig = [ordered]@{
            hotkey_defaults_version = 2
            answer_hotkey           = 'Ctrl+L'
            screenshot_hotkey       = 'Ctrl+S'
            online_mode        = $false
            online_base_url    = 'https://api.deepseek.com'
            online_model       = 'deepseek-flash'
            online_vision      = $false
            allow_local_http   = $false
            gpu_mode           = 'auto'
            exit_hotkey        = 'Ctrl+Alt+Shift+X'
            restart_hotkey     = 'Ctrl+Alt+Shift+R'
            retrieval_enabled  = $true
            show_inference_dot = $true
            threads            = 0
            active_model       = 'Qwen3.5-4B-Q4_K_M.gguf'
            models             = @(
                [ordered]@{ name = '2B'; file = 'Qwen3.5-2B-Q4_K_M.gguf'; description = '轻量高速，约 1.3 GB'; context_size = 8192 },
                [ordered]@{ name = '4B'; file = 'Qwen3.5-4B-Q4_K_M.gguf'; description = '准确率优先，约 2.7 GB'; context_size = 8192 }
            )
        }
        $utf8NoBom = [Text.UTF8Encoding]::new($false)
        [IO.File]::WriteAllText(
            (Join-Path $installerStage 'config.json'),
            ($defaultConfig | ConvertTo-Json -Depth 6),
            $utf8NoBom)
        Assert-NoForbiddenFiles -StageDir $installerStage -ForbidConfigAndLibrary $false
    }

    $issPath = Join-Path $PSScriptRoot 'installer\OfflineAnswer.iss'
    $iconPath = Join-Path $repoRoot 'src\AppLogo.ico'
    if ($BuildSetupExe) {
        if (-not (Test-Path -LiteralPath $issPath)) {
            throw "Inno Setup script not found: $issPath"
        }
        if (-not (Test-Path -LiteralPath $iconPath)) {
            throw "Application icon not found: $iconPath"
        }
    }

    if ($DryRun) {
        Write-Host "DryRun audit passed for v$Version (Repo=$Repository, IncludeEngine=$IncludeEngine, IncludeFullInstaller=$IncludeFullInstaller, IncludeNoModelZip=$IncludeNoModelZip, BuildSetupExe=$BuildSetupExe, RuntimeHash=$runtimeHash)."
        return
    }

    $null = New-Item -ItemType Directory -Force $OutputDir
    $updateAssetName = "OfflineAnswer-Update-v$Version.zip"
    $updateZipPath = Join-Path $OutputDir $updateAssetName
    New-CleanZipFromDirectory -SourceDir $updateStage -ZipPath $updateZipPath

    $updateInfo = Get-Item -LiteralPath $updateZipPath
    $updateSha256 = (Get-FileHash -LiteralPath $updateZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $downloadUrl = "https://github.com/$Repository/releases/download/v$Version/$updateAssetName"

    $cleanMirrors = @($Mirrors | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | ForEach-Object { $_.Trim() })
    $manifest = [ordered]@{
        version         = $Version
        asset           = $updateAssetName
        url             = $downloadUrl
        sha256          = $updateSha256
        size            = $updateInfo.Length
        includes_engine = [bool]$IncludeEngine
        published_at    = [DateTimeOffset]::UtcNow.ToString('o')
        mirrors         = $cleanMirrors
        notes           = $Notes
    }

    if (-not [string]::IsNullOrWhiteSpace($SigningKeyPath)) {
        if (-not (Test-Path -LiteralPath $SigningKeyPath)) {
            throw "Signing key file not found: $SigningKeyPath"
        }
        $pem = Get-Content -LiteralPath $SigningKeyPath -Raw -Encoding UTF8
        $ecdsa = [System.Security.Cryptography.ECDsa]::Create()
        try {
            $ecdsa.ImportFromPem($pem)
            $payload = "$Version`n$updateAssetName`n$updateSha256`n$($updateInfo.Length)"
            $payloadBytes = [Text.Encoding]::UTF8.GetBytes($payload)
            $sigBytes = $ecdsa.SignData($payloadBytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256)
            $manifest.signature = [Convert]::ToBase64String($sigBytes)
        }
        finally {
            $ecdsa.Dispose()
        }
    }

    $appZipPath = $null
    if (-not $IncludeEngine) {
        $appAssetName = "OfflineAnswer-App-v$Version.zip"
        $appZipPath = Join-Path $OutputDir $appAssetName
        New-CleanZipFromDirectory -SourceDir $appStage -ZipPath $appZipPath

        $appInfo = Get-Item -LiteralPath $appZipPath
        $appSha256 = (Get-FileHash -LiteralPath $appZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $appDownloadUrl = "https://github.com/$Repository/releases/download/v$Version/$appAssetName"
        $appEntry = [ordered]@{
            asset        = $appAssetName
            url          = $appDownloadUrl
            sha256       = $appSha256
            size         = $appInfo.Length
            runtime_hash = $runtimeHash
        }
        if (-not [string]::IsNullOrWhiteSpace($SigningKeyPath)) {
            $pem = Get-Content -LiteralPath $SigningKeyPath -Raw -Encoding UTF8
            $ecdsa = [System.Security.Cryptography.ECDsa]::Create()
            try {
                $ecdsa.ImportFromPem($pem)
                $appPayload = "$Version`n$appAssetName`n$appSha256`n$($appInfo.Length)`n$runtimeHash"
                $appPayloadBytes = [Text.Encoding]::UTF8.GetBytes($appPayload)
                $appSigBytes = $ecdsa.SignData($appPayloadBytes, [System.Security.Cryptography.HashAlgorithmName]::SHA256)
                $appEntry.signature = [Convert]::ToBase64String($appSigBytes)
            }
            finally {
                $ecdsa.Dispose()
            }
        }
        $manifest.app_package = $appEntry
        Write-Host "App package:    $appZipPath ($([math]::Round($appInfo.Length / 1MB, 2)) MB, runtime_hash=$runtimeHash)"
    }

    $manifestPath = Join-Path $OutputDir 'update-manifest.json'
    $utf8NoBom = [Text.UTF8Encoding]::new($false)
    [IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 6), $utf8NoBom)

    Write-Host "Update package: $updateZipPath ($([math]::Round($updateInfo.Length / 1MB, 2)) MB)"
    Write-Host "Manifest:       $manifestPath"
    Write-Host "SHA-256:        $updateSha256"

    if ($BuildSetupExe) {
        $iscc = Resolve-IsccPath
        if (-not $iscc) {
            throw 'Inno Setup compiler (ISCC.exe) not found. Install Inno Setup 6 or set ISCC_PATH.'
        }
        $setupExeName = "OfflineAnswer-Setup-v$Version-win-x64.exe"
        $setupExePath = Join-Path $OutputDir $setupExeName
        if (Test-Path -LiteralPath $setupExePath) {
            Remove-Item -LiteralPath $setupExePath -Force
        }
        Write-Host "Compiling installer with $iscc -> $setupExePath"
        & $iscc "/DMyAppVersion=$Version" "/DSourceDir=$installerStage" "/DOutputDir=$OutputDir" "/DAppIconPath=$iconPath" $issPath
        if ($LASTEXITCODE -ne 0) {
            throw "Inno Setup compilation failed with exit code $LASTEXITCODE."
        }
        if (-not (Test-Path -LiteralPath $setupExePath)) {
            throw "Expected installer output not found: $setupExePath"
        }
        $setupInfo = Get-Item -LiteralPath $setupExePath
        $setupSha256 = (Get-FileHash -LiteralPath $setupExePath -Algorithm SHA256).Hash.ToLowerInvariant()
        Write-Host "Setup installer: $setupExePath ($([math]::Round($setupInfo.Length / 1MB, 2)) MB)"
        Write-Host "Setup SHA-256:   $setupSha256"
        & "$PSScriptRoot/Clean-Outputs.ps1" -ReplacedBy $setupExePath
    }

    if ($IncludeFullInstaller -and $IncludeNoModelZip) {
        $installerName = "OfflineAnswer-v$Version-win-x64-NoModel.zip"
        $installerZipPath = Join-Path $OutputDir $installerName
        New-CleanZipFromDirectory -SourceDir $installerStage -ZipPath $installerZipPath
        $installerInfo = Get-Item -LiteralPath $installerZipPath
        Write-Host "NoModel setup:  $installerZipPath ($([math]::Round($installerInfo.Length / 1MB, 2)) MB)"
        & "$PSScriptRoot/Clean-Outputs.ps1" -ReplacedBy $installerZipPath
    }
    if ($appZipPath) {
        & "$PSScriptRoot/Clean-Outputs.ps1" -ReplacedBy $appZipPath
    }
    & "$PSScriptRoot/Clean-Outputs.ps1" -ReplacedBy $updateZipPath
}
finally {
    if (Test-Path -LiteralPath $workRoot) {
        Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
