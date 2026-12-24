using System.ComponentModel;
using System.IO;
using System.Management;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Overhaul.Services.Sheet;

namespace Overhaul.Services.Backup;

/// <summary>
/// Estado de Backup › Imagen del sistema: este Windows, lo que ocupará su imagen, dónde se puede guardar y crearla. No lee
/// nada al abrir la pestaña: al pulsar «Ver los discos».
/// </summary>
public sealed class SystemImageState : INotifyPropertyChanged
{
    public static SystemImageState Current { get; } = new();

    // Lo que se copia de C: se queda en la mitad, más o menos, al comprimirlo (los programas y Windows comprimen bien; las
    // fotos y los vídeos, no): se da un margen de la mitad a seis décimas. Con muchas fotos o vídeos puede llegar a unas
    // ocho décimas y media: por debajo de eso se avisa de que puede no caber.
    private const double LowRatio = 0.5;
    private const double HighRatio = 0.6;
    private const double WorstRatio = 0.85;

    /// <summary>Lo que no va en la imagen y Windows rehace solo: no cuenta para lo que ocupará.</summary>
    private static readonly string[] SystemFiles = ["pagefile.sys", "hiberfil.sys", "swapfile.sys"];

    private bool _loading;
    private bool _loaded;
    private bool _busy;
    private string _error = "";
    private string _createError = "";
    private string _result = "";
    private string _resultFolder = "";
    private Choice? _selected;
    private long _used;
    private long _high;
    private long _worst;
    private bool _is64Bit;
    private string _windows = "";
    private string _firmware = "";

