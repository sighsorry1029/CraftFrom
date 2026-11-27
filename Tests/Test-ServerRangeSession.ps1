param(
    [string]$Game = 'C:/Program Files (x86)/Steam/steamapps/common/Valheim',
    [string]$Dedicated = 'D:/SteamLibrary/steamapps/common/Valheim dedicated server',
    [string]$AdminPlatformId,
    [switch]$CookingCredit,
    [ValidateRange(1024,65534)][int]$Port = 26982
)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$root = Join-Path ([IO.Path]::GetTempPath()) ('cfc-sync-' + [guid]::NewGuid().ToString('N'))
$password = [guid]::NewGuid().ToString('N')
$started = @()
$oldAppId = $env:SteamAppId

function Stage($role, $install, $exe, $range, $rows) {
    $path = Join-Path $root $role
    New-Item -ItemType Directory -Path $path, "$path/BepInEx/core", "$path/BepInEx/plugins",
        "$path/BepInEx/config", "$path/savedata" | Out-Null
    foreach ($dir in @("${exe}_Data",'MonoBleedingEdge')) {
        New-Item -ItemType Junction -Path "$path/$dir" -Target "$install/$dir" | Out-Null
    }
    Get-ChildItem -LiteralPath $install -File | Where-Object { $_.Extension -eq '.dll' -or
        $_.Name -in @("$exe.exe", 'UnityCrashHandler64.exe', 'steam_appid.txt') } |
        ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $path }
    Copy-Item -LiteralPath "$Game/winhttp.dll", "$Game/doorstop_config.ini" -Destination $path -Force
    Get-ChildItem -LiteralPath "$Game/BepInEx/core" -File |
        ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination "$path/BepInEx/core" }
    Copy-Item -LiteralPath "$project/bin/Debug/net48/CraftFrom.dll", "$PSScriptRoot/bin/Debug/net48/CraftFrom.Tests.dll" -Destination "$path/BepInEx/plugins"
    Set-Content -LiteralPath "$path/BepInEx/config/sighsorry.CraftFrom.cfg" -Encoding ascii -Value @(
        '[1 - General]', "SearchRange = $range", '', '[2 - Client]', "Rows = $rows",
        '', '[99 - compatibility]', ('RequirePoVChestNodes = ' + ($role -eq 'server').ToString().ToLowerInvariant()))
}

function Start-Probe($role, $exe, $extraArgs) {
    $path = Join-Path $root $role
    $arguments = @('-batchmode','-cfc-range-session','-savedir', ('"' + "$path/savedata" + '"'),
        '-logFile', ('"' + "$path/unity.log" + '"'), '-password', $password) + $extraArgs
    if ($CookingCredit) { $arguments += '-cfc-cooking-credit' }
    Start-Process -FilePath "$path/$exe.exe" -WorkingDirectory $path -ArgumentList $arguments -WindowStyle Hidden -PassThru
}

function Wait-ForLine($process, $log, $match) {
    $until = [DateTime]::UtcNow.AddMinutes(3)
    do {
        if (Test-Path -LiteralPath $log) {
            $lines = Get-Content -LiteralPath $log -Tail 100
            if ($lines -match 'CFC_SYNC_FAIL') { throw ($lines -match 'CFC_SYNC_FAIL') }
            if ($lines -match $match) { return }
        }
        if ($process.HasExited) { break }
        Start-Sleep -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $until)
    throw "Missing $match in $log"
}

try {
    New-Item -ItemType Directory -Path $root | Out-Null
    Set-Content -LiteralPath "$root/port" -Value $Port -Encoding ascii
    Stage server $Dedicated valheim_server 0 2
    Stage client $Game valheim 83 3
    if ($AdminPlatformId) {
        Set-Content -LiteralPath "$root/server/savedata/adminlist.txt" -Value $AdminPlatformId -Encoding ascii
        Set-Content -LiteralPath "$root/admin-test" -Value 'Test client is an admin on this disposable server'
    }
    $env:SteamAppId = '892970'
    $server = Start-Probe server valheim_server @('-nographics','-name','CFCRangeProbe','-port',$Port,'-world','rangeprobe','-public','0')
    $started += $server
    Wait-ForLine $server "$root/server/unity.log" 'Opened Steam server'
    $client = Start-Probe client valheim @('-screen-fullscreen','0','-screen-width','640','-screen-height','480')
    $started += $client
    Wait-ForLine $client "$root/client/BepInEx/LogOutput.log" 'CFC_SYNC_SESSION_PASS'
    if ($CookingCredit) {
        Wait-ForLine $server "$root/server/BepInEx/LogOutput.log" 'CFC_COOKING_CREDIT_PASS'
        foreach ($role in 'server','client') {
            $credit = Select-String -LiteralPath "$root/$role/BepInEx/LogOutput.log" -Pattern 'CFC_COOKING_CREDIT_PASS'
            if (!$credit) { throw "Missing cooking credit result on $role" }
            $credit.Line
        }
    }
    Get-Content -LiteralPath "$root/client/BepInEx/LogOutput.log" | Select-String 'CFC_SYNC_'
}
finally {
    $env:SteamAppId = $oldAppId
    foreach ($process in $started) {
        if (!$process.HasExited -and $process.Path.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
            Stop-Process -InputObject $process
        }
    }
    Write-Output "Session logs: $root"
}
