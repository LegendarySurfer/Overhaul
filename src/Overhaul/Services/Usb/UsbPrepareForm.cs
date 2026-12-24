using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Overhaul.Services.Usb;

/// <summary>Una opción de la lista «Ventoy» del formulario.</summary>
public sealed record VentoyChoice(VentoyAction Action, string Text)
{
    public override string ToString() => Text;
}

/// <summary>
/// El formulario «Preparar este USB» de un disco: qué hacer con Ventoy (con sus opciones de instalación), el nombre del
/// USB, las carpetas, la copia de Overhaul y las ISO que se descargan. Si se va a borrar el USB, hay que escribir BORRAR
/// para poder continuar. En modo «solo descargar» (DownloadOnly) solo están las ISO: no se toca nada de lo que hay.
/// </summary>
public sealed class UsbPrepareForm : INotifyPropertyChanged
{
    public const string ConfirmationWord = "BORRAR";

    /// <summary>El nombre que pone Ventoy a la unidad al instalarse.</summary>
    private const string VentoyLabel = "Ventoy";

    private readonly UsbPartition? _data;
    private readonly long _used;
    private UsbBackupPlan? _keepPlan;
    private bool _measuring;
    private bool _keepFiles = true;
    private VentoyChoice _choice;
    private string _label;
    private bool _labelEdited;
    private bool _createFolders = true;
    private bool _copyOverhaul = true;
    private int _partitionStyle;
    private bool _secureBoot = true;
    private string _fileSystem = "exFAT";
    private string _confirmation = "";
    private bool _downloadWindows;
    private WindowsVersion _windowsVersion = IsoDownloads.WindowsVersions[0];
    private WindowsLanguage _windowsLanguage = IsoDownloads.DefaultLanguage;
    private bool _downloadLinux;
    private LinuxDistro _linuxDistro = IsoDownloads.LinuxDistros[0];

