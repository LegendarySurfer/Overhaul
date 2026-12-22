using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Overhaul.Services.Backup;

/// <summary>
/// Estado de Backup › Clonar disco: los discos del equipo, el de origen y el de destino que se eligen, y lo que pasará.
/// De momento solo la pantalla: clonar todavía no está hecho (CanClone es siempre false). No lee nada al abrir la
/// pestaña: al pulsar «Ver los discos».
/// </summary>
public sealed class DiskCloneState : INotifyPropertyChanged
{
    public static DiskCloneState Current { get; } = new();

    /// <summary>Lo que se deja de más en un destino más pequeño que el origen, sobre lo usado: un 5 % y un giga.</summary>
    private const double SpareRatio = 1.05;
    private const long SpareBytes = 1_000_000_000;

    private bool _loading;
    private bool _loaded;
    private string _error = "";
    private List<BackupDisk> _disks = [];
    private BackupChoice? _source;
    private BackupChoice? _destination;
    private bool _expandLargestPartition = true;
    private string _confirmText = "";

    private DiskCloneState()
    {
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsLoading => _loading;
    public bool IsLoaded => _loaded;
    public bool NeedsLoad => !_loaded && !_loading;
    public string Error => _error;
    public bool HasError => _error.Length > 0;

    public IReadOnlyList<BackupChoice> Sources { get; private set; } = [];
    public bool HasSources => Sources.Count > 0;
    public IReadOnlyList<BackupChoice> Destinations { get; private set; } = [];
    public bool HasDestinations => Destinations.Count > 0;

    /// <summary>Hasta elegir el origen, el paso 2 solo dice que falta.</summary>
    public bool NeedsSource => _loaded && _source is null;
    public bool HasSource => _source is not null;
    public bool HasBoth => _source is not null && _destination is not null;

    private BackupDisk? Source => _source?.Source as BackupDisk;
    private BackupDisk? Destination => _destination?.Source as BackupDisk;

    /// <summary>Si el destino es más grande, la partición más grande (la de Windows, normalmente) puede crecer hasta llenarlo.</summary>
    public bool CanExpand => Source is { } source && Destination is { } destination && destination.Size > source.Size;

    public bool ExpandLargestPartition
    {
        get => _expandLargestPartition;
        set
        {
            if (_expandLargestPartition == value) return;
            _expandLargestPartition = value;
            Notify();
            Notify(nameof(SummaryText));
        }
    }

    /// <summary>Lo que hay que escribir para confirmar, como en Preparar USB.</summary>
    public string ConfirmText
    {
        get => _confirmText;
        set
        {
            if (_confirmText == value) return;
            _confirmText = value;
            Notify();
            Notify(nameof(CanClone));
        }
    }

    public string SummaryText
    {
        get
        {
            if (Source is not { } source || Destination is not { } destination) return "";
            var text = $"Se copiará el disco {source.Number} ({source.Name}, {ByteSize.Amount(source.UsedBytes)} usados) en el disco " +
                       $"{destination.Number} ({destination.Name}), con las mismas particiones: Windows arrancará desde el nuevo igual que ahora.";
            if (destination.Size < source.Size) text += " Como el de destino es más pequeño, la partición más grande se reduce para que quepa.";
            else if (destination.Size > source.Size && _expandLargestPartition) text += " La partición más grande crece hasta llenar el disco nuevo.";
            return text + $" Todo lo que hay ahora en el disco {destination.Number} se borrará.";
        }
    }

    /// <summary>Clonar todavía no está hecho: el botón se ve, pero no se activa.</summary>
    public bool CanClone => false;

    /// <summary>Lee los discos (al pulsar «Ver los discos» o «Volver a mirar»). Lo elegido se olvida: los discos pueden haber cambiado.</summary>
    public async Task LoadAsync()
    {
        if (_loading) return;
        _loading = true;
        _error = "";
        NotifyAll();
        try
        {
            _disks = await Task.Run(BackupDisks.Detect);
            _source = null;
            _destination = null;
            ConfirmText = "";
            Sources = _disks.Select(SourceChoice).ToList();
            Destinations = [];
            _loaded = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning($"Clonar disco: no se han podido leer los discos: {ex.Message}");
            _error = $"No se han podido leer los discos: {ex.Message.TrimEnd('.')}.";
        }
        finally
        {
            _loading = false;
        }
        NotifyAll();
    }

    private BackupChoice SourceChoice(BackupDisk disk)
    {
        var empty = disk.Partitions.Count == 0;
        return new BackupChoice($"Disco {disk.Number} · {disk.Name}", Detail(disk), Tags(disk),
            empty ? "Está vacío: no tiene nada que copiar." : Partitions(disk), NoteKind.Info, !empty, disk, SourceSelected);
    }

    private void SourceSelected(BackupChoice choice)
    {
        _source = choice;
        foreach (var other in Sources.Where(s => s != choice)) other.IsSelected = false;
        _destination = null;
        ConfirmText = "";
        var source = (BackupDisk)choice.Source;
        Destinations = _disks.Where(d => d.Number != source.Number).Select(d => DestinationChoice(source, d)).ToList();
        NotifyAll();
    }

    private BackupChoice DestinationChoice(BackupDisk source, BackupDisk disk)
    {
        var needed = (long)(source.UsedBytes * SpareRatio) + SpareBytes;
        var (note, kind, canSelect) =
            disk.HostsOverhaul ? ("Aquí está Overhaul: no se puede borrar.", NoteKind.Danger, false)
            : disk.HasWindows ? ("Tiene el Windows que está en marcha: no se puede borrar.", NoteKind.Danger, false)
            : disk.IsReadOnly ? ("Es de solo lectura.", NoteKind.Danger, false)
            : disk.Size < needed ? ($"No cabe: el de origen tiene {ByteSize.Amount(source.UsedBytes)} usados.", NoteKind.Danger, false)
            : disk.Partitions.Count > 0 ? ($"Se borrará entero. Ahora tiene: {Partitions(disk)}{Smaller(source, disk, " ")}", NoteKind.Warning, true)
            : ($"Está vacío.{Smaller(source, disk, " ")}", NoteKind.Info, true);
        return new BackupChoice($"Disco {disk.Number} · {disk.Name}", Detail(disk), Tags(disk), note, kind, canSelect, disk, DestinationSelected);
    }

    private static string Smaller(BackupDisk source, BackupDisk disk, string before) =>
        disk.Size < source.Size ? before + "Es más pequeño que el de origen: la partición más grande se reduce para que quepa." : "";

    private void DestinationSelected(BackupChoice choice)
    {
        _destination = choice;
        foreach (var other in Destinations.Where(d => d != choice)) other.IsSelected = false;
        ConfirmText = "";
        NotifyAll();
    }

    /// <summary>«NVMe · 1,0 TB · GPT · 179,0 GB usados».</summary>
    private static string Detail(BackupDisk disk) => MachineInfo.JoinParts(disk.Bus, ByteSize.Amount(disk.Size),
        disk.Partitions.Count > 0 ? disk.PartitionStyle : "", disk.Partitions.Count > 0 ? $"{ByteSize.Amount(disk.UsedBytes)} usados" : "vacío");

    private static string Tags(BackupDisk disk) =>
        string.Join(" · ", new[] { disk.HasWindows ? "Windows" : "", disk.HostsOverhaul ? "Overhaul" : "" }.Where(t => t.Length > 0));

    /// <summary>«C: Windows (NTFS), EFI (FAT32), Reservada».</summary>
    private static string Partitions(BackupDisk disk) => string.Join(", ", disk.Partitions.Select(p => p.Text)) + ".";

    private void NotifyAll() => Notify("");

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
