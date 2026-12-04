using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Usb;

/// <summary>
/// Un idioma de Windows. Key es el nombre que usa Microsoft en su servicio de descargas («Spanish»); HashKey, el de su
/// tabla de huellas cuando no es el mismo («Chinese (Simplified)» frente a «Chinese Simplified»).
/// </summary>
public sealed record WindowsLanguage(string Key, string Name, string? HashKey = null, bool OnlyWindows10 = false)
{
    public string HashName => HashKey ?? Key;
    public override string ToString() => Name;
}

/// <summary>Una versión de Windows que se puede descargar.</summary>
public sealed record WindowsVersion(int Number, string Text)
{
    /// <summary>La página de descarga de Microsoft.</summary>
    public string Page => Number == 10 ? "windows10ISO" : "windows11";
    public override string ToString() => Text;
}

public enum LinuxDistroKind { Ubuntu, Mint, Fedora, Debian }

/// <summary>Una distribución de Linux que se puede descargar.</summary>
public sealed record LinuxDistro(LinuxDistroKind Kind, string Name, string Description)
{
    public override string ToString() => $"{Name}: {Description}";
}

/// <summary>Qué ISO hay que descargar: Windows (versión e idioma) y una distribución de Linux. null = esa no.</summary>
public sealed record IsoRequest(WindowsVersion? Windows, WindowsLanguage? Language, LinuxDistro? Linux)
{
    public bool IsEmpty => Windows is null && Linux is null;
}

/// <summary>Una ISO concreta, ya localizada: de dónde se descarga y la huella SHA-256 oficial con la que se comprueba.</summary>
public sealed record IsoFile(string Title, string FileName, string Url, string? Sha256, string Folder, string? Referer = null);

/// <summary>
/// Descarga la última ISO de Windows 10 u 11 (en el idioma elegido, del servicio de descargas de Microsoft) y de una
/// distribución de Linux (de su web oficial) a las carpetas ISOs\Windows e ISOs\Linux del USB, y comprueba su huella
/// SHA-256 oficial: si no coincide, el archivo se borra. Se descargan como .part y solo se renombran al acabar bien; si
/// se cortan o se cancelan, continúan donde se quedaron (en el momento o la próxima vez).
/// </summary>
public static partial class IsoDownloads
{
    private static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es-ES");

    /// <summary>
    /// Microsoft manda a la herramienta de creación de medios a quien entra desde Windows: con un navegador de Linux da
    /// la ISO directamente.
    /// </summary>
    private const string LinuxBrowser = "Mozilla/5.0 (X11; Linux x86_64; rv:140.0) Gecko/20100101 Firefox/140.0";

    private const long Fat32Limit = (4L << 30) - 1;

    public static IReadOnlyList<WindowsVersion> WindowsVersions { get; } =
    [
        new(11, "Windows 11"),
        new(10, "Windows 10 (sin soporte desde octubre de 2025)"),
    ];

    /// <summary>
    /// Los idiomas de la ISO de Windows, con el nombre que usa Microsoft y el nombre en español. Inglés (internacional)
    /// solo lo tiene Windows 10.
    /// </summary>
    public static IReadOnlyList<WindowsLanguage> WindowsLanguages { get; } = new WindowsLanguage[]
    {
        new("Spanish", "Español"), new("Spanish (Mexico)", "Español (México)"),
        new("English", "Inglés (Estados Unidos)"), new("English International", "Inglés (internacional)", OnlyWindows10: true),
        new("Arabic", "Árabe"), new("Bulgarian", "Búlgaro"), new("Czech", "Checo"), new("Danish", "Danés"),
        new("German", "Alemán"), new("Greek", "Griego"), new("Estonian", "Estonio"), new("Finnish", "Finés"),
        new("French", "Francés"), new("French Canadian", "Francés (Canadá)"), new("Hebrew", "Hebreo"),
        new("Croatian", "Croata"), new("Hungarian", "Húngaro"), new("Italian", "Italiano"), new("Japanese", "Japonés"),
        new("Korean", "Coreano"), new("Lithuanian", "Lituano"), new("Latvian", "Letón"), new("Norwegian", "Noruego"),
        new("Dutch", "Neerlandés"), new("Polish", "Polaco"), new("Portuguese", "Portugués"),
        new("Brazilian Portuguese", "Portugués (Brasil)"), new("Romanian", "Rumano"), new("Russian", "Ruso"),
        new("Slovak", "Eslovaco"), new("Slovenian", "Esloveno"), new("Serbian Latin", "Serbio (latino)"),
        new("Swedish", "Sueco"), new("Thai", "Tailandés"), new("Turkish", "Turco"), new("Ukrainian", "Ucraniano"),
        new("Chinese (Simplified)", "Chino (simplificado)", "Chinese Simplified"),
        new("Chinese (Traditional)", "Chino (tradicional)", "Chinese Traditional"),
    }.OrderBy(l => l.Name, StringComparer.Create(Spanish, ignoreCase: true)).ToList();

