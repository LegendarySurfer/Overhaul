using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Usb;

/// <summary>Una versión de Ventoy publicada en GitHub.</summary>
public sealed record VentoyRelease(string Version, DateTime Published, string ZipName, string ZipUrl, long Size, string Sha256);

/// <summary>Una versión de Ventoy ya descargada en tools\ventoy\&lt;versión&gt;.</summary>
public sealed record LocalVentoy(string Version, string Folder, string Exe);

/// <summary>
/// Descarga de Ventoy desde su fuente oficial (las versiones publicadas en GitHub), comprobando la huella SHA-256.
/// Se guarda en tools\ventoy del USB para no descargarlo cada vez; nunca se instala en el equipo.
/// </summary>
public static class VentoyDownloads
{
    private const string LatestReleaseApi = "https://api.github.com/repos/ventoy/Ventoy/releases/latest";
    private static readonly HttpClient Http = CreateClient();
    private static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es-ES");

    public static string Folder => Path.Combine(AppPaths.Tools, "ventoy");

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // Los límites de tiempo van por cancelación.
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Overhaul", AppInfo.Version)); // GitHub lo exige.
        return client;
    }

    /// <summary>La última versión publicada, con la URL del zip para Windows y su SHA-256.</summary>
    public static async Task<VentoyRelease> GetLatestAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));

        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await Http.SendAsync(request, timeout.Token);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            throw new InvalidOperationException("GitHub ha limitado las consultas desde esta conexión; inténtalo dentro de un rato.");
        }
        response.EnsureSuccessStatusCode();

        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token);
        var root = json.RootElement;
        var version = root.GetProperty("tag_name").GetString()!.TrimStart('v', 'V');
        var published = root.TryGetProperty("published_at", out var date) && date.TryGetDateTime(out var when) ? when.ToLocalTime() : DateTime.MinValue;
        var zipName = $"ventoy-{version}-windows.zip";

        JsonElement? zip = null, checksums = null;
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString();
            if (name == zipName) zip = asset;
            else if (name == "sha256.txt") checksums = asset;
        }
        if (zip is not { } zipAsset) throw new InvalidOperationException($"La versión {version} de Ventoy no incluye {zipName}.");

        // GitHub publica la huella de cada archivo; si faltara, se usa el sha256.txt de la propia versión.
        var sha256 = zipAsset.TryGetProperty("digest", out var digest) && digest.GetString() is { } text && text.StartsWith("sha256:", StringComparison.Ordinal)
            ? text["sha256:".Length..]
            : null;
        if (sha256 is null && checksums is { } sums)
        {
            sha256 = await ReadChecksumAsync(sums.GetProperty("browser_download_url").GetString()!, zipName, timeout.Token);
        }
        if (sha256 is null) throw new InvalidOperationException("GitHub no da la huella SHA-256 de la descarga, así que no se puede verificar.");

        return new VentoyRelease(version, published, zipName, zipAsset.GetProperty("browser_download_url").GetString()!,
            zipAsset.GetProperty("size").GetInt64(), sha256.ToLowerInvariant());
    }

    /// <summary>La versión más reciente ya descargada, o null si no hay ninguna.</summary>
    public static LocalVentoy? FindLocal()
    {
        if (!Directory.Exists(Folder)) return null;
        return Directory.EnumerateDirectories(Folder)
            .Select(dir => (Dir: dir, Version: Version.TryParse(Path.GetFileName(dir), out var v) ? v : null))
            .Where(x => x.Version is not null && File.Exists(Path.Combine(x.Dir, "Ventoy2Disk.exe")))
            .OrderByDescending(x => x.Version)
            .Select(x => new LocalVentoy(Path.GetFileName(x.Dir), x.Dir, Path.Combine(x.Dir, "Ventoy2Disk.exe")))
            .FirstOrDefault();
    }

    /// <summary>True si la versión a es más nueva que la b.</summary>
    public static bool IsNewer(string a, string b) =>
        Version.TryParse(a, out var va) && Version.TryParse(b, out var vb) && va > vb;

    /// <summary>Descarga, comprueba y descomprime una versión. Borra las versiones antiguas al terminar.</summary>
    public static async Task<LocalVentoy> DownloadAsync(VentoyRelease release, TaskContext context)
    {
        var token = context.Token;
        var folder = AppPaths.Ensure(Folder);
        var zipPath = Path.Combine(folder, release.ZipName + ".part");
        var staging = Path.Combine(folder, release.Version + ".tmp");
        var target = Path.Combine(folder, release.Version);

        try
        {
            Log.Info($"Descargando {release.ZipName} ({Megabytes(release.Size)}) desde GitHub…");
            var hash = await DownloadFileAsync(release, zipPath, context);
            if (hash != release.Sha256)
            {
                throw new InvalidDataException(
                    $"La descarga no coincide con la huella SHA-256 publicada (se esperaba {release.Sha256[..12]}…, ha llegado {hash[..12]}…). Se ha descartado.");
            }
            Log.Info("Huella SHA-256 comprobada: es el archivo original.");

            context.Report("Descomprimiendo Ventoy…", 92);
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            ZipFile.ExtractToDirectory(zipPath, staging);
            token.ThrowIfCancellationRequested();

            // El zip trae todo dentro de una carpeta ventoy-x.y.z: esa carpeta pasa a ser tools\ventoy\x.y.z.
            var exe = Directory.EnumerateFiles(staging, "Ventoy2Disk.exe", SearchOption.AllDirectories).FirstOrDefault()
                      ?? throw new InvalidDataException("El paquete de Ventoy no contiene Ventoy2Disk.exe.");
            if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
            Directory.Move(Path.GetDirectoryName(exe)!, target);
        }
        finally
        {
            TryDelete(() => File.Delete(zipPath));
            TryDelete(() => { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); });
        }

        foreach (var old in Directory.EnumerateDirectories(folder))
        {
            var name = Path.GetFileName(old);
            if (name == release.Version || !Version.TryParse(name.Replace(".tmp", ""), out _)) continue;
            TryDelete(() => Directory.Delete(old, recursive: true));
            Log.Info($"Borrada la versión anterior de Ventoy ({name}).");
        }

        context.Report("Ventoy listo", 100);
        Log.Success($"Ventoy {release.Version} descargado en {target}.");
        return new LocalVentoy(release.Version, target, Path.Combine(target, "Ventoy2Disk.exe"));
    }

    /// <summary>Descarga el zip informando del progreso (0–90 %) y devuelve su SHA-256 en minúsculas.</summary>
    private static async Task<string> DownloadFileAsync(VentoyRelease release, string path, TaskContext context)
    {
        using var response = await Http.GetAsync(release.ZipUrl, HttpCompletionOption.ResponseHeadersRead, context.Token);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength ?? release.Size;

        await using var input = await response.Content.ReadAsStreamAsync(context.Token);
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var buffer = new byte[1 << 16];
        long done = 0;
        var lastReport = Stopwatch.StartNew();
        int read;
        while ((read = await input.ReadAsync(buffer, context.Token)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), context.Token);
            sha256.AppendData(buffer, 0, read);
            done += read;
            if (lastReport.ElapsedMilliseconds >= 200)
            {
                lastReport.Restart();
                context.Report($"Descargando Ventoy {release.Version}: {Megabytes(done)} de {Megabytes(total)}",
                    total > 0 ? done * 90.0 / total : null);
            }
        }
        return Convert.ToHexStringLower(sha256.GetHashAndReset());
    }

    private static async Task<string?> ReadChecksumAsync(string url, string fileName, CancellationToken token)
    {
        var text = await Http.GetStringAsync(url, token);
        var match = Regex.Match(text, $@"^([0-9a-fA-F]{{64}})\s+\*?{Regex.Escape(fileName)}\s*$", RegexOptions.Multiline);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string Megabytes(long bytes) => (bytes / 1e6).ToString("0.0", Spanish) + " MB";

    private static void TryDelete(Action delete)
    {
        try
        {
            delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido borrar un archivo temporal: {ex.Message}");
        }
    }
}
