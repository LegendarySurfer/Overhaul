<p align="center">
  <img src="assets/logo/overhaul.png" width="112" alt="Logo de Overhaul">
</p>

<h1 align="center">Overhaul</h1>

<p align="center">
  <b>Tu caja de herramientas en un USB para dejar a punto cualquier ordenador con Windows.</b><br>
  Formateas, enchufas el USB, abres Overhaul y en unos clics tienes el equipo listo.
</p>

<p align="center">
  <a href="https://github.com/LegendarySurfer/Overhaul/releases/latest"><img src="https://img.shields.io/github/v/release/LegendarySurfer/Overhaul?label=versi%C3%B3n&color=0078D4" alt="Última versión"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%C2%B7%2011-0078D4?logo=windows" alt="Windows 10 y 11">
  <img src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet" alt=".NET 10">
  <img src="https://img.shields.io/badge/portable-no%20se%20instala-2ea44f" alt="Portable">
</p>

<p align="center">
  <a href="#-qué-hace">Qué hace</a> ·
  <a href="#-cómo-empezar">Cómo empezar</a> ·
  <a href="#-seguridad-y-privacidad">Seguridad</a> ·
  <a href="#-preguntas-frecuentes">Preguntas</a> ·
  <a href="docs/HOJA-DE-RUTA.md">Hoja de ruta</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/capturas/inicio-oscuro.png">
    <img src="docs/capturas/inicio.png" width="860" alt="Pantalla de Inicio de Overhaul: ficha del equipo y comprobaciones">
  </picture>
</p>

## ✨ Qué hace

Todo lo que toca hacer después de formatear, en un solo programa portable y en español.

