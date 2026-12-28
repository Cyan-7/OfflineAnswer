<#
.SYNOPSIS
    Pulls sanitized OfflineAnswer telemetry logs from Cloudflare Worker + D1.
.DESCRIPTION
    Reads admin_token and endpoint from .build/telemetry-secrets.json by default
    (or OFFLINEANSWER_TELEMETRY_ADMIN_TOKEN / -AdminToken), downloads any new
    batches incrementally, merges them into merged.jsonl, writes summary.md, and
    prints either a human-readable summary or machine-readable JSON (-Json).
#>
[CmdletBinding()]
param(
    [string]$Day,
    [string]$HostId,
    [ValidateRange(0, 8760)]
    [double]$SinceHours = 0,
    [ValidateRange(1, 200)]
    [int]$Limit = 100,
    [string]$BaseUrl,
    [string]$AdminToken,
    [string]$OutDir = (Join-Path $PSScriptRoot '../.build/pulled-logs'),
    [switch]$Force,
    [switch]$Json
)

$ErrorActionPreference = 'Stop'

function Get-PropValue {
    param($Obj, [string[]]$Names)
    if ($null -eq $Obj) { return $null }
    foreach ($name in $Names) {
        $p = $Obj.PSObject.Properties[$name]
        if ($null -ne $p -and $null -ne $p.Value -and "$($p.Value)" -ne '') {
            return $p.Value
        }
    }
    return $null
}

function ConvertTo-UtcOffset {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $null }
    $dto = [DateTimeOffset]::MinValue
    if ([DateTimeOffset]::TryParse($Value, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal, [ref]$dto)) {
        return $dto
    }
    return $null
}

# Load defaults from local gitignored secrets file when available.
$secretsPath = Join-Path $PSScriptRoot '../.build/telemetry-secrets.json'
if (Test-Path -LiteralPath $secretsPath) {
    $secrets = Get-Content -LiteralPath $secretsPath -Raw | ConvertFrom-Json
    if (-not $AdminToken -and $secrets.admin_token) { $AdminToken = [string]$secrets.admin_token }
    if (-not $BaseUrl -and $secrets.endpoint) {
        $uri = [Uri]$secrets.endpoint
        $BaseUrl = "$($uri.Scheme)://$($uri.Authority)"
    }
}

if (-not $AdminToken -and $env:OFFLINEANSWER_TELEMETRY_ADMIN_TOKEN) {
    $AdminToken = $env:OFFLINEANSWER_TELEMETRY_ADMIN_TOKEN
}
if (-not $BaseUrl) { $BaseUrl = 'https://logs.cyanhost.me' }
$BaseUrl = $BaseUrl.TrimEnd('/')

if (-not $AdminToken) {
    throw 'Missing admin token. Provide -AdminToken, set OFFLINEANSWER_TELEMETRY_ADMIN_TOKEN, or keep .build/telemetry-secrets.json.'
}

$query = @("limit=$Limit")
if ($Day) { $query += "day=$([Uri]::EscapeDataString($Day))" }
if ($HostId) { $query += "host=$([Uri]::EscapeDataString($HostId))" }
$listUrl = "$BaseUrl/v1/logs?$($query -join '&')"
$headers = @{ Authorization = "Bearer $AdminToken" }

$listResp = Invoke-RestMethod -TimeoutSec 15 -Headers $headers -Uri $listUrl
$batches = @($listResp.batches)

$resolvedOut = [IO.Path]::GetFullPath($OutDir)
$batchDir = Join-Path $resolvedOut 'batches'
New-Item -ItemType Directory -Force -Path $batchDir | Out-Null

$downloaded = 0
$skipped = 0
$batchEntries = [System.Collections.Generic.List[object]]::new()

foreach ($b in $batches) {
    $safeHost = ($b.host -replace '[^a-zA-Z0-9._-]', '_')
    $safeDay = ($b.day -replace '[^0-9-]', '_')
    $safeId = ($b.id -replace '[^a-zA-Z0-9._-]', '_')
    $target = Join-Path $batchDir "${safeDay}_${safeHost}_${safeId}.jsonl"
    $batchEntries.Add([pscustomobject]@{
        Path = $target
        Host = if ($b.host) { [string]$b.host } else { '' }
        SortKey = "${safeDay}_${safeHost}_${safeId}"
    })

    if ((Test-Path -LiteralPath $target) -and -not $Force) {
        $skipped++
        continue
    }

    $dlUrl = "$BaseUrl/v1/logs/download?id=$([Uri]::EscapeDataString([string]$b.id))"
    $content = (Invoke-WebRequest -TimeoutSec 20 -Headers $headers -Uri $dlUrl -UseBasicParsing).Content
    $rawText = if ($content -is [byte[]]) {
        [System.Text.Encoding]::UTF8.GetString($content)
    } else {
        [string]$content
    }
    [IO.File]::WriteAllText($target, $rawText, [System.Text.UTF8Encoding]::new($false))
    $downloaded++
}

