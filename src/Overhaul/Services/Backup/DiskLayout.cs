using System.Buffers.Binary;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Overhaul.Services.Backup;

internal enum TableStyle
{
    Mbr,
    Gpt,
}

/// <summary>Una partición tal como está en la tabla del disco (lo de GPT o lo de MBR, según el disco).</summary>
internal sealed record LayoutPartition(long Offset, long Length, Guid GptType, Guid GptId, ulong GptAttributes, string GptName,
    byte MbrType, bool MbrBootable)
{
    public long End => Offset + Length;
}

/// <summary>La tabla de particiones de un disco, con su tamaño y su tamaño de sector.</summary>
internal sealed record DiskLayout(TableStyle Style, int SectorSize, long DiskSize, IReadOnlyList<LayoutPartition> Partitions);

/// <summary>
/// Leer la tabla de particiones de un disco (IOCTL_DISK_GET_DRIVE_LAYOUT_EX, que no necesita administrador) y construir una
/// nueva, GPT o MBR, para escribirla en bruto al clonar.
/// </summary>
internal static class DiskLayouts
{
    public const long MiB = 1L << 20;

    /// <summary>En GPT caben 128 particiones de 128 bytes: 16 KB de tabla, al principio y (la copia) al final.</summary>
    private const int GptEntries = 128;
    private const int GptEntrySize = 128;
    private const int GptTableBytes = GptEntries * GptEntrySize;

    public static readonly Guid EfiType = new("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    public static readonly Guid RecoveryType = new("de94bba4-06d1-4d40-a16a-bfd50179d6ac");
    public static readonly Guid MsrType = new("e3c9e316-0b5c-4db8-817d-f92df00215ae");

    /// <summary>Los tipos de particiones que no se pueden clonar copiando la tabla: discos dinámicos y Espacios de almacenamiento.</summary>
    private static readonly Guid[] UnsupportedGptTypes =
    [
        new("5808c8aa-7e8f-42e0-85d2-e1e90434cfb3"), new("af9b60a0-1431-4f62-bc68-3311714a69ad"), new("e75caf8f-f680-4cee-afa3-b001e56efc2d"),
    ];

    /// <summary>Lee la tabla de particiones del disco. Lanza InvalidOperationException si es una que no se sabe clonar.</summary>
    public static DiskLayout Read(int diskNumber)
    {
        using var handle = CreateFileW($@"\\.\PhysicalDrive{diskNumber}", 0, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), $"No se ha podido abrir el disco {diskNumber}.");
        return Read(handle);
    }

    /// <summary>La tabla de particiones del disco abierto en handle, tal como está ahora.</summary>
    public static DiskLayout Read(SafeFileHandle handle)
    {
        var (sectorSize, diskSize) = Geometry(handle);
        return Parse(QueryLayout(handle), sectorSize, diskSize);
    }

