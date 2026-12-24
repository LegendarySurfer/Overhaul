using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;

namespace Overhaul.Services.Maintenance;

/// <summary>
/// Una casilla de Liberar espacio. Cleaners son los limpiadores de Windows que la forman (claves de VolumeCaches);
/// Slow, si tarda en calcularse (se calcula la última); Warning, lo que se pierde al borrarlo (sale al confirmar);
/// NotWithUpdatePending, si no se marca sola mientras Windows tiene una actualización a medio instalar.
/// </summary>
public sealed record SpaceCleanup(string Id, string Name, string Description, bool Recommended, string[] Cleaners,
    bool Slow = false, string? Warning = null, bool NotWithUpdatePending = false);

public static class SpaceCleanupCatalog
{
    private static readonly string Drive = WindowsCleaners.SystemVolume.TrimEnd('\\');

    /// <summary>
    /// Lo que Overhaul ofrece borrar, en el orden en que sale. Se dejan fuera a propósito los limpiadores que borran cosas
    /// que se pueden echar de menos: la carpeta Descargas (DownloadsFolder), los archivos para restablecer Windows
    /// (Windows ESD installation files), los idiomas (Language Pack), los drivers anteriores (Device Driver Packages),
    /// las versiones del Historial de archivos (User file versions) y otros que ya no sirven en Windows 10 y 11.
    /// Vienen marcadas (Recommended) solo las que se borran sin perder nada.
    /// </summary>
    public static IReadOnlyList<SpaceCleanup> All { get; } =
    [
        new("temporales", "Archivos temporales",
            "Lo que dejan los programas y Windows en las carpetas temporales y nadie ha usado en la última semana.",
            true, ["Temporary Files"]),
        new("windows-old", "Instalación anterior de Windows (Windows.old)",
            "La copia de la versión anterior que Windows guarda después de una actualización grande, por si quieres volver a ella.",
            false, ["Previous Installations"],
            Warning: $"Después ya no se podrá volver a la versión anterior de Windows. Si desde la actualización te falta algún archivo, búscalo antes en {Drive}\\Windows.old."),
        new("windows-update", "Limpieza de Windows Update",
            "Versiones antiguas de las actualizaciones que ya no hacen falta. Es lo que más tarda.",
            true, ["Update Cleanup"], Slow: true,
            Warning: "La limpieza de Windows Update puede tardar bastantes minutos."),
        new("optimizacion-distribucion", "Optimización de distribución",
            "Actualizaciones que el equipo guarda para pasárselas a otros equipos de la red.",
            true, ["Delivery Optimization Files"]),
        new("restos-instalacion", "Restos de instalar y actualizar Windows",
            "Archivos temporales y registros que dejan la instalación, las actualizaciones y el restablecimiento de Windows.",
            true, ["Temporary Setup Files", "Windows Upgrade Log Files", "Setup Log Files", "Upgrade Discarded Files",
                "Windows Reset Log Files", "Active Setup Temp Folders", "Old ChkDsk Files"], NotWithUpdatePending: true),
        new("informes-errores", "Informes de errores",
            "Informes de fallos de programas que Windows guarda para enviarlos a Microsoft, y los registros del Centro de opiniones.",
            true, ["Windows Error Reporting Files", "Feedback Hub Archive log files", "Diagnostic Data Viewer database files"]),
        new("miniaturas", "Miniaturas",
            "Las vistas previas de fotos y vídeos del Explorador de archivos. Se vuelven a crear solas.",
            true, ["Thumbnail Cache"]),
        new("sombreadores", "Caché de sombreadores de DirectX",
            "Lo que guardan los juegos y la tarjeta gráfica para arrancar antes. Se vuelve a crear sola.",
            true, ["D3D Shader Cache"]),
        new("defender", "Archivos de Microsoft Defender",
            "Archivos que deja el antivirus de Windows al analizar el equipo.",
            true, ["Windows Defender"]),
        new("otros", "Otros restos",
            "Caché de Internet Explorer, controles descargados, páginas sin conexión, contenido de demostración de las tiendas y BranchCache.",
            true, ["Internet Cache Files", "Downloaded Program Files", "Offline Pages Files", "RetailDemo Offline Content", "BranchCache"]),
        new("papelera", "Papelera de reciclaje",
            $"Lo que has borrado de {Drive} y sigue en la papelera. Las papeleras de las demás unidades no se tocan.",
            false, ["Recycle Bin"],
            Warning: "Lo que hay en la papelera ya no se podrá recuperar."),
        new("volcados", "Volcados de memoria",
            "Lo que guarda Windows cuando el equipo se cuelga con una pantalla azul. Solo sirve para averiguar el motivo.",
            false, ["System error memory dump files", "System error minidump files"]),
    ];
}

