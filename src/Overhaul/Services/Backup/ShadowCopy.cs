using System.IO;
using System.Management;
using System.Runtime.InteropServices;

namespace Overhaul.Services.Backup;

/// <summary>
/// Una instantánea (Volume Shadow Copy) de un volumen: una foto de cómo está en este momento, que se puede leer entera
/// aunque Windows siga usando sus archivos. Es lo que permite copiar el Windows en marcha. Al cerrarla se borra.
/// </summary>
internal sealed class ShadowCopy : IDisposable
{
    /// <summary>Aquí se apunta la instantánea en uso, para borrarla la próxima vez si Overhaul se cerró sin hacerlo.</summary>
    private static string PendingFile => Path.Combine(Path.GetTempPath(), "Overhaul", "instantanea.txt");

    private readonly string _id;

    private ShadowCopy(string id, string device)
    {
        _id = id;
        Device = device;
    }

    /// <summary>La ruta para leerla: \\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\ (con la barra del final).</summary>
    public string Device { get; }

    /// <summary>Hace la instantánea del volumen («C:\»). Necesita administrador.</summary>
    public static ShadowCopy Create(string volume)
    {
        DeleteLeftover();
        using var shadowClass = new ManagementClass(@"\\.\root\cimv2", "Win32_ShadowCopy", null);
        using var input = shadowClass.GetMethodParameters("Create");
        input["Volume"] = volume;
        input["Context"] = "ClientAccessible";
        using var output = shadowClass.InvokeMethod("Create", input, null);
        var code = Convert.ToUInt32(output["ReturnValue"]);
        if (code != 0) throw new InvalidOperationException(Explain(code, volume is [_, ':', ..] ? volume[..2] : "el volumen"));
        var id = (string)output["ShadowID"];
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PendingFile)!);
            File.WriteAllText(PendingFile, id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido apuntar la instantánea {id}: {ex.Message}");
        }

        using var searcher = new ManagementObjectSearcher(@"root\cimv2", $"SELECT DeviceObject FROM Win32_ShadowCopy WHERE ID = '{id}'");
        using var results = searcher.Get();
        var device = results.Cast<ManagementObject>().Select(o => o["DeviceObject"] as string).FirstOrDefault(d => d is { Length: > 0 });
        if (device is null)
        {
            Delete(id);
            throw new InvalidOperationException("Windows ha hecho la instantánea pero no dice dónde está.");
        }
        // Con este contexto no intervienen los «writers» de VSS: la copia queda como tras un corte de luz (el registro y
        // NTFS se recuperan solos; alguna base de datos abierta, como el índice de búsqueda, se rehace).
        Log.Info($"Instantánea de {volume} hecha ({device}), sin writers de VSS.");
        return new ShadowCopy(id, device.TrimEnd('\\') + @"\");
    }

    /// <summary>Si sigue existiendo: Windows la borra sola si C: se queda sin sitio para guardar los cambios.</summary>
    public bool Exists()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\cimv2", $"SELECT ID FROM Win32_ShadowCopy WHERE ID = '{_id}'");
            using var results = searcher.Get();
            return results.Count > 0;
        }
        catch (Exception ex) when (ex is ManagementException or COMException)
        {
            Log.Debug($"No se ha podido mirar si sigue la instantánea: {ex.Message}");
            return true;
        }
    }

    public void Dispose()
    {
        Delete(_id);
        try { File.Delete(PendingFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Borra una instantánea que quedó de una vez anterior (si Overhaul se cerró a mitad). Necesita administrador.</summary>
    public static void DeleteLeftover()
    {
        try
        {
            if (!File.Exists(PendingFile)) return;
            var id = File.ReadAllText(PendingFile).Trim();
            if (id.Length > 0) Delete(id);
            File.Delete(PendingFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido mirar si quedaba una instantánea anterior: {ex.Message}");
        }
    }

    private static void Delete(string id)
    {
        try
        {
            // El identificador lo ha dado Windows ({GUID}); aun así, no se mete en la consulta nada que no lo sea.
            if (!Guid.TryParse(id, out _)) return;
            using var searcher = new ManagementObjectSearcher(@"root\cimv2", $"SELECT * FROM Win32_ShadowCopy WHERE ID = '{id}'");
            using var results = searcher.Get();
            foreach (ManagementObject shadow in results)
            {
                using (shadow) shadow.Delete();
                Log.Debug($"Instantánea {id} borrada.");
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            Log.Warning($"No se ha podido borrar la instantánea {id}: {ex.Message}. Se puede borrar con «vssadmin delete shadows».");
        }
    }

    /// <summary>Los errores de Win32_ShadowCopy.Create, explicados. name: «C:», «D:» o «el volumen».</summary>
    private static string Explain(uint code, string name) => code switch
    {
        1 => "Windows no deja hacer la instantánea: abre Overhaul como administrador.",
        6 => $"No hay sitio en {name} para la instantánea: libera espacio (Mantenimiento › Liberar espacio) y vuelve a intentarlo.",
        8 => $"Hay demasiadas instantáneas de {name} (puntos de restauración): borra las antiguas con el Liberador de espacio en disco " +
             "(«Limpiar archivos del sistema» › «Más opciones») y vuelve a intentarlo.",
        9 or 7 => "Windows está haciendo otra instantánea o copia de seguridad: espera a que termine y vuelve a intentarlo.",
        4 or 5 => "Este volumen no admite instantáneas.",
        10 or 11 or 12 => "El servicio de instantáneas de Windows (VSS) ha fallado: reinicia el equipo y vuelve a intentarlo.",
        _ => $"Windows no ha podido hacer la instantánea (código {code}).",
    };
}

/// <summary>
/// Activa los privilegios para leer y guardar todos los archivos con sus permisos (como una copia de seguridad), mientras
/// dura: al cerrarlo se vuelven a desactivar.
/// </summary>
internal sealed class BackupPrivileges : IDisposable
{
    private static readonly string[] Names = ["SeBackupPrivilege", "SeRestorePrivilege", "SeSecurityPrivilege", "SeTakeOwnershipPrivilege"];

    private BackupPrivileges()
    {
    }

    public static BackupPrivileges Enable()
    {
        foreach (var name in Names)
        {
            if (!TrySet(name, true)) Log.Debug($"No se ha podido activar {name}.");
        }
        return new BackupPrivileges();
    }

    public void Dispose()
    {
        foreach (var name in Names) TrySet(name, false);
    }

    private static bool TrySet(string name, bool enable)
    {
        if (!OpenProcessToken(GetCurrentProcess(), AdjustPrivileges | Query, out var token)) return false;
        try
        {
            if (!LookupPrivilegeValueW(null, name, out var luid)) return false;
            var state = new TokenPrivileges { Count = 1, Luid = luid, Attributes = enable ? PrivilegeEnabled : 0 };
            return AdjustTokenPrivileges(token, false, ref state, 0, IntPtr.Zero, IntPtr.Zero) && Marshal.GetLastWin32Error() == 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    private const uint AdjustPrivileges = 0x20;
    private const uint Query = 0x8;
    private const uint PrivilegeEnabled = 0x2;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges
    {
        public uint Count;
        public long Luid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, ref TokenPrivileges state,
        uint bufferLength, IntPtr previous, IntPtr returnLength);
}
