# Overhaul

App portable que se lleva en un USB para dejar a punto cualquier equipo con Windows 10/11:
preparar el USB, ficha del equipo, instalar apps, actualizar, copias de seguridad, mantenimiento y libros electrónicos.

Hecha en **C# con WPF sobre .NET 10** y el tema Fluent de Windows, que sigue el modo claro u oscuro del sistema.

## Estado

Solo está la interfaz: menú lateral, página de inicio, una página «Próximamente» por sección, panel de registro y barra de estado.
Todavía no hay lógica.

## Requisitos para desarrollar

- SDK de .NET 10 (`winget install Microsoft.DotNet.SDK.10`)
- Visual Studio 2026 o VS Code con C# Dev Kit (opcional)

## Compilar y ejecutar

```powershell
dotnet run --project src\Overhaul
```

## Estructura

```
Overhaul.slnx                Solución
nuget.config                 Origen de paquetes (nuget.org) solo para este proyecto
src\Overhaul\
  App.xaml                   Arranque y tema Fluent
  MainWindow.xaml            Ventana: menú lateral, cabecera, página, registro y barra de estado
  Section.cs                 Lista de secciones del menú (título, descripción, icono, funciones previstas)
  Themes\Styles.xaml         Estilos propios (tarjetas, menú, mosaicos)
  Views\HomeView.xaml        Página de inicio
  Views\ComingSoonView.xaml  Página de las secciones aún sin hacer
```

Los iconos son códigos de la fuente Segoe Fluent Icons (``, …).
