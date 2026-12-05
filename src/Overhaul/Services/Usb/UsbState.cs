using System.ComponentModel;
using System.IO;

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
    bool CanDownloadIsos,
    bool CanUpdateVentoy,
    string UpdateVentoyText,
    string UpdateVentoyQuestion,
    string PrepareNote,
    UsbPrepareForm? Form)
{
    public bool HasVentoyNote => VentoyNote.Length > 0;
    public bool HasPrepareNote => PrepareNote.Length > 0;
    public bool HasForm => Form is not null;
    public bool ShowPrepareButton => Form is null;

    // El USB de Overhaul solo se puede expulsar cerrando Overhaul (ver UsbEject).
    public string EjectText => HostsOverhaul ? "Cerrar y expulsar" : "Expulsar";

    public string EjectToolTip => HostsOverhaul
        ? "Cierra Overhaul y expulsa este USB; aparece un aviso cuando ya se puede retirar"
        : "Expulsa el USB con seguridad, como «Quitar hardware de forma segura» de Windows";
}

/// <summary>Estado de la sección Preparar USB: discos USB conectados y versiones de Ventoy (publicada y descargada).</summary>
public sealed class UsbState : INotifyPropertyChanged
{
    public static UsbState Current { get; } = new();

    private List<UsbDisk> _disks = [];
    private UsbPrepareForm? _form;
    private bool _firstScanDone;
    private bool _latestChecked;
    private bool _opened;
    private bool _pendingOpened;
    private string? _returnedTo;
    private int _scan;

