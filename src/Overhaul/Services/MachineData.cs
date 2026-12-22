using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Overhaul.Services;

/// <summary>
/// Lo que Overhaul guarda de cada equipo, en un único archivo: datos\equipos\&lt;ID del equipo&gt;\equipo.json (ver
/// JsonSections), con una sección por módulo: las comprobaciones de Inicio, el historial de chequeos de Equipo, la última
/// reparación de Windows y lo último de cada disco. Antes eran archivos sueltos (comprobaciones.json, reparar-windows.json,
/// revisar-discos.json y la carpeta estado, con un archivo por chequeo): la primera vez se pasan aquí y se borran.
/// </summary>
public static class MachineData
{
    public const string Checks = "comprobaciones";
    public const string Health = "estado";
    public const string WindowsRepair = "reparar-windows";
    public const string DiskCheck = "revisar-discos";

    /// <summary>Los chequeos que se guardan en el historial: los más recientes.</summary>
    public const int MaxHealthReports = 50;

    private static readonly Dictionary<string, JsonSections> Files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>El archivo de un equipo.</summary>
    public static string FilePath(string machineId) => Of(machineId).FilePath;

    /// <summary>Una sección, o default si no la hay. Lanza si su contenido no encaja con <typeparamref name="T"/>.</summary>
    public static T? Read<T>(string machineId, string section, JsonSerializerOptions options) => Of(machineId).Read<T>(section, options);

    /// <summary>Sustituye una sección y guarda el archivo. Lanza si no se puede guardar.</summary>
    public static void Write<T>(string machineId, string section, T value, JsonSerializerOptions options) =>
        Of(machineId).Write(section, value, options);

    /// <summary>Cambia una sección a partir de lo que tenga y guarda el archivo. Lanza si no se puede guardar.</summary>
    public static void Update(string machineId, string section, Func<JsonNode?, JsonNode?> change) => Of(machineId).Update(section, change);

    /// <summary>
    /// Pasa al equipo.json de otro equipo del USB (en la limpieza de fondo) los archivos sueltos de antes, si los hay. Solo
    /// se abre si quedan, y no se guarda en memoria: en esta sesión no se usa.
    /// </summary>
    public static void Migrate(string machineId)
    {
        var folder = AppPaths.Machine(machineId);
        if (!OldNames.Any(name => Path.Exists(Path.Combine(folder, name)))) return;
        lock (Files)
        {
            if (Files.TryGetValue(machineId, out var open))
            {
                open.Load();
                return;
            }
        }
        Create(folder).Load();
    }

    private static JsonSections Of(string machineId)
    {
        lock (Files)
        {
            if (!Files.TryGetValue(machineId, out var file)) Files[machineId] = file = Create(AppPaths.Machine(machineId));
            return file;
        }
    }

    private static JsonSections Create(string folder) =>
        new(Path.Combine(folder, "equipo.json"), root => MigrateOldFiles(folder, root));

    /// <summary>Los archivos y la carpeta de antes, en la carpeta de cada equipo.</summary>
    private static readonly string[] OldNames = ["comprobaciones.json", "reparar-windows.json", "revisar-discos.json", "estado"];

    private static List<string> MigrateOldFiles(string folder, JsonObject root)
    {
        var old = new List<string>();
        if (!Directory.Exists(folder)) return old;
        JsonSections.MoveOldFiles(root,
        [
            (Checks, Path.Combine(folder, "comprobaciones.json")),
            (WindowsRepair, Path.Combine(folder, "reparar-windows.json")),
            (DiskCheck, Path.Combine(folder, "revisar-discos.json")),
        ], old);

        var health = Path.Combine(folder, "estado");
        if (Directory.Exists(health))
        {
            if (root[Health] is null)
            {
                // El nombre lleva la fecha (estado_2026-12-14_11-26-30.json): ordenarlo por nombre es ordenarlo por fecha.
                var history = new JsonArray();
                foreach (var file in Directory.EnumerateFiles(health, "estado_*.json")
                             .OrderByDescending(Path.GetFileName, StringComparer.Ordinal).Take(MaxHealthReports))
                {
                    if (JsonSections.ReadOld(file) is { } node) history.Add(node);
                }
                if (history.Count > 0) root[Health] = history;
            }
            old.Add(health);
        }
        return old;
    }
}
