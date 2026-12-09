using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace Overhaul.Services.Usb;

/// <summary>El USB que hay que preparar al abrirse la copia temporal y la carpeta de ese USB a la que vuelve Overhaul.</summary>
/// <param name="OverhaulFolder">La carpeta del USB a la que vuelve Overhaul («Overhaul», «Herramientas\Overhaul»…).</param>
/// <param name="WasAtRoot">Si Overhaul estaba en la raíz del USB (y entonces vuelve a una carpeta Overhaul).</param>
public sealed record UsbToPrepare(string Name, long Size, string SerialNumber, string OverhaulFolder, bool WasAtRoot)
{
    public bool Matches(UsbDisk disk) => disk.Name == Name && disk.Size == Size && disk.SerialNumber == SerialNumber;

    /// <summary>
    /// Lo que era de Overhaul en el USB (su exe y su carpeta datos), relativo a la raíz: al borrar el USB no hace falta
    /// guardarlo aparte, porque vuelve la copia temporal.
    /// </summary>
    public IReadOnlyList<string> OverhaulEntries => AppPaths.OverhaulEntries(WasAtRoot ? "" : OverhaulFolder);
}

/// <summary>
/// Preparar el USB desde el que se ejecuta Overhaul. Instalar Ventoy borra el USB entero y Overhaul no puede borrar el disco
/// desde el que se ejecuta: se copia (el programa y su carpeta datos) a una carpeta del equipo, se abre desde ahí con ese
/// USB ya elegido y se cierra el del USB. Al prepararlo, Overhaul vuelve al USB con la opción «Copiar Overhaul»; después se
/// abre desde el USB, que trae lo más reciente de la copia (el registro de la sesión) y la borra. Si algo falla a medias,
/// la copia del equipo sigue entera y desde ella se puede repetir.
/// <para>
/// El USB se reconoce por su nombre, tamaño y número de serie, no por su número de disco, que puede cambiar entre una
/// ventana y otra.
/// </para>
/// </summary>
public static class TemporaryCopy
{
    private const string PrepareArgument = "--preparar-usb";
    private const string CleanUpArgument = "--borrar-copia-temporal";

    private static int? _waitFor;
    private static bool _cleanUp;

    /// <summary>La carpeta de la copia temporal: en la raíz del disco de Windows, para que se encuentre a mano si hace falta.</summary>
    public static string Folder { get; } = Path.Combine(AppPaths.SystemDrive, "Overhaul-temporal");

    /// <summary>Si este Overhaul es la copia temporal del equipo.</summary>
    public static bool IsRunningFromIt => string.Equals(AppPaths.Root, Path.TrimEndingDirectorySeparator(Folder), StringComparison.OrdinalIgnoreCase);

    /// <summary>El USB que hay que preparar (si esta copia se ha abierto para eso), o null.</summary>
    public static UsbToPrepare? Pending { get; private set; }

