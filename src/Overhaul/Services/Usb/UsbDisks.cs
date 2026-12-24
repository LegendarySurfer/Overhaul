using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Usb;

public sealed record UsbPartition(int Number, long Offset, long Size, char? Letter, string Label, string FileSystem, long FreeBytes);

/// <summary>Si el disco tiene Ventoy y qué versión. Version es null si no se ha podido leer.</summary>
public sealed record VentoyStatus(bool Installed, string? Version, string Note)
{
    public static VentoyStatus None { get; } = new(false, null, "");
}

public sealed record UsbDisk(
    int Number,
    string Name,
    string SerialNumber,
    long Size,
    string PartitionStyle,
    bool IsReadOnly,
    IReadOnlyList<UsbPartition> Partitions,
    VentoyStatus Ventoy,
    bool HostsOverhaul,
    string DevicePath = "") // Ruta de interfaz del disco (el Path de MSFT_Disk), para expulsarlo.
{
    /// <summary>
    /// Si es el mismo USB: número de disco, nombre, tamaño y número de serie. El número solo no basta: al quitar un USB y
    /// poner otro, Windows puede darle el mismo. Las particiones y Ventoy sí pueden cambiar (al prepararlo).
    /// </summary>
    public bool IsSameAs(UsbDisk other) =>
        Number == other.Number && Name == other.Name && Size == other.Size && SerialNumber == other.SerialNumber;
}

/// <summary>
/// Discos USB conectados. Solo discos con bus USB: nunca aparecen discos internos ni el del sistema.
/// Para ver la versión de Ventoy lee el comienzo de su partición VTOYEFI (solo lectura; necesita administrador).
/// </summary>
public static partial class UsbDisks
{
    private const string StorageScope = @"root\Microsoft\Windows\Storage";
    private const long VentoyEfiSize = 32L << 20; // La partición VTOYEFI de Ventoy mide 32 MiB.

    public static List<UsbDisk> Detect()
    {
        // Un Windows arrancado desde USB (Windows To Go) también es USB: nunca se ofrece.
        var usbDisks = Wmi.Query("SELECT Number, FriendlyName, SerialNumber, Size, PartitionStyle, IsBoot, IsSystem, IsReadOnly, Path " +
                                 "FROM MSFT_Disk WHERE BusType = 7", StorageScope)
            .Where(d => d.Value("IsBoot") is not true && d.Value("IsSystem") is not true)
            .ToList();
        if (usbDisks.Count == 0) return []; // Lo normal al conectar otra cosa: no hace falta mirar particiones ni volúmenes.

        var overhaulLetter = OverhaulDriveLetter();
        var volumes = Wmi.Query("SELECT Path, FileSystemLabel, FileSystem, SizeRemaining FROM MSFT_Volume", StorageScope);
        var numbers = usbDisks.Select(d => (int)d.Number("Number")).ToHashSet();
        var partitions = Wmi.Query("SELECT DiskNumber, PartitionNumber, Offset, Size, DriveLetter, AccessPaths FROM MSFT_Partition", StorageScope)
            .Where(p => numbers.Contains((int)p.Number("DiskNumber")))
            .ToList();

        var disks = new List<UsbDisk>();
        foreach (var disk in usbDisks)
        {
            var number = (int)disk.Number("Number");
            var parts = partitions
                .Where(p => (int)p.Number("DiskNumber") == number)
                .OrderBy(p => p.Number("PartitionNumber"))
                .Select(p => ToPartition(p, volumes))
                .ToList();

            disks.Add(new UsbDisk(
                Number: number,
                Name: disk.Text("FriendlyName") is { Length: > 0 } name ? name : $"Disco USB {number}",
                SerialNumber: disk.Text("SerialNumber"),
                Size: (long)disk.Number("Size"),
                PartitionStyle: disk.Number("PartitionStyle") switch { 1 => "MBR", 2 => "GPT", _ => "sin particiones" },
                IsReadOnly: disk.Value("IsReadOnly") is true,
                Partitions: parts,
                Ventoy: DetectVentoy(number, parts),
                HostsOverhaul: (overhaulLetter is { } letter && parts.Any(p => p.Letter == letter)) || SimulatedHost(disk.Text("FriendlyName")),
                DevicePath: disk.Text("Path")));
        }
        return disks.OrderBy(d => d.Number).ToList();
    }

