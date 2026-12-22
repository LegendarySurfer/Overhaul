using System.IO;
using System.Text.RegularExpressions;

namespace Overhaul.Services;

/// <summary>
/// Carpetas de trabajo, siempre relativas a la carpeta del ejecutable (en el USB, X:\Overhaul), porque la letra del USB
/// cambia en cada equipo. Junto a Overhaul.exe solo hay una carpeta, datos, oculta:
/// <code>
/// datos\ajustes.json       preferencias y lo que recuerda cada módulo (ver Settings)
/// datos\equipos\&lt;ID&gt;      todo lo de cada equipo: equipo.json (ver MachineData), registro.log (ver Log) y las fichas HTML
/// datos\descargas          lo que se descarga y se puede volver a descargar (Ventoy, HPIA, logos)
/// </code>
/// </summary>
public static partial class AppPaths
{
    public static string Root { get; } = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    /// <summary>La única carpeta junto al ejecutable, oculta para que en el USB solo se vea Overhaul.exe.</summary>
    public static string Data => Path.Combine(Root, DataName);
    /// <summary>La carpeta de ajustes de antes (un archivo por módulo): Settings la pasa a datos\ajustes.json.</summary>
    public static string OldSettings => Path.Combine(Data, "ajustes");
    public static string Tools => Path.Combine(Data, "descargas");
    public static string Machines => Path.Combine(Data, "equipos");
    /// <summary>La carpeta backups de las primeras versiones, movida tal cual: Overhaul ya no la usa, pero no la borra.</summary>
    public static string Backups => Path.Combine(Data, "copias");

    /// <summary>La carpeta de un equipo: datos\equipos\&lt;ID del equipo&gt;.</summary>
    public static string Machine(string machineId) => Path.Combine(Machines, machineId);

    /// <summary>
    /// La carpeta de registros sueltos de un equipo de las versiones anteriores (datos\equipos\&lt;ID&gt;\registros): al
    /// abrir Overhaul en ese equipo, Log los pasa a su registro.log.
    /// </summary>
    private static string OldLogsOf(string machineId) => Path.Combine(Machine(machineId), "registros");

    /// <summary>El nombre de la carpeta datos.</summary>
    public const string DataName = "datos";

    /// <summary>La raíz del disco de Windows («C:\»).</summary>
    public static string SystemDrive { get; } = Path.GetPathRoot(Environment.SystemDirectory) is { Length: > 0 } root ? root : @"C:\";

    /// <summary>El nombre del ejecutable de Overhaul («Overhaul.exe», o como se haya renombrado).</summary>
    public static string ExeName => Path.GetFileName(Environment.ProcessPath) is { Length: > 0 } name ? name : "Overhaul.exe";

    /// <summary>Si es el Overhaul publicado, un único exe. En desarrollo (Visual Studio, dotnet run) el programa son muchos archivos.</summary>
    public static bool IsSingleFile
    {
        get
        {
#pragma warning disable IL3000 // En la versión publicada (un único exe) Location está vacío: es justo lo que se mira.
            return string.IsNullOrEmpty(typeof(AppPaths).Assembly.Location);
#pragma warning restore IL3000
        }
    }

