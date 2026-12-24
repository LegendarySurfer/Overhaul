# 📰 Novedades de Overhaul

← [Volver al README](../README.md)

Lo que cambia en cada versión, la más nueva arriba. Al publicar una versión, `Publicar.ps1` pone su sección como notas
en GitHub (las que enseña Overhaul en *Ajustes › Actualizaciones*), así que se escribe antes de publicar.

## 1.0.0

La primera versión completa: todas las secciones están hechas y revisadas una a una.

### Nuevo

- **Modo automático, en Inicio:** cada comprobación que no está bien se lanza desde su fila, y «Comprobar todo» hace
  todas las que faltan. Van varias a la vez cuando no se estorban, y desde Inicio no se instala nada sin preguntar.
- **Backup:** una imagen de este Windows para ponerla en otro PC sin sistema, desde el instalador de Windows del USB, y
  clonar un disco en otro, también en uno más pequeño si cabe lo usado.
- **IoT › Grabar placas:** Tasmota, ESPHome o MicroPython (o un `.bin` tuyo) en un ESP32 o un ESP8266, y MicroPython en
  una Raspberry Pi Pico.
- **IoT › Raspberry Pi:** graba el sistema en una microSD, como Raspberry Pi Imager, con el nombre, el usuario, el Wi-Fi
  y el SSH ya puestos. Las contraseñas no se guardan.
- **Red:** ping continuo, prueba de internet (¿falla el Wi-Fi o falla internet?), aviso cuando un aparato se conecta o
  se desconecta, más aparatos reconocidos por su nombre y su modelo, aviso de servicios abiertos sin contraseña, ficha
  de cada aparato con todos sus puertos, bloquear un aparato en el router, exportar la lista a CSV y capturar el tráfico
  para abrirlo en Wireshark.
- **Actualizar › Drivers:** los de la gráfica y el chipset de NVIDIA, AMD e Intel, descargados de su web y comprobados.
- **Ajustes › Actualizaciones:** pestaña propia para las versiones nuevas de Overhaul.

### Cambios

- Abrir una sección ya no hace nada por su cuenta: todo empieza al pulsar su botón. Solo Inicio, Apps e IoT se cargan
  solos.
- Diseño revisado: las mismas cabeceras, avisos y nombres de botones en todas las secciones, y todo cabe con la ventana
  estrecha.
- Textos revisados: cada ayuda dice lo que hace de verdad, los avisos dicen qué hacer y el Narrador lee el nombre de
  todos los botones.
- *Mantenimiento*: «Revisar discos» pasa a llamarse «Reparar discos», y «Programas al iniciar», «Al iniciar».
- La carpeta `datos` tiene menos archivos. La de una versión anterior se pasa sola al formato nuevo al abrir Overhaul.

### Arreglos

- Muchos fallos corregidos al revisar a fondo cada sección: Ebook, Red e IoT, Apps, Equipo, Actualizar, Mantenimiento y
  Ajustes.
- Dell Command | Update 5 ya no falla con el código 107 al buscar drivers.

### Si vienes de la 0.3

- Se instala desde *Ajustes*, como siempre, con un clic. Tus ajustes, equipos y descargas se quedan.
