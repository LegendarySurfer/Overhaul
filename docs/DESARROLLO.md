# 👩‍💻 Desarrollo de Overhaul

← [Volver al README](../README.md)

Overhaul está hecho en **C# con WPF sobre .NET 10** y el tema Fluent de Windows (claro, oscuro o el del sistema, según
*Ajustes*).

## Requisitos

SDK de .NET 10 (`winget install Microsoft.DotNet.SDK.10`) y, opcionalmente, Visual Studio 2026 o
VS Code con C# Dev Kit.

## Compilar y probar

```powershell
# Compilar y ejecutar (pide permisos de administrador en cada arranque)
dotnet run --project src\Overhaul

# Solo en Debug: abrir sin elevar, para trabajar en la interfaz sin el aviso de UAC
$env:OVERHAUL_SIN_ADMIN = '1'; dotnet run --project src\Overhaul

# Solo en Debug: ver cómo queda sin conexión sin desconectar el equipo (sin-red, sin-internet o portal)
$env:OVERHAUL_SIMULAR_RED = 'sin-red'; dotnet run --project src\Overhaul

# Solo en Debug y sin elevar: hacer como si los USB con Ventoy tuvieran esta versión (para ver el botón de actualizar)
$env:OVERHAUL_SIN_ADMIN = '1'; $env:OVERHAUL_SIMULAR_VENTOY = '1.0.99'; dotnet run --project src\Overhaul

# Solo en Debug: hacer como si Overhaul se ejecutara desde el USB cuyo nombre contiene este texto (para probar
# «Preparar este USB» en el USB de Overhaul, que pasa por la copia temporal C:\Overhaul-temporal)
$env:OVERHAUL_SIMULAR_USB_PROPIO = 'Kingston'; dotnet run --project src\Overhaul

# Solo en Debug: «Expulsar» y «Cerrar y expulsar» buscan el USB pero no lo expulsan (para probarlos sin volver a enchufarlo)
$env:OVERHAUL_EXPULSAR_EN_SECO = '1'; dotnet run --project src\Overhaul

# Solo en Debug: ver la tarjeta «Drivers de…» de Drivers con una herramienta del fabricante de mentira (HP, Dell o
# Lenovo), que devuelve una lista de ejemplo y no instala nada
$env:OVERHAUL_SIN_ADMIN = '1'; $env:OVERHAUL_FABRICANTE_SIMULAR = 'Dell'; dotnet run --project src\Overhaul

# Solo en Debug: usar HP Image Assistant también en un HP doméstico (dirá que no tiene el modelo)
$env:OVERHAUL_FABRICANTE_FORZAR = '1'; dotnet run --project src\Overhaul

# Renovar la lista de fabricantes de tarjetas de red que lleva Overhaul (los registros del IEEE), de vez en cuando
.\Fabricantes.ps1          # rehace src\Overhaul\Services\Network\fabricantes.gz; luego compila y haz commit

# Generar el exe portable (un único archivo de unos 60 MB que lleva .NET dentro)
.\Publicar.ps1            # deja publish\Overhaul.exe
.\Publicar.ps1 -Unidad E  # además lo copia a E:\Overhaul\Overhaul.exe

# Solo en Debug: probar el actualizador sin publicar nada, con un release.json como el de la API de GitHub servido en
# local y versiones firmadas con una clave de pruebas (solo se actualiza el exe de un único archivo, no el de dotnet run)
$env:OVERHAUL_ACTUALIZACION_ORIGEN = 'http://127.0.0.1:8765/release.json'
$env:OVERHAUL_ACTUALIZACION_CLAVE = 'C:\pruebas\clave-publica-de-pruebas.pem'
```

## Publicar una versión

 Overhaul se actualiza solo desde las versiones («releases») de GitHub, y solo instala las que
están firmadas con la clave de las actualizaciones (ECDSA P-256; la pública va dentro del exe, en
`Services\SelfUpdate\clave-publica.pem`). La privada **no está en el repositorio**: vive en
`%USERPROFILE%\.overhaul\clave-actualizaciones.pem` y hay que guardar una copia en lugar seguro; sin ella no se pueden
publicar versiones que los Overhaul instalados acepten. Para publicar desde otro equipo, copia allí esa misma clave (por un
USB, nunca por correo ni a GitHub) en vez de generar otra: con una clave nueva, los Overhaul instalados rechazan la versión. Firmar necesita PowerShell 7 (`winget install Microsoft.PowerShell`).