    private UsbState()
    {
        NetworkStatus.Current.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(NetworkStatus.HasInternet)) return;
            _form?.NetworkChanged();
            Refresh(); // Sin internet, el botón de actualizar Ventoy depende de la versión ya descargada.
        };
    }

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
        _opened = true;
        OpenPendingForm();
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
            // Si alguno enseña su VTOYEFI, se oculta y se vuelve a mirar para que la lista salga sin esa letra.
            var disks = await Task.Run(() =>
            {
                var found = UsbDisks.Detect();
                return VentoyEfi.Hide(found) > 0 ? UsbDisks.Detect() : found;
            });
            if (scan != _scan) return; // Ya hay una búsqueda más reciente.
            LogChanges(disks);
            _disks = disks;
            // Si el USB del formulario ya no está (o ha cambiado), el formulario se cierra.
            if (_form is { } form && !disks.Any(d => SameDisk(d, form.Disk))) _form = null;
            if (_opened) OpenPendingForm();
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
        await TaskManager.Current.RunOnlineAsync($"Descargar Ventoy {release.Version}",
            async context => downloaded = await VentoyDownloads.DownloadAsync(release, context));
        Local = downloaded ?? await Task.Run(VentoyDownloads.FindLocal);
        Refresh();
    }

    // ---- Preparar un USB ----

    /// <summary>La versión de Ventoy más reciente que se puede instalar: la publicada o, sin conexión, la descargada.</summary>
    private string? NewestVentoy =>
        Latest is { } latest && (Local is null || !VentoyDownloads.IsNewer(Local.Version, latest.Version)) ? latest.Version : Local?.Version;

    /// <summary>A qué versión se puede actualizar ahora: la más reciente con internet o, sin él, la ya descargada.</summary>
    private string? UpdateTarget => NetworkStatus.Current.HasInternet ? NewestVentoy : Local?.Version;

    /// <summary>
    /// Actualiza Ventoy en un USB sin borrar nada (Ventoy2Disk /U), con la versión más reciente. No se puede cancelar:
    /// cortar a Ventoy a medias dejaría el USB sin arrancar.
    /// </summary>
    public async Task UpdateVentoyAsync(UsbDisk disk)
    {
        if (TaskManager.Current.IsBusy || !disk.Ventoy.Installed) return;
        var options = new UsbPrepareOptions(VentoyAction.Update, Gpt: false, SecureBoot: true, FileSystem: "", Label: null,
            CreateFolders: false, CopyOverhaul: false);
        var latest = NetworkStatus.Current.HasInternet ? Latest : null;
        await TaskManager.Current.RunAsync($"Actualizar Ventoy en {disk.Name}",
            context => UsbPreparer.PrepareAsync(disk, options, latest, context), cancellable: false);
        Local = await Task.Run(VentoyDownloads.FindLocal);
        await RefreshDisksAsync();
    }

    /// <summary>
    /// Abre el formulario «Preparar este USB» de un disco, o el de «Descargar ISOs» (y cierra el de otro, si lo había).
    /// El USB desde el que se ejecuta Overhaul solo admite descargar ISOs, que no borra nada.
    /// </summary>
    public void OpenForm(UsbDisk disk, bool downloadOnly = false)
    {
        if (disk.IsReadOnly || (disk.HostsOverhaul && !downloadOnly)) return;
        if (downloadOnly && UsbPreparer.DataPartition(disk) is null) return;
        var returnFolder = TemporaryCopy.Pending is { } pending && pending.Matches(disk) ? pending.OverhaulFolder : null;
        _form = new UsbPrepareForm(disk, NewestVentoy, downloadOnly, returnFolder);
        Refresh();
    }

    /// <summary>
    /// En la copia temporal abierta para preparar un USB: en cuanto ese USB aparece, se abre su formulario (una sola vez;
    /// si el usuario lo cierra, se queda cerrado).
    /// </summary>
    private void OpenPendingForm()
    {
        if (_pendingOpened || _form is not null || TemporaryCopy.Pending is not { } pending) return;
        if (_disks.Where(pending.Matches).ToList() is not [var disk]) return;
        _pendingOpened = true;
        Log.Info($"{disk.Name} conectado: elige cómo prepararlo. Al terminar, Overhaul vuelve a él con todos sus datos.");
        OpenForm(disk);
    }

    // ---- El USB desde el que se ejecuta Overhaul ----

    /// <summary>Si este Overhaul es la copia temporal del equipo (para preparar el USB del que viene).</summary>
    public bool IsTemporaryCopy => TemporaryCopy.IsRunningFromIt;

    /// <summary>El Overhaul que acaba de volver al USB, listo para abrirse desde ahí; null mientras no haya vuelto.</summary>
    public string? ReturnExe { get; private set; }

    public bool CanReturnToUsb => ReturnExe is not null;

    public string TemporaryCopyText
    {
        get
        {
            var folder = TemporaryCopy.Folder;
            if (ReturnExe is not null)
            {
                return $"Overhaul ya ha vuelto a {_returnedTo} con todos sus datos. Ábrelo desde ahí: al abrirse, borra esta copia ({folder}).";
            }
            if (TemporaryCopy.Pending is not { } pending)
            {
                return $"Es una copia temporal ({folder}). Si Overhaul no llegó a volver a su USB, prepáralo abajo con «Copiar Overhaul» marcado.";
            }
            var connected = _disks.Any(pending.Matches);
            return $"Es una copia temporal ({folder}) para preparar {pending.Name}. " +
                   (connected ? "Al terminar, Overhaul vuelve a ese USB con todos sus datos y esta copia se borra."
                       : "Ese USB no está conectado: conéctalo y aparecerá abajo.");
        }
    }

    /// <summary>
    /// Preparar el USB desde el que se ejecuta Overhaul: se copia Overhaul a este equipo y se abre desde ahí con este USB ya
    /// elegido (ver TemporaryCopy). Devuelve true si la copia se ha abierto: entonces hay que cerrar este Overhaul.
    /// </summary>
    public async Task<bool> PrepareFromTemporaryCopyAsync(UsbDisk disk)
    {
        if (TaskManager.Current.IsBusy || !disk.HostsOverhaul || disk.IsReadOnly) return false;
        var outcome = await TaskManager.Current.RunAsync("Copiar Overhaul a este equipo", TemporaryCopy.CopyAsync);
        return outcome == TaskOutcome.Completed && TemporaryCopy.OpenCopy(disk);
    }

    /// <summary>
    /// Los archivos de un USB que se guardaron en el equipo y no han vuelto todos a él (o la preparación falló): de qué USB
    /// son y dónde están. Se avisa una vez y se vacía.
    /// </summary>
    public (string Disk, string Folder)? KeptBackup { get; private set; }

    public (string Disk, string Folder)? TakeKeptBackup()
    {
        var kept = KeptBackup;
        KeptBackup = null;
        return kept;
    }

    /// <summary>Abre el Overhaul que ha vuelto al USB. Devuelve true si se ha abierto: entonces hay que cerrar esta copia.</summary>
    public bool ReturnToUsb() => ReturnExe is { } exe && !TaskManager.Current.IsBusy && TemporaryCopy.ReturnTo(exe);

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

        // Guardar antes lo que tiene el USB: es una tarea aparte que sí se puede cancelar, porque el USB aún no se ha tocado.
        string? backup = null;
        if (form.KeepsFiles)
        {
            var saved = await TaskManager.Current.RunAsync($"Guardar los archivos de {form.Disk.Name}",
                async context => backup = await UsbBackup.SaveAsync(form.Disk, form.Returning ? form.OverhaulFolder : null, context));
            if (saved != TaskOutcome.Completed)
            {
                await RefreshDisksAsync();
                return;
            }
            options = options with { Backup = backup };
        }

        var outcome = TaskOutcome.Completed;
        if (options.HasWork)
        {
            // Sin internet se usa el Ventoy ya descargado (si no hay ninguno, la preparación lo explica y no sigue).
            var latest = NetworkStatus.Current.HasInternet ? Latest : null;
            string? copied = null;
            outcome = await TaskManager.Current.RunAsync($"Preparar {form.Disk.Name}",
                async context => copied = await UsbPreparer.PrepareAsync(form.Disk, options, latest, context), cancellable: false);
            Local = await Task.Run(VentoyDownloads.FindLocal);

            // Si los archivos guardados no han vuelto todos (o la preparación ha fallado), siguen en el equipo: se avisa.
            if (backup is not null && Directory.Exists(backup))
            {
                KeptBackup = (form.Disk.Name, backup);
            }

            // Desde la copia temporal: si Overhaul ha vuelto entero a un USB, ya se puede abrir desde ahí.
            if (IsTemporaryCopy && outcome == TaskOutcome.Completed && copied is not null && TemporaryCopy.ExeIn(copied) is { } exe)
            {
                ReturnExe = exe;
                _returnedTo = form.Disk.Name;
            }
        }
        if (outcome == TaskOutcome.Completed && !isos.IsEmpty)
        {
            await TaskManager.Current.RunOnlineAsync($"Descargar ISOs en {form.Disk.Name}",
                context => UsbPreparer.DownloadIsosAsync(form.Disk, isos, context));
        }
        await RefreshDisksAsync();
    }

    // ---- Expulsar ----

    /// <summary>El USB desde el que se ejecuta Overhaul, si es así (se mira al abrir Overhaul y en cada búsqueda).</summary>
    public UsbDisk? HostDisk => _disks.FirstOrDefault(d => d.HostsOverhaul);

    public bool RunsFromUsb => HostDisk is not null;

    /// <summary>Expulsa un USB que no es el de Overhaul. Si Windows no deja (algo lo está usando), el registro dice qué.</summary>
    public async Task EjectAsync(UsbDisk disk)
    {
        if (TaskManager.Current.IsBusy || disk.HostsOverhaul) return;
        await TaskManager.Current.RunAsync($"Expulsar {disk.Name}", context => UsbEject.EjectAsync(disk, context), cancellable: false);
        await RefreshDisksAsync();
    }

    /// <summary>Deja lista la expulsión del USB de Overhaul. Devuelve true si está lista: entonces hay que cerrar Overhaul.</summary>
    public bool CloseAndEject() => HostDisk is { } disk && !TaskManager.Current.IsBusy && UsbEject.CloseAndEject(disk);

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
                     nameof(LatestText), nameof(LocalText), nameof(CanDownload), nameof(DownloadText), nameof(TemporaryCopyText),
                     nameof(ReturnExe), nameof(CanReturnToUsb), nameof(HostDisk), nameof(RunsFromUsb) })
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

        var canDownload = !disk.IsReadOnly && UsbPreparer.DataPartition(disk) is not null;

        // Actualizar Ventoy con un botón, sin borrar nada: también en el USB de Overhaul si es MBR (ver UsbPreparer).
        var target = UpdateTarget;
        var newer = ventoy.Version is { } current && target is not null && VentoyDownloads.IsNewer(target, current);
        var hostGpt = disk.HostsOverhaul && disk.PartitionStyle != "MBR";
        var canUpdate = newer && !disk.IsReadOnly && !hostGpt;
        var updateQuestion = $"¿Actualizar Ventoy de la versión {ventoy.Version} a la {target} en {disk.Name}?\n\n" +
                             "No se borra nada: tus ISOs y el resto de archivos se quedan como están. Tarda menos de un minuto; " +
                             "no desconectes el USB mientras tanto.";

        const string fromCopy = "«Preparar este USB» abre Overhaul desde una copia en este equipo y, al terminar, lo devuelve al USB con todos sus datos.";
        var prepareNote = disk.IsReadOnly ? "Está protegido contra escritura: no se puede preparar."
            : !disk.HostsOverhaul ? ""
            : hostGpt && newer
                ? "Es el USB desde el que se ejecuta Overhaul y es GPT: descargar ISOs no borra nada, pero para actualizar Ventoy sin " +
                  $"riesgo hay que hacerlo desde fuera. {fromCopy}"
                : $"Es el USB desde el que se ejecuta Overhaul: descargar ISOs y actualizar Ventoy no borran nada. Para todo lo demás, {fromCopy}";
        var form = _form is { } open && SameDisk(open.Disk, disk) ? open : null;

        return new UsbDiskView(disk, disk.Name, details, ventoyText, ventoy.Note, ventoy.Installed, update, disk.HostsOverhaul, lines,
            CanPrepare: !disk.IsReadOnly, canDownload, canUpdate, $"Actualizar Ventoy a {target}", updateQuestion, prepareNote, form);
    }
}
