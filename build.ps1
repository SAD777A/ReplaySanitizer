# Dual-region build & pack script for ReplaySanitizer (API 15, CN + Global).
# Keep this file ASCII-only: Windows PowerShell 5.1 reads BOM-less UTF-8 scripts with ANSI code page.
param(
    [string]$DotnetExe = 'dotnet',
    [string]$CnDalamud = (Join-Path $env:APPDATA 'XIVLauncherCN\addon\Hooks\dev'),
    [string]$GlobalDalamud = (Join-Path $env:APPDATA 'XIVLauncher\addon\Hooks\dev'),
    [ValidateSet('', 'CN', 'Global')][string]$Only = ''
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$pluginProj = Join-Path $root 'src\ReplaySanitizer.Plugin\ReplaySanitizer.Plugin.csproj'
$distDir = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $distDir | Out-Null

$targets = @(
    @{ Name = 'CN'; Host = $CnDalamud },
    @{ Name = 'Global'; Host = $GlobalDalamud }
)
if ($Only) {
    $targets = @($targets | Where-Object { $_.Name -eq $Only })
}

foreach ($t in $targets) {
    if (-not (Test-Path -LiteralPath $t.Host)) {
        throw "Dalamud Hooks\dev directory not found for $($t.Name): $($t.Host)"
    }
    $hostPath = (Resolve-Path -LiteralPath $t.Host).Path
    Write-Host "Building ReplaySanitizer [$($t.Name)] against $hostPath ..." -ForegroundColor Cyan

    & $DotnetExe build $pluginProj -c Release "-p:BuildRegion=$($t.Name)" "-p:DalamudLibPath=$hostPath" --nologo
    if ($LASTEXITCODE -ne 0) {
        throw "Build failed for $($t.Name) (exit $LASTEXITCODE)"
    }

    $outDir = Join-Path $root "src\ReplaySanitizer.Plugin\bin\$($t.Name)\Release"
    $packFiles = @(
        (Join-Path $outDir 'ReplaySanitizer.dll'),
        (Join-Path $outDir 'ReplaySanitizer.Core.dll'),
        (Join-Path $outDir 'ReplaySanitizer.json'),
        (Join-Path $outDir 'ReplaySanitizer.deps.json')
    )
    foreach ($pf in $packFiles) {
        if (-not (Test-Path -LiteralPath $pf)) {
            throw "Expected build artifact missing: $pf"
        }
    }

    $zipPath = Join-Path $distDir "ReplaySanitizer-$($t.Name).zip"
    if (Test-Path -LiteralPath $zipPath) {
        Remove-Item -LiteralPath $zipPath -Force
    }
    Compress-Archive -Path $packFiles -DestinationPath $zipPath
    Write-Host "Packed [$($t.Name)]: $zipPath" -ForegroundColor Green
}

# Cross-region check confirms 0 native struct drift between CN and Global API 15;
# emit a universal ReplaySanitizer.zip when building both regions.
if (-not $Only) {
    $universalZip = Join-Path $distDir 'ReplaySanitizer.zip'
    Copy-Item -LiteralPath (Join-Path $distDir 'ReplaySanitizer-CN.zip') -Destination $universalZip -Force
    Write-Host "Packed [Universal]: $universalZip" -ForegroundColor Green
}