    /// <summary>
    /// Solo en Debug, para probar «Preparar este USB» en el USB de Overhaul sin ejecutarlo desde él:
    /// OVERHAUL_SIMULAR_USB_PROPIO=Kingston hace como si Overhaul se ejecutara desde el USB cuyo nombre lo contiene (salvo en
    /// la copia temporal, que es justo la que lo prepara).
    /// </summary>
    private static bool SimulatedHost(string name)
    {
#if DEBUG
        return Environment.GetEnvironmentVariable("OVERHAUL_SIMULAR_USB_PROPIO") is { Length: > 0 } simulated &&
               name.Contains(simulated, StringComparison.OrdinalIgnoreCase) && !TemporaryCopy.IsRunningFromIt;
#else
        return false;
#endif
    }

    private static UsbPartition ToPartition(WmiRow partition, List<WmiRow> volumes)
    {
        var accessPaths = partition.Value("AccessPaths") as string[] ?? [];
        var volume = volumes.FirstOrDefault(v => v.Text("Path") is { Length: > 0 } path &&
                                                 accessPaths.Contains(path, StringComparer.OrdinalIgnoreCase));
        char? letter = partition.Value("DriveLetter") is char c && char.IsLetter(c) ? char.ToUpperInvariant(c) : null;
        return new UsbPartition(
            Number: (int)partition.Number("PartitionNumber"),
            Offset: (long)partition.Number("Offset"),
            Size: (long)partition.Number("Size"),
            Letter: letter,
            Label: volume?.Text("FileSystemLabel") ?? "",
            FileSystem: volume?.Text("FileSystem") ?? "",
            FreeBytes: (long)(volume?.Number("SizeRemaining") ?? 0));
    }

    /// <summary>
    /// Ventoy deja una partición VTOYEFI de 32 MiB (FAT16) con su versión en grub.cfg, cerca del comienzo:
    /// se leen sus primeros 4 MiB y se busca la etiqueta y VENTOY_VERSION="x.y.z".
    /// </summary>
    private static VentoyStatus DetectVentoy(int diskNumber, List<UsbPartition> partitions)
    {
        var efi = partitions.FirstOrDefault(p => p.Label.Equals("VTOYEFI", StringComparison.OrdinalIgnoreCase))
                  ?? partitions.FirstOrDefault(p => p.Number >= 2 && p.Size == VentoyEfiSize);
        if (efi is null) return VentoyStatus.None;

        var head = NativeDisk.ReadRaw(diskNumber, efi.Offset, 4 << 20);
        if (head is null)
        {
#if DEBUG
            // Para probar la interfaz sin permisos: OVERHAUL_SIMULAR_VENTOY=1.0.99 hace como si los USB con VTOYEFI la tuvieran.
            if (Environment.GetEnvironmentVariable("OVERHAUL_SIMULAR_VENTOY") is { Length: > 0 } simulated &&
                efi.Label.Equals("VTOYEFI", StringComparison.OrdinalIgnoreCase))
            {
                return new VentoyStatus(true, simulated, "");
            }
#endif
            // Sin lectura directa (sin permisos de administrador) solo queda fiarse de la etiqueta.
            return efi.Label.Equals("VTOYEFI", StringComparison.OrdinalIgnoreCase)
                ? new VentoyStatus(true, null, "Para ver su versión, abre Overhaul como administrador.")
                : VentoyStatus.None;
        }

        var text = Encoding.Latin1.GetString(head);
        if (head.Length < 0x2B + 11 || text.Substring(0x2B, 11).Trim() != "VTOYEFI") return VentoyStatus.None;
        var version = VentoyVersion().Match(text);
        return version.Success
            ? new VentoyStatus(true, version.Groups[1].Value, "")
            : new VentoyStatus(true, null, "No se ha podido leer qué versión tiene.");
    }

    /// <summary>Letra de la unidad desde la que se ejecuta Overhaul (null si no es una letra, por ejemplo una ruta de red).</summary>
    private static char? OverhaulDriveLetter()
    {
        var root = Path.GetPathRoot(AppPaths.Root) ?? "";
        return root.Length >= 2 && root[1] == ':' && char.IsLetter(root[0]) ? char.ToUpperInvariant(root[0]) : null;
    }

    [GeneratedRegex("VENTOY_VERSION=\"([0-9]+(?:\\.[0-9]+)+)\"")]
    private static partial Regex VentoyVersion();
}
