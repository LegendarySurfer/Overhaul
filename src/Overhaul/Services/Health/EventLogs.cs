using System.Diagnostics.Eventing.Reader;
using System.Globalization;

namespace Overhaul.Services.Health;

/// <summary>Consultas al registro de eventos "Sistema" de Windows. Si algo falla, devuelven vacío.</summary>
internal static class EventLogs
{
    public sealed record Entry(DateTime Time, int Id, byte? Level);

    /// <summary>
    /// Cuántos eventos de ese origen (y, si se indican, con esos ID o niveles) hay desde una fecha.
    /// data: condición opcional sobre los datos del evento, por ejemplo "Data[@Name='SleepInProgress']=0".
    /// </summary>
    public static int Count(string provider, DateTime since, int[]? ids = null, int[]? levels = null, string? data = null) =>
        Query(provider, since, ids, levels, data, max: 1000).Count;

    /// <summary>El evento más reciente de ese origen, o null si no hay ninguno.</summary>
    public static Entry? Latest(string provider, int[]? ids = null) =>
        Query(provider, null, ids, null, null, max: 1).FirstOrDefault();

    private static List<Entry> Query(string provider, DateTime? since, int[]? ids, int[]? levels, string? data, int max)
    {
        var conditions = new List<string> { $"Provider[@Name='{provider}']" };
        if (ids is { Length: > 0 }) conditions.Add("(" + string.Join(" or ", ids.Select(id => $"EventID={id}")) + ")");
        if (levels is { Length: > 0 }) conditions.Add("(" + string.Join(" or ", levels.Select(level => $"Level={level}")) + ")");
        if (since is { } date)
        {
            // Con la cultura invariable: el separador de la hora de otras culturas rompería la consulta.
            var utc = date.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            conditions.Add($"TimeCreated[@SystemTime>='{utc}']");
        }
        var xpath = $"*[System[{string.Join(" and ", conditions)}]{(data is { Length: > 0 } ? $" and EventData[{data}]" : "")}]";

        var entries = new List<Entry>();
        try
        {
            var query = new EventLogQuery("System", PathType.LogName, xpath)
            {
                ReverseDirection = true, // Los más recientes primero.
            };
            using var reader = new EventLogReader(query);
            for (var record = reader.ReadEvent(); record is not null && entries.Count < max; record = reader.ReadEvent())
            {
                using (record)
                {
                    entries.Add(new Entry(record.TimeCreated ?? DateTime.MinValue, record.Id, record.Level));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido consultar el registro de eventos ({provider}): {ex.Message}");
        }
        return entries;
    }
}

/// <summary>
/// Periodo que se revisa en los registros: los últimos 30 días o desde que se instaló Windows, lo que sea más reciente.
/// Se calcula una vez al día, para que no se quede fijo si Overhaul sigue abierto varios días.
/// </summary>
internal static class HealthPeriod
{
    private static readonly Lock Gate = new();
    private static (DateTime Day, DateTime Since, string Description)? _value;

    public static DateTime Since => Current().Since;

    public static string Description => Current().Description;

    private static (DateTime Day, DateTime Since, string Description) Current()
    {
        lock (Gate)
        {
            if (_value is not { } value || value.Day != DateTime.Today) _value = value = Compute();
            return value;
        }
    }

    private static (DateTime, DateTime, string) Compute()
    {
        var thirtyDays = DateTime.Now.AddDays(-30);
        var installed = Wmi.Date(Wmi.First("SELECT InstallDate FROM Win32_OperatingSystem").Text("InstallDate"));
        return installed is { } date && date > thirtyDays
            ? (DateTime.Today, date, $"Periodo revisado: desde la instalación de Windows ({date:dd/MM/yyyy}).")
            : (DateTime.Today, thirtyDays, "Periodo revisado: los últimos 30 días.");
    }
}
