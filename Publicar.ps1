#Requires -Version 5.1
<#
.SYNOPSIS
    Genera Overhaul.exe portable (un único archivo, sin instalar nada) y, si se indica, lo copia a un USB o lo publica
    como versión nueva en GitHub, firmado para que Overhaul pueda actualizarse solo.

.DESCRIPTION
    Con -GitHub, firma el exe con la clave privada de las actualizaciones (fuera del repositorio, en
    %USERPROFILE%\.overhaul\clave-actualizaciones.pem) y crea la versión v<Version> en GitHub con Overhaul.exe. La firma
    va al final de las notas, en la línea «Firma de Overhaul.exe: `…`», y también en Overhaul.exe.sig, que es lo único que
    entienden los Overhaul publicados hasta la 0.3.1: se sube mientras quede alguno (con -SinSig ya no). Overhaul solo
    instala versiones cuya firma cuadra con la clave pública que lleva dentro
    (src\Overhaul\Services\SelfUpdate\clave-publica.pem). La versión es la de <Version> en Overhaul.csproj: súbela antes.

    Firmar necesita PowerShell 7 (si se abre con Windows PowerShell, el script se vuelve a lanzar con pwsh).

.EXAMPLE
    .\Publicar.ps1            # deja el exe en .\publish
.EXAMPLE
    .\Publicar.ps1 -Unidad E  # además lo copia a E:\Overhaul
.EXAMPLE
    .\Publicar.ps1 -GitHub    # además lo firma y lo publica como versión nueva en GitHub
.EXAMPLE
    .\Publicar.ps1 -GitHub -Notas "- Arreglado el arranque desde USB"
.EXAMPLE
    .\Publicar.ps1 -GitHub -SinSig  # sin Overhaul.exe.sig: cuando ya nadie tenga una 0.3 o anterior
.EXAMPLE
    .\Publicar.ps1 -GenerarClave  # solo una vez: crea la clave de las actualizaciones
#>
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z]:?\\?$')]
    [string]$Unidad,

    [switch]$GitHub,

    # Lo que cambia en esta versión (Markdown). Si no se indica, su sección de docs\NOVEDADES.md («## 1.2.3») y, si no
    # la tiene, la lista de commits desde la versión anterior. La línea de la firma la añade el script al final.
    [string]$Notas,

    # No subir Overhaul.exe.sig (la firma va igualmente en las notas). Los Overhaul hasta la 0.3.1 solo leen ese archivo:
    # sin él no se pueden actualizar solos a esta versión.
    [switch]$SinSig,

    [switch]$GenerarClave,

    [string]$Clave = (Join-Path $env:USERPROFILE '.overhaul\clave-actualizaciones.pem')
)

$ErrorActionPreference = 'Stop'
$repositorio = 'LegendarySurfer/Overhaul'
$proyecto = Join-Path $PSScriptRoot 'src\Overhaul'
$clavePublica = Join-Path $proyecto 'Services\SelfUpdate\clave-publica.pem'
$salida = Join-Path $PSScriptRoot 'publish'
$exe = Join-Path $salida 'Overhaul.exe'
$firma = "$exe.sig"

# Firmar usa ECDsa.ImportFromPem, que Windows PowerShell 5.1 (.NET Framework) no tiene.
if (($GitHub -or $GenerarClave) -and $PSVersionTable.PSVersion.Major -lt 7) {
    if (-not (Get-Command pwsh -ErrorAction SilentlyContinue)) {
        throw 'Firmar necesita PowerShell 7: instálalo con «winget install Microsoft.PowerShell» y vuelve a intentarlo.'
    }
    $argumentos = @('-NoProfile', '-File', $PSCommandPath)
    foreach ($parametro in $PSBoundParameters.GetEnumerator()) {
        if ($parametro.Value -is [System.Management.Automation.SwitchParameter]) {
            if ($parametro.Value.IsPresent) { $argumentos += "-$($parametro.Key)" }
        }
        else { $argumentos += "-$($parametro.Key)", $parametro.Value }
    }
    & pwsh @argumentos
    exit $LASTEXITCODE
}

# ---- La clave de las actualizaciones (una sola vez) ----

if ($GenerarClave) {
    if (Test-Path -LiteralPath $Clave) {
        throw "Ya hay una clave en $Clave. No se genera otra: las versiones firmadas con otra clave no se podrían instalar desde Overhaul."
    }
    if (Test-Path -LiteralPath $clavePublica) {
        throw "Ya hay una clave pública en $clavePublica, pero no está su clave privada ($Clave). Antes de nada, búscala en el " +
              'equipo desde el que publicaste la última versión (en %USERPROFILE%\.overhaul) o en tu copia de seguridad, y cópiala aquí. ' +
              'Solo si de verdad se ha perdido, borra la pública y vuelve a generarlas: los Overhaul ya instalados no aceptarán las ' +
              'versiones nuevas y habrá que actualizarlos a mano una vez.'
    }
    $ecdsa = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    New-Item -ItemType Directory -Path (Split-Path $Clave) -Force | Out-Null
    [System.IO.File]::WriteAllText($Clave, $ecdsa.ExportPkcs8PrivateKeyPem() + "`n")
    [System.IO.File]::WriteAllText($clavePublica, $ecdsa.ExportSubjectPublicKeyInfoPem() + "`n")
    Write-Host "Clave privada: $Clave" -ForegroundColor Green
    Write-Host "Clave pública: $clavePublica (va dentro de Overhaul.exe; súbela al repositorio)" -ForegroundColor Green
    Write-Host 'Guarda una copia de la clave privada en un sitio seguro (un gestor de contraseñas, otro disco): sin ella no se pueden publicar versiones que Overhaul acepte. No la subas nunca a GitHub.' -ForegroundColor Yellow
    return
}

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

