# Generates the MSIX tile/splash PNG assets for HantekDso.App from the 256x256 app icon.
# Usage (from repository root):
#   pwsh -File tools/store/Generate-StoreAssets.ps1
param(
    [string]$SourceIcon = (Join-Path $PSScriptRoot '..\..\src\HantekDso.App\Assets\app.png'),
    [string]$AssetsDir = (Join-Path $PSScriptRoot '..\..\src\HantekDso.App\Assets'),
    [string]$StoreListingDir = (Join-Path $PSScriptRoot '..\..\docs\images')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$source = [System.Drawing.Image]::FromFile((Resolve-Path $SourceIcon))
try {
    function New-SquareImage {
        param([int]$Size, [string]$Path)
        $bmp = New-Object System.Drawing.Bitmap $Size, $Size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try {
            $g.Clear([System.Drawing.Color]::Transparent)
            $g.CompositingMode = [System.Drawing.Drawing2D.CompositingMode]::SourceOver
            $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
            $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
            $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $g.DrawImage($source, 0, 0, $Size, $Size)
        }
        finally {
            $g.Dispose()
        }
        $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
    }

    function New-WideTile {
        param([int]$Width, [int]$Height, [string]$Path)
        $scale = $Width / 310.0
        $bmp = New-Object System.Drawing.Bitmap $Width, $Height, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try {
            $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
            $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
            $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
            $g.TextRenderingHint = [System.Drawing.Text.TextRenderingHint]::AntiAliasGridFit

            $rect = New-Object System.Drawing.Rectangle 0, 0, $Width, $Height
            $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect,
                ([System.Drawing.Color]::FromArgb(255, 9, 24, 43)),
                ([System.Drawing.Color]::FromArgb(255, 13, 52, 82)),
                ([System.Drawing.Drawing2D.LinearGradientMode]::ForwardDiagonal)
            $g.FillRectangle($bg, $rect)
            $bg.Dispose()

            $iconSize = [int][math]::Round(112 * $scale)
            $iconX = [int][math]::Round(22 * $scale)
            $iconY = [int][math]::Round(($Height - $iconSize) / 2)
            $g.DrawImage($source, $iconX, $iconY, $iconSize, $iconSize)

            $titleFont = New-Object System.Drawing.Font 'Segoe UI', ([single](26 * $scale)), ([System.Drawing.FontStyle]::Bold), ([System.Drawing.GraphicsUnit]::Pixel)
            $subFont = New-Object System.Drawing.Font 'Segoe UI', ([single](13 * $scale)), ([System.Drawing.FontStyle]::Regular), ([System.Drawing.GraphicsUnit]::Pixel)
            $titleBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 244, 249, 255))
            $subBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 103, 196, 255))
            $textX = [single](150 * $scale)
            $g.DrawString('DSO5000', $titleFont, $titleBrush, $textX, [single](44 * $scale))
            $g.DrawString('Scope Workbench', $subFont, $subBrush, $textX, [single](82 * $scale))
            $titleFont.Dispose(); $subFont.Dispose(); $titleBrush.Dispose(); $subBrush.Dispose()
        }
        finally {
            $g.Dispose()
        }
        $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
    }

    function New-SplashImage {
        param([string]$Path)
        $bmp = New-Object System.Drawing.Bitmap 620, 300, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try {
            $g.Clear([System.Drawing.Color]::Transparent)
            $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
            $g.CompositingQuality = [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
            $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
            $g.DrawImage($source, (620 - 220) / 2, (300 - 220) / 2, 220, 220)
        }
        finally {
            $g.Dispose()
        }
        $bmp.Save($Path, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
    }

    $assets = (Resolve-Path $AssetsDir).Path
    New-SquareImage 44 (Join-Path $assets 'Square44x44Logo.png')
    New-SquareImage 88 (Join-Path $assets 'Square44x44Logo.scale-200.png')
    foreach ($size in 16, 24, 32, 48, 256) {
        New-SquareImage $size (Join-Path $assets "Square44x44Logo.targetsize-$size.png")
    }
    New-SquareImage 150 (Join-Path $assets 'Square150x150Logo.png')
    New-SquareImage 300 (Join-Path $assets 'Square150x150Logo.scale-200.png')
    New-SquareImage 71 (Join-Path $assets 'Square71x71Logo.png')
    New-SquareImage 310 (Join-Path $assets 'Square310x310Logo.png')
    New-SquareImage 50 (Join-Path $assets 'StoreLogo.png')
    New-WideTile 310 150 (Join-Path $assets 'Wide310x150Logo.png')
    New-WideTile 620 300 (Join-Path $assets 'Wide310x150Logo.scale-200.png')
    New-SplashImage (Join-Path $assets 'SplashScreen.png')

    $listing = (Resolve-Path $StoreListingDir).Path
    New-SquareImage 300 (Join-Path $listing 'store-logo-300.png')

    Write-Host "Generated MSIX assets in $assets"
}
finally {
    $source.Dispose()
}
