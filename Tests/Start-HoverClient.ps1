param(
    [string]$ClientInstall = 'C:/Program Files (x86)/Steam/steamapps/common/Valheim',
    [string]$LoaderInstall = $ClientInstall,
    [string]$FineDiningDll,
    [string]$ValheimCuisineDll,
    [int]$Width = 1280,
    [int]$Height = 720
)
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$variant = if ($FineDiningDll) { 'finedining' } else { 'standalone' }
if ($ValheimCuisineDll) { $variant += '-cuisine' }
$root = Join-Path ([IO.Path]::GetTempPath()) ('cfc-hover-client-' + $variant + '-' + [guid]::NewGuid().ToString('N'))
$inputs = @(
    (Join-Path $project 'bin/Debug/net48/CraftFrom.dll'),
    (Join-Path $PSScriptRoot 'bin/Debug/net48/CraftFrom.Tests.dll')
)
if ($FineDiningDll) { $inputs += $FineDiningDll }
if ($ValheimCuisineDll) { $inputs += $ValheimCuisineDll }
foreach ($file in $inputs) { if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing assembly: $file" } }
if ($Width -lt 640 -or $Width -gt 3840 -or $Height -lt 480 -or $Height -gt 2160) { throw 'Invalid screenshot dimensions.' }
New-Item -ItemType Directory -Path $root, (Join-Path $root 'BepInEx/plugins'), (Join-Path $root 'BepInEx/core'),
    (Join-Path $root 'BepInEx/config'), (Join-Path $root 'savedata') | Out-Null
# These asset junctions are read-only inputs. No cleanup operation recursively
# deletes this sandbox or traverses either junction into the original install.
foreach ($name in @('valheim_Data', 'MonoBleedingEdge')) {
    New-Item -ItemType Junction -Path (Join-Path $root $name) -Target (Join-Path $ClientInstall $name) | Out-Null
}
# Exercise a translation pack installed through a profile link. Its writable target
# is inside this disposable client, separate from the shared game assets above.
$pack = New-Item -ItemType Directory -Path (Join-Path $root 'translation-pack')
New-Item -ItemType Junction -Path (Join-Path $root 'BepInEx/plugins/A-Translations') -Target $pack.FullName | Out-Null
Get-ChildItem -LiteralPath $ClientInstall -File | Where-Object { $_.Extension -eq '.dll' -or $_.Name -in @('valheim.exe', 'UnityCrashHandler64.exe', 'steam_appid.txt') } |
    ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $root }
Copy-Item -LiteralPath (Join-Path $LoaderInstall 'winhttp.dll'), (Join-Path $LoaderInstall 'doorstop_config.ini') -Destination $root -Force
Get-ChildItem -LiteralPath (Join-Path $LoaderInstall 'BepInEx/core') -File |
    ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $root 'BepInEx/core') }
$hashes = foreach ($file in $inputs) {
    $target = Join-Path $root ('BepInEx/plugins/' + [IO.Path]::GetFileName($file))
    Copy-Item -LiteralPath $file -Destination $target
    $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $hash) { throw 'Staged assembly hash mismatch.' }
    [pscustomobject]@{ Name = [IO.Path]::GetFileName($file); Source = [IO.Path]::GetFullPath($file); SHA256 = $hash }
}
$hashes | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'plugin-hashes.json') -Encoding UTF8
Set-Content -LiteralPath (Join-Path $root 'cfc-hover.enabled') -Value 'Disposable hover UI fixture only' -Encoding ascii
$exe = Join-Path $root 'valheim.exe'
$arguments = @('-batchmode', '-cfc-hover-client', '-savedir', ('"' + (Join-Path $root 'savedata') + '"'),
    '-logFile', ('"' + (Join-Path $root 'unity.log') + '"'), '-screen-fullscreen', '0', '-screen-width', $Width, '-screen-height', $Height)
$process = Start-Process -FilePath $exe -WorkingDirectory $root -ArgumentList $arguments -WindowStyle Hidden -PassThru
$record = [pscustomobject]@{ ProcessId = $process.Id; Executable = $exe; StartedUtc = $process.StartTime.ToUniversalTime().ToString('o');
    Root = $root; Log = (Join-Path $root 'BepInEx/LogOutput.log'); UnityLog = (Join-Path $root 'unity.log'); Screenshots = (Join-Path $root 'screenshots') }
$record | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'process.json') -Encoding UTF8
$record | ConvertTo-Json
