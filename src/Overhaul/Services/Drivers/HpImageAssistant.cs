using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Overhaul.Services.Updates;

namespace Overhaul.Services.Drivers;

/// <summary>
/// HP Image Assistant (HPIA), la herramienta de HP para los drivers, la BIOS y el firmware de sus equipos profesionales.
/// Es portátil: la primera vez se descarga de HP, se comprueba su firma y se guarda en datos\descargas\HPIA, desde donde sirve para
/// cualquier otro HP. Se maneja con su línea de comandos (guía de usuario de HPIA, capítulo 6):
/// - Buscar: /Operation:Analyze /Action:List /Silent /ReportFolder:… deja un informe con lo que recomienda.
/// - Instalar: /Action:Install /SPList:archivo instala solo las SoftPaq de la lista (una por línea, sin «sp»).
/// </summary>
internal sealed partial class HpImageAssistant : IOemTool
{
    private const string DownloadPage = "https://ftp.hp.com/pub/caps-softpaq/cmit/HPIA.html";
    private const string Signer = "HP Inc";
    // Sin «Accessories» (los accesorios conectados, como las bases), que HPIA tampoco incluye en «All».
    private const string Categories = "/Category:BIOS,Drivers,Firmware,Software";

    private static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es-ES");

    public string Name => "HP Image Assistant";

    public string Description =>
        "la herramienta oficial de HP para sus equipos profesionales: los drivers, la BIOS, el firmware y los programas de HP para este modelo";

    public string Intro =>
        "Pulsa «Buscar» para ver qué tiene HP para este equipo. La primera vez se descarga HP Image Assistant en la carpeta " +
        "de descargas de Overhaul (dentro de datos), y sirve para cualquier otro HP.";

    public bool ListsUpdates => true;
    public bool InstallsByKind => false;
    public IReadOnlyList<OemUpdate> Choices => [];

    private static string Folder => Path.Combine(AppPaths.Tools, "HPIA");
    private static string Program => Path.Combine(Folder, "HPImageAssistant.exe");

    public async Task<IReadOnlyList<OemUpdate>> ScanAsync(TaskContext context)
    {
        var program = await EnsureAsync(context);
        context.Report("HP Image Assistant está analizando el equipo… Puede tardar unos minutos.");
        return await AnalyzeAsync(program, context, cancellable: true);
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
                var copy = KeepReport(report);
                throw new InvalidOperationException("HP Image Assistant ha encontrado actualizaciones, pero su informe no se ha podido leer" +
                                                    (copy.Length > 0 ? $" (se ha guardado en {copy})" : ""));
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
        var program = await EnsureAsync(context);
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
                _ => OemDrivers.All(updates, UpdateItemState.Failed, Capitalize(Failure(code).Message)),
            };
        }
        finally
        {
            OemDrivers.TryDeleteFolder(work);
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

    // ---- Descargar HP Image Assistant ----

    /// <summary>
    /// El HPImageAssistant.exe de datos\descargas\HPIA. Si no está, o HP tiene una versión más nueva, se descarga. Si la web de HP no
    /// responde, vale la que haya.
    /// </summary>
    private static async Task<string> EnsureAsync(TaskContext context)
    {
        var token = context.Token;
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

        var current = File.Exists(Program) ? InstalledVersion() : null;
        if (File.Exists(Program) && (latest is null || current is null || Version.Parse(latest.Value.Version) <= current))
        {
            return Program;
        }
        if (latest is not { } download)
        {
            throw new InvalidOperationException("no se ha podido averiguar en la web de HP cuál es la última versión de HP Image Assistant");
        }

        await DownloadAsync(download.Version, download.Url, context);
        return Program;
    }

    private static Version? InstalledVersion()
    {
        try
        {
            var text = FileVersionInfo.GetVersionInfo(Program).FileVersion ?? "";
            return Version.TryParse(VersionNumber().Match(text).Value, out var version) ? version : null;
        }
        catch (Exception)
        {
            return null;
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
    /// Descarga la SoftPaq de HPIA, comprueba su firma, la descomprime en silencio (/s /e /f carpeta) y sustituye la de
    /// datos\descargas\HPIA solo cuando la nueva está entera.
    /// </summary>
    private static async Task DownloadAsync(string version, Uri url, TaskContext context)
    {
        var token = context.Token;
        var work = OemDrivers.WorkFolder("hp-descarga");
        try
        {
            var setup = Path.Combine(work, Path.GetFileName(url.AbsolutePath));
            Log.Info($"Descargando HP Image Assistant {version} de {url.Host}…");
            await Web.DownloadAsync(url.AbsoluteUri, setup, (done, total) =>
                context.Report($"Descargando HP Image Assistant {version} ({Megabytes(done)}{(total is { } t ? $" de {Megabytes(t)}" : "")})",
                    total is { } size && size > 0 ? 100.0 * done / size : null), token);

            if (!Authenticode.IsSignedBy(setup, Signer, out var problem))
            {
                throw new InvalidOperationException($"la descarga de HP Image Assistant no tiene una firma válida de HP ({problem}) y se ha descartado");
            }

            context.Report("Descomprimiendo HP Image Assistant…");
            var extracted = Path.Combine(work, "HPIA");
            var code = await OemDrivers.RunAsync(setup, ["/s", "/e", "/f", extracted], context, TimeSpan.FromMinutes(10), cancellable: false);
            var program = Directory.Exists(extracted)
                ? Directory.EnumerateFiles(extracted, "HPImageAssistant.exe", SearchOption.AllDirectories).FirstOrDefault()
                : null;
            if (program is null) throw new InvalidOperationException($"no se ha podido descomprimir HP Image Assistant (código {code})");
            if (!Authenticode.IsSignedBy(program, Signer, out problem))
            {
                throw new InvalidOperationException($"HP Image Assistant no tiene una firma válida de HP ({problem}) y se ha descartado");
            }

            OemDrivers.TryDeleteFolder(Folder);
            CopyFolder(Path.GetDirectoryName(program)!, Folder);
            Log.Success($"HP Image Assistant {version} guardado en {Folder}.");
        }
        finally
        {
            OemDrivers.TryDeleteFolder(work);
        }
    }

    private static void CopyFolder(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }

    /// <summary>Copia el informe que no se ha podido leer a la carpeta de registros de este equipo. Devuelve dónde, o vacío.</summary>
    private static string KeepReport(string report)
    {
        try
        {
            var target = Path.Combine(AppPaths.Ensure(AppPaths.Logs), $"hpia-informe_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}");
            CopyFolder(report, target);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido guardar el informe de HP Image Assistant: {ex.Message}");
            return "";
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
        4097 => new InvalidOperationException("HP Image Assistant no ha entendido la orden (código 4097): borra la carpeta datos\\descargas\\HPIA para que se descargue otra vez"),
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

    private static string Capitalize(string text) => text.Length > 0 ? char.ToUpper(text[0], Spanish) + text[1..] : text;

    private static string Megabytes(long bytes) => (bytes / 1e6).ToString("0.0", Spanish) + " MB";

    // https://hpia.hpcloud.hp.com/downloads/hpia/hp-hpia-5.3.7.exe (o un enlace relativo a la página)
    [GeneratedRegex(@"(?<url>[^""'\s<>=]*hp-hpia-(?<version>\d+(?:\.\d+)+)\.exe)", RegexOptions.IgnoreCase)]
    private static partial Regex HpiaLink();

    [GeneratedRegex(@"\d+(?:\.\d+){1,3}")]
    private static partial Regex VersionNumber();
}
