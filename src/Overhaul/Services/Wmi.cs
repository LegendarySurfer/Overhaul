using System.Globalization;
using System.Management;

namespace Overhaul.Services;

/// <summary>Consultas WMI que nunca lanzan excepciones: si algo falla, devuelven vacío.</summary>
internal static class Wmi
{
    /// <summary>Las filas de la consulta; si falla a medias, las que haya leído hasta entonces.</summary>
    public static List<WmiRow> Query(string wql, string scope = @"root\cimv2") => Run(wql, scope, out _);

    /// <summary>
    /// Como Query, pero devuelve null si la consulta falla: sirve cuando «no hay nada» y «no se ha podido mirar» no
    /// significan lo mismo (por ejemplo, el antivirus).
    /// </summary>
    public static List<WmiRow>? TryQuery(string wql, string scope = @"root\cimv2")
    {
        var rows = Run(wql, scope, out var failed);
        return failed ? null : rows;
    }

    private static List<WmiRow> Run(string wql, string scope, out bool failed)
    {
        var rows = new List<WmiRow>();
        failed = false;
        try
        {
            using var searcher = new ManagementObjectSearcher(scope, wql);
            using var results = searcher.Get();
            foreach (ManagementBaseObject obj in results)
            {
                using (obj)
                {
                    var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (PropertyData property in obj.Properties)
                    {
                        values[property.Name] = property.Value;
                    }
                    rows.Add(new WmiRow(values));
                }
            }
        }
        catch (Exception)
        {
            // Clase inexistente, WMI dañado, sin permisos… La información es opcional.
            failed = true;
        }
        return rows;
    }

    public static WmiRow First(string wql, string scope = @"root\cimv2") =>
        Query(wql, scope).FirstOrDefault() ?? WmiRow.Empty;

    /// <summary>
    /// Como Query, pero pasa cada objeto a map mientras sigue vivo: sirve para leer objetos incrustados
    /// (por ejemplo, la lista de modos de un monitor). Los objetos que map no puede leer se omiten.
    /// </summary>
    public static List<T> Select<T>(string wql, string scope, Func<ManagementBaseObject, T> map)
    {
        var items = new List<T>();
        try
        {
            using var searcher = new ManagementObjectSearcher(scope, wql);
            using var results = searcher.Get();
            foreach (ManagementBaseObject obj in results)
            {
                using (obj)
                {
                    try
                    {
                        items.Add(map(obj));
                    }
                    catch (Exception)
                    {
                        // Objeto incompleto: se omite.
                    }
                }
            }
        }
        catch (Exception)
        {
            // Clase inexistente, WMI dañado, sin permisos… La información es opcional.
        }
        return items;
    }

    /// <summary>
    /// Convierte una fecha de WMI (20240312000000.000000+060) en DateTime, o null si no es válida.
    /// Se toma tal cual, sin aplicar la zona horaria: las fechas de drivers y BIOS son solo días
    /// (a veces con asteriscos en la parte horaria) y convertirlas podría moverlas al día anterior.
    /// </summary>
    public static DateTime? Date(string cimDate) =>
        cimDate.Length >= 14 && DateTime.TryParseExact(cimDate[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date)
            ? date
            : cimDate.Length >= 8 && DateTime.TryParseExact(cimDate[..8], "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day)
                ? day
                : null;
}

internal sealed class WmiRow(Dictionary<string, object?> values)
{
    public static WmiRow Empty { get; } = new([]);

    /// <summary>Los nombres de sus propiedades, para las clases que no se sabe bien qué traen.</summary>
    public IEnumerable<string> Names => values.Keys;

    public string Text(string name) =>
        values.TryGetValue(name, out var value) && value is not null ? value.ToString()!.Trim() : "";

    /// <summary>El valor tal cual (por ejemplo, un byte[] o un bool), o null si no existe.</summary>
    public object? Value(string name) => values.TryGetValue(name, out var value) ? value : null;

    /// <summary>Como Number, pero null si el dato no existe (por ejemplo, un contador que el disco no informa).</summary>
    public ulong? NumberOrNull(string name) =>
        values.TryGetValue(name, out var value) && value is not null ? Number(name) : null;

    public ulong Number(string name)
    {
        if (!values.TryGetValue(name, out var value) || value is null) return 0;
        try
        {
            return Convert.ToUInt64(value, CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return 0;
        }
    }
}
