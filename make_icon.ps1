# Bot Mercati - generates src\BotMercati.Desktop\botmercati.ico (16, 32, 48, 256 px).
# Windows PowerShell 5.1, System.Drawing only. Keep this file pure ASCII (ruling P61).
# Run: powershell -NoProfile -ExecutionPolicy Bypass -File .\make_icon.ps1

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.Drawing

$path = Join-Path $PSScriptRoot 'src\BotMercati.Desktop\botmercati.ico'
$sizes = @(16, 32, 48, 256)

function New-RoundedPath([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = [single](2 * $r)
    $p.AddArc($x, $y, $d, $d, [single]180, [single]90)
    $p.AddArc([single]($x + $w - $d), $y, $d, $d, [single]270, [single]90)
    $p.AddArc([single]($x + $w - $d), [single]($y + $h - $d), $d, $d, [single]0, [single]90)
    $p.AddArc($x, [single]($y + $h - $d), $d, $d, [single]90, [single]90)
    $p.CloseFigure()
    return $p
}

function New-IconBitmap([int]$S) {
    $bmp = New-Object System.Drawing.Bitmap($S, $S, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.Clear([System.Drawing.Color]::Transparent)
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

        # Frame: gradient rounded square over the whole canvas (inset 0.5 px), radius 0.22 S
        $frame = New-RoundedPath 0.5 0.5 ($S - 1) ($S - 1) (0.22 * $S)
        $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
            (New-Object System.Drawing.PointF(0, 0)), (New-Object System.Drawing.PointF($S, $S)),
            [System.Drawing.Color]::Black, [System.Drawing.Color]::White)
        $blend = New-Object System.Drawing.Drawing2D.ColorBlend(3)
        $blend.Colors = [System.Drawing.Color[]]@(
            [System.Drawing.ColorTranslator]::FromHtml('#4f46e5'),
            [System.Drawing.ColorTranslator]::FromHtml('#9333ea'),
            [System.Drawing.ColorTranslator]::FromHtml('#22d3ee'))
        $blend.Positions = [single[]]@(0, 0.5, 1)
        $grad.InterpolationColors = $blend
        $g.FillPath($grad, $frame)
        $grad.Dispose(); $frame.Dispose()

        # Background: rounded square inset f = max(1.5, 0.07 S), radius 0.22 S - f
        $f = [Math]::Max(1.5, 0.07 * $S)
        $back = New-RoundedPath $f $f ($S - 2 * $f) ($S - 2 * $f) (0.22 * $S - $f)
        $backBrush = New-Object System.Drawing.SolidBrush([System.Drawing.ColorTranslator]::FromHtml('#050507'))
        $g.FillPath($backBrush, $back)
        $backBrush.Dispose(); $back.Dispose()

        # White candlestick glyph: three bodies 0.12 S wide; wicks 0.07 S above and below (none at 16 px)
        $white = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
        $bodyW = 0.12 * $S
        $wickW = [Math]::Max(1, 0.025 * $S)
        $wickLen = 0.07 * $S
        $candles = @(@(0.32, 0.50, 0.70), @(0.50, 0.38, 0.62), @(0.68, 0.28, 0.50))
        foreach ($c in $candles) {
            $cx = $c[0] * $S
            $top = $c[1] * $S
            $bottom = $c[2] * $S
            if ($S -ne 16) {
                $g.FillRectangle($white, [single]($cx - $wickW / 2), [single]($top - $wickLen), [single]$wickW, [single]($bottom - $top + 2 * $wickLen))
            }
            $g.FillRectangle($white, [single]($cx - $bodyW / 2), [single]$top, [single]$bodyW, [single]($bottom - $top))
        }
        $white.Dispose()

        # Cyan dot: centre (0.80, 0.20), radius max(1.5, 0.06 S)
        $dotR = [Math]::Max(1.5, 0.06 * $S)
        $cyan = New-Object System.Drawing.SolidBrush([System.Drawing.ColorTranslator]::FromHtml('#22d3ee'))
        $g.FillEllipse($cyan, [single](0.80 * $S - $dotR), [single](0.20 * $S - $dotR), [single](2 * $dotR), [single](2 * $dotR))
        $cyan.Dispose()
    }
    finally {
        $g.Dispose()
    }
    return $bmp
}

