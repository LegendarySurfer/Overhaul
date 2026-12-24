using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Threading;

namespace Overhaul.Services;

public enum TaskOutcome { Completed, Cancelled, Failed, Rejected }

public sealed record TaskProgress(string Status, double? Percent);

/// <summary>Lo que recibe una tarea: el token de cancelación y la forma de informar del progreso.</summary>
public sealed class TaskContext(CancellationToken token, IProgress<TaskProgress> progress)
{
    public CancellationToken Token { get; } = token;

    /// <summary>Informa del progreso. Sin porcentaje, la barra se muestra en modo indeterminado.</summary>
    public void Report(string status, double? percent = null) => progress.Report(new TaskProgress(status, percent));
}

/// <summary>Una tarea en marcha, con su progreso y su cancelación (una fila de la barra inferior).</summary>
public sealed class RunningTask : INotifyPropertyChanged, IDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private string _status = "";
    private double _percent;
    private bool _isIndeterminate = true;
    private bool _isCancelling;
    private bool _finished;
    private string _elapsedText = "";

    internal RunningTask(string name, TaskLane lane, bool cancellable)
    {
        Name = name;
        Lane = lane;
        IsCancellable = cancellable;
        StartedAt = DateTime.Now;
        _elapsedText = Elapsed();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get; }
    public TaskLane Lane { get; }
    public bool IsCancellable { get; }
    public DateTime StartedAt { get; }
    internal CancellationToken Token => _cancellation.Token;

    public string Status
    {
        get => _status;
        private set { if (Set(ref _status, value)) Notify(nameof(Summary)); }
    }

    public double Percent
    {
        get => _percent;
        private set { if (Set(ref _percent, value)) Notify(nameof(PercentText)); }
    }

    public bool IsIndeterminate
    {
        get => _isIndeterminate;
        private set { if (Set(ref _isIndeterminate, value)) Notify(nameof(PercentText)); }
    }

    public string PercentText => IsIndeterminate ? "" : Percent.ToString("0", CultureInfo.InvariantCulture) + " %";

    public bool IsCancelling
    {
        get => _isCancelling;
        private set { if (Set(ref _isCancelling, value)) Notify(nameof(CanCancel)); }
    }

    public bool CanCancel => IsCancellable && !IsCancelling;

    public string ElapsedText
    {
        get => _elapsedText;
        private set => Set(ref _elapsedText, value);
    }

    /// <summary>«Tarea · estado».</summary>
    public string Summary => Status.Length > 0 ? $"{Name} · {Status}" : Name;

    /// <summary>Pide a la tarea que se detenga (si se puede cancelar).</summary>
    public void Cancel()
    {
        if (!CanCancel || _finished) return;
        IsCancelling = true;
        Status = "Cancelando…";
        Log.Warning($"Cancelando «{Name}»…");
        _cancellation.Cancel();
    }

    internal void Apply(TaskProgress progress)
    {
        if (_finished || IsCancelling) return; // Avisos que llegan tarde, cuando la tarea ya ha terminado.
        Status = progress.Status;
        IsIndeterminate = progress.Percent is null;
        Percent = Math.Clamp(progress.Percent ?? 0, 0, 100);
    }

    internal void Tick() => ElapsedText = Elapsed();

    internal void Finish() => _finished = true;

    internal string Elapsed()
    {
        var elapsed = DateTime.Now - StartedAt;
        return elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss") : elapsed.ToString(@"mm\:ss");
    }

    public void Dispose() => _cancellation.Dispose();

    private bool Set<T>(ref T field, T value, [CallerMemberName] string propertyName = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(propertyName);
        return true;
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Ejecuta las tareas largas en segundo plano y publica su estado para la barra inferior. Lo de siempre va de una en una
/// (<see cref="TaskLane.Exclusive"/>); las comprobaciones de Inicio pueden ir varias a la vez si sus carriles no chocan
/// (ver TaskLane). IsBusy e IsIdle siguen queriendo decir «hay alguna tarea» y «no hay ninguna»: con ellos se activan los
/// botones de todo lo demás (también reiniciar, cerrar y expulsar o actualizar Overhaul).
/// RunAsync, Cancel y lo demás se llaman desde el hilo de la interfaz; la tarea en sí corre en otro hilo.
/// </summary>
public sealed class TaskManager : INotifyPropertyChanged
{
    private const string IdleText = "Sin tareas en curso";

    public static TaskManager Current { get; } = new();

    private TaskCompletionSource? _idle;
    private DispatcherTimer? _clock;
    private RunningTask? _primary;
    private bool _frozen;

    private TaskManager()
    {
        NetworkStatus.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NetworkStatus.HasInternet)) Notify(nameof(IsIdleAndOnline));
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Las tareas en marcha, de la más antigua a la más nueva.</summary>
    public ObservableCollection<RunningTask> Running { get; } = [];

    /// <summary>
    /// Los carriles de las tareas en marcha. Avisa (PropertyChanged) cada vez que empieza o termina una tarea, aunque
    /// IsBusy no cambie: lo escuchan los botones que dependen de CanStart.
    /// </summary>
    public IReadOnlyList<TaskLane> RunningLanes { get; private set; } = [];

    public bool IsBusy => Running.Count > 0;

    public bool IsIdle => !IsBusy;

    /// <summary>Para los botones de lo que necesita internet: no hay ninguna tarea en curso y hay conexión.</summary>
    public bool IsIdleAndOnline => IsIdle && NetworkStatus.Current.HasInternet;

    /// <summary>Hay en marcha una tarea de las de siempre (no una comprobación de Inicio).</summary>
    public bool HasExclusive => Running.Any(t => t.Lane == TaskLane.Exclusive);

    /// <summary>
    /// Hay en marcha una tarea que va sola (una de las de siempre o el chequeo del equipo): mientras, no se buscan USB ni
    /// lectores (una de las de siempre puede estar escribiendo en ellos; el chequeo está midiendo).
    /// </summary>
    public bool HasSolo => Running.Any(t => t.Lane.Uses == TaskUses.All);

    /// <summary>Para los botones de buscar USB y lectores: no hay ninguna tarea que vaya sola.</summary>
    public bool CanLookForDevices => !HasSolo;

    /// <summary>Más de una tarea a la vez: la barra inferior enseña el botón con la lista.</summary>
    public bool HasSeveral => Running.Count > 1;

    public int Count => Running.Count;

    /// <summary>Si puede empezar ya una tarea de ese carril (no choca con ninguna en marcha y Overhaul no se está cerrando).</summary>
    public bool CanStart(TaskLane lane) => !_frozen && !Running.Any(t => t.Lane.ConflictsWith(lane));

    /// <summary>Como CanStart, para lo que necesita internet.</summary>
    public bool CanStartOnline(TaskLane lane) => CanStart(lane) && NetworkStatus.Current.HasInternet;

    /// <summary>La tarea en marcha que no deja empezar una de ese carril (null si ninguna).</summary>
    public RunningTask? Blocker(TaskLane lane) => Running.FirstOrDefault(t => t.Lane.ConflictsWith(lane));

    /// <summary>La tarea en marcha de ese carril (una comprobación concreta), o null.</summary>
    public RunningTask? RunningIn(TaskLane lane) => Running.FirstOrDefault(t => t.Lane == lane);

    // Lo de la tarea más antigua, para la barra inferior y lo que solo espera una.

    public string Title => _primary?.Name ?? "";
    public string Status => _primary?.Status ?? "";
    public double Percent => _primary?.Percent ?? 0;
    public bool IsIndeterminate => _primary?.IsIndeterminate ?? false;
    public string PercentText => _primary?.PercentText ?? "";
    public string ElapsedText => _primary?.ElapsedText ?? "";
    public bool IsCancellable => _primary?.IsCancellable ?? false;
    public bool IsCancelling => _primary?.IsCancelling ?? false;

    /// <summary>Con una sola tarea, el botón Cancelar de la barra; con varias, cada una tiene el suyo en la lista.</summary>
    public bool CanCancel => Running.Count == 1 && _primary!.CanCancel;

    public bool ShowSingleCancel => Running.Count == 1;

    /// <summary>Texto de la barra inferior: «Tarea · estado», «Tarea · estado · y 2 más» o «Sin tareas en curso».</summary>
    public string Summary => _primary is not { } primary ? IdleText
        : Running.Count == 1 ? primary.Summary
        : $"{primary.Summary} · y {MachineInfo.Plural(Running.Count - 1, "tarea más", "tareas más")}";

    public string SeveralText => $"{Running.Count} tareas";

    /// <summary>
    /// Ejecuta una tarea en segundo plano. Si choca con otra en curso (todo choca con las de siempre), no la lanza y
    /// devuelve Rejected. Los errores y la cancelación quedan registrados; quien llama solo decide qué hacer con el resultado.
    /// </summary>
    public Task<TaskOutcome> RunAsync(string name, Func<TaskContext, Task> work, bool cancellable = true, TaskLane? lane = null) =>
        RunCoreAsync(name, work, cancellable, needsInternet: false, lane ?? TaskLane.Exclusive);

    /// <summary>Como RunAsync, para lo que necesita internet: si no hay conexión, no la lanza y devuelve Rejected.</summary>
    public Task<TaskOutcome> RunOnlineAsync(string name, Func<TaskContext, Task> work, bool cancellable = true, TaskLane? lane = null) =>
        RunCoreAsync(name, work, cancellable, needsInternet: true, lane ?? TaskLane.Exclusive);

    private async Task<TaskOutcome> RunCoreAsync(string name, Func<TaskContext, Task> work, bool cancellable, bool needsInternet, TaskLane lane)
    {
        if (_frozen)
        {
            Log.Warning($"No se puede iniciar «{name}»: Overhaul se está cerrando.");
            return TaskOutcome.Rejected;
        }
        if (Blocker(lane) is { } blocker)
        {
            Log.Warning($"No se puede iniciar «{name}»: ya está en curso «{blocker.Name}».");
            return TaskOutcome.Rejected;
        }
        if (needsInternet && !NetworkStatus.Current.HasInternet)
        {
            Log.Warning($"No se puede iniciar «{name}»: {NetworkStatus.Current.Detail}");
            return TaskOutcome.Rejected;
        }

        using var task = new RunningTask(name, lane, cancellable);
        var progress = new Progress<TaskProgress>(task.Apply); // Se crea aquí para que informe en el hilo de la interfaz.
        Add(task);
        Log.Info($"Iniciando «{name}».");

        try
        {
            var context = new TaskContext(task.Token, progress);
            await Task.Run(() => work(context), task.Token);
            Log.Success($"Tarea «{name}» completada en {task.Elapsed()}.");
            return TaskOutcome.Completed;
        }
        catch (OperationCanceledException) when (task.Token.IsCancellationRequested)
        {
            Log.Warning($"Tarea «{name}» cancelada tras {task.Elapsed()}.");
            return TaskOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            Log.Error($"«{name}» ha fallado", ex);
            return TaskOutcome.Failed;
        }
        finally
        {
            task.Finish();
            Remove(task);
        }
    }

    /// <summary>Pide a la tarea en curso que se detenga (con una sola tarea: es el botón Cancelar de la barra).</summary>
    public void Cancel()
    {
        if (Running.Count == 1) Running[0].Cancel();
    }

    /// <summary>Pide a todas las tareas que se pueden cancelar que se detengan (al cerrar Overhaul).</summary>
    public void CancelAll()
    {
        foreach (var task in Running.ToList()) task.Cancel();
    }

    /// <summary>
    /// Desde aquí no empieza ninguna tarea más: para cerrar Overhaul sin que una comprobación en cola arranque entre medias.
    /// </summary>
    public void Freeze()
    {
        _frozen = true;
        Notify(nameof(RunningLanes));
    }

    /// <summary>Al final no se cierra (no se ha podido): las tareas vuelven a poder empezar.</summary>
    public void Unfreeze()
    {
        _frozen = false;
        Notify(nameof(RunningLanes));
    }

    public bool IsFrozen => _frozen;

    /// <summary>Se completa cuando no queda ninguna tarea en curso.</summary>
    public Task WhenIdleAsync() => IsBusy && _idle is { } idle ? idle.Task : Task.CompletedTask;

    private void Add(RunningTask task)
    {
        var wasBusy = IsBusy;
        Running.Add(task);
        if (!wasBusy)
        {
            // Uno nuevo solo si el anterior ya se completó: si alguien lanzara una tarea dentro del aviso de que ha acabado
            // la última, quien espera seguiría esperando a esta (y no a un TaskCompletionSource que ya nadie completa).
            if (_idle is null || _idle.Task.IsCompleted) _idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _clock ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _clock.Tick -= Clock_Tick;
            _clock.Tick += Clock_Tick;
            _clock.Start();
        }
        Changed(wasBusy);
    }

    private void Remove(RunningTask task)
    {
        var wasBusy = IsBusy;
        Running.Remove(task);
        if (!IsBusy) _clock?.Stop();
        Changed(wasBusy);
        // Al final: quien espera (cerrar Overhaul, Liberar espacio) sigue cuando todo lo de arriba ya está al día.
        if (!IsBusy) _idle?.TrySetResult();
    }

    /// <summary>Después de que empiece o termine una tarea: la tarea principal y los avisos a la interfaz.</summary>
    private void Changed(bool wasBusy)
    {
        var primary = Running.Count > 0 ? Running[0] : null;
        if (primary != _primary)
        {
            if (_primary is not null) _primary.PropertyChanged -= Primary_PropertyChanged;
            _primary = primary;
            if (_primary is not null) _primary.PropertyChanged += Primary_PropertyChanged;
        }
        RunningLanes = Running.Select(t => t.Lane).ToList();
        if (wasBusy != IsBusy) Notify(nameof(IsBusy), nameof(IsIdle), nameof(IsIdleAndOnline));
        Notify(nameof(RunningLanes), nameof(HasExclusive), nameof(HasSolo), nameof(CanLookForDevices), nameof(HasSeveral), nameof(Count), nameof(SeveralText), nameof(ShowSingleCancel),
            nameof(Title), nameof(Status), nameof(Percent), nameof(IsIndeterminate), nameof(PercentText), nameof(ElapsedText),
            nameof(IsCancellable), nameof(IsCancelling), nameof(CanCancel), nameof(Summary));
    }

    private void Primary_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(RunningTask.Status):
                Notify(nameof(Status), nameof(Summary));
                break;
            case nameof(RunningTask.Percent):
            case nameof(RunningTask.IsIndeterminate):
                Notify(nameof(Percent), nameof(IsIndeterminate), nameof(PercentText));
                break;
            case nameof(RunningTask.IsCancelling):
                Notify(nameof(IsCancelling), nameof(CanCancel));
                break;
            case nameof(RunningTask.ElapsedText):
                Notify(nameof(ElapsedText));
                break;
        }
    }

    private void Clock_Tick(object? sender, EventArgs e)
    {
        foreach (var task in Running) task.Tick();
    }

    private void Notify(params string[] propertyNames)
    {
        foreach (var name in propertyNames) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
