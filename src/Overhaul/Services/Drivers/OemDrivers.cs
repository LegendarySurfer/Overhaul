using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Overhaul.Services.Apps;
using Overhaul.Services.Updates;

namespace Overhaul.Services.Drivers;

/// <summary>Cómo ha ido instalar una actualización del fabricante.</summary>
public sealed record OemResult(OemUpdate Update, UpdateItemState State, string Message);

/// <summary>Cómo ha ido cada una y, si la herramienta lo dice, qué ha instalado (Lenovo, que instala por tipos).</summary>
public sealed record OemInstall(IReadOnlyList<OemResult> Results, IReadOnlyList<string> Notes);

/// <summary>
/// La herramienta del fabricante no admite este equipo (o no puede trabajar en él ahora): el mensaje se muestra tal cual,
/// sin el aspecto de un error, porque no lo es.
/// </summary>
public sealed class OemUnsupportedException(string message) : Exception(message);

/// <summary>La herramienta oficial de drivers de un fabricante, manejada por su línea de comandos, sin ventanas.</summary>
internal interface IOemTool
{
    /// <summary>«HP Image Assistant».</summary>
    string Name { get; }

    /// <summary>Qué hace y de dónde sale, para la cabecera de la tarjeta.</summary>
    string Description { get; }

    /// <summary>Lo que se dice antes de la primera búsqueda (o, si no busca, antes de instalar).</summary>
    string Intro { get; }

    /// <summary>
    /// Si puede decir qué actualizaciones hay antes de instalarlas. Lenovo System Update no puede: se elige qué tipos
    /// instalar (drivers, BIOS…) de Choices y él instala lo que haga falta de cada uno.
    /// </summary>
    bool ListsUpdates { get; }

    /// <summary>Si no hace lista (ListsUpdates es false), lo que se puede elegir: un elemento por tipo.</summary>
    IReadOnlyList<OemUpdate> Choices { get; }

    /// <summary>
    /// Si instala por tipos y no una a una (Dell Command | Update): al marcar o desmarcar una, se marcan o desmarcan todas
    /// las de su tipo, para que la lista diga la verdad de lo que se va a instalar.
    /// </summary>
    bool InstallsByKind { get; }

    /// <summary>
    /// Lo que hace falta preparar antes de la primera búsqueda (instalar o descargar la herramienta), dicho para pedir
    /// permiso desde Inicio; null si ya está lista. Se mira al momento: es solo ver si hay un archivo.
    /// </summary>
    string? SetupNeeded => null;

    /// <summary>
    /// Lo que ofrece para este equipo. Solo si ListsUpdates. updateTool: si puede actualizar la herramienta antes (descargar
    /// una versión más nueva); desde Inicio no, porque sería descargar sin preguntar.
    /// </summary>
    Task<IReadOnlyList<OemUpdate>> ScanAsync(TaskContext context, bool updateTool = true);

    /// <summary>Instala esas actualizaciones. No se interrumpe a medias: un driver o una BIOS a medio instalar es peor.</summary>
    Task<OemInstall> InstallAsync(IReadOnlyList<OemUpdate> updates, TaskContext context);
}

/// <summary>
/// El equipo, para los drivers de su fabricante: la marca, el modelo y su herramienta oficial, o por qué no la hay.
/// Brand: Dell, HP o Lenovo; vacío si es de otra marca o está montado por piezas.
/// </summary>
internal sealed record OemMachine(string Brand, string Model, IOemTool? Tool, string Unsupported);

/// <summary>
/// Drivers, BIOS y firmware de los equipos de marca con la herramienta oficial del fabricante, que conoce cada modelo:
/// HP Image Assistant (HP profesionales), Dell Command | Update (Dell profesionales) y Lenovo System Update (Think).
/// Los equipos domésticos de esas marcas tienen otra herramienta (HP Support Assistant, Dell SupportAssist, Lenovo
/// Vantage) que no se puede manejar desde fuera: se dice cuál es y que se instala desde Apps.
/// </summary>
internal static partial class OemDrivers
{
    private const string AppsDrivers = "Apps › Drivers y hardware";

