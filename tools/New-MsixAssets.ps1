# Renders the MSIX manifest images from assets/app.png.
# One source image keeps the store tile, taskbar logo and splash screen consistent.
param(
    [string]$SourceImage = (Join-Path (Split-Path -Parent $PSScriptRoot) 'assets\app.png'),
    [string]$OutDir = (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\OpenStore.App\Images')
)

Add-Type -AssemblyName System.Drawing

$logoPath = (Resolve-Path -LiteralPath $SourceImage).Path
if (-not (Test-Path -LiteralPath $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }

function Save-Tile([string]$fileName, [int]$width, [int]$height, [int]$logoSize, [double]$centerY = 0.5) {
    $art = [System.Drawing.Image]::FromFile($logoPath)
    try {
        $canvas = New-Object System.Drawing.Bitmap($width, $height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        try {
            $g = [System.Drawing.Graphics]::FromImage($canvas)
            try {
                $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
                $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                $g.Clear([System.Drawing.Color]::Transparent)
                $x = [int](($width - $logoSize) / 2)
                $y = [int](($height - $logoSize) * $centerY)
                $rect = New-Object System.Drawing.Rectangle($x, $y, $logoSize, $logoSize)
                $g.DrawImage($art, $rect)
            }
            finally { $g.Dispose() }
            $canvas.Save((Join-Path $OutDir $fileName), [System.Drawing.Imaging.ImageFormat]::Png)
        }
        finally { $canvas.Dispose() }
    }
    finally { $art.Dispose() }
    Write-Output "  $fileName ($width x $height)"
}

Write-Output "Writing MSIX images to $OutDir"
Save-Tile -fileName 'Square44x44Logo.png' -width 44 -height 44 -logoSize 44
Save-Tile -fileName 'Square150x150Logo.png' -width 150 -height 150 -logoSize 150
Save-Tile -fileName 'Square310x310Logo.png' -width 310 -height 310 -logoSize 310
Save-Tile -fileName 'StoreLogo.png' -width 50 -height 50 -logoSize 50
Save-Tile -fileName 'Wide310x150Logo.png' -width 310 -height 150 -logoSize 150
Save-Tile -fileName 'SplashScreen.png' -width 620 -height 300 -logoSize 220
Write-Output 'Done.'
