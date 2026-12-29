#requires -Version 7.0
param([Parameter(Mandatory)][string]$TargetLog)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$runtime = Join-Path $root '.offlineanswer'
$manifest = Get-Content -LiteralPath (Join-Path $runtime 'build-manifest.json') -Raw | ConvertFrom-Json
$dll = Join-Path $runtime 'OfflineAnswer.dll'
if ((Get-FileHash -LiteralPath $dll).Hash -ne $manifest.entry_dll_sha256 -or
    (Get-FileHash -LiteralPath (Join-Path $root 'OfflineAnswer.exe')).Hash -ne $manifest.launcher_sha256) {
    throw 'Local publication hash mismatch'
}
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($dll))
$build = $assembly.ManifestModule.ModuleVersionId.ToString('N')
$log = Get-Content -LiteralPath $TargetLog | ConvertFrom-Json
$sessions = @($log | Where-Object {
    $_.kind -eq 'plan' -and $_.data.cpu_name -like '*i7-10700 *' -and
    $_.data.devices.device_id -contains 7347
} | Select-Object -ExpandProperty session -Unique)
$ids = @($log | Where-Object { $_.kind -eq 'session_start' -and $_.session -in $sessions } |
    ForEach-Object { $_.data.host } | Where-Object { $_ } | Sort-Object -Unique)
if ($ids.Count -ne 1) { throw 'Expected one supported i7-10700 / P400 test machine in the supplied log.' }
$fingerprint = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($ids[0]))).Substring(0,32)
$field = New-Item -ItemType Directory -Path (Join-Path $root 'OfflineAnswer-FieldTest') -Force
$enable = Join-Path $field.FullName 'enable.txt'
$strategy = Join-Path $field.FullName 'strategy.json'
if (Test-Path -LiteralPath $strategy) {
    Copy-Item -LiteralPath $strategy -Destination (Join-Path $field.FullName ("previous-" + [guid]::NewGuid().ToString('N') + '.json'))
}
Set-Content -LiteralPath $enable -Value $build -Encoding ascii
$active = [ordered]@{ParsePaper=$true;DynamicBudget=$true;SpecialtyPrompts=$true;QualityCheck=$true;
    ShadowLookup=$true;DevicePreference=$true;TargetHostHash=$fingerprint;FixedBudget=$null}
$active | ConvertTo-Json | Set-Content -LiteralPath $strategy -Encoding utf8NoBOM
Copy-Item -LiteralPath $strategy -Destination (Join-Path $field.FullName 'optimized.json') -Force
@{ParsePaper=$false;DynamicBudget=$false;SpecialtyPrompts=$false;QualityCheck=$false;
    ShadowLookup=$false;DevicePreference=$false;FixedBudget=$null} |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $field.FullName 'baseline.json') -Encoding utf8NoBOM
function Write-TestCommand([string]$Name,[string]$Body) {
    $cmd = "@echo off" + [Environment]::NewLine + "setlocal" + [Environment]::NewLine +
        $Body.ReplaceLineEndings([Environment]::NewLine) + [Environment]::NewLine
    Set-Content -LiteralPath (Join-Path $field.FullName $Name) -Value $cmd -Encoding ascii
}
Write-TestCommand '回放实测.cmd' @'
if "%~1"=="" (
  echo Drag answers.jsonl onto this file after exiting OfflineAnswer.
  pause
  exit /b 2
)
start "" /wait "%~dp0..\OfflineAnswer.exe" --field-replay "%~f1" both dynamic,field-base 200
echo Exit code %errorlevel%. Check results. Code 4 means OfflineAnswer is still open.
pause
'@
Write-TestCommand '快速测速.cmd' @'
start "" /wait "%~dp0..\OfflineAnswer.exe" --field-benchmark quick both
echo Exit code %errorlevel%. Check results. Code 4 means OfflineAnswer is still open.
pause
'@
Write-TestCommand '完整测速.cmd' @'
start "" /wait "%~dp0..\OfflineAnswer.exe" --field-benchmark full both
echo Exit code %errorlevel%. Check results. Code 4 means OfflineAnswer is still open.
pause
'@
Write-TestCommand '恢复基准策略.cmd' 'copy /Y "%~dp0baseline.json" "%~dp0strategy.json"'
Write-TestCommand '启用优化策略.cmd' 'copy /Y "%~dp0optimized.json" "%~dp0strategy.json"'
@'
个人实测版 · 不公开分发

先复制一份现有 v1.5.1 离线程序，退出旧程序。将压缩包完整解压到副本根目录，合并同名目录并覆盖程序文件。保留原有模型、引擎、配置和个人题库。直接运行根目录 OfflineAnswer.exe。开发目录已启用时无需覆盖。

