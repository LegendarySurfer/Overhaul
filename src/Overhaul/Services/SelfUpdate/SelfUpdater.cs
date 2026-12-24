using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using Overhaul.Services.Usb;

namespace Overhaul.Services.SelfUpdate;

/// <summary>
/// Una versión de Overhaul publicada en GitHub, con su programa y la firma del programa: la de sus notas (Signature, en
/// base64) o, si no la llevan, la del archivo Overhaul.exe.sig (SignatureUrl). Notes va sin la línea de la firma.
/// </summary>
public sealed record AppRelease(string Version, string Notes, DateTime? Published, Uri Page, Uri ExeUrl, long ExeSize, Uri? SignatureUrl,
    string? Signature = null);

/// <summary>
/// Overhaul se actualiza a sí mismo desde las versiones («releases») de su repositorio de GitHub. Cada versión trae
/// Overhaul.exe y la firma del exe con la clave privada de quien publica Overhaul (ECDSA P-256 sobre SHA-256; ver
/// Publicar.ps1), en una línea al final de sus notas («Firma de Overhaul.exe: `…`»). Las publicadas hasta la 0.3 la traen
/// en un archivo aparte, Overhaul.exe.sig, que se sigue subiendo mientras haya Overhaul de antes, que solo saben leer ese.
/// Overhaul solo instala un exe cuya firma cuadra con la clave pública que lleva dentro y cuya versión es la anunciada: ni
/// una descarga dañada ni un exe cambiado en GitHub llegan a instalarse.
/// <para>
/// Un exe en marcha no se puede sobrescribir, así que el cambio lo hace el nuevo: Overhaul descarga Overhaul.nuevo.exe junto
/// a sí mismo, lo abre en modo instalador y se cierra. El instalador espera a que se cierre, aparta el exe viejo como
/// Overhaul.anterior.exe, se copia en su lugar y abre la versión nueva, que borra los dos sobrantes. Si algo falla, vuelve a
/// poner el viejo y lo abre avisando. La carpeta datos (ajustes, equipos y descargas) no se toca.
/// </para>
/// </summary>
public static partial class SelfUpdater
{
    public const string Repository = "LegendarySurfer/Overhaul";
    public const string ReleasesPage = $"https://github.com/{Repository}/releases";
    private const string ExeAsset = "Overhaul.exe";
    private const string SignatureAsset = "Overhaul.exe.sig";

    // Los argumentos entre versiones: la versión vieja abre la nueva con InstallArgument y la nueva lo entiende. Las
    // versiones ya publicadas los usan así: no cambiarlos (tampoco OverhaulProcess.WaitArgument).
    private const string InstallArgument = "--instalar-actualizacion";
    private const string UpdatedArgument = "--actualizado";
    private const string FailedArgument = "--actualizacion-fallida";

    private const string NewSuffix = ".nuevo.exe";
    private const string PreviousSuffix = ".anterior.exe";

    /// <summary>Lo que se deja libre de más en la unidad de Overhaul al descargar.</summary>
    private const long SpareSpace = 20_000_000;

    // Mientras se descarga e instala una versión, la limpieza de restos no toca nada (borraría la descarga).
    private static readonly Lock Sync = new();
    private static bool _updating;

    /// <summary>Si esta sesión es la primera de una versión recién instalada, la versión de antes (si no, null).</summary>
    public static string? UpdatedFrom { get; private set; }

    /// <summary>Si se intentó instalar una versión y no se pudo, por qué (si no, null).</summary>
    public static string? FailedUpdate { get; private set; }

    private static string ExePath => Environment.ProcessPath is { Length: > 0 } path ? path : Path.Combine(AppPaths.Root, ExeAsset);

    private static string Sibling(string exe, string suffix) =>
        Path.Combine(Path.GetDirectoryName(exe)!, Path.GetFileNameWithoutExtension(exe) + suffix);

    // ---- Buscar la última versión ----

