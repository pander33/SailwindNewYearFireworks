param(
    [string]$SailwindDir = ''
)

$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$smokeProj = Join-Path $repo 'Tools\FireworkSmoke\FireworkSmoke.csproj'

Write-Host "=== Step 1: Generate Icon ==="
& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'generate-icon.ps1')
if ($LASTEXITCODE -ne 0) { throw "generate-icon.ps1 failed ($LASTEXITCODE)" }

Write-Host "`n=== Step 2: Build & Deploy Plugin ==="
$buildArgs = @('build', (Join-Path $repo 'SailwindNewYearFireworks.csproj'), '-c', 'Release', '-p:DeployToGame=true', '--nologo')
if (-not [string]::IsNullOrWhiteSpace($SailwindDir)) { $buildArgs += "-p:GameDir=$SailwindDir" }
& dotnet @buildArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed ($LASTEXITCODE)" }

Write-Host "`n=== Step 3: FireworkSmoke (net46 + Solo/Bound CoopModBridge) ==="
$smokeArgs = @('run', '--project', $smokeProj, '-c', 'Release', '--nologo')
if (-not [string]::IsNullOrWhiteSpace($SailwindDir)) { $smokeArgs += "-p:GameDir=$SailwindDir" }
& dotnet @smokeArgs
if ($LASTEXITCODE -ne 0) { throw "FireworkSmoke failed ($LASTEXITCODE)" }

Write-Host "`n=== Step 4: Package Archives ==="
& pwsh -NoProfile -File (Join-Path $PSScriptRoot 'pack.ps1')
if ($LASTEXITCODE -ne 0) { throw "pack.ps1 failed ($LASTEXITCODE)" }

Write-Host "`nALL VERIFICATION CHECKS PASSED."
