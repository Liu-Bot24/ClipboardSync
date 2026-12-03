# Builds the Windows release assets: a portable zip and a per-user installer.
# Output: windows-native\out\package\ClipboardSync-windows-x64.zip and ClipboardSync-windows-x64-setup.exe
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$nativeRoot = Split-Path -Parent $PSScriptRoot
$repoRoot = Split-Path -Parent $nativeRoot
$version = (Get-Content -LiteralPath (Join-Path $repoRoot 'package.json') -Raw | ConvertFrom-Json).version

& (Join-Path $nativeRoot 'build.ps1')
$exe = Join-Path $nativeRoot 'release\ClipboardSync.exe'
$fileVersion = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
if ($fileVersion -ne $version) {
    throw "ClipboardSync.exe reports version $fileVersion but package.json says $version"
}

$iscc = $env:CLIPBOARD_SYNC_ISCC
if (-not $iscc) {
    $iscc = @(
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
        (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (-not $iscc) { throw 'Inno Setup 6 (ISCC.exe) not found. Install it or set CLIPBOARD_SYNC_ISCC.' }

$outDir = Join-Path $nativeRoot 'out\package'
$payload = Join-Path $outDir 'ClipboardSync'
if (Test-Path -LiteralPath $outDir) { Remove-Item -LiteralPath $outDir -Recurse -Force }
New-Item -ItemType Directory -Path $payload -Force | Out-Null
Copy-Item -LiteralPath $exe -Destination $payload
Copy-Item -LiteralPath (Join-Path $repoRoot 'LICENSE') -Destination (Join-Path $payload 'LICENSE.txt')

# Inno Setup cannot embed the 3 MB single-image app icon, so give the installer a small multi-size one.
Add-Type -AssemblyName System.Drawing
$setupIcon = Join-Path $outDir 'setup.ico'
$source = [System.Drawing.Image]::FromFile((Join-Path $repoRoot 'assets\app-icon.png'))
try {
    $images = foreach ($size in 16, 24, 32, 48, 256) {
        $bitmap = New-Object System.Drawing.Bitmap $size, $size
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
        $graphics.DrawImage($source, 0, 0, $size, $size)
        $graphics.Dispose()
        $stream = New-Object System.IO.MemoryStream
        $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
        $bitmap.Dispose()
        [pscustomobject]@{ Size = $size; Bytes = $stream.ToArray() }
    }
} finally { $source.Dispose() }
$writer = New-Object System.IO.BinaryWriter ([System.IO.File]::Create($setupIcon))
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$images.Count)
    $offset = 6 + 16 * $images.Count
    foreach ($image in $images) {
        $dim = if ($image.Size -ge 256) { 0 } else { $image.Size }
        $writer.Write([byte]$dim); $writer.Write([byte]$dim); $writer.Write([byte]0); $writer.Write([byte]0)
        $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([uint32]$image.Bytes.Length); $writer.Write([uint32]$offset)
        $offset += $image.Bytes.Length
    }
    foreach ($image in $images) { $writer.Write($image.Bytes) }
} finally { $writer.Dispose() }

$zip = Join-Path $outDir 'ClipboardSync-windows-x64.zip'
Compress-Archive -LiteralPath $payload -DestinationPath $zip -CompressionLevel Optimal

& $iscc /Q "/DAppVersion=$version" "/DPayloadDir=$payload" "/DOutputDirPath=$outDir" "/DSetupIcon=$setupIcon" (Join-Path $PSScriptRoot 'ClipboardSync.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE" }
Remove-Item -LiteralPath $setupIcon

Get-ChildItem -LiteralPath $outDir -File | ForEach-Object {
    '{0}  {1:N1} MB  {2}' -f $_.Name, ($_.Length / 1MB), (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
}
