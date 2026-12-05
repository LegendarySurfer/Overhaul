using System.IO;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace Overhaul.Services.Ebook;

/// <summary>La primera página de un PDF como imagen (con el lector de PDF de Windows), para usarla de portada.</summary>
public static class PdfCover
{
    public static byte[]? Render(Stream stream, int height)
    {
        try
        {
            return Task.Run(async () =>
            {
                using var source = stream.AsRandomAccessStream();
                var document = await PdfDocument.LoadFromStreamAsync(source);
                if (document.PageCount == 0) return null;
                using var page = document.GetPage(0);
                using var output = new InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(output, new PdfPageRenderOptions { DestinationHeight = (uint)height });
                using var result = new MemoryStream();
                await output.GetInputStreamAt(0).AsStreamForRead().CopyToAsync(result);
                return result.ToArray();
            }).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Con contraseña, dañado…: sin portada.
            Log.Debug($"No se ha podido sacar la portada del PDF: {ex.Message}");
            return null;
        }
    }
}
