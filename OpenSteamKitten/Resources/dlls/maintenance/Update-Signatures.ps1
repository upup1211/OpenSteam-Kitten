#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SteamPath,
    [string]$Validator = (Join-Path $PSScriptRoot 'metadata_check.exe')
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$Validator = (Resolve-Path -LiteralPath $Validator).Path
$destination = Join-Path ([IO.Path]::GetFullPath($SteamPath)) 'opensteamtool'
$scratchParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$scratch = Join-Path $scratchParent ('yutu-metadata-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
$headers = @{ 'User-Agent' = 'yutu-steamtools-release'; 'Accept' = 'application/vnd.github+json' }

function Get-Remote([string]$Uri, [string]$OutFile) {
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            if ($OutFile) {
                Invoke-WebRequest -UseBasicParsing -Uri $Uri -Headers $headers -OutFile $OutFile -TimeoutSec 30
                return
            }
            return Invoke-RestMethod -Uri $Uri -Headers $headers -TimeoutSec 30
        } catch {
            if ($attempt -eq 3) { throw }
            Start-Sleep -Seconds $attempt
        }
    }
}

try {
    $staged = Join-Path $scratch 'opensteamtool'
    $sources = @()
    foreach ($channel in @('pattern', 'ipc')) {
        # A single archive keeps each channel consistent even if the branch changes.
        # Anonymous API limits must not prevent end users from downloading signatures.
        $commit = $null
        try {
            $commit = (Invoke-RestMethod -Uri "https://api.github.com/repos/OpenSteam001/steam-monitor/commits/$channel" -Headers $headers -TimeoutSec 10).sha
            if ($commit -notmatch '^[0-9a-f]{40}$') { $commit = $null }
        } catch {
            Write-Host "Commit lookup unavailable for $channel; downloading branch snapshot."
        }
        $archive = Join-Path $scratch "$channel.zip"
        $ref = if ($commit) { $commit } else { "refs/heads/$channel" }
        $archiveUrl = "https://codeload.github.com/OpenSteam001/steam-monitor/zip/$ref"
        Get-Remote $archiveUrl $archive
        $expanded = Join-Path $scratch $channel
        Expand-Archive -LiteralPath $archive -DestinationPath $expanded
        $roots = @(Get-ChildItem -LiteralPath $expanded -Directory)
        if ($roots.Count -ne 1) { throw "Invalid $channel archive root" }
        $sourceRoot = $roots[0].FullName
        $components = if ($channel -eq 'pattern') { @('steamclient', 'steamui') } else { @('steamclient') }
        foreach ($component in $components) {
            $target = Join-Path $staged "$channel/$component"
            New-Item -ItemType Directory -Path $target -Force | Out-Null
            $files = @(Get-ChildItem -LiteralPath (Join-Path $sourceRoot $component) -File |
                Where-Object { $_.Name -cmatch '^[0-9a-f]{64}\.toml$' })
            if (!$files.Count) { throw "No metadata for $channel/$component" }
            foreach ($file in $files) { Copy-Item -LiteralPath $file.FullName -Destination $target }
        }
        $sources += [ordered]@{
            channel = $channel
            commit = $commit
            url = $archiveUrl
            archive_sha256 = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
    & $Validator $staged
    if ($LASTEXITCODE -ne 0) { throw 'Metadata validation failed; existing cache was not changed.' }

    # When updating an actual Steam installation, require all three exact matches.
    if ((Test-Path -LiteralPath (Join-Path $SteamPath 'steamclient64.dll')) -and
        (Test-Path -LiteralPath (Join-Path $SteamPath 'steamui.dll'))) {
        $clientHash = (Get-FileHash -LiteralPath (Join-Path $SteamPath 'steamclient64.dll') -Algorithm SHA256).Hash.ToLowerInvariant()
        $uiHash = (Get-FileHash -LiteralPath (Join-Path $SteamPath 'steamui.dll') -Algorithm SHA256).Hash.ToLowerInvariant()
        foreach ($path in @("pattern/steamclient/$clientHash.toml", "ipc/steamclient/$clientHash.toml", "pattern/steamui/$uiHash.toml")) {
            if (!(Test-Path -LiteralPath (Join-Path $staged $path))) {
                throw "Upstream has not published $path. Existing cache was not changed."
            }
        }
    }

    $inventory = @()
    foreach ($file in Get-ChildItem -LiteralPath $staged -File -Recurse) {
        $relative = $file.FullName.Substring($staged.Length + 1).Replace('\', '/')
        $target = Join-Path $destination $relative
        New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
        $temp = $target + '.tmp.' + [guid]::NewGuid().ToString('N')
        try {
            Copy-Item -LiteralPath $file.FullName -Destination $temp
            if (Test-Path -LiteralPath $target) { [IO.File]::Replace($temp, $target, $null) }
            else { [IO.File]::Move($temp, $target) }
        } finally {
            if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp }
        }
        $inventory += [ordered]@{ path = $relative; sha256 = (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant() }
    }
    [ordered]@{
        fetched_at_utc = [DateTime]::UtcNow.ToString('o')
        repository = 'https://github.com/OpenSteam001/steam-monitor'
        sources = $sources
        files = $inventory
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $destination 'metadata-snapshot.json') -Encoding UTF8
    Write-Host "Installed $($inventory.Count) validated metadata files into $destination"
} finally {
    $resolvedScratch = [IO.Path]::GetFullPath($scratch)
    if ($resolvedScratch.StartsWith($scratchParent, [StringComparison]::OrdinalIgnoreCase) -and
        (Split-Path $resolvedScratch -Leaf) -match '^yutu-metadata-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $resolvedScratch -Recurse -Force
    }
}
