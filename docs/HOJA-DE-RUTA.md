# 🗺️ Hoja de ruta de Overhaul

← [Volver al README](../README.md)

Así va el proyecto. Cada parte se termina y se prueba antes de empezar la siguiente.

**Leyenda:** ✅ terminado · 🧪 hecho, falta probarlo a fondo · 🔨 en marcha · ⏳ pendiente

| | Parte | Qué aportará | Versión | Estado |
|:-:|---|---|:-:|:-:|
| 🧱 | Base del programa | Se abre como administrador, barra de progreso, registro, tareas sin que se congele la ventana | 0.1 | ✅ |
| 🩺 | Estado del equipo | Revisión completa con semáforo e historial entre formateos | 0.1 | ✅ |
| 📦 | Apps | Instalar tus aplicaciones favoritas marcando casillas | 0.3 | ✅ |
| 🔌 | Electrónica e IoT | Apps para programar placas y encontrar y vigilar los aparatos de tu red | 0.3 | ✅ |
| 💾 | Preparar USB | Dejar el USB listo para instalar Windows o Linux | 0.2 | ✅ |
| 🖥️ | Ficha del equipo | Informe completo del ordenador, listo para guardar o imprimir | 0.3 | ✅ |
| 🔄 | Actualizar | Poner al día Windows y todas las aplicaciones | 0.4 | ✅ |
| 📡 | Red e IoT | Encontrar los aparatos de tu red (sensores, cámaras, placas ESP32…) y hablar con tus placas por USB, sin instalar nada | 0.4 | ✅ |
| 🗄️ | Backup | Una copia de este Windows para ponerla en otro PC sin sistema, y clonar un disco en otro | 0.5 | 🧪 |
| 🧹 | Mantenimiento | Limpiar, reparar y acelerar Windows | 0.6 | 🧪 |
| 📚 | Libros electrónicos | Ver los libros de tu Kindle, Kobo o PocketBook y añadir nuevos, convertidos para que se lean bien y con su portada | 0.7 | ✅ |
| ⚙️ | Ajustes | Preferencias de Overhaul: siempre visible, transparencia y tema | 1.0 | ✅ |
| 🪄 | Modo automático | Comprobar desde Inicio todo lo que no está bien, varias pruebas a la vez sin que se estorben | 1.0 | 🧪 |

## 💾 Preparar USB · versión 0.2

- [x] Está en *Ajustes*, en la pestaña *Preparar USB*
- [x] Ver los USB conectados, su capacidad y su espacio libre (los discos internos nunca aparecen)
- [x] Saber si un USB ya tiene Ventoy y qué versión
- [x] Descargar la última versión oficial de Ventoy y comprobar que es la original
- [x] Instalar o actualizar Ventoy en otro USB (con aviso claro antes de borrar nada: hay que escribir BORRAR)
- [x] Actualizar Ventoy con un solo botón sin borrar nada: las ISOs y el resto de archivos se quedan como están (también en el USB desde el que se ejecuta Overhaul, si es MBR)
- [x] Preparar el mismo USB desde el que se ejecuta Overhaul, sin perder Overhaul ni sus datos: se abre desde una copia temporal en el equipo, prepara el USB, vuelve a él y borra la copia
- [x] Instalar Ventoy de cero sin perder lo que tenía el USB: se guarda en el equipo (si cabe), vuelve comprobado y, si algo no vuelve, se queda guardado y se avisa. En cualquier USB, también en el de Overhaul
- [x] Crear las carpetas `ISOs\Windows` e `ISOs\Linux` para ordenar los instaladores
- [x] Copiar Overhaul a un USB nuevo con todos sus datos (el programa y su carpeta `datos`: ajustes, equipos y descargas; nada más de la carpeta donde esté)
- [x] Poner nombre al USB
- [x] Descargar la última ISO de Windows 10/11 (en el idioma que elijas, de Microsoft) y de Ubuntu, Linux Mint, Fedora o Debian, comprobada con su huella SHA-256 oficial
- [x] Descargar ISOs sin formatear el USB, también en el USB desde el que se ejecuta Overhaul
- [x] Si una descarga se corta, se reintenta sola; si se cancela, la próxima vez continúa donde se quedó
- [x] Que el USB con Ventoy se vea como una sola unidad: Overhaul oculta la partición de arranque `VTOYEFI` en cada equipo donde se abre (con Ventoy en GPT no sale en ninguno)
- [x] Expulsar un USB con seguridad desde su tarjeta, como «Quitar hardware de forma segura» de Windows: si algo lo está usando, el registro dice qué
- [x] Cerrar Overhaul y expulsar el USB desde el que se ejecuta, con un botón en la barra inferior (y en su tarjeta): en cuanto Overhaul se cierra, se expulsa y aparece un aviso para retirarlo

## 🖥️ Ficha del equipo · versión 0.3