    private static readonly IReadOnlyList<WindowsLanguage> Windows11Languages = WindowsLanguages.Where(l => !l.OnlyWindows10).ToList();

    /// <summary>Los idiomas en los que Microsoft da esa versión de Windows (son los mismos objetos de WindowsLanguages).</summary>
    public static IReadOnlyList<WindowsLanguage> LanguagesFor(WindowsVersion version) => version.Number == 10 ? WindowsLanguages : Windows11Languages;

    public static WindowsLanguage DefaultLanguage => WindowsLanguages.First(l => l.Key == "Spanish");

    public static IReadOnlyList<LinuxDistro> LinuxDistros { get; } =
    [
        new(LinuxDistroKind.Ubuntu, "Ubuntu LTS", "la más usada, con 5 años de actualizaciones"),
        new(LinuxDistroKind.Mint, "Linux Mint", "la más parecida a Windows, ideal para empezar"),
        new(LinuxDistroKind.Fedora, "Fedora Workstation", "lo más nuevo, con actualizaciones cada 6 meses"),
        new(LinuxDistroKind.Debian, "Debian", "instalador mínimo, descarga el resto al instalar"),
    ];

    /// <summary>Busca las ISO pedidas y las descarga en ISOs\Windows e ISOs\Linux de root («E:\»).</summary>
    public static async Task DownloadAsync(IsoRequest request, string root, TaskContext context)
    {
        var token = context.Token;
        var failed = new List<string>();
        var isos = new List<IsoFile>();

        if (request.Windows is { } windows)
        {
            var language = request.Language ?? DefaultLanguage;
            var title = $"{windows.Text.Split(' ')[0]} {windows.Number} en {language.Name.ToLower(Spanish)}";
            context.Report($"Buscando la ISO de {title} en Microsoft…", null);
            try
            {
                isos.Add(await ResolveWindowsAsync(windows, language, title, token));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                var page = $"https://www.microsoft.com/es-es/software-download/{windows.Page}";
                Log.Warning($"Microsoft no ha dado el enlace de la ISO de {title}: {Reason(ex)}. Se abre su página para descargarla a mano.");
                Explorer.OpenUrl(page);
                failed.Add($"{title} (se ha abierto la página de Microsoft para descargarla a mano)");
            }
        }

        if (request.Linux is { } distro)
        {
            context.Report($"Buscando la última versión de {distro.Name}…", null);
            try
            {
                isos.Add(await ResolveLinuxAsync(distro, token));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                Log.Error($"No se ha podido localizar la ISO de {distro.Name}: {Reason(ex)}.");
                failed.Add(distro.Name);
            }
        }

        // Los tamaños, para comprobar antes de empezar que caben todas y repartir la barra según lo que pesa cada una (si
        // no se sabe, cuenta como 4 GB).
        var sizes = new List<long?>();
        foreach (var iso in isos) sizes.Add(await GetSizeAsync(iso, token));
        var missing = isos.Select((iso, i) => Remaining(iso, sizes[i], root)).Sum();
        var free = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;
        if (missing > free)
        {
            throw new InvalidOperationException($"Las ISO elegidas necesitan {UsbDisks.FormatSize(missing)} y en el USB solo quedan " +
                                                $"{UsbDisks.FormatSize(free)} libres. Libera espacio o elige menos.");
        }
        var weights = sizes.Select(s => (double)(s ?? 4L << 30)).ToList();
        var total = weights.Sum();
        var start = 0.0;

        for (var i = 0; i < isos.Count; i++)
        {
            var share = total > 0 ? 100 * weights[i] / total : 100;
            try
            {
                await DownloadOneAsync(isos[i], sizes[i], root, context, start, share);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                var kept = File.Exists(Path.Combine(root, "ISOs", isos[i].Folder, isos[i].FileName + ".part"));
                Log.Error($"No se ha podido descargar {isos[i].Title}: {Reason(ex)}." +
                          (kept ? " Lo descargado se queda en el USB: si la vuelves a pedir, continúa donde se quedó." : ""));
                failed.Add(isos[i].Title);
            }
            start += share;
        }

        if (failed.Count > 0)
        {
            throw new InvalidOperationException($"No se ha podido descargar: {string.Join("; ", failed)}.");
        }
    }

