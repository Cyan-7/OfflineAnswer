# Sample the benchmark host and its current child. Missing GPU counters stay null.
param([int]$HostProcess, [string]$TargetFile)
$ErrorActionPreference = 'Stop'
$hostStart = (Get-Process -Id $HostProcess).StartTime
while ($true) {
    $runner = Get-Process -Id $HostProcess -ErrorAction SilentlyContinue
    if (!$runner -or $runner.StartTime -ne $hostStart) { break }
    $engineId = $appId = 0
    if (Test-Path -LiteralPath $TargetFile) {
        try {
            $ids = [IO.File]::ReadAllText($TargetFile).Split(',')
            [void][int]::TryParse($ids[0], [ref]$engineId)
            if ($ids.Length -eq 2) { [void][int]::TryParse($ids[1], [ref]$appId) }
        } catch [IO.IOException] { continue }
    }
    if ($engineId -gt 0) {
        $engine = Get-Process -Id $engineId -ErrorAction SilentlyContinue
        if ($engine -and $engine.ProcessName -eq 'llama-server') {
            $dedicated = $shared = $appDedicated = $appShared = $null
            try {
                $filter = "Name LIKE 'pid_$($engineId)[_]%'"
                if ($appId) { $filter += " OR Name LIKE 'pid_$($appId)[_]%'" }
                $counters = Get-CimInstance Win32_PerfFormattedData_GPUPerformanceCounters_GPUProcessMemory -Filter $filter
                $gpu = $counters | Where-Object Name -Like "pid_$($engineId)_*"
                $appGpu = $counters | Where-Object Name -Like "pid_$($appId)_*"
                if ($appGpu) {
                    $appDedicated = ($appGpu | Measure-Object DedicatedUsage -Sum).Sum
                    $appShared = ($appGpu | Measure-Object SharedUsage -Sum).Sum
                }
                if ($gpu) {
                    $dedicated = ($gpu | Measure-Object DedicatedUsage -Sum).Sum
                    $shared = ($gpu | Measure-Object SharedUsage -Sum).Sum
                }
            } catch { }
            [Console]::WriteLine((@{
                pid=$engineId
                appPid=$appId
                appDedicated=$appDedicated
                appShared=$appShared
                engineWorking=$engine.PeakWorkingSet64
                engineCommit=$engine.PeakPagedMemorySize64
                runnerWorking=$runner.WorkingSet64
                runnerPrivate=$runner.PrivateMemorySize64
                dedicated=$dedicated
                shared=$shared
            } | ConvertTo-Json -Compress))
        }
    }
    Start-Sleep -Milliseconds 100
}
