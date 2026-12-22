using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Overhaul.Services;

/// <summary>
/// Los volúmenes de un disco físico: cuáles son, dónde empiezan, sus letras, y bloquearlos para escribir el disco en bruto
/// (grabar una tarjeta, clonar). Para bloquear hace falta administrador.
/// </summary>
internal static class DiskVolumes
{
    /// <summary>
    /// Bloquea y desmonta los volúmenes del disco, para que Windows (o el Explorador) no los toque mientras se escribe: sin
    /// eso, Windows no deja escribir en ellos. Los bloqueos duran hasta cerrar los handles. Si alguno no se deja bloquear
    /// (algo lo tiene abierto), se para antes de tocar nada.
    /// </summary>
    /// <param name="what">Lo que es el disco, para el mensaje: «la tarjeta», «el disco de destino».</param>
    public static List<SafeFileHandle> Lock(int diskNumber, string what)
    {
        var handles = new List<SafeFileHandle>();
        try
        {
            foreach (var volume in VolumesOf(diskNumber))
            {
                var handle = CreateFileW(volume, GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    if (error is 2 or 3) continue; // Ya no está (lo ha desmontado Windows).
                    throw error == 5
                        ? new Win32Exception(error, $"Windows no deja escribir en {what}: abre Overhaul como administrador.")
                        : new Win32Exception(error);
                }
                handles.Add(handle);
                var locked = false;
                for (var i = 0; i < 10 && !(locked = DeviceIoControl(handle, FsctlLockVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero)); i++)
                {
                    Thread.Sleep(300);
                }
                if (!locked)
                {
                    Log.Warning($"El volumen {volume} no se deja bloquear: algo lo tiene abierto.");
                    throw new IOException($"Hay algo abierto en {what} (una ventana del Explorador, un archivo o el antivirus): ciérralo y vuelve a intentarlo. No se ha borrado nada.");
                }
                if (!DeviceIoControl(handle, FsctlDismountVolume, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                {
                    Log.Debug($"No se ha podido desmontar {volume}: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
                }
            }
            return handles;
        }
        catch
        {
            foreach (var handle in handles) handle.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Los volúmenes que están en el disco («\\.\Volume{…}»): los de sus particiones y, recorriendo todos los volúmenes del
    /// equipo, los que no tienen partición (una tarjeta formateada sin tabla de particiones).
    /// </summary>
    public static List<string> VolumesOf(int diskNumber)
    {
        var volumes = Wmi.Query($"SELECT AccessPaths FROM MSFT_Partition WHERE DiskNumber = {diskNumber}", @"root\Microsoft\Windows\Storage")
            .SelectMany(p => p.Value("AccessPaths") as string[] ?? [])
            .Where(p => p.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            .Select(p => @"\\.\" + p[4..].TrimEnd('\\'))
            .ToList();
        volumes.AddRange(Placed(diskNumber).Select(v => @"\\.\" + v.Volume[4..].TrimEnd('\\')));
        return volumes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Los volúmenes del disco con dónde empiezan en él, mirando todos los del equipo (no depende de la caché de WMI, que
    /// tarda en enterarse de una tabla de particiones nueva). Volume va como «\\?\Volume{…}\».
    /// </summary>
    public static List<(string Volume, long Offset)> Placed(int diskNumber)
    {
        var result = new List<(string, long)>();
        var name = new char[64];
        var find = FindFirstVolumeW(name, name.Length);
        if (find == new IntPtr(-1)) return result;
        try
        {
            do
            {
                var volume = new string(name, 0, Array.IndexOf(name, '\0'));
                if (Extent(@"\\.\" + volume[4..].TrimEnd('\\'), diskNumber) is { } offset) result.Add((volume, offset));
            } while (FindNextVolumeW(find, name, name.Length));
        }
        finally
        {
            FindVolumeClose(find);
        }
        return result;
    }

    /// <summary>La letra del volumen («\\?\Volume{…}\»), si tiene.</summary>
    public static char? LetterOf(string volume)
    {
        foreach (var path in PathsOf(volume) ?? [])
        {
            if (path.Length == 3 && path[1] == ':' && char.IsLetter(path[0])) return char.ToUpperInvariant(path[0]);
        }
        return null;
    }

    /// <summary>
    /// Dónde está montado el volumen («\\?\Volume{…}\»): su letra («D:\») y las carpetas; vacío si en ningún sitio, null si
    /// Windows no lo dice.
    /// </summary>
    public static List<string>? PathsOf(string volume)
    {
        var buffer = new char[1024];
        if (!GetVolumePathNamesForVolumeNameW(volume, buffer, buffer.Length, out var needed))
        {
            if (Marshal.GetLastWin32Error() != ErrorMoreData || needed <= buffer.Length) return null;
            buffer = new char[needed];
            if (!GetVolumePathNamesForVolumeNameW(volume, buffer, buffer.Length, out _)) return null;
        }
        return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    /// <summary>Si el volumen está en ese disco (IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS), dónde empieza en él.</summary>
    private static long? Extent(string volume, int diskNumber)
    {
        using var handle = CreateFileW(volume, 0, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        const int size = 8 + 24 * 32;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!DeviceIoControl(handle, IoctlVolumeGetVolumeDiskExtents, IntPtr.Zero, 0, buffer, size, out _, IntPtr.Zero)) return null;
            var count = Math.Min(Marshal.ReadInt32(buffer), 32);
            for (var i = 0; i < count; i++)
            {
                if (Marshal.ReadInt32(buffer, 8 + 24 * i) == diskNumber) return Marshal.ReadInt64(buffer, 8 + 24 * i + 8);
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private const int ErrorMoreData = 234;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 1;
    private const uint FileShareWrite = 2;
    private const uint OpenExisting = 3;
    private const uint FsctlLockVolume = 0x00090018;
    private const uint FsctlDismountVolume = 0x00090020;
    private const uint IoctlVolumeGetVolumeDiskExtents = 0x00560000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindFirstVolumeW([Out] char[] volumeName, int length);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextVolumeW(IntPtr find, [Out] char[] volumeName, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindVolumeClose(IntPtr find);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeNameW(string volumeName, [Out] char[] paths, int length, out int returned);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize,
        out int returned, IntPtr overlapped);
}
