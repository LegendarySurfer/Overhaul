# Overhaul — guía para Claude

Caja de herramientas portable (un solo `Overhaul.exe` en un USB) para dejar a punto cualquier
ordenador con Windows. Qué hace y cómo se usa está en el [README](README.md), que es corto a
propósito: el detalle de cada módulo va en la [hoja de ruta](docs/HOJA-DE-RUTA.md). Las capturas
del README (`docs/capturas`) llevan datos de ejemplo, nunca los del equipo o la red del usuario.

## Cómo trabajar en este repo

- **Habla en español** con el usuario, siempre.
- **Commits y pull requests solo a nombre del usuario.** No añadas nunca líneas `Co-Authored-By`
  ni ninguna otra atribución a Claude. Los mensajes de commit, en español.
- **Haz commit y push (a `main`) solo cuando el usuario lo pida**, no por tu cuenta.
- **Las versiones las decide el usuario.** No subas `<Version>` en `src/Overhaul/Overhaul.csproj`
  ni propongas publicar una versión nueva por tu cuenta.

## Técnico

- **C# + WPF sobre .NET 10**, compilado como un único `.exe` portable (win-x64).
- Cómo compilar, probar y publicar: [docs/DESARROLLO.md](docs/DESARROLLO.md).
- **Clave de firma de las actualizaciones:** vive **fuera del repo** (`%USERPROFILE%\.overhaul`).
  **Nunca generes una clave nueva** (`Publicar.ps1 -GenerarClave`): los Overhaul ya instalados
  rechazarían la versión. Para publicar desde otro equipo, copia esa misma clave por USB.
- **calibre es GPL:** úsalo solo como referencia; no copies su código al conversor propio de Ebook.
- **Abrir una sección o una pestaña no hace nada** (ni busca, ni calcula, ni consulta internet): todo
  empieza al pulsar su botón, y hasta entonces se dice qué botón pulsar. Las excepciones son Inicio
  (su información básica y sus comprobaciones), Apps (carga el catálogo y lo instalado) e IoT (busca
  las placas), que se cargan solos al abrirlos; enseñar lo ya guardado (la última reparación) y
  actualizar una lista al enchufar un aparato con su sección abierta. Red no enseña aparatos hasta
  pulsar «Escanear la red» (entonces sale el último escaneo guardado mientras se hace el nuevo).
- **Listas largas**: cada fila va en un `Border` con el estilo `ListRow` (o `ListCell` si la lista va a
  varias columnas), que pone una raya gris fina entre filas para seguir con la vista cuál es cuál.

## Estado actual (24/12/2026)

La referencia es `main` en GitHub: antes de empezar, haz `git pull` (se trabaja desde más de un
equipo). Si esta sección no cuadra con `git log`, manda `git log`.

- **Auditoría por módulos** (funcionamiento, interfaz, fallos y limpieza de código, un módulo cada
  vez; al terminar cada uno se para y se da un resumen numerado con opciones, sin corregir nada
  hasta que el usuario elija):
  - Hechos: Inicio, Ajustes (con Preparar USB), Ebook, Red e IoT (también lo nuevo de Red del 15/12:
    ping continuo, diagnóstico, vigilar, UPnP, avisos, ficha y tráfico), Apps, Equipo, Actualizar y
    Mantenimiento (todas sus pestañas), y la reorganización de la carpeta `datos` (`JsonSections`,
    `SafeFile`, `Log`, `MachineData`, `Settings`, `OldDataCleanup`).
  - No queda ninguna sin hacer: lo que se añada a partir de ahora se audita al terminarlo.
- **Lo pendiente está en [docs/HOJA-DE-RUTA.md](docs/HOJA-DE-RUTA.md):** las casillas sin marcar.
  Red e IoT están terminadas: grabar placas (ESP32 con esptool y Raspberry Pi Pico) y grabar la tarjeta de
  una Raspberry Pi, revisadas por un agente (y corregido lo que encontró), sin probar con aparatos reales.
- **Backup:** solo hará dos cosas (decisión del usuario): la imagen del sistema y clonar un disco.
  La imagen está hecha (instantánea VSS + wimgapi; RESTAURAR.cmd para el instalador de Windows),
  revisada por un agente y corregido lo que encontró, sin probar todavía como administrador ni
  restaurada en Hyper-V. RESTAURAR.cmd se prueba con `/simular` y un diskpart falso: nunca lanzar el
  diskpart de verdad desde aquí (pide permiso de administrador). Clonar disco está hecho (instantánea
  + solo lo usado en NTFS, tabla nueva al final, bcdboot /s, reducir el origen si el destino es más
  pequeño), revisado por un agente y corregido lo que encontró, sin probar como administrador: aquí
  solo se prueba sin escribir en discos (planes, tablas GPT/MBR con un validador en Python, mapa de
  bits con mapas inventados, volúmenes del disco y la copia con progreso entre dos archivos).
