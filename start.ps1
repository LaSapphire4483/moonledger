param([switch]$Test, [switch]$StopDb, [switch]$Replay, [switch]$Empty, [string]$LlmFile)
$ErrorActionPreference = 'Stop'
if ($LlmFile) {
    if ($Test -or $StopDb -or $Replay -or $Empty) { throw 'Use -LlmFile alone.' }
    $LlmFile = (Resolve-Path -LiteralPath $LlmFile).Path
}
Set-Location -LiteralPath $PSScriptRoot

# Private per-copy project name and password. Keep .moon-local.json with the local database.
$local = Join-Path $PSScriptRoot '.moon-local.json'
if (-not (Test-Path -LiteralPath $local)) {
    if ($StopDb) { throw 'No local configuration found.' }
    $bytes = New-Object byte[] 32
    $random = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $random.GetBytes($bytes) } finally { $random.Dispose() }
    $cfg = @{
        project = 'moon' + [Guid]::NewGuid().ToString('N')
        password = [BitConverter]::ToString($bytes).Replace('-', '')
    }
    $cfg | ConvertTo-Json | Out-File -FilePath $local -Encoding ascii -NoClobber
}
$cfg = Get-Content -Raw -LiteralPath $local | ConvertFrom-Json
if ($cfg.project -notmatch '^moon[a-f0-9]{32}$' -or $cfg.password -notmatch '^[a-f0-9]{64}$') {
    throw 'Invalid .moon-local.json'
}
$env:MOON_LOCAL_PASSWORD = $cfg.password
if ($StopDb) {
    docker compose -f compose.yaml -p $cfg.project stop db
    if ($LASTEXITCODE -ne 0) { throw 'Could not stop the database.' }
    return
}
$target = if ($Test) { 'Tests' } else { 'Api' }
dotnet restore $target --locked-mode
if ($LASTEXITCODE -ne 0) { throw 'Check .NET SDK 10 and NuGet access.' }
docker compose -f compose.yaml -p $cfg.project up -d --wait db
if ($LASTEXITCODE -ne 0) { throw 'Check Docker Desktop, Linux containers and local port 55487.' }

$env:LEDGER_DB = "Host=127.0.0.1;Port=55487;Database=moonledger;Username=moon;Password=$($cfg.password)"
if ($Test) {
    $env:Logging__LogLevel__Default = 'Warning'
} else {
    Write-Host 'After startup, open http://127.0.0.1:5187/ in a browser.'
}
if ($LlmFile) {
    dotnet run --no-restore --project Api -- --llm-file $LlmFile
} elseif ($Test -or $Empty) {
    dotnet run --no-restore --project $target
} elseif ($Replay) {
    dotnet run --no-restore --project $target -- --replay
} else {
    dotnet run --no-restore --project $target -- --archive
}
if ($LASTEXITCODE -ne 0) { throw 'The application returned an error.' }
