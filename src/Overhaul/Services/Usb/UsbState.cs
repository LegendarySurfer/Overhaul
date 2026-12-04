using System.ComponentModel;

namespace Overhaul.Services.Usb;

/// <summary>Un disco USB preparado para mostrar.</summary>
public sealed record UsbDiskView(
    UsbDisk Disk,
    string Title,
    string Details,
    string VentoyText,
    string VentoyNote,
    bool HasVentoy,
    bool UpdateAvailable,
    bool HostsOverhaul,
    IReadOnlyList<string> PartitionLines,
    bool CanPrepare,
    string PrepareNote,
    UsbPrepareForm? Form)
{
    public bool HasVentoyNote => VentoyNote.Length > 0;
    public bool HasPrepareNote => PrepareNote.Length > 0;
    public bool HasForm => Form is not null;
    public bool ShowPrepareButton => Form is null;
}

/// <summary>Estado de la sección Preparar USB: discos USB conectados y versiones de Ventoy (publicada y descargada).</summary>
public sealed class UsbState : INotifyPropertyChanged
{
    public static UsbState Current { get; } = new();

    private List<UsbDisk> _disks = [];
    private UsbPrepareForm? _form;
    private bool _firstScanDone;
    private bool _latestChecked;
    private int _scan;

    private UsbState() { }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<UsbDiskView> Disks { get; private set; } = [];
    public bool IsScanning { get; private set; }
    public bool ShowNoDisks => !IsScanning && Disks.Count == 0;
    public VentoyRelease? Latest { get; private set; }
    public LocalVentoy? Local { get; private set; }
    public string LatestText { get; private set; } = "Comprobando la última versión de Ventoy…";

    public string LocalText => Local is null
        ? "Todavía no se ha descargado."
        : $"Descargada: versión {Local.Version}, en tools\\ventoy.";

    public bool CanDownload => Latest is not null && (Local is null || VentoyDownloads.IsNewer(Latest.Version, Local.Version));
    public string DownloadText => Latest is null ? "Descargar Ventoy" : $"Descargar Ventoy {Latest.Version}";

    /// <summary>Al abrir la sección: mira qué hay descargado, busca los USB y consulta la última versión (una vez por sesión).</summary>
    public async Task OpenAsync()
    {
        Local = await Task.Run(VentoyDownloads.FindLocal);
        Refresh();
        var scan = RefreshDisksAsync();
        if (!_latestChecked) await CheckLatestAsync();
        await scan;
    }

    public async Task CheckLatestAsync()
    {
        _latestChecked = true;
        LatestText = "Comprobando la última versión de Ventoy…";
        Refresh();
        try
        {
            Latest = await VentoyDownloads.GetLatestAsync(CancellationToken.None);
            LatestText = $"Última versión publicada: {Latest.Version}, del {Latest.Published:dd/MM/yyyy}.";
            Log.Debug($"Última versión de Ventoy: {Latest.Version} ({Latest.ZipUrl}).");
        }
        catch (Exception ex)
        {
            _latestChecked = false; // Se reintenta la próxima vez que se abra la sección.
            var reason = ex is TaskCanceledException ? "GitHub no ha respondido a tiempo" : ex.Message;
            LatestText = $"No se ha podido consultar la última versión en GitHub ({reason}).";
            Log.Warning(LatestText);
        }
        Refresh();
    }

    /// <summary>Vuelve a buscar los discos USB. No hace nada mientras haya una tarea en curso.</summary>
    public async Task RefreshDisksAsync()
    {
        if (TaskManager.Current.IsBusy) return;
        var scan = ++_scan;
        IsScanning = true;
        Refresh();
        try
        {
            var disks = await Task.Run(UsbDisks.Detect);
            if (scan != _scan) return; // Ya hay una búsqueda más reciente.
            LogChanges(disks);
            _disks = disks;
            // Si el USB del formulario ya no está (o ha cambiado), el formulario se cierra.
            if (_form is { } form && !disks.Any(d => SameDisk(d, form.Disk))) _form = null;
        }
        catch (Exception ex)
        {
            Log.Error("No se han podido detectar los discos USB", ex);
        }
        finally
        {
            if (scan == _scan)
            {
                IsScanning = false;
                Refresh();
            }
        }
    }

    public async Task DownloadAsync()
    {
        if (Latest is not { } release) return;
        LocalVentoy? downloaded = null;
        await TaskManager.Current.RunAsync($"Descargar Ventoy {release.Version}",
            async context => downloaded = await VentoyDownloads.DownloadAsync(release, context));
        Local = downloaded ?? await Task.Run(VentoyDownloads.FindLocal);
        Refresh();
    }

    // ---- Preparar un USB ----

    /// <summary>La versión de Ventoy más reciente que se puede instalar: la publicada o, sin conexión, la descargada.</summary>
    private string? NewestVentoy =>
        Latest is { } latest && (Local is null || !VentoyDownloads.IsNewer(Local.Version, latest.Version)) ? latest.Version : Local?.Version;

    /// <summary>Abre el formulario «Preparar este USB» de un disco (y cierra el de otro, si lo había).</summary>
    public void OpenForm(UsbDisk disk)
    {
        if (disk.HostsOverhaul || disk.IsReadOnly) return;
        _form = new UsbPrepareForm(disk, NewestVentoy);
        Refresh();
    }

