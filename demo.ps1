$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$base = 'http://127.0.0.1:5187/api'
$batch = Get-Content -Raw -Encoding UTF8 .\samples\batch.json | ConvertFrom-Json
foreach ($m in '01','02','03') {
    $batch.batchKey = "demo-$m"
    $batch.month = "2025-$m"
    $batch.issue = $batch.issue -replace '[0-9]{2}', $m
    $batch.csv = Get-Content -Raw -Encoding UTF8 ".\samples\$m.csv"
    $body = [Text.Encoding]::UTF8.GetBytes(($batch | ConvertTo-Json -Depth 5))
    $reply = Invoke-RestMethod "$base/import" -Method Post -ContentType 'application/json; charset=utf-8' -Body $body
    $reply
}
$id = $reply.scopeId
$rank = Invoke-RestMethod "$base/ranking?scopeId=$id&month=2025-02"
$rank.rows | Format-Table rank,game,state,amount,previous_amount,mom_pct
$trend = "$base/trend?scopeId=$id&game=paper&from=2025-01&to=2025-03&asOf=$($rank.asOf)"
(Invoke-RestMethod $trend).rows | Format-Table month,amount,previous_amount,mom_pct
$file = "moon-report-$([Guid]::NewGuid().ToString('N')).csv"
Invoke-WebRequest -UseBasicParsing "$trend&format=csv" -OutFile $file
Write-Host "Exported $file"