function Invoke-Git {
    $resultado = & git -C $PSScriptRoot @args 2>$null
    if ($LASTEXITCODE -ne 0) { return $null }
    return $resultado
}

# La firma va al final de las notas, en una línea que Overhaul busca («Firma de Overhaul.exe: `…`», en base64). GitHub la
# enseña también en la página de la versión, que es lo que mira Overhaul cuando GitHub limita las consultas a su API.
$marcaFirma = '(?m)^\s*Firma de Overhaul\.exe:'
function Add-Firma([string]$Texto, [string]$Firma) {
    if ($Texto -match $marcaFirma) { throw 'Las notas ya llevan una línea «Firma de Overhaul.exe:»: quítala, que la pone el script.' }
    return $Texto.TrimEnd() + "`n`n---`n`nFirma de Overhaul.exe: ``$Firma``" + "`n"
}

# Las notas de una versión en docs\NOVEDADES.md: lo que hay entre su título («## 1.2.3») y el de la siguiente versión.
# Vacío si el archivo no está o no tiene esa versión.
function Get-NotasDeNovedades([string]$Archivo, [string]$Version) {
    if (-not (Test-Path -LiteralPath $Archivo)) { return '' }
    $texto = [System.IO.File]::ReadAllText($Archivo).Replace("`r`n", "`n")
    $patron = '(?ms)^##[ \t]+v?' + [regex]::Escape($Version) + '(?![\w.-])[^\n]*\n(?<notas>.*?)(?=^##[ \t]|\z)'
    $encontrado = [regex]::Match($texto, $patron)
    if (-not $encontrado.Success) { return '' }
    return $encontrado.Groups['notas'].Value.Trim()
}

