# Draws the app's icon. Only needed when its design changes.
#   -PngDir   an existing folder for the separate sizes, to look at
param([string]$Out = (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\App\app.ico'), [Parameter(Mandatory)][string]$PngDir)
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$ErrorActionPreference = 'Stop'
function Brush($hex) { $b = New-Object Windows.Media.SolidColorBrush ([Windows.Media.ColorConverter]::ConvertFromString($hex)); $b.Freeze(); $b }
function Rect($dc, $x, $y, $w, $h, $r, $fill, $angle, $cx, $cy) {
    if ($angle) { $dc.PushTransform((New-Object Windows.Media.RotateTransform $angle, $cx, $cy)) }
    $dc.DrawRoundedRectangle((Brush $fill), $null, (New-Object Windows.Rect $x, $y, $w, $h), $r, $r)
    if ($angle) { $dc.Pop() }
}
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = @()
foreach ($s in $sizes) {
    $v = New-Object Windows.Media.DrawingVisual
    $dc = $v.RenderOpen()
    $dc.PushTransform((New-Object Windows.Media.ScaleTransform ($s / 72.0), ($s / 72.0)))
    Rect $dc 2 2 68 68 16 '#0F6E56'
    Rect $dc 10 10 24 18 3 '#9FE1CB' -10 22 19
    Rect $dc 38 9 24 18 3 '#5DCAA5' 8 50 18
    Rect $dc 16 44 40 18 3 '#E1F5EE'
    # Thicker arrows at small sizes so they stay visible.
    $w = if ($s -le 24) { 4.5 } elseif ($s -le 48) { 3.4 } else { 2.5 }
    $pen = New-Object Windows.Media.Pen (Brush '#E1F5EE'), $w
    $pen.StartLineCap = $pen.EndLineCap = $pen.LineJoin = 'Round'
    $pen.LineJoin = [Windows.Media.PenLineJoin]::Round
    foreach ($d in 'M24 30L32 40', 'M26.6 38L32 40L31.2 34.2', 'M48 30L40 40', 'M45.4 38L40 40L40.8 34.2') {
        $dc.DrawGeometry($null, $pen, [Windows.Media.Geometry]::Parse($d))
    }
    $dc.Pop(); $dc.Close()
    $bmp = New-Object Windows.Media.Imaging.RenderTargetBitmap $s, $s, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($v)
    $enc = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $ms = New-Object IO.MemoryStream; $enc.Save($ms); $bytes = $ms.ToArray()
    [IO.File]::WriteAllBytes((Join-Path $PngDir "icon-$s.png"), $bytes)
    $pngs += , @($s, $bytes)
}
# ICO with PNG entries (Windows Vista and later).
$fs = [IO.File]::Create($Out); $bw = New-Object IO.BinaryWriter $fs
$bw.Write([uint16]0); $bw.Write([uint16]1); $bw.Write([uint16]$pngs.Count)
$offset = 6 + 16 * $pngs.Count
foreach ($p in $pngs) {
    $dim = if ($p[0] -ge 256) { 0 } else { $p[0] }
    $bw.Write([byte]$dim); $bw.Write([byte]$dim); $bw.Write([byte]0); $bw.Write([byte]0)
    $bw.Write([uint16]1); $bw.Write([uint16]32); $bw.Write([uint32]$p[1].Length); $bw.Write([uint32]$offset)
    $offset += $p[1].Length
}
foreach ($p in $pngs) { $bw.Write([byte[]]$p[1]) }
$bw.Close()
"wrote $Out with sizes $($sizes -join ', ')"
