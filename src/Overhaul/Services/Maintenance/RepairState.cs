using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Overhaul.Services.Checks;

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
            Notify(nameof(SpokenText));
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

    /// <summary>Para el Narrador: el paso y cómo va («Reparar los archivos del sistema (SFC): Reparado»).</summary>
    public string SpokenText => StateText.Length > 0 ? $"{Title}: {StateText}" : Title;

    internal void Set(RepairResult result)
    {
        State = result.Outcome switch
        {
            RepairOutcome.Healthy => RepairStepState.Healthy,
            RepairOutcome.Repaired => RepairStepState.Repaired,
            RepairOutcome.NotRepaired or RepairOutcome.Damaged => RepairStepState.NotRepaired,
            _ => RepairStepState.Failed,
        };
        Detail = result.Message;
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Estado de Mantenimiento › Reparar Windows: los dos pasos (DISM y SFC), el resultado y si hay que reiniciar. La última
/// reparación de cada equipo se guarda en su equipo.json para verla al volver a abrir Overhaul.
/// </summary>
public sealed class RepairState : INotifyPropertyChanged
{
    public static RepairState Current { get; } = new();

    /// <summary>El estado de cada paso se guarda como texto («Repaired»): no depende del orden del enum. Los números de antes se siguen leyendo.</summary>
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private bool _loaded;
    private bool _checking;

    private RepairState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TaskManager.IsBusy) or nameof(TaskManager.RunningLanes)) Notify(nameof(CanRepair));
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
    public bool CanRepair => IsAdministrator && !_checking && TaskManager.Current.IsIdle;

    /// <summary>Windows tiene algo pendiente de reiniciar (antes de reparar conviene reiniciar; después, hace falta).</summary>
    public bool RestartPending { get; private set; }

    private const string RestartBeforeText =
        "Windows tiene cambios a medio instalar. Conviene reiniciar antes de reparar: si no, SFC podría no poder terminar.";

    /// <summary>Por qué hay que reiniciar: antes de reparar, para terminar la reparación o por algo que ya estaba pendiente.</summary>
    public string RestartText { get; private set; } = RestartBeforeText;

    public string LastRunText { get; private set; } = "";

    /// <summary>La última reparación se enseña hasta que se hace otra (entonces sale su resultado).</summary>
    public bool ShowLastRun => LastRunText.Length > 0 && !HasResult;

    public string Result { get; private set; } = "";
    public bool HasResult => Result.Length > 0;
    public bool Succeeded { get; private set; }

    /// <summary>Se guarda por equipo (en su equipo.json): la carpeta de Overhaul va en un USB que pasa por muchos equipos.</summary>
    private static async Task<string> MachineIdAsync() => (await MachineInfo.GetMachineIdAsync()).Id;

    /// <summary>Si Windows tiene algo pendiente de reiniciar. Se mira al pulsar Reparar, no al abrir la pestaña.</summary>
    public void CheckRestart()
    {
        RestartPending = WindowsRepair.RestartPending();
        RestartText = RestartBeforeText;
        Notify(nameof(RestartPending));
        Notify(nameof(RestartText));
    }

    /// <summary>Al abrir la pestaña: cómo fue la última reparación (lo guardado; no se comprueba nada).</summary>
    public void LoadLastRun()
    {
        if (_loaded) return;
        _loaded = true;
        _ = LoadLastRunAsync();
    }

    /// <summary>
    /// La comprobación de Inicio: DISM (como /ScanHealth) y, si la imagen está bien, «sfc /verifyonly». No repara ni cambia
    /// nada, y no toca lo de la pestaña (los pasos ni la última reparación guardada): solo apunta el resultado en Inicio.
    /// Devuelve por qué no se ha podido hacer, para la fila de Inicio (vacío si se ha hecho).
    /// </summary>
    public async Task<string> CheckAsync()
    {
        if (!IsAdministrator) return "Hace falta abrir Overhaul como administrador.";
        if (_checking || !TaskManager.Current.CanStart(CheckLanes.Repair)) return "";
        // Con algo pendiente de reiniciar, SFC no puede terminar (o da daños que no son tales).
        if (WindowsRepair.RestartPending()) return "Windows tiene cambios a medio instalar: reinicia el equipo antes de comprobarlo.";

        _checking = true;
        try
        {
            RepairResult? dism = null, sfc = null;
            var outcome = await TaskManager.Current.RunAsync("Comprobar los archivos de Windows", async context =>
            {
                dism = await WindowsRepair.ScanHealthAsync((status, fraction) => context.Report(status, fraction * 50), context.Token);
                Log.Info($"Comprobar los archivos de Windows, DISM: {dism.Message}");
                if (dism.Outcome != RepairOutcome.Healthy) return; // Ya se sabe lo que hay: SFC tardaría otro rato para nada.
                context.Report(WindowsRepair.SfcStatus, 50);
                sfc = await WindowsRepair.VerifyOnlyAsync((status, fraction) => context.Report(status, 50 + fraction * 50), context.Token);
                Log.Info($"Comprobar los archivos de Windows, SFC: {sfc.Message}");
            }, lane: CheckLanes.Repair);
            if (outcome == TaskOutcome.Cancelled) return "Cancelado: no se ha terminado de comprobar.";
            if (outcome != TaskOutcome.Completed || dism is null) return outcome == TaskOutcome.Failed ? "No se ha podido comprobar: los detalles están en el registro." : "";

            // El texto sale en Inicio: tiene que entenderse fuera de Reparar Windows.
            var (status, text) = (dism, sfc) switch
            {
                ({ Outcome: RepairOutcome.Failed }, _) or (_, { Outcome: RepairOutcome.Failed }) => (CheckStatus.Warning,
                    "No se sabe si hay archivos de Windows dañados: " + (sfc ?? dism).Message),
                ({ Outcome: RepairOutcome.NotRepaired }, _) =>
                    (CheckStatus.Bad, "Windows está demasiado dañado para repararlo con DISM: lo que queda es reinstalarlo conservando tus archivos."),
                ({ Outcome: RepairOutcome.Damaged }, _) or (_, { Outcome: RepairOutcome.Damaged }) => (CheckStatus.Warning,
                    "Hay archivos de Windows dañados: pulsa para ir a repararlos."),
                _ => (CheckStatus.Good, "Sin daños: DISM y SFC no han encontrado ningún archivo de Windows dañado."),
            };
            Log.Success($"Comprobar los archivos de Windows: {text}");
            CheckResults.Record(CheckResults.Repair, status, text);
            return "";
        }
        finally
        {
            _checking = false;
            Notify(nameof(CanRepair));
        }
    }

    /// <summary>DISM y después SFC (SFC repara con lo que DISM deja bien, así que va siempre después).</summary>
    public async Task RepairAsync()
    {
        // Antes de tocar nada: con otra tarea en marcha (la comprobación de Inicio, por ejemplo) no se empieza.
        if (!CanRepair) return;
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
                context.Report(WindowsRepair.SfcStatus, 50);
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
        var states = Steps.Select(s => s.State).ToList();
        RestartPending = restart || WindowsRepair.RestartPending();
        // El aviso de arriba dice lo mismo que el resultado: solo «para terminar la reparación» si se ha reparado algo.
        RestartText =
            states.Contains(RepairStepState.Repaired) ? "Para terminar la reparación."
            : outcome == TaskOutcome.Cancelled || states.Contains(RepairStepState.Failed)
                ? "Windows tiene cambios a medio instalar: reinicia el equipo antes de volver a reparar."
            : "Windows tiene cambios a medio instalar que no son de esta reparación (de una actualización, por ejemplo): reinicia cuando puedas.";
        Notify(nameof(RestartPending));
        Notify(nameof(RestartText));

        // El texto también sale en Inicio: tiene que entenderse fuera de esta pestaña. Si un paso no ha podido terminar no
        // se sabe si hay daños, así que en Inicio sale como aviso, no como problema.
        var (text, good, status) = outcome switch
        {
            TaskOutcome.Cancelled => ("Cancelado: la reparación se ha quedado a medias. Puedes volver a empezar cuando quieras.", false, CheckStatus.Warning),
            _ when states.Contains(RepairStepState.Failed) => (RestartPending
                ? "No se ha podido terminar la reparación, seguramente porque Windows tiene cambios a medio instalar: reinicia el equipo y vuelve a repararlo."
                : "No se ha podido terminar la reparación, así que no se sabe si hay archivos dañados. Lo que ha dicho cada paso está en " +
                  "Mantenimiento › Reparar Windows, y los detalles, en el registro.", false, CheckStatus.Warning),
            _ when Dism.State == RepairStepState.NotRepaired =>
                ("Windows está demasiado dañado para repararlo así: lo que queda es reinstalarlo conservando tus archivos.", false, CheckStatus.Bad),
            _ when Sfc.State == RepairStepState.NotRepaired =>
                ("Quedan archivos dañados. Reinicia el equipo y vuelve a repararlo: a veces hacen falta dos o tres pasadas.", false, CheckStatus.Bad),
            _ when states.Contains(RepairStepState.Repaired) => RestartPending
                ? ("Listo: se ha reparado lo que estaba dañado. Reinicia el equipo para terminar.", true, CheckStatus.Warning)
                : ("Listo: se ha reparado lo que estaba dañado.", true, CheckStatus.Good),
            // El reinicio pendiente puede ser de otra cosa (una actualización de Windows): se avisa igualmente.
            _ => RestartPending
                ? ("No había ningún archivo dañado, pero Windows tiene un reinicio pendiente (de una actualización): reinicia el equipo cuando puedas.", true, CheckStatus.Warning)
                : ("Windows está bien: no había ningún archivo dañado.", true, CheckStatus.Good),
        };
        SetResult(text, good);
        if (outcome == TaskOutcome.Completed)
        {
            Log.Success($"Reparar Windows: {text}");
            _ = SaveLastRunAsync(text, good);
            CheckResults.Record(CheckResults.Repair, status, text);
        }
    }

    /// <summary>Se llama siempre desde el hilo de la interfaz (al empezar y al terminar RepairAsync).</summary>
    private void SetResult(string text, bool good)
    {
        Result = text;
        Succeeded = good;
        foreach (var name in new[] { nameof(Result), nameof(HasResult), nameof(Succeeded), nameof(ShowLastRun) }) Notify(name);
    }

    // ---- La última reparación de este equipo, en su equipo.json ----

    private sealed record SavedStep(RepairStepState State, string Detail);

    private sealed record SavedRun(DateTime Date, string Result, bool Succeeded, SavedStep Dism, SavedStep Sfc);

    private async Task LoadLastRunAsync()
    {
        try
        {
            var machineId = await MachineIdAsync();
            var saved = await Task.Run(() => MachineData.Read<SavedRun>(machineId, MachineData.WindowsRepair, Json));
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
            var machineId = await MachineIdAsync();
            var saved = new SavedRun(now, result, good, new SavedStep(Dism.State, Dism.Detail), new SavedStep(Sfc.State, Sfc.Detail));
            await Task.Run(() => MachineData.Write(machineId, MachineData.WindowsRepair, saved, Json));
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido guardar la última reparación de Windows: {ex.Message}");
        }
    }

    private void SetLastRun(DateTime date, string result)
    {
        LastRunText = $"Última reparación: {date.ToString("d 'de' MMMM 'de' yyyy, HH:mm", MachineInfo.Spanish)}. {result}";
        Notify(nameof(LastRunText));
        Notify(nameof(ShowLastRun));
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
