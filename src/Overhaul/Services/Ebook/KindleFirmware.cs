using System.IO;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Overhaul.Services.Ebook;

/// <summary>Cómo está el software del Kindle conectado.</summary>
public enum FirmwareState { Hidden, NeedsModel, Checking, UpToDate, Available, Copied, Offline, Failed }

/// <summary>La última actualización de un modelo de Kindle: versión, archivo oficial y lo que ocupa.</summary>
public sealed record KindleUpdate(KindleModel Model, string Version, Uri Url, long Size, DateTime Checked)
{
    public string FileName => Path.GetFileName(Url.AbsolutePath);
}

/// <summary>Una actualización que ya está copiada en el Kindle, esperando a que se instale desde el propio Kindle.</summary>
public sealed record CopiedUpdate(ReaderFile File, string? Version);

/// <summary>
/// Actualizar el software de un Kindle como explica Amazon («Manually Update Your Kindle E-Reader Software»): se descarga
/// el archivo oficial de su modelo, se copia a la raíz del Kindle y luego, en el Kindle, «Actualizar tu Kindle». El propio
/// Kindle comprueba la firma del archivo antes de instalarlo: uno dañado o de otro modelo no se instala.
/// </summary>
public static partial class KindleFirmware
{
    /// <summary>Lo que se deja libre de más al copiarla: el Kindle necesita algo de sitio para descomprimirla.</summary>
    private const long SpareSpace = 50_000_000;

