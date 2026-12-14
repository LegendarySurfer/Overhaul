using System.Text.Json.Serialization;

namespace Overhaul.Services.Health;

public enum HealthStatus { Good, Warning, Bad, NotApplicable, Unknown }

/// <summary>Cómo interpretar un cambio en un dato numérico respecto al chequeo anterior.</summary>
public enum Trend { HigherIsBetter, LowerIsBetter, Neutral }

/// <summary>
/// Un dato medido. Si es numérico (Value), se compara con el del chequeo anterior que tenga la misma Key.
/// SamePercent: por debajo de ese cambio cuenta como «igual»; las medidas que varían de una vez a otra
/// (puntuaciones, velocidades, temperaturas) usan <see cref="Measured"/> para no marcar como «peor» el ruido normal.
/// </summary>
public sealed record HealthMetric(
    string Key,
    string Name,
    string Text,
    double? Value = null,
    string Unit = "",
    Trend Trend = Trend.Neutral,
    double? AlertDropPercent = null,
    double SamePercent = 0.5)
{
    /// <summary>Margen de las medidas que varían de forma natural entre un chequeo y otro.</summary>
    public const double Measured = 8;
}

/// <summary>
/// Resultado de un componente: veredicto, explicación corta, detalles y datos medidos. PrivateDetails se ven en
/// Overhaul pero no salen en el informe guardado (por ejemplo, el nombre que su dueño le ha puesto a un Bluetooth).
/// </summary>
public sealed record ComponentHealth(
    string Id,
    string Title,
    HealthStatus Status,
    string Summary,
    IReadOnlyList<string> Details,
    IReadOnlyList<HealthMetric> Metrics,
    IReadOnlyList<string>? PrivateDetails = null);

/// <summary>Un chequeo completo del equipo, tal y como se guarda en el historial.</summary>
public sealed record HealthReport(
    DateTime Date,
    string MachineId,
    string AppVersion,
    string Windows,
    IReadOnlyList<ComponentHealth> Components)
{
    [JsonIgnore]
    public HealthStatus Overall =>
        Components.Any(c => c.Status == HealthStatus.Bad) ? HealthStatus.Bad
        : Components.Any(c => c.Status == HealthStatus.Warning) ? HealthStatus.Warning
        : Components.Any(c => c.Status == HealthStatus.Good) ? HealthStatus.Good
        : HealthStatus.Unknown;

    /// <summary>Los datos medidos por su clave, para comparar otro chequeo con este.</summary>
    public Dictionary<string, HealthMetric> MetricsByKey() =>
        Components.SelectMany(c => c.Metrics).GroupBy(m => m.Key).ToDictionary(g => g.Key, g => g.First());

    /// <summary>
    /// Cómo nombrar este chequeo desde otro posterior: «el 03/11», o «el 03/11 a las 10:15» si son del mismo día
    /// (si no, «igual que el 14/12» no diría con cuál de los dos de ese día se compara), con segundos si además
    /// son del mismo minuto.
    /// </summary>
    public string WhenSeenFrom(DateTime later) =>
        Date.Date != later.Date ? $"el {Date:dd/MM}"
        : SameMinute(Date, later) ? $"el {Date:dd/MM} a las {Date:HH:mm:ss}"
        : $"el {Date:dd/MM} a las {Date:HH:mm}";

    public static bool SameMinute(DateTime a, DateTime b) =>
        a.Year == b.Year && a.DayOfYear == b.DayOfYear && a.Hour == b.Hour && a.Minute == b.Minute;
}

/// <summary>Ayuda a las comprobaciones a construir su resultado.</summary>
internal sealed class ComponentBuilder(string id, string title)
{
    private readonly List<string> _details = [];
    private readonly List<string> _privateDetails = [];
    private readonly List<HealthMetric> _metrics = [];
    private readonly List<(HealthStatus Severity, string Text)> _problems = [];
    private HealthStatus _status = HealthStatus.Good;

    public void Detail(string text) => _details.Add(text);

    /// <summary>Un detalle que se ve en Overhaul pero no sale en el informe guardado.</summary>
    public void PrivateDetail(string text) => _privateDetails.Add(text);

    public void Metric(HealthMetric metric) => _metrics.Add(metric);

    /// <summary>Anota un problema. El componente queda con el peor estado anotado.</summary>
    public void Problem(HealthStatus severity, string text)
    {
        if (Rank(severity) > Rank(_status)) _status = severity;
        _problems.Add((severity, text));
    }

    /// <summary>El resumen es el problema más grave (o goodSummary si no hay ninguno); el resto pasa a los detalles.</summary>
    public ComponentHealth Build(string goodSummary)
    {
        var problems = _problems.OrderByDescending(p => Rank(p.Severity)).Select(p => p.Text).ToList();
        var summary = problems.Count > 0 ? problems[0] : goodSummary;
        var details = problems.Skip(1).Concat(_details).ToList();
        return new ComponentHealth(id, title, _status, summary, details, _metrics, PrivateList());
    }

    public ComponentHealth NotApplicable(string reason) =>
        new(id, title, HealthStatus.NotApplicable, reason, _details, _metrics, PrivateList());

    public ComponentHealth Unknown(string reason) => new(id, title, HealthStatus.Unknown, reason, _details, _metrics, PrivateList());

    private List<string>? PrivateList() => _privateDetails.Count > 0 ? _privateDetails : null;

    public static int Rank(HealthStatus status) => status switch
    {
        HealthStatus.Bad => 3,
        HealthStatus.Warning => 2,
        HealthStatus.Good => 1,
        _ => 0,
    };

    public static string Number(double value, string format = "0") => value.ToString(format, MachineInfo.Spanish);
}