$cutoffUtc = if ($SinceHours -gt 0) { [DateTimeOffset]::UtcNow.AddHours(-$SinceHours) } else { $null }
$windowLabel = if ($cutoffUtc) {
    "since $($cutoffUtc.ToString('yyyy-MM-ddTHH:mm:ssZ')) (last $SinceHours h)"
} elseif ($Day) {
    "day=$Day"
} else {
    'all fetched batches'
}

# Merge oldest-first so chronological ordering matches session timelines.
$mergedPath = Join-Path $resolvedOut 'merged.jsonl'
$summaryPath = Join-Path $resolvedOut 'summary.md'
$allLines = [System.Collections.Generic.List[string]]::new()
$hosts = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$kindCounts = @{}
$sessions = @{}
$recentErrors = [System.Collections.Generic.List[object]]::new()
$errorCount = 0

foreach ($entry in ($batchEntries | Sort-Object SortKey)) {
    if (-not (Test-Path -LiteralPath $entry.Path)) { continue }
    foreach ($line in [IO.File]::ReadLines($entry.Path)) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }

        $obj = $null
        try { $obj = $line | ConvertFrom-Json } catch { }

        $utcStr = if ($obj) { [string](Get-PropValue $obj @('utc', 'ts', 'time')) } else { '' }
        $utcDto = ConvertTo-UtcOffset $utcStr

        if ($cutoffUtc) {
            if ($null -eq $utcDto -or $utcDto -lt $cutoffUtc) { continue }
        }

        $allLines.Add($line)
        if ($null -eq $obj) { continue }

        $data = Get-PropValue $obj @('data')
        $hostVal = [string](Get-PropValue $data @('host'))
        if (-not $hostVal) { $hostVal = [string](Get-PropValue $obj @('host')) }
        if (-not $hostVal) { $hostVal = $entry.Host }
        if ($hostVal) { [void]$hosts.Add($hostVal) }

        $kindVal = [string](Get-PropValue $obj @('kind', 'event'))
        $isError = $false
        if ($kindVal) {
            if ($kindCounts.ContainsKey($kindVal)) { $kindCounts[$kindVal]++ } else { $kindCounts[$kindVal] = 1 }
            if ($kindVal -match 'failed|error|interrupted|unclean|timeout') {
                $isError = $true
                $errorCount++
            }
        }

        $sessVal = [string](Get-PropValue $obj @('session', 'session_id', 'sid'))
        if (-not $sessVal) { $sessVal = [string](Get-PropValue $data @('session', 'session_id')) }
        if (-not $sessVal) { $sessVal = 'unknown' }

        if (-not $sessions.ContainsKey($sessVal)) {
            $sessions[$sessVal] = [ordered]@{
                session    = $sessVal
                host       = $hostVal
                start_utc  = $utcStr
                end_utc    = $utcStr
                model      = ''
                gpu_mode   = ''
                os         = ''
                events     = 0
                errors     = 0
            }
        }
        $s = $sessions[$sessVal]
        $s.events++
        if ($isError) { $s.errors++ }
        if ($hostVal -and -not $s.host) { $s.host = $hostVal }
        if ($utcStr) {
            if (-not $s.start_utc -or $utcStr -lt $s.start_utc) { $s.start_utc = $utcStr }
            if (-not $s.end_utc -or $utcStr -gt $s.end_utc) { $s.end_utc = $utcStr }
        }
        if ($data) {
            $modelVal = [string](Get-PropValue $data @('model', 'model_name', 'active_model'))
            $gpuModeVal = [string](Get-PropValue $data @('gpu_mode', 'mode', 'backend'))
            $osVal = [string](Get-PropValue $data @('os', 'os_version'))
            if ($modelVal) { $s.model = $modelVal }
            if ($gpuModeVal) { $s.gpu_mode = $gpuModeVal }
            if ($osVal -and -not $s.os) { $s.os = $osVal }
        }

        if ($isError) {
            $detail = [string](Get-PropValue $data @('error', 'reason', 'message', 'phase', 'code'))
            if (-not $detail) { $detail = [string](Get-PropValue $obj @('message', 'msg')) }
            if ($detail.Length -gt 160) { $detail = $detail.Substring(0, 157) + '...' }
            $recentErrors.Add([pscustomobject]@{
                utc     = $utcStr
                kind    = $kindVal
                session = $sessVal
                host    = $hostVal
                detail  = $detail
            })
        }
    }
}

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllLines($mergedPath, $allLines, $utf8NoBom)

