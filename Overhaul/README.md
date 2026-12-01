# Overhaul

App portable para dejar a punto un Windows recién instalado desde un USB preparado con Ventoy:
instalar apps, actualizar, copias de seguridad, mantenimiento y libros electrónicos.

Está hecha en **Windows PowerShell 5.1** con interfaz **WPF** (XAML cargado en tiempo de ejecución), así que
funciona en un Windows 10/11 limpio sin instalar nada.

## Uso

- Abrir: doble clic en `Iniciar.bat`. La app pide permisos de administrador.
- Ver la consola para depurar: `Iniciar.bat -Depurar` (también registra los mensajes de depuración).
- Desplegar en el USB (por ejemplo, en `E:`):

  ```powershell
  powershell -NoProfile -ExecutionPolicy Bypass -File .\Desplegar.ps1 -Unidad E
  ```

  Replica `app\`, copia `Iniciar.bat` y añade a `config\` solo los archivos que falten (`-SobrescribirConfig` para pisarla).
  No toca `tools\`, `logs\`, `informes\` ni `backups\`. Solo despliega en discos USB (`-Forzar` para saltarse la comprobación).

## Estructura

```
Iniciar.bat          Lanzador
app\main.ps1         Punto de entrada: elevación, arranque y contexto compartido
app\core\            Log, configuración y utilidades del sistema
app\modulos\         Una funcionalidad por archivo (Prueba.psm1 es la tarea de ejemplo)
app\gui\             Ventana (XAML), estilos y sistema de tareas en segundo plano
config\config.json   Configuración
tools\ logs\ informes\ backups\   Se crean al arrancar; no van al repositorio
```

## Convenciones

- `.ps1` y `.psm1` en **UTF-8 con BOM** (`Desplegar.ps1` se niega a copiar si alguno no lo tiene).
- Funciones con verbos aprobados en inglés; textos de la interfaz en español de España.
- Los módulos no usan `Write-Host` ni `Read-Host`: reciben parámetros, devuelven objetos e informan con
  `Write-OverhaulLog` y `Write-OverhaulProgress`.
- Las tareas largas se lanzan con `Start-OverhaulTask` (runspace aparte). Los mensajes llegan a la ventana por una cola
  que un `DispatcherTimer` vacía cada 100 ms, y ese mismo temporizador escribe el log.
- Log de cada sesión: `logs\<número de serie de la BIOS o nombre del equipo>_<fecha>.log`.

## Hoja de ruta

| Versión | Contenido |
| --- | --- |
| v0.1 | Base: lanzador, elevación, ventana, registro, tareas en segundo plano, configuración y log |
| v0.2 | Preparar USB (Ventoy) |
| v0.3 | Ficha del equipo e instalación de apps |
| v0.4 | Actualizaciones |
| v0.5 | Copia de seguridad y restauración |
| v0.6 | Mantenimiento y reparación |
| v0.7 | Ebook |
| v1.0 | Modo automático post-formateo y pulido |
