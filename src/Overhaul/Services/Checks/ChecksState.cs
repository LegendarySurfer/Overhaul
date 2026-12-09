using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using Overhaul.Services.Drivers;
using Overhaul.Services.Health;
using Overhaul.Services.Maintenance;
using Overhaul.Services.Sheet;

namespace Overhaul.Services.Checks;

/// <summary>
/// Una fila de la lista de comprobaciones de Inicio. Al pulsarla se va a donde se hace esa comprobación
/// (una sección y pestaña de Overhaul, o una página de Windows).
/// </summary>
public sealed record CheckItem(string Title, CheckStatus Status, string Summary, DateTime? Date, CheckTarget Target)
{
    public string StatusText => Status switch
    {
        CheckStatus.Good => "Bien",
        CheckStatus.Warning => "Con avisos",
        CheckStatus.Bad => "Con problemas",
        _ => "Sin comprobar",
    };

    public string DateText => Date is { } date ? When(date) : "";
    public bool HasDate => Date is not null;
    public string ToolTip => $"{StatusText}. {Target.Hint}";

    /// <summary>«hoy a las 10:32», «ayer a las 18:05», «hace 5 días», «el 03/11/2026».</summary>
    internal static string When(DateTime date)
    {
        var days = (DateTime.Today - date.Date).Days;
        return days switch
        {
            <= 0 => $"hoy a las {date:HH:mm}",
            1 => $"ayer a las {date:HH:mm}",
            < 30 => $"hace {days} días",
            _ => $"el {date.ToString("dd/MM/yyyy", CultureInfo.GetCultureInfo("es-ES"))}",
        };
    }
}

/// <summary>Dónde se hace una comprobación: una sección de Overhaul (y su pestaña) o algo de Windows que se abre aparte.</summary>
public sealed record CheckTarget(string Hint, Section? Section = null, string? Tab = null, Action? Open = null);

/// <summary>Un grupo de la lista; Note es un dato común a todas sus filas (la fecha del último chequeo del equipo).</summary>
public sealed record CheckGroup(string Title, string Glyph, IReadOnlyList<CheckItem> Items, string Note = "")
{
    public bool HasNote => Note.Length > 0;
}

/// <summary>
/// La lista de comprobaciones de Inicio: todo lo que Overhaul puede comprobar en este equipo y cómo salió la última vez.
/// Junta el último chequeo del estado del equipo, los resultados guardados de Mantenimiento y Actualizar
/// (<see cref="CheckResults"/>) y unas pocas cosas que se miran al momento (licencia, antivirus, internet y espacio libre).
/// </summary>
public sealed class ChecksState : INotifyPropertyChanged
{
    public static ChecksState Current { get; } = new();

    private IReadOnlyDictionary<string, CheckResult> _stored = new Dictionary<string, CheckResult>();
    private (CheckStatus Status, string Summary)? _license;
    private (CheckStatus Status, string Summary)? _antivirus;
    private (CheckStatus Status, string Summary)? _space;
    private bool? _isLaptop;
    private bool _showOem;
    private string _oemTitle = "Drivers del fabricante";
    private bool _loading;
    private bool _subscribed;

    private ChecksState() { }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<CheckGroup> Groups { get; private set; } = [];
    public bool IsLoading => _loading && Groups.Count == 0;
    public string SummaryText { get; private set; } = "";

