using static Overhaul.Services.Backup.DiskLayouts;

namespace Overhaul.Services.Backup;

/// <summary>
/// Dónde va cada partición en el disco de destino. Las de antes de la más grande quedan donde estaban; las de después se
/// llevan al final del disco nuevo si cambia de tamaño (así la más grande puede crecer o encoger en medio).
/// </summary>
/// <param name="Partitions">Las particiones nuevas, en orden, con su posición y su tamaño en el destino.</param>
/// <param name="Largest">Cuál es la más grande (la que se reduce o se amplía), por su posición en la lista.</param>
/// <param name="ShrinkTo">Si el destino es más pequeño: a cuánto hay que reducir la más grande en el disco de origen.</param>
/// <param name="ExpandTo">Si se amplía: el tamaño que tendrá la más grande en el destino.</param>
internal sealed record ClonePlan(DiskLayout Source, long DestinationSize, IReadOnlyList<NewPartition> Partitions, int Largest,
    long? ShrinkTo, long? ExpandTo, Guid NewDiskId, uint NewSignature)
{
    /// <summary>Ampliar solo vale la pena si quedan al menos 256 MB.</summary>
    private const long MinExpansion = 256 * MiB;

    /// <summary>Lo menos que se deja a la partición más grande al reducirla.</summary>
    private const long MinShrunk = 1L << 30;

    /// <summary>
    /// Calcula el plan. resizable: si la partición más grande se puede reducir y ampliar con Windows (NTFS). Lanza
    /// InvalidOperationException, con la explicación, si no se puede clonar en ese disco.
    /// </summary>
    public static ClonePlan Create(DiskLayout source, long destinationSize, int destinationSectorSize, bool expand, bool resizable)
    {
        var parts = source.Partitions.OrderBy(p => p.Offset).ToList();
        if (parts.Count == 0) throw new InvalidOperationException("El disco de origen no tiene particiones: no hay nada que copiar.");
        if (destinationSectorSize != source.SectorSize)
        {
            throw new InvalidOperationException($"Los discos tienen distinto tamaño de sector ({source.SectorSize} y {destinationSectorSize} bytes): " +
                                                "Windows no arrancaría desde la copia.");
        }
        var sectorSize = source.SectorSize;
        var (first, end) = Usable(source.Style, destinationSize, sectorSize);
        var largest = parts.IndexOf(parts.MaxBy(p => p.Length)!);
        var big = parts[largest];
        var tail = parts.Skip(largest + 1).ToList();
        var sourceEnd = parts.Max(p => p.End);

        // Si las de después de la más grande van al final del disco nuevo, dónde empezarían (alineado a 1 MB).
        var tailStart = tail.Count > 0 ? AlignDown(end - (sourceEnd - tail[0].Offset), MiB) : AlignDown(end, MiB);
        long shift = 0;
        var bigLength = big.Length;
        long? shrinkTo = null, expandTo = null;

        if (sourceEnd > end)
        {
            // No cabe tal cual: las de después van al final y, si aun así no cabe, la más grande se reduce.
            var room = AlignDown(tailStart - big.Offset, MiB);
            if (room < big.Length)
            {
                if (!resizable)
                {
                    throw new InvalidOperationException("El disco de destino es más pequeño y la partición más grande del de origen no es de Windows (NTFS): " +
                                                        "no se puede reducir para que quepa.");
                }
                if (room < MinShrunk) throw new InvalidOperationException("El disco de destino es demasiado pequeño para las particiones del de origen.");
                shrinkTo = room;
                bigLength = room;
            }
            if (tail.Count > 0) shift = tailStart - tail[0].Offset;
        }
        else if (expand && resizable && tailStart - big.End >= MinExpansion && (tail.Count == 0 || tailStart >= tail[0].Offset))
        {
            expandTo = AlignDown(tailStart - big.Offset, MiB);
            if (tail.Count > 0) shift = tailStart - tail[0].Offset;
        }

        var planned = new List<NewPartition>();
        for (var i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            var offset = i > largest ? p.Offset + shift : p.Offset;
            var length = i == largest ? bigLength : p.Length;
            planned.Add(new NewPartition(offset, length, p, Guid.NewGuid()));
        }

        // Comprobaciones: dentro del disco, sin pisarse y alineadas a los sectores.
        for (var i = 0; i < planned.Count; i++)
        {
            var p = planned[i];
            if (p.Offset < first || p.Offset + p.Length > end || p.Offset % sectorSize != 0 || p.Length % sectorSize != 0)
            {
                throw new InvalidOperationException("Las particiones no caben bien en el disco de destino.");
            }
            if (i > 0 && planned[i - 1].Offset + planned[i - 1].Length > p.Offset)
            {
                throw new InvalidOperationException("Las particiones se pisarían en el disco de destino.");
            }
        }
        if (expandTo is { } size && planned[largest].Offset + size > (largest + 1 < planned.Count ? planned[largest + 1].Offset : end))
        {
            throw new InvalidOperationException("La partición ampliada se saldría de su sitio.");
        }

        var signature = (uint)Random.Shared.NextInt64(1, uint.MaxValue);
        return new ClonePlan(source, destinationSize, planned, largest, shrinkTo, expandTo, Guid.NewGuid(), signature);
    }

    /// <summary>El plan con el tamaño real de la más grande después de reducirla en el origen (Windows puede redondear).</summary>
    public ClonePlan WithShrunkLength(long length)
    {
        if (length > ShrinkTo) throw new InvalidOperationException("Windows no ha reducido la partición lo suficiente.");
        var partitions = Partitions.ToList();
        partitions[Largest] = partitions[Largest] with { Length = length };
        return this with { Partitions = partitions };
    }

    private static long AlignDown(long value, long unit) => value / unit * unit;
}
