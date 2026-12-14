# Overhaul — guía para Claude

Caja de herramientas portable (un solo `Overhaul.exe` en un USB) para dejar a punto cualquier
ordenador con Windows. Qué hace, cómo se usa y la hoja de ruta están en el [README](README.md).

## Cómo trabajar en este repo

- **Habla en español** con el usuario, siempre.
- **Commits y pull requests solo a nombre del usuario.** No añadas nunca líneas `Co-Authored-By`
  ni ninguna otra atribución a Claude. Los mensajes de commit, en español.
- **Haz commit y push (a `main`) solo cuando el usuario lo pida**, no por tu cuenta.
- **Las versiones las decide el usuario.** No subas `<Version>` en `src/Overhaul/Overhaul.csproj`
  ni propongas publicar una versión nueva por tu cuenta.

## Técnico

- **C# + WPF sobre .NET 10**, compilado como un único `.exe` portable (win-x64).
- Cómo compilar, probar y publicar: sección **«Para desarrolladores»** del [README](README.md).
- **Clave de firma de las actualizaciones:** vive **fuera del repo** (`%USERPROFILE%\.overhaul`).
  **Nunca generes una clave nueva** (`Publicar.ps1 -GenerarClave`): los Overhaul ya instalados
  rechazarían la versión. Para publicar desde otro equipo, copia esa misma clave por USB.
- **calibre es GPL:** úsalo solo como referencia; no copies su código al conversor propio de Ebook.

## Datos personales

El repositorio es público: no metas en él contraseñas, claves, ni datos del usuario o de su red.
