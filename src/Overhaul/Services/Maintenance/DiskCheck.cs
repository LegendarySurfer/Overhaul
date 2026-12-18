using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Management;

namespace Overhaul.Services.Maintenance;

/// <summary>Lo que dice Windows de un volumen: si sabe que tiene errores (OperationalStatus de MSFT_Volume).</summary>
public enum VolumeCondition { Ok, ScanNeeded, RepairNeeded, Unknown }

/// <summary>Un disco (volumen NTFS fijo con letra, que no esté en un USB ni en una tarjeta) que se puede revisar.</summary>
public sealed record CheckableVolume(string Path, char Letter, string Label, string FileSystem, long Size, bool IsSystem,
    VolumeCondition Condition);

/// <summary>Cómo ha ido revisar un volumen.</summary>
public enum ScanOutcome
{
    /// <summary>Sin errores.</summary>
    Clean,

    /// <summary>Tenía errores y Windows los ha corregido sin desconectarlo.</summary>
    FixedOnline,

    /// <summary>Tiene errores que solo se reparan con el disco sin usar (al reiniciar).</summary>
    NeedsRepair,

    /// <summary>No se ha podido terminar: hay que volver a intentarlo.</summary>
    Retry,

    /// <summary>Ha fallado.</summary>
    Failed,
}

public sealed record ScanResult(ScanOutcome Outcome, string Message);

/// <summary>
/// Revisar los discos en busca de errores del sistema de archivos, como chkdsk, con la clase MSFT_Volume de Windows (la
/// de Repair-Volume): sus resultados son números, no textos en el idioma de Windows.
///  · Revisar = Repair con Scan: se hace con el disco en uso, también C:. Solo corrige lo que se puede arreglar sin
///    desconectar el disco; lo demás lo deja para reparar al reiniciar.
///  · Reparar = marcar el volumen («fsutil dirty set») para que Windows lo revise y repare al reiniciar, antes de
///    arrancar. Se hace así también con los que no son C:, porque repararlos en caliente los desconecta unos segundos y
///    se cortaría lo que esté abierto en ellos.
/// Revisar y reparar necesitan permisos de administrador; ver el estado, no.
/// </summary>
public static class DiskCheck
{
    private const string Scope = @"root\Microsoft\Windows\Storage";

    // OperationalStatus de MSFT_Volume (Volume.cdxml del módulo Storage).
    private const ushort StatusOk = 2;
    private const ushort StatusScanNeeded = 0xD00D;
    private const ushort StatusSpotFixNeeded = 0xD00E;
    private const ushort StatusFullRepairNeeded = 0xD00F;

    // BusType de MSFT_Disk: los discos USB (también los duros y SSD externos, que Windows presenta como fijos) y las tarjetas.
    private static readonly HashSet<ulong> RemovableBuses = [7 /* USB */, 12 /* SD */, 13 /* MMC */];

    public static char SystemLetter { get; } = char.ToUpperInvariant(WindowsCleaners.SystemVolume[0]);

