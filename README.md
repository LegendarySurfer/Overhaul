<p align="center"><img src="assets/logo/overhaul.png" width="128" alt="Logo de Overhaul"></p>

# Overhaul

App portable que se lleva en un USB para dejar a punto cualquier equipo con Windows 10/11:
preparar el USB, ficha del equipo, instalar apps, actualizar, copias de seguridad, mantenimiento y libros electrónicos.

Hecha en **C# con WPF sobre .NET 10** y el tema Fluent de Windows, que sigue el modo claro u oscuro del sistema.

## Estado

- Interfaz: menú lateral, página de inicio, una página «Próximamente» por sección, panel de registro y barra de estado.
- Inicio detecta la información del equipo: nombre, fabricante y modelo, número de serie, Windows, permisos,
  procesador, memoria, gráfica, discos internos y placa base.
- Base para las herramientas:
  - Se abre siempre como administrador (si no lo es, se relanza pidiendo permiso) y solo una vez por equipo.
  - Registro de la sesión en el panel y en `logs\<número de serie de la BIOS o nombre del equipo>_<fecha>.log`,
    junto al exe.
  - Tareas largas en segundo plano, de una en una, con progreso, tiempo y cancelación en la barra inferior.
  - Ajustes › Diagnóstico: tarea de prueba para comprobar todo lo anterior.
- Preparar USB (en curso): lista los discos USB conectados (nunca los internos) con sus particiones, si tienen Ventoy y
  qué versión, y si Overhaul se ejecuta desde ellos; descarga la última versión de Ventoy desde GitHub, comprueba su
  SHA-256 y la guarda en `tools\ventoy\<versión>`.
- Apps: una selección de las apps más útiles de Ninite y todas las de ArtCraft, mezcladas por categorías (lo básico
  primero), con su logo (guardado en `tools\iconos`), su estado de desarrollo (alfa, en desarrollo…) y las ya instaladas
  bloqueadas para no reinstalarlas. Las de ArtCraft se instalan
  en silencio desde su MSI oficial de GitHub, comprobando el SHA-256; las de Ninite, con un único instalador de ninite.com
  que muestra su ventana. La selección se guarda en `config\apps.json`.
- Estado del equipo (Inicio y Equipo): chequeo de alrededor de un minuto que revisa discos (salud SMART, desgaste,
  datos escritos, temperatura y velocidad de lectura), memoria, procesador (30 s al 100 %), gráfica, estabilidad,
  dispositivos, red y batería. Cada chequeo se guarda en `informes\<ID del equipo>\estado\` y se compara con el anterior.

## Requisitos para desarrollar

- SDK de .NET 10 (`winget install Microsoft.DotNet.SDK.10`)
- Visual Studio 2026 o VS Code con C# Dev Kit (opcional)

## Compilar y ejecutar

```powershell
dotnet run --project src\Overhaul
```

Cada arranque pide permisos de administrador. Para trabajar solo en la interfaz sin el aviso de UAC, las
compilaciones Debug se pueden abrir sin elevar:

```powershell
$env:OVERHAUL_SIN_ADMIN = '1'; dotnet run --project src\Overhaul
```

## Llevarlo al USB

```powershell
.\Publicar.ps1            # genera publish\Overhaul.exe
.\Publicar.ps1 -Unidad E  # además lo copia a E:\Overhaul\Overhaul.exe
```

Genera un único `Overhaul.exe` (unos 60 MB) que lleva .NET dentro: funciona en cualquier Windows 10/11 sin instalar nada.

Los iconos de la interfaz son caracteres de la fuente Segoe Fluent Icons (por ejemplo, E80F es «Inicio»).
