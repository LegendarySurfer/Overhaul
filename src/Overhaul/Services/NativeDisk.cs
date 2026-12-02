using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Overhaul.Services;

/// <summary>Registro de salud estándar de un disco NVMe (página de log 02h).</summary>
internal sealed record NvmeHealthLog(
    byte CriticalWarning,
    int TemperatureCelsius,
    byte AvailableSpare,
    byte AvailableSpareThreshold,
    byte PercentageUsed,
    double TerabytesRead,
    double TerabytesWritten,
    ulong PowerOnHours,
    ulong UnsafeShutdowns,
    ulong MediaErrors);

/// <summary>Acceso directo (solo lectura) a los discos físicos. Necesita permisos de administrador.</summary>
internal static class NativeDisk
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareReadWrite = 0x1 | 0x2;
    private const uint OpenExisting = 3;
    private const uint FileFlagNoBuffering = 0x20000000;
    private const uint IoctlStorageQueryProperty = 0x002D1400;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize,
        byte[] output, int outputSize, out int returned, IntPtr overlapped);

    /// <summary>Lee el registro de salud de un disco NVMe, o null si no se puede (sin permisos, otro tipo de disco…).</summary>
    public static NvmeHealthLog? ReadNvmeHealth(int diskNumber)
    {
        try
        {
            return QueryNvmeHealth(diskNumber);
        }
        catch (Exception ex)
        {
            Log.Debug($"Disco {diskNumber}: error al leer el registro de salud NVMe: {ex.Message}");
            return null;
        }
    }

    private static NvmeHealthLog? QueryNvmeHealth(int diskNumber)
    {
        // La escritura que pide el handle es un requisito de la consulta: no se escribe nada en el disco.
        using var handle = Open(diskNumber, GenericRead | GenericWrite, 0);
        if (handle is null) return null;

        // STORAGE_PROPERTY_QUERY (8 bytes) + STORAGE_PROTOCOL_SPECIFIC_DATA (40) + espacio para el log (512).
        const int queryHeader = 8, protocolData = 40, logSize = 512, descriptorSize = 8 + protocolData;
        var buffer = new byte[queryHeader + protocolData + logSize];
        var span = buffer.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(span, 50);                         // StorageDeviceProtocolSpecificProperty
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], 0);                     // PropertyStandardQuery
        BinaryPrimitives.WriteInt32LittleEndian(span[(queryHeader + 0)..], 3);     // ProtocolTypeNvme
        BinaryPrimitives.WriteInt32LittleEndian(span[(queryHeader + 4)..], 2);     // NVMeDataTypeLogPage
        BinaryPrimitives.WriteInt32LittleEndian(span[(queryHeader + 8)..], 2);     // Página de salud (SMART / Health)
        BinaryPrimitives.WriteInt32LittleEndian(span[(queryHeader + 16)..], protocolData); // ProtocolDataOffset
        BinaryPrimitives.WriteInt32LittleEndian(span[(queryHeader + 20)..], logSize);      // ProtocolDataLength

        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, buffer, buffer.Length, buffer, buffer.Length, out _, IntPtr.Zero))
        {
            Log.Debug($"Disco {diskNumber}: no se puede leer el registro de salud NVMe (error {Marshal.GetLastPInvokeError()}).");
            return null;
        }

        // Respuesta: STORAGE_PROTOCOL_DATA_DESCRIPTOR (Version, Size, STORAGE_PROTOCOL_SPECIFIC_DATA) y después los datos.
        if (BinaryPrimitives.ReadInt32LittleEndian(span) != descriptorSize ||
            BinaryPrimitives.ReadInt32LittleEndian(span[4..]) != descriptorSize) return null;
        var dataOffset = BinaryPrimitives.ReadInt32LittleEndian(span[(8 + 16)..]);
        var dataLength = BinaryPrimitives.ReadInt32LittleEndian(span[(8 + 20)..]);
        if (dataOffset < protocolData || dataLength < logSize || 8 + dataOffset + logSize > buffer.Length) return null;

        var log = span.Slice(8 + dataOffset, logSize);
        var kelvin = BinaryPrimitives.ReadUInt16LittleEndian(log[1..]);
        return new NvmeHealthLog(
            CriticalWarning: log[0],
            TemperatureCelsius: kelvin > 0 ? kelvin - 273 : 0,
            AvailableSpare: log[3],
            AvailableSpareThreshold: log[4],
            PercentageUsed: log[5],
            TerabytesRead: DataUnitsToTerabytes(log[32..]),
            TerabytesWritten: DataUnitsToTerabytes(log[48..]),
            PowerOnHours: BinaryPrimitives.ReadUInt64LittleEndian(log[128..]),
            UnsafeShutdowns: BinaryPrimitives.ReadUInt64LittleEndian(log[144..]),
            MediaErrors: BinaryPrimitives.ReadUInt64LittleEndian(log[160..]));
    }

    /// <summary>
    /// Velocidad de lectura secuencial en MB/s, sin la caché de Windows: lee hasta 1 GiB (o 3 segundos)
    /// a partir del primer GiB del disco. Solo lectura. Null si no se puede medir.
    /// </summary>
    public static double? MeasureSequentialRead(int diskNumber, ulong diskSize, CancellationToken token)
    {
        using var handle = Open(diskNumber, GenericRead, FileFlagNoBuffering);
        if (handle is null) return null;

        const int blockSize = 8 << 20;
        const long maxBytes = 1L << 30;
        long start = diskSize > 4UL << 30 ? 1L << 30 : 0;

        // Sin caché, el búfer tiene que estar alineado al tamaño de sector: se reserva fijo en memoria y se alinea a 4 KiB.
        var raw = GC.AllocateArray<byte>(blockSize + 4096, pinned: true);
        var misalignment = (int)(Marshal.UnsafeAddrOfPinnedArrayElement(raw, 0).ToInt64() % 4096);
        var block = raw.AsMemory(misalignment == 0 ? 0 : 4096 - misalignment, blockSize);

        long read = 0;
        var clock = Stopwatch.StartNew();
        try
        {
            while (read < maxBytes && clock.Elapsed.TotalSeconds < 3)
            {
                token.ThrowIfCancellationRequested();
                if ((ulong)(start + read + blockSize) > diskSize) break;
                var bytes = RandomAccess.Read(handle, block.Span, start + read);
                if (bytes <= 0) break;
                read += bytes;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Debug($"Disco {diskNumber}: error al medir la lectura: {ex.Message}");
            return null;
        }
        clock.Stop();
        return read >= 64L << 20 ? read / 1e6 / clock.Elapsed.TotalSeconds : null;
    }

    /// <summary>
    /// Lee bytes en bruto de un disco (solo lectura), por ejemplo el comienzo de una partición.
    /// Null si no se puede (sin permisos, disco retirado…).
    /// </summary>
    public static byte[]? ReadRaw(int diskNumber, long offset, int length)
    {
        try
        {
            using var handle = Open(diskNumber, GenericRead, 0);
            if (handle is null) return null;

            // En un disco físico las lecturas tienen que ir alineadas al tamaño de sector: se alinea a 4 KiB.
            const int alignment = 4096;
            var start = offset / alignment * alignment;
            var skip = (int)(offset - start);
            var total = (skip + length + alignment - 1) / alignment * alignment;
            var buffer = new byte[total];
            var read = 0;
            while (read < total)
            {
                var bytes = RandomAccess.Read(handle, buffer.AsSpan(read, Math.Min(4 << 20, total - read)), start + read);
                if (bytes <= 0) break;
                read += bytes;
            }
            return read > skip ? buffer.AsSpan(skip, Math.Min(length, read - skip)).ToArray() : null;
        }
        catch (Exception ex)
        {
            Log.Debug($"Disco {diskNumber}: no se puede leer en bruto: {ex.Message}");
            return null;
        }
    }

    private static SafeFileHandle? Open(int diskNumber, uint access, uint flags)
    {
        var handle = CreateFileW($@"\\.\PhysicalDrive{diskNumber}", access, FileShareReadWrite, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;

        Log.Debug($"Disco {diskNumber}: no se puede abrir (error {Marshal.GetLastPInvokeError()}).");
        handle.Dispose();
        return null;
    }

    /// <summary>Las "unidades de datos" de NVMe son de 1000 sectores de 512 bytes.</summary>
    private static double DataUnitsToTerabytes(ReadOnlySpan<byte> value) =>
        BinaryPrimitives.ReadUInt64LittleEndian(value) * 512_000d / 1e12;
}
