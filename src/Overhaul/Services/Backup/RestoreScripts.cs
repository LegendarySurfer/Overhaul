using System.IO;
using System.Text;

namespace Overhaul.Services.Backup;

/// <summary>
/// Los archivos que acompañan a una imagen del sistema para ponerla en otro PC: RESTAURAR.cmd (en la carpeta de la imagen
/// y, para no tener que escribir la ruta, otro en la raíz del disco que la busca) y LEEME.txt.
/// <para>
/// RESTAURAR.cmd se ejecuta en el instalador de Windows (Mayús+F10), que no trae PowerShell: es un .cmd con diskpart,
/// DISM, reg y bcdboot. Se guarda en la página de códigos de la consola (850, que para las minúsculas con tilde y la ñ es
/// igual que la 437 del instalador en inglés). Con «/simular» dice lo que haría sin tocar nada.
/// </para>
/// </summary>
internal static class RestoreScripts
{
    /// <summary>La marca de los .cmd que escribe Overhaul: el de la raíz solo se sustituye si la lleva.</summary>
    public const string Marker = "rem Overhaul:";

    /// <summary>Escribe RESTAURAR.cmd y LEEME.txt en la carpeta de la imagen. Sin ellos la imagen no se sabe poner: si falla, falla todo.</summary>
    public static void WriteRestore(string imageFolder, string imageName, int neededGb)
    {
        WriteConsoleFile(Path.Combine(imageFolder, "RESTAURAR.cmd"), Restore(imageName, neededGb));
        File.WriteAllText(Path.Combine(imageFolder, "LEEME.txt"), Readme(imageName, neededGb).Replace("\n", "\r\n"), new UTF8Encoding(true));
    }

