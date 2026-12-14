# Draws the File Rescue icon in the app's palette - no image files to download.
# A paper-coloured file with a sage arrow lifting out of it, on a graphite rounded square (Portfolio Design System).
# Writes winui\app.ico (16-256 px, the window and file icon) and winui\Assets\logo.png (the mark in the app's rail).
#   powershell -ExecutionPolicy Bypass -File winui\make-icon.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$here = Split-Path -Parent $MyInvocation.MyCommand.Path

$forest = [Drawing.Color]::FromArgb(0x1E, 0x22, 0x20)
$moss   = [Drawing.Color]::FromArgb(0x4A, 0x66, 0x55)
$sage   = [Drawing.Color]::FromArgb(0xA8, 0xC3, 0xB1)
$sand   = [Drawing.Color]::FromArgb(0xF7, 0xF8, 0xF6)

function New-RoundRect([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object Drawing.Drawing2D.GraphicsPath
    $d = [Math]::Max(1, 2 * $r)
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); $p
}

function New-IconBitmap([int]$s) {
    $bmp = New-Object Drawing.Bitmap $s, $s
    $g = [Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.FillPath((New-Object Drawing.SolidBrush $forest), (New-RoundRect 0 0 ($s - 1) ($s - 1) ($s * 0.22)))

    # the file: a page with its top-right corner folded
    $fx = $s * 0.24; $fy = $s * 0.16; $fw = $s * 0.52; $fh = $s * 0.68; $fold = $s * 0.16
    $page = New-Object Drawing.Drawing2D.GraphicsPath
    $page.AddLines([Drawing.PointF[]]@(
        (New-Object Drawing.PointF $fx, $fy),
        (New-Object Drawing.PointF ($fx + $fw - $fold), $fy),
        (New-Object Drawing.PointF ($fx + $fw), ($fy + $fold)),
        (New-Object Drawing.PointF ($fx + $fw), ($fy + $fh)),
        (New-Object Drawing.PointF $fx, ($fy + $fh))))
    $page.CloseFigure()
    $g.FillPath((New-Object Drawing.SolidBrush $sand), $page)
    $corner = New-Object Drawing.Drawing2D.GraphicsPath
    $corner.AddLines([Drawing.PointF[]]@(
        (New-Object Drawing.PointF ($fx + $fw - $fold), $fy),
        (New-Object Drawing.PointF ($fx + $fw - $fold), ($fy + $fold)),
        (New-Object Drawing.PointF ($fx + $fw), ($fy + $fold))))
    $corner.CloseFigure()
    $g.FillPath((New-Object Drawing.SolidBrush $sage), $corner)

    # the rescue: a sage arrow lifting up out of the file
    $pen = New-Object Drawing.Pen $moss, ([Math]::Max(1.6, $s * 0.085))
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    $cx = $fx + $fw / 2; $top = $fy + $fh * 0.30; $bot = $fy + $fh * 0.80; $arm = $s * 0.12
    $g.DrawLine($pen, $cx, $bot, $cx, $top)
    $g.DrawLines($pen, [Drawing.PointF[]]@((New-Object Drawing.PointF ($cx - $arm), ($top + $arm)), (New-Object Drawing.PointF $cx, $top), (New-Object Drawing.PointF ($cx + $arm), ($top + $arm))))
    $g.Dispose()
    $bmp
}

function Get-PngBytes([Drawing.Bitmap]$b) {
    $ms = New-Object IO.MemoryStream
    $b.Save($ms, [Drawing.Imaging.ImageFormat]::Png)
    , $ms.ToArray()
}

# .ico with PNG frames
$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = foreach ($s in $sizes) { $b = New-IconBitmap $s; , (Get-PngBytes $b); $b.Dispose() }
$ico = Join-Path $here 'app.ico'
$fs = [IO.File]::Create($ico)
$w = New-Object IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]; $d = $pngs[$i]
    $w.Write([byte]($s % 256)); $w.Write([byte]($s % 256)); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32); $w.Write([uint32]$d.Length); $w.Write([uint32]$offset)
    $offset += $d.Length
}
foreach ($d in $pngs) { $w.Write($d) }
$w.Close()

# large PNG for the WinUI app's rail and a preview
$assets = Join-Path $here 'Assets'
New-Item -ItemType Directory -Force $assets | Out-Null
$big = New-IconBitmap 256
$big.Save((Join-Path $assets 'logo.png'), [Drawing.Imaging.ImageFormat]::Png)
$big.Dispose()
Write-Host "Icon written: $ico and $assets\logo.png"
