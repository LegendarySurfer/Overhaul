using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;

namespace Overhaul.Services.Health;

public sealed record MetricView(string Name, string Text, string Change);

public sealed record ComponentView(
    string Id,
    string Title,
    string Glyph,
    HealthStatus Status,
    string StatusText,
    string Summary,
    IReadOnlyList<string> Details,
    IReadOnlyList<MetricView> Metrics);

public sealed record HistoryItemView(string DateText, HealthStatus Status, string StatusText, string Counts);

/// <summary>
/// Estado del equipo para la interfaz: el último chequeo y el historial de chequeos de este equipo,
/// guardado en el USB (datos\equipos\&lt;ID del equipo&gt;\estado) para que sobreviva a los formateos.
/// </summary>
public sealed class HealthState : INotifyPropertyChanged
{
    public static HealthState Current { get; } = new();

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // Tildes legibles en el archivo.
        Converters = { new JsonStringEnumConverter() },
    };

    private string? _machineId;

    private HealthState() { }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Chequeos de este equipo, del más reciente al más antiguo.</summary>
    public IReadOnlyList<HealthReport> History { get; private set; } = [];
    public HealthReport? Latest => History.Count > 0 ? History[0] : null;
    public IReadOnlyList<ComponentView> Components { get; private set; } = [];
    public IReadOnlyList<HistoryItemView> HistoryItems { get; private set; } = [];
    public bool HasReport => Latest is not null;
    public bool HasNoReport => Latest is null;
    public bool HasHistory => History.Count > 1;

    public string LastCheckText => Latest is { } report
        ? $"Último chequeo: {report.Date:dd/MM/yyyy HH:mm} · {StatusText(report.Overall)}"
        : "Aún no se ha comprobado este equipo.";

    public static string StatusText(HealthStatus status) => status switch
    {
        HealthStatus.Good => "Bien",
        HealthStatus.Warning => "Atención",
        HealthStatus.Bad => "Mal",
        HealthStatus.NotApplicable => "No aplica",
        _ => "Sin datos",
    };

    /// <summary>Carga el historial de este equipo. Se llama al arrancar, cuando ya se conoce su ID.</summary>
    public async Task LoadAsync(string machineId)
    {
        _machineId = machineId;
        var history = await Task.Run(() => LoadHistory(machineId));
        await Application.Current.Dispatcher.InvokeAsync(() => SetHistory(history));
        if (history.Count > 0) Log.Debug($"Historial de estado: {history.Count} chequeos en {Folder(machineId)}.");
    }

    /// <summary>Lanza el chequeo como tarea en segundo plano y, si termina bien, lo guarda en el historial.</summary>
    public async Task RunAsync()
    {
        var machineId = _machineId ?? (await MachineInfo.GetMachineIdAsync()).Id;
        var previous = Latest;
        HealthReport? report = null;

        var outcome = await TaskManager.Current.RunAsync("Chequeo del estado del equipo", context =>
        {
            report = HealthCheck.Run(context, machineId, previous);
            return Task.CompletedTask;
        });
        if (outcome != TaskOutcome.Completed || report is null) return;

        Log.Info($"Resultado general: {StatusText(report.Overall).ToLowerInvariant()}.");
        try
        {
            var path = Save(report);
            Log.Info($"Chequeo guardado en {path}.");
        }
        catch (Exception ex)
        {
            Log.Error("No se ha podido guardar el chequeo en el historial", ex);
        }
        SetHistory([report, .. History]);
    }

    // ---- Historial en disco ----

    private static string Folder(string machineId) => Path.Combine(AppPaths.Machine(machineId), "estado");

    private static string Save(HealthReport report)
    {
        var folder = AppPaths.Ensure(Folder(report.MachineId));
        var path = Path.Combine(folder, $"estado_{report.Date:yyyy-MM-dd_HH-mm-ss}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(report, Json), new UTF8Encoding(false));
        return path;
    }

    private static List<HealthReport> LoadHistory(string machineId)
    {
        var reports = new List<HealthReport>();
        var folder = Folder(machineId);
        if (!Directory.Exists(folder)) return reports;

        foreach (var file in Directory.EnumerateFiles(folder, "estado_*.json"))
        {
            try
            {
                // Uno a medias o dañado (sin componentes) se salta, como los que no se pueden leer.
                if (JsonSerializer.Deserialize<HealthReport>(File.ReadAllText(file), Json) is { Components: not null } report) reports.Add(report);
                else Log.Warning($"El chequeo {Path.GetFileName(file)} está vacío o dañado: no se tiene en cuenta.");
            }
            catch (Exception ex)
            {
                Log.Warning($"No se ha podido leer el chequeo {Path.GetFileName(file)}: {ex.Message}");
            }
        }
        return reports.OrderByDescending(r => r.Date).ToList();
    }

    // ---- Datos para la interfaz ----

    private void SetHistory(IReadOnlyList<HealthReport> history)
    {
        History = history;
        var previous = history.Count > 1 ? history[1] : null;
        Components = Latest?.Components.Select(c => ToView(c, previous)).ToList() ?? [];
        HistoryItems = history.Select(ToHistoryItem).ToList();

        foreach (var name in new[] { nameof(History), nameof(Latest), nameof(Components), nameof(HistoryItems),
                     nameof(HasReport), nameof(HasNoReport), nameof(HasHistory), nameof(LastCheckText) })
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    private static ComponentView ToView(ComponentHealth component, HealthReport? previous)
    {
        var before = previous?.Components.SelectMany(c => c.Metrics)
            .GroupBy(m => m.Key)
            .ToDictionary(g => g.Key, g => g.First()) ?? new Dictionary<string, HealthMetric>();
        var metrics = component.Metrics
            .Select(m => new MetricView(m.Name, m.Text, Change(m, before.GetValueOrDefault(m.Key), previous?.Date)))
            .ToList();
        return new ComponentView(component.Id, component.Title, Glyph(component.Id), component.Status,
            StatusText(component.Status), component.Summary, component.Details, metrics);
    }

    /// <summary>Cambio respecto al chequeo anterior, por ejemplo "+2 % desde el 03/11 · peor".</summary>
    private static string Change(HealthMetric metric, HealthMetric? before, DateTime? beforeDate)
    {
        if (before?.Value is not { } then || metric.Value is not { } now || beforeDate is not { } date) return "";
        var delta = now - then;
        var when = $"el {date:dd/MM}";
        if (Math.Abs(delta) <= Math.Abs(then) * 0.005) return $"igual que {when}";

        var amount = ComponentBuilder.Number(Math.Abs(delta), Math.Abs(delta) >= 10 ? "N0" : "0.##");
        var unit = metric.Unit.Length > 0 ? " " + metric.Unit : "";
        var verdict = metric.Trend switch
        {
            Trend.HigherIsBetter => delta > 0 ? " · mejor" : " · peor",
            Trend.LowerIsBetter => delta < 0 ? " · mejor" : " · peor",
            _ => "",
        };
        return $"{(delta > 0 ? "+" : "−")}{amount}{unit} desde {when}{verdict}";
    }

    private static HistoryItemView ToHistoryItem(HealthReport report)
    {
        var counts = new List<string>();
        void Add(HealthStatus status, string text)
        {
            var count = report.Components.Count(c => c.Status == status);
            if (count > 0) counts.Add($"{count} {text}");
        }
        Add(HealthStatus.Good, "bien");
        Add(HealthStatus.Warning, "atención");
        Add(HealthStatus.Bad, "mal");
        return new HistoryItemView($"{report.Date:dd/MM/yyyy HH:mm}", report.Overall, StatusText(report.Overall), string.Join(" · ", counts));
    }

    private static string Glyph(string id) => id switch
    {
        "discos" => "",
        "ram" => "",
        "cpu" => "",
        "grafica" => "",
        "estabilidad" => "",
        "dispositivos" => "",
        "red" => "",
        "bateria" => "",
        _ => "",
    };
}
