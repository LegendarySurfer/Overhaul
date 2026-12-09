using System.Collections.ObjectModel;
using System.IO;
using System.Text;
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
/// Registro de la sesión: se muestra en el panel de la ventana y se guarda en datos\equipos\&lt;ID del equipo&gt;\registros\&lt;ID del equipo&gt;_&lt;fecha&gt;.log.
/// Se puede usar desde cualquier hilo. Los mensajes de depuración (y el detalle de las excepciones) solo van al archivo.
/// </summary>
public static class Log
{
    private const int MaxVisibleEntries = 2000;

    private static readonly object Sync = new();
    private static readonly List<string> PendingLines = [];
    private static StreamWriter? _writer;
    private static bool _fileUnavailable;
    private static Dispatcher? _dispatcher;

    /// <summary>Líneas del panel. Solo se modifica en el hilo de la interfaz.</summary>
    public static ObservableCollection<LogEntry> Entries { get; } = [];

    /// <summary>Archivo de log de la sesión, o null si aún no se ha creado.</summary>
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

    /// <summary>Crea el archivo de log de la sesión y escribe en él lo registrado hasta ahora.</summary>
    public static void OpenFile(string folder, string machineId)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{machineId}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.log");
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            lock (Sync)
            {
                _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)) { AutoFlush = true };
                FilePath = path;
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
            Warning($"No se puede crear el archivo de log en {folder}: {ex.Message}");
        }
    }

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