    /// <summary>
    /// Pregunta a Amazon por la última versión del modelo (sin descargarla) y la recuerda. Amazon rechaza a veces una
    /// petición suelta: se reintenta un par de veces, la segunda y la tercera como un navegador.
    /// </summary>
    public static async Task<KindleUpdate> LatestAsync(KindleModel model, CancellationToken token)
    {
        var url = new Uri(model.UpdateUrl);
        if (url.Host.EndsWith("amazon.com", StringComparison.OrdinalIgnoreCase))
        {
            Uri? location = null;
            var answer = "sin respuesta";
            for (var attempt = 0; attempt < 3 && location is null; attempt++)
            {
                if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(2 * attempt), token);
                try
                {
                    (location, var status) = await Web.GetRedirectWithStatusAsync(model.UpdateUrl, asBrowser: attempt > 0, token);
                    answer = $"respuesta {(int)status}";
                }
                catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
                {
                    answer = ex.Message;
                }
                if (location is null) Log.Debug($"Amazon no ha dado la actualización del {model.Name} (intento {attempt + 1}: {answer}).");
            }
            url = location ?? throw new IOException($"Amazon no ha contestado con la actualización ({answer}). Suele ser pasajero: vuelve a probar en un rato.");
        }
        if (!IsOfficial(url)) throw new IOException($"La actualización apunta a un sitio que no es de Amazon ({url.Host}): no se usa.");
        var version = model.FixedVersion ?? VersionOf(Path.GetFileName(url.AbsolutePath))
                      ?? throw new IOException($"No se reconoce la versión en {Path.GetFileName(url.AbsolutePath)}.");
        var size = await Web.GetSizeAsync(url.AbsoluteUri, token) ?? 0;
        var update = new KindleUpdate(model, version, url, size, DateTime.Now);
        Remember(update);
        return update;
    }

    // ---- La última consulta a Amazon de cada modelo, para cuando no responde o no hay internet (datos\ajustes\kindle-versiones.json) ----

    private sealed record Saved(string Version, string Url, long Size, DateTime Checked);

    private static string SavedPath => Path.Combine(AppPaths.Config, "kindle-versiones.json");

    private static Dictionary<string, Saved> LoadSaved()
    {
        try
        {
            return File.Exists(SavedPath) ? JsonSerializer.Deserialize<Dictionary<string, Saved>>(File.ReadAllText(SavedPath)) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido leer {SavedPath}: {ex.Message}");
            return [];
        }
    }

    private static void Remember(KindleUpdate update)
    {
        try
        {
            var saved = LoadSaved();
            saved[update.Model.Key] = new Saved(update.Version, update.Url.AbsoluteUri, update.Size, update.Checked);
            AppPaths.Ensure(AppPaths.Config);
            File.WriteAllText(SavedPath, JsonSerializer.Serialize(saved, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"No se ha podido guardar {SavedPath}: {ex.Message}");
        }
    }

    /// <summary>Lo que dijo Amazon la última vez que se le preguntó por este modelo (null si nunca).</summary>
    public static KindleUpdate? LastKnown(KindleModel model) =>
        LoadSaved().TryGetValue(model.Key, out var saved) && Uri.TryCreate(saved.Url, UriKind.Absolute, out var url) && IsOfficial(url)
            ? new KindleUpdate(model, saved.Version, url, saved.Size, saved.Checked)
            : null;

    // Los archivos de Amazon están en su almacenamiento S3, por https.
    private static bool IsOfficial(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps &&
        (url.Host.Equals("s3.amazonaws.com", StringComparison.OrdinalIgnoreCase) ||
         url.Host.EndsWith(".s3.amazonaws.com", StringComparison.OrdinalIgnoreCase)) &&
        url.AbsolutePath.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);

    /// <summary>«update_kindle_10th_5.18.1.1.1.bin» → «5.18.1.1.1».</summary>
    public static string? VersionOf(string fileName) =>
        VersionInName().Match(fileName) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>Compara versiones de cualquier número de partes («5.18.1» es igual que «5.18.1.0.0»).</summary>
    public static int Compare(string a, string b)
    {
        var left = Parts(a);
        var right = Parts(b);
        for (var i = 0; i < Math.Max(left.Length, right.Length); i++)
        {
            var difference = (i < left.Length ? left[i] : 0).CompareTo(i < right.Length ? right[i] : 0);
            if (difference != 0) return difference;
        }
        return 0;
    }

    private static long[] Parts(string version) =>
        version.Split('.').Select(p => long.TryParse(p, out var n) ? n : 0).ToArray();

    public static bool IsUpdateFile(string name) =>
        name.StartsWith("update", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);

    /// <summary>Las actualizaciones que hay en la raíz del Kindle (copiadas y todavía sin instalar, o restos).</summary>
    public static List<CopiedUpdate> OnReader(EbookReader reader) =>
        reader.ListFolder("").Where(f => IsUpdateFile(f.Name)).Select(f => new CopiedUpdate(f, VersionOf(f.Name))).ToList();

    /// <summary>
    /// Descarga la actualización y la copia a la raíz del Kindle. Antes quita las actualizaciones viejas que hubiera en la
    /// raíz (si no, el Kindle podría intentar instalar otra). La descarga se borra del equipo al terminar.
    /// </summary>
    public static async Task CopyToReaderAsync(EbookReader reader, KindleUpdate update, TaskContext context)
    {
        var token = context.Token;
        context.Report("Comprobando el espacio del Kindle…");
        var old = await Task.Run(() => OnReader(reader), token);
        reader.RefreshSpace();
        // Si Amazon no ha dado el tamaño, se comprueba con lo descargado (antes de quitar nada del Kindle).
        if (update.Size > 0) EnsureFits(reader, old, update.Size);

        var folder = AppPaths.Ensure(Path.Combine(Path.GetTempPath(), "Overhaul", "kindle"));
        var file = Path.Combine(folder, update.FileName);
        var partial = file + ".part";
        try
        {
            var expected = update.Size;
            context.Report($"Descargando la actualización {update.Version} de Amazon…", 0);
            await Web.DownloadAsync(update.Url.AbsoluteUri, partial, (done, total) =>
            {
                var size = total ?? expected;
                context.Report($"Descargando la actualización {update.Version} de Amazon… " +
                               $"{ReaderBook.FormatSize(done)}{(size > 0 ? $" de {ReaderBook.FormatSize(size)}" : "")}",
                    size > 0 ? 80.0 * done / size : null);
            }, token);
            Check(partial, update);
            File.Move(partial, file, overwrite: true);
            if (update.Size <= 0)
            {
                reader.RefreshSpace();
                EnsureFits(reader, old, new FileInfo(file).Length);
            }

            foreach (var leftover in old)
            {
                await Task.Run(() => reader.Delete(leftover.File.Path), token);
                Log.Info($"Quitada del {reader.Name} una actualización anterior: {leftover.File.Name}.");
            }

            context.Report($"Copiando la actualización al {reader.Name}…", 80);
            await Task.Run(() =>
            {
                using var source = File.OpenRead(file);
                reader.WriteFrom(update.FileName, source, source.Length, done =>
                    context.Report($"Copiando la actualización al {reader.Name}… {done:P0}", 80 + 20 * done), token);
            }, token);
            reader.RefreshSpace();
            Log.Success($"Actualización {update.Version} copiada al {reader.Name} ({update.FileName}). Falta instalarla desde el propio Kindle.");
        }
        finally
        {
            foreach (var path in new[] { partial, file })
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug($"No se ha podido borrar {path}: {ex.Message}"); }
            }
        }
    }

    // Cabe si lo libre más lo que ocupan las actualizaciones viejas (que se van a quitar) llega para la nueva y algo de margen.
    // Si no se ha podido leer el espacio del lector (capacidad 0), no se frena: ya avisará la copia.
    private static void EnsureFits(EbookReader reader, List<CopiedUpdate> old, long size)
    {
        if (reader.Capacity <= 0 || reader.Free + old.Sum(o => o.File.Size) >= size + SpareSpace) return;
        throw new IOException($"No cabe en el {reader.Name}: la actualización ocupa {ReaderBook.FormatSize(size)} y quedan " +
                              $"{ReaderBook.FormatSize(reader.Free)} libres. Libera espacio (en «Ver qué ocupa más»).");
    }

    // Que lo descargado sea el archivo entero y una actualización de Kindle (empiezan por «SP01», «FC02»…) y no, por
    // ejemplo, una página de error.
    private static void Check(string path, KindleUpdate update)
    {
        var length = new FileInfo(path).Length;
        if (update.Size > 0 && length != update.Size)
        {
            throw new IOException($"La descarga no está completa ({ReaderBook.FormatSize(length)} de {ReaderBook.FormatSize(update.Size)}).");
        }
        var header = new byte[4];
        using (var stream = File.OpenRead(path)) stream.ReadExactly(header);
        if (!(char.IsAsciiLetterUpper((char)header[0]) && char.IsAsciiLetterUpper((char)header[1]) &&
              char.IsAsciiDigit((char)header[2]) && char.IsAsciiDigit((char)header[3])))
        {
            throw new IOException("Lo descargado no parece una actualización de Kindle: no se copia.");
        }
    }

    [GeneratedRegex(@"_(\d+(?:\.\d+)+)\.bin$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionInName();
}