    private SystemImageState()
    {
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsLoading => _loading;
    public bool IsLoaded => _loaded;
    public bool NeedsLoad => !_loaded && !_loading;
    public bool IsIdle => !_busy && !_loading;
    public string Error => _error;
    public bool HasError => _error.Length > 0;
    /// <summary>Lo que ha fallado al crear la imagen (los de «Ver los discos» van en Error).</summary>
    public string CreateError => _createError;
    public bool HasCreateError => _createError.Length > 0;
    public string ResultText => _result;
    public bool HasResult => _result.Length > 0;
    public bool IsAdministrator { get; } = Elevation.IsAdministrator();

    public string WindowsText { get; private set; } = "";
    public string SpaceText { get; private set; } = "";
    public string EstimateText { get; private set; } = "";
    public IReadOnlyList<string> Notes { get; private set; } = [];
    public bool HasNotes => Notes.Count > 0;

    public IReadOnlyList<Choice> Destinations { get; private set; } = [];
    public bool HasDestinations => Destinations.Count > 0;
    public bool NoDestinations => _loaded && Destinations.Count == 0;

    /// <summary>Dónde quedará la imagen, con el destino elegido.</summary>
    public string SelectionText => _selected?.Source is BackupPartition { Letter: { } letter }
        ? $"Se guardará en {letter}:\\Imágenes del sistema\\{Environment.MachineName} {DateTime.Now:yyyy-MM-dd}."
        : "Elige dónde guardarla.";

    public bool CanCreate => _loaded && !_busy && !_loading && IsAdministrator && _is64Bit && _used > 0 &&
                             _selected?.Source is BackupPartition { Letter: not null };

    /// <summary>Abre en el Explorador la carpeta de la imagen recién creada.</summary>
    public void OpenResultFolder()
    {
        if (_resultFolder.Length > 0 && Directory.Exists(_resultFolder)) Explorer.OpenFolder(_resultFolder);
    }

    /// <summary>Lee este Windows y los discos donde se puede guardar la imagen (al pulsar «Ver los discos» o «Buscar otra vez»).</summary>
    public async Task LoadAsync()
    {
        if (_loading || _busy) return;
        _loading = true;
        _error = "";
        NotifyAll();
        // Con una tarea en marcha no se borra: podría ser la instantánea de un clonado en curso (comparten el archivo que la apunta).
        var deleteLeftover = IsAdministrator && TaskManager.Current.IsIdle;
        try
        {
            var (windows, uefi, disks, systemFiles) = await Task.Run(() =>
            {
                // Si Overhaul se cerró a mitad de una imagen, quedó su instantánea ocupando sitio en C:: se borra.
                if (deleteLeftover) ShadowCopy.DeleteLeftover();
                return (MachineInfo.ReadWindowsVersion(), SheetCollector.FirmwareIsUefi(), BackupDisks.Detect(), SystemFilesSize());
            });
            Build(windows, uefi, disks, systemFiles);
            _loaded = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning($"Imagen del sistema: no se han podido leer los discos: {ex.Message}");
            _error = $"No se han podido leer los discos: {ex.Message.TrimEnd('.')}.";
        }
        finally
        {
            _loading = false;
        }
        NotifyAll();
    }

    private void Build(WindowsVersion windows, bool? uefi, List<BackupDisk> disks, long systemFiles)
    {
        var systemLetter = char.ToUpperInvariant(Path.GetPathRoot(Environment.SystemDirectory)?[0] ?? 'C');
        var system = disks.SelectMany(d => d.Partitions).FirstOrDefault(p => p.Letter == systemLetter);
        var (used, size, free) = system is not null ? (system.UsedBytes, system.Size, system.FreeBytes) : SystemDrive(systemLetter);
        // Lo que se copia: lo usado menos el archivo de paginación y el de hibernación, que se dejan fuera.
        var copied = Math.Max(used - systemFiles, used / 2);
        var low = (long)(copied * LowRatio);
        var high = (long)(copied * HighRatio);
        _used = used;
        _high = high;
        _worst = (long)(copied * WorstRatio) + (1L << 30);
        _is64Bit = windows.Architecture == "64 bits";
        _firmware = uefi switch { true => "UEFI", false => "BIOS", _ => "" };
        _windows = $"{windows.Edition} {windows.Release}".Trim();

        WindowsText = MachineInfo.JoinParts($"{windows.Edition} {windows.Release}".Trim(), windows.Architecture,
            uefi switch { true => "arranque UEFI", false => "arranque BIOS antigua", _ => "" });
        SpaceText = used == 0 ? "" : $"{systemLetter}: tiene {ByteSize.Amount(used)} usados de {ByteSize.Amount(size)}.";
        EstimateText = used == 0 ? ""
            : $"La imagen ocupará unos {ByteSize.Amount(low)} a {ByteSize.Amount(high)} (lo usado, comprimido) y tardará {Duration(copied)}, más o menos.";

        var notes = new List<string>();
        if (used == 0) notes.Add($"No se ha podido leer cuánto hay usado en {systemLetter}:, así que no se sabe lo que ocupará la imagen. Pulsa «Buscar otra vez».");
        if (windows.Architecture != "64 bits") notes.Add($"Este Windows es de {windows.Architecture}: la imagen solo se puede hacer de un Windows de 64 bits.");
        if (!IsAdministrator) notes.Add("Para crear la imagen hay que abrir Overhaul como administrador.");
        notes.Add($"La imagen solo lleva la unidad {systemLetter}:, no lo que tengas en otros discos o particiones. Tampoco los archivos de " +
                  "OneDrive que solo están en la nube: se vuelven a bajar al entrar.");
        notes.Add("En el otro PC habrá que volver a crear el PIN de Windows Hello (entra con la contraseña de la cuenta). Además, el otro PC " +
                  "se llamará igual que este: si van a estar en la misma red, cámbiale el nombre.");
        notes.Add("La imagen lleva todo lo de este Windows (también tus archivos) sin cifrar: guárdala en un disco que no pierdas de vista.");
        Notes = notes;

        _selected = null;
        Destinations = disks
            .SelectMany(d => d.Partitions.Where(p => p.Letter is { } letter && letter != systemLetter && p.FileSystem.Length > 0)
                .Select(p => Destination(d, p, high, free)))
            .OrderByDescending(c => c.CanSelect)
            .ThenBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private Choice Destination(BackupDisk disk, BackupPartition partition, long needed, long systemFree)
    {
        var detail = MachineInfo.JoinParts(disk.Name, disk.Bus, partition.FileSystem,
            $"{ByteSize.Amount(partition.FreeBytes)} libres de {ByteSize.Amount(partition.Size)}");
        var tags = disk.HostsOverhaul ? "Overhaul" : "";
        var fat32 = partition.FileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase);

        var (note, kind, canSelect) =
            disk.IsReadOnly ? ("Es de solo lectura.", NoteKind.Danger, false)
            : partition.FreeBytes < needed ? ($"No cabe: hacen falta unos {ByteSize.Amount(needed)} libres.", NoteKind.Danger, false)
            : fat32 && systemFree < needed ? ("Es FAT32: la imagen se crea primero en C: y se parte en trozos, pero C: no tiene sitio para ella.", NoteKind.Danger, false)
            : partition.FreeBytes < _worst ? ($"Puede que no quepa: con muchas fotos o vídeos (que no se comprimen) llegaría a {ByteSize.Amount(_worst)}. " +
                                              "Si se llena, se para y se borra lo que haya hecho.", NoteKind.Warning, true)
            : disk.HasWindows ? ("Está en el mismo disco que Windows: si el disco se rompe, pierdes las dos cosas. Mejor un disco externo.", NoteKind.Warning, true)
            : fat32 ? ("Es FAT32, que no admite archivos de más de 4 GB: la imagen se guarda en trozos de 3,8 GB, que RESTAURAR junta al ponerla.", NoteKind.Info, true)
            : disk.HostsOverhaul ? ("Te llevas el USB al otro PC y la restauras desde él.", NoteKind.Info, true)
            : ("", NoteKind.Info, true);
        return new Choice($"{partition.Letter}: {(partition.Label.Length > 0 ? partition.Label : "sin nombre")}", detail, tags, note, kind,
            canSelect, partition, Selected);
    }

    private void Selected(Choice choice)
    {
        _selected = choice;
        foreach (var other in Destinations.Where(d => d != choice)) other.IsSelected = false;
        Notify(nameof(SelectionText));
        Notify(nameof(CanCreate));
    }

    /// <summary>Crea la imagen en el destino elegido. Tarda: va como tarea en segundo plano, con su progreso y cancelable.</summary>
    public async Task CreateAsync()
    {
        if (!CanCreate || _selected?.Source is not BackupPartition { Letter: { } letter } partition) return;
        var destination = $@"{letter}:";
        var split = partition.FileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase);
        var request = new SystemImageRequest(destination, split, _used, _windows, _firmware);

        _busy = true;
        _createError = "";
        _result = "";
        _resultFolder = "";
        NotifyAll();
        try
        {
            SystemImageResult? result = null;
            var outcome = await TaskManager.Current.RunAsync("Crear la imagen del sistema", async context =>
            {
                try
                {
                    CheckRoom(destination, split);
                    result = await Task.Run(() => SystemImage.Create(request, (text, percent) => context.Report(text, percent), context.Token));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warning($"Imagen del sistema: {ex.Message}");
                    _createError = Explain(ex, destination);
                    throw;
                }
            }, cancellable: true);

            if (outcome == TaskOutcome.Completed && result is not null)
            {
                _resultFolder = result.Folder;
                _result = $"Imagen creada en {result.Folder} ({ByteSize.Amount(result.Size)})." +
                          (result.SkippedFiles > 0 ? $" {result.SkippedFiles} archivos tuyos no se han podido leer y no van (el detalle está en el registro)." : "") +
                          string.Concat(result.Warnings.Select(w => " " + w)) +
                          " Para ponerla en otro PC, sigue los pasos de abajo (también están en su LEEME.txt).";
            }
            else if (outcome == TaskOutcome.Cancelled)
            {
                _createError = "Cancelado: no se ha guardado nada.";
            }
            else if (outcome == TaskOutcome.Rejected && _createError.Length == 0)
            {
                _createError = "Hay otra tarea en marcha: espera a que termine.";
            }
        }
        finally
        {
            _busy = false;
            NotifyAll();
        }
    }

