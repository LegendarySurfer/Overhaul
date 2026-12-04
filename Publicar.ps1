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
$exe = Join-Path $salida 'Overhaul.exe'

# Un exe en ejecución no se puede sobrescribir: se comprueba antes de compilar para avisar con claridad.
function Assert-FileNotInUse([string]$Ruta) {
    if (-not (Test-Path -LiteralPath $Ruta)) { return }
    try {
        [System.IO.File]::Open($Ruta, 'Open', 'ReadWrite', 'None').Dispose()
    }
    catch [System.IO.IOException] {
        throw "$Ruta está en uso. Cierra Overhaul (o lo que tenga abierto ese archivo) y vuelve a intentarlo."
    }
    catch [System.UnauthorizedAccessException] {
        throw "No se puede sobrescribir $Ruta`: es de solo lectura o no tienes permiso."
    }
}

if ($Unidad) {
    $letra = $Unidad.Substring(0, 1).ToUpperInvariant()
    if (-not (Test-Path "${letra}:\")) { throw "La unidad ${letra}: no existe." }
    if ("${letra}:" -eq $env:SystemDrive) { throw 'No se puede copiar a la unidad del sistema.' }
    $destino = "${letra}:\Overhaul"
    Assert-FileNotInUse (Join-Path $destino 'Overhaul.exe')
}
Assert-FileNotInUse $exe

dotnet publish (Join-Path $PSScriptRoot 'src\Overhaul') -c Release -o $salida --nologo
if ($LASTEXITCODE -ne 0) { throw 'La publicación ha fallado.' }

Write-Host ('Generado {0} ({1:N0} MB)' -f $exe, ((Get-Item $exe).Length / 1MB)) -ForegroundColor Green

if ($Unidad) {
    New-Item -ItemType Directory -Path $destino -Force | Out-Null
    Copy-Item -LiteralPath $exe -Destination $destino -Force
    # Ventoy busca imágenes de arranque en todas las carpetas del USB: con .ventoyignore (oculto) se salta la de Overhaul.
    $ignorar = Join-Path $destino '.ventoyignore'
    if (-not (Test-Path -LiteralPath $ignorar)) {
        [System.IO.File]::WriteAllText($ignorar, "Ventoy no busca imágenes en esta carpeta (la de Overhaul).`r`n")
    }
    $archivo = Get-Item -LiteralPath $ignorar -Force
    $archivo.Attributes = $archivo.Attributes -bor [System.IO.FileAttributes]::Hidden
    Write-Host "Copiado en $destino\Overhaul.exe" -ForegroundColor Green
}
