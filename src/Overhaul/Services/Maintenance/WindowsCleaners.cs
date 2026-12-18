using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Overhaul.Services.Maintenance;

/// <summary>
/// Lo que ha dado uno de los limpiadores de Windows: cuánto ocupa (o cuánto ha liberado), si ha fallado, por qué, y si se ha
/// cancelado mientras borraba (Bytes es entonces lo que ha llegado a liberar).
/// </summary>
public sealed record CleanerResult(string Key, long Bytes, string? Problem, bool Cancelled = false)
{
    public bool Failed => Problem is not null;
}

/// <summary>
/// Los limpiadores del Liberador de espacio de Windows (cleanmgr). Cada uno está registrado en
/// HKLM\…\Explorer\VolumeCaches\&lt;nombre&gt; con el CLSID de un objeto COM que implementa IEmptyVolumeCache(2), y Overhaul
/// los usa igual que cleanmgr: Initialize → GetSpaceUsed (cuánto ocupa) → Purge (borrarlo) → Deactivate. Así se borra
/// exactamente lo que borraría Windows (Windows.old, la limpieza de Windows Update…), sin rutas ni reglas propias.
/// Se llaman desde un hilo STA propio, como hace cleanmgr.
/// </summary>
public static class WindowsCleaners
{
    private const string Root = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches";
    private const int SFalse = 1;
    internal const int EAbort = unchecked((int)0x80004004);

    /// <summary>La unidad de Windows, con su barra (C:\).</summary>
    public static string SystemVolume { get; } = Path.GetPathRoot(Environment.SystemDirectory) is { Length: > 0 } root ? root : @"C:\";

