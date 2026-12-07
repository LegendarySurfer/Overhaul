using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using Windows.ApplicationModel;
using Windows.Foundation;
using Windows.Management.Deployment;

namespace Overhaul.Services.Maintenance;

/// <summary>
/// Un paquete de una app de la lista que hay en el equipo: instalado (para algún usuario) o aprovisionado (preparado para
/// instalarse en cada usuario nuevo y en las actualizaciones grandes de Windows). Puede ser las dos cosas.
/// </summary>
public sealed record FoundPackage(string Name, string FullName, string FamilyName, bool Installed, bool Provisioned);

/// <summary>
/// Quitar las apps que trae Windows, con la API de paquetes de Windows (PackageManager, la misma que usa
/// Remove-AppxPackage), y que no vuelvan: se dejan de aprovisionar, se apuntan como quitadas para que las actualizaciones
/// grandes de Windows no las reinstalen, y se le dice a Windows que no instale por su cuenta apps «sugeridas».
/// </summary>
internal static class WindowsApps
{
    /// <summary>
    /// Las apps quitadas a propósito. Windows no reinstala las que están aquí al pasar a una versión nueva (lo documenta
    /// Microsoft en «Keep removed apps from returning during an update»).
    /// </summary>
    private const string DeprovisionedKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Deprovisioned";

    private const string ContentDeliveryKey = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";

    /// <summary>
    /// Los interruptores de las apps «sugeridas»: las que Windows instala solo (Candy Crush, TikTok…), las que preinstala el
    /// fabricante y los anuncios de apps en Inicio. Con todos a 0 deja de hacerlo.
    /// </summary>
    private static readonly string[] SuggestionSwitches =
    [
        "SilentInstalledAppsEnabled", "PreInstalledAppsEnabled", "PreInstalledAppsEverEnabled", "OemPreInstalledAppsEnabled",
        "SystemPaneSuggestionsEnabled", "SubscribedContent-338388Enabled",
    ];

    /// <summary>Nombre con el que se carga el registro del perfil «Default», del que se copian los usuarios nuevos.</summary>
    private const string DefaultUserMount = "OverhaulUsuarioNuevo";

    /// <summary>
    /// Los paquetes de las apps de la lista que hay en el equipo, por Id de app. Con permisos de administrador se miran
    /// los de todos los usuarios y los aprovisionados; sin ellos, solo los del usuario actual.
    /// </summary>
    public static Dictionary<string, List<FoundPackage>> Find(bool administrator)
    {
        var manager = new PackageManager();
        var found = new Dictionary<string, List<FoundPackage>>();

        void Add(Package package, bool provisioned)
        {
            string name, fullName, familyName;
            try
            {
                if (package.IsFramework || package.IsResourcePackage) return;
                (name, fullName, familyName) = (package.Id.Name, package.Id.FullName, package.Id.FamilyName);
            }
            catch (Exception)
            {
                return; // Un paquete dañado o a medio quitar: no se puede leer.
            }
            if (WindowsAppCatalog.Find(name) is not { } app) return;
            if (!found.TryGetValue(app.Id, out var list)) found[app.Id] = list = [];
            var index = list.FindIndex(p => p.FullName.Equals(fullName, StringComparison.OrdinalIgnoreCase));
            if (index < 0) list.Add(new FoundPackage(name, fullName, familyName, !provisioned, provisioned));
            else list[index] = provisioned ? list[index] with { Provisioned = true } : list[index] with { Installed = true };
        }

        var installed = administrator
            ? manager.FindPackagesWithPackageTypes(PackageTypes.Main)
            : manager.FindPackagesForUserWithPackageTypes("", PackageTypes.Main);
        foreach (var package in installed) Add(package, provisioned: false);

        if (administrator && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            try
            {
                foreach (var package in manager.FindProvisionedPackages()) Add(package, provisioned: true);
            }
            catch (Exception ex)
            {
                Log.Debug($"No se ha podido leer la lista de apps aprovisionadas: {ex.Message}");
            }
        }
        return found;
    }

