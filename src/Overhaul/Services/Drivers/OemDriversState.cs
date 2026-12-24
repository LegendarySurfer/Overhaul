using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Overhaul.Services.Updates;

namespace Overhaul.Services.Drivers;

/// <summary>Un apartado de la lista del fabricante: drivers, BIOS y firmware, programas…</summary>
public sealed record OemGroup(string Name, IReadOnlyList<UpdateItem> Items);

/// <summary>
/// Estado de la tarjeta «Drivers de HP / Dell / Lenovo» de Actualizar › Drivers: lo que tiene la herramienta oficial del
/// fabricante para este equipo (drivers, BIOS, firmware y sus programas), para instalarlo desde aquí. Solo se muestra en
/// los equipos de esas marcas; en sus gamas domésticas dice qué herramienta usar.
/// </summary>
public sealed class OemDriversState : INotifyPropertyChanged
{
    public static OemDriversState Current { get; } = new();

    private OemMachine? _machine;
    private bool _loading;
    private bool _searching;
    private bool _installing;
    private bool _searched;
    private bool _rebootNeeded;
    private string _unsupported = "";
    private List<UpdateItem> _items = [];
    private bool _syncing;
    private bool _isAdministrator;

    private OemDriversState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TaskManager.IsBusy) or nameof(TaskManager.IsIdleAndOnline) or nameof(TaskManager.RunningLanes)) NotifyAll();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private IOemTool? Tool => _machine?.Tool;
    public string Brand => _machine?.Brand ?? "";

    public bool IsVisible => Brand.Length > 0;
    public string Title => $"Drivers de {Brand}";
    public string ToolText => Tool is { } tool ? $"Con {tool.Name}, {tool.Description}." : "";
    public bool HasToolText => ToolText.Length > 0;

    /// <summary>Por qué no se puede usar la herramienta del fabricante en este equipo (gama doméstica, modelo que no tiene…).</summary>
    public string Unsupported => _unsupported.Length > 0 ? _unsupported : _machine?.Unsupported ?? "";
    private bool CanUseTool => Tool is not null && Unsupported.Length == 0;

    public IReadOnlyList<OemGroup> Groups { get; private set; } = [];
    public bool HasGroups => Groups.Count > 0;
    public IReadOnlyList<string> Notes { get; private set; } = [];
    public bool HasNotes => Notes.Count > 0;
    public string Error { get; private set; } = "";
    public bool HasError => Error.Length > 0;

    public int SelectedCount => _items.Count(i => i.IsChecked);
    private bool Busy => _searching || _installing;

    /// <summary>Hasta la primera búsqueda sale «Buscar»; después, «Buscar otra vez».</summary>
    public bool ShowSearch => CanUseTool && Tool!.ListsUpdates && !_searched;
    public bool ShowSearchAgain => CanUseTool && Tool!.ListsUpdates && _searched;
    // Las tres herramientas necesitan permisos de administrador: sin ellos, los botones no se activan y un aviso dice por qué.
    public bool CanSearch => CanUseTool && _isAdministrator && !Busy && TaskManager.Current.CanStartOnline(Checks.CheckLanes.OemDrivers);

    /// <summary>
    /// Si se puede buscar desde Inicio: solo con las herramientas que hacen lista (Lenovo System Update no la hace: instala
    /// directamente, así que desde Inicio solo se va a la pestaña).
    /// </summary>
    public bool CanSearchFromHome => CanUseTool && Tool!.ListsUpdates;

    /// <summary>Por qué no se puede buscar ahora mismo (sin contar otras tareas ni la conexión); vacío si se puede.</summary>
    public string CannotSearch => !CanUseTool ? Unsupported : !_isAdministrator ? "Hace falta abrir Overhaul como administrador." : "";

    /// <summary>Lo que hay que instalar o descargar antes de la primera búsqueda (para pedir permiso desde Inicio), o null.</summary>
    public string? SetupNeeded => Tool?.SetupNeeded;

    public bool IsSearching => _searching;
    public bool ShowInstall => CanUseTool && _items.Count > 0;
    public bool CanInstall => CanUseTool && _isAdministrator && SelectedCount > 0 && TaskManager.Current.IsIdleAndOnline && !Busy;
    public string InstallText => SelectedCount > 0 && Tool is { ListsUpdates: true } ? $"Instalar {SelectedCount}" : "Instalar";

    public bool IsUpToDate => _searched && _items.Count == 0 && !Busy && !HasError && Unsupported.Length == 0;

    public string SummaryText
    {
        get
        {
            if (_machine is null) return "";
            if (Unsupported.Length > 0) return Unsupported;
            if (Tool is not { } tool) return "";
            if (_searching) return $"Buscando con {tool.Name}… Puede tardar unos minutos.";
            if (_installing) return $"Instalando con {tool.Name}… No apagues el equipo.";
            if (!tool.ListsUpdates)
            {
                return _items.Any(i => !i.CanSelect) && _items.All(i => !i.IsChecked)
                    ? _rebootNeeded ? "Hecho: falta reiniciar el equipo para terminar." : "Hecho."
                    : tool.Intro;
            }
            if (!_searched) return tool.Intro;
            if (_items.Count == 0) return $"{Brand} no tiene nada nuevo para este equipo.";
            var pending = _items.Count(i => i.CanSelect);
            if (pending == 0) return _rebootNeeded ? "Instalado: falta reiniciar el equipo para terminar." : "Todo lo de " + Brand + " está instalado.";
            return $"{MachineInfo.Plural(pending, "actualización", "actualizaciones")} de {Brand} · {MachineInfo.Plural(SelectedCount, "marcada", "marcadas")}." +
                   (_rebootNeeded ? " Falta reiniciar el equipo para terminar lo instalado." : "");
        }
    }

    /// <summary>Mira la marca y el modelo la primera vez que se abre la pestaña (es rápido y no cambia nada).</summary>
    public async Task LoadAsync()
    {
        if (_machine is not null || _loading) return;
        _loading = true;
        try
        {
            _isAdministrator = Elevation.IsAdministrator();
            _machine = await Task.Run(OemDrivers.Detect);
#if DEBUG
            if (Tool is SimulatedOemTool) _isAdministrator = true; // No ejecuta nada.
#endif
        }
        finally
        {
            _loading = false;
        }
        if (Tool is { ListsUpdates: false } tool) Build(tool.Choices);
        Notes = BaseNotes();
        NotifyAll();
    }

    /// <summary>Busca con la herramienta del fabricante. updateTool: false desde Inicio (no descarga una versión nueva sin preguntar).</summary>
    public async Task SearchAsync(bool updateTool = true)
    {
        // Antes de tocar nada: si ya está buscando, o choca con otra tarea, no se empieza (y no se borra lo que hay).
        if (Tool is not { } tool || !CanSearch) return;
        IReadOnlyList<OemUpdate>? found = null;
        var error = "";
        var unsupported = "";
        _searching = true;
        Error = "";
        Notes = BaseNotes();
        NotifyAll();

        var outcome = await TaskManager.Current.RunOnlineAsync($"Buscar drivers de {Brand}", async context =>
        {
            try
            {
                found = await tool.ScanAsync(context, updateTool);
            }
            catch (OemUnsupportedException ex)
            {
                unsupported = ex.Message;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.Message;
                throw;
            }
        }, lane: Checks.CheckLanes.OemDrivers);

        _searching = false;
        if (unsupported.Length > 0)
        {
            _unsupported = unsupported;
            Log.Info(unsupported);
        }
        else if (outcome == TaskOutcome.Completed && found is not null)
        {
            _searched = true;
            _rebootNeeded = false;
            Build(found);
            Log.Info(found.Count == 0
                ? $"{tool.Name}: {Brand} no tiene nada nuevo para este equipo."
                : $"{tool.Name} ha encontrado {MachineInfo.Plural(found.Count, "actualización", "actualizaciones")}: {string.Join(", ", found.Select(f => f.Name))}.");
        }
        else if (outcome == TaskOutcome.Failed)
        {
            Error = error.Length > 0 ? $"No se ha podido buscar: {error.TrimEnd('.')}." : "No se ha podido buscar. El detalle está en el registro.";
        }
        Notes = BaseNotes();
        NotifyAll();
        if (outcome == TaskOutcome.Completed && found is not null && unsupported.Length == 0) RecordCheck(0);
    }

    /// <summary>Si la herramienta del fabricante sirve en este equipo (para la lista de comprobaciones de Inicio).</summary>
    public bool CanCheck => CanUseTool;

    /// <summary>Guarda el resultado para la lista de comprobaciones de Inicio.</summary>
    private void RecordCheck(int failed)
    {
        if (Tool is not { } tool) return;
        var pending = tool.ListsUpdates ? _items.Count(i => i.CanSelect) : 0;
        var problems = new List<string>();
        if (pending > 0) problems.Add($"{MachineInfo.Plural(pending, "actualización", "actualizaciones")} de {Brand} sin instalar");
        if (failed > 0) problems.Add($"{MachineInfo.Plural(failed, "instalación", "instalaciones")} con error");
        if (_rebootNeeded) problems.Add("falta reiniciar para terminar");
        var text = string.Join(", ", problems);
        Checks.CheckResults.Record(Checks.CheckResults.OemDrivers,
            problems.Count > 0 ? Checks.CheckStatus.Warning : Checks.CheckStatus.Good,
            problems.Count > 0 ? char.ToUpper(text[0]) + text[1..] + "."
            : tool.ListsUpdates ? $"{Brand} no tiene nada nuevo para este equipo." : $"Instalado con {tool.Name}.");
    }

    public async Task InstallAsync()
    {
        if (Tool is not { } tool || !CanInstall) return;
        var selected = _items.Where(i => i.IsChecked).ToList();
        if (selected.Count == 0) return;
        foreach (var item in selected) item.Result = "";

        OemInstall? done = null;
        var error = "";
        _installing = true;
        Error = "";
        NotifyAll();

        var updates = selected.Select(i => (OemUpdate)i.Source).ToList();
        var name = tool.ListsUpdates
            ? $"Instalar {MachineInfo.Plural(updates.Count, "actualización", "actualizaciones")} de {Brand}"
            : $"Instalar con {tool.Name}";
        // Como con Windows Update, no se corta a medias: un driver o una BIOS a medio instalar es peor que esperar.
        var outcome = await TaskManager.Current.RunOnlineAsync(name, async context =>
        {
            try
            {
                done = await tool.InstallAsync(updates, context);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                throw;
            }
        }, cancellable: false);

        _installing = false;
        if (done is not null)
        {
            foreach (var result in done.Results)
            {
                if (selected.FirstOrDefault(i => ReferenceEquals(i.Source, result.Update)) is not { } item) continue;
                item.State = result.State;
                item.Result = result.Message;
                if (result.State == UpdateItemState.NeedsReboot) _rebootNeeded = true;
            }
            var installed = done.Results.Count(r => r.State is UpdateItemState.Installed or UpdateItemState.NeedsReboot);
            var failed = done.Results.Count(r => r.State == UpdateItemState.Failed);
            var summary = $"Drivers de {Brand}: {installed} {(installed == 1 ? "hecha" : "hechas")}" + (failed > 0 ? $", {failed} con error" : "");
            if (failed > 0) Log.Warning(summary + ".");
            else Log.Success(summary + ".");
            if (_rebootNeeded) Log.Info($"Hay que reiniciar el equipo para terminar de instalar lo de {Brand}.");
            Notes = BaseNotes().Concat(done.Notes).ToList();
            if (done.Results.Count > 0) RecordCheck(failed);
        }
        else if (outcome == TaskOutcome.Failed)
        {
            Error = error.Length > 0 ? $"No se ha podido instalar: {error.TrimEnd('.')}." : "No se ha podido instalar. El detalle está en el registro.";
        }
        NotifyAll();
    }

    // ---- Construir la lista ----

    private void Build(IReadOnlyList<OemUpdate> updates)
    {
        _items = [];
        var groups = new List<OemGroup>();
        if (Tool is { ListsUpdates: false })
        {
            // Lenovo: cada tipo es una casilla; van todas juntas.
            groups.Add(new OemGroup("Qué quieres que instale", updates.Select(NewItem).ToList()));
        }
        else
        {
            foreach (var (name, kinds) in new (string, OemKind[])[]
                     {
                         ("Drivers", [OemKind.Driver]),
                         ("BIOS y firmware", [OemKind.Bios, OemKind.Firmware]),
                         ($"Programas de {Brand}", [OemKind.Software]),
                         ("Otros", [OemKind.Other]),
                     })
            {
                var items = updates.Where(u => kinds.Contains(u.Kind))
                    .OrderBy(u => u.Kind).ThenBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(NewItem).ToList();
                if (items.Count > 0) groups.Add(new OemGroup(name, items));
            }
        }
        Groups = groups;
    }

    private UpdateItem NewItem(OemUpdate update)
    {
        var version = update.Version.Length == 0 ? ""
            : update.Installed.Length > 0 && update.Installed != update.Version ? $"versión {update.Installed} → {update.Version}"
            : $"versión {update.Version}";
        var detail = MachineInfo.JoinParts(
            version,
            update.Date is { } date ? $"del {date.ToString("dd/MM/yyyy", MachineInfo.Spanish)}" : "",
            update.Size is { } size ? (size / 1e6).ToString("0.0", MachineInfo.Spanish) + " MB" : "",
            Importance(update.Importance),
            update.Note,
            Tool is { ListsUpdates: true } && update.Kind == OemKind.Bios ? "BIOS: con el cargador puesto y sin apagar el equipo mientras se instala"
            : Tool is { ListsUpdates: true } && update.Kind == OemKind.Firmware ? "firmware: sin apagar el equipo mientras se instala" : "");
        // Solo los drivers salen marcados: la BIOS y el firmware, porque un corte a mitad puede dejar el equipo
        // inservible; los programas del fabricante, porque no siempre hacen falta.
        UpdateItem? item = null;
        item = new UpdateItem(update.Name, detail, update, update.Kind == OemKind.Driver, () => SelectionChanged(item!));
        _items.Add(item);
        return item;
    }

    /// <summary>
    /// Con Dell, que instala por tipos, marcar o desmarcar una marca o desmarca todas las de su tipo: así la lista dice
    /// la verdad de lo que se va a instalar.
    /// </summary>
    private void SelectionChanged(UpdateItem item)
    {
        if (!_syncing && Tool is { InstallsByKind: true } && item.CanSelect)
        {
            _syncing = true;
            var kind = OemReports.DellUpdateType(((OemUpdate)item.Source).Kind);
            foreach (var other in _items.Where(i => i != item && i.CanSelect && OemReports.DellUpdateType(((OemUpdate)i.Source).Kind) == kind))
            {
                other.IsChecked = item.IsChecked;
            }
            _syncing = false;
        }
        foreach (var name in new[] { nameof(SelectedCount), nameof(CanInstall), nameof(InstallText), nameof(SummaryText) }) Notify(name);
    }

    private IReadOnlyList<string> BaseNotes()
    {
        var notes = new List<string>();
        if (!CanUseTool) return notes;
        if (!_isAdministrator)
        {
            notes.Add($"{Tool!.Name} necesita permisos de administrador: abre Overhaul como administrador para usarlo.");
        }
        if (Tool is { InstallsByKind: true } && _items.Count > 0)
        {
            notes.Add($"{Tool.Name} no deja elegir una a una: instala juntas todas las del mismo tipo (drivers, BIOS…).");
        }
        return notes;
    }

    /// <summary>La importancia que da el fabricante, en castellano.</summary>
    private static string Importance(string value) => value.ToLowerInvariant() switch
    {
        "" => "",
        "critical" or "urgent" => "crítica",
        "recommended" => "recomendada",
        "routine" or "optional" => "opcional",
        var other => other,
    };

    private void NotifyAll() => Notify("");

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
