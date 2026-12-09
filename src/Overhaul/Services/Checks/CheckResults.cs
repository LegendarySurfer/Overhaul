using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Overhaul.Services.Checks;

/// <summary>Cómo salió una comprobación: bien, con avisos, con problemas o sin hacer todavía.</summary>
public enum CheckStatus { NotChecked, Good, Warning, Bad }

/// <summary>El último resultado de una comprobación.</summary>
public sealed record CheckResult(CheckStatus Status, string Summary, DateTime Date);

/// <summary>
/// El último resultado de cada comprobación (Windows Update, drivers, revisar discos…), guardado por equipo en
/// datos\equipos\&lt;ID del equipo&gt;\comprobaciones.json: así Inicio sabe qué se ha comprobado en este equipo, aunque se cierre
/// Overhaul, y en otro equipo no se mezcla. El Estado del equipo no pasa por aquí: tiene su propio historial.
/// </summary>
public static class CheckResults
{
    // Identificadores de las comprobaciones que apuntan aquí su resultado.
    public const string WindowsUpdate = "windows-update";
    public const string Apps = "aplicaciones";
    public const string Store = "microsoft-store";
    public const string Drivers = "drivers";
    public const string OemDrivers = "drivers-fabricante";
    public const string DiskCheck = "revisar-discos";
    public const string Repair = "reparar-windows";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // Tildes legibles en el archivo.
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly object Gate = new();
    private static readonly SemaphoreSlim WriteGate = new(1, 1);
    private static Dictionary<string, CheckResult>? _results;
    private static string? _machineId;

    /// <summary>Avisa (en cualquier hilo) de que ha cambiado el resultado de una comprobación.</summary>
    public static event Action<string>? Changed;

    /// <summary>La carpeta de este equipo: datos\equipos\&lt;ID del equipo&gt;.</summary>
    public static async Task<string> MachineFolderAsync() =>
        AppPaths.Machine((await MachineInfo.GetMachineIdAsync()).Id);

    /// <summary>El último resultado de cada comprobación de este equipo.</summary>
    public static async Task<IReadOnlyDictionary<string, CheckResult>> LoadAsync()
    {
        var id = (await MachineInfo.GetMachineIdAsync()).Id;
        lock (Gate)
        {
            if (_results is not null && _machineId == id) return new Dictionary<string, CheckResult>(_results);
        }
        var results = await Task.Run(() => Read(id));
        lock (Gate)
        {
            _machineId = id;
            _results ??= results;
            return new Dictionary<string, CheckResult>(_results);
        }
    }

    /// <summary>Apunta el resultado de una comprobación y lo guarda. Si falla al guardar, solo se avisa en el registro.</summary>
    public static void Record(string id, CheckStatus status, string summary)
    {
        _ = RecordAsync(id, new CheckResult(status, summary, DateTime.Now));
    }

    private static async Task RecordAsync(string id, CheckResult result)
    {
        try
        {
            await LoadAsync();
            lock (Gate) _results![id] = result;

            // Una escritura detrás de otra, y cada una con lo último: si no, una más antigua podría pisar a la nueva.
            await WriteGate.WaitAsync();
            try
            {
                string file;
                string json;
                lock (Gate)
                {
                    file = FilePath(_machineId!);
                    json = JsonSerializer.Serialize(_results, Json);
                }
                await Task.Run(() =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllText(file, json);
                });
            }
            finally
            {
                WriteGate.Release();
            }
        }
        catch (Exception ex)
        {
            // Nadie espera esta tarea: cualquier fallo se apunta aquí para que no se pierda.
            Log.Warning($"No se ha podido guardar el resultado de «{id}»: {ex.Message}");
        }
        finally
        {
            // También si no se ha podido guardar: Inicio vuelve a leer lo que haya (en memoria, el resultado nuevo).
            Changed?.Invoke(id);
        }
    }

    private static string FilePath(string machineId) => Path.Combine(AppPaths.Machine(machineId), "comprobaciones.json");

    private static Dictionary<string, CheckResult> Read(string machineId)
    {
        var file = FilePath(machineId);
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Dictionary<string, CheckResult>>(File.ReadAllText(file), Json) is { } saved)
            {
                return saved;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning($"No se han podido leer los resultados guardados de {file}: {ex.Message}");
        }
        return [];
    }
}
