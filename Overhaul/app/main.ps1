#Requires -Version 5.1
<#
    Overhaul - punto de entrada. Se lanza desde Iniciar.bat.
    -Depurar: deja la consola visible y registra también los mensajes de depuración.
#>
[CmdletBinding()]
param(
    [switch]$Depurar
)

$ErrorActionPreference = 'Stop'
$VersionOverhaul = '0.1.0'

Add-Type -AssemblyName PresentationFramework

function Show-OverhaulMessage {
    param(
        [Parameter(Mandatory)]
        [string]$Texto,

        [System.Windows.MessageBoxImage]$Icono = [System.Windows.MessageBoxImage]::Information
    )
    [void][System.Windows.MessageBox]::Show($Texto, 'Overhaul', [System.Windows.MessageBoxButton]::OK, $Icono)
}

$mutex = $null
$propietario = $false
try {
    $rutaApp = $PSScriptRoot
    Import-Module (Join-Path $rutaApp 'core\Sistema.psm1') -Force -DisableNameChecking

    # Auto-elevación: se relanza como administrador y esta instancia termina.
    if (-not (Test-OverhaulAdmin)) {
        $extra = @()
        if ($Depurar) { $extra += '-Depurar' }
        try {
            Start-OverhaulElevated -RutaScript $PSCommandPath -ArgumentosExtra $extra -MostrarConsola:$Depurar
        }
        catch {
            Show-OverhaulMessage -Texto 'Overhaul necesita permisos de administrador. Vuelve a abrirlo y acepta el aviso de Windows.' -Icono Warning
        }
        exit
    }

    if ([System.Threading.Thread]::CurrentThread.GetApartmentState() -ne [System.Threading.ApartmentState]::STA) {
        throw 'La interfaz necesita PowerShell en modo STA. Abre Overhaul con Iniciar.bat.'
    }

    # Una sola instancia por equipo.
    $mutex = New-Object System.Threading.Mutex($false, 'Global\Overhaul')
    try {
        $propietario = $mutex.WaitOne(0)
    }
    catch [System.Threading.AbandonedMutexException] {
        $propietario = $true
    }
    if (-not $propietario) {
        Show-OverhaulMessage -Texto 'Overhaul ya está abierto en este equipo.'
        exit
    }

    Import-Module (Join-Path $rutaApp 'core\Log.psm1') -Force -DisableNameChecking
    Import-Module (Join-Path $rutaApp 'core\Config.psm1') -Force -DisableNameChecking

    $rutas = Initialize-OverhaulStorage -Raiz (Split-Path -Parent $rutaApp)
    $equipo = Get-OverhaulMachineId
    $cola = New-Object 'System.Collections.Concurrent.ConcurrentQueue[object]'
    $rutaLog = Initialize-OverhaulLog -Directorio $rutas.Logs -IdEquipo $equipo.Id
    Register-OverhaulNotifier -Cola $cola

    $config = Get-OverhaulConfig -Ruta (Join-Path $rutas.Config 'config.json')
    if ($Depurar) { $config.Log.NivelMinimo = 'Debug' }
    Register-OverhaulNotifier -Cola $cola -NivelMinimo $config.Log.NivelMinimo

    $resumen = Get-OverhaulSystemSummary
    $origenId = if ($equipo.Origen -eq 'BIOS') { 'número de serie de la BIOS' } else { 'nombre del equipo; la BIOS no trae un número de serie válido' }
    Write-OverhaulLog ('Overhaul {0}: sesión iniciada.' -f $VersionOverhaul)
    Write-OverhaulLog ('Equipo: {0} · ID: {1} ({2}).' -f $equipo.NombreEquipo, $equipo.Id, $origenId)
    Write-OverhaulLog ('Fabricante y modelo: {0} {1}.' -f $resumen.Fabricante, $resumen.Modelo)
    Write-OverhaulLog ('Windows: {0} {1} (compilación {2}, {3}).' -f $resumen.Windows, $resumen.Version, $resumen.Compilacion, $resumen.Arquitectura)
    Write-OverhaulLog ('PowerShell {0} · carpeta de Overhaul: {1}' -f $resumen.PowerShell, $rutas.Raiz) -Nivel Debug

    # Contexto compartido por Gui.ps1 y Tareas.ps1.
    $Overhaul = @{
        Version      = $VersionOverhaul
        Rutas        = $rutas
        Config       = $config
        Equipo       = $equipo
        Resumen      = $resumen
        RutaLog      = $rutaLog
        Cola         = $cola
        Controles    = @{}
        Ventana      = $null
        Temporizador = $null
        Tarea        = $null
    }

    . (Join-Path $rutaApp 'gui\Tareas.ps1')
    . (Join-Path $rutaApp 'gui\Gui.ps1')
    Start-OverhaulGui
}
catch {
    $mensaje = $_.Exception.Message
    try {
        Write-OverhaulLog "Error fatal: $mensaje" -Nivel Error
        if ($_.ScriptStackTrace) { Write-OverhaulLog $_.ScriptStackTrace -Nivel Error }
        [void](Receive-OverhaulNotification -MaxMilisegundos 2000)
    }
    catch {
        # Si el log aún no estaba listo, solo queda el aviso en pantalla.
    }
    Show-OverhaulMessage -Texto "Overhaul se ha cerrado por un error:`n`n$mensaje" -Icono Error
    exit 1
}
finally {
    if ($mutex) {
        if ($propietario) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}
