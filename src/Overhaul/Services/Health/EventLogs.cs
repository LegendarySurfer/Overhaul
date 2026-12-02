using System.Diagnostics.Eventing.Reader;
using System.Management;

namespace Overhaul.Services.Health;

/// <summary>Consultas al registro de eventos "Sistema" de Windows. Si algo falla, devuelven vacío.</summary>
internal static class EventLogs
{
    public sealed record Entry(DateTime Time, int Id, byte? Level);

    /// <summary>Cuántos eventos de ese origen (y, si se indican, con esos ID o niveles) hay desde una fecha.</summary>
    public static int Count(string provider, DateTime since, int[]? ids = null, int[]? levels = null) =>
        Query(provider, since, ids, levels, max: 1000).Count;

    /// <summary>El evento más reciente de ese origen, o null si no hay ninguno.</summary>
    public static Entry? Latest(string provider, int[]? ids = null) =>
        Query(provider, null, ids, null, max: 1).FirstOrDefault();

    private static List<Entry> Query(string provider, DateTime? since, int[]? ids, int[]? levels, int max)
    {
        var conditions = new List<string> { $"Provider[@Name='{provider}']" };
        if (ids is { Length: > 0 }) conditions.Add("(" + string.Join(" or ", ids.Select(id => $"EventID={id}")) + ")");
        if (levels is { Length: > 0 }) conditions.Add("(" + string.Join(" or ", levels.Select(level => $"Level={level}")) + ")");
        if (since is { } date) conditions.Add($"TimeCreated[@SystemTime>='{date.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffZ}']");

        var entries = new List<Entry>();
        try
        {
            var query = new EventLogQuery("System", PathType.LogName, $"*[System[{string.Join(" and ", conditions)}]]")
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
            Log.Debug($"No se ha podido consultar el registro de eventos ({provider}): {ex.Message}");
        }
        return entries;
    }
}

/// <summary>Periodo que se revisa en los registros: los últimos 30 días o desde que se instaló Windows, lo que sea más reciente.</summary>
internal static class HealthPeriod
{
    private static readonly Lazy<(DateTime Since, string Description)> Value = new(Compute);

    public static DateTime Since => Value.Value.Since;

    public static string Description => Value.Value.Description;

    private static (DateTime, string) Compute()
    {
        var thirtyDays = DateTime.Now.AddDays(-30);
        var installText = Wmi.First("SELECT InstallDate FROM Win32_OperatingSystem").Text("InstallDate");
        try
        {
            var installed = ManagementDateTimeConverter.ToDateTime(installText);
            if (installed > thirtyDays)
            {
                return (installed, $"Periodo revisado: desde la instalación de Windows ({installed:dd/MM/yyyy}).");
            }
        }
        catch (Exception)
        {
            // Sin fecha de instalación: se usan los 30 días.
        }
        return (thirtyDays, "Periodo revisado: los últimos 30 días.");
    }
}
