using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Threading;

namespace Overhaul.Services;

public enum LogLevel { Debug, Info, Success, Warning, Error }

/// <summary>Una línea del registro.</summary>
public sealed record LogEntry(DateTime Time, LogLevel Level, string Message)
{
    public string TimeText => Time.ToString("HH:mm:ss");

    public override string ToString() => $"{TimeText}  {Message}";
}

/// <summary>
/// Registro de la sesión: se muestra en el panel de la ventana y se guarda en el registro del equipo,
/// datos\equipos\&lt;ID del equipo&gt;\registro.log: un único archivo con todas las sesiones, cada una tras una línea
/// «===== Sesión del … =====», y lo que dejan los instaladores y las herramientas de los fabricantes. Cuando pasa de 1 MB,
/// al abrir se quitan las sesiones más antiguas. Se puede usar desde cualquier hilo. Los mensajes de depuración (y el
/// detalle de las excepciones) solo van al archivo.
/// </summary>
public static partial class Log
{
    private const int MaxVisibleEntries = 2000;

    /// <summary>El registro de cada equipo, en su carpeta.</summary>
    public const string FileName = "registro.log";

    /// <summary>Al abrir, si el registro pasa de MaxFileSize se deja en unos TrimmedSize, quitando las sesiones más antiguas.</summary>
    private const long MaxFileSize = 1024 * 1024;
    private const int TrimmedSize = 512 * 1024;

    /// <summary>Lo más que se copia del registro de otra herramienta.</summary>
    private const int MaxToolLines = 300;

    private const string SessionMark = "=====";

    private static readonly object Sync = new();
    private static readonly List<string> PendingLines = [];
    private static StreamWriter? _writer;
    private static bool _fileUnavailable;
    private static Dispatcher? _dispatcher;

    /// <summary>Líneas del panel. Solo se modifica en el hilo de la interfaz.</summary>
    public static ObservableCollection<LogEntry> Entries { get; } = [];

    /// <summary>El registro de este equipo (registro.log), o null si aún no se ha abierto.</summary>
    public static string? FilePath { get; private set; }

    public static void Debug(string message) => Write(LogLevel.Debug, message);
    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Success(string message) => Write(LogLevel.Success, message);
    public static void Warning(string message) => Write(LogLevel.Warning, message);

    public static void Error(string message, Exception? exception = null)
    {
        Write(LogLevel.Error, exception is null ? message : $"{message}: {exception.Message}");
        if (exception is not null) Write(LogLevel.Debug, exception.ToString());
    }

    /// <summary>Conecta el registro con el panel de la ventana. Se llama una vez desde el hilo de la interfaz.</summary>
    public static void AttachTo(Dispatcher dispatcher) => _dispatcher = dispatcher;

