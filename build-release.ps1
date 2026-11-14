<#
.SYNOPSIS
手动构建并（可选）发布玉兔 SteamTools release（客户端/内核更新用）。

.DESCRIPTION
保证手动发版产物与 GitHub Action 自动发版布局一致：
zip 根含 YutuSteamTools.exe、VERSION、version.json、Resources/dlls/{3 DLL + VERSION.txt}。

发布到 GitHub 的 version.json 是权威更新清单，包含 zip 与关键文件的 SHA256/size。
默认只本地构建出 zip + 打印发版命令；加 -Publish 才真正执行 gh release create。

.PARAMETER Version
壳（玉兔）版本号，如 1.5.0。必填。

.PARAMETER CoreVersion
内核版本号，如 1.4.9。默认读取当前 Resources/dlls/VERSION.txt（纯壳更新通常不改内核）。

.PARAMETER Title
release 标题。默认 "v<Version> - 玉兔更新"。

.PARAMETER Notes
release 说明（可多行）。

.PARAMETER Publish
开关：加上才会执行 gh release create（默认只本地构建，便于先测试）。

.PARAMETER PublishDirectory
发布目录，必须位于 dist/ 下。默认 dist/publish；指定其他目录可保留既有发布产物。

.EXAMPLE
.\build-release.ps1 -Version 1.4.1 -Notes "修复拖拽 bug"
.\build-release.ps1 -Version 1.4.1 -CoreVersion 1.4.9 -Publish
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [Alias("Version")]
    [string]$ShellVersion,
    [string]$CoreVersion,
    [string]$Title,
    [string]$Notes = "",
    [string]$PublishDirectory,
    [switch]$Publish
)

$ErrorActionPreference = "Stop"

$Root = if ($PSScriptRoot) { $PSScriptRoot } else { (Get-Location).Path }

