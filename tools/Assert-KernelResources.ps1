param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference = 'Stop'
$validator = Join-Path $Directory 'maintenance/metadata_check.exe'
$metadata = Join-Path $Directory 'opensteamtool'
& $validator $metadata
if ($LASTEXITCODE -ne 0) { throw 'Bundled metadata is missing or invalid. Run tools/Sync-KernelResources.ps1 first.' }
$snapshot = Get-Content -LiteralPath (Join-Path $metadata 'metadata-snapshot.json') -Raw | ConvertFrom-Json
if (!$snapshot.files.Count) { throw 'Empty metadata snapshot.' }
foreach ($entry in $snapshot.files) {
    if ($entry.path -cnotmatch '^(pattern/(steamui|steamclient)|ipc/steamclient)/[0-9a-f]{64}\.toml$') { throw 'Invalid snapshot path.' }
    if ((Get-FileHash -LiteralPath (Join-Path $metadata $entry.path) -Algorithm SHA256).Hash -ine $entry.sha256) {
        throw "Bundled metadata checksum mismatch: $($entry.path)"
    }
}
