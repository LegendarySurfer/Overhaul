# Gui.ps1 - Ventana principal: carga los XAML, conecta los eventos y muestra mensajes y progreso.
# Se carga con dot-sourcing desde main.ps1 y usa el contexto compartido $script:Overhaul.

Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

$script:SeccionesMenu = @('Inicio', 'PrepararUSB', 'Equipo', 'Apps', 'Actualizar', 'Backup', 'Mantenimiento', 'Ebook', 'Ajustes')
# Botones que lanzan tareas: se desactivan mientras hay una en curso.
$script:BotonesDeTarea = @('BotonTareaPrueba')
$script:PincelesLog = @{}
$script:UltimoErrorTick = $null

function Import-OverhaulXaml {
    param(
        [Parameter(Mandatory)]
        [string]$Ruta
    )
    $texto = Get-Content -LiteralPath $Ruta -Raw -Encoding UTF8
    [System.Windows.Markup.XamlReader]::Parse($texto)
}

function New-OverhaulWindow {
    [CmdletBinding()]
    param()
    $ctx = $script:Overhaul
    $rutaGui = Join-Path $ctx.Rutas.App 'gui'

    $app = [System.Windows.Application]::Current
    if (-not $app) { $app = New-Object System.Windows.Application }
    $app.ShutdownMode = [System.Windows.ShutdownMode]::OnMainWindowClose
    $app.Resources.MergedDictionaries.Add((Import-OverhaulXaml -Ruta (Join-Path $rutaGui 'Estilos.xaml')))
    $app.Add_DispatcherUnhandledException({
        param($emisor, $evento)
        Write-OverhaulLog "Error inesperado en la interfaz: $($evento.Exception.Message)" -Nivel Error
        $evento.Handled = $true
    })

    $textoVentana = Get-Content -LiteralPath (Join-Path $rutaGui 'MainWindow.xaml') -Raw -Encoding UTF8
    $ventana = [System.Windows.Markup.XamlReader]::Parse($textoVentana)
    $ctx.Ventana = $ventana
    $c = $ctx.Controles
    foreach ($coincidencia in [regex]::Matches($textoVentana, 'x:Name="([^"]+)"')) {
        $nombre = $coincidencia.Groups[1].Value
        $c[$nombre] = $ventana.FindName($nombre)
    }

    foreach ($nivel in 'Hora', 'Debug', 'Info', 'Exito', 'Aviso', 'Error') {
        $script:PincelesLog[$nivel] = $ventana.FindResource("PincelLog$nivel")
    }

    # Datos del equipo
    $equipo = $ctx.Equipo
    $resumen = $ctx.Resumen
    $ventana.Title = 'Overhaul {0} · {1}' -f $ctx.Version, $equipo.NombreEquipo
    $c.TextoVersion.Text = 'v' + $ctx.Version
    $c.TextoEquipoMenu.Text = "$($equipo.NombreEquipo)`n$($equipo.Id)"
    $c.InfoNombre.Text = $equipo.NombreEquipo
    $c.InfoId.Text = if ($equipo.Origen -eq 'BIOS') {
        '{0}   (número de serie de la BIOS)' -f $equipo.Id
    }
    else {
        '{0}   (nombre del equipo: la BIOS no trae un número de serie válido)' -f $equipo.Id
    }
    $c.InfoModelo.Text = ('{0} {1}' -f $resumen.Fabricante, $resumen.Modelo).Trim()
    $c.InfoWindows.Text = '{0} {1} (compilación {2}, {3})' -f $resumen.Windows, $resumen.Version, $resumen.Compilacion, $resumen.Arquitectura
    $c.InfoCarpeta.Text = $ctx.Rutas.Raiz
    $c.InfoLog.Text = $ctx.RutaLog

    # Eventos
    foreach ($clave in $script:SeccionesMenu) {
        $c["Menu$clave"].Add_Checked({
            param($emisor)
            Show-OverhaulSection -Seccion $emisor.Name.Substring(4)
        })
    }
    $c.BotonTareaPrueba.Add_Click({ Start-OverhaulTestTask })
    $c.BotonCancelar.Add_Click({ Stop-OverhaulTask })
    $c.BotonAbrirLog.Add_Click({
        Start-Process -FilePath 'explorer.exe' -ArgumentList ('/select,"{0}"' -f $script:Overhaul.RutaLog)
    })

    $ventana.Add_Closing({
        param($emisor, $evento)
        if (-not (Test-OverhaulTaskRunning)) { return }
        $texto = "Hay una tarea en curso: «$($script:Overhaul.Tarea.Nombre)».`n`n¿Quieres cancelarla y salir?"
        $respuesta = [System.Windows.MessageBox]::Show($emisor, $texto, 'Overhaul',
            [System.Windows.MessageBoxButton]::YesNo, [System.Windows.MessageBoxImage]::Warning)
        if ($respuesta -ne [System.Windows.MessageBoxResult]::Yes) {
            $evento.Cancel = $true
            return
        }
        Stop-OverhaulTask -Esperar
        Update-OverhaulTask
    })
    $ventana.Add_Closed({
        $script:Overhaul.Temporizador.Stop()
        Write-OverhaulLog 'Sesión finalizada.'
        [void](Receive-OverhaulNotification -MaxMilisegundos 2000)
    })

    # El temporizador vacía la cola de mensajes y vigila la tarea en curso desde el hilo de la interfaz.
    $temporizador = New-Object System.Windows.Threading.DispatcherTimer
    $temporizador.Interval = [TimeSpan]::FromMilliseconds(100)
    $temporizador.Add_Tick({ Invoke-OverhaulTick })
    $ctx.Temporizador = $temporizador

    Set-OverhaulBusyState -Ocupado $false
    $inicial = [string]$ctx.Config.Interfaz.SeccionInicial
    if ($script:SeccionesMenu -notcontains $inicial) { $inicial = 'Inicio' }
    Show-OverhaulSection -Seccion $inicial
    $ventana
}

