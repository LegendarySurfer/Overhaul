using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using Windows.Management.Deployment;

namespace Overhaul.Services.Maintenance;

/// <summary>De dónde sale una entrada de arranque.</summary>
public enum StartupSource { Registry, Folder, Package }

/// <summary>
/// Un programa que se abre al iniciar sesión, tal como lo muestra el Administrador de tareas (pestaña «Aplicaciones de
/// arranque»). Location dice dónde está (clave del registro, carpeta o paquete) y Approved, dónde guarda Windows si está
/// activado. Exists: se ha encontrado el programa; Missing: la orden da una ruta completa y ese programa ya no está (si
/// no se sabe qué programa abre, no es ninguna de las dos). Signer: quién lo firma, "" si no tiene firma válida y null
/// si no se ha mirado (los archivos de Windows se firman aparte).
/// </summary>
public sealed record StartupEntry(
    StartupSource Source,
    bool AllUsers,
    string Name,
    string EntryName,
    string Command,
    string? File,
    bool Exists,
    bool Missing,
    string Publisher,
    string? Signer,
    bool Enabled,
    bool ChangeBlocked,
    string Location,
    string Approved);

/// <summary>
/// Los programas que se abren al encender el ordenador, de los mismos sitios que mira el Administrador de tareas: las
/// claves Run del registro (de tu usuario y de todos), las carpetas Inicio y las apps de la Store con tarea de inicio.
/// Se activan y desactivan igual que lo hace él, sin borrar nada: en StartupApproved (el primer byte impar es
/// «desactivado», seguido de la fecha) o en el State de la tarea de la app (1 = desactivada por el usuario, 2 = activada).
/// </summary>
public static class StartupPrograms
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Run32Key = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";
    private const string AppTasksKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";

    private static readonly string WindowsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public static List<StartupEntry> Read()
    {
        var entries = new List<StartupEntry>();
        using var user = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

        ReadRun(entries, user, RunKey, "Run", allUsers: false);
        ReadRun(entries, machine, RunKey, "Run", allUsers: true);
        ReadRun(entries, machine, Run32Key, "Run32", allUsers: true);
        ReadFolder(entries, user, Environment.GetFolderPath(Environment.SpecialFolder.Startup), allUsers: false);
        ReadFolder(entries, machine, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), allUsers: true);
        ReadPackages(entries, user);
        return entries;
    }

    // ---- Leer ----

    private static void ReadRun(List<StartupEntry> entries, RegistryKey root, string path, string approved, bool allUsers)
    {
        using var key = root.OpenSubKey(path);
        if (key is null) return;
        foreach (var name in key.GetValueNames())
        {
            if (name.Length == 0 || key.GetValue(name) is not string command || command.Trim().Length == 0) continue;
            var file = ExecutableOf(command);
            entries.Add(Describe(StartupSource.Registry, allUsers, name, command, file, IsEnabled(root, approved, name),
                $@"{(allUsers ? "HKLM" : "HKCU")}\{path}", approved));
        }
    }

    private static void ReadFolder(List<StartupEntry> entries, RegistryKey root, string folder, bool allUsers)
    {
        if (folder.Length == 0 || !Directory.Exists(folder)) return;
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            var name = Path.GetFileName(path);
            if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            var (target, arguments) = Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase) ? Shortcut(path) : (path, "");
            var command = target.Length > 0 ? $"\"{target}\"{(arguments.Length > 0 ? " " + arguments : "")}" : path;
            // Sin destino legible (accesos directos de instaladores MSI, a carpetas especiales…) no se da por roto.
            var file = target.Length > 0 ? Resolve(target) ?? target : path;
            var entry = Describe(StartupSource.Folder, allUsers, name, command, file, IsEnabled(root, "StartupFolder", name), folder, "StartupFolder");
            // Sin nombre del programa, el del acceso directo sin «.lnk».
            entries.Add(entry.Name == name ? entry with { Name = Path.GetFileNameWithoutExtension(name) } : entry);
        }
    }

    /// <summary>
    /// Las apps de la Store con tarea de inicio: Windows apunta cada una en SystemAppData\familia\tarea con su State
    /// (0 = desactivada, 1 = desactivada por el usuario, 2 = activada, 3 y 4 = por directiva, sin poder cambiarlo).
    /// </summary>
    private static void ReadPackages(List<StartupEntry> entries, RegistryKey user)
    {
        using var tasks = user.OpenSubKey(AppTasksKey);
        if (tasks is null) return;
        PackageManager? manager = null;
        foreach (var family in tasks.GetSubKeyNames())
        {
            using var familyKey = tasks.OpenSubKey(family);
            if (familyKey is null) continue;
            foreach (var taskId in familyKey.GetSubKeyNames())
            {
                using var taskKey = familyKey.OpenSubKey(taskId);
                if (taskKey?.GetValue("State") is not int state) continue;
                manager ??= new PackageManager();
                Windows.ApplicationModel.Package? package;
                try { package = manager.FindPackagesForUser("", family).FirstOrDefault(); }
                catch (Exception ex) { Log.Debug($"No se ha podido leer el paquete {family}: {ex.Message}"); continue; }
                if (package is null) continue; // Restos de una app ya desinstalada.

                var name = Readable(package.DisplayName) ?? family.Split('_')[0];
                var publisher = Readable(package.PublisherDisplayName) ?? "";
                var logo = LogoOf(package);
                entries.Add(new StartupEntry(StartupSource.Package, false, name, taskId, family, logo, true, false, publisher, null,
                    state is 2 or 4, state is 3 or 4, $@"HKCU\{AppTasksKey}\{family}", ""));
            }
        }
    }

    private static StartupEntry Describe(StartupSource source, bool allUsers, string entryName, string command, string? file, bool enabled,
        string location, string approved)
    {
        var exists = file is not null && System.IO.File.Exists(file);
        // Solo se da por roto si la orden da una ruta completa que no existe: si no se sabe qué programa abre, no.
        var missing = !exists && file is not null && Path.IsPathRooted(file);
        string name = entryName, publisher = "";
        string? signer = null;
        if (exists)
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(file!);
                if (Readable(info.FileDescription) is { } description) name = description;
                publisher = info.CompanyName?.Trim() ?? "";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Los alias de las apps de la Store (WindowsApps\…\x.exe) no tienen información de versión.
            }
            // Los archivos de Windows se firman en catálogos aparte: no se mira su firma.
            if (!file!.StartsWith(WindowsFolder + "\\", StringComparison.OrdinalIgnoreCase) || file.Contains(@"\DriverStore\", StringComparison.OrdinalIgnoreCase))
            {
                signer = Authenticode.SignerOf(file) ?? "";
            }
        }
        return new StartupEntry(source, allUsers, name, entryName, command, file, exists, missing, publisher, signer, enabled, false, location, approved);
    }

    // ---- Activar, desactivar y quitar ----

    /// <summary>Activa o desactiva una entrada, como el Administrador de tareas. Lanza UnauthorizedAccessException sin permisos.</summary>
    public static void SetEnabled(StartupEntry entry, bool enabled)
    {
        if (entry.ChangeBlocked) throw new InvalidOperationException("la controla una directiva del equipo");
        if (entry.Source == StartupSource.Package)
        {
            using var task = Registry.CurrentUser.OpenSubKey($@"{AppTasksKey}\{entry.Command}\{entry.EntryName}", writable: true)
                             ?? throw new InvalidOperationException("Windows ya no tiene apuntada su tarea de inicio");
            task.SetValue("State", enabled ? 2 : 1, RegistryValueKind.DWord);
            return;
        }

        using var root = RegistryKey.OpenBaseKey(entry.AllUsers ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, RegistryView.Registry64);
        using var key = root.CreateSubKey($@"{ApprovedKey}\{entry.Approved}", writable: true);
        // 12 bytes: 02 = activado; 03 = desactivado, con la fecha (FILETIME) en los bytes 4 a 11.
        var value = new byte[12];
        value[0] = enabled ? (byte)2 : (byte)3;
        if (!enabled) BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(value, 4);
        key.SetValue(entry.EntryName, value, RegistryValueKind.Binary);
    }

    /// <summary>
    /// Quita una entrada cuyo programa ya no existe: el valor del registro (lo que tenía queda en el registro de Overhaul,
    /// para poder volver a crearlo) o el acceso directo (a la papelera), y su estado.
    /// </summary>
    public static void Remove(StartupEntry entry)
    {
        if (!entry.Missing || entry.Source == StartupSource.Package) throw new InvalidOperationException("solo se quitan las entradas cuyo programa ya no existe");
        using var root = RegistryKey.OpenBaseKey(entry.AllUsers ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, RegistryView.Registry64);
        if (entry.Source == StartupSource.Registry)
        {
            var path = entry.Approved == "Run32" ? Run32Key : RunKey;
            using var run = root.OpenSubKey(path, writable: true);
            run?.DeleteValue(entry.EntryName, throwOnMissingValue: false);
        }
        else
        {
            RecycleBin.Send(Path.Combine(entry.Location, entry.EntryName));
        }
        using var approved = root.OpenSubKey($@"{ApprovedKey}\{entry.Approved}", writable: true);
        approved?.DeleteValue(entry.EntryName, throwOnMissingValue: false);
    }

    // ---- Utilidades ----

    /// <summary>Sin valor en StartupApproved está activado; con valor, el primer byte impar es «desactivado».</summary>
    private static bool IsEnabled(RegistryKey root, string approved, string name)
    {
        using var key = root.OpenSubKey($@"{ApprovedKey}\{approved}");
        return key?.GetValue(name) is not byte[] { Length: > 0 } value || (value[0] & 1) == 0;
    }

    private static readonly string[] ProgramExtensions = [".exe", ".com", ".bat", ".cmd"];

    /// <summary>
    /// El programa de una línea de órdenes: entre comillas, o el trozo más largo que exista si lleva espacios sin
    /// comillas («C:\Program Files\x.exe -b»). Con rundll32, la DLL que abre. Si no se encuentra, la ruta completa que
    /// pide (para decir que ya no existe) o null si no se sabe cuál es (un nombre suelto que no está en ningún sitio).
    /// </summary>
    private static string? ExecutableOf(string command)
    {
        var text = Environment.ExpandEnvironmentVariables(command.Trim());
        string? file = null;
        string rest;
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            var quoted = end > 1 ? text[1..end] : text[1..];
            file = Resolve(quoted);
            rest = end > 1 ? text[(end + 1)..].Trim() : "";
            if (file is null) return Path.IsPathRooted(quoted) ? quoted : null;
        }
        else
        {
            var parts = text.Split(' ');
            rest = "";
            for (var i = parts.Length; i >= 1 && file is null; i--)
            {
                file = Resolve(string.Join(' ', parts[..i]));
                if (file is not null) rest = string.Join(' ', parts[i..]);
            }
            if (file is null) return MissingPath(parts);
        }

        if (Path.GetFileName(file).Equals("rundll32.exe", StringComparison.OrdinalIgnoreCase) && rest.Length > 0)
        {
            var dll = rest.Trim('"').Split(',')[0].Trim('"', ' ');
            return Resolve(dll) ?? (Path.IsPathRooted(dll) ? dll : null);
        }
        return file;
    }

    /// <summary>
    /// De una orden sin comillas cuyo programa no existe, la ruta completa del programa: hasta el primer trozo que acaba
    /// en .exe («C:\Program Files\x\x.exe -b» → «C:\Program Files\x\x.exe»). Null si no es una ruta completa.
    /// </summary>
    private static string? MissingPath(string[] parts)
    {
        if (!Path.IsPathRooted(parts[0])) return null;
        for (var i = 1; i <= parts.Length; i++)
        {
            var candidate = string.Join(' ', parts[..i]);
            if (ProgramExtensions.Any(e => candidate.EndsWith(e, StringComparison.OrdinalIgnoreCase))) return candidate;
        }
        return parts.Length == 1 ? parts[0] : null;
    }

    /// <summary>
    /// La ruta completa de un programa: tal cual, con .exe, buscado en System32, Windows y el PATH o, con un nombre suelto,
    /// en App Paths del registro (donde muchos programas apuntan dónde están instalados).
    /// </summary>
    private static string? Resolve(string candidate)
    {
        candidate = candidate.Trim();
        if (candidate.Length == 0 || candidate.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        IEnumerable<string> folders = Path.IsPathRooted(candidate)
            ? [""]
            : new[] { Environment.SystemDirectory, WindowsFolder }
                .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries));
        foreach (var folder in folders)
        {
            foreach (var name in new[] { candidate, candidate + ".exe" })
            {
                try
                {
                    var path = folder.Length == 0 ? name : Path.Combine(folder, name);
                    if (System.IO.File.Exists(path)) return Path.GetFullPath(path);
                }
                catch (ArgumentException) { }
            }
        }
        return Path.IsPathRooted(candidate) || candidate.Contains('\\') ? null : AppPath(candidate);
    }

    /// <summary>Dónde está un programa según App Paths (de tu usuario o de todos), si existe.</summary>
    private static string? AppPath(string name)
    {
        var exe = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var key = hive.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\App Paths\{exe}");
                if (key?.GetValue(null) is string path)
                {
                    path = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
                    if (path.Length > 0 && System.IO.File.Exists(path)) return Path.GetFullPath(path);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or System.Security.SecurityException or IOException) { }
        }
        return null;
    }

    /// <summary>A qué apunta un acceso directo (.lnk) y con qué argumentos, con WScript.Shell.</summary>
    private static (string Target, string Arguments) Shortcut(string path)
    {
        object? shell = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!);
            dynamic link = ((dynamic)shell!).CreateShortcut(path);
            return ((string?)link.TargetPath ?? "", (string?)link.Arguments ?? "");
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido leer el acceso directo {path}: {ex.Message}");
            return ("", "");
        }
        finally
        {
            if (shell is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }
    }

    private static string? LogoOf(Windows.ApplicationModel.Package package)
    {
        try
        {
            return package.Logo is { IsFile: true } logo && System.IO.File.Exists(logo.LocalPath) ? logo.LocalPath : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>El texto si es legible (no vacío ni una referencia «ms-resource:» sin resolver).</summary>
    private static string? Readable(string? text) =>
        text is { Length: > 0 } t && t.Trim().Length > 0 && !t.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) ? t.Trim() : null;
}
