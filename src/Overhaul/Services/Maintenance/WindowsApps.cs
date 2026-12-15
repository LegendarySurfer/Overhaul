using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using Windows.ApplicationModel;
using Windows.Foundation;
using Windows.Management.Deployment;

namespace Overhaul.Services.Maintenance;

/// <summary>
/// Un paquete de una app de la lista que hay en el equipo: instalado (para algún usuario) o aprovisionado (preparado para
/// instalarse en cada usuario nuevo y en las actualizaciones grandes de Windows). Puede ser las dos cosas. DisplayName es
/// el nombre que enseña Windows («Candy Crush Saga»), o el del paquete si no lo tiene.
/// </summary>
public sealed record FoundPackage(string Name, string DisplayName, string FullName, string FamilyName, bool Installed, bool Provisioned);

/// <summary>Cómo ha ido quitar una app.</summary>
public enum RemovalOutcome
{
    Removed,

    /// <summary>Con permisos de administrador no se ha podido quitar para todos, pero sí para el usuario actual.</summary>
    OnlyForYou,

    Failed,
}

/// <summary>
/// Lo que ha pasado al quitar una app. Errors: por qué no se ha podido quitar. Warnings: lo que ha fallado aunque se haya
/// quitado (apuntarla como quitada, la tarea con la que Windows la reinstala…), por lo que podría volver.
/// </summary>
public sealed record RemovalResult(RemovalOutcome Outcome, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings);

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

    /// <summary>La directiva del equipo que apaga las apps sugeridas (solo la respetan las ediciones Enterprise y Education).</summary>
    private const string CloudContentPolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\CloudContent";

    /// <summary>Los interruptores que dicen si Windows instala apps por su cuenta: con estos a 0 se da por impedido.</summary>
    private static readonly string[] InstallSwitches = ["SilentInstalledAppsEnabled", "PreInstalledAppsEnabled", "OemPreInstalledAppsEnabled"];

    /// <summary>
    /// Todos los interruptores de las apps «sugeridas»: las que Windows instala solo (Candy Crush, TikTok…), las que
    /// preinstala el fabricante y los anuncios de apps en Inicio. Con todos a 0 deja de hacerlo.
    /// </summary>
    private static readonly string[] SuggestionSwitches =
        [.. InstallSwitches, "PreInstalledAppsEverEnabled", "SystemPaneSuggestionsEnabled", "SubscribedContent-338388Enabled"];

    /// <summary>Nombre con el que se carga el registro del perfil «Default», del que se copian los usuarios nuevos.</summary>
    private const string DefaultUserMount = "OverhaulUsuarioNuevo";

    /// <summary>Lo que se espera a Windows en cada paquete: si el servicio de apps se queda atascado, no se espera para siempre.</summary>
    private static readonly TimeSpan OperationLimit = TimeSpan.FromMinutes(5);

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
            if (index < 0) list.Add(new FoundPackage(name, DisplayName(package, name), fullName, familyName, !provisioned, provisioned));
            else list[index] = provisioned ? list[index] with { Provisioned = true } : list[index] with { Installed = true };
        }

        var installed = administrator
            ? manager.FindPackagesWithPackageTypes(PackageTypes.Main)
            : manager.FindPackagesForUserWithPackageTypes("", PackageTypes.Main);
        foreach (var package in installed) Add(package, provisioned: false);

        // Las aprovisionadas solo se pueden leer desde Windows 10 2004 (19041); en los anteriores se ven solo las instaladas.
        if (administrator && CanReadProvisioned)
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

    private static string DisplayName(Package package, string fallback)
    {
        try
        {
            // Sin traducir, Windows devuelve la referencia al recurso («ms-resource:AppName»).
            var name = package.DisplayName?.Trim() ?? "";
            return name.Length > 0 && !name.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) ? name : fallback;
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    /// <summary>
    /// Quita una app para todos los usuarios (sin permisos de administrador, solo para el actual) y hace que no vuelva.
    /// Los paquetes se vuelven a buscar por su familia justo antes de quitarlos: desde que se miró, la Store puede haber
    /// instalado otra versión (con otro nombre completo). Cancelar corta también el paquete que se está quitando.
    /// </summary>
    public static async Task<RemovalResult> RemoveAsync(WindowsApp app, IReadOnlyList<FoundPackage> packages, bool administrator,
        CancellationToken token)
    {
        var manager = new PackageManager();
        var errors = new List<string>();
        var warnings = new List<string>();
        var onlyForYou = false;

        foreach (var family in packages.Select(p => p.FamilyName).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var (installed, provisioned) = Current(manager, family, administrator, packages);

            if (administrator)
            {
                // Primero se deja de aprovisionar, para que Windows no la vuelva a preparar mientras se desinstala.
                if (provisioned && await RunAsync(manager.DeprovisionPackageForAllUsersAsync(family), token) is { } error)
                {
                    // Si nadie la tenía instalada, dejar de prepararla era todo lo que había que hacer.
                    (installed.Count == 0 ? errors : warnings).Add($"no se ha podido dejar de preparar para los usuarios nuevos ({error})");
                }
                MarkRemoved(family, warnings);
            }

            foreach (var fullName in installed)
            {
                var options = administrator ? RemovalOptions.RemoveForAllUsers : RemovalOptions.None;
                if (await RunAsync(manager.RemovePackageAsync(fullName, options), token) is not { } error) continue;

                // Si no se puede para todos (le pasa a alguna app en algunas versiones de Windows), al menos para este usuario.
                if (administrator && await RunAsync(manager.RemovePackageAsync(fullName, RemovalOptions.None), token) is null)
                {
                    onlyForYou = true;
                    warnings.Add($"quitada para tu usuario, pero no para los demás ({error})");
                    continue;
                }
                errors.Add(error);
            }
        }

        if (errors.Count > 0) return new RemovalResult(RemovalOutcome.Failed, errors, warnings);
        // Solo si se ha quitado: sin la app, que Windows no la reinstale ni pida abrirla.
        CleanUp(app, administrator, warnings);
        return new RemovalResult(onlyForYou ? RemovalOutcome.OnlyForYou : RemovalOutcome.Removed, errors, warnings);
    }

    /// <summary>Si este Windows deja leer las apps aprovisionadas (desde Windows 10 2004).</summary>
    [System.Runtime.Versioning.SupportedOSPlatformGuard("windows10.0.19041")]
    private static bool CanReadProvisioned => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);

    /// <summary>Los paquetes de una familia que hay ahora mismo: los instalados (nombre completo) y si está aprovisionada.</summary>
    private static (List<string> Installed, bool Provisioned) Current(PackageManager manager, string family, bool administrator,
        IReadOnlyList<FoundPackage> scanned)
    {
        try
        {
            var installed = (administrator ? manager.FindPackages(family) : manager.FindPackagesForUser("", family))
                .Select(p => p.Id.FullName).ToList();
            var provisioned = administrator && CanReadProvisioned &&
                              manager.FindProvisionedPackages().Any(p => p.Id.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase));
            return (installed, provisioned);
        }
        catch (Exception ex)
        {
            // Si no se puede volver a mirar, se usa lo que se vio al buscar.
            Log.Debug($"No se ha podido volver a mirar {family}: {ex.Message}");
            var mine = scanned.Where(p => p.FamilyName.Equals(family, StringComparison.OrdinalIgnoreCase)).ToList();
            return (mine.Where(p => p.Installed).Select(p => p.FullName).ToList(), mine.Any(p => p.Provisioned));
        }
    }

    /// <summary>Espera a una operación de la API de paquetes. Devuelve el error, o null si ha ido bien.</summary>
    private static async Task<string?> RunAsync(IAsyncOperationWithProgress<DeploymentResult, DeploymentProgress> operation,
        CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(OperationLimit);
        try
        {
            await operation.AsTask(limit.Token);
            return null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return $"Windows no ha terminado en {OperationLimit.TotalMinutes:0} minutos";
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
    private static void MarkRemoved(string familyName, List<string> warnings)
    {
        try
        {
            using var root = LocalMachine();
            root.CreateSubKey($@"{DeprovisionedKey}\{familyName}")?.Dispose();
        }
        catch (Exception ex)
        {
            warnings.Add($"no se ha podido apuntar como quitada ({Clean(ex.Message)})");
        }
    }

    private static void CleanUp(WindowsApp app, bool administrator, List<string> warnings)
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
                    // Sin la Game Bar, apagar la grabación de juegos para que no se pida «ms-gamingoverlay»: en el usuario
                    // actual y, con permisos de administrador, con la directiva del equipo, que vale para todos.
                    using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR"))
                    {
                        key.SetValue("AppCaptureEnabled", 0, RegistryValueKind.DWord);
                    }
                    using (var key = Registry.CurrentUser.CreateSubKey(@"System\GameConfigStore"))
                    {
                        key.SetValue("GameDVR_Enabled", 0, RegistryValueKind.DWord);
                    }
                    if (administrator)
                    {
                        using var root = LocalMachine();
                        using var policy = root.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\GameDVR");
                        policy.SetValue("AllowGameDVR", 0, RegistryValueKind.DWord);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"no se ha podido evitar que vuelva ({Clean(ex.Message)})");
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

    /// <summary>
    /// Si Windows tiene prohibido instalar apps sugeridas: en el usuario actual y en el equipo (la directiva, que Overhaul
    /// pone con permisos de administrador junto con lo de los usuarios nuevos; mirar el perfil de los usuarios nuevos
    /// obligaría a cargar su registro cada vez).
    /// </summary>
    public static (bool User, bool Machine) SuggestionsBlocked()
    {
        var user = false;
        var machine = false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ContentDeliveryKey);
            user = key is not null && InstallSwitches.All(name => key.GetValue(name) is 0);
        }
        catch (Exception)
        {
            // Sin poder leerlo, se da por no impedido.
        }
        try
        {
            using var root = LocalMachine();
            using var policy = root.OpenSubKey(CloudContentPolicyKey);
            machine = policy?.GetValue("DisableWindowsConsumerFeatures") is 1;
        }
        catch (Exception)
        {
            // Igual.
        }
        return (user, machine);
    }

    /// <summary>
    /// Le dice a Windows que no instale apps sugeridas ni anuncie apps en Inicio: para el usuario actual y, con permisos de
    /// administrador, también para los usuarios que se creen después y con la directiva del equipo (que solo respetan las
    /// ediciones Enterprise y Education). Devuelve los problemas, o una lista vacía si todo ha ido bien.
    /// </summary>
    public static async Task<List<string>> BlockSuggestionsAsync(bool administrator)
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
            problems.Add($"tu usuario: {Clean(ex.Message)}");
        }
        if (!administrator) return problems;

        try
        {
            await BlockForNewUsersAsync();
        }
        catch (Exception ex)
        {
            problems.Add($"usuarios nuevos: {Clean(ex.Message)}");
        }

        // La directiva, al final: es la que dice que ya está hecho también para el equipo (ver SuggestionsBlocked).
        try
        {
            using var root = LocalMachine();
            using var policy = root.CreateSubKey(CloudContentPolicyKey);
            policy.SetValue("DisableWindowsConsumerFeatures", 1, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            problems.Add($"directiva del equipo: {Clean(ex.Message)}");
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
    private static async Task BlockForNewUsersAsync()
    {
        if (DefaultUserHive() is not { } hive) return;
        var mount = $@"HKU\{DefaultUserMount}";
        if (!await RegAsync("load", mount, hive))
        {
            // Quizá se quedó cargado de una vez anterior en la que Overhaul se cerró a medias.
            await RegAsync("unload", mount);
            if (!await RegAsync("load", mount, hive)) throw new InvalidOperationException("no se ha podido abrir su registro");
        }
        try
        {
            using var key = Registry.Users.CreateSubKey($@"{DefaultUserMount}\{ContentDeliveryKey}");
            SetSwitchesOff(key);
        }
        finally
        {
            // La clave ya está cerrada; si otro programa (un antivirus) lo tiene abierto un momento, se reintenta.
            var unloaded = false;
            for (var attempt = 0; attempt < 5 && !(unloaded = await RegAsync("unload", mount)); attempt++) await Task.Delay(500);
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

    /// <summary>Ejecuta reg.exe (sin cancelación: un registro cargado hay que descargarlo siempre).</summary>
    private static async Task<bool> RegAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "reg.exe"));
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        try
        {
            var (exitCode, _) = await ProcessRunner.RunAsync(startInfo, CancellationToken.None, TimeSpan.FromSeconds(30));
            if (exitCode != 0) Log.Debug($"reg {arguments[0]}: código {exitCode}.");
            return exitCode == 0;
        }
        catch (Exception ex) when (ex is TimeoutException or Win32Exception or InvalidOperationException)
        {
            Log.Debug($"reg {arguments[0]}: {ex.Message}");
            return false;
        }
    }
}