| | Herramienta | Para qué sirve |
|:-:|---|---|
| 🖥️ | **Inicio** | Ficha rápida del equipo y todas las comprobaciones con cómo salieron la última vez (✅ ⚠️ ❌). Lo que no está bien se comprueba desde ahí mismo, varias pruebas a la vez si no se estorban. |
| 🩺 | **Equipo** | Revisa discos, memoria, procesador, gráfica, batería y red con un semáforo, y guarda el historial entre formateos. Ficha completa del hardware, licencia de Windows e informe en HTML sin datos personales. |
| 📦 | **Apps** | Marca las aplicaciones que quieres (Ninite, ArtCraft, winget…) y se instalan solas. Recuerda tu selección y propone las herramientas de drivers de tu hardware. |
| 🔄 | **Actualizar** | Windows Update, todas tus aplicaciones con winget, la Microsoft Store y los drivers de cada pieza, también con la herramienta oficial de HP, Dell y Lenovo. |
| 🗄️ | **Backup** | Hace una imagen de este Windows para ponerla en otro PC sin sistema, o clona un disco en otro para pasar a uno nuevo sin reinstalar. |
| 🧹 | **Mantenimiento** | Quita las apps de serie sin que vuelvan, libera espacio, elige qué se abre al iniciar y repara Windows (DISM y SFC) y los discos. |
| 📡 | **Red e IoT** | Encuentra los aparatos de tu red con su nombre, fabricante, modelo y servicios, y avisa de los que se conectan y de los servicios sin contraseña. Ping continuo, prueba de internet, captura del tráfico para Wireshark, Wake-on-LAN y monitor serie para ESP32 y Arduino. Graba Tasmota, ESPHome o MicroPython en un ESP32, MicroPython en una Pico y el sistema de una Raspberry Pi en su tarjeta. |
| 📚 | **Ebook** | Los libros de tu Kindle, Kobo, PocketBook o Tolino con su portada. Convierte EPUB, Word, PDF y más sin Calibre, y actualiza el Kindle. |
| 💾 | **Preparar USB** | En *Ajustes*: instala o actualiza [Ventoy](https://www.ventoy.net/) sin perder nada y descarga las ISO oficiales de Windows y Linux. |
| ⚙️ | **Ajustes** | Tema claro u oscuro, ventana siempre visible y actualizaciones de Overhaul con un clic. |

<table>
  <tr>
    <td width="33%">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/capturas/apps-oscuro.png">
        <img src="docs/capturas/apps.png" alt="Apps: catálogo de aplicaciones por categorías">
      </picture>
    </td>
    <td width="33%">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/capturas/actualizar-oscuro.png">
        <img src="docs/capturas/actualizar.png" alt="Actualizar: Windows Update y aplicaciones">
      </picture>
    </td>
    <td width="33%">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/capturas/mantenimiento-oscuro.png">
        <img src="docs/capturas/mantenimiento.png" alt="Mantenimiento: liberar espacio">
      </picture>
    </td>
  </tr>
  <tr>
    <td align="center"><b>Apps</b></td>
    <td align="center"><b>Actualizar</b></td>
    <td align="center"><b>Mantenimiento</b></td>
  </tr>
</table>

## 🚀 Cómo empezar

1. Descarga **`Overhaul.exe`** de la [última versión](https://github.com/LegendarySurfer/Overhaul/releases/latest) y cópialo
   en tu USB, dentro de una carpeta `Overhaul`.
2. Enchufa el USB en el ordenador que quieras poner a punto y abre `Overhaul.exe`.
3. Acepta el aviso de permisos de administrador y elige una herramienta en el menú de la izquierda.

**Requisitos:** Windows 10 u 11 de 64 bits. No hace falta instalar nada más: Overhaul lleva .NET dentro.

## 🔒 Seguridad y privacidad

- **No deja nada en el equipo.** Lo que guarda (ajustes, revisiones, registros y descargas) va en una carpeta oculta
  `datos` del propio USB, en pocos archivos, que no se estropean si se quita el USB o se va la luz mientras guarda.
- **Solo descarga de fuentes oficiales** y comprueba cada descarga con su huella SHA-256 o su firma digital antes de usarla.
- **Se actualiza de forma segura:** cada versión nueva va firmada y, si la firma no cuadra, no se instala.
- **Nunca toca tus discos internos** al preparar un USB, y pide confirmación antes de borrar nada.
- **Informes sin datos personales:** el informe del equipo no lleva claves, números de serie, MAC, IP ni el nombre del equipo.

## ❓ Preguntas frecuentes

<details>
<summary><b>¿Por qué pide permisos de administrador?</b></summary>

Instalar programas, actualizar Windows, revisar los discos o preparar un USB son cosas que Windows solo permite a un
administrador. Si dices que no, Overhaul se cierra sin tocar nada.
</details>

<details>
<summary><b>¿Puede borrar mis archivos?</b></summary>

Solo si lo confirmas tú. Lo que borra un disco entero te pide antes que escribas BORRAR: *Preparar USB* borra el USB al
instalar Ventoy (y puede guardar lo que tenía para devolverlo después), *Backup* borra el disco de destino al clonar o al
poner la imagen en otro PC, y grabar una Raspberry Pi borra su tarjeta. *Liberar espacio* usa los limpiadores del propio
Windows y te enseña la lista antes; la papelera solo se vacía si la marcas tú.
</details>

<details>
<summary><b>¿Necesito internet?</b></summary>

Para descargar aplicaciones, actualizaciones, Ventoy o ISO, sí. El chequeo del equipo y la ficha funcionan sin conexión.
Un indicador en la barra inferior te dice si hay red y si hay internet.
</details>

<details>
<summary><b>¿De dónde salen las aplicaciones?</b></summary>

De sus fuentes oficiales: [Ninite](https://ninite.com/), [ArtCraft](https://getartcraft.com/), winget y la Microsoft Store
(las dos de Microsoft), GitHub y las webs de NVIDIA y AMD. Cada instalador se comprueba con su huella o su firma antes de
abrirlo. La versión gratuita de Ninite es para uso personal.
</details>

<details>
<summary><b>¿Cómo se actualiza Overhaul?</b></summary>

Al abrirlo mira si hay una versión nueva en GitHub y te avisa en la barra inferior. La instalas con un clic desde
*Ajustes*, después de comprobar su firma, y tus datos se quedan como estaban. Si no quieres que lo mire, se desactiva en
*Ajustes*.
</details>

## 🗺️ Hoja de ruta

Con la **1.0** está todo hecho y revisado a fondo: Inicio (con el modo automático, que comprueba desde ahí todo lo que no
está bien, varias pruebas a la vez), Equipo, Apps, Actualizar, Backup, Mantenimiento, Red e IoT, Ebook, Preparar USB y
Ajustes. Lo que cambia en cada versión está en las [novedades](docs/NOVEDADES.md).

El detalle de cada parte, lo que falta probar a fondo y las ideas para después están en la
[hoja de ruta](docs/HOJA-DE-RUTA.md).

## 👩‍💻 Desarrollo

Overhaul está hecho en **C# con WPF sobre .NET 10** y el tema Fluent de Windows.

```powershell
dotnet run --project src\Overhaul   # compilar y ejecutar
.\Publicar.ps1                      # generar el Overhaul.exe portable
```

Opciones de prueba, publicación de versiones y estructura del código: [docs/DESARROLLO.md](docs/DESARROLLO.md).
