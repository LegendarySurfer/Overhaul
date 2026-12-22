using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Backup;

/// <summary>Lo que se pide al crear una imagen del sistema.</summary>
/// <param name="Destination">La raíz del disco donde se guarda («E:\»).</param>
/// <param name="Split">Si se parte en trozos de 3,8 GB (el destino es FAT32): se captura antes en la carpeta temporal.</param>
/// <param name="UsedBytes">Lo usado en C:, por si wimgapi no dice lo que ocupa la imagen una vez puesta en un disco.</param>
internal sealed record SystemImageRequest(string Destination, bool Split, long UsedBytes, string WindowsText, string Firmware);

/// <summary>Cómo ha ido: la carpeta de la imagen, lo que ocupa, los archivos que no se han podido leer y los avisos.</summary>
internal sealed record SystemImageResult(string Folder, long Size, int SkippedFiles, IReadOnlyList<string> Warnings);

/// <summary>
/// Crea una imagen de este Windows para ponerla en otro PC: hace una instantánea de C: (así se copia entero aunque esté en
/// marcha), la captura en un .wim con wimgapi y deja al lado RESTAURAR.cmd y LEEME.txt. Necesita administrador.
/// </summary>
internal static partial class SystemImage
{
    public const string FolderName = "Imágenes del sistema";

    /// <summary>Lo más que cabe en un archivo de FAT32 es 4 GB: los trozos se quedan en 3,8.</summary>
    private const long PartSize = 3800L << 20;

    /// <summary>Un archivo más grande que esto no cabe en un trozo de FAT32 (wimgapi no parte un archivo en dos).</summary>
    private const long MaxFat32File = 3900L << 20;

    /// <summary>Lo que se deja fuera entero: lo que Windows rehace solo, lo de otra instalación y lo de las instantáneas.</summary>
    private static readonly string[] ExcludedPaths =
    [
        @"\pagefile.sys", @"\hiberfil.sys", @"\swapfile.sys", @"\DumpStack.log", @"\DumpStack.log.tmp",
        @"\System Volume Information", @"\$Recycle.Bin", @"\RECYCLER", @"\$WINDOWS.~BT", @"\$WINDOWS.~WS", @"\$WinREAgent",
        @"\$SysReset", @"\Windows.old", @"\Windows\CSC", @"\Windows\MEMORY.DMP",
    ];

    /// <summary>Las carpetas que se copian vacías: temporales, descargas de Windows Update y volcados de errores.</summary>
    private static readonly string[] EmptiedFolders =
    [
        @"\Windows\Temp\", @"\Windows\SoftwareDistribution\Download\", @"\Windows\Minidump\", @"\Windows\LiveKernelReports\",
    ];

