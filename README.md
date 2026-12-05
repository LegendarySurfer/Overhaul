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
| 🔄 | **Actualizar** | Busca e instala las actualizaciones de **Windows Update**, también drivers y el antivirus, y te avisa cuando hay que reiniciar. Pone al día **todas tus aplicaciones** de una vez, sin ventanas, y las de la **Microsoft Store**, viendo el progreso de cada una. En **Drivers** ves el de cada pieza del equipo, las que no tienen driver y los nuevos que hay. |
| 📡 | **Red e IoT** | Encuentra en unos segundos **todos los aparatos de tu red** con su nombre, su fabricante y sus servicios (web, MQTT, escritorio remoto, cámaras…), con un botón para abrir su web. Te avisa de los **aparatos nuevos**, **enciende tus PC a distancia** y tiene un **monitor serie** para tus placas ESP32 y Arduino. |
| 💾 | **Preparar USB** *(a medias)* | Muestra los USB conectados y si tienen Ventoy y qué versión. Con un botón prepara un USB: instala o actualiza Ventoy, crea las carpetas para las ISOs y copia Overhaul. También el USB desde el que se ejecuta: Overhaul se abre un momento desde el equipo y vuelve al USB con todos sus datos. Al instalar Ventoy de cero puede guardar antes lo que había en el USB y devolverlo después. Si un USB tiene un Ventoy antiguo, lo actualiza con un clic sin borrar nada. Descarga las ISO de Windows y Linux en cualquier USB sin formatearlo. Expulsa los USB con seguridad y, el suyo, cerrándose antes y avisando de cuándo se puede retirar. |
| 🖥️ | **Inicio** | Ficha rápida de tu ordenador: modelo, número de serie, Windows, procesador, memoria, gráfica y discos. |
| 🟢 | **Indicador de red** | Un LED en la barra inferior te dice si hay internet (🟢), si hay red pero no internet (🟡, también cuando una Wi-Fi pide iniciar sesión) o si no hay red (🔴), y si vas por cable o por Wi-Fi. Sin internet, lo que descarga algo se desactiva y la sección te explica por qué. |
| ⚙️ | **Ajustes** | **Siempre visible**: Overhaul queda por encima de las demás ventanas para seguir una tarea mientras haces otra cosa (también con la chincheta 📌 de la barra inferior), y los programas que abre salen delante igualmente. Opcionalmente, **transparente mientras usas otra ventana** *(experimental)*. **Tema claro, oscuro o el de Windows**. Se guardan en el USB. |

## 🚀 Cómo se usa