    /// <summary>Los limpiadores que hay registrados en este Windows.</summary>
    public static HashSet<string> Installed()
    {
        using var key = Registry.LocalMachine.OpenSubKey(Root);
        return new HashSet<string>(key?.GetSubKeyNames() ?? [], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Mira cuánto ocupa lo de cada limpiador, uno detrás de otro; measured se llama con cada resultado. Se puede cancelar
    /// (lanza OperationCanceledException).
    /// </summary>
    public static Task Measure(IReadOnlyList<string> keys, Action<CleanerResult> measured, CancellationToken token) =>
        OnStaThread("Overhaul: calcular espacio", () =>
        {
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                measured(Run(key, purge: false, null, token));
            }
            return true;
        });

    /// <summary>
    /// Borra lo de cada limpiador y va dejando en results lo que ha hecho cada uno (también el que estaba borrando si se
    /// cancela a medias). progress recibe el índice del limpiador y cuánto lleva borrado de él (0 a 1), o null mientras
    /// vuelve a medir antes de borrar (con la limpieza de Windows Update, puede tardar minutos). Se puede cancelar: los
    /// limpiadores lo notan en la siguiente llamada que hacen para informar de su progreso, y al final lanza
    /// OperationCanceledException.
    /// </summary>
    public static Task Clean(IReadOnlyList<string> keys, List<CleanerResult> results, Action<int, double?> progress, CancellationToken token) =>
        OnStaThread("Overhaul: liberar espacio", () =>
        {
            for (var i = 0; i < keys.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var index = i;
                progress(index, null);
                results.Add(Run(keys[i], purge: true, fraction => progress(index, fraction), token));
            }
            token.ThrowIfCancellationRequested();
            return true;
        });

    /// <summary>
    /// Un limpiador de principio a fin: lo crea, lo prepara, mide y, si toca, borra. Si se cancela midiendo, lanza
    /// OperationCanceledException; si se cancela borrando, devuelve lo que ha llegado a liberar marcado como cancelado.
    /// </summary>
    private static CleanerResult Run(string name, bool purge, Action<double>? purged, CancellationToken token)
    {
        RegistryKey? key = null;
        object? com = null;
        try
        {
            key = OpenKey(name, writable: purge);
            if (key?.GetValue("") is not string text || !Guid.TryParse(text, out var clsid)) return new(name, 0, "no está registrado");
            var type = Type.GetTypeFromCLSID(clsid, throwOnError: true)!;
            com = Activator.CreateInstance(type);
            if (com is not IEmptyVolumeCache cache) return new(name, 0, "no es un limpiador de Windows");

            // IEmptyVolumeCache2 recibe el nombre de la clave: un mismo objeto (setupcln.dll, dataclen.dll) sirve a varias.
            var handle = key.Handle.DangerousGetHandle();
            uint flags = 0;
            IntPtr display, description, button = IntPtr.Zero;
            var hr = com is IEmptyVolumeCache2 cache2
                ? cache2.InitializeEx(handle, SystemVolume, name, out display, out description, out button, ref flags)
                : cache.Initialize(handle, SystemVolume, out display, out description, ref flags);
            Free(display, description, button);
            if (hr == SFalse) return new(name, 0, null); // No hay nada que limpiar.
            if (hr < 0) return new(name, 0, Problem("Initialize", hr));

            var callback = new CleanerCallback(token, purged);
            try
            {
                hr = cache.GetSpaceUsed(out var used, callback);
                if (token.IsCancellationRequested) return purge ? new(name, 0, null, Cancelled: true) : throw new OperationCanceledException(token);
                if (hr < 0) return new(name, 0, Problem("GetSpaceUsed", hr));
                var bytes = (long)Math.Min(used, long.MaxValue);
                if (!purge || bytes == 0) return new(name, bytes, null);

                purged?.Invoke(0);
                hr = cache.Purge(used, callback);
                var freed = (long)Math.Min(callback.Freed, long.MaxValue);
                if (token.IsCancellationRequested) return new(name, freed, null, Cancelled: true);
                if (hr < 0) return new(name, freed, Problem("Purge", hr));
                return new(name, freed > 0 ? freed : bytes, null);
            }
            finally
            {
                try
                {
                    cache.Deactivate(out _);
                }
                catch (Exception ex)
                {
                    Log.Debug($"Limpiador «{name}»: Deactivate ha fallado: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(name, 0, ex.Message.TrimEnd('.'));
        }
        finally
        {
            if (com is not null && Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com);
            key?.Dispose();
        }
    }

    /// <summary>La clave del limpiador; para borrar se abre con escritura si se puede, como hace cleanmgr.</summary>
    private static RegistryKey? OpenKey(string name, bool writable)
    {
        if (writable)
        {
            try
            {
                return Registry.LocalMachine.OpenSubKey($@"{Root}\{name}", writable: true);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
            {
                // Sin permisos de administrador: de solo lectura (los limpiadores de cada usuario funcionan igual).
            }
        }
        return Registry.LocalMachine.OpenSubKey($@"{Root}\{name}");
    }

    private static string Problem(string step, int hr) =>
        hr == EAbort ? "se ha cancelado" : $"{step} ha devuelto 0x{hr:X8} ({Marshal.GetExceptionForHR(hr)?.Message.TrimEnd('.') ?? "error"})";

    /// <summary>Los textos que devuelve Initialize los reserva el limpiador con CoTaskMemAlloc; los libera quien llama.</summary>
    private static void Free(params IntPtr[] texts)
    {
        foreach (var text in texts)
        {
            if (text != IntPtr.Zero) Marshal.FreeCoTaskMem(text);
        }
    }

    private static Task<T> OnStaThread<T>(string name, Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                done.SetResult(work());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        }) { IsBackground = true, Name = name };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}

/// <summary>Por donde los limpiadores informan de su progreso; devolviendo E_ABORT se les pide que paren.</summary>
internal sealed class CleanerCallback(CancellationToken token, Action<double>? purged) : IEmptyVolumeCacheCallBack
{
    public ulong Freed { get; private set; }

    public int ScanProgress(ulong spaceUsed, uint flags, string? status) => token.IsCancellationRequested ? WindowsCleaners.EAbort : 0;

    public int PurgeProgress(ulong spaceFreed, ulong spaceToFree, uint flags, string? status)
    {
        Freed = Math.Max(Freed, spaceFreed);
        if (spaceToFree > 0) purged?.Invoke(Math.Clamp((double)spaceFreed / spaceToFree, 0, 1));
        return token.IsCancellationRequested ? WindowsCleaners.EAbort : 0;
    }
}

// ---- Interfaces de emptyvc.h ----

[ComImport, Guid("8FCE5227-04DA-11d1-A004-00805F8ABE06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEmptyVolumeCache
{
    [PreserveSig]
    int Initialize(IntPtr regKey, [MarshalAs(UnmanagedType.LPWStr)] string volume, out IntPtr displayName, out IntPtr description,
        ref uint flags);

    [PreserveSig]
    int GetSpaceUsed(out ulong spaceUsed, IEmptyVolumeCacheCallBack callback);

    [PreserveSig]
    int Purge(ulong spaceToFree, IEmptyVolumeCacheCallBack callback);

    [PreserveSig]
    int ShowProperties(IntPtr window);

    [PreserveSig]
    int Deactivate(out uint flags);
}

/// <summary>IEmptyVolumeCache2: los mismos métodos de IEmptyVolumeCache, en el mismo orden, y después InitializeEx.</summary>
[ComImport, Guid("02B7E3BA-4DB3-11d2-B2D9-00C04F8EEC8C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEmptyVolumeCache2
{
    [PreserveSig]
    int Initialize(IntPtr regKey, [MarshalAs(UnmanagedType.LPWStr)] string volume, out IntPtr displayName, out IntPtr description,
        ref uint flags);

    [PreserveSig]
    int GetSpaceUsed(out ulong spaceUsed, IEmptyVolumeCacheCallBack callback);

    [PreserveSig]
    int Purge(ulong spaceToFree, IEmptyVolumeCacheCallBack callback);

    [PreserveSig]
    int ShowProperties(IntPtr window);

    [PreserveSig]
    int Deactivate(out uint flags);

    [PreserveSig]
    int InitializeEx(IntPtr regKey, [MarshalAs(UnmanagedType.LPWStr)] string volume, [MarshalAs(UnmanagedType.LPWStr)] string keyName,
        out IntPtr displayName, out IntPtr description, out IntPtr buttonText, ref uint flags);
}

[ComImport, Guid("6E793361-73C6-11D0-8469-00AA00442901"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IEmptyVolumeCacheCallBack
{
    [PreserveSig]
    int ScanProgress(ulong spaceUsed, uint flags, [MarshalAs(UnmanagedType.LPWStr)] string? status);

    [PreserveSig]
    int PurgeProgress(ulong spaceFreed, ulong spaceToFree, uint flags, [MarshalAs(UnmanagedType.LPWStr)] string? status);
}