    /// <summary>
    /// Abre el registro del equipo (en su carpeta, datos\equipos\&lt;ID del equipo&gt;), empieza la sesión y escribe lo
    /// registrado hasta ahora.
    /// </summary>
    public static void OpenFile(string machineFolder)
    {
        try
        {
            Directory.CreateDirectory(machineFolder);
            var path = Path.Combine(machineFolder, FileName);
            MigrateOldLogs(machineFolder, path);
            Trim(path);
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            lock (Sync)
            {
                _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)) { AutoFlush = true };
                FilePath = path;
                if (stream.Length > 0) _writer.WriteLine();
                _writer.WriteLine(SessionHeader(DateTime.Now));
                foreach (var line in PendingLines) _writer.WriteLine(line);
                PendingLines.Clear();
            }
        }
        catch (Exception ex)
        {
            lock (Sync)
            {
                _fileUnavailable = true;
                PendingLines.Clear();
            }
            Warning($"No se puede crear el registro ({FileName}) en {machineFolder}: {ex.Message}");
        }
    }

    private static string SessionHeader(DateTime start) => $"{SessionMark} Sesión del {start:yyyy-MM-dd HH:mm:ss} {SessionMark}";

    /// <summary>
    /// Copia al registro (solo al archivo, como la depuración) lo que ha dejado otra herramienta: el registro de un
    /// instalador, de Ventoy o de la herramienta de un fabricante. Como mucho sus últimas 300 líneas o, si se da
    /// <paramref name="around"/>, las de alrededor de la primera línea que lo contenga (donde suele estar el fallo).
    /// Devuelve si se ha podido.
    /// </summary>
    public static bool AddToolLog(string title, string file, string? around = null)
    {
        try
        {
            var text = ToolBlock(title, ReadAllLines(file), around);
            lock (Sync)
            {
                if (_writer is not null) _writer.Write(text);
                else if (!_fileUnavailable) PendingLines.Add(text.TrimEnd());
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug($"No se ha podido copiar al registro {file}: {ex.Message}");
            return false;
        }
    }

    private static string ToolBlock(string title, IReadOnlyList<string> lines, string? around)
    {
        var first = Math.Max(0, lines.Count - MaxToolLines);
        if (around is not null && lines.ToList().FindIndex(l => l.Contains(around, StringComparison.OrdinalIgnoreCase)) is >= 0 and var at)
        {
            first = Math.Max(0, at - MaxToolLines * 4 / 5);
        }
        var shown = lines.Skip(first).Take(MaxToolLines).ToList();
        var text = new StringBuilder();
        text.AppendLine($"----- {title} -----");
        if (shown.Count < lines.Count) text.AppendLine($"  (las líneas {first + 1} a {first + shown.Count} de {lines.Count})");
        foreach (var line in shown) text.Append("  ").AppendLine(line);
        text.AppendLine($"----- Fin: {title} -----");
        return text.ToString();
    }

    /// <summary>Las líneas de un archivo que puede seguir abierto. Los registros de Windows Installer van en UTF-16 sin BOM.</summary>
    private static List<string> ReadAllLines(string file)
    {
        var bytes = File.ReadAllBytes(file);
        var unicode = bytes.Length >= 2 && bytes[0] != 0 && bytes[1] == 0;
        using var reader = new StreamReader(new MemoryStream(bytes), unicode ? Encoding.Unicode : Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    /// <summary>Si el registro pasa de 1 MB, deja solo las sesiones más recientes (unos 512 KB).</summary>
    private static void Trim(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length <= MaxFileSize) return;
            var text = File.ReadAllText(path);
            // Se dejan unos TrimmedSize caracteres, y como mucho la mitad: con muchos caracteres de varios bytes, un mega
            // puede tener menos de TrimmedSize caracteres.
            var start = Math.Max(text.Length - TrimmedSize, text.Length / 2);
            var session = text.IndexOf("\n" + SessionMark, start, StringComparison.Ordinal);
            var cut = session >= 0 ? session + 1 : text.IndexOf('\n', start) + 1;
            SafeFile.WriteAllText(path, text[cut..], new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug($"No se ha podido recortar el registro: {ex.Message}");
        }
    }

    /// <summary>
    /// Hasta ahora cada sesión tenía su archivo, en la carpeta registros (con los de los instaladores): se pasan al
    /// registro (como mucho el último mega, que es lo que se guarda) y se borra la carpeta. Si alguno no se puede borrar,
    /// se apunta en «registros\.pasados» para no volver a pasarlo (y repetir sesiones) la próxima vez. Se usa al abrir el
    /// registro de este equipo y, en la limpieza de fondo (OldDataCleanup), para los demás equipos del USB.
    /// </summary>
    public static void MigrateOldLogs(string machineFolder) => MigrateOldLogs(machineFolder, Path.Combine(machineFolder, FileName));

    /// <summary>En la carpeta registros, los archivos ya pasados al registro que no se pudieron borrar.</summary>
    private const string MigratedList = ".pasados";

    private static void MigrateOldLogs(string machineFolder, string path)
    {
        var folder = new DirectoryInfo(Path.Combine(machineFolder, "registros"));
        if (!folder.Exists) return;
        var migratedList = Path.Combine(folder.FullName, MigratedList);
        try
        {
            var migrated = File.Exists(migratedList)
                ? File.ReadAllLines(migratedList).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string Name(FileInfo file) => Path.GetRelativePath(folder.FullName, file.FullName);
            var files = folder.EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(file => !file.FullName.Equals(migratedList, StringComparison.OrdinalIgnoreCase))
                .ToList();

            // Del más reciente al más antiguo, hasta tener un mega (lo de antes no se guardaría).
            var blocks = new List<string>();
            var size = 0L;
            foreach (var file in files.Where(file => !migrated.Contains(Name(file)))
                         .OrderByDescending(file => SessionStart(file.Name) ?? file.LastWriteTime))
            {
                var block = SessionStart(file.Name) is { } start
                    ? SessionHeader(start) + Environment.NewLine + string.Join(Environment.NewLine, ReadAllLines(file.FullName)) + Environment.NewLine
                    : ToolBlock(Name(file), ReadAllLines(file.FullName), null);
                blocks.Add(block);
                size += block.Length;
                if (size > MaxFileSize) break;
            }
            if (blocks.Count > 0)
            {
                blocks.Reverse();
                var previous = File.Exists(path) ? File.ReadAllText(path) : "";
                SafeFile.WriteAllText(path, string.Join(Environment.NewLine, blocks) + previous, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            }

            // Ya está todo en el registro: se borra, y lo que no se deje borrar se apunta para no pasarlo otra vez.
            var left = new List<string>();
            foreach (var file in files)
            {
                try
                {
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    left.Add(Name(file));
                }
            }
            if (left.Count == 0) folder.Delete(recursive: true);
            else File.WriteAllLines(migratedList, left);
            Debug($"Los registros sueltos de {folder.FullName} se han pasado a {FileName}" +
                  (left.Count == 0 ? "." : $" ({left.Count} no se han podido borrar: se borrarán otro día)."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug($"No se han podido pasar los registros de {folder.FullName} a {FileName}: {ex.Message}");
        }
    }

    /// <summary>Cuándo empezó una sesión, por el nombre de su registro antiguo («&lt;ID&gt;_2026-12-09_10-30-00.log»), o null si no lo es.</summary>
    private static DateTime? SessionStart(string name) =>
        OldSessionLog().Match(name) is { Success: true } match &&
        DateTime.TryParseExact(match.Groups["date"].Value, "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            ? start
            : null;

    [GeneratedRegex(@"^(?!msi_|ventoy_|hpia-|dell-|lenovo-|hp-).+_(?<date>\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2})\.log$", RegexOptions.IgnoreCase)]
    private static partial Regex OldSessionLog();

    public static void Close()
    {
        lock (Sync)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }

    private static void Write(LogLevel level, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, message);
        var line = $"{entry.Time:yyyy-MM-dd HH:mm:ss}  {LevelCode(level),-5}  {message}";

        lock (Sync)
        {
            try
            {
                if (_writer is not null) _writer.WriteLine(line);
                else if (!_fileUnavailable) PendingLines.Add(line);
            }
            catch (IOException)
            {
                // USB retirado o lleno: el panel sigue funcionando.
            }
        }

        if (level == LogLevel.Debug || _dispatcher is null) return;
        _dispatcher.InvokeAsync(() =>
        {
            Entries.Add(entry);
            while (Entries.Count > MaxVisibleEntries) Entries.RemoveAt(0);
        });
    }

    private static string LevelCode(LogLevel level) => level switch
    {
        LogLevel.Debug => "DEBUG",
        LogLevel.Success => "EXITO",
        LogLevel.Warning => "AVISO",
        LogLevel.Error => "ERROR",
        _ => "INFO",
    };
}
