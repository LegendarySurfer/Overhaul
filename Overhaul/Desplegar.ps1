#Requires -Version 5.1
<#
.SYNOPSIS
    Copia Overhaul desde este repositorio a la carpeta Overhaul de un USB.

.DESCRIPTION
    - app\ se replica exactamente (se borra en el USB lo que ya no exista en el repositorio).
    - Iniciar.bat se sobrescribe.
    - config\ solo recibe archivos nuevos: no pisa la configuración que ya tenga el USB,
      salvo que se use -SobrescribirConfig.
    - tools\, logs\, informes\ y backups\ del USB no se tocan.
    - Solo despliega en discos USB, salvo que se use -Forzar.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File .\Desplegar.ps1 -Unidad E
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidatePattern('^[A-Za-z]:?\\?$')]
    [string]$Unidad,

    [switch]$SobrescribirConfig,

    [switch]$Forzar
)

$ErrorActionPreference = 'Stop'

function Invoke-Robocopy {
    param(
        [Parameter(Mandatory)] [string]$Origen,
        [Parameter(Mandatory)] [string]$Destino,
        [string[]]$Opciones = @()
    )
    $salida = & robocopy.exe $Origen $Destino @Opciones /R:1 /W:1 /NJH /NJS /NP /NDL /NFL
    if ($LASTEXITCODE -ge 8) {
        throw "robocopy ha fallado (código $LASTEXITCODE) al copiar '$Origen' en '$Destino'.`n$($salida -join "`n")"
    }
}

$letra = $Unidad.Substring(0, 1).ToUpperInvariant()
$raizUsb = '{0}:\' -f $letra
$origen = $PSScriptRoot
$destino = Join-Path $raizUsb 'Overhaul'

if (-not (Test-Path -LiteralPath $raizUsb)) {
    throw "La unidad ${letra}: no existe."
}
if (('{0}:' -f $letra) -eq $env:SystemDrive) {
    throw 'No se puede desplegar en la unidad del sistema.'
}

# Comprobar que el destino es un USB.
$esUsb = $false
$descripcion = 'tipo de disco desconocido'
try {
    $disco = Get-Partition -DriveLetter $letra -ErrorAction Stop | Get-Disk -ErrorAction Stop
    $esUsb = ($disco.BusType -eq 'USB')
    $descripcion = '{0}, {1:N1} GB, bus {2}' -f $disco.FriendlyName, ($disco.Size / 1GB), $disco.BusType
}
catch {
    Write-Warning "No se ha podido identificar el disco de ${letra}: ($($_.Exception.Message))."
}
if (-not $esUsb -and -not $Forzar) {
    throw "La unidad ${letra}: no parece un USB ($descripcion). Si estás seguro, repite con -Forzar."
}

$volumen = Get-Volume -DriveLetter $letra -ErrorAction SilentlyContinue
if ($volumen -and $volumen.FileSystem -ne 'exFAT') {
    Write-Warning "La unidad ${letra}: está en $($volumen.FileSystem), no en exFAT."
}

# PowerShell 5.1 necesita UTF-8 con BOM para leer bien tildes y eñes.
$sinBom = Get-ChildItem -LiteralPath (Join-Path $origen 'app') -Recurse -File |
    Where-Object { $_.Extension -in '.ps1', '.psm1' } |
    Where-Object {
        $bytes = [System.IO.File]::ReadAllBytes($_.FullName)
        -not ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
    }
if ($sinBom) {
    throw "Estos archivos no están guardados en UTF-8 con BOM:`n$(($sinBom.FullName) -join "`n")"
}

if (-not $PSCmdlet.ShouldProcess($destino, "Desplegar Overhaul desde $origen")) { return }

Write-Host "Desplegando Overhaul en $destino ($descripcion)..." -ForegroundColor Cyan

Invoke-Robocopy -Origen (Join-Path $origen 'app') -Destino (Join-Path $destino 'app') -Opciones '/MIR', '/XF', '.gitkeep'
Invoke-Robocopy -Origen $origen -Destino $destino -Opciones 'Iniciar.bat'

$opcionesConfig = @('/E', '/XF', '.gitkeep')
if (-not $SobrescribirConfig) { $opcionesConfig += '/XC', '/XN', '/XO' }
Invoke-Robocopy -Origen (Join-Path $origen 'config') -Destino (Join-Path $destino 'config') -Opciones $opcionesConfig

foreach ($carpeta in 'tools', 'logs', 'informes', 'backups') {
    $ruta = Join-Path $destino $carpeta
    if (-not (Test-Path -LiteralPath $ruta)) {
        New-Item -ItemType Directory -Path $ruta | Out-Null
    }
}

$textoConfig = if ($SobrescribirConfig) { 'sobrescrita' } else { 'solo archivos nuevos; la existente se conserva' }
Write-Host "Listo. Configuración: $textoConfig." -ForegroundColor Green
Write-Host "Para abrir Overhaul: $destino\Iniciar.bat"
