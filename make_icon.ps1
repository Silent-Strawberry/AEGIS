# AEGIS - genera assets\aegis.ico (16, 32, 48, 256 px) nello stesso stile dell'icona di BotMercati:
# cornice con gradiente indaco -> viola -> ciano, fondo quasi nero, glifo bianco (qui la "A" di AEGIS)
# e puntino ciano in alto a destra. Windows PowerShell 5.1, solo System.Drawing. File solo ASCII.
# Uso: powershell -NoProfile -ExecutionPolicy Bypass -File .\make_icon.ps1

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.Drawing

$dir = Join-Path $PSScriptRoot 'assets'
New-Item -ItemType Directory -Force $dir | Out-Null
$path = Join-Path $dir 'aegis.ico'
$preview = Join-Path $dir 'aegis_256.png'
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

function P([double]$x, [double]$y, [int]$S) {
    return New-Object System.Drawing.PointF([single]($x * $S), [single]($y * $S))
}

function New-IconBitmap([int]$S) {
    $bmp = New-Object System.Drawing.Bitmap($S, $S, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.Clear([System.Drawing.Color]::Transparent)
        $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality

        # Cornice: quadrato arrotondato con gradiente (stesso di BotMercati), raggio 0.22 S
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

        # Fondo: quadrato arrotondato interno, quasi nero
        $f = [Math]::Max(1.5, 0.07 * $S)
        $back = New-RoundedPath $f $f ($S - 2 * $f) ($S - 2 * $f) (0.22 * $S - $f)
        $backBrush = New-Object System.Drawing.SolidBrush([System.Drawing.ColorTranslator]::FromHtml('#050507'))
        $g.FillPath($backBrush, $back)
        $backBrush.Dispose(); $back.Dispose()

        # "A" bianca geometrica: due aste diagonali piene e una traversa (piu' spesse a 16 px)
        $white = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
        $t = if ($S -le 16) { 0.17 } elseif ($S -le 32) { 0.15 } else { 0.13 }   # spessore aste
        $top = 0.20; $bot = 0.80; $cx = 0.47; $half = 0.27                       # apice e base
        $c = $t * 0.62                                                           # mezza larghezza dell'apice piatto
        # asta sinistra e asta destra condividono lo stesso apice pieno
        $left = [System.Drawing.PointF[]]@(
            (P ($cx - $c) $top $S), (P ($cx + $c) $top $S),
            (P ($cx - $half + $t) $bot $S), (P ($cx - $half) $bot $S))
        $right = [System.Drawing.PointF[]]@(
            (P ($cx - $c) $top $S), (P ($cx + $c) $top $S),
            (P ($cx + $half) $bot $S), (P ($cx + $half - $t) $bot $S))
        $g.FillPolygon($white, $left)
        $g.FillPolygon($white, $right)
        # traversa
        $barY = 0.58; $barH = [Math]::Max(0.09, $t * 0.75)
        $barHalf = $half * ((($barY + $barH / 2) - $top) / ($bot - $top))
        $g.FillRectangle($white, [single](($cx - $barHalf + $t * 0.3) * $S), [single]($barY * $S),
            [single](2 * ($barHalf - $t * 0.3) * $S), [single]($barH * $S))
        $white.Dispose()

        # Puntino ciano in alto a destra, come in BotMercati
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

# DIB 32 bpp: BITMAPINFOHEADER (biHeight = 2 S), righe BGRA dal basso, poi maschera AND a zero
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
    $w.Write([UInt32]40); $w.Write([Int32]$S); $w.Write([Int32](2 * $S))
    $w.Write([UInt16]1); $w.Write([UInt16]32); $w.Write([UInt32]0)
    $w.Write([UInt32]($rowBytes * $S + $maskRow * $S))
    $w.Write([Int32]0); $w.Write([Int32]0); $w.Write([UInt32]0); $w.Write([UInt32]0)
    for ($y = $S - 1; $y -ge 0; $y--) { $w.Write($pixels, $y * $stride, $rowBytes) }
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
        if ($S -eq 256) {
            $images.Add((Get-PngBytes $bmp))
            $bmp.Save($preview, [System.Drawing.Imaging.ImageFormat]::Png)
        } else {
            $images.Add((Get-DibBytes $bmp))
        }
    }
    finally {
        $bmp.Dispose()
    }
}

$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter($out)
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $S = $sizes[$i]
    $dim = if ($S -ge 256) { 0 } else { $S }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([UInt16]1); $w.Write([UInt16]32)
    $w.Write([UInt32]$images[$i].Length); $w.Write([UInt32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Flush()
[System.IO.File]::WriteAllBytes($path, $out.ToArray())
$w.Dispose()

$check = [System.Drawing.Icon]::new($path, 16, 16)
$check.Dispose()
Write-Output "Icona creata: $path"
