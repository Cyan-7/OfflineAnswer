#requires -Version 7.0
param([string[]] $Path = @((Join-Path $PSScriptRoot '../OfflineAnswer.log')))
$ErrorActionPreference = 'Stop'
$requests = @{}
$events = @{}
$invalid = 0
foreach ($file in $Path) {
    foreach ($line in [IO.File]::ReadLines((Resolve-Path -LiteralPath $file).Path)) {
        try { $row = ConvertFrom-Json -InputObject $line -Depth 12 -ErrorAction Stop }
        catch { $invalid++; continue }
        if ($row.schema -ne 1 -or !$row.kind) { $invalid++; continue }
        $events[$row.kind]++
        if (!$row.request) { continue }
        $id = "$($row.session)/$($row.request)"
        if (!$requests.ContainsKey($id)) { $requests[$id] = @{} }
        $requests[$id][$row.kind] = $row.data
        $requests[$id].build = $row.build
    }
}
function Get-Percentile($values, [double] $quantile) {
    $sorted = @($values | Where-Object { $null -ne $_ } | Sort-Object)
    if ($sorted.Count) { [math]::Round($sorted[[int][math]::Ceiling($sorted.Count * $quantile) - 1], 1) }
}

$rows = foreach ($request in $requests.Values) {
    $end = $request.request_end
    if (!$end) { continue }
    [pscustomobject]@{
        Build = $request.build
        Model = $end.model
        Tier = $end.plan.tier
        Image = $end.image
        Outcome = $end.outcome
        First = $end.first_text_ms
        Total = $end.total_ms
        Retry = $request.tuning.retried -or $end.recoveries -gt 0 -or $request.generation.number -gt 1
        Tps = $(if ($request.tuning.accepted) { $request.generation.gen_tps })
    }
}
$summary = foreach ($group in ($rows | Group-Object Build,Model,Tier,Image)) {
    $ok = @($group.Group | Where-Object Outcome -eq 'ok')
    $failed = @($group.Group | Where-Object Outcome -eq 'failed').Count
    [pscustomobject]@{
        Group = $group.Name
        Requests = $group.Count
        Failed = $failed
        FailedPct = [math]::Round(100 * $failed / $group.Count, 1)
        Cancelled = $group.Count - $ok.Count - $failed
        Retried = @($group.Group | Where-Object Retry).Count
        FirstTextP50Ms = Get-Percentile $ok.First 0.5
        FirstTextP95Ms = Get-Percentile $ok.First 0.95
        TotalP50Ms = Get-Percentile $ok.Total 0.5
        TotalP95Ms = Get-Percentile $ok.Total 0.95
        GenTpsMedian = Get-Percentile $ok.Tps 0.5
    }
}
[pscustomobject]@{ Events = $events; SkippedLines = $invalid; Local = @($summary) } | ConvertTo-Json -Depth 5
