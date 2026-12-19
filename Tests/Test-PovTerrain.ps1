param(
    [Parameter(Mandatory)][string]$Plugins,
    [ValidateSet('Building','PoV','Groundwork','Wide')][string]$Case = 'Groundwork',
    [switch]$BypassNodes,
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
    [string]$GroundworkDll
)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$gt = Join-Path $project 'GameTest'
. (Join-Path $gt 'tools/Scenario.ps1')
$dependencies = @()
if ($Case -ne 'Building') { $dependencies += 'Jotunn.dll', 'PathOfValheiman.dll' }
$dlls = @("$project/bin/$Configuration/net48/CraftFrom.dll", "$PSScriptRoot/bin/$Configuration/net48/CraftFrom.Tests.dll")
if ($Case -in 'Groundwork','Wide') {
    if ($GroundworkDll) { $dlls += (Get-Item -LiteralPath $GroundworkDll).FullName }
    else { $dependencies += 'Groundwork.dll' }
}
foreach ($name in $dependencies) {
    $files = @(Get-ChildItem -LiteralPath $Plugins -File -Recurse -Filter $name)
    if ($files.Count -ne 1) { throw "Expected exactly one $name in $Plugins" }
    $dlls += $files[0].FullName
}

$session = Enter-ValheimScenario -GameTest $gt -Name PovTerrain -Mode Server -Native
$process = $null
try {
    $path = $session.Server
    $save = Join-Path $session.SaveRoot 'Server'
    $log = Join-Path $session.LogRoot 'Server'
    if (Get-ChildItem -LiteralPath "$path/BepInEx/plugins" -Force) { throw 'Unexpected server plugins' }
    Copy-Item -LiteralPath $dlls -Destination "$path/BepInEx/plugins"
    Get-FileHash -LiteralPath $dlls | Format-List Hash, Path | Out-File "$log/inputs.txt"
    Set-Content "$path/BepInEx/config/sighsorry.CraftFrom.cfg" -Encoding ascii -Value @(
        '[99 - compatibility]', ('RequirePoVChestNodes = ' + (!$BypassNodes).ToString().ToLowerInvariant()))
    $arguments = @('-batchmode','-nographics','-nosound','-public','0','-port',$session.Port,
        '-name','CFCTerrain','-world','Terrain','-password',[guid]::NewGuid().ToString('N'),
        '-savedir',('"' + $save + '"'),'-logFile',('"' + $log + '\unity.log"'),'-cfc-building-only')
    $success = 'CFC_BUILDING_SUITE_PASS'
    if ($Case -ne 'Building') {
        $arguments += '-cfc-pov-terrain'
        $success = 'CFC_TERRAIN_PASS'
    }
    if ($Case -in 'Groundwork','Wide') {
        $arguments += '-cfc-groundwork'
        $range = 2
        if ($Case -eq 'Wide') {
            $range = 4
            $arguments += '-cfc-wide'
            # Keep the 4 m payment case independent of the character's tool progression.
            Set-Content "$path/BepInEx/config/sighsorry.Groundwork.cfg" -Encoding ascii -Value @(
                '[99 - Compatibility]', 'RequirePoVToolArea = false')
        }
        [void][IO.Directory]::CreateDirectory("$path/BepInEx/config/Groundwork")
        Set-Content "$path/BepInEx/config/Groundwork/Groundwork.yml" -Encoding ascii -Value @(
            'Hoe:', '  raise_v2:', '    cost:', '      Stone: 2', '    range:', '      enabled: true',
            '      min: 1', '      max: 5', "      default: $range", '      materialCostFactor: 1')
    }
    $process = Start-Process -FilePath "$path/valheim_server.exe" -WorkingDirectory $path -ArgumentList $arguments -WindowStyle Hidden -PassThru
    $until = [DateTime]::UtcNow.AddMinutes(3)
    $output = "$path/BepInEx/LogOutput.log"
    do {
        Start-Sleep -Milliseconds 500
        if (Test-Path -LiteralPath $output) {
            $lines = Get-Content -LiteralPath $output
            if ($lines -match 'CFC_(TERRAIN|REGRESSION|BUILDING)_FAIL' -or $lines -match $success) {
                $lines | Select-String 'CFC_TERRAIN|Building interrupted|CFC_BUILDING_(SUITE_PASS|FAIL)'
                if ($lines -match $success) { return }
                break
            }
        }
    } while (!$process.HasExited -and [DateTime]::UtcNow -lt $until)
    throw "Missing $success in $log"
} finally {
    try {
        if ($process) {
            if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
            $process.Dispose()
        }
        if (Test-Path -LiteralPath "$path/BepInEx/LogOutput.log") {
            Copy-Item -LiteralPath "$path/BepInEx/LogOutput.log" -Destination "$log/terrain.log"
        }
    } finally { Exit-ValheimScenario -Session $session }
}
