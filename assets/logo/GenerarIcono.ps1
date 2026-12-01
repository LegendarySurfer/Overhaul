#Requires -Version 5.1
<#
.SYNOPSIS
    Genera src\Overhaul\Assets\Overhaul.ico y assets\logo\overhaul.png a partir del logo vectorial
    de src\Overhaul\Themes\Logo.xaml. Ejecutar de nuevo si se cambia el logo.

.EXAMPLE
    powershell -NoProfile -STA -ExecutionPolicy Bypass -File .\assets\logo\GenerarIcono.ps1
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

$raiz = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$xaml = Get-Content -LiteralPath (Join-Path $raiz 'src\Overhaul\Themes\Logo.xaml') -Raw -Encoding UTF8
$logo = ([System.Windows.Markup.XamlReader]::Parse($xaml))['LogoImage']

function ConvertTo-Png([int]$Tamano) {
    $visual = New-Object System.Windows.Media.DrawingVisual
    $dc = $visual.RenderOpen()
    $dc.DrawImage($logo, (New-Object System.Windows.Rect 0, 0, $Tamano, $Tamano))
    $dc.Close()
    $bmp = New-Object System.Windows.Media.Imaging.RenderTargetBitmap $Tamano, $Tamano, 96, 96, ([System.Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($visual)
    $encoder = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $ms = New-Object System.IO.MemoryStream
    $encoder.Save($ms)
    , $ms.ToArray()
}

# Icono con varios tamaños (cada uno guardado como PNG, válido en Windows Vista y posteriores).
$tamanos = 16, 20, 24, 32, 40, 48, 64, 128, 256
$imagenes = foreach ($t in $tamanos) { , (ConvertTo-Png $t) }

$ms = New-Object System.IO.MemoryStream
$w = New-Object System.IO.BinaryWriter $ms
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$tamanos.Count)
$offset = 6 + 16 * $tamanos.Count
for ($i = 0; $i -lt $tamanos.Count; $i++) {
    $lado = if ($tamanos[$i] -ge 256) { 0 } else { $tamanos[$i] }
    $w.Write([byte]$lado); $w.Write([byte]$lado); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$imagenes[$i].Length); $w.Write([uint32]$offset)
    $offset += $imagenes[$i].Length
}
foreach ($img in $imagenes) { $w.Write($img) }
$w.Flush()

$ico = Join-Path $raiz 'src\Overhaul\Assets\Overhaul.ico'
New-Item -ItemType Directory -Path (Split-Path $ico) -Force | Out-Null
[System.IO.File]::WriteAllBytes($ico, $ms.ToArray())
[System.IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'overhaul.png'), (ConvertTo-Png 512))

Write-Host "Generados $ico y assets\logo\overhaul.png" -ForegroundColor Green