    /// <param name="newest">La versión de Ventoy más reciente que se puede instalar (publicada o ya descargada), o null si no se sabe.</param>
    /// <param name="downloadOnly">Solo descargar ISOs en la unidad que ya tiene, sin tocar nada más.</param>
    /// <param name="returning">
    /// Si es el USB del que viene esta copia temporal de Overhaul: adónde tiene que volver (y entonces «Copiar Overhaul» no
    /// se puede desmarcar).
    /// </param>
    public UsbPrepareForm(UsbDisk disk, string? newest, bool downloadOnly = false, UsbToPrepare? returning = null)
    {
        Disk = disk;
        DownloadOnly = downloadOnly;
        Returning = returning is not null && !downloadOnly;
        OverhaulFolder = Returning ? returning!.OverhaulFolder : "Overhaul";
        NotToKeep = Returning ? returning!.OverhaulEntries : [];
        _data = UsbPreparer.DataPartition(disk);
        var install = new VentoyChoice(VentoyAction.Install,
            $"{(disk.Ventoy.Installed ? "Instalar de cero" : "Instalar")} Ventoy{(newest is null ? "" : $" {newest}")} (borra todo el USB)");
        if (downloadOnly)
        {
            VentoyChoices = [new VentoyChoice(VentoyAction.None, "No tocar Ventoy")];
            _createFolders = false;
            _copyOverhaul = false;
            // Lo normal es venir a por la de Windows, salvo que no quepa (FAT32).
            _downloadWindows = !(_data?.FileSystem ?? "").StartsWith("FAT", StringComparison.OrdinalIgnoreCase);
            _downloadLinux = !_downloadWindows;
        }
        else if (disk.Ventoy.Installed)
        {
            var choices = new List<VentoyChoice> { new(VentoyAction.None, $"Dejar Ventoy {disk.Ventoy.Version} como está".Replace("  ", " ")) };
            // Actualizar solo si hay una versión más nueva (o si no se sabe cuál tiene: así queda al día seguro).
            if (newest is not null && (disk.Ventoy.Version is null || VentoyDownloads.IsNewer(newest, disk.Ventoy.Version)))
            {
                choices.Insert(0, new VentoyChoice(VentoyAction.Update, $"Actualizar a Ventoy {newest} (no borra nada)"));
            }
            choices.Add(install);
            VentoyChoices = choices;
        }
        else
        {
            VentoyChoices = [install, new VentoyChoice(VentoyAction.None, "No instalar Ventoy (sin borrar nada)")];
        }
        _choice = VentoyChoices[0];
        _label = DefaultLabel;

        // Un USB recién formateado ya tiene unos MB ocupados por el propio formato: por debajo de 50 MB no se cuentan.
        _used = disk.Partitions.Where(p => p.FileSystem.Length > 0).Sum(p => p.Size - p.FreeBytes);

        // Lo que hay en el USB, por si se quiere guardar antes de instalar Ventoy de cero (se mira en segundo plano).
        if (!downloadOnly && _data is not null) _ = MeasureFilesToKeepAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public UsbDisk Disk { get; }

    /// <summary>Solo descargar ISOs: se ocultan Ventoy, el nombre, las carpetas y la copia de Overhaul.</summary>
    public bool DownloadOnly { get; }

    public bool IsFullPrepare => !DownloadOnly;
    public string FormTitle => DownloadOnly ? "Descargar ISOs en este USB" : "Preparar este USB";

    public string DownloadsHint => DownloadOnly
        ? "La última versión, de la web oficial y comprobada con su huella SHA-256. " +
          $"Se guardan en {_data?.Letter}:\\ISOs\\Windows y {_data?.Letter}:\\ISOs\\Linux, sin borrar nada de lo que ya hay " +
          $"(quedan {ByteSize.Capacity(_data?.FreeBytes ?? 0)} libres). Si cancelas o se corta, la próxima vez continúa donde se quedó."
        : "La última versión, de la web oficial y comprobada con su huella SHA-256. Se guardan en ISOs\\Windows e ISOs\\Linux " +
          "cuando el USB ya está preparado. Esa descarga se puede cancelar y la próxima vez continúa donde se quedó.";

    public IReadOnlyList<VentoyChoice> VentoyChoices { get; }
    public IReadOnlyList<string> PartitionStyles { get; } =
        ["MBR (recomendado: arranca en casi todos los equipos)", "GPT (VTOYEFI no sale en ningún Windows)"];
    public IReadOnlyList<string> FileSystems { get; } = ["exFAT", "NTFS", "FAT32"];
    public IReadOnlyList<WindowsVersion> WindowsVersions => IsoDownloads.WindowsVersions;
    public IReadOnlyList<WindowsLanguage> WindowsLanguages => IsoDownloads.LanguagesFor(WindowsVersion);
    public IReadOnlyList<LinuxDistro> LinuxDistros => IsoDownloads.LinuxDistros;
    public string ConfirmationHint => $"Escribe {ConfirmationWord} para confirmar";

    public string LossText
    {
        get
        {
            if (KeepsFiles)
            {
                return $"Se borrará todo lo que hay en {Disk.Name} ({ByteSize.Capacity(Disk.Size)}) para instalar Ventoy. Antes se guarda en " +
                       $"este equipo ({UsbBackup.PcDrive}) y después vuelve al USB{(Returning ? ", junto con Overhaul" : "")}; " +
                       "si algo no pudiera volver, se queda guardado en el equipo.";
            }
            return $"Se borrará todo lo que hay en {Disk.Name} ({ByteSize.Capacity(Disk.Size)}" +
                   (_used > 50_000_000 ? $", con {ByteSize.Capacity(_used)} ocupados" : ", que parece vacío") + ") y no se podrá recuperar." +
                   (Returning ? " Overhaul vuelve después con todos sus datos; el resto (ISOs y otros archivos), no." : "");
        }
    }

    // ---- Guardar lo que hay en el USB antes de borrarlo ----

    private async Task MeasureFilesToKeepAsync()
    {
        _measuring = true;
        try
        {
            _keepPlan = await Task.Run(() => UsbBackup.Measure(Disk, NotToKeep));
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido mirar qué hay en {Disk.Name}: {ex.Message}");
        }
        _measuring = false;
        KeepFilesChanged();
    }

    /// <summary>Lo que no se guarda al borrar el USB, relativo a su raíz: el Overhaul que vuelve de la copia temporal.</summary>
    public IReadOnlyList<string> NotToKeep { get; }

    /// <summary>La opción de guardar se ve al instalar Ventoy de cero, si el USB tiene algo (o mientras se mira).</summary>
    public bool ShowKeepFiles => IsDestructive && (_measuring || _keepPlan is { FileCount: > 0 });

    public string KeepFilesText => _keepPlan is not { } plan
        ? "Mirando qué hay en el USB para poder guardarlo…"
        : $"Guardar antes lo que hay en el USB ({ByteSize.Amount(plan.Bytes)} en {UsbBackup.Files(plan.FileCount)}" +
          (Returning ? ", sin contar Overhaul" : "") + $") en este equipo y devolverlo después de instalar Ventoy";

    /// <summary>Por qué no se puede guardar: no cabe en el equipo o, de vuelta, en el USB.</summary>
    private string? KeepSpaceProblem => _keepPlan switch
    {
        { FitsOnPc: false } plan => $"No cabe en este equipo: hacen falta {ByteSize.Amount(plan.Bytes)} y en {UsbBackup.PcDrive} quedan " +
                                    $"{ByteSize.Amount(plan.FreeOnPc)} libres (se deja {ByteSize.Amount(UsbBackup.Margin)} de margen).",
        { } plan when plan.Bytes > Disk.Size - (128L << 20) => "No cabría de vuelta en el USB: Ventoy necesita un poco de espacio para su arranque.",
        _ => null,
    };

    public bool CanKeepFiles => _keepPlan is { FileCount: > 0 } && KeepSpaceProblem is null;

    public bool KeepFiles
    {
        get => _keepFiles && CanKeepFiles;
        set
        {
            if (!CanKeepFiles || _keepFiles == value) return;
            _keepFiles = value;
            KeepFilesChanged();
        }
    }

    /// <summary>Se van a guardar los archivos del USB antes de borrarlo.</summary>
    public bool KeepsFiles => IsDestructive && KeepFiles;

    /// <summary>Un archivo de más de 4 GB no cabe de vuelta en FAT32.</summary>
    private string? KeepFat32Problem =>
        KeepsFiles && FileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase) && _keepPlan is { Largest: >= 1L << 32 } plan
            ? $"{plan.LargestName} pasa de 4 GB y no cabe de vuelta en FAT32: elige exFAT o NTFS, o no guardes los archivos."
            : null;

