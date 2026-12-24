using System.ComponentModel;
using System.IO;
using System.Windows;
using Overhaul.Services.Drivers;
using Overhaul.Services.Health;
using Overhaul.Services.Maintenance;
using Overhaul.Services.Sheet;
using Overhaul.Views;

namespace Overhaul.Services.Checks;

/// <summary>
/// Dónde se hace una comprobación: una sección de Overhaul y su pestaña (el x:Name del RadioButton, con nameof para que
/// el compilador avise si cambia), o algo de Windows que se abre aparte.
/// </summary>
public sealed record CheckTarget(string Hint, Section? Section = null, string? Tab = null, Action? Open = null);

/// <summary>Los datos de una fila, tal y como se calculan en cada actualización.</summary>
internal sealed record CheckData(string Key, string Title, CheckStatus Status, string Summary, DateTime? Date, CheckTarget Target);

/// <summary>
/// Una fila de la lista de comprobaciones de Inicio. Al pulsarla se va a donde se hace esa comprobación. Las filas se
/// conservan de una actualización a otra (solo cambian sus datos): así la lista no se crea de nuevo y no se pierde el foco.
/// </summary>
public sealed class CheckItem : INotifyPropertyChanged
{
    internal CheckItem(string key) => Key = key;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Key { get; }
    public string Title { get; private set; } = "";
    public CheckStatus Status { get; private set; }
    public string Summary { get; private set; } = "";
    public DateTime? Date { get; private set; }
    public CheckTarget Target { get; private set; } = new("");

    public bool HasSummary => Summary.Length > 0;
    public string DateText => Date is { } date ? When(date) : "";
    public string ToolTip => $"{StatusText}. {Target.Hint}";

    public string StatusText => Status switch
    {
        CheckStatus.Good => "Bien",
        CheckStatus.Warning => "Con avisos",
        CheckStatus.Bad => "Con problemas",
        _ => "Sin comprobar",
    };

    /// <summary>Lo que dice Narrador al llegar a la fila («Windows Update: con avisos»); el resumen va en la ayuda.</summary>
    public string AutomationName => $"{Title}: {StatusText.ToLower(MachineInfo.Spanish)}";