    /// <summary>
    /// La última versión publicada (null si todavía no hay ninguna). Si GitHub limita su API, se mira la página de la última
    /// versión, que no trae las notas.
    /// </summary>
    public static async Task<AppRelease?> LatestAsync(CancellationToken token)
    {
        if (await GitHubReleases.LatestAsync(Repository, token, TestOrigin()) is not { } release) return null;
        var version = VersionOfTag(release.Tag) ?? throw new IOException($"La última versión de GitHub («{release.Tag}») no tiene un número de versión válido.");
        return release.Json is { } json ? Parse(json, release.Tag, version) : await FromPageAsync(release, version, token);
    }

    private static string? TestOrigin()
    {
#if DEBUG
        // Para probar el actualizador sin publicar nada: la dirección de un release.json servido en local.
        if (Environment.GetEnvironmentVariable("OVERHAUL_ACTUALIZACION_ORIGEN") is { Length: > 0 } origin) return origin;
#endif
        return null;
    }

    private static AppRelease Parse(JsonElement release, string tag, string version)
    {
        Uri? exe = null, signature = null;
        long size = 0;
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString();
            var url = Uri.TryCreate(asset.GetProperty("browser_download_url").GetString(), UriKind.Absolute, out var u) && IsGitHub(u) ? u : null;
            if (string.Equals(name, ExeAsset, StringComparison.OrdinalIgnoreCase))
            {
                exe = url;
                size = asset.GetProperty("size").GetInt64();
            }
            else if (string.Equals(name, SignatureAsset, StringComparison.OrdinalIgnoreCase))
            {
                signature = url;
            }
        }
        var notes = release.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
        var inNotes = SignatureIn(NotesSignature(), notes, version);
        if (exe is null) throw new IOException($"La versión {version} de GitHub no trae {ExeAsset}.");
        if (signature is null && inNotes is null) throw new IOException($"La versión {version} de GitHub no trae la firma de {ExeAsset}.");
        DateTime? published = release.TryGetProperty("published_at", out var date) && date.TryGetDateTime(out var d) ? d.ToLocalTime() : null;
        var page = Uri.TryCreate(release.TryGetProperty("html_url", out var html) ? html.GetString() : null, UriKind.Absolute, out var p) && IsGitHub(p)
            ? p
            : new Uri($"{ReleasesPage}/tag/{Uri.EscapeDataString(tag)}");
        return new AppRelease(version, WithoutSignature(notes), published, page, exe, size, signature, inNotes);
    }

    /// <summary>
    /// Sin la API solo se sabe la etiqueta: las descargas están en su dirección de siempre, y la firma se lee de la página de
    /// la versión, donde salen sus notas. Si no está ahí (las de antes), se queda la del Overhaul.exe.sig.
    /// </summary>
    private static async Task<AppRelease> FromPageAsync(GitHubRelease release, string version, CancellationToken token)
    {
        var exe = new Uri(release.DownloadUrl(ExeAsset));
        var size = await Web.GetSizeAsync(exe.AbsoluteUri, token)
                   ?? throw new IOException($"La versión {version} de GitHub no trae {ExeAsset}.");
        string? signature = null;
        try
        {
            signature = SignatureIn(PageSignature(), await Web.GetStringAsync(release.Page!.AbsoluteUri, token), version);
        }
        catch (Exception ex) when (IsNetworkFailure(ex, token))
        {
            // Al instalar se vuelve a probar (SignaturesAsync).
            Log.Debug($"No se ha podido leer la página de la versión {version}: {ex.Message}");
        }
        return new AppRelease(version, "", null, release.Page!, exe, size, new Uri(release.DownloadUrl(SignatureAsset)), signature);
    }

    /// <summary>Un fallo al pedir algo a GitHub (sin conexión, tiempo agotado, error del servidor), no una cancelación.</summary>
    private static bool IsNetworkFailure(Exception ex, CancellationToken token) =>
        ex is HttpRequestException or IOException || ex is TaskCanceledException && !token.IsCancellationRequested;

    /// <summary>La firma de la última línea de firma del texto (en base64), o null si no la hay o no es base64.</summary>
    private static string? SignatureIn(Regex pattern, string text, string version)
    {
        var matches = pattern.Matches(text);
        if (matches.Count == 0) return null;
        var signature = matches[^1].Groups["firma"].Value;
        if (Convert.TryFromBase64String(signature, new byte[signature.Length], out _)) return signature;
        Log.Debug($"La firma de las notas de la versión {version} no es base64: se usa la de {SignatureAsset}, si la hay.");
        return null;
    }

    /// <summary>Las notas sin la línea de la firma ni la raya que la separa del resto.</summary>
    public static string WithoutSignature(string notes)
    {
        if (!NotesSignature().IsMatch(notes)) return notes.Trim();
        var text = NotesSignature().Replace(notes, "").TrimEnd();
        if (text.EndsWith("---", StringComparison.Ordinal)) text = text[..^3].TrimEnd();
        return text.Trim();
    }

    private static bool IsGitHub(Uri url)
    {
#if DEBUG
        if (url.IsLoopback && Environment.GetEnvironmentVariable("OVERHAUL_ACTUALIZACION_ORIGEN") is { Length: > 0 }) return true;
#endif
        return url.Scheme == Uri.UriSchemeHttps && url.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>«v0.2.0» → «0.2.0». Las de prueba («v0.2.0-beta») no cuentan.</summary>
    public static string? VersionOfTag(string tag) => TagVersion().Match(tag.Trim()) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>Si version es más nueva que la de este Overhaul.</summary>
    public static bool IsNewer(string version) => Compare(version, AppInfo.Version) > 0;

    public static int Compare(string a, string b)
    {
        var left = a.Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        var right = b.Split('.').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        for (var i = 0; i < Math.Max(left.Length, right.Length); i++)
        {
            var difference = (i < left.Length ? left[i] : 0).CompareTo(i < right.Length ? right[i] : 0);
            if (difference != 0) return difference;
        }
        return 0;
    }

    // ---- Si este Overhaul se puede actualizar ----

    /// <summary>Por qué este Overhaul no se puede actualizar solo (null si se puede).</summary>
    public static string? CannotUpdateReason()
    {
        if (TemporaryCopy.IsRunningFromIt)
        {
            return "Este Overhaul es una copia temporal para preparar el USB del que viene: actualízalo cuando vuelvas a abrirlo desde ese USB.";
        }
        if (!AppPaths.IsSingleFile)
        {
            return "Solo se actualiza el Overhaul publicado (un único Overhaul.exe), no el que se ejecuta desde Visual Studio.";
        }
        return null;
    }

    // ---- Descargar, comprobar e instalar ----

    /// <summary>
    /// Descarga la versión junto a Overhaul y comprueba su firma y su versión. Devuelve la ruta del exe descargado, listo
    /// para Install. Si algo falla, no deja nada descargado.
    /// </summary>
    public static async Task<string> DownloadAsync(AppRelease release, TaskContext context)
    {
        var token = context.Token;
        if (CannotUpdateReason() is { } reason) throw new InvalidOperationException(reason);
        var exe = ExePath;
        var folder = Path.GetDirectoryName(exe)!;
        var downloaded = Sibling(exe, NewSuffix);
        var partial = downloaded + ".part";

        lock (Sync) _updating = true;
        try
        {
            context.Report("Comprobando la carpeta de Overhaul…");
            CheckWritable(folder);
            // Hace falta sitio para la descarga y, al instalar, para la copia que sustituye al exe actual.
            var needed = 2 * release.ExeSize + SpareSpace;
            if (new DriveInfo(folder).AvailableFreeSpace is var free && free < needed)
            {
                throw new IOException($"No hay sitio en {Path.GetPathRoot(folder)}: hacen falta {ByteSize.Amount(needed)} libres y hay {ByteSize.Amount(free)}.");
            }

            // Antes de descargar el exe, que haya al menos una firma con la que comprobarlo. Las demás se piden si esa no cuadra.
            var problems = new List<string>();
            await using var signatures = SignaturesAsync(release, context, problems).GetAsyncEnumerator(token);
            if (!await signatures.MoveNextAsync()) throw new IOException(NoSignature(release, problems));

            context.Report($"Descargando Overhaul {release.Version}…", 0);
            Delete(partial);
            await Web.DownloadAsync(release.ExeUrl.AbsoluteUri, partial, (done, total) =>
            {
                var size = total ?? release.ExeSize;
                context.Report($"Descargando Overhaul {release.Version}… {ByteSize.Amount(done)}{(size > 0 ? $" de {ByteSize.Amount(size)}" : "")}",
                    size > 0 ? 95.0 * done / size : null);
            }, token);

            context.Report("Comprobando la firma…", 95);
            await CheckAsync(partial, release, signatures, problems, token);
            File.Move(partial, downloaded, overwrite: true);
            context.Report("Descarga comprobada.", 100);
            Log.Success($"Overhaul {release.Version} descargado y comprobado (firma correcta).");
            return downloaded;
        }
        catch
        {
            Delete(partial);
            Delete(downloaded);
            lock (Sync) _updating = false;
            throw;
        }
    }

    /// <summary>Una firma con la que comprobar el exe y de dónde sale («sus notas», «Overhaul.exe.sig»…).</summary>
    private readonly record struct ReleaseSignature(string Where, byte[] Bytes);

    /// <summary>
    /// Las firmas con las que se puede comprobar el exe, por orden: la de sus notas (o la que se leyó en su página al
    /// buscar), la del Overhaul.exe.sig y la de la página de la versión, que se vuelve a leer por si al buscar no se pudo o
    /// las notas se han corregido después. Se piden según hacen falta y vale cualquiera que cuadre: todas se comprueban con
    /// la clave pública que Overhaul lleva dentro. Lo que no se ha podido leer queda en problems, para explicarlo.
    /// </summary>
    private static async IAsyncEnumerable<ReleaseSignature> SignaturesAsync(AppRelease release, TaskContext context, List<string> problems,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (Candidate(release.Signature, "sus notas", seen, problems) is { } inNotes) yield return inNotes;

        if (release.SignatureUrl is { } url)
        {
            context.Report($"Descargando la firma de la versión {release.Version}…");
            string? file = null;
            try
            {
                file = await Web.GetStringAsync(url.AbsoluteUri, token);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Las publicadas con Publicar.ps1 -SinSig no lo traen: la firma va solo en las notas.
            }
            catch (Exception ex) when (IsNetworkFailure(ex, token))
            {
                problems.Add($"no se ha podido descargar {SignatureAsset} ({ex.Message})");
            }
            if (Candidate(file, SignatureAsset, seen, problems) is { } inFile) yield return inFile;
        }

        context.Report($"Buscando la firma en la página de la versión {release.Version}…");
        string? onPage = null;
        try
        {
            onPage = SignatureIn(PageSignature(), await Web.GetStringAsync(release.Page.AbsoluteUri, token), release.Version);
        }
        catch (Exception ex) when (IsNetworkFailure(ex, token))
        {
            problems.Add($"no se ha podido leer la página de la versión ({ex.Message})");
        }
        if (Candidate(onPage, "la página de la versión", seen, problems) is { } inPage) yield return inPage;
    }

    /// <summary>La firma en bytes, o null si no hay, no es base64 (se apunta en problems) o ya se ha probado.</summary>
    private static ReleaseSignature? Candidate(string? text, string where, HashSet<string> seen, List<string> problems)
    {
        if (text is null) return null;
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(text.Trim());
        }
        catch (FormatException)
        {
            problems.Add($"la firma de {where} no tiene un formato válido");
            return null;
        }
        return seen.Add(Convert.ToBase64String(bytes)) ? new ReleaseSignature(where, bytes) : null;
    }

    private static string NoSignature(AppRelease release, List<string> problems) => problems.Count == 0
        ? $"La versión {release.Version} de GitHub no trae la firma de {ExeAsset}: no se instala."
        : $"No se ha podido conseguir la firma de la versión {release.Version} de GitHub: {Joined(problems)}. No se instala; vuelve a probar en un rato.";

    /// <summary>«a», «a y b», «a, b y c».</summary>
    private static string Joined(IReadOnlyList<string> items) =>
        items.Count <= 1 ? string.Concat(items) : $"{string.Join(", ", items.Take(items.Count - 1))} y {items[^1]}";

    /// <summary>
    /// Que lo descargado esté entero, firmado con la clave de Overhaul y sea la versión anunciada. Prueba las firmas por
    /// orden (la primera ya está pedida) hasta que una cuadre.
    /// </summary>
    private static async Task CheckAsync(string path, AppRelease release, IAsyncEnumerator<ReleaseSignature> signatures, List<string> problems,
        CancellationToken token)
    {
        var length = new FileInfo(path).Length;
        if (release.ExeSize > 0 && length != release.ExeSize)
        {
            throw new IOException($"La descarga no está completa ({ByteSize.Amount(length)} de {ByteSize.Amount(release.ExeSize)}).");
        }
        var tried = new List<string>();
        while (true)
        {
            var signature = signatures.Current;
            tried.Add($"la de {signature.Where}");
            if (await Task.Run(() => Verifies(path, signature.Bytes), token)) break;
            Log.Warning($"La firma de {signature.Where} no cuadra con Overhaul {release.Version} descargado: se prueba otra, si la hay.");
            if (!await signatures.MoveNextAsync())
            {
                throw new CryptographicException($"La firma de Overhaul {release.Version} no es válida (se ha comprobado con {Joined(tried)}): " +
                                                 "el archivo no es el que se publicó. No se instala." +
                                                 (problems.Count > 0 ? $" Además, {Joined(problems)}." : ""));
            }
        }
        CheckVersion(path, release);
    }

    /// <summary>Si la firma es la de ese archivo con la clave de Overhaul.</summary>
    private static bool Verifies(string path, byte[] signature)
    {
        using var ecdsa = ECDsa.Create();
        using var stream = File.OpenRead(path);
        ecdsa.ImportFromPem(PublicKey());
        return ecdsa.VerifyData(stream, signature, HashAlgorithmName.SHA256);
    }

    /// <summary>
    /// La firma dice que el exe es de Overhaul, no de qué versión: se comprueba que es la anunciada, para que no se pueda
    /// hacer pasar una versión vieja (firmada) por una nueva.
    /// </summary>
    private static void CheckVersion(string path, AppRelease release)
    {
        var version = (FileVersionInfo.GetVersionInfo(path).ProductVersion ?? "").Split('+')[0];
        if (Compare(version, release.Version) != 0)
        {
            throw new IOException($"El archivo descargado es la versión {(version.Length > 0 ? version : "desconocida")}, no la {release.Version}: no se instala.");
        }
    }

    /// <summary>La clave pública con la que se comprueban las versiones (va dentro del exe).</summary>
    private static string PublicKey()
    {
#if DEBUG
        // Para probar con versiones firmadas con una clave de pruebas.
        if (Environment.GetEnvironmentVariable("OVERHAUL_ACTUALIZACION_CLAVE") is { Length: > 0 } testKey) return File.ReadAllText(testKey);
#endif
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("clave-publica.pem")
                           ?? throw new InvalidOperationException("Falta la clave pública de las actualizaciones.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void CheckWritable(string folder)
    {
        try
        {
            using var probe = new FileStream(Path.Combine(folder, ".overhaul-escritura.tmp"), FileMode.Create, FileAccess.Write, FileShare.None,
                1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"No se puede escribir en la carpeta de Overhaul ({folder}): ¿está el USB protegido contra escritura? ({ex.Message})");
        }
    }

    /// <summary>
    /// Abre el exe descargado en modo instalador. Si se abre, hay que cerrar Overhaul enseguida: el instalador espera a
    /// que se cierre para cambiarlo. Devuelve false si no se ha podido abrir (y lo registra).
    /// </summary>
    public static bool Install(string downloaded)
    {
        if (OverhaulProcess.TryStart(downloaded, [InstallArgument, Environment.ProcessId.ToString(), Path.GetFileName(ExePath), AppInfo.Version], out var error))
        {
            Log.Info("Overhaul se cierra para instalar la versión nueva y se vuelve a abrir solo.");
            return true;
        }
        Log.Error("No se ha podido abrir la versión nueva para instalarla", error);
        Delete(downloaded);
        lock (Sync) _updating = false;
        return false;
    }

    // ---- Modo instalador (lo ejecuta la versión nueva, desde Overhaul.nuevo.exe) ----

    /// <summary>
    /// Si Overhaul se ha abierto para instalarse (ver Install), hace el cambio y devuelve true: entonces hay que cerrar sin
    /// abrir la ventana. Se llama lo primero al arrancar, antes de pedir permisos o mirar si ya hay otro Overhaul abierto.
    /// </summary>
    public static bool RunInstallerIfAsked(IReadOnlyList<string> arguments)
    {
        var index = arguments.ToList().IndexOf(InstallArgument);
        if (index < 0) return false;
        if (index + 3 >= arguments.Count || !int.TryParse(arguments[index + 1], out var processId))
        {
            MessageBox.Show("Faltan datos para instalar la actualización de Overhaul.", "Overhaul", MessageBoxButton.OK, MessageBoxImage.Error);
            return true;
        }
        var self = ExePath;
        var folder = Path.GetDirectoryName(self)!;
        // Solo el nombre: el exe que se cambia siempre está en la misma carpeta que este.
        var name = Path.GetFileName(arguments[index + 2]);
        var target = Path.Combine(folder, name);
        var oldVersion = arguments[index + 3];
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || string.Equals(target, self, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(target))
        {
            MessageBox.Show($"No se encuentra el Overhaul que hay que actualizar ({target}).", "Overhaul", MessageBoxButton.OK, MessageBoxImage.Error);
            return true;
        }

        if (!WaitForExit(processId))
        {
            // Sigue abierta: no se toca nada (lo descargado se borra al abrir Overhaul la próxima vez).
            MessageBox.Show("Overhaul no se ha cerrado a tiempo para actualizarlo: sigue la versión de antes. Ciérralo y vuelve a probar.",
                "Overhaul", MessageBoxButton.OK, MessageBoxImage.Warning);
            return true;
        }

        var previous = Sibling(target, PreviousSuffix);
        var moved = false;
        try
        {
            Retry(() =>
            {
                File.Delete(previous);
                File.Move(target, previous);
            });
            moved = true;
            Retry(() => CopyWriteThrough(self, target));
            if (!StartAfterInstall(target, UpdatedArgument, oldVersion))
            {
                MessageBox.Show($"Overhaul se ha actualizado a la versión {AppInfo.Version}, pero no se ha podido volver a abrir solo. Ábrelo de nuevo.",
                    "Overhaul", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            var reason = Explain(ex, name);
            if (moved)
            {
                try
                {
                    Retry(() =>
                    {
                        File.Delete(target);
                        File.Move(previous, target);
                    });
                }
                catch (Exception restoreEx)
                {
                    MessageBox.Show($"No se ha podido actualizar Overhaul ({reason}) ni volver a dejar la versión de antes ({Explain(restoreEx, name)}).\n\n" +
                                    $"La versión de antes está en {previous}: cámbiale el nombre a {name} para volver a usarla.",
                        "Overhaul", MessageBoxButton.OK, MessageBoxImage.Error);
                    return true;
                }
            }
            if (!StartAfterInstall(target, FailedArgument, reason))
            {
                MessageBox.Show($"No se ha podido actualizar Overhaul: {reason}\n\nSigue la versión de antes: ábrela de nuevo.",
                    "Overhaul", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        return true;
    }

    /// <summary>Por qué no se ha podido cambiar el exe, en palabras de Overhaul (los mensajes de Windows llegan en inglés).</summary>
    private static string Explain(Exception ex, string name) => ex switch
    {
        // ERROR_SHARING_VIOLATION y ERROR_LOCK_VIOLATION.
        IOException when (ex.HResult & 0xFFFF) is 32 or 33 =>
            $"otro programa tiene abierto {name} (puede ser el antivirus revisándolo o una ventana que lo esté usando)",
        UnauthorizedAccessException => $"Windows no deja cambiar {name} (¿está el USB protegido contra escritura?)",
        IOException when (ex.HResult & 0xFFFF) is 112 or 39 => "no queda sitio en el disco de Overhaul para la versión nueva",
        _ => ex.Message,
    };

    /// <summary>Espera a que se cierre el Overhaul que se actualiza (como mucho un minuto). Devuelve false si sigue abierto.</summary>
    private static bool WaitForExit(int processId)
    {
        try
        {
            using var old = Process.GetProcessById(processId);
            return old.WaitForExit(TimeSpan.FromSeconds(60));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return true; // Ya se ha cerrado.
        }
    }

    /// <summary>El antivirus o el propio Windows pueden tener el exe abierto un momento más: se reintenta unos segundos.</summary>
    private static void Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 10)
            {
                Thread.Sleep(1000);
            }
        }
    }

    /// <summary>Copia sin dejarlo en la caché de Windows: en un USB, el exe queda escrito antes de seguir.</summary>
    private static void CopyWriteThrough(string source, string target)
    {
        try
        {
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.WriteThrough);
            input.CopyTo(output, 1 << 20);
            output.Flush(flushToDisk: true);
            if (output.Length != input.Length) throw new IOException("la copia ha quedado incompleta");
        }
        catch
        {
            Delete(target);
            throw;
        }
    }

    /// <summary>Abre el Overhaul ya cambiado, que espera a que se cierre este instalador.</summary>
    private static bool StartAfterInstall(string exe, string argument, string value) =>
        OverhaulProcess.TryStart(exe, [OverhaulProcess.WaitArgument, Environment.ProcessId.ToString(), argument, value], out _);

    // ---- Después de actualizar (lo ejecuta la versión nueva, ya desde Overhaul.exe) ----

    /// <summary>Lee si esta sesión viene de instalar una versión (o de no poder instalarla).</summary>
    public static void ReadArguments(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i + 1 < arguments.Count; i++)
        {
            if (arguments[i] == UpdatedArgument) UpdatedFrom = arguments[i + 1];
            else if (arguments[i] == FailedArgument) FailedUpdate = arguments[i + 1];
        }
    }

    /// <summary>Anota en el registro cómo fue la actualización, si la hubo.</summary>
    public static void LogResult()
    {
        if (UpdatedFrom is { } from) Log.Success($"Overhaul actualizado de la versión {from} a la {AppInfo.Version}.");
        if (FailedUpdate is { } reason) Log.Warning($"No se ha podido instalar la versión nueva de Overhaul ({reason}): sigue la {AppInfo.Version}.");
    }

    /// <summary>
    /// Borra lo que sobra de una actualización: el exe descargado y el de la versión anterior. Se llama un rato después de
    /// abrir, cuando la versión nueva ya ha demostrado que arranca (hasta entonces, la anterior sirve para volver atrás).
    /// </summary>
    public static void CleanUpLeftovers()
    {
        using var scope = Sync.EnterScope();
        if (_updating) return;
        var exe = ExePath;
        foreach (var leftover in new[] { Sibling(exe, NewSuffix), Sibling(exe, NewSuffix) + ".part", Sibling(exe, PreviousSuffix) })
        {
            if (!File.Exists(leftover) || string.Equals(leftover, exe, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                File.Delete(leftover);
                Log.Debug($"Borrado {Path.GetFileName(leftover)}, que sobraba de una actualización.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug($"No se ha podido borrar {leftover}: {ex.Message}");
            }
        }
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug($"No se ha podido borrar {path}: {ex.Message}"); }
    }

    [GeneratedRegex(@"^v?(\d+(?:\.\d+){1,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex TagVersion();

    /// <summary>La línea que Publicar.ps1 pone al final de las notas: «Firma de Overhaul.exe: `…`» (la firma en base64).</summary>
    [GeneratedRegex(@"^[ \t]*Firma de Overhaul\.exe:[ \t]*`?(?<firma>[A-Za-z0-9+/]{40,200}={0,2})`?[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex NotesSignature();

    /// <summary>
    /// La misma línea en la página de la versión, donde GitHub la enseña como «Firma de Overhaul.exe: &lt;code&gt;…&lt;/code&gt;».
    /// Se exige el &lt;code&gt; entero: GitHub copia también el principio de las notas en las etiquetas meta de la página, en
    /// texto plano y cortado a 200 caracteres, y ahí la firma puede salir a medias.
    /// </summary>
    [GeneratedRegex(@"Firma de Overhaul\.exe:\s*<code[^>]*>\s*(?<firma>[A-Za-z0-9+/]{40,200}={0,2})\s*</code>")]
    private static partial Regex PageSignature();
}