    // ---- Descarga ----

    /// <summary>Cuántos intentos se hacen de cada descarga: si se corta, se espera un poco y se continúa donde se quedó.</summary>
    private const int Attempts = 4;

    /// <summary>
    /// Descarga una ISO a su carpeta del USB como .part, comprueba la huella y la renombra. Si ya está (mismo nombre y
    /// tamaño), no se descarga otra vez. Si se corta, se reintenta; y si se cancela o falla, lo descargado se queda en el
    /// .part para continuar la próxima vez (solo se borra si la huella no coincide).
    /// </summary>
    private static async Task DownloadOneAsync(IsoFile iso, long? size, string root, TaskContext context, double start, double share)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "ISOs", iso.Folder)).FullName;
        var target = Path.Combine(folder, iso.FileName);
        var part = target + ".part";
        if (File.Exists(target) && size is { } known && new FileInfo(target).Length == known)
        {
            Log.Info($"{iso.Title}: {target} ya está descargada.");
            context.Report($"{iso.FileName} ya estaba en el USB", start + share);
            return;
        }
        // Un .part más grande que la ISO no es de esta versión.
        if (size is { } expectedSize && File.Exists(part) && new FileInfo(part).Length > expectedSize) TryDelete(part);

        var drive = new DriveInfo(Path.GetPathRoot(root)!);
        if (size is { } needed)
        {
            if (needed > Fat32Limit && drive.DriveFormat.StartsWith("FAT", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"{iso.FileName} ocupa {UsbDisks.FormatSize(needed)} y en FAT32 no caben archivos de más de 4 GB. Prepara el USB con exFAT");
            }
            var partial = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (needed > drive.AvailableFreeSpace + partial)
            {
                throw new InvalidOperationException($"{iso.FileName} ocupa {UsbDisks.FormatSize(needed)} y en el USB solo quedan {UsbDisks.FormatSize(drive.AvailableFreeSpace)} libres");
            }
        }

        var already = File.Exists(part) ? new FileInfo(part).Length : 0;
        Log.Info((already > 0 ? $"Continuando la descarga de {iso.Title} ({Gigabytes(already)} ya descargados)" : $"Descargando {iso.Title}") +
                 $": {iso.Url} → {target}{(size is { } s ? $" ({UsbDisks.FormatSize(s)})" : "")}.");
        context.Report($"Descargando {iso.FileName}…", start);

        void Downloading(long done, long? length)
        {
            var all = length ?? size;
            context.Report(all is { } t && t > 0
                    ? $"Descargando {iso.FileName}: {Gigabytes(done)} de {Gigabytes(t)}"
                    : $"Descargando {iso.FileName}: {Gigabytes(done)}",
                all is { } t2 && t2 > 0 ? start + share * Math.Min(1, (double)done / t2) : null);
        }

        void Verifying(long done, long length) =>
            context.Report($"Comprobando lo ya descargado de {iso.FileName}: {Gigabytes(done)} de {Gigabytes(length)}",
                size is { } t && t > 0 ? start + share * Math.Min(1, (double)done / t) : null);

        string hash;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                hash = await Web.DownloadResumableAsync(iso.Url, part, Downloading, Verifying, context.Token, iso.Referer);
                break;
            }
            catch (Exception ex) when (attempt < Attempts && IsTransient(ex) && !context.Token.IsCancellationRequested)
            {
                Log.Warning($"{iso.FileName}: se ha cortado la descarga ({Reason(ex)}); se continúa en 10 segundos (reintento {attempt} de {Attempts - 1}).");
                context.Report($"Se ha cortado la descarga de {iso.FileName}: se reintenta en unos segundos…", null);
                await Task.Delay(TimeSpan.FromSeconds(10), context.Token);
            }
            catch (OperationCanceledException) when (context.Token.IsCancellationRequested)
            {
                if (File.Exists(part))
                {
                    Log.Info($"{iso.FileName}: descarga cancelada. Lo descargado se queda en el USB ({part}) y la próxima vez continúa donde se quedó.");
                }
                throw;
            }
        }

        if (iso.Sha256 is { } expected)
        {
            if (!hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(part);
                throw new InvalidOperationException($"la huella SHA-256 de {iso.FileName} no coincide con la oficial (se ha borrado): puede que la descarga se haya estropeado. Vuelve a intentarlo");
            }
            Log.Info($"{iso.FileName}: huella SHA-256 correcta ({hash}).");
        }
        else
        {
            Log.Warning($"{iso.FileName}: no se ha encontrado la huella oficial para comprobarla (SHA-256 {hash}).");
        }

        File.Move(part, target, overwrite: true);
        Log.Success($"{iso.Title} descargada en {target}.");
    }

    /// <summary>Lo que falta por descargar de una ISO: nada si ya está, y si hay un .part, lo que le falta (0 si no se sabe).</summary>
    private static long Remaining(IsoFile iso, long? size, string root)
    {
        if (size is not { } total) return 0;
        var target = Path.Combine(root, "ISOs", iso.Folder, iso.FileName);
        if (File.Exists(target) && new FileInfo(target).Length == total) return 0;
        var part = new FileInfo(target + ".part");
        return part.Exists && part.Length <= total ? total - part.Length : total;
    }

    /// <summary>Si es un corte de la conexión (o un fallo del servidor) que merece reintentar.</summary>
    private static bool IsTransient(Exception ex) => ex switch
    {
        TimeoutException or HttpIOException => true,
        HttpRequestException { StatusCode: null } => true,
        HttpRequestException { StatusCode: { } code } => (int)code >= 500 || code is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests,
        IOException { InnerException: SocketException } => true,
        _ => false,
    };

    /// <summary>El tamaño de la ISO (con una petición HEAD), o null si el servidor no lo dice.</summary>
    private static async Task<long?> GetSizeAsync(IsoFile iso, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Head, iso.Url);
            if (iso.Referer is not null) request.Headers.Referrer = new Uri(iso.Referer);
            using var response = await Web.Client.SendAsync(request, timeout.Token);
            return response.IsSuccessStatusCode ? response.Content.Headers.ContentLength : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
        {
            return null;
        }
    }

    // ---- Windows ----

    /// <summary>
    /// Pide a Microsoft el enlace de la ISO de 64 bits, como hace su página de descarga: abre una sesión, pide los idiomas
    /// de la edición y el enlace del idioma elegido (que caduca en 24 horas). La huella sale de la tabla de su página en
    /// inglés.
    /// </summary>
    internal static async Task<IsoFile> ResolveWindowsAsync(WindowsVersion version, WindowsLanguage language, string title, CancellationToken token)
    {
        using var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), AutomaticDecompression = DecompressionMethods.All };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(LinuxBrowser);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("es-ES,es;q=0.9");

        var page = $"https://www.microsoft.com/es-es/software-download/{version.Page}";
        var edition = FindEdition(await client.GetStringAsync(page, token)) ?? (version.Number == 10 ? "2618" : "3813");
        Log.Debug($"{title}: edición {edition} en {page}.");

        // La sesión: Microsoft la da por buena después de estas tres peticiones.
        var session = Guid.NewGuid().ToString();
        const string instance = "560dc9f3-1aa5-4a2f-b63c-9e18f8d0e175";
        await client.GetStringAsync($"https://vlscppe.microsoft.com/tags?org_id=y6jn8c31&session_id={session}", token);
        var script = await client.GetStringAsync($"https://ov-df.microsoft.com/mdt.js?instanceId={instance}&PageId=si&session_id={session}", token);
        var w = WParameter().Match(script);
        var ticks = RticksParameter().Match(script);
        if (w.Success && ticks.Success)
        {
            await client.GetStringAsync($"https://ov-df.microsoft.com/?session_id={session}&CustomerId={instance}&PageId=si&w={w.Groups[1].Value}" +
                                        $"&mdt={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}&rticks={ticks.Groups[1].Value}", token);
        }
        else
        {
            Log.Debug("La respuesta de Microsoft no trae los datos de sesión esperados; se sigue igualmente.");
        }

        const string api = "https://www.microsoft.com/software-download-connector/api";
        const string profile = "606624d44113";
        using var skus = JsonDocument.Parse(await client.GetStringAsync(
            $"{api}/getskuinformationbyproductedition?profile={profile}&productEditionId={edition}&SKU=undefined&friendlyFileName=undefined&Locale=es-ES&sessionID={session}", token));
        ThrowIfError(skus.RootElement);
        var sku = skus.RootElement.GetProperty("Skus").EnumerateArray()
            .FirstOrDefault(s => s.TryGetProperty("Language", out var name) && name.GetString() == language.Key);
        if (sku.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"Microsoft no ofrece {version.Text.Split(' ')[0]} {version.Number} en {language.Name.ToLower(Spanish)}");
        }
        var skuId = sku.GetProperty("Id").ToString();

        using var linksRequest = new HttpRequestMessage(HttpMethod.Get,
            $"{api}/GetProductDownloadLinksBySku?profile={profile}&productEditionId=undefined&SKU={skuId}&friendlyFileName=undefined&Locale=es-ES&sessionID={session}");
        linksRequest.Headers.Referrer = new Uri($"https://www.microsoft.com/software-download/{version.Page}");
        using var linksResponse = await client.SendAsync(linksRequest, token);
        linksResponse.EnsureSuccessStatusCode();
        using var links = JsonDocument.Parse(await linksResponse.Content.ReadAsStringAsync(token));
        ThrowIfError(links.RootElement);
        // DownloadType: 0 = 32 bits, 1 = 64 bits, 2 = ARM64.
        var url = links.RootElement.GetProperty("ProductDownloadOptions").EnumerateArray()
            .Where(o => o.TryGetProperty("DownloadType", out var type) && type.ValueKind == JsonValueKind.Number && type.GetInt32() == 1)
            .Select(o => o.GetProperty("Uri").GetString())
            .FirstOrDefault(u => u is not null)
            ?? throw new InvalidOperationException("Microsoft no ha devuelto el enlace de la ISO de 64 bits");

        var hash = await FindWindowsHashAsync(client, version, language, token);
        var fileName = SafeName(Path.GetFileName(new Uri(url).AbsolutePath), $"Windows{version.Number}_{language.Key}_x64.iso");
        return new IsoFile(title, fileName, url, hash, "Windows");
    }

    /// <summary>La edición «ISO con varias ediciones» de la página de descarga (la de x64, no la de ARM64).</summary>
    private static string? FindEdition(string html)
    {
        var options = EditionOption().Matches(html).Select(m => (Id: m.Groups[1].Value, Text: m.Groups[2].Value)).ToList();
        return options.FirstOrDefault(o => !o.Text.Contains("Arm", StringComparison.OrdinalIgnoreCase)).Id ?? options.FirstOrDefault().Id;
    }

    /// <summary>La huella de la tabla de la página en inglés («Spanish 64-bit | hash»), o null si no aparece.</summary>
    private static async Task<string?> FindWindowsHashAsync(HttpClient client, WindowsVersion version, WindowsLanguage language, CancellationToken token)
    {
        try
        {
            var html = await client.GetStringAsync($"https://www.microsoft.com/en-us/software-download/{version.Page}", token);
            var match = Regex.Match(html, $@"<td>\s*{Regex.Escape(language.HashName)} 64-bit\s*</td>\s*<td>\s*([0-9A-Fa-f]{{64}})\s*</td>");
            return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
        }
        catch (HttpRequestException ex)
        {
            Log.Debug($"No se ha podido leer la tabla de huellas de Microsoft: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Los errores que devuelve el servicio de Microsoft. El tipo 9 es el bloqueo 715-123130, y «Sentinel… rejected» su
    /// filtro de peticiones: los dos saltan con VPN o tras muchas descargas seguidas, y se pasan al rato.
    /// </summary>
    private static void ThrowIfError(JsonElement root)
    {
        if (!root.TryGetProperty("Errors", out var errors) || errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() == 0) return;
        var error = errors[0];
        var type = error.TryGetProperty("Type", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : 0;
        var message = (error.TryGetProperty("Value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null) ?? "";
        Log.Debug($"Error del servicio de descargas de Microsoft: tipo {type}, «{message}».");
        var blocked = type == 9 || message.Contains("715-123130", StringComparison.Ordinal) || message.Contains("Sentinel", StringComparison.OrdinalIgnoreCase);
        throw new InvalidOperationException(blocked
            ? "Microsoft ha frenado las descargas desde esta conexión por ahora (pasa con VPN o tras muchas peticiones seguidas; se quita al rato)"
            : $"Microsoft ha respondido con un error ({(message.Length > 0 ? message : $"tipo {type}")})");
    }

    // ---- Linux ----

    internal static Task<IsoFile> ResolveLinuxAsync(LinuxDistro distro, CancellationToken token) => distro.Kind switch
    {
        LinuxDistroKind.Ubuntu => ResolveUbuntuAsync(token),
        LinuxDistroKind.Mint => ResolveMintAsync(token),
        LinuxDistroKind.Fedora => ResolveFedoraAsync(token),
        _ => ResolveDebianAsync(token),
    };

    /// <summary>Ubuntu: la última LTS con soporte (según changelogs.ubuntu.com) y su ISO de escritorio de releases.ubuntu.com.</summary>
    private static async Task<IsoFile> ResolveUbuntuAsync(CancellationToken token)
    {
        var meta = await Web.GetStringAsync("https://changelogs.ubuntu.com/meta-release-lts", token);
        var series = Regex.Split(meta.Replace("\r", ""), @"\n\s*\n")
            .Where(block => Regex.IsMatch(block, @"^Supported:\s*1\s*$", RegexOptions.Multiline))
            .Select(block => Regex.Match(block, @"^Version:\s*(\d+\.\d+)", RegexOptions.Multiline))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value)
            .LastOrDefault() ?? throw new InvalidOperationException("no se ha encontrado la última versión LTS de Ubuntu");

        var folder = $"https://releases.ubuntu.com/{series}/";
        var (file, hash) = Newest(await Web.GetStringAsync(folder + "SHA256SUMS", token), @"ubuntu-([\d.]+)-desktop-amd64\.iso")
                           ?? throw new InvalidOperationException($"no se ha encontrado la ISO de escritorio de Ubuntu {series}");
        return new IsoFile($"Ubuntu {VersionIn(file)} LTS", file, folder + file, hash, "Linux");
    }

    /// <summary>Linux Mint Cinnamon: la versión más alta de la carpeta stable del espejo de kernel.org (espejo oficial de Mint).</summary>
    private static async Task<IsoFile> ResolveMintAsync(CancellationToken token)
    {
        const string mirror = "https://mirrors.edge.kernel.org/linuxmint/stable/";
        var index = await Web.GetStringAsync(mirror, token);
        var version = Regex.Matches(index, @"href=""(\d+(?:\.\d+)?)/""")
            .Select(m => m.Groups[1].Value)
            .OrderByDescending(ParseVersion)
            .FirstOrDefault() ?? throw new InvalidOperationException("no se ha encontrado ninguna versión de Linux Mint");

        var folder = $"{mirror}{version}/";
        var (file, hash) = Newest(await Web.GetStringAsync(folder + "sha256sum.txt", token), $@"linuxmint-({Regex.Escape(version)})-cinnamon-64bit\.iso")
                           ?? throw new InvalidOperationException($"no se ha encontrado la ISO de Linux Mint {version} Cinnamon");
        return new IsoFile($"Linux Mint {version} Cinnamon", file, folder + file, hash, "Linux");
    }

    /// <summary>Fedora Workstation: la última versión estable de releases.json de fedoraproject.org, que trae la huella.</summary>
    private static async Task<IsoFile> ResolveFedoraAsync(CancellationToken token)
    {
        using var json = JsonDocument.Parse(await Web.GetStringAsync("https://fedoraproject.org/releases.json", token));
        var release = json.RootElement.EnumerateArray()
            .Select(r => (Version: Text(r, "version"), Variant: Text(r, "variant"), Arch: Text(r, "arch"), Link: Text(r, "link"), Hash: Text(r, "sha256")))
            .Where(r => r.Variant == "Workstation" && r.Arch == "x86_64" && r.Link.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) &&
                        Regex.IsMatch(r.Version, @"^\d+$") && r.Hash.Length == 64)
            .OrderByDescending(r => int.Parse(r.Version, CultureInfo.InvariantCulture))
            .FirstOrDefault();
        if (release.Link is null) throw new InvalidOperationException("no se ha encontrado la ISO de Fedora Workstation");
        var file = Path.GetFileName(new Uri(release.Link).AbsolutePath);
        return new IsoFile($"Fedora Workstation {release.Version}", file, release.Link, release.Hash.ToLowerInvariant(), "Linux");
    }

    /// <summary>Debian: el instalador por red (netinst) de la versión estable actual en cdimage.debian.org.</summary>
    private static async Task<IsoFile> ResolveDebianAsync(CancellationToken token)
    {
        const string folder = "https://cdimage.debian.org/debian-cd/current/amd64/iso-cd/";
        var (file, hash) = Newest(await Web.GetStringAsync(folder + "SHA256SUMS", token), @"debian-([\d.]+)-amd64-netinst\.iso")
                           ?? throw new InvalidOperationException("no se ha encontrado la ISO netinst de Debian");
        return new IsoFile($"Debian {VersionIn(file)} (netinst)", file, folder + file, hash, "Linux");
    }

    /// <summary>
    /// En un archivo de huellas («hash  archivo» o «hash *archivo»), el archivo con la versión más alta cuyo nombre entero
    /// cumple el patrón (el primer grupo es la versión).
    /// </summary>
    private static (string File, string Hash)? Newest(string sums, string pattern)
    {
        var name = new Regex($"^{pattern}$", RegexOptions.IgnoreCase);
        var best = sums.Split('\n')
            .Select(line => Regex.Match(line.Trim(), @"^([0-9A-Fa-f]{64})\s+\*?(\S+)$"))
            .Where(m => m.Success)
            .Select(m => (Hash: m.Groups[1].Value.ToLowerInvariant(), File: m.Groups[2].Value, Name: name.Match(m.Groups[2].Value)))
            .Where(x => x.Name.Success)
            .OrderByDescending(x => ParseVersion(x.Name.Groups[1].Value))
            .FirstOrDefault();
        return best.File is null ? null : (best.File, best.Hash);
    }

    // ---- Utilidades ----

    private static Version ParseVersion(string text)
    {
        var parts = text.Split('.', StringSplitOptions.RemoveEmptyEntries).Select(p => int.TryParse(p, out var n) ? n : 0).Take(4).ToList();
        while (parts.Count < 2) parts.Add(0);
        return parts.Count switch
        {
            2 => new Version(parts[0], parts[1]),
            3 => new Version(parts[0], parts[1], parts[2]),
            _ => new Version(parts[0], parts[1], parts[2], parts[3]),
        };
    }

    private static string VersionIn(string file) => Regex.Match(file, @"\d+(?:\.\d+)+").Value;

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    /// <summary>Un nombre de archivo seguro (sin rutas ni caracteres prohibidos) que acaba en .iso.</summary>
    private static string SafeName(string name, string fallback)
    {
        name = Uri.UnescapeDataString(name);
        return name.Length > 4 && name.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            ? name
            : fallback;
    }

    private static string Gigabytes(long bytes) => (bytes / 1e9).ToString("0.0", Spanish) + " GB";

    private static string Reason(Exception ex) => ex switch
    {
        TaskCanceledException => "el servidor no ha respondido a tiempo",
        HttpRequestException { StatusCode: { } code } => $"el servidor ha respondido {(int)code}",
        HttpRequestException => "no se ha podido conectar",
        HttpIOException or IOException { InnerException: SocketException } => "se ha cortado la conexión",
        _ => ex.Message,
    };

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug($"No se ha podido borrar {path}: {ex.Message}"); }
    }

    [GeneratedRegex(@"[?&]w=([A-F0-9]+)")]
    private static partial Regex WParameter();

    [GeneratedRegex(@"rticks\=""\+?(\d+)")]
    private static partial Regex RticksParameter();

    [GeneratedRegex(@"<option\s+value=""(\d+)""[^>]*>([^<]*)</option>")]
    private static partial Regex EditionOption();
}
