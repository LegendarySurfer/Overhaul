using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;

namespace Overhaul.Services.Updates;

/// <summary>Manual: se enseña, pero no se puede instalar desde Overhaul (el resultado dice por qué).</summary>
public enum UpdateItemState { Pending, Installed, NeedsReboot, Failed, Manual }

/// <summary>
/// Una actualización en la lista (de Windows o de una app), con su casilla y, tras instalar, su resultado.
/// Source es lo que representa: un WindowsUpdateInfo o un AppUpdateInfo.
/// </summary>
public sealed class UpdateItem(string title, string detail, object source, bool isChecked, Action selectionChanged) : INotifyPropertyChanged
{
    private bool _isChecked = isChecked;
    private UpdateItemState _state;
    private string _result = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public object Source { get; } = source;
    public string Title { get; } = title;

    /// <summary>Lo que lee el Narrador en la casilla: el título, o algo más completo si el título solo no se entiende.</summary>
    public string SpokenName
    {
        get => _spokenName ?? Title;
        init => _spokenName = value;
    }

    private readonly string? _spokenName;
    public string Detail { get; } = detail;

    /// <summary>Las ya instaladas no se pueden volver a marcar; las que han fallado, sí (para reintentar).</summary>
    public bool CanSelect => State is UpdateItemState.Pending or UpdateItemState.Failed;

    public bool IsChecked
    {
        get => _isChecked && CanSelect;
        set
        {
            if (CanSelect && Set(ref _isChecked, value)) selectionChanged();
        }
    }

    public UpdateItemState State
    {
        get => _state;
        set
        {
            if (!Set(ref _state, value)) return;
            Notify(nameof(CanSelect));
            Notify(nameof(IsChecked));
            selectionChanged();
        }
    }

    public string Result
    {
        get => _result;
        set
        {
            if (Set(ref _result, value)) Notify(nameof(HasResult));
        }
    }

    public bool HasResult => Result.Length > 0;

    private bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(name);
        return true;
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record UpdateGroup(string Name, string Description, IReadOnlyList<UpdateItem> Items)
{
    public string CountText => Items.Count == 1 ? "1 actualización" : $"{Items.Count} actualizaciones";
}

/// <summary>Estado de la sección Actualizar › Windows Update.</summary>
public sealed class UpdatesState : INotifyPropertyChanged
{
    public static UpdatesState Current { get; } = new();

    // Grupos en pantalla, en orden, y si sus actualizaciones salen marcadas de entrada.
    private static readonly (UpdateKind Kind, string Name, string Description, bool Checked)[] GroupInfo =
    [
        (UpdateKind.Quality, "Seguridad y calidad", "Las acumulativas y las de seguridad de Windows: las más importantes.", true),
        (UpdateKind.Defender, "Microsoft Defender", "Definiciones del antivirus de Windows.", true),
        (UpdateKind.Optional, "Opcionales", "Mejoras en prueba. Microsoft solo las recomienda si tienes algún problema con el equipo.", false),
        (UpdateKind.Upgrade, "Nueva versión de Windows", "Una actualización grande, como pasar de 24H2 a 25H2. Tarda bastante: mejor hacerla con calma.", false),
    ];

    private List<UpdateItem> _items = [];
    private bool _searching;
    private int _drivers;

