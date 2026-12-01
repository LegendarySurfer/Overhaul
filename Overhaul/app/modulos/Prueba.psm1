# Prueba.psm1 - Tarea simulada para comprobar que las tareas en segundo plano no congelan la ventana.
# Sirve también de plantilla: un módulo recibe parámetros, notifica con Write-OverhaulLog /
# Write-OverhaulProgress y devuelve un objeto. Nunca escribe en pantalla ni pide datos.

function Invoke-SimulatedTask {
    [CmdletBinding()]
    param(
        [ValidateRange(1, 3600)]
        [int]$Segundos = 20,

        [switch]$ProvocarError
    )
    $inicio = Get-Date
    Write-OverhaulLog "Tarea simulada de unos $Segundos segundos."

    Write-OverhaulProgress -Estado 'Preparando…'
    Start-Sleep -Seconds 2

    $pasos = $Segundos * 4
    for ($paso = 1; $paso -le $pasos; $paso++) {
        Start-Sleep -Milliseconds 250

        if ($ProvocarError -and $paso -eq [int]($pasos / 2)) {
            throw 'Error simulado a mitad de la tarea.'
        }

        $porcentaje = [int][math]::Floor($paso * 100 / $pasos)
        Write-OverhaulProgress -Porcentaje $porcentaje -Estado ('Procesando elemento {0} de {1}' -f $paso, $pasos)

        if ($paso -eq [int]($pasos * 3 / 4)) {
            Write-OverhaulLog "El elemento $paso ha tardado más de lo normal (aviso simulado)." -Nivel Aviso
        }
        elseif ($paso % 20 -eq 0) {
            Write-OverhaulLog ('Procesados {0} de {1} elementos.' -f $paso, $pasos)
        }
    }

    Write-OverhaulLog 'Tarea simulada terminada.' -Nivel Exito
    [pscustomobject]@{
        Pasos    = $pasos
        Duracion = (Get-Date) - $inicio
    }
}

Export-ModuleMember -Function Invoke-SimulatedTask