    public static OemMachine Detect()
    {
        var (manufacturer, model) = MachineInfo.ComputerModel();
        var brand = DriverScanner.Brand(manufacturer);
        Log.Debug($"Drivers del fabricante: {brand} «{model}».");

#if DEBUG
        if (Environment.GetEnvironmentVariable("OVERHAUL_FABRICANTE_SIMULAR") is "HP" or "Dell" or "Lenovo")
        {
            var simulated = Environment.GetEnvironmentVariable("OVERHAUL_FABRICANTE_SIMULAR")!;
            return new OemMachine(simulated, model, new SimulatedOemTool(simulated), "");
        }
#endif

        return brand switch
        {
            "HP" when HpConsumer().IsMatch(model) && !HpBusiness().IsMatch(model) && !ForceTool => new OemMachine(brand, model, null,
                "HP Image Assistant, la herramienta de HP que usa Overhaul, solo admite los HP profesionales (EliteBook, ProBook, " +
                $"ZBook, Elite y Pro). Para este equipo, instala HP Support Assistant desde {AppsDrivers}."),
            "HP" => new OemMachine(brand, model, new HpImageAssistant(), ""),
            "Dell" when !AppCatalog.DellBusiness().IsMatch(model) => new OemMachine(brand, model, null,
                "Dell Command | Update, la herramienta de Dell que usa Overhaul, solo admite los Dell profesionales (Latitude, " +
                $"OptiPlex, Precision, Vostro, XPS y Pro). Para este equipo, instala Dell SupportAssist desde {AppsDrivers}."),
            "Dell" => new OemMachine(brand, model, new DellCommandUpdate(), ""),
            "Lenovo" when !AppCatalog.LenovoThink().IsMatch(model) => new OemMachine(brand, model, null,
                "Lenovo System Update, la herramienta de Lenovo que usa Overhaul, solo admite los ThinkPad, ThinkCentre y " +
                $"ThinkStation. Para este equipo, instala Lenovo Vantage desde {AppsDrivers}."),
            "Lenovo" => new OemMachine(brand, model, new LenovoSystemUpdate(), ""),
            _ => new OemMachine("", model, null, ""),
        };
    }

    /// <summary>
    /// Solo en Debug: con OVERHAUL_FABRICANTE_FORZAR=1 se usa HP Image Assistant también en los HP domésticos, para probar
    /// la descarga y el análisis en cualquier HP (HP Image Assistant dirá que no tiene el modelo).
    /// </summary>
    private static bool ForceTool
    {
        get
        {
#if DEBUG
            return Environment.GetEnvironmentVariable("OVERHAUL_FABRICANTE_FORZAR") == "1";
#else
            return false;
#endif
        }
    }

