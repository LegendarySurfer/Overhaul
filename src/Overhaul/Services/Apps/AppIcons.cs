using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Overhaul.Services.Apps;

/// <summary>
/// Logos de las apps. Se descargan la primera vez de su web oficial y se guardan en datos\descargas\iconos (junto al exe,
/// en el USB): las siguientes veces salen al momento y sin conexión.
/// </summary>
public static partial class AppIcons
{
    private static string Folder => Path.Combine(AppPaths.Tools, "iconos");

    /// <summary>Borra los WebP que ya tienen su copia en PNG (las versiones anteriores guardaban los dos).</summary>
    public static void DeleteConvertedWebp()
    {
        if (!Directory.Exists(Folder)) return;
        foreach (var webp in Directory.EnumerateFiles(Folder, "*.webp"))
        {
            if (File.Exists(Path.ChangeExtension(webp, ".png"))) TryDelete(webp);
        }
    }

    /// <summary>
    /// El logo ya preparado para mostrarse (en cualquier hilo), o null si no hay o no se puede abrir.
    /// Los WebP (los de ArtCraft) se guardan además en PNG la primera vez que se abren bien: Windows solo abre WebP con su
    /// extensión de la Store («Extensiones de imagen WebP»), que no traen las ediciones N ni LTSC y que en un Windows recién
    /// instalado puede fallar mientras la Store la actualiza. Con el PNG en el USB, el logo sale en cualquier equipo.
    /// </summary>
    public static async Task<ImageSource?> GetAsync(CatalogApp app, CancellationToken token)
    {
        if (app.IconUrl.Length == 0) return null;
        try
        {
            var extension = Path.GetExtension(new Uri(app.IconUrl).AbsolutePath);
            var name = $"{app.Source.ToString().ToLowerInvariant()}-{UnsafeChars().Replace(app.Key, "_")}";
            var file = Path.Combine(Folder, name + extension);
            var png = extension.Equals(".webp", StringComparison.OrdinalIgnoreCase) ? Path.Combine(Folder, name + ".png") : null;
            if (png is not null && File.Exists(png) && Decode(png, DisplayWidth) is { } converted)
            {
                TryDelete(file); // El WebP de versiones anteriores, que ya no hace falta.
                return converted;
            }
            if (!File.Exists(file))
            {
                Directory.CreateDirectory(Folder);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                var partial = file + ".part";
                try
                {
                    await Web.DownloadAsync(app.IconUrl, partial, null, timeout.Token).ConfigureAwait(false);
                    File.Move(partial, file, overwrite: true);
                }
                catch (Exception)
                {
                    // Sin el logo a medias en la carpeta: se volverá a descargar la próxima vez.
                    try { File.Delete(partial); } catch (IOException) { }
                    throw;
                }
            }
            var image = Decode(file, png is null ? DisplayWidth : PngWidth);
            // Con el PNG guardado, el WebP sobra: un archivo menos en la carpeta.
            if (image is not null && png is not null && SavePng(image, png)) TryDelete(file);
            return image;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            Log.Debug($"Sin logo para {app.Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>Se muestran a 24 px: el doble, para pantallas con escalado.</summary>
    private const int DisplayWidth = 48;

    /// <summary>La copia en PNG de los WebP, algo mayor por si se muestran más grandes algún día (pesa unos 10 KB).</summary>
    private const int PngWidth = 96;

    private static BitmapSource? Decode(string file, int width)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = new MemoryStream(File.ReadAllBytes(file));
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = width;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (NotSupportedException ex) when (IsWebp(file))
        {
            // Este Windows no sabe abrir WebP: el archivo está bien y se queda, para los equipos que sí saben (que lo pasarán a PNG).
            Log.Debug($"Este Windows no puede abrir el logo {Path.GetFileName(file)} (le falta la extensión de imagen WebP): {ex.Message}");
            return null;
        }
        catch (Exception ex)
        {
            // Archivo dañado: se borra para descargarlo otra vez.
            Log.Debug($"No se puede abrir el logo {Path.GetFileName(file)}: {ex.Message}");
            try { File.Delete(file); } catch (IOException) { }
            return null;
        }
    }

    /// <summary>Si el archivo es un WebP de verdad (cabecera «RIFF····WEBP»), y no una descarga a medias o una página de error.</summary>
    private static bool IsWebp(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            Span<byte> header = stackalloc byte[12];
            return stream.Read(header) == 12 && header[..4].SequenceEqual("RIFF"u8) && header[8..].SequenceEqual("WEBP"u8);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool SavePng(BitmapSource image, string file)
    {
        var partial = file + ".part";
        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var stream = File.Create(partial)) encoder.Save(stream);
            File.Move(partial, file, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Debug($"No se ha podido guardar el logo {Path.GetFileName(file)} en PNG: {ex.Message}");
            TryDelete(partial);
            return false;
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Se queda; se volverá a probar la próxima vez.
        }
    }

    [GeneratedRegex(@"[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeChars();
}