- **Firma de las actualizaciones:** va en una línea al final de las notas de cada versión (la pone
  `Publicar.ps1`), y el actualizador prueba la de las notas, la del `.sig` y la de la página de la
  versión: vale la que cuadre con la clave de dentro. El `.sig` se sigue subiendo (hasta la 0.3.1 solo
  leen ese) hasta que el usuario publique con `-SinSig`. Revisado por agentes y corregido. Firmar y
  publicar lo hace el usuario en su PC: aquí nunca se ejecuta `Publicar.ps1` (sus funciones se prueban
  sacándolas del script sin ejecutarlo).
- **Modo automático (Inicio):** cada comprobación que no está bien se lanza desde su fila de Inicio, y
  «Comprobar todo» las hace todas. `TaskManager` admite varias tareas a la vez por carriles (`TaskLane`):
  solo las comprobaciones de Inicio tienen carril (`Services\Checks\CheckLanes.cs`, con qué choca cada
  una); todo lo demás va en `TaskLane.Exclusive`, solo, como siempre, e `IsBusy`/`IsIdle` siguen queriendo
  decir «hay alguna tarea» / «no hay ninguna». Una tarea nueva va en `Exclusive` salvo que sea una
  comprobación de Inicio; a una comprobación nueva se le da carril revisando con cuáles choca. La cola
  está en `Services\Checks\CheckRunner.cs`. Desde Inicio no se instala nada sin preguntar (los archivos
  de Windows solo se comprueban: DISM como `/ScanHealth` y `sfc /verifyonly`). Probado con tareas de
  mentira; sin probar como administrador.
- **Repaso de diseño (24/12/2026):** hecho. Para un aviso o un resultado en una tarjeta se usa
  `views:Note` (`Views\Note.cs`, con `Tone`: Info, Warning, Error o Success; se oculta solo si el texto
  está vacío); para el texto pequeño de detalle, el estilo `DetailText`, y para una barra de uso,
  `UsageBar` (los tres en `Themes\Styles.xaml`). Un solo botón de acento por zona; la acción de repetir
  se llama «Buscar otra vez».
- **Repaso de textos y ayuda (24/12/2026):** hecho. Un texto que cita un botón lo nombra tal cual, entre « »; los
  botones de solo icono (o con icono y texto en un panel) llevan `AutomationProperties.Name`.
- **Versión 1.0.0** (decidida por el usuario el 24/12/2026): las notas están en `docs/NOVEDADES.md` y `Publicar.ps1`
  coge solas las de la versión que publica. Antes de publicarla, el usuario prueba Backup como administrador en su PC
  (lista en `docs/DESARROLLO.md`, «Antes de publicar: probar Backup como administrador»).
- **Falta probar** (como administrador o con el aparato real):
  - Inicio: comprobar los archivos de Windows (DISM y `sfc /verifyonly`) y varias comprobaciones reales a
    la vez, también con «Comprobar todo».
  - Actualizar: HP Image Assistant en un HP profesional, Lenovo System Update en un ThinkPad, instalar
    con Dell Command | Update (su búsqueda ya está probada) y las instalaciones reales de Windows Update,
    winget y la Store. De la tarjeta «Gráfica y chipset»: instalar de verdad el driver de NVIDIA
    (`-s -noreboot -noeula`), AMD Software en un equipo con Radeon y el AMD Chipset Software (`/S`).
  - Equipo: la tarjeta de Discos (datos SMART y velocidad de lectura) y lo que tarda el TPM.
  - Apps: la instalación real de Hydra Launcher.
  - Mantenimiento: «Al iniciar» (programas al iniciar) como administrador (los de todos los usuarios, las apps de la
    Store, una directiva y quitar una entrada rota de verdad), y quitar apps de Windows de verdad
    como administrador (para todos los usuarios, que no vuelvan, Game Bar, Outlook y Dev Home).
    También como administrador: el borrado real de Liberar espacio (Windows Update, Windows.old y la
    papelera), revisar y reparar discos al reiniciar, y Reparar Windows (una pasada completa, con un
    reinicio pendiente, cancelar a mitad de SFC y un CBS.log real con archivos reparados).
  - Red e IoT: una placa USB real, Wake-on-LAN despertando un PC, capturar el tráfico con pktmon como
    administrador, y los avisos «sin contraseña» con servidores reales de MQTT, Node-RED, VNC y Redis.
    Grabar placas y Raspberry Pi: un ESP32 y un ESP8266 de verdad (salida de esptool 5 con barra de
    progreso, BOOT, reintento lento), una Pico en modo de carga, y una microSD grabada y arrancada en una
    Raspberry (cloud-init y firstrun.sh).
  - Ebook: un Kindle de 2024 o posterior (MTP).

## Datos personales

El repositorio es público: no metas en él contraseñas, claves, ni datos del usuario o de su red.
