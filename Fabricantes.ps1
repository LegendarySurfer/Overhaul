#Requires -Version 5.1
<#
.SYNOPSIS
    Rehace la lista de fabricantes que lleva Overhaul dentro (src\Overhaul\Services\Network\fabricantes.gz).

.DESCRIPTION
    Descarga los tres registros oficiales del IEEE (MA-L, MA-M y MA-S) y los junta en un archivo comprimido con una
    línea por prefijo: «PREFIJO<tab>nombre oficial». Con esa copia, el escáner de red sabe la marca de cada aparato sin
    internet; si hay internet, Overhaul además descarga los registros cada 90 días (ver Vendors.cs).
    Conviene ejecutarlo antes de publicar una versión, de vez en cuando: los registros crecen cada semana.

.EXAMPLE
    .\Fabricantes.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$registros = @(
    'https://standards-oui.ieee.org/oui/oui.csv',
    'https://standards-oui.ieee.org/oui28/mam.csv',
    'https://standards-oui.ieee.org/oui36/oui36.csv'
)
$destino = Join-Path $PSScriptRoot 'src\Overhaul\Services\Network\fabricantes.gz'
$temporal = Join-Path ([IO.Path]::GetTempPath()) "overhaul-fabricantes-$PID"
New-Item -ItemType Directory -Force $temporal | Out-Null

try {
    $prefijos = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    foreach ($url in $registros) {
        $archivo = Join-Path $temporal ([IO.Path]::GetFileName($url))
        Write-Host "Descargando $url…"
        # El servidor del IEEE rechaza algunos agentes (el de PowerShell, el de curl): con el de Overhaul responde.
        Invoke-WebRequest -Uri $url -OutFile $archivo -UserAgent 'Overhaul' -UseBasicParsing
        foreach ($fila in Import-Csv -Path $archivo -Encoding UTF8) {
            $prefijo = $fila.Assignment.Trim().ToUpperInvariant()
            $nombre = ($fila.'Organization Name' -replace '\s+', ' ').Trim()
            if ($prefijo -match '^[0-9A-F]+$' -and $prefijo.Length -in 6, 7, 9 -and $nombre) { $prefijos[$prefijo] = $nombre }
        }
    }

    $claves = [string[]]$prefijos.Keys
    [Array]::Sort($claves, [StringComparer]::Ordinal)
    $texto = [Text.StringBuilder]::new()
    foreach ($clave in $claves) { [void]$texto.Append($clave).Append("`t").Append($prefijos[$clave]).Append("`n") }
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes($texto.ToString())

    $salida = [IO.File]::Create($destino)
    try {
        $gzip = [IO.Compression.GZipStream]::new($salida, [IO.Compression.CompressionLevel]::Optimal)
        $gzip.Write($bytes, 0, $bytes.Length)
        $gzip.Dispose()
    }
    finally {
        $salida.Dispose()
    }
    Write-Host ("Listo: {0:N0} prefijos en {1} ({2:N0} KB)." -f $claves.Count, $destino, ((Get-Item $destino).Length / 1KB))
}
finally {
    Remove-Item -Recurse -Force $temporal -ErrorAction SilentlyContinue
}