function Start-OverhaulGui {
    [CmdletBinding()]
    param()
    $ventana = New-OverhaulWindow
    $script:Overhaul.Temporizador.Start()
    [void][System.Windows.Application]::Current.Run($ventana)
}

function Show-OverhaulSection {
    param(
        [Parameter(Mandatory)]
        [string]$Seccion
    )
    $c = $script:Overhaul.Controles
    foreach ($clave in $script:SeccionesMenu) {
        $c["Seccion$clave"].Visibility = if ($clave -eq $Seccion) {
            [System.Windows.Visibility]::Visible
        }
        else {
            [System.Windows.Visibility]::Collapsed
        }
    }
    if (-not $c["Menu$Seccion"].IsChecked) { $c["Menu$Seccion"].IsChecked = $true }
}

function Set-OverhaulBusyState {
    param(
        [Parameter(Mandatory)]
        [bool]$Ocupado,

        [string]$Nombre = ''
    )
    $c = $script:Overhaul.Controles
    foreach ($boton in $script:BotonesDeTarea) { $c[$boton].IsEnabled = -not $Ocupado }
    $c.BotonCancelar.IsEnabled = $Ocupado
    $c.TextoPorcentaje.Text = ''
    $c.TextoTiempo.Text = ''
    if ($Ocupado) {
        $c.TextoTarea.Text = $Nombre
        $c.TextoEstado.Text = 'Iniciando…'
        $c.BarraProgreso.IsIndeterminate = $true
    }
    else {
        $c.TextoTarea.Text = 'Sin tareas en curso'
        $c.TextoEstado.Text = ''
        $c.BarraProgreso.IsIndeterminate = $false
        $c.BarraProgreso.Value = 0
    }
}

function Set-OverhaulProgress {
    param(
        [Parameter(Mandatory)]
        $Entrada
    )
    if (-not (Test-OverhaulTaskRunning)) { return }
    $c = $script:Overhaul.Controles
    if ($Entrada.Porcentaje -lt 0) {
        $c.BarraProgreso.IsIndeterminate = $true
        $c.TextoPorcentaje.Text = ''
    }
    else {
        $c.BarraProgreso.IsIndeterminate = $false
        $c.BarraProgreso.Value = $Entrada.Porcentaje
        $c.TextoPorcentaje.Text = '{0} %' -f $Entrada.Porcentaje
    }
    if ($Entrada.Estado) { $c.TextoEstado.Text = $Entrada.Estado }
}

