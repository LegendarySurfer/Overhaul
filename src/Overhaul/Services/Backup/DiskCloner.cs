using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static Overhaul.Services.Backup.DiskLayouts;

namespace Overhaul.Services.Backup;

/// <summary>Lo que se pide al clonar: los dos discos (con su identidad, para no equivocarse si han cambiado) y si se amplía.</summary>
internal sealed record CloneRequest(int SourceNumber, string SourceIdentity, int DestinationNumber, string DestinationIdentity, bool Expand);

/// <summary>Cómo ha ido: lo copiado, lo que ha tardado y los avisos (lo que no ha salido del todo bien después de copiar).</summary>
internal sealed record CloneResult(long Copied, TimeSpan Elapsed, IReadOnlyList<string> Notes);

/// <summary>
/// Lo que Windows dice de cada partición del origen: su volumen, su letra, su sistema de archivos («» si no lo sabe), lo usado
/// y si está montado (con letra o en una carpeta), es decir, si algo puede estar escribiendo en él.
/// </summary>
internal sealed record SourceVolume(string Path, char? Letter, string FileSystem, long UsedBytes, bool Mounted);

/// <summary>
/// Clona un disco en otro: el destino queda con las mismas particiones y lo mismo dentro, y Windows arranca desde él.
/// <list type="bullet">
/// <item>Cada partición NTFS se copia desde una instantánea (así se copia entera aunque Windows la esté usando) y solo lo
/// que está en uso. Las demás (EFI, reservada, recuperación sin instantánea…) se copian enteras, en bruto.</item>
/// <item>El destino lleva identificadores nuevos (del disco y de cada partición): así pueden estar los dos conectados. Por
/// eso, al terminar, se rehace su arranque con bcdboot (sin tocar el arranque de este PC) y se borran del registro de la
/// copia las letras de este PC, para que su Windows salga como C:.</item>
/// <item>Si el destino es más pequeño, la partición más grande del origen se reduce con Windows (como en Administración de
/// discos) mientras se copia, y luego vuelve a su tamaño. Si es más grande, la de la copia se puede ampliar.</item>
/// </list>
/// La tabla de particiones del destino se escribe al final: si se cancela o falla a mitad, el destino queda vacío. Necesita
/// administrador.
/// </summary>
internal static class DiskCloner
{
    private const string StorageScope = @"\\.\root\Microsoft\Windows\Storage";
    private const int ChunkSize = 8 << 20;

    public static CloneResult Clone(CloneRequest request, Action<string, double?> progress, CancellationToken token)
    {
        using var awake = KeepAwake.Start();
        var clock = Stopwatch.StartNew();
        var notes = new List<string>();

        progress("Comprobando los discos…", null);
        if (!Elevation.IsAdministrator()) throw new InvalidOperationException("Para clonar hay que abrir Overhaul como administrador.");
        if (request.SourceNumber == request.DestinationNumber) throw new InvalidOperationException("El disco de origen y el de destino son el mismo.");
        // Los dos discos se abren antes de comprobar que son los elegidos, y desde aquí se usan siempre por estos handles: si
        // mientras tanto se desconecta uno y otro coge su número, los handles siguen siendo del elegido (y, si se ha quitado,
        // fallan). Así nunca se escribe en un disco que no es, aunque se tarde minutos en reducir el origen.
        using var source = OpenDevice($@"\\.\PhysicalDrive{request.SourceNumber}", GenericRead, NoBuffering);
        var destination = OpenDevice($@"\\.\PhysicalDrive{request.DestinationNumber}", GenericRead | GenericWrite, NoBuffering | WriteThrough);
        var locks = new List<SafeFileHandle>();
        var locked = false;
        var shrunk = false;
        ClonePlan plan;
        LayoutPartition largest;
        Dictionary<long, SourceVolume> volumes;
        string bigName;
        long copied;
        try
        {
            CheckDisks(request);
            var layout = DiskLayouts.Read(source);
            if (layout.Partitions.Count == 0) throw new InvalidOperationException("El disco de origen no tiene particiones: no hay nada que copiar.");
            volumes = SourceVolumes(request.SourceNumber);
            var (destinationSector, destinationSize) = DiskLayouts.Geometry(destination);
            largest = layout.Partitions.MaxBy(p => p.Length)!;
            var bigVolume = volumes.GetValueOrDefault(largest.Offset);
            plan = ClonePlan.Create(layout, destinationSize, destinationSector, request.Expand, bigVolume is { FileSystem: "NTFS" });
            Log.Info($"Clonar: disco {request.SourceNumber} ({layout.Style}, {layout.Partitions.Count} particiones) en el disco {request.DestinationNumber} " +
                     $"({ByteSize.Amount(destinationSize)})" + (plan.ShrinkTo is { } s ? $"; se reduce la más grande a {ByteSize.Amount(s)}" : "") +
                     (plan.ExpandTo is { } e ? $"; se amplía a {ByteSize.Amount(e)}" : "") + ".");
            bigName = bigVolume?.Letter is { } bigLetter ? $"{bigLetter}:" : "la partición más grande";

            // El destino se bloquea antes de reducir el origen: si algo lo tiene abierto, se para sin haber tocado nada.
            progress("Preparando el disco de destino…", null);
            locks = DiskVolumes.Lock(request.DestinationNumber, "el disco de destino");
            locked = true;
            try
            {
                if (plan.ShrinkTo is { } shrinkTo)
                {
                    CheckShrink(request.SourceNumber, largest, bigName, shrinkTo, progress);
                    // Desde aquí, si algo falla, se devuelve a su tamaño (si Windows no llegó a reducirla, no se toca).
                    shrunk = true;
                    plan = Shrink(source, request.SourceNumber, largest, bigName, shrinkTo, plan, progress);
                }
                token.ThrowIfCancellationRequested();
                copied = Copy(source, destination, plan, volumes, progress, token);
            }
            catch (Exception ex) when (shrunk)
            {
                shrunk = false;
                if (RestoreSource(source, request.SourceNumber, largest, bigName, progress) is { } problem)
                {
                    throw new IOException((ex is OperationCanceledException ? "Cancelado." : ex.Message) + " " + problem, ex);
                }
                throw;
            }
        }
        finally
        {
            // Que Windows vuelva a leer el disco de destino (con la tabla nueva o, si se ha parado a mitad, vacío) y lo monte.
            if (locked && !DeviceIoControl(destination, IoctlDiskUpdateProperties, null, 0, null, 0, out _, IntPtr.Zero))
            {
                Log.Debug($"Clonar: Windows no ha releído el disco de destino ({Marshal.GetLastWin32Error()}).");
            }
            foreach (var handle in locks) handle.Dispose();
            destination.Dispose();
        }

        // Copiado: lo que queda no se cancela (son unos segundos y, a medias, el disco nuevo no arrancaría), y lo que falle
        // se apunta como aviso: la copia ya está hecha.
        if (shrunk && RestoreSource(source, request.SourceNumber, largest, bigName, progress) is { } restoreProblem) notes.Add(restoreProblem);
        progress("Preparando el disco nuevo…", null);
        try
        {
            Finish(request, plan, volumes, notes);
        }
        catch (Exception ex)
        {
            Log.Warning($"Clonar: no se ha podido preparar el disco nuevo: {ex.Message}");
            notes.Add($"No se ha podido preparar el disco nuevo ({ex.Message.TrimEnd('.')}): puede que no arranque solo.");
        }
        Log.Success($"Clonar: disco {request.SourceNumber} copiado en el disco {request.DestinationNumber} ({ByteSize.Amount(copied)} en {clock.Elapsed:hh\\:mm\\:ss}).");
        return new CloneResult(copied, clock.Elapsed, notes);
    }

