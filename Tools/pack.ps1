<#
.SYNOPSIS
  Builds SailwindNewYearFireworks Release binaries and writes GitHub + Thunderstore archives into dist\.
#>
param(
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Write-PosixZip([string]$sourceDir, [string]$zipPath) {
    if (Test-Path -LiteralPath $zipPath) {
        Remove-Item -LiteralPath $zipPath -Force
    }

    $fullSource = [System.IO.Path]::GetFullPath($sourceDir).TrimEnd('\', '/')
    $archive = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        $files = [System.IO.Directory]::GetFiles($fullSource, '*', [System.IO.SearchOption]::AllDirectories)
        [System.Array]::Sort($files, [System.StringComparer]::OrdinalIgnoreCase)
        foreach ($file in $files) {
            $rel = $file.Substring($fullSource.Length + 1).Replace('\', '/')
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $archive,
                $file,
                $rel,
                [System.IO.Compression.CompressionLevel]::Optimal)
        }
    }
    finally {
        $archive.Dispose()
    }

    $verify = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        foreach ($entry in $verify.Entries) {
            if ($entry.FullName.Contains('\')) {
                throw "ZIP archive $zipPath contains non-POSIX backslash entry: $($entry.FullName)"
            }
        }
    }
    finally {
        $verify.Dispose()
    }
}

function Copy-AudioCredits([string]$destination) {
    $audioDir = Join-Path $destination 'Assets\Audio'
    New-Item -ItemType Directory -Force $audioDir | Out-Null
    Copy-Item -LiteralPath (Join-Path $repo 'Assets\Audio\CREDITS.txt') -Destination $audioDir
}

$repo = Split-Path -Parent $PSScriptRoot
$dist = if ($OutputDirectory) { [System.IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $repo 'dist' }

$pluginSource = Get-Content (Join-Path $repo 'NewYearFireworksPlugin.cs') -Raw
if ($pluginSource -notmatch 'public const string ModVersion = "(\d+\.\d+\.\d+)";') {
    throw 'Could not find NewYearFireworksPlugin.ModVersion in NewYearFireworksPlugin.cs'
}
$version = $Matches[1]

$manifestPath = Join-Path $repo 'manifest.json'
$manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
if ($manifest.version_number -ne $version) {
    throw "manifest.json version_number ($($manifest.version_number)) does not match NewYearFireworksPlugin.ModVersion ($version)"
}
if ($manifest.description.Length -gt 250) {
    throw "manifest.json description exceeds 250 characters ($($manifest.description.Length))"
}

$iconPath = Join-Path $repo 'icon.png'
if (-not (Test-Path -LiteralPath $iconPath)) {
    throw "icon.png is missing at $iconPath"
}
$pngBytes = [System.IO.File]::ReadAllBytes($iconPath)
if ($pngBytes.Length -lt 24 -or $pngBytes[0] -ne 0x89 -or $pngBytes[1] -ne 0x50 -or $pngBytes[2] -ne 0x4E -or $pngBytes[3] -ne 0x47) {
    throw 'icon.png is not a valid PNG image'
}
$w = ([int]$pngBytes[16] -shl 24) -bor ([int]$pngBytes[17] -shl 16) -bor ([int]$pngBytes[18] -shl 8) -bor [int]$pngBytes[19]
$h = ([int]$pngBytes[20] -shl 24) -bor ([int]$pngBytes[21] -shl 16) -bor ([int]$pngBytes[22] -shl 8) -bor [int]$pngBytes[23]
if ($w -ne 256 -or $h -ne 256) {
    throw "icon.png must be 256x256 for Thunderstore (actual: ${w}x${h})"
}

& dotnet build (Join-Path $repo 'SailwindNewYearFireworks.csproj') -c Release -p:DeployToGame=false --nologo
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE"
}

$dllPath = Join-Path $repo 'bin\Release\SailwindNewYearFireworks.dll'
if (-not (Test-Path -LiteralPath $dllPath)) {
    throw "Built assembly not found: $dllPath"
}

New-Item -ItemType Directory -Force $dist | Out-Null

# 1. Thunderstore package
$tsStage = Join-Path $dist 'stage\thunderstore'
if (Test-Path -LiteralPath $tsStage) { Remove-Item -LiteralPath $tsStage -Recurse -Force }
New-Item -ItemType Directory -Force $tsStage | Out-Null
Copy-Item -LiteralPath $dllPath -Destination $tsStage
Copy-Item -LiteralPath $iconPath -Destination $tsStage
Copy-Item -LiteralPath $manifestPath -Destination $tsStage
Copy-Item -LiteralPath (Join-Path $repo 'README.md') -Destination $tsStage
Copy-Item -LiteralPath (Join-Path $repo 'CHANGELOG.md') -Destination $tsStage
Copy-Item -LiteralPath (Join-Path $repo 'LICENSE') -Destination $tsStage
Copy-AudioCredits $tsStage

$tsZip = Join-Path $dist "NewYearFireworks-$version-thunderstore.zip"
Write-PosixZip $tsStage $tsZip

# 2. Manual BepInEx install bundle
$ghStage = Join-Path $dist 'stage\manual'
if (Test-Path -LiteralPath $ghStage) { Remove-Item -LiteralPath $ghStage -Recurse -Force }
$ghPlugins = Join-Path $ghStage 'BepInEx\plugins\SailwindNewYearFireworks'
New-Item -ItemType Directory -Force $ghPlugins | Out-Null
Copy-Item -LiteralPath $dllPath -Destination $ghPlugins
Copy-Item -LiteralPath (Join-Path $repo 'README.md') -Destination $ghStage
Copy-Item -LiteralPath (Join-Path $repo 'CHANGELOG.md') -Destination $ghStage
Copy-Item -LiteralPath (Join-Path $repo 'LICENSE') -Destination $ghStage
Copy-Item -LiteralPath $iconPath -Destination $ghStage
Copy-AudioCredits $ghStage
Copy-Item -LiteralPath (Join-Path $repo 'LICENSE') -Destination $ghStage

$ghZip = Join-Path $dist "NewYearFireworks-$version.zip"
Write-PosixZip $ghStage $ghZip

Write-Host "Packaged archives:"
Write-Host "  Thunderstore: $tsZip"
Write-Host "  Manual/GitHub: $ghZip"
