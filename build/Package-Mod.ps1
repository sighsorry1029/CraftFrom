[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AssemblyPath,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$project = Split-Path -Parent $PSScriptRoot
$assets = Join-Path $project 'Thunderstore'
$dll = (Get-Item -LiteralPath $AssemblyPath).FullName
$identity = [Reflection.AssemblyName]::GetAssemblyName($dll)
$manifestPath = Join-Path $assets 'manifest.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($identity.Name -cne 'CraftFrom' -or $identity.Name -cne $manifest.name) {
    throw 'The plugin assembly and store manifest must both identify CraftFrom.'
}
if ($identity.Version.Revision -ne 0) { throw 'The store requires a three-part CraftFrom version.' }
$version = $identity.Version.ToString(3)
if ($manifest.version_number -cne $version) {
    $manifest.version_number = $version
    $tempManifest = "$manifestPath.$([guid]::NewGuid().ToString('N')).tmp"
    try {
        [IO.File]::WriteAllText($tempManifest, (ConvertTo-Json -InputObject $manifest -Depth 32) + [Environment]::NewLine)
        [IO.File]::Replace($tempManifest, $manifestPath, [NullString]::Value)
    }
    finally { if ([IO.File]::Exists($tempManifest)) { [IO.File]::Delete($tempManifest) } }
}

$files = [ordered]@{
    'CraftFrom.dll'         = $dll
    'manifest.json'        = $manifestPath
    'README.md'            = Join-Path $project 'README.md'
    'CHANGELOG.md'         = Join-Path $assets 'CHANGELOG.md'
    'icon.png'             = Join-Path $assets 'icon.png'
    'CraftFrom.English.yml' = Join-Path $project 'translations/English.yml'
}
$png = [IO.File]::ReadAllBytes($files['icon.png'])
# PNG signature, IHDR chunk length/type, width and height (both 256, big endian).
if ($png.Length -lt 33 -or [BitConverter]::ToString($png, 0, 24) -ne
    '89-50-4E-47-0D-0A-1A-0A-00-00-00-0D-49-48-44-52-00-00-01-00-00-00-01-00') {
    throw 'The store icon must be a 256 x 256 PNG.'
}

function Get-StreamDigest([IO.Stream]$Stream) {
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($algorithm.ComputeHash($Stream)) }
    finally { $algorithm.Dispose() }
}

$hashes = @{}
foreach ($name in $files.Keys) {
    $inputFile = Get-Item -LiteralPath $files[$name]
    if (!$inputFile.Length) { throw "Missing package content: $name" }
    $stream = $inputFile.OpenRead()
    try { $hashes[$name] = Get-StreamDigest $stream }
    finally { $stream.Dispose() }
}

function Test-Package([string]$Path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        if ($zip.Entries.Count -ne $files.Count) { return $false }
        foreach ($name in $files.Keys) {
            $entry = $zip.GetEntry($name)
            if ($null -eq $entry) { return $false }
            $stream = $entry.Open()
            try { if ((Get-StreamDigest $stream) -ne $hashes[$name]) { return $false } }
            finally { $stream.Dispose() }
        }
        return $true
    }
    finally { $zip.Dispose() }
}

$output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$final = Join-Path $output ("{0}_v{1}.zip" -f $manifest.name, $manifest.version_number)
if ([IO.File]::Exists($final)) {
    if (!(Test-Package $final)) { throw "The existing ZIP has different contents: $final" }
    Write-Output "Verified existing package $final"
    return
}

# Publish the completed archive to the watched filename in a single rename.
$temp = Join-Path $output ([guid]::NewGuid().ToString('N') + '.tmp')
try {
    $zip = [IO.Compression.ZipFile]::Open($temp, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $files.Keys) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $files[$name], $name)
        }
    }
    finally { $zip.Dispose() }
    if (!(Test-Package $temp)) { throw 'Staged ZIP contents differ from package inputs.' }
    [IO.File]::Move($temp, $final)
    Write-Output "Verified package $final"
}
finally { if ([IO.File]::Exists($temp)) { [IO.File]::Delete($temp) } }
