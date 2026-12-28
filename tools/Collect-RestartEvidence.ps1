# Run on the affected Windows PC. Only the System log is read. No elevation,
# network, event messages, machine names, dumps or application content required.
[CmdletBinding()]
param(
    [datetime]$Since = (Get-Date).AddDays(-7),
    [datetime]$Until = (Get-Date),
    [string]$OutFile = (Join-Path $PSScriptRoot ("RestartEvidence-{0:yyyyMMdd-HHmmss}.json" -f (Get-Date)))
)
$ErrorActionPreference = 'Stop'
if ($Since -ge $Until) { throw 'Since must precede Until.' }
$filter = @{LogName='System'; StartTime=$Since; EndTime=$Until; Level=1,2,3,4}
$events = [System.Collections.Generic.List[object]]::new()
try {
    Get-WinEvent -FilterHashtable $filter -ErrorAction Stop | ForEach-Object {
        $e = $_
        $keep = switch ($e.ProviderName) {
            'Microsoft-Windows-Kernel-Power' { $e.Id -eq 41 }
            'Microsoft-Windows-Kernel-General' { $e.Id -in 12,13 }
            'Microsoft-Windows-WER-SystemErrorReporting' { $e.Id -eq 1001 }
            'EventLog' { $e.Id -in 6005,6006,6008 }
            'User32' { $e.Id -eq 1074 }
            'Microsoft-Windows-WHEA-Logger' { $true }
            'Microsoft-Windows-Resource-Exhaustion-Detector' { $e.Id -eq 2004 }
            default { $e.Level -le 3 -and $e.ProviderName -match '^(Display|nvlddmkm|igfx\w*|amdkmd\w*|disk|stornvme|storahci|volmgr|Microsoft-Windows-DxgKrnl)$' }
        }
        if ($keep) {
            $row = [ordered]@{utc=$e.TimeCreated.ToUniversalTime().ToString('o'); provider=$e.ProviderName; id=$e.Id; level=$e.Level}
            if ($e.ProviderName -eq 'Microsoft-Windows-Kernel-Power' -and $e.Id -eq 41) {
                foreach ($d in ([xml]$e.ToXml()).Event.EventData.Data) {
                    if ($d.Name -in 'BugcheckCode','PowerButtonTimestamp','SleepInProgress','LongPowerButtonPressDetected' -and
                        $d.InnerText -match '^(\d+|true|false)$') { $row[$d.Name] = $d.InnerText }
                }
            }
            $events.Add([pscustomobject]$row)
        }
        $e.Dispose()
    }
} catch {
    if ($_.FullyQualifiedErrorId -notlike 'NoMatchingEventsFound*') { throw }
}
$report = [ordered]@{
    sinceUtc = $Since.ToUniversalTime().ToString('o')
    untilUtc = $Until.ToUniversalTime().ToString('o')
    events = @($events | Sort-Object utc)
}
$report | ConvertTo-Json -Depth 5 | Out-File -LiteralPath $OutFile -Encoding utf8 -NoClobber
Write-Output ("Saved {0} events to {1}" -f $events.Count, $OutFile)
