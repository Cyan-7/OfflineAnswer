param(
    [Parameter(Mandatory)][string]$Dataset,
    [string]$EasyLlm = 'D:\Dev\Projects\easy-llm\dist\AI-Clip',
    [ValidateSet('curated','raw','combined','closed-book','easy-llm')]
    [string[]]$Modes = @('curated','raw','combined','closed-book','easy-llm'),
    [ValidatePattern('^[a-zA-Z0-9_-]+\.csv$')][string]$OutputName = 'results.csv',
    [string]$ModelAssembly,
    [switch]$UnseenChoices
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$runtime = Join-Path $root '.offlineanswer'
$scratch = Join-Path $root '.build/benchmark'
$null = New-Item -ItemType Directory -Force $scratch
if (!$ModelAssembly) { $ModelAssembly = Join-Path $runtime 'OfflineAnswer.dll' }
$assembly = [Reflection.Assembly]::LoadFrom($ModelAssembly)
$flags = [Reflection.BindingFlags]'Public,NonPublic,Instance'
$settings = [Activator]::CreateInstance($assembly.GetType('OfflineAnswer.AppSettings'), $true)
$modelType = $assembly.GetType('OfflineAnswer.LocalModel')
$model = $modelType.GetConstructors($flags)[0].Invoke(@($runtime.PSObject.BaseObject, $settings.PSObject.BaseObject))
$libraryType = $assembly.GetType('OfflineAnswer.DocumentLibrary')

$bank = Get-Content -Raw -Encoding utf8 (Join-Path $runtime 'knowledge/course-answers.json') | ConvertFrom-Json
function CopiedQuestion($id) {
    $item = $bank | Where-Object id -eq $id
    '单选题：' + ($item.question -replace '(?m)^- 选项[：:][ \t]*\r?\n','' -replace '(?m)^[ \t]*- ([A-D]\.)','$1')
}
$q1 = CopiedQuestion Q001
$q3 = CopiedQuestion Q003
$swapped = $q1.Replace('A. O(1)', 'A. O(n)').Replace('C. O(n)', 'C. O(1)')
$hanoi = $assembly.GetType('OfflineAnswer.Program').GetField('HanoiQuestion', [Reflection.BindingFlags]'NonPublic,Static').GetRawConstantValue()
$questions = @(
    @{id='Q001 原题'; text=$q1; expected='C'}
    @{id='Q003 原题'; text=$q3; expected='B'}
    @{id='Q001 换序'; text=$swapped; expected='A'}
    @{id='贪心变形'; text=@(
        '单选题：按时刻排序的讲座可能重叠，每场持续时间不同，同一教室只能同时举办一场，目标是举办尽可能多的讲座。每一步应选什么？'
        'A. 剩余可参加讲座中结束最早的'; 'B. 开始最早的'; 'C. 持续最长的'; 'D. 持续最短的'
    ) -join [char]10; expected='A'}
    @{id='动态规划变形'; text=@(
        '单选题：用一维数组做 0-1 背包，处理每个志愿者只能领一次的物品时应如何遍历容量？'
        'A. 从小到大'; 'B. 从大到小'; 'C. 随机'; 'D. 容量不可遍历'
    ) -join [char]10; expected='B'}
    @{id='递归紧界'; text=@(
        '单选题：朴素递归 Fibonacci 无缓存，T(n)=T(n-1)+T(n-2)+O(1)，设 φ=(1+√5)/2，时间复杂度的渐近紧界是什么？'
        'A. Θ(n²)'; 'B. Θ(2^n)'; 'C. Θ(φ^n)'; 'D. Θ(n log n)'
    ) -join [char]10; expected='C'}
)

if ($UnseenChoices) {
    $hanoi = $null
    $questions = @(
        @{id='区间贪心'; text='求最多能选择多少个互不重叠活动。所有活动开始时刻相同且结束时间各异，执行区间调度贪心算法应首先选哪一个？|A. 持续最久的|B. 结束最早的|C. 结束最晚的|D. 取决于活动编号'; expected='B'}
        @{id='完全背包变形'; text='完全背包每种物品不限件数。外层依次处理每种物品时，一维数组中的容量更新顺序应是什么？|A. 首尾交替|B. 随机|C. 从大到小|D. 从小到大'; expected='D'}
        @{id='复杂度反向提问'; text='有序数组上做迭代二分查找。以下关于复杂度的说法哪一项错误？|A. 最坏时间为 Θ(log n)|B. 辅助空间为 Θ(1)|C. 最好时间为 Θ(log n)|D. 第一次比较就命中是最好情况'; expected='C'}
        @{id='对数循环'; text='求下面 C 程序输出。|int x = 3, c = 0;|while (x < 40) {x *= 2; c++;}|printf("%d", c);|A. 3|B. 4|C. 5|D. 6'; expected='B'}
        @{id='IPv4 分片'; text='IPv4 数据报设置 DF=1，转发时超过下一跳链路的 MTU。路由器如何处理？|A. 自动分片|B. 交给接收方分片|C. 丢弃并可返回 ICMP 差错|D. 直接发送超长帧'; expected='C'}
        @{id='TCP 确认号'; text='接收方已经连续收到 TCP 字节序号 1300 至 1399，接着收到序号 1500 至 1599，而 1400 至 1499 仍缺失。累计确认号是多少？|A. 1400|B. 1399|C. 1500|D. 1600'; expected='A'}
        @{id='CIDR 子网'; text='IPv4 地址 192.168.20.78/27 的网络地址是什么？|A. 192.168.20.0|B. 192.168.20.32|C. 192.168.20.78|D. 192.168.20.64'; expected='D'}
        @{id='DNS 缓存'; text='递归 DNS 解析器缓存记录的 TTL 尚未到期，收到同名同类型查询且缓存记录可用时，通常如何处理？|A. 直接用缓存回答|B. 每次向根服务器重新查|C. 必须返回 NXDOMAIN|D. 忽略先前缓存并重置系统时间'; expected='A'}
    )
    foreach ($item in $questions) { $item.text = '单选题：' + $item.text.Replace('|', [char]10) }
}

function ChoiceLabel([string]$answer) {
    if ($answer -match '^\s*(?:答案\s*[：:]\s*)?([A-D])(?:[.．、:：\s]|$)') { return $Matches[1] }
    return ''
}

$rows = [Collections.Generic.List[object]]::new()
function Add-Result($mode, $item, $answer, $watch, $cpu) {
    $row = [pscustomobject]@{
        mode = $mode; id = $item.id; expected = $item.expected; answer = [string]$answer
        correct = if ($item.expected) { (ChoiceLabel $answer) -ceq $item.expected } else { $null }
        seconds = [math]::Round($watch.Elapsed.TotalSeconds, 3); cpu_seconds = [math]::Round($cpu, 3)
    }
    $rows.Add($row)
    $row | ConvertTo-Json -Compress
}

$originalKnowledge = $modelType.GetField('knowledge', $flags).GetValue($model)
$originalBank = $modelType.GetField('courseAnswers', $flags).GetValue($model)
$emptyModel = $modelType.GetConstructors($flags)[0].Invoke(@($scratch.PSObject.BaseObject, $settings.PSObject.BaseObject))
$emptyKnowledge = $modelType.GetField('knowledge', $flags).GetValue($emptyModel)
$emptyBank = $modelType.GetField('courseAnswers', $flags).GetValue($emptyModel)
$emptyModel.Dispose()
$rawDirectory = Join-Path $scratch 'raw'
$null = New-Item -ItemType Directory -Force $rawDirectory
Copy-Item -LiteralPath $Dataset -Destination $rawDirectory -Force
$raw = $libraryType.GetConstructors($flags)[0].Invoke(@($rawDirectory.PSObject.BaseObject, $runtime.PSObject.BaseObject))
$empty = $libraryType.GetConstructors($flags)[0].Invoke(@($scratch.PSObject.BaseObject, $runtime.PSObject.BaseObject))
$null = $libraryType.GetMethod('RefreshAsync', $flags).Invoke($raw, @([Threading.CancellationToken]::None)).GetAwaiter().GetResult()
$cancel = [Threading.CancellationTokenSource]::new([timespan]::FromMinutes(15))
try {
    $null = $modelType.GetMethod('WaitUntilReadyAsync', $flags).Invoke($model, @($cancel.Token)).GetAwaiter().GetResult()
    $server = $modelType.GetField('server', $flags).GetValue($model)
    $answerMethod = $modelType.GetMethod('AnswerAsync', $flags)
    foreach ($mode in ($Modes | Where-Object { $_ -ne 'easy-llm' })) {
        $settings.RetrievalEnabled = $mode -ne 'closed-book'
        $modelType.GetField('knowledge', $flags).SetValue($model, $(if ($mode -eq 'raw') { $emptyKnowledge } else { $originalKnowledge }))
        $modelType.GetField('courseAnswers', $flags).SetValue($model, $(if ($mode -eq 'combined') { $originalBank } else { $emptyBank }))
        $modelType.GetField('library', $flags).SetValue($model, $(if ($mode -eq 'raw') { $raw } else { $empty }))
        $items = if ($hanoi -and ($mode -eq 'combined' -or $mode -eq 'closed-book')) {
            $questions + @{id='汉诺塔'; text=$hanoi; expected=''}
        } else { $questions }
        foreach ($item in $items) {
            $server.Refresh()
            $cpu = $server.TotalProcessorTime
            $watch = [Diagnostics.Stopwatch]::StartNew()
            $answer = $answerMethod.Invoke($model, @($item.text.PSObject.BaseObject, $cancel.Token)).GetAwaiter().GetResult()
            $watch.Stop()
            $server.Refresh()
            Add-Result $mode $item $answer $watch ($server.TotalProcessorTime - $cpu).TotalSeconds
        }
    }
}
finally {
    $model.Dispose()
    $cancel.Dispose()
    $rows | Export-Csv -Encoding utf8 -NoTypeInformation (Join-Path $scratch $OutputName)
}

if ('easy-llm' -notin $Modes) { return }

$cfg = Get-Content -LiteralPath (Join-Path $EasyLlm 'config.json') -Raw -Encoding utf8 | ConvertFrom-Json
$baseline = [Reflection.Assembly]::LoadFrom((Join-Path $EasyLlm 'AI-Clip.exe'))
$retriever = [Activator]::CreateInstance($baseline.GetType('AIClip.LocalDocRetriever'), $true)
$retriever.Reload($EasyLlm, $cfg.rag_dir)
$socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$socket.Start()
$port = $socket.LocalEndpoint.Port
$socket.Stop()
$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $EasyLlm 'llama-server.exe'))
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.WorkingDirectory = $EasyLlm
$threads = if ($cfg.threads) { $cfg.threads } else { [math]::Max(2,[int][math]::Floor([Environment]::ProcessorCount / 2)) }
$modelPath = Join-Path $EasyLlm $cfg.active_model
foreach ($arg in @('-m', $modelPath, '--host', '127.0.0.1', '--port', $port, '-c', $cfg.ctx_size,
    '-t', $threads, '-np', 1, '--no-webui', '--offline', '--log-colors', 'off', '--reasoning', 'off',
    '--reasoning-budget', 0)) { $start.ArgumentList.Add([string]$arg) }
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$server = [Diagnostics.Process]::Start($start)
$stdout = $server.StandardOutput.ReadToEndAsync()
$stderr = $server.StandardError.ReadToEndAsync()
$address = "http://127.0.0.1:$port"
try {
    $deadline = (Get-Date).AddSeconds(90)
    while ($true) {
        if ($server.HasExited) { throw $stderr.GetAwaiter().GetResult() }
        if ((Get-Date) -gt $deadline) { throw 'easy-llm server did not become ready' }
        try { $null = Invoke-RestMethod "$address/health" -NoProxy -TimeoutSec 2; break }
        catch { Start-Sleep -Milliseconds 250 }
    }
    $items = if ($hanoi) { $questions + @{id='汉诺塔'; text=$hanoi; expected=''} } else { $questions }
    foreach ($item in $items) {
        $server.Refresh()
        $cpu = $server.TotalProcessorTime
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $userText = $item.text
        if ($cfg.rag_enabled) {
            $context = $retriever.BuildContext($item.text, $cfg.rag_top_k, $cfg.rag_max_chars)
            if ($context) {
                $userText += [char]10 + [string][char]10 + '【以下为本地教材参考资料，仅供核对术语、公式与定义，严格按上述题干要求作答】' + [char]10 + $context
            }
        }
        $body = @{
            messages = @(@{role='system';content=$cfg.system_prompt}, @{role='user';content=$userText})
            temperature=$cfg.temperature; max_tokens=$cfg.max_tokens; repeat_penalty=1.08; stream=$false
        } | ConvertTo-Json -Compress -Depth 4
        $result = Invoke-RestMethod "$address/v1/chat/completions" -Method Post -NoProxy -TimeoutSec 120 -ContentType 'application/json; charset=utf-8' -Body ([Text.Encoding]::UTF8.GetBytes($body))
        $answer = $result.choices[0].message.content -replace '(?s)<think>.*?</think>\s*','' -replace '(?m)^\s*\x60{3}[^\r\n]*\r?\n?',''
        $watch.Stop()
        $server.Refresh()
        Add-Result 'easy-llm' $item ($answer.Trim()) $watch ($server.TotalProcessorTime - $cpu).TotalSeconds
    }
}
finally {
    if (!$server.HasExited) { $server.Kill(); $server.WaitForExit() }
    $server.Dispose()
    $rows | Export-Csv -Encoding utf8 -NoTypeInformation (Join-Path $scratch $OutputName)
}
