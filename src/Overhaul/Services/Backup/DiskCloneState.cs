using System.ComponentModel;
using System.IO;
using System.Management;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Overhaul.Services.Backup;

/// <summary>
/// Estado de Backup › Clonar disco: los discos del equipo, el de origen y el de destino que se eligen, lo que pasará y
/// clonar. No lee nada al abrir la pestaña: al pulsar «Ver los discos».
/// </summary>
public sealed class DiskCloneState : INotifyPropertyChanged
{
    public static DiskCloneState Current { get; } = new();

    /// <summary>Lo que se deja de más en un destino más pequeño que el origen, sobre lo usado: un 5 % y un giga.</summary>
    private const double SpareRatio = 1.05;
    private const long SpareBytes = 1_000_000_000;

    private bool _loading;
    private bool _loaded;
    private bool _busy;
    private string _error = "";
    private string _cloneError = "";
    private string _result = "";
    private List<BackupDisk> _disks = [];
    private Choice? _source;
    private Choice? _destination;
    private bool _expandLargestPartition = true;
    private string _confirmText = "";

    private DiskCloneState()
    {
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsLoading => _loading;
    public bool IsLoaded => _loaded;
    public bool NeedsLoad => !_loaded && !_loading;
    public bool IsIdle => !_busy && !_loading;
    public string Error => _error;
    public bool HasError => _error.Length > 0;
    /// <summary>Lo que ha fallado al clonar (lo de «Ver los discos» va en Error).</summary>
    public string CloneError => _cloneError;
    public bool HasCloneError => _cloneError.Length > 0;
    public string ResultText => _result;
    public bool HasResult => _result.Length > 0;
    public bool IsAdministrator { get; } = Elevation.IsAdministrator();
    public bool NotAdministrator => !IsAdministrator;

    public IReadOnlyList<Choice> Sources { get; private set; } = [];
    public bool HasSources => Sources.Count > 0;
    public IReadOnlyList<Choice> Destinations { get; private set; } = [];
    public bool HasDestinations => Destinations.Count > 0;

    /// <summary>Hasta elegir el origen, el paso 2 solo dice que falta.</summary>
    public bool NeedsSource => _loaded && _source is null;
    public bool HasSource => _source is not null;
    public bool HasBoth => _source is not null && _destination is not null;

    /// <summary>Con el origen elegido, no hay ningún otro disco donde copiarlo.</summary>
    public bool NoDestinations => HasSource && !HasDestinations;

    private BackupDisk? Source => _source?.Source as BackupDisk;
    private BackupDisk? Destination => _destination?.Source as BackupDisk;

    /// <summary>Si el destino es más grande, la partición más grande (la de Windows, normalmente) puede crecer hasta llenarlo.</summary>
    public bool CanExpand => Source is { } source && Destination is { } destination && destination.Size > source.Size && IsNtfs(Largest(source));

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
                       $"{destination.Number} ({destination.Name}), con las mismas particiones" +
                       (source.HasWindows ? ": Windows arrancará desde el nuevo igual que ahora." : ".");
            if (destination.Size < source.Size) text += $" Como el de destino es más pequeño, puede que {LargestName(source)} tenga que reducirse un rato en el de origen para que quepa; si es así, al terminar vuelve a su tamaño.";
            else if (CanExpand && _expandLargestPartition) text += $" {Capitalize(LargestName(source))} crece hasta llenar el disco nuevo.";
            return text + $" Todo lo que hay ahora en el disco {destination.Number} se borrará.";
        }
    }

    public bool CanClone => _loaded && !_busy && !_loading && IsAdministrator && _destination is { CanSelect: true } && Source is not null &&
                            _confirmText.Trim() == "BORRAR";

    /// <summary>Lee los discos (al pulsar «Ver los discos» o «Buscar otra vez»). Lo elegido se olvida: los discos pueden haber cambiado.</summary>
    public async Task LoadAsync()
    {
        if (_loading || _busy) return;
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

    /// <summary>Clona el disco de origen en el de destino. Tarda: va como tarea en segundo plano, con su progreso y cancelable.</summary>
    public async Task CloneAsync()
    {
        if (!CanClone || Source is not { } source || Destination is not { } destination) return;
        var request = new CloneRequest(source.Number, source.Identity, destination.Number, destination.Identity, CanExpand && _expandLargestPartition);

        _busy = true;
        _cloneError = "";
        _result = "";
        NotifyAll();
        var done = false;
        try
        {
            CloneResult? result = null;
            var outcome = await TaskManager.Current.RunAsync($"Clonar el disco {source.Number} en el {destination.Number}", async context =>
            {
                try
                {
                    result = await Task.Run(() => DiskCloner.Clone(request, (text, percent) => context.Report(text, percent), context.Token));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log.Warning($"Clonar disco: {ex.Message}");
                    _cloneError = Explain(ex);
                    throw;
                }
            }, cancellable: true);

            if (outcome == TaskOutcome.Completed && result is not null)
            {
                done = true;
                _result = $"Listo: el disco {destination.Number} es una copia del {source.Number} ({ByteSize.Amount(result.Copied)} copiados en " +
                          $"{Minutes(result.Elapsed)})." +
                          (source.HasWindows ? " Para usarlo, apaga el PC, quita el disco viejo (o elige el nuevo para arrancar en la BIOS) y enciéndelo." : "") +
                          string.Concat(result.Notes.Select(n => " " + n));
            }
            else if (outcome == TaskOutcome.Cancelled)
            {
                _cloneError = $"Cancelado. El disco de origen está como estaba; el {destination.Number}, si se había empezado a copiar, se ha quedado vacío.";
            }
            else if (outcome == TaskOutcome.Rejected && _cloneError.Length == 0)
            {
                _cloneError = "Hay otra tarea en marcha: espera a que termine.";
            }
        }
        finally
        {
            _busy = false;
            NotifyAll();
        }
        // Los discos han cambiado (el de destino ya tiene particiones): se vuelven a leer, sin perder el resultado.
        if (done || _cloneError.StartsWith("Cancelado", StringComparison.Ordinal)) await LoadAsync();
    }

    private Choice SourceChoice(BackupDisk disk)
    {
        var empty = disk.Partitions.Count == 0;
        return new Choice($"Disco {disk.Number} · {disk.Name}", Detail(disk), Tags(disk),
            empty ? "Está vacío: no tiene nada que copiar." : Partitions(disk), NoteKind.Info, !empty, disk, SourceSelected);
    }

    private void SourceSelected(Choice choice)
    {
        if (_busy) return;
        _source = choice;
        foreach (var other in Sources.Where(s => s != choice)) other.IsSelected = false;
        _destination = null;
        ConfirmText = "";
        var source = (BackupDisk)choice.Source;
        Destinations = _disks.Where(d => d.Number != source.Number).Select(d => DestinationChoice(source, d)).ToList();
        NotifyAll();
    }

    private Choice DestinationChoice(BackupDisk source, BackupDisk disk)
    {
        var needed = (long)(source.UsedBytes * SpareRatio) + SpareBytes;
        var smallerCannotShrink = disk.Size < source.Size && !IsNtfs(Largest(source));
        var (note, kind, canSelect) =
            disk.HostsOverhaul ? ("Aquí está Overhaul: no se puede borrar.", NoteKind.Danger, false)
            : disk.HasWindows ? ("Tiene el Windows que está en marcha: no se puede borrar.", NoteKind.Danger, false)
            : disk.IsReadOnly ? ("Es de solo lectura.", NoteKind.Danger, false)
            : disk.Size < needed ? ($"No cabe: el de origen tiene {ByteSize.Amount(source.UsedBytes)} usados.", NoteKind.Danger, false)
            : smallerCannotShrink ? ("Es más pequeño que el de origen y su partición más grande no es NTFS: no se puede reducir para que quepa.", NoteKind.Danger, false)
            : disk.Partitions.Count > 0 ? ($"Se borrará entero. Ahora tiene: {Partitions(disk)}{Smaller(source, disk, " ")}", NoteKind.Warning, true)
            : ($"Está vacío.{Smaller(source, disk, " ")}", NoteKind.Info, true);
        return new Choice($"Disco {disk.Number} · {disk.Name}", Detail(disk), Tags(disk), note, kind, canSelect, disk, DestinationSelected);
    }

    private static string Smaller(BackupDisk source, BackupDisk disk, string before) =>
        disk.Size < source.Size ? before + $"Es más pequeño que el de origen: si hace falta, {LargestName(source)} se reducirá un rato para que quepa." : "";

    private void DestinationSelected(Choice choice)
    {
        if (_busy) return;
        _destination = choice;
        foreach (var other in Destinations.Where(d => d != choice)) other.IsSelected = false;
        ConfirmText = "";
        NotifyAll();
    }

    private static BackupPartition? Largest(BackupDisk disk) => disk.Partitions.MaxBy(p => p.Size);

    private static bool IsNtfs(BackupPartition? partition) => partition?.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>«C:» o «la partición más grande».</summary>
    private static string LargestName(BackupDisk disk) => Largest(disk)?.Letter is { } letter ? $"{letter}:" : "la partición más grande";

    private static string Capitalize(string text) => text.Length > 0 ? char.ToUpperInvariant(text[0]) + text[1..] : text;

    /// <summary>«NVMe · 1,0 TB · GPT · 179,0 GB usados».</summary>
    private static string Detail(BackupDisk disk) => MachineInfo.JoinParts(disk.Bus, ByteSize.Amount(disk.Size),
        disk.Partitions.Count > 0 ? disk.PartitionStyle : "", disk.Partitions.Count > 0 ? $"{ByteSize.Amount(disk.UsedBytes)} usados" : "vacío");

    private static string Tags(BackupDisk disk) =>
        string.Join(" · ", new[] { disk.HasWindows ? "Windows" : "", disk.HostsOverhaul ? "Overhaul" : "" }.Where(t => t.Length > 0));

    /// <summary>«C: Windows (NTFS), EFI (FAT32), Reservada».</summary>
    private static string Partitions(BackupDisk disk) => string.Join(", ", disk.Partitions.Select(p => p.Text)) + ".";

    /// <summary>Lo que ha fallado, explicado (lo del clonado ya viene en castellano).</summary>
    private static string Explain(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Windows no ha dejado escribir en el disco de destino: cierra lo que lo esté usando y vuelve a intentarlo.",
        ManagementException or COMException => $"El servicio de discos o de instantáneas de Windows no responde ({ex.Message.Trim().TrimEnd('.')}): reinicia y vuelve a intentarlo.",
        _ => ex.Message,
    };

    private static string Minutes(TimeSpan elapsed) =>
        elapsed.TotalMinutes < 1 ? "menos de un minuto" : elapsed.TotalMinutes < 60 ? $"{Math.Ceiling(elapsed.TotalMinutes):0} min" : $"{elapsed.TotalHours:0.#} h";

    private void NotifyAll() => Notify("");

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