    /// <summary>El tamaño de sector (lógico) y el del disco.</summary>
    public static (int SectorSize, long DiskSize) Geometry(SafeFileHandle handle)
    {
        var buffer = new byte[256];
        if (!DeviceIoControl(handle, IoctlDiskGetDriveGeometryEx, null, 0, buffer, buffer.Length, out _, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "No se ha podido leer el tamaño del disco.");
        }
        // DISK_GEOMETRY_EX: DISK_GEOMETRY (Cylinders 8, MediaType 4, TracksPerCylinder 4, SectorsPerTrack 4, BytesPerSector 4) y DiskSize.
        return (BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(20)), BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(24)));
    }

    private static byte[] QueryLayout(SafeFileHandle handle)
    {
        for (var size = 48 + 144 * 128; ; size *= 2)
        {
            var buffer = new byte[size];
            if (DeviceIoControl(handle, IoctlDiskGetDriveLayoutEx, null, 0, buffer, buffer.Length, out var returned, IntPtr.Zero)) return buffer[..returned];
            var error = Marshal.GetLastWin32Error();
            if (error != ErrorInsufficientBuffer || size > 1 << 20) throw new Win32Exception(error, "No se ha podido leer la tabla de particiones.");
        }
    }

    /// <summary>Interpreta DRIVE_LAYOUT_INFORMATION_EX (con PARTITION_INFORMATION_EX de 144 bytes a partir del byte 48).</summary>
    internal static DiskLayout Parse(byte[] buffer, int sectorSize, long diskSize)
    {
        var span = buffer.AsSpan();
        var style = BinaryPrimitives.ReadInt32LittleEndian(span);
        var count = BinaryPrimitives.ReadInt32LittleEndian(span[4..]);
        if (style == 2) throw new InvalidOperationException("El disco de origen no tiene tabla de particiones.");
        if (style is not (0 or 1)) throw new InvalidOperationException($"El disco de origen tiene una tabla de particiones que no se conoce ({style}).");

        var partitions = new List<LayoutPartition>();
        for (var i = 0; i < count && 48 + 144 * (i + 1) <= buffer.Length; i++)
        {
            var entry = span.Slice(48 + 144 * i, 144);
            var offset = BinaryPrimitives.ReadInt64LittleEndian(entry[8..]);
            var length = BinaryPrimitives.ReadInt64LittleEndian(entry[16..]);
            if (style == 1)
            {
                var type = new Guid(entry.Slice(32, 16));
                if (type == Guid.Empty || length <= 0) continue;
                if (UnsupportedGptTypes.Contains(type))
                {
                    throw new InvalidOperationException("El disco de origen es un disco dinámico o de Espacios de almacenamiento: no se puede clonar.");
                }
                var name = Encoding.Unicode.GetString(entry.Slice(72, 72)).TrimEnd('\0');
                partitions.Add(new LayoutPartition(offset, length, type, new Guid(entry.Slice(48, 16)),
                    BinaryPrimitives.ReadUInt64LittleEndian(entry[64..]), name, 0, false));
            }
            else
            {
                var type = entry[32];
                if (type == 0 || length <= 0) continue;
                if (type is 0x05 or 0x0F or 0x85)
                {
                    throw new InvalidOperationException("El disco de origen tiene particiones lógicas (MBR extendida): no se puede clonar.");
                }
                if (type == 0x42) throw new InvalidOperationException("El disco de origen es un disco dinámico: no se puede clonar.");
                partitions.Add(new LayoutPartition(offset, length, Guid.Empty, Guid.Empty, 0, "", type, entry[33] != 0));
            }
        }
        if (style == 0 && partitions.Count > 4) throw new InvalidOperationException("El disco de origen tiene más de cuatro particiones MBR: no se puede clonar.");
        return new DiskLayout(style == 1 ? TableStyle.Gpt : TableStyle.Mbr, sectorSize, diskSize, partitions.OrderBy(p => p.Offset).ToList());
    }

    /// <summary>Dónde pueden ir las particiones en un disco de ese tamaño: del primer byte libre al último (sin incluir).</summary>
    public static (long First, long End) Usable(TableStyle style, long diskSize, int sectorSize)
    {
        var sectors = diskSize / sectorSize;
        if (style == TableStyle.Gpt)
        {
            var tableSectors = GptTableBytes / sectorSize;
            // LBA 0 (MBR de protección), 1 (cabecera) y la tabla; al final, la copia de la tabla y de la cabecera.
            return ((2L + tableSectors) * sectorSize, (sectors - 1 - tableSectors) * sectorSize);
        }
        // En MBR, las posiciones van en sectores de 32 bits: más allá de 2 TB (con sectores de 512) no se puede usar.
        return (sectorSize, Math.Min(sectors, 0xFFFFFFFFL) * sectorSize);
    }

    /// <summary>Una partición de la tabla nueva.</summary>
    internal sealed record NewPartition(long Offset, long Length, LayoutPartition Source, Guid NewId);

    /// <summary>
    /// La tabla GPT nueva: lo que va al principio del disco (MBR de protección, cabecera y tabla) y lo que va al final (la
    /// copia de la tabla y la cabecera de reserva), con sus posiciones en bytes.
    /// </summary>
    public static (byte[] Head, byte[] Tail, long TailOffset) BuildGpt(long diskSize, int sectorSize, Guid diskId, IReadOnlyList<NewPartition> partitions)
    {
        if (partitions.Count > GptEntries) throw new InvalidOperationException("Demasiadas particiones para una tabla GPT.");
        var sectors = diskSize / sectorSize;
        var lastLba = sectors - 1;
        var tableSectors = GptTableBytes / sectorSize;
        var (first, end) = Usable(TableStyle.Gpt, diskSize, sectorSize);

        var table = new byte[GptTableBytes];
        for (var i = 0; i < partitions.Count; i++)
        {
            var p = partitions[i];
            if (p.Offset % sectorSize != 0 || p.Length % sectorSize != 0) throw new InvalidOperationException("Una partición no está alineada con los sectores del disco.");
            if (p.Offset < first || p.Offset + p.Length > end) throw new InvalidOperationException("Una partición se sale del disco de destino.");
            var entry = table.AsSpan(i * GptEntrySize, GptEntrySize);
            p.Source.GptType.TryWriteBytes(entry);
            p.NewId.TryWriteBytes(entry[16..]);
            BinaryPrimitives.WriteInt64LittleEndian(entry[32..], p.Offset / sectorSize);
            BinaryPrimitives.WriteInt64LittleEndian(entry[40..], (p.Offset + p.Length) / sectorSize - 1);
            BinaryPrimitives.WriteUInt64LittleEndian(entry[48..], p.Source.GptAttributes);
            var name = Encoding.Unicode.GetBytes(p.Source.GptName);
            name.AsSpan(0, Math.Min(name.Length, 72)).CopyTo(entry[56..]);
        }
        var tableCrc = Crc32.Compute(table);

        byte[] Header(long myLba, long alternateLba, long tableLba)
        {
            var header = new byte[sectorSize];
            var h = header.AsSpan();
            "EFI PART"u8.CopyTo(h);
            BinaryPrimitives.WriteUInt32LittleEndian(h[8..], 0x00010000);
            BinaryPrimitives.WriteUInt32LittleEndian(h[12..], 92);
            BinaryPrimitives.WriteInt64LittleEndian(h[24..], myLba);
            BinaryPrimitives.WriteInt64LittleEndian(h[32..], alternateLba);
            BinaryPrimitives.WriteInt64LittleEndian(h[40..], first / sectorSize);
            BinaryPrimitives.WriteInt64LittleEndian(h[48..], end / sectorSize - 1);
            diskId.TryWriteBytes(h[56..]);
            BinaryPrimitives.WriteInt64LittleEndian(h[72..], tableLba);
            BinaryPrimitives.WriteUInt32LittleEndian(h[80..], GptEntries);
            BinaryPrimitives.WriteUInt32LittleEndian(h[84..], GptEntrySize);
            BinaryPrimitives.WriteUInt32LittleEndian(h[88..], tableCrc);
            BinaryPrimitives.WriteUInt32LittleEndian(h[16..], Crc32.Compute(header.AsSpan(0, 92)));
            return header;
        }

        // Principio: LBA 0 (MBR de protección: una partición 0xEE que ocupa todo el disco), LBA 1 (cabecera) y la tabla.
        var head = new byte[(2 + tableSectors) * sectorSize];
        var mbr = head.AsSpan(0, 512);
        mbr[446 + 1] = 0x00;
        mbr[446 + 2] = 0x02;
        mbr[446 + 4] = 0xEE;
        mbr[446 + 5] = 0xFF;
        mbr[446 + 6] = 0xFF;
        mbr[446 + 7] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(mbr[(446 + 8)..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr[(446 + 12)..], (uint)Math.Min(sectors - 1, 0xFFFFFFFFL));
        mbr[510] = 0x55;
        mbr[511] = 0xAA;
        Header(1, lastLba, 2).CopyTo(head, sectorSize);
        table.CopyTo(head, 2 * sectorSize);

        // Final: la copia de la tabla y, en el último sector, la cabecera de reserva.
        var tail = new byte[(tableSectors + 1) * sectorSize];
        table.CopyTo(tail, 0);
        Header(lastLba, 1, lastLba - tableSectors).CopyTo(tail, tableSectors * sectorSize);
        return (head, tail, (lastLba - tableSectors) * sectorSize);
    }

    /// <summary>
    /// El primer sector de un disco MBR nuevo: el código de arranque del de origen (los primeros 440 bytes), una firma nueva
    /// y las particiones, con la activa marcada.
    /// </summary>
    public static byte[] BuildMbr(int sectorSize, byte[] bootCode, uint signature, IReadOnlyList<NewPartition> partitions)
    {
        if (partitions.Count > 4) throw new InvalidOperationException("En MBR solo caben cuatro particiones.");
        var sector = new byte[sectorSize];
        var s = sector.AsSpan();
        bootCode.AsSpan(0, Math.Min(bootCode.Length, 440)).CopyTo(s);
        BinaryPrimitives.WriteUInt32LittleEndian(s[440..], signature);
        for (var i = 0; i < partitions.Count; i++)
        {
            var p = partitions[i];
            var start = p.Offset / sectorSize;
            var count = p.Length / sectorSize;
            if (p.Offset % sectorSize != 0 || p.Length % sectorSize != 0 || start + count > 0xFFFFFFFFL)
            {
                throw new InvalidOperationException("Una partición no cabe en una tabla MBR.");
            }
            var entry = s.Slice(446 + 16 * i, 16);
            entry[0] = p.Source.MbrBootable ? (byte)0x80 : (byte)0;
            // Las posiciones van por LBA: los campos CHS se dejan en el máximo, como hace Windows con discos grandes.
            entry[1] = 0xFE;
            entry[2] = 0xFF;
            entry[3] = 0xFF;
            entry[4] = p.Source.MbrType;
            entry[5] = 0xFE;
            entry[6] = 0xFF;
            entry[7] = 0xFF;
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], (uint)start);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[12..], (uint)count);
        }
        s[510] = 0x55;
        s[511] = 0xAA;
        return sector;
    }

    private const int ErrorInsufficientBuffer = 122;
    private const uint FileShareRead = 1;
    private const uint FileShareWrite = 2;
    private const uint OpenExisting = 3;
    private const uint IoctlDiskGetDriveGeometryEx = 0x000700A0;
    private const uint IoctlDiskGetDriveLayoutEx = 0x00070050;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, byte[] output, int outputSize,
        out int returned, IntPtr overlapped);
}

/// <summary>CRC-32 (el de zip y de GPT).</summary>
internal static class Crc32
{
    private static readonly uint[] Table = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFF;
        foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFF;
    }
}