    public string? KeepFilesProblem => KeepSpaceProblem ?? KeepFat32Problem;
    public bool HasKeepFilesProblem => KeepFilesProblem is not null;

    private void KeepFilesChanged()
    {
        foreach (var name in new[] { nameof(ShowKeepFiles), nameof(KeepFilesText), nameof(CanKeepFiles),
                     nameof(KeepFiles), nameof(KeepsFiles), nameof(KeepFilesProblem), nameof(HasKeepFilesProblem), nameof(LossText),
                     nameof(CanPrepare) })
        {
            Notify(name);
        }
    }

    public VentoyChoice SelectedChoice
    {
        get => _choice;
        set
        {
            if (value is null || !Set(ref _choice, value)) return;
            Notify(nameof(IsDestructive));
            Notify(nameof(PrepareText));
            FormatChanged();
        }
    }

    // ---- Nombre del USB ----

    /// <summary>El nombre de la unidad: al instalar Ventoy, «Ventoy»; si no, el que ya tiene.</summary>
    private string DefaultLabel => IsDestructive ? VentoyLabel : _data?.Label ?? "";

    public string Label
    {
        get => _label;
        set
        {
            if (!Set(ref _label, value ?? "")) return;
            _labelEdited = true;
            Notify(nameof(LabelError));
            Notify(nameof(HasLabelError));
            Notify(nameof(CanPrepare));
        }
    }

