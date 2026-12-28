#Requires -Version 5.1
<#
.SYNOPSIS
  Generates the images of the classic MSI installer dialogs (WixUI) from the Setplecs brand.

.DESCRIPTION
  - banner.bmp (493×58): top strip of the inner dialogs. WixUI writes the title and the description in black
    over the left side, so the background is light and the brand goes on the right.
  - dialog.bmp (493×312): background of the welcome and final dialogs. WixUI writes the text from x≈180,
    so the brand takes the dark strip on the left (164 px) and the rest stays light.
  Run by hand when the brand changes; the resulting images are kept in the repository.
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
$brand = Join-Path $root 'src\Setplecs.App\Assets\brand'

$orange = [System.Drawing.Color]::FromArgb(0xE5, 0x4B, 0x2E)
$dark = [System.Drawing.Color]::FromArgb(0x17, 0x18, 0x1A)
$dark2 = [System.Drawing.Color]::FromArgb(0x22, 0x24, 0x27)
$light = [System.Drawing.Color]::White
$gray = [System.Drawing.Color]::FromArgb(0x9A, 0x9C, 0xA0)

function New-Canvas([int]$w, [int]$h) {
    $bmp = New-Object System.Drawing.Bitmap $w, $h, ([System.Drawing.Imaging.PixelFormat]::Format24bppRgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.InterpolationMode = 'HighQualityBicubic'; $g.PixelOffsetMode = 'HighQuality'
    $g.TextRenderingHint = 'AntiAliasGridFit'
    return $bmp, $g
}
function Add-Image([System.Drawing.Graphics]$g, [string]$file, [float]$x, [float]$y, [float]$width) {
    $img = [System.Drawing.Image]::FromFile((Join-Path $brand $file))
    $height = $width * $img.Height / $img.Width
    $g.DrawImage($img, $x, $y, $width, $height)
    $img.Dispose()
    return $height
}

# --- dialog.bmp ---------------------------------------------------------------------------------------------
$bmp, $g = New-Canvas 493 312
$g.Clear($light)
$panel = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.Point]::new(0, 0)), ([System.Drawing.Point]::new(0, 312)), $dark2, $dark
$g.FillRectangle($panel, 0, 0, 164, 312)
# Faint diagonals, an echo of the stroke of the "S".
$faint = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(22, $orange))
$g.FillPolygon($faint, [System.Drawing.PointF[]]@([System.Drawing.PointF]::new(-20, 250), [System.Drawing.PointF]::new(164, 160), [System.Drawing.PointF]::new(164, 205), [System.Drawing.PointF]::new(-20, 295)))
$g.FillPolygon($faint, [System.Drawing.PointF[]]@([System.Drawing.PointF]::new(-20, 300), [System.Drawing.PointF]::new(164, 215), [System.Drawing.PointF]::new(164, 232), [System.Drawing.PointF]::new(-20, 317)))
$h = Add-Image $g 'symbol.png' 47 74 70
$sf = New-Object System.Drawing.StringFormat; $sf.Alignment = 'Center'
$title = New-Object System.Drawing.Font 'Segoe UI Semibold', 17, ([System.Drawing.FontStyle]::Regular), ([System.Drawing.GraphicsUnit]::Pixel)
$g.DrawString('Setplecs', $title, (New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(0xF2, 0xEE, 0xE8))), [System.Drawing.RectangleF]::new(0, 74 + $h + 16, 164, 26), $sf)
$f = New-Object System.Drawing.Font 'Segoe UI', 10, ([System.Drawing.FontStyle]::Regular), ([System.Drawing.GraphicsUnit]::Pixel)
$g.DrawString('SSH  ·  SFTP  ·  RDP', $f, (New-Object System.Drawing.SolidBrush $gray), [System.Drawing.RectangleF]::new(0, 74 + $h + 44, 164, 16), $sf)
$g.FillRectangle((New-Object System.Drawing.SolidBrush $orange), 0, 308, 164, 4)
$g.Dispose(); $bmp.Save((Join-Path $PSScriptRoot 'dialog.bmp'), [System.Drawing.Imaging.ImageFormat]::Bmp); $bmp.Dispose()

# --- banner.bmp ----------------------------------------------------------------------------------------------
$bmp, $g = New-Canvas 493 58
$g.Clear($light)
$background = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.Point]::new(360, 0)), ([System.Drawing.Point]::new(493, 0)), $light, ([System.Drawing.Color]::FromArgb(0xFB, 0xEE, 0xEA))
$g.FillRectangle($background, 360, 0, 133, 58)
$null = Add-Image $g 'symbol.png' 436 12 39
$g.FillRectangle((New-Object System.Drawing.SolidBrush $orange), 0, 55, 493, 3)
$g.Dispose(); $bmp.Save((Join-Path $PSScriptRoot 'banner.bmp'), [System.Drawing.Imaging.ImageFormat]::Bmp); $bmp.Dispose()

Get-ChildItem $PSScriptRoot -Filter *.bmp | Select-Object Name, Length
