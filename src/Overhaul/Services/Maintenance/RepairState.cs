using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace Overhaul.Services.Maintenance;

public enum RepairStepState { Pending, Running, Healthy, Repaired, NotRepaired, Failed, Cancelled }

/// <summary>Uno de los dos pasos de Reparar Windows (DISM y SFC), con cómo ha ido.</summary>
public sealed class RepairStep(string title, string description) : INotifyPropertyChanged
{
    private RepairStepState _state;
    private string _detail = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title { get; } = title;
    public string Description { get; } = description;

    public RepairStepState State
    {
        get => _state;
        set
        {
            _state = value;
            Notify();
            Notify(nameof(StateText));
            Notify(nameof(IsRunning));
        }
    }

    /// <summary>Lo que ha dicho la herramienta (en el idioma de Windows, en el caso de SFC).</summary>
    public string Detail
    {
        get => _detail;
        set
        {
            _detail = value;
            Notify();
            Notify(nameof(HasDetail));
        }
    }

    public bool HasDetail => Detail.Length > 0;
    public bool IsRunning => State == RepairStepState.Running;

    public string StateText => State switch
    {
        RepairStepState.Running => "En curso…",
        RepairStepState.Healthy => "Sin daños",
        RepairStepState.Repaired => "Reparado",
        RepairStepState.NotRepaired => "Sin reparar",
        RepairStepState.Failed => "No ha podido terminar",
        RepairStepState.Cancelled => "Cancelado",
        _ => "",
    };

    internal void Set(RepairResult result)
    {
        State = result.Outcome switch
        {
            RepairOutcome.Healthy => RepairStepState.Healthy,
            RepairOutcome.Repaired => RepairStepState.Repaired,
            RepairOutcome.NotRepaired => RepairStepState.NotRepaired,
            _ => RepairStepState.Failed,
        };
        Detail = result.Message;
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Estado de Mantenimiento › Reparar Windows: los dos pasos (DISM y SFC), el resultado y si hay que reiniciar. La última
/// reparación de cada equipo se guarda en datos\equipos\&lt;ID del equipo&gt;\reparar-windows.json para verla al volver a abrir Overhaul.
/// </summary>
public sealed class RepairState : INotifyPropertyChanged
{
    public static RepairState Current { get; } = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es-ES");
    private bool _loaded;

    private RepairState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TaskManager.IsBusy)) Notify(nameof(CanRepair));
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public RepairStep Dism { get; } = new("Reparar la imagen de Windows (DISM)",
        "Comprueba la copia de los archivos de Windows de la que salen las reparaciones y, si está dañada, la arregla descargando lo que falte de Windows Update.");

    public RepairStep Sfc { get; } = new("Reparar los archivos del sistema (SFC)",
        "Comprueba todos los archivos protegidos de Windows y cambia los dañados o modificados por la versión buena.");

    public IReadOnlyList<RepairStep> Steps => [Dism, Sfc];

    public bool IsAdministrator { get; } = Elevation.IsAdministrator();
    public bool IsNotAdministrator => !IsAdministrator;
    public bool CanRepair => IsAdministrator && TaskManager.Current.IsIdle;

    /// <summary>Windows tiene algo pendiente de reiniciar (antes de reparar conviene reiniciar; después, hace falta).</summary>
    public bool RestartPending { get; private set; }

    private bool _repaired;

    public string RestartText => _repaired
        ? "Para terminar la reparación."
        : "Windows tiene cambios a medio instalar. Conviene reiniciar antes de reparar: si no, SFC podría no poder terminar.";

    public string LastRunText { get; private set; } = "";

    /// <summary>La última reparación se enseña hasta que se hace otra (entonces sale su resultado).</summary>
    public bool ShowLastRun => LastRunText.Length > 0 && !HasResult;

    public string Result { get; private set; } = "";
    public bool HasResult => Result.Length > 0;
    public bool Succeeded { get; private set; }

    /// <summary>Por equipo (datos\equipos\&lt;ID&gt;\reparar-windows.json): la carpeta de Overhaul va en un USB que pasa por muchos equipos.</summary>
    private static async Task<string> LastRunFileAsync() => Path.Combine(await Checks.CheckResults.MachineFolderAsync(), "reparar-windows.json");

    /// <summary>Al abrir la pestaña: si hay un reinicio pendiente y cómo fue la última reparación.</summary>
    public void Refresh()
    {
        RestartPending = WindowsRepair.RestartPending();
        Notify(nameof(RestartPending));
        if (_loaded) return;
        _loaded = true;
        _ = LoadLastRunAsync();
    }