    /// <summary>El formato que tendrá la unidad de datos: el elegido si se instala Ventoy, o el que ya tiene.</summary>
    private string TargetFileSystem => IsDestructive ? FileSystem : _data?.FileSystem ?? "";

    /// <summary>Se puede poner nombre si se instala Ventoy o si el USB ya tiene una unidad con letra.</summary>
    public bool CanEditLabel => IsDestructive || _data is not null;

    public string LabelHint
    {
        get
        {
            if (!CanEditLabel) return "El USB no tiene ninguna unidad con letra a la que poner nombre.";
            var fileSystem = TargetFileSystem;
            var fat = fileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase);
            return $"Hasta {UsbPreparer.MaxLabelLength(fileSystem)} caracteres en {fileSystem}" +
                   (fat ? ", sin tildes (Windows lo guarda en mayúsculas)." : ".");
        }
    }

    public string? LabelError => CanEditLabel && Label.Trim().Length > 0 ? UsbPreparer.LabelError(Label.Trim(), TargetFileSystem) : null;
    public bool HasLabelError => LabelError is not null;

    /// <summary>El nombre que hay que poner, o null si no cambia (vacío, el mismo que ya tiene o el que pone Ventoy).</summary>
    private string? WantedLabel
    {
        get
        {
            var label = Label.Trim();
            if (!CanEditLabel || label.Length == 0) return null;
            var current = IsDestructive ? VentoyLabel : _data?.Label ?? "";
            return label == current ? null : label;
        }
    }

    // ---- Carpetas, copia e instalación de Ventoy ----

    public bool CreateFolders
    {
        get => _createFolders;
        set { if (Set(ref _createFolders, value)) Notify(nameof(CanPrepare)); }
    }

    /// <summary>Overhaul se está ejecutando desde una copia temporal y tiene que volver a este USB.</summary>
    public bool Returning { get; }

    /// <summary>La carpeta del USB a la que se copia Overhaul.</summary>
    public string OverhaulFolder { get; }

    public bool CanChangeCopyOverhaul => !Returning;

    public string CopyOverhaulText => Returning
        ? $"Devolver Overhaul con todos sus datos (ajustes, equipos y descargas) a la carpeta {OverhaulFolder} del USB " +
          "(obligatorio: esta es una copia temporal)"
        : $"Copiar Overhaul con todos sus datos (ajustes, equipos y descargas) a la carpeta {OverhaulFolder} del USB";

    public bool CopyOverhaul
    {
        get => _copyOverhaul;
        set { if (!Returning && Set(ref _copyOverhaul, value)) Notify(nameof(CanPrepare)); }
    }

    /// <summary>0 = MBR, 1 = GPT.</summary>
    public int PartitionStyle
    {
        get => _partitionStyle;
        set => Set(ref _partitionStyle, value);
    }

    public bool SecureBoot
    {
        get => _secureBoot;
        set => Set(ref _secureBoot, value);
    }

    public string FileSystem
    {
        get => _fileSystem;
        set { if (Set(ref _fileSystem, value ?? "exFAT")) FormatChanged(); }
    }

    public string Confirmation
    {
        get => _confirmation;
        set { if (Set(ref _confirmation, value ?? "")) Notify(nameof(CanPrepare)); }
    }

    // ---- Descargas ----

    public bool DownloadWindows
    {
        get => _downloadWindows;
        set
        {
            if (!Set(ref _downloadWindows, value)) return;
            Notify(nameof(ShowFat32Warning));
            Notify(nameof(ShowOfflineWarning));
            Notify(nameof(CanPrepare));
        }
    }

    /// <summary>Al cambiar de versión cambia la lista de idiomas; si el elegido no está en la nueva, se vuelve al español.</summary>
    public WindowsVersion WindowsVersion
    {
        get => _windowsVersion;
        set
        {
            if (!Set(ref _windowsVersion, value ?? IsoDownloads.WindowsVersions[0])) return;
            var keep = _windowsLanguage;
            Notify(nameof(WindowsNote));
            Notify(nameof(WindowsLanguages));
            // Al cambiar la lista, el desplegable puede dejar la selección vacía un instante: se recupera la que había.
            WindowsLanguage = WindowsLanguages.Contains(keep) ? keep : IsoDownloads.DefaultLanguage;
        }
    }

    public WindowsLanguage WindowsLanguage
    {
        get => _windowsLanguage;
        set
        {
            // null llega del desplegable cuando cambia su lista: no se toca la elección.
            if (value is null) { Notify(nameof(WindowsLanguage)); return; }
            Set(ref _windowsLanguage, value);
        }
    }

    public bool DownloadLinux
    {
        get => _downloadLinux;
        set
        {
            if (!Set(ref _downloadLinux, value)) return;
            Notify(nameof(ShowOfflineWarning));
            Notify(nameof(CanPrepare));
        }
    }

    /// <summary>Se han pedido ISOs pero no hay internet para descargarlas.</summary>
    public bool ShowOfflineWarning => (DownloadWindows || DownloadLinux) && !NetworkStatus.Current.HasInternet;

    /// <summary>Ha cambiado la conexión a internet (lo avisa UsbState).</summary>
    public void NetworkChanged()
    {
        Notify(nameof(ShowOfflineWarning));
        Notify(nameof(CanPrepare));
    }

    public LinuxDistro LinuxDistro
    {
        get => _linuxDistro;
        set => Set(ref _linuxDistro, value ?? IsoDownloads.LinuxDistros[0]);
    }

    public string WindowsNote =>
        $"Unos {(WindowsVersion.Number == 10 ? 6 : 9)} GB, directamente de Microsoft. Si Microsoft no da el enlace, se abre su página para descargarla a mano.";

    /// <summary>La ISO de Windows pasa de 4 GB: en FAT32 no cabe.</summary>
    public bool ShowFat32Warning => DownloadWindows && TargetFileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase);

    // ---- Confirmación y resultado ----

    /// <summary>Si se va a borrar el USB (instalar Ventoy): se muestran el aviso, la confirmación y las opciones de instalación.</summary>
    public bool IsDestructive => SelectedChoice.Action == VentoyAction.Install;

    public bool IsConfirmed => string.Equals(Confirmation.Trim(), ConfirmationWord, StringComparison.OrdinalIgnoreCase);

    public bool CanPrepare =>
        (SelectedChoice.Action != VentoyAction.None || WantedLabel is not null || CreateFolders || CopyOverhaul || DownloadWindows || DownloadLinux) &&
        !HasLabelError && !ShowFat32Warning && !ShowOfflineWarning &&
        (!IsDestructive || (IsConfirmed && !_measuring && KeepFat32Problem is null)); // Hasta saber qué hay en el USB no se deja borrarlo.

    public string PrepareText => DownloadOnly ? "Descargar" : IsDestructive ? "Borrar y preparar" : "Preparar";

    public UsbPrepareOptions ToOptions() =>
        new(SelectedChoice.Action, PartitionStyle == 1, SecureBoot, FileSystem, WantedLabel, CreateFolders, CopyOverhaul, OverhaulFolder);

    public IsoRequest ToIsoRequest() =>
        new(DownloadWindows ? WindowsVersion : null, DownloadWindows ? WindowsLanguage : null, DownloadLinux ? LinuxDistro : null);

    /// <summary>
    /// Ha cambiado la opción de Ventoy o el formato: cambian el nombre por defecto (si no se ha tocado), sus límites y el
    /// aviso de FAT32.
    /// </summary>
    private void FormatChanged()
    {
        if (!_labelEdited) Set(ref _label, DefaultLabel, nameof(Label));
        foreach (var name in new[] { nameof(CanEditLabel), nameof(LabelHint), nameof(LabelError),
                     nameof(HasLabelError), nameof(ShowFat32Warning), nameof(CanPrepare) })
        {
            Notify(name);
        }
        KeepFilesChanged();
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(name);
        return true;
    }

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
