#Requires -Version 5.1
<#
.SYNOPSIS
    Genera Overhaul.exe portable (un único archivo, sin instalar nada) y, si se indica, lo copia a un USB.

.EXAMPLE
    .\Publicar.ps1            # deja el exe en .\publish
.EXAMPLE
    .\Publicar.ps1 -Unidad E  # además lo copia a E:\Overhaul
#>
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z]:?\\?$')]
    [string]$Unidad
)

$ErrorActionPreference = 'Stop'
$salida = Join-Path $PSScriptRoot 'publish'

dotnet publish (Join-Path $PSScriptRoot 'src\Overhaul') -c Release -o $salida --nologo
if ($LASTEXITCODE -ne 0) { throw 'La publicación ha fallado.' }

$exe = Join-Path $salida 'Overhaul.exe'
Write-Host ('Generado {0} ({1:N0} MB)' -f $exe, ((Get-Item $exe).Length / 1MB)) -ForegroundColor Green

if ($Unidad) {
    $letra = $Unidad.Substring(0, 1).ToUpperInvariant()
    if (-not (Test-Path "${letra}:\")) { throw "La unidad ${letra}: no existe." }
    if ("${letra}:" -eq $env:SystemDrive) { throw 'No se puede copiar a la unidad del sistema.' }

    $destino = "${letra}:\Overhaul"
    New-Item -ItemType Directory -Path $destino -Force | Out-Null
    Copy-Item -LiteralPath $exe -Destination $destino -Force
    Write-Host "Copiado en $destino\Overhaul.exe" -ForegroundColor Green
}
