[CmdletBinding()]
param(
    [string] $PublicBaseUrl = "https://pub-d8032e86a2df4deeb8fa90fa5999e3e5.r2.dev",
    [int] $TimeoutSec = 15
)

$base = $PublicBaseUrl.TrimEnd('/')
$indexUrl = "$base/manifest-index.json"
try {
    $indexResponse = Invoke-WebRequest -Uri $indexUrl -UseBasicParsing -TimeoutSec $TimeoutSec
    $index = $indexResponse.Content | ConvertFrom-Json
    $entries = if ($index.manifests) { $index.manifests } else { $index }
    $properties = @($entries.PSObject.Properties | Where-Object { $_.Name -match '^\d+$' })
    Write-Host "manifest-index.json: HTTP $($indexResponse.StatusCode), $($properties.Count) depot(s)"
} catch {
    Write-Error "manifest-index.json is not accessible: $($_.Exception.Message)"
    Write-Host "Run tools/Upload-ManifestsToR2.ps1 after uploading manifests; it generates and uploads the index."
    exit 1
}

$failed = 0
foreach ($property in $properties) {
    $depotId = $property.Name
    $gid = [string]$property.Value
    $name = "${depotId}_${gid}.manifest"
    try {
        $response = Invoke-WebRequest -Uri "$base/$name" -Method Head -UseBasicParsing -TimeoutSec $TimeoutSec
        Write-Host "$name : HTTP $($response.StatusCode)"
    } catch {
        $failed++
        Write-Warning "$name : $($_.Exception.Message)"
    }
}

if ($failed -gt 0) {
    Write-Error "$failed indexed object(s) are not accessible. Check R2 object names and public-read permission."
    exit 1
}

Write-Host "R2 Manifest repository check passed."
