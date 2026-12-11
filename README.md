<p align="center">
  <img src="assets/logo/overhaul.png" width="128" alt="Logo de Overhaul">
</p>

<h1 align="center">Overhaul</h1>

<p align="center">
  <b>Tu caja de herramientas en un USB para dejar a punto cualquier ordenador con Windows.</b><br>
  Formateas, enchufas el USB, abres Overhaul… y en unos clics tienes el equipo listo.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Windows-10%20y%2011-0078D4" alt="Windows 10 y 11">
  <img src="https://img.shields.io/badge/portable-no%20se%20instala-2ea44f" alt="Portable">
  <img src="https://img.shields.io/badge/versi%C3%B3n-0.1-blue" alt="Versión 0.1">
  <img src="https://img.shields.io/badge/estado-en%20desarrollo-orange" alt="En desarrollo">
</p>

<p align="center">
  <a href="#-qué-es-overhaul">Qué es</a> ·
  <a href="#-qué-puede-hacer-hoy">Qué hace hoy</a> ·
  <a href="#-cómo-se-usa">Cómo se usa</a> ·
  <a href="#️-hoja-de-ruta">Hoja de ruta</a> ·
  <a href="#-preguntas-frecuentes">Preguntas</a>
</p>

---

## 💡 Qué es Overhaul

Cada vez que formateas un ordenador toca lo mismo: instalar el navegador y tus programas, actualizar Windows,
comprobar que todo funciona, recuperar tus archivos… Overhaul reúne todo eso **en un solo programa que llevas en un USB**.

- **No se instala.** Es un único archivo, `Overhaul.exe`, que funciona directamente desde el USB.
- **No necesita nada más.** Funciona en cualquier Windows 10 u 11 recién instalado.
- **Va al grano.** Todo en español, con botones claros y un registro que te cuenta lo que va haciendo.
- **Es seguro.** Solo descarga de las webs oficiales y comprueba que cada descarga es la original.