$topKinds = @(
    $kindCounts.GetEnumerator() |
        Sort-Object Value -Descending |
        Select-Object -First 20 |
        ForEach-Object { [pscustomobject]@{ kind = $_.Key; count = $_.Value } }
)
$hostList = @($hosts | Sort-Object)
$sessionList = @($sessions.Values | Sort-Object { $_.start_utc } -Descending | ForEach-Object { [pscustomobject]$_ })
$errorTail = @($recentErrors | Sort-Object utc -Descending | Select-Object -First 30)
$generatedUtc = [DateTimeOffset]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')

# Write summary.md
$md = [System.Collections.Generic.List[string]]::new()
$md.Add('# OfflineAnswer Telemetry Summary')
$md.Add('')
$md.Add("- Generated (UTC): ``$generatedUtc``")
$md.Add("- Window: ``$windowLabel``")
$md.Add("- Source: ``$BaseUrl``")
$md.Add("- Batches fetched: **$($batches.Count)** (new: $downloaded, cached: $skipped)")
$md.Add("- Total lines: **$($allLines.Count)** | Hosts: **$($hostList.Count)** | Sessions: **$($sessionList.Count)** | Error/fault events: **$errorCount**")
$md.Add("- Merged JSONL: ``$mergedPath``")
$md.Add('')
$md.Add('## Hosts')
if ($hostList.Count -eq 0) {
    $md.Add('- _No hosts recorded._')
} else {
    foreach ($h in $hostList) { $md.Add("- ``$h``") }
}
$md.Add('')
$md.Add('## Sessions')
if ($sessionList.Count -eq 0) {
    $md.Add('_No sessions in window._')
} else {
    $md.Add('| Session | Host | Start (UTC) | End (UTC) | Model | GPU Mode | OS | Events | Errors |')
    $md.Add('|---|---|---|---|---|---|---|---:|---:|')
    foreach ($s in $sessionList) {
        $md.Add("| ``$($s.session)`` | ``$($s.host)`` | $($s.start_utc) | $($s.end_utc) | $($s.model) | $($s.gpu_mode) | $($s.os) | $($s.events) | $($s.errors) |")
    }
}
$md.Add('')
$md.Add('## Top Event Kinds')
if ($topKinds.Count -eq 0) {
    $md.Add('_No events in window._')
} else {
    $md.Add('| Kind | Count |')
    $md.Add('|---|---:|')
    foreach ($tk in $topKinds) {
        $md.Add("| ``$($tk.kind)`` | $($tk.count) |")
    }
}
$md.Add('')
$md.Add('## Recent Error / Fault Events')
if ($errorTail.Count -eq 0) {
    $md.Add('_None._')
} else {
    foreach ($e in $errorTail) {
        $d = if ($e.detail) { " — $($e.detail)" } else { '' }
        $md.Add("- ``$($e.utc)`` [``$($e.kind)``] host=``$($e.host)`` session=``$($e.session)``$d")
    }
}
[IO.File]::WriteAllLines($summaryPath, $md, $utf8NoBom)

$resultObj = [ordered]@{
    generated_utc  = $generatedUtc
    source         = $BaseUrl
    window         = $windowLabel
    batches        = [ordered]@{
        fetched = $batches.Count
        new     = $downloaded
        cached  = $skipped
    }
    total_lines    = $allLines.Count
    error_count    = $errorCount
    hosts          = $hostList
    sessions       = $sessionList
    top_kinds      = $topKinds
    recent_errors  = $errorTail
    merged_path    = $mergedPath
    summary_path   = $summaryPath
}

if ($Json) {
    $resultObj | ConvertTo-Json -Depth 6
} else {
    Write-Output "Batches fetched: $($batches.Count) (new: $downloaded, cached: $skipped)"
    Write-Output "Window: $windowLabel"
    Write-Output "Total lines: $($allLines.Count) | Hosts: $($hostList.Count) | Sessions: $($sessionList.Count) | Error/fault events: $errorCount"
    Write-Output "Merged file: $mergedPath"
    Write-Output "Summary file: $summaryPath"

    if ($topKinds.Count -gt 0) {
        Write-Output '--- Event kinds (top 20) ---'
        foreach ($tk in $topKinds) {
            Write-Output ("  {0,-30} {1}" -f $tk.kind, $tk.count)
        }
    }
}
