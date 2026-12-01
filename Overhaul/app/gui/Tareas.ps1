# Tareas.ps1 - Ejecuta tareas largas en un runspace aparte para que la ventana no se congele.
# Se carga con dot-sourcing desde main.ps1 y usa el contexto compartido $script:Overhaul.
#
# Cada tarea tiene su propio runspace con los módulos de core\ y los de modulos\ que pida.
# Los mensajes y el progreso llegan a la interfaz por la cola común (ver core\Log.psm1).
# Un DispatcherTimer en Gui.ps1 llama a Update-OverhaulTask para detectar cuándo termina.
# Solo se ejecuta una tarea a la vez.

$script:EnvoltorioTarea = {
    param($Modulos, $Cola, $NivelMinimo, $TextoAccion, $Parametros)
    Import-Module -Name $Modulos -Global -Force -DisableNameChecking
    Register-OverhaulNotifier -Cola $Cola -NivelMinimo $NivelMinimo
    $accion = [scriptblock]::Create($TextoAccion)
    & $accion @Parametros
}.ToString()

function Test-OverhaulTaskRunning {
    [OutputType([bool])]
    param()
    $null -ne $script:Overhaul.Tarea
}

function Start-OverhaulTask {
    <#
        Lanza una tarea en segundo plano. Devuelve $true si se ha iniciado.
        -Accion se ejecuta en otro runspace: no puede usar variables de la interfaz,
        solo lo que reciba en -Parametros.
        -AlTerminar se ejecuta en el hilo de la interfaz con un objeto de resultado
        (Nombre, Estado, Salida, Error, Duracion).
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)]
        [string]$Nombre,

        [Parameter(Mandatory)]
        [scriptblock]$Accion,

        [hashtable]$Parametros = @{},

        # Nombres de archivos de app\modulos sin extensión, por ejemplo 'Prueba'.
        [string[]]$Modulos = @(),

        [scriptblock]$AlTerminar
    )
    if (Test-OverhaulTaskRunning) {
        Write-OverhaulLog "No se puede iniciar «$Nombre»: ya está en curso «$($script:Overhaul.Tarea.Nombre)»." -Nivel Aviso
        return $false
    }

    $rutaApp = $script:Overhaul.Rutas.App
    $rutasModulos = @(
        (Join-Path $rutaApp 'core\Log.psm1'),
        (Join-Path $rutaApp 'core\Config.psm1'),
        (Join-Path $rutaApp 'core\Sistema.psm1')
    )
    foreach ($modulo in $Modulos) {
        $ruta = Join-Path $rutaApp "modulos\$modulo.psm1"
        if (-not (Test-Path -LiteralPath $ruta)) {
            Write-OverhaulLog "No se puede iniciar «$Nombre»: no existe el módulo $ruta." -Nivel Error
            return $false
        }
        $rutasModulos += $ruta
    }

    $estado = [System.Management.Automation.Runspaces.InitialSessionState]::CreateDefault()
    $estado.ExecutionPolicy = [Microsoft.PowerShell.ExecutionPolicy]::Bypass
    $estado.Variables.Add((New-Object System.Management.Automation.Runspaces.SessionStateVariableEntry(
        'ErrorActionPreference', [System.Management.Automation.ActionPreference]::Stop, '')))
    $estado.Variables.Add((New-Object System.Management.Automation.Runspaces.SessionStateVariableEntry(
        'ProgressPreference', [System.Management.Automation.ActionPreference]::SilentlyContinue, '')))

    $runspace = $null
    $ps = $null
    try {
        $runspace = [System.Management.Automation.Runspaces.RunspaceFactory]::CreateRunspace($estado)
        $runspace.ApartmentState = [System.Threading.ApartmentState]::STA
        $runspace.ThreadOptions = [System.Management.Automation.Runspaces.PSThreadOptions]::ReuseThread
        $runspace.Open()

        $ps = [System.Management.Automation.PowerShell]::Create()
        $ps.Runspace = $runspace
        [void]$ps.AddScript($script:EnvoltorioTarea)
        [void]$ps.AddParameters(@{
            Modulos     = [string[]]$rutasModulos
            Cola        = $script:Overhaul.Cola
            NivelMinimo = [string]$script:Overhaul.Config.Log.NivelMinimo
            TextoAccion = $Accion.ToString()
            Parametros  = $Parametros
        })

        $script:Overhaul.Tarea = [pscustomobject]@{
            Nombre     = $Nombre
            PowerShell = $ps
            Runspace   = $runspace
            Handle     = $null
            Inicio     = Get-Date
            AlTerminar = $AlTerminar
            Cancelando = $false
        }
        Set-OverhaulBusyState -Ocupado $true -Nombre $Nombre
        Write-OverhaulLog "Iniciando «$Nombre»."
        $script:Overhaul.Tarea.Handle = $ps.BeginInvoke()
        $true
    }
    catch {
        Write-OverhaulLog "No se puede iniciar «$Nombre»: $($_.Exception.Message)" -Nivel Error
        if ($ps) { $ps.Dispose() }
        if ($runspace) { $runspace.Dispose() }
        $script:Overhaul.Tarea = $null
        Set-OverhaulBusyState -Ocupado $false
        $false
    }
}