    /// <summary>Que los discos sigan siendo los elegidos y que el destino se pueda borrar (lo mismo que mira la pantalla).</summary>
    private static void CheckDisks(CloneRequest request)
    {
        var disks = BackupDisks.Detect();
        var source = disks.FirstOrDefault(d => d.Number == request.SourceNumber);
        var destination = disks.FirstOrDefault(d => d.Number == request.DestinationNumber);
        if (source?.Identity != request.SourceIdentity || destination?.Identity != request.DestinationIdentity)
        {
            throw new InvalidOperationException("Los discos han cambiado desde que los elegiste: pulsa «Buscar otra vez» y elígelos de nuevo.");
        }
        if (destination.HasWindows) throw new InvalidOperationException("El disco de destino tiene el Windows que está en marcha: no se puede borrar.");
        if (destination.HostsOverhaul) throw new InvalidOperationException("En el disco de destino está Overhaul: no se puede borrar.");
        if (destination.IsReadOnly) throw new InvalidOperationException("El disco de destino es de solo lectura.");
    }

    /// <summary>
    /// Los volúmenes del disco de origen, por dónde empieza su partición. Se pregunta a cada volumen (no a WMI, que si falla
    /// devuelve una lista vacía): una partición en uso nunca debe parecer una sin volumen, que se copiaría en bruto.
    /// </summary>
    private static Dictionary<long, SourceVolume> SourceVolumes(int diskNumber)
    {
        var result = new Dictionary<long, SourceVolume>();
        foreach (var (path, offset) in DiskVolumes.Placed(diskNumber))
        {
            var name = new char[64];
            var fileSystem = GetVolumeInformationW(path, null, 0, out _, out _, out _, name, name.Length)
                ? new string(name, 0, Math.Max(0, Array.IndexOf(name, '\0')))
                : "";
            var used = GetDiskFreeSpaceExW(path, out _, out var size, out var free) ? (long)(size - Math.Min(size, free)) : 0;
            // Si Windows no dice dónde está montado, se da por montado (lo seguro: instantánea obligatoria o bloquearlo).
            var mounted = DiskVolumes.PathsOf(path) is not { Count: 0 };
            result[offset] = new SourceVolume(path, DiskVolumes.LetterOf(path), fileSystem, used, mounted);
        }
        return result;
    }

    // ---- Reducir y devolver el origen ----

    /// <summary>Si Windows deja reducir la partición más grande del origen tanto como hace falta. Si no, para sin tocar nada.</summary>
    private static void CheckShrink(int diskNumber, LayoutPartition largest, string name, long shrinkTo, Action<string, double?> progress)
    {
        progress($"Mirando cuánto se puede reducir {name}…", null);
        using var partition = StoragePartition(diskNumber, largest.Offset);
        var (min, _) = SupportedSize(partition);
        if (min > shrinkTo)
        {
            throw new InvalidOperationException($"Para que quepa, {name} tendría que quedarse en {ByteSize.Amount(shrinkTo)}, pero Windows solo la puede reducir " +
                                                $"hasta {ByteSize.Amount(min)} (hay archivos que no se pueden mover, como el de paginación o los puntos de " +
                                                "restauración). No se ha tocado nada: usa un disco de destino más grande o libera espacio.");
        }
    }

    /// <summary>Reduce la partición más grande del origen para que quepa en el destino, y da el plan con su tamaño real.</summary>
    private static ClonePlan Shrink(SafeFileHandle source, int diskNumber, LayoutPartition largest, string name, long shrinkTo, ClonePlan plan,
        Action<string, double?> progress)
    {
        progress($"Reduciendo {name} a {ByteSize.Amount(shrinkTo)} mientras se copia (luego vuelve a su tamaño)…", null);
        Log.Info($"Clonar: reduciendo {name} de {ByteSize.Amount(largest.Length)} a {ByteSize.Amount(shrinkTo)}.");
        using (var partition = StoragePartition(diskNumber, largest.Offset))
        {
            Resize(partition, shrinkTo);
        }
        return plan.WithShrunkLength(CurrentLength(source, largest.Offset, name));
    }

    private static long CurrentLength(SafeFileHandle source, long offset, string name) =>
        DiskLayouts.Read(source).Partitions.FirstOrDefault(p => p.Offset == offset)?.Length
        ?? throw new InvalidOperationException($"No se encuentra la partición de {name} en el disco de origen.");