    /// <summary>Lee los resultados guardados y mira lo que se comprueba al momento. Se llama cada vez que se abre Inicio.</summary>
    public async Task LoadAsync()
    {
        Subscribe();
        if (_loading) return;
        _loading = true;
        Notify(nameof(IsLoading));
        try
        {
            _stored = await CheckResults.LoadAsync();
            _isLaptop ??= (await MachineInfo.GetAsync()).IsLaptop;
            Rebuild();

            // Lo que se mira al momento, en paralelo; la lista se pinta antes con lo guardado.
            var space = Task.Run(FreeSpace);
            var antivirus = Task.Run(Antivirus);
            var license = _license is null ? Task.Run(License) : Task.FromResult(_license.Value);
            var oem = OemDriversState.Current.LoadAsync();
            var disks = DiskCheckState.Current.LoadAsync(); // Si se reparó un disco al reiniciar, lo apunta.

            _space = await space;
            _antivirus = await antivirus;
            Rebuild();
            _license = await license;
            await oem;
            _showOem = OemDriversState.Current.CanCheck;
            if (OemDriversState.Current.IsVisible) _oemTitle = OemDriversState.Current.Title;
            await disks;
            Rebuild();
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido completar la lista de comprobaciones: {ex.Message}");
            Rebuild();
        }
        finally
        {
            _loading = false;
            Notify(nameof(IsLoading));
        }
    }