    private UpdatesState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TaskManager.IsBusy) or nameof(TaskManager.IsIdleAndOnline) or nameof(TaskManager.RunningLanes)) NotifyAll();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<UpdateGroup> Groups { get; private set; } = [];
    public WindowsUpdateStatus? Status { get; private set; }
    public bool HasSearched { get; private set; }
    public string Error { get; private set; } = "";
    public bool HasError => Error.Length > 0;

    public bool HasUpdates => _items.Count > 0;
    /// <summary>Hasta la primera búsqueda sale «Buscar actualizaciones»; después, «Buscar otra vez».</summary>
    public bool NeedsSearch => !HasSearched;
    public bool IsUpToDate => HasSearched && _items.Count == 0 && !_searching;
    public bool RebootPending => Status?.RebootPending == true || _items.Any(i => i.State == UpdateItemState.NeedsReboot);
    public bool IsManaged => Status?.ManagedByOrganization == true;

    /// <summary>Windows 10 (compilaciones anteriores a la 22000) ya no recibe actualizaciones.</summary>
    public bool IsWindows10 => Environment.OSVersion.Version.Build < 22000;

    public int SelectedCount => _items.Count(i => i.IsChecked);
    public bool CanSearch => !_searching && TaskManager.Current.CanStartOnline(Checks.CheckLanes.WindowsUpdate);
    public bool CanInstall => SelectedCount > 0 && TaskManager.Current.IsIdleAndOnline;
    public string InstallText => SelectedCount > 0 ? $"Instalar {SelectedCount}" : "Instalar";

    public string SummaryText
    {
        get
        {
            if (_searching) return "Buscando actualizaciones… La primera vez puede tardar unos minutos.";
            if (!HasSearched) return "Pulsa «Buscar actualizaciones» para ver qué le falta a este equipo.";
            if (_items.Count == 0) return "Windows está al día: no hay actualizaciones pendientes.";
            var pending = _items.Count(i => i.CanSelect);
            if (pending == 0) return "Todas las actualizaciones encontradas están instaladas.";
            return $"{MachineInfo.Plural(pending, "actualización pendiente", "actualizaciones pendientes")} · {MachineInfo.Plural(SelectedCount, "marcada", "marcadas")}.";
        }
    }

    public string HistoryText
    {
        get
        {
            var parts = new List<string>();
            var search = Status?.LastSearch;
            if (search is { } searched) parts.Add($"Windows buscó por última vez el {searched:dd/MM/yyyy} a las {searched:HH:mm}");
            if (Status?.LastInstall is { } install)
            {
                // El mismo día no se repite la fecha: «buscó el 14/12/2026 a las 10:49 e instaló a las 10:51».
                parts.Add(search?.Date == install.Date ? $"instaló a las {install:HH:mm}" : $"instaló el {install:dd/MM/yyyy} a las {install:HH:mm}");
            }
            if (parts.Count == 0) return "";
            var text = string.Join(" e ", parts) + ".";
            return search is null ? MachineInfo.Capitalize(text) : text;
        }
    }

    public bool HasHistory => HistoryText.Length > 0;

    /// <summary>Los drivers no salen aquí sino en la pestaña Drivers, con la pieza a la que va cada uno: aquí solo se avisa.</summary>
    public bool HasDrivers => _drivers > 0;
    public string DriversText => _drivers == 1
        ? "Windows Update también tiene un driver para este equipo: se instala desde la pestaña Drivers, con la pieza a la que va."
        : $"Windows Update también tiene {_drivers} drivers para este equipo: se instalan desde la pestaña Drivers, con la pieza a la que va cada uno.";

    /// <summary>Lee el estado (reinicio pendiente, últimas búsquedas…) sin buscar nada. Se llama al abrir la sección.</summary>
    public async Task LoadStatusAsync()
    {
        Status = await Task.Run(WindowsUpdate.ReadStatus);
        NotifyAll();
    }

    public async Task SearchAsync()
    {
        // Antes de tocar nada: si ya está buscando, o choca con otra tarea, no se empieza (y no se borra lo que hay).
        if (!CanSearch) return;
        IReadOnlyList<WindowsUpdateInfo>? found = null;
        var error = "";
        _searching = true;
        Error = "";
        NotifyAll();

        var outcome = await TaskManager.Current.RunOnlineAsync("Buscar actualizaciones de Windows", context =>
        {
            try
            {
                found = WindowsUpdate.Search(context);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.Message;
                throw;
            }
            return Task.CompletedTask;
        }, lane: Checks.CheckLanes.WindowsUpdate);

        _searching = false;
        if (outcome == TaskOutcome.Completed && found is not null)
        {
            HasSearched = true;
            _drivers = found.Count(u => u.IsDriver);
            _items = found.Where(u => !u.IsDriver)
                .Select(u => new UpdateItem(u.Title, u.Detail, u, GroupInfo.First(g => g.Kind == u.Kind).Checked, SelectionChanged)).ToList();
            Groups = GroupInfo
                .Select(g => new UpdateGroup(g.Name, g.Description, _items.Where(i => ((WindowsUpdateInfo)i.Source).Kind == g.Kind).ToList()))
                .Where(g => g.Items.Count > 0)
                .ToList();
            Log.Info((_items.Count == 0
                ? "Windows está al día: no hay actualizaciones pendientes."
                : $"Windows Update: {string.Join(", ", Groups.Select(g => $"{g.Name.ToLowerInvariant()} ({g.Items.Count})"))}.")
                + (_drivers > 0 ? $" Drivers: {_drivers}, en la pestaña Drivers." : ""));
        }
        else if (outcome == TaskOutcome.Failed)
        {
            Error = error.Length > 0 ? error : "No se ha podido buscar actualizaciones. El detalle está en el registro.";
        }
        await LoadStatusAsync();
        if (outcome == TaskOutcome.Completed) RecordCheck();
    }

    /// <summary>Apunta para Inicio lo que queda pendiente (después de buscar o de instalar).</summary>
    private void RecordCheck()
    {
        if (!HasSearched) return;
        var pending = _items.Count(i => i.CanSelect);
        Checks.CheckResults.Record(Checks.CheckResults.WindowsUpdate,
            pending > 0 || RebootPending ? Checks.CheckStatus.Warning : Checks.CheckStatus.Good,
            pending > 0 ? $"{MachineInfo.Plural(pending, "actualización pendiente", "actualizaciones pendientes")}."
            : RebootPending ? "Falta reiniciar el equipo para terminar de instalar."
            : "Windows está al día.");
    }

    public async Task InstallAsync()
    {
        var selected = _items.Where(i => i.IsChecked).ToList();
        if (selected.Count == 0) return;

        var dispatcher = Application.Current.Dispatcher;
        var results = new List<UpdateInstallResult>();
        var error = "";
        foreach (var item in selected) item.Result = "";
        Error = "";
        NotifyAll();

        var name = selected.Count == 1 ? "Instalar 1 actualización de Windows" : $"Instalar {selected.Count} actualizaciones de Windows";
        var outcome = await TaskManager.Current.RunOnlineAsync(name, context =>
        {
            try
            {
                WindowsUpdate.Install(selected.Select(i => (WindowsUpdateInfo)i.Source).ToList(), context, result =>
                {
                    lock (results) results.Add(result);
                    dispatcher.Invoke(() => Apply(result));
                });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.Message;
                throw;
            }
            return Task.CompletedTask;
        });
        // Lo que impide instalar (Windows pide reiniciar antes, otra instalación que no acaba…) se ve también en pantalla.
        if (outcome == TaskOutcome.Failed) Error = InstallError(error);

        var installed = results.Count(r => r.Succeeded);
        var failed = results.Count(r => !r.Succeeded);
        if (results.Count > 0)
        {
            var summary = $"Windows Update: {MachineInfo.Plural(installed, "instalada", "instaladas")}" + (failed > 0 ? $", {failed} con error" : "");
            if (failed > 0) Log.Warning(summary + ".");
            else Log.Success(summary + ".");
        }
        await LoadStatusAsync();
        if (RebootPending) Log.Info("Hay que reiniciar el equipo para terminar de instalar. Después, vuelve a buscar actualizaciones.");
        if (results.Count > 0) RecordCheck();
    }

    private void Apply(UpdateInstallResult result)
    {
        if (_items.FirstOrDefault(i => ReferenceEquals(i.Source, result.Update)) is not { } item) return;
        item.State = !result.Succeeded ? UpdateItemState.Failed
            : result.RebootRequired ? UpdateItemState.NeedsReboot
            : UpdateItemState.Installed;
        item.Result = result.Message;
        NotifyAll();
    }

    /// <summary>El aviso en pantalla cuando la instalación no ha podido seguir (también lo usa la pestaña Drivers).</summary>
    internal static string InstallError(string error) => error.Length > 0
        ? $"No se ha podido instalar. {char.ToUpperInvariant(error[0])}{error[1..].TrimEnd('.')}."
        : "No se ha podido instalar. El detalle está en el registro.";

    private void SelectionChanged()
    {
        foreach (var name in new[] { nameof(SelectedCount), nameof(CanInstall), nameof(InstallText), nameof(SummaryText) })
        {
            Notify(name);
        }
    }

    private void NotifyAll() => Notify("");

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
