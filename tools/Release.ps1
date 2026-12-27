param(
    [string]$Version = '',
    [ValidateSet('patch', 'minor', 'major')][string]$Bump = 'patch',
    [switch]$SkipTests,
    [switch]$SkipPush,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path $PSScriptRoot
$csprojPath = Join-Path $repoRoot 'src\OfflineAnswer.csproj'
$engineManifestPath = Join-Path $PSScriptRoot 'engine-manifest.json'

# 1. Resolve current and target version
$currentVersion = (& "$PSScriptRoot/Get-ReleaseVersion.ps1").Trim()
if ([string]::IsNullOrWhiteSpace($currentVersion) -or $currentVersion -notmatch '^\d+\.\d+\.\d+$') {
    throw "Current project version is not valid semver (X.Y.Z): '$currentVersion'"
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $parts = $currentVersion.Split('.') | ForEach-Object { [int]$_ }
    $targetVersion = switch ($Bump) {
        'major' { "$($parts[0] + 1).0.0" }
        'minor' { "$($parts[0]).$($parts[1] + 1).0" }
        default { "$($parts[0]).$($parts[1]).$($parts[2] + 1)" }
    }
} else {
    $targetVersion = $Version.Trim().TrimStart('v', 'V')
    if ($targetVersion -notmatch '^\d+\.\d+\.\d+$') {
        throw "Target version must match X.Y.Z format: '$Version'"
    }
}

if ([version]$targetVersion -le [version]$currentVersion) {
    throw "Target version v$targetVersion must be greater than current version v$currentVersion."
}

$tagName = "v$targetVersion"

# 2. Check git branch and clean working tree
$branch = (& git -C $repoRoot branch --show-current).Trim()
if ($LASTEXITCODE -ne 0) {
    throw 'Failed to determine current git branch.'
}
if ($branch -ne 'master') {
    throw "Releases must be created from 'master' branch (current branch: '$branch')."
}

$dirty = @(& git -C $repoRoot status --porcelain)
if ($LASTEXITCODE -ne 0) {
    throw 'Failed to inspect git working tree status.'
}
if ($dirty.Count -gt 0) {
    $preview = ($dirty | Select-Object -First 10) -join "`n  "
    throw "Working tree has uncommitted changes. Commit or clean them before releasing:`n  $preview"
}

# 3. Verify engine manifest exists
if (-not (Test-Path -LiteralPath $engineManifestPath)) {
    throw "Missing engine manifest: $engineManifestPath"
}

# 4. Ensure target tag does not exist locally or remotely
$localTag = ((& git -C $repoRoot tag -l $tagName) | Out-String).Trim()
if ($LASTEXITCODE -ne 0) {
    throw 'Failed to check local git tags.'
}
if ($localTag) {
    throw "Tag '$tagName' already exists locally."
}

$remoteTag = ((& git -C $repoRoot ls-remote --tags origin "refs/tags/$tagName") | Out-String).Trim()
if ($LASTEXITCODE -ne 0) {
    throw 'Failed to check remote git tags on origin.'
}
if (-not [string]::IsNullOrWhiteSpace($remoteTag)) {
    throw "Tag '$tagName' already exists on origin."
}

if ($DryRun) {
    Write-Host "DryRun passed: ready to release v$currentVersion -> $tagName"
    Write-Host "  Branch:  $branch (clean)"
    Write-Host "  Engine:  $engineManifestPath (present)"
    Write-Host "  Actions: update src/OfflineAnswer.csproj, commit 'chore(release): $tagName', tag '$tagName'$(if (-not $SkipPush) { ', push master and tag to origin' })"
    return
}

# 5. Run regression checks (matches GitHub Actions release workflow)
if (-not $SkipTests) {
    foreach ($flag in @('--update-smoke', '--model-smoke', '--config-smoke')) {
        Write-Host "Running regression check: $flag"
        & dotnet run --project (Join-Path $repoRoot 'tests\Regression\Regression.csproj') -c Release -- $flag
        if ($LASTEXITCODE -ne 0) {
            throw "Regression check failed ($flag) with exit code $LASTEXITCODE."
        }
    }
}

# 6. Update <Version> in src/OfflineAnswer.csproj
$csprojRaw = Get-Content -LiteralPath $csprojPath -Raw -Encoding UTF8
$pattern = '(<Version>)[^<]+(</Version>)'
if ($csprojRaw -notmatch $pattern) {
    throw "Could not find <Version> element in $csprojPath"
}
$updatedCsproj = [regex]::Replace($csprojRaw, $pattern, "`${1}$targetVersion`${2}", 1)
$utf8NoBom = [Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText($csprojPath, $updatedCsproj, $utf8NoBom)

$verifiedVersion = (& "$PSScriptRoot/Get-ReleaseVersion.ps1").Trim()
if ($verifiedVersion -cne $targetVersion) {
    throw "Version verification failed after updating csproj: expected '$targetVersion', got '$verifiedVersion'"
}

# 7. Commit and tag
& git -C $repoRoot add -- src/OfflineAnswer.csproj
if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }

& git -C $repoRoot commit -m "chore(release): $tagName"
if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }

& git -C $repoRoot tag -a $tagName -m "OfflineAnswer $tagName"
if ($LASTEXITCODE -ne 0) { throw 'git tag failed.' }

$commitSha = (& git -C $repoRoot rev-parse --short HEAD).Trim()

# 8. Push branch and tag
if (-not $SkipPush) {
    & git -C $repoRoot push origin master
    if ($LASTEXITCODE -ne 0) { throw 'git push origin master failed.' }

    & git -C $repoRoot push origin $tagName
    if ($LASTEXITCODE -ne 0) { throw "git push origin $tagName failed." }
}

Write-Host ""
Write-Host "Release triggered successfully:"
Write-Host "  Version: $targetVersion (was $currentVersion)"
Write-Host "  Tag:     $tagName"
Write-Host "  Commit:  $commitSha"
if ($SkipPush) {
    Write-Host "  Push:    skipped (-SkipPush). Push with: git push origin master && git push origin $tagName"
} else {
    Write-Host "  Actions: https://github.com/Cyan-7/OfflineAnswer/actions"
    Write-Host "  Release: https://github.com/Cyan-7/OfflineAnswer/releases/tag/$tagName"
}
