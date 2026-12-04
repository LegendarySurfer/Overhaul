using System.Runtime.InteropServices;

namespace Overhaul.Services.Usb;

/// <summary>
/// Oculta la partición de arranque VTOYEFI de los USB con Ventoy. En MBR no hay forma de marcarla «sin letra», así que
/// cada Windows decide si se la da (y lo recuerda): en algunos equipos el USB sale como dos unidades. VTOYEFI no necesita
/// letra para nada (Ventoy arranca y se actualiza sin ella), así que se le quita en este equipo, igual que hace el propio
/// Ventoy en el equipo donde se instala. Solo cambia este Windows: en el USB no se escribe nada. En GPT no hace falta:
/// Ventoy ya la marca para que ningún Windows le dé letra.
/// </summary>
public static class VentoyEfi
{
    private static int _running;

    /// <summary>Busca los USB con Ventoy y quita la letra a su VTOYEFI. No hace nada si hay una tarea en curso.</summary>
    public static async Task HideAsync()
    {
        if (TaskManager.Current.IsBusy || Interlocked.Exchange(ref _running, 1) == 1) return;
        try
        {
            await Task.Run(() => Hide(UsbDisks.Detect()));
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido revisar la partición VTOYEFI de los USB: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>Quita la letra a la VTOYEFI de los USB con Ventoy que la tengan. Devuelve a cuántas se la ha quitado.</summary>
    public static int Hide(IEnumerable<UsbDisk> disks)
    {
        var hidden = 0;
        foreach (var disk in disks.Where(d => d.Ventoy.Installed))
        {
            foreach (var efi in disk.Partitions.Where(IsVentoyEfi))
            {
                if (efi.Letter is not { } letter) continue;
                if (DeleteVolumeMountPointW($"{letter}:\\"))
                {
                    hidden++;
                    Log.Info($"{disk.Name}: ocultada en este equipo la partición de arranque de Ventoy (VTOYEFI, que salía como {letter}:), " +
                             "para que el USB se vea como una sola unidad.");
                }
                else
                {
                    Log.Debug($"{disk.Name}: no se ha podido quitar la letra {letter}: a VTOYEFI ({Marshal.GetLastPInvokeErrorMessage()}).");
                }
            }
        }
        return hidden;
    }

    /// <summary>La VTOYEFI de Ventoy: la segunda partición o una posterior, de 32 MiB y con esa etiqueta.</summary>
    private static bool IsVentoyEfi(UsbPartition partition) =>
        partition.Number >= 2 && partition.Size == 32L << 20 && partition.Label.Equals("VTOYEFI", StringComparison.OrdinalIgnoreCase);

    /// <summary>Quita la letra de una unidad («F:\»). Necesita permisos de administrador.</summary>
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteVolumeMountPointW(string mountPoint);
}
