param(
    [switch]$Test,
    [switch]$Integration,
    [switch]$E2E,
    [switch]$Benchmark,
    [ValidateSet('all', 'native', 'electron')][string]$BenchmarkClient = 'all',
    [ValidateSet('png', 'mixed')][string]$BenchmarkImages = 'png'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$csc = 'C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\Roslyn\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    throw "Roslyn compiler not found at: $csc"
}

$fwDir = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$assemblyNames = @(
    'mscorlib.dll',
    'System.dll',
    'System.Core.dll',
    'System.Net.Http.dll',
    'System.Drawing.dll',
    'System.Windows.Forms.dll'
)
$references = foreach ($asm in $assemblyNames) {
    $full = Join-Path $fwDir $asm
    if (-not (Test-Path -LiteralPath $full)) {
        throw "Framework assembly missing: $full"
    }
    "/reference:$full"
}

$commonFlags = @(
    '/nologo',
    '/noconfig',
    '/nostdlib',
    '/langversion:latest',
    '/nullable:enable',
    '/optimize+',
    '/warnaserror+',
    '/platform:x64',
    '/utf8output'
)

$srcRoot = Join-Path $PSScriptRoot 'src'
$testsRoot = Join-Path $PSScriptRoot 'tests'
$releaseDir = Join-Path $PSScriptRoot 'release'
$testBinDir = Join-Path $testsRoot 'bin'

$coreSources = @(
    Get-ChildItem -LiteralPath (Join-Path $srcRoot 'Compat') -Filter '*.cs' -File
    Get-ChildItem -LiteralPath (Join-Path $srcRoot 'Core') -Filter '*.cs' -File
    Get-ChildItem -LiteralPath (Join-Path $srcRoot 'Platform') -Filter '*.cs' -File
) | Sort-Object FullName | ForEach-Object { $_.FullName }

$uiDir = Join-Path $srcRoot 'UI'
$uiSources = @(
    if (Test-Path -LiteralPath $uiDir) {
        Get-ChildItem -LiteralPath $uiDir -Filter '*.cs' -File | Sort-Object FullName | ForEach-Object { $_.FullName }
    }
)

New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
$exeOut = Join-Path $releaseDir 'ClipboardSync.exe'
$manifestPath = Join-Path $srcRoot 'app.manifest'
$trayPng = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\client\tray-icon-win.png'
$appIco = Join-Path (Split-Path -Parent $PSScriptRoot) 'assets\ClipboardSync.ico'
Write-Host "Compiling application -> $exeOut"
& $csc @commonFlags @references "/win32manifest:$manifestPath" "/win32icon:$appIco" "/resource:$trayPng,ClipboardSync.TrayIcon.png" "/resource:$appIco,ClipboardSync.AppIcon.ico" '/target:winexe' "/out:$exeOut" @coreSources @uiSources
if ($LASTEXITCODE -ne 0) {
    throw "Application compilation failed with exit code $LASTEXITCODE"
}

if ($Test -or $Integration -or $E2E -or $Benchmark) {
    New-Item -ItemType Directory -Path $testBinDir -Force | Out-Null
    $testSources = @(Get-ChildItem -LiteralPath $testsRoot -Filter '*.cs' -File | Sort-Object FullName | ForEach-Object { $_.FullName })
    if ($testSources.Count -eq 0) {
        throw "No test source files found in $testsRoot"
    }
    $testExe = Join-Path $testBinDir 'ClipboardSync.Tests.exe'
    Write-Host "Compiling test runner -> $testExe"
    & $csc @commonFlags @references '/target:exe' '/main:ClipboardSync.Tests.TestRunnerProgram' "/out:$testExe" @coreSources @uiSources @testSources
    if ($LASTEXITCODE -ne 0) {
        throw "Test compilation failed with exit code $LASTEXITCODE"
    }

}

if ($Test -or $Integration) {
    $env:CLIPBOARD_SYNC_DISABLE_AUTO_LAUNCH = '1'
    $runnerArgs = @()
    if ($Integration) {
        Write-Host "Running unit + integration tests (loopback Hub & isolated WindowStation)..."
        $runnerArgs += '--integration'
    } else {
        Write-Host "Running unit tests..."
    }
    & $testExe @runnerArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Test run failed with exit code $LASTEXITCODE"
    }
}

foreach ($mode in @(@{ Selected = $E2E; Name = 'e2e' }, @{ Selected = $Benchmark; Name = 'benchmark' })) {
    if (!$mode.Selected) { continue }
    $node = (Get-Command node.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    & $node (Join-Path $PSScriptRoot 'evaluation\qualify.mjs') $mode.Name $testExe $exeOut $BenchmarkClient $BenchmarkImages
    if ($LASTEXITCODE -ne 0) { throw "Qualification $($mode.Name) failed with exit code $LASTEXITCODE" }
}
