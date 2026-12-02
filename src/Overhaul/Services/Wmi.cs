using System.Globalization;
using System.Management;

namespace Overhaul.Services;

/// <summary>Consultas WMI que nunca lanzan excepciones: si algo falla, devuelven vacío.</summary>
internal static class Wmi
{
    public static List<WmiRow> Query(string wql, string scope = @"root\cimv2")
    {
        var rows = new List<WmiRow>();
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
        }
        return rows;
    }

    public static WmiRow First(string wql, string scope = @"root\cimv2") =>
        Query(wql, scope).FirstOrDefault() ?? WmiRow.Empty;
}

internal sealed class WmiRow(Dictionary<string, object?> values)
{
    public static WmiRow Empty { get; } = new([]);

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
