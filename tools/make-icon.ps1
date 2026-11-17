# Generates DiskUsage.ico: a mini treemap in the app's palette on a dark rounded square.
# Every size is drawn natively (no downscaling) so small icons stay crisp.
# Usage: powershell -ExecutionPolicy Bypass -File tools\make-icon.ps1 [-Preview preview.png]
param([string]$Out = (Join-Path (Split-Path $PSScriptRoot) 'DiskUsage.ico'), [string]$Preview)

Add-Type -AssemblyName System.Drawing
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256

function New-RoundRect([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

function Draw-Icon([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'Half'
    $g.Clear([System.Drawing.Color]::Transparent)

    # Background: dark slate rounded square
    $radius = [Math]::Max(2, $s * 0.18)
    $bg = New-RoundRect 0 0 $s $s $radius
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.Point 0, 0), (New-Object System.Drawing.Point 0, $s), ([System.Drawing.Color]::FromArgb(55, 71, 79)), ([System.Drawing.Color]::FromArgb(33, 43, 48))
    $g.FillPath($bgBrush, $bg)

    # Inner treemap area, snapped to whole pixels
    $pad = [Math]::Max(2, [int][Math]::Round($s * 0.14))
    $gap = [Math]::Max(1, [int][Math]::Round($s / 40))
    $areaLeft = $pad; $areaTop = $pad
    $areaW = $s - 2 * $pad; $areaH = $s - 2 * $pad
    function X([double]$f) { [int][Math]::Round($areaLeft + $areaW * $f) }
    function Y([double]$f) { [int][Math]::Round($areaTop + $areaH * $f) }

    $blue   = [System.Drawing.Color]::FromArgb(66, 133, 244)
    $red    = [System.Drawing.Color]::FromArgb(219, 68, 55)
    $yellow = [System.Drawing.Color]::FromArgb(244, 180, 0)
    $green  = [System.Drawing.Color]::FromArgb(15, 157, 88)
    $purple = [System.Drawing.Color]::FromArgb(171, 71, 188)

    # Squarified-looking layout: big tile left, smaller ones on the right
    $tiles = @(
        @{ c = $blue;   x0 = 0;    y0 = 0;   x1 = 0.56; y1 = 1 },
        @{ c = $red;    x0 = 0.56; y0 = 0;   x1 = 1;    y1 = 0.5 },
        @{ c = $yellow; x0 = 0.56; y0 = 0.5; x1 = 0.80; y1 = 1 }
    )
    if ($s -ge 24) {
        $tiles += @{ c = $green;  x0 = 0.80; y0 = 0.5;  x1 = 1; y1 = 0.75 }
        $tiles += @{ c = $purple; x0 = 0.80; y0 = 0.75; x1 = 1; y1 = 1 }
    } else {
        $tiles += @{ c = $green;  x0 = 0.80; y0 = 0.5;  x1 = 1; y1 = 1 }
    }

    $g.SmoothingMode = 'None'
    foreach ($tile in $tiles) {
        $x0 = (X $tile.x0); $y0 = (Y $tile.y0); $x1 = (X $tile.x1); $y1 = (Y $tile.y1)
        if ($tile.x0 -gt 0) { $x0 += $gap }
        if ($tile.y0 -gt 0) { $y0 += $gap }
        $tw = $x1 - $x0; $th = $y1 - $y0
        if ($tw -le 0 -or $th -le 0) { continue }
        $rect = New-Object System.Drawing.Rectangle $x0, $y0, $tw, $th
        # Cushion-like shading: lighter top-left, darker bottom-right (same idea as the app's treemap)
        $col = $tile.c
        $light = [System.Drawing.Color]::FromArgb([Math]::Min(255, $col.R + 50), [Math]::Min(255, $col.G + 50), [Math]::Min(255, $col.B + 50))
        $dark  = [System.Drawing.Color]::FromArgb([int]($col.R * 0.72), [int]($col.G * 0.72), [int]($col.B * 0.72))
        $br = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.Rectangle ($x0 - 1), ($y0 - 1), ($tw + 2), ($th + 2)), $light, $dark, 45.0
        $g.FillRectangle($br, $rect)
        $br.Dispose()
    }

    $g.Dispose(); $bgBrush.Dispose(); $bg.Dispose()
    return $bmp
}

# 32-bit DIB frame (BITMAPINFOHEADER + bottom-up BGRA rows + empty AND mask).
# Used for sizes below 256: System.Drawing.Icon in .NET Framework cannot read small PNG frames.
function ConvertTo-IcoDib([System.Drawing.Bitmap]$bmp) {
    $s = $bmp.Width
    $ms = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter $ms
    $w.Write([UInt32]40); $w.Write([Int32]$s); $w.Write([Int32]($s * 2))   # height covers XOR + AND
    $w.Write([UInt16]1); $w.Write([UInt16]32); $w.Write([UInt32]0)
    $w.Write([UInt32]0); $w.Write([Int32]0); $w.Write([Int32]0); $w.Write([UInt32]0); $w.Write([UInt32]0)
    for ($y = $s - 1; $y -ge 0; $y--) {
        for ($x = 0; $x -lt $s; $x++) {
            $px = $bmp.GetPixel($x, $y)
            $w.Write([byte]$px.B); $w.Write([byte]$px.G); $w.Write([byte]$px.R); $w.Write([byte]$px.A)
        }
    }
    $maskRow = [int]([Math]::Ceiling($s / 32.0) * 4)
    $w.Write((New-Object byte[] ($maskRow * $s)))   # all zero: transparency comes from alpha
    $w.Flush()
    return $ms.ToArray()
}

$images = foreach ($s in $sizes) {
    $bmp = Draw-Icon $s
    if ($s -ge 256) {
        # 256 px as PNG (Windows Vista+), otherwise the file gets large
        $ms = New-Object System.IO.MemoryStream
        $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
        $data = $ms.ToArray()
    } else {
        $data = ConvertTo-IcoDib $bmp
    }
    if ($Preview -and $s -eq 256) { $bmp.Save($Preview, [System.Drawing.Imaging.ImageFormat]::Png) }
    $bmp.Dispose()
    , @($s, $data)
}

$fs = [System.IO.File]::Create($Out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0); $bw.Write([UInt16]1); $bw.Write([UInt16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($img in $images) {
    $s = $img[0]; $data = $img[1]
    $dim = if ($s -ge 256) { 0 } else { $s }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([UInt16]1); $bw.Write([UInt16]32)
    $bw.Write([UInt32]$data.Length); $bw.Write([UInt32]$offset)
    $offset += $data.Length
}
foreach ($img in $images) { $bw.Write([byte[]]$img[1]) }
$bw.Close()
"OK: $Out ($($images.Count) sizes)"
