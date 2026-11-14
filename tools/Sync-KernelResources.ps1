[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$KernelPackageDirectory,
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$CoreVersion
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$source = (Resolve-Path -LiteralPath $KernelPackageDirectory).Path
$target = Join-Path $repo 'OpenSteamKitten/Resources/dlls'
$validator = Join-Path $source 'maintenance/metadata_check.exe'
$metadata = Join-Path $source 'opensteamtool'
foreach ($name in @('OpenSteamTool.dll', 'dwmapi.dll', 'xinput1_4.dll', 'maintenance/Update-Signatures.ps1', 'maintenance/metadata_check.exe', 'opensteamtool/metadata-snapshot.json')) {
    if (!(Test-Path -LiteralPath (Join-Path $source $name) -PathType Leaf)) { throw "Incomplete kernel package: $name" }
}
& $validator $metadata
if ($LASTEXITCODE -ne 0) { throw 'Kernel metadata validation failed.' }
$snapshot = Get-Content -LiteralPath (Join-Path $metadata 'metadata-snapshot.json') -Raw | ConvertFrom-Json
foreach ($entry in $snapshot.files) {
    if ($entry.path -cnotmatch '^(pattern/(steamui|steamclient)|ipc/steamclient)/[0-9a-f]{64}\.toml$') { throw 'Invalid metadata path.' }
    if ((Get-FileHash -LiteralPath (Join-Path $metadata $entry.path) -Algorithm SHA256).Hash -ine $entry.sha256) {
        throw "Metadata checksum mismatch: $($entry.path)"
    }
}
foreach ($name in @('OpenSteamTool.dll', 'dwmapi.dll', 'xinput1_4.dll')) {
    Copy-Item -LiteralPath (Join-Path $source $name) -Destination (Join-Path $target $name) -Force
}
foreach ($dir in @('opensteamtool', 'maintenance')) {
    $dirSource = Join-Path $source $dir
    foreach ($file in Get-ChildItem -LiteralPath $dirSource -File -Recurse) {
        $relative = $file.FullName.Substring($dirSource.Length + 1)
        $dest = Join-Path $target "$dir/$relative"
        New-Item -ItemType Directory -Path (Split-Path $dest) -Force | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $dest -Force
    }
}
[IO.File]::WriteAllText((Join-Path $target 'VERSION.txt'), $CoreVersion, [Text.UTF8Encoding]::new($false))
Write-Host "Synchronized kernel $CoreVersion, signatures and maintenance tools into the Yutu client."