    /// <summary>
    /// Devuelve la partición reducida a su tamaño. Nunca lanza: si no puede (o se queda más pequeña de lo que era), devuelve
    /// el aviso para el usuario; si ha ido bien, null.
    /// </summary>
    private static string? RestoreSource(SafeFileHandle source, int diskNumber, LayoutPartition largest, string name, Action<string, double?> progress)
    {
        progress($"Devolviendo {name} a su tamaño…", null);
        var advice = $"amplíala en Administración de discos (clic derecho en {name} › Extender volumen).";
        try
        {
            if (CurrentLength(source, largest.Offset, name) >= largest.Length) return null;
            using (var partition = StoragePartition(diskNumber, largest.Offset))
            {
                try
                {
                    Resize(partition, largest.Length);
                }
                catch (InvalidOperationException)
                {
                    // Si no cabe justo igual (Windows redondea), hasta donde se pueda sin pasarse del tamaño que tenía.
                    var (_, max) = SupportedSize(partition);
                    Resize(partition, Math.Min(max, largest.Length));
                }
            }
            var missing = largest.Length - CurrentLength(source, largest.Offset, name);
            if (missing > MiB)
            {
                Log.Warning($"Clonar: {name} se ha quedado {ByteSize.Amount(missing)} más pequeña de lo que era.");
                return $"En el disco de origen, {name} se ha quedado {ByteSize.Amount(missing)} más pequeña de lo que era: {advice}";
            }
            Log.Info($"Clonar: {name} vuelve a tener {ByteSize.Amount(largest.Length)}.");
            return null;
        }
        catch (Exception ex)
        {
            Log.Error($"Clonar: no se ha podido devolver {name} a su tamaño: {ex.Message}");
            return $"No se ha podido devolver {name} a su tamaño en el disco de origen: {advice}";
        }
    }

    private static ManagementObject StoragePartition(int diskNumber, long offset)
    {
        using var searcher = new ManagementObjectSearcher(new ManagementScope(StorageScope),
            new ObjectQuery($"SELECT * FROM MSFT_Partition WHERE DiskNumber = {diskNumber} AND Offset = {offset}"));
        using var results = searcher.Get();
        return results.Cast<ManagementObject>().FirstOrDefault()
               ?? throw new InvalidOperationException($"Windows no encuentra la partición del disco {diskNumber}.");
    }

    private static (long Min, long Max) SupportedSize(ManagementObject partition)
    {
        using var output = partition.InvokeMethod("GetSupportedSize", null, null);
        CheckStorageResult(output, "mirar cuánto se puede cambiar el tamaño de la partición");
        return ((long)Convert.ToUInt64(output["SizeMin"]), (long)Convert.ToUInt64(output["SizeMax"]));
    }

    private static void Resize(ManagementObject partition, long size)
    {
        using var input = partition.GetMethodParameters("Resize");
        input["Size"] = (ulong)size;
        using var output = partition.InvokeMethod("Resize", input, null);
        CheckStorageResult(output, "cambiar el tamaño de la partición");
    }

    private static void CheckStorageResult(ManagementBaseObject output, string what)
    {
        var code = Convert.ToUInt32(output["ReturnValue"]);
        if (code == 0) return;
        var message = output.Properties.Cast<PropertyData>().Any(p => p.Name == "ExtendedStatus") && output["ExtendedStatus"] is ManagementBaseObject status
            ? status["Message"] as string
            : null;
        throw new InvalidOperationException($"Windows no ha podido {what} ({message?.Trim().TrimEnd('.') ?? $"código {code}"}).");
    }

    // ---- Copiar ----

