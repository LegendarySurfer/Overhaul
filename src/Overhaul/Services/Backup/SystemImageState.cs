using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Overhaul.Services.Sheet;

namespace Overhaul.Services.Backup;

/// <summary>
/// Estado de Backup › Imagen del sistema: este Windows, lo que ocupará su imagen y dónde se puede guardar. De momento solo
/// la pantalla: crear la imagen todavía no está hecho (CanCreate es siempre false). No lee nada al abrir la pestaña: al
/// pulsar «Preparar».
/// </summary>
public sealed class SystemImageState : INotifyPropertyChanged
{
    public static SystemImageState Current { get; } = new();

    // Lo usado en C: se queda en la mitad, más o menos, al comprimirlo (los programas y Windows comprimen bien; las fotos y
    // los vídeos, no): se da un margen de la mitad a seis décimas.
    private const double LowRatio = 0.5;
    private const double HighRatio = 0.6;

    private bool _loading;
    private bool _loaded;
    private string _error = "";
    private BackupChoice? _selected;

    private SystemImageState()
    {
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsLoading => _loading;
    public bool IsLoaded => _loaded;
    public bool NeedsLoad => !_loaded && !_loading;
    public string Error => _error;
    public bool HasError => _error.Length > 0;

    public string WindowsText { get; private set; } = "";
    public string SpaceText { get; private set; } = "";
    public string EstimateText { get; private set; } = "";
    public IReadOnlyList<string> Notes { get; private set; } = [];
    public bool HasNotes => Notes.Count > 0;

    public IReadOnlyList<BackupChoice> Destinations { get; private set; } = [];
    public bool HasDestinations => Destinations.Count > 0;
    public bool NoDestinations => _loaded && Destinations.Count == 0;

    /// <summary>Dónde quedará la imagen, con el destino elegido.</summary>
    public string SelectionText => _selected?.Source is BackupPartition { Letter: { } letter }
        ? $"Se guardará en {letter}:\\Imágenes del sistema\\{Environment.MachineName} {DateTime.Now:yyyy-MM-dd}."
        : "Elige dónde guardarla.";

    /// <summary>Crear la imagen todavía no está hecho: el botón se ve, pero no se activa.</summary>
    public bool CanCreate => false;

    /// <summary>Lee este Windows y los discos donde se puede guardar la imagen (al pulsar «Preparar» o «Volver a mirar»).</summary>
    public async Task LoadAsync()
    {
        if (_loading) return;
        _loading = true;
        _error = "";
        NotifyAll();
        try
        {
            var (windows, uefi, disks) = await Task.Run(() => (MachineInfo.ReadWindowsVersion(), SheetCollector.FirmwareIsUefi(), BackupDisks.Detect()));
            Build(windows, uefi, disks);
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

    private void Build(WindowsVersion windows, bool? uefi, List<BackupDisk> disks)
    {
        var systemLetter = char.ToUpperInvariant(Path.GetPathRoot(Environment.SystemDirectory)?[0] ?? 'C');
        var system = disks.SelectMany(d => d.Partitions).FirstOrDefault(p => p.Letter == systemLetter);
        var used = system?.UsedBytes ?? 0;
        var low = (long)(used * LowRatio);
        var high = (long)(used * HighRatio);

        WindowsText = MachineInfo.JoinParts($"{windows.Edition} {windows.Release}".Trim(), windows.Architecture,
            uefi switch { true => "arranque UEFI", false => "arranque BIOS antigua", _ => "" });
        SpaceText = system is null ? "" : $"{systemLetter}: tiene {ByteSize.Amount(used)} usados de {ByteSize.Amount(system.Size)}.";
        EstimateText = used == 0 ? ""
            : $"La imagen ocupará unos {ByteSize.Amount(low)} a {ByteSize.Amount(high)} (lo usado, comprimido) y tardará {Duration(used)}, más o menos.";

        var notes = new List<string>();
        if (windows.Architecture != "64 bits") notes.Add($"Este Windows es de {windows.Architecture}: la imagen solo se puede hacer de un Windows de 64 bits.");
        notes.Add("La imagen lleva todo lo de este Windows (también tus archivos) sin cifrar: guárdala en un disco que no pierdas de vista.");
        Notes = notes;

        _selected = null;
        Destinations = disks
            .SelectMany(d => d.Partitions.Where(p => p.Letter is { } letter && letter != systemLetter && p.FileSystem.Length > 0)
                .Select(p => Destination(d, p, high, system?.FreeBytes ?? 0)))
            .OrderByDescending(c => c.CanSelect)
            .ThenBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private BackupChoice Destination(BackupDisk disk, BackupPartition partition, long needed, long systemFree)
    {
        var detail = MachineInfo.JoinParts(disk.Name, disk.Bus, partition.FileSystem,
            $"{ByteSize.Amount(partition.FreeBytes)} libres de {ByteSize.Amount(partition.Size)}");
        var tags = disk.HostsOverhaul ? "Overhaul" : "";
        var fat32 = partition.FileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase);

        var (note, kind, canSelect) =
            disk.IsReadOnly ? ("Es de solo lectura.", NoteKind.Danger, false)
            : partition.FreeBytes < needed ? ($"No cabe: hacen falta unos {ByteSize.Amount(needed)} libres.", NoteKind.Danger, false)
            : fat32 && systemFree < needed ? ("Es FAT32: la imagen se crea primero en C: y se parte en trozos, pero C: no tiene sitio para ella.", NoteKind.Danger, false)
            : disk.HasWindows ? ("Está en el mismo disco que Windows: si el disco se rompe, pierdes las dos cosas. Mejor un disco externo.", NoteKind.Warning, true)
            : fat32 ? ("Es FAT32, que no admite archivos de más de 4 GB: la imagen se guarda en trozos de 3,8 GB y el script los junta al restaurarla.", NoteKind.Info, true)
            : disk.HostsOverhaul ? ("Te llevas el USB al otro PC y la restauras desde él.", NoteKind.Info, true)
            : ("", NoteKind.Info, true);
        return new BackupChoice($"{partition.Letter}: {(partition.Label.Length > 0 ? partition.Label : "sin nombre")}", detail, tags, note, kind,
            canSelect, partition, Selected);
    }

    private void Selected(BackupChoice choice)
    {
        _selected = choice;
        foreach (var other in Destinations.Where(d => d != choice)) other.IsSelected = false;
        Notify(nameof(SelectionText));
        Notify(nameof(CanCreate));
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