/// <summary>Una casilla de Liberar espacio en este equipo: cuánto ocupa lo suyo y si está marcada.</summary>
public sealed class FreeSpaceItem(SpaceCleanup cleanup, IReadOnlyList<string> cleaners, bool isChecked, Action<FreeSpaceItem> changed)
    : INotifyPropertyChanged
{
    private bool _isChecked = isChecked;
    private bool _uncheckedForUpdate;
    private bool _stopped;
    private readonly Dictionary<string, CleanerResult> _results = new(StringComparer.OrdinalIgnoreCase);

    public event PropertyChangedEventHandler? PropertyChanged;

    public SpaceCleanup Cleanup { get; } = cleanup;

    /// <summary>Los limpiadores de la casilla que hay en este Windows.</summary>
    public IReadOnlyList<string> Cleaners { get; } = cleaners;

    public string Name => Cleanup.Name;
    public string Description => Cleanup.Description;

    public bool IsMeasured => _results.Count == Cleaners.Count;
    public long Bytes => _results.Values.Sum(r => r.Bytes);
    public bool HasSomething => IsMeasured && Bytes > 0;

    /// <summary>No se ha podido calcular ninguno de sus limpiadores.</summary>
    public bool Failed => IsMeasured && _results.Values.All(r => r.Failed);

    /// <summary>No se ha podido calcular alguno de sus limpiadores (o ninguno).</summary>
    public bool HasProblem => IsMeasured && _results.Values.Any(r => r.Failed);

    /// <summary>Windows tiene una actualización a medio instalar y esto la puede estropear (ver NotWithUpdatePending).</summary>
    public bool UpdatePending { get; private set; }

    public string SizeText => !IsMeasured ? (_stopped ? "Sin calcular" : "Calculando…")
        : Failed ? "No se ha podido calcular" : Bytes > 0 ? FreeSpaceState.FormatSize(Bytes) : "Nada";

    public string? Tooltip => HasProblem
        ? string.Join("\n", _results.Values.Where(r => r.Failed).Select(r => $"{r.Key}: {r.Problem}"))
        : null;

    /// <summary>Un aviso debajo de la descripción.</summary>
    public string? Note => UpdatePending ? "Windows tiene una actualización a medio instalar: reinicia el equipo antes de borrar esto."
        : HasProblem && !Failed ? "Una parte no se ha podido calcular: puede ocupar más."
        : null;

    public bool HasNote => Note is not null;

    /// <summary>Lo que lee el Narrador de la casilla, además del nombre.</summary>
    public string HelpText => Note is null ? SizeText : $"{SizeText}. {Note}";

    /// <summary>Lo que sale al confirmar si está marcada.</summary>
    public string? Warning => UpdatePending
        ? "Windows tiene una actualización a medio instalar: borrar sus restos antes de reiniciar puede estropearla."
        : Cleanup.Warning;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (_isChecked == value) return;
            _isChecked = value;
            Notify();
            changed(this);
        }
    }

    /// <summary>Lo que ocupa lo de uno de sus limpiadores.</summary>
    internal long BytesOf(string key) => _results.TryGetValue(key, out var result) ? result.Bytes : 0;

    internal void Reset()
    {
        _results.Clear();
        _stopped = false;
        NotifySize();
    }

    /// <summary>El cálculo se ha cancelado o ha fallado antes de llegar a esta casilla.</summary>
    internal void Stopped()
    {
        _stopped = true;
        NotifySize();
    }

    /// <summary>
    /// Si hay una actualización a medio instalar y la casilla es de las que la pueden estropear, avisa y la desmarca (una
    /// sola vez y sin guardarlo: si se vuelve a marcar, se respeta).
    /// </summary>
    internal void SetUpdatePending(bool pending)
    {
        pending &= Cleanup.NotWithUpdatePending;
        if (UpdatePending == pending) return;
        UpdatePending = pending;
        if (pending && _isChecked && !_uncheckedForUpdate)
        {
            _uncheckedForUpdate = true;
            _isChecked = false;
            Notify(nameof(IsChecked));
        }
        NotifySize();
    }

    internal void Measured(CleanerResult result)
    {
        _results[result.Key] = result;
        NotifySize();
    }

    private void NotifySize()
    {
        foreach (var name in new[] { nameof(IsMeasured), nameof(Bytes), nameof(HasSomething), nameof(Failed), nameof(HasProblem),
                     nameof(SizeText), nameof(Tooltip), nameof(Note), nameof(HasNote), nameof(HelpText), nameof(Warning) })
        {
            Notify(name);
        }
    }

    public override string ToString() => Name;

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// Estado de Mantenimiento › Liberar espacio: cuánto ocupa lo que se puede borrar de la unidad de Windows, qué borrar
/// (se recuerda en datos\ajustes.json) y borrarlo con los limpiadores de Windows (ver WindowsCleaners).
/// </summary>
public sealed class FreeSpaceState : INotifyPropertyChanged
{
    public static FreeSpaceState Current { get; } = new();