```powershell
.\Publicar.ps1 -GenerarClave   # solo la primera vez: crea las dos claves (nunca sobrescribe una que ya exista)

# 1. Sube <Version> en src\Overhaul\Overhaul.csproj, escribe sus novedades en docs\NOVEDADES.md, haz commit y git push
# 2. Genera, firma y publica la versión v<Version> con Overhaul.exe (y Overhaul.exe.sig, ver abajo)
.\Publicar.ps1 -GitHub                                  # notas: su sección de docs\NOVEDADES.md (o los commits)
.\Publicar.ps1 -GitHub -Notas "- Arreglado el arranque"  # o las que escribas (Markdown)
.\Publicar.ps1 -GitHub -SinSig                          # sin Overhaul.exe.sig (cuando nadie tenga una 0.3)
```

Las notas son la sección de la versión en [NOVEDADES.md](NOVEDADES.md) (desde su título `## 1.2.3` hasta el de la
versión anterior): es lo que se lee en GitHub y en *Ajustes › Actualizaciones*. Si no está, el script avisa y pone la
lista de commits desde la versión anterior.

Con [GitHub CLI](https://cli.github.com/) (`gh`) la versión se crea sola (las notas van en un archivo temporal que se
borra). Si no, se abre la página de versión nueva ya rellena y la carpeta con lo que hay que arrastrar, para soltarlo y
pulsar *Publish release*: las notas solo van en esa página, así que no la cierres sin publicar (la línea de la firma sale
también en la consola, por si hay que pegarla). En `publish` solo quedan `Overhaul.exe` y su `.sig`.

**La firma va al final de las notas** de la versión, en la línea «Firma de Overhaul.exe: `…`» (en base64) que pone el
script: si editas las notas en GitHub, no la borres. Overhaul la lee de ahí y, si GitHub limita su API, de la página de
la versión; si no está o no cuadra con la descarga, prueba la del `.sig` y vuelve a leer la página antes de rechazarla.
Si cambias a mano el `Overhaul.exe` de una versión ya publicada, cambia también esa línea (y el `.sig`). Los Overhaul
publicados hasta la 0.3.1 solo entienden el archivo `Overhaul.exe.sig`, así que el script lo sigue subiendo; cuando ya
nadie tenga una de esas versiones, publica con `-SinSig` (sin él, una 0.3 no puede actualizarse sola y hay que
descargar la versión nueva a mano una vez).

### Antes de publicar: probar Backup como administrador

Backup escribe en discos (Clonar borra el de destino entero) y aquí no se ha podido probar como administrador. Antes de
publicar, en un PC de pruebas o con discos que no importen, y con Overhaul abierto como administrador:

1. **Clonar a un disco virtual:** en *Administración de discos › Acción › Crear VHD*, un VHDX dinámico del tamaño del
   disco de origen. En *Backup › Clonar disco*, «Ver los discos», elegir el de Windows como origen y el VHD como destino,
   escribir BORRAR y clonar. Debe acabar sin errores y con el progreso en la barra de abajo.
2. **Arrancar la copia:** quitar el VHD (*Desasociar VHD*), crear una máquina de Hyper-V de generación 2 con ese disco y
   arrancarla. Windows debe arrancar como C:, y `reagentc /info` debe decir que la recuperación está activada.
3. **Destino más pequeño:** repetir con un VHD más pequeño que el disco pero más grande que lo usado. El origen se reduce
   mientras se copia y luego vuelve a su tamaño: comprobarlo en *Administración de discos*.
4. **Cancelar a mitad:** clonar otra vez y cancelar. El destino debe quedar vacío (sin particiones) y el origen, igual.
5. **Imagen del sistema:** en *Backup › Imagen del sistema*, «Ver los discos» y crearla en un USB o disco externo en NTFS.
   Debe acabar con la imagen comprobada y la carpeta con `imagen.wim`, `RESTAURAR.cmd` y `LEEME.txt`. Repetir en uno
   FAT32 (debe partirla en `.swm`) y cancelar una a mitad (no debe quedar nada a medias).
6. **Restaurar la imagen:** en una máquina de Hyper-V vacía, arrancar el instalador de Windows con la imagen en un
   disco conectado, pulsar Mayús+F10 y escribir `D:\RESTAURAR` (o la letra que toque). Debe arrancar el mismo Windows.

