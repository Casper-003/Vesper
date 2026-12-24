param(
    [string]$OutputDir = ''
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$svgPath = Join-Path $repoRoot 'src\Vesper.App\Assets\VesperLogo.svg'
$icoPath = Join-Path $repoRoot 'src\Vesper.App\Assets\Vesper.ico'

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot 'src\Vesper.App\Assets\Msix'
}
elseif (-not [System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path $repoRoot $OutputDir
}

if (-not (Test-Path -LiteralPath $svgPath -PathType Leaf)) {
    throw "Missing source SVG: $svgPath"
}
if (-not (Test-Path -LiteralPath $icoPath -PathType Leaf)) {
    throw "Missing source ICO: $icoPath"
}

Add-Type -AssemblyName System.Drawing

# Parse exact 13x10 hard-pixel twilight V grid from VesperLogo.svg.
[xml]$svgXml = Get-Content -LiteralPath $svgPath -Raw -Encoding UTF8
$ns = [System.Xml.XmlNamespaceManager]::new($svgXml.NameTable)
$ns.AddNamespace('svg', 'http://www.w3.org/2000/svg')
$rectNodes = $svgXml.SelectNodes('//svg:rect', $ns)
if ($rectNodes.Count -eq 0) {
    throw "No <rect> elements found in $svgPath"
}

$gridCols = 13
$gridRows = 10
$originX = 11
$originY = 38
$svgStep = 18

$cells = [System.Collections.Generic.List[pscustomobject]]::new()
foreach ($node in $rectNodes) {
    $x = [int]$node.GetAttribute('x')
    $y = [int]$node.GetAttribute('y')
    $fill = $node.GetAttribute('fill')
    $col = [int](($x - $originX) / $svgStep)
    $row = [int](($y - $originY) / $svgStep)
    if ($col -lt 0 -or $col -ge $gridCols -or $row -lt 0 -or $row -ge $gridRows) {
        throw "SVG rect ($x,$y) maps outside expected ${gridCols}x${gridRows} grid."
    }
    $color = [System.Drawing.ColorTranslator]::FromHtml($fill)
    $cells.Add([pscustomobject]@{ Col = $col; Row = $row; Color = $color })
}

# Extract exact hand-tuned transparent RGBA bitmaps from Vesper.ico (16/20/24/32/40/48/64/128/256).
function Read-IcoBitmaps([string]$Path) {
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    $count = [BitConverter]::ToUInt16($bytes, 4)
    $map = @{}
    for ($i = 0; $i -lt $count; $i++) {
        $entryOffset = 6 + ($i * 16)
        $width = if ($bytes[$entryOffset] -eq 0) { 256 } else { [int]$bytes[$entryOffset] }
        $height = if ($bytes[$entryOffset + 1] -eq 0) { 256 } else { [int]$bytes[$entryOffset + 1] }
        $size = [BitConverter]::ToUInt32($bytes, $entryOffset + 8)
        $imgOffset = [BitConverter]::ToUInt32($bytes, $entryOffset + 12)
        if ($width -ne $height) { continue }

        $isPng = ($size -ge 8 -and $bytes[$imgOffset] -eq 0x89 -and $bytes[$imgOffset + 1] -eq 0x50 -and $bytes[$imgOffset + 2] -eq 0x4E -and $bytes[$imgOffset + 3] -eq 0x47)
        if ($isPng) {
            $ms = [System.IO.MemoryStream]::new($bytes, [int]$imgOffset, [int]$size)
            try {
                $decoded = [System.Drawing.Bitmap]::new($ms)
                $copy = [System.Drawing.Bitmap]::new($decoded.Width, $decoded.Height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
                $g = [System.Drawing.Graphics]::FromImage($copy)
                try {
                    $g.CompositingMode = [System.Drawing.Drawing2D.CompositingMode]::SourceCopy
                    $g.DrawImage($decoded, 0, 0, $decoded.Width, $decoded.Height)
                }
                finally {
                    $g.Dispose()
                    $decoded.Dispose()
                }
                $map[$width] = $copy
            }
            finally {
                $ms.Dispose()
            }
        }
        else {
            $headerSize = [BitConverter]::ToInt32($bytes, [int]$imgOffset)
            $bpp = [BitConverter]::ToUInt16($bytes, [int]$imgOffset + 14)
            if ($bpp -ne 32) { continue }
            $pixelBase = [int]$imgOffset + $headerSize
            $bmp = [System.Drawing.Bitmap]::new($width, $height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
            for ($py = 0; $py -lt $height; $py++) {
                $srcRow = ($height - 1 - $py)
                $rowOff = $pixelBase + ($srcRow * $width * 4)
                for ($px = 0; $px -lt $width; $px++) {
                    $off = $rowOff + ($px * 4)
                    $b = $bytes[$off]
                    $gCh = $bytes[$off + 1]
                    $r = $bytes[$off + 2]
                    $a = $bytes[$off + 3]
                    if ($a -gt 0) {
                        $bmp.SetPixel($px, $py, [System.Drawing.Color]::FromArgb($a, $r, $gCh, $b))
                    }
                }
            }
            $map[$width] = $bmp
        }
    }
    return $map
}

function Draw-PixelV {
    param(
        [System.Drawing.Graphics]$Graphics,
        [int]$CanvasWidth,
        [int]$CanvasHeight,
        [double]$MaxWidthRatio,
        [double]$MaxHeightRatio,
        [double]$VerticalBiasRatio = 0.0
    )

    $maxLogoW = [int][math]::Floor($CanvasWidth * $MaxWidthRatio)
    $maxLogoH = [int][math]::Floor($CanvasHeight * $MaxHeightRatio)
    $cell = [int][math]::Floor([math]::Min($maxLogoW / $gridCols, $maxLogoH / $gridRows))
    if ($cell -lt 1) { $cell = 1 }

    $logoW = $cell * $gridCols
    $logoH = $cell * $gridRows
    $ox = [int][math]::Floor(($CanvasWidth - $logoW) / 2.0)
    $oy = [int][math]::Floor((($CanvasHeight - $logoH) / 2.0) + ($CanvasHeight * $VerticalBiasRatio))
    if ($oy -lt 1) { $oy = 1 }
    if ($oy + $logoH -gt $CanvasHeight) { $oy = [math]::Max(0, $CanvasHeight - $logoH) }

    $Graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::None
    $Graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::NearestNeighbor
    $Graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::Half

    $brushCache = @{}
    try {
        foreach ($c in $cells) {
            $argb = $c.Color.ToArgb()
            if (-not $brushCache.ContainsKey($argb)) {
                $brushCache[$argb] = [System.Drawing.SolidBrush]::new($c.Color)
            }
            $Graphics.FillRectangle(
                $brushCache[$argb],
                $ox + ($c.Col * $cell),
                $oy + ($c.Row * $cell),
                $cell,
                $cell
            )
        }
    }
    finally {
        foreach ($b in $brushCache.Values) { $b.Dispose() }
    }
}

function Save-TransparentIcon {
    param(
        [string]$FilePath,
        [int]$Size,
        [hashtable]$IcoMap
    )

    if ($IcoMap.ContainsKey($Size)) {
        $IcoMap[$Size].Save($FilePath, [System.Drawing.Imaging.ImageFormat]::Png)
        return
    }

    $bmp = [System.Drawing.Bitmap]::new($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try {
            $g.Clear([System.Drawing.Color]::Transparent)
            Draw-PixelV -Graphics $g -CanvasWidth $Size -CanvasHeight $Size -MaxWidthRatio 0.90 -MaxHeightRatio 0.84
        }
        finally {
            $g.Dispose()
        }
        $bmp.Save($FilePath, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $bmp.Dispose()
    }
}

function Save-TwilightBackplateAsset {
    param(
        [string]$FilePath,
        [int]$Width,
        [int]$Height,
        [double]$MaxWidthRatio,
        [double]$MaxHeightRatio,
        [double]$VerticalBiasRatio = 0.0,
        [switch]$FlatBackground
    )

    $bmp = [System.Drawing.Bitmap]::new($Width, $Height, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        try {
            if ($FlatBackground) {
                $g.Clear([System.Drawing.ColorTranslator]::FromHtml('#1B1426'))
            }
            else {
                $rect = [System.Drawing.Rectangle]::new(0, 0, $Width, $Height)
                $topColor = [System.Drawing.ColorTranslator]::FromHtml('#261A38')
                $bottomColor = [System.Drawing.ColorTranslator]::FromHtml('#151020')
                $grad = [System.Drawing.Drawing2D.LinearGradientBrush]::new(
                    $rect,
                    $topColor,
                    $bottomColor,
                    [System.Drawing.Drawing2D.LinearGradientMode]::Vertical
                )
                try {
                    $g.FillRectangle($grad, $rect)
                }
                finally {
                    $grad.Dispose()
                }
            }

            Draw-PixelV -Graphics $g `
                        -CanvasWidth $Width `
                        -CanvasHeight $Height `
                        -MaxWidthRatio $MaxWidthRatio `
                        -MaxHeightRatio $MaxHeightRatio `
                        -VerticalBiasRatio $VerticalBiasRatio
        }
        finally {
            $g.Dispose()
        }
        $bmp.Save($FilePath, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $bmp.Dispose()
    }
}

if (Test-Path -LiteralPath $OutputDir) {
    Get-ChildItem -LiteralPath $OutputDir -Filter '*.png' -File | Remove-Item -Force
}
else {
    New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
}

$icoBitmaps = Read-IcoBitmaps $icoPath
$generatedCount = 0

try {
    # 1. StoreLogo (dark twilight backplate, high contrast on Store & Settings)
    $storeScales = @(
        @{ Scale = 100; Size = 50 },
        @{ Scale = 125; Size = 63 },
        @{ Scale = 150; Size = 75 },
        @{ Scale = 200; Size = 100 },
        @{ Scale = 400; Size = 200 }
    )
    foreach ($s in $storeScales) {
        $out = Join-Path $OutputDir "StoreLogo.scale-$($s.Scale).png"
        Save-TwilightBackplateAsset -FilePath $out -Width $s.Size -Height $s.Size -MaxWidthRatio 0.78 -MaxHeightRatio 0.72
        $generatedCount++
    }

    # 2. SmallTile (Square71x71Logo, dark twilight backplate)
    $smallScales = @(
        @{ Scale = 100; Size = 71 },
        @{ Scale = 125; Size = 89 },
        @{ Scale = 150; Size = 107 },
        @{ Scale = 200; Size = 142 },
        @{ Scale = 400; Size = 284 }
    )
    foreach ($s in $smallScales) {
        $out = Join-Path $OutputDir "SmallTile.scale-$($s.Scale).png"
        Save-TwilightBackplateAsset -FilePath $out -Width $s.Size -Height $s.Size -MaxWidthRatio 0.74 -MaxHeightRatio 0.68
        $generatedCount++
    }

    # 3. MediumTile (Square150x150Logo, dark twilight backplate, slight upward bias for tile label)
    $medScales = @(
        @{ Scale = 100; Size = 150 },
        @{ Scale = 125; Size = 188 },
        @{ Scale = 150; Size = 225 },
        @{ Scale = 200; Size = 300 },
        @{ Scale = 400; Size = 600 }
    )
    foreach ($s in $medScales) {
        $out = Join-Path $OutputDir "Square150x150Logo.scale-$($s.Scale).png"
        Save-TwilightBackplateAsset -FilePath $out -Width $s.Size -Height $s.Size -MaxWidthRatio 0.62 -MaxHeightRatio 0.56 -VerticalBiasRatio -0.04
        $generatedCount++
    }

    # 4. WideTile (Wide310x150Logo, dark twilight backplate)
    $wideScales = @(
        @{ Scale = 100; W = 310; H = 150 },
        @{ Scale = 125; W = 388; H = 188 },
        @{ Scale = 150; W = 465; H = 225 },
        @{ Scale = 200; W = 620; H = 300 },
        @{ Scale = 400; W = 1240; H = 600 }
    )
    foreach ($s in $wideScales) {
        $out = Join-Path $OutputDir "Wide310x150Logo.scale-$($s.Scale).png"
        Save-TwilightBackplateAsset -FilePath $out -Width $s.W -Height $s.H -MaxWidthRatio 0.42 -MaxHeightRatio 0.56 -VerticalBiasRatio -0.04
        $generatedCount++
    }

    # 5. SplashScreen (flat #1B1426 matching manifest BackgroundColor="#1B1426")
    $splashScales = @(
        @{ Scale = 100; W = 620; H = 300 },
        @{ Scale = 125; W = 775; H = 375 },
        @{ Scale = 150; W = 930; H = 450 },
        @{ Scale = 200; W = 1240; H = 600 },
        @{ Scale = 400; W = 2480; H = 1200 }
    )
    foreach ($s in $splashScales) {
        $out = Join-Path $OutputDir "SplashScreen.scale-$($s.Scale).png"
        Save-TwilightBackplateAsset -FilePath $out -Width $s.W -Height $s.H -MaxWidthRatio 0.34 -MaxHeightRatio 0.44 -FlatBackground
        $generatedCount++
    }

    # 6. Square44x44Logo (transparent unplated hard-pixel V for Taskbar / All Apps / Alt+Tab)
    $appListScales = @(
        @{ Scale = 100; Size = 44 },
        @{ Scale = 125; Size = 55 },
        @{ Scale = 150; Size = 66 },
        @{ Scale = 200; Size = 88 },
        @{ Scale = 400; Size = 176 }
    )
    foreach ($s in $appListScales) {
        $out = Join-Path $OutputDir "Square44x44Logo.scale-$($s.Scale).png"
        Save-TransparentIcon -FilePath $out -Size $s.Size -IcoMap $icoBitmaps
        $generatedCount++
    }

    $targetSizes = @(16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256)
    foreach ($sz in $targetSizes) {
        foreach ($suffix in @('', '_altform-unplated', '_altform-lightunplated')) {
            $out = Join-Path $OutputDir "Square44x44Logo.targetsize-$sz$suffix.png"
            Save-TransparentIcon -FilePath $out -Size $sz -IcoMap $icoBitmaps
            $generatedCount++
        }
    }
}
finally {
    foreach ($bmp in $icoBitmaps.Values) { $bmp.Dispose() }
}

$totalKb = [math]::Round(((Get-ChildItem -LiteralPath $OutputDir -Filter '*.png' -File | Measure-Object -Property Length -Sum).Sum) / 1KB, 1)
Write-Host "Generated $generatedCount MSIX PNG assets in '$OutputDir' (${totalKb} KB total)."