    /// <summary>
    /// Quita una app para todos los usuarios (sin permisos de administrador, solo para el actual) y hace que no vuelva.
    /// Devuelve los problemas, o una lista vacía si todo ha ido bien.
    /// </summary>
    public static async Task<List<string>> RemoveAsync(WindowsApp app, IReadOnlyList<FoundPackage> packages, bool administrator)
    {
        var manager = new PackageManager();
        var problems = new List<string>();

        if (administrator)
        {
            // Primero se deja de aprovisionar, para que Windows no la vuelva a preparar mientras se desinstala.
            foreach (var family in packages.Select(p => p.FamilyName).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var provisioned = packages.Any(p => p.Provisioned && p.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase));
                if (provisioned && await RunAsync(manager.DeprovisionPackageForAllUsersAsync(family)) is { } error)
                {
                    problems.Add($"no se ha podido dejar de preparar para los usuarios nuevos ({error})");
                }
                MarkRemoved(family, problems);
            }
        }

        foreach (var package in packages.Where(p => p.Installed))
        {
            var options = administrator ? RemovalOptions.RemoveForAllUsers : RemovalOptions.None;
            if (await RunAsync(manager.RemovePackageAsync(package.FullName, options)) is not { } error) continue;

            // Si no se puede para todos (le pasa a alguna app en algunas versiones de Windows), al menos para este usuario.
            if (administrator && await RunAsync(manager.RemovePackageAsync(package.FullName, RemovalOptions.None)) is null)
            {
                Log.Warning($"{app.Name}: quitada para tu usuario, pero no para los demás ({error}).");
                continue;
            }
            problems.Add(error);
        }