1. **Copia `Overhaul.exe` en tu USB**, dentro de una carpeta llamada `Overhaul`.
   *(De momento hay que generarlo; mira [Para desarrolladores](#-para-desarrolladores). Más adelante podrás descargarlo directamente desde GitHub.)*
2. **Enchufa el USB** en el ordenador que quieras poner a punto y abre `Overhaul.exe`.
3. **Acepta el aviso de Windows** que pide permisos de administrador (hacen falta para instalar programas y revisar el equipo).
4. **Elige una herramienta** en el menú de la izquierda. Abajo verás el progreso y, si quieres, el registro con todo lo que hace.

> 💡 Todo lo que Overhaul guarda (registros, revisiones del equipo, tu selección de apps, descargas) se queda
> **en el propio USB**, junto a `Overhaul.exe`. Nada se queda en el ordenador.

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
| 🧹 | Mantenimiento | Limpiar, reparar y acelerar Windows | 0.6 | ⏳ |
| 📚 | Libros electrónicos | Convertir libros y pasarlos a tu lector o a tu Kindle | 0.7 | ⏳ |
| ⚙️ | Ajustes | Preferencias de Overhaul: siempre visible, transparencia y tema | 1.0 | ✅ |
| 🪄 | Modo automático | Un solo botón que deja el equipo listo después de formatear | 1.0 | ⏳ |

### 💾 Preparar USB · versión 0.2

- [x] Ver los USB conectados, su capacidad y su espacio libre (los discos internos nunca aparecen)
- [x] Saber si un USB ya tiene Ventoy y qué versión
- [x] Descargar la última versión oficial de Ventoy y comprobar que es la original
- [x] Instalar o actualizar Ventoy en otro USB (con aviso claro antes de borrar nada: hay que escribir BORRAR)
- [x] Actualizar Ventoy con un solo botón sin borrar nada: las ISOs y el resto de archivos se quedan como están (también en el USB desde el que se ejecuta Overhaul, si es MBR)
- [x] Preparar el mismo USB desde el que se ejecuta Overhaul, sin perder Overhaul ni sus datos: se abre desde una copia temporal en el equipo, prepara el USB, vuelve a él y borra la copia
- [x] Instalar Ventoy de cero sin perder lo que tenía el USB: se guarda en el equipo (si cabe), vuelve comprobado y, si algo no vuelve, se queda guardado y se avisa. En cualquier USB, también en el de Overhaul
- [ ] Instalar Ventoy sin borrar nada en los USB que lo permiten (NTFS, o con espacio libre al final), sin tener que guardar y devolver los archivos
- [x] Crear las carpetas `ISOs\Windows` e `ISOs\Linux` para ordenar los instaladores
- [x] Copiar Overhaul a un USB nuevo (de momento, la carpeta entera: programa, ajustes, herramientas, registros e informes)
- [x] Poner nombre al USB
- [x] Descargar la última ISO de Windows 10/11 (en el idioma que elijas, de Microsoft) y de Ubuntu, Linux Mint, Fedora o Debian, comprobada con su huella SHA-256 oficial
- [x] Descargar ISOs sin formatear el USB, también en el USB desde el que se ejecuta Overhaul
- [x] Si una descarga se corta, se reintenta sola; si se cancela, la próxima vez continúa donde se quedó
- [x] Que el USB con Ventoy se vea como una sola unidad: Overhaul oculta la partición de arranque `VTOYEFI` en cada equipo donde se abre (con Ventoy en GPT no sale en ninguno)
- [x] Expulsar un USB con seguridad desde su tarjeta, como «Quitar hardware de forma segura» de Windows: si algo lo está usando, el registro dice qué
- [x] Cerrar Overhaul y expulsar el USB desde el que se ejecuta, con un botón en la barra inferior (y en su tarjeta): en cuanto Overhaul se cierra, se expulsa y aparece un aviso para retirarlo

### 🖥️ Ficha del equipo · versión 0.3

- [x] Resumen del hardware en la pantalla de Inicio
- [x] Salud de los discos, la batería y los dispositivos sin driver (dentro de *Estado del equipo*)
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
- [ ] Drivers de los equipos de marca (Dell, HP y Lenovo) con la herramienta oficial del fabricante, también la BIOS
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

- [ ] Quitar las apps que trae Windows de serie y no usas (Candy Crush, Xbox, Clipchamp…), sin que vuelvan a aparecer
- [ ] Liberar espacio: archivos temporales y la carpeta `Windows.old`
- [ ] Reparar archivos dañados de Windows (SFC y DISM)
- [ ] Revisar el disco en busca de errores
- [ ] Analizar el equipo con Microsoft Defender
- [ ] Elegir qué programas se abren al encender el ordenador
- [ ] Arreglar problemas de conexión reiniciando la red
- [ ] Programar la prueba completa de memoria *(ya disponible en Equipo)*

### 📚 Libros electrónicos · versión 0.7

- [ ] Convertir libros entre formatos (EPUB, MOBI, PDF…) con Calibre, sin instalarlo
- [ ] Copiar libros al lector conectado por USB
- [ ] Enviar libros a tu Kindle por correo

### ⚙️ Ajustes · versión 1.0

- [x] Siempre visible: Overhaul queda por encima de las demás ventanas (también con la chincheta de la barra inferior). Los programas que abre (instaladores, el Administrador de dispositivos, el navegador…) salen delante igualmente, y Overhaul vuelve a quedar encima al volver a él
- [x] Experimental: con «Siempre visible», transparente (al 70 %) mientras usas otra ventana; se ve entero al volver a él o al pasar el ratón por encima
- [x] Tema claro, oscuro o el de Windows, que cambia al momento
- [x] Se guardan en el USB, en `config\ajustes.json`

### 🪄 Modo automático y versión 1.0

- [ ] Un asistente que, tras formatear, actualiza Windows, instala tus apps y restaura tu copia de seguridad, en orden y sin vigilarlo
- [ ] Versiones listas para descargar desde GitHub, sin tener que generarlas
- [ ] Repaso final de diseño, textos y ayuda

## ❓ Preguntas frecuentes

<details>
<summary><b>¿Tengo que instalar algo en el ordenador?</b></summary>

No. Overhaul funciona directamente desde el USB y no deja nada instalado en el equipo. Las herramientas que
necesita (como Ventoy) las descarga la primera vez a la carpeta `tools` del propio USB.
</details>

<details>
<summary><b>¿Por qué pide permisos de administrador?</b></summary>

Porque instalar programas, revisar la salud de los discos o preparar un USB son cosas que Windows solo permite a un
administrador. Si dices que no, Overhaul se cierra sin tocar nada.
</details>

<details>
<summary><b>¿Puede borrar mis datos?</b></summary>

Solo una herramienta borra algo: <i>Preparar USB</i>, al instalar Ventoy en un USB. Te pedirá confirmación de forma
muy clara antes de hacerlo y <b>nunca</b> trabaja con los discos internos del ordenador, solo con USB. Si caben en el
ordenador, puede guardar antes lo que tiene el USB y devolverlo después: si algo no pudiera volver, se queda guardado en
<code>C:\Overhaul-respaldo-USB</code>.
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
<summary><b>¿Dónde están los registros y las revisiones?</b></summary>

En el USB, junto a `Overhaul.exe`: los registros en `logs`, las revisiones y las fichas del equipo en `informes`, tus ajustes, tu selección de
apps y los nombres que pones a los aparatos de tu red en `config`, y las descargas en `tools`. El botón <i>Abrir carpeta de logs</i>
te lleva directamente.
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

# Generar el exe portable (un único archivo de unos 60 MB que lleva .NET dentro)
.\Publicar.ps1            # deja publish\Overhaul.exe
.\Publicar.ps1 -Unidad E  # además lo copia a E:\Overhaul\Overhaul.exe
```

**Estructura del código** (`src\Overhaul`):

| Carpeta | Contenido |
|---|---|
| `Views` | Pantallas de cada sección |
| `Services` | Registro, tareas en segundo plano, rutas, permisos, descargas y acceso a disco |
| `Services\Health` | Las comprobaciones de *Estado del equipo* |
| `Services\Sheet` | La ficha del equipo, la licencia de Windows y el informe en HTML |
| `Services\Apps` | Catálogo, logos e instalación de apps |
| `Services\Usb` | Discos USB, Ventoy, descarga de ISOs y expulsión segura |
| `Services\Drivers` | Los drivers del equipo por pieza y los nuevos que hay para ellos |
| `Services\Network` | Escáner de red: ping y ARP, nombres (NetBIOS, DNS y mDNS), fabricantes, servicios, aparatos recordados y Wake-on-LAN |
| `Services\Serial` | Placas USB y monitor serie |
| `Themes` | Estilos y logo |

Los iconos de la interfaz son caracteres de la fuente Segoe Fluent Icons (por ejemplo, E80F es «Inicio»).
</details>

Sí, dos de ellas encajan muy bien dentro de Overhaul sin instalar nada. La tercera solo en parte.

App	¿Se puede hacer dentro de Overhaul?	Cómo
Advanced IP Scanner	✅ Sí, entera	Es la más fácil y la más útil (detalle abajo).
Arduino IDE	🟡 Solo una parte	El IDE completo no: lleva editor, compiladores para cada placa y librerías. Pero sí lo que más se usa con un ESP32 fuera del IDE (detalle abajo).
Wireshark	🟡 Capturar sí, analizar no	Windows 10 y 11 traen de serie una herramienta de captura, pktmon. Overhaul puede usarla para grabar el tráfico en un archivo .pcapng en el USB, sin Npcap ni nada instalado, y enseñar un resumen: con qué servidores habla cada aparato, por qué puertos y cuántos datos envía. Lo que no tiene sentido es copiar el análisis paquete a paquete de Wireshark, que es enorme. Ese archivo se abre luego en Wireshark en otro equipo si hace falta.
El escáner de red haría esto:

Detecta tu red, «pregunta» a todas sus direcciones a la vez en unos segundos y lista cada aparato con su IP, nombre, MAC y fabricante: los ESP32 salen como Espressif, y también se reconocen Raspberry Pi, Shelly, TP-Link…
La lista de fabricantes sale de la oficial del IEEE y se descarga una vez a tools\, como hacemos con Ventoy.
Si el aparato tiene página web (puerto 80 o 443), un botón la abre en el navegador.
No necesita permisos especiales.
Límite: un ESP32 en reposo profundo (deep sleep) no aparece mientras duerme, y los móviles salen con «MAC privada».
La parte de Arduino:

Placas conectadas: detecta lo que enchufas por USB (ESP32, Arduino, chips CH340 o CP2102), en qué puerto COM está y si le falta el driver.
Monitor serie: ves lo que imprime la placa y puedes enviarle texto. Es sencillo de hacer.
Grabar un firmware ya hecho (WLED, Tasmota, ESPHome…): con esptool, la herramienta oficial de Espressif, en versión portable en tools\. Es opcional, para más adelante.
Lo que te propongo:

Un apartado nuevo en el menú, «Red e IoT», empezando por el escáner de red. Es lo que más aporta y lo que mejor sustituye a una app.
Después, placas conectadas y monitor serie.
La captura con pktmon la dejaría para el final, porque tiene un límite: en una red normal tu PC solo ve su propio tráfico. Para ver el de un ESP32, el ESP32 tiene que conectarse a la zona Wi-Fi que crea el propio PC. Esto le pasaría igual a Wireshark.
Las tres apps seguirían en Apps, para quien quiera la herramienta completa.

¿Empezamos con el apartado «Red e IoT» y el escáner de red?

En ajuste: 
- Mantener ventana siempre visible (Always on Top): Muy útil para que el lanzador no se pierda detrás de otras ventanas mientras diagnosticas un PC.
  - ✅ Hecho: «Siempre visible» en Ajustes y en la chincheta de la barra inferior. Los programas que abre Overhaul salen delante igualmente.
- Detección automática de arquitectura (32/64 bits): Si guardas ambas versiones de una herramienta (ej. app32.exe y app64.exe), que el lanzador abra automáticamente la que corresponda al Windows donde estés.
  - ❌ Descartado: Overhaul solo se abre en Windows de 64 bits, así que nunca habría que elegir la versión de 32.
- Detección de versión de Windows (Win 7 / 10 / 11 / Server): Permite ocultar automáticamente herramientas que no son compatibles con el sistema operativo anfitrión o lanzar una versión antigua de la utilidad si estás reparando un equipo viejo.
  - ❌ Descartado: Overhaul necesita Windows 10 (1809 o posterior) u 11 (lo exige .NET 10), así que no llega a abrirse en Windows 7 ni en versiones viejas.
- Experimental: Acoplamiento magnético a los bordes (Edge Docking): Permite pegar la ventana del lanzador al borde derecho o izquierdo de la pantalla (como una barra lateral) y que se oculte automáticamente hasta que pases el ratón por encima.
  - ❌ Descartado por ahora: la ventana es ancha y tiene menú lateral, no cabe como barra estrecha. «Siempre visible» con transparencia cubre la idea de tenerla a mano.
- Experimental: Transparencia al perder el foco (Ghost Mode): Cuando Always on Top está activo, si haces clic fuera del lanzador para trabajar en otra ventana, tu app se vuelve semitransparente (por ejemplo, al 40 % de opacidad) para que puedas ver lo que hay debajo sin cerrarla.
  - ✅ Hecho (experimental): al 70 % de opacidad, para que el progreso se siga leyendo. Se ve entera al volver a ella o al pasar el ratón por encima.
- Cerrar procesos hijos al salir (Kill Switch): Un botón o ajuste de seguridad que, al cerrar el lanzador o expulsar el USB, cierra automáticamente todas las herramientas que abriste desde él para que Windows no te dé el clásico error de "No se puede expulsar el dispositivo porque está en uso".
  - ❌ Descartado: cerrar de golpe un instalador o Ventoy a medias puede dejar un programa o el USB estropeados. En su lugar, si algo sigue usando el USB al expulsarlo, Windows dice qué es para cerrarlo a mano.
- Expulsión segura integrada (Safe Eject): Un ajuste para añadir un botón directo de "Expulsar USB" en la interfaz que cierra tus herramientas y desmonta el pendrive de forma segura con un solo clic.
  - ✅ Hecho: «Expulsar» en cada USB de Preparar USB y «Cerrar y expulsar» en la barra inferior para el USB de Overhaul (se cierra, lo expulsa y avisa cuando se puede retirar).
- Aplicacion futura para Linux u otros entornos de red.
  - ⏳ Sería otro proyecto: WPF solo funciona en Windows.


Poder hacer un dualboot automatico.