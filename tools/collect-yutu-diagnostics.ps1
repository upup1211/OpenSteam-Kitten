[CmdletBinding()]
param(
    [string]$SteamPath,
    [string]$OutputDir
)

$ErrorActionPreference = "Stop"

function Read-RegValue {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Name
    )

    try {
        return (Get-ItemProperty -Path $Path -Name $Name -ErrorAction Stop).$Name
    } catch {
        return $null
    }
}

function Normalize-Path {
    param([string]$Path)
    if ([string]::IsNullOrWhiteSpace($Path)) { return $null }
    try {
        return [System.IO.Path]::GetFullPath($Path.Replace('/', '\')).TrimEnd('\')
    } catch {
        return $Path.Replace('/', '\').TrimEnd('\')
    }
}

function Test-SteamPath {
    param([string]$Path)
    return -not [string]::IsNullOrWhiteSpace($Path) -and
        (Test-Path -LiteralPath (Join-Path $Path "steam.exe") -PathType Leaf)
}

function Find-SteamPath {
    if (Test-SteamPath $SteamPath) { return (Normalize-Path $SteamPath) }

    $candidates = New-Object System.Collections.Generic.List[string]

    $saved = Read-RegValue -Path "HKCU:\Software\YutuSteamTools" -Name "SteamPath"
    if ($saved) { $candidates.Add($saved) }

    $registry = Read-RegValue -Path "HKCU:\Software\Valve\Steam" -Name "SteamPath"
    if ($registry) { $candidates.Add($registry) }

    try {
        Get-Process steam -ErrorAction Stop | ForEach-Object {
            try {
                $dir = Split-Path -Parent $_.MainModule.FileName
                if ($dir) { $candidates.Add($dir) }
            } catch {}
        }
    } catch {}

    $programFilesX86 = [Environment]::GetFolderPath("ProgramFilesX86")
    $programFiles = [Environment]::GetFolderPath("ProgramFiles")
    if ($programFilesX86) { $candidates.Add((Join-Path $programFilesX86 "Steam")) }
    if ($programFiles) { $candidates.Add((Join-Path $programFiles "Steam")) }

    try {
        Get-PSDrive -PSProvider FileSystem | ForEach-Object {
            $root = $_.Root
            $candidates.Add((Join-Path $root "Steam"))
            $candidates.Add((Join-Path $root "Program Files\Steam"))
            $candidates.Add((Join-Path $root "Program Files (x86)\Steam"))
        }
    } catch {}

    foreach ($candidate in ($candidates | Where-Object { $_ } | Select-Object -Unique)) {
        $normalized = Normalize-Path $candidate
        if (Test-SteamPath $normalized) { return $normalized }
    }

    return $null
}

function Write-Text {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Text
    )
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllText($Path, $Text, $utf8NoBom)
}

function Add-HashRow {
    param(
        [Parameter(Mandatory)]$Rows,
        [Parameter(Mandatory)][string]$Path
    )

    $exists = Test-Path -LiteralPath $Path -PathType Leaf
    $hash = $null
    $length = $null
    $modified = $null
    if ($exists) {
        try { $hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() } catch {}
        try {
            $item = Get-Item -LiteralPath $Path
            $length = $item.Length
            $modified = $item.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")
        } catch {}
    }

    $Rows.Add([pscustomobject]@{
        path = $Path
        exists = $exists
        length = $length
        modified = $modified
        sha256 = $hash
    })
}

function Get-LuaScanRow {
    param([Parameter(Mandatory)][System.IO.FileInfo]$File)

    $text = ""
    try {
        $text = [System.IO.File]::ReadAllText($File.FullName)
    } catch {}

    $addAppIds = New-Object System.Collections.Generic.List[string]
    foreach ($match in [regex]::Matches($text, '(?i)\baddappid\s*\(\s*(\d{3,12})')) {
        $addAppIds.Add($match.Groups[1].Value)
    }

    $manifestDepots = New-Object System.Collections.Generic.List[string]
    foreach ($match in [regex]::Matches($text, '(?i)\bsetmanifestid\s*\(\s*(\d{3,12})')) {
        $manifestDepots.Add($match.Groups[1].Value)
    }

    $uniqueAddAppIds = @($addAppIds | Select-Object -Unique)
    $uniqueManifestDepots = @($manifestDepots | Select-Object -Unique)

    return [pscustomobject]@{
        name = $File.Name
        length = $File.Length
        lastWriteTime = $File.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")
        addAppIds = ($uniqueAddAppIds -join ";")
        manifestDepots = ($uniqueManifestDepots -join ";")
        hasFetchManifestCode = ($text -match '(?i)\bfetch_manifest_code\b')
        hasFetchManifestCodeEx = ($text -match '(?i)\bfetch_manifest_code_ex\b')
        hasTargetDepot1969373 = ($uniqueAddAppIds -contains "1969373" -or $uniqueManifestDepots -contains "1969373")
    }
}

function Copy-DirectoryFilesFlat {
    param(
        [Parameter(Mandatory)][string]$SourceDir,
        [Parameter(Mandatory)][string]$DestinationDir,
        [string[]]$Include = @("*")
    )

    if (-not (Test-Path -LiteralPath $SourceDir -PathType Container)) {
        return
    }

    $null = New-Item -ItemType Directory -Path $DestinationDir -Force
    Get-ChildItem -LiteralPath $SourceDir -File -Include $Include -ErrorAction SilentlyContinue |
        ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $DestinationDir $_.Name) -Force
        }
}