    /// <summary>
    /// Los HP domésticos, que HP Image Assistant no admite. Los demás (los profesionales y los que no se reconocen) se
    /// prueban: si HP no tiene el modelo, HP Image Assistant lo dice y se explica. Los profesionales también pueden
    /// llamarse «Notebook PC» (HP EliteBook 840 G8 Notebook PC), así que lo que parece profesional manda.
    /// </summary>
    [GeneratedRegex(@"\b(?:Pavilion|ENVY|OMEN|Victus|Spectre|Stream|Chromebook|Laptop|Notebook|All-in-One|Slim Desktop)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex HpConsumer();

    /// <summary>EliteBook, EliteDesk, ProBook, ProDesk, ProOne, Pro x360, ZBook, Z2…, Engage, Dragonfly, HP 250 G9…</summary>
    [GeneratedRegex(@"\b(?:Elite\w*|Pro(?:Book|Desk|One)?|ZBook|Z\d+|Engage|Dragonfly|mt\d+|t\d{3,}|\d{3} G\d+)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex HpBusiness();

    // ---- Lo que comparten las tres herramientas ----

    /// <summary>
    /// Carpeta de trabajo de una herramienta (informes, descargas y el propio programa de HP), vacía. Va en ProgramData y
    /// no en %TEMP% porque algunas herramientas no aceptan rutas con espacios, y la carpeta del usuario puede tenerlos.
    /// Como lo que hay dentro se ejecuta como administrador, C:\ProgramData\Overhaul solo la pueden tocar los
    /// administradores y SYSTEM (ver SecureRoot). Con inTemp va en %TEMP%\Overhaul: Dell Command | Update 5 no deja usar
    /// ProgramData («reserved folder», código 107) para su informe ni para su registro.
    /// </summary>
    public static string WorkFolder(string name, bool inTemp = false)
    {
        var root = inTemp
            ? Path.Combine(Path.GetTempPath(), "Overhaul")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Overhaul");
        var folder = Path.Combine(SecureRoot(root), "drivers", name);
        TryDeleteFolder(folder);
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>
    /// La carpeta Overhaul de ProgramData o de %TEMP%, con permisos solo para los administradores y SYSTEM, sin heredar los
    /// de su carpeta (en ProgramData cualquier usuario puede crear archivos). Si ya existe y la ha creado otro usuario, o
    /// alguien más puede escribir en ella, se borra y se crea de nuevo: si no, podría dejar ahí una DLL o cambiar un
    /// programa antes de que se ejecute. (La de %TEMP% es del propio usuario: si ya existe, vale como está.)
    /// </summary>
    private static string SecureRoot(string root)
    {
        var info = new DirectoryInfo(root);
        if (info.Exists && !IsSecure(info))
        {
            Log.Warning($"La carpeta {root} tenía permisos para otros usuarios: se borra y se crea de nuevo, solo para administradores.");
            try
            {
                info.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    $"la carpeta {root} la puede cambiar cualquier usuario y no se ha podido borrar ({ex.Message}): bórrala y vuelve a intentarlo");
            }
            info.Refresh();
        }
        if (!info.Exists)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in new[] { Administrators, LocalSystem })
            {
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            }
            info.Create(security);
        }
        return root;
    }

    /// <summary>Si la carpeta es de un administrador (o de SYSTEM) y solo ellos pueden escribir en ella.</summary>
    private static bool IsSecure(DirectoryInfo folder)
    {
        try
        {
            var security = folder.GetAccessControl();
            using var me = WindowsIdentity.GetCurrent();
            bool Trusted(IdentityReference? who) => who is SecurityIdentifier sid &&
                (sid == Administrators || sid == LocalSystem || sid == me.User);
            if (!Trusted(security.GetOwner(typeof(SecurityIdentifier)))) return false;
            const FileSystemRights writing = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes |
                FileSystemRights.WriteAttributes | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            return security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .All(rule => rule.AccessControlType == AccessControlType.Deny || (rule.FileSystemRights & writing) == 0 || Trusted(rule.IdentityReference));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.Debug($"No se han podido leer los permisos de {folder.FullName}: {ex.Message}");
            return false;
        }
    }

    /// <summary>La herramienta que ha pasado su tiempo límite instalando y se ha dejado terminar, mientras siga en marcha.</summary>
    private static Process? _stillRunning;

    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);

    /// <summary>
    /// Borra la carpeta y, si se quedan vacías, las de Overhaul que la contienen en ProgramData. No borra nada mientras
    /// siga en marcha una herramienta que ha pasado su tiempo límite instalando, porque puede estar usando sus archivos.
    /// </summary>
    public static void TryDeleteFolder(string folder)
    {
        if (_stillRunning is { } running)
        {
            if (!running.HasExited)
            {
                Log.Debug($"No se borra {folder}: la herramienta del fabricante sigue trabajando.");
                return;
            }
            running.Dispose();
            _stillRunning = null;
        }
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            var drivers = Path.GetDirectoryName(folder);
            if (drivers is null || !Path.GetFileName(drivers).Equals("drivers", StringComparison.OrdinalIgnoreCase)) return;
            if (Directory.Exists(drivers) && !Directory.EnumerateFileSystemEntries(drivers).Any()) Directory.Delete(drivers);
            var overhaul = Path.GetDirectoryName(drivers);
            if (overhaul is not null && Path.GetFileName(overhaul).Equals("Overhaul", StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(overhaul) && !Directory.EnumerateFileSystemEntries(overhaul).Any())
            {
                Directory.Delete(overhaul);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido borrar {folder}: {ex.Message}");
        }
    }

    /// <summary>
    /// Ejecuta la herramienta sin ventanas y devuelve su código de salida. Si cancellable, cancelar la cierra (solo se
    /// usa al buscar); si no, se espera a que termine. Si pasa el tiempo límite falla con TimeoutException: al buscar se
    /// cierra; al instalar se deja seguir, porque cerrarla a medias (con la BIOS, por ejemplo) sería peor.
    /// </summary>
    public static async Task<int> RunAsync(string file, IEnumerable<string> arguments, TaskContext context, TimeSpan timeout,
        bool cancellable)
    {
        var startInfo = new ProcessStartInfo(file) { WorkingDirectory = Path.GetDirectoryName(file) ?? "" };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        Log.Debug($"Ejecutando {Path.GetFileName(file)} {string.Join(" ", startInfo.ArgumentList)}");
        try
        {
            var (code, output) = await ProcessRunner.RunAsync(startInfo, cancellable ? context.Token : CancellationToken.None, timeout,
                captureOutput: true, killOnTimeout: cancellable);
            Log.Debug($"{Path.GetFileName(file)} ha terminado con el código {code}.");
            // Lo que dice al fallar suele explicar el porqué (con Dell, «reserved folder» en el código 107): se apunta el final.
            if (code != 0 && output.Trim().Length > 0)
            {
                var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                Log.Debug($"Lo último que ha dicho {Path.GetFileName(file)}:\n{string.Join("\n", lines.TakeLast(15))}");
            }
            return code;
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException(ex.NativeErrorCode == ErrorElevationRequired
                ? $"{Path.GetFileName(file)} necesita que Overhaul se ejecute como administrador"
                : $"no se ha podido abrir {Path.GetFileName(file)}: {ex.Message}");
        }
        catch (ProcessStillRunningException ex)
        {
            // Sigue usando su carpeta de trabajo: no se borra hasta que termine (ver TryDeleteFolder).
            _stillRunning = ex.Process;
            throw new TimeoutException($"{Path.GetFileName(file)} lleva más de {timeout.TotalMinutes:0} minutos y sigue trabajando en " +
                                       "segundo plano: no apagues ni reinicies el equipo hasta que termine (se ve en el Administrador de tareas)");
        }
    }

    /// <summary>
    /// Instala con winget la herramienta del fabricante si falta (Dell Command | Update, Lenovo System Update) y devuelve
    /// su ejecutable. find busca el ejecutable en sus carpetas de siempre.
    /// </summary>
    public static async Task<string> EnsureInstalledAsync(string name, string wingetId, Func<string?> find, TaskContext context)
    {
        if (find() is { } existing) return existing;

        if (Winget.FindExecutable() is not { } winget)
        {
            throw new InvalidOperationException($"{name} no está instalado y falta winget para instalarlo: actualiza el «Instalador de aplicaciones» desde la Microsoft Store y vuelve a intentarlo");
        }
        context.Report($"Instalando {name}, la herramienta oficial…");
        Log.Info($"{name} no está instalado: se instala con winget ({wingetId}) para buscar los drivers del fabricante.");
        var (succeeded, _, message) = await Winget.InstallAsync(winget, wingetId, "winget");
        if (!succeeded) throw new InvalidOperationException($"no se ha podido instalar {name}: {message}");
        return find() ?? throw new InvalidOperationException($"{name} se ha instalado, pero no se encuentra su programa");
    }

    private const int ErrorElevationRequired = 740;

    /// <summary>El primero de esos archivos que exista.</summary>
    public static string? FirstExisting(params string[] files) => files.FirstOrDefault(File.Exists);

    /// <summary>Copia el registro de la herramienta al de Overhaul, para poder revisar un fallo.</summary>
    public static void KeepLog(string file, string name)
    {
        if (File.Exists(file) && Log.AddToolLog($"Registro de {name}", file))
        {
            Log.Info("El registro de la herramienta del fabricante está en el de Overhaul (botón «Abrir el registro»).");
        }
    }

    /// <summary>Todos con el mismo resultado: las herramientas que solo dan un código para todo lo instalado.</summary>
    public static OemInstall All(IEnumerable<OemUpdate> updates, UpdateItemState state, string message) =>
        new(updates.Select(u => new OemResult(u, state, message)).ToList(), []);
}
