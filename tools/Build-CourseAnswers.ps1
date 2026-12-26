param([Parameter(Mandatory)][string]$InputFile, [Parameter(Mandatory)][string]$OutputFile)

$ErrorActionPreference = 'Stop'
$source = Get-Content -LiteralPath $InputFile -Raw -Encoding UTF8
# Only reviewed, unambiguous single choices. Ambiguous, truncated and flawed items stay out.
$reviewed = @('001','002','003','004','005','006','007','008','009','010','035','038','041','042','043')
$entries = foreach ($section in [regex]::Matches($source, '(?ms)^## Q(?<id>\d{3})\s*\r?\n(?<body>.*?)(?=^## Q\d{3}|\z)')) {
    $id = $section.Groups['id'].Value
    if ($id -notin $reviewed) { continue }
    $body = $section.Groups['body'].Value
    $question = [regex]::Match($body, '(?ms)^- 题目[：:](?<question>.*?)(?=^- 答案[：:])').Groups['question'].Value.Trim()
    $answer = [regex]::Match($body, '(?m)^- 答案[：:]\s*(?<answer>[A-Z])\s*$').Groups['answer'].Value
    if (!$question -or !$answer -or $question -notmatch "(?m)^\s*-\s+$answer[.、．]") { throw "Invalid entry Q$id" }
    [ordered]@{ id = "Q$id"; question = $question; answer = $answer }
}
if (@($entries).Count -ne $reviewed.Count) { throw 'Some reviewed entries are missing.' }
[IO.File]::WriteAllText($OutputFile, (ConvertTo-Json -InputObject @($entries) -Depth 3), [Text.UTF8Encoding]::new($false))