    internal void Set(CheckData data)
    {
        if (Title == data.Title && Status == data.Status && Summary == data.Summary && Date == data.Date && Target == data.Target) return;
        (Title, Status, Summary, Date, Target) = (data.Title, data.Status, data.Summary, data.Date, data.Target);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    // ---- Comprobarlo desde Inicio (ver CheckRunner) ----

    /// <summary>El botón para comprobarlo desde aquí: solo si no está bien y se puede hacer desde Inicio.</summary>
    public bool ShowRun { get; private set; }

    /// <summary>El otro botón de la fila de la Store («Buscar e instalar»).</summary>
    public bool ShowInstall { get; private set; }

    /// <summary>No con una tarea de las de siempre en marcha (instalar, Backup…).</summary>
    public bool CanRun { get; private set; }

    public bool HasActions => ShowRun || ShowInstall;

    /// <summary>«Comprobando…», «En cola: espera a «…»» o lo que ha dicho la última vez («Sin conexión a internet.»).</summary>
    public string RunNote { get; private set; } = "";

    public bool HasRunNote => RunNote.Length > 0;

    /// <summary>«Comprobar» en todas las filas; la Store, «Mirar» (solo mira su cola, sin buscar nada).</summary>
    public string RunText => Key == CheckResults.Store ? "Mirar" : "Comprobar";

    public string RunToolTip => Key switch
    {
        CheckResults.Store => "Mira qué tiene la Store en su cola, sin instalar nada",
        "espacio" or "licencia" or "antivirus" => "Lo vuelve a comprobar ahora",
        _ => "Lo comprueba desde aquí, sin salir de Inicio (si choca con otra comprobación, espera a que termine)",
    };

    public string RunAutomationName => $"{RunText} {Title}";

    internal void SetRun(bool show, bool showInstall, bool canRun, string note)
    {
        if (ShowRun == show && ShowInstall == showInstall && CanRun == canRun && RunNote == note) return;
        (ShowRun, ShowInstall, CanRun, RunNote) = (show, showInstall, canRun, note);
        foreach (var name in new[] { nameof(ShowRun), nameof(ShowInstall), nameof(CanRun), nameof(HasActions), nameof(RunNote), nameof(HasRunNote) })
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>«hoy a las 10:32», «ayer a las 18:05», «hace 5 días», «el 03/11/2026».</summary>
    internal static string When(DateTime date)
    {
        var days = (DateTime.Today - date.Date).Days;
        return days switch
        {
            <= 0 => $"hoy a las {date:HH:mm}",
            1 => $"ayer a las {date:HH:mm}",
            < 30 => $"hace {days} días",
            _ => $"el {date.ToString("dd/MM/yyyy", MachineInfo.Spanish)}",
        };
    }
}

/// <summary>
/// Un grupo de la lista; Note es un dato común a todas sus filas (por ejemplo, la fecha del último chequeo). El del estado
/// del equipo tiene su botón (el chequeo se hace entero: no se puede repetir una sola pieza).
/// </summary>
public sealed class CheckGroup(string key, string title, string glyph, IReadOnlyList<CheckItem> items) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Key { get; } = key;
    public string Title { get; } = title;
    public string Glyph { get; } = glyph;
    public IReadOnlyList<CheckItem> Items { get; } = items;
    public string Note { get; private set; } = "";
    public bool HasNote => Note.Length > 0;

    internal void SetNote(string note)
    {
        if (Note == note) return;
        Note = note;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    public bool ShowRun { get; private set; }
    public bool CanRun { get; private set; }
    public string RunNote { get; private set; } = "";
    public bool HasRunNote => RunNote.Length > 0;

    internal void SetRun(bool show, bool canRun, string note)
    {
        if (ShowRun == show && CanRun == canRun && RunNote == note) return;
        (ShowRun, CanRun, RunNote) = (show, canRun, note);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }
}

/// <summary>
/// La lista de comprobaciones de Inicio: todo lo que Overhaul puede comprobar en este equipo y cómo salió la última vez.
/// Junta el último chequeo del estado del equipo, los resultados guardados de Mantenimiento y Actualizar
/// (<see cref="CheckResults"/>) y unas pocas cosas que se miran al momento (licencia, antivirus, internet y espacio libre).
/// Un resultado bueno de hace más de un mes pasa a aviso: el equipo puede haber cambiado desde entonces.
/// </summary>
public sealed class ChecksState : INotifyPropertyChanged
{
    public static ChecksState Current { get; } = new();

    private static readonly TimeSpan StaleAfter = TimeSpan.FromDays(30);
    private const string StaleNote = "Hace más de un mes: conviene volver a comprobarlo.";

    private IReadOnlyDictionary<string, CheckResult> _stored = new Dictionary<string, CheckResult>();
    private (CheckStatus Status, string Summary)? _license;
    private (CheckStatus Status, string Summary)? _antivirus;
    private (CheckStatus Status, string Summary)? _space;
    private bool? _isLaptop;
    private bool _showOem;
    private string _oemTitle = "Drivers del fabricante";
    private readonly Dictionary<string, CheckItem> _items = [];
    private string _layout = "";
    private bool _loading;
    private bool _subscribed;

    private ChecksState() { }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<CheckGroup> Groups { get; private set; } = [];
    public bool IsLoading => _loading && Groups.Count == 0;
    public string SummaryText { get; private set; } = "";

    /// <summary>
    /// Lee los resultados guardados y mira lo que se comprueba al momento. Se llama cada vez que se abre Inicio: la lista
    /// sale enseguida con lo que ya se sabe y cada parte se pinta en cuanto termina, sin esperar a las demás.
    /// </summary>
    public async Task LoadAsync()
    {
        Subscribe();
        if (_loading) return;
        _loading = true;
        CheckRunner.Current.ClearSeenNotes();
        Notify(nameof(IsLoading));
        try
        {
            await ReloadStoredAsync();
            await Task.WhenAll(
                RefreshLiveAsync(),
                Part(async () => _isLaptop = (await MachineInfo.GetAsync()).IsLaptop),
                Part(async () =>
                {
                    await OemDriversState.Current.LoadAsync();
                    UpdateOem();
                }),
                Part(() => DiskCheckState.Current.LoadAsync())); // Si se reparó un disco al reiniciar, lo apunta.
        }
        finally
        {
            _loading = false;
            Notify(nameof(IsLoading));
        }
    }

    /// <summary>
    /// Vuelve a mirar lo que se mira al momento (todo, o solo lo de esas filas). La licencia se vuelve a leer en cada
    /// visita (por si se ha activado Windows; mientras, sale la anterior), salvo mientras el chequeo del equipo está
    /// midiendo: leerla carga el procesador y falsearía sus medidas.
    /// </summary>
    public Task RefreshLiveAsync(params string[] rows)
    {
        bool Wanted(string row) => rows.Length == 0 || rows.Contains(row);
        var parts = new List<Task>();
        if (Wanted("espacio")) parts.Add(Part(async () => _space = await Task.Run(FreeSpace)));
        if (Wanted("antivirus")) parts.Add(Part(async () => _antivirus = await Task.Run(Antivirus)));
        if (Wanted("licencia") && TaskManager.Current.RunningIn(CheckLanes.Health) is null) parts.Add(Part(async () => _license = await Task.Run(License)));
        return Task.WhenAll(parts);
    }

    /// <summary>Hace una parte y vuelve a pintar la lista. Si falla, lo apunta en el registro y las demás siguen.</summary>
    private async Task Part(Func<Task> part)
    {
        try
        {
            await part();
        }
        catch (Exception ex)
        {
            Log.Warning($"Comprobaciones de Inicio: {ex.Message}");
        }
        Rebuild();
    }

    private async Task ReloadStoredAsync()
    {
        try
        {
            _stored = await CheckResults.LoadAsync();
        }
        catch (Exception ex)
        {
            Log.Warning($"No se han podido leer los resultados guardados de las comprobaciones: {ex.Message}");
        }
        Rebuild();
    }

    private void Subscribe()
    {
        if (_subscribed) return;
        _subscribed = true;
        var dispatcher = Application.Current.Dispatcher;
        // ReloadStoredAsync no lanza: se puede lanzar sin esperarla.
        CheckResults.Changed += id => dispatcher.InvokeAsync(() => _ = ReloadStoredAsync());
        HealthState.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HealthState.Latest)) dispatcher.InvokeAsync(Rebuild);
        };
        NetworkStatus.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NetworkStatus.State)) dispatcher.InvokeAsync(Rebuild);
        };
        // Lo que se comprueba desde Inicio (en cola, en marcha, sus avisos) y si se puede poner algo en cola.
        CheckRunner.Current.Changed += ApplyRunner;
        // La marca se puede detectar desde Actualizar › Drivers mientras Inicio espera: se sigue aquí también.
        OemDriversState.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is null or "" or nameof(OemDriversState.IsVisible)) dispatcher.InvokeAsync(UpdateOem);
        };
    }

    private void UpdateOem()
    {
        var oem = OemDriversState.Current;
        var show = oem.CanCheck;
        var title = oem.IsVisible ? oem.Title : _oemTitle;
        if (show == _showOem && title == _oemTitle) return;
        (_showOem, _oemTitle) = (show, title);
        Rebuild();
    }

    // ---- Construir la lista ----

    private sealed record GroupData(string Key, string Title, string Glyph, string Note, IReadOnlyList<CheckData> Rows);

    /// <summary>
    /// Calcula la lista y la aplica: si cambian las filas que hay (la batería, la del fabricante…), se crean los grupos de
    /// nuevo; si no, solo se actualizan los datos de las filas que ya están en pantalla.
    /// </summary>
    private void Rebuild()
    {
        var data = BuildData();
        var layout = string.Join("|", data.Select(g => g.Key + ":" + string.Join(",", g.Rows.Select(r => r.Key))));
        if (layout != _layout)
        {
            _layout = layout;
            Groups = data.Select(g => new CheckGroup(g.Key, g.Title, g.Glyph, g.Rows.Select(r => Item(r.Key)).ToList())).ToList();
            Notify(nameof(Groups));
        }
        foreach (var (group, values) in Groups.Zip(data))
        {
            group.SetNote(values.Note);
            foreach (var row in values.Rows) _items[row.Key].Set(row);
        }

        var rows = data.SelectMany(g => g.Rows).ToList();
        var parts = new List<string> { $"{rows.Count(r => r.Status != CheckStatus.NotChecked)} de {rows.Count} comprobadas" };
        var warnings = rows.Count(r => r.Status == CheckStatus.Warning);
        var bad = rows.Count(r => r.Status == CheckStatus.Bad);
        if (warnings > 0) parts.Add($"{warnings} con avisos");
        if (bad > 0) parts.Add($"{bad} con problemas");
        SummaryText = string.Join(" · ", parts) + ".";
        Notify(nameof(SummaryText));
        Notify(nameof(IsLoading));
        ApplyRunner();
    }

    // ---- Comprobar desde Inicio ----

    /// <summary>«Comprobar todo»: hay algo que no está bien y se puede comprobar desde aquí.</summary>
    public bool CanRunAll => CheckRunner.Current.CanQueue && PendingRows().Count > 0;

    /// <summary>Las filas que no están bien y se pueden comprobar desde aquí (sin las que ya están en cola o en marcha).</summary>
    private List<string> PendingRows() =>
        Groups.Where(g => g.ShowRun).Select(g => g.Key)
            .Concat(Groups.Where(g => g.Key != HealthGroup).SelectMany(g => g.Items).Where(i => i.ShowRun).Select(i => i.Key))
            .ToList();

    /// <summary>«Comprobar todo».</summary>
    public void RunAll() => CheckRunner.Current.RunAll(PendingRows());

    private const string HealthGroup = "salud";

    /// <summary>Pinta en cada fila (y en el grupo del chequeo) lo que se está comprobando desde Inicio.</summary>
    private void ApplyRunner()
    {
        var runner = CheckRunner.Current;
        var canRun = runner.CanQueue;
        foreach (var group in Groups)
        {
            if (group.Key == HealthGroup)
            {
                // Las piezas del chequeo no tienen botón: el chequeo se hace entero, desde el grupo.
                var health = runner.StateOf(HealthGroup);
                var show = !health.Busy && group.Items.Any(i => CheckRunner.Offers(HealthGroup, i.Status));
                group.SetRun(show, canRun, health.Note);
                continue;
            }
            foreach (var item in group.Items)
            {
                var state = runner.StateOf(item.Key);
                var offered = !state.Busy && CheckRunner.Offers(item.Key, item.Status);
                item.SetRun(offered, offered && item.Key == CheckResults.Store, canRun, state.Note);
            }
        }
        Notify(nameof(CanRunAll));
    }

    private CheckItem Item(string key)
    {
        if (!_items.TryGetValue(key, out var item)) _items[key] = item = new CheckItem(key);
        return item;
    }

    private List<GroupData> BuildData()
    {
        var equipment = Sections.Equipment;
        var maintenance = Sections.Tools.OfType<MaintenanceSection>().First();
        var update = Sections.Tools.OfType<UpdateSection>().First();
        var windows = new CheckTarget("Pulsa para ir a Actualizar › Windows y aplicaciones.", update, nameof(UpdateView.WindowsTab));
        var drivers = new CheckTarget("Pulsa para ir a Actualizar › Drivers.", update, nameof(UpdateView.DriversTab));

        var updates = new List<CheckData>
        {
            Stored(CheckResults.WindowsUpdate, "Windows Update", "Busca actualizaciones de Windows.", windows),
            Stored(CheckResults.Apps, "Aplicaciones", "Busca versiones nuevas de las aplicaciones con winget.", windows),
            Stored(CheckResults.Store, "Microsoft Store", "Actualiza las apps de la Microsoft Store.", windows),
            Stored(CheckResults.Drivers, "Drivers", "Busca drivers nuevos en Windows Update.", drivers),
        };
        if (_showOem || _stored.ContainsKey(CheckResults.OemDrivers))
        {
            updates.Add(Stored(CheckResults.OemDrivers, _oemTitle, "Busca drivers, BIOS y firmware con la herramienta del fabricante.", drivers));
        }

        var (health, healthNote) = Health(new CheckTarget("Pulsa para ir a Equipo › Estado del equipo.", equipment, nameof(EquipmentView.HealthTab)));
        return
        [
            new(HealthGroup, "Estado del equipo", "\uE9D9", healthNote, health),
            new("mantenimiento", "Mantenimiento", "\uE90F", "",
            [
                Stored(CheckResults.DiskCheck, "Errores en los discos", "Revisa si los discos tienen errores en el sistema de archivos.",
                    new("Pulsa para ir a Mantenimiento › Reparar discos.", maintenance, nameof(MaintenanceView.DisksTab))),
                Stored(CheckResults.Repair, "Archivos de Windows", "Comprueba con DISM y SFC si hay archivos de Windows dañados.",
                    new("Pulsa para ir a Mantenimiento › Reparar Windows.", maintenance, nameof(MaintenanceView.RepairTab))),
                Live("espacio", _space, "Espacio libre", "Mirando el espacio libre del disco de Windows…",
                    new("Pulsa para ir a Mantenimiento › Liberar espacio.", maintenance, nameof(MaintenanceView.SpaceTab))),
            ]),
            new("actualizaciones", "Actualizaciones", "\uE895", "", updates),
            new("seguridad", "Seguridad y sistema", "\uEA18", "",
            [
                Live("licencia", _license, "Licencia de Windows", "Mirando si Windows está activado…",
                    new("Pulsa para ir a Equipo › Ficha y licencia.", equipment, nameof(EquipmentView.SheetTab))),
                Live("antivirus", _antivirus, "Antivirus", "Mirando el antivirus…",
                    new("Pulsa para abrir Seguridad de Windows.", Open: OpenSecurity)),
                Internet(),
            ]),
        ];
    }

    /// <summary>Las piezas del último chequeo y la nota del grupo (cuándo se hizo). Sin chequeo, las piezas que revisa.</summary>
    private (List<CheckData> Rows, string Note) Health(CheckTarget target)
    {
        if (HealthState.Current.Latest is { } report)
        {
            var stale = DateTime.Now - report.Date > StaleAfter;
            var rows = report.Components
                .Where(c => c.Status != HealthStatus.NotApplicable)
                .Select(c =>
                {
                    var status = c.Status switch
                    {
                        HealthStatus.Good => CheckStatus.Good,
                        HealthStatus.Warning => CheckStatus.Warning,
                        HealthStatus.Bad => CheckStatus.Bad,
                        _ => CheckStatus.NotChecked,
                    };
                    if (stale && status == CheckStatus.Good) status = CheckStatus.Warning; // La nota del grupo dice por qué.
                    return new CheckData("salud:" + c.Id, c.Title, status, c.Summary, null, target);
                })
                .ToList();
            return (rows, $"último chequeo {CheckItem.When(report.Date)}" + (stale ? ": hace más de un mes, conviene repetirlo" : ""));
        }

        // Sin chequeo todavía: las piezas que revisa, para que se vea lo que falta (la batería, solo en portátiles).
        return (HealthCheck.Parts
                .Where(p => p.Id != "bateria" || _isLaptop == true)
                .Select(p => new CheckData("salud:" + p.Id, p.Title, CheckStatus.NotChecked, "", null, target))
                .ToList(),
            "sin comprobar");
    }

    private CheckData Stored(string id, string title, string what, CheckTarget target)
    {
        if (!_stored.TryGetValue(id, out var result)) return new(id, title, CheckStatus.NotChecked, $"Sin comprobar. {what}", null, target);
        var (status, summary) = (result.Status, result.Summary);
        if (status == CheckStatus.Good && DateTime.Now - result.Date > StaleAfter) (status, summary) = (CheckStatus.Warning, $"{summary} {StaleNote}");
        return new(id, title, status, summary, result.Date, target);
    }

    private static CheckData Live(string key, (CheckStatus Status, string Summary)? value, string title, string checking, CheckTarget target) =>
        value is { } v
            ? new(key, title, v.Status, v.Summary, null, target)
            : new(key, title, CheckStatus.NotChecked, checking, null, target);

    private static CheckData Internet()
    {
        var network = NetworkStatus.Current;
        var status = network.State switch
        {
            ConnectionState.Online => CheckStatus.Good,
            ConnectionState.NoInternet => CheckStatus.Warning,
            ConnectionState.Offline => CheckStatus.Bad,
            _ => CheckStatus.NotChecked,
        };
        return new("internet", "Conexión a internet", status, network.Detail, null,
            new("Pulsa para abrir la configuración de red de Windows.", Open: network.OpenSettings));
    }

    // ---- Lo que se mira al momento ----

    /// <summary>Espacio libre del disco de Windows: con menos de 5 GB, mal; con menos de 15 GB o del 10 %, aviso.</summary>
    private static (CheckStatus, string) FreeSpace()
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
            var free = drive.AvailableFreeSpace;
            var total = drive.TotalSize;
            const double GB = 1024d * 1024 * 1024;
            var percent = total > 0 ? free * 100d / total : 100;
            var text = string.Create(MachineInfo.Spanish,
                $"{drive.Name.TrimEnd('\\')} tiene {free / GB:0.#} GB libres de {total / GB:0} GB ({percent:0} %).");
            var status = free < 5 * GB ? CheckStatus.Bad
                : free < 15 * GB || percent < 10 ? CheckStatus.Warning
                : CheckStatus.Good;
            return (status, status == CheckStatus.Good ? text : $"{text} Conviene liberar espacio.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (CheckStatus.NotChecked, $"No se ha podido leer el espacio libre: {ex.Message}");
        }
    }

    /// <summary>
    /// El antivirus, según el Centro de seguridad de Windows: si está activado y al día. De productState,
    /// el segundo dígito hexadecimal por arriba (bits 12-15) es 1 si está activado, y los bits 4-7 son 0 si está al día.
    /// Si no se puede preguntar (Windows Server no tiene Centro de seguridad; WMI dañado), queda sin comprobar.
    /// </summary>
    private static (CheckStatus, string) Antivirus()
    {
        var rows = Wmi.TryQuery("SELECT displayName, productState FROM AntiVirusProduct", @"root\SecurityCenter2");
        if (rows is null) return (CheckStatus.NotChecked, "No se puede saber: el Centro de seguridad de Windows no responde.");

        var products = rows
            .Select(p => (Name: p.Text("displayName"), State: p.Number("productState")))
            .Where(p => p.Name.Length > 0)
            .ToList();
        if (products.Count == 0) return (CheckStatus.Bad, "No hay ningún antivirus.");

        var active = products.Where(p => ((p.State >> 12) & 0xF) == 1).ToList();
        if (active.Count == 0)
        {
            return (CheckStatus.Bad, $"{string.Join(" y ", products.Select(p => p.Name).Distinct())}: desactivado.");
        }
        var outdated = active.Where(p => ((p.State >> 4) & 0xF) != 0).ToList();
        var names = string.Join(" y ", active.Select(p => p.Name).Distinct());
        return outdated.Count > 0
            ? (CheckStatus.Warning, $"{names}: activado, pero sin las últimas definiciones de virus.")
            : (CheckStatus.Good, $"{names}: activado y al día.");
    }

    private static (CheckStatus, string) License()
    {
        var license = LicenseSheet.Collect();
        var status = license.HeadlineTone switch
        {
            SheetTone.Good => CheckStatus.Good,
            SheetTone.Warning => CheckStatus.Warning,
            SheetTone.Bad => CheckStatus.Bad,
            _ => CheckStatus.NotChecked,
        };
        return (status, license.Headline.Length > 0 ? license.Headline + "." : "No se ha podido leer la licencia.");
    }

    /// <summary>Abre Seguridad de Windows (por el Explorador, para que no se abra como administrador).</summary>
    private static void OpenSecurity()
    {
        try
        {
            WindowPin.LetOthersInFront();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "windowsdefender:") { UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido abrir Seguridad de Windows: {ex.Message}");
        }
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
