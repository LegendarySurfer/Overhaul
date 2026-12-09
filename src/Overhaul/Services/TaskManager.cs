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

/// <summary>
/// Ejecuta las tareas largas en segundo plano, de una en una, y publica su estado para la barra inferior.
/// RunAsync y Cancel se llaman desde el hilo de la interfaz; la tarea en sí corre en otro hilo.
/// </summary>
public sealed class TaskManager : INotifyPropertyChanged
{
    private const string IdleText = "Sin tareas en curso";

    public static TaskManager Current { get; } = new();

    private CancellationTokenSource? _cancellation;
    private TaskCompletionSource? _idle;
    private DispatcherTimer? _clock;
    private DateTime _startedAt;

    private bool _isBusy;
    private bool _isCancellable;
    private bool _isCancelling;
    private string _title = "";
    private string _status = "";
    private double _percent;
    private bool _isIndeterminate;
    private string _elapsedText = "";

    private TaskManager()
    {
        NetworkStatus.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NetworkStatus.HasInternet)) Notify(nameof(IsIdleAndOnline));
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value)) Notify(nameof(IsIdle), nameof(IsIdleAndOnline), nameof(Summary), nameof(CanCancel), nameof(PercentText));
        }
    }

    public bool IsIdle => !IsBusy;

    /// <summary>Para los botones de lo que necesita internet: no hay ninguna tarea en curso y hay conexión.</summary>
    public bool IsIdleAndOnline => IsIdle && NetworkStatus.Current.HasInternet;

    public bool IsCancellable
    {
        get => _isCancellable;
        private set { if (Set(ref _isCancellable, value)) Notify(nameof(CanCancel)); }
    }

    public bool IsCancelling
    {
        get => _isCancelling;
        private set { if (Set(ref _isCancelling, value)) Notify(nameof(CanCancel)); }
    }

    public bool CanCancel => IsBusy && IsCancellable && !IsCancelling;

    public string Title
    {
        get => _title;
        private set { if (Set(ref _title, value)) Notify(nameof(Summary)); }
    }

    public string Status
    {
        get => _status;
        private set { if (Set(ref _status, value)) Notify(nameof(Summary)); }
    }

    /// <summary>Texto de la barra inferior: «Tarea · estado», o «Sin tareas en curso».</summary>
    public string Summary => !IsBusy ? IdleText : Status.Length > 0 ? $"{Title} · {Status}" : Title;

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

    public string PercentText => IsBusy && !IsIndeterminate ? Percent.ToString("0", CultureInfo.InvariantCulture) + " %" : "";

    public string ElapsedText
    {
        get => _elapsedText;
        private set => Set(ref _elapsedText, value);
    }

    /// <summary>
    /// Ejecuta una tarea en segundo plano. Si ya hay otra en curso, no la lanza y devuelve Rejected.
    /// Los errores y la cancelación quedan registrados; quien llama solo decide qué hacer con el resultado.
    /// </summary>
    public Task<TaskOutcome> RunAsync(string name, Func<TaskContext, Task> work, bool cancellable = true) =>
        RunCoreAsync(name, work, cancellable, needsInternet: false);

    /// <summary>Como RunAsync, para lo que necesita internet: si no hay conexión, no la lanza y devuelve Rejected.</summary>
    public Task<TaskOutcome> RunOnlineAsync(string name, Func<TaskContext, Task> work, bool cancellable = true) =>
        RunCoreAsync(name, work, cancellable, needsInternet: true);

    private async Task<TaskOutcome> RunCoreAsync(string name, Func<TaskContext, Task> work, bool cancellable, bool needsInternet)
    {
        if (IsBusy)
        {
            Log.Warning($"No se puede iniciar «{name}»: ya está en curso «{Title}».");
            return TaskOutcome.Rejected;
        }
        if (needsInternet && !NetworkStatus.Current.HasInternet)
        {
            Log.Warning($"No se puede iniciar «{name}»: {NetworkStatus.Current.Detail}");
            return TaskOutcome.Rejected;
        }

        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        _idle = new TaskCompletionSource();
        var progress = new Progress<TaskProgress>(Apply); // Se crea aquí para que informe en el hilo de la interfaz.
        Begin(name, cancellable);
        Log.Info($"Iniciando «{name}».");

        try
        {
            var context = new TaskContext(cancellation.Token, progress);
            await Task.Run(() => work(context), cancellation.Token);
            Log.Success($"«{name}» completada en {FormatElapsed()}.");
            return TaskOutcome.Completed;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Log.Warning($"«{name}» cancelada tras {FormatElapsed()}.");
            return TaskOutcome.Cancelled;
        }
        catch (Exception ex)
        {
            Log.Error($"«{name}» ha fallado", ex);
            return TaskOutcome.Failed;
        }
        finally
        {
            _cancellation = null;
            End();
            _idle.TrySetResult();
        }
    }

    /// <summary>Pide a la tarea en curso que se detenga (si se puede cancelar).</summary>
    public void Cancel()
    {
        if (!CanCancel || _cancellation is null) return;
        IsCancelling = true;
        Status = "Cancelando…";
        Log.Warning($"Cancelando «{Title}»…");
        _cancellation.Cancel();
    }

    /// <summary>Se completa cuando no queda ninguna tarea en curso.</summary>
    public Task WhenIdleAsync() => _idle?.Task ?? Task.CompletedTask;

    private void Apply(TaskProgress progress)
    {
        if (!IsBusy || IsCancelling) return; // Avisos que llegan tarde, cuando la tarea ya ha terminado.
        Status = progress.Status;
        IsIndeterminate = progress.Percent is null;
        Percent = Math.Clamp(progress.Percent ?? 0, 0, 100);
    }

    private void Begin(string name, bool cancellable)
    {
        _startedAt = DateTime.Now;
        Title = name;
        Status = "";
        Percent = 0;
        IsIndeterminate = true;
        IsCancellable = cancellable;
        IsCancelling = false;
        ElapsedText = FormatElapsed();
        IsBusy = true;

        _clock ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick -= Clock_Tick;
        _clock.Tick += Clock_Tick;
        _clock.Start();
    }

    private void End()
    {
        _clock?.Stop();
        IsBusy = false;
        IsCancelling = false;
        Title = "";
        Status = "";
        Percent = 0;
        IsIndeterminate = false;
        ElapsedText = "";
    }

    private void Clock_Tick(object? sender, EventArgs e) => ElapsedText = FormatElapsed();

    private string FormatElapsed()
    {
        var elapsed = DateTime.Now - _startedAt;
        return elapsed.TotalHours >= 1 ? elapsed.ToString(@"h\:mm\:ss") : elapsed.ToString(@"mm\:ss");
    }

    /// <summary>Cambia el valor y avisa a la interfaz. Devuelve true si ha cambiado.</summary>
    private bool Set<T>(ref T field, T value, [CallerMemberName] string propertyName = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(propertyName);
        return true;
    }

    private void Notify(params string[] propertyNames)
    {
        foreach (var name in propertyNames) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