function Add-OverhaulLogLine {
    param(
        [Parameter(Mandatory)]
        $Entrada
    )
    $documento = $script:Overhaul.Controles.Registro.Document

    $hora = [System.Windows.Documents.Run]::new($Entrada.Fecha.ToString('HH:mm:ss') + '  ')
    $hora.Foreground = $script:PincelesLog['Hora']
    $texto = [System.Windows.Documents.Run]::new([string]$Entrada.Mensaje)
    $texto.Foreground = $script:PincelesLog[$Entrada.Nivel]
    if ($Entrada.Nivel -eq 'Aviso' -or $Entrada.Nivel -eq 'Error') {
        $texto.FontWeight = [System.Windows.FontWeights]::SemiBold
    }

    $parrafo = New-Object System.Windows.Documents.Paragraph
    $parrafo.Margin = [System.Windows.Thickness]::new(0)
    $parrafo.Inlines.Add($hora)
    $parrafo.Inlines.Add($texto)
    $documento.Blocks.Add($parrafo)

    $maximo = [int]$script:Overhaul.Config.Interfaz.MaxLineasRegistro
    while ($documento.Blocks.Count -gt $maximo) {
        [void]$documento.Blocks.Remove($documento.Blocks.FirstBlock)
    }
}

function Invoke-OverhaulTick {
    try {
        $c = $script:Overhaul.Controles
        $registro = $c.Registro
        $estabaAlFinal = ($registro.VerticalOffset + $registro.ViewportHeight) -ge ($registro.ExtentHeight - 24)

        $hayLineas = $false
        foreach ($entrada in @(Receive-OverhaulNotification -MaxMilisegundos 40)) {
            if ($entrada.Tipo -eq 'Progreso') {
                Set-OverhaulProgress -Entrada $entrada
            }
            else {
                Add-OverhaulLogLine -Entrada $entrada
                $hayLineas = $true
            }
        }
        if ($hayLineas -and $estabaAlFinal) { $registro.ScrollToEnd() }

        # Solo se cierra la tarea cuando ya se han mostrado todos sus mensajes.
        if ($script:Overhaul.Cola.IsEmpty) { Update-OverhaulTask }

        $tarea = $script:Overhaul.Tarea
        if ($tarea) { $c.TextoTiempo.Text = ((Get-Date) - $tarea.Inicio).ToString('hh\:mm\:ss') }
    }
    catch {
        $mensaje = $_.Exception.Message
        if ($mensaje -ne $script:UltimoErrorTick) {
            $script:UltimoErrorTick = $mensaje
            Write-OverhaulLog "Error interno de la interfaz: $mensaje" -Nivel Error
        }
    }
}

function Start-OverhaulTestTask {
    $parametros = @{
        Segundos      = [int]$script:Overhaul.Config.TareaPrueba.DuracionSegundos
        ProvocarError = [bool]$script:Overhaul.Controles.CheckErrorPrueba.IsChecked
    }
    $accion = {
        param($Segundos, $ProvocarError)
        Invoke-SimulatedTask -Segundos $Segundos -ProvocarError:$ProvocarError
    }
    $alTerminar = {
        param($Resultado)
        if ($Resultado.Estado -eq 'Completada' -and $Resultado.Salida.Count -gt 0) {
            $datos = $Resultado.Salida[0]
            Write-OverhaulLog ('El módulo ha devuelto {0} elementos procesados en {1:N1} s.' -f $datos.Pasos, $datos.Duracion.TotalSeconds)
        }
    }
    [void](Start-OverhaulTask -Nombre 'Tarea de prueba' -Modulos 'Prueba' -Accion $accion -Parametros $parametros -AlTerminar $alTerminar)
}