    public void CloseForm()
    {
        _form = null;
        Refresh();
    }

    /// <summary>
    /// Prepara el USB del formulario y después descarga las ISO pedidas. Son dos tareas: la preparación no se puede
    /// cancelar (cortar a Ventoy a medias dejaría el USB inservible) y las descargas, que pueden durar mucho, sí.
    /// </summary>
    public async Task PrepareAsync()
    {
        if (_form is not { CanPrepare: true } form || TaskManager.Current.IsBusy) return;
        var options = form.ToOptions();
        var isos = form.ToIsoRequest();
        _form = null;
        Refresh();

        var outcome = TaskOutcome.Completed;
        if (options.HasWork)
        {
            outcome = await TaskManager.Current.RunAsync($"Preparar {form.Disk.Name}",
                context => UsbPreparer.PrepareAsync(form.Disk, options, Latest, context), cancellable: false);
            Local = await Task.Run(VentoyDownloads.FindLocal);
        }
        if (outcome == TaskOutcome.Completed && !isos.IsEmpty)
        {
            await TaskManager.Current.RunAsync($"Descargar ISOs en {form.Disk.Name}",
                context => UsbPreparer.DownloadIsosAsync(form.Disk, isos, context));
        }
        await RefreshDisksAsync();
    }

    private static bool SameDisk(UsbDisk a, UsbDisk b) =>
        a.Number == b.Number && a.Name == b.Name && a.Size == b.Size && a.SerialNumber == b.SerialNumber;

    private void LogChanges(List<UsbDisk> disks)
    {
        static string Describe(UsbDisk d) =>
            $"{d.Name} ({UsbDisks.FormatSize(d.Size)}, " +
            (d.Ventoy.Installed ? $"Ventoy {d.Ventoy.Version ?? "de versión desconocida"}" : "sin Ventoy") + ")";

        if (!_firstScanDone)
        {
            _firstScanDone = true;
            if (disks.Count == 0) Log.Info("No hay ningún disco USB conectado.");
            foreach (var disk in disks) Log.Info($"USB conectado: {Describe(disk)}.");
            return;
        }
        foreach (var disk in disks.Where(d => !_disks.Any(o => o.Number == d.Number && o.Name == d.Name)))
        {
            Log.Info($"USB conectado: {Describe(disk)}.");
        }
        foreach (var disk in _disks.Where(o => !disks.Any(d => d.Number == o.Number && d.Name == o.Name)))
        {
            Log.Info($"USB retirado: {disk.Name}.");
        }
    }

    private void Refresh()
    {
        Disks = _disks.Select(ToView).ToList();
        foreach (var name in new[] { nameof(Disks), nameof(IsScanning), nameof(ShowNoDisks), nameof(Latest), nameof(Local),
                     nameof(LatestText), nameof(LocalText), nameof(CanDownload), nameof(DownloadText) })
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    private UsbDiskView ToView(UsbDisk disk)
    {
        var ventoy = disk.Ventoy;
        var ventoyText = !ventoy.Installed ? "Sin Ventoy"
            : ventoy.Version is { } version ? $"Ventoy {version}"
            : "Ventoy (versión desconocida)";
        var update = ventoy.Version is { } installed && Latest is { } latest && VentoyDownloads.IsNewer(latest.Version, installed);

        var details = $"{UsbDisks.FormatSize(disk.Size)} · {disk.PartitionStyle}";
        if (disk.SerialNumber.Length > 0) details += $" · nº de serie {disk.SerialNumber}";
        if (disk.IsReadOnly) details += " · solo lectura";

        var lines = disk.Partitions.Select(p =>
        {
            if (ventoy.Installed && p.Size == 32L << 20 && p.Number >= 2) return "Partición de arranque de Ventoy (VTOYEFI, 32 MB)";
            var parts = new List<string> { p.Letter is { } letter ? $"{letter}:" : "Sin letra" };
            if (p.Label.Length > 0) parts.Add(p.Label);
            if (p.FileSystem.Length > 0) parts.Add(p.FileSystem);
            parts.Add(p.FileSystem.Length > 0
                ? $"{UsbDisks.FormatSize(p.FreeBytes)} libres de {UsbDisks.FormatSize(p.Size)}"
                : UsbDisks.FormatSize(p.Size));
            return string.Join(" · ", parts);
        }).ToList();
        if (lines.Count == 0) lines.Add("Sin particiones.");

        var prepareNote = disk.HostsOverhaul
            ? "Es el USB desde el que se ejecuta Overhaul: para prepararlo, abre Overhaul desde otro sitio (prepararlo desde aquí mismo llegará más adelante)."
            : disk.IsReadOnly ? "Está protegido contra escritura: no se puede preparar." : "";
        var form = _form is { } open && SameDisk(open.Disk, disk) ? open : null;

        return new UsbDiskView(disk, disk.Name, details, ventoyText, ventoy.Note, ventoy.Installed, update, disk.HostsOverhaul, lines,
            CanPrepare: prepareNote.Length == 0, prepareNote, form);
    }
}
