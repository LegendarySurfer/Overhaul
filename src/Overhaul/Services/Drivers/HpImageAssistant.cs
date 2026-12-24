using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Overhaul.Services.Updates;

namespace Overhaul.Services.Drivers;

/// <summary>
/// HP Image Assistant (HPIA), la herramienta de HP para los drivers, la BIOS y el firmware de sus equipos profesionales.
/// Es portátil: la primera vez se descarga de HP y se guarda en datos\descargas (hp-hpia-versión.exe), desde donde sirve para cualquier otro
/// HP; antes de cada uso se comprueba su firma y se descomprime en una carpeta protegida (ver EnsureAsync). Se maneja con su línea de comandos (guía de usuario de HPIA, capítulo 6):
/// - Buscar: /Operation:Analyze /Action:List /Silent /ReportFolder:… deja un informe con lo que recomienda.
/// - Instalar: /Action:Install /SPList:archivo instala solo las SoftPaq de la lista (una por línea, sin «sp»).
/// </summary>
internal sealed partial class HpImageAssistant : IOemTool
{
    private const string DownloadPage = "https://ftp.hp.com/pub/caps-softpaq/cmit/HPIA.html";
    private const string Signer = "HP Inc";
    // Sin «Accessories» (los accesorios conectados, como las bases), que HPIA tampoco incluye en «All».
    private const string Categories = "/Category:BIOS,Drivers,Firmware,Software";

    public string Name => "HP Image Assistant";

    public string Description =>
        "la herramienta oficial de HP para sus equipos profesionales: los drivers, la BIOS, el firmware y los programas de HP para este modelo";

    public string Intro =>
        "Pulsa «Buscar» para ver qué tiene HP para este equipo. La primera vez se descarga HP Image Assistant en la carpeta " +
        "de descargas de Overhaul (dentro de datos), y sirve para cualquier otro HP.";

    public bool ListsUpdates => true;
    public bool InstallsByKind => false;
    public IReadOnlyList<OemUpdate> Choices => [];

    /// <summary>Donde se guarda la SoftPaq (hp-hpia-versión.exe, un solo archivo): datos\descargas.</summary>
    private static string Folder => AppPaths.Tools;

    /// <summary>La carpeta en la que se guardaba antes (datos\descargas\HPIA).</summary>
    private static string OldFolder => Path.Combine(AppPaths.Tools, "HPIA");

    public string? SetupNeeded => Saved() is null
        ? "Antes de buscar se descarga HP Image Assistant de la web de HP (en la carpeta datos de Overhaul)."
        : null;

    public async Task<IReadOnlyList<OemUpdate>> ScanAsync(TaskContext context, bool updateTool = true)
    {
        var (program, work) = await EnsureAsync(context, updateTool);
        try
        {
            context.Report("HP Image Assistant está analizando el equipo… Puede tardar unos minutos.");
            return await AnalyzeAsync(program, context, cancellable: true);
        }
        finally
        {
            OemDrivers.TryDeleteFolder(work);
        }
    }

    private static async Task<List<OemUpdate>> AnalyzeAsync(string program, TaskContext context, bool cancellable)
    {
        var report = OemDrivers.WorkFolder("hp-informe");
        var keep = false;
        try
        {
            var code = await OemDrivers.RunAsync(program,
                ["/Operation:Analyze", "/Action:List", Categories, "/Selection:All", "/Silent", $"/ReportFolder:{report}"],
                context, TimeSpan.FromMinutes(30), cancellable);
            if (code is 256 or 257) return [];
            if (code != 0) throw Failure(code);

            var updates = OemReports.ReadHpImageAssistant(report);
            if (updates is null || updates.Count == 0)
            {
                // HPIA dice que hay recomendaciones y no se entienden: se guarda el informe para poder ver por qué.
                keep = true;
                var kept = KeepReport(report);
                throw new InvalidOperationException("HP Image Assistant ha encontrado actualizaciones, pero su informe no se ha podido leer" +
                                                    (kept ? " (está en el registro)" : ""));
            }
            return updates;
        }
        finally
        {
            if (!keep) OemDrivers.TryDeleteFolder(report);
        }
    }