function Test-WudrmManifestCodes {
    param(
        [Parameter(Mandatory)][string]$SteamPath,
        [Parameter(Mandatory)][string]$WorkRoot
    )

    $contentLog = Join-Path $SteamPath "logs\content_log.txt"
    if (-not (Test-Path -LiteralPath $contentLog -PathType Leaf)) {
        return
    }

    $text = ""
    try { $text = [System.IO.File]::ReadAllText($contentLog) } catch { return }

    $gids = New-Object System.Collections.Generic.List[string]
    foreach ($match in [regex]::Matches($text, 'Manifest:\s*(\d{8,})')) {
        $gids.Add($match.Groups[1].Value)
    }

    if ($gids.Count -eq 0) {
        return
    }

    $rows = New-Object System.Collections.Generic.List[object]
    foreach ($gid in @($gids | Select-Object -Unique | Select-Object -First 25)) {
        $uri = "http://gmrc.wudrm.com/manifest/$gid"
        $statusCode = $null
        $content = $null
        $errorText = $null
        try {
            $response = Invoke-WebRequest -Uri $uri -UseBasicParsing -TimeoutSec 12
            $statusCode = [int]$response.StatusCode
            $content = [string]$response.Content
        } catch {
            if ($_.Exception.Response) {
                try { $statusCode = [int]$_.Exception.Response.StatusCode } catch {}
            }
            $errorText = $_.Exception.Message
        }

        $rows.Add([pscustomobject]@{
            manifestGid = $gid
            url = $uri
            statusCode = $statusCode
            content = $content
            error = $errorText
        })
    }

    $rows | ConvertTo-Csv -NoTypeInformation |
        Set-Content -LiteralPath (Join-Path $WorkRoot "wudrm-manifest-tests.csv") -Encoding UTF8
}

$steam = Find-SteamPath
$timestamp = Get-Date -Format "yyyyMMdd-HHmmss"
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = [Environment]::GetFolderPath("Desktop")
    if ([string]::IsNullOrWhiteSpace($OutputDir)) { $OutputDir = $PWD.Path }
}

$workRoot = Join-Path $env:TEMP ("YutuSteamTools-Diagnostics-" + $timestamp)
$null = New-Item -ItemType Directory -Path $workRoot -Force

