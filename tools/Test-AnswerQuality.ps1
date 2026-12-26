# Run each build in a fresh pwsh process. No API calls, clipboard access or config writes.
param(
    [string]$AssemblyPath = (Join-Path $PSScriptRoot '../.offlineanswer/OfflineAnswer.dll'),
    [ValidateSet('2B','4B')][string[]]$Models = @('2B','4B'),
    [string[]]$Cases,
    [switch]$Holdout
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$runtime = Join-Path $root '.offlineanswer'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path $AssemblyPath).Path)
$flags = [Reflection.BindingFlags]'NonPublic,Public,Instance'
$settingsType = $assembly.GetType('OfflineAnswer.AppSettings', $true)
$modelType = $assembly.GetType('OfflineAnswer.LocalModel', $true)
$items = [ordered]@{
    broadcast = "单选题：192.168.1.66/26 的广播地址是哪一个？注意区分网络地址。`nA. 192.168.1.64`nB. 192.168.1.127`nC. 192.168.1.66`nD. 192.168.1.128"
    implicit = '已知甲是乙的两倍，乙为 6，求甲。'
    negative = '计算 2 减 7。只输出结果，负号和数字之间留一个空格。'
    multi = "哪些是质数？按原顺序只写字母。`nA. 9`nB. 11`nC. 13`nD. 21"
    trace = "s = 0`nfor i in range(1, 6):`n    if i % 2:`n        s += i * i`nprint(s)"
    partial = "print(int(input()) + 1) 的输出是多少？"
    structured = '按顺序输出 red 和 blue 的 YAML 列表，每行一个元素，使用短横线。只输出列表。'
    combined = '把 45 转为二进制，再求其中 1 的个数。给出两项结果。'
}
if ($Holdout) {
    $items = [ordered]@{
        reordered = "以下哪一项不是 3 的倍数？只输出选项字母。`nA. 27`nB. 42`nC. 52`nD. 81"
        literal = '只输出一行 JSON，键名是 price，数值是负三点五。'
        loop = "这段程序输出什么？`nx = 3`nfor n in [1, 2, 4]:`n    x = 2*x - n`nprint(x)"
        multiple = '长方形周长为 30，长为 9。求宽和面积，结果带上单位厘米和平方厘米。'
    }
}
foreach ($size in $Models) {
    $settings = [Activator]::CreateInstance($settingsType, $true)
    $settingsType.GetProperty('ActiveModel').SetValue($settings, "Qwen3.5-$size-Q4_K_M.gguf")
    $settingsType.GetProperty('RetrievalEnabled').SetValue($settings, $false)
    $model = $modelType.GetConstructors($flags)[0].Invoke(@($runtime.PSObject.BaseObject, $settings.PSObject.BaseObject, $null))
    try {
        $warmup = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(3))
        try {
            $null = $modelType.GetMethod('WaitUntilReadyAsync', $flags).Invoke($model, @($warmup.Token)).GetAwaiter().GetResult()
        } finally { $warmup.Dispose() }
        foreach ($key in $items.Keys) {
            if ($Cases -and $key -notin $Cases) { continue }
            $timer = [Diagnostics.Stopwatch]::StartNew()
            $cts = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(3))
            try {
                $result = $modelType.GetMethod('AnswerAsync', $flags).Invoke($model, @($items[$key], $cts.Token)).GetAwaiter().GetResult()
                [pscustomobject]@{model=$size; item=$key; seconds=[math]::Round($timer.Elapsed.TotalSeconds, 1); answer=$result} | ConvertTo-Json -Compress
            } finally { $cts.Dispose() }
        }
    } finally { $model.Dispose() }
}
