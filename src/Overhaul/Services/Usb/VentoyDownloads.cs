using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Usb;

/// <summary>Una versión de Ventoy publicada en GitHub.</summary>
/// <param name="Published">Cuándo se publicó; null si GitHub limitaba su API y se ha mirado la página.</param>
public sealed record VentoyRelease(string Version, DateTime? Published, string ZipName, string ZipUrl, long Size, string Sha256);

/// <summary>Una versión de Ventoy ya descargada en datos\descargas\ventoy\&lt;versión&gt;, con Ventoy2Disk.exe dentro.</summary>
public sealed record LocalVentoy(string Version, string Folder);

/// <summary>
/// Descarga de Ventoy desde su fuente oficial (las versiones publicadas en GitHub), comprobando la huella SHA-256.
/// Se guarda en datos\descargas\ventoy del USB para no descargarlo cada vez; nunca se instala en el equipo.
/// </summary>
public static class VentoyDownloads
{
    private const string Repository = "ventoy/Ventoy";
    private const string ChecksumsAsset = "sha256.txt";

    /// <summary>El programa de Ventoy que prepara los USB.</summary>
    public const string ExeName = "Ventoy2Disk.exe";

    public static string Folder => Path.Combine(AppPaths.Tools, "ventoy");

    /// <summary>La última versión publicada, con la URL del zip para Windows y su SHA-256.</summary>
    public static async Task<VentoyRelease> GetLatestAsync(CancellationToken token)
    {
        var release = await GitHubReleases.LatestAsync(Repository, token)
                      ?? throw new InvalidOperationException("GitHub no tiene ninguna versión de Ventoy publicada.");
        var version = release.Tag.TrimStart('v', 'V');
        var zipName = $"ventoy-{version}-windows.zip";
        return release.Json is { } json
            ? await FromApiAsync(json, version, zipName, token)
            : await FromPageAsync(release, version, zipName, token);
    }

    private static async Task<VentoyRelease> FromApiAsync(JsonElement release, string version, string zipName, CancellationToken token)
    {
        DateTime? published = release.TryGetProperty("published_at", out var date) && date.TryGetDateTime(out var when) ? when.ToLocalTime() : null;
        JsonElement? zip = null, checksums = null;
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString();
            if (name == zipName) zip = asset;
            else if (name == ChecksumsAsset) checksums = asset;
        }
        if (zip is not { } zipAsset) throw new InvalidOperationException($"La versión {version} de Ventoy no incluye {zipName}.");

        // GitHub publica la huella de cada archivo; si faltara, se usa el sha256.txt de la propia versión.
        var sha256 = zipAsset.TryGetProperty("digest", out var digest) && digest.GetString() is { } text && text.StartsWith("sha256:", StringComparison.Ordinal)
            ? text["sha256:".Length..]
            : null;
        if (sha256 is null && checksums is { } sums)
        {
            sha256 = await ReadChecksumAsync(sums.GetProperty("browser_download_url").GetString()!, zipName, token);
        }
        if (sha256 is null) throw new InvalidOperationException("GitHub no da la huella SHA-256 de la descarga, así que no se puede verificar.");

        return new VentoyRelease(version, published, zipName, zipAsset.GetProperty("browser_download_url").GetString()!,
            zipAsset.GetProperty("size").GetInt64(), sha256.ToLowerInvariant());
    }

    /// <summary>Sin la API solo se sabe la etiqueta: el zip y su huella (sha256.txt) están en su dirección de siempre.</summary>
    private static async Task<VentoyRelease> FromPageAsync(GitHubRelease release, string version, string zipName, CancellationToken token)
    {
        var zipUrl = release.DownloadUrl(zipName);
        var size = await Web.GetSizeAsync(zipUrl, token)
                   ?? throw new InvalidOperationException($"La versión {version} de Ventoy no incluye {zipName}.");
        var sha256 = await ReadChecksumAsync(release.DownloadUrl(ChecksumsAsset), zipName, token)
                     ?? throw new InvalidOperationException("GitHub no da la huella SHA-256 de la descarga, así que no se puede verificar.");
        return new VentoyRelease(version, null, zipName, zipUrl, size, sha256.ToLowerInvariant());
    }

    /// <summary>La versión más reciente ya descargada, o null si no hay ninguna (o no se puede leer la carpeta).</summary>
    public static LocalVentoy? FindLocal()
    {
        try
        {
            if (!Directory.Exists(Folder)) return null;
            return Directory.EnumerateDirectories(Folder)
                .Select(dir => (Dir: dir, Version: Version.TryParse(Path.GetFileName(dir), out var v) ? v : null))
                .Where(x => x.Version is not null && File.Exists(Path.Combine(x.Dir, ExeName)))
                .OrderByDescending(x => x.Version)
                .Select(x => new LocalVentoy(Path.GetFileName(x.Dir), x.Dir))
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido mirar qué versión de Ventoy hay descargada: {ex.Message}");
            return null;
        }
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
            Log.Info($"Descargando {release.ZipName} ({ByteSize.Amount(release.Size)}) desde GitHub…");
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

            // El zip trae todo dentro de una carpeta ventoy-x.y.z: esa carpeta pasa a ser datos\descargas\ventoy\x.y.z.
            var exe = Directory.EnumerateFiles(staging, ExeName, SearchOption.AllDirectories).FirstOrDefault()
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
        return new LocalVentoy(release.Version, target);
    }

    /// <summary>Descarga el zip informando del progreso (0–90 %) y devuelve su SHA-256 en minúsculas.</summary>
    private static Task<string> DownloadFileAsync(VentoyRelease release, string path, TaskContext context) =>
        Web.DownloadAsync(release.ZipUrl, path, (done, total) =>
        {
            var size = total ?? release.Size;
            context.Report($"Descargando Ventoy {release.Version}: {ByteSize.Amount(done)} de {ByteSize.Amount(size)}",
                size > 0 ? done * 90.0 / size : null);
        }, context.Token);

    private static async Task<string?> ReadChecksumAsync(string url, string fileName, CancellationToken token)
    {
        var text = await Web.GetStringAsync(url, token);
        var match = Regex.Match(text, $@"^([0-9a-fA-F]{{64}})\s+\*?{Regex.Escape(fileName)}\s*$", RegexOptions.Multiline);
        return match.Success ? match.Groups[1].Value : null;
    }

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
