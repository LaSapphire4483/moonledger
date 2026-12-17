[CmdletBinding(DefaultParameterSetName='Set')]
param(
    [Parameter(Mandatory=$true)][ValidatePattern('^[a-z0-9][a-z0-9_-]{0,63}$')][string]$Game,
    [Parameter(Mandatory=$true,ParameterSetName='Set')][ValidateNotNullOrEmpty()][string]$Company,
    [Parameter(Mandatory=$true,ParameterSetName='Clear')][switch]$Clear
)
$ErrorActionPreference = 'Stop'
$base = 'http://127.0.0.1:5187/api'
$record = Invoke-RestMethod "$base/games" | ForEach-Object { $_ } | Where-Object { $_.code -ceq $Game }
if (-not $record) { throw 'Unknown game ID. Check /api/games.' }
$value = $Company
if ($Clear) { $value = $null }
elseif ([string]::IsNullOrWhiteSpace($Company)) { throw 'Use -Clear to remove an assignment.' }
$data = @{ company = $value; expectedVersion = $record.company_version } | ConvertTo-Json
Invoke-RestMethod "$base/games/$Game/company" -Method Put -ContentType 'application/json; charset=utf-8' -Body ([Text.Encoding]::UTF8.GetBytes($data))
