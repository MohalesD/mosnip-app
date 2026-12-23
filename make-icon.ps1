# Draws MoSnip.ico (the Miami sunset mark, same as Glyph.Draw in MoSnip.cs, with rounded corners)
# at the sizes Windows asks for.
Add-Type -AssemblyName System.Drawing
function Rgb($r, $g, $b) { New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb($r, $g, $b)) }
$sizes = 16, 24, 32, 48, 64, 256
$images = foreach ($size in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $k = $size / 64.0
    $d = 28 * $k
    $far = $size - $d
    $round = New-Object System.Drawing.Drawing2D.GraphicsPath
    $round.AddArc(0, 0, $d, $d, 180, 90); $round.AddArc($far, 0, $d, $d, 270, 90)
    $round.AddArc($far, $far, $d, $d, 0, 90); $round.AddArc(0, $far, $d, $d, 90, 90)
    $round.CloseFigure()
    $g.SetClip($round)
    $g.FillRectangle((Rgb 255 95 143), 0, 0, $size, $size)
    $g.FillRectangle((Rgb 255 138 91), 0, (24 * $k), $size, (14 * $k))
    $g.FillPie((Rgb 255 209 102), (20 * $k), (26 * $k), (24 * $k), (24 * $k), 180, 180)
    $g.FillRectangle((Rgb 25 181 176), 0, (38 * $k), $size, ($size - 38 * $k))
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), (5 * $k)
    $g.DrawLines($pen, [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF (12 * $k), (24 * $k)),
        (New-Object System.Drawing.PointF (12 * $k), (12 * $k)),
        (New-Object System.Drawing.PointF (24 * $k), (12 * $k))))
    $g.DrawLines($pen, [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF (52 * $k), (40 * $k)),
        (New-Object System.Drawing.PointF (52 * $k), (52 * $k)),
        (New-Object System.Drawing.PointF (40 * $k), (52 * $k))))
    $g.Dispose(); $pen.Dispose()
    $png = New-Object System.IO.MemoryStream
    $bmp.Save($png, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , $png.ToArray()
}

$out = New-Object System.IO.BinaryWriter ([System.IO.File]::Create((Join-Path $PSScriptRoot 'MoSnip.ico')))
$out.Write([uint16]0); $out.Write([uint16]1); $out.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $out.Write([byte]($sizes[$i] % 256)); $out.Write([byte]($sizes[$i] % 256))   # 256 is stored as 0
    $out.Write([byte]0); $out.Write([byte]0); $out.Write([uint16]1); $out.Write([uint16]32)
    $out.Write([uint32]$images[$i].Length); $out.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($image in $images) { $out.Write($image) }
$out.Close()
