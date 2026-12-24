using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using Overhaul.Services.Health;
using Overhaul.Services.Updates;

namespace Overhaul.Services.Drivers;

/// <summary>Cómo está el driver de una pieza; decide el color del aviso en pantalla.</summary>
public enum DriverStatus { Normal, UpdateAvailable, Generic, Problem }

/// <summary>
/// Una fila de la lista: un driver y las piezas que lo usan (el del chipset de Intel, por ejemplo, sirve para varias),
/// con las versiones nuevas que hay para él, cada una con su casilla.
/// </summary>
public sealed record DriverRow(
    string Title,
    string Detail,
    string MoreInfo,
    DriverStatus Status,
    string StatusText,
    IReadOnlyList<UpdateItem> Updates)
{
    public bool HasUpdates => Updates.Count > 0;

    /// <summary>Los datos de más (las piezas que usan el driver, sus archivos, el identificador de hardware), en «Más datos».</summary>
    public bool HasMoreInfo => MoreInfo.Length > 0;
}

public sealed record DriverGroup(DriverCategory Category, string Name, string Description, IReadOnlyList<DriverRow> Rows)
{
    public string CountText => Category == DriverCategory.Missing
        ? Rows.Count == 1 ? "1 pieza" : $"{Rows.Count} piezas"
        : Rows.Count == 1 ? "1 driver" : $"{Rows.Count} drivers";
}

/// <summary>
/// Estado de la pestaña Actualizar › Drivers: los drivers del equipo por componente, los que faltan y las versiones
/// nuevas que ofrece Windows Update (también las opcionales), para instalarlas desde aquí.
/// </summary>
public sealed class DriversState : INotifyPropertyChanged
{
    public static DriversState Current { get; } = new();

    private static readonly (DriverCategory Category, string Name, string Description)[] GroupInfo =
    [
        (DriverCategory.Missing, "Sin driver", "Windows no tiene driver para estas piezas, así que no funcionan o funcionan a medias."),
        (DriverCategory.Graphics, "Gráfica", "La tarjeta gráfica y la gráfica integrada del procesador."),
        (DriverCategory.Chipset, "Chipset y placa base", "El chipset, el Management Engine y los controladores de la placa. Muchos solo ponen nombre a los dispositivos."),
        (DriverCategory.Network, "Red", "Las tarjetas de red de cable y Wi-Fi."),
        (DriverCategory.Bluetooth, "Bluetooth", "La radio Bluetooth del equipo."),
        (DriverCategory.Audio, "Sonido", "La tarjeta de sonido y el audio de la gráfica (HDMI y DisplayPort)."),
        (DriverCategory.Storage, "Discos", "Las controladoras de los discos: SATA, NVMe y RAID."),
        (DriverCategory.Firmware, "BIOS y firmware", "La BIOS del equipo y el firmware de algunas piezas, cuando el fabricante lo publica para Windows."),
        (DriverCategory.Other, "Otros", "Cámara, lector de huellas, touchpad, USB, sensores y demás."),
    ];

    private DriverInventory? _inventory;
    private IReadOnlyList<WindowsDriverOffer> _offers = [];
    private List<UpdateItem> _items = [];
    private bool _scanning;
    private bool _searching;
    private bool _rebootNeeded;

