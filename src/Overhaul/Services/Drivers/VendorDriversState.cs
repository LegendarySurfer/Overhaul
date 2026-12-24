using System.ComponentModel;
using System.Runtime.CompilerServices;
using Overhaul.Services.Updates;

namespace Overhaul.Services.Drivers;

/// <summary>
/// Estado de la tarjeta «Gráfica y chipset» de Actualizar › Drivers: el último driver de la gráfica en la web de NVIDIA,
/// AMD o Intel y, en los equipos montados por piezas, el del chipset. Sale al leer los drivers del equipo (no al abrir la
/// pestaña) y solo busca en internet al pulsar su botón.
/// </summary>
public sealed class VendorDriversState : INotifyPropertyChanged
{
    public static VendorDriversState Current { get; } = new();

    private VendorHardware? _hardware;
    private bool _loading;
    private bool _searching;
    private bool _installing;
    private bool _searched;
    private bool _complete;
    private bool _rebootNeeded;
    private bool _isAdministrator;
    private List<UpdateItem> _items = [];
    private IReadOnlyList<string> _upToDate = [];

    private VendorDriversState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TaskManager.IsBusy) or nameof(TaskManager.IsIdleAndOnline)) NotifyAll();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsVisible => _hardware is { IsEmpty: false };

    /// <summary>«Gráfica de NVIDIA», «Gráfica de NVIDIA e Intel y chipset de AMD»…</summary>
    public string Title
    {
        get
        {
            if (_hardware is not { } hardware) return "";
            var vendors = hardware.Gpus.Select(g => g.Vendor).Distinct().ToList();
            var title = vendors.Count switch
            {
                0 => "",
                1 => $"Gráfica de {vendors[0]}",
                _ => $"Gráficas de {string.Join(", ", vendors.SkipLast(1))} {(vendors[^1] == "Intel" ? "e" : "y")} {vendors[^1]}",
            };
            if (!hardware.NeedsChipset) return title;
            if (vendors.Count == 0) return $"Chipset de {hardware.CpuVendor}";
            return vendors is [var only] && only == hardware.CpuVendor
                ? $"Gráfica y chipset de {only}"
                : $"{title} y chipset de {hardware.CpuVendor}";
        }
    }

    public string Intro => _hardware is { IsLaptop: true }
        ? "El driver más reciente, de la web de su fabricante. En un portátil suele ir mejor el del fabricante del equipo: estos salen sin marcar."
        : "El driver más reciente, de la web de su fabricante: suele ser más nuevo que el de Windows Update.";

    public IReadOnlyList<UpdateItem> Items => _items;
    public bool HasItems => _items.Count > 0;
    public IReadOnlyList<string> Notes { get; private set; } = [];
    public bool HasNotes => Notes.Count > 0;
    public string Error { get; private set; } = "";
    public bool HasError => Error.Length > 0;

    public int SelectedCount => _items.Count(i => i.IsChecked);
    private bool Busy => _searching || _installing;
    /// <summary>Hasta la primera búsqueda sale «Buscar»; después, «Buscar otra vez».</summary>
    public bool ShowSearch => !_searched;
    public bool ShowSearchAgain => _searched;
    public bool CanSearch => TaskManager.Current.IsIdleAndOnline && !Busy && !_loading;
    public bool ShowInstall => _items.Count > 0;

    // Los instaladores de drivers necesitan permisos de administrador: sin ellos, el botón no se activa y un aviso dice por qué.
    public bool CanInstall => _isAdministrator && SelectedCount > 0 && TaskManager.Current.IsIdleAndOnline && !Busy;
    public string InstallText => SelectedCount > 0 ? $"Instalar {SelectedCount}" : "Instalar";
    /// <summary>Al día, en verde: solo si se ha podido mirar todo y no hay nada nuevo.</summary>
    public bool IsUpToDate => _searched && _complete && _items.Count == 0 && !Busy && !HasError;

    public string SummaryText
    {
        get
        {
            if (_searching) return "Buscando en las webs de los fabricantes…";
            if (_installing) return "Instalando… No apagues el equipo.";
            if (!_searched) return "Pulsa «Buscar» para ver si hay un driver más nuevo en su web.";
            if (_items.Count == 0)
            {
                var upToDate = string.Join(" ", _upToDate);
                return _complete ? (upToDate.Length > 0 ? upToDate : "No hay nada más nuevo en sus webs.")
                    : $"{(upToDate.Length > 0 ? upToDate + " " : "")}No se ha podido mirar todo: mira los avisos.";
            }
            var pending = _items.Count(i => i.CanSelect);
            if (pending == 0)
            {
                return _items.Any(i => i.State == UpdateItemState.Manual) ? "Termina en la ventana de su instalador y pulsa «Buscar otra vez»."
                    : _rebootNeeded ? "Instalado: falta reiniciar el equipo para terminar."
                    : "Todo instalado.";
            }
            return $"{MachineInfo.Plural(pending, "actualización", "actualizaciones")} · {MachineInfo.Plural(SelectedCount, "marcada", "marcadas")}." +
                   (_rebootNeeded ? " Falta reiniciar el equipo para terminar lo instalado." : "");
        }
    }

    /// <summary>Mira qué gráficas y procesador tiene el equipo (rápido y sin internet), al leer sus drivers.</summary>
    public async Task LoadAsync()
    {
        if (_hardware is not null || _loading) return;
        _loading = true;
        try
        {
            _isAdministrator = Elevation.IsAdministrator();
            _hardware = await Task.Run(VendorDrivers.Detect);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning($"No se ha podido ver de quién son la gráfica y el procesador: {ex.Message}");
        }
        finally
        {
            _loading = false;
        }
        Notes = BaseNotes();
        NotifyAll();
    }

    public async Task SearchAsync()
    {
        if (_hardware is not { } hardware) return;
        VendorSearch? found = null;
        var error = "";
        _searching = true;
        Error = "";
        NotifyAll();

        var outcome = await TaskManager.Current.RunOnlineAsync("Buscar drivers de la gráfica y el chipset", async context =>
        {
            try
            {
                found = await VendorDrivers.SearchAsync(hardware, context);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.Message;
                throw;
            }
        });

        _searching = false;
        if (outcome == TaskOutcome.Completed && found is not null)
        {
            _searched = true;
            _complete = found.Complete;
            _rebootNeeded = false;
            _upToDate = found.UpToDate;
            _items = found.Offers.Select(NewItem).ToList();
            Notes = BaseNotes().Concat(found.Notes).ToList();
            Log.Info(found.Offers.Count == 0
                ? "Gráfica y chipset: no hay nada más nuevo en las webs de sus fabricantes."
                : $"Gráfica y chipset: {string.Join(", ", found.Offers.Select(o => o.Name))}.");
        }
        else if (outcome == TaskOutcome.Failed)
        {
            Error = error.Length > 0 ? $"No se ha podido buscar: {error.TrimEnd('.')}." : "No se ha podido buscar. El detalle está en el registro.";
        }
        NotifyAll();
    }

    public async Task InstallAsync()
    {
        var selected = _items.Where(i => i.IsChecked).ToList();
        if (selected.Count == 0) return;
        foreach (var item in selected) item.Result = "";
        var error = "";
        _installing = true;
        Error = "";
        NotifyAll();

        var name = selected.Count == 1 ? $"Instalar {((VendorDriver)selected[0].Source).Name}" : $"Instalar {selected.Count} drivers";
        var outcome = await TaskManager.Current.RunOnlineAsync(name, async context =>
        {
            try
            {
                // Uno detrás de otro: dos instaladores de drivers a la vez se estorban. Si uno falla, se apunta en su fila y
                // se sigue con los demás.
                for (var i = 0; i < selected.Count; i++)
                {
                    context.Token.ThrowIfCancellationRequested();
                    var item = selected[i];
                    var driver = (VendorDriver)item.Source;
                    UpdateItemState state;
                    string message;
                    try
                    {
                        (state, message) = await VendorDrivers.InstallAsync(driver, context, i * 100.0 / selected.Count, 100.0 / selected.Count);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.Error($"{driver.Name}: no se ha podido instalar: {ex.Message}");
                        (state, message) = (UpdateItemState.Failed, MachineInfo.Capitalize(ex.Message.TrimEnd('.')) + ".");
                    }
                    await System.Windows.Application.Current.Dispatcher.InvokeAsync(() => Apply(item, state, message));
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.Message;
                throw;
            }
        });

        _installing = false;
        if (outcome == TaskOutcome.Failed)
        {
            Error = error.Length > 0 ? $"No se ha podido instalar: {error.TrimEnd('.')}." : "No se ha podido instalar. El detalle está en el registro.";
            Log.Error($"Gráfica y chipset: {Error}");
        }
        if (_rebootNeeded) Log.Info("Hay que reiniciar el equipo para terminar de instalar los drivers de la gráfica y el chipset.");
        NotifyAll();
    }

    private void Apply(UpdateItem item, UpdateItemState state, string message)
    {
        item.State = state;
        item.Result = message;
        if (state == UpdateItemState.NeedsReboot) _rebootNeeded = true;
        NotifyAll();
    }

    private UpdateItem NewItem(VendorDriver driver)
    {
        var version = driver.Latest.Length == 0 ? ""
            : driver.Installed.Length > 0 ? $"versión {driver.Installed} → {driver.Latest}"
            : driver.Kind == VendorDriverKind.AmdGraphics ? "no se sabe qué versión tiene" : "";
        var detail = MachineInfo.JoinParts(
            driver.Component,
            version,
            driver.Date is { } date ? $"del {date.ToString("dd/MM/yyyy", MachineInfo.Spanish)}" : "",
            driver.Size.Length > 0 ? driver.Size.Replace('.', ',') : "",
            driver.Note);
        return new UpdateItem(driver.Name, detail, driver, driver.Recommended, SelectionChanged)
        {
            SpokenName = $"{driver.Name} para {driver.Component}",
        };
    }

    private IReadOnlyList<string> BaseNotes() => _isAdministrator || _hardware is null
        ? []
        : ["Para instalar drivers hacen falta permisos de administrador: abre Overhaul como administrador."];

    private void SelectionChanged()
    {
        foreach (var name in new[] { nameof(SelectedCount), nameof(CanInstall), nameof(InstallText), nameof(SummaryText) }) Notify(name);
    }

    private void NotifyAll() => Notify("");

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
