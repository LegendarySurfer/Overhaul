# Sistema.psm1 - Permisos, identificación del equipo, información básica y carpetas de trabajo.

# Números de serie de relleno que traen muchas placas y que no identifican nada.
$script:PatronSerieInvalida = '^(?:(.)\1*|none|null|n/?a|unknown|invalid|empty|default string|' +
    'system serial number|chassis serial number|base board serial number|serial ?number|' +
    'to be filled by o\.?e\.?m\.?|o\.?e\.?m\.?|not (?:specified|applicable|available|defined)|' +
    '123456789|0123456789|1234567890)$'

function Test-OverhaulAdmin {
    [CmdletBinding()]
    [OutputType([bool])]
    param()
    $identidad = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object System.Security.Principal.WindowsPrincipal $identidad
    $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Start-OverhaulElevated {
    <#
        Relanza un script en Windows PowerShell 5.1 como administrador.
        Lanza una excepción si el usuario cancela el aviso de UAC.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$RutaScript,

        [string[]]$ArgumentosExtra = @(),

        [switch]$MostrarConsola
    )
    $estilo = if ($MostrarConsola) { 'Normal' } else { 'Hidden' }
    $argumentos = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-STA', '-WindowStyle', $estilo,
        '-File', ('"{0}"' -f $RutaScript)) + $ArgumentosExtra

    Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -ArgumentList ($argumentos -join ' ') `
        -Verb RunAs -WindowStyle $estilo
}

function Get-OverhaulMachineId {
    <#
        Identificador del equipo para logs e informes: número de serie de la BIOS si es válido;
        si no, el nombre del equipo.
    #>
    [CmdletBinding()]
    param()
    $nombre = $env:COMPUTERNAME
    $serie = $null
    try {
        $serie = (Get-CimInstance -ClassName Win32_BIOS -ErrorAction Stop).SerialNumber
    }
    catch {
        $serie = $null
    }
    if ($serie) { $serie = $serie.Trim() }

    if ($serie -and $serie -notmatch $script:PatronSerieInvalida) {
        $id = $serie
        $origen = 'BIOS'
    }
    else {
        $id = $nombre
        $origen = 'NombreEquipo'
    }

    [pscustomobject]@{
        Id           = ($id -replace '[^A-Za-z0-9._-]', '_')
        Origen       = $origen
        NumeroSerie  = $serie
        NombreEquipo = $nombre
    }
}

function Get-OverhaulSystemSummary {
    [CmdletBinding()]
    param()
    $so = $null
    $cs = $null
    try { $so = Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction Stop } catch { $so = $null }
    try { $cs = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop } catch { $cs = $null }
    $cv = Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction SilentlyContinue

    $windows = if ($so) { ($so.Caption -replace '^Microsoft\s+', '').Trim() } else { $cv.ProductName }
    $version = if ($cv.DisplayVersion) { $cv.DisplayVersion } else { $cv.ReleaseId }
    $compilacion = if ($null -ne $cv.UBR) { '{0}.{1}' -f $cv.CurrentBuild, $cv.UBR } else { $cv.CurrentBuild }
    $arquitectura = if ($so) { $so.OSArchitecture } else { $env:PROCESSOR_ARCHITECTURE }
    $fabricante = if ($cs) { $cs.Manufacturer } else { '' }
    $modelo = if ($cs) { $cs.Model } else { '' }

    [pscustomobject]@{
        NombreEquipo    = $env:COMPUTERNAME
        Fabricante      = $fabricante
        Modelo          = $modelo
        Windows         = $windows
        Version         = $version
        Compilacion     = $compilacion
        Arquitectura    = $arquitectura
        PowerShell      = $PSVersionTable.PSVersion.ToString()
        EsAdministrador = (Test-OverhaulAdmin)
    }
}

function Initialize-OverhaulStorage {
    <#
        Devuelve las rutas de trabajo (todas relativas a la carpeta de Overhaul)
        y crea las que no existan.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Raiz
    )
    $rutas = [pscustomobject]@{
        Raiz         = $Raiz
        App          = Join-Path $Raiz 'app'
        Config       = Join-Path $Raiz 'config'
        Perfiles     = Join-Path $Raiz 'config\perfiles'
        Herramientas = Join-Path $Raiz 'tools'
        Logs         = Join-Path $Raiz 'logs'
        Informes     = Join-Path $Raiz 'informes'
        Backups      = Join-Path $Raiz 'backups'
    }
    foreach ($carpeta in @($rutas.Config, $rutas.Perfiles, $rutas.Herramientas, $rutas.Logs, $rutas.Informes, $rutas.Backups)) {
        if (-not (Test-Path -LiteralPath $carpeta)) {
            New-Item -ItemType Directory -Path $carpeta -Force | Out-Null
        }
    }
    $rutas
}

Export-ModuleMember -Function Test-OverhaulAdmin, Start-OverhaulElevated, Get-OverhaulMachineId,
    Get-OverhaulSystemSummary, Initialize-OverhaulStorage