    public async Task<OemInstall> InstallAsync(IReadOnlyList<OemUpdate> updates, TaskContext context)
    {
        var (program, programWork) = await EnsureAsync(context);
        var work = OemDrivers.WorkFolder("hp-instalar");
        try
        {
            var list = Path.Combine(work, "softpaqs.txt");
            await File.WriteAllLinesAsync(list, updates.Select(u => OemReports.SoftPaqNumber(u.Id)), CancellationToken.None);
            var report = Directory.CreateDirectory(Path.Combine(work, "informe")).FullName;
            var downloads = Directory.CreateDirectory(Path.Combine(work, "descargas")).FullName;

            context.Report(updates.Count == 1
                ? $"HP Image Assistant está instalando {updates[0].Name}… No apagues el equipo."
                : $"HP Image Assistant está instalando {updates.Count} actualizaciones… No apagues el equipo.");
            var code = await OemDrivers.RunAsync(program,
                ["/Operation:Analyze", "/Action:Install", Categories, "/Selection:All", $"/SPList:{list}", "/Silent", "/AutoCleanup",
                 $"/ReportFolder:{report}", $"/SoftPaqDownloadFolder:{downloads}"],
                context, TimeSpan.FromHours(2), cancellable: false);

            return code switch
            {
                0 => OemDrivers.All(updates, UpdateItemState.Installed, "Instalada"),
                3010 => OemDrivers.All(updates, UpdateItemState.NeedsReboot, "Instalada: falta reiniciar"),
                256 or 257 => OemDrivers.All(updates, UpdateItemState.Installed, "Ya no hace falta: HP ya no la propone"),
                // Alguna no se ha instalado: se vuelve a analizar el equipo para saber cuáles.
                3011 or 3020 => await CheckAsync(program, updates, code, context),
                _ => OemDrivers.All(updates, UpdateItemState.Failed, MachineInfo.Capitalize(Failure(code).Message)),
            };
        }
        finally
        {
            OemDrivers.TryDeleteFolder(work);
            OemDrivers.TryDeleteFolder(programWork);
        }
    }

    /// <summary>
    /// Tras una instalación en la que algo no ha ido bien (3020) o no se podía instalar solo (3011): las que HP sigue
    /// proponiendo no se han instalado.
    /// </summary>
    private static async Task<OemInstall> CheckAsync(string program, IReadOnlyList<OemUpdate> updates, int code, TaskContext context)
    {
        var why = code == 3011
            ? "HP Image Assistant no la puede instalar sola: descárgala de la web de HP e instálala a mano"
            : "No se ha podido instalar";
        context.Report("Comprobando qué se ha instalado…");
        List<OemUpdate> pending;
        try
        {
            pending = await AnalyzeAsync(program, context, cancellable: false);
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido comprobar qué ha instalado HP Image Assistant: {ex.Message}");
            return OemDrivers.All(updates, UpdateItemState.Failed, code == 3011
                ? "Alguna no se puede instalar sola: búscala en la web de HP"
                : "Alguna no se ha podido instalar");
        }
        return new OemInstall(updates.Select(u => pending.Any(p => p.Id.Equals(u.Id, StringComparison.OrdinalIgnoreCase))
            ? new OemResult(u, UpdateItemState.Failed, why)
            : new OemResult(u, UpdateItemState.Installed, "Instalada")).ToList(), []);
    }

    // ---- Descargar y preparar HP Image Assistant ----

