# Builds \artifacts\guide\Family Photo Consolidator Guide.html from docs\guide: guide-template.html and the screenshots in shots.
# A line <!--shot:name|caption--> becomes the screenshot with its numbered highlight boxes.
# Run:  powershell -NoProfile -File scripts\build-guide.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path -Parent $PSScriptRoot
$here = Join-Path $root 'docs\guide'
$outDir = Join-Path $root 'artifacts\guide'; New-Item -ItemType Directory -Force $outDir | Out-Null
$out = Join-Path $outDir 'Family Photo Consolidator Guide.html'

function Get-ImageData([string]$name) {
    $png = Join-Path $here "shots\$name.png"
    $img = [Drawing.Image]::FromFile($png)
    $bmp = New-Object Drawing.Bitmap $img; $img.Dispose()
    $ms = New-Object IO.MemoryStream
    if ($name -like 'map-*') {
        # Map tiles are photographic; JPEG keeps them small.
        $codec = [Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object { $_.MimeType -eq 'image/jpeg' }
        $p = New-Object Drawing.Imaging.EncoderParameters 1; $p.Param[0] = New-Object Drawing.Imaging.EncoderParameter ([Drawing.Imaging.Encoder]::Quality), 88L
        $bmp.Save($ms, $codec, $p); $mime = 'image/jpeg'
    } else { $bmp.Save($ms, [Drawing.Imaging.ImageFormat]::Png); $mime = 'image/png' }
    $r = [pscustomobject]@{ W = $bmp.Width; H = $bmp.Height; Uri = "data:$mime;base64," + [Convert]::ToBase64String($ms.ToArray()) }
    $bmp.Dispose(); $r
}

function Get-Figure([string]$name, [string]$caption) {
    $d = Get-ImageData $name
    $meta = Get-Content (Join-Path $here "shots\$name.json") -Raw | ConvertFrom-Json
    $inv = [Globalization.CultureInfo]::InvariantCulture
    $boxes = foreach ($b in @($meta.boxes)) {
        if (-not $b) { continue }
        $pad = 3
        $l = ($b.x - $pad) / $d.W * 100; $t = ($b.y - $pad) / $d.H * 100; $w = ($b.w + 2 * $pad) / $d.W * 100; $h = ($b.h + 2 * $pad) / $d.H * 100
        [string]::Format($inv, '<span class="box" style="left:{0:0.##}%;top:{1:0.##}%;width:{2:0.##}%;height:{3:0.##}%"><b>{4}</b></span>', $l, $t, $w, $h, $b.n)
    }
    $wide = if ($d.W -ge 1200) { ' wide' } else { '' }
    $cap = if ($caption) { "<figcaption>$caption</figcaption>" } else { '' }
    "<figure class=`"shot$wide`"><div class=`"frame`" style=`"max-width:$($d.W)px`"><img src=`"$($d.Uri)`" width=`"$($d.W)`" height=`"$($d.H)`" alt=`"$([Net.WebUtility]::HtmlEncode($caption))`" loading=`"lazy`">$($boxes -join '')</div>$cap</figure>"
}

$html = Get-Content (Join-Path $here 'guide-template.html') -Raw -Encoding UTF8
$html = [regex]::Replace($html, '<!--shot:([\w-]+)\|?(.*?)-->', { param($m) Get-Figure $m.Groups[1].Value $m.Groups[2].Value })
[IO.File]::WriteAllText($out, $html, (New-Object Text.UTF8Encoding $false))
"wrote $out ($([int]((Get-Item $out).Length / 1KB)) KB)"
