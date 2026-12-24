using System.Collections.Specialized;
using System.Windows;
using Overhaul.Services.Drivers;
using Overhaul.Services.Health;
using Overhaul.Services.Maintenance;
using Overhaul.Services.Updates;

namespace Overhaul.Services.Checks;

/// <summary>
/// Una comprobación que se puede hacer desde Inicio. Row es la fila en la que sale (o «salud», el grupo del chequeo).
/// Lane: con qué choca (null si va con todo). Tracked: si Run lanza una tarea de TaskManager en ese carril (así se sabe si
/// ha llegado a empezar). Unavailable dice por qué no se puede ahora (vacío si se puede); Confirm, lo que hay que preguntar
/// antes (null si nada); Run la hace y devuelve el aviso para la fila (vacío si nada).
/// </summary>
internal sealed record CheckJob(
    string Key,
    string Row,
    string Name,
    TaskLane? Lane,
    Func<string> Unavailable,
    Func<string?> Confirm,
    Func<Task<string>> Run,
    string RunningText = "Comprobando…",
    bool Tracked = true);

/// <summary>Lo que enseña una fila (o el grupo del chequeo) de lo que se está comprobando desde Inicio.</summary>
internal sealed record RowRun(bool Busy, string Note);

/// <summary>
/// Las comprobaciones lanzadas desde Inicio: una cola en la que cada una empieza en cuanto puede. Varias van a la vez si
/// no usan lo mismo de Windows (ver CheckLanes), como mucho tres de las largas; si no, esperan, y la fila dice a qué.
/// Una que espera no deja pasar delante a otra que choque con ella (así el chequeo del equipo, que va solo, no espera
/// para siempre). Mientras hay alguna en marcha o en cola, el equipo no se suspende.
/// No se puede poner nada en cola con una tarea de las de siempre en marcha (instalar, Backup, preparar un USB…): así
/// una comprobación en cola nunca empieza a la vez que una de esas.
/// </summary>
public sealed class CheckRunner
{
    public static CheckRunner Current { get; } = new();

    private const int MaxAtOnce = 3;
    private const string AdminNeeded = "Hace falta abrir Overhaul como administrador.";
    private const string NoInternet = "Sin conexión a internet.";
    private const string NotStarted = "No ha podido empezar: vuelve a pulsar «Comprobar».";

    /// <summary>El orden en el que se ponen en cola (y en el que empiezan, si pueden).</summary>
    private static readonly string[] Order =
    [
        "salud", CheckResults.WindowsUpdate, CheckResults.Apps, CheckResults.DiskCheck, CheckResults.Drivers,
        CheckResults.OemDrivers, CheckResults.Repair, CheckResults.Store, StoreInstall, "espacio", "licencia", "antivirus",
    ];

    /// <summary>«Buscar e instalar» de la Store: el otro botón de su fila (la comprobación solo mira la cola).</summary>
    internal const string StoreInstall = "microsoft-store:instalar";

    /// <summary>
    /// La licencia se lee con WMI, que carga el procesador: espera a que acabe el chequeo del equipo (que mide). No es una
    /// tarea de TaskManager: el carril solo sirve para la cola (no usa nada, así que solo choca con lo que va solo).
    /// </summary>
    private static readonly TaskLane LicenseLane = new("licencia", TaskUses.None);

    private readonly List<CheckJob> _queue = [];
    private readonly List<CheckJob> _active = [];
    private readonly Dictionary<string, (string Text, DateTime At)> _notes = [];
    private DateTime? _leftHome;
    private KeepAwake? _awake;
    private bool _batch;
    private bool _pumpPending;