- [x] Resumen del hardware en la pantalla de Inicio
- [x] Lista de comprobaciones en Inicio: el estado del equipo (pieza por pieza), errores de los discos, archivos de Windows, espacio
  libre, Windows Update, aplicaciones, Microsoft Store, drivers (también los del fabricante), licencia de Windows, antivirus
  e internet, cada una con ✅ bien, ⚠️ avisos, ❌ problemas o ⚪ sin comprobar y la fecha de la última vez. Los resultados se
  guardan por equipo en `datos\equipos\<ID del equipo>\equipo.json`; licencia, antivirus, internet y espacio se miran al momento.
  Un resultado bueno de hace más de un mes pasa a ⚠️ aviso: el equipo puede haber cambiado desde entonces
- [x] Salud de los discos (también los errores del sistema de archivos que ya conoce Windows y la última revisión de
  *Mantenimiento › Reparar discos*, solo para verlos), la batería y los dispositivos sin driver (dentro de *Estado del equipo*)
- [x] Ficha completa: placa, BIOS, arranque UEFI, Secure Boot y TPM, memoria ranura por ranura, pantallas, discos, red, sonido y batería
- [x] Licencia de Windows: si está activado, qué tipo de licencia es, qué clave trae la placa y qué edición instalar al formatear
- [x] Informe en una página web para guardar, imprimir o enviar, con la ficha y el último chequeo del estado
- [x] El informe no lleva datos personales (claves, números de serie, MAC, IP ni nombre del equipo), para poder enseñarlo al vender el equipo
- [x] Historial de chequeos: se puede abrir cualquiera de los 50 últimos y verlo comparado con el anterior a él; las pequeñas
  variaciones normales de una medida a otra cuentan como «igual», y un archivo del historial dañado se salta sin romper nada
- [x] Los apagados que no llegaron a terminar (sin corriente mientras el equipo se apagaba o estaba en reposo) se anotan
  aparte y no cuentan como fallo; solo avisan los apagados inesperados con Windows en marcha
- [x] La tarjeta de la prueba completa de memoria dice cuándo se hizo la última y cómo salió

## 📦 Apps · versión 0.3

- [x] Una selección de las apps más útiles de Ninite y todas las de ArtCraft, por categorías y con su logo
- [x] Estado de cada app de ArtCraft (alfa, en desarrollo…), que desaparece cuando la app está terminada
- [x] Las apps ya instaladas aparecen marcadas y no se pueden reinstalar
- [x] Tu selección se recuerda para el próximo formateo, también la de las apps que en este equipo no salen (la de otra
  gráfica, por ejemplo), para cuando uses el USB en otro
- [x] Buscador por nombre, para qué sirve o categoría, sin importar las tildes
- [x] Cómo ha ido cada instalación, en la tarjeta de cada app, y el botón Instalar siempre a mano al bajar por la lista
- [x] **Hydra Launcher**, el lanzador de videojuegos, con su instalador oficial de GitHub
- [x] **Drivers y hardware**: solo salen las que sirven para tu equipo. La de la gráfica y el procesador (NVIDIA App,
  AMD Software o Intel Driver & Support Assistant), la de la marca del equipo (Dell, HP, Lenovo o ASUS) y utilidades
  para ver el hardware (GPU-Z, CPU-Z, HWiNFO, CrystalDiskInfo y Display Driver Uninstaller)

## 🔌 Electrónica e IoT · versión 0.3

Una categoría nueva dentro de *Apps* para trabajar con placas y aparatos conectados:

- [x] **Arduino IDE 2**: programar placas Arduino y ESP32
- [x] **Advanced IP Scanner**: encontrar la dirección IP de un sensor, una cámara o una placa recién conectada a tu red (los ESP32 aparecen con su fabricante, *Espressif*)
- [x] **Wireshark**: ver qué datos envía exactamente un aparato por la red

