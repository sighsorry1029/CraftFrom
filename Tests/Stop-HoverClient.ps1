param([Parameter(Mandatory = $true)][string]$Root)
$ErrorActionPreference = 'Stop'
$resolved = [IO.Path]::GetFullPath($Root).TrimEnd('\')
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
if ((Split-Path -Parent $resolved) -ne $temp -or -not ([IO.Path]::GetFileName($resolved).StartsWith('cfc-hover-client-', [StringComparison]::Ordinal)) -or
    -not (Test-Path -LiteralPath (Join-Path $resolved 'cfc-hover.enabled'))) { throw 'Not a named disposable hover-client fixture.' }
$record = Get-Content -LiteralPath (Join-Path $resolved 'process.json') -Raw | ConvertFrom-Json
$expected = Join-Path $resolved 'valheim.exe'
if ($record.Executable -ne $expected) { throw 'Unexpected recorded executable.' }
$process = Get-Process -Id $record.ProcessId -ErrorAction SilentlyContinue
if ($process) {
    if ($process.Path -ne $expected -or $process.StartTime.ToUniversalTime() -ne ([DateTime]$record.StartedUtc).ToUniversalTime()) { throw 'PID is not the recorded disposable client.' }
    Stop-Process -Id $process.Id -Force
    $process.WaitForExit(15000) | Out-Null
}
Move-Item -LiteralPath (Join-Path $resolved 'process.json') -Destination (Join-Path $resolved 'process-stopped.json')
Write-Output "Stopped isolated client $($record.ProcessId); retained logs/screenshots at $resolved"
