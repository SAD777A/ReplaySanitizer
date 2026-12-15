# Single delivery verification gate for ReplaySanitizer (L1-L4).
# Keep this file ASCII-only: Windows PowerShell 5.1 reads BOM-less UTF-8 scripts with ANSI code page.
#   L1 Unit tests: Python reference suite + C# Core xUnit suite (incl. cross-language byte parity)
#   L2 Dual-region build & pack (CN + Global) via build.ps1
#   L3 Offline load check + CN/Global native layout check (global loadcheck)
#   L4 Static safety & hygiene check (global check-plugin-safety.ps1)
param(
    [switch]$SkipTests,
    [switch]$SkipPythonTests,
    [switch]$SkipLoadCheck,
    [switch]$StrictNative,
    [switch]$StrictSafety,
    [ValidateSet('', 'CN', 'Global')][string]$Only = '',
    [string]$DotnetExe = 'dotnet',
    [string]$PythonExe = 'python',
    [int]$MaxDocLines = 300
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$skillDir = Join-Path $env:USERPROFILE '.gemini\config\skills\ffxiv-dalamud-plugin-dev\scripts'
$loadcheck = Join-Path $skillDir 'loadcheck\loadcheck.csproj'
$safety = Join-Path $skillDir 'check-plugin-safety.ps1'
$csTests = Join-Path $root 'tests\ReplaySanitizer.Core.Tests\ReplaySanitizer.Core.Tests.csproj'

$results = New-Object System.Collections.Generic.List[string]
$watch = [System.Diagnostics.Stopwatch]::StartNew()

function Write-Stage([string]$name) {
    Write-Host ''
    Write-Host "=== $name ===" -ForegroundColor Cyan
}

function Fail-Gate([string]$name, [string]$detail) {
    Write-Host ''
    Write-Host "=== VERIFY FAIL: $name ===" -ForegroundColor Red
    if ($detail) { Write-Host $detail -ForegroundColor Red }
    foreach ($r in $results) { Write-Host "  $r" }
    exit 1
}

function Pass-Gate([string]$name, [System.Diagnostics.Stopwatch]$sw) {
    $results.Add(('[PASS] {0} ({1:n1}s)' -f $name, $sw.Elapsed.TotalSeconds))
}

# L1
if ($SkipTests) {
    $results.Add('[SKIP] L1 tests (-SkipTests)')
}
else {
    if (-not $SkipPythonTests) {
        Write-Stage 'L1a Python reference tests'
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        Push-Location $root
        try {
            & $PythonExe -m unittest discover -s tests -v
            if ($LASTEXITCODE -ne 0) { Fail-Gate 'L1a Python tests' "python unittest exited with $LASTEXITCODE" }
        }
        finally {
            Pop-Location
        }
        Pass-Gate 'L1a Python reference tests' $sw
    }

    Write-Stage 'L1b C# Core tests & Python/C# byte parity'
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    & $DotnetExe test $csTests -c Release --nologo
    if ($LASTEXITCODE -ne 0) { Fail-Gate 'L1b C# Core tests' "dotnet test exited with $LASTEXITCODE" }
    Pass-Gate 'L1b C# Core tests + byte parity' $sw
}

# L2
Write-Stage 'L2 Dual-region build & pack'
$sw = [System.Diagnostics.Stopwatch]::StartNew()
try {
    if ($Only) { & (Join-Path $root 'build.ps1') -DotnetExe $DotnetExe -Only $Only }
    else { & (Join-Path $root 'build.ps1') -DotnetExe $DotnetExe }
}
catch {
    Fail-Gate 'L2 build' $_.Exception.Message
}
$l2Name = if ($Only) { "L2 build ($Only)" } else { 'L2 build (CN + Global + zips)' }
Pass-Gate $l2Name $sw

# L3
if ($SkipLoadCheck) {
    $results.Add('[SKIP] L3 loadcheck (-SkipLoadCheck)')
}
elseif (-not (Test-Path -LiteralPath $loadcheck)) {
    Write-Stage 'L3 Offline loadcheck & native drift'
    Write-Host "[SKIP] Optional loadcheck tool not found on this machine: $loadcheck" -ForegroundColor Yellow
    $results.Add('[SKIP] L3 loadcheck (tool not installed locally)')
}
else {
    Write-Stage 'L3 Offline loadcheck & native drift'
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $cnDll = Join-Path $root 'src\ReplaySanitizer.Plugin\bin\CN\Release\ReplaySanitizer.dll'
    $globalDll = Join-Path $root 'src\ReplaySanitizer.Plugin\bin\Global\Release\ReplaySanitizer.dll'
    $lcArgs = @('run', '--project', $loadcheck, '-c', 'Release', '--', '--check-native')
    if ($Only -eq 'CN') {
        $lcArgs += @('--cn-dll', $cnDll, '--only', 'CN', '--allow-single')
    }
    elseif ($Only -eq 'Global') {
        $lcArgs += @('--global-dll', $globalDll, '--only', 'Global', '--allow-single')
    }
    else {
        $lcArgs += @('--cn-dll', $cnDll, '--global-dll', $globalDll)
    }
    if ($StrictNative) { $lcArgs += '--strict-native' }
    & $DotnetExe @lcArgs
    if ($LASTEXITCODE -ne 0) { Fail-Gate 'L3 loadcheck' "loadcheck exited with $LASTEXITCODE" }
    Pass-Gate 'L3 offline loadcheck (--check-native)' $sw
}

# L4
Write-Stage 'L4 Static safety & hygiene'
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$scripts = @(Get-ChildItem -Path $root -Filter '*.ps1' -File)
foreach ($s in $scripts) {
    $bytes = [System.IO.File]::ReadAllBytes($s.FullName)
    for ($i = 0; $i -lt $bytes.Length; $i++) {
        if ($bytes[$i] -gt 127) {
            Fail-Gate 'L4 ASCII check' "$($s.FullName) has non-ASCII byte at offset $i"
        }
    }
}
Write-Host "[OK]   $($scripts.Count) root PowerShell script(s) are pure ASCII"
if (Test-Path -LiteralPath $safety) {
    $safetyArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $safety, '-ProjectRoot', $root, '-MaxDocLines', "$MaxDocLines")
    if ($StrictSafety) { $safetyArgs += '-Strict' }
    & powershell @safetyArgs
    if ($LASTEXITCODE -ne 0) { Fail-Gate 'L4 safety check' "check-plugin-safety exited with $LASTEXITCODE" }
    Pass-Gate 'L4 static safety & hygiene' $sw
}
else {
    Write-Host "[SKIP] Optional check-plugin-safety.ps1 not found on this machine: $safety" -ForegroundColor Yellow
    Pass-Gate 'L4 root script ASCII check (external safety script skipped)' $sw
}

Write-Host ''
Write-Host '========================================' -ForegroundColor Green
Write-Host '=== VERIFY PASS ===' -ForegroundColor Green
foreach ($r in $results) { Write-Host "  $r" -ForegroundColor Green }
Write-Host ('  total {0:n1}s' -f $watch.Elapsed.TotalSeconds) -ForegroundColor Green
Write-Host '========================================' -ForegroundColor Green
exit 0