    private const string ScanTask = "Calcular el espacio que se puede liberar";
    private List<FreeSpaceItem> _items = [];
    private Dictionary<string, bool>? _choices;

    private FreeSpaceState()
    {
        TaskManager.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TaskManager.IsBusy)) NotifySelection();
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<FreeSpaceItem> Items => _items;
    public bool IsScanning { get; private set; }
    public bool IsScanned { get; private set; }
    public string Error { get; private set; } = "";
    public bool HasError => Error.Length > 0;
    public string ScanStatus { get; private set; } = "";

    public bool IsNotAdministrator { get; } = !Elevation.IsAdministrator();

    // ---- La unidad de Windows ----

    public string Drive { get; } = WindowsCleaners.SystemVolume.TrimEnd('\\');
    public long FreeBytes { get; private set; }
    public long TotalBytes { get; private set; }
    public double UsedPercent => TotalBytes > 0 ? 100.0 * (TotalBytes - FreeBytes) / TotalBytes : 0;
    public bool IsLow => TotalBytes > 0 && (FreeBytes < 10_000_000_000 || FreeBytes < TotalBytes / 10);

    public string DriveText => TotalBytes > 0
        ? $"{Drive} tiene {FormatSize(FreeBytes)} libres de {FormatSize(TotalBytes)}."
        : $"No se ha podido ver cuánto espacio libre tiene {Drive}.";

    // ---- Lo marcado ----

    public long SelectedBytes => _items.Where(i => i.IsChecked && i.HasSomething).Sum(i => i.Bytes);
    public long AvailableBytes => _items.Where(i => i.HasSomething).Sum(i => i.Bytes);
    public bool CanClean => SelectedBytes > 0 && !IsScanning && TaskManager.Current.IsIdle;
    public bool CanRescan => !IsScanning && TaskManager.Current.IsIdle;
    public bool HasItems => _items.Count > 0;

    /// <summary>Sin calcular todavía: arriba sale «Calcular» (en acento); después, «Buscar otra vez» y «Liberar».</summary>
    public bool NeedsScan => !HasItems;

    public string CleanText => SelectedBytes > 0 ? $"Liberar {FormatSize(SelectedBytes)}" : "Liberar";

    /// <summary>Las casillas que se van a borrar (marcadas y con algo).</summary>
    public List<FreeSpaceItem> Selected => _items.Where(i => i.IsChecked && i.HasSomething).ToList();

    public string SummaryText =>
        HasError && !IsScanning ? "Falta calcular cuánto se puede liberar."
        : IsScanning ? (ScanStatus.Length > 0 ? ScanStatus : "Calculando cuánto se puede liberar…")
        : !IsScanned ? "Pulsa «Calcular» para ver cuánto se puede liberar."
        : AvailableBytes == 0 ? "No hay nada que liberar: está todo limpio."
        : SelectedBytes == 0 ? $"Se pueden liberar hasta {FormatSize(AvailableBytes)}; marca lo que quieras borrar."
        : SelectedBytes == AvailableBytes ? $"Con lo marcado se liberan {FormatSize(SelectedBytes)}."
        : $"Con lo marcado se liberan {FormatSize(SelectedBytes)} (hasta {FormatSize(AvailableBytes)} marcándolo todo).";

    // ---- Resultado de lo último que se ha hecho ----

    public string Result { get; private set; } = "";
    public bool HasResult => Result.Length > 0;
    public bool Succeeded { get; private set; }

    /// <summary>Al abrir la pestaña solo se mira el espacio libre de la unidad: calcular se hace al pulsar el botón.</summary>
    public void ShowDrive() => RefreshDrive();

    /// <summary>
    /// Calcula cuánto ocupa cada cosa (al pulsar Calcular, y otra vez después de borrar). Cuenta como una tarea
    /// más (sale en la barra de abajo y se puede cancelar), porque usa lo mismo de Windows que Reparar Windows (DISM): si
    /// hay otra en marcha, espera a que termine.
    /// </summary>
    public async Task ScanAsync()
    {
        RefreshDrive();
        if (IsScanning) return;
        IsScanning = true;
        IsScanned = false;
        Error = "";
        ScanStatus = "";
        NotifyAll();
        try
        {
            if (_items.Count == 0)
            {
                var installed = await Task.Run(() => WindowsCleaners.Installed());
                _choices ??= await Task.Run(LoadChoices);
                _items = SpaceCleanupCatalog.All
                    .Select(c => (Cleanup: c, Cleaners: c.Cleaners.Where(installed.Contains).ToList()))
                    .Where(c => c.Cleaners.Count > 0)
                    .Select(c => new FreeSpaceItem(c.Cleanup, c.Cleaners,
                        _choices.TryGetValue(c.Cleanup.Id, out var clean) ? clean : c.Cleanup.Recommended, ItemChanged))
                    .ToList();
                Notify(nameof(Items));
            }
            var updatePending = await Task.Run(UpdatePending);
            foreach (var item in _items)
            {
                item.Reset();
                item.SetUpdatePending(updatePending);
            }
            NotifySelection();

            if (TaskManager.Current.IsBusy)
            {
                // Con varias tareas que se van relevando, el texto se rehace en cada cambio: no nombra una que ya ha acabado.
                void Waiting()
                {
                    if (!TaskManager.Current.IsBusy) return;
                    ScanStatus = TaskManager.Current.Count == 1
                        ? $"Esperando a que termine «{TaskManager.Current.Title}»…"
                        : "Esperando a que terminen las tareas en curso…";
                    NotifySelection();
                }
                void Changed(object? sender, PropertyChangedEventArgs e)
                {
                    if (e.PropertyName is nameof(TaskManager.Count) or nameof(TaskManager.Title)) Waiting();
                }
                TaskManager.Current.PropertyChanged += Changed;
                try
                {
                    while (TaskManager.Current.IsBusy)
                    {
                        Waiting();
                        await TaskManager.Current.WhenIdleAsync();
                    }
                }
                finally
                {
                    TaskManager.Current.PropertyChanged -= Changed;
                }
            }

            // Lo lento (la limpieza de Windows Update), al final, para que lo demás salga cuanto antes.
            var order = _items.OrderBy(i => i.Cleanup.Slow).SelectMany(i => i.Cleaners.Select(key => (Item: i, Key: key))).ToList();
            var owners = order.ToDictionary(o => o.Key, o => o.Item, StringComparer.OrdinalIgnoreCase);
            var dispatcher = Application.Current.Dispatcher;
            var started = DateTime.Now;
            var measured = 0;
            ScanStatus = order.Count > 0 ? $"Calculando: {order[0].Item.Name}…" : "";
            NotifySelection();
            var outcome = await TaskManager.Current.RunAsync(ScanTask, async context =>
            {
                context.Report(ScanStatus, 0);
                await WindowsCleaners.Measure(order.Select(o => o.Key).ToList(), result => dispatcher.Invoke(() =>
                {
                    var item = owners[result.Key];
                    item.Measured(result);
                    if (result.Failed) Log.Warning($"Liberar espacio: «{result.Key}» no se ha podido calcular: {result.Problem}.");
                    var next = order.FirstOrDefault(o => !o.Item.IsMeasured).Item;
                    ScanStatus = next is null ? "" : $"Calculando: {next.Name}…";
                    context.Report(next is null ? "Terminando…" : ScanStatus, 100.0 * ++measured / order.Count);
                    NotifySelection();
                }), context.Token);
            });

            if (outcome == TaskOutcome.Completed)
            {
                IsScanned = true;
                Log.Debug($"Liberar espacio: calculado en {(DateTime.Now - started).TotalSeconds:0} s; " +
                          string.Join(", ", _items.Select(i => $"{i.Name} {i.SizeText}")) + ".");
            }
            else
            {
                foreach (var item in _items.Where(i => !i.IsMeasured)) item.Stopped();
                Error = outcome switch
                {
                    TaskOutcome.Cancelled => "Se ha cancelado el cálculo de cuánto se puede liberar.",
                    TaskOutcome.Rejected => "No se ha podido calcular cuánto se puede liberar: hay otra tarea en marcha.",
                    _ => "No se ha podido calcular cuánto se puede liberar; el motivo está en el registro.",
                };
            }
        }
        catch (Exception ex)
        {
            Error = $"No se ha podido calcular cuánto se puede liberar: {ex.Message.TrimEnd('.')}.";
            Log.Error(Error.TrimEnd('.'), ex);
        }
        finally
        {
            IsScanning = false;
            ScanStatus = "";
            NotifyAll();
        }
    }

    /// <summary>Borra lo marcado con los limpiadores de Windows y vuelve a calcular.</summary>
    public async Task CleanAsync()
    {
        var items = Selected;
        if (items.Count == 0) return;
        var keys = items.SelectMany(i => i.Cleaners.Select(key => (Item: i, Key: key))).ToList();
        var results = new List<CleanerResult>();
        RefreshDrive();
        var before = FreeBytes;
        SetResult("", true);

        var outcome = await TaskManager.Current.RunAsync("Liberar espacio", async context =>
        {
            // El progreso se reparte según lo que ocupa cada limpiador (cada uno cuenta al menos un poco).
            var weights = keys.Select(k => (double)Math.Max(k.Item.BytesOf(k.Key), 1_000_000)).ToList();
            var total = weights.Sum();
            await WindowsCleaners.Clean(keys.Select(k => k.Key).ToList(), results, (index, fraction) =>
            {
                // fraction null: el limpiador vuelve a medir antes de borrar (puede tardar).
                var done = weights.Take(index).Sum() + weights[index] * (fraction ?? 0);
                var item = keys[index].Item;
                var position = items.IndexOf(item) + 1;
                var verb = fraction is null ? "Preparando" : "Borrando";
                context.Report($"{verb}: {item.Name} ({position} de {items.Count})…", 100 * done / total);
            }, context.Token);
        });

        if (outcome == TaskOutcome.Rejected) return;
        RefreshDrive();
        var freed = Math.Max(0, FreeBytes - before);
        var failed = items.Where(i => results.Any(r => r.Failed && i.Cleaners.Contains(r.Key, StringComparer.OrdinalIgnoreCase)))
            .Select(i => i.Name).ToList();
        foreach (var result in results)
        {
            if (result.Failed) Log.Warning($"Liberar espacio: «{result.Key}» no se ha podido limpiar: {result.Problem}.");
            else if (result.Cancelled) Log.Info($"Liberar espacio: «{result.Key}» cancelado; había liberado {FormatSize(result.Bytes)}.");
            else Log.Debug($"Liberar espacio: «{result.Key}» ha liberado {FormatSize(result.Bytes)}.");
        }

        var freedText = freed >= 1_000_000 ? $"se han liberado {FormatSize(freed)}" : "apenas ha cambiado el espacio libre";
        var text = outcome switch
        {
            TaskOutcome.Cancelled => $"Cancelado; hasta entonces {freedText}.",
            TaskOutcome.Failed => "Algo ha fallado al liberar espacio; el motivo está en el registro.",
            _ when failed.Count > 0 => $"Hecho: {freedText}. No se ha podido limpiar del todo: {string.Join(", ", failed)} (el motivo está en el registro).",
            _ => $"Listo: {freedText}. {DriveText}",
        };
        SetResult(text, outcome == TaskOutcome.Completed && failed.Count == 0);
        if (outcome == TaskOutcome.Completed) Log.Success($"Liberar espacio: {text}");
        await ScanAsync();
    }

    private void RefreshDrive()
    {
        try
        {
            var drive = new DriveInfo(WindowsCleaners.SystemVolume);
            FreeBytes = drive.AvailableFreeSpace;
            TotalBytes = drive.TotalSize;
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido ver el espacio libre de {Drive}: {ex.Message}");
            FreeBytes = TotalBytes = 0;
        }
        foreach (var name in new[] { nameof(FreeBytes), nameof(TotalBytes), nameof(UsedPercent), nameof(IsLow), nameof(DriveText) }) Notify(name);
    }

    private void ItemChanged(FreeSpaceItem item)
    {
        if (_choices is null) return;
        _choices[item.Cleanup.Id] = item.IsChecked;
        SaveChoices();
        NotifySelection();
    }

    private void SetResult(string text, bool good)
    {
        Result = text;
        Succeeded = good;
        foreach (var name in new[] { nameof(Result), nameof(HasResult), nameof(Succeeded) }) Notify(name);
    }

    /// <summary>
    /// Windows tiene una actualización a medio instalar que espera un reinicio: lo que mira Reparar Windows y, además, el
    /// aviso de reinicio de Windows Update (por ejemplo, una actualización grande ya preparada).
    /// </summary>
    private static bool UpdatePending()
    {
        if (WindowsRepair.RestartPending()) return true;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
            return key is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Tamaño para la lista: en GB a partir de 1 GB, en MB por debajo y en KB si no llega a 1 MB.</summary>
    public static string FormatSize(long bytes) => bytes >= 1_000_000
        ? ByteSize.Capacity(bytes)
        : Math.Max(1, bytes / 1000).ToString(MachineInfo.Spanish) + " KB";

    // ---- Lo marcado y desmarcado, en datos\ajustes.json ----

    /// <summary>Las casillas que se han marcado para borrar y las que se han desmarcado (las demás, como venga en la lista).</summary>
    private sealed record SavedChoices(List<string> Clean, List<string> Keep);

    private static Dictionary<string, bool> LoadChoices()
    {
        var choices = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var saved = Settings.Read<SavedChoices>(Settings.FreeSpace);
            foreach (var id in saved?.Clean ?? []) choices[id] = true;
            foreach (var id in saved?.Keep ?? []) choices[id] = false;
        }
        catch (Exception ex)
        {
            Log.Warning($"No se ha podido leer qué borrar al liberar espacio: {ex.Message}");
        }
        return choices;
    }

    private void SaveChoices()
    {
        if (_choices is null) return;
        try
        {
            var saved = new SavedChoices(
                _choices.Where(c => c.Value).Select(c => c.Key).Order(StringComparer.Ordinal).ToList(),
                _choices.Where(c => !c.Value).Select(c => c.Key).Order(StringComparer.Ordinal).ToList());
            Settings.Write(Settings.FreeSpace, saved);
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido guardar qué borrar al liberar espacio: {ex.Message}");
        }
    }

    private void NotifySelection()
    {
        foreach (var name in new[] { nameof(SelectedBytes), nameof(AvailableBytes), nameof(CanClean), nameof(CanRescan), nameof(CleanText),
                     nameof(SummaryText), nameof(ScanStatus) })
        {
            Notify(name);
        }
    }

    private void NotifyAll()
    {
        foreach (var name in new[] { nameof(Items), nameof(HasItems), nameof(IsScanning), nameof(IsScanned), nameof(Error), nameof(HasError),
                     nameof(NeedsScan) })
        {
            Notify(name);
        }
        NotifySelection();
    }

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