    /// <summary>
    /// Los volúmenes NTFS de discos fijos con letra, sin los que están en un USB (aunque sea un disco duro o un SSD externo)
    /// ni en una tarjeta. Null si no se ha podido preguntar a Windows (no es lo mismo que no haya ninguno).
    /// </summary>
    public static List<CheckableVolume>? Volumes()
    {
        var rows = Wmi.TryQuery("SELECT Path, DriveLetter, FileSystemLabel, FileSystem, DriveType, Size, OperationalStatus FROM MSFT_Volume", Scope);
        if (rows is null) return null;
        var removable = RemovableVolumePaths();
        return rows
            .Select(volume =>
            {
                var letter = volume.Value("DriveLetter") is char c && char.IsLetter(c) ? char.ToUpperInvariant(c) : '\0';
                var fileSystem = volume.Text("FileSystem");
                var path = volume.Text("Path");
                if (letter == '\0' || volume.Number("DriveType") != 3 || !fileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) ||
                    removable.Contains(path))
                {
                    return null;
                }
                var statuses = volume.Value("OperationalStatus") as ushort[] ?? [];
                var condition = statuses.Contains(StatusSpotFixNeeded) || statuses.Contains(StatusFullRepairNeeded) ? VolumeCondition.RepairNeeded
                    : statuses.Contains(StatusScanNeeded) ? VolumeCondition.ScanNeeded
                    : statuses.Contains(StatusOk) ? VolumeCondition.Ok
                    : VolumeCondition.Unknown;
                return new CheckableVolume(path, letter, volume.Text("FileSystemLabel"), fileSystem, (long)volume.Number("Size"),
                    letter == SystemLetter, condition);
            })
            .OfType<CheckableVolume>()
            .OrderBy(v => v.Letter)
            .ToList();
    }

    /// <summary>Las rutas (\\?\Volume{…}\) de los volúmenes que están en un disco USB o en una tarjeta.</summary>
    private static HashSet<string> RemovableVolumePaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var disks = Wmi.Query("SELECT Number, BusType FROM MSFT_Disk", Scope)
            .Where(d => RemovableBuses.Contains(d.Number("BusType")))
            .Select(d => d.Number("Number"))
            .ToHashSet();
        if (disks.Count == 0) return paths;
        foreach (var partition in Wmi.Query("SELECT DiskNumber, AccessPaths FROM MSFT_Partition", Scope))
        {
            if (!disks.Contains(partition.Number("DiskNumber")) || partition.Value("AccessPaths") is not string[] access) continue;
            foreach (var path in access.Where(p => p.StartsWith(@"\\?\Volume", StringComparison.OrdinalIgnoreCase))) paths.Add(path);
        }
        return paths;
    }

    /// <summary>La letra que tiene ahora el volumen (por su ruta, que no cambia), o null si ya no está o no tiene.</summary>
    public static char? CurrentLetter(string path) =>
        Wmi.TryQuery($"SELECT DriveLetter FROM MSFT_Volume WHERE Path = '{Escape(path)}'", Scope)?.FirstOrDefault()?.Value("DriveLetter") is char c &&
        char.IsLetter(c)
            ? char.ToUpperInvariant(c)
            : null;

    /// <summary>Revisa un volumen con el disco en uso (como «chkdsk /scan»). Puede tardar varios minutos.</summary>
    public static ScanResult Scan(CheckableVolume volume)
    {
        using var searcher = new ManagementObjectSearcher(Scope, $"SELECT * FROM MSFT_Volume WHERE Path = '{Escape(volume.Path)}'");
        using var results = searcher.Get();
        foreach (ManagementObject item in results)
        {
            using (item)
            {
                using var input = item.GetMethodParameters("Repair");
                input["Scan"] = true;
                using var output = item.InvokeMethod("Repair", input, null);
                var returned = Convert.ToUInt32(output["ReturnValue"]);
                uint? status = output["Output"] is { } value ? Convert.ToUInt32(value) : null;
                Log.Debug($"Revisar {volume.Letter}: Repair (Scan) ha devuelto {returned} con el resultado {status?.ToString() ?? "(ninguno)"}.");
                if (returned != 0) return new ScanResult(ScanOutcome.Failed, Failure(returned, output["ExtendedStatus"]));
                return status is { } known
                    ? Interpret(known)
                    : new ScanResult(ScanOutcome.Failed, "Windows no ha dicho cómo ha ido la revisión: vuelve a intentarlo.");
            }
        }
        return new ScanResult(ScanOutcome.Failed, "Windows ya no encuentra este disco.");
    }

    /// <summary>Para meter una ruta de volumen en una consulta WQL: las barras van dobladas y las comillas, escapadas.</summary>
    private static string Escape(string path) => path.Replace(@"\", @"\\").Replace("'", @"\'");

    /// <summary>El resultado de la revisión (Volume.RepairStatus del módulo Storage).</summary>
    private static ScanResult Interpret(uint status) => status switch
    {
        0 or 4 => new(ScanOutcome.Clean, "Sin errores."),
        1 or 2 or 5 or 16 => new(ScanOutcome.FixedOnline, "Tenía algún error y Windows lo ha corregido sin desconectar el disco."),
        6 or 7 or 13 or 15 => new(ScanOutcome.NeedsRepair, "Tiene errores que hay que reparar al reiniciar el equipo."),
        8 or 10 or 12 => new(ScanOutcome.Retry, "No se ha podido terminar la revisión (el disco estaba muy ocupado): vuelve a intentarlo."),
        9 => new(ScanOutcome.Retry, "Windows ya lo estaba revisando por su cuenta: vuelve a intentarlo dentro de un rato."),
        3 => new(ScanOutcome.Failed, "Windows no ha podido revisarlo."),
        11 => new(ScanOutcome.Failed, "Windows no ha podido preparar el disco para revisarlo."),
        _ => new(ScanOutcome.Failed, $"Windows ha dado un resultado que Overhaul no conoce ({status})."),
    };

    private static string Failure(uint returned, object? extended)
    {
        var message = (extended as ManagementBaseObject)?["Message"] as string;
        if (!string.IsNullOrWhiteSpace(message)) return message.Trim().TrimEnd('.') + ".";
        return returned switch
        {
            1 => "Este disco no se puede revisar así.",
            40001 => "Hace falta abrir Overhaul con permisos de administrador.",
            _ => $"Windows no ha podido revisarlo (código {returned}).",
        };
    }

    /// <summary>
    /// Marca el volumen para que Windows lo revise y repare al reiniciar, antes de arrancar («fsutil dirty set»; la
    /// marca la quita esa revisión).
    /// </summary>
    public static void ScheduleRepair(char letter)
    {
        var info = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "fsutil.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "dirty", "set", $"{letter}:" }) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("no se ha podido abrir fsutil");
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"fsutil no ha podido marcar {letter}: ({output.Trim().TrimEnd('.')}, código {process.ExitCode})");
        }
        Log.Info($"{letter}: se revisará y reparará al reiniciar el equipo.");
    }

    /// <summary>
    /// Cuándo arrancó Windows por última vez (LastBootUpTime; el contador de milisegundos no sirve, porque no avanza
    /// mientras el equipo está suspendido). Null si no se sabe.
    /// </summary>
    public static DateTime? BootTime()
    {
        var text = Wmi.First("SELECT LastBootUpTime FROM Win32_OperatingSystem").Text("LastBootUpTime");
        try
        {
            return text.Length > 0 ? ManagementDateTimeConverter.ToDateTime(text) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Lo que apuntó Windows al revisar los discos al arrancar (evento 1001 de Wininit en «Aplicación», en el idioma de
    /// Windows; cada revisión dice qué unidad, como «C:»), a partir de una fecha. Vacío si no hay nada.
    /// </summary>
    public static List<(DateTime Time, string Text)> BootChecksSince(DateTime since)
    {
        var found = new List<(DateTime, string)>();
        try
        {
            var query = new EventLogQuery("Application", PathType.LogName,
                "*[System[(Provider[@Name='Microsoft-Windows-Wininit'] or Provider[@Name='Wininit']) and EventID=1001 and " +
                $"TimeCreated[@SystemTime>='{since.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffZ}']]]");
            using var reader = new EventLogReader(query);
            for (var record = reader.ReadEvent(); record is not null && found.Count < 20; record = reader.ReadEvent())
            {
                using (record)
                {
                    string text;
                    try
                    {
                        text = record.FormatDescription() ?? "";
                    }
                    catch (EventLogException)
                    {
                        text = "";
                    }
                    found.Add((record.TimeCreated ?? DateTime.MinValue, text.Trim()));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido consultar la revisión de los discos al arrancar: {ex.Message}");
        }
        return found;
    }

    /// <summary>
    /// Si una revisión al arrancar es de esa unidad: el texto dice la letra («C:»). Si no se ha podido leer el texto (se
    /// guarda vacío), no se sabe de cuál es y cuenta para todas.
    /// </summary>
    public static bool IsAbout(string text, char letter) =>
        text.Length == 0 || text.Contains($"{letter}:", StringComparison.OrdinalIgnoreCase);
}