    /// <summary>
    /// Prepara HP Image Assistant para usarlo una vez: lo descomprime en una carpeta de trabajo protegida y devuelve su
    /// programa y esa carpeta (hay que borrarla al acabar). En datos\descargas se guarda la SoftPaq tal como la
    /// publica HP, firmada: como Overhaul va en un USB, lo que hay ahí lo puede cambiar cualquiera, así que su firma se
    /// comprueba cada vez y el programa (con sus DLL) solo se ejecuta desde la copia descomprimida en la carpeta protegida.
    /// Si no está, no es de HP o HP tiene una versión más nueva, se descarga. Si la web de HP no responde o la descarga de
    /// la nueva falla, vale la que haya. Sin updateTool (desde Inicio, sin preguntar), si hay una guardada se usa esa sin
    /// mirar la web, y si la guardada no es de HP no se descarga otra: se dice que se busque desde la pestaña.
    /// </summary>
    private static async Task<(string Program, string Work)> EnsureAsync(TaskContext context, bool updateTool = true)
    {
        var token = context.Token;
        if (!updateTool && Saved() is { } kept)
        {
            if (!Authenticode.IsSignedBy(kept.File, Signer, out var keptProblem))
            {
                Log.Warning($"{kept.File} no tiene una firma válida de HP ({keptProblem}).");
                throw new InvalidOperationException(
                    "la copia guardada de HP Image Assistant no es válida; busca desde Actualizar › Drivers, que la descarga otra vez");
            }
            return await ExtractAsync(kept.File, context);
        }

        (string Version, Uri Url)? latest = null;
        try
        {
            context.Report("Buscando la última versión de HP Image Assistant…");
            latest = await LatestAsync(token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            Log.Debug($"No se ha podido leer la última versión de HP Image Assistant: {ex.Message}");
        }

        var saved = Saved();
        if (saved is { } found && !Authenticode.IsSignedBy(found.File, Signer, out var problem))
        {
            Log.Warning($"{found.File} no tiene una firma válida de HP ({problem}): se descarta y se descarga otra vez.");
            DeleteSaved();
            saved = null;
        }
        if (saved is null || (latest is { } newer && Version.Parse(newer.Version) > saved.Value.Version))
        {
            if (latest is not { } download)
            {
                throw new InvalidOperationException("no se ha podido averiguar en la web de HP cuál es la última versión de HP Image Assistant");
            }
            try
            {
                saved = (await DownloadAsync(download.Version, download.Url, context), Version.Parse(download.Version));
            }
            catch (Exception ex) when (saved is not null && !token.IsCancellationRequested)
            {
                // La nueva no ha llegado, pero la guardada sirve igual.
                Log.Warning($"No se ha podido descargar HP Image Assistant {download.Version} ({ex.Message.TrimEnd('.')}): se usa la {saved.Value.Version}, que ya estaba guardada.");
            }
        }
        return await ExtractAsync(saved.Value.File, context);
    }

    /// <summary>La SoftPaq de HPIA guardada en datos\descargas (hp-hpia-versión.exe) con la versión más alta, si hay.</summary>
    private static (string File, Version Version)? Saved()
    {
        try
        {
            MigrateOldFolder();
            if (!Directory.Exists(Folder)) return null;
            return Directory.EnumerateFiles(Folder, "hp-hpia-*.exe")
                .Select(file => (File: file, Match: HpiaLink().Match(Path.GetFileName(file))))
                .Where(f => f.Match.Success && Version.TryParse(f.Match.Groups["version"].Value, out _))
                .Select(f => (f.File, Version: Version.Parse(f.Match.Groups["version"].Value)))
                .OrderByDescending(f => f.Version)
                .Cast<(string, Version)?>()
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido mirar la carpeta de HP Image Assistant: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Copia la SoftPaq a una carpeta de trabajo protegida, comprueba allí su firma (para que no se pueda cambiar entre la
    /// comprobación y la ejecución), la descomprime en silencio (/s /e /f carpeta) y comprueba también la del programa.
    /// </summary>
    private static async Task<(string Program, string Work)> ExtractAsync(string softPaq, TaskContext context)
    {
        var work = OemDrivers.WorkFolder("hp-programa");
        try
        {
            var setup = Path.Combine(work, Path.GetFileName(softPaq));
            File.Copy(softPaq, setup);
            if (!Authenticode.IsSignedBy(setup, Signer, out var problem))
            {
                throw new InvalidOperationException($"HP Image Assistant no tiene una firma válida de HP ({problem}): borra {Path.GetFileName(softPaq)} de datos\\descargas para que se descargue otra vez");
            }

            context.Report("Preparando HP Image Assistant…");
            var extracted = Path.Combine(work, "HPIA");
            var code = await OemDrivers.RunAsync(setup, ["/s", "/e", "/f", extracted], context, TimeSpan.FromMinutes(10), cancellable: false);
            var program = Directory.Exists(extracted)
                ? Directory.EnumerateFiles(extracted, "HPImageAssistant.exe", SearchOption.AllDirectories).FirstOrDefault()
                : null;
            if (program is null) throw new InvalidOperationException($"no se ha podido descomprimir HP Image Assistant (código {code})");
            if (!Authenticode.IsSignedBy(program, Signer, out problem))
            {
                throw new InvalidOperationException($"HP Image Assistant no tiene una firma válida de HP ({problem}) y no se ha usado");
            }
            return (program, work);
        }
        catch
        {
            OemDrivers.TryDeleteFolder(work);
            throw;
        }
    }

    /// <summary>La versión más alta enlazada en la página de descargas de HPIA, y su enlace (solo si es de hp.com).</summary>
    private static async Task<(string Version, Uri Url)> LatestAsync(CancellationToken token)
    {
        var html = await Web.GetPageAsync(DownloadPage, token);
        var best = HpiaLink().Matches(html)
            .Select(m => (Version: m.Groups["version"].Value, Url: new Uri(new Uri(DownloadPage), m.Groups["url"].Value)))
            .Where(l => l.Url.Scheme == Uri.UriSchemeHttps && (l.Url.Host == "hp.com" || l.Url.Host.EndsWith(".hp.com", StringComparison.OrdinalIgnoreCase)))
            .Where(l => Version.TryParse(l.Version, out _))
            .OrderByDescending(l => Version.Parse(l.Version))
            .FirstOrDefault();
        if (best.Url is null) throw new InvalidOperationException("la página de HP Image Assistant no tiene el enlace de descarga");
        return best;
    }

    /// <summary>
    /// Descarga la SoftPaq de HPIA, comprueba su firma y la guarda en datos\descargas en lugar de la que hubiera. Devuelve
    /// dónde ha quedado.
    /// </summary>
    private static async Task<string> DownloadAsync(string version, Uri url, TaskContext context)
    {
        var token = context.Token;
        var work = OemDrivers.WorkFolder("hp-descarga");
        try
        {
            var setup = Path.Combine(work, $"hp-hpia-{version}.exe");
            Log.Info($"Descargando HP Image Assistant {version} de {url.Host}…");
            await Web.DownloadAsync(url.AbsoluteUri, setup, (done, total) =>
                context.Report($"Descargando HP Image Assistant {version} ({Megabytes(done)}{(total is { } t ? $" de {Megabytes(t)}" : "")})",
                    total is { } size && size > 0 ? 100.0 * done / size : null), token);

            if (!Authenticode.IsSignedBy(setup, Signer, out var problem))
            {
                throw new InvalidOperationException($"la descarga de HP Image Assistant no tiene una firma válida de HP ({problem}) y se ha descartado");
            }

            DeleteSaved();
            Directory.CreateDirectory(Folder);
            var saved = Path.Combine(Folder, Path.GetFileName(setup));
            File.Copy(setup, saved, overwrite: true);
            Log.Success($"HP Image Assistant {version} guardado en {saved}.");
            return saved;
        }
        finally
        {
            OemDrivers.TryDeleteFolder(work);
        }
    }

    /// <summary>Borra las SoftPaq de HPIA guardadas.</summary>
    private static void DeleteSaved()
    {
        if (!Directory.Exists(Folder)) return;
        foreach (var file in Directory.EnumerateFiles(Folder, "hp-hpia-*.exe"))
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"No se ha podido borrar {file}: {ex.Message}");
            }
        }
    }

    /// <summary>Antes se guardaba en datos\descargas\HPIA: la SoftPaq sale de ahí y la carpeta se borra.</summary>
    internal static void MigrateOldFolder()
    {
        if (!Directory.Exists(OldFolder)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(OldFolder, "hp-hpia-*.exe"))
            {
                File.Move(file, Path.Combine(Folder, Path.GetFileName(file)), overwrite: true);
            }
            Directory.Delete(OldFolder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido sacar HP Image Assistant de {OldFolder}: {ex.Message}");
        }
    }

    /// <summary>Copia al registro el informe que no se ha podido leer (sus archivos de texto) y lo borra. Devuelve si se ha copiado algo.</summary>
    private static bool KeepReport(string report)
    {
        try
        {
            var kept = false;
            foreach (var file in Directory.EnumerateFiles(report, "*", SearchOption.AllDirectories)
                         .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".json" or ".xml" or ".txt" or ".log"))
            {
                kept |= Log.AddToolLog($"Informe de HP Image Assistant: {Path.GetRelativePath(report, file)}", file);
            }
            return kept;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido copiar el informe de HP Image Assistant al registro: {ex.Message}");
            return false;
        }
        finally
        {
            OemDrivers.TryDeleteFolder(report);
        }
    }