function Stop-OverhaulTask {
    <#
        Pide la cancelación de la tarea en curso. Con -Esperar bloquea hasta que se detenga
        (solo para el cierre de la ventana).
    #>
    [CmdletBinding()]
    param(
        [switch]$Esperar
    )
    $tarea = $script:Overhaul.Tarea
    if (-not $tarea) { return }

    if (-not $tarea.Cancelando) {
        $tarea.Cancelando = $true
        Write-OverhaulLog "Cancelando «$($tarea.Nombre)»…" -Nivel Aviso
    }
    if ($Esperar) {
        $tarea.PowerShell.Stop()
    }
    else {
        [void]$tarea.PowerShell.BeginStop($null, $null)
    }
}

function Update-OverhaulTask {
    <#
        Si la tarea en curso ha terminado, registra el resultado, libera el runspace,
        restaura la interfaz y llama a su bloque -AlTerminar.
    #>
    [CmdletBinding()]
    param()
    $tarea = $script:Overhaul.Tarea
    if (-not $tarea -or -not $tarea.Handle -or -not $tarea.Handle.IsCompleted) { return }

    $ps = $tarea.PowerShell
    $salida = @()
    try {
        $salida = @($ps.EndInvoke($tarea.Handle))
    }
    catch {
        # El motivo real queda en InvocationStateInfo.
        $salida = @()
    }
    $info = $ps.InvocationStateInfo
    $duracion = (Get-Date) - $tarea.Inicio
    $textoDuracion = $duracion.ToString('hh\:mm\:ss')
    $mensajeError = $null

    foreach ($aviso in $ps.Streams.Warning) {
        Write-OverhaulLog $aviso.Message -Nivel Aviso
    }
    foreach ($registro in $ps.Streams.Error) {
        Write-OverhaulLog $registro.Exception.Message -Nivel Error
    }

    switch ($info.State.ToString()) {
        'Completed' {
            $estadoFinal = 'Completada'
            Write-OverhaulLog "«$($tarea.Nombre)» completada en $textoDuracion." -Nivel Exito
        }
        'Stopped' {
            $estadoFinal = 'Cancelada'
            Write-OverhaulLog "«$($tarea.Nombre)» cancelada tras $textoDuracion." -Nivel Aviso
        }
        default {
            $estadoFinal = 'Error'
            $mensajeError = if ($info.Reason) { $info.Reason.Message } else { 'Error desconocido.' }
            Write-OverhaulLog "«$($tarea.Nombre)» ha fallado: $mensajeError" -Nivel Error
            $registroError = $null
            if ($info.Reason -is [System.Management.Automation.IContainsErrorRecord]) {
                $registroError = $info.Reason.ErrorRecord
            }
            if ($registroError -and $registroError.ScriptStackTrace) {
                Write-OverhaulLog "Detalle: $($registroError.ScriptStackTrace)" -Nivel Debug
            }
        }
    }

    $ps.Dispose()
    $tarea.Runspace.Dispose()
    $script:Overhaul.Tarea = $null
    Set-OverhaulBusyState -Ocupado $false

    if ($tarea.AlTerminar) {
        $resultado = [pscustomobject]@{
            Nombre   = $tarea.Nombre
            Estado   = $estadoFinal
            Salida   = $salida
            Error    = $mensajeError
            Duracion = $duracion
        }
        try {
            $null = & $tarea.AlTerminar $resultado
        }
        catch {
            Write-OverhaulLog "Error al procesar el resultado de «$($tarea.Nombre)»: $($_.Exception.Message)" -Nivel Error
        }
    }
}
