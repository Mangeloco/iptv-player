# Renders the app icon (rounded blue tile + white play glyph) at several sizes and packs a PNG-based .ico
Add-Type -AssemblyName System.Drawing
$sizes = 16, 24, 32, 48, 64, 128, 256
$pngs = @()
foreach ($s in $sizes) {
  $bmp = New-Object System.Drawing.Bitmap $s, $s
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = 'AntiAlias'; $g.Clear([System.Drawing.Color]::Transparent)
  $r = [Math]::Max(2, [int]($s * 0.22)); $m = [Math]::Max(0, [int]($s * 0.03))
  $path = New-Object System.Drawing.Drawing2D.GraphicsPath
  $rect = New-Object System.Drawing.Rectangle $m, $m, ($s - 2*$m - 1), ($s - 2*$m - 1)
  $d = $r * 2
  $path.AddArc($rect.X, $rect.Y, $d, $d, 180, 90)
  $path.AddArc($rect.Right - $d, $rect.Y, $d, $d, 270, 90)
  $path.AddArc($rect.Right - $d, $rect.Bottom - $d, $d, $d, 0, 90)
  $path.AddArc($rect.X, $rect.Bottom - $d, $d, $d, 90, 90)
  $path.CloseFigure()
  $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 77, 190, 240)), ([System.Drawing.Color]::FromArgb(255, 38, 140, 200)), 60
  $g.FillPath($brush, $path)
  # play triangle
  $cx = $s * 0.54; $cy = $s * 0.5; $h = $s * 0.46; $w = $s * 0.40
  $pts = @(
    (New-Object System.Drawing.PointF ($cx - $w/2), ($cy - $h/2)),
    (New-Object System.Drawing.PointF ($cx + $w/2), $cy),
    (New-Object System.Drawing.PointF ($cx - $w/2), ($cy + $h/2))
  )
  $g.FillPolygon([System.Drawing.Brushes]::White, $pts)
  $g.Dispose()
  $ms = New-Object System.IO.MemoryStream
  $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
  $pngs += ,@{ Size = $s; Bytes = $ms.ToArray() }
}
# ICO container: header + directory entries + PNG payloads
$out = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter $out
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$pngs.Count)
$offset = 6 + 16 * $pngs.Count
foreach ($p in $pngs) {
  $dim = if ($p.Size -ge 256) { 0 } else { $p.Size }
  $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
  $bw.Write([uint16]1); $bw.Write([uint16]32)
  $bw.Write([uint32]$p.Bytes.Length); $bw.Write([uint32]$offset)
  $offset += $p.Bytes.Length
}
foreach ($p in $pngs) { $bw.Write($p.Bytes) }
$bw.Flush()
$dest = Join-Path $PSScriptRoot "..\app.ico"
[IO.File]::WriteAllBytes($dest, $out.ToArray())
"wrote $dest ($($out.Length) bytes, $($pngs.Count) sizes)"