    private CheckRunner()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TaskManager.RunningLanes) or nameof(TaskManager.IsIdleAndOnline))
            {
                SchedulePump();
                OnChanged();
            }
        };
    }

    /// <summary>Ha cambiado algo de lo que enseñan las filas (en cola, en marcha, un aviso).</summary>
    internal event Action? Changed;

    /// <summary>Si se puede poner algo en cola: no con una tarea de las de siempre en marcha ni mientras Overhaul se cierra.</summary>
    public bool CanQueue => !TaskManager.Current.HasExclusive && !TaskManager.Current.IsFrozen;

    public bool IsBusy => _queue.Count > 0 || _active.Count > 0;

    /// <summary>Si la fila tiene una comprobación que se puede hacer desde Inicio (para enseñar su botón).</summary>
    internal static bool Offers(string row, CheckStatus status) => row switch
    {
        // Los que se miran al momento: solo si no están bien (volver a mirarlos).
        "espacio" or "licencia" or "antivirus" => status != CheckStatus.Good,
        // Con errores o marcados para reparar al reiniciar, lo que toca es ir a la pestaña (revisar otra vez daría lo mismo).
        CheckResults.DiskCheck => status != CheckStatus.Good && status != CheckStatus.Bad && !DiskCheckState.Current.RestartPending,
        // Lenovo System Update no hace lista: instala directamente. Desde Inicio solo se va a la pestaña.
        CheckResults.OemDrivers => status != CheckStatus.Good && OemDriversState.Current.CanSearchFromHome,
        "salud" or CheckResults.WindowsUpdate or CheckResults.Apps or CheckResults.Drivers or CheckResults.Repair or CheckResults.Store =>
            status != CheckStatus.Good,
        _ => false,
    };

    /// <summary>Lo que enseña la fila: si está en cola o en marcha y su aviso.</summary>
    internal RowRun StateOf(string row)
    {
        if (_active.FirstOrDefault(j => j.Row == row) is { } active) return new(true, active.RunningText);
        if (_queue.FirstOrDefault(j => j.Row == row) is { } queued) return new(true, $"En cola: espera a {Waiting(queued)}.");
        // Lanzada desde su pestaña: también se dice.
        foreach (var job in Jobs(row))
        {
            if (job is { Tracked: true, Lane: { } lane } && TaskManager.Current.RunningIn(lane) is not null) return new(true, job.RunningText);
        }
        return new(false, _notes.TryGetValue(row, out var note) ? note.Text : "");
    }

    /// <summary>Pone en cola la comprobación de esa fila (el botón «Comprobar» o «Hacer el chequeo»).</summary>
    public void Enqueue(string key)
    {
        if (Job(key) is { } job && Add(job, ask: true)) Pump();
    }

    /// <summary>
    /// «Comprobar todo»: pone en cola todo lo que no está bien (rows), con el chequeo del equipo primero (va solo). No
    /// instala nada: la Store solo se mira, y la herramienta del fabricante, si hay que instalarla, se deja para su botón.
    /// </summary>
    public void RunAll(IReadOnlyList<string> rows)
    {
        if (!CanQueue) return;
        var jobs = Order.Where(rows.Contains).Select(Job).OfType<CheckJob>().ToList();
        if (jobs.Count == 0) return;
        _batch = true;
        foreach (var job in jobs)
        {
            if (job.Key == "salud")
            {
                // La pregunta de la batería se hace aquí, una sola vez.
                if (job.Confirm() is { } question && !Ask(question, job.Name)) continue;
                Add(job, ask: false);
            }
            else if (job.Confirm() is not null)
            {
                SetNote(job.Row, "Necesita tu permiso: pulsa su «Comprobar».");
            }
            else
            {
                Add(job, ask: false);
            }
        }
        OnChanged();
        Pump();
    }

    /// <summary>
    /// Quita todo lo que está en cola: al cancelar desde la barra (para que no empiece otra justo después) o al cerrar
    /// Overhaul. note: lo que dirán las filas que esperaban (null, nada).
    /// </summary>
    public void ClearQueue(string? note)
    {
        if (_queue.Count == 0) return;
        if (note is not null)
        {
            foreach (var job in _queue) SetNote(job.Row, note);
        }
        Log.Info($"Inicio: se quita de la cola {string.Join(", ", _queue.Select(j => $"«{j.Name}»"))}.");
        _queue.Clear();
        UpdateAwake();
        OnChanged();
    }

    /// <summary>Al salir de Inicio: los avisos que había ya se han visto.</summary>
    internal void LeftHome() => _leftHome = DateTime.Now;

    /// <summary>
    /// Al volver a Inicio: se borran los avisos que ya se vieron (los de antes de salir). Los que han llegado mientras
    /// estabas en otra sección se quedan, para que se vean.
    /// </summary>
    internal void ClearSeenNotes()
    {
        if (_leftHome is not { } left) return;
        var seen = _notes.Where(n => n.Value.At <= left).Select(n => n.Key).ToList();
        if (seen.Count == 0) return;
        foreach (var row in seen) _notes.Remove(row);
        OnChanged();
    }

    private void SetNote(string row, string text) => _notes[row] = (text, DateTime.Now);

    private bool Add(CheckJob job, bool ask)
    {
        if (!CanQueue || _queue.Any(j => j.Key == job.Key) || _active.Any(j => j.Key == job.Key)) return false;
        if (job is { Tracked: true, Lane: { } lane } && TaskManager.Current.RunningIn(lane) is not null) return false; // Ya se está haciendo.
        var reason = job.Unavailable();
        if (reason.Length > 0)
        {
            SetNote(job.Row, reason);
            OnChanged();
            return false;
        }
        if (ask && job.Confirm() is { } question && !Ask(question, job.Name)) return false;

        _notes.Remove(job.Row);
        // En su sitio según el orden: lo de más prioridad, antes.
        var rank = Array.IndexOf(Order, job.Key);
        var at = _queue.FindIndex(j => Array.IndexOf(Order, j.Key) > rank);
        _queue.Insert(at < 0 ? _queue.Count : at, job);
        Log.Info($"Inicio: «{job.Name}» en cola.");
        UpdateAwake();
        OnChanged();
        return true;
    }

    private static bool Ask(string question, string title) =>
        MessageBox.Show(Application.Current.MainWindow!, question, title, MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.Yes) == MessageBoxResult.Yes;

    /// <summary>
    /// Después de que empiece o termine una tarea: se mira fuera del aviso (en el siguiente turno de la interfaz), para no
    /// lanzar una tarea mientras TaskManager todavía está avisando de la anterior.
    /// </summary>
    private void SchedulePump()
    {
        if (_pumpPending || _queue.Count == 0) return;
        _pumpPending = true;
        Application.Current.Dispatcher.InvokeAsync(() =>
        {
            _pumpPending = false;
            Pump();
        });
    }

    /// <summary>Lanza, en orden, las que pueden empezar ya.</summary>
    private void Pump()
    {
        if (TaskManager.Current.IsFrozen) return;

        // Lo que se ha lanzado desde su pestaña mientras esperaba aquí ya se está haciendo: se quita de la cola (la fila
        // dice «Comprobando…»), para no repetirlo al acabar.
        if (_queue.RemoveAll(j => j is { Tracked: true, Lane: { } lane } && TaskManager.Current.RunningIn(lane) is not null) > 0) OnChanged();

        foreach (var job in _queue.ToList())
        {
            // Una que acaba al momento (sin esperar nada) vuelve a llamar a Pump desde Start: lo que ese ya ha lanzado no
            // está en la cola y no se lanza otra vez.
            if (!_queue.Contains(job)) continue;
            var reason = job.Unavailable();
            if (reason.Length > 0)
            {
                _queue.Remove(job);
                SetNote(job.Row, $"No se ha hecho. {reason}");
                continue;
            }
            if (job.Lane is { } lane)
            {
                if (lane.Uses != TaskUses.None && LongRunning() >= MaxAtOnce) continue;
                if (!TaskManager.Current.CanStart(lane)) continue;
                if (_active.Any(a => a.Lane?.ConflictsWith(lane) == true)) continue;
                // Una que espera no deja pasar delante a otra que choque con ella.
                if (_queue.TakeWhile(q => q != job).Any(q => q.Lane?.ConflictsWith(lane) == true)) continue;
            }
            _queue.Remove(job);
            Start(job);
        }
        UpdateAwake();
        OnChanged();
    }

    /// <summary>Las comprobaciones largas en marcha: las lanzadas desde aquí y las lanzadas desde su pestaña.</summary>
    private int LongRunning()
    {
        var mine = _active.Where(j => j.Lane is { Uses: not TaskUses.None }).Select(j => j.Lane!).ToList();
        return mine.Count + TaskManager.Current.Running.Count(t => t.Lane.Uses != TaskUses.None && !mine.Contains(t.Lane));
    }

    private async void Start(CheckJob job)
    {
        _active.Add(job);
        _notes.Remove(job.Row);
        OnChanged();

        // Si su tarea llega a empezar: el estado puede no lanzarla (otra cosa la ha pillado antes, sigue cargando…) y
        // entonces no se dice nada de la vez anterior, sino que no ha empezado.
        var started = false;
        void Added(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems?.OfType<RunningTask>().Any(t => t.Lane == job.Lane) == true) started = true;
        }
        if (job.Tracked && job.Lane is not null) TaskManager.Current.Running.CollectionChanged += Added;
        string note;
        try
        {
            note = await job.Run();
        }
        catch (Exception ex)
        {
            Log.Error($"Inicio: «{job.Name}» ha fallado", ex);
            note = "No se ha podido comprobar: los detalles están en el registro.";
        }
        finally
        {
            TaskManager.Current.Running.CollectionChanged -= Added;
        }
        if (job.Tracked && job.Lane is not null && !started)
        {
            Log.Warning($"Inicio: «{job.Name}» no ha llegado a empezar.");
            note = NotStarted;
        }
        _active.Remove(job);
        if (note.Length > 0) SetNote(job.Row, note);
        Pump();
    }

    /// <summary>
    /// Que el equipo no se suspenda mientras haya algo en cola o en marcha (KeepAwake va por hilo: este es el de la
    /// interfaz, que dura todo). Al acabar «Comprobar todo», se vuelve a mirar el espacio libre y el antivirus.
    /// </summary>
    private void UpdateAwake()
    {
        if (IsBusy)
        {
            _awake ??= KeepAwake.Start();
            return;
        }
        _awake?.Dispose();
        _awake = null;
        if (_batch)
        {
            _batch = false;
            _ = ChecksState.Current.RefreshLiveAsync("espacio", "antivirus");
        }
    }

    /// <summary>A qué espera una que está en cola: la tarea en marcha que se lo impide, o la que va antes en la cola.</summary>
    private string Waiting(CheckJob job)
    {
        if (job.Lane is not { } lane) return "su turno";
        if (TaskManager.Current.Blocker(lane) is { } running) return $"«{running.Name}»";
        if (_active.FirstOrDefault(a => a.Lane?.ConflictsWith(lane) == true) is { } active) return $"«{active.Name}»";
        if (_queue.TakeWhile(q => q != job).FirstOrDefault(q => q.Lane?.ConflictsWith(lane) == true) is { } before) return $"«{before.Name}»";
        return "que termine otra comprobación";
    }

    private void OnChanged() => Changed?.Invoke();

    // ---- Las comprobaciones ----

    private static IEnumerable<CheckJob> Jobs(string row) =>
        row == CheckResults.Store ? [Job(CheckResults.Store)!, Job(StoreInstall)!] : Job(row) is { } job ? [job] : [];

    private static string Online() => NetworkStatus.Current.HasInternet ? "" : NoInternet;

    private static CheckJob? Job(string key) => key switch
    {
        "salud" => new(key, key, "Chequeo del estado del equipo", CheckLanes.Health, () => "",
            () => OnBattery()
                ? "El portátil va con batería. El chequeo pone el procesador al 100 % un rato: con batería gasta bastante y " +
                  "el rendimiento puede salir más bajo de lo normal.\n\n¿Hacerlo igualmente?"
                : null,
            async () =>
            {
                await HealthState.Current.RunAsync();
                return "";
            }),

        CheckResults.WindowsUpdate => new(key, key, "Buscar actualizaciones de Windows", CheckLanes.WindowsUpdate, Online, () => null,
            async () =>
            {
                await UpdatesState.Current.SearchAsync();
                return UpdatesState.Current.Error;
            }),

        CheckResults.Apps => new(key, key, "Buscar actualizaciones de aplicaciones", CheckLanes.Apps, Online, () => null,
            async () =>
            {
                await AppUpdatesState.Current.SearchAsync();
                return AppUpdatesState.Current.Error;
            }),

        CheckResults.Drivers => new(key, key, "Buscar drivers nuevos", CheckLanes.Drivers,
            () => DriversState.Current.IsReading
                ? "Se están leyendo los drivers del equipo: vuelve a pulsar «Comprobar» cuando termine."
                : Online(),
            () => null,
            async () =>
            {
                await DriversState.Current.SearchAsync();
                return DriversState.Current.Error;
            }),

        CheckResults.OemDrivers => new(key, key, $"Buscar drivers de {OemDriversState.Current.Brand}", CheckLanes.OemDrivers,
            () => OemDriversState.Current.CannotSearch is { Length: > 0 } reason ? reason : Online(),
            () => OemDriversState.Current.SetupNeeded is { } setup ? $"{setup}\n\n¿Seguir?" : null,
            async () =>
            {
                // Desde aquí no se actualiza la herramienta (sería descargar sin preguntar): se usa la que ya hay.
                await OemDriversState.Current.SearchAsync(updateTool: false);
                return OemDriversState.Current.Error;
            }),

        CheckResults.DiskCheck => new(key, key, "Revisar los discos", CheckLanes.DiskCheck,
            () => DiskCheckState.Current.IsAdministrator ? "" : AdminNeeded, () => null,
            async () =>
            {
                await DiskCheckState.Current.ScanAsync();
                // Si se han revisado, la fila ya lo dice; si no se ha podido ver qué discos hay, se dice aquí.
                return DiskCheckState.Current.IsLoaded ? "" : DiskCheckState.Current.Result;
            }),

        CheckResults.Repair => new(key, key, "Comprobar los archivos de Windows", CheckLanes.Repair,
            () => !RepairState.Current.IsAdministrator ? AdminNeeded
                // Con algo pendiente de reiniciar, SFC no puede terminar (o da daños que no son tales).
                : WindowsRepair.RestartPending() ? "Windows tiene cambios a medio instalar: reinicia el equipo antes de comprobarlo."
                : "",
            () => null,
            () => RepairState.Current.CheckAsync()),

        // La Store: «Mirar» solo lee su cola (al momento, sin tarea); «Buscar e instalar» es lo de su pestaña, y pregunta.
        CheckResults.Store => new(key, key, "Mirar la Microsoft Store", null, () => "", () => null, StoreUpdatesState.PeekAsync),

        StoreInstall => new(key, CheckResults.Store, "Actualizar las apps de la Microsoft Store", CheckLanes.Store, Online,
            () => "La Microsoft Store buscará actualizaciones de sus apps y las instalará. Las apps que tengas abiertas se " +
                  "actualizan al cerrarlas.\n\n¿Seguir?",
            async () =>
            {
                await StoreUpdatesState.Current.RequestAsync();
                return StoreUpdatesState.Current.HasResult && !StoreUpdatesState.Current.Succeeded ? StoreUpdatesState.Current.Result : "";
            },
            "La Store está buscando e instalando…"),

        "licencia" => new(key, key, "Comprobar la licencia de Windows", LicenseLane, () => "", () => null,
            async () =>
            {
                await ChecksState.Current.RefreshLiveAsync(key);
                return "";
            },
            Tracked: false),

        "espacio" or "antivirus" => new(key, key, key == "espacio" ? "Comprobar el espacio libre" : "Comprobar el antivirus", null,
            () => "", () => null,
            async () =>
            {
                await ChecksState.Current.RefreshLiveAsync(key);
                return "";
            }),

        _ => null,
    };

    /// <summary>Un portátil que va con batería (en un sobremesa, PowerLineStatus siempre dice que está enchufado).</summary>
    private static bool OnBattery() => SystemParameters.PowerLineStatus == PowerLineStatus.Offline;
}