Ese mismo USB sirve también para **instalar Windows o Linux**: Overhaul lo prepara con
[Ventoy](https://www.ventoy.net/), y solo tienes que copiar ahí los archivos de instalación (ISO).

## ✨ Qué puede hacer hoy

| | Herramienta | Para qué sirve |
|:-:|---|---|
| 🩺 | **Estado del equipo** | Revisa en un minuto los discos, la memoria, el procesador, la gráfica, la batería y la red, y te dice con un semáforo 🟢🟡🔴 si algo va mal. Guarda cada revisión en el USB para que veas **cómo evoluciona tu equipo entre formateos**. |
| 📋 | **Ficha y licencia** | Todo el hardware del equipo (placa, memoria ranura por ranura, pantallas, discos, red…), **si Windows está activado y la clave que trae la placa**. La guarda como una página web **sin datos personales** (ni claves, ni números de serie, ni datos de red), lista para enseñarla si vendes el equipo, imprimirla o pasarla a PDF. |
| 📦 | **Apps** | Marca las aplicaciones que quieres (Chrome, Discord, VLC, 7-Zip, LibreOffice, las de ArtCraft, la de los drivers de tu gráfica…) y se instalan solas. Recuerda tu selección para la próxima vez y no te deja reinstalar lo que ya tienes. |
| 🔄 | **Actualizar** | Busca e instala las actualizaciones de **Windows Update**, también drivers y el antivirus, y te avisa cuando hay que reiniciar. Pone al día **todas tus aplicaciones** de una vez, sin ventanas, y las de la **Microsoft Store**, viendo el progreso de cada una. En **Drivers** ves el de cada pieza del equipo, las que no tienen driver y los nuevos que hay, y en los HP, Dell y Lenovo profesionales instalas los drivers, la BIOS y el firmware de su fabricante con su herramienta oficial. |
| 🧹 | **Mantenimiento** | **Quita las apps que trae Windows y no usas** (Candy Crush, Xbox, Clipchamp, Noticias, las que Microsoft ya ha retirado…) para todos los usuarios del equipo y **sin que vuelvan** con las actualizaciones. Vienen marcadas las que casi nadie usa, cada una dice para qué sirve y recuerda lo que eliges. También impide que Windows instale por su cuenta juegos y apps de publicidad. **Libera espacio** en el disco de Windows con los mismos limpiadores que el Liberador de espacio de Windows: archivos temporales, la carpeta `Windows.old`, la limpieza de Windows Update, la optimización de distribución, informes de errores, miniaturas… Dice cuánto ocupa cada cosa y vienen marcadas las que se pueden borrar sin perder nada (la papelera y los volcados de memoria, solo si los marcas). **Repara los archivos dañados de Windows** con DISM y SFC, las herramientas del propio Windows, sin abrir la consola: con su progreso, lo que ha encontrado cada una en palabras normales y un aviso si hay que reiniciar. **Repara los errores de los discos**: los busca como chkdsk, con el equipo funcionando, y si alguno tiene errores lo deja listo para que Windows lo repare al reiniciar; después te dice si se revisó (cómo están los discos se ve en *Estado del equipo*). **Elige qué programas se abren al encender el ordenador**, con un interruptor para cada uno y una recomendación para los conocidos (qué se puede desactivar y qué conviene dejar). |
| 📡 | **Red e IoT** | Encuentra en unos segundos **todos los aparatos de tu red** con su nombre, su fabricante y sus servicios (web, MQTT, escritorio remoto, cámaras…), con un botón para abrir su web. Te avisa de los **aparatos nuevos**, **enciende tus PC a distancia** y tiene un **monitor serie** para tus placas ESP32 y Arduino. |
| 📚 | **Ebook** | Detecta tu lector (**Kindle**, también los de 2024 en adelante, **Kobo**, **PocketBook** o **Tolino**) y te enseña **sus libros con portada**, para buscarlos, ordenarlos y borrarlos. **Arrastra tus libros** (EPUB, Word, PDF, AZW3, MOBI, FB2, TXT o HTML) y se convierten **sin Calibre** al formato que mejor lee tu lector, con su índice y su portada, eligiendo el formato con un consejo de cuál te conviene. Arregla las portadas que el Kindle enseña en gris. Una barra te dice **cuánto espacio le queda** y con «Ver qué ocupa más» borras lo que sobra. En los Kindle, reconoce el modelo y **lo actualiza** con la versión oficial de Amazon. Sin lector, guarda los libros convertidos en una carpeta. |
| 💾 | **Preparar USB** | En *Ajustes*, en su propia pestaña. Muestra los USB conectados y si tienen Ventoy y qué versión. Con un botón prepara un USB: instala o actualiza Ventoy, crea las carpetas para las ISOs y copia Overhaul. También el USB desde el que se ejecuta: Overhaul se abre un momento desde el equipo y vuelve al USB con todos sus datos. Al instalar Ventoy de cero puede guardar antes lo que había en el USB y devolverlo después. Si un USB tiene un Ventoy antiguo, lo actualiza con un clic sin borrar nada. Descarga las ISO de Windows y Linux en cualquier USB sin formatearlo. Expulsa los USB con seguridad y, el suyo, cerrándose antes y avisando de cuándo se puede retirar. |
| 🖥️ | **Inicio** | Ficha rápida de tu ordenador: modelo, número de serie, Windows, procesador, memoria, gráfica y discos. Debajo, **todas las comprobaciones que hace Overhaul** con cómo salieron la última vez en ese equipo (✅ bien, ⚠️ con avisos, ❌ con problemas o ⚪ sin comprobar), para ver de un vistazo **qué falta por revisar**; pulsando una vas a donde se comprueba. Lo que salió bien hace más de un mes pasa a aviso, para que lo vuelvas a comprobar. |
| 🟢 | **Indicador de red** | Un LED en la barra inferior te dice si hay internet (🟢), si hay red pero no internet (🟡, también cuando una Wi-Fi pide iniciar sesión) o si no hay red (🔴), y si vas por cable o por Wi-Fi. Sin internet, lo que descarga algo se desactiva y la sección te explica por qué. |
| ⚙️ | **Ajustes** | **Siempre visible**: Overhaul queda por encima de las demás ventanas para seguir una tarea mientras haces otra cosa (también con la chincheta 📌 de la barra inferior), y los programas que abre salen delante igualmente. Opcionalmente, **transparente mientras usas otra ventana** *(experimental)*. **Tema claro, oscuro o el de Windows**. Se guardan en el USB. **Se actualiza solo**: cuando hay una versión nueva en GitHub te avisa abajo y la instala con un clic, comprobando antes su firma; tus datos (ajustes, equipos y descargas) no se tocan. |

## 🚀 Cómo se usa

1. **Descarga `Overhaul.exe`** de la última versión en [GitHub](https://github.com/LegendarySurfer/Overhaul/releases/latest)
   y cópialo en tu USB, dentro de una carpeta llamada `Overhaul`. Desde entonces se actualiza solo.
2. **Enchufa el USB** en el ordenador que quieras poner a punto y abre `Overhaul.exe`.
3. **Acepta el aviso de Windows** que pide permisos de administrador (hacen falta para instalar programas y revisar el equipo).
4. **Elige una herramienta** en el menú de la izquierda. Abajo verás el progreso y, si quieres, el registro con todo lo que hace.

> 💡 Todo lo que Overhaul guarda (registros, revisiones del equipo, tu selección de apps, descargas) se queda
> **en el propio USB**, en una sola carpeta oculta (`datos`) junto a `Overhaul.exe`. Nada se queda en el ordenador.

## 🗺️ Hoja de ruta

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
| 🗄️ | Copia de seguridad | Guardar tus cosas antes de formatear y recuperarlas después | 0.5 | ⏳ |
| 🧹 | Mantenimiento | Limpiar, reparar y acelerar Windows | 0.6 | 🔨 |
| 📚 | Libros electrónicos | Ver los libros de tu Kindle, Kobo o PocketBook y añadir nuevos, convertidos para que se lean bien y con su portada | 0.7 | ✅ |
| ⚙️ | Ajustes | Preferencias de Overhaul: siempre visible, transparencia y tema | 1.0 | ✅ |
| 🪄 | Modo automático | Un solo botón que deja el equipo listo después de formatear | 1.0 | ⏳ |

### 💾 Preparar USB · versión 0.2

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

### 🖥️ Ficha del equipo · versión 0.3

- [x] Resumen del hardware en la pantalla de Inicio
- [x] Lista de comprobaciones en Inicio: el estado del equipo (pieza por pieza), errores de los discos, archivos de Windows, espacio
  libre, Windows Update, aplicaciones, Microsoft Store, drivers (también los del fabricante), licencia de Windows, antivirus
  e internet, cada una con ✅ bien, ⚠️ avisos, ❌ problemas o ⚪ sin comprobar y la fecha de la última vez. Los resultados se
  guardan por equipo en `datos\equipos\<ID del equipo>\comprobaciones.json`; licencia, antivirus, internet y espacio se miran al momento.
  Un resultado bueno de hace más de un mes pasa a ⚠️ aviso: el equipo puede haber cambiado desde entonces
- [x] Salud de los discos (también los errores del sistema de archivos que ya conoce Windows y la última revisión de
  *Mantenimiento › Reparar discos*, solo para verlos), la batería y los dispositivos sin driver (dentro de *Estado del equipo*)
- [x] Ficha completa: placa, BIOS, arranque UEFI, Secure Boot y TPM, memoria ranura por ranura, pantallas, discos, red, sonido y batería
- [x] Licencia de Windows: si está activado, qué tipo de licencia es, qué clave trae la placa y qué edición instalar al formatear
- [x] Informe en una página web para guardar, imprimir o enviar, con la ficha y el último chequeo del estado
- [x] El informe no lleva datos personales (claves, números de serie, MAC, IP ni nombre del equipo), para poder enseñarlo al vender el equipo

### 📦 Apps · versión 0.3

- [x] Una selección de las apps más útiles de Ninite y todas las de ArtCraft, por categorías y con su logo
- [x] Estado de cada app de ArtCraft (alfa, en desarrollo…), que desaparece cuando la app está terminada
- [x] Las apps ya instaladas aparecen marcadas y no se pueden reinstalar
- [x] Tu selección se recuerda para el próximo formateo
- [x] **Hydra Launcher**, el lanzador de videojuegos, con su instalador oficial de GitHub
- [x] **Drivers y hardware**: solo salen las que sirven para tu equipo. La de la gráfica y el procesador (NVIDIA App,
  AMD Software o Intel Driver & Support Assistant), la de la marca del equipo (Dell, HP, Lenovo o ASUS) y utilidades
  para ver el hardware (GPU-Z, CPU-Z, HWiNFO, CrystalDiskInfo y Display Driver Uninstaller)

### 🔌 Electrónica e IoT · versión 0.3

Una categoría nueva dentro de *Apps* para trabajar con placas y aparatos conectados:

- [x] **Arduino IDE 2**: programar placas Arduino y ESP32
- [x] **Advanced IP Scanner**: encontrar la dirección IP de un sensor, una cámara o una placa recién conectada a tu red (los ESP32 aparecen con su fabricante, *Espressif*)
- [x] **Wireshark**: ver qué datos envía exactamente un aparato por la red

> 💡 Para capturar tráfico, Wireshark necesita **Npcap**. Su versión gratuita no se puede instalar de forma
> automática, así que, si falta, Overhaul te avisa al terminar: descárgalo de [npcap.com](https://npcap.com/#download)
> e instálalo con las opciones que trae marcadas.

### 🔄 Actualizar · versión 0.4

- [x] Buscar e instalar las actualizaciones de Windows, con los drivers y el antivirus, y avisar cuando hay que reiniciar
- [x] Avisar si el equipo tiene Windows 10, que ya no recibe actualizaciones
- [x] Actualizar las aplicaciones instaladas: con winget casi todas, las de ArtCraft y Hydra Launcher con su instalador oficial y, si winget aún no está disponible, las del catálogo con Ninite
- [x] Actualizar las aplicaciones de la Microsoft Store con la propia Store, viendo el progreso de cada app
- [x] Drivers: los de cada pieza del equipo (gráfica, chipset, red, sonido, discos, BIOS…), las piezas sin driver y los drivers nuevos de Windows Update, también los opcionales
- [ ] Drivers de la gráfica: el último de NVIDIA, AMD o Intel
- [x] Drivers, BIOS y firmware de los equipos de marca con la herramienta oficial del fabricante, sin ventanas: HP Image Assistant en los HP profesionales (portable, en `datos\descargas`), Dell Command | Update en los Dell profesionales y Lenovo System Update en los ThinkPad, ThinkCentre y ThinkStation. La BIOS y el firmware salen sin marcar. En los domésticos de esas marcas dice qué app del fabricante instalar desde Apps *(falta probarlo en un equipo profesional de cada marca)*
- [ ] Drivers del chipset en los equipos montados por piezas

> 💡 La BIOS nunca se marca sola: si se va la luz mientras se actualiza, la placa puede quedar inservible. En los portátiles
> se prefiere el driver de gráfica del fabricante del equipo, y en los sobremesa, el último de NVIDIA, AMD o Intel.

### 📡 Red e IoT · versión 0.4

Un escáner de red propio, como Advanced IP Scanner pero dentro de Overhaul y sin instalar nada:

- [x] Encontrar todos los aparatos de la red en unos segundos, también los que no responden al ping (con su IP y su MAC)
- [x] El nombre de cada aparato (el de los PC con Windows y los NAS, y el que conoce el router)
- [x] El fabricante de cada aparato (Espressif, Raspberry Pi, TP-Link…) y avisar de las MAC privadas de los móviles
- [x] Sus servicios (web, MQTT, escritorio remoto, cámaras…) y un botón para abrir su web
- [x] Ponerles nombre, avisar de los aparatos nuevos, encender un PC a distancia y los nombres `.local`
- [x] Placas conectadas por USB (ESP32, Arduino…) y su monitor serie
- [ ] Grabar en un ESP32 un firmware ya hecho (WLED, Tasmota, ESPHome…) con esptool, la herramienta oficial de Espressif, portable en `datos\descargas`
- [ ] Grabar el tráfico de la red con pktmon (viene con Windows, sin instalar nada) en un archivo `.pcapng` para abrirlo en Wireshark, con un resumen de con qué servidores habla cada aparato. Límite: el PC solo ve su propio tráfico, salvo el de los aparatos conectados a la zona Wi-Fi que crea el propio PC

> 💡 Para saber qué servicios tiene cada aparato, Overhaul prueba unos 25 puertos conocidos, como hace Advanced IP Scanner.
> En la red de una empresa, algunos cortafuegos y antivirus lo pueden tomar por un escaneo de puertos: pregunta antes si no es tu red.

### 🗄️ Copia de seguridad · versión 0.5

- [ ] Copiar tus carpetas personales (Documentos, Escritorio, Imágenes…) al disco que elijas
- [ ] Guardar la lista de aplicaciones instaladas
- [ ] Guardar las redes Wi-Fi y sus contraseñas
- [ ] Guardar la clave de Windows que trae la placa
- [ ] Guardar los marcadores de los navegadores
- [ ] Restaurarlo todo después de formatear

### 🧹 Mantenimiento · versión 0.6

- [x] Quitar las apps que trae Windows de serie y no usas (Candy Crush, Xbox, Clipchamp…), sin que vuelvan a aparecer: solo salen las
  que hay en el equipo, por grupos (retiradas por Microsoft, juegos y apps de otras empresas, apps de Microsoft, Xbox), cada una con
  para qué sirve y marcadas las que casi nadie usa. Se quitan para todos los usuarios, dejan de prepararse para los usuarios nuevos y
  se apuntan como quitadas para que las actualizaciones grandes de Windows no las reinstalen. Lo marcado se recuerda en
  `datos\ajustes\apps-de-windows.json`
- [x] Impedir que Windows instale por su cuenta juegos y apps de publicidad (para tu usuario y los que se creen después)
- [x] Liberar espacio en el disco de Windows con los limpiadores del propio Windows (los del Liberador de espacio): archivos
  temporales, la instalación anterior (`Windows.old`), la limpieza de Windows Update, la optimización de distribución, restos de
  instalar y actualizar Windows, informes de errores, miniaturas, la caché de DirectX, Microsoft Defender y otros restos; la
  papelera y los volcados de memoria, sin marcar. Dice cuánto ocupa cada cosa y cuánto espacio libre queda, avisa de lo que no se
  puede deshacer y recuerda lo marcado en `datos\ajustes\liberar-espacio.json`. Nunca toca la carpeta Descargas, los archivos para
  restablecer Windows ni los idiomas
- [x] Reparar archivos dañados de Windows: primero DISM comprueba la imagen de Windows y, solo si está dañada, la repara
  descargando lo que falte de Windows Update (con la API de DISM: progreso y cancelación limpia); después SFC repara los
  archivos del sistema. Dice qué ha encontrado cada paso (el mensaje de SFC, en el idioma de Windows), apunta en el registro
  los archivos reparados y los que no, avisa si hay que reiniciar antes o después y recuerda la última reparación de cada
  equipo en `datos\equipos\<ID del equipo>\reparar-windows.json`
- [x] Reparar discos: buscar errores (los NTFS fijos con letra; ni USB ni tarjetas) con Windows en marcha, como
  `chkdsk /scan`, mediante la clase `MSFT_Volume` de Windows (sus resultados no dependen del idioma). Los errores se reparan
  al reiniciar, antes de arrancar, también en los discos que no son C:, para no desconectar un disco con archivos abiertos.
  Después del reinicio dice si Windows lo revisó (y lo que apuntó va al registro). Lo último de cada disco se guarda en
  `datos\equipos\<ID del equipo>\revisar-discos.json`
- [x] Elegir qué programas se abren al encender el ordenador: lo mismo que la pestaña «Aplicaciones de arranque» del
  Administrador de tareas (las claves `Run` del registro, las carpetas Inicio y las apps de la Store con tarea de inicio),
  con un interruptor para cada uno que se aplica al momento y se guarda igual que lo hace él, así que se ve igual en los dos
  sitios. Desactivar no borra ni desinstala nada. Cada programa dice qué es, quién lo hace y si está firmado, y los conocidos
  llevan una recomendación: «se puede desactivar» (Teams, Spotify, la precarga de Edge…) o «mejor dejarlo» (antivirus,
  audio, touchpad, lo que instalan los drivers), que pide confirmación antes de desactivarlo. Las entradas cuyo programa ya
  no existe se pueden quitar

### 📚 Libros electrónicos · versión 0.7

- [x] Detectar el lector conectado: Kindle (los antiguos, como unidad USB, y los de 2024 en adelante, por MTP), Kobo, PocketBook, Tolino y otros
- [x] Ver sus libros con portada, buscarlos, ordenarlos (título, autor, recientes, tamaño) y borrarlos junto con sus notas y subrayados
- [x] Añadir libros arrastrándolos o eligiéndolos: EPUB, Word (DOCX), PDF, AZW3, MOBI, FB2, TXT y HTML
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

### ⚙️ Ajustes · versión 1.0

- [x] Siempre visible: Overhaul queda por encima de las demás ventanas (también con la chincheta de la barra inferior). Los programas que abre (instaladores, el Administrador de dispositivos, el navegador…) salen delante igualmente, y Overhaul vuelve a quedar encima al volver a él
- [x] Experimental: con «Siempre visible», transparente (al 70 %) mientras usas otra ventana; se ve entero al volver a él o al pasar el ratón por encima
- [x] Tema claro, oscuro o el de Windows, que cambia al momento
- [x] Se guardan en el USB, en `datos\ajustes\ajustes.json`
- [x] Actualizaciones de Overhaul, en su propia pestaña (General queda solo con las preferencias): al abrir mira en GitHub si hay una versión nueva (como mucho dos veces al día, se puede desactivar), avisa en la barra inferior y la instala con un clic tras comprobar su firma; Overhaul se reinicia solo con ella

### 🪄 Modo automático y versión 1.0

- [ ] Un asistente que, tras formatear, actualiza Windows, instala tus apps y restaura tu copia de seguridad, en orden y sin vigilarlo
- [x] Versiones listas para descargar desde GitHub, sin tener que generarlas
- [ ] Repaso final de diseño, textos y ayuda

## ❓ Preguntas frecuentes

<details>
<summary><b>¿Tengo que instalar algo en el ordenador?</b></summary>

No. Overhaul funciona directamente desde el USB y no deja nada instalado en el equipo. Las herramientas que
necesita (como Ventoy) las descarga la primera vez a la carpeta `datos\descargas` del propio USB.
</details>

<details>
<summary><b>¿Por qué pide permisos de administrador?</b></summary>

Porque instalar programas, revisar la salud de los discos o preparar un USB son cosas que Windows solo permite a un
administrador. Si dices que no, Overhaul se cierra sin tocar nada.
</details>

<details>
<summary><b>¿Puede borrar mis datos?</b></summary>

Tus documentos, no. <i>Preparar USB</i> (en <i>Ajustes</i>) borra el USB al instalar Ventoy: te pedirá confirmación de forma
muy clara antes de hacerlo y <b>nunca</b> trabaja con los discos internos del ordenador, solo con USB. Si caben en el
ordenador, puede guardar antes lo que tiene el USB y devolverlo después: si algo no pudiera volver, se queda guardado en
<code>C:\Overhaul-respaldo-USB</code>.

<i>Mantenimiento › Liberar espacio</i> borra archivos que Windows ya no necesita (temporales, restos de actualizaciones…),
siempre con los limpiadores del propio Windows y después de enseñarte la lista y pedirte confirmación. Solo dos cosas pueden
contener algo tuyo y lo avisa: la papelera (sin marcar si no la marcas tú) y <code>Windows.old</code>, donde puede quedar algún
archivo de antes de una actualización grande de Windows.
</details>

<details>
<summary><b>¿Necesito internet?</b></summary>

Para descargar aplicaciones, Ventoy o actualizaciones, sí. La revisión del estado del equipo y la ficha funcionan sin conexión.
</details>

<details>
<summary><b>¿De dónde salen las aplicaciones? ¿Son seguras?</b></summary>

De sus fuentes oficiales: las de [Ninite](https://ninite.com/) (Chrome, VLC, 7-Zip…), las de
[ArtCraft](https://getartcraft.com/) (alternativas gratuitas a Photoshop, Premiere y compañía) y Hydra Launcher, de su
página de [GitHub](https://github.com/hydralauncher/hydra). Las de drivers y hardware salen de winget y de la Microsoft
Store (las dos de Microsoft) y, la NVIDIA App y AMD Software, de la web de NVIDIA y de AMD. Las de ArtCraft y Hydra
Launcher se comprueban con su huella digital antes de instalarse; las de winget, también (lo hace winget), y las de
NVIDIA y AMD, con su firma digital: si no está firmada por NVIDIA o por AMD, no se instala. Ten en cuenta que la versión
gratuita de Ninite es para uso personal.
</details>

<details>
<summary><b>¿Qué quiere decir "Alfa" o "En desarrollo" junto a una app?</b></summary>

Que sus autores aún la están terminando: puede tener fallos o funciones a medias. Cuando la publiquen como terminada,
esa etiqueta desaparecerá sola.
</details>

<details>
<summary><b>¿Cómo se actualiza Overhaul?</b></summary>

Solo. Al abrirlo, mira en las [versiones de GitHub](https://github.com/LegendarySurfer/Overhaul/releases) si hay una
nueva y, si la hay, te lo dice con un botón en la barra de abajo. En <i>Ajustes</i> ves qué cambia y la instalas con un
clic: se descarga, se comprueba que está firmada por quien publica Overhaul (si no, no se instala) y Overhaul se cierra y
se vuelve a abrir ya actualizado. Tus ajustes, registros, informes y herramientas se quedan como estaban. Nunca se instala
nada sin que lo pidas, y si no quieres que mire al abrir, se desactiva en <i>Ajustes</i>.
</details>

<details>
<summary><b>¿Dónde están los registros y las revisiones?</b></summary>

En el USB, junto a `Overhaul.exe`, en la carpeta `datos`, que está oculta para que solo se vea el programa (en el Explorador,
*Vista › Mostrar › Elementos ocultos*). Dentro hay tres carpetas:

- `ajustes`: tus preferencias, tu selección de apps y los nombres que pones a los aparatos de tu red.
- `equipos\<ID del equipo>`: todo lo de cada ordenador por el que pasa el USB: sus revisiones (`estado`), sus fichas, sus
  comprobaciones y sus registros (`registros`).
- `descargas`: lo que Overhaul descarga y puede volver a descargar (Ventoy, logos de apps…).

Los botones <i>Abrir carpeta de datos</i> (en *Inicio*), <i>Abrir carpeta de registros</i> (abajo, junto al registro) y
<i>Abrir carpeta del equipo</i> (en *Equipo › Ficha y licencia*) te llevan directamente. Si vienes de una versión anterior, las carpetas antiguas (`config`, `logs`, `informes` y
`tools`) pasan solas a `datos` la primera vez que la abres.
</details>

---

## 👩‍💻 Para desarrolladores

<details>
<summary>Compilar, probar y publicar</summary>

Overhaul está hecho en **C# con WPF sobre .NET 10** y el tema Fluent de Windows (claro, oscuro o el del sistema, según
*Ajustes*).

**Requisitos:** SDK de .NET 10 (`winget install Microsoft.DotNet.SDK.10`) y, opcionalmente, Visual Studio 2026 o
VS Code con C# Dev Kit.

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

# Generar el exe portable (un único archivo de unos 60 MB que lleva .NET dentro)
.\Publicar.ps1            # deja publish\Overhaul.exe
.\Publicar.ps1 -Unidad E  # además lo copia a E:\Overhaul\Overhaul.exe

# Solo en Debug: probar el actualizador sin publicar nada, con un release.json como el de la API de GitHub servido en
# local y versiones firmadas con una clave de pruebas (solo se actualiza el exe de un único archivo, no el de dotnet run)
$env:OVERHAUL_ACTUALIZACION_ORIGEN = 'http://127.0.0.1:8765/release.json'
$env:OVERHAUL_ACTUALIZACION_CLAVE = 'C:\pruebas\clave-publica-de-pruebas.pem'
```

**Publicar una versión.** Overhaul se actualiza solo desde las versiones («releases») de GitHub, y solo instala las que
están firmadas con la clave de las actualizaciones (ECDSA P-256; la pública va dentro del exe, en
`Services\SelfUpdate\clave-publica.pem`). La privada **no está en el repositorio**: vive en
`%USERPROFILE%\.overhaul\clave-actualizaciones.pem` y hay que guardar una copia en lugar seguro; sin ella no se pueden
publicar versiones que los Overhaul instalados acepten. Para publicar desde otro equipo, copia allí esa misma clave (por un
USB, nunca por correo ni a GitHub) en vez de generar otra: con una clave nueva, los Overhaul instalados rechazan la versión. Firmar necesita PowerShell 7 (`winget install Microsoft.PowerShell`).

```powershell
.\Publicar.ps1 -GenerarClave   # solo la primera vez: crea las dos claves (nunca sobrescribe una que ya exista)

# 1. Sube <Version> en src\Overhaul\Overhaul.csproj, haz commit y git push
# 2. Genera, firma y publica la versión v<Version> con Overhaul.exe y Overhaul.exe.sig
.\Publicar.ps1 -GitHub                                  # notas: los commits desde la versión anterior
.\Publicar.ps1 -GitHub -Notas "- Arreglado el arranque"  # o las que escribas (Markdown)
```

Con [GitHub CLI](https://cli.github.com/) (`gh`) la versión se crea sola; si no, se abre la página de versión nueva ya
rellena y la carpeta con los dos archivos, para arrastrarlos y pulsar *Publish release*.

**Estructura del código** (`src\Overhaul`):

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
| `Services\Network` | Escáner de red: ping y ARP, nombres (NetBIOS, DNS y mDNS), fabricantes, servicios, aparatos recordados y Wake-on-LAN |
| `Services\Serial` | Placas USB y monitor serie |
| `Services\SelfUpdate` | Las actualizaciones de Overhaul: busca la última versión en GitHub, comprueba su firma y cambia el exe |
| `Themes` | Estilos y logo |

Los iconos de la interfaz son caracteres de la fuente Segoe Fluent Icons (por ejemplo, E80F es «Inicio»).
</details>

He terminado la auditoría de Ebook. No he cambiado nada del código. La unidad de prueba Q: ya está quitada.

Cómo la he hecho:

Un agente ha revisado el código de la conversión de libros y otro el de lectores, biblioteca, espacio y actualización del Kindle.
Yo he probado la sección con libros de muestra generados para la prueba (EPUB con portada, imagen, tabla y nota; Word; FB2; HTML; TXT en UTF-8 y en Windows-1252; PDF; un EPUB roto) y con un Kindle simulado en una unidad de prueba.
He comprobado en el código o probando lo que dicen los agentes. Uno creía que el lector desaparecía al volver a la sección; no pasa (lo que sí pasa está en el punto 16).
Lo que funciona bien:

La conversión a AZW3, EPUB y KEPUB de los seis libros convertibles. Al volver a leerlos conservan título, autor, índice, imágenes, tabla, nota, tildes y portada, también la generada para los libros que no traen.
Enviar al Kindle con sus miniaturas, reparar portadas, y borrar un libro con sus notas y su miniatura.
Volver a enviar un libro no lo duplica.
A 680 px no se sale nada.
Fallos de funcionamiento
Si hay una tarea en marcha (de cualquier sección), no se detecta que conectas o quitas el lector, y no se vuelve a mirar al terminar la tarea. Si entras en Ebook mientras tanto, sale «No hay ningún lector».
Cancelar la copia de la actualización del Kindle no la para: sigue hasta el final y queda como copiada.
«Ver qué ocupa más» marca para borrar las notas de libros AZW4 que siguen en el Kindle, como si fueran de libros que ya no están.
Notas (.sdr):
En Kobo y PocketBook (con KOReader), borrar un libro deja sus notas.
Si dos libros se llaman igual (Libro.pdf y Libro.azw3), borrar uno se lleva las notas del otro.
En los Kindle de 2024 (MTP), con dos archivos de nombre igual se borra el equivocado, y «Ver qué ocupa más» acaba en un error inesperado.
El panel «Qué ocupa más» se vuelve a abrir solo después de cerrarlo (al borrar, añadir o copiar la actualización) y vuelve a recorrer todo el lector.
Los errores no se ven:
Si falla «Ver qué ocupa más», el panel queda vacío sin explicación.
Si falla leer la biblioteca, dice «Todavía no tiene libros».
Un aparato MTP que da error (por ejemplo un BOOX en «solo carga») hace que no se detecte ningún lector, tampoco los que van por USB.
Si se desconecta el lector a mitad de «Añadir», sigue convirtiendo todos los libros que faltan para que fallen uno a uno.
Cualquier aparato de Amazon por MTP (una tablet Fire) se toma por un Kindle.
En los Kindle de 2024, «Añadidos recientemente» no ordena, porque no se lee la fecha.
Siguen activos durante una tarea «Ver qué ocupa más», «Cambiar modelo» y el menú «Borrar del lector…». Cambiar el modelo durante la copia acaba marcando como copiada otra versión.
En «Reparar portadas», un libro ilegible corta la reparación de todos los demás.
Si Amazon no da el tamaño de la actualización, no se comprueba si cabe antes de borrar las actualizaciones viejas.
Buscar distingue tildes: «perez» no encuentra «Pérez» y «lucia» no encuentra «Lucía» (probado).
Con dos lectores conectados, después de un refresco la lista de lectores se queda en blanco (probado).
Fallos de la conversión
MOBI antiguos (Mobipocket):
Fallan al añadirlos si antes no se ha abierto ningún EPUB, FB2 o TXT.
En el Kindle cortan la lectura de la biblioteca: el resto de libros se quedan sin portada y salen los diccionarios.
Imágenes del HTML:
Las imágenes incrustadas (data:) se pierden (probado). Lo mismo les pasa a las de un EPUB al pasarlo a AZW3.
Las rutas ../imagenes/… no se encuentran.
Un HTML guardado desde Word sale con XHTML mal formado en los tres formatos.
Las portadas SVG de Sigil y Calibre salen rotas en el Kindle.
Portada dañada:
El libro se copia, pero se marca «No se ha podido añadir».
El AZW3 queda sin portada en vez de generarle una.
CBZ sale en «Elegir archivos», pero siempre falla: no hay ningún lector con el que se pueda usar. Decisión tuya: quitarlo de la lista, o pasarlo tal cual a Kobo y PocketBook, que lo leen.
FB2 con las notas agrupadas por capítulo: se pierden las notas.
EPUB con las notas fuera del orden de lectura: enlaces rotos en EPUB y KEPUB, y contenido perdido en AZW3.
EPUB cuya portada aparece con mayúsculas distintas en distintos sitios del libro: el Kobo no enseña la portada en la biblioteca.
Un Word con contraseña da un error en inglés («End of Central Directory…»).
Una fuente o imagen dañada tira la conversión entera en vez de saltarse.
Un MOBI o AZW3 sin código ASIN (el identificador de Amazon) deja una miniatura huérfana cada vez que se envía.
Guardar en carpeta sobrescribe sin avisar, incluso el original si está en la misma carpeta con el mismo nombre.
Word: se pierden los cuadros de texto, las imágenes agrupadas y el contenido de los controles que hay dentro de tablas.
Un TXT o HTML que dice ser «utf-16» o «us-ascii» sin serlo sale ilegible o sin tildes.
La fecha que se escribe dentro del EPUB depende del idioma de Windows (con calendario tailandés o árabe sale otro año).
Interfaz
Narrador: no tienen nombre los botones de solo icono (Quitar de la lista, Cerrar, Borrar del lector), Actualizar y Elegir archivos, ni los campos Título, Autor, Buscar, Orden, Formato y Modelo. Es lo mismo que se arregló en Ajustes.
Con el teclado no se puede borrar un libro: el botón solo sale al pasar el ratón y el menú es de clic derecho.
La barra de espacio enseña también las partes vacías: sale «Diccionarios y audiolibros 1 KB» sin tener ninguno, porque 0 se escribe como «1 KB».
Propuesta: el consejo del formato es un párrafo largo que se repite en cada libro (con 7 libros, 7 veces el mismo). Lo enseñaría solo al cambiar el formato o detrás de un icono ⓘ.
Propuesta: los libros ya añadidos siguen con sus cajas desactivadas, y el botón dice «Añadir 0 libros al Kindle». Los dejaría en una línea compacta (✓ título → dónde ha quedado) y quitaría el «0».
Un archivo ilegible enseña cajas vacías de título y autor. Mejor el nombre del archivo y el error.
«AZW3 (para Kindle) (recomendado)» lleva dos paréntesis seguidos: mejor «AZW3 para Kindle · recomendado».
La lista de modelos del Kindle sale vacía, sin ningún texto. Mejor «Elige el modelo…».
A 680 px, «Libros en el Kindle» se parte en dos líneas porque el buscador y el orden tienen ancho fijo. Se arregla con columnas que se encojan, como en Preparar USB.
Al ordenar por autor, los libros sin autor salen primero. Mejor al final.
Borrar un libro deja vacía la carpeta del autor en documents.
Rendimiento
MTP:
Mirar el espacio se hace en el hilo de la ventana, que se congela unos segundos si el lector va lento.
Cada operación pide todas las propiedades de cada archivo, vuelve a recorrer el lector desde el principio y abre una sesión nueva.
Cada recarga de la biblioteca vuelve a leer y decodificar todas las miniaturas y portadas. Además, la búsqueda rehace todas las tarjetas con cada tecla.
Conversión:
Un AZW3 con muchas notas tarda minutos y no se puede cancelar.
Las imágenes se decodifican enteras solo para saber su tamaño.
El análisis de los libros Word, FB2, TXT y HTML hace la conversión completa y luego se repite al enviar.
Limpieza
Código sin uso: unas 30 propiedades, métodos, campos y usings, todos comprobados con grep.
Duplicados:
Un formateador de tamaños propio en lugar de ByteSize, y el idioma español creado en 3 sitios en lugar de MachineInfo.Spanish.
Helpers repetidos entre los lectores y escritores de formatos.
Los nombres de archivo se calculan en dos sitios.
Ebook tiene su propio aviso de conexión de USB, aparte del de la ventana. Lo juntaría en uno, como hice con Preparar USB.
Media docena de comentarios imprecisos. No hay ninguno con las carpetas antiguas.
Los puntos 22, 36 y 37 necesitan que decidas tú: en el 22 qué hacer con CBZ, y en el 36 y el 37 si quieres esos cambios de diseño.

¿Qué puntos corrijo, y qué eliges en los puntos 22, 36 y 37?