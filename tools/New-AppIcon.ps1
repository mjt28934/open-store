# Generates assets/app.ico - a rounded tile with a white download glyph.
# Rendering at 4x and downsampling keeps the 16/24px variants crisp.
param(
    [string]$OutFile = (Join-Path (Split-Path -Parent $PSScriptRoot) 'assets\app.ico')
)

Add-Type -AssemblyName System.Drawing

function New-RoundedPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $path = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $path.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $path.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function Render-Master([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = [float]$size
    # Tile occupies most of the canvas so it aligns with Windows icon metrics.
    $pad = $s * 0.045
    $tile = New-RoundedPath $pad $pad ($s - 2 * $pad) ($s - 2 * $pad) ($s * 0.225)

    $accent = [System.Drawing.Color]::FromArgb(255, 15, 108, 189)
    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.PointF(0, 0)),
        (New-Object System.Drawing.PointF($s, $s)),
        [System.Drawing.Color]::FromArgb(255, 26, 126, 212),
        [System.Drawing.Color]::FromArgb(255, 10, 84, 152))
    $g.FillPath($brush, $tile)

    # Subtle top highlight for depth, no glassmorphism.
    $hl = New-RoundedPath $pad ($pad * 1.2) ($s - 2 * $pad) ($s * 0.42) ($s * 0.2)
    $hlBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.RectangleF(0, 0, $s, [Math]::Max(1, $s * 0.45))),
        [System.Drawing.Color]::FromArgb(26, 255, 255, 255),
        [System.Drawing.Color]::FromArgb(0, 255, 255, 255),
        [System.Drawing.Drawing2D.LinearGradientMode]::Vertical)
    $g.FillPath($hlBrush, $hl)

    # Download glyph: rounded stem + chevron + base line.
    $white = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
    $stemW = $s * 0.115
    $stemX = ($s - $stemW) / 2
    $stemTop = $s * 0.255
    $stemH = $s * 0.245
    $stem = New-RoundedPath $stemX $stemTop $stemW $stemH ($stemW / 2)
    $g.FillPath($white, $stem)

    $arrow = New-Object System.Drawing.Drawing2D.GraphicsPath
    $cx = $s / 2
    $top = $s * 0.435
    $half = $s * 0.175
    $tip = $s * 0.635
    $arrow.AddPolygon(@(
        (New-Object System.Drawing.PointF(($cx - $half), $top)),
        (New-Object System.Drawing.PointF(($cx + $half), $top)),
        (New-Object System.Drawing.PointF($cx, $tip))
    ))
    $g.FillPath($white, $arrow)

    $baseH = $s * 0.085
    $baseW = $s * 0.46
    $base = New-RoundedPath (($s - $baseW) / 2) ($s * 0.695) $baseW $baseH ($baseH / 2)
    $g.FillPath($white, $base)

    $g.Dispose()
    return $bmp
}

$sizes = @(16, 24, 32, 48, 64, 128, 256)
$master = Render-Master 1024

# Also export a 256px PNG for the app's in-window brand mark and the MSIX manifest.
$png = New-Object System.Drawing.Bitmap(256, 256, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$pngGraphics = [System.Drawing.Graphics]::FromImage($png)
$pngGraphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
$pngGraphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
$pngGraphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
$pngGraphics.DrawImage($master, (New-Object System.Drawing.Rectangle(0, 0, 256, 256)))
$pngGraphics.Dispose()
$pngPath = Join-Path (Split-Path -Parent $OutFile) 'app.png'
$png.Save($pngPath, [System.Drawing.Imaging.ImageFormat]::Png)
$png.Dispose()

$frames = @()
foreach ($size in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.DrawImage($master, (New-Object System.Drawing.Rectangle(0, 0, $size, $size)))
    $g.Dispose()

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $frames += [pscustomobject]@{ Size = $size; Bytes = $ms.ToArray() }
    $ms.Dispose()
    $bmp.Dispose()
}
$master.Dispose()

$outDir = Split-Path -Parent $OutFile
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }

$stream = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter($stream)
$writer.Write([uint16]0)            # reserved
$writer.Write([uint16]1)            # type: icon
$writer.Write([uint16]$frames.Count)

$offset = 6 + 16 * $frames.Count
foreach ($frame in $frames) {
    $dim = if ($frame.Size -ge 256) { 0 } else { $frame.Size }
    $writer.Write([byte]$dim)        # width
    $writer.Write([byte]$dim)        # height
    $writer.Write([byte]0)           # palette
    $writer.Write([byte]0)           # reserved
    $writer.Write([uint16]1)         # color planes
    $writer.Write([uint16]32)        # bits per pixel
    $writer.Write([uint32]$frame.Bytes.Length)
    $writer.Write([uint32]$offset)
    $offset += $frame.Bytes.Length
}
foreach ($frame in $frames) { $writer.Write($frame.Bytes) }
$writer.Flush()
[System.IO.File]::WriteAllBytes($OutFile, $stream.ToArray())
$writer.Dispose(); $stream.Dispose()

Write-Output "Wrote $OutFile ($((Get-Item $OutFile).Length) bytes, $($frames.Count) frames)"