Si algo falla, el registro (*Registro*, en la barra de abajo) dice qué y dónde. Si todo sale bien, Backup pasa a ✅ en
la hoja de ruta.

## Carpeta de datos

Overhaul guarda todo junto a `Overhaul.exe`, en la carpeta oculta `datos` (en el Explorador, *Vista › Mostrar › Elementos
ocultos*):

- `ajustes.json`: las preferencias y lo que recuerda cada módulo (la selección de apps, los nombres puestos a los aparatos
  de la red…), una sección por módulo (`Services\Settings.cs`).
- `equipos\<ID del equipo>`: lo de cada ordenador por el que pasa el USB, en dos archivos y la última ficha guardada:
  - `equipo.json`: las comprobaciones de Inicio, los últimos 50 chequeos del estado, la última reparación de Windows y lo
    último de cada disco (`Services\MachineData.cs`).
  - `registro.log`: todas las sesiones seguidas, con lo que dejan los instaladores; al pasar de 1 MB se quitan las más
    antiguas.

  Los archivos sueltos de antes (`comprobaciones.json`, `estado\`, `registros\`…) se pasan solos a estos dos: los de este
  equipo al arrancar y los de los demás equipos del USB en segundo plano, en la limpieza de `Services\OldDataCleanup.cs`.
  Todo se guarda con `Services\SafeFile.cs` (un archivo aparte, forzado al disco, que luego sustituye al bueno); un
  `.json` estropeado se aparta como `.dañado.json` y uno que solo está ocupado no se pisa.
- `descargas`: lo que Overhaul descarga y puede volver a descargar: los logos de las apps (`iconos`), el zip de Ventoy y
  el instalador de HP Image Assistant, que se descomprimen en la carpeta temporal de Windows solo al usarlos, esptool
  (`esptool-vX.Y.Z.exe`, para grabar los ESP32) y, en `raspberry`, el último sistema de Raspberry Pi descargado.

- `copias`: solo existe si venías de una versión muy antigua: es su carpeta `backups`, que se movió aquí tal cual.
  Overhaul ya no la usa, pero no la borra por si tiene algo tuyo; si no la necesitas, la puedes borrar a mano.

Las carpetas de versiones anteriores (`config`, `logs`, `informes`, `tools` y `backups`) pasan solas a `datos` la primera vez que se abre.

## Estructura del código

En `src\Overhaul`:

| Carpeta | Contenido |
|---|---|
| `Views` | Pantallas de cada sección |
| `Services` | Registro, tareas en segundo plano, rutas, permisos, descargas y acceso a disco |
| `Services\Health` | Las comprobaciones de *Estado del equipo* |
| `Services\Checks` | La lista de comprobaciones de Inicio y el último resultado de cada una, guardado por equipo |
| `Services\Sheet` | La ficha del equipo, la licencia de Windows y el informe en HTML |
| `Services\Apps` | Catálogo, logos e instalación de apps |
| `Services\Usb` | Discos USB, Ventoy, descarga de ISOs y expulsión segura |
| `Services\Maintenance` | Mantenimiento: las apps de serie de Windows que se pueden quitar, quitarlas sin que vuelvan y las apps sugeridas; liberar espacio con los limpiadores de Windows; reparar Windows con DISM y SFC; revisar los discos; los programas que se abren al iniciar |
| `Services\Drivers` | Los drivers del equipo por pieza, los nuevos que hay para ellos y los del fabricante (HP Image Assistant, Dell Command \| Update y Lenovo System Update) |
| `Services\Network` | Escáner de red: ping y ARP, nombres (NetBIOS, DNS, mDNS y UPnP), fabricantes (con la lista que lleva dentro), servicios y avisos, aparatos recordados con sus IP, vigilar la red, ficha del aparato, Wake-on-LAN, panel del router y bloqueo por MAC; prueba de conexión y captura del tráfico con pktmon |
| `Services\Serial` | Placas USB y monitor serie |
| `Services\SelfUpdate` | Las actualizaciones de Overhaul: busca la última versión en GitHub, comprueba su firma y cambia el exe |
| `Themes` | Estilos y logo |

Los iconos de la interfaz son caracteres de la fuente Segoe Fluent Icons (por ejemplo, E80F es «Inicio»).