    private void Subscribe()
    {
        if (_subscribed) return;
        _subscribed = true;
        var dispatcher = Application.Current.Dispatcher;
        CheckResults.Changed += _ => dispatcher.InvokeAsync(async () =>
        {
            _stored = await CheckResults.LoadAsync();
            Rebuild();
        });
        HealthState.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(HealthState.Latest)) dispatcher.InvokeAsync(Rebuild);
        };
        NetworkStatus.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(NetworkStatus.State)) dispatcher.InvokeAsync(Rebuild);
        };
    }

    // ---- Construir la lista ----

    private void Rebuild()
    {
        var equipment = Sections.Equipment;
        var maintenance = Sections.Tools.OfType<MaintenanceSection>().First();
        var update = Sections.Tools.OfType<UpdateSection>().First();

        var health = new CheckTarget("Pulsa para ir a Equipo › Estado del equipo.", equipment, "HealthTab");
        var groups = new List<CheckGroup>
        {
            new("Estado del equipo", "", HealthItems(health),
                HealthState.Current.Latest is { } latest ? $"último chequeo {CheckItem.When(latest.Date)}" : ""),
            new("Mantenimiento", "",
            [
                Stored(CheckResults.DiskCheck, "Errores en los discos", "Revisa si los discos tienen errores en el sistema de archivos.",
                    new("Pulsa para ir a Mantenimiento › Revisar discos.", maintenance, "DisksTab")),
                Stored(CheckResults.Repair, "Archivos de Windows", "Comprueba con DISM y SFC si hay archivos de Windows dañados.",
                    new("Pulsa para ir a Mantenimiento › Reparar Windows.", maintenance, "RepairTab")),
                Live(_space, "Espacio libre", "Mirando el espacio libre del disco de Windows…",
                    new("Pulsa para ir a Mantenimiento › Liberar espacio.", maintenance, "SpaceTab")),
            ]),
            new("Actualizaciones", "", UpdateItems(update)),
            new("Seguridad y sistema", "",
            [
                Live(_license, "Licencia de Windows", "Mirando si Windows está activado…",
                    new("Pulsa para ir a Equipo › Ficha y licencia.", equipment, "SheetTab")),
                Live(_antivirus, "Antivirus", "Mirando el antivirus…",
                    new("Pulsa para abrir Seguridad de Windows.", Open: OpenSecurity)),
                Internet(),
            ]),
        };

        Groups = groups;
        var items = groups.SelectMany(g => g.Items).ToList();
        var done = items.Count(i => i.Status != CheckStatus.NotChecked);
        var parts = new List<string> { $"{done} de {items.Count} comprobadas" };
        var warnings = items.Count(i => i.Status == CheckStatus.Warning);
        var bad = items.Count(i => i.Status == CheckStatus.Bad);
        if (warnings > 0) parts.Add($"{warnings} con avisos");
        if (bad > 0) parts.Add($"{bad} con problemas");
        SummaryText = string.Join(" · ", parts) + ".";

        Notify(nameof(Groups));
        Notify(nameof(SummaryText));
        Notify(nameof(IsLoading));
    }

    private List<CheckItem> HealthItems(CheckTarget target)
    {
        if (HealthState.Current.Latest is { } report)
        {
            return report.Components
                .Where(c => c.Status != HealthStatus.NotApplicable)
                .Select(c => new CheckItem(c.Title, c.Status switch
                {
                    HealthStatus.Good => CheckStatus.Good,
                    HealthStatus.Warning => CheckStatus.Warning,
                    HealthStatus.Bad => CheckStatus.Bad,
                    _ => CheckStatus.NotChecked,
                }, c.Summary, null, target)) // La fecha va una vez, en el título del grupo.
                .ToList();
        }

        // Sin chequeo todavía: las mismas piezas que revisa, para que se vea lo que falta.
        const string pending = "Sin comprobar: se revisa con «Comprobar ahora» en Equipo.";
        var titles = new List<string> { "Discos", "Memoria", "Procesador", "Gráfica", "Estabilidad", "Dispositivos", "Red" };
        if (_isLaptop == true) titles.Add("Batería");
        return titles.Select(t => new CheckItem(t, CheckStatus.NotChecked, pending, null, target)).ToList();
    }

    private List<CheckItem> UpdateItems(Section update)
    {
        var windows = new CheckTarget("Pulsa para ir a Actualizar › Windows y aplicaciones.", update, "WindowsTab");
        var drivers = new CheckTarget("Pulsa para ir a Actualizar › Drivers.", update, "DriversTab");
        var items = new List<CheckItem>
        {
            Stored(CheckResults.WindowsUpdate, "Windows Update", "Busca actualizaciones de Windows.", windows),
            Stored(CheckResults.Apps, "Aplicaciones", "Busca versiones nuevas de las aplicaciones con winget.", windows),
            Stored(CheckResults.Store, "Microsoft Store", "Actualiza las apps de la Microsoft Store.", windows),
            Stored(CheckResults.Drivers, "Drivers", "Busca drivers nuevos en Windows Update.", drivers),
        };
        if (_showOem || _stored.ContainsKey(CheckResults.OemDrivers))
        {
            items.Add(Stored(CheckResults.OemDrivers, _oemTitle, "Busca drivers, BIOS y firmware con la herramienta del fabricante.", drivers));
        }
        return items;
    }

    private CheckItem Stored(string id, string title, string what, CheckTarget target) =>
        _stored.TryGetValue(id, out var result)
            ? new CheckItem(title, result.Status, result.Summary, result.Date, target)
            : new CheckItem(title, CheckStatus.NotChecked, $"Sin comprobar. {what}", null, target);

    private static CheckItem Live((CheckStatus Status, string Summary)? value, string title, string checking, CheckTarget target) =>
        value is { } v
            ? new CheckItem(title, v.Status, v.Summary, null, target)
            : new CheckItem(title, CheckStatus.NotChecked, checking, null, target);

    private static CheckItem Internet()
    {
        var network = NetworkStatus.Current;
        var status = network.State switch
        {
            ConnectionState.Online => CheckStatus.Good,
            ConnectionState.NoInternet => CheckStatus.Warning,
            ConnectionState.Offline => CheckStatus.Bad,
            _ => CheckStatus.NotChecked,
        };
        return new CheckItem("Conexión a internet", status, network.Detail, null,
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
            var text = $"{drive.Name.TrimEnd('\\')} tiene {free / GB:0.#} GB libres de {total / GB:0} GB ({percent:0} %).";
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
    /// </summary>
    private static (CheckStatus, string) Antivirus()
    {
        try
        {
            var products = Wmi.Query("SELECT displayName, productState FROM AntiVirusProduct", @"root\SecurityCenter2")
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
        catch (Exception ex)
        {
            // Windows Server y algunas ediciones no tienen el Centro de seguridad.
            return (CheckStatus.NotChecked, $"No se ha podido saber: {ex.Message}");
        }
    }

    private static (CheckStatus, string) License()
    {
        try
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
        catch (Exception ex)
        {
            return (CheckStatus.NotChecked, $"No se ha podido leer la licencia: {ex.Message}");
        }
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
