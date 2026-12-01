# Config.psm1 - Lectura y guardado de config\config.json.
# Los valores que falten en el archivo se completan con los valores por defecto.

$script:Utf8SinBom = New-Object System.Text.UTF8Encoding $false
$script:NivelesValidos = @('Debug', 'Info', 'Exito', 'Aviso', 'Error')

function Get-OverhaulDefaultConfig {
    [CmdletBinding()]
    param()
    [pscustomobject]@{
        Interfaz    = [pscustomobject]@{
            SeccionInicial    = 'Inicio'
            MaxLineasRegistro = 1000
        }
        Log         = [pscustomobject]@{
            NivelMinimo = 'Info'
        }
        TareaPrueba = [pscustomobject]@{
            DuracionSegundos = 20
        }
    }
}

function Merge-ConfigObject {
    param(
        [Parameter(Mandatory)] $Base,
        [Parameter(Mandatory)] $Valores
    )
    foreach ($propiedad in $Valores.PSObject.Properties) {
        $actual = $Base.PSObject.Properties[$propiedad.Name]
        $ambosObjetos = $actual -and
            ($actual.Value -is [System.Management.Automation.PSCustomObject]) -and
            ($propiedad.Value -is [System.Management.Automation.PSCustomObject])

        if ($ambosObjetos) {
            Merge-ConfigObject -Base $actual.Value -Valores $propiedad.Value
        }
        elseif ($actual) {
            $actual.Value = $propiedad.Value
        }
        else {
            $Base | Add-Member -NotePropertyName $propiedad.Name -NotePropertyValue $propiedad.Value
        }
    }
}

function Get-OverhaulConfig {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$Ruta
    )
    $config = Get-OverhaulDefaultConfig

    if (-not (Test-Path -LiteralPath $Ruta)) {
        Write-OverhaulLog "No existe $Ruta. Se crea con los valores por defecto." -Nivel Aviso
        Save-OverhaulConfig -Config $config -Ruta $Ruta
        return $config
    }

    try {
        $texto = Get-Content -LiteralPath $Ruta -Raw -Encoding UTF8
        if (-not [string]::IsNullOrWhiteSpace($texto)) {
            Merge-ConfigObject -Base $config -Valores ($texto | ConvertFrom-Json)
        }
    }
    catch {
        Write-OverhaulLog "config.json no es válido ($($_.Exception.Message)). Se usan los valores por defecto." -Nivel Error
        return (Get-OverhaulDefaultConfig)
    }

    if ($script:NivelesValidos -notcontains $config.Log.NivelMinimo) {
        Write-OverhaulLog "Log.NivelMinimo '$($config.Log.NivelMinimo)' no es válido. Se usa 'Info'." -Nivel Aviso
        $config.Log.NivelMinimo = 'Info'
    }
    $lineas = $config.Interfaz.MaxLineasRegistro -as [int]
    if (-not $lineas -or $lineas -lt 100) {
        $config.Interfaz.MaxLineasRegistro = 1000
    }
    $segundos = $config.TareaPrueba.DuracionSegundos -as [int]
    if (-not $segundos -or $segundos -lt 1 -or $segundos -gt 3600) {
        $config.TareaPrueba.DuracionSegundos = 20
    }
    $config
}

function Save-OverhaulConfig {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        $Config,

        [Parameter(Mandatory)]
        [string]$Ruta
    )
    $carpeta = Split-Path -Parent $Ruta
    if (-not (Test-Path -LiteralPath $carpeta)) {
        New-Item -ItemType Directory -Path $carpeta -Force | Out-Null
    }
    $json = $Config | ConvertTo-Json -Depth 10
    [System.IO.File]::WriteAllText($Ruta, $json, $script:Utf8SinBom)
}

Export-ModuleMember -Function Get-OverhaulDefaultConfig, Get-OverhaulConfig, Save-OverhaulConfig