    /// <summary>DISM y después SFC (SFC repara con lo que DISM deja bien, así que va siempre después).</summary>
    public async Task RepairAsync()
    {
        foreach (var step in Steps)
        {
            step.State = RepairStepState.Pending;
            step.Detail = "";
        }
        SetResult("", true);
        var restart = false;

        var outcome = await TaskManager.Current.RunAsync("Reparar Windows", async context =>
        {
            var current = Dism;
            try
            {
                Dism.State = RepairStepState.Running;
                var dism = await WindowsRepair.RestoreHealthAsync((status, fraction) => context.Report(status, fraction * 50), context.Token);
                Dism.Set(dism);
                restart |= dism.RestartNeeded;
                Log.Info($"Reparar Windows, DISM: {dism.Message}");

                current = Sfc;
                Sfc.State = RepairStepState.Running;
                context.Report("Reparando los archivos del sistema (SFC)…", 50);
                var sfc = await WindowsRepair.ScanNowAsync((status, fraction) => context.Report(status, 50 + fraction * 50), context.Token);
                Sfc.Set(sfc);
                restart |= sfc.RestartNeeded;
            }
            catch (OperationCanceledException)
            {
                current.State = RepairStepState.Cancelled;
                throw;
            }
            catch (Exception ex)
            {
                current.State = RepairStepState.Failed;
                current.Detail = ex.Message.TrimEnd('.') + ".";
                throw;
            }
        });

        if (outcome == TaskOutcome.Rejected) return;
        _repaired = true;
        RestartPending = restart || WindowsRepair.RestartPending();
        Notify(nameof(RestartPending));
        Notify(nameof(RestartText));

        var states = Steps.Select(s => s.State).ToList();
        var (text, good) = outcome switch
        {
            TaskOutcome.Cancelled => ("Cancelado: la reparación se ha quedado a medias. Puedes volver a empezar cuando quieras.", false),
            _ when states.Contains(RepairStepState.Failed) =>
                ("No se ha podido terminar la reparación; abajo tienes lo que ha dicho cada paso y en el registro, los detalles.", false),
            _ when Dism.State == RepairStepState.NotRepaired =>
                ("Windows está demasiado dañado para repararlo así: lo que queda es reinstalarlo conservando tus archivos.", false),
            _ when Sfc.State == RepairStepState.NotRepaired =>
                ("Quedan archivos dañados. Reinicia el equipo y vuelve a repararlo: a veces hacen falta dos o tres pasadas.", false),
            _ when states.Contains(RepairStepState.Repaired) =>
                (RestartPending ? "Listo: se ha reparado lo que estaba dañado. Reinicia el equipo para terminar." : "Listo: se ha reparado lo que estaba dañado.", true),
            // El reinicio pendiente puede ser de otra cosa (una actualización de Windows): se avisa igualmente.
            _ => (RestartPending
                ? "No había ningún archivo dañado, pero Windows tiene un reinicio pendiente (de una actualización): reinicia el equipo cuando puedas."
                : "Windows está bien: no había ningún archivo dañado.", true),
        };
        SetResult(text, good);
        if (outcome == TaskOutcome.Completed)
        {
            Log.Success($"Reparar Windows: {text}");
            _ = SaveLastRunAsync(text, good);
            Checks.CheckResults.Record(Checks.CheckResults.Repair,
                !good ? Checks.CheckStatus.Bad : RestartPending ? Checks.CheckStatus.Warning : Checks.CheckStatus.Good, text);
        }
    }

    private void SetResult(string text, bool good)
    {
        void Apply()
        {
            Result = text;
            Succeeded = good;
            foreach (var name in new[] { nameof(Result), nameof(HasResult), nameof(Succeeded), nameof(ShowLastRun) }) Notify(name);
        }
        if (Application.Current.Dispatcher.CheckAccess()) Apply();
        else Application.Current.Dispatcher.Invoke(Apply);
    }

    // ---- La última reparación de este equipo, en datos\equipos\<ID>\reparar-windows.json ----

    private sealed record SavedStep(RepairStepState State, string Detail);

    private sealed record SavedRun(DateTime Date, string Result, bool Succeeded, SavedStep Dism, SavedStep Sfc);

    private async Task LoadLastRunAsync()
    {
        try
        {
            var file = await LastRunFileAsync();
            if (!File.Exists(file)) return;
            var saved = JsonSerializer.Deserialize<SavedRun>(await File.ReadAllTextAsync(file), Json);
            if (saved is null) return;
            Dism.State = saved.Dism.State;
            Dism.Detail = saved.Dism.Detail;
            Sfc.State = saved.Sfc.State;
            Sfc.Detail = saved.Sfc.Detail;
            SetLastRun(saved.Date, saved.Result);
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido leer la última reparación de Windows: {ex.Message}");
        }
    }

    private async Task SaveLastRunAsync(string result, bool good)
    {
        var now = DateTime.Now;
        SetLastRun(now, result);
        try
        {
            var file = await LastRunFileAsync();
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var saved = new SavedRun(now, result, good, new SavedStep(Dism.State, Dism.Detail), new SavedStep(Sfc.State, Sfc.Detail));
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(saved, Json), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido guardar la última reparación de Windows: {ex.Message}");
        }
    }

    private void SetLastRun(DateTime date, string result)
    {
        LastRunText = $"Última reparación: {date.ToString("d 'de' MMMM 'de' yyyy, HH:mm", Spanish)}. {result}";
        Notify(nameof(LastRunText));
        Notify(nameof(ShowLastRun));
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
