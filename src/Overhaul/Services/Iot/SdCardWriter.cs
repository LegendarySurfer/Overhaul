using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.Xz;
using ZstdDecompressionStream = SharpCompress.Compressors.ZStandard.DecompressionStream;

namespace Overhaul.Services.Iot;

/// <summary>
/// Graba una imagen de disco (la de una Raspberry Pi) en una tarjeta o un USB, byte a byte, como Raspberry Pi Imager:
/// descomprime al vuelo (xz, gz, bz2, zst o zip), comprueba la huella de lo descomprimido y, al terminar, lee la tarjeta
/// entera para comprobar que se ha grabado bien. Necesita administrador. Borra todo lo que hubiera en la tarjeta.
/// </summary>
internal static class SdCardWriter
{
    private const int ChunkSize = 4 << 20;

    /// <summary>
    /// Lo que se escribe y se lee de una vez va en múltiplos de 4 KB: vale para las tarjetas (sectores de 512 bytes) y para
    /// los discos USB de sectores de 4 KB.
    /// </summary>
    private const int SectorSize = 4096;

    /// <summary>
    /// El primer mega (la tabla de particiones) se graba al final: hasta entonces queda a ceros y Windows no ve particiones
    /// que montar a medio grabar.
    /// </summary>
    private const int HeadSize = 1 << 20;