    /// <summary>
    /// Escribe el lanzador en la raíz del disco («E:\RESTAURAR.cmd»), que ahorra escribir la ruta de la imagen. Es una ayuda:
    /// si no se puede, la imagen vale igual y se devuelve el aviso (o null si ha ido bien).
    /// </summary>
    public static string? TryWriteLauncher(string root)
    {
        var launcher = Path.Combine(root, "RESTAURAR.cmd");
        try
        {
            if (File.Exists(launcher) && !File.ReadAllText(launcher, Encoding.Latin1).Contains(Marker))
            {
                Log.Warning($"Ya hay un RESTAURAR.cmd en {root} que no es de Overhaul: no se toca.");
                return $"En {root} ya hay un RESTAURAR.cmd que no es de Overhaul y no se ha tocado: para ponerla, usa el RESTAURAR de la carpeta de la imagen.";
            }
            WriteConsoleFile(launcher, Launcher());
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"No se ha podido escribir {launcher}: {ex.Message}");
            return $"No se ha podido escribir {launcher}: para ponerla, usa el RESTAURAR de la carpeta de la imagen.";
        }
    }

    /// <summary>En la página de códigos 850 y con saltos de línea de Windows, como los lee cmd.exe.</summary>
    private static void WriteConsoleFile(string path, string text)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var encoding = Encoding.GetEncoding(850, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
        File.WriteAllText(path, text.Replace("\r\n", "\n").Replace("\n", "\r\n"), encoding);
    }

    /// <summary>El RESTAURAR.cmd de la raíz: busca las imágenes del disco y abre el de la elegida.</summary>
    internal static string Launcher() =>
        """
        @echo off
        rem Overhaul: busca las imágenes del sistema de este disco y abre su RESTAURAR.cmd
        setlocal EnableExtensions EnableDelayedExpansion
        set "N=0"
        echo.
        echo    Imágenes del sistema en %~d0
        echo.
        for /d %%p in ("%~d0\Im*genes del sistema") do (
          for /d %%d in ("%%p\*") do (
            if exist "%%d\RESTAURAR.cmd" (
              set /a N+=1
              set "IMAGEN!N!=%%d"
              echo      !N!. %%~nxd
            )
          )
        )
        if "!N!"=="0" (
          echo    No hay ninguna imagen del sistema en este disco.
          pause
          exit /b 1
        )
        set "ELEGIDA=1"
        if not "!N!"=="1" (
          echo.
          set /p "ELEGIDA=   Escribe el número de la imagen: "
        )
        set "CARPETA="
        set "RESTO="
        for /f "delims=0123456789" %%a in ("!ELEGIDA!") do set "RESTO=%%a"
        if not defined RESTO if defined ELEGIDA for %%e in (!ELEGIDA!) do set "CARPETA=!IMAGEN%%e!"
        if not defined CARPETA (
          echo    Ese número no está en la lista.
          pause
          exit /b 1
        )
        call "!CARPETA!\RESTAURAR.cmd" %*
        """;

    /// <summary>El RESTAURAR.cmd de la carpeta de la imagen: prepara el disco, aplica la imagen y crea el arranque.</summary>
    internal static string Restore(string imageName, int neededGb) =>
        """
        @echo off
        rem Overhaul: pone esta imagen del sistema en un disco de este PC. Se abre desde el instalador de Windows (Mayús+F10).
        setlocal EnableExtensions EnableDelayedExpansion
        title Overhaul - Restaurar la imagen del sistema
        set "IMG=%~dp0"
        set "SIMULAR="
        if /i "%~1"=="/simular" set "SIMULAR=1"
        set "NOMBRE=@NOMBRE@"
        set "NECESITA_GB=@NECESITA_GB@"
        set "TRABAJO=%TEMP%\overhaul-restaurar"
        if not exist "!TRABAJO!" mkdir "!TRABAJO!"

        echo.
        echo    ============================================================
        echo      Overhaul - Restaurar la imagen del sistema
        echo    ============================================================
        echo.
        echo    Imagen: !NOMBRE!
        echo    Necesita un disco de al menos !NECESITA_GB! GB.
        if defined SIMULAR echo    Simulación: solo dice lo que haría, sin tocar nada.
        echo.

        reg query "HKLM\SYSTEM\CurrentControlSet\Control\MiniNT" >nul 2>&1
        if errorlevel 1 (
          if not defined SIMULAR (
            echo    Esto se abre desde el instalador de Windows: arranca el PC desde el USB, elige la
            echo    ISO de Windows y, en la primera pantalla, pulsa Mayús+F10 y escribe la ruta de este archivo.
            echo    Para ver lo que haría sin tocar nada: RESTAURAR /simular
            echo.
            pause
            goto :salir
          )
          rem Fuera del instalador, diskpart necesita una consola de administrador: si no, Windows pediría permiso.
          fltmc >nul 2>&1
          if errorlevel 1 (
            echo    Para simular, abre la consola como administrador: diskpart lo necesita para ver los discos.
            echo.
            pause
            goto :salir
          )
        )

        rem ---- La imagen: entera (imagen.wim) o en trozos para FAT32 (imagen.swm, imagen2.swm...) ----
        if exist "!IMG!imagen.wim" (
          set ORIGEN=/ImageFile:"!IMG!imagen.wim"
        ) else if exist "!IMG!imagen.swm" (
          set ORIGEN=/ImageFile:"!IMG!imagen.swm" /SWMFile:"!IMG!imagen*.swm"
        ) else (
          echo    No está la imagen ^(imagen.wim o imagen.swm^) en esta carpeta.
          goto :fallo
        )

        rem ---- UEFI o BIOS: el disco se prepara como arranca este PC ----
        set "MODO="
        wpeutil UpdateBootInfo >nul 2>&1
        for /f "tokens=3" %%a in ('reg query HKLM\System\CurrentControlSet\Control /v PEFirmwareType 2^>nul') do (
          if "%%a"=="0x2" set "MODO=UEFI"
          if "%%a"=="0x1" set "MODO=BIOS"
        )
        if not defined MODO (
          set "MODO=UEFI"
          echo    No se ha podido saber si este PC arranca con UEFI o con BIOS: se supone UEFI.
        )
        echo    Este PC arranca con !MODO!.

        rem ---- Los discos que no se ofrecen: el de la imagen y el USB de Ventoy ----
        rem (En las líneas con patrones de findstr va %TRABAJO% y no !TRABAJO!: con «!», cmd se come los ^ de los patrones.)
        set "LETRA_USB=%~d0"
        set "LETRA_USB=!LETRA_USB:~0,1!"
        call :disco_de !LETRA_USB! DISCO_USB
        if not defined DISCO_USB (
          echo    No se ha podido saber en qué disco está la imagen: para no borrarlo por error, no se sigue.
          goto :fallo
        )
        set "VOL_VENTOY="
        set "DISCO_VENTOY="
        > "!TRABAJO!\volumenes.txt" echo list volume
        for /f "tokens=2" %%a in ('diskpart /s "%TRABAJO%\volumenes.txt" ^| findstr /c:" VTOYEFI "') do set "VOL_VENTOY=%%a"
        if defined VOL_VENTOY call :disco_de !VOL_VENTOY! DISCO_VENTOY
        if "!DISCO_VENTOY!"=="!DISCO_USB!" set "DISCO_VENTOY="
        set "VACIAS=0"

        :elegir
        echo.
        echo    Discos de este PC:
        echo.
        > "!TRABAJO!\lista.txt" echo list disk
        diskpart /s "!TRABAJO!\lista.txt" > "!TRABAJO!\discos.txt"
        findstr /r /c:"^  [^ ]" "%TRABAJO%\discos.txt"
        echo.
        echo    El disco !DISCO_USB! es donde está la imagen: ese no.
        if defined DISCO_VENTOY echo    El disco !DISCO_VENTOY! es el USB de Ventoy: ese tampoco.
        set "DISCO="
        set /p "DISCO=   Escribe el número del disco donde ponerla (S para salir): "
        if not defined DISCO (
          rem Tres veces sin contestar (o sin teclado): se sale en vez de preguntar sin fin.
          set /a VACIAS+=1
          if !VACIAS! GEQ 3 goto :salir
          goto :elegir
        )
        set "VACIAS=0"
        if /i "!DISCO!"=="S" goto :salir
        set "RESTO="
        for /f "delims=0123456789" %%a in ("!DISCO!") do set "RESTO=%%a"
        if defined RESTO (
          echo    Escribe solo el número del disco.
          goto :elegir
        )
        if "!DISCO!"=="!DISCO_USB!" (
          echo    Ahí está la imagen: elige otro.
          goto :elegir
        )
        if "!DISCO!"=="!DISCO_VENTOY!" (
          echo    Ese es el USB de Ventoy: elige otro.
          goto :elegir
        )
        set "LINEA="
        for /f "delims=" %%l in ('findstr /r /c:"^  [^ ]* %DISCO%  *[^ ]" "%TRABAJO%\discos.txt"') do set "LINEA=%%l"
        if not defined LINEA (
          echo    No hay ningún disco !DISCO!.
          goto :elegir
        )
        set "TAM_GB="
        call :tamano !LINEA!
        if defined TAM_GB (
          if !TAM_GB! LSS !NECESITA_GB! (
            echo    El disco !DISCO! tiene !TAM_GB! GB y la imagen necesita !NECESITA_GB! GB: no cabe.
            goto :elegir
          )
        ) else (
          echo    No se ha podido saber el tamaño del disco !DISCO!: si no cabe, DISM lo dirá a mitad.
        )
        if "!MODO!"=="BIOS" if defined TAM_GB if !TAM_GB! GTR 2048 echo    Con BIOS ^(MBR^) solo se podrán usar los primeros 2 TB del disco !DISCO!.

        echo.
        > "!TRABAJO!\detalle.txt" echo select disk !DISCO!
        >> "!TRABAJO!\detalle.txt" echo detail disk
        diskpart /s "%TRABAJO%\detalle.txt" | findstr /r /c:"^[^ ]" /c:"^  [^ ]" | findstr /v /r /c:"^Microsoft" /c:"^Copyright" /c:"^DISKPART" /c:"^En el equipo" /c:"^On computer"
        echo.
        echo    TODO lo que hay en el disco !DISCO! se va a borrar.
        set "CONFIRMA="
        set /p "CONFIRMA=   Escribe BORRAR para seguir (otra cosa para cancelar): "
        if not "!CONFIRMA!"=="BORRAR" (
          echo    Cancelado: no se ha tocado nada.
          goto :salir
        )

        rem ---- Letras libres para las particiones mientras se trabaja: ni en uso ni de un lector vacío ----
        mountvol > "!TRABAJO!\montajes.txt" 2>nul
        call :letra_libre LS "S R Q P O N"
        call :letra_libre LW "W V U T M L"
        if not defined LS goto :sin_letras
        if not defined LW goto :sin_letras

        > "!TRABAJO!\particiones.txt" (
          echo select disk !DISCO!
          echo online disk noerr
          echo attributes disk clear readonly noerr
          echo clean
          if "!MODO!"=="UEFI" (
            echo convert gpt
            echo create partition efi size=260
            echo format quick fs=fat32 label="Sistema"
            echo assign letter=!LS!
            echo create partition msr size=16
          ) else (
            echo convert mbr
            echo create partition primary size=500
            echo format quick fs=ntfs label="Sistema"
            echo active
            echo assign letter=!LS!
          )
          echo create partition primary
          echo format quick fs=ntfs label="Windows"
          echo assign letter=!LW!
        )

        echo.
        echo    1/4 Preparando el disco !DISCO! para !MODO!...
        if defined SIMULAR (
          echo    [simulación] diskpart con estas órdenes:
          type "!TRABAJO!\particiones.txt"
        ) else (
          diskpart /s "!TRABAJO!\particiones.txt" > "!TRABAJO!\particiones.log"
          if errorlevel 1 (
            type "!TRABAJO!\particiones.log"
            echo    No se ha podido preparar el disco.
            goto :fallo
          )
        )

        echo    2/4 Copiando Windows en el disco. Tarda un rato: no apagues el PC.
        if defined SIMULAR (
          echo    [simulación] dism /Apply-Image !ORIGEN! /Index:1 /ApplyDir:!LW!:\ /Verify
        ) else (
          dism /Apply-Image !ORIGEN! /Index:1 /ApplyDir:!LW!:\ /Verify /LogPath:"!TRABAJO!\dism.log"
          if errorlevel 1 (
            echo    DISM no ha podido copiar la imagen.
            goto :fallo
          )
        )

        echo    3/4 Activando los drivers de disco genéricos ^(AHCI y NVMe^), para que arranque en otro PC...
        if defined SIMULAR (
          echo    [simulación] reg: storahci y stornvme con Start=0 y sin las letras de este PC en el registro de la copia
        ) else (
          reg load HKLM\OVH_SISTEMA "!LW!:\Windows\System32\config\SYSTEM" >nul
          if errorlevel 1 (
            echo    No se ha podido abrir el registro de la copia: puede que no arranque en un PC muy distinto.
          ) else (
            set "CS=1"
            for /f "tokens=3" %%a in ('reg query HKLM\OVH_SISTEMA\Select /v Current 2^>nul') do set /a "CS=%%a"
            for %%s in (storahci stornvme) do (
              reg add "HKLM\OVH_SISTEMA\ControlSet00!CS!\Services\%%s" /v Start /t REG_DWORD /d 0 /f >nul
              reg delete "HKLM\OVH_SISTEMA\ControlSet00!CS!\Services\%%s\StartOverride" /f >nul 2>&1
            )
            rem Las letras de los discos de este PC: sin ellas, Windows las vuelve a dar al arrancar y su disco queda como C:.
            reg delete "HKLM\OVH_SISTEMA\MountedDevices" /va /f >nul 2>&1
            reg unload HKLM\OVH_SISTEMA >nul
          )
        )

        echo    4/4 Creando el arranque ^(!MODO!^)...
        if defined SIMULAR (
          echo    [simulación] bcdboot !LW!:\Windows /s !LS!: /f !MODO!
        ) else (
          bcdboot !LW!:\Windows /s !LS!: /f !MODO!
          if errorlevel 1 (
            echo    No se ha podido crear el arranque.
            goto :fallo
          )
        )

        echo.
        echo    Listo. Quita el USB y reinicia: arrancará este Windows.
        echo    Ya en Windows, pon los drivers de este PC con Overhaul ^> Actualizar ^> Drivers.
        echo.
        if defined SIMULAR goto :salir
        set "REINICIAR="
        set /p "REINICIAR=   ¿Reiniciar ahora? (S/N): "
        if /i "!REINICIAR!"=="S" wpeutil reboot
        goto :salir

        :fallo
        echo.
        copy /y "!TRABAJO!\dism.log" "!IMG!restaurar-dism.log" >nul 2>&1
        copy /y "!TRABAJO!\particiones.log" "!IMG!restaurar-particiones.log" >nul 2>&1
        echo    No se ha terminado. Si hay registros, están junto a la imagen ^(restaurar-*.log^).
        echo.
        pause
        endlocal
        exit /b 1

        :sin_letras
        echo    No quedan letras libres para las particiones nuevas: quita algún USB o disco que no haga falta y vuelve a empezar.
        goto :fallo

        :salir
        endlocal
        exit /b 0

        rem ---- El número de disco de un volumen (por su letra o su número de «list volume») ----
        :disco_de
        set "%~2="
        > "%TRABAJO%\volumen.txt" echo select volume %~1
        >> "%TRABAJO%\volumen.txt" echo detail volume
        for /f "tokens=3" %%a in ('diskpart /s "%TRABAJO%\volumen.txt" ^| findstr /r /c:"^ *\* "') do set "%~2=%%a"
        exit /b

        rem ---- La primera letra de la lista que no use nadie ----
        :letra_libre
        set "%~1="
        for %%l in (%~2) do if not defined %~1 (
          findstr /r /i /c:"^ *%%l:" "%TRABAJO%\montajes.txt" >nul 2>&1 || if not exist %%l:\ set "%~1=%%l"
        )
        exit /b

        rem ---- El tamaño de una fila de «list disk»: el primer número seguido de GB o TB ----
        :tamano
        if "%~1"=="" exit /b
        if not defined TAM_GB (
          if /i "%~2"=="GB" set "TAM_GB=%~1"
          if /i "%~2"=="TB" set /a "TAM_GB=%~1*1024"
          if /i "%~2"=="MB" set "TAM_GB=0"
          if /i "%~2"=="KB" set "TAM_GB=0"
        )
        shift
        goto :tamano
        """
            .Replace("@NOMBRE@", Safe(imageName))
            .Replace("@NECESITA_GB@", neededGb.ToString());

    /// <summary>Un texto para meterlo en el .cmd sin que cmd interprete nada: sin comillas, %, !, ^, &amp;, |, &lt;, &gt; ni paréntesis.</summary>
    private static string Safe(string text) => new(text.Where(c => c >= ' ' && "\"%!^&|<>()".IndexOf(c) < 0).ToArray());

    private static string Readme(string imageName, int neededGb) =>
        $"""
        IMAGEN DEL SISTEMA HECHA CON OVERHAUL
        =====================================

        {imageName}

        Es una copia de un Windows entero (programas, usuarios, archivos y ajustes), para ponerla en otro PC sin sistema.
        Lleva tus archivos sin cifrar: guárdala en un sitio seguro.

        Solo lleva C:. Lo que hubiera en otros discos o particiones no va, ni los archivos de OneDrive que solo estaban en la
        nube (se vuelven a bajar al entrar).

        Necesita un disco de al menos {neededGb} GB. TODO lo que haya en ese disco se borra.

        Cómo ponerla en otro PC
        -----------------------

        1. Ten el USB de Overhaul preparado con Ventoy y la ISO de Windows (Overhaul › Ajustes › Preparar USB), con esta
           carpeta dentro.
        2. Arranca el otro PC desde el USB y elige la ISO de Windows.
        3. En la primera pantalla del instalador, pulsa Mayús+F10 y escribe D:\RESTAURAR (si no es D:, prueba con E: o F:).
        4. Elige el disco donde ponerla, escribe BORRAR y espera. Al terminar, quita el USB y reinicia.
        5. Ya en Windows, pon los drivers del PC nuevo con Overhaul › Actualizar › Drivers.

        Para ver lo que haría sin tocar nada: RESTAURAR /simular

        En el PC nuevo
        --------------

        - El PIN de Windows Hello y la huella no funcionan (iban con el chip de seguridad del otro PC): entra con la
          contraseña de la cuenta y vuelve a crearlos.
        - Tiene el mismo nombre que el PC de donde salió: si van a estar los dos en la misma red, cámbiaselo
          (Configuración › Sistema › Información › Cambiar el nombre).
        - La recuperación de Windows (reiniciar en modo avanzado) puede no estar. Para mirarlo, abre una consola como
          administrador y escribe «reagentc /info»; si sale deshabilitada, «reagentc /enable».

        Si no arranca
        -------------

        - Si sale «INACCESSIBLE_BOOT_DEVICE», en la BIOS del PC nuevo pon el disco en modo AHCI (o desactiva Intel RST / VMD).
        - La licencia de Windows de un PC de marca va con ese PC: si el otro no trae la suya, habrá que activarlo con otra.
          Algunos programas con licencia por equipo también pedirán activarse otra vez.
        - Si falla a mitad, los registros quedan en esta carpeta (restaurar-*.log).

        Archivos
        --------

        imagen.wim (o imagen.swm, imagen2.swm… en trozos para FAT32): la imagen.
        imagen.json: los datos de la imagen.
        RESTAURAR.cmd: el guion que la pone en el disco (diskpart, DISM, reg y bcdboot).
        """;
}