# 32-bpp DIB: BITMAPINFOHEADER (biHeight = 2 S, BI_RGB), BGRA rows bottom-up, then an all-zero AND mask
function Get-DibBytes([System.Drawing.Bitmap]$bmp) {
    $S = $bmp.Width
    $rect = New-Object System.Drawing.Rectangle(0, 0, $S, $S)
    $data = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::ReadOnly, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $stride = $data.Stride
        $pixels = New-Object byte[] ($stride * $S)
        [System.Runtime.InteropServices.Marshal]::Copy($data.Scan0, $pixels, 0, $pixels.Length)
    }
    finally {
        $bmp.UnlockBits($data)
    }
    $rowBytes = $S * 4
    $maskRow = [int]([Math]::Ceiling($S / 32.0) * 4)
    $ms = New-Object System.IO.MemoryStream
    $w = New-Object System.IO.BinaryWriter($ms)
    $w.Write([UInt32]40)                       # biSize
    $w.Write([Int32]$S)                        # biWidth
    $w.Write([Int32](2 * $S))                  # biHeight (XOR + AND)
    $w.Write([UInt16]1)                        # biPlanes
    $w.Write([UInt16]32)                       # biBitCount
    $w.Write([UInt32]0)                        # biCompression = BI_RGB
    $w.Write([UInt32]($rowBytes * $S + $maskRow * $S))   # biSizeImage
    $w.Write([Int32]0)                         # biXPelsPerMeter
    $w.Write([Int32]0)                         # biYPelsPerMeter
    $w.Write([UInt32]0)                        # biClrUsed
    $w.Write([UInt32]0)                        # biClrImportant
    for ($y = $S - 1; $y -ge 0; $y--) {
        $w.Write($pixels, $y * $stride, $rowBytes)
    }
    $w.Write((New-Object byte[] ($maskRow * $S)))
    $w.Flush()
    $bytes = $ms.ToArray()
    $w.Dispose()
    return ,$bytes
}

function Get-PngBytes([System.Drawing.Bitmap]$bmp) {
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bytes = $ms.ToArray()
    $ms.Dispose()
    return ,$bytes
}

$images = New-Object System.Collections.Generic.List[byte[]]
foreach ($S in $sizes) {
    $bmp = New-IconBitmap $S
    try {
        if ($S -eq 256) { $images.Add((Get-PngBytes $bmp)) } else { $images.Add((Get-DibBytes $bmp)) }
    }
    finally {
        $bmp.Dispose()
    }
}

# ICONDIR + four ICONDIRENTRY (16 bytes each) in the order 16, 32, 48, 256, then the images
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter($out)
$w.Write([UInt16]0)                            # reserved
$w.Write([UInt16]1)                            # type: icon
$w.Write([UInt16]$sizes.Count)                 # count
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $S = $sizes[$i]
    $dim = if ($S -ge 256) { 0 } else { $S }
    $w.Write([byte]$dim)                       # width (0 = 256)
    $w.Write([byte]$dim)                       # height (0 = 256)
    $w.Write([byte]0)                          # colorCount
    $w.Write([byte]0)                          # reserved
    $w.Write([UInt16]1)                        # planes
    $w.Write([UInt16]32)                       # bitCount
    $w.Write([UInt32]$images[$i].Length)       # bytesInRes
    $w.Write([UInt32]$offset)                  # imageOffset
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Flush()
[System.IO.File]::WriteAllBytes($path, $out.ToArray())
$w.Dispose()

$check = [System.Drawing.Icon]::new($path, 16, 16)
$check.Dispose()
Write-Output "Icona creata: $path"
