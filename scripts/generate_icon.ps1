# Generator ikon aplikasi MCPilotUI (app-icon.png + multi-size app-icon.ico)
# Menggunakan System.Drawing bawaan Windows (tanpa dependensi eksternal).
$ErrorActionPreference = "Stop"

Add-Type -AssemblyName System.Drawing

$repoRoot = Split-Path -Parent $PSScriptRoot
$assetsDir = Join-Path $repoRoot "src\MCPilotUI.App\Assets"
New-Item -ItemType Directory -Path $assetsDir -Force | Out-Null

function New-RoundedRectPath {
    param([float]$x, [float]$y, [float]$w, [float]$h, [float]$r)
    $gp = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $gp.AddArc($x, $y, $d, $d, 180, 90)
    $gp.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $gp.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $gp.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $gp.CloseFigure()
    return $gp
}

function Render-IconBitmap {
    param([int]$Size)
    $bmp = New-Object System.Drawing.Bitmap($Size, $Size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)

    $scale = $Size / 256.0
    $g.ScaleTransform($scale, $scale)

    # Palet GitHub Dark ketat
    $cBg = [System.Drawing.Color]::FromArgb(255, 13, 17, 23)        # #0d1117
    $cSurface = [System.Drawing.Color]::FromArgb(255, 22, 27, 34)   # #161b22
    $cBorder = [System.Drawing.Color]::FromArgb(255, 48, 54, 61)    # #30363d
    $cBlue = [System.Drawing.Color]::FromArgb(255, 88, 166, 255)    # #58a6ff
    $cBlue2 = [System.Drawing.Color]::FromArgb(255, 47, 129, 247)   # #2f81f7
    $cGreen = [System.Drawing.Color]::FromArgb(255, 63, 185, 80)    # #3fb950

    $bBg = New-Object System.Drawing.SolidBrush($cBg)
    $bSurface = New-Object System.Drawing.SolidBrush($cSurface)
    $bBorder = New-Object System.Drawing.SolidBrush($cBorder)
    $bBlue = New-Object System.Drawing.SolidBrush($cBlue)
    $bBlue2 = New-Object System.Drawing.SolidBrush($cBlue2)
    $bGreen = New-Object System.Drawing.SolidBrush($cGreen)

    $pBorder = New-Object System.Drawing.Pen($cBorder, 5.0)
    $pOuter = New-Object System.Drawing.Pen($cBorder, 6.0)
    $pBlue2 = New-Object System.Drawing.Pen($cBlue2, 5.0)

    # Kotak rounded utama GitHub Dark
    $outerPath = New-RoundedRectPath 10 10 236 236 48
    $g.FillPath($bBg, $outerPath)
    $g.DrawPath($pOuter, $outerPath)
    $outerPath.Dispose()

    # Garis bar atas kiri (nuansa Zed header)
    $bar1 = New-RoundedRectPath 38 48 96 12 6
    $g.FillPath($bBlue2, $bar1)
    $bar1.Dispose()

    $bar2 = New-RoundedRectPath 38 70 64 9 4.5
    $g.FillPath($bBorder, $bar2)
    $bar2.Dispose()

    # Dua unit server (kiri-bawah) ala Tabler Server
    $ys = @(102, 160)
    for ($i = 0; $i -lt $ys.Count; $i++) {
        $y = $ys[$i]
        $card = New-RoundedRectPath 38 $y 156 44 10
        $g.FillPath($bSurface, $card)
        $g.DrawPath($pBorder, $card)
        $card.Dispose()

        $ledBrush = if ($i -eq 0) { $bGreen } else { $bBlue }
        $g.FillEllipse($ledBrush, 52, $y + 13, 18, 18)

        $slot = New-RoundedRectPath 82 ($y + 17) 96 10 5
        $g.FillPath($bBorder, $slot)
        $slot.Dispose()
    }

    # Badge lingkaran tunnel / bolt di kanan atas
    $g.FillEllipse($bSurface, 152, 34, 70, 70)
    $g.DrawEllipse($pBlue2, 152, 34, 70, 70)

    $boltPoints = [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF(192, 47)),
        (New-Object System.Drawing.PointF(171, 71)),
        (New-Object System.Drawing.PointF(186, 71)),
        (New-Object System.Drawing.PointF(180, 91)),
        (New-Object System.Drawing.PointF(203, 65)),
        (New-Object System.Drawing.PointF(188, 65))
    )
    $g.FillPolygon($bBlue, $boltPoints)

    $bBg.Dispose(); $bSurface.Dispose(); $bBorder.Dispose()
    $bBlue.Dispose(); $bBlue2.Dispose(); $bGreen.Dispose()
    $pBorder.Dispose(); $pOuter.Dispose(); $pBlue2.Dispose()
    $g.Dispose()
    return $bmp
}

$pngPath = Join-Path $assetsDir "app-icon.png"
$icoPath = Join-Path $assetsDir "app-icon.ico"

# Simpan PNG 256x256
$mainBmp = Render-IconBitmap 256
$mainBmp.Save($pngPath, [System.Drawing.Imaging.ImageFormat]::Png)
$mainBmp.Dispose()

# Bangun multi-size ICO (berisi PNG frames untuk tiap ukuran 16..256)
$sizes = @(16, 24, 32, 48, 64, 128, 256)
$pngBlobs = New-Object System.Collections.Generic.List[byte[]]

foreach ($sz in $sizes) {
    $bmp = Render-IconBitmap $sz
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngBlobs.Add($ms.ToArray())
    $ms.Dispose()
    $bmp.Dispose()
}

$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter($fs)
try {
    # ICONDIR header (6 bytes)
    $bw.Write([uint16]0)
    $bw.Write([uint16]1)
    $bw.Write([uint16]$sizes.Count)

    $offset = 6 + (16 * $sizes.Count)
    for ($i = 0; $i -lt $sizes.Count; $i++) {
        $sz = $sizes[$i]
        $blob = $pngBlobs[$i]
        $dimByte = if ($sz -ge 256) { [byte]0 } else { [byte]$sz }
        $bw.Write($dimByte)              # width
        $bw.Write($dimByte)              # height
        $bw.Write([byte]0)               # color count
        $bw.Write([byte]0)               # reserved
        $bw.Write([uint16]1)             # planes
        $bw.Write([uint16]32)            # bit count
        $bw.Write([uint32]$blob.Length)  # bytes in res
        $bw.Write([uint32]$offset)       # image offset
        $offset += $blob.Length
    }

    foreach ($blob in $pngBlobs) {
        $bw.Write($blob)
    }
} finally {
    $bw.Dispose()
    $fs.Dispose()
}

Write-Host "Generated $pngPath and $icoPath ($($sizes.Count) sizes)."