try {
    $summary = [ordered]@{
        collectedAt = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
        user = [Environment]::UserName
        computer = [Environment]::MachineName
        os = (Get-CimInstance Win32_OperatingSystem -ErrorAction SilentlyContinue | Select-Object Caption, Version, BuildNumber, OSArchitecture)
        steamPath = $steam
        steamPathExists = (Test-SteamPath $steam)
        yutuRegistrySteamPath = Read-RegValue -Path "HKCU:\Software\YutuSteamTools" -Name "SteamPath"
        steamRegistryPath = Read-RegValue -Path "HKCU:\Software\Valve\Steam" -Name "SteamPath"
        processes = @(Get-Process steam, steamwebhelper, steamservice -ErrorAction SilentlyContinue | Select-Object ProcessName, Id, Path)
    }
    Write-Text -Path (Join-Path $workRoot "summary.json") -Text ($summary | ConvertTo-Json -Depth 8)

    if ($steam) {
        $hashRows = New-Object System.Collections.Generic.List[object]
        foreach ($name in @(
            "steam.exe",
            "steamclient64.dll",
            "steamui.dll",
            "OpenSteamTool.dll",
            "dwmapi.dll",
            "xinput1_4.dll",
            "opensteamtool.toml"
        )) {
            Add-HashRow -Rows $hashRows -Path (Join-Path $steam $name)
        }
        $hashRows | ConvertTo-Csv -NoTypeInformation | Set-Content -LiteralPath (Join-Path $workRoot "steam-root-files.csv") -Encoding UTF8

        $configPath = Join-Path $steam "opensteamtool.toml"
        if (Test-Path -LiteralPath $configPath -PathType Leaf) {
            Copy-Item -LiteralPath $configPath -Destination (Join-Path $workRoot "opensteamtool.toml") -Force
        }

        $ostDir = Join-Path $steam "opensteamtool"
        if (Test-Path -LiteralPath $ostDir -PathType Container) {
            Get-ChildItem -LiteralPath $ostDir -Recurse -Force | Select-Object FullName, Length, LastWriteTime |
                ConvertTo-Csv -NoTypeInformation |
                Set-Content -LiteralPath (Join-Path $workRoot "opensteamtool-directory.csv") -Encoding UTF8

            $logsDir = Join-Path $workRoot "logs"
            $null = New-Item -ItemType Directory -Path $logsDir -Force
            Get-ChildItem -LiteralPath $ostDir -Filter "*.log" -File -ErrorAction SilentlyContinue |
                ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $logsDir ("opensteamtool-" + $_.Name)) -Force }
        }

        $steamLogsDir = Join-Path $steam "logs"
        if (Test-Path -LiteralPath $steamLogsDir -PathType Container) {
            $logsDir = Join-Path $workRoot "logs"
            $null = New-Item -ItemType Directory -Path $logsDir -Force
            Get-ChildItem -LiteralPath $steamLogsDir -File -ErrorAction SilentlyContinue |
                Where-Object { $_.Extension -in @(".txt", ".log") } |
                ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $logsDir $_.Name) -Force }
        }

        $luaDir = Join-Path $steam "config\lua"
        if (Test-Path -LiteralPath $luaDir -PathType Container) {
            Get-ChildItem -LiteralPath $luaDir -File -ErrorAction SilentlyContinue | Select-Object Name, Length, LastWriteTime |
                ConvertTo-Csv -NoTypeInformation |
                Set-Content -LiteralPath (Join-Path $workRoot "lua-files.csv") -Encoding UTF8

            $luaCopyDir = Join-Path $workRoot "lua"
            $null = New-Item -ItemType Directory -Path $luaCopyDir -Force
            $luaRows = New-Object System.Collections.Generic.List[object]
            Get-ChildItem -LiteralPath $luaDir -Filter "*.lua" -File -ErrorAction SilentlyContinue |
                ForEach-Object {
                    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $luaCopyDir $_.Name) -Force
                    $luaRows.Add((Get-LuaScanRow -File $_))
                }

            $luaRows | ConvertTo-Csv -NoTypeInformation |
                Set-Content -LiteralPath (Join-Path $workRoot "lua-scan.csv") -Encoding UTF8
        }

        Test-WudrmManifestCodes -SteamPath $steam -WorkRoot $workRoot
    }

    $zipPath = Join-Path $OutputDir ("YutuSteamTools-Diagnostics-" + $timestamp + ".zip")
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Compress-Archive -Path (Join-Path $workRoot "*") -DestinationPath $zipPath -Force

    Write-Host "Diagnostics package created:"
    Write-Host $zipPath
} finally {
    Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
}