    private DriversState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(TaskManager.IsBusy) or nameof(TaskManager.IsIdleAndOnline) or nameof(TaskManager.RunningLanes)) NotifyAll();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<DriverGroup> Groups { get; private set; } = [];
    public IReadOnlyList<string> Notes { get; private set; } = [];
    public bool HasNotes => Notes.Count > 0;
    public bool HasSearched { get; private set; }
    public string Error { get; private set; } = "";
    public bool HasError => Error.Length > 0;

    public bool HasUpdates => _items.Count > 0;
    /// <summary>Hasta la primera búsqueda sale «Buscar actualizaciones»; después, «Buscar otra vez».</summary>
    public bool NeedsSearch => !HasSearched;
    public bool IsUpToDate => HasSearched && _items.Count == 0 && !_searching;
    public int SelectedCount => _items.Count(i => i.IsChecked);
    public bool CanSearch => !_scanning && !_searching && TaskManager.Current.CanStartOnline(Checks.CheckLanes.Drivers);

    /// <summary>Si está leyendo los drivers del equipo («Ver los drivers»): mientras, no se busca.</summary>
    public bool IsReading => _scanning;

    /// <summary>Todavía no se han leído los drivers del equipo (al abrir la sección no se lee nada).</summary>
    public bool NeedsLoad => _inventory is null && !_scanning && !_searching;
    public bool CanInstall => SelectedCount > 0 && TaskManager.Current.IsIdleAndOnline;
    public string InstallText => SelectedCount > 0 ? $"Instalar {SelectedCount}" : "Instalar";

    /// <summary>«Dell Precision 3640 Tower · sobremesa · BIOS 1.43.0 del 01/06/2026».</summary>
    public string MachineText
    {
        get
        {
            if (_inventory?.Machine is not { } machine) return "";
            var bios = machine.BiosVersion.Length > 0
                ? $"BIOS {machine.BiosVersion}{(machine.BiosDate is { } date ? $" del {date.ToString("dd/MM/yyyy", MachineInfo.Spanish)}" : "")}"
                : "";
            return string.Join(" · ", new[] { machine.Name, machine.IsLaptop ? "portátil" : "sobremesa", bios }.Where(p => p.Length > 0));
        }
    }

    public string SummaryText
    {
        get
        {
            if (_scanning) return "Leyendo los drivers del equipo…";
            if (_searching) return "Buscando drivers nuevos en Windows Update… Puede tardar un par de minutos.";
            if (_inventory is null)
                return "Pulsa «Ver los drivers» para ver los que tiene el equipo, o «Buscar actualizaciones» para ver además si Windows Update tiene versiones nuevas.";
            var installed = Groups.Where(g => g.Category != DriverCategory.Missing).Sum(g => g.Rows.Count);
            var components = Groups.Count(g => g.Category != DriverCategory.Missing);
            var inventory = $"{MachineInfo.Plural(installed, "driver", "drivers")} en {MachineInfo.Plural(components, "componente", "componentes")}";
            if (!HasSearched) return $"{inventory}. Pulsa «Buscar actualizaciones» para ver si hay versiones nuevas.";
            if (_items.Count == 0) return "Windows Update no tiene drivers nuevos para este equipo.";
            var pending = _items.Count(i => i.CanSelect);
            if (pending == 0) return _rebootNeeded ? "Drivers instalados: falta reiniciar el equipo para terminar." : "Todos los drivers nuevos están instalados.";
            return $"{MachineInfo.Plural(pending, "driver nuevo", "drivers nuevos")} en Windows Update · {MachineInfo.Plural(SelectedCount, "marcado", "marcados")}.";
        }
    }

    /// <summary>Lee los drivers del equipo, sin buscar nada en internet (al pulsar «Ver los drivers»).</summary>
    public async Task LoadAsync()
    {
        if (_inventory is not null || _scanning || _searching) return;
        _scanning = true;
        NotifyAll();
        try
        {
            _inventory = await Task.Run(DriverScanner.Scan);
        }
        finally
        {
            _scanning = false;
        }
        Rebuild();
    }

    /// <summary>Vuelve a leer los drivers del equipo y pregunta a Windows Update qué versiones nuevas tiene.</summary>
    public async Task SearchAsync()
    {
        // Antes de tocar nada: si ya está buscando o leyendo, o choca con otra tarea, no se empieza.
        if (!CanSearch) return;
        DriverInventory? inventory = null;
        IReadOnlyList<WindowsDriverOffer>? offers = null;
        var error = "";
        _searching = true;
        Error = "";
        NotifyAll();

        var outcome = await TaskManager.Current.RunOnlineAsync("Buscar drivers nuevos", context =>
        {
            try
            {
                context.Report("Leyendo los drivers del equipo…");
                inventory = DriverScanner.Scan();
                offers = WindowsUpdate.SearchDrivers(context);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                error = ex.Message;
                throw;
            }
            return Task.CompletedTask;
        }, lane: Checks.CheckLanes.Drivers);

        _searching = false;
        if (inventory is not null) _inventory = inventory;
        if (outcome == TaskOutcome.Completed && offers is not null)
        {
            HasSearched = true;
            _offers = offers;
            _rebootNeeded = false;
            Log.Info(offers.Count == 0
                ? "Windows Update no tiene drivers nuevos para este equipo."
                : $"Windows Update tiene {MachineInfo.Plural(offers.Count, "driver nuevo", "drivers nuevos")}: {string.Join(", ", offers.Select(o => o.Model.Length > 0 ? o.Model : o.Update.Title))}.");
        }
        else if (outcome == TaskOutcome.Failed)
        {
            Error = error.Length > 0 ? error : "No se ha podido buscar drivers nuevos. El detalle está en el registro.";
        }
        Rebuild();
        if (outcome == TaskOutcome.Completed && offers is not null) RecordCheck();
    }

    /// <summary>Guarda el resultado para la lista de comprobaciones de Inicio.</summary>
    private void RecordCheck()
    {
        var pending = _items.Count(i => i.CanSelect);
        var missing = _inventory?.Devices.Count(d => d.Category == DriverCategory.Missing) ?? 0;
        var problems = new List<string>();
        if (pending > 0) problems.Add($"{MachineInfo.Plural(pending, "driver nuevo", "drivers nuevos")} sin instalar");
        if (missing > 0) problems.Add($"{MachineInfo.Plural(missing, "pieza", "piezas")} sin driver");
        if (pending == 0 && _rebootNeeded) problems.Add("falta reiniciar para terminar de instalarlos");
        Checks.CheckResults.Record(Checks.CheckResults.Drivers,
            problems.Count > 0 ? Checks.CheckStatus.Warning : Checks.CheckStatus.Good,
            problems.Count > 0 ? char.ToUpper(string.Join(", ", problems)[0]) + string.Join(", ", problems)[1..] + "."
                               : "Windows Update no tiene drivers nuevos.");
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

        var name = selected.Count == 1 ? "Instalar 1 driver" : $"Instalar {selected.Count} drivers";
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
        if (outcome == TaskOutcome.Failed) Error = UpdatesState.InstallError(error);

        var installed = results.Count(r => r.Succeeded);
        var failed = results.Count - installed;
        if (results.Count > 0)
        {
            var summary = $"Drivers: {MachineInfo.Plural(installed, "instalado", "instalados")}" + (failed > 0 ? $", {failed} con error" : "");
            if (failed > 0) Log.Warning(summary + ".");
            else Log.Success(summary + ".");
        }
        if (_rebootNeeded) Log.Info("Hay que reiniciar el equipo para terminar de instalar los drivers.");
        NotifyAll();
        if (results.Count > 0) RecordCheck();
    }

    private void Apply(UpdateInstallResult result)
    {
        if (_items.FirstOrDefault(i => ReferenceEquals(i.Source, result.Update)) is not { } item) return;
        item.State = !result.Succeeded ? UpdateItemState.Failed
            : result.RebootRequired ? UpdateItemState.NeedsReboot
            : UpdateItemState.Installed;
        item.Result = result.Message;
        if (result.RebootRequired) _rebootNeeded = true;
        NotifyAll();
    }

    // ---- Construir la lista ----

    private void Rebuild()
    {
        if (_inventory is not { } inventory)
        {
            NotifyAll();
            return;
        }

        // A qué dispositivo va cada driver de Windows Update: por su identificador de hardware o, si no, por el nombre.
        var offersByDevice = new Dictionary<DeviceDriver, List<WindowsDriverOffer>>();
        var unmatched = new List<WindowsDriverOffer>();
        foreach (var offer in _offers)
        {
            var device = inventory.Devices.FirstOrDefault(d => offer.HardwareId.Length > 0 &&
                             d.HardwareIds.Contains(offer.HardwareId, StringComparer.OrdinalIgnoreCase))
                         ?? inventory.Devices.FirstOrDefault(d => offer.Model.Length > 0 &&
                             d.Name.Equals(offer.Model, StringComparison.OrdinalIgnoreCase));
            if (device is null)
            {
                unmatched.Add(offer);
                continue;
            }
            if (!offersByDevice.TryGetValue(device, out var list)) offersByDevice[device] = list = [];
            list.Add(offer);
        }

        var items = new List<UpdateItem>();
        var rows = new List<(DriverCategory Category, DriverRow Row)>();

        // Las piezas sin driver, una a una; las demás, agrupadas por paquete de driver (mismo INF y versión). Los drivers
        // del chipset que solo ponen nombre a los dispositivos (varios INF del mismo paquete) van todos en una fila.
        foreach (var device in inventory.Devices.Where(d => d.Category == DriverCategory.Missing))
        {
            rows.Add((device.Category, BuildRow([device], OffersFor([device]), items)));
        }
        foreach (var group in inventory.Devices
                     .Where(d => d.Category != DriverCategory.Missing)
                     .GroupBy(d => (d.Category, Package: IsNamesOnly(d) ? $"solo-nombres|{d.Provider}"
                         : d.InfName.Length > 0 ? $"{d.InfName}|{d.Version}" : d.DeviceId)))
        {
            var devices = group.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            rows.Add((group.Key.Category, BuildRow(devices, OffersFor(devices), items)));
        }

        // Drivers de Windows Update para piezas que no se han podido identificar: van al componente de su clase.
        foreach (var offer in unmatched)
        {
            var updates = new List<UpdateItem> { NewItem(offer, items) };
            var title = offer.Model.Length > 0 ? offer.Model : offer.Update.Title;
            rows.Add((DriverScanner.CategoryOf(offer.DriverClass),
                new DriverRow(title, MachineInfo.JoinParts(offer.Manufacturer, "pieza que Windows Update ha encontrado en este equipo"),
                    $"Identificador de hardware: {offer.HardwareId}", DriverStatus.UpdateAvailable, "Versión nueva en Windows Update", updates)));
        }

        _items = items;
        Groups = GroupInfo
            .Select(g => new DriverGroup(g.Category, g.Name, g.Description, rows.Where(r => r.Category == g.Category)
                .Select(r => r.Row)
                .OrderBy(r => r.Status switch { DriverStatus.Problem => 0, DriverStatus.UpdateAvailable => 1, DriverStatus.Generic => 2, _ => 3 })
                .ThenBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToList()))
            .Where(g => g.Rows.Count > 0)
            .ToList();
        Notes = BuildNotes(inventory, offersByDevice.Keys.ToHashSet());
        NotifyAll();

        List<WindowsDriverOffer> OffersFor(IEnumerable<DeviceDriver> devices) =>
            devices.SelectMany(d => offersByDevice.GetValueOrDefault(d) ?? []).Distinct().ToList();
    }

    private DriverRow BuildRow(IReadOnlyList<DeviceDriver> devices, IReadOnlyList<WindowsDriverOffer> offers, List<UpdateItem> items)
    {
        var first = devices[0];
        var updates = offers.Select(o => NewItem(o, items)).ToList();
        var names = devices.Select(d => d.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();

        var namesOnly = devices.All(IsNamesOnly);
        var infs = devices.Select(d => d.InfName).Where(i => i.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var moreInfo = new List<string>();
        if (names.Count > 1) moreInfo.Add("Usan este driver:\n" + string.Join("\n", names.Select(n => $"· {n}")));
        if (infs.Count > 0) moreInfo.Add($"{(infs.Count == 1 ? "Archivo del driver" : "Archivos del driver")}: {string.Join(", ", infs)}");
        if (first.Date is { Year: < 2000 })
        {
            moreInfo.Add($"Fecha {first.Date.Value.ToString("dd/MM/yyyy", MachineInfo.Spanish)}: el fabricante la pone a propósito en los drivers que " +
                        "solo dan nombre a los dispositivos, para que cualquier otro driver tenga preferencia.");
        }
        if (first.HardwareIds.Count > 0) moreInfo.Add($"Identificador de hardware: {first.HardwareIds[0]}");

        var title = names[0];
        string detail;
        DriverStatus status;
        string statusText;
        if (first.Category == DriverCategory.Missing)
        {
            var vendor = VendorFromHardwareId(first.HardwareIds);
            detail = MachineInfo.JoinParts(vendor.Length > 0 ? $"De {vendor}" : "", first.HardwareIds.FirstOrDefault() ?? first.DeviceId);
            (status, statusText) = (DriverStatus.Problem, "Sin driver");
        }
        else
        {
            if (namesOnly && names.Count > 1) title = $"Chipset de {first.Provider}";
            // Con el driver básico, Windows no sabe ni el nombre de la gráfica: al menos, de qué marca es.
            var vendor = first.IsGeneric && first.Category == DriverCategory.Graphics ? VendorFromHardwareId(first.HardwareIds) : "";
            detail = MachineInfo.JoinParts(vendor.Length > 0 ? $"Gráfica de {vendor}" : "",
                first.IsGeneric ? (vendor.Length > 0 ? "driver de Windows" : "Driver de Windows") : first.Provider,
                VersionText(devices),
                DateText(first),
                namesOnly ? "solo pone nombre a los dispositivos" : "",
                names.Count > 1 ? $"{names.Count} dispositivos" : "");
            (status, statusText) = Assess(devices);
        }
        if (updates.Count > 0 && status is DriverStatus.Normal or DriverStatus.Generic)
        {
            (status, statusText) = (DriverStatus.UpdateAvailable, "Versión nueva en Windows Update");
        }
        return new DriverRow(title, detail, string.Join("\n\n", moreInfo), status, statusText, updates);
    }

    /// <summary>
    /// Los drivers del chipset que solo dan nombre a los dispositivos (no traen ningún programa): Intel les pone la fecha
    /// 18/07/1968 a propósito, para que cualquier otro driver tenga preferencia.
    /// </summary>
    private static bool IsNamesOnly(DeviceDriver device) => device.Category == DriverCategory.Chipset && device.Date is { Year: < 2000 };

    /// <summary>«versión 10.1.31.3», o «versiones 10.1.7.4 a 10.1.31.3» si la fila junta varios archivos.</summary>
    private static string VersionText(IReadOnlyList<DeviceDriver> devices)
    {
        var versions = devices.Select(d => d.Version).Where(v => v.Length > 0).Distinct()
            .OrderBy(v => Version.TryParse(v, out var parsed) ? parsed : new Version(0, 0)).ToList();
        return versions.Count switch
        {
            0 => "",
            1 => $"versión {versions[0]}",
            _ => $"versiones {versions[0]} a {versions[^1]}",
        };
    }

    /// <summary>
    /// La fecha del driver, salvo las que no significan nada: la de 1968 de los drivers que solo ponen nombre y la del
    /// 21/06/2006 que Windows pone a todos sus drivers de serie.
    /// </summary>
    private static string DateText(DeviceDriver device) => device.Date switch
    {
        null or { Year: < 2000 } => "",
        { Year: 2006, Month: 6, Day: 21 } when device.IsGeneric => "",
        { } date => $"del {date.ToString("dd/MM/yyyy", MachineInfo.Spanish)}",
    };

    /// <summary>Si alguna pieza falla o usa un driver genérico donde debería llevar el de su fabricante.</summary>
    private static (DriverStatus, string) Assess(IReadOnlyList<DeviceDriver> devices)
    {
        if (devices.FirstOrDefault(d => d.ErrorCode != 0) is { } broken)
        {
            return (DriverStatus.Problem, $"No funciona bien: {DeviceHealth.Describe((ulong)broken.ErrorCode)}");
        }
        var device = devices[0];
        if (!device.IsGeneric) return (DriverStatus.Normal, "");
        return device.Category switch
        {
            // «Adaptador de pantalla básico de Microsoft»: sin aceleración, sin la resolución correcta y sin varias pantallas.
            DriverCategory.Graphics => (DriverStatus.Problem, "Driver básico de Windows: falta el de la gráfica"),
            // El sonido de la placa (HDAUDIO) con el driver genérico pierde el panel del fabricante y a veces conectores.
            DriverCategory.Audio when device.Bus.Equals("HDAUDIO", StringComparison.OrdinalIgnoreCase) =>
                (DriverStatus.Generic, "Driver genérico de Windows"),
            _ => (DriverStatus.Normal, ""),
        };
    }

    private UpdateItem NewItem(WindowsDriverOffer offer, List<UpdateItem> items)
    {
        var isFirmware = offer.DriverClass.Equals("Firmware", StringComparison.OrdinalIgnoreCase);
        var title = offer.Version.Length > 0 ? $"Versión {offer.Version} de Windows Update" : "Versión nueva de Windows Update";
        var detail = MachineInfo.JoinParts(
            offer.Date is { } date ? $"del {date.ToString("dd/MM/yyyy", MachineInfo.Spanish)}" : "",
            offer.SizeText,
            offer.IsOptional ? "opcional" : "",
            offer.Update.MayRequireReboot ? "pide reiniciar" : "",
            isFirmware ? "BIOS: no apagues ni desenchufes el equipo mientras se instala" : "");
        // Las opcionales y la BIOS salen sin marcar: las primeras porque Microsoft no las recomienda si no hay
        // problemas; la BIOS, porque un corte de luz a mitad puede dejar la placa inservible.
        var item = new UpdateItem(title, detail, offer.Update, !offer.IsOptional && !isFirmware, SelectionChanged)
        {
            // En pantalla va debajo de su pieza; el Narrador, que lee la casilla suelta, necesita también el nombre.
            SpokenName = $"{offer.Update.Title}: {title}",
        };
        items.Add(item);
        return item;
    }

    /// <summary>Los avisos de la cabecera. withOffers: las piezas para las que Windows Update tiene un driver.</summary>
    private IReadOnlyList<string> BuildNotes(DriverInventory inventory, IReadOnlySet<DeviceDriver> withOffers)
    {
        var notes = new List<string>();
        var missing = inventory.Devices.Where(d => d.Category == DriverCategory.Missing).ToList();
        if (missing.Count > 0)
        {
            var notFound = missing.Count(d => !withOffers.Contains(d));
            var text = MachineInfo.Plural(missing.Count, "pieza sin driver", "piezas sin driver");
            var theirs = missing.Count == 1 ? "su driver" : "sus drivers";
            notes.Add(!HasSearched ? $"{text}: pulsa «Buscar actualizaciones» para ver si Windows Update tiene {theirs}."
                : notFound == 0 ? $"{text}: Windows Update tiene {theirs}, más abajo."
                : notFound == missing.Count ? $"{text} y Windows Update no tiene {theirs}: mira en la web del fabricante del equipo."
                : $"{text}; para {notFound} de ellas, Windows Update no tiene driver: mira en la web del fabricante del equipo.");
        }
        if (inventory.Devices.Any(d => d.Category == DriverCategory.Graphics && d.IsGeneric))
        {
            notes.Add("La gráfica funciona con el driver básico de Windows: sin aceleración, sin la resolución correcta y sin juegos. Hace falta el de su " +
                      "fabricante: búscalo en Windows Update o, si es de NVIDIA, AMD o Intel, en su tarjeta, más abajo.");
        }
        var broken = inventory.Devices.Count(d => d.Category != DriverCategory.Missing && d.ErrorCode != 0);
        if (broken > 0) notes.Add($"{MachineInfo.Plural(broken, "pieza no funciona bien", "piezas no funcionan bien")}: mira su aviso en la lista.");
        return notes;
    }

    /// <summary>El fabricante de una pieza sin driver, por el código de fabricante de su identificador (VEN_8086 = Intel).</summary>
    private static string VendorFromHardwareId(IReadOnlyList<string> ids)
    {
        foreach (var id in ids)
        {
            var index = id.IndexOf("VEN_", StringComparison.OrdinalIgnoreCase);
            if (index < 0) index = id.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
            if (index < 0 || id.Length < index + 8) continue;
            return id.Substring(index + 4, 4).ToUpperInvariant() switch
            {
                "8086" or "8087" => "Intel",
                "1022" or "1002" => "AMD",
                "10DE" => "NVIDIA",
                "10EC" or "0BDA" => "Realtek",
                "14E4" or "0A5C" => "Broadcom",
                "168C" or "0CF3" or "17CB" => "Qualcomm",
                "14C3" or "0E8D" => "MediaTek",
                "1B21" => "ASMedia",
                "1912" => "Renesas",
                "1969" => "Qualcomm Atheros",
                "144D" => "Samsung",
                "06CB" or "138A" => "Synaptics",
                "04F3" => "ELAN",
                "27C6" => "Goodix (lector de huellas)",
                _ => "",
            };
        }
        return "";
    }

    private void SelectionChanged()
    {
        foreach (var name in new[] { nameof(SelectedCount), nameof(CanInstall), nameof(InstallText), nameof(SummaryText) }) Notify(name);
    }

    private void NotifyAll() => Notify("");

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
