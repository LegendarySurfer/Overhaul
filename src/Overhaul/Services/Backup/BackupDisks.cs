using System.IO;

namespace Overhaul.Services.Backup;

/// <summary>Una partición: su letra (si tiene), etiqueta, sistema de archivos, tamaño y espacio libre.</summary>
/// <param name="Kind">Lo que es por su tipo, si es una de las de Windows: «EFI», «Recuperación», «Reservada de Microsoft».</param>
public sealed record BackupPartition(char? Letter, string Label, string FileSystem, long Size, long FreeBytes, string Kind = "")
{
    /// <summary>Lo usado. Las que no tienen un sistema de archivos que Windows lea (la reservada de Microsoft…) cuentan enteras.</summary>
    public long UsedBytes => FileSystem.Length > 0 ? Math.Max(0, Size - FreeBytes) : Size;

    /// <summary>«C: Windows (NTFS)», «EFI (FAT32)», «Reservada»…</summary>
    public string Text
    {
        get
        {
            var name = Label.Length > 0 ? Label : Kind.Length > 0 ? Kind : FileSystem.Length > 0 ? "sin nombre" : "de otro sistema";
            var head = Letter is { } letter ? $"{letter}: {name}" : name;
            return FileSystem.Length > 0 ? $"{head} ({FileSystem})" : head;
        }
    }
}

/// <summary>Un disco físico: interno, externo o USB, con sus particiones.</summary>
/// <param name="Bus">NVMe, SATA, USB, tarjeta SD…</param>
/// <param name="HasWindows">Si tiene el Windows que está en marcha (o su arranque).</param>
/// <param name="HostsOverhaul">Si es el disco desde el que se ejecuta Overhaul.</param>
/// <param name="Identity">
/// Lo que distingue a este disco de otro igual en el mismo lector: su identificador y número de serie, la firma de su
/// tabla de particiones y dónde empieza y cuánto ocupa cada partición. Si cambia, es otra tarjeta (o la han tocado).
/// </param>
public sealed record BackupDisk(int Number, string Name, string Bus, long Size, string PartitionStyle, bool HasWindows,
    bool HostsOverhaul, bool IsReadOnly, IReadOnlyList<BackupPartition> Partitions, string Identity = "")
{
    public long UsedBytes => Partitions.Sum(p => p.UsedBytes);
}

/// <summary>
/// Todos los discos del equipo, para la sección Backup: a diferencia de los de Preparar USB (UsbDisks), aquí salen también
/// los internos y el de Windows. Solo lee (Storage de WMI); no hace falta ser administrador.
/// </summary>
internal static class BackupDisks
{
    private const string StorageScope = @"root\Microsoft\Windows\Storage";

    public static List<BackupDisk> Detect()
    {
        var overhaulLetter = Path.GetPathRoot(AppPaths.Root) is [var root, ':', ..] && char.IsLetter(root) ? char.ToUpperInvariant(root) : (char?)null;
        var volumes = Wmi.Query("SELECT Path, FileSystemLabel, FileSystem, SizeRemaining FROM MSFT_Volume", StorageScope);
        var partitions = Wmi.Query("SELECT DiskNumber, PartitionNumber, Offset, Size, DriveLetter, AccessPaths, GptType, MbrType FROM MSFT_Partition", StorageScope);

        var disks = new List<BackupDisk>();
        foreach (var disk in Wmi.Query("SELECT Number, FriendlyName, Size, PartitionStyle, BusType, IsBoot, IsSystem, IsReadOnly, IsOffline, " +
                                       "UniqueId, SerialNumber, Guid, Signature FROM MSFT_Disk", StorageScope))
        {
            if (disk.Value("IsOffline") is true) continue;
            var number = (int)disk.Number("Number");
            var rows = partitions
                .Where(p => (int)p.Number("DiskNumber") == number)
                .OrderBy(p => p.Number("PartitionNumber"))
                .ToList();
            var parts = rows.Select(p => ToPartition(p, volumes)).ToList();
            var identity = string.Join("|", disk.Text("UniqueId"), disk.Text("SerialNumber").Trim(), disk.Text("Guid"), disk.Number("Signature"),
                disk.Number("Size"), string.Join(",", rows.Select(p => $"{p.Number("Offset")}+{p.Number("Size")}")));
            disks.Add(new BackupDisk(
                Number: number,
                Name: MachineInfo.CleanDeviceName(disk.Text("FriendlyName")) is { Length: > 0 } name ? name : $"Disco {number}",
                Bus: Bus(disk.Number("BusType")),
                Size: (long)disk.Number("Size"),
                PartitionStyle: disk.Number("PartitionStyle") switch { 1 => "MBR", 2 => "GPT", _ => "sin particiones" },
                HasWindows: disk.Value("IsBoot") is true || disk.Value("IsSystem") is true,
                HostsOverhaul: overhaulLetter is { } letter && parts.Any(p => p.Letter == letter),
                IsReadOnly: disk.Value("IsReadOnly") is true,
                Partitions: parts,
                Identity: identity));
        }
        Log.Debug($"Backup: {disks.Count} discos ({string.Join(", ", disks.Select(d => $"{d.Number} {d.Bus} {ByteSize.Amount(d.Size)}"))}).");
        return disks.OrderBy(d => d.Number).ToList();
    }

    private static string Bus(ulong busType) => busType switch
    {
        7 => "USB",
        12 => "tarjeta SD",
        13 => "tarjeta MMC",
        _ => MachineInfo.DiskBusType(busType),
    };

    private static BackupPartition ToPartition(WmiRow partition, List<WmiRow> volumes)
    {
        var accessPaths = partition.Value("AccessPaths") as string[] ?? [];
        var volume = volumes.FirstOrDefault(v => v.Text("Path") is { Length: > 0 } path && accessPaths.Contains(path, StringComparer.OrdinalIgnoreCase));
        char? letter = partition.Value("DriveLetter") is char c && char.IsLetter(c) ? char.ToUpperInvariant(c) : null;
        return new BackupPartition(letter, volume?.Text("FileSystemLabel") ?? "", volume?.Text("FileSystem") ?? "",
            (long)partition.Number("Size"), (long)(volume?.Number("SizeRemaining") ?? 0), Kind(partition));
    }

    /// <summary>Las particiones de Windows por su tipo, que no suelen tener etiqueta ni volumen visible.</summary>
    private static string Kind(WmiRow partition) => partition.Text("GptType").Trim('{', '}').ToLowerInvariant() switch
    {
        "c12a7328-f81f-11d2-ba4b-00a0c93ec93b" => "EFI",
        "e3c9e316-0b5c-4db8-817d-f92df00215ae" => "Reservada de Microsoft",
        "de94bba4-06d1-4d40-a16a-bfd50179d6ac" => "Recuperación",
        "0fc63daf-8483-4772-8e79-3d69d8477de4" => "Linux",
        "0657fd6d-a4ab-43c4-84e5-0933c84b4f4f" => "Linux (intercambio)",
        _ => partition.Number("MbrType") switch { 0xEF => "EFI", 0x27 => "Recuperación", 0x83 => "Linux", 0x82 => "Linux (intercambio)", _ => "" },
    };
}
