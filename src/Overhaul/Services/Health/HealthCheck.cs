namespace Overhaul.Services.Health;

/// <summary>Lo que recibe cada comprobación: cancelación y progreso dentro de su tramo de la barra.</summary>
internal sealed class HealthProbe(TaskContext context, double start, double weight, string status)
{
    public CancellationToken Token => context.Token;

    /// <summary>fraction: de 0 a 1 dentro de esta comprobación.</summary>
    public void Report(double fraction, string? detail = null) =>
        context.Report(detail ?? status, start + Math.Clamp(fraction, 0, 1) * weight);
}

/// <summary>Chequeo completo del estado del equipo. Se ejecuta en segundo plano con el gestor de tareas.</summary>
public static class HealthCheck
{
    private sealed record Step(string Id, string Title, string Doing, double Weight, Func<HealthProbe, ComponentHealth> Run);

    // Primero lo rápido y lo que se mide en reposo (temperaturas); la carga del procesador, al final.
    private static readonly Step[] Steps =
    [
        new("bateria", "Batería", "Comprobando la batería…", 2, BatteryHealth.Check),
        new("dispositivos", "Dispositivos", "Revisando los dispositivos…", 3, DeviceHealth.Check),
        new("red", "Red", "Revisando la red…", 2, NetworkHealth.Check),
        new("estabilidad", "Estabilidad", "Revisando el registro de eventos…", 4, StabilityHealth.Check),
        new("grafica", "Gráfica", "Comprobando la gráfica…", 4, GpuHealth.Check),
        new("discos", "Discos", "Comprobando los discos…", 15, DiskHealth.Check),
        new("ram", "Memoria", "Comprobando la memoria…", 10, MemoryHealth.Check),
        new("cpu", "Procesador", "Procesador al 100 %…", 60, CpuHealth.Check),
    ];

    // Orden en el que se muestran los resultados.
    private static readonly string[] DisplayOrder = ["discos", "ram", "cpu", "grafica", "estabilidad", "dispositivos", "red", "bateria"];

    /// <summary>Las piezas que revisa el chequeo (id y título), en el orden en que se muestran. Las usa Inicio.</summary>
    public static IReadOnlyList<(string Id, string Title)> Parts { get; } =
        DisplayOrder.Select(id => (id, Steps.First(s => s.Id == id).Title)).ToList();

    public static HealthReport Run(TaskContext context, string machineId, HealthReport? previous)
    {
        var total = Steps.Sum(s => s.Weight);
        var done = 0.0;
        var results = new List<ComponentHealth>();
        var before = previous?.MetricsByKey();
        var now = DateTime.Now;

        foreach (var step in Steps)
        {
            context.Token.ThrowIfCancellationRequested();
            var probe = new HealthProbe(context, done / total * 100, step.Weight / total * 100, step.Doing);
            probe.Report(0);

            ComponentHealth result;
            try
            {
                result = step.Run(probe);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Error($"No se ha podido comprobar {step.Title.ToLowerInvariant()}", ex);
                result = new ComponentHealth(step.Id, step.Title, HealthStatus.Unknown, "No se ha podido comprobar.", [ex.Message], []);
            }

            if (previous is not null && before is not null) result = CompareWithPrevious(result, previous, before, now);
            results.Add(result);
            LogResult(result);
            done += step.Weight;
        }

        var windows = MachineInfo.GetAsync().GetAwaiter().GetResult().Windows;
        var ordered = results.OrderBy(r => Array.IndexOf(DisplayOrder, r.Id)).ToList();
        return new HealthReport(now, machineId, AppInfo.Version, $"{windows.Title} ({windows.Detail})", ordered);
    }

    /// <summary>Si un dato vigilado (puntuación, velocidad…) ha empeorado más de lo normal desde el último chequeo, avisa.</summary>
    private static ComponentHealth CompareWithPrevious(ComponentHealth result, HealthReport previous,
        Dictionary<string, HealthMetric> before, DateTime now)
    {
        var alerts = new List<string>();
        foreach (var metric in result.Metrics)
        {
            if (metric.AlertDropPercent is not { } limit || metric.Value is not { } value) continue;
            if (!before.TryGetValue(metric.Key, out var old) || old.Value is not { } then || then <= 0) continue;

            var worsePercent = metric.Trend == Trend.LowerIsBetter ? (value - then) / then * 100 : (then - value) / then * 100;
            if (worsePercent > limit)
            {
                alerts.Add($"{metric.Name}: {metric.Text}, un {worsePercent:0} % peor que {previous.WhenSeenFrom(now)} ({old.Text}).");
            }
        }
        if (alerts.Count == 0) return result;

        var status = result.Status == HealthStatus.Good ? HealthStatus.Warning : result.Status;
        var summary = status != result.Status ? alerts[0] : result.Summary;
        var details = (status != result.Status ? alerts.Skip(1) : alerts).Concat(result.Details).ToList();
        return result with { Status = status, Summary = summary, Details = details };
    }

    private static void LogResult(ComponentHealth result)
    {
        var line = $"{result.Title}: {HealthState.StatusText(result.Status).ToLowerInvariant()}. {result.Summary}";
        switch (result.Status)
        {
            case HealthStatus.Good: Log.Success(line); break;
            case HealthStatus.Warning: Log.Warning(line); break;
            case HealthStatus.Bad: Log.Error(line); break;
            default: Log.Info(line); break;
        }
        foreach (var detail in result.Details) Log.Debug($"  {detail}");
        foreach (var metric in result.Metrics) Log.Debug($"  {metric.Name}: {metric.Text}");
    }
}