$VersionFile     = Join-Path $Root "VERSION"
$CoreVersionFile = Join-Path $Root "OpenSteamKitten\Resources\dlls\VERSION.txt"
$SrcVersionJson  = Join-Path $Root "OpenSteamKitten\version.json"
$Csproj          = Join-Path $Root "OpenSteamKitten\OpenSteamKitten.csproj"
$DistDir         = [IO.Path]::GetFullPath((Join-Path $Root "dist")).TrimEnd('\', '/')
$PublishDir      = if ([string]::IsNullOrWhiteSpace($PublishDirectory)) {
    Join-Path $DistDir "publish"
} elseif ([IO.Path]::IsPathRooted($PublishDirectory)) {
    [IO.Path]::GetFullPath($PublishDirectory)
} else {
    [IO.Path]::GetFullPath((Join-Path $Root $PublishDirectory))
}
$CoreDllNames    = @("OpenSteamTool.dll", "dwmapi.dll", "xinput1_4.dll")
$CoreConfigFile  = "Resources\dlls\opensteamtool.toml"
$CoreMetadataDir = "Resources\dlls\opensteamtool"
$CoreMaintenanceDir = "Resources\dlls\maintenance"
$AppExeName      = "YutuSteamTools.exe"
$Utf8NoBom       = New-Object System.Text.UTF8Encoding($false)

if (-not $PublishDir.StartsWith($DistDir + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw "PublishDirectory must be inside dist/: $PublishDir"
}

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

function Add-ManifestFile {
    param(
        [Parameter(Mandatory)][System.Collections.IDictionary]$Files,
        [Parameter(Mandatory)][string]$RelativePath,
        [Parameter(Mandatory)][string]$ActualPath
    )

    if (Test-Path -LiteralPath $ActualPath) {
        $Files[$RelativePath.Replace("\", "/")] = Get-FileDigestObject -Path $ActualPath
    }
}

function Add-ManifestDirectory {
    param(
        [Parameter(Mandatory)][System.Collections.IDictionary]$Files,
        [Parameter(Mandatory)][string]$RelativeDir,
        [Parameter(Mandatory)][string]$ActualDir
    )

    if (-not (Test-Path -LiteralPath $ActualDir -PathType Container)) {
        return
    }

    $rootPath = (Get-Item -LiteralPath $ActualDir).FullName.TrimEnd('\', '/')
    Get-ChildItem -LiteralPath $ActualDir -Recurse -File | ForEach-Object {
        $relative = $_.FullName.Substring($rootPath.Length).TrimStart('\', '/')
        $manifestPath = (Join-Path $RelativeDir $relative).Replace("\", "/")
        $Files[$manifestPath] = Get-FileDigestObject -Path $_.FullName
    }
}

function New-VersionManifestJson {
    param(
        [Parameter(Mandatory)][string]$ShellVersion,
        [Parameter(Mandatory)][string]$KernelVersion,
        [Parameter(Mandatory)][System.Collections.IDictionary]$Files,
        [string]$PackageName,
        [string]$PackagePath
    )

    $package = $null
    if ($PackageName -and $PackagePath -and (Test-Path -LiteralPath $PackagePath)) {
        $digest = Get-FileDigestObject -Path $PackagePath
        $package = [ordered]@{
            name = $PackageName
            url = $PackageName
            sha256 = $digest.sha256
            size = $digest.size
        }
    }

    $manifest = [ordered]@{
        schema = 1
        shell = $ShellVersion
        core = $KernelVersion
        package = $package
        files = $Files
    }

    return ($manifest | ConvertTo-Json -Depth 8)
}

function New-SourceManifestJson {
    param(
        [Parameter(Mandatory)][string]$ShellVersion,
        [Parameter(Mandatory)][string]$KernelVersion
    )

    $files = [ordered]@{}
    Add-ManifestFile -Files $files -RelativePath "VERSION" -ActualPath $VersionFile
    foreach ($dll in $CoreDllNames) {
        Add-ManifestFile -Files $files -RelativePath "Resources/dlls/$dll" -ActualPath (Join-Path $Root "OpenSteamKitten\Resources\dlls\$dll")
    }
    Add-ManifestFile -Files $files -RelativePath "Resources/dlls/VERSION.txt" -ActualPath $CoreVersionFile
    Add-ManifestFile -Files $files -RelativePath $CoreConfigFile -ActualPath (Join-Path $Root "OpenSteamKitten\$CoreConfigFile")
    Add-ManifestDirectory -Files $files -RelativeDir $CoreMetadataDir -ActualDir (Join-Path $Root "OpenSteamKitten\$CoreMetadataDir")
    Add-ManifestDirectory -Files $files -RelativeDir $CoreMaintenanceDir -ActualDir (Join-Path $Root "OpenSteamKitten\$CoreMaintenanceDir")

    return New-VersionManifestJson -ShellVersion $ShellVersion -KernelVersion $KernelVersion -Files $files
}

function New-PublishManifestJson {
    param(
        [Parameter(Mandatory)][string]$ShellVersion,
        [Parameter(Mandatory)][string]$KernelVersion,
        [string]$PackageName,
        [string]$PackagePath
    )

    $files = [ordered]@{}
    Add-ManifestFile -Files $files -RelativePath $AppExeName -ActualPath (Join-Path $PublishDir $AppExeName)
    Add-ManifestFile -Files $files -RelativePath "VERSION" -ActualPath (Join-Path $PublishDir "VERSION")
    foreach ($dll in $CoreDllNames) {
        Add-ManifestFile -Files $files -RelativePath "Resources/dlls/$dll" -ActualPath (Join-Path $PublishDir "Resources\dlls\$dll")
    }
    Add-ManifestFile -Files $files -RelativePath "Resources/dlls/VERSION.txt" -ActualPath (Join-Path $PublishDir "Resources\dlls\VERSION.txt")
    Add-ManifestFile -Files $files -RelativePath $CoreConfigFile -ActualPath (Join-Path $PublishDir $CoreConfigFile)
    Add-ManifestDirectory -Files $files -RelativeDir $CoreMetadataDir -ActualDir (Join-Path $PublishDir $CoreMetadataDir)
    Add-ManifestDirectory -Files $files -RelativeDir $CoreMaintenanceDir -ActualDir (Join-Path $PublishDir $CoreMaintenanceDir)

    return New-VersionManifestJson -ShellVersion $ShellVersion -KernelVersion $KernelVersion -Files $files -PackageName $PackageName -PackagePath $PackagePath
}

if (-not $CoreVersion) {
    $CoreVersion = (Get-Content $CoreVersionFile -Raw).Trim()
}

Write-Host "==> 壳版本: $ShellVersion" -ForegroundColor Cyan
Write-Host "==> 内核版本: $CoreVersion" -ForegroundColor Cyan
$ShellVersionText = [string]$ShellVersion
$PackageFileName = "YutuSteamTools-" + $ShellVersionText + "-Release.zip"
$PackagePath = Join-Path $Root "dist\$PackageFileName"

# 1) 写版本文件 + 源码清单（build 会拷贝到 publish，稍后用发布清单覆盖）
Set-TextFileNoBom -Path $VersionFile     -Value $ShellVersion
Set-TextFileNoBom -Path $CoreVersionFile -Value $CoreVersion
Set-TextFileNoBom -Path $SrcVersionJson  -Value (New-SourceManifestJson -ShellVersion $ShellVersion -KernelVersion $CoreVersion)

# 2) 发布（lite，单文件，依赖 .NET 6 Desktop Runtime）—— 与 Action 一致
Write-Host "==> dotnet publish (lite, single-file)..." -ForegroundColor Cyan
if (Test-Path -LiteralPath $PublishDir) { Remove-Item -LiteralPath $PublishDir -Recurse -Force }
dotnet publish $Csproj -c Release -r win-x64 --self-contained false /p:Version=$ShellVersion /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true -o $PublishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败 (exit $LASTEXITCODE)" }

# 3) 写入发布包内部清单（包含 exe/dll hash；zip hash 需要打包后才能生成）
Set-TextFileNoBom -Path (Join-Path $PublishDir "version.json") -Value (New-PublishManifestJson -ShellVersion $ShellVersion -KernelVersion $CoreVersion)

# 4) 打包 zip（布局与 Action 完全一致）
if ([System.IO.File]::Exists($PackagePath)) { [System.IO.File]::Delete($PackagePath) }
Push-Location $PublishDir
try {
    $packageEntries = @($AppExeName, "VERSION", "version.json", "Resources")
    Compress-Archive -Path $packageEntries -DestinationPath $PackagePath -Force
} finally {
    Pop-Location
}

& (Join-Path $Root 'tools/Assert-KernelResources.ps1') -Directory (Join-Path $Root 'OpenSteamKitten/Resources/dlls')

# 5) 打包后生成权威 release 清单（额外包含 zip hash），作为独立资产上传
Set-TextFileNoBom -Path (Join-Path $PublishDir "version.json") -Value (New-PublishManifestJson -ShellVersion $ShellVersion -KernelVersion $CoreVersion -PackageName $PackageFileName -PackagePath $PackagePath)

Write-Host "==> 已生成: $PackagePath" -ForegroundColor Green
Write-Host "==> publish 内容:" -ForegroundColor Cyan
Get-ChildItem $PublishDir -Recurse -File | ForEach-Object {
    Write-Host ("   " + $_.FullName.Substring($PublishDir.Length + 1))
}

# 6) 发版（默认只打印命令）
if (-not $Title) { $Title = "v$ShellVersion - 玉兔 SteamTools 更新" }
if ($Publish) {
    Write-Host "==> gh release create..." -ForegroundColor Cyan
    $ghArgs = @("release", "create", "v$ShellVersion", $PackagePath, (Join-Path $PublishDir "version.json"), "--title", $Title)
    if ($Notes) { $ghArgs += @("--notes", $Notes) }
    & gh @ghArgs
    if ($LASTEXITCODE -ne 0) { throw "gh release create 失败 (exit $LASTEXITCODE)" }
    Write-Host "==> 已发布 v$ShellVersion" -ForegroundColor Green
}
else {
    Write-Host ""
    Write-Host "==> 测试无误后，手动执行以下命令发版（或加 -Publish 开关一步到位）:" -ForegroundColor Yellow
    $cmd = "gh release create v$ShellVersion `"$PackagePath`" `"$($PublishDir)\version.json`" --title `"$Title`""
    if ($Notes) { $cmd += " --notes `"$Notes`"" }
    Write-Host "    $cmd" -ForegroundColor Yellow
}