if ($Unidad) {
    $letra = $Unidad.Substring(0, 1).ToUpperInvariant()
    if (-not (Test-Path "${letra}:\")) { throw "La unidad ${letra}: no existe." }
    if ("${letra}:" -eq $env:SystemDrive) { throw 'No se puede copiar a la unidad del sistema.' }
    $destino = "${letra}:\Overhaul"
    Assert-FileNotInUse (Join-Path $destino 'Overhaul.exe')
}

if ($GitHub) {
    # Antes de compilar, lo que impediría publicar: así no se espera a la compilación para nada.
    $version = ([xml](Get-Content -LiteralPath (Join-Path $proyecto 'Overhaul.csproj') -Raw)).Project.PropertyGroup.Version |
        Where-Object { $_ } | Select-Object -First 1
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "La versión de Overhaul.csproj («$version») no es del tipo 1.2.3." }
    $etiqueta = "v$version"
    if (-not (Test-Path -LiteralPath $Clave)) {
        throw "No está la clave de las actualizaciones ($Clave). Si es la primera vez, genérala con .\Publicar.ps1 -GenerarClave."
    }
    if (-not (Test-Path -LiteralPath $clavePublica)) { throw "Falta la clave pública ($clavePublica)." }
    if (Invoke-Git status --porcelain) { throw 'Hay cambios sin guardar en git: haz commit antes de publicar (la versión tiene que corresponder a un commit).' }
    $rama = Invoke-Git rev-parse --abbrev-ref HEAD
    if ((Invoke-Git rev-parse HEAD) -ne (Invoke-Git rev-parse '@{u}')) {
        throw "La rama $rama no está subida a GitHub tal cual: haz git push antes de publicar."
    }
    if (Invoke-Git ls-remote --tags origin "refs/tags/$etiqueta") {
        throw "La versión $version ya está publicada en GitHub. Sube <Version> en src\Overhaul\Overhaul.csproj y haz commit."
    }
    if (-not $Notas) {
        $Notas = Get-NotasDeNovedades (Join-Path $PSScriptRoot 'docs\NOVEDADES.md') $version
        if ($Notas) { Write-Host "Notas: las de la $version en docs\NOVEDADES.md" -ForegroundColor Green }
        else { Write-Host "docs\NOVEDADES.md no tiene la $version («## $version»): las notas serán la lista de commits." -ForegroundColor Yellow }
    }
    if ($Notas -match $marcaFirma) { throw 'Las notas ya llevan una línea «Firma de Overhaul.exe:»: quítala, que la pone el script.' }
}
Assert-FileNotInUse $exe

dotnet publish $proyecto -c Release -o $salida --nologo
if ($LASTEXITCODE -ne 0) { throw 'La publicación ha fallado.' }

Write-Host ('Generado {0} ({1:N0} MB)' -f $exe, ((Get-Item $exe).Length / 1MB)) -ForegroundColor Green
# Las notas de versiones anteriores del script quedaban en publish: ahí solo van el exe y su firma.
Get-ChildItem -LiteralPath $salida -Filter 'notas-v*.md' -File -ErrorAction SilentlyContinue | Remove-Item -Force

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

if (-not $GitHub) { return }

# ---- Firmar ----

$versionDelExe = ((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -split '\+')[0]
if ($versionDelExe -ne $version) { throw "El exe generado es la versión «$versionDelExe», no la $version." }

$sha256 = [System.Security.Cryptography.HashAlgorithmName]::SHA256
$privada = [System.Security.Cryptography.ECDsa]::Create()
$privada.ImportFromPem([System.IO.File]::ReadAllText($Clave))
$lectura = [System.IO.File]::OpenRead($exe)
try { $bytesFirma = $privada.SignData($lectura, $sha256) } finally { $lectura.Dispose() }
$textoFirma = [Convert]::ToBase64String($bytesFirma)
if ($SinSig) { Remove-Item -LiteralPath $firma -Force -ErrorAction SilentlyContinue }
else { [System.IO.File]::WriteAllText($firma, $textoFirma + "`n") }

# Se comprueba con la clave pública que lleva Overhaul dentro, como hará al actualizarse.
$publica = [System.Security.Cryptography.ECDsa]::Create()
$publica.ImportFromPem([System.IO.File]::ReadAllText($clavePublica))
$lectura = [System.IO.File]::OpenRead($exe)
try { $valida = $publica.VerifyData($lectura, $bytesFirma, $sha256) } finally { $lectura.Dispose() }
if (-not $valida) { throw "La firma no cuadra con la clave pública del repositorio: $Clave no es la clave de Overhaul." }
Write-Host ('Firmado' + $(if ($SinSig) { ' (la firma va en las notas)' } else { ": $firma (y en las notas)" })) -ForegroundColor Green

# ---- Notas de la versión ----

if (-not $Notas) {
    $anterior = Invoke-Git describe --tags --abbrev=0 --match 'v*'
    $commits = if ($anterior) { Invoke-Git log "$anterior..HEAD" --no-merges --pretty=format:'- %s' } else { $null }
    $Notas = if ($commits) { ($commits -join "`n") } else { '- Primera versión publicada en GitHub.' }
}
$cuerpo = Add-Firma $Notas $textoFirma

# ---- Publicar en GitHub ----

$titulo = "Overhaul $version"
# Siempre una lista: con un solo archivo, @archivos pasaría la ruta a gh letra a letra.
$archivos = @($exe)
if (-not $SinSig) { $archivos += $firma }
if (Get-Command gh -ErrorAction SilentlyContinue) {
    # gh lee las notas de un archivo: uno temporal, que se borra al terminar.
    $archivoNotas = Join-Path ([System.IO.Path]::GetTempPath()) "overhaul-notas-$etiqueta.md"
    [System.IO.File]::WriteAllText($archivoNotas, $cuerpo)
    try {
        & gh release create $etiqueta @archivos --repo $repositorio --target $rama --title $titulo --notes-file $archivoNotas
        if ($LASTEXITCODE -ne 0) { throw 'No se ha podido crear la versión en GitHub (gh release create).' }
    }
    finally { Remove-Item -LiteralPath $archivoNotas -Force -ErrorAction SilentlyContinue }
    Write-Host "Publicada $titulo`: https://github.com/$repositorio/releases/tag/$etiqueta" -ForegroundColor Green
}
else {
    # Sin GitHub CLI: se abre la página de versión nueva ya rellena (con la firma en las notas) y la carpeta con lo que hay
    # que arrastrar.
    $direccion = "https://github.com/$repositorio/releases/new?tag=$etiqueta&target=$rama" +
                 "&title=$([Uri]::EscapeDataString($titulo))&body=$([Uri]::EscapeDataString($cuerpo))"
    Start-Process $direccion
    Start-Process explorer.exe "/select,`"$exe`""
    $queArrastrar = if ($SinSig) { 'Overhaul.exe' } else { 'Overhaul.exe y Overhaul.exe.sig' }
    Write-Host ''
    Write-Host "En la página de GitHub que se ha abierto, arrastra $queArrastrar (de $salida) a" -ForegroundColor Yellow
    Write-Host "«Attach binaries» y pulsa «Publish release». Los Overhaul instalados la verán al abrirse." -ForegroundColor Yellow
    Write-Host 'No borres de las notas la línea «Firma de Overhaul.exe»: Overhaul la usa para comprobar la descarga.' -ForegroundColor Yellow
    # Las notas solo van en la dirección de la página: si no llegan enteras o se tocan, la línea se puede pegar de aquí.
    Write-Host 'Si no está al final de las notas, pégala tal cual (es la firma de este Overhaul.exe):' -ForegroundColor Yellow
    Write-Host "Firma de Overhaul.exe: ``$textoFirma``"
}
