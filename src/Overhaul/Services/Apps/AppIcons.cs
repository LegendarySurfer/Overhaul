using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Overhaul.Services.Apps;

/// <summary>
/// Logos de las apps. Se descargan la primera vez de su web oficial y se guardan en tools\iconos (junto al exe,
/// en el USB): las siguientes veces salen al momento y sin conexión.
/// </summary>
public static partial class AppIcons
{
    private static string Folder => Path.Combine(AppPaths.Tools, "iconos");

    /// <summary>El logo ya preparado para mostrarse (en cualquier hilo), o null si no hay o no se puede abrir.</summary>
    public static async Task<ImageSource?> GetAsync(CatalogApp app, CancellationToken token)
    {
        if (app.IconUrl.Length == 0) return null;
        var extension = Path.GetExtension(new Uri(app.IconUrl).AbsolutePath);
        var file = Path.Combine(Folder, $"{app.Source.ToString().ToLowerInvariant()}-{UnsafeChars().Replace(app.Key, "_")}{extension}");
        try
        {
            if (!File.Exists(file))
            {
                Directory.CreateDirectory(Folder);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                var partial = file + ".part";
                await Web.DownloadAsync(app.IconUrl, partial, null, timeout.Token).ConfigureAwait(false);
                File.Move(partial, file, overwrite: true);
            }
            return Decode(file);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            Log.Debug($"Sin logo para {app.Name}: {ex.Message}");
            return null;
        }
    }

    private static ImageSource? Decode(string file)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = new MemoryStream(File.ReadAllBytes(file));
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 48; // Se muestra a 24 px: el doble para pantallas con escalado.
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex)
        {
            // Archivo dañado o formato que este Windows no sabe abrir (WebP sin su extensión): se borra para reintentarlo.
            Log.Debug($"No se puede abrir el logo {Path.GetFileName(file)}: {ex.Message}");
            try { File.Delete(file); } catch (IOException) { }
            return null;
        }
    }

    [GeneratedRegex(@"[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeChars();
}