    /// <summary>Lo que, si no se puede leer, deja la imagen sin servir: Windows y los programas.</summary>
    private static readonly string[] CriticalFolders = [@"\Windows\", @"\Program Files\", @"\Program Files (x86)\", @"\ProgramData\"];

    /// <summary>Si se deja fuera de la imagen (la ruta va relativa a C:, empezando por «\»).</summary>
    internal static bool IsExcluded(string relative)
    {
        foreach (var path in ExcludedPaths)
        {
            if (relative.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith(path + @"\", StringComparison.OrdinalIgnoreCase)) return true;
        }
        foreach (var folder in EmptiedFolders)
        {
            if (relative.Length > folder.Length && relative.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return UserTemp().IsMatch(relative);
    }

    /// <summary>Si un archivo que no se puede leer ahí estropea la imagen (lo de Windows y los programas).</summary>
    internal static bool IsCritical(string relative) =>
        CriticalFolders.Any(folder => relative.StartsWith(folder, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Lo que necesita el disco donde se restaure, en GB de los de diskpart: lo que ocupan los archivos de la imagen, un 10 %
    /// más (NTFS, el archivo de paginación que Windows crea al arrancar) y 2 GB.
    /// </summary>
    internal static int NeededGb(long bytes) => (int)((bytes / 10 * 11 + (1L << 30) - 1) >> 30) + 2;

    /// <summary>
    /// Una carpeta nueva para la imagen, que no exista: «E:\Imágenes del sistema\EQUIPO 2026-12-22» y, si ya hay una, con
    /// la hora (y un número si hace falta). Sin paréntesis ni signos raros: RESTAURAR.cmd la usa desde cmd.
    /// </summary>
    internal static string NewFolder(string destination, DateTime now)
    {
        var parent = Path.Combine(destination, FolderName);
        var baseName = $"{Environment.MachineName} {now:yyyy-MM-dd}";
        var folder = Path.Combine(parent, baseName);
        for (var n = 1; Directory.Exists(folder) || File.Exists(folder); n++)
        {
            folder = Path.Combine(parent, n == 1 ? $"{baseName} {now:HH-mm}" : $"{baseName} {now:HH-mm}-{n}");
        }
        return folder;
    }

    public static SystemImageResult Create(SystemImageRequest request, Action<string, double?> progress, CancellationToken token)
    {
        using var awake = KeepAwake.Start();
        var now = DateTime.Now;
        var folder = NewFolder(request.Destination, now);
        var temp = Path.Combine(Path.GetTempPath(), "Overhaul", "imagen-del-sistema");
        var name = $"{Environment.MachineName} {now:yyyy-MM-dd}";
        var system = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var warnings = new List<string>();
        var created = false;
        try
        {
            // La carpeta es nueva (NewFolder nunca da una que exista): si algo falla, se borra entera sin tocar nada más.
            Directory.CreateDirectory(folder);
            created = true;
            TryDelete(temp);
            Directory.CreateDirectory(temp);
            using var privileges = BackupPrivileges.Enable();

            progress("Haciendo una instantánea de C: (una foto de cómo está ahora)…", null);
            WimCaptureResult capture;
            var wimFile = request.Split ? Path.Combine(temp, "imagen.wim") : Path.Combine(folder, "imagen.wim");
            var rules = new WimCaptureRules(IsExcluded, IsCritical, request.Split ? MaxFat32File : 0);
            var description = $"{request.WindowsText}. Hecha con Overhaul el {now:dd/MM/yyyy HH:mm}.";
            using (var shadow = ShadowCopy.Create(system))
            {
                token.ThrowIfCancellationRequested();
                Log.Info($"Imagen del sistema: copiando {system} en {wimFile}…");
                capture = CaptureShadow(shadow, wimFile, Path.Combine(temp, "wimgapi"), name, description, rules, progress, token);
                if (!shadow.Exists())
                {
                    throw new InvalidOperationException("Windows ha borrado a mitad la instantánea de C: (se ha quedado sin sitio para ella), " +
                                                        "así que la imagen no estaría completa. Libera espacio en C: y vuelve a intentarlo.");
                }
            }
            Log.Info($"Imagen del sistema: wimgapi empezó por «{capture.FirstPath}»; {capture.Excluded} rutas dejadas fuera; " +
                     $"{ByteSize.Amount(capture.TotalBytes)} de archivos.");
            if (capture.Excluded == 0)
            {
                Log.Warning("Imagen del sistema: no se ha dejado fuera nada (ni el archivo de paginación): la imagen vale, pero ocupa más de la cuenta.");
            }

            if (request.Split)
            {
                Log.Info("Imagen del sistema: partiendo la imagen en trozos de 3,8 GB para FAT32…");
                Wim.Split(wimFile, Path.Combine(folder, "imagen.swm"), PartSize, progress, token);
                File.Delete(wimFile);
            }

            var size = Directory.EnumerateFiles(folder, "imagen*.*").Sum(f => new FileInfo(f).Length);
            var neededGb = NeededGb(capture.TotalBytes > 0 ? capture.TotalBytes : request.UsedBytes);
            RestoreScripts.WriteRestore(folder, name, neededGb);

            // Lo que va además de la imagen: si falla, la imagen sigue valiendo (se avisa, no se borra).
            try
            {
                WriteInfo(folder, name, now, request, size, capture.TotalBytes, neededGb, capture.SkippedFiles);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"No se ha podido escribir imagen.json ({ex.Message.TrimEnd('.')}); la imagen vale igual.");
            }
            if (RestoreScripts.TryWriteLauncher(request.Destination) is { } launcherWarning) warnings.Add(launcherWarning);

            Log.Success($"Imagen del sistema creada en {folder} ({ByteSize.Amount(size)}" +
                        (capture.SkippedFiles > 0
                            ? $"; {capture.SkippedFiles} archivos no se han podido leer y no van: {string.Join(", ", capture.SkippedSample.Take(5))}"
                            : "") + ").");
            return new SystemImageResult(folder, size, capture.SkippedFiles, warnings);
        }
        catch
        {
            // A medias no sirve: se borra la carpeta de esta imagen (es nueva: no tiene nada más).
            if (created) TryDelete(folder);
            throw;
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>
    /// Captura la instantánea por su ruta (\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\). Si wimgapi no la acepta así,
    /// se enlaza a una carpeta (como «mklink /d») y se captura desde ahí.
    /// </summary>
    private static WimCaptureResult CaptureShadow(ShadowCopy shadow, string wimFile, string tempFolder, string name, string description,
        WimCaptureRules rules, Action<string, double?> progress, CancellationToken token)
    {
        try
        {
            return Wim.Capture(shadow.Device, wimFile, tempFolder, name, description, rules, progress, token);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 2 or 3 or 87 or 123 or 161 or 1005)
        {
            Log.Warning($"Imagen del sistema: wimgapi no acepta la instantánea por su ruta (error {ex.NativeErrorCode}); se prueba enlazándola a una carpeta.");
        }

        var link = Path.Combine(Path.GetTempPath(), "Overhaul", "instantanea");
        if (Directory.Exists(link)) Directory.Delete(link);
        if (!CreateSymbolicLinkW(link, shadow.Device, SymbolicLinkDirectory))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "No se ha podido leer la instantánea de C:.");
        }
        try
        {
            return Wim.Capture(link + @"\", wimFile, tempFolder, name, description, rules, progress, token);
        }
        finally
        {
            // Sin «recursive»: borra solo el enlace, nunca lo de dentro.
            try
            {
                Directory.Delete(link);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"No se ha podido borrar el enlace {link}: {ex.Message}");
            }
        }
    }

    private static void WriteInfo(string folder, string name, DateTime now, SystemImageRequest request, long size, long totalBytes, int neededGb, int skipped)
    {
        var info = new
        {
            nombre = name,
            creada = now.ToString("yyyy-MM-ddTHH:mm:ss"),
            windows = request.WindowsText,
            arranque = request.Firmware,
            formato = request.Split ? "swm" : "wim",
            tamañoBytes = size,
            archivosBytes = totalBytes,
            necesitaGb = neededGb,
            archivosSinLeer = skipped,
            hechaCon = $"Overhaul {AppInfo.Version}",
        };
        File.WriteAllText(Path.Combine(folder, "imagen.json"), JsonSerializer.Serialize(info, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido borrar {folder}: {ex.Message}");
        }
    }

    [GeneratedRegex(@"^\\Users\\[^\\]+\\AppData\\Local\\Temp\\.", RegexOptions.IgnoreCase)]
    private static partial Regex UserTemp();

    private const uint SymbolicLinkDirectory = 1;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateSymbolicLinkW(string link, string target, uint flags);
}
