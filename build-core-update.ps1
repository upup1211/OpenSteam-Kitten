<#
.SYNOPSIS
Build a core-only update package for the website updater.

.DESCRIPTION
Packages only the three kernel DLL files produced by the native kernel build.
The generated version.json keeps the current shell version and bumps only the
core version. Upload the generated version.json and zip to:
https://www.weyydsgame.com/wp-content/yutu-steamtools/

.EXAMPLE
.\build-core-update.ps1 -CoreVersion 1.4.9

.EXAMPLE
.\build-core-update.ps1 -CoreVersion 1.4.9 -KernelBuildDir E:\opensteam\yutusteamools\build\Release
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$CoreVersion,

    [string]$ShellVersion,

    [string]$KernelBuildDir,

    [string]$OutputDir,

    [string]$PackageName
)

$ErrorActionPreference = "Stop"

$Root = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }
$VersionFile = Join-Path $Root "VERSION"
$CoreDllNames = @("OpenSteamTool.dll", "dwmapi.dll", "xinput1_4.dll")
$CoreConfigSourceFile = Join-Path $Root "OpenSteamKitten\Resources\dlls\opensteamtool.toml"
$CoreConfigFileName = "opensteamtool.toml"
$CoreMetadataSourceDir = Join-Path $Root "OpenSteamKitten\Resources\dlls\opensteamtool"
$CoreMetadataDirName = "opensteamtool"
$CoreMaintenanceSourceDir = Join-Path $Root "OpenSteamKitten\Resources\dlls\maintenance"
$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)

if (-not $ShellVersion) {
    $ShellVersion = (Get-Content -LiteralPath $VersionFile -Raw).Trim()
}

$CoreVersion = $CoreVersion.Trim()
if ($CoreVersion.StartsWith("v", [System.StringComparison]::OrdinalIgnoreCase)) {
    $CoreVersion = $CoreVersion.Substring(1)
}

if ([string]::IsNullOrWhiteSpace($CoreVersion)) {
    throw "CoreVersion cannot be empty."
}

if (-not $KernelBuildDir) {
    $KernelBuildDir = Join-Path (Split-Path $Root -Parent) "yutusteamools\build\Release"
}

if (-not $OutputDir) {
    $OutputDir = Join-Path $Root "dist\core"
}

if (-not $PackageName) {
    $PackageName = "YutuSteamTools-Core-$CoreVersion.zip"
}

$KernelBuildDir = [IO.Path]::GetFullPath($KernelBuildDir)
$OutputDir = [IO.Path]::GetFullPath($OutputDir)

function Set-TextFileNoBom {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Value
    )

    [System.IO.File]::WriteAllText($Path, $Value, $Utf8NoBom)
}

function Get-FileDigestObject {
    param([Parameter(Mandatory)][string]$Path)

    $item = Get-Item -LiteralPath $Path
    $hash = Get-FileHash -LiteralPath $Path -Algorithm SHA256
    return [ordered]@{
        sha256 = $hash.Hash.ToLowerInvariant()
        size = [int64]$item.Length
    }
}

function Assert-PathUnder {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Parent
    )

    $fullPath = [System.IO.Path]::GetFullPath($Path).TrimEnd('\')
    $fullParent = [System.IO.Path]::GetFullPath($Parent).TrimEnd('\')
    if (-not $fullPath.StartsWith($fullParent + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to remove path outside output directory: $fullPath"
    }
}

if (-not (Test-Path -LiteralPath $KernelBuildDir -PathType Container)) {
    throw "Kernel build directory not found: $KernelBuildDir"
}

& (Join-Path $Root 'tools/Assert-KernelResources.ps1') -Directory (Join-Path $Root 'OpenSteamKitten/Resources/dlls')

foreach ($dll in $CoreDllNames) {
    $path = Join-Path $KernelBuildDir $dll
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Missing kernel DLL: $path"
    }
}

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

$StageDir = Join-Path $OutputDir "package"
Assert-PathUnder -Path $StageDir -Parent $OutputDir
if (Test-Path -LiteralPath $StageDir) {
    Remove-Item -LiteralPath $StageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $StageDir -Force | Out-Null

foreach ($dll in $CoreDllNames) {
    Copy-Item -LiteralPath (Join-Path $KernelBuildDir $dll) -Destination (Join-Path $StageDir $dll) -Force
}

if (Test-Path -LiteralPath $CoreMetadataSourceDir -PathType Container) {
    Copy-Item -LiteralPath $CoreMetadataSourceDir -Destination (Join-Path $StageDir $CoreMetadataDirName) -Recurse -Force
}
Copy-Item -LiteralPath $CoreMaintenanceSourceDir -Destination (Join-Path $StageDir 'maintenance') -Recurse -Force
Set-TextFileNoBom -Path (Join-Path $StageDir 'VERSION.txt') -Value $CoreVersion

if (Test-Path -LiteralPath $CoreConfigSourceFile -PathType Leaf) {
    Copy-Item -LiteralPath $CoreConfigSourceFile -Destination (Join-Path $StageDir $CoreConfigFileName) -Force
}

$PackagePath = Join-Path $OutputDir $PackageName
if ([System.IO.File]::Exists($PackagePath)) {
    [System.IO.File]::Delete($PackagePath)
}

$packageEntries = $CoreDllNames | ForEach-Object { Join-Path $StageDir $_ }
$packageEntries += Join-Path $StageDir 'VERSION.txt'
$packageEntries += Join-Path $StageDir 'maintenance'
if (Test-Path -LiteralPath (Join-Path $StageDir $CoreMetadataDirName) -PathType Container) {
    $packageEntries += Join-Path $StageDir $CoreMetadataDirName
}
if (Test-Path -LiteralPath (Join-Path $StageDir $CoreConfigFileName) -PathType Leaf) {
    $packageEntries += Join-Path $StageDir $CoreConfigFileName
}
Compress-Archive -Path $packageEntries -DestinationPath $PackagePath -Force

$files = [ordered]@{}
foreach ($dll in $CoreDllNames) {
    $files["Resources/dlls/$dll"] = Get-FileDigestObject -Path (Join-Path $StageDir $dll)
}
foreach ($file in Get-ChildItem -LiteralPath $StageDir -File -Recurse) {
    $relative = $file.FullName.Substring($StageDir.Length).TrimStart('\', '/').Replace('\', '/')
    $files["Resources/dlls/$relative"] = Get-FileDigestObject -Path $file.FullName
}

$packageDigest = Get-FileDigestObject -Path $PackagePath
$manifest = [ordered]@{
    schema = 1
    shell = $ShellVersion
    core = $CoreVersion
    package = [ordered]@{
        name = $PackageName
        url = $PackageName
        sha256 = $packageDigest.sha256
        size = $packageDigest.size
    }
    files = $files
}

$ManifestPath = Join-Path $OutputDir "version.json"
Set-TextFileNoBom -Path $ManifestPath -Value ($manifest | ConvertTo-Json -Depth 8)

Remove-Item -LiteralPath $StageDir -Recurse -Force

Write-Host "Core package: $PackagePath"
Write-Host "Manifest:     $ManifestPath"
Write-Host ""
Write-Host "Upload both files to /wp-content/yutu-steamtools/"