    /// <summary>Lee los argumentos con los que se ha abierto Overhaul (los pone el propio Overhaul al pasar de un sitio a otro).</summary>
    public static void ReadArguments(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            switch (arguments[i])
            {
                case OverhaulProcess.WaitArgument when i + 1 < arguments.Count && int.TryParse(arguments[i + 1], out var processId):
                    _waitFor = processId;
                    i++;
                    break;
                case PrepareArgument when i + 4 < arguments.Count && long.TryParse(arguments[i + 2], out var size):
                    var folder = arguments[i + 4].Trim().Trim('\\', '/');
                    Pending = new UsbToPrepare(arguments[i + 1], size, arguments[i + 3], SafeFolder(folder), WasAtRoot: folder is "" or ".");
                    i += 4;
                    break;
                case CleanUpArgument:
                    _cleanUp = true;
                    break;
            }
        }
    }

    /// <summary>
    /// Antes de comprobar que solo hay un Overhaul abierto: espera a que se cierre el que ha abierto este (como mucho 30 s).
    /// </summary>
    public static void WaitForPrevious()
    {
        if (_waitFor is not { } processId) return;
        try
        {
            using var previous = Process.GetProcessById(processId);
            previous.WaitForExit(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Ya se ha cerrado.
        }
    }

    // ---- Del USB al equipo ----

    /// <summary>
    /// Copia Overhaul (el programa y su carpeta datos) a la carpeta temporal del equipo. Si algún archivo no se puede copiar,
    /// no se sigue: al borrar el USB se perdería. Si falla o se cancela, no deja una copia a medias (salvo que ya hubiera una
    /// de antes, que puede tener lo único que queda de algún registro).
    /// </summary>
    public static Task CopyAsync(TaskContext context) => Task.Run(() =>
    {
        var existed = Directory.Exists(Folder);
        try
        {
            var failed = UsbPreparer.CopyOverhaulFiles(AppPaths.Root, Folder, "este equipo", context, 0, 100);
            UsbPreparer.HideData(Folder);
            if (failed.Count > 0)
            {
                throw new InvalidOperationException($"No se han podido copiar {failed.Count} archivos de Overhaul a {Folder} " +
                                                    $"({string.Join(", ", failed.Take(3))}{(failed.Count > 3 ? "…" : "")}): no se sigue, para no perderlos al borrar el USB.");
            }
        }
        catch when (!existed)
        {
            try
            {
                Directory.Delete(Folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"No se ha podido borrar la copia a medias de {Folder}: {ex.Message}");
            }
            throw;
        }
        Log.Success($"Overhaul copiado a {Folder}.");
    });

    /// <summary>Abre la copia temporal para preparar ese USB. Devuelve false si no se ha podido abrir (y lo registra).</summary>
    public static bool OpenCopy(UsbDisk disk)
    {
        Log.Info($"Overhaul se abre desde {Folder} para preparar {disk.Name}; esta ventana se cierra.");
        CopySessionLog();
        // La carpeta de Overhaul en su USB tal cual («.» si está en la raíz): la copia decide adónde vuelve (ver SafeFolder).
        var folderOnUsb = Path.GetRelativePath(Path.GetPathRoot(AppPaths.Root) ?? "", AppPaths.Root);
        return Start(Path.Combine(Folder, AppPaths.ExeName),
            OverhaulProcess.WaitArgument, Environment.ProcessId.ToString(), PrepareArgument, disk.Name, disk.Size.ToString(), disk.SerialNumber, folderOnUsb);
    }

    /// <summary>
    /// La carpeta del USB a la que vuelve Overhaul. Si estaba en la raíz del USB, vuelve a una carpeta Overhaul: en la raíz,
    /// su .ventoyignore haría que Ventoy no viera ninguna ISO.
    /// </summary>
    private static string SafeFolder(string folder)
    {
        var parts = folder.Split('\\', '/');
        return folder.Length == 0 || Path.IsPathRooted(folder) || parts.Any(p => p is "" or "." or "..") ? "Overhaul" : folder;
    }

    /// <summary>Vuelve a copiar el registro de esta sesión, para que llegue completo hasta el momento de cerrar.</summary>
    private static void CopySessionLog()
    {
        if (Log.FilePath is not { } path || !path.StartsWith(AppPaths.Root, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var target = Path.Combine(Folder, Path.GetRelativePath(AppPaths.Root, path));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido copiar el registro de la sesión a {Folder}: {ex.Message}");
        }
    }

    // ---- Del equipo al USB ----

    /// <summary>
    /// Abre el Overhaul que acaba de volver al USB, que borrará la copia temporal al arrancar. Devuelve false si no se ha
    /// podido abrir.
    /// </summary>
    public static bool ReturnTo(string usbExe)
    {
        Log.Info($"Overhaul se abre desde {Path.GetDirectoryName(usbExe)}; esta copia temporal se cierra y se borra.");
        return Start(usbExe, OverhaulProcess.WaitArgument, Environment.ProcessId.ToString(), CleanUpArgument);
    }

    /// <summary>El ejecutable de Overhaul en la carpeta a la que se ha copiado, o null si no está.</summary>
    public static string? ExeIn(string folder) => Path.Combine(folder, AppPaths.ExeName) is var exe && File.Exists(exe) ? exe : null;

    /// <summary>
    /// Al abrirse desde el USB después de volver: trae de la carpeta datos de la copia temporal los archivos más recientes
    /// (el registro de la sesión de la copia, que siguió escribiendo después de copiarse) y borra la copia en segundo plano,
    /// sin hacer esperar a la ventana. Solo borra la carpeta si tiene Overhaul. Si se abre de otra forma y queda una copia
    /// temporal (no se llegó a volver), solo se avisa: puede tener lo único que queda de algún registro.
    /// </summary>
    public static void CleanUpIfAsked()
    {
        if (IsRunningFromIt || !Directory.Exists(Folder)) return;
        if (!_cleanUp)
        {
            if (ExeIn(Folder) is not null)
            {
                Log.Info($"En este equipo queda una copia temporal de Overhaul ({Folder}), de preparar su USB desde sí mismo. " +
                         "Ábrela si Overhaul no llegó a volver al USB; si ya volvió, puedes borrarla.");
            }
            return;
        }
        if (ExeIn(Folder) is null)
        {
            Log.Warning($"{Folder} no tiene Overhaul dentro: no se borra.");
            return;
        }

        var brought = BringNewerFiles(Path.Combine(Folder, AppPaths.DataName), AppPaths.Data);
        _ = DeleteCopyAsync(brought);
    }

    /// <summary>Borra la copia temporal. El antivirus o el propio Windows pueden tenerla abierta un momento más: se reintenta.</summary>
    private static async Task DeleteCopyAsync(int brought)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Task.Run(() => Directory.Delete(Folder, recursive: true));
                Log.Info($"Copia temporal de Overhaul borrada de {Folder}" +
                         (brought > 0 ? $" (antes se han traído {brought} archivos más recientes, como el registro de la sesión)." : "."));
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 5)
                {
                    await Task.Delay(1000);
                    continue;
                }
                Log.Warning($"No se ha podido borrar la copia temporal de Overhaul ({Folder}): {ex.Message}. Puedes borrarla a mano.");
                return;
            }
        }
    }

    /// <summary>Copia de source a target los archivos que no están o que son más recientes. Devuelve cuántos ha copiado.</summary>
    private static int BringNewerFiles(string source, string target)
    {
        if (!Directory.Exists(source)) return 0;
        var count = 0;
        foreach (var file in new DirectoryInfo(source).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            if (file.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
            var destination = new FileInfo(Path.Combine(target, Path.GetRelativePath(source, file.FullName)));
            if (destination.Exists && destination.LastWriteTimeUtc >= file.LastWriteTimeUtc) continue;
            try
            {
                Directory.CreateDirectory(destination.DirectoryName!);
                file.CopyTo(destination.FullName, overwrite: true);
                count++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"No se ha podido traer {file.FullName} de la copia temporal: {ex.Message}");
            }
        }
        return count;
    }

    private static bool Start(string exe, params string[] arguments)
    {
        if (OverhaulProcess.TryStart(exe, arguments, out var error)) return true;
        Log.Error($"No se ha podido abrir {exe}", error);
        return false;
    }
}