    /// <summary>
    /// Los archivos que forman un Overhaul en una carpeta: el exe y todo lo de su carpeta datos (también lo oculto). Nada más,
    /// aunque esté en Descargas o en la raíz de un USB lleno de ISOs. En desarrollo, el programa son todos los archivos de la
    /// carpeta. Lanza si no se puede leer alguna carpeta de datos, para no dar por copiado lo que falta.
    /// </summary>
    public static List<FileInfo> OverhaulFiles(string folder)
    {
        var directory = new DirectoryInfo(folder);
        if (!IsSingleFile) return directory.EnumerateFiles("*", SearchOption.AllDirectories).ToList();

        var files = new List<FileInfo>();
        if (new FileInfo(Path.Combine(folder, ExeName)) is { Exists: true } exe) files.Add(exe);
        var data = new DirectoryInfo(Path.Combine(folder, DataName));
        if (data.Exists) files.AddRange(data.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }));
        return files;
    }

    /// <summary>Lo que es de Overhaul en una carpeta (su exe y su carpeta datos), con la ruta relativa a esa carpeta.</summary>
    /// <param name="folder">Relativa a algo (la raíz de un USB, por ejemplo); "" si es esa misma raíz.</param>
    public static IReadOnlyList<string> OverhaulEntries(string folder) => [Path.Combine(folder, ExeName), Path.Combine(folder, DataName)];

    /// <summary>Devuelve la carpeta y la crea si no existe.</summary>
    public static string Ensure(string folder)
    {
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>
    /// Crea la carpeta datos de una carpeta de Overhaul (si no está) y la deja oculta. Se llama al arrancar y después de
    /// copiar Overhaul a otro sitio (las copias no conservan el atributo).
    /// </summary>
    public static void HideData(string overhaulFolder)
    {
        var data = new DirectoryInfo(Path.Combine(overhaulFolder, DataName));
        if (!data.Exists) data.Create();
        if (!data.Attributes.HasFlag(FileAttributes.Hidden)) data.Attributes |= FileAttributes.Hidden;
    }

    // ---- Carpetas de las versiones anteriores (hasta la 0.2) ----

    /// <summary>
    /// Pasa las carpetas de antes (config, tools, informes, logs y backups, sueltas junto al exe) a datos. Se llama al
    /// arrancar, antes de leer ningún ajuste. Si algo no se puede mover, se queda donde estaba y se avisa en el registro.
    /// </summary>
    public static void MigrateOldFolders()
    {
        try
        {
            HideData(Root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"No se ha podido crear la carpeta {Data}: {ex.Message}");
            return;
        }

        // La lista de fabricantes ya va dentro del exe: la que descargaban las versiones anteriores sobra.
        DeleteFolder(Path.Combine(Tools, "fabricantes"));

        var config = Path.Combine(Root, "config");
        var tools = Path.Combine(Root, "tools");
        var reports = Path.Combine(Root, "informes");
        var logs = Path.Combine(Root, "logs");
        var backups = Path.Combine(Root, "backups");
        if (!new[] { config, tools, reports, logs, backups }.Any(Directory.Exists)) return;

        Log.Info("Primera vez con esta versión: las carpetas de Overhaul pasan a la carpeta datos (oculta).");
        var failed = 0;
        // Ya no se usa: la última reparación se guarda por equipo.
        TryDelete(Path.Combine(config, "reparar-windows.json"), ref failed);

        Merge(config, OldSettings, ref failed);
        Merge(tools, Tools, ref failed);
        Merge(reports, Machines, ref failed);
        Merge(backups, Backups, ref failed);

        // Los registros de cada sesión empiezan por el ID de su equipo; los de los instaladores (msi_, ventoy_, dell-…)
        // no dicen de qué equipo son y van con los de este.
        string? thisMachine = null;
        string ThisMachine() => thisMachine ??= MachineInfo.GetMachineIdAsync().GetAwaiter().GetResult().Id;
        // La revisión de los discos estaba en config, pero es de un equipo (el último en el que se usó; casi seguro, este).
        var diskCheck = Path.Combine(OldSettings, "revisar-discos.json");
        if (File.Exists(diskCheck)) MoveFile(diskCheck, Path.Combine(Machine(ThisMachine()), "revisar-discos.json"), ref failed);
        if (Directory.Exists(logs))
        {
            foreach (var entry in new DirectoryInfo(logs).EnumerateFileSystemInfos())
            {
                var owner = SessionLog().Match(entry.Name) is { Success: true } m && !ToolLogPrefix().IsMatch(entry.Name)
                    ? m.Groups["id"].Value
                    : ThisMachine();
                var target = Path.Combine(OldLogsOf(owner), entry.Name);
                if (entry is DirectoryInfo folder) Merge(folder.FullName, target, ref failed);
                else MoveFile(entry.FullName, target, ref failed);
            }
            DeleteIfEmpty(logs);
        }

        if (failed > 0) Log.Warning($"{failed} archivos de las carpetas antiguas no se han podido mover a {Data}: siguen donde estaban.");
        else Log.Success($"Carpetas pasadas a {Data}.");
    }

    /// <summary>Mueve una carpeta dentro de otra: entera si el destino no existe; si existe, archivo a archivo.</summary>
    private static void Merge(string source, string target, ref int failed)
    {
        if (!Directory.Exists(source)) return;
        try
        {
            if (!Directory.Exists(target))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Directory.Move(source, target);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido mover {source} de una vez ({ex.Message}): se mueve archivo a archivo.");
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToList())
        {
            MoveFile(file, Path.Combine(target, Path.GetRelativePath(source, file)), ref failed);
        }
        DeleteIfEmpty(source);
    }

    /// <summary>Mueve un archivo; si en el destino ya hay uno, se queda el más reciente.</summary>
    private static void MoveFile(string source, string target, ref int failed)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (File.Exists(target) && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(source)) File.Delete(source);
            else File.Move(source, target, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failed++;
            Log.Debug($"No se ha podido mover {source}: {ex.Message}");
        }
    }

    private static void TryDelete(string file, ref int failed)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failed++;
            Log.Debug($"No se ha podido borrar {file}: {ex.Message}");
        }
    }

    /// <summary>Borra una carpeta que ya no se usa, con lo que tenga dentro.</summary>
    private static void DeleteFolder(string folder)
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

    /// <summary>Borra la carpeta y sus subcarpetas si no queda ningún archivo dentro.</summary>
    private static void DeleteIfEmpty(string folder)
    {
        try
        {
            if (Directory.Exists(folder) && !Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any())
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido borrar {folder}: {ex.Message}");
        }
    }

    /// <summary>El registro de una sesión: «&lt;ID del equipo&gt;_2026-12-09_10-30-00.log».</summary>
    [GeneratedRegex(@"^(?<id>.+)_\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}\.log$", RegexOptions.IgnoreCase)]
    private static partial Regex SessionLog();

    /// <summary>Los registros guardados de los instaladores y de las herramientas de los fabricantes.</summary>
    [GeneratedRegex(@"^(msi_|ventoy_|hpia-|dell-|lenovo-|hp-)", RegexOptions.IgnoreCase)]
    private static partial Regex ToolLogPrefix();
}