    /// <summary>Justo antes de empezar, que siga habiendo sitio (desde «Ver los discos» puede haber cambiado).</summary>
    private void CheckRoom(string destination, bool split)
    {
        var free = new DriveInfo(destination).AvailableFreeSpace;
        if (free < _high) throw new IOException($"Ya no hay sitio en {destination}: hacen falta unos {ByteSize.Amount(_high)} libres y hay {ByteSize.Amount(free)}.");
        if (split && new DriveInfo(Path.GetTempPath()).AvailableFreeSpace < _high)
        {
            throw new IOException("El destino es FAT32 y la imagen se crea primero en C:, pero C: ya no tiene sitio para ella.");
        }
    }

    /// <summary>Lo que ha fallado, explicado (los errores de wimgapi y de la instantánea ya vienen en castellano).</summary>
    private static string Explain(Exception ex, string destination) => ex switch
    {
        UnauthorizedAccessException => $"Windows no ha dejado escribir en {destination} ({ex.Message.TrimEnd('.')}). Comprueba que no sea de solo lectura.",
        ManagementException or COMException =>
            $"El servicio de instantáneas de Windows no responde ({ex.Message.Trim().TrimEnd('.')}): reinicia el equipo y vuelve a intentarlo.",
        _ => ex.Message,
    };

    /// <summary>Lo que ocupan el archivo de paginación, el de hibernación y el de intercambio de C:, que no van en la imagen.</summary>
    private static long SystemFilesSize()
    {
        try
        {
            var root = new DirectoryInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:");
            return root.EnumerateFiles("*.sys")
                .Where(f => SystemFiles.Contains(f.Name, StringComparer.OrdinalIgnoreCase))
                .Sum(f => f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido mirar lo que ocupa el archivo de paginación: {ex.Message}");
            return 0;
        }
    }

    /// <summary>Si los discos no dicen nada de C: (pasa con algún disco raro), se lee de la unidad.</summary>
    private static (long Used, long Size, long Free) SystemDrive(char letter)
    {
        try
        {
            var drive = new DriveInfo($"{letter}:\\");
            return (drive.TotalSize - drive.TotalFreeSpace, drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido leer {letter}:: {ex.Message}");
            return (0, 0, 0);
        }
    }

    /// <summary>Lo que tarda, aproximado: DISM comprime más o menos un giga por minuto en un SSD.</summary>
    private static string Duration(long used)
    {
        var minutes = Math.Max(5, (int)Math.Ceiling(used / 1e9));
        if (minutes < 60) return $"unos {(int)Math.Ceiling(minutes / 5.0) * 5} minutos";
        var hours = Math.Round(minutes / 60.0 * 2) / 2;
        return hours <= 1 ? "una hora" : $"unas {hours.ToString("0.#", MachineInfo.Spanish)} horas";
    }

    private void NotifyAll() => Notify("");

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