建议先用 4B、自动硬件、开启资料检索。原测试机按本地设备指纹匹配，4B 优先 CPU，2B 优先 Quadro P400，低显存及故障保护优先。手动设备选择优先。无需先跑测速。切换模型后用同一题重答可作对照。

判断题建议连同题型及符号说明一起选。多题尽量保留题号。含共用材料、公式或图形时保留完整条件。未附判断题说明的普通陈述句不强制当判断题。题库候选只记录比对，已有明确标记的文字教师答案仍按原规则直返。

保存本目录下的日期文件夹（answers.jsonl 及框选 PNG）和程序根目录的 OfflineAnswer.log。题答、截图、参考资料是本地明文，不进常规遥测。仅测试本人有权记录的内容。移走 enable.txt 后下一次答题停止采集，历史文件请手动保管或清理。在线模型仍会按原设置向所选服务发送请求。换构建后原开关失效。

有异常可退出程序，双击“恢复基准策略.cmd”再启动。需要恢复优化时用“启用优化策略.cmd”。这两个操作只切换策略，不还原旧版程序和已有题库修复。strategy.json 可以分别开关解析、提示词、预算、复核、影子匹配和选卡。FixedBudget 为 null 时自动调节，0 到 1024 为文字预算上限，截图保持不额外思考。

以下是可选测试，正常答题不需要运行。先退出主程序，保留 enable.txt。
• 将一天的 answers.jsonl 拖到“回放实测.cmd”，默认对去重后的前 200 题做两模型、新策略与旧预算对照。耗时可能很长，建议回开发机执行。图片必须与原日志放在一起。按当前机器的个人题库重新检索。图像按原图回放，文字用原文。
• 可在 answers.jsonl 同目录添加 labels.jsonl，每行一条，格式为 {"question_id":"日志中的编号","expected":"B"}。只按标准答案逐字比对。无标准答案不计入分母，主观题请人工评分。题库与模型一致不能证明正确。
• 快速测速比较自动设备和 CPU 8 线程。完整测速另测线程、上下文、批处理线程、受限的 4 层独显卸载，耗时更长。两者均不改配置，不自动套用成绩。结果在 results 子目录，summary.jsonl 为汇总，samples.jsonl 为逐题明细。完整测速有不支持的硬件时查看错误条目。
• 测试期间在本目录新建名为 STOP 的空文件会在当前题结束后停止，下一次运行前移走。返回码 0 成功，1 失败，2 参数有误，3 缺少匹配开关，4 主程序仍在运行，5 已停止，6 部分题目失败。
• 命令行可用 OfflineAnswer.exe --field-replay "日志绝对路径" both dynamic,field-base,0,64,128,closed 20。模型可选 2B、4B 或 both。field-base 使用上午的 4B 384 和 2B 512 固定预算作为对照，baseline 使用原自适应策略，closed 关闭资料，数值为指定预算。末尾数字为题目数上限。
'@ | Set-Content -LiteralPath (Join-Path $field.FullName '实测说明.txt') -Encoding utf8BOM

# Explicit allow-list: no logs, documents, telemetry config, personal models, or earlier test results.
$out = New-Item -ItemType Directory -Path (Join-Path $root 'dist') -Force
$target = Join-Path $out.FullName ("OfflineAnswer-FieldTest-" + $build.Substring(0,12) + "-win-x64.zip")
$archive = [IO.Compression.ZipFile]::Open($target, [IO.Compression.ZipArchiveMode]::Create)
try {
    $files = @('OfflineAnswer.exe')
    $files += Get-ChildItem -LiteralPath $runtime -File | Where-Object {
        $_.Extension -eq '.dll' -or $_.Name -in 'OfflineAnswer.exe','OfflineAnswer.deps.json','OfflineAnswer.runtimeconfig.json',
            'createdump.exe','AppLogo.ico','AppLogo.png','Markdig-LICENSE.txt','build-manifest.json'
    } | ForEach-Object { '.offlineanswer/' + $_.Name }
    foreach ($sub in 'knowledge','licenses','ocr') {
        $files += Get-ChildItem -LiteralPath (Join-Path $runtime $sub) -File |
            Where-Object { $_.Extension -in '.txt','.onnx','.md','.json','' -and
                ($sub -ne 'knowledge' -or $_.Name -in 'algorithms.json','course-answers.json','network-textbook.json') } |
            ForEach-Object { ".offlineanswer/$sub/" + $_.Name }
    }
    $files += 'enable.txt','strategy.json','optimized.json','baseline.json','回放实测.cmd','快速测速.cmd',
        '完整测速.cmd','恢复基准策略.cmd','启用优化策略.cmd','实测说明.txt' | ForEach-Object { "OfflineAnswer-FieldTest/$_" }
    foreach ($rel in $files) {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive,(Join-Path $root $rel),$rel,[IO.Compression.CompressionLevel]::Fastest)
    }
} finally { $archive.Dispose() }
Write-Host "Test kit: $target"
