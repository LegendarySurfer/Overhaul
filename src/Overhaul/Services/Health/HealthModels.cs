using System.Globalization;
using System.Text.Json.Serialization;

namespace Overhaul.Services.Health;

public enum HealthStatus { Good, Warning, Bad, NotApplicable, Unknown }

/// <summary>Cómo interpretar un cambio en un dato numérico respecto al chequeo anterior.</summary>
public enum Trend { HigherIsBetter, LowerIsBetter, Neutral }

/// <summary>Un dato medido. Si es numérico (Value), se compara con el del chequeo anterior que tenga la misma Key.</summary>
public sealed record HealthMetric(
    string Key,
    string Name,
    string Text,
    double? Value = null,
    string Unit = "",
    Trend Trend = Trend.Neutral,
    double? AlertDropPercent = null);

/// <summary>Resultado de un componente: veredicto, explicación corta, detalles y datos medidos.</summary>
public sealed record ComponentHealth(
    string Id,
    string Title,
    HealthStatus Status,
    string Summary,
    IReadOnlyList<string> Details,
    IReadOnlyList<HealthMetric> Metrics);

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
}

/// <summary>Ayuda a las comprobaciones a construir su resultado.</summary>
internal sealed class ComponentBuilder(string id, string title)
{
    private readonly List<string> _details = [];
    private readonly List<HealthMetric> _metrics = [];
    private readonly List<(HealthStatus Severity, string Text)> _problems = [];
    private HealthStatus _status = HealthStatus.Good;

    public static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es-ES");

    public void Detail(string text) => _details.Add(text);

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
        return new ComponentHealth(id, title, _status, summary, details, _metrics);
    }

    public ComponentHealth NotApplicable(string reason) => new(id, title, HealthStatus.NotApplicable, reason, _details, _metrics);

    public ComponentHealth Unknown(string reason) => new(id, title, HealthStatus.Unknown, reason, _details, _metrics);

    public static int Rank(HealthStatus status) => status switch
    {
        HealthStatus.Bad => 3,
        HealthStatus.Warning => 2,
        HealthStatus.Good => 1,
        _ => 0,
    };

    public static string Number(double value, string format = "0") => value.ToString(format, Spanish);
}
