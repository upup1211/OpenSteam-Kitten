[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory = $true)]
    [string] $SourcePath,

    [string] $BucketName = "mani",

    [string] $WranglerCommand = "wrangler",

    [string] $PublicBaseUrl = "https://pub-d8032e86a2df4deeb8fa90fa5999e3e5.r2.dev"
)

$resolvedSource = (Resolve-Path -LiteralPath $SourcePath -ErrorAction Stop).Path
$files = @(Get-ChildItem -LiteralPath $resolvedSource -Filter "*.manifest" -File -Recurse |
    Where-Object { $_.Name -match '^\d+_\d+\.manifest$' })

foreach ($file in $files) {
    $objectKey = "$BucketName/$($file.Name)"
    if ($PSCmdlet.ShouldProcess($file.FullName, "Upload to $objectKey")) {
        & $WranglerCommand r2 object put $objectKey --file $file.FullName --remote
        if ($LASTEXITCODE -ne 0) {
            throw "Wrangler failed for $($file.Name) with exit code $LASTEXITCODE"
        }
    }
}

# The R2 public URL cannot list bucket objects. The client uses this index
# to discover new GIDs uploaded manually. Merge the remote index first so
# incremental uploads do not discard older entries.
$latest = @{}

# If Wrangler is available, read existing objects directly from R2. This avoids
# requiring a re-upload when the bucket already contains the manifest files.
try {
    $listJson = & $WranglerCommand r2 object list $BucketName --remote --json 2>$null
    if ($LASTEXITCODE -eq 0 -and $listJson) {
        $listed = ($listJson -join "`n") | ConvertFrom-Json
        $objects = if ($listed.objects) { $listed.objects } elseif ($listed -is [array]) { $listed } else { @($listed) }
        foreach ($object in $objects) {
            $key = "$($object.key)"
            if ($key -match '(?:^|/)(\d+)_(\d+)\.manifest$') {
                $depotId = $Matches[1]
                $gid = $Matches[2]
                if (-not $latest.ContainsKey($depotId) -or $gid.Length -gt $latest[$depotId].Length -or
                    ($gid.Length -eq $latest[$depotId].Length -and $gid -gt $latest[$depotId])) {
                    $latest[$depotId] = $gid
                }
            }
        }
    }
} catch {
    # Fall back to the public index when object listing is unavailable.
}

try {
    $remoteIndex = Invoke-RestMethod -Uri ($PublicBaseUrl.TrimEnd('/') + "/manifest-index.json") -TimeoutSec 15
    $remoteEntries = if ($remoteIndex.manifests) { $remoteIndex.manifests } else { $remoteIndex }
    foreach ($property in $remoteEntries.PSObject.Properties) {
        if ($property.Name -match '^\d+$' -and "$($property.Value)" -match '^\d+$') {
            $latest[$property.Name] = "$($property.Value)"
        }
    }
} catch {
    # The first upload has no remote index; create it from local files.
}

foreach ($file in $files) {
    if ($file.Name -match '^(\d+)_(\d+)\.manifest$') {
        $depotId = $Matches[1]
        $gid = $Matches[2]
        if (-not $latest.ContainsKey($depotId) -or $gid.Length -gt $latest[$depotId].Length -or
            ($gid.Length -eq $latest[$depotId].Length -and $gid -gt $latest[$depotId])) {
            $latest[$depotId] = $gid
        }
    }
}

if ($files.Count -eq 0 -and $latest.Count -eq 0) {
    throw "No matching manifest files were found locally or in the R2 bucket."
}

$index = [ordered]@{
    schema = 1
    generated_at = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    manifests = [ordered]@{}
}
foreach ($key in ($latest.Keys | Sort-Object {[int64]$_})) {
    $index.manifests[$key] = $latest[$key]
}

$indexPath = Join-Path ([IO.Path]::GetTempPath()) ("yutu-manifest-index-" + [guid]::NewGuid().ToString("N") + ".json")
try {
    [IO.File]::WriteAllText($indexPath, ($index | ConvertTo-Json -Depth 4), [Text.UTF8Encoding]::new($false))
    if ($PSCmdlet.ShouldProcess($indexPath, "Upload to $BucketName/manifest-index.json")) {
        & $WranglerCommand r2 object put "$BucketName/manifest-index.json" --file $indexPath --remote
        if ($LASTEXITCODE -ne 0) {
            throw "Manifest index upload failed with exit code $LASTEXITCODE"
        }

        $versionPath = Join-Path ([IO.Path]::GetTempPath()) ("yutu-manifest-version-" + [guid]::NewGuid().ToString("N") + ".json")
        try {
            $version = [ordered]@{ generated_at = $index.generated_at }
            [IO.File]::WriteAllText($versionPath, ($version | ConvertTo-Json -Depth 3), [Text.UTF8Encoding]::new($false))
            & $WranglerCommand r2 object put "$BucketName/manifest-version.json" --file $versionPath --remote
            if ($LASTEXITCODE -ne 0) {
                throw "Manifest version upload failed with exit code $LASTEXITCODE"
            }
        } finally {
            Remove-Item -LiteralPath $versionPath -Force -ErrorAction SilentlyContinue
        }
    }
} finally {
    Remove-Item -LiteralPath $indexPath -Force -ErrorAction SilentlyContinue
}

Write-Host "Uploaded $($files.Count) manifest file(s) to R2 bucket '$BucketName'."
Write-Host "Updated manifest-index.json with $($latest.Count) depot(s)."
