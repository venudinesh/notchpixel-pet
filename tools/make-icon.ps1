# Generates src\app.ico from wwwroot\icon.png.
#
# The exe ships no icon resource otherwise, which makes the tray fall back to
# the generic Windows application icon and gives the window a blank taskbar
# entry. The ICO carries 16/24/32/48/64/128 px frames as PNG payloads, which
# Vista and later read natively.
#
#     powershell -File tools\make-icon.ps1

[CmdletBinding()]
param(
    [string]$Source,
    [string]$Target
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing

# $PSScriptRoot is not populated inside param defaults on Windows PowerShell 5.1.
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $Source) { $Source = Join-Path $here '..\wwwroot\icon.png' }
if (-not $Target) { $Target = Join-Path $here '..\src\app.ico' }

$sizes = 16, 24, 32, 48, 64, 128
$srcImage = [System.Drawing.Image]::FromFile((Resolve-Path $Source))
$frames = @()

foreach ($size in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.DrawImage($srcImage, 0, 0, $size, $size)
    $g.Dispose()

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()

    $frames += , @{ size = $size; bytes = $ms.ToArray() }
    $ms.Dispose()
}

$srcImage.Dispose()

$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out

# ICONDIR
$w.Write([UInt16]0)             # reserved
$w.Write([UInt16]1)             # type: icon
$w.Write([UInt16]$frames.Count) # image count

# ICONDIRENTRY per frame, 16 bytes each
$offset = 6 + (16 * $frames.Count)
foreach ($f in $frames) {
    $dim = if ($f.size -ge 256) { 0 } else { $f.size }
    $w.Write([Byte]$dim)        # width
    $w.Write([Byte]$dim)        # height
    $w.Write([Byte]0)           # palette colours
    $w.Write([Byte]0)           # reserved
    $w.Write([UInt16]1)         # colour planes
    $w.Write([UInt16]32)        # bits per pixel
    $w.Write([UInt32]$f.bytes.Length)
    $w.Write([UInt32]$offset)
    $offset += $f.bytes.Length
}

foreach ($f in $frames) { $w.Write($f.bytes) }

$w.Flush()
[System.IO.File]::WriteAllBytes($Target, $out.ToArray())
$w.Dispose()
$out.Dispose()

$written = Get-Item $Target
Write-Host ("wrote {0} - {1} frames, {2} bytes" -f $written.FullName, $frames.Count, $written.Length)

