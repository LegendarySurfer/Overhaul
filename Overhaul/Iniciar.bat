@echo off
rem Overhaul - lanzador. Abre la app con Windows PowerShell 5.1 sin consola visible.
rem La propia app pide permisos de administrador. Para ver la consola: Iniciar.bat -Depurar
setlocal
set "PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
set "MAIN=%~dp0app\main.ps1"
if not exist "%MAIN%" goto :noencontrado

set "ESTILO=Hidden"
if /i "%~1"=="-Depurar" set "ESTILO=Normal"
start "" "%PS%" -NoProfile -ExecutionPolicy Bypass -STA -WindowStyle %ESTILO% -File "%MAIN%" %*
exit /b 0

:noencontrado
echo No se encuentra "%MAIN%".
pause
exit /b 1
