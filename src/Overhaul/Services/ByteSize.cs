namespace Overhaul.Services;

/// <summary>Tamaños en español y en unidades decimales, como los anuncian los fabricantes de discos y USB.</summary>
public static class ByteSize
{
    /// <summary>Capacidad de un disco o una unidad: «32 GB», «7,8 GB», «1,5 TB», «450 MB».</summary>
    public static string Capacity(long bytes)
    {
        var gb = bytes / 1e9;
        return gb >= 1000 ? (gb / 1000).ToString("0.#", MachineInfo.Spanish) + " TB"
            : gb >= 10 ? gb.ToString("0", MachineInfo.Spanish) + " GB"
            : gb >= 1 ? gb.ToString("0.#", MachineInfo.Spanish) + " GB"
            : (bytes / 1e6).ToString("0", MachineInfo.Spanish) + " MB";
    }

    /// <summary>
    /// Tamaño de un archivo: «850 KB» por debajo de 1 MB (lo que no llega a 1 KB cuenta como 1 KB; solo lo vacío sale como
    /// «0 KB») y, desde 1 MB, como Capacity.
    /// </summary>
    public static string FileSize(long bytes) => bytes >= 1_000_000
        ? Capacity(bytes)
        : (bytes <= 0 ? 0 : Math.Max(1, bytes / 1000)).ToString(MachineInfo.Spanish) + " KB";

    /// <summary>Cantidad para el progreso de una copia o una descarga: «3,2 GB» o «450 MB».</summary>
    public static string Amount(long bytes) =>
        bytes >= 1_000_000_000
            ? (bytes / 1e9).ToString("0.0", MachineInfo.Spanish) + " GB"
            : (bytes / 1e6).ToString("0", MachineInfo.Spanish) + " MB";
}
