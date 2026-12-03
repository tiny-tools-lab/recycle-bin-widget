# Собирает assets\icon.ico (16–256 px) из assets\icon.svg.
# SVG отрисовывает Edge в headless-режиме, уменьшенные размеры делает System.Drawing.
$ErrorActionPreference = 'Stop'
$assets = Join-Path $PSScriptRoot 'assets'
$svg = Join-Path $assets 'icon.svg'
$png = Join-Path $assets 'icon-256.png'
$ico = Join-Path $assets 'icon.ico'

$edge = @(
    "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe",
    "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $edge) { throw 'Не найден Microsoft Edge для отрисовки SVG.' }

$html = Join-Path $env:TEMP 'rbw-icon.html'
$svgText = Get-Content $svg -Raw
Set-Content -Path $html -Encoding utf8 -Value @"
<!doctype html><html><head><style>html,body{margin:0;background:transparent}svg{display:block;width:256px;height:256px}</style></head>
<body>$svgText</body></html>
"@
$profileDir = Join-Path $env:TEMP 'rbw-icon-edge'
Remove-Item $png -ErrorAction SilentlyContinue
$edgeArgs = @(
    '--headless=new', '--disable-gpu', '--hide-scrollbars', '--default-background-color=00000000',
    "--user-data-dir=`"$profileDir`"", '--window-size=256,256', "--screenshot=`"$png`"",
    "`"file:///$($html -replace '\\','/')`""
)
Start-Process -FilePath $edge -ArgumentList $edgeArgs -Wait -WindowStyle Hidden
for ($i = 0; $i -lt 50 -and -not (Test-Path $png); $i++) { Start-Sleep -Milliseconds 200 }
if (-not (Test-Path $png)) { throw 'Edge не сохранил PNG.' }

Add-Type -AssemblyName System.Drawing
$source = [System.Drawing.Image]::FromFile($png)
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$images = foreach ($size in $sizes) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.InterpolationMode = 'HighQualityBicubic'
    $g.SmoothingMode = 'HighQuality'
    $g.PixelOffsetMode = 'HighQuality'
    $g.DrawImage($source, 0, 0, $size, $size)
    $g.Dispose()
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , $ms.ToArray()
}
$source.Dispose()

# ICO: заголовок, каталог из 16-байтных записей, затем PNG-данные каждого размера.
$out = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $s = $sizes[$i]
    $dim = if ($s -ge 256) { 0 } else { $s }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Flush()
[System.IO.File]::WriteAllBytes($ico, $out.ToArray())
"icon.ico: $((Get-Item $ico).Length) байт"
