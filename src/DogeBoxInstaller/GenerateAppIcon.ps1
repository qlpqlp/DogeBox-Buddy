param(
    [Parameter(Mandatory = $true)][string] $SourcePng,
    [Parameter(Mandatory = $true)][string] $DestIco
)
$ErrorActionPreference = "Stop"
if (-not (Test-Path $SourcePng)) {
    Write-Error "GenerateAppIcon: missing source PNG: $SourcePng"
    exit 1
}
Add-Type -AssemblyName System.Drawing
$img = [System.Drawing.Image]::FromFile((Resolve-Path $SourcePng))
try {
    $size = 64
    $bmp = New-Object System.Drawing.Bitmap $size, $size
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.DrawImage($img, 0, 0, $size, $size)
    $icon = [System.Drawing.Icon]::FromHandle($bmp.GetHicon())
    $dir = Split-Path -Parent $DestIco
    if ($dir) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $fs = [System.IO.File]::Open($DestIco, [System.IO.FileMode]::Create)
    try {
        $icon.Save($fs)
    }
    finally {
        $fs.Dispose()
    }
}
finally {
    $img.Dispose()
}
Write-Host "GenerateAppIcon: wrote $DestIco"