    // ---- Códigos de salida (guía de usuario de HPIA, «Return codes») ----

    private static Exception Failure(int code) => code switch
    {
        4096 => new OemUnsupportedException(
            "HP Image Assistant no tiene este modelo en su lista: es para los HP profesionales. Para este equipo, instala " +
            "HP Support Assistant desde Apps › Drivers y hardware."),
        9527 => new InvalidOperationException("HP Image Assistant necesita que Overhaul se ejecute como administrador"),
        4097 => new InvalidOperationException("HP Image Assistant no ha entendido la orden (código 4097): borra los hp-hpia-*.exe de datos\\descargas para que se descargue otra vez"),
        4098 => new InvalidOperationException("HP Image Assistant no llega a internet (código 4098)"),
        4099 => new InvalidOperationException("HP ya no tiene alguna de las SoftPaq de la lista (código 4099): busca otra vez"),
        4102 => new InvalidOperationException("Windows no tiene activado TLS 1.2, que HP necesita para conectarse (código 4102)"),
        4103 => new InvalidOperationException("no se ha podido conectar con HP (código 4103): revisa la conexión"),
        4104 => new InvalidOperationException("HP no tiene la lista de drivers de este modelo para esta versión de Windows (código 4104)"),
        8199 => new InvalidOperationException("no se ha podido descargar alguna SoftPaq (código 8199): revisa la conexión"),
        8200 => new InvalidOperationException("no se ha podido descomprimir alguna SoftPaq (código 8200)"),
        >= 16384 and <= 16389 => new InvalidOperationException($"no se ha podido leer la lista de HP para este modelo (código {code})"),
        _ => new InvalidOperationException($"HP Image Assistant ha terminado con el código {code}"),
    };

    private static string Megabytes(long bytes) => (bytes / 1e6).ToString("0.0", MachineInfo.Spanish) + " MB";

    // https://hpia.hpcloud.hp.com/downloads/hpia/hp-hpia-5.3.7.exe (o un enlace relativo a la página)
    [GeneratedRegex(@"(?<url>[^""'\s<>=]*hp-hpia-(?<version>\d+(?:\.\d+)+)\.exe)", RegexOptions.IgnoreCase)]
    private static partial Regex HpiaLink();
}
