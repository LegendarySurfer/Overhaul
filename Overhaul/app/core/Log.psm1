# Log.psm1 - Registro de la sesión y notificaciones (mensajes y progreso) hacia la interfaz.
#
# Todos los mensajes, vengan del hilo de la interfaz o de una tarea en segundo plano, se encolan
# en una cola compartida (ConcurrentQueue). La interfaz la vacía periódicamente con
# Receive-OverhaulNotification, que además escribe las líneas en el archivo de log.
# Así hay un único escritor del archivo y ningún módulo toca la pantalla.

$script:Niveles = @{ Debug = 0; Info = 1; Exito = 1; Aviso = 2; Error = 3 }
$script:Cola = $null
$script:NivelMinimo = 1
$script:RutaLog = $null
$script:FalloEscritura = $false
$script:Utf8ConBom = New-Object System.Text.UTF8Encoding $true

function Register-OverhaulNotifier {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [System.Collections.Concurrent.ConcurrentQueue[object]]$Cola,

        [ValidateSet('Debug', 'Info', 'Exito', 'Aviso', 'Error')]
        [string]$NivelMinimo = 'Info'
    )
    $script:Cola = $Cola
    $script:NivelMinimo = $script:Niveles[$NivelMinimo]
}

function Write-OverhaulLog {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory, Position = 0)]
        [AllowEmptyString()]
        [string]$Mensaje,

        [Parameter(Position = 1)]
        [ValidateSet('Debug', 'Info', 'Exito', 'Aviso', 'Error')]
        [string]$Nivel = 'Info'
    )
    if ($script:Niveles[$Nivel] -lt $script:NivelMinimo) { return }

    $entrada = [pscustomobject]@{
        Tipo    = 'Log'
        Fecha   = Get-Date
        Nivel   = $Nivel
        Mensaje = $Mensaje
    }
    if ($script:Cola) {
        $script:Cola.Enqueue($entrada)
    }
    else {
        # Sin interfaz (por ejemplo, probando un módulo en consola): visible con -Verbose.
        Write-Verbose ('[{0}] {1}' -f $Nivel, $Mensaje)
    }
}

function Write-OverhaulProgress {
    [CmdletBinding()]
    param(
        # -1 = progreso indeterminado.
        [ValidateRange(-1, 100)]
        [int]$Porcentaje = -1,

        [string]$Estado = ''
    )
    $entrada = [pscustomobject]@{
        Tipo       = 'Progreso'
        Fecha      = Get-Date
        Porcentaje = $Porcentaje
        Estado     = $Estado
    }
    if ($script:Cola) {
        $script:Cola.Enqueue($entrada)
        return
    }
    $texto = if ($Estado) { $Estado } else { 'En curso' }
    if ($Porcentaje -ge 0) {
        Write-Progress -Activity 'Overhaul' -Status $texto -PercentComplete $Porcentaje
    }
    else {
        Write-Progress -Activity 'Overhaul' -Status $texto
    }
}

function Initialize-OverhaulLog {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [string]$Directorio,

        [Parameter(Mandatory)]
        [string]$IdEquipo
    )
    if (-not (Test-Path -LiteralPath $Directorio)) {
        New-Item -ItemType Directory -Path $Directorio -Force | Out-Null
    }
    $nombre = '{0}_{1:yyyy-MM-dd_HH-mm-ss}.log' -f $IdEquipo, (Get-Date)
    $script:RutaLog = Join-Path $Directorio $nombre
    $script:FalloEscritura = $false
    [System.IO.File]::WriteAllText($script:RutaLog, '', $script:Utf8ConBom)
    $script:RutaLog
}

function Get-OverhaulLogPath {
    [CmdletBinding()]
    [OutputType([string])]
    param()
    $script:RutaLog
}

function Receive-OverhaulNotification {
    <#
        Vacía la cola (como mucho durante MaxMilisegundos), escribe los mensajes en el archivo
        de log y devuelve todas las entradas (mensajes y progreso) para que la interfaz las muestre.
        Solo debe llamarse desde el hilo de la interfaz.
    #>
    [CmdletBinding()]
    param(
        [ValidateRange(1, 60000)]
        [int]$MaxMilisegundos = 50
    )
    if (-not $script:Cola) { return }

    $reloj = [System.Diagnostics.Stopwatch]::StartNew()
    $lineas = New-Object System.Text.StringBuilder
    $entrada = $null
    while ($reloj.ElapsedMilliseconds -lt $MaxMilisegundos -and $script:Cola.TryDequeue([ref]$entrada)) {
        if ($entrada.Tipo -eq 'Log') {
            [void]$lineas.AppendFormat('{0:yyyy-MM-dd HH:mm:ss}  {1,-5}  {2}', $entrada.Fecha, $entrada.Nivel.ToUpperInvariant(), $entrada.Mensaje)
            [void]$lineas.AppendLine()
        }
        $entrada
    }

    if ($lineas.Length -gt 0 -and $script:RutaLog) {
        try {
            [System.IO.File]::AppendAllText($script:RutaLog, $lineas.ToString(), $script:Utf8ConBom)
        }
        catch {
            if (-not $script:FalloEscritura) {
                $script:FalloEscritura = $true
                Write-OverhaulLog "No se puede escribir en el archivo de log: $($_.Exception.Message)" -Nivel Error
            }
        }
    }
}

Export-ModuleMember -Function Register-OverhaulNotifier, Write-OverhaulLog, Write-OverhaulProgress,
    Initialize-OverhaulLog, Get-OverhaulLogPath, Receive-OverhaulNotification
