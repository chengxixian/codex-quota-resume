# Creates a 256x256 PNG-compressed Windows icon for CodexQuotaResume.exe.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$icoPath = Join-Path $here 'app.ico'
$tempPng = Join-Path $env:TEMP ('codex-quota-icon-' + [guid]::NewGuid().ToString('N') + '.png')

$bmp = New-Object System.Drawing.Bitmap 256, 256, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
$g.Clear([System.Drawing.Color]::Transparent)

function New-RoundedPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

$tile = New-RoundedPath 12 12 232 232 52
$gradient = New-Object System.Drawing.Drawing2D.LinearGradientBrush (New-Object System.Drawing.RectangleF 12, 12, 232, 232), ([System.Drawing.Color]::FromArgb(255, 120, 109, 255)), ([System.Drawing.Color]::FromArgb(255, 76, 78, 228)), 45.0
$g.FillPath($gradient, $tile)
$edge = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(72, 255, 255, 255)), 2
$g.DrawPath($edge, $tile)

$white = [System.Drawing.Color]::White
$ring = New-Object System.Drawing.Pen $white, 17
$ring.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
$ring.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
$g.DrawArc($ring, 59, 59, 138, 138, -64, 314)
$hand = New-Object System.Drawing.Pen $white, 16
$hand.StartCap = [System.Drawing.Drawing2D.LineCap]::Round
$hand.EndCap = [System.Drawing.Drawing2D.LineCap]::Round
$g.DrawLine($hand, 128, 128, 128, 91)
$g.DrawLine($hand, 128, 128, 160, 147)
$dotBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 99, 245, 187))
$g.FillEllipse($dotBrush, 174, 51, 31, 31)
$dotEdge = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(230, 255, 255, 255)), 4
$g.DrawEllipse($dotEdge, 174, 51, 31, 31)

$g.Dispose()
$bmp.Save($tempPng, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
$png = [System.IO.File]::ReadAllBytes($tempPng)
Remove-Item -LiteralPath $tempPng -Force

# ICO container with one 256x256 PNG-compressed image.
$ms = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $ms
$bw.Write([UInt16]0)
$bw.Write([UInt16]1)
$bw.Write([UInt16]1)
$bw.Write([Byte]0)       # 256 px
$bw.Write([Byte]0)       # 256 px
$bw.Write([Byte]0)       # palette size
$bw.Write([Byte]0)       # reserved
$bw.Write([UInt16]1)     # planes
$bw.Write([UInt16]32)    # bits per pixel
$bw.Write([UInt32]$png.Length)
$bw.Write([UInt32]22)    # image offset: 6 header + 16 directory entry
$bw.Write($png)
$bw.Flush()
[System.IO.File]::WriteAllBytes($icoPath, $ms.ToArray())
$bw.Dispose()
$ms.Dispose()

Write-Output "icon: $icoPath ($((Get-Item -LiteralPath $icoPath).Length) bytes)"