> 💡 Para capturar tráfico, Wireshark necesita **Npcap**. Su versión gratuita no se puede instalar de forma
> automática, así que, si falta, Overhaul te avisa al terminar: descárgalo de [npcap.com](https://npcap.com/#download)
> e instálalo con las opciones que trae marcadas.

## 🔄 Actualizar · versión 0.4

- [x] Buscar e instalar las actualizaciones de Windows, con los drivers y el antivirus, y avisar cuando hay que reiniciar
- [x] Avisar si el equipo tiene Windows 10, que ya no recibe actualizaciones
- [x] Actualizar las aplicaciones instaladas: con winget casi todas, las de ArtCraft y Hydra Launcher con su instalador oficial y, si winget aún no está disponible, las del catálogo con Ninite
- [x] Actualizar las aplicaciones de la Microsoft Store con la propia Store, viendo el progreso de cada app
- [x] Drivers: los de cada pieza del equipo (gráfica, chipset, red, sonido, discos, BIOS…), las piezas sin driver y los drivers nuevos de Windows Update, también los opcionales
- [x] Drivers de la gráfica: el último de la web de NVIDIA, AMD o Intel. NVIDIA: su buscador da el último WHQL del modelo exacto, que se descarga de nvidia.com, se comprueba su firma y se instala sin ventanas. AMD: se abre su instalador, que detecta la gráfica. Intel no deja descargar sus drivers sueltos: se ofrece su asistente (Intel DSA). En los portátiles salen sin marcar
- [x] Drivers, BIOS y firmware de los equipos de marca con la herramienta oficial del fabricante, sin ventanas: HP Image Assistant en los HP profesionales (portable, en `datos\descargas`), Dell Command | Update en los Dell profesionales y Lenovo System Update en los ThinkPad, ThinkCentre y ThinkStation. La BIOS y el firmware salen sin marcar. En los domésticos de esas marcas dice qué app del fabricante instalar desde Apps *(la búsqueda con Dell Command | Update 5.7 ya está probada en un Dell profesional; falta instalar de verdad con ella y probar HP y Lenovo)*
- [x] Drivers del chipset en los equipos montados por piezas: el AMD Chipset Software de amd.com (firmado, sin ventanas) en los Ryzen, e Intel DSA en los Intel

> 💡 La BIOS nunca se marca sola: si se va la luz mientras se actualiza, la placa puede quedar inservible. En los portátiles
> se prefiere el driver de gráfica del fabricante del equipo, y en los sobremesa, el último de NVIDIA, AMD o Intel.

**Falta probar** (como administrador):

- [ ] La descarga real de HP Image Assistant en un HP profesional, Lenovo System Update en un
  ThinkPad y las instalaciones reales de Windows Update, winget y la Store
- [ ] Instalar de verdad el driver de NVIDIA (que se instala sin ventanas con `-s -noreboot -noeula` y no añade NVIDIA
  App), AMD Software en un equipo con Radeon (y que se lee bien la versión instalada) y el AMD Chipset Software con `/S`
  en un Ryzen montado por piezas

## 📡 Red e IoT · versión 0.4

Un escáner de red propio, como Advanced IP Scanner pero dentro de Overhaul y sin instalar nada.

**Ver quién está en tu red:**

- [x] Encontrar todos los aparatos en unos segundos, también los que no responden al ping (con su IP y su MAC)
- [x] El nombre de cada aparato (el de los PC con Windows y los NAS, el que conoce el router y los nombres `.local`)
- [x] El fabricante de cada aparato (Espressif, Raspberry Pi, TP-Link…) y avisar de las MAC privadas de los móviles
- [x] Sus servicios (web, MQTT, escritorio remoto, cámaras…) con un botón para abrir su web
- [x] Ponerles nombre, avisar de los aparatos nuevos y marcar cuál es este equipo y cuál el router
- [x] Al pulsar «Escanear la red», enseñar enseguida el último escaneo guardado con su fecha mientras se hace el nuevo

**Gestionar la red:**

- [x] Encender un PC a distancia (Wake-on-LAN)
- [x] Hacer ping a un aparato para ver si responde ahora y cuánto tarda
- [x] Abrir el panel del router para cambiar la contraseña del Wi-Fi, bloquear aparatos o ver quién se conecta
- [x] Bloquear un aparato en el router: Overhaul copia su MAC y abre el router con los pasos del filtrado MAC
- [x] Ping continuo de un aparato, con su latencia, sus saltos (jitter) y el porcentaje de paquetes perdidos
- [x] Prueba de internet: ping al router y a un DNS público, para distinguir si falla tu Wi-Fi o falla internet
- [x] Reescaneo automático cada pocos minutos, con aviso cuando un aparato se conecta o se desconecta

**Reconocer más aparatos** (los que ahora salen como «Sin nombre»):

- [x] Preguntar por UPnP/SSDP: muchos aparatos dan ahí su nombre, marca y modelo (teles, consolas, impresoras, el router…)
- [x] Usar el título de su página web como nombre cuando no dé ninguno
- [x] Llevar la lista de fabricantes dentro del propio Overhaul, para reconocerlos también sin internet
  (`Services\Network\fabricantes.gz`; se renueva con `.\Fabricantes.ps1`)
- [x] Reconocer más servicios (Home Assistant, Node-RED, Plex, NAS, paneles de domótica…)

**Seguridad y orden:**

- [x] Avisar de servicios abiertos que conviene revisar (Telnet, FTP, paneles sin contraseña…)
- [x] Ordenar, buscar y filtrar la tabla (por nombre, IP, solo nuevos, solo apagados) y exportarla a CSV
- [x] Ficha ampliada de cada aparato: todos sus puertos y servicios y las IP que ha tenido

**Tráfico:**

- [x] Capturar el tráfico de la red con pktmon (viene con Windows, sin instalar nada) en un archivo `.pcapng` para abrirlo en Wireshark, con un resumen de con qué servidores habla cada aparato. Límite: el PC solo ve su propio tráfico, salvo el de los aparatos conectados a la zona Wi-Fi que crea el propio PC

**Detalles** (vistos al revisar el código):

- [x] Volver a mirar las redes solo cuando cambie la conexión, no también cuando cambian las rayas de cobertura del Wi-Fi
- [x] Desactivar «Hacer ping» en el menú ⋯ mientras ya se está haciendo ping a ese aparato
- [x] Al bloquear un aparato con MAC privada (un móvil), avisar de que si cambia de MAC el bloqueo deja de valer
- [x] Al enseñar el último escaneo guardado, dejar claro que los aparatos y tiempos son de ese día y ofrecer «Encender» sin
  tener que volver a escanear

**Falta probar** (como administrador o con otros aparatos):

- [ ] Capturar el tráfico con pktmon de verdad (hace falta abrir Overhaul como administrador) y abrir el `.pcapng` en Wireshark
- [ ] Los avisos de «deja entrar sin contraseña» con servidores reales de MQTT, Node-RED, VNC y Redis (el de FTP ya se ha visto)

**IoT:**

- [x] Placas conectadas por USB (ESP32, Arduino…) y su monitor serie
- [x] *Grabar placas*: un firmware ya hecho en un ESP32 o ESP8266 con esptool, la herramienta oficial de Espressif (se
  descarga la primera vez, comprobada con su huella y la firma de Espressif, en `datos\descargas`). Mira el chip de la
  placa y graba la última versión estable de **Tasmota** (en español en el ESP32 y el ESP8266), **ESPHome** (su firmware
  inicial, con huella) o **MicroPython**, o un `.bin` tuyo en la dirección que elijas. Borra antes la memoria si se
  quiere, y si falla a mitad repite más despacio. Suelta el puerto si lo tenía el monitor serie
- [x] *Grabar placas*: MicroPython (o un `.uf2` tuyo) en una Raspberry Pi Pico, Pico W, Pico 2 o Pico 2 W en modo de carga
  (enchufada con BOOTSEL pulsado), que Overhaul ve sola
- [x] *Raspberry Pi*: grabar el sistema en una tarjeta microSD, como Raspberry Pi Imager, con la misma lista oficial
  (Raspberry Pi OS, Ubuntu, Home Assistant, LibreELEC…) filtrada por modelo. Descarga reanudable y comprobada con su
  huella (se guarda la última en `datos\descargas\raspberry` para grabar más tarjetas), descomprime al vuelo, graba,
  comprueba leyendo la tarjeta entera y, si el sistema lo admite, deja puestos el nombre, el usuario (contraseña cifrada),
  el Wi-Fi, el SSH, la zona horaria y el teclado. Nunca ofrece el disco de Windows ni el USB de Overhaul, avisa de los
  discos grandes y pide escribir BORRAR. Necesita abrir Overhaul como administrador
- [ ] Formatear desde IoT la tarjeta de una Raspberry Pi, para dejarla vacía y usarla en otra cosa (después de la 1.0)
- [ ] WLED: no publica una imagen completa (solo la aplicación; su instalador web monta el arranque según la memoria de
  cada placa). Se podría añadir montando esas piezas como su instalador
- [ ] Probar con aparatos reales: grabar un ESP32 y un ESP8266 (los tres firmwares y un `.bin`), una Pico en modo de
  carga, y una microSD de verdad en una Raspberry (Raspberry Pi OS con cloud-init y uno «Legacy» con firstrun.sh)
- [ ] Probar el monitor serie con una placa USB real
- [ ] Probar Wake-on-LAN despertando un PC de verdad

> 💡 Para saber qué servicios tiene cada aparato, Overhaul prueba unos 55 puertos conocidos, como hace Advanced IP Scanner
> (y, desde la ficha del aparato, todos los puertos del 1 al 1024 más los conocidos).
> En la red de una empresa, algunos cortafuegos y antivirus lo pueden tomar por un escaneo de puertos: pregunta antes si no es tu red.

> 🔒 Para echar a un aparato de la red se usa el router (bloquear su MAC o cambiar la contraseña del Wi-Fi). Overhaul no
> «expulsa» aparatos por la fuerza: las técnicas que lo harían desde fuera (ARP, deautenticación) son poco fiables y pueden
> tumbar toda la red, así que se queda fuera a propósito.

## 🗄️ Backup · versión 0.5

- [x] La pantalla, con dos pestañas: *Imagen del sistema* y *Clonar disco*. Leen este Windows y los discos (sin
  cambiar nada) al pulsar «Ver los discos»
- [x] Imagen del sistema: copiar este Windows entero (programas, usuarios, archivos y ajustes) en un archivo, para
  ponerlo en otro PC sin sistema:
  - Una instantánea (VSS) de C:, que se copia con wimgapi (el motor de DISM) en un `.wim` comprimido (XPRESS) y
    comprobado, con el progreso en la barra de abajo y cancelable. Se puede seguir usando el PC mientras tanto
  - Fuera: el archivo de paginación, la hibernación, `Windows.old`, la papelera, las instantáneas y lo de dentro de las
    carpetas temporales y de las descargas de Windows Update. Un archivo tuyo que no se pueda leer se salta y se apunta;
    si es de Windows o de los programas, si son más de 100, si el disco se llena o si Windows borra la instantánea a
    mitad, se para y se borra lo hecho. Al terminar, la imagen se vuelve a abrir para comprobarla
  - Lo que ocupará se calcula sin el archivo de paginación ni la hibernación; si el destino va justo (muchas fotos o
    vídeos no se comprimen), avisa. Solo se copia C:; la pantalla y el `LEEME.txt` avisan de OneDrive, del PIN de Windows
    Hello y de que el PC nuevo tendrá el mismo nombre
  - En un disco FAT32 se crea antes en C: y se parte en trozos de 3,8 GB (`imagen.swm`, `imagen2.swm`…); un archivo de
    más de 3,9 GB lo para al momento
  - Se guarda en `Imágenes del sistema\<equipo> <fecha>\`, con `imagen.wim` (o `.swm`), `imagen.json`, `RESTAURAR.cmd`
    y `LEEME.txt`, y un `RESTAURAR.cmd` en la raíz del disco que busca las imágenes
  - `RESTAURAR.cmd` se abre desde el instalador de Windows (Mayús+F10): detecta UEFI o BIOS, lista los discos (no deja
    elegir el de la imagen, el USB de Ventoy ni los que no caben; si no sabe cuál es el de la imagen, no sigue), pide
    escribir BORRAR, crea las particiones (GPT o MBR) con letras que nadie usa, aplica la imagen con DISM, deja activos
    los drivers de disco genéricos (AHCI y NVMe) y borra las letras del PC de origen para que arranque en otro hardware
    como C:, y crea el arranque con `bcdboot`. Con `/simular` (en una consola de administrador) dice lo que haría sin
    tocar nada (probado con un diskpart de ejemplo)
  - Sin sysprep: es el mismo Windows, y después se ponen los drivers del PC nuevo con *Actualizar › Drivers*
- [ ] Probar la imagen como administrador: crearla de verdad (en NTFS, exFAT y FAT32), cancelarla a mitad, y
  restaurarla en Hyper-V (generación 1 y 2) y en otro PC
- [ ] Más adelante: que el USB de Ventoy lo abra solo, copiar también la partición de recuperación y un aviso en
  Inicio después de restaurar
- [x] Clonar un disco en otro: el destino queda con las mismas particiones y lo mismo dentro, y Windows arranca desde él
  - Nunca deja elegir como destino el disco del Windows en marcha ni el de Overhaul; avisa de que el destino se borra
    entero, pide escribir BORRAR y, justo antes de empezar, comprueba que los discos siguen siendo los elegidos
  - Las particiones NTFS se copian desde una instantánea (aunque Windows las esté usando) y solo lo que está en uso; las
    demás (EFI, reservada…), enteras. Una con letra que no admite instantáneas (FAT32, exFAT) se bloquea mientras se
    copia, y si algo la tiene abierta, se para. La tabla de particiones se escribe al final: si se cancela o falla, el
    destino queda vacío. Con el progreso en la barra de abajo y cancelable; el PC no se suspende mientras tanto
  - Los dos discos se abren y se comprueban antes de empezar, y el destino se bloquea antes de reducir el origen: si
    mientras tanto se desconecta un disco y otro coge su número, no se escribe en el que no es
  - El disco nuevo lleva identificadores nuevos (pueden estar los dos conectados): al terminar se rehace su arranque con
    `bcdboot` (sin tocar el arranque de este PC), se borran de su registro las letras de este PC para que su Windows
    salga como C: y se apunta su entorno de recuperación
  - Si el destino es más pequeño, la partición más grande del origen se reduce con Windows mientras se copia y luego
    vuelve a su tamaño (si Windows no la deja tan pequeña, no se empieza). Si es más grande, la de la copia se puede
    ampliar; las particiones de después (recuperación) van al final del disco
  - No se puede: discos dinámicos, Espacios de almacenamiento, MBR con particiones lógicas ni discos con distinto tamaño
    de sector. Si el origen está cifrado con BitLocker, la copia va sin cifrar
- [ ] Probar Clonar como administrador: a un disco igual, a uno más grande (ampliando y sin ampliar) y a uno más
  pequeño; cancelar a mitad; arrancar desde la copia (con el disco viejo quitado y con los dos puestos). Lo más fácil:
  clonar a un disco virtual (Administración de discos › Crear VHD) y arrancarlo en Hyper-V. En la copia, mirar con
  `reagentc /info` que la recuperación de Windows sale activada: si no (su `ReAgent.xml` apunta a los identificadores
  del disco viejo), que la copia la vuelva a activar sola al primer arranque (`reagentc /disable` y `/enable`)

> Backup se queda en estas dos cosas: copiar este Windows y clonar un disco. Guardar carpetas, apps, Wi-Fi, clave y
> marcadores por separado queda fuera.

## 🧹 Mantenimiento · versión 0.6

- [x] Quitar las apps que trae Windows de serie y no usas (Candy Crush, Xbox, Clipchamp…), sin que vuelvan a aparecer: solo salen las
  que hay en el equipo, por grupos (retiradas por Microsoft, juegos y apps de otras empresas, apps de Microsoft, Xbox), cada una con
  para qué sirve y marcadas las que casi nadie usa; los juegos de prueba, uno a uno. Se quitan para todos los usuarios, dejan de prepararse para los usuarios nuevos y
  se apuntan como quitadas para que las actualizaciones grandes de Windows no las reinstalen. Lo marcado se recuerda en
  `datos\ajustes.json`
- [x] Impedir que Windows instale por su cuenta juegos y apps de publicidad (para tu usuario y los que se creen después)
- [x] Liberar espacio en el disco de Windows con los limpiadores del propio Windows (los del Liberador de espacio): archivos
  temporales, la instalación anterior (`Windows.old`), la limpieza de Windows Update, la optimización de distribución, restos de
  instalar y actualizar Windows, informes de errores, miniaturas, la caché de DirectX, Microsoft Defender y otros restos; la
  papelera (la de la unidad de Windows), los volcados de memoria y `Windows.old`, sin marcar; los restos de instalar Windows
  tampoco se marcan si hay una actualización a medio instalar. Dice cuánto ocupa cada cosa y cuánto espacio libre queda, avisa de lo que no se
  puede deshacer y recuerda lo marcado en `datos\ajustes.json`. Nunca toca la carpeta Descargas, los archivos para
  restablecer Windows ni los idiomas
- [x] Reparar archivos dañados de Windows: primero DISM comprueba la imagen de Windows y, solo si está dañada, la repara
  descargando lo que falte de Windows Update (con la API de DISM: progreso y cancelación limpia); después SFC repara los
  archivos del sistema. Dice qué ha encontrado cada paso (el mensaje de SFC, en el idioma de Windows), apunta en el registro
  los archivos reparados y los que no, avisa si hay que reiniciar antes (y entonces propone reiniciar en vez de reparar) o
  después, y recuerda la última reparación de cada
  equipo en `datos\equipos\<ID del equipo>\equipo.json`
- [x] Reparar discos: buscar errores (los NTFS fijos con letra; ni USB, tampoco los discos duros externos, ni tarjetas), todos
  o uno a uno, con Windows en marcha, como `chkdsk /scan`, mediante la clase `MSFT_Volume` de Windows (sus resultados no
  dependen del idioma). Los errores se reparan
  al reiniciar, antes de arrancar, también en los discos que no son C:, para no desconectar un disco con archivos abiertos.
  Después del reinicio dice si Windows lo revisó (y lo que apuntó va al registro). Lo último de cada disco se guarda en
  `datos\equipos\<ID del equipo>\equipo.json`
- [x] Elegir qué programas se abren al encender el ordenador: lo mismo que la pestaña «Aplicaciones de arranque» del
  Administrador de tareas (las claves `Run` del registro, las carpetas Inicio y las apps de la Store con tarea de inicio),
  con un interruptor para cada uno que se aplica al momento y se guarda igual que lo hace él, así que se ve igual en los dos
  sitios. Desactivar no borra ni desinstala nada. Cada programa dice qué es, quién lo hace y si está firmado (o «sin firma
  válida»), y los conocidos llevan una recomendación: «se puede desactivar» (Teams, Spotify, la precarga de Edge…) o «mejor
  dejarlo» (antivirus, audio, touchpad, lo que instalan los drivers), que pide confirmación antes de desactivarlo. Las
  entradas cuyo programa ya no existe (con una ruta completa que no está; si no se sabe qué programa abren, no se tocan) se
  pueden quitar: el acceso directo va a la papelera y lo que tenía el valor del registro queda apuntado en el registro de
  Overhaul

**Auditoría por pestañas:** hechas todas. Falta probar como administrador:
- «Liberar espacio»: el borrado real (la limpieza de Windows Update, Windows.old y la papelera).
- «Reparar discos»: revisar, reparar al reiniciar y lo que dice después del reinicio.
- «Reparar Windows»: una pasada completa, reparar con un reinicio pendiente, cancelar a mitad de SFC y un CBS.log real
  con archivos reparados.
- «Al iniciar» (programas al iniciar): activar y desactivar los de todos los usuarios (y que el Administrador de tareas enseñe lo mismo),
  que Windows respete el cambio en las apps de la Store, una entrada de una directiva y quitar una entrada rota de verdad.

## 📚 Libros electrónicos · versión 0.7

- [x] Detectar el lector conectado: Kindle (los antiguos, como unidad USB, y los de 2024 en adelante, por MTP), Kobo, PocketBook, Tolino y otros
- [x] Ver sus libros con portada, buscarlos, ordenarlos (título, autor, recientes, tamaño) y borrarlos junto con sus notas y subrayados
- [x] Añadir libros arrastrándolos o eligiéndolos: EPUB, Word (DOCX), PDF, AZW3, MOBI, FB2, cómics CBZ, TXT, Markdown y HTML
- [x] Conversor propio, sin Calibre: AZW3 para Kindle, KEPUB para Kobo y EPUB para los demás, con índice, notas, imágenes y portada (si el libro no trae, se le crea una con el título y el autor)
- [x] Elegir el formato con un consejo de cuál va mejor en cada lector, y cambiar el título y el autor antes de copiarlo
- [x] Arreglar las portadas que el Kindle enseña en gris en la biblioteca
- [x] Sin lector conectado, guardar los libros convertidos en una carpeta del equipo
- [x] Expulsar el lector con seguridad
- [x] Una barra con el espacio que le queda al lector (libros, sistema y libre)
- [x] Ver qué ocupa más (libros con sus notas, diccionarios, audiolibros, notas de libros que ya no están, capturas, actualizaciones ya instaladas) y borrarlo para hacer sitio
- [x] Actualizar el Kindle: reconoce el modelo por su número de serie (los más nuevos se eligen una vez de una lista), pregunta a Amazon por su última versión, la descarga y la copia al Kindle; luego se instala desde el propio Kindle con los pasos que da Overhaul

> 💡 Los Kindle de 2024 en adelante (Paperwhite de 12.ª generación, Colorsoft, Kindle 2024, Scribe actualizado) se conectan por MTP,
> como un móvil, y por ahí no se le puede poner la portada a la biblioteca: para ellos se recomienda el AZW3 como «documento personal»,
> que el Kindle enseña con la portada del propio libro. Los libros con DRM no se pueden convertir: solo se copian tal cual, si el lector los abre.

## ⚙️ Ajustes · versión 1.0

- [x] Siempre visible: Overhaul queda por encima de las demás ventanas (también con la chincheta de la barra inferior). Los programas que abre (instaladores, el Administrador de dispositivos, el navegador…) salen delante igualmente, y Overhaul vuelve a quedar encima al volver a él
- [x] Experimental: con «Siempre visible», transparente (al 70 %) mientras usas otra ventana; se ve entero al volver a él o al pasar el ratón por encima
- [x] Tema claro, oscuro o el de Windows, que cambia al momento
- [x] Se guardan en el USB, en `datos\ajustes.json`
- [x] Actualizaciones de Overhaul, en su propia pestaña (General queda solo con las preferencias): al abrir mira en GitHub si hay una versión nueva (como mucho dos veces al día, se puede desactivar), avisa en la barra inferior y la instala con un clic tras comprobar su firma; Overhaul se reinicia solo con ella

## 🗂️ Menos archivos en la carpeta `datos`

Que junto a `Overhaul.exe` haya los menos archivos y carpetas posibles.

**Hecho:**

- [x] La lista de fabricantes va dentro del exe: ya no se descarga a `datos\descargas\fabricantes`
- [x] Los logos WebP se borran al pasarlos a PNG
- [x] Un único `registro.log` por equipo (con lo que dejan los instaladores dentro), en vez de un archivo por sesión
- [x] Un único `equipo.json` por equipo: comprobaciones, historial de chequeos, reparar Windows y revisar discos
- [x] Ventoy se guarda como su `.zip` (antes, unos 45 archivos en 7 subcarpetas) y HP Image Assistant como su `.exe`, sin
  carpetas propias; se descomprimen en la carpeta temporal de Windows solo al usarlos
- [x] Todos los ajustes en un único `datos\ajustes.json`, con una sección por módulo, en vez de la carpeta `ajustes` con un
  archivo por módulo. Se escribe en un archivo aparte que luego sustituye al bueno, para que un corte no lo deje roto
- [x] Fichas del equipo: solo la última (`Ficha del equipo.html`), que sustituye a la anterior
- [x] Guardar sin perder nada: cada archivo se escribe aparte, se fuerza al disco y luego sustituye al bueno. Si el antivirus o
  una copia de seguridad lo tiene abierto, se reintenta y no se da por vacío; solo el que está roto de verdad se aparta como
  `.dañado.json`. Lo de los otros equipos del USB se pasa al formato nuevo en segundo plano, uno a uno

Así, la carpeta `datos` queda en `ajustes.json`, `descargas` (los logos, el zip de Ventoy y HP Image Assistant) y
`equipos\<ID>` con `equipo.json`, `registro.log` y la ficha.

- [x] La firma va en el texto de la versión de GitHub, en una línea al final de las notas («Firma de Overhaul.exe: `…`»),
  y el actualizador la lee de ahí o, si GitHub limita su API, de la página de la versión; si no está o no cuadra, prueba
  la del `.sig` y vuelve a leer la página antes de rechazar la descarga. `Publicar.ps1` la pone sola (sin `gh`, la escribe
  también en la consola) y ya no deja las notas (`notas-vX.md`) en `publish`

**Pendiente:**

- [ ] Dejar de subir `Overhaul.exe.sig` (`Publicar.ps1 -GitHub -SinSig`) dos o tres versiones después de la primera que lee
  la firma de las notas, cuando ya nadie tenga una 0.3: hasta la 0.3.1 solo saben leer el `.sig`

## 🪄 Modo automático y versión 1.0

- [x] En Inicio, cada comprobación que no está bien tiene su botón «Comprobar» (el chequeo del equipo, «Hacer el chequeo» en
  su grupo, porque se hace entero), y pulsar la fila sigue llevando a su sección
- [x] «Comprobar todo»: todo lo que no está bien, con el chequeo del equipo primero (va solo) y después lo demás. Mientras
  tanto el equipo no se suspende, y al acabar se vuelven a mirar el espacio libre y el antivirus
- [x] Varias pruebas a la vez sin estorbarse: cada una dice qué usa de Windows (Windows Update, el disco de Windows,
  winget…), y las que chocan esperan su turno con la fila diciendo a cuál esperan. Como mucho tres a la vez, y nada de lo
  demás (instalar, Backup, Preparar USB…) empieza mientras tanto. Qué choca con qué se revisó pareja por pareja:

  | Va sola | Esperan una a la otra | Van a la vez |
  |---|---|---|
  | El chequeo del equipo (mide el procesador, la memoria y los discos) | Windows Update, Drivers y archivos de Windows (las tres usan Windows Update) · Revisar discos con archivos de Windows y con la Store (cargan el disco) · Aplicaciones, Store y drivers del fabricante (las tres usan winget) | Todo lo demás, y lo que se mira al momento (espacio, licencia, antivirus e internet) |

- [x] La barra de abajo enseña todas las tareas en marcha («3 tareas»), cada una con su progreso y su Cancelar. Al cerrar
  Overhaul se cancelan todas y lo que estaba en cola ya no empieza
- [x] Desde Inicio no se instala nada sin preguntar: los archivos de Windows solo se comprueban (DISM como `/ScanHealth` y
  `sfc /verifyonly`); de la Store solo se mira su cola («Buscar e instalar» pregunta antes); la herramienta del fabricante,
  si hay que instalarla o descargarla, pregunta antes, y la de Lenovo (que instala directamente) solo lleva a su pestaña
- [x] El chequeo del equipo espera a que el procesador esté libre antes de medir (como mucho un minuto) y, en un portátil
  con batería, pregunta antes
- [x] Versiones listas para descargar desde GitHub, sin tener que generarlas
- [x] Repaso de diseño (24/12/2026): las mismas cabeceras de tarjeta, avisos y nombres de botones en todas las secciones
  («Buscar otra vez», «Con avisos / Con problemas»), un solo botón de acento por zona, la barra de abajo y su lista de
  tareas, Inicio y Equipo con poco ancho, «Ver ficha completa» que lee la ficha, y la pestaña «Al iniciar»
- [x] Repaso de textos y ayuda (24/12/2026): que cada texto diga lo que hace de verdad la app y cite los botones con su
  nombre, avisos que dicen qué hacer, plurales, nombres para el Narrador en los botones de icono y el README al día
- [ ] Más adelante, del repaso de diseño: un ancho máximo para el contenido (ahora, a 1180 px, hay líneas de unos 150
  caracteres, y más con la ventana maximizada), descripciones más cortas en las cabeceras y filas de ajuste largas
  (Diagnóstico, Ajustes) y las pestañas en la cabecera fija de la sección, para que no se vayan al bajar

**Falta probar** (como administrador):

- Comprobar los archivos de Windows desde Inicio: una pasada sin daños, con un reinicio pendiente, cancelar a mitad de SFC
  y un CBS.log real con daños de `sfc /verifyonly`
- Varias comprobaciones reales a la vez (Windows Update, aplicaciones, revisar discos, drivers) y «Comprobar todo» de
  principio a fin
- La Store con apps en cola («Mirar») y «Buscar e instalar» desde Inicio; buscar con Dell Command | Update sin instalar
  (pregunta antes de instalarlo)