    /// <summary>
    /// Copia las particiones y escribe la tabla nueva, con los discos ya abiertos y los volúmenes del destino bloqueados.
    /// Devuelve los bytes copiados. Al salir, la última escritura ya ha terminado (aunque haya fallado).
    /// </summary>
    private static long Copy(SafeFileHandle source, SafeFileHandle destination, ClonePlan plan, Dictionary<long, SourceVolume> volumes,
        Action<string, double?> progress, CancellationToken token)
    {
        var sectorSize = plan.Source.SectorSize;
        var total = plan.Partitions.Sum(p => volumes.TryGetValue(p.Source.Offset, out var v) && v.FileSystem == "NTFS" && v.UsedBytes > 0
            ? Math.Min(v.UsedBytes + 64 * MiB, p.Length)
            : p.Length);

        try
        {
            using var copier = new ChunkCopier(destination, sectorSize, total, progress, token);
            var bootCode = plan.Source.Style == TableStyle.Mbr ? copier.ReadBlock(source, 0, sectorSize) : [];

            // Lo primero, borrar las tablas de particiones que tuviera (al principio y al final): si se cancela a mitad, queda vacío.
            var tailStart = (plan.DestinationSize - MiB) / sectorSize * sectorSize;
            copier.Zero(0, MiB);
            copier.Zero(tailStart, plan.DestinationSize - tailStart);

            for (var i = 0; i < plan.Partitions.Count; i++)
            {
                var partition = plan.Partitions[i];
                var volume = volumes.GetValueOrDefault(partition.Source.Offset);
                copier.Label = $"{Describe(partition.Source, volume)} ({i + 1} de {plan.Partitions.Count})";
                CopyPartition(copier, source, partition, volume, token);
                if (partition.Offset != partition.Source.Offset) FixHiddenSectors(copier, destination, partition, sectorSize);
            }
            copier.Finish();

            // La tabla, al final.
            token.ThrowIfCancellationRequested();
            progress("Escribiendo la tabla de particiones…", 99);
            if (plan.Source.Style == TableStyle.Gpt)
            {
                var (head, tail, tailOffset) = BuildGpt(plan.DestinationSize, sectorSize, plan.NewDiskId, plan.Partitions);
                copier.WriteBlock(tailOffset, tail);
                copier.WriteBlock(0, head);
            }
            else
            {
                copier.WriteBlock(0, BuildMbr(sectorSize, bootCode, plan.NewSignature, plan.Partitions));
            }
            if (!FlushFileBuffers(destination)) Log.Debug($"Clonar: no se ha podido vaciar la caché del destino ({Marshal.GetLastWin32Error()}).");
            return copier.Done;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) == ErrorWriteProtect)
        {
            throw new IOException("El disco de destino está protegido contra escritura.", ex);
        }
    }

    /// <summary>
    /// Una partición: las NTFS (y ReFS) desde una instantánea, y en NTFS solo lo usado; las demás enteras, en bruto. Lo que
    /// está montado (con letra o en una carpeta) puede estar cambiando mientras se copia: si es NTFS y no se puede hacer su
    /// instantánea, para; si no admite instantáneas (FAT32, exFAT…), se bloquea mientras se copia, y si algo lo tiene
    /// abierto, para. Lo no montado (EFI, recuperación…) no lo usa nadie y se copia tal cual.
    /// </summary>
    private static void CopyPartition(ChunkCopier copier, SafeFileHandle source, NewPartition partition, SourceVolume? volume, CancellationToken token)
    {
        var name = Describe(partition.Source, volume);
        if (volume is { FileSystem: "NTFS" or "ReFS" })
        {
            ShadowCopy? shadow = null;
            try
            {
                shadow = ShadowCopy.Create(volume.Letter is { } letter ? $@"{letter}:\" : volume.Path);
            }
            catch (Exception ex) when (!volume.Mounted && ex is InvalidOperationException or ManagementException or COMException)
            {
                Log.Info($"Clonar: sin instantánea de {name} ({ex.Message}); no está montada, se copia entera.");
            }
            if (shadow is not null)
            {
                using (shadow)
                {
                    CopyFromSnapshot(copier, source, shadow, partition, volume.FileSystem == "NTFS");
                    if (!shadow.Exists())
                    {
                        throw new InvalidOperationException($"Windows ha borrado a mitad la instantánea de {name} (se ha quedado sin sitio " +
                                                            "para ella), así que la copia no estaría bien. Libera espacio y vuelve a intentarlo.");
                    }
                }
                return;
            }
        }
        token.ThrowIfCancellationRequested();
        using var held = volume is { Mounted: true } ? LockSourceVolume(volume, name) : null;
        copier.Copy(source, partition.Source.Offset, partition.Offset, partition.Length);
    }

    /// <summary>
    /// Bloquea un volumen del origen mientras se copia en bruto (uno montado que no admite instantáneas): así nadie lo cambia
    /// a mitad. El bloqueo dura hasta cerrar el handle. Si algo lo tiene abierto, para.
    /// </summary>
    private static SafeFileHandle LockSourceVolume(SourceVolume volume, string name)
    {
        var handle = OpenDevice(@"\\.\" + volume.Path[4..].TrimEnd('\\'), GenericRead | GenericWrite, 0);
        for (var i = 0; i < 10; i++)
        {
            if (DeviceIoControl(handle, FsctlLockVolume, null, 0, null, 0, out _, IntPtr.Zero)) return handle;
            Thread.Sleep(300);
        }
        handle.Dispose();
        throw new IOException($"Hay algo abierto en {name} (una ventana del Explorador, un archivo o un programa): ciérralo y vuelve a intentarlo. " +
                              $"De {name} no se puede hacer una instantánea, así que nada puede usarla mientras se copia.");
    }

    /// <summary>
    /// Copia desde la instantánea. En NTFS, solo los clústeres en uso (según su mapa de bits) y lo que va después del último
    /// (la copia del sector de arranque); si el mapa no se puede leer, todo.
    /// </summary>
    private static void CopyFromSnapshot(ChunkCopier copier, SafeFileHandle source, ShadowCopy shadow, NewPartition partition, bool ntfs)
    {
        using var volume = OpenDevice(shadow.Device.TrimEnd('\\'), GenericRead, NoBuffering);
        // Sin esto, NTFS no deja leer más allá de su último clúster (donde está la copia del sector de arranque).
        var extended = DeviceIoControl(volume, FsctlAllowExtendedDasdIo, null, 0, null, 0, out _, IntPtr.Zero);
        if (!extended) Log.Debug($"Clonar: la instantánea no deja leer más allá del sistema de archivos ({Marshal.GetLastWin32Error()}).");
        var length = Math.Min(VolumeLength(volume) ?? partition.Length, partition.Length);
        if (length < partition.Length) Log.Warning($"Clonar: la instantánea mide {length} bytes y la partición {partition.Length}.");

        var geometry = ntfs ? NtfsGeometry(volume) : null;
        var fsBytes = geometry is (var size, var count) ? Math.Min(size * count, length) : length;
        if (geometry is (var clusterSize, var clusters) && UsedRuns(volume, clusters, Math.Max(1, MiB / clusterSize)) is { } runs)
        {
            foreach (var (start, runLength) in runs)
            {
                var from = start * clusterSize;
                copier.Copy(volume, from, partition.Offset + from, Math.Min(runLength * clusterSize, fsBytes - from));
            }
            Log.Debug($"Clonar: {runs.Count} tramos en uso ({ByteSize.Amount(runs.Sum(r => r.Count) * clusterSize)}) copiados de la instantánea.");
        }
        else
        {
            copier.Copy(volume, 0, partition.Offset, fsBytes);
        }
        // Lo de después del sistema de archivos (en NTFS, la copia del sector de arranque): de la instantánea o, si no deja,
        // del disco de origen (no cambia mientras Windows está en marcha).
        if (length > fsBytes)
        {
            if (extended) copier.Copy(volume, fsBytes, partition.Offset + fsBytes, length - fsBytes);
            else copier.Copy(source, partition.Source.Offset + fsBytes, partition.Offset + fsBytes, length - fsBytes);
        }
    }

    /// <summary>
    /// Los tramos de clústeres en uso (FSCTL_GET_VOLUME_BITMAP), juntando los que están a menos de mergeGap clústeres (así
    /// se lee en trozos grandes). Se pide el mapa por partes: el de un disco de 1 TB ocupa 32 MB. Null si no se puede leer
    /// (entonces se copia todo).
    /// </summary>
    private static List<(long Start, long Count)>? UsedRuns(SafeFileHandle volume, long totalClusters, long mergeGap)
    {
        var output = new byte[16 + (1 << 20)];
        var input = new byte[8];
        var runs = new UsedRunBuilder(mergeGap);
        long lcn = 0;
        while (lcn < totalClusters)
        {
            BinaryPrimitives.WriteInt64LittleEndian(input, lcn);
            if (!DeviceIoControl(volume, FsctlGetVolumeBitmap, input, input.Length, output, output.Length, out var returned, IntPtr.Zero))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != ErrorMoreData)
                {
                    Log.Debug($"Clonar: no se ha podido leer el mapa de bits ({error}); se copia entera.");
                    return null;
                }
            }
            var start = BinaryPrimitives.ReadInt64LittleEndian(output);
            var bits = Math.Min(BinaryPrimitives.ReadInt64LittleEndian(output.AsSpan(8)), (long)(returned - 16) * 8);
            bits = Math.Min(bits, totalClusters - start);
            if (start > lcn || bits <= 0)
            {
                // Un mapa a medias dejaría sin copiar el resto: mejor copiarla entera.
                Log.Debug($"Clonar: el mapa de bits se ha cortado en el clúster {lcn} de {totalClusters}; se copia entera.");
                return null;
            }
            runs.Add(output, 16, start, bits);
            lcn = start + bits;
        }
        return runs.Finish(totalClusters);
    }

    /// <summary>El tamaño de clúster y los clústeres de un volumen NTFS (FSCTL_GET_NTFS_VOLUME_DATA), o null.</summary>
    private static (long ClusterSize, long Clusters)? NtfsGeometry(SafeFileHandle volume)
    {
        var buffer = new byte[128];
        if (!DeviceIoControl(volume, FsctlGetNtfsVolumeData, null, 0, buffer, buffer.Length, out _, IntPtr.Zero))
        {
            Log.Debug($"Clonar: no se han podido leer los datos NTFS ({Marshal.GetLastWin32Error()}); se copia entera.");
            return null;
        }
        // NTFS_VOLUME_DATA_BUFFER: VolumeSerialNumber, NumberSectors, TotalClusters, FreeClusters, TotalReserved, BytesPerSector, BytesPerCluster…
        var clusters = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(16));
        var clusterSize = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(44));
        return clusterSize is >= 512 and <= 2 << 20 && clusters > 0 ? (clusterSize, clusters) : null;
    }

    private static long? VolumeLength(SafeFileHandle volume)
    {
        var buffer = new byte[8];
        return DeviceIoControl(volume, IoctlDiskGetLengthInfo, null, 0, buffer, buffer.Length, out _, IntPtr.Zero)
            ? BinaryPrimitives.ReadInt64LittleEndian(buffer)
            : null;
    }

    /// <summary>
    /// Una partición que cambia de sitio (las que van detrás de la más grande): su sector de arranque guarda dónde empieza
    /// («sectores ocultos»); se pone el sitio nuevo, en el de arranque y en su copia (NTFS al final, FAT32 en el sector 6).
    /// </summary>
    private static void FixHiddenSectors(ChunkCopier copier, SafeFileHandle destination, NewPartition partition, int sectorSize)
    {
        var oldLba = (uint)(partition.Source.Offset / sectorSize);
        var newLba = (uint)(partition.Offset / sectorSize);
        var boot = copier.ReadBlock(destination, partition.Offset, sectorSize);
        var ntfs = boot.AsSpan(3, 8).SequenceEqual("NTFS    "u8);
        var fat32 = boot.AsSpan(0x52, 8).SequenceEqual("FAT32   "u8);
        var fat = fat32 || boot.AsSpan(0x36, 3).SequenceEqual("FAT"u8);
        if (!ntfs && !fat) return;

        var sectors = new List<long> { 0 };
        if (ntfs) sectors.Add(partition.Length - sectorSize);
        if (fat32) sectors.Add(6L * sectorSize);
        foreach (var at in sectors)
        {
            var sector = copier.ReadBlock(destination, partition.Offset + at, sectorSize);
            if (BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(0x1C)) != oldLba) continue;
            BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(0x1C), newLba);
            copier.WriteBlock(partition.Offset + at, sector);
        }
    }

    /// <summary>«C:», «la partición EFI», «la de recuperación»…</summary>
    private static string Describe(LayoutPartition partition, SourceVolume? volume) =>
        volume?.Letter is { } letter ? $"{letter}:"
        : partition.GptType == EfiType || partition.MbrType == 0xEF ? "la partición EFI"
        : partition.GptType == RecoveryType || partition.MbrType == 0x27 ? "la de recuperación"
        : partition.GptType == MsrType ? "la reservada de Microsoft"
        : "una partición sin letra";

    // ---- Después de copiar ----

    /// <summary>
    /// Deja el disco nuevo listo: amplía la partición más grande (si se ha pedido) y, si lleva Windows, le rehace el arranque
    /// y borra del registro de la copia las letras de este PC. Lo que falle se apunta como aviso: la copia ya está hecha.
    /// </summary>
    private static void Finish(CloneRequest request, ClonePlan plan, Dictionary<long, SourceVolume> sourceVolumes, List<string> notes)
    {
        var placed = WaitForVolumes(request.DestinationNumber, plan, sourceVolumes);
        if (placed is null)
        {
            notes.Add("Windows no ha montado todavía las particiones del disco nuevo: si no arranca desde él, vuelve a clonar.");
            return;
        }

        if (plan.ExpandTo is { } expandTo)
        {
            var big = plan.Partitions[plan.Largest];
            try
            {
                UpdateStorageCache();
                using var partition = StoragePartition(request.DestinationNumber, big.Offset);
                Resize(partition, expandTo);
                Log.Info($"Clonar: ampliada la partición más grande del disco nuevo a {ByteSize.Amount(expandTo)}.");
            }
            catch (Exception ex)
            {
                Log.Warning($"Clonar: no se ha podido ampliar la partición más grande: {ex.Message}");
                notes.Add("No se ha podido ampliar la partición más grande del disco nuevo: amplíala después en Administración de discos.");
            }
        }

        // ¿Lleva Windows? El del Windows en marcha, si se ha clonado su disco; si no, el que haya.
        var systemLetter = char.ToUpperInvariant(Path.GetPathRoot(Environment.SystemDirectory)?[0] ?? 'C');
        var windows = plan.Partitions
            .Where(p => placed.ContainsKey(p.Offset) && File.Exists(Path.Combine(placed[p.Offset], @"Windows\System32\config\SYSTEM")))
            .OrderByDescending(p => sourceVolumes.GetValueOrDefault(p.Source.Offset)?.Letter == systemLetter)
            .ThenByDescending(p => p.Length)
            .FirstOrDefault();
        if (windows is null) return;

        var added = new List<string>();
        try
        {
            var w = Letter(placed[windows.Offset], added);
            ClearMountedDevices(w, notes);

            // Arranca como arrancaba: con partición EFI (en GPT, o en MBR de tipo 0xEF, como lo deja Rufus), en UEFI; si no, en
            // BIOS desde la partición activa.
            var efi = plan.Partitions.FirstOrDefault(p => p.Source.GptType == EfiType || p.Source.MbrType == 0xEF);
            var uefi = efi is not null || plan.Source.Style == TableStyle.Gpt;
            var system = uefi ? efi : plan.Partitions.FirstOrDefault(p => p.Source.MbrBootable) ?? windows;
            if (system is null || !placed.ContainsKey(system.Offset))
            {
                notes.Add("El disco nuevo no tiene partición de arranque: no arrancará solo.");
                return;
            }
            var s = system == windows ? w : Letter(placed[system.Offset], added);
            RebuildBoot(w, s, uefi, notes);

            // La partición con el entorno de recuperación (puede haber varias de recuperación: la de WinRE y las del fabricante).
            var recovery = plan.Partitions
                .Where(p => p.Source.GptType == RecoveryType || p.Source.MbrType == 0x27 || p == windows)
                .Select(p => placed.GetValueOrDefault(p.Offset))
                .FirstOrDefault(v => v is not null && File.Exists(Path.Combine(v, @"Recovery\WindowsRE\Winre.wim")));
            if (recovery is not null) SetRecovery(w, Letter(recovery, added), notes);
        }
        catch (Exception ex)
        {
            Log.Warning($"Clonar: no se ha podido preparar el arranque del disco nuevo: {ex.Message}");
            notes.Add($"No se ha podido preparar el arranque del disco nuevo ({ex.Message.TrimEnd('.')}): puede que no arranque solo.");
        }
        finally
        {
            foreach (var mountPoint in added)
            {
                if (!DeleteVolumeMountPointW(mountPoint)) Log.Debug($"Clonar: no se ha podido quitar la letra {mountPoint} ({Marshal.GetLastWin32Error()}).");
            }
        }

        var others = plan.Partitions.Count(p => p != windows && sourceVolumes.GetValueOrDefault(p.Source.Offset)?.Letter is not null);
        if (others > 0) notes.Add("Al arrancar desde el disco nuevo, Windows sale como C:; las demás particiones con letra pueden salir con otra la primera vez.");
    }

    /// <summary>
    /// Espera a que Windows monte las particiones nuevas (hasta un minuto): todas las que en el origen tenían volumen (así
    /// están también la EFI y la de recuperación, que hacen falta para el arranque). Devuelve, por dónde empieza cada
    /// partición, su volumen («\\?\Volume{…}\»), o null si ni siquiera aparece la más grande.
    /// </summary>
    private static Dictionary<long, string>? WaitForVolumes(int diskNumber, ClonePlan plan, Dictionary<long, SourceVolume> sourceVolumes)
    {
        var expected = plan.Partitions.Where(p => sourceVolumes.ContainsKey(p.Source.Offset)).Select(p => p.Offset).ToList();
        var largest = plan.Partitions[plan.Largest].Offset;
        Dictionary<long, string> placed = [];
        for (var i = 0; i < 60; i++)
        {
            placed = DiskVolumes.Placed(diskNumber).GroupBy(v => v.Offset).ToDictionary(g => g.Key, g => g.First().Volume);
            if (placed.ContainsKey(largest) && expected.All(placed.ContainsKey)) return placed;
            Thread.Sleep(1000);
        }
        if (placed.ContainsKey(largest))
        {
            Log.Warning($"Clonar: han aparecido {placed.Count} de las {expected.Count} particiones del disco nuevo; se sigue con esas.");
            return placed;
        }
        Log.Warning("Clonar: las particiones del disco nuevo no aparecen.");
        return null;
    }

    /// <summary>La letra del volumen; si no tiene, se le pone una libre mientras se trabaja (y se apunta para quitarla).</summary>
    private static string Letter(string volume, List<string> added)
    {
        if (DiskVolumes.LetterOf(volume) is { } letter) return $"{letter}:";
        var used = Environment.GetLogicalDrives().Select(d => char.ToUpperInvariant(d[0])).ToHashSet();
        foreach (var candidate in "WVUTSRQPONMLKJIHGFE")
        {
            if (used.Contains(candidate)) continue;
            var mountPoint = $@"{candidate}:\";
            if (!SetVolumeMountPointW(mountPoint, volume)) continue;
            added.Add(mountPoint);
            return $"{candidate}:";
        }
        throw new IOException("No quedan letras libres para preparar el disco nuevo.");
    }

    /// <summary>Borra del registro de la copia las letras de este PC: al arrancar, Windows las vuelve a dar y su disco queda como C:.</summary>
    private static void ClearMountedDevices(string windows, List<string> notes)
    {
        const string key = @"HKLM\OVH_CLON";
        var hive = Path.Combine(windows + @"\", @"Windows\System32\config\SYSTEM");
        if (Run("reg.exe", $"load {key} \"{hive}\"", null).ExitCode != 0)
        {
            notes.Add("No se ha podido abrir el registro de la copia: al arrancar desde el disco nuevo, puede que Windows no salga como C:.");
            return;
        }
        try
        {
            var (code, output) = Run("reg.exe", $@"delete {key}\MountedDevices /va /f", null);
            if (code != 0)
            {
                Log.Warning($"Clonar: no se han podido borrar las letras del registro de la copia ({code}): {output.Trim()}");
                notes.Add("No se han podido borrar del registro de la copia las letras de este PC: al arrancar desde el disco nuevo, puede que Windows no salga como C:.");
            }
        }
        finally
        {
            var unloaded = false;
            for (var i = 0; i < 5 && !(unloaded = Run("reg.exe", $"unload {key}", null).ExitCode == 0); i++) Thread.Sleep(1000);
            if (!unloaded)
            {
                Log.Warning("Clonar: el registro de la copia se ha quedado cargado.");
                notes.Add("El registro de la copia se ha quedado abierto en este PC: apágalo normalmente antes de quitar el disco nuevo (no lo desconectes con el PC encendido).");
            }
        }
    }

    /// <summary>
    /// Rehace el arranque del disco nuevo: borra su almacén de arranque (que apunta a las particiones del de origen) y lo crea
    /// otra vez con bcdboot. Con /s, bcdboot no toca el arranque de este PC.
    /// </summary>
    private static void RebuildBoot(string windows, string system, bool uefi, List<string> notes)
    {
        var folder = uefi ? @"EFI\Microsoft\Boot" : "Boot";
        foreach (var name in new[] { "BCD", "BCD.LOG", "BCD.LOG1", "BCD.LOG2" })
        {
            var file = Path.Combine(system + @"\", folder, name);
            if (!File.Exists(file)) continue;
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }
        var firmware = uefi ? "UEFI" : "BIOS";
        var culture = CultureInfo.InstalledUICulture.Name;
        var locale = Directory.Exists(Path.Combine(windows + @"\", @"Windows\Boot", uefi ? "EFI" : "PCAT", culture)) ? $" /l {culture}" : "";
        var (code, output) = Run("bcdboot.exe", $@"{windows}\Windows /s {system} /f {firmware}{locale}", windows);
        if (code != 0)
        {
            Log.Warning($"Clonar: bcdboot ha fallado ({code}): {output.Trim()}");
            notes.Add("No se ha podido crear el arranque del disco nuevo (bcdboot): no arrancará solo.");
        }
    }

    /// <summary>Apunta a la copia dónde está su entorno de recuperación (el de su partición de recuperación).</summary>
    private static void SetRecovery(string windows, string recovery, List<string> notes)
    {
        var (code, output) = Run("reagentc.exe", $@"/setreimage /path {recovery}\Recovery\WindowsRE /target {windows}\Windows", windows);
        if (code == 0) return;
        Log.Warning($"Clonar: reagentc ha fallado ({code}): {output.Trim()}");
        notes.Add("La recuperación de Windows del disco nuevo puede no funcionar: si hace falta, actívala allí con «reagentc /enable» como administrador.");
    }

    /// <summary>Una herramienta de Windows: la de la copia si la tiene (es la de su versión), si no la de este Windows.</summary>
    private static (int ExitCode, string Output) Run(string tool, string arguments, string? windows)
    {
        var own = windows is null ? null : Path.Combine(windows + @"\", @"Windows\System32", tool);
        var path = own is not null && File.Exists(own) ? own : Path.Combine(Environment.SystemDirectory, tool);
        Log.Debug($"Clonar: {tool} {arguments}");
        return ProcessRunner.RunAsync(new ProcessStartInfo(path, arguments), CancellationToken.None, TimeSpan.FromMinutes(5), captureOutput: true)
            .GetAwaiter().GetResult();
    }

    /// <summary>Que el WMI de almacenamiento se entere de la tabla nueva (Update-HostStorageCache).</summary>
    private static void UpdateStorageCache()
    {
        try
        {
            using var settings = new ManagementClass(new ManagementScope(StorageScope), new ManagementPath("MSFT_StorageSetting"), null);
            using var _ = settings.InvokeMethod("UpdateHostStorageCache", null, null);
        }
        catch (Exception ex) when (ex is ManagementException or COMException)
        {
            Log.Debug($"Clonar: no se ha podido refrescar el WMI de almacenamiento: {ex.Message}");
        }
    }

    private static SafeFileHandle OpenDevice(string path, uint access, uint flags)
    {
        var handle = CreateFileW(path, access, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw error == 5
            ? new Win32Exception(error, "Windows no deja usar el disco: abre Overhaul como administrador.")
            : new Win32Exception(error, $"No se ha podido abrir {path}.");
    }

    /// <summary>
    /// Copia en trozos de 8 MB con dos búferes: mientras uno se escribe en el destino, se lee el siguiente. Sin la caché de
    /// Windows (los búferes van alineados a 4 KB). Da el progreso cada medio segundo.
    /// </summary>
    private sealed class ChunkCopier : IDisposable
    {
        private readonly SafeFileHandle _destination;
        private readonly int _sectorSize;
        private readonly long _total;
        private readonly Action<string, double?> _progress;
        private readonly CancellationToken _token;
        private readonly Memory<byte>[] _buffers = [Aligned(ChunkSize), Aligned(ChunkSize)];
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private Task _write = Task.CompletedTask;
        private int _next;
        private TimeSpan? _lastReport;

        public ChunkCopier(SafeFileHandle destination, int sectorSize, long total, Action<string, double?> progress, CancellationToken token)
        {
            _destination = destination;
            _sectorSize = sectorSize;
            _total = Math.Max(1, total);
            _progress = progress;
            _token = token;
        }

        public string Label { get; set; } = "";
        public long Done { get; private set; }

        public void Copy(SafeFileHandle source, long from, long to, long length)
        {
            while (length > 0)
            {
                _token.ThrowIfCancellationRequested();
                var count = (int)Math.Min(length, ChunkSize);
                var buffer = _buffers[_next];
                ReadExactly(source, buffer.Span[..count], from);
                Queue(buffer[..count], to);
                from += count;
                to += count;
                length -= count;
                Done += count;
                Report();
            }
        }

        public void Zero(long at, long length)
        {
            while (length > 0)
            {
                var count = (int)Math.Min(length, ChunkSize);
                var buffer = _buffers[_next];
                buffer.Span[..count].Clear();
                Queue(buffer[..count], at);
                at += count;
                length -= count;
            }
            Finish();
        }

        /// <summary>Lee unos pocos sectores (después de Finish o antes de empezar).</summary>
        public byte[] ReadBlock(SafeFileHandle handle, long at, int length)
        {
            Finish();
            var buffer = _buffers[_next];
            ReadExactly(handle, buffer.Span[..length], at);
            return buffer.Span[..length].ToArray();
        }

        /// <summary>Escribe unos pocos sectores, ya mismo.</summary>
        public void WriteBlock(long at, byte[] data)
        {
            Finish();
            if (data.Length % _sectorSize != 0) throw new ArgumentException("No va en sectores enteros.", nameof(data));
            var buffer = _buffers[_next];
            data.CopyTo(buffer.Span);
            WriteExactly(_destination, buffer.Span[..data.Length], at);
        }

        /// <summary>Espera a que termine la escritura pendiente.</summary>
        public void Finish()
        {
            var write = _write;
            _write = Task.CompletedTask;
            write.GetAwaiter().GetResult();
        }

        private void Queue(Memory<byte> data, long at)
        {
            // La escritura anterior usaba el otro búfer: hay que esperarla antes de volver a llenarlo.
            _write.GetAwaiter().GetResult();
            _write = Task.Run(() => WriteExactly(_destination, data.Span, at));
            _next ^= 1;
        }

        private void Report()
        {
            if (_lastReport is { } last && _clock.Elapsed - last < TimeSpan.FromMilliseconds(500)) return;
            _lastReport = _clock.Elapsed;
            var percent = Math.Min(99, Done * 100.0 / _total);
            var seconds = _clock.Elapsed.TotalSeconds;
            var speed = seconds >= 3 ? Done / seconds : 0;
            var remaining = speed > 0 ? TimeSpan.FromSeconds(Math.Max(0, _total - Done) / speed) : TimeSpan.Zero;
            var text = $"Copiando {Label}… {percent:0} %";
            if (speed > 0) text += $" · {ByteSize.Amount((long)speed)}/s";
            if (remaining > TimeSpan.FromMinutes(1)) text += remaining.TotalMinutes < 60 ? $" · quedan unos {Math.Ceiling(remaining.TotalMinutes):0} min" : $" · quedan unas {remaining.TotalHours:0.#} h";
            _progress(text, percent);
        }

        private static void ReadExactly(SafeFileHandle handle, Span<byte> buffer, long at)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var count = RandomAccess.Read(handle, buffer[read..], at + read);
                if (count <= 0) throw new IOException("Se ha acabado el disco de origen antes de lo esperado.");
                read += count;
            }
        }

        private static void WriteExactly(SafeFileHandle handle, ReadOnlySpan<byte> data, long at) => RandomAccess.Write(handle, data, at);

        /// <summary>Un búfer fijo en memoria y alineado a 4 KB, como pide la lectura y escritura sin caché.</summary>
        private static Memory<byte> Aligned(int size)
        {
            var raw = GC.AllocateArray<byte>(size + 4096, pinned: true);
            var misalignment = (int)(Marshal.UnsafeAddrOfPinnedArrayElement(raw, 0).ToInt64() % 4096);
            return raw.AsMemory(misalignment == 0 ? 0 : 4096 - misalignment, size);
        }

        public void Dispose()
        {
            try
            {
                Finish();
            }
            catch (Exception ex)
            {
                Log.Debug($"Clonar: la última escritura ha fallado al cerrar: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Convierte un mapa de bits de clústeres (un bit por clúster, 1 = en uso) en tramos en uso, juntando los que quedan a
    /// menos de mergeGap clústeres. El mapa puede llegar en partes seguidas.
    /// </summary>
    internal sealed class UsedRunBuilder(long mergeGap)
    {
        private readonly List<(long Start, long Count)> _runs = [];
        private long _start = -1;
        private long _end = -1;

        /// <summary>Añade bits clústeres del mapa (desde el byte offset de buffer), empezando por el clúster start.</summary>
        public void Add(byte[] buffer, int offset, long start, long bits)
        {
            for (long i = 0; i < bits;)
            {
                var value = buffer[offset + (int)(i >> 3)];
                // Bytes enteros vacíos o llenos, de golpe.
                if ((i & 7) == 0 && i + 8 <= bits && value is 0 or 0xFF)
                {
                    if (value == 0xFF) Used(start + i, 8);
                    i += 8;
                    continue;
                }
                if (((value >> (int)(i & 7)) & 1) != 0) Used(start + i, 1);
                i++;
            }
        }

        public List<(long Start, long Count)> Finish(long totalClusters)
        {
            if (_start >= 0) _runs.Add((_start, Math.Min(_end, totalClusters) - _start));
            _start = -1;
            return _runs;
        }

        private void Used(long cluster, long count)
        {
            if (_start >= 0 && cluster - _end <= mergeGap)
            {
                _end = cluster + count;
                return;
            }
            if (_start >= 0) _runs.Add((_start, _end - _start));
            _start = cluster;
            _end = cluster + count;
        }
    }

    private const int ErrorMoreData = 234;
    private const int ErrorWriteProtect = 19;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 1;
    private const uint FileShareWrite = 2;
    private const uint OpenExisting = 3;
    private const uint NoBuffering = 0x20000000;
    private const uint WriteThrough = 0x80000000;
    private const uint IoctlDiskUpdateProperties = 0x00070140;
    private const uint IoctlDiskGetLengthInfo = 0x0007405C;
    private const uint FsctlGetVolumeBitmap = 0x0009006F;
    private const uint FsctlGetNtfsVolumeData = 0x00090064;
    private const uint FsctlAllowExtendedDasdIo = 0x00090083;
    private const uint FsctlLockVolume = 0x00090018;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, byte[]? output, int outputSize,
        out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle file);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string root, char[]? volumeName, int volumeNameSize, out uint serial, out uint maxComponent,
        out uint flags, char[] fileSystemName, int fileSystemNameSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong freeToCaller, out ulong total, out ulong free);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetVolumeMountPointW(string mountPoint, string volumeName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteVolumeMountPointW(string mountPoint);
}
