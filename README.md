<p align="center"><img src="assets/logo/overhaul.png" width="128" alt="Logo de Overhaul"></p>

# Overhaul

App portable que se lleva en un USB para dejar a punto cualquier equipo con Windows 10/11:
preparar el USB, ficha del equipo, instalar apps, actualizar, copias de seguridad, mantenimiento y libros electrónicos.

Hecha en **C# con WPF sobre .NET 10** y el tema Fluent de Windows, que sigue el modo claro u oscuro del sistema.

## Estado

- Interfaz: menú lateral, página de inicio, una página «Próximamente» por sección, panel de registro y barra de estado.
- Inicio detecta la información del equipo: nombre, fabricante y modelo, número de serie, Windows, permisos,
  procesador, memoria, gráfica, discos internos y placa base.

## Requisitos para desarrollar

- SDK de .NET 10 (`winget install Microsoft.DotNet.SDK.10`)
- Visual Studio 2026 o VS Code con C# Dev Kit (opcional)

## Compilar y ejecutar

```powershell
dotnet run --project src\Overhaul
```

## Llevarlo al USB

```powershell
.\Publicar.ps1            # genera publish\Overhaul.exe
.\Publicar.ps1 -Unidad E  # además lo copia a E:\Overhaul\Overhaul.exe
```

Genera un único `Overhaul.exe` (unos 60 MB) que lleva .NET dentro: funciona en cualquier Windows 10/11 sin instalar nada.

## Estructura

```
Overhaul.slnx                Solución
Publicar.ps1                 Genera el .exe portable y lo copia al USB
nuget.config                 Origen de paquetes (nuget.org) solo para este proyecto
assets\logo\
  overhaul.svg               Logo (original vectorial)
  overhaul.png               Logo en 512 px (para el README)
  GenerarIcono.ps1           Regenera Overhaul.ico y overhaul.png desde Themes\Logo.xaml
src\Overhaul\
  Assets\Overhaul.ico        Icono del exe y de la ventana (16–256 px)
  Themes\Logo.xaml           Logo vectorial que usa la app
  Services\MachineInfo.cs    Detección de la información del equipo
  Services\Wmi.cs            Consultas WMI que nunca fallan (devuelven vacío)
  App.xaml                   Arranque y tema Fluent
  MainWindow.xaml            Ventana: menú lateral, cabecera, página, registro y barra de estado
  Section.cs                 Lista de secciones del menú (título, descripción, icono, funciones previstas)
  Themes\Styles.xaml         Estilos propios (tarjetas, menú, mosaicos)
  Views\HomeView.xaml        Página de inicio
  Views\ComingSoonView.xaml  Página de las secciones aún sin hacer
```

Los iconos de la interfaz son caracteres de la fuente Segoe Fluent Icons (por ejemplo, E80F es «Inicio»).