        CleanUp(app, administrator, problems);
        return problems;
    }

    /// <summary>Espera a una operación de la API de paquetes. Devuelve el error, o null si ha ido bien.</summary>
    private static async Task<string?> RunAsync(IAsyncOperationWithProgress<DeploymentResult, DeploymentProgress> operation)
    {
        try
        {
            await operation.AsTask();
            return null;
        }
        catch (Exception ex)
        {
            try
            {
                // El texto de la API explica mejor el motivo («la app está abierta», «es parte de Windows»…).
                if (operation.GetResults()?.ErrorText is { Length: > 0 } text) return Clean(text);
            }
            catch (Exception)
            {
                // Sin más detalle que la excepción.
            }
            return Clean(ex.Message);
        }
    }

    private static string Clean(string text) => string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.');

    private static RegistryKey LocalMachine() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

    /// <summary>Apunta la app como quitada a propósito, para que las actualizaciones grandes de Windows no la reinstalen.</summary>
    private static void MarkRemoved(string familyName, List<string> problems)
    {
        try
        {
            using var root = LocalMachine();
            root.CreateSubKey($@"{DeprovisionedKey}\{familyName}")?.Dispose();
        }
        catch (Exception ex)
        {
            problems.Add($"no se ha podido apuntar como quitada ({ex.Message.TrimEnd('.')})");
        }
    }

    private static void CleanUp(WindowsApp app, bool administrator, List<string> problems)
    {
        try
        {
            switch (app.Cleanup)
            {
                case WindowsAppCleanup.OutlookUpdate when administrator:
                    DeleteUpdateTask("OutlookUpdate");
                    break;
                case WindowsAppCleanup.DevHomeUpdate when administrator:
                    DeleteUpdateTask("DevHomeUpdate");
                    break;
                case WindowsAppCleanup.GameBar:
                    using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR"))
                    {
                        key.SetValue("AppCaptureEnabled", 0, RegistryValueKind.DWord);
                    }
                    using (var key = Registry.CurrentUser.CreateSubKey(@"System\GameConfigStore"))
                    {
                        key.SetValue("GameDVR_Enabled", 0, RegistryValueKind.DWord);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            problems.Add($"no se ha podido evitar que vuelva ({ex.Message.TrimEnd('.')})");
        }
    }

    /// <summary>Borra la tarea con la que Windows Update instala una app por su cuenta (la del nuevo Outlook o Dev Home).</summary>
    private static void DeleteUpdateTask(string name)
    {
        using var root = LocalMachine();
        foreach (var parent in new[]
                 {
                     @"SOFTWARE\Microsoft\WindowsUpdate\Orchestrator\UScheduler_Oobe",
                     @"SOFTWARE\Microsoft\WindowsUpdate\Orchestrator\UScheduler",
                 })
        {
            using var key = root.OpenSubKey(parent, writable: true);
            key?.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
        }
    }

    // ---- Apps sugeridas ----

    /// <summary>Si Windows tiene prohibido instalar apps sugeridas para el usuario actual.</summary>
    public static bool SuggestionsBlocked()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ContentDeliveryKey);
            return key is not null &&
                   new[] { "SilentInstalledAppsEnabled", "PreInstalledAppsEnabled", "OemPreInstalledAppsEnabled" }.All(name => key.GetValue(name) is 0);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Le dice a Windows que no instale apps sugeridas ni anuncie apps en Inicio: para el usuario actual y, con permisos de
    /// administrador, también para los usuarios que se creen después y con la directiva del equipo (que solo respetan las
    /// ediciones Enterprise y Education). Devuelve los problemas, o una lista vacía si todo ha ido bien.
    /// </summary>
    public static List<string> BlockSuggestions(bool administrator)
    {
        var problems = new List<string>();
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(ContentDeliveryKey);
            SetSwitchesOff(key);
            key.DeleteSubKeyTree("SuggestedApps", throwOnMissingSubKey: false); // Las sugeridas que tenía en cola.
        }
        catch (Exception ex)
        {
            problems.Add($"tu usuario: {ex.Message.TrimEnd('.')}");
        }
        if (!administrator) return problems;

        try
        {
            using var root = LocalMachine();
            using var policy = root.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\CloudContent");
            policy.SetValue("DisableWindowsConsumerFeatures", 1, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            problems.Add($"directiva del equipo: {ex.Message.TrimEnd('.')}");
        }

        try
        {
            BlockForNewUsers();
        }
        catch (Exception ex)
        {
            problems.Add($"usuarios nuevos: {ex.Message.TrimEnd('.')}");
        }
        return problems;
    }

    private static void SetSwitchesOff(RegistryKey key)
    {
        foreach (var name in SuggestionSwitches) key.SetValue(name, 0, RegistryValueKind.DWord);
    }

    /// <summary>
    /// Lo mismo en el registro del perfil «Default» (C:\Users\Default\NTUSER.DAT), del que Windows copia el de cada usuario
    /// nuevo. Se carga con reg.exe, se cambia y se descarga enseguida: si se quedara cargado, no se podrían crear usuarios.
    /// </summary>
    private static void BlockForNewUsers()
    {
        if (DefaultUserHive() is not { } hive) return;
        var mount = $@"HKU\{DefaultUserMount}";
        if (!Reg("load", mount, hive))
        {
            // Quizá se quedó cargado de una vez anterior en la que Overhaul se cerró a medias.
            Reg("unload", mount);
            if (!Reg("load", mount, hive)) throw new InvalidOperationException("no se ha podido abrir su registro");
        }
        try
        {
            using var key = Registry.Users.CreateSubKey($@"{DefaultUserMount}\{ContentDeliveryKey}");
            SetSwitchesOff(key);
        }
        finally
        {
            var unloaded = false;
            for (var attempt = 0; attempt < 5 && !(unloaded = Reg("unload", mount)); attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(500);
            }
            if (!unloaded) Log.Warning("No se ha podido cerrar el registro de los usuarios nuevos; se cerrará al reiniciar el equipo.");
        }
    }

    private static string? DefaultUserHive()
    {
        using var root = LocalMachine();
        using var profiles = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
        if (profiles?.GetValue("Default") is not string folder || folder.Length == 0) return null;
        var hive = Path.Combine(Environment.ExpandEnvironmentVariables(folder), "NTUSER.DAT");
        return File.Exists(hive) ? hive : null;
    }

    private static bool Reg(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "reg.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo);
        if (process is null) return false;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000))
        {
            process.Kill();
            return false;
        }
        Task.WaitAll(output, error);
        if (process.ExitCode != 0) Log.Debug($"reg {arguments[0]}: {error.Result.Trim()}");
        return process.ExitCode == 0;
    }
}