    /// <summary>Graba la imagen en el disco. Devuelve los bytes grabados.</summary>
    /// <param name="progress">Texto y porcentaje (0-100) de cada fase: grabar y comprobar.</param>
    public static long Write(int diskNumber, long diskSize, string imageFile, string? expectedSha256,
        Action<string, double?> progress, CancellationToken token)
    {
        var path = $@"\\.\PhysicalDrive{diskNumber}";
        var locks = DiskVolumes.Lock(diskNumber, "la tarjeta");
        try
        {
            long written;
            string hash;
            using (var device = Open(path, GenericRead | GenericWrite, FileFlagWriteThrough))
            {
                (written, hash) = WriteTo(device, diskSize, imageFile, expectedSha256, progress, token);
            }
            // Se comprueba con un acceso nuevo, para leer de la tarjeta y no de lo que acaba de pasar por el mismo.
            using (var device = Open(path, GenericRead | GenericWrite, 0))
            {
                Verify(device, written, diskSize, hash, progress, token);
                UpdateDiskProperties(device);
            }
            Log.Info($"Grabado y comprobado el disco {diskNumber}.");
            return written;
        }
        catch (UnauthorizedAccessException)
        {
            throw new IOException("Windows no ha dejado escribir en la tarjeta: cierra las ventanas del Explorador y los programas que la estén usando, y vuelve a intentarlo.");
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) == ErrorWriteProtect)
        {
            throw new IOException("La tarjeta está protegida contra escritura: mira la pestañita del lateral de la tarjeta o del adaptador.");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorWriteProtect)
        {
            throw new IOException("La tarjeta está protegida contra escritura: mira la pestañita del lateral de la tarjeta o del adaptador.");
        }
        finally
        {
            foreach (var handle in locks) handle.Dispose();
        }
    }

    /// <summary>
    /// Graba en un disco ya abierto (o en un archivo, para el arnés de pruebas). Devuelve los bytes grabados y la huella de
    /// la imagen, para comprobarla después con <see cref="Verify"/>.
    /// </summary>
    internal static (long Written, string Hash) WriteTo(SafeFileHandle device, long diskSize, string imageFile, string? expectedSha256,
        Action<string, double?> progress, CancellationToken token)
    {
        using var source = new FileStream(imageFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var image = Decompress(source, imageFile);

        // Fuera la tabla de particiones de antes, la del principio y la copia que GPT guarda al final: hasta que se
        // escriba la nueva, Windows no ve nada que montar.
        RandomAccess.Write(device, new byte[HeadSize], 0);
        if (diskSize >= 2 * HeadSize) RandomAccess.Write(device, new byte[HeadSize], diskSize / SectorSize * SectorSize - HeadSize);

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var head = new byte[HeadSize];
        var buffer = new byte[ChunkSize + SectorSize];
        long written = 0;
        var watch = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var read = ReadFull(image, buffer, ChunkSize);
            if (read == 0) break;
            sha.AppendData(buffer, 0, read);
            if (written + read > diskSize) throw new IOException("La imagen no cabe en la tarjeta.");

            var skip = 0;
            if (written < HeadSize)
            {
                skip = (int)Math.Min(HeadSize - written, read);
                Buffer.BlockCopy(buffer, 0, head, (int)written, skip);
            }
            var rest = read - skip;
            if (rest > 0)
            {
                // Hasta el siguiente múltiplo de 4 KB, sin pasarse del final del disco.
                var padded = (int)Math.Min(Align(rest), diskSize - (written + skip));
                Array.Clear(buffer, skip + rest, padded - rest);
                RandomAccess.Write(device, new ReadOnlySpan<byte>(buffer, skip, padded), written + skip);
            }
            written += read;

            if (watch.Elapsed - lastReport > TimeSpan.FromMilliseconds(400))
            {
                lastReport = watch.Elapsed;
                var percent = source.Length > 0 ? source.Position * 100.0 / source.Length : (double?)null;
                progress($"Grabando la tarjeta… {ByteSize.Amount(written)}{Speed(written, watch.Elapsed)}", percent);
            }
        }
        if (written == 0) throw new InvalidDataException("La imagen está vacía.");

        // La huella se mira antes de escribir el principio: si no coincide, la tarjeta se queda sin tabla de particiones
        // (en blanco) en vez de parecer un sistema completo que no lo es.
        var hash = Convert.ToHexStringLower(sha.GetHashAndReset());
        if (expectedSha256 is not null && hash != expectedSha256)
        {
            FlushFileBuffers(device);
            throw new InvalidDataException("La imagen descomprimida no coincide con su huella oficial: la descarga está dañada. La tarjeta se ha quedado en blanco; vuelve a intentarlo (se descargará otra vez).");
        }

        RandomAccess.Write(device, new ReadOnlySpan<byte>(head, 0, Align((int)Math.Min(written, HeadSize))), 0);
        FlushFileBuffers(device);
        Log.Info($"Grabados {ByteSize.Amount(written)} en {watch.Elapsed:mm\\:ss}{(expectedSha256 is not null ? "; la imagen coincide con su huella oficial" : "")}.");
        return (written, hash);
    }

    /// <summary>Lee lo grabado y lo compara con la huella de la imagen: así se ve si la tarjeta falla (o es falsa).</summary>
    internal static void Verify(SafeFileHandle device, long length, long diskSize, string expected, Action<string, double?> progress, CancellationToken token)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[ChunkSize];
        long done = 0;
        var watch = Stopwatch.StartNew();
        var lastReport = TimeSpan.Zero;
        while (done < length)
        {
            token.ThrowIfCancellationRequested();
            var want = (int)Math.Min(ChunkSize, Math.Min(Align64(length - done), diskSize - done));
            var read = RandomAccess.Read(device, new Span<byte>(buffer, 0, want), done);
            if (read <= 0) throw new IOException("No se ha podido leer la tarjeta para comprobarla.");
            sha.AppendData(buffer, 0, (int)Math.Min(read, length - done));
            done += read;
            if (watch.Elapsed - lastReport > TimeSpan.FromMilliseconds(400))
            {
                lastReport = watch.Elapsed;
                progress($"Comprobando lo grabado… {ByteSize.Amount(Math.Min(done, length))}{Speed(done, watch.Elapsed)}", Math.Min(done, length) * 100.0 / length);
            }
        }
        if (Convert.ToHexStringLower(sha.GetHashAndReset()) != expected)
        {
            throw new IOException("Lo grabado no coincide con la imagen: la tarjeta falla o no tiene la capacidad que dice. Prueba con otra tarjeta.");
        }
        Log.Info($"Comprobado: lo que hay en la tarjeta coincide con la imagen ({watch.Elapsed:mm\\:ss}).");
    }

    /// <summary>Abre la imagen descomprimiendo según su extensión.</summary>
    private static Stream Decompress(Stream source, string file)
    {
        var name = file.ToLowerInvariant();
        if (name.EndsWith(".xz")) return new XZStream(source);
        if (name.EndsWith(".gz")) return new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);
        if (name.EndsWith(".bz2")) return BZip2Stream.Create(source, SharpCompress.Compressors.CompressionMode.Decompress, true, true, false);
        if (name.EndsWith(".zst")) return new ZstdDecompressionStream(source, 1 << 20, true, true);
        if (name.EndsWith(".zip"))
        {
            var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
            var entry = archive.Entries.Where(e => e.Length > 0).OrderByDescending(e => e.Length).FirstOrDefault()
                        ?? throw new InvalidDataException("El zip no trae ninguna imagen.");
            return new ZipEntryStream(archive, entry.Open());
        }
        return new NonClosingStream(source);
    }

    /// <summary>Lee hasta llenar count bytes o llegar al final (los descompresores devuelven trozos de cualquier tamaño).</summary>
    private static int ReadFull(Stream stream, byte[] buffer, int count)
    {
        var total = 0;
        while (total < count)
        {
            var read = stream.Read(buffer, total, count - total);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    private static int Align(int count) => (count + SectorSize - 1) / SectorSize * SectorSize;
    private static long Align64(long count) => (count + SectorSize - 1) / SectorSize * SectorSize;

    private static string Speed(long bytes, TimeSpan elapsed) =>
        elapsed.TotalSeconds >= 2 ? $" ({ByteSize.Amount((long)(bytes / elapsed.TotalSeconds))}/s)" : "";

    /// <summary>Vacía la caché de escritura de un volumen («E:\»), para que lo escrito esté ya en la tarjeta al quitarla.</summary>
    public static void FlushVolume(string root)
    {
        using var volume = Open($@"\\.\{root.TrimEnd('\\')}", GenericRead | GenericWrite, 0);
        if (!FlushFileBuffers(volume)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    /// <summary>Pide a Windows que vuelva a leer la tabla de particiones (para que monte la partición de arranque).</summary>
    private static void UpdateDiskProperties(SafeFileHandle device)
    {
        if (!DeviceIoControl(device, IoctlDiskUpdateProperties, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
        {
            Log.Debug($"Windows no ha releído las particiones de la tarjeta: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        }
    }

    private static SafeFileHandle Open(string path, uint access, uint flags)
    {
        var handle = CreateFileW(path, access, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw error == 5
                ? new Win32Exception(error, "Windows no deja grabar la tarjeta: abre Overhaul como administrador.")
                : new Win32Exception(error);
        }
        return handle;
    }

    private const int ErrorWriteProtect = 19;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 1;
    private const uint FileShareWrite = 2;
    private const uint OpenExisting = 3;
    private const uint FileFlagWriteThrough = 0x80000000;
    private const uint IoctlDiskUpdateProperties = 0x00070140;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize,
        out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle file);

    /// <summary>La entrada de un zip, que al cerrarse cierra también el zip.</summary>
    private sealed class ZipEntryStream(ZipArchive archive, Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                archive.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>Una imagen sin comprimir: se lee tal cual, y quien la abrió la cierra.</summary>
    private sealed class NonClosingStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
