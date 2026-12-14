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
    string Title,
    string Glyph,
    HealthStatus Status,
    string StatusText,
    string Summary,
    IReadOnlyList<string> Details,
    IReadOnlyList<MetricView> Metrics);

/// <summary>Un chequeo del historial. IsShown: es el que se está viendo arriba.</summary>
public sealed record HistoryItemView(HealthReport Report, string DateText, HealthStatus Status, string StatusText, string Counts, bool IsShown)
{
    public string SpokenName => $"Chequeo del {DateText}: {StatusText}, {Counts}";
}

/// <summary>
/// Estado del equipo para la interfaz: el último chequeo y el historial de chequeos de este equipo,
/// guardado en el USB (datos\equipos\&lt;ID del equipo&gt;\estado) para que sobreviva a los formateos.
/// Se puede ver cualquier chequeo del historial; cada uno se compara con el anterior a él.
/// </summary>
public sealed class HealthState : INotifyPropertyChanged
{
    public static HealthState Current { get; } = new();

    /// <summary>Chequeos que se cargan y se enseñan: los más recientes. Los archivos más antiguos se quedan en el USB.</summary>
    private const int MaxHistory = 50;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // Tildes legibles en el archivo.
        Converters = { new JsonStringEnumConverter() },
    };

    private string? _machineId;
    private Task? _loading;
    private HealthReport? _shown;

    private HealthState() { }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Chequeos de este equipo, del más reciente al más antiguo.</summary>
    public IReadOnlyList<HealthReport> History { get; private set; } = [];
    public HealthReport? Latest => History.Count > 0 ? History[0] : null;
    public IReadOnlyList<ComponentView> Components { get; private set; } = [];
    public IReadOnlyList<HistoryItemView> HistoryItems { get; private set; } = [];
    public bool HasReport => Latest is not null;

    /// <summary>Si se está viendo un chequeo antiguo del historial en vez del último.</summary>
    public bool IsShowingOld => _shown is not null && _shown != Latest;

    public string ShownText => _shown is { } report
        ? $"Estás viendo el chequeo del {DateText(report, " 'a las' ")}, comparado con el anterior a él."
        : "";

    public string LastCheckText => Latest is { } report
        ? $"Último chequeo: {report.Date:dd/MM/yyyy HH:mm} · {StatusText(report.Overall)}"
        : "Aún no se ha comprobado este equipo.";

    /// <summary>La última prueba completa de memoria, para la tarjeta que la programa.</summary>
    public string MemoryTestText { get; private set; } = "";

    public static string StatusText(HealthStatus status) => status switch
    {
        HealthStatus.Good => "Bien",
        HealthStatus.Warning => "Atención",
        HealthStatus.Bad => "Mal",
        HealthStatus.NotApplicable => "No aplica",
        _ => "Sin datos",
    };

    /// <summary>Carga el historial de este equipo. Se llama al arrancar, cuando ya se conoce su ID.</summary>
    public Task LoadAsync(string machineId)
    {
        _machineId = machineId;
        return _loading = LoadCoreAsync(machineId);
    }

    private async Task LoadCoreAsync(string machineId)
    {
        var (history, memoryTest) = await Task.Run(() => (LoadHistory(machineId), DescribeMemoryTest()));
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            SetMemoryTest(memoryTest);
            // Si mientras tanto ha terminado un chequeo, ese va delante.
            SetHistory([.. History, .. history.Where(h => !History.Any(r => r.Date == h.Date))]);
        });
        if (history.Count > 0) Log.Debug($"Historial de estado: {history.Count} chequeos en {Folder(machineId)}.");
    }

    /// <summary>Lanza el chequeo como tarea en segundo plano y, si termina bien, lo guarda en el historial.</summary>
    public async Task RunAsync()
    {
        // El chequeo se compara con el último guardado: hay que esperar a que el historial se haya cargado.
        if (_loading is { } loading)
        {
            try
            {
                await loading;
            }
            catch (Exception ex)
            {
                Log.Warning($"No se ha podido cargar el historial de estado: {ex.Message}");
            }
        }

        var machineId = _machineId ?? (await MachineInfo.GetMachineIdAsync()).Id;
        var previous = Latest;
        HealthReport? report = null;
        string? memoryTest = null;

        var outcome = await TaskManager.Current.RunAsync("Chequeo del estado del equipo", context =>
        {
            report = HealthCheck.Run(context, machineId, previous);
            memoryTest = DescribeMemoryTest();
            return Task.CompletedTask;
        });
        if (outcome != TaskOutcome.Completed || report is null) return;

        Log.Info($"Resultado general: {StatusText(report.Overall).ToLowerInvariant()}.");
        try
        {
            var path = await Task.Run(() => Save(report));
            Log.Info($"Chequeo guardado en {path}.");
        }
        catch (Exception ex)
        {
            Log.Error("No se ha podido guardar el chequeo en el historial", ex);
        }
        if (memoryTest is not null) SetMemoryTest(memoryTest);
        _shown = null;
        SetHistory([report, .. History]);
    }

    /// <summary>Enseña arriba un chequeo del historial (el último vuelve a la vista normal).</summary>
    public void Show(HealthReport report)
    {
        _shown = report == Latest ? null : report;
        Refresh();
    }

    public void ShowLatest() => Show(Latest!);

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

        // El nombre lleva la fecha (estado_2026-12-14_11-26-30.json): ordenarlo por nombre es ordenarlo por fecha.
        var files = Directory.EnumerateFiles(folder, "estado_*.json")
            .OrderByDescending(Path.GetFileName, StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (reports.Count == MaxHistory) break;
            try
            {
                if (Validated(JsonSerializer.Deserialize<HealthReport>(File.ReadAllText(file), Json)) is { } report) reports.Add(report);
                else Log.Warning($"El chequeo {Path.GetFileName(file)} está vacío o dañado: no se tiene en cuenta.");
            }
            catch (Exception ex)
            {
                Log.Warning($"No se ha podido leer el chequeo {Path.GetFileName(file)}: {ex.Message}");
            }
        }
        return reports.OrderByDescending(r => r.Date).ToList();
    }

    /// <summary>
    /// Un chequeo leído del disco, sin huecos: a uno a medias, dañado o de otra versión le pueden faltar datos, y un
    /// null rompería la pantalla, el informe y la comparación con el siguiente chequeo. Sin fecha ni componentes no vale.
    /// </summary>
    private static HealthReport? Validated(HealthReport? report)
    {
        if (report is null || report.Date == default || report.Components is null) return null;
        var components = report.Components
            .Where(c => c is { Id: not null, Title: not null })
            .Select(c => c with
            {
                Summary = c.Summary ?? "",
                Details = c.Details?.OfType<string>().ToList() ?? [],
                PrivateDetails = c.PrivateDetails?.OfType<string>().ToList(),
                Metrics = c.Metrics?.Where(m => m is { Key: not null, Name: not null, Text: not null }).ToList() ?? [],
            })
            .ToList();
        if (components.Count == 0) return null;
        return report with
        {
            MachineId = report.MachineId ?? "",
            AppVersion = report.AppVersion ?? "",
            Windows = report.Windows ?? "",
            Components = components,
        };
    }

    // ---- Datos para la interfaz ----

    private void SetHistory(IReadOnlyList<HealthReport> history)
    {
        History = history;
        if (_shown is not null && !history.Contains(_shown)) _shown = null;
        Refresh();
    }

    private void Refresh()
    {
        var shown = _shown ?? Latest;
        var index = shown is null ? -1 : IndexOf(shown);
        var previous = index >= 0 && index + 1 < History.Count ? History[index + 1] : null;
        var before = previous?.MetricsByKey() ?? [];
        Components = shown?.Components.Select(c => ToView(c, previous, before, shown.Date)).ToList() ?? [];
        HistoryItems = History.Select(r => ToHistoryItem(r, DateText(r, " "), r == shown)).ToList();

        foreach (var name in new[] { nameof(History), nameof(Latest), nameof(Components), nameof(HistoryItems),
                     nameof(HasReport), nameof(LastCheckText), nameof(IsShowingOld), nameof(ShownText) })
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>
    /// La fecha de un chequeo del historial, con segundos solo si hay otro del mismo minuto (si no, se verían iguales).
    /// separator: lo que va entre la fecha y la hora, en formato de fecha (" " o " 'a las' ").
    /// </summary>
    private string DateText(HealthReport report, string separator)
    {
        var sameMinute = History.Any(r => r != report && HealthReport.SameMinute(r.Date, report.Date));
        return report.Date.ToString($"dd/MM/yyyy{separator}HH:mm{(sameMinute ? ":ss" : "")}", MachineInfo.Spanish);
    }

    private int IndexOf(HealthReport report)
    {
        for (var i = 0; i < History.Count; i++)
        {
            if (History[i] == report) return i;
        }
        return -1;
    }

    private void SetMemoryTest(string text)
    {
        MemoryTestText = text;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MemoryTestText)));
    }

    private static string DescribeMemoryTest() => MemoryHealth.LastFullTest() switch
    {
        null => "Última prueba: ninguna desde que se instaló Windows.",
        { FoundErrors: true } test => $"Última prueba: {test.Date:dd/MM/yyyy}, con errores. Hay un módulo defectuoso.",
        { } test => $"Última prueba: {test.Date:dd/MM/yyyy}, sin errores.",
    };

    private static ComponentView ToView(ComponentHealth component, HealthReport? previous,
        Dictionary<string, HealthMetric> before, DateTime date)
    {
        var metrics = component.Metrics
            .Select(m => new MetricView(m.Name, m.Text, Change(m, before.GetValueOrDefault(m.Key), previous, date)))
            .ToList();
        // En pantalla van todos los detalles; los privados solo se quedan fuera del informe.
        var details = component.PrivateDetails is { Count: > 0 } extra ? [.. component.Details, .. extra] : component.Details;
        return new ComponentView(component.Title, Glyph(component.Id), component.Status,
            StatusText(component.Status), component.Summary, details, metrics);
    }

    /// <summary>Cambio respecto al chequeo anterior, por ejemplo "+2 % desde el 03/11 · peor".</summary>
    private static string Change(HealthMetric metric, HealthMetric? before, HealthReport? previous, DateTime date)
    {
        if (before?.Value is not { } then || metric.Value is not { } now || previous is null) return "";
        var delta = now - then;
        var when = previous.WhenSeenFrom(date);
        if (Math.Abs(delta) <= Math.Abs(then) * metric.SamePercent / 100) return $"igual que {when}";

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

    private static HistoryItemView ToHistoryItem(HealthReport report, string dateText, bool isShown)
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
        return new HistoryItemView(report, dateText, report.Overall, StatusText(report.Overall), string.Join(" · ", counts), isShown);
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
